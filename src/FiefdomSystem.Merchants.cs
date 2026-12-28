using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace Fiefdom;

/// <summary>
/// The kinds of goods a shop counter sells, read from each item's own function and type in the game data, so items other mods add fall under a
/// kind by themselves. The numbers are saved; never renumber one, only add new bits.
/// </summary>
[Flags]
public enum Goods : byte
{
    None = 0,
    Food = 1,
    Medicine = 2,
    Drugs = 4,
    Weapons = 8,
    Armour = 16,
    Bags = 32,
    Other = 64,
    Robotics = 128,
}

/// <summary>
/// Sets what kinds of goods a shop counter in a Fiefdom town sells. Changing a staffed shop's goods wipes its current stock so new goods trickle
/// in slowly from baseline.
/// </summary>
public sealed record SetSells(string Site, Goods Goods) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets whether the merchant at shop counter <paramref name="Site"/> buys excess goods from town stock at wholesale to resell to visitors
/// (default off: stocks only from outside and never touches town stock).
/// </summary>
public sealed record SetBuySurplus(string Site, bool On) : SettlerCommand, IPausedCommand;

/// <summary>
/// Per-counter merchant shop state (saved in format 12): whether the merchant buys town surplus, when the next outside stock trickle is due, and
/// the deterministic roll sequence number.
/// </summary>
sealed class ShopState
{
    public bool BuySurplus;
    public double NextTrickle = double.NaN;
    public int TrickleSeq;
}

public sealed partial class FiefdomSystem : IChooserOwner
{
    /// <summary>
    /// The task row of the merchant's job (claimed with <c>AddJobType</c>), which its walks also run as.
    /// </summary>
    public const int MerchantRow = 7311;

    /// <summary>
    /// A merchant shop squad's tag value starts with this, then its counter's building id.
    /// </summary>
    const string ShopTag = "shop:";

    /// <summary>
    /// A shop counter's work line key starts with this, then its counter's building id, so every counter is its own shop and work line.
    /// </summary>
    public const string ShopLine = "shop|";

    /// <summary>
    /// Fiefdom's merchant shop SQUAD_TEMPLATE (in Fiefdom.mod): 0.85 buy mult (15% player discount when buying, 15% lower payout when selling) and
    /// no vendor lists, so Fiefdom manages trickle-in stock itself without wiping player-sold items.
    /// </summary>
    public const string MerchantTemplate = "5-Fiefdom.mod";

    /// <summary>
    /// What a counter sells when the player has not chosen.
    /// </summary>
    public const Goods DefaultSells = Goods.Food;

    /// <summary>
    /// How close, in world units, a runner, medic, or merchant must stand to a storage box or person to hand over goods.
    /// </summary>
    const float Reach = 60;

    /// <summary>
    /// How close, in world units, a merchant must stand to a storage box to buy surplus goods from town stock.
    /// </summary>
    const float BoxReach = 45f;

    /// <summary>
    /// How close, in world units, a merchant must get to their counter's standing spot to arrive, and how far they may be nudged before walking back.
    /// </summary>
    const float CounterArriveReach = 8f, CounterHoldReach = 14f;

    /// <summary>
    /// Ticks a merchant waits before retrying a counter walk that ended without reaching the spot (prevents per-tick walk spam when blocked or loading).
    /// </summary>
    const long MerchantRetryTicks = 90;

    /// <summary>
    /// Baseline target stock value (in cats) that a brand-new merchant shop slowly accumulates toward before purse growth.
    /// </summary>
    const long BaseStockTarget = 2500;

    /// <summary>
    /// Maximum additional stock value target gained from the merchant's own purse.
    /// </summary>
    const long MaxPurseStockBonus = 25000;

    /// <summary>
    /// The inventory section a merchant carries goods in (the main grid, so worn gear and bags are never taken for stock).
    /// </summary>
    const string Carried = "main";

    /// <summary>
    /// What each counter sells, by the counter's building id (saved; a counter not here sells <see cref="DefaultSells"/>).
    /// </summary>
    readonly SortedDictionary<string, Goods> _sells = new(StringComparer.Ordinal);

    /// <summary>
    /// Per-counter shop state (saved in format 12): BuySurplus flag, next outside trickle time, and deterministic roll counter.
    /// </summary>
    readonly SortedDictionary<string, ShopState> _shops = new(StringComparer.Ordinal);

    /// <summary>
    /// For each counter that wants town-stock surplus now, the town-stock box to fetch it from; rebuilt in the serial step, read by the job's pure checks.
    /// </summary>
    readonly Dictionary<string, string> _restockFrom = new(StringComparer.Ordinal);

    /// <summary>
    /// Where each merchant on our walk is headed, by lasting id (not saved: after a load the job starts again).
    /// </summary>
    readonly Dictionary<ulong, string> _trips = [];

    /// <summary>
    /// Cached walkable standing spot and facing yaw for each staffed shop counter (rebuilt on the serial step; read by the pure job check).
    /// </summary>
    readonly Dictionary<string, (Vector3 Spot, float Yaw)> _counterSpots = new(StringComparer.Ordinal);

    /// <summary>
    /// Earliest tick a merchant may retry a walk that ended short of its goal (not saved).
    /// </summary>
    readonly Dictionary<ulong, long> _merchantWalkRetry = [];

    /// <summary>
    /// Merchants currently yielding their counter post to fetch or buy food (rebuilt serially in <see cref="StepMerchants"/> so
    /// <see cref="MerchantJob.CanRun"/> can read it safely during the parallel think phase).
    /// </summary>
    readonly HashSet<ulong> _merchantFoodBreak = [];

    /// <summary>
    /// The town-stock goods each merchant carries for their shop, by lasting id, then item record and units (saved). Only these go into shop stock,
    /// so a merchant never sells their own belongings.
    /// </summary>
    readonly SortedDictionary<ulong, SortedDictionary<string, int>> _carrying = [];

    /// <summary>
    /// Gets or creates the shop state for counter <paramref name="counter"/>.
    /// </summary>
    ShopState ShopOf(string counter) => _shops.TryGetValue(counter, out var s) ? s : _shops[counter] = new ShopState();

    /// <summary>
    /// Whether counter <paramref name="counter"/> is set to buy surplus from town stock (default false).
    /// </summary>
    bool BuysSurplusAt(string counter) => _shops.TryGetValue(counter, out var s) && s.BuySurplus;

    /// <summary>
    /// The units of <paramref name="record"/> a merchant carries for their counter.
    /// </summary>
    int CarriedUnits(ulong id, string record) => _carrying.TryGetValue(id, out var goods) ? goods.GetValueOrDefault(record) : 0;

    /// <summary>
    /// Adds (or with a negative count takes away) units a merchant carries for their counter.
    /// </summary>
    void Carry(ulong id, string record, int units)
    {
        if (!_carrying.TryGetValue(id, out var goods)) _carrying[id] = goods = new(StringComparer.Ordinal);
        int left = goods.GetValueOrDefault(record) + units;
        if (left > 0) goods[record] = left;
        else goods.Remove(record);
        if (goods.Count == 0) _carrying.Remove(id);
    }

