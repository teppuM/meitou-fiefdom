using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// Puts a caravan guard into one of the town's caravans by hand (pinned there), or with <paramref name="Number"/> 0 keeps them out of every
/// caravan (pinned to none).
/// </summary>
public sealed record SetGuardCaravan(int Town, CharacterId Guard, int Number) : SettlerCommand, IPausedCommand;

/// <summary>
/// Splits a town's caravan guards evenly over its caravans at home, clearing every by-hand placement first.
/// </summary>
public sealed record ArrangeCaravans(int Town) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sends a caravan out (it then trades on its own) or holds it at home once its current trip ends.
/// </summary>
public sealed record SetCaravanApproved(int Town, int Number, bool On) : SettlerCommand, IPausedCommand;

/// <summary>
/// Puts a town's pack animal or caravan guard animal into one of its caravans by hand (pinned there), or with <paramref name="Number"/> 0 keeps
/// it out of every caravan (pinned to none).
/// </summary>
public sealed record SetAnimalCaravan(int Town, CharacterId Animal, int Number) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets a specific caravan's destination route (empty: town default; <c>fiefdom:&lt;key&gt;</c>: inter-town supply convoy to another Fiefdom town;
/// otherwise an NPC town id) and optional return-leg backhaul goods categories for player-town supply routes.
/// </summary>
public sealed record SetCaravanRoute(int Town, int Number, string Destination, Goods ReturnGoods) : SimCommand, IPausedCommand;

/// <summary>
/// The three pools caravans are filled from: caravan guards, pack animals and caravan guard animals. Each is shared out over the caravans on
/// its own, so every caravan gets its share of each.
/// </summary>
public enum CaravanPool : byte { Guards, PackAnimals, GuardAnimals }

/// <summary>
/// A town group: a leader and the members drawn from its pool, numbered within the town, with those placed by hand (pinned). A caravan and a Road
/// patrol are both one; at home it is a roster, on the road a squad of the game of its own.
/// </summary>
public abstract class TownGroup
{
    public required string Town { get; init; }
    public required int Number { get; init; }
    public ulong Leader { get; set; }
    public List<ulong> Members { get; } = [];
    public SortedSet<ulong> Pinned { get; } = [];

    /// <summary>
    /// The leader died: the members stay together and wait for a new leader. When a leader is only taken off the line, this stays false and
    /// the members not placed by hand go back to the pool once the group is home.
    /// </summary>
    public bool WaitsForLeader { get; set; }

    /// <summary>
    /// The group's own person last seen leading its road squad, so the news says once when a member takes over, whoever moved them to the
    /// front (Fiefdom, or the game itself when a leader dies).
    /// </summary>
    public ulong RoadLead { get; set; }

    /// <summary>
    /// The group's name in the news and on the Work tab ("Caravan 2", "Road patrol 1").
    /// </summary>
    public abstract string Label { get; }

    /// <summary>
    /// What its leader is called in the news ("trader", "patrol leader").
    /// </summary>
    public abstract string LeaderWord { get; }
}

/// <summary>
/// One of a town's caravans: its number, the trader leading it (0 while it waits for one), whether the player has sent it out, and the caravan
/// guards that walk with it, with those placed by hand (pinned). Saved from format 23; its road lead from format 25, its animals from format 26.
/// </summary>
public sealed class Caravan : TownGroup
{
    public bool Approved { get; set; }

    public override string Label => $"Caravan {Number}";

    public override string LeaderWord => "trader";

    /// <summary>
    /// The town animals that go with it (pack animals and caravan guard animals), and those of them placed by hand. Saved from format 26.
    /// </summary>
    public List<ulong> Animals { get; } = [];
    public SortedSet<ulong> PinnedAnimals { get; } = [];

    /// <summary>
    /// Optional per-caravan destination override (empty: use town's <see cref="TownState.TraderDestination"/>; <c>fiefdom:&lt;townKey&gt;</c>:
    /// inter-town supply convoy to a sister Fiefdom town; otherwise an NPC town site id). Saved from format 42.
    /// </summary>
    public string Destination { get; set; } = "";

    /// <summary>
    /// Optional return-leg backhaul goods categories loaded at the destination Fiefdom town's Town Stock above reserve on inter-town supply routes
    /// (<see cref="Goods.None"/> = one-way delivery). Saved from format 42.
    /// </summary>
    public Goods ReturnGoods { get; set; } = Goods.None;

