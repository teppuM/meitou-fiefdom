using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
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
public sealed record SetEnslavePolicy(int Town, bool On) : SettlerCommand, IPausedCommand;

/// <summary>
/// Turns a town's automatic prisoner recruitment policy on or off (when on, unsentenced eligible caged prisoners are marked for recruitment by
/// jailors whenever beds and resident cap space are free).
/// </summary>
public sealed record SetRecruitPolicy(int Town, bool On) : SettlerCommand, IPausedCommand;

/// <summary>
/// Frees an enslaved town worker: breaks their shackles, clears their slave state, releases them from their cage if caged, and removes them from
/// Fiefdom's slave roster.
/// </summary>
public sealed record FreeTownSlave(int Town, CharacterId Character) : SettlerCommand, IPausedCommand;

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
    /// Fiefdom's own empty AI package (<c>6-Fiefdom.mod</c>, "Fiefdom town slaves"): replaces raid/assault/retreat packages on enslaved town
    /// workers without adding vanilla <c>Slave get in Cage</c> or <c>Go Home (Run away)</c>, so former campaign raiders neither flee nor dive
    /// back into cages during daytime work. Falls back to <see cref="VanillaSlavePackage"/> if <c>6-Fiefdom.mod</c> is not present.
    /// </summary>
    const string TownSlavePackage = "6-Fiefdom.mod";

    /// <summary>
    /// Kenshi's own "Slave only squad" AI package: restored when a slave escapes or is freed so they can run away/leave normally.
    /// </summary>
    const string VanillaSlavePackage = "5344-gamedata.base";

    /// <summary>
    /// How far past a town's radius an uncaged, uncarried slave may wander before being tagged as an escaped runaway.
    /// </summary>
    const float SlaveFleeMargin = 80f;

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
        public List<CharacterId>? FeedQueue;
        public readonly Dictionary<string, int> CarriedMeals = new(StringComparer.Ordinal);
        public bool Walking;
        public bool CagingSent;
        public long WalkStarted;
        public long WalkLimit;
        public long LastActiveTick;
    }

    static int RoundCarriedFood(Dictionary<string, int> carried, Inventory inv)
    {
        if (carried.Count == 0) return 0;
        Dictionary<string, int>? byRec = null;
        foreach (var (_, item) in CarriedItems(inv))
        {
            if (item.IsFood && item.Quantity > 0 && carried.ContainsKey(item.Record))
            {
                byRec ??= new Dictionary<string, int>(StringComparer.Ordinal);
                byRec[item.Record] = byRec.GetValueOrDefault(item.Record) + item.Quantity;
            }
        }
        if (byRec is null) return 0;
        int total = 0;
        foreach (var (rec, qty) in byRec)
            total += Math.Min(qty, carried.GetValueOrDefault(rec));
        return total;
    }

    /// <summary>
    /// Per-prisoner recruitment persuasion cooldown and attempt count, by lasting id (saved in format 45).
    /// </summary>
    readonly SortedDictionary<ulong, (double NextTryHours, int Attempts)> _recruitTries = [];

    /// <summary>
    /// Game hours before a jailor tries to persuade the same prisoner again after a refusal.
    /// </summary>
    const double RecruitCooldownHours = 6.0;

    void ClearRecruitState() => _recruitTries.Clear();

    void WriteRecruitTries(BinaryWriter w)
    {
        w.Write(_recruitTries.Count);
        foreach (var (id, info) in _recruitTries)
        {
            w.Write(id);
            w.Write(info.NextTryHours);
            w.Write(info.Attempts);
        }
    }

    void ReadRecruitTries(BinaryReader r)
    {
        _recruitTries.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            double next = r.ReadDouble();
            int attempts = r.ReadInt32();
            if (!double.IsNaN(next) && !double.IsInfinity(next) && attempts > 0)
                _recruitTries[id] = (next, attempts);
        }
    }

    void HashRecruitTries(ref StateHasher h)
    {
        h.Add(_recruitTries.Count + 4500);
        foreach (var (id, info) in _recruitTries)
        {
            h.Add(id);
            h.Add((long)(info.NextTryHours * 100));
            h.Add(info.Attempts + 4510);
        }
    }

    enum JailorTask : byte
    {
        None,
        CageHostile,
        EnslavePrisoner,
        ReleaseSlaveToWork,
        FeedPrisoner,
        RecruitPrisoner,
    }

    readonly Dictionary<ulong, JailorRound> _jailorRounds = [];

    /// <summary>
    /// Counts complete player-owned prisoner cages inside <paramref name="town"/>.
    /// </summary>
    int TownCageCount(World world, int town)
    {
        int count = 0;
        foreach (var _ in TownCages(world, town)) count++;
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

    int EffectiveJailorPlaces(World world, int town, string key)
    {
        int all = JailorPlaces(world, town);
        return PlacesLimit(key, JailorLine + key) is { } lim ? Math.Min(all, lim) : all;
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

            case SetRecruitPolicy recPolicy:
                if (world.Buildings.FindTown(recPolicy.Town) is not { } rtPol || !IsFiefdom(world, rtPol) || KeyOf(rtPol) is not { } rPolKey) return true;
                var rst = TownOf(rPolKey);
                if (rst.RecruitPrisoners != recPolicy.On)
                {
                    rst.RecruitPrisoners = recPolicy.On;
                    ForgetStewardSentences(world, rtPol.Number);
                }
                rst.Tell(world.GameHours, recPolicy.On
                    ? "town policy: jailors attempt to recruit eligible caged prisoners"
                    : "town policy: automatic prisoner recruitment turned off");
                Log($"{rtPol.Name}: recruit prisoners policy {(recPolicy.On ? "ON" : "OFF")}");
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
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || _jailors.ContainsKey(id) || (add.Character.IsNone && IsGuard(id))
                    || !EligibleForLine(world, key, add.Line, id)) return true;
                int cap = EffectiveJailorPlaces(world, town.Number, key);
                if (cap <= 0 || _jailors.Count(j => j.Value == key) >= cap) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: false, automatic: false, out string? jailWhy))
                {
                    if (jailWhy is not null) PostFactionMessage(world, town.Owner, jailWhy);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, town, id)) return true;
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

            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var cid and not 0 && _jailors.ContainsKey(cid):
                StopJailor(world, cid);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Frees an enslaved town worker: releases them from their cage if caged, clears slave work jobs, breaks their shackles, and removes them
    /// from Fiefdom's slave roster.
    /// </summary>
    void ApplyFreeSlave(World world, FreeTownSlave cmd, bool grantExitAmnesty = true)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(cmd.Character, out int slot) || table.Cold(slot) is not { } cold) return;
        ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;

        int ownerFaction = world.Buildings.FindTown(cmd.Town)?.Owner ?? world.Player.Faction;
        bool tracked = lid != 0 && _slaves.ContainsKey(lid);
        bool ownedByPlayer = cold.SlaveState != 0 && cold.SlaveOwner == ownerFaction;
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
            && CageBuildingOf(world, cageId) is { } cageSite && cageSite.Owner == ownerFaction)
            world.Fixtures.Release(world, cmd.Character, ownerFaction, jailer: true);
        if (ownedByPlayer)
            FixtureRegistry.FreeSlave(world, slot, cold);
        RestoreReleasedSlaveAi(world, cold);

        if (grantExitAmnesty && townKey is not null && FindTown(world, townKey) is { } freeTown)
            GrantReleaseAmnesty(world, freeTown, TownOf(townKey), cmd.Character, slot, cold);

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
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: false, InSomething: HeldState.None, Medical: { Dead: false, Incapacitated: false, Blood: > 50 } } c || IsHumanMember(world, c)) continue;
            if (!c.CarriedBy.IsNone || !c.Carrying.IsNone) continue;
            if (SquadRegistry.IsAnimal(c) || c.SlaveOwner == town.Owner) continue;
            float d2 = Vector3.DistanceSquared(table.Next[s].Position, cage.Position);
            if (d2 < bestD2) { bestD2 = d2; bestSlot = s; cid = table.IdOf(s); }
        }

        if (cid.IsNone || bestSlot < 0 || table.Cold(bestSlot) is not { } cold)
        {
            Log($"{town.Name}: no live non-player humanoid available to cage for testing");
            return;
        }
        world.LastingIds.GetOrGive(cid);
        if (!world.Fixtures.Imprison(world, cid, cage, prisonTime: 100000f))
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
        _jailorRounds.Remove(id, out var round);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            DropJailorCaptiveIfCarried(world, c, slot, cold, round);
            HandInJobUniform(world, cold, key, JailorTitleKey);
            DropRow(world, slot, cold, JailorRow);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a jailor");
        _dirty = true;
    }

    void DropJailorCaptiveIfCarried(World world, CharacterId c, int slot, CharacterCold? cold, JailorRound? round)
    {
        if (cold is null || round is not { Task: JailorTask.CageHostile } || cold.Carrying.IsNone || cold.Carrying != round.Target) return;
        PutCaptiveDown(world, c, slot, cold.Carrying);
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
        var table = world.Characters;
        foreach (var (id, key) in _jailors.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _jailors.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (!ShouldFiefdomPay(world, id)) continue;

            int wage = WorkerShiftWageOf(key) * 2;
            var pay = PayOf(id);
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, key, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) TownOf(key).Tell(world.GameHours, $"{r.Name} was paid and works as a jailor again");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(key).Tell(world.GameHours, pay.Unpaid == 1, $"{r.Name} left the town: unpaid 1 day running", $"{r.Name} left the town: unpaid {pay.Unpaid} days running");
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

    /// <summary>
    /// First conscious, free home town guard squad within <paramref name="watchReach"/> of <paramref name="town"/>'s centre (excluding away road squads),
    /// or -1 when no conscious home guard is present.
    /// </summary>
    int FirstConsciousHomeGuardSquad(World world, PlayerTown town, float watchReach)
    {
        var table = world.Characters;
        var centre = Centre(town);
        float r2 = watchReach * watchReach;
        foreach (var squad in AllGuardSquads(world, town))
        {
            if (squad.Id < 0 || InRoadSquad(world, squad.Id)) continue;
            foreach (var m in squad.Members)
            {
                if (!table.TryResolveNext(m, out int gs) || !table.Next[gs].Alive) continue;
                if (table.Cold(gs) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, SlaveState: 0 }) continue;
                var pos = table.Next[gs].Position;
                if (Vector2.DistanceSquared(new(pos.X, pos.Z), centre) <= r2)
                    return squad.Id;
            }
        }
        return -1;
    }

    /// <summary>
    /// When no on-duty jailor is currently active (<see cref="ActiveJailorSquad"/> returned -1), checks legitimate watch continuity for a town that
    /// still has a live, paid, uncaptured assigned jailor:
    /// (1) at night or off-work (<paramref name="wantWork"/> is false), a conscious off-shift custom-job jailor within the town's outer work reach
    ///     keeps watch while obedient slaves walk back into their cages (or conscious home town guards cover if that jailor was knocked out);
    /// (2) day or night, conscious home town guards cover while an assigned jailor is away escorting a prisoner convoy or temporarily knocked out
    ///     in a raid that the town's guards survived.
    /// Unassigning or evicting all jailors, unpaid strikes, or a total defender wipeout still returns -1 so unwatched slaves escape.
    /// </summary>
    int TownFallbackSlaveWatchSquad(World world, PlayerTown town, string townKey, bool wantWork)
    {
        var table = world.Characters;
        float watchReach = NaturalResourceReach(town) + 500f;
        var centre = Centre(town);
        float r2 = watchReach * watchReach;
        bool jailorOnConvoy = false;
        bool jailorTemporarilyKo = false;
        bool hasPaidAssignedJailor = false;

        foreach (var (jid, jkey) in _jailors)
        {
            if (jkey != townKey || PayOf(jid).Unpaid > 0 || _relocations.ContainsKey(jid) || IsResidentAwayCaptured(world, jid, townKey)) continue;
            if (IsInPrisonerConvoy(jid)) { hasPaidAssignedJailor = true; jailorOnConvoy = true; continue; }
            var jc = world.LastingIds.Find(new LastingId(jid));
            if (jc.IsNone || !table.TryResolveNext(jc, out int jslot) || !table.Next[jslot].Alive || table.Cold(jslot) is not { } jcold) continue;
            if (jcold.Medical is { Dead: true } || jcold.IsImprisoned || jcold.SlaveState != 0) continue;
            hasPaidAssignedJailor = true;
            if (jcold.Medical is { Incapacitated: true }) jailorTemporarilyKo = true;
        }

        foreach (var (jid, _) in _customJobHolders)
        {
            if (!_residents.TryGetValue(jid, out var jr) || jr.Town != townKey || !HasCustomDuty(jid, CustomDutyKind.Jailor)) continue;
            if (StoppedUnpaid(jid, PayOf(jid).Unpaid) || _relocations.ContainsKey(jid) || IsResidentAwayCaptured(world, jid, townKey)) continue;
            if (IsInPrisonerConvoy(jid)) { hasPaidAssignedJailor = true; jailorOnConvoy = true; continue; }
            var jc = world.LastingIds.Find(new LastingId(jid));
            if (jc.IsNone || !table.TryResolveNext(jc, out int jslot) || !table.Next[jslot].Alive || table.Cold(jslot) is not { } jcold) continue;
            if (jcold.Medical is { Dead: true } || jcold.IsImprisoned || jcold.SlaveState != 0) continue;
            hasPaidAssignedJailor = true;
            if (jcold.Medical is { Incapacitated: true })
            {
                if (!wantWork || CustomDutyActive(world, jid, CustomDutyKind.Jailor))
                    jailorTemporarilyKo = true;
                continue;
            }
            if (!wantWork && jcold.SquadId >= 0)
            {
                var pos = table.Next[jslot].Position;
                if (Vector2.DistanceSquared(new(pos.X, pos.Z), centre) <= r2)
                    return jcold.SquadId;
            }
        }

        if (hasPaidAssignedJailor && (jailorOnConvoy || jailorTemporarilyKo || !wantWork))
            return FirstConsciousHomeGuardSquad(world, town, watchReach);

        return -1;
    }

    /// <summary>
    /// Ensures an enslaved town worker wears exactly one locked pair of shackles matching their anatomy (<c>SHACKLES-BODY</c> in <c>armour</c>
    /// when <c>boots</c> is closed, otherwise <c>SHACKLES</c> in <c>boots</c>), re-locking or equipping an existing unbroken shackle item rather
    /// than creating duplicates and purging any extra shackle items from their inventory or backpack.
    /// </summary>
    void EnsureSingleLockedSlaveShackles(World world, int town, CharacterCold target)
    {
        bool changed = NormalizeSlaveShacklesCore(
            target,
            (rec, qty) => _data.Items.Create(rec, qty),
            blocking =>
            {
                if (town >= 0 && FindTidyBox(world, town, blocking) is { } destId && world.Machines.Find(destId)?.Storage is { } stock
                    && ItemMoves.Move(target.Inventory!, blocking, blocking.Quantity, stock, null) > 0)
                {
                    world.Machines.Touch();
                    return true;
                }
                return false;
            });
        if (changed) RefreshCharacterEquipment(target);
    }

    internal static bool NormalizeSlaveShacklesCore(
        CharacterCold target,
        Func<string, int, ItemInstance?> createItem,
        Func<ItemInstance, bool>? tryStashBlocking = null)
    {
        if (target.Fighter is { IsAnimal: true } || target.Inventory is not { } inv) return false;

        bool bodyCuffs = InventoryCommands.SectionClosed(target, "boots");
        string wantRecord = bodyCuffs ? "SHACKLES-BODY" : CaptiveSystem.ShacklesRecord;
        string wantSection = bodyCuffs ? "armour" : "boots";
        bool changedEquip = false;

        static void LockPair(ItemInstance item)
        {
            if (item.Lock is { } l)
            {
                l.Broken = false;
                if (!l.Locked)
                {
                    l.Locked = true;
                    l.PickTime = 0;
                    l.NextRoll = LockState.FirstRoll;
                }
            }
        }

        // 1. Check if an unbroken matching shackle pair is already worn in wantSection.
        ItemInstance? kept = inv.Items.FirstOrDefault(i =>
            i.Section == wantSection && LockSystem.IsShackles(i) && i.Record == wantRecord && i.Lock is not { Broken: true });
        kept ??= inv.Items.FirstOrDefault(i =>
            i.Section == wantSection && LockSystem.IsShackles(i) && i.Lock is not { Broken: true } && !InventoryCommands.SectionClosedFor(target, wantSection, i));

        // 2. Otherwise reuse an unbroken matching shackle pair already sitting in main inventory, backpack, or the other cuff slot.
        Inventory? reusableContainer = null;
        ItemInstance? reusable = null;
        if (kept is null)
        {
            foreach (var it in inv.Items)
            {
                if (LockSystem.IsShackles(it) && it.Record == wantRecord && it.Lock is not { Broken: true })
                {
                    reusable = it;
                    reusableContainer = inv;
                    break;
                }
            }
            if (reusable is null && inv.Backpack?.Contents is { } bag)
            {
                foreach (var it in bag.Items)
                {
                    if (LockSystem.IsShackles(it) && it.Record == wantRecord && it.Lock is not { Broken: true })
                    {
                        reusable = it;
                        reusableContainer = bag;
                        break;
                    }
                }
            }
        }

        // 3. Remove any duplicate, broken, or wrong-slot shackles from main/equipment and backpack before equipping so space is free and no extras remain.
        for (int i = inv.Items.Count - 1; i >= 0; i--)
        {
            var it = inv.Items[i];
            if (!LockSystem.IsShackles(it) || it == kept || it == reusable) continue;
            if (InventoryCommands.IsEquipmentSection(it.Section)) changedEquip = true;
            inv.Items.RemoveAt(i);
        }
        if (inv.Backpack?.Contents is { } bpBag)
        {
            for (int i = bpBag.Items.Count - 1; i >= 0; i--)
            {
                var it = bpBag.Items[i];
                if (!LockSystem.IsShackles(it) || it == reusable) continue;
                bpBag.Items.RemoveAt(i);
            }
        }

        if (kept is not null)
        {
            bool wasUnlocked = !kept.LockedOn;
            LockPair(kept);
            return changedEquip || wasUnlocked;
        }

        ItemInstance? pairToEquip = reusable;
        string? prevSection = null;
        int prevX = 0, prevY = 0;
        if (pairToEquip is not null && reusableContainer is not null)
        {
            prevSection = pairToEquip.Section;
            prevX = pairToEquip.X;
            prevY = pairToEquip.Y;
            if (InventoryCommands.IsEquipmentSection(pairToEquip.Section)) changedEquip = true;
            reusableContainer.Items.Remove(pairToEquip);
            if (pairToEquip.Quantity > 1) pairToEquip = pairToEquip.WithQuantity(1);
        }
        else
        {
            pairToEquip = createItem(wantRecord, 1);
        }

        if (pairToEquip is null) return changedEquip;

        // Clear any unlocked non-shackle item currently occupying wantSection into Town Stock first, else main inventory.
        if (inv.Items.FirstOrDefault(i => i.Section == wantSection) is { } blocking && !blocking.LockedOn)
        {
            if (tryStashBlocking?.Invoke(blocking) == true)
                changedEquip = true;
            if (inv.Items.Contains(blocking))
            {
                var (sec, wx, wy) = (blocking.Section, blocking.X, blocking.Y);
                inv.Items.Remove(blocking);
                blocking.Section = "main";
                if (!inv.Add(blocking))
                {
                    (blocking.Section, blocking.X, blocking.Y) = (sec, wx, wy);
                    inv.Items.Add(blocking);
                }
                else
                {
                    changedEquip = true;
                }
            }
        }

        LockPair(pairToEquip);
        if (InventoryCommands.TryEquip(inv, pairToEquip, target))
        {
            changedEquip = true;
        }
        else if (reusable is not null && reusableContainer is not null && prevSection is not null)
        {
            pairToEquip.Section = prevSection;
            pairToEquip.X = prevX;
            pairToEquip.Y = prevY;
            reusableContainer.Items.Add(pairToEquip);
        }

        return changedEquip;
    }

    /// <summary>
    /// Returns the squad id of a conscious, active jailor in <paramref name="townKey"/>, or -1 when none is on duty.
    /// </summary>
    int ActiveJailorSquad(World world, string townKey)
    {
        var table = world.Characters;
        foreach (var (jid, jkey) in _jailors)
        {
            if (jkey != townKey || IsInPrisonerConvoy(jid) || PayOf(jid).Unpaid > 0 || IsResidentAwayCaptured(world, jid, townKey)) continue;
            var jc = world.LastingIds.Find(new LastingId(jid));
            if (jc.IsNone || !table.TryResolveNext(jc, out int jslot) || !table.Next[jslot].Alive || table.Cold(jslot) is not { } jcold) continue;
            if (jcold.Medical is { Dead: true } or { Incapacitated: true } || jcold.IsImprisoned || jcold.SlaveState != 0) continue;
            if (jcold.SquadId >= 0) return jcold.SquadId;
        }
        foreach (var (jid, _) in _customJobHolders)
        {
            if (!_residents.TryGetValue(jid, out var jr) || jr.Town != townKey || !CustomDutyActive(world, jid, CustomDutyKind.Jailor)) continue;
            if (IsInPrisonerConvoy(jid) || PayOf(jid).Unpaid > 0 || IsResidentAwayCaptured(world, jid, townKey)) continue;
            var jc = world.LastingIds.Find(new LastingId(jid));
            if (jc.IsNone || !table.TryResolveNext(jc, out int jslot) || !table.Next[jslot].Alive || table.Cold(jslot) is not { } jcold) continue;
            if (jcold.Medical is { Dead: true } or { Incapacitated: true } || jcold.IsImprisoned || jcold.SlaveState != 0) continue;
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
        if (_recruitTries.Count > 0 && world.Tick % 600 == 0)
            PruneRecruitTries(world);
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
        if (IsInPrisonerConvoy(id))
        {
            SyncDutyRow(world, slot, cold, JailorRow, false);
            return;
        }
        bool hungry = TooHungry(cold, pay, r.Name);
        bool on = !hungry && pay.Unpaid == 0 && !IsResidentAwayCaptured(world, id, key) && TownCageCount(world, town.Number) > 0
            && (!isCustom || CustomDutyActive(world, id, CustomDutyKind.Jailor));
        SyncDutyRow(world, slot, cold, JailorRow, on);
        if (!on && _jailorRounds.Remove(id, out var droppedRound))
            DropJailorCaptiveIfCarried(world, c, slot, cold, droppedRound);

        if (on)
        {
            if (!_jailorRounds.TryGetValue(id, out var round))
            {
                // Orphaned-carry guard: never leave a hostile captive stuck on a jailor's shoulder after an interrupted round.
                if (!cold.Carrying.IsNone && !_captiveJobs.ContainsKey(id) && !_corpseJobs.ContainsKey(id) && !_executions.ContainsKey(id)
                    && table.TryResolveNext(cold.Carrying, out int bs) && table.Cold(bs) is { Medical.Dead: false } carriedBody
                    && carriedBody.Faction != town.Owner && !(carriedBody.SlaveState == 1 && carriedBody.SlaveOwner == town.Owner)
                    && ((carriedBody.SlaveState == 2 && carriedBody.SlaveOwner == town.Owner)
                        || IsLiveEnemy(town.Owner, carriedBody.Faction)
                        || MarkedOnSight(TownOf(key), carriedBody)
                        || _foughtTown.ContainsKey(cold.Carrying)))
                {
                    PutCaptiveDown(world, c, slot, cold.Carrying);
                }
                if (CanStartAssignedDuty(world, key, id, c, slot, cold, requestingCustomDuty: isCustom ? CustomDutyKind.Jailor : null)
                    && PlanJailorRound(world, town, TownOf(key), id) is { } planned)
                {
                    if (isCustom) CancelLowerRankedDutyRounds(world, id, slot, cold, CustomDutyKind.Jailor);
                    planned.LastActiveTick = world.Tick;
                    _jailorRounds[id] = planned;
                    Log($"{town.Name}: jailor {cold.Name} planned {planned.Task}");
                    if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(cold);
                }
            }
            else
            {
                bool runningJailor = cold.Running is { Row: (TaskType)JailorRow }
                    || (round.Task == JailorTask.CageHostile && (cold.Carrying == round.Target || round.Walking));
                if (runningJailor && CanContinueAssignedDuty(world, key, id, c, slot, cold))
                {
                    if (cold.OrderQueue.Front is { Row: TaskType.UseBed }) WakeForDuty(world, c, slot, cold, id);
                    round.LastActiveTick = world.Tick;
                    DriveJailorRound(world, town, TownOf(key), id, c, slot, cold, round);
                }
                else if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                {
                    DropJailorCaptiveIfCarried(world, c, slot, cold, round);
                    FinishJailorRound(world, id, slot);
                }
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

            int slaveTownOwner = TownOwnerIndex(world, rec.Town);
            // Freed, laid low as ex-slave (state >= 3), or taken by another faction: drop from roster.
            if (cold.SlaveState is 0 or >= 3 || cold.SlaveOwner != slaveTownOwner)
            {
                ClearSlaveJobs(world, slot, cold);
                RestoreReleasedSlaveAi(world, cold);
                _slaves.Remove(id);
                _slaveUnwatchedSince.Remove(id);
                _dirty = true;
                continue;
            }

            // In-transit marching slave in an escorted prisoner convoy: suspend home-town runaway checks and work assignments until delivered or escort falls.
            if (IsCaptiveInTransit(id))
            {
                _slaveUnwatchedSince.Remove(id);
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
                RestoreReleasedSlaveAi(world, cold);
                rec.WorkSite = "";
                _slaveUnwatchedSince.Remove(id);
                continue;
            }

            // Caged slave: still ensure they are detached from any campaign/assault squad (migrates older saves cleanly), keep a single locked
            // shackle pair with zero duplicates, then wait for daytime release.
            if (cold.IsImprisoned)
            {
                EnsureSlaveSquadAndPackage(world, slot, c, cold, town.Name);
                if (!cold.InCombat)
                    EnsureSingleLockedSlaveShackles(world, town.Number, cold);
                if (cold.InWhat is { Length: > 0 } cageId && rec.CageId != cageId) rec.CageId = cageId;
                ClearSlaveJobs(world, slot, cold);
                rec.WorkSite = "";
                _slaveUnwatchedSince.Remove(id);
                continue;
            }

            EnsureSlaveSquadAndPackage(world, slot, c, cold, town.Name);
            if (!cold.InCombat)
                EnsureSingleLockedSlaveShackles(world, town.Number, cold);

            // If an uncaged, uncarried slave somehow gets outside the town perimeter (e.g. fleeing), tag them escaped so guards pursue them.
            if (cold.CarriedBy.IsNone && cold.Medical is { Incapacitated: false })
            {
                var pos = table.Next[slot].Position;
                var centre = Centre(town);
                float fleeR = town.Radius + SlaveFleeMargin;
                if (Vector2.DistanceSquared(new(pos.X, pos.Z), centre) > fleeR * fleeR)
                {
                    string? workSiteId = rec.WorkSite.Length > 0 ? rec.WorkSite
                        : !string.IsNullOrEmpty(cold.OperateSite) ? cold.OperateSite
                        : !string.IsNullOrEmpty(cold.Running?.Site) ? cold.Running.Site
                        : null;
                    bool workingOutThere = workSiteId is not null
                        && ((world.Buildings.Find(workSiteId) is { } ws && ws.Owner == town.Owner && TownOf(world, ws) == town.Number)
                            || (ProductionSystem.IsNatural(workSiteId) && PostAt(world, town.Number, workSiteId) is not null));
                    if (!workingOutThere)
                    {
                        ClearSlaveJobs(world, slot, cold);
                        rec.WorkSite = "";
                        _slaveUnwatchedSince.Remove(id);
                        FixtureRegistry.TagEscaped(world, cold);
                        RestoreReleasedSlaveAi(world, cold);
                        TownOf(rec.Town).Tell(world.GameHours, $"{cold.Name} tried to flee the town");
                        Log($"{town.Name}: slave {cold.Name} fled past the town edge (tagged escaped)");
                        _dirty = true;
                        continue;
                    }
                }
            }

            var state = TownOf(rec.Town);
            bool daytime = OnShift(Shift.Day, world.GameHours);
            bool able = cold.Medical is { Incapacitated: false } && cold.CarriedBy.IsNone && (IsRobot(cold) || cold.Medical.Hunger >= Hungry);
            bool wantWork = SlaveryAllowed(state) && daytime && able;

            // Outside their cage: require a conscious jailor on duty during work hours, or legitimate watch continuity (an off-shift custom jailor
            // near town at sunset, or conscious home town guards covering for a convoy-away or raid-KO'd paid jailor) so slaves do not falsely mass-escape.
            int jailorSquad = ActiveJailorSquad(world, rec.Town);
            if (jailorSquad < 0)
                jailorSquad = TownFallbackSlaveWatchSquad(world, town, rec.Town, wantWork);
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
                    RestoreReleasedSlaveAi(world, cold);
                    TownOf(rec.Town).Tell(world.GameHours, $"{cold.Name} saw no jailor on watch and made a break for it");
                    Log($"{town.Name}: slave {cold.Name} escaped (no jailor on duty)");
                    _dirty = true;
                }
                continue;
            }

            _slaveUnwatchedSince.Remove(id);
            if (jailorSquad >= 0 && cold.SlaveMaster != jailorSquad)
                cold.SlaveMaster = jailorSquad;

            if (wantWork)
            {
                string? buildSite = FindTownConstructionSite(world, town, table.Next[slot].Position, cold);
                string? site = KeepOrPickSlaveMachine(world, town.Number, id, rec.WorkSite);
                if (buildSite is not null || site is not null)
                {
                    string nextSite = site ?? "";
                    if (rec.WorkSite != nextSite)
                    {
                        rec.WorkSite = nextSite;
                        if (nextSite.Length > 0)
                            Log($"{town.Name}: slave {cold.Name} assigned to work {NameOfSite(world, nextSite)}");
                        else
                            Log($"{town.Name}: slave {cold.Name} assigned to help build in town");
                        _dirty = true;
                    }
                    DriveSlaveWorkOrder(world, slot, c, cold, site, buildSite);
                    continue;
                }
            }

            // Off work (nighttime, policy off, hungry, or no open machine): keep WorkSite while still outside town.Radius so the escape
            // check never falsely tags an outer-farm slave as escaped 1 second after sunset.
            var retPos = table.Next[slot].Position;
            bool insideRadius = Vector2.DistanceSquared(new(retPos.X, retPos.Z), Centre(town)) <= town.Radius * town.Radius;
            if (rec.WorkSite.Length > 0 && insideRadius)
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
                if (SlaveFits(world, town, posts, post, slaveId)) return currentSite;
                break;
            }
        }

        string? fallbackFull = null;
        foreach (var post in posts)
        {
            if (post.Kind != PostKind.Machine) continue;
            if (!SlaveFits(world, town, posts, post, slaveId)) continue;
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
    /// Whether slave <paramref name="slaveId"/> may work <paramref name="post"/>: a place free on it, and its line neither closed nor at the
    /// number of places the player left it (slaves and daytime workers on the line counted together).
    /// </summary>
    bool SlaveFits(World world, int town, IEnumerable<WorkPost> posts, WorkPost post, ulong slaveId)
    {
        if (SlaveAndResidentCountOn(post, slaveId) >= post.Places) return false;
        if (_linePlaces.Count == 0 || world.Buildings.FindTown(town) is not { } t || KeyOf(t) is not { } key) return true;
        string line = LineOf(post);
        if (PlacesLimit(key, line) is not { } n) return true;
        if (n == 0) return false;
        int count = HoldersOnLine(world, key, line, Shift.Day);
        foreach (var (sid, srec) in _slaves)
        {
            if (sid == slaveId || srec.WorkSite.Length == 0) continue;
            foreach (var p in posts)
                if (p.Site.Id == srec.WorkSite && LineOf(p) == line) { count++; break; }
        }
        return count < n;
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
    /// Whether <paramref name="site"/> can actually be worked right now by a town slave without failing with "not enough resources":
    /// repairs on complete damaged buildings, unfinished sites with already-delivered materials waiting to be built (<c>!site.Stalled</c>),
    /// or stalled blueprints whose missing materials are carried by <paramref name="slaveCold"/> or available in the town's Town Stock / machine
    /// outputs (with room in the slave's pack when checked).
    /// </summary>
    bool CanSlaveBuildSite(World world, PlayerTown town, BuildSite site, CharacterCold? slaveCold)
    {
        if (site.Complete) return site.NeedsWork;
        if (!site.Stalled) return true;

        var inv = slaveCold?.Inventory;
        foreach (var mat in site.Materials)
        {
            if (mat.Delivered >= mat.Required || string.IsNullOrEmpty(mat.Item)) continue;
            if (inv is not null && CarriesRecordAnywhere(inv, mat.Item)) return true;

            bool hasRoom = inv is null || (_data.Items.Create(mat.Item, 1) is { } unit && inv.HasRoomFor(unit));
            if (!hasRoom) continue;

            foreach (var (m, b) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
            {
                if (m.Data.IsStorage)
                {
                    if (m.Closed || m.Storage is not { } st || !IsTownStock(world, b) || IsArmory(b)) continue;
                    foreach (var it in st.Items)
                        if (it.Section == Carried && it.Contents is null && it.Quantity > 0 && it.Record == mat.Item)
                            return true;
                }
                else if (m.Output is { Count: > 0 } output && output.Recipe.Item == mat.Item)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Nearest incomplete or damaged player-owned building in <paramref name="town"/> that a slave can actually build or repair right now
    /// (skipping stalled blueprints with no available materials so slaves never spam "not enough resources"), or null when none.
    /// </summary>
    string? FindTownConstructionSite(World world, PlayerTown town, Vector3 near, CharacterCold? slaveCold = null)
    {
        string? best = null;
        float bestD2 = float.MaxValue;
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).AllOwnedSites)
        {
            if (site.Destroyed) continue;
            if (site.Complete && !site.NeedsWork) continue;
            if (!CanSlaveBuildSite(world, town, site, slaveCold)) continue;
            float d2 = Vector3.DistanceSquared(site.Position, near);
            if (d2 < bestD2) { bestD2 = d2; best = site.Id; }
        }
        return best;
    }

    /// <summary>
    /// Whether <paramref name="town"/> currently has any workable incomplete or damaged player-owned building that slaves can help construct or repair.
    /// </summary>
    bool HasTownConstruction(World world, PlayerTown town) => FindTownConstructionSite(world, town, Vector3.Zero) is not null;

    /// <summary>
    /// Drives an enslaved non-player worker using a Priority-1 order (<see cref="World.GiveOrder"/>) so <c>OrderStep</c> suppresses their original
    /// faction's Priority-4 bandit/patrol AI (which otherwise overrides Priority-5 perma-jobs and makes them run off or fight each other).
    /// Prioritizes town construction (<see cref="TaskType.Build"/>) when available, else operates their assigned machine.
    /// </summary>
    static void DriveSlaveWorkOrder(World world, int slot, CharacterId c, CharacterCold cold, string? machineSite, string? buildSite)
    {
        if (cold.Running is { Row: (TaskType)SlaveCageRow })
            TaskStart.End(world, slot, TaskEnd.Stopped);

        var front = cold.OrderQueue.Front;
        if (buildSite is not null)
        {
            if (front is { Row: TaskType.Build } && front.Site == buildSite) return;
            var check = world.GiveOrder(c, TaskType.Build, site: buildSite);
            if (check.Verdict == OrderVerdict.Run) return;
        }

        if (machineSite is not null)
        {
            if (front is { Row: TaskType.OperateMachinery } && front.Site == machineSite) return;
            world.GiveOrder(c, TaskType.OperateMachinery, site: machineSite);
        }
    }

    /// <summary>
    /// Sends an enslaved worker back into their home cage (or any free player-owned cage in town) via <see cref="SlaveCageRow"/>.
    /// </summary>
    void DriveSlaveReturnToCage(World world, PlayerTown town, ulong id, CharacterId c, int slot, CharacterCold cold, SlaveRecord rec)
    {
        var table = world.Characters;
        var pos = table.Next[slot].Position;
        Fixture? cage = rec.CageId.Length > 0 ? world.Fixtures.Find(rec.CageId) : null;
        if (cage is null || cage.Kind != FixtureKind.Cage || !FixtureRegistry.IsFree(table, cage)
            || !CageAllowed(world, cage.Id)
            || CageBuildingOf(world, cage.Id) is not { Complete: true, Destroyed: false } csite || csite.Owner != town.Owner || TownOf(world, csite) != town.Number)
        {
            cage = FreeTownCage(world, town.Number, exceptSlaveId: id);
            if (cage is not null) rec.CageId = cage.Id;
        }

        if (cage is null)
        {
            var centre = Centre(town);
            if (Vector2.DistanceSquared(new(pos.X, pos.Z), centre) > town.Radius * town.Radius)
            {
                if (cold.InCombat || cold.Medical is { Incapacitated: true } || !cold.CarriedBy.IsNone) return;
                if (cold.OrderQueue.Front is not { IsMove: true } || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    world.GiveOrder(c, TaskType.MoveCusOrdered, point: new Vector3(centre.X, pos.Y, centre.Y));
                return;
            }
            ClearSlaveJobs(world, slot, cold);
            return;
        }

        if (cold.InCombat || cold.Medical is { Incapacitated: true } || !cold.CarriedBy.IsNone)
            return;

        float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(cage.Position.X, cage.Position.Z));
        float reach = table.Next[slot].Task != (byte)CharacterTask.GoTo ? 45f : 36f;
        if (d <= reach)
        {
            ClearSlaveJobs(world, slot, cold);
            TaskStart.Stand(table, slot);
            if (world.Fixtures.Imprison(world, c, cage, prisonTime: 100f))
            {
                EnsureSingleLockedSlaveShackles(world, town.Number, cold);
                if (rec.WorkSite.Length > 0) rec.WorkSite = "";
                Log($"{town.Name}: slave {cold.Name} returned to cage {cage.Id}");
                _dirty = true;
            }
            return;
        }

        // Priority-1 move order beats the slave's original faction AI on the walk back to their cage.
        if (cold.OrderQueue.Front is not { IsMove: true } || table.Next[slot].Task != (byte)CharacterTask.GoTo)
            world.GiveOrder(c, TaskType.MoveCusOrdered, point: cage.Position);
    }

    /// <summary>
    /// Starts a proper <see cref="CharacterTask.GoTo"/> task under the character's existing <paramref name="row"/> job so
    /// <see cref="DecisionSystem"/> keeps the job running while walking.
    /// </summary>
    static void WalkForJob(World world, int slot, CharacterCold cold, TaskType row, Vector3 point, byte mode = SpeedMode.Walk)
    {
        int jobIdx = cold.Jobs.FindIndex(j => j.Type == row);
        if (jobIdx < 0) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, row, TaskSource.Job)
        {
            Job = jobIdx,
            Point = point,
            Mode = mode,
        });
    }

    /// <summary>
    /// Removes Fiefdom's slave work and cage-return jobs from <paramref name="cold"/>.
    /// </summary>
    static void ClearSlaveJobs(World world, int slot, CharacterCold cold)
    {
        if (cold.OrderQueue.Count > 0) cold.OrderQueue.Clear();
        if (cold.Running is { Row: (TaskType)SlaveCageRow or TaskType.OperateMachinery or TaskType.JobBuilder or TaskType.Build })
            TaskStart.End(world, slot, TaskEnd.Stopped);
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            if (cold.Jobs[i].Type is (TaskType)SlaveCageRow or TaskType.OperateMachinery or TaskType.JobBuilder)
                cold.Jobs.RemoveAt(i);
    }

    /// <summary>
    /// Home cages reserved by active non-escaped town slaves (<c>SlaveState == 1</c> or unloaded kept slaves), excluding <paramref name="exceptSlaveId"/>
    /// so a returning slave can reclaim their own cage. Escaped slaves (<c>SlaveState == 2</c>) never hold a reservation.
    /// </summary>
    HashSet<string> ReservedSlaveCages(World world, int town, int townOwner, ulong exceptSlaveId = 0)
    {
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        if (world.Buildings.FindTown(town) is { } pt && KeyOf(pt) is { } ptKey)
            AddReservedTransferCages(ptKey, reserved);
        if (_slaves.Count == 0) return reserved;
        var table = world.Characters;
        IReadOnlySet<LastingId>? kept = null;
        foreach (var (sid, rec) in _slaves)
        {
            if (sid == exceptSlaveId || rec.CageId.Length == 0) continue;
            if (FindTown(world, rec.Town) is not { } st || st.Number != town) continue;
            var sc = world.LastingIds.Find(new LastingId(sid));
            if (sc.IsNone)
            {
                kept ??= world.LastingIds.KeptIds();
                if (kept.Contains(new LastingId(sid))) reserved.Add(rec.CageId);
                continue;
            }
            if (!table.TryResolveNext(sc, out int sslot) || table.Cold(sslot) is not { Medical.Dead: false } scold) continue;
            if (scold.SlaveState == 1 && scold.SlaveOwner == townOwner)
                reserved.Add(rec.CageId);
        }
        return reserved;
    }

    /// <summary>
    /// Finds a free player-owned cage inside <paramref name="town"/>, excluding cages claimed by guards or jailors or reserved by active town slaves.
    /// </summary>
    Fixture? FreeTownCage(World world, int town, ulong exceptSlaveId = 0)
    {
        var table = world.Characters;
        int townOwner = world.Buildings.FindTown(town)?.Owner ?? world.Player.Faction;
        var reserved = ReservedSlaveCages(world, town, townOwner, exceptSlaveId);
        foreach (var cage in TownCages(world, town))
        {
            if (!FixtureRegistry.IsFree(table, cage) || !CageAllowed(world, cage.Id)
                || CageClaimedByGuard(cage.Id) || CageGivenUp(cage.Id) || reserved.Contains(cage.Id)) continue;
            bool jailorClaimed = false;
            foreach (var r in _jailorRounds.Values)
                if (r.Task == JailorTask.CageHostile && r.CageId == cage.Id) { jailorClaimed = true; break; }
            if (!jailorClaimed) return cage;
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
        int playerFaction = town.Owner;
        CharacterId best = CharacterId.None;
        float bestD2 = float.MaxValue;

        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: false } cold || cold.Faction == playerFaction) continue;
            if (!cold.CarriedBy.IsNone || cold.Race is not { Carriable: true }) continue;
            if (cold.Medical is not { Dead: false, Incapacitated: true }) continue;
            if (SquadRegistry.IsAnimal(cold)) continue;
            if (cold.SlaveState == 1 && cold.SlaveOwner == playerFaction) continue;   // the town's own enslaved workers
            if (HasReleaseAmnesty(cold, playerFaction)) continue;

            var pos = table.Next[s].Position;
            float d2 = (pos.X - centre.X) * (pos.X - centre.X) + (pos.Z - centre.Y) * (pos.Z - centre.Y);
            if (d2 > r2) continue;

            bool escapedSlave = cold.SlaveState == 2 && cold.SlaveOwner == playerFaction;
            bool hostile = escapedSlave
                || IsLiveEnemy(playerFaction, cold.Faction)
                || MarkedOnSight(state, cold);
            if (!hostile || ExecutedWhenDown(state, cold)) continue;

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
        if (world.Buildings.FindTown(town) is not { } pt) return null;
        int townOwner = pt.Owner;
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.Medical is { Dead: true } || SquadRegistry.IsAnimal(cold)) continue;
            if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } site || site.Owner != townOwner
                || cold.Faction == townOwner || TownOf(world, site) != town || !CageAllowed(world, cageId))
                continue;
            bool alreadyTracked = cold.SlaveState == 1 && cold.SlaveOwner == site.Owner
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
        if (!SlaveryAllowed(state) || !OnShift(Shift.Day, world.GameHours)) return null;
        if (KeepOrPickSlaveMachine(world, town.Number, 0, "") is null && !HasTownConstruction(world, town)) return null;

        var table = world.Characters;
        foreach (var (id, rec) in _slaves)
        {
            if (rec.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int s) || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.SlaveState != 1 || cold.SlaveOwner != TownOwnerIndex(world, state.Key)) continue;
            if (!CageAllowed(world, cageId) || CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } cageSite
                || cageSite.Owner != town.Owner || TownOf(world, cageSite) != town.Number) continue;
            if (cold.Medical is not { Dead: false, Incapacitated: false } med || (!IsRobot(cold) && med.Hunger < Hungry)) continue;
            if (IsClaimedByOtherJailor(c)) continue;
            return (c, cageId);
        }
        return null;
    }

    /// <summary>
    /// Finds hungry caged prisoners and hungry working town slaves in <paramref name="town"/> who carry no food, hungriest first.
    /// </summary>
    List<(CharacterId Prisoner, string? CageId, float Hunger)> FindHungryPrisoners(World world, int town, string townKey, ulong jailorId = 0, float maxHunger = BringFoodBelow)
    {
        var list = new List<(CharacterId Prisoner, string? CageId, float Hunger)>();
        int townOwner = world.Buildings.FindTown(town)?.Owner ?? TownOwnerIndex(world, townKey);
        bool asked = jailorId != 0 && FiefdomApi.DecisionHooks.Length > 0;
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (IsRobot(cold) || cold.Medical is not { Dead: false } med || med.Fed > 0) continue;
            float baseLimit = asked && !cold.LastingId.IsNone ? DecidePrisonerCare(world, townKey, jailorId, cold.LastingId.Value, BringFoodBelow) : BringFoodBelow;
            float hungerLimit = MathF.Min(baseLimit, maxHunger);
            if (med.Hunger >= hungerLimit) continue;
            if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } site || site.Owner != townOwner || TownOf(world, site) != town || !CageAllowed(world, cageId))
                continue;
            if (cold.Inventory is null || HasFoodAnywhere(cold.Inventory)) continue;
            var cid = table.IdOf(s);
            if (!cold.LastingId.IsNone && _mealSkip.TryGetValue(cold.LastingId.Value, out long mSkip) && mSkip > world.Tick) continue;
            if (IsClaimedByOtherJailor(cid)) continue;
            list.Add((cid, cageId, med.Hunger));
        }

        // Also feed hungry town slaves who are out working.
        foreach (var (id, rec) in _slaves)
        {
            if (rec.Town != townKey) continue;
            if (_mealSkip.TryGetValue(id, out long sSkip) && sSkip > world.Tick) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int s) || table.Cold(s) is not { IsImprisoned: false, SlaveState: 1 } cold) continue;
            if (IsRobot(cold) || cold.Medical is not { Dead: false } med || med.Fed > 0) continue;
            float baseLimit = asked ? DecidePrisonerCare(world, townKey, jailorId, id, BringFoodBelow) : BringFoodBelow;
            float slaveLimit = MathF.Min(baseLimit, maxHunger);
            if (med.Hunger >= slaveLimit) continue;
            if (cold.Inventory is null || HasFoodAnywhere(cold.Inventory)) continue;
            if (IsClaimedByOtherJailor(c)) continue;
            list.Add((c, null, med.Hunger));
        }
        list.Sort(static (a, b) =>
        {
            int cmp = a.Hunger.CompareTo(b.Hunger);
            return cmp != 0 ? cmp : a.Prisoner.Slot.CompareTo(b.Prisoner.Slot);
        });
        return list;
    }

    bool IsClaimedByOtherJailor(CharacterId target)
    {
        foreach (var r in _jailorRounds.Values)
        {
            if (r.Target == target) return true;
            if (r.FeedQueue is { } q && q.Contains(target)) return true;
        }
        return CaptiveClaimed(target);
    }

    JailorRound? PlanJailorFeedRound(World world, PlayerTown town, TownState state, ulong jailorId, float maxHunger)
    {
        var table = world.Characters;
        var hungry = FindHungryPrisoners(world, town.Number, state.Key, jailorId, maxHunger);
        if (hungry.Count == 0) return null;

        Inventory? jInv = null;
        Vector3 jPos = default;
        var jc = jailorId != 0 ? world.LastingIds.Find(new LastingId(jailorId)) : CharacterId.None;
        if (!jc.IsNone && table.TryResolveNext(jc, out int jslot) && table.Cold(jslot) is { Inventory: { } ji })
        {
            jInv = ji;
            jPos = table.Next[jslot].Position;
        }
        if (jInv is null) return null;

        int batchCap = jInv.Backpack?.Contents is not null ? 6 : 4;
        var batch = hungry.Take(batchCap).ToList();
        var picked = PickMealBox(world, town, jPos, jInv);
        if (picked is null) return null;
        string foodBox = picked.Value.Site.Id;
        var first = batch[0];
        var queue = batch.Count > 1 ? batch.Skip(1).Select(x => x.Prisoner).ToList() : null;
        return new JailorRound
        {
            Task = JailorTask.FeedPrisoner,
            Target = first.Prisoner,
            CageId = first.CageId,
            FoodBox = foodBox,
            FeedQueue = queue,
        };
    }

    void PruneRecruitTries(World world)
    {
        var table = world.Characters;
        HashSet<LastingId>? kept = null;
        List<ulong>? drop = null;
        foreach (ulong pid in _recruitTries.Keys)
        {
            var c = world.LastingIds.Find(new LastingId(pid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot))
            {
                kept ??= world.LastingIds.KeptIds();
                if (!kept.Contains(new LastingId(pid))) (drop ??= []).Add(pid);
                continue;
            }
            if (!table.Next[slot].Alive || table.Cold(slot) is not { Medical.Dead: false, IsImprisoned: true } cold
                || SentenceOf(cold) != Sentence.Recruit)
                (drop ??= []).Add(pid);
        }
        if (drop is null) return;
        foreach (ulong pid in drop) _recruitTries.Remove(pid);
        _dirty = true;
    }

    bool TownHasActiveJailor(string townKey)
    {
        foreach (var tk in _jailors.Values)
            if (tk == townKey) return true;
        foreach (var (cid, _) in _customJobHolders)
            if (_residents.TryGetValue(cid, out var r) && r.Town == townKey && HasCustomDuty(cid, CustomDutyKind.Jailor))
                return true;
        return false;
    }

    CharacterCold? FirstActiveJailorCold(World world, string townKey)
    {
        var table = world.Characters;
        foreach (var (cid, key) in _jailors)
        {
            if (key != townKey) continue;
            var c = world.LastingIds.Find(new LastingId(cid));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Next[slot].Alive
                && table.Cold(slot) is { Medical: { Dead: false, Incapacitated: false } } jc)
                return jc;
        }
        foreach (var (cid, _) in _customJobHolders)
        {
            if (!_residents.TryGetValue(cid, out var r) || r.Town != townKey || !HasCustomDuty(cid, CustomDutyKind.Jailor)) continue;
            var c = world.LastingIds.Find(new LastingId(cid));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Next[slot].Alive
                && table.Cold(slot) is { Medical: { Dead: false, Incapacitated: false } } jc)
                return jc;
        }
        return null;
    }

    bool CanJoinRecruitSquad(World world, CharacterCold prisoner, Squad? homeSquad)
    {
        if (_population is null || prisoner.IsPlayer || IsHumanFaction(world, prisoner.Faction)) return false;
        if (prisoner.SlaveState == 1 && prisoner.SlaveOwner >= 0 && IsHumanFaction(world, prisoner.SlaveOwner)) return false;
        if (homeSquad is not { Dead: false, PlatoonId: < 0 }) return false;
        if (homeSquad.Members.Count >= MpBridge.MaxSquadSize(world, _data)) return false;
        if (!homeSquad.Uncounted && MpBridge.CappedHeads(world, homeSquad.Faction) >= MpBridge.MaxFactionSize(world, homeSquad.Faction, _data))
            return false;
        return true;
    }

    bool CanTownAdmitRecruit(World world, PlayerTown town, TownState state, CharacterCold prisoner, bool byPlayer, out Home? targetHome, out string blockReason)
    {
        targetHome = null;
        blockReason = "";
        if (SquadRegistry.IsAnimal(prisoner)) { blockReason = "animals cannot be recruited"; return false; }
        if (prisoner.Faction == town.Owner || prisoner.IsPlayer || IsHumanFaction(world, prisoner.Faction))
        {
            blockReason = "already in faction";
            return false;
        }
        if (prisoner.SlaveState == 1 && prisoner.SlaveOwner == town.Owner)
        {
            blockReason = "already enslaved here";
            return false;
        }
        if (!byPlayer && IsSettlerBlocked(state, prisoner)) { blockReason = "race blocked in Settlers"; return false; }
        if (ResidentsOf(state.Key) >= state.Cap) { blockReason = "at resident cap"; return false; }

        if (IsRobot(prisoner)) return true;

        var homes = Homes(world, town);
        if (homes.Count == 0) { blockReason = "no resident home"; return false; }
        targetHome = homes.FirstOrDefault(h => h.Free > 0);
        if (targetHome is null)
        {
            blockReason = "no free bed";
            return false;
        }
        return true;
    }

    static float AvgCombatLevel(CharacterCold? cold)
    {
        if (cold?.Stats is not { } s) return 5f;
        return (s[StatsEnumerated.MeleeAttack] + s[StatsEnumerated.MeleeDefence] + s[StatsEnumerated.Toughness]) / 3f;
    }

    static float AvgJailorPresence(CharacterCold? cold)
    {
        if (cold?.Stats is not { } s) return 5f;
        return (s[StatsEnumerated.MeleeAttack] + s[StatsEnumerated.Toughness] + s[StatsEnumerated.Strength]) / 3f;
    }

    int ComputeRecruitChancePercent(World world, PlayerTown town, TownState state, CharacterCold? jailor, int prisonerSlot, CharacterCold prisoner, int priorAttempts)
    {
        int chance = 35;
        if (IsRobot(prisoner) || prisoner.Medical is { Hunger: >= 2.4f }) chance += 10;
        var (pullScore, _) = Pull(world, town, state);
        chance += Math.Clamp(pullScore / 10, 0, 10);
        if (jailor is not null)
        {
            int skillDelta = (int)MathF.Round((AvgJailorPresence(jailor) - AvgCombatLevel(prisoner)) * 0.6f);
            chance += Math.Clamp(skillDelta, -25, 20);
        }
        if (prisonerSlot >= 0 && CageableHostile(world.Characters.IdOf(prisonerSlot), prisoner, state, town.Owner))
            chance -= 15;
        int pers = prisonerSlot >= 0 ? PersonalityOf(world, prisonerSlot, prisoner) : Steward.Normal;
        chance += pers switch
        {
            Steward.Fearful or Steward.Traitorous => 15,
            Steward.Honourable or Steward.Cruel => -10,
            _ => 0,
        };
        chance += Math.Min(20, priorAttempts * 5);
        return Math.Clamp(chance, 10, 85);
    }

    static string RecruitRefusalBark(int personality) => personality switch
    {
        Steward.Cruel => "Save your breath. I would rather rot here.",
        Steward.Honourable => "My loyalty is not for sale.",
        Steward.Fearful => "I do not trust you... leave me be.",
        Steward.Traitorous => "Not enough incentive yet. Ask again later.",
        _ => "No deal. Not today.",
    };

    string BuildRecruitStatus(World world, PlayerTown town, TownState state, int prisonerSlot, CharacterCold cold, ulong plid, bool byPlayer)
    {
        if (!TownHasActiveJailor(state.Key)) return FiefdomText.T("needs a jailor assigned");
        if (plid != 0 && IsCaptiveInTransit(plid)) return FiefdomText.T("in transit");
        if (!CanTownAdmitRecruit(world, town, state, cold, byPlayer, out _, out string blockReason))
            return FiefdomText.T($"waiting: {FiefdomText.T(blockReason)}");
        if (cold.Medical is { Incapacitated: true }) return FiefdomText.T("waiting to wake up");
        if (!IsRobot(cold) && cold.Medical is { Hunger: < 1.5f }) return FiefdomText.T("waiting: hungry");

        int prior = plid != 0 ? _recruitTries.GetValueOrDefault(plid).Attempts : 0;
        var jailorCold = FirstActiveJailorCold(world, state.Key);
        int chance = ComputeRecruitChancePercent(world, town, state, jailorCold, prisonerSlot, cold, prior);
        if (plid != 0 && _recruitTries.TryGetValue(plid, out var rt) && rt.NextTryHours > world.GameHours)
        {
            int hrs = Math.Max(1, (int)Math.Ceiling(rt.NextTryHours - world.GameHours));
            return FiefdomText.T($"~{chance}% · retry in {hrs}h ({rt.Attempts} tries)");
        }
        return FiefdomText.T($"~{chance}% · awaiting jailor");
    }

    (CharacterId Prisoner, string CageId)? FindPrisonerToRecruit(World world, PlayerTown town, TownState state)
    {
        var table = world.Characters;
        double now = world.GameHours;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.Medical is not { Dead: false, Incapacitated: false } med || SquadRegistry.IsAnimal(cold)) continue;
            if (cold.Faction == town.Owner || SentenceOf(cold) != Sentence.Recruit) continue;
            if (!IsRobot(cold) && med.Hunger < 1.5f) continue;
            if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } site || site.Owner != town.Owner
                || TownOf(world, site) != town.Number || !CageAllowed(world, cageId))
                continue;
            ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
            if (lid != 0 && IsCaptiveInTransit(lid)) continue;
            if (lid != 0 && _recruitTries.TryGetValue(lid, out var rt) && now < rt.NextTryHours) continue;
            bool byPlayer = lid != 0 && _sentences.TryGetValue(lid, out var mark) && mark.ByPlayer;
            if (!CanTownAdmitRecruit(world, town, state, cold, byPlayer, out _, out _)) continue;
            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid)) continue;
            return (cid, cageId);
        }
        return null;
    }

    /// <summary>
    /// Plans the next jailor errand: (1) critical starvation feeding (&lt; 1.5), (2) cage downed hostiles / escaped slaves, (3) enslave caged
    /// prisoners if policy is on, (4) release enslaved workers to open machines by day, (5) attempt recruitment on prisoners sentenced to Recruit,
    /// (6) routine feeding (&lt; BringFoodBelow).
    /// </summary>
    JailorRound? PlanJailorRound(World world, PlayerTown town, TownState state, ulong jailorId = 0)
    {
        if (PlanJailorFeedRound(world, town, state, jailorId, 1.5f) is { } urgentFeed)
            return urgentFeed;

        bool raidActive = _mustered.ContainsKey(state.Key)
            || (_lastFight.TryGetValue(state.Key, out long lastF) && world.Tick - lastF < FightOverTicks)
            || TownInActiveFight(world, town, state);
        if (!raidActive && AutoCagingAllowed(state) && FreeTownCage(world, town.Number) is { } freeCage)
        {
            var hostile = FindDownedHostile(world, town, state);
            if (!hostile.IsNone)
            {
                return new JailorRound { Task = JailorTask.CageHostile, Target = hostile, CageId = freeCage.Id };
            }
        }

        if (SlaveryAllowed(state) && FindPrisonerToEnslave(world, town.Number) is { } toEnslave)
            return new JailorRound { Task = JailorTask.EnslavePrisoner, Target = toEnslave.Prisoner, CageId = toEnslave.CageId };

        if (FindSlaveToRelease(world, town, state) is { } toRelease)
            return new JailorRound { Task = JailorTask.ReleaseSlaveToWork, Target = toRelease.Slave, CageId = toRelease.CageId };

        if (FindPrisonerToRecruit(world, town, state) is { } toRecruit)
            return new JailorRound { Task = JailorTask.RecruitPrisoner, Target = toRecruit.Prisoner, CageId = toRecruit.CageId };

        if (PlanJailorFeedRound(world, town, state, jailorId, BringFoodBelow) is { } routineFeed)
            return routineFeed;

        return null;
    }

    void DriveJailorRound(World world, PlayerTown town, TownState state, ulong id, CharacterId c, int slot, CharacterCold cold, JailorRound round)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(round.Target, out int ts) || table.Cold(ts) is not { Medical.Dead: false } targetCold)
        {
            DropJailorCaptiveIfCarried(world, c, slot, cold, round);
            FinishJailorRound(world, id, slot);
            return;
        }

        switch (round.Task)
        {
            case JailorTask.CageHostile:
                if (HasReleaseAmnesty(targetCold, town.Owner))
                {
                    DropJailorCaptiveIfCarried(world, c, slot, cold, round);
                    FinishJailorRound(world, id, slot);
                    return;
                }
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
                        if (cage is null)
                        {
                            var cat = table.Next[slot].Position;
                            if (InTown(cat, town) && MayCarryOut(targetCold, town.Owner) && !_noCarryOut.Contains(round.Target)
                                && DumpPointFor(world, town, cat, LiveTowns(world), out var dump, out bool viaGate))
                            {
                                _jailorRounds.Remove(id);
                                _captiveJobs[id] = new CaptiveJob
                                {
                                    Town = state.Key, Target = round.Target, TargetName = targetCold.Name,
                                    Dump = dump, ViaGate = viaGate, PickedUp = true,
                                    WalkLimit = world.Tick + WalkTicks(Vector3.Distance(cat, dump)),
                                };
                                Log($"{town.Name}: jailor {cold.Name} found cages full for {targetCold.Name}; carrying {(viaGate ? "outside the gate" : "out of town")}");
                                return;
                            }
                            PutCaptiveDown(world, c, slot, round.Target);
                            FinishJailorRound(world, id, slot);
                            return;
                        }
                        round.CageId = cage.Id;
                        round.CagingSent = false;
                    }
                    if (!round.CagingSent)
                    {
                        world.Defer(new PutInCageOrder([c]) { Tick = world.Tick + 1, Cage = cage.Id });
                        round.CagingSent = true;
                        round.WalkStarted = world.Tick;
                        float cageDist = Vector2.Distance(new(table.Next[slot].Position.X, table.Next[slot].Position.Z), new(cage.Position.X, cage.Position.Z));
                        round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * cageDist);
                    }
                    else if (world.Tick > round.WalkLimit)
                    {
                        if (round.CageId is { } failedCage) NoteCageFailure(world.Tick, failedCage, cold.Name);
                        PutCaptiveDown(world, c, slot, round.Target);
                        FinishJailorRound(world, id, slot);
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
                    float pd = Vector2.Distance(new(table.Next[slot].Position.X, table.Next[slot].Position.Z), new(table.Next[ts].Position.X, table.Next[ts].Position.Z));
                    round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * pd);
                }
                else if (world.Tick > round.WalkLimit)
                {
                    NoteReachFailure(world.Tick, round.Target, table.Next[ts].Position, cold.Name, targetCold.Name);
                    FinishJailorRound(world, id, slot);
                }
                break;

            case JailorTask.EnslavePrisoner:
                if (!SlaveryAllowed(state) || !targetCold.IsImprisoned || !SentencedToSlavery(targetCold) || round.CageId is null
                    || !CageAllowed(world, round.CageId)
                    || CageBuildingOf(world, round.CageId) is not { Complete: true, Destroyed: false } cageSite)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                var cagePos = CagePositionOf(world, round.CageId, cageSite);
                var pos = table.Next[slot].Position;
                float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(cagePos.X, cagePos.Z));
                if (d <= 28f)
                {
                    string beforeName = targetCold.Name;
                    bool changed = EnslaveCharacter(world, town.Number, ts, round.Target, targetCold, cold.SquadId, state.Key, round.CageId, out int strippedCount);
                    if (changed)
                    {
                        string whoText = !string.Equals(beforeName, targetCold.Name, StringComparison.Ordinal)
                            ? $"{targetCold.Name} ({beforeName})"
                            : targetCold.Name;
                        state.Tell(world.GameHours, $"{cold.Name} enslaved {whoText}");
                        Log($"{town.Name}: jailor {cold.Name} enslaved {whoText} (stripped {strippedCount} item(s), shaved={targetCold.Shaved})");
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, cagePos);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;

            case JailorTask.ReleaseSlaveToWork:
                if (!SlaveryAllowed(state) || !OnShift(Shift.Day, world.GameHours)
                    || !targetCold.IsImprisoned || targetCold.SlaveState != 1 || targetCold.SlaveOwner != town.Owner
                    || round.CageId is null || !CageAllowed(world, round.CageId) || CageBuildingOf(world, round.CageId) is not { Complete: true, Destroyed: false } relCage)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                var relPos = CagePositionOf(world, round.CageId, relCage);
                var rpos = table.Next[slot].Position;
                float rd = Vector2.Distance(new Vector2(rpos.X, rpos.Z), new Vector2(relPos.X, relPos.Z));
                if (rd <= 28f)
                {
                    if (world.Fixtures.Release(world, round.Target, town.Owner, jailer: true))
                    {
                        if (cold.SquadId >= 0) targetCold.SlaveMaster = cold.SquadId;
                        if (!targetCold.LastingId.IsNone && _slaves.TryGetValue(targetCold.LastingId.Value, out var srec)
                            && table.TryResolveNext(round.Target, out int relSlot))
                        {
                            string? bSite = FindTownConstructionSite(world, town, table.Next[relSlot].Position, targetCold);
                            string? mSite = KeepOrPickSlaveMachine(world, town.Number, targetCold.LastingId.Value, srec.WorkSite);
                            srec.WorkSite = mSite ?? "";
                            DriveSlaveWorkOrder(world, relSlot, round.Target, targetCold, mSite, bSite);
                        }
                        state.Tell(world.GameHours, $"{cold.Name} let {targetCold.Name} out to work");
                        Log($"{town.Name}: jailor {cold.Name} released slave {targetCold.Name} for daytime work");
                        _dirty = true;
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, relPos);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;

            case JailorTask.RecruitPrisoner:
            {
                if (!targetCold.IsImprisoned || SentenceOf(targetCold) != Sentence.Recruit || targetCold.Medical is { Incapacitated: true }
                    || round.CageId is null || !CageAllowed(world, round.CageId)
                    || CageBuildingOf(world, round.CageId) is not { Complete: true, Destroyed: false } recCageSite
                    || recCageSite.Owner != town.Owner || TownOf(world, recCageSite) != town.Number
                    || (!IsRobot(targetCold) && targetCold.Medical is { Hunger: < 1.5f })
                    || (targetCold.SlaveState == 1 && targetCold.SlaveOwner == town.Owner))
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }
                ulong plid = world.LastingIds.GetOrGive(round.Target).Value;
                if (IsCaptiveInTransit(plid))
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }
                bool byPlayer = _sentences.TryGetValue(plid, out var sMark) && sMark.ByPlayer;
                bool isRobotRecruit = IsRobot(targetCold);
                if (!CanTownAdmitRecruit(world, town, state, targetCold, byPlayer, out var recHome, out _)
                    || (!isRobotRecruit && recHome is null))
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                var recCagePos = CagePositionOf(world, round.CageId, recCageSite);
                var jPosNow = table.Next[slot].Position;
                float recDist = Vector2.Distance(new Vector2(jPosNow.X, jPosNow.Z), new Vector2(recCagePos.X, recCagePos.Z));
                if (recDist <= 28f)
                {
                    var homeSquad = isRobotRecruit ? RobotHomeSquad(world, town, state.Key) : HomeSquad(world, town, recHome!);
                    if (!CanJoinRecruitSquad(world, targetCold, homeSquad))
                    {
                        FinishJailorRound(world, id, slot);
                        return;
                    }

                    int attempts = _recruitTries.GetValueOrDefault(plid).Attempts + 1;
                    int chance = ComputeRecruitChancePercent(world, town, state, cold, ts, targetCold, attempts - 1);
                    bool success = (int)(Rng.Hash(world.Seed, plid, RollPurpose, 0x7EC2u ^ (ulong)attempts) % 100) < chance;
                    world.Bark(c, FiefdomText.T("Join the town and earn your keep, and we open this cage."));
                    if (!success)
                    {
                        _recruitTries[plid] = (world.GameHours + RecruitCooldownHours, attempts);
                        world.Bark(round.Target, FiefdomText.T(RecruitRefusalBark(PersonalityOf(world, ts, targetCold))));
                        if (attempts == 1)
                            state.Tell(world.GameHours, $"{targetCold.Name} refused {cold.Name}'s recruitment offer");
                        Log($"{town.Name}: jailor {cold.Name} failed to recruit {targetCold.Name} (attempt {attempts}, chance {chance}%)");
                        _dirty = true;
                        FinishJailorRound(world, id, slot);
                        return;
                    }

                    var cageFix = world.Fixtures.Find(round.CageId);
                    int oldFaction = targetCold.Faction;
                    int oldSquadId = targetCold.SquadId;
                    string beforeName = targetCold.Name;
                    var usedNames = CollectUsedCharacterNames(world, [round.Target]);
                    if (!world.Fixtures.Release(world, round.Target, town.Owner, jailer: true))
                    {
                        FinishJailorRound(world, id, slot);
                        return;
                    }

                    StopWalk(world, ts);
                    if (!MpBridge.JoinPlayerSquad(world, _population!, _data, round.Target, homeSquad!))
                    {
                        if (cageFix is { Kind: FixtureKind.Cage } && !world.Fixtures.Imprison(world, round.Target, cageFix, prisonTime: 100f))
                            Log($"{town.Name}: failed to re-imprison {targetCold.Name} in cage {round.CageId} after squad join failure");
                        _recruitTries[plid] = (world.GameHours + RecruitCooldownHours, attempts);
                        Log($"{town.Name}: could not move recruited prisoner {targetCold.Name} into {homeSquad!.Name}");
                        _dirty = true;
                        FinishJailorRound(world, id, slot);
                        return;
                    }

                    ClearSlaveJobs(world, ts, targetCold);
                    if (targetCold.SlaveState != 0)
                        FixtureRegistry.FreeSlave(world, ts, targetCold);

                    // Detach the emptied solo prisoner's old campaign platoon cleanly so no ghost raid references survive recruitment.
                    if (world.Squads.Find(oldSquadId) is { Members.Count: 0, PlatoonId: >= 0 } oldSq
                        && world.Platoons.Find(oldSq.PlatoonId) is { } oldPlatoon)
                    {
                        if (oldPlatoon.Campaign is { } campaign)
                        {
                            campaign.Platoons.Remove(oldPlatoon.Id);
                            if (campaign.Leader == oldPlatoon.Id)
                                campaign.Leader = campaign.Platoons.Count > 0 ? campaign.Platoons[0] : -1;
                            oldPlatoon.Campaign = null;
                        }
                        oldPlatoon.CampaignGoal = null;
                        oldPlatoon.SeparatedFrom = -1;
                        oldPlatoon.SeparatedFromSquad = -1;
                    }

                    if (LockSystem.WornShackles(targetCold) is { } shackles && targetCold.Inventory is { } pInv)
                    {
                        pInv.Remove(shackles);
                        RefreshCharacterEquipment(targetCold);
                    }
                    targetCold.SlaveState = 0;
                    targetCold.SlaveOwner = -1;
                    targetCold.SlaveMaster = -1;
                    targetCold.PaceCap = null;
                    targetCold.Ai = null;
                    targetCold.OrderQueue.Clear();
                    StopWalk(world, ts);

                    GiveOwnName(world, round.Target, targetCold, oldFaction, usedNames);
                    ApplyGenerousWageSkills(world, state, round.Target, targetCold);
                    _residents[plid] = new Resident(state.Key, isRobotRecruit ? "" : recHome!.Site.Id, world.GameHours, targetCold.Name);
                    _slaves.Remove(plid);
                    _slaveUnwatchedSince.Remove(plid);
                    _sentences.Remove(plid);
                    _policySentences.Remove(plid);
                    _recruitTries.Remove(plid);
                    _prisonerTransfers.Remove(plid);
                    RebuildBedFilter();
                    RebuildTitles(world);
                    world.Bark(round.Target, FiefdomText.T("Deal. Let me out and point me to work."));
                    string whoText = !string.Equals(beforeName, targetCold.Name, StringComparison.Ordinal)
                        ? $"{targetCold.Name} ({beforeName})"
                        : targetCold.Name;
                    state.Tell(world.GameHours, $"{cold.Name} recruited prisoner {whoText} as a town resident");
                    EmitTownEvent(world, FiefdomTownEventKind.SettlerAdmitted, state.Key, town.Name, actorLastingId: plid, detail: targetCold.Name);
                    Log($"{town.Name}: jailor {cold.Name} recruited prisoner {whoText} (attempt {attempts}, chance {chance}%)");
                    _dirty = true;
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, recCagePos);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;
            }

            case JailorTask.FeedPrisoner:
                if (targetCold.Inventory is null)
                {
                    AdvanceJailorFeedQueue(world, id, slot, round);
                    return;
                }
                Vector3 feedTarget;
                if (targetCold.IsImprisoned)
                {
                    if (round.CageId is null || CageBuildingOf(world, round.CageId) is not { Complete: true, Destroyed: false } feedCage)
                    {
                        AdvanceJailorFeedQueue(world, id, slot, round);
                        return;
                    }
                    feedTarget = CagePositionOf(world, round.CageId, feedCage);
                }
                else
                {
                    if (targetCold.SlaveState != 1 || targetCold.SlaveOwner != town.Owner)
                    {
                        AdvanceJailorFeedQueue(world, id, slot, round);
                        return;
                    }
                    feedTarget = table.Next[ts].Position;
                }

                var jInv = cold.Inventory;
                if (jInv is null) { FinishJailorRound(world, id, slot); return; }

                // Step A: fetch batch of meals from nearest non-skipped town stock box (tracked on round.CarriedMeals so personal lunch stays untouched and nothing leaks into _carrying).
                int wantTotal = 1 + (round.FeedQueue?.Count ?? 0);
                if (RoundCarriedFood(round.CarriedMeals, jInv) < wantTotal && round.FoodBox is not null)
                {
                    if (world.Buildings.Find(round.FoodBox) is not { Complete: true } boxSite
                        || world.Machines.Find(round.FoodBox)?.Storage is not { } boxStock)
                    {
                        round.FoodBox = null;
                        if (RoundCarriedFood(round.CarriedMeals, jInv) == 0) FinishJailorRound(world, id, slot);
                        return;
                    }
                    var jPos = table.Next[slot].Position;
                    float bd = Vector2.Distance(new Vector2(jPos.X, jPos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                    float boxReach = table.Next[slot].Task != (byte)CharacterTask.GoTo ? 50f : PorterBoxReach;
                    if (bd <= boxReach)
                    {
                        int need = wantTotal - RoundCarriedFood(round.CarriedMeals, jInv);
                        int took = 0;
                        foreach (var food in boxStock.Items.Where(i => i.IsFood && i.Charges > 0).OrderByDescending(i => i.Charges).ThenByDescending(i => i.MaxCharges).ToList())
                        {
                            if (took >= need) break;
                            if (!HasRoomForItem(jInv, food)) continue;
                            int moved = MoveIntoCarrier(boxStock, food, need - took, jInv);
                            if (moved > 0)
                            {
                                round.CarriedMeals[food.Record] = round.CarriedMeals.GetValueOrDefault(food.Record) + moved;
                                took += moved;
                            }
                        }
                        if (took > 0) world.Machines.Touch();
                        else _foodBoxSkip[round.FoodBox] = world.Tick + MealSkipTicks;
                        round.FoodBox = null;
                        round.Walking = false;
                        round.WalkStarted = 0;
                        if (RoundCarriedFood(round.CarriedMeals, jInv) == 0) FinishJailorRound(world, id, slot);
                        return;
                    }
                    if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        WalkForJob(world, slot, cold, (TaskType)JailorRow, boxSite.Position, SpeedMode.Free);
                        round.Walking = true;
                        if (round.WalkStarted == 0)
                        {
                            round.WalkStarted = world.Tick;
                            round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * bd);
                        }
                    }
                    if (world.Tick > round.WalkLimit)
                    {
                        _foodBoxSkip[round.FoodBox] = world.Tick + TidySkipTicks;
                        round.FoodBox = null;
                        round.WalkStarted = 0;
                        if (RoundCarriedFood(round.CarriedMeals, jInv) == 0) FinishJailorRound(world, id, slot);
                    }
                    return;
                }

                if (RoundCarriedFood(round.CarriedMeals, jInv) == 0)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                // Step B: deliver one tracked meal to the prisoner or slave.
                var pPos = table.Next[slot].Position;
                float cd = Vector2.Distance(new Vector2(pPos.X, pPos.Z), new Vector2(feedTarget.X, feedTarget.Z));
                float deliverReach = table.Next[slot].Task != (byte)CharacterTask.GoTo ? 55f : StewardCageReach;
                if (cd <= deliverReach)
                {
                    var mealEntry = CarriedItems(jInv).FirstOrDefault(p => p.Item.IsFood && p.Item.Quantity > 0 && round.CarriedMeals.GetValueOrDefault(p.Item.Record) > 0);
                    if (mealEntry.Item is { } meal && mealEntry.Container is { } mealInv)
                    {
                        var one = meal.Quantity == 1 ? meal : meal.WithQuantity(1);
                        bool placed = false;
                        if (targetCold.Inventory.HasRoomIn(Carried, one))
                        {
                            if (one == meal) mealInv.Remove(meal);
                            else meal.Quantity -= 1;
                            if (targetCold.Inventory.AddTo(Carried, one))
                            {
                                placed = true;
                                int rem = round.CarriedMeals.GetValueOrDefault(one.Record) - 1;
                                if (rem <= 0) round.CarriedMeals.Remove(one.Record);
                                else round.CarriedMeals[one.Record] = rem;
                                Log($"{town.Name}: jailor {cold.Name} fed {(targetCold.IsImprisoned ? "prisoner" : "slave")} {targetCold.Name}");
                            }
                            else
                            {
                                if (one == meal) mealInv.Items.Add(meal);
                                else meal.Quantity += 1;
                            }
                        }
                        if (!placed && targetCold.Inventory.Backpack?.Contents is { } tbag && one.Contents is null && tbag.HasRoomIn("backpack_content", one))
                        {
                            if (one == meal) mealInv.Remove(meal);
                            else meal.Quantity -= 1;
                            if (tbag.AddTo("backpack_content", one))
                            {
                                placed = true;
                                int rem = round.CarriedMeals.GetValueOrDefault(one.Record) - 1;
                                if (rem <= 0) round.CarriedMeals.Remove(one.Record);
                                else round.CarriedMeals[one.Record] = rem;
                                Log($"{town.Name}: jailor {cold.Name} packed a meal for {(targetCold.IsImprisoned ? "prisoner" : "slave")} {targetCold.Name}");
                            }
                            else
                            {
                                if (one == meal) mealInv.Items.Add(meal);
                                else meal.Quantity += 1;
                            }
                        }
                        if (!placed)
                        {
                            if (TryFeedDirectly(world, id, cold.Name, mealInv, meal, ts, targetCold, round.CarriedMeals))
                            {
                                if (!targetCold.LastingId.IsNone) _mealSkip[targetCold.LastingId.Value] = world.Tick + FedDigestTicks;
                            }
                            else if (!targetCold.LastingId.IsNone)
                            {
                                _mealSkip[targetCold.LastingId.Value] = world.Tick + MealSkipTicks;
                            }
                        }
                    }
                    AdvanceJailorFeedQueue(world, id, slot, round);
                    return;
                }
                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkForJob(world, slot, cold, (TaskType)JailorRow, feedTarget, SpeedMode.Free);
                    round.Walking = true;
                    if (round.WalkStarted == 0)
                    {
                        round.WalkStarted = world.Tick;
                        round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * cd);
                    }
                }
                if (world.Tick > round.WalkLimit)
                {
                    if (!targetCold.LastingId.IsNone) _mealSkip[targetCold.LastingId.Value] = world.Tick + MealSkipTicks;
                    AdvanceJailorFeedQueue(world, id, slot, round);
                }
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
        int slaveOwner = TownOwnerIndex(world, townKey);
        bool changed = target.SlaveState != 1 || target.SlaveOwner != slaveOwner || !_slaves.ContainsKey(lid);

        FixtureRegistry.Enslave(world, target, slaveOwner, masterSquad >= 0 ? masterSquad : -1);
        EnsureSlaveSquadAndPackage(world, slot, cid, target, FindTown(world, townKey)?.Name ?? townKey);
        if (changed && GiveSlaveDynamicName(world, cid, target) is { } prevName)
            Log($"{FindTown(world, townKey)?.Name ?? townKey}: named newly enslaved captive {prevName} -> {target.Name}");
        _slaves[lid] = new SlaveRecord { Town = townKey, Name = target.Name, CageId = cageId, WorkSite = "" };
        _slaveUnwatchedSince.Remove(lid);
        _dirty = true;

        if (target.Inventory is not { } inv)
        {
            if (target.Fighter is not { IsAnimal: true }) target.Shaved = true;
            return changed;
        }

        // Strip worn gear (weapons, armor, clothing, backpack; never locked shackles or prosthetic limbs) into matching non-armory town stock.
        var wornGear = inv.Items.Where(i => InventoryCommands.IsEquipmentSection(i.Section) && !i.LockedOn && !LockSystem.IsShackles(i)).ToList();
        foreach (var item in wornGear)
        {
            bool moved = false;
            if (FindTidyBox(world, town, item) is { } destId && world.Machines.Find(destId)?.Storage is { } stock)
            {
                if (item.Quantity <= 1)
                {
                    if (ItemMoves.Move(inv, item, item.Quantity, stock, null) > 0)
                    {
                        world.Machines.Touch();
                        moved = true;
                        strippedCount++;
                    }
                }
                else
                {
                    // Move stackable worn items 1 unit at a time while room exists so a partial move never attempts to put remainder back into an equipment slot.
                    int movedUnits = 0;
                    while (item.Quantity > 0 && stock.HasRoomIn("main", item))
                    {
                        int n = ItemMoves.Move(inv, item, 1, stock, null);
                        if (n <= 0) break;
                        movedUnits += n;
                    }
                    if (movedUnits > 0)
                    {
                        world.Machines.Touch();
                        moved = item.Quantity <= 0;
                        strippedCount++;
                    }
                }
            }
            if (!moved && inv.Items.Contains(item))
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

        EnsureSingleLockedSlaveShackles(world, town, target);

        // Dress the new slave in any configured slave uniform pieces available in town stock (e.g., slave rags).
        if (lid != 0) DressSlaveInUniform(world, town, TownOf(townKey), lid, target);
        RefreshCharacterEquipment(target);
        return changed;
    }

    /// <summary>
    /// Ensures an enslaved town worker (<c>SlaveState == 1</c>) is detached from any campaign platoon (such as an Elite Assault whose retreat or
    /// assault phase would otherwise pull the slave out of town or launch dialogue attacks), isolated into their own 1-member squad, and running
    /// Kenshi's <see cref="SlaveOnlyPackage"/>. Fast no-op once already detached and on <see cref="SlaveOnlyPackage"/>.
    /// </summary>
    void EnsureSlaveSquadAndPackage(World world, int slot, CharacterId cid, CharacterCold target, string townName)
    {
        if (IsHumanMember(world, target) || target.SlaveState != 1) return;
        if (world.Squads.Find(target.SquadId) is not { } squad) return;

        var platoon = squad.PlatoonId >= 0 ? world.Platoons.Find(squad.PlatoonId) : null;
        string? slavePkg = _data.Db.Find(TownSlavePackage) is not null ? TownSlavePackage
            : _data.Db.Find(VanillaSlavePackage) is not null ? VanillaSlavePackage
            : null;
        bool hasPkg = slavePkg is not null;
        bool multiMember = squad.Members.Count > 1;
        bool inCampaign = platoon?.Campaign is not null || platoon?.CampaignGoal is not null;
        bool separated = platoon is { SeparatedFrom: >= 0 } or { SeparatedFromSquad: >= 0 };
        bool wrongFlags = platoon is { CanRegenerate: true } or { Persistent: false }
            || squad.War != WarTargets.None
            || target.PaceCap is not null
            || squad.Ai?.Contract is not null;
        bool wrongPkg = hasPkg && squad.Ai?.Current?.Id != slavePkg;

        // Clear any leftover assault attack order from a raid dialogue while enslaved.
        if (target.OrderQueue.Front is { Row: TaskType.AttackEnemies or TaskType.DefeatSquad or TaskType.FocusedMeleeAttack })
            target.OrderQueue.Clear();

        if (!multiMember && !inCampaign && !separated && !wrongFlags && !wrongPkg) return;

        if (multiMember)
        {
            var at = world.Characters.Next[slot].Position;
            var np = new Platoon
            {
                Id = world.Platoons.NextId(),
                Origin = platoon?.Origin ?? squad.Town,
                TemplateId = platoon?.TemplateId ?? squad.TemplateId,
                Faction = squad.Faction,
                Key = (platoon?.Key ?? (ulong)squad.Id) ^ ((ulong)(squad.Members.Count + 1) * 0x9E3779B97F4A7C15UL),
                Size = 1,
                Position = new Vector2(at.X, at.Z),
                State = PlatoonState.Loaded,
                Persistent = true,
                CanRegenerate = false,
                Package = hasPkg ? slavePkg : platoon?.Package,
            };
            var made = new Squad
            {
                Id = world.Squads.NextId(),
                TemplateId = squad.TemplateId,
                Name = squad.Name,
                Faction = squad.Faction,
                Town = squad.Town,
                PlatoonId = np.Id,
                Position = at,
                HomeCentre = new Vector2(at.X, at.Z),
                HomeRadius = squad.HomeRadius,
                SpawnSize = 1,
            };
            world.Saved?.Leave(target);
            squad.Members.Remove(cid);
            if (squad.Leader == cid)
            {
                CharacterId nextLeader = CharacterId.None;
                foreach (var m in squad.Members)
                    if (world.Characters.IsAlive(m)) { nextLeader = m; break; }
                squad.Leader = nextLeader;
            }
            target.SquadId = made.Id;
            target.Role = (int)SquadRole.Leader;
            target.PaceCap = null;
            target.Ai = null;
            made.Members.Add(cid);
            made.Leader = cid;
            np.SquadId = made.Id;
            world.Squads.Add(made);
            world.Platoons.Add(np);
            if (hasPkg && _ai is not null)
                _ai.Inputs(world, [new ChangeAi(made.Id, slavePkg!) { Tick = world.Tick }]);
            Log($"{townName}: detached slave {target.Name} from shared squad {squad.Id} into slave squad {made.Id}");
            return;
        }

        if (platoon is not null)
        {
            if (platoon.Campaign is { } campaign)
            {
                campaign.Platoons.Remove(platoon.Id);
                if (campaign.Leader == platoon.Id)
                    campaign.Leader = campaign.Platoons.Count > 0 ? campaign.Platoons[0] : -1;
                platoon.Campaign = null;
                Log($"{townName}: detached slave {target.Name} from campaign {campaign.CampaignId}");
            }
            platoon.CampaignGoal = null;
            platoon.Persistent = true;
            platoon.CanRegenerate = false;
            if (separated)
            {
                platoon.SeparatedFrom = -1;
                platoon.SeparatedFromSquad = -1;
            }
            if (hasPkg) platoon.Package = slavePkg;
        }
        squad.War = WarTargets.None;
        target.PaceCap = null;
        if (squad.Ai?.Contract is not null) squad.Ai.EndContract();

        if (wrongPkg && _ai is not null)
        {
            _ai.Inputs(world, [new ChangeAi(squad.Id, slavePkg!) { Tick = world.Tick }]);
            Log($"{townName}: switched slave {target.Name} (squad {squad.Id}) to town slave AI ({slavePkg})");
        }
    }

    /// <summary>
    /// When a town slave is freed or escapes, switches their squad off <see cref="TownSlavePackage"/> (empty AI) onto
    /// <see cref="VanillaSlavePackage"/> so they flee or leave town normally instead of standing idle.
    /// </summary>
    void RestoreReleasedSlaveAi(World world, CharacterCold cold)
    {
        if (IsHumanMember(world, cold) || _ai is null || world.Squads.Find(cold.SquadId) is not { } squad) return;
        if (squad.Ai?.Current?.Id != TownSlavePackage) return;
        if (_data.Db.Find(VanillaSlavePackage) is null) return;
        if (squad.PlatoonId >= 0 && world.Platoons.Find(squad.PlatoonId) is { } platoon)
            platoon.Package = VanillaSlavePackage;
        _ai.Inputs(world, [new ChangeAi(squad.Id, VanillaSlavePackage) { Tick = world.Tick }]);
    }

    void AdvanceJailorFeedQueue(World world, ulong id, int slot, JailorRound round)
    {
        var table = world.Characters;
        var inv = table.Cold(slot)?.Inventory;
        while (round.FeedQueue is { Count: > 0 } && inv is not null && RoundCarriedFood(round.CarriedMeals, inv) > 0)
        {
            var next = round.FeedQueue[0];
            round.FeedQueue.RemoveAt(0);
            if (!table.TryResolveNext(next, out int ns) || table.Cold(ns) is not { Medical.Dead: false } nc) continue;
            round.Target = next;
            round.CageId = nc.IsImprisoned ? nc.InWhat : null;
            round.Walking = false;
            round.WalkStarted = 0;
            return;
        }
        FinishJailorRound(world, id, slot);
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
        if ((!_jailors.ContainsKey(id) && !HasCustomDuty(id, CustomDutyKind.Jailor)) || !_jailorRounds.TryGetValue(id, out var round)) return;

        Vector3? point = null;
        if (round.Task is JailorTask.EnslavePrisoner or JailorTask.ReleaseSlaveToWork or JailorTask.RecruitPrisoner && round.CageId is not null
            && CageBuildingOf(world, round.CageId) is { Complete: true, Destroyed: false } cageSite)
            point = CagePositionOf(world, round.CageId, cageSite);
        else if (round.Task == JailorTask.FeedPrisoner)
        {
            if (cold.Inventory is not null && RoundCarriedFood(round.CarriedMeals, cold.Inventory) == 0 && round.FoodBox is not null
                && world.Buildings.Find(round.FoodBox) is { Complete: true } boxSite)
                point = boxSite.Position;
            else if (round.CageId is not null && CageBuildingOf(world, round.CageId) is { Complete: true, Destroyed: false } feedCage)
                point = CagePositionOf(world, round.CageId, feedCage);
            else if (world.Characters.TryResolveNext(round.Target, out int ts))
                point = world.Characters.Next[ts].Position;
        }

        if (point is { } dest)
        {
            round.Walking = true;
            if (round.WalkStarted == 0)
            {
                var from = world.Characters.Next[slot].Position;
                float dist = Vector2.Distance(new(from.X, from.Z), new(dest.X, dest.Z));
                round.WalkStarted = world.Tick;
                round.WalkLimit = world.Tick + TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * dist);
            }
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)JailorRow, TaskSource.Job)
            {
                Job = jobIndex,
                Point = dest,
                Mode = (byte)(round.Task == JailorTask.FeedPrisoner ? SpeedMode.Free : SpeedMode.Walk),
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
