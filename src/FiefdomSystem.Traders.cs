using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Sets the destination NPC town for a Fiefdom town's traders (empty string: nearest friendly town).
/// </summary>
public sealed record SetTraderDestination(int Town, string Destination) : SettlerCommand;

/// <summary>
/// Toggles a goods category that a Fiefdom town's traders may export from town stock above reserve.
/// </summary>
public sealed record SetTraderGoods(int Town, Goods Kind, bool On) : SettlerCommand;

/// <summary>
/// Where a town trader's caravan trip currently is.
/// </summary>
public enum TraderStage : byte
{
    Loading = 0,
    Outbound = 1,
    Returning = 2,
}

/// <summary>
/// A town trader's active caravan trip (saved in format 18).
/// </summary>
public sealed class TraderTrip
{
    public required string Town { get; init; }
    public required string DestinationId { get; set; }
    public required string DestinationName { get; set; }
    public Vector3 DestinationPos { get; set; }
    public TraderStage Stage { get; set; }
    public double StartedAt { get; set; }
    public double ExpectedArrive { get; set; }
    public int CargoUnits { get; set; }
    public List<string> Manifest { get; } = [];
    public string? LoadBox;
    public long LastWalkTick;
    public long BoxWalkDeadline;
    public bool BoxTriedFlat;
    public int PathRetries;
    public HashSet<string> SkippedBoxes { get; } = new(StringComparer.Ordinal);

    public void Write(BinaryWriter w)
    {
        w.Write(Town);
        w.Write(DestinationId);
        w.Write(DestinationName);
        w.Write(DestinationPos.X);
        w.Write(DestinationPos.Y);
        w.Write(DestinationPos.Z);
        w.Write((byte)Stage);
        w.Write(StartedAt);
        w.Write(ExpectedArrive);
        w.Write(CargoUnits);
        w.Write(Manifest.Count);
        foreach (string r in Manifest) w.Write(r);
    }

    public static TraderTrip Read(BinaryReader r)
    {
        var trip = new TraderTrip
        {
            Town = r.ReadString(),
            DestinationId = r.ReadString(),
            DestinationName = r.ReadString(),
            DestinationPos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
            Stage = (TraderStage)r.ReadByte(),
            StartedAt = r.ReadDouble(),
            ExpectedArrive = r.ReadDouble(),
            CargoUnits = r.ReadInt32(),
        };
        for (int n = r.ReadInt32(); n > 0; n--) trip.Manifest.Add(r.ReadString());
        return trip;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(Rng.StableHash(Town));
        h.Add(Rng.StableHash(DestinationId));
        h.Add((int)Stage);
        h.Add((long)(StartedAt * 100));
        h.Add((long)(ExpectedArrive * 100));
        h.Add(CargoUnits);
        h.Add(Manifest.Count);
    }
}

public sealed partial class FiefdomSystem
{
    #region Town traders

    /// <summary>
    /// Fiefdom's claimed job row for town traders carrying surplus goods to friendly NPC towns. Permanent: never renumber.
    /// </summary>
    public const int TraderRow = 7315;

    /// <summary>
    /// The town traders' Work tab line key prefix.
    /// </summary>
    public const string TraderLine = "traders|";

    /// <summary>
    /// The caravan guards' Work tab line key prefix.
    /// </summary>
    public const string CaravanGuardLine = "caravan-guards|";

    /// <summary>
    /// Default goods categories exported by town traders (all categories; town reserves are always protected).
    /// </summary>
    public const Goods DefaultTraderGoods = Goods.Food | Goods.Medicine | Goods.Drugs | Goods.Weapons | Goods.Armour | Goods.Bags | Goods.Robotics | Goods.Other;

    /// <summary>
    /// Hours a trader rests in town between caravan runs.
    /// </summary>
    const double TraderCooldownHours = 6.0;

    /// <summary>
    /// Maximum units one trader loads per caravan run without a worn backpack.
    /// </summary>
    const int TraderMaxCargoUnits = 12;

    /// <summary>
    /// Maximum units one trader loads per caravan run when wearing a backpack.
    /// </summary>
    const int TraderBackpackMaxCargoUnits = 36;

    /// <summary>
    /// Minimum unit base value (cats) for town stock to be exported by caravan traders; skips worthless utility items such as Water.
    /// </summary>
    const long TraderMinUnitValue = 30;

    /// <summary>
    /// Distance (world units) from the destination town centre that counts as arrival to sell cargo.
    /// </summary>
    const float TraderArriveRadius = 280f;