    /// <summary>
    /// No trader and nobody in it: nothing left to keep.
    /// </summary>
    public bool Empty => Leader == 0 && Members.Count == 0 && Animals.Count == 0;
}

public sealed partial class FiefdomSystem
{
    #region Caravans

    /// <summary>
    /// Every town's caravans, kept in order of town and number (saved from format 23).
    /// </summary>
    readonly List<Caravan> _caravans = [];

    /// <summary>
    /// Caravan guards kept out of every caravan by hand: the steward and Arrange now leave them unassigned (saved from format 23).
    /// </summary>
    readonly SortedSet<ulong> _benchedGuards = [];

    /// <summary>
    /// Set when a save from before caravans loads: the first step builds a caravan for each trader, approves those already on a trip and splits
    /// the guards once, so an existing setup keeps working.
    /// </summary>
    bool _caravansFromOldSave;

    /// <summary>
    /// Pack animals and caravan guard animals kept out of every caravan by hand (saved from format 26).
    /// </summary>
    readonly SortedSet<ulong> _benchedAnimals = [];

    /// <summary>
    /// Set when a save from before caravan animals loads: the first step puts each pack or guard animal following a trader on a run into that
    /// trader's caravan, so nothing turns home mid-road, and shares out the rest.
    /// </summary>
    bool _caravanAnimalsFromOldSave;

    Caravan? CaravanOfAnimal(ulong animal)
    {
        foreach (var c in _caravans) if (c.Animals.Contains(animal)) return c;
        return null;
    }

    static List<ulong> ListOf(Caravan c, CaravanPool pool) => pool == CaravanPool.Guards ? c.Members : c.Animals;

    static SortedSet<ulong> PinsOf(Caravan c, CaravanPool pool) => pool == CaravanPool.Guards ? c.Pinned : c.PinnedAnimals;

    SortedSet<ulong> BenchOf(CaravanPool pool) => pool == CaravanPool.Guards ? _benchedGuards : _benchedAnimals;

    Caravan? CaravanHolding(ulong id, CaravanPool pool) => pool == CaravanPool.Guards ? CaravanOfGuard(id) : CaravanOfAnimal(id);

    /// <summary>
    /// Whether <paramref name="id"/> belongs to <paramref name="pool"/> in town <paramref name="key"/>.
    /// </summary>
    bool InPool(ulong id, string key, CaravanPool pool) => pool == CaravanPool.Guards
        ? _caravanGuards.TryGetValue(id, out string? k) && k == key
        : _animals.TryGetValue(id, out var a) && a.Town == key
            && a.Role == (pool == CaravanPool.PackAnimals ? AnimalRole.Pack : AnimalRole.CaravanGuard);

    /// <summary>
    /// Every member of <paramref name="pool"/> in town <paramref name="key"/>, in id order.
    /// </summary>
    List<ulong> PoolIds(string key, CaravanPool pool)
    {
        var ids = new List<ulong>();
        if (pool == CaravanPool.Guards)
        {
            foreach (var (id, k) in _caravanGuards) if (k == key) ids.Add(id);
        }
        else
            foreach (var (id, _) in _animals) if (InPool(id, key, pool)) ids.Add(id);
        return ids;
    }

    int CountInPool(IEnumerable<ulong> ids, string key, CaravanPool pool)
    {
        int n = 0;
        foreach (ulong id in ids) if (InPool(id, key, pool)) n++;
        return n;
    }

    static readonly CaravanPool[] AllPools = [CaravanPool.Guards, CaravanPool.PackAnimals, CaravanPool.GuardAnimals];

    /// <summary>
    /// Whether a town animal's role makes it a caravan animal.
    /// </summary>
    static bool IsCaravanAnimal(TownAnimal a) => a.Role is AnimalRole.Pack or AnimalRole.CaravanGuard;

