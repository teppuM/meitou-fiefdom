using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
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
    /// Hunger level below which a resident in a town with no Town Stock food may draw a meal stipend from the player's town money if their own
    /// purse(s) cannot cover a real meal.
    /// </summary>
    const float MealStipendHunger = 1.95f;

    /// <summary>
    /// Hunger level below which an on-shift resident still triggers local/NPC meal buying even when Town Stock reports food (emergency fallback).
    /// </summary>
    const float EmergencyMealBuyHunger = 1.85f;

    /// <summary>
    /// Minimum nutrition (item charges) considered a real meal rather than a tiny snack when choosing what to buy at a food shop.
    /// </summary>
    const float SubstantialMealCharges = 25f;

    /// <summary>
    /// Earliest and latest hours of the day an unloaded NPC town shop is treated as open while the player is away from the host settlement.
    /// </summary>
    const double UnloadedNpcShopOpenHour = 6.0, UnloadedNpcShopCloseHour = 23.0;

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
    void ClearLocalLifeRuntime()
    {
        _localSitRetry.Clear();
        _merchantFoodBreak.Clear();
    }

    internal bool HasNpcMealWalk(ulong id) => _npcMealWalks.ContainsKey(id);

    internal static long ComputeLocalMealBudget(long purse, bool allowFullPurse)
    {
        if (purse <= 0) return 0;
        long cap = allowFullPurse ? purse : Math.Min(purse, Math.Max(200L, purse * 3 / 4));
        return Math.Min(LocalMealMaxPrice, cap);
    }

    /// <summary>
    /// Computes the cooldown (in game hours) before a resident may buy another automatic meal, scaled to the nutrition bought so tiny snacks never
    /// lock a hungry resident out for hours while full meals space out naturally.
    /// </summary>
    internal static double ComputeMealCooldownHours(float boughtCharges, float hungerBeforeMeal)
    {
        double hours = Math.Clamp(boughtCharges / 25.0, 0.5, 2.5);
        if (hungerBeforeMeal < 1.90f) hours = Math.Min(hours, 0.5);
        return hours;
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
                if (!InTown(world, pos, town)) continue;

                // 2a. Circular meal purchase at open staffed town Food counters (or open NPC town shops in City Properties) when awake, hungry, and carrying no food.
                bool robot = IsRobot(cold);
                bool sleepingOrHeld = table.Next[slot].Task == (byte)CharacterTask.Sleep
                    || cold.InSomething == HeldState.Bed
                    || InLentSquad(cold)
                    || OnErrand(id)
                    || PlayerOrders.Holds(world, slot);
                bool wantsMeal = !robot && !mustered && !sleepingOrHeld && medical.Fed <= 0 && medical.Hunger < LocalMealBuyHunger
                    && CountEdibleFoodUnitsAnywhere(cold, inv) == 0
                    && (!_localMealCooldown.TryGetValue(id, out double nextMealAt) || now >= nextMealAt)
                    && BandCanStart(
                        CurrentPriorityBand(world, key, id, c, slot, cold, ignoreBand: ResidentPriorityBand.SurvivalAndRecovery),
                        ResidentPriorityBand.SurvivalAndRecovery);
                if (wantsMeal)
                {
                    bool offShift = !AtWorkBySchedule(world, id, key);
                    bool stockHasFood = hasStockFood ??= TownStockHasEdibleFood(world, town.Number);
                    if (offShift || !stockHasFood || medical.Hunger < EmergencyMealBuyHunger)
                    {
                        bool allowFullPurse = !stockHasFood || medical.Hunger < EmergencyMealBuyHunger;
                        bool allowStipend = !stockHasFood && medical.Hunger < MealStipendHunger;
                        foodShops ??= OpenStaffedFoodShops(world, town);
                        if (foodShops.Count > 0
                            && TryBuyLocalMeal(world, town, state, id, slot, cold, inv, foodShops, cutPercent, allowFullPurse, allowStipend,
                                out float boughtCharges))
                        {
                            _localMealCooldown[id] = now + ComputeMealCooldownHours(boughtCharges, medical.Hunger);
                            continue;
                        }
                        if (isCity)
                        {
                            npcFoodShops ??= OpenNpcCityFoodShops(world, town);
                            if (npcFoodShops.Count > 0
                                && TryStartOrCompleteNpcCityMeal(world, town, state, id, c, slot, cold, inv, pos, npcFoodShops,
                                    allowFullPurse, allowStipend))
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

    bool TownStockHasEdibleFoodFor(World world, int townNumber, CharacterCold cold)
    {
        foreach (var (m, site) in GetWorldIndex(world).ForTown(townNumber).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Closed || m.Storage is not { } stock) continue;
            if (!IsTownStock(world, site) || IsArmory(site)) continue;
            foreach (var it in stock.Items)
                if (IsEdibleFoodFor(cold, it)) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether hungry merchant <paramref name="cold"/> can actually acquire an edible meal right now (from Town Stock, their own food counter,
    /// another staffed town food shop, or an open host-city NPC shop they can currently afford), so <c>StepMerchants</c> only pulls them off
    /// <see cref="MerchantRow"/> when food is genuinely obtainable instead of oscillating off-counter when local buying is unavailable.
    /// </summary>
    bool CanMerchantAcquireFoodNow(World world, PlayerTown town, TownState state, ulong lid, CharacterCold cold, Inventory inv, double now)
    {
        if (TownStockHasEdibleFoodFor(world, town.Number, cold))
            return true;
        if (!state.LocalResidentLife)
            return false;
        if (_localMealCooldown.TryGetValue(lid, out double nextMeal) && now < nextMeal)
            return false;

        bool allowStipend = cold.Medical is { Hunger: < MealStipendHunger };
        var (personalBudget, stipendBudget, primarySquad, _) = ResolveMealBudgets(world, state.Key, lid, cold, allowFullPurse: true, allowStipend);
        long maxBudget = Math.Max(personalBudget, stipendBudget);

        foreach (var (_, merchantSquad, stock) in OpenStaffedFoodShops(world, town))
        {
            bool ownShop = primarySquad is not null && merchantSquad.Id == primarySquad.Id;
            foreach (var it in stock.Items)
            {
                if (!IsEdibleFoodFor(cold, it)) continue;
                if (ownShop || (maxBudget > 0 && PriceOf(it) <= maxBudget))
                    return true;
            }
        }

        if (maxBudget > 0 && IsCityProperty(town))
        {
            foreach (var sh in OpenNpcCityFoodShops(world, town))
            {
                if (sh.Squad.Shop is { } shop && PickBestAffordableNpcMeal(world, shop, town.Owner, cold, inv, maxBudget) is not null)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="item"/> is cooked/ordinary edible food (never raw crops/meat, foul/rotten food, or corpse items).
    /// </summary>
    internal static bool IsEdibleMealItem(ItemInstance item)
    {
        if (item.ItemFunction != FeedSystem.FoodFunction || item.Death || item.Charges <= 0f || item.Quantity <= 0) return false;
        string name = item.Name ?? "";
        if (name.Contains("Foul ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Rotten ", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>
    /// Whether <paramref name="cold"/> can actually eat <paramref name="item"/> under <see cref="FeedSystem"/>'s diet rules: ordinary food
    /// (<see cref="FeedSystem.FoodFunction"/>), or raw food (<see cref="FeedSystem.RawFoodFunction"/>) only when <paramref name="cold"/>'s race
    /// explicitly lists it in <c>SpecialFood</c> (so humans never buy or hoard inedible raw crops like Wheat Stalks or Raw Meat).
    /// </summary>
    internal static bool IsEdibleFoodFor(CharacterCold cold, ItemInstance item)
    {
        if (item.Death || item.Charges <= 0f || item.Quantity <= 0) return false;
        if (item.ItemFunction == FeedSystem.FoodFunction)
        {
            string name = item.Name ?? "";
            return !name.Contains("Foul ", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("Rotten ", StringComparison.OrdinalIgnoreCase);
        }
        if (item.ItemFunction == FeedSystem.RawFoodFunction)
            return cold.Race?.SpecialFood.Contains(item.Record) == true;
        return false;
    }

    /// <summary>
    /// Counts carried food units in <paramref name="inv"/> (main grid and worn backpack) that <paramref name="cold"/> can actually eat.
    /// </summary>
    internal static int CountEdibleFoodUnitsAnywhere(CharacterCold cold, Inventory inv)
    {
        int total = 0;
        foreach (var (_, i) in CarriedItems(inv))
            if (IsEdibleFoodFor(cold, i)) total += i.Quantity;
        return total;
    }

    /// <summary>
    /// Whether <paramref name="inv"/> holds any food item <paramref name="cold"/> can actually eat.
    /// </summary>
    internal static bool HasEdibleFoodAnywhere(CharacterCold cold, Inventory inv)
    {
        foreach (var i in inv.Items)
            if (IsEdibleFoodFor(cold, i)) return true;
        if (inv.Backpack?.Contents is { } bag)
            foreach (var i in bag.Items)
                if (IsEdibleFoodFor(cold, i)) return true;
        return false;
    }

    /// <summary>
    /// Returns the merchant's own household squad when they are currently standing in a dedicated shop squad, so hungry shopkeepers can draw on
    /// their own household savings before requesting a town meal stipend.
    /// </summary>
    Squad? MerchantHomePurseSquad(World world, ulong lid, Squad? currentSquad)
    {
        if (currentSquad is null || !currentSquad.ModTags.TryGetValue(ModId, out string? tag)
            || !tag.StartsWith(ShopTag, StringComparison.Ordinal))
            return null;
        if (!_residents.TryGetValue(lid, out var res) || res.Home.Length == 0) return null;
        Squad? best = null;
        foreach (var sq in HomeSquadsOf(world, res.Home))
        {
            if (sq.Dead || !sq.OwnPurse || sq.Id == currentSquad.Id || IsLentSquad(sq.Id)) continue;
            if (best is null || sq.Money > best.Money) best = sq;
        }
        return best;
    }

    /// <summary>
    /// Computes the buyer's personal meal budget (own squad purse plus household purse for on-shift merchants) and, when
    /// <paramref name="allowStipend"/> is true (town has no Town Stock food and resident is genuinely hungry), the expanded total budget backed by
    /// the player's town money.
    /// </summary>
    (long PersonalBudget, long StipendBudget, Squad? PrimarySquad, Squad? HomeSquad) ResolveMealBudgets(
        World world, string townKey, ulong lid, CharacterCold cold, bool allowFullPurse, bool allowStipend)
    {
        var primary = world.Squads.Find(cold.SquadId) is { OwnPurse: true } sq ? sq : null;
        var home = MerchantHomePurseSquad(world, lid, primary);
        long personalPurse = (primary is { Money: > 0 } ? primary.Money : 0L)
            + (home is { Money: > 0 } ? home.Money : 0L);
        long personalBudget = ComputeLocalMealBudget(personalPurse, allowFullPurse);
        long stipendBudget = personalBudget;
        if (allowStipend)
        {
            long townPool = Math.Max(0L, TownMoney(world, townKey));
            stipendBudget = Math.Min(LocalMealMaxPrice, personalPurse + townPool);
        }
        return (personalBudget, stipendBudget, primary, home);
    }

    /// <summary>
    /// Pays <paramref name="price"/> using the resident's own squad purse first, then their household purse (for merchants), and finally (only when
    /// <paramref name="allowStipend"/> is true) covering any remaining shortfall from the player's town money. Returns false without charging
    /// anything if total available funds are insufficient.
    /// </summary>
    bool TrySpendMealFunds(World world, string townKey, Squad? primary, Squad? home, long price, bool allowStipend,
        out long fromPrimary, out long fromHome, out long fromStipend)
    {
        fromPrimary = 0;
        fromHome = 0;
        fromStipend = 0;
        if (price <= 0) return true;

        long availPrimary = primary is { Money: > 0 } ? primary.Money : 0L;
        long availHome = home is { Money: > 0 } ? home.Money : 0L;
        long needFromPrimary = Math.Min(availPrimary, price);
        long rem = price - needFromPrimary;
        long needFromHome = Math.Min(availHome, rem);
        rem -= needFromHome;

        if (rem > 0)
        {
            if (!allowStipend || !TrySpendTownMoney(world, townKey, rem))
                return false;
            fromStipend = rem;
        }

        if (needFromPrimary > 0 && primary is not null) primary.Money -= needFromPrimary;
        if (needFromHome > 0 && home is not null) home.Money -= needFromHome;
        fromPrimary = needFromPrimary;
        fromHome = needFromHome;
        return true;
    }

    /// <summary>
    /// Scores an edible meal candidate so residents prefer real meals (25+ nutrition) with strong nutrition-per-cat value rather than blowing their
    /// cooldown on tiny 10-nutrition snacks or overspending on luxury rations.
    /// </summary>
    static bool IsBetterMealChoice(ItemInstance cand, long candPrice, bool candFits,
        ItemInstance? best, long bestPrice, bool bestFits, float wantNutrition)
    {
        if (best is null) return true;

        bool candSubstantial = cand.Charges >= SubstantialMealCharges;
        bool bestSubstantial = best.Charges >= SubstantialMealCharges;
        if (candSubstantial != bestSubstantial) return candSubstantial;

        if (candFits != bestFits) return candFits;

        float candUseful = MathF.Min(cand.Charges, wantNutrition);
        float bestUseful = MathF.Min(best.Charges, wantNutrition);
        float candVal = candUseful / MathF.Max(1f, candPrice);
        float bestVal = bestUseful / MathF.Max(1f, bestPrice);

        // Prefer meals that actually satisfy hunger well when nutrition-per-cat is comparable; otherwise maximize nutrition per cat.
        float candScore = candUseful * 0.5f + candVal * 120f;
        float bestScore = bestUseful * 0.5f + bestVal * 120f;
        if (MathF.Abs(candScore - bestScore) > 0.05f) return candScore > bestScore;

        if (MathF.Abs(cand.Charges - best.Charges) > 0.5f) return cand.Charges > best.Charges;
        if (candPrice != bestPrice) return candPrice < bestPrice;
        return StringComparer.Ordinal.Compare(cand.Record, best.Record) < 0;
    }

    /// <summary>
    /// Delivers a purchased meal into <paramref name="inv"/> (main grid or worn backpack), or feeds the resident directly on the spot when their
    /// inventory and backpack are completely full so full-pocket workers never starve.
    /// </summary>
    static bool DeliverOrEatPurchasedMeal(World world, int slot, CharacterCold cold, Inventory inv, Inventory sourceStock, ItemInstance item,
        out float deliveredCharges, out bool ateDirectly)
    {
        deliveredCharges = item.Charges;
        ateDirectly = false;
        var priorMark = item.Mark;
        item.Mark = StolenMark.None;

        var sample = item.Quantity == 1 ? item : item.WithQuantity(1);
        if (HasMealRoom(inv, sample))
        {
            int moved = MoveIntoCarrier(sourceStock, item, 1, inv);
            if (moved > 0)
            {
                if (item.Quantity > 0 && sourceStock.Items.Contains(item))
                    item.Mark = priorMark;
                return true;
            }
        }

        // Full-inventory fallback: eat directly on the spot (mirroring FeedSystem.EatFromStore) so farmers carrying crops still stay fed.
        if (cold.Medical is { Dead: false } med && med.Fed <= 0 && item.Charges > 0f)
        {
            float bite = MathF.Min(item.Charges, MathF.Min(MathF.Max(1f, (MedicalState.MaxHunger - med.Hunger) * 100f), FeedSystem.BiteSize));
            if (bite > 0f)
            {
                deliveredCharges = bite;
                if (item.Quantity > 1)
                {
                    item.Quantity -= 1;
                    item.Mark = priorMark;
                }
                else
                    sourceStock.Remove(item);
                med.Fed = bite * 0.01f;
                var at = world.Characters.Next[slot].Position;
                world.EmitSound(SoundKind.Eat, slot, at);
                ateDirectly = true;
                return true;
            }
        }

        item.Mark = priorMark;
        return false;
    }

    bool TryBuyLocalMeal(World world, PlayerTown town, TownState state, ulong lid, int slot, CharacterCold cold, Inventory inv,
        List<(BuildSite Site, Squad Squad, Inventory Stock)> foodShops, int cutPercent, bool allowFullPurse, bool allowStipend,
        out float boughtCharges)
    {
        boughtCharges = 0f;
        var (personalBudget, stipendBudget, primarySquad, homeSquad) = ResolveMealBudgets(world, state.Key, lid, cold, allowFullPurse, allowStipend);
        float hunger = cold.Medical?.Hunger ?? LocalMealBuyHunger;
        float wantNutrition = Math.Clamp((2.9f - hunger) * 100f, 35f, 100f);

        (BuildSite Site, Squad Merchant, Inventory Stock, ItemInstance Item, long Price, bool Fits)? PickFrom(long limit, bool includeOwnShop)
        {
            BuildSite? chosenSite = null;
            Squad? chosenMerchant = null;
            Inventory? chosenStock = null;
            ItemInstance? chosenItem = null;
            long chosenPrice = long.MaxValue;
            bool chosenFits = false;

            foreach (var (site, merchantSquad, stock) in foodShops)
            {
                bool ownShop = primarySquad is not null && merchantSquad.Id == primarySquad.Id;
                if (ownShop && !includeOwnShop) continue;
                foreach (var it in stock.Items)
                {
                    if (!IsEdibleFoodFor(cold, it)) continue;
                    long price = ownShop ? 0L : PriceOf(it);
                    if (!ownShop && (price <= 0 || price > limit)) continue;
                    var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                    bool fits = HasMealRoom(inv, sample);
                    if (IsBetterMealChoice(it, price, fits, chosenItem, chosenPrice, chosenFits, wantNutrition))
                    {
                        chosenSite = site;
                        chosenMerchant = merchantSquad;
                        chosenStock = stock;
                        chosenItem = it;
                        chosenPrice = price;
                        chosenFits = fits;
                    }
                }
            }

            return chosenItem is not null && chosenSite is not null && chosenMerchant is not null && chosenStock is not null
                ? (chosenSite, chosenMerchant, chosenStock, chosenItem, chosenPrice, chosenFits)
                : null;
        }

        // 1. Spend personal purse(s) first on another food shop.
        var picked = personalBudget > 0 ? PickFrom(personalBudget, includeOwnShop: false) : null;
        // 2. If personal purse cannot afford a substantial meal (or any meal) and stipend is allowed, widen to stipend budget.
        bool usedStipendBudget = false;
        if ((picked is null || picked.Value.Item.Charges < SubstantialMealCharges) && allowStipend && stipendBudget > personalBudget)
        {
            var wider = PickFrom(stipendBudget, includeOwnShop: false);
            if (wider is not null && (picked is null || wider.Value.Item.Charges >= SubstantialMealCharges))
            {
                picked = wider;
                usedStipendBudget = true;
            }
        }
        // 3. Food shopkeeper eating from their own counter when no other local food shop could serve them.
        if (picked is null)
            picked = PickFrom(0, includeOwnShop: true);

        if (picked is not { } choice)
            return false;

        bool isOwnShop = primarySquad is not null && choice.Merchant.Id == primarySquad.Id;
        string chosenName = choice.Item.Name;

        long fromPrimary = 0, fromHome = 0, fromStipend = 0;
        if (!isOwnShop && !TrySpendMealFunds(world, state.Key, primarySquad, homeSquad, choice.Price, usedStipendBudget,
                out fromPrimary, out fromHome, out fromStipend))
            return false;

        if (!DeliverOrEatPurchasedMeal(world, slot, cold, inv, choice.Stock, choice.Item, out boughtCharges, out bool ateDirectly))
        {
            // Refund each exact funding source if delivery failed.
            if (!isOwnShop)
            {
                if (primarySquad is not null && fromPrimary > 0) primarySquad.Money += fromPrimary;
                if (homeSquad is not null && fromHome > 0) homeSquad.Money += fromHome;
                if (fromStipend > 0) AddTownMoney(world, town, fromStipend);
            }
            return false;
        }

        if (isOwnShop)
        {
            Log($"{town.Name}: shopkeeper {cold.Name} took {chosenName} from own food counter {choice.Site.Id}{(ateDirectly ? " and ate on the spot" : "")}");
        }
        else
        {
            long cut = choice.Price * cutPercent / 100;
            AddTownMoney(world, town, cut);
            choice.Merchant.Money += choice.Price - cut;
            RecordPlayerCut(state.Key, cut);
            ReportSale(world, state.Key, town.Name, choice.Site.Id, cold, chosenName, choice.Price);
            long fromPurse = fromPrimary + fromHome;
            string payNote = fromStipend > 0 ? $" ({fromPurse}c purse, {fromStipend}c meal stipend)" : "";
            Log($"{town.Name}: {cold.Name} bought {chosenName} from local food shop {choice.Site.Id} for {choice.Price}c{payNote}{(ateDirectly ? " (ate on spot)" : "")}");
        }
        _dirty = true;
        return true;
    }

    static bool HasMealRoom(Inventory inv, ItemInstance sample) =>
        inv.HasRoomIn(Carried, sample)
        || (inv.Backpack?.Contents is { } bag && sample.Contents is null && bag.HasRoomIn("backpack_content", sample));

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
        out Vector3 shopPos, out bool inCity, out bool shopkeeperLoaded)
    {
        shopPos = default;
        inCity = false;
        shopkeeperLoaded = false;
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
        }

        inCity = (citySiteIndex >= 0 && shop.Terms.Site == citySiteIndex)
            || (buildingId.Length > 0 && townBuildings is not null && townBuildings.ContainsKey(buildingId));

        bool hasPos = false;
        if (buildingId.Length > 0 && townBuildings is not null && townBuildings.TryGetValue(buildingId, out var bInfo))
        {
            shopPos = bInfo.Pos;
            hasPos = true;
        }
        else if (buildingId.Length > 0 && townBuildings is null && citySiteIndex >= 0 && citySiteIndex < _data.Sites.Count)
        {
            var siteBuildings = _data.Sites[citySiteIndex].Buildings;
            for (int bi = 0; bi < siteBuildings.Count; bi++)
            {
                var tbEntry = siteBuildings[bi];
                if (tbEntry.Key != buildingId && tbEntry.InstanceId != buildingId) continue;
                if (world.Fixtures.IsDestroyed(tbEntry)) return false;
                shopPos = tbEntry.Position;
                hasPos = true;
                inCity = true;
                break;
            }
        }
        if (!hasPos && buildingId.Length > 0 && world.Buildings.Find(buildingId) is { } bs)
        {
            shopPos = bs.Position;
            hasPos = true;
            if (!inCity && Vector2.DistanceSquared(new(bs.Position.X, bs.Position.Z), townCentre) <= maxRangeSq)
                inCity = true;
        }
        if (!hasPos && squad.HomeBuilding is { } hb)
        {
            if (world.Fixtures.IsDestroyed(hb)) return false;
            shopPos = hb.Position;
            hasPos = true;
            if (!inCity && Vector2.DistanceSquared(new(hb.Position.X, hb.Position.Z), townCentre) <= maxRangeSq)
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
        shopkeeperLoaded = anyLoaded;
        if (!hasPos) return false;

        if (anyLoaded)
        {
            if (!anyAwake) return false;
            if (buildingId.Length > 0 && (world.Fixtures.IsShut(buildingId) || world.Fixtures.AllDoorsLocked(buildingId)))
                return false;
            return true;
        }

        // When the player leaves a City Property unattended, host NPC shopkeeper platoons unload while FixtureRegistry stays registered.
        // Allow unloaded intact shops to serve hungry residents during normal open shopping hours instead of starving the town off-screen.
        double hod = ((world.GameHours % 24.0) + 24.0) % 24.0;
        return hod >= UnloadedNpcShopOpenHour && hod < UnloadedNpcShopCloseHour;
    }

    /// <summary>
    /// Open, non-hostile NPC town shops inside the host settlement of City Property <paramref name="town"/> that currently stock food items.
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
                    out var pos, out bool inCity, out _) || !inCity)
                continue;

            CollectNpcShopInventories(world, shop, shopGrids);
            bool hasMeal = false;
            foreach (var grid in shopGrids)
            {
                foreach (var it in grid.Items)
                    if (!it.Death && it.Charges > 0f && it.Quantity > 0
                        && (it.ItemFunction == FeedSystem.FoodFunction || it.ItemFunction == FeedSystem.RawFoodFunction)
                        && !(it.Name ?? "").Contains("Foul ", StringComparison.OrdinalIgnoreCase)
                        && !(it.Name ?? "").Contains("Rotten ", StringComparison.OrdinalIgnoreCase))
                    { hasMeal = true; break; }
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

    (Inventory Stock, ItemInstance Item, long Price, bool Fits)? PickBestAffordableNpcMeal(World world, Meitou.Simulation.Trading.Shop shop,
        int buyerFaction, CharacterCold cold, Inventory buyerInv, long limit)
    {
        var grids = new List<Inventory>(4);
        CollectNpcShopInventories(world, shop, grids);
        Inventory? bestStock = null;
        ItemInstance? bestItem = null;
        long bestPrice = long.MaxValue;
        bool bestFits = false;
        float hunger = cold.Medical?.Hunger ?? LocalMealBuyHunger;
        float wantNutrition = Math.Clamp((2.9f - hunger) * 100f, 35f, 100f);

        foreach (var shopStock in grids)
        {
            foreach (var it in shopStock.Items)
            {
                if (!IsEdibleFoodFor(cold, it)) continue;
                long price = NpcShopBuyPrice(world, it, shop.Terms, buyerFaction);
                if (price <= 0 || price > limit) continue;
                var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                bool fits = HasMealRoom(buyerInv, sample);
                if (IsBetterMealChoice(it, price, fits, bestItem, bestPrice, bestFits, wantNutrition))
                {
                    bestStock = shopStock;
                    bestItem = it;
                    bestPrice = price;
                    bestFits = fits;
                }
            }
        }
        return bestStock is not null && bestItem is not null ? (bestStock, bestItem, bestPrice, bestFits) : null;
    }

    bool TryStartOrCompleteNpcCityMeal(World world, PlayerTown town, TownState state, ulong lid, CharacterId c, int slot,
        CharacterCold cold, Inventory inv, Vector3 pos,
        List<(Squad Squad, string BuildingId, string ShopName, Vector3 Pos, Meitou.Simulation.Trading.Trader Terms)> shops,
        bool allowFullPurse, bool allowStipend, int excludeShopSquadId = -1)
    {
        var (personalBudget, stipendBudget, _, _) = ResolveMealBudgets(world, state.Key, lid, cold, allowFullPurse, allowStipend);
        long searchBudget = Math.Max(personalBudget, stipendBudget);
        if (searchBudget <= 0) return false;

        int PickShopIndex(long limit, bool requireSubstantial)
        {
            int idx = -1;
            float bestD2 = float.MaxValue;
            for (int i = 0; i < shops.Count; i++)
            {
                var sh = shops[i];
                if (sh.Squad.Id == excludeShopSquadId || sh.Squad.Shop is not { } shop) continue;
                if (PickBestAffordableNpcMeal(world, shop, town.Owner, cold, inv, limit) is not { } meal) continue;
                if (requireSubstantial && meal.Item.Charges < SubstantialMealCharges) continue;
                float d2 = Vector2.DistanceSquared(new(pos.X, pos.Z), new(sh.Pos.X, sh.Pos.Z));
                if (idx < 0 || d2 < bestD2 - 1f)
                {
                    idx = i;
                    bestD2 = d2;
                }
            }
            return idx;
        }

        // Prefer a real meal (25+ nutrition) affordable from personal purse first, then stipend-backed real meal, then any edible snack.
        int bestIdx = personalBudget > 0 ? PickShopIndex(personalBudget, requireSubstantial: true) : -1;
        if (bestIdx < 0 && allowStipend && stipendBudget > personalBudget)
            bestIdx = PickShopIndex(stipendBudget, requireSubstantial: true);
        if (bestIdx < 0 && personalBudget > 0)
            bestIdx = PickShopIndex(personalBudget, requireSubstantial: false);
        if (bestIdx < 0 && allowStipend && stipendBudget > personalBudget)
            bestIdx = PickShopIndex(stipendBudget, requireSubstantial: false);
        if (bestIdx < 0) return false;

        var chosen = shops[bestIdx];
        float bestD2 = Vector2.DistanceSquared(new(pos.X, pos.Z), new(chosen.Pos.X, chosen.Pos.Z));
        if (bestD2 <= NpcMealArriveDist * NpcMealArriveDist)
            return CompleteNpcCityMealPurchase(world, town, state, lid, slot, cold, inv, chosen.Squad, chosen.ShopName, allowFullPurse, allowStipend);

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
        long shownPurse = world.Squads.Find(cold.SquadId) is { OwnPurse: true } bs ? bs.Money : 0L;
        Log($"{town.Name}: {cold.Name} heading to {chosen.ShopName} to buy food (purse {shownPurse}c)");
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

            if (med.Fed > 0 || med.Hunger >= LocalMealBuyHunger || CountEdibleFoodUnitsAnywhere(cold, inv) > 0)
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

            var shopSquad = world.Squads.Find(walk.ShopSquadId);
            int siteIndex = CitySiteIndexOf(world, town.Number);
            var townCentre = Centre(town);
            float maxRangeSq = (town.Radius + 250f) * (town.Radius + 250f);
            bool shopkeeperLoaded = false;
            bool shopOpen = shopSquad is not null
                && IsNpcFoodShopOpen(world, shopSquad, walk.ShopBuildingId, town.Owner, siteIndex,
                    townBuildings: null, townCentre, maxRangeSq, out _, out _, out shopkeeperLoaded);
            bool unloadedOffscreenFallback = !shopkeeperLoaded && shopOpen && (timedOut || cold.PathFailed) && InTown(world, pos, town);

            if (arrived || unloadedOffscreenFallback)
            {
                _npcMealWalks.Remove(lid);
                ClearNpcMealMoveOrder(world, slot, cold);
                bool stockHasFood = TownStockHasEdibleFood(world, town.Number);
                bool allowStipend = !stockHasFood && med.Hunger < MealStipendHunger;
                bool bought = shopOpen && shopSquad is not null
                    && CompleteNpcCityMealPurchase(world, town, TownOf(walk.TownKey), lid, slot, cold, inv, shopSquad,
                        walk.ShopName, walk.AllowFullPurse || !stockHasFood, allowStipend);
                if (!bought)
                {
                    // Another resident may have bought the last item while walking: immediately check other open NPC shops before cooling down.
                    var altShops = OpenNpcCityFoodShops(world, town);
                    if (altShops.Count == 0
                        || !TryStartOrCompleteNpcCityMeal(world, town, TownOf(walk.TownKey), lid, c, slot, cold, inv, pos, altShops,
                            walk.AllowFullPurse || !stockHasFood, allowStipend, excludeShopSquadId: walk.ShopSquadId))
                    {
                        _localMealCooldown[lid] = now + 0.25;
                    }
                }
                continue;
            }

            if (timedOut || cold.PathFailed)
            {
                CancelNpcMealWalk(world, lid);
                _localMealCooldown[lid] = now + 0.5;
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
        Squad shopSquad, string shopName, bool allowFullPurse, bool allowStipend)
    {
        if (shopSquad.Shop is not { } shop) return false;
        var (personalBudget, stipendBudget, primarySquad, homeSquad) = ResolveMealBudgets(world, state.Key, lid, cold, allowFullPurse, allowStipend);

        // Prefer spending personal purse(s) first on a real meal; only tap stipend if personal funds cannot afford a real meal.
        var picked = personalBudget > 0 ? PickBestAffordableNpcMeal(world, shop, town.Owner, cold, inv, personalBudget) : null;
        bool useStipend = false;
        if ((picked is null || picked.Value.Item.Charges < SubstantialMealCharges) && allowStipend && stipendBudget > personalBudget)
        {
            var wider = PickBestAffordableNpcMeal(world, shop, town.Owner, cold, inv, stipendBudget);
            if (wider is not null && (picked is null || wider.Value.Item.Charges >= SubstantialMealCharges))
            {
                picked = wider;
                useStipend = true;
            }
        }
        if (picked is not { } choice) return false;

        string itemName = choice.Item.Name;
        float hungerBefore = cold.Medical?.Hunger ?? LocalMealBuyHunger;
        if (!TrySpendMealFunds(world, state.Key, primarySquad, homeSquad, choice.Price, useStipend,
                out long fromPrimary, out long fromHome, out long fromStipend))
            return false;

        if (!DeliverOrEatPurchasedMeal(world, slot, cold, inv, choice.Stock, choice.Item, out float boughtCharges, out bool ateDirectly))
        {
            if (primarySquad is not null && fromPrimary > 0) primarySquad.Money += fromPrimary;
            if (homeSquad is not null && fromHome > 0) homeSquad.Money += fromHome;
            if (fromStipend > 0) AddTownMoney(world, town, fromStipend);
            return false;
        }

        shopSquad.Money += choice.Price;
        _localMealCooldown[lid] = world.GameHours + ComputeMealCooldownHours(boughtCharges, hungerBefore);
        DecisionSystem.Request(world, slot);
        long purseNow = primarySquad?.Money ?? 0L;
        long fromPurse = fromPrimary + fromHome;
        string payNote = fromStipend > 0
            ? $" ({fromPurse}c purse, {fromStipend}c meal stipend)"
            : $" (purse now {purseNow}c)";
        Log($"{town.Name}: {cold.Name} bought {itemName} from {shopName} for {choice.Price}c{payNote}{(ateDirectly ? " (ate on spot)" : "")}");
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
