using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Forbids or allows a bed for Fiefdom town use (excluded from usable bed counts and blocked for residents, guards, visitors, and healing).
/// Any specific bed assignment hibernates while forbidden and returns when allowed again.
/// </summary>
public sealed record SetBedForbidden(string Site, bool Forbidden) : SimCommand, IPausedCommand;

/// <summary>
/// Toggles a non-robot, non-animal town resident in a regular bed's specific assignment list.
/// </summary>
public sealed record ToggleBedOwner(string Site, ulong ResidentId) : SimCommand, IPausedCommand;

/// <summary>
/// Clears all specific resident assignments on a regular bed so any eligible town resident may use it.
/// </summary>
public sealed record ClearBedOwners(string Site) : SimCommand, IPausedCommand;

/// <summary>
/// One bed in a Fiefdom town, for its building panel buttons and the Residents -&gt; Homes bed list.
/// </summary>
public sealed record BedView(
    string Site,
    int Town,
    string Name,
    string BuildingId,
    string BuildingName,
    bool IsRepairBed,
    bool Forbidden,
    IReadOnlyList<(ulong Id, string Name)> Owners);

public sealed partial class FiefdomSystem : IBedFilter
{
    #region Bed state

    sealed record BedFilterSnapshot(
        HashSet<string> Forbidden,
        HashSet<string> Refused,
        Dictionary<string, HashSet<ulong>> Owners,
        HashSet<ulong> Residents,
        HashSet<int> VisitorSquads)
    {
        public static readonly BedFilterSnapshot Empty = new(
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, HashSet<ulong>>(StringComparer.Ordinal),
            [],
            []);
    }

    volatile BedFilterSnapshot _bedFilter = BedFilterSnapshot.Empty;

    /// <summary>
    /// Residents that <see cref="StepBeds"/> redirected into a <see cref="TaskType.UseBed"/> order (runtime-only; keeps morning wake-up
    /// active even if the player later clears all bed rules before 08:00).
    /// </summary>
    readonly HashSet<ulong> _bedRedirected = [];

    /// <summary>
    /// Rebuilds the lock-free bed filter snapshot read concurrently by <see cref="Allows"/> on AI worker threads.
    /// </summary>
    void RebuildBedFilter()
    {
        if (_forbiddenBeds.Count == 0 && _refusedBeds.Count == 0 && _bedOwners.Count == 0)
        {
            _bedFilter = BedFilterSnapshot.Empty;
            return;
        }
        var forbidden = new HashSet<string>(_forbiddenBeds, StringComparer.Ordinal);
        var refused = new HashSet<string>(_refusedBeds, StringComparer.Ordinal);
        var owners = new Dictionary<string, HashSet<ulong>>(_bedOwners.Count, StringComparer.Ordinal);
        foreach (var (bedSiteId, list) in _bedOwners)
            if (list.Count > 0) owners[bedSiteId] = new HashSet<ulong>(list);
        var residents = new HashSet<ulong>(_residents.Keys);
        var visitorSquads = new HashSet<int>();
        if (refused.Count > 0 && _hookWorld is { } w && _groups.Count > 0)
            foreach (var g in _groups.Values)
                if (g.Visiting && PlatoonOf(w, g) is { State: PlatoonState.Loaded } p && p.SquadId >= 0)
                    visitorSquads.Add(p.SquadId);
        _bedFilter = new BedFilterSnapshot(forbidden, refused, owners, residents, visitorSquads);
    }

