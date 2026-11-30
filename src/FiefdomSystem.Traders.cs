using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Sets the destination NPC town for a Fiefdom town's traders (empty string: nearest friendly town).
/// </summary>
public sealed record SetTraderDestination(int Town, string Destination) : SettlerCommand;

/// <summary>
/// Toggles a goods category that a Fiefdom town's traders may export from town stock above reserve.
/// </summary>
public sealed record SetTraderGoods(int Town, Goods Kind, bool On) : SettlerCommand;

/// <summary>
/// Where a town trader's caravan trip currently is.
/// </summary>
public enum TraderStage : byte
{
    Loading = 0,
    Outbound = 1,
    Returning = 2,
}

/// <summary>
/// A town trader's active caravan trip (saved in format 18).
/// </summary>
public sealed class TraderTrip
{
    public required string Town { get; init; }
    public required string DestinationId { get; set; }
    public required string DestinationName { get; set; }
    public Vector3 DestinationPos { get; set; }
    public TraderStage Stage { get; set; }
    public double StartedAt { get; set; }
    public double ExpectedArrive { get; set; }
    public int CargoUnits { get; set; }
    public List<string> Manifest { get; } = [];
    public string? LoadBox;
    public long LastWalkTick;

    public void Write(BinaryWriter w)
    {
        w.Write(Town);
        w.Write(DestinationId);
        w.Write(DestinationName);
        w.Write(DestinationPos.X);
        w.Write(DestinationPos.Y);
        w.Write(DestinationPos.Z);
        w.Write((byte)Stage);
        w.Write(StartedAt);
        w.Write(ExpectedArrive);
        w.Write(CargoUnits);
        w.Write(Manifest.Count);
        foreach (string r in Manifest) w.Write(r);
    }

    public static TraderTrip Read(BinaryReader r)
    {
        var trip = new TraderTrip
        {
            Town = r.ReadString(),
            DestinationId = r.ReadString(),
            DestinationName = r.ReadString(),
            DestinationPos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
            Stage = (TraderStage)r.ReadByte(),
            StartedAt = r.ReadDouble(),
            ExpectedArrive = r.ReadDouble(),
            CargoUnits = r.ReadInt32(),
        };
        for (int n = r.ReadInt32(); n > 0; n--) trip.Manifest.Add(r.ReadString());
        return trip;
    }

    public void Hash(ref StateHasher h)
    {
        h.Add(Rng.StableHash(Town));
        h.Add(Rng.StableHash(DestinationId));
        h.Add((int)Stage);
        h.Add((long)(StartedAt * 100));
        h.Add((long)(ExpectedArrive * 100));
        h.Add(CargoUnits);
        h.Add(Manifest.Count);
    }
}

public sealed partial class FiefdomSystem
{
    #region Town traders

    /// <summary>
    /// Fiefdom's claimed job row for town traders carrying surplus goods to friendly NPC towns. Permanent: never renumber.
    /// </summary>
    public const int TraderRow = 7315;

    /// <summary>
    /// The town traders' Work tab line key prefix.
    /// </summary>
    public const string TraderLine = "traders|";

    /// <summary>
    /// The caravan guards' Work tab line key prefix.
    /// </summary>
    public const string CaravanGuardLine = "caravan-guards|";

    /// <summary>
    /// Default goods categories exported by town traders (all categories; town reserves are always protected).
    /// </summary>
    public const Goods DefaultTraderGoods = Goods.Food | Goods.Medicine | Goods.Drugs | Goods.Weapons | Goods.Armour | Goods.Bags | Goods.Robotics | Goods.Other;

    /// <summary>
    /// Hours a trader rests in town between caravan runs.
    /// </summary>
    const double TraderCooldownHours = 6.0;

    /// <summary>
    /// Maximum units one trader loads per caravan run.
    /// </summary>
    const int TraderMaxCargoUnits = 12;

    /// <summary>
    /// The town traders, by lasting id, with their town's key (saved in format 18).
    /// </summary>
    readonly SortedDictionary<ulong, string> _traders = [];

