using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Turns a town's built-in circular economy and off-shift evening public seating on or off.
/// </summary>
public sealed record SetLocalResidentLife(int Town, bool On) : SimCommand, IPausedCommand;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Hunger level below which an organic resident with a squad purse buys a meal from a staffed town food shop.
    /// </summary>
    const float LocalMealBuyHunger = 2.35f;

    /// <summary>
    /// Maximum price (in cats) a resident will spend on a single meal from a local shop counter or NPC town shop.
    /// </summary>
    const long LocalMealMaxPrice = 1200;

    /// <summary>
    /// Distance and timeout bounds for a City Property resident walking to an open NPC town shop to buy food with their own wages.
    /// </summary>
    const float NpcMealArriveDist = 140f, NpcMealSoftArriveDist = 260f;
    const long NpcMealWalkTimeoutTicks = 2400;

    sealed class NpcMealWalk
    {
        public string TownKey = "";
        public int ShopSquadId;
        public string ShopBuildingId = "";
        public string ShopName = "";
        public Vector3 ShopPos;
        public long StartedTick;
        public long LastWalkTick;
        public bool AllowFullPurse;
    }

    /// <summary>
    /// Active walk errands for hungry City Property residents heading to an open NPC town shop to buy a meal (persisted in format 47 and hashed so
    /// save/reload and multiplayer join-in-progress stay in lockstep).
    /// </summary>
    readonly SortedDictionary<ulong, NpcMealWalk> _npcMealWalks = [];

    /// <summary>
    /// Minimum game hours between automatic local food shop purchases for the same resident.
    /// </summary>
    const double LocalMealCooldownHours = 4.0;

    /// <summary>
    /// Evening social hours during which off-shift, fed residents may gather on public seats in bars, inns, and plazas.
    /// </summary>
    const double EveningGatherFrom = 18.0, EveningGatherUntil = 23.0;

    /// <summary>
    /// Earliest game hour each resident may buy another automatic local meal (by lasting id; persisted in format 43 so reloads and multiplayer
    /// join-in-progress clients stay in lockstep).
    /// </summary>
    readonly SortedDictionary<ulong, double> _localMealCooldown = [];

    /// <summary>
    /// Earliest world tick each resident may retry an evening public seat after a failed attempt (by lasting id; not saved).
    /// </summary>
    readonly Dictionary<ulong, long> _localSitRetry = [];

    /// <summary>
    /// Clears transient runtime tracking for local resident life (never clears persisted <see cref="_localMealCooldown"/> or <see cref="_npcMealWalks"/>).
    /// </summary>
    void ClearLocalLifeRuntime() => _localSitRetry.Clear();

    internal bool HasNpcMealWalk(ulong id) => _npcMealWalks.ContainsKey(id);

    internal static long ComputeLocalMealBudget(long purse, bool allowFullPurse)
    {
        if (purse <= 0) return 0;
        long cap = allowFullPurse ? purse : Math.Min(purse, Math.Max(200L, purse * 3 / 4));
        return Math.Min(LocalMealMaxPrice, cap);
    }

    void CancelNpcMealWalk(World world, ulong id)
    {
        if (!_npcMealWalks.Remove(id)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Next[slot].Alive
            && world.Characters.Cold(slot) is { } cold)
        {
            ClearNpcMealMoveOrder(world, slot, cold);
        }
    }

    void CancelNpcMealWalksForTown(World world, string townKey)
    {
        if (_npcMealWalks.Count == 0) return;
        var ids = _npcMealWalks.Where(p => p.Value.TownKey == townKey).Select(p => p.Key).OrderBy(static k => k).ToList();
        foreach (ulong id in ids) CancelNpcMealWalk(world, id);
    }

    static void ClearNpcMealMoveOrder(World world, int slot, CharacterCold cold)
    {
        bool hadMove = cold.OrderQueue.Front is { Row: TaskType.MoveCusOrdered };
        if (hadMove) cold.OrderQueue.Clear();
        if (hadMove && cold.Running is { Row: TaskType.MoveCusOrdered, Source: TaskSource.Order })
        {
            TaskStart.End(world, slot, TaskEnd.Stopped);
            DecisionSystem.Request(world, slot);
        }
    }

    /// <summary>
    /// Clears persisted local-life state before reading a save.
    /// </summary>
    void ClearLocalLifeState()
    {
        _localMealCooldown.Clear();
        _npcMealWalks.Clear();
    }

    void WriteLocalLife(BinaryWriter w)
    {
        w.Write(_localMealCooldown.Count);
        foreach (var (id, until) in _localMealCooldown)
        {
            w.Write(id);
            w.Write(until);
        }
        w.Write(_npcMealWalks.Count);
        foreach (var (id, walk) in _npcMealWalks)
        {
            w.Write(id);
            w.Write(walk.TownKey);
            w.Write(walk.ShopSquadId);
            w.Write(walk.ShopBuildingId);
            w.Write(walk.ShopName);
            w.Write(walk.ShopPos.X);
            w.Write(walk.ShopPos.Y);
            w.Write(walk.ShopPos.Z);
            w.Write(walk.StartedTick);
            w.Write(walk.LastWalkTick);
            w.Write(walk.AllowFullPurse);
        }
    }

    void ReadLocalLife(BinaryReader r, int version)
    {
        _localMealCooldown.Clear();
        _npcMealWalks.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            double until = r.ReadDouble();
            if (!double.IsNaN(until) && !double.IsInfinity(until))
                _localMealCooldown[id] = until;
        }
        if (version >= 47)
        {
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                ulong id = r.ReadUInt64();
                var walk = new NpcMealWalk
                {
                    TownKey = r.ReadString(),
                    ShopSquadId = r.ReadInt32(),
                    ShopBuildingId = r.ReadString(),
                    ShopName = r.ReadString(),
                    ShopPos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
                    StartedTick = r.ReadInt64(),
                    LastWalkTick = r.ReadInt64(),
                    AllowFullPurse = r.ReadBoolean(),
                };
                if (float.IsFinite(walk.ShopPos.X) && float.IsFinite(walk.ShopPos.Y) && float.IsFinite(walk.ShopPos.Z))
                    _npcMealWalks[id] = walk;
            }
        }
    }

    void HashLocalLife(ref StateHasher h)
    {
        h.Add(_localMealCooldown.Count + 4300);
        foreach (var (id, until) in _localMealCooldown)
        {
            h.Add(id);
            h.Add((long)(until * 100));
        }
        h.Add(_npcMealWalks.Count + 4700);
        foreach (var (id, walk) in _npcMealWalks)
        {
            h.Add(id);
            h.Add(Rng.StableHash(walk.TownKey));
            h.Add(walk.ShopSquadId);
            h.Add(Rng.StableHash(walk.ShopBuildingId));
            h.Add(walk.StartedTick);
            h.Add(walk.LastWalkTick);
            h.Add(walk.AllowFullPurse ? 1 : 0);
        }
    }

    /// <summary>
    /// Pure deterministic settlement tier label derived from resident count, active staffed shops, and an open inn.
    /// </summary>
    public static string ComputeSettlementTier(int residents, int staffedShops, bool hasInn)
    {
        if ((residents >= 16 && staffedShops >= 3 && hasInn) || (residents >= 20 && staffedShops >= 2))
            return "Trade Hub";
        if (residents >= 8 && staffedShops >= 1)
            return "Town";
        if (residents >= 3)
            return "Village";
        return "Hamlet";
    }

    /// <summary>
    /// Modest visitor draw bonus granted to larger settlements that already host an open shop or inn.
    /// </summary>
    public static double SettlementTierVisitorBonus(string tier) => tier switch
    {
        "Trade Hub" => 1.0,
        "Town" => 0.5,
        _ => 0.0,
    };

    /// <summary>
    /// Whether <paramref name="gameHours"/> falls within off-shift evening public gathering hours (18:00 to 23:00).
    /// </summary>
    public static bool IsEveningSocialHour(double gameHours)
    {
        double hod = ((gameHours % 24.0) + 24.0) % 24.0;
        return hod >= EveningGatherFrom && hod < EveningGatherUntil;
    }

    /// <summary>
    /// Computes the current settlement tier for <paramref name="town"/>.
    /// </summary>
    string SettlementTierOf(World world, PlayerTown town, string key)
    {
        int staffedShops = 0;
        foreach (var (_, _, stock) in ActiveMerchantShops(world, town))
            if (stock.Items.Count > 0) staffedShops++;
        return SettlementTierOfCounts(key, staffedShops, HasOpenInn(world, town));
    }

    /// <summary>
    /// Computes the current settlement tier using already-counted <paramref name="stockedShops"/> and <paramref name="hasInn"/>.
    /// </summary>
    string SettlementTierOfCounts(string key, int stockedShops, bool hasInn)
    {
        int residents = 0;
        foreach (var r in _residents.Values)
            if (r.Town == key) residents++;
        return ComputeSettlementTier(residents, stockedShops, hasInn);
    }

    void ApplySetLocalResidentLife(World world, SetLocalResidentLife command)
    {
        if (FindTownByNumber(world, command.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key)
            return;
        var state = TownOf(key);
        if (state.LocalResidentLife == command.On) return;
        state.LocalResidentLife = command.On;
        if (!command.On) CancelNpcMealWalksForTown(world, key);
        state.Tell(world.GameHours, $"{ActorPrefix(world, command)}local resident life {(command.On ? "enabled" : "disabled")}");
        _dirty = true;
    }

    /// <summary>
    /// Runs Fiefdom's general circular town life (strictly no personal wants): hungry organic residents with purse coin buy meals at open
    /// staffed town food counters, and off-shift fed residents gather on public seats during evening social hours, yielding immediately to
    /// external errands, shifts, musters, combat, hunger, and medical care.
    /// </summary>
    void StepLocalResidentLife(World world)
    {
        if (_residents.Count == 0 || world.Tick % 60 != 0) return;

        var table = world.Characters;
        double now = world.GameHours;
        bool evening = IsEveningSocialHour(now);

        StepNpcMealWalks(world, table, now);

        // Periodically prune expired or departed resident entries so persisted and transient maps stay compact.
        if (world.Tick % 600 == 0)
        {
            if (_localMealCooldown.Count > 0)
                foreach (var key in _localMealCooldown.Where(p => p.Value <= now || !_residents.ContainsKey(p.Key)).Select(p => p.Key).ToList())
                    _localMealCooldown.Remove(key);
            if (_localSitRetry.Count > 0)
                foreach (var key in _localSitRetry.Where(p => p.Value <= world.Tick || !_residents.ContainsKey(p.Key)).Select(p => p.Key).ToList())
                    _localSitRetry.Remove(key);
        }

        // 1. Stand up any evening social sitter who should now yield (disabled toggle, town off, invalid seat, path failed, shift start, outside
        // evening hours, muster, or higher band).
        foreach (var (id, r) in _residents)
        {
            if (OnErrand(id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Running.Row: (TaskType)VisitorSitRow } cold) continue;

            var sitTown = FindTown(world, r.Town);
            var state = TownOf(r.Town);
            bool seatInvalid = cold.Running.Site is { Length: > 0 } curSeat
                && (_cosmeticPosts.Contains(curSeat)
                    || world.Buildings.Find(curSeat) is not { Complete: true, Destroyed: false } curSite
                    || (curSite.Parent is not null
                        ? FindParentSiteOrShell(world, curSite) is not { Complete: true, Destroyed: false, Ruined: false, Public: true }
                        : !curSite.Public));
            bool hungry = !IsRobot(cold) && cold.Medical is { } m && m.Fed <= 0 && m.Hunger < LocalMealBuyHunger;
            bool shouldYield = sitTown is null
                || !IsFiefdom(world, sitTown)
                || !state.LocalResidentLife
                || !evening
                || seatInvalid
                || cold.PathFailed
                || _mustered.ContainsKey(r.Town)
                || AtWorkBySchedule(world, id, r.Town)
                || hungry
                || !BandCanStart(
                    CurrentPriorityBand(world, r.Town, id, c, slot, cold, allowYieldRoutineForCleanup: false,
                        ignoreBand: ResidentPriorityBand.LocalLifeAndErrands),
                    ResidentPriorityBand.LocalLifeAndErrands);

            if (shouldYield)
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }

        // 2. Per-town circular food purchases and evening public seating.
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
        foreach (var (town, state) in LiveTowns(world))
        {
            if (!state.LocalResidentLife) continue;

            string key = state.Key;
            bool isCity = IsCityProperty(town);
            bool mustered = _mustered.ContainsKey(key);
            List<(BuildSite Site, Squad Squad, Inventory Stock)>? foodShops = null;
            List<(Squad Squad, string BuildingId, string ShopName, Vector3 Pos, Meitou.Simulation.Trading.Trader Terms)>? npcFoodShops = null;
            bool? hasStockFood = null;
            List<(BuildSite Site, bool Indoors)>? publicSeats = null;
            int openSeatsLeft = 0;

            foreach (var (id, r) in _residents)
            {
                if (r.Town != key) continue;
                if (_npcMealWalks.ContainsKey(id)) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false } medical, Inventory: { } inv } cold) continue;
                if (cold.Faction != town.Owner || cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0 || !cold.CarriedBy.IsNone) continue;
                var pos = table.Next[slot].Position;
                if (!InTown(pos, town)) continue;

                // 2a. Circular meal purchase at open staffed town Food counters (or open NPC town shops in City Properties) when awake, hungry, and carrying no food.
                bool robot = IsRobot(cold);
                bool sleepingOrHeld = table.Next[slot].Task == (byte)CharacterTask.Sleep
                    || cold.InSomething == HeldState.Bed
                    || InLentSquad(cold)
                    || OnErrand(id)
                    || PlayerOrders.Holds(world, slot);
                bool wantsMeal = !robot && !mustered && !sleepingOrHeld && medical.Fed <= 0 && medical.Hunger < LocalMealBuyHunger
                    && CountFoodUnitsAnywhere(inv) == 0
                    && (!_localMealCooldown.TryGetValue(id, out double nextMealAt) || now >= nextMealAt)
                    && BandCanStart(
                        CurrentPriorityBand(world, key, id, c, slot, cold, ignoreBand: ResidentPriorityBand.SurvivalAndRecovery),
                        ResidentPriorityBand.SurvivalAndRecovery);
                if (wantsMeal)
                {
                    bool offShift = !AtWorkBySchedule(world, id, key);
                    bool stockHasFood = hasStockFood ??= TownStockHasEdibleFood(world, town.Number);
                    if (offShift || !stockHasFood)
                    {
                        bool allowFullPurse = !stockHasFood;
                        foodShops ??= OpenStaffedFoodShops(world, town);
                        if (foodShops.Count > 0 && TryBuyLocalMeal(world, town, state, id, cold, inv, foodShops, cutPercent, allowFullPurse))
                        {
                            _localMealCooldown[id] = now + LocalMealCooldownHours;
                            continue;
                        }
                        if (isCity)
                        {
                            npcFoodShops ??= OpenNpcCityFoodShops(world, town);
                            if (npcFoodShops.Count > 0
                                && TryStartOrCompleteNpcCityMeal(world, town, state, id, c, slot, cold, inv, pos, npcFoodShops, allowFullPurse))
                            {
                                continue;
                            }
                        }
                    }
                }

                // 2b. Evening public seating (18:00 to 23:00) for off-shift, fed, healthy residents.
                if (!evening || mustered || _production is null) continue;
                if (OnErrand(id) || AtWorkBySchedule(world, id, key)) continue;
                if (!robot && medical.Fed <= 0 && medical.Hunger < LocalMealBuyHunger) continue;
                if (cold.Running is { Row: (TaskType)VisitorSitRow }) continue;
                if (_localSitRetry.TryGetValue(id, out long retryTick) && retryTick > world.Tick) continue;
                if (!CanRunIdleLife(world, key, id, c, slot, cold, town)) continue;

                if (publicSeats is null)
                {
                    publicSeats = PublicSeats(world, town);
                    openSeatsLeft = CountCurrentlyFreeSeats(world, slot, publicSeats);
                }
                if (publicSeats.Count == 0) continue;
                // Keep at least one public seat free when multiple seats exist so arriving visitors still find a place to sit.
                if (publicSeats.Count > 1 && openSeatsLeft <= 1) continue;

                BuildSite? best = PickBestPublicSeat(world, slot, pos, publicSeats);
                if (best is null)
                {
                    _localSitRetry[id] = world.Tick + 600;
                    continue;
                }
                if (_production.SitOn(world, slot, best.Id, (TaskType)VisitorSitRow, TaskSource.Goal) == SeatAnswer.Seated)
                {
                    openSeatsLeft = Math.Max(0, openSeatsLeft - 1);
                }
                else
                {
                    _localSitRetry[id] = world.Tick + 600;
                }
            }
        }
    }

    List<(BuildSite Site, Squad Squad, Inventory Stock)> OpenStaffedFoodShops(World world, PlayerTown town)
    {
        var shops = new List<(BuildSite Site, Squad Squad, Inventory Stock)>();
        foreach (var entry in ActiveMerchantShops(world, town))
        {
            if (entry.Stock.Items.Count == 0) continue;
            if ((SellsAt(entry.Site.Id) & Goods.Food) == 0) continue;
            shops.Add(entry);
        }
        shops.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Site.Id, b.Site.Id));
        return shops;
    }

    bool TownStockHasEdibleFood(World world, int townNumber)
    {
        foreach (var (m, site) in GetWorldIndex(world).ForTown(townNumber).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Closed || m.Storage is not { } stock) continue;
            if (!IsTownStock(world, site) || IsArmory(site)) continue;
            foreach (var it in stock.Items)
                if (IsEdibleMealItem(it)) return true;
        }
        return false;
    }

    static bool IsEdibleMealItem(ItemInstance item)
    {
        if (!item.IsFood || item.Death || item.Charges <= 0f || item.Quantity <= 0) return false;
        string name = item.Name ?? "";
        if (name.Contains("Foul ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Rotten ", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    bool TryBuyLocalMeal(World world, PlayerTown town, TownState state, ulong lid, CharacterCold cold, Inventory inv,
        List<(BuildSite Site, Squad Squad, Inventory Stock)> foodShops, int cutPercent, bool allowFullPurse = false)
    {
        if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true, Money: > 0 } buyerSquad)
            return false;
        long limit = ComputeLocalMealBudget(buyerSquad.Money, allowFullPurse);
        if (limit <= 0) return false;

        BuildSite? chosenSite = null;
        Squad? chosenMerchant = null;
        Inventory? chosenStock = null;
        ItemInstance? chosenItem = null;
        long chosenPrice = long.MaxValue;

        foreach (var (site, merchantSquad, stock) in foodShops)
        {
            if (merchantSquad.Id == buyerSquad.Id) continue;
            foreach (var it in stock.Items)
            {
                if (!IsEdibleMealItem(it)) continue;
                long price = PriceOf(it);
                if (price <= 0 || price > limit) continue;
                var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                if (!HasMealRoom(inv, sample)) continue;
                if (chosenItem is null || price < chosenPrice
                    || (price == chosenPrice && StringComparer.Ordinal.Compare(it.Record, chosenItem.Record) < 0))
                {
                    chosenSite = site;
                    chosenMerchant = merchantSquad;
                    chosenStock = stock;
                    chosenItem = it;
                    chosenPrice = price;
                }
            }
        }

        if (chosenItem is null || chosenSite is null || chosenMerchant is null || chosenStock is null)
            return false;

        string chosenName = chosenItem.Name;
        var priorMark = chosenItem.Mark;
        chosenItem.Mark = StolenMark.None;
        if (ItemMoves.Move(chosenStock, chosenItem, 1, inv, null) <= 0)
        {
            chosenItem.Mark = priorMark;
            return false;
        }
        if (chosenItem.Quantity > 0 && chosenStock.Items.Contains(chosenItem))
            chosenItem.Mark = priorMark;

        buyerSquad.Money -= chosenPrice;
        long cut = chosenPrice * cutPercent / 100;
        AddTownMoney(world, town, cut);
        chosenMerchant.Money += chosenPrice - cut;
        RecordPlayerCut(state.Key, cut);
        ReportSale(world, state.Key, town.Name, chosenSite.Id, cold, chosenName, chosenPrice);
        Log($"{town.Name}: {cold.Name} bought {chosenName} from local food shop {chosenSite.Id} for {chosenPrice}c");
        _dirty = true;
        return true;
    }

    static bool HasMealRoom(Inventory inv, ItemInstance sample) => inv.HasRoomFor(sample);

    /// <summary>
    /// Collects the backing stock inventories of an NPC <paramref name="shop"/>: building-backed town shops store their goods in
    /// <c>shop.Containers</c> (registered fixture containers in <c>world.Fixtures</c>), while virtual shops store goods directly in <c>shop.Stock</c>.
    /// </summary>
    static void CollectNpcShopInventories(World world, Meitou.Simulation.Trading.Shop shop, List<Inventory> target)
    {
        target.Clear();
        if (shop.Building is not null && shop.Containers.Count > 0)
        {
            foreach (string cid in shop.Containers)
                if (world.Fixtures.Find(cid) is { Contents: { Items.Count: > 0 } grid })
                    target.Add(grid);
        }
        if (target.Count == 0 && shop.Stock.Items.Count > 0)
            target.Add(shop.Stock);
    }

    bool IsNpcFoodShopOpen(World world, Squad squad, string buildingId, int buyerFaction, int citySiteIndex,
        Dictionary<string, (Vector3 Pos, bool Destroyed)>? townBuildings, Vector2 townCentre, float maxRangeSq,
        out Vector3 shopPos, out bool inCity)
    {
        shopPos = default;
        inCity = false;
        if (squad.Dead || squad.Shop is not { } shop) return false;
        if (squad.Members.Count == 0) return false;
        if (squad.Faction < 0 || IsHumanFaction(world, squad.Faction)) return false;
        if (IsLiveEnemy(buyerFaction, squad.Faction)) return false;
        if (_aggro is not null && (_aggro.Relations.IsHostile(buyerFaction, squad.Faction) || _aggro.Relations.AtWar(buyerFaction, squad.Faction)))
            return false;

        if (buildingId.Length > 0)
        {
            if (townBuildings is not null && townBuildings.TryGetValue(buildingId, out var tb) && tb.Destroyed)
                return false;
            if (world.Buildings.Find(buildingId) is { Destroyed: true })
                return false;
            if (world.Fixtures.IsShut(buildingId) || world.Fixtures.AllDoorsLocked(buildingId))
                return false;
        }

        inCity = (citySiteIndex >= 0 && shop.Terms.Site == citySiteIndex)
            || (buildingId.Length > 0 && townBuildings is not null && townBuildings.ContainsKey(buildingId));

        bool hasPos = false;
        if (buildingId.Length > 0 && townBuildings is not null && townBuildings.TryGetValue(buildingId, out var bInfo))
        {
            shopPos = bInfo.Pos;
            hasPos = true;
        }
        else if (buildingId.Length > 0 && world.Buildings.Find(buildingId) is { } bs)
        {
            shopPos = bs.Position;
            hasPos = true;
            if (!inCity && Vector2.DistanceSquared(new(bs.Position.X, bs.Position.Z), townCentre) <= maxRangeSq)
                inCity = true;
        }

        var table = world.Characters;
        bool anyLoaded = false;
        bool anyAwake = false;
        foreach (var m in squad.Members)
        {
            if (!table.TryResolveNext(m, out int ms)) continue;
            anyLoaded = true;
            if (!table.Next[ms].Alive || table.Cold(ms) is not { Medical.Dead: false } mc) continue;
            if (!mc.Medical.Incapacitated && !mc.IsImprisoned && table.Next[ms].Task != (byte)CharacterTask.Sleep)
            {
                anyAwake = true;
                var mp = table.Next[ms].Position;
                if (!hasPos || Vector2.DistanceSquared(new(mp.X, mp.Z), new(shopPos.X, shopPos.Z)) <= 220f * 220f)
                {
                    shopPos = mp;
                    hasPos = true;
                }
                if (!inCity && Vector2.DistanceSquared(new(mp.X, mp.Z), townCentre) <= maxRangeSq)
                    inCity = true;
            }
        }
        bool siteRegistered = citySiteIndex >= 0 && world.Fixtures.IsRegistered(citySiteIndex);
        if (!hasPos) return false;
        if ((anyLoaded || siteRegistered) && !anyAwake) return false;
        return true;
    }

    /// <summary>
    /// Open, non-hostile NPC town shops inside the host settlement of City Property <paramref name="town"/> that currently stock edible meals.
    /// Sorted deterministically by building id and squad id.
    /// </summary>
    internal List<(Squad Squad, string BuildingId, string ShopName, Vector3 Pos, Meitou.Simulation.Trading.Trader Terms)> OpenNpcCityFoodShops(
        World world, PlayerTown town)
    {
        var result = new List<(Squad Squad, string BuildingId, string ShopName, Vector3 Pos, Meitou.Simulation.Trading.Trader Terms)>();
        if (!IsCityProperty(town)) return result;

        int siteIndex = CitySiteIndexOf(world, town.Number);
        var townSite = siteIndex >= 0 && siteIndex < _data.Sites.Count ? _data.Sites[siteIndex] : null;
        var buildingInfo = new Dictionary<string, (Vector3 Pos, bool Destroyed)>(StringComparer.Ordinal);
        if (townSite is not null)
        {
            foreach (var b in townSite.Buildings)
            {
                bool destroyed = world.Fixtures.IsDestroyed(b);
                if (!string.IsNullOrEmpty(b.Key)) buildingInfo[b.Key] = (b.Position, destroyed);
                if (!string.IsNullOrEmpty(b.InstanceId)) buildingInfo.TryAdd(b.InstanceId, (b.Position, destroyed));
            }
        }

        var townCentre = Centre(town);
        float maxRangeSq = (town.Radius + 250f) * (town.Radius + 250f);

        var shopGrids = new List<Inventory>(4);
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Shop is not { } shop) continue;
            string bId = shop.Building ?? squad.HomeBuilding?.Key ?? squad.HomeBuilding?.InstanceId ?? "";
            if (!IsNpcFoodShopOpen(world, squad, bId, town.Owner, siteIndex, buildingInfo, townCentre, maxRangeSq,
                    out var pos, out bool inCity) || !inCity)
                continue;

            CollectNpcShopInventories(world, shop, shopGrids);
            bool hasMeal = false;
            foreach (var grid in shopGrids)
            {
                foreach (var it in grid.Items)
                    if (IsEdibleMealItem(it)) { hasMeal = true; break; }
                if (hasMeal) break;
            }
            if (!hasMeal) continue;

            string shopName = !string.IsNullOrWhiteSpace(squad.Name) ? squad.Name : "town shop";
            result.Add((squad, bId, shopName, pos, shop.Terms));
        }

        result.Sort(static (a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.BuildingId, b.BuildingId);
            return cmp != 0 ? cmp : a.Squad.Id.CompareTo(b.Squad.Id);
        });
        return result;
    }

    long NpcShopBuyPrice(World world, ItemInstance item, Meitou.Simulation.Trading.Trader terms, int buyerFaction)
    {
        int p = TraderMarket(world).UnitPrice(item, sell: false, terms, buyerFaction);
        return p > 0 ? p : PriceOf(item);
    }

    (Inventory Stock, ItemInstance Item, long Price)? PickCheapestAffordableMeal(World world, Meitou.Simulation.Trading.Shop shop,
        int buyerFaction, Inventory buyerInv, long limit)
    {
        var grids = new List<Inventory>(4);
        CollectNpcShopInventories(world, shop, grids);
        Inventory? bestStock = null;
        ItemInstance? bestItem = null;
        long bestPrice = long.MaxValue;
        foreach (var shopStock in grids)
        {
            foreach (var it in shopStock.Items)
            {
                if (!IsEdibleMealItem(it)) continue;
                long price = NpcShopBuyPrice(world, it, shop.Terms, buyerFaction);
                if (price <= 0 || price > limit) continue;
                var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                if (!HasMealRoom(buyerInv, sample)) continue;
                if (bestItem is null || price < bestPrice
                    || (price == bestPrice && StringComparer.Ordinal.Compare(it.Record, bestItem.Record) < 0))
                {
                    bestStock = shopStock;
                    bestItem = it;
                    bestPrice = price;
                }
            }
        }
        return bestStock is not null && bestItem is not null ? (bestStock, bestItem, bestPrice) : null;
    }

    bool TryStartOrCompleteNpcCityMeal(World world, PlayerTown town, TownState state, ulong lid, CharacterId c, int slot,
        CharacterCold cold, Inventory inv, Vector3 pos,
        List<(Squad Squad, string BuildingId, string ShopName, Vector3 Pos, Meitou.Simulation.Trading.Trader Terms)> shops,
        bool allowFullPurse)
    {
        if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true, Money: > 0 } buyerSquad)
            return false;
        long limit = ComputeLocalMealBudget(buyerSquad.Money, allowFullPurse);
        if (limit <= 0) return false;

        int bestIdx = -1;
        float bestD2 = float.MaxValue;
        for (int i = 0; i < shops.Count; i++)
        {
            var sh = shops[i];
            if (sh.Squad.Shop is not { } shop) continue;
            if (PickCheapestAffordableMeal(world, shop, town.Owner, inv, limit) is null) continue;
            float d2 = Vector2.DistanceSquared(new(pos.X, pos.Z), new(sh.Pos.X, sh.Pos.Z));
            if (bestIdx < 0 || d2 < bestD2 - 1f)
            {
                bestIdx = i;
                bestD2 = d2;
            }
        }
        if (bestIdx < 0) return false;

        var chosen = shops[bestIdx];
        if (bestD2 <= NpcMealArriveDist * NpcMealArriveDist)
            return CompleteNpcCityMealPurchase(world, town, state, lid, slot, cold, inv, buyerSquad, chosen.Squad, chosen.ShopName, allowFullPurse);

        if (world.GiveOrder(c, TaskType.MoveCusOrdered, point: chosen.Pos).Verdict != OrderVerdict.Run)
        {
            if (cold.OrderQueue.Front is { Row: TaskType.MoveCusOrdered }) cold.OrderQueue.Clear();
            return false;
        }
        _npcMealWalks[lid] = new NpcMealWalk
        {
            TownKey = state.Key,
            ShopSquadId = chosen.Squad.Id,
            ShopBuildingId = chosen.BuildingId,
            ShopName = chosen.ShopName,
            ShopPos = chosen.Pos,
            StartedTick = world.Tick,
            LastWalkTick = world.Tick,
            AllowFullPurse = allowFullPurse,
        };
        Log($"{town.Name}: {cold.Name} heading to {chosen.ShopName} to buy food (purse {buyerSquad.Money}c)");
        return true;
    }

    void StepNpcMealWalks(World world, CharacterTable table, double now)
    {
        if (_npcMealWalks.Count == 0) return;

        var ids = _npcMealWalks.Keys.OrderBy(static k => k).ToList();
        foreach (ulong lid in ids)
        {
            if (!_npcMealWalks.TryGetValue(lid, out var walk)) continue;
            if (!_residents.TryGetValue(lid, out var res) || res.Town != walk.TownKey
                || FindTown(world, walk.TownKey) is not { } town || !IsCityProperty(town) || !IsFiefdom(world, town)
                || !TownOf(walk.TownKey).LocalResidentLife)
            {
                CancelNpcMealWalk(world, lid);
                continue;
            }

            var c = world.LastingIds.Find(new LastingId(lid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false } med, Inventory: { } inv } cold
                || cold.Faction != town.Owner || cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0
                || !cold.CarriedBy.IsNone || table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.InSomething == HeldState.Bed
                || _mustered.ContainsKey(walk.TownKey) || InLentSquad(cold) || OnErrand(lid)
                || !BandCanStart(
                    CurrentPriorityBand(world, walk.TownKey, lid, c, slot, cold, ignoreBand: ResidentPriorityBand.SurvivalAndRecovery),
                    ResidentPriorityBand.SurvivalAndRecovery))
            {
                CancelNpcMealWalk(world, lid);
                continue;
            }

            if (med.Fed > 0 || med.Hunger >= LocalMealBuyHunger || CountFoodUnitsAnywhere(inv) > 0)
            {
                CancelNpcMealWalk(world, lid);
                continue;
            }

            var pos = table.Next[slot].Position;
            float dist = Vector2.Distance(new(pos.X, pos.Z), new(walk.ShopPos.X, walk.ShopPos.Z));
            bool timedOut = world.Tick - walk.StartedTick >= NpcMealWalkTimeoutTicks;
            bool arrived = dist <= NpcMealArriveDist
                || ((cold.WalkEnd == WalkEnd.Finished || cold.PathFailed) && dist <= NpcMealSoftArriveDist)
                || (timedOut && dist <= 320f);

            if (arrived)
            {
                _npcMealWalks.Remove(lid);
                ClearNpcMealMoveOrder(world, slot, cold);
                var buyerSquad = world.Squads.Find(cold.SquadId);
                var shopSquad = world.Squads.Find(walk.ShopSquadId);
                int siteIndex = CitySiteIndexOf(world, town.Number);
                var townCentre = Centre(town);
                float maxRangeSq = (town.Radius + 250f) * (town.Radius + 250f);
                bool shopOpen = shopSquad is not null
                    && IsNpcFoodShopOpen(world, shopSquad, walk.ShopBuildingId, town.Owner, siteIndex,
                        townBuildings: null, townCentre, maxRangeSq, out _, out _);
                if (buyerSquad is { OwnPurse: true, Money: > 0 } && shopOpen && shopSquad is not null)
                {
                    if (!CompleteNpcCityMealPurchase(world, town, TownOf(walk.TownKey), lid, slot, cold, inv, buyerSquad, shopSquad,
                            walk.ShopName, walk.AllowFullPurse))
                        _localMealCooldown[lid] = now + 0.5;
                }
                else
                {
                    _localMealCooldown[lid] = now + 0.5;
                }
                continue;
            }

            if (timedOut || cold.PathFailed)
            {
                CancelNpcMealWalk(world, lid);
                _localMealCooldown[lid] = now + 1.0;
                continue;
            }

            if (table.Next[slot].Task != (byte)CharacterTask.GoTo && world.Tick - walk.LastWalkTick >= 180)
            {
                walk.LastWalkTick = world.Tick;
                world.GiveOrder(c, TaskType.MoveCusOrdered, point: walk.ShopPos);
            }
        }
    }

    bool CompleteNpcCityMealPurchase(World world, PlayerTown town, TownState state, ulong lid, int slot, CharacterCold cold, Inventory inv,
        Squad buyerSquad, Squad shopSquad, string shopName, bool allowFullPurse)
    {
        if (shopSquad.Shop is not { } shop) return false;
        long limit = ComputeLocalMealBudget(buyerSquad.Money, allowFullPurse);
        if (limit <= 0) return false;
        if (PickCheapestAffordableMeal(world, shop, town.Owner, inv, limit) is not { } picked)
            return false;

        string itemName = picked.Item.Name;
        var priorMark = picked.Item.Mark;
        picked.Item.Mark = StolenMark.None;
        int moved = ItemMoves.Move(picked.Stock, picked.Item, 1, inv, null);
        if (moved <= 0)
        {
            picked.Item.Mark = priorMark;
            return false;
        }
        if (picked.Item.Quantity > 0 && picked.Stock.Items.Contains(picked.Item))
            picked.Item.Mark = priorMark;

        buyerSquad.Money -= picked.Price;
        shopSquad.Money += picked.Price;
        _localMealCooldown[lid] = world.GameHours + LocalMealCooldownHours;
        DecisionSystem.Request(world, slot);
        Log($"{town.Name}: {cold.Name} bought {itemName} from {shopName} for {picked.Price}c (purse now {buyerSquad.Money}c)");
        _dirty = true;
        return true;
    }

    int CountCurrentlyFreeSeats(World world, int probeSlot, List<(BuildSite Site, bool Indoors)> seats)
    {
        if (_production is null) return 0;
        int free = 0;
        foreach (var (site, _) in seats)
            if (_production.CanSit(world, probeSlot, site.Id) == SeatAnswer.Seated) free++;
        return free;
    }

    BuildSite? PickBestPublicSeat(World world, int slot, Vector3 pos, List<(BuildSite Site, bool Indoors)> seats)
    {
        if (_production is null) return null;
        BuildSite? best = null;
        bool bestIndoors = false;
        float bestD2 = float.MaxValue;
        foreach (var (site, indoors) in seats)
        {
            if (best is not null && bestIndoors && !indoors) continue;
            float d2 = Vector3.DistanceSquared(pos, site.Position);
            if (best is not null && indoors == bestIndoors)
            {
                if (d2 > bestD2) continue;
                if (d2 == bestD2 && StringComparer.Ordinal.Compare(site.Id, best.Id) >= 0) continue;
            }
            if (_production.CanSit(world, slot, site.Id) != SeatAnswer.Seated) continue;
            best = site;
            bestIndoors = indoors;
            bestD2 = d2;
        }
        return best;
    }
}