    /// <summary>
    /// The town traders, by lasting id, with their town's key (saved in format 18).
    /// </summary>
    readonly SortedDictionary<ulong, string> _traders = [];

    /// <summary>
    /// The caravan guards who escort town traders on caravan runs, by lasting id, with their town's key (saved in format 19).
    /// </summary>
    readonly SortedDictionary<ulong, string> _caravanGuards = [];

    /// <summary>
    /// Active caravan trips by trader lasting id (saved in format 18).
    /// </summary>
    readonly SortedDictionary<ulong, TraderTrip> _traderTrips = [];

    /// <summary>
    /// Game hour until which a trader rests before starting another run (not saved).
    /// </summary>
    readonly Dictionary<ulong, double> _traderCooldown = [];

    /// <summary>
    /// How many town traders a town may have: one to start, plus one for every ten residents.
    /// </summary>
    int TraderPlaces(string key) => Math.Max(1, ResidentsOf(key) / 10 + 1);

    /// <summary>
    /// How many caravan guards a town may have: two per assigned town trader (at least two).
    /// </summary>
    int CaravanGuardPlaces(string key) => Math.Max(2, _traders.Count(t => t.Value == key) * 2);

    /// <summary>
    /// Lists friendly or neutral NPC towns reachable for trading, sorted by distance from <paramref name="town"/>.
    /// </summary>
    List<(string Id, string Name, Vector3 Pos, float Distance)> FriendlyTradeTowns(World world, PlayerTown town)
    {
        var centre = Centre(town);
        var list = new List<(string Id, string Name, Vector3 Pos, float Distance)>();
        int playerFaction = world.Player.Faction;

        foreach (var site in _data.Sites)
        {
            var rec = site.Town;
            if (string.IsNullOrWhiteSpace(rec.Name)) continue;
            // Only real inhabited settlements (Outpost/Waystation = 1, Town = 2, Village = 3; never Ruins = 4 or secret/empty sites).
            if (rec.Type is not (Meitou.Data.Gameplay.TownType.Outpost or Meitou.Data.Gameplay.TownType.Town or Meitou.Data.Gameplay.TownType.Village)) continue;
            if (rec.IsSecret || (rec.Residents.Count == 0 && rec.BarSquads.Count == 0)) continue;
            int faction = rec.Faction is { Length: > 0 } fid ? _data.FactionIndex(fid) : -1;
            if (faction < 0 || faction == playerFaction) continue;
            if (AggroSystem.IsEnemy(_data.Relations, playerFaction, faction)) continue;

            float d = Vector2.Distance(centre, new Vector2(site.Position.X, site.Position.Z));
            if (d < town.Radius + 200f) continue;
            string id = !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : rec.Id;
            list.Add((id, rec.Name, site.Position, d));
        }

        list.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        return list;
    }

    /// <summary>
    /// Picks the destination town for a trader of <paramref name="town"/>: the configured destination if still friendly, else the nearest friendly
    /// town.
    /// </summary>
    (string Id, string Name, Vector3 Pos, float Distance)? PickTradeDestination(World world, PlayerTown town, TownState state)
    {
        var candidates = FriendlyTradeTowns(world, town);
        if (candidates.Count == 0) return null;
        if (!string.IsNullOrEmpty(state.TraderDestination))
        {
            foreach (var c in candidates)
                if (c.Id == state.TraderDestination) return c;
        }
        return candidates[0];
    }

    /// <summary>
    /// Checks whether destination town <paramref name="destId"/>'s faction is currently hostile to the player.
    /// </summary>
    bool IsTradeDestinationHostile(World world, string destId)
    {
        int playerFaction = world.Player.Faction;
        foreach (var site in _data.Sites)
        {
            string id = !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : site.Town.Id;
            if (id != destId) continue;
            int faction = site.Town.Faction is { Length: > 0 } fid ? _data.FactionIndex(fid) : -1;
            return faction >= 0 && AggroSystem.IsEnemy(_data.Relations, playerFaction, faction);
        }
        return false;
    }

