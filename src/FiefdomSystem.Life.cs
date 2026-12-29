using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Sets whether a town's guards attack anyone of a race (people or animals) on sight inside the town.
/// </summary>
public sealed record SetAttackOnSight(int Town, string Race, bool Attack) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets whether a town's guards attack anyone of a faction on sight inside the town, whatever their race (FACTION string id).
/// </summary>
public sealed record SetFactionAttack(int Town, string Faction, bool Attack) : SettlerCommand, IPausedCommand;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// How long, in game hours, a race seen in or near town stays on the Policies tab after it was last seen.
    /// </summary>
    const double SeenFor = 24 * 7;

    /// <summary>
    /// How near, in world units, one of the player's own characters must come before a resident greets them.
    /// </summary>
    const float GreetingRange = 150;

    /// <summary>
    /// The greetings residents give the player's own people, by what the resident is doing; one is picked by the resident and the day.
    /// </summary>
    static readonly string[] Greetings = ["Good day to you.", "Welcome back.", "The town's in good order.", "Good to see you here.", "All well here."];
    static readonly string[] GuardGreetings = ["All quiet.", "Nothing to report.", "We're keeping watch.", "The walls are holding."];
    static readonly string[] WorkerGreetings = ["Hard at it.", "Work's going well.", "Busy day.", "Another day's work."];

    /// <summary>
    /// The day each resident last greeted the player's people, by lasting id (not saved: a reload may bring one more greeting), and each town's
    /// last greeting tick.
    /// </summary>
    readonly Dictionary<ulong, int> _greeted = [];
    readonly Dictionary<string, long> _lastGreeting = new(StringComparer.Ordinal);

    /// <summary>
    /// The outsider each patrol guard was sent after, by guard (not saved): a guard is ordered once per target, and called off when the target
    /// is down or gone from the town, so guards do not swing between the chase and their duty.
    /// </summary>
    readonly Dictionary<CharacterId, CharacterId> _hunts = [];

    /// <summary>
    /// How far past the town's edge a hunted outsider may run before its guards are called back.
    /// </summary>
    const float HuntBeyond = 300;

    /// <summary>
    /// Fiefdom's claimed job row for holding a captain's raid-muster rally post. Permanent: never renumber.
    /// </summary>
    public const int MusterRow = 7330;

    /// <summary>
    /// Distance within which a mustered guard stops running and stands watch facing outward, and the wider radius before they run back.
    /// </summary>
    const float MusterArriveReach = 24f, MusterReturnReach = 48f;

    /// <summary>
    /// How near an enemy must be to an inhabited town building, gate, turret, or machine to hold a muster without timing out as a distant loiterer.
    /// </summary>
    const float ActiveThreatReach = 450f;

    /// <summary>
    /// Distance reduction toward town buildings that counts a distant enemy as actively approaching and refreshes their loiter timer.
    /// </summary>
    const float ApproachStep = 60f;

    /// <summary>
    /// One town's raid muster: the guards called, where they rally, and the last tick a hostile was seen near the town.
    /// </summary>
    sealed class Muster
    {
        public required List<CharacterId> Guards;
        public required HashSet<CharacterId> Residents;
        public required HashSet<CharacterId> Declined;
        public required Vector3 Rally;
        public required Vector2 OutDir;
        public string? GateId;
        public long LastSeen;
        public int NextSlot;
    }

    /// <summary>
    /// Active raid musters by town key. Not saved: after a load the next hostile near the town calls a fresh muster.
    /// </summary>
    readonly Dictionary<string, Muster> _mustered = new(StringComparer.Ordinal);

    /// <summary>
    /// Active muster rally posts by character id (not saved; cleared on stand-down or reload). Holding <see cref="MusterRow"/> keeps town patrol
    /// and other gates' posts from pulling mustered guards away while still letting Priority-3 combat and medic goals engage enemies immediately.
    /// </summary>
    readonly Dictionary<CharacterId, (string Town, Vector3 Spot, float OutYaw)> _musterActive = [];

    /// <summary>
    /// Short retry backoff (world tick) after a muster walk fails pathfinding, preventing tight path-fail thrashing while still retrying once a
    /// temporary blockage clears. Not saved.
    /// </summary>
    readonly Dictionary<CharacterId, long> _musterRetry = [];

    /// <summary>
    /// How long a distant non-fighting enemy may linger without closing in on town buildings before the captain stops counting them as a threat
    /// (a camp pitched nearby, a patrol passing by, or a squad sitting in the empty fringes of a large outpost): 60 seconds of game time.
    /// </summary>
    const long LoiterTicks = 1800;

    /// <summary>
    /// Enemies tracked near each town, by (town key, character): the tick first seen (or last advanced closer by <see cref="ApproachStep"/>),
    /// the tick last seen, their anchor distance when <c>Since</c> was set (so steady marches accumulate to <see cref="ApproachStep"/> while pacing
    /// in place never resets the timer), and whether they are within <see cref="ActiveThreatReach"/> of an active town structure. Not saved.
    /// </summary>
    readonly Dictionary<(string Town, CharacterId Who), (long Since, long Last, float BestDist, bool Close)> _nearSince = [];

    /// <summary>
    /// Entries of <see cref="_nearSince"/> to drop this step (reused).
    /// </summary>
    readonly List<(string Town, CharacterId Who)> _nearGone = [];

    /// <summary>
    /// Reusable set of live Fiefdom town keys seen in <see cref="StepLife"/> so vanished towns stand down any orphaned muster.
    /// </summary>
    readonly HashSet<string> _liveTownKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// Reusable list of active town structure positions (buildings, gates, turrets, machines) for threat proximity checks.
    /// </summary>
    readonly List<Vector3> _threatAnchors = [];

    /// <summary>
    /// How far a defending road patrol may stray from the rally point before running back while hostiles remain.
    /// </summary>
    const float RallyHold = 100;

    /// <summary>
    /// When each town last logged what holds its muster up (by town key; log only, never saved).
    /// </summary>
    readonly Dictionary<string, double> _musterHeldLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// Last game hour a town posted a raid-muster news line, by town key (avoids news spam during prolonged fights).
    /// </summary>
    readonly Dictionary<string, double> _lastMusterNews = new(StringComparer.Ordinal);

    /// <summary>
    /// When each town last logged that its captain could muster nobody (game hours; log only, not saved).
    /// </summary>
    readonly Dictionary<string, double> _lastMusterNone = new(StringComparer.Ordinal);

    /// <summary>
    /// Sets a town's attack-on-sight rule for a race.
    /// </summary>
    void Apply(World world, PlayerTown town, TownState state, SetAttackOnSight command)
    {
        if (!state.SetAttackMask(command.Race, command.Attack ? SexMask.Both : SexMask.None)) return;
        state.Tell(world.GameHours, $"guards {(command.Attack ? "now attack" : "no longer attack")} {SettlerData.RaceName(command.Race)} on sight");
        _dirty = true;
    }

    /// <summary>
    /// Sets a town's attack-on-sight rule for a faction. Only factions in the merged game data are taken, so the rule always names a real one.
    /// </summary>
    void Apply(World world, PlayerTown town, TownState state, SetFactionAttack command)
    {
        if (string.IsNullOrEmpty(command.Faction) || (command.Attack && FactionName(command.Faction) is null)) return;
        if (command.Attack) state.AttackFactions.Add(command.Faction);
        else state.AttackFactions.Remove(command.Faction);
        state.Tell(world.GameHours, $"guards {(command.Attack ? "now attack" : "no longer attack")} anyone of {FactionName(command.Faction) ?? command.Faction} on sight");
        _dirty = true;
    }

    /// <summary>
    /// A faction's string id by its index in the merged game data; null for no faction.
    /// </summary>
    string? FactionKey(int faction) => faction >= 0 && faction < _data.Factions.Count ? _data.Factions[faction].Id : null;

    /// <summary>
    /// A faction's name by its string id; null when no faction in the merged game data has that id (its mod was taken out).
    /// </summary>
    string? FactionName(string id)
    {
        if (_factionNames is null)
        {
            _factionNames = new(StringComparer.Ordinal);
            for (int i = 0; i < _data.Factions.Count; i++)
                _factionNames.TryAdd(_data.Factions[i].Id, _data.Factions[i].Name is { Length: > 0 } name ? name : _data.Factions[i].Id);
        }
        return _factionNames.GetValueOrDefault(id);
    }

    /// <summary>
    /// Faction names by string id, built once from the merged game data on first use.
    /// </summary>
    Dictionary<string, string>? _factionNames;

    /// <summary>
    /// Whether the town's guards attack this character on sight: of a race or a faction the town marks.
    /// </summary>
    bool MarkedOnSight(TownState state, CharacterCold cold) =>
        (state.HasAnyAttackRace && cold.Race is { StringId: { } race }
            && SettlerData.MatchesRaceMask(race, CharacterIsFemale(cold), state.AttackMaskOf(race)))
        || (state.AttackFactions.Count > 0 && FactionKey(cold.Faction) is { } faction && state.AttackFactions.Contains(faction));

    /// <summary>
    /// Every two seconds: notes the races of everyone not of the player's faction in or near each town (for the Policies tab), lets the town's
    /// guard captain muster all guards when hostiles approach, sends guards after attack-on-sight races, and lets residents greet your people.
    /// </summary>
    void StepLife(World world)
    {
        if (world.Tick % 60 != 0) return;
        _liveTownKeys.Clear();
        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town)) continue;
            _liveTownKeys.Add(state.Key);
            var centre = Centre(town);
            bool captain = _aggro is not null && CaptainHere(world, town, state) is not null;
            float baseNear = town.Radius + 500;
            float watchNear = captain ? DecideWatchRange(world, state.Key, town.Radius, baseNear) : baseNear;
            float huntLimit = town.Radius + HuntBeyond;
            float scanNear = MathF.Max(watchNear, huntLimit);
            float r2 = town.Radius * town.Radius, near2 = watchNear * watchNear, scan2 = scanNear * scanNear, hunt2 = huntLimit * huntLimit;
            var table = world.Characters;
            var outsiders = new List<(int Slot, float D2)>();
            var runaways = new List<(int Slot, float D2)>();
            var hostiles = new List<(int Slot, Vector3 At, int Faction)>();
            var mine = new List<Vector3>();
            // A threat for the muster: a faction the game treats as the player's enemy (hostile and not coexisting) near the town, or anyone not
            // of the player's faction fighting inside it. Raiders often come of factions that are not hostile at all (the Black Dragon Ninjas
            // and the Holy Nation Outlaws stand at 0): they pick the fight through their own packages, so the fight is what shows them.
            // Road patrols out on their roads come home when the town is raided, captain or none, so the town watches for threats then too.
            bool watch = captain || (_aggro is not null && PatrolsOut(state.Key));
            int playerFaction = town.Owner;
            CollectThreatAnchors(world, town, _threatAnchors);
            for (int i = 0; i < table.HighWater; i++)
            {
                if (!table.Next[i].Alive || table.Cold(i) is not { } cold || cold.Medical is { Dead: true }) continue;
                var at = table.Next[i].Position;
                float flat2 = Vector2.DistanceSquared(new(at.X, at.Z), centre);
                float d2 = TownDist2(world, at, town);
                if (d2 > scan2 && flat2 > scan2) continue;
                if (d2 <= near2 && cold.Race?.StringId is { } race && (!state.Seen.TryGetValue(race, out double last) || world.GameHours - last > 1))
                    state.Seen[race] = world.GameHours;
                if (d2 <= near2 && cold.Faction != playerFaction && FactionKey(cold.Faction) is { } faction
                    && (!state.SeenFactions.TryGetValue(faction, out double lastFaction) || world.GameHours - lastFaction > 1))
                    state.SeenFactions[faction] = world.GameHours;
                if (cold.Faction == playerFaction)
                {
                    if (d2 <= r2 && world.Squads.Find(cold.SquadId) is { Independent: false } squad && !squad.ModTags.ContainsKey(ModId)) mine.Add(at);
                    continue;
                }
                // Prisoners, the carried, anyone held in a fixture and the player's own slaves are no threat, and the guards never go after them
                // on sight either. An enemy far from active town buildings/gates/turrets/machines (even inside a sprawling outpost's outer radius)
                // counts while newly arrived or actively closing distance, and times out after LoiterTicks if it lingers without fighting our people.
                bool held = cold.IsImprisoned || !cold.CarriedBy.IsNone || (cold.SlaveState == 1 && cold.SlaveOwner == playerFaction)
                    || cold.InSomething == Meitou.Simulation.Locks.HeldState.Imprisoned
                    || HasReleaseAmnesty(cold, playerFaction);
                if (!held && d2 <= r2) outsiders.Add((i, d2));
                float runawayDist2 = MathF.Min(d2, flat2);
                if (!held && state.Runaways != RunawayRule.LetGo && cold.SlaveState == 2 && cold.SlaveOwner == playerFaction
                    && cold.Medical is { Incapacitated: false } && runawayDist2 <= hunt2)
                    runaways.Add((i, runawayDist2));
                if (d2 <= near2 && _aggro is not null && cold.Medical is { Incapacitated: false } && !held)
                {
                    bool enemy = AggroSystem.IsEnemy(_aggro.Relations, playerFaction, cold.Faction);
                    bool fightingUs = FightingTownSide(world, playerFaction, i);
                    float anchorDist = (enemy || cold.InCombat) ? MinAnchorDist(at, _threatAnchors, MathF.Sqrt(d2)) : float.MaxValue;
                    bool closeToTown = anchorDist <= ActiveThreatReach;
                    long since = world.Tick;
                    if (enemy)
                    {
                        var nearKey = (state.Key, table.IdOf(i));
                        if (!closeToTown)
                        {
                            float bestDist = anchorDist;
                            if (_nearSince.TryGetValue(nearKey, out var seen) && !seen.Close)
                            {
                                if (anchorDist < seen.BestDist - ApproachStep)
                                {
                                    since = world.Tick;
                                    bestDist = anchorDist;
                                }
                                else
                                {
                                    since = seen.Since;
                                    bestDist = seen.BestDist;
                                }
                            }
                            _nearSince[nearKey] = (since, world.Tick, bestDist, Close: false);
                        }
                        else
                        {
                            _nearSince[nearKey] = (world.Tick, world.Tick, anchorDist, Close: true);
                        }
                    }
                    if (watch)
                    {
                        if (fightingUs) hostiles.Add((i, at, cold.Faction));
                        else if (cold.InCombat && closeToTown && d2 <= r2 && (enemy || MarkedOnSight(state, cold))) hostiles.Add((i, at, cold.Faction));
                        else if (enemy && (closeToTown || world.Tick - since < LoiterTicks))
                            hostiles.Add((i, at, cold.Faction));
                    }
                }
            }
            foreach (var race in state.Seen.Where(p => world.GameHours - p.Value > SeenFor && state.AttackMaskOf(p.Key) == SexMask.None).Select(p => p.Key).ToList())
                state.Seen.Remove(race);
            foreach (var faction in state.SeenFactions.Where(p => world.GameHours - p.Value > SeenFor && !state.AttackFactions.Contains(p.Key)).Select(p => p.Key).ToList())
                state.SeenFactions.Remove(faction);

            if (hostiles.Count > 0) _threatSeen[state.Key] = world.Tick;
            SyncCivilianPassive(world, state.Key);
            StepCaptainMuster(world, town, state, hostiles);
            if (_hunts.Count > 0) CallOffHunts(world, town, state);
            if (runaways.Count > 0 || ((state.HasAnyAttackRace || state.AttackFactions.Count > 0) && outsiders.Count > 0))
                Enforce(world, town, state, outsiders, runaways);
            if (mine.Count > 0) Greet(world, state, mine);
        }

        // Stand down any muster whose town was turned off or destroyed since the last tick.
        if (_mustered.Count > 0)
            foreach (string townKey in _mustered.Keys.ToList())
                if (!_liveTownKeys.Contains(townKey) && _mustered.TryGetValue(townKey, out var orphaned))
                    StandDownMuster(world, null, townKey, orphaned);

        // Enemies no longer near a town are forgotten, so one that comes back later counts afresh.
        if (_nearSince.Count == 0) return;
        _nearGone.Clear();
        foreach (var (nearKey, seen) in _nearSince)
            if (world.Tick - seen.Last > 120 || !_liveTownKeys.Contains(nearKey.Town)) _nearGone.Add(nearKey);
        foreach (var nearKey in _nearGone) _nearSince.Remove(nearKey);
    }

    /// <summary>
    /// Whether resident <paramref name="id"/> holds a town combat role (guard, guard-class custom job, turret gunner, guard captain,
    /// caravan, road patrol, or lent squad) that should always fight even when <see cref="TownState.CiviliansJoinFights"/> is off.
    /// </summary>
    bool IsTownFighter(World world, ulong id, string townKey, CharacterCold cold)
    {
        if (IsGuard(id) || _jailors.ContainsKey(id) || IsGuardClassCustomHolder(id) || IsInPrisonerConvoy(id) || InLentSquad(cold)) return true;
        if (_towns.TryGetValue(townKey, out var state) && state.Captain == id) return true;
        if (_traders.ContainsKey(id) || _caravanGuards.ContainsKey(id) || _patrolLeaders.ContainsKey(id) || _roadGuards.ContainsKey(id))
            return true;
        if (HasCustomDuty(id, CustomDutyKind.ManTurret) || HasCustomDuty(id, CustomDutyKind.Jailor)) return true;
        if (_holders.TryGetValue(id, out var h) && !string.IsNullOrEmpty(h.Site)
            && world.Buildings.Find(h.Site) is { } site && TurretRecords.Contains(site.Record))
            return true;
        return false;
    }

    /// <summary>
    /// Keeps <see cref="CharacterOrders.Passive"/> synced on every resident of <paramref name="townKey"/> according to
    /// <see cref="TownState.CiviliansJoinFights"/>: when off, non-guard civilians stay Passive so they keep working instead of running to join
    /// fights guards are already handling (they still defend themselves in melee if attacked directly), while guards and turret gunners fight freely.
    /// </summary>
    void SyncCivilianPassive(World world, string townKey)
    {
        if (!_towns.TryGetValue(townKey, out var state)) return;
        bool allowJoin = state.CiviliansJoinFights;
        var table = world.Characters;
        foreach (var (id, res) in _residents)
        {
            if (res.Town != townKey) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold || !IsHumanMember(world, cold)) continue;

            bool wantPassive = !allowJoin && !IsTownFighter(world, id, townKey, cold);
            bool hasPassive = (cold.Orders & CharacterOrders.Passive) != 0;
            if (wantPassive == hasPassive) continue;

            if (wantPassive) cold.Orders |= CharacterOrders.Passive;
            else cold.Orders &= ~CharacterOrders.Passive;
            Meitou.Simulation.Ai.DecisionSystem.Request(cold);
        }
    }

    /// <summary>
    /// The town's guard captain when alive, awake, of the player's faction, and inside the town; else null.
    /// </summary>
    (CharacterId Id, string Name)? CaptainHere(World world, PlayerTown town, TownState state)
    {
        var table = world.Characters;
        if (state.Captain != 0)
        {
            var c = world.LastingIds.Find(new LastingId(state.Captain));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Next[slot].Alive
                && table.Cold(slot) is { Medical: { Dead: false, Incapacitated: false } } cold && cold.Faction == town.Owner
                && InTown(world, table.Next[slot].Position, town))
                return (c, cold.Name);
        }
        foreach (var (rid, _) in _customJobHolders)
        {
            if (!_residents.TryGetValue(rid, out var r) || r.Town != state.Key) continue;
            if (!CustomDutyActive(world, rid, CustomDutyKind.GuardCaptain)) continue;
            var c = world.LastingIds.Find(new LastingId(rid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != town.Owner) continue;
            if (InTown(world, table.Next[slot].Position, town)) return (c, cold.Name);
        }
        return null;
    }

    /// <summary>
    /// Collects exterior active structures in <paramref name="town"/> (rule-taking buildings, finished gates, turrets, and outdoor machines/farms)
    /// so distant non-fighting hostiles sitting in empty fringes of a huge outpost radius still time out instead of holding a permanent muster.
    /// </summary>
    void CollectThreatAnchors(World world, PlayerTown town, List<Vector3> anchors)
    {
        anchors.Clear();
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (site.Ruined) continue;
            bool isTurret = TurretRecords.Contains(site.Record);
            if (site.Parent is not null && !isTurret) continue;
            if (isTurret || RuleRecords.Contains(site.Record) || GateRecords.Contains(site.Record)
                || world.Machines.Find(site.Id) is not null)
                anchors.Add(site.Position);
        }
    }

    static float MinAnchorDist(Vector3 at, List<Vector3> anchors, float fallbackDist)
    {
        if (anchors.Count == 0) return fallbackDist;
        float best2 = float.MaxValue;
        for (int i = 0; i < anchors.Count; i++)
        {
            float dx = at.X - anchors[i].X, dz = at.Z - anchors[i].Z;
            float d2 = dx * dx + dz * dz;
            if (d2 < best2) best2 = d2;
        }
        return MathF.Sqrt(best2);
    }

    /// <summary>
    /// Whether an enemy character is currently an active threat to <paramref name="townKey"/> (close to its active structures, or newly
    /// arrived / actively closing in).
    /// </summary>
    bool IsEnemyThreatening(World world, string townKey, CharacterId id, float d2, float r2) =>
        _nearSince.TryGetValue((townKey, id), out var seen)
            ? (seen.Close || world.Tick - seen.Since < LoiterTicks)
            : d2 <= r2;

    /// <summary>
    /// Whether the character in <paramref name="slot"/> is fighting one of the player's people. Outsiders fighting each other beside a town (a
    /// camp's raiders against passing animals) are no threat to it and must not keep its guards mustered.
    /// </summary>
    bool FightingTownSide(World world, int townOwner, int slot)
    {
        var table = world.Characters;
        if (_combat is null || table.Cold(slot) is not { InCombat: true }) return false;
        return _combat.StateOf(table.IdOf(slot)) is { TargetSlot: >= 0 } cs
            && table.Next[cs.TargetSlot].Alive
            && table.Cold(cs.TargetSlot) is { } targetCold
            && targetCold.Faction == townOwner;
    }

    /// <summary>
    /// Computes a deterministic spread rally spot for guard slot <paramref name="index"/> behind/inside <paramref name="gate"/> (or fanned along
    /// the defensive line around <paramref name="rally"/> when no gate exists) so a large guard force holds formation instead of crowding one point.
    /// </summary>
    static Vector3 ComputeMusterSpot(World world, PlayerTown town, BuildSite? gate, Vector3 rally, Vector2 outDir, int index)
    {
        var walk = world.Walkability;
        var inVec = new Vector3(-outDir.X, 0f, -outDir.Y);
        var rightVec = new Vector3(-outDir.Y, 0f, outDir.X);

        if (gate is not null)
        {
            if (index < GuardsPerGate)
            {
                var (flanks, _) = GateFlankSpots(world, town, gate);
                return flanks[index];
            }
            var (doorPos, _, _) = GateDoorFrame(world, town, gate);
            var throat = GateThroat(walk, doorPos, inVec);
            bool throatOutdoors = walk.InteriorNear(throat, 2f) is null;
            int extra = index - GuardsPerGate;
            int row = extra / 5;
            int col = extra % 5;
            int latIdx = col switch { 0 => 0, 1 => -1, 2 => 1, 3 => -2, _ => 2 };
            float depth = 66f + row * 16f;
            float lateral = latIdx * 14f;
            float x = doorPos.X + inVec.X * depth + rightVec.X * lateral;
            float z = doorPos.Z + inVec.Z * depth + rightVec.Z * lateral;
            if (walk.TryStand(x, z, throat.Y, out float gy) && walk.IsOnSurface(x, z, gy) && MathF.Abs(gy - throat.Y) <= 35f)
            {
                var spot = new Vector3(x, gy, z);
                if ((!throatOutdoors || walk.InteriorNear(spot, 2f) is null) && walk.LineOfSight(throat, spot))
                    return spot;
            }
            return rally;
        }

        int pRow = index / 5;
        int pCol = index % 5;
        int pLat = pCol switch { 0 => 0, 1 => -1, 2 => 1, 3 => -2, _ => 2 };
        float px = rally.X + inVec.X * (pRow * 16f) + rightVec.X * (pLat * 14f);
        float pz = rally.Z + inVec.Z * (pRow * 16f) + rightVec.Z * (pLat * 14f);
        if (walk.TryStand(px, pz, rally.Y, out float py) && walk.IsOnSurface(px, pz, py) && MathF.Abs(py - rally.Y) <= 35f)
            return new Vector3(px, py, pz);
        return rally;
    }

    /// <summary>
    /// Places <paramref name="m"/> onto <see cref="MusterRow"/> at index 0 so they run to <paramref name="spot"/> and hold formation facing
    /// <paramref name="outYaw"/> without town patrol or other gates' posts pulling them away.
    /// </summary>
    void AssignMusterPost(World world, CharacterId m, int slot, CharacterCold cold, string townKey, Vector3 spot, float outYaw)
    {
        ulong glid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
        WakeForDuty(world, m, slot, cold, glid, clearPatrolWalk: true, allowWakeHealing: true);
        if (glid != 0)
        {
            _patrolWalks.Remove(glid);
            if (_gatePostActive.Remove(glid) && cold.Running is { Row: (TaskType)GateGuardRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }
        if (cold.Running is { Row: (TaskType)IdleRestRow or (TaskType)RestRow or (TaskType)StandPostRow })
            TaskStart.End(world, slot, TaskEnd.Stopped);

        _musterActive[m] = (townKey, spot, outYaw);
        _musterRetry.Remove(m);
        if ((cold.Orders & CharacterOrders.Jobs) == 0) cold.Orders |= CharacterOrders.Jobs;
        int existing = cold.Jobs.FindIndex(j => j.Type == (TaskType)MusterRow);
        if (existing < 0)
        {
            if (cold.Running is { Source: TaskSource.Job } run && run.Row != (TaskType)MusterRow)
                TaskStart.End(world, slot, TaskEnd.Stopped);
            cold.Jobs.Insert(0, new PermaJob((TaskType)MusterRow, ""));
        }
        else if (existing > 0)
        {
            SendProductionForChar(world, m, new MoveJob(m, existing, 0) { Tick = world.Tick });
        }
        DecisionSystem.Request(world, slot);
    }

    /// <summary>
    /// Removes <paramref name="c"/> from any active muster and strips <see cref="MusterRow"/> from their job list cleanly.
    /// </summary>
    void ReleaseFromMuster(World world, CharacterId c)
    {
        if (c.IsNone) return;
        _musterActive.Remove(c);
        _musterRetry.Remove(c);
        foreach (var muster in _mustered.Values)
        {
            muster.Guards.Remove(c);
            muster.Residents.Remove(c);
        }
        var table = world.Characters;
        if (!table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) return;
        bool hadRow = HasRow(cold, MusterRow);
        if (hadRow) DropRow(world, slot, cold, MusterRow);
        if (cold.Running is { Row: (TaskType)MusterRow })
            TaskStart.End(world, slot, TaskEnd.Stopped);
        if (hadRow) DecisionSystem.Request(world, slot);
    }

    /// <summary>
    /// Stands down <paramref name="active"/> muster for <paramref name="townKey"/>, releasing every mustered guard off <see cref="MusterRow"/>.
    /// </summary>
    void StandDownMuster(World world, PlayerTown? town, string townKey, Muster active)
    {
        _mustered.Remove(townKey);
        var guards = active.Guards.ToList();
        active.Guards.Clear();
        active.Residents.Clear();
        foreach (var g in guards) ReleaseFromMuster(world, g);
        Log($"{town?.Name ?? townKey}: raid muster stood down (perimeter clear)");
    }

    /// <summary>
    /// Clears any leftover <see cref="MusterRow"/> jobs persisted in a save taken during a raid muster (musters are runtime-only).
    /// </summary>
    void ClearMusterRowsOnLoad(World world)
    {
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { } cold || !IsHumanMember(world, cold)) continue;
            if (!HasRow(cold, MusterRow)) continue;
            DropRow(world, s, cold, MusterRow);
            if (cold.Running is { Row: (TaskType)MusterRow })
                TaskStart.End(world, s, TaskEnd.Stopped);
        }
    }

    /// <summary>
    /// When hostiles approach or enter a town that has a living, awake guard captain inside it, the captain musters all guards of the town
    /// (waking sleeping and off-shift guards) onto <see cref="MusterRow"/> at the nearest wall gate (or a defensive rally point facing the threat
    /// when the town has no gates). Calls off the muster once the perimeter has been clear for 30 seconds.
    /// </summary>
    void StepCaptainMuster(World world, PlayerTown town, TownState state, List<(int Slot, Vector3 At, int Faction)> hostiles)
    {
        if (hostiles.Count == 0)
        {
            if (_mustered.TryGetValue(state.Key, out var active) && world.Tick - active.LastSeen >= 900)
                StandDownMuster(world, town, state.Key, active);
            return;
        }

        if (_mustered.TryGetValue(state.Key, out var muster))
        {
            muster.LastSeen = world.Tick;
            if (!_musterHeldLogged.TryGetValue(state.Key, out double heldAt) || world.GameHours - heldAt >= 1.0)
            {
                _musterHeldLogged[state.Key] = world.GameHours;
                var (hs, hat, _) = hostiles[0];
                var c0 = Centre(town);
                Log($"{town.Name}: muster held by {hostiles.Count} hostile(s), such as {world.Characters.Cold(hs)?.Name} "
                    + $"{(int)Vector2.Distance(new(hat.X, hat.Z), c0)} from the centre (town radius {(int)town.Radius})");
            }

            var held = world.Characters;
            var currentGuards = new HashSet<CharacterId>();
            var guardOrder = new List<CharacterId>();
            foreach (var squad in AllGuardSquads(world, town))
                foreach (var gm in squad.Members)
                    if (currentGuards.Add(gm)) guardOrder.Add(gm);

            // Prune dead, gone, or unassigned guards from the active muster.
            for (int i = muster.Guards.Count - 1; i >= 0; i--)
            {
                var g = muster.Guards[i];
                int s = -1;
                bool stillValid = (currentGuards.Contains(g) || muster.Residents.Contains(g))
                    && held.TryResolveNext(g, out s) && held.Next[s].Alive
                    && held.Cold(s) is { Medical.Dead: false } hcold && hcold.Faction == town.Owner;
                if (!stillValid)
                {
                    ReleaseFromMuster(world, g);
                    continue;
                }
                var cold = held.Cold(s)!;
                ulong lid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
                if (cold.InCombat || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || !cold.CarriedBy.IsNone
                    || held.Next[s].Task == (byte)CharacterTask.Treat || _hunts.ContainsKey(g)
                    || (lid != 0 && _bedHealing.ContainsKey(lid) && TooHurtToMuster(cold)))
                    continue;

                if (_musterActive.TryGetValue(g, out var post))
                {
                    if ((cold.Orders & CharacterOrders.Jobs) == 0) cold.Orders |= CharacterOrders.Jobs;
                    if (cold.Jobs.Count == 0 || cold.Jobs[0].Type != (TaskType)MusterRow) AssignMusterPost(world, g, s, cold, state.Key, post.Spot, post.OutYaw);
                    else if (cold.Running is { Row: (TaskType)MusterRow } && held.Next[s].Task == (byte)CharacterTask.Idle)
                        held.Next[s].Yaw = post.OutYaw;
                }
            }

            // Enlist newly assigned or newly available guards into the ongoing muster.
            BuildSite? gateSite = muster.GateId is not null
                && world.Buildings.Find(muster.GateId) is { Complete: true, Destroyed: false, Ruined: false } gs ? gs : null;
            float outYaw = MathF.Atan2(muster.OutDir.X, muster.OutDir.Y);
            foreach (var m in guardOrder)
            {
                if (_musterActive.ContainsKey(m) || muster.Declined.Contains(m)) continue;
                if (!held.TryResolveNext(m, out int s) || !held.Next[s].Alive) continue;
                if (held.Cold(s) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false } cold || cold.Faction != town.Owner)
                    continue;
                ulong glid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
                if (!cold.CarriedBy.IsNone || held.Next[s].Task == (byte)CharacterTask.Treat || _hunts.ContainsKey(m)
                    || (glid != 0 && IsInPrisonerConvoy(glid))
                    || (glid != 0 && HasActiveBodyguardDuty(world, glid, out _))
                    || (glid != 0 && _bedHealing.ContainsKey(glid) && TooHurtToMuster(cold)))
                    continue;
                if (glid != 0 && FiefdomApi.DecisionHooks.Length > 0)
                {
                    var answer = DecideMuster(world, glid, state.Key, isGuard: true);
                    if (answer == MusterAnswer.SleepThrough && cold.InSomething != Meitou.Simulation.Locks.HeldState.Bed) answer = MusterAnswer.Stay;
                    if (answer != MusterAnswer.Join)
                    {
                        muster.Declined.Add(m);
                        if (answer == MusterAnswer.Shelter && _residents.TryGetValue(glid, out var gres)
                            && world.Buildings.Find(gres.Home) is { Complete: true, Destroyed: false } ghome)
                            world.GiveOrder(m, TaskType.MoveCusOrdered, point: ghome.Position);
                        continue;
                    }
                }
                var spot = ComputeMusterSpot(world, town, gateSite, muster.Rally, muster.OutDir, muster.NextSlot++);
                AssignMusterPost(world, m, s, cold, state.Key, spot, outYaw);
                muster.Guards.Add(m);
            }
            if (muster.Guards.Count == 0)
                StandDownMuster(world, town, state.Key, muster);
            return;
        }
        if (CaptainHere(world, town, state) is not { } captain) return;

        // Average hostile position to pick the threatened gate or defensive rally point.
        Vector3 sum = Vector3.Zero;
        foreach (var h in hostiles) sum += h.At;
        Vector3 threat = sum / hostiles.Count;

        BuildSite? gate = null;
        float bestD2 = float.MaxValue;
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteGates)
        {
            if (site.Ruined) continue;
            float d2 = Vector3.DistanceSquared(site.Position, threat);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                gate = site;
            }
        }

        Vector3 rally;
        Vector2 outDir;
        if (gate is not null)
        {
            var (_, gateOut, _) = GateDoorFrame(world, town, gate);
            outDir = gateOut;
            rally = GateRallyPoint(world, town, gate);
        }
        else
        {
            var c2 = Centre(town);
            var delta = new Vector2(threat.X - c2.X, threat.Z - c2.Y);
            float dist = delta.Length();
            outDir = dist > 1f ? delta / dist : Vector2.UnitY;
            float cap = town.Radius * 0.75f;
            var r2 = dist > cap && dist > 1f ? c2 + delta * (cap / dist) : c2 + delta * 0.6f;
            rally = new Vector3(r2.X, threat.Y, r2.Y);
        }
        float rallyYaw = MathF.Atan2(outDir.X, outDir.Y);

        var charTable = world.Characters;
        var mustered = new List<CharacterId>();
        var musteredResidents = new HashSet<CharacterId>();
        var declined = new HashSet<CharacterId>();
        int nextSlot = 0;
        List<string>? left = null;
        foreach (var squad in AllGuardSquads(world, town))
        {
            foreach (var m in squad.Members)
            {
                if (!charTable.TryResolveNext(m, out int s) || !charTable.Next[s].Alive) continue;
                if (charTable.Cold(s) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != town.Owner)
                {
                    if (charTable.Cold(s) is { } other)
                        (left ??= []).Add($"{other.Name} ({(other.Medical is { Dead: false, Incapacitated: false } ? "not yours" : "down")})");
                    continue;
                }
                ulong glid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
                bool onConvoy = glid != 0 && IsInPrisonerConvoy(glid);
                bool onBodyguard = glid != 0 && HasActiveBodyguardDuty(world, glid, out _);
                bool tooHurtInBed = glid != 0 && _bedHealing.ContainsKey(glid) && TooHurtToMuster(cold);
                if (cold.InCombat || cold.IsImprisoned || !cold.CarriedBy.IsNone
                    || charTable.Next[s].Task == (byte)CharacterTask.Treat || _hunts.ContainsKey(m)
                    || onConvoy || onBodyguard || tooHurtInBed)
                {
                    (left ??= []).Add($"{cold.Name} ({(cold.InCombat ? "fighting" : cold.IsImprisoned ? "caged" : !cold.CarriedBy.IsNone ? "carried" : onConvoy ? "on convoy" : onBodyguard ? "bodyguarding" : tooHurtInBed ? "badly hurt" : "busy")})");
                    continue;
                }
                if (glid != 0 && FiefdomApi.DecisionHooks.Length > 0)
                {
                    var answer = DecideMuster(world, glid, state.Key, isGuard: true);
                    if (answer == MusterAnswer.SleepThrough && cold.InSomething != Meitou.Simulation.Locks.HeldState.Bed) answer = MusterAnswer.Stay;
                    if (answer != MusterAnswer.Join)
                    {
                        declined.Add(m);
                        (left ??= []).Add($"{cold.Name} ({answer switch { MusterAnswer.SleepThrough => "slept through muster", MusterAnswer.Shelter => "sheltered at home", _ => "stayed away" }})");
                        if (answer == MusterAnswer.Shelter && _residents.TryGetValue(glid, out var gres)
                            && world.Buildings.Find(gres.Home) is { Complete: true, Destroyed: false } ghome)
                            world.GiveOrder(m, TaskType.MoveCusOrdered, point: ghome.Position);
                        continue;
                    }
                }
                var spot = ComputeMusterSpot(world, town, gate, rally, outDir, nextSlot++);
                AssignMusterPost(world, m, s, cold, state.Key, spot, rallyYaw);
                mustered.Add(m);
            }
        }
        // Residents who are not guards stay as they are, unless another mod's decision has them join the defence or shelter at home.
        if (FiefdomApi.DecisionHooks.Length > 0)
            foreach (var (rlid, res) in _residents)
            {
                if (res.Town != state.Key || IsGuardOrCustomGuard(rlid) || IsInPrisonerConvoy(rlid)) continue;
                var answer = DecideMuster(world, rlid, state.Key, isGuard: false);
                if (answer is not (MusterAnswer.Join or MusterAnswer.Shelter)) continue;
                var rcid = world.LastingIds.Find(new LastingId(rlid));
                if (rcid.IsNone || !charTable.TryResolveNext(rcid, out int rs) || !charTable.Next[rs].Alive) continue;
                if (charTable.Cold(rs) is not { Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false } rcold || rcold.Faction != town.Owner) continue;
                if (_bedHealing.ContainsKey(rlid) && TooHurtToMuster(rcold)) continue;
                if (!InTown(world, charTable.Next[rs].Position, town)) continue;
                if (answer == MusterAnswer.Join)
                {
                    var spot = ComputeMusterSpot(world, town, gate, rally, outDir, nextSlot++);
                    AssignMusterPost(world, rcid, rs, rcold, state.Key, spot, rallyYaw);
                    mustered.Add(rcid);
                    musteredResidents.Add(rcid);
                }
                else if (world.Buildings.Find(res.Home) is { Complete: true, Destroyed: false } homeSite)
                    world.GiveOrder(rcid, TaskType.MoveCusOrdered, point: homeSite.Position);
            }
        if (mustered.Count == 0)
        {
            // Nobody could come: say who and why, once a game hour while it lasts (this runs every two seconds with no muster recorded).
            if (left is not null && (!_lastMusterNone.TryGetValue(state.Key, out double lastNone) || world.GameHours - lastNone >= 1.0))
            {
                _lastMusterNone[state.Key] = world.GameHours;
                Log($"{town.Name}: Guard Captain {captain.Name} could muster nobody against {hostiles.Count} hostile(s); left to it: {string.Join(", ", left)}");
            }
            return;
        }

        _mustered[state.Key] = new Muster
        {
            Guards = mustered,
            Residents = musteredResidents,
            Declined = declined,
            Rally = rally,
            OutDir = outDir,
            GateId = gate?.Id,
            LastSeen = world.Tick,
            NextSlot = nextSlot,
        };
        world.Bark(captain.Id, FiefdomText.T(gate is not null ? "To arms! Muster at the gates!" : "To arms! Defend the town!"));
        if (!_lastMusterNews.TryGetValue(state.Key, out double lastNews) || world.GameHours - lastNews >= 1.0)
        {
            _lastMusterNews[state.Key] = world.GameHours;
            string where = gate is not null ? $"the {gate.Name}" : "the perimeter";
            state.Tell(world.GameHours, mustered.Count == 1, $"Guard Captain {captain.Name} mustered 1 guard to {where}", $"Guard Captain {captain.Name} mustered {mustered.Count} guards to {where}");
            EmitTownEvent(world, FiefdomTownEventKind.RaidMuster, state.Key, town.Name, actorLastingId: state.Captain, detail: where);
            _dirty = true;
        }
        Log($"{town.Name}: Guard Captain {captain.Name} mustered {mustered.Count} guard(s) toward {(gate is not null ? gate.Name : "perimeter")} against {hostiles.Count} hostile(s)"
            + (left is null ? "" : $"; left to it: {string.Join(", ", left)}"));
    }

    sealed class MusterJob(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, InCombat: false } cold || !IsHumanMember(world, cold))
                return DecisionCheck.No("unavailable");
            if (!cold.CarriedBy.IsNone || table.Next[slot].Task == (byte)CharacterTask.Treat)
                return DecisionCheck.No("busy");
            if (!cold.LastingId.IsNone && system._bedHealing.ContainsKey(cold.LastingId.Value) && TooHurtToMuster(cold))
                return DecisionCheck.No("bed healing");
            var id = table.IdOf(slot);
            if (system._hunts.ContainsKey(id) || !system._musterActive.TryGetValue(id, out var post)
                || !system._mustered.ContainsKey(post.Town))
                return DecisionCheck.No("not mustered");

            var task = (CharacterTask)table.Next[slot].Task;
            if (cold.Running is { Row: (TaskType)MusterRow, Source: TaskSource.Job } run && run.Job == jobIndex && run.Runs(task))
            {
                if (task == CharacterTask.GoTo) return DecisionCheck.Runs;
                if (task == CharacterTask.Idle)
                {
                    var pos = table.Next[slot].Position;
                    float dist = Vector2.Distance(new(pos.X, pos.Z), new(post.Spot.X, post.Spot.Z));
                    if (dist <= MusterReturnReach || (system._musterRetry.TryGetValue(id, out long until) && world.Tick < until))
                        return DecisionCheck.Runs;
                }
            }
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int jobIndex)
        {
            var table = world.Characters;
            var id = table.IdOf(slot);
            if (table.Cold(slot) is not { } cold || !system._musterActive.TryGetValue(id, out var post)) return;
            bool justFailed = cold.PathFailed && cold.Running is { Row: (TaskType)MusterRow, Task: CharacterTask.GoTo };
            if (justFailed)
            {
                system._musterRetry[id] = world.Tick + 150;
                cold.PathFailed = false;
            }
            var pos = table.Next[slot].Position;
            float dist = Vector2.Distance(new(pos.X, pos.Z), new(post.Spot.X, post.Spot.Z));
            bool inRetry = system._musterRetry.TryGetValue(id, out long retryUntil) && world.Tick < retryUntil;
            if (dist > MusterArriveReach && !inRetry)
            {
                cold.PathFailed = false;
                TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)MusterRow, TaskSource.Job)
                {
                    Job = jobIndex,
                    Point = post.Spot,
                    Mode = SpeedMode.Free,
                });
            }
            else
            {
                TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Idle, (TaskType)MusterRow, TaskSource.Job)
                {
                    Job = jobIndex,
                    Mode = SpeedMode.Walk,
                });
                table.Next[slot].Yaw = post.OutYaw;
            }
        }
    }

    /// <summary>
    /// Sends the town's free patrol guards (and, for runaway slaves, free jailors) after the nearest standing runaway slave (when
    /// <see cref="TownState.Runaways"/> is not <see cref="RunawayRule.LetGo"/>), or else the nearest outsider in town of a race or faction the
    /// town attacks on sight. Gate guards keep their gates: their own package fights what comes at them without leaving town.
    /// </summary>
    void Enforce(World world, PlayerTown town, TownState state, List<(int Slot, float D2)> outsiders, List<(int Slot, float D2)> runaways)
    {
        var table = world.Characters;
        int? target = null;
        bool isRunaway = false;
        float best = float.MaxValue;
        foreach (var (s, d2) in runaways)
        {
            if (d2 >= best || table.Cold(s) is not { Medical.Incapacitated: false, IsImprisoned: false }) continue;
            target = s;
            best = d2;
            isRunaway = true;
        }
        if (target is null && (state.HasAnyAttackRace || state.AttackFactions.Count > 0))
        {
            foreach (var (s, d2) in outsiders)
            {
                if (d2 >= best || table.Cold(s) is not { Medical.Incapacitated: false } cold || !MarkedOnSight(state, cold)) continue;
                target = s;
                best = d2;
            }
        }
        if (target is not { } slot) return;
        var id = table.IdOf(slot);
        var targetPos = table.Next[slot].Position;
        float flatTargetDist = Vector2.Distance(new(targetPos.X, targetPos.Z), Centre(town));
        float townTargetDist = TownDist(world, targetPos, town);
        float targetDist = isRunaway ? MathF.Min(flatTargetDist, townTargetDist) : townTargetDist;
        float defaultReach = town.Radius + HuntBeyond;

        var guards = new List<CharacterId>();
        var seen = new HashSet<CharacterId>();
        bool CanHunt(CharacterId who, int g, CharacterCold gcold, bool checkGate)
        {
            if (gcold.InCombat || gcold.Medical is { Incapacitated: true } || !gcold.Carrying.IsNone) return false;
            ulong lid = gcold.LastingId.IsNone ? 0 : gcold.LastingId.Value;
            if (lid != 0)
            {
                if (checkGate && IsGateGuard(lid)) return false;
                if (_bedHealing.ContainsKey(lid) || _jailorRounds.ContainsKey(lid)) return false;
                if (FiefdomApi.DecisionHooks.Length > 0
                    && targetDist > DecideChaseRange(world, lid, state.Key, town.Radius, defaultReach))
                    return false;
            }
            bool inBed = gcold.InSomething == Meitou.Simulation.Locks.HeldState.Bed
                || gcold.OrderQueue.Front is { Row: TaskType.UseBed };
            if (inBed)
            {
                if (lid == 0 || !ResidentOnShiftNow(world, lid, state.Key)) return false;
                if (!WakeForDuty(world, who, g, gcold, lid)) return false;
            }
            return true;
        }

        foreach (var squad in AllGuardSquads(world, town))
        {
            foreach (var m in squad.Members)
                if (!_hunts.ContainsKey(m) && seen.Add(m) && table.TryResolveNext(m, out int g) && table.Next[g].Alive
                    && table.Cold(g) is { } gcold && CanHunt(m, g, gcold, checkGate: true))
                    guards.Add(m);
        }
        if (isRunaway)
        {
            foreach (var (jid, jkey) in _jailors)
            {
                if (jkey != state.Key) continue;
                var jc = world.LastingIds.Find(new LastingId(jid));
                if (!jc.IsNone && !_hunts.ContainsKey(jc) && seen.Add(jc) && table.TryResolveNext(jc, out int jg) && table.Next[jg].Alive
                    && table.Cold(jg) is { IsImprisoned: false } jcold && CanHunt(jc, jg, jcold, checkGate: false))
                    guards.Add(jc);
            }
            foreach (var (cid, _) in _customJobHolders)
            {
                if (!_residents.TryGetValue(cid, out var cr) || cr.Town != state.Key || !HasCustomDuty(cid, CustomDutyKind.Jailor)) continue;
                var jc = world.LastingIds.Find(new LastingId(cid));
                if (!jc.IsNone && !_hunts.ContainsKey(jc) && seen.Add(jc) && table.TryResolveNext(jc, out int jg) && table.Next[jg].Alive
                    && table.Cold(jg) is { IsImprisoned: false } jcold && CanHunt(jc, jg, jcold, checkGate: false))
                    guards.Add(jc);
            }
        }
        if (guards.Count == 0) return;
        foreach (var g in guards) _hunts[g] = id;
        EnqueueOrderForChars(world, guards, new AttackOrder(guards, id) { Tick = world.Tick + 1 });
        var marked = table.Cold(slot)!;
        if (isRunaway)
        {
            state.Tell(world.GameHours, $"the guards went after runaway slave {marked.Name}");
            Log($"{town.Name}: {guards.Count} guard(s) ordered to catch runaway slave {marked.Name}");
        }
        else
        {
            string why = marked.Race is { StringId: { } raceId } && state.AttackMaskOf(raceId) is var rmask && SettlerData.MatchesRaceMask(raceId, CharacterIsFemale(marked), rmask)
                ? SettlerData.RaceSexLabel(raceId, rmask)
                : FactionKey(marked.Faction) is { } factionId ? FactionName(factionId) ?? factionId : "";
            state.Tell(world.GameHours, $"the guards went after {marked.Name} ({why}) on sight");
            Log($"{town.Name}: {guards.Count} guard(s) ordered to attack {marked.Name} ({why})");
        }
        _dirty = true;
    }

    /// <summary>
    /// Ends the hunts of this town's guards and jailors whose target is down, dead, caged, no longer a valid runaway/marked target, gone, or
    /// more than <see cref="HuntBeyond"/> past the town's edge: a hunter still on the order is stopped, so it goes back to its duty once rather
    /// than chasing out of town.
    /// </summary>
    void CallOffHunts(World world, PlayerTown town, TownState state)
    {
        var table = world.Characters;
        var centre = Centre(town);
        float reach = town.Radius + HuntBeyond;
        var hunters = AllGuardSquads(world, town).SelectMany(s => s.Members).ToHashSet();
        foreach (var (jid, jkey) in _jailors)
            if (jkey == state.Key && world.LastingIds.Find(new LastingId(jid)) is { IsNone: false } jc) hunters.Add(jc);
        foreach (var (cid, _) in _customJobHolders)
            if (_residents.TryGetValue(cid, out var cr) && cr.Town == state.Key && HasCustomDuty(cid, CustomDutyKind.Jailor)
                && world.LastingIds.Find(new LastingId(cid)) is { IsNone: false } jc) hunters.Add(jc);

        foreach (var (guard, target) in _hunts.ToList())
        {
            if (!table.TryResolveNext(guard, out int gs) || !table.Next[gs].Alive || table.Cold(gs) is not { Medical.Dead: false } gcold)
            {
                _hunts.Remove(guard);
                continue;
            }
            if (!hunters.Contains(guard))
            {
                // If this character belongs to this town (e.g., an unassigned jailor or removed guard) they should not stay leaked in _hunts.
                if (!gcold.LastingId.IsNone && _residents.TryGetValue(gcold.LastingId.Value, out var gr) && gr.Town == state.Key)
                {
                    _hunts.Remove(guard);
                    if (PlayerOrders.Holds(world, gs)) EnqueueOrderForChar(world, guard, new StopCommand([guard]) { Tick = world.Tick + 1 });
                }
                continue;
            }
            float guardReach = reach;
            if (FiefdomApi.DecisionHooks.Length > 0 && !gcold.LastingId.IsNone)
                guardReach = DecideChaseRange(world, gcold.LastingId.Value, state.Key, town.Radius, reach);
            CharacterCold? tcold = null;
            bool validTarget = table.TryResolveNext(target, out int t) && table.Next[t].Alive
                && (tcold = table.Cold(t)) is { Medical.Incapacitated: false, IsImprisoned: false, CarriedBy.IsNone: true }
                && !HasReleaseAmnesty(tcold, town.Owner)
                && ((state.Runaways != RunawayRule.LetGo && tcold.SlaveState == 2 && tcold.SlaveOwner == town.Owner)
                    || MarkedOnSight(state, tcold));
            float dist;
            if (!validTarget)
            {
                dist = float.MaxValue;
            }
            else
            {
                var tpos = table.Next[t].Position;
                bool isRunawayTarget = state.Runaways != RunawayRule.LetGo && tcold!.SlaveState == 2 && tcold.SlaveOwner == town.Owner;
                float townD = TownDist(world, tpos, town);
                dist = isRunawayTarget ? MathF.Min(Vector2.Distance(new(tpos.X, tpos.Z), centre), townD) : townD;
            }
            if (dist <= guardReach)
            {
                continue;
            }
            _hunts.Remove(guard);
            if (PlayerOrders.Holds(world, gs)) EnqueueOrderForChar(world, guard, new StopCommand([guard]) { Tick = world.Tick + 1 });
        }
    }

    /// <summary>
    /// Whether guard <paramref name="lid"/> is currently on shift according to their patrol or gate line schedule.
    /// </summary>
    bool GuardOnShift(World world, string townKey, ulong lid)
    {
        bool isDay = OnShift(Shift.Day, world.GameHours);
        if (_patrolGuards.TryGetValue(lid, out _))
        {
            var hours = HoursOf(townKey, PatrolGuardLine + townKey);
            if (hours == Hours.TwoShifts)
            {
                int idx = 0;
                foreach (var (id, tk) in _patrolGuards)
                {
                    if (tk != townKey) continue;
                    if (id == lid) return (idx % 2 == 0) == isDay;
                    idx++;
                }
            }
            return hours switch { Hours.Day => isDay, Hours.Night => !isDay, _ => true };
        }
        if (_gateGuards.TryGetValue(lid, out var gg))
        {
            var hours = HoursOf(townKey, GateGuardLine + gg.Gate);
            if (hours == Hours.TwoShifts)
            {
                int idx = 0;
                foreach (var (id, info) in _gateGuards)
                {
                    if (info.Town != townKey || info.Gate != gg.Gate) continue;
                    if (id == lid) return (idx % 2 == 0) == isDay;
                    idx++;
                }
            }
            return hours switch { Hours.Day => isDay, Hours.Night => !isDay, _ => true };
        }
        return true;
    }


    /// <summary>
    /// A resident near one of the player's own people, awake and not fighting, who has not greeted anyone today, says a greeting aloud: at most
    /// one greeting in a town every twenty seconds. A worker unpaid or hungry says so instead.
    /// </summary>
    void Greet(World world, TownState state, List<Vector3> mine)
    {
        if (_lastGreeting.TryGetValue(state.Key, out long last) && world.Tick - last < 600) return;
        int day = TownState.DayOf(world.GameHours);
        var table = world.Characters;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key || _greeted.GetValueOrDefault(id, -1) == day) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { InCombat: false, Medical: { Incapacitated: false } medical } cold) continue;
            var at = table.Next[slot].Position;
            if (!mine.Any(p => Vector2.DistanceSquared(new(p.X, p.Z), new(at.X, at.Z)) <= GreetingRange * GreetingRange)) continue;

            string line = _pay.GetValueOrDefault(id)?.Unpaid > 0 ? "My wages are late."
                : medical.Hunger < Hungry ? "I could do with a meal."
                : Pick(RoleOf(id) switch
                {
                    TownRole.Guard or TownRole.GateGuard or TownRole.PatrolLeader or TownRole.RoadGuard => GuardGreetings,
                    TownRole.CustomJob => IsGuardClassCustomHolder(id) ? GuardGreetings : WorkerGreetings,
                    TownRole.Post or TownRole.Porter or TownRole.Jailor or TownRole.Trader or TownRole.CaravanGuard or TownRole.BeastHandler or TownRole.Steward => WorkerGreetings,
                    TownRole.None => Greetings,
                }, id, day);
            if (FiefdomApi.DecisionHooks.Length > 0) line = DecideGreeting(world, id, state.Key, line);
            if (line.Length > 0) world.Bark(c, FiefdomText.T(line));
            Log($"{r.Name} greeted your people: \"{line}\"");
            _greeted[id] = day;
            _lastGreeting[state.Key] = world.Tick;
            return;
        }
    }

    /// <summary>
    /// One of the lines, the same for a resident all day.
    /// </summary>
    static string Pick(string[] lines, ulong id, int day) => lines[(int)((id * 31 + (ulong)day) % (ulong)lines.Length)];
}
