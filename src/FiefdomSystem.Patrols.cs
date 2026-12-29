using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Picks the town a Road patrol walks the road to (an empty id: no road, so the patrol stays home).
/// </summary>
public sealed record SetPatrolRoad(int Town, int Number, string Road) : SettlerCommand, IPausedCommand;

/// <summary>
/// Puts a Road guard into one of the town's Road patrols by hand (pinned there), or with <paramref name="Number"/> 0 keeps them out of every patrol.
/// </summary>
public sealed record SetRoadGuardPatrol(int Town, CharacterId Guard, int Number) : SettlerCommand, IPausedCommand;

/// <summary>
/// Splits a town's Road guards evenly over its Road patrols at home, clearing every by-hand placement first.
/// </summary>
public sealed record ArrangePatrols(int Town) : SettlerCommand, IPausedCommand;

/// <summary>
/// The town's policy on raids: whether its Road patrols out on the road come home to help defend it.
/// </summary>
public sealed record SetPatrolsDefend(int Town, bool On) : SettlerCommand, IPausedCommand;

/// <summary>
/// Where a Road patrol is: resting at home, walking out to the far town, resting there, walking home, or running home to defend the town.
/// Saved as a byte: never renumber.
/// </summary>
public enum PatrolStage : byte { Home, Outbound, Resting, Returning, Defending }

/// <summary>
/// One of a town's Road patrols: its Patrol leader, its Road guards, the town at the far end of its road, and where on the road it is. Saved from
/// format 27.
/// </summary>
public sealed class Patrol : TownGroup
{
    /// <summary>
    /// The site id of the town at the far end of the road; empty while none is picked (the patrol stays home).
    /// </summary>
    public string Road { get; set; } = "";

    public PatrolStage Stage { get; set; }

    /// <summary>
    /// Where the patrol picks up again once a defence is over: the stage it left for it.
    /// </summary>
    public PatrolStage Resume { get; set; }

    /// <summary>
    /// The game hour the walk under way began, or NaN once something broke it off (a defence), so it is not measured.
    /// </summary>
    public double LegStarted { get; set; } = double.NaN;

    /// <summary>
    /// How many game hours the last whole walk along the road took (0 before the first): a patrol starts another walk in the same shift only
    /// when the shift has that long left, so a short road is walked back and forth all shift and a long one once a shift.
    /// </summary>
    public double LastLeg { get; set; }

    /// <summary>
    /// The shift the last walk began in (<see cref="FiefdomSystem.PatrolShiftAt"/>), so a patrol always walks at least once each shift.
    /// </summary>
    public long LegShift { get; set; } = long.MinValue;

    /// <summary>
    /// The game hour by which the walk under way gives up (the far town was not reached, or home was not).
    /// </summary>
    public double Deadline { get; set; }

    // Not saved: walking bookkeeping, rebuilt on the road.
    public long LastWalkTick;
    public int PathRetries;
    public string? RestAt;
    public Vector3 RestPos;
    public Vector3 WalkTarget;

    /// <summary>
    /// The tick the news last said the leader stays with the patrol's downed on the road, so it says so once a stay, not again as a carry
    /// begins (not saved).
    /// </summary>
    public long StayToldTick = -1_000_000;

    /// <summary>
    /// Why a patrol at home is not going out, for the Work tab (not saved).
    /// </summary>
    public string Waiting = "";

    public override string Label => $"Road patrol {Number}";

    public override string LeaderWord => "road patrol leader";

    /// <summary>
    /// Nobody in it and not waiting for a new leader (a patrol whose leader died keeps its road for the next one, guards or none).
    /// </summary>
    public bool Empty => Leader == 0 && Members.Count == 0 && !WaitsForLeader;
}

public sealed partial class FiefdomSystem
{
    #region Road patrols

    /// <summary>
    /// Fiefdom's claimed job row for Patrol leaders walking their road. Permanent: never renumber.
    /// </summary>
    public const int PatrolRow = 7320;

    public const string PatrolLeaderLine = "patrol-leaders|";
    public const string RoadGuardLine = "road-guards|";
    public const string PatrolLeaderTitleKey = "patrol-leader";
    public const string RoadGuardTitleKey = "road-guard";

    /// <summary>
    /// How close to the far town's centre a patrol counts as there.
    /// </summary>
    const float PatrolArriveRadius = 700f;

    /// <summary>
    /// How long the town must be quiet before patrols that came home to defend it go back to their road: the raid muster's own stand-down.
    /// </summary>
    const long DefenceQuietTicks = 900;

    /// <summary>
    /// Minimum road-patrol provisions each member carries before heading out: food nutrition (organic members), bandage charges, splint kit
    /// charges, and robot repair charges (when a robot is in the patrol).
    /// </summary>
    const float PatrolMinFoodNutrition = 100f;
    const float PatrolMinBandageCharges = 50f;
    const float PatrolMinSplintCharges = 30f;
    const float PatrolMinRepairCharges = 50f;

    /// <summary>
    /// Last game day a town was warned about a patrol setting out short on provisions, by town key (not saved).
    /// </summary>
    readonly Dictionary<string, int> _patrolSupplyWarnDay = new(StringComparer.Ordinal);

    /// <summary>
    /// The Patrol leaders, by lasting id, with their town's key (saved from format 27).
    /// </summary>
    readonly SortedDictionary<ulong, string> _patrolLeaders = [];

    /// <summary>
    /// The Road guards, by lasting id, with their town's key (saved from format 27).
    /// </summary>
    readonly SortedDictionary<ulong, string> _roadGuards = [];

    /// <summary>
    /// Every town's Road patrols, in order of town and number (saved from format 27).
    /// </summary>
    readonly List<Patrol> _patrols = [];

    /// <summary>
    /// Road guards kept out of every patrol by hand (saved from format 27).
    /// </summary>
    readonly SortedSet<ulong> _benchedRoadGuards = [];

    /// <summary>
    /// Towns whose Road patrols stay on their road during a raid (the policy is on by default, so a town is listed only when switched off).
    /// Saved from format 27.
    /// </summary>
    readonly SortedSet<string> _patrolsStayOut = new(StringComparer.Ordinal);

    /// <summary>
    /// The last tick a threat was seen at each town, by key (not saved: a raid under way when a game is loaded is seen again within two seconds).
    /// </summary>
    readonly Dictionary<string, long> _threatSeen = new(StringComparer.Ordinal);

    /// <summary>
    /// Set by a load: the first step counts a threat as just seen at every town with a patrol coming home to defend it, so the defence holds until
    /// the town has been watched again rather than standing down at once (not saved).
    /// </summary>
    bool _seedThreats;

    /// <summary>
    /// Each Road patrol's road squad found this step, by patrol (reused each second).
    /// </summary>
    readonly Dictionary<Patrol, int> _patrolSquads = [];

    /// <summary>
    /// How many Patrol leaders a town may have: one to start, plus one for every ten residents.
    /// </summary>
    int PatrolLeaderPlaces(string key) => Math.Max(1, ResidentsOf(key) / 10 + 1);

    /// <summary>
    /// Effective road-patrol-leader capacity after applying any player-set <see cref="SetLinePlaces"/> cap.
    /// </summary>
    int EffectivePatrolLeaderPlaces(string key) =>
        PlacesLimit(key, PatrolLeaderLine + key) is { } lim ? Math.Clamp(lim, 0, PatrolLeaderPlaces(key)) : PatrolLeaderPlaces(key);

    /// <summary>
    /// Total road patrol guard cap after applying any player-set <see cref="SetLinePlaces"/> cap clamped to <c>TownState.Cap</c>.
    /// </summary>
    int EffectiveRoadGuardPlaces(string key) =>
        PlacesLimit(key, RoadGuardLine + key) is { } lim
            ? Math.Clamp(lim, 0, Math.Max(0, TownOf(key).Cap))
            : int.MaxValue;

    /// <summary>
    /// A patrol is on duty: it has a leader and is anywhere but resting at home.
    /// </summary>
    bool OnDuty(Patrol p) => p.Leader != 0 && p.Stage != PatrolStage.Home;

    Patrol? FindPatrol(string key, int number)
    {
        foreach (var p in _patrols) if (p.Town == key && p.Number == number) return p;
        return null;
    }

    Patrol? PatrolLedBy(ulong leader)
    {
        if (leader == 0) return null;
        foreach (var p in _patrols) if (p.Leader == leader) return p;
        return null;
    }

    Patrol? PatrolOfGuard(ulong guard)
    {
        foreach (var p in _patrols) if (p.Members.Contains(guard)) return p;
        return null;
    }

    void SortPatrols() => _patrols.Sort((a, b) =>
    {
        int t = string.CompareOrdinal(a.Town, b.Town);
        return t != 0 ? t : a.Number.CompareTo(b.Number);
    });

    /// <summary>
    /// Whether a town's Road patrols come home to defend it (the town policy, on unless switched off).
    /// </summary>
    bool PatrolsDefend(string key) => !_patrolsStayOut.Contains(key);

    /// <summary>
    /// Whether a threat was seen at the town within the time a muster takes to stand down.
    /// </summary>
    bool Threatened(World world, string key) => _threatSeen.TryGetValue(key, out long t) && world.Tick - t < DefenceQuietTicks;

    /// <summary>
    /// Whether any Road patrol of the town is out on its road (so the town watches for threats even with no guard captain).
    /// </summary>
    bool PatrolsOut(string key)
    {
        foreach (var p in _patrols) if (p.Town == key && OnDuty(p)) return true;
        return false;
    }

    /// <summary>
    /// The hours the town's Road patrols keep: the Patrol leaders line's hours, day hours unless set.
    /// </summary>
    Hours PatrolHours(string key) => HoursOf(key, PatrolLeaderLine + key, Hours.Day);

