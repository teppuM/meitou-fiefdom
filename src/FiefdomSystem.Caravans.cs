using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// Puts a caravan guard into one of the town's caravans by hand (pinned there), or with <paramref name="Number"/> 0 keeps them out of every
/// caravan (pinned to none).
/// </summary>
public sealed record SetGuardCaravan(int Town, CharacterId Guard, int Number) : SettlerCommand;

/// <summary>
/// Splits a town's caravan guards evenly over its caravans at home, clearing every by-hand placement first.
/// </summary>
public sealed record ArrangeCaravans(int Town) : SettlerCommand;

/// <summary>
/// Sends a caravan out (it then trades on its own) or holds it at home once its current trip ends.
/// </summary>
public sealed record SetCaravanApproved(int Town, int Number, bool On) : SettlerCommand;

/// <summary>
/// One of a town's caravans: its number, the trader leading it (0 while it waits for one), whether the player has sent it out, and the caravan
/// guards that walk with it, with those placed by hand (pinned). Saved from format 23.
/// </summary>
public sealed class Caravan
{
    public required string Town { get; init; }
    public required int Number { get; init; }
    public ulong Leader { get; set; }
    public bool Approved { get; set; }
    public List<ulong> Members { get; } = [];
    public SortedSet<ulong> Pinned { get; } = [];

    /// <summary>
    /// The leader died: the guards stay together and wait for a new trader. When a leader is only taken off the line, this stays false and
    /// the caravan's guards not placed by hand go back to the pool once it is home.
    /// </summary>
    public bool WaitsForLeader { get; set; }

