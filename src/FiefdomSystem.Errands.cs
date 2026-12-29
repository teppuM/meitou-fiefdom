using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// A resident's free-time errand another mod asked for (<see cref="ResidentErrand"/>): where, until when, the mod's reason, and how long they
/// have sat there so far (saved in format 34).
/// </summary>
sealed class Errand
{
    public required string Site { get; init; }
    public required string Reason { get; init; }
    public required double Until { get; init; }
    public double SeatedHours { get; set; }
    public double LastStep { get; set; } = double.NaN;
    public double UnseatedSince { get; set; } = double.NaN;
    public string Waiting { get; set; } = "";
}

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The longest errand another mod may ask for, in game hours.
    /// </summary>
    const double ErrandMaxHours = 12;

    /// <summary>
    /// How long, in game hours, a resident on an errand may go without a free seat in the building before the errand ends.
    /// </summary>
    const double ErrandSeatWaitHours = 1;

    /// <summary>
    /// The residents on errands, by lasting id.
    /// </summary>
    readonly SortedDictionary<ulong, Errand> _errands = [];

    /// <summary>
    /// Whether resident <paramref name="lid"/> is on an errand another mod asked for: Fiefdom's own off-shift moves leave them alone.
    /// </summary>
    bool OnErrand(ulong lid) => _errands.Count > 0 && _errands.ContainsKey(lid);

    /// <summary>
    /// Whether resident <paramref name="lid"/> is at work now by their schedule: a guard by their line's hours, a post holder by their shift, a
    /// resident with an all-day role (porter, jailor, steward, trader, caravan guard, beast handler, patrol, custom job) always, and anyone with
    /// no role never (other mods' decisions on duty are not asked here).
    /// </summary>
    bool AtWorkBySchedule(World world, ulong lid, string townKey)
    {
        var role = RoleOf(lid);
        if (IsGuard(lid) || role is TownRole.Guard or TownRole.GateGuard) return GuardOnShift(world, townKey, lid);
        if (role is TownRole.PatrolLeader or TownRole.RoadGuard)
        {
            var p = role == TownRole.PatrolLeader ? PatrolLedBy(lid) : PatrolOfGuard(lid);
            if (p is not null && OnDuty(p)) return true;
            return PatrolShiftAt(PatrolHours(townKey), world.GameHours).On;
        }
        if (role == TownRole.CustomJob)
            return CustomJobOf(lid) is { } def && OnShift(CustomJobShiftOf(def, lid), world.GameHours);
        if (role == TownRole.Post) return _holders.TryGetValue(lid, out var h) && OnShift(h.Shift, world.GameHours);
        return role != TownRole.None;
    }

    /// <summary>
    /// Starts, replaces or (with no hours) ends a resident's errand. Refused (and reported as ended at once, 0 minutes) when they are not a
    /// resident in their town, are down, fighting or caged, are at work by their schedule, or the building is not a complete one of their town.
    /// </summary>
    void ApplyErrand(World world, ResidentErrand cmd)
    {
        if (!_residents.TryGetValue(cmd.Character, out var r)) return;
        if (double.IsNaN(cmd.Hours) || double.IsInfinity(cmd.Hours) || cmd.Hours <= 0)
        {
            if (_errands.ContainsKey(cmd.Character)) EndErrand(world, cmd.Character, "ended");
            return;
        }
        if (_errands.ContainsKey(cmd.Character)) EndErrand(world, cmd.Character, "replaced");

        string refused = "";
        var table = world.Characters;
        var cid = world.LastingIds.Find(new LastingId(cmd.Character));
        if (FindTown(world, r.Town) is not { } town || !IsFiefdom(world, town)) refused = "no town";
        else if (cid.IsNone || !table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive
            || table.Cold(slot) is not { Medical.Incapacitated: false, InCombat: false, IsImprisoned: false }) refused = "unable";
        else if (!InTown(world, table.Next[slot].Position, town)) refused = "away";
        else if (AtWorkBySchedule(world, cmd.Character, r.Town)) refused = "at work";
        else if (FindSiteOrShell(world, cmd.Site) is not { Complete: true, Destroyed: false } site || TownOf(world, site) != town.Number) refused = "no building";
        if (refused.Length > 0)
        {
            Log($"{r.Name}: errand to {cmd.Site} ({cmd.Reason}) refused: {refused}");
            ReportErrandEnded(world, cmd.Character, r, cmd.Reason, 0);
            return;
        }

        if (!cid.IsNone && table.TryResolveNext(cid, out int acceptSlot)
            && table.Cold(acceptSlot) is { Running.Row: (TaskType)VisitorSitRow })
            TaskStart.End(world, acceptSlot, TaskEnd.Stopped);

        _errands[cmd.Character] = new Errand
        {
            Site = cmd.Site,
            Reason = cmd.Reason ?? "",
            Until = world.GameHours + Math.Min(cmd.Hours, ErrandMaxHours),
        };
        _dirty = true;
        Log($"{r.Name}: errand to {cmd.Site} for {Math.Min(cmd.Hours, ErrandMaxHours):0.##} hours ({cmd.Reason})");
    }

    /// <summary>
    /// Moves every errand on: a resident sits on a free seat (chair, stool, bench) of the errand's building and stays seated until the errand's
    /// time is up. An errand ends early when the resident stops being a resident, is due at work, is caged, the building is gone, or no seat came
    /// free there for <see cref="ErrandSeatWaitHours"/>. Costs one count check while nobody is on an errand.
    /// </summary>
    void StepErrands(World world)
    {
        if (_errands.Count == 0 || _production is null) return;
        double now = world.GameHours;
        var table = world.Characters;
        List<(ulong Lid, string Why)>? ended = null;
        foreach (var (lid, errand) in _errands)
        {
            string why = "";
            int slot = -1;
            var cid = world.LastingIds.Find(new LastingId(lid));
            if (!_residents.TryGetValue(lid, out var r)) why = "not a resident";
            else if (now >= errand.Until) why = "done";
            else if (cid.IsNone || !table.TryResolveNext(cid, out slot) || !table.Next[slot].Alive || table.Cold(slot) is not { IsImprisoned: false })
                why = "gone";
            else if (AtWorkBySchedule(world, lid, r.Town)) why = "at work";
            else if (FindSiteOrShell(world, errand.Site) is not { Complete: true, Destroyed: false }) why = "no building";
            if (why.Length > 0)
            {
                (ended ??= []).Add((lid, why));
                continue;
            }

            var cold = table.Cold(slot)!;
            bool seated = cold.Running is { Row: (TaskType)VisitorSitRow } run && SeatIn(world, run.Site) == errand.Site
                && table.Next[slot].Task == (byte)CharacterTask.Operate;
            if (seated && !double.IsNaN(errand.LastStep)) errand.SeatedHours += now - errand.LastStep;
            errand.LastStep = now;
            if (seated)
            {
                if (errand.Waiting.Length > 0) Log($"{r!.Name}: on an errand, seated");
                errand.UnseatedSince = double.NaN;
                errand.Waiting = "";
                continue;
            }
            if (double.IsNaN(errand.UnseatedSince)) errand.UnseatedSince = now;
            else if (now - errand.UnseatedSince > ErrandSeatWaitHours)
            {
                (ended ??= []).Add((lid, "no seat"));
                continue;
            }
            if (cold.Running is { Row: (TaskType)VisitorSitRow } otherSit && SeatIn(world, otherSit.Site) != errand.Site)
                TaskStart.End(world, slot, TaskEnd.Stopped);

            var band = CurrentPriorityBand(world, r!.Town, lid, cid, slot, cold, allowYieldRoutineForCleanup: false,
                ignoreBand: ResidentPriorityBand.LocalLifeAndErrands);
            string waiting = cold.InCombat ? "fighting" : cold.Medical is { Incapacitated: true } ? "down"
                : !cold.Carrying.IsNone ? "carrying"
                : table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.InSomething == HeldState.Bed ? "asleep"
                : PlayerOrders.Holds(world, slot) ? "on an order"
                : !BandCanStart(band, ResidentPriorityBand.LocalLifeAndErrands) ? $"busy ({band})"
                : IsErrandSeatWalk(cold.Running?.Row, SeatIn(world, cold.Running?.Site), errand.Site) ? "walking to a seat"
                : cold.Running is not null ? $"busy ({cold.Running.Row})" : "";
            if (waiting.Length == 0)
            {
                waiting = "no seat in the building";
                foreach (var seat in GetWorldIndex(world).ChildrenOf(errand.Site))
                {
                    var answer = _production.CanSit(world, slot, seat.Id);
                    if (answer == SeatAnswer.NotASeat) continue;
                    if (answer != SeatAnswer.Seated)
                    {
                        waiting = $"seat {seat.Id}: {answer}";
                        continue;
                    }
                    answer = _production.SitOn(world, slot, seat.Id, (TaskType)VisitorSitRow, TaskSource.Goal);
                    if (answer == SeatAnswer.Seated)
                    {
                        waiting = "walking to a seat";
                        Log($"{r!.Name}: on an errand, took a seat at {seat.Name} ({seat.Id})");
                        break;
                    }
                    waiting = $"seat {seat.Id}: {answer}";
                }
            }
            if (waiting != errand.Waiting)
            {
                errand.Waiting = waiting;
                Log($"{r!.Name}: on an errand, not seated: {waiting}");
            }
        }
        if (ended is not null)
            foreach (var (lid, why) in ended) EndErrand(world, lid, why);
    }

    /// <summary>
    /// True only when the resident's running <see cref="VisitorSitRow"/> targets a seat inside <paramref name="errandSite"/> (never a seat in
    /// another building started by evening public seating).
    /// </summary>
    internal static bool IsErrandSeatWalk(TaskType? runningRow, string? runningSeatBuilding, string errandSite) =>
        runningRow == (TaskType)VisitorSitRow && string.Equals(runningSeatBuilding, errandSite, StringComparison.Ordinal);

    /// <summary>
    /// The building a seat stands in, or "" for none.
    /// </summary>
    string SeatIn(World world, string? seat) =>
        seat is { Length: > 0 } && world.Buildings.Find(seat) is { } site && ResolveCanonicalParentKey(world, site) is { Length: > 0 } parent ? parent : "";

    /// <summary>
    /// Ends a resident's errand: stands them up when seated for it and reports how long they sat.
    /// </summary>
    void EndErrand(World world, ulong lid, string why)
    {
        if (!_errands.Remove(lid, out var errand)) return;
        _dirty = true;
        var table = world.Characters;
        var cid = world.LastingIds.Find(new LastingId(lid));
        if (!cid.IsNone && table.TryResolveNext(cid, out int slot) && table.Cold(slot) is { Running.Row: (TaskType)VisitorSitRow })
            TaskStart.End(world, slot, TaskEnd.Stopped);
        if (_residents.TryGetValue(lid, out var r))
        {
            Log($"{r.Name}: errand to {errand.Site} ({errand.Reason}) ended: {why}, seated {errand.SeatedHours * 60:0} minutes");
            ReportErrandEnded(world, lid, r, errand.Reason, (long)(errand.SeatedHours * 60));
        }
    }

    void ReportErrandEnded(World world, ulong lid, Resident r, string reason, long minutes)
    {
        if (FiefdomApi.HasTownEventListeners)
            EmitTownEvent(world, FiefdomTownEventKind.ErrandEnded, r.Town, FindTown(world, r.Town)?.Name ?? r.Town, actorLastingId: lid,
                detail: reason ?? "", amount: minutes);
    }

    /// <summary>
    /// A resident leaves the town for a reason another mod gives (<see cref="ResidentLeaves"/>), as an evicted resident does.
    /// </summary>
    void ApplyResidentLeaves(World world, ResidentLeaves cmd)
    {
        if (!_residents.ContainsKey(cmd.Character) || !CanLeaveOrEvict(world, cmd.Character)) return;
        var cid = world.LastingIds.Find(new LastingId(cmd.Character));
        if (cid.IsNone) return;
        if (_errands.ContainsKey(cmd.Character)) EndErrand(world, cmd.Character, "left");
        Evict(world, cid, FiefdomTownEventKind.ResidentLeft, string.IsNullOrWhiteSpace(cmd.Reason) ? "had enough" : cmd.Reason.Trim());
    }

    void HashErrands(ref StateHasher h)
    {
        h.Add(_errands.Count + 995);
        foreach (var (lid, e) in _errands)
        {
            h.Add(lid);
            h.Add(Rng.StableHash(e.Site));
            h.Add(Rng.StableHash(e.Reason));
            h.Add(BitConverter.DoubleToInt64Bits(e.Until));
            h.Add(BitConverter.DoubleToInt64Bits(e.SeatedHours));
        }
    }

    /// <summary>
    /// Writes the errands (format 34).
    /// </summary>
    void WriteErrands(BinaryWriter w)
    {
        w.Write(_errands.Count);
        foreach (var (lid, e) in _errands)
        {
            w.Write(lid);
            w.Write(e.Site);
            w.Write(e.Reason);
            w.Write(e.Until);
            w.Write(e.SeatedHours);
        }
    }

    /// <summary>
    /// Reads what <see cref="WriteErrands"/> wrote.
    /// </summary>
    void ReadErrands(BinaryReader r)
    {
        _errands.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong lid = r.ReadUInt64();
            _errands[lid] = new Errand { Site = r.ReadString(), Reason = r.ReadString(), Until = r.ReadDouble(), SeatedHours = r.ReadDouble() };
        }
    }
}
