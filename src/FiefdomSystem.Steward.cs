using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// The player's sentence on a prisoner in one of the town's cages: <see cref="Sentence.None"/> hands the prisoner back to the steward,
/// <see cref="Sentence.Free"/> lets them go at once.
/// </summary>
public sealed record SetSentence(int Town, CharacterId Character, Sentence Sentence) : SettlerCommand, IPausedCommand;

/// <summary>
/// The steward's job: a townsperson who walks about town by day to their duties, at a walk unless the town is under threat. In order: meeting a
/// settler group waiting at the edge of town (the steward judges it once they are near it, or from afar after an hour), sentencing a prisoner in
/// the town's cages that has no sentence, and giving an idle townsperson an open post. With no duty the job is dropped and the steward lives as
/// any townsperson. A steward is paid two shifts a day like a jailor, and stops while unpaid.
/// </summary>
public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Fiefdom's claimed job row for the steward walking to their duties. Permanent: never renumber.
    /// </summary>
    public const int StewardRow = 7323;

    /// <summary>
    /// How near a waiting group's leader the steward must come to judge the group in person.
    /// </summary>
    const float StewardMeetRange = 150f;

    /// <summary>
    /// The game hours after a group's arrival that the steward judges it from wherever they are, so a steward who cannot reach it never holds it
    /// up for long.
    /// </summary>
    const double StewardMeetHours = 1.0;

    /// <summary>
    /// How near a cage the steward must come to sentence the prisoner in it, and how near an idle townsperson to give them a post.
    /// </summary>
    const float StewardCageReach = 45f, StewardTalkReach = 60f;

    /// <summary>
    /// A prisoner's sentence and whether the player gave it (the steward's own sentences are made again when the town's slavery policy changes).
    /// </summary>
    readonly record struct SentenceMark(Sentence Sentence, bool ByPlayer);

    /// <summary>
    /// Every prisoner's sentence by lasting id, saved from format 28. A prisoner who leaves the cage, dies or is enslaved loses theirs.
    /// </summary>
    readonly SortedDictionary<ulong, SentenceMark> _sentences = [];

    /// <summary>
    /// What a steward is on their way to do.
    /// </summary>
    enum DutyKind : byte { Settlers, Prisoner, Idle }

    sealed class StewardDuty
    {
        public DutyKind Kind;
        public ulong Target;
        public CharacterId Who;
        public Vector3 At;
        public float Reach;
        public Vector3 WalkTarget;
        public long LastWalkTick;
        public int PathRetries;
    }

    /// <summary>
    /// Each steward's current duty, by lasting id. Not saved: a load picks the duty again on the next step.
    /// </summary>
    readonly Dictionary<ulong, StewardDuty> _stewardDuty = [];

    /// <summary>
    /// The town's caged prisoners this step, read once for every steward (slot, town number, cage id).
    /// </summary>
    readonly List<(int Slot, int Town, string Cage)> _caged = [];

    /// <summary>
    /// Whether <paramref name="id"/> is any town's steward.
    /// </summary>
    bool IsSteward(ulong id)
    {
        if (id == 0) return false;
        foreach (var state in _towns.Values)
            if (state.Steward == id) return true;
        return false;
    }

    /// <summary>
    /// Unsets the steward <paramref name="id"/> wherever they are steward, with a news line saying why.
    /// </summary>
    void StopSteward(World world, ulong id) => UnsetSteward(world, id, "is no longer steward");

    /// <summary>
    /// The word a <see cref="FiefdomTownEventKind.PrisonerSentenced"/> report gives for a sentence.
    /// </summary>
    static string SentenceWord(Sentence sentence) => sentence switch
    {
        Sentence.Keep => "keep",
        Sentence.Enslave => "enslave",
        Sentence.Free => "free",
        Sentence.Execute => "execute",
        Sentence.Recruit => "recruit",
        _ => "none",
    };

    void UnsetSteward(World world, ulong id, string why)
    {
        foreach (var state in _towns.Values)
        {
            if (state.Steward != id) continue;
            state.Steward = 0;
            state.Tell(world.GameHours, $"{NameOfLasting(world, id)} {why}");
        }
        _stewardDuty.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            DropStewardJob(world, slot, cold);
        _dirty = true;
    }

    void DropStewardJob(World world, int slot, CharacterCold cold)
    {
        DropRow(world, slot, cold, StewardRow);
    }

    /// <summary>
    /// The sentence the prisoner in <paramref name="cold"/> carries (none when unmarked).
    /// </summary>
    Sentence SentenceOf(CharacterCold cold) =>
        !cold.LastingId.IsNone && _sentences.TryGetValue(cold.LastingId.Value, out var mark) ? mark.Sentence : Sentence.None;

    /// <summary>
    /// Whether jailors may enslave the prisoner: sentenced to slavery, or one of the town's slaves who escaped and was caged again.
    /// </summary>
    bool SentencedToSlavery(CharacterCold cold) =>
        SentenceOf(cold) == Sentence.Enslave
        || (!cold.LastingId.IsNone && _slaves.ContainsKey(cold.LastingId.Value) && SentenceOf(cold) != Sentence.Execute);

    /// <summary>
    /// After this many failed walks to a duty, the steward does it from where they stand.
    /// </summary>
    const int StewardWalkTries = 8;

    /// <summary>
    /// Runs every second: drops the sentences of prisoners no longer caged, unsets a steward who is not one of their town's people or holds
    /// another job (a save from before kept any character), and walks each steward to their duty.
    /// </summary>
    void StepStewards(World world)
    {
        if (_sentences.Count > 0) ForgetSentences(world);
        _caged.Clear();
        bool read = false;
        var activeStewards = new HashSet<ulong>();
        foreach (var (key, state) in _towns)
        {
            ulong id = state.Steward;
            Shift stewardShift = Shift.Day;
            if (id != 0)
            {
                if (!_residents.TryGetValue(id, out var r) || r.Town != key || RoleOf(id) != TownRole.Steward)
                {
                    if (world.LastingIds.Find(new LastingId(id)).IsNone) continue;
                    UnsetSteward(world, id, "is no longer steward: a steward must be one of the town's people with no other job. Appoint another");
                    Log($"{key}: steward {id} unset (not a townsperson of the town, or holds another job)");
                    continue;
                }
            }
            else
            {
                // Single-actor Steward arbitration: pick the first on-shift conscious custom-job steward in this town.
                foreach (var (cid, _) in _customJobHolders)
                {
                    if (!_residents.TryGetValue(cid, out var cr) || cr.Town != key) continue;
                    if (!CustomDutyActive(world, cid, CustomDutyKind.StewardDuties)) continue;
                    id = cid;
                    if (CustomJobOf(cid) is { } cdef) stewardShift = CustomJobShiftOf(cdef, cid);
                    break;
                }
                if (id == 0) continue;
            }
            if (FindTown(world, key) is not { } town) continue;
            if (!read)
            {
                ReadCaged(world);
                read = true;
            }
            activeStewards.Add(id);
            DriveSteward(world, town, state, id, stewardShift);
        }
        // Clean up any custom-job steward who dropped out of active steward duty so StewardRow never sticks.
        if (_stewardDuty.Count > 0)
        {
            var table = world.Characters;
            foreach (ulong sid in _stewardDuty.Keys.ToList())
            {
                if (activeStewards.Contains(sid)) continue;
                _stewardDuty.Remove(sid);
                var c = world.LastingIds.Find(new LastingId(sid));
                if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold)
                    DropStewardJob(world, slot, cold);
            }
        }
    }

    /// <summary>
    /// How long a sentenced prisoner may be out of every cage (and not carried) before the sentence is dropped: after a load, prisoners are put
    /// back in their cages only once their part of the world is in, and a jailor may be moving one.
    /// </summary>
    const long SentenceGraceTicks = 1800;

    /// <summary>
    /// The tick each sentenced prisoner was first seen out of every cage (not saved: a load starts the wait again).
    /// </summary>
    readonly Dictionary<ulong, long> _sentenceOutSince = [];

    /// <summary>
    /// Drops the sentences of prisoners who died, were enslaved, are gone for good, or have been out of every cage (and not carried) for
    /// <see cref="SentenceGraceTicks"/>.
    /// </summary>
    void ForgetSentences(World world)
    {
        var table = world.Characters;
        List<ulong>? gone = null;
        HashSet<LastingId>? kept = null;
        foreach (var (id, _) in _sentences)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot))
            {
                // Not in the loaded world: kept while the save still holds them.
                kept ??= world.LastingIds.KeptIds();
                if (!kept.Contains(new LastingId(id))) (gone ??= []).Add(id);
                continue;
            }
            if (!table.Next[slot].Alive || table.Cold(slot) is not { Medical.Dead: false } cold || _slaves.ContainsKey(id) && cold.SlaveState != 2)
            {
                (gone ??= []).Add(id);
                continue;
            }
            if (cold.IsImprisoned || !cold.CarriedBy.IsNone)
            {
                _sentenceOutSince.Remove(id);
                continue;
            }
            if (!_sentenceOutSince.TryGetValue(id, out long since)) _sentenceOutSince[id] = world.Tick;
            else if (world.Tick - since >= SentenceGraceTicks) (gone ??= []).Add(id);
        }
        if (gone is null) return;
        foreach (ulong id in gone)
        {
            _sentences.Remove(id);
            _sentenceOutSince.Remove(id);
        }
        _dirty = true;
    }

    /// <summary>
    /// Reads every non-player prisoner in a finished cage of the player's that stands in one of the player's towns.
    /// </summary>
    void ReadCaged(World world)
    {
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) continue;
            if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } site || !IsHumanFaction(world, site.Owner)
                || cold.Faction == site.Owner || !CageAllowed(world, cageId)) continue;
            int town = TownOf(world, site);
            if (town <= 0) continue;
            _caged.Add((s, town, cageId));
        }
    }

    /// <summary>
    /// Walks the steward to their duty and carries it out on arrival; drops the job while they have none, are off shift, hungry, unpaid, down
    /// or out of town.
    /// </summary>
    void DriveSteward(World world, PlayerTown town, TownState state, ulong id, Shift shift = Shift.Day)
    {
        var table = world.Characters;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { } cold) return;
        var pos = table.Next[slot].Position;
        var pay = PayOf(id);
        bool hungry = TooHungry(cold, pay, cold.Name);
        bool threat = Threatened(world, state.Key);
        bool able = !hungry && !StoppedUnpaid(id, pay.Unpaid) && OnShiftFor(world, id, shift, world.GameHours, !hungry) && InTown(world, pos, town)
            && cold is { Medical.Incapacitated: false, IsImprisoned: false, SlaveState: 0, InCombat: false } && cold.CarriedBy.IsNone;
        var duty = able ? PickStewardDuty(world, town, state, id, pos) : null;
        if (duty is null)
        {
            _stewardDuty.Remove(id);
            DropStewardJob(world, slot, cold);
            return;
        }

        bool woke = !_npcMealWalks.ContainsKey(id) && WakeForDuty(world, c, slot, cold, id);
        if (!cold.Jobs.Any(j => j.Type == (TaskType)StewardRow))
        {
            cold.Jobs.Insert(0, new PermaJob((TaskType)StewardRow, ""));
            if (!woke) DecisionSystem.Request(cold);
        }

        // Reached, or (for a prisoner or an idle townsperson) unreachable after several tries: done from here, so one cage or person the steward
        // cannot walk to never blocks every later duty. Settler groups are judged from afar after their hour instead.
        if (Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(duty.At.X, duty.At.Z)) <= duty.Reach
            || (duty.Kind == DutyKind.Idle && FiefdomApi.DecisionHooks.Length > 0 && DecideStewardFillsFromAfar(world, state.Key, id))
            || duty.Kind != DutyKind.Settlers && duty.PathRetries >= StewardWalkTries)
        {
            if (duty.Kind == DutyKind.Prisoner) SentencePrisoner(world, town, state, slot, cold, duty.Who);
            else if (duty.Kind == DutyKind.Idle) GiveIdlePost(world, town, state, slot, duty.Target);
            // Meeting settlers: standing near them is the duty; the group's own step judges it.
            if (table.Next[slot].Task == (byte)CharacterTask.GoTo && cold.Running is { Row: (TaskType)StewardRow })
                TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)StewardRow, TaskSource.Job)
                {
                    Job = cold.Jobs.FindIndex(j => j.Type == (TaskType)StewardRow),
                    Mode = SpeedMode.Walk,
                });
            return;
        }
        WalkSteward(world, slot, cold, pos, duty, threat, CountStewardDuties(world, town, state));
    }

    int CountStewardDuties(World world, PlayerTown town, TownState state)
    {
        int count = 0;
        var table = world.Characters;
        foreach (var group in _groups.Values)
        {
            if (group.Town != state.Key || group.Stage != GroupStage.Waiting || group.Accepted || group.Visiting) continue;
            if (PlatoonOf(world, group) is not { Dead: false, State: PlatoonState.Loaded } p || world.Squads.Find(p.SquadId) is not { } squad) continue;
            if (LeaderSlot(world, squad) is null) continue;
            if (++count >= 2) return count;
        }
        if (StewardSentencingAllowed && !IsCityProperty(town))
            foreach (var (s, townNumber, cageId) in _caged)
            {
                if (townNumber != town.Number || table.Cold(s) is not { } pc) continue;
                if (!pc.LastingId.IsNone && (_sentences.ContainsKey(pc.LastingId.Value) || _slaves.ContainsKey(pc.LastingId.Value))) continue;
                if (pc.SlaveState != 0 && pc.SlaveOwner == town.Owner) continue;
                if (CageBuildingOf(world, cageId) is null) continue;
                if (++count >= 2) return count;
            }
        foreach (ulong idle in IdleResidents(world, state.Key))
        {
            if (IdleInTown(world, town, idle) is null) continue;
            if (BestOpenWorkFor(world, town, state, idle) is null) continue;
            if (++count >= 2) return count;
        }
        return count;
    }

    /// <summary>
    /// The steward's next duty: a waiting settler group, then a prisoner with no sentence, then an idle townsperson with a post open; null for
    /// none. Keeps the duty already chosen while it still stands, so the steward does not turn back and forth between two.
    /// </summary>
    StewardDuty? PickStewardDuty(World world, PlayerTown town, TownState state, ulong id, Vector3 from)
    {
        var table = world.Characters;
        _stewardDuty.TryGetValue(id, out var current);

        // 1. A settler group waiting at the edge of town for an answer.
        foreach (var group in _groups.Values)
        {
            if (group.Town != state.Key || group.Stage != GroupStage.Waiting || group.Accepted || group.Visiting) continue;
            if (PlatoonOf(world, group) is not { Dead: false, State: PlatoonState.Loaded } p || world.Squads.Find(p.SquadId) is not { } squad) continue;
            if (LeaderSlot(world, squad) is not { } leader) continue;
            return Duty(current, id, DutyKind.Settlers, (ulong)group.Serial, CharacterId.None, table.Next[leader].Position, StewardMeetRange - 30f);
        }

        // 2. A prisoner in one of the town's cages with no sentence.
        if (StewardSentencingAllowed && !IsCityProperty(town))
        foreach (var (s, townNumber, cageId) in _caged)
        {
            if (townNumber != town.Number || table.Cold(s) is not { } pc) continue;
            if (!pc.LastingId.IsNone && (_sentences.ContainsKey(pc.LastingId.Value) || _slaves.ContainsKey(pc.LastingId.Value))) continue;
            if (pc.SlaveState != 0 && pc.SlaveOwner == town.Owner) continue;
            if (CageBuildingOf(world, cageId) is not { } cage) continue;
            return Duty(current, id, DutyKind.Prisoner, 0, table.IdOf(s), CagePositionOf(world, cageId, cage), StewardCageReach);
        }

        // 3. An idle townsperson in town, while an eligible post, baseline role, or opt-in custom job is open for them.
        if (current is { Kind: DutyKind.Idle } && _residents.ContainsKey(current.Target) && !HasRole(current.Target)
            && IdleInTown(world, town, current.Target) is { } still
            && BestOpenWorkFor(world, town, state, current.Target) is not null)
        {
            current.At = still;
            return current;
        }
        foreach (ulong idle in IdleResidents(world, state.Key))
        {
            if (IdleInTown(world, town, idle) is not { } at) continue;
            if (BestOpenWorkFor(world, town, state, idle) is null) continue;
            return Duty(current, id, DutyKind.Idle, idle, CharacterId.None, at, StewardTalkReach);
        }
        return null;
    }

    /// <summary>
    /// The duty for the steward: the current one moved to <paramref name="at"/> when it is the same, else a fresh one.
    /// </summary>
    StewardDuty Duty(StewardDuty? current, ulong id, DutyKind kind, ulong target, CharacterId who, Vector3 at, float reach)
    {
        if (current is not null && current.Kind == kind && current.Target == target && current.Who == who)
        {
            current.At = at;
            return current;
        }
        var duty = new StewardDuty { Kind = kind, Target = target, Who = who, At = at, Reach = reach };
        _stewardDuty[id] = duty;
        return duty;
    }

    /// <summary>
    /// Where idle townsperson <paramref name="id"/> stands when they are inside the town, awake and free to be spoken to; else null.
    /// </summary>
    Vector3? IdleInTown(World world, PlayerTown town, ulong id)
    {
        var table = world.Characters;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) return null;
        if (table.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false } cold || cold.Faction != town.Owner || IsLentSquad(cold.SquadId)) return null;
        var at = table.Next[slot].Position;
        return InTown(world, at, town) ? at : null;
    }

    /// <summary>
    /// The first line of the town's posts with a place free and eligible for townsperson <paramref name="id"/>, or null.
    /// </summary>
    string? OpenLine(World world, PlayerTown town, string key, ulong id)
    {
        foreach (var post in PostsOf(world, town.Number))
        {
            string line = LineOf(post);
            if (!EligibleForLine(world, key, line, id)) continue;
            if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: post.Kind == PostKind.Counter, automatic: true, out _, customKind: post.CustomKind))
                continue;
            var fallback = FiefdomApi.FindJobKind(post.CustomKind)?.DefaultHours ?? Hours.DayAndNight;
            if (FreeShift(world, key, post, HoursOf(key, line, fallback), id) is not null) return line;
        }
        return null;
    }

    /// <summary>
    /// The first opt-in custom job in <paramref name="key"/> with duties, free capacity, and eligible for <paramref name="id"/>, or null.
    /// </summary>
    CustomJobDef? OpenCustomJobFor(World world, string key, ulong id)
    {
        foreach (var def in _customJobs.Values)
        {
            if (def.Town != key || !def.StewardFills || def.Duties.Count == 0) continue;
            if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) continue;
            if (!EligibleForLine(world, key, CustomJobLine + def.Id, id)) continue;
            if (RefusesJobForLowWage(world, key, id, def.EffectiveGuardClass, isMerchant: false, automatic: true, out _)) continue;
            return def;
        }
        return null;
    }

    /// <summary>
    /// Walks the steward toward their duty through the steward job, retrying round an obstacle; runs only while the town is under threat.
    /// </summary>
    void WalkSteward(World world, int slot, CharacterCold cold, Vector3 pos, StewardDuty duty, bool run, int queuedDuties = 1)
    {
        var table = world.Characters;
        if (cold.Running is not { Row: (TaskType)StewardRow }) return;
        byte task = table.Next[slot].Task;
        if (task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot)) return;
        bool same = Vector2.Distance(new Vector2(duty.WalkTarget.X, duty.WalkTarget.Z), new Vector2(duty.At.X, duty.At.Z)) < 30f;
        if (task == (byte)CharacterTask.GoTo && same) return;
        if (same && world.Tick - duty.LastWalkTick < 150) return;
        if (!same) duty.PathRetries = 0;
        else if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished && duty.LastWalkTick != 0) duty.PathRetries++;
        int jobIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)StewardRow);
        if (jobIdx < 0) return;
        var step = duty.PathRetries > 0 && duty.PathRetries % 2 == 1 ? UnstuckStep(pos, duty.At, cold.LastingId.Value, duty.PathRetries) : duty.At;
        byte speed = run ? SpeedMode.Run : queuedDuties >= 2 ? SpeedMode.Free : SpeedMode.Walk;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)StewardRow, TaskSource.Job)
        {
            Job = jobIdx,
            Point = step,
            Mode = speed,
        });
        duty.LastWalkTick = world.Tick;
        duty.WalkTarget = duty.At;
    }

    /// <summary>
    /// Whether the steward stands near enough a waiting group's leader to judge it, or the group has waited long enough to be judged from afar.
    /// </summary>
    static bool StewardMet(World world, int steward, SettlerGroup group, Squad squad)
    {
        if (world.GameHours - group.ArrivedAt >= StewardMeetHours) return true;
        if (LeaderSlot(world, squad) is not { } leader) return true;
        var a = world.Characters.Next[steward].Position;
        var b = world.Characters.Next[leader].Position;
        return Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z)) <= StewardMeetRange;
    }

    /// <summary>
    /// The steward at the cage sentences its prisoner by their personality: keeps, marks for slavery, or lets them go (a traitorous steward for a
    /// bribe out of the prisoner's people's purse, which they keep).
    /// </summary>
    void SentencePrisoner(World world, PlayerTown town, TownState state, int slot, CharacterCold cold, CharacterId cid)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(cid, out int ps) || table.Cold(ps) is not { IsImprisoned: true } pc || pc.Faction == town.Owner) return;
        ulong lid = world.LastingIds.GetOrGive(cid).Value;
        if (_sentences.ContainsKey(lid)) return;

        ulong stewardLid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
        bool enemy = CageableHostile(cid, pc, state, town.Owner);
        var theirs = world.Squads.Find(pc.SquadId);
        long purse = theirs?.Money ?? 0;
        ulong sentenceRoll = Rng.Hash(world.Seed, lid, RollPurpose, 0x5E47);
        var ruling = Steward.Sentence(cold.Personality, enemy, state.EnslavePrisoners, purse, sentenceRoll);
        if (FiefdomApi.DecisionHooks.Length > 0)
            ruling = DecidePrisonerSentence(world, state.Key, stewardLid, lid, enemy, theirs is null ? 0 : purse, ruling);
        if (ruling.Sentence == Sentence.Enslave && !state.EnslavePrisoners) ruling = ruling with { Sentence = Sentence.Keep };
        world.Bark(table.IdOf(slot), FiefdomText.T(ruling.Says));
        if (ruling.Bribe > 0 && theirs is not null && world.Squads.Find(cold.SquadId) is { OwnPurse: true } own)
        {
            theirs.Money -= ruling.Bribe;
            own.Money += ruling.Bribe;
            ReportOrHideCrime(world, town, state, stewardLid, cold.Name, table.Next[slot].Position, CrimeKind.Bribery, ruling.Bribe);
        }
        bool sentenced = true;
        switch (ruling.Sentence)
        {
            case Sentence.Free:
                sentenced = world.Fixtures.Release(world, cid, town.Owner, jailer: true);
                if (sentenced)
                {
                    state.Tell(world.GameHours, ruling.Bribe > 0, $"steward {cold.Name} let {pc.Name} go", $"steward {cold.Name} let {pc.Name} go free");
                    EmitTownEvent(world, FiefdomTownEventKind.PrisonerReleased, state.Key, town.Name, targetLastingId: lid);
                }
                break;
            default:
                _sentences[lid] = new SentenceMark(ruling.Sentence, ByPlayer: false);
                state.Tell(world.GameHours, ruling.Sentence switch
                {
                    Sentence.Enslave => $"steward {cold.Name} sentenced {pc.Name} to slavery",
                    Sentence.Execute => $"steward {cold.Name} sentenced {pc.Name} to death",
                    Sentence.Recruit => $"steward {cold.Name} marked {pc.Name} for recruitment",
                    _ => $"steward {cold.Name} keeps {pc.Name} caged",
                });
                break;
        }
        if (sentenced)
            EmitTownEvent(world, FiefdomTownEventKind.PrisonerSentenced, state.Key, town.Name, actorLastingId: stewardLid, targetLastingId: lid,
                detail: SentenceWord(ruling.Sentence));
        Log($"{town.Name}: steward {cold.Name} sentenced {pc.Name} (enemy {enemy}, purse {purse}): {ruling.Sentence}"
            + (ruling.Bribe > 0 ? $", bribe {ruling.Bribe}" : ""));
        _stewardDuty.Remove(cold.LastingId.Value);
        _dirty = true;
    }

    /// <summary>
    /// The steward, beside an idle townsperson, gives them the first open post.
    /// </summary>
    void GiveIdlePost(World world, PlayerTown town, TownState state, int slot, ulong idle)
    {
        if (world.Characters.Cold(slot) is { LastingId.IsNone: false } stewardCold) _stewardDuty.Remove(stewardCold.LastingId.Value);
        if (!_residents.ContainsKey(idle) || HasRole(idle)) return;
        if (BestOpenWorkFor(world, town, state, idle) is not { } line) return;
        if (!TryAssignAutoLine(world, town, state, line, idle, out string? assignedLabel, out _)) return;
        var c = world.LastingIds.Find(new LastingId(idle));
        if (!c.IsNone) world.Bark(world.Characters.IdOf(slot), FiefdomText.T("There's work for you. Get to it."));
        Log($"{town.Name}: the steward put {_residents[idle].Name} to work on {assignedLabel ?? line}");
    }

    /// <summary>
    /// Applies the player's sentence on a prisoner; false when the command is not one.
    /// </summary>
    bool ApplySteward(World world, SettlerCommand command)
    {
        if (command is not SetSentence set) return false;
        if (world.Buildings.FindTown(set.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
        var table = world.Characters;
        if (!table.TryResolveNext(set.Character, out int slot) || table.Cold(slot) is not { IsImprisoned: true, InWhat: { } cageId } cold || cold.Faction == town.Owner)
            return true;
        if (CageBuildingOf(world, cageId) is not { } cage || cage.Owner != town.Owner || TownOf(world, cage) != town.Number) return true;
        var state = TownOf(key);
        ulong lid = world.LastingIds.GetOrGive(set.Character).Value;
        switch (set.Sentence)
        {
            case Sentence.None:
                _sentences.Remove(lid);
                _policySentences.Remove(lid);
                state.Tell(world.GameHours, $"{cold.Name}'s sentence is left to the steward");
                break;
            case Sentence.Free:
                _sentences.Remove(lid);
                _policySentences.Remove(lid);
                if (world.Fixtures.Release(world, set.Character, town.Owner, jailer: true))
                {
                    state.Tell(world.GameHours, $"{cold.Name} was let go");
                    EmitTownEvent(world, FiefdomTownEventKind.PrisonerReleased, state.Key, town.Name, targetLastingId: lid);
                }
                break;
            default:
                _sentences[lid] = new SentenceMark(set.Sentence, ByPlayer: true);
                _policySentences.Remove(lid);
                state.Tell(world.GameHours, set.Sentence switch
                {
                    Sentence.Enslave => $"{cold.Name} is sentenced to slavery",
                    Sentence.Execute => $"{cold.Name} is sentenced to death",
                    Sentence.Recruit => $"{cold.Name} is marked for recruitment",
                    _ => $"{cold.Name} is to be held indefinitely",
                });
                break;
        }
        if (set.Sentence != Sentence.None)
            EmitTownEvent(world, FiefdomTownEventKind.PrisonerSentenced, state.Key, town.Name, targetLastingId: lid, detail: SentenceWord(set.Sentence));
        Log($"{town.Name}: the player sentenced {cold.Name}: {set.Sentence}");
        _dirty = true;
        return true;
    }

    /// <summary>
    /// The town's slavery policy changed: the steward's own sentences are made again under it (the player's stay).
    /// </summary>
    void ForgetStewardSentences(World world, int town)
    {
        var table = world.Characters;
        List<ulong>? redo = null;
        foreach (var (id, mark) in _sentences)
        {
            if (mark.ByPlayer) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { InWhat: { } cageId }) continue;
            if (CageBuildingOf(world, cageId) is { } cage && TownOf(world, cage) == town) (redo ??= []).Add(id);
        }
        if (redo is null) return;
        foreach (ulong id in redo) _sentences.Remove(id);
    }

    /// <summary>
    /// Pays each steward two shifts' wages at a day change, as jailors are paid; three unpaid days and they leave the town.
    /// </summary>
    void PayStewards(World world)
    {
        var table = world.Characters;
        foreach (var (key, state) in _towns)
        {
            ulong id = state.Steward;
            if (id == 0 || !_residents.TryGetValue(id, out var r) || r.Town != key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (!ShouldFiefdomPay(world, id)) continue;
            int wage = WorkerShiftWageOf(state) * 2;
            var pay = PayOf(id);
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, key, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) state.Tell(world.GameHours, $"steward {r.Name} was paid and is back at work");
                continue;
            }
            if (shouldLeave)
            {
                state.Tell(world.GameHours, pay.Unpaid == 1, $"steward {r.Name} left the town: unpaid 1 day running", $"steward {r.Name} left the town: unpaid {pay.Unpaid} days running");
                UnsetSteward(world, id, "is no longer steward");
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid)) state.Tell(world.GameHours, $"steward {r.Name} went unpaid and stopped working");
        }
    }

    /// <summary>
    /// The steward's line in the People list: what they are on their way to do.
    /// </summary>
    string StewardDutyText(ulong id) => !_stewardDuty.TryGetValue(id, out var duty) ? "steward"
        : duty.Kind switch
        {
            DutyKind.Settlers => "steward, meeting settlers",
            DutyKind.Prisoner => "steward, sentencing a prisoner",
            _ => "steward, finding work for the idle",
        };

    /// <summary>
    /// The prisoners in the town's cages for the Residents tab, in slot order.
    /// </summary>
    List<PrisonerLine> PrisonerLines(World world, PlayerTown town, TownState state)
    {
        var list = new List<PrisonerLine>();
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold || cold.Faction == town.Owner) continue;
            if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) continue;
            if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } site || site.Owner != town.Owner || TownOf(world, site) != town.Number || !CageAllowed(world, cageId))
                continue;
            if (!cold.LastingId.IsNone && _slaves.ContainsKey(cold.LastingId.Value)) continue;
            if (cold.SlaveState != 0 && cold.SlaveOwner == town.Owner) continue;
            var mark = !cold.LastingId.IsNone && _sentences.TryGetValue(cold.LastingId.Value, out var m) ? m : default;
            string faction = cold.Faction >= 0 && cold.Faction < _data.Factions.Count ? _data.Factions[cold.Faction].Name : "";
            var cid = table.IdOf(s);
            ulong plid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
            string transferTo = plid != 0 ? CaptiveTransferDestLabel(world, plid) : "";
            string recruitStatus = mark.Sentence == Sentence.Recruit
                ? BuildRecruitStatus(world, town, state, s, cold, plid, mark.ByPlayer)
                : "";
            list.Add(new PrisonerLine(cid, cold.Name, faction, CageableHostile(cid, cold, state, town.Owner), mark.Sentence,
                mark.ByPlayer, !cold.LastingId.IsNone && _policySentences.Contains(cold.LastingId.Value), transferTo, plid, recruitStatus));
        }
        return list;
    }

    sealed class StewardJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            if (!system._stewardDuty.ContainsKey(cold.LastingId.Value)) return DecisionCheck.No("no duty");
            if (cold.Running is { Row: (TaskType)StewardRow, Source: TaskSource.Job } run && run.Job == jobIndex) return DecisionCheck.Runs;
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int jobIndex) =>
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)StewardRow, TaskSource.Job)
            {
                Job = jobIndex,
                Mode = SpeedMode.Walk,
            });
    }

    void WriteSentences(BinaryWriter w)
    {
        w.Write(_sentences.Count);
        foreach (var (id, mark) in _sentences)
        {
            w.Write(id);
            w.Write((byte)mark.Sentence);
            w.Write(mark.ByPlayer);
        }
    }

    void ReadSentences(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            var sentence = (Sentence)r.ReadByte();
            bool byPlayer = r.ReadBoolean();
            if (sentence is Sentence.Keep or Sentence.Enslave or Sentence.Execute or Sentence.Recruit) _sentences[id] = new SentenceMark(sentence, byPlayer);
        }
    }

    void HashSentences(ref StateHasher hasher)
    {
        foreach (var (id, mark) in _sentences)
        {
            hasher.Add((long)id);
            hasher.Add((int)mark.Sentence + (mark.ByPlayer ? 8 : 0));
        }
    }
}