    /// <summary>
    /// Parallel-safe bed filter (<see cref="IBedFilter"/>): refuses forbidden beds and beds assigned to other residents during the game's bed
    /// search so townsfolk, guards, and visitors never claim them in the first place, while leaving player-controlled squad members free. Beds
    /// another mod's filter refuses are closed to Fiefdom's residents and visiting groups only: who else sleeps there is that mod's business.
    /// </summary>
    public bool Allows(World world, in BedAsk ask)
    {
        var snap = _bedFilter;
        if (snap.Forbidden.Count == 0 && snap.Refused.Count == 0 && snap.Owners.Count == 0) return ask.Allowed;
        if (!ask.Allowed) return false;

        bool forbidden = snap.Forbidden.Contains(ask.Building);
        bool hasOwners = snap.Owners.TryGetValue(ask.Building, out var owners);
        bool refused = snap.Refused.Contains(ask.Building);
        if (!forbidden && !refused && !hasOwners) return true;

        var table = world.Characters;
        if (!table.IsAlive(ask.Sleeper) || table.Cold(ask.Sleeper.Slot) is not { } cold) return true;
        ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;

        if (refused && ((lid != 0 && snap.Residents.Contains(lid)) || (cold.SquadId >= 0 && snap.VisitorSquads.Contains(cold.SquadId))))
            return false;
        if (!forbidden && !hasOwners) return true;

        // Player-controlled squad members of the bed's owning faction (not Fiefdom residents) remain free to use forbidden or assigned beds.
        int bedOwner = world.Buildings.Find(ask.Building)?.Owner ?? -1;
        if (bedOwner >= 0 && cold.Faction == bedOwner && (lid == 0 || !snap.Residents.Contains(lid))) return true;

        if (forbidden) return false;
        return lid != 0 && owners!.Contains(lid);
    }

    /// <summary>
    /// Bed building site IDs forbidden from Fiefdom use (residents, guards, visitors, and bed-healing).
    /// </summary>
    readonly SortedSet<string> _forbiddenBeds = new(StringComparer.Ordinal);

    /// <summary>
    /// Bed building site IDs another mod's bed filter refuses now (<see cref="FiefdomApi.RegisterBedFilter"/>); refreshed on the simulation thread,
    /// so neither saved nor hashed.
    /// </summary>
    readonly HashSet<string> _refusedBeds = new(StringComparer.Ordinal);
    readonly HashSet<string> _refusedBedsScratch = new(StringComparer.Ordinal);
    int _seenBedFilterVersion = -1;

    /// <summary>
    /// Regular bed building site IDs mapped to their assigned non-robot, non-animal resident lasting IDs (sorted).
    /// </summary>
    readonly SortedDictionary<string, List<ulong>> _bedOwners = new(StringComparer.Ordinal);

    /// <summary>
    /// Scratch list for pruning bed state without tick-path allocations.
    /// </summary>
    readonly List<string> _bedPruneScratch = [];

    #endregion

    #region Bed rules

    /// <summary>
    /// Whether the bed at <paramref name="bedSiteId"/> is forbidden for Fiefdom use, by the player or by another mod's bed filter.
    /// </summary>
    bool IsBedForbidden(string bedSiteId) => _forbiddenBeds.Contains(bedSiteId) || _refusedBeds.Contains(bedSiteId);

    bool IsFiefdomVisitorSquad(World world, int squadId)
    {
        if (squadId < 0 || _groups.Count == 0) return false;
        foreach (var g in _groups.Values)
        {
            if (!g.Visiting) continue;
            if (PlatoonOf(world, g) is { State: PlatoonState.Loaded } p && p.SquadId == squadId) return true;
        }
        return false;
    }