    /// <summary>
    /// The kind an item is, from its record type and item function: weapons/crossbows/ammo, armour, bags, robotic limbs/repair kits, food/raw meat,
    /// medical kits, drugs; everything else (trade goods, materials, books) is Other.
    /// </summary>
    public static Goods KindOf(ItemInstance item) => item.Type switch
    {
        FcsRecordType.Weapon or FcsRecordType.Crossbow => Goods.Weapons,
        FcsRecordType.Armour => Goods.Armour,
        FcsRecordType.Container => Goods.Bags,
        FcsRecordType.LimbReplacement => Goods.Robotics,
        _ => item.ItemFunction switch
        {
            3 or 15 => Goods.Food,
            1 or 12 => Goods.Medicine,
            2 => Goods.Robotics,
            8 => Goods.Drugs,
            5 => Goods.Weapons,
            6 => Goods.Armour,
            4 => Goods.Bags,
            _ => Goods.Other,
        },
    };

    /// <summary>
    /// What a counter sells.
    /// </summary>
    Goods SellsAt(string counter) => _sells.TryGetValue(counter, out var g) ? g : DefaultSells;

    /// <summary>
    /// The merchant shop squad for counter <paramref name="counter"/>, if one exists.
    /// </summary>
    static Squad? ShopSquadOf(World world, string counter) => TaggedSquad(world, ShopTag + counter);

    /// <summary>
    /// Clears every item out of a shop's stock so changing a shop's category or closing a shop never dumps free stock onto the ground.
    /// </summary>
    static int ClearShopStock(Shop shop)
    {
        var items = shop.Stock.Items.ToList();
        foreach (var item in items) shop.Stock.Remove(item);
        return items.Count;
    }

    /// <summary>
    /// Sets what a counter sells, when it is a counter of the player's in a Fiefdom town. Changing the goods wipes the merchant shop's current
    /// stock and resets its trickle timer so the new goods accumulate slowly from baseline.
    /// </summary>
    void Apply(World world, SetSells command)
    {
        if (OwnedInTown(world, command.Site) is not { } site || world.Machines.Find(site.Id) is not { Data.Function: ShopCounterFunction }) return;
        var before = SellsAt(site.Id);
        if (before == command.Goods) return;

        if (command.Goods == DefaultSells) _sells.Remove(site.Id);
        else _sells[site.Id] = command.Goods;

        var shopState = ShopOf(site.Id);
        shopState.NextTrickle = world.GameHours + Math.Max(1, FiefdomSettings.Current.ShopTrickleHours);
        if (ShopSquadOf(world, site.Id) is { Shop: { } shop })
        {
            int wiped = ClearShopStock(shop);
            Log($"shop {site.Id}: goods changed {before} -> {command.Goods}; wiped {wiped} stack(s), next trickle at {shopState.NextTrickle:0.0}h");
        }
        _dirty = true;
    }

    /// <summary>
    /// Sets whether the merchant at <paramref name="command"/>'s counter buys surplus from town stock.
    /// </summary>
    void Apply(World world, SetBuySurplus command)
    {
        if (OwnedInTown(world, command.Site) is not { } site || world.Machines.Find(site.Id) is not { Data.Function: ShopCounterFunction }) return;
        ShopOf(site.Id).BuySurplus = command.On;
        Log($"shop {site.Id}: buy town surplus {(command.On ? "on" : "off")}");
        _dirty = true;
    }

    /// <summary>
    /// Creates or reuses the dedicated independent merchant squad for counter <paramref name="counter"/>, sets its home (the shop building if it
    /// has a bed, else the merchant's own home), gives it its own purse, and opens its faction shop with Fiefdom's 0.85 buy-mult template.
    /// </summary>
    Squad? EnsureShopSquad(World world, PlayerTown town, BuildSite counter, string fallbackHome)
    {
        if (_ai is null || _player is null || _trade is null) return null;

        string? parentKey = FindParentSiteOrShell(world, counter)?.Id;
        string homeId = fallbackHome.Length > 0 && parentKey is not null && BedsIn(world, parentKey) > 0 ? parentKey : fallbackHome;
        var squad = ShopSquadOf(world, counter.Id);
        if (squad is null)
        {
            squad = MpBridge.NewSquad(world, town.Owner, _data.Db, counter.Position, "Fiefdom");
            if (squad is null) return null;
            squad.Name = $"{town.Name} merchant";
            squad.ModTags[ModId] = ShopTag + counter.Id;
            List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
            if (_data.Db.Find(ResidentPackage) is not null) ai.Add(new ChangeAi(squad.Id, ResidentPackage) { Tick = world.Tick });
            if (homeId.Length > 0) ai.Add(new SetSquadHome(squad.Id, homeId) { Tick = world.Tick });
            SendAiForSquad(world, squad, ai);
            _player.Inputs(world,
            [
                new SetSquadUncounted(squad.Id, true, ModId) { Tick = world.Tick },
                new SetSquadPurse(squad.Id, true, ModId) { Tick = world.Tick },
            ]);
            GiveTownSquadOptions(world, squad, "merchant");
            Log($"{town.Name}: merchant squad {squad.Id} made for counter {counter.Id}");
        }

        if (squad.Shop is null)
        {
            string? template = _data.Db.Find(MerchantTemplate) is not null ? MerchantTemplate : null;
            SendTradeForSquad(world, squad, new SetSquadShop(squad.Id, true, template, ModId) { Tick = world.Tick });
            Log($"{town.Name}: opened faction shop on squad {squad.Id} for counter {counter.Id} (template {template ?? "none"})");
        }
        return squad;
    }

    /// <summary>
    /// Keeps each staffed shop counter's faction shop open with its on-shift merchant(s) inside the dedicated merchant squad, returns off-shift or
    /// former merchants to their home squad (dropping merchant status while off duty), and closes any shop squad whose counter is gone or has no
    /// living merchant assigned at all (clearing its stock first so closing a shop never drops free goods on the ground).
    /// </summary>
    void SyncMerchantSquads(World world)
    {
        if (_ai is null || _player is null || _trade is null) return;

        var staffedCounters = new HashSet<string>(StringComparer.Ordinal);
        var activeMerchants = new Dictionary<string, HashSet<ulong>>(StringComparer.Ordinal);
        var table = world.Characters;
        double now = world.GameHours;

        foreach (var (id, holder) in _holders)
        {
            if (!IsMerchant(world, holder)) continue;
            if (!_residents.TryGetValue(id, out var r)) continue;
            if (world.Buildings.Find(holder.Site) is not { Complete: true } counter) continue;
            if (FindTown(world, holder.Town) is not { } town) continue;

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { } cold) continue;

            staffedCounters.Add(holder.Site);
            var shopSquad = EnsureShopSquad(world, town, counter, IsRobot(cold) ? "" : r.Home);
            if (!OnShift(holder.Shift, now)) continue;

            if (!activeMerchants.TryGetValue(holder.Site, out var onDuty))
                activeMerchants[holder.Site] = onDuty = [];
            onDuty.Add(id);

            if (shopSquad is not null && cold.SquadId != shopSquad.Id)
            {
                if (MoveTo(world, c, shopSquad))
                    Log($"{town.Name}: {r.Name} moved to merchant squad {shopSquad.Id} for counter {counter.Id}");
            }
        }

