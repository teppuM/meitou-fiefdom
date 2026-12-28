using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Turns a non-player settlement where the player owns one or more purchased buildings into a scoped Fiefdom City Property, or stops managing it.
/// <paramref name="TownNumber"/> is the settlement's negative town panel number (<c>-(site.Index + 1)</c> when activating, or the active property's
/// negative number when stopping).
/// </summary>
public sealed record SetCityProperty(int TownNumber, bool On) : SimCommand, IPausedCommand;

/// <summary>
/// Enables or disables assigning City Property residents to public outdoor town machines (such as public farms and wells) in the host NPC settlement.
/// </summary>
public sealed record SetPublicTownJobs(int Town, bool On) : SimCommand, IPausedCommand;

/// <summary>
/// Persisted registration of a scoped City Property inside a non-player level settlement (saved in format 44).
/// Keyed by stable <see cref="SiteId"/> (never transient <see cref="TownSite.Index"/>) and owning faction so saves stay valid across mod-order
/// shifts and Free Clans multiplayer.
/// </summary>
sealed class CityPropertyEntry
{
    public required string Key { get; init; }
    public required string SiteId { get; init; }
    public required int OwnerFaction { get; init; }
    public bool Active { get; set; }
}

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// All registered City Properties in this save, keyed by stable town key (<c>"city:&lt;serial&gt;"</c>).
    /// </summary>
    readonly SortedDictionary<string, CityPropertyEntry> _cityProperties = new(StringComparer.Ordinal);

    /// <summary>
    /// Monotonic revision bumped whenever <see cref="_cityProperties"/> changes so runtime caches rebuild immediately.
    /// </summary>
    long _cityPropertyRev;

    /// <summary>
    /// Per-tick/revision runtime index of active City Properties, their virtual <see cref="PlayerTown"/> proxies, synthesized shells for intact
    /// bought level buildings that have no <see cref="BuildSite"/> in <c>world.Buildings</c>, and indoor furniture host mappings.
    /// </summary>
    sealed class CityPropertyRuntime
    {
        public readonly Dictionary<int, PlayerTown> ByNumber = [];
        public readonly Dictionary<int, int> SiteIndexByNumber = [];
        public readonly Dictionary<string, PlayerTown> ByKey = new(StringComparer.Ordinal);
        public readonly Dictionary<string, BuildSite> ShellsByKey = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> SiteToTown = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> FurnitureCanonicalHost = new(StringComparer.Ordinal);
        public readonly List<(string HostKey, string InstanceId, Vector3 Pos, int OwnerFaction, int TownNumber)> OwnedHosts = [];
        public readonly Dictionary<int, List<BuildSite>> PublicMachinesByTown = [];
        public readonly List<(PlayerTown Town, CityPropertyEntry Entry)> ActiveList = [];
    }

    (World? World, long Tick, long BuildingRev, long PropRev) _cityRuntimeKey = (null, -1, -1, -1);
    CityPropertyRuntime _cityRuntime = new();
    readonly Dictionary<string, bool> _cityHostRegistered = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="town"/> is a scoped City Property inside a non-player settlement rather than a player-built outpost.
    /// </summary>
    internal static bool IsCityProperty(PlayerTown town) => town.Number < 0;

    /// <summary>
    /// Whether <paramref name="number"/> is a negative City Property town number (never <see cref="TownStores.NoTown"/>).
    /// </summary>
    internal static bool IsCityPropertyNumber(int number) => number < 0 && number != TownStores.NoTown;

    /// <summary>
    /// Stable persisted identifier for a level <see cref="TownSite"/>.
    /// </summary>
    internal static string SiteStableId(TownSite site) =>
        !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : site.Town.Id;

    /// <summary>
    /// Allocates a collision-free negative runtime town number for a City Property at <paramref name="siteIndex"/> owned by
    /// <paramref name="ownerFaction"/>. Primary clan gets <c>-(siteIndex + 1)</c> (matching MeitouClient's Town Panel); additional clans in Free
    /// Clans multiplayer sharing the same city receive deterministic negative offsets.
    /// </summary>
    internal static int ComputeCityPropertyNumber(int siteIndex, int ownerFaction, IReadOnlySet<int> usedNumbers)
    {
        int baseNum = -(siteIndex + 1);
        if (!usedNumbers.Contains(baseNum) && baseNum != TownStores.NoTown) return baseNum;
        int secondary = baseNum - (Math.Max(0, ownerFaction) + 1) * 10000;
        while (usedNumbers.Contains(secondary) || secondary == TownStores.NoTown)
            secondary -= 10000;
        return secondary;
    }

    /// <summary>
    /// Whether <paramref name="living"/> is permitted on a bought building inside a scoped City Property (residents, guest inns, or nobody; no guard barracks).
    /// </summary>
    internal static bool IsAllowedCityLiving(Living living) => living is Living.Residents or Living.Guests or Living.Nobody;

    /// <summary>
    /// Whether <paramref name="kind"/> is permitted on a custom job inside a scoped City Property (indoor work, public town farming, logistics,
    /// medicine, steward duties, and rest; no guard/jailor/beast/outdoor mining/butcher duties).
    /// </summary>
    internal static bool IsAllowedCityCustomDuty(CustomDutyKind kind) => kind is
        CustomDutyKind.FirstAid
        or CustomDutyKind.Robotics
        or CustomDutyKind.Rescue
        or CustomDutyKind.Engineer
        or CustomDutyKind.DeliverMeals
        or CustomDutyKind.OperateMachine
        or CustomDutyKind.StandPost
        or CustomDutyKind.HaulStorage
        or CustomDutyKind.ModOffer
        or CustomDutyKind.HaulAllStorage
        or CustomDutyKind.FillWorkstations
        or CustomDutyKind.TownResearch
        or CustomDutyKind.TownFarming
        or CustomDutyKind.StewardDuties
        or CustomDutyKind.Incinerate
        or CustomDutyKind.Rest
        or CustomDutyKind.Bodyguard;

    void ClearCityPropertyRuntime()
    {
        _cityRuntimeKey = (null, -1, -1, -1);
        _cityRuntime = new CityPropertyRuntime();
        _cityHostRegistered.Clear();
    }

    void ClearCityPropertyState()
    {
        _cityProperties.Clear();
        _cityPropertyRev++;
        ClearCityPropertyRuntime();
    }

    /// <summary>
    /// Whether any human faction currently owns level building <paramref name="buildingKey"/> (preventing Free Clans multiplayer peers from treating
    /// another clan's purchased house as a public host-city work machine).
    /// </summary>
    bool IsBuildingOwnedByAnyHuman(World world, string buildingKey)
    {
        int count = _data.Factions.Count;
        for (int f = 0; f < count; f++)
            if (IsHumanFaction(world, f) && world.Fixtures.OwnsBuilding(buildingKey, f)) return true;
        foreach (var entry in _cityProperties.Values)
            if (entry.OwnerFaction >= count && IsHumanFaction(world, entry.OwnerFaction) && world.Fixtures.OwnsBuilding(buildingKey, entry.OwnerFaction))
                return true;
        return false;
    }

    /// <summary>
    /// Whether a level town building <paramref name="b"/> qualifies as a standing outdoor public operable town machine for a City Property.
    /// </summary>
    bool IsPublicCityWorkBuilding(World world, Meitou.Data.World.TownBuilding b)
    {
        if (_production is null) return false;
        if (IsBuildingOwnedByAnyHuman(world, b.Key)) return false;
        if (world.Fixtures.IsDestroyed(b)) return false;
        if (!string.IsNullOrEmpty(b.InsideOf)) return false;
        if (!world.Fixtures.IsPublic(b.Key)) return false;
        if (_production.Data(b.BuildingId) is not { } mdata) return false;
        if (!IsAssignableWorkMachine(mdata)) return false;
        if (mdata.Function == ObjectRanges.TurretFunction || mdata.Function == ShopCounterFunction || mdata.IsStorage) return false;
        return mdata.Farm is not null || mdata.IsProducer || mdata.IsCrafting;
    }

    /// <summary>
    /// Deterministic serial step (called from <see cref="SlowWorldSteps"/> alongside <see cref="EnsureTownNaturalResourceMachines"/>):
    /// materializes <c>townwork:</c> machines for standing outdoor public operable buildings in registered active City Properties so
    /// <see cref="EnsureCityPropertyRuntime"/> remains strictly read-only and never mutates world state from UI or command-gate threads.
    /// </summary>
    void EnsureCityPropertyPublicMachines(World world)
    {
        if (_cityProperties.Count == 0 || _production is null) return;

        bool anyCreated = false;
        var sitesById = new Dictionary<string, TownSite>(StringComparer.Ordinal);
        foreach (var site in _data.Sites)
        {
            string sid = SiteStableId(site);
            if (!string.IsNullOrEmpty(sid)) sitesById.TryAdd(sid, site);
        }

        foreach (var entry in _cityProperties.Values)
        {
            if (!entry.Active || !IsHumanFaction(world, entry.OwnerFaction)) continue;
            if (!sitesById.TryGetValue(entry.SiteId, out var townSite)) continue;
            bool registered = world.Fixtures.IsRegistered(townSite.Index);
            if (!_cityHostRegistered.TryGetValue(entry.Key, out bool prevReg) || prevReg != registered)
            {
                _cityHostRegistered[entry.Key] = registered;
                anyCreated = true;
            }
            if (!registered) continue;
            if (!TownOf(entry.Key).PublicTownJobs) continue;
            if (!world.Fixtures.OwnsPropertyIn(townSite.Index, entry.OwnerFaction)) continue;

            int hostFaction = _data.FactionOfSite(townSite.Index);
            bool hostHostile = hostFaction >= 0 && hostFaction != entry.OwnerFaction
                && (IsLiveEnemy(hostFaction, entry.OwnerFaction)
                    || (_aggro is not null && (_aggro.Relations.IsHostile(hostFaction, entry.OwnerFaction)
                        || _aggro.Relations.AtWar(hostFaction, entry.OwnerFaction))));
            if (hostHostile) continue;

            foreach (var b in townSite.Buildings)
            {
                if (!IsPublicCityWorkBuilding(world, b)) continue;
                string workId = Meitou.Simulation.Production.ProductionSystem.TownWorkId(b);
                if (world.Machines.Find(workId) is null && _production.TownWork(world, b, hostFaction) is not null)
                    anyCreated = true;
            }
        }

        if (anyCreated)
        {
            _cityPropertyRev++;
            InvalidateWorldIndex();
            _dirty = true;
        }
    }

    /// <summary>
    /// Whether the host NPC settlement for City Property <paramref name="townKey"/> is currently unregistered (not yet streamed in or mid-load).
    /// Used to avoid pruning public town job holders and custom-job duties while the host city's fixtures and machines are not yet loaded.
    /// </summary>
    bool IsCityPropertyHostUnregistered(World world, string townKey)
    {
        if (!_cityProperties.TryGetValue(townKey, out var entry) || !entry.Active) return true;
        foreach (var site in _data.Sites)
        {
            if (string.Equals(SiteStableId(site), entry.SiteId, StringComparison.Ordinal))
                return !world.Fixtures.IsRegistered(site.Index);
        }
        return true;
    }

    /// <summary>
    /// Rebuilds the per-tick/revision read-only runtime index of active City Properties, their owned buildings, indoor furniture bindings, and
    /// already-materialized public town machines. Zero-cost early return when no City Properties exist in this save; never mutates world state.
    /// </summary>
    CityPropertyRuntime EnsureCityPropertyRuntime(World world)
    {
        if (world.Characters.Phase == TablePhase.Parallel)
            return _cityRuntime;

        if (_cityProperties.Count == 0)
        {
            if (_cityRuntime.ActiveList.Count > 0) ClearCityPropertyRuntime();
            return _cityRuntime;
        }

        var key = (world, world.Tick, world.Buildings.Revision, _cityPropertyRev);
        if (_cityRuntimeKey == key) return _cityRuntime;

        var rt = new CityPropertyRuntime();
        var usedNumbers = new HashSet<int>();

        // Index level sites by stable id once per rebuild.
        var sitesById = new Dictionary<string, TownSite>(StringComparer.Ordinal);
        foreach (var site in _data.Sites)
        {
            string sid = SiteStableId(site);
            if (!string.IsNullOrEmpty(sid)) sitesById.TryAdd(sid, site);
        }

        foreach (var entry in _cityProperties.Values)
        {
            if (!entry.Active || !IsHumanFaction(world, entry.OwnerFaction)) continue;
            if (!sitesById.TryGetValue(entry.SiteId, out var townSite)) continue;
            // While the host city's zone has not streamed into FixtureRegistry yet (e.g. on save load or while off-screen),
            // OwnsPropertyIn returns false even though the player still owns buildings there. Keep the City Property proxy
            // active until the host city is registered, so save reloads never turn back incoming applicants or hide the property.
            bool hostRegistered = world.Fixtures.IsRegistered(townSite.Index);
            if (hostRegistered && !world.Fixtures.OwnsPropertyIn(townSite.Index, entry.OwnerFaction)) continue;

            int num = ComputeCityPropertyNumber(townSite.Index, entry.OwnerFaction, usedNumbers);
            usedNumbers.Add(num);

            float maxOwnedDist = 0f;
            foreach (var b in townSite.Buildings)
            {
                if (!world.Fixtures.OwnsBuilding(b.Key, entry.OwnerFaction)) continue;
                float dx = b.Position.X - townSite.Position.X;
                float dz = b.Position.Z - townSite.Position.Z;
                float d = MathF.Sqrt(dx * dx + dz * dz);
                if (d > maxOwnedDist) maxOwnedDist = d;
            }

            // Index already-materialized standing outdoor public operable town machines in non-hostile host cities (strictly read-only).
            List<BuildSite>? publicMachines = null;
            bool allowPublic = TownOf(entry.Key).PublicTownJobs;
            int hostFaction = _data.FactionOfSite(townSite.Index);
            bool hostHostile = hostFaction >= 0 && hostFaction != entry.OwnerFaction
                && (IsLiveEnemy(hostFaction, entry.OwnerFaction)
                    || (_aggro is not null && (_aggro.Relations.IsHostile(hostFaction, entry.OwnerFaction)
                        || _aggro.Relations.AtWar(hostFaction, entry.OwnerFaction))));
            if (allowPublic && !hostHostile && _production is not null && world.Fixtures.IsRegistered(townSite.Index))
            {
                foreach (var b in townSite.Buildings)
                {
                    if (!IsPublicCityWorkBuilding(world, b)) continue;
                    string workId = Meitou.Simulation.Production.ProductionSystem.TownWorkId(b);
                    if (world.Machines.Find(workId) is null) continue;

                    float pdx = b.Position.X - townSite.Position.X;
                    float pdz = b.Position.Z - townSite.Position.Z;
                    float pd = MathF.Sqrt(pdx * pdx + pdz * pdz);
                    if (pd > maxOwnedDist) maxOwnedDist = pd;

                    var pubShell = new BuildSite
                    {
                        Id = workId,
                        Record = b.BuildingId,
                        Name = _data.Db.Find(b.BuildingId)?.Name ?? b.Name,
                        Position = b.Position,
                        Owner = hostFaction,
                        Complete = true,
                        Destroyed = false,
                        Public = true,
                        Materials = [],
                        LevelTown = townSite.Town,
                    };
                    (publicMachines ??= []).Add(pubShell);
                    rt.ShellsByKey[workId] = pubShell;
                }
                if (publicMachines is { Count: > 1 })
                    publicMachines.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            }

            var proxy = new PlayerTown
            {
                Number = num,
                Name = townSite.Town.ShownName(),
                Position = townSite.Position,
                Override = MathF.Max(MathF.Max(townSite.Town.Radius, 400f), maxOwnedDist + 160f),
                Owner = entry.OwnerFaction,
                Public = townSite.Town.IsPublic,
            };
            proxy.ModTags[ModId] = OnPrefix + entry.Key;

            rt.ByNumber[num] = proxy;
            rt.SiteIndexByNumber[num] = townSite.Index;
            rt.ByKey[entry.Key] = proxy;
            if (publicMachines is { Count: > 0 }) rt.PublicMachinesByTown[num] = publicMachines;
            rt.ActiveList.Add((proxy, entry));

            foreach (var b in townSite.Buildings)
            {
                if (!world.Fixtures.OwnsBuilding(b.Key, entry.OwnerFaction)) continue;
                rt.SiteToTown[b.Key] = num;
                rt.OwnedHosts.Add((b.Key, b.InstanceId, b.Position, entry.OwnerFaction, num));

                if (world.Buildings.Find(b.Key) is null)
                {
                    bool pub = world.Fixtures.PublicOf(b.Key) ?? false;
                    var shell = new BuildSite
                    {
                        Id = b.Key,
                        Record = b.BuildingId,
                        Name = b.Name,
                        Position = b.Position,
                        Owner = entry.OwnerFaction,
                        Complete = true,
                        Destroyed = false,
                        Public = pub,
                        Materials = [],
                        CustomName = EngineHooks.FixtureCustomName(world.Fixtures, b.Key),
                        LevelTown = townSite.Town,
                    };
                    rt.ShellsByKey[b.Key] = shell;
                }
            }
        }

        // Bind player-owned indoor furniture placed inside bought city buildings (handling both canonical b.Key and bare b.InstanceId parents).
        if (rt.OwnedHosts.Count > 0)
        {
            foreach (var site in world.Buildings.All)
            {
                if (site.Town > 0 || string.IsNullOrEmpty(site.Parent) || !IsHumanFaction(world, site.Owner)) continue;
                if (TryMatchCityHost(rt.OwnedHosts, site, out int hostTown, out string hostKey))
                {
                    rt.SiteToTown[site.Id] = hostTown;
                    rt.FurnitureCanonicalHost[site.Id] = hostKey;
                }
            }
        }

        _cityRuntime = rt;
        _cityRuntimeKey = key;
        return rt;
    }

    static bool TryMatchCityHost(
        List<(string HostKey, string InstanceId, Vector3 Pos, int OwnerFaction, int TownNumber)> hosts,
        BuildSite furniture,
        out int townNumber,
        out string canonicalHostKey)
    {
        string parent = furniture.Parent!;
        const float maxDistSq = 250f * 250f;
        for (int i = 0; i < hosts.Count; i++)
        {
            var h = hosts[i];
            if (h.OwnerFaction != furniture.Owner) continue;
            if (string.Equals(parent, h.HostKey, StringComparison.Ordinal))
            {
                townNumber = h.TownNumber;
                canonicalHostKey = h.HostKey;
                return true;
            }
            if (!string.IsNullOrEmpty(h.InstanceId) && string.Equals(parent, h.InstanceId, StringComparison.Ordinal))
            {
                float dx = furniture.Position.X - h.Pos.X;
                float dz = furniture.Position.Z - h.Pos.Z;
                if (dx * dx + dz * dz <= maxDistSq)
                {
                    townNumber = h.TownNumber;
                    canonicalHostKey = h.HostKey;
                    return true;
                }
            }
        }
        townNumber = 0;
        canonicalHostKey = "";
        return false;
    }

    /// <summary>
    /// Resolves any managed town number: positive player outpost via <c>world.Buildings.FindTown</c>, or negative active City Property proxy.
    /// </summary>
    PlayerTown? FindTownByNumber(World world, int number)
    {
        if (number > 0) return world.Buildings.FindTown(number);
        if (number < 0 && number != TownStores.NoTown && _cityProperties.Count > 0)
            return EnsureCityPropertyRuntime(world).ByNumber.GetValueOrDefault(number);
        return null;
    }

    /// <summary>
    /// Resolves a building <see cref="BuildSite"/> from <c>world.Buildings</c>, falling back to a synthesized shell for an intact bought city house.
    /// </summary>
    BuildSite? FindSiteOrShell(World world, string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (world.Buildings.Find(id) is { } real) return real;
        if (_cityProperties.Count > 0 && EnsureCityPropertyRuntime(world).ShellsByKey.TryGetValue(id, out var shell))
            return shell;
        return null;
    }

    /// <summary>
    /// Resolves the canonical parent building key for <paramref name="site"/> (turning a bare level instance id on indoor city furniture into its
    /// zone-qualified <c>b.Key</c>).
    /// </summary>
    string? ResolveCanonicalParentKey(World world, BuildSite site)
    {
        if (string.IsNullOrEmpty(site.Parent)) return null;
        var rt = _cityProperties.Count > 0 ? EnsureCityPropertyRuntime(world) : _cityRuntime;
        if (rt.FurnitureCanonicalHost.TryGetValue(site.Id, out string? canon)) return canon;
        return site.Parent;
    }

    /// <summary>
    /// Resolves the parent building (<see cref="BuildSite"/> or bought city shell) of <paramref name="site"/>.
    /// </summary>
    BuildSite? FindParentSiteOrShell(World world, BuildSite site)
    {
        string? parentKey = ResolveCanonicalParentKey(world, site);
        return string.IsNullOrEmpty(parentKey) ? null : FindSiteOrShell(world, parentKey);
    }

    /// <summary>
    /// The level <see cref="TownSite.Index"/> for a City Property town number, or <c>-1</c> for player outposts.
    /// </summary>
    int CitySiteIndexOf(World world, int townNumber) =>
        townNumber < 0 && _cityProperties.Count > 0
            ? EnsureCityPropertyRuntime(world).SiteIndexByNumber.GetValueOrDefault(townNumber, -1)
            : -1;

    /// <summary>
    /// Multiplayer authorization gate for <see cref="SetCityProperty"/>: requires faction Owner/Leader standing and ownership of at least one
    /// building in that city (when enabling) or ownership of the active City Property (when disabling).
    /// </summary>
    bool CanToggleCityProperty(World world, SetCityProperty cmd, MpBridge.SeatInfo seat)
    {
        if (!seat.FactionExists || !seat.Leads) return false;
        if (cmd.On)
        {
            int siteIndex = -cmd.TownNumber - 1;
            if (cmd.TownNumber >= 0 || siteIndex < 0 || siteIndex >= _data.Sites.Count) return false;
            return world.Fixtures.OwnsPropertyIn(siteIndex, seat.FactionIndex);
        }
        return FindTownByNumber(world, cmd.TownNumber) is { } town && IsCityProperty(town) && town.Owner == seat.FactionIndex;
    }

    void ApplySetCityProperty(World world, SetCityProperty cmd)
    {
        int ownerFaction = MpBridge.CommandSeat(cmd) > 0 ? SeatOf(world, cmd).FactionIndex : world.Player.Faction;
        if (!IsHumanFaction(world, ownerFaction)) return;

        if (cmd.On)
        {
            int siteIndex = -cmd.TownNumber - 1;
            if (cmd.TownNumber >= 0 || siteIndex < 0 || siteIndex >= _data.Sites.Count) return;
            if (!world.Fixtures.OwnsPropertyIn(siteIndex, ownerFaction)) return;

            var townSite = _data.Sites[siteIndex];
            string sid = SiteStableId(townSite);
            CityPropertyEntry? existing = null;
            foreach (var e in _cityProperties.Values)
            {
                if (e.OwnerFaction == ownerFaction && string.Equals(e.SiteId, sid, StringComparison.Ordinal))
                {
                    existing = e;
                    break;
                }
            }

            bool isNew = false;
            if (existing is not null)
            {
                if (existing.Active) return;
                existing.Active = true;
            }
            else
            {
                isNew = true;
                string key = $"city:{++_serial}";
                existing = new CityPropertyEntry
                {
                    Key = key,
                    SiteId = sid,
                    OwnerFaction = ownerFaction,
                    Active = true,
                };
                _cityProperties[key] = existing;
            }

            _cityPropertyRev++;
            InvalidateWorldIndex();
            var state = TownOf(existing.Key);
            state.Open = false;
            if (isNew) state.Cap = 12;
            state.Tell(world.GameHours, $"{ActorPrefix(world, cmd)}managed city property opened in {townSite.Town.ShownName()}");
            Log($"{townSite.Town.ShownName()}: city property {existing.Key} turned on (faction {ownerFaction})");
            _dirty = true;
            return;
        }

        // Turn off an active City Property cleanly (preserving saved rules, marks, and settings if re-enabled later).
        var activeTown = FindTownByNumber(world, cmd.TownNumber);
        if (activeTown is null || !IsCityProperty(activeTown) || activeTown.Owner != ownerFaction) return;
        string? keyOff = KeyOf(activeTown);
        if (keyOff is null || !_cityProperties.TryGetValue(keyOff, out var entryOff) || !entryOff.Active) return;

        var stateOff = TownOf(keyOff);
        foreach (var g in _groups.Values.Where(g => g.Town == keyOff).ToList())
            Release(world, g, stateOff, "turned back: city property turned off");
        CancelCityPropertyShopper(world, keyOff);
        CancelNpcMealWalksForTown(world, keyOff);
        WakeCityInnGuestsIn(world, townKey: keyOff);
        ReturnLentForTown(world, keyOff, "city property turned off");
        var table = world.Characters;
        foreach (var (rid, res) in _residents)
        {
            if (res.Town != keyOff) continue;
            var c = world.LastingIds.Find(new LastingId(rid));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold
                && (cold.Orders & Meitou.Simulation.Player.CharacterOrders.Passive) != 0)
            {
                cold.Orders &= ~Meitou.Simulation.Player.CharacterOrders.Passive;
                Meitou.Simulation.Ai.DecisionSystem.Request(cold);
            }
        }
        foreach (var id in _residents.Where(p => p.Value.Town == keyOff).Select(p => p.Key).ToList())
            ClearOtherRoles(world, id);
        entryOff.Active = false;
        _cityPropertyRev++;
        InvalidateWorldIndex();
        Log($"{activeTown.Name}: city property {keyOff} turned off");
        _dirty = true;
    }

    void ApplySetPublicTownJobs(World world, SetPublicTownJobs cmd)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsCityProperty(town) || !IsFiefdom(world, town) || KeyOf(town) is not { } key)
            return;
        var state = TownOf(key);
        if (state.PublicTownJobs == cmd.On) return;
        state.PublicTownJobs = cmd.On;
        if (!cmd.On)
        {
            foreach (var (id, h) in _holders.Where(p => p.Value.Town == key && Meitou.Simulation.Production.ProductionSystem.IsTownWork(p.Value.Site)).ToList())
                LosePost(world, id, h, _residents.GetValueOrDefault(id), town);
        }
        _cityPropertyRev++;
        InvalidateWorldIndex();
        if (!cmd.On) PruneCustomJobs(world);
        state.Tell(world.GameHours, $"{ActorPrefix(world, cmd)}public town jobs {(cmd.On ? "enabled" : "disabled")}");
        Log($"{town.Name}: public town jobs {(cmd.On ? "enabled" : "disabled")}");
        _dirty = true;
    }

    void WriteCityProperties(BinaryWriter w)
    {
        w.Write(_cityProperties.Count);
        foreach (var entry in _cityProperties.Values)
        {
            w.Write(entry.Key);
            w.Write(entry.SiteId);
            w.Write(entry.OwnerFaction);
            w.Write(entry.Active);
        }
    }

    void ReadCityProperties(BinaryReader r)
    {
        _cityProperties.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string key = r.ReadString();
            string siteId = r.ReadString();
            int owner = r.ReadInt32();
            bool active = r.ReadBoolean();
            _cityProperties[key] = new CityPropertyEntry
            {
                Key = key,
                SiteId = siteId,
                OwnerFaction = owner,
                Active = active,
            };
        }
        _cityPropertyRev++;
        ClearCityPropertyRuntime();
    }

    void HashCityProperties(ref StateHasher h)
    {
        h.Add(_cityProperties.Count + 4400);
        foreach (var entry in _cityProperties.Values)
        {
            h.Add(Rng.StableHash(entry.Key));
            h.Add(Rng.StableHash(entry.SiteId));
            h.Add(entry.OwnerFaction);
            h.Add(entry.Active ? 1 : 0);
        }
    }
}
