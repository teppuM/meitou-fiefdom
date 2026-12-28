using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Who lives in a building of a Fiefdom town.
/// </summary>
public enum Living : byte
{
    /// <summary>Nobody the town places.</summary>
    Nobody,

    /// <summary>Settlers, one per bed.</summary>
    Residents,

    /// <summary>The town's guards, one per bed.</summary>
    Guards,

    /// <summary>Travelling visitors staying the night in an open public building.</summary>
    Guests,
}

/// <summary>
/// Sets who lives in the player's building <paramref name="Site"/>: residents, guards, guests or nobody the town places. Automatically
/// relocates existing residents or guards into other homes or guardhouses with room, or refuses cleanly when not enough room exists.
/// </summary>
public sealed record SetLiving(string Site, Living Living) : SimCommand, IPausedCommand;

/// <summary>
/// Sets a guardhouse's duty: watching the gates (<paramref name="Gate"/>) or patrolling the town.
/// </summary>
public sealed record SetDuty(string Site, bool Gate) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sends one guard back to live as a resident (in a home with a free bed).
/// </summary>
public sealed record ReleaseGuard(CharacterId Character) : SettlerCommand, IPausedCommand
{
    /// <summary>Optional lasting id fallback when taking an unloaded/missing guard off duty.</summary>
    public ulong LastingId { get; init; }
}

/// <summary>
/// Appoints <paramref name="Character"/> as the guard captain of <paramref name="Town"/> (or clears the captain when <see cref="CharacterId.None"/>).
/// </summary>
public sealed record AppointCaptain(int Town, CharacterId Character) : SettlerCommand, IPausedCommand;