    /// <summary>
    /// Asks the bed filters about every bed of the players', and gets Fiefdom's own residents and guests out of the refused ones (without
    /// disturbing non-Fiefdom sleepers managed by another mod). Fast no-op when none is registered.
    /// </summary>
    void RefreshRefusedBeds(World world)
    {
        if (!FiefdomApi.HasBedFilters && _refusedBeds.Count == 0) return;
        _refusedBedsScratch.Clear();
        List<Fixture>? sleptIn = null;
        if (FiefdomApi.HasBedFilters)
            foreach (var f in world.Fixtures.All)
            {
                if (f.Kind != FixtureKind.Bed || !IsHumanFaction(world, f.Owner)) continue;
                if (FiltersAllow(world, f.Building, FiefdomApi.BedFilters, _brokenBedFilters, "bed")) continue;
                _refusedBedsScratch.Add(f.Building);
                if (!f.Occupant.IsNone && world.Characters.TryResolveNext(f.Occupant, out int slot)
                    && world.Characters.Cold(slot) is { } cold)
                {
                    bool isResident = !cold.LastingId.IsNone && _residents.ContainsKey(cold.LastingId.Value);
                    bool isFiefdomGuest = !isResident && (_cityInnStays.ContainsKey(f.Occupant) || IsFiefdomVisitorSquad(world, cold.SquadId));
                    if (isResident || isFiefdomGuest)
                        (sleptIn ??= []).Add(f);
                }
            }
        if (!_refusedBeds.SetEquals(_refusedBedsScratch))
        {
            List<string>? newlyRefused = null;
            if (_cityInnStays.Count > 0)
                foreach (string b in _refusedBedsScratch)
                    if (!_refusedBeds.Contains(b))
                        (newlyRefused ??= []).Add(b);
            _refusedBeds.Clear();
            _refusedBeds.UnionWith(_refusedBedsScratch);
            RebuildBedFilter();
            _dirty = true;
            if (newlyRefused is not null)
            {
                newlyRefused.Sort(StringComparer.Ordinal);
                foreach (string b in newlyRefused) WakeCityInnGuestsIn(world, bedSiteId: b);
            }
        }
        else if (_refusedBeds.Count > 0 && VisitorSquadsChanged(world))
        {
            RebuildBedFilter();
        }
        if (sleptIn is null) return;
        sleptIn.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        foreach (var bed in sleptIn) EvictTownSleeperFromBed(world, bed);
    }

    bool VisitorSquadsChanged(World world)
    {
        var current = _bedFilter.VisitorSquads;
        int count = 0;
        foreach (var g in _groups.Values)
        {
            if (!g.Visiting || PlatoonOf(world, g) is not { State: PlatoonState.Loaded } p || p.SquadId < 0) continue;
            if (!current.Contains(p.SquadId)) return true;
            count++;
        }
        return count != current.Count;
    }

    /// <summary>
    /// Whether the bed at <paramref name="bedSiteId"/> has one or more specific resident assignments.
    /// </summary>
    bool HasBedOwners(string bedSiteId) => _bedOwners.TryGetValue(bedSiteId, out var owners) && owners.Count > 0;

    /// <summary>
    /// Whether <paramref name="residentId"/> is allowed to use the bed at <paramref name="bedSiteId"/>.
    /// </summary>
    bool IsBedAllowedFor(string bedSiteId, ulong residentId)
    {
        if (IsBedForbidden(bedSiteId)) return false;
        if (_bedOwners.TryGetValue(bedSiteId, out var owners) && owners.Count > 0)
            return residentId != 0 && owners.Contains(residentId);
        return true;
    }

    /// <summary>
    /// Whether an active (non-forbidden) bed at <paramref name="bedSiteId"/> is specifically assigned to <paramref name="residentId"/>.
    /// </summary>
    bool IsBedAssignedTo(string bedSiteId, ulong residentId)
        => residentId != 0
           && !IsBedForbidden(bedSiteId)
           && _bedOwners.TryGetValue(bedSiteId, out var owners)
           && owners.Contains(residentId);

    /// <summary>
    /// Whether a visiting traveller may rent the bed at <paramref name="bedSiteId"/> (neither forbidden nor assigned to residents).
    /// </summary>
    bool IsBedAllowedForVisitor(string bedSiteId)
        => !IsBedForbidden(bedSiteId) && !HasBedOwners(bedSiteId);

