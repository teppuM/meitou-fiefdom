using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Fiefdom;

/// <summary>
/// Strict activity priority ladder for autonomous Fiefdom residents. Lower numeric values always outrank higher values;
/// no lower-priority loop may start or steal a resident occupied in an equal or higher-priority band.
/// </summary>
internal enum ResidentPriorityBand : byte
{
    /// <summary>Dead, incapacitated, crawling, imprisoned, enslaved, carried, holding, external player order, or away/captured.</summary>
    Unavailable = 0,

    /// <summary>Active combat, fleeing, town raid muster, crime hunt, or active execution.</summary>
    CombatAndMuster = 1,

    /// <summary>First aid or robotics treatment, fetching medical/repair/ammo kits, rescue, or carrying someone.</summary>
    MedicalAndRescue = 2,

    /// <summary>Medical bed healing or an active hunger/eating break.</summary>
    SurvivalAndRecovery = 3,

    /// <summary>Assigned town duty (work post, porter, butcher, jailor, beast handler, steward, guard patrol/gate, corpse/captive haul, caravan, road patrol, custom job).</summary>
    AssignedDuty = 4,

    /// <summary>Offloading unneeded inventory clutter into town stock so work packs stay clear.</summary>
    ExcessItemCleanup = 5,

    /// <summary>Companion-mod errands and off-shift local resident life.</summary>
    LocalLifeAndErrands = 6,

    /// <summary>Lowest-priority idle sitting or strolling around town.</summary>
    IdleRest = 7,

    /// <summary>Resident is free to accept activity in any band.</summary>
    None = 8,
}

