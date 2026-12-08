using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Kidnap;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Turns a town's enslaving policy on or off (when on, jailors shackle and enslave non-player prisoners held in the town's cages and put them
/// to work on open town machines by day).
/// </summary>
public sealed record SetEnslavePolicy(int Town, bool On) : SettlerCommand;

/// <summary>
/// Frees an enslaved town worker: breaks their shackles, clears their slave state, releases them from their cage if caged, and removes them from
/// Fiefdom's slave roster.
/// </summary>
public sealed record FreeTownSlave(int Town, CharacterId Character) : SettlerCommand;

/// <summary>
/// For testing: spawns a non-player prisoner into a free player-owned cage in <paramref name="Town"/>.
/// </summary>
public sealed record SpawnTestPrisoner(int Town) : SettlerCommand;

public sealed partial class FiefdomSystem
{
    #region Jailors, enslaving policy, and slave labor

    /// <summary>
    /// Fiefdom's claimed job row for town jailors (caging downed hostiles and escaped slaves, enslaving caged prisoners, releasing slaves to
    /// work by day, and feeding hungry prisoners and slaves). Permanent: never renumber.
    /// </summary>
    public const int JailorRow = 7316;

    /// <summary>
    /// Fiefdom's claimed job row for an enslaved town worker walking back into their cage at night or when off work. Permanent: never renumber.
    /// </summary>
    public const int SlaveCageRow = 7318;

    /// <summary>
    /// The jailors' Work tab line key prefix.
    /// </summary>
    public const string JailorLine = "jailors|";

    /// <summary>
    /// How many ticks (10 game seconds) an enslaved worker may remain outside their cage with zero conscious jailors on duty before making a
    /// break for it.
    /// </summary>
    const long UnwatchedEscapeTicks = 300;

    /// <summary>
    /// The jailors, by lasting id, with their town's key (saved in format 18).
    /// </summary>
    readonly SortedDictionary<ulong, string> _jailors = [];

    /// <summary>
    /// One enslaved town worker: their town key, display name, home cage building id, and assigned machine building id (empty when not assigned).
    /// </summary>
    sealed class SlaveRecord
    {
        public string Town = "";
        public string Name = "";
        public string CageId = "";
        public string WorkSite = "";
    }

    /// <summary>
    /// Enslaved non-player workers belonging to Fiefdom towns, by lasting id (saved in format 20).
    /// </summary>
    readonly SortedDictionary<ulong, SlaveRecord> _slaves = [];

    /// <summary>
    /// Tick when an out-of-cage slave was first noticed with no conscious jailor on duty (not saved).
    /// </summary>
    readonly Dictionary<ulong, long> _slaveUnwatchedSince = [];

    /// <summary>
    /// Active jailor errand (not saved: replanned on load).
    /// </summary>
    sealed class JailorRound
    {
        public JailorTask Task;
        public CharacterId Target;
        public string? CageId;
        public string? FoodBox;
        public bool Walking;
        public bool CagingSent;
        public long WalkStarted;
        public long WalkLimit;
    }

    enum JailorTask : byte
    {
        None,
        CageHostile,
        EnslavePrisoner,
        ReleaseSlaveToWork,
        FeedPrisoner,
    }

    readonly Dictionary<ulong, JailorRound> _jailorRounds = [];

