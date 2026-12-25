using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;
using Meitou.Simulation.Trading;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Units of each kind of goods a merchant keeps back from a caravan for the town's own shoppers.
    /// </summary>
    const int CaravanKeepUnits = 2;

    /// <summary>
    /// The most units one merchant sells to one caravan.
    /// </summary>
    const int CaravanSellMaxUnits = 40;

    /// <summary>
    /// The most units one merchant buys from one caravan, and the most of one kind of goods they hold after buying.
    /// </summary>
    const int CaravanBuyMaxUnits = 10, CaravanBuyHoldUnits = 4;

    /// <summary>
    /// What a merchant keeps in their purse when buying from a caravan.
    /// </summary>
    const long CaravanPurseFloor = 300;

    /// <summary>
    /// Game hours before the same caravan (by its leader) trades with a town's merchants again.
    /// </summary>
    const double CaravanTradeHours = 24;

    /// <summary>
    /// Settler steps between looks for caravans standing in a town (a settler step is <see cref="SettlerEvery"/> ticks).
    /// </summary>
    const int CaravanLookEvery = 10;

    /// <summary>
    /// When each caravan, by its leader's lasting id, last traded with a town's merchants (game hours; saved in format 34).
    /// </summary>
    readonly SortedDictionary<ulong, double> _caravanTradedAt = [];

    int _caravanLook;

    /// <summary>
    /// Added to a town's key in the hurry set to bring its next caravan from close by (testing).
    /// </summary>
    const string CaravanHurry = "|caravan";

    /// <summary>
    /// How many of the nearest towns that send trader caravans out (their <c>roaming squads</c>) a Fiefdom town draws caravans from.
    /// </summary>
    const int CaravanTowns = 4;

    /// <summary>
    /// The trader caravans that may come to <paramref name="town"/>, each once: the region's own (its wandering groups with vendor lists, at the
    /// region's shares), those the game sends to visit the player's bases (<see cref="SettlerData.VisitCaravans"/>, while their campaign's world
    /// states hold) and those the <see cref="CaravanTowns"/> nearest towns send out (each of the last two at a share of 10, as the region's usual
    /// entries). Read from the game data as the world stands (a town taken over sends the new owner's caravans), so caravans other mods add count.
    /// </summary>
    List<SettlerTemplate> CaravansFor(PlayerTown town, SettlerRegion region)
    {
        var list = new List<SettlerTemplate>(region.Traders);
        var seen = new HashSet<string>(list.Select(t => t.TemplateId), StringComparer.Ordinal);
        foreach (var (id, states) in SettlerData.VisitCaravans)
        {
            if (seen.Contains(id) || _population is null) continue;
            if (!states.All(w => IWorldStates.Passes(_population.States, _data.Db, w.Id, w.Value))) continue;
            if (SettlerData.CaravanEntry(_data.Db, id, 10, region.Harms) is { } entry && seen.Add(id)) list.Add(entry);
        }
        var centre = Centre(town);
        var nearest = new List<(float D, int Index, Meitou.Simulation.Population.TownSite Site)>();
        foreach (var site in _data.Sites)
        {
            bool sends = false;
            foreach (var link in site.Town.RoamingSquads)
                if (link.V0 > 0 && SettlerData.IsCaravan(_data.Db, link.Id)) { sends = true; break; }
            if (!sends) continue;
            nearest.Add((Vector2.DistanceSquared(centre, new Vector2(site.Position.X, site.Position.Z)), site.Index, site));
        }
        nearest.Sort(static (a, b) => a.D != b.D ? a.D.CompareTo(b.D) : a.Index.CompareTo(b.Index));
        foreach (var (_, _, site) in nearest.Take(CaravanTowns))
            foreach (var link in site.Town.RoamingSquads)
            {
                if (link.V0 <= 0 || !seen.Add(link.Id) || !SettlerData.IsCaravan(_data.Db, link.Id)) continue;
                if (SettlerData.CaravanEntry(_data.Db, link.Id, 10, region.Harms) is { } entry) list.Add(entry);
            }
        Log($"{town.Name}: caravans that may come: {(list.Count == 0 ? "none" : string.Join(", ", list.Select(t => t.Name)))} (from {region.Name} and "
            + $"{string.Join(", ", nearest.Take(CaravanTowns).Select(n => n.Site.Town.Name))})");
        return list;
    }

    /// <summary>
    /// Brings a trader caravan from the town's region when one is due: only to a town open to the public with at least one staffed merchant
    /// shop, one at a time, about every <see cref="FiefdomSettings.CaravanHours"/> (0: never).
    /// </summary>
    void CaravanVisits(World world, PlayerTown town, TownState state)
    {
        int every = FiefdomSettings.Current.CaravanHours;
        if (!town.Public || every <= 0) return;
        foreach (var g in _groups.Values)
            if (g.Town == state.Key && g.Trading) return;
        if (!ActiveMerchantShops(world, town).Any()) return;

        double now = world.GameHours;
        if (double.IsNaN(state.NextCaravan))
        {
            ulong roll = Rng.Hash(world.Seed, (ulong)_serial + 3, RollPurpose, 0x7153);
            state.NextCaravan = now + every * (0.5 + Rng.Float(roll));
            _dirty = true;
            return;
        }
        if (now < state.NextCaravan) return;
        ulong next = Rng.Hash(world.Seed, (ulong)_serial + 9, RollPurpose, 0x7154);
        bool came = Bring(world, town, state, 99, visiting: true, trading: true);
        state.NextCaravan = now + every * (came ? 0.75 + 0.5 * Rng.Float(next) : 0.5);
        _dirty = true;
    }

    /// <summary>
    /// Every few settler steps, finds the friendly roaming trader caravans standing inside a Fiefdom town that has staffed merchant shops (the game's
    /// own caravan visits, caravans wandering through, other mods' traders) and lets the merchants trade with each once a day. A caravan Fiefdom
    /// brought itself trades when it reaches the shops instead (<see cref="StepVisit"/>).
    /// </summary>
    void StepCaravanTrade(World world)
    {
        if (++_caravanLook < CaravanLookEvery) return;
        _caravanLook = 0;
        if (_aggro is null) return;

        double now = world.GameHours;
        if (_caravanTradedAt.Count > 0)
        {
            List<ulong>? old = null;
            foreach (var (lid, at) in _caravanTradedAt)
                if (now - at > 2 * CaravanTradeHours) (old ??= []).Add(lid);
            if (old is not null)
                foreach (ulong lid in old) _caravanTradedAt.Remove(lid);
        }

        List<(PlayerTown Town, TownState State)>? towns = null;
        HashSet<int>? ours = null;
        var table = world.Characters;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Shop is not { Building: null } || squad.Faction < 0 || IsHumanFaction(world, squad.Faction)) continue;
            if (!LeaderOf(world, squad, out int slot, out ulong lid) || lid == 0) continue;
            if (RecentlyTraded(world, squad, now)) continue;

            if (ours is null)
            {
                ours = [];
                foreach (var g in _groups.Values)
                    if (g.Trading && PlatoonOf(world, g) is { State: PlatoonState.Loaded } p) ours.Add(p.SquadId);
            }
            if (ours.Contains(squad.Id)) continue;

            if (towns is null)
            {
                towns = [];
                foreach (var (town, state) in LiveTowns(world))
                    if (ActiveMerchantShops(world, town).Any()) towns.Add((town, state));
            }
            if (towns.Count == 0) return;

            var pos = table.Next[slot].Position;
            var at2 = new Vector2(pos.X, pos.Z);
            foreach (var (town, state) in towns)
            {
                if (Vector2.DistanceSquared(at2, Centre(town)) > town.Radius * town.Radius) continue;
                if (_aggro.Relations.IsHostile(squad.Faction, town.Owner) || _aggro.Relations.AtWar(squad.Faction, town.Owner)
                    || _aggro.Relations.Get(squad.Faction, town.Owner) < 0) continue;
                CaravanTrade(world, town, state, squad, lid);
            }
        }
    }

    /// <summary>
    /// The first living, loaded, conscious member of <paramref name="squad"/> (its leader when the leader is up), with their lasting id.
    /// </summary>
    static bool LeaderOf(World world, Squad squad, out int slot, out ulong lid)
    {
        var table = world.Characters;
        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out slot) || !table.Next[slot].Alive || table.Cold(slot) is not { Medical.Incapacitated: false }) continue;
            lid = world.LastingIds.GetOrGive(id).Value;
            return true;
        }
        slot = -1;
        lid = 0;
        return false;
    }

    bool RecentlyTraded(World world, Squad squad, double now)
    {
        if (_caravanTradedAt.Count == 0) return false;
        var table = world.Characters;
        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { LastingId.IsNone: false } cold) continue;
            if (_caravanTradedAt.TryGetValue(cold.LastingId.Value, out double at) && now - at < CaravanTradeHours) return true;
        }
        return false;
    }

    void HashCaravanTrade(ref StateHasher h)
    {
        h.Add(_caravanTradedAt.Count + 994);
        foreach (var (lid, at) in _caravanTradedAt)
        {
            h.Add(lid);
            h.Add(BitConverter.DoubleToInt64Bits(at));
        }
    }

    /// <summary>
    /// The town's merchants trade with a caravan: each sells the caravan what they hold beyond <see cref="CaravanKeepUnits"/> of each kind of
    /// goods (beyond <see cref="CaravanBuyHoldUnits"/> of the kinds their counter sells), at the caravan's buying price, as far as its purse goes (the player's cut as on any sale), then buys from the caravan a few goods of
    /// the kinds their counter sells, at its selling price when that is no more than the town's shoppers pay, keeping
    /// <see cref="CaravanPurseFloor"/> in their purse. Money is never traded.
    /// </summary>
    void CaravanTrade(World world, PlayerTown town, TownState state, Squad caravan, ulong leaderLid)
    {
        if (caravan.Shop is not { } shop)
        {
            Log($"{town.Name}: caravan {CaravanName(world, caravan)} ({caravan.Id}) has no goods to trade from");
            return;
        }
        _caravanTradedAt[leaderLid] = world.GameHours;
        _dirty = true;

        var market = TraderMarket(world);
        var terms = shop.Terms;
        int player = town.Owner;
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
        string name = CaravanName(world, caravan);

        long sold = 0, cutTotal = 0, bought = 0;
        int soldUnits = 0, boughtUnits = 0;
        foreach (var (site, merchant, stock) in ActiveMerchantShops(world, town).ToList())
        {
            ulong merchantLid = MerchantOf(world, site.Id) ?? 0;
            var soldKinds = new HashSet<string>(StringComparer.Ordinal);

            // Selling: what the merchant holds beyond a couple of each kind (beyond as many as they would buy of their counter's own line, so
            // goods bought from one caravan are not sold on to the next), priciest first per unit.
            var sells = SellsAt(site.Id);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in stock.Items) counts[item.Record] = counts.GetValueOrDefault(item.Record) + item.Quantity;
            int sellLeft = CaravanSellMaxUnits;
            foreach (var item in stock.Items.OrderByDescending(i => PriceOf(i)).ThenBy(i => i.Record, StringComparer.Ordinal).ToList())
            {
                if (sellLeft <= 0 || caravan.Money <= 0) break;
                if (item.ItemFunction == Meitou.Simulation.Player.PlayerSystem.MoneyFunction) continue;
                int spare = counts.GetValueOrDefault(item.Record) - ((KindOf(item) & sells) != 0 ? CaravanBuyHoldUnits : CaravanKeepUnits);
                if (spare <= 0) continue;
                int unit = market.UnitPrice(item.Quantity == 1 ? item : item.WithQuantity(1), sell: true, terms, player);
                if (unit <= 0) continue;
                int units = (int)Math.Min(Math.Min(spare, Math.Min(item.Quantity, sellLeft)), caravan.Money / unit);
                if (units <= 0) continue;
                string itemName = item.Name;
                int moved = ItemMoves.Move(stock, item, units, shop.Stock, null);
                if (moved <= 0) continue;

                long price = (long)unit * moved;
                long cut = price * cutPercent / 100;
                if (merchantLid != 0 && FiefdomApi.DecisionHooks.Length > 0) cut = DecideSaleSplit(world, state.Key, merchantLid, price, cut).Cut;
                caravan.Money -= price;
                AddTownMoney(world, town, cut);
                merchant.Money += price - cut;
                RecordPlayerCut(state.Key, cut);
                counts[item.Record] -= moved;
                sellLeft -= moved;
                soldUnits += moved;
                sold += price;
                cutTotal += cut;
                soldKinds.Add(item.Record);
                if (FiefdomApi.HasTownEventListeners)
                    EmitTownEvent(world, FiefdomTownEventKind.SaleMade, state.Key, town.Name, actorLastingId: merchantLid, targetLastingId: leaderLid,
                        detail: itemName, amount: price);
                Log($"{town.Name}: merchant squad {merchant.Id} sold {moved} {itemName} to caravan {caravan.Id} for {price} (player cut {cut})");
            }

            // Buying: goods the counter sells, a few of each, cheapest first, while the purse keeps its floor.
            int buyLeft = CaravanBuyMaxUnits;
            foreach (var item in shop.Stock.Items.OrderBy(i => PriceOf(i)).ThenBy(i => i.Record, StringComparer.Ordinal).ToList())
            {
                if (buyLeft <= 0) break;
                if (item.ItemFunction == Meitou.Simulation.Player.PlayerSystem.MoneyFunction || (KindOf(item) & sells) == 0 || soldKinds.Contains(item.Record)) continue;
                int held = counts.GetValueOrDefault(item.Record);
                if (held >= CaravanBuyHoldUnits) continue;
                int unit = market.UnitPrice(item.Quantity == 1 ? item : item.WithQuantity(1), sell: false, terms, caravan.Faction);
                if (unit <= 0 || unit > PriceOf(item)) continue;   // never dearer than the town's shoppers pay for it
                int units = (int)Math.Min(Math.Min(CaravanBuyHoldUnits - held, Math.Min(item.Quantity, buyLeft)),
                    Math.Max(0, merchant.Money - CaravanPurseFloor) / unit);
                if (units <= 0) continue;
                string itemName = item.Name;
                int moved = ItemMoves.Move(shop.Stock, item, units, stock, null);
                if (moved <= 0) continue;

                long price = (long)unit * moved;
                merchant.Money -= price;
                caravan.Money += price;
                counts[item.Record] = held + moved;
                buyLeft -= moved;
                boughtUnits += moved;
                bought += price;
                Log($"{town.Name}: merchant squad {merchant.Id} bought {moved} {itemName} from caravan {caravan.Id} for {price}");
            }
        }

        if (soldUnits == 0 && boughtUnits == 0)
        {
            Log($"{town.Name}: caravan {name} ({caravan.Id}) found no trade with the merchants");
            return;
        }
        if (soldUnits > 0 && boughtUnits > 0)
            state.Tell(world.GameHours, $"a caravan ({name}) bought {soldUnits} goods from your merchants for {sold} cats (your cut: {cutTotal}) and sold them {boughtUnits} goods for {bought} cats");
        else if (soldUnits > 0)
            state.Tell(world.GameHours, $"a caravan ({name}) bought {soldUnits} goods from your merchants for {sold} cats (your cut: {cutTotal})");
        else state.Tell(world.GameHours, $"a caravan ({name}) sold them {boughtUnits} goods for {bought} cats");
        if (FiefdomApi.HasTownEventListeners)
            EmitTownEvent(world, FiefdomTownEventKind.CaravanTraded, state.Key, town.Name, targetLastingId: leaderLid, detail: name, amount: sold);
        Log($"{town.Name}: caravan {name} ({caravan.Id}) traded: sold {soldUnits} for {sold} (cut {cutTotal}), bought {boughtUnits} for {bought}; caravan purse {caravan.Money}");
    }

    /// <summary>
    /// A caravan's name for the news: its template's name, else its squad's, else "traders".
    /// </summary>
    string CaravanName(World world, Squad caravan)
    {
        if (caravan.TemplateId is { Length: > 0 } t && _data.Db.Find(t)?.Name is { Length: > 0 } n) return n;
        return !string.IsNullOrWhiteSpace(caravan.Name) ? caravan.Name : "traders";
    }

    /// <summary>
    /// Writes when each caravan last traded (format 34).
    /// </summary>
    void WriteCaravanTrade(BinaryWriter w)
    {
        w.Write(_caravanTradedAt.Count);
        foreach (var (lid, at) in _caravanTradedAt)
        {
            w.Write(lid);
            w.Write(at);
        }
    }

    /// <summary>
    /// Reads what <see cref="WriteCaravanTrade"/> wrote.
    /// </summary>
    void ReadCaravanTrade(BinaryReader r)
    {
        _caravanTradedAt.Clear();
        for (int n = r.ReadInt32(); n > 0; n--) _caravanTradedAt[r.ReadUInt64()] = r.ReadDouble();
    }
}
