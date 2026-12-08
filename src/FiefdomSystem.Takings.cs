using Meitou.Simulation;
using Meitou.Simulation.Trading;

namespace Fiefdom;

public sealed partial class FiefdomSystem : ITradeObserver
{
    #region Merchant sales cuts

    /// <summary>
    /// Legacy format 11 owed shares (kept for save-load compatibility with older saves; new merchant sales pay the player's cut directly).
    /// </summary>
    readonly SortedDictionary<ulong, long> _shareOwed = [];

    /// <summary>
    /// Legacy format 11 daily merchant shares (kept for save-load compatibility).
    /// </summary>
    readonly SortedDictionary<string, long> _sharesToday = new(StringComparer.Ordinal);

    /// <summary>
    /// What each town's merchants paid the player as the player's cut of visitor sales since the last day change, by town key (saved in format 12).
    /// </summary>
    readonly SortedDictionary<string, long> _playerCutToday = new(StringComparer.Ordinal);

    /// <summary>
    /// Direct player takings in each town since the last day change (unstaffed shop counter sales and inn rent), by town key (saved in format 18).
    /// </summary>
    readonly SortedDictionary<string, long> _directTakingsToday = new(StringComparer.Ordinal);

    /// <summary>
    /// Town trader caravan sales profit in each town since the last day change, by town key (saved in format 18).
    /// </summary>
    readonly SortedDictionary<string, long> _traderProfitToday = new(StringComparer.Ordinal);

    /// <summary>
    /// Yesterday's (last completed game day's) takings per town for the cost estimator (saved in format 18).
    /// </summary>
    public readonly record struct TownTakings(long MerchantCut, long DirectSales, long TraderProfit)
    {
        public long Total => MerchantCut + DirectSales + TraderProfit;
    }

    /// <summary>
    /// Last completed day's takings by town key (saved in format 18).
    /// </summary>
    readonly SortedDictionary<string, TownTakings> _yesterdayTakings = new(StringComparer.Ordinal);

