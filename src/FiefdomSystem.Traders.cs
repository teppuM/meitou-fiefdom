using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace Fiefdom;

/// <summary>
/// Sets the destination NPC town for a Fiefdom town's traders (empty string: nearest friendly town).
/// </summary>
public sealed record SetTraderDestination(int Town, string Destination) : SettlerCommand, IPausedCommand;

/// <summary>
/// Toggles a goods category that a Fiefdom town's traders may export from town stock above reserve.
/// </summary>
public sealed record SetTraderGoods(int Town, Goods Kind, bool On) : SettlerCommand, IPausedCommand;

/// <summary>
/// Clears a Fiefdom town's recorded itemized caravan sales history.
/// </summary>
public sealed record ClearTraderSalesHistory(int Town) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets the maximum weapon/crossbow or armor quality bucket (0..5) that NPC caravan traders may export from Town Stock.
/// </summary>
public sealed record SetTraderQualityCap(int Town, bool Armour, byte MaxGrade) : SettlerCommand, IPausedCommand;

/// <summary>
/// Where a town trader's caravan trip currently is.
/// </summary>
public enum TraderStage : byte
{
    Loading = 0,
    Outbound = 1,
    Returning = 2,
    Shopping = 3,
    WaitingAtBar = 4,
    UnloadingAtPlayerTown = 5,
    LoadingReturnAtPlayerTown = 6,
}