    /// <summary>
    /// The shift a patrol keeping <paramref name="hours"/> is in at game hour <paramref name="now"/>: whether it is on, a number for that shift
    /// (so the first walk of each shift is known), and the hours it has left. Two shifts works all day in two twelve-hour shifts; day and night
    /// is one shift of a whole day.
    /// </summary>
    public static (bool On, long Number, double Left) PatrolShiftAt(Hours hours, double now)
    {
        double h = now - DayShiftStarts;
        double day = Math.Floor(h / 24);
        double inDay = h - day * 24;
        long d = (long)day * 2;
        return hours switch
        {
            Hours.Day => (inDay < 12, d, 12 - inDay),
            Hours.Night => (inDay >= 12, d + 1, 24 - inDay),
            Hours.TwoShifts => (true, inDay < 12 ? d : d + 1, inDay < 12 ? 12 - inDay : 24 - inDay),
            _ => (true, d, 24 - inDay),
        };
    }

    /// <summary>
    /// Whether a patrol on shift may start another walk: always its first of the shift, after that only when the shift has as long left as the
    /// last whole walk took.
    /// </summary>
    static bool MayWalk(Patrol p, (bool On, long Number, double Left) shift) =>
        shift.On && (p.LegShift != shift.Number || p.LastLeg <= 0 || shift.Left >= p.LastLeg);

    /// <summary>
    /// Whether a Road guard may go out: paid up and not off to eat.
    /// </summary>
    bool RoadGuardFit(ulong id, CharacterCold cold) =>
        !(_pay.TryGetValue(id, out var pay) && (pay.Unpaid > 0 || pay.Eating)) && !cold.InCombat;

    /// <summary>
    /// Where a patrol stands now, for the Work tab.
    /// </summary>
    string PatrolStageText(Patrol p, string roadName) => p.Stage switch
    {
        PatrolStage.Outbound => $"out to {roadName}",
        PatrolStage.Resting => $"resting in {roadName}",
        PatrolStage.Returning => $"walking home from {roadName}",
        PatrolStage.Defending => "coming home to defend the town",
        _ => p.Road.Length == 0 ? "no road picked" : p.Waiting.Length > 0 ? p.Waiting : "at home",
    };

    /// <summary>
    /// The name and centre of the town at the far end of a patrol's road, or null when none is picked or it is gone.
    /// </summary>
    (string Name, Vector3 Pos)? RoadEnd(World world, Patrol p)
    {
        if (p.Road.Length == 0) return null;
        if (IsPlayerTownDestination(p.Road, out string destKey))
        {
            if (destKey == p.Town || FindTown(world, p.Town) is not { } originTown) return null;
            if (FindTown(world, destKey) is not { } destTown || destTown.Owner != originTown.Owner) return null;
            return (destTown.Name, TownAnchorPos(world, destTown));
        }
        if (FindDestinationSite(p.Road) is not { } site) return null;
        return (site.Town.Name, site.Position);
    }

    (string BuildingId, Vector3 Pos)? FindPatrolRestSpot(World world, Patrol p, Vector3 destPos, Vector3 leaderPos, WalkEnd leaderWalkEnd)
    {
        if (IsPlayerTownDestination(p.Road, out string restDestKey) && FindTown(world, restDestKey) is { } restTown)
        {
            (string BuildingId, Vector3 Pos)? best = null;
            float bestD2 = float.MaxValue;
            void ConsiderSite(BuildSite site)
            {
                if (site.Ruined || site.Destroyed) return;
                var rules = _rules.GetValueOrDefault(site.Id);
                if ((rules & (BuildingRule.Guards | BuildingRule.Guests)) == 0) return;
                if (world.Fixtures.IsShut(site.Id) || world.Fixtures.AllDoorsLocked(site.Id)) return;
                float d2 = Vector3.DistanceSquared(leaderPos, site.Position);
                if (best is null || d2 < bestD2 || (MathF.Abs(d2 - bestD2) < 1f && string.CompareOrdinal(site.Id, best.Value.BuildingId) < 0))
                {
                    best = (site.Id, site.Position);
                    bestD2 = d2;
                }
            }

            if (IsCityProperty(restTown))
            {
                var rt = EnsureCityPropertyRuntime(world);
                for (int i = 0; i < rt.OwnedHosts.Count; i++)
                {
                    var h = rt.OwnedHosts[i];
                    if (h.TownNumber != restTown.Number) continue;
                    if (FindSiteOrShell(world, h.HostKey) is { } hostSite) ConsiderSite(hostSite);
                }
            }
            else
            {
                foreach (var site in GetWorldIndex(world).ForTown(restTown.Number).CompleteSites)
                    ConsiderSite(site);
            }

            if (best is not null) return best;
            if (leaderWalkEnd == WalkEnd.Finished && Vector2.Distance(new Vector2(leaderPos.X, leaderPos.Z), new Vector2(destPos.X, destPos.Z)) > 95f)
                return ("", leaderPos);
            return ("", destPos);
        }
        return FindOpenTownBar(world, p.Road, destPos, leaderPos);
    }

    /// <summary>
    /// Gives a new Patrol leader a patrol to lead: the lowest-numbered patrol of the town waiting for a leader, else a new one.
    /// </summary>
    void SeatPatrolLeader(World world, string key, ulong id, bool tell = true)
    {
        if (PatrolLedBy(id) is not null) return;
        Patrol? seat = null;
        foreach (var p in _patrols)
            if (p.Town == key && p.Leader == 0) { seat = p; break; }
        if (seat is null)
        {
            int number = 1;
            while (FindPatrol(key, number) is not null) number++;
            seat = new Patrol { Town = key, Number = number };
            _patrols.Add(seat);
            SortPatrols();
        }
        seat.Leader = id;
        seat.WaitsForLeader = false;
        seat.Stage = PatrolStage.Home;
        string name = _residents.TryGetValue(id, out var r) ? r.Name : "A road patrol leader";
        if (tell)
            TownOf(key).Tell(world.GameHours, seat.Road.Length == 0, $"{name} leads Road patrol {seat.Number}; pick its road on the Work tab (Road patrol leaders)", $"{name} leads Road patrol {seat.Number}");
        Log($"{FindTown(world, key)?.Name ?? key}: {name} leads road patrol {seat.Number}");
        _dirty = true;
    }

    /// <summary>
    /// A Patrol leader leaves their patrol: it keeps its road and its guards and waits for a new leader, and when it was out its guards walk home
    /// (the news says so). A patrol left with nobody is removed.
    /// </summary>
    void UnseatPatrolLeader(World world, ulong id)
    {
        if (PatrolLedBy(id) is not { } p) return;
        if (p.Stage != PatrolStage.Home) PatrolNews(world, p, $"Road patrol {p.Number} lost its leader on the road and heads home");
        p.Leader = 0;
        p.Stage = PatrolStage.Home;
        p.LegStarted = double.NaN;
        if (p.Empty) _patrols.Remove(p);
        _dirty = true;
    }

