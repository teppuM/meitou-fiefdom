using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Population;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Hauling captives (guards cage the living downed once a fight is over)

    /// <summary>
    /// How far past the town's radius guards go for a downed enemy: the guard captain's watch distance, so enemies that fall at the walls and
    /// gates are fetched too.
    /// </summary>
    const float CaptiveReach = 500f;

    /// <summary>
    /// How long a town must be quiet (no guard fighting, nobody fighting the player's people nearby, no standing enemy inside) before its guards
    /// start hauling captives: 10 seconds.
    /// </summary>
    const long FightOverTicks = 300;

    /// <summary>
    /// How long someone who fought the player's people near a town is remembered as hostile for caging: 10 minutes. Covers raiders of factions
    /// the game does not count as the player's enemy, who pick the fight through their own packages. Not saved: after a reload only the player's
    /// enemies, attack-on-sight races and escaped slaves count until they fight again.
    /// </summary>
    const long FoughtMemoryTicks = 18000;

    /// <summary>
    /// How long a walk of <paramref name="distance"/> may take before the haul is given up: a minute plus four ticks a unit (a slow carrying
    /// walk), so a captive lying past the town's edge is reached in time.
    /// </summary>
    string TownName(World world, string key) => FindTown(world, key)?.Name ?? key;

    static long WalkTicks(float distance) => 1800 + (long)(distance * 4);

    /// <summary>
    /// How far past a town's radius a captive with no cage left is carried out: the corpse dump distance.
    /// </summary>
    const float CarryOutPast = 130f;

    sealed class CaptiveJob
    {
        public string Town = "";
        public CharacterId Target;
        public string TargetName = "";
        public string? CageId;
        /// <summary>Set instead of <see cref="CageId"/> when no cage is left: carry the captive out of town to this point.</summary>
        public Vector3? Dump;
        /// <summary>True when <see cref="Dump"/> is outside a finished wall gate rather than past the town radius.</summary>
        public bool ViaGate;
        public bool PickedUp;
        /// <summary>The put-in-cage order, or the walk to <see cref="Dump"/>, has been given.</summary>
        public bool CagingSent;
        /// <summary>The guard reached <see cref="Dump"/> and was told to set the captive down.</summary>
        public bool Dropping;
        public long WalkLimit;
    }

    /// <summary>
    /// Where a captive lying at <paramref name="from"/> inside <paramref name="town"/> is carried out to: just outside the nearest finished wall gate
    /// when the town has one (matching Kenshi's gate-exit throw-out behavior), otherwise straight out from the town's centre past its edge by
    /// <see cref="CarryOutPast"/> (stepping further while inside another live town, up to <see cref="CaptiveReach"/>).
    /// </summary>
    bool DumpPointFor(World world, PlayerTown town, Vector3 from, List<(PlayerTown Town, TownState State)> live, out Vector3 dump, out bool viaGate)
    {
        if (TryGateDropPoint(world, town, from, out dump))
        {
            viaGate = true;
            return true;
        }
        viaGate = false;
        var centre = Centre(town);
        var dir = new Vector2(from.X - centre.X, from.Z - centre.Y);
        dir = dir.LengthSquared() < 1f ? new Vector2(1f, 0f) : Vector2.Normalize(dir);
        for (float past = CarryOutPast; past <= CaptiveReach; past += CarryOutPast)
        {
            float dist = town.Radius + past;
            dump = new Vector3(centre.X + dir.X * dist, from.Y, centre.Y + dir.Y * dist);
            if (!InAnyTown(world, dump, live)) return true;
        }
        dump = default;
        return false;
    }

    /// <summary>
    /// Whether a point lies inside any of the player's live towns.
    /// </summary>
    bool InAnyTown(World world, Vector3 at, List<(PlayerTown Town, TownState State)> live)
    {
        foreach (var (town, _) in live)
            if (InTown(world, at, town)) return true;
        return false;
    }

    /// <summary>
    /// Captives whose carry out of town failed once (the walk ran out of time, or they were dropped on the way): they are not carried out again
    /// while they stay down, so a blocked drop point cannot keep a guard walking the same captive back and forth. They still wait for a cage.
    /// </summary>
    readonly HashSet<CharacterId> _noCarryOut = [];

    /// <summary>
    /// How many failed hauls give up on a body or a cage: the walk to a body, or with it to its cage or drop point, ran out of time.
    /// </summary>
    const int HaulStrikes = 2;

    /// <summary>
    /// How far a body must move from where its haul failed before it is tried again.
    /// </summary>
    const float HaulMoved = 50f;

    /// <summary>
    /// How long a failed haul is remembered: an hour of play at normal speed. A body or cage given up on is tried again after it, so failures
    /// that had nothing to do with the way (a guard pulled off by something not seen here) cannot shut a body out for good.
    /// </summary>
    const long HaulFailMemory = 108000;

    /// <summary>
    /// Bodies (living captives or the dead) no hauler could reach, with how many times, where they lay and when last. Shared by caging, body
    /// clearing and the jailors, so a body on a ledge no path reaches is not walked to for ever: after <see cref="HaulStrikes"/> failures it is
    /// left alone until it moves or <see cref="HaulFailMemory"/> passes. Not saved: after a reload each gets its tries again.
    /// </summary>
    readonly Dictionary<CharacterId, (int Count, Vector3 At, long Tick)> _reachFails = [];

    /// <summary>
    /// Dead bodies that could not be carried to the corpse furnace or out of town, kept the same way: body clearing alone gives up on them.
    /// </summary>
    readonly Dictionary<CharacterId, (int Count, Vector3 At, long Tick)> _corpseCarryFails = [];

    /// <summary>
    /// Cages no hauler could carry a captive to, by cage id, with how many times and when last: guards and jailors use other cages (or carry
    /// out of town) while one is given up.
    /// </summary>
    readonly Dictionary<string, (int Count, long Tick)> _cageFails = new(StringComparer.Ordinal);

    /// <summary>
    /// When each town last logged why its downed wait (by town key; log only, never saved).
    /// </summary>
    readonly Dictionary<string, double> _haulHeldLogged = new(StringComparer.Ordinal);

    void NoteBodyFailure(Dictionary<CharacterId, (int Count, Vector3 At, long Tick)> fails, long tick, CharacterId body, Vector3 at, string prefix,
        string bodyName, string why)
    {
        int count = fails.TryGetValue(body, out var f) && Vector2.DistanceSquared(new(f.At.X, f.At.Z), new(at.X, at.Z)) <= HaulMoved * HaulMoved
            ? f.Count + 1 : 1;
        fails[body] = (count, at, tick);
        if (count == HaulStrikes) Log($"{prefix}: {bodyName} left where they lie for now (at {(int)at.X} {(int)at.Y} {(int)at.Z}): {why}, {HaulStrikes} times");
    }

    static bool BodyGivenUp(Dictionary<CharacterId, (int Count, Vector3 At, long Tick)> fails, CharacterId body, Vector3 at)
    {
        if (!fails.TryGetValue(body, out var f)) return false;
        if (Vector2.DistanceSquared(new(f.At.X, f.At.Z), new(at.X, at.Z)) > HaulMoved * HaulMoved)
        {
            fails.Remove(body);
            return false;
        }
        return f.Count >= HaulStrikes;
    }

    /// <summary>Notes that a hauler could not reach <paramref name="body"/> lying at <paramref name="at"/>.</summary>
    void NoteReachFailure(long tick, CharacterId body, Vector3 at, string prefix, string bodyName) =>
        NoteBodyFailure(_reachFails, tick, body, at, prefix, bodyName, "no hauler could reach them");

    /// <summary>Whether no hauler can reach <paramref name="body"/>, now at <paramref name="at"/>.</summary>
    bool ReachGivenUp(CharacterId body, Vector3 at) => BodyGivenUp(_reachFails, body, at);

    /// <summary>Notes that a dead body could not be carried to the furnace or out of town; it was set down at <paramref name="at"/>.</summary>
    void NoteCorpseCarryFailure(long tick, CharacterId body, Vector3 at, string prefix, string bodyName) =>
        NoteBodyFailure(_corpseCarryFails, tick, body, at, prefix, bodyName, "could not be carried away");

    /// <summary>Whether body clearing has given up on carrying <paramref name="body"/>, now at <paramref name="at"/>.</summary>
    bool CorpseCarryGivenUp(CharacterId body, Vector3 at) => BodyGivenUp(_corpseCarryFails, body, at);

    /// <summary>Notes that a captive could not be carried to the cage <paramref name="cageId"/>.</summary>
    void NoteCageFailure(long tick, string cageId, string prefix)
    {
        int count = _cageFails.TryGetValue(cageId, out var f) ? f.Count + 1 : 1;
        _cageFails[cageId] = (count, tick);
        if (count == HaulStrikes) Log($"{prefix}: cage {cageId} left unused for now: no captive could be carried to it, {HaulStrikes} times");
    }

    /// <summary>Whether haulers have given up on the cage <paramref name="cageId"/>.</summary>
    bool CageGivenUp(string cageId) => _cageFails.TryGetValue(cageId, out var f) && f.Count >= HaulStrikes;

    readonly List<CharacterId> _haulCharPruneScratch = [];
    readonly List<string> _haulCagePruneScratch = [];
    readonly List<(ulong GuardId, CaptiveJob Job)> _captiveJobScratch = [];

    /// <summary>
    /// Forgets failed hauls older than <see cref="HaulFailMemory"/>, and those of bodies that are gone.
    /// </summary>
    void PruneHaulFails(World world)
    {
        var table = world.Characters;
        foreach (var fails in (ReadOnlySpan<Dictionary<CharacterId, (int Count, Vector3 At, long Tick)>>)[_reachFails, _corpseCarryFails])
        {
            if (fails.Count == 0) continue;
            try
            {
                _haulCharPruneScratch.Clear();
                foreach (var (cid, f) in fails)
                    if (world.Tick - f.Tick > HaulFailMemory || !table.TryResolveNext(cid, out int hs) || !table.Next[hs].Alive)
                        _haulCharPruneScratch.Add(cid);
                for (int i = 0; i < _haulCharPruneScratch.Count; i++) fails.Remove(_haulCharPruneScratch[i]);
            }
            finally
            {
                _haulCharPruneScratch.Clear();
            }
        }
        if (_cageFails.Count > 0)
        {
            try
            {
                _haulCagePruneScratch.Clear();
                foreach (var (cageId, f) in _cageFails)
                    if (world.Tick - f.Tick > HaulFailMemory || world.Fixtures.Find(cageId) is null)
                        _haulCagePruneScratch.Add(cageId);
                for (int i = 0; i < _haulCagePruneScratch.Count; i++) _cageFails.Remove(_haulCagePruneScratch[i]);
            }
            finally
            {
                _haulCagePruneScratch.Clear();
            }
        }
    }

    /// <summary>
    /// Whether a captive may be carried out of town when no cage is left: never the player's own escaped slave, who would be set free by it.
    /// </summary>
    static bool MayCarryOut(CharacterCold captive, int playerFaction) => !(captive.SlaveState == 2 && captive.SlaveOwner == playerFaction);

    /// <summary>
    /// Active captive hauls, by guard lasting id (not saved: a guard still carrying a captive after a reload is adopted again).
    /// </summary>
    readonly Dictionary<ulong, CaptiveJob> _captiveJobs = [];

    /// <summary>
    /// Captives a guard gave up on, with the tick they may be tried again.
    /// </summary>
    readonly Dictionary<CharacterId, long> _captiveRetry = [];

    /// <summary>
    /// Non-player characters seen fighting the player's people near a town, with the tick last seen.
    /// </summary>
    readonly Dictionary<CharacterId, long> _foughtTown = [];

    /// <summary>
    /// The last tick each town (by key) was seen fighting.
    /// </summary>
    readonly Dictionary<string, long> _lastFight = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a guard is hauling a captive.
    /// </summary>
    bool HaulingCaptive(ulong id) => _captiveJobs.ContainsKey(id);

    /// <summary>
    /// Whether any guard has claimed <paramref name="target"/> as a captive.
    /// </summary>
    bool CaptiveClaimed(CharacterId target)
    {
        foreach (var j in _captiveJobs.Values)
            if (j.Target == target) return true;
        return false;
    }

    /// <summary>
    /// Whether a guard's haul is taking a captive to the cage <paramref name="cageId"/>.
    /// </summary>
    bool CageClaimedByGuard(string cageId)
    {
        foreach (var j in _captiveJobs.Values)
            if (j.CageId == cageId) return true;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="cold"/> counts as hostile for caging: an escaped slave of the player's, the player's enemy, of a race or faction
    /// the town attacks on sight, or someone seen fighting the player's people near a town.
    /// </summary>
    bool CageableHostile(CharacterId id, CharacterCold cold, TownState state, int playerFaction) =>
        !HasReleaseAmnesty(cold, playerFaction)
        && ((cold.SlaveState == 2 && cold.SlaveOwner == playerFaction)
            || (_aggro is not null && AggroSystem.IsEnemy(_aggro.Relations, playerFaction, cold.Faction))
            || MarkedOnSight(state, cold)
            || _foughtTown.ContainsKey(id));

    /// <summary>
    /// Every second: drives the guards' captive hauls. Every three seconds: notes who is fighting the player's people near each town, and once a
    /// town has been quiet for <see cref="FightOverTicks"/>, sends its free guards to carry living downed enemies (inside the town or up to
    /// <see cref="CaptiveReach"/> outside it) into the town's free cages, nearest guard to each. Cages go to the player's escaped slaves first,
    /// then to the captives nearest the town. Captives still lying inside the town once every cage is spoken for are carried out past its edge
    /// instead (escaped slaves excepted); those outside it are left where they lie until a cage frees up.
    /// </summary>
    void StepCaptives(World world)
    {
        var table = world.Characters;

        if (_captiveRetry.Count > 0)
        {
            try
            {
                _haulCharPruneScratch.Clear();
                foreach (var (cid, until) in _captiveRetry)
                    if (until <= world.Tick || !table.IsAlive(cid)) _haulCharPruneScratch.Add(cid);
                for (int i = 0; i < _haulCharPruneScratch.Count; i++) _captiveRetry.Remove(_haulCharPruneScratch[i]);
            }
            finally
            {
                _haulCharPruneScratch.Clear();
            }
        }
        PruneHaulFails(world);
        if (_noCarryOut.Count > 0)
            _noCarryOut.RemoveWhere(cid => !table.TryResolveNext(cid, out int ns) || !table.Next[ns].Alive
                || table.Cold(ns) is not { Medical: { Dead: false, Incapacitated: true } });

        if (_captiveJobs.Count > 0)
        {
            try
            {
                _captiveJobScratch.Clear();
                foreach (var pair in _captiveJobs) _captiveJobScratch.Add((pair.Key, pair.Value));
                for (int i = 0; i < _captiveJobScratch.Count; i++)
                    DriveCaptiveJob(world, _captiveJobScratch[i].GuardId, _captiveJobScratch[i].Job);
            }
            finally
            {
                _captiveJobScratch.Clear();
            }
        }

        if (world.Tick % 90 != 0) return;

        if (_foughtTown.Count > 0)
        {
            try
            {
                _haulCharPruneScratch.Clear();
                foreach (var (cid, seen) in _foughtTown)
                    if (world.Tick - seen > FoughtMemoryTicks || !table.IsAlive(cid)) _haulCharPruneScratch.Add(cid);
                for (int i = 0; i < _haulCharPruneScratch.Count; i++) _foughtTown.Remove(_haulCharPruneScratch[i]);
            }
            finally
            {
                _haulCharPruneScratch.Clear();
            }
        }

        var combat = _combat;
        var claimedCages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var j in _captiveJobs.Values) if (j.CageId is not null) claimedCages.Add(j.CageId);
        foreach (var r in _jailorRounds.Values) if (r.CageId is not null) claimedCages.Add(r.CageId);

        var live = LiveTowns(world);
        foreach (var (town, state) in live)
        {
            if (IsCityProperty(town)) continue;
            int playerFaction = town.Owner;
            var centre = Centre(town);
            float r2 = town.Radius * town.Radius;
            float reach = town.Radius + CaptiveReach, reach2 = reach * reach;

            // Who is fighting: the town's guards, anyone near fighting one of the player's people, any enemy still standing within reach.
            bool fighting = false;
            string? heldBy = null;   // who keeps the fight going, for the log
            var downed = new List<(CharacterId Id, Vector3 Pos, string Name, bool Inside, bool MayCarryOut)>();
            for (int s = 0; s < table.HighWater; s++)
            {
                if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: false } cold || cold.Faction == playerFaction || cold.Medical is { Dead: true }) continue;
                var pos = table.Next[s].Position;
                float d2 = TownDist2(world, pos, town);
                if (d2 > reach2) continue;
                if (cold.SlaveState == 1 && cold.SlaveOwner == playerFaction) continue;   // the town's own enslaved workers
                if (HasReleaseAmnesty(cold, playerFaction)) continue;
                var id = table.IdOf(s);

                if (cold.Medical is { Incapacitated: false })
                {
                    if (!cold.CarriedBy.IsNone || cold.InSomething == HeldState.Imprisoned) continue;
                    if (cold.InCombat && combat is not null && combat.StateOf(id) is { TargetSlot: >= 0 } cs
                        && table.Next[cs.TargetSlot].Alive && table.Cold(cs.TargetSlot) is { } targetCold && targetCold.Faction == playerFaction)
                    {
                        _foughtTown[id] = world.Tick;
                        fighting = true;
                        heldBy ??= $"{cold.Name} fighting your people";
                    }
                    else if (_foughtTown.ContainsKey(id)
                        || (_aggro is not null && AggroSystem.IsEnemy(_aggro.Relations, playerFaction, cold.Faction)
                            && IsEnemyThreatening(world, state.Key, id, d2, r2)))
                    {
                        fighting = true;   // an enemy on its feet in town, or just arrived beside it: not over yet
                        heldBy ??= $"{cold.Name} {(_foughtTown.ContainsKey(id) ? "fought the town lately" : d2 <= r2 ? "in town" : "just arrived beside the town")}";
                    }
                    continue;
                }

                if (!cold.CarriedBy.IsNone || cold.Race is not { Carriable: true } || SquadRegistry.IsAnimal(cold)) continue;
                if (_captiveRetry.ContainsKey(id) || CaptiveClaimed(id) || IsClaimedByOtherJailor(id) || ReachGivenUp(id, pos)) continue;
                if (!CageableHostile(id, cold, state, playerFaction) || ExecutedWhenDown(state, cold)) continue;
                downed.Add((id, pos, cold.Name, d2 <= r2, MayCarryOut(cold, playerFaction) && !_noCarryOut.Contains(id)));
            }

            // Gather the town's free guards; a guard in a fight keeps the town fighting.
            var workers = new List<(ulong Id, CharacterId C, Vector3 Pos)>();
            var carrying = new List<(ulong Id, CharacterCold Cold, int Slot)>();
            foreach (var (id, resident) in _residents)
            {
                if (resident.Town != state.Key || !IsGuardOrCustomGuard(id)) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || cold.Faction != playerFaction) continue;
                if (cold.InCombat) { fighting = true; continue; }
                if (_captiveJobs.ContainsKey(id) || _corpseJobs.ContainsKey(id) || _treating.ContainsKey(id) || _kitTrips.ContainsKey(id)
                    || _bedHealing.ContainsKey(id) || _hunts.ContainsKey(c) || _executions.ContainsKey(id) || IsInPrisonerConvoy(id)) continue;
                if (_pay.TryGetValue(id, out var pay) && pay.Unpaid > 0)
                {
                    if (CarriesCaptive(table, cold, playerFaction)) PutCaptiveDown(world, c, slot, cold.Carrying);
                    continue;
                }
                if (!cold.Carrying.IsNone) { carrying.Add((id, cold, slot)); continue; }
                if (table.Next[slot].Task == (byte)CharacterTask.Sleep || HoldsOtherOrder(world, slot, id)) continue;
                if (!InTown(world, table.Next[slot].Position, town)) continue;
                workers.Add((id, c, table.Next[slot].Position));
            }

            if (fighting || _mustered.ContainsKey(state.Key))
            {
                _lastFight[state.Key] = world.Tick;
                // Once a game hour while downed people wait: what holds the guards back (a player's log then shows why nobody is hauled).
                if (downed.Count > 0 && (!_haulHeldLogged.TryGetValue(state.Key, out double loggedAt) || world.GameHours - loggedAt >= 1.0))
                {
                    _haulHeldLogged[state.Key] = world.GameHours;
                    Log($"{town.Name}: {downed.Count} downed wait; the fight is not over: {heldBy ?? "the guards are mustered"}");
                }
                continue;
            }
            if (_lastFight.TryGetValue(state.Key, out long last) && world.Tick - last < FightOverTicks) continue;

            // Free cages in the town, nearest first is not needed: the cage order walks to the one named.
            var cages = new List<string>();
            if (AutoCagingAllowed(state))
            {
                var reservedCages = ReservedSlaveCages(world, town.Number, playerFaction);
                foreach (var cage in TownCages(world, town.Number, playerFaction))
                {
                    if (claimedCages.Contains(cage.Id) || CageGivenUp(cage.Id) || reservedCages.Contains(cage.Id)) continue;
                    if (FixtureRegistry.IsFree(table, cage) && CageAllowed(world, cage.Id))
                        cages.Add(cage.Id);
                }
            }

            // A guard still carrying a living captive (after a reload, or a hand-off from a fight) carries on to a cage. Only Fiefdom's own hauls give
            // a guard a living non-player to carry (guards take no player orders), so any such body is a captive; with no free cage it is carried
            // out of town when the guard is inside it, else put down to be fetched later.
            foreach (var (id, cold, slot) in carrying)
            {
                if (!CarriesCaptive(table, cold, playerFaction) || !table.TryResolveNext(cold.Carrying, out int bs) || table.Cold(bs) is not { } body) continue;
                if (cages.Count == 0)
                {
                    var at = table.Next[slot].Position;
                    if (InTown(world, at, town) && MayCarryOut(body, playerFaction) && !_noCarryOut.Contains(cold.Carrying)
                        && DumpPointFor(world, town, at, live, out var dump, out bool viaGate))
                    {
                        Log($"{town.Name}: {cold.Name} is still carrying {body.Name}; carrying them {(viaGate ? "outside the gate" : "out of town")}");
                        _captiveJobs[id] = new CaptiveJob
                        {
                            Town = state.Key, Target = cold.Carrying, TargetName = body.Name, Dump = dump, ViaGate = viaGate, PickedUp = true, WalkLimit = world.Tick + WalkTicks(0),
                        };
                    }
                    else
                    {
                        Log($"{town.Name}: {cold.Name} is still carrying {body.Name}; no free cage, put down");
                        PutCaptiveDown(world, world.LastingIds.Find(new LastingId(id)), slot, cold.Carrying);
                    }
                    continue;
                }
                string cageId = cages[0];
                cages.RemoveAt(0);
                claimedCages.Add(cageId);
                Log($"{town.Name}: {cold.Name} is still carrying {body.Name}; taking them to cage {cageId}");
                _captiveJobs[id] = new CaptiveJob
                {
                    Town = state.Key, Target = cold.Carrying, TargetName = body.Name, CageId = cageId, PickedUp = true, WalkLimit = world.Tick + WalkTicks(0),
                };
            }

            if (downed.Count == 0 || workers.Count == 0) continue;
            int downedCount = downed.Count, freeCages = cages.Count, freeGuards = workers.Count;
            bool announced = false;

            // Escaped slaves first (carrying them out would free them), then the captives nearest the town, each to the nearest free guard. Once
            // the cages run out, captives inside the town are carried out past its edge; those outside it wait for a cage.
            downed.Sort((a, b) => a.MayCarryOut != b.MayCarryOut ? (a.MayCarryOut ? 1 : -1)
                : Vector2.DistanceSquared(new(a.Pos.X, a.Pos.Z), centre).CompareTo(Vector2.DistanceSquared(new(b.Pos.X, b.Pos.Z), centre)));
            foreach (var captive in downed)
            {
                if (workers.Count == 0) break;
                string? cageId = null;
                Vector3? dump = null;
                bool viaGate = false;
                if (cages.Count > 0)
                {
                    cageId = cages[0];
                    cages.RemoveAt(0);
                    claimedCages.Add(cageId);
                }
                else if (captive.Inside && captive.MayCarryOut && !IsOutsideGate(world, town, captive.Pos)
                    && DumpPointFor(world, town, captive.Pos, live, out var d, out viaGate)) dump = d;
                else continue;

                int best = 0;
                for (int i = 1; i < workers.Count; i++)
                    if (Vector3.DistanceSquared(workers[i].Pos, captive.Pos) < Vector3.DistanceSquared(workers[best].Pos, captive.Pos)) best = i;
                var w = workers[best];
                workers.RemoveAt(best);

                if (!announced)
                {
                    Log($"{town.Name}: fight over; {downedCount} downed to take, {freeCages} free cage(s), {freeGuards} free guard(s)");
                    announced = true;
                }
                _captiveJobs[w.Id] = new CaptiveJob
                {
                    Town = state.Key, Target = captive.Id, TargetName = captive.Name, CageId = cageId, Dump = dump, ViaGate = viaGate,
                    WalkLimit = world.Tick + WalkTicks(Vector3.Distance(w.Pos, captive.Pos)),
                };
                EnqueueOrderForChar(world, w.C, new PickUpOrder([w.C], captive.Id) { Tick = world.Tick + 1 });
                int from = (int)Vector2.Distance(new(captive.Pos.X, captive.Pos.Z), centre);
                Log(cageId is not null
                    ? $"{town.Name}: {_residents[w.Id].Name} sent to cage {captive.Name} ({from} from the centre, town radius {(int)town.Radius})"
                    : $"{town.Name}: {_residents[w.Id].Name} sent to carry {captive.Name} out of town (no free cage; {from} from the centre, town radius {(int)town.Radius})");
            }
        }
    }

    /// <summary>
    /// Every tick while hauls run: the tick a guard lifts their captive, gives the put-in-cage order at once. Out past the town's edge the guard
    /// package's own patrol goal takes over a guard left idle with a body, and starting it drops the body, so the once-a-second step comes too late.
    /// </summary>
    void CatchCaptivePickups(World world)
    {
        var table = world.Characters;
        foreach (var (guardId, job) in _captiveJobs)
        {
            if (job.Dump is { } dump)
            {
                if (job.Dropping) continue;
                var dg = world.LastingIds.Find(new LastingId(guardId));
                if (dg.IsNone || !table.TryResolveNext(dg, out int ds) || table.Cold(ds) is not { } dcold || dcold.Carrying != job.Target) continue;
                var at = table.Next[ds].Position;
                if (!job.CagingSent)
                {
                    if (world.GiveOrder(dg, TaskType.MoveCusOrdered, point: dump).Verdict != OrderVerdict.Run) continue;
                    // A guard picked up again after a load is already carrying (and was reported then): no second "lifted" line.
                    if (!job.PickedUp) Log($"{TownName(world, job.Town)}: {dcold.Name} lifted {job.TargetName}, carrying them out of town");
                    job.PickedUp = true;
                    job.CagingSent = true;
                    job.WalkLimit = world.Tick + WalkTicks(Vector3.Distance(at, dump));
                }
                else if (Vector2.DistanceSquared(new(at.X, at.Z), new(dump.X, dump.Z)) <= 36f * 36f)
                {
                    // Set down the tick the guard arrives: left idle out here with a body, the patrol goal would take over and drop it anyway.
                    if (world.GiveOrder(dg, TaskType.PutDownObject, point: at).Verdict != OrderVerdict.Run) _carry?.LetGo(world, ds);
                    job.Dropping = true;
                }
                continue;
            }
            if (job.CagingSent || job.CageId is null) continue;
            var gc = world.LastingIds.Find(new LastingId(guardId));
            if (gc.IsNone || !table.TryResolveNext(gc, out int slot) || table.Cold(slot) is not { } cold || cold.Carrying != job.Target) continue;
            if (world.Fixtures.Find(job.CageId) is not { } cage || !FixtureRegistry.IsFree(table, cage)) continue;   // the slow step picks another
            if (world.GiveOrder(gc, TaskType.PutInCage, site: job.CageId).Verdict != OrderVerdict.Run) continue;
            if (!job.PickedUp) Log($"{TownName(world, job.Town)}: {cold.Name} lifted {job.TargetName}, taking them to the cage");
            job.PickedUp = true;
            job.CagingSent = true;
            job.WalkLimit = world.Tick + WalkTicks(Vector3.Distance(table.Next[slot].Position, cage.Position));
        }
    }

    /// <summary>
    /// Advances one captive haul: pick the captive up, take them to the cage, and report once they are locked in. Gives up (and lets the captive be
    /// tried again later) when the guard is hurt, unpaid or drawn into a fight, the captive wakes, dies or is taken by someone else, or a walk runs
    /// past its time.
    /// </summary>
    void DriveCaptiveJob(World world, ulong guardId, CaptiveJob job)
    {
        var table = world.Characters;
        var gc = world.LastingIds.Find(new LastingId(guardId));
        if (gc.IsNone || !table.TryResolveNext(gc, out int slot) || !table.Next[slot].Alive
            || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false } } cold || !IsHumanMember(world, cold)
            || cold.InCombat)
        {
            Log($"{TownName(world, job.Town)}: {(_residents.TryGetValue(guardId, out var gr) ? gr.Name : "a guard")} stopped hauling {job.TargetName} (guard gone, down or fighting)");
            _captiveJobs.Remove(guardId);
            return;
        }
        if (_mustered.ContainsKey(job.Town) || _hunts.ContainsKey(gc))
        {
            // The captain's muster or a hunt has taken the guard: end the haul now rather than let its walk run out and count against the body.
            Log($"{TownName(world, job.Town)}: {cold.Name} stopped hauling {job.TargetName} ({(_hunts.ContainsKey(gc) ? "sent to attack" : "mustered")})");
            if (cold.Carrying == job.Target) PutCaptiveDown(world, gc, slot, job.Target);
            _captiveJobs.Remove(guardId);
            return;
        }
        if (_pay.TryGetValue(guardId, out var pay) && pay.Unpaid > 0)
        {
            Log($"{TownName(world, job.Town)}: {cold.Name} stopped hauling {job.TargetName} (unpaid)");
            if (cold.Carrying == job.Target) PutCaptiveDown(world, gc, slot, job.Target);
            _captiveJobs.Remove(guardId);
            return;
        }

        if (!table.TryResolveNext(job.Target, out int ts) || !table.Next[ts].Alive || table.Cold(ts) is not { Medical.Dead: false } target)
        {
            Log($"{TownName(world, job.Town)}: {cold.Name} stopped hauling {job.TargetName} (they died)");
            _captiveJobs.Remove(guardId);
            return;
        }

        if (HasReleaseAmnesty(target, cold.Faction))
        {
            if (cold.Carrying == job.Target) PutCaptiveDown(world, gc, slot, job.Target);
            _captiveJobs.Remove(guardId);
            return;
        }

        if (target.IsImprisoned)
        {
            TownOf(job.Town).Tell(world.GameHours, $"{cold.Name} locked {target.Name} in a cage");
            Log($"{TownName(world, job.Town)}: guard {cold.Name} caged {target.Name}");
            _captiveJobs.Remove(guardId);
            return;
        }

        if (job.Dump is { } doneDump && job.PickedUp && target.CarriedBy.IsNone && FindTown(world, job.Town) is { } outOf)
        {
            var tsPos = table.Next[ts].Position;
            bool carriedOut = job.ViaGate
                ? (Vector2.DistanceSquared(new(tsPos.X, tsPos.Z), new(doneDump.X, doneDump.Z)) <= 60f * 60f || IsOutsideGate(world, outOf, tsPos))
                : !InAnyTown(world, tsPos, LiveTowns(world));
            if (carriedOut)
            {
                if (job.ViaGate) _noCarryOut.Add(job.Target);
                TownOf(job.Town).Tell(world.GameHours, $"{cold.Name} carried {target.Name} {(job.ViaGate ? "outside the gate" : "out of town")} (no free cage)");
                Log($"{outOf.Name}: guard {cold.Name} carried {target.Name} {(job.ViaGate ? "outside the gate" : "out of town")}");
                _captiveJobs.Remove(guardId);
                return;
            }
        }

        if (cold.Carrying == job.Target)
        {
            if (!job.PickedUp)
            {
                job.PickedUp = true;
            }

            if (job.Dump is { } dump)
            {
                var at = table.Next[slot].Position;
                if (world.Tick > job.WalkLimit)
                {
                    bool alreadyOut = job.ViaGate && FindTown(world, job.Town) is { } vt && IsOutsideGate(world, vt, at);
                    if (!alreadyOut && InAnyTown(world, at, LiveTowns(world)))
                    {
                        Log($"{TownName(world, job.Town)}: {cold.Name} gave up carrying {job.TargetName} out of town (walk too long); put down, left for a cage");
                        _noCarryOut.Add(job.Target);
                        PutCaptiveDown(world, gc, slot, job.Target);
                        _captiveJobs.Remove(guardId);
                    }
                    else if (!job.Dropping)
                    {
                        // Already out of the town (or past the gate): set down here, and the next step reports it as carried out.
                        if (world.GiveOrder(gc, TaskType.PutDownObject, point: at).Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
                        job.Dropping = true;
                    }
                }
                else if (!job.Dropping && (!job.CagingSent || table.Next[slot].Task != (byte)CharacterTask.GoTo))
                {
                    // Given again whenever the guard stops short of the drop point, as body clearing does.
                    if (world.GiveOrder(gc, TaskType.MoveCusOrdered, point: dump).Verdict == OrderVerdict.Run && !job.CagingSent)
                    {
                        job.CagingSent = true;
                        job.WalkLimit = world.Tick + WalkTicks(Vector3.Distance(at, dump));
                    }
                }
                return;
            }

            var cage = job.CageId is not null ? world.Fixtures.Find(job.CageId) : null;
            if (cage is null || !FixtureRegistry.IsFree(table, cage))
            {
                // The cage was taken meanwhile: the next free one in the town, else carry the captive out of town when inside it, else put them
                // down to try later.
                cage = null;
                var town = FindTown(world, job.Town);
                if (town is not null && AutoCagingAllowed(TownOf(KeyOf(town)!)))
                {
                    var reservedCages = ReservedSlaveCages(world, town.Number, town.Owner);
                    foreach (var c in TownCages(world, town.Number, town.Owner))
                    {
                        if (FixtureRegistry.IsFree(table, c) && CageAllowed(world, c.Id)
                            && !CageGivenUp(c.Id) && !reservedCages.Contains(c.Id)
                            && !_captiveJobs.Values.Any(j => j != job && j.CageId == c.Id)
                            && !_jailorRounds.Values.Any(r => r.CageId == c.Id)) { cage = c; break; }
                    }
                }
                if (cage is null)
                {
                    var at = table.Next[slot].Position;
                    if (town is not null && InTown(world, at, town) && MayCarryOut(target, town.Owner) && !_noCarryOut.Contains(job.Target)
                        && DumpPointFor(world, town, at, LiveTowns(world), out var outPoint, out bool viaGate))
                    {
                        Log($"{town.Name}: {cold.Name} found no free cage for {job.TargetName}; carrying them {(viaGate ? "outside the gate" : "out of town")}");
                        job.CageId = null;
                        job.Dump = outPoint;
                        job.ViaGate = viaGate;
                        job.CagingSent = false;
                        if (world.GiveOrder(gc, TaskType.MoveCusOrdered, point: outPoint).Verdict == OrderVerdict.Run)
                        {
                            job.CagingSent = true;
                            job.WalkLimit = world.Tick + WalkTicks(Vector3.Distance(at, outPoint));
                        }
                        return;
                    }
                    Log($"{TownName(world, job.Town)}: {cold.Name} found no free cage for {job.TargetName}; put down to try later");
                    PutCaptiveDown(world, gc, slot, job.Target);
                    _captiveJobs.Remove(guardId);
                    return;
                }
                job.CageId = cage.Id;
                job.CagingSent = false;
            }

            if (!job.CagingSent)
            {
                if (world.GiveOrder(gc, TaskType.PutInCage, site: cage.Id).Verdict != OrderVerdict.Run)
                    world.Defer(new PutInCageOrder([gc]) { Tick = world.Tick + 1, Cage = cage.Id });
                job.CagingSent = true;
                job.WalkLimit = world.Tick + WalkTicks(Vector3.Distance(table.Next[slot].Position, cage.Position));
            }
            else if (world.Tick > job.WalkLimit)
            {
                Log($"{TownName(world, job.Town)}: {cold.Name} gave up taking {job.TargetName} to the cage (walk too long); put down to try later");
                if (job.CageId is not null) NoteCageFailure(world.Tick, job.CageId, TownName(world, job.Town));
                PutCaptiveDown(world, gc, slot, job.Target);
                _captiveJobs.Remove(guardId);
            }
            return;
        }

        // Not carrying: dropped on the way, or not yet picked up.
        if (job.PickedUp || !target.CarriedBy.IsNone || !target.Medical.Incapacitated)
        {
            if (job.PickedUp && target.CarriedBy.IsNone && target.Medical.Incapacitated)
            {
                _captiveRetry[job.Target] = world.Tick + 900;
                if (job.Dump is not null) _noCarryOut.Add(job.Target);
            }
            Log($"{TownName(world, job.Town)}: {cold.Name} stopped going for {job.TargetName} ({(job.PickedUp ? "dropped on the way" : !target.CarriedBy.IsNone ? "someone else has them" : "they came round")}; now {(CharacterTask)table.Next[slot].Task}, running {cold.Running?.Row}, held {PlayerOrders.Holds(world, slot)}, sleep-bed {_bedHealing.ContainsKey(guardId)}, mustered {_mustered.ContainsKey(job.Town)})");
            _captiveJobs.Remove(guardId);
            return;
        }
        if (world.Tick > job.WalkLimit)
        {
            Log($"{TownName(world, job.Town)}: {cold.Name} gave up reaching {job.TargetName} (walk too long; now {(CharacterTask)table.Next[slot].Task}, running {cold.Running?.Row}, held {PlayerOrders.Holds(world, slot)}); will try again later");
            if (PlayerOrders.Holds(world, slot) && !_hunts.ContainsKey(gc)) EnqueueOrderForChar(world, gc, new StopCommand([gc]) { Tick = world.Tick + 1 });
            _captiveRetry[job.Target] = world.Tick + 900;
            NoteReachFailure(world.Tick, job.Target, table.Next[ts].Position, TownName(world, job.Town), job.TargetName);
            _captiveJobs.Remove(guardId);
        }
    }

    void PutCaptiveDown(World world, CharacterId gc, int slot, CharacterId captive)
    {
        var put = world.GiveOrder(gc, TaskType.PutDownObject, point: world.Characters.Next[slot].Position);
        if (put.Verdict != OrderVerdict.Run) _carry?.LetGo(world, slot);
        _captiveRetry[captive] = world.Tick + 900;
    }

    /// <summary>
    /// Whether <paramref name="cold"/> is carrying a living, knocked-out non-player who is not imprisoned.
    /// </summary>
    static bool CarriesCaptive(CharacterTable table, CharacterCold cold, int townOwner) =>
        !cold.Carrying.IsNone && table.TryResolveNext(cold.Carrying, out int bs) && table.Next[bs].Alive
        && table.Cold(bs) is { IsImprisoned: false, Medical: { Dead: false, Incapacitated: true } } b && b.Faction != townOwner;

    #endregion
}
