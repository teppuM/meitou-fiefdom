using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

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
    Shopping = 3,
    WaitingAtBar = 4,
}

/// <summary>
/// A town trader's active caravan trip (saved in format 18; Shopping/WaitingAtBar reuse the same byte Stage).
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
    public string? TargetShopBuilding;
    public string? TargetShopName;
    public Vector3 TargetShopPos;
    public Trader? TargetShopTerms;
    public string? WaitBarBuilding;
    public Vector3 WaitBarPos;
    public double WaitStartedAt;
    public long NextShopCheckTick;
    public bool WaitAnnounced;
    public ulong RelayAnimalId;
    public long RelayDeadlineTick;
    public double PackCatchUpUntil;
    public int RelayTrips;
    public long TripProceeds;
    public int TripSoldUnits;
    public string? LastShopWhere;
    public HashSet<ulong> RelayedAnimals { get; } = [];
    public ulong LoadAnimalId;
    public long LoadAnimalDeadlineTick;
    public bool LoadAnimalHandingOff;
    public HashSet<ulong> LoadedAnimals { get; } = [];
    public List<string> AnimalLoadBatch { get; } = [];
    public HashSet<string> SkippedRecords { get; } = new(StringComparer.Ordinal);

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
    /// Last tick a stranded caravan guard or trader was ordered to walk home, with retry count for unstuck nudges (not saved).
    /// </summary>
    readonly Dictionary<ulong, (long Tick, int Retries)> _caravanReturnWalk = [];

    /// <summary>
    /// Cached read-only <see cref="Market"/> for the current world seed, used to rank open destination shops by best sell value.
    /// </summary>
    ulong _traderMarketSeed;
    Market? _traderMarket;

    Market TraderMarket(World world)
    {
        if (_traderMarket is null || _traderMarketSeed != world.Seed)
        {
            _traderMarketSeed = world.Seed;
            _traderMarket = new Market(_data, world.Seed);
        }
        return _traderMarket;
    }

    /// <summary>
    /// How many town traders a town may have: one to start, plus one for every ten residents.
    /// </summary>
    int TraderPlaces(string key) => Math.Max(1, ResidentsOf(key) / 10 + 1);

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
                SeatTrader(world, key, id);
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
                if (cgid == 0 || _residents[cgid].Town != ckey || IsGuard(cgid)) return true;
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
        DropCaravanGuard(id);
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
            if (!TryPayRoleWage(world, id, key, wage, pay, squad, out _, out bool shouldLeave))
            {
                if (shouldLeave)
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} left the town: unpaid {pay.Unpaid} day{(pay.Unpaid == 1 ? "" : "s")} running");
                    StopCaravanGuard(world, id);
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
    /// Takes a resident off the town traders and removes Fiefdom's trader job.
    /// </summary>
    void StopTrader(World world, ulong id)
    {
        if (!_traders.Remove(id, out string? key)) return;
        UnseatTrader(id);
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
            if (!TryPayRoleWage(world, id, key, wage, pay, squad, out _, out bool shouldLeave))
            {
                if (shouldLeave)
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} left the town: unpaid {pay.Unpaid} day{(pay.Unpaid == 1 ? "" : "s")} running");
                    StopTrader(world, id);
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
    /// Finds the highest-value town-stock surplus item in <paramref name="town"/> above <see cref="TownReserve"/> matching <paramref name="allowed"/>
    /// and worth at least <see cref="TraderMinUnitValue"/> cats per unit, skipping any unreachable boxes in <paramref name="skipped"/>.
    /// </summary>
    (string BoxId, ItemInstance Item, int Available)? FindSurplusForTrader(World world, PlayerTown town, TownState state, Goods allowed, HashSet<string>? skipped = null, HashSet<string>? skippedRecords = null)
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
                if (skippedRecords is not null && skippedRecords.Contains(item.Record)) continue;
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
    /// Whether the trader's own inventory or worn backpack carries at least one unit of manifest or player-packed trade cargo.
    /// </summary>
    bool TraderSelfCarriesCargo(CharacterCold cold, TraderTrip trip, TownState state)
    {
        if (cold.Inventory is not { } inv) return false;
        if (trip.Manifest.Count > 0)
        {
            var records = new HashSet<string>(trip.Manifest, StringComparer.Ordinal);
            foreach (var it in inv.Items)
                if (it.Section == "main" && records.Contains(it.Record) && it.Quantity > 0) return true;
            if (inv.Backpack?.Contents is { } bag)
                foreach (var it in bag.Items)
                    if (records.Contains(it.Record) && it.Quantity > 0) return true;
        }
        return CountBackpackTradeGoods(inv, state.TraderGoods) > 0;
    }

    /// <summary>
    /// Whether the trader (or any conscious pack animal of their caravan) still carries at least one unit of manifest or player-packed backpack cargo.
    /// </summary>
    bool TraderStillCarriesCargo(World world, CharacterCold cold, TraderTrip trip, TownState state)
    {
        if (TraderSelfCarriesCargo(cold, trip, state)) return true;
        var table = world.Characters;
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != state.Key || rec.Role != AnimalRole.Pack || cold.LastingId.IsNone || !PackOfTrader(aid, cold.LastingId.Value)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            if (table.Cold(aslot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, Inventory: { } ainv }) continue;
            if (_packManifests.TryGetValue(aid, out var pm) && pm.Count > 0)
            {
                var recs = new HashSet<string>(pm, StringComparer.Ordinal);
                foreach (var it in ainv.Items)
                    if (it.Section == "main" && recs.Contains(it.Record) && it.Quantity > 0) return true;
                if (ainv.Backpack?.Contents is { } abag)
                    foreach (var it in abag.Items)
                        if (recs.Contains(it.Record) && it.Quantity > 0) return true;
            }
            if (CountPackAnimalTradeGoods(ainv, state.TraderGoods) > 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Steps town traders once a second: maintains their job list and drives loading, outbound travel, open-shop trading, bar waiting, and returning home.
    /// </summary>
    void StepTraders(World world)
    {
        if (world.Tick % 30 != 0) return;
        StepRoadSquads(world);
        if (_traders.Count == 0 && _caravanGuards.Count == 0 && _caravans.Count == 0) return;
        StepCaravans(world);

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

            if (cold.Medical is { Dead: true })
            {
                if (_traderTrips.Remove(id, out var deadTrip))
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} was killed on the road to {deadTrip.DestinationName}");
                    Log($"{town.Name}: trader {r.Name} died on road to {deadTrip.DestinationName}; caravan guards aborting");
                }
                continue;
            }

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
                var pos = table.Next[slot].Position;
                if (_bedHealing.ContainsKey(id) && InTown(pos, town)) continue;
                if (!_traderTrips.TryGetValue(id, out var trip))
                {
                    if (!InTown(pos, town))
                    {
                        // Never start a fresh caravan trip from the wilderness: walk the stranded trader back home first.
                        OrderStrandedCaravanMemberHome(world, town, id, c, slot, cold, pos);
                        continue;
                    }
                    _caravanReturnWalk.Remove(id);

                    if (!cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned
                        && cold.SlaveState == 0 && cold.CarriedBy.IsNone
                        && (!_traderCooldown.TryGetValue(id, out double until) || world.GameHours >= until))
                    {
                        var state = TownOf(key);
                        bool hasStock = FindSurplusForTrader(world, town, state, state.TraderGoods) is not null;
                        bool hasBag = (cold.Inventory is { } tinv && CountBackpackTradeGoods(tinv, state.TraderGoods) > 0)
                            || CountInTownPackAnimalCargo(world, town, state, id) > 0;
                        if (CaravanLedBy(id) is not { Approved: true } caravan)
                        {
                            // Held: the caravan waits at home until the player sends it out.
                        }
                        else if (FiefdomApi.DecisionHooks.Length > 0
                            && !DecideCaravanMayLeave(world, state.Key, caravan.Number, id, caravan.Members.Count))
                        {
                            // Another mod's decision holds the caravan at home for now.
                        }
                        else if (PickTradeDestination(world, town, state) is { } dest && (hasStock || hasBag))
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
                    && !cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned
                    && cold.SlaveState == 0 && cold.CarriedBy.IsNone)
                {
                    DriveTraderTrip(world, town, TownOf(key), id, slot, cold, trip);
                }
            }
        }

        StepCaravanGuards(world);
    }

    /// <summary>
    /// Orders an unescorted caravan guard or stranded trader back to their home town day or night, overriding resident sleep stalls and applying
    /// a lateral unstuck step when local navigation mesh obstacles block the direct path.
    /// </summary>
    void OrderStrandedCaravanMemberHome(World world, PlayerTown town, ulong id, CharacterId c, int slot, CharacterCold cold, Vector3 pos)
    {
        if (cold.InCombat || cold.Medical is { Incapacitated: true } or { Dead: true }
            || cold.IsImprisoned || !cold.CarriedBy.IsNone || cold.SlaveState == 1) return;
        byte task = world.Characters.Next[slot].Task;
        if (task is (byte)CharacterTask.Treat or (byte)CharacterTask.PickUp or (byte)CharacterTask.PutDown) return;
        if (PlayerOrders.Holds(world, slot)) return;
        if (task == (byte)CharacterTask.GoTo && cold.WalkEnd == WalkEnd.None) return;

        var rec = _caravanReturnWalk.GetValueOrDefault(id);
        if (world.Tick - rec.Tick < 150) return;

        int retries = cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished ? rec.Retries + 1 : 0;
        var home = Centre(town);
        var homePoint = new Vector3(home.X, town.Position.Y, home.Y);
        var target = (retries > 0 && retries % 2 == 1) ? UnstuckStep(pos, homePoint, id, retries) : homePoint;

        world.GiveOrder(c, TaskType.MoveCusOrdered, point: target);
        _caravanReturnWalk[id] = (world.Tick, retries);
    }

    /// <summary>
    /// Computes a deterministic 95-unit lateral step away from a blocked straight-line path toward <paramref name="goal"/> so a character snagged
    /// on a local navigation mesh edge steps around it before resuming the main route.
    /// </summary>
    static Vector3 UnstuckStep(Vector3 from, Vector3 goal, ulong seedId, int retry)
    {
        var delta = new Vector2(goal.X - from.X, goal.Z - from.Z);
        float len = delta.Length();
        var fwd = len > 1f ? delta / len : new Vector2(1f, 0f);
        float sign = ((seedId + (ulong)retry) & 1UL) == 0 ? 1f : -1f;
        var perp = new Vector2(-fwd.Y * sign, fwd.X * sign);
        // Step ~75u sideways and ~55u slightly back/forward depending on retry phase.
        float forwardMix = (retry % 4 == 1) ? 0.35f : -0.35f;
        var dir = Vector2.Normalize(perp + fwd * forwardMix);
        return new Vector3(from.X + dir.X * 95f, from.Y, from.Z + dir.Y * 95f);
    }

    /// <summary>
    /// Pairs each assigned caravan guard with an active trader trip in their town: escorts healthy traders, attempts rescue when a trader is
    /// kidnapped, critically injured, or enslaved, and returns home day or night when a trader is killed or no trip is active.
    /// </summary>
    void StepCaravanGuards(World world)
    {
        if (_caravanGuards.Count == 0) return;

        var table = world.Characters;
        var activeByTown = new Dictionary<string, List<(ulong TraderId, CharacterId CharId, int Slot, CharacterCold Cold)>>(StringComparer.Ordinal);
        foreach (var (tid, trip) in _traderTrips)
        {
            var tc = world.LastingIds.Find(new LastingId(tid));
            if (tc.IsNone || !table.TryResolveNext(tc, out int tslot) || !table.Next[tslot].Alive
                || table.Cold(tslot) is not { Medical.Dead: false } tcold) continue;
            if (!activeByTown.TryGetValue(trip.Town, out var list)) activeByTown[trip.Town] = list = [];
            list.Add((tid, tc, tslot, tcold));
        }

        // Track traders already being carried or picked up by a rescuer so only one guard lifts them.
        var rescuerAssigned = new HashSet<ulong>();
        foreach (var (gid, _) in _caravanGuards)
        {
            var gc = world.LastingIds.Find(new LastingId(gid));
            if (gc.IsNone || !table.TryResolveNext(gc, out int gs) || table.Cold(gs) is not { } gcold) continue;
            if (!gcold.Carrying.IsNone && table.TryResolveNext(gcold.Carrying, out int bs) && table.Cold(bs) is { LastingId.IsNone: false } bc)
                rescuerAssigned.Add(bc.LastingId.Value);
            if (table.Next[gs].Task == (byte)CharacterTask.PickUp && !gcold.CarryTarget.IsNone
                && table.TryResolveNext(gcold.CarryTarget, out int ts2) && table.Cold(ts2) is { LastingId.IsNone: false } tc2)
                rescuerAssigned.Add(tc2.LastingId.Value);
        }

        foreach (var (id, key) in _caravanGuards.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is not { } town)
            {
                StopCaravanGuard(world, id);
                continue;
            }

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { } cold) continue;
            if (cold.Medical is { Dead: true }) continue;

            var pos = table.Next[slot].Position;

            // Leave a wounded caravan guard resting in a town bed until StepTownBedHealing wakes them.
            if (_bedHealing.ContainsKey(id) && InTown(pos, town))
            {
                ClearCaravanBodyguardJob(world, id);
                continue;
            }

            // If this guard is carrying a rescued trader or fellow caravan guard, bring them home day or night and set them down inside town.
            if (!cold.Carrying.IsNone && table.TryResolveNext(cold.Carrying, out int carriedSlot)
                && table.Cold(carriedSlot) is { LastingId.IsNone: false } carriedCold
                && (_traders.ContainsKey(carriedCold.LastingId.Value) || _caravanGuards.ContainsKey(carriedCold.LastingId.Value)))
            {
                bool carryingTrader = _traders.ContainsKey(carriedCold.LastingId.Value);
                ClearCaravanBodyguardJob(world, id);
                if (InTown(pos, town))
                {
                    if (table.Next[slot].Task != (byte)CharacterTask.PutDown && !PlayerOrders.Holds(world, slot))
                    {
                        var putCheck = world.GiveOrder(c, TaskType.PutDownObject, target: cold.Carrying);
                        if (putCheck.Verdict == OrderVerdict.Run)
                        {
                            ulong carriedId = carriedCold.LastingId.Value;
                            if (carryingTrader)
                            {
                                _traderTrips.Remove(carriedId);
                                _traderCooldown[carriedId] = world.GameHours + TraderCooldownHours;
                            }
                            TownOf(key).Tell(world.GameHours, $"{r.Name} carried {carriedCold.Name} safely back to town");
                            Log($"{town.Name}: caravan guard {r.Name} delivered rescued {(carryingTrader ? "trader" : "caravan guard")} {carriedCold.Name} home");
                        }
                    }
                    _caravanReturnWalk.Remove(id);
                }
                else
                {
                    OrderStrandedCaravanMemberHome(world, town, id, c, slot, cold, pos);
                }
                continue;
            }

            var pay = PayOf(id);
            // A guard walks only with their own caravan's trader, while that trader is on a trip.
            (ulong TraderId, CharacterId CharId, int Slot, CharacterCold Cold) target = default;
            bool hasActive = false;
            if (CaravanOfGuard(id) is { Leader: not 0 } caravan && activeByTown.TryGetValue(key, out var targets))
                foreach (var t in targets)
                    if (t.TraderId == caravan.Leader) { target = t; hasActive = true; break; }
            bool on = hasActive && pay.Unpaid == 0;

            if (!on)
            {
                ClearCaravanBodyguardJob(world, id);
                if (!InTown(pos, town))
                    OrderStrandedCaravanMemberHome(world, town, id, c, slot, cold, pos);
                else
                    _caravanReturnWalk.Remove(id);
                continue;
            }

            var tc = target.Cold!;

            // If another caravan guard is carrying the trader back to town, escort that carrier instead of the carried trader
            // so the remaining guards stay with the rescue party rather than standing where the trader was picked up.
            CharacterId escortCharId = target.CharId;
            string escortName = tc.Name;
            bool traderCarriedHome = false;
            Vector3 escortPos = table.Next[target.Slot].Position;
            if (!tc.CarriedBy.IsNone && tc.CarriedBy != c && table.TryResolveNext(tc.CarriedBy, out int carrierSlot)
                && table.Next[carrierSlot].Alive
                && table.Cold(carrierSlot) is { IsPlayer: true, Medical.Dead: false, LastingId.IsNone: false } carrierCold
                && _caravanGuards.ContainsKey(carrierCold.LastingId.Value))
            {
                escortCharId = tc.CarriedBy;
                escortName = carrierCold.Name;
                traderCarriedHome = true;
                escortPos = table.Next[carrierSlot].Position;
            }

            // Keep Bodyguard + StayCloseToTarget jobs on the active escort target (the trader, or the guard carrying them home).
            int bgIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.Bodyguard);
            int folIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.StayCloseToTarget);
            if (bgIdx < 0 || cold.Jobs[bgIdx].Character != escortCharId || folIdx < 0 || cold.Jobs[folIdx].Character != escortCharId)
            {
                for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                    if (cold.Jobs[i].Type is TaskType.Bodyguard or TaskType.StayCloseToTarget) cold.Jobs.RemoveAt(i);
                cold.Jobs.Add(PermaJob.OfCharacter(TaskType.Bodyguard, escortCharId));
                cold.Jobs.Add(PermaJob.OfCharacter(TaskType.StayCloseToTarget, escortCharId));
                DecisionSystem.Request(cold);
                Log($"{town.Name}: caravan guard {r.Name} escorting {escortName}");
            }

            // If the trader is being carried home and this escort guard stalled idle/wandering behind the carrier, nudge them along.
            if (traderCarriedHome && !cold.InCombat && cold.Medical is not { Incapacitated: true }
                && !cold.IsImprisoned && cold.CarriedBy.IsNone && !PlayerOrders.Holds(world, slot))
            {
                byte curTask = table.Next[slot].Task;
                float distToCarrier = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(escortPos.X, escortPos.Z));
                if (distToCarrier > 180f && curTask is (byte)CharacterTask.Idle or (byte)CharacterTask.Wander)
                {
                    var rec = _caravanReturnWalk.GetValueOrDefault(id);
                    if (world.Tick - rec.Tick >= 150)
                    {
                        int retries = cold.WalkEnd == WalkEnd.Failed ? rec.Retries + 1 : 0;
                        var step = (retries > 0 && retries % 2 == 1) ? UnstuckStep(pos, escortPos, id, retries) : escortPos;
                        world.GiveOrder(c, TaskType.MoveCusOrdered, point: step);
                        _caravanReturnWalk[id] = (world.Tick, retries);
                    }
                }
                else if (distToCarrier <= 140f)
                {
                    _caravanReturnWalk.Remove(id);
                }
            }
            else
            {
                _caravanReturnWalk.Remove(id);
            }

            // Active rescue when the assigned trader is kidnapped, caged, enslaved, or critically injured.
            if (cold.InCombat || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || !cold.CarriedBy.IsNone) continue;
            byte guardTask = table.Next[slot].Task;
            if (guardTask is (byte)CharacterTask.Treat or (byte)CharacterTask.PickUp or (byte)CharacterTask.PutDown) continue;

            // 1. Kidnapped (carried by a non-player): attack the kidnapper to free the trader.
            if (!tc.CarriedBy.IsNone && table.TryResolveNext(tc.CarriedBy, out int kslot)
                && table.Cold(kslot) is { IsPlayer: false, Medical.Dead: false })
            {
                if (!PlayerOrders.Holds(world, slot))
                    world.GiveOrder(c, TaskType.FocusedMeleeAttack, target: tc.CarriedBy);
                continue;
            }

            // 2. Imprisoned in a cage: pick lock if locked, else lift them out and carry home.
            if (tc.IsImprisoned && tc.InWhat is { Length: > 0 } cageId && world.Fixtures.Find(cageId) is { } cage)
            {
                if (cage.Lock is { EffectivelyLocked: true })
                {
                    if (!PlayerOrders.Holds(world, slot))
                        world.GiveOrder(c, TaskType.PickLock, site: cageId);
                }
                else if (cold.Carrying.IsNone && rescuerAssigned.Add(target.TraderId))
                {
                    world.Commands.Enqueue(new PickUpOrder([c], target.CharId) { Tick = world.Tick + 1 });
                    Log($"{town.Name}: caravan guard {r.Name} lifting {tc.Name} from unlocked cage {cageId}");
                }
                continue;
            }

            // 3. Enslaved (not caged): attack nearby hostile slavers around the trader.
            if (tc.SlaveState == 1)
            {
                var tpos = table.Next[target.Slot].Position;
                CharacterId captor = CharacterId.None;
                float bestD2 = 350f * 350f;
                for (int s = 0; s < table.HighWater; s++)
                {
                    if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, Medical: { Dead: false, Incapacitated: false } } other) continue;
                    bool isCaptor = other.Faction == tc.SlaveOwner || AggroSystem.IsEnemy(_data.Relations, world.Player.Faction, other.Faction);
                    if (!isCaptor) continue;
                    float d2 = Vector3.DistanceSquared(table.Next[s].Position, tpos);
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        captor = table.IdOf(s);
                    }
                }
                if (!captor.IsNone && !PlayerOrders.Holds(world, slot))
                    world.GiveOrder(c, TaskType.FocusedMeleeAttack, target: captor);
                continue;
            }

            // 4. Critically injured / incapacitated trader on the ground outside town: after bandaging (or if no kit / medic blocked), pick them up and carry home.
            var traderPos = table.Next[target.Slot].Position;
            if (tc.Medical is { Incapacitated: true } && tc.CarriedBy.IsNone && !tc.IsImprisoned && !InTown(traderPos, town))
            {
                bool needsAid = Meitou.Simulation.FirstAid.FirstAidSystem.NeedsFirstAid(world, tc);
                bool canRoadBandage = needsAid && !tc.InCombat && !_treatRetry.ContainsKey(target.TraderId)
                    && !_kitTrips.ContainsKey(id) && Vector3.DistanceSquared(pos, traderPos) <= 450f * 450f
                    && cold.Inventory is { } ginv && HasFirstAidKit(ginv);
                if (canRoadBandage)
                    continue; // StepCaravanFirstAid will bandage them first.
                if (cold.Carrying.IsNone && !PlayerOrders.Holds(world, slot) && rescuerAssigned.Add(target.TraderId))
                {
                    world.Commands.Enqueue(new PickUpOrder([c], target.CharId) { Tick = world.Tick + 1 });
                    Log($"{town.Name}: caravan guard {r.Name} rescuing downed trader {tc.Name}");
                    continue;
                }
            }

            // 5. Critically injured / incapacitated fellow caravan guard outside town: one free guard carries them back to town while the trader
            // and remaining guards continue with the caravan mission.
            if (cold.Carrying.IsNone && !PlayerOrders.Holds(world, slot))
            {
                foreach (var (otherId, otherKey) in _caravanGuards)
                {
                    if (otherId == id || otherKey != key || rescuerAssigned.Contains(otherId)) continue;
                    var oc = world.LastingIds.Find(new LastingId(otherId));
                    if (oc.IsNone || !table.TryResolveNext(oc, out int oslot) || !table.Next[oslot].Alive) continue;
                    if (table.Cold(oslot) is not { Medical: { Dead: false, Incapacitated: true }, CarriedBy.IsNone: true, IsImprisoned: false } ocold) continue;
                    var opos = table.Next[oslot].Position;
                    if (InTown(opos, town)) continue;
                    if (Vector3.DistanceSquared(pos, opos) > 1200f * 1200f) continue;

                    bool needsAid = Meitou.Simulation.FirstAid.FirstAidSystem.NeedsFirstAid(world, ocold);
                    bool canRoadBandage = needsAid && !ocold.InCombat && !_treatRetry.ContainsKey(otherId)
                        && !_kitTrips.ContainsKey(id) && Vector3.DistanceSquared(pos, opos) <= 450f * 450f
                        && cold.Inventory is { } ginv && HasFirstAidKit(ginv);
                    if (canRoadBandage)
                        break; // StepCaravanFirstAid will bandage the downed guard first.

                    if (rescuerAssigned.Add(otherId))
                    {
                        world.Commands.Enqueue(new PickUpOrder([c], oc) { Tick = world.Tick + 1 });
                        Log($"{town.Name}: caravan guard {r.Name} rescuing downed caravan guard {ocold.Name}");
                        break;
                    }
                }
            }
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
                bool loadingTimedOut = world.GameHours - trip.StartedAt > 6.0;

                // Phase 1A: if carrying a batch picked up for an in-town pack animal, walk to that animal and load its backpack physically.
                if (!loadingTimedOut && trip.LoadAnimalId != 0 && trip.LoadAnimalHandingOff)
                {
                    var ac = world.LastingIds.Find(new LastingId(trip.LoadAnimalId));
                    int aslot = -1;
                    bool validAnimal = !ac.IsNone && PackOfTrader(trip.LoadAnimalId, id) && table.TryResolveNext(ac, out aslot) && table.Next[aslot].Alive
                        && InTown(table.Next[aslot].Position, town)
                        && table.Cold(aslot) is { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, CarriedBy.IsNone: true } acold
                        && HasBackpack(acold);
                    if (!validAnimal || world.Tick > trip.LoadAnimalDeadlineTick)
                    {
                        // Keep any already-picked items in trip.Manifest so the trader carries and sells them themselves.
                        trip.LoadedAnimals.Add(trip.LoadAnimalId);
                        trip.LoadAnimalId = 0;
                        trip.LoadAnimalHandingOff = false;
                        trip.AnimalLoadBatch.Clear();
                        trip.PathRetries = 0;
                        return;
                    }
                    var apos = table.Next[aslot].Position;
                    float distAnimal = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(apos.X, apos.Z));
                    bool sameFloor = MathF.Abs(pos.Y - apos.Y) <= 30f;
                    if ((distAnimal <= 55f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && distAnimal <= 95f && sameFloor))
                    {
                        int deposited = DepositBatchIntoPackAnimal(world, trip.LoadAnimalId, inv, trip);
                        int packNow = _packManifests.TryGetValue(trip.LoadAnimalId, out var pm) ? pm.Count : 0;
                        if (deposited <= 0 || packNow >= 40)
                            trip.LoadedAnimals.Add(trip.LoadAnimalId);
                        trip.LoadAnimalId = 0;
                        trip.LoadAnimalHandingOff = false;
                        trip.AnimalLoadBatch.Clear();
                        trip.PathRetries = 0;
                        trip.LastWalkTick = 0;
                        return;
                    }
                    if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        if (table.Next[slot].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(id)) return;
                        if (world.Tick - trip.LastWalkTick < 150) return;
                        if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
                        {
                            trip.PathRetries++;
                            if (trip.PathRetries >= 5)
                            {
                                trip.LoadedAnimals.Add(trip.LoadAnimalId);
                                trip.LoadAnimalId = 0;
                                trip.LoadAnimalHandingOff = false;
                                trip.AnimalLoadBatch.Clear();
                                trip.PathRetries = 0;
                                return;
                            }
                        }
                        var step = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                            ? UnstuckStep(pos, apos, id, trip.PathRetries)
                            : apos;
                        WalkTraderTo(world, slot, cold, step);
                        trip.LastWalkTick = world.Tick;
                    }
                    return;
                }

                // Phase 1B: pick up the next batch from town-stock boxes to physically carry to an in-town Pack animal.
                if (!loadingTimedOut && FindPackAnimalToLoad(world, town, state.Key, trip.LoadedAnimals, id) is { } packTarget)
                {
                    if (FindSurplusForTrader(world, town, state, state.TraderGoods, trip.SkippedBoxes, trip.SkippedRecords) is { } animalBox)
                    {
                        if (world.Buildings.Find(animalBox.BoxId) is { Complete: true } boxSite && world.Machines.Find(animalBox.BoxId)?.Storage is { } boxStock)
                        {
                            float bd = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                            bool sameFloor = MathF.Abs(pos.Y - boxSite.Position.Y) <= 30f;
                            bool reached = (bd <= 38f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && bd <= 65f && sameFloor);
                            if (reached)
                            {
                                int want = Math.Min(animalBox.Available, Math.Min(packTarget.RemainingCap, maxCargo));
                                int moved = ItemMoves.Move(boxStock, animalBox.Item, want, inv, null);
                                if (moved > 0)
                                {
                                    world.Machines.Touch();
                                    trip.CargoUnits += moved;
                                    trip.AnimalLoadBatch.Clear();
                                    for (int i = 0; i < moved; i++)
                                    {
                                        trip.Manifest.Add(animalBox.Item.Record);
                                        trip.AnimalLoadBatch.Add(animalBox.Item.Record);
                                    }
                                    trip.LoadBox = null;
                                    trip.LoadAnimalId = packTarget.Id;
                                    trip.LoadAnimalHandingOff = true;
                                    trip.LoadAnimalDeadlineTick = world.Tick + 2700;
                                    trip.PathRetries = 0;
                                    WalkTraderTo(world, slot, cold, packTarget.Pos);
                                    trip.LastWalkTick = world.Tick;
                                    return;
                                }
                                // This item did not fit in the trader's own inventory: skip this item record so smaller surplus items can still be loaded.
                                trip.SkippedRecords.Add(animalBox.Item.Record);
                                trip.LoadBox = null;
                                return;
                            }
                            else
                            {
                                if (trip.LoadBox != animalBox.BoxId)
                                {
                                    trip.LoadBox = animalBox.BoxId;
                                    trip.BoxTriedFlat = false;
                                    trip.BoxWalkDeadline = world.Tick + Math.Max(2400L, (long)(30f * bd));
                                    WalkTraderTo(world, slot, cold, boxSite.Position);
                                    trip.LastWalkTick = world.Tick;
                                    return;
                                }
                                bool walkFailed = cold.WalkEnd == WalkEnd.Failed;
                                bool walkStuck = world.Tick > trip.BoxWalkDeadline;
                                if (walkFailed && !trip.BoxTriedFlat)
                                {
                                    trip.BoxTriedFlat = true;
                                    MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Walk);
                                    trip.LastWalkTick = world.Tick;
                                    return;
                                }
                                if (walkFailed || walkStuck)
                                {
                                    trip.SkippedBoxes.Add(animalBox.BoxId);
                                    trip.LoadBox = null;
                                    Log($"{town.Name}: trader {cold.Name} could not reach box {animalBox.BoxId} ({(walkFailed ? "path failed" : "timeout")}, dist {bd:0}, dy {MathF.Abs(pos.Y - boxSite.Position.Y):0}), skipping");
                                    return;
                                }
                                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                                {
                                    WalkTraderTo(world, slot, cold, boxSite.Position);
                                    trip.LastWalkTick = world.Tick;
                                }
                                return;
                            }
                        }
                        else
                        {
                            trip.SkippedBoxes.Add(animalBox.BoxId);
                            return;
                        }
                    }
                }

                // Phase 2: load the trader's own pack from remaining town-stock surplus.
                if (!loadingTimedOut && trip.Manifest.Count < maxCargo && FindSurplusForTrader(world, town, state, state.TraderGoods, trip.SkippedBoxes, trip.SkippedRecords) is { } next)
                {
                    if (world.Buildings.Find(next.BoxId) is { Complete: true } boxSite && world.Machines.Find(next.BoxId)?.Storage is { } boxStock)
                    {
                        float bd = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                        bool sameFloor = MathF.Abs(pos.Y - boxSite.Position.Y) <= 30f;
                        bool reached = (bd <= 38f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && bd <= 65f && sameFloor);
                        if (reached)
                        {
                            int want = Math.Min(next.Available, maxCargo - trip.Manifest.Count);
                            int moved = ItemMoves.Move(boxStock, next.Item, want, inv, null);
                            if (moved > 0)
                            {
                                world.Machines.Touch();
                                trip.CargoUnits += moved;
                                for (int i = 0; i < moved; i++) trip.Manifest.Add(next.Item.Record);
                                trip.LoadBox = null;
                                return;
                            }
                            // Item did not fit in the trader's remaining pack space; skip this item record so smaller items can still fill remaining slots.
                            trip.SkippedRecords.Add(next.Item.Record);
                            trip.LoadBox = null;
                            return;
                        }
                        else
                        {
                            if (trip.LoadBox != next.BoxId)
                            {
                                trip.LoadBox = next.BoxId;
                                trip.BoxTriedFlat = false;
                                trip.BoxWalkDeadline = world.Tick + Math.Max(2400L, (long)(30f * bd));
                                WalkTraderTo(world, slot, cold, boxSite.Position);
                                trip.LastWalkTick = world.Tick;
                                return;
                            }
                            bool walkFailed = cold.WalkEnd == WalkEnd.Failed;
                            bool walkStuck = world.Tick > trip.BoxWalkDeadline;
                            if (walkFailed && !trip.BoxTriedFlat)
                            {
                                trip.BoxTriedFlat = true;
                                MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Walk);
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
                                WalkTraderTo(world, slot, cold, boxSite.Position);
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

                int bagUnits = CountBackpackTradeGoods(inv, state.TraderGoods) + CountInTownPackAnimalCargo(world, town, state, id);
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
                double abortHours = Math.Clamp(dist / 60.0, 36.0, 144.0);
                trip.Stage = TraderStage.Outbound;
                trip.StartedAt = world.GameHours;
                trip.ExpectedArrive = world.GameHours + abortHours;
                trip.LastWalkTick = 0;
                trip.PathRetries = 0;
                trip.LoadBox = null;
                trip.LoadAnimalId = 0;
                trip.LoadAnimalHandingOff = false;
                trip.AnimalLoadBatch.Clear();
                WalkTraderTo(world, slot, cold, trip.DestinationPos);
                trip.LastWalkTick = world.Tick;
                state.Tell(world.GameHours, $"{cold.Name} set out for {trip.DestinationName} with {totalUnits} trade goods");
                EmitTownEvent(world, FiefdomTownEventKind.CaravanDeparted, state.Key, town.Name, actorLastingId: id, detail: trip.DestinationName);
                Log($"{town.Name}: trader {cold.Name} outbound to {trip.DestinationName} ({totalUnits} units, {dist:0}u away)");
                break;

            case TraderStage.Outbound:
                float distToDest = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                if (distToDest <= 700f || (cold.WalkEnd == WalkEnd.Finished && distToDest <= 1000f))
                {
                    trip.Stage = TraderStage.Shopping;
                    trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 8.0);
                    trip.PathRetries = 0;
                    trip.TargetShopBuilding = null;
                    trip.TargetShopName = null;
                    trip.TargetShopTerms = null;
                    trip.LastWalkTick = 0;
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
                    if (table.Next[slot].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(id)) return;
                    if (world.Tick - trip.LastWalkTick < 150) return;
                    if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
                    {
                        trip.PathRetries++;
                        if (trip.PathRetries >= 8)
                        {
                            state.Tell(world.GameHours, $"{cold.Name} could not find a road to {trip.DestinationName} and turned back");
                            Log($"{town.Name}: trader {cold.Name} failed to path to {trip.DestinationName} after {trip.PathRetries} tries ({distToDest:0}u away), returning");
                            BeginTraderReturn(world, town, slot, cold, trip);
                            return;
                        }
                    }
                    var nextPoint = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                        ? UnstuckStep(pos, trip.DestinationPos, id, trip.PathRetries)
                        : trip.DestinationPos;
                    WalkTraderTo(world, slot, cold, nextPoint);
                    trip.LastWalkTick = world.Tick;
                }
                break;

            case TraderStage.Shopping:
                if (IsTradeDestinationHostile(world, trip.DestinationId))
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: faction is hostile");
                    Log($"{town.Name}: trader {cold.Name} aborted at {trip.DestinationName} (hostile)");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (world.GameHours >= trip.ExpectedArrive)
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    state.Tell(world.GameHours, $"{cold.Name} could not finish trading in {trip.DestinationName} and turned back");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }

                // Step A: if walking to a nearby pack animal to pull the next batch of cargo for relay, handle that transfer first.
                if (trip.RelayAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(trip.RelayAnimalId));
                    int aslot = -1;
                    bool validAnimal = !ac.IsNone && table.TryResolveNext(ac, out aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, CarriedBy.IsNone: true };
                    if (!validAnimal || world.Tick > trip.RelayDeadlineTick)
                    {
                        trip.RelayedAnimals.Add(trip.RelayAnimalId);
                        trip.RelayAnimalId = 0;
                        trip.PathRetries = 0;
                        return;
                    }
                    var apos = table.Next[aslot].Position;
                    float distAnimal = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(apos.X, apos.Z));
                    if (distAnimal > 900f)
                    {
                        trip.RelayedAnimals.Add(trip.RelayAnimalId);
                        trip.RelayAnimalId = 0;
                        trip.PathRetries = 0;
                        return;
                    }
                    if (distAnimal <= 85f || (cold.WalkEnd == WalkEnd.Finished && distAnimal <= 145f))
                    {
                        int cap = cold.Inventory?.Backpack?.Contents is not null ? TraderBackpackMaxCargoUnits : TraderMaxCargoUnits;
                        int moved = cold.Inventory is { } tinv
                            ? PullCargoFromPackAnimal(world, trip.RelayAnimalId, tinv, trip, state.TraderGoods, cap)
                            : 0;
                        if (moved > 0)
                        {
                            trip.RelayTrips++;
                            trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 4.0);
                            Log($"{town.Name}: trader {cold.Name} took {moved} goods from pack animal to relay to shop");
                        }
                        else
                        {
                            trip.RelayedAnimals.Add(trip.RelayAnimalId);
                        }
                        trip.RelayAnimalId = 0;
                        trip.TargetShopBuilding = null;
                        trip.PathRetries = 0;
                        trip.LastWalkTick = 0;
                        return;
                    }
                    if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        if (table.Next[slot].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(id)) return;
                        if (world.Tick - trip.LastWalkTick < 150) return;
                        if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
                        {
                            trip.PathRetries++;
                            if (trip.PathRetries >= 5)
                            {
                                trip.RelayedAnimals.Add(trip.RelayAnimalId);
                                trip.RelayAnimalId = 0;
                                trip.PathRetries = 0;
                                return;
                            }
                        }
                        var step = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                            ? UnstuckStep(pos, apos, id, trip.PathRetries)
                            : apos;
                        WalkTraderTo(world, slot, cold, step);
                        trip.LastWalkTick = world.Tick;
                    }
                    return;
                }

                // Step B: if the trader's own pack has no sellable goods right now, check for a nearby pack animal to relay from before leaving.
                if (!TraderSelfCarriesCargo(cold, trip, state))
                {
                    if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithCargo(world, state.Key, id, pos, state.TraderGoods, trip.RelayedAnimals) is { } nextAnimal)
                    {
                        trip.PackCatchUpUntil = 0;
                        trip.RelayAnimalId = nextAnimal.Id;
                        trip.RelayDeadlineTick = world.Tick + 2700;
                        trip.PathRetries = 0;
                        WalkTraderTo(world, slot, cold, nextAnimal.Pos);
                        trip.LastWalkTick = world.Tick;
                        return;
                    }
                    // If a slower pack animal with cargo is still catching up (within 2500u), pause briefly (up to 1.5 game hours) instead of leaving it behind.
                    if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithCargo(world, state.Key, id, pos, state.TraderGoods, trip.RelayedAnimals, 2500f) is not null)
                    {
                        if (trip.PackCatchUpUntil <= 0) trip.PackCatchUpUntil = world.GameHours + 1.5;
                        if (world.GameHours < trip.PackCatchUpUntil) return;
                    }
                    if (trip.TripProceeds > 0)
                        AnnounceTripProceeds(world, town, state, cold, trip);
                    else
                        state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: no trade goods left to sell");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }

                var (bestShop, totalShops) = EvaluateTownShops(world, trip, cold, state, pos);
                if (bestShop is { } chosen)
                {
                    if (trip.TargetShopBuilding != chosen.BuildingId)
                    {
                        trip.TargetShopBuilding = chosen.BuildingId;
                        trip.TargetShopName = chosen.ShopName;
                        trip.TargetShopPos = chosen.Pos;
                        trip.TargetShopTerms = chosen.Terms;
                        trip.PathRetries = 0;
                        WalkTraderTo(world, slot, cold, chosen.Pos);
                        trip.LastWalkTick = world.Tick;
                        Log($"{town.Name}: trader {cold.Name} heading to open shop {chosen.ShopName} in {trip.DestinationName}");
                        return;
                    }

                    float distToShop = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(chosen.Pos.X, chosen.Pos.Z));
                    if (distToShop <= 105f || (cold.WalkEnd == WalkEnd.Finished && distToShop <= 190f))
                    {
                        CompleteTradeAtDestination(world, town, state, slot, cold, trip, chosen.Terms, chosen.ShopName);
                        return;
                    }

                    if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        if (world.Tick - trip.LastWalkTick < 150) return;
                        if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
                        {
                            trip.PathRetries++;
                            if (trip.PathRetries >= 6)
                            {
                                // Close enough to the town's shop district: sell at this open shop's terms if within 350u, else return.
                                if (distToShop <= 350f)
                                {
                                    CompleteTradeAtDestination(world, town, state, slot, cold, trip, chosen.Terms, chosen.ShopName);
                                    return;
                                }
                                Log($"{town.Name}: trader {cold.Name} could not reach shop {chosen.ShopName} in {trip.DestinationName}, returning");
                                BeginTraderReturn(world, town, slot, cold, trip);
                                return;
                            }
                        }
                        var step = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                            ? UnstuckStep(pos, chosen.Pos, id, trip.PathRetries)
                            : chosen.Pos;
                        WalkTraderTo(world, slot, cold, step);
                        trip.LastWalkTick = world.Tick;
                    }
                    return;
                }

                if (totalShops > 0)
                {
                    // Shops exist in this town, but all are currently closed (e.g. night): wait in a nearby open bar until one opens.
                    trip.Stage = TraderStage.WaitingAtBar;
                    trip.WaitStartedAt = world.GameHours;
                    trip.WaitAnnounced = false;
                    trip.WaitBarBuilding = null;
                    trip.NextShopCheckTick = world.Tick + 300;
                    trip.PathRetries = 0;
                    trip.LastWalkTick = 0;
                    return;
                }

                // Fallback for settlements with no registered shop squads: complete trade at the town center.
                float distCentre = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                if (distCentre <= TraderArriveRadius || (cold.WalkEnd == WalkEnd.Finished && distCentre <= 600f))
                {
                    CompleteTradeAtDestination(world, town, state, slot, cold, trip, null, null);
                    return;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo && world.Tick - trip.LastWalkTick >= 150)
                {
                    WalkTraderTo(world, slot, cold, trip.DestinationPos);
                    trip.LastWalkTick = world.Tick;
                }
                break;

            case TraderStage.WaitingAtBar:
                if (IsTradeDestinationHostile(world, trip.DestinationId))
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    state.Tell(world.GameHours, $"{cold.Name} left {trip.DestinationName}: faction is hostile");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (!TraderStillCarriesCargo(world, cold, trip, state))
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (trip.WaitStartedAt <= 0) trip.WaitStartedAt = world.GameHours;
                if (world.GameHours - trip.WaitStartedAt >= 16.0)
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    state.Tell(world.GameHours, $"{cold.Name} left {trip.DestinationName}: shops stayed closed");
                    Log($"{town.Name}: trader {cold.Name} waited 16h in {trip.DestinationName} with no open shop, returning");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }

                if (world.Tick >= trip.NextShopCheckTick)
                {
                    trip.NextShopCheckTick = world.Tick + 300;
                    var (reopened, _) = EvaluateTownShops(world, trip, cold, state, pos);
                    if (reopened is not null)
                    {
                        trip.Stage = TraderStage.Shopping;
                        trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 8.0);
                        trip.TargetShopBuilding = null;
                        trip.PathRetries = 0;
                        trip.LastWalkTick = 0;
                        Log($"{town.Name}: trader {cold.Name}: shops opened in {trip.DestinationName}, heading to {reopened.Value.ShopName}");
                        return;
                    }
                }

                if (trip.WaitBarBuilding is null)
                {
                    var bar = FindOpenTownBar(world, trip.DestinationId, trip.DestinationPos, pos);
                    if (bar is { } foundBar)
                    {
                        trip.WaitBarBuilding = foundBar.BuildingId;
                        trip.WaitBarPos = foundBar.Pos;
                        if (!trip.WaitAnnounced)
                        {
                            trip.WaitAnnounced = true;
                            state.Tell(world.GameHours, $"{cold.Name} is waiting at the bar in {trip.DestinationName} for shops to open");
                            Log($"{town.Name}: trader {cold.Name} waiting at bar {foundBar.BuildingId} in {trip.DestinationName} for shops to open");
                        }
                        WalkTraderTo(world, slot, cold, foundBar.Pos);
                        trip.LastWalkTick = world.Tick;
                    }
                    else
                    {
                        trip.WaitBarBuilding = "";
                        trip.WaitBarPos = trip.DestinationPos;
                        if (!trip.WaitAnnounced)
                        {
                            trip.WaitAnnounced = true;
                            state.Tell(world.GameHours, $"{cold.Name} is waiting in {trip.DestinationName} for shops to open");
                            Log($"{town.Name}: trader {cold.Name} waiting outside in {trip.DestinationName} (no open bar) for shops to open");
                        }
                    }
                }
                else if (trip.WaitBarBuilding.Length > 0)
                {
                    float distBar = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.WaitBarPos.X, trip.WaitBarPos.Z));
                    if (distBar > 95f && table.Next[slot].Task != (byte)CharacterTask.GoTo && world.Tick - trip.LastWalkTick >= 150)
                    {
                        WalkTraderTo(world, slot, cold, trip.WaitBarPos);
                        trip.LastWalkTick = world.Tick;
                    }
                }
                break;

            case TraderStage.Returning:
                var home = Centre(town);
                float distHome = Vector2.Distance(new Vector2(pos.X, pos.Z), home);
                if (distHome <= MathF.Max(town.Radius, 180f) || (cold.WalkEnd == WalkEnd.Finished && distHome <= MathF.Max(town.Radius + 150f, 350f)))
                {
                    state.Tell(world.GameHours, $"{cold.Name} returned home from {trip.DestinationName}");
                    EmitTownEvent(world, FiefdomTownEventKind.CaravanReturned, state.Key, town.Name, actorLastingId: id, detail: trip.DestinationName);
                    Log($"{town.Name}: trader {cold.Name} returned from {trip.DestinationName}");
                    _traderTrips.Remove(id);
                    _traderCooldown[id] = world.GameHours + TraderCooldownHours;
                    if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                    return;
                }
                if (world.GameHours >= trip.ExpectedArrive || trip.PathRetries >= 10)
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
                    if (table.Next[slot].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(id)) return;
                    if (world.Tick - trip.LastWalkTick < 150) return;
                    if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished) trip.PathRetries++;
                    var homePoint = new Vector3(home.X, town.Position.Y, home.Y);
                    var nextHome = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                        ? UnstuckStep(pos, homePoint, id, trip.PathRetries)
                        : homePoint;
                    WalkTraderTo(world, slot, cold, nextHome);
                    trip.LastWalkTick = world.Tick;
                }
                break;
        }
    }

    static float ShopPriceMultiplier(Market? market, Trader? terms, ItemInstance item)
    {
        if (market is null || terms is not { } t) return 1.0f;
        float mult = market.CulturePrice(item.Record, t) * market.MarketFactor(t.Site, item.Record);
        return Math.Clamp(mult, 0.75f, 1.85f);
    }

    TownSite? FindDestinationSite(string destId)
    {
        foreach (var site in _data.Sites)
        {
            string id = !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : site.Town.Id;
            if (id == destId) return site;
        }
        return null;
    }

    /// <summary>
    /// Evaluates every non-hostile NPC shop in <paramref name="trip"/>'s destination town, checking whether its doors are unlocked/open and at
    /// least one shopkeeper is awake, and picks the open shop offering the highest total sell value for the trader's carried cargo.
    /// </summary>
    ((string BuildingId, string ShopName, Vector3 Pos, Trader Terms, long Score)? BestOpen, int TotalShops) EvaluateTownShops(
        World world, TraderTrip trip, CharacterCold cold, TownState state, Vector3 traderPos)
    {
        var site = FindDestinationSite(trip.DestinationId);
        int siteIndex = site?.Index ?? -1;
        var buildingPositions = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        if (site is not null)
        {
            foreach (var b in site.Buildings)
                if (!string.IsNullOrEmpty(b.InstanceId)) buildingPositions[b.InstanceId] = b.Position;
        }

        var market = TraderMarket(world);
        var table = world.Characters;
        int playerFaction = world.Player.Faction;
        int totalShops = 0;
        (string BuildingId, string ShopName, Vector3 Pos, Trader Terms, long Score)? best = null;
        float bestDistSq = float.MaxValue;

        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Shop is not { } shop) continue;
            if (squad.Faction < 0 || squad.Faction == playerFaction) continue;
            if (AggroSystem.IsEnemy(_data.Relations, playerFaction, squad.Faction)) continue;

            string bId = shop.Building ?? squad.HomeBuilding?.InstanceId ?? "";
            bool inTown = (siteIndex >= 0 && shop.Terms.Site == siteIndex)
                || (bId.Length > 0 && buildingPositions.ContainsKey(bId));

            Vector3 shopPos = trip.DestinationPos;
            bool hasPos = false;
            if (bId.Length > 0 && buildingPositions.TryGetValue(bId, out var bp))
            {
                shopPos = bp;
                hasPos = true;
            }
            else if (bId.Length > 0 && world.Buildings.Find(bId) is { } bs)
            {
                shopPos = bs.Position;
                hasPos = true;
                if (!inTown && Vector2.Distance(new(bs.Position.X, bs.Position.Z), new(trip.DestinationPos.X, trip.DestinationPos.Z)) <= 1200f)
                    inTown = true;
            }
            if (!inTown) continue;

            // Locate an awake shopkeeper if the squad's members are loaded.
            bool anyLoaded = false;
            bool anyAwake = false;
            foreach (var m in squad.Members)
            {
                if (!table.TryResolveNext(m, out int ms) || !table.Next[ms].Alive || table.Cold(ms) is not { Medical.Dead: false } mc) continue;
                anyLoaded = true;
                if (!mc.Medical.Incapacitated && !mc.IsImprisoned && table.Next[ms].Task != (byte)CharacterTask.Sleep)
                {
                    anyAwake = true;
                    if (!hasPos) { shopPos = table.Next[ms].Position; hasPos = true; }
                }
            }
            if (!hasPos) continue;

            totalShops++;

            bool doorsClosed = bId.Length > 0 && (world.Fixtures.IsShut(bId) || world.Fixtures.AllDoorsLocked(bId));
            bool open = !doorsClosed && (!anyLoaded || anyAwake);
            if (!open) continue;

            long score = EstimateCargoValueAtShop(market, shop.Terms, cold, trip, state, playerFaction)
                + EstimatePackAnimalCargoValueAtShop(world, market, shop.Terms, state, traderPos, playerFaction, cold.LastingId.Value);
            float d2 = Vector3.DistanceSquared(traderPos, shopPos);
            string shopName = !string.IsNullOrWhiteSpace(squad.Name) ? squad.Name : "shop";
            if (best is null || score > best.Value.Score
                || (score == best.Value.Score && d2 < bestDistSq)
                || (score == best.Value.Score && MathF.Abs(d2 - bestDistSq) < 1f && string.CompareOrdinal(bId, best.Value.BuildingId) < 0))
            {
                best = (bId, shopName, shopPos, shop.Terms, score);
                bestDistSq = d2;
            }
        }

        return (best, totalShops);
    }

    long EstimateCargoValueAtShop(Market market, Trader terms, CharacterCold cold, TraderTrip trip, TownState state, int playerFaction)
    {
        if (cold.Inventory is not { } inv) return 0;
        long total = 0;
        var manifestCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string rec in trip.Manifest) manifestCounts[rec] = manifestCounts.GetValueOrDefault(rec) + 1;

        void ScoreContainer(Inventory container, bool mainOnly, bool checkExtra)
        {
            Goods bagAllowed = state.TraderGoods & ~(Goods.Weapons | Goods.Armour);
            int keepFood = 2;
            int keepKit = 1;
            foreach (var item in container.Items)
            {
                if (mainOnly && item.Section != "main") continue;
                int qty = 0;
                if (manifestCounts.TryGetValue(item.Record, out int need) && need > 0)
                {
                    int mQty = Math.Min(need, item.Quantity);
                    manifestCounts[item.Record] = need - mQty;
                    qty += mQty;
                }
                int rem = item.Quantity - qty;
                if (rem > 0 && checkExtra && bagAllowed != Goods.None && PriceOf(item) >= TraderMinUnitValue && (KindOf(item) & bagAllowed) != 0)
                {
                    int extra = rem;
                    if (KindOf(item) == Goods.Food && keepFood > 0)
                    {
                        int save = Math.Min(keepFood, extra);
                        keepFood -= save;
                        extra -= save;
                    }
                    if (IsFirstAidKit(item) && keepKit > 0)
                    {
                        int save = Math.Min(keepKit, extra);
                        keepKit -= save;
                        extra -= save;
                    }
                    qty += extra;
                }
                if (qty <= 0) continue;
                long marketStack = market.StackPrice(item, sell: true, terms, playerFaction);
                long scaled = (long)Math.Round(PriceOf(item) * qty * ShopPriceMultiplier(market, terms, item));
                total += Math.Max(marketStack, scaled);
            }
        }

        if (inv.Backpack?.Contents is { } bag) ScoreContainer(bag, mainOnly: false, checkExtra: true);
        ScoreContainer(inv, mainOnly: true, checkExtra: false);
        return total;
    }

    /// <summary>
    /// Finds the nearest open bar (<c>Designation == 3</c>, unlocked and not shut) in the destination town so a trader arriving at night can wait
    /// inside until shops open.
    /// </summary>
    (string BuildingId, Vector3 Pos)? FindOpenTownBar(World world, string destId, Vector3 destPos, Vector3 traderPos)
    {
        const int DesignationBar = 3;
        var site = FindDestinationSite(destId);
        (string BuildingId, Vector3 Pos)? best = null;
        float bestD2 = float.MaxValue;

        if (site is not null)
        {
            foreach (var b in site.Buildings)
            {
                string id = b.InstanceId;
                if (string.IsNullOrEmpty(id)) continue;
                if (world.Fixtures.RecordOf(id)?.Designation != DesignationBar) continue;
                if (world.Fixtures.IsShut(id) || world.Fixtures.AllDoorsLocked(id)) continue;
                float d2 = Vector3.DistanceSquared(traderPos, b.Position);
                if (best is null || d2 < bestD2 || (MathF.Abs(d2 - bestD2) < 1f && string.CompareOrdinal(id, best.Value.BuildingId) < 0))
                {
                    best = (id, b.Position);
                    bestD2 = d2;
                }
            }
        }
        return best;
    }

    static void WalkTraderTo(World world, int slot, CharacterCold cold, Vector3 target)
    {
        int jobIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)TraderRow);
        if (jobIdx < 0) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)TraderRow, TaskSource.Job)
        {
            Job = jobIdx,
            Point = target,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    static void BeginTraderReturn(World world, PlayerTown town, int slot, CharacterCold cold, TraderTrip trip)
    {
        var home = Centre(town);
        var pos = world.Characters.Next[slot].Position;
        float returnDist = Vector2.Distance(new Vector2(pos.X, pos.Z), home);
        double returnHours = Math.Clamp(returnDist / 60.0, 36.0, 144.0);
        trip.Stage = TraderStage.Returning;
        trip.ExpectedArrive = world.GameHours + returnHours;
        trip.PathRetries = 0;
        trip.TargetShopBuilding = null;
        trip.WaitBarBuilding = null;
        trip.RelayAnimalId = 0;
        trip.LoadAnimalId = 0;
        trip.LoadAnimalHandingOff = false;
        trip.AnimalLoadBatch.Clear();
        var homePoint = new Vector3(home.X, town.Position.Y, home.Y);
        WalkTraderTo(world, slot, cold, homePoint);
        trip.LastWalkTick = world.Tick;
    }

    void CompleteTradeAtDestination(World world, PlayerTown town, TownState state, int slot, CharacterCold cold, TraderTrip trip, Trader? shopTerms, string? shopName)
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

        var market = shopTerms is not null ? TraderMarket(world) : null;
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
                    SellFromInventory(bag, mainOnly: false, wanted, bonusFactor, ref proceeds, ref soldUnits, market, shopTerms);
                SellFromInventory(inv, mainOnly: true, wanted, bonusFactor, ref proceeds, ref soldUnits, market, shopTerms);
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
                    float shopMult = ShopPriceMultiplier(market, shopTerms, item);
                    proceeds += (long)Math.Round(PriceOf(item) * sell * bonusFactor * shopMult);
                    soldUnits += sell;
                    if (sell >= item.Quantity) extraBag.Items.RemoveAt(i);
                    else item.Quantity -= sell;
                }
            }
        }

        trip.Manifest.Clear();
        trip.CargoUnits = 0;

        string where = !string.IsNullOrWhiteSpace(shopName) ? $"{shopName} in {trip.DestinationName}" : trip.DestinationName;
        if (proceeds > 0)
        {
            ulong tLid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
            if (tLid != 0)
            {
                if (FiefdomApi.DecisionHooks.Length > 0) proceeds = DecideCaravanProceeds(world, state.Key, tLid, proceeds);
                if (CrimeActive && proceeds >= 10 && CanLogCrime(tLid, CrimeKind.Skimming, world.GameHours)
                    && world.Squads.Find(cold.SquadId) is { OwnPurse: true } tsq)
                {
                    int risk = FiefdomApi.HasBehaviorProviders ? ExternalBehaviorOf(world, tLid, state.Key).CrimeRiskPercent : 100;
                    int chance = ScaledCrimeChance(AskCrimeChance(world, tLid, state.Key, CrimeKind.Skimming), risk);
                    ulong roll = Rng.Hash(world.Seed, tLid, RollPurpose, (ulong)world.Tick + 0x5C1AUL);
                    if (chance > 0 && Rng.Int(roll, 1000) < chance)
                    {
                        long skim = proceeds / 10;
                        proceeds -= skim;
                        tsq.Money += skim;
                        _lastCrimeAt[tLid] = world.GameHours;
                        ReportOrHideCrime(world, town, state, tLid, cold.Name, world.Characters.Next[slot].Position, CrimeKind.Skimming, skim);
                    }
                }
            }
            world.Player.Money += proceeds;
            RecordTraderProfit(state.Key, proceeds);
            trip.TripProceeds += proceeds;
            trip.TripSoldUnits += soldUnits;
            trip.LastShopWhere = where;
            Log($"{town.Name}: trader {cold.Name} sold batch of {soldUnits} units at {where} for {proceeds} cats");
        }

        // If a nearby pack animal still holds cargo (or a slower pack animal is catching up within 2500u), stay in Shopping to relay the next batch.
        var traderPos = world.Characters.Next[slot].Position;
        if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithCargo(world, state.Key, cold.LastingId.Value, traderPos, state.TraderGoods, trip.RelayedAnimals) is { } relayAnimal)
        {
            trip.Stage = TraderStage.Shopping;
            trip.PackCatchUpUntil = 0;
            trip.RelayAnimalId = relayAnimal.Id;
            trip.RelayDeadlineTick = world.Tick + 2700;
            trip.TargetShopBuilding = null;
            trip.PathRetries = 0;
            trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 4.0);
            WalkTraderTo(world, slot, cold, relayAnimal.Pos);
            trip.LastWalkTick = world.Tick;
            _dirty = true;
            return;
        }
        if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithCargo(world, state.Key, cold.LastingId.Value, traderPos, state.TraderGoods, trip.RelayedAnimals, 2500f) is not null)
        {
            trip.Stage = TraderStage.Shopping;
            trip.PackCatchUpUntil = world.GameHours + 1.5;
            trip.TargetShopBuilding = null;
            trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 4.0);
            _dirty = true;
            return;
        }

        if (trip.TripProceeds > 0)
            AnnounceTripProceeds(world, town, state, cold, trip);
        else
            state.Tell(world.GameHours, $"{cold.Name} arrived in {trip.DestinationName} with nothing left to sell");

        BeginTraderReturn(world, town, slot, cold, trip);
        _dirty = true;
    }

    void AnnounceTripProceeds(World world, PlayerTown town, TownState state, CharacterCold cold, TraderTrip trip)
    {
        if (trip.TripProceeds <= 0) return;
        string where = !string.IsNullOrWhiteSpace(trip.LastShopWhere) ? trip.LastShopWhere : trip.DestinationName;
        state.Tell(world.GameHours, $"{cold.Name} sold {trip.TripSoldUnits} goods at {where} for {trip.TripProceeds} cats");
        Log($"{town.Name}: trader {cold.Name} finished selling {trip.TripSoldUnits} total units at {where} for {trip.TripProceeds} cats");
        trip.TripProceeds = 0;
        trip.TripSoldUnits = 0;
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
