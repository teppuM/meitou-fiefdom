using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Fiefdom's task row for seating visitors on open chairs, stools and benches in public buildings (from <see cref="SimulationExtensions.FirstModCode"/> up).
    /// </summary>
    public const int VisitorSitRow = 7314;

    /// <summary>
    /// Fiefdom's visitors' package (in Fiefdom.mod): shopping at the town's counters, sitting about in its public buildings and wandering the
    /// town, all day.
    /// </summary>
    public const string VisitorPackage = "3-Fiefdom.mod";

    /// <summary>
    /// How long, in game hours, visitors stay once in town.
    /// </summary>
    const double VisitHours = 8;

    /// <summary>
    /// The hours visitors take inn beds: from nightfall (<see cref="InnFrom"/>) to before dawn (<see cref="InnUntil"/>); a stay ends at 8 in the
    /// morning.
    /// </summary>
    const double InnFrom = 18, InnUntil = 5;

    /// <summary>
    /// Floor on hours between visitor groups when multiple active merchants increase town draw.
    /// </summary>
    const double MinVisitorHours = 3;

    /// <summary>
    /// Active staffed merchant shops in <paramref name="town"/> whose counter is complete and open to visitors (in a public building or outdoors)
    /// and whose squad has an open faction shop.
    /// </summary>
    IEnumerable<(BuildSite Site, Squad Squad, Inventory Stock)> ActiveMerchantShops(World world, PlayerTown town)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var holder in _holders.Values)
        {
            if (holder.Offer != 0 || !seen.Add(holder.Site)) continue;
            if (world.Buildings.Find(holder.Site) is not { Complete: true } site || site.Owner != town.Owner) continue;
            if (!SellsToVisitors(world, town, site)) continue;
            if (ShopSquadOf(world, holder.Site) is not { Shop: { } shop } squad || LivingIn(world, squad) == 0) continue;
            yield return (site, squad, shop.Stock);
        }
    }

    /// <summary>
    /// Where visitors go in a town: its public building with the most stocked shop goods (from active merchant shops or unstaffed player counters),
    /// or an outdoor stall/counter, else none (they stay at the town's middle).
    /// </summary>
    BuildSite? ShopBuilding(World world, PlayerTown town)
    {
        var scores = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (site, _, stock) in ActiveMerchantShops(world, town))
        {
            if (stock.Items.Count == 0) continue;
            string key = site.Parent ?? site.Id;
            scores[key] = scores.GetValueOrDefault(key) + stock.Items.Count;
        }
        foreach (var (site, stock) in PublicCounters(world, town))
        {
            if (stock.Items.Count == 0) continue;
            string key = site.Parent ?? site.Id;
            scores[key] = scores.GetValueOrDefault(key) + stock.Items.Count;
        }
        return scores.OrderByDescending(static p => p.Value).ThenBy(static p => p.Key, StringComparer.Ordinal)
            .Select(p => world.Buildings.Find(p.Key)).FirstOrDefault();
    }

    /// <summary>
    /// The town's unstaffed player shop counters that sell to visitors, with their goods: complete, and inside a complete public building of the
    /// town or standing outdoors in it (where the placement rule lets furniture stand; such a counter is open while the town is).
    /// </summary>
    IEnumerable<(BuildSite Site, Inventory Stock)> PublicCounters(World world, PlayerTown town)
    {
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (m.Data.Function != ShopCounterFunction || m.Storage is not { } stock) continue;
            if (!SellsToVisitors(world, town, site)) continue;
            yield return (site, stock);
        }
    }

    /// <summary>
    /// Whether <paramref name="building"/> is currently marked open to the public, reading live fixture state first so bought city houses stay
    /// accurate even while paused.
    /// </summary>
    static bool IsBuildingPublic(World world, BuildSite building) =>
        world.Fixtures.PublicOf(building.Id) ?? building.Public;

    /// <summary>
    /// Whether non-faction visitors can enter <paramref name="building"/> (complete, intact, public, and not shut or locked on all doors).
    /// </summary>
    static bool IsBuildingAccessibleToVisitors(World world, BuildSite building) =>
        building is { Complete: true, Destroyed: false, Ruined: false }
        && IsBuildingPublic(world, building)
        && !world.Fixtures.IsShut(building.Id)
        && !world.Fixtures.AllDoorsLocked(building.Id);

    /// <summary>
    /// Whether a counter of the town sells to its visitors: its building is complete, public, unlocked, and in the town, or it stands outdoors in an outpost.
    /// </summary>
    bool SellsToVisitors(World world, PlayerTown town, BuildSite counter) => counter.Parent is not null
        ? FindParentSiteOrShell(world, counter) is { } building
          && IsBuildingAccessibleToVisitors(world, building)
          && TownOf(world, building) == town.Number
        : !IsCityProperty(town) && TownOf(world, counter) == town.Number;

    /// <summary>
    /// Effective visitor draw of <paramref name="town"/>: weighted sum of stocked merchant shops (Specialty 1.25, Mixed 1.0, Overstretched 0.5),
    /// plus the town's open inn contribution (which scales with the town's nightly bed price vs its fair ceiling).
    /// </summary>
    double VisitorDrawOf(World world, PlayerTown town, out int stockedShops)
    {
        double draw = 0;
        stockedShops = 0;
        foreach (var (site, _, stock) in ActiveMerchantShops(world, town))
        {
            if (stock.Items.Count == 0) continue;
            stockedShops++;
            draw += ShopTierOf(SellsAt(site.Id)).DrawWeight;
        }
        bool hasInn = HasOpenInn(world, town);
        string? townKey = KeyOf(town);
        if (hasInn && townKey is not null)
            draw = Math.Max(0.0, draw + InnVisitorDrawDelta(world, town, TownOf(townKey)));
        if ((stockedShops > 0 || hasInn) && townKey is not null)
            draw += SettlementTierVisitorBonus(SettlementTierOfCounts(townKey, stockedShops, hasInn));
        return draw;
    }

    /// <summary>
    /// Expected hours between visitor groups and maximum concurrent visiting groups for <paramref name="town"/>.
    /// </summary>
    (double EveryHours, int MaxConcurrent, int StockedShops) VisitorCadenceOf(World world, PlayerTown town)
    {
        double baseEvery = FiefdomSettings.Current.VisitorHours;
        double draw = VisitorDrawOf(world, town, out int stocked);
        double every = draw > 0 ? Math.Max(MinVisitorHours, baseEvery / (1.0 + 0.35 * draw)) : baseEvery;
        int maxConcurrent = Math.Clamp(1 + (int)Math.Floor(draw / 2.0), 1, 4);
        return (every, maxConcurrent, stocked);
    }

    /// <summary>
    /// Plain summary of how often visitors arrive and how many groups can visit at once, for the Town tab.
    /// </summary>
    string VisitorDrawSummary(World world, PlayerTown town)
    {
        if (!town.Public)
            return "none (outpost is closed to the public; switch the outpost panel to Public to welcome visitors).";
        var (every, maxConcurrent, stocked) = VisitorCadenceOf(world, town);
        bool inn = HasOpenInn(world, town);
        bool playerCounter = PublicCounters(world, town).Any(c => c.Stock.Items.Count > 0);
        if (stocked == 0 && !inn && !playerCounter)
            return "none yet (open a stocked public shop or inn to draw travelers).";
        string hours = every.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        string groupsText = maxConcurrent == 1 ? "1 group at a time" : FiefdomText.Sub($"up to {maxConcurrent} groups at once");
        var parts = new List<string>(2);
        if (stocked > 0) parts.Add(stocked == 1 ? "1 stocked shop" : FiefdomText.Sub($"{stocked} stocked shops"));
        else if (playerCounter) parts.Add("player counter");
        if (inn) parts.Add(KeyOf(town) is { } key ? InnDrawTag(world, town, TownOf(key)) : "open inn");
        // A Sub text, so each player's window shows it in their own language (the view is sent to multiplayer clients as it is).
        return parts.Count == 2
            ? FiefdomText.Sub($"about every {hours} hours, {groupsText} ({parts[0]}, {parts[1]}). Specialty shops add more draw.")
            : FiefdomText.Sub($"about every {hours} hours, {groupsText} ({parts[0]}). Specialty shops add more draw.");
    }

    /// <summary>
    /// Plain summary of local foot traffic and inn availability for a City Property inside an existing NPC settlement.
    /// </summary>
    string CityPropertyVisitorSummary(World world, PlayerTown town)
    {
        int openMerchants = 0;
        foreach (var (site, _, stock) in ActiveMerchantShops(world, town))
            if (stock.Items.Count > 0 && IsCityCounterBuildingOpen(world, site)) openMerchants++;
        bool openPlayerCounter = PublicCounters(world, town).Any(c => c.Stock.Items.Count > 0 && IsCityCounterBuildingOpen(world, c.Site));
        bool openInn = HasOpenInn(world, town);
        string innTag = openInn && KeyOf(town) is { } key ? InnDrawTag(world, town, TownOf(key)) : "open inn";

        if (openMerchants > 0 && openInn)
        {
            string shopPart = openMerchants == 1 ? "1 open shop" : FiefdomText.Sub($"{openMerchants} open shops");
            return FiefdomText.Sub($"City locals visit your {shopPart} and {innTag}.");
        }
        if (openMerchants == 1)
            return "City locals visit your open shop.";
        if (openMerchants > 1)
            return FiefdomText.Sub($"City locals visit your {openMerchants} open shops.");
        if (openPlayerCounter && openInn)
            return FiefdomText.Sub($"City locals can use your open public counter and {innTag}.");
        if (openPlayerCounter)
            return "City locals can shop at your open public counter (turn on Sell to townsfolk on the counter).";
        if (openInn)
            return FiefdomText.Sub($"City locals can rent beds at your {innTag} at night.");

        bool hasPrivateShopOrInn = HasPrivateOrLockedShopOrInn(world, town);
        if (hasPrivateShopOrInn)
            return "none yet (your shop or guest building is Private or locked; set it to Public and unlock its doors).";
        return "none yet (open a public stocked shop counter or mark a public building for Guests).";
    }

    bool HasPrivateOrLockedShopOrInn(World world, PlayerTown town)
    {
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guests) == 0) continue;
            if (FindSiteOrShell(world, id) is { Complete: true, Destroyed: false, Ruined: false } gb
                && TownOf(world, gb) == town.Number
                && !IsBuildingAccessibleToVisitors(world, gb))
                return true;
        }
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (m.Data.Function != ShopCounterFunction || site.Parent is null) continue;
            bool staffedOrStocked = (m.Storage is { Items.Count: > 0 }) || MerchantOf(world, site.Id).HasValue;
            if (!staffedOrStocked) continue;
            if (FindParentSiteOrShell(world, site) is { Complete: true, Destroyed: false, Ruined: false } host
                && !IsBuildingAccessibleToVisitors(world, host))
                return true;
        }
        return false;
    }

    sealed class VisitorShopPlan
    {
        public readonly List<string> CounterIds = [];
        public int NextIndex;
        public int BoughtTotal;
        public long SpentTotal;
        public long PlayerCutTotal;
        public bool TouchedCounters;
        public int StalledWalks;
        public float BestDist3D = float.MaxValue;
        public string TradingTargetId = "";
    }

    readonly SortedDictionary<int, VisitorShopPlan> _visitorShopPlans = [];
    readonly Dictionary<int, double> _visitorShopDoneAt = [];
    readonly Dictionary<string, (Vector3 Spot, float Yaw, long Tick)> _customerCounterSpots = new(StringComparer.Ordinal);

    /// <summary>
    /// Cached walkable standing spot on the customer side of <paramref name="counter"/> on its exact floor and room (refreshed every 150 ticks).
    /// </summary>
    Vector3 CustomerCounterSpot(World world, BuildSite counter)
    {
        if (_customerCounterSpots.TryGetValue(counter.Id, out var cached) && world.Tick - cached.Tick < 150 && world.Tick >= cached.Tick)
            return cached.Spot;
        var (spot, yaw) = ComputeCustomerCounterSpot(world, counter);
        _customerCounterSpots[counter.Id] = (spot, yaw, world.Tick);
        return spot;
    }

    /// <summary>
    /// Computes a walkable standing spot in front of <paramref name="counter"/> (local +Z, the customer side) on its own floor and inside the
    /// same room when indoors, falling back to side ends then behind only when the front is blocked.
    /// </summary>
    (Vector3 Spot, float Yaw) ComputeCustomerCounterSpot(World world, BuildSite counter)
    {
        var walk = world.Walkability;
        float floorY = SafeFloorAt(walk, counter.Position);
        bool indoors = SiteReach.InBuilding(counter);
        float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: indoors);
        string? canonParent = indoors ? ResolveCanonicalParentKey(world, counter) : null;
        string? nearRoom = indoors ? walk.InteriorNear(counter.Position, 20f) : null;
        string? roomId = nearRoom is not null && (nearRoom == counter.Parent || nearRoom == canonParent) ? nearRoom : null;
        Func<Vector3, bool>? inRoom = roomId is not null ? p => walk.InteriorNear(p, 4f) == roomId : null;

        if (walk.AwaitsMesh(counter.Position.X, counter.Position.Z))
        {
            var front = counter.Position + Vector3.Transform(new Vector3(0f, 0f, 14f), counter.Rotation);
            front = front with { Y = floorY };
            float fyaw = MathF.Atan2(counter.Position.X - front.X, counter.Position.Z - front.Z);
            return (front, fyaw);
        }

        ReadOnlySpan<(float X, float Z)> offsets =
        [
            (0f, 14f), (0f, 18f), (-8f, 16f), (8f, 16f),
            (0f, 22f), (-12f, 20f), (12f, 20f),
            (-22f, 6f), (22f, 6f), (-22f, 0f), (22f, 0f),
            (0f, -14f), (0f, -18f), (-8f, -16f), (8f, -16f),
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

        var prefer = counter.Position + Vector3.Transform(new Vector3(0f, 0f, 14f), counter.Rotation);
        var spot = SiteReach.WorkSpot(walk, null, counter, floorY, heightLimit, 28f, prefer, inRoom);
        float dx = counter.Position.X - spot.X, dz = counter.Position.Z - spot.Z;
        float yaw = dx * dx + dz * dz > 1e-4f
            ? MathF.Atan2(dx, dz)
            : MathF.Atan2(-Vector3.Transform(Vector3.UnitZ, counter.Rotation).X, -Vector3.Transform(Vector3.UnitZ, counter.Rotation).Z);
        return (spot, yaw);
    }

    /// <summary>
    /// Walks a visiting group through 1 to 3 stocked shop counters on their exact floor and room. When Fiefdom's own visitor AI package is loaded,
    /// visits only staffed merchant shops here and hands off to the native shopping goal for unstaffed player counters once the plan ends.
    /// </summary>
    void StepVisitorShopping(World world, PlayerTown town, TownState state, SettlerGroup group, Squad squad)
    {
        bool hasVisitorPackage = _data.Db.Find(VisitorPackage) is not null;
        if (!_visitorShopPlans.TryGetValue(group.Serial, out var plan))
        {
            plan = new VisitorShopPlan();
            var candidates = new List<(string SiteId, double Weight)>();
            var seenSites = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (site, _, stock) in ActiveMerchantShops(world, town))
            {
                if (stock.Items.Count == 0 || !seenSites.Add(site.Id)) continue;
                candidates.Add((site.Id, ShopTierOf(SellsAt(site.Id)).DrawWeight));
            }
            if (!hasVisitorPackage)
            {
                foreach (var (site, stock) in PublicCounters(world, town))
                {
                    if (stock.Items.Count == 0 || !seenSites.Add(site.Id)) continue;
                    candidates.Add((site.Id, 1.0));
                }
            }
            bool hasPublicStock = hasVisitorPackage && PublicCounters(world, town).Any(c => c.Stock.Items.Count > 0);
            if (candidates.Count > 0 || hasPublicStock)
            {
                var table = world.Characters;
                double draw = VisitorDrawOf(world, town, out _);
                int aliveMembers = 0;
                foreach (var m in squad.Members)
                    if (table.TryResolveNext(m, out int s) && table.Next[s].Alive && table.Cold(s) is { Medical.Incapacitated: false }) aliveMembers++;
                if (aliveMembers > 0)
                {
                    long purseFloor = (long)(aliveMembers * (500 + 350 * Math.Min(draw, 8.0)));
                    if (squad.Money < purseFloor) squad.Money = purseFloor;
                }
            }
            if (candidates.Count == 0)
            {
                if (!hasVisitorPackage || !hasPublicStock)
                {
                    string emptyName = _data.Db.Find(group.Template)?.Name ?? "travellers";
                    state.Tell(world.GameHours, $"visitors ({emptyName}) found nothing they could buy");
                }
                FinishVisitorShopping(world, group, squad, hasVisitorPackage);
                return;
            }

            ulong countRoll = Rng.Hash(world.Seed, (ulong)(uint)group.Serial, RollPurpose, 0x510B);
            int stopCount = Math.Min(candidates.Count, 1 + (int)(countRoll % 3));
            var ordered = candidates
                .Select((st, idx) =>
                {
                    ulong r = Rng.Hash(world.Seed, ((ulong)(uint)group.Serial * 31) ^ Rng.StableHash(st.SiteId), RollPurpose, 0x510C);
                    return (st.SiteId, Score: Rng.Float(r) * st.Weight, Idx: idx);
                })
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Idx)
                .Take(stopCount);
            foreach (var entry in ordered) plan.CounterIds.Add(entry.SiteId);
            _visitorShopPlans[group.Serial] = plan;
        }

        while (plan.NextIndex < plan.CounterIds.Count)
        {
            string counterId = plan.CounterIds[plan.NextIndex];
            if (!TryResolveStockedCounter(world, town, counterId, includePublic: !hasVisitorPackage, out var counterSite, out var stock, out var merchantSquad))
            {
                plan.NextIndex++;
                plan.StalledWalks = 0;
                plan.BestDist3D = float.MaxValue;
                continue;
            }

            if (LeaderSlot(world, squad) is not { } leaderSlot) return;
            var spot = CustomerCounterSpot(world, counterSite);
            var at = world.Characters.Next[leaderSlot].Position;
            float horizontal = Vector2.Distance(new(at.X, at.Z), new(spot.X, spot.Z));
            float dy = MathF.Abs(at.Y - spot.Y);
            float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: SiteReach.InBuilding(counterSite));
            float dist3D = Vector3.Distance(at, spot);

            if (horizontal <= 45f && dy <= heightLimit)
            {
                foreach (var id in squad.Members)
                    if (world.Characters.TryResolveNext(id, out int s)) StopWalk(world, s);
                VisitorsBuyAtCounter(world, town, state, group, squad, counterId, stock, merchantSquad, plan);
                plan.NextIndex++;
                plan.StalledWalks = 0;
                plan.BestDist3D = float.MaxValue;
                return;
            }

            if (OnOurWalk(world, leaderSlot)) return;

            var cold = world.Characters.Cold(leaderSlot)!;
            if (!FreeToWalk(cold)) return;

            if (plan.BestDist3D == float.MaxValue || dist3D < plan.BestDist3D - Progress)
            {
                plan.BestDist3D = dist3D;
                plan.StalledWalks = 0;
            }
            else
            {
                plan.StalledWalks++;
            }

            if (plan.StalledWalks >= 8)
            {
                Log($"group {group.Serial}: could not reach counter {counterId}; skipping stop");
                plan.NextIndex++;
                plan.StalledWalks = 0;
                plan.BestDist3D = float.MaxValue;
                continue;
            }

            var leaderId = world.Characters.IdOf(leaderSlot);
            world.GiveOrder(leaderId, TaskType.MoveCusOrdered, point: spot);
            _walking.Add(leaderId);
            return;
        }

        if (plan.TouchedCounters) world.Machines.Touch();
        string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
        if (plan.BoughtTotal == 0)
        {
            if (!hasVisitorPackage || !PublicCounters(world, town).Any(c => c.Stock.Items.Count > 0))
                state.Tell(world.GameHours, $"visitors ({name}) found nothing they could buy");
        }
        else if (plan.PlayerCutTotal > 0)
            state.Tell(world.GameHours, plan.BoughtTotal == 1,
                $"visitors ({name}) bought 1 item for {plan.SpentTotal} cats (your cut: {plan.PlayerCutTotal} cats)",
                $"visitors ({name}) bought {plan.BoughtTotal} items for {plan.SpentTotal} cats (your cut: {plan.PlayerCutTotal} cats)");
        else
            state.Tell(world.GameHours, plan.BoughtTotal == 1,
                $"visitors ({name}) bought 1 item for {plan.SpentTotal} cats",
                $"visitors ({name}) bought {plan.BoughtTotal} items for {plan.SpentTotal} cats");
        Log($"group {group.Serial}: bought {plan.BoughtTotal} for {plan.SpentTotal}; purse now {squad.Money}, faction has {TownMoney(world, state.Key)}");
        _visitorShopPlans.Remove(group.Serial);
        FinishVisitorShopping(world, group, squad, hasVisitorPackage);
    }

    bool TryResolveStockedCounter(World world, PlayerTown town, string counterId, bool includePublic,
        out BuildSite site, out Inventory stock, out Squad? merchant)
    {
        foreach (var (msite, msquad, mstock) in ActiveMerchantShops(world, town))
        {
            if (msite.Id != counterId || mstock.Items.Count == 0) continue;
            site = msite;
            stock = mstock;
            merchant = msquad;
            return true;
        }
        if (includePublic)
        {
            foreach (var (psite, pstock) in PublicCounters(world, town))
            {
                if (psite.Id != counterId || pstock.Items.Count == 0) continue;
                site = psite;
                stock = pstock;
                merchant = null;
                return true;
            }
        }
        site = null!;
        stock = null!;
        merchant = null;
        return false;
    }

    void FinishVisitorShopping(World world, SettlerGroup group, Squad squad, bool hasVisitorPackage)
    {
        group.Shopped = true;
        _visitorShopDoneAt[group.Serial] = world.GameHours;
        _dirty = true;
        if (_ai is not null && hasVisitorPackage)
            _ai.Inputs(world, [new ChangeAi(squad.Id, VisitorPackage) { Tick = world.Tick }]);
    }

    /// <summary>
    /// Each living conscious member of <paramref name="squad"/> browses and buys an item at one reached shop counter, preserving decision hooks,
    /// merchant skimming checks, sales cuts, and town events.
    /// </summary>
    void VisitorsBuyAtCounter(World world, PlayerTown town, TownState state, SettlerGroup group, Squad squad,
        string siteId, Inventory stock, Squad? merchantSquad, VisitorShopPlan plan)
    {
        var table = world.Characters;
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
        int memberIdx = 0;

        foreach (var m in squad.Members)
        {
            memberIdx++;
            if (stock.Items.Count == 0) break;
            if (!table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { Medical.Incapacitated: false, Inventory: { } inv }) continue;

            int extraItems = 0;
            for (int pass = 0; pass <= extraItems; pass++)
            {
                if (stock.Items.Count == 0) break;

                var candidates = new List<ItemInstance>();
                foreach (var it in stock.Items)
                {
                    if (PriceOf(it) > squad.Money) continue;
                    var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                    if (inv.HasRoomIn(Carried, sample)) candidates.Add(it);
                }
                if (candidates.Count == 0) break;

                ulong itemRoll = Rng.Hash(world.Seed, (((ulong)(uint)group.Serial * 97 + (ulong)memberIdx) << 32) ^ Rng.StableHash(siteId), RollPurpose, (ulong)(plan.NextIndex * 2 + pass) + 0x510D);
                var item = candidates[(int)(itemRoll % (ulong)candidates.Count)];
                long price = PriceOf(item);
                var one = item.Quantity == 1 ? item : item.WithQuantity(1);
                if (one == item) stock.Remove(item);
                else item.Quantity -= 1;
                inv.AddTo(Carried, one);
                squad.Money -= price;

                if (merchantSquad is not null)
                {
                    long cut = price * cutPercent / 100;
                    ulong? merchantLid = MerchantOf(world, siteId);
                    if (merchantLid is { } dlid && FiefdomApi.DecisionHooks.Length > 0)
                    {
                        var (decidedCut, extra) = DecideSaleSplit(world, state.Key, dlid, price, cut);
                        cut = decidedCut;
                        if (pass == 0) extraItems = Math.Min(extra, 5);
                    }
                    if (CrimeActive && merchantLid is { } mlid && cut >= 2 && CanLogCrime(mlid, CrimeKind.Skimming, world.GameHours)
                        && world.LastingIds.Find(new LastingId(mlid)) is var mcid && !mcid.IsNone
                        && world.Characters.TryResolveNext(mcid, out int ms) && world.Characters.Cold(ms) is { } mc)
                    {
                        int risk = FiefdomApi.HasBehaviorProviders ? ExternalBehaviorOf(world, mlid, state.Key).CrimeRiskPercent : 100;
                        int chance = ScaledCrimeChance(AskCrimeChance(world, mlid, state.Key, CrimeKind.Skimming), risk);
                        ulong skimRoll = Rng.Hash(world.Seed, mlid, RollPurpose, (ulong)world.Tick + 0x5C1BUL);
                        if (chance > 0 && Rng.Int(skimRoll, 1000) < chance)
                        {
                            long skim = cut / 2;
                            cut -= skim;
                            _lastCrimeAt[mlid] = world.GameHours;
                            ReportOrHideCrime(world, town, state, mlid, mc.Name, world.Characters.Next[ms].Position, CrimeKind.Skimming, skim);
                        }
                    }
                    AddTownMoney(world, town, cut);
                    merchantSquad.Money += price - cut;
                    plan.PlayerCutTotal += cut;
                    RecordPlayerCut(state.Key, cut);
                    if (FiefdomApi.HasTownEventListeners)
                        EmitTownEvent(world, FiefdomTownEventKind.SaleMade, state.Key, town.Name, actorLastingId: merchantLid ?? 0,
                            targetLastingId: BuyerLid(table, slot), detail: one.Name, amount: price);
                    Log($"group {group.Serial}: {table.Cold(slot)!.Name} bought {one.Name} from merchant squad {merchantSquad.Id} for {price} (player cut {cut}, merchant purse {merchantSquad.Money})");
                }
                else
                {
                    AddTownMoney(world, town, price);
                    RecordDirectTaking(state.Key, price);
                    if (FiefdomApi.HasTownEventListeners)
                        EmitTownEvent(world, FiefdomTownEventKind.SaleMade, state.Key, town.Name, targetLastingId: BuyerLid(table, slot), detail: one.Name,
                            amount: price);
                    plan.TouchedCounters = true;
                    world.Machines.Touch();
                    Log($"group {group.Serial}: {table.Cold(slot)!.Name} bought {one.Name} from player counter for {price}");
                }

                plan.BoughtTotal++;
                plan.SpentTotal += price;
            }
        }
    }

    /// <summary>
    /// The one way Fiefdom values one of <paramref name="item"/> (what a visitor pays, what a merchant pays for surplus, what stock is worth):
    /// gear (armour, weapons, crossbows, robotic limbs) at the value the game's tooltip shows for its grade and maker; anything else at its
    /// record's value. At least 1. Never read the record's <c>value</c> directly for an item.
    /// </summary>
    long PriceOf(ItemInstance item) => Math.Max(1, item.Type is Meitou.Data.Fcs.FcsRecordType.Armour or Meitou.Data.Fcs.FcsRecordType.Weapon or Meitou.Data.Fcs.FcsRecordType.Crossbow
        or Meitou.Data.Fcs.FcsRecordType.LimbReplacement
        ? (_valueMarket ??= new Meitou.Simulation.Trading.Market(_data, 0)).BaseValue(item)
        : _data.Db.Find(item.Record)?.GetInt("value") ?? 1);

    /// <summary>
    /// A market used only for item values, which do not depend on the world's seed.
    /// </summary>
    Meitou.Simulation.Trading.Market? _valueMarket;

    /// <summary>
    /// Brings visitors to a town open to the public when they are due: up to <c>MaxConcurrent</c> groups at once (scaling with stocked merchant
    /// draw and inns), every so often (shortened by active stocked merchants and inns).
    /// </summary>
    void Visits(World world, PlayerTown town, TownState state)
    {
        double baseEvery = FiefdomSettings.Current.VisitorHours;
        if (!town.Public || baseEvery <= 0) return;

        var (every, maxConcurrent, _) = VisitorCadenceOf(world, town);
        int activeVisits = _groups.Values.Count(g => g.Town == state.Key && g.Visiting && !g.Trading);
        if (activeVisits >= maxConcurrent) return;

        double now = world.GameHours;
        if (double.IsNaN(state.NextVisit))
        {
            ulong roll = Rng.Hash(world.Seed, (ulong)_serial + 1, RollPurpose, 0x7151);
            state.NextVisit = now + every * (0.5 + Rng.Float(roll));
            _dirty = true;
            return;
        }
        if (now < state.NextVisit) return;
        if (Bring(world, town, state, 99, visiting: true))
        {
            ulong roll = Rng.Hash(world.Seed, (ulong)_serial + 7, RollPurpose, 0x7152);
            state.NextVisit = now + every * (0.65 + 0.7 * Rng.Float(roll));
        }
        else
        {
            state.NextVisit = now + every;
        }
    }

    /// <summary>
    /// Whether <paramref name="gameHours"/> falls inside inn check-in hours (<see cref="InnFrom"/> evening through <see cref="InnUntil"/> before dawn).
    /// </summary>
    internal static bool IsInnNightHour(double gameHours)
    {
        double hour = gameHours - Math.Floor(gameHours / 24.0) * 24.0;
        return hour >= InnFrom || hour < InnUntil;
    }

    /// <summary>
    /// The next 08:00 morning game hour after <paramref name="gameHours"/>.
    /// </summary>
    internal static double NextInnMorningHour(double gameHours)
    {
        double morning = Math.Floor(gameHours / 24.0) * 24.0 + 8.0;
        return gameHours >= morning ? morning + 24.0 : morning;
    }

    bool IsInnBuildingOpen(World world, PlayerTown town, string buildingId, out BuildSite building)
    {
        building = null!;
        if (FindSiteOrShell(world, buildingId) is not { } b) return false;
        if (!IsBuildingAccessibleToVisitors(world, b) || TownOf(world, b) != town.Number) return false;
        building = b;
        return true;
    }

    /// <summary>
    /// Complete, public, unlocked buildings in <paramref name="town"/> marked <see cref="BuildingRule.Guests"/> that hold at least one complete
    /// regular bed (excluding skeleton repair beds), with their free bed fixtures (ordered deterministically by building id then bed id).
    /// </summary>
    List<(BuildSite Building, List<Fixture> FreeBeds)> OpenInns(World world, PlayerTown town)
    {
        var inns = new List<(BuildSite Building, List<Fixture> FreeBeds)>();
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guests) == 0) continue;
            if (!IsInnBuildingOpen(world, town, id, out var building)) continue;
            var freeBeds = new List<Fixture>();
            foreach (var site in GetWorldIndex(world).ChildrenOf(id))
            {
                if (site.Ruined || !IsBedAllowedForVisitor(site.Id)) continue;
                if (world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed, Occupant.IsNone: true } bed
                    && bed.Bed.Function != TownBuildings.SkeletonBedFunction)
                    freeBeds.Add(bed);
            }
            if (freeBeds.Count > 0)
            {
                freeBeds.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
                inns.Add((building, freeBeds));
            }
        }
        return inns;
    }

    /// <summary>
    /// Whether <paramref name="town"/> has at least one complete, public, unlocked guest building with a complete regular bed.
    /// </summary>
    bool HasOpenInn(World world, PlayerTown town)
    {
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guests) == 0) continue;
            if (!IsInnBuildingOpen(world, town, id, out _)) continue;
            foreach (var site in GetWorldIndex(world).ChildrenOf(id))
            {
                if (!site.Ruined && IsBedAllowedForVisitor(site.Id)
                    && world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed } bed
                    && bed.Bed.Function != TownBuildings.SkeletonBedFunction)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Checks a visiting group into an open inn for the night: living non-robot members judge the town's nightly bed price against what the
    /// town offers, rent free guest beds at <see cref="InnNightPriceOf(TownState)"/> cats per bed (paid from the group's purse to the player's
    /// money), receive a <see cref="TaskType.UseBed"/> order, and stay until morning.
    /// </summary>
    void VisitorsStayNight(World world, PlayerTown town, TownState state, SettlerGroup group, Squad squad, BuildSite inn, List<Fixture> freeBeds)
    {
        var table = world.Characters;
        var sleepers = new List<CharacterId>();
        foreach (var m in squad.Members)
        {
            if (!table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical.Incapacitated: false } cold || IsRobot(cold)) continue;
            sleepers.Add(m);
        }
        if (sleepers.Count == 0) return;

        int price = InnNightPriceOf(state);
        string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
        if (!VisitorsAcceptInnPrice(world, town, group, squad.Money, sleepers.Count, price))
        {
            state.Tell(world.GameHours, $"visitors ({name}) passed on the {inn.Name} ({price} cats/bed was too steep)");
            Log($"group {group.Serial}: passed on {inn.Name} ({inn.Id}) because {price} cats/bed exceeded their willingness (fair ceiling {FairInnPriceOf(world, town)})");
            return;
        }

        int affordable = price > 0 ? (int)Math.Min(sleepers.Count, squad.Money / price) : sleepers.Count;
        int count = Math.Min(affordable, freeBeds.Count);
        if (count <= 0)
        {
            if (price > 0 && freeBeds.Count > 0)
            {
                state.Tell(world.GameHours, $"visitors ({name}) could not afford the {inn.Name} ({price} cats/bed)");
                Log($"group {group.Serial}: could not afford {inn.Name} ({price} cats/bed, purse {squad.Money})");
            }
            return;
        }

        long paid = (long)count * price;
        if (paid > 0)
        {
            squad.Money -= paid;
            AddTownMoney(world, state.Key, paid);
            RecordDirectTaking(state.Key, paid);
        }
        for (int i = 0; i < count; i++) world.GiveOrder(sleepers[i], TaskType.UseBed, site: freeBeds[i].Id);

        double now = world.GameHours;
        double morning = Math.Floor(now / 24.0) * 24.0 + 8.0;
        if (now >= morning) morning += 24.0;   // checked in in the evening: the next morning; after midnight: this morning
        double baseLeave = double.IsNaN(group.LeaveAt) ? group.ArrivedAt + VisitHours : group.LeaveAt;
        group.LeaveAt = Math.Max(baseLeave, morning);

        string cost = paid > 0 ? $"{paid} cats" : "free";
        state.Tell(now, count == 1, $"visitors ({name}) stayed the night at the {inn.Name} (1 bed, {cost})", $"visitors ({name}) stayed the night at the {inn.Name} ({count} beds, {cost})");
        Log($"group {group.Serial}: {count} visitor(s) rented beds at {inn.Name} ({inn.Id}) for {paid} cats; leaving at {group.LeaveAt:0.0}h");
    }

    /// <summary>
    /// Moves one visiting group on: on its way, walks its leader in once it is in the world; in town, it runs the visitors' package until its
    /// stay is over, shops, optionally rents beds for the night in a public guest building, then gets its own package back and goes on.
    /// </summary>
    void StepVisit(World world, SettlerGroup group)
    {
        double now = world.GameHours;
        var state = TownOf(group.Town);
        if (FindTown(world, group.Town) is not { } town || !town.Public)
        {
            EndVisit(world, group, state, "turned back: the town is not open to the public");
            return;
        }
        if (PlatoonOf(world, group) is not { Dead: false } p)
        {
            _visitorShopPlans.Remove(group.Serial);
            _visitorShopDoneAt.Remove(group.Serial);
            _groups.Remove(group.Serial);
            _platoons.Remove(group.Serial);
            state.NextVisit = double.NaN;
            return;
        }

        var squad = p.State == PlatoonState.Loaded ? world.Squads.Find(p.SquadId) : null;
        if (group.Stage == GroupStage.Travelling)
        {
            if (now - group.Since > TravelHours)
            {
                EndVisit(world, group, state, "gave up on the way");
                return;
            }
            if (squad is null || !Arrived(world, town, group, squad)) return;

            group.Stage = GroupStage.Waiting;
            group.ArrivedAt = now;
            group.LeaveAt = now + VisitHours;
            group.Walks = 0;
            _lastDistance.Remove(group.Serial);
            foreach (var id in squad.Members)
                if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
            group.Package = squad.Ai?.Current?.Id ?? "";
            if (group.Trading && _ai is not null && _data.Db.Find(VisitorPackage) is not null)
                _ai.Inputs(world, [new ChangeAi(squad.Id, VisitorPackage) { Tick = world.Tick }]);
            string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
            state.Tell(now, group.Trading, $"a caravan ({name}) came to trade", $"visitors ({name}) came to town");
            EmitTownEvent(world, FiefdomTownEventKind.VisitorGroupArrived, state.Key, town.Name, detail: name);
            Log($"group {group.Serial}: visitors in {town.Name}, package {group.Package} -> {(group.Trading ? VisitorPackage : "shopping first")}, squad {squad.Id} of {squad.Members.Count}, purse {squad.Money}");
            _dirty = true;
            return;
        }
        double leaveAt = double.IsNaN(group.LeaveAt) ? group.ArrivedAt + VisitHours : group.LeaveAt;
        if (now > leaveAt)
        {
            EndVisit(world, group, state, "finished their visit and went on");
            return;
        }
        if (squad is null) return;
        if (group.Trading)
        {
            StepTradingVisit(world, town, state, group, squad);
            return;
        }
        if (!group.Shopped)
        {
            StepVisitorShopping(world, town, state, group, squad);
            return;
        }
        if (!group.StayedNight)
        {
            // Visitors take beds for the night only: by day a group whose visit ends before nightfall goes on as usual, and one still in town
            // at nightfall goes to the inn then.
            double hour = now - Math.Floor(now / 24.0) * 24.0;
            bool night = hour >= InnFrom || hour < InnUntil;
            if (!night && leaveAt > Math.Floor(now / 24.0) * 24.0 + InnFrom && HasOpenInn(world, town))
            {
                SeatVisitors(world, town, group, squad);
                return;
            }
            List<(BuildSite Building, List<Fixture> FreeBeds)> inns = night ? OpenInns(world, town) : [];
            if (inns.Count == 0)
            {
                group.StayedNight = true;
                _dirty = true;
                SeatVisitors(world, town, group, squad);
                return;
            }
            StandVisitors(world, squad);
            var chosen = inns[0];
            if (!Arrived(world, town, group, squad, new System.Numerics.Vector2(chosen.Building.Position.X, chosen.Building.Position.Z), 80)) return;
            foreach (var id in squad.Members)
                if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
            VisitorsStayNight(world, town, state, group, squad, chosen.Building, chosen.FreeBeds);
            group.StayedNight = true;
            _dirty = true;
            return;
        }
        SeatVisitors(world, town, group, squad);
    }

    /// <summary>
    /// Complete, standing player-owned furniture in <paramref name="town"/> that stands inside a complete public building (or outdoors in the
    /// public town); <see cref="ProductionSystem.CanSit"/> filters to chairs, stools and thrones and checks doors and occupancy.
    /// </summary>
    List<(BuildSite Site, bool Indoors)> PublicSeats(World world, PlayerTown town)
    {
        var list = new List<(BuildSite Site, bool Indoors)>();
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (!SeatRecords.Contains(site.Record) || _cosmeticPosts.Contains(site.Id)) continue;
            if (site.Parent is not null)
            {
                if (FindParentSiteOrShell(world, site) is not { } host || !IsBuildingAccessibleToVisitors(world, host)) continue;
                list.Add((site, true));
            }
            else if (site.Public && !IsCityProperty(town))
            {
                list.Add((site, false));
            }
        }
        return list;
    }

    /// <summary>
    /// Seats idle visitors on open chairs, stools or benches in the town's public buildings (preferring indoors over outdoors, then nearest
    /// seat, tie-broken by building id). Skips anyone already seated on <see cref="VisitorSitRow"/>, in bed, on an order, or held by another
    /// system.
    /// </summary>
    void SeatVisitors(World world, PlayerTown town, SettlerGroup group, Squad squad)
    {
        if (_production is null) return;
        // When the town has a stocked unstaffed player shop counter, hold off seating visitors briefly after handoff to VisitorPackage so
        // native Shopping (118) can run first without being preempted by chair seating.
        if (_visitorShopDoneAt.TryGetValue(group.Serial, out double shopDoneAt)
            && world.GameHours - shopDoneAt < 0.75
            && PublicCounters(world, town).Any(c => c.Stock.Items.Count > 0))
            return;
        var table = world.Characters;
        List<(BuildSite Site, bool Indoors)>? seats = null;

        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;
            if (cold.Running is { Row: (TaskType)VisitorSitRow } && table.Next[slot].Task == (byte)CharacterTask.Operate) continue;
            if (cold.InCombat || cold.Medical is { Incapacitated: true } || !cold.Carrying.IsNone || cold.OrderQueue.Count > 0
                || cold.Ai is { Behaviour: AiBehaviour.Shop }
                || table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.InSomething == HeldState.Bed || PlayerOrders.Holds(world, slot)) continue;
            if (table.Next[slot].Task != (byte)CharacterTask.Idle && !AiSystem.Holds(in table.Next[slot], cold)) continue;

            seats ??= PublicSeats(world, town);
            if (seats.Count == 0) return;

            var pos = table.Next[slot].Position;
            BuildSite? best = null;
            bool bestIndoors = false;
            float bestD2 = float.MaxValue;
            foreach (var (site, indoors) in seats)
            {
                if (best is not null && bestIndoors && !indoors) continue;
                float d2 = System.Numerics.Vector3.DistanceSquared(pos, site.Position);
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
            if (best is null) continue;
            if (_production.SitOn(world, slot, best.Id, (TaskType)VisitorSitRow, TaskSource.Goal) == SeatAnswer.Seated)
                Log($"group {group.Serial}: {cold.Name} took a seat at {best.Name} ({best.Id})");
        }
    }

    /// <summary>
    /// Stands up any visitors currently seated on <see cref="VisitorSitRow"/> so they can walk to an inn or leave town.
    /// </summary>
    static void StandVisitors(World world, Squad squad)
    {
        var table = world.Characters;
        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { Running.Row: (TaskType)VisitorSitRow }) continue;
            TaskStart.End(world, slot, TaskEnd.Stopped);
        }
    }

    /// <summary>
    /// Ends a visit: wakes any sleeping visitors, stands up any seated visitors, gives the group its own package back (when it was in the world) and gives it back to the population.
    /// </summary>
    void EndVisit(World world, SettlerGroup group, TownState state, string reason)
    {
        _visitorShopDoneAt.Remove(group.Serial);
        if (_visitorShopPlans.Remove(group.Serial, out var aborted) && aborted.BoughtTotal > 0)
        {
            if (aborted.TouchedCounters) world.Machines.Touch();
            string vname = _data.Db.Find(group.Template)?.Name ?? "travellers";
            if (aborted.PlayerCutTotal > 0)
                state.Tell(world.GameHours, aborted.BoughtTotal == 1,
                    $"visitors ({vname}) bought 1 item for {aborted.SpentTotal} cats (your cut: {aborted.PlayerCutTotal} cats)",
                    $"visitors ({vname}) bought {aborted.BoughtTotal} items for {aborted.SpentTotal} cats (your cut: {aborted.PlayerCutTotal} cats)");
            else
                state.Tell(world.GameHours, aborted.BoughtTotal == 1,
                    $"visitors ({vname}) bought 1 item for {aborted.SpentTotal} cats",
                    $"visitors ({vname}) bought {aborted.BoughtTotal} items for {aborted.SpentTotal} cats");
        }
        if (PlatoonOf(world, group) is { State: PlatoonState.Loaded } p && world.Squads.Find(p.SquadId) is { } squad)
        {
            // Clear every visitor's order queue, wake sleepers, stand seated visitors, and stop any stuck UseBed walk before restoring their AI package.
            var table = world.Characters;
            foreach (var id in squad.Members)
            {
                if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold) continue;
                cold.OrderQueue.Clear();
                if (cold.InSomething == HeldState.Bed) world.Fixtures.GetOutOfBed(world, id);
                TaskStart.End(world, slot, TaskEnd.Stopped);
            }

            if ((group.Shopped || group.Trading) && _ai is not null && group.Package.Length > 0 && _data.Db.Find(group.Package) is not null)
            {
                _ai.Inputs(world, [new ChangeAi(squad.Id, group.Package) { Tick = world.Tick }]);
                Log($"group {group.Serial}: back on its own package {group.Package}, purse {squad.Money}");
            }
        }
        Release(world, group, state, reason);
    }

    /// <summary>
    /// A trader caravan in town: walks to the shops and trades with the merchants once, then waits about there and leaves two hours later.
    /// </summary>
    void StepTradingVisit(World world, PlayerTown town, TownState state, SettlerGroup group, Squad squad)
    {
        if (group.Shopped) return;
        var targetCounter = ActiveMerchantShops(world, town).Where(s => s.Stock.Items.Count > 0).Select(s => s.Site).FirstOrDefault()
            ?? PublicCounters(world, town).Where(c => c.Stock.Items.Count > 0).Select(c => c.Site).FirstOrDefault();
        if (targetCounter is not null)
        {
            if (LeaderSlot(world, squad) is not { } leaderSlot) return;
            var spot = CustomerCounterSpot(world, targetCounter);
            var at = world.Characters.Next[leaderSlot].Position;
            float horizontal = Vector2.Distance(new(at.X, at.Z), new(spot.X, spot.Z));
            float dy = MathF.Abs(at.Y - spot.Y);
            float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: SiteReach.InBuilding(targetCounter));
            if (horizontal > 45f || dy > heightLimit)
            {
                if (!OnOurWalk(world, leaderSlot))
                {
                    var cold = world.Characters.Cold(leaderSlot)!;
                    if (!FreeToWalk(cold)) return;
                    if (!_visitorShopPlans.TryGetValue(group.Serial, out var tplan))
                        _visitorShopPlans[group.Serial] = tplan = new VisitorShopPlan();
                    if (tplan.TradingTargetId != targetCounter.Id)
                    {
                        tplan.TradingTargetId = targetCounter.Id;
                        tplan.BestDist3D = float.MaxValue;
                        tplan.StalledWalks = 0;
                    }
                    float dist3D = Vector3.Distance(at, spot);
                    if (tplan.BestDist3D == float.MaxValue || dist3D < tplan.BestDist3D - Progress)
                    {
                        tplan.BestDist3D = dist3D;
                        tplan.StalledWalks = 0;
                    }
                    else
                    {
                        tplan.StalledWalks++;
                    }
                    if (tplan.StalledWalks < 8)
                    {
                        var leaderId = world.Characters.IdOf(leaderSlot);
                        world.GiveOrder(leaderId, TaskType.MoveCusOrdered, point: spot);
                        _walking.Add(leaderId);
                        return;
                    }
                }
                else
                {
                    return;
                }
            }
            _visitorShopPlans.Remove(group.Serial);
            foreach (var id in squad.Members)
                if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
        }
        else if (ShopBuilding(world, town) is { } shop)
        {
            if (!Arrived(world, town, group, squad, new Vector2(shop.Position.X, shop.Position.Z), 80)) return;
            foreach (var id in squad.Members)
                if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
        }
        bool leader = LeaderOf(world, squad, out _, out ulong lid);
        Log($"group {group.Serial}: caravan at the shops; leader {(leader ? lid.ToString() : "none up")}, goods {(squad.Shop is { } goods ? goods.Stock.Items.Count.ToString() : "none")}, purse {squad.Money}");
        if (leader) CaravanTrade(world, town, state, squad, lid);
        group.Shopped = true;
        group.StayedNight = true;
        double leaveAt = double.IsNaN(group.LeaveAt) ? group.ArrivedAt + VisitHours : group.LeaveAt;
        group.LeaveAt = Math.Min(leaveAt, world.GameHours + 2);
        _dirty = true;
    }

    /// <summary>
    /// A buyer's lasting id for a sale report, or 0 when they have none.
    /// </summary>
    static ulong BuyerLid(CharacterTable table, int slot) =>
        table.Cold(slot) is { LastingId.IsNone: false } buyer ? buyer.LastingId.Value : 0;

    sealed class CityShopperPlan
    {
        public CharacterId Buyer;
        public int SquadId;
        public string CounterId = "";
        public long StartedTick;
        public int StalledWalks;
        public float BestDist3D = float.MaxValue;
        public ulong RollKey;
    }

    readonly SortedDictionary<string, CityShopperPlan> _cityShopperPlans = new(StringComparer.Ordinal);

    void CancelCityPropertyShopper(World world, string townKey)
    {
        if (_cityShopperPlans.Remove(townKey, out var plan))
            StopCityShopperWalk(world, plan.Buyer);
    }

    void StopCityShopperWalk(World world, CharacterId id)
    {
        bool wasOurs = _walking.Remove(id);
        if (!wasOurs || id.IsNone) return;
        if (!world.Characters.TryResolveNext(id, out int slot) || world.Characters.Cold(slot) is not { } cold) return;
        bool moveQueued = cold.OrderQueue.Front is { IsMove: true };
        bool moveRunning = cold.Running is { Row: TaskType.MoveCusOrdered, Source: TaskSource.Order };
        if (moveQueued) cold.OrderQueue.Clear();
        if ((PlayerOrders.Holds(world, slot) && moveQueued) || moveRunning)
        {
            TaskStart.End(world, slot, TaskEnd.Stopped);
            DecisionSystem.Request(world, slot);
        }
    }

    bool IsCityCounterBuildingOpen(World world, BuildSite counter) =>
        FindParentSiteOrShell(world, counter) is { } host && IsBuildingAccessibleToVisitors(world, host);

    /// <summary>
    /// Draws existing non-hostile local shoppers and passersby already inside a non-player city to stocked, staffed public Fiefdom shop counters
    /// inside an owned City Property, without spawning outside visitor platoons. Unstaffed player counters remain on the engine's native shopping goal.
    /// </summary>
    void StepCityPropertyShoppers(World world, PlayerTown town, TownState state)
    {
        double baseEvery = FiefdomSettings.Current.VisitorHours;
        if (baseEvery <= 0)
        {
            CancelCityPropertyShopper(world, state.Key);
            return;
        }

        double now = world.GameHours;
        var table = world.Characters;

        if (_cityShopperPlans.TryGetValue(state.Key, out var active))
        {
            if (active.Buyer.IsNone
                || !table.TryResolveNext(active.Buyer, out int slot)
                || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false }, Inventory: not null } cold
                || cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0
                || !cold.CarriedBy.IsNone || !cold.Carrying.IsNone
                || IsHumanFaction(world, cold.Faction) || IsLiveEnemy(cold.Faction, town.Owner)
                || (_aggro is not null && (_aggro.Relations.IsHostile(cold.Faction, town.Owner) || _aggro.Relations.AtWar(cold.Faction, town.Owner)))
                || world.Squads.Find(cold.SquadId) is not { Dead: false, Shop: null } sq
                || sq.Ai?.Contract is not null
                || !TryResolveStockedCounter(world, town, active.CounterId, includePublic: false, out var counterSite, out var stock, out var merchantSquad)
                || merchantSquad is null
                || !IsCityCounterBuildingOpen(world, counterSite)
                || world.Tick - active.StartedTick > 3600)
            {
                CancelCityPropertyShopper(world, state.Key);
                return;
            }

            var spot = CustomerCounterSpot(world, counterSite);
            var at = table.Next[slot].Position;
            float horizontal = Vector2.Distance(new(at.X, at.Z), new(spot.X, spot.Z));
            float dy = MathF.Abs(at.Y - spot.Y);
            float heightLimit = SiteReach.HeightLimit(door: false, inBuilding: SiteReach.InBuilding(counterSite));
            float dist3D = Vector3.Distance(at, spot);

            if (horizontal <= 45f && dy <= heightLimit)
            {
                StopCityShopperWalk(world, active.Buyer);
                _cityShopperPlans.Remove(state.Key);
                CityShopperBuysAtCounter(world, town, state, active, sq, slot, spot, heightLimit, counterSite.Id, stock, merchantSquad);
                var (everyNext, _, _) = VisitorCadenceOf(world, town);
                ulong nextRoll = Rng.Hash(world.Seed, active.RollKey ^ 0x7159UL, RollPurpose, 0x7159);
                state.NextVisit = now + everyNext * (0.65 + 0.7 * Rng.Float(nextRoll));
                _dirty = true;
                return;
            }

            if (OnOurWalk(world, slot)) return;
            if (!FreeToWalk(cold)) return;

            if (active.BestDist3D == float.MaxValue || dist3D < active.BestDist3D - Progress)
            {
                active.BestDist3D = dist3D;
                active.StalledWalks = 0;
            }
            else
            {
                active.StalledWalks++;
            }

            if (active.StalledWalks >= 6)
            {
                Log($"{town.Name}: city shopper {cold.Name} could not reach counter {active.CounterId}; cancelling visit");
                CancelCityPropertyShopper(world, state.Key);
                state.NextVisit = now + 1.0;
                _dirty = true;
                return;
            }

            world.GiveOrder(active.Buyer, TaskType.MoveCusOrdered, point: spot);
            _walking.Add(active.Buyer);
            return;
        }

        List<(BuildSite Site, double Weight)>? stocked = null;
        foreach (var (site, _, stock) in ActiveMerchantShops(world, town))
        {
            if (stock.Items.Count == 0 || !IsCityCounterBuildingOpen(world, site)) continue;
            (stocked ??= []).Add((site, ShopTierOf(SellsAt(site.Id)).DrawWeight));
        }
        if (stocked is not { Count: > 0 }) return;

        bool hurried = _hurry.Remove(state.Key);
        var (every, _, _) = VisitorCadenceOf(world, town);
        ulong baseRollKey = Rng.StableHash(state.Key) ^ (ulong)(uint)Math.Max(1, world.Tick);
        if (hurried)
        {
            state.NextVisit = now;
            _dirty = true;
        }
        else if (double.IsNaN(state.NextVisit))
        {
            ulong initRoll = Rng.Hash(world.Seed, baseRollKey, RollPurpose, 0x7157);
            state.NextVisit = now + Math.Min(1.5, every * (0.1 + 0.15 * Rng.Float(initRoll)));
            _dirty = true;
            return;
        }
        if (now < state.NextVisit) return;

        double totalWeight = 0;
        foreach (var (_, w) in stocked) totalWeight += Math.Max(0.1, w);
        ulong pickRoll = Rng.Hash(world.Seed, baseRollKey, RollPurpose, 0x7158);
        double pickVal = Rng.Float(pickRoll) * totalWeight;
        BuildSite chosenCounter = stocked[^1].Site;
        foreach (var (site, w) in stocked)
        {
            if ((pickVal -= Math.Max(0.1, w)) <= 0)
            {
                chosenCounter = site;
                break;
            }
        }

        if (PickCityPropertyShopper(world, town, chosenCounter) is not { } shopper)
        {
            state.NextVisit = now + 0.5;
            _dirty = true;
            return;
        }

        double draw = VisitorDrawOf(world, town, out _);
        long purseFloor = (long)(500 + 350 * Math.Min(draw, 8.0));
        if (shopper.Squad.Money < purseFloor) shopper.Squad.Money = purseFloor;

        var targetSpot = CustomerCounterSpot(world, chosenCounter);
        var plan = new CityShopperPlan
        {
            Buyer = shopper.Id,
            SquadId = shopper.Squad.Id,
            CounterId = chosenCounter.Id,
            StartedTick = world.Tick,
            RollKey = baseRollKey,
        };
        _cityShopperPlans[state.Key] = plan;
        world.GiveOrder(shopper.Id, TaskType.MoveCusOrdered, point: targetSpot);
        _walking.Add(shopper.Id);
        Log($"{town.Name}: local shopper {shopper.Name} ({shopper.Squad.Id}) walking to city counter {chosenCounter.Id} (purse {shopper.Squad.Money})");
    }

    (CharacterId Id, Squad Squad, string Name)? PickCityPropertyShopper(World world, PlayerTown town, BuildSite counterSite)
    {
        HashSet<int>? trackedGroupSquads = null;
        if (_groups.Count > 0)
        {
            foreach (var g in _groups.Values)
                if (PlatoonOf(world, g) is { State: PlatoonState.Loaded } p)
                    (trackedGroupSquads ??= []).Add(p.SquadId);
        }
        if (_cityShopperPlans.Count > 0)
        {
            foreach (var p in _cityShopperPlans.Values)
                if (p.SquadId >= 0)
                    (trackedGroupSquads ??= []).Add(p.SquadId);
        }

        var table = world.Characters;
        var counterPos2 = new Vector2(counterSite.Position.X, counterSite.Position.Z);
        const float maxSearchDistSq = 2200f * 2200f;

        CharacterId bestId = CharacterId.None;
        Squad? bestSquad = null;
        string bestName = "";
        bool bestIsShopBehaviour = false;
        float bestD2 = float.MaxValue;
        ulong bestTie = ulong.MaxValue;

        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Next[s].Task == (byte)CharacterTask.Sleep) continue;
            if (table.Cold(s) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false }, Inventory: not null } cold) continue;
            if (cold.Faction < 0 || IsHumanFaction(world, cold.Faction) || SquadRegistry.IsAnimal(cold)) continue;
            if (cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0) continue;
            if (!cold.CarriedBy.IsNone || !cold.Carrying.IsNone || cold.InSomething != HeldState.None) continue;
            if (cold.OrderQueue.Count > 0 || cold.Jobs.Count > 0) continue;
            if (cold.Ai?.Behaviour is not (AiBehaviour.Shop or AiBehaviour.TownNode or AiBehaviour.Relax or AiBehaviour.ToTown)) continue;
            if (cold.NpcClass is Meitou.Data.Gameplay.FundamentalType.LawEnforcement or Meitou.Data.Gameplay.FundamentalType.Military) continue;
            if (!string.IsNullOrEmpty(cold.RecordId) && _data.Db.Find(cold.RecordId) is { } charRec
                && (charRec.GetBool("unique") || charRec.GetBool("is trader")))
                continue;
            if (IsLiveEnemy(cold.Faction, town.Owner)) continue;
            if (_aggro is not null && (_aggro.Relations.IsHostile(cold.Faction, town.Owner) || _aggro.Relations.AtWar(cold.Faction, town.Owner))) continue;

            var cid = table.IdOf(s);
            if (cid.IsNone || _walking.Contains(cid)) continue;

            if (world.Squads.Find(cold.SquadId) is not { Dead: false, Shop: null } sq) continue;
            if (sq.Ai?.Contract is not null || sq.ModTags.ContainsKey(ModId)) continue;
            if (trackedGroupSquads is not null && trackedGroupSquads.Contains(sq.Id)) continue;
            if (sq.TemplateId is { Length: > 0 } stid && _data.Db.Find(stid) is { } tmplRec
                && (tmplRec.GetBool("is trader") || tmplRec.GetReferences("vendors").Count > 0))
                continue;

            var pos = table.Next[s].Position;
            if (!InTown(world, pos, town)) continue;
            float d2 = Vector2.DistanceSquared(new(pos.X, pos.Z), counterPos2);
            if (d2 > maxSearchDistSq) continue;

            bool isShop = cold.Ai.Behaviour == AiBehaviour.Shop;
            ulong tie = !cold.LastingId.IsNone ? cold.LastingId.Value : (ulong)(uint)s;
            bool better = bestSquad is null
                || (isShop && !bestIsShopBehaviour)
                || (isShop == bestIsShopBehaviour && (d2 < bestD2 - 1f || (MathF.Abs(d2 - bestD2) <= 1f && tie < bestTie)));
            if (better)
            {
                bestId = cid;
                bestSquad = sq;
                bestName = cold.Name;
                bestIsShopBehaviour = isShop;
                bestD2 = d2;
                bestTie = tie;
            }
        }

        return bestSquad is not null ? (bestId, bestSquad, bestName) : null;
    }

    void CityShopperBuysAtCounter(World world, PlayerTown town, TownState state, CityShopperPlan plan, Squad squad,
        int primarySlot, Vector3 counterSpot, float heightLimit, string siteId, Inventory stock, Squad merchantSquad)
    {
        var table = world.Characters;
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);
        int boughtTotal = 0;
        long spentTotal = 0;
        long playerCutTotal = 0;

        var buyerSlots = new List<int>(3) { primarySlot };
        foreach (var m in squad.Members)
        {
            if (buyerSlots.Count >= 3) break;
            if (!table.TryResolveNext(m, out int mslot) || mslot == primarySlot || !table.Next[mslot].Alive) continue;
            if (table.Cold(mslot) is not { Medical: { Dead: false, Incapacitated: false }, Inventory: not null }) continue;
            var mpos = table.Next[mslot].Position;
            if (MathF.Abs(mpos.Y - counterSpot.Y) > heightLimit * 1.5f) continue;
            if (Vector2.Distance(new(mpos.X, mpos.Z), new(counterSpot.X, counterSpot.Z)) <= 85f)
                buyerSlots.Add(mslot);
        }

        for (int bi = 0; bi < buyerSlots.Count; bi++)
        {
            if (stock.Items.Count == 0) break;
            int slot = buyerSlots[bi];
            if (table.Cold(slot) is not { Medical.Incapacitated: false, Inventory: { } inv } buyerCold) continue;

            int extraItems = 0;
            for (int pass = 0; pass <= extraItems; pass++)
            {
                if (stock.Items.Count == 0) break;

                var candidates = new List<ItemInstance>();
                foreach (var it in stock.Items)
                {
                    if (PriceOf(it) > squad.Money) continue;
                    var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                    if (inv.HasRoomIn(Carried, sample)) candidates.Add(it);
                }
                if (candidates.Count == 0) break;

                ulong itemRoll = Rng.Hash(world.Seed, (plan.RollKey * 97 + (ulong)(bi + 1)) ^ Rng.StableHash(siteId), RollPurpose, (ulong)pass + 0x715A);
                var item = candidates[(int)(itemRoll % (ulong)candidates.Count)];
                long price = PriceOf(item);
                var one = item.Quantity == 1 ? item : item.WithQuantity(1);
                if (one == item) stock.Remove(item);
                else item.Quantity -= 1;
                inv.AddTo(Carried, one);
                squad.Money -= price;

                long cut = price * cutPercent / 100;
                ulong? merchantLid = MerchantOf(world, siteId);
                if (merchantLid is { } dlid && FiefdomApi.DecisionHooks.Length > 0)
                {
                    var (decidedCut, extra) = DecideSaleSplit(world, state.Key, dlid, price, cut);
                    cut = decidedCut;
                    if (pass == 0) extraItems = Math.Min(extra, 5);
                }

                AddTownMoney(world, town, cut);
                merchantSquad.Money += price - cut;
                playerCutTotal += cut;
                RecordPlayerCut(state.Key, cut);
                if (FiefdomApi.HasTownEventListeners)
                    EmitTownEvent(world, FiefdomTownEventKind.SaleMade, state.Key, town.Name, actorLastingId: merchantLid ?? 0,
                        targetLastingId: BuyerLid(table, slot), detail: one.Name, amount: price);
                Log($"{town.Name}: city shopper {buyerCold.Name} bought {one.Name} from merchant squad {merchantSquad.Id} for {price} (player cut {cut}, merchant purse {merchantSquad.Money})");

                boughtTotal++;
                spentTotal += price;
            }
        }

        if (boughtTotal <= 0) return;

        string vname = squad.TemplateId is { Length: > 0 } tid && _data.Db.Find(tid)?.Name is { Length: > 0 } tn
            ? tn
            : table.Cold(primarySlot)?.Name is { Length: > 0 } cn ? cn : "travellers";
        if (playerCutTotal > 0)
            state.Tell(world.GameHours, boughtTotal == 1,
                $"visitors ({vname}) bought 1 item for {spentTotal} cats (your cut: {playerCutTotal} cats)",
                $"visitors ({vname}) bought {boughtTotal} items for {spentTotal} cats (your cut: {playerCutTotal} cats)");
        else
            state.Tell(world.GameHours, boughtTotal == 1,
                $"visitors ({vname}) bought 1 item for {spentTotal} cats",
                $"visitors ({vname}) bought {boughtTotal} items for {spentTotal} cats");
    }

    sealed class CityInnStay
    {
        public CharacterId Guest;
        public int SquadId;
        public string TownKey = "";
        public string BuildingId = "";
        public string BedSiteId = "";
        public string BedFixtureId = "";
        public double WakeAt;
        public long StartedTick;
        public bool Paid;
    }

    readonly Dictionary<CharacterId, CityInnStay> _cityInnStays = [];
    readonly Dictionary<string, double> _cityNextInnAt = new(StringComparer.Ordinal);
    bool _cityInnReloadPending = true;

    /// <summary>
    /// Clears a guest's matching <see cref="TaskType.UseBed"/> order and gets them out of <paramref name="stay"/>'s bed without interrupting
    /// an already-running combat or fleeing task outside the bed.
    /// </summary>
    static void ReleaseCityInnOrder(World world, CityInnStay stay, bool stopTaskIfInBed)
    {
        if (stay.Guest.IsNone) return;
        var table = world.Characters;
        if (!table.TryResolveNext(stay.Guest, out int slot) || !table.Next[slot].Alive) return;
        if (table.Cold(slot) is not { } cold) return;

        bool orderMatches = cold.OrderQueue.Front is { Row: TaskType.UseBed, Site: var os } && os == stay.BedFixtureId;
        if (orderMatches) cold.OrderQueue.Clear();
        if (cold.Medical is { Incapacitated: true }) return;

        bool inOurBed = cold.InSomething == HeldState.Bed && cold.InWhat == stay.BedFixtureId;
        if (inOurBed) world.Fixtures.GetOutOfBed(world, stay.Guest);
        bool runningOurBed = cold.Running is { Row: TaskType.UseBed, Site: var rs } && rs == stay.BedFixtureId;
        bool stopWalk = !cold.InCombat && !cold.Fleeing && runningOurBed && table.Next[slot].Task == (byte)CharacterTask.Sleep;
        if ((stopTaskIfInBed && inOurBed && table.Next[slot].Task == (byte)CharacterTask.Sleep) || stopWalk)
        {
            TaskStart.End(world, slot, TaskEnd.Stopped);
            DecisionSystem.Request(world, slot);
        }
    }

    void TryAdoptOrWakeCityInnGuest(World world, PlayerTown town, string townKey, string buildingId, string bedSiteId,
        string bedFixId, CharacterId cid, CharacterCold cold, double now, bool inBed)
    {
        if (cid.IsNone || _cityInnStays.ContainsKey(cid)) return;
        if (cold.Medical is not { Dead: false, Incapacitated: false }) return;
        if (cold.Faction < 0 || IsHumanFaction(world, cold.Faction)) return;
        if (world.Squads.Find(cold.SquadId) is { Ai.Contract: not null }) return;

        double hour = now - Math.Floor(now / 24.0) * 24.0;
        bool overnight = hour >= InnFrom || hour < 8.0;

        var stay = new CityInnStay
        {
            Guest = cid,
            SquadId = cold.SquadId,
            TownKey = townKey,
            BuildingId = buildingId,
            BedSiteId = bedSiteId,
            BedFixtureId = bedFixId,
            WakeAt = NextInnMorningHour(now),
            StartedTick = world.Tick,
            Paid = inBed,
        };

        bool unsafeToInterrupt = cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0 || !cold.CarriedBy.IsNone;
        bool keepSleeping = overnight
            && !unsafeToInterrupt
            && !IsLiveEnemy(cold.Faction, town.Owner)
            && (_aggro is null || (!_aggro.Relations.IsHostile(cold.Faction, town.Owner) && !_aggro.Relations.AtWar(cold.Faction, town.Owner)))
            && IsInnBuildingOpen(world, town, buildingId, out _)
            && IsBedAllowedForVisitor(bedSiteId);

        if (keepSleeping)
        {
            _cityInnStays[cid] = stay;
            Log($"{town.Name}: re-adopted reloaded local inn guest {cold.Name} at {bedFixId} (wake at {stay.WakeAt:0.0}h)");
        }
        else if (unsafeToInterrupt)
        {
            ReleaseCityInnOrder(world, stay, stopTaskIfInBed: true);
            Log($"{town.Name}: released reloaded local inn guest order for {cold.Name} from {bedFixId}");
        }
        else
        {
            WakeCityInnGuest(world, stay);
            Log($"{town.Name}: woke reloaded local inn guest {cold.Name} from {bedFixId}");
        }
    }

    /// <summary>
    /// Two-stage post-load recovery (mirroring <see cref="AdoptReloadedBedHealers"/>): re-adopts or wakes any conscious non-human-faction NPC
    /// left sleeping in or holding <see cref="TaskType.UseBed"/> for a bed inside a City Property guest inn after reload so no inn guest is ever
    /// orphaned in bed. Never touches incapacitated characters or hired mercenary squads.
    /// </summary>
    void AdoptReloadedCityInnGuests(World world, bool clearPending)
    {
        if (!_cityInnReloadPending) return;
        if (clearPending) _cityInnReloadPending = false;
        if (_cityProperties.Count == 0) return;

        var rt = EnsureCityPropertyRuntime(world);
        if (rt.ActiveList.Count == 0) return;

        var cityBeds = new Dictionary<string, (PlayerTown Town, string TownKey, string BuildingId, string BedSiteId)>(StringComparer.Ordinal);
        foreach (var (town, entry) in rt.ActiveList)
        {
            foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
            {
                if (site.Ruined || string.IsNullOrEmpty(site.Parent) || _refusedBeds.Contains(site.Id)) continue;
                string? bldId = ResolveCanonicalParentKey(world, site);
                if (string.IsNullOrEmpty(bldId) || (_rules.GetValueOrDefault(bldId) & BuildingRule.Guests) == 0) continue;
                string fixtureId = site.Id + "@bed0";
                if (world.Fixtures.Find(fixtureId) is not { Kind: FixtureKind.Bed } bed || bed.Bed.Function == TownBuildings.SkeletonBedFunction) continue;
                cityBeds[fixtureId] = (town, entry.Key, bldId, site.Id);
            }
        }
        if (cityBeds.Count == 0) return;

        double now = world.GameHours;
        var table = world.Characters;

        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { Medical: { Dead: false, Incapacitated: false } } cold) continue;
            if (cold.Faction < 0 || IsHumanFaction(world, cold.Faction)) continue;
            if (world.Squads.Find(cold.SquadId) is { Ai.Contract: not null }) continue;
            var cid = table.IdOf(s);
            if (cid.IsNone || _cityInnStays.ContainsKey(cid)) continue;

            string? bedFixId = null;
            bool inBed = false;
            if (cold.InSomething == HeldState.Bed && !string.IsNullOrEmpty(cold.InWhat) && cityBeds.ContainsKey(cold.InWhat))
            {
                bedFixId = cold.InWhat;
                inBed = true;
            }
            else if (cold.OrderQueue.Front is { Row: TaskType.UseBed, Site: var os } && !string.IsNullOrEmpty(os) && cityBeds.ContainsKey(os))
                bedFixId = os;
            else if (cold.Running is { Row: TaskType.UseBed, Site: var rs } && !string.IsNullOrEmpty(rs) && cityBeds.ContainsKey(rs))
                bedFixId = rs;

            if (bedFixId is null || !cityBeds.TryGetValue(bedFixId, out var info)) continue;
            TryAdoptOrWakeCityInnGuest(world, info.Town, info.TownKey, info.BuildingId, info.BedSiteId, bedFixId, cid, cold, now, inBed);
        }
    }

    void AdoptUntrackedCityInnOccupants(World world, PlayerTown town, TownState state, double now)
    {
        var table = world.Characters;
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (site.Ruined || string.IsNullOrEmpty(site.Parent) || !IsBedAllowedForVisitor(site.Id)) continue;
            string? bldId = ResolveCanonicalParentKey(world, site);
            if (string.IsNullOrEmpty(bldId) || (_rules.GetValueOrDefault(bldId) & BuildingRule.Guests) == 0) continue;
            string fixtureId = site.Id + "@bed0";
            if (world.Fixtures.Find(fixtureId) is not { Kind: FixtureKind.Bed } bed
                || bed.Bed.Function == TownBuildings.SkeletonBedFunction
                || bed.Occupant.IsNone
                || _cityInnStays.ContainsKey(bed.Occupant))
                continue;
            if (!table.TryResolveNext(bed.Occupant, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold) continue;
            if (cold.Faction < 0 || IsHumanFaction(world, cold.Faction)) continue;
            if (world.Squads.Find(cold.SquadId) is { Ai.Contract: not null }) continue;
            TryAdoptOrWakeCityInnGuest(world, town, state.Key, bldId, site.Id, fixtureId, bed.Occupant, cold, now, inBed: true);
        }
    }

    void WakeCityInnGuest(World world, CityInnStay stay)
    {
        if (stay.Guest.IsNone) return;
        var table = world.Characters;
        if (!table.TryResolveNext(stay.Guest, out int slot) || !table.Next[slot].Alive) return;
        if (table.Cold(slot) is not { } cold) return;

        bool orderMatches = cold.OrderQueue.Front is { Row: TaskType.UseBed, Site: var os } && os == stay.BedFixtureId;
        if (orderMatches) cold.OrderQueue.Clear();
        if (cold.Medical is { Incapacitated: true }) return;
        bool inOurBed = cold.InSomething == HeldState.Bed && cold.InWhat == stay.BedFixtureId;
        if (inOurBed) world.Fixtures.GetOutOfBed(world, stay.Guest);
        bool runningOurBed = cold.Running is { Row: TaskType.UseBed, Site: var rs } && rs == stay.BedFixtureId;
        if (inOurBed || orderMatches || runningOurBed)
        {
            if (table.Next[slot].Task == (byte)CharacterTask.Sleep || runningOurBed || PlayerOrders.Holds(world, slot))
                TaskStart.End(world, slot, TaskEnd.Stopped);
            DecisionSystem.Request(world, slot);
        }
    }

    void WakeCityInnGuestsIn(World world, string? townKey = null, string? buildingId = null, string? bedSiteId = null)
    {
        if (_cityInnStays.Count == 0) return;
        var matched = _cityInnStays.Values
            .Where(s => (townKey is null || s.TownKey == townKey)
                && (buildingId is null || s.BuildingId == buildingId)
                && (bedSiteId is null || s.BedSiteId == bedSiteId))
            .OrderBy(static s => s.StartedTick)
            .ThenBy(static s => s.BedSiteId, StringComparer.Ordinal)
            .ThenBy(static s => s.Guest.Slot)
            .ToList();
        foreach (var stay in matched)
        {
            _cityInnStays.Remove(stay.Guest);
            WakeCityInnGuest(world, stay);
        }
    }

    /// <summary>
    /// Runs overnight guest inn check-ins and morning wake-ups for a City Property inside an existing NPC settlement, using local non-hostile
    /// wanderers and travelers already in town without spawning outside visitor platoons.
    /// </summary>
    void StepCityPropertyInnGuests(World world, PlayerTown town, TownState state)
    {
        double now = world.GameHours;
        var table = world.Characters;

        // Re-adopt or wake any reloaded / late-streamed conscious non-player occupant found in a Guest bed of this City Property.
        AdoptUntrackedCityInnOccupants(world, town, state, now);

        // Manage active stays for this City Property in deterministic order.
        if (_cityInnStays.Count > 0)
        {
            var ours = _cityInnStays.Values
                .Where(s => s.TownKey == state.Key)
                .OrderBy(static s => s.StartedTick)
                .ThenBy(static s => s.BedSiteId, StringComparer.Ordinal)
                .ThenBy(static s => s.Guest.Slot)
                .ToList();
            foreach (var stay in ours)
            {
                if (stay.Guest.IsNone
                    || !table.TryResolveNext(stay.Guest, out int slot)
                    || !table.Next[slot].Alive
                    || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold
                    || cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0
                    || !cold.CarriedBy.IsNone
                    || IsHumanFaction(world, cold.Faction) || IsLiveEnemy(cold.Faction, town.Owner)
                    || (_aggro is not null && (_aggro.Relations.IsHostile(cold.Faction, town.Owner) || _aggro.Relations.AtWar(cold.Faction, town.Owner))))
                {
                    _cityInnStays.Remove(stay.Guest);
                    ReleaseCityInnOrder(world, stay, stopTaskIfInBed: true);
                    continue;
                }

                BuildSite? innBld = null;
                bool buildingStillInn = (_rules.GetValueOrDefault(stay.BuildingId) & BuildingRule.Guests) != 0
                    && IsInnBuildingOpen(world, town, stay.BuildingId, out innBld);
                bool bedStillValid = IsBedAllowedForVisitor(stay.BedSiteId)
                    && world.Fixtures.Find(stay.BedFixtureId) is { Kind: FixtureKind.Bed } bedFix
                    && bedFix.Bed.Function != TownBuildings.SkeletonBedFunction;
                if (now >= stay.WakeAt || !buildingStillInn || !bedStillValid || innBld is null)
                {
                    _cityInnStays.Remove(stay.Guest);
                    WakeCityInnGuest(world, stay);
                    continue;
                }

                bool inBed = cold.InSomething == HeldState.Bed && cold.InWhat == stay.BedFixtureId;
                if (inBed)
                {
                    if (!stay.Paid)
                    {
                        var sq = world.Squads.Find(cold.SquadId);
                        int price = InnNightPriceOf(state);
                        if (price > 0 && (sq is null || sq.Money < price))
                        {
                            _cityInnStays.Remove(stay.Guest);
                            WakeCityInnGuest(world, stay);
                            continue;
                        }
                        if (price > 0 && sq is not null)
                        {
                            sq.Money -= price;
                            AddTownMoney(world, town, price);
                            RecordDirectTaking(state.Key, price);
                        }
                        stay.Paid = true;
                        string innName = EngineHooks.SiteDisplayName(innBld);
                        string cost = price > 0 ? $"{price} cats" : "free";
                        state.Tell(now, $"local guest ({cold.Name}) stayed the night at {innName} ({cost})");
                        Log($"{town.Name}: local guest {cold.Name} rented bed {stay.BedFixtureId} at {innName} for {price} cats; waking at {stay.WakeAt:0.0}h");
                    }
                    continue;
                }

                bool headingToBed = (cold.OrderQueue.Front is { Row: TaskType.UseBed, Site: var os } && os == stay.BedFixtureId)
                    || (cold.Running is { Row: TaskType.UseBed, Site: var rs } && rs == stay.BedFixtureId);
                if (!headingToBed || world.Tick - stay.StartedTick > 1800)
                {
                    _cityInnStays.Remove(stay.Guest);
                    WakeCityInnGuest(world, stay);
                }
            }
        }

        // Only check in new overnight guests during nightfall..before dawn.
        if (!IsInnNightHour(now)) return;
        if (_cityNextInnAt.TryGetValue(state.Key, out double nextAt) && now < nextAt) return;

        var inns = OpenInns(world, town);
        if (inns.Count == 0) return;

        BuildSite? chosenInn = null;
        Fixture? chosenBed = null;
        foreach (var (bld, freeBeds) in inns)
        {
            foreach (var bed in freeBeds)
            {
                bool reserved = false;
                foreach (var st in _cityInnStays.Values)
                    if (st.BedFixtureId == bed.Id) { reserved = true; break; }
                if (reserved) continue;
                chosenInn = bld;
                chosenBed = bed;
                break;
            }
            if (chosenBed is not null) break;
        }
        if (chosenInn is null || chosenBed is null) return;

        if (PickCityPropertyInnGuest(world, town, chosenInn) is not { } guest)
        {
            _cityNextInnAt[state.Key] = now + 0.5;
            return;
        }

        int priceNow = InnNightPriceOf(state);
        long purseFloor = Math.Max(300L, (long)FairInnPriceOf(world, town) * 2L);
        long effectivePurse = priceNow > 0 ? Math.Max(guest.Squad.Money, purseFloor) : guest.Squad.Money;

        ulong priceSeed = Rng.StableHash(state.Key) ^ (ulong)(uint)Math.Max(1, world.Tick) ^ guest.Tie;
        if (!GuestAcceptsInnPrice(world, town, priceSeed, effectivePurse, 1, priceNow))
        {
            string innName = EngineHooks.SiteDisplayName(chosenInn);
            state.Tell(now, $"local traveler ({guest.Name}) passed on {innName} ({priceNow} cats/bed was too steep)");
            Log($"{town.Name}: local traveler {guest.Name} passed on {innName} ({priceNow} cats/bed exceeded willingness; fair ceiling {FairInnPriceOf(world, town)})");
            _cityNextInnAt[state.Key] = now + 1.5;
            return;
        }

        if (priceNow > 0 && effectivePurse < priceNow)
        {
            _cityNextInnAt[state.Key] = now + 1.0;
            return;
        }

        if (world.GiveOrder(guest.Id, TaskType.UseBed, site: chosenBed.Id).Verdict != OrderVerdict.Run)
        {
            if (table.TryResolveNext(guest.Id, out int gSlot) && table.Cold(gSlot) is { } gCold
                && gCold.OrderQueue.Front is { Row: TaskType.UseBed, Site: var gos } && gos == chosenBed.Id)
                gCold.OrderQueue.Clear();
            _cityNextInnAt[state.Key] = now + 0.5;
            return;
        }

        if (priceNow > 0 && guest.Squad.Money < purseFloor) guest.Squad.Money = purseFloor;

        string bedSiteId = chosenBed.Id.EndsWith("@bed0", StringComparison.Ordinal)
            ? chosenBed.Id[..^5]
            : chosenBed.Id;
        double wakeAt = NextInnMorningHour(now);
        _cityInnStays[guest.Id] = new CityInnStay
        {
            Guest = guest.Id,
            SquadId = guest.Squad.Id,
            TownKey = state.Key,
            BuildingId = chosenInn.Id,
            BedSiteId = bedSiteId,
            BedFixtureId = chosenBed.Id,
            WakeAt = wakeAt,
            StartedTick = world.Tick,
            Paid = false,
        };
        ulong nextRoll = Rng.Hash(world.Seed, priceSeed, RollPurpose, 0x7161);
        _cityNextInnAt[state.Key] = now + 0.35 + 0.35 * Rng.Float(nextRoll);
        Log($"{town.Name}: local guest {guest.Name} heading to bed {chosenBed.Id} in {EngineHooks.SiteDisplayName(chosenInn)} (price {priceNow} cats)");
    }

    (CharacterId Id, Squad Squad, string Name, ulong Tie)? PickCityPropertyInnGuest(World world, PlayerTown town, BuildSite innBuilding)
    {
        HashSet<int>? busySquads = null;
        if (_groups.Count > 0)
        {
            foreach (var g in _groups.Values)
                if (PlatoonOf(world, g) is { State: PlatoonState.Loaded } p)
                    (busySquads ??= []).Add(p.SquadId);
        }
        if (_cityShopperPlans.Count > 0)
        {
            foreach (var p in _cityShopperPlans.Values)
                if (p.SquadId >= 0)
                    (busySquads ??= []).Add(p.SquadId);
        }

        var table = world.Characters;
        var innPos2 = new Vector2(innBuilding.Position.X, innBuilding.Position.Z);
        const float maxSearchDistSq = 2200f * 2200f;

        CharacterId bestId = CharacterId.None;
        Squad? bestSquad = null;
        string bestName = "";
        bool bestNoHome = false;
        float bestD2 = float.MaxValue;
        ulong bestTie = ulong.MaxValue;

        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Next[s].Task == (byte)CharacterTask.Sleep) continue;
            if (table.Cold(s) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false } } cold) continue;
            if (cold.Faction < 0 || IsHumanFaction(world, cold.Faction) || SquadRegistry.IsAnimal(cold) || IsRobot(cold)) continue;
            if (cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0) continue;
            if (!cold.CarriedBy.IsNone || !cold.Carrying.IsNone || cold.InSomething != HeldState.None) continue;
            if (cold.OrderQueue.Count > 0 || cold.Jobs.Count > 0) continue;
            if (cold.Ai?.Behaviour is not (AiBehaviour.Shop or AiBehaviour.TownNode or AiBehaviour.Relax or AiBehaviour.ToTown)) continue;
            if (cold.NpcClass is Meitou.Data.Gameplay.FundamentalType.LawEnforcement or Meitou.Data.Gameplay.FundamentalType.Military) continue;
            if (!string.IsNullOrEmpty(cold.RecordId) && _data.Db.Find(cold.RecordId) is { } charRec
                && (charRec.GetBool("unique") || charRec.GetBool("is trader")))
                continue;
            if (IsLiveEnemy(cold.Faction, town.Owner)) continue;
            if (_aggro is not null && (_aggro.Relations.IsHostile(cold.Faction, town.Owner) || _aggro.Relations.AtWar(cold.Faction, town.Owner))) continue;

            var cid = table.IdOf(s);
            if (cid.IsNone || _walking.Contains(cid) || _cityInnStays.ContainsKey(cid)) continue;

            if (world.Squads.Find(cold.SquadId) is not { Dead: false, Shop: null } sq) continue;
            if (sq.Ai?.Contract is not null || sq.ModTags.ContainsKey(ModId)) continue;
            if (busySquads is not null && busySquads.Contains(sq.Id)) continue;
            if (sq.TemplateId is { Length: > 0 } stid && _data.Db.Find(stid) is { } tmplRec
                && (tmplRec.GetBool("is trader") || tmplRec.GetReferences("vendors").Count > 0))
                continue;

            var pos = table.Next[s].Position;
            if (!InTown(world, pos, town)) continue;
            float d2 = Vector2.DistanceSquared(new(pos.X, pos.Z), innPos2);
            if (d2 > maxSearchDistSq) continue;

            bool noHome = sq.HomeBuilding is null;
            ulong tie = !cold.LastingId.IsNone ? cold.LastingId.Value : (ulong)(uint)s;
            bool better = bestSquad is null
                || (noHome && !bestNoHome)
                || (noHome == bestNoHome && (d2 < bestD2 - 1f || (MathF.Abs(d2 - bestD2) <= 1f && tie < bestTie)));
            if (better)
            {
                bestId = cid;
                bestSquad = sq;
                bestName = cold.Name;
                bestNoHome = noHome;
                bestD2 = d2;
                bestTie = tie;
            }
        }

        return bestSquad is not null ? (bestId, bestSquad, bestName, bestTie) : null;
    }
}
