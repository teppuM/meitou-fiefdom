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
    static string TownName(World world, string key) => FindTown(world, key)?.Name ?? key;

    static long WalkTicks(float distance) => 1800 + (long)(distance * 4);

    sealed class CaptiveJob
    {
        public string Town = "";
        public CharacterId Target;
        public string TargetName = "";
        public string? CageId;
        public bool PickedUp;
        public bool CagingSent;
        public long WalkLimit;
    }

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
    /// Whether <paramref name="cold"/> counts as hostile for caging: an escaped slave of the player's, the player's enemy, a race the town attacks
    /// on sight, or someone seen fighting the player's people near a town.
    /// </summary>
    bool CageableHostile(CharacterId id, CharacterCold cold, TownState state, int playerFaction) =>
        (cold.SlaveState == 2 && cold.SlaveOwner == playerFaction)
        || (_aggro is not null && AggroSystem.IsEnemy(_aggro.Relations, playerFaction, cold.Faction))
        || (cold.Race is { StringId: { } raceId } && state.AttackOnSight.Contains(raceId))
        || _foughtTown.ContainsKey(id);

    /// <summary>
    /// Every second: drives the guards' captive hauls. Every three seconds: notes who is fighting the player's people near each town, and once a
    /// town has been quiet for <see cref="FightOverTicks"/>, sends its free guards to carry living downed enemies (inside the town or up to
    /// <see cref="CaptiveReach"/> outside it) into the town's free cages, nearest guard to each.
    /// </summary>
    void StepCaptives(World world)
    {
        var table = world.Characters;

        foreach (var (cid, until) in _captiveRetry.ToList())
            if (until <= world.Tick || !table.IsAlive(cid)) _captiveRetry.Remove(cid);

        foreach (var (guardId, job) in _captiveJobs.ToList())
            DriveCaptiveJob(world, guardId, job);

        if (world.Tick % 90 != 0) return;

        foreach (var (cid, seen) in _foughtTown.ToList())
            if (world.Tick - seen > FoughtMemoryTicks || !table.IsAlive(cid)) _foughtTown.Remove(cid);

        var combat = _combat;
        int playerFaction = world.Player.Faction;
        var claimedCages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var j in _captiveJobs.Values) if (j.CageId is not null) claimedCages.Add(j.CageId);
        foreach (var r in _jailorRounds.Values) if (r.CageId is not null) claimedCages.Add(r.CageId);

        foreach (var (town, state) in LiveTowns(world))
        {
            var centre = Centre(town);
            float r2 = town.Radius * town.Radius;
            float reach = town.Radius + CaptiveReach, reach2 = reach * reach;

            // Who is fighting: the town's guards, anyone near fighting one of the player's people, any enemy still standing within reach.
            bool fighting = false;
            var downed = new List<(CharacterId Id, Vector3 Pos, string Name, int Slot)>();
            for (int s = 0; s < table.HighWater; s++)
            {
                if (!table.Next[s].Alive || table.Cold(s) is not { IsPlayer: false, IsImprisoned: false } cold || cold.Medical is { Dead: true }) continue;
                var pos = table.Next[s].Position;
                float d2 = Vector2.DistanceSquared(new(pos.X, pos.Z), centre);
                if (d2 > reach2) continue;
                if (cold.SlaveState == 1 && cold.SlaveOwner == playerFaction) continue;   // the town's own enslaved workers
                var id = table.IdOf(s);

                if (cold.Medical is { Incapacitated: false })
                {
                    if (!cold.CarriedBy.IsNone || cold.InSomething == HeldState.Imprisoned) continue;
                    if (cold.InCombat && combat is not null && combat.StateOf(id) is { TargetSlot: >= 0 } cs
                        && table.Next[cs.TargetSlot].Alive && table.Cold(cs.TargetSlot) is { IsPlayer: true })
                    {
                        _foughtTown[id] = world.Tick;
                        fighting = true;
                    }
                    else if (_foughtTown.ContainsKey(id)
                        || (_aggro is not null && AggroSystem.IsEnemy(_aggro.Relations, playerFaction, cold.Faction)))
                        fighting = true;   // an enemy still on its feet near the town: not over yet
                    continue;
                }

                if (!cold.CarriedBy.IsNone || cold.Race is not { Carriable: true } || SquadRegistry.IsAnimal(cold)) continue;
                if (_captiveRetry.ContainsKey(id) || CaptiveClaimed(id) || IsClaimedByOtherJailor(id)) continue;
                if (!CageableHostile(id, cold, state, playerFaction)) continue;
                downed.Add((id, pos, cold.Name, s));
            }

            // Gather the town's free guards; a guard in a fight keeps the town fighting.
            var workers = new List<(ulong Id, CharacterId C, Vector3 Pos)>();
            var carrying = new List<(ulong Id, CharacterCold Cold, int Slot)>();
            foreach (var (id, resident) in _residents)
            {
                if (resident.Town != state.Key || !IsGuard(id)) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold) continue;
                if (cold.InCombat) { fighting = true; continue; }
                if (_captiveJobs.ContainsKey(id) || _corpseJobs.ContainsKey(id) || _treating.ContainsKey(id) || _kitTrips.ContainsKey(id)
                    || _bedHealing.ContainsKey(id) || _hunts.ContainsKey(c)) continue;
                if (_pay.TryGetValue(id, out var pay) && pay.Unpaid > 0)
                {
                    if (CarriesCaptive(table, cold)) PutCaptiveDown(world, c, slot, cold.Carrying);
                    continue;
                }
                if (!cold.Carrying.IsNone) { carrying.Add((id, cold, slot)); continue; }
                if (table.Next[slot].Task == (byte)CharacterTask.Sleep || PlayerOrders.Holds(world, slot)) continue;
                if (!InTown(table.Next[slot].Position, town)) continue;
                workers.Add((id, c, table.Next[slot].Position));
            }

            if (fighting || _mustered.ContainsKey(state.Key)) { _lastFight[state.Key] = world.Tick; continue; }
            if (_lastFight.TryGetValue(state.Key, out long last) && world.Tick - last < FightOverTicks) continue;

            // Free cages in the town, nearest first is not needed: the cage order walks to the one named.
            var cages = new List<string>();
            foreach (var site in world.Buildings.All)
            {
                if (!site.Complete || site.Owner != playerFaction || TownOf(world, site) != town.Number || claimedCages.Contains(site.Id)) continue;
                if (world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage } cage && FixtureRegistry.IsFree(table, cage)) cages.Add(site.Id);
            }

            // A guard still carrying a living captive (after a reload, or a hand-off from a fight) carries on to a cage. Only Fiefdom's own hauls give
            // a guard a living non-player to carry (guards take no player orders), so any such body is a captive; with no free cage it is put down
            // to be fetched later.
            foreach (var (id, cold, slot) in carrying)
            {
                if (!CarriesCaptive(table, cold) || !table.TryResolveNext(cold.Carrying, out int bs) || table.Cold(bs) is not { } body) continue;
                if (cages.Count == 0)
                {
                    PutCaptiveDown(world, world.LastingIds.Find(new LastingId(id)), slot, cold.Carrying);
                    continue;
                }
                string cageId = cages[0];
                cages.RemoveAt(0);
                claimedCages.Add(cageId);
                _captiveJobs[id] = new CaptiveJob
                {
                    Town = state.Key, Target = cold.Carrying, TargetName = body.Name, CageId = cageId, PickedUp = false, WalkLimit = world.Tick + WalkTicks(0),
                };
            }

            if (downed.Count == 0 || workers.Count == 0 || cages.Count == 0) continue;

            // Nearest captives to the town first, each to the nearest free guard.
            downed.Sort((a, b) => Vector2.DistanceSquared(new(a.Pos.X, a.Pos.Z), centre).CompareTo(Vector2.DistanceSquared(new(b.Pos.X, b.Pos.Z), centre)));
            foreach (var captive in downed)
            {
                if (workers.Count == 0 || cages.Count == 0) break;
                int best = 0;
                for (int i = 1; i < workers.Count; i++)
                    if (Vector3.DistanceSquared(workers[i].Pos, captive.Pos) < Vector3.DistanceSquared(workers[best].Pos, captive.Pos)) best = i;
                var w = workers[best];
                workers.RemoveAt(best);
                string cageId = cages[0];
                cages.RemoveAt(0);
                claimedCages.Add(cageId);

                _captiveJobs[w.Id] = new CaptiveJob
                {
                    Town = state.Key, Target = captive.Id, TargetName = captive.Name, CageId = cageId, WalkLimit = world.Tick + WalkTicks(Vector3.Distance(w.Pos, captive.Pos)),
                };
                world.Commands.Enqueue(new PickUpOrder([w.C], captive.Id) { Tick = world.Tick + 1 });
                Log($"{town.Name}: {_residents[w.Id].Name} sent to cage {captive.Name}");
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
            if (job.CagingSent || job.CageId is null) continue;
            var gc = world.LastingIds.Find(new LastingId(guardId));
            if (gc.IsNone || !table.TryResolveNext(gc, out int slot) || table.Cold(slot) is not { } cold || cold.Carrying != job.Target) continue;
            if (world.Fixtures.Find(job.CageId) is not { } cage || !FixtureRegistry.IsFree(table, cage)) continue;   // the slow step picks another
            if (world.GiveOrder(gc, TaskType.PutInCage, site: job.CageId).Verdict != OrderVerdict.Run) continue;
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
            || table.Cold(slot) is not { IsPlayer: true, Medical: { Dead: false, Incapacitated: false } } cold
            || cold.InCombat)
        {
            _captiveJobs.Remove(guardId);
            return;
        }
        if (_pay.TryGetValue(guardId, out var pay) && pay.Unpaid > 0)
        {
            if (cold.Carrying == job.Target) PutCaptiveDown(world, gc, slot, job.Target);
            _captiveJobs.Remove(guardId);
            return;
        }

        if (!table.TryResolveNext(job.Target, out int ts) || !table.Next[ts].Alive || table.Cold(ts) is not { Medical.Dead: false } target)
        {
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

        if (cold.Carrying == job.Target)
        {
            if (!job.PickedUp)
            {
                job.PickedUp = true;
            }

            var cage = job.CageId is not null ? world.Fixtures.Find(job.CageId) : null;
            if (cage is null || !FixtureRegistry.IsFree(table, cage))
            {
                // The cage was taken meanwhile: the next free one in the town, else put the captive down to try later.
                cage = null;
                if (FindTown(world, job.Town) is { } town)
                    foreach (var site in world.Buildings.All)
                    {
                        if (!site.Complete || site.Owner != world.Player.Faction || TownOf(world, site) != town.Number) continue;
                        if (world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage } c && FixtureRegistry.IsFree(table, c)
                            && !_captiveJobs.Values.Any(j => j != job && j.CageId == site.Id)
                            && !_jailorRounds.Values.Any(r => r.CageId == site.Id)) { cage = c; break; }
                    }
                if (cage is null)
                {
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
                PutCaptiveDown(world, gc, slot, job.Target);
                _captiveJobs.Remove(guardId);
            }
            return;
        }

        // Not carrying: dropped on the way, or not yet picked up.
        if (job.PickedUp || !target.CarriedBy.IsNone || !target.Medical.Incapacitated)
        {
            Log($"{TownName(world, job.Town)}: {cold.Name} stopped going for {job.TargetName} ({(job.PickedUp ? "dropped on the way" : !target.CarriedBy.IsNone ? "someone else has them" : "they came round")}; now {(CharacterTask)table.Next[slot].Task}, running {cold.Running?.Row}, held {PlayerOrders.Holds(world, slot)}, sleep-bed {_bedHealing.ContainsKey(guardId)}, mustered {_mustered.ContainsKey(job.Town)})");
            _captiveJobs.Remove(guardId);
            return;
        }
        if (world.Tick > job.WalkLimit)
        {
            Log($"{TownName(world, job.Town)}: {cold.Name} gave up reaching {job.TargetName} (walk too long; now {(CharacterTask)table.Next[slot].Task}, running {cold.Running?.Row}, held {PlayerOrders.Holds(world, slot)}); will try again later");
            if (PlayerOrders.Holds(world, slot) && !_hunts.ContainsKey(gc)) world.Commands.Enqueue(new StopCommand([gc]) { Tick = world.Tick + 1 });
            _captiveRetry[job.Target] = world.Tick + 900;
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
    static bool CarriesCaptive(CharacterTable table, CharacterCold cold) =>
        !cold.Carrying.IsNone && table.TryResolveNext(cold.Carrying, out int bs) && table.Next[bs].Alive
        && table.Cold(bs) is { IsPlayer: false, IsImprisoned: false, Medical: { Dead: false, Incapacitated: true } };

    #endregion
}