    /// <summary>
    /// The trader a caravan animal follows: its own caravan's trader while that trader is on a run (the caravan guard carrying them, when one
    /// is), else nobody (the animal stays home, or walks home).
    /// </summary>
    CharacterId CaravanFollowTarget(World world, ulong animal)
    {
        if (CaravanOfAnimal(animal) is not { Leader: not 0 } caravan || !_traderTrips.ContainsKey(caravan.Leader)) return CharacterId.None;
        var table = world.Characters;
        var tc = world.LastingIds.Find(new LastingId(caravan.Leader));
        if (tc.IsNone || !table.TryResolveNext(tc, out int ts) || !table.Next[ts].Alive || table.Cold(ts) is not { Medical.Dead: false } tcold)
            return CharacterId.None;
        if (!tcold.CarriedBy.IsNone && table.TryResolveNext(tcold.CarriedBy, out int cs) && table.Next[cs].Alive
            && table.Cold(cs) is { Medical.Dead: false, LastingId.IsNone: false } carrier && carrier.Faction == tcold.Faction
            && _caravanGuards.ContainsKey(carrier.LastingId.Value))
            return tcold.CarriedBy;
        return tc;
    }

    /// <summary>
    /// Whether a pack animal goes with <paramref name="trader"/>'s caravan, so that trader may load it and sell from it.
    /// </summary>
    bool PackOfTrader(ulong animal, ulong trader) => trader != 0 && CaravanOfAnimal(animal) is { } c && c.Leader == trader;

    Caravan? CaravanLedBy(ulong trader)
    {
        if (trader == 0) return null;
        foreach (var c in _caravans) if (c.Leader == trader) return c;
        return null;
    }

    Caravan? CaravanOfGuard(ulong guard)
    {
        foreach (var c in _caravans) if (c.Members.Contains(guard)) return c;
        return null;
    }

    Caravan? FindCaravan(string key, int number)
    {
        foreach (var c in _caravans) if (c.Town == key && c.Number == number) return c;
        return null;
    }

    /// <summary>
    /// Where a trader's current run stands, for the Work tab ("" when at home).
    /// </summary>
    string TripStage(ulong trader) => _traderTrips.TryGetValue(trader, out var trip)
        ? trip.Stage switch
        {
            TraderStage.Loading => $"loading for {trip.DestinationName}",
            TraderStage.Outbound => $"outbound to {trip.DestinationName}",
            TraderStage.Shopping => $"shopping in {trip.DestinationName}",
            TraderStage.WaitingAtBar => $"waiting in {trip.DestinationName}",
            TraderStage.UnloadingAtPlayerTown => $"unloading at {trip.DestinationName}",
            TraderStage.LoadingReturnAtPlayerTown => $"loading return at {trip.DestinationName}",
            TraderStage.Returning => $"returning from {trip.DestinationName}",
            _ => trip.DestinationName,
        }
        : "";

    void SortCaravans() => _caravans.Sort((a, b) =>
    {
        int t = string.CompareOrdinal(a.Town, b.Town);
        return t != 0 ? t : a.Number.CompareTo(b.Number);
    });