/// <summary>
/// One guardhouse of a town: its building, its beds, its duty and the guard squads living there (Fiefdom's own plus any lent guard squads).
/// </summary>
sealed class Guardhouse
{
    public required BuildSite Site { get; init; }
    public required int Beds { get; init; }
    public required bool Gate { get; init; }
    public Squad? OwnSquad { get; set; }
    public List<Squad> Squads { get; } = [];
    public int Members { get; set; }
    public int BedUsers { get; set; }
    public int Free => Math.Max(0, Beds - BedUsers);
}

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The guard squads' packages. Patrolling the town is Fiefdom's own (in Fiefdom.mod: the game's town guard day with "Patrol hometown" by
    /// day, first aid, fighting inside the town, bed at night); without Fiefdom's data the game's "Guard town no shifts 24hr", which stands guard
    /// in the guardhouse by day instead. Watching the gates is the game's "Gate guard -no turrets" (the leader mans a gate, the others stand guard
    /// in town; fighting inside the town, first aid, alarms).
    /// </summary>
    public const string OwnPatrolPackage = "4-Fiefdom.mod", GamePatrolPackage = "62853-rebirth.mod", GatePackage = "52279-rebirth.mod";

    /// <summary>
    /// The package patrol guards run: Fiefdom's own when its data is loaded, else the game's.
    /// </summary>
    string PatrolPackage => _data.Db.Find(OwnPatrolPackage) is not null ? OwnPatrolPackage : GamePatrolPackage;

    /// <summary>
    /// A guard squad's tag value starts with this, then its guardhouse's building id.
    /// </summary>
    const string GuardTag = "guards:";

    /// <summary>
    /// A guard line's legacy key prefix (pre-0.6.1 per-guardhouse line).
    /// </summary>
    public const string GuardLine = "guards|";

    /// <summary>
    /// Town-wide Patrol guards Work tab line prefix (<c>patrol-guards|&lt;town key&gt;</c>).
    /// </summary>
    public const string PatrolGuardLine = "patrol-guards|";

    /// <summary>
    /// Per-gate Gate guards Work tab line prefix (<c>gate-guards|&lt;gate site id&gt;</c>).
    /// </summary>
    public const string GateGuardLine = "gate-guards|";

    /// <summary>
    /// Fiefdom's claimed job row for standing on flanking guard duty inside a finished wall gate. Permanent: never renumber.
    /// </summary>
    public const int GateGuardRow = 7324;

    /// <summary>
    /// Per-shift gate-guard capacity for <paramref name="gateId"/> in <paramref name="townKey"/>, honoring any player-set <see cref="SetLinePlaces"/>
    /// cap clamped to <c>0..GuardsPerGate</c>.
    /// </summary>
    int EffectiveGatePlaces(string townKey, string gateId) =>
        PlacesLimit(townKey, GateGuardLine + gateId) is { } lim
            ? Math.Clamp(lim, 0, GuardsPerGate)
            : GuardsPerGate;

    /// <summary>
    /// Total town patrol guard cap after applying any player-set <see cref="SetLinePlaces"/> cap clamped to <c>TownState.Cap</c> (scaled for
    /// <see cref="Hours.TwoShifts"/>). Returns <see cref="int.MaxValue"/> when unlimited.
    /// </summary>
    int EffectivePatrolGuardPlaces(string townKey)
    {
        string patrolLineKey = PatrolGuardLine + townKey;
        if (PlacesLimit(townKey, patrolLineKey) is not { } lim) return int.MaxValue;
        int perShift = Math.Clamp(lim, 0, Math.Max(0, TownOf(townKey).Cap));
        return perShift * (HoursOf(townKey, patrolLineKey) == Hours.TwoShifts ? 2 : 1);
    }

    /// <summary>
    /// Maximum gate guards assigned to a single finished wall gate (two flanking left, two flanking right on the inside).
    /// </summary>
    public const int GuardsPerGate = 4;

    /// <summary>
    /// Active on-shift gate-guard flanking posts by lasting id (not saved; rebuilt while on shift so <see cref="GateGuardRow"/> holds the post
    /// without <c>Patrol hometown</c> pulling gate guards away).
    /// </summary>
    readonly Dictionary<ulong, (Vector3 Spot, float OutYaw)> _gatePostActive = [];

    /// <summary>
    /// Short retry backoff (world tick) after a gate-post walk fails pathfinding, by lasting id. Not saved.
    /// </summary>
    readonly Dictionary<ulong, long> _gateRetry = [];

    /// <summary>
    /// Patrol guards by lasting id -> town key (saved from format 29).
    /// </summary>
    readonly SortedDictionary<ulong, string> _patrolGuards = [];

    /// <summary>
    /// Gate guards by lasting id -> (town key, gate site id) (saved from format 29).
    /// </summary>
    readonly SortedDictionary<ulong, (string Town, string Gate)> _gateGuards = [];

    /// <summary>
    /// Whether a resident is a town guard (patrol guard or gate guard).
    /// </summary>
    bool IsGuard(ulong id) => _patrolGuards.ContainsKey(id) || _gateGuards.ContainsKey(id);

    /// <summary>
    /// Whether a resident is assigned as a gate guard.
    /// </summary>
    bool IsGateGuard(ulong id) => _gateGuards.ContainsKey(id);

    /// <summary>
    /// Every living guard squad in <paramref name="town"/> (both barracks-housed and resident-housed guards, plus lent guard squads), sorted by id.
    /// </summary>
    List<Squad> AllGuardSquads(World world, PlayerTown town)
    {
        var list = new List<Squad>();
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Faction != town.Owner || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (ParseRobotSquadTown(tag, out bool rg) is { } rtk)
            {
                if (rg && rtk == KeyOf(town)) list.Add(squad);
                continue;
            }
            if (ParseGuardSite(tag) is not { } siteId) continue;
            if (world.Buildings.Find(siteId) is not { } site || TownOf(world, site) != town.Number) continue;
            list.Add(squad);
        }
        list.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return list;
    }

    /// <summary>
    /// Complete, standing player-owned wall gates in <paramref name="town"/>, sorted deterministically by building id.
    /// </summary>
    List<BuildSite> FinishedGates(World world, PlayerTown town)
    {
        var list = new List<BuildSite>();
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteGates)
        {
            if (!site.Ruined && GateRecords.Contains(site.Record)) list.Add(site);
        }
        list.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return list;
    }

    /// <summary>
    /// Moves any saved gate guard assigned to a building that is not a real wall gate (for example a walkway or tower loaded from an older save)
    /// to town patrol guards and drops the gate guard row so they keep guarding the town instead of crowding a walkway.
    /// </summary>
    void CleanNonGateGuards(World world)
    {
        if (_gateGuards.Count == 0) return;
        var table = world.Characters;
        int moved = 0;
        foreach (var (id, info) in _gateGuards.ToList())
        {
            if (world.Buildings.Find(info.Gate) is not { } gsite || GateRecords.Contains(gsite.Record)) continue;
            _gateGuards.Remove(id);
            _patrolGuards[id] = info.Town;
            _gatePostActive.Remove(id);
            _gateRetry.Remove(id);
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold)
                DropGateGuardJob(world, slot, cold);
            moved++;
        }
        if (moved > 0)
        {
            _dirty = true;
            Log($"migrated {moved} gate guard(s) off non-gate structure(s) to patrol guards");
        }
    }

    /// <summary>
    /// Sets who lives in a building, when it is the player's, stands in a Fiefdom town and can take rules. When residents or guards are still tied
    /// to the building and cannot stay under the new rule, automatically relocates them to other eligible homes or guardhouses in town with room;
    /// if there is not enough room elsewhere (or a lent squad is anchored there), refuses with a specific explanation.
    /// </summary>
    void Apply(World world, SetLiving command)
    {
        if (OwnedInTown(world, command.Site) is not { } site || !RuleRecords.Contains(site.Record)) return;
        int townNumber = TownOf(world, site);
        if (FindTownByNumber(world, townNumber) is not { } town || KeyOf(town) is not { } townKey) return;
        if (IsCityProperty(town) && !IsAllowedCityLiving(command.Living)) return;

        var rules = _rules.GetValueOrDefault(site.Id);
        bool wasGuards = (rules & BuildingRule.Guards) != 0;
        bool wasResidents = (rules & BuildingRule.Residents) != 0;
        bool wasGuests = (rules & BuildingRule.Guests) != 0;
        var current = wasGuests ? Living.Guests : wasGuards ? Living.Guards : wasResidents ? Living.Residents : Living.Nobody;
        if (current == command.Living) return;

        string siteName = EngineHooks.SiteDisplayName(site);

        // Lent squads are anchored to their agreed building and cannot be silently moved elsewhere.
        var homeSquads = HomeSquadsOf(world, site.Id);
        var guardSquads = GuardSquadsOf(world, site.Id);
        bool lentHome = homeSquads.Any(s => IsLentSquad(s.Id) && LivingIn(world, s) > 0);
        bool lentGuard = guardSquads.Any(s => IsLentSquad(s.Id) && LivingIn(world, s) > 0);
        if ((lentHome && command.Living != Living.Residents)
            || (lentGuard && command.Living is not (Living.Guards or Living.Residents)))
        {
            PostFactionMessage(world, site.Owner, $"A lent squad still lives in the {siteName}: recall it before changing who lives here.");
            return;
        }

        var table = world.Characters;
        var kept = world.LastingIds.KeptIds();
        var movingResidents = new List<(ulong Id, Resident Res, CharacterId Cid, int Slot, bool Robot)>();
        var movingGuards = new List<(ulong Id, Resident Res, CharacterId Cid, int Slot, bool Robot)>();
        int unlinkedLiving = 0;

        foreach (var (id, res) in _residents)
        {
            if (res.Home != site.Id || res.Town != townKey) continue;
            var cid = world.LastingIds.Find(new LastingId(id));
            int slot = -1;
            bool alive = !cid.IsNone && table.TryResolveNext(cid, out slot) && table.Next[slot].Alive
                && table.Cold(slot) is { Medical.Dead: false };
            if (!alive && !kept.Contains(new LastingId(id))) continue;

            bool robot = alive && table.Cold(slot) is { } cold && IsRobot(cold);
            bool guard = IsGuard(id) || IsGuardClassCustomHolder(id);
            if (guard)
            {
                // Guards may stay when switching between Guards and Residents (fallback-housed guards).
                if (command.Living is not (Living.Guards or Living.Residents))
                    movingGuards.Add((id, res, cid, slot, robot));
            }
            else
            {
                if (command.Living != Living.Residents)
                    movingResidents.Add((id, res, cid, slot, robot));
            }
        }

        // Check for any non-lent living squad member still inside home:<site> or guards:<site> (including overflow chunks) who is not in _residents.
        var ownHomeSquads = homeSquads.Where(s => !IsLentSquad(s.Id)).ToList();
        var ownGuardSquads = guardSquads.Where(s => !IsLentSquad(s.Id)).ToList();
        if (command.Living != Living.Residents)
        {
            foreach (var hsq in ownHomeSquads)
            {
                foreach (var m in hsq.Members)
                    if (table.TryResolveNext(m, out int ms) && table.Next[ms].Alive
                        && (table.Cold(ms) is not { LastingId.IsNone: false } mc || !_residents.ContainsKey(mc.LastingId.Value)))
                        unlinkedLiving++;
            }
        }
        if (command.Living is not (Living.Guards or Living.Residents))
        {
            foreach (var gsq in ownGuardSquads)
            {
                foreach (var m in gsq.Members)
                    if (table.TryResolveNext(m, out int ms) && table.Next[ms].Alive
                        && (table.Cold(ms) is not { LastingId.IsNone: false } mc || !_residents.ContainsKey(mc.LastingId.Value)))
                        unlinkedLiving++;
            }
        }
        if (unlinkedLiving > 0)
        {
            PostFactionMessage(world, site.Owner, $"{unlinkedLiving} town member(s) still live in the {siteName}: wait for them to move out first.");
            return;
        }

        // Plan relocations transactionally before mutating any state so a failed check leaves everything untouched.
        // HomeSquad and GuardSquad automatically spill into overflow squads when a chunk fills, so bed capacity governs placement.
        var oldHomeIds = new HashSet<int>(ownHomeSquads.Select(s => s.Id));
        var oldGuardIds = new HashSet<int>(ownGuardSquads.Select(s => s.Id));
        var otherHomes = Homes(world, town).Where(h => h.Site.Id != site.Id).ToList();
        var otherBarracks = Guardhouses(world, town).Where(h => h.Site.Id != site.Id).ToList();
        var homeFree = otherHomes.Select(h => Math.Max(0, h.Free)).ToArray();
        var homeMembers = otherHomes.Select(h => h.Members).ToArray();
        var barracksFree = otherBarracks.Select(h => Math.Max(0, h.Free)).ToArray();
        var barracksMembers = otherBarracks.Select(h => h.Members).ToArray();

        int organicResNeeded = 0, robotResNeeded = 0;
        foreach (var item in movingResidents)
        {
            if (item.Robot) robotResNeeded++; else organicResNeeded++;
        }

        var residentPlan = new List<(ulong Id, Resident Res, CharacterId Cid, int Slot, Home Dest, bool NeedsMove)>(movingResidents.Count);
        foreach (var item in movingResidents)
        {
            bool needsMove = !item.Cid.IsNone && item.Slot >= 0 && table.Cold(item.Slot) is { } rc
                && oldHomeIds.Contains(rc.SquadId);
            int pick = -1;
            if (item.Robot)
            {
                int bestMembers = int.MaxValue;
                for (int i = 0; i < otherHomes.Count; i++)
                {
                    if (homeMembers[i] < bestMembers) { bestMembers = homeMembers[i]; pick = i; }
                }
            }
            else
            {
                for (int i = 0; i < otherHomes.Count; i++)
                {
                    if (homeFree[i] <= 0) continue;
                    pick = i;
                    break;
                }
            }
            if (pick < 0)
            {
                int totalFree = otherHomes.Sum(h => Math.Max(0, h.Free));
                string detail = otherHomes.Count == 0
                    ? "there is no other Residents home in town"
                    : $"other Residents homes only have {totalFree} free bed(s)";
                string breakdown = organicResNeeded > 0 && robotResNeeded > 0
                    ? $" ({organicResNeeded} needing beds, {robotResNeeded} robot(s))"
                    : robotResNeeded > 0 ? $" ({robotResNeeded} robot(s))"
                    : "";
                PostFactionMessage(world, site.Owner,
                    $"{movingResidents.Count} resident(s){breakdown} still live in the {siteName}, and {detail}: mark another Residents home with beds or evict them first.");
                return;
            }
            if (!item.Robot) homeFree[pick]--;
            homeMembers[pick]++;
            residentPlan.Add((item.Id, item.Res, item.Cid, item.Slot, otherHomes[pick], needsMove));
        }

        var guardPlan = new List<(ulong Id, Resident Res, CharacterId Cid, int Slot, BuildSite DestSite, Home? DestHome, bool IsBarracks, bool NeedsMove)>(movingGuards.Count);
        foreach (var item in movingGuards)
        {
            bool needsMove = !item.Cid.IsNone && item.Slot >= 0 && table.Cold(item.Slot) is { } gc
                && (oldGuardIds.Contains(gc.SquadId) || oldHomeIds.Contains(gc.SquadId));
            BuildSite? destSite = null;
            Home? destHome = null;
            bool isBarracks = false;
            if (item.Robot)
            {
                int bPick = -1, bestM = int.MaxValue;
                for (int i = 0; i < otherBarracks.Count; i++)
                {
                    if (barracksMembers[i] < bestM) { bestM = barracksMembers[i]; bPick = i; }
                }
                if (bPick >= 0)
                {
                    barracksMembers[bPick]++;
                    destSite = otherBarracks[bPick].Site;
                    isBarracks = true;
                }
                else
                {
                    int hPick = -1; bestM = int.MaxValue;
                    for (int i = 0; i < otherHomes.Count; i++)
                    {
                        if (homeMembers[i] < bestM) { bestM = homeMembers[i]; hPick = i; }
                    }
                    if (hPick >= 0)
                    {
                        homeMembers[hPick]++;
                        destSite = otherHomes[hPick].Site;
                        destHome = otherHomes[hPick];
                    }
                }
            }
            else
            {
                for (int i = 0; i < otherBarracks.Count; i++)
                {
                    if (barracksFree[i] <= 0) continue;
                    barracksFree[i]--;
                    barracksMembers[i]++;
                    destSite = otherBarracks[i].Site;
                    isBarracks = true;
                    break;
                }
                if (destSite is null)
                {
                    for (int i = 0; i < otherHomes.Count; i++)
                    {
                        if (homeFree[i] <= 0) continue;
                        homeFree[i]--;
                        homeMembers[i]++;
                        destSite = otherHomes[i].Site;
                        destHome = otherHomes[i];
                        break;
                    }
                }
            }
            if (destSite is null)
            {
                PostFactionMessage(world, site.Owner,
                    $"{movingGuards.Count} guard(s) still live in the {siteName} and no other guardhouse or Residents home has room: add beds elsewhere or take them off guard duty first.");
                return;
            }
            guardPlan.Add((item.Id, item.Res, item.Cid, item.Slot, destSite, destHome, isBarracks, needsMove));
        }

        // Execute planned relocations with rollback on any unexpected squad-move failure before committing _residents or _rules.
        var executed = new List<(ulong Id, Resident PrevRes, CharacterId Cid, Squad? OldSq)>();
        Squad? firstDestHomeSq = null;
        Squad? firstDestGuardSq = null;
        bool moveFailed = false;

        foreach (var (id, res, cid, slot, dest, needsMove) in residentPlan)
        {
            Squad? prevSq = null;
            if (needsMove && !cid.IsNone && slot >= 0 && table.Cold(slot) is { } cold)
            {
                prevSq = world.Squads.Find(cold.SquadId);
                var newSq = HomeSquad(world, town, dest);
                if (newSq is null || (newSq.Id != cold.SquadId && !MoveTo(world, cid, newSq)))
                {
                    moveFailed = true;
                    break;
                }
                firstDestHomeSq ??= newSq;
            }
            executed.Add((id, res, cid, prevSq));
            _residents[id] = res with { Home = dest.Site.Id };
        }
        if (!moveFailed)
        {
            foreach (var (id, res, cid, slot, destSite, destHome, isBarracks, needsMove) in guardPlan)
            {
                Squad? prevSq = null;
                if (needsMove && !cid.IsNone && slot >= 0 && table.Cold(slot) is { } cold)
                {
                    prevSq = world.Squads.Find(cold.SquadId);
                    var newSq = isBarracks
                        ? GuardSquad(world, town, destSite)
                        : destHome is not null ? HomeSquad(world, town, destHome) : GuardSquad(world, town, destSite);
                    if (newSq is null || (newSq.Id != cold.SquadId && !MoveTo(world, cid, newSq)))
                    {
                        moveFailed = true;
                        break;
                    }
                    firstDestGuardSq ??= newSq;
                }
                executed.Add((id, res, cid, prevSq));
                _residents[id] = res with { Home = destSite.Id };
            }
        }
        if (moveFailed)
        {
            for (int i = executed.Count - 1; i >= 0; i--)
            {
                var (id, prevRes, cid, prevSq) = executed[i];
                _residents[id] = prevRes;
                if (!cid.IsNone && prevSq is not null) MoveTo(world, cid, prevSq);
            }
            PostFactionMessage(world, site.Owner,
                $"Could not move everyone out of the {siteName} (destination squad full): mark another home or guardhouse first.");
            return;
        }

        // Transfer any accumulated money off emptied home/guard squads (including overflow chunks) so wages are not stranded.
        if (firstDestHomeSq is not null)
        {
            foreach (var oldHomeSq in ownHomeSquads)
            {
                if (oldHomeSq.Money > 0 && LivingIn(world, oldHomeSq) == 0 && firstDestHomeSq.Id != oldHomeSq.Id)
                {
                    firstDestHomeSq.Money += oldHomeSq.Money;
                    oldHomeSq.Money = 0;
                }
            }
        }
        if (firstDestGuardSq is not null)
        {
            foreach (var oldGuardSq in ownGuardSquads)
            {
                if (oldGuardSq.Money > 0 && LivingIn(world, oldGuardSq) == 0 && firstDestGuardSq.Id != oldGuardSq.Id)
                {
                    firstDestGuardSq.Money += oldGuardSq.Money;
                    oldGuardSq.Money = 0;
                }
            }
        }

        // Wake relocated people and any other town sleeper using or heading to a bed inside this building when its rule excludes them.
        foreach (var (id, _, cid, slot, _, _) in residentPlan)
            if (!cid.IsNone && slot >= 0 && table.Cold(slot) is { } cold)
                WakeSleeperInBuilding(world, cid, slot, cold, id, site.Id);
        foreach (var (id, _, cid, slot, _, _, _, _) in guardPlan)
            if (!cid.IsNone && slot >= 0 && table.Cold(slot) is { } cold)
                WakeSleeperInBuilding(world, cid, slot, cold, id, site.Id);
        if (command.Living != Living.Residents)
        {
            foreach (var (id, res) in _residents)
            {
                if (res.Town != townKey) continue;
                if (command.Living == Living.Guards && (IsGuard(id) || IsGuardClassCustomHolder(id))) continue;
                var cid = world.LastingIds.Find(new LastingId(id));
                if (!cid.IsNone && table.TryResolveNext(cid, out int s) && table.Next[s].Alive && table.Cold(s) is { } rc)
                    WakeSleeperInBuilding(world, cid, s, rc, id, site.Id);
            }
        }

        // When switching away from Residents (to Guards, Guests, or Nobody), clear specific resident bed assignments inside this building so
        // guards, inn guests, or private beds are not blocked by stale resident ownership.
        if (command.Living != Living.Residents && _bedOwners.Count > 0)
        {
            var bedsToClear = new List<string>();
            foreach (string bedSiteId in _bedOwners.Keys)
                if (world.Buildings.Find(bedSiteId) is { } bedSite && ResolveCanonicalParentKey(world, bedSite) == site.Id) bedsToClear.Add(bedSiteId);
            foreach (string bedSiteId in bedsToClear)
            {
                _bedOwners.Remove(bedSiteId);
                ReleaseBedOrders(world, bedSiteId);
            }
        }

        if (wasGuests && command.Living != Living.Guests)
            WakeCityInnGuestsIn(world, buildingId: site.Id);

        rules &= ~(BuildingRule.Residents | BuildingRule.Guards | BuildingRule.Guests);
        if (command.Living == Living.Residents) rules |= BuildingRule.Residents;
        if (command.Living == Living.Guards) rules |= BuildingRule.Guards;
        else rules &= ~BuildingRule.GateDuty;
        if (command.Living == Living.Guests) rules |= BuildingRule.Guests;
        if (rules == BuildingRule.None) _rules.Remove(site.Id);
        else _rules[site.Id] = rules;

        int movedTotal = residentPlan.Count + guardPlan.Count;
        if (movedTotal > 0)
        {
            string livingWord = command.Living switch
            {
                Living.Residents => "Residents",
                Living.Guards => "Guards",
                Living.Guests => "Guests",
                _ => "Nobody",
            };
            PostFactionMessage(world, site.Owner, FiefdomText.T($"Moved {movedTotal} town member(s) out of {siteName} to other homes; {siteName} is now set to {livingWord}."));
            TownOf(townKey).Tell(world.GameHours, $"Moved {movedTotal} town member(s) out of {siteName} to other homes; {siteName} is now set to {livingWord}.");
            Log($"{town.Name}: moved {movedTotal} town member(s) out of {siteName} to other homes; {siteName} is now set to {livingWord}.");
        }
        _dirty = true;
    }

    /// <summary>
    /// If <paramref name="cold"/> is sleeping in, ordered to use, or walking to a bed inside <paramref name="buildingId"/>, wakes or stops
    /// them cleanly so a relocated resident does not keep sleeping in a building whose <c>Lives here</c> rule just changed.
    /// </summary>
    void WakeSleeperInBuilding(World world, CharacterId cid, int slot, CharacterCold cold, ulong id, string buildingId)
    {
        string? bedFixtureId = cold.InSomething == Meitou.Simulation.Locks.HeldState.Bed ? cold.InWhat
            : cold.OrderQueue.Front is { Row: TaskType.UseBed, Site: var os } ? os
            : cold.Running is { Row: TaskType.UseBed, Site: var rs } ? rs
            : null;
        if (!string.IsNullOrEmpty(bedFixtureId))
        {
            if (world.Fixtures.Find(bedFixtureId) is { Kind: Meitou.Simulation.Locks.FixtureKind.Bed } bed
                && world.Buildings.Find(bed.Building) is { } bedSite && ResolveCanonicalParentKey(world, bedSite) == buildingId)
            {
                if (WakeForDuty(world, cid, slot, cold, id, forceWakeHealing: true))
                {
                    _bedRedirected.Remove(id);
                }
            }
            return;
        }
        if (cold.Running is { Row: TaskType.GoHomeAndGoToBed or TaskType.GoHomeAndGoToBedSecure })
        {
            TaskStart.End(world, slot, TaskEnd.Stopped);
            DecisionSystem.Request(world, slot);
        }
    }

    /// <summary>
    /// The living members of a squad.
    /// </summary>
    static int LivingIn(World world, Squad squad) => squad.Members.Count(m => world.Characters.IsAlive(m));

    /// <summary>
    /// The living non-robot members of a squad (those who need a bed).
    /// </summary>
    static int LivingBedUsersIn(World world, Squad squad)
    {
        int count = 0;
        var table = world.Characters;
        foreach (var m in squad.Members)
            if (table.TryResolveNext(m, out int slot) && table.Next[slot].Alive && table.Cold(slot) is { } cold && !IsRobot(cold)) count++;
        return count;
    }

    /// <summary>
    /// Every living resident squad housed in a home (Fiefdom's own chunks plus any lent resident squads), sorted deterministically by squad id.
    /// </summary>
    static List<Squad> HomeSquadsOf(World world, string site)
    {
        var list = new List<Squad>();
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && IsHumanFaction(world, squad.Faction) && squad.ModTags.TryGetValue(ModId, out string? t) && ParseHomeSite(t) == site)
                list.Add(squad);
        list.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return list;
    }

    /// <summary>
    /// The first living resident squad made for a home, if any (preferring non-lent squads).
    /// </summary>
    Squad? HomeSquadOf(World world, string site)
    {
        var list = HomeSquadsOf(world, site);
        return list.FirstOrDefault(s => !IsLentSquad(s.Id)) ?? list.FirstOrDefault();
    }

    /// <summary>
    /// Every living guard squad housed in a guardhouse (Fiefdom's own chunks plus any lent guard squads), sorted deterministically by squad id.
    /// </summary>
    static List<Squad> GuardSquadsOf(World world, string site)
    {
        var list = new List<Squad>();
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && IsHumanFaction(world, squad.Faction) && squad.ModTags.TryGetValue(ModId, out string? t) && ParseGuardSite(t) == site)
                list.Add(squad);
        list.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return list;
    }

    /// <summary>
    /// Fiefdom's own (non-lent) guard squad for a guardhouse, if any.
    /// </summary>
    Squad? GuardSquadOf(World world, string site) => GuardSquadsOf(world, site).FirstOrDefault(s => !IsLentSquad(s.Id));

    /// <summary>
    /// The living squad of the player's faction carrying the mod's tag <paramref name="tag"/>.
    /// </summary>
    static Squad? TaggedSquad(World world, string tag)
    {
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && IsHumanFaction(world, squad.Faction) && squad.ModTags.TryGetValue(ModId, out string? t) && t == tag) return squad;
        return null;
    }

    /// <summary>
    /// The town's guardhouses: its complete buildings guards live in, each with its complete beds, its duty and its squad.
    /// </summary>
    List<Guardhouse> Guardhouses(World world, PlayerTown town)
    {
        var houses = new List<Guardhouse>();
        var table = world.Characters;
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guards) == 0 || world.Buildings.Find(id) is not { Complete: true, Destroyed: false, Ruined: false } site) continue;
            if (TownOf(world, site) != town.Number) continue;
            var house = new Guardhouse { Site = site, Beds = BedsIn(world, id), Gate = (rules & BuildingRule.GateDuty) != 0 };
            foreach (var squad in GuardSquadsOf(world, id))
            {
                house.Squads.Add(squad);
                if (house.OwnSquad is null && !IsLentSquad(squad.Id)) house.OwnSquad = squad;
                house.Members += LivingIn(world, squad);
                house.BedUsers += LivingBedUsersIn(world, squad);
                GiveTownSquadOptions(world, squad, IsLentSquad(squad.Id) ? "lent guard" : "guard");
            }
            houses.Add(house);
        }
        if (houses.Count > 0)
        {
            foreach (var (rid, r) in _residents)
            {
                if (r.Home.Length == 0 || !IsGuardOrCustomGuard(rid)) continue;
                if (houses.Find(h => h.Site.Id == r.Home) is not { } house) continue;
                var c = world.LastingIds.Find(new LastingId(rid));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                    || table.Cold(slot) is not { } cold) continue;
                bool alreadyCounted = false;
                for (int i = 0; i < house.Squads.Count; i++)
                    if (house.Squads[i].Id == cold.SquadId) { alreadyCounted = true; break; }
                if (alreadyCounted) continue;
                house.Members++;
                if (!IsRobot(cold)) house.BedUsers++;
            }
        }
        return houses;
    }

    /// <summary>
    /// Town squads (guards, residents, merchants) already sent their own squad AI options this session (the command lands on the next tick, so
    /// the squad still reads as unset until then).
    /// </summary>
    readonly HashSet<int> _squadOptionsSent = [];

    /// <summary>
    /// Gives a town squad its own squad AI options (<see cref="GuardOptions"/>) once, if unset or outdated and this game has them.
    /// Resident squads keep Ditch on so workers clear leftover crops and resources into town stock; guards and merchants keep Ditch off.
    /// </summary>
    void GiveTownSquadOptions(World world, Squad squad, string kind)
    {
        bool allowDitch = kind is "resident" or "lent resident";
        if (_player is null || !GuardOptions.NeedsUpdate(squad, allowDitch)) return;
        if (!_squadOptionsSent.Add(squad.Id)) return;
        if (GuardOptions.Command(squad.Id, ModId, world.Tick, allowDitch) is not { } command) return;

        SendPlayerForSquad(world, squad, command);
        Log($"{kind} squad {squad.Id}: given its own squad options (no sitting, no sleeping in other beds, {(allowDitch ? "ditching to town stock on" : "no ditching to storage")})");
    }

    /// <summary>
    /// How many complete beds stand in a building.
    /// </summary>
    int BedsIn(World world, string building)
    {
        int beds = 0;
        foreach (var site in GetWorldIndex(world).ChildrenOf(building))
            if (!IsBedForbidden(site.Id)
                && world.Fixtures.Find(site.Id + "@bed0") is { Kind: Meitou.Simulation.Locks.FixtureKind.Bed }) beds++;
        return beds;
    }

    /// <summary>
    /// A non-lent guard squad homed at <paramref name="homeSite"/> (a <c>Guards</c> barracks or a <c>Residents</c> house) with room under
    /// the game's per-squad size limit, creating chunk 1 (<c>guards:&lt;site&gt;</c>) or an overflow chunk (<c>guards:&lt;site&gt;#2</c>, ...)
    /// when existing chunks are full: not led by the player, run by the AI on the patrol guard package, outside the faction's size count,
    /// with its own purse.
    /// </summary>
    Squad? GuardSquad(World world, PlayerTown town, BuildSite homeSite)
    {
        if (_ai is null || _player is null) return null;
        int maxSquad = MpBridge.MaxSquadSize(world, _data);
        var existing = new List<Squad>();
        bool hasChunk1 = false;
        int maxChunk = 1;
        foreach (var sq in world.Squads.All)
        {
            if (sq.Dead || sq.Faction != town.Owner || IsLentSquad(sq.Id)) continue;
            if (!sq.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (ParseChunkedTag(tag, GuardTag, out int chunk) != homeSite.Id) continue;
            existing.Add(sq);
            if (chunk == 1) hasChunk1 = true;
            if (chunk > maxChunk) maxChunk = chunk;
        }
        existing.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Members.Count < maxSquad)
            {
                EnsureTownSquadPlayerFlags(world, existing[i], ownPurse: true, optionsKind: "guard");
                return existing[i];
            }
        }

        string newTag = !hasChunk1 ? GuardTag + homeSite.Id : $"{GuardTag}{homeSite.Id}#{maxChunk + 1}";
        var squad = MpBridge.NewSquad(world, town.Owner, _data.Db, homeSite.Position, "Fiefdom");
        if (squad is null) return null;
        squad.Name = $"{town.Name} guards";
        squad.ModTags[ModId] = newTag;
        string package = PatrolPackage;
        List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(package) is not null) ai.Add(new ChangeAi(squad.Id, package) { Tick = world.Tick });
        else Log($"the guards' package {package} is not in the game data; guards get none");
        ai.Add(new SetSquadHome(squad.Id, homeSite.Id) { Tick = world.Tick });
        SendAiForSquad(world, squad, ai);
        EnsureTownSquadPlayerFlags(world, squad, ownPurse: true, optionsKind: "guard");
        Log($"{town.Name}: guard squad {squad.Id} made for the {homeSite.Name} ({homeSite.Id})");
        return squad;
    }

    /// <summary>
    /// Picks where a guard should live in <paramref name="town"/>: a <c>Lives here: Guards</c> building with a free bed first (preferred guard-only
    /// barracks capacity), falling back to their current <c>Lives here: Residents</c> home, or any <c>Residents</c> home with a free bed.
    /// </summary>
    BuildSite? PickGuardHome(World world, PlayerTown town, string currentHome, bool robot)
    {
        var barracks = Guardhouses(world, town);
        var pickedBarracks = robot
            ? barracks.OrderBy(h => h.Members).FirstOrDefault()
            : barracks.FirstOrDefault(h => h.Free > 0);
        if (pickedBarracks is not null) return pickedBarracks.Site;

        if (!string.IsNullOrEmpty(currentHome)
            && (_rules.GetValueOrDefault(currentHome) & (BuildingRule.Guards | BuildingRule.Residents)) != 0
            && world.Buildings.Find(currentHome) is { Complete: true, Destroyed: false, Ruined: false } cur
            && TownOf(world, cur) == town.Number)
            return cur;

        var homes = Homes(world, town);
        var pickedHome = robot
            ? homes.OrderBy(h => h.Members).FirstOrDefault()
            : homes.FirstOrDefault(h => h.Free > 0);
        return pickedHome?.Site;
    }

    /// <summary>
    /// Applies a guard command, or a line command on a guard line; false when it is neither.
    /// </summary>
    bool ApplyGuard(World world, SettlerCommand command)
    {
        switch (command)
        {
            case SetDuty duty:
                SetGuardDuty(world, duty);
                return true;
            case ReleaseGuard release:
                if (ResidentLasting(world, release.Character, release.LastingId) is var rid and not 0 && IsGuard(rid) && FindTown(world, _residents[rid].Town) is { } rtown)
                    Release(world, rtown, rid);
                return true;
            case AddWorker add when add.Line.StartsWith(PatrolGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } ptown || !IsFiefdom(world, ptown) || KeyOf(ptown) is not { } pkey) return true;
                if (_patrolGuards.Count(p => p.Value == pkey) >= EffectivePatrolGuardPlaces(pkey)) return true;
                ulong pid = add.Character.IsNone ? FirstEligibleIdle(world, pkey, add.Line) : ResidentLasting(world, add.Character);
                if (pid == 0 || _residents[pid].Town != pkey || _patrolGuards.ContainsKey(pid) || (add.Character.IsNone && IsGuard(pid))
                    || !EligibleForLine(world, pkey, add.Line, pid)) return true;
                EnlistGuard(world, ptown, pkey, pid, gateId: null);
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(PatrolGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rpt || !IsFiefdom(world, rpt) || KeyOf(rpt) is not { } rpkey) return true;
                foreach (ulong gid in _patrolGuards.Where(p => p.Value == rpkey).Select(p => p.Key).Reverse().ToList())
                {
                    if (!CanLeaveOrEvict(world, gid)) continue;
                    Release(world, rpt, gid);
                    break;
                }
                return true;
            case AddWorker add when add.Line.StartsWith(GateGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } gtown || !IsFiefdom(world, gtown) || KeyOf(gtown) is not { } gkey) return true;
                string gateId = add.Line[GateGuardLine.Length..];
                int maxGateGuards = EffectiveGatePlaces(gkey, gateId) * (HoursOf(gkey, add.Line) == Hours.TwoShifts ? 2 : 1);
                if (_gateGuards.Count(p => p.Value.Town == gkey && p.Value.Gate == gateId) >= maxGateGuards) return true;
                if (world.Buildings.Find(gateId) is not { Complete: true, Destroyed: false, Ruined: false } gsite
                    || !GateRecords.Contains(gsite.Record) || TownOf(world, gsite) != gtown.Number) return true;
                ulong ggid = add.Character.IsNone ? FirstEligibleIdle(world, gkey, add.Line) : ResidentLasting(world, add.Character);
                if (ggid == 0 || _residents[ggid].Town != gkey
                    || (_gateGuards.TryGetValue(ggid, out var existingGate) && existingGate.Gate == gateId)
                    || (add.Character.IsNone && IsGuard(ggid))
                    || !EligibleForLine(world, gkey, add.Line, ggid)) return true;
                EnlistGuard(world, gtown, gkey, ggid, gateId);
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(GateGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rgt || !IsFiefdom(world, rgt) || KeyOf(rgt) is not { } rgkey) return true;
                string rGateId = remove.Line[GateGuardLine.Length..];
                foreach (ulong gid in _gateGuards.Where(p => p.Value.Town == rgkey && p.Value.Gate == rGateId).Select(p => p.Key).Reverse().ToList())
                {
                    if (!CanLeaveOrEvict(world, gid)) continue;
                    Release(world, rgt, gid);
                    break;
                }
                return true;
            case AddWorker add when add.Line.StartsWith(GuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                string pLine = PatrolGuardLine + key;
                if (_patrolGuards.Count(p => p.Value == key) >= EffectivePatrolGuardPlaces(key)) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, pLine) : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || _patrolGuards.ContainsKey(id) || (add.Character.IsNone && IsGuard(id))
                    || !EligibleForLine(world, key, pLine, id)) return true;
                EnlistGuard(world, town, key, id, gateId: null);
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(GuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rt || !IsFiefdom(world, rt)) return true;
                var table = world.Characters;
                var gSquads = GuardSquadsOf(world, remove.Line[GuardLine.Length..]);
                for (int si = gSquads.Count - 1; si >= 0; si--)
                {
                    var squad = gSquads[si];
                    if (IsLentSquad(squad.Id)) continue;
                    for (int i = squad.Members.Count - 1; i >= 0; i--)
                    {
                        if (!table.TryResolveNext(squad.Members[i], out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { LastingId.IsNone: false } cold) continue;
                        if (_residents.ContainsKey(cold.LastingId.Value))
                        {
                            Release(world, rt, cold.LastingId.Value);
                            return true;
                        }
                    }
                }
                return true;
        }
        return false;
    }

    /// <summary>
    /// Makes a resident a patrol guard (<paramref name="gateId"/> null) or a gate guard at <paramref name="gateId"/>.
    /// Prefers a free bed in a <c>Lives here: Guards</c> building; otherwise keeps their existing <c>Residents</c> bed.
    /// </summary>
    void EnlistGuard(World world, PlayerTown town, string key, ulong id, string? gateId)
    {
        if (_player is null || !_residents.TryGetValue(id, out var r)) return;
        if (RefusesJobForLowWage(world, key, id, isGuard: true, isMerchant: false, automatic: false, out string? why))
        {
            if (why is not null) PostFactionMessage(world, town.Owner, why);
            return;
        }
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone) return;
        bool robot = world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold && IsRobot(cold);
        BuildSite? homeSite = null;
        Squad? squad;
        Squad? currentSquad = world.Characters.TryResolveNext(c, out int curCheckSlot)
            && world.Characters.Cold(curCheckSlot) is { } curCheckCold
            ? world.Squads.Find(curCheckCold.SquadId)
            : null;
        if (robot)
        {
            squad = currentSquad is { Dead: false } && !IsLentSquad(currentSquad.Id)
                && currentSquad.ModTags.TryGetValue(ModId, out string? rtag)
                && ParseRobotSquadTown(rtag, out bool rg) == key && rg
                ? currentSquad
                : RobotGuardSquad(world, town, key);
        }
        else
        {
            homeSite = PickGuardHome(world, town, r.Home, robot: false);
            if (homeSite is null)
            {
                PostFactionMessage(world, town.Owner, $"No home or guardhouse bed available for {r.Name}.");
                return;
            }
            squad = currentSquad is { Dead: false } && !IsLentSquad(currentSquad.Id)
                && currentSquad.ModTags.TryGetValue(ModId, out string? gtag)
                && ParseGuardSite(gtag) == homeSite.Id
                ? currentSquad
                : GuardSquad(world, town, homeSite);
        }
        if (squad is null) return;

        ClearOtherRoles(world, id);
        if (world.Characters.TryResolveNext(c, out int curSlot) && world.Characters.Cold(curSlot)?.SquadId != squad.Id && !MoveTo(world, c, squad))
        {
            Log($"{town.Name}: {r.Name} could not join the guards (squad {squad.Id} full?)");
            return;
        }
        if (_gateGuards.TryGetValue(id, out var prevGate) && prevGate.Gate != gateId)
        {
            _gatePostActive.Remove(id);
            _gateRetry.Remove(id);
            if (world.Characters.TryResolveNext(c, out int gSlot) && world.Characters.Cold(gSlot) is { } gCold)
                DropGateGuardJob(world, gSlot, gCold);
        }
        _patrolGuards.Remove(id);
        _patrolWalks.Remove(id);
        _gateGuards.Remove(id);
        if (gateId is not null) _gateGuards[id] = (key, gateId);
        else _patrolGuards[id] = key;
        _residents[id] = r with { Home = robot ? "" : homeSite!.Id };

        string roleLabel = gateId is not null
            ? $"the gate guards at {NameOfSite(world, gateId)}"
            : "the town guards";
        TownOf(key).Tell(world.GameHours, $"{r.Name} joined {roleLabel}");
        Log($"{town.Name}: {r.Name} joined {roleLabel} ({(robot ? "robot guards" : $"housed at {homeSite!.Name} {homeSite.Id}")}, squad {squad.Id})");
        _dirty = true;
    }

    /// <summary>
    /// Moves one of the player's characters into another of the player's squads with the game's own squad move (the squad screen's drag). The
    /// game moves only between squads the player leads, so an independent squad at either end is led for that one move and independent again
    /// at once (only its independence changes; its AI, home and minds stay). True when the character is in <paramref name="to"/> after.
    /// </summary>
    bool MoveTo(World world, CharacterId c, Squad to, int index = -1, int preferredSeat = -1)
    {
        var table = world.Characters;
        if (_player is null || _ai is null || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) return false;
        if (world.Squads.Find(cold.SquadId) is not { } from) return false;
        var flipped = new[] { from, to }.Where(s => s.Independent).Distinct().ToList();
        int seat = MpBridge.SeatIdForFaction(world, from.Faction, from.Id, to.Id, preferredSeat);
        if (flipped.Count > 0)
        {
            SimCommand[] off = [.. flipped.Select(s =>
            {
                SimCommand cmd = new SetSquadAutonomy(s.Id, true, Independent: false, Owner: ModId) { Tick = world.Tick };
                MpBridge.SetCommandSeat(cmd, seat);
                return cmd;
            })];
            _ai.Inputs(world, off);
        }
        var move = new MoveToSquadCommand(c, to.Id, index) { Tick = world.Tick };
        MpBridge.SetCommandSeat(move, seat);
        _player.Inputs(world, [move]);
        if (flipped.Count > 0)
        {
            SimCommand[] on = [.. flipped.Select(s =>
            {
                SimCommand cmd = new SetSquadAutonomy(s.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick };
                MpBridge.SetCommandSeat(cmd, seat);
                return cmd;
            })];
            _ai.Inputs(world, on);
        }
        return table.TryResolveNext(c, out slot) && table.Cold(slot)?.SquadId == to.Id;
    }

    /// <summary>
    /// Dismisses a character from their human faction via <see cref="DismissCommand"/>, stamping a controlling seat of
    /// <paramref name="factionIndex"/> so multiplayer clans (non-seat-0 factions) execute cleanly.
    /// </summary>
    void DismissMember(World world, CharacterId c, int factionIndex, int preferredSeat = -1)
    {
        if (_player is null) return;
        int squadId = -1;
        if (world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            cold.Orders &= ~CharacterOrders.Passive;
            squadId = cold.SquadId;
        }
        var cmd = new DismissCommand(c) { Tick = world.Tick };
        MpBridge.SetCommandSeat(cmd, MpBridge.SeatIdForFaction(world, factionIndex, squadId, -1, preferredSeat));
        _player.Inputs(world, [cmd]);
    }

    /// <summary>
    /// Sends a guard back to live as a resident: if they already live in a <c>Residents</c> home, they simply rejoin that home's squad;
    /// if they live in a <c>Guards</c> barracks, they move to the first <c>Residents</c> home with a free bed (or any home for a robot).
    /// </summary>
    bool Release(World world, PlayerTown town, ulong id, bool tell = true)
    {
        if (_player is null || !CanLeaveOrEvict(world, id)) return false;
        var r = _residents[id];
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || IsResidentAwayCaptured(world, id, r.Town))
        {
            ClearGuardTracking(world, id);
            _pay.Remove(id);
            if (tell) TownOf(r.Town).Tell(world.GameHours, $"{r.Name} was unassigned from the guards");
            Log($"{town.Name}: {r.Name} unassigned from guards while away/captured");
            _dirty = true;
            return true;
        }
        bool robot = world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold && IsRobot(cold);
        Squad? homeSquad;
        string newHomeId;
        string newHomeName;
        if (robot)
        {
            homeSquad = RobotHomeSquad(world, town, r.Town);
            newHomeId = "";
            newHomeName = "";
            if (homeSquad is null) return false;
        }
        else
        {
            var homes = Homes(world, town);
            var home = homes.Find(h => h.Site.Id == r.Home) ?? homes.FirstOrDefault(h => h.Free > 0);
            if (home is null || HomeSquad(world, town, home) is not { } hs)
            {
                if (tell)
                    PostFactionMessage(world, town.Owner, $"{r.Name} has no free bed in a home to go back to: build a bed in a building residents live in.");
                return false;
            }
            homeSquad = hs;
            newHomeId = home.Site.Id;
            newHomeName = home.Site.Name;
        }
        string guardHome = robot ? "" : r.Home;
        if (!MoveTo(world, c, homeSquad)) return false;
        if (world.Characters.TryResolveNext(c, out int moved) && world.Characters.Cold(moved) is { } mover)
            HandInGuardUniform(world, mover, guardHome, r.Town);
        _patrolGuards.Remove(id);
        _gateGuards.Remove(id);
        _gatePostActive.Remove(id);
        _gateRetry.Remove(id);
        _patrolWalks.Remove(id);
        ReleaseFromMuster(world, c);
        if (world.Characters.TryResolveNext(c, out int rslot) && world.Characters.Cold(rslot) is { } rcold)
            DropGateGuardJob(world, rslot, rcold);
        _residents[id] = r with { Home = newHomeId };
        _pay.Remove(id);
        if (tell)
            TownOf(r.Town).Tell(world.GameHours, robot ? $"{r.Name} left the guards" : $"{r.Name} left the guards and lives in the {newHomeName}");
        Log($"{town.Name}: {r.Name} left the guards{(robot ? "" : $" for the {newHomeName} ({newHomeId})")}");
        _dirty = true;
        return true;
    }

    /// <summary>
    /// Ensures an explicitly selected resident is released from Town Guard or Gate Guard duty before taking a non-guard role.
    /// </summary>
    bool EnsureOffGuardDuty(World world, PlayerTown town, ulong id) =>
        !IsGuard(id) || Release(world, town, id, tell: false);

    /// <summary>
    /// Legacy guardhouse duty toggle (retired: finished wall gates now produce their own Gate guards lines).
    /// </summary>
    void SetGuardDuty(World world, SetDuty duty)
    {
        if (OwnedInTown(world, duty.Site) is not { } site) return;
        if ((_rules.GetValueOrDefault(site.Id) & BuildingRule.GateDuty) != 0)
        {
            _rules[site.Id] &= ~BuildingRule.GateDuty;
            _dirty = true;
        }
    }

    /// <summary>
    /// At a day change: every guard is paid the guard's daily wage from the player's money into their squad's purse, in lasting-id order while
    /// the money lasts. Three day changes unpaid in a row and a guard leaves the town. Adds to each town's bill.
    /// </summary>
    void PayGuards(World world)
    {
        var table = world.Characters;
        foreach (var (id, r) in _residents.ToList())
        {
            if (!IsGuard(id) || !ShouldFiefdomPay(world, id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold || !IsHumanMember(world, cold)) continue;
            var pay = PayOf(id);
            long wage = GuardDailyWageOf(r.Town);
            if (wage <= 0) { pay.Unpaid = 0; continue; }
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, r.Town, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) TownOf(r.Town).Tell(world.GameHours, $"{r.Name} was paid and the guards are content");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(r.Town).Tell(world.GameHours, pay.Unpaid == 1, $"{r.Name} left the guards and the town: unpaid 1 day running", $"{r.Name} left the guards and the town: unpaid {pay.Unpaid} days running");
                Log($"{r.Name}: guard unpaid {pay.Unpaid} day(s), leaving");
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else
            {
                TownOf(r.Town).Tell(world.GameHours, pay.Unpaid == 1, $"guard {r.Name} went unpaid (1 day)", $"guard {r.Name} went unpaid ({pay.Unpaid} days)");
                Log($"{r.Name}: guard unpaid ({pay.Unpaid} day(s)), faction has {TownMoney(world, r.Town)}");
            }
        }
    }

    /// <summary>
    /// Each patrol guard's next waypoint index in the town's building loop, by lasting id (not saved).
    /// </summary>
    readonly Dictionary<ulong, int> _patrolStep = [];

    /// <summary>
    /// Guards walking a leg Fiefdom's own patrol gave them (the on-shift loop, or an off-shift walk back to the guardhouse), by lasting id (not
    /// saved). That walk is an order the game counts as held, so without this a patrolling guard looked busy to every chore that looks for a
    /// free guard (caging, body clearing, first aid, fetching a kit, going to bed hurt) and was only ever free in the moment between two legs.
    /// Each entry is the leg's goal; the leg only counts while the guard's current order is still a move to that point, so any order that
    /// replaced it (the player's, another mod's, a hunt, a muster, a chore) counts as busy without every such place having to clear the entry.
    /// Taken off when the leg ends, or when a chore, a fight or a muster takes the guard.
    /// </summary>
    readonly Dictionary<ulong, Vector3> _patrolWalks = [];

    /// <summary>
    /// Whether a character holds an order other than a Fiefdom patrol leg: a player's or another mod's order, or another Fiefdom errand. Chores
    /// looking for a free guard skip these.
    /// </summary>
    bool HoldsOtherOrder(World world, int slot, ulong id)
    {
        if (!PlayerOrders.Holds(world, slot)) return false;
        if (!_patrolWalks.TryGetValue(id, out var leg)) return true;
        return world.Characters.Cold(slot)?.OrderQueue.Front is not { IsMove: true } front
            || Vector2.DistanceSquared(new(front.Point.X, front.Point.Z), new(leg.X, leg.Z)) > 25f;
    }

    /// <summary>
    /// Appoints or clears a town's guard captain. Any living player-faction character standing in the town may be appointed.
    /// </summary>
    void AppointGuardCaptain(World world, PlayerTown town, TownState state, CharacterId character, double now)
    {
        if (character.IsNone)
        {
            if (state.Captain != 0)
            {
                state.Captain = 0;
                state.Tell(now, "the town has no guard captain");
                Log($"{town.Name}: guard captain cleared");
                _dirty = true;
            }
            return;
        }
        var table = world.Characters;
        if (!table.TryResolveNext(character, out int slot) || !table.Next[slot].Alive
            || table.Cold(slot) is not { Medical.Dead: false, LastingId.IsNone: false } cold || cold.Faction != town.Owner) return;
        if (SquadRegistry.IsAnimal(cold)) return;
        if (!InTown(table.Next[slot].Position, town)) return;
        state.Captain = cold.LastingId.Value;
        state.Tell(now, $"{cold.Name} became guard captain");
        Log($"{town.Name}: {cold.Name} appointed guard captain");
        _dirty = true;
    }

    /// <summary>
    /// Computes the four symmetric flanking posts on the town side (inside) of <paramref name="gate"/> and the outward facing direction
    /// (away from the town centre): front-left, front-right, rear-left, rear-right, leaving the centre roadway clear and never crossing the leaf.
    /// </summary>
    /// <summary>
    /// Distance past a finished wall gate's outer face where ejected captives and corpses are dropped (matching Kenshi's gate-exit drop zone).
    /// </summary>
    const float GateDropOutside = 75f;

    /// <summary>
    /// Extracts the door-leaf centre, outward unit horizontal vector (pointing away from the town centre), and door half-width for a finished gate.
    /// </summary>
    static (Vector3 DoorPos, Vector2 OutDir, float HalfWidth) GateDoorFrame(World world, PlayerTown town, BuildSite gate)
    {
        Fixture? door = null;
        foreach (var f in world.Fixtures.OfBuilding(gate.Id))
            if (f.Kind == FixtureKind.Door && (door is null || f.DoorIndex < door.DoorIndex)) door = f;

        Vector3 doorPos;
        Vector2 outDir;
        float halfWidth;
        if (door is not null && world.Fixtures.DoorSpotOf(door) is { } leaf)
        {
            doorPos = leaf.Centre with { Y = leaf.Foot };
            outDir = new Vector2(leaf.Normal.X, leaf.Normal.Z);
            halfWidth = MathF.Max(12f, leaf.HalfWidth);
        }
        else
        {
            doorPos = gate.Position;
            outDir = new Vector2(gate.Position.X, gate.Position.Z) - Centre(town);
            halfWidth = 20f;
        }
        outDir = outDir.LengthSquared() > 1e-4f ? Vector2.Normalize(outDir) : Vector2.UnitY;
        var fromTown = new Vector2(doorPos.X, doorPos.Z) - Centre(town);
        if (fromTown.LengthSquared() > 1f && Vector2.Dot(outDir, fromTown) < 0) outDir = -outDir;
        return (doorPos, outDir, halfWidth);
    }

    /// <summary>
    /// Returns a drop point <see cref="GateDropOutside"/> units outside the nearest finished wall gate of <paramref name="town"/>.
    /// Returns false when the town has no finished wall gates so callers fall back to outside the town radius.
    /// </summary>
    bool TryGateDropPoint(World world, PlayerTown town, Vector3 from, out Vector3 drop)
    {
        BuildSite? nearest = null;
        float bestDist2 = float.MaxValue;
        foreach (var gate in FinishedGates(world, town))
        {
            float d2 = Vector2.DistanceSquared(new(from.X, from.Z), new(gate.Position.X, gate.Position.Z));
            if (d2 < bestDist2)
            {
                bestDist2 = d2;
                nearest = gate;
            }
        }
        if (nearest is null)
        {
            drop = default;
            return false;
        }
        var (doorPos, outDir, _) = GateDoorFrame(world, town, nearest);
        drop = doorPos + new Vector3(outDir.X, 0f, outDir.Y) * GateDropOutside;
        return true;
    }

    /// <summary>
    /// True when <paramref name="town"/> has finished wall gates and <paramref name="pos"/> already lies in the outer drop zone past its nearest gate
    /// (so guards do not walk back out the gate to re-eject someone already dropped outside it).
    /// </summary>
    bool IsOutsideGate(World world, PlayerTown town, Vector3 pos)
    {
        BuildSite? nearest = null;
        float bestDist2 = float.MaxValue;
        foreach (var gate in FinishedGates(world, town))
        {
            float d2 = Vector2.DistanceSquared(new(pos.X, pos.Z), new(gate.Position.X, gate.Position.Z));
            if (d2 < bestDist2)
            {
                bestDist2 = d2;
                nearest = gate;
            }
        }
        if (nearest is null) return false;
        var (doorPos, outDir, _) = GateDoorFrame(world, town, nearest);
        var rel = new Vector2(pos.X - doorPos.X, pos.Z - doorPos.Z);
        float forward = Vector2.Dot(rel, outDir);
        return forward >= 35f && rel.LengthSquared() <= 180f * 180f;
    }

    /// <summary>
    /// Computes four flanking gate-guard positions on the flat interior apron inside the gate's opening (facing out, away from the town centre):
    /// front-left, front-right, rear-left, rear-right. Lateral offsets stay inside the gate's clear corridor rather than past the side piers,
    /// and every candidate is verified on the navmesh for walkability, ground level, clear line of sight to the gate throat, and unobstructed
    /// forward line of sight toward the gate opening so guards never stand behind a wall or pier.
    /// </summary>
    static (Vector3[] Spots, Vector2 OutDir) GateFlankSpots(World world, PlayerTown town, BuildSite gate)
    {
        var (doorPos, outDir, halfWidth) = GateDoorFrame(world, town, gate);
        var walk = world.Walkability;
        var outVec = new Vector3(outDir.X, 0f, outDir.Y);
        var inVec = new Vector3(-outDir.X, 0f, -outDir.Y);
        var rightVec = new Vector3(-outDir.Y, 0f, outDir.X);

        var throat = GateThroat(walk, doorPos, inVec);
        bool throatOutdoors = walk.InteriorNear(throat, 2f) is null;

        // Stay inside the gate opening width rather than wider than halfWidth (where side piers and attached walls sit).
        float innerFlank = MathF.Max(6f, MathF.Min(halfWidth - 4f, halfWidth * 0.70f));
        float outerFlank = MathF.Max(9f, MathF.Min(halfWidth - 1.5f, halfWidth * 0.85f));

        var spots = new Vector3[GuardsPerGate];
        for (int i = 0; i < GuardsPerGate; i++)
        {
            float side = (i % 2 == 0) ? -1f : 1f;
            bool front = i < 2;
            ReadOnlySpan<(float Depth, float Lateral)> candidates = front
                ? [
                    (38f, side * innerFlank),
                    (44f, side * innerFlank),
                    (38f, side * (innerFlank * 0.6f)),
                    (48f, side * (innerFlank * 0.6f)),
                    (30f, side * (innerFlank * 0.6f)),
                    (56f, side * (innerFlank * 0.5f)),
                    (42f, side * 5f),
                    (54f, side * 5f),
                    (44f, -side * innerFlank),
                    (56f, -side * (innerFlank * 0.6f)),
                    (36f, 0f),
                    (52f, 0f),
                  ]
                : [
                    (52f, side * outerFlank),
                    (56f, side * innerFlank),
                    (52f, side * (innerFlank * 0.7f)),
                    (62f, side * (innerFlank * 0.7f)),
                    (44f, side * (innerFlank * 0.5f)),
                    (68f, side * (innerFlank * 0.5f)),
                    (58f, side * 5f),
                    (68f, side * 5f),
                    (56f, -side * outerFlank),
                    (64f, -side * (innerFlank * 0.6f)),
                    (62f, 0f),
                    (46f, 0f),
                  ];

            spots[i] = PickClearGateSpot(walk, doorPos, throat, inVec, outVec, rightVec, throatOutdoors, candidates, spots, i);
        }

        return (spots, outDir);
    }

    /// <summary>
    /// The one way to find where people stand just inside a gate: walkable ground straight in from the gate's opening, on the town side. Never
    /// send anyone to the gate building's own position, which lies in the doorway (blocked while the gate is shut).
    /// </summary>
    static Vector3 GateThroat(IWalkability walk, Vector3 doorPos, Vector3 inVec)
    {
        ReadOnlySpan<float> depths = [24f, 32f, 40f, 18f, 48f];
        foreach (float d in depths)
        {
            float tx = doorPos.X + inVec.X * d, tz = doorPos.Z + inVec.Z * d;
            if (walk.TryStand(tx, tz, doorPos.Y, out float ty) && walk.IsOnSurface(tx, tz, ty) && MathF.Abs(ty - doorPos.Y) <= 35f)
                return new Vector3(tx, ty, tz);
        }
        return doorPos + inVec * 32f;
    }

    /// <summary>
    /// The point just inside <paramref name="gate"/> where the town's guards rally (see <see cref="GateThroat"/>).
    /// </summary>
    static Vector3 GateRallyPoint(World world, PlayerTown town, BuildSite gate)
    {
        var (doorPos, outDir, _) = GateDoorFrame(world, town, gate);
        return GateThroat(world.Walkability, doorPos, new Vector3(-outDir.X, 0f, -outDir.Y));
    }

    static Vector3 PickClearGateSpot(IWalkability walk, Vector3 doorPos, Vector3 throat, Vector3 inVec, Vector3 outVec, Vector3 rightVec,
        bool throatOutdoors, ReadOnlySpan<(float Depth, float Lateral)> candidates, Vector3[] chosen, int count)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            float minSepSq = pass == 0 ? 100f : 25f;
            foreach (var (depth, lateral) in candidates)
            {
                float x = doorPos.X + inVec.X * depth + rightVec.X * lateral;
                float z = doorPos.Z + inVec.Z * depth + rightVec.Z * lateral;
                if (!walk.TryStand(x, z, throat.Y, out float gy) || !walk.IsOnSurface(x, z, gy)) continue;
                if (MathF.Abs(gy - throat.Y) > 35f) continue;

                var spot = new Vector3(x, gy, z);
                if (throatOutdoors && walk.InteriorNear(spot, 2f) is not null) continue;
                if (!walk.LineOfSight(throat, spot)) continue;

                // Stop 14 units inside the door leaf so a closed gate door never blocks the forward sightline check, while any wall or pier in front does.
                float forwardStep = MathF.Max(8f, depth - 14f);
                var ahead = new Vector3(x + outVec.X * forwardStep, gy, z + outVec.Z * forwardStep);
                if (walk.TryStand(ahead.X, ahead.Z, gy, out float ay) && MathF.Abs(ay - gy) <= 35f) ahead = ahead with { Y = ay };
                if (!walk.LineOfSight(spot, ahead)) continue;

                bool crowded = false;
                for (int j = 0; j < count; j++)
                {
                    float dx = spot.X - chosen[j].X, dz = spot.Z - chosen[j].Z;
                    if (dx * dx + dz * dz < minSepSq) { crowded = true; break; }
                }
                if (crowded) continue;
                return spot;
            }
        }
        return throat;
    }

    /// <summary>
    /// Free regular beds inside <paramref name="buildingId"/> (excluding skeleton repair beds and beds reserved for healing).
    /// </summary>
    List<Fixture> FreeRegularBedsIn(World world, string buildingId)
    {
        var freeBeds = new List<Fixture>();
        foreach (var site in GetWorldIndex(world).ChildrenOf(buildingId))
        {
            if (IsBedForbidden(site.Id)) continue;
            if (world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed, Occupant.IsNone: true } bed
                && bed.Bed.Function != Meitou.Data.World.TownBuildings.SkeletonBedFunction
                && !_bedHealing.ContainsValue(bed.Id)) freeBeds.Add(bed);
        }
        freeBeds.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return freeBeds;
    }

    /// <summary>
    /// Wakes an on-shift townsperson or guard out of an off-shift sleep order (<see cref="TaskType.UseBed"/>), an off-shift walk-home leg, or a
    /// committed AI bedtime goal (<see cref="TaskType.GoHomeAndGoToBed"/>) so their shift jobs can run. Leaves medical bed healing
    /// (<see cref="_bedHealing"/>) untouched unless <paramref name="forceWakeHealing"/> is set, or <paramref name="allowWakeHealing"/> is set
    /// (raid muster / active town fight) and the character is combat-fit (<see cref="TooHurtToMuster"/> is false). Returns true when anything was cleared.
    /// </summary>
    bool WakeForDuty(World world, CharacterId c, int slot, CharacterCold cold, ulong id, bool clearPatrolWalk = false,
        bool allowWakeHealing = false, bool forceWakeHealing = false)
    {
        if (cold.InCombat || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || !cold.CarriedBy.IsNone)
            return false;
        if (_bedHealing.ContainsKey(id))
        {
            if (!forceWakeHealing && (!allowWakeHealing || TooHurtToMuster(cold)))
                return false;
            _bedHealing.Remove(id);
        }

        bool woke = false;
        if (cold.OrderQueue.Front is { Row: TaskType.UseBed })
        {
            cold.OrderQueue.Clear();
            woke = true;
        }
        else if (clearPatrolWalk && _patrolWalks.TryGetValue(id, out var leg)
            && cold.OrderQueue.Front is { IsMove: true } move
            && Vector2.DistanceSquared(new(move.Point.X, move.Point.Z), new(leg.X, leg.Z)) <= 25f)
        {
            cold.OrderQueue.Clear();
            _patrolWalks.Remove(id);
            woke = true;
        }

        if (cold.InSomething == HeldState.Bed)
        {
            world.Fixtures.GetOutOfBed(world, c);
            woke = true;
        }

        if (world.Characters.Next[slot].Task == (byte)CharacterTask.Sleep
            || cold.Running is { Row: TaskType.UseBed or TaskType.GoHomeAndGoToBed or TaskType.GoHomeAndGoToBedSecure }
            || (cold.Running is { Row: (TaskType)VisitorSitRow } && !OnErrand(id)))
        {
            TaskStart.End(world, slot, TaskEnd.Stopped);
            woke = true;
        }

        if (cold.Ai is { Goal.Task.Type: TaskType.GoHomeAndGoToBed or TaskType.GoHomeAndGoToBedSecure } mind)
        {
            mind.Goal = null;
            mind.Plan.Clear();
            mind.CommitUntil = 0;
            mind.TaskCommitUntil = 0;
            woke = true;
        }

        if (woke) DecisionSystem.Request(world, slot);
        return woke;
    }

    /// <summary>
    /// Whether the world clock is inside vanilla civilian bedtime (<c>3107-gamedata.base</c>, 21:00 to 08:00).
    /// </summary>
    static bool InCivilianBedHours(World world)
    {
        double hour = world.GameHours % 24.0;
        return hour < 8.0 || hour >= 21.0;
    }

    /// <summary>
    /// Rebuilds <paramref name="cold"/>'s derived combat gear, dyes and 3D appearance after Fiefdom adds, removes or swaps worn items or shaves
    /// their head. Without this, mutating <see cref="Inventory.Items"/> directly leaves the old outfit rendered and the old armour stats cached
    /// until reload.
    /// </summary>
    void RefreshCharacterEquipment(CharacterCold cold)
    {
        if (cold.Inventory is not null)
            Meitou.Simulation.Bodies.CharacterRefresh.Refresh(_data, cold, Meitou.Simulation.Bodies.CharacterRefreshKind.Equipment);
    }

    /// <summary>
    /// Sends an off-shift guard to a free bed in their home building (barracks or resident home), or walks them home if no bed is free.
    /// </summary>
    void SendGuardOffShift(World world, CharacterId m, int slot, ulong id, CharacterCold cold, string homeId, Dictionary<string, List<Fixture>> bedCache)
    {
        var table = world.Characters;
        byte task = table.Next[slot].Task;
        if (task == (byte)CharacterTask.Sleep || PlayerOrders.Holds(world, slot) || OnErrand(id)) return;
        if (!IsRobot(cold))
        {
            if (FindFreeAssignedBed(world, id) is { } assigned)
            {
                world.GiveOrder(m, TaskType.UseBed, site: assigned.Id);
                return;
            }
            if (!string.IsNullOrEmpty(homeId))
            {
                if (!bedCache.TryGetValue(homeId, out var freeBeds))
                    bedCache[homeId] = freeBeds = FreeRegularBedsIn(world, homeId);
                for (int i = 0; i < freeBeds.Count; i++)
                {
                    var bed = freeBeds[i];
                    if (!IsBedAllowedFor(bed.Building, id)) continue;
                    freeBeds.RemoveAt(i);
                    world.GiveOrder(m, TaskType.UseBed, site: bed.Id);
                    return;
                }
            }
        }
        if (!AiSystem.WeighsGoal(world, slot, TaskType.PatrolTown)
            && world.Buildings.Find(homeId) is { } homeSite
            && Vector2.Distance(new(table.Next[slot].Position.X, table.Next[slot].Position.Z),
                                new(homeSite.Position.X, homeSite.Position.Z)) > 80)
        {
            if (world.GiveOrder(m, TaskType.MoveCusOrdered, point: homeSite.Position).Verdict == OrderVerdict.Run) _patrolWalks[id] = homeSite.Position;
        }
    }

    /// <summary>
    /// Every five seconds: drives building-based patrol rounds for patrol guards and flanking formation posts for gate guards (turrets stay
    /// dedicated Work posts). Off-shift guards return to their home building (barracks if assigned, else their resident home) and sleep.
    /// Skips towns currently in an active raid muster.
    /// </summary>
    bool TownInActiveFight(World world, PlayerTown town, TownState state)
    {
        if (_mustered.ContainsKey(state.Key)) return true;
        if (_lastFight.TryGetValue(state.Key, out long lf) && world.Tick - lf < FightOverTicks) return true;
        var table = world.Characters;
        var centre = Centre(town);
        float r2 = town.Radius * town.Radius;
        float threatR = town.Radius + 150f;
        float threatR2 = threatR * threatR;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, CarriedBy.IsNone: true } c) continue;
            var pos = table.Next[s].Position;
            float d2 = Vector2.DistanceSquared(new(pos.X, pos.Z), centre);
            if (c.Faction == town.Owner)
            {
                if (c.InCombat && d2 <= r2) return true;
                continue;
            }
            if (d2 > threatR2) continue;
            if (c.SlaveState == 1 && c.SlaveOwner == town.Owner) continue;
            if (HasReleaseAmnesty(c, town.Owner)) continue;
            var cid = table.IdOf(s);
            if (IsLiveEnemy(town.Owner, c.Faction) || MarkedOnSight(state, c) || _foughtTown.ContainsKey(cid))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Guards whose navmesh path repeatedly failed at the same spot (checked every 150 ticks in <see cref="StepGuardPatrols"/>). Not saved.
    /// </summary>
    readonly Dictionary<ulong, (Vector3 Pos, int Count)> _stuckNavChecks = [];

    /// <summary>
    /// Whether <paramref name="cold"/> takes unsheltered lethal weather harm (acid rain, burning, poison gas, or barefoot acid ground) at
    /// <paramref name="checkPos"/>. Queries <see cref="World.Weather"/> directly so guards already sheltered indoors stay inside until the storm clears.
    /// </summary>
    internal static bool TakesUnshelteredWeatherHarm(World world, CharacterCold cold, Vector3 checkPos)
    {
        if (IsRobot(cold) || cold.Race is not { } race || cold.Medical is null) return false;

        if (world.Weather is { } source)
        {
            if (source.At(checkPos.X, checkPos.Z) is { } here)
            {
                if (here.Affect == Meitou.Data.World.WeatherAffecting.Acid
                    && here.Strength > 0.05f
                    && !race.ImmuneTo(Meitou.Data.World.WeatherAffecting.Acid)
                    && Meitou.Simulation.Weather.WeatherSystem.Protection(cold, Meitou.Data.World.WeatherAffecting.Acid) < 0.99f)
                {
                    return true;
                }
                if (here.AcidicGround > 0.05f
                    && !race.ImmuneTo(Meitou.Data.World.WeatherAffecting.Acid)
                    && !race.NoShoes
                    && (cold.Inventory is null || !cold.Inventory.Items.Exists(static it => it.Section == "boots")))
                {
                    return true;
                }
            }

            var zones = source.Zones;
            for (int i = 0; i < zones.Count; i++)
            {
                var z = zones[i];
                if (z.Affect is not (Meitou.Data.World.WeatherAffecting.Burning or Meitou.Data.World.WeatherAffecting.Gas)) continue;
                if (z.Strength <= 0.05f || race.ImmuneTo(z.Affect)) continue;
                if (Vector3.DistanceSquared(z.Position, checkPos) > z.Radius * z.Radius) continue;
                if (Meitou.Simulation.Weather.WeatherSystem.Protection(cold, z.Affect) < 0.99f)
                    return true;
            }
        }

        return cold.Weather is Meitou.Data.World.WeatherAffecting.Acid
            or Meitou.Data.World.WeatherAffecting.Burning
            or Meitou.Data.World.WeatherAffecting.Gas
            && cold.WeatherStrength > 0.05f
            && cold.WeatherProtection < 0.99f;
    }

    /// <summary>
    /// Picks the preferred indoor building (barracks/home first, else nearest complete non-ruined shell building) for sheltering a guard from lethal weather.
    /// </summary>
    BuildSite? FindTownWeatherShelter(World world, PlayerTown town, string preferredHomeId, Vector3 fromPos)
    {
        if (!string.IsNullOrEmpty(preferredHomeId)
            && world.Buildings.Find(preferredHomeId) is { Complete: true, Destroyed: false, Ruined: false } pref
            && RuleRecords.Contains(pref.Record) && !GateRecords.Contains(pref.Record)
            && TownOf(world, pref) == town.Number
            && !world.Fixtures.AllDoorsLocked(pref.Id))
        {
            return pref;
        }

        BuildSite? best = null;
        float bestD2 = float.MaxValue;
        var pos2 = new Vector2(fromPos.X, fromPos.Z);
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (site.Ruined || !string.IsNullOrEmpty(site.Parent)) continue;
            if (!RuleRecords.Contains(site.Record) || GateRecords.Contains(site.Record)) continue;
            if (world.Fixtures.AllDoorsLocked(site.Id)) continue;
            float d2 = Vector2.DistanceSquared(pos2, new(site.Position.X, site.Position.Z));
            if (d2 < bestD2 || (d2 == bestD2 && StringComparer.Ordinal.Compare(site.Id, best?.Id) < 0))
            {
                best = site;
                bestD2 = d2;
            }
        }
        return best;
    }

    /// <summary>
    /// Keeps an unprotected guard indoors during peacetime acid rain, burning, or gas weather, releasing them immediately on active combat or muster.
    /// </summary>
    bool HandleGuardWeatherShelter(World world, PlayerTown town, TownState state, ulong id, CharacterId m, int slot, CharacterCold cold,
        string homeId, ref bool? activeFight, bool isGateGuard)
    {
        if (_mustered.ContainsKey(state.Key) || (activeFight ??= TownInActiveFight(world, town, state)))
        {
            // Clear any in-progress shelter walk so combat/muster/patrol immediately takes over.
            if (_patrolWalks.TryGetValue(id, out var sLeg) && cold.OrderQueue.Front is { IsMove: true } sm
                && Vector2.DistanceSquared(new(sm.Point.X, sm.Point.Z), new(sLeg.X, sLeg.Z)) <= 25f)
            {
                cold.OrderQueue.Clear();
                _patrolWalks.Remove(id);
            }
            return false;
        }
        var pos = world.Characters.Next[slot].Position;
        if (!TakesUnshelteredWeatherHarm(world, cold, pos)) return false;
        if (FindTownWeatherShelter(world, town, homeId, pos) is not { } shelter) return false;

        if (isGateGuard)
        {
            _gatePostActive.Remove(id);
            if (cold.Running is { Row: (TaskType)GateGuardRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
        }

        if (!world.Sight.Inside(slot))
        {
            bool alreadyHeading = _patrolWalks.TryGetValue(id, out var curLeg)
                && Vector2.DistanceSquared(new(curLeg.X, curLeg.Z), new(shelter.Position.X, shelter.Position.Z)) <= 64f
                && PlayerOrders.Holds(world, slot);
            if (!alreadyHeading && world.GiveOrder(m, TaskType.MoveCusOrdered, point: shelter.Position).Verdict == OrderVerdict.Run)
                _patrolWalks[id] = shelter.Position;
        }
        else if (world.Characters.Next[slot].Task == (byte)CharacterTask.GoTo && cold.Running is { Row: TaskType.PatrolTown })
        {
            TaskStart.End(world, slot, TaskEnd.Stopped);
        }
        return true;
    }

    /// <summary>
    /// Detects an outdoor guard actively stuck repeatedly failing navmesh steps at the same spot (15+ seconds) and nudges them onto a validated
    /// walkable outdoor town recovery point. Never interrupts player orders, carriers, or indoor/upper-floor characters.
    /// </summary>
    bool TryUnstuckGuard(World world, PlayerTown town, ulong id, CharacterId m, int slot, CharacterCold cold, string homeId, string? gateId = null)
    {
        var table = world.Characters;
        byte task = table.Next[slot].Task;
        bool tryingToMove = task == (byte)CharacterTask.GoTo
            || (_patrolWalks.ContainsKey(id) && task == (byte)CharacterTask.Idle)
            || (_gatePostActive.TryGetValue(id, out var gpost) && task == (byte)CharacterTask.Idle
                && Vector2.DistanceSquared(new(table.Next[slot].Position.X, table.Next[slot].Position.Z), new(gpost.Spot.X, gpost.Spot.Z)) > 256f);
        if (!cold.PathFailed || !tryingToMove || cold.InCombat || cold.InSomething != HeldState.None
            || !cold.CarriedBy.IsNone || !cold.Carrying.IsNone || world.Sight.Inside(slot)
            || (PlayerOrders.Holds(world, slot) && !_patrolWalks.ContainsKey(id)))
        {
            _stuckNavChecks.Remove(id);
            return false;
        }

        var pos = table.Next[slot].Position;
        if (_stuckNavChecks.TryGetValue(id, out var prev)
            && Vector2.DistanceSquared(new(prev.Pos.X, prev.Pos.Z), new(pos.X, pos.Z)) <= 9f)
        {
            int nextCount = prev.Count + 1;
            if (nextCount < 3)
            {
                _stuckNavChecks[id] = (prev.Pos, nextCount);
                return false;
            }
        }
        else
        {
            _stuckNavChecks[id] = (pos, 1);
            return false;
        }

        Vector3 candidate = town.Position;
        if (!string.IsNullOrEmpty(gateId) && world.Buildings.Find(gateId) is { Complete: true, Destroyed: false } gateSite)
            candidate = GateRallyPoint(world, town, gateSite);
        else if (!string.IsNullOrEmpty(homeId) && world.Buildings.Find(homeId) is { Complete: true, Destroyed: false } homeSite)
            candidate = homeSite.Position;
        else
        {
            var waypoints = CollectPatrolWaypoints(world, town);
            if (waypoints.Count > 0) candidate = waypoints[(int)(id % (ulong)waypoints.Count)].Pos;
        }

        var walk = world.Walkability;
        if (!walk.TryStand(candidate.X, candidate.Z, candidate.Y, out float sy) || !walk.IsOnSurface(candidate.X, candidate.Z, sy))
        {
            _stuckNavChecks.Remove(id);
            return false;
        }
        var safeSpot = new Vector3(candidate.X, sy, candidate.Z);

        cold.OrderQueue.Clear();
        cold.PathFailed = false;
        _patrolWalks.Remove(id);
        _stuckNavChecks.Remove(id);
        if (task == (byte)CharacterTask.GoTo)
            TaskStart.End(world, slot, TaskEnd.Stopped);
        table.Next[slot].Position = safeSpot;
        DecisionSystem.Request(world, slot);
        Log($"{town.Name}: unstuck {cold.Name} from blocked navmesh spot ({pos.X:0},{pos.Y:0},{pos.Z:0}) -> ({safeSpot.X:0},{safeSpot.Y:0},{safeSpot.Z:0})");
        return true;
    }

    void StepGuardPatrols(World world)
    {
        if (world.Tick % 150 != 0) return;
        var table = world.Characters;
        bool isDay = OnShift(Shift.Day, world.GameHours);

        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town)) continue;
            if (_mustered.ContainsKey(state.Key)) continue;
            var bedCache = new Dictionary<string, List<Fixture>>(StringComparer.Ordinal);
            bool? activeFight = null;

            // 1. Patrol guards (town-wide Patrol guards line + lent guard squads).
            var patrolHours = HoursOf(state.Key, PatrolGuardLine + state.Key);
            int patrolIdx = 0;
            foreach (var (id, tKey) in _patrolGuards)
            {
                if (tKey != state.Key) continue;
                int myIdx = patrolIdx++;
                if (!_residents.TryGetValue(id, out var res)) continue;
                var m = world.LastingIds.Find(new LastingId(id));
                if (m.IsNone || !table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != town.Owner) continue;
                bool unpaid = _pay.TryGetValue(id, out var pay) && pay.Unpaid > 0;
                if (!unpaid && _bedHealing.ContainsKey(id) && !TooHurtToMuster(cold) && (activeFight ??= TownInActiveFight(world, town, state)))
                    WakeForDuty(world, m, slot, cold, id, clearPatrolWalk: true, allowWakeHealing: true);
                if (!CanStartAssignedDuty(world, state.Key, id, m, slot, cold, allowWakeFromBedOrder: true) || unpaid)
                {
                    _patrolWalks.Remove(id);
                    continue;
                }

                bool onShift = patrolHours switch
                {
                    Hours.Day => isDay,
                    Hours.Night => !isDay,
                    Hours.TwoShifts => (myIdx % 2 == 0) == isDay,
                    _ => true,
                };
                if (!PlayerOrders.Holds(world, slot)) _patrolWalks.Remove(id);
                if (!onShift)
                {
                    StepUnifiedGuardOffShift(world, town, state, id, m, slot, cold, res.Home, bedCache, ref activeFight);
                    continue;
                }

                WakeForDuty(world, m, slot, cold, id, clearPatrolWalk: false);
                if (TryUnstuckGuard(world, town, id, m, slot, cold, res.Home)) continue;
                if (HandleGuardWeatherShelter(world, town, state, id, m, slot, cold, res.Home, ref activeFight, isGateGuard: false)) continue;
                // When the guard's AI package weighs PatrolTown (4-Fiefdom.mod), let Patrol hometown walk them smoothly rather than competing with
                // running MoveCusOrdered legs. Fall back to building waypoints only when no PatrolTown goal is active.
                StepUnifiedPatrolWalk(world, town, id, m, slot, useStepCounter: true);
            }

            // 2. Gate guards: hold GateGuardRow in a 2-left / 2-right flanking formation on the inside of their assigned gate, facing out.
            var activeGateIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var gate in FinishedGates(world, town))
            {
                activeGateIds.Add(gate.Id);
                var assigned = new List<ulong>(GuardsPerGate);
                foreach (var (id, info) in _gateGuards)
                    if (info.Town == state.Key && info.Gate == gate.Id) assigned.Add(id);
                if (assigned.Count == 0) continue;

                var gateHours = HoursOf(state.Key, GateGuardLine + gate.Id);
                int gateCap = EffectiveGatePlaces(state.Key, gate.Id);
                var (spots, outDir) = GateFlankSpots(world, town, gate);
                float outYaw = MathF.Atan2(outDir.X, outDir.Y);
                int onShiftSlot = 0;

                for (int idx = 0; idx < assigned.Count; idx++)
                {
                    ulong id = assigned[idx];
                    if (!_residents.TryGetValue(id, out var res)) continue;
                    var m = world.LastingIds.Find(new LastingId(id));
                    if (m.IsNone || !table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive) continue;
                    if (IsResidentAwayCaptured(world, id, state.Key))
                    {
                        _gatePostActive.Remove(id);
                        continue;
                    }
                    if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != town.Owner) continue;
                    bool unpaid = _pay.TryGetValue(id, out var pay) && pay.Unpaid > 0;
                    if (!unpaid && _bedHealing.ContainsKey(id) && !TooHurtToMuster(cold) && (activeFight ??= TownInActiveFight(world, town, state)))
                        WakeForDuty(world, m, slot, cold, id, clearPatrolWalk: true, allowWakeHealing: true);
                    if (!CanStartAssignedDuty(world, state.Key, id, m, slot, cold, allowWakeFromBedOrder: true) || unpaid)
                    {
                        _gatePostActive.Remove(id);
                        _patrolWalks.Remove(id);
                        if (cold.Running is { Row: (TaskType)GateGuardRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                        continue;
                    }

                    bool onShift = gateHours switch
                    {
                        Hours.Day => isDay,
                        Hours.Night => !isDay,
                        Hours.TwoShifts => (idx % 2 == 0) == isDay,
                        _ => true,
                    };
                    if (!PlayerOrders.Holds(world, slot)) _patrolWalks.Remove(id);
                    if (!onShift || onShiftSlot >= gateCap)
                    {
                        _gatePostActive.Remove(id);
                        if (cold.Running is { Row: (TaskType)GateGuardRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                        if (!onShift) StepUnifiedGuardOffShift(world, town, state, id, m, slot, cold, res.Home, bedCache, ref activeFight);
                        continue;
                    }

                    bool woke = WakeForDuty(world, m, slot, cold, id, clearPatrolWalk: true);
                    if (TryUnstuckGuard(world, town, id, m, slot, cold, res.Home, gate.Id)) continue;
                    if (HandleGuardWeatherShelter(world, town, state, id, m, slot, cold, res.Home, ref activeFight, isGateGuard: true)) continue;
                    var target = spots[onShiftSlot++ % GuardsPerGate];
                    StepUnifiedGateGuardPost(world, id, slot, cold, gate.Id, target, outYaw, insertAtTop: true, woke: woke);
                }
            }

            // Pause gate-post jobs for gate guards whose gate is currently not complete (for example while upgrading).
            foreach (var (id, info) in _gateGuards)
            {
                if (info.Town != state.Key || activeGateIds.Contains(info.Gate)) continue;
                _gatePostActive.Remove(id);
                _gateRetry.Remove(id);
                var m = world.LastingIds.Find(new LastingId(id));
                if (!m.IsNone && table.TryResolveNext(m, out int slot) && table.Cold(slot) is { } cold && HasRow(cold, GateGuardRow))
                    DropGateGuardJob(world, slot, cold);
            }
        }
    }

    /// <summary>
    /// Removes all patrol-guard and gate-guard tracking for <paramref name="id"/> and strips any lingering gate-post job from the character.
    /// </summary>
    void ClearGuardTracking(World world, ulong id)
    {
        _patrolGuards.Remove(id);
        _gateGuards.Remove(id);
        _patrolWalks.Remove(id);
        _gatePostActive.Remove(id);
        _gateRetry.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone) ReleaseFromMuster(world, c);
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            DropGateGuardJob(world, slot, cold);
    }

    void DropGateGuardJob(World world, int slot, CharacterCold cold)
    {
        DropRow(world, slot, cold, GateGuardRow);
    }

    sealed class GateGuardJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, InCombat: false, LastingId.IsNone: false } cold || !IsHumanMember(world, cold))
                return DecisionCheck.No("unavailable");
            if (!cold.CarriedBy.IsNone || table.Next[slot].Task == (byte)CharacterTask.Treat)
                return DecisionCheck.No("busy");
            ulong lid = cold.LastingId.Value;
            if (system._bedHealing.ContainsKey(lid) || system._hunts.ContainsKey(table.IdOf(slot)) || system._kitTrips.ContainsKey(lid))
                return DecisionCheck.No("busy");
            if ((!system._gateGuards.ContainsKey(lid) && !system.HasCustomDuty(lid, CustomDutyKind.GuardGate))
                || !system._gatePostActive.TryGetValue(lid, out var post))
                return DecisionCheck.No("off gate duty");
            var task = (CharacterTask)table.Next[slot].Task;
            if (cold.Running is { Row: (TaskType)GateGuardRow, Source: TaskSource.Job } run && run.Job == jobIndex && run.Runs(task))
            {
                if (task == CharacterTask.GoTo) return DecisionCheck.Runs;
                if (task == CharacterTask.Idle)
                {
                    var pos = table.Next[slot].Position;
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(post.Spot.X, post.Spot.Z));
                    if (dist <= 16f || (system._gateRetry.TryGetValue(lid, out long until) && world.Tick < until))
                        return DecisionCheck.Runs;
                }
            }
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int jobIndex)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { LastingId.IsNone: false } cold
                || !system._gatePostActive.TryGetValue(cold.LastingId.Value, out var post)) return;
            ulong lid = cold.LastingId.Value;
            bool justFailed = cold.PathFailed && cold.Running is { Row: (TaskType)GateGuardRow, Task: CharacterTask.GoTo };
            if (justFailed)
            {
                system._gateRetry[lid] = world.Tick + 150;
                cold.PathFailed = false;
            }
            var pos = table.Next[slot].Position;
            float dist = Vector2.Distance(new(pos.X, pos.Z), new(post.Spot.X, post.Spot.Z));
            bool inRetry = system._gateRetry.TryGetValue(lid, out long retryUntil) && world.Tick < retryUntil;
            bool walk = dist > 12f && !inRetry;
            if (walk) cold.PathFailed = false;
            TaskStart.Start(world, slot, new TaskRequest(walk ? CharacterTask.GoTo : CharacterTask.Idle, (TaskType)GateGuardRow, TaskSource.Job)
            {
                Job = jobIndex,
                Point = post.Spot,
                Mode = SpeedMode.Walk,
            });
            if (!walk) table.Next[slot].Yaw = post.OutYaw;
        }
    }

    /// <summary>
    /// Whether <paramref name="site"/> is still a valid wall gate for keeping gate-guard assignments: standing complete gates and gates
    /// temporarily incomplete only while upgrading stay valid, whereas dismantled, dismantling, destroyed, ruined, or non-gate sites do not.
    /// </summary>
    internal static bool IsGateValidForAssignment(BuildSite? site, IReadOnlySet<string> gateRecords) =>
        site is { Destroyed: false, Ruined: false, Dismantling: false }
        && (site.Complete || site.Upgrading)
        && gateRecords.Contains(site.Record);

    /// <summary>
    /// Releases gate guards whose gate was dismantled, destroyed, or ruined (leaving gates temporarily incomplete only while upgrading).
    /// If a gate guard lives in a Guards barracks with no free Residents bed (or belongs to a lent guard squad), converts them to a regular
    /// town patrol guard and drops <see cref="GateGuardRow"/> rather than leaving them stuck on a vanished gate.
    /// </summary>
    void PruneDemolishedGateGuards(World world)
    {
        if (_gateGuards.Count == 0) return;
        var table = world.Characters;
        foreach (var (id, info) in _gateGuards.ToList())
        {
            if (IsGateValidForAssignment(world.Buildings.Find(info.Gate), GateRecords)) continue;

            if (FindTown(world, info.Town) is { } gtown && _residents.TryGetValue(id, out var gr))
            {
                if (Release(world, gtown, id, tell: false))
                {
                    TownOf(info.Town).Tell(world.GameHours, $"{gr.Name} left the gate guards: the gate is gone");
                    Log($"{gtown.Name}: {gr.Name} left the gate guards (gate {info.Gate} is gone)");
                }
                else
                {
                    _gateGuards.Remove(id);
                    _gatePostActive.Remove(id);
                    _gateRetry.Remove(id);
                    _patrolWalks.Remove(id);
                    _patrolGuards[id] = info.Town;
                    var c = world.LastingIds.Find(new LastingId(id));
                    if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold)
                    {
                        var gstate = TownOf(info.Town);
                        if (!IsResidentAwayCaptured(world, id, info.Town)
                            && gstate.JobUniforms.TryGetValue(GateGuardUniformKey, out var gateUni) && gateUni.Count > 0)
                        {
                            List<string> gateOnly = gstate.Uniform.Count == 0
                                ? gateUni
                                : gateUni.Where(e => !gstate.Uniform.Contains(e, StringComparer.Ordinal)).ToList();
                            if (gateOnly.Count > 0)
                                HandInUniform(world, gtown, gstate, cold, FindSiteOrShell(world, gr.Home), gateOnly);
                        }
                        DropGateGuardJob(world, slot, cold);
                    }
                    TownOf(info.Town).Tell(world.GameHours, $"{gr.Name} moved to town guards: the gate is gone");
                    Log($"{gtown.Name}: {gr.Name} moved from vanished gate {info.Gate} to town guards (no free resident bed)");
                    _dirty = true;
                }
            }
            else
            {
                ClearGuardTracking(world, id);
                _dirty = true;
            }
        }
    }

    /// <summary>
    /// Once a game day: checks lent squads, releases gate guards whose gate is gone, relocates guards whose home building is gone,
    /// and gently moves resident-housed guards into free <c>Lives here: Guards</c> barracks beds when available.
    /// </summary>
    void CheckGuards(World world)
    {
        foreach (var lent in _lent.Values.ToList())
        {
            bool ok = FindSiteOrShell(world, lent.HomeSite) is { Complete: true, Destroyed: false, Ruined: false }
                && (lent.Role == LendRole.Guards
                    ? (_rules.GetValueOrDefault(lent.HomeSite) & (BuildingRule.Guards | BuildingRule.Residents)) != 0
                    : (_rules.GetValueOrDefault(lent.HomeSite) & BuildingRule.Residents) != 0);
            if (!ok) ReturnLentForBuilding(world, lent.HomeSite, "building gone");
        }

        PruneDemolishedGateGuards(world);

        var table = world.Characters;
        foreach (var (id, r) in _residents.ToList())
        {
            if (!IsGuardOrCustomGuard(id) || IsInPrisonerConvoy(id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { } cold || !IsHumanMember(world, cold)
                || InRoadSquad(world, cold.SquadId)) continue;
            if (FindTown(world, r.Town) is not { } town) continue;

            bool robot = IsRobot(cold);
            if (robot)
            {
                if (!IsLentSquad(cold.SquadId))
                {
                    var curSq = world.Squads.Find(cold.SquadId);
                    string curTag = curSq is not null && curSq.ModTags.TryGetValue(ModId, out string? ct) ? ct : "";
                    bool inRobotGuard = ParseRobotSquadTown(curTag, out bool rg) is { } rk && rg && rk == r.Town;
                    if (!inRobotGuard && RobotGuardSquad(world, town, r.Town) is { } rgs)
                        MoveTo(world, c, rgs);
                }
                if (r.Home.Length > 0)
                {
                    _residents[id] = r with { Home = "" };
                    _dirty = true;
                }
                continue;
            }

            var homeRules = _rules.GetValueOrDefault(r.Home);
            bool standing = world.Buildings.Find(r.Home) is { Complete: true, Destroyed: false, Ruined: false }
                && (homeRules & (BuildingRule.Guards | BuildingRule.Residents)) != 0;

            if (!standing)
            {
                var nextSite = PickGuardHome(world, town, "", robot: false);
                if (nextSite is not null && GuardSquad(world, town, nextSite) is { } nextSq && MoveTo(world, c, nextSq))
                {
                    _residents[id] = r with { Home = nextSite.Id };
                    _dirty = true;
                }
                else if (IsGuard(id)) Release(world, town, id);
                else StopCustomJob(world, id);
                continue;
            }

            // If this guard lives in a general Residents house and a dedicated Guards barracks has a free bed, prefer the barracks.
            if ((homeRules & BuildingRule.Guards) == 0 && !IsLentSquad(cold.SquadId) && !cold.InCombat
                && cold.Medical is { Incapacitated: false } && InTown(table.Next[slot].Position, town))
            {
                var barracks = Guardhouses(world, town);
                var picked = robot ? barracks.OrderBy(h => h.Members).FirstOrDefault() : barracks.FirstOrDefault(h => h.Free > 0);
                if (picked is not null && GuardSquad(world, town, picked.Site) is { } bSquad && MoveTo(world, c, bSquad))
                {
                    _residents[id] = r with { Home = picked.Site.Id };
                    Log($"{town.Name}: {r.Name} moved into guard barracks {picked.Site.Name} ({picked.Site.Id})");
                    _dirty = true;
                }
            }
        }
    }

    void WriteGuards(BinaryWriter w)
    {
        w.Write(_patrolGuards.Count);
        foreach (var (id, town) in _patrolGuards)
        {
            w.Write(id);
            w.Write(town);
        }
        w.Write(_gateGuards.Count);
        foreach (var (id, info) in _gateGuards)
        {
            w.Write(id);
            w.Write(info.Town);
            w.Write(info.Gate);
        }
    }

    void ReadGuards(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--) _patrolGuards[r.ReadUInt64()] = r.ReadString();
        for (int n = r.ReadInt32(); n > 0; n--) _gateGuards[r.ReadUInt64()] = (r.ReadString(), r.ReadString());
    }

    /// <summary>
    /// Migrates pre-format-29 saves where guards were identified only by living in a <see cref="BuildingRule.Guards"/> building.
    /// Clears the retired <see cref="BuildingRule.GateDuty"/> bit so old Gate-duty guardhouses become Patrol guards cleanly.
    /// </summary>
    void MigrateOldGuards()
    {
        foreach (var (id, r) in _residents)
            if ((_rules.GetValueOrDefault(r.Home) & BuildingRule.Guards) != 0)
                _patrolGuards[id] = r.Town;

        foreach (string siteId in _rules.Keys.ToList())
        {
            var rules = _rules[siteId];
            if ((rules & BuildingRule.GateDuty) != 0)
                _rules[siteId] = rules & ~BuildingRule.GateDuty;
        }
    }

    void HashGuards(ref StateHasher hasher)
    {
        foreach (var (id, town) in _patrolGuards)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(town) + 910);
        }
        foreach (var (id, info) in _gateGuards)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(info.Town) + 920);
            hasher.Add(Rng.StableHash(info.Gate) + 930);
        }
    }

    #region Corpse disposal (caged dead and bodies in town)

    sealed class CorpseJob
    {
        public CharacterId Corpse;
        public string CorpseName = "";
        public string? FurnaceId;
        public Vector3 DumpPoint;
        public bool ViaGate;
        public bool PickedUp;
        public long WalkLimit;
    }

    readonly Dictionary<ulong, CorpseJob> _corpseJobs = [];
    readonly Dictionary<CharacterId, long> _corpseRetry = [];
    /// <summary>Corpses already dropped outside a town gate (when no furnace exists) so guards do not walk back out to re-fetch them.</summary>
    readonly HashSet<CharacterId> _dumpedCorpses = [];

    /// <summary>
    /// Every tick while corpse hauls run: the tick a guard lifts a corpse, immediately issues the walk order to the furnace or drop point
    /// before the guard package's own Putting down goal can drop it. Also completes the feed or drop on the exact arrival tick.
    /// </summary>
    void CatchCorpsePickups(World world)
    {
        var table = world.Characters;
        List<ulong>? finished = null;
        foreach (var (guardId, job) in _corpseJobs)
        {
            var gc = world.LastingIds.Find(new LastingId(guardId));
            if (gc.IsNone || !table.TryResolveNext(gc, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || !IsHumanMember(world, cold)
                || cold.Carrying != job.Corpse) continue;

            var pos = table.Next[slot].Position;
            if (!job.PickedUp)
            {
                Vector3 dest = job.FurnaceId is { } f0 && world.Buildings.Find(f0) is { Complete: true, Destroyed: false } fs0
                    ? fs0.Position : job.DumpPoint;
                if (world.GiveOrder(gc, TaskType.MoveCusOrdered, point: dest).Verdict != OrderVerdict.Run) continue;
                job.PickedUp = true;
                job.WalkLimit = world.Tick + 3600;
                continue;
            }

            if (job.FurnaceId is { } fid && world.Buildings.Find(fid) is { Complete: true, Destroyed: false } furnace)
            {
                if (Vector2.Distance(new(pos.X, pos.Z), new(furnace.Position.X, furnace.Position.Z)) <= 32f)
                {
                    if (_carry is not null
                        && CorpseDisposal.Feed(world, _carry, slot, furnace.Position, "Incinerated"))
                    {
                        Log($"{cold.Name}: incinerated corpse {job.CorpseName} in {furnace.Name}");
                    }
                    else
                    {
                        world.GiveOrder(gc, TaskType.PutDownObject, point: pos);
                    }
                    (finished ??= []).Add(guardId);
                }
            }
            else if (Vector2.Distance(new(pos.X, pos.Z), new(job.DumpPoint.X, job.DumpPoint.Z)) <= 36f)
            {
                var put = world.GiveOrder(gc, TaskType.PutDownObject, point: pos);
                if (put.Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
                if (job.ViaGate) _dumpedCorpses.Add(job.Corpse);
                Log($"{cold.Name}: dumped corpse {job.CorpseName} {(job.ViaGate ? "outside the gate" : "outside town")}");
                (finished ??= []).Add(guardId);
            }
        }
        if (finished is not null)
            foreach (var id in finished) _corpseJobs.Remove(id);
    }

    /// <summary>
    /// Town guards (and free jailors) clear dead bodies from town cages and off the ground inside town: into a complete Corpse Furnace when the
    /// town has one, otherwise carried outside the nearest wall gate (or outside the town perimeter when no gate exists) so they decay normally.
    /// </summary>
    void StepCorpseDisposal(World world)
    {
        var table = world.Characters;

        // Prune expired retries and decayed dumped corpses.
        foreach (var (cid, until) in _corpseRetry.ToList())
            if (until <= world.Tick || !table.IsAlive(cid)) _corpseRetry.Remove(cid);
        if (_dumpedCorpses.Count > 0)
            _dumpedCorpses.RemoveWhere(cid => !table.IsAlive(cid));

        // Advance active corpse disposal jobs.
        foreach (var (guardId, job) in _corpseJobs.ToList())
        {
            var gc = world.LastingIds.Find(new LastingId(guardId));
            if (gc.IsNone || !table.TryResolveNext(gc, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || !IsHumanMember(world, cold)
                || cold.InCombat || (_pay.TryGetValue(guardId, out var pay) && pay.Unpaid > 0))
            {
                _corpseJobs.Remove(guardId);
                continue;
            }
            if (_hunts.ContainsKey(gc) || (_residents.TryGetValue(guardId, out var hauler) && _mustered.ContainsKey(hauler.Town)))
            {
                // Taken by the captain's muster or a hunt: end the job now rather than let its walk run out and count against the body.
                if (cold.Carrying == job.Corpse && world.GiveOrder(gc, TaskType.PutDownObject, point: table.Next[slot].Position).Verdict != OrderVerdict.Run)
                    _carry?.LetGo(world, slot);
                _corpseJobs.Remove(guardId);
                continue;
            }

            if (!table.TryResolveNext(job.Corpse, out int bslot) || !table.Next[bslot].Alive
                || table.Cold(bslot) is not { Medical.Dead: true })
            {
                _corpseJobs.Remove(guardId);
                continue;
            }

            if (!job.PickedUp)
            {
                if (cold.Carrying == job.Corpse)
                {
                    job.PickedUp = true;
                    job.WalkLimit = world.Tick + 3600;
                    Vector3 dest = job.FurnaceId is { } f0 && world.Buildings.Find(f0) is { Complete: true, Destroyed: false } fs0
                        ? fs0.Position : job.DumpPoint;
                    world.GiveOrder(gc, TaskType.MoveCusOrdered, point: dest);
                    continue;
                }
                if (table.Cold(bslot) is { CarriedBy.IsNone: false })
                {
                    // Someone else picked the body up first.
                    _corpseJobs.Remove(guardId);
                    continue;
                }
                if (world.Tick > job.WalkLimit)
                {
                    if (PlayerOrders.Holds(world, slot)) EnqueueOrderForChar(world, gc, new StopCommand([gc]) { Tick = world.Tick + 1 });
                    _corpseRetry[job.Corpse] = world.Tick + 900;
                    NoteReachFailure(world.Tick, job.Corpse, table.Next[bslot].Position, cold.Name, job.CorpseName);
                    _corpseJobs.Remove(guardId);
                }
                continue;
            }

            if (cold.Carrying != job.Corpse)
            {
                _corpseJobs.Remove(guardId);
                continue;
            }

            var pos = table.Next[slot].Position;
            if (job.FurnaceId is { } fid && world.Buildings.Find(fid) is { Complete: true, Destroyed: false } furnace)
            {
                if (Vector2.Distance(new(pos.X, pos.Z), new(furnace.Position.X, furnace.Position.Z)) <= 32f)
                {
                    if (_carry is not null
                        && CorpseDisposal.Feed(world, _carry, slot, furnace.Position, "Incinerated"))
                    {
                        Log($"{cold.Name}: incinerated corpse {job.CorpseName} in {furnace.Name}");
                    }
                    else
                    {
                        world.GiveOrder(gc, TaskType.PutDownObject, point: pos);
                    }
                    _corpseJobs.Remove(guardId);
                    continue;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    world.GiveOrder(gc, TaskType.MoveCusOrdered, point: furnace.Position);
            }
            else
            {
                if (Vector2.Distance(new(pos.X, pos.Z), new(job.DumpPoint.X, job.DumpPoint.Z)) <= 36f)
                {
                    var put = world.GiveOrder(gc, TaskType.PutDownObject, point: pos);
                    if (put.Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
                    if (job.ViaGate) _dumpedCorpses.Add(job.Corpse);
                    Log($"{cold.Name}: dumped corpse {job.CorpseName} {(job.ViaGate ? "outside the gate" : "outside town")}");
                    _corpseJobs.Remove(guardId);
                    continue;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    world.GiveOrder(gc, TaskType.MoveCusOrdered, point: job.DumpPoint);
            }

            if (world.Tick > job.WalkLimit)
            {
                var put = world.GiveOrder(gc, TaskType.PutDownObject, point: pos);
                if (put.Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
                _corpseRetry[job.Corpse] = world.Tick + 900;
                NoteCorpseCarryFailure(world.Tick, job.Corpse, pos, cold.Name, job.CorpseName);
                _corpseJobs.Remove(guardId);
            }
        }

        // Assign new corpse jobs (and adopt any guard/jailor still carrying a dead body after a reload) every 3 seconds (90 ticks).
        if (world.Tick % 90 != 0) return;

        var claimed = new HashSet<CharacterId>(_corpseJobs.Values.Select(j => j.Corpse));
        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town)) continue;
            if (_mustered.ContainsKey(state.Key)) continue;

            var centre = Centre(town);
            float r2 = town.Radius * town.Radius;

            // Find a complete player-owned Corpse Furnace in this town, if one exists.
            string? furnaceId = null;
            foreach (var (m, fsite) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
            {
                if (m.Data.Function != TownBuildings.CorpseDisposalFunction) continue;
                furnaceId = fsite.Id;
                break;
            }

            // Adopt any guard or jailor carrying a dead body without an active corpse job (e.g. after save/reload).
            foreach (var (id, resident) in _residents)
            {
                if (resident.Town != state.Key || _corpseJobs.ContainsKey(id)) continue;
                if (!IsGuard(id) && !_jailors.ContainsKey(id) && !CustomDutyActive(world, id, CustomDutyKind.CorpseDisposal)) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != town.Owner) continue;
                if (cold.Carrying.IsNone || !table.TryResolveNext(cold.Carrying, out int bs) || !table.Next[bs].Alive) continue;
                if (table.Cold(bs) is not { Medical.Dead: true } deadBody) continue;
                var at = table.Next[slot].Position;
                bool viaGate = TryGateDropPoint(world, town, at, out var dump);
                if (!viaGate)
                {
                    Vector2 dir = new Vector2(at.X - centre.X, at.Z - centre.Y);
                    dir = dir.LengthSquared() < 1f ? new Vector2(1f, 0f) : Vector2.Normalize(dir);
                    dump = new Vector3(centre.X + dir.X * (town.Radius + 130f), at.Y, centre.Y + dir.Y * (town.Radius + 130f));
                }
                _corpseJobs[id] = new CorpseJob
                {
                    Corpse = cold.Carrying,
                    CorpseName = deadBody.Name,
                    FurnaceId = furnaceId,
                    DumpPoint = dump,
                    ViaGate = viaGate,
                    PickedUp = true,
                    WalkLimit = world.Tick + 3600,
                };
                claimed.Add(cold.Carrying);
            }

            // Priority 1: dead occupants stuck inside player-owned cages in this town (caged corpses never decay; unlock player cage if locked).
            var corpses = new List<(CharacterId Id, Vector3 Pos, string Name, Fixture? Cage)>();
            foreach (var f in world.Fixtures.All)
            {
                if (f.Kind != FixtureKind.Cage || f.Owner != town.Owner || f.Occupant.IsNone) continue;
                if (claimed.Contains(f.Occupant) || _corpseRetry.ContainsKey(f.Occupant) || ReachGivenUp(f.Occupant, f.Position) || CorpseCarryGivenUp(f.Occupant, f.Position)) continue;
                if (CageBuildingOf(world, f.Id) is not { Complete: true, Destroyed: false } csite || csite.Owner != town.Owner || TownOf(world, csite) != town.Number) continue;
                if (!table.TryResolveNext(f.Occupant, out int s) || !table.Next[s].Alive) continue;
                if (table.Cold(s) is not { Medical.Dead: true, Race.Carriable: true } body || !body.CarriedBy.IsNone) continue;
                corpses.Add((f.Occupant, f.Position, body.Name, f));
                claimed.Add(f.Occupant);
            }

            // Whether this town has an active conscious paid Butcher or Beast Handler who should loot wild/hostile dead animals before disposal.
            bool hasActiveButcher = false;
            foreach (var (bid, bres) in _residents)
            {
                if (bres.Town != state.Key) continue;
                bool roleButcher = _handlers.ContainsKey(bid) || CustomDutyActive(world, bid, CustomDutyKind.Butcher);
                if (!roleButcher || PayOf(bid).Unpaid > 0 || IsResidentAwayCaptured(world, bid, state.Key)) continue;
                var bc = world.LastingIds.Find(new LastingId(bid));
                if (!bc.IsNone && table.TryResolveNext(bc, out int bslot) && table.Next[bslot].Alive
                    && table.Cold(bslot) is { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false })
                {
                    hasActiveButcher = true;
                    break;
                }
            }
            long butcherExpiryTicks = (long)(5.0 * World.SecondsPerGameHour / (world.TickSeconds > 0 ? world.TickSeconds : (1.0 / 30.0)));

            // Priority 2: dead non-member bodies lying on the ground inside town.
            for (int s = 0; s < table.HighWater; s++)
            {
                if (!table.Next[s].Alive || table.Cold(s) is not { Medical.Dead: true, IsImprisoned: false } body || body.Faction == town.Owner) continue;
                if (!body.CarriedBy.IsNone || !CarrySystem.CanBeLifted(body)) continue;
                var cid = table.IdOf(s);
                var pos = table.Next[s].Position;
                if (claimed.Contains(cid) || _corpseRetry.ContainsKey(cid) || ReachGivenUp(cid, pos) || CorpseCarryGivenUp(cid, pos)) continue;
                if (furnaceId is null && (_dumpedCorpses.Contains(cid) || IsOutsideGate(world, town, pos))) continue;
                if (Vector2.DistanceSquared(new(pos.X, pos.Z), centre) > r2) continue;
                if (SquadRegistry.IsAnimal(body))
                {
                    if (_butcherRounds.Values.Any(r => r.Target == cid)) continue;
                    if (hasActiveButcher && body.Inventory is { Items.Count: > 0 } ainv
                        && (body.DiedTick < 0 || world.Tick - body.DiedTick <= butcherExpiryTicks)
                        && (!_butcherSkip.TryGetValue(cid, out long bsUntil) || bsUntil <= world.Tick))
                    {
                        var rels = _aggro?.Relations;
                        bool ally = rels is not null && rels.Contains(body.Faction) && rels.IsAlly(town.Owner, body.Faction);
                        bool notReal = rels is not null && rels.Contains(body.Faction) && rels.Factions[body.Faction].NotReal;
                        bool hostile = CageableHostile(cid, body, state, town.Owner);
                        bool hasLoot = false;
                        for (int ii = 0; ii < ainv.Items.Count; ii++)
                        {
                            var ait = ainv.Items[ii];
                            if (ait.Section == Carried && !ait.LockedOn && ait.Contents is null && ait.Quantity > 0) { hasLoot = true; break; }
                        }
                        if (hasLoot && !ally && (notReal || hostile || ainv.Backpack is null)) continue;
                    }
                }
                corpses.Add((cid, pos, body.Name, null));
                claimed.Add(cid);
            }
            if (corpses.Count == 0) continue;

            // Gather free awake guards (and jailors) inside this town.
            var workers = new List<(ulong Id, CharacterId C, Vector3 Pos)>();
            foreach (var (id, resident) in _residents)
            {
                if (resident.Town != state.Key) continue;
                if (!IsGuard(id) && !_jailors.ContainsKey(id) && !CustomDutyActive(world, id, CustomDutyKind.CorpseDisposal)) continue;
                if (_corpseJobs.ContainsKey(id) || _captiveJobs.ContainsKey(id) || _executions.ContainsKey(id) || _treating.ContainsKey(id) || _kitTrips.ContainsKey(id)
                    || _bedHealing.ContainsKey(id) || _jailorRounds.ContainsKey(id) || IsInPrisonerConvoy(id)) continue;
                if (_pay.TryGetValue(id, out var pay) && pay.Unpaid > 0) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || _hunts.ContainsKey(c) || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != town.Owner) continue;
                if (cold.InCombat || !cold.Carrying.IsNone || table.Next[slot].Task == (byte)CharacterTask.Sleep) continue;
                if (HoldsOtherOrder(world, slot, id)) continue;
                var at = table.Next[slot].Position;
                if (!InTown(at, town)) continue;
                workers.Add((id, c, at));
            }
            if (workers.Count == 0) continue;

            foreach (var corpse in corpses)
            {
                if (workers.Count == 0) break;
                int best = 0;
                for (int i = 1; i < workers.Count; i++)
                    if (Vector3.DistanceSquared(workers[i].Pos, corpse.Pos) < Vector3.DistanceSquared(workers[best].Pos, corpse.Pos)) best = i;
                var w = workers[best];
                workers.RemoveAt(best);

                // Unlock our own cage if locked so LiftOut succeeds on the dead prisoner.
                if (corpse.Cage is { Lock.Locked: true } lockedCage) lockedCage.Lock.Locked = false;

                // Dump point outside the nearest finished gate (or outside town radius when no gate exists) when no Corpse Furnace is built.
                bool viaGate = TryGateDropPoint(world, town, corpse.Pos, out var dump);
                if (!viaGate)
                {
                    Vector2 dir = new Vector2(corpse.Pos.X - centre.X, corpse.Pos.Z - centre.Y);
                    if (dir.LengthSquared() < 1f) dir = new Vector2(1f, 0f);
                    else dir = Vector2.Normalize(dir);
                    dump = new Vector3(centre.X + dir.X * (town.Radius + 130f), corpse.Pos.Y, centre.Y + dir.Y * (town.Radius + 130f));
                }

                _corpseJobs[w.Id] = new CorpseJob
                {
                    Corpse = corpse.Id,
                    CorpseName = corpse.Name,
                    FurnaceId = furnaceId,
                    DumpPoint = dump,
                    ViaGate = viaGate,
                    PickedUp = false,
                    WalkLimit = world.Tick + 1800,
                };
                EnqueueOrderForChar(world, w.C, new PickUpOrder([w.C], corpse.Id) { Tick = world.Tick + 1 });
                Log($"{town.Name}: {_residents[w.Id].Name} sent to dispose of corpse {corpse.Name} ({(furnaceId is not null ? "corpse furnace" : viaGate ? "outside the gate" : "outside town")})");
            }
        }
    }

    #endregion
}
