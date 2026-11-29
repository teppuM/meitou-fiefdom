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
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Turns a town's enslaving policy on or off (when on, jailors shackle and enslave non-player prisoners held in the town's cages).
/// </summary>
public sealed record SetEnslavePolicy(int Town, bool On) : SettlerCommand;

public sealed partial class FiefdomSystem
{
    #region Jailors and enslaving policy

    /// <summary>
    /// Fiefdom's claimed job row for town jailors (caging downed hostiles, enslaving caged prisoners when town policy allows, and feeding hungry
    /// prisoners). Permanent: never renumber.
    /// </summary>
    public const int JailorRow = 7316;

    /// <summary>
    /// The jailors' Work tab line key prefix.
    /// </summary>
    public const string JailorLine = "jailors|";

    /// <summary>
    /// The jailors, by lasting id, with their town's key (saved in format 18).
    /// </summary>
    readonly SortedDictionary<ulong, string> _jailors = [];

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
    /// Applies a jailor or enslaving-policy command; false when it is not one.
    /// </summary>
    bool ApplyJailors(World world, SettlerCommand command)
    {
        switch (command)
        {
            case SetEnslavePolicy policy:
                if (world.Buildings.FindTown(policy.Town) is not { } pt || !IsFiefdom(world, pt) || KeyOf(pt) is not { } pkey) return true;
                var st = TownOf(pkey);
                st.EnslavePrisoners = policy.On;
                st.Tell(world.GameHours, policy.On
                    ? "town policy: jailors now shackle and enslave caged prisoners"
                    : "town policy: jailors no longer enslave caged prisoners");
                Log($"{pt.Name}: enslave prisoners policy {(policy.On ? "ON" : "OFF")}");
                _dirty = true;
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
    /// Takes a resident off the jailors and removes Fiefdom's jailor job.
    /// </summary>
    void StopJailor(World world, ulong id)
    {
        if (!_jailors.Remove(id, out string? key)) return;
        _jailorRounds.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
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
        int wage = FiefdomSettings.Current.WagePerShift * 2;
        var table = world.Characters;
        foreach (var (id, key) in _jailors.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _jailors.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } squad) continue;

            var pay = PayOf(id);
            long owed = wage;
            if (world.Player.Money >= owed)
            {
                world.Player.Money -= owed;
                squad.Money += owed;
                pay.Unpaid = 0;
                var bill = _lastBill.GetValueOrDefault(key);
                _lastBill[key] = (bill.Paid + owed, bill.Unpaid);
            }
            else
            {
                pay.Unpaid++;
                var bill = _lastBill.GetValueOrDefault(key);
                _lastBill[key] = (bill.Paid, bill.Unpaid + 1);
                if (pay.Unpaid >= 3 && CanLeaveOrEvict(world, id))
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} left the town: unpaid three days running");
                    StopJailor(world, id);
                    _pay.Remove(id);
                    Evict(world, c);
                }
                else
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
                }
            }
        }
    }

    /// <summary>
    /// Keeps every jailor's job list in step and drives active jailor errands (once a second).
    /// </summary>
    void StepJailors(World world)
    {
        if (world.Tick % 30 != 0 || _jailors.Count == 0) return;

        var table = world.Characters;
        foreach (var (id, key) in _jailors.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is not { } town)
            {
                StopJailor(world, id);
                continue;
            }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;

            var pay = PayOf(id);
            bool hungry = TooHungry(cold, pay, r.Name);
            bool on = !hungry && pay.Unpaid == 0 && TownCageCount(world, town.Number) > 0;
            bool hasJob = cold.Jobs.Any(j => j.Type == (TaskType)JailorRow);

            if (on && !hasJob)
                cold.Jobs.Add(new PermaJob((TaskType)JailorRow, ""));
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
                        && PlanJailorRound(world, town, TownOf(key)) is { } planned)
                        _jailorRounds[id] = planned;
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
            if (world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage } cage && FixtureRegistry.IsFree(table, cage))
                return cage;
        }
        return null;
    }

    /// <summary>
    /// Finds a downed hostile inside <paramref name="town"/> that can be carried into a cage.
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

            var pos = table.Next[s].Position;
            float d2 = (pos.X - centre.X) * (pos.X - centre.X) + (pos.Z - centre.Y) * (pos.Z - centre.Y);
            if (d2 > r2) continue;

            bool hostile = AggroSystem.IsEnemy(_data.Relations, playerFaction, cold.Faction)
                || (cold.Race is { StringId: { } raceId } && state.AttackOnSight.Contains(raceId));
            if (!hostile) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid)) continue;
            if (d2 < bestD2) { best = cid; bestD2 = d2; }
        }
        return best;
    }

    /// <summary>
    /// Finds a caged non-player prisoner in <paramref name="town"/> who is not yet enslaved under the player's faction.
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
            bool alreadyEnslaved = cold.SlaveState == 1 && cold.SlaveOwner == world.Player.Faction;
            if (alreadyEnslaved) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid)) continue;
            return (cid, cageId);
        }
        return null;
    }

    /// <summary>
    /// Finds a hungry caged prisoner in <paramref name="town"/> who carries no food.
    /// </summary>
    (CharacterId Prisoner, string CageId)? FindHungryPrisoner(World world, int town)
    {
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { } cageId } cold) continue;
            if (cold.Medical is not { Dead: false } med || med.Hunger >= Hungry) continue;
            if (world.Buildings.Find(cageId) is not { Complete: true } site || site.Owner != world.Player.Faction || TownOf(world, site) != town)
                continue;
            if (cold.Inventory is null || HasFoodItem(cold.Inventory)) continue;

            var cid = table.IdOf(s);
            if (IsClaimedByOtherJailor(cid)) continue;
            return (cid, cageId);
        }
        return null;
    }

    bool IsClaimedByOtherJailor(CharacterId target)
    {
        foreach (var r in _jailorRounds.Values)
            if (r.Target == target) return true;
        return false;
    }

    static bool HasFoodItem(Inventory inv)
    {
        foreach (var item in inv.Items)
            if (item.IsFood) return true;
        return false;
    }

    /// <summary>
    /// Plans the next jailor errand: (1) cage downed hostiles, (2) enslave caged prisoners if policy is on, (3) feed hungry prisoners.
    /// </summary>
    JailorRound? PlanJailorRound(World world, PlayerTown town, TownState state)
    {
        if (FreeTownCage(world, town.Number) is { } freeCage)
        {
            var hostile = FindDownedHostile(world, town, state);
            if (!hostile.IsNone)
                return new JailorRound { Task = JailorTask.CageHostile, Target = hostile, CageId = freeCage.Id };
        }

        if (state.EnslavePrisoners && FindPrisonerToEnslave(world, town.Number) is { } toEnslave)
            return new JailorRound { Task = JailorTask.EnslavePrisoner, Target = toEnslave.Prisoner, CageId = toEnslave.CageId };

        if (FindHungryPrisoner(world, town.Number) is { } hungry && FindFoodStockBox(world, town.Number) is { } foodBox)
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
                    // Carrying the hostile: ensure we have a free cage and send PutInCageOrder.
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
                    round.WalkLimit = world.Tick + 1800;
                }
                else if (world.Tick > round.WalkLimit)
                {
                    FinishJailorRound(world, id, slot);
                }
                break;

            case JailorTask.EnslavePrisoner:
                if (!state.EnslavePrisoners || !targetCold.IsImprisoned || round.CageId is null
                    || world.Buildings.Find(round.CageId) is not { Complete: true } cageSite)
                {
                    FinishJailorRound(world, id, slot);
                    return;
                }

                var pos = table.Next[slot].Position;
                float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(cageSite.Position.X, cageSite.Position.Z));
                if (d <= 28f)
                {
                    if (EnslaveCharacter(world, ts, targetCold))
                    {
                        state.Tell(world.GameHours, $"{cold.Name} enslaved {targetCold.Name}");
                        Log($"{town.Name}: jailor {cold.Name} enslaved {targetCold.Name}");
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }

                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    MovementSystem.GoTo(world.Characters, slot, new Vector2(cageSite.Position.X, cageSite.Position.Z), (byte)SpeedMode.Walk);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;

            case JailorTask.FeedPrisoner:
                if (!targetCold.IsImprisoned || targetCold.Inventory is null || round.CageId is null
                    || world.Buildings.Find(round.CageId) is not { Complete: true } feedCage)
                {
                    FinishJailorRound(world, id, slot);
                    return;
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
                        MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Walk);
                        round.Walking = true;
                        if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                    }
                    if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                    return;
                }

                // Step B: deliver the meal to the prisoner in the cage.
                var pPos = table.Next[slot].Position;
                float cd = Vector2.Distance(new Vector2(pPos.X, pPos.Z), new Vector2(feedCage.Position.X, feedCage.Position.Z));
                if (cd <= 28f)
                {
                    var meal = jInv.Items.FirstOrDefault(i => i.IsFood);
                    if (meal is not null)
                    {
                        ItemMoves.Move(jInv, meal, 1, targetCold.Inventory, null);
                        Log($"{town.Name}: jailor {cold.Name} fed prisoner {targetCold.Name}");
                    }
                    FinishJailorRound(world, id, slot);
                    return;
                }
                if (!round.Walking || table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    MovementSystem.GoTo(world.Characters, slot, new Vector2(feedCage.Position.X, feedCage.Position.Z), (byte)SpeedMode.Walk);
                    round.Walking = true;
                    if (round.WalkStarted == 0) { round.WalkStarted = world.Tick; round.WalkLimit = world.Tick + 1800; }
                }
                if (world.Tick > round.WalkLimit) FinishJailorRound(world, id, slot);
                break;
        }
    }

    /// <summary>
    /// Sets slave state and owner to the player's faction and equips locked slave shackles on <paramref name="target"/> when possible. Returns true
    /// if the character's slave state changed.
    /// </summary>
    bool EnslaveCharacter(World world, int slot, CharacterCold target)
    {
        bool changed = target.SlaveState != 1 || target.SlaveOwner != world.Player.Faction;
        target.SlaveState = 1;
        target.SlaveOwner = world.Player.Faction;
        if (target.Inventory is not { } inv || LockSystem.WornShackles(target) is not null) return changed;
        if (_data.Items.Create(CaptiveSystem.ShacklesRecord, 1) is not { } shackles) return changed;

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
        if (!_jailors.ContainsKey(id) || !_jailorRounds.ContainsKey(id)) return;

        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)JailorRow, TaskSource.Job)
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
            if (!system._jailors.ContainsKey(id))
                return DecisionCheck.No("not a jailor");
            if (cold.Running is { Row: (TaskType)JailorRow, Source: TaskSource.Job } run && run.Job == jobIndex && system._jailorRounds.ContainsKey(id))
                return DecisionCheck.Runs;
            return system._jailorRounds.ContainsKey(id)
                ? DecisionCheck.Run : DecisionCheck.No("nothing to tend");
        }

        public void Start(World world, int slot, int jobIndex) => system.StartJailor(world, slot, jobIndex);
    }

    #endregion
}