    /// <summary>
    /// The caravan guards who escort town traders on caravan runs, by lasting id, with their town's key (saved in format 19).
    /// </summary>
    readonly SortedDictionary<ulong, string> _caravanGuards = [];

    /// <summary>
    /// Active caravan trips by trader lasting id (saved in format 18).
    /// </summary>
    readonly SortedDictionary<ulong, TraderTrip> _traderTrips = [];

    /// <summary>
    /// Game hour until which a trader rests before starting another run (not saved).
    /// </summary>
    readonly Dictionary<ulong, double> _traderCooldown = [];

    /// <summary>
    /// How many town traders a town may have: one to start, plus one for every ten residents.
    /// </summary>
    int TraderPlaces(string key) => Math.Max(1, ResidentsOf(key) / 10 + 1);

    /// <summary>
    /// How many caravan guards a town may have: two per assigned town trader (at least two).
    /// </summary>
    int CaravanGuardPlaces(string key) => Math.Max(2, _traders.Count(t => t.Value == key) * 2);

    /// <summary>
    /// Lists friendly or neutral NPC towns reachable for trading, sorted by distance from <paramref name="town"/>.
    /// </summary>
    List<(string Id, string Name, Vector3 Pos, float Distance)> FriendlyTradeTowns(World world, PlayerTown town)
    {
        var centre = Centre(town);
        var list = new List<(string Id, string Name, Vector3 Pos, float Distance)>();
        int playerFaction = world.Player.Faction;

        foreach (var site in _data.Sites)
        {
            var rec = site.Town;
            if (string.IsNullOrWhiteSpace(rec.Name)) continue;
            // Only real inhabited settlements (Outpost/Waystation = 1, Town = 2, Village = 3; never Ruins = 4 or secret/empty sites).
            if (rec.Type is not (Meitou.Data.Gameplay.TownType.Outpost or Meitou.Data.Gameplay.TownType.Town or Meitou.Data.Gameplay.TownType.Village)) continue;
            if (rec.IsSecret || (rec.Residents.Count == 0 && rec.BarSquads.Count == 0)) continue;
            int faction = rec.Faction is { Length: > 0 } fid ? _data.FactionIndex(fid) : -1;
            if (faction < 0 || faction == playerFaction) continue;
            if (AggroSystem.IsEnemy(_data.Relations, playerFaction, faction)) continue;

            float d = Vector2.Distance(centre, new Vector2(site.Position.X, site.Position.Z));
            if (d < town.Radius + 200f) continue;
            string id = !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : rec.Id;
            list.Add((id, rec.Name, site.Position, d));
        }

        list.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        return list;
    }

    /// <summary>
    /// Picks the destination town for a trader of <paramref name="town"/>: the configured destination if still friendly, else the nearest friendly
    /// town.
    /// </summary>
    (string Id, string Name, Vector3 Pos, float Distance)? PickTradeDestination(World world, PlayerTown town, TownState state)
    {
        var candidates = FriendlyTradeTowns(world, town);
        if (candidates.Count == 0) return null;
        if (!string.IsNullOrEmpty(state.TraderDestination))
        {
            foreach (var c in candidates)
                if (c.Id == state.TraderDestination) return c;
        }
        return candidates[0];
    }

    /// <summary>
    /// Checks whether destination town <paramref name="destId"/>'s faction is currently hostile to the player.
    /// </summary>
    bool IsTradeDestinationHostile(World world, string destId)
    {
        int playerFaction = world.Player.Faction;
        foreach (var site in _data.Sites)
        {
            string id = !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : site.Town.Id;
            if (id != destId) continue;
            int faction = site.Town.Faction is { Length: > 0 } fid ? _data.FactionIndex(fid) : -1;
            return faction >= 0 && AggroSystem.IsEnemy(_data.Relations, playerFaction, faction);
        }
        return false;
    }