/// <summary>
/// Pure snapshot of a resident's current activity flags used by <see cref="FiefdomSystem.ClassifyPriorityBand"/> so the arbiter
/// is zero-allocation at runtime and directly unit-testable.
/// </summary>
internal readonly record struct ResidentActivityFacts(
    bool Unavailable,
    bool CombatOrMuster,
    bool MedicalOrRescue,
    bool SurvivalOrRecovery,
    bool ActiveDuty,
    bool ExcessCleanup,
    bool LocalLifeOrErrand,
    bool IdleRest);

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Maps <paramref name="facts"/> to the highest-priority active band on the <see cref="ResidentPriorityBand"/> ladder.
    /// </summary>
    internal static ResidentPriorityBand ClassifyPriorityBand(in ResidentActivityFacts facts)
    {
        if (facts.Unavailable) return ResidentPriorityBand.Unavailable;
        if (facts.CombatOrMuster) return ResidentPriorityBand.CombatAndMuster;
        if (facts.MedicalOrRescue) return ResidentPriorityBand.MedicalAndRescue;
        if (facts.SurvivalOrRecovery) return ResidentPriorityBand.SurvivalAndRecovery;
        if (facts.ActiveDuty) return ResidentPriorityBand.AssignedDuty;
        if (facts.ExcessCleanup) return ResidentPriorityBand.ExcessItemCleanup;
        if (facts.LocalLifeOrErrand) return ResidentPriorityBand.LocalLifeAndErrands;
        if (facts.IdleRest) return ResidentPriorityBand.IdleRest;
        return ResidentPriorityBand.None;
    }

    /// <summary>
    /// Whether an activity in <paramref name="requested"/> may start when the resident is currently occupied in <paramref name="current"/>.
    /// Higher-priority bands (strictly lower numeric value) preempt lower bands; equal or higher bands never get stolen.
    /// </summary>
    internal static bool BandCanStart(ResidentPriorityBand current, ResidentPriorityBand requested) =>
        (byte)requested < (byte)current;

    /// <summary>
    /// First priority index of <paramref name="kind"/> in <paramref name="def"/>'s duty list, or <see cref="int.MaxValue"/> when absent.
    /// </summary>
    internal static int CustomDutyRank(CustomJobDef def, CustomDutyKind kind)
    {
        for (int i = 0; i < def.Duties.Count; i++)
            if (def.Duties[i].Kind == kind) return i;
        return int.MaxValue;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> strictly outranks <paramref name="active"/> in <paramref name="def"/>'s ordered duty list.
    /// </summary>
    internal static bool CustomDutyOutranks(CustomJobDef def, CustomDutyKind candidate, CustomDutyKind active)
    {
        int candRank = CustomDutyRank(def, candidate);
        int activeRank = CustomDutyRank(def, active);
        return candRank < activeRank;
    }

    /// <summary>
    /// Computes the resident's current highest-priority band with zero heap allocations.
    /// </summary>
    /// <param name="allowYieldRoutineForCleanup">
    /// True when queried by <see cref="StepWorkerUnload"/>: routine on-post work (machines, cosmetic posts, gate standing, shop counters)
    /// yields so unneeded inventory clutter is offloaded before work stalls, while active rounds, hauls, and higher bands still block.
    /// </param>
    /// <param name="ignoreBand">
    /// Optional band to exclude when checking whether a resident already running that band is now blocked by a higher band.
    /// </param>
    /// <param name="allowWakeFromBedOrder">
    /// True when queried by an on-shift duty that may wake the resident out of a non-medical off-shift <see cref="TaskType.UseBed"/> order.
    /// </param>
    /// <param name="exclusiveDutyRoundsOnly">
    /// True when queried by an autonomous duty loop deciding whether to plan a new round (regular list perma-jobs are arbitrated by
    /// <see cref="DecisionSystem"/> priority order instead of blocking round planning).
    /// </param>
    /// <param name="requestingCustomDuty">
    /// When a Custom Job duty is requesting to start a round, active rounds belonging to strictly lower-ranked duties in the same custom job
    /// do not block it (and are cancelled cleanly once a higher-ranked round is planned).
    /// </param>
    internal ResidentPriorityBand CurrentPriorityBand(
        World world,
        string townKey,
        ulong id,
        CharacterId c,
        int slot,
        CharacterCold cold,
        bool allowYieldRoutineForCleanup = false,
        ResidentPriorityBand ignoreBand = ResidentPriorityBand.None,
        bool allowWakeFromBedOrder = false,
        bool exclusiveDutyRoundsOnly = false,
        CustomDutyKind? requestingCustomDuty = null)
    {
        var task = (CharacterTask)world.Characters.Next[slot].Task;
        bool isBedOrder = cold.OrderQueue.Front is { Row: TaskType.UseBed };
        bool isOwnJailorCageOrder = ignoreBand == ResidentPriorityBand.AssignedDuty
            && _jailorRounds.TryGetValue(id, out var activeJr)
            && activeJr.Task == JailorTask.CageHostile
            && cold.OrderQueue.Front is { Row: TaskType.LiftPersonPlayerOrder or TaskType.PutInCage };
        bool isOwnMealWalkOrder = ignoreBand == ResidentPriorityBand.SurvivalAndRecovery
            && _npcMealWalks.ContainsKey(id)
            && cold.OrderQueue.Front is { Row: TaskType.MoveCusOrdered };
        bool blockingOrder = isOwnJailorCageOrder || isOwnMealWalkOrder
            ? false
            : allowWakeFromBedOrder
                ? HoldsOtherOrder(world, slot, id) && !isBedOrder
                : PlayerOrders.Holds(world, slot);

        bool unavailable = cold.Medical is not { Dead: false, Incapacitated: false, Crawling: false }
            || cold.IsImprisoned
            || cold.SlaveState != 0
            || !cold.CarriedBy.IsNone
            || Orders.Holding(cold)
            || blockingOrder
            || IsResidentAwayCaptured(world, id, townKey);

        bool combatOrMuster = cold.InCombat
            || cold.Fleeing
            || _musterActive.ContainsKey(c)
            || HasRow(cold, MusterRow)
            || _hunts.ContainsKey(c)
            || _executions.ContainsKey(id)
            || task == CharacterTask.Attack;

        bool carryingForOwnHaul = !cold.Carrying.IsNone
            && ((_jailorRounds.TryGetValue(id, out var jrCarry) && jrCarry.Task == JailorTask.CageHostile && cold.Carrying == jrCarry.Target)
                || (_captiveJobs.TryGetValue(id, out var cjCarry) && cold.Carrying == cjCarry.Target)
                || (_corpseJobs.TryGetValue(id, out var deadCarry) && cold.Carrying == deadCarry.Corpse)
                || IsCarryingConvoyCaptive(world, id, cold.Carrying));
        bool medicalOrRescue = _treating.ContainsKey(id)
            || _kitTrips.ContainsKey(id)
            || (!cold.Carrying.IsNone && !carryingForOwnHaul)
            || task == CharacterTask.Treat
            || cold.Running is { Row: TaskType.JobMedic or TaskType.JobRepairRobot or TaskType.FindAndRescueIfTheresBeds or TaskType.FindBedAndPutIn or (TaskType)KitRow };

        bool eatingBreak = _pay.TryGetValue(id, out var pay) && pay.Eating;
        bool runningFoodGoal = cold.Running is { Row: TaskType.AquireFoodAtHomebase or TaskType.GrabOneFood };
        bool survivalOrRecovery = ignoreBand != ResidentPriorityBand.SurvivalAndRecovery
            && (_bedHealing.ContainsKey(id)
                || _npcMealWalks.ContainsKey(id)
                || eatingBreak
                || runningFoodGoal);

        bool activeDuty = ignoreBand != ResidentPriorityBand.AssignedDuty
            && HasActiveAssignedDuty(id, cold, task, allowYieldRoutineForCleanup, exclusiveDutyRoundsOnly, requestingCustomDuty);

        bool excessCleanup = ignoreBand != ResidentPriorityBand.ExcessItemCleanup
            && (_unloadRounds.ContainsKey(id) || cold.Running is { Row: (TaskType)UnloadRow });

        bool localLifeOrErrand = ignoreBand != ResidentPriorityBand.LocalLifeAndErrands
            && (OnErrand(id) || cold.Running is { Row: (TaskType)VisitorSitRow });

        bool idleRest = ignoreBand != ResidentPriorityBand.IdleRest
            && cold.Running is { Row: (TaskType)IdleRestRow };

        return ClassifyPriorityBand(new ResidentActivityFacts(
            unavailable,
            combatOrMuster,
            medicalOrRescue,
            survivalOrRecovery,
            activeDuty,
            excessCleanup,
            localLifeOrErrand,
            idleRest));
    }

    bool HasActiveAssignedDuty(ulong id, CharacterCold cold, CharacterTask task, bool allowYieldRoutineForCleanup,
        bool exclusiveDutyRoundsOnly, CustomDutyKind? requestingCustomDuty)
    {
        if (_stewardDuty.ContainsKey(id)
            || _corpseJobs.ContainsKey(id)
            || _captiveJobs.ContainsKey(id)
            || IsInPrisonerConvoy(id)
            || _relocations.ContainsKey(id)
            || _traders.ContainsKey(id)
            || _traderTrips.ContainsKey(id)
            || _trips.ContainsKey(id)
            || _caravanGuards.ContainsKey(id)
            || _patrolLeaders.ContainsKey(id)
            || _roadGuards.ContainsKey(id))
            return true;

        var customDef = requestingCustomDuty.HasValue ? CustomJobOf(id) : null;
        if (_rounds.TryGetValue(id, out var rr))
        {
            if (customDef is null || !CanPreemptRunnerRound(customDef, requestingCustomDuty!.Value, rr))
                return true;
        }
        if (_butcherRounds.ContainsKey(id))
        {
            if (customDef is null || !CustomDutyOutranks(customDef, requestingCustomDuty!.Value, CustomDutyKind.Butcher))
                return true;
        }
        if (_incinerateRounds.ContainsKey(id))
        {
            if (customDef is null || !CustomDutyOutranks(customDef, requestingCustomDuty!.Value, CustomDutyKind.Incinerate))
                return true;
        }
        if (_jailorRounds.TryGetValue(id, out var jr))
        {
            // Never preempt a jailor currently carrying a hostile captive mid-haul.
            bool carryingCaptive = jr.Task == JailorTask.CageHostile && !cold.Carrying.IsNone && cold.Carrying == jr.Target;
            if (carryingCaptive || customDef is null || !CustomDutyOutranks(customDef, requestingCustomDuty!.Value, CustomDutyKind.Jailor))
                return true;
        }
        if (_handlerRounds.ContainsKey(id))
        {
            if (customDef is null || !CustomDutyOutranks(customDef, requestingCustomDuty!.Value, CustomDutyKind.BeastHandler))
                return true;
        }

        if (exclusiveDutyRoundsOnly)
            return false;

        if (task is CharacterTask.Haul or CharacterTask.DeliverMaterials or CharacterTask.Loot or CharacterTask.PickUp or CharacterTask.PutDown
            || cold.HaulSite is not null)
            return true;

        if (allowYieldRoutineForCleanup)
        {
            if (cold.Running is { } run
                && run.Row != TaskType.Idle
                && run.Row != (TaskType)IdleRestRow
                && run.Row != (TaskType)RestRow
                && run.Row != (TaskType)UnloadRow
                && run.Row != (TaskType)VisitorSitRow)
            {
                bool yieldableModRow = run.Row is (TaskType)StandPostRow or (TaskType)GateGuardRow or (TaskType)MerchantRow;
                bool modListJob = run.Source == TaskSource.Job
                    && run.Job >= 0 && run.Job < cold.Jobs.Count
                    && (int)run.Row >= SimulationExtensions.FirstModCode;
                if (modListJob && !yieldableModRow) return true;
                if (IsHigherPriorityThanUnload(run.Row) && run.Runs(task)) return true;
            }
            return false;
        }

        if (_patrolWalks.ContainsKey(id) || _gatePostActive.ContainsKey(id))
            return true;

        if (cold.Running is { } activeRun
            && activeRun.Row != TaskType.Idle
            && activeRun.Row != (TaskType)IdleRestRow
            && activeRun.Row != (TaskType)UnloadRow
            && activeRun.Row != (TaskType)VisitorSitRow)
        {
            bool modListJob = activeRun.Source == TaskSource.Job
                && activeRun.Job >= 0 && activeRun.Job < cold.Jobs.Count
                && (int)activeRun.Row >= SimulationExtensions.FirstModCode;
            if (activeRun.Runs(task) || modListJob) return true;
        }
        return false;
    }

    static bool CanPreemptRunnerRound(CustomJobDef def, CustomDutyKind candidate, Round round)
    {
        bool isMealRound = round.To.Count > 0 || round.Box is not null;
        var activeKind = isMealRound ? CustomDutyKind.DeliverMeals : CustomDutyKind.TidyItems;
        return CustomDutyOutranks(def, candidate, activeKind);
    }

    /// <summary>
    /// Cancels any active exclusive duty round on <paramref name="id"/> that belongs to a strictly lower-ranked duty in their Custom Job
    /// than <paramref name="higherDuty"/>. Called only once <paramref name="higherDuty"/> has actually planned concrete work, so an idle
    /// higher-ranked duty never interrupts lower-ranked work.
    /// </summary>
    void CancelLowerRankedDutyRounds(World world, ulong id, int slot, CharacterCold cold, CustomDutyKind higherDuty)
    {
        if (CustomJobOf(id) is not { } def) return;

        if (_rounds.TryGetValue(id, out var rr) && CanPreemptRunnerRound(def, higherDuty, rr))
        {
            _rounds.Remove(id);
            if (cold.Running is { Row: (TaskType)RunnerRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }
        if (_butcherRounds.ContainsKey(id) && CustomDutyOutranks(def, higherDuty, CustomDutyKind.Butcher))
        {
            CancelButcherRound(world, id);
            if (cold.Running is { Row: (TaskType)ButcherRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }
        if (_incinerateRounds.ContainsKey(id) && CustomDutyOutranks(def, higherDuty, CustomDutyKind.Incinerate))
        {
            CancelIncinerateRound(world, id);
            if (cold.Running is { Row: (TaskType)IncinerateRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }
        if (_handlerRounds.ContainsKey(id) && CustomDutyOutranks(def, higherDuty, CustomDutyKind.BeastHandler))
        {
            EndHandlerRound(world, id, slot, cold);
        }
        if (_jailorRounds.TryGetValue(id, out var jr)
            && !(jr.Task == JailorTask.CageHostile && !cold.Carrying.IsNone && cold.Carrying == jr.Target)
            && CustomDutyOutranks(def, higherDuty, CustomDutyKind.Jailor))
        {
            FinishJailorRound(world, id, slot);
        }
    }

    /// <summary>
    /// Whether an autonomous <see cref="ResidentPriorityBand.AssignedDuty"/> loop (porter, butcher, jailor, beast handler, guard patrol/gate)
    /// may start a new round for <paramref name="id"/> without conflicting with any higher-priority band or an equal/higher-ranked exclusive round.
    /// Regular job-list perma-jobs are arbitrated by <see cref="DecisionSystem"/> rank order rather than blocking round planning.
    /// </summary>
    internal bool CanStartAssignedDuty(World world, string townKey, ulong id, CharacterId c, int slot, CharacterCold cold,
        bool allowWakeFromBedOrder = true, CustomDutyKind? requestingCustomDuty = null)
    {
        var band = CurrentPriorityBand(world, townKey, id, c, slot, cold, allowYieldRoutineForCleanup: false,
            allowWakeFromBedOrder: allowWakeFromBedOrder, exclusiveDutyRoundsOnly: true, requestingCustomDuty: requestingCustomDuty);
        return BandCanStart(band, ResidentPriorityBand.AssignedDuty);
    }

    /// <summary>
    /// Whether an already-running duty round for <paramref name="id"/> may continue (not preempted by Unavailable, CombatAndMuster,
    /// MedicalAndRescue, or SurvivalAndRecovery).
    /// </summary>
    internal bool CanContinueAssignedDuty(World world, string townKey, ulong id, CharacterId c, int slot, CharacterCold cold, bool allowWakeFromBedOrder = true)
    {
        var band = CurrentPriorityBand(world, townKey, id, c, slot, cold, allowYieldRoutineForCleanup: false,
            ignoreBand: ResidentPriorityBand.AssignedDuty, allowWakeFromBedOrder: allowWakeFromBedOrder);
        return (byte)band >= (byte)ResidentPriorityBand.AssignedDuty;
    }

    /// <summary>
    /// Whether <see cref="StepWorkerUnload"/> may run or continue for <paramref name="id"/> without interrupting higher bands,
    /// lent squads, sleeping residents, or active errands.
    /// </summary>
    internal bool CanRunWorkerUnload(World world, string townKey, ulong id, CharacterId c, int slot, CharacterCold cold, PlayerTown town, bool alreadyUnloading)
    {
        if (InLentSquad(cold)) return false;
        var task = (CharacterTask)world.Characters.Next[slot].Task;
        if (cold.InSomething == HeldState.Bed || task == CharacterTask.Sleep) return false;
        if (OnErrand(id) || !InTown(world, world.Characters.Next[slot].Position, town)) return false;

        var band = CurrentPriorityBand(world, townKey, id, c, slot, cold, allowYieldRoutineForCleanup: true,
            ignoreBand: alreadyUnloading ? ResidentPriorityBand.ExcessItemCleanup : ResidentPriorityBand.None);
        return alreadyUnloading
            ? (byte)band >= (byte)ResidentPriorityBand.ExcessItemCleanup
            : BandCanStart(band, ResidentPriorityBand.ExcessItemCleanup);
    }

    /// <summary>
    /// Whether lowest-priority <see cref="StepIdleLife"/> may sit or stroll for <paramref name="id"/>.
    /// Protects explicit <see cref="RestRow"/> custom duties, lent squads, sleeping/eating residents, and all higher bands.
    /// </summary>
    internal bool CanRunIdleLife(World world, string townKey, ulong id, CharacterId c, int slot, CharacterCold cold, PlayerTown town)
    {
        if (InLentSquad(cold)) return false;
        if (cold.Running is { Row: (TaskType)RestRow }) return false;
        var task = (CharacterTask)world.Characters.Next[slot].Task;
        if (cold.InSomething == HeldState.Bed || task == CharacterTask.Sleep) return false;
        if (NeedsToEatForRest(cold, id)) return false;
        if (!InTown(world, world.Characters.Next[slot].Position, town)) return false;
        if (IsGateGuard(id) || _patrolGuards.ContainsKey(id) || CustomDutyActive(world, id, CustomDutyKind.TownPatrol)
            || CustomDutyActive(world, id, CustomDutyKind.Bodyguard)) return false;

        var band = CurrentPriorityBand(world, townKey, id, c, slot, cold, allowYieldRoutineForCleanup: false,
            ignoreBand: ResidentPriorityBand.IdleRest);
        return (byte)band >= (byte)ResidentPriorityBand.IdleRest;
    }
}
