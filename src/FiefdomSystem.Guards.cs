using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.World;
using Meitou.Simulation;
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

namespace Fiefdom;

/// <summary>
/// Who lives in a building of a Fiefdom town.
/// </summary>
public enum Living : byte
{
    /// <summary>Nobody the town places.</summary>
    Nobody,

    /// <summary>Settlers, one per bed.</summary>
    Residents,

    /// <summary>The town's guards, one per bed.</summary>
    Guards,

    /// <summary>Travelling visitors staying the night in an open public building.</summary>
    Guests,
}

/// <summary>
/// Sets who lives in the player's building <paramref name="Site"/>: residents, guards or nobody the town places. Refused while the other kind
/// still lives there.
/// </summary>
public sealed record SetLiving(string Site, Living Living) : SimCommand;

/// <summary>
/// Sets a guardhouse's duty: watching the gates (<paramref name="Gate"/>) or patrolling the town.
/// </summary>
public sealed record SetDuty(string Site, bool Gate) : SettlerCommand;

/// <summary>
/// Sends one guard back to live as a resident (in a home with a free bed).
/// </summary>
public sealed record ReleaseGuard(CharacterId Character) : SettlerCommand;

/// <summary>
/// Appoints <paramref name="Character"/> as the guard captain of <paramref name="Town"/> (or clears the captain when <see cref="CharacterId.None"/>).
/// </summary>
public sealed record AppointCaptain(int Town, CharacterId Character) : SettlerCommand;