/// <summary>
/// A town trader's active caravan trip (saved in format 18; Shopping/WaitingAtBar reuse the same byte Stage; supply-route fields saved in format 42).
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
    public bool IsSupplyRoute { get; set; }
    public bool CarryingReturnCargo { get; set; }
    public Goods ReturnGoods { get; set; } = Goods.None;
    public List<string> Manifest { get; } = [];
    public string? LoadBox;
    public string? UnloadBox;
    public int DeliveredUnits;
    public long LastWalkTick;
    public long BoxWalkDeadline;
    public bool BoxTriedFlat;
    public int PathRetries;
    public HashSet<string> SkippedBoxes { get; } = new(StringComparer.Ordinal);
    public string? TargetShopBuilding;
    public string? TargetShopName;
    public Vector3 TargetShopPos;
    public Trader? TargetShopTerms;
    public string? WaitBarBuilding;
    public Vector3 WaitBarPos;
    public double WaitStartedAt;
    public long NextShopCheckTick;
    public bool WaitAnnounced;
    public ulong RelayAnimalId;
    public long RelayDeadlineTick;
    public double PackCatchUpUntil;
    public int RelayTrips;
    public long TripProceeds;
    public int TripSoldUnits;
    public string? LastShopWhere;
    public HashSet<ulong> RelayedAnimals { get; } = [];
    public ulong LoadAnimalId;
    public long LoadAnimalDeadlineTick;
    public bool LoadAnimalHandingOff;
    public HashSet<ulong> LoadedAnimals { get; } = [];
    public List<string> AnimalLoadBatch { get; } = [];
    public HashSet<string> SkippedRecords { get; } = new(StringComparer.Ordinal);
    public bool EmptyPullRun { get; set; }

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
        w.Write(IsSupplyRoute);
        w.Write(CarryingReturnCargo);
        w.Write((int)ReturnGoods);
        w.Write(EmptyPullRun);
    }

    public static TraderTrip Read(BinaryReader r, int version = FiefdomSystem.SaveVersion)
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
        if (version >= 42)
        {
            trip.IsSupplyRoute = r.ReadBoolean();
            trip.CarryingReturnCargo = r.ReadBoolean();
            trip.ReturnGoods = (Goods)r.ReadInt32();
        }
        if (version >= 46) trip.EmptyPullRun = r.ReadBoolean();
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
        h.Add(IsSupplyRoute ? 1 : 0);
        h.Add(CarryingReturnCargo ? 2 : 0);
        h.Add((int)ReturnGoods + 3);
        h.Add(EmptyPullRun ? 5 : 4);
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
    /// Maximum units one trader loads per caravan run without a worn backpack.
    /// </summary>
    const int TraderMaxCargoUnits = 12;

    /// <summary>
    /// Maximum units one trader loads per caravan run when wearing a backpack.
    /// </summary>
    const int TraderBackpackMaxCargoUnits = 36;

    /// <summary>
    /// Minimum unit base value (cats) for town stock to be exported by caravan traders; skips worthless utility items such as Water.
    /// </summary>
    const long TraderMinUnitValue = 30;

    /// <summary>
    /// Distance (world units) from the destination town centre that counts as arrival to sell cargo.
    /// </summary>
    const float TraderArriveRadius = 280f;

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
    /// Last tick a stranded caravan guard or trader was ordered to walk home, with retry count for unstuck nudges (not saved).
    /// </summary>
    readonly Dictionary<ulong, (long Tick, int Retries)> _caravanReturnWalk = [];

    /// <summary>
    /// Cached read-only <see cref="Market"/> for the current world seed, used to rank open destination shops by best sell value.
    /// </summary>
    ulong _traderMarketSeed;
    Market? _traderMarket;

    Market TraderMarket(World world)
    {
        if (_traderMarket is null || _traderMarketSeed != world.Seed)
        {
            _traderMarketSeed = world.Seed;
            _traderMarket = new Market(_data, world.Seed);
        }
        return _traderMarket;
    }

    /// <summary>
    /// How many town traders a town may have: one to start, plus one for every ten residents.
    /// </summary>
    int TraderPlaces(string key) => Math.Max(1, ResidentsOf(key) / 10 + 1);

    /// <summary>
    /// Effective town-trader capacity after applying any player-set <see cref="SetLinePlaces"/> cap.
    /// </summary>
    int EffectiveTraderPlaces(string key) =>
        PlacesLimit(key, TraderLine + key) is { } lim ? Math.Clamp(lim, 0, TraderPlaces(key)) : TraderPlaces(key);

    /// <summary>
    /// Total caravan guard cap after applying any player-set <see cref="SetLinePlaces"/> cap clamped to <c>TownState.Cap</c>.
    /// </summary>
    int EffectiveCaravanGuardPlaces(string key) =>
        PlacesLimit(key, CaravanGuardLine + key) is { } lim
            ? Math.Clamp(lim, 0, Math.Max(0, TownOf(key).Cap))
            : int.MaxValue;

    /// <summary>
    /// Lists friendly or neutral NPC towns reachable for trading, sorted by distance from <paramref name="town"/>.
    /// </summary>
    List<(string Id, string Name, Vector3 Pos, float Distance)> FriendlyTradeTowns(World world, PlayerTown town)
    {
        var centre = Centre(town);
        var list = new List<(string Id, string Name, Vector3 Pos, float Distance)>();
        int playerFaction = town.Owner;

        foreach (var site in _data.Sites)
        {
            var rec = site.Town;
            if (string.IsNullOrWhiteSpace(rec.Name)) continue;
            // Only real inhabited settlements (Outpost/Waystation = 1, Town = 2, Village = 3; never Ruins = 4 or secret/empty sites).
            if (rec.Type is not (Meitou.Data.Gameplay.TownType.Outpost or Meitou.Data.Gameplay.TownType.Town or Meitou.Data.Gameplay.TownType.Village)) continue;
            if (rec.IsSecret || (rec.Residents.Count == 0 && rec.BarSquads.Count == 0)) continue;
            int faction = rec.Faction is { Length: > 0 } fid ? _data.FactionIndex(fid) : -1;
            if (faction < 0 || faction == playerFaction) continue;
            if (IsLiveEnemy(playerFaction, faction)) continue;

            float d = Vector2.Distance(centre, new Vector2(site.Position.X, site.Position.Z));
            if (d < town.Radius + 200f) continue;
            string id = !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : rec.Id;
            list.Add((id, rec.Name, site.Position, d));
        }

        list.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        return list;
    }

    /// <summary>
    /// Destination id prefix identifying an inter-town supply route to another player-owned Fiefdom town (<c>fiefdom:&lt;townKey&gt;</c>).
    /// </summary>
    public const string PlayerTownDestPrefix = "fiefdom:";

    /// <summary>
    /// Formats a sister Fiefdom town key as a caravan supply destination id.
    /// </summary>
    public static string FormatPlayerTownDest(string townKey) => PlayerTownDestPrefix + townKey;

    /// <summary>
    /// Returns true and extracts the destination Fiefdom town key when <paramref name="destId"/> targets another player Fiefdom town.
    /// </summary>
    public static bool IsPlayerTownDestination(string? destId, out string townKey)
    {
        if (!string.IsNullOrEmpty(destId) && destId.StartsWith(PlayerTownDestPrefix, StringComparison.Ordinal) && destId.Length > PlayerTownDestPrefix.Length)
        {
            townKey = destId[PlayerTownDestPrefix.Length..];
            return true;
        }
        townKey = "";
        return false;
    }

    /// <summary>
    /// Handles <see cref="SetCaravanRoute"/>: sets a specific caravan's destination route and optional return-leg backhaul goods.
    /// </summary>
    bool ApplyCaravanRouteCommand(World world, SimCommand command)
    {
        if (command is not SetCaravanRoute route) return false;
        if (FindTownByNumber(world, route.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
        if (FindCaravan(key, route.Number) is not { } caravan) return true;

        string dest = (route.Destination ?? "").Trim();
        if (IsPlayerTownDestination(dest, out string destKey))
        {
            if (destKey == key || FindTown(world, destKey) is not { } dt || dt.Owner != town.Owner) return true;
        }
        caravan.Destination = dest;
        caravan.ReturnGoods = IsPlayerTownDestination(dest, out _) ? route.ReturnGoods : Goods.None;

        string destLabel = ResolveDestinationLabel(world, town, dest);
        string backhaul = caravan.ReturnGoods != Goods.None ? $" (backhaul: {GoodsSummary(caravan.ReturnGoods)})" : "";
        TownOf(key).Tell(world.GameHours, $"Caravan {caravan.Number} route set to {destLabel}{backhaul}");
        Log($"{town.Name}: caravan {caravan.Number} route set to '{dest}' ({destLabel}), returnGoods={caravan.ReturnGoods}");
        _dirty = true;
        return true;
    }

    string ResolveDestinationLabel(World world, PlayerTown originTown, string destId)
    {
        if (string.IsNullOrEmpty(destId)) return "town default";
        if (IsPlayerTownDestination(destId, out string key))
            return FindTown(world, key)?.Name is { } name ? $"{name} (supply)" : key;
        foreach (var t in FriendlyTradeTowns(world, originTown))
            if (t.Id == destId) return t.Name;
        return destId;
    }

    /// <summary>
    /// Picks the destination town for a trader of <paramref name="town"/>: per-caravan route override first, then town default
    /// <see cref="TownState.TraderDestination"/>, supporting both sister Fiefdom towns (<c>fiefdom:&lt;key&gt;</c>) and friendly NPC towns.
    /// </summary>
    (string Id, string Name, Vector3 Pos, float Distance, bool IsSupplyRoute)? PickTradeDestination(World world, PlayerTown town, TownState state, Caravan? caravan = null)
    {
        string configured = caravan is { Destination.Length: > 0 } ? caravan.Destination : state.TraderDestination;
        if (IsPlayerTownDestination(configured, out string destKey))
        {
            if (destKey != state.Key && FindTown(world, destKey) is { } destTown && destTown.Owner == town.Owner)
            {
                float d = Vector2.Distance(Centre(town), Centre(destTown));
                return (configured, destTown.Name, destTown.Position, d, true);
            }
            // Configured sister town is gone: do not silently redirect a supply convoy to an NPC shop.
            return null;
        }

        var candidates = FriendlyTradeTowns(world, town);
        if (candidates.Count == 0) return null;
        if (!string.IsNullOrEmpty(configured))
        {
            foreach (var c in candidates)
                if (c.Id == configured) return (c.Id, c.Name, c.Pos, c.Distance, false);
        }
        var first = candidates[0];
        return (first.Id, first.Name, first.Pos, first.Distance, false);
    }

    /// <summary>
    /// Checks whether destination town <paramref name="destId"/>'s faction is currently hostile to the player.
    /// </summary>
    bool IsTradeDestinationHostile(World world, string destId, int playerFaction = -1)
    {
        if (IsPlayerTownDestination(destId, out _)) return false;
        if (playerFaction < 0) playerFaction = world.Player.Faction;
        foreach (var site in _data.Sites)
        {
            string id = !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : site.Town.Id;
            if (id != destId) continue;
            int faction = site.Town.Faction is { Length: > 0 } fid ? _data.FactionIndex(fid) : -1;
            return faction >= 0 && IsLiveEnemy(playerFaction, faction);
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
                if (FindTownByNumber(world, dest.Town) is not { } dt || !IsFiefdom(world, dt) || KeyOf(dt) is not { } dkey) return true;
                string cleanDest = (dest.Destination ?? "").Trim();
                if (IsPlayerTownDestination(cleanDest, out string targetTownKey))
                {
                    if (targetTownKey == dkey || FindTown(world, targetTownKey) is not { } targetTown || targetTown.Owner != dt.Owner)
                        return true;
                }
                var dstate = TownOf(dkey);
                dstate.TraderDestination = cleanDest;
                string dlabel = string.IsNullOrEmpty(dstate.TraderDestination) ? "nearest friendly town" : ResolveDestinationLabel(world, dt, dstate.TraderDestination);
                dstate.Tell(world.GameHours, $"caravan traders now trade with {dlabel}");
                _dirty = true;
                return true;

            case SetTraderGoods tg:
                if (FindTownByNumber(world, tg.Town) is not { } gt || !IsFiefdom(world, gt) || KeyOf(gt) is not { } gkey) return true;
                var gstate = TownOf(gkey);
                if (tg.On) gstate.TraderGoods |= tg.Kind;
                else gstate.TraderGoods &= ~tg.Kind;
                _dirty = true;
                return true;

            case ClearTraderSalesHistory csh:
                if (FindTownByNumber(world, csh.Town) is not { } cht || !IsFiefdom(world, cht) || KeyOf(cht) is not { } chkey) return true;
                var chstate = TownOf(chkey);
                if (chstate.TraderSales.Count > 0)
                {
                    chstate.TraderSales.Clear();
                    _dirty = true;
                }
                return true;

            case SetTraderQualityCap qcap:
                if (FindTownByNumber(world, qcap.Town) is not { } qt || !IsFiefdom(world, qt) || KeyOf(qt) is not { } qkey) return true;
                var qstate = TownOf(qkey);
                byte qval = (byte)Math.Clamp((int)qcap.MaxGrade, 0, 5);
                if (qcap.Armour)
                {
                    if (qstate.TraderMaxArmourGrade == qval) return true;
                    qstate.TraderMaxArmourGrade = qval;
                    qstate.Tell(world.GameHours, $"Caravan max armor export quality set to {GradeBucketLabel(qval)}");
                }
                else
                {
                    if (qstate.TraderMaxWeaponGrade == qval) return true;
                    qstate.TraderMaxWeaponGrade = qval;
                    qstate.Tell(world.GameHours, $"Caravan max weapon export quality set to {GradeBucketLabel(qval)}");
                }
                _dirty = true;
                return true;

            case AddWorker add when add.Line.StartsWith(TraderLine, StringComparison.Ordinal):
                if (FindTownByNumber(world, add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || _traders.ContainsKey(id) || (add.Character.IsNone && IsGuard(id))
                    || !EligibleForLine(world, key, add.Line, id)
                    || _traders.Count(t => t.Value == key) >= EffectiveTraderPlaces(key)) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: false, automatic: false, out string? tradeWhy))
                {
                    if (tradeWhy is not null) PostFactionMessage(world, town.Owner, tradeWhy);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, town, id)) return true;
                ClearOtherRoles(world, id);
                _traders[id] = key;
                SeatTrader(world, key, id);
                ProtectFromDitchNow(world, id);
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a caravan trader");
                Log($"{town.Name}: {_residents[id].Name} is a caravan trader");
                _dirty = true;
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(TraderLine, StringComparison.Ordinal):
                if (FindTownByNumber(world, remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                var last = _traders.Where(t => t.Value == rkey).Select(t => t.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopTrader(world, last);
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var cid and not 0 && _traders.ContainsKey(cid):
                StopTrader(world, cid);
                return true;

            case AddWorker add when add.Line.StartsWith(CaravanGuardLine, StringComparison.Ordinal):
                if (FindTownByNumber(world, add.Town) is not { } ctown || !IsFiefdom(world, ctown) || KeyOf(ctown) is not { } ckey) return true;
                if (_caravanGuards.Count(g => g.Value == ckey) >= EffectiveCaravanGuardPlaces(ckey)) return true;
                ulong cgid = add.Character.IsNone ? FirstEligibleIdle(world, ckey, add.Line) : ResidentLasting(world, add.Character);
                if (cgid == 0 || _residents[cgid].Town != ckey || _caravanGuards.ContainsKey(cgid) || (add.Character.IsNone && IsGuard(cgid))
                    || !EligibleForLine(world, ckey, add.Line, cgid)) return true;
                if (RefusesJobForLowWage(world, ckey, cgid, isGuard: false, isMerchant: false, automatic: false, out string? cgWhy))
                {
                    if (cgWhy is not null) PostFactionMessage(world, ctown.Owner, cgWhy);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, ctown, cgid)) return true;
                ClearOtherRoles(world, cgid);
                _caravanGuards[cgid] = ckey;
                TownOf(ckey).Tell(world.GameHours, $"{_residents[cgid].Name} is now a caravan guard");
                Log($"{ctown.Name}: {_residents[cgid].Name} is a caravan guard");
                _dirty = true;
                return true;

            case RemoveWorker remove when remove.Line.StartsWith(CaravanGuardLine, StringComparison.Ordinal):
                if (FindTownByNumber(world, remove.Town) is not { } crt || KeyOf(crt) is not { } crkey) return true;
                var clast = _caravanGuards.Where(g => g.Value == crkey).Select(g => g.Key).DefaultIfEmpty(0UL).Last();
                if (clast != 0) StopCaravanGuard(world, clast);
                return true;

            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var cgid2 and not 0 && _caravanGuards.ContainsKey(cgid2):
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
        DropCaravanGuard(id);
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
        var table = world.Characters;
        foreach (var (id, key) in _caravanGuards.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _caravanGuards.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (!ShouldFiefdomPay(world, id)) continue;

            int wage = WorkerShiftWageOf(key) * 2;
            var pay = PayOf(id);
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, key, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) TownOf(key).Tell(world.GameHours, $"{r.Name} was paid and guards caravans again");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(key).Tell(world.GameHours, pay.Unpaid == 1, $"{r.Name} left the town: unpaid 1 day running", $"{r.Name} left the town: unpaid {pay.Unpaid} days running");
                StopCaravanGuard(world, id);
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid))
            {
                TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
            }
        }
    }

    /// <summary>
    /// Takes a resident off the town traders and removes Fiefdom's trader job.
    /// </summary>
    void StopTrader(World world, ulong id)
    {
        if (!_traders.Remove(id, out string? key)) return;
        UnseatTrader(id);
        _traderTrips.Remove(id);
        _traderCooldown.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            HandInJobUniform(world, cold, key, TraderTitleKey);
            DropRow(world, slot, cold, TraderRow);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a caravan trader");
        _dirty = true;
    }

    /// <summary>
    /// Pays town traders two shifts' wages at a day change.
    /// </summary>
    void PayTraders(World world)
    {
        var table = world.Characters;
        foreach (var (id, key) in _traders.ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) { _traders.Remove(id); continue; }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (!ShouldFiefdomPay(world, id)) continue;

            int wage = WorkerShiftWageOf(key) * 2;
            var pay = PayOf(id);
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, key, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) TownOf(key).Tell(world.GameHours, $"{r.Name} was paid and trades by caravan again");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(key).Tell(world.GameHours, pay.Unpaid == 1, $"{r.Name} left the town: unpaid 1 day running", $"{r.Name} left the town: unpaid {pay.Unpaid} days running");
                StopTrader(world, id);
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid))
            {
                TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
            }
        }
    }

    /// <summary>
    /// Finds the highest-value town-stock surplus item in <paramref name="town"/> above <see cref="TownReserve"/> matching <paramref name="allowed"/>.
    /// On NPC trade runs, skips utility items worth less than <see cref="TraderMinUnitValue"/> cats; on inter-town player supply routes
    /// (<paramref name="isSupplyRoute"/>), allows bulk staples and raw materials (water, ore, stone, crops) while still respecting town reserves.
    /// </summary>
    internal static bool TraderAllowsItemQuality(ItemInstance item, TownState state) => item.Type switch
    {
        Meitou.Data.Fcs.FcsRecordType.Weapon or Meitou.Data.Fcs.FcsRecordType.Crossbow => GearGradeBucket(item) <= state.TraderMaxWeaponGrade,
        Meitou.Data.Fcs.FcsRecordType.Armour => GearGradeBucket(item) <= state.TraderMaxArmourGrade,
        _ => true,
    };

    internal sealed class TownShortageProfile
    {
        public int FoodUrgentDeficit;
        public int FoodBufferDeficit;
        public int AnimalFoodUrgentDeficit;
        public int FirstAidUrgentDeficit;
        public int RobotKitUrgentDeficit;
        public readonly Dictionary<string, int> ItemDeficits = new(StringComparer.Ordinal);
        public readonly Dictionary<Goods, int> GoodsDeficits = [];

        public (int Tier, int Deficit) Score(ItemInstance item)
        {
            int tier = 1;
            int deficit = int.MaxValue;
            void Raise(int t, int d)
            {
                if (d <= 0) return;
                if (t > tier) { tier = t; deficit = d; }
                else if (t == tier) deficit = deficit == int.MaxValue ? d : Math.Max(deficit, d);
            }
            if (item.IsFood)
            {
                Raise(3, FoodUrgentDeficit);
                Raise(2, FoodBufferDeficit);
            }
            if (TownReserve.IsAnimalEdibleFood(item)) Raise(3, AnimalFoodUrgentDeficit);
            if (TownReserve.IsFirstAidKit(item)) Raise(3, FirstAidUrgentDeficit);
            if (TownReserve.IsRobotKit(item)) Raise(3, RobotKitUrgentDeficit);
            if (ItemDeficits.TryGetValue(item.Record, out int itemDef)) Raise(2, itemDef);
            var kind = KindOf(item);
            if (GoodsDeficits.TryGetValue(kind, out int gDef)) Raise(2, gDef);
            return (tier, deficit);
        }
    }

    internal static TownShortageProfile BuildShortageProfile(
        int foodHave, int foodFloor,
        int firstAidHave, int firstAidFloor,
        int robotKitHave, int robotKitFloor,
        bool hasRobots,
        IReadOnlyDictionary<string, int> itemNeeds,
        IReadOnlyDictionary<string, int> itemHave,
        IReadOnlyDictionary<Goods, int>? goodsFloors,
        IReadOnlyDictionary<Goods, int>? goodsHave,
        int animalFoodHave = 0,
        int animalFoodFloor = 0)
    {
        var p = new TownShortageProfile
        {
            FoodUrgentDeficit = Math.Max(0, foodFloor - foodHave),
            FoodBufferDeficit = Math.Max(0, foodFloor * 2 - foodHave),
            AnimalFoodUrgentDeficit = animalFoodFloor > 0 ? Math.Max(0, animalFoodFloor - animalFoodHave) : 0,
            FirstAidUrgentDeficit = Math.Max(0, firstAidFloor - firstAidHave),
            RobotKitUrgentDeficit = (hasRobots || robotKitFloor > 0) ? Math.Max(0, robotKitFloor - robotKitHave) : 0,
        };
        foreach (var (rec, need) in itemNeeds)
        {
            int d = need - itemHave.GetValueOrDefault(rec);
            if (d > 0) p.ItemDeficits[rec] = d;
        }
        if (goodsFloors is not null)
        {
            foreach (var (kind, floor) in goodsFloors)
            {
                int d = floor - (goodsHave?.GetValueOrDefault(kind) ?? 0);
                if (d > 0) p.GoodsDeficits[kind] = d;
            }
        }
        return p;
    }

    static Goods KindOfRecord(Meitou.Data.GameRecord drec) => drec.Type switch
    {
        Meitou.Data.Fcs.FcsRecordType.Weapon or Meitou.Data.Fcs.FcsRecordType.Crossbow => Goods.Weapons,
        Meitou.Data.Fcs.FcsRecordType.Armour => Goods.Armour,
        Meitou.Data.Fcs.FcsRecordType.Container => Goods.Bags,
        Meitou.Data.Fcs.FcsRecordType.LimbReplacement => Goods.Robotics,
        _ => drec.GetInt("item function") switch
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

    TownShortageProfile ComputeTownShortages(World world, PlayerTown targetTown, TownState targetState,
        IReadOnlyList<string>? inTransitManifest = null, IEnumerable<string>? extraPackManifests = null)
    {
        int foodHave = 0, animalFoodHave = 0, firstAidHave = 0, robotKitHave = 0;
        var itemHave = new Dictionary<string, int>(StringComparer.Ordinal);
        var goodsHave = new Dictionary<Goods, int>();
        foreach (var (_, stock) in TownStock(world, targetTown.Number))
        {
            foreach (var it in stock.Items)
            {
                if (it.Quantity <= 0) continue;
                itemHave[it.Record] = itemHave.GetValueOrDefault(it.Record) + it.Quantity;
                var kind = KindOf(it);
                goodsHave[kind] = goodsHave.GetValueOrDefault(kind) + it.Quantity;
                if (it.IsFood) foodHave += it.Quantity;
                if (TownReserve.IsAnimalEdibleFood(it)) animalFoodHave += it.Quantity;
                if (TownReserve.IsFirstAidKit(it)) firstAidHave += it.Quantity;
                if (TownReserve.IsRobotKit(it)) robotKitHave += it.Quantity;
            }
        }
        void CountInTransit(string rec)
        {
            itemHave[rec] = itemHave.GetValueOrDefault(rec) + 1;
            if (_data.Db.Find(rec) is { } drec)
            {
                var kind = KindOfRecord(drec);
                goodsHave[kind] = goodsHave.GetValueOrDefault(kind) + 1;
                int fn = drec.GetInt("item function");
                if (fn == FeedSystem.FoodFunction) { foodHave++; animalFoodHave++; }
                else if (fn == FeedSystem.RawFoodFunction) animalFoodHave++;
                else if (fn == ItemInfo.FirstAidKitFunction) firstAidHave++;
                else if (fn == ItemInfo.RobotKitFunction) robotKitHave++;
            }
        }
        if (inTransitManifest is { Count: > 0 })
            foreach (string rec in inTransitManifest) CountInTransit(rec);
        if (extraPackManifests is not null)
            foreach (string rec in extraPackManifests) CountInTransit(rec);

        bool hasRobots = false;
        var table = world.Characters;
        foreach (var (rid, r) in _residents)
        {
            if (r.Town != targetState.Key) continue;
            var rc = world.LastingIds.Find(new LastingId(rid));
            if (!rc.IsNone && table.TryResolveNext(rc, out int rs) && table.Next[rs].Alive && table.Cold(rs) is { } rcold && IsRobot(rcold))
            {
                hasRobots = true;
                break;
            }
        }
        if (!hasRobots)
        {
            foreach (var (aid, a) in _animals)
            {
                if (a.Town != targetState.Key) continue;
                var ac = world.LastingIds.Find(new LastingId(aid));
                if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive && table.Cold(aslot) is { } acold && IsRoboticAnimal(acold))
                {
                    hasRobots = true;
                    break;
                }
            }
        }

        var itemNeeds = MachineNeeds(world, targetTown.Number);
        foreach (var site in GetWorldIndex(world).ForTown(targetTown.Number).AllOwnedSites)
        {
            if (site.Complete || site.Destroyed || site.Materials is null) continue;
            foreach (var mat in site.Materials)
            {
                int need = (int)MathF.Ceiling(MathF.Max(0f, mat.Required - mat.Delivered));
                if (need > 0 && !string.IsNullOrEmpty(mat.Item))
                    itemNeeds[mat.Item] = itemNeeds.GetValueOrDefault(mat.Item) + need;
            }
        }
        foreach (var (rec, floor) in targetState.ItemReserveFloors)
            if (floor > 0) itemNeeds[rec] = Math.Max(itemNeeds.GetValueOrDefault(rec), floor);

        int foodFloor = Math.Max(HumanFoodReserve(targetState.Key), targetState.CategoryReserveFloors.GetValueOrDefault("food"));
        int animalOnly = AnimalFoodReserve(world, targetState.Key);
        int animalFoodFloor = animalOnly > 0 ? foodFloor + animalOnly : 0;
        int aidFloor = Math.Max(KitReserve(targetState.Key), targetState.CategoryReserveFloors.GetValueOrDefault("medkits"));
        int robFloor = Math.Max(RobotKitReserve(world, targetState.Key), targetState.CategoryReserveFloors.GetValueOrDefault("robotkits"));
        return BuildShortageProfile(foodHave, foodFloor, firstAidHave, aidFloor, robotKitHave, robFloor, hasRobots,
            itemNeeds, itemHave, GoodsFloorsFrom(targetState), goodsHave, animalFoodHave, animalFoodFloor);
    }

    bool DestHasNeededPullCargo(World world, PlayerTown originTown, TownState originState, PlayerTown destTown, TownState destState, Goods returnGoods)
    {
        if (returnGoods == Goods.None) return false;
        var originShortages = ComputeTownShortages(world, originTown, originState);
        return FindSurplusForTrader(world, destTown, destState, returnGoods, isSupplyRoute: true, targetShortages: originShortages, minShortageTier: 2) is not null;
    }

    (string BoxId, ItemInstance Item, int Available)? FindSurplusForTrader(World world, PlayerTown town, TownState state, Goods allowed,
        HashSet<string>? skipped = null, HashSet<string>? skippedRecords = null, bool isSupplyRoute = false,
        TownShortageProfile? targetShortages = null, int minShortageTier = 1)
    {
        if (allowed == Goods.None) return null;
        var allStock = TownStock(world, town.Number).ToList();
        if (allStock.Count == 0) return null;
        var reserve = ReserveOf(world, town.Number, state.Key, allStock);
        long minValue = isSupplyRoute ? 0 : TraderMinUnitValue;

        (string BoxId, ItemInstance Item, int Available)? best = null;
        int bestTier = 0;
        int bestDeficit = -1;
        long bestPrice = -1;

        foreach (var (site, stock) in allStock)
        {
            if (IsArmory(site) || IsNeverSellBox(site.Id)) continue;
            if (skipped is not null && skipped.Contains(site.Id)) continue;
            foreach (var item in stock.Items)
            {
                if (skippedRecords is not null && skippedRecords.Contains(item.Record)) continue;
                if (!Wanted(item, allowed, reserve)) continue;
                if (!isSupplyRoute && !TraderAllowsItemQuality(item, state)) continue;
                int avail = reserve.Spare(item);
                if (avail <= 0) continue;
                long price = PriceOf(item);
                if (price < minValue) continue;
                int tier = 1;
                int deficit = 0;
                if (isSupplyRoute && targetShortages is not null)
                {
                    (tier, int rawDef) = targetShortages.Score(item);
                    if (tier < minShortageTier) continue;
                    if (tier >= 2 && rawDef != int.MaxValue)
                    {
                        deficit = rawDef;
                        avail = Math.Min(avail, rawDef);
                        if (avail <= 0) continue;
                    }
                }
                else if (minShortageTier > 1)
                {
                    continue;
                }
                bool better = best is null
                    || tier > bestTier
                    || (tier == bestTier && deficit > bestDeficit)
                    || (tier == bestTier && deficit == bestDeficit && price > bestPrice)
                    || (tier == bestTier && deficit == bestDeficit && price == bestPrice && string.CompareOrdinal(site.Id, best.Value.BoxId) < 0)
                    || (tier == bestTier && deficit == bestDeficit && price == bestPrice && site.Id == best.Value.BoxId && string.CompareOrdinal(item.Record, best.Value.Item.Record) < 0);
                if (better)
                {
                    best = (site.Id, item, avail);
                    bestTier = tier;
                    bestDeficit = deficit;
                    bestPrice = price;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// Counts sellable goods already placed by the player in <paramref name="inv"/>'s worn backpack that match <paramref name="allowed"/>
    /// and are worth at least <see cref="TraderMinUnitValue"/>, keeping personal weapons/armour, 1 first-aid kit, 1 splint kit, 1 robot repair kit,
    /// equipped crossbow ammo, and at least 100 nutrition / 2 food items (counting food in main grid first) untouched.
    /// </summary>
    int CountBackpackTradeGoods(Inventory inv, Goods allowed)
    {
        Goods bagAllowed = allowed & ~(Goods.Weapons | Goods.Armour);
        if (bagAllowed == Goods.None || inv.Backpack?.Contents is not { } bag) return 0;
        var ammo = EquippedCrossbowAmmo(inv);
        int keepFoodItems = 2;
        float keepFoodNutr = 100f;
        int keepMed = 0, keepSplint = 0, keepRobot = 0;
        foreach (var item in inv.Items)
        {
            if (item.Section != Carried || item.Quantity <= 0) continue;
            if (item.IsFood && item.Charges > 0f)
            {
                keepFoodItems = Math.Max(0, keepFoodItems - item.Quantity);
                keepFoodNutr = MathF.Max(0f, keepFoodNutr - item.Charges * item.Quantity);
            }
            else if (IsFirstAidKit(item)) keepMed = 1;
            else if (item.ItemFunction == ItemInfo.SplintKitFunction && item.Charges > 0f) keepSplint = 1;
            else if (IsRobotRepairKit(item)) keepRobot = 1;
        }
        int needMed = keepMed == 0 ? 1 : 0;
        int needSplint = keepSplint == 0 ? 1 : 0;
        int needRobot = keepRobot == 0 ? 1 : 0;
        int units = 0;
        foreach (var item in bag.Items)
        {
            if (PriceOf(item) < TraderMinUnitValue) continue;
            if ((KindOf(item) & bagAllowed) == 0) continue;
            if (ammo is not null && ammo.Contains(item.Record)) continue;
            int qty = item.Quantity;
            if (IsFirstAidKit(item) && needMed > 0) { int save = Math.Min(needMed, qty); needMed -= save; qty -= save; }
            else if (item.ItemFunction == ItemInfo.SplintKitFunction && item.Charges > 0f && needSplint > 0) { int save = Math.Min(needSplint, qty); needSplint -= save; qty -= save; }
            else if (IsRobotRepairKit(item) && needRobot > 0) { int save = Math.Min(needRobot, qty); needRobot -= save; qty -= save; }
            else if (KindOf(item) == Goods.Food && (keepFoodItems > 0 || keepFoodNutr > 0f))
            {
                float per = MathF.Max(item.Charges, 1f);
                int byNutr = keepFoodNutr > 0f ? (int)MathF.Ceiling(keepFoodNutr / per) : 0;
                int save = Math.Min(qty, Math.Max(keepFoodItems, byNutr));
                keepFoodItems = Math.Max(0, keepFoodItems - save);
                keepFoodNutr = MathF.Max(0f, keepFoodNutr - save * per);
                qty -= save;
            }
            units += qty;
        }
        return units;
    }

    /// <summary>
    /// Provisions the trader, in-town caravan guards, and in-town caravan pack/guard animals from non-armory Town Stock before departure.
    /// Trader personal supplies go into the main grid first so backpack space remains open for trade goods.
    /// </summary>
    void ProvisionCaravan(World world, PlayerTown town, TownState state, ulong traderId, CharacterCold traderCold)
    {
        var table = world.Characters;
        var humans = new List<CharacterCold>();
        var animals = new List<CharacterCold>();
        bool hasOrganic = false, hasRobot = false;

        if (traderCold.Inventory is not null && traderCold.Medical is { Dead: false, Incapacitated: false })
        {
            humans.Add(traderCold);
            if (IsRobot(traderCold)) hasRobot = true;
            else hasOrganic = true;
        }

        foreach (var (gid, gkey) in _caravanGuards)
        {
            if (gkey != state.Key) continue;
            var cv = CaravanOfGuard(gid);
            if (cv is null || cv.Leader != traderId) continue;
            var gc = world.LastingIds.Find(new LastingId(gid));
            if (gc.IsNone || !table.TryResolveNext(gc, out int gs) || !table.Next[gs].Alive || !InTown(world, table.Next[gs].Position, town)) continue;
            if (table.Cold(gs) is not { Inventory: not null, Medical: { Dead: false, Incapacitated: false }, InCombat: false } gcold) continue;
            humans.Add(gcold);
            if (IsRobot(gcold)) hasRobot = true;
            else hasOrganic = true;
        }

        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != state.Key || rec.Role is not (AnimalRole.Pack or AnimalRole.CaravanGuard)) continue;
            var acv = CaravanOfAnimal(aid);
            if (acv is null || acv.Leader != traderId) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive || !InTown(world, table.Next[aslot].Position, town)) continue;
            if (table.Cold(aslot) is not { Inventory: not null, Medical: { Dead: false, Incapacitated: false }, InCombat: false } acold) continue;
            if (IsRoboticAnimal(acold)) hasRobot = true;
            else { animals.Add(acold); hasOrganic = true; }
        }

        if (humans.Count == 0 && animals.Count == 0) return;

        var stockBoxes = TownStock(world, town.Number).Where(b => !IsArmory(b.Site)).ToList();
        if (stockBoxes.Count == 0) return;
        var machineNeeds = MachineNeeds(world, town.Number);
        var recordTotals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, st) in stockBoxes)
            foreach (var it in st.Items)
                recordTotals[it.Record] = recordTotals.GetValueOrDefault(it.Record) + it.Quantity;

        int took = 0;
        foreach (var member in humans)
        {
            var inv = member.Inventory!;
            bool isRobot = IsRobot(member);
            if (!isRobot)
                took += TopUpPatrolSupply(stockBoxes, inv, static i => i.IsFood && i.Charges > 0f, 100f, machineNeeds, recordTotals, out _);
            if (hasOrganic)
            {
                took += TopUpPatrolSupply(stockBoxes, inv, static i => i.ItemFunction == ItemInfo.FirstAidKitFunction && i.Charges > 0f, 50f, machineNeeds, recordTotals, out _);
                took += TopUpPatrolSupply(stockBoxes, inv, static i => i.ItemFunction == ItemInfo.SplintKitFunction && i.Charges > 0f, 30f, machineNeeds, recordTotals, out _);
            }
            if (hasRobot && (isRobot || ReferenceEquals(member, traderCold)))
                took += TopUpPatrolSupply(stockBoxes, inv, static i => i.ItemFunction == ItemInfo.RobotKitFunction && i.Charges > 0f, 50f, machineNeeds, recordTotals, out _);
            if (EquippedCrossbowAmmo(inv) is { Count: > 0 } ammoRecs)
                took += TopUpPatrolSupply(stockBoxes, inv, i => ammoRecs.Contains(i.Record) && i.Charges > 0f, 40f, machineNeeds, recordTotals, out _);
        }

        foreach (var animal in animals)
        {
            if (animal.Inventory?.Backpack?.Contents is not { } bag) continue;
            float carriedNutr = 0f;
            foreach (var it in bag.Items)
                if (IsValidAnimalFeed(it)) carriedNutr += MathF.Max(it.Charges, 1f) * Math.Max(it.Quantity, 1);
            HashSet<ItemInstance>? unfit = null;
            while (carriedNutr < 150f)
            {
                Inventory? bestBox = null;
                ItemInstance? bestItem = null;
                float bestScore = -1f;
                foreach (var (_, st) in stockBoxes)
                {
                    foreach (var it in st.Items)
                    {
                        if (!IsValidAnimalFeed(it) || it.Quantity <= 0 || (unfit is not null && unfit.Contains(it))) continue;
                        int res = machineNeeds.GetValueOrDefault(it.Record);
                        int avail = recordTotals.GetValueOrDefault(it.Record);
                        float sc = (avail > res ? 10000f : 0f) + (it.ItemFunction == FeedSystem.RawFoodFunction ? 1000f : 0f) + MathF.Max(it.Charges, 1f);
                        if (sc > bestScore) { bestScore = sc; bestBox = st; bestItem = it; }
                    }
                }
                if (bestBox is null || bestItem is null) break;
                var one = bestItem.Quantity == 1 ? bestItem : bestItem.WithQuantity(1);
                if (!bag.HasRoomIn("backpack_content", one))
                {
                    (unfit ??= new HashSet<ItemInstance>(ReferenceEqualityComparer.Instance)).Add(bestItem);
                    continue;
                }
                if (one == bestItem) bestBox.Remove(bestItem);
                else bestItem.Quantity -= 1;
                if (!bag.AddTo("backpack_content", one))
                {
                    if (one == bestItem) bestBox.Items.Add(bestItem);
                    else bestItem.Quantity += 1;
                    (unfit ??= new HashSet<ItemInstance>(ReferenceEqualityComparer.Instance)).Add(bestItem);
                    continue;
                }
                recordTotals[one.Record] = Math.Max(0, recordTotals.GetValueOrDefault(one.Record) - 1);
                carriedNutr += MathF.Max(one.Charges, 1f);
                took++;
            }
        }

        if (took > 0)
        {
            world.Machines.Touch();
            Log($"{town.Name}: caravan {traderCold.Name} provisioned {took} supply unit(s) from town stock");
        }
    }

    /// <summary>
    /// Whether the trader's own inventory or worn backpack carries at least one unit of manifest or player-packed trade cargo.
    /// </summary>
    bool TraderSelfCarriesCargo(CharacterCold cold, TraderTrip trip, TownState state)
    {
        if (cold.Inventory is not { } inv) return false;
        if (trip.Manifest.Count > 0)
        {
            var records = new HashSet<string>(trip.Manifest, StringComparer.Ordinal);
            foreach (var it in inv.Items)
                if (it.Section == "main" && records.Contains(it.Record) && it.Quantity > 0) return true;
            if (inv.Backpack?.Contents is { } bag)
                foreach (var it in bag.Items)
                    if (records.Contains(it.Record) && it.Quantity > 0) return true;
        }
        return CountBackpackTradeGoods(inv, state.TraderGoods) > 0;
    }

    /// <summary>
    /// Whether the trader (or any conscious pack animal of their caravan) still carries at least one unit of manifest or player-packed backpack cargo.
    /// </summary>
    bool TraderStillCarriesCargo(World world, CharacterCold cold, TraderTrip trip, TownState state)
    {
        if (TraderSelfCarriesCargo(cold, trip, state)) return true;
        var table = world.Characters;
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != state.Key || rec.Role != AnimalRole.Pack || cold.LastingId.IsNone || !PackOfTrader(aid, cold.LastingId.Value)) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, Inventory: { } ainv } acold || !IsHumanMember(world, acold)) continue;
            if (_packManifests.TryGetValue(aid, out var pm) && pm.Count > 0)
            {
                var recs = new HashSet<string>(pm, StringComparer.Ordinal);
                foreach (var it in ainv.Items)
                    if (it.Section == "main" && recs.Contains(it.Record) && it.Quantity > 0) return true;
                if (ainv.Backpack?.Contents is { } abag)
                    foreach (var it in abag.Items)
                        if (recs.Contains(it.Record) && it.Quantity > 0) return true;
            }
            if (CountPackAnimalTradeGoods(ainv, state.TraderGoods, IsRoboticAnimal(acold)) > 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Steps town traders once a second: maintains their job list and drives loading, outbound travel, open-shop trading, bar waiting, and returning home.
    /// </summary>
    void StepTraders(World world)
    {
        if (world.Tick % 30 != 0) return;
        StepRoadSquads(world);
        if (_traders.Count == 0 && _caravanGuards.Count == 0 && _caravans.Count == 0) return;
        StepCaravans(world);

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

            if (cold.Medical is { Dead: true })
            {
                if (_traderTrips.Remove(id, out var deadTrip))
                {
                    TownOf(key).Tell(world.GameHours, $"{r.Name} was killed on the road to {deadTrip.DestinationName}");
                    Log($"{town.Name}: trader {r.Name} died on road to {deadTrip.DestinationName}; caravan guards aborting");
                }
                continue;
            }

            var pay = PayOf(id);
            bool hungry = TooHungry(cold, pay, r.Name);
            bool on = (!hungry || _traderTrips.ContainsKey(id)) && pay.Unpaid == 0 && !IsResidentAwayCaptured(world, id, key);
            bool hasJob = cold.Jobs.Any(j => j.Type == (TaskType)TraderRow);

            if (on && !hasJob)
                cold.Jobs.Insert(0, new PermaJob((TaskType)TraderRow, ""));
            else if (!on && hasJob)
            {
                DropRow(world, slot, cold, TraderRow);
            }

            if (on)
            {
                var pos = table.Next[slot].Position;
                if (_bedHealing.ContainsKey(id) && InTown(world, pos, town)) continue;
                if (!_traderTrips.TryGetValue(id, out var trip))
                {
                    if (!InTown(world, pos, town))
                    {
                        // Never start a fresh caravan trip from the wilderness: walk the stranded trader back home first.
                        OrderStrandedCaravanMemberHome(world, town, id, c, slot, cold, pos);
                        continue;
                    }
                    _caravanReturnWalk.Remove(id);

                    if (!cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned
                        && cold.SlaveState == 0 && cold.CarriedBy.IsNone
                        && (!_traderCooldown.TryGetValue(id, out double until) || world.GameHours >= until))
                    {
                        var state = TownOf(key);
                        if (CaravanLedBy(id) is not { Approved: true } caravan)
                        {
                            // Held: the caravan waits at home until the player sends it out.
                        }
                        else if (FiefdomApi.DecisionHooks.Length > 0
                            && !DecideCaravanMayLeave(world, state.Key, caravan.Number, id, caravan.Members.Count))
                        {
                            // Another mod's decision holds the caravan at home for now.
                        }
                        else if (PickTradeDestination(world, town, state, caravan) is { } dest)
                        {
                            TownShortageProfile? destShortages = dest.IsSupplyRoute && IsPlayerTownDestination(dest.Id, out string dKeyInit)
                                && FindTown(world, dKeyInit) is { } dTownInit ? ComputeTownShortages(world, dTownInit, TownOf(dKeyInit)) : null;
                            bool hasStock = FindSurplusForTrader(world, town, state, state.TraderGoods, isSupplyRoute: dest.IsSupplyRoute, targetShortages: destShortages) is not null;
                            bool hasBag = (cold.Inventory is { } tinv && CountBackpackTradeGoods(tinv, state.TraderGoods) > 0)
                                || CountInTownPackAnimalCargo(world, town, state, id) > 0;
                            bool emptyPull = !hasStock && !hasBag && dest.IsSupplyRoute && caravan.ReturnGoods != Goods.None
                                && IsPlayerTownDestination(dest.Id, out string pullKey) && FindTown(world, pullKey) is { } pullTown
                                && DestHasNeededPullCargo(world, town, state, pullTown, TownOf(pullKey), caravan.ReturnGoods);
                            if (hasStock || hasBag || emptyPull)
                            {
                                ProvisionCaravan(world, town, state, id, cold);
                                float pullDist = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(dest.Pos.X, dest.Pos.Z));
                                double pullAbortHours = emptyPull ? Math.Clamp(pullDist / 60.0, 36.0, 144.0) : 3.0;
                                var newTrip = new TraderTrip
                                {
                                    Town = key,
                                    DestinationId = dest.Id,
                                    DestinationName = dest.Name,
                                    DestinationPos = dest.Pos,
                                    Stage = emptyPull ? TraderStage.Outbound : TraderStage.Loading,
                                    StartedAt = world.GameHours,
                                    ExpectedArrive = world.GameHours + pullAbortHours,
                                    IsSupplyRoute = dest.IsSupplyRoute,
                                    ReturnGoods = dest.IsSupplyRoute ? caravan.ReturnGoods : Goods.None,
                                    EmptyPullRun = emptyPull,
                                };
                                _traderTrips[id] = newTrip;
                                if (emptyPull)
                                {
                                    WalkTraderTo(world, slot, cold, dest.Pos);
                                    newTrip.LastWalkTick = world.Tick;
                                    state.Tell(world.GameHours, $"{cold.Name} departed empty to fetch needed supplies from {dest.Name}");
                                    EmitTownEvent(world, FiefdomTownEventKind.CaravanDeparted, state.Key, town.Name, actorLastingId: id, detail: dest.Name);
                                }
                                if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(world, slot);
                            }
                            else
                            {
                                _traderCooldown[id] = world.GameHours + 1.0;
                            }
                        }
                        else
                        {
                            _traderCooldown[id] = world.GameHours + 1.0;
                        }
                    }
                }
                else
                {
                    if (cold.OrderQueue.Front is { Row: TaskType.UseBed }) WakeForDuty(world, c, slot, cold, id);
                    if (cold.Running is { Row: (TaskType)TraderRow }
                        && !cold.InCombat && cold.Medical is not { Incapacitated: true } && !cold.IsImprisoned
                        && cold.SlaveState == 0 && cold.CarriedBy.IsNone)
                    {
                        DriveTraderTrip(world, town, TownOf(key), id, slot, cold, trip);
                    }
                }
            }
        }

        StepCaravanGuards(world);
    }

    /// <summary>
    /// Orders an unescorted caravan guard or stranded trader back to their home town day or night, overriding resident sleep stalls and applying
    /// a lateral unstuck step when local navigation mesh obstacles block the direct path.
    /// </summary>
    void OrderStrandedCaravanMemberHome(World world, PlayerTown town, ulong id, CharacterId c, int slot, CharacterCold cold, Vector3 pos)
    {
        if (cold.InCombat || cold.Medical is { Incapacitated: true } or { Dead: true }
            || cold.IsImprisoned || !cold.CarriedBy.IsNone || cold.SlaveState == 1) return;
        byte task = world.Characters.Next[slot].Task;
        if (task is (byte)CharacterTask.Treat or (byte)CharacterTask.PickUp or (byte)CharacterTask.PutDown) return;
        if (PlayerOrders.Holds(world, slot)) return;
        if (task == (byte)CharacterTask.GoTo && cold.WalkEnd == WalkEnd.None) return;

        var rec = _caravanReturnWalk.GetValueOrDefault(id);
        if (world.Tick - rec.Tick < 150) return;

        int retries = cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished ? rec.Retries + 1 : 0;
        var home = Centre(town);
        var homePoint = new Vector3(home.X, town.Position.Y, home.Y);
        var target = (retries > 0 && retries % 2 == 1) ? UnstuckStep(pos, homePoint, id, retries) : homePoint;

        world.GiveOrder(c, TaskType.MoveCusOrdered, point: target);
        _caravanReturnWalk[id] = (world.Tick, retries);
    }

    /// <summary>
    /// Computes a deterministic 95-unit lateral step away from a blocked straight-line path toward <paramref name="goal"/> so a character snagged
    /// on a local navigation mesh edge steps around it before resuming the main route.
    /// </summary>
    static Vector3 UnstuckStep(Vector3 from, Vector3 goal, ulong seedId, int retry)
    {
        var delta = new Vector2(goal.X - from.X, goal.Z - from.Z);
        float len = delta.Length();
        var fwd = len > 1f ? delta / len : new Vector2(1f, 0f);
        float sign = ((seedId + (ulong)retry) & 1UL) == 0 ? 1f : -1f;
        var perp = new Vector2(-fwd.Y * sign, fwd.X * sign);
        // Step ~75u sideways and ~55u slightly back/forward depending on retry phase.
        float forwardMix = (retry % 4 == 1) ? 0.35f : -0.35f;
        var dir = Vector2.Normalize(perp + fwd * forwardMix);
        return new Vector3(from.X + dir.X * 95f, from.Y, from.Z + dir.Y * 95f);
    }

    /// <summary>
    /// Pairs each assigned caravan guard with an active trader trip in their town: escorts healthy traders, attempts rescue when a trader is
    /// kidnapped, critically injured, or enslaved, and returns home day or night when a trader is killed or no trip is active.
    /// </summary>
    void StepCaravanGuards(World world)
    {
        if (_caravanGuards.Count == 0) return;

        var table = world.Characters;
        var activeByTown = new Dictionary<string, List<(ulong TraderId, CharacterId CharId, int Slot, CharacterCold Cold)>>(StringComparer.Ordinal);
        foreach (var (tid, trip) in _traderTrips)
        {
            var tc = world.LastingIds.Find(new LastingId(tid));
            if (tc.IsNone || !table.TryResolveNext(tc, out int tslot) || !table.Next[tslot].Alive
                || table.Cold(tslot) is not { Medical.Dead: false } tcold) continue;
            if (!activeByTown.TryGetValue(trip.Town, out var list)) activeByTown[trip.Town] = list = [];
            list.Add((tid, tc, tslot, tcold));
        }

        // Track traders already being carried or picked up by a rescuer so only one guard lifts them.
        var rescuerAssigned = new HashSet<ulong>();
        foreach (var (gid, _) in _caravanGuards)
        {
            var gc = world.LastingIds.Find(new LastingId(gid));
            if (gc.IsNone || !table.TryResolveNext(gc, out int gs) || table.Cold(gs) is not { } gcold) continue;
            if (!gcold.Carrying.IsNone && table.TryResolveNext(gcold.Carrying, out int bs) && table.Cold(bs) is { LastingId.IsNone: false } bc)
                rescuerAssigned.Add(bc.LastingId.Value);
            if (table.Next[gs].Task == (byte)CharacterTask.PickUp && !gcold.CarryTarget.IsNone
                && table.TryResolveNext(gcold.CarryTarget, out int ts2) && table.Cold(ts2) is { LastingId.IsNone: false } tc2)
                rescuerAssigned.Add(tc2.LastingId.Value);
        }

        foreach (var (id, key) in _caravanGuards.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is not { } town)
            {
                StopCaravanGuard(world, id);
                continue;
            }

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { } cold) continue;
            if (cold.Medical is { Dead: true }) continue;

            var pos = table.Next[slot].Position;

            // Leave a wounded caravan guard resting in a town bed until StepTownBedHealing wakes them.
            if (IsInPrisonerConvoy(id))
            {
                ClearCaravanBodyguardJob(world, id);
                continue;
            }
            if (_bedHealing.ContainsKey(id) && InTown(world, pos, town))
            {
                ClearCaravanBodyguardJob(world, id);
                continue;
            }

            // If this guard is carrying a rescued trader or fellow caravan guard, bring them home day or night and set them down inside town.
            if (!cold.Carrying.IsNone && table.TryResolveNext(cold.Carrying, out int carriedSlot)
                && table.Cold(carriedSlot) is { LastingId.IsNone: false } carriedCold
                && (_traders.ContainsKey(carriedCold.LastingId.Value) || _caravanGuards.ContainsKey(carriedCold.LastingId.Value)))
            {
                bool carryingTrader = _traders.ContainsKey(carriedCold.LastingId.Value);
                ClearCaravanBodyguardJob(world, id);
                if (InTown(world, pos, town))
                {
                    if (table.Next[slot].Task != (byte)CharacterTask.PutDown && !PlayerOrders.Holds(world, slot))
                    {
                        var putCheck = world.GiveOrder(c, TaskType.PutDownObject, target: cold.Carrying);
                        if (putCheck.Verdict == OrderVerdict.Run)
                        {
                            ulong carriedId = carriedCold.LastingId.Value;
                            if (carryingTrader)
                            {
                                _traderTrips.Remove(carriedId);
                                _traderCooldown[carriedId] = world.GameHours + TraderCooldownHours;
                            }
                            TownOf(key).Tell(world.GameHours, $"{r.Name} carried {carriedCold.Name} safely back to town");
                            Log($"{town.Name}: caravan guard {r.Name} delivered rescued {(carryingTrader ? "trader" : "caravan guard")} {carriedCold.Name} home");
                        }
                    }
                    _caravanReturnWalk.Remove(id);
                }
                else
                {
                    OrderStrandedCaravanMemberHome(world, town, id, c, slot, cold, pos);
                }
                continue;
            }

            var pay = PayOf(id);
            // A guard walks only with their own caravan's trader, while that trader is on a trip.
            (ulong TraderId, CharacterId CharId, int Slot, CharacterCold Cold) target = default;
            bool hasActive = false;
            if (CaravanOfGuard(id) is { Leader: not 0 } caravan && activeByTown.TryGetValue(key, out var targets))
                foreach (var t in targets)
                    if (t.TraderId == caravan.Leader) { target = t; hasActive = true; break; }
            bool on = hasActive && pay.Unpaid == 0;

            if (!on)
            {
                ClearCaravanBodyguardJob(world, id);
                if (!InTown(world, pos, town))
                    OrderStrandedCaravanMemberHome(world, town, id, c, slot, cold, pos);
                else
                    _caravanReturnWalk.Remove(id);
                continue;
            }

            var tc = target.Cold!;

            // If another caravan guard is carrying the trader back to town, escort that carrier instead of the carried trader
            // so the remaining guards stay with the rescue party rather than standing where the trader was picked up.
            CharacterId escortCharId = target.CharId;
            string escortName = tc.Name;
            bool traderCarriedHome = false;
            Vector3 escortPos = table.Next[target.Slot].Position;
            if (!tc.CarriedBy.IsNone && tc.CarriedBy != c && table.TryResolveNext(tc.CarriedBy, out int carrierSlot)
                && table.Next[carrierSlot].Alive
                && table.Cold(carrierSlot) is { Medical.Dead: false, LastingId.IsNone: false } carrierCold && carrierCold.Faction == town.Owner
                && _caravanGuards.ContainsKey(carrierCold.LastingId.Value))
            {
                escortCharId = tc.CarriedBy;
                escortName = carrierCold.Name;
                traderCarriedHome = true;
                escortPos = table.Next[carrierSlot].Position;
            }

            // Keep Bodyguard + StayCloseToTarget jobs on the active escort target (the trader, or the guard carrying them home).
            int bgIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.Bodyguard);
            int folIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.StayCloseToTarget);
            bool escortChanged = bgIdx < 0 || cold.Jobs[bgIdx].Character != escortCharId || folIdx < 0 || cold.Jobs[folIdx].Character != escortCharId;
            if (escortChanged)
            {
                for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                    if (cold.Jobs[i].Type is TaskType.Bodyguard or TaskType.StayCloseToTarget) cold.Jobs.RemoveAt(i);
                cold.Jobs.Add(PermaJob.OfCharacter(TaskType.Bodyguard, escortCharId));
                cold.Jobs.Add(PermaJob.OfCharacter(TaskType.StayCloseToTarget, escortCharId));
                if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(cold);
                Log($"{town.Name}: caravan guard {r.Name} escorting {escortName}");
            }
            else if (cold.OrderQueue.Front is { Row: TaskType.UseBed })
            {
                WakeForDuty(world, c, slot, cold, id);
            }

            // If the trader is being carried home and this escort guard stalled idle/wandering behind the carrier, nudge them along.
            if (traderCarriedHome && !cold.InCombat && cold.Medical is not { Incapacitated: true }
                && !cold.IsImprisoned && cold.CarriedBy.IsNone && !PlayerOrders.Holds(world, slot))
            {
                byte curTask = table.Next[slot].Task;
                float distToCarrier = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(escortPos.X, escortPos.Z));
                if (distToCarrier > 180f && curTask is (byte)CharacterTask.Idle or (byte)CharacterTask.Wander)
                {
                    var rec = _caravanReturnWalk.GetValueOrDefault(id);
                    if (world.Tick - rec.Tick >= 150)
                    {
                        int retries = cold.WalkEnd == WalkEnd.Failed ? rec.Retries + 1 : 0;
                        var step = (retries > 0 && retries % 2 == 1) ? UnstuckStep(pos, escortPos, id, retries) : escortPos;
                        world.GiveOrder(c, TaskType.MoveCusOrdered, point: step);
                        _caravanReturnWalk[id] = (world.Tick, retries);
                    }
                }
                else if (distToCarrier <= 140f)
                {
                    _caravanReturnWalk.Remove(id);
                }
            }
            else
            {
                _caravanReturnWalk.Remove(id);
            }

            // Active rescue when the assigned trader is kidnapped, caged, enslaved, or critically injured.
            if (cold.InCombat || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || !cold.CarriedBy.IsNone) continue;
            byte guardTask = table.Next[slot].Task;
            if (guardTask is (byte)CharacterTask.Treat or (byte)CharacterTask.PickUp or (byte)CharacterTask.PutDown) continue;

            // 1. Kidnapped (carried by a non-player): attack the kidnapper to free the trader.
            if (!tc.CarriedBy.IsNone && table.TryResolveNext(tc.CarriedBy, out int kslot)
                && table.Cold(kslot) is { Medical.Dead: false } kcold && kcold.Faction != town.Owner)
            {
                if (!PlayerOrders.Holds(world, slot))
                    world.GiveOrder(c, TaskType.FocusedMeleeAttack, target: tc.CarriedBy);
                continue;
            }

            // 2. Imprisoned in a cage: pick lock if locked, else lift them out and carry home.
            if (tc.IsImprisoned && tc.InWhat is { Length: > 0 } cageId && world.Fixtures.Find(cageId) is { } cage)
            {
                if (cage.Lock is { EffectivelyLocked: true })
                {
                    if (!PlayerOrders.Holds(world, slot))
                        world.GiveOrder(c, TaskType.PickLock, site: cageId);
                }
                else if (cold.Carrying.IsNone && rescuerAssigned.Add(target.TraderId))
                {
                    EnqueueOrderForChar(world, c, new PickUpOrder([c], target.CharId) { Tick = world.Tick + 1 });
                    Log($"{town.Name}: caravan guard {r.Name} lifting {tc.Name} from unlocked cage {cageId}");
                }
                continue;
            }

            // 3. Enslaved (not caged): attack nearby hostile slavers around the trader.
            if (tc.SlaveState == 1)
            {
                var tpos = table.Next[target.Slot].Position;
                CharacterId captor = CharacterId.None;
                float bestD2 = 350f * 350f;
                for (int s = 0; s < table.HighWater; s++)
                {
                    if (!table.Next[s].Alive || table.Cold(s) is not { Medical: { Dead: false, Incapacitated: false } } other || other.Faction == town.Owner) continue;
                    bool isCaptor = other.Faction == tc.SlaveOwner || IsLiveEnemy(town.Owner, other.Faction);
                    if (!isCaptor) continue;
                    float d2 = Vector3.DistanceSquared(table.Next[s].Position, tpos);
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        captor = table.IdOf(s);
                    }
                }
                if (!captor.IsNone && !PlayerOrders.Holds(world, slot))
                    world.GiveOrder(c, TaskType.FocusedMeleeAttack, target: captor);
                continue;
            }

            // 4. Critically injured / incapacitated trader on the ground outside town: after bandaging (or if no kit / medic blocked), pick them up and carry home.
            var traderPos = table.Next[target.Slot].Position;
            if (tc.Medical is { Incapacitated: true } && tc.CarriedBy.IsNone && !tc.IsImprisoned && !InTown(world, traderPos, town))
            {
                bool needsAid = Meitou.Simulation.FirstAid.FirstAidSystem.NeedsFirstAid(world, tc);
                bool canRoadBandage = needsAid && !tc.InCombat && !_treatRetry.ContainsKey(target.TraderId)
                    && !_kitTrips.ContainsKey(id) && Vector3.DistanceSquared(pos, traderPos) <= 450f * 450f
                    && cold.Inventory is { } ginv && HasFirstAidKit(ginv);
                if (canRoadBandage)
                    continue; // StepCaravanFirstAid will bandage them first.
                if (cold.Carrying.IsNone && !PlayerOrders.Holds(world, slot) && rescuerAssigned.Add(target.TraderId))
                {
                    EnqueueOrderForChar(world, c, new PickUpOrder([c], target.CharId) { Tick = world.Tick + 1 });
                    Log($"{town.Name}: caravan guard {r.Name} rescuing downed trader {tc.Name}");
                    continue;
                }
            }

            // 5. Critically injured / incapacitated fellow caravan guard outside town: one free guard carries them back to town while the trader
            // and remaining guards continue with the caravan mission.
            if (cold.Carrying.IsNone && !PlayerOrders.Holds(world, slot))
            {
                foreach (var (otherId, otherKey) in _caravanGuards)
                {
                    if (otherId == id || otherKey != key || rescuerAssigned.Contains(otherId)) continue;
                    var oc = world.LastingIds.Find(new LastingId(otherId));
                    if (oc.IsNone || !table.TryResolveNext(oc, out int oslot) || !table.Next[oslot].Alive) continue;
                    if (table.Cold(oslot) is not { Medical: { Dead: false, Incapacitated: true }, CarriedBy.IsNone: true, IsImprisoned: false } ocold) continue;
                    var opos = table.Next[oslot].Position;
                    if (InTown(world, opos, town)) continue;
                    if (Vector3.DistanceSquared(pos, opos) > 1200f * 1200f) continue;

                    bool needsAid = Meitou.Simulation.FirstAid.FirstAidSystem.NeedsFirstAid(world, ocold);
                    bool canRoadBandage = needsAid && !ocold.InCombat && !_treatRetry.ContainsKey(otherId)
                        && !_kitTrips.ContainsKey(id) && Vector3.DistanceSquared(pos, opos) <= 450f * 450f
                        && cold.Inventory is { } ginv && HasFirstAidKit(ginv);
                    if (canRoadBandage)
                        break; // StepCaravanFirstAid will bandage the downed guard first.

                    if (rescuerAssigned.Add(otherId))
                    {
                        EnqueueOrderForChar(world, c, new PickUpOrder([c], oc) { Tick = world.Tick + 1 });
                        Log($"{town.Name}: caravan guard {r.Name} rescuing downed caravan guard {ocold.Name}");
                        break;
                    }
                }
            }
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

                int maxCargo = inv.Backpack?.Contents is not null ? TraderBackpackMaxCargoUnits : TraderMaxCargoUnits;
                bool loadingTimedOut = world.GameHours - trip.StartedAt > 6.0;

                // Phase 1A: if carrying a batch picked up for an in-town pack animal, walk to that animal and load its backpack physically.
                if (!loadingTimedOut && trip.LoadAnimalId != 0 && trip.LoadAnimalHandingOff)
                {
                    var ac = world.LastingIds.Find(new LastingId(trip.LoadAnimalId));
                    int aslot = -1;
                    bool validAnimal = !ac.IsNone && PackOfTrader(trip.LoadAnimalId, id) && table.TryResolveNext(ac, out aslot) && table.Next[aslot].Alive
                        && InTown(world, table.Next[aslot].Position, town)
                        && table.Cold(aslot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, CarriedBy.IsNone: true } acold && acold.Faction == town.Owner
                        && HasBackpack(acold);
                    if (!validAnimal || world.Tick > trip.LoadAnimalDeadlineTick)
                    {
                        // Keep any already-picked items in trip.Manifest so the trader carries and sells them themselves.
                        trip.LoadedAnimals.Add(trip.LoadAnimalId);
                        trip.LoadAnimalId = 0;
                        trip.LoadAnimalHandingOff = false;
                        trip.AnimalLoadBatch.Clear();
                        trip.PathRetries = 0;
                        return;
                    }
                    var apos = table.Next[aslot].Position;
                    float distAnimal = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(apos.X, apos.Z));
                    bool sameFloor = MathF.Abs(pos.Y - apos.Y) <= 30f;
                    if ((distAnimal <= 55f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && distAnimal <= 95f && sameFloor))
                    {
                        int attempted = trip.AnimalLoadBatch.Count;
                        int deposited = DepositBatchIntoPackAnimal(world, trip.LoadAnimalId, inv, trip);
                        int packNow = _packManifests.TryGetValue(trip.LoadAnimalId, out var pm) ? pm.Count : 0;
                        if (deposited <= 0 || deposited < attempted || packNow >= 40)
                            trip.LoadedAnimals.Add(trip.LoadAnimalId);
                        trip.LoadAnimalId = 0;
                        trip.LoadAnimalHandingOff = false;
                        trip.AnimalLoadBatch.Clear();
                        trip.PathRetries = 0;
                        trip.LastWalkTick = 0;
                        return;
                    }
                    if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        if (table.Next[slot].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(id)) return;
                        if (world.Tick - trip.LastWalkTick < 150) return;
                        if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
                        {
                            trip.PathRetries++;
                            if (trip.PathRetries >= 5)
                            {
                                trip.LoadedAnimals.Add(trip.LoadAnimalId);
                                trip.LoadAnimalId = 0;
                                trip.LoadAnimalHandingOff = false;
                                trip.AnimalLoadBatch.Clear();
                                trip.PathRetries = 0;
                                return;
                            }
                        }
                        var step = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                            ? UnstuckStep(pos, apos, id, trip.PathRetries)
                            : apos;
                        WalkTraderTo(world, slot, cold, step);
                        trip.LastWalkTick = world.Tick;
                    }
                    return;
                }

                // Phase 1B: pick up the next batch from town-stock boxes to physically carry to an in-town Pack animal.
                TownShortageProfile? loadShortages = trip.IsSupplyRoute && IsPlayerTownDestination(trip.DestinationId, out string lDestKey)
                    && FindTown(world, lDestKey) is { } lDestTown
                    ? ComputeTownShortages(world, lDestTown, TownOf(lDestKey), trip.Manifest,
                        _animals.Where(a => a.Value.Town == state.Key && a.Value.Role == AnimalRole.Pack && PackOfTrader(a.Key, id) && _packManifests.ContainsKey(a.Key))
                            .SelectMany(a => _packManifests[a.Key]))
                    : null;
                if (!loadingTimedOut && FindPackAnimalToLoad(world, town, state.Key, trip.LoadedAnimals, id) is { } packTarget)
                {
                    if (FindSurplusForTrader(world, town, state, state.TraderGoods, trip.SkippedBoxes, trip.SkippedRecords, trip.IsSupplyRoute, loadShortages) is { } animalBox)
                    {
                        if (world.Buildings.Find(animalBox.BoxId) is { Complete: true } boxSite
                            && !IsNeverSellBox(boxSite.Id) && !IsArmory(boxSite)
                            && world.Machines.Find(animalBox.BoxId)?.Storage is { } boxStock)
                        {
                            float bd = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                            bool sameFloor = MathF.Abs(pos.Y - boxSite.Position.Y) <= 30f;
                            bool reached = (bd <= 38f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && bd <= 65f && sameFloor);
                            if (reached)
                            {
                                int batchLimit = Math.Min(packTarget.RemainingCap, maxCargo - trip.Manifest.Count);
                                if (batchLimit <= 0)
                                {
                                    trip.LoadBox = null;
                                    return;
                                }
                                trip.AnimalLoadBatch.Clear();
                                int totalMoved = 0;
                                var stockList = TownStock(world, town.Number).ToList();
                                var reserve = ReserveOf(world, town.Number, state.Key, stockList);
                                long minSupplyPrice = trip.IsSupplyRoute ? 0 : TraderMinUnitValue;
                                while (trip.AnimalLoadBatch.Count < batchLimit && trip.Manifest.Count < maxCargo)
                                {
                                    ItemInstance? pick = null;
                                    int avail = 0;
                                    int bestTier = 0;
                                    int bestDeficit = -1;
                                    long bestPrice = -1;
                                    foreach (var cand in boxStock.Items)
                                    {
                                        if (trip.SkippedRecords.Contains(cand.Record)) continue;
                                        if (!Wanted(cand, state.TraderGoods, reserve)) continue;
                                        if (!trip.IsSupplyRoute && !TraderAllowsItemQuality(cand, state)) continue;
                                        int sp = reserve.Spare(cand);
                                        if (sp <= 0) continue;
                                        long pr = PriceOf(cand);
                                        if (pr < minSupplyPrice) continue;
                                        int tier = 1;
                                        int def = 0;
                                        if (trip.IsSupplyRoute && loadShortages is not null)
                                        {
                                            (tier, int rawDef) = loadShortages.Score(cand);
                                            if (tier >= 2 && rawDef != int.MaxValue)
                                            {
                                                def = rawDef;
                                                sp = Math.Min(sp, rawDef);
                                                if (sp <= 0) continue;
                                            }
                                        }
                                        if (pick is null || tier > bestTier
                                            || (tier == bestTier && def > bestDeficit)
                                            || (tier == bestTier && def == bestDeficit && pr > bestPrice)
                                            || (tier == bestTier && def == bestDeficit && pr == bestPrice && string.CompareOrdinal(cand.Record, pick.Record) < 0))
                                        {
                                            pick = cand;
                                            avail = sp;
                                            bestTier = tier;
                                            bestDeficit = def;
                                            bestPrice = pr;
                                        }
                                    }
                                    if (pick is null) break;
                                    int want = Math.Min(avail, Math.Min(batchLimit - trip.AnimalLoadBatch.Count, maxCargo - trip.Manifest.Count));
                                    if (want <= 0) break;
                                    int moved = ItemMoves.Move(boxStock, pick, want, inv, null);
                                    if (moved > 0)
                                    {
                                        reserve.Took(pick, moved);
                                        trip.CargoUnits += moved;
                                        totalMoved += moved;
                                        for (int i = 0; i < moved; i++)
                                        {
                                            trip.Manifest.Add(pick.Record);
                                            trip.AnimalLoadBatch.Add(pick.Record);
                                        }
                                    }
                                    else if (totalMoved == 0)
                                    {
                                        trip.SkippedRecords.Add(pick.Record);
                                    }
                                    else
                                    {
                                        break;
                                    }
                                }
                                if (totalMoved > 0)
                                {
                                    world.Machines.Touch();
                                    trip.LoadBox = null;
                                    trip.LoadAnimalId = packTarget.Id;
                                    trip.LoadAnimalHandingOff = true;
                                    trip.LoadAnimalDeadlineTick = world.Tick + 2700;
                                    trip.PathRetries = 0;
                                    WalkTraderTo(world, slot, cold, packTarget.Pos);
                                    trip.LastWalkTick = world.Tick;
                                    return;
                                }
                                trip.LoadBox = null;
                                return;
                            }
                            else
                            {
                                if (trip.LoadBox != animalBox.BoxId)
                                {
                                    trip.LoadBox = animalBox.BoxId;
                                    trip.BoxTriedFlat = false;
                                    trip.BoxWalkDeadline = world.Tick + Math.Max(2400L, (long)(30f * bd));
                                    WalkTraderTo(world, slot, cold, boxSite.Position);
                                    trip.LastWalkTick = world.Tick;
                                    return;
                                }
                                bool walkFailed = cold.WalkEnd == WalkEnd.Failed;
                                bool walkStuck = world.Tick > trip.BoxWalkDeadline;
                                if (walkFailed && !trip.BoxTriedFlat)
                                {
                                    trip.BoxTriedFlat = true;
                                    MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Walk);
                                    trip.LastWalkTick = world.Tick;
                                    return;
                                }
                                if (walkFailed || walkStuck)
                                {
                                    trip.SkippedBoxes.Add(animalBox.BoxId);
                                    trip.LoadBox = null;
                                    Log($"{town.Name}: trader {cold.Name} could not reach box {animalBox.BoxId} ({(walkFailed ? "path failed" : "timeout")}, dist {bd:0}, dy {MathF.Abs(pos.Y - boxSite.Position.Y):0}), skipping");
                                    return;
                                }
                                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                                {
                                    WalkTraderTo(world, slot, cold, boxSite.Position);
                                    trip.LastWalkTick = world.Tick;
                                }
                                return;
                            }
                        }
                        else
                        {
                            trip.SkippedBoxes.Add(animalBox.BoxId);
                            return;
                        }
                    }
                }

                // Phase 2: load the trader's own pack from remaining town-stock surplus.
                if (!loadingTimedOut && trip.Manifest.Count < maxCargo && FindSurplusForTrader(world, town, state, state.TraderGoods, trip.SkippedBoxes, trip.SkippedRecords, trip.IsSupplyRoute, loadShortages) is { } next)
                {
                    if (world.Buildings.Find(next.BoxId) is { Complete: true } boxSite
                        && !IsNeverSellBox(boxSite.Id) && !IsArmory(boxSite)
                        && world.Machines.Find(next.BoxId)?.Storage is { } boxStock)
                    {
                        float bd = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(boxSite.Position.X, boxSite.Position.Z));
                        bool sameFloor = MathF.Abs(pos.Y - boxSite.Position.Y) <= 30f;
                        bool reached = (bd <= 38f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && bd <= 65f && sameFloor);
                        if (reached)
                        {
                            int want = Math.Min(next.Available, maxCargo - trip.Manifest.Count);
                            int moved = ItemMoves.Move(boxStock, next.Item, want, inv, null);
                            if (moved > 0)
                            {
                                world.Machines.Touch();
                                trip.CargoUnits += moved;
                                for (int i = 0; i < moved; i++) trip.Manifest.Add(next.Item.Record);
                                trip.LoadBox = null;
                                return;
                            }
                            // Item did not fit in the trader's remaining pack space; skip this item record so smaller items can still fill remaining slots.
                            trip.SkippedRecords.Add(next.Item.Record);
                            trip.LoadBox = null;
                            return;
                        }
                        else
                        {
                            if (trip.LoadBox != next.BoxId)
                            {
                                trip.LoadBox = next.BoxId;
                                trip.BoxTriedFlat = false;
                                trip.BoxWalkDeadline = world.Tick + Math.Max(2400L, (long)(30f * bd));
                                WalkTraderTo(world, slot, cold, boxSite.Position);
                                trip.LastWalkTick = world.Tick;
                                return;
                            }
                            bool walkFailed = cold.WalkEnd == WalkEnd.Failed;
                            bool walkStuck = world.Tick > trip.BoxWalkDeadline;
                            if (walkFailed && !trip.BoxTriedFlat)
                            {
                                trip.BoxTriedFlat = true;
                                MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Walk);
                                trip.LastWalkTick = world.Tick;
                                return;
                            }
                            if (walkFailed || walkStuck)
                            {
                                trip.SkippedBoxes.Add(next.BoxId);
                                trip.LoadBox = null;
                                Log($"{town.Name}: trader {cold.Name} could not reach box {next.BoxId} ({(walkFailed ? "path failed" : "timeout")}, dist {bd:0}, dy {MathF.Abs(pos.Y - boxSite.Position.Y):0}), skipping");
                                return;
                            }
                            if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                            {
                                WalkTraderTo(world, slot, cold, boxSite.Position);
                                trip.LastWalkTick = world.Tick;
                            }
                            return;
                        }
                    }
                    else
                    {
                        trip.SkippedBoxes.Add(next.BoxId);
                        return;
                    }
                }

                int bagUnits = CountBackpackTradeGoods(inv, state.TraderGoods) + CountInTownPackAnimalCargo(world, town, state, id);
                int totalUnits = Math.Max(trip.CargoUnits, bagUnits);
                if (totalUnits == 0)
                {
                    if (trip.IsSupplyRoute && trip.ReturnGoods != Goods.None
                        && IsPlayerTownDestination(trip.DestinationId, out string pDestKey)
                        && FindTown(world, pDestKey) is { } pDestTown
                        && DestHasNeededPullCargo(world, town, state, pDestTown, TownOf(pDestKey), trip.ReturnGoods))
                    {
                        trip.EmptyPullRun = true;
                    }
                    else
                    {
                        _traderTrips.Remove(id);
                        _traderCooldown[id] = world.GameHours + 1.0;
                        if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                        return;
                    }
                }

                float dist = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                double abortHours = Math.Clamp(dist / 60.0, 36.0, 144.0);
                trip.Stage = TraderStage.Outbound;
                trip.StartedAt = world.GameHours;
                trip.ExpectedArrive = world.GameHours + abortHours;
                trip.LastWalkTick = 0;
                trip.PathRetries = 0;
                trip.LoadBox = null;
                trip.LoadAnimalId = 0;
                trip.LoadAnimalHandingOff = false;
                trip.AnimalLoadBatch.Clear();
                WalkTraderTo(world, slot, cold, trip.DestinationPos);
                trip.LastWalkTick = world.Tick;
                state.Tell(world.GameHours, $"{cold.Name} set out for {trip.DestinationName} with {totalUnits} trade goods");
                EmitTownEvent(world, FiefdomTownEventKind.CaravanDeparted, state.Key, town.Name, actorLastingId: id, detail: trip.DestinationName);
                Log($"{town.Name}: trader {cold.Name} outbound to {trip.DestinationName} ({totalUnits} units, {dist:0}u away)");
                break;

            case TraderStage.Outbound:
                float distToDest = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                if (trip.IsSupplyRoute)
                {
                    if (!IsPlayerTownDestination(trip.DestinationId, out string destKey)
                        || FindTown(world, destKey) is not { } destTown || destTown.Owner != town.Owner)
                    {
                        state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: supply destination is no longer available");
                        BeginTraderReturn(world, town, slot, cold, trip);
                        return;
                    }
                    var destArea = AskTownArea(world, pos, destTown);
                    if (destArea != false && (destArea == true || distToDest <= MathF.Max(destTown.Radius, 280f) || (cold.WalkEnd == WalkEnd.Finished && distToDest <= destTown.Radius + 250f)))
                    {
                        trip.Stage = trip.EmptyPullRun && trip.ReturnGoods != Goods.None
                            ? TraderStage.LoadingReturnAtPlayerTown
                            : TraderStage.UnloadingAtPlayerTown;
                        trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 8.0);
                        trip.PathRetries = 0;
                        trip.UnloadBox = null;
                        trip.LoadBox = null;
                        trip.SkippedBoxes.Clear();
                        trip.SkippedRecords.Clear();
                        trip.RelayedAnimals.Clear();
                        trip.RelayAnimalId = 0;
                        trip.RelayTrips = 0;
                        trip.DeliveredUnits = 0;
                        trip.LastWalkTick = 0;
                        Log($"{town.Name}: supply convoy {cold.Name} arrived at {destTown.Name}, {(trip.EmptyPullRun ? "loading shortage pull cargo" : "unloading cargo")}");
                        return;
                    }
                }
                else if (distToDest <= 700f || (cold.WalkEnd == WalkEnd.Finished && distToDest <= 1000f))
                {
                    trip.Stage = TraderStage.Shopping;
                    trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 8.0);
                    trip.PathRetries = 0;
                    trip.TargetShopBuilding = null;
                    trip.TargetShopName = null;
                    trip.TargetShopTerms = null;
                    trip.LastWalkTick = 0;
                    return;
                }
                if (!trip.EmptyPullRun && !TraderStillCarriesCargo(world, cold, trip, state))
                {
                    state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: no trade goods left to sell");
                    Log($"{town.Name}: trader {cold.Name} aborted road to {trip.DestinationName} (cargo gone), returning home");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (world.GameHours >= trip.ExpectedArrive)
                {
                    state.Tell(world.GameHours, $"{cold.Name} could not reach {trip.DestinationName} in time and turned back");
                    Log($"{town.Name}: trader {cold.Name} timed out on road to {trip.DestinationName} ({distToDest:0}u away), returning without selling");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (HoldCaravanForEscorts(world, id, slot, cold, pos, trip))
                    return;
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    if (table.Next[slot].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(id)) return;
                    if (world.Tick - trip.LastWalkTick < 150) return;
                    if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished && trip.LastWalkTick != 0)
                    {
                        trip.PathRetries++;
                        if (trip.PathRetries >= 8)
                        {
                            state.Tell(world.GameHours, $"{cold.Name} could not find a road to {trip.DestinationName} and turned back");
                            Log($"{town.Name}: trader {cold.Name} failed to path to {trip.DestinationName} after {trip.PathRetries} tries ({distToDest:0}u away), returning");
                            BeginTraderReturn(world, town, slot, cold, trip);
                            return;
                        }
                    }
                    var nextPoint = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                        ? UnstuckStep(pos, trip.DestinationPos, id, trip.PathRetries)
                        : trip.DestinationPos;
                    WalkTraderTo(world, slot, cold, nextPoint);
                    trip.LastWalkTick = world.Tick;
                }
                break;

            case TraderStage.Shopping:
                if (IsTradeDestinationHostile(world, trip.DestinationId, town.Owner))
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: faction is hostile");
                    Log($"{town.Name}: trader {cold.Name} aborted at {trip.DestinationName} (hostile)");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (world.GameHours >= trip.ExpectedArrive)
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    state.Tell(world.GameHours, $"{cold.Name} could not finish trading in {trip.DestinationName} and turned back");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }

                // Step A: if walking to a nearby pack animal to pull the next batch of cargo for relay, handle that transfer first.
                if (trip.RelayAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(trip.RelayAnimalId));
                    int aslot = -1;
                    bool validAnimal = !ac.IsNone && table.TryResolveNext(ac, out aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, CarriedBy.IsNone: true } relayCold && relayCold.Faction == town.Owner;
                    if (!validAnimal || world.Tick > trip.RelayDeadlineTick)
                    {
                        trip.RelayedAnimals.Add(trip.RelayAnimalId);
                        trip.RelayAnimalId = 0;
                        trip.PathRetries = 0;
                        return;
                    }
                    var apos = table.Next[aslot].Position;
                    float distAnimal = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(apos.X, apos.Z));
                    if (distAnimal > 900f)
                    {
                        trip.RelayedAnimals.Add(trip.RelayAnimalId);
                        trip.RelayAnimalId = 0;
                        trip.PathRetries = 0;
                        return;
                    }
                    if (distAnimal <= 85f || (cold.WalkEnd == WalkEnd.Finished && distAnimal <= 145f))
                    {
                        int cap = cold.Inventory?.Backpack?.Contents is not null ? TraderBackpackMaxCargoUnits : TraderMaxCargoUnits;
                        int moved = cold.Inventory is { } tinv
                            ? PullCargoFromPackAnimal(world, trip.RelayAnimalId, tinv, trip, state.TraderGoods, cap)
                            : 0;
                        if (moved > 0)
                        {
                            trip.RelayTrips++;
                            trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 4.0);
                            Log($"{town.Name}: trader {cold.Name} took {moved} goods from pack animal to relay to shop");
                        }
                        else
                        {
                            trip.RelayedAnimals.Add(trip.RelayAnimalId);
                        }
                        trip.RelayAnimalId = 0;
                        trip.TargetShopBuilding = null;
                        trip.PathRetries = 0;
                        trip.LastWalkTick = 0;
                        return;
                    }
                    if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        if (table.Next[slot].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(id)) return;
                        if (world.Tick - trip.LastWalkTick < 150) return;
                        if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
                        {
                            trip.PathRetries++;
                            if (trip.PathRetries >= 5)
                            {
                                trip.RelayedAnimals.Add(trip.RelayAnimalId);
                                trip.RelayAnimalId = 0;
                                trip.PathRetries = 0;
                                return;
                            }
                        }
                        var step = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                            ? UnstuckStep(pos, apos, id, trip.PathRetries)
                            : apos;
                        WalkTraderTo(world, slot, cold, step);
                        trip.LastWalkTick = world.Tick;
                    }
                    return;
                }

                // Step B: if the trader's own pack has no sellable goods right now, check for a nearby pack animal to relay from before leaving.
                if (!TraderSelfCarriesCargo(cold, trip, state))
                {
                    if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithCargo(world, state.Key, id, pos, state.TraderGoods, trip.RelayedAnimals) is { } nextAnimal)
                    {
                        trip.PackCatchUpUntil = 0;
                        trip.RelayAnimalId = nextAnimal.Id;
                        trip.RelayDeadlineTick = world.Tick + 2700;
                        trip.PathRetries = 0;
                        WalkTraderTo(world, slot, cold, nextAnimal.Pos);
                        trip.LastWalkTick = world.Tick;
                        return;
                    }
                    // If a slower pack animal with cargo is still catching up (within 2500u), pause briefly (up to 1.5 game hours) instead of leaving it behind.
                    if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithCargo(world, state.Key, id, pos, state.TraderGoods, trip.RelayedAnimals, 2500f) is not null)
                    {
                        if (trip.PackCatchUpUntil <= 0) trip.PackCatchUpUntil = world.GameHours + 1.5;
                        if (world.GameHours < trip.PackCatchUpUntil) return;
                    }
                    if (trip.TripProceeds > 0 || trip.TripSoldUnits > 0)
                        AnnounceTripProceeds(world, town, state, cold, trip);
                    else
                        state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: no trade goods left to sell");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }

                var (bestShop, totalShops) = EvaluateTownShops(world, trip, cold, state, pos);
                if (bestShop is { } chosen)
                {
                    if (trip.TargetShopBuilding != chosen.BuildingId)
                    {
                        trip.TargetShopBuilding = chosen.BuildingId;
                        trip.TargetShopName = chosen.ShopName;
                        trip.TargetShopPos = chosen.Pos;
                        trip.TargetShopTerms = chosen.Terms;
                        trip.PathRetries = 0;
                        WalkTraderTo(world, slot, cold, chosen.Pos);
                        trip.LastWalkTick = world.Tick;
                        Log($"{town.Name}: trader {cold.Name} heading to open shop {chosen.ShopName} in {trip.DestinationName}");
                        return;
                    }

                    float distToShop = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(chosen.Pos.X, chosen.Pos.Z));
                    if (distToShop <= 105f || (cold.WalkEnd == WalkEnd.Finished && distToShop <= 190f))
                    {
                        CompleteTradeAtDestination(world, town, state, slot, cold, trip, chosen.Terms, chosen.ShopName);
                        return;
                    }

                    if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    {
                        if (world.Tick - trip.LastWalkTick < 150) return;
                        if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished)
                        {
                            trip.PathRetries++;
                            if (trip.PathRetries >= 6)
                            {
                                // Close enough to the town's shop district: sell at this open shop's terms if within 350u, else return.
                                if (distToShop <= 350f)
                                {
                                    CompleteTradeAtDestination(world, town, state, slot, cold, trip, chosen.Terms, chosen.ShopName);
                                    return;
                                }
                                Log($"{town.Name}: trader {cold.Name} could not reach shop {chosen.ShopName} in {trip.DestinationName}, returning");
                                BeginTraderReturn(world, town, slot, cold, trip);
                                return;
                            }
                        }
                        var step = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                            ? UnstuckStep(pos, chosen.Pos, id, trip.PathRetries)
                            : chosen.Pos;
                        WalkTraderTo(world, slot, cold, step);
                        trip.LastWalkTick = world.Tick;
                    }
                    return;
                }

                if (totalShops > 0)
                {
                    // Shops exist in this town, but all are currently closed (e.g. night): wait in a nearby open bar until one opens.
                    trip.Stage = TraderStage.WaitingAtBar;
                    trip.WaitStartedAt = world.GameHours;
                    trip.WaitAnnounced = false;
                    trip.WaitBarBuilding = null;
                    trip.NextShopCheckTick = world.Tick + 300;
                    trip.PathRetries = 0;
                    trip.LastWalkTick = 0;
                    return;
                }

                // Fallback for settlements with no registered shop squads: complete trade at the town center.
                float distCentre = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z));
                if (distCentre <= TraderArriveRadius || (cold.WalkEnd == WalkEnd.Finished && distCentre <= 600f))
                {
                    CompleteTradeAtDestination(world, town, state, slot, cold, trip, null, null);
                    return;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo && world.Tick - trip.LastWalkTick >= 150)
                {
                    WalkTraderTo(world, slot, cold, trip.DestinationPos);
                    trip.LastWalkTick = world.Tick;
                }
                break;

            case TraderStage.WaitingAtBar:
                if (IsTradeDestinationHostile(world, trip.DestinationId, town.Owner))
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    state.Tell(world.GameHours, $"{cold.Name} left {trip.DestinationName}: faction is hostile");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (!TraderStillCarriesCargo(world, cold, trip, state))
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }
                if (trip.WaitStartedAt <= 0) trip.WaitStartedAt = world.GameHours;
                if (world.GameHours - trip.WaitStartedAt >= 16.0)
                {
                    AnnounceTripProceeds(world, town, state, cold, trip);
                    state.Tell(world.GameHours, $"{cold.Name} left {trip.DestinationName}: shops stayed closed");
                    Log($"{town.Name}: trader {cold.Name} waited 16h in {trip.DestinationName} with no open shop, returning");
                    BeginTraderReturn(world, town, slot, cold, trip);
                    return;
                }

                if (world.Tick >= trip.NextShopCheckTick)
                {
                    trip.NextShopCheckTick = world.Tick + 300;
                    var (reopened, _) = EvaluateTownShops(world, trip, cold, state, pos);
                    if (reopened is not null)
                    {
                        trip.Stage = TraderStage.Shopping;
                        trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 8.0);
                        trip.TargetShopBuilding = null;
                        trip.PathRetries = 0;
                        trip.LastWalkTick = 0;
                        Log($"{town.Name}: trader {cold.Name}: shops opened in {trip.DestinationName}, heading to {reopened.Value.ShopName}");
                        return;
                    }
                }

                if (trip.WaitBarBuilding is null)
                {
                    var bar = FindOpenTownBar(world, trip.DestinationId, trip.DestinationPos, pos);
                    if (bar is { } foundBar)
                    {
                        trip.WaitBarBuilding = foundBar.BuildingId;
                        trip.WaitBarPos = foundBar.Pos;
                        if (!trip.WaitAnnounced)
                        {
                            trip.WaitAnnounced = true;
                            state.Tell(world.GameHours, $"{cold.Name} is waiting at the bar in {trip.DestinationName} for shops to open");
                            Log($"{town.Name}: trader {cold.Name} waiting at bar {foundBar.BuildingId} in {trip.DestinationName} for shops to open");
                        }
                        WalkTraderTo(world, slot, cold, foundBar.Pos);
                        trip.LastWalkTick = world.Tick;
                    }
                    else
                    {
                        trip.WaitBarBuilding = "";
                        trip.WaitBarPos = trip.DestinationPos;
                        if (!trip.WaitAnnounced)
                        {
                            trip.WaitAnnounced = true;
                            state.Tell(world.GameHours, $"{cold.Name} is waiting in {trip.DestinationName} for shops to open");
                            Log($"{town.Name}: trader {cold.Name} waiting outside in {trip.DestinationName} (no open bar) for shops to open");
                        }
                    }
                }
                else if (trip.WaitBarBuilding.Length > 0)
                {
                    float distBar = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(trip.WaitBarPos.X, trip.WaitBarPos.Z));
                    if (distBar > 95f && table.Next[slot].Task != (byte)CharacterTask.GoTo && world.Tick - trip.LastWalkTick >= 150)
                    {
                        WalkTraderTo(world, slot, cold, trip.WaitBarPos);
                        trip.LastWalkTick = world.Tick;
                    }
                }
                break;

            case TraderStage.UnloadingAtPlayerTown:
                DriveSupplyUnloadAtTown(world, town, state, id, slot, cold, trip);
                break;

            case TraderStage.LoadingReturnAtPlayerTown:
                DriveSupplyLoadReturnAtTown(world, town, state, id, slot, cold, trip);
                break;

            case TraderStage.Returning:
                var home = Centre(town);
                float distHome = Vector2.Distance(new Vector2(pos.X, pos.Z), home);
                var homeArea = AskTownArea(world, pos, town);
                if (homeArea != false && (homeArea == true || distHome <= MathF.Max(town.Radius, 180f) || (cold.WalkEnd == WalkEnd.Finished && distHome <= MathF.Max(town.Radius + 150f, 350f))))
                {
                    if (trip.IsSupplyRoute && (trip.CarryingReturnCargo || trip.Manifest.Count > 0
                        || FindNearbyPackAnimalWithManifest(world, trip.Town, id, pos, trip.RelayedAnimals, 2500f) is not null))
                    {
                        if (!UnloadManifestIntoTownStockStep(world, town, state, id, slot, cold, trip, isReturnLeg: true))
                            return;
                    }
                    state.Tell(world.GameHours, $"{cold.Name} returned home from {trip.DestinationName}");
                    EmitTownEvent(world, FiefdomTownEventKind.CaravanReturned, state.Key, town.Name, actorLastingId: id, detail: trip.DestinationName);
                    Log($"{town.Name}: trader {cold.Name} returned from {trip.DestinationName}");
                    _traderTrips.Remove(id);
                    _traderCooldown[id] = world.GameHours + TraderCooldownHours;
                    if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                    return;
                }
                if (world.GameHours >= trip.ExpectedArrive || trip.PathRetries >= 10)
                {
                    state.Tell(world.GameHours, $"{cold.Name} ended the return trip from {trip.DestinationName}");
                    Log($"{town.Name}: trader {cold.Name} ended return from {trip.DestinationName} ({distHome:0}u from town, retries {trip.PathRetries})");
                    _traderTrips.Remove(id);
                    _traderCooldown[id] = world.GameHours + TraderCooldownHours;
                    if (cold.Running is { Row: (TaskType)TraderRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                    return;
                }
                if (HoldCaravanForEscorts(world, id, slot, cold, pos, trip))
                    return;
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    if (table.Next[slot].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(id)) return;
                    if (world.Tick - trip.LastWalkTick < 150) return;
                    if (cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished && trip.LastWalkTick != 0) trip.PathRetries++;
                    var homePoint = new Vector3(home.X, town.Position.Y, home.Y);
                    var nextHome = (trip.PathRetries > 0 && trip.PathRetries % 2 == 1)
                        ? UnstuckStep(pos, homePoint, id, trip.PathRetries)
                        : homePoint;
                    WalkTraderTo(world, slot, cold, nextHome);
                    trip.LastWalkTick = world.Tick;
                }
                break;
        }
    }

    void DriveSupplyUnloadAtTown(World world, PlayerTown originTown, TownState originState, ulong id, int slot, CharacterCold cold, TraderTrip trip)
    {
        if (!IsPlayerTownDestination(trip.DestinationId, out string destKey)
            || FindTown(world, destKey) is not { } destTown || destTown.Owner != originTown.Owner)
        {
            BeginTraderReturn(world, originTown, slot, cold, trip);
            return;
        }
        var destState = TownOf(destKey);
        if (!UnloadManifestIntoTownStockStep(world, destTown, destState, id, slot, cold, trip, isReturnLeg: false))
            return;

        if (trip.DeliveredUnits > 0)
        {
            originState.Tell(world.GameHours, $"{cold.Name} delivered {trip.DeliveredUnits} supply item(s) to {destTown.Name}");
            destState.Tell(world.GameHours, $"Received {trip.DeliveredUnits} supply item(s) from {originTown.Name}");
            Log($"{originTown.Name}: supply convoy {cold.Name} delivered {trip.DeliveredUnits} unit(s) into {destTown.Name} town stock");
        }
        if (trip.Manifest.Count > 0)
        {
            destState.Tell(world.GameHours, $"{cold.Name} left {trip.Manifest.Count} item(s) packed: no room in town stock");
            Log($"{destTown.Name}: supply convoy {cold.Name} could not unload {trip.Manifest.Count} remaining item(s) (town stock full)");
        }

        if (trip.ReturnGoods != Goods.None)
        {
            trip.Stage = TraderStage.LoadingReturnAtPlayerTown;
            trip.StartedAt = world.GameHours;
            trip.ExpectedArrive = world.GameHours + 4.0;
            trip.PackCatchUpUntil = 0;
            trip.LoadBox = null;
            trip.SkippedBoxes.Clear();
            trip.SkippedRecords.Clear();
            trip.LoadedAnimals.Clear();
            trip.LoadAnimalId = 0;
            trip.LoadAnimalHandingOff = false;
            trip.AnimalLoadBatch.Clear();
            trip.CargoUnits = trip.Manifest.Count;
            trip.DeliveredUnits = 0;
            return;
        }

        BeginTraderReturn(world, originTown, slot, cold, trip);
    }

    /// <summary>
    /// Walks the trader to accepting non-armory Town Stock containers in <paramref name="targetTown"/> and deposits carried manifest items
    /// (relaying from caravan pack animals when needed). Never deletes overflow when no box accepts or fits remaining items. Returns true when
    /// unloading is complete or no further items can be placed.
    /// </summary>
    bool UnloadManifestIntoTownStockStep(World world, PlayerTown targetTown, TownState targetState, ulong id, int slot, CharacterCold cold,
        TraderTrip trip, bool isReturnLeg)
    {
        if (cold.Inventory is not { } inv) return true;
        if (world.GameHours >= trip.ExpectedArrive) return true;

        var table = world.Characters;
        var pos = table.Next[slot].Position;

        // Step A: if walking to a nearby pack animal to pull its cargo into the trader's pack for unloading, handle that first.
        if (trip.RelayAnimalId != 0)
        {
            var ac = world.LastingIds.Find(new LastingId(trip.RelayAnimalId));
            int aslot = -1;
            bool validAnimal = !ac.IsNone && table.TryResolveNext(ac, out aslot) && table.Next[aslot].Alive
                && table.Cold(aslot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false, CarriedBy.IsNone: true } relayCold
                && relayCold.Faction == targetTown.Owner;
            if (!validAnimal || world.Tick > trip.RelayDeadlineTick)
            {
                trip.RelayedAnimals.Add(trip.RelayAnimalId);
                trip.RelayAnimalId = 0;
                return false;
            }
            var apos = table.Next[aslot].Position;
            float distAnimal = Vector2.Distance(new(pos.X, pos.Z), new(apos.X, apos.Z));
            if (distAnimal <= 85f || (cold.WalkEnd == WalkEnd.Finished && distAnimal <= 145f))
            {
                int cap = inv.Backpack?.Contents is not null ? TraderBackpackMaxCargoUnits : TraderMaxCargoUnits;
                int moved = PullCargoFromPackAnimal(world, trip.RelayAnimalId, inv, trip, Goods.None, cap);
                if (moved > 0) trip.RelayTrips++;
                else trip.RelayedAnimals.Add(trip.RelayAnimalId);
                trip.RelayAnimalId = 0;
                trip.UnloadBox = null;
                return false;
            }
            if (table.Next[slot].Task != (byte)CharacterTask.GoTo && world.Tick - trip.LastWalkTick >= 150)
            {
                WalkTraderTo(world, slot, cold, apos);
                trip.LastWalkTick = world.Tick;
            }
            return false;
        }

        // Step B: find an accepting non-armory Town Stock box for any still-carried manifest item.
        string? boxId = null;
        if (trip.Manifest.Count > 0)
        {
            var manifestSet = new HashSet<string>(trip.Manifest, StringComparer.Ordinal);
            foreach (var (_, carried) in CarriedItems(inv))
            {
                if (carried.Quantity <= 0 || !manifestSet.Contains(carried.Record)) continue;
                if (FindSupplyDepositBox(world, targetTown.Number, carried, pos, trip.SkippedBoxes) is { } found)
                {
                    boxId = found;
                    break;
                }
            }
        }

        if (boxId is null)
        {
            // No more items in the trader pack can be stored: check if a nearby pack animal still has manifest items to unload.
            if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithManifest(world, trip.Town, id, pos, trip.RelayedAnimals) is { } relayAnimal)
            {
                trip.PackCatchUpUntil = 0;
                trip.RelayAnimalId = relayAnimal.Id;
                trip.RelayDeadlineTick = world.Tick + 2700;
                WalkTraderTo(world, slot, cold, relayAnimal.Pos);
                trip.LastWalkTick = world.Tick;
                return false;
            }
            if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithManifest(world, trip.Town, id, pos, trip.RelayedAnimals, 2500f) is not null)
            {
                if (trip.PackCatchUpUntil <= 0) trip.PackCatchUpUntil = world.GameHours + 1.5;
                if (world.GameHours < trip.PackCatchUpUntil) return false;
            }
            return true;
        }

        if (world.Buildings.Find(boxId) is not { Complete: true, Destroyed: false } boxSite
            || world.Machines.Find(boxId) is not { Closed: false, Storage: { } stock } boxMachine
            || !IsTownStock(world, boxSite) || IsArmory(boxSite))
        {
            trip.SkippedBoxes.Add(boxId);
            trip.UnloadBox = null;
            return false;
        }

        float bd = Vector2.Distance(new(pos.X, pos.Z), new(boxSite.Position.X, boxSite.Position.Z));
        bool sameFloor = MathF.Abs(pos.Y - boxSite.Position.Y) <= 30f;
        bool reached = (bd <= 42f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && bd <= 70f && sameFloor);
        if (reached)
        {
            var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string rec in trip.Manifest) wanted[rec] = wanted.GetValueOrDefault(rec) + 1;
            int putTotal = 0;
            foreach (var (container, piece) in CarriedItems(inv).ToList())
            {
                if (!wanted.TryGetValue(piece.Record, out int need) || need <= 0) continue;
                if (!BoxAcceptsWorkerItem(boxMachine, piece)) continue;
                int put = ItemMoves.Move(container, piece, Math.Min(need, piece.Quantity), stock, Carried);
                if (put > 0)
                {
                    putTotal += put;
                    wanted[piece.Record] = need - put;
                    for (int k = 0; k < put; k++) trip.Manifest.Remove(piece.Record);
                }
            }
            if (putTotal > 0)
            {
                world.Machines.Touch();
                trip.DeliveredUnits += putTotal;
                trip.CargoUnits = Math.Max(0, trip.CargoUnits - putTotal);
            }
            else
            {
                trip.SkippedBoxes.Add(boxId);
            }
            trip.UnloadBox = null;
            return false;
        }

        if (trip.UnloadBox != boxId)
        {
            trip.UnloadBox = boxId;
            trip.BoxTriedFlat = false;
            trip.BoxWalkDeadline = world.Tick + Math.Max(2400L, (long)(30f * bd));
            WalkTraderTo(world, slot, cold, boxSite.Position);
            trip.LastWalkTick = world.Tick;
            return false;
        }
        bool walkFailed = cold.WalkEnd == WalkEnd.Failed;
        if (walkFailed && !trip.BoxTriedFlat)
        {
            trip.BoxTriedFlat = true;
            MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Walk);
            trip.LastWalkTick = world.Tick;
            return false;
        }
        if (walkFailed || world.Tick > trip.BoxWalkDeadline)
        {
            trip.SkippedBoxes.Add(boxId);
            trip.UnloadBox = null;
            return false;
        }
        if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
        {
            WalkTraderTo(world, slot, cold, boxSite.Position);
            trip.LastWalkTick = world.Tick;
        }
        return false;
    }

    string? FindSupplyDepositBox(World world, int townNumber, ItemInstance item, Vector3 near, HashSet<string> skipped)
    {
        string? bestSpec = null, bestGen = null;
        float bestSpecD2 = float.MaxValue, bestGenD2 = float.MaxValue;
        var from2 = new Vector2(near.X, near.Z);
        foreach (var (m, site) in GetWorldIndex(world).ForTown(townNumber).CompleteMachines)
        {
            if (skipped.Contains(site.Id)) continue;
            if (!m.Data.IsStorage || m.Closed || m.Storage is not { } stock) continue;
            if (!IsTownStock(world, site) || IsArmory(site)) continue;

            bool specialized = m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != Meitou.Data.Fcs.FcsRecordType.Item;
            if (specialized)
            {
                if (!m.Data.Accepts(item.Record, item.Type) || !stock.HasRoomIn(Carried, item)) continue;
                float d2 = Vector2.DistanceSquared(from2, new(site.Position.X, site.Position.Z));
                if (bestSpec is null || d2 < bestSpecD2 || (d2 == bestSpecD2 && StringComparer.Ordinal.Compare(site.Id, bestSpec) < 0))
                {
                    bestSpec = site.Id;
                    bestSpecD2 = d2;
                }
            }
            else
            {
                if (bestSpec is not null) continue;
                if (!m.Data.TakesByHand(item.Record, item.Type) || !stock.HasRoomIn(Carried, item)) continue;
                float d2 = Vector2.DistanceSquared(from2, new(site.Position.X, site.Position.Z));
                if (bestGen is null || d2 < bestGenD2 || (d2 == bestGenD2 && StringComparer.Ordinal.Compare(site.Id, bestGen) < 0))
                {
                    bestGen = site.Id;
                    bestGenD2 = d2;
                }
            }
        }
        return bestSpec ?? bestGen;
    }

    /// <summary>
    /// Cohesion pacing for road caravans: pauses the trader on <see cref="TraderRow"/> (with <c>LastWalkTick = 0</c> so pauses never count as
    /// path failures) whenever an assigned caravan guard or caravan animal is fighting within 900u or lagging 260u..2200u behind.
    /// </summary>
    bool HoldCaravanForEscorts(World world, ulong traderId, int slot, CharacterCold cold, Vector3 pos, TraderTrip trip)
    {
        if (cold.InCombat || CaravanLedBy(traderId) is not { } cv) return false;
        if (cv.Members.Count == 0 && cv.Animals.Count == 0) return false;
        var table = world.Characters;
        byte task = table.Next[slot].Task;
        if (task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(traderId)) return false;

        var t2 = new Vector2(pos.X, pos.Z);
        bool hold = false;

        bool NeedsHold(ulong mid, bool isGuard)
        {
            if (isGuard)
            {
                if (!_caravanGuards.ContainsKey(mid) || PayOf(mid).Unpaid > 0 || IsInPrisonerConvoy(mid)) return false;
            }
            else if (!_animals.TryGetValue(mid, out var ar) || ar.Role is not (AnimalRole.Pack or AnimalRole.CaravanGuard)
                || _activeConvoyAnimals.Contains(mid))
            {
                return false;
            }
            if (_bedHealing.ContainsKey(mid)) return false;
            var mc = world.LastingIds.Find(new LastingId(mid));
            if (mc.IsNone || _musterActive.ContainsKey(mc) || !table.TryResolveNext(mc, out int ms) || !table.Next[ms].Alive) return false;
            if (table.Cold(ms) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false }, InSomething: HeldState.None, SlaveState: 0, CarriedBy.IsNone: true, Carrying.IsNone: true } mcold)
                return false;
            var mp = table.Next[ms].Position;
            float md = Vector2.Distance(t2, new Vector2(mp.X, mp.Z));
            return (mcold.InCombat && md <= 900f) || (md >= 260f && md <= 2200f);
        }

        for (int i = 0; i < cv.Members.Count && !hold; i++)
            if (NeedsHold(cv.Members[i], isGuard: true)) hold = true;
        for (int i = 0; i < cv.Animals.Count && !hold; i++)
            if (NeedsHold(cv.Animals[i], isGuard: false)) hold = true;

        if (!hold) return false;

        trip.LastWalkTick = 0;
        if (task == (byte)CharacterTask.GoTo)
        {
            int waitIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)TraderRow);
            if (waitIdx >= 0)
            {
                TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)TraderRow, TaskSource.Job)
                {
                    Job = waitIdx,
                    Mode = SpeedMode.Walk,
                });
            }
        }
        return true;
    }

    (ulong Id, Vector3 Pos)? FindNearbyPackAnimalWithManifest(World world, string originTownKey, ulong traderId, Vector3 nearPos, HashSet<ulong> done, float maxRange = 700f)
    {
        var table = world.Characters;
        float rangeSq = maxRange * maxRange;
        (ulong Id, Vector3 Pos)? best = null;
        float bestD2 = float.MaxValue;
        foreach (var (aid, rec) in _animals)
        {
            if (rec.Town != originTownKey || rec.Role != AnimalRole.Pack || done.Contains(aid) || !PackOfTrader(aid, traderId)) continue;
            if (!_packManifests.TryGetValue(aid, out var pm) || pm.Count == 0) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
            if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, CarriedBy.IsNone: true }) continue;
            var apos = table.Next[aslot].Position;
            float d2 = Vector2.DistanceSquared(new(apos.X, apos.Z), new(nearPos.X, nearPos.Z));
            if (d2 > rangeSq) continue;
            if (best is null || d2 < bestD2 || (MathF.Abs(d2 - bestD2) < 1f && aid < best.Value.Id))
            {
                best = (aid, apos);
                bestD2 = d2;
            }
        }
        return best;
    }

    void DriveSupplyLoadReturnAtTown(World world, PlayerTown originTown, TownState originState, ulong id, int slot, CharacterCold cold, TraderTrip trip)
    {
        if (cold.Inventory is not { } inv
            || !IsPlayerTownDestination(trip.DestinationId, out string destKey)
            || FindTown(world, destKey) is not { } destTown || destTown.Owner != originTown.Owner)
        {
            BeginTraderReturn(world, originTown, slot, cold, trip);
            return;
        }
        var destState = TownOf(destKey);
        int maxCargo = inv.Backpack?.Contents is not null ? TraderBackpackMaxCargoUnits : TraderMaxCargoUnits;
        bool timedOut = world.GameHours >= trip.ExpectedArrive;
        var table = world.Characters;
        var pos = table.Next[slot].Position;

        var originShortages = ComputeTownShortages(world, originTown, originState, trip.Manifest);
        if (!timedOut && trip.Manifest.Count < maxCargo
            && FindSurplusForTrader(world, destTown, destState, trip.ReturnGoods, trip.SkippedBoxes, trip.SkippedRecords, isSupplyRoute: true, targetShortages: originShortages) is { } next)
        {
            if (world.Buildings.Find(next.BoxId) is { Complete: true } boxSite
                && !IsNeverSellBox(boxSite.Id) && !IsArmory(boxSite)
                && world.Machines.Find(next.BoxId)?.Storage is { } boxStock)
            {
                float bd = Vector2.Distance(new(pos.X, pos.Z), new(boxSite.Position.X, boxSite.Position.Z));
                bool sameFloor = MathF.Abs(pos.Y - boxSite.Position.Y) <= 30f;
                bool reached = (bd <= 42f && sameFloor) || (cold.WalkEnd == WalkEnd.Finished && bd <= 70f && sameFloor);
                if (reached)
                {
                    int want = Math.Min(next.Available, maxCargo - trip.Manifest.Count);
                    int moved = ItemMoves.Move(boxStock, next.Item, want, inv, null);
                    if (moved > 0)
                    {
                        world.Machines.Touch();
                        trip.CargoUnits += moved;
                        trip.CarryingReturnCargo = true;
                        for (int i = 0; i < moved; i++) trip.Manifest.Add(next.Item.Record);
                        trip.LoadBox = null;
                        return;
                    }
                    trip.SkippedRecords.Add(next.Item.Record);
                    trip.LoadBox = null;
                    return;
                }
                if (trip.LoadBox != next.BoxId)
                {
                    trip.LoadBox = next.BoxId;
                    trip.BoxTriedFlat = false;
                    trip.BoxWalkDeadline = world.Tick + Math.Max(2400L, (long)(30f * bd));
                    WalkTraderTo(world, slot, cold, boxSite.Position);
                    trip.LastWalkTick = world.Tick;
                    return;
                }
                if (cold.WalkEnd == WalkEnd.Failed && !trip.BoxTriedFlat)
                {
                    trip.BoxTriedFlat = true;
                    MovementSystem.GoTo(world.Characters, slot, new Vector2(boxSite.Position.X, boxSite.Position.Z), (byte)SpeedMode.Walk);
                    trip.LastWalkTick = world.Tick;
                    return;
                }
                if (cold.WalkEnd == WalkEnd.Failed || world.Tick > trip.BoxWalkDeadline)
                {
                    trip.SkippedBoxes.Add(next.BoxId);
                    trip.LoadBox = null;
                    return;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                {
                    WalkTraderTo(world, slot, cold, boxSite.Position);
                    trip.LastWalkTick = world.Tick;
                }
                return;
            }
            trip.SkippedBoxes.Add(next.BoxId);
            return;
        }

        if (trip.CarryingReturnCargo && trip.Manifest.Count > 0)
        {
            destState.Tell(world.GameHours, $"{cold.Name} loaded {trip.Manifest.Count} backhaul item(s) for {originTown.Name}");
            Log($"{destTown.Name}: supply convoy {cold.Name} loaded {trip.Manifest.Count} return item(s) for {originTown.Name}");
        }
        trip.SkippedBoxes.Clear();
        trip.SkippedRecords.Clear();
        trip.UnloadBox = null;
        trip.RelayedAnimals.Clear();
        trip.RelayTrips = 0;
        BeginTraderReturn(world, originTown, slot, cold, trip);
    }

    static float ShopPriceMultiplier(Market? market, Trader? terms, ItemInstance item)
    {
        if (market is null || terms is not { } t) return 1.0f;
        float mult = market.CulturePrice(item.Record, t) * market.MarketFactor(t.Site, item.Record);
        return Math.Clamp(mult, 0.75f, 1.85f);
    }

    TownSite? FindDestinationSite(string destId)
    {
        foreach (var site in _data.Sites)
        {
            string id = !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : site.Town.Id;
            if (id == destId) return site;
        }
        return null;
    }

    /// <summary>
    /// Evaluates every non-hostile NPC shop in <paramref name="trip"/>'s destination town, checking whether its doors are unlocked/open and at
    /// least one shopkeeper is awake, and picks the open shop offering the highest total sell value for the trader's carried cargo.
    /// </summary>
    ((string BuildingId, string ShopName, Vector3 Pos, Trader Terms, long Score)? BestOpen, int TotalShops) EvaluateTownShops(
        World world, TraderTrip trip, CharacterCold cold, TownState state, Vector3 traderPos)
    {
        var site = FindDestinationSite(trip.DestinationId);
        int siteIndex = site?.Index ?? -1;
        var buildingPositions = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        if (site is not null)
        {
            foreach (var b in site.Buildings)
                if (!string.IsNullOrEmpty(b.InstanceId)) buildingPositions[b.InstanceId] = b.Position;
        }

        var market = TraderMarket(world);
        var table = world.Characters;
        int playerFaction = cold.Faction >= 0 ? cold.Faction : world.Player.Faction;
        int totalShops = 0;
        (string BuildingId, string ShopName, Vector3 Pos, Trader Terms, long Score)? best = null;
        float bestDistSq = float.MaxValue;

        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Shop is not { } shop) continue;
            if (squad.Faction < 0 || squad.Faction == playerFaction) continue;
            if (IsLiveEnemy(playerFaction, squad.Faction)) continue;

            string bId = shop.Building ?? squad.HomeBuilding?.InstanceId ?? "";
            bool inTown = (siteIndex >= 0 && shop.Terms.Site == siteIndex)
                || (bId.Length > 0 && buildingPositions.ContainsKey(bId));

            Vector3 shopPos = trip.DestinationPos;
            bool hasPos = false;
            if (bId.Length > 0 && buildingPositions.TryGetValue(bId, out var bp))
            {
                shopPos = bp;
                hasPos = true;
            }
            else if (bId.Length > 0 && world.Buildings.Find(bId) is { } bs)
            {
                shopPos = bs.Position;
                hasPos = true;
                if (!inTown && Vector2.Distance(new(bs.Position.X, bs.Position.Z), new(trip.DestinationPos.X, trip.DestinationPos.Z)) <= 1200f)
                    inTown = true;
            }
            if (!inTown) continue;

            // Locate an awake shopkeeper if the squad's members are loaded.
            bool anyLoaded = false;
            bool anyAwake = false;
            foreach (var m in squad.Members)
            {
                if (!table.TryResolveNext(m, out int ms) || !table.Next[ms].Alive || table.Cold(ms) is not { Medical.Dead: false } mc) continue;
                anyLoaded = true;
                if (!mc.Medical.Incapacitated && !mc.IsImprisoned && table.Next[ms].Task != (byte)CharacterTask.Sleep)
                {
                    anyAwake = true;
                    if (!hasPos) { shopPos = table.Next[ms].Position; hasPos = true; }
                }
            }
            if (!hasPos) continue;

            totalShops++;

            bool doorsClosed = bId.Length > 0 && (world.Fixtures.IsShut(bId) || world.Fixtures.AllDoorsLocked(bId));
            bool open = !doorsClosed && (!anyLoaded || anyAwake);
            if (!open) continue;

            long score = EstimateCargoValueAtShop(market, shop.Terms, cold, trip, state, playerFaction)
                + EstimatePackAnimalCargoValueAtShop(world, market, shop.Terms, state, traderPos, playerFaction, cold.LastingId.Value);
            float d2 = Vector3.DistanceSquared(traderPos, shopPos);
            string shopName = !string.IsNullOrWhiteSpace(squad.Name) ? squad.Name : "shop";
            if (best is null || score > best.Value.Score
                || (score == best.Value.Score && d2 < bestDistSq)
                || (score == best.Value.Score && MathF.Abs(d2 - bestDistSq) < 1f && string.CompareOrdinal(bId, best.Value.BuildingId) < 0))
            {
                best = (bId, shopName, shopPos, shop.Terms, score);
                bestDistSq = d2;
            }
        }

        return (best, totalShops);
    }

    long EstimateCargoValueAtShop(Market market, Trader terms, CharacterCold cold, TraderTrip trip, TownState state, int playerFaction)
    {
        if (cold.Inventory is not { } inv) return 0;
        long total = 0;
        var manifestCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string rec in trip.Manifest) manifestCounts[rec] = manifestCounts.GetValueOrDefault(rec) + 1;

        void ScoreContainer(Inventory container, bool mainOnly, bool checkExtra)
        {
            Goods bagAllowed = state.TraderGoods & ~(Goods.Weapons | Goods.Armour);
            int keepFood = 2;
            int keepKit = 1;
            foreach (var item in container.Items)
            {
                if (mainOnly && item.Section != "main") continue;
                int qty = 0;
                if (manifestCounts.TryGetValue(item.Record, out int need) && need > 0)
                {
                    int mQty = Math.Min(need, item.Quantity);
                    manifestCounts[item.Record] = need - mQty;
                    qty += mQty;
                }
                int rem = item.Quantity - qty;
                if (rem > 0 && checkExtra && bagAllowed != Goods.None && PriceOf(item) >= TraderMinUnitValue && (KindOf(item) & bagAllowed) != 0)
                {
                    int extra = rem;
                    if (KindOf(item) == Goods.Food && keepFood > 0)
                    {
                        int save = Math.Min(keepFood, extra);
                        keepFood -= save;
                        extra -= save;
                    }
                    if (IsFirstAidKit(item) && keepKit > 0)
                    {
                        int save = Math.Min(keepKit, extra);
                        keepKit -= save;
                        extra -= save;
                    }
                    qty += extra;
                }
                if (qty <= 0) continue;
                long marketStack = market.StackPrice(item, sell: true, terms, playerFaction);
                long scaled = (long)Math.Round(PriceOf(item) * qty * ShopPriceMultiplier(market, terms, item));
                total += Math.Max(marketStack, scaled);
            }
        }

        if (inv.Backpack?.Contents is { } bag) ScoreContainer(bag, mainOnly: false, checkExtra: true);
        ScoreContainer(inv, mainOnly: true, checkExtra: false);
        return total;
    }

    /// <summary>
    /// Finds the nearest open bar (<c>Designation == 3</c>, unlocked and not shut) in the destination town so a trader arriving at night can wait
    /// inside until shops open.
    /// </summary>
    (string BuildingId, Vector3 Pos)? FindOpenTownBar(World world, string destId, Vector3 destPos, Vector3 traderPos)
    {
        const int DesignationBar = 3;
        var site = FindDestinationSite(destId);
        (string BuildingId, Vector3 Pos)? best = null;
        float bestD2 = float.MaxValue;

        if (site is not null)
        {
            foreach (var b in site.Buildings)
            {
                string id = b.InstanceId;
                if (string.IsNullOrEmpty(id)) continue;
                if (world.Fixtures.RecordOf(id)?.Designation != DesignationBar) continue;
                if (world.Fixtures.IsShut(id) || world.Fixtures.AllDoorsLocked(id)) continue;
                float d2 = Vector3.DistanceSquared(traderPos, b.Position);
                if (best is null || d2 < bestD2 || (MathF.Abs(d2 - bestD2) < 1f && string.CompareOrdinal(id, best.Value.BuildingId) < 0))
                {
                    best = (id, b.Position);
                    bestD2 = d2;
                }
            }
        }
        return best;
    }

    static void WalkTraderTo(World world, int slot, CharacterCold cold, Vector3 target)
    {
        int jobIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)TraderRow);
        if (jobIdx < 0) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)TraderRow, TaskSource.Job)
        {
            Job = jobIdx,
            Point = target,
            Mode = (byte)SpeedMode.Walk,
        });
    }

    static void BeginTraderReturn(World world, PlayerTown town, int slot, CharacterCold cold, TraderTrip trip)
    {
        var home = Centre(town);
        var pos = world.Characters.Next[slot].Position;
        float returnDist = Vector2.Distance(new Vector2(pos.X, pos.Z), home);
        double returnHours = Math.Clamp(returnDist / 60.0, 36.0, 144.0);
        trip.Stage = TraderStage.Returning;
        trip.ExpectedArrive = world.GameHours + returnHours;
        trip.PathRetries = 0;
        trip.TargetShopBuilding = null;
        trip.WaitBarBuilding = null;
        trip.PackCatchUpUntil = 0;
        trip.RelayAnimalId = 0;
        trip.RelayedAnimals.Clear();
        trip.RelayTrips = 0;
        trip.SkippedBoxes.Clear();
        trip.SkippedRecords.Clear();
        trip.UnloadBox = null;
        trip.LoadAnimalId = 0;
        trip.LoadAnimalHandingOff = false;
        trip.AnimalLoadBatch.Clear();
        var homePoint = new Vector3(home.X, town.Position.Y, home.Y);
        WalkTraderTo(world, slot, cold, homePoint);
        trip.LastWalkTick = world.Tick;
    }

    void CompleteTradeAtDestination(World world, PlayerTown town, TownState state, int slot, CharacterCold cold, TraderTrip trip, Trader? shopTerms, string? shopName)
    {
        var home = Centre(town);
        float returnDist = Vector2.Distance(new Vector2(trip.DestinationPos.X, trip.DestinationPos.Z), home);

        if (IsTradeDestinationHostile(world, trip.DestinationId, town.Owner))
        {
            state.Tell(world.GameHours, $"{cold.Name} turned back from {trip.DestinationName}: faction is hostile");
            Log($"{town.Name}: trader {cold.Name} aborted at {trip.DestinationName} (hostile)");
            BeginTraderReturn(world, town, slot, cold, trip);
            return;
        }

        var market = shopTerms is not null ? TraderMarket(world) : null;
        // Deterministic regional distance bonus: +5% to +20% for longer routes.
        float bonusFactor = 1.0f + Math.Clamp(returnDist / 40000f, 0.05f, 0.20f);
        long proceeds = 0;
        int soldUnits = 0;
        var soldItems = shopTerms is not null ? new List<(string Record, string Name, byte GradeBucket, int Qty, long Cats)>() : null;
        if (cold.Inventory is { } inv)
        {
            if (trip.Manifest.Count > 0)
            {
                // Sell manifest goods from both worn backpack and main grid so backpack overflow is never left behind.
                var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (string rec in trip.Manifest) wanted[rec] = wanted.GetValueOrDefault(rec) + 1;

                if (inv.Backpack?.Contents is { } bag)
                    SellFromInventory(world, state.Key, trip.DestinationId, bag, mainOnly: false, wanted, bonusFactor, ref proceeds, ref soldUnits, market, shopTerms, soldItems);
                SellFromInventory(world, state.Key, trip.DestinationId, inv, mainOnly: true, wanted, bonusFactor, ref proceeds, ref soldUnits, market, shopTerms, soldItems);
            }

            // Also sell any extra player-packed trade goods in the trader's backpack matching TraderGoods (excluding personal weapons/armour,
            // 1 first-aid kit, 1 splint kit, 1 robot repair kit, equipped crossbow ammo, and at least 100 nutrition / 2 food items).
            Goods bagAllowed = state.TraderGoods & ~(Goods.Weapons | Goods.Armour);
            if (bagAllowed != Goods.None && inv.Backpack?.Contents is { } extraBag)
            {
                var ammo = EquippedCrossbowAmmo(inv);
                int keepFoodItems = 2;
                float keepFoodNutr = 100f;
                int keepMed = 0, keepSplint = 0, keepRobot = 0;
                foreach (var mainItem in inv.Items)
                {
                    if (mainItem.Section != Carried || mainItem.Quantity <= 0) continue;
                    if (mainItem.IsFood && mainItem.Charges > 0f)
                    {
                        keepFoodItems = Math.Max(0, keepFoodItems - mainItem.Quantity);
                        keepFoodNutr = MathF.Max(0f, keepFoodNutr - mainItem.Charges * mainItem.Quantity);
                    }
                    else if (IsFirstAidKit(mainItem)) keepMed = 1;
                    else if (mainItem.ItemFunction == ItemInfo.SplintKitFunction && mainItem.Charges > 0f) keepSplint = 1;
                    else if (IsRobotRepairKit(mainItem)) keepRobot = 1;
                }
                int needMed = keepMed == 0 ? 1 : 0;
                int needSplint = keepSplint == 0 ? 1 : 0;
                int needRobot = keepRobot == 0 ? 1 : 0;
                for (int i = extraBag.Items.Count - 1; i >= 0; i--)
                {
                    var item = extraBag.Items[i];
                    if (PriceOf(item) < TraderMinUnitValue) continue;
                    if ((KindOf(item) & bagAllowed) == 0) continue;
                    if (ammo is not null && ammo.Contains(item.Record)) continue;
                    int sell = item.Quantity;
                    if (IsFirstAidKit(item) && needMed > 0) { int save = Math.Min(needMed, sell); needMed -= save; sell -= save; }
                    else if (item.ItemFunction == ItemInfo.SplintKitFunction && item.Charges > 0f && needSplint > 0) { int save = Math.Min(needSplint, sell); needSplint -= save; sell -= save; }
                    else if (IsRobotRepairKit(item) && needRobot > 0) { int save = Math.Min(needRobot, sell); needRobot -= save; sell -= save; }
                    else if (KindOf(item) == Goods.Food && (keepFoodItems > 0 || keepFoodNutr > 0f))
                    {
                        float per = MathF.Max(item.Charges, 1f);
                        int byNutr = keepFoodNutr > 0f ? (int)MathF.Ceiling(keepFoodNutr / per) : 0;
                        int save = Math.Min(sell, Math.Max(keepFoodItems, byNutr));
                        keepFoodItems = Math.Max(0, keepFoodItems - save);
                        keepFoodNutr = MathF.Max(0f, keepFoodNutr - save * per);
                        sell -= save;
                    }
                    if (sell <= 0) continue;
                    float shopMult = ShopPriceMultiplier(market, shopTerms, item);
                    long baseEarned = (long)Math.Round(PriceOf(item) * sell * bonusFactor * shopMult);
                    long earned = AskCaravanSale(world, state.Key, trip.DestinationId, item.Record, sell, baseEarned);
                    proceeds += earned;
                    soldUnits += sell;
                    soldItems?.Add((item.Record, item.Name, GearGradeBucket(item), sell, earned));
                    if (sell >= item.Quantity) extraBag.Items.RemoveAt(i);
                    else item.Quantity -= sell;
                }
            }
        }

        trip.Manifest.Clear();
        trip.CargoUnits = 0;

        string where = !string.IsNullOrWhiteSpace(shopName) ? $"{shopName} in {trip.DestinationName}" : trip.DestinationName;
        if (soldItems is { Count: > 0 })
        {
            int saleDay = TownState.DayOf(world.GameHours);
            float saleHour = (float)(world.GameHours - Math.Floor(world.GameHours / 24.0) * 24.0);
            int cvNum = CaravanLedBy(cold.LastingId.IsNone ? 0 : cold.LastingId.Value)?.Number ?? 0;
            string sName = !string.IsNullOrWhiteSpace(shopName) ? shopName : "Shop";
            foreach (var entry in soldItems)
                state.RecordTraderSale(new TownState.TraderSaleEntry(
                    entry.Record, entry.Name, entry.Qty, entry.GradeBucket, entry.Cats,
                    cold.Name, cvNum, sName, trip.DestinationName, saleDay, saleHour));
        }
        if (proceeds > 0 || soldUnits > 0)
        {
            ulong tLid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
            if (tLid != 0)
            {
                if (FiefdomApi.DecisionHooks.Length > 0) proceeds = DecideCaravanProceeds(world, state.Key, tLid, proceeds);
                if (CrimeActive && !IsCityProperty(town) && proceeds >= 10 && CanLogCrime(tLid, CrimeKind.Skimming, world.GameHours)
                    && world.Squads.Find(cold.SquadId) is { OwnPurse: true } tsq)
                {
                    int risk = FiefdomApi.HasBehaviorProviders ? ExternalBehaviorOf(world, tLid, state.Key).CrimeRiskPercent : 100;
                    int chance = ScaledCrimeChance(AskCrimeChance(world, tLid, state.Key, CrimeKind.Skimming), risk);
                    ulong roll = Rng.Hash(world.Seed, tLid, RollPurpose, (ulong)world.Tick + 0x5C1AUL);
                    if (chance > 0 && Rng.Int(roll, 1000) < chance)
                    {
                        long skim = proceeds / 10;
                        proceeds -= skim;
                        tsq.Money += skim;
                        _lastCrimeAt[tLid] = world.GameHours;
                        ReportOrHideCrime(world, town, state, tLid, cold.Name, world.Characters.Next[slot].Position, CrimeKind.Skimming, skim);
                    }
                }
            }
            if (proceeds > 0)
            {
                AddTownMoney(world, state.Key, proceeds);
                RecordTraderProfit(state.Key, proceeds);
                trip.TripProceeds += proceeds;
            }
            trip.TripSoldUnits += soldUnits;
            trip.LastShopWhere = where;
            Log($"{town.Name}: trader {cold.Name} sold batch of {soldUnits} units at {where} for {proceeds} cats");
        }

        // If a nearby pack animal still holds cargo (or a slower pack animal is catching up within 2500u), stay in Shopping to relay the next batch.
        var traderPos = world.Characters.Next[slot].Position;
        if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithCargo(world, state.Key, cold.LastingId.Value, traderPos, state.TraderGoods, trip.RelayedAnimals) is { } relayAnimal)
        {
            trip.Stage = TraderStage.Shopping;
            trip.PackCatchUpUntil = 0;
            trip.RelayAnimalId = relayAnimal.Id;
            trip.RelayDeadlineTick = world.Tick + 2700;
            trip.TargetShopBuilding = null;
            trip.PathRetries = 0;
            trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 4.0);
            WalkTraderTo(world, slot, cold, relayAnimal.Pos);
            trip.LastWalkTick = world.Tick;
            _dirty = true;
            return;
        }
        if (trip.RelayTrips < 12 && FindNearbyPackAnimalWithCargo(world, state.Key, cold.LastingId.Value, traderPos, state.TraderGoods, trip.RelayedAnimals, 2500f) is not null)
        {
            trip.Stage = TraderStage.Shopping;
            trip.PackCatchUpUntil = world.GameHours + 1.5;
            trip.TargetShopBuilding = null;
            trip.ExpectedArrive = Math.Max(trip.ExpectedArrive, world.GameHours + 4.0);
            _dirty = true;
            return;
        }

        if (trip.TripProceeds > 0 || trip.TripSoldUnits > 0)
            AnnounceTripProceeds(world, town, state, cold, trip);
        else
            state.Tell(world.GameHours, $"{cold.Name} arrived in {trip.DestinationName} with nothing left to sell");

        BeginTraderReturn(world, town, slot, cold, trip);
        _dirty = true;
    }

    void AnnounceTripProceeds(World world, PlayerTown town, TownState state, CharacterCold cold, TraderTrip trip)
    {
        if (trip.TripProceeds <= 0 && trip.TripSoldUnits <= 0) return;
        string where = !string.IsNullOrWhiteSpace(trip.LastShopWhere) ? trip.LastShopWhere : trip.DestinationName;
        state.Tell(world.GameHours, $"{cold.Name} sold {trip.TripSoldUnits} goods at {where} for {trip.TripProceeds} cats");
        Log($"{town.Name}: trader {cold.Name} finished selling {trip.TripSoldUnits} total units at {where} for {trip.TripProceeds} cats");
        trip.TripProceeds = 0;
        trip.TripSoldUnits = 0;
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