    /// <summary>
    /// Finds a free, non-forbidden, non-repair bed specifically assigned to <paramref name="residentId"/> (deterministic by bed ID).
    /// </summary>
    Fixture? FindFreeAssignedBed(World world, ulong residentId, HashSet<string>? claimedBeds = null)
    {
        if (residentId == 0 || _bedOwners.Count == 0) return null;
        Fixture? best = null;
        foreach (var (bedSiteId, owners) in _bedOwners)
        {
            if (IsBedForbidden(bedSiteId) || !owners.Contains(residentId)) continue;
            if (world.Buildings.Find(bedSiteId) is not { Complete: true, Destroyed: false, Ruined: false }) continue;
            if (world.Fixtures.Find(bedSiteId + "@bed0") is not { Kind: FixtureKind.Bed, Occupant.IsNone: true } bed) continue;
            if (bed.Bed.Function == TownBuildings.SkeletonBedFunction) continue;
            if (_bedHealing.ContainsValue(bed.Id)) continue;
            if (claimedBeds is not null && claimedBeds.Contains(bed.Id)) continue;
            if (best is null || string.CompareOrdinal(bed.Id, best.Id) < 0) best = bed;
        }
        return best;
    }

    /// <summary>
    /// Finds a free, allowed regular bed in <paramref name="buildingId"/> for <paramref name="residentId"/> (preferring an assigned bed first).
    /// </summary>
    Fixture? FindAllowedHomeBed(World world, string buildingId, ulong residentId)
    {
        if (FindFreeAssignedBed(world, residentId) is { } assigned) return assigned;
        if (string.IsNullOrEmpty(buildingId)) return null;
        Fixture? best = null;
        foreach (var site in GetWorldIndex(world).ChildrenOf(buildingId))
        {
            if (site.Ruined || !IsBedAllowedFor(site.Id, residentId)) continue;
            if (world.Fixtures.Find(site.Id + "@bed0") is not { Kind: FixtureKind.Bed, Occupant.IsNone: true } bed) continue;
            if (bed.Bed.Function == TownBuildings.SkeletonBedFunction) continue;
            if (_bedHealing.ContainsValue(bed.Id)) continue;
            if (best is null || string.CompareOrdinal(bed.Id, best.Id) < 0) best = bed;
        }
        return best;
    }

    #endregion

    #region Bed commands

