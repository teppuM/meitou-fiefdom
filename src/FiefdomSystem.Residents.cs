using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// A resident counts as starving below this hunger (the game's own line: 0 to 3, below 1 starving).
    /// </summary>
    const float Starving = 1;

    /// <summary>
    /// The pull score counts residents who left hungry within this many game hours.
    /// </summary>
    const double LeavingMemory = 72;

    /// <summary>
    /// The last game day residents were paid their outside income (saved, so a load does not pay the day twice).
    /// </summary>
    int _paidDay = -1;

    /// <summary>
    /// The game hour each starving resident started starving, by lasting id (saved).
    /// </summary>
    readonly SortedDictionary<ulong, double> _starvingSince = [];

    /// <summary>
    /// Lasting ids of residents evicted while off-screen/unloaded; dismissed from the player faction the moment they load back in (saved from format 41).
    /// </summary>
    readonly SortedSet<ulong> _pendingDismiss = [];

    /// <summary>
    /// Last observed captivity status per resident lasting id, to emit Town News alerts once on transition (runtime only).
    /// </summary>
    readonly Dictionary<ulong, ResidentStatus> _lastResidentStatus = [];

    /// <summary>
    /// True when <paramref name="slot"/> is within their town's radius plus a small gate margin.
    /// </summary>
    bool IsInsideTown(World world, string townKey, int slot)
    {
        if (FindTown(world, townKey) is not { } town) return false;
        var pos = world.Characters.Next[slot].Position;
        return Vector2.Distance(new Vector2(pos.X, pos.Z), Centre(town)) <= town.Radius + 40f;
    }

    /// <summary>
    /// Whether a town resident is currently away on an active town caravan or road patrol (legitimately off-screen, not missing).
    /// </summary>
    bool IsOnAwayTownGroup(World world, ulong id, string townKey)
    {
        if (_relocations.ContainsKey(id)) return true;
        if (_traderTrips.ContainsKey(id)) return true;
        if (IsInPrisonerConvoy(id)) return true;
        if (FindTown(world, townKey) is not { } town) return false;
        if (CaravanOfGuard(id) is { } cv && CaravanAway(world, cv, town)) return true;
        if (PatrolLedBy(id) is { } lp && PatrolAway(world, lp, town)) return true;
        if (PatrolOfGuard(id) is { } gp && PatrolAway(world, gp, town)) return true;
        return false;
    }

    /// <summary>
    /// Current captivity/presence status of a town resident: Enslaved by outsiders, Captured (caged or carried by outsiders),
    /// Missing (hauled off-screen/unloaded while not on an active caravan or patrol), or Normal.
    /// </summary>
    internal ResidentStatus ResidentStatusOf(World world, ulong id, string townKey)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold)
            return IsOnAwayTownGroup(world, id, townKey) ? ResidentStatus.Normal : ResidentStatus.Missing;

        int townOwner = TownOwnerIndex(world, townKey);
        if (cold.SlaveState == 1 && cold.SlaveOwner != townOwner)
            return ResidentStatus.Enslaved;
        if (cold.SlaveState == 2 && cold.SlaveOwner != townOwner
            && (cold.IsImprisoned || cold.InSomething == HeldState.Imprisoned || !cold.CarriedBy.IsNone || !IsInsideTown(world, townKey, slot)))
            return ResidentStatus.Enslaved;

        if (cold.IsImprisoned || cold.InSomething == HeldState.Imprisoned)
        {
            bool inOwnTownCage = cold.InWhat is { Length: > 0 } cageId
                && CageBuildingOf(world, cageId) is { } cage
                && cage.Owner == townOwner
                && FindTown(world, townKey) is { } ownTown
                && TownOf(world, cage) == ownTown.Number;
            if (!inOwnTownCage) return ResidentStatus.Captured;
        }

        if (!cold.CarriedBy.IsNone
            && world.Characters.TryResolveNext(cold.CarriedBy, out int carrierSlot)
            && world.Characters.Cold(carrierSlot) is { } carrier
            && carrier.Faction != townOwner)
            return ResidentStatus.Captured;

        return ResidentStatus.Normal;
    }

    /// <summary>
    /// True while a resident is enslaved, captured by outsiders, or missing off-screen.
    /// </summary>
    internal bool IsResidentAwayCaptured(World world, ulong id, string townKey) =>
        ResidentStatusOf(world, id, townKey) != ResidentStatus.Normal;

    /// <summary>
    /// Every second: watches for residents being enslaved, captured, or returning home (posting Town News alerts once per transition),
    /// and completes pending dismissals for previously evicted off-screen residents once they load back into the world.
    /// </summary>
    void StepResidentCaptivity(World world)
    {
        var table = world.Characters;
        if (_pendingDismiss.Count > 0)
        {
            IReadOnlySet<LastingId>? kept = null;
            foreach (ulong pid in _pendingDismiss.ToList())
            {
                if (_residents.ContainsKey(pid)) { _pendingDismiss.Remove(pid); continue; }
                var c = world.LastingIds.Find(new LastingId(pid));
                if (c.IsNone)
                {
                    kept ??= world.LastingIds.KeptIds();
                    if (!kept.Contains(new LastingId(pid))) _pendingDismiss.Remove(pid);
                    continue;
                }
                if (table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold)
                {
                    if (IsHumanMember(world, cold) && cold.Medical is { Dead: false })
                    {
                        int prevFaction = cold.Faction;
                        DismissMember(world, c, prevFaction);
                        if (cold.Faction != prevFaction) _pendingDismiss.Remove(pid);
                    }
                    else
                    {
                        _pendingDismiss.Remove(pid);
                    }
                }
                else
                {
                    _pendingDismiss.Remove(pid);
                }
            }
        }

        if (_residents.Count == 0) return;

        bool changed = false;
        foreach (var (id, r) in _residents)
        {
            var status = ResidentStatusOf(world, id, r.Town);
            bool hadPrev = _lastResidentStatus.TryGetValue(id, out var prev);
            _lastResidentStatus[id] = status;
            if (!hadPrev || prev == status) continue;

            changed = true;
            var state = TownOf(r.Town);
            string townName = FindTown(world, r.Town)?.Name ?? r.Town;
            int owner = TownOwnerIndex(world, r.Town);
            if (status == ResidentStatus.Enslaved)
            {
                state.Tell(world.GameHours, $"{r.Name} was enslaved by outsiders!");
                PostFactionMessage(world, owner, $"{r.Name} ({townName}) was enslaved!");
                Log($"{townName}: resident {r.Name} enslaved");
            }
            else if (status == ResidentStatus.Captured && prev == ResidentStatus.Normal)
            {
                state.Tell(world.GameHours, $"{r.Name} was captured by outsiders!");
                PostFactionMessage(world, owner, $"{r.Name} ({townName}) was captured!");
                Log($"{townName}: resident {r.Name} captured");
            }
            else if (status == ResidentStatus.Missing && prev == ResidentStatus.Normal)
            {
                state.Tell(world.GameHours, $"{r.Name} is missing from town!");
                Log($"{townName}: resident {r.Name} missing off-screen");
            }
            else if (status == ResidentStatus.Normal && prev != ResidentStatus.Normal)
            {
                state.Tell(world.GameHours, $"{r.Name} returned to town");
                Log($"{townName}: resident {r.Name} returned (was {prev})");
                if (!IsGuard(id) && !IsGuardClassCustomHolder(id)
                    && world.LastingIds.Find(new LastingId(id)) is var rc && !rc.IsNone
                    && table.TryResolveNext(rc, out int rslot) && table.Cold(rslot) is { } rcold
                    && world.Squads.Find(rcold.SquadId) is { } rsq
                    && rsq.ModTags.TryGetValue(ModId, out string? rtag)
                    && (rtag.StartsWith(GuardTag, StringComparison.Ordinal) || rtag.StartsWith(RobotGuardTag, StringComparison.Ordinal))
                    && FindTown(world, r.Town) is { } rtown)
                {
                    bool robot = IsRobot(rcold);
                    if (robot)
                    {
                        if (RobotHomeSquad(world, rtown, r.Town) is { } rhs && MoveTo(world, rc, rhs))
                            _residents[id] = r with { Home = "" };
                    }
                    else
                    {
                        var homes = Homes(world, rtown);
                        var home = homes.Find(h => h.Site.Id == r.Home) ?? homes.FirstOrDefault(h => h.Free > 0);
                        if (home is not null && HomeSquad(world, rtown, home) is { } hsq && MoveTo(world, rc, hsq))
                            _residents[id] = r with { Home = home.Site.Id };
                    }
                }
            }
        }
        if (changed) _dirty = true;
    }

    /// <summary>
    /// Once a game day: workers are paid their wages (<see cref="PayWages"/>), and every resident without a post gets their outside income in
    /// their home's purse. The first day the mod sees is only noted.
    /// </summary>
    void PayOutsideIncome(World world)
    {
        int day = TownState.DayOf(world.GameHours);
        if (_paidDay < 0)
        {
            _paidDay = day;
            return;
        }
        if (day <= _paidDay) return;

        int days = day - _paidDay;
        _paidDay = day;
        TellShares(world);
        PayWages(world);
        if (CrimeActive)
            foreach (var (town, state) in LiveTowns(world)) AuditTownBooks(world, town, state);
        long each = (long)FiefdomSettings.Current.OutsideIncome * days;
        if (each <= 0) return;

        var table = world.Characters;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !IsHumanFaction(world, squad.Faction) || !squad.OwnPurse) continue;
            if (!squad.ModTags.TryGetValue(ModId, out string? tag)
                || !(tag.StartsWith(HomeTag, StringComparison.Ordinal) || (ParseRobotSquadTown(tag, out bool rg) is not null && !rg))) continue;
            if (_lent.TryGetValue(squad.Id, out var lent) && !lent.FiefdomPaysWages) continue;

            int living = 0;
            long totalAdded = 0;
            foreach (var m in squad.Members)
            {
                if (!table.IsAlive(m) || !table.TryResolveNext(m, out int s) || table.Cold(s) is not { LastingId.IsNone: false } c) continue;
                ulong lid = c.LastingId.Value;
                if (!_residents.TryGetValue(lid, out var res) || HasRole(lid) || IsResidentAwayCaptured(world, lid, res.Town)) continue;
                living++;
                totalAdded += DockFineFromWage(world, lid, each);
            }
            squad.Money += totalAdded;
            if (living > 0) Log($"{squad.Name}: {living} resident(s) without a post paid {totalAdded} outside income for {days} day(s), purse now {squad.Money}");
        }
    }

    /// <summary>
    /// Residents who have been starving for the set number of days leave the town (dismissed, as a dismissed character leaves the player's
    /// faction) rather than starve in the street; their town's pull falls for three days.
    /// </summary>
    void CheckHunger(World world)
    {
        double now = world.GameHours;
        double limit = FiefdomSettings.Current.StarvingDaysBeforeLeaving * 24;
        var table = world.Characters;
        foreach (var (id, r) in _residents.ToList())
        {
            if (IsResidentAwayCaptured(world, id, r.Town) || _relocations.ContainsKey(id))
            {
                _starvingSince.Remove(id);
                continue;
            }
            int ownerFaction = TownOwnerIndex(world, r.Town);
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot)
                || table.Cold(slot) is not { Medical: { Dead: false } medical } rcold
                || rcold.Faction != ownerFaction)
            {
                _starvingSince.Remove(id);
                continue;
            }

            if (medical.Hunger >= Starving)
            {
                _starvingSince.Remove(id);
                continue;
            }
            if (!_starvingSince.TryGetValue(id, out double since))
            {
                _starvingSince[id] = now;
                continue;
            }
            double personalLimit = DecideHungerPatience(world, id, r.Town, limit);
            if (now - since < personalLimit || _player is null || !CanLeaveOrEvict(world, id)) continue;

            bool wasGuard = IsGuard(id);
            DismissMember(world, c, ownerFaction);
            if (table.Cold(slot) is { } stayed && stayed.Faction == ownerFaction) continue;

            if (wasGuard && table.Cold(slot) is { } leavingCold)
                HandInGuardUniform(world, leavingCold, r.Home, r.Town);
            PurgeDepartedResident(world, id, r.Town, c);
            var state = TownOf(r.Town);
            state.Leavings.Add(now);
            string townName = FindTown(world, r.Town)?.Name ?? r.Town;
            state.Tell(now, $"{r.Name} left the town hungry");
            EmitTownEvent(world, FiefdomTownEventKind.ResidentLeftHungry, r.Town, townName, actorLastingId: id, detail: r.Name);
            Log($"{r.Name} left {townName} hungry");
            _dirty = true;
        }
    }

    /// <summary>
    /// A townsperson's wage for a day's work: the base, adjusted by other mods' decisions and behavior providers.
    /// </summary>
    internal long TownWage(ulong lid, long baseWage, World? world = null, string townKey = "") =>
        world is null || baseWage <= 0 ? baseWage : DecideWage(world, lid, townKey, baseWage);

    /// <summary>
    /// How many consecutive unpaid days before this townsperson leaves town (3 unless another mod's decision or a behavior provider says
    /// otherwise; <see cref="int.MaxValue"/> for never).
    /// </summary>
    internal int UnpaidLeaveDays(ulong lid, World? world = null, string townKey = "") =>
        DecideUnpaidPatience(world, lid, townKey).LeaveAfter;

    /// <summary>
    /// Whether this townsperson has stopped working over unpaid wages (after one unpaid day unless another mod's decision says otherwise).
    /// </summary>
    internal bool StoppedUnpaid(ulong lid, int unpaidDays)
    {
        if (unpaidDays <= 0) return false;
        if (FiefdomApi.DecisionHooks.Length == 0 || _hookWorld is not { } world) return unpaidDays >= 1;
        string townKey = _residents.TryGetValue(lid, out var r) ? r.Town : "";
        return unpaidDays >= DecideUnpaidPatience(world, lid, townKey).StopAfter;
    }
}
