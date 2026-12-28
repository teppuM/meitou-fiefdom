using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using CoreMathSharp;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Town policies (fates of the downed, sentences by policy, runaways, freedom after service)

    /// <summary>
    /// Fiefdom's claimed job row for a guard carrying out an execution. Permanent: never renumber.
    /// </summary>
    public const int ExecutionRow = 7325;

    /// <summary>
    /// How near the condemned an executioner stands to strike.
    /// </summary>
    const float ExecuteReach = 12f;

    /// <summary>
    /// One blow per chop: the prison executioners' clip lasts 1.5 seconds and its blow lands at 0.55 of it (the engine's captive kill).
    /// </summary>
    const long ChopTicks = 45;
    const float ChopBlowAt = 0.55f;

    /// <summary>
    /// The most blows an execution takes before the executioner gives up (a body the blows cannot kill).
    /// </summary>
    const int MaxExecutionBlows = 80;

    /// <summary>
    /// How long a mod that took an execution over has to finish it before Fiefdom's own executioner does: two minutes.
    /// </summary>
    const long ExecutionHookGraceTicks = 3600;

    /// <summary>
    /// The prison executioners' chop clip (the engine's <c>CaptiveSystem.ChopClip</c>).
    /// </summary>
    const string ChopClip = Meitou.Simulation.Kidnap.CaptiveSystem.ChopClip;

    sealed class ExecutionJob
    {
        public string Town = "";
        public CharacterId Target;
        public ulong TargetLasting;
        public string TargetName = "";
        public bool Caged;
        /// <summary>The mod that took the execution over, while it has it.</summary>
        public string? HookId;
        public long HookUntil;
        public bool Chopping;
        public long ChopStart;
        public int Blows;
        public Vector3 Stand;
        public long WalkLimit;
    }

    /// <summary>
    /// Executions under way, by executioner lasting id (not saved: a load picks the condemned again on the next step).
    /// </summary>
    readonly Dictionary<ulong, ExecutionJob> _executions = [];

    /// <summary>
    /// Condemned people an executioner gave up on (could not reach, or the blows would not kill), with the tick they may be tried again: a
    /// minute later (not saved).
    /// </summary>
    readonly Dictionary<CharacterId, long> _executionRetry = [];

    const long ExecutionRetryTicks = 1800;

    /// <summary>
    /// The prisoners whose sentence came from a town policy (a race or faction fate, the no-steward sentence or the runaway rule) rather than the
    /// steward; dropped when the policy no longer gives it, so the steward judges again. Saved from format 36.
    /// </summary>
    readonly SortedSet<ulong> _policySentences = [];

    /// <summary>
    /// When each of the towns' slaves was enslaved, in game hours, for freedom after service (saved from format 36; slaves from an older save
    /// start counting when first seen).
    /// </summary>
    readonly SortedDictionary<ulong, double> _enslavedAt = [];

    /// <summary>
    /// Priority order for downed fates (higher beats lower; independent of enum byte value so <see cref="DownedFate.Recruit"/> stays below
    /// <see cref="DownedFate.Enslave"/> and <see cref="DownedFate.Execute"/>).
    /// </summary>
    internal static int FateSeverity(DownedFate fate) => fate switch
    {
        DownedFate.Execute => 3,
        DownedFate.Enslave => 2,
        DownedFate.Recruit => 1,
        _ => 0,
    };

    /// <summary>
    /// What happens to <paramref name="cold"/> once down: the stricter of the fates of their race and their faction, counting only marks the town
    /// attacks on sight (Execute over Enslave over Recruit over Cage).
    /// </summary>
    DownedFate FateOf(TownState state, CharacterCold cold)
    {
        var fate = DownedFate.Cage;
        if (state.RaceFates.Count > 0 && cold.Race is { StringId: { } race }
            && SettlerData.MatchesRaceMask(race, CharacterIsFemale(cold), state.AttackMaskOf(race))
            && state.RaceFates.TryGetValue(race, out var rf)) fate = rf;
        if (state.FactionFates.Count > 0 && FactionKey(cold.Faction) is { } faction && state.AttackFactions.Contains(faction)
            && state.FactionFates.TryGetValue(faction, out var ff) && FateSeverity(ff) > FateSeverity(fate)) fate = ff;
        return fate;
    }

    /// <summary>
    /// Whether <paramref name="cold"/>, once down, is executed where they lie rather than caged.
    /// </summary>
    bool ExecutedWhenDown(TownState state, CharacterCold cold) =>
        !HasTownReleaseAmnesty(state, cold)
        && (state.RaceFates.Count > 0 || state.FactionFates.Count > 0) && cold.SlaveState == 0 && FateOf(state, cold) == DownedFate.Execute;

    /// <summary>
    /// Whether <paramref name="cold"/> is to be executed: sentenced to death, or someone an executioner is on their way to.
    /// </summary>
    bool Condemned(CharacterCold cold)
    {
        if (!cold.LastingId.IsNone && _sentences.TryGetValue(cold.LastingId.Value, out var mark) && mark.Sentence == Sentence.Execute) return true;
        if (_executions.Count == 0) return false;
        foreach (var job in _executions.Values)
            if (!cold.LastingId.IsNone && job.TargetLasting == cold.LastingId.Value) return true;
        return false;
    }

    /// <summary>
    /// Applies <see cref="SetTownPolicy"/>; false when the command is not one.
    /// </summary>
    bool ApplyPolicies(World world, SettlerCommand command)
    {
        if (command is AgeTownSlaves age)
        {
            if (world.Buildings.FindTown(age.Town) is not { } at || KeyOf(at) is not { } ak) return true;
            foreach (var (id, rec) in _slaves)
                if (rec.Town == ak && _enslavedAt.TryGetValue(id, out double since)) _enslavedAt[id] = since - age.Days * 24.0;
            Log($"{at.Name}: slaves counted as enslaved {age.Days} days earlier (testing)");
            _dirty = true;
            return true;
        }
        if (command is not SetTownPolicy set) return false;
        var town = set.Kind is PolicyKind.LineSexRule or PolicyKind.SettlerRaceSex
            ? FindTownByNumber(world, set.Town)
            : world.Buildings.FindTown(set.Town);
        if (town is null || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
        if (IsCityProperty(town) && set.Kind is not (PolicyKind.LineSexRule or PolicyKind.SettlerRaceSex)) return true;
        var state = TownOf(key);
        string actor = ActorPrefix(world, command);
        switch (set.Kind)
        {
            case PolicyKind.RaceFate or PolicyKind.FactionFate:
                {
                    if (string.IsNullOrEmpty(set.Key) || !Enum.IsDefined((DownedFate)set.Value)) return true;
                    bool race = set.Kind == PolicyKind.RaceFate;
                    if (!race && FactionName(set.Key) is null) return true;
                    var fates = race ? state.RaceFates : state.FactionFates;
                    var fate = (DownedFate)set.Value;
                    if (fate == DownedFate.Cage ? !fates.Remove(set.Key) : fates.TryGetValue(set.Key, out var was) && was == fate) return true;
                    if (fate != DownedFate.Cage) fates[set.Key] = fate;
                    string who = race ? SettlerData.RaceName(set.Key) : FactionName(set.Key) ?? set.Key;
                    state.Tell(world.GameHours, $"{actor}{who} brought down in town are now {FateWords(fate)}");
                    break;
                }
            case PolicyKind.NoStewardSentence:
                {
                    var sentence = (Sentence)set.Value;
                    if (sentence is not (Sentence.Keep or Sentence.Free or Sentence.Enslave or Sentence.Execute or Sentence.Recruit) || state.NoStewardSentence == sentence)
                        return true;
                    state.NoStewardSentence = sentence;
                    state.Tell(world.GameHours, $"{actor}with no steward, prisoners are {NoStewardWords(sentence)}");
                    break;
                }
            case PolicyKind.Runaways:
                {
                    if (set.Value > (byte)RunawayRule.Execute || state.Runaways == (RunawayRule)set.Value) return true;
                    state.Runaways = (RunawayRule)set.Value;
                    state.Tell(world.GameHours, $"{actor}runaway slaves are {RunawayWords(state.Runaways)}");
                    break;
                }
            case PolicyKind.FreeAfterDays:
                {
                    int days = set.Value is 0 or 15 or 30 ? set.Value : -1;
                    if (days < 0 || state.FreeAfterDays == days) return true;
                    state.FreeAfterDays = days;
                    state.Tell(world.GameHours, days == 0, $"{actor}slaves are never freed", $"{actor}slaves go free after {days} days of service");
                    break;
                }
            case PolicyKind.Loot:
                {
                    var nextLoot = (LootRule)set.Value;
                    if (!Enum.IsDefined(nextLoot) || state.Loot == nextLoot) return true;
                    state.Loot = nextLoot;
                    state.Tell(world.GameHours, $"{actor}porters {LootWords(state.Loot)}");
                    break;
                }
            case PolicyKind.SettlerRaceSex:
                {
                    if (string.IsNullOrEmpty(set.Key) || !SettlerData.Races.ContainsKey(set.Key) || set.Value > (byte)SexMask.Both) return true;
                    var mask = SettlerData.NormalizeMask(set.Key, (SexMask)set.Value);
                    if (!state.SetBlockedMask(set.Key, mask)) return true;
                    string name = SettlerData.RaceName(set.Key);
                    string desc = !SettlerData.HasTwoSexes(set.Key)
                        ? (mask == SexMask.None ? $"{name} settlers are now welcome" : $"{name} settlers are now kept out")
                        : mask switch
                        {
                            SexMask.None => $"{name} settlers are now welcome (men and women)",
                            SexMask.Female => $"{name} settlers are now men only",
                            SexMask.Male => $"{name} settlers are now women only",
                            _ => $"{name} settlers are now kept out",
                        };
                    state.Tell(world.GameHours, $"{actor}{desc}");
                    break;
                }
            case PolicyKind.AttackRaceSex:
                {
                    if (string.IsNullOrEmpty(set.Key) || !SettlerData.Races.ContainsKey(set.Key) || set.Value > (byte)SexMask.Both) return true;
                    var mask = SettlerData.NormalizeMask(set.Key, (SexMask)set.Value);
                    if (!state.SetAttackMask(set.Key, mask)) return true;
                    string desc = mask == SexMask.None
                        ? $"guards no longer attack {SettlerData.RaceName(set.Key)} on sight"
                        : $"guards now attack {SettlerData.RaceSexLabel(set.Key, mask)} on sight";
                    state.Tell(world.GameHours, $"{actor}{desc}");
                    break;
                }
            case PolicyKind.LineSexRule:
                ApplyLineSexRule(world, town, state, set.Key, (WorkSexRule)set.Value, actor);
                return true;
            default:
                return true;
        }
        Log($"{town.Name}: policy {set.Kind}{(set.Key.Length > 0 ? " " + set.Key : "")} set to {set.Value}");
        _dirty = true;
        return true;
    }

    /// <summary>The words for a fate in the news and the window.</summary>
    internal static string FateWords(DownedFate fate) => fate switch
    {
        DownedFate.Recruit => "caged for recruitment",
        DownedFate.Enslave => "caged for slavery",
        DownedFate.Execute => "executed",
        _ => "caged",
    };

    /// <summary>The words for the no-steward sentence.</summary>
    internal static string NoStewardWords(Sentence sentence) => sentence switch
    {
        Sentence.Free => "let go",
        Sentence.Recruit => "marked for recruitment",
        Sentence.Enslave => "sentenced to slavery",
        Sentence.Execute => "sentenced to death",
        _ => "held indefinitely",
    };

    /// <summary>The words for the runaway rule.</summary>
    internal static string RunawayWords(RunawayRule rule) => rule switch
    {
        RunawayRule.LetGo => "let go",
        RunawayRule.Execute => "executed when caught",
        _ => "brought back",
    };

    /// <summary>The words for the looting rule.</summary>
    internal static string LootWords(LootRule rule) => rule switch
    {
        LootRule.Gear => "take the weapons and armour of fallen attackers",
        LootRule.ItemsOnly => "take non-gear items from fallen attackers",
        LootRule.Everything => "take everything fallen attackers carry",
        _ => "leave fallen attackers' belongings alone",
    };

    /// <summary>
    /// Whether <paramref name="item"/> should be stripped from a fallen attacker under <paramref name="rule"/>.
    /// Locked items and shackles are never stripped; <see cref="LootRule.ItemsOnly"/> strips loose items (such as bandages, food, and trade goods)
    /// from pockets and inside worn backpacks while leaving weapons, crossbows, armour, bags, and attached limbs behind.
    /// </summary>
    internal static bool ShouldStripFallenItem(ItemInstance item, LootRule rule, bool fromBackpack = false)
    {
        if (rule == LootRule.Off || item.LockedOn || LockSystem.IsShackles(item)) return false;
        if (rule == LootRule.Everything) return !fromBackpack;
        if (rule == LootRule.Gear) return !fromBackpack && InventoryCommands.IsEquipmentSection(item.Section);
        if (rule == LootRule.ItemsOnly)
        {
            if (item.Death || item.Contents is not null) return false;
            if (!fromBackpack && (InventoryCommands.IsEquipmentSection(item.Section) || InventoryCommands.IsLimbSection(item.Section)))
                return false;
            return item.Type is not (FcsRecordType.Weapon or FcsRecordType.Crossbow or FcsRecordType.Armour or FcsRecordType.Container);
        }
        return false;
    }

    /// <summary>
    /// Every second: gives caged prisoners the sentences the town's policies call for, lets go or condemns runaways, frees slaves who have served
    /// their time, and sends guards to carry out executions.
    /// </summary>
    void StepPolicies(World world)
    {
        if (_towns.Count == 0) return;
        PrunePolicySentences();
        if (StewardSentencingAllowed) StepPrisonerPolicies(world);
        if (!FiefdomApi.IsSlaverySuppressed) StepSlaveService(world);
        AssignExecutions(world);
        if (world.Tick % 60 == 0) StepLooting(world);
    }

    /// <summary>
    /// Every two seconds, in towns whose porters loot the fallen and whose fight is over: takes the gear (or everything) off attackers lying in
    /// town, dead or knocked out, and lays it on the ground at their feet as the player's, where the porters' tidying carries it into town stock.
    /// Locked pieces (shackles) stay on; prisoners, the carried, the town's own slaves, animals and anyone not hostile to the town are left alone.
    /// </summary>
    void StepLooting(World world)
    {
        var table = world.Characters;
        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town)) continue;
            if (state.Loot == LootRule.Off || _mustered.ContainsKey(state.Key)
                || _lastFight.TryGetValue(state.Key, out long last) && world.Tick - last < FightOverTicks) continue;
            for (int s = 0; s < table.HighWater; s++)
            {
                if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: false, Medical: { } medical, Inventory: { } inv } cold || cold.Faction == town.Owner) continue;
                if (!(medical.Dead || medical.Incapacitated) || !cold.CarriedBy.IsNone || SquadRegistry.IsAnimal(cold)) continue;
                if (cold.SlaveState != 0 && cold.SlaveOwner == town.Owner) continue;
                var pos = table.Next[s].Position;
                if (!InTown(pos, town)) continue;
                var id = table.IdOf(s);
                if (!CageableHostile(id, cold, state, town.Owner)) continue;
                int taken = 0;
                for (int i = inv.Items.Count - 1; i >= 0; i--)
                {
                    var item = inv.Items[i];
                    if (!ShouldStripFallenItem(item, state.Loot, fromBackpack: false)) continue;
                    inv.Items.RemoveAt(i);
                    world.GroundItems.Place(item, pos, 0f, null, town.Owner);
                    taken++;
                }
                if (state.Loot == LootRule.ItemsOnly && inv.Backpack?.Contents is { } bag)
                {
                    for (int bi = bag.Items.Count - 1; bi >= 0; bi--)
                    {
                        var bItem = bag.Items[bi];
                        if (!ShouldStripFallenItem(bItem, state.Loot, fromBackpack: true)) continue;
                        bag.Items.RemoveAt(bi);
                        world.GroundItems.Place(bItem, pos, 0f, null, town.Owner);
                        taken++;
                    }
                }
                if (taken == 0) continue;
                RefreshCharacterEquipment(cold);
                Log($"{town.Name}: looted {taken} item(s) from {cold.Name}{(medical.Dead ? " (dead)" : "")}");
                _dirty = true;
            }
        }
    }

    /// <summary>
    /// Drops policy marks whose sentence is gone (the prisoner died, was freed or enslaved), and the enslaved-at hours of slaves no longer held.
    /// </summary>
    void PrunePolicySentences()
    {
        if (_policySentences.Count > 0) _policySentences.RemoveWhere(id => !_sentences.ContainsKey(id));
        if (_enslavedAt.Count > 0)
            foreach (ulong id in _enslavedAt.Keys.Where(id => !_slaves.ContainsKey(id)).ToList()) _enslavedAt.Remove(id);
    }

    /// <summary>
    /// The sentence the town's policies give a caged prisoner, or <see cref="Sentence.None"/> for none: a runaway slave's rule, then the fate of
    /// their race or faction, then (with no steward, for prisoners nobody sentenced) the no-steward sentence.
    /// </summary>
    Sentence PolicySentence(TownState state, CharacterCold cold, bool runaway, bool stewardSentenced)
    {
        if (runaway) return state.Runaways == RunawayRule.Execute ? Sentence.Execute : Sentence.None;
        switch (FateOf(state, cold))
        {
            case DownedFate.Recruit: return Sentence.Recruit;
            case DownedFate.Enslave: return Sentence.Enslave;
            case DownedFate.Execute: return Sentence.Execute;
        }
        if (state.RecruitPrisoners && !stewardSentenced && !IsSettlerBlocked(state, cold)) return Sentence.Recruit;
        if (stewardSentenced || HasSteward(state)) return Sentence.None;
        if (state.NoStewardSentence == Sentence.Recruit)
            return !IsSettlerBlocked(state, cold) ? Sentence.Recruit : Sentence.None;
        return state.NoStewardSentence is Sentence.Free or Sentence.Enslave or Sentence.Execute ? state.NoStewardSentence : Sentence.None;
    }

    /// <summary>
    /// Whether the town has someone to sentence its prisoners: an appointed steward, or a townsperson whose custom job carries the steward's
    /// duties (as <see cref="StepStewards"/> picks one).
    /// </summary>
    bool HasSteward(TownState state)
    {
        if (state.Steward != 0) return true;
        foreach (var (cid, _) in _customJobHolders)
            if (_residents.TryGetValue(cid, out var r) && r.Town == state.Key && HasCustomDuty(cid, CustomDutyKind.StewardDuties)) return true;
        return false;
    }

    /// <summary>
    /// Every second: for each prisoner in a town's cages whom the player has not sentenced, applies the sentence the town's policies call for (it
    /// replaces the steward's), drops a policy sentence the policies no longer give, lets runaways go under the Let go rule, and lets prisoners go
    /// under a Let go no-steward sentence.
    /// </summary>
    void StepPrisonerPolicies(World world)
    {
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) continue;
            if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } site || cold.Faction == site.Owner || !CageAllowed(world, cageId)) continue;
            int number = TownOf(world, site);
            if (number <= 0 || world.Buildings.FindTown(number) is not { } town || town.Owner != site.Owner || !IsFiefdom(world, town)
                || KeyOf(town) is not { } key) continue;
            var state = TownOf(key);
            var cid = table.IdOf(s);
            ulong lid = world.LastingIds.GetOrGive(cid).Value;
            bool runaway = _slaves.ContainsKey(lid) && cold.SlaveState == 2;
            if (cold.SlaveState == 1 && cold.SlaveOwner == town.Owner && !runaway) continue;   // the town's own slaves resting in their cages

            bool marked = _sentences.TryGetValue(lid, out var mark);
            if (marked && mark.ByPlayer) continue;

            if (runaway && state.Runaways == RunawayRule.LetGo)
            {
                ApplyFreeSlave(world, new FreeTownSlave(town.Number, cid) { Tick = world.Tick });
                state.Tell(world.GameHours, $"runaway {cold.Name} was let go");
                _dirty = true;
                continue;
            }

            bool byPolicy = _policySentences.Contains(lid);
            var want = PolicySentence(state, cold, runaway, marked && !byPolicy);
            if (want == Sentence.None)
            {
                if (byPolicy)
                {
                    _sentences.Remove(lid);
                    _policySentences.Remove(lid);
                    _dirty = true;
                }
                continue;
            }
            if (marked && mark.Sentence == want) continue;

            if (want == Sentence.Free)
            {
                if (ReleasePrisonerWithSafePassage(world, town, state, cid))
                {
                    _sentences.Remove(lid);
                    _policySentences.Remove(lid);
                    state.Tell(world.GameHours, $"{cold.Name} was let go (no steward to judge them)");
                    EmitTownEvent(world, FiefdomTownEventKind.PrisonerReleased, state.Key, town.Name, targetLastingId: lid);
                    _dirty = true;
                }
                continue;
            }

            _sentences[lid] = new SentenceMark(want, ByPlayer: false);
            _policySentences.Add(lid);
            state.Tell(world.GameHours, want switch
            {
                Sentence.Execute => $"{cold.Name} is sentenced to death",
                Sentence.Recruit => $"{cold.Name} is marked for recruitment",
                _ => $"{cold.Name} is sentenced to slavery",
            });
            EmitTownEvent(world, FiefdomTownEventKind.PrisonerSentenced, state.Key, town.Name, targetLastingId: lid, detail: SentenceWord(want));
            Log($"{town.Name}: policy sentenced {cold.Name}: {want}{(runaway ? " (runaway)" : "")}");
            _dirty = true;
        }
    }

    /// <summary>
    /// Every second: notes when each of the towns' slaves was first seen enslaved, and frees those who have served the town's days (a runaway
    /// does not go free).
    /// </summary>
    void StepSlaveService(World world)
    {
        if (_slaves.Count == 0) return;
        var table = world.Characters;
        foreach (var (id, rec) in _slaves.ToList())
        {
            if (_towns.TryGetValue(rec.Town, out var townState) && townState.Runaways == RunawayRule.LetGo)
            {
                var rc = world.LastingIds.Find(new LastingId(id));
                if (!rc.IsNone && table.TryResolveNext(rc, out int rs) && table.Cold(rs) is { SlaveState: 2 } runner
                    && FindTown(world, rec.Town) is { } rt)
                {
                    string runnerName = runner.Name;
                    ApplyFreeSlave(world, new FreeTownSlave(rt.Number, rc) { Tick = world.Tick });
                    townState.Tell(world.GameHours, $"runaway {runnerName} was let go");
                    _dirty = true;
                    continue;
                }
            }
            if (!_enslavedAt.TryGetValue(id, out double since))
            {
                _enslavedAt[id] = world.GameHours;
                _dirty = true;
                continue;
            }
            if (!_towns.TryGetValue(rec.Town, out var state) || state.FreeAfterDays <= 0) continue;
            if (world.GameHours - since < state.FreeAfterDays * 24.0) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { SlaveState: 1 } cold) continue;
            if (FindTown(world, rec.Town) is not { } town) continue;
            string name = cold.Name;
            ApplyFreeSlave(world, new FreeTownSlave(town.Number, c) { Tick = world.Tick }, grantExitAmnesty: false);
            bool stays = KeepFreedSlave(world, town, state, c);
            if (!stays && table.TryResolveNext(c, out int afterSlot) && table.Cold(afterSlot) is { } afterCold)
                GrantReleaseAmnesty(world, town, state, c, afterSlot, afterCold);
            state.Tell(world.GameHours, stays, $"{name} served {state.FreeAfterDays} days, was set free and stayed on as a resident", $"{name} served {state.FreeAfterDays} days and was set free");
            Log($"{town.Name}: slave {name} freed after {state.FreeAfterDays} days of service{(stays ? ", stayed as a resident" : ", left")}");
            _enslavedAt.Remove(id);
            _dirty = true;
        }
    }

    /// <summary>
    /// A slave freed after their service stays on as a resident when the town has room and a free bed for them (any home for a robot), their own
    /// faction is neither hostile to the player nor at war with them, and their race is not kept out; otherwise they go their own way. False
    /// when they leave.
    /// </summary>
    bool KeepFreedSlave(World world, PlayerTown town, TownState state, CharacterId id)
    {
        var table = world.Characters;
        if (_aggro is null || _population is null || !table.TryResolveNext(id, out int slot)
            || table.Cold(slot) is not { Medical: { Dead: false }, IsImprisoned: false, SlaveState: 0 } cold) return false;
        int player = town.Owner, faction = cold.Faction;
        if (faction >= 0 && (_aggro.Relations.IsHostile(faction, player) || _aggro.Relations.AtWar(faction, player))) return false;
        if (IsSettlerBlocked(state, cold)) return false;
        if (ResidentsOf(state.Key) >= state.Cap) return false;
        bool robot = IsRobot(cold);
        Home? home = null;
        Squad? homeSquad;
        if (robot)
        {
            homeSquad = RobotHomeSquad(world, town, state.Key);
        }
        else
        {
            var homes = Homes(world, town);
            home = homes.FirstOrDefault(h => h.Free > 0);
            homeSquad = home is null ? null : HomeSquad(world, town, home);
        }
        if (homeSquad is null) return false;
        var usedNames = CollectUsedCharacterNames(world, [id]);
        StopWalk(world, slot);
        if (!MpBridge.JoinPlayerSquad(world, _population, _data, id, homeSquad)) return false;
        GiveOwnName(world, id, cold, faction, usedNames);
        CapSettlerCombatStats(world, id, cold, state);
        ApplyGenerousWageSkills(world, state, id, cold);
        ulong lid = world.LastingIds.GetOrGive(id).Value;
        _residents[lid] = new Resident(state.Key, robot ? "" : home!.Site.Id, world.GameHours, cold.Name);
        RebuildBedFilter();
        _dirty = true;
        EmitTownEvent(world, FiefdomTownEventKind.SettlerAdmitted, state.Key, town.Name, actorLastingId: lid, detail: cold.Name);
        return true;
    }

    /// <summary>
    /// Every second: gives each condemned person no executioner has yet (caged prisoners sentenced to death, and the downed whose fate is
    /// execution once their town's fight is over) to the nearest free guard of the town on duty.
    /// </summary>
    void AssignExecutions(World world)
    {
        var table = world.Characters;
        var targeted = new HashSet<CharacterId>();
        foreach (var j in _executions.Values) targeted.Add(j.Target);
        if (_executionRetry.Count > 0)
            foreach (var (cid, until) in _executionRetry.ToList())
            {
                if (until <= world.Tick) _executionRetry.Remove(cid);
                else targeted.Add(cid);
            }

        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town)) continue;
            bool quiet = !_mustered.ContainsKey(state.Key)
                && !(_lastFight.TryGetValue(state.Key, out long last) && world.Tick - last < FightOverTicks);
            bool fates = (state.RaceFates.Count > 0 || state.FactionFates.Count > 0) && AutoCagingAllowed(state);
            var centre = Centre(town);
            float reach = town.Radius + CaptiveReach, reach2 = reach * reach;
            List<(CharacterId Id, Vector3 Pos, string Name, bool Caged)>? condemned = null;

            for (int s = 0; s < table.HighWater; s++)
            {
                if (!table.Next[s].Alive || table.Cold(s) is not { Medical: { Dead: false } medical } cold || cold.Faction == town.Owner) continue;
                var id = table.IdOf(s);
                if (targeted.Contains(id)) continue;
                var pos = table.Next[s].Position;
                if (ReachGivenUp(id, pos)) continue;
                if (cold.IsImprisoned)
                {
                    if (cold.LastingId.IsNone || !_sentences.TryGetValue(cold.LastingId.Value, out var mark) || mark.Sentence != Sentence.Execute) continue;
                    if (cold.InWhat is not { } cageId || CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } site || TownOf(world, site) != town.Number
                        || site.Owner != town.Owner || !CageAllowed(world, cageId)) continue;
                    (condemned ??= []).Add((id, pos, cold.Name, true));
                    continue;
                }
                if (!fates || !quiet || !medical.Incapacitated || !cold.CarriedBy.IsNone || SquadRegistry.IsAnimal(cold)) continue;
                if (Vector2.DistanceSquared(new(pos.X, pos.Z), centre) > reach2) continue;
                if (cold.SlaveState != 0 && cold.SlaveOwner == town.Owner) continue;
                if (!ExecutedWhenDown(state, cold) || CaptiveClaimed(id) || IsClaimedByOtherJailor(id)) continue;
                (condemned ??= []).Add((id, pos, cold.Name, false));
            }
            if (condemned is null) continue;

            var guards = FreeExecutioners(world, town, state);
            foreach (var who in condemned)
            {
                if (guards.Count == 0) break;
                int best = 0;
                for (int i = 1; i < guards.Count; i++)
                    if (Vector3.DistanceSquared(guards[i].Pos, who.Pos) < Vector3.DistanceSquared(guards[best].Pos, who.Pos)) best = i;
                var g = guards[best];
                guards.RemoveAt(best);
                targeted.Add(who.Id);
                StartExecution(world, town, state, g.Id, g.C, g.Slot, who.Id, who.Name, who.Caged, Vector3.Distance(g.Pos, who.Pos));
            }
        }
    }

    /// <summary>
    /// The town's guards free to carry out an execution: on shift, awake, unhurt, paid, not fighting, in town, and on no other errand.
    /// </summary>
    List<(ulong Id, CharacterId C, int Slot, Vector3 Pos)> FreeExecutioners(World world, PlayerTown town, TownState state)
    {
        var table = world.Characters;
        var list = new List<(ulong, CharacterId, int, Vector3)>();
        foreach (var (id, resident) in _residents)
        {
            if (resident.Town != state.Key || !IsGuardOrCustomGuard(id) || _executions.ContainsKey(id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { InCombat: false, Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != town.Owner || !cold.Carrying.IsNone) continue;
            if (_captiveJobs.ContainsKey(id) || _corpseJobs.ContainsKey(id) || _treating.ContainsKey(id) || _kitTrips.ContainsKey(id)
                || _bedHealing.ContainsKey(id) || _hunts.ContainsKey(c) || IsInPrisonerConvoy(id)) continue;
            if (_pay.TryGetValue(id, out var pay) && pay.Unpaid > 0) continue;
            bool onShift = ResidentOnShiftNow(world, id, state.Key);
            if (table.Next[slot].Task == (byte)CharacterTask.Sleep || !onShift) continue;
            var at = table.Next[slot].Position;
            if (!InTown(at, town)) continue;
            list.Add((id, c, slot, at));
        }
        return list;
    }

    /// <summary>
    /// Hands an execution to a guard: first to any mod that carries executions out its own way (in hook id order), else to Fiefdom's own walk
    /// and chop.
    /// </summary>
    void StartExecution(World world, PlayerTown town, TownState state, ulong guardId, CharacterId gc, int slot, CharacterId target, string name,
        bool caged, float distance)
    {
        var job = new ExecutionJob
        {
            Town = state.Key, Target = target, TargetLasting = world.LastingIds.GetOrGive(target).Value, TargetName = name, Caged = caged,
            WalkLimit = world.Tick + WalkTicks(distance),
        };
        foreach (var (hookId, hook) in FiefdomApi.ExecutionHooks)
        {
            if (_brokenExecutions.Contains(hookId)) continue;
            bool taken;
            try { taken = hook.CarryOut(world, state.Key, gc, target, caged); }
            catch (Exception ex)
            {
                if (_brokenExecutions.Add(hookId)) Log($"execution hook {hookId} threw and is switched off for this world: {ex.Message}");
                continue;
            }
            if (!taken) continue;
            job.HookId = hookId;
            job.HookUntil = world.Tick + ExecutionHookGraceTicks;
            break;
        }
        _executions[guardId] = job;
        var cold = world.Characters.Cold(slot)!;
        Log($"{town.Name}: {cold.Name} sent to execute {name}{(caged ? " in the cage" : "")}{(job.HookId is { } h ? $" (carried out by {h})" : "")}");
        if (job.HookId is not null) return;
        GiveExecutionJob(world, slot, cold);
    }

    /// <summary>
    /// Execution hooks that threw in this world (left out for the rest of it).
    /// </summary>
    readonly HashSet<string> _brokenExecutions = new(StringComparer.Ordinal);

    /// <summary>
    /// Gives the guard the execution job and asks the decision step to run it.
    /// </summary>
    static void GiveExecutionJob(World world, int slot, CharacterCold cold)
    {
        if (!cold.Jobs.Any(j => j.Type == (TaskType)ExecutionRow))
        {
            cold.Jobs.Insert(0, new PermaJob((TaskType)ExecutionRow, ""));
            cold.Orders |= CharacterOrders.Jobs;
        }
        DecisionSystem.Request(world, slot);
    }

    /// <summary>
    /// Ends an execution: clears the chop, takes the job off the guard and asks the decision step for what comes next.
    /// </summary>
    void EndExecution(World world, ulong guardId)
    {
        _executions.Remove(guardId);
        var c = world.LastingIds.Find(new LastingId(guardId));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;
        if (cold.ActionClip == ChopClip) cold.ActionClip = null;
        DropRow(world, slot, cold, ExecutionRow, TaskEnd.Done);
        DecisionSystem.Request(world, slot);
    }

    /// <summary>
    /// Every tick while executions run: ends those whose condemned died, woke, left or were taken, or whose guard can no longer do it; falls back
    /// from a mod that took one and left the condemned alive too long; swings the chop of guards standing at the condemned.
    /// </summary>
    void StepExecutions(World world)
    {
        var table = world.Characters;
        foreach (var (guardId, job) in _executions.ToList())
        {
            var gc = world.LastingIds.Find(new LastingId(guardId));
            bool targetThere = table.TryResolveNext(job.Target, out int ts) && table.Next[ts].Alive && table.Cold(ts) is { } tcold;
            var target = targetThere ? table.Cold(ts) : null;
            if (target is null || target.Medical is { Dead: true })
            {
                if (_towns.TryGetValue(job.Town, out var st))
                {
                    string by = gc.IsNone ? "" : table.TryResolveNext(gc, out int gs0) && table.Cold(gs0) is { } g0 ? $"{g0.Name} " : "";
                    st.Tell(world.GameHours, $"{by}executed {job.TargetName}");
                }
                Log($"{TownName(world, job.Town)}: {job.TargetName} executed");
                EndExecution(world, guardId);
                _dirty = true;
                continue;
            }
            bool stillCondemned = job.Caged
                ? target.IsImprisoned && !target.LastingId.IsNone && _sentences.TryGetValue(target.LastingId.Value, out var m) && m.Sentence == Sentence.Execute
                : !target.IsImprisoned && target.Medical is { Incapacitated: true } && target.CarriedBy.IsNone
                  && _towns.TryGetValue(job.Town, out var ts2) && ExecutedWhenDown(ts2, target);
            if (!stillCondemned)
            {
                Log($"{TownName(world, job.Town)}: execution of {job.TargetName} called off (no longer condemned, awake, carried or moved)");
                EndExecution(world, guardId);
                continue;
            }

            if (job.HookId is not null)
            {
                if (world.Tick < job.HookUntil) continue;
                Log($"{TownName(world, job.Town)}: {job.HookId} left {job.TargetName} alive; Fiefdom's executioner takes over");
                job.HookId = null;
                job.WalkLimit = world.Tick + WalkTicks(200);
                if (!gc.IsNone && table.TryResolveNext(gc, out int hs) && table.Cold(hs) is { } hc) GiveExecutionJob(world, hs, hc);
                continue;
            }

            if (gc.IsNone || !table.TryResolveNext(gc, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.InCombat
                || _mustered.ContainsKey(job.Town) || _hunts.ContainsKey(gc))
            {
                Log($"{TownName(world, job.Town)}: execution of {job.TargetName} stopped (executioner gone, down, fighting or called away)");
                EndExecution(world, guardId);
                continue;
            }

            var here = table.Next[slot].Position;
            var there = table.Next[ts].Position;
            bool near = Vector2.DistanceSquared(new(here.X, here.Z), new(there.X, there.Z)) <= ExecuteReach * ExecuteReach;
            if (!job.Chopping)
            {
                if (near && cold.Running is { Row: (TaskType)ExecutionRow })
                {
                    job.Chopping = true;
                    job.ChopStart = world.Tick - job.Blows * ChopTicks;
                    job.Stand = here;
                    StartChop(world, slot, cold);
                }
                else if (world.Tick > job.WalkLimit)
                {
                    Log($"{TownName(world, job.Town)}: {cold.Name} could not reach {job.TargetName} to execute them; will try again in a minute");
                    NoteReachFailure(world.Tick, job.Target, there, TownName(world, job.Town), job.TargetName);
                    _executionRetry[job.Target] = world.Tick + ExecutionRetryTicks;
                    EndExecution(world, guardId);
                }
                continue;
            }

            if (!near || cold.Running is not { Row: (TaskType)ExecutionRow })
            {
                Log($"{TownName(world, job.Town)}: {cold.Name} stopped chopping {job.TargetName} (near {near}, running {cold.Running?.Row}, task {(CharacterTask)table.Next[slot].Task})");
                job.Chopping = false;
                job.WalkLimit = world.Tick + WalkTicks(100);
                if (cold.ActionClip == ChopClip) cold.ActionClip = null;
                DecisionSystem.Request(world, slot);
                continue;
            }

            // The chop plays with root motion; hold the executioner where the swinging began, facing the condemned.
            ref var n = ref table.Next[slot];
            n.Position = job.Stand;
            var to = there - here;
            if (to.X * to.X + to.Z * to.Z > 1e-4f) n.Yaw = StrictMathF.Atan2(to.X, to.Z);
            if (cold.ActionClip != ChopClip) cold.ActionClip = ChopClip;

            if (world.Tick - job.ChopStart < (long)((job.Blows + ChopBlowAt) * ChopTicks)) continue;
            job.Blows++;
            bool died = _combat is not null && _combat.Execute(world, slot, ts, job.Blows);
            _combat?.Deeds?.Blow(world, slot, ts, down: true, dead: died);
            if (!died && job.Blows >= MaxExecutionBlows)
            {
                Log($"{TownName(world, job.Town)}: {cold.Name} gave up executing {job.TargetName} after {job.Blows} blows");
                _executionRetry[job.Target] = world.Tick + ExecutionRetryTicks;
                EndExecution(world, guardId);
            }
        }
    }

    /// <summary>
    /// Starts the chop: the guard stands still under the execution job with the prison executioners' clip.
    /// </summary>
    static void StartChop(World world, int slot, CharacterCold cold)
    {
        int k = cold.Jobs.FindIndex(j => j.Type == (TaskType)ExecutionRow);
        if (k < 0) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)ExecutionRow, TaskSource.Job) { Job = k, Mode = (byte)SpeedMode.Walk });
        MovementSystem.Stop(world.Characters, slot);
        cold.ActionClip = ChopClip;
    }

    /// <summary>
    /// Starts the guard's walk to the condemned under the execution job, or the chop when already beside them.
    /// </summary>
    void StartExecutionWalk(World world, int slot, int k)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { LastingId.IsNone: false } cold || !_executions.TryGetValue(cold.LastingId.Value, out var job)
            || !table.TryResolveNext(job.Target, out int ts)) return;
        var there = table.Next[ts].Position;
        var here = table.Next[slot].Position;
        if (Vector2.DistanceSquared(new(here.X, here.Z), new(there.X, there.Z)) <= ExecuteReach * ExecuteReach)
        {
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)ExecutionRow, TaskSource.Job) { Job = k, Mode = (byte)SpeedMode.Walk });
            return;
        }
        // Stop a little short, on the side the guard comes from, so the guard does not walk onto the body (or into the cage).
        var dir = here - there;
        dir.Y = 0;
        float len = dir.Length();
        var stand = len > 1e-3f ? there + dir / len * (job.Caged ? 9f : 7f) : there;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)ExecutionRow, TaskSource.Job)
        {
            Job = k, Point = stand, Mode = (byte)SpeedMode.Walk,
        });
    }

    /// <summary>
    /// The guard's execution job for the decision step: it runs while the guard has an execution of Fiefdom's own to carry out.
    /// </summary>
    sealed class ExecutionJobSource(FiefdomSystem owner) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int k)
        {
            if (world.Characters.Cold(slot) is not { LastingId.IsNone: false, Medical.Incapacitated: false } cold) return DecisionCheck.No("unavailable");
            if (!owner._executions.TryGetValue(cold.LastingId.Value, out var job) || job.HookId is not null) return DecisionCheck.No("no execution");
            if (cold.Running is { Row: (TaskType)ExecutionRow, Source: TaskSource.Job } run && run.Job == k) return DecisionCheck.Runs;
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int k) => owner.StartExecutionWalk(world, slot, k);
    }

    /// <summary>
    /// Writes the policy sentences and the slaves' enslaved-at hours (format 36).
    /// </summary>
    void WritePolicies(BinaryWriter w)
    {
        w.Write(_policySentences.Count);
        foreach (ulong id in _policySentences) w.Write(id);
        w.Write(_enslavedAt.Count);
        foreach (var (id, at) in _enslavedAt)
        {
            w.Write(id);
            w.Write(at);
        }
    }

    /// <summary>
    /// Reads what <see cref="WritePolicies"/> wrote.
    /// </summary>
    void ReadPolicies(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--) _policySentences.Add(r.ReadUInt64());
        for (int n = r.ReadInt32(); n > 0; n--) _enslavedAt[r.ReadUInt64()] = r.ReadDouble();
    }

    /// <summary>
    /// Adds the policy sentences and enslaved-at hours to the state hash.
    /// </summary>
    void HashPolicies(ref StateHasher hasher)
    {
        hasher.Add(_policySentences.Count + 900);
        foreach (ulong id in _policySentences) hasher.Add((long)id);
        foreach (var (id, at) in _enslavedAt)
        {
            hasher.Add((long)id);
            hasher.Add((long)(at * 1000));
        }
    }

    #endregion
}