    /// <summary>
    /// Counts complete player-owned prisoner cages inside <paramref name="town"/>.
    /// </summary>
    int TownCageCount(World world, int town)
    {
        int count = 0;
        foreach (var site in world.Buildings.All)
        {
            if (!site.Complete || site.Owner != world.Player.Faction || TownOf(world, site) != town) continue;
            if (world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage }) count++;
        }
        return count;
    }

    /// <summary>
    /// How many jailors a town may have: one for every four cages, at least one when the town has any cages (0 with no cages).
    /// </summary>
    int JailorPlaces(World world, int town)
    {
        int cages = TownCageCount(world, town);
        return cages == 0 ? 0 : Math.Max(1, (cages + 3) / 4);
    }

    /// <summary>
    /// Applies a jailor, enslaving-policy, or slave command; false when it is not one.
    /// </summary>
    bool ApplyJailors(World world, SettlerCommand command)
    {
        switch (command)
        {
            case SetEnslavePolicy policy:
                if (world.Buildings.FindTown(policy.Town) is not { } pt || !IsFiefdom(world, pt) || KeyOf(pt) is not { } pkey) return true;
                var st = TownOf(pkey);
                if (st.EnslavePrisoners != policy.On) ForgetStewardSentences(world, pt.Number);
                st.EnslavePrisoners = policy.On;
                st.Tell(world.GameHours, policy.On
                    ? "town policy: slavery allowed; jailors enslave prisoners sentenced to it and put slaves to work by day"
                    : "town policy: no slavery; jailors enslave no one and send no slaves out to work");
                Log($"{pt.Name}: enslave prisoners policy {(policy.On ? "ON" : "OFF")}");
                _dirty = true;
                return true;

            case FreeTownSlave free:
                ApplyFreeSlave(world, free);
                return true;

            case SpawnTestPrisoner spawn:
                ApplySpawnTestPrisoner(world, spawn);
                return true;

            case AddWorker add when add.Line.StartsWith(JailorLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? IdleResidents(world, key).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || IsGuard(id)) return true;
                int cap = JailorPlaces(world, town.Number);
                if (cap <= 0 || _jailors.Count(j => j.Value == key) >= cap) return true;
                ClearOtherRoles(world, id);
                _jailors[id] = key;
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a town jailor");
                Log($"{town.Name}: {_residents[id].Name} is a jailor");
                _dirty = true;
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(JailorLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                var last = _jailors.Where(j => j.Value == rkey).Select(j => j.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopJailor(world, last);
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character) is var cid and not 0 && _jailors.ContainsKey(cid):
                StopJailor(world, cid);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Frees an enslaved town worker: releases them from their cage if caged, clears slave work jobs, breaks their shackles, and removes them
    /// from Fiefdom's slave roster.
    /// </summary>
    void ApplyFreeSlave(World world, FreeTownSlave cmd)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(cmd.Character, out int slot) || table.Cold(slot) is not { } cold) return;
        ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;

        bool tracked = lid != 0 && _slaves.ContainsKey(lid);
        bool ownedByPlayer = cold.SlaveState != 0 && cold.SlaveOwner == world.Player.Faction;
        if (!tracked && !ownedByPlayer) return;

        string? townKey = null;
        if (tracked && _slaves.Remove(lid, out var rec))
        {
            townKey = rec.Town;
            _slaveUnwatchedSince.Remove(lid);
        }
        else if (world.Buildings.FindTown(cmd.Town) is { } ft && KeyOf(ft) is { } fk)
        {
            townKey = fk;
        }

        ClearSlaveJobs(world, slot, cold);
        if (cold.IsImprisoned && cold.InWhat is { } cageId
            && world.Buildings.Find(cageId) is { } cageSite && cageSite.Owner == world.Player.Faction)
            world.Fixtures.Release(world, cmd.Character, world.Player.Faction, jailer: true);
        if (ownedByPlayer)
            FixtureRegistry.FreeSlave(world, slot, cold);

        if (townKey is not null)
        {
            TownOf(townKey).Tell(world.GameHours, $"{cold.Name} was freed from slavery");
            Log($"{FindTown(world, townKey)?.Name ?? townKey}: freed slave {cold.Name}");
        }
        _dirty = true;
    }

    /// <summary>
    /// For testing: puts a live non-player humanoid into a free player-owned cage in the town so the full slavery loop can be tested headlessly.
    /// </summary>
    void ApplySpawnTestPrisoner(World world, SpawnTestPrisoner cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town)) return;
        var cage = FreeTownCage(world, town.Number);
        if (cage is null) { Log($"{town.Name}: no free cage to spawn test prisoner"); return; }

        // Prefer a live, healthy, unheld non-player humanoid already in the world (instant and deterministic).
        var table = world.Characters;
        CharacterId cid = CharacterId.None;
        int bestSlot = -1;
        float bestD2 = float.MaxValue;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: false, InSomething: HeldState.None, Medical: { Dead: false, Incapacitated: false, Blood: > 50 } } c) continue;
            if (!c.CarriedBy.IsNone || !c.Carrying.IsNone) continue;
            if (SquadRegistry.IsAnimal(c) || c.SlaveOwner == world.Player.Faction) continue;
            float d2 = Vector3.DistanceSquared(table.Next[s].Position, cage.Position);
            if (d2 < bestD2) { bestD2 = d2; bestSlot = s; cid = table.IdOf(s); }
        }

        if (cid.IsNone || bestSlot < 0 || table.Cold(bestSlot) is not { } cold)
        {
            Log($"{town.Name}: no live non-player humanoid available to cage for testing");
            return;
        }
        world.LastingIds.GetOrGive(cid);
        if (!world.Fixtures.Imprison(world, cid, cage, prisonTime: 100f))
        {
            Log($"{town.Name}: failed to imprison test prisoner {cold.Name} in cage {cage.Id}");
            return;
        }
        cold.Medical!.Hunger = 2.6f;
        Log($"{town.Name}: placed test prisoner {cold.Name} into cage {cage.Id} (testing)");
        _dirty = true;
    }

    /// <summary>
    /// Takes a resident off the jailors and removes Fiefdom's jailor job.
    /// </summary>
    void StopJailor(World world, ulong id)
    {
        if (!_jailors.Remove(id, out string? key)) return;
        _jailorRounds.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            HandInJobUniform(world, cold, key, JailorTitleKey);
            if (cold.Running is { Row: (TaskType)JailorRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                if (cold.Jobs[i].Type == (TaskType)JailorRow) cold.Jobs.RemoveAt(i);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a jailor");
        _dirty = true;
    }

    /// <summary>
    /// Pays jailors two shifts' wages at a day change, as porters are paid.
    /// </summary>
    void PayJailors(World world)
    {
        if (_slaves.Count > 0)
        {
            var kept = world.LastingIds.KeptIds();
            foreach (ulong sid in _slaves.Keys.ToList())
                if (!kept.Contains(new LastingId(sid))) { _slaves.Remove(sid); _slaveUnwatchedSince.Remove(sid); _dirty = true; }
        }
        int wage = FiefdomSettings.Current.WagePerShift * 2;
        var table = world.Characters;
        foreach (var (id, key) in _jailors.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _jailors.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } squad) continue;

            var pay = PayOf(id);
            if (!TryPayRoleWage(world, id, key, wage, pay, squad, out _, out bool shouldLeave))
            {
                if (shouldLeave)
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} left the town: unpaid {pay.Unpaid} day{(pay.Unpaid == 1 ? "" : "s")} running");
                    StopJailor(world, id);
                    _pay.Remove(id);
                    Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
                }
                else if (StoppedUnpaid(id, pay.Unpaid))
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
                }
            }
        }
    }

    /// <summary>
    /// Returns the squad id of a conscious, active jailor in <paramref name="townKey"/>, or -1 when none is on duty.
    /// </summary>
    int ActiveJailorSquad(World world, string townKey)
    {
        var table = world.Characters;
        foreach (var (jid, jkey) in _jailors)
        {
            if (jkey != townKey) continue;
            var jc = world.LastingIds.Find(new LastingId(jid));
            if (jc.IsNone || !table.TryResolveNext(jc, out int jslot) || table.Cold(jslot) is not { } jcold) continue;
            if (jcold.Medical is { Dead: true } or { Incapacitated: true } || jcold.IsImprisoned) continue;
            if (PayOf(jid).Unpaid > 0) continue;
            if (jcold.SquadId >= 0) return jcold.SquadId;
        }
        foreach (var (jid, _) in _customJobHolders)
        {
            if (!_residents.TryGetValue(jid, out var jr) || jr.Town != townKey || !HasCustomDuty(jid, CustomDutyKind.Jailor)) continue;
            var jc = world.LastingIds.Find(new LastingId(jid));
            if (jc.IsNone || !table.TryResolveNext(jc, out int jslot) || table.Cold(jslot) is not { } jcold) continue;
            if (jcold.Medical is { Dead: true } or { Incapacitated: true } || jcold.IsImprisoned) continue;
            if (PayOf(jid).Unpaid > 0) continue;
            if (jcold.SquadId >= 0) return jcold.SquadId;
        }
        return -1;
    }

    /// <summary>
    /// Keeps every jailor's job list in step and drives active jailor errands (once a second).
    /// </summary>
    void StepJailors(World world)
    {
        if (world.Tick % 30 != 0) return;
        if (_jailors.Count == 0 && _customJobHolders.Count == 0) return;

        var table = world.Characters;
        foreach (var (id, key) in _jailors.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is not { } town)
            {
                StopJailor(world, id);
                continue;
            }
            StepOneJailor(world, table, town, key, id, r, isCustom: false);
        }
        foreach (var (id, _) in _customJobHolders)
        {
            if (!HasCustomDuty(id, CustomDutyKind.Jailor)) continue;
            if (!_residents.TryGetValue(id, out var r) || FindTown(world, r.Town) is not { } town) continue;
            StepOneJailor(world, table, town, r.Town, id, r, isCustom: true);
        }
    }

    void StepOneJailor(World world, CharacterTable table, PlayerTown town, string key, ulong id, Resident r, bool isCustom)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) return;

        var pay = PayOf(id);
        bool hungry = TooHungry(cold, pay, r.Name);
        bool on = !hungry && pay.Unpaid == 0 && TownCageCount(world, town.Number) > 0
            && (!isCustom || CustomDutyActive(world, id, CustomDutyKind.Jailor));
        bool hasJob = cold.Jobs.Any(j => j.Type == (TaskType)JailorRow);

        if (on)
        {
            if ((cold.Orders & CharacterOrders.Jobs) == 0)
            {
                cold.Orders |= CharacterOrders.Jobs;
                DecisionSystem.Request(cold);
            }
            if (!hasJob)
            {
                cold.Jobs.Add(new PermaJob((TaskType)JailorRow, ""));
                DecisionSystem.Request(cold);
            }
        }
        else if (!on && hasJob)
        {
            if (cold.Running is { Row: (TaskType)JailorRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                if (cold.Jobs[i].Type == (TaskType)JailorRow) cold.Jobs.RemoveAt(i);
            _jailorRounds.Remove(id);
        }

        if (on)
        {
            if (!_jailorRounds.TryGetValue(id, out var round))
            {
                if (!cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned
                    && !_corpseJobs.ContainsKey(id)
                    && PlanJailorRound(world, town, TownOf(key), id) is { } planned)
                {
                    _jailorRounds[id] = planned;
                    Log($"{town.Name}: jailor {cold.Name} planned {planned.Task}");
                    DecisionSystem.Request(cold);
                }
            }
            else
            {
                bool runningJailor = cold.Running is { Row: (TaskType)JailorRow }
                    || (round.Task == JailorTask.CageHostile && cold.Carrying == round.Target);
                if (runningJailor && !cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned)
                    DriveJailorRound(world, town, TownOf(key), id, c, slot, cold, round);
            }
        }
    }

    /// <summary>
    /// Steps every enslaved town worker (once a second): assigns open town machines by day while jailors are on watch, returns slaves to cages
    /// at night or when off work, and triggers an escape attempt when unwatched outside their cage.
    /// </summary>
    void StepSlaves(World world)
    {
        if (world.Tick % 30 != 0 || _slaves.Count == 0) return;

        var table = world.Characters;
        foreach (var (id, rec) in _slaves.ToList())
        {
            var c = world.LastingIds.Find(new LastingId(id));
            // Off-screen or still spawning back in after a load: keep the record until the platoon loads.
            if (c.IsNone) continue;
            if (!table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (cold.Medical is { Dead: true })
            {
                _slaves.Remove(id);
                _slaveUnwatchedSince.Remove(id);
                _dirty = true;
                continue;
            }

            // Freed, laid low as ex-slave (state >= 3), or taken by another faction: drop from roster.
            if (cold.SlaveState is 0 or >= 3 || cold.SlaveOwner != world.Player.Faction)
            {
                ClearSlaveJobs(world, slot, cold);
                _slaves.Remove(id);
                _slaveUnwatchedSince.Remove(id);
                _dirty = true;
                continue;
            }

            if (FindTown(world, rec.Town) is not { } town || !IsFiefdom(world, town))
            {
                ClearSlaveJobs(world, slot, cold);
                rec.WorkSite = "";
                continue;
            }

            // Already escaped (SlaveState == 2): no longer obeys Fiefdom work jobs until recaptured and re-enslaved.
            if (cold.SlaveState != 1)
            {
                ClearSlaveJobs(world, slot, cold);
                rec.WorkSite = "";
                _slaveUnwatchedSince.Remove(id);
                continue;
            }

            // Caged slave: wait for a jailor to release them during daytime.
            if (cold.IsImprisoned)
            {
                if (cold.InWhat is { Length: > 0 } cageId && rec.CageId != cageId) rec.CageId = cageId;
                ClearSlaveJobs(world, slot, cold);
                rec.WorkSite = "";
                _slaveUnwatchedSince.Remove(id);
                continue;
            }

            // Outside their cage: require a conscious jailor on duty, and keep SlaveMaster pointing at an active jailor squad.
            int jailorSquad = ActiveJailorSquad(world, rec.Town);
            if (jailorSquad < 0)
            {
                if (!_slaveUnwatchedSince.TryGetValue(id, out long since))
                {
                    _slaveUnwatchedSince[id] = world.Tick;
                }
                else if (world.Tick - since >= UnwatchedEscapeTicks && cold.Medical is not { Incapacitated: true } && cold.CarriedBy.IsNone)
                {
                    ClearSlaveJobs(world, slot, cold);
                    rec.WorkSite = "";
                    _slaveUnwatchedSince.Remove(id);
                    FixtureRegistry.TagEscaped(world, cold);
                    TownOf(rec.Town).Tell(world.GameHours, $"{cold.Name} saw no jailor on watch and made a break for it");
                    Log($"{town.Name}: slave {cold.Name} escaped (no jailor on duty)");
                    _dirty = true;
                }
                continue;
            }

            _slaveUnwatchedSince.Remove(id);
            if (cold.SlaveMaster != jailorSquad)
                cold.SlaveMaster = jailorSquad;

            var state = TownOf(rec.Town);
            bool daytime = OnShift(Shift.Day, world.GameHours);
            bool able = cold.Medical is { Incapacitated: false } && cold.CarriedBy.IsNone && cold.Medical.Hunger >= Hungry;
            bool wantWork = state.EnslavePrisoners && daytime && able;

            if (wantWork)
            {
                string? site = KeepOrPickSlaveMachine(world, town.Number, id, rec.WorkSite);
                if (site is not null)
                {
                    if (rec.WorkSite != site)
                    {
                        rec.WorkSite = site;
                        Log($"{town.Name}: slave {cold.Name} assigned to work {world.Buildings.Find(site)?.Name ?? site}");
                        _dirty = true;
                    }
                    EnsureSlaveWorkJob(world, slot, cold, site);
                    continue;
                }
            }

            // Off work (nighttime, policy off, hungry, or no open machine): walk back into a town cage.
            if (rec.WorkSite.Length > 0)
            {
                rec.WorkSite = "";
                _dirty = true;
            }
            DriveSlaveReturnToCage(world, town, id, c, slot, cold, rec);
        }
    }

    /// <summary>
    /// Keeps <paramref name="currentSite"/> when it is still a valid, non-full machine post in <paramref name="town"/>; otherwise picks the first
    /// open <see cref="PostKind.Machine"/> post with a free slot.
    /// </summary>
    string? KeepOrPickSlaveMachine(World world, int town, ulong slaveId, string currentSite)
    {
        var posts = PostsOf(world, town);
        if (currentSite.Length > 0)
        {
            foreach (var post in posts)
            {
                if (post.Kind != PostKind.Machine || post.Site.Id != currentSite) continue;
                if (world.Machines.Find(post.Site.Id) is { Output.Full: true }) break;
                if (SlaveAndResidentCountOn(post, slaveId) < post.Places) return currentSite;
                break;
            }
        }

        string? fallbackFull = null;
        foreach (var post in posts)
        {
            if (post.Kind != PostKind.Machine) continue;
            if (SlaveAndResidentCountOn(post, slaveId) >= post.Places) continue;
            if (world.Machines.Find(post.Site.Id) is { Output.Full: true })
            {
                fallbackFull ??= post.Site.Id;
                continue;
            }
            return post.Site.Id;
        }
        return fallbackFull;
    }

    /// <summary>
    /// Counts daytime residents and other enslaved workers assigned to <paramref name="post"/>.
    /// </summary>
    int SlaveAndResidentCountOn(WorkPost post, ulong exceptSlave)
    {
        int count = HoldersOn(post, Shift.Day);
        foreach (var (sid, srec) in _slaves)
            if (sid != exceptSlave && srec.WorkSite == post.Site.Id) count++;
        return count;
    }

    /// <summary>
    /// Ensures an enslaved worker has <see cref="TaskType.OperateMachinery"/> for <paramref name="siteId"/> and no stale slave-cage job.
    /// </summary>
    static void EnsureSlaveWorkJob(World world, int slot, CharacterCold cold, string siteId)
    {
        bool changed = false;
        if ((cold.Orders & CharacterOrders.Jobs) == 0)
        {
            cold.Orders |= CharacterOrders.Jobs;
            changed = true;
        }

        if (cold.Running is { Row: (TaskType)SlaveCageRow })
            TaskStart.End(world, slot, TaskEnd.Stopped);

        bool hasWork = false;
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
        {
            var j = cold.Jobs[i];
            if (j.Type == (TaskType)SlaveCageRow)
            {
                cold.Jobs.RemoveAt(i);
                changed = true;
            }
            else if (j.Type == TaskType.OperateMachinery)
            {
                if (j.Site == siteId && !hasWork) hasWork = true;
                else { cold.Jobs.RemoveAt(i); changed = true; }
            }
        }

        if (!hasWork)
        {
            cold.Jobs.Add(new PermaJob(TaskType.OperateMachinery, siteId));
            changed = true;
        }

        if (changed) DecisionSystem.Request(cold);
    }

    /// <summary>
    /// Sends an enslaved worker back into their home cage (or any free player-owned cage in town) via <see cref="SlaveCageRow"/>.
    /// </summary>
    void DriveSlaveReturnToCage(World world, PlayerTown town, ulong id, CharacterId c, int slot, CharacterCold cold, SlaveRecord rec)
    {
        var table = world.Characters;
        Fixture? cage = rec.CageId.Length > 0 ? world.Fixtures.Find(rec.CageId) : null;
        if (cage is null || cage.Kind != FixtureKind.Cage || !FixtureRegistry.IsFree(table, cage)
            || world.Buildings.Find(cage.Id) is not { Complete: true } csite || csite.Owner != world.Player.Faction || TownOf(world, csite) != town.Number)
        {
            cage = FreeTownCage(world, town.Number);
            if (cage is not null) rec.CageId = cage.Id;
        }

        if (cage is null)
        {
            ClearSlaveJobs(world, slot, cold);
            return;
        }

        bool changed = false;
        if ((cold.Orders & CharacterOrders.Jobs) == 0)
        {
            cold.Orders |= CharacterOrders.Jobs;
            changed = true;
        }
        bool hasCageJob = false;
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
        {
            var j = cold.Jobs[i];
            if (j.Type == TaskType.OperateMachinery)
            {
                if (cold.Running is { Row: TaskType.OperateMachinery }) TaskStart.End(world, slot, TaskEnd.Stopped);
                cold.Jobs.RemoveAt(i);
                changed = true;
            }
            else if (j.Type == (TaskType)SlaveCageRow)
            {
                if (j.Site == cage.Id && !hasCageJob) hasCageJob = true;
                else { cold.Jobs.RemoveAt(i); changed = true; }
            }
        }
        if (!hasCageJob)
        {
            cold.Jobs.Add(new PermaJob((TaskType)SlaveCageRow, cage.Id));
            changed = true;
        }
        if (changed) DecisionSystem.Request(cold);

        if (cold.Running is not { Row: (TaskType)SlaveCageRow } || cold.InCombat || cold.Medical is { Incapacitated: true } || !cold.CarriedBy.IsNone)
            return;

        var pos = table.Next[slot].Position;
        float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(cage.Position.X, cage.Position.Z));
        if (d <= 25f)
        {
            TaskStart.Stand(table, slot);
            if (world.Fixtures.Imprison(world, c, cage, prisonTime: 100f))
            {
                ClearSlaveJobs(world, slot, cold);
                Log($"{town.Name}: slave {cold.Name} returned to cage {cage.Id}");
                _dirty = true;
            }
            return;
        }

        if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
            WalkForJob(world, slot, cold, (TaskType)SlaveCageRow, cage.Position);
    }

    /// <summary>
    /// Starts a proper <see cref="CharacterTask.GoTo"/> task under the character's existing <paramref name="row"/> job so
    /// <see cref="DecisionSystem"/> keeps the job running while walking.
    /// </summary>
    static void WalkForJob(World world, int slot, CharacterCold cold, TaskType row, Vector3 point)
    {
        int jobIdx = cold.Jobs.FindIndex(j => j.Type == row);
        if (jobIdx < 0) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, row, TaskSource.Job)
        {
            Job = jobIdx,
            Point = point,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    /// <summary>
    /// Removes Fiefdom's slave work and cage-return jobs from <paramref name="cold"/>.
    /// </summary>
    static void ClearSlaveJobs(World world, int slot, CharacterCold cold)
    {
        if (cold.Running is { Row: (TaskType)SlaveCageRow or TaskType.OperateMachinery })
            TaskStart.End(world, slot, TaskEnd.Stopped);
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            if (cold.Jobs[i].Type is (TaskType)SlaveCageRow or TaskType.OperateMachinery)
                cold.Jobs.RemoveAt(i);
    }

    /// <summary>
    /// Finds a free player-owned cage inside <paramref name="town"/>.
    /// </summary>
    Fixture? FreeTownCage(World world, int town)
    {
        var table = world.Characters;
        foreach (var site in world.Buildings.All)
        {
            if (!site.Complete || site.Owner != world.Player.Faction || TownOf(world, site) != town) continue;
            if (world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage } cage && FixtureRegistry.IsFree(table, cage) && !CageClaimedByGuard(site.Id) && !CageGivenUp(site.Id))
                return cage;
        }
        return null;
    }

    /// <summary>
    /// Finds a downed hostile or downed escaped player-owned slave inside <paramref name="town"/> that can be carried into a cage.
    /// </summary>
    CharacterId FindDownedHostile(World world, PlayerTown town, TownState state)
    {
        var centre = Centre(town);
        float r2 = town.Radius * town.Radius;
        var table = world.Characters;
        int playerFaction = world.Player.Faction;
        CharacterId best = CharacterId.None;
        float bestD2 = float.MaxValue;

        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: false } cold) continue;
            if (!cold.CarriedBy.IsNone || cold.Race is not { Carriable: true }) continue;
            if (cold.Medical is not { Dead: false, Incapacitated: true }) continue;
            if (SquadRegistry.IsAnimal(cold)) continue;
            if (cold.SlaveState == 1 && cold.SlaveOwner == playerFaction) continue;   // the town's own enslaved workers

            var pos = table.Next[s].Position;
            float d2 = (pos.X - centre.X) * (pos.X - centre.X) + (pos.Z - centre.Y) * (pos.Z - centre.Y);
            if (d2 > r2) continue;

            bool escapedSlave = cold.SlaveState == 2 && cold.SlaveOwner == playerFaction;
            bool hostile = escapedSlave
                || AggroSystem.IsEnemy(_data.Relations, playerFaction, cold.Faction)
                || MarkedOnSight(state, cold);
            if (!hostile) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid) || ReachGivenUp(cid, pos)) continue;
            if (d2 < bestD2) { best = cid; bestD2 = d2; }
        }
        return best;
    }

    /// <summary>
    /// Finds a caged non-player prisoner in <paramref name="town"/> sentenced to slavery (by the player or the steward) who is not yet enslaved
    /// under the player's faction (or not yet tracked in <see cref="_slaves"/>).
    /// </summary>
    (CharacterId Prisoner, string CageId)? FindPrisonerToEnslave(World world, int town)
    {
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) continue;
            if (world.Buildings.Find(cageId) is not { Complete: true } site || site.Owner != world.Player.Faction || TownOf(world, site) != town)
                continue;
            bool alreadyTracked = cold.SlaveState == 1 && cold.SlaveOwner == world.Player.Faction
                && !cold.LastingId.IsNone && _slaves.ContainsKey(cold.LastingId.Value);
            if (alreadyTracked || !SentencedToSlavery(cold)) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid)) continue;
            return (cid, cageId);
        }
        return null;
    }

    /// <summary>
    /// Finds a conscious, fed enslaved prisoner in a town cage who can be let out to work an open town machine during daytime.
    /// </summary>
    (CharacterId Slave, string CageId)? FindSlaveToRelease(World world, PlayerTown town, TownState state)
    {
        if (!state.EnslavePrisoners || !OnShift(Shift.Day, world.GameHours)) return null;
        if (KeepOrPickSlaveMachine(world, town.Number, 0, "") is null) return null;

        var table = world.Characters;
        foreach (var (id, rec) in _slaves)
        {
            if (rec.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int s) || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.SlaveState != 1 || cold.SlaveOwner != world.Player.Faction) continue;
            if (cold.Medical is not { Dead: false, Incapacitated: false } med || med.Hunger < Fed) continue;
            if (IsClaimedByOtherJailor(c)) continue;
            return (c, cageId);
        }
        return null;
    }

    /// <summary>
    /// Finds a hungry caged prisoner or hungry enslaved town worker in <paramref name="town"/> who carries no food.
    /// </summary>
    (CharacterId Prisoner, string? CageId)? FindHungryPrisoner(World world, int town, string townKey, ulong jailorId = 0)
    {
        bool asked = jailorId != 0 && FiefdomApi.DecisionHooks.Length > 0;
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.Medical is not { Dead: false } med) continue;
            float hungerLimit = asked && !cold.LastingId.IsNone ? DecidePrisonerCare(world, townKey, jailorId, cold.LastingId.Value, Hungry) : Hungry;
            if (med.Hunger >= hungerLimit) continue;
            if (world.Buildings.Find(cageId) is not { Complete: true } site || site.Owner != world.Player.Faction || TownOf(world, site) != town)
                continue;
            if (cold.Inventory is null || HasFoodItem(cold.Inventory)) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid)) continue;
            return (cid, cageId);
        }

        // Also feed hungry town slaves who are out working.
        foreach (var (id, rec) in _slaves)
        {
            if (rec.Town != townKey) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int s) || table.Cold(s) is not { IsImprisoned: false, SlaveState: 1 } cold) continue;
            if (cold.Medical is not { Dead: false } med) continue;
            float slaveLimit = asked ? DecidePrisonerCare(world, townKey, jailorId, id, Hungry) : Hungry;
            if (med.Hunger >= slaveLimit) continue;
            if (cold.Inventory is null || HasFoodItem(cold.Inventory)) continue;
            if (IsClaimedByOtherJailor(c)) continue;
            return (c, null);
        }
        return null;
    }

    bool IsClaimedByOtherJailor(CharacterId target)
    {
        foreach (var r in _jailorRounds.Values)
            if (r.Target == target) return true;
        return CaptiveClaimed(target);
    }

    static bool HasFoodItem(Inventory inv)
    {
        foreach (var item in inv.Items)
            if (item.IsFood) return true;
        return false;
    }

    /// <summary>
    /// Plans the next jailor errand: (1) cage downed hostiles / escaped slaves, (2) enslave caged prisoners if policy is on, (3) release enslaved
    /// workers to open machines by day, (4) feed hungry prisoners and slaves.
    /// </summary>
    JailorRound? PlanJailorRound(World world, PlayerTown town, TownState state, ulong jailorId = 0)
    {
        if (FreeTownCage(world, town.Number) is { } freeCage)
        {
            var hostile = FindDownedHostile(world, town, state);
            if (!hostile.IsNone)
            {
                return new JailorRound { Task = JailorTask.CageHostile, Target = hostile, CageId = freeCage.Id };
            }
        }

        if (state.EnslavePrisoners && FindPrisonerToEnslave(world, town.Number) is { } toEnslave)
            return new JailorRound { Task = JailorTask.EnslavePrisoner, Target = toEnslave.Prisoner, CageId = toEnslave.CageId };

        if (FindSlaveToRelease(world, town, state) is { } toRelease)
            return new JailorRound { Task = JailorTask.ReleaseSlaveToWork, Target = toRelease.Slave, CageId = toRelease.CageId };

        if (FindHungryPrisoner(world, town.Number, state.Key, jailorId) is { } hungry && FindFoodStockBox(world, town.Number) is { } foodBox)
            return new JailorRound { Task = JailorTask.FeedPrisoner, Target = hungry.Prisoner, CageId = hungry.CageId, FoodBox = foodBox };

        return null;
    }

    string? FindFoodStockBox(World world, int town)
    {
        foreach (var (site, stock) in TownStock(world, town))
            foreach (var item in stock.Items)
                if (item.IsFood) return site.Id;
        return null;
    }

    void DriveJailorRound(World world, PlayerTown town, TownState state, ulong id, CharacterId c, int slot, CharacterCold cold, JailorRound round)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(round.Target, out int ts) || table.Cold(ts) is not { Medical.Dead: false } targetCold)
        {
            FinishJailorRound(world, id, slot);
            return;
        }

        switch (round.Task)
        {
            case JailorTask.CageHostile:
                if (targetCold.IsImprisoned)
                {
                    state.Tell(world.GameHours, $"{cold.Name} locked {targetCold.Name} in a cage");
                    Log($"{town.Name}: jailor {cold.Name} caged {targetCold.Name}");
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (cold.Carrying == round.Target)
                {
                    var cage = round.CageId is not null ? world.Fixtures.Find(round.CageId) : null;
                    if (cage is null || !FixtureRegistry.IsFree(table, cage))
                    {
                        cage = FreeTownCage(world, town.Number);
                        if (cage is null) { FinishJailorRound(world, id, slot); return; }
                        round.CageId = cage.Id;
                        round.CagingSent = false;
                    }
                    if (!round.CagingSent)
                    {
                        world.Defer(new PutInCageOrder([c]) { Tick = world.Tick + 1, Cage = cage.Id });
                        round.CagingSent = true;
                        round.WalkStarted = world.Tick;
                        round.WalkLimit = world.Tick + 1800;
                    }
                    else if (world.Tick > round.WalkLimit)
                    {
                        if (round.CageId is { } failedCage) NoteCageFailure(world.Tick, failedCage, cold.Name);
                        FinishJailorRound(world, id, slot);
                        // Set the captive down: nothing else would take them out of the jailor's arms.
                        if (world.GiveOrder(c, TaskType.PutDownObject, point: table.Next[slot].Position).Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
                    }
                    return;
                }

                if (!targetCold.CarriedBy.IsNone || !targetCold.Medical.Incapacitated)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking)
                {
                    world.Defer(new PickUpOrder([c], round.Target) { Tick = world.Tick + 1 });
                    round.Walking = true;
                    round.WalkStarted = world.Tick;
                    round.WalkLimit = world.Tick + 1800;
                }
                else if (world.Tick > round.WalkLimit)
                {
                    NoteReachFailure(world.Tick, round.Target, table.Next[ts].Position, cold.Name, targetCold.Name);
                    FinishJailorRound(world, id, slot);
                }
                break;

            case JailorTask.EnslavePrisoner:
                if (!state.EnslavePrisoners || !targetCold.IsImprisoned || !SentencedToSlavery(targetCold) || round.CageId is null
                    || world.Buildings.Find(round.CageId) is not { Complete: true } cageSite)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                var pos = table.Next[slot].Position;
                float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(cageSite.Position.X, cageSite.Position.Z));
                if (d <= 28f)
                {
                    bool changed = EnslaveCharacter(world, town.Number, ts, round.Target, targetCold, cold.SquadId, state.Key, round.CageId, out int strippedCount);
                    if (changed)
                    {
                        state.Tell(world.GameHours, $"{cold.Name} enslaved {targetCold.Name}");
                        Log($"{town.Name}: jailor {cold.Name} enslaved {targetCold.Name} (stripped {strippedCount} item(s), shaved={targetCold.Shaved})");
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, cageSite.Position);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;

            case JailorTask.ReleaseSlaveToWork:
                if (!state.EnslavePrisoners || !OnShift(Shift.Day, world.GameHours)
                    || !targetCold.IsImprisoned || targetCold.SlaveState != 1 || targetCold.SlaveOwner != world.Player.Faction
                    || round.CageId is null || world.Buildings.Find(round.CageId) is not { Complete: true } relCage)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                var rpos = table.Next[slot].Position;
                float rd = Vector2.Distance(new Vector2(rpos.X, rpos.Z), new Vector2(relCage.Position.X, relCage.Position.Z));
                if (rd <= 28f)
                {
                    if (world.Fixtures.Release(world, round.Target, world.Player.Faction, jailer: true))
                    {
                        if (cold.SquadId >= 0) targetCold.SlaveMaster = cold.SquadId;
                        state.Tell(world.GameHours, $"{cold.Name} let {targetCold.Name} out to work");
                        Log($"{town.Name}: jailor {cold.Name} released slave {targetCold.Name} for daytime work");
                        _dirty = true;
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, relCage.Position);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;

            case JailorTask.FeedPrisoner:
                if (targetCold.Inventory is null)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }
                Vector3 feedTarget;
                if (targetCold.IsImprisoned)
                {
                    if (round.CageId is null || world.Buildings.Find(round.CageId) is not { Complete: true } feedCage)
                    {
                        FinishJailorRound(world, id, slot);
                        return;
                    }
                    feedTarget = feedCage.Position;
                }
                else
                {
                    if (targetCold.SlaveState != 1 || targetCold.SlaveOwner != world.Player.Faction)
                    {
                        FinishJailorRound(world, id, slot);
                        return;
                    }
                    feedTarget = table.Next[ts].Position;
                }

                var jInv = cold.Inventory;
                if (jInv is null) { FinishJailorRound(world, id, slot); return; }

                // Step A: fetch 1 meal from town stock if not carrying food yet.
                if (!HasFoodItem(jInv))
                {
                    if (round.FoodBox is null || world.Buildings.Find(round.FoodBox) is not { Complete: true } boxSite
                        || world.Machines.Find(round.FoodBox)?.Storage is not { } boxStock)
                    {
                        FinishJailorRound(world, id, slot);
                        return;
                    }
                    var jPos = table.Next[slot].Position;
                    float bd = Vector2.Distance(new Vector2(jPos.X, jPos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                    if (bd <= 28f)
                    {
                        var food = boxStock.Items.FirstOrDefault(i => i.IsFood);
                        if (food is null || ItemMoves.Move(boxStock, food, 1, jInv, null) == 0)
                        {
                            FinishJailorRound(world, id, slot);
                            return;
                        }
                        world.Machines.Touch();
                        round.Walking = false;
                        return;
                    }
                    if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        WalkForJob(world, slot, cold, (TaskType)JailorRow, boxSite.Position);
                        round.Walking = true;
                        if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                    }
                    if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                    return;
                }

                // Step B: deliver the meal to the prisoner or slave.
                var pPos = table.Next[slot].Position;
                float cd = Vector2.Distance(new Vector2(pPos.X, pPos.Z), new Vector2(feedTarget.X, feedTarget.Z));
                if (cd <= 28f)
                {
                    var meal = jInv.Items.FirstOrDefault(i => i.IsFood);
                    if (meal is not null)
                    {
                        ItemMoves.Move(jInv, meal, 1, targetCold.Inventory, null);
                        Log($"{town.Name}: jailor {cold.Name} fed {(targetCold.IsImprisoned ? "prisoner" : "slave")} {targetCold.Name}");
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }
                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, feedTarget);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;
        }
    }

    /// <summary>
    /// Sets slave state, owner, and master squad on <paramref name="target"/>, disarms equipped weapons into town stock when room exists, equips
    /// locked slave shackles, and registers the slave in <see cref="_slaves"/>. Returns true if the character's slave state or tracking changed.
    /// </summary>
    bool EnslaveCharacter(World world, int town, int slot, CharacterId cid, CharacterCold target, int masterSquad, string townKey, string cageId, out int strippedCount)
    {
        strippedCount = 0;
        ulong lid = world.LastingIds.GetOrGive(cid).Value;
        bool changed = target.SlaveState != 1 || target.SlaveOwner != world.Player.Faction || !_slaves.ContainsKey(lid);

        FixtureRegistry.Enslave(world, target, world.Player.Faction, masterSquad >= 0 ? masterSquad : -1);
        _slaves[lid] = new SlaveRecord { Town = townKey, Name = target.Name, CageId = cageId, WorkSite = "" };
        _slaveUnwatchedSince.Remove(lid);
        _dirty = true;

        if (target.Inventory is not { } inv)
        {
            if (target.Fighter is not { IsAnimal: true }) target.Shaved = true;
            return changed;
        }

        // Strip worn gear (weapons, armor, clothing, backpack; never locked shackles or prosthetic limbs) into town stock when room exists.
        var wornGear = inv.Items.Where(i => InventoryCommands.IsEquipmentSection(i.Section) && !i.LockedOn && !LockSystem.IsShackles(i)).ToList();
        foreach (var item in wornGear)
        {
            bool moved = false;
            foreach (var (_, stock) in TownStock(world, town))
            {
                if (ItemMoves.Move(inv, item, item.Quantity, stock, null) > 0)
                {
                    world.Machines.Touch();
                    moved = true;
                    strippedCount++;
                    break;
                }
            }
            if (!moved)
            {
                var (sec, wx, wy) = (item.Section, item.X, item.Y);
                inv.Items.Remove(item);
                item.Section = "main";
                if (!inv.Add(item))
                {
                    (item.Section, item.X, item.Y) = (sec, wx, wy);
                    inv.Items.Add(item);
                }
                else
                {
                    strippedCount++;
                }
            }
        }

        // Shave their head as regular Kenshi slavers do (Task_ProcessNewSlave).
        if (target.Fighter is not { IsAnimal: true }) target.Shaved = true;

        if (LockSystem.WornShackles(target) is null && _data.Items.Create(CaptiveSystem.ShacklesRecord, 1) is { } shackles)
        {
            if (inv.Items.FirstOrDefault(i => i.Section == shackles.EquipmentSection) is { } worn && !worn.LockedOn)
            {
                var (section, x, y) = (worn.Section, worn.X, worn.Y);
                inv.Items.Remove(worn);
                worn.Section = "main";
                if (!inv.Add(worn))
                {
                    (worn.Section, worn.X, worn.Y) = (section, x, y);
                    inv.Items.Add(worn);
                }
            }
            InventoryCommands.TryEquip(inv, shackles);
        }

        // Dress the new slave in any configured slave uniform pieces available in town stock (e.g., slave rags).
        if (lid != 0) DressSlaveInUniform(world, town, TownOf(townKey), lid, target);
        return changed;
    }

    void FinishJailorRound(World world, ulong id, int slot)
    {
        _jailorRounds.Remove(id);
        if (world.Characters.Cold(slot) is { Running.Row: (TaskType)JailorRow })
            TaskStart.End(world, slot, TaskEnd.Stopped);
    }

    void StartJailor(World world, int slot, int jobIndex)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return;
        ulong id = cold.LastingId.Value;
        if (!_jailors.ContainsKey(id) || !_jailorRounds.TryGetValue(id, out var round)) return;

        Vector3? point = null;
        if (round.Task is JailorTask.EnslavePrisoner or JailorTask.ReleaseSlaveToWork && round.CageId is not null
            && world.Buildings.Find(round.CageId) is { Complete: true } cageSite)
            point = cageSite.Position;
        else if (round.Task == JailorTask.FeedPrisoner)
        {
            if (cold.Inventory is not null && !HasFoodItem(cold.Inventory) && round.FoodBox is not null
                && world.Buildings.Find(round.FoodBox) is { Complete: true } boxSite)
                point = boxSite.Position;
            else if (round.CageId is not null && world.Buildings.Find(round.CageId) is { Complete: true } feedCage)
                point = feedCage.Position;
            else if (world.Characters.TryResolveNext(round.Target, out int ts))
                point = world.Characters.Next[ts].Position;
        }

        if (point is { } dest)
        {
            round.Walking = true;
            if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)JailorRow, TaskSource.Job)
            {
                Job = jobIndex,
                Point = dest,
                Mode = (byte)SpeedMode.Walk,
            });
            return;
        }

        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)JailorRow, TaskSource.Job)
        {
            Job = jobIndex,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    void StartSlaveCage(World world, int slot, int jobIndex)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false, SlaveState: 1, IsImprisoned: false } cold) return;
        if (!_slaves.TryGetValue(cold.LastingId.Value, out var rec)) return;

        string cageId = jobIndex >= 0 && jobIndex < cold.Jobs.Count && cold.Jobs[jobIndex].Site is { Length: > 0 } jobSite
            ? jobSite : rec.CageId;
        if (cageId.Length > 0 && world.Fixtures.Find(cageId) is { } cage)
        {
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)SlaveCageRow, TaskSource.Job)
            {
                Job = jobIndex,
                Point = cage.Position,
                Mode = (byte)SpeedMode.Walk,
            });
            return;
        }

        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)SlaveCageRow, TaskSource.Job)
        {
            Job = jobIndex,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    sealed class JailorJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            ulong id = cold.LastingId.Value;
            if (!system._jailors.ContainsKey(id) && !system.HasCustomDuty(id, CustomDutyKind.Jailor))
                return DecisionCheck.No("not a jailor");
            if (cold.Running is { Row: (TaskType)JailorRow, Source: TaskSource.Job } run && run.Job == jobIndex && system._jailorRounds.ContainsKey(id))
                return DecisionCheck.Runs;
            return system._jailorRounds.ContainsKey(id)
                ? DecisionCheck.Run : DecisionCheck.No("nothing to tend");
        }

        public void Start(World world, int slot, int jobIndex) => system.StartJailor(world, slot, jobIndex);
    }

    sealed class SlaveCageJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, SlaveState: 1, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            if (!system._slaves.ContainsKey(cold.LastingId.Value))
                return DecisionCheck.No("not a town slave");
            if (cold.Running is { Row: (TaskType)SlaveCageRow, Source: TaskSource.Job } run && run.Job == jobIndex)
                return DecisionCheck.Runs;
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int jobIndex) => system.StartSlaveCage(world, slot, jobIndex);
    }

    #endregion
}
