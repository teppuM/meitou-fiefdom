using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Shared duty profiles for built-in roles and custom job baselines

    static readonly CustomDutyKind[] s_porterDuties =
    [
        CustomDutyKind.DeliverMeals,
        CustomDutyKind.TidyItems,
        CustomDutyKind.FillWorkstations,
        CustomDutyKind.HaulAllStorage,
    ];

    static readonly CustomDutyKind[] s_butcherBaselineDuties =
    [
        CustomDutyKind.Butcher,
        CustomDutyKind.TidyItems,
        CustomDutyKind.HaulAllStorage,
    ];

    static readonly CustomDutyKind[] s_jailorDuties =
    [
        CustomDutyKind.Jailor,
        CustomDutyKind.CorpseDisposal,
    ];

    static readonly CustomDutyKind[] s_patrolGuardDuties =
    [
        CustomDutyKind.TownPatrol,
        CustomDutyKind.FirstAid,
        CustomDutyKind.CorpseDisposal,
    ];

    static readonly CustomDutyKind[] s_captainBaselineDuties =
    [
        CustomDutyKind.GuardCaptain,
        CustomDutyKind.TownPatrol,
        CustomDutyKind.FirstAid,
    ];

    static readonly CustomDutyKind[] s_wardenBaselineDuties =
    [
        CustomDutyKind.GuardCaptain,
        CustomDutyKind.Jailor,
        CustomDutyKind.TownPatrol,
        CustomDutyKind.CorpseDisposal,
    ];

    static readonly CustomDutyKind[] s_handlerDuties =
    [
        CustomDutyKind.BeastHandler,
        CustomDutyKind.Butcher,
    ];

    static readonly CustomDutyKind[] s_stewardDuties =
    [
        CustomDutyKind.StewardDuties,
    ];

    static readonly CustomDutyKind[] s_medicBaselineDuties =
    [
        CustomDutyKind.FirstAid,
        CustomDutyKind.Robotics,
        CustomDutyKind.Rescue,
    ];

    static readonly CustomDutyKind[] s_engineerBaselineDuties =
    [
        CustomDutyKind.Engineer,
        CustomDutyKind.TidyItems,
    ];

    static readonly CustomDutyKind[] s_farmerBaselineDuties =
    [
        CustomDutyKind.TownFarming,
        CustomDutyKind.HaulAllStorage,
    ];

    static readonly CustomDutyKind[] s_bodyguardBaselineDuties =
    [
        CustomDutyKind.FirstAid,
        CustomDutyKind.Rescue,
    ];

    static readonly CustomDutyKind[] s_gateGuardDuties =
    [
        CustomDutyKind.GuardGate,
        CustomDutyKind.FirstAid,
    ];

    /// <summary>
    /// Canonical ordered duty profile for a built-in <see cref="TownRole"/>. Used so built-in one-click roles and Custom Job baselines
    /// share one single definition instead of diverging over time.
    /// </summary>
    internal static ReadOnlySpan<CustomDutyKind> BuiltInRoleDuties(TownRole role) => role switch
    {
        TownRole.Porter => s_porterDuties,
        TownRole.Jailor => s_jailorDuties,
        TownRole.BeastHandler => s_handlerDuties,
        TownRole.Guard => s_patrolGuardDuties,
        TownRole.GateGuard => s_gateGuardDuties,
        TownRole.Steward => s_stewardDuties,
        _ => [],
    };

    /// <summary>
    /// Canonical ordered town-wide duty profile for a Custom Job baseline key (shared with <see cref="BuiltInRoleDuties"/>).
    /// </summary>
    internal static bool TryGetBaselineDuties(string baselineKey, out ReadOnlySpan<CustomDutyKind> duties, out bool guardClass, out int capacity)
    {
        guardClass = false;
        capacity = 0;
        switch (baselineKey)
        {
            case "porter":
                duties = s_porterDuties;
                return true;
            case "butcher":
                duties = s_butcherBaselineDuties;
                return true;
            case "jailor":
                duties = s_jailorDuties;
                return true;
            case "patrol":
                duties = s_patrolGuardDuties;
                guardClass = true;
                return true;
            case "captain":
                duties = s_captainBaselineDuties;
                guardClass = true;
                return true;
            case "warden":
                duties = s_wardenBaselineDuties;
                guardClass = true;
                return true;
            case "handler":
                duties = s_handlerDuties;
                return true;
            case "steward":
                duties = s_stewardDuties;
                capacity = 1;
                return true;
            case "medic":
                duties = s_medicBaselineDuties;
                return true;
            case "engineer":
                duties = s_engineerBaselineDuties;
                return true;
            case "farmer":
                duties = s_farmerBaselineDuties;
                return true;
            case "bodyguard":
                duties = s_bodyguardBaselineDuties;
                guardClass = true;
                return true;
            default:
                duties = [];
                return false;
        }
    }

    #endregion

    #region Shared duty execution helpers

    /// <summary>
    /// Ensures a Fiefdom duty row (<see cref="RunnerRow"/>, <see cref="ButcherRow"/>, <see cref="JailorRow"/>, <see cref="BeastHandlerRow"/>)
    /// is present on <paramref name="cold"/>'s job list when <paramref name="active"/> is true, or removed cleanly via <see cref="DropRow"/>
    /// when false.
    /// </summary>
    void SyncDutyRow(World world, int slot, CharacterCold cold, int row, bool active)
    {
        bool hasJob = HasRow(cold, row);
        if (active)
        {
            bool changed = false;
            if ((cold.Orders & CharacterOrders.Jobs) == 0)
            {
                cold.Orders |= CharacterOrders.Jobs;
                changed = true;
            }
            if (!hasJob)
            {
                cold.Jobs.Add(new PermaJob((TaskType)row, ""));
                changed = true;
            }
            if (changed) DecisionSystem.Request(cold);
        }
        else if (hasJob)
        {
            DropRow(world, slot, cold, row);
        }
    }

    /// <summary>
    /// Runs the shared native perma-job builder for built-in <see cref="TownRole.Porter"/> holders using the exact same
    /// <see cref="AppendTownFillWorkstations"/>, <see cref="AppendTownHaulStorage"/>, <see cref="OrderMachineFillsBeforeStorage"/>, and
    /// <see cref="KeepJobs"/> pipeline as Custom Jobs.
    /// </summary>
    void SyncBuiltInPorterJobs(World world, PlayerTown town, string key, ulong id, CharacterId c, CharacterCold cold)
    {
        var rpay = PayOf(id);
        string rname = _residents.TryGetValue(id, out var rn) ? rn.Name : cold.Name;
        bool rhungry = TooHungry(cold, rpay, rname);
        _wanted.Clear();
        _rowRanks.Clear();
        _rowRanks.Add((RunnerRow, 0));
        bool musteredSelf = _musterActive.ContainsKey(c) || HasRow(cold, MusterRow);
        if (!rhungry && !StoppedUnpaid(id, rpay.Unpaid) && !musteredSelf)
        {
            int off = RunnerWorkerOffset(key, id);
            var profile = BuiltInRoleDuties(TownRole.Porter);
            for (int i = 0; i < profile.Length; i++)
            {
                if (profile[i] == CustomDutyKind.FillWorkstations) AppendTownFillWorkstations(world, town, off);
                else if (profile[i] == CustomDutyKind.HaulAllStorage) AppendTownHaulStorage(world, town, off);
            }
            OrderMachineFillsBeforeStorage(world);
        }
        KeepJobs(world, id, c, cold, keepOrder: true);
        _rowRanks.Clear();
    }

    long _patrolWaypointsTick = -1;
    readonly Dictionary<int, List<(string Id, Vector3 Pos)>> _patrolWaypointsByTown = [];

    /// <summary>
    /// Collects deterministic building and gate patrol waypoints for <paramref name="town"/> (cached once per tick per town and shared by
    /// built-in Patrol Guards and Custom Job <see cref="CustomDutyKind.TownPatrol"/> holders). Gates use <see cref="GateRallyPoint"/> so patrols
    /// never target a closed doorway.
    /// </summary>
    List<(string Id, Vector3 Pos)> CollectPatrolWaypoints(World world, PlayerTown town)
    {
        if (_patrolWaypointsTick != world.Tick)
        {
            _patrolWaypointsTick = world.Tick;
            _patrolWaypointsByTown.Clear();
        }
        if (_patrolWaypointsByTown.TryGetValue(town.Number, out var cached)) return cached;

        var waypoints = new List<(string Id, Vector3 Pos)>();
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (site.Ruined) continue;
            bool isGate = GateRecords.Contains(site.Record);
            if (!RuleRecords.Contains(site.Record) && !isGate) continue;
            waypoints.Add((site.Id, isGate ? GateRallyPoint(world, town, site) : site.Position));
        }
        waypoints.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        _patrolWaypointsByTown[town.Number] = waypoints;
        return waypoints;
    }

    /// <summary>
    /// Shared off-shift handler for both built-in guards and Guard-class custom jobs: wakes guards during an active fight, otherwise sends them
    /// to their bed or home building via <see cref="SendGuardOffShift"/>.
    /// </summary>
    void StepUnifiedGuardOffShift(World world, PlayerTown town, TownState state, ulong id, CharacterId c, int slot, CharacterCold cold,
        string homeId, Dictionary<string, List<Fixture>> bedCache, ref bool? activeFight)
    {
        if (activeFight ??= TownInActiveFight(world, town, state))
            WakeForDuty(world, c, slot, cold, id, clearPatrolWalk: true, allowWakeHealing: true);
        else
            SendGuardOffShift(world, c, slot, id, cold, homeId, bedCache);
    }

    /// <summary>
    /// Shared gate-guard flanking post runner for both built-in <see cref="TownRole.GateGuard"/> holders and Custom Job
    /// <see cref="CustomDutyKind.GuardGate"/> holders. Keeps <see cref="GateGuardRow"/> synced, updates the flanking target, faces outward when
    /// on post, and retries walking back if nudged away.
    /// </summary>
    void StepUnifiedGateGuardPost(World world, ulong id, int slot, CharacterCold cold, string gateSiteId,
        Vector3 targetSpot, float outYaw, bool insertAtTop, bool woke)
    {
        bool newlyActive = !_gatePostActive.ContainsKey(id);
        _gatePostActive[id] = (targetSpot, outYaw);

        bool jobsOff = (cold.Orders & CharacterOrders.Jobs) == 0;
        if (jobsOff) cold.Orders |= CharacterOrders.Jobs;

        int jobIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)GateGuardRow);
        if (jobIdx < 0)
        {
            if (insertAtTop)
            {
                if (cold.Running is { Source: TaskSource.Job })
                    TaskStart.End(world, slot, TaskEnd.Stopped);
                cold.Jobs.Insert(0, new PermaJob((TaskType)GateGuardRow, gateSiteId));
            }
            else
            {
                cold.Jobs.Add(new PermaJob((TaskType)GateGuardRow, gateSiteId));
            }
            DecisionSystem.Request(world, slot);
        }
        else
        {
            if (cold.Jobs[jobIdx].Site != gateSiteId)
                cold.Jobs[jobIdx] = new PermaJob((TaskType)GateGuardRow, gateSiteId);
            if ((jobsOff || newlyActive) && !woke)
                DecisionSystem.Request(world, slot);
        }

        if (cold.Running is not { Row: (TaskType)GateGuardRow }) return;
        var table = world.Characters;
        var pos = table.Next[slot].Position;
        float dist = Vector2.Distance(new(pos.X, pos.Z), new(targetSpot.X, targetSpot.Z));
        byte task = table.Next[slot].Task;
        if (dist <= 16f && task == (byte)CharacterTask.Idle)
        {
            cold.PathFailed = false;
            table.Next[slot].Yaw = outYaw;
        }
        else if (dist > 16f && task == (byte)CharacterTask.Idle
            && (!_gateRetry.TryGetValue(id, out long retryUntil) || world.Tick >= retryUntil))
        {
            DecisionSystem.Request(world, slot);
        }
    }

    /// <summary>
    /// Shared fallback building-waypoint patrol runner for both built-in <see cref="TownRole.Guard"/> holders and Custom Job
    /// <see cref="CustomDutyKind.TownPatrol"/> holders when the squad's AI package does not weigh <see cref="TaskType.PatrolTown"/>.
    /// Checks cheap eligibility guards before computing or querying town waypoints.
    /// </summary>
    void StepUnifiedPatrolWalk(World world, PlayerTown town, ulong id, CharacterId c, int slot, bool useStepCounter)
    {
        if (AiSystem.WeighsGoal(world, slot, TaskType.PatrolTown)) return;
        byte task = world.Characters.Next[slot].Task;
        if (task != (byte)CharacterTask.Idle || PlayerOrders.Holds(world, slot)) return;
        var waypoints = CollectPatrolWaypoints(world, town);
        if (waypoints.Count == 0) return;

        int step;
        if (useStepCounter)
        {
            step = _patrolStep.TryGetValue(id, out int prev)
                ? (prev + 1) % waypoints.Count
                : (int)(id % (ulong)waypoints.Count);
            _patrolStep[id] = step;
        }
        else
        {
            step = (int)((world.Tick / 120 + (long)(id % 97)) % waypoints.Count);
        }

        var goal = waypoints[step].Pos;
        if (world.Characters.Cold(slot) is { } pcold) pcold.PathFailed = false;
        if (world.GiveOrder(c, TaskType.MoveCusOrdered, point: goal).Verdict == OrderVerdict.Run)
            _patrolWalks[id] = goal;
    }

    #endregion
}
