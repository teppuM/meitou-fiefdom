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
    /// Maximum price (in cats) a resident will spend on a single meal from a local shop counter.
    /// </summary>
    const long LocalMealMaxPrice = 600;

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
    /// Clears transient runtime tracking for local resident life (never clears persisted <see cref="_localMealCooldown"/>).
    /// </summary>
    void ClearLocalLifeRuntime() => _localSitRetry.Clear();

    /// <summary>
    /// Clears persisted local-life state before reading a save.
    /// </summary>
    void ClearLocalLifeState() => _localMealCooldown.Clear();

    void WriteLocalLife(BinaryWriter w)
    {
        w.Write(_localMealCooldown.Count);
        foreach (var (id, until) in _localMealCooldown)
        {
            w.Write(id);
            w.Write(until);
        }
    }

    void ReadLocalLife(BinaryReader r)
    {
        _localMealCooldown.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            double until = r.ReadDouble();
            if (!double.IsNaN(until) && !double.IsInfinity(until))
                _localMealCooldown[id] = until;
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
            bool mustered = _mustered.ContainsKey(key);
            List<(BuildSite Site, Squad Squad, Inventory Stock)>? foodShops = null;
            bool? hasStockFood = null;
            List<(BuildSite Site, bool Indoors)>? publicSeats = null;
            int openSeatsLeft = 0;

            foreach (var (id, r) in _residents)
            {
                if (r.Town != key) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false } medical, Inventory: { } inv } cold) continue;
                if (cold.Faction != town.Owner || cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0 || !cold.CarriedBy.IsNone) continue;
                var pos = table.Next[slot].Position;
                if (!InTown(pos, town)) continue;

                // 2a. Circular meal purchase at open staffed town Food counters when awake, hungry, and carrying no food.
                bool robot = IsRobot(cold);
                bool sleepingOrHeld = table.Next[slot].Task == (byte)CharacterTask.Sleep
                    || cold.InSomething == HeldState.Bed
                    || InLentSquad(cold)
                    || PlayerOrders.Holds(world, slot);
                bool wantsMeal = !robot && !sleepingOrHeld && medical.Fed <= 0 && medical.Hunger < LocalMealBuyHunger
                    && CountFoodUnitsAnywhere(inv) == 0
                    && (!_localMealCooldown.TryGetValue(id, out double nextMealAt) || now >= nextMealAt);
                if (wantsMeal)
                {
                    bool offShift = !AtWorkBySchedule(world, id, key);
                    if (offShift || !(hasStockFood ??= TownStockHasEdibleFood(world, town.Number)))
                    {
                        foodShops ??= OpenStaffedFoodShops(world, town);
                        if (foodShops.Count > 0 && TryBuyLocalMeal(world, town, state, id, cold, inv, foodShops, cutPercent))
                        {
                            _localMealCooldown[id] = now + LocalMealCooldownHours;
                            continue;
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
        List<(BuildSite Site, Squad Squad, Inventory Stock)> foodShops, int cutPercent)
    {
        if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true, Money: > 0 } buyerSquad)
            return false;
        long limit = Math.Min(LocalMealMaxPrice, buyerSquad.Money / 2);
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
                if (!inv.HasRoomIn(Carried, sample)) continue;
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

        var one = chosenItem.Quantity == 1 ? chosenItem : chosenItem.WithQuantity(1);
        if (one == chosenItem) chosenStock.Remove(chosenItem);
        else chosenItem.Quantity -= 1;
        inv.AddTo(Carried, one);

        buyerSquad.Money -= chosenPrice;
        long cut = chosenPrice * cutPercent / 100;
        AddTownMoney(world, town, cut);
        chosenMerchant.Money += chosenPrice - cut;
        RecordPlayerCut(state.Key, cut);
        ReportSale(world, state.Key, town.Name, chosenSite.Id, cold, one.Name, chosenPrice);
        Log($"{town.Name}: {cold.Name} bought {one.Name} from local food shop {chosenSite.Id} for {chosenPrice}c");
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