    bool ApplyBedCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case SetBedForbidden f:
                ApplySetBedForbidden(world, f);
                return true;
            case ToggleBedOwner t:
                ApplyToggleBedOwner(world, t);
                return true;
            case ClearBedOwners c:
                ApplyClearBedOwners(world, c);
                return true;
            default:
                return false;
        }
    }

    void ApplySetBedForbidden(World world, SetBedForbidden cmd)
    {
        if (world.Buildings.Find(cmd.Site) is not { Complete: true, Destroyed: false } site) return;
        if (world.Fixtures.Find(cmd.Site + "@bed0") is not { Kind: FixtureKind.Bed } bed) return;

        bool changed = cmd.Forbidden ? _forbiddenBeds.Add(cmd.Site) : _forbiddenBeds.Remove(cmd.Site);
        if (!changed) return;

        RebuildBedFilter();
        _dirty = true;
        Log($"bed {site.Name} ({cmd.Site}): {(cmd.Forbidden ? "forbidden" : "allowed")} for Fiefdom use");

        if (cmd.Forbidden)
        {
            WakeCityInnGuestsIn(world, bedSiteId: cmd.Site);
            if (!bed.Occupant.IsNone)
                EvictTownSleeperFromBed(world, bed);
        }
    }

    void ApplyToggleBedOwner(World world, ToggleBedOwner cmd)
    {
        if (world.Buildings.Find(cmd.Site) is not { Complete: true, Destroyed: false } site) return;
        if (world.Fixtures.Find(cmd.Site + "@bed0") is not { Kind: FixtureKind.Bed } bed) return;
        if (bed.Bed.Function == TownBuildings.SkeletonBedFunction) return;
        if (!_residents.TryGetValue(cmd.ResidentId, out var res)) return;
        if (FindTown(world, res.Town) is not { } resTown || TownOf(world, site) != resTown.Number) return;

        var c = world.LastingIds.Find(new LastingId(cmd.ResidentId));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || !world.Characters.Next[slot].Alive) return;
        if (world.Characters.Cold(slot) is not { } cold || IsRobot(cold) || SquadRegistry.IsAnimal(cold)) return;

        if (!_bedOwners.TryGetValue(cmd.Site, out var owners))
            _bedOwners[cmd.Site] = owners = [];

        bool added;
        if (owners.Contains(cmd.ResidentId))
        {
            owners.Remove(cmd.ResidentId);
            if (owners.Count == 0) _bedOwners.Remove(cmd.Site);
            added = false;
            ReleaseBedOrders(world, cmd.Site, onlyResidentId: cmd.ResidentId);
        }
        else
        {
            owners.Add(cmd.ResidentId);
            owners.Sort();
            added = true;
        }

        RebuildBedFilter();
        if (added)
        {
            WakeCityInnGuestsIn(world, bedSiteId: cmd.Site);
            if (!bed.Occupant.IsNone && world.Characters.TryResolveNext(bed.Occupant, out int occSlot)
                && world.Characters.Cold(occSlot) is { } occCold)
            {
                ulong occLid = occCold.LastingId.IsNone ? 0 : occCold.LastingId.Value;
                if (occLid == 0 || !owners.Contains(occLid))
                    EvictTownSleeperFromBed(world, bed);
            }
        }
        _dirty = true;
        Log($"bed {site.Name} ({cmd.Site}): {(added ? "assigned" : "unassigned")} {res.Name}");
    }

    void ApplyClearBedOwners(World world, ClearBedOwners cmd)
    {
        if (!_bedOwners.Remove(cmd.Site)) return;
        RebuildBedFilter();
        ReleaseBedOrders(world, cmd.Site);
        _dirty = true;
        Log($"bed {cmd.Site}: cleared all bed assignments");
    }

    /// <summary>
    /// Releases any non-healing, non-guard <see cref="TaskType.UseBed"/> order targeting <paramref name="bedSiteId"/> (for example when bed
    /// assignments are cleared or a bed is dismantled) so redirected residents are never left stuck in bed.
    /// </summary>
    void ReleaseBedOrders(World world, string bedSiteId, ulong onlyResidentId = 0)
    {
        string fixtureId = bedSiteId + "@bed0";
        var table = world.Characters;
        foreach (var (id, _) in _residents)
        {
            if (onlyResidentId != 0 && id != onlyResidentId) continue;
            if (_bedHealing.ContainsKey(id) || IsGuard(id) || IsGuardClassCustomHolder(id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;
            if (cold.OrderQueue.Front is { Row: TaskType.UseBed, Site: var s } && s == fixtureId)
            {
                WakeForDuty(world, c, slot, cold, id);
                _bedRedirected.Remove(id);
            }
        }
    }

    /// <summary>
    /// Wakes a Fiefdom resident or visitor lying in <paramref name="bed"/> when it is forbidden or restricted.
    /// Player-controlled squad members with manual orders are left alone.
    /// </summary>
    void EvictTownSleeperFromBed(World world, Fixture bed)
    {
        var occ = bed.Occupant;
        if (occ.IsNone || !world.Characters.TryResolveNext(occ, out int slot) || !world.Characters.Next[slot].Alive) return;
        if (world.Characters.Cold(slot) is not { } cold || cold.Medical is { Incapacitated: true }) return;
        ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
        bool isResident = lid != 0 && _residents.ContainsKey(lid);
        int bedOwner = FindSiteOrShell(world, bed.Building)?.Owner ?? -1;
        bool isVisitor = !isResident && (_refusedBeds.Contains(bed.Building)
            ? (_cityInnStays.ContainsKey(occ) || IsFiefdomVisitorSquad(world, cold.SquadId))
            : (bedOwner < 0 || cold.Faction != bedOwner));
        if (!isResident && !isVisitor) return;
        bool orderMatchesBed = cold.OrderQueue.Front is { Row: TaskType.UseBed, Site: var os } && os == bed.Id;
        bool holdingOtherOrder = PlayerOrders.Holds(world, slot) && !orderMatchesBed;
        if (!isVisitor && holdingOtherOrder) return;

        if (lid != 0 && _bedHealing.TryGetValue(lid, out var healBed) && healBed == bed.Id)
            _bedHealing.Remove(lid);
        _cityInnStays.Remove(occ);

        if (orderMatchesBed) cold.OrderQueue.Clear();
        if (cold.InSomething == HeldState.Bed) world.Fixtures.GetOutOfBed(world, occ);
        if (world.Characters.Next[slot].Task == (byte)CharacterTask.Sleep)
            TaskStart.End(world, slot, TaskEnd.Stopped);
    }

    #endregion

    #region Bed enforcement step

    /// <summary>
    /// Enforces forbidden beds and specific bed assignments against vanilla home-sleep claims and redirects residents to their assigned or
    /// allowed beds. Zero cost when no beds are forbidden or assigned.
    /// </summary>
    void StepBeds(World world)
    {
        bool hasRules = _forbiddenBeds.Count > 0 || _refusedBeds.Count > 0 || _bedOwners.Count > 0;
        if (!hasRules && _bedRedirected.Count == 0) return;

        if (hasRules && world.Tick % 300 == 0) PruneBedOwners(world);

        var table = world.Characters;
        bool civilianAwakeHours = !InCivilianBedHours(world);
        foreach (var (id, r) in _residents)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive)
            {
                _bedRedirected.Remove(id);
                continue;
            }
            if (table.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, CarriedBy.IsNone: true } cold) continue;

            // A non-guard resident redirected to their assigned bed by StepBeds holds a permanent UseBed order; release it once civilian bedtime ends
            // (08:00-21:00) so idle residents and non-shift roles never stay stuck in bed forever.
            if (cold.OrderQueue.Front is not { Row: TaskType.UseBed })
            {
                _bedRedirected.Remove(id);
            }
            else if (civilianAwakeHours && !_bedHealing.ContainsKey(id) && !IsGuard(id) && !IsGuardClassCustomHolder(id))
            {
                WakeForDuty(world, c, slot, cold, id);
                _bedRedirected.Remove(id);
                continue;
            }
            if (!hasRules) continue;
            if (PlayerOrders.Holds(world, slot)) continue;

            string? targetFixtureId = null;
            if (cold.InSomething == HeldState.Bed && cold.InWhat is { Length: > 0 } inWhat)
                targetFixtureId = inWhat;
            else if (cold.Running is { Site: { Length: > 0 } runSite }
                     && (cold.Running.Row == TaskType.UseBed || table.Next[slot].Task == (byte)CharacterTask.Sleep))
                targetFixtureId = runSite;

            if (targetFixtureId is null) continue;
            if (world.Fixtures.Find(targetFixtureId) is not { Kind: FixtureKind.Bed } bed) continue;

            string bedSiteId = bed.Building;
            bool robot = IsRobot(cold);

            // Case 1: Bed is forbidden or assigned to someone else.
            if (!IsBedAllowedFor(bedSiteId, id))
            {
                bool wasHealing = _bedHealing.TryGetValue(id, out var healId) && healId == bed.Id;
                if (wasHealing) _bedHealing.Remove(id);

                cold.OrderQueue.Clear();
                if (cold.InSomething == HeldState.Bed) world.Fixtures.GetOutOfBed(world, c);
                if (table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.Running?.Site == bed.Id)
                    TaskStart.End(world, slot, TaskEnd.Stopped);

                if (!robot)
                {
                    if (FindAllowedHomeBed(world, r.Home, id) is { } alt)
                    {
                        if (world.GiveOrder(c, TaskType.UseBed, site: alt.Id).Verdict == OrderVerdict.Run)
                            _bedRedirected.Add(id);
                    }
                }
                continue;
            }

            // Case 2: Resident has an active assigned bed that is free, but vanilla sleep put them in an unassigned bed.
            if (!robot && !IsBedAssignedTo(bedSiteId, id) && FindFreeAssignedBed(world, id) is { } ownBed)
            {
                bool wasHealing = _bedHealing.TryGetValue(id, out var healId) && healId == bed.Id;
                cold.OrderQueue.Clear();
                if (cold.InSomething == HeldState.Bed) world.Fixtures.GetOutOfBed(world, c);
                if (table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.Running?.Site == bed.Id)
                    TaskStart.End(world, slot, TaskEnd.Stopped);

                var res = world.GiveOrder(c, TaskType.UseBed, site: ownBed.Id);
                if (wasHealing)
                {
                    if (res.Verdict == OrderVerdict.Run) _bedHealing[id] = ownBed.Id;
                    else _bedHealing.Remove(id);
                }
                else if (res.Verdict == OrderVerdict.Run)
                {
                    _bedRedirected.Add(id);
                }
            }
        }
    }

    /// <summary>
    /// Removes dismantled beds from bed tables and departed or dead residents from specific bed assignments.
    /// </summary>
    void PruneBeds(World world)
    {
        _bedPruneScratch.Clear();
        foreach (string id in _forbiddenBeds)
            if (world.Buildings.Find(id) is null) _bedPruneScratch.Add(id);
        foreach (string id in _bedPruneScratch) _forbiddenBeds.Remove(id);

        _bedPruneScratch.Clear();
        foreach (string id in _bedOwners.Keys)
            if (world.Buildings.Find(id) is null) _bedPruneScratch.Add(id);
        foreach (string id in _bedPruneScratch)
        {
            _bedOwners.Remove(id);
            ReleaseBedOrders(world, id);
        }

        PruneBedOwners(world);
    }

    void PruneBedOwners(World world)
    {
        _bedPruneScratch.Clear();
        foreach (var (bedSiteId, owners) in _bedOwners)
        {
            for (int i = owners.Count - 1; i >= 0; i--)
            {
                ulong rid = owners[i];
                if (!_residents.ContainsKey(rid))
                {
                    owners.RemoveAt(i);
                    _dirty = true;
                }
            }
            if (owners.Count == 0) _bedPruneScratch.Add(bedSiteId);
        }
        foreach (string id in _bedPruneScratch)
        {
            _bedOwners.Remove(id);
            _dirty = true;
        }
    }

    #endregion

    #region Bed persistence & hash

    void ClearBedState()
    {
        _forbiddenBeds.Clear();
        _bedOwners.Clear();
    }

    void WriteBeds(BinaryWriter w)
    {
        w.Write(_forbiddenBeds.Count);
        foreach (string id in _forbiddenBeds) w.Write(id);

        w.Write(_bedOwners.Count);
        foreach (var (bedSiteId, owners) in _bedOwners)
        {
            w.Write(bedSiteId);
            w.Write(owners.Count);
            foreach (ulong rid in owners) w.Write(rid);
        }
    }

    void ReadBeds(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--) _forbiddenBeds.Add(r.ReadString());
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string bedSiteId = r.ReadString();
            int count = r.ReadInt32();
            var list = new List<ulong>(count);
            for (int i = 0; i < count; i++) list.Add(r.ReadUInt64());
            if (list.Count > 0)
            {
                list.Sort();
                _bedOwners[bedSiteId] = list;
            }
        }
    }

    void HashBeds(ref StateHasher hasher)
    {
        foreach (string id in _forbiddenBeds)
            hasher.Add(Rng.StableHash(id) + 1100);
        foreach (var (bedSiteId, owners) in _bedOwners)
        {
            hasher.Add(Rng.StableHash(bedSiteId) + 1110);
            hasher.Add(owners.Count);
            foreach (ulong rid in owners) hasher.Add(rid);
        }
    }

    #endregion
}
