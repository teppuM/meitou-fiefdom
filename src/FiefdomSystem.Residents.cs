using Meitou.Simulation;
using Meitou.Simulation.Factions;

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
            if (squad.Dead || squad.Faction != world.Player.Faction || !squad.OwnPurse) continue;
            if (!squad.ModTags.TryGetValue(ModId, out string? tag) || !tag.StartsWith(HomeTag, StringComparison.Ordinal)) continue;
            if (_lent.TryGetValue(squad.Id, out var lent) && !lent.FiefdomPaysWages) continue;

            int living = 0;
            long totalAdded = 0;
            foreach (var m in squad.Members)
            {
                if (!table.IsAlive(m) || !table.TryResolveNext(m, out int s) || table.Cold(s) is not { LastingId.IsNone: false } c) continue;
                ulong lid = c.LastingId.Value;
                if (!_residents.ContainsKey(lid) || HasRole(lid)) continue;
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
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false } medical })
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

            if (table.Cold(slot) is { } leavingCold)
            {
                if (IsGuard(id)) HandInGuardUniform(world, leavingCold, r.Home, r.Town);
                else HandInJobUniform(world, leavingCold, r.Town, JobUniformKeyOf(world, id));
            }
            _player.Inputs(world, [new DismissCommand(c) { Tick = world.Tick }]);
            if (table.Cold(slot) is { IsPlayer: true }) continue;

            _residents.Remove(id);
            ClearGuardTracking(world, id);
            _starvingSince.Remove(id);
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