    /// <summary>
    /// Applies a trader line or configuration command; false when it is not one.
    /// </summary>
    bool ApplyTraders(World world, SettlerCommand command)
    {
        switch (command)
        {
            case SetTraderDestination dest:
                if (world.Buildings.FindTown(dest.Town) is not { } dt || !IsFiefdom(world, dt) || KeyOf(dt) is not { } dkey) return true;
                var dstate = TownOf(dkey);
                dstate.TraderDestination = dest.Destination ?? "";
                string dlabel = string.IsNullOrEmpty(dstate.TraderDestination) ? "nearest friendly town" : dstate.TraderDestination;
                foreach (var t in FriendlyTradeTowns(world, dt))
                    if (t.Id == dstate.TraderDestination) { dlabel = t.Name; break; }
                dstate.Tell(world.GameHours, $"town traders now trade with {dlabel}");
                _dirty = true;
                return true;

            case SetTraderGoods tg:
                if (world.Buildings.FindTown(tg.Town) is not { } gt || !IsFiefdom(world, gt) || KeyOf(gt) is not { } gkey) return true;
                var gstate = TownOf(gkey);
                if (tg.On) gstate.TraderGoods |= tg.Kind;
                else gstate.TraderGoods &= ~tg.Kind;
                _dirty = true;
                return true;

            case AddWorker add when add.Line.StartsWith(TraderLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? IdleResidents(world, key).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || IsGuard(id) || _traders.Count(t => t.Value == key) >= TraderPlaces(key)) return true;
                ClearOtherRoles(world, id);
                _traders[id] = key;
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a town trader");
                Log($"{town.Name}: {_residents[id].Name} is a town trader");
                _dirty = true;
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(TraderLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                var last = _traders.Where(t => t.Value == rkey).Select(t => t.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopTrader(world, last);
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character) is var cid and not 0 && _traders.ContainsKey(cid):
                StopTrader(world, cid);
                return true;

            case AddWorker add when add.Line.StartsWith(CaravanGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } ctown || !IsFiefdom(world, ctown) || KeyOf(ctown) is not { } ckey) return true;
                ulong cgid = add.Character.IsNone ? IdleResidents(world, ckey).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (cgid == 0 || _residents[cgid].Town != ckey || IsGuard(cgid) || _caravanGuards.Count(g => g.Value == ckey) >= CaravanGuardPlaces(ckey)) return true;
                ClearOtherRoles(world, cgid);
                _caravanGuards[cgid] = ckey;
                TownOf(ckey).Tell(world.GameHours, $"{_residents[cgid].Name} is now a caravan guard");
                Log($"{ctown.Name}: {_residents[cgid].Name} is a caravan guard");
                _dirty = true;
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(CaravanGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } crt || KeyOf(crt) is not { } crkey) return true;
                var clast = _caravanGuards.Where(g => g.Value == crkey).Select(g => g.Key).DefaultIfEmpty(0UL).Last();
                if (clast != 0) StopCaravanGuard(world, clast);
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character) is var cgid2 and not 0 && _caravanGuards.ContainsKey(cgid2):
                StopCaravanGuard(world, cgid2);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Takes a resident off the caravan guards and removes any Bodyguard job given for escorting traders.
    /// </summary>
    void StopCaravanGuard(World world, ulong id)
    {
        if (!_caravanGuards.Remove(id, out string? key)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            HandInJobUniform(world, cold, key, CaravanGuardTitleKey);
        ClearCaravanBodyguardJob(world, id);
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a caravan guard");
        _dirty = true;
    }

    static void ClearCaravanBodyguardJob(World world, ulong id)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;
        if (cold.Running is { Row: TaskType.Bodyguard or TaskType.StayCloseToTarget }) TaskStart.End(world, slot, TaskEnd.Stopped);
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            if (cold.Jobs[i].Type is TaskType.Bodyguard or TaskType.StayCloseToTarget) cold.Jobs.RemoveAt(i);
    }

    /// <summary>
    /// Pays caravan guards two shifts' wages at a day change.
    /// </summary>
    void PayCaravanGuards(World world)
    {
        int wage = FiefdomSettings.Current.WagePerShift * 2;
        var table = world.Characters;
        foreach (var (id, key) in _caravanGuards.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _caravanGuards.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } squad) continue;

