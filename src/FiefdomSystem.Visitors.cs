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
    const double MinVisitorHours = 6;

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
            if (world.Buildings.Find(holder.Site) is not { Complete: true } site || site.Owner != world.Player.Faction) continue;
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
        foreach (var m in world.Machines.All)
        {
            if (m.Data.Function != ShopCounterFunction || m.Storage is not { } stock) continue;
            if (world.Buildings.Find(m.Site) is not { Complete: true } site || site.Owner != world.Player.Faction) continue;
            if (!SellsToVisitors(world, town, site)) continue;
            yield return (site, stock);
        }
    }

    /// <summary>
    /// Whether a counter of the town sells to its visitors: its building is complete, public and in the town, or it stands outdoors in the town.
    /// </summary>
    static bool SellsToVisitors(World world, PlayerTown town, BuildSite counter) => counter.Parent is { } parent
        ? world.Buildings.Find(parent) is { Complete: true, Public: true } building && TownOf(world, building) == town.Number
        : TownOf(world, counter) == town.Number;

    /// <summary>
    /// The visitors buy at the town's merchant shops and unstaffed player counters: each member buys one item (food first) the group's purse can
    /// pay for and the member can carry. A purchase from a merchant's shop pays the player's cut (default 15%) to the player and the rest into the
    /// merchant's shop purse; a purchase from an unstaffed player counter pays 100% to the player.
    /// </summary>
    void VisitorsBuy(World world, PlayerTown town, TownState state, SettlerGroup group, Squad squad)
    {
        var merchantShops = ActiveMerchantShops(world, town).ToList();
        var counters = PublicCounters(world, town).ToList();
        var table = world.Characters;
        int bought = 0;
        long spent = 0;
        long playerCutTotal = 0;
        bool touchedCounters = false;
        int cutPercent = Math.Clamp(FiefdomSettings.Current.PlayerSalesCutPercent, 0, 100);

        foreach (var m in squad.Members)
        {
            if (!table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { Medical.Incapacitated: false, Inventory: { } inv }) continue;

            var goods = new List<(Inventory Stock, ItemInstance Item, Squad? Merchant)>();
            foreach (var (_, merchant, stock) in merchantShops)
                foreach (var entry in stock.Items) goods.Add((stock, entry, merchant));
            foreach (var (_, stock) in counters)
                foreach (var entry in stock.Items) goods.Add((stock, entry, null));

            goods.Sort(static (a, b) =>
            {
                int food = b.Item.IsFood.CompareTo(a.Item.IsFood);
                return food != 0 ? food : StringComparer.Ordinal.Compare(a.Item.Record, b.Item.Record);
            });
            if (goods.Count == 0) break;
            if (Affordable(goods, squad.Money, inv) is not { } choice) continue;

            var item = choice.Item;
            long price = PriceOf(item);
            var one = item.Quantity == 1 ? item : item.WithQuantity(1);
            if (one == item) choice.Stock.Remove(item);
            else item.Quantity -= 1;
            inv.AddTo(Carried, one);
            squad.Money -= price;

            if (choice.Merchant is { } merchantSquad)
            {
                long cut = price * cutPercent / 100;
                world.Player.Money += cut;
                merchantSquad.Money += price - cut;
                playerCutTotal += cut;
                RecordPlayerCut(state.Key, cut);
                Log($"group {group.Serial}: {table.Cold(slot)!.Name} bought {one.Name} from merchant squad {merchantSquad.Id} for {price} (player cut {cut}, merchant purse {merchantSquad.Money})");
            }
            else
            {
                world.Player.Money += price;
                RecordDirectTaking(state.Key, price);
                touchedCounters = true;
                Log($"group {group.Serial}: {table.Cold(slot)!.Name} bought {one.Name} from player counter for {price}");
            }

            bought++;
            spent += price;
        }
        if (touchedCounters) world.Machines.Touch();
        string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
        string cutNote = playerCutTotal > 0 ? $" (your cut: {playerCutTotal} cats)" : "";
        state.Tell(world.GameHours, bought > 0
            ? $"visitors ({name}) bought {bought} item{(bought > 1 ? "s" : "")} for {spent} cats{cutNote}"
            : $"visitors ({name}) found nothing they could buy");
        Log($"group {group.Serial}: bought {bought} for {spent}; purse now {squad.Money}, player has {world.Player.Money}");
    }

    /// <summary>
    /// The first of <paramref name="goods"/> the group can pay for out of <paramref name="purse"/> and the member can carry in
    /// <paramref name="carried"/>; null when there is none.
    /// </summary>
    (Inventory Stock, ItemInstance Item, Squad? Merchant)? Affordable(List<(Inventory Stock, ItemInstance Item, Squad? Merchant)> goods,
        long purse, Inventory carried)
    {
        foreach (var g in goods)
        {
            if (PriceOf(g.Item) > purse) continue;

            var one = g.Item.Quantity == 1 ? g.Item : g.Item.WithQuantity(1);
            if (carried.HasRoomIn(Carried, one)) return g;
        }

        return null;
    }

    /// <summary>
    /// What one of <paramref name="item"/> costs a visitor: its record's value, at least 1.
    /// </summary>
    long PriceOf(ItemInstance item) => Math.Max(1, _data.Db.Find(item.Record)?.GetInt("value") ?? 1);

    /// <summary>
    /// Brings visitors to a town open to the public when they are due: one group at a time, every so often (the setting, shortened by active
    /// stocked merchants in town, give or take half), drawn from the region's own wandering groups as settlers are, under the same race and weather rules.
    /// </summary>
    void Visits(World world, PlayerTown town, TownState state)
    {
        double baseEvery = FiefdomSettings.Current.VisitorHours;
        if (!town.Public || baseEvery <= 0 || _groups.Values.Any(g => g.Town == state.Key && g.Visiting)) return;

        int merchants = ActiveMerchantShops(world, town).Count(static s => s.Stock.Items.Count > 0);
        double every = merchants > 0 ? Math.Max(MinVisitorHours, baseEvery / (1.0 + 0.25 * Math.Min(merchants, 4))) : baseEvery;

        double now = world.GameHours;
        if (double.IsNaN(state.NextVisit))
        {
            ulong roll = Rng.Hash(world.Seed, (ulong)_serial + 1, RollPurpose, 0x7151);
            state.NextVisit = now + every * (0.5 + Rng.Float(roll));
            _dirty = true;
            return;
        }
        if (now < state.NextVisit) return;
        if (!Bring(world, town, state, 99, visiting: true)) state.NextVisit = now + every;
    }

    /// <summary>
    /// Complete, public buildings in <paramref name="town"/> marked <see cref="BuildingRule.Guests"/> that hold at least one complete bed,
    /// with their free bed fixtures (ordered deterministically by building id then bed id).
    /// </summary>
    List<(BuildSite Building, List<Fixture> FreeBeds)> OpenInns(World world, PlayerTown town)
    {
        var inns = new List<(BuildSite Building, List<Fixture> FreeBeds)>();
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guests) == 0) continue;
            if (world.Buildings.Find(id) is not { Complete: true, Destroyed: false, Ruined: false, Public: true } building) continue;
            if (TownOf(world, building) != town.Number) continue;
            var freeBeds = new List<Fixture>();
            foreach (var site in world.Buildings.All)
            {
                if (site.Parent != id || !site.Complete || site.Destroyed) continue;
                if (world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed, Occupant.IsNone: true } bed) freeBeds.Add(bed);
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
    /// Whether <paramref name="town"/> has at least one complete, public guest building with a complete bed.
    /// </summary>
    bool HasOpenInn(World world, PlayerTown town)
    {
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guests) == 0) continue;
            if (world.Buildings.Find(id) is not { Complete: true, Destroyed: false, Ruined: false, Public: true } building) continue;
            if (TownOf(world, building) == town.Number && BedsIn(world, id) > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Checks a visiting group into an open inn for the night: living non-robot members rent free guest beds at
    /// <see cref="FiefdomSettings.InnNightPrice"/> cats per bed (paid from the group's purse to the player's money), receive a
    /// <see cref="TaskType.UseBed"/> order, and stay until morning.
    /// </summary>
    void VisitorsStayNight(World world, TownState state, SettlerGroup group, Squad squad, BuildSite inn, List<Fixture> freeBeds)
    {
        var table = world.Characters;
        var sleepers = new List<CharacterId>();
        foreach (var m in squad.Members)
        {
            if (!table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical.Incapacitated: false } cold || IsRobot(cold)) continue;
            sleepers.Add(m);
        }

        int price = Math.Max(0, FiefdomSettings.Current.InnNightPrice);
        int affordable = price > 0 ? (int)Math.Min(sleepers.Count, squad.Money / price) : sleepers.Count;
        int count = Math.Min(affordable, freeBeds.Count);
        if (count <= 0) return;

        long paid = (long)count * price;
        if (paid > 0)
        {
            squad.Money -= paid;
            world.Player.Money += paid;
            RecordDirectTaking(state.Key, paid);
        }
        for (int i = 0; i < count; i++) world.GiveOrder(sleepers[i], TaskType.UseBed, site: freeBeds[i].Id);

        double now = world.GameHours;
        double morning = Math.Floor(now / 24.0) * 24.0 + 8.0;
        if (now >= morning) morning += 24.0;   // checked in in the evening: the next morning; after midnight: this morning
        double baseLeave = double.IsNaN(group.LeaveAt) ? group.ArrivedAt + VisitHours : group.LeaveAt;
        group.LeaveAt = Math.Max(baseLeave, morning);

        string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
        string cost = paid > 0 ? $"{paid} cats" : "free";
        state.Tell(now, $"visitors ({name}) stayed the night at the {inn.Name} ({count} bed{(count > 1 ? "s" : "")}, {cost})");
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
            if (_ai is not null && _data.Db.Find(VisitorPackage) is not null)
                _ai.Inputs(world, [new ChangeAi(squad.Id, VisitorPackage) { Tick = world.Tick }]);
            string name = _data.Db.Find(group.Template)?.Name ?? "travellers";
            state.Tell(now, $"visitors ({name}) came to town");
            Log($"group {group.Serial}: visitors in {town.Name}, package {group.Package} -> {VisitorPackage}, squad {squad.Id} of {squad.Members.Count}, purse {squad.Money}");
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
        if (!group.Shopped)
        {
            if (ShopBuilding(world, town) is { } shop)
            {
                if (!Arrived(world, town, group, squad, new System.Numerics.Vector2(shop.Position.X, shop.Position.Z), 80)) return;
                foreach (var id in squad.Members)
                    if (world.Characters.TryResolveNext(id, out int slot)) StopWalk(world, slot);
                VisitorsBuy(world, town, state, group, squad);
            }
            group.Shopped = true;
            _dirty = true;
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
            VisitorsStayNight(world, state, group, squad, chosen.Building, chosen.FreeBeds);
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
    static List<(BuildSite Site, bool Indoors)> PublicSeats(World world, PlayerTown town)
    {
        var list = new List<(BuildSite Site, bool Indoors)>();
        foreach (var site in world.Buildings.All)
        {
            if (!site.Complete || site.Destroyed || site.Owner != world.Player.Faction) continue;
            if (site.Parent is { } parentId)
            {
                if (world.Buildings.Find(parentId) is not { Complete: true, Destroyed: false, Ruined: false, Public: true } parent) continue;
                if (TownOf(world, parent) != town.Number) continue;
                list.Add((site, true));
            }
            else if (TownOf(world, site) == town.Number)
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
        var table = world.Characters;
        List<(BuildSite Site, bool Indoors)>? seats = null;

        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;
            if (cold.Running is { Row: (TaskType)VisitorSitRow } && table.Next[slot].Task == (byte)CharacterTask.Operate) continue;
            if (cold.InCombat || table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.InSomething == HeldState.Bed || PlayerOrders.Holds(world, slot)) continue;
            if (!AiSystem.Holds(in table.Next[slot], cold)) continue;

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
        if (PlatoonOf(world, group) is { State: PlatoonState.Loaded } p && world.Squads.Find(p.SquadId) is { } squad)
        {
            // The game's stop command acts on the player's own characters only, so a visitor's inn order or tavern seat is dropped here.
            var table = world.Characters;
            foreach (var id in squad.Members)
            {
                if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold) continue;
                bool inBed = table.Next[slot].Task == (byte)CharacterTask.Sleep || cold.InSomething == HeldState.Bed;
                bool sitting = cold.Running is { Row: (TaskType)VisitorSitRow };
                if (!inBed && !sitting && !PlayerOrders.Holds(world, slot)) continue;
                cold.OrderQueue.Clear();
                if (cold.InSomething == HeldState.Bed) world.Fixtures.GetOutOfBed(world, id);
                TaskStart.End(world, slot, TaskEnd.Stopped);
            }

            if (_ai is not null && group.Package.Length > 0 && _data.Db.Find(group.Package) is not null)
            {
                _ai.Inputs(world, [new ChangeAi(squad.Id, group.Package) { Tick = world.Tick }]);
                Log($"group {group.Serial}: back on its own package {group.Package}, purse {squad.Money}");
            }
        }
        Release(world, group, state, reason);
        state.NextVisit = double.NaN;
    }
}