    /// <summary>
    /// Whether a caravan is out: its trader is on a run (loading for it included, so nothing is moved in or out of a caravan mid-load), or
    /// one of its people, or one of its animals able to walk, is outside the town (an animal knocked out, caged or carried out there does not
    /// hold its caravan out, since nobody brings it home). Caravans out are never rearranged.
    /// </summary>
    bool CaravanAway(World world, Caravan caravan, PlayerTown town)
    {
        if (caravan.Leader != 0 && _traderTrips.ContainsKey(caravan.Leader)) return true;
        var table = world.Characters;
        foreach (ulong m in caravan.Members.Append(caravan.Leader))
        {
            if (m == 0) continue;
            var c = world.LastingIds.Find(new LastingId(m));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Next[slot].Alive && !InTown(world, table.Next[slot].Position, town)) return true;
        }
        foreach (ulong a in caravan.Animals)
        {
            var c = world.LastingIds.Find(new LastingId(a));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold && Standing(table, slot, cold)
                && !InTown(world, table.Next[slot].Position, town)) return true;
        }
        return false;
    }

    /// <summary>
    /// Gives a new trader a caravan to lead: the lowest-numbered caravan of the town waiting for a leader, else a new one. A caravan with a new
    /// leader waits for the player to send it out.
    /// </summary>
    void SeatTrader(World world, string key, ulong id, bool tell = true)
    {
        if (CaravanLedBy(id) is not null) return;
        Caravan? seat = null;
        foreach (var c in _caravans)
            if (c.Town == key && c.Leader == 0) { seat = c; break; }
        if (seat is null)
        {
            int number = 1;
            while (FindCaravan(key, number) is not null) number++;
            seat = new Caravan { Town = key, Number = number };
            _caravans.Add(seat);
            SortCaravans();
        }
        seat.Leader = id;
        seat.Approved = false;
        seat.WaitsForLeader = false;
        string name = _residents.TryGetValue(id, out var r) ? r.Name : "A trader";
        if (tell) TownOf(key).Tell(world.GameHours, $"{name} leads Caravan {seat.Number}; it waits until you send it out (Work tab, Caravan traders)");
        Log($"{key}: {name} leads caravan {seat.Number}");
        _dirty = true;
    }

    /// <summary>
    /// A trader leaves their caravan: it keeps its guards and waits for a new leader, held until the player sends it out again. A caravan left
    /// with nobody is removed.
    /// </summary>
    void UnseatTrader(ulong id)
    {
        if (CaravanLedBy(id) is not { } caravan) return;
        caravan.Leader = 0;
        caravan.Approved = false;
        if (caravan.Empty) _caravans.Remove(caravan);
        _dirty = true;
    }

    /// <summary>
    /// A caravan guard leaves the line: out of their caravan and off the bench.
    /// </summary>
    void DropCaravanGuard(ulong id)
    {
        _benchedGuards.Remove(id);
        if (CaravanOfGuard(id) is { } caravan)
        {
            caravan.Members.Remove(id);
            caravan.Pinned.Remove(id);
            if (caravan.Empty) _caravans.Remove(caravan);
        }
        _dirty = true;
    }

    /// <summary>
    /// Applies a caravan command; false when it is not one.
    /// </summary>
    bool ApplyCaravans(World world, SettlerCommand command)
    {
        switch (command)
        {
            case SetGuardCaravan set:
            {
                if (FindTownByNumber(world, set.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = ResidentLasting(world, set.Guard);
                if (id == 0 || !_caravanGuards.TryGetValue(id, out var guardTown) || guardTown != key) return true;
                var from = CaravanOfGuard(id);
                var to = set.Number == 0 ? null : FindCaravan(key, set.Number);
                if (set.Number != 0 && to is null) return true;
                string name = _residents[id].Name;
                if ((from is not null && CaravanAway(world, from, town)) || (to is not null && CaravanAway(world, to, town)))
                {
                    PostFactionMessage(world, town.Owner, $"{name} cannot change caravans while a caravan they would leave or join is loading or on the road.");
                    return true;
                }
                if (from is not null)
                {
                    from.Members.Remove(id);
                    from.Pinned.Remove(id);
                }
                if (to is null)
                {
                    _benchedGuards.Add(id);
                    TownOf(key).Tell(world.GameHours, $"{name} is kept out of the caravans");
                }
                else
                {
                    _benchedGuards.Remove(id);
                    to.Members.Add(id);
                    to.Pinned.Add(id);
                    TownOf(key).Tell(world.GameHours, $"{name} now guards Caravan {to.Number}");
                }
                Log($"{town.Name}: {name} set by hand to {(to is null ? "no caravan" : $"caravan {to.Number}")}");
                _dirty = true;
                return true;
            }
            case SetAnimalCaravan set:
            {
                if (world.Buildings.FindTown(set.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                if (set.Animal.IsNone || !world.Characters.TryResolveNext(set.Animal, out int aslot)
                    || world.Characters.Cold(aslot) is not { LastingId.IsNone: false } acold) return true;
                ulong id = acold.LastingId.Value;
                if (!_animals.TryGetValue(id, out var rec) || rec.Town != key || !IsCaravanAnimal(rec)) return true;
                var from = CaravanOfAnimal(id);
                var to = set.Number == 0 ? null : FindCaravan(key, set.Number);
                if (set.Number != 0 && to is null) return true;
                if ((from is not null && CaravanAway(world, from, town)) || (to is not null && CaravanAway(world, to, town)))
                {
                    PostFactionMessage(world, town.Owner, $"{rec.Name} cannot change caravans while a caravan it would leave or join is loading or on the road.");
                    return true;
                }
                if (from is not null)
                {
                    from.Animals.Remove(id);
                    from.PinnedAnimals.Remove(id);
                }
                if (to is null)
                {
                    _benchedAnimals.Add(id);
                    TownOf(key).Tell(world.GameHours, $"{rec.Name} is kept out of the caravans");
                }
                else
                {
                    _benchedAnimals.Remove(id);
                    to.Animals.Add(id);
                    to.PinnedAnimals.Add(id);
                    TownOf(key).Tell(world.GameHours, $"{rec.Name} now goes with Caravan {to.Number}");
                }
                Log($"{town.Name}: animal {rec.Name} set by hand to {(to is null ? "no caravan" : $"caravan {to.Number}")}");
                _dirty = true;
                return true;
            }
            case ArrangeCaravans arrange:
            {
                if (FindTownByNumber(world, arrange.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                Arrange(world, town, key, unpin: true);
                TownOf(key).Tell(world.GameHours, "caravan guards and animals rearranged evenly over the caravans at home");
                return true;
            }
            case SetCaravanApproved approve:
            {
                if (FindTownByNumber(world, approve.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                if (FindCaravan(key, approve.Number) is not { } caravan || caravan.Approved == approve.On) return true;
                if (approve.On && caravan.Leader == 0) return true;
                caravan.Approved = approve.On;
                int guards = caravan.Members.Count;
                var news = TownOf(key);
                if (!approve.On) news.Tell(world.GameHours, $"Caravan {caravan.Number} held: it stays home after its current trip");
                else if (guards == 0) news.Tell(world.GameHours, $"Caravan {caravan.Number} sent out with no guards; it now trades on its own");
                else if (guards == 1) news.Tell(world.GameHours, $"Caravan {caravan.Number} sent out with 1 guard; it now trades on its own");
                else news.Tell(world.GameHours, $"Caravan {caravan.Number} sent out with {guards} guards; it now trades on its own");
                Log($"{town.Name}: caravan {caravan.Number} {(approve.On ? "approved" : "held")} ({guards} guards)");
                _dirty = true;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Shares out the town's caravan guards, pack animals and caravan guard animals over its caravans at home that have a leader, each pool on
    /// its own and as evenly as it divides (any remainder one each to the lowest-numbered caravans). Those placed by hand stay where they are
    /// and count toward their caravan's share; those kept out by hand and the people and animals of caravans on the road are left alone. Anyone
    /// already in a caravan stays in it while it is within its share, so a repeat changes nothing. <paramref name="unpin"/> first clears every
    /// by-hand placement in the caravans at home and the town's bench.
    /// </summary>
    void Arrange(World world, PlayerTown town, string key, bool unpin)
    {
        var home = new List<Caravan>();
        var away = new HashSet<Caravan>();
        foreach (var c in _caravans)
        {
            if (c.Town != key) continue;
            if (CaravanAway(world, c, town)) away.Add(c);
            else if (c.Leader != 0) home.Add(c);
        }

        if (unpin)
        {
            foreach (var c in home)
            {
                c.Pinned.Clear();
                c.PinnedAnimals.Clear();
            }
            foreach (var pool in AllPools)
                foreach (ulong id in PoolIds(key, pool)) BenchOf(pool).Remove(id);
        }

        bool changed = false;
        foreach (var pool in AllPools) changed |= ArrangePool(key, pool, home, away);

        // Caravans with neither a leader nor anyone left in them go.
        int removed = _caravans.RemoveAll(c => c.Town == key && c.Empty);
        if (changed || removed > 0)
        {
            Log($"{town.Name}: caravans arranged: {string.Join(", ", home.Select(c => $"{c.Number}={c.Members.Count}" + (c.Animals.Count > 0 ? $"+{c.Animals.Count} animals" : "")))}");
            _dirty = true;
        }
    }

    /// <summary>
    /// <see cref="Arrange"/> for one pool. True when anyone moved.
    /// </summary>
    bool ArrangePool(string key, CaravanPool pool, List<Caravan> home, HashSet<Caravan> away)
    {
        var bench = BenchOf(pool);

        // Free: the pool's members that are not kept out, not pinned at home, not in a caravan on the road and not in a caravan at home
        // waiting for a new leader.
        var free = new List<ulong>();
        foreach (ulong id in PoolIds(key, pool))
        {
            if (bench.Contains(id)) continue;
            var of = CaravanHolding(id, pool);
            if (of is not null && (away.Contains(of) || PinsOf(of, pool).Contains(id) || of.Leader == 0)) continue;
            free.Add(id);
        }

        // The size each caravan at home should end at, in this pool: its pinned ones, then the free ones one at a time to the smallest.
        var size = new int[home.Count];
        for (int i = 0; i < home.Count; i++) size[i] = CountInPool(PinsOf(home[i], pool), key, pool);
        for (int u = 0; u < free.Count && home.Count > 0; u++)
        {
            int best = 0;
            for (int i = 1; i < home.Count; i++) if (size[i] < size[best]) best = i;
            size[best]++;
        }

        // Keep unpinned ones within each caravan's share; the rest are placed again.
        bool changed = false;
        var loose = new SortedSet<ulong>();
        foreach (ulong id in free)
        {
            var of = CaravanHolding(id, pool);
            if (of is null || home.IndexOf(of) < 0)
            {
                if (of is not null && ListOf(of, pool).Remove(id)) changed = true;
                loose.Add(id);
            }
        }
        for (int i = 0; i < home.Count; i++)
        {
            var list = ListOf(home[i], pool);
            var pins = PinsOf(home[i], pool);
            int have = CountInPool(list, key, pool);
            for (int m = list.Count - 1; m >= 0 && have > size[i]; m--)
            {
                ulong id = list[m];
                if (pins.Contains(id) || !InPool(id, key, pool)) continue;
                list.RemoveAt(m);
                have--;
                loose.Add(id);
                changed = true;
            }
        }
        foreach (ulong id in loose)
            for (int i = 0; i < home.Count; i++)
            {
                var list = ListOf(home[i], pool);
                if (CountInPool(list, key, pool) >= size[i]) continue;
                list.Add(id);
                changed = true;
                break;
            }
        return changed;
    }

    /// <summary>
    /// Once a second: builds caravans after a save from before them, keeps every trader in a caravan and every caravan's guards current, and
    /// with a steward in town keeps the caravans at home arranged.
    /// </summary>
    void StepCaravans(World world)
    {
        if (_caravansFromOldSave)
        {
            _caravansFromOldSave = false;
            var told = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (id, key) in _traders)
            {
                SeatTrader(world, key, id, tell: false);
                if (CaravanLedBy(id) is { } c && _traderTrips.ContainsKey(id)) c.Approved = true;
                if (told.Add(key))
                    TownOf(key).Tell(world.GameHours, "Caravans now wait for you to send them out: Work tab, Caravan traders");
            }
            // A guard saved while escorting a trader goes with that trader's caravan, so nobody walks off the road mid-trip; a guard
            // escorting a fellow guard (one carrying the downed trader home) follows that guard, in a second pass.
            var table = world.Characters;
            for (int pass = 0; pass < 2; pass++)
                foreach (var (gid, _) in _caravanGuards)
                {
                    if (CaravanOfGuard(gid) is not null) continue;
                    var gc = world.LastingIds.Find(new LastingId(gid));
                    if (gc.IsNone || !table.TryResolveNext(gc, out int gslot) || table.Cold(gslot) is not { } gcold) continue;
                    foreach (var job in gcold.Jobs)
                    {
                        if (job.Type != TaskType.Bodyguard || job.Character.IsNone || !table.TryResolveNext(job.Character, out int tslot)) continue;
                        if (table.Cold(tslot) is not { LastingId.IsNone: false } tcold) continue;
                        ulong target = tcold.LastingId.Value;
                        if ((pass == 0 ? CaravanLedBy(target) : CaravanOfGuard(target)) is not { } led) continue;
                        led.Members.Add(gid);
                        Log($"{FindTown(world, led.Town)?.Name ?? led.Town}: {gcold.Name} was escorting {tcold.Name}, so guards Caravan {led.Number}");
                        break;
                    }
                }
            foreach (var key in _caravanGuards.Values.Distinct().ToList())
                if (FindTown(world, key) is { } town) Arrange(world, town, key, unpin: false);
        }
        if (_caravanAnimalsFromOldSave)
        {
            _caravanAnimalsFromOldSave = false;
            // A pack or guard animal saved following a trader (or the caravan guard carrying one) goes with that trader's caravan.
            var table = world.Characters;
            var towns = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (aid, rec) in _animals)
            {
                if (!IsCaravanAnimal(rec)) continue;
                towns.Add(rec.Town);
                if (CaravanOfAnimal(aid) is not null) continue;
                var ac = world.LastingIds.Find(new LastingId(aid));
                if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || table.Cold(aslot) is not { } acold) continue;
                foreach (var job in acold.Jobs)
                {
                    if (job.Type is not (TaskType.Bodyguard or TaskType.StayCloseToTarget) || job.Character.IsNone) continue;
                    if (!table.TryResolveNext(job.Character, out int tslot) || table.Cold(tslot) is not { LastingId.IsNone: false } tcold) continue;
                    ulong target = tcold.LastingId.Value;
                    if ((CaravanLedBy(target) ?? CaravanOfGuard(target)) is not { } led || led.Town != rec.Town) continue;
                    led.Animals.Add(aid);
                    Log($"{FindTown(world, led.Town)?.Name ?? led.Town}: {acold.Name} was following {tcold.Name}, so goes with Caravan {led.Number}");
                    break;
                }
            }
            foreach (var key in towns)
                if (FindTown(world, key) is { } town) Arrange(world, town, key, unpin: false);
            _dirty = true;
        }

        // Traders who lost their caravan (a load, a line change elsewhere) get one; guards who left the line leave their caravan.
        foreach (var (id, key) in _traders)
            if (CaravanLedBy(id) is null) SeatTrader(world, key, id);
        for (int i = _caravans.Count - 1; i >= 0; i--)
        {
            var c = _caravans[i];
            if (c.Leader != 0 && !_traders.ContainsKey(c.Leader)) { c.Leader = 0; c.Approved = false; _dirty = true; }
            int gone = c.Members.RemoveAll(m => !_caravanGuards.ContainsKey(m));
            if (gone > 0) { c.Pinned.RemoveWhere(m => !_caravanGuards.ContainsKey(m)); _dirty = true; }
            // Animals that died, left the town or took another role leave their caravan.
            gone = c.Animals.RemoveAll(a => !_animals.TryGetValue(a, out var ar) || ar.Town != c.Town || !IsCaravanAnimal(ar));
            if (gone > 0) { c.PinnedAnimals.RemoveWhere(a => !c.Animals.Contains(a)); _dirty = true; }
            // A trader taken off the line leaves their caravan to be dissolved once it is home: the guards and animals not placed by hand go
            // back to the pool, and those placed by hand keep the number for the next trader. A caravan whose trader died keeps everyone.
            if (c.Leader == 0 && !c.WaitsForLeader && (c.Members.Count > c.Pinned.Count || c.Animals.Count > c.PinnedAnimals.Count)
                && FindTown(world, c.Town) is { } ctown && !CaravanAway(world, c, ctown))
            {
                c.Members.RemoveAll(m => !c.Pinned.Contains(m));
                c.Animals.RemoveAll(a => !c.PinnedAnimals.Contains(a));
                Log($"{ctown.Name}: Caravan {c.Number} has no trader; its guards and animals go back to the pool");
                _dirty = true;
            }
            if (c.Empty) { _caravans.RemoveAt(i); _dirty = true; }
        }
        _benchedGuards.RemoveWhere(id => !_caravanGuards.ContainsKey(id));
        _benchedAnimals.RemoveWhere(id => !_animals.TryGetValue(id, out var ba) || !IsCaravanAnimal(ba));

        var keys = new SortedSet<string>(_caravanGuards.Values, StringComparer.Ordinal);
        foreach (var (_, a) in _animals) if (IsCaravanAnimal(a)) keys.Add(a.Town);
        foreach (var key in keys)
        {
            if (FindTown(world, key) is not { } town) continue;
            if (StewardHere(world, town, TownOf(key)) is not null) Arrange(world, town, key, unpin: false);
            else FillLoose(world, town, key);
        }
    }

    /// <summary>
    /// With no steward to arrange them: each caravan guard, pack animal and caravan guard animal of the town in no caravan (and not kept out by
    /// hand) joins the caravan at home with a leader and the fewest of its kind, lowest number first. Nobody already in a caravan is moved.
    /// </summary>
    void FillLoose(World world, PlayerTown town, string key)
    {
        List<Caravan>? home = null;
        foreach (var pool in AllPools)
        {
            var bench = BenchOf(pool);
            foreach (ulong id in PoolIds(key, pool))
            {
                if (bench.Contains(id) || CaravanHolding(id, pool) is not null) continue;
                if (home is null)
                {
                    home = [];
                    foreach (var c in _caravans)
                        if (c.Town == key && c.Leader != 0 && !CaravanAway(world, c, town)) home.Add(c);
                }
                if (home.Count == 0) return;
                var best = home[0];
                int bestCount = CountInPool(ListOf(best, pool), key, pool);
                foreach (var c in home)
                {
                    int n = CountInPool(ListOf(c, pool), key, pool);
                    if (n < bestCount) { best = c; bestCount = n; }
                }
                ListOf(best, pool).Add(id);
                string name = pool == CaravanPool.Guards
                    ? $"caravan guard {(_residents.TryGetValue(id, out var r) ? r.Name : id.ToString())}"
                    : $"{(pool == CaravanPool.PackAnimals ? "pack animal" : "caravan guard animal")} {_animals[id].Name}";
                Log($"{town.Name}: {name} joined Caravan {best.Number}");
                _dirty = true;
            }
        }
    }

    void WriteCaravans(BinaryWriter w)
    {
        w.Write(_caravans.Count);
        foreach (var c in _caravans)
        {
            w.Write(c.Town);
            w.Write(c.Number);
            w.Write(c.Leader);
            w.Write(c.Approved);
            w.Write(c.WaitsForLeader);
            w.Write(c.RoadLead);
            w.Write(c.Members.Count);
            foreach (ulong m in c.Members)
            {
                w.Write(m);
                w.Write(c.Pinned.Contains(m));
            }
            w.Write(c.Animals.Count);
            foreach (ulong a in c.Animals)
            {
                w.Write(a);
                w.Write(c.PinnedAnimals.Contains(a));
            }
            w.Write(c.Destination);
            w.Write((int)c.ReturnGoods);
        }
        w.Write(_benchedGuards.Count);
        foreach (ulong id in _benchedGuards) w.Write(id);
        w.Write(_caravansFromOldSave);
        w.Write(_benchedAnimals.Count);
        foreach (ulong id in _benchedAnimals) w.Write(id);
        w.Write(_caravanAnimalsFromOldSave);
    }

    void ReadCaravans(BinaryReader r, int version)
    {
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var c = new Caravan { Town = r.ReadString(), Number = r.ReadInt32() };
            c.Leader = r.ReadUInt64();
            c.Approved = r.ReadBoolean();
            // Before format 24, every caravan without a trader was one waiting for a new trader.
            c.WaitsForLeader = version >= 24 ? r.ReadBoolean() : c.Leader == 0;
            if (version >= 25) c.RoadLead = r.ReadUInt64();
            for (int m = r.ReadInt32(); m > 0; m--)
            {
                ulong id = r.ReadUInt64();
                c.Members.Add(id);
                if (r.ReadBoolean()) c.Pinned.Add(id);
            }
            if (version >= 26)
                for (int m = r.ReadInt32(); m > 0; m--)
                {
                    ulong id = r.ReadUInt64();
                    c.Animals.Add(id);
                    if (r.ReadBoolean()) c.PinnedAnimals.Add(id);
                }
            if (version >= 42)
            {
                c.Destination = r.ReadString();
                c.ReturnGoods = (Goods)r.ReadInt32();
            }
            _caravans.Add(c);
        }
        for (int n = r.ReadInt32(); n > 0; n--) _benchedGuards.Add(r.ReadUInt64());
        _caravansFromOldSave = r.ReadBoolean();
        if (version >= 26)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _benchedAnimals.Add(r.ReadUInt64());
            _caravanAnimalsFromOldSave = r.ReadBoolean();
        }
        else _caravanAnimalsFromOldSave = true;
        SortCaravans();
    }

    void HashCaravans(ref StateHasher hasher)
    {
        foreach (var c in _caravans)
        {
            hasher.Add(Rng.StableHash(c.Town) + 990);
            hasher.Add(c.Number);
            hasher.Add(c.Leader);
            hasher.Add(c.Approved ? 1 : 0);
            hasher.Add(c.WaitsForLeader ? 1 : 0);
            hasher.Add(c.RoadLead);
            foreach (ulong m in c.Members)
            {
                hasher.Add(m);
                hasher.Add(c.Pinned.Contains(m) ? 1 : 0);
            }
            foreach (ulong a in c.Animals)
            {
                hasher.Add(a + 2026);
                hasher.Add(c.PinnedAnimals.Contains(a) ? 1 : 0);
            }
            hasher.Add(Rng.StableHash(c.Destination) + 2031);
            hasher.Add((int)c.ReturnGoods + 2033);
        }
        foreach (ulong id in _benchedGuards) hasher.Add(id + 995);
        hasher.Add(_caravansFromOldSave ? 997 : 996);
        foreach (ulong id in _benchedAnimals) hasher.Add(id + 2027);
        hasher.Add(_caravanAnimalsFromOldSave ? 2029 : 2028);
    }

    #endregion
}
