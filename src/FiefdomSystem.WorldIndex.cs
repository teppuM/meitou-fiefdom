using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Pre-grouped buildings and machines for one player-owned town during the current tick/revision.
    /// Lists preserve the exact iteration order of <c>world.Buildings.All</c> and <c>world.Machines.All</c> for determinism.
    /// </summary>
    internal sealed class TownSiteBucket
    {
        public static readonly TownSiteBucket Empty = new();

        /// <summary>Every building in this town owned by the town's owning faction (complete or under construction).</summary>
        public readonly List<BuildSite> AllOwnedSites = [];

        /// <summary>Complete, non-destroyed buildings in this town owned by the town's owning faction.</summary>
        public readonly List<BuildSite> CompleteSites = [];

        /// <summary>Complete, non-destroyed wall gates in this town owned by the town's owning faction.</summary>
        public readonly List<BuildSite> CompleteGates = [];

        /// <summary>Complete, non-destroyed shop counters in this town owned by the town's owning faction.</summary>
        public readonly List<BuildSite> CompleteCounters = [];

        /// <summary>Machines belonging to complete, non-destroyed buildings in this town owned by the town's owning faction.</summary>
        public readonly List<(Machine Machine, BuildSite Site)> CompleteMachines = [];
    }

    /// <summary>
    /// Single-pass per-tick world building and machine index shared across all Fiefdom subsystems, eliminating repeated
    /// <c>O(Towns * WorldBuildings)</c> and <c>O(Towns * WorldMachines)</c> scans during <see cref="SlowWorld"/> and <see cref="BuildView"/>.
    /// </summary>
    internal sealed class TownWorldIndex
    {
        public readonly Dictionary<int, TownSiteBucket> ByTown = [];
        public readonly Dictionary<string, List<BuildSite>> CompleteChildrenByParent = new(StringComparer.Ordinal);
        public readonly List<BuildSite> AllHumanSites = [];
        public readonly List<Machine> UnboundOperableMachines = [];
        public readonly List<(Machine Machine, BuildSite Site)> HumanStorageMachines = [];

        public TownSiteBucket ForTown(int townNumber) =>
            ByTown.TryGetValue(townNumber, out var bucket) ? bucket : TownSiteBucket.Empty;

        public IReadOnlyList<BuildSite> ChildrenOf(string parentId) =>
            !string.IsNullOrEmpty(parentId) && CompleteChildrenByParent.TryGetValue(parentId, out var list) ? list : [];
    }

    static readonly Func<BuildingRegistry, int, bool> s_isTownHibernated = BuildTownHibernatedGetter();

    static Func<BuildingRegistry, int, bool> BuildTownHibernatedGetter()
    {
        var m = typeof(BuildingRegistry).GetMethod("IsTownHibernated", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance, [typeof(int)]);
        if (m?.ReturnType == typeof(bool))
        {
            try
            {
                var reg = System.Linq.Expressions.Expression.Parameter(typeof(BuildingRegistry), "reg");
                var num = System.Linq.Expressions.Expression.Parameter(typeof(int), "town");
                return System.Linq.Expressions.Expression.Lambda<Func<BuildingRegistry, int, bool>>(
                    System.Linq.Expressions.Expression.Call(reg, m, num), reg, num).Compile();
            }
            catch { }
        }
        return static (_, _) => false;
    }

    static readonly Func<MachineRegistry, long> s_machineRevision = BuildMachineRevisionGetter();

    static Func<MachineRegistry, long> BuildMachineRevisionGetter()
    {
        var prop = typeof(MachineRegistry).GetProperty("Revision", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (prop?.PropertyType == typeof(long) && prop.GetMethod is { } getter)
        {
            try
            {
                var p = System.Linq.Expressions.Expression.Parameter(typeof(MachineRegistry), "m");
                return System.Linq.Expressions.Expression.Lambda<Func<MachineRegistry, long>>(System.Linq.Expressions.Expression.Property(p, getter), p).Compile();
            }
            catch { }
        }
        return static m => m.Version;
    }

    (World? World, long Tick, long BuildingRev, int MachineCount, long MachineRev) _worldIndexKey = (null, -1, -1, -1, -1);
    TownWorldIndex? _worldIndex;
    readonly Dictionary<int, (int Owner, Vector3 Pos, float Radius, long BuildRev)> _syncedTownRocks = [];
    readonly HashSet<int> _repairedTownRadii = [];
    bool _detachedAnyFoliageRock;

    /// <summary>
    /// Cached language-invariant English <c>BaseName</c> (falling back to <c>Name</c> for custom records with empty <c>BaseName</c>) by record id.
    /// </summary>
    readonly Dictionary<string, string> _recordBaseNames = new(StringComparer.Ordinal);

    internal void InvalidateWorldIndex()
    {
        _worldIndex = null;
        _worldIndexKey = (null, -1, -1, -1, -1);
        _syncedTownRocks.Clear();
        _posts.Clear();
        _postsAt = (-1, -1);
    }

    internal bool IsFoliageResourceRecord(string recordId) =>
        !string.IsNullOrEmpty(recordId)
        && _production?.Data(recordId) is { } d
        && IsAssignableWorkMachine(d)
        && (d.Function == Meitou.Data.Gameplay.Construction.MachineData.NaturalMineFunction || (_data.Db.Find(recordId)?.GetBool("is foliage") ?? false));

    internal static float NaturalResourceReach(PlayerTown town) =>
        MathF.Min(2800f, MathF.Max(town.Radius + 900f, 1500f));

    internal bool NaturalRockBelongsToTown(World world, PlayerTown town, float x, float z, float y = 0f)
    {
        if (town.Number <= 0 || IsCityProperty(town)) return false;
        if (AskTownArea(world, new Vector3(x, y, z), town) == false) return false;
        var centre = Centre(town);
        float dx = x - centre.X, dz = z - centre.Y;
        float d2 = dx * dx + dz * dz;
        float reach = NaturalResourceReach(town);
        if (d2 > reach * reach) return false;

        // Outside the outpost's own radius, skip veins inside any non-player settlement's radius so outposts near an NPC town never claim city rocks.
        if (d2 > town.Radius * town.Radius)
        {
            for (int i = 0; i < _data.Sites.Count; i++)
            {
                var npc = _data.Sites[i];
                float nr = npc.Town.Radius;
                if (nr <= 0f) continue;
                float ndx = x - npc.Position.X, ndz = z - npc.Position.Z;
                if (ndx * ndx + ndz * ndz <= nr * nr) return false;
            }
        }

        // Assign each rock to the single nearest player outpost within reach (ties broken by lower Town.Number) so neighboring player towns never overlap.
        // Non-Fiefdom player outposts (such as a temporary campfire) keep only their own building radius rather than casting a wide resource halo.
        foreach (var other in world.Buildings.Towns)
        {
            if (other.Number == town.Number || other.Number <= 0 || !IsHumanFaction(world, other.Owner)) continue;
            if (AskTownArea(world, new Vector3(x, y, z), other) == false) continue;
            float oreach = other.Owner == town.Owner && !IsFiefdom(world, other) ? other.Radius : NaturalResourceReach(other);
            if (oreach <= 0f) continue;
            var oc = Centre(other);
            float odx = x - oc.X, odz = z - oc.Y;
            float od2 = odx * odx + odz * odz;
            if (od2 > oreach * oreach) continue;
            if (od2 < d2 - 0.01f || (MathF.Abs(od2 - d2) <= 0.01f && other.Number < town.Number))
                return false;
        }
        return true;
    }

    internal bool RockBlockedByExistingTown(World world, PlayerTown claimingTown, int existingOwner, int existingTownNum, float x, float z, float y = 0f)
    {
        if (existingOwner >= 0 && existingOwner != claimingTown.Owner) return true;
        if (existingTownNum <= 0 || existingTownNum == claimingTown.Number) return false;
        if (world.Buildings.FindTown(existingTownNum) is not { } prevTown) return false;
        if (prevTown.Owner != claimingTown.Owner) return true;
        if (!IsFiefdom(world, prevTown))
        {
            var pc = Centre(prevTown);
            float pdx = x - pc.X, pdz = z - pc.Y;
            return prevTown.Radius > 0f && pdx * pdx + pdz * pdz <= prevTown.Radius * prevTown.Radius;
        }
        return NaturalRockBelongsToTown(world, prevTown, x, z, y);
    }

    /// <summary>
    /// Discovers and registers natural resource veins (both foliage rocks in <c>IResourceNodes</c> and zone-saved foliage rock buildings in
    /// <c>world.Buildings.All</c>) standing inside or around each Fiefdom outpost (<see cref="NaturalResourceReach"/>) so natural veins appear
    /// immediately on the Work tab and are worked by both post holders and <see cref="CustomDutyKind.TownMining"/> custom jobs without needing a
    /// player character to manually click each rock first. Cached by town geometry and building revision so steady-state ticks perform zero work.
    /// </summary>
    internal void EnsureTownNaturalResourceMachines(World world)
    {
        if (_production is null) return;

        if (_syncedTownRocks.Count > 0)
        {
            List<int>? drop = null;
            foreach (int tnum in _syncedTownRocks.Keys)
            {
                if (world.Buildings.FindTown(tnum) is not { } existing || !IsFiefdom(world, existing))
                    (drop ??= []).Add(tnum);
            }
            if (drop is not null)
                for (int i = 0; i < drop.Count; i++) _syncedTownRocks.Remove(drop[i]);
        }

        bool anyChanged = false;
        long buildRev = world.Buildings.Revision;
        var nodes = EngineHooks.GetResourceNodes(_production);
        bool repairedAnyTown = false;

        // Pass A: detach zone-saved foliage rocks from BuildSite.Town and mark them with Hand.NoTown so MeitouClient's TownRefit never folds
        // distant terrain rocks into player outpost radii (fixing radius ratchet bloat up to 4,500+ units).
        HashSet<string>? detachedRockIds = null;
        for (int i = 0; i < world.Buildings.All.Count; i++)
        {
            var site = world.Buildings.All[i];
            if (site.Destroyed || site.WallParent is not null || !string.IsNullOrEmpty(site.Parent) || site.LevelPlacement is not null) continue;
            if (!IsFoliageResourceRecord(site.Record)) continue;

            if (site.Town != 0)
            {
                _repairedTownRadii.Remove(site.Town);
                site.Town = 0;
                anyChanged = true;
                _detachedAnyFoliageRock = true;
                (detachedRockIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(site.Id);
            }
            if (site.ForeignTown is null && (site.Owner < 0 || IsHumanFaction(world, site.Owner)))
            {
                site.ForeignTown = Meitou.Data.Save.Hand.NoTown;
            }
        }

        // Pass B: heal already-inflated town.Override values left by earlier Fiefdom builds (1.0.3 through 1.0.6) once per loaded world
        // (and again whenever Pass A detached a foliage rock from that town). Mirrors MeitouClient's TownRefit.ClampInflatedOutposts.
        HashSet<int>? shrunkTowns = null;
        foreach (var town in world.Buildings.Towns)
        {
            if (town.Number <= 0 || !IsHumanFaction(world, town.Owner) || town.Twin || IsCityProperty(town)
                || s_isTownHibernated(world.Buildings, town.Number) || town.Override <= 0f)
                continue;
            if (!_repairedTownRadii.Add(town.Number)) continue;

            bool hasWeightedMember = false;
            float expected = ConstructionSystem.TownRadiusStart;
            for (int i = 0; i < world.Buildings.All.Count; i++)
            {
                var s = world.Buildings.All[i];
                if (s.Destroyed || IsFoliageResourceRecord(s.Record)) continue;
                bool isStray = (s.Town == 0 || world.Buildings.FindTown(s.Town) is null)
                    && s.Owner == town.Owner && s.LevelPlacement is null && s.ForeignTown is null
                    && TownLookup.KeyOf(world, s) == town.Number;
                if (s.Town != town.Number && !isStray) continue;

                bool isWall = _construction?.IsWallPiece(s.Record) == true;
                if (!isWall && (RuleRecords.Contains(s.Record) || GateRecords.Contains(s.Record) || world.Machines.Find(s.Id) is not null))
                    hasWeightedMember = true;
                if (isWall) continue;
                float dist = Vector2.Distance(new(s.Position.X, s.Position.Z), new(town.Position.X, town.Position.Z));
                expected = MathF.Max(expected, dist + ConstructionSystem.TownRadiusMargin);
            }
            if (!hasWeightedMember) continue;

            expected = Math.Clamp(expected, ConstructionSystem.TownRadiusMin, ConstructionSystem.TownRadiusMax);
            if (town.Override > expected + 1f)
            {
                float oldRadius = town.Radius;
                town.Override = expected;
                anyChanged = true;
                repairedAnyTown = true;
                (shrunkTowns ??= []).Add(town.Number);
                _syncedTownRocks.Remove(town.Number);
                Log($"{town.Name}: repaired foliage-inflated town radius {oldRadius:0} -> {expected:0}");
            }
        }

        // Pass C: release out-of-reach foliage rocks that were detached from a town or left stranded outside a shrunk Fiefdom radius,
        // while preserving any rock with an active holder post and never touching rocks belonging to non-Fiefdom player outposts or manual claims.
        if (repairedAnyTown || _detachedAnyFoliageRock || detachedRockIds is not null)
        {
            _detachedAnyFoliageRock = false;
            HashSet<string>? heldSites = null;
            if (_holders.Count > 0)
            {
                heldSites = new HashSet<string>(StringComparer.Ordinal);
                foreach (var h in _holders.Values)
                    if (!string.IsNullOrEmpty(h.Site)) heldSites.Add(h.Site);
            }
            for (int i = 0; i < world.Buildings.All.Count; i++)
            {
                var site = world.Buildings.All[i];
                if (!site.Complete || site.Destroyed || site.WallParent is not null || !string.IsNullOrEmpty(site.Parent)) continue;
                if (!IsFoliageResourceRecord(site.Record) || site.Owner < 0 || !IsHumanFaction(world, site.Owner)) continue;
                if (heldSites is not null && heldSites.Contains(site.Id)) continue;
                if (shrunkTowns is null && (detachedRockIds is null || !detachedRockIds.Contains(site.Id))) continue;

                bool inAnyOwnedReach = false;
                foreach (var t in world.Buildings.Towns)
                {
                    if (t.Number <= 0 || t.Owner != site.Owner || IsCityProperty(t)) continue;
                    if (!IsFiefdom(world, t))
                    {
                        var tc = Centre(t);
                        float dx = site.Position.X - tc.X, dz = site.Position.Z - tc.Y;
                        if (t.Radius > 0f && dx * dx + dz * dz <= t.Radius * t.Radius)
                        {
                            inAnyOwnedReach = true;
                            break;
                        }
                        continue;
                    }
                    if (NaturalRockBelongsToTown(world, t, site.Position.X, site.Position.Z, site.Position.Y))
                    {
                        inAnyOwnedReach = true;
                        break;
                    }
                }
                if (!inAnyOwnedReach)
                {
                    site.Owner = -1;
                    site.Town = 0;
                    anyChanged = true;
                }
            }
        }

        foreach (var town in world.Buildings.Towns)
        {
            if (town.Number <= 0 || !IsFiefdom(world, town) || IsCityProperty(town)) continue;

            var stateKey = (town.Owner, town.Position, town.Radius, buildRev);
            if (_syncedTownRocks.TryGetValue(town.Number, out var prev) && prev == stateKey)
                continue;
            _syncedTownRocks[town.Number] = stateKey;

            var centre = Centre(town);
            float reach = NaturalResourceReach(town);

            // 1. Claim and ensure any zone-saved foliage rock BuildSite already present in world.Buildings.All in or around this outpost.
            // Keep site.Town == 0 and site.ForeignTown = Hand.NoTown so rocks never enter TownRefit membership or expand the settlement radius.
            foreach (var site in world.Buildings.All)
            {
                if (!site.Complete || site.Destroyed || site.WallParent is not null || !string.IsNullOrEmpty(site.Parent)) continue;
                if (!NaturalRockBelongsToTown(world, town, site.Position.X, site.Position.Z, site.Position.Y)) continue;
                if (!IsFoliageResourceRecord(site.Record)) continue;
                if (RockBlockedByExistingTown(world, town, site.Owner, site.Town, site.Position.X, site.Position.Z, site.Position.Y)) continue;

                bool changedSite = false;
                if (site.Owner != town.Owner) { site.Owner = town.Owner; changedSite = true; }
                if (site.Town != 0) { site.Town = 0; changedSite = true; }
                if (site.ForeignTown is null && site.LevelPlacement is null) site.ForeignTown = Meitou.Data.Save.Hand.NoTown;
                if (changedSite) anyChanged = true;
                if (world.Machines.Find(site.Id) is null && _production.Ensure(world, site) is not null)
                    anyChanged = true;
            }

            // 2. Discover foliage resource veins from IResourceNodes in or around this outpost in deterministic natural-id order.
            if (nodes is null) continue;
            var near = nodes.Near(0, centre.X, centre.Y, reach);
            if (near.Count == 0) continue;

            var rawIds = new List<string>(near.Count);
            for (int i = 0; i < near.Count; i++)
            {
                var rock = near[i];
                if (!rock.Operable || string.IsNullOrEmpty(rock.Record)) continue;
                if (!NaturalRockBelongsToTown(world, town, rock.Position.X, rock.Position.Z, rock.Position.Y)) continue;
                if (_production.Data(rock.Record) is not { } rdata || !IsAssignableWorkMachine(rdata)) continue;
                rawIds.Add(ProductionSystem.NaturalId(rock.Record, rock.Position));
            }
            if (rawIds.Count == 0) continue;
            rawIds.Sort(StringComparer.Ordinal);

            string prevId = "";
            for (int i = 0; i < rawIds.Count; i++)
            {
                string rawId = rawIds[i];
                if (string.Equals(rawId, prevId, StringComparison.Ordinal)) continue;
                prevId = rawId;

                string canonId = EngineHooks.CanonicalSiteId(_production, world, rawId);
                if (!string.Equals(canonId, rawId, StringComparison.Ordinal))
                {
                    MigrateCanonicalRockRefs(rawId, canonId);
                    continue;
                }

                var rockSite = EngineHooks.ResolveNaturalSite(_production, rawId);
                if (rockSite is null) continue;
                if (RockBlockedByExistingTown(world, town, rockSite.Owner, rockSite.Town, rockSite.Position.X, rockSite.Position.Z)) continue;

                if (rockSite.Owner != town.Owner || rockSite.Town != town.Number)
                {
                    rockSite.Owner = town.Owner;
                    rockSite.Town = town.Number;
                    anyChanged = true;
                }
                if (world.Machines.Find(rawId) is null && _production.Ensure(world, rockSite) is not null)
                    anyChanged = true;
            }
        }

        if (anyChanged)
        {
            _worldIndex = null;
            _worldIndexKey = (null, -1, -1, -1, -1);
            _posts.Clear();
            _postsAt = (-1, -1);
            _dirty = true;
        }
    }

    void MigrateCanonicalRockRefs(string rawId, string canonId)
    {
        if (_holders.Count > 0)
        {
            List<ulong>? move = null;
            foreach (var (hid, h) in _holders)
                if (string.Equals(h.Site, rawId, StringComparison.Ordinal))
                    (move ??= []).Add(hid);
            if (move is not null)
                for (int i = 0; i < move.Count; i++)
                    _holders[move[i]] = _holders[move[i]] with { Site = canonId };
        }
        foreach (var def in _customJobs.Values)
        {
            for (int i = 0; i < def.Duties.Count; i++)
            {
                var d = def.Duties[i];
                if (d.Kind == CustomDutyKind.OperateMachine && string.Equals(d.Site, rawId, StringComparison.Ordinal))
                    def.Duties[i] = d with { Site = canonId };
            }
        }
    }

    /// <summary>
    /// Returns the per-tick/revision building and machine index for <paramref name="world"/>, building it in one linear pass when needed.
    /// </summary>
    internal TownWorldIndex GetWorldIndex(World world)
    {
        var key = (world, world.Tick, world.Buildings.Revision, world.Machines.All.Count, s_machineRevision(world.Machines));
        if (_worldIndex is not null && _worldIndexKey == key)
            return _worldIndex;

        var idx = new TownWorldIndex();
        var cityRt = EnsureCityPropertyRuntime(world);
        var townOwners = new Dictionary<int, int>();
        foreach (var pt in world.Buildings.Towns)
        {
            if (!IsHumanFaction(world, pt.Owner)) continue;
            townOwners[pt.Number] = pt.Owner;
            idx.ByTown[pt.Number] = new TownSiteBucket();
        }
        foreach (var (cityTown, _) in cityRt.ActiveList)
        {
            townOwners[cityTown.Number] = cityTown.Owner;
            idx.ByTown[cityTown.Number] = new TownSiteBucket();
        }
        foreach (var shell in cityRt.ShellsByKey.Values)
        {
            idx.AllHumanSites.Add(shell);
            if (cityRt.SiteToTown.TryGetValue(shell.Id, out int cityNum) && idx.ByTown.TryGetValue(cityNum, out var cBucket))
            {
                cBucket.AllOwnedSites.Add(shell);
                cBucket.CompleteSites.Add(shell);
            }
        }

        foreach (var site in world.Buildings.All)
        {
            if (site.Complete && !site.Destroyed && !string.IsNullOrEmpty(site.Parent))
            {
                if (!idx.CompleteChildrenByParent.TryGetValue(site.Parent, out var children))
                    idx.CompleteChildrenByParent[site.Parent] = children = [];
                children.Add(site);

                if (cityRt.FurnitureCanonicalHost.TryGetValue(site.Id, out string? canonHost)
                    && !string.Equals(canonHost, site.Parent, StringComparison.Ordinal))
                {
                    if (!idx.CompleteChildrenByParent.TryGetValue(canonHost, out var hostChildren))
                        idx.CompleteChildrenByParent[canonHost] = hostChildren = [];
                    hostChildren.Add(site);
                }
            }

            if (!IsHumanFaction(world, site.Owner)) continue;
            // Top-level foliage rock veins are terrain mines, never town buildings, patrol waypoints, or scavenging/threat anchors.
            if (site.WallParent is null && string.IsNullOrEmpty(site.Parent) && IsFoliageResourceRecord(site.Record))
                continue;
            idx.AllHumanSites.Add(site);

            int townNum = TownOf(world, site);
            if (townNum == 0 || !townOwners.TryGetValue(townNum, out int townOwner) || site.Owner != townOwner) continue;

            var bucket = idx.ByTown[townNum];
            bucket.AllOwnedSites.Add(site);
            if (!site.Complete || site.Destroyed) continue;

            bucket.CompleteSites.Add(site);
            if (townNum > 0 && GateRecords.Contains(site.Record)) bucket.CompleteGates.Add(site);
            if (CounterRecords.Contains(site.Record)) bucket.CompleteCounters.Add(site);
        }

        List<PlayerTown>? rockTowns = null;
        foreach (var m in world.Machines.All)
        {
            var site = world.Buildings.Find(m.Site);
            if (site is null)
            {
                if (m.Data.Operable) idx.UnboundOperableMachines.Add(m);
                continue;
            }
            if (!site.Complete || site.Destroyed) continue;

            if (site.WallParent is null && string.IsNullOrEmpty(site.Parent) && IsFoliageResourceRecord(site.Record))
            {
                if (rockTowns is null)
                {
                    rockTowns = [];
                    foreach (var pt in world.Buildings.Towns)
                        if (pt.Number > 0 && IsFiefdom(world, pt) && !IsCityProperty(pt))
                            rockTowns.Add(pt);
                }
                bool matchedRockTown = false;
                for (int ti = 0; ti < rockTowns.Count; ti++)
                {
                    var pt = rockTowns[ti];
                    if (NaturalRockBelongsToTown(world, pt, site.Position.X, site.Position.Z, site.Position.Y)
                        && !RockBlockedByExistingTown(world, pt, site.Owner, site.Town, site.Position.X, site.Position.Z, site.Position.Y)
                        && idx.ByTown.TryGetValue(pt.Number, out var rockBucket))
                    {
                        rockBucket.CompleteMachines.Add((m, site));
                        matchedRockTown = true;
                        break;
                    }
                }
                if (!matchedRockTown && _holders.Count > 0)
                {
                    foreach (var h in _holders.Values)
                    {
                        if (!string.Equals(h.Site, site.Id, StringComparison.Ordinal)) continue;
                        if (FindTown(world, h.Town) is { } ht && !IsCityProperty(ht) && idx.ByTown.TryGetValue(ht.Number, out var heldBucket))
                        {
                            heldBucket.CompleteMachines.Add((m, site));
                            break;
                        }
                    }
                }
                continue;
            }

            if (!IsHumanFaction(world, site.Owner)) continue;

            if (m.Data.IsStorage && m.Storage is not null)
                idx.HumanStorageMachines.Add((m, site));

            int townNum = TownOf(world, site);
            if (townNum != 0 && townOwners.TryGetValue(townNum, out int townOwner) && site.Owner == townOwner)
                idx.ByTown[townNum].CompleteMachines.Add((m, site));
        }

        _worldIndexKey = key;
        _worldIndex = idx;
        return idx;
    }

    /// <summary>
    /// Resolves a cage's owning <see cref="BuildSite"/> from either a standalone cage furniture id or an interior cage fixture id
    /// (<c>cold.InWhat</c>, which for interior building cages is <c>&lt;buildingId&gt;@...</c> while <see cref="Fixture.Building"/>
    /// holds the <see cref="BuildSite.Id"/>).
    /// </summary>
    internal static BuildSite? CageBuildingOf(World world, string? cageId)
    {
        if (string.IsNullOrEmpty(cageId)) return null;
        if (world.Buildings.Find(cageId) is { } direct) return direct;
        return world.Fixtures.Find(cageId) is { Building.Length: > 0 } fix ? world.Buildings.Find(fix.Building) : null;
    }

    internal static Vector3 CagePositionOf(World world, string cageId, BuildSite cageSite) =>
        world.Fixtures.Find(cageId) is { } fix ? fix.Position : cageSite.Position;

    /// <summary>
    /// Enumerates every complete cage fixture (both standalone prisoner cage furniture and interior layout cages built into buildings)
    /// belonging to <paramref name="townNumber"/> (optionally filtered to <paramref name="ownerFaction"/>) in deterministic building order.
    /// </summary>
    internal IEnumerable<Fixture> TownCages(World world, int townNumber, int? ownerFaction = null)
    {
        foreach (var site in GetWorldIndex(world).ForTown(townNumber).CompleteSites)
        {
            if (site.Carried is not null) continue;
            if (ownerFaction is { } f && site.Owner != f) continue;
            bool any = false;
            foreach (var fix in world.Fixtures.OfBuilding(site.Id))
            {
                if (fix.Kind != FixtureKind.Cage) continue;
                any = true;
                yield return fix;
            }
            if (!any && world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage } direct)
                yield return direct;
        }
    }

    /// <summary>Live world faction relations from <see cref="_aggro"/> when bound, falling back to static database relations.</summary>
    internal bool IsLiveEnemy(int factionA, int factionB) => Meitou.Simulation.Aggro.AggroSystem.IsEnemy(_aggro?.Relations ?? _data.Relations, factionA, factionB);

    /// <summary>Whether <paramref name="cold"/> belongs to any human-controlled faction in <paramref name="world"/> (single-player or Free Clans).</summary>
    internal static bool IsHumanMember(World world, CharacterCold cold) => IsHumanFaction(world, cold.Faction);

    /// <summary>
    /// Language-invariant English base name for <paramref name="recordId"/> (<c>GameRecord.BaseName</c>, falling back to <c>Name</c> when a mod
    /// record leaves <c>BaseName</c> blank). Cached per database record so lookups are O(1) and zero-allocation.
    /// </summary>
    internal string BaseNameOf(string recordId)
    {
        if (string.IsNullOrEmpty(recordId)) return "";
        if (_recordBaseNames.TryGetValue(recordId, out string? cached)) return cached;
        var rec = _data.Db.Find(recordId);
        string name = rec?.BaseName is { Length: > 0 } bn ? bn : rec?.Name ?? "";
        _recordBaseNames[recordId] = name;
        return name;
    }

    /// <summary>
    /// Language-invariant name for <paramref name="site"/> used in saved and hashed work-line keys (<c>_lineHours</c>, <c>_linePlaces</c>,
    /// <c>_lineSexRules</c>), preventing saves or mixed-language multiplayer sessions from desyncing across game translations.
    /// </summary>
    internal string InvariantSiteName(BuildSite site)
    {
        string bn = BaseNameOf(site.Record);
        return bn.Length > 0 ? bn : site.Name;
    }
}