    /// <summary>
    /// Hears completed deals. Unstaffed player shop counters pay 100% directly to the player (recorded here for the town cost estimator); staffed
    /// merchant shops run as faction shops where visitor sales pay the player's cut directly in <see cref="VisitorsBuy"/>.
    /// </summary>
    public void Traded(World world, in TradeSale sale)
    {
        if (sale.Kind != TradeSaleKind.Shopping || sale.Buyback || sale.Price <= 0 || string.IsNullOrEmpty(sale.Site)) return;
        if (world.Buildings.Find(sale.Site) is not { } site) return;
        int townNumber = TownOf(world, site);
        if (townNumber < 0 || world.Buildings.FindTown(townNumber) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (FiefdomApi.HasTownEventListeners && world.Machines.Find(sale.Site) is { Data.Function: ShopCounterFunction })
        {
            var buyer = world.Characters.TryResolveNext(sale.Buyer.Character, out int bslot) ? world.Characters.Cold(bslot) : null;
            ReportSale(world, key, town.Name, sale.Site, buyer, _data.Db.Find(sale.Record)?.Name ?? sale.Record, sale.Price);
        }
        // Skip staffed merchant faction shops: their proceeds go to the merchant squad's purse (player cut is recorded via RecordPlayerCut).
        if (ShopSquadOf(world, sale.Site) is not null) return;
        if (world.Characters.TryResolveNext(sale.Seller.Character, out int ss) && world.Characters.Cold(ss) is { } sc
            && world.Squads.Find(sc.SquadId) is { OwnPurse: true })
            return;
        // Skip deals where the buyer is one of the player's own squads without its own purse (player's money paid the player).
        if (world.Characters.TryResolveNext(sale.Buyer.Character, out int bs) && world.Characters.Cold(bs) is { IsPlayer: true } bc
            && (world.Squads.Find(bc.SquadId) is not { OwnPurse: true }))
            return;
        RecordDirectTaking(key, sale.Price);
    }

    /// <summary>
    /// Sends a <see cref="FiefdomTownEventKind.SaleMade"/> report for a sale at the town counter <paramref name="counter"/> (its merchant as the
    /// actor, 0 when unstaffed), when some mod listens.
    /// </summary>
    void ReportSale(World world, string townKey, string townName, string counter, CharacterCold? buyer, string item, long price)
    {
        if (!FiefdomApi.HasTownEventListeners) return;
        EmitTownEvent(world, FiefdomTownEventKind.SaleMade, townKey, townName, actorLastingId: MerchantOf(world, counter) ?? 0,
            targetLastingId: buyer is { LastingId.IsNone: false } ? buyer.LastingId.Value : 0, detail: item, amount: price);
    }

    /// <summary>
    /// Whether <paramref name="holder"/> keeps a shop counter (the counter's own post, not another mod's job offered on it).
    /// </summary>
    static bool IsMerchant(World world, PostHolder holder) =>
        holder.Offer == 0 && world.Machines.Find(holder.Site) is { Data.Function: ShopCounterFunction };

    /// <summary>
    /// The lasting id of the merchant keeping <paramref name="counter"/>: the holder on shift now, else the first holder; null with none.
    /// </summary>
    ulong? MerchantOf(World world, string counter)
    {
        ulong? first = null;
        foreach (var (id, holder) in _holders)
        {
            if (holder.Site != counter || holder.Offer != 0) continue;
            if (OnShift(holder.Shift, world.GameHours)) return id;
            first ??= id;
        }
        return first;
    }

    /// <summary>
    /// Pays any remaining legacy format 11 owed shares so old saves settle cleanly.
    /// </summary>
    void PayShares(World world)
    {
        if (_shareOwed.Count == 0) return;

        var table = world.Characters;
        foreach (var (id, owed) in _shareOwed.ToList())
        {
            if (!_residents.TryGetValue(id, out var r))
            {
                _shareOwed.Remove(id);
                continue;
            }

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } squad) continue;

            long cats = owed / 100;
            if (cats == 0 || world.Player.Money < cats) continue;

            world.Player.Money -= cats;
            squad.Money += cats;
            _shareOwed[id] = owed - cats * 100;
            if (_shareOwed[id] < 100) _shareOwed.Remove(id);
        }
    }

    /// <summary>
    /// Records the player's cut from a merchant's visitor sale for the day's news and cost estimator.
    /// </summary>
    void RecordPlayerCut(string townKey, long cut)
    {
        if (cut > 0)
        {
            _playerCutToday[townKey] = _playerCutToday.GetValueOrDefault(townKey) + cut;
            _dirty = true;
        }
    }

    /// <summary>
    /// Records direct player takings (unstaffed counter sales, inn rent) for the cost estimator.
    /// </summary>
    void RecordDirectTaking(string townKey, long amount)
    {
        if (amount > 0)
        {
            _directTakingsToday[townKey] = _directTakingsToday.GetValueOrDefault(townKey) + amount;
            _dirty = true;
        }
    }

    /// <summary>
    /// Records a town trader's sale proceeds for the cost estimator.
    /// </summary>
    void RecordTraderProfit(string townKey, long amount)
    {
        if (amount > 0)
        {
            _traderProfitToday[townKey] = _traderProfitToday.GetValueOrDefault(townKey) + amount;
            _dirty = true;
        }
    }

    /// <summary>
    /// Today's takings so far for <paramref name="townKey"/>.
    /// </summary>
    TownTakings TodayTakingsOf(string townKey) =>
        new(_playerCutToday.GetValueOrDefault(townKey), _directTakingsToday.GetValueOrDefault(townKey), _traderProfitToday.GetValueOrDefault(townKey));

    /// <summary>
    /// Yesterday's completed takings for <paramref name="townKey"/>.
    /// </summary>
    TownTakings YesterdayTakingsOf(string townKey) =>
        _yesterdayTakings.TryGetValue(townKey, out var t) ? t : default;

    /// <summary>
    /// At a day change: snapshots today's takings into yesterday's budget history, posts merchant cut news, and resets today's counters.
    /// </summary>
    void TellShares(World world)
    {
        var keys = new HashSet<string>(_towns.Keys, StringComparer.Ordinal);
        foreach (string k in _playerCutToday.Keys) keys.Add(k);
        foreach (string k in _directTakingsToday.Keys) keys.Add(k);
        foreach (string k in _traderProfitToday.Keys) keys.Add(k);

        foreach (string key in keys)
        {
            long cut = _playerCutToday.GetValueOrDefault(key);
            long direct = _directTakingsToday.GetValueOrDefault(key);
            long trader = _traderProfitToday.GetValueOrDefault(key);
            _yesterdayTakings[key] = new TownTakings(cut, direct, trader);
            if (cut > 0) TownOf(key).Tell(world.GameHours, $"merchants paid you {cut} cats ({FiefdomSettings.Current.PlayerSalesCutPercent}% of their visitor sales)");
        }
        _playerCutToday.Clear();
        _directTakingsToday.Clear();
        _traderProfitToday.Clear();
        _sharesToday.Clear();
    }

    #endregion
}