        // Return off-shift or former merchants to their home squad, and close any shop squad that has no living merchant assigned at all.
        foreach (var squad in world.Squads.All.ToList())
        {
            if (squad.Dead || !IsHumanFaction(world, squad.Faction) || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (!tag.StartsWith(ShopTag, StringComparison.Ordinal)) continue;

            string counterId = tag[ShopTag.Length..];
            activeMerchants.TryGetValue(counterId, out var onDuty);
            foreach (var m in squad.Members.ToList())
            {
                if (!table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { LastingId.IsNone: false } cold) continue;
                ulong mid = cold.LastingId.Value;
                if (onDuty is not null && onDuty.Contains(mid)) continue;
                ReturnMerchantToHome(world, m, mid);
            }

            if (!staffedCounters.Contains(counterId) && squad.Shop is { } shop)
            {
                int wiped = ClearShopStock(shop);
                SendTradeForSquad(world, squad, new SetSquadShop(squad.Id, false, Owner: ModId) { Tick = world.Tick });
                Log($"shop {counterId}: closed unstaffed faction shop on squad {squad.Id} (wiped {wiped} stack(s))");
            }
        }
    }

    /// <summary>
    /// Moves a former merchant back into their home squad (or the first home with a free bed in their town).
    /// </summary>
    void ReturnMerchantToHome(World world, CharacterId c, ulong id)
    {
        if (!_residents.TryGetValue(id, out var r) || FindTown(world, r.Town) is not { } town) return;
        if (world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } mcold && IsRobot(mcold))
        {
            if (RobotHomeSquad(world, town, r.Town) is { } rhs && MoveTo(world, c, rhs))
            {
                if (r.Home.Length > 0) _residents[id] = r with { Home = "" };
                Log($"{town.Name}: {r.Name} returned to robot resident squad {rhs.Id}");
            }
            return;
        }
        var homes = Homes(world, town);
        var target = homes.Find(h => h.Site.Id == r.Home) ?? homes.FirstOrDefault(h => h.Free > 0) ?? homes.FirstOrDefault();
        if (target is null || HomeSquad(world, town, target) is not { } homeSquad) return;