    /// <summary>
    /// The caravan's own person last seen leading its road squad, so the news says once when a guard takes over, whoever moved them to the
    /// front (Fiefdom, or the game itself when a leader dies). Saved from format 25.
    /// </summary>
    public ulong RoadLead { get; set; }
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
    /// Whether a caravan is out on the road: its trader is on a trip past loading, or a member is outside the town. Caravans out are never
    /// rearranged.
    /// </summary>
    bool CaravanAway(World world, Caravan caravan, PlayerTown town)
    {
        if (_traderTrips.TryGetValue(caravan.Leader, out var trip) && trip.Stage != TraderStage.Loading) return true;
        var table = world.Characters;
        foreach (ulong m in caravan.Members.Append(caravan.Leader))
        {
            if (m == 0) continue;
            var c = world.LastingIds.Find(new LastingId(m));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Next[slot].Alive && !InTown(table.Next[slot].Position, town)) return true;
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
        if (caravan.Members.Count == 0) _caravans.Remove(caravan);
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
            if (caravan.Leader == 0 && caravan.Members.Count == 0) _caravans.Remove(caravan);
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
                if (world.Buildings.FindTown(set.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = ResidentLasting(world, set.Guard);
                if (id == 0 || !_caravanGuards.TryGetValue(id, out var guardTown) || guardTown != key) return true;
                var from = CaravanOfGuard(id);
                var to = set.Number == 0 ? null : FindCaravan(key, set.Number);
                if (set.Number != 0 && to is null) return true;
                string name = _residents[id].Name;
                if ((from is not null && CaravanAway(world, from, town)) || (to is not null && CaravanAway(world, to, town)))
                {
                    world.Post($"{name} cannot change caravans while a caravan they would leave or join is on the road.");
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
            case ArrangeCaravans arrange:
            {
                if (world.Buildings.FindTown(arrange.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                Arrange(world, town, key, unpin: true);
                TownOf(key).Tell(world.GameHours, "caravan guards rearranged evenly over the caravans at home");
                return true;
            }
            case SetCaravanApproved approve:
            {
                if (world.Buildings.FindTown(approve.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                if (FindCaravan(key, approve.Number) is not { } caravan || caravan.Approved == approve.On) return true;
                if (approve.On && caravan.Leader == 0) return true;
                caravan.Approved = approve.On;
                int guards = caravan.Members.Count;
                TownOf(key).Tell(world.GameHours, approve.On
                    ? $"Caravan {caravan.Number} sent out with {(guards == 0 ? "no guards" : guards == 1 ? "1 guard" : $"{guards} guards")}; it now trades on its own"
                    : $"Caravan {caravan.Number} held: it stays home after its current trip");
                Log($"{town.Name}: caravan {caravan.Number} {(approve.On ? "approved" : "held")} ({guards} guards)");
                _dirty = true;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Splits the town's caravan guards over its caravans at home that have a leader, as evenly as they divide (any remainder one each to the
    /// lowest-numbered caravans). Guards placed by hand stay where they are and count toward their caravan's share; benched guards and the
    /// members of caravans on the road are left alone. Members already in a caravan stay in it while it is within its share, so a repeat
    /// changes nothing. <paramref name="unpin"/> first clears every by-hand placement in the caravans at home and the bench.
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
            foreach (var c in home) c.Pinned.Clear();
            foreach (var (id, gk) in _caravanGuards) if (gk == key) _benchedGuards.Remove(id);
        }

        // Free guards: the town's caravan guards that are not benched, not pinned at home and not in a caravan on the road.
        var free = new List<ulong>();
        foreach (var (id, gk) in _caravanGuards)
        {
            if (gk != key || _benchedGuards.Contains(id)) continue;
            var of = CaravanOfGuard(id);
            // Members of a caravan on the road, pinned members, and members of a caravan at home waiting for a new leader stay put.
            if (of is not null && (away.Contains(of) || of.Pinned.Contains(id) || of.Leader == 0)) continue;
            free.Add(id);
        }

        // The size each caravan at home should end at: its pinned guards, then the free guards one at a time to the smallest.
        var size = new int[home.Count];
        for (int i = 0; i < home.Count; i++) size[i] = home[i].Pinned.Count;
        for (int u = 0; u < free.Count && home.Count > 0; u++)
        {
            int best = 0;
            for (int i = 1; i < home.Count; i++) if (size[i] < size[best]) best = i;
            size[best]++;
        }

        // Keep unpinned members within each caravan's share; the rest go back to the free list.
        bool changed = false;
        var loose = new SortedSet<ulong>();
        foreach (ulong id in free)
        {
            var of = CaravanOfGuard(id);
            int at = of is null ? -1 : home.IndexOf(of);
            if (at < 0)
            {
                if (of is not null && of.Members.Remove(id)) changed = true;
                loose.Add(id);
            }
        }
        for (int i = 0; i < home.Count; i++)
        {
            var c = home[i];
            for (int m = c.Members.Count - 1; m >= 0 && c.Members.Count > size[i]; m--)
            {
                ulong id = c.Members[m];
                if (c.Pinned.Contains(id)) continue;
                c.Members.RemoveAt(m);
                loose.Add(id);
                changed = true;
            }
        }
        foreach (ulong id in loose)
            for (int i = 0; i < home.Count; i++)
                if (home[i].Members.Count < size[i])
                {
                    home[i].Members.Add(id);
                    changed = true;
                    break;
                }

        // Caravans with neither a leader nor anyone left in them go.
        int removed = _caravans.RemoveAll(c => c.Town == key && c.Leader == 0 && c.Members.Count == 0);
        if (changed || removed > 0)
        {
            Log($"{town.Name}: caravans arranged: {string.Join(", ", home.Select(c => $"{c.Number}={c.Members.Count}"))}");
            _dirty = true;
        }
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
                        Log($"{led.Town}: {gcold.Name} was escorting {tcold.Name}, so guards Caravan {led.Number}");
                        break;
                    }
                }
            foreach (var key in _caravanGuards.Values.Distinct().ToList())
                if (FindTown(world, key) is { } town) Arrange(world, town, key, unpin: false);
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
            // A trader taken off the line leaves their caravan to be dissolved once it is home: the guards not placed by hand go back to
            // the pool, and those placed by hand keep the number for the next trader. A caravan whose trader died keeps everyone.
            if (c.Leader == 0 && !c.WaitsForLeader && c.Members.Count > c.Pinned.Count
                && FindTown(world, c.Town) is { } ctown && !CaravanAway(world, c, ctown))
            {
                c.Members.RemoveAll(m => !c.Pinned.Contains(m));
                Log($"{ctown.Name}: Caravan {c.Number} has no trader; its guards go back to the pool");
                _dirty = true;
            }
            if (c.Leader == 0 && c.Members.Count == 0) { _caravans.RemoveAt(i); _dirty = true; }
        }
        _benchedGuards.RemoveWhere(id => !_caravanGuards.ContainsKey(id));

        foreach (var key in _caravanGuards.Values.Distinct().ToList())
        {
            if (FindTown(world, key) is not { } town) continue;
            if (StewardHere(world, town, TownOf(key)) is not null) Arrange(world, town, key, unpin: false);
            else FillLoose(world, town, key);
        }
    }

    /// <summary>
    /// With no steward to arrange them: each of the town's caravan guards in no caravan (and not set to none by hand) joins the caravan at
    /// home with a leader and the fewest guards, lowest number first. Nobody already in a caravan is moved.
    /// </summary>
    void FillLoose(World world, PlayerTown town, string key)
    {
        bool anyLoose = false;
        foreach (var (id, gk) in _caravanGuards)
            if (gk == key && !_benchedGuards.Contains(id) && CaravanOfGuard(id) is null) { anyLoose = true; break; }
        if (!anyLoose) return;
        var home = new List<Caravan>();
        foreach (var c in _caravans)
            if (c.Town == key && c.Leader != 0 && !CaravanAway(world, c, town)) home.Add(c);
        if (home.Count == 0) return;
        foreach (var (id, gk) in _caravanGuards)
        {
            if (gk != key || _benchedGuards.Contains(id) || CaravanOfGuard(id) is not null) continue;
            var best = home[0];
            foreach (var c in home) if (c.Members.Count < best.Members.Count) best = c;
            best.Members.Add(id);
            Log($"{town.Name}: caravan guard {(_residents.TryGetValue(id, out var r) ? r.Name : id.ToString())} joined Caravan {best.Number}");
            _dirty = true;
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
        }
        w.Write(_benchedGuards.Count);
        foreach (ulong id in _benchedGuards) w.Write(id);
        w.Write(_caravansFromOldSave);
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
            _caravans.Add(c);
        }
        for (int n = r.ReadInt32(); n > 0; n--) _benchedGuards.Add(r.ReadUInt64());
        _caravansFromOldSave = r.ReadBoolean();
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
        }
        foreach (ulong id in _benchedGuards) hasher.Add(id + 995);
        hasher.Add(_caravansFromOldSave ? 997 : 996);
    }

    #endregion
}
