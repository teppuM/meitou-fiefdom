using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Batch-toggles Town Stock status across either one specific building (<paramref name="BuildingSite"/> non-empty, setting
/// <see cref="BuildingRule.TownStock"/> on that building) or every storage container in <paramref name="Town"/> (<paramref name="BuildingSite"/>
/// empty, marking every non-armory storage box in the town).
/// </summary>
public sealed record BatchSetTownStock(int Town, string BuildingSite, bool TownStock) : SimCommand, IPausedCommand;

/// <summary>
/// Creates a new custom job in <paramref name="Town"/> from a saved cross-save preset's town-wide duties (networked so multiplayer clients can
/// apply their own local presets deterministically).
/// </summary>
public sealed record ApplyCustomJobPreset(
    int Town,
    string Name,
    int Capacity,
    bool GuardClass,
    bool StewardFills,
    IReadOnlyList<CustomDutyKind> Duties) : SimCommand, IPausedCommand;

/// <summary>
/// Marks or unmarks a Town Stock storage container as Never sell (usable by workers, cooks, and porters, but never sold or exported).
/// </summary>
public sealed record SetBoxNeverSell(string Site, bool NeverSell) : SimCommand, IPausedCommand;

/// <summary>
/// Sets a custom minimum reserve floor (0..99999; 0 reverts to automatic town needs) for a stock pool/category or item record.
/// </summary>
public sealed record SetReserveFloor(int Town, bool IsCategory, string Key, int Floor) : SimCommand, IPausedCommand;

/// <summary>
/// One row of the Economy &amp; Stock tab's Stock &amp; Reserves breakdown: total units in Town Stock, how many are held back by Fiefdom's reserves
/// (auto needs, custom floors, and Never sell boxes), and how many count as exportable surplus.
/// </summary>
public sealed record StockReserveLine(
    string Label,
    string Category,
    int TotalInStock,
    int Reserved,
    int Surplus,
    string Key = "",
    bool IsCategory = false,
    int AutoReserve = 0,
    int CustomFloor = 0,
    int NeverSellHeld = 0);

/// <summary>
/// Per-building storage summary for batch storage controls on the Economy &amp; Stock tab.
/// </summary>
public sealed record BuildingBoxSummary(string SiteId, string Name, int TownStockBoxes, int PrivateBoxes, bool AllTownStockRule);

public sealed partial class FiefdomSystem
{
    bool ApplyStorageBatchCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case BatchSetTownStock batch:
                ApplyBatchSetTownStock(world, batch);
                return true;
            case ApplyCustomJobPreset preset:
                ApplyCustomJobPresetCommand(world, preset);
                return true;
            case SetBoxNeverSell neverSell:
                ApplySetBoxNeverSell(world, neverSell);
                return true;
            case SetReserveFloor floor:
                ApplySetReserveFloor(world, floor);
                return true;
            default:
                return false;
        }
    }

    internal static readonly string[] AllReserveCategoryKeys =
        ["food", "medkits", "robotkits", "Weapons", "Armour", "Robotics", "Drugs", "Bags", "Other"];

    internal static bool IsValidReserveCategoryKey(string key) =>
        Array.IndexOf(AllReserveCategoryKeys, key) >= 0;

    void ApplySetBoxNeverSell(World world, SetBoxNeverSell cmd)
    {
        if (string.IsNullOrEmpty(cmd.Site) || OwnedInTown(world, cmd.Site) is not { } site
            || !StorageRecords.Contains(site.Record) || IsArmory(site) || IsDisposalBox(site.Id))
            return;
        bool changed = cmd.NeverSell ? _neverSellBoxes.Add(site.Id) : _neverSellBoxes.Remove(site.Id);
        if (!changed) return;
        int townNum = TownOf(world, site);
        if (FindTownByNumber(world, townNum) is { } town && KeyOf(town) is { } key)
            TownOf(key).Tell(world.GameHours, $"{ActorPrefix(world, cmd)}{EngineHooks.SiteDisplayName(site)}: Never sell turned {(cmd.NeverSell ? "on" : "off")}");
        Log($"storage {site.Id}: never sell {(cmd.NeverSell ? "on" : "off")}");
        _dirty = true;
    }

    void ApplySetReserveFloor(World world, SetReserveFloor cmd)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (string.IsNullOrEmpty(cmd.Key)) return;
        if (cmd.IsCategory && !IsValidReserveCategoryKey(cmd.Key)) return;
        var state = TownOf(key);
        var dict = cmd.IsCategory ? state.CategoryReserveFloors : state.ItemReserveFloors;
        int clamped = Math.Clamp(cmd.Floor, 0, 99999);
        int prev = dict.GetValueOrDefault(cmd.Key);
        if (prev == clamped) return;
        if (clamped <= 0) dict.Remove(cmd.Key);
        else dict[cmd.Key] = clamped;
        string label = cmd.IsCategory ? ReserveCategoryDisplayLabel(cmd.Key) : DisplayItemName(cmd.Key);
        state.Tell(world.GameHours, clamped <= 0
            ? $"{label} reserve reset to automatic"
            : $"{label} reserve floor set to {clamped}");
        _dirty = true;
    }

    internal static string ReserveCategoryDisplayLabel(string key) => key switch
    {
        "food" => "Food / Meals",
        "medkits" => "First Aid Kits",
        "robotkits" => "Robot Repair Kits",
        "Weapons" => "Weapons",
        "Armour" => "Armor",
        "Robotics" => "Robotics",
        "Drugs" => "Drinks & Drugs",
        "Bags" => "Bags",
        "Other" => "Other",
        _ => key,
    };

    void ApplyBatchSetTownStock(World world, BatchSetTownStock command)
    {
        if (FindTownByNumber(world, command.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);

        if (!string.IsNullOrEmpty(command.BuildingSite))
        {
            if (OwnedInTown(world, command.BuildingSite) is not { } bld || TownOf(world, bld) != town.Number || !RuleRecords.Contains(bld.Record))
                return;
            var rules = _rules.GetValueOrDefault(bld.Id);
            // Protect guardhouse armories from being mass-flipped to Town Stock
            if (command.TownStock && (rules & BuildingRule.Guards) != 0) return;
            rules = command.TownStock ? rules | BuildingRule.TownStock : rules & ~BuildingRule.TownStock;
            if (rules == BuildingRule.None) _rules.Remove(bld.Id);
            else _rules[bld.Id] = rules;
            if (!command.TownStock) PruneNeverSellBoxesOutsideTownStock(world, town.Number);
            state.Tell(world.GameHours, $"{ActorPrefix(world, command)}{(command.TownStock ? "marked all boxes in" : "reverted boxes in")} {EngineHooks.SiteDisplayName(bld)}");
            ResetStoreCache();
            _dirty = true;
            return;
        }

        int changed = 0;
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (!StorageRecords.Contains(site.Record) || IsArmory(site) || IsDisposalBox(site.Id)) continue;
            if (command.TownStock)
            {
                if (!IsTownStock(world, site))
                {
                    _marks[site.Id] = StorageMark.TownStock;
                    changed++;
                }
            }
            else
            {
                if (_marks.Remove(site.Id)) changed++;
            }
        }
        if (!command.TownStock)
        {
            foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
            {
                if (RuleRecords.Contains(site.Record) && (_rules.GetValueOrDefault(site.Id) & BuildingRule.TownStock) != 0)
                {
                    var next = _rules[site.Id] & ~BuildingRule.TownStock;
                    if (next == BuildingRule.None) _rules.Remove(site.Id);
                    else _rules[site.Id] = next;
                    changed++;
                }
            }
            PruneNeverSellBoxesOutsideTownStock(world, town.Number);
        }
        if (changed > 0)
        {
            state.Tell(world.GameHours, $"{ActorPrefix(world, command)}{(command.TownStock ? "marked all town storage boxes as Town stock" : "reverted town storage boxes to private")} ({changed})");
            ResetStoreCache();
            _dirty = true;
        }
    }

    void PruneNeverSellBoxesOutsideTownStock(World world, int townNumber)
    {
        if (_neverSellBoxes.Count == 0) return;
        foreach (var site in GetWorldIndex(world).ForTown(townNumber).CompleteSites)
            if (_neverSellBoxes.Contains(site.Id) && !IsTownStock(world, site))
                _neverSellBoxes.Remove(site.Id);
    }

    void ApplyCustomJobPresetCommand(World world, ApplyCustomJobPreset command)
    {
        if (FindTownByNumber(world, command.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        bool isCity = IsCityProperty(town);
        string cleanName = (command.Name ?? "").Trim();
        if (cleanName.Length == 0) cleanName = "Custom Job";
        if (cleanName.Length > 36) cleanName = cleanName[..36].Trim();

        string id = $"cj{++_serial}";
        var def = new CustomJobDef
        {
            Id = id,
            Town = key,
            Name = cleanName,
            Capacity = Math.Clamp(command.Capacity, 0, 50),
            GuardClass = !isCity && command.GuardClass,
            StewardFills = !isCity && command.StewardFills,
        };
        var seen = new HashSet<CustomDutyKind>();
        if (command.Duties is not null)
        {
            foreach (var kind in command.Duties)
            {
                if (Array.IndexOf(CustomDuty.AllTownWide, kind) < 0 || !seen.Add(kind)) continue;
                if (isCity && !IsAllowedCityCustomDuty(kind)) continue;
                def.Duties.Add(new CustomDuty(kind));
            }
        }
        _customJobs[id] = def;
        TownOf(key).Tell(world.GameHours, $"{ActorPrefix(world, command)}created custom job {def.Name} from preset");
        _dirty = true;
    }

    /// <summary>
    /// Item entry measured across Town Stock containers for <see cref="BuildReserveLines"/>.
    /// </summary>
    internal readonly record struct MeasuredStockItem(
        string Record,
        string Name,
        int Total,
        int NeverSell,
        int AutoReserve,
        int CustomFloor,
        bool IsFood,
        bool IsAnimalFood,
        bool IsFirstAid,
        bool IsRobotKit,
        Goods Kind);

    /// <summary>
    /// Pure helper producing sorted <see cref="StockReserveLine"/> rows from measured town-stock totals and reserves.
    /// Lists the core essentials pools plus every distinct item present or reserved in Town Stock (including zero-auto-reserve items).
    /// </summary>
    internal static List<StockReserveLine> BuildReserveLines(
        int foodTotal,
        int foodAutoKept,
        int foodCustomFloor,
        int foodNeverSell,
        int animalFoodAutoKept,
        int animalFoodTotal,
        int firstAidTotal,
        int firstAidAutoKept,
        int firstAidCustomFloor,
        int firstAidNeverSell,
        int robotKitTotal,
        int robotKitAutoKept,
        int robotKitCustomFloor,
        int robotKitNeverSell,
        bool hasRobots,
        IReadOnlyDictionary<Goods, int>? goodsFloors,
        IReadOnlyDictionary<Goods, int>? goodsTotals,
        IReadOnlyList<MeasuredStockItem> items,
        int humanFoodAutoKept = -1,
        int animalOnlyAutoKept = -1)
    {
        static int CalcSurplus(int total, int neverSell, int autoKept, int customFloor, int poolCap = int.MaxValue)
        {
            int eff = Math.Max(autoKept, customFloor);
            int byFloor = Math.Max(0, total - eff);
            int bySellable = Math.Max(0, total - neverSell);
            return Math.Max(0, Math.Min(Math.Min(byFloor, bySellable), poolCap));
        }

        int hAuto = humanFoodAutoKept >= 0 ? humanFoodAutoKept : foodAutoKept;
        int aOnly = animalOnlyAutoKept >= 0 ? animalOnlyAutoKept : 0;
        int humanFoodEff = Math.Max(hAuto, foodCustomFloor);
        int animalEff = aOnly > 0 ? humanFoodEff + aOnly : animalFoodAutoKept;
        int foodPoolSpare = Math.Max(0, foodTotal - humanFoodEff);
        int animalFeedPoolSpare = animalEff > 0 ? Math.Max(0, animalFoodTotal - animalEff) : int.MaxValue;
        int foodSurplus = CalcSurplus(foodTotal, foodNeverSell, 0, 0, Math.Min(foodPoolSpare, animalFeedPoolSpare));
        int aidEff = Math.Max(firstAidAutoKept, firstAidCustomFloor);
        int aidSurplus = CalcSurplus(firstAidTotal, firstAidNeverSell, firstAidAutoKept, firstAidCustomFloor);
        int aidPoolSpare = Math.Max(0, firstAidTotal - aidEff);
        int robEff = Math.Max(robotKitAutoKept, robotKitCustomFloor);
        int robSurplus = CalcSurplus(robotKitTotal, robotKitNeverSell, robotKitAutoKept, robotKitCustomFloor);
        int robPoolSpare = Math.Max(0, robotKitTotal - robEff);

        var list = new List<StockReserveLine>
        {
            new("Food / Meals", "Essentials", foodTotal, foodTotal - foodSurplus, foodSurplus,
                Key: "food", IsCategory: true, AutoReserve: foodAutoKept, CustomFloor: foodCustomFloor, NeverSellHeld: foodNeverSell),
            new("First Aid Kits", "Medical", firstAidTotal, firstAidTotal - aidSurplus, aidSurplus,
                Key: "medkits", IsCategory: true, AutoReserve: firstAidAutoKept, CustomFloor: firstAidCustomFloor, NeverSellHeld: firstAidNeverSell),
        };
        if (hasRobots || robotKitTotal > 0 || robotKitCustomFloor > 0)
            list.Add(new StockReserveLine("Robot Repair Kits", "Medical", robotKitTotal, robotKitTotal - robSurplus, robSurplus,
                Key: "robotkits", IsCategory: true, AutoReserve: robotKitAutoKept, CustomFloor: robotKitCustomFloor, NeverSellHeld: robotKitNeverSell));

        foreach (var entry in items.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Record, StringComparer.Ordinal))
        {
            int cap = int.MaxValue;
            if (entry.IsFood) cap = Math.Min(cap, foodPoolSpare);
            if (entry.IsAnimalFood) cap = Math.Min(cap, animalFeedPoolSpare);
            if (entry.IsFirstAid) cap = Math.Min(cap, aidPoolSpare);
            if (entry.IsRobotKit) cap = Math.Min(cap, robPoolSpare);
            if (goodsFloors is not null && goodsFloors.TryGetValue(entry.Kind, out int gFloor) && gFloor > 0)
            {
                int gTot = goodsTotals?.GetValueOrDefault(entry.Kind) ?? 0;
                cap = Math.Min(cap, Math.Max(0, gTot - gFloor));
            }
            int surplus = CalcSurplus(entry.Total, entry.NeverSell, entry.AutoReserve, entry.CustomFloor, cap);
            string category = entry.AutoReserve > 0 || entry.CustomFloor > 0 ? "Reserved" : GoodsLabel(entry.Kind);
            list.Add(new StockReserveLine(entry.Name, category, entry.Total, entry.Total - surplus, surplus,
                Key: entry.Record, IsCategory: false, AutoReserve: entry.AutoReserve, CustomFloor: entry.CustomFloor, NeverSellHeld: entry.NeverSell));
        }
        return list;
    }

    static string GoodsLabel(Goods kind) => kind switch
    {
        Goods.Food => "Food",
        Goods.Medicine => "Medicine",
        Goods.Drugs => "Drinks & Drugs",
        Goods.Weapons => "Weapons",
        Goods.Armour => "Armor",
        Goods.Bags => "Bags",
        Goods.Robotics => "Robotics",
        _ => "Other",
    };

    /// <summary>
    /// Computes the Stock &amp; Reserves breakdown for <paramref name="town"/> (called only during <see cref="Detail"/>).
    /// </summary>
    List<StockReserveLine> BuildStockReserveSummary(World world, PlayerTown town, TownState state)
    {
        var table = world.Characters;
        int robotic = 0;
        foreach (var (rid, r) in _residents)
        {
            if (r.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(rid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { } cold) continue;
            if (IsRobot(cold)) robotic++;
        }
        foreach (var (aid, a) in _animals)
        {
            if (a.Town != state.Key) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Cold(aslot) is { } acold && IsRoboticAnimal(acold))
                robotic++;
        }

        int humanFoodKept = HumanFoodReserve(state.Key);
        int animalOnly = AnimalFoodReserve(world, state.Key);
        int foodAutoKept = humanFoodKept + animalOnly;
        int foodCustomFloor = state.CategoryReserveFloors.GetValueOrDefault("food");
        int effectiveHumanFood = Math.Max(humanFoodKept, foodCustomFloor);
        int animalTotalAutoKept = animalOnly > 0 ? effectiveHumanFood + animalOnly : 0;
        int firstAidAutoKept = KitReserve(state.Key);
        int firstAidCustomFloor = state.CategoryReserveFloors.GetValueOrDefault("medkits");
        int robotKitAutoKept = RobotKitReserve(world, state.Key);
        int robotKitCustomFloor = state.CategoryReserveFloors.GetValueOrDefault("robotkits");
        var goodsFloors = GoodsFloorsFrom(state);
        var goodsTotals = new Dictionary<Goods, int>();

        var needs = MachineNeeds(world, town.Number);
        int foodTotal = 0, foodNeverSell = 0, animalFoodTotal = 0;
        int firstAidTotal = 0, firstAidNeverSell = 0;
        int robotKitTotal = 0, robotKitNeverSell = 0;
        var itemMeta = new Dictionary<string, (string Name, int Total, int NeverSell, bool IsFood, bool IsAnimalFood, bool IsFirstAid, bool IsRobotKit, Goods Kind)>(StringComparer.Ordinal);

        foreach (var (site, stock) in TownStock(world, town.Number))
        {
            bool neverSell = IsNeverSellBox(site.Id);
            foreach (var item in stock.Items)
            {
                if (item.Quantity <= 0) continue;
                int qty = item.Quantity;
                bool isFood = item.IsFood;
                bool isAnimalFood = TownReserve.IsAnimalEdibleFood(item);
                bool isAid = TownReserve.IsFirstAidKit(item);
                bool isRob = TownReserve.IsRobotKit(item);
                var kind = KindOf(item);
                goodsTotals[kind] = goodsTotals.GetValueOrDefault(kind) + qty;
                if (isFood) { foodTotal += qty; if (neverSell) foodNeverSell += qty; }
                if (isAnimalFood) animalFoodTotal += qty;
                if (isAid) { firstAidTotal += qty; if (neverSell) firstAidNeverSell += qty; }
                if (isRob) { robotKitTotal += qty; if (neverSell) robotKitNeverSell += qty; }

                if (itemMeta.TryGetValue(item.Record, out var cur))
                {
                    itemMeta[item.Record] = (cur.Name, cur.Total + qty, cur.NeverSell + (neverSell ? qty : 0),
                        cur.IsFood || isFood, cur.IsAnimalFood || isAnimalFood, cur.IsFirstAid || isAid, cur.IsRobotKit || isRob, cur.Kind);
                }
                else
                {
                    itemMeta[item.Record] = (string.IsNullOrEmpty(item.Name) ? DisplayItemName(item.Record) : item.Name,
                        qty, neverSell ? qty : 0, isFood, isAnimalFood, isAid, isRob, kind);
                }
            }
        }

        var allKeys = new SortedSet<string>(itemMeta.Keys, StringComparer.Ordinal);
        allKeys.UnionWith(needs.Keys);
        allKeys.UnionWith(state.ItemReserveFloors.Keys);

        var measured = new List<MeasuredStockItem>(allKeys.Count);
        foreach (string rec in allKeys)
        {
            int autoReq = needs.GetValueOrDefault(rec);
            int customFloor = state.ItemReserveFloors.GetValueOrDefault(rec);
            if (itemMeta.TryGetValue(rec, out var m))
            {
                measured.Add(new MeasuredStockItem(rec, m.Name, m.Total, m.NeverSell, autoReq, customFloor,
                    m.IsFood, m.IsAnimalFood, m.IsFirstAid, m.IsRobotKit, m.Kind));
            }
            else if (autoReq > 0 || customFloor > 0)
            {
                var dkind = _data.Db.Find(rec) is { } drec ? KindOfRecord(drec) : Goods.Other;
                measured.Add(new MeasuredStockItem(rec, DisplayItemName(rec), 0, 0, autoReq, customFloor,
                    false, false, false, false, dkind));
            }
        }

        return BuildReserveLines(foodTotal, foodAutoKept, foodCustomFloor, foodNeverSell,
            animalTotalAutoKept, animalFoodTotal,
            firstAidTotal, firstAidAutoKept, firstAidCustomFloor, firstAidNeverSell,
            robotKitTotal, robotKitAutoKept, robotKitCustomFloor, robotKitNeverSell,
            robotic > 0, goodsFloors, goodsTotals, measured,
            humanFoodAutoKept: humanFoodKept, animalOnlyAutoKept: animalOnly);
    }

    /// <summary>
    /// Summarizes Town Stock vs Private box counts per building in <paramref name="town"/> for batch storage controls.
    /// </summary>
    List<BuildingBoxSummary> BuildBuildingBoxSummaries(World world, PlayerTown town)
    {
        var counts = new Dictionary<string, (string Name, int Stock, int Priv, bool Rule)>(StringComparer.Ordinal);
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (!StorageRecords.Contains(site.Record) || IsArmory(site)) continue;
            bool isStock = IsTownStock(world, site);
            if (ResolveCanonicalParentKey(world, site) is { Length: > 0 } parent && FindParentSiteOrShell(world, site) is { } outer && RuleRecords.Contains(outer.Record))
            {
                var cur = counts.TryGetValue(parent, out var existing)
                    ? existing
                    : (EngineHooks.SiteDisplayName(outer), 0, 0, (_rules.GetValueOrDefault(parent) & BuildingRule.TownStock) != 0);
                counts[parent] = (cur.Item1, cur.Item2 + (isStock ? 1 : 0), cur.Item3 + (isStock ? 0 : 1), cur.Item4);
            }
        }
        var list = new List<BuildingBoxSummary>(counts.Count);
        foreach (var (id, c) in counts)
            list.Add(new BuildingBoxSummary(id, c.Name, c.Stock, c.Priv, c.Rule));
        list.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.SiteId, b.SiteId);
        });
        return list;
    }
}