    /// <summary>
    /// Applies a trader line or configuration command; false when it is not one.
    /// </summary>
    bool ApplyTraders(World world, SettlerCommand command)
    {
        switch (command)
        {
            case SetTraderDestination dest:
                if (world.Buildings.FindTown(dest.Town) is not { } dt || !IsFiefdom(world, dt) || KeyOf(dt) is not { } dkey) return true;
                var dstate = TownOf(dkey);
                dstate.TraderDestination = dest.Destination ?? "";
                string dlabel = string.IsNullOrEmpty(dstate.TraderDestination) ? "nearest friendly town" : dstate.TraderDestination;
                foreach (var t in FriendlyTradeTowns(world, dt))
                    if (t.Id == dstate.TraderDestination) { dlabel = t.Name; break; }
                dstate.Tell(world.GameHours, $"town traders now trade with {dlabel}");
                _dirty = true;
                return true;

            case SetTraderGoods tg:
                if (world.Buildings.FindTown(tg.Town) is not { } gt || !IsFiefdom(world, gt) || KeyOf(gt) is not { } gkey) return true;
                var gstate = TownOf(gkey);
                if (tg.On) gstate.TraderGoods |= tg.Kind;
                else gstate.TraderGoods &= ~tg.Kind;
                _dirty = true;
                return true;

            case AddWorker add when add.Line.StartsWith(TraderLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? IdleResidents(world, key).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || IsGuard(id) || _traders.Count(t => t.Value == key) >= TraderPlaces(key)) return true;
                ClearOtherRoles(world, id);
                _traders[id] = key;
                ProtectFromDitchNow(world, id);
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a town trader");
                Log($"{town.Name}: {_residents[id].Name} is a town trader");
                _dirty = true;
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(TraderLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                var last = _traders.Where(t => t.Value == rkey).Select(t => t.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopTrader(world, last);
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character) is var cid and not 0 && _traders.ContainsKey(cid):
                StopTrader(world, cid);
                return true;

            case AddWorker add when add.Line.StartsWith(CaravanGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } ctown || !IsFiefdom(world, ctown) || KeyOf(ctown) is not { } ckey) return true;
                ulong cgid = add.Character.IsNone ? IdleResidents(world, ckey).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (cgid == 0 || _residents[cgid].Town != ckey || IsGuard(cgid) || _caravanGuards.Count(g => g.Value == ckey) >= CaravanGuardPlaces(ckey)) return true;
                ClearOtherRoles(world, cgid);
                _caravanGuards[cgid] = ckey;
                TownOf(ckey).Tell(world.GameHours, $"{_residents[cgid].Name} is now a caravan guard");
                Log($"{ctown.Name}: {_residents[cgid].Name} is a caravan guard");
                _dirty = true;
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(CaravanGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } crt || KeyOf(crt) is not { } crkey) return true;
                var clast = _caravanGuards.Where(g => g.Value == crkey).Select(g => g.Key).DefaultIfEmpty(0UL).Last();
                if (clast != 0) StopCaravanGuard(world, clast);
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character) is var cgid2 and not 0 && _caravanGuards.ContainsKey(cgid2):
                StopCaravanGuard(world, cgid2);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Takes a resident off the caravan guards and removes any Bodyguard job given for escorting traders.
    /// </summary>
    void StopCaravanGuard(World world, ulong id)
    {
        if (!_caravanGuards.Remove(id, out string? key)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            HandInJobUniform(world, cold, key, CaravanGuardTitleKey);
        ClearCaravanBodyguardJob(world, id);
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a caravan guard");
        _dirty = true;
    }

    static void ClearCaravanBodyguardJob(World world, ulong id)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;
        if (cold.Running is { Row: TaskType.Bodyguard or TaskType.StayCloseToTarget }) TaskStart.End(world, slot, TaskEnd.Stopped);
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            if (cold.Jobs[i].Type is TaskType.Bodyguard or TaskType.StayCloseToTarget) cold.Jobs.RemoveAt(i);
    }