/// <summary>
/// One guardhouse of a town: its building, its beds, its duty and the guard squads living there (Fiefdom's own plus any lent guard squads).
/// </summary>
sealed class Guardhouse
{
    public required BuildSite Site { get; init; }
    public required int Beds { get; init; }
    public required bool Gate { get; init; }
    public Squad? OwnSquad { get; set; }
    public List<Squad> Squads { get; } = [];
    public int Members { get; set; }
    public int BedUsers { get; set; }
    public int Free => Math.Max(0, Beds - BedUsers);
}

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The guard squads' packages. Patrolling the town is Fiefdom's own (in Fiefdom.mod: the game's town guard day with "Patrol hometown" by
    /// day, first aid, fighting inside the town, bed at night); without Fiefdom's data the game's "Guard town no shifts 24hr", which stands guard
    /// in the guardhouse by day instead. Watching the gates is the game's "Gate guard -no turrets" (the leader mans a gate, the others stand guard
    /// in town; fighting inside the town, first aid, alarms).
    /// </summary>
    public const string OwnPatrolPackage = "4-Fiefdom.mod", GamePatrolPackage = "62853-rebirth.mod", GatePackage = "52279-rebirth.mod";

    /// <summary>
    /// The package patrol guards run: Fiefdom's own when its data is loaded, else the game's.
    /// </summary>
    string PatrolPackage => _data.Db.Find(OwnPatrolPackage) is not null ? OwnPatrolPackage : GamePatrolPackage;

    /// <summary>
    /// A guard squad's tag value starts with this, then its guardhouse's building id.
    /// </summary>
    const string GuardTag = "guards:";

    /// <summary>
    /// A guard line's legacy key prefix (pre-0.6.1 per-guardhouse line).
    /// </summary>
    public const string GuardLine = "guards|";

    /// <summary>
    /// Town-wide Patrol guards Work tab line prefix (<c>patrol-guards|&lt;town key&gt;</c>).
    /// </summary>
    public const string PatrolGuardLine = "patrol-guards|";

    /// <summary>
    /// Per-gate Gate guards Work tab line prefix (<c>gate-guards|&lt;gate site id&gt;</c>).
    /// </summary>
    public const string GateGuardLine = "gate-guards|";

    /// <summary>
    /// Fiefdom's claimed job row for standing on flanking guard duty inside a finished wall gate. Permanent: never renumber.
    /// </summary>
    public const int GateGuardRow = 7324;

    /// <summary>
    /// Maximum gate guards assigned to a single finished wall gate (two flanking left, two flanking right on the inside).
    /// </summary>
    public const int GuardsPerGate = 4;

    /// <summary>
    /// Active on-shift gate-guard flanking posts by lasting id (not saved; rebuilt while on shift so <see cref="GateGuardRow"/> holds the post
    /// without <c>Patrol hometown</c> pulling gate guards away).
    /// </summary>
    readonly Dictionary<ulong, (Vector3 Spot, float OutYaw)> _gatePostActive = [];

    /// <summary>
    /// Patrol guards by lasting id -> town key (saved from format 29).
    /// </summary>
    readonly SortedDictionary<ulong, string> _patrolGuards = [];

    /// <summary>
    /// Gate guards by lasting id -> (town key, gate site id) (saved from format 29).
    /// </summary>
    readonly SortedDictionary<ulong, (string Town, string Gate)> _gateGuards = [];

    /// <summary>
    /// Whether a resident is a town guard (patrol guard or gate guard).
    /// </summary>
    bool IsGuard(ulong id) => _patrolGuards.ContainsKey(id) || _gateGuards.ContainsKey(id);

    /// <summary>
    /// Whether a resident is assigned as a gate guard.
    /// </summary>
    bool IsGateGuard(ulong id) => _gateGuards.ContainsKey(id);

    /// <summary>
    /// Every living guard squad in <paramref name="town"/> (both barracks-housed and resident-housed guards, plus lent guard squads), sorted by id.
    /// </summary>
    List<Squad> AllGuardSquads(World world, PlayerTown town)
    {
        var list = new List<Squad>();
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Faction != world.Player.Faction || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (!tag.StartsWith(GuardTag, StringComparison.Ordinal)) continue;
            string siteId = tag[GuardTag.Length..];
            if (world.Buildings.Find(siteId) is not { } site || TownOf(world, site) != town.Number) continue;
            list.Add(squad);
        }
        list.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return list;
    }

    /// <summary>
    /// Complete, standing player-owned wall gates in <paramref name="town"/>, sorted deterministically by building id.
    /// </summary>
    List<BuildSite> FinishedGates(World world, PlayerTown town)
    {
        var list = new List<BuildSite>();
        foreach (var site in world.Buildings.All)
        {
            if (!site.Complete || site.Destroyed || site.Ruined || site.Owner != world.Player.Faction) continue;
            if (!GateRecords.Contains(site.Record) || TownOf(world, site) != town.Number) continue;
            list.Add(site);
        }
        list.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return list;
    }

    /// <summary>
    /// Sets who lives in a building, when it is the player's, stands in a Fiefdom town and can take rules. Turning a home with residents into a
    /// guardhouse, or a guardhouse with guards into anything else, is refused with a message.
    /// </summary>
    void Apply(World world, SetLiving command)
    {
        if (OwnedInTown(world, command.Site) is not { } site || !RuleRecords.Contains(site.Record)) return;

        var rules = _rules.GetValueOrDefault(site.Id);
        bool guards = (rules & BuildingRule.Guards) != 0;
        if (guards && command.Living != Living.Guards && GuardSquadsOf(world, site.Id).Any(s => LivingIn(world, s) > 0))
        {
            world.Post($"Guards still live in the {site.Name}: take them off in the Fiefdom window's Work tab first.");
            return;
        }
        // Residents away from the home's squad (a caravan's road squad, a shop's squad) still live there: changing the house under them would make
        // them guards on top of their own role, or leave them a home that is no longer one.
        if (command.Living != Living.Residents
            && (HomeSquadOf(world, site.Id) is { } home && LivingIn(world, home) > 0 || _residents.Values.Any(r => r.Home == site.Id)))
        {
            world.Post($"Residents still live in the {site.Name}: it can change once they have moved out.");
            return;
        }

        rules &= ~(BuildingRule.Residents | BuildingRule.Guards | BuildingRule.Guests);
        if (command.Living == Living.Residents) rules |= BuildingRule.Residents;
        if (command.Living == Living.Guards) rules |= BuildingRule.Guards;
        else rules &= ~BuildingRule.GateDuty;
        if (command.Living == Living.Guests) rules |= BuildingRule.Guests;
        if (rules == BuildingRule.None) _rules.Remove(site.Id);
        else _rules[site.Id] = rules;
        _dirty = true;
    }

    /// <summary>
    /// The living members of a squad.
    /// </summary>
    static int LivingIn(World world, Squad squad) => squad.Members.Count(m => world.Characters.IsAlive(m));

    /// <summary>
    /// The living non-robot members of a squad (those who need a bed).
    /// </summary>
    static int LivingBedUsersIn(World world, Squad squad)
    {
        int count = 0;
        var table = world.Characters;
        foreach (var m in squad.Members)
            if (table.TryResolveNext(m, out int slot) && table.Next[slot].Alive && table.Cold(slot) is { } cold && !IsRobot(cold)) count++;
        return count;
    }

    /// <summary>
    /// The squad the mod made for a home, if any.
    /// </summary>
    static Squad? HomeSquadOf(World world, string site) => TaggedSquad(world, HomeTag + site);

    /// <summary>
    /// Every living guard squad housed in a guardhouse (Fiefdom's own plus any lent guard squads), sorted deterministically by squad id.
    /// </summary>
    static List<Squad> GuardSquadsOf(World world, string site)
    {
        string tag = GuardTag + site;
        var list = new List<Squad>();
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && squad.Faction == world.Player.Faction && squad.ModTags.TryGetValue(ModId, out string? t) && t == tag) list.Add(squad);
        list.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return list;
    }

    /// <summary>
    /// Fiefdom's own (non-lent) guard squad for a guardhouse, if any.
    /// </summary>
    Squad? GuardSquadOf(World world, string site) => GuardSquadsOf(world, site).FirstOrDefault(s => !IsLentSquad(s.Id));

    /// <summary>
    /// The living squad of the player's faction carrying the mod's tag <paramref name="tag"/>.
    /// </summary>
    static Squad? TaggedSquad(World world, string tag)
    {
        foreach (var squad in world.Squads.All)
            if (!squad.Dead && squad.Faction == world.Player.Faction && squad.ModTags.TryGetValue(ModId, out string? t) && t == tag) return squad;
        return null;
    }

    /// <summary>
    /// The town's guardhouses: its complete buildings guards live in, each with its complete beds, its duty and its squad.
    /// </summary>
    List<Guardhouse> Guardhouses(World world, PlayerTown town)
    {
        var houses = new List<Guardhouse>();
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guards) == 0 || world.Buildings.Find(id) is not { Complete: true, Destroyed: false, Ruined: false } site) continue;
            if (TownOf(world, site) != town.Number) continue;
            var house = new Guardhouse { Site = site, Beds = BedsIn(world, id), Gate = (rules & BuildingRule.GateDuty) != 0 };
            foreach (var squad in GuardSquadsOf(world, id))
            {
                house.Squads.Add(squad);
                if (house.OwnSquad is null && !IsLentSquad(squad.Id)) house.OwnSquad = squad;
                house.Members += LivingIn(world, squad);
                house.BedUsers += LivingBedUsersIn(world, squad);
                GiveTownSquadOptions(world, squad, IsLentSquad(squad.Id) ? "lent guard" : "guard");
            }
            houses.Add(house);
        }
        return houses;
    }

    /// <summary>
    /// Town squads (guards, residents, merchants) already sent their own squad AI options this session (the command lands on the next tick, so
    /// the squad still reads as unset until then).
    /// </summary>
    readonly HashSet<int> _squadOptionsSent = [];

    /// <summary>
    /// Gives a town squad its own squad AI options (<see cref="GuardOptions"/>) once, if unset or outdated and this game has them.
    /// Resident squads keep Ditch on so workers clear leftover crops and resources into town stock; guards and merchants keep Ditch off.
    /// </summary>
    void GiveTownSquadOptions(World world, Squad squad, string kind)
    {
        bool allowDitch = kind is "resident" or "lent resident";
        if (_player is null || !GuardOptions.NeedsUpdate(squad, allowDitch) || !_squadOptionsSent.Add(squad.Id)) return;
        if (GuardOptions.Command(squad.Id, ModId, world.Tick, allowDitch) is not { } command) return;

        _player.Inputs(world, [command]);
        Log($"{kind} squad {squad.Id}: given its own squad options (no sitting, no sleeping in other beds, {(allowDitch ? "ditching to town stock on" : "no ditching to storage")})");
    }

    /// <summary>
    /// How many complete beds stand in a building.
    /// </summary>
    int BedsIn(World world, string building)
    {
        int beds = 0;
        foreach (var site in world.Buildings.All)
            if (site.Parent == building && site.Complete && !site.Destroyed && !IsBedForbidden(site.Id)
                && world.Fixtures.Find(site.Id + "@bed0") is { Kind: Meitou.Simulation.Locks.FixtureKind.Bed }) beds++;
        return beds;
    }

    /// <summary>
    /// The guard squad homed at <paramref name="homeSite"/> (a <c>Guards</c> barracks or a <c>Residents</c> house), made when it has none:
    /// not led by the player, run by the AI on the patrol guard package, outside the faction's size count and squad limit, with its own purse.
    /// </summary>
    Squad? GuardSquad(World world, PlayerTown town, BuildSite homeSite)
    {
        if (GuardSquadOf(world, homeSite.Id) is { } known) return known;
        if (_ai is null || _player is null) return null;

        var squad = SquadManagement.NewSquad(world, _data.Db, homeSite.Position, "Fiefdom");
        squad.Name = $"{town.Name} guards";
        squad.ModTags[ModId] = GuardTag + homeSite.Id;
        string package = PatrolPackage;
        List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(package) is not null) ai.Add(new ChangeAi(squad.Id, package) { Tick = world.Tick });
        else Log($"the guards' package {package} is not in the game data; guards get none");
        ai.Add(new SetSquadHome(squad.Id, homeSite.Id) { Tick = world.Tick });
        _ai.Inputs(world, ai);
        _player.Inputs(world, [new SetSquadUncounted(squad.Id, true, ModId) { Tick = world.Tick }, new SetSquadPurse(squad.Id, true, ModId) { Tick = world.Tick }]);
        GiveTownSquadOptions(world, squad, "guard");
        Log($"{town.Name}: guard squad {squad.Id} made for the {homeSite.Name} ({homeSite.Id})");
        return squad;
    }

    /// <summary>
    /// Picks where a guard should live in <paramref name="town"/>: a <c>Lives here: Guards</c> building with a free bed first (preferred guard-only
    /// barracks capacity), falling back to their current <c>Lives here: Residents</c> home, or any <c>Residents</c> home with a free bed.
    /// </summary>
    BuildSite? PickGuardHome(World world, PlayerTown town, string currentHome, bool robot)
    {
        var barracks = Guardhouses(world, town);
        var pickedBarracks = robot
            ? barracks.OrderBy(h => h.Members).FirstOrDefault()
            : barracks.FirstOrDefault(h => h.Free > 0);
        if (pickedBarracks is not null) return pickedBarracks.Site;

        if (!string.IsNullOrEmpty(currentHome)
            && (_rules.GetValueOrDefault(currentHome) & (BuildingRule.Guards | BuildingRule.Residents)) != 0
            && world.Buildings.Find(currentHome) is { Complete: true, Destroyed: false, Ruined: false } cur
            && TownOf(world, cur) == town.Number)
            return cur;

        var homes = Homes(world, town);
        var pickedHome = robot
            ? homes.OrderBy(h => h.Members).FirstOrDefault()
            : homes.FirstOrDefault(h => h.Free > 0);
        return pickedHome?.Site;
    }

    /// <summary>
    /// Applies a guard command, or a line command on a guard line; false when it is neither.
    /// </summary>
    bool ApplyGuard(World world, SettlerCommand command)
    {
        switch (command)
        {
            case SetDuty duty:
                SetGuardDuty(world, duty);
                return true;
            case ReleaseGuard release:
                if (ResidentLasting(world, release.Character) is var rid and not 0 && IsGuard(rid) && FindTown(world, _residents[rid].Town) is { } rtown)
                    Release(world, rtown, rid);
                return true;
            case AddWorker add when add.Line.StartsWith(PatrolGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } ptown || !IsFiefdom(world, ptown) || KeyOf(ptown) is not { } pkey) return true;
                ulong pid = add.Character.IsNone ? IdleResidents(world, pkey).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (pid == 0 || _residents[pid].Town != pkey || IsGuard(pid)) return true;
                EnlistGuard(world, ptown, pkey, pid, gateId: null);
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(PatrolGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rpt || !IsFiefdom(world, rpt) || KeyOf(rpt) is not { } rpkey) return true;
                foreach (ulong gid in _patrolGuards.Where(p => p.Value == rpkey).Select(p => p.Key).Reverse().ToList())
                {
                    if (!CanLeaveOrEvict(world, gid)) continue;
                    Release(world, rpt, gid);
                    break;
                }
                return true;
            case AddWorker add when add.Line.StartsWith(GateGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } gtown || !IsFiefdom(world, gtown) || KeyOf(gtown) is not { } gkey) return true;
                string gateId = add.Line[GateGuardLine.Length..];
                if (_gateGuards.Count(p => p.Value.Town == gkey && p.Value.Gate == gateId) >= GuardsPerGate) return true;
                if (world.Buildings.Find(gateId) is not { Complete: true, Destroyed: false, Ruined: false } gsite
                    || !GateRecords.Contains(gsite.Record) || TownOf(world, gsite) != gtown.Number) return true;
                ulong ggid = add.Character.IsNone ? IdleResidents(world, gkey).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (ggid == 0 || _residents[ggid].Town != gkey || IsGuard(ggid)) return true;
                EnlistGuard(world, gtown, gkey, ggid, gateId);
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(GateGuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rgt || !IsFiefdom(world, rgt) || KeyOf(rgt) is not { } rgkey) return true;
                string rGateId = remove.Line[GateGuardLine.Length..];
                foreach (ulong gid in _gateGuards.Where(p => p.Value.Town == rgkey && p.Value.Gate == rGateId).Select(p => p.Key).Reverse().ToList())
                {
                    if (!CanLeaveOrEvict(world, gid)) continue;
                    Release(world, rgt, gid);
                    break;
                }
                return true;
            case AddWorker add when add.Line.StartsWith(GuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? IdleResidents(world, key).FirstOrDefault() : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || IsGuard(id)) return true;
                EnlistGuard(world, town, key, id, gateId: null);
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(GuardLine, StringComparison.Ordinal):
                if (world.Buildings.FindTown(remove.Town) is not { } rt || !IsFiefdom(world, rt)) return true;
                if (GuardSquadOf(world, remove.Line[GuardLine.Length..]) is not { } squad) return true;
                var table = world.Characters;
                for (int i = squad.Members.Count - 1; i >= 0; i--)
                {
                    if (!table.TryResolveNext(squad.Members[i], out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { LastingId.IsNone: false } cold) continue;
                    if (_residents.ContainsKey(cold.LastingId.Value)) Release(world, rt, cold.LastingId.Value);
                    break;
                }
                return true;
        }
        return false;
    }

    /// <summary>
    /// Makes a resident a patrol guard (<paramref name="gateId"/> null) or a gate guard at <paramref name="gateId"/>.
    /// Prefers a free bed in a <c>Lives here: Guards</c> building; otherwise keeps their existing <c>Residents</c> bed.
    /// </summary>
    void EnlistGuard(World world, PlayerTown town, string key, ulong id, string? gateId)
    {
        if (_player is null || !_residents.TryGetValue(id, out var r)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone) return;
        bool robot = world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold && IsRobot(cold);
        var homeSite = PickGuardHome(world, town, r.Home, robot);
        if (homeSite is null)
        {
            world.Post($"No home or guardhouse bed available for {r.Name}.");
            return;
        }
        if (GuardSquad(world, town, homeSite) is not { } squad) return;

        ClearOtherRoles(world, id);
        if (!MoveTo(world, c, squad))
        {
            Log($"{town.Name}: {r.Name} could not join the guards (squad {squad.Id} full?)");
            return;
        }
        _patrolGuards.Remove(id);
        _gateGuards.Remove(id);
        if (gateId is not null) _gateGuards[id] = (key, gateId);
        else _patrolGuards[id] = key;
        _residents[id] = r with { Home = homeSite.Id };

        string roleLabel = gateId is not null
            ? $"the gate guards at {NameOfSite(world, gateId)}"
            : "the patrol guards";
        TownOf(key).Tell(world.GameHours, $"{r.Name} joined {roleLabel}");
        Log($"{town.Name}: {r.Name} joined {roleLabel} (housed at {homeSite.Name} {homeSite.Id}, squad {squad.Id})");
        _dirty = true;
    }

    /// <summary>
    /// Moves one of the player's characters into another of the player's squads with the game's own squad move (the squad screen's drag). The
    /// game moves only between squads the player leads, so an independent squad at either end is led for that one move and independent again
    /// at once (only its independence changes; its AI, home and minds stay). True when the character is in <paramref name="to"/> after.
    /// </summary>
    bool MoveTo(World world, CharacterId c, Squad to, int index = -1)
    {
        var table = world.Characters;
        if (_player is null || _ai is null || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) return false;
        if (world.Squads.Find(cold.SquadId) is not { } from) return false;
        var flipped = new[] { from, to }.Where(s => s.Independent).Distinct().ToList();
        if (flipped.Count > 0) _ai.Inputs(world, [.. flipped.Select(s => (SimCommand)new SetSquadAutonomy(s.Id, true, Independent: false, Owner: ModId) { Tick = world.Tick })]);
        _player.Inputs(world, [new MoveToSquadCommand(c, to.Id, index) { Tick = world.Tick }]);
        if (flipped.Count > 0) _ai.Inputs(world, [.. flipped.Select(s => (SimCommand)new SetSquadAutonomy(s.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick })]);
        return table.TryResolveNext(c, out slot) && table.Cold(slot)?.SquadId == to.Id;
    }

    /// <summary>
    /// Sends a guard back to live as a resident: if they already live in a <c>Residents</c> home, they simply rejoin that home's squad;
    /// if they live in a <c>Guards</c> barracks, they move to the first <c>Residents</c> home with a free bed (or any home for a robot).
    /// </summary>
    void Release(World world, PlayerTown town, ulong id)
    {
        if (_player is null || !CanLeaveOrEvict(world, id)) return;
        var r = _residents[id];
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone) return;
        bool robot = world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold && IsRobot(cold);
        var homes = Homes(world, town);
        var home = homes.Find(h => h.Site.Id == r.Home)
            ?? (robot ? homes.OrderBy(h => h.Members).FirstOrDefault() : homes.FirstOrDefault(h => h.Free > 0));
        if (home is null || HomeSquad(world, town, home) is not { } homeSquad)
        {
            world.Post(robot
                ? $"{r.Name} has no home to go back to: mark a building for residents first."
                : $"{r.Name} has no free bed in a home to go back to: build a bed in a building residents live in.");
            return;
        }
        string guardHome = r.Home;
        if (!MoveTo(world, c, homeSquad)) return;
        if (world.Characters.TryResolveNext(c, out int moved) && world.Characters.Cold(moved) is { } mover)
            HandInGuardUniform(world, mover, guardHome, r.Town);
        _patrolGuards.Remove(id);
        _gateGuards.Remove(id);
        _gatePostActive.Remove(id);
        _patrolWalks.Remove(id);
        if (world.Characters.TryResolveNext(c, out int rslot) && world.Characters.Cold(rslot) is { } rcold)
            DropGateGuardJob(world, rslot, rcold);
        _residents[id] = r with { Home = home.Site.Id };
        _pay.Remove(id);
        TownOf(r.Town).Tell(world.GameHours, $"{r.Name} left the guards and lives in the {home.Site.Name}");
        Log($"{town.Name}: {r.Name} left the guards for the {home.Site.Name} ({home.Site.Id})");
        _dirty = true;
    }

    /// <summary>
    /// Legacy guardhouse duty toggle (retired: finished wall gates now produce their own Gate guards lines).
    /// </summary>
    void SetGuardDuty(World world, SetDuty duty)
    {
        if (OwnedInTown(world, duty.Site) is not { } site) return;
        if ((_rules.GetValueOrDefault(site.Id) & BuildingRule.GateDuty) != 0)
        {
            _rules[site.Id] &= ~BuildingRule.GateDuty;
            _dirty = true;
        }
    }

    /// <summary>
    /// At a day change: every guard is paid the guard's daily wage from the player's money into their squad's purse, in lasting-id order while
    /// the money lasts. Three day changes unpaid in a row and a guard leaves the town. Adds to each town's bill.
    /// </summary>
    void PayGuards(World world)
    {
        long wage = FiefdomSettings.Current.GuardWagePerDay;
        var table = world.Characters;
        foreach (var (id, r) in _residents.ToList())
        {
            if (!IsGuard(id) || !ShouldFiefdomPay(world, id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { IsPlayer: true } cold) continue;
            var pay = PayOf(id);
            if (wage <= 0) continue;
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, r.Town, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid) TownOf(r.Town).Tell(world.GameHours, $"{r.Name} was paid and the guards are content");
                continue;
            }
            if (shouldLeave)
            {
                TownOf(r.Town).Tell(world.GameHours, $"{r.Name} left the guards and the town: unpaid {pay.Unpaid} day{(pay.Unpaid == 1 ? "" : "s")} running");
                Log($"{r.Name}: guard unpaid {pay.Unpaid} day(s), leaving");
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else
            {
                TownOf(r.Town).Tell(world.GameHours, $"guard {r.Name} went unpaid ({pay.Unpaid} day{(pay.Unpaid > 1 ? "s" : "")})");
                Log($"{r.Name}: guard unpaid ({pay.Unpaid} day(s)), player has {world.Player.Money}");
            }
        }
    }

    /// <summary>
    /// Each patrol guard's next waypoint index in the town's building loop, by lasting id (not saved).
    /// </summary>
    readonly Dictionary<ulong, int> _patrolStep = [];

    /// <summary>
    /// Guards walking a leg Fiefdom's own patrol gave them (the on-shift loop, or an off-shift walk back to the guardhouse), by lasting id (not
    /// saved). That walk is an order the game counts as held, so without this a patrolling guard looked busy to every chore that looks for a
    /// free guard (caging, body clearing, first aid, fetching a kit, going to bed hurt) and was only ever free in the moment between two legs.
    /// Each entry is the leg's goal; the leg only counts while the guard's current order is still a move to that point, so any order that
    /// replaced it (the player's, another mod's, a hunt, a muster, a chore) counts as busy without every such place having to clear the entry.
    /// Taken off when the leg ends, or when a chore, a fight or a muster takes the guard.
    /// </summary>
    readonly Dictionary<ulong, Vector3> _patrolWalks = [];

    /// <summary>
    /// Whether a character holds an order other than a Fiefdom patrol leg: a player's or another mod's order, or another Fiefdom errand. Chores
    /// looking for a free guard skip these.
    /// </summary>
    bool HoldsOtherOrder(World world, int slot, ulong id)
    {
        if (!PlayerOrders.Holds(world, slot)) return false;
        if (!_patrolWalks.TryGetValue(id, out var leg)) return true;
        return world.Characters.Cold(slot)?.OrderQueue.Front is not { IsMove: true } front
            || Vector2.DistanceSquared(new(front.Point.X, front.Point.Z), new(leg.X, leg.Z)) > 25f;
    }

    /// <summary>
    /// Appoints or clears a town's guard captain. Any living player-faction character standing in the town may be appointed.
    /// </summary>
    void AppointGuardCaptain(World world, PlayerTown town, TownState state, CharacterId character, double now)
    {
        if (character.IsNone)
        {
            if (state.Captain != 0)
            {
                state.Captain = 0;
                state.Tell(now, "the town has no guard captain");
                Log($"{town.Name}: guard captain cleared");
                _dirty = true;
            }
            return;
        }
        var table = world.Characters;
        if (!table.TryResolveNext(character, out int slot) || !table.Next[slot].Alive
            || table.Cold(slot) is not { IsPlayer: true, Medical.Dead: false, LastingId.IsNone: false } cold) return;
        if (SquadRegistry.IsAnimal(cold)) return;
        if (!InTown(table.Next[slot].Position, town)) return;
        state.Captain = cold.LastingId.Value;
        state.Tell(now, $"{cold.Name} became guard captain");
        Log($"{town.Name}: {cold.Name} appointed guard captain");
        _dirty = true;
    }

    /// <summary>
    /// Computes the four symmetric flanking posts on the town side (inside) of <paramref name="gate"/> and the outward facing direction
    /// (away from the town centre): front-left, front-right, rear-left, rear-right, leaving the centre roadway clear and never crossing the leaf.
    /// </summary>
    static (Vector3[] Spots, Vector2 OutDir) GateFlankSpots(World world, PlayerTown town, BuildSite gate)
    {
        Fixture? door = null;
        foreach (var f in world.Fixtures.OfBuilding(gate.Id))
            if (f.Kind == FixtureKind.Door && (door is null || f.DoorIndex < door.DoorIndex)) door = f;

        Vector3 doorPos;
        Vector2 outDir;
        float halfWidth;
        if (door is not null && world.Fixtures.DoorSpotOf(door) is { } leaf)
        {
            doorPos = leaf.Centre with { Y = leaf.Foot };
            outDir = new Vector2(leaf.Normal.X, leaf.Normal.Z);
            halfWidth = MathF.Max(12f, leaf.HalfWidth);
        }
        else
        {
            doorPos = gate.Position;
            outDir = new Vector2(gate.Position.X, gate.Position.Z) - Centre(town);
            halfWidth = 20f;
        }
        outDir = outDir.LengthSquared() > 1e-4f ? Vector2.Normalize(outDir) : Vector2.UnitY;
        var fromTown = new Vector2(doorPos.X, doorPos.Z) - Centre(town);
        if (fromTown.LengthSquared() > 1f && Vector2.Dot(outDir, fromTown) < 0) outDir = -outDir;

        var inVec = new Vector3(-outDir.X, 0f, -outDir.Y);
        var rightVec = new Vector3(-outDir.Y, 0f, outDir.X);
        var spots = new Vector3[GuardsPerGate];
        spots[0] = doorPos + inVec * 18f - rightVec * (halfWidth + 8f);
        spots[1] = doorPos + inVec * 18f + rightVec * (halfWidth + 8f);
        spots[2] = doorPos + inVec * 30f - rightVec * (halfWidth + 14f);
        spots[3] = doorPos + inVec * 30f + rightVec * (halfWidth + 14f);
        return (spots, outDir);
    }

    /// <summary>
    /// Free regular beds inside <paramref name="buildingId"/> (excluding skeleton repair beds and beds reserved for healing).
    /// </summary>
    List<Fixture> FreeRegularBedsIn(World world, string buildingId)
    {
        var freeBeds = new List<Fixture>();
        foreach (var site in world.Buildings.All)
        {
            if (site.Parent != buildingId || !site.Complete || site.Destroyed || IsBedForbidden(site.Id)) continue;
            if (world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed, Occupant.IsNone: true } bed
                && bed.Bed.Function != Meitou.Data.World.TownBuildings.SkeletonBedFunction
                && !_bedHealing.ContainsValue(bed.Id)) freeBeds.Add(bed);
        }
        freeBeds.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return freeBeds;
    }

    /// <summary>
    /// Sends an off-shift guard to a free bed in their home building (barracks or resident home), or walks them home if no bed is free.
    /// </summary>
    void SendGuardOffShift(World world, CharacterId m, int slot, ulong id, CharacterCold cold, string homeId, Dictionary<string, List<Fixture>> bedCache)
    {
        var table = world.Characters;
        byte task = table.Next[slot].Task;
        if (task == (byte)CharacterTask.Sleep || PlayerOrders.Holds(world, slot) || OnErrand(id)) return;
        if (!IsRobot(cold))
        {
            if (FindFreeAssignedBed(world, id) is { } assigned)
            {
                world.GiveOrder(m, TaskType.UseBed, site: assigned.Id);
                return;
            }
            if (!string.IsNullOrEmpty(homeId))
            {
                if (!bedCache.TryGetValue(homeId, out var freeBeds))
                    bedCache[homeId] = freeBeds = FreeRegularBedsIn(world, homeId);
                for (int i = 0; i < freeBeds.Count; i++)
                {
                    var bed = freeBeds[i];
                    if (!IsBedAllowedFor(bed.Building, id)) continue;
                    freeBeds.RemoveAt(i);
                    world.GiveOrder(m, TaskType.UseBed, site: bed.Id);
                    return;
                }
            }
        }
        if (world.Buildings.Find(homeId) is { } homeSite
            && Vector2.Distance(new(table.Next[slot].Position.X, table.Next[slot].Position.Z),
                                new(homeSite.Position.X, homeSite.Position.Z)) > 80)
        {
            if (world.GiveOrder(m, TaskType.MoveCusOrdered, point: homeSite.Position).Verdict == OrderVerdict.Run) _patrolWalks[id] = homeSite.Position;
        }
    }

    /// <summary>
    /// Every five seconds: drives building-based patrol rounds for patrol guards and flanking formation posts for gate guards (turrets stay
    /// dedicated Work posts). Off-shift guards return to their home building (barracks if assigned, else their resident home) and sleep.
    /// Skips towns currently in an active raid muster.
    /// </summary>
    void StepGuardPatrols(World world)
    {
        if (world.Tick % 150 != 0) return;
        var table = world.Characters;
        bool isDay = OnShift(Shift.Day, world.GameHours);

        foreach (var (town, state) in LiveTowns(world))
        {
            if (_mustered.ContainsKey(state.Key)) continue;
            var bedCache = new Dictionary<string, List<Fixture>>(StringComparer.Ordinal);

            // Collect patrol waypoints across all complete buildings and gates in town, sorted deterministically by building id.
            var waypoints = new List<(string Id, Vector3 Pos)>();
            foreach (var site in world.Buildings.All)
            {
                if (!site.Complete || site.Destroyed || site.Ruined || site.Owner != world.Player.Faction) continue;
                if (!RuleRecords.Contains(site.Record) && !GateRecords.Contains(site.Record)) continue;
                if (TownOf(world, site) != town.Number) continue;
                waypoints.Add((site.Id, site.Position));
            }
            waypoints.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));

            // 1. Patrol guards (town-wide Patrol guards line + lent guard squads).
            var patrolHours = HoursOf(state.Key, PatrolGuardLine + state.Key);
            int patrolIdx = 0;
            foreach (var (id, tKey) in _patrolGuards)
            {
                if (tKey != state.Key) continue;
                int myIdx = patrolIdx++;
                if (!_residents.TryGetValue(id, out var res)) continue;
                var m = world.LastingIds.Find(new LastingId(id));
                if (m.IsNone || !table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold) continue;
                if (cold.InCombat || _treating.ContainsKey(id) || _kitTrips.ContainsKey(id) || _bedHealing.ContainsKey(id) || _corpseJobs.ContainsKey(id) || _captiveJobs.ContainsKey(id) || _hunts.ContainsKey(m)
                    || (_pay.TryGetValue(id, out var pay) && pay.Unpaid > 0))
                {
                    _patrolWalks.Remove(id);
                    continue;
                }

                bool onShift = patrolHours switch
                {
                    Hours.Day => isDay,
                    Hours.Night => !isDay,
                    Hours.TwoShifts => (myIdx % 2 == 0) == isDay,
                    _ => true,
                };
                if (!PlayerOrders.Holds(world, slot)) _patrolWalks.Remove(id);
                if (!onShift)
                {
                    SendGuardOffShift(world, m, slot, id, cold, res.Home, bedCache);
                    continue;
                }

                if (waypoints.Count == 0) continue;
                byte task = table.Next[slot].Task;
                if (task == (byte)CharacterTask.GoTo) continue;
                bool held = PlayerOrders.Holds(world, slot);
                if (task == (byte)CharacterTask.Sleep ? !held : held) continue;

                int step = _patrolStep.TryGetValue(id, out int prev)
                    ? (prev + 1) % waypoints.Count
                    : (int)(id % (ulong)waypoints.Count);
                _patrolStep[id] = step;
                if (world.GiveOrder(m, TaskType.MoveCusOrdered, point: waypoints[step].Pos).Verdict == OrderVerdict.Run) _patrolWalks[id] = waypoints[step].Pos;
            }

            // 2. Gate guards: hold GateGuardRow in a 2-left / 2-right flanking formation on the inside of their assigned gate, facing out.
            foreach (var gate in FinishedGates(world, town))
            {
                var assigned = new List<ulong>(GuardsPerGate);
                foreach (var (id, info) in _gateGuards)
                    if (info.Town == state.Key && info.Gate == gate.Id) assigned.Add(id);
                if (assigned.Count == 0) continue;

                var gateHours = HoursOf(state.Key, GateGuardLine + gate.Id);
                var (spots, outDir) = GateFlankSpots(world, town, gate);
                float outYaw = MathF.Atan2(outDir.X, outDir.Y);

                for (int idx = 0; idx < assigned.Count; idx++)
                {
                    ulong id = assigned[idx];
                    if (!_residents.TryGetValue(id, out var res)) continue;
                    var m = world.LastingIds.Find(new LastingId(id));
                    if (m.IsNone || !table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive) continue;
                    if (table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold) continue;
                    if (cold.InCombat || _treating.ContainsKey(id) || _kitTrips.ContainsKey(id) || _bedHealing.ContainsKey(id) || _corpseJobs.ContainsKey(id) || _captiveJobs.ContainsKey(id) || _hunts.ContainsKey(m)
                        || (_pay.TryGetValue(id, out var pay) && pay.Unpaid > 0))
                    {
                        _gatePostActive.Remove(id);
                        _patrolWalks.Remove(id);
                        if (cold.Running is { Row: (TaskType)GateGuardRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                        continue;
                    }

                    bool onShift = gateHours switch
                    {
                        Hours.Day => isDay,
                        Hours.Night => !isDay,
                        Hours.TwoShifts => (idx % 2 == 0) == isDay,
                        _ => true,
                    };
                    if (!PlayerOrders.Holds(world, slot)) _patrolWalks.Remove(id);
                    if (!onShift)
                    {
                        _gatePostActive.Remove(id);
                        if (cold.Running is { Row: (TaskType)GateGuardRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                        SendGuardOffShift(world, m, slot, id, cold, res.Home, bedCache);
                        continue;
                    }

                    var target = spots[idx % GuardsPerGate];
                    _gatePostActive[id] = (target, outYaw);
                    int jobIdx = cold.Jobs.FindIndex(j => j.Type == (TaskType)GateGuardRow);
                    if (jobIdx < 0)
                    {
                        cold.Jobs.Insert(0, new PermaJob((TaskType)GateGuardRow, gate.Id));
                        jobIdx = 0;
                    }

                    if (cold.Running is not { Row: (TaskType)GateGuardRow }) continue;
                    var pos = table.Next[slot].Position;
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(target.X, target.Z));
                    byte task = table.Next[slot].Task;
                    if (dist <= 12f)
                    {
                        if (task == (byte)CharacterTask.GoTo)
                            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)GateGuardRow, TaskSource.Job)
                            {
                                Job = jobIdx,
                                Mode = SpeedMode.Walk,
                            });
                        table.Next[slot].Yaw = outYaw;
                    }
                    else if (task != (byte)CharacterTask.GoTo)
                    {
                        TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)GateGuardRow, TaskSource.Job)
                        {
                            Job = jobIdx,
                            Point = target,
                            Mode = SpeedMode.Walk,
                        });
                    }
                }
            }
        }
    }

    /// <summary>
    /// Removes all patrol-guard and gate-guard tracking for <paramref name="id"/> and strips any lingering gate-post job from the character.
    /// </summary>
    void ClearGuardTracking(World world, ulong id)
    {
        _patrolGuards.Remove(id);
        _gateGuards.Remove(id);
        _patrolWalks.Remove(id);
        _gatePostActive.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            DropGateGuardJob(world, slot, cold);
    }

    static void DropGateGuardJob(World world, int slot, CharacterCold cold)
    {
        if (cold.Running is { Row: (TaskType)GateGuardRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            if (cold.Jobs[i].Type == (TaskType)GateGuardRow) cold.Jobs.RemoveAt(i);
    }

    sealed class GateGuardJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { Medical.Incapacitated: false, IsImprisoned: false, LastingId.IsNone: false } cold)
                return DecisionCheck.No("unavailable");
            if ((!system._gateGuards.ContainsKey(cold.LastingId.Value) && !system.HasCustomDuty(cold.LastingId.Value, CustomDutyKind.GuardGate))
                || !system._gatePostActive.ContainsKey(cold.LastingId.Value))
                return DecisionCheck.No("off gate duty");
            if (cold.Running is { Row: (TaskType)GateGuardRow, Source: TaskSource.Job } run && run.Job == jobIndex) return DecisionCheck.Runs;
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold
                || !system._gatePostActive.TryGetValue(cold.LastingId.Value, out var post)) return;
            var pos = world.Characters.Next[slot].Position;
            float dist = Vector2.Distance(new(pos.X, pos.Z), new(post.Spot.X, post.Spot.Z));
            TaskStart.Start(world, slot, new TaskRequest(dist > 12f ? CharacterTask.GoTo : CharacterTask.Idle, (TaskType)GateGuardRow, TaskSource.Job)
            {
                Job = jobIndex,
                Point = post.Spot,
                Mode = SpeedMode.Walk,
            });
        }
    }

    /// <summary>
    /// Once a game day: checks lent squads, releases gate guards whose gate is gone, relocates guards whose home building is gone,
    /// and gently moves resident-housed guards into free <c>Lives here: Guards</c> barracks beds when available.
    /// </summary>
    void CheckGuards(World world)
    {
        foreach (var lent in _lent.Values.ToList())
        {
            bool ok = world.Buildings.Find(lent.HomeSite) is { Complete: true, Destroyed: false, Ruined: false }
                && (lent.Role == LendRole.Guards
                    ? (_rules.GetValueOrDefault(lent.HomeSite) & (BuildingRule.Guards | BuildingRule.Residents)) != 0
                    : (_rules.GetValueOrDefault(lent.HomeSite) & BuildingRule.Residents) != 0);
            if (!ok) ReturnLentForBuilding(world, lent.HomeSite, "building gone");
        }

        // Release gate guards whose gate was dismantled or destroyed.
        foreach (var (id, info) in _gateGuards.ToList())
        {
            if (world.Buildings.Find(info.Gate) is { Complete: true, Destroyed: false, Ruined: false } gsite
                && GateRecords.Contains(gsite.Record)) continue;
            if (FindTown(world, info.Town) is { } gtown && _residents.TryGetValue(id, out var gr))
            {
                TownOf(info.Town).Tell(world.GameHours, $"{gr.Name} left the gate guards: the gate is gone");
                Release(world, gtown, id);
            }
            else
            {
                _gateGuards.Remove(id);
                _dirty = true;
            }
        }

        var table = world.Characters;
        foreach (var (id, r) in _residents.ToList())
        {
            if (!IsGuard(id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { IsPlayer: true } cold) continue;
            if (FindTown(world, r.Town) is not { } town) continue;

            var homeRules = _rules.GetValueOrDefault(r.Home);
            bool standing = world.Buildings.Find(r.Home) is { Complete: true, Destroyed: false, Ruined: false }
                && (homeRules & (BuildingRule.Guards | BuildingRule.Residents)) != 0;
            bool robot = IsRobot(cold);

            if (!standing)
            {
                var nextSite = PickGuardHome(world, town, "", robot);
                if (nextSite is not null && GuardSquad(world, town, nextSite) is { } nextSq && MoveTo(world, c, nextSq))
                {
                    _residents[id] = r with { Home = nextSite.Id };
                    _dirty = true;
                }
                else Release(world, town, id);
                continue;
            }

            // If this guard lives in a general Residents house and a dedicated Guards barracks has a free bed, prefer the barracks.
            if ((homeRules & BuildingRule.Guards) == 0 && !IsLentSquad(cold.SquadId) && !cold.InCombat
                && cold.Medical is { Incapacitated: false } && InTown(table.Next[slot].Position, town))
            {
                var barracks = Guardhouses(world, town);
                var picked = robot ? barracks.OrderBy(h => h.Members).FirstOrDefault() : barracks.FirstOrDefault(h => h.Free > 0);
                if (picked is not null && GuardSquad(world, town, picked.Site) is { } bSquad && MoveTo(world, c, bSquad))
                {
                    _residents[id] = r with { Home = picked.Site.Id };
                    Log($"{town.Name}: {r.Name} moved into guard barracks {picked.Site.Name} ({picked.Site.Id})");
                    _dirty = true;
                }
            }
        }
    }

    void WriteGuards(BinaryWriter w)
    {
        w.Write(_patrolGuards.Count);
        foreach (var (id, town) in _patrolGuards)
        {
            w.Write(id);
            w.Write(town);
        }
        w.Write(_gateGuards.Count);
        foreach (var (id, info) in _gateGuards)
        {
            w.Write(id);
            w.Write(info.Town);
            w.Write(info.Gate);
        }
    }

    void ReadGuards(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--) _patrolGuards[r.ReadUInt64()] = r.ReadString();
        for (int n = r.ReadInt32(); n > 0; n--) _gateGuards[r.ReadUInt64()] = (r.ReadString(), r.ReadString());
    }

    /// <summary>
    /// Migrates pre-format-29 saves where guards were identified only by living in a <see cref="BuildingRule.Guards"/> building.
    /// Clears the retired <see cref="BuildingRule.GateDuty"/> bit so old Gate-duty guardhouses become Patrol guards cleanly.
    /// </summary>
    void MigrateOldGuards()
    {
        foreach (var (id, r) in _residents)
            if ((_rules.GetValueOrDefault(r.Home) & BuildingRule.Guards) != 0)
                _patrolGuards[id] = r.Town;

        foreach (string siteId in _rules.Keys.ToList())
        {
            var rules = _rules[siteId];
            if ((rules & BuildingRule.GateDuty) != 0)
                _rules[siteId] = rules & ~BuildingRule.GateDuty;
        }
    }

    void HashGuards(ref StateHasher hasher)
    {
        foreach (var (id, town) in _patrolGuards)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(town) + 910);
        }
        foreach (var (id, info) in _gateGuards)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(info.Town) + 920);
            hasher.Add(Rng.StableHash(info.Gate) + 930);
        }
    }

    #region Corpse disposal (caged dead and bodies in town)

    sealed class CorpseJob
    {
        public CharacterId Corpse;
        public string CorpseName = "";
        public string? FurnaceId;
        public Vector3 DumpPoint;
        public bool PickedUp;
        public long WalkLimit;
    }

    readonly Dictionary<ulong, CorpseJob> _corpseJobs = [];
    readonly Dictionary<CharacterId, long> _corpseRetry = [];

    /// <summary>
    /// Town guards (and free jailors) clear dead bodies from town cages and off the ground inside town: into a complete Corpse Furnace when the
    /// town has one, otherwise carried outside the town perimeter and dropped so they decay normally.
    /// </summary>
    void StepCorpseDisposal(World world)
    {
        var table = world.Characters;

        // Prune expired retries.
        foreach (var (cid, until) in _corpseRetry.ToList())
            if (until <= world.Tick || !table.IsAlive(cid)) _corpseRetry.Remove(cid);

        // Advance active corpse disposal jobs.
        foreach (var (guardId, job) in _corpseJobs.ToList())
        {
            var gc = world.LastingIds.Find(new LastingId(guardId));
            if (gc.IsNone || !table.TryResolveNext(gc, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold
                || cold.InCombat || (_pay.TryGetValue(guardId, out var pay) && pay.Unpaid > 0))
            {
                _corpseJobs.Remove(guardId);
                continue;
            }
            if (_hunts.ContainsKey(gc) || (_residents.TryGetValue(guardId, out var hauler) && _mustered.ContainsKey(hauler.Town)))
            {
                // Taken by the captain's muster or a hunt: end the job now rather than let its walk run out and count against the body.
                if (cold.Carrying == job.Corpse && world.GiveOrder(gc, TaskType.PutDownObject, point: table.Next[slot].Position).Verdict != OrderVerdict.Run)
                    _carry?.LetGo(world, slot);
                _corpseJobs.Remove(guardId);
                continue;
            }

            if (!table.TryResolveNext(job.Corpse, out int bslot) || !table.Next[bslot].Alive
                || table.Cold(bslot) is not { Medical.Dead: true })
            {
                _corpseJobs.Remove(guardId);
                continue;
            }

            if (!job.PickedUp)
            {
                if (cold.Carrying == job.Corpse)
                {
                    job.PickedUp = true;
                    job.WalkLimit = world.Tick + 3600;
                    Vector3 dest = job.FurnaceId is { } f0 && world.Buildings.Find(f0) is { Complete: true, Destroyed: false } fs0
                        ? fs0.Position : job.DumpPoint;
                    world.GiveOrder(gc, TaskType.MoveCusOrdered, point: dest);
                    continue;
                }
                if (table.Cold(bslot) is { CarriedBy.IsNone: false })
                {
                    // Someone else picked the body up first.
                    _corpseJobs.Remove(guardId);
                    continue;
                }
                if (world.Tick > job.WalkLimit)
                {
                    if (PlayerOrders.Holds(world, slot)) world.Commands.Enqueue(new StopCommand([gc]) { Tick = world.Tick + 1 });
                    _corpseRetry[job.Corpse] = world.Tick + 900;
                    NoteReachFailure(world.Tick, job.Corpse, table.Next[bslot].Position, cold.Name, job.CorpseName);
                    _corpseJobs.Remove(guardId);
                }
                continue;
            }

            if (cold.Carrying != job.Corpse)
            {
                _corpseJobs.Remove(guardId);
                continue;
            }

            var pos = table.Next[slot].Position;
            if (job.FurnaceId is { } fid && world.Buildings.Find(fid) is { Complete: true, Destroyed: false } furnace)
            {
                if (Vector2.Distance(new(pos.X, pos.Z), new(furnace.Position.X, furnace.Position.Z)) <= 32f)
                {
                    if (_carry is not null
                        && CorpseDisposal.Feed(world, _carry, slot, furnace.Position, "Incinerated"))
                    {
                        Log($"{cold.Name}: incinerated corpse {job.CorpseName} in {furnace.Name}");
                    }
                    else
                    {
                        world.GiveOrder(gc, TaskType.PutDownObject, point: pos);
                    }
                    _corpseJobs.Remove(guardId);
                    continue;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    world.GiveOrder(gc, TaskType.MoveCusOrdered, point: furnace.Position);
            }
            else
            {
                if (Vector2.Distance(new(pos.X, pos.Z), new(job.DumpPoint.X, job.DumpPoint.Z)) <= 36f)
                {
                    var put = world.GiveOrder(gc, TaskType.PutDownObject, point: pos);
                    if (put.Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
                    Log($"{cold.Name}: dumped corpse {job.CorpseName} outside town");
                    _corpseJobs.Remove(guardId);
                    continue;
                }
                if (table.Next[slot].Task != (byte)CharacterTask.GoTo)
                    world.GiveOrder(gc, TaskType.MoveCusOrdered, point: job.DumpPoint);
            }

            if (world.Tick > job.WalkLimit)
            {
                var put = world.GiveOrder(gc, TaskType.PutDownObject, point: pos);
                if (put.Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
                _corpseRetry[job.Corpse] = world.Tick + 900;
                NoteCorpseCarryFailure(world.Tick, job.Corpse, pos, cold.Name, job.CorpseName);
                _corpseJobs.Remove(guardId);
            }
        }

        // Assign new corpse jobs (and adopt any guard/jailor still carrying a dead body after a reload) every 3 seconds (90 ticks).
        if (world.Tick % 90 != 0) return;

        var claimed = new HashSet<CharacterId>(_corpseJobs.Values.Select(j => j.Corpse));
        foreach (var (town, state) in LiveTowns(world))
        {
            if (_mustered.ContainsKey(state.Key)) continue;

            var centre = Centre(town);
            float r2 = town.Radius * town.Radius;

            // Find a complete player-owned Corpse Furnace in this town, if one exists.
            string? furnaceId = null;
            foreach (var m in world.Machines.All)
            {
                if (m.Data.Function != TownBuildings.CorpseDisposalFunction) continue;
                if (world.Buildings.Find(m.Site) is not { Complete: true, Destroyed: false } fsite) continue;
                if (fsite.Owner != world.Player.Faction || TownOf(world, fsite) != town.Number) continue;
                furnaceId = fsite.Id;
                break;
            }

            // Adopt any guard or jailor carrying a dead body without an active corpse job (e.g. after save/reload).
            foreach (var (id, resident) in _residents)
            {
                if (resident.Town != state.Key || _corpseJobs.ContainsKey(id)) continue;
                if (!IsGuard(id) && !_jailors.ContainsKey(id) && !CustomDutyActive(world, id, CustomDutyKind.CorpseDisposal)) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold) continue;
                if (cold.Carrying.IsNone || !table.TryResolveNext(cold.Carrying, out int bs) || !table.Next[bs].Alive) continue;
                if (table.Cold(bs) is not { Medical.Dead: true } deadBody) continue;
                var at = table.Next[slot].Position;
                Vector2 dir = new Vector2(at.X - centre.X, at.Z - centre.Y);
                dir = dir.LengthSquared() < 1f ? new Vector2(1f, 0f) : Vector2.Normalize(dir);
                var dump = new Vector3(centre.X + dir.X * (town.Radius + 130f), at.Y, centre.Y + dir.Y * (town.Radius + 130f));
                _corpseJobs[id] = new CorpseJob
                {
                    Corpse = cold.Carrying,
                    CorpseName = deadBody.Name,
                    FurnaceId = furnaceId,
                    DumpPoint = dump,
                    PickedUp = true,
                    WalkLimit = world.Tick + 3600,
                };
                claimed.Add(cold.Carrying);
            }

            // Priority 1: dead occupants stuck inside player-owned cages in this town (caged corpses never decay; unlock player cage if locked).
            var corpses = new List<(CharacterId Id, Vector3 Pos, string Name, Fixture? Cage)>();
            foreach (var f in world.Fixtures.All)
            {
                if (f.Kind != FixtureKind.Cage || f.Owner != world.Player.Faction || f.Occupant.IsNone) continue;
                if (claimed.Contains(f.Occupant) || _corpseRetry.ContainsKey(f.Occupant) || ReachGivenUp(f.Occupant, f.Position) || CorpseCarryGivenUp(f.Occupant, f.Position)) continue;
                if (world.Buildings.Find(f.Id) is not { Complete: true } csite || TownOf(world, csite) != town.Number) continue;
                if (!table.TryResolveNext(f.Occupant, out int s) || !table.Next[s].Alive) continue;
                if (table.Cold(s) is not { Medical.Dead: true, Race.Carriable: true } body || !body.CarriedBy.IsNone) continue;
                corpses.Add((f.Occupant, f.Position, body.Name, f));
                claimed.Add(f.Occupant);
            }

            // Priority 2: dead non-player bodies lying on the ground inside town.
            for (int s = 0; s < table.HighWater; s++)
            {
                if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, Medical.Dead: true, IsImprisoned: false } body) continue;
                if (!body.CarriedBy.IsNone || !CarrySystem.CanBeLifted(body)) continue;
                var cid = table.IdOf(s);
                var pos = table.Next[s].Position;
                if (claimed.Contains(cid) || _corpseRetry.ContainsKey(cid) || ReachGivenUp(cid, pos) || CorpseCarryGivenUp(cid, pos)) continue;
                if (Vector2.DistanceSquared(new(pos.X, pos.Z), centre) > r2) continue;
                corpses.Add((cid, pos, body.Name, null));
                claimed.Add(cid);
            }
            if (corpses.Count == 0) continue;

            // Gather free awake guards (and jailors) inside this town.
            var workers = new List<(ulong Id, CharacterId C, Vector3 Pos)>();
            foreach (var (id, resident) in _residents)
            {
                if (resident.Town != state.Key) continue;
                if (!IsGuard(id) && !_jailors.ContainsKey(id) && !CustomDutyActive(world, id, CustomDutyKind.CorpseDisposal)) continue;
                if (_corpseJobs.ContainsKey(id) || _captiveJobs.ContainsKey(id) || _treating.ContainsKey(id) || _kitTrips.ContainsKey(id)
                    || _bedHealing.ContainsKey(id) || _jailorRounds.ContainsKey(id)) continue;
                if (_pay.TryGetValue(id, out var pay) && pay.Unpaid > 0) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || _hunts.ContainsKey(c) || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold) continue;
                if (cold.InCombat || !cold.Carrying.IsNone || table.Next[slot].Task == (byte)CharacterTask.Sleep) continue;
                if (HoldsOtherOrder(world, slot, id)) continue;
                var at = table.Next[slot].Position;
                if (!InTown(at, town)) continue;
                workers.Add((id, c, at));
            }
            if (workers.Count == 0) continue;

            foreach (var corpse in corpses)
            {
                if (workers.Count == 0) break;
                int best = 0;
                for (int i = 1; i < workers.Count; i++)
                    if (Vector3.DistanceSquared(workers[i].Pos, corpse.Pos) < Vector3.DistanceSquared(workers[best].Pos, corpse.Pos)) best = i;
                var w = workers[best];
                workers.RemoveAt(best);

                // Unlock our own cage if locked so LiftOut succeeds on the dead prisoner.
                if (corpse.Cage is { Lock.Locked: true } lockedCage) lockedCage.Lock.Locked = false;

                // Dump point outside town when no Corpse Furnace exists.
                Vector2 dir = new Vector2(corpse.Pos.X - centre.X, corpse.Pos.Z - centre.Y);
                if (dir.LengthSquared() < 1f) dir = new Vector2(1f, 0f);
                else dir = Vector2.Normalize(dir);
                float dx = centre.X + dir.X * (town.Radius + 130f);
                float dz = centre.Y + dir.Y * (town.Radius + 130f);
                float dy = corpse.Pos.Y;

                _corpseJobs[w.Id] = new CorpseJob
                {
                    Corpse = corpse.Id,
                    CorpseName = corpse.Name,
                    FurnaceId = furnaceId,
                    DumpPoint = new Vector3(dx, dy, dz),
                    PickedUp = false,
                    WalkLimit = world.Tick + 1800,
                };
                world.Commands.Enqueue(new PickUpOrder([w.C], corpse.Id) { Tick = world.Tick + 1 });
                Log($"{town.Name}: {_residents[w.Id].Name} sent to dispose of corpse {corpse.Name} ({(furnaceId is not null ? "corpse furnace" : "outside town")})");
            }
        }
    }

    #endregion
}
