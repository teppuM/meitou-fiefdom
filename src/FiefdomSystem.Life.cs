using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Fiefdom;

/// <summary>
/// Sets whether a town's guards attack anyone of a race (people or animals) on sight inside the town.
/// </summary>
public sealed record SetAttackOnSight(int Town, string Race, bool Attack) : SettlerCommand;

/// <summary>
/// Sets whether a town's guards attack anyone of a faction on sight inside the town, whatever their race (FACTION string id).
/// </summary>
public sealed record SetFactionAttack(int Town, string Faction, bool Attack) : SettlerCommand;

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
    /// One town's raid muster: the guards called, where they rally, and the last tick a hostile was seen near the town.
    /// </summary>
    sealed class Muster
    {
        public required List<CharacterId> Guards;
        public required Vector3 Rally;
        public long LastSeen;
    }

    /// <summary>
    /// Active raid musters by town key. Not saved: after a load the next hostile near the town calls a fresh muster.
    /// </summary>
    readonly Dictionary<string, Muster> _mustered = new(StringComparer.Ordinal);

    /// <summary>
    /// How long an enemy may stay near a town without coming into it or fighting before the captain stops counting them as a threat (a camp
    /// pitched nearby, a patrol passing by): 60 seconds of game time.
    /// </summary>
    const long LoiterTicks = 1800;

    /// <summary>
    /// Enemies seen near a town but outside it, by character: the tick first seen there and the tick last seen. Not saved: after a load an
    /// enemy still nearby counts afresh for one more minute.
    /// </summary>
    readonly Dictionary<CharacterId, (long Since, long Last)> _nearSince = [];

    /// <summary>
    /// Entries of <see cref="_nearSince"/> to drop this step (reused).
    /// </summary>
    readonly List<CharacterId> _nearGone = [];

    /// <summary>
    /// How far a mustered guard may stray from the rally point before being sent back to it while hostiles remain.
    /// </summary>
    const float RallyHold = 100;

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
        if (command.Attack) state.AttackOnSight.Add(command.Race);
        else state.AttackOnSight.Remove(command.Race);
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
        (state.AttackOnSight.Count > 0 && cold.Race is { StringId: { } race } && state.AttackOnSight.Contains(race))
        || (state.AttackFactions.Count > 0 && FactionKey(cold.Faction) is { } faction && state.AttackFactions.Contains(faction));

    /// <summary>
    /// Every two seconds: notes the races of everyone not of the player's faction in or near each town (for the Policies tab), lets the town's
    /// guard captain muster all guards when hostiles approach, sends guards after attack-on-sight races, and lets residents greet your people.
    /// </summary>
    void StepLife(World world)
    {
        if (world.Tick % 60 != 0) return;
        foreach (var (town, state) in LiveTowns(world))
        {
            var centre = Centre(town);
            bool captain = _aggro is not null && CaptainHere(world, town, state) is not null;
            float baseNear = town.Radius + 500;
            float watchNear = captain ? DecideWatchRange(world, state.Key, town.Radius, baseNear) : baseNear;
            float r2 = town.Radius * town.Radius, near2 = watchNear * watchNear;
            var table = world.Characters;
            var outsiders = new List<(int Slot, float D2)>();
            var hostiles = new List<(int Slot, Vector3 At, int Faction)>();
            var mine = new List<Vector3>();
            // A threat for the muster: a faction the game treats as the player's enemy (hostile and not coexisting) near the town, or anyone not
            // of the player's faction fighting inside it. Raiders often come of factions that are not hostile at all (the Black Dragon Ninjas
            // and the Holy Nation Outlaws stand at 0): they pick the fight through their own packages, so the fight is what shows them.
            // Road patrols out on their roads come home when the town is raided, captain or none, so the town watches for threats then too.
            bool watch = captain || (_aggro is not null && PatrolsOut(state.Key));
            int playerFaction = world.Player.Faction;
            for (int i = 0; i < table.Next.Length; i++)
            {
                if (!table.Next[i].Alive || table.Cold(i) is not { } cold || cold.Medical is { Dead: true }) continue;
                var at = table.Next[i].Position;
                float d2 = Vector2.DistanceSquared(new(at.X, at.Z), centre);
                if (d2 > near2) continue;
                if (cold.Race?.StringId is { } race && (!state.Seen.TryGetValue(race, out double last) || world.GameHours - last > 1))
                    state.Seen[race] = world.GameHours;
                if (!cold.IsPlayer && cold.Faction != playerFaction && FactionKey(cold.Faction) is { } faction
                    && (!state.SeenFactions.TryGetValue(faction, out double lastFaction) || world.GameHours - lastFaction > 1))
                    state.SeenFactions[faction] = world.GameHours;
                if (cold.IsPlayer)
                {
                    if (d2 <= r2 && world.Squads.Find(cold.SquadId) is { Independent: false } squad && !squad.ModTags.ContainsKey(ModId)) mine.Add(at);
                    continue;
                }
                // Prisoners, the carried, anyone held in a fixture and the player's own slaves are no threat, and the guards never go after them
                // on sight either. An enemy outside the town counts only for its first minute there; one that comes inside the town or fights
                // inside it always counts.
                bool held = cold.IsImprisoned || !cold.CarriedBy.IsNone || (cold.SlaveState == 1 && cold.SlaveOwner == playerFaction)
                    || cold.InSomething == Meitou.Simulation.Locks.HeldState.Imprisoned;
                if (!held && d2 <= r2) outsiders.Add((i, d2));
                if (watch && cold.Medical is { Incapacitated: false } && !held)
                {
                    if (cold.InCombat && d2 <= r2) hostiles.Add((i, at, cold.Faction));
                    else if (AggroSystem.IsEnemy(_aggro!.Relations, playerFaction, cold.Faction))
                    {
                        if (d2 <= r2) hostiles.Add((i, at, cold.Faction));
                        else
                        {
                            var who = table.IdOf(i);
                            long since = _nearSince.TryGetValue(who, out var seen) ? seen.Since : world.Tick;
                            _nearSince[who] = (since, world.Tick);
                            if (world.Tick - since < LoiterTicks || cold.InCombat)
                            {
                                hostiles.Add((i, at, cold.Faction));
                            }
                        }
                    }
                }
            }
            foreach (var race in state.Seen.Where(p => world.GameHours - p.Value > SeenFor && !state.AttackOnSight.Contains(p.Key)).Select(p => p.Key).ToList())
                state.Seen.Remove(race);
            foreach (var faction in state.SeenFactions.Where(p => world.GameHours - p.Value > SeenFor && !state.AttackFactions.Contains(p.Key)).Select(p => p.Key).ToList())
                state.SeenFactions.Remove(faction);

            if (hostiles.Count > 0) _threatSeen[state.Key] = world.Tick;
            StepCaptainMuster(world, town, state, hostiles);
            if (_hunts.Count > 0) CallOffHunts(world, town);
            if ((state.AttackOnSight.Count > 0 || state.AttackFactions.Count > 0) && outsiders.Count > 0) Enforce(world, town, state, outsiders);
            if (mine.Count > 0) Greet(world, state, mine);
        }

        // Enemies no longer near any town are forgotten, so one that comes back later counts afresh.
        if (_nearSince.Count == 0) return;
        _nearGone.Clear();
        foreach (var (who, seen) in _nearSince)
            if (world.Tick - seen.Last > 120) _nearGone.Add(who);
        foreach (var who in _nearGone) _nearSince.Remove(who);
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
                && table.Cold(slot) is { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold
                && InTown(table.Next[slot].Position, town))
                return (c, cold.Name);
        }
        foreach (var (rid, _) in _customJobHolders)
        {
            if (!_residents.TryGetValue(rid, out var r) || r.Town != state.Key) continue;
            if (!CustomDutyActive(world, rid, CustomDutyKind.GuardCaptain)) continue;
            var c = world.LastingIds.Find(new LastingId(rid));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold) continue;
            if (InTown(table.Next[slot].Position, town)) return (c, cold.Name);
        }
        return null;
    }

    /// <summary>
    /// When hostiles approach or enter a town that has a living, awake guard captain inside it, the captain musters all guards of the town
    /// (waking sleeping and off-shift guards) toward the nearest wall gate—or a defensive rally point facing the threat when the town has no gates.
    /// Calls off the muster once the perimeter has been clear for 30 seconds.
    /// </summary>
    void StepCaptainMuster(World world, PlayerTown town, TownState state, List<(int Slot, Vector3 At, int Faction)> hostiles)
    {
        if (hostiles.Count == 0)
        {
            if (_mustered.TryGetValue(state.Key, out var active) && world.Tick - active.LastSeen >= 900)
            {
                var table = world.Characters;
                var release = new List<CharacterId>();
                foreach (var g in active.Guards)
                    if (table.TryResolveNext(g, out int s) && table.Next[s].Alive && table.Next[s].Task != (byte)CharacterTask.Treat
                        && table.Cold(s) is { InCombat: false } && PlayerOrders.Holds(world, s))
                        release.Add(g);   // a guard bandaging someone keeps at it
                if (release.Count > 0) world.Commands.Enqueue(new StopCommand(release) { Tick = world.Tick + 1 });
                _mustered.Remove(state.Key);
                Log($"{town.Name}: raid muster stood down (perimeter clear)");
            }
            return;
        }

        if (_mustered.TryGetValue(state.Key, out var muster))
        {
            // Hostiles still about: guards who drifted off (their patrol package takes over once the walk ends) go back to the rally point.
            muster.LastSeen = world.Tick;
            var held = world.Characters;
            foreach (var g in muster.Guards)
            {
                if (!held.TryResolveNext(g, out int s) || !held.Next[s].Alive) continue;
                if (held.Cold(s) is not { InCombat: false, Medical: { Dead: false, Incapacitated: false } }) continue;
                if (held.Next[s].Task == (byte)CharacterTask.Treat || PlayerOrders.Holds(world, s)) continue;   // bandaging, or still on the walk
                var p = held.Next[s].Position;
                if (Vector2.Distance(new(p.X, p.Z), new(muster.Rally.X, muster.Rally.Z)) > RallyHold)
                    world.GiveOrder(g, TaskType.MoveCusOrdered, point: muster.Rally);
            }
            return;
        }
        if (CaptainHere(world, town, state) is not { } captain) return;

        // Average hostile position to pick the threatened gate or defensive rally point.
        Vector3 sum = Vector3.Zero;
        foreach (var h in hostiles) sum += h.At;
        Vector3 threat = sum / hostiles.Count;

        BuildSite? gate = null;
        float bestD2 = float.MaxValue;
        foreach (var site in world.Buildings.All)
        {
            if (!site.Complete || site.Destroyed || site.Ruined || site.Owner != world.Player.Faction) continue;
            if (!GateRecords.Contains(site.Record) || TownOf(world, site) != town.Number) continue;
            float d2 = Vector3.DistanceSquared(site.Position, threat);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                gate = site;
            }
        }

        Vector3 rally;
        if (gate is not null)
        {
            rally = gate.Position;
        }
        else
        {
            var c2 = Centre(town);
            var delta = new Vector2(threat.X - c2.X, threat.Z - c2.Y);
            float dist = delta.Length();
            float cap = town.Radius * 0.75f;
            var r2 = dist > cap && dist > 1f ? c2 + delta * (cap / dist) : c2 + delta * 0.6f;
            rally = new Vector3(r2.X, threat.Y, r2.Y);
        }

        var charTable = world.Characters;
        var mustered = new List<CharacterId>();
        List<string>? left = null;
        foreach (var squad in AllGuardSquads(world, town))
        {
            foreach (var m in squad.Members)
            {
                if (!charTable.TryResolveNext(m, out int s) || !charTable.Next[s].Alive) continue;
                if (charTable.Cold(s) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold)
                {
                    if (charTable.Cold(s) is { } other)
                        (left ??= []).Add($"{other.Name} ({(other.Medical is { Dead: false, Incapacitated: false } ? "not yours" : "down")})");
                    continue;
                }
                if (cold.InCombat || charTable.Next[s].Task == (byte)CharacterTask.Treat)
                {
                    (left ??= []).Add($"{cold.Name} ({(cold.InCombat ? "fighting" : "bandaging")})");
                    continue;
                }
                ulong glid = cold.LastingId.IsNone ? 0 : cold.LastingId.Value;
                if (glid != 0 && FiefdomApi.DecisionHooks.Length > 0)
                {
                    var answer = DecideMuster(world, glid, state.Key, isGuard: true);
                    if (answer == MusterAnswer.SleepThrough && cold.InSomething != Meitou.Simulation.Locks.HeldState.Bed) answer = MusterAnswer.Stay;
                    if (answer != MusterAnswer.Join)
                    {
                        (left ??= []).Add($"{cold.Name} ({answer switch { MusterAnswer.SleepThrough => "slept through muster", MusterAnswer.Shelter => "sheltered at home", _ => "stayed away" }})");
                        if (answer == MusterAnswer.Shelter && _residents.TryGetValue(glid, out var gres)
                            && world.Buildings.Find(gres.Home) is { Complete: true, Destroyed: false } ghome)
                            world.GiveOrder(m, TaskType.MoveCusOrdered, point: ghome.Position);
                        continue;
                    }
                }
                if (glid != 0) _patrolWalks.Remove(glid);   // the rally walk is not a patrol leg
                world.GiveOrder(m, TaskType.MoveCusOrdered, point: rally);
                mustered.Add(m);
            }
        }
        // Residents who are not guards stay as they are, unless another mod's decision has them join the defence or shelter at home.
        if (FiefdomApi.DecisionHooks.Length > 0)
            foreach (var (rlid, res) in _residents)
            {
                if (res.Town != state.Key || IsGuardOrCustomGuard(rlid)) continue;
                var answer = DecideMuster(world, rlid, state.Key, isGuard: false);
                if (answer is not (MusterAnswer.Join or MusterAnswer.Shelter)) continue;
                var rcid = world.LastingIds.Find(new LastingId(rlid));
                if (rcid.IsNone || !charTable.TryResolveNext(rcid, out int rs) || !charTable.Next[rs].Alive) continue;
                if (charTable.Cold(rs) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false }, InCombat: false, IsImprisoned: false }) continue;
                if (!InTown(charTable.Next[rs].Position, town)) continue;
                if (answer == MusterAnswer.Join)
                {
                    world.GiveOrder(rcid, TaskType.MoveCusOrdered, point: rally);
                    mustered.Add(rcid);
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

        _mustered[state.Key] = new Muster { Guards = mustered, Rally = rally, LastSeen = world.Tick };
        world.Bark(captain.Id, gate is not null ? "To arms! Muster at the gates!" : "To arms! Defend the town!");
        if (!_lastMusterNews.TryGetValue(state.Key, out double lastNews) || world.GameHours - lastNews >= 1.0)
        {
            _lastMusterNews[state.Key] = world.GameHours;
            string where = gate is not null ? $"the {gate.Name}" : "the perimeter";
            state.Tell(world.GameHours, $"Guard Captain {captain.Name} mustered {mustered.Count} guard{(mustered.Count == 1 ? "" : "s")} to {where}");
            EmitTownEvent(world, FiefdomTownEventKind.RaidMuster, state.Key, town.Name, actorLastingId: state.Captain, detail: where);
            _dirty = true;
        }
        Log($"{town.Name}: Guard Captain {captain.Name} mustered {mustered.Count} guard(s) toward {(gate is not null ? gate.Name : "perimeter")} against {hostiles.Count} hostile(s)"
            + (left is null ? "" : $"; left to it: {string.Join(", ", left)}"));
    }

    /// <summary>
    /// Sends the town's free patrol guards (awake, not fighting, not already sent after someone) after the nearest outsider in town of a race or
    /// a faction the town attacks on sight, once. Gate guards keep their gates: their own package fights what comes at them without leaving town.
    /// </summary>
    void Enforce(World world, PlayerTown town, TownState state, List<(int Slot, float D2)> outsiders)
    {
        var table = world.Characters;
        int? target = null;
        float best = float.MaxValue;
        foreach (var (s, d2) in outsiders)
        {
            if (d2 >= best || table.Cold(s) is not { Medical.Incapacitated: false } cold || !MarkedOnSight(state, cold)) continue;
            target = s;
            best = d2;
        }
        if (target is not { } slot) return;
        var id = table.IdOf(slot);

        var guards = new List<CharacterId>();
        foreach (var squad in AllGuardSquads(world, town))
        {
            foreach (var m in squad.Members)
                if (!_hunts.ContainsKey(m) && table.TryResolveNext(m, out int g) && table.Next[g].Alive
                    && table.Cold(g) is { InCombat: false, Medical.Incapacitated: false } gcold
                    && (gcold.LastingId.IsNone || !IsGateGuard(gcold.LastingId.Value)))
                    guards.Add(m);
        }
        if (guards.Count == 0) return;
        foreach (var g in guards) _hunts[g] = id;
        world.Commands.Enqueue(new AttackOrder(guards, id) { Tick = world.Tick + 1 });
        var marked = table.Cold(slot)!;
        string why = marked.Race is { StringId: { } raceId } && state.AttackOnSight.Contains(raceId)
            ? SettlerData.RaceName(raceId)
            : FactionKey(marked.Faction) is { } factionId ? FactionName(factionId) ?? factionId : "";
        state.Tell(world.GameHours, $"the guards went after {marked.Name} ({why}) on sight");
        Log($"{town.Name}: {guards.Count} guard(s) ordered to attack {marked.Name} ({why})");
        _dirty = true;
    }

    /// <summary>
    /// Ends the hunts of this town's guards whose target is down, dead, gone or more than <see cref="HuntBeyond"/> past the town's edge: a guard
    /// still on the order is stopped, so it goes back to its duty once rather than chasing out of town.
    /// </summary>
    void CallOffHunts(World world, PlayerTown town)
    {
        var table = world.Characters;
        var centre = Centre(town);
        float reach = town.Radius + HuntBeyond;
        var guards = AllGuardSquads(world, town).SelectMany(s => s.Members).ToHashSet();
        foreach (var (guard, target) in _hunts.ToList())
        {
            if (!guards.Contains(guard)) continue;
            float guardReach = reach;
            if (FiefdomApi.DecisionHooks.Length > 0 && table.TryResolveNext(guard, out int gs) && table.Cold(gs) is { LastingId.IsNone: false } gcold
                && KeyOf(town) is { } tkey)
                guardReach = DecideChaseRange(world, gcold.LastingId.Value, tkey, town.Radius, reach);
            float dist = table.TryResolveNext(target, out int t) && table.Next[t].Alive && table.Cold(t) is { Medical.Incapacitated: false }
                ? Vector2.Distance(new(table.Next[t].Position.X, table.Next[t].Position.Z), centre)
                : float.MaxValue;
            if (dist <= guardReach)
            {
                continue;
            }
            _hunts.Remove(guard);
            if (table.TryResolveNext(guard, out int g) && PlayerOrders.Holds(world, g)) world.Commands.Enqueue(new StopCommand([guard]) { Tick = world.Tick + 1 });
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
            return hours switch { Hours.Day => isDay, Hours.Night => !isDay, _ => true };
        }
        if (_gateGuards.TryGetValue(lid, out var gg))
        {
            var hours = HoursOf(townKey, GateGuardLine + gg.Gate);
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
            if (line.Length > 0) world.Bark(c, line);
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