    /// <summary>
    /// Pays caravan guards two shifts' wages at a day change.
    /// </summary>
    void PayCaravanGuards(World world)
    {
        int wage = FiefdomSettings.Current.WagePerShift * 2;
        var table = world.Characters;
        foreach (var (id, key) in _caravanGuards.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _caravanGuards.Remove(id); continue; }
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
                    StopCaravanGuard(world, id);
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
    /// Takes a resident off the town traders and removes Fiefdom's trader job.
    /// </summary>
    void StopTrader(World world, ulong id)
    {
        if (!_traders.Remove(id, out string? key)) return;
        _traderTrips.Remove(id);
        _traderCooldown.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            HandInJobUniform(world, cold, key, TraderTitleKey);
            if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                if (cold.Jobs[i].Type == (TaskType)TraderRow) cold.Jobs.RemoveAt(i);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a town trader");
        _dirty = true;
    }

    /// <summary>
    /// Pays town traders two shifts' wages at a day change.
    /// </summary>
    void PayTraders(World world)
    {
        int wage = FiefdomSettings.Current.WagePerShift * 2;
        var table = world.Characters;
        foreach (var (id, key) in _traders.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _traders.Remove(id); continue; }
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
                    StopTrader(world, id);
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
    /// Finds the highest-value town-stock surplus item in <paramref name="town"/> above <see cref="TownReserve"/> matching <paramref name="allowed"/>
    /// and worth at least <see cref="TraderMinUnitValue"/> cats per unit, skipping any unreachable boxes in <paramref name="skipped"/>.
    /// </summary>
    (string BoxId, ItemInstance Item, int Available)? FindSurplusForTrader(World world, PlayerTown town, TownState state, Goods allowed, HashSet<string>? skipped = null)
    {
        if (allowed == Goods.None) return null;
        var stockList = TownStock(world, town.Number).Where(p => !IsArmory(p.Site)).ToList();
        if (stockList.Count == 0) return null;
        var reserve = ReserveOf(world, town.Number, state.Key, stockList);

        (string BoxId, ItemInstance Item, int Available)? best = null;
        long bestPrice = -1;

        foreach (var (site, stock) in stockList)
        {
            if (skipped is not null && skipped.Contains(site.Id)) continue;
            foreach (var item in stock.Items)
            {
                if (!Wanted(item, allowed, reserve)) continue;
                int avail = reserve.Spare(item);
                if (avail <= 0) continue;
                long price = PriceOf(item);
                if (price < TraderMinUnitValue) continue;
                if (best is null || price > bestPrice
                    || (price == bestPrice && string.CompareOrdinal(site.Id, best.Value.BoxId) < 0)
                    || (price == bestPrice && site.Id == best.Value.BoxId && string.CompareOrdinal(item.Record, best.Value.Item.Record) < 0))
                {
                    best = (site.Id, item, avail);
                    bestPrice = price;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// Counts sellable goods already placed by the player in <paramref name="inv"/>'s worn backpack that match <paramref name="allowed"/>
    /// and are worth at least <see cref="TraderMinUnitValue"/>, keeping up to 2 food items, 1 first-aid kit, and any personal weapons/armour
    /// untouched (weapons and armour loaded from town stock are still sold via <see cref="TraderTrip.Manifest"/>).
    /// </summary>
    int CountBackpackTradeGoods(Inventory inv, Goods allowed)
    {
        Goods bagAllowed = allowed & ~(Goods.Weapons | Goods.Armour);
        if (bagAllowed == Goods.None || inv.Backpack?.Contents is not { } bag) return 0;
        int keepFood = 2;
        int keepKit = 1;
        int units = 0;
        foreach (var item in bag.Items)
        {
            if (PriceOf(item) < TraderMinUnitValue) continue;
            if ((KindOf(item) & bagAllowed) == 0) continue;
            int qty = item.Quantity;
            if (KindOf(item) == Goods.Food && keepFood > 0)
            {
                int save = Math.Min(keepFood, qty);
                keepFood -= save;
                qty -= save;
            }
            if (IsFirstAidKit(item) && keepKit > 0)
            {
                int save = Math.Min(keepKit, qty);
                keepKit -= save;
                qty -= save;
            }
            units += qty;
        }
        return units;
    }

    /// <summary>
    /// Whether the trader (or any pack animal for their town) still carries at least one unit of manifest or player-packed backpack cargo.
    /// </summary>
    bool TraderStillCarriesCargo(World world, CharacterCold cold, TraderTrip trip, TownState state)
    {
        if (cold.Inventory is { } inv)
        {
            if (trip.Manifest.Count > 0)
            {
                var records = new HashSet<string>(trip.Manifest, StringComparer.Ordinal);
                foreach (var it in inv.Items)
                    if (it.Section == "main" && records.Contains(it.Record) && it.Quantity > 0) return true;
                if (inv.Backpack?.Contents is { } bag)
                    foreach (var it in bag.Items)
                        if (records.Contains(it.Record) && it.Quantity > 0) return true;
            }
            if (CountBackpackTradeGoods(inv, state.TraderGoods) > 0) return true;
        }
        foreach (var (aid, rec) in _animals)
            if (rec.Town == state.Key && rec.Role == AnimalRole.Pack
                && _packManifests.TryGetValue(aid, out var pm) && pm.Count > 0)
                return true;
        return false;
    }

    /// <summary>
    /// Steps town traders once a second: maintains their job list and drives loading, outbound travel, selling at the destination, and returning home.
    /// </summary>
    void StepTraders(World world)
    {
        if (world.Tick % 30 != 0 || (_traders.Count == 0 && _caravanGuards.Count == 0)) return;

        var table = world.Characters;
        foreach (var (id, key) in _traders.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is not { } town)
            {
                if (_traderTrips.Remove(id, out var lost))
                    TownOf(key).Tell(world.GameHours, $"{r?.Name ?? "A trader"} was lost on the road to {lost.DestinationName}");
                StopTrader(world, id);
                continue;
            }

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;

            var pay = PayOf(id);
            bool hungry = TooHungry(cold, pay, r.Name);
            bool on = (!hungry || _traderTrips.ContainsKey(id)) && pay.Unpaid == 0;
            bool hasJob = cold.Jobs.Any(j => j.Type == (TaskType)TraderRow);

            if (on && !hasJob)
                cold.Jobs.Insert(0, new PermaJob((TaskType)TraderRow, ""));
            else if (!on && hasJob)
            {
                if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                    if (cold.Jobs[i].Type == (TaskType)TraderRow) cold.Jobs.RemoveAt(i);
            }

            if (on)
            {
                if (!_traderTrips.TryGetValue(id, out var trip))
                {
                    if (!cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned
                        && (!_traderCooldown.TryGetValue(id, out double until) || world.GameHours >= until))
                    {
                        var state = TownOf(key);
                        bool hasStock = FindSurplusForTrader(world, town, state, state.TraderGoods) is not null;
                        bool hasBag = cold.Inventory is { } tinv && CountBackpackTradeGoods(tinv, state.TraderGoods) > 0;
                        if (PickTradeDestination(world, town, state) is { } dest && (hasStock || hasBag))
                        {
                            _traderTrips[id] = new TraderTrip
                            {
                                Town = key,
                                DestinationId = dest.Id,
                                DestinationName = dest.Name,
                                DestinationPos = dest.Pos,
                                Stage = TraderStage.Loading,
                                StartedAt = world.GameHours,
                                ExpectedArrive = world.GameHours + 3.0,
                            };
                        }
                        else
                        {
                            _traderCooldown[id] = world.GameHours + 1.0;
                        }
                    }
                }
                else if (cold.Running is { Row: (TaskType)TraderRow }
                    && !cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned)
                {
                    DriveTraderTrip(world, town, TownOf(key), id, slot, cold, trip);
                }
            }
        }

        StepCaravanGuards(world);
    }

    /// <summary>
    /// Pairs each assigned caravan guard with an active trader trip in their town via the game's Bodyguard job, so guards walk beside the trader
    /// on caravan runs, fight off threats along the road, and rest in town between trips.
    /// </summary>
    void StepCaravanGuards(World world)
    {
        if (_caravanGuards.Count == 0) return;

        var activeByTown = new Dictionary<string, List<CharacterId>>(StringComparer.Ordinal);
        foreach (var (tid, trip) in _traderTrips)
        {
            var tc = world.LastingIds.Find(new LastingId(tid));
            if (tc.IsNone || !world.Characters.TryResolveNext(tc, out int tslot) || world.Characters.Cold(tslot) is not { Medical.Dead: false }) continue;
            if (!activeByTown.TryGetValue(trip.Town, out var list)) activeByTown[trip.Town] = list = [];
            list.Add(tc);
        }

        var townIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var table = world.Characters;
        foreach (var (id, key) in _caravanGuards.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is null)
            {
                StopCaravanGuard(world, id);
                continue;
            }

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;

            var pay = PayOf(id);
            bool hasActive = activeByTown.TryGetValue(key, out var targets) && targets.Count > 0;
            bool on = hasActive && pay.Unpaid == 0;

            if (!on)
            {
                ClearCaravanBodyguardJob(world, id);
                continue;
            }

            int idx = townIndex.GetValueOrDefault(key);
            townIndex[key] = idx + 1;
            var target = targets![idx % targets.Count];

            int bgIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.Bodyguard);
            int folIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.StayCloseToTarget);
            if (bgIdx >= 0 && cold.Jobs[bgIdx].Character == target && folIdx >= 0 && cold.Jobs[folIdx].Character == target) continue;
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                if (cold.Jobs[i].Type is TaskType.Bodyguard or TaskType.StayCloseToTarget) cold.Jobs.RemoveAt(i);
            cold.Jobs.Add(PermaJob.OfCharacter(TaskType.Bodyguard, target));
            cold.Jobs.Add(PermaJob.OfCharacter(TaskType.StayCloseToTarget, target));
            DecisionSystem.Request(cold);
            string traderName = table.TryResolveNext(target, out int ts) && table.Cold(ts) is { } tc ? tc.Name : "trader";
            Log($"{FindTown(world, key)?.Name ?? key}: caravan guard {r.Name} escorting {traderName}");
        }
    }

    void DriveTraderTrip(World world, PlayerTown town, TownState state, ulong id, int slot, CharacterCold cold, TraderTrip trip)
    {
        var table = world.Characters;
        var pos = table.Next[slot].Position;

        switch (trip.Stage)
        {
            case TraderStage.Loading:
                if (cold.Inventory is not { } inv) { _traderTrips.Remove(id); return; }

                int maxCargo = inv.Backpack?.Contents is not null ? TraderBackpackMaxCargoUnits : TraderMaxCargoUnits;
                bool loadingTimedOut = world.GameHours - trip.StartedAt > 3.0;

                if (!loadingTimedOut && trip.CargoUnits < maxCargo && FindSurplusForTrader(world, town, state, state.TraderGoods, trip.SkippedBoxes) is { } next)
                {
                    if (world.Buildings.Find(next.BoxId) is { Complete: true } boxSite && world.Machines.Find(next.BoxId)?.Storage is { } boxStock)
                    {
                        float bd = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                        bool sameFloor = MathF.Abs(pos.Y - boxSite.Position.Y) <= 30f;
                        bool reached = (bd <= 38f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && bd <= 65f && sameFloor);
                        if (reached)
                        {
                            int want = Math.Min(next.Available, maxCargo - trip.CargoUnits);
                            int moved = ItemMoves.Move(boxStock, next.Item, want, inv, null);
                            if (moved > 0)
                            {
                                world.Machines.Touch();
                                trip.CargoUnits += moved;
                                for (int i = 0; i < moved; i++) trip.Manifest.Add(next.Item.Record);
                                trip.LoadBox = null;
                                return;
                            }
                            // Pack is full; proceed outbound with what we loaded.
                        }
                        else
                        {
                            if (trip.LoadBox != next.BoxId)
                            {
                                trip.LoadBox = next.BoxId;
                                trip.BoxTriedFlat = false;
                                trip.BoxWalkDeadline = world.Tick + Math.Max(1800L, (long)(18f * bd));
                                WalkTraderTo(world, slot, cold, boxSite.Position, (byte)SpeedMode.Run);
                                trip.LastWalkTick = world.Tick;
                                return;
                            }
                            bool walkFailed = cold.WalkEnd == WalkEnd.Failed;
                            bool walkStuck = world.Tick > trip.BoxWalkDeadline;
                            if (walkFailed && !trip.BoxTriedFlat)
                            {
                                trip.BoxTriedFlat = true;
                                MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Run);
                                trip.LastWalkTick = world.Tick;
                                return;
                            }
                            if (walkFailed || walkStuck)
                            {
                                trip.SkippedBoxes.Add(next.BoxId);
                                trip.LoadBox = null;
                                Log($"{town.Name}: trader {cold.Name} could not reach box {next.BoxId} ({(walkFailed ? "path failed" : "timeout")}, dist {bd:0}, dy {MathF.Abs(pos.Y - boxSite.Position.Y):0}), skipping");
                                return;
                            }
                            if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                            {
                                WalkTraderTo(world, slot, cold, boxSite.Position, (byte)SpeedMode.Run);
                                trip.LastWalkTick = world.Tick;
                            }
                            return;
                        }
                    }
                    else
                    {
                        trip.SkippedBoxes.Add(next.BoxId);
                        return;
                    }
                }

                LoadPackAnimalsForTrader(world, town, state, trip);
                int bagUnits = CountBackpackTradeGoods(inv, state.TraderGoods);
                int totalUnits = Math.Max(trip.CargoUnits, bagUnits);
                if (totalUnits == 0)
                {
                    // Nothing left to export right now; rest briefly and end job.
                    _traderTrips.Remove(id);
                    _traderCooldown[id] = world.GameHours + 1.0;
                    if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                    return;
                }

                float dist = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                double abortHours = Math.Clamp(dist / 120.0, 24.0, 96.0);
                trip.Stage = TraderStage.Outbound;
                trip.StartedAt = world.GameHours;
                trip.ExpectedArrive = world.GameHours + abortHours;
                trip.LastWalkTick = 0;
                trip.PathRetries = 0;
                trip.LoadBox = null;
                WalkTraderTo(world, slot, cold, trip.DestinationPos, (byte)SpeedMode.Run);
                trip.LastWalkTick = world.Tick;
                state.Tell(world.GameHours, $"{cold.Name} set out for {trip.DestinationName} with {totalUnits} trade goods");
                Log($"{town.Name}: trader {cold.Name} outbound to {trip.DestinationName} ({totalUnits} units, {dist:0}u away)");
                break;

            case TraderStage.Outbound:
                float distToDest = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                if (distToDest <= TraderArriveRadius || (cold.WalkEnd == WalkEnd.Finished && distToDest <= 600f))
                {
                    CompleteTradeAtDestination(world, town, state, slot, cold, trip);
                    return;
                }
                if (!TraderStillCarriesCargo(world, cold, trip, state))
                {
                    state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: no trade goods left to sell");
                    Log($"{town.Name}: trader {cold.Name} aborted road to {trip.DestinationName} (cargo gone), returning home");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (world.GameHours >= trip.ExpectedArrive)
                {
                    state.Tell(world.GameHours, $"{cold.Name} could not reach {trip.DestinationName} in time and turned back");
                    Log($"{town.Name}: trader {cold.Name} timed out on road to {trip.DestinationName} ({distToDest:0}u away), returning without selling");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    if (world.Tick - trip.LastWalkTick < 150) return;
                    if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
                    {
                        trip.PathRetries++;
                        if (trip.PathRetries >= 5)
                        {
                            state.Tell(world.GameHours, $"{cold.Name} could not find a road to {trip.DestinationName} and turned back");
                            Log($"{town.Name}: trader {cold.Name} failed to path to {trip.DestinationName} after {trip.PathRetries} tries ({distToDest:0}u away), returning");
                            BeginTraderReturn(world, town, slot, cold, trip);
                            return;
                        }
                    }
                    WalkTraderTo(world, slot, cold, trip.DestinationPos, (byte)SpeedMode.Run);
                    trip.LastWalkTick = world.Tick;
                }
                break;

            case TraderStage.Returning:
                var home = Centre(town);
                float distHome = Vector2.Distance(new Vector2(pos.X, pos.Z), home);
                if (distHome <= MathF.Max(town.Radius, 180f) || (cold.WalkEnd == WalkEnd.Finished && distHome <= MathF.Max(town.Radius + 150f, 350f)))
                {
                    state.Tell(world.GameHours, $"{cold.Name} returned home from {trip.DestinationName}");
                    Log($"{town.Name}: trader {cold.Name} returned from {trip.DestinationName}");
                    _traderTrips.Remove(id);
                    _traderCooldown[id] = world.GameHours + TraderCooldownHours;
                    if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                    return;
                }
                if (world.GameHours >= trip.ExpectedArrive || trip.PathRetries >= 8)
                {
                    state.Tell(world.GameHours, $"{cold.Name} ended the return trip from {trip.DestinationName}");
                    Log($"{town.Name}: trader {cold.Name} ended return from {trip.DestinationName} ({distHome:0}u from town, retries {trip.PathRetries})");
                    _traderTrips.Remove(id);
                    _traderCooldown[id] = world.GameHours + TraderCooldownHours;
                    if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                    return;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    if (world.Tick - trip.LastWalkTick < 150) return;
                    if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished) trip.PathRetries++;
                    var homePoint = new Vector3(home.X, town.Position.Y, home.Y);
                    WalkTraderTo(world, slot, cold, homePoint, (byte)SpeedMode.Run);
                    trip.LastWalkTick = world.Tick;
                }
                break;
        }
    }

    static void WalkTraderTo(World world, int slot, CharacterCold cold, Vector3 target, byte speedMode)
    {
        int jobIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)TraderRow);
        if (jobIdx < 0) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)TraderRow, TaskSource.Job)
        {
            Job = jobIdx,
            Point = target,
            Mode = speedMode,
        });
    }

    static void BeginTraderReturn(World world, PlayerTown town, int slot, CharacterCold cold, TraderTrip trip)
    {
        var home = Centre(town);
        var pos = world.Characters.Next[slot].Position;
        float returnDist = Vector2.Distance(new Vector2(pos.X, pos.Z), home);
        double returnHours = Math.Clamp(returnDist / 120.0, 24.0, 96.0);
        trip.Stage = TraderStage.Returning;
        trip.ExpectedArrive = world.GameHours + returnHours;
        trip.PathRetries = 0;
        var homePoint = new Vector3(home.X, town.Position.Y, home.Y);
        WalkTraderTo(world, slot, cold, homePoint, (byte)SpeedMode.Run);
        trip.LastWalkTick = world.Tick;
    }

    void CompleteTradeAtDestination(World world, PlayerTown town, TownState state, int slot, CharacterCold cold, TraderTrip trip)
    {
        var home = Centre(town);
        float returnDist = Vector2.Distance(new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z), home);

        if (IsTradeDestinationHostile(world, trip.DestinationId))
        {
            state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: faction is hostile");
            Log($"{town.Name}: trader {cold.Name} aborted at {trip.DestinationName} (hostile)");
            BeginTraderReturn(world, town, slot, cold, trip);
            return;
        }

        // Deterministic regional distance bonus: +5% to +20% for longer routes.
        float bonusFactor = 1.0f + Math.Clamp(returnDist / 40000f, 0.05f, 0.20f);
        long proceeds = 0;
        int soldUnits = 0;
        if (cold.Inventory is { } inv)
        {
            if (trip.Manifest.Count > 0)
            {
                // Sell manifest goods from both worn backpack and main grid so backpack overflow is never left behind.
                var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (string rec in trip.Manifest) wanted[rec] = wanted.GetValueOrDefault(rec) + 1;

                if (inv.Backpack?.Contents is { } bag)
                    SellFromInventory(bag, mainOnly: false, wanted, bonusFactor, ref proceeds, ref soldUnits);
                SellFromInventory(inv, mainOnly: true, wanted, bonusFactor, ref proceeds, ref soldUnits);
            }

            // Also sell any extra player-packed trade goods in the trader's backpack matching TraderGoods (excluding personal weapons/armour,
            // and keeping 2 food + 1 first-aid kit for the road).
            Goods bagAllowed = state.TraderGoods & ~(Goods.Weapons | Goods.Armour);
            if (bagAllowed != Goods.None && inv.Backpack?.Contents is { } extraBag)
            {
                int keepFood = 2;
                int keepKit = 1;
                for (int i = extraBag.Items.Count - 1; i >= 0; i--)
                {
                    var item = extraBag.Items[i];
                    if (PriceOf(item) < TraderMinUnitValue) continue;
                    if ((KindOf(item) & bagAllowed) == 0) continue;
                    int sell = item.Quantity;
                    if (KindOf(item) == Goods.Food && keepFood > 0)
                    {
                        int save = Math.Min(keepFood, sell);
                        keepFood -= save;
                        sell -= save;
                    }
                    if (IsFirstAidKit(item) && keepKit > 0)
                    {
                        int save = Math.Min(keepKit, sell);
                        keepKit -= save;
                        sell -= save;
                    }
                    if (sell <= 0) continue;
                    proceeds += (long)Math.Round(PriceOf(item) * sell * bonusFactor);
                    soldUnits += sell;
                    if (sell >= item.Quantity) extraBag.Items.RemoveAt(i);
                    else item.Quantity -= sell;
                }
            }
        }

        var packSale = SellPackAnimalCargo(world, state.Key, bonusFactor);
        proceeds += packSale.Proceeds;
        soldUnits += packSale.Units;

        trip.Manifest.Clear();
        trip.CargoUnits = 0;

        if (proceeds > 0)
        {
            world.Player.Money += proceeds;
            RecordTraderProfit(state.Key, proceeds);
            state.Tell(world.GameHours, $"{cold.Name} sold {soldUnits} goods in {trip.DestinationName} for {proceeds} cats");
            Log($"{town.Name}: trader {cold.Name} sold {soldUnits} units in {trip.DestinationName} for {proceeds} cats");
        }
        else
        {
            state.Tell(world.GameHours, $"{cold.Name} arrived in {trip.DestinationName} with nothing left to sell");
        }

        BeginTraderReturn(world, town, slot, cold, trip);
        _dirty = true;
    }

    void StartTrader(World world, int slot, int jobIndex)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return;
        ulong id = cold.LastingId.Value;
        if (!_traders.ContainsKey(id) || !_traderTrips.ContainsKey(id)) return;

        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)TraderRow, TaskSource.Job)
        {
            Job = jobIndex,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    sealed class TraderJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            ulong id = cold.LastingId.Value;
            if (!system._traders.ContainsKey(id))
                return DecisionCheck.No("not a trader");
            if (cold.Running is { Row: (TaskType)TraderRow, Source: TaskSource.Job } run && run.Job == jobIndex && system._traderTrips.ContainsKey(id))
                return DecisionCheck.Runs;
            return system._traderTrips.ContainsKey(id)
                ? DecisionCheck.Run : DecisionCheck.No("no active trade trip");
        }

        public void Start(World world, int slot, int jobIndex) => system.StartTrader(world, slot, jobIndex);
    }

    #endregion
}
