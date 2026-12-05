using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The task row of the food runner's job (claimed with <c>AddJobType</c>), which its walks also run as.
    /// </summary>
    public const int RunnerRow = 7312;

    /// <summary>
    /// The food runners' line key starts with this.
    /// </summary>
    public const string RunnerLine = "runners|";

    /// <summary>
    /// Someone at work below this hunger, carrying no food, is brought a meal (above the eating break's line, so a fed worker never has to leave).
    /// </summary>
    const float BringFoodBelow = 2.2f;

    /// <summary>
    /// The most meals a runner carries on one round.
    /// </summary>
    const int MealsPerRound = 3;

    /// <summary>
    /// Ticks a porter may spend walking to a loose ground item before giving up and skipping it for a while: this much, plus
    /// <see cref="TidyTicksPerUnit"/> for every unit of distance at the start (a walk across a large town takes minutes).
    /// </summary>
    const int TidyWalkTimeoutTicks = 900;

    /// <summary>
    /// Ticks allowed per unit of distance to the item, at an unhurried walk with detours.
    /// </summary>
    const int TidyTicksPerUnit = 6;

    /// <summary>
    /// Ticks an unreachable or unplaceable ground item is skipped before porters try it again.
    /// </summary>
    const int TidySkipTicks = 1800;

    /// <summary>
    /// The porters, by lasting id, with their town's key (saved).
    /// </summary>
    readonly SortedDictionary<ulong, string> _runners = [];

    /// <summary>
    /// A porter's round: either a meal round (the town-stock box to fetch meals from, and the people to bring them to) or a ground-tidying round
    /// (the loose ground item to pick up, then the town-stock box to store it in). Not saved: after a load the job plans afresh.
    /// </summary>
    sealed class Round
    {
        public string? Box;
        public List<ulong> To = [];
        public int GroundId;
        public string? TidyBox;
        public string? TidyRecord;
        public string? SupplyBox;
        public string? SupplyRecord;
        public bool Walking;
        public long WalkStarted;
        public long WalkLimit;
    }

    /// <summary>
    /// Each porter's round now, by lasting id.
    /// </summary>
    readonly Dictionary<ulong, Round> _rounds = [];

    /// <summary>
    /// Ground items skipped until a given tick (unreachable or no room left when reached). Not saved.
    /// </summary>
    readonly Dictionary<int, long> _tidySkip = [];

    /// <summary>
    /// Porters whose armory or unload rounds wait until a given tick after one failed (no room in the pack, a walk that timed out), by lasting
    /// id, so a round that cannot be done is not planned again every tick. Not saved.
    /// </summary>
    readonly Dictionary<ulong, long> _supplySkip = [];

    /// <summary>
    /// How many porters a town may have: one for every five people at work or on guard, and at least one.
    /// </summary>
    int RunnerPlaces(string key) => Math.Max(1, (_holders.Values.Count(h => h.Town == key) + _residents.Count(r => r.Value.Town == key && IsGuard(r.Key))) / 5 + 1);

    /// <summary>
    /// Applies a porter line command; false when it is not one.
    /// </summary>
    bool ApplyRunners(World world, SettlerCommand command)
    {
        switch (command)
        {
            case AddWorker add when add.Line.StartsWith(RunnerLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? IdleResidents(world, key).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || IsGuard(id) || _runners.Count(r => r.Value == key) >= RunnerPlaces(key)) return true;
                ClearOtherRoles(world, id);
                _runners[id] = key;
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a town porter");
                Log($"{town.Name}: {_residents[id].Name} is a porter");
                _dirty = true;
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(RunnerLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                var last = _runners.Where(r => r.Value == rkey).Select(r => r.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopRunner(world, last);
                return true;
            case ClearPost clear when ResidentLasting(world, clear.Character) is var cid and not 0 && _runners.ContainsKey(cid):
                StopRunner(world, cid);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Takes a porter off the line and their job off their list.
    /// </summary>
    void StopRunner(World world, ulong id)
    {
        if (!_runners.Remove(id, out var key)) return;
        _rounds.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            HandInJobUniform(world, cold, key, RunnerTitleKey);
            DropRunnerJob(world, c, slot, cold);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a porter");
        _dirty = true;
    }

    /// <summary>
    /// Takes the runner's job off a character's list, ending its walk if it is on one.
    /// </summary>
    void DropRunnerJob(World world, CharacterId c, int slot, CharacterCold cold)
    {
        if (cold.Running is { Row: (TaskType)RunnerRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            if (cold.Jobs[i].Type == (TaskType)RunnerRow) _production?.Inputs(world, [new Meitou.Simulation.Production.RemoveJob(c, i) { Tick = world.Tick }]);
    }

    /// <summary>
    /// The people of a town to bring a meal to now: its residents and guards (not an unpaid worker), in town, alive and awake, below
    /// <see cref="BringFoodBelow"/> and carrying no food, nobody already being brought one; in lasting-id order.
    /// </summary>
    List<ulong> NeedMeals(World world, PlayerTown town, string key, HashSet<ulong> served)
    {
        var list = new List<ulong>();
        var table = world.Characters;
        var centre = Centre(town);
        float r2 = town.Radius * town.Radius;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != key || served.Contains(id)) continue;
            // Everyone of the town is served, at work or not (the runner is the town's food carrier, not only the workers'); a worker who has
            // stopped for want of pay is left to fend for themselves.
            if (_pay.GetValueOrDefault(id)?.Unpaid > 0) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } medical, Inventory: { } inv } || medical.Hunger >= BringFoodBelow) continue;
            if (inv.Items.Any(i => i.IsFood)) continue;
            var at = table.Next[slot].Position;
            if (Vector2.DistanceSquared(new(at.X, at.Z), centre) > r2) continue;
            list.Add(id);
        }

        // Also feed hungry living prisoners held in our town's cages when the town has no assigned jailor.
        bool hasJailor = false;
        foreach (var jk in _jailors.Values)
            if (jk == key) { hasJailor = true; break; }
        if (!hasJailor)
        {
            for (int s = 0; s < table.HighWater; s++)
            {
                if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: true, InWhat: { } cageId } pc) continue;
                if (pc.Medical is not { Dead: false } med || med.Hunger >= BringFoodBelow) continue;
                if (pc.Inventory is not { } pinv || pinv.Items.Any(i => i.IsFood)) continue;
                if (world.Buildings.Find(cageId) is not { Complete: true } cageSite
                    || cageSite.Owner != world.Player.Faction || TownOf(world, cageSite) != town.Number) continue;
                var cid = table.IdOf(s);
                if (IsClaimedByOtherJailor(cid)) continue;
                ulong pid = world.LastingIds.GetOrGive(cid).Value;
                if (served.Contains(pid)) continue;
                list.Add(pid);
            }
        }
        return list;
    }

    /// <summary>
    /// Whether a loose ground item should be left alone by porters: severed limbs, world/shop slot displays, camp debris, locked or non-empty
    /// containers, items owned by another faction, or classic junk (foul or rotten food, severed parts).
    /// </summary>
    static bool IsTidyJunk(GroundItem g, int playerFaction)
    {
        if (g.Fall is not null || g.Slot is not null || g.Camp is not null) return true;
        if (g.OwnedBy >= 0 && g.OwnedBy != playerFaction) return true;
        var item = g.Item;
        if (item.LockedOn || item.Contents is not null) return true;
        string name = item.Name;
        return name.Contains("Foul ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Rotten ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Severed ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a storage box is a guardhouse's armory (it stands inside a building whose residents are guards).
    /// </summary>
    bool IsArmory(BuildSite site) => site.Parent is { } parent && (_rules.GetValueOrDefault(parent) & BuildingRule.Guards) != 0;

    /// <summary>
    /// Finds a complete town-stock storage container in <paramref name="town"/>, not a guardhouse's armory, that accepts <paramref name="item"/>
    /// and has room for it: specialized storage (item-limited or non-Item record type) first, then general town-stock chests. Ties break by building id.
    /// </summary>
    string? FindTidyBox(World world, int town, ItemInstance item)
    {
        string? bestSpec = null, bestGen = null;
        foreach (var m in world.Machines.All)
        {
            if (!m.Data.IsStorage || m.Storage is not { } stock) continue;
            if (world.Buildings.Find(m.Site) is not { Complete: true } site || site.Owner != world.Player.Faction) continue;
            if (TownOf(world, site) != town || !IsTownStock(site)) continue;
            if (IsArmory(site)) continue;   // a guardhouse's armory holds the guard uniform only

            bool specialized = m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != Meitou.Data.Fcs.FcsRecordType.Item;
            if (specialized)
            {
                if (!m.Data.Accepts(item.Record, item.Type)) continue;
                if (bestSpec is not null && StringComparer.Ordinal.Compare(site.Id, bestSpec) >= 0) continue;
                if (!stock.HasRoomIn(Carried, item)) continue;
                bestSpec = site.Id;
            }
            else
            {
                if (!m.Data.TakesByHand(item.Record, item.Type)) continue;
                if (bestSpec is not null) continue;
                if (bestGen is not null && StringComparer.Ordinal.Compare(site.Id, bestGen) >= 0) continue;
                if (!stock.HasRoomIn(Carried, item)) continue;
                bestGen = site.Id;
            }
        }
        return bestSpec ?? bestGen;
    }

    /// <summary>
    /// Picks the first loose ground item in <paramref name="town"/> that a porter with inventory <paramref name="inv"/> can pick up and store in
    /// town stock, skipping junk, claimed items, and items on retry cooldown.
    /// </summary>
    (int GroundId, string BoxId)? FindGroundItem(World world, PlayerTown town, Inventory inv, HashSet<int> claimed)
    {
        int playerFaction = world.Player.Faction;
        foreach (var g in world.GroundItems.All)
        {
            if (claimed.Contains(g.Id)) continue;
            if (_tidySkip.TryGetValue(g.Id, out long until) && until > world.Tick) continue;
            if (IsTidyJunk(g, playerFaction) || !InTown(g.Position, town)) continue;
            if (!inv.HasRoomIn(Carried, g.Item)) continue;
            if (FindTidyBox(world, town.Number, g.Item) is { } boxId) return (g.Id, boxId);
        }
        return null;
    }

    /// <summary>
    /// The serial part of the porters: gives each porter the job (they keep it day and night), plans a meal round first when anyone in town is
    /// hungry, or a ground-tidying round when loose items lie inside the town and a town-stock container can take them.
    /// </summary>
    readonly List<(ulong Id, string Key, bool IsCustom, bool Meals, bool Tidy)> _runnerStepScratch = [];

    void StepRunners(World world)
    {
        if (_runners.Count == 0 && _customJobHolders.Count == 0) return;
        foreach (var (gid, until) in _tidySkip.ToList())
            if (until <= world.Tick || world.GroundItems.Find(gid) is null) _tidySkip.Remove(gid);
        foreach (var (pid, until) in _supplySkip.ToList())
            if (until <= world.Tick) _supplySkip.Remove(pid);

        var table = world.Characters;
        var live = new Dictionary<string, PlayerTown>(StringComparer.Ordinal);
        foreach (var (town, state) in LiveTowns(world)) live[state.Key] = town;

        var served = new HashSet<ulong>(_rounds.Values.SelectMany(r => r.To));
        var claimedGround = new HashSet<int>(_rounds.Values.Where(r => r.GroundId > 0).Select(r => r.GroundId));
        _runnerStepScratch.Clear();
        foreach (var (rid, rkey) in _runners) _runnerStepScratch.Add((rid, rkey, false, true, true));
        foreach (var (cid, _) in _customJobHolders)
        {
            bool meals = HasCustomDuty(cid, CustomDutyKind.DeliverMeals);
            bool tidy = HasCustomDuty(cid, CustomDutyKind.TidyItems);
            if (!meals && !tidy) continue;
            if (_residents.TryGetValue(cid, out var cr)) _runnerStepScratch.Add((cid, cr.Town, true, meals, tidy));
        }
        if (_runnerStepScratch.Count == 0) return;

        foreach (var (id, key, isCustom, canMeals, canTidy) in _runnerStepScratch)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { IsPlayer: true, Medical.Dead: false } cold
                || !_residents.ContainsKey(id) || !live.TryGetValue(key, out var town))
            {
                if (!c.IsNone && table.TryResolveNext(c, out int s2) && table.Cold(s2) is { } gone) DropRunnerJob(world, c, s2, gone);
                if (!isCustom) _runners.Remove(id);
                _rounds.Remove(id);
                continue;
            }
            if (isCustom && !(canMeals && CustomDutyActive(world, id, CustomDutyKind.DeliverMeals))
                && !(canTidy && CustomDutyActive(world, id, CustomDutyKind.TidyItems)))
            {
                DropRunnerJob(world, c, slot, cold);
                _rounds.Remove(id);
                continue;
            }
            if (!cold.Jobs.Any(j => j.Type == (TaskType)RunnerRow))
            {
                cold.Jobs.Add(new PermaJob((TaskType)RunnerRow, ""));
                cold.Orders |= CharacterOrders.Jobs;
                DecisionSystem.Request(cold);
            }
            if (cold.Inventory is not { } inv) continue;

            if (!_rounds.TryGetValue(id, out var round))
            {
                if (PayOf(id).Unpaid > 0) continue;
                if (canMeals)
                {
                    var hungry = NeedMeals(world, town, key, served);
                    if (hungry.Count > 0)
                    {
                        round = new Round { To = [.. hungry.Take(MealsPerRound)] };
                        if (CarriedFood(id, inv) < round.To.Count)
                        {
                            var box = TownStock(world, town.Number).FirstOrDefault(b => b.Stock.Items.Any(i => i.IsFood));
                            if (box.Site is null)
                            {
                                if (CarriedFood(id, inv) == 0) round = null;
                            }
                            else round.Box = box.Site.Id;
                        }
                        if (round is not null)
                        {
                            _rounds[id] = round;
                            served.UnionWith(round.To);
                            Log($"{cold.Name}: meal round to {string.Join(", ", round.To.Select(t => _residents.TryGetValue(t, out var rn) ? rn.Name : $"prisoner {t}"))}{(round.Box is { } b ? $" via {b}" : "")}");
                            DecisionSystem.Request(world, slot);
                            continue;
                        }
                    }
                }

                // Nobody needs a meal: bring uniform pieces the guards lack from town stock to their armory, then tidy loose items off the
                // ground into matching town-stock storage.
                if (!canTidy || cold.InCombat || cold.Medical is not { Incapacitated: false }) continue;
                bool supplyRest = _supplySkip.ContainsKey(id);
                if (!supplyRest && UnloadRound(world, town, id, inv) is { } unload)
                {
                    round = new Round { TidyBox = unload.Box, TidyRecord = unload.Record };
                    _rounds[id] = round;
                    Log($"{cold.Name}: unload round for {_data.Db.Find(unload.Record)?.Name ?? unload.Record} -> {unload.Box}");
                    DecisionSystem.Request(world, slot);
                    continue;
                }
                if (!supplyRest && ArmoryNeed(world, town, TownOf(key), inv) is { } need)
                {
                    round = new Round { SupplyBox = need.From, SupplyRecord = need.Record, TidyBox = need.To, TidyRecord = need.Record };
                    _rounds[id] = round;
                    Log($"{cold.Name}: armory round for {_data.Db.Find(need.Record)?.Name ?? need.Record}: {need.From} -> {need.To}");
                    DecisionSystem.Request(world, slot);
                    continue;
                }
                if (FindGroundItem(world, town, inv, claimedGround) is { } pick)
                {
                    round = new Round { GroundId = pick.GroundId, TidyBox = pick.BoxId };
                    _rounds[id] = round;
                    claimedGround.Add(pick.GroundId);
                    Log($"{cold.Name}: tidy round for ground item {pick.GroundId} -> {pick.BoxId}");
                    DecisionSystem.Request(world, slot);
                }
                continue;
            }

            if (!round.Walking || cold.Running is not { Row: (TaskType)RunnerRow }) continue;
            var at = table.Next[slot].Position;

            if (round.GroundId > 0)
            {
                var g = world.GroundItems.Find(round.GroundId);
                if (g is null || IsTidyJunk(g, world.Player.Faction) || !InTown(g.Position, town))
                {
                    _rounds.Remove(id);
                }
                else if (Vector2.Distance(new(at.X, at.Z), new(g.Position.X, g.Position.Z)) > Reach)
                {
                    if (world.Tick - round.WalkStarted > round.WalkLimit)
                    {
                        _tidySkip[round.GroundId] = world.Tick + TidySkipTicks;
                        Log($"{cold.Name}: tidy walk to ground item {round.GroundId} ({g.Item.Name}) timed out; skipping");
                        _rounds.Remove(id);
                    }
                    else continue;
                }
                else if (!inv.HasRoomIn(Carried, g.Item))
                {
                    _tidySkip[round.GroundId] = world.Tick + TidySkipTicks;
                    _rounds.Remove(id);
                }
                else
                {
                    var taken = world.GroundItems.Take(round.GroundId);
                    if (taken is not null)
                    {
                        // The add puts in as many units as fit and leaves the rest in the item (goods that do not stack in a pack fit only a
                        // few): what did not fit goes back on the ground where it lay, and only what was taken counts as carried.
                        var item = taken.Item;
                        int before = item.Quantity;
                        bool all = inv.AddTo(Carried, item);
                        int took = all ? before : before - item.Quantity;
                        if (!all && item.Quantity > 0)
                        {
                            var r = taken.Rotation;
                            float yaw = 2 * MathF.Atan2(r.Y, r.W);
                            world.GroundItems.Place(item, taken.Position, yaw, null, taken.OwnedBy);
                        }
                        if (took > 0) Carry(id, item.Record, took);
                        round.TidyRecord = item.Record;
                        round.GroundId = 0;
                        var carriedNow = inv.Items.FirstOrDefault(i => i.Section == Carried && i.Record == item.Record);
                        if (carriedNow is not null) round.TidyBox = FindTidyBox(world, town.Number, carriedNow) ?? round.TidyBox;
                        Log($"{cold.Name}: picked up {item.Name} x{took} of {before} from ground -> {round.TidyBox}");
                        if (took == 0) _rounds.Remove(id);   // the item lies again under a new id; the next round finds it
                    }
                    else _rounds.Remove(id);
                }
            }
            else if (round.SupplyBox is { } supplyId)
            {
                if (world.Buildings.Find(supplyId) is not { } site || world.Machines.Find(supplyId)?.Storage is not { } stock)
                {
                    _rounds.Remove(id);
                    continue;
                }
                if (Vector2.Distance(new(at.X, at.Z), new(site.Position.X, site.Position.Z)) > Reach)
                {
                    if (world.Tick - round.WalkStarted <= round.WalkLimit) continue;
                    Log($"{cold.Name}: walk to town stock {supplyId} timed out; armory round dropped");
                    _supplySkip[id] = world.Tick + TidySkipTicks;
                    _rounds.Remove(id);
                }
                else if (stock.Items.FirstOrDefault(i => i.Record == round.SupplyRecord) is { } piece && inv.HasRoomIn(Carried, piece))
                {
                    int put = ItemMoves.Move(stock, piece, 1, inv, Carried);
                    if (put > 0)
                    {
                        Carry(id, piece.Record, put);
                        world.Machines.Touch();
                        Log($"{cold.Name}: took {piece.Name} from town stock {supplyId} for the armory {round.TidyBox}");
                        round.SupplyBox = null;
                    }
                    else
                    {
                        _supplySkip[id] = world.Tick + TidySkipTicks;
                        _rounds.Remove(id);
                    }
                }
                else
                {
                    if (stock.Items.Any(i => i.Record == round.SupplyRecord)) Log($"{cold.Name}: no room in the pack for the armory piece; armory rounds wait");
                    _supplySkip[id] = world.Tick + TidySkipTicks;
                    _rounds.Remove(id);
                }
            }
            else if (round.TidyBox is { } tidyBoxId)
            {
                if (world.Buildings.Find(tidyBoxId) is not { } site || world.Machines.Find(tidyBoxId)?.Storage is not { } stock)
                {
                    var carried = round.TidyRecord is { } rec
                        ? inv.Items.FirstOrDefault(i => i.Section == Carried && i.Record == rec && CarriedUnits(id, i.Record) > 0)
                        : null;
                    if (carried is not null && FindTidyBox(world, town.Number, carried) is { } alt)
                    {
                        round.TidyBox = alt;
                    }
                    else
                    {
                        _rounds.Remove(id);
                    }
                }
                else
                {
                    if (Vector2.Distance(new(at.X, at.Z), new(site.Position.X, site.Position.Z)) > Reach)
                    {
                        if (world.Tick - round.WalkStarted <= round.WalkLimit) continue;
                        // A box the porter cannot get near: the goods stay in the pack, and unload rounds wait a minute before another try.
                        Log($"{cold.Name}: walk to {site.Name} {tidyBoxId} timed out; round dropped");
                        _supplySkip[id] = world.Tick + TidySkipTicks;
                        _rounds.Remove(id);
                        continue;
                    }
                    var carried = round.TidyRecord is { } rec
                        ? inv.Items.FirstOrDefault(i => i.Section == Carried && i.Record == rec && CarriedUnits(id, i.Record) > 0)
                        : null;
                    if (carried is not null)
                    {
                        // Goods that do not stack in a pack lie there one unit to an item: every item of the record goes in, up to the units
                        // carried for the town, until the box is full.
                        int moved = 0;
                        foreach (var piece in inv.Items.Where(i => i.Section == Carried && i.Record == carried.Record).ToList())
                        {
                            int want = Math.Min(piece.Quantity, CarriedUnits(id, carried.Record));
                            if (want <= 0) break;
                            int put = ItemMoves.Move(inv, piece, want, stock, Carried);
                            if (put > 0) Carry(id, carried.Record, -put);
                            moved += put;
                            if (put < want) break;
                        }
                        if (moved > 0)
                        {
                            world.Machines.Touch();
                            Log(round.SupplyRecord is not null
                                ? $"{cold.Name}: brought {carried.Name} x{moved} to the armory {tidyBoxId}"
                                : $"{cold.Name}: tidied {carried.Name} x{moved} into town stock {tidyBoxId}");
                        }
                        if (CarriedUnits(id, carried.Record) > 0 && inv.Items.Any(i => i.Section == Carried && i.Record == carried.Record)
                            && FindTidyBox(world, town.Number, carried) is { } alt && alt != tidyBoxId)
                        {
                            round.TidyBox = alt;
                            round.Walking = false;
                            TaskStart.End(world, slot, TaskEnd.Done);
                            DecisionSystem.Request(world, slot);
                            continue;
                        }
                    }
                    _rounds.Remove(id);
                }
            }
            else if (round.Box is { } boxId)
            {
                if (world.Buildings.Find(boxId) is not { } site || world.Machines.Find(boxId)?.Storage is not { } stock)
                {
                    _rounds.Remove(id);
                    continue;
                }
                if (Vector2.Distance(new(at.X, at.Z), new(site.Position.X, site.Position.Z)) > Reach)
                {
                    if (world.Tick - round.WalkStarted <= round.WalkLimit) continue;
                    Log($"{cold.Name}: walk to the food box {boxId} timed out; meal round dropped");
                    _rounds.Remove(id);
                    continue;
                }
                int want = round.To.Count - CarriedFood(id, inv), taken = 0;
                // The most filling meals first (an item's full charges are its nutrition, as the eating rule scores it), so cooked food goes out
                // before raw produce rather than whatever the box lists first.
                var meals = stock.Items.Where(i => i.IsFood).OrderByDescending(i => i.MaxCharges).ToList();
                foreach (var item in meals)
                {
                    if (taken >= want) break;
                    if (!inv.HasRoomIn(Carried, item)) continue;

                    int units = ItemMoves.Move(stock, item, want - taken, inv, Carried);
                    Carry(id, item.Record, units);
                    taken += units;
                }
                if (taken > 0) world.Machines.Touch();
                Log($"{cold.Name}: took {taken} meal(s) from town stock {boxId}; carrying {Contents(inv, Carried)}");
                round.Box = null;
                if (CarriedFood(id, inv) == 0) _rounds.Remove(id);
            }
            else
            {
                ulong to = round.To[0];
                var tc = world.LastingIds.Find(new LastingId(to));
                if (tc.IsNone || !table.TryResolveNext(tc, out int ts) || table.Cold(ts) is not { Inventory: { } theirs } them)
                {
                    round.To.RemoveAt(0);
                }
                else
                {
                    var there = table.Next[ts].Position;
                    if (Vector2.Distance(new(at.X, at.Z), new(there.X, there.Z)) > Reach)
                    {
                        // They moved on: walk to where they are now.
                        if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                        {
                            round.Walking = false;
                            DecisionSystem.Request(world, slot);
                        }
                        continue;
                    }
                    if (inv.Items.FirstOrDefault(i => i.Section == Carried && i.IsFood && CarriedUnits(id, i.Record) > 0) is { } meal)
                    {
                        var one = meal.Quantity == 1 ? meal : meal.WithQuantity(1);
                        if (theirs.HasRoomIn(Carried, one))
                        {
                            if (one == meal) inv.Remove(meal);
                            else meal.Quantity -= 1;
                            theirs.AddTo(Carried, one);
                            Carry(id, one.Record, -1);
                            Log($"{cold.Name}: brought {them.Name} a {one.Name} (hunger {them.Medical?.Hunger ?? 0:0.00})");
                        }
                        else Log($"{cold.Name}: {them.Name} has no room for a meal");
                    }
                    round.To.RemoveAt(0);
                }
                if (round.To.Count == 0 || CarriedFood(id, inv) == 0) _rounds.Remove(id);
            }
            round.Walking = false;
            TaskStart.End(world, slot, TaskEnd.Done);
            DecisionSystem.Request(world, slot);
        }
    }

    /// <summary>
    /// At a day change: every porter is paid two shifts' wages (they work day and night) from the player's money into their home's purse,
    /// in lasting-id order while the money lasts. One left unpaid stops working until paid; three day changes unpaid and they leave.
    /// </summary>
    void PayRunners(World world)
    {
        long wage = FiefdomSettings.Current.WagePerShift * 2L;
        var table = world.Characters;
        foreach (var (id, key) in _runners.ToList())
        {
            if (!ShouldFiefdomPay(world, id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { IsPlayer: true } cold || wage <= 0) continue;
            var pay = PayOf(id);
            string name = _residents.TryGetValue(id, out var r) ? r.Name : cold.Name;
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, key, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid) TownOf(key).Tell(world.GameHours, $"{name} was paid and works as a porter again");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(key).Tell(world.GameHours, $"{name} left the town: unpaid {pay.Unpaid} day{(pay.Unpaid == 1 ? "" : "s")} running");
                StopRunner(world, id);
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid)) TownOf(key).Tell(world.GameHours, $"{name} went unpaid and stopped porter work");
        }
    }

    /// <summary>
    /// A porter's unload round, when one is due: goods other than food that the porter carries for the town (left from a round whose box was
    /// full or out of reach) and that a town-stock box can now take. Food stays carried for the next meal round. Null when there is none.
    /// </summary>
    (string Box, string Record)? UnloadRound(World world, PlayerTown town, ulong id, Inventory inv)
    {
        if (!_carrying.TryGetValue(id, out var goods)) return null;
        foreach (var (record, units) in goods)
        {
            if (units <= 0) continue;
            var item = inv.Items.FirstOrDefault(i => i.Section == Carried && i.Record == record);
            if (item is null || item.IsFood) continue;
            if (FindTidyBox(world, town.Number, item) is { } box) return (box, record);
        }
        return null;
    }

    /// <summary>
    /// The units of town food a porter carries.
    /// </summary>
    int CarriedFood(ulong id, Inventory inv) =>
        inv.Items.Where(i => i.Section == Carried && i.IsFood).Sum(i => Math.Min(i.Quantity, CarriedUnits(id, i.Record)));

    /// <summary>
    /// Starts a porter's next walk: to a ground item or storage box on a tidy round, or to a food box or hungry person on a meal round.
    /// </summary>
    void StartRunner(World world, int slot, int k)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { LastingId.IsNone: false } cold || !_rounds.TryGetValue(cold.LastingId.Value, out var round)) return;
        Vector3 point;
        string what;
        if (round.GroundId > 0 && world.GroundItems.Find(round.GroundId) is { } ground)
        {
            point = ground.Position;
            what = ground.Item.Name;
        }
        else if (round.SupplyBox is { } supply && world.Buildings.Find(supply) is { } supplySite)
        {
            point = supplySite.Position;
            what = supplySite.Name;
        }
        else if (round.TidyBox is { } tidyBox && world.Buildings.Find(tidyBox) is { } tidySite)
        {
            point = tidySite.Position;
            what = tidySite.Name;
        }
        else if (round.Box is { } box && world.Buildings.Find(box) is { } site)
        {
            point = site.Position;
            what = site.Name;
        }
        else if (round.To.Count > 0 && world.LastingIds.Find(new LastingId(round.To[0])) is { IsNone: false } to && table.TryResolveNext(to, out int ts))
        {
            point = table.Next[ts].Position;
            what = table.Cold(ts)?.Name ?? "someone";
        }
        else return;

        var result = TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)RunnerRow, TaskSource.Job)
        {
            Job = k, Point = point, Mode = (byte)Meitou.Simulation.Movement.SpeedMode.Walk,
        });
        round.Walking = true;
        round.WalkStarted = world.Tick;
        var from = table.Next[slot].Position;
        round.WalkLimit = TidyWalkTimeoutTicks + (long)(TidyTicksPerUnit * Vector2.Distance(new(from.X, from.Z), new(point.X, point.Z)));
        Log($"{cold.Name}: porter walk to {what}: {result}");
    }

    /// <summary>
    /// The porter's job for the decision step: it runs while the porter has a round; otherwise the porter keeps the town's own day.
    /// </summary>
    sealed class RunnerJob(FiefdomSystem owner) : IJobSource
    {
        /// <summary>
        /// Whether the porter's job <paramref name="k"/> can run now (a pure read).
        /// </summary>
        public DecisionCheck CanRun(World world, int slot, int k)
        {
            var cold = world.Characters.Cold(slot);
            if (cold is null || cold.LastingId.IsNone) return DecisionCheck.No("no porter");
            if (cold.Running is { Row: (TaskType)RunnerRow, Source: TaskSource.Job } run && run.Job == k
                && world.Characters.Next[slot].Task == (byte)CharacterTask.GoTo) return DecisionCheck.Runs;
            return owner._rounds.ContainsKey(cold.LastingId.Value) ? DecisionCheck.Run : DecisionCheck.No("nothing to deliver or tidy");
        }

        /// <summary>
        /// Starts the porter's next walk.
        /// </summary>
        public void Start(World world, int slot, int k) => owner.StartRunner(world, slot, k);
    }
}