        if (MoveTo(world, c, homeSquad))
        {
            if (r.Home != target.Site.Id) _residents[id] = r with { Home = target.Site.Id };
            Log($"{town.Name}: {r.Name} returned to home squad {homeSquad.Id} ({target.Site.Name})");
        }
    }

    /// <summary>
    /// Soft specialization tier for a shop counter based on how many goods categories it sells:
    /// 1 kind = Specialty (0.75x restock interval, 1.35x stock value budget, 1.25 visitor draw);
    /// 2-3 kinds = Mixed (1.0x baseline);
    /// 4+ kinds = Overstretched (2.0x restock interval, 0.55x stock value budget, 0.5 visitor draw).
    /// </summary>
    public static (string Label, double IntervalMult, double StockMult, double DrawWeight) ShopTierOf(Goods sells)
    {
        int kinds = System.Numerics.BitOperations.PopCount((uint)sells);
        if (kinds == 0) return ("None", 2.0, 0.0, 0.0);
        if (kinds == 1) return ("Specialty", 0.75, 1.35, 1.25);
        if (kinds <= 3) return ("Mixed", 1.0, 1.0, 1.0);
        return ("Overstretched", 2.0, 0.55, 0.5);
    }

    /// <summary>
    /// Slowly trickles outside goods from <see cref="ShopCatalog"/> into each staffed merchant's faction shop every <c>ShopTrickleHours</c> game
    /// hours (scaled by the counter's specialization tier), scaling up with the merchant's purse and never wiping existing stock.
    /// </summary>
    void StepTrickle(World world)
    {
        int interval = Math.Max(1, FiefdomSettings.Current.ShopTrickleHours);
        double now = world.GameHours;
        foreach (var (id, holder) in _holders)
        {
            if (!IsMerchant(world, holder)) continue;
            if (ShopSquadOf(world, holder.Site) is not { Shop: { } shop } squad) continue;
            if (LivingIn(world, squad) == 0) continue;

            var sells = SellsAt(holder.Site);
            if (sells == Goods.None) continue;
            var tier = ShopTierOf(sells);
            double effectiveInterval = Math.Max(0.5, interval * tier.IntervalMult);

            var state = ShopOf(holder.Site);
            var faction = _data.FactionId(squad.Faction) is { } factionId ? _data.Db.Find(factionId) : null;
            if (double.IsNaN(state.NextTrickle))
            {
                MendStock(world, holder.Site, shop.Stock, faction);
                state.NextTrickle = now + effectiveInterval;
                continue;
            }
            if (now < state.NextTrickle) continue;

            MendStock(world, holder.Site, shop.Stock, faction);
            state.NextTrickle = now + effectiveInterval;

            long baseTarget = BaseStockTarget + Math.Min(MaxPurseStockBonus, Math.Max(0, squad.Money) * 2);
            long targetValue = (long)Math.Round(baseTarget * tier.StockMult);
            long currentValue = StockValueOf(shop.Stock);
            if (currentValue >= targetValue) continue;

            long budget = Math.Clamp((targetValue - currentValue) / 5, 350, 3500);
            long maxItemValue = (long)Math.Round(Math.Max(1200, 1200 + Math.Max(0, squad.Money)) * tier.StockMult);
            long addedValue = 0;
            int addedCount = 0;
            var added = new List<string>();

            for (int attempt = 0; attempt < 6 && addedCount < 3 && addedValue < budget; attempt++)
            {
                ulong roll = Rng.Hash(world.Seed, Rng.StableHash(holder.Site), RollPurpose, (ulong)(++state.TrickleSeq));
                if (ShopCatalog.Pick(sells, maxItemValue, roll) is not { } pick) break;

                var item = ShopCatalog.Make(_data.Items, _data.Db, pick, faction, roll);
                if (item is null) continue;
                if (!shop.Stock.HasRoomIn("main", item)) break;

                long price = Math.Max(1, PriceOf(item) * item.Quantity);
                added.Add(StockLine(item, price));
                shop.Stock.Add(item);
                addedValue += price;
                addedCount++;
            }

            if (addedCount > 0)
            {
                Log($"shop {holder.Site} ({tier.Label}): trickled in {addedCount} outside item(s) (~{addedValue} cats; stock now {shop.Stock.Items.Count} stack(s), ~{currentValue + addedValue}/{targetValue} cats): {string.Join("; ", added)}");
                _dirty = true;
            }
        }
    }

    /// <summary>
    /// Gives each unit in a merchant's stock that was brought in before outside goods carried their grade (armour with no grade, weapons with a
    /// maker but no model, crossbows and limbs of level 0) the grade a trader would have made it at, so it shows its grade and sells at its
    /// price. Runs when the shop's trickle comes due; touches nothing already graded.
    /// </summary>
    void MendStock(World world, string site, Inventory stock, Meitou.Data.GameRecord? faction)
    {
        int mended = 0;
        List<string>? lines = null;
        ulong key = Rng.StableHash(site);
        foreach (var item in stock.Items)
            if (ShopCatalog.Mend(item, _data.Db, faction, Rng.Hash(world.Seed, key ^ Rng.StableHash(item.Record), RollPurpose, (ulong)mended + 0x6D31)))
            {
                mended++;
                (lines ??= []).Add(StockLine(item, PriceOf(item) * item.Quantity));
            }
        if (mended == 0) return;
        Log($"shop {site}: gave {mended} ungraded stock unit(s) their grade: {string.Join("; ", lines!)}");
        _dirty = true;
    }

    /// <summary>
    /// One stocked unit for the log: its name, then its level, a weapon's maker and model, and its value (PriceOf).
    /// </summary>
    static string StockLine(ItemInstance item, long price) => item.Type switch
    {
        Meitou.Data.Fcs.FcsRecordType.Armour => $"{item.Name} lv{item.Level} {price}c",
        Meitou.Data.Fcs.FcsRecordType.Weapon => $"{item.Name} lv{item.Level} {item.CompanyId}/{item.MaterialId} {price}c",
        Meitou.Data.Fcs.FcsRecordType.Crossbow or Meitou.Data.Fcs.FcsRecordType.LimbReplacement => $"{item.Name} lv{item.Level} {price}c",
        _ => $"{item.Name} x{item.Quantity} {price}c",
    };

    /// <summary>
    /// Total base value of all items currently in <paramref name="stock"/>.
    /// </summary>
    long StockValueOf(Inventory stock)
    {
        long total = 0;
        foreach (var item in stock.Items) total += PriceOf(item) * item.Quantity;
        return total;
    }

    /// <summary>
    /// The storage of each town-stock box of the town: complete boxes of the player's marked town stock, or standing in a building whose boxes are
    /// all town stock.
    /// </summary>
    IEnumerable<(BuildSite Site, Inventory Stock)> TownStock(World world, int town)
    {
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Storage is not { } stock) continue;
            if (IsTownStock(world, site) && !IsDisposalBox(site.Id)) yield return (site, stock);
        }
    }

    /// <summary>
    /// How many cooked food items the town keeps back in town stock for residents alone.
    /// </summary>
    int HumanFoodReserve(string key) => FiefdomSettings.Current.FoodKeptPerResident * ResidentsOf(key);

    /// <summary>
    /// How many food items the town keeps back in town stock for residents and organic town animals combined.
    /// </summary>
    int FoodReserve(World world, string key) => HumanFoodReserve(key) + AnimalFoodReserve(world, key);

    /// <summary>
    /// How many times over town stock keeps what fills each machine's inputs: once for the fill an operator is carrying, once for the next.
    /// </summary>
    const int MachineFillsKept = 2;

    /// <summary>
    /// How many of each item a town's own machines keep back in town stock: two fills of every input each complete machine of the player's in
    /// the town takes now (a farm's water, a mill's grain, an oven's flour and water, the ingredients of a bench's current craft), so the
    /// machines are not left empty by a merchant. Read from the machines themselves, so other mods' machines count by themselves.
    /// </summary>
    Dictionary<string, int> MachineNeeds(World world, int town)
    {
        var needs = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (m, _) in GetWorldIndex(world).ForTown(town).CompleteMachines)
        {
            Dictionary<string, int>? machineLocal = null;
            if (m.Inputs.Length > 0)
            {
                foreach (var input in m.Inputs)
                {
                    if (input.Idle || string.IsNullOrEmpty(input.Item)) continue;
                    machineLocal ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    machineLocal[input.Item] = machineLocal.GetValueOrDefault(input.Item) + MachineFillsKept * input.Recipe.Capacity;
                }
            }
            if (m.Craft is { Queue.Count: > 0 } craft)
            {
                Dictionary<string, int>? queuedLocal = null;
                var seenRecipes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var job in craft.Queue)
                {
                    string rkey = job.Recipe.Option.Key;
                    if (!seenRecipes.Add(rkey)) continue;
                    if (seenRecipes.Count > 8) break;
                    foreach (var ci in job.Recipe.Inputs)
                    {
                        if (string.IsNullOrEmpty(ci.Item)) continue;
                        queuedLocal ??= new Dictionary<string, int>(StringComparer.Ordinal);
                        queuedLocal[ci.Item] = queuedLocal.GetValueOrDefault(ci.Item) + MachineFillsKept * (int)MathF.Ceiling(MathF.Max(1f, ci.PerItem));
                    }
                }
                if (queuedLocal is not null)
                {
                    machineLocal ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var (rec, qty) in queuedLocal)
                        machineLocal[rec] = Math.Max(machineLocal.GetValueOrDefault(rec), qty);
                }
            }
            if (machineLocal is not null)
            {
                foreach (var (rec, qty) in machineLocal)
                    needs[rec] = needs.GetValueOrDefault(rec) + qty;
            }
        }

        // Reserve 2 quivers of ammo per armed crossbow defender / turret gunner in this town so merchants and traders never sell the last bolts.
        if (FindTownByNumber(world, town) is { } ammoTown && KeyOf(ammoTown) is { } ammoKey)
        {
            var table = world.Characters;
            foreach (var (rid, res) in _residents)
            {
                if (res.Town != ammoKey) continue;
                bool defender = IsGuardOrCustomGuard(rid) || _caravanGuards.ContainsKey(rid) || _traders.ContainsKey(rid)
                    || _patrolLeaders.ContainsKey(rid) || _roadGuards.ContainsKey(rid);
                var rc = world.LastingIds.Find(new LastingId(rid));
                if (rc.IsNone || !table.TryResolveNext(rc, out int rslot) || !table.Next[rslot].Alive
                    || table.Cold(rslot) is not { Medical.Dead: false, Inventory: { } rinv } rcold) continue;
                if (!defender && !IsTurretGunner(world, rid, rcold)) continue;
                if (EquippedCrossbowAmmo(rinv) is not { Count: > 0 } ammoRecs) continue;
                string? primaryAmmo = ammoRecs.OrderBy(a => a, StringComparer.Ordinal).FirstOrDefault();
                if (!string.IsNullOrEmpty(primaryAmmo))
                    needs[primaryAmmo] = needs.GetValueOrDefault(primaryAmmo) + 2;
            }
        }

        return needs;
    }

    /// <summary>
    /// Storage containers marked Never sell (saved in format 46): still usable by town workers, cooks, and porters, and still count toward town
    /// reserves, but excluded from Buy town surplus, Caravan Traders, and outgoing supply exports.
    /// </summary>
    readonly SortedSet<string> _neverSellBoxes = new(StringComparer.Ordinal);

    internal bool IsNeverSellBox(string siteId) => _neverSellBoxes.Count > 0 && _neverSellBoxes.Contains(siteId);

    static Dictionary<Goods, int>? GoodsFloorsFrom(TownState state)
    {
        if (state.CategoryReserveFloors.Count == 0) return null;
        Dictionary<Goods, int>? map = null;
        foreach (var (key, val) in state.CategoryReserveFloors)
        {
            if (val <= 0) continue;
            Goods kind = key switch
            {
                "Weapons" => Goods.Weapons,
                "Armour" => Goods.Armour,
                "Robotics" => Goods.Robotics,
                "Drugs" => Goods.Drugs,
                "Bags" => Goods.Bags,
                "Other" => Goods.Other,
                _ => Goods.None,
            };
            if (kind == Goods.None) continue;
            map ??= [];
            map[kind] = val;
        }
        return map;
    }

    /// <summary>
    /// The reserve of a town's stock: meals for its residents, first aid kits for its guards, and what its machines use, raised by any custom floors.
    /// </summary>
    TownReserve ReserveOf(World world, int town, string key, IEnumerable<(BuildSite Site, Inventory Stock)> boxes)
    {
        var needs = MachineNeeds(world, town);
        // The guard uniform and per-job/slave uniforms: keep one of each piece per active holder back, so merchants never buy what uniforms need.
        TownState? state = TownOf(key);
        if (state is not null)
        {
            var gateUniform = state.JobUniforms.TryGetValue(GateGuardUniformKey, out var gateEntries) && gateEntries.Count > 0
                ? UniformEntries(gateEntries).ToList() : [];
            bool useGateUniform = gateUniform.Count > 0;
            if (state.Uniform.Count > 0)
            {
                int guards = _residents.Count(r => r.Value.Town == key && ((IsGuard(r.Key) && (!useGateUniform || !IsGateGuard(r.Key)))
                    || (IsGuardClassCustomHolder(r.Key) && (JobUniformKeyOf(world, r.Key) is not { } cjk || !state.JobUniforms.TryGetValue(cjk, out var cju) || cju.Count == 0))));
                if (guards > 0)
                    foreach (var (_, record) in UniformOf(state)) needs[record] = needs.GetValueOrDefault(record) + guards;
            }
            if (useGateUniform)
            {
                int gateGuards = _residents.Count(r => r.Value.Town == key && IsGateGuard(r.Key));
                if (gateGuards > 0)
                    foreach (var (_, record) in gateUniform) needs[record] = needs.GetValueOrDefault(record) + gateGuards;
            }
            if (state.JobUniforms.Count > 0)
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var (id, resident) in _residents)
                {
                    if (resident.Town != key || IsGuard(id)) continue;
                    if (JobUniformKeyOf(world, id) is { } jk && state.JobUniforms.ContainsKey(jk))
                        counts[jk] = counts.GetValueOrDefault(jk) + 1;
                }
                if (state.JobUniforms.ContainsKey(SlaveUniformKey))
                {
                    int slaveCount = _slaves.Count(s => s.Value.Town == key);
                    if (slaveCount > 0) counts[SlaveUniformKey] = slaveCount;
                }
                foreach (var (jk, count) in counts)
                    foreach (var (_, record) in UniformEntries(state.JobUniforms[jk]))
                        needs[record] = needs.GetValueOrDefault(record) + count;
            }
            foreach (var (rec, floor) in state.ItemReserveFloors)
                if (floor > 0) needs[rec] = Math.Max(needs.GetValueOrDefault(rec), floor);
        }
        int humanFood = Math.Max(HumanFoodReserve(key), state?.CategoryReserveFloors.GetValueOrDefault("food") ?? 0);
        int animalOnly = AnimalFoodReserve(world, key);
        int animalFood = animalOnly > 0 ? humanFood + animalOnly : 0;
        int kits = Math.Max(KitReserve(key), state?.CategoryReserveFloors.GetValueOrDefault("medkits") ?? 0);
        int robotKits = Math.Max(RobotKitReserve(world, key), state?.CategoryReserveFloors.GetValueOrDefault("robotkits") ?? 0);
        return new(boxes.Select(b => b.Stock), humanFood, kits, needs, robotKits, animalFood, state is not null ? GoodsFloorsFrom(state) : null);
    }

    /// <summary>
    /// Finds, for every merchant whose shop has <see cref="ShopState.BuySurplus"/> switched on, a town-stock box holding goods the shop sells, has
    /// room for, and can afford at wholesale above the town's reserve. Run in the serial step; the job's checks read the result.
    /// </summary>
    void PlanRestocks(World world)
    {
        _restockFrom.Clear();
        foreach (var (town, state) in LiveTowns(world))
        {
            List<(BuildSite Site, Inventory Stock)>? boxes = null;
            TownReserve? reserve = null;
            foreach (var (holderId, holder) in _holders)
            {
                if (holder.Town != state.Key || holder.Offer != 0 || _restockFrom.ContainsKey(holder.Site)) continue;
                if (!OnShift(holder.Shift, world.GameHours)) continue;
                if (!BuysSurplusAt(holder.Site)) continue;
                if (ShopSquadOf(world, holder.Site) is not { Shop: { } shop } squad || squad.Money <= 0) continue;

                boxes ??= [.. TownStock(world, town.Number)];
                reserve ??= ReserveOf(world, town.Number, state.Key, boxes);
                var sells = SellsAt(holder.Site);
                int surplusPct = SurplusPercent(world, holderId, state.Key);
                Inventory? merchantInv = null;
                var mc = world.LastingIds.Find(new LastingId(holderId));
                if (!mc.IsNone && world.Characters.TryResolveNext(mc, out int mslot) && world.Characters.Cold(mslot) is { Inventory: { } mi })
                    merchantInv = mi;
                foreach (var (site, stock) in boxes)
                {
                    if (IsArmory(site) || IsNeverSellBox(site.Id)) continue;   // the guards' armory and Never sell boxes are never sold from
                    if (stock.Items.Any(i => MerchantMayBuySurplus(i, sells, reserve) && shop.Stock.HasRoomIn("main", i)
                        && (merchantInv is null || HasRoomForItem(merchantInv, i))
                        && WholesalePriceOf(i, surplusPct) <= squad.Money))
                    {
                        _restockFrom[holder.Site] = site.Id;
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// The percent of the usual price a merchant pays the player for town surplus: the wholesale setting, as other mods' decisions adjust it.
    /// </summary>
    int SurplusPercent(World world, ulong merchantLid, string townKey)
    {
        int pct = Math.Clamp(FiefdomSettings.Current.MerchantWholesalePercent, 1, 100);
        return merchantLid != 0 && FiefdomApi.DecisionHooks.Length > 0 ? DecideSurplusPrice(world, townKey, merchantLid, pct) : pct;
    }

    /// <summary>
    /// Wholesale price a merchant pays the player for one unit of <paramref name="item"/> bought from town stock, at <paramref name="pct"/>
    /// percent of its price (<see cref="SurplusPercent"/>).
    /// </summary>
    long WholesalePriceOf(ItemInstance item, int pct) => Math.Max(1, PriceOf(item) * pct / 100);

    /// <summary>
    /// Whether an item is one the counter sells and some of it is above the town's reserve.
    /// </summary>
    static bool Wanted(ItemInstance item, Goods sells, TownReserve reserve) => (KindOf(item) & sells) != 0 && reserve.Spare(item) > 0;

    /// <summary>
    /// Whether a town merchant may buy <paramref name="item"/> from town stock via Buy town surplus: raw food, foul meat, and corpse-marked items
    /// are never bought for resale (even when Food is enabled), leaving them for cooks and animals.
    /// </summary>
    internal static bool MerchantMayBuySurplus(ItemInstance item, Goods sells, TownReserve reserve) =>
        !item.Death && item.ItemFunction != FeedSystem.RawFoodFunction && Wanted(item, sells, reserve);

    /// <summary>
    /// Gives a merchant on shift their counter's job (a mod job: the jobs list names it), or takes it away off shift.
    /// </summary>
    static void GiveMerchantJob(CharacterCold cold, string counter)
    {
        if (cold.Jobs.Any(j => j.Type == (TaskType)MerchantRow && j.Site == counter)) return;
        cold.Jobs.Add(new PermaJob((TaskType)MerchantRow, counter));
        cold.Orders |= CharacterOrders.Jobs;
        DecisionSystem.Request(cold);
    }

    /// <summary>
    /// Registers the merchant's, the food runner's and the kit fetcher's jobs with the chooser.
    /// </summary>
    public void Register(ChooserRegistry chooser)
    {
        chooser.Jobs((TaskType)MerchantRow, new MerchantJob(this));
        chooser.Jobs((TaskType)RunnerRow, new RunnerJob(this));
        chooser.Jobs((TaskType)KitRow, new KitJob(this));
        chooser.Jobs((TaskType)TraderRow, new TraderJob(this));
        chooser.Jobs((TaskType)PatrolRow, new PatrolJob(this));
        chooser.Jobs((TaskType)StewardRow, new StewardJob(this));
        chooser.Jobs((TaskType)GateGuardRow, new GateGuardJob(this));
        chooser.Jobs((TaskType)JailorRow, new JailorJob(this));
        chooser.Jobs((TaskType)SlaveCageRow, new SlaveCageJob(this));
        chooser.Jobs((TaskType)BeastHandlerRow, new HandlerJob(this));
        chooser.Jobs((TaskType)StandPostRow, new StandPostJob(this));
        chooser.Jobs((TaskType)ExecutionRow, new ExecutionJobSource(this));
        chooser.Jobs((TaskType)RestRow, new RestJobSource(this));
        chooser.Jobs((TaskType)UnloadRow, new UnloadJobSource(this));
        chooser.Jobs((TaskType)ButcherRow, new ButcherJobSource(this));
        chooser.Jobs((TaskType)MusterRow, new MusterJob(this));
        chooser.Jobs((TaskType)IncinerateRow, new IncinerateJobSource(this));
        foreach (var kind in FiefdomApi.JobKinds)
            if (kind.JobSource is { } source) chooser.Jobs(kind.Task, source);
    }

    /// <summary>
    /// The goods each merchant carries for their shop: true when <paramref name="cold"/> carries any.
    /// </summary>
    bool CarriesFor(CharacterCold cold, string counter) =>
        !cold.LastingId.IsNone && cold.Inventory is { } inv
        && CarriedItems(inv).Any(p => CarriedUnits(cold.LastingId.Value, p.Item.Record) > 0);

    /// <summary>
    /// The serial part of the merchant's system: keeps merchant squads and faction shops in sync, runs trickle-in outside restocking, plans
    /// optional town-surplus wholesale pickups, yields hungry shopkeepers so they leave their spot to get food, and completes merchant walks.
    /// </summary>
    void StepMerchants(World world)
    {
        SyncMerchantSquads(world);
        StepTrickle(world);
        PlanRestocks(world);
        RefreshCounterSpots(world);
        _merchantFoodBreak.Clear();
        double now = world.GameHours;
        var table = world.Characters;
        foreach (var (id, holder) in _holders)
        {
            if (!IsMerchant(world, holder)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;

            bool needsFoodBreak = _npcMealWalks.ContainsKey(id)
                || (_pay.TryGetValue(id, out var mpay) && mpay.Eating);
            if (!needsFoodBreak && !IsRobot(cold)
                && cold.Medical is { Dead: false, Incapacitated: false, Crawling: false, Fed: <= 0, Hunger: < LocalMealBuyHunger }
                && cold.Inventory is { } minv && CountEdibleFoodUnitsAnywhere(cold, minv) == 0
                && !cold.InCombat && !cold.Fleeing && !cold.IsImprisoned && cold.SlaveState == 0 && cold.CarriedBy.IsNone
                && FindTown(world, holder.Town) is { } mtown)
            {
                needsFoodBreak = CanMerchantAcquireFoodNow(world, mtown, TownOf(holder.Town), id, cold, minv, now);
            }

            if (needsFoodBreak)
            {
                _merchantFoodBreak.Add(id);
                _trips.Remove(id);
                if (cold.Running is { Row: (TaskType)MerchantRow })
                {
                    TaskStart.End(world, slot, TaskEnd.Stopped);
                    DecisionSystem.Request(world, slot);
                }
                continue;
            }

            if (!_trips.TryGetValue(id, out string? target))
            {
                if (_merchantWalkRetry.TryGetValue(id, out long retryAt) && world.Tick >= retryAt)
                {
                    _merchantWalkRetry.Remove(id);
                    DecisionSystem.Request(world, slot);
                }
                if (cold.Running is { Row: (TaskType)MerchantRow } && table.Next[slot].Task == (byte)CharacterTask.Idle
                    && _counterSpots.TryGetValue(holder.Site, out var idlePost))
                    table.Next[slot].Yaw = idlePost.Yaw;
                continue;
            }
            if (cold.Running is not { Row: (TaskType)MerchantRow } || cold.Inventory is not { } inv)
            {
                _trips.Remove(id);
                continue;
            }
            if (world.Buildings.Find(target) is not { } site) continue;
            var at = table.Next[slot].Position;
            bool toCounter = target == holder.Site;
            float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: SiteReach.InBuilding(site));
            Vector3 goalPos = toCounter && _counterSpots.TryGetValue(holder.Site, out var counterPost) ? counterPost.Spot : site.Position;
            float dist = Vector2.Distance(new(at.X, at.Z), new(goalPos.X, goalPos.Z));
            bool sameFloor = MathF.Abs(at.Y - goalPos.Y) <= heightLimit;
            bool walkEnded = table.Next[slot].Task != (byte)CharacterTask.GoTo;
            float arriveReach = toCounter ? (walkEnded ? CounterHoldReach : CounterArriveReach) : BoxReach;
            if (!sameFloor || dist > arriveReach)
            {
                if (walkEnded)
                {
                    _trips.Remove(id);
                    _merchantWalkRetry[id] = world.Tick + MerchantRetryTicks;
                }
                continue;
            }
            _merchantWalkRetry.Remove(id);

            var sells = SellsAt(holder.Site);
            if (toCounter && ShopSquadOf(world, holder.Site) is { Shop: { } shop })
            {
                int moved = 0;
                foreach (var (container, item) in CarriedItems(inv).ToList())
                {
                    int units = Math.Min(item.Quantity, CarriedUnits(id, item.Record));
                    if (units <= 0 || !shop.Stock.HasRoomIn("main", item)) continue;

                    int put = ItemMoves.Move(container, item, units, shop.Stock, null);
                    Carry(id, item.Record, -put);
                    moved += put;
                }
                if (moved > 0)
                {
                    Log($"{_residents.GetValueOrDefault(id)?.Name}: moved {moved} surplus item(s) into shop {target}; shop now {shop.Stock.Items.Count} stack(s)");
                    _dirty = true;
                }
            }
            else if (target != holder.Site && BuysSurplusAt(holder.Site)
                && !IsNeverSellBox(target)
                && world.Machines.Find(target)?.Storage is { } box
                && ShopSquadOf(world, holder.Site) is { Shop: { } shopRoom } squad && squad.Money > 0)
            {
                int town = TownOf(world, site);
                var reserve = ReserveOf(world, town, holder.Town, TownStock(world, town));
                int taken = 0;
                long paid = 0;
                foreach (var item in box.Items.ToList())
                {
                    if (!MerchantMayBuySurplus(item, sells, reserve)) continue;
                    if (!shopRoom.Stock.HasRoomIn("main", item) || !HasRoomForItem(inv, item)) continue;

                    long unitWholesale = WholesalePriceOf(item, SurplusPercent(world, id, holder.Town));
                    int affordable = (int)Math.Min(reserve.Spare(item), squad.Money / unitWholesale);
                    if (affordable <= 0) continue;

                    int units = MoveIntoCarrier(box, item, affordable, inv);
                    if (units <= 0) continue;

                    long cost = unitWholesale * units;
                    squad.Money -= cost;
                    if (FindTownByNumber(world, town) is { } shopTown) AddTownMoney(world, shopTown, cost);
                    else world.Player.Money += cost;
                    Carry(id, item.Record, units);
                    taken += units;
                    paid += cost;
                    reserve.Took(item, units);
                }
                if (taken > 0)
                {
                    world.Machines.Touch();
                    _dirty = true;
                    Log($"{_residents.GetValueOrDefault(id)?.Name}: bought {taken} surplus item(s) from town stock {target} for {paid} cats wholesale (purse now {squad.Money})");
                }
            }

            _trips.Remove(id);
            TaskStart.End(world, slot, TaskEnd.Done);
            DecisionSystem.Request(world, slot);
        }
    }

    /// <summary>
    /// What an inventory holds, for the log: each item's name and units, by name ("nothing" when empty); only <paramref name="section"/> when
    /// given.
    /// </summary>
    static string Contents(Inventory inv, string? section = null)
    {
        var lines = inv.Items.Where(i => section is null || i.Section == section)
            .GroupBy(i => i.Name, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} x{g.Sum(i => i.Quantity)}").ToList();
        return lines.Count == 0 ? "nothing" : string.Join(", ", lines);
    }

    /// <summary>
    /// Refreshes the cached walkable standing spot and facing yaw for every staffed shop counter (on first sight and every five seconds so moved
    /// counters or newly loaded navmesh tiles pick up their exact spot).
    /// </summary>
    void RefreshCounterSpots(World world)
    {
        bool periodic = world.Tick % 150 == 0;
        if (periodic) _counterSpots.Clear();
        foreach (var (_, holder) in _holders)
        {
            if (!IsMerchant(world, holder)) continue;
            if (!periodic && _counterSpots.ContainsKey(holder.Site)) continue;
            if (world.Buildings.Find(holder.Site) is not { Complete: true } counter) continue;
            _counterSpots[holder.Site] = ComputeCounterSpot(world, counter);
        }
    }

    /// <summary>
    /// The floor height at <paramref name="pos"/> without dropping through a furniture cutout onto a lower level (such as a basement):
    /// accepts the navmesh height only when it lies within <see cref="SiteReach.FloorAbove"/> above or below <paramref name="pos"/>, else keeps
    /// <paramref name="pos"/>'s own height.
    /// </summary>
    static float SafeFloorAt(IWalkability walk, Vector3 pos)
    {
        float ground = walk.GroundHeight(pos.X, pos.Z, pos.Y);
        return MathF.Abs(ground - pos.Y) <= SiteReach.FloorAbove ? ground : pos.Y;
    }

    /// <summary>
    /// Computes a walkable standing spot behind <paramref name="counter"/> on its own floor (and inside the same building room when indoors),
    /// preferring any shopkeeper/use node on the counter's building record, then walkable spots on the shopkeeper side (local -Z), then the ends,
    /// and falling back to the front only if behind and both ends are blocked.
    /// </summary>
    (Vector3 Spot, float Yaw) ComputeCounterSpot(World world, BuildSite counter)
    {
        var walk = world.Walkability;
        float floorY = SafeFloorAt(walk, counter.Position);
        bool indoors = SiteReach.InBuilding(counter);
        float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: indoors);
        string? canonParent = indoors ? ResolveCanonicalParentKey(world, counter) : null;
        string? nearRoom = indoors ? walk.InteriorNear(counter.Position, 20f) : null;
        string? roomId = nearRoom is not null && (nearRoom == counter.Parent || nearRoom == canonParent) ? nearRoom : null;
        Func<Vector3, bool>? inRoom = roomId is not null ? p => walk.InteriorNear(p, 4f) == roomId : null;

        if (_data.Db.Find(counter.Record) is { } rec)
        {
            float scale = rec.GetFloat("scale", 1f) is > 0f and var s ? s : 1f;
            foreach (var inst in rec.Instances.Values)
            {
                if (inst.IsCleared || _data.Db.Find(inst.Target) is not { } node || !node.GetBool("is node")) continue;
                int nodeType = node.GetInt("node type", -1);
                if (nodeType is not (0 or 1)) continue;
                var at = counter.Position + Vector3.Transform(inst.Position * scale, counter.Rotation);
                if (!walk.IsOnSurface(at.X, at.Z, floorY)) continue;
                float ny = walk.GroundHeight(at.X, at.Z, floorY);
                if (MathF.Abs(ny - floorY) >= heightLimit) continue;
                var nodeSpot = new Vector3(at.X, ny, at.Z);
                if (inRoom is not null && !inRoom(nodeSpot)) continue;
                float nodeYaw = MathF.Atan2(counter.Position.X - nodeSpot.X, counter.Position.Z - nodeSpot.Z);
                return (nodeSpot, nodeYaw);
            }
        }

        // While the zone's navmesh is still loading, aim directly behind the counter (local -Z) at its own floor height rather than the counter center.
        if (walk.AwaitsMesh(counter.Position.X, counter.Position.Z))
        {
            var behind = counter.Position + Vector3.Transform(new Vector3(0f, 0f, -14f), counter.Rotation);
            behind = behind with { Y = floorY };
            float byaw = MathF.Atan2(counter.Position.X - behind.X, counter.Position.Z - behind.Z);
            return (behind, byaw);
        }

        // Test behind the counter (local -Z, the open shopkeeper side) first, then the side ends, and only fall back to the front (+Z) if all else is blocked.
        ReadOnlySpan<(float X, float Z)> offsets =
        [
            (0f, -13f), (0f, -16f), (-6f, -14f), (6f, -14f),
            (0f, -20f), (-8f, -18f), (8f, -18f), (-12f, -16f), (12f, -16f),
            (0f, -24f), (-10f, -22f), (10f, -22f),
            (-22f, -6f), (22f, -6f), (-22f, 0f), (22f, 0f),
            (0f, 14f), (0f, 18f), (-8f, 16f), (8f, 16f), (0f, 22f),
        ];
        foreach (var (lx, lz) in offsets)
        {
            var at = counter.Position + Vector3.Transform(new Vector3(lx, 0f, lz), counter.Rotation);
            if (!walk.IsOnSurface(at.X, at.Z, floorY)) continue;
            float gy = walk.GroundHeight(at.X, at.Z, floorY);
            if (MathF.Abs(gy - floorY) >= heightLimit) continue;
            var cand = new Vector3(at.X, gy, at.Z);
            if (inRoom is not null && !inRoom(cand)) continue;
            float cyaw = MathF.Atan2(counter.Position.X - cand.X, counter.Position.Z - cand.Z);
            return (cand, cyaw);
        }

        var prefer = counter.Position + Vector3.Transform(new Vector3(0f, 0f, -14f), counter.Rotation);
        var spot = SiteReach.WorkSpot(walk, null, counter, floorY, heightLimit, 28f, prefer, inRoom);
        float dx = counter.Position.X - spot.X, dz = counter.Position.Z - spot.Z;
        float yaw = dx * dx + dz * dz > 1e-4f
            ? MathF.Atan2(dx, dz)
            : MathF.Atan2(Vector3.Transform(Vector3.UnitZ, counter.Rotation).X, Vector3.Transform(Vector3.UnitZ, counter.Rotation).Z);
        return (spot, yaw);
    }

    /// <summary>
    /// Whether the character in <paramref name="slot"/> stands far enough from <paramref name="counter"/>'s standing spot (or on another floor)
    /// to walk back and tend their stall.
    /// </summary>
    bool FarFromCounter(World world, int slot, string counter)
    {
        if (world.Buildings.Find(counter) is not { } site) return false;
        var at = world.Characters.Next[slot].Position;
        var goal = _counterSpots.TryGetValue(counter, out var post) ? post.Spot : site.Position;
        float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: SiteReach.InBuilding(site));
        if (MathF.Abs(at.Y - goal.Y) > heightLimit) return true;
        return Vector2.Distance(new(at.X, at.Z), new(goal.X, goal.Z)) > CounterHoldReach;
    }

    /// <summary>
    /// Starts a merchant's next walk: to the counter with carried surplus goods, else to a town-stock box when buying surplus, else back to their
    /// counter to tend the stall.
    /// </summary>
    void StartMerchant(World world, int slot, int k)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { LastingId.IsNone: false } cold || k >= cold.Jobs.Count || cold.Jobs[k].Site is not { } counter) return;

        bool cooling = _merchantWalkRetry.TryGetValue(cold.LastingId.Value, out long retryTick) && world.Tick < retryTick;
        string? target = cooling ? null
            : CarriesFor(cold, counter) ? counter
            : _restockFrom.GetValueOrDefault(counter)
            ?? (FarFromCounter(world, slot, counter) ? counter : null);
        if (target is null)
        {
            if (world.Buildings.Find(counter) is not { Complete: true }) return;
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)MerchantRow, TaskSource.Job) { Job = k });
            if (_counterSpots.TryGetValue(counter, out var post)) table.Next[slot].Yaw = post.Yaw;
            return;
        }
        if (world.Buildings.Find(target) is not { } site) return;

        Vector3 point;
        if (target == counter)
        {
            if (!_counterSpots.TryGetValue(counter, out var post))
                _counterSpots[counter] = post = ComputeCounterSpot(world, site);
            point = post.Spot;
        }
        else
        {
            float boxFloor = SafeFloorAt(world.Walkability, site.Position);
            float boxHeight = SiteReach.HeightLimit(door: false, inBuilding: SiteReach.InBuilding(site));
            point = SiteReach.WorkSpot(world.Walkability, null, site, boxFloor, boxHeight, BoxReach, table.Next[slot].Position, null);
        }

        var result = TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)MerchantRow, TaskSource.Job)
        {
            Job = k, Point = point, Mode = (byte)Meitou.Simulation.Movement.SpeedMode.Walk,
        });
        if (result == StartResult.Started)
        {
            bool changed = !_trips.TryGetValue(cold.LastingId.Value, out string? prevTrip) || prevTrip != target;
            _trips[cold.LastingId.Value] = target;
            if (changed)
                Log($"{cold.Name}: merchant walk to {site.Name} ({target}): {result}");
        }
        else
        {
            _trips.Remove(cold.LastingId.Value);
            _merchantWalkRetry[cold.LastingId.Value] = world.Tick + MerchantRetryTicks;
            Log($"{cold.Name}: merchant walk to {site.Name} ({target}): {result}");
        }
    }

    /// <summary>
    /// The merchant's job for the decision step: carries surplus goods to the shop, fetches affordable town surplus when enabled, or walks back to
    /// tend the stall during shift.
    /// </summary>
    sealed class MerchantJob(FiefdomSystem owner) : IJobSource
    {
        /// <summary>
        /// Whether the merchant's job <paramref name="k"/> can run now (a pure read).
        /// </summary>
        public DecisionCheck CanRun(World world, int slot, int k)
        {
            var cold = world.Characters.Cold(slot);
            if (cold is null || k >= cold.Jobs.Count || cold.Jobs[k].Site is not { } counter) return DecisionCheck.No("no counter");
            if (!cold.LastingId.IsNone && owner._merchantFoodBreak.Contains(cold.LastingId.Value)) return DecisionCheck.No("getting food");
            if (world.Buildings.Find(counter) is not { Complete: true }) return DecisionCheck.No("counter gone");
            bool cooling = !cold.LastingId.IsNone && owner._merchantWalkRetry.TryGetValue(cold.LastingId.Value, out long retryTick) && world.Tick < retryTick;
            bool needsWalk = !cooling && (owner.CarriesFor(cold, counter) || owner._restockFrom.ContainsKey(counter) || owner.FarFromCounter(world, slot, counter));
            bool hasActiveTrip = !cold.LastingId.IsNone && owner._trips.ContainsKey(cold.LastingId.Value);
            if (cold.Running is { Row: (TaskType)MerchantRow, Source: TaskSource.Job } run && run.Job == k)
            {
                byte task = world.Characters.Next[slot].Task;
                if (hasActiveTrip && task != (byte)CharacterTask.Idle) return DecisionCheck.Runs;
                if (task == (byte)CharacterTask.Idle && !needsWalk) return DecisionCheck.Runs;
            }
            return DecisionCheck.Run;
        }

        /// <summary>
        /// Starts the merchant's next walk.
        /// </summary>
        public void Start(World world, int slot, int k) => owner.StartMerchant(world, slot, k);
    }
}