            var pay = PayOf(id);
            long owed = wage;
            if (world.Player.Money >= owed)
            {
                world.Player.Money -= owed;
                squad.Money += owed;
                pay.Unpaid = 0;
                var bill = _lastBill.GetValueOrDefault(key);
                _lastBill[key] = (bill.Paid + owed, bill.Unpaid);
            }
            else
            {
                pay.Unpaid++;
                var bill = _lastBill.GetValueOrDefault(key);
                _lastBill[key] = (bill.Paid, bill.Unpaid + 1);
                if (pay.Unpaid >= 3 && CanLeaveOrEvict(world, id))
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} left the town: unpaid three days running");
                    StopCaravanGuard(world, id);
                    _pay.Remove(id);
                    Evict(world, c);
                }
                else
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
                }
            }
        }
    }

    /// <summary>
    /// Takes a resident off the town traders and removes Fiefdom's trader job.
    /// </summary>
    void StopTrader(World world, ulong id)
    {
        if (!_traders.Remove(id, out string? key)) return;
        _traderTrips.Remove(id);
        _traderCooldown.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            HandInJobUniform(world, cold, key, TraderTitleKey);
            if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                if (cold.Jobs[i].Type == (TaskType)TraderRow) cold.Jobs.RemoveAt(i);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a town trader");
        _dirty = true;
    }

    /// <summary>
    /// Pays town traders two shifts' wages at a day change.
    /// </summary>
    void PayTraders(World world)
    {
        int wage = FiefdomSettings.Current.WagePerShift * 2;
        var table = world.Characters;
        foreach (var (id, key) in _traders.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _traders.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (world.Squads.Find(cold.SquadId) is not { OwnPurse: true } squad) continue;

            var pay = PayOf(id);
            long owed = wage;
            if (world.Player.Money >= owed)
            {
                world.Player.Money -= owed;
                squad.Money += owed;
                pay.Unpaid = 0;
                var bill = _lastBill.GetValueOrDefault(key);
                _lastBill[key] = (bill.Paid + owed, bill.Unpaid);
            }
            else
            {
                pay.Unpaid++;
                var bill = _lastBill.GetValueOrDefault(key);
                _lastBill[key] = (bill.Paid, bill.Unpaid + 1);
                if (pay.Unpaid >= 3 && CanLeaveOrEvict(world, id))
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} left the town: unpaid three days running");
                    StopTrader(world, id);
                    _pay.Remove(id);
                    Evict(world, c);
                }
                else
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
                }
            }
        }
    }

    /// <summary>
    /// Finds a town-stock box in <paramref name="town"/> holding surplus goods above <see cref="TownReserve"/> matching <paramref name="allowed"/>.
    /// </summary>
    (string BoxId, ItemInstance Item, int Available)? FindSurplusForTrader(World world, PlayerTown town, TownState state, Goods allowed)
    {
        if (allowed == Goods.None) return null;
        var stockList = TownStock(world, town.Number).Where(p => !IsArmory(p.Site)).ToList();
        if (stockList.Count == 0) return null;
        var reserve = ReserveOf(world, town.Number, state.Key, stockList);

        foreach (var (site, stock) in stockList)
            foreach (var item in stock.Items)
            {
                if (!Wanted(item, allowed, reserve)) continue;
                int avail = reserve.Spare(item);
                if (avail > 0) return (site.Id, item, avail);
            }
        return null;
    }

    /// <summary>
    /// Steps town traders once a second: maintains their job list and drives loading, outbound travel, selling at the destination, and returning home.
    /// </summary>
    void StepTraders(World world)
    {
        if (world.Tick % 30 != 0 || (_traders.Count == 0 && _caravanGuards.Count == 0)) return;

        var table = world.Characters;
        foreach (var (id, key) in _traders.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is not { } town)
            {
                if (_traderTrips.Remove(id, out var lost))
                    TownOf(key).Tell(world.GameHours, $"{r?.Name ?? "A trader"} was lost on the road to {lost.DestinationName}");
                StopTrader(world, id);
                continue;
            }

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;

            var pay = PayOf(id);
            bool hungry = TooHungry(cold, pay, r.Name);
            bool on = (!hungry || _traderTrips.ContainsKey(id)) && pay.Unpaid == 0;
            bool hasJob = cold.Jobs.Any(j => j.Type == (TaskType)TraderRow);

            if (on && !hasJob)
                cold.Jobs.Add(new PermaJob((TaskType)TraderRow, ""));
            else if (!on && hasJob)
            {
                if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                    if (cold.Jobs[i].Type == (TaskType)TraderRow) cold.Jobs.RemoveAt(i);
            }

            if (on)
            {
                if (!_traderTrips.TryGetValue(id, out var trip))
                {
                    if (!cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned
                        && (!_traderCooldown.TryGetValue(id, out double until) || world.GameHours >= until))
                    {
                        var state = TownOf(key);
                        if (PickTradeDestination(world, town, state) is { } dest
                            && FindSurplusForTrader(world, town, state, state.TraderGoods) is not null)
                        {
                            _traderTrips[id] = new TraderTrip
                            {
                                Town = key,
                                DestinationId = dest.Id,
                                DestinationName = dest.Name,
                                DestinationPos = dest.Pos,
                                Stage = TraderStage.Loading,
                                StartedAt = world.GameHours,
                                ExpectedArrive = world.GameHours + 2.0,
                            };
                        }
                        else
                        {
                            _traderCooldown[id] = world.GameHours + 1.0;
                        }
                    }
                }
                else if (cold.Running is { Row: (TaskType)TraderRow }
                    && !cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned)
                {
                    DriveTraderTrip(world, town, TownOf(key), id, slot, cold, trip);
                }
            }
        }

        StepCaravanGuards(world);
    }

    /// <summary>
    /// Pairs each assigned caravan guard with an active trader trip in their town via the game's Bodyguard job, so guards walk beside the trader
    /// on caravan runs, fight off threats along the road, and rest in town between trips.
    /// </summary>
    void StepCaravanGuards(World world)
    {
        if (_caravanGuards.Count == 0) return;

        var activeByTown = new Dictionary<string, List<CharacterId>>(StringComparer.Ordinal);
        foreach (var (tid, trip) in _traderTrips)
        {
            var tc = world.LastingIds.Find(new LastingId(tid));
            if (tc.IsNone || !world.Characters.TryResolveNext(tc, out int tslot) || world.Characters.Cold(tslot) is not { Medical.Dead: false }) continue;
            if (!activeByTown.TryGetValue(trip.Town, out var list)) activeByTown[trip.Town] = list = [];
            list.Add(tc);
        }

        var townIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var table = world.Characters;
        foreach (var (id, key) in _caravanGuards.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is null)
            {
                StopCaravanGuard(world, id);
                continue;
            }

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;

            var pay = PayOf(id);
            bool hasActive = activeByTown.TryGetValue(key, out var targets) && targets.Count > 0;
            bool on = hasActive && pay.Unpaid == 0;

            if (!on)
            {
                ClearCaravanBodyguardJob(world, id);
                continue;
            }

            int idx = townIndex.GetValueOrDefault(key);
            townIndex[key] = idx + 1;
            var target = targets![idx % targets.Count];

            int bgIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.Bodyguard);
            int folIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.StayCloseToTarget);
            if (bgIdx >= 0 && cold.Jobs[bgIdx].Character == target && folIdx >= 0 && cold.Jobs[folIdx].Character == target) continue;
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                if (cold.Jobs[i].Type is TaskType.Bodyguard or TaskType.StayCloseToTarget) cold.Jobs.RemoveAt(i);
            cold.Jobs.Add(PermaJob.OfCharacter(TaskType.Bodyguard, target));
            cold.Jobs.Add(PermaJob.OfCharacter(TaskType.StayCloseToTarget, target));
            DecisionSystem.Request(cold);
            string traderName = table.TryResolveNext(target, out int ts) && table.Cold(ts) is { } tc ? tc.Name : "trader";
            Log($"{FindTown(world, key)?.Name ?? key}: caravan guard {r.Name} escorting {traderName}");
        }
    }

    void DriveTraderTrip(World world, PlayerTown town, TownState state, ulong id, int slot, CharacterCold cold, TraderTrip trip)
    {
        var table = world.Characters;
        var pos = table.Next[slot].Position;

        switch (trip.Stage)
        {
            case TraderStage.Loading:
                if (cold.Inventory is not { } inv) { _traderTrips.Remove(id); return; }

                if (trip.CargoUnits < TraderMaxCargoUnits && FindSurplusForTrader(world, town, state, state.TraderGoods) is { } next)
                {
                    if (world.Buildings.Find(next.BoxId) is { Complete: true } boxSite && world.Machines.Find(next.BoxId)?.Storage is { } boxStock)
                    {
                        float bd = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                        if (bd <= 28f)
                        {
                            int want = Math.Min(next.Available, TraderMaxCargoUnits - trip.CargoUnits);
                            int moved = ItemMoves.Move(boxStock, next.Item, want, inv, null);
                            if (moved > 0)
                            {
                                world.Machines.Touch();
                                trip.CargoUnits += moved;
                                for (int i = 0; i < moved; i++) trip.Manifest.Add(next.Item.Record);
                                return;
                            }
                            // Pack is full; proceed outbound if we loaded anything.
                        }
                        else
                        {
                            if (table.Next[slot].Task != (byte)CharacterTask.GoTo || world.Tick - trip.LastWalkTick > 300)
                            {
                                MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Walk);
                                trip.LastWalkTick = world.Tick;
                            }
                            return;
                        }
                    }
                }

                LoadPackAnimalsForTrader(world, town, state, trip);
                if (trip.CargoUnits == 0)
                {
                    // Nothing left to export right now; rest briefly and end job.
                    _traderTrips.Remove(id);
                    _traderCooldown[id] = world.GameHours + 1.0;
                    if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                    return;
                }

                float dist = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                double hours = Math.Clamp(dist / 450.0, 1.0, 24.0);
                trip.Stage = TraderStage.Outbound;
                trip.StartedAt = world.GameHours;
                trip.ExpectedArrive = world.GameHours + hours;
                trip.LastWalkTick = 0;
                state.Tell(world.GameHours, $"{cold.Name} set out for {trip.DestinationName} with {trip.CargoUnits} trade goods");
                Log($"{town.Name}: trader {cold.Name} outbound to {trip.DestinationName} ({trip.CargoUnits} units, est {hours:0.0}h)");
                break;

            case TraderStage.Outbound:
                float distToDest = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                if (distToDest <= 220f || world.GameHours >= trip.ExpectedArrive)
                {
                    CompleteTradeAtDestination(world, town, state, slot, cold, trip);
                    return;
                }
                StepWalkToward(world, slot, pos, new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z), trip);
                break;

            case TraderStage.Returning:
                var home = Centre(town);
                float distHome = Vector2.Distance(new Vector2(pos.X, pos.Z), home);
                if (distHome <= MathF.Max(town.Radius, 150f) || world.GameHours >= trip.ExpectedArrive)
                {
                    state.Tell(world.GameHours, $"{cold.Name} returned home from {trip.DestinationName}");
                    Log($"{town.Name}: trader {cold.Name} returned from {trip.DestinationName}");
                    _traderTrips.Remove(id);
                    _traderCooldown[id] = world.GameHours + TraderCooldownHours;
                    if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                    return;
                }
                StepWalkToward(world, slot, pos, home, trip);
                break;
        }
    }

    static void StepWalkToward(World world, int slot, Vector3 from, Vector2 to, TraderTrip trip)
    {
        if (world.Characters.Next[slot].Task == (byte)CharacterTask.GoTo && world.Tick - trip.LastWalkTick < 240) return;
        var a = new Vector2(from.X, from.Z);
        var delta = to - a;
        float len = delta.Length();
        var stepTarget = len > 400f ? a + delta * (400f / len) : to;
        MovementSystem.GoTo(world.Characters, slot, stepTarget, (byte)SpeedMode.Walk);
        trip.LastWalkTick = world.Tick;
    }

    void CompleteTradeAtDestination(World world, PlayerTown town, TownState state, int slot, CharacterCold cold, TraderTrip trip)
    {
        var home = Centre(town);
        float returnDist = Vector2.Distance(new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z), home);
        double returnHours = Math.Clamp(returnDist / 450.0, 1.0, 24.0);

        if (IsTradeDestinationHostile(world, trip.DestinationId))
        {
            state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: faction is hostile");
            Log($"{town.Name}: trader {cold.Name} aborted at {trip.DestinationName} (hostile)");
            trip.Stage = TraderStage.Returning;
            trip.ExpectedArrive = world.GameHours + returnHours;
            trip.LastWalkTick = 0;
            return;
        }

        long proceeds = 0;
        int soldUnits = 0;
        if (cold.Inventory is { } inv && trip.Manifest.Count > 0)
        {
            // Count manifest records to sell so we never sell personal gear.
            var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string rec in trip.Manifest) wanted[rec] = wanted.GetValueOrDefault(rec) + 1;

            // Deterministic regional distance bonus: +5% to +20% for longer routes.
            float bonusFactor = 1.0f + Math.Clamp(returnDist / 40000f, 0.05f, 0.20f);

            for (int i = inv.Items.Count - 1; i >= 0; i--)
            {
                var item = inv.Items[i];
                if (item.Section != "main") continue;
                if (!wanted.TryGetValue(item.Record, out int need) || need <= 0) continue;

                int sell = Math.Min(need, item.Quantity);
                long unitVal = PriceOf(item);
                proceeds += (long)Math.Round(unitVal * sell * bonusFactor);
                soldUnits += sell;
                wanted[item.Record] = need - sell;

                if (sell >= item.Quantity) inv.Items.RemoveAt(i);
                else item.Quantity -= sell;
            }
        }

        float packBonus = 1.0f + Math.Clamp(returnDist / 40000f, 0.05f, 0.20f);
        var packSale = SellPackAnimalCargo(world, state.Key, packBonus);
        proceeds += packSale.Proceeds;
        soldUnits += packSale.Units;

        trip.Manifest.Clear();
        trip.CargoUnits = 0;

        if (proceeds > 0)
        {
            world.Player.Money += proceeds;
            RecordTraderProfit(state.Key, proceeds);
            state.Tell(world.GameHours, $"{cold.Name} sold {soldUnits} goods in {trip.DestinationName} for {proceeds} cats");
            Log($"{town.Name}: trader {cold.Name} sold {soldUnits} units in {trip.DestinationName} for {proceeds} cats");
        }
        else
        {
            state.Tell(world.GameHours, $"{cold.Name} arrived in {trip.DestinationName} with nothing left to sell");
        }

        trip.Stage = TraderStage.Returning;
        trip.ExpectedArrive = world.GameHours + returnHours;
        trip.LastWalkTick = 0;
        _dirty = true;
    }

    void StartTrader(World world, int slot, int jobIndex)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return;
        ulong id = cold.LastingId.Value;
        if (!_traders.ContainsKey(id) || !_traderTrips.ContainsKey(id)) return;

        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)TraderRow, TaskSource.Job)
        {
            Job = jobIndex,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    sealed class TraderJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            ulong id = cold.LastingId.Value;
            if (!system._traders.ContainsKey(id))
                return DecisionCheck.No("not a trader");
            if (cold.Running is { Row: (TaskType)TraderRow, Source: TaskSource.Job } run && run.Job == jobIndex && system._traderTrips.ContainsKey(id))
                return DecisionCheck.Runs;
            return system._traderTrips.ContainsKey(id)
                ? DecisionCheck.Run : DecisionCheck.No("no active trade trip");
        }

        public void Start(World world, int slot, int jobIndex) => system.StartTrader(world, slot, jobIndex);
    }

    #endregion
}
