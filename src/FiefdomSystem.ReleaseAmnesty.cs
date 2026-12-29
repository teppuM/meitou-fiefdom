using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Prisoner release safe passage and exit amnesty

    /// <summary>
    /// Hard upper bound (in game hours) on safe passage after release so someone trapped behind a locked door cannot hold permanent immunity.
    /// </summary>
    internal const double ReleaseAmnestyMaxHours = 4.0;

    /// <summary>
    /// Extra flee amnesty (in game hours) kept after a released prisoner clears the town perimeter so guards do not chase them past the gate
    /// and they do not turn back to pick a fight.
    /// </summary>
    internal const double ReleaseAmnestyPostExitHours = 0.5;

    /// <summary>
    /// Engine access pass granted on release (in game hours) so guards do not book trespassing while the prisoner walks out.
    /// </summary>
    const double ReleaseAccessPassHours = 1.5;

    /// <summary>
    /// Distance past a town's radius a released prisoner must travel to count as having cleared the town.
    /// </summary>
    internal const float ReleaseClearMargin = 180f;

    /// <summary>
    /// Target departure distance past a town's gate or radius (strictly beyond the 500-unit muster/captive/medic watch ring) so released
    /// prisoners actively move well away from town before amnesty ends.
    /// </summary>
    internal const float ReleaseFarDistance = 620f;

    /// <summary>
    /// Distance past <c>town.Radius</c> at which a departing prisoner has cleared every 500-unit town scanner and amnesty may finish cleanly.
    /// </summary>
    internal const float ReleaseDropMargin = 560f;

    /// <summary>
    /// Minimum ticks between move-order refreshes when keeping a released non-player prisoner moving away from town.
    /// </summary>
    const long ReleaseMoveCooldownTicks = 90;

    sealed class ReleaseAmnesty
    {
        public string TownKey = "";
        public int TownOwner;
        public double UntilGameHours;
        public double ClearAtHours = double.NaN;
        public Vector3 ExitTarget;
        public bool LeftTown;
        public long LastMoveTick;
        public int Stalls;
    }

    /// <summary>
    /// Active safe-passage and flee-amnesty entries for released prisoners and departing freed slaves, keyed by lasting id (saved in format 48).
    /// </summary>
    readonly SortedDictionary<ulong, ReleaseAmnesty> _releaseAmnesty = [];

    /// <summary>
    /// Immutable lock-free snapshot of active amnesty lasting ids to releasing town owner faction, read concurrently by
    /// <see cref="ICombatEngageFilter.Allows"/> on worker threads. Replaced atomically on every <see cref="_releaseAmnesty"/> mutation.
    /// </summary>
    Dictionary<ulong, int>? _amnestyOwnerSnapshot;

    /// <summary>
    /// Vanilla right-click "Set Free" releases noticed by <see cref="HeldStateChanged"/> (which must not mutate characters), drained on the
    /// next serial step to grant the same safe passage and exit departure as Fiefdom's own "Let go" button. Runtime only.
    /// </summary>
    readonly List<(CharacterId Prisoner, string TownKey)> _pendingVanillaReleases = [];

    void RefreshAmnestySnapshot()
    {
        if (_releaseAmnesty.Count == 0)
        {
            Volatile.Write(ref _amnestyOwnerSnapshot, null);
            return;
        }
        var copy = new Dictionary<ulong, int>(_releaseAmnesty.Count);
        foreach (var (lid, a) in _releaseAmnesty) copy[lid] = a.TownOwner;
        Volatile.Write(ref _amnestyOwnerSnapshot, copy);
    }

    void ClearReleaseAmnesty()
    {
        _releaseAmnesty.Clear();
        Volatile.Write(ref _amnestyOwnerSnapshot, null);
    }

    /// <summary>
    /// Whether <paramref name="cold"/> currently holds safe passage / exit amnesty from <paramref name="townOwner"/>.
    /// </summary>
    internal bool HasReleaseAmnesty(CharacterCold cold, int townOwner) =>
        !cold.LastingId.IsNone
        && _releaseAmnesty.TryGetValue(cold.LastingId.Value, out var a)
        && a.TownOwner == townOwner;

    /// <summary>
    /// Whether <paramref name="cold"/> currently holds safe passage / exit amnesty from <paramref name="state"/>'s town.
    /// </summary>
    internal bool HasTownReleaseAmnesty(TownState state, CharacterCold cold) =>
        !cold.LastingId.IsNone
        && _releaseAmnesty.TryGetValue(cold.LastingId.Value, out var a)
        && a.TownKey == state.Key;

    internal Vector3? ReleaseExitTargetOf(ulong lid) =>
        _releaseAmnesty.TryGetValue(lid, out var a) ? a.ExitTarget : null;

    /// <summary>
    /// Engine engagement filter (<see cref="ICombatEngageFilter"/>): prevents the releasing town's guards, turrets, and residents from attacking
    /// a released prisoner on safe passage or exit amnesty (unless the player explicitly picked them or is defending an ally), and prevents the
    /// released prisoner from initiating fights against the releasing town's faction while fleeing. Pure, lock-free, and safe on worker threads.
    /// </summary>
    public bool Allows(World world, in EngageAsk ask)
    {
        var snap = Volatile.Read(ref _amnestyOwnerSnapshot);
        if (snap is null || snap.Count == 0) return true;

        var table = world.Characters;
        if (!table.TryResolveNext(ask.Attacker, out int aSlot) || !table.TryResolveNext(ask.Target, out int tSlot))
            return true;
        var aCold = table.Cold(aSlot);
        var tCold = table.Cold(tSlot);
        if (aCold is null || tCold is null) return true;

        if (!tCold.LastingId.IsNone
            && snap.TryGetValue(tCold.LastingId.Value, out int targetTownOwner)
            && aCold.Faction == targetTownOwner)
        {
            return ask.Picked || ask.Defensive;
        }

        if (!aCold.LastingId.IsNone
            && snap.TryGetValue(aCold.LastingId.Value, out int attackerTownOwner)
            && tCold.Faction == attackerTownOwner)
        {
            return ask.Defensive || (ask.Picked && aCold.IsPlayer);
        }

        return true;
    }

    /// <summary>
    /// Engine held-state observer (<see cref="IHeldStateObserver"/>): detects when the player's own people free a non-slave prisoner via
    /// Kenshi's native right-click "Set Free" on a town cage, queuing them for safe passage and exit departure on the next serial step.
    /// Never mutates characters or world state.
    /// </summary>
    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        if (change is not { Before: HeldState.Imprisoned, After: HeldState.None, Cause: HeldCause.Released, Fixture: { Length: > 0 } cageId })
            return;
        if (change.By.IsNone) return;
        if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } cageSite) return;
        int townNum = TownOf(world, cageSite);
        if (townNum <= 0 || world.Buildings.FindTown(townNum) is not { } town || !IsFiefdom(world, town)
            || KeyOf(town) is not { } townKey || cageSite.Owner != town.Owner)
            return;

        var table = world.Characters;
        if (!table.TryResolveNext(change.By, out int bySlot) || table.Cold(bySlot)?.Faction != town.Owner)
            return;
        if (!table.TryResolveNext(change.Character, out int pSlot) || table.Cold(pSlot) is not { Medical.Dead: false } pc)
            return;
        if (pc.Faction == town.Owner || pc.SlaveState == 1) return;
        if (!pc.LastingId.IsNone && (_releaseAmnesty.ContainsKey(pc.LastingId.Value) || _slaves.ContainsKey(pc.LastingId.Value)))
            return;

        _pendingVanillaReleases.Add((change.Character, townKey));
    }

    void DrainPendingVanillaReleases(World world)
    {
        if (_pendingVanillaReleases.Count == 0) return;
        var table = world.Characters;
        for (int i = 0; i < _pendingVanillaReleases.Count; i++)
        {
            var (prisoner, townKey) = _pendingVanillaReleases[i];
            if (FindTown(world, townKey) is not { } town) continue;
            if (!table.TryResolveNext(prisoner, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical.Dead: false, IsImprisoned: false } cold) continue;
            if (cold.Faction == town.Owner || cold.SlaveState == 1) continue;
            if (!cold.LastingId.IsNone && (_releaseAmnesty.ContainsKey(cold.LastingId.Value) || _slaves.ContainsKey(cold.LastingId.Value)))
                continue;
            GrantReleaseAmnesty(world, town, TownOf(townKey), prisoner, slot, cold);
        }
        _pendingVanillaReleases.Clear();
    }

    /// <summary>
    /// Releases a caged prisoner from <paramref name="town"/> and grants them safe passage plus an exit amnesty period to flee away from town.
    /// </summary>
    bool ReleasePrisonerWithSafePassage(World world, PlayerTown town, TownState state, CharacterId prisoner)
    {
        if (!world.Fixtures.Release(world, prisoner, town.Owner, jailer: true)) return false;
        if (world.Characters.TryResolveNext(prisoner, out int slot) && world.Characters.Cold(slot) is { } cold)
            GrantReleaseAmnesty(world, town, state, prisoner, slot, cold);
        return true;
    }

    /// <summary>
    /// Grants safe passage and a flee-amnesty departure order to <paramref name="prisoner"/> after release from <paramref name="town"/>.
    /// Rival human player characters receive safe passage without having their movement hijacked; non-player characters are directed straight
    /// away from town past the gate or perimeter.
    /// </summary>
    internal void GrantReleaseAmnesty(World world, PlayerTown town, TownState state, CharacterId prisoner, int slot, CharacterCold cold)
    {
        if (cold.Faction == town.Owner || cold.Medical is { Dead: true }) return;

        ulong lid = world.LastingIds.GetOrGive(prisoner).Value;
        cold.Freed = true;
        EngineHooks.SetAccessPassUntil(cold, world.GameHours + ReleaseAccessPassHours);

        _foughtTown.Remove(prisoner);
        _nearSince.Remove((state.Key, prisoner));
        _sentences.Remove(lid);
        _policySentences.Remove(lid);
        CallOffHuntsOn(world, town.Owner, prisoner);
        CancelHaulsOn(world, town.Owner, prisoner);
        ForgiveReleaseTempEnemy(world, town, prisoner, cold);

        var pos = world.Characters.Next[slot].Position;
        var exitTarget = ComputeReleaseExitPoint(world, town, pos, angleStep: 0);
        var entry = new ReleaseAmnesty
        {
            TownKey = state.Key,
            TownOwner = town.Owner,
            UntilGameHours = world.GameHours + ReleaseAmnestyMaxHours,
            ClearAtHours = double.NaN,
            ExitTarget = exitTarget,
            LeftTown = false,
            LastMoveTick = 0,
            Stalls = 0,
        };
        _releaseAmnesty[lid] = entry;
        RefreshAmnestySnapshot();
        _dirty = true;

        if (!cold.IsPlayer)
        {
            cold.OrderQueue.Clear();
            if (cold.InCombat || cold.Running is not null)
                TaskStart.End(world, slot, TaskEnd.Stopped);
            if (cold.Medical is { Incapacitated: false } && cold.CarriedBy.IsNone && !cold.IsImprisoned
                && !IsTrappedInLockedBuilding(world, pos))
            {
                world.GiveOrder(prisoner, TaskType.MoveCusOrdered, point: exitTarget);
                entry.LastMoveTick = world.Tick;
            }
        }

        Log($"{town.Name}: granted safe passage and exit amnesty to {cold.Name} toward ({(int)exitTarget.X}, {(int)exitTarget.Z})");
    }

    /// <summary>
    /// Cancels any active attack-on-sight hunts of <paramref name="townOwner"/>'s guards currently targeting <paramref name="target"/>.
    /// </summary>
    void CallOffHuntsOn(World world, int townOwner, CharacterId target)
    {
        if (_hunts.Count == 0) return;
        var table = world.Characters;
        foreach (var (guard, hunted) in _hunts.ToList())
        {
            if (hunted != target) continue;
            if (!table.TryResolveNext(guard, out int gs) || table.Cold(gs)?.Faction != townOwner) continue;
            _hunts.Remove(guard);
            if (PlayerOrders.Holds(world, gs))
                EnqueueOrderForChar(world, guard, new StopCommand([guard]) { Tick = world.Tick + 1 });
        }
    }

    /// <summary>
    /// Cancels any in-flight guard captive hauls or jailor caging rounds of <paramref name="townOwner"/> targeting <paramref name="target"/>
    /// (putting them down immediately if already carried).
    /// </summary>
    void CancelHaulsOn(World world, int townOwner, CharacterId target)
    {
        var table = world.Characters;
        if (_captiveJobs.Count > 0)
        {
            foreach (var (guardId, job) in _captiveJobs.ToList())
            {
                if (job.Target != target) continue;
                var gc = world.LastingIds.Find(new LastingId(guardId));
                if (!gc.IsNone && table.TryResolveNext(gc, out int gs) && table.Cold(gs) is { } gcold)
                {
                    if (gcold.Faction != townOwner) continue;
                    if (gcold.Carrying == target) PutCaptiveDown(world, gc, gs, target);
                }
                _captiveJobs.Remove(guardId);
            }
        }
        if (_jailorRounds.Count > 0)
        {
            foreach (var (jailorId, round) in _jailorRounds.ToList())
            {
                if (round.Task != JailorTask.CageHostile || round.Target != target) continue;
                var jc = world.LastingIds.Find(new LastingId(jailorId));
                if (!jc.IsNone && table.TryResolveNext(jc, out int js) && table.Cold(js) is { } jcold)
                {
                    if (jcold.Faction != townOwner) continue;
                    DropJailorCaptiveIfCarried(world, jc, js, jcold, round);
                    FinishJailorRound(world, jailorId, js);
                }
                else
                {
                    _jailorRounds.Remove(jailorId);
                }
            }
        }
    }

    /// <summary>
    /// Clears short-term <see cref="MemoryTag.TempEnemy"/> squad memories between a released prisoner and the releasing town's faction so neither
    /// side immediately re-aggros from the earlier fight.
    /// </summary>
    static void ForgiveReleaseTempEnemy(World world, PlayerTown town, CharacterId prisoner, CharacterCold cold)
    {
        var memory = world.SystemOf<DialogueSystem>()?.Memory;
        if (memory is null) return;

        if (cold.SquadId >= 0)
            memory.ClearShortOfFaction(world, cold.SquadId, town.Owner, MemoryTag.TempEnemy);

        foreach (var sq in world.Squads.All)
        {
            if (sq.Dead || sq.Faction != town.Owner) continue;
            memory.ClearShort(sq.Id, prisoner, MemoryTag.TempEnemy);
        }
    }

    /// <summary>
    /// True when <paramref name="pos"/> is inside a building whose doors are all locked (so forcing a move order out would make an armed
    /// prisoner bash down the player's own locked prison door while protected by safe passage).
    /// </summary>
    static bool IsTrappedInLockedBuilding(World world, Vector3 pos) =>
        world.Walkability.InteriorNear(pos, 4f) is { } buildingId && world.Fixtures.AllDoorsLocked(buildingId);

    /// <summary>
    /// Whether any member of <paramref name="townOwner"/> is actively attacking or gunning <paramref name="targetId"/> / <paramref name="targetSlot"/>
    /// (for example after an explicit player Attack or Shoot At override).
    /// </summary>
    bool TownSideAttacking(World world, int townOwner, CharacterId targetId, int targetSlot)
    {
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { Medical.Dead: false } c || c.Faction != townOwner)
                continue;
            if (c.InCombat && _combat is not null && _combat.StateOf(table.IdOf(s)) is { TargetSlot: var ts } && ts == targetSlot)
                return true;
            if (c.Gunning is not null && c.OrderQueue.Front is { Target: var gt } && gt == targetId)
                return true;
            if (c.OrderQueue.Front is { Target: var ot, Row: TaskType.MeleeAttack or TaskType.FocusedMeleeAttack or TaskType.UnprovokedFocusedMeleeAttack or TaskType.RangedAttack or TaskType.RangedAttackFocused or TaskType.RangedAttackFocusedUnprovoked } && ot == targetId)
                return true;
        }
        return false;
    }

    static void ClearEngineSafeConduct(CharacterCold cold)
    {
        cold.Freed = false;
        EngineHooks.SetAccessPassUntil(cold, 0.0);
    }

    /// <summary>
    /// Computes a walkable departure point well outside <paramref name="town"/>: straight past the nearest open/unlocked finished wall gate on
    /// the first try, cycling through other open/unlocked gates on retry, then radially away from town centre.
    /// </summary>
    Vector3 ComputeReleaseExitPoint(World world, PlayerTown town, Vector3 from, int angleStep)
    {
        var centre = Centre(town);
        var live = LiveTowns(world);
        float minCentreDist = town.Radius + ReleaseFarDistance;

        var openGates = new List<BuildSite>();
        foreach (var gate in FinishedGates(world, town))
        {
            if (world.Fixtures.AllDoorsLocked(gate.Id) || world.Fixtures.IsShut(gate.Id)) continue;
            openGates.Add(gate);
        }
        openGates.Sort((a, b) =>
        {
            float da = Vector2.DistanceSquared(new(from.X, from.Z), new(a.Position.X, a.Position.Z));
            float db = Vector2.DistanceSquared(new(from.X, from.Z), new(b.Position.X, b.Position.Z));
            int cmp = da.CompareTo(db);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });

        if (angleStep >= 0 && angleStep < openGates.Count)
        {
            var gate = openGates[angleStep];
            var (doorPos, gateOut, _) = GateDoorFrame(world, town, gate);
            float distFromCentreToDoor = Vector2.Distance(new(doorPos.X, doorPos.Z), centre);
            float forward = MathF.Max(ReleaseFarDistance, minCentreDist - distFromCentreToDoor + 80f);
            for (float extra = 0f; extra <= 450f; extra += 150f)
            {
                var snapped = SnapReleasePoint(world, doorPos + new Vector3(gateOut.X, 0f, gateOut.Y) * (forward + extra), from.Y);
                if (!InAnyTown(world, snapped, live))
                    return snapped;
            }
            return SnapReleasePoint(world, doorPos + new Vector3(gateOut.X, 0f, gateOut.Y) * forward, from.Y);
        }

        int radialStep = Math.Max(0, angleStep - openGates.Count);
        var baseDir = new Vector2(from.X - centre.X, from.Z - centre.Y);
        baseDir = baseDir.LengthSquared() < 1f ? new Vector2(1f, 0f) : Vector2.Normalize(baseDir);

        ReadOnlySpan<float> angleOffsets = [0f, 0.785398f, -0.785398f, 1.570796f, -1.570796f, 2.356194f, -2.356194f, 3.141593f];
        float rad = angleOffsets[radialStep % angleOffsets.Length];
        float cos = MathF.Cos(rad), sin = MathF.Sin(rad);
        var dir = new Vector2(baseDir.X * cos - baseDir.Y * sin, baseDir.X * sin + baseDir.Y * cos);

        for (float dist = minCentreDist; dist <= minCentreDist + 450f; dist += 150f)
        {
            var snapped = SnapReleasePoint(world, new Vector3(centre.X + dir.X * dist, from.Y, centre.Y + dir.Y * dist), from.Y);
            if (!InAnyTown(world, snapped, live))
                return snapped;
        }
        return SnapReleasePoint(world, new Vector3(centre.X + dir.X * minCentreDist, from.Y, centre.Y + dir.Y * minCentreDist), from.Y);
    }

    static Vector3 SnapReleasePoint(World world, Vector3 target, float fallbackY)
    {
        var walk = world.Walkability;
        if (walk.TryStand(target.X, target.Z, target.Y, out float gy))
            return new Vector3(target.X, gy, target.Z);
        float ground = SafeFloorAt(walk, new Vector3(target.X, fallbackY, target.Z));
        return new Vector3(target.X, ground, target.Z);
    }

    /// <summary>
    /// Every second: keeps released prisoners under safe passage moving away from town, starts their post-exit flee amnesty once they clear
    /// the town perimeter, and drops amnesty cleanly once they have safely fled past all town scanners, the amnesty timer expires, or the truce
    /// is broken.
    /// </summary>
    void StepReleaseAmnesty(World world)
    {
        if (_releaseAmnesty.Count == 0) return;

        var table = world.Characters;
        double now = world.GameHours;
        bool changed = false;
        HashSet<LastingId>? kept = null;

        foreach (ulong lid in _releaseAmnesty.Keys.ToList())
        {
            if (!_releaseAmnesty.TryGetValue(lid, out var a)) continue;
            var cid = world.LastingIds.Find(new LastingId(lid));
            if (cid.IsNone || !table.TryResolveNext(cid, out int slot))
            {
                kept ??= world.LastingIds.KeptIds();
                if (!kept.Contains(new LastingId(lid)) || now >= a.UntilGameHours)
                {
                    _releaseAmnesty.Remove(lid);
                    changed = true;
                }
                continue;
            }

            if (!table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold
                || cold.IsImprisoned
                || cold.Faction == a.TownOwner)
            {
                _releaseAmnesty.Remove(lid);
                changed = true;
                continue;
            }

            if (FindTown(world, a.TownKey) is not { } town || town.Owner != a.TownOwner)
            {
                ClearEngineSafeConduct(cold);
                _releaseAmnesty.Remove(lid);
                changed = true;
                continue;
            }

            // Hard amnesty ceiling expired: revoke safe conduct cleanly even if still inside town.
            if (now >= a.UntilGameHours)
            {
                ClearEngineSafeConduct(cold);
                _releaseAmnesty.Remove(lid);
                changed = true;
                Log($"{town.Name}: release amnesty expired for {cold.Name}");
                continue;
            }

            // Truce broken (combat started either way, or explicit player guard/turret attack order): revoke immediately.
            if (FightingTownSide(world, a.TownOwner, slot) || TownSideAttacking(world, a.TownOwner, cid, slot))
            {
                ClearEngineSafeConduct(cold);
                _releaseAmnesty.Remove(lid);
                changed = true;
                Log($"{town.Name}: ended release amnesty for {cold.Name} (combat engaged)");
                continue;
            }

            var pos = table.Next[slot].Position;
            var centre = Centre(town);
            float flatDist = Vector2.Distance(new(pos.X, pos.Z), centre);
            float townDist = TownDist(world, pos, town);
            bool insideTown = townDist <= town.Radius;

            bool clearedTown = townDist >= town.Radius + ReleaseClearMargin;
            if (!a.LeftTown && clearedTown)
            {
                a.LeftTown = true;
                a.ClearAtHours = Math.Min(a.UntilGameHours, now + ReleaseAmnestyPostExitHours);
                _dirty = true;
                Log($"{town.Name}: {cold.Name} cleared the town perimeter (flee amnesty active until {a.ClearAtHours:0.00}h)");
            }

            if (a.LeftTown)
            {
                // Rival human player chose to re-enter town after leaving: revoke safe conduct immediately.
                if (cold.IsPlayer && insideTown)
                {
                    ClearEngineSafeConduct(cold);
                    _releaseAmnesty.Remove(lid);
                    changed = true;
                    Log($"{town.Name}: ended release amnesty for {cold.Name} (re-entered town)");
                    continue;
                }
                if ((double.IsFinite(a.ClearAtHours) && now >= a.ClearAtHours) || flatDist >= town.Radius + ReleaseDropMargin)
                {
                    _releaseAmnesty.Remove(lid);
                    changed = true;
                    Log($"{town.Name}: {cold.Name} fled safely away from town; release amnesty ended");
                    continue;
                }
            }

            // Re-assert engine safe-conduct only while still inside town (never overriding wilderness DropTownStatusOutsideTowns once outside).
            if (insideTown)
            {
                if (!cold.Freed) cold.Freed = true;
                EngineHooks.SetAccessPassUntil(cold, now + ReleaseAccessPassHours);
            }
            _foughtTown.Remove(cid);
            _nearSince.Remove((a.TownKey, cid));

            // Non-player characters MUST actively move away from town during safe passage and exit amnesty.
            if (!cold.IsPlayer && cold.Medical is { Incapacitated: false } && cold.CarriedBy.IsNone)
            {
                if (IsTrappedInLockedBuilding(world, pos))
                    continue;

                if (cold.PathFailed || cold.WalkEnd == WalkEnd.Failed)
                {
                    cold.PathFailed = false;
                    cold.WalkEnd = WalkEnd.None;
                    a.Stalls++;
                    a.ExitTarget = ComputeReleaseExitPoint(world, town, pos, angleStep: a.Stalls);
                    a.LastMoveTick = 0;
                    _dirty = true;
                }

                float distToExit = Vector2.Distance(new(pos.X, pos.Z), new(a.ExitTarget.X, a.ExitTarget.Z));
                if (distToExit <= 50f)
                {
                    // Push the exit point further away so they never stop and loiter right outside the gate during post-exit amnesty.
                    var away = new Vector2(pos.X - centre.X, pos.Z - centre.Y);
                    away = away.LengthSquared() < 1f ? new Vector2(1f, 0f) : Vector2.Normalize(away);
                    float pushDist = MathF.Max(flatDist + 200f, town.Radius + ReleaseFarDistance + 120f);
                    a.ExitTarget = SnapReleasePoint(world, new Vector3(centre.X + away.X * pushDist, pos.Y, centre.Y + away.Y * pushDist), pos.Y);
                    a.LastMoveTick = 0;
                    _dirty = true;
                }

                bool moving = table.Next[slot].Task == (byte)CharacterTask.GoTo && cold.OrderQueue.Front is { IsMove: true };
                long cooldown = a.Stalls > 6 ? 300 : a.Stalls > 0 ? 150 : ReleaseMoveCooldownTicks;
                if (!moving && (a.LastMoveTick == 0 || world.Tick - a.LastMoveTick >= cooldown))
                {
                    cold.OrderQueue.Clear();
                    world.GiveOrder(cid, TaskType.MoveCusOrdered, point: a.ExitTarget);
                    a.LastMoveTick = world.Tick;
                }
            }
        }

        if (changed)
        {
            RefreshAmnestySnapshot();
            _dirty = true;
        }
    }

    void WriteReleaseAmnesty(BinaryWriter w)
    {
        w.Write(_releaseAmnesty.Count);
        foreach (var (lid, a) in _releaseAmnesty)
        {
            w.Write(lid);
            w.Write(a.TownKey);
            w.Write(a.TownOwner);
            w.Write(a.UntilGameHours);
            w.Write(double.IsFinite(a.ClearAtHours) ? a.ClearAtHours : double.NaN);
            w.Write(float.IsFinite(a.ExitTarget.X) ? a.ExitTarget.X : 0f);
            w.Write(float.IsFinite(a.ExitTarget.Y) ? a.ExitTarget.Y : 0f);
            w.Write(float.IsFinite(a.ExitTarget.Z) ? a.ExitTarget.Z : 0f);
            w.Write(a.LeftTown);
        }
    }

    void ReadReleaseAmnesty(BinaryReader r)
    {
        _releaseAmnesty.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong lid = r.ReadUInt64();
            string townKey = r.ReadString();
            int townOwner = r.ReadInt32();
            double until = r.ReadDouble();
            double clearAt = r.ReadDouble();
            float ex = r.ReadSingle(), ey = r.ReadSingle(), ez = r.ReadSingle();
            bool leftTown = r.ReadBoolean();
            if (lid == 0 || string.IsNullOrEmpty(townKey) || !double.IsFinite(until)) continue;
            if (!float.IsFinite(ex) || !float.IsFinite(ey) || !float.IsFinite(ez)) continue;
            _releaseAmnesty[lid] = new ReleaseAmnesty
            {
                TownKey = townKey,
                TownOwner = townOwner,
                UntilGameHours = until,
                ClearAtHours = double.IsFinite(clearAt) ? clearAt : double.NaN,
                ExitTarget = new Vector3(ex, ey, ez),
                LeftTown = leftTown,
            };
        }
        RefreshAmnestySnapshot();
    }

    void HashReleaseAmnesty(ref StateHasher h)
    {
        h.Add(_releaseAmnesty.Count + 4800);
        foreach (var (lid, a) in _releaseAmnesty)
        {
            h.Add(lid);
            h.Add(Rng.StableHash(a.TownKey) + 4801);
            h.Add(a.TownOwner + 4802);
            h.Add(double.IsFinite(a.UntilGameHours) ? (long)(a.UntilGameHours * 100) : -1L);
            h.Add(double.IsFinite(a.ClearAtHours) ? (long)(a.ClearAtHours * 100) : -1L);
            h.Add(float.IsFinite(a.ExitTarget.X) ? (int)a.ExitTarget.X : 0);
            h.Add(float.IsFinite(a.ExitTarget.Z) ? (int)a.ExitTarget.Z : 0);
            h.Add(a.LeftTown);
        }
    }

    #endregion
}