    /// <summary>
    /// Takes a resident off the Patrol leaders, removing their job and their uniform.
    /// </summary>
    void StopPatrolLeader(World world, ulong id)
    {
        if (!_patrolLeaders.Remove(id, out string? key)) return;
        UnseatPatrolLeader(world, id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
        {
            HandInJobUniform(world, cold, key, PatrolLeaderTitleKey);
            DropPatrolJob(world, slot, cold);
        }
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a road patrol leader");
        _dirty = true;
    }

    /// <summary>
    /// Takes a resident off the Road guards: out of their patrol, off the bench, their escort jobs and uniform gone.
    /// </summary>
    void StopRoadGuard(World world, ulong id)
    {
        if (!_roadGuards.Remove(id, out string? key)) return;
        _benchedRoadGuards.Remove(id);
        if (PatrolOfGuard(id) is { } p)
        {
            p.Members.Remove(id);
            p.Pinned.Remove(id);
            if (p.Empty) _patrols.Remove(p);
        }
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            HandInJobUniform(world, cold, key, RoadGuardTitleKey);
        ClearCaravanBodyguardJob(world, id);
        if (_residents.TryGetValue(id, out var r)) TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a road patrol guard");
        _dirty = true;
    }

    void DropPatrolJob(World world, int slot, CharacterCold cold)
    {
        DropRow(world, slot, cold, PatrolRow);
    }

    /// <summary>
    /// Applies a Road patrol command or a Patrol leader or Road guard line change; false when it is not one.
    /// </summary>
    bool ApplyPatrols(World world, SettlerCommand command)
    {
        switch (command)
        {
            case AddWorker add when add.Line.StartsWith(PatrolLeaderLine, StringComparison.Ordinal):
            {
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || _patrolLeaders.ContainsKey(id) || (add.Character.IsNone && IsGuard(id))
                    || !EligibleForLine(world, key, add.Line, id)
                    || _patrolLeaders.Count(t => t.Value == key) >= EffectivePatrolLeaderPlaces(key)) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: true, isMerchant: false, automatic: false, out string? plWhy))
                {
                    if (plWhy is not null) PostFactionMessage(world, town.Owner, plWhy);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, town, id)) return true;
                ClearOtherRoles(world, id);
                _patrolLeaders[id] = key;
                SeatPatrolLeader(world, key, id);
                ProtectFromDitchNow(world, id);
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a road patrol leader");
                Log($"{town.Name}: {_residents[id].Name} is a patrol leader");
                _dirty = true;
                return true;
            }
            case RemoveWorker remove when remove.Line.StartsWith(PatrolLeaderLine, StringComparison.Ordinal):
            {
                if (world.Buildings.FindTown(remove.Town) is not { } town || KeyOf(town) is not { } key) return true;
                ulong last = _patrolLeaders.Where(t => t.Value == key).Select(t => t.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopPatrolLeader(world, last);
                return true;
            }
            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var lid and not 0 && _patrolLeaders.ContainsKey(lid):
                StopPatrolLeader(world, lid);
                return true;

            case AddWorker add when add.Line.StartsWith(RoadGuardLine, StringComparison.Ordinal):
            {
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                if (_roadGuards.Count(g => g.Value == key) >= EffectiveRoadGuardPlaces(key)) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || _roadGuards.ContainsKey(id) || (add.Character.IsNone && IsGuard(id))
                    || !EligibleForLine(world, key, add.Line, id)) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: true, isMerchant: false, automatic: false, out string? rgWhy))
                {
                    if (rgWhy is not null) PostFactionMessage(world, town.Owner, rgWhy);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, town, id)) return true;
                ClearOtherRoles(world, id);
                _roadGuards[id] = key;
                TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} is now a road patrol guard");
                Log($"{town.Name}: {_residents[id].Name} is a road guard");
                _dirty = true;
                return true;
            }
            case RemoveWorker remove when remove.Line.StartsWith(RoadGuardLine, StringComparison.Ordinal):
            {
                if (world.Buildings.FindTown(remove.Town) is not { } town || KeyOf(town) is not { } key) return true;
                ulong last = _roadGuards.Where(g => g.Value == key).Select(g => g.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopRoadGuard(world, last);
                return true;
            }
            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var gid and not 0 && _roadGuards.ContainsKey(gid):
                StopRoadGuard(world, gid);
                return true;

            case SetPatrolRoad set:
            {
                if (world.Buildings.FindTown(set.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                if (FindPatrol(key, set.Number) is not { } p) return true;
                string road = (set.Road ?? "").Trim();
                if (road.Length > 0)
                {
                    if (IsPlayerTownDestination(road, out string destKey))
                    {
                        if (destKey == key || FindTown(world, destKey) is not { } destTown || destTown.Owner != town.Owner) return true;
                    }
                    else if (!FriendlyTradeTowns(world, town).Any(t => t.Id == road))
                    {
                        return true;
                    }
                }
                if (road == p.Road) return true;
                p.Road = road;
                p.LastLeg = 0;
                p.LegShift = long.MinValue;
                // A patrol out on the old road walks home; it goes out on the new one from there.
                if (p.Stage is PatrolStage.Outbound or PatrolStage.Resting) BeginPatrolLeg(world, p, PatrolStage.Returning, measured: false);
                string name = RoadEnd(world, p)?.Name ?? "";
                TownOf(key).Tell(world.GameHours, road.Length == 0, $"Road patrol {p.Number} has no road now and stays home", $"Road patrol {p.Number} now patrols the road to {name}");
                Log($"{town.Name}: road patrol {p.Number} road set to {(road.Length == 0 ? "none" : name)}");
                _dirty = true;
                return true;
            }
            case SetRoadGuardPatrol set:
            {
                if (world.Buildings.FindTown(set.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = ResidentLasting(world, set.Guard);
                if (id == 0 || !_roadGuards.TryGetValue(id, out var guardTown) || guardTown != key) return true;
                var from = PatrolOfGuard(id);
                var to = set.Number == 0 ? null : FindPatrol(key, set.Number);
                if (set.Number != 0 && to is null) return true;
                string name = _residents[id].Name;
                if ((from is not null && PatrolAway(world, from, town)) || (to is not null && PatrolAway(world, to, town)))
                {
                    PostFactionMessage(world, town.Owner, $"{name} cannot change patrols while a patrol they would leave or join is out on the road.");
                    return true;
                }
                if (from is not null)
                {
                    from.Members.Remove(id);
                    from.Pinned.Remove(id);
                }
                if (to is null)
                {
                    _benchedRoadGuards.Add(id);
                    TownOf(key).Tell(world.GameHours, $"{name} is kept out of the road patrols");
                }
                else
                {
                    _benchedRoadGuards.Remove(id);
                    to.Members.Add(id);
                    to.Pinned.Add(id);
                    TownOf(key).Tell(world.GameHours, $"{name} now walks with Road patrol {to.Number}");
                }
                Log($"{town.Name}: road guard {name} set by hand to {(to is null ? "no patrol" : $"patrol {to.Number}")}");
                _dirty = true;
                return true;
            }
            case ArrangePatrols arrange:
            {
                if (world.Buildings.FindTown(arrange.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ArrangeRoadGuards(world, town, key, unpin: true);
                TownOf(key).Tell(world.GameHours, "road patrol guards rearranged evenly over the road patrols at home");
                return true;
            }
            case SetPatrolsDefend defend:
            {
                if (world.Buildings.FindTown(defend.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                if (defend.On == PatrolsDefend(key)) return true;
                if (defend.On) _patrolsStayOut.Remove(key);
                else _patrolsStayOut.Add(key);
                TownOf(key).Tell(world.GameHours, defend.On ? "road patrols now come home to defend the town in a raid"
                    : "road patrols now stay on their roads in a raid");
                Log($"{town.Name}: road patrols {(defend.On ? "defend the town" : "stay out")} in a raid");
                _dirty = true;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether a patrol is out: on duty, or any of its people outside the town. Patrols out are never rearranged.
    /// </summary>
    bool PatrolAway(World world, Patrol p, PlayerTown town)
    {
        if (OnDuty(p)) return true;
        var table = world.Characters;
        foreach (ulong m in p.Members.Append(p.Leader))
        {
            if (m == 0) continue;
            var c = world.LastingIds.Find(new LastingId(m));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Next[slot].Alive && !InTown(world, table.Next[slot].Position, town)) return true;
        }
        return false;
    }

    /// <summary>
    /// Shares out the town's Road guards over its Road patrols at home that have a leader, as evenly as they divide (any remainder one each to the
    /// lowest-numbered). Those placed or kept out by hand stay; those of patrols out are left alone; anyone already within their patrol's share
    /// stays in it. <paramref name="unpin"/> first clears every by-hand placement in the patrols at home and the town's bench.
    /// </summary>
    void ArrangeRoadGuards(World world, PlayerTown town, string key, bool unpin)
    {
        var home = new List<Patrol>();
        var away = new HashSet<Patrol>();
        foreach (var p in _patrols)
        {
            if (p.Town != key) continue;
            if (PatrolAway(world, p, town)) away.Add(p);
            else if (p.Leader != 0) home.Add(p);
        }
        if (unpin)
        {
            foreach (var p in home) p.Pinned.Clear();
            foreach (var (id, k) in _roadGuards) if (k == key) _benchedRoadGuards.Remove(id);
        }

        var free = new List<ulong>();
        foreach (var (id, k) in _roadGuards)
        {
            if (k != key || _benchedRoadGuards.Contains(id)) continue;
            var of = PatrolOfGuard(id);
            if (of is not null && (away.Contains(of) || of.Pinned.Contains(id) || of.Leader == 0)) continue;
            free.Add(id);
        }
        var size = new int[home.Count];
        for (int i = 0; i < home.Count; i++) size[i] = home[i].Pinned.Count;
        for (int u = 0; u < free.Count && home.Count > 0; u++)
        {
            int best = 0;
            for (int i = 1; i < home.Count; i++) if (size[i] < size[best]) best = i;
            size[best]++;
        }

        bool changed = false;
        var loose = new SortedSet<ulong>();
        foreach (ulong id in free)
        {
            var of = PatrolOfGuard(id);
            if (of is null || home.IndexOf(of) < 0)
            {
                if (of is not null && of.Members.Remove(id)) changed = true;
                loose.Add(id);
            }
        }
        for (int i = 0; i < home.Count; i++)
        {
            var list = home[i].Members;
            for (int m = list.Count - 1; m >= 0 && list.Count > size[i]; m--)
            {
                if (home[i].Pinned.Contains(list[m])) continue;
                loose.Add(list[m]);
                list.RemoveAt(m);
                changed = true;
            }
        }
        foreach (ulong id in loose)
            for (int i = 0; i < home.Count; i++)
            {
                if (home[i].Members.Count >= size[i]) continue;
                home[i].Members.Add(id);
                changed = true;
                break;
            }

        int removed = _patrols.RemoveAll(p => p.Town == key && p.Empty);
        if (changed || removed > 0)
        {
            Log($"{town.Name}: road patrols arranged: {string.Join(", ", home.Select(p => $"{p.Number}={p.Members.Count}"))}");
            _dirty = true;
        }
    }

    /// <summary>
    /// With no steward to arrange them: each Road guard of the town in no patrol (and not kept out by hand) joins the patrol at home with a leader
    /// and the fewest guards, lowest number first. Nobody already in a patrol is moved.
    /// </summary>
    void FillLooseRoadGuards(World world, PlayerTown town, string key)
    {
        List<Patrol>? home = null;
        foreach (var (id, k) in _roadGuards)
        {
            if (k != key || _benchedRoadGuards.Contains(id) || PatrolOfGuard(id) is not null) continue;
            if (home is null)
            {
                home = [];
                foreach (var p in _patrols)
                    if (p.Town == key && p.Leader != 0 && !PatrolAway(world, p, town)) home.Add(p);
            }
            if (home.Count == 0) return;
            var best = home[0];
            foreach (var p in home) if (p.Members.Count < best.Members.Count) best = p;
            best.Members.Add(id);
            Log($"{town.Name}: road guard {(_residents.TryGetValue(id, out var r) ? r.Name : id.ToString())} joined Road patrol {best.Number}");
            _dirty = true;
        }
    }

    /// <summary>
    /// Once a second: keeps every Patrol leader in a patrol and every patrol's guards current, keeps the patrols at home arranged (by the steward
    /// when there is one), walks each patrol along its road, and keeps its Road guards with it.
    /// </summary>
    void StepPatrols(World world)
    {
        if (_patrolLeaders.Count == 0 && _roadGuards.Count == 0 && _patrols.Count == 0) return;
        if (_seedThreats)
        {
            _seedThreats = false;
            foreach (var p in _patrols)
                if (p.Stage == PatrolStage.Defending) _threatSeen[p.Town] = world.Tick;
        }

        foreach (var (id, key) in _patrolLeaders.ToList())
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is null) StopPatrolLeader(world, id);
        foreach (var (id, key) in _roadGuards.ToList())
            if (!_residents.TryGetValue(id, out var r) || r.Town != key || FindTown(world, key) is null) StopRoadGuard(world, id);

        foreach (var (id, key) in _patrolLeaders)
            if (PatrolLedBy(id) is null) SeatPatrolLeader(world, key, id);
        for (int i = _patrols.Count - 1; i >= 0; i--)
        {
            var p = _patrols[i];
            if (p.Leader != 0 && !_patrolLeaders.ContainsKey(p.Leader))
            {
                if (p.Stage != PatrolStage.Home) PatrolNews(world, p, $"Road patrol {p.Number} lost its leader on the road and heads home");
                p.Leader = 0;
                p.Stage = PatrolStage.Home;
                p.LegStarted = double.NaN;
                _dirty = true;
            }
            if (p.Members.RemoveAll(m => !_roadGuards.ContainsKey(m)) > 0)
            {
                p.Pinned.RemoveWhere(m => !_roadGuards.ContainsKey(m));
                _dirty = true;
            }
            // A leader taken off the line leaves the patrol to be dissolved once it is home: its guards not placed by hand go back to the pool.
            if (p.Leader == 0 && !p.WaitsForLeader && p.Members.Count > p.Pinned.Count && FindTown(world, p.Town) is { } ptown && !PatrolAway(world, p, ptown))
            {
                p.Members.RemoveAll(m => !p.Pinned.Contains(m));
                Log($"{ptown.Name}: Road patrol {p.Number} has no leader; its guards go back to the pool");
                _dirty = true;
            }
            if (p.Empty) { _patrols.RemoveAt(i); _dirty = true; }
        }
        _benchedRoadGuards.RemoveWhere(id => !_roadGuards.ContainsKey(id));

        foreach (var key in new SortedSet<string>(_roadGuards.Values, StringComparer.Ordinal))
        {
            if (FindTown(world, key) is not { } town) continue;
            if (StewardHere(world, town, TownOf(key)) is not null) ArrangeRoadGuards(world, town, key, unpin: false);
            else FillLooseRoadGuards(world, town, key);
        }

        _patrolSquads.Clear();
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && IsHumanFaction(world, squad.Faction) && squad.ModTags.TryGetValue(ModId, out string? tag)
                && ParseRoadTag(tag) is { Patrol: true } at && FindPatrol(at.Town, at.Number) is { } owner)
                _patrolSquads[owner] = squad.Id;

        foreach (var p in _patrols)
            if (p.Leader != 0 && FindTown(world, p.Town) is { } town) DrivePatrol(world, town, p);

        StepRoadGuards(world);
    }

    /// <summary>
    /// One patrol's second: sets out from home when it may, walks to the far town and back, rests at either end when the shift is over, comes
    /// home at a run when the town is raided (the town's policy), and turns home when its road turns hostile or half of it is down.
    /// </summary>
    void DrivePatrol(World world, PlayerTown town, Patrol p)
    {
        var table = world.Characters;
        var lc = world.LastingIds.Find(new LastingId(p.Leader));
        if (lc.IsNone || !table.TryResolveNext(lc, out int slot) || table.Cold(slot) is not { } cold) return;
        if (!table.Next[slot].Alive || cold.Medical is { Dead: true }) return;
        var state = TownOf(p.Town);
        var pos = table.Next[slot].Position;
        bool inTown = InTown(world, pos, town);
        var pay = PayOf(p.Leader);
        bool hungry = TooHungry(cold, pay, cold.Name);
        var shift = PatrolShiftAt(PatrolHours(p.Town), world.GameHours);
        var end = RoadEnd(world, p);
        bool hostile = p.Road.Length > 0 && IsTradeDestinationHostile(world, p.Road, town.Owner);
        bool threat = PatrolsDefend(p.Town) && Threatened(world, p.Town);

        if (p.Stage == PatrolStage.Home)
        {
            DropPatrolJob(world, slot, cold);
            // A leader left outside the town (the patrol gave up on the way home, or a trader was made leader while out on a run) walks home.
            if (!inTown) OrderStrandedCaravanMemberHome(world, town, p.Leader, lc, slot, cold, pos);
            p.Waiting = WhyPatrolWaits(world, town, p, slot, cold, pos, pay, hungry, shift, end, hostile, threat);
            if (p.Waiting.Length > 0)
            {
                if (inTown && shift.On && !hungry && pay.Unpaid == 0 && !cold.InCombat
                    && !threat && !_mustered.ContainsKey(p.Town)
                    && Standing(table, slot, cold) && !_bedHealing.ContainsKey(p.Leader)
                    && !_treating.ContainsKey(p.Leader) && !_kitTrips.ContainsKey(p.Leader)
                    && !_captiveJobs.ContainsKey(p.Leader) && !_corpseJobs.ContainsKey(p.Leader)
                    && !_executions.ContainsKey(p.Leader) && !_hunts.ContainsKey(lc))
                {
                    WakeForDuty(world, lc, slot, cold, p.Leader, clearPatrolWalk: false);
                    if (!AiSystem.WeighsGoal(world, slot, TaskType.PatrolTown)
                        && table.Next[slot].Task is not ((byte)CharacterTask.GoTo or (byte)CharacterTask.Treat or (byte)CharacterTask.PickUp or (byte)CharacterTask.PutDown)
                        && !PlayerOrders.Holds(world, slot)
                        && world.Tick % 150 == 0)
                    {
                        var homeWaypoints = new List<(string Id, Vector3 Pos)>();
                        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
                        {
                            if (site.Ruined) continue;
                            bool isGate = GateRecords.Contains(site.Record);
                            if (!RuleRecords.Contains(site.Record) && !isGate) continue;
                            homeWaypoints.Add((site.Id, isGate ? GateRallyPoint(world, town, site) : site.Position));
                        }
                        if (homeWaypoints.Count > 0)
                        {
                            homeWaypoints.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
                            int step = _patrolStep.TryGetValue(p.Leader, out int prev)
                                ? (prev + 1) % homeWaypoints.Count
                                : (int)(p.Leader % (ulong)homeWaypoints.Count);
                            _patrolStep[p.Leader] = step;
                            if (world.GiveOrder(lc, TaskType.MoveCusOrdered, point: homeWaypoints[step].Pos).Verdict == OrderVerdict.Run)
                                _patrolWalks[p.Leader] = homeWaypoints[step].Pos;
                        }
                    }
                }
                return;
            }
            ProvisionPatrol(world, town, state, p);
            BeginPatrolLeg(world, p, PatrolStage.Outbound, measured: true, shift.Number);
            state.Tell(world.GameHours, $"Road patrol {p.Number} set out along the road to {end!.Value.Name}");
            Log($"{town.Name}: road patrol {p.Number} ({cold.Name}) out to {end.Value.Name}{PatrolWhere(world, town, pos)}");
            return;
        }

        // On duty from here: the leader keeps the patrol job, which the chooser runs, so the leader walks.
        bool wokeLeader = cold.OrderQueue.Front is { Row: TaskType.UseBed } && WakeForDuty(world, lc, slot, cold, p.Leader);
        if (!cold.Jobs.Any(j => j.Type == (TaskType)PatrolRow))
        {
            cold.Jobs.Insert(0, new PermaJob((TaskType)PatrolRow, ""));
            if (!wokeLeader) DecisionSystem.Request(cold);
        }

        // The leader caged or enslaved away from town: the patrol cannot get them back, so it ends its duty and its guards walk home.
        if ((cold.IsImprisoned || cold.SlaveState != 0) && cold.CarriedBy.IsNone && !inTown)
        {
            PatrolNews(world, p, $"Road patrol {p.Number} lost its leader to captors and heads home", pos);
            EndPatrolDuty(world, p, slot, cold);
            return;
        }

        // The leader is down, carried or caged: the Road guards bring them home; once home, the patrol rests.
        if (!Standing(table, slot, cold))
        {
            if (inTown && cold.CarriedBy.IsNone && !cold.IsImprisoned)
            {
                PatrolNews(world, p, $"Road patrol {p.Number} is home with its leader hurt and rests", pos);
                EndPatrolDuty(world, p, slot, cold);
            }
            return;
        }

        // Half or more of the patrol down on the road: it turns home, carrying them.
        if (p.Stage is PatrolStage.Outbound or PatrolStage.Resting && HalfDown(world, p))
        {
            PatrolNews(world, p, $"Road patrol {p.Number} turns home: half of it is down", pos);
            BeginPatrolLeg(world, p, PatrolStage.Returning, measured: false);
        }

        if (threat && p.Stage != PatrolStage.Defending)
        {
            p.Resume = p.Stage == PatrolStage.Resting ? PatrolStage.Outbound : p.Stage;
            p.Stage = PatrolStage.Defending;
            p.LegStarted = double.NaN;
            p.PathRetries = 0;
            p.LastWalkTick = 0;
            state.Tell(world.GameHours, $"Road patrol {p.Number} runs home to defend the town");
            Log($"{town.Name}: road patrol {p.Number} turned home to defend{PatrolWhere(world, town, pos)}");
        }

        if ((hostile || end is null) && p.Stage is PatrolStage.Outbound or PatrolStage.Resting)
        {
            if (end is null) PatrolNews(world, p, $"Road patrol {p.Number} turns home: its road is gone", pos);
            else PatrolNews(world, p, $"Road patrol {p.Number} turns home: {end.Value.Name} is hostile", pos);
            BeginPatrolLeg(world, p, PatrolStage.Returning, measured: false);
        }

        // Never leave the patrol's downed on the road: while one lies there with nobody carrying them, the leader stays by them (bandaging them with
        // a kit, as the guards' first aid does, and fighting what comes) until they come round or a Road guard takes them up. The walk under way is
        // not timed and its deadline waits. A patrol running home to defend the town goes on: the town comes first.
        if (p.Stage is PatrolStage.Outbound or PatrolStage.Resting or PatrolStage.Returning && DownedOnRoad(world, town, p, pos) is { } downed)
        {
            if (world.Tick - p.StayToldTick > 1800)
            {
                PatrolNews(world, p, $"Road patrol {p.Number} stays with its downed on the road", pos);
            }
            p.StayToldTick = world.Tick;
            p.LegStarted = double.NaN;
            p.Deadline = Math.Max(p.Deadline, world.GameHours + 2.0);
            if (Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(downed.X, downed.Z)) > 60f)
                WalkPatrol(world, town, p, slot, cold, pos, downed, run: true);
            return;
        }

        switch (p.Stage)
        {
            case PatrolStage.Outbound:
            {
                if (p.Leader != 0 && p.Members.Count > 0)
                {
                    int downedCount = 0;
                    foreach (ulong m in p.Members)
                    {
                        var mc = world.LastingIds.Find(new LastingId(m));
                        if (!mc.IsNone && world.Characters.TryResolveNext(mc, out int ms) && world.Characters.Cold(ms) is { Medical.Incapacitated: true })
                            downedCount++;
                    }
                    if (downedCount > 0 && FiefdomApi.DecisionHooks.Length > 0
                        && DecidePatrolTurnsHome(world, state.Key, p.Leader, downedCount, p.Members.Count))
                    {
                        PatrolNews(world, p, $"Road patrol {p.Number} turns home early after a member went down", pos);
                        BeginPatrolLeg(world, p, PatrolStage.Returning, measured: false);
                        return;
                    }
                }
                var dest = end!.Value.Pos;
                float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(dest.X, dest.Z));
                float arriveRadius = PatrolArriveRadius;
                float finishedArriveRadius = PatrolArriveRadius + 300f;
                PlayerTown? outDestTown = null;
                if (IsPlayerTownDestination(p.Road, out string outDestKey) && FindTown(world, outDestKey) is { } foundDestTown)
                {
                    outDestTown = foundDestTown;
                    if (IsCityProperty(outDestTown))
                    {
                        arriveRadius = 280f;
                        finishedArriveRadius = 580f;
                    }
                    else
                    {
                        arriveRadius = Math.Clamp(outDestTown.Radius * 0.6f, 280f, PatrolArriveRadius);
                        finishedArriveRadius = MathF.Max(PatrolArriveRadius + 300f, outDestTown.Radius + 250f);
                    }
                }
                bool? destArea = outDestTown is not null ? AskTownArea(world, pos, outDestTown) : null;
                if (destArea != false && (destArea == true || d <= arriveRadius || (cold.WalkEnd == WalkEnd.Finished && d <= finishedArriveRadius)))
                {
                    MeasureLeg(world, p);
                    if (MayWalk(p, shift))
                    {
                        BeginPatrolLeg(world, p, PatrolStage.Returning, measured: true, shift.Number);
                        Log($"{town.Name}: road patrol {p.Number} reached {end.Value.Name}, walking back ({p.LastLeg:0.0}h a walk){PatrolWhere(world, town, pos)}");
                    }
                    else
                    {
                        p.Stage = PatrolStage.Resting;
                        p.RestAt = null;
                        state.Tell(world.GameHours, $"Road patrol {p.Number} rests in {end.Value.Name} until its next shift");
                        Log($"{town.Name}: road patrol {p.Number} resting in {end.Value.Name} ({p.LastLeg:0.0}h a walk, {shift.Left:0.0}h of the shift left){PatrolWhere(world, town, pos)}");
                    }
                    return;
                }
                if (world.GameHours >= p.Deadline)
                {
                    PatrolNews(world, p, $"Road patrol {p.Number} could not reach {end.Value.Name} in time and turns home", pos);
                    BeginPatrolLeg(world, p, PatrolStage.Returning, measured: false);
                    return;
                }
                WalkPatrol(world, town, p, slot, cold, pos, dest, run: false);
                return;
            }
            case PatrolStage.Resting:
            {
                if (MayWalk(p, shift) && !hungry)
                {
                    BeginPatrolLeg(world, p, PatrolStage.Returning, measured: true, shift.Number);
                    Log($"{town.Name}: road patrol {p.Number} leaves {end!.Value.Name} for home{PatrolWhere(world, town, pos)}");
                    return;
                }
                if (p.RestAt is null)
                {
                    var spot = FindPatrolRestSpot(world, p, end!.Value.Pos, pos, cold.WalkEnd);
                    p.RestAt = spot?.BuildingId ?? "";
                    p.RestPos = spot?.Pos ?? end.Value.Pos;
                }
                if (p.PathRetries >= 4)
                {
                    p.RestPos = pos;
                    p.PathRetries = 0;
                }
                float d = Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(p.RestPos.X, p.RestPos.Z));
                if (d > 95f) WalkPatrol(world, town, p, slot, cold, pos, p.RestPos, run: false);
                return;
            }
            case PatrolStage.Returning:
            {
                if (inTown)
                {
                    MeasureLeg(world, p);
                    ArriveHome(world, town, p, slot, cold, pos, pay, hungry, shift, end, hostile, threat);
                    return;
                }
                if (world.GameHours >= p.Deadline || p.PathRetries >= 10)
                {
                    PatrolNews(world, p, $"Road patrol {p.Number} could not find its way home and stops; its people walk home on their own", pos);
                    EndPatrolDuty(world, p, slot, cold);
                    return;
                }
                var home = Centre(town);
                WalkPatrol(world, town, p, slot, cold, pos, new Vector3(home.X, town.Position.Y, home.Y), run: false);
                return;
            }
            case PatrolStage.Defending:
            {
                if (!threat)
                {
                    Log($"{town.Name}: road patrol {p.Number} stands down: the town is quiet{PatrolWhere(world, town, pos)}");
                    if (inTown)
                    {
                        state.Tell(world.GameHours, $"Road patrol {p.Number} goes back to its road: the town is quiet");
                        ArriveHome(world, town, p, slot, cold, pos, pay, hungry, shift, end, hostile, threat);
                    }
                    else
                    {
                        p.Stage = p.Resume;
                        p.PathRetries = 0;
                        p.LastWalkTick = 0;
                        p.Deadline = world.GameHours + LegHours(pos, p.Stage == PatrolStage.Returning ? new Vector3(Centre(town).X, 0, Centre(town).Y) : end?.Pos ?? pos);
                    }
                    return;
                }
                var rally = _mustered.TryGetValue(p.Town, out var muster) ? muster.Rally : new Vector3(Centre(town).X, town.Position.Y, Centre(town).Y);
                if (Vector2.Distance(new Vector2(pos.X, pos.Z), new Vector2(rally.X, rally.Z)) > RallyHold)
                    WalkPatrol(world, town, p, slot, cold, pos, rally, run: true);
                return;
            }
        }
    }

    /// <summary>
    /// Tells the town's news and the log, the log with when and where (the leader's distance from town, when known).
    /// </summary>
    void PatrolNews(World world, Patrol p, TextPattern text, Vector3? at = null)
    {
        TownOf(p.Town).Tell(world.GameHours, text);
        var town = FindTown(world, p.Town);
        Log($"{town?.Name ?? p.Town}: {text.English}{(town is not null && at is { } pos ? PatrolWhere(world, town, pos) : $" (hour {world.GameHours:0.00}, tick {world.Tick})")}");
    }

    /// <summary>
    /// " (hour 31.25, tick 5400, 2310 from town)": when and where a patrol's walk event happened, for the log.
    /// </summary>
    static string PatrolWhere(World world, PlayerTown town, Vector3 pos) =>
        $" (hour {world.GameHours:0.00}, tick {world.Tick}, {Vector2.Distance(new Vector2(pos.X, pos.Z), Centre(town)):0} from town)";

    /// <summary>
    /// Why a patrol at home does not set out now, or "" when it may.
    /// </summary>
    string WhyPatrolWaits(World world, PlayerTown town, Patrol p, int slot, CharacterCold cold, Vector3 pos, PayState pay, bool hungry,
        (bool On, long Number, double Left) shift, (string Name, Vector3 Pos)? end, bool hostile, bool threat)
    {
        if (end is null) return p.Road.Length == 0 ? "no road picked" : "its road is gone";
        if (hostile) return $"{end.Value.Name} is hostile";
        if (!shift.On) return "off shift";
        if (!MayWalk(p, shift)) return "too little of the shift left for the road";
        if (threat) return "the town is under attack";
        if (pay.Unpaid > 0) return "leader unpaid";
        if (hungry) return "leader eating";
        var table = world.Characters;
        if (!Standing(table, slot, cold) || cold.InCombat || !InTown(world, pos, town) || _bedHealing.ContainsKey(p.Leader))
            return "leader not ready";
        // Ready: a Road guard in town fit to go, or one walking with the patrol still (a few steps behind its leader as it comes home).
        int road = _patrolSquads.TryGetValue(p, out int squadId) ? squadId : -1;
        foreach (ulong m in p.Members)
        {
            var mc = world.LastingIds.Find(new LastingId(m));
            if (mc.IsNone || !table.TryResolveNext(mc, out int ms) || table.Cold(ms) is not { } mcold) continue;
            if (!Standing(table, ms, mcold) || _bedHealing.ContainsKey(m)) continue;
            var mpos = table.Next[ms].Position;
            if (InTown(world, mpos, town) && RoadGuardFit(m, mcold)) return "";
            if (mcold.SquadId == road && Vector2.Distance(new Vector2(mpos.X, mpos.Z), new Vector2(pos.X, pos.Z)) <= RoadJoinRange) return "";
        }
        return p.Members.Count == 0 ? "no road patrol guards" : "no road patrol guard ready";
    }

    /// <summary>
    /// A patrol back in town: it goes out again when it may (on shift, time enough left, someone to walk with), else it rests at home.
    /// </summary>
    void ArriveHome(World world, PlayerTown town, Patrol p, int slot, CharacterCold cold, Vector3 pos, PayState pay, bool hungry,
        (bool On, long Number, double Left) shift, (string Name, Vector3 Pos)? end, bool hostile, bool threat)
    {
        string why = WhyPatrolWaits(world, town, p, slot, cold, pos, pay, hungry, shift, end, hostile, threat);
        if (why.Length == 0)
        {
            ProvisionPatrol(world, town, TownOf(p.Town), p);
            BeginPatrolLeg(world, p, PatrolStage.Outbound, measured: true, shift.Number);
            Log($"{town.Name}: road patrol {p.Number} home, out again to {end!.Value.Name} ({p.LastLeg:0.0}h a walk, {shift.Left:0.0}h of the shift left){PatrolWhere(world, town, pos)}");
            return;
        }
        TownOf(p.Town).Tell(world.GameHours, $"Road patrol {p.Number} is home and rests ({why})");
        Log($"{town.Name}: road patrol {p.Number} home, resting ({why}){PatrolWhere(world, town, pos)}");
        EndPatrolDuty(world, p, slot, cold);
        p.Waiting = why;
    }

    /// <summary>
    /// Stocks each ready member of <paramref name="p"/> from town stock before heading out: at least 100 nutrition of food for organic members,
    /// and enough first aid, splint, and (when a robot is in the patrol) robot repair kit charges so the patrol does not starve or bleed out on
    /// the road. Warns in Town News once per game day if town stock is short without blocking departure.
    /// </summary>
    void ProvisionPatrol(World world, PlayerTown town, TownState state, Patrol p)
    {
        var table = world.Characters;
        var crew = new List<CharacterCold>();
        bool hasOrganic = false, hasRobot = false;

        void Consider(ulong id)
        {
            if (id == 0) return;
            var cid = world.LastingIds.Find(new LastingId(id));
            if (cid.IsNone || !table.TryResolveNext(cid, out int s) || !table.Next[s].Alive) return;
            if (table.Cold(s) is not { Inventory: not null, Medical: { Dead: false, Incapacitated: false } } c) return;
            crew.Add(c);
            if (c.Race is { IsRobot: true }) hasRobot = true;
            else hasOrganic = true;
        }

        Consider(p.Leader);
        foreach (ulong m in p.Members) Consider(m);
        if (crew.Count == 0) return;

        var stockBoxes = TownStock(world, town.Number).Where(b => !IsArmory(b.Site)).ToList();
        var machineNeeds = MachineNeeds(world, town.Number);
        var recordTotals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, st) in stockBoxes)
            foreach (var it in st.Items)
                recordTotals[it.Record] = recordTotals.GetValueOrDefault(it.Record) + it.Quantity;
        int foodTaken = 0, bandageTaken = 0, splintTaken = 0, repairTaken = 0;
        bool shortFood = false, shortBandage = false, shortSplint = false, shortRepair = false;

        foreach (var member in crew)
        {
            var inv = member.Inventory!;
            bool isRobot = member.Race is { IsRobot: true };

            if (!isRobot)
            {
                foodTaken += TopUpPatrolSupply(stockBoxes, inv, static i => i.IsFood, PatrolMinFoodNutrition, machineNeeds, recordTotals, out bool metFood);
                if (!metFood) shortFood = true;
            }
            if (hasOrganic)
            {
                bandageTaken += TopUpPatrolSupply(stockBoxes, inv, static i => i.ItemFunction == ItemInfo.FirstAidKitFunction, PatrolMinBandageCharges, machineNeeds, recordTotals, out bool metBandage);
                if (!metBandage) shortBandage = true;

                splintTaken += TopUpPatrolSupply(stockBoxes, inv, static i => i.ItemFunction == ItemInfo.SplintKitFunction, PatrolMinSplintCharges, machineNeeds, recordTotals, out bool metSplint);
                if (!metSplint) shortSplint = true;
            }
            if (hasRobot)
            {
                repairTaken += TopUpPatrolSupply(stockBoxes, inv, static i => i.ItemFunction == ItemInfo.RobotKitFunction, PatrolMinRepairCharges, machineNeeds, recordTotals, out bool metRepair);
                if (!metRepair) shortRepair = true;
            }
            if (EquippedCrossbowAmmo(inv) is { Count: > 0 } ammoRecs)
            {
                TopUpPatrolSupply(stockBoxes, inv, i => ammoRecs.Contains(i.Record) && i.Charges > 0f, 40f, machineNeeds, recordTotals, out _);
            }
        }

        if (foodTaken + bandageTaken + splintTaken + repairTaken > 0)
        {
            world.Machines.Touch();
            Log($"{town.Name}: road patrol {p.Number} provisioned from town stock (food={foodTaken}, bandages={bandageTaken}, splints={splintTaken}, repair={repairTaken})");
        }

        if (shortFood || shortBandage || shortSplint || shortRepair)
        {
            int day = TownState.DayOf(world.GameHours);
            if (_patrolSupplyWarnDay.GetValueOrDefault(state.Key, -1) != day)
            {
                _patrolSupplyWarnDay[state.Key] = day;
                var missing = new List<string>(4);
                if (shortFood) missing.Add("food");
                if (shortBandage) missing.Add("first aid kits");
                if (shortSplint) missing.Add("splint kits");
                if (shortRepair) missing.Add("robot repair kits");
                state.Tell(world.GameHours, $"Road patrol {p.Number} set out short on {string.Join(", ", missing)} (stock more in town stock)");
                Log($"{town.Name}: road patrol {p.Number} set out short on {string.Join(", ", missing)}");
            }
        }
    }

    static float SumSupplyCharges(Inventory inv, Func<ItemInstance, bool> match)
    {
        float total = 0f;
        foreach (var item in inv.Items)
            if (match(item)) total += MathF.Max(item.Charges, 1f) * Math.Max(item.Quantity, 1);
        if (inv.Backpack?.Contents is { } bp)
        {
            foreach (var item in bp.Items)
                if (match(item)) total += MathF.Max(item.Charges, 1f) * Math.Max(item.Quantity, 1);
        }
        return total;
    }

    static int TopUpPatrolSupply(List<(BuildSite Site, Inventory Stock)> stockBoxes, Inventory inv,
        Func<ItemInstance, bool> match, float targetCharges,
        Dictionary<string, int> machineNeeds, Dictionary<string, int> recordTotals, out bool metTarget)
    {
        float carried = SumSupplyCharges(inv, match);
        int taken = 0;
        HashSet<ItemInstance>? unfit = null;
        while (carried < targetCharges)
        {
            Inventory? bestBox = null;
            ItemInstance? bestItem = null;
            float bestScore = -1f;
            foreach (var (_, stock) in stockBoxes)
            {
                foreach (var item in stock.Items)
                {
                    if (!match(item) || item.Quantity <= 0 || (unfit is not null && unfit.Contains(item))) continue;
                    int reserved = machineNeeds.GetValueOrDefault(item.Record);
                    int avail = recordTotals.GetValueOrDefault(item.Record);
                    // Prefer items with spare above machine input reserves so patrols eat cooked meals before raw crop/seed inputs.
                    float c = MathF.Max(item.Charges, 1f) + (avail > reserved ? 10000f : 0f);
                    if (c > bestScore)
                    {
                        bestScore = c;
                        bestBox = stock;
                        bestItem = item;
                    }
                }
            }
            if (bestBox is null || bestItem is null) break;

            var one = bestItem.Quantity == 1 ? bestItem : bestItem.WithQuantity(1);
            bool placed = false;
            if (inv.HasRoomIn(Carried, one))
            {
                if (one == bestItem) bestBox.Remove(bestItem);
                else bestItem.Quantity -= 1;
                if (!inv.AddTo(Carried, one))
                {
                    if (one == bestItem) bestBox.Items.Add(bestItem);
                    else bestItem.Quantity += 1;
                }
                else
                {
                    placed = true;
                }
            }
            if (!placed && inv.Backpack?.Contents is { } bp && bp.HasRoomFor(one))
            {
                if (one == bestItem) bestBox.Remove(bestItem);
                else bestItem.Quantity -= 1;
                if (!bp.Add(one))
                {
                    if (one == bestItem) bestBox.Items.Add(bestItem);
                    else bestItem.Quantity += 1;
                }
                else
                {
                    placed = true;
                }
            }
            if (!placed)
            {
                (unfit ??= new HashSet<ItemInstance>(ReferenceEqualityComparer.Instance)).Add(bestItem);
                continue;
            }

            recordTotals[one.Record] = Math.Max(0, recordTotals.GetValueOrDefault(one.Record) - 1);
            carried += MathF.Max(one.Charges, 1f);
            taken++;
        }
        metTarget = carried >= targetCharges;
        return taken;
    }

    /// <summary>
    /// The patrol comes off duty: it rests at home, its road squad goes back to the homes it came from, and the leader's patrol job is taken off.
    /// </summary>
    void EndPatrolDuty(World world, Patrol p, int slot, CharacterCold cold)
    {
        p.Stage = PatrolStage.Home;
        p.LegStarted = double.NaN;
        p.RestAt = null;
        DropPatrolJob(world, slot, cold);
        _dirty = true;
    }

    /// <summary>
    /// Starts a walk along the road: out to the far town or home. A walk begun at the start of a leg the patrol chose (<paramref name="measured"/>)
    /// is timed when it ends and counts as the shift's walk; one forced on it (a turn home) is not.
    /// </summary>
    void BeginPatrolLeg(World world, Patrol p, PatrolStage stage, bool measured, long shiftNumber = long.MinValue)
    {
        p.Stage = stage;
        p.LegStarted = measured ? world.GameHours : double.NaN;
        if (measured) p.LegShift = shiftNumber;
        p.PathRetries = 0;
        p.LastWalkTick = 0;
        p.RestAt = null;
        p.Waiting = "";
        var town = FindTown(world, p.Town);
        var table = world.Characters;
        var lc = world.LastingIds.Find(new LastingId(p.Leader));
        Vector3 from = Vector3.Zero;
        if (!lc.IsNone && table.TryResolveNext(lc, out int ls))
        {
            from = table.Next[ls].Position;
            if (table.Next[ls].Alive && table.Cold(ls) is { } lcold)
                WakeForDuty(world, lc, ls, lcold, p.Leader, clearPatrolWalk: true);
        }
        foreach (ulong m in p.Members)
        {
            var mc = world.LastingIds.Find(new LastingId(m));
            if (!mc.IsNone && table.TryResolveNext(mc, out int ms) && table.Next[ms].Alive && table.Cold(ms) is { } mcold)
                WakeForDuty(world, mc, ms, mcold, m, clearPatrolWalk: true);
        }
        Vector3 to = stage == PatrolStage.Outbound ? RoadEnd(world, p)?.Pos ?? from
            : town is not null ? new Vector3(Centre(town).X, 0, Centre(town).Y) : from;
        p.Deadline = world.GameHours + LegHours(from, to);
        _dirty = true;
    }

    /// <summary>
    /// How long a walk may take before it is given up: generous, as for the caravans.
    /// </summary>
    static double LegHours(Vector3 from, Vector3 to) =>
        Math.Clamp(Vector2.Distance(new Vector2(from.X, from.Z), new Vector2(to.X, to.Z)) / 60.0, 36.0, 144.0);

    /// <summary>
    /// Notes how long the walk just ended took, when it ran whole.
    /// </summary>
    static void MeasureLeg(World world, Patrol p)
    {
        if (!double.IsNaN(p.LegStarted)) p.LastLeg = Math.Max(0.05, world.GameHours - p.LegStarted);
        p.LegStarted = double.NaN;
    }

    /// <summary>
    /// Walks the leader toward <paramref name="target"/> through their patrol job (the Road guards follow them), retrying round an obstacle.
    /// Never while they fight: a patrol fights what it meets.
    /// </summary>
    void WalkPatrol(World world, PlayerTown town, Patrol p, int slot, CharacterCold cold, Vector3 pos, Vector3 target, bool run)
    {
        var table = world.Characters;
        if (cold.InCombat || cold.Running is not { Row: (TaskType)PatrolRow }) return;
        byte task = table.Next[slot].Task;
        if (task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, slot) || _treating.ContainsKey(p.Leader)) return;

        // Cohesion pacing: wait on PatrolRow when an escort within 900u is fighting or a standing member lags 260u..1800u behind,
        // resetting LastWalkTick = 0 so pauses never increment PathRetries and abort the patrol leg.
        if (!run && p.Stage is PatrolStage.Outbound or PatrolStage.Returning && p.Members.Count > 0)
        {
            bool holdForEscort = false;
            var l2 = new Vector2(pos.X, pos.Z);
            foreach (ulong mid in p.Members)
            {
                var mc = world.LastingIds.Find(new LastingId(mid));
                if (mc.IsNone || !table.TryResolveNext(mc, out int ms) || !table.Next[ms].Alive) continue;
                if (table.Cold(ms) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, CarriedBy.IsNone: true } mcold) continue;
                var mp = table.Next[ms].Position;
                float md = Vector2.Distance(l2, new Vector2(mp.X, mp.Z));
                if ((mcold.InCombat && md <= 900f) || (md >= 260f && md <= 1800f))
                {
                    holdForEscort = true;
                    break;
                }
            }
            if (holdForEscort)
            {
                p.LastWalkTick = 0;
                if (task == (byte)CharacterTask.GoTo)
                {
                    int waitIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)PatrolRow);
                    if (waitIdx >= 0)
                        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)PatrolRow, TaskSource.Job)
                        {
                            Job = waitIdx,
                            Mode = SpeedMode.Walk,
                        });
                }
                return;
            }
        }

        // Still walking to the same place: leave it be. A new place (home to defend, the bar) is walked to at once.
        bool same = Vector2.Distance(new Vector2(p.WalkTarget.X, p.WalkTarget.Z), new Vector2(target.X, target.Z)) < 50f;
        if (task == (byte)CharacterTask.GoTo && same) return;
        if (same && world.Tick - p.LastWalkTick < 150) return;
        if (!same) p.PathRetries = 0;
        if (same && cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished && p.LastWalkTick != 0)
        {
            p.PathRetries++;
            if (p.PathRetries >= 8 && p.Stage == PatrolStage.Outbound)
            {
                PatrolNews(world, p, $"Road patrol {p.Number} could not find the road to {RoadEnd(world, p)?.Name ?? "its town"} and turns home", pos);
                BeginPatrolLeg(world, p, PatrolStage.Returning, measured: false);
                return;
            }
        }
        var step = p.PathRetries > 0 && p.PathRetries % 2 == 1 ? UnstuckStep(pos, target, p.Leader, p.PathRetries) : target;
        int jobIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)PatrolRow);
        if (jobIdx < 0) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)PatrolRow, TaskSource.Job)
        {
            Job = jobIdx,
            Point = step,
            Mode = run ? SpeedMode.Run : SpeedMode.Walk,
        });
        p.LastWalkTick = world.Tick;
        p.WalkTarget = target;
    }

    /// <summary>
    /// Where the nearest of the patrol's Road guards lies knocked out on the road (outside the town, within 1200 of the leader) with nobody carrying
    /// them, or null.
    /// </summary>
    Vector3? DownedOnRoad(World world, PlayerTown town, Patrol p, Vector3 from)
    {
        var table = world.Characters;
        Vector3? nearest = null;
        float best = 1200f * 1200f;
        foreach (ulong m in p.Members)
        {
            var mc = world.LastingIds.Find(new LastingId(m));
            if (mc.IsNone || !table.TryResolveNext(mc, out int ms) || !table.Next[ms].Alive) continue;
            if (table.Cold(ms) is not { Medical: { Dead: false, Incapacitated: true }, CarriedBy.IsNone: true, IsImprisoned: false }) continue;
            var mpos = table.Next[ms].Position;
            if (InTown(world, mpos, town)) continue;
            float d = Vector3.DistanceSquared(from, mpos);
            if (d < best)
            {
                best = d;
                nearest = mpos;
            }
        }
        return nearest;
    }

    /// <summary>
    /// Whether half or more of the people in a patrol's road squad are knocked out.
    /// </summary>
    bool HalfDown(World world, Patrol p)
    {
        if (!_patrolSquads.TryGetValue(p, out int squadId) || world.Squads.Find(squadId) is not { } road) return false;
        var table = world.Characters;
        int people = 0, down = 0;
        foreach (var m in road.Members)
        {
            if (!table.TryResolveNext(m, out int s) || !table.Next[s].Alive || table.Cold(s) is not { Medical.Dead: false } mc) continue;
            people++;
            if (mc.Medical is { Incapacitated: true }) down++;
        }
        return people > 1 && down * 2 >= people;
    }

    /// <summary>
    /// Each Road guard's second: walks with their patrol's leader while it is on duty (escorting whoever carries the leader home), carries the
    /// patrol's downed home, frees a leader being carried off, and walks home when the patrol is not out.
    /// </summary>
    void StepRoadGuards(World world)
    {
        if (_roadGuards.Count == 0) return;
        var table = world.Characters;
        var rescuerAssigned = new HashSet<ulong>();
        foreach (var (gid, _) in _roadGuards)
        {
            var gc = world.LastingIds.Find(new LastingId(gid));
            if (gc.IsNone || !table.TryResolveNext(gc, out int gs) || table.Cold(gs) is not { } gcold) continue;
            if (!gcold.Carrying.IsNone && table.TryResolveNext(gcold.Carrying, out int bs) && table.Cold(bs) is { LastingId.IsNone: false } bc)
                rescuerAssigned.Add(bc.LastingId.Value);
            if (table.Next[gs].Task == (byte)CharacterTask.PickUp && !gcold.CarryTarget.IsNone
                && table.TryResolveNext(gcold.CarryTarget, out int ts2) && table.Cold(ts2) is { LastingId.IsNone: false } tc2)
                rescuerAssigned.Add(tc2.LastingId.Value);
        }

        foreach (var (id, key) in _roadGuards.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || FindTown(world, key) is not { } town) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { } cold) continue;
            if (cold.Medical is { Dead: true }) continue;
            var pos = table.Next[slot].Position;
            TooHungry(cold, PayOf(id), r.Name);

            if (_bedHealing.ContainsKey(id) && InTown(world, pos, town))
            {
                ClearCaravanBodyguardJob(world, id);
                continue;
            }

            // Carrying one of the patrol's own home: set them down inside the town.
            if (!cold.Carrying.IsNone && table.TryResolveNext(cold.Carrying, out int carriedSlot)
                && table.Cold(carriedSlot) is { LastingId.IsNone: false } carriedCold
                && (_patrolLeaders.ContainsKey(carriedCold.LastingId.Value) || _roadGuards.ContainsKey(carriedCold.LastingId.Value)))
            {
                ClearCaravanBodyguardJob(world, id);
                if (InTown(world, pos, town))
                {
                    if (table.Next[slot].Task != (byte)CharacterTask.PutDown && !PlayerOrders.Holds(world, slot)
                        && world.GiveOrder(c, TaskType.PutDownObject, target: cold.Carrying).Verdict == OrderVerdict.Run)
                    {
                        TownOf(key).Tell(world.GameHours, $"{r.Name} carried {carriedCold.Name} safely back to town");
                        Log($"{town.Name}: road guard {r.Name} brought {carriedCold.Name} home");
                    }
                    _caravanReturnWalk.Remove(id);
                }
                else OrderStrandedCaravanMemberHome(world, town, id, c, slot, cold, pos);
                continue;
            }

            var p = PatrolOfGuard(id);
            bool inRoadSquad = p is not null && _patrolSquads.TryGetValue(p, out int squadId) && cold.SquadId == squadId;
            CharacterId leader = CharacterId.None;
            int lslot = -1;
            CharacterCold? lcold = null;
            if (p is not null && OnDuty(p) && (inRoadSquad || RoadGuardFit(id, cold)))
            {
                var lc = world.LastingIds.Find(new LastingId(p.Leader));
                if (!lc.IsNone && table.TryResolveNext(lc, out lslot) && table.Next[lslot].Alive && table.Cold(lslot) is { Medical.Dead: false } lc2)
                {
                    leader = lc;
                    lcold = lc2;
                }
            }
            if (lcold is null || p is null)
            {
                ClearCaravanBodyguardJob(world, id);
                if (!InTown(world, pos, town)) OrderStrandedCaravanMemberHome(world, town, id, c, slot, cold, pos);
                else _caravanReturnWalk.Remove(id);
                continue;
            }

            // Escort the leader, or the Road guard carrying them home.
            CharacterId escort = leader;
            if (!lcold.CarriedBy.IsNone && lcold.CarriedBy != c && table.TryResolveNext(lcold.CarriedBy, out int cs) && table.Next[cs].Alive
                && table.Cold(cs) is { Medical.Dead: false, LastingId.IsNone: false } carrier && carrier.Faction == town.Owner && _roadGuards.ContainsKey(carrier.LastingId.Value))
                escort = lcold.CarriedBy;
            int bgIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.Bodyguard);
            int folIdx = cold.Jobs.FindIndex(j => j.Type == TaskType.StayCloseToTarget);
            if (bgIdx < 0 || cold.Jobs[bgIdx].Character != escort || folIdx < 0 || cold.Jobs[folIdx].Character != escort)
            {
                for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                    if (cold.Jobs[i].Type is TaskType.Bodyguard or TaskType.StayCloseToTarget) cold.Jobs.RemoveAt(i);
                cold.Jobs.Add(PermaJob.OfCharacter(TaskType.Bodyguard, escort));
                cold.Jobs.Add(PermaJob.OfCharacter(TaskType.StayCloseToTarget, escort));
                if (!WakeForDuty(world, c, slot, cold, id)) DecisionSystem.Request(cold);
                Log($"{town.Name}: road guard {r.Name} walks with Road patrol {p.Number}");
            }
            else if (cold.OrderQueue.Front is { Row: TaskType.UseBed })
            {
                WakeForDuty(world, c, slot, cold, id);
            }

            if (cold.InCombat || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || !cold.CarriedBy.IsNone) continue;
            byte task = table.Next[slot].Task;
            if (task is (byte)CharacterTask.Treat or (byte)CharacterTask.PickUp or (byte)CharacterTask.PutDown || PlayerOrders.Holds(world, slot)) continue;

            // The leader carried off by someone else: go after the carrier.
            if (!lcold.CarriedBy.IsNone && table.TryResolveNext(lcold.CarriedBy, out int ks) && table.Cold(ks) is { Medical.Dead: false } kcold && kcold.Faction != town.Owner)
            {
                world.GiveOrder(c, TaskType.FocusedMeleeAttack, target: lcold.CarriedBy);
                continue;
            }
            if (!cold.Carrying.IsNone) continue;

            // The patrol's downed outside town, leader first: bandaged first by whoever has a kit near, then carried home.
            if (RescueDowned(world, town, id, c, pos, cold, p.Leader, rescuerAssigned)) continue;
            foreach (ulong other in p.Members)
                if (other != id && RescueDowned(world, town, id, c, pos, cold, other, rescuerAssigned)) break;
        }
    }

    /// <summary>
    /// Picks up one of the patrol's own knocked out on the road and carries them home, once nobody is bandaging them; true when the guard took
    /// them up.
    /// </summary>
    bool RescueDowned(World world, PlayerTown town, ulong id, CharacterId c, Vector3 pos, CharacterCold cold, ulong downed, HashSet<ulong> rescuerAssigned)
    {
        if (rescuerAssigned.Contains(downed)) return false;
        var table = world.Characters;
        var dc = world.LastingIds.Find(new LastingId(downed));
        if (dc.IsNone || !table.TryResolveNext(dc, out int ds) || !table.Next[ds].Alive) return false;
        if (table.Cold(ds) is not { Medical: { Dead: false, Incapacitated: true }, CarriedBy.IsNone: true, IsImprisoned: false } dcold) return false;
        var dpos = table.Next[ds].Position;
        if (InTown(world, dpos, town) || Vector3.DistanceSquared(pos, dpos) > 1200f * 1200f || dcold.InCombat) return false;
        bool needsAid = Meitou.Simulation.FirstAid.FirstAidSystem.NeedsFirstAid(world, dcold);
        if (needsAid && !_treatRetry.ContainsKey(downed) && !_kitTrips.ContainsKey(id) && Vector3.DistanceSquared(pos, dpos) <= 450f * 450f
            && cold.Inventory is { } inv && HasFirstAidKit(inv)) return true;   // bandaged first (StepCaravanFirstAid)
        rescuerAssigned.Add(downed);
        EnqueueOrderForChar(world, c, new PickUpOrder([c], dc) { Tick = world.Tick + 1 });
        Log($"{town.Name}: road guard {cold.Name} carries {dcold.Name} home");
        return true;
    }

    /// <summary>
    /// Pays Patrol leaders and Road guards their day's wage at a day change, from the player's money into their squad's purse.
    /// </summary>
    void PayRoadPatrols(World world)
    {
        var table = world.Characters;
        foreach (var (id, key, leader) in _patrolLeaders.Select(p => (p.Key, p.Value, true)).Concat(_roadGuards.Select(g => (g.Key, g.Value, false))).ToList())
        {
            if (!_residents.TryGetValue(id, out var r)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (!ShouldFiefdomPay(world, id)) continue;
            int wage = PatrolDailyWageOf(key);
            var pay = PayOf(id);
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, key, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) TownOf(key).Tell(world.GameHours, $"{r.Name} was paid and is back on road patrol");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(key).Tell(world.GameHours, pay.Unpaid == 1, $"{r.Name} left the town: unpaid 1 day running", $"{r.Name} left the town: unpaid {pay.Unpaid} days running");
                if (leader) StopPatrolLeader(world, id);
                else StopRoadGuard(world, id);
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid)) TownOf(key).Tell(world.GameHours, $"{r.Name} went unpaid and stopped working");
        }
    }

    /// <summary>
    /// Starts the patrol job the chooser picked: the leader stands ready and <see cref="DrivePatrol"/> walks them.
    /// </summary>
    void StartPatrolLeader(World world, int slot, int jobIndex)
    {
        if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold || PatrolLedBy(cold.LastingId.Value) is not { } p || !OnDuty(p)) return;
        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)PatrolRow, TaskSource.Job)
        {
            Job = jobIndex,
            Mode = SpeedMode.Walk,
        });
    }

    sealed class PatrolJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            if (system.PatrolLedBy(cold.LastingId.Value) is not { } p || !system.OnDuty(p)) return DecisionCheck.No("no patrol on duty");
            if (cold.Running is { Row: (TaskType)PatrolRow, Source: TaskSource.Job } run && run.Job == jobIndex) return DecisionCheck.Runs;
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int jobIndex) => system.StartPatrolLeader(world, slot, jobIndex);
    }

    void WritePatrols(BinaryWriter w)
    {
        w.Write(_patrolLeaders.Count);
        foreach (var (id, key) in _patrolLeaders)
        {
            w.Write(id);
            w.Write(key);
        }
        w.Write(_roadGuards.Count);
        foreach (var (id, key) in _roadGuards)
        {
            w.Write(id);
            w.Write(key);
        }
        w.Write(_patrols.Count);
        foreach (var p in _patrols)
        {
            w.Write(p.Town);
            w.Write(p.Number);
            w.Write(p.Leader);
            w.Write(p.WaitsForLeader);
            w.Write(p.RoadLead);
            w.Write(p.Road);
            w.Write((byte)p.Stage);
            w.Write((byte)p.Resume);
            w.Write(p.LegStarted);
            w.Write(p.LastLeg);
            w.Write(p.LegShift);
            w.Write(p.Deadline);
            w.Write(p.Members.Count);
            foreach (ulong m in p.Members)
            {
                w.Write(m);
                w.Write(p.Pinned.Contains(m));
            }
        }
        w.Write(_benchedRoadGuards.Count);
        foreach (ulong id in _benchedRoadGuards) w.Write(id);
        w.Write(_patrolsStayOut.Count);
        foreach (string key in _patrolsStayOut) w.Write(key);
    }

    void ReadPatrols(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--) _patrolLeaders[r.ReadUInt64()] = r.ReadString();
        for (int n = r.ReadInt32(); n > 0; n--) _roadGuards[r.ReadUInt64()] = r.ReadString();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var p = new Patrol { Town = r.ReadString(), Number = r.ReadInt32() };
            p.Leader = r.ReadUInt64();
            p.WaitsForLeader = r.ReadBoolean();
            p.RoadLead = r.ReadUInt64();
            p.Road = r.ReadString();
            p.Stage = (PatrolStage)r.ReadByte();
            p.Resume = (PatrolStage)r.ReadByte();
            p.LegStarted = r.ReadDouble();
            p.LastLeg = r.ReadDouble();
            p.LegShift = r.ReadInt64();
            p.Deadline = r.ReadDouble();
            for (int m = r.ReadInt32(); m > 0; m--)
            {
                ulong id = r.ReadUInt64();
                p.Members.Add(id);
                if (r.ReadBoolean()) p.Pinned.Add(id);
            }
            _patrols.Add(p);
        }
        for (int n = r.ReadInt32(); n > 0; n--) _benchedRoadGuards.Add(r.ReadUInt64());
        for (int n = r.ReadInt32(); n > 0; n--) _patrolsStayOut.Add(r.ReadString());
        SortPatrols();
    }

    void ClearPatrols()
    {
        _patrolLeaders.Clear();
        _roadGuards.Clear();
        _patrols.Clear();
        _benchedRoadGuards.Clear();
        _patrolsStayOut.Clear();
        _seedThreats = true;
    }

    void HashPatrols(ref StateHasher hasher)
    {
        foreach (var (id, key) in _patrolLeaders)
        {
            hasher.Add(id + 3001);
            hasher.Add(Rng.StableHash(key));
        }
        foreach (var (id, key) in _roadGuards)
        {
            hasher.Add(id + 3002);
            hasher.Add(Rng.StableHash(key));
        }
        foreach (var p in _patrols)
        {
            hasher.Add(Rng.StableHash(p.Town) + 3003);
            hasher.Add(p.Number);
            hasher.Add(p.Leader);
            hasher.Add(p.WaitsForLeader ? 1 : 0);
            hasher.Add(p.RoadLead);
            hasher.Add(Rng.StableHash(p.Road));
            hasher.Add((int)p.Stage);
            hasher.Add((int)p.Resume);
            hasher.Add(double.IsNaN(p.LegStarted) ? -1 : (long)(p.LegStarted * 100));
            hasher.Add((long)(p.LastLeg * 100));
            hasher.Add(p.LegShift);
            hasher.Add((long)(p.Deadline * 100));
            foreach (ulong m in p.Members)
            {
                hasher.Add(m);
                hasher.Add(p.Pinned.Contains(m) ? 1 : 0);
            }
        }
        foreach (ulong id in _benchedRoadGuards) hasher.Add(id + 3004);
        foreach (string key in _patrolsStayOut) hasher.Add(Rng.StableHash(key) + 3005);
    }

    #endregion
}
