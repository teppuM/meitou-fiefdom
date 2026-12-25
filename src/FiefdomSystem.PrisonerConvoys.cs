using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Queues or cancels a transfer of a prisoner or enslaved town worker (<paramref name="Captive"/>) from <paramref name="Town"/> to another
/// Fiefdom town (<paramref name="DestTownKey"/>; empty string cancels a queued transfer before departure).
/// </summary>
public sealed record SetCaptiveTransfer(int Town, CharacterId Captive, string DestTownKey, ulong LastingId = 0) : SimCommand, IPausedCommand;

/// <summary>
/// Sets or clears an automatic overflow prison/slave camp (<paramref name="DestTownKey"/>) for <paramref name="Town"/>. When set and the
/// destination camp has free cages, caged prisoners and slaves in <paramref name="Town"/> are queued for transfer there.
/// </summary>
public sealed record SetOverflowPrisonerTown(int Town, string DestTownKey) : SimCommand, IPausedCommand;

/// <summary>
/// Configures minimum batch headcount (1..16) and dedicated-camp forwarding mode for prisoner/slave transfer convoys leaving <paramref name="Town"/>.
/// </summary>
public sealed record SetPrisonerConvoyRules(int Town, int MinBatch, bool ForwardAll) : SimCommand, IPausedCommand;

/// <summary>
/// Lifecycle stage of a prisoner or slave transfer convoy between two player Fiefdom towns.
/// </summary>
public enum PrisonerConvoyStage : byte
{
    Gathering = 0,
    Outbound = 1,
    Delivering = 2,
    Returning = 3,
}

/// <summary>
/// A queued captive transfer waiting for free destination cages and available escorts (saved in format 42).
/// </summary>
internal sealed class QueuedCaptiveTransfer
{
    public string OriginTown = "";
    public string DestTown = "";
    public bool IsSlave;
    public string Name = "";
}

/// <summary>
/// One captive moving inside an active <see cref="PrisonerConvoy"/> (saved in format 42).
/// </summary>
internal sealed class PrisonerConvoyEntry
{
    public ulong CaptiveId;
    public bool IsSlave;
    public string Name = "";
    public string DestCageId = "";
    public ulong CarrierEscortId;
    public string MobileCageId = "";
    public bool Delivered;
}

/// <summary>
/// An active escorted prisoner/slave transfer convoy between two player Fiefdom towns (saved in format 42; carrier animal saved in format 46).
/// </summary>
internal sealed class PrisonerConvoy
{
    public int Serial;
    public string OriginTown = "";
    public string DestTown = "";
    public PrisonerConvoyStage Stage;
    public double StartedAt;
    public double ExpectedArrive;
    public List<ulong> Escorts = [];
    public List<PrisonerConvoyEntry> Captives = [];
    public ulong CarrierAnimalId;
    public long LastWalkTick;
    public int PathRetries;
}

public sealed partial class FiefdomSystem
{
    #region Prisoner & slave transfer convoys

    /// <summary>
    /// Captives queued for transfer to another Fiefdom town, keyed by captive lasting id (saved in format 42).
    /// </summary>
    readonly SortedDictionary<ulong, QueuedCaptiveTransfer> _prisonerTransfers = [];

    /// <summary>
    /// Active prisoner/slave transfer convoys by serial (saved in format 42).
    /// </summary>
    readonly SortedDictionary<int, PrisonerConvoy> _prisonerConvoys = [];

    /// <summary>
    /// Fast lookup of captive lasting ids currently marching or carried in any active prisoner convoy (runtime cache rebuilt from
    /// <see cref="_prisonerConvoys"/>). Suspends home-town runaway-distance checks while in transit.
    /// </summary>
    readonly HashSet<ulong> _inTransitCaptives = [];

    /// <summary>
    /// Fast lookup of escort lasting ids currently assigned to any active prisoner convoy (runtime cache rebuilt from
    /// <see cref="_prisonerConvoys"/>).
    /// </summary>
    readonly HashSet<ulong> _activeConvoyEscorts = [];

    /// <summary>
    /// Fast lookup of mobile carrier-cage animal lasting ids currently assigned to any active prisoner convoy.
    /// </summary>
    readonly HashSet<ulong> _activeConvoyAnimals = [];

    /// <summary>
    /// Minimum conscious escorts required to depart with <paramref name="unenslavedCount"/> shoulder-carried hostiles,
    /// <paramref name="slaveCount"/> marching shackled slaves, and <paramref name="mobileCagedCount"/> hostiles riding in carrier-cage beasts:
    /// at least 1 per shoulder-carried hostile, 1 per 4 marching slaves, and 1 per 6 mobile-caged prisoners.
    /// </summary>
    internal static int RequiredEscortsForConvoy(int unenslavedCount, int slaveCount, int mobileCagedCount = 0)
    {
        if (unenslavedCount <= 0 && slaveCount <= 0 && mobileCagedCount <= 0) return 0;
        int forSlaves = slaveCount > 0 ? (slaveCount + 3) / 4 : 0;
        int forMobile = mobileCagedCount > 0 ? (mobileCagedCount + 5) / 6 : 0;
        return Math.Max(1, Math.Max(unenslavedCount, Math.Max(forSlaves, forMobile)));
    }

    /// <summary>
    /// Whether an active prisoner convoy has lost all standing escorts on the road (triggers escape of surviving captives).
    /// </summary>
    internal static bool EscortPartyWipedOut(int standingEscorts) => standingEscorts <= 0;

    /// <summary>
    /// Whether <paramref name="captiveId"/> is currently in transit in an active prisoner/slave transfer convoy (suspends home-town
    /// runaway distance and unwatched-jailor escape checks until delivered or escort wiped out).
    /// </summary>
    internal bool IsCaptiveInTransit(ulong captiveId) =>
        _inTransitCaptives.Count > 0 && _inTransitCaptives.Contains(captiveId);

    /// <summary>
    /// Whether resident <paramref name="residentId"/> is currently serving as an escort on an active prisoner/slave transfer convoy.
    /// </summary>
    internal bool IsInPrisonerConvoy(ulong residentId) =>
        _activeConvoyEscorts.Count > 0 && _activeConvoyEscorts.Contains(residentId);

    /// <summary>
    /// Whether <paramref name="escortId"/> is carrying one of their active convoy's unenslaved captives (used by the arbiter so
    /// carrying a transfer prisoner is classified under AssignedDuty rather than MedicalAndRescue).
    /// </summary>
    bool IsCarryingConvoyCaptive(World world, ulong escortId, CharacterId carried)
    {
        if (_prisonerConvoys.Count == 0 || carried.IsNone) return false;
        if (!world.Characters.TryResolveNext(carried, out int slot) || world.Characters.Cold(slot) is not { LastingId.IsNone: false } cc)
            return false;
        ulong carriedLid = cc.LastingId.Value;
        foreach (var convoy in _prisonerConvoys.Values)
        {
            if (!convoy.Escorts.Contains(escortId)) continue;
            for (int i = 0; i < convoy.Captives.Count; i++)
                if (!convoy.Captives[i].Delivered && convoy.Captives[i].CaptiveId == carriedLid)
                    return true;
        }
        return false;
    }

    void RebuildConvoyRuntimeCaches()
    {
        _inTransitCaptives.Clear();
        _activeConvoyEscorts.Clear();
        _activeConvoyAnimals.Clear();
        foreach (var convoy in _prisonerConvoys.Values)
        {
            for (int i = 0; i < convoy.Escorts.Count; i++)
                _activeConvoyEscorts.Add(convoy.Escorts[i]);
            if (convoy.CarrierAnimalId != 0)
                _activeConvoyAnimals.Add(convoy.CarrierAnimalId);
            for (int i = 0; i < convoy.Captives.Count; i++)
                if (!convoy.Captives[i].Delivered)
                    _inTransitCaptives.Add(convoy.Captives[i].CaptiveId);
        }
    }

    const string ConvoySpeedCapKey = "fiefdom.convoy";
    readonly Dictionary<ulong, float> _cappedConvoyMembers = [];
    readonly Dictionary<ulong, float> _desiredConvoyCapsScratch = [];
    readonly List<ulong> _removeConvoyCapsScratch = [];
    readonly List<(ulong Lid, float SignedBehind, float Sep)> _convoyMarchersScratch = [];

    void ClearPrisonerConvoyState()
    {
        _prisonerTransfers.Clear();
        _prisonerConvoys.Clear();
        _inTransitCaptives.Clear();
        _activeConvoyEscorts.Clear();
        _activeConvoyAnimals.Clear();
        _cappedConvoyMembers.Clear();
        _desiredConvoyCapsScratch.Clear();
        _removeConvoyCapsScratch.Clear();
        _convoyMarchersScratch.Clear();
    }

    static bool IsOrderedWalkToward(World world, CharacterTable table, int slot, Vector3 target, float tol = 85f) =>
        PlayerOrders.Holds(world, slot)
        && table.Next[slot].Task == (byte)CharacterTask.GoTo
        && Vector2.Distance(table.Next[slot].Goal, new Vector2(target.X, target.Z)) <= tol;

    /// <summary>
    /// Computes both total planar separation and non-forward separation (perpendicular lateral offset when ahead of lead,
    /// full Euclidean separation when abreast or behind lead) so followers splitting onto an adjacent mountain ramp are
    /// detected smoothly without penalizing followers standing straight ahead on the road.
    /// </summary>
    static float ConvoyLateralOrBehind(Vector2 memberPos, Vector2 leadPos, Vector2 goalCentre, float leadGoalDist,
        out float sep, out float signedBehind)
    {
        sep = Vector2.Distance(memberPos, leadPos);
        signedBehind = Vector2.Distance(memberPos, goalCentre) - leadGoalDist;
        float radialAhead = MathF.Max(0f, -signedBehind);
        return MathF.Sqrt(MathF.Max(0f, sep * sep - radialAhead * radialAhead));
    }

    static float ConvoyEffectiveLag(float signedBehind, float lateralOrBehind) =>
        lateralOrBehind > 35f ? MathF.Max(signedBehind, lateralOrBehind - 25f) : signedBehind;

    /// <summary>
    /// Trails <paramref name="leadPos"/> whenever a convoy follower drifts beyond 95u laterally or behind lead (preventing
    /// global pathfinding from splitting followers onto separate mountain switchbacks), switches smoothly to
    /// <paramref name="routeStep"/> within 75u, and preserves the active GoTo order across the 75..95u hysteresis band.
    /// </summary>
    static void OrderConvoyFollowerStep(World world, CharacterTable table, CharacterId cid, int slot, Vector3 pos,
        Vector3 leadPos, Vector3 routeStep, Vector2 goalCentre, float leadGoalDist, float stepTol = 85f)
    {
        var p2 = new Vector2(pos.X, pos.Z);
        var lead2 = new Vector2(leadPos.X, leadPos.Z);
        float latBehind = ConvoyLateralOrBehind(p2, lead2, goalCentre, leadGoalDist, out float sep, out _);
        if (latBehind > 95f)
        {
            float leadTol = stepTol > 85f ? stepTol : 50f;
            if (!IsOrderedWalkToward(world, table, slot, leadPos, leadTol))
                world.GiveOrder(cid, TaskType.MoveCusOrdered, point: leadPos);
            return;
        }
        if (latBehind <= 75f)
        {
            if (Vector2.Distance(p2, new Vector2(routeStep.X, routeStep.Z)) > 50f
                && !IsOrderedWalkToward(world, table, slot, routeStep, stepTol))
            {
                world.GiveOrder(cid, TaskType.MoveCusOrdered, point: routeStep);
            }
            return;
        }
        if (!(PlayerOrders.Holds(world, slot) && table.Next[slot].Task == (byte)CharacterTask.GoTo) && sep > 45f)
            world.GiveOrder(cid, TaskType.MoveCusOrdered, point: leadPos);
    }

    /// <summary>
    /// Synchronizes deterministic walking speed caps across all active outbound/delivering prisoner convoys that include marching shackled slaves
    /// or a carrier beast, throttling escorts smoothly when a marcher lags behind and lifting the cap immediately whenever any member enters combat
    /// or once all captives are delivered. Called on load (<see cref="Ready"/>) and at the end of every tick while convoys exist so mid-convoy
    /// save/reload produces identical state hashes.
    /// </summary>
    void SyncConvoySpeedCaps(World world)
    {
        var table = world.Characters;
        _desiredConvoyCapsScratch.Clear();

        foreach (var convoy in _prisonerConvoys.Values)
        {
            if (convoy.Stage is not (PrisonerConvoyStage.Outbound or PrisonerConvoyStage.Delivering or PrisonerConvoyStage.Returning))
                continue;

            bool hasMarcher = convoy.CarrierAnimalId != 0 || convoy.Escorts.Count > 1;
            if (!hasMarcher)
            {
                for (int i = 0; i < convoy.Captives.Count; i++)
                {
                    if (convoy.Captives[i].IsSlave && !convoy.Captives[i].Delivered)
                    {
                        hasMarcher = true;
                        break;
                    }
                }
            }
            if (!hasMarcher) continue;

            bool anyInCombat = false;
            float pace = 16f;
            ulong leadId = 0;
            Vector2? lead2 = null;
            var originTown = FindTown(world, convoy.OriginTown);
            var destTown = FindTown(world, convoy.DestTown);
            Vector2? goalCentre = convoy.Stage == PrisonerConvoyStage.Returning
                ? (originTown is not null ? Centre(originTown) : null)
                : (destTown is not null ? Centre(destTown) : null);

            for (int i = 0; i < convoy.Escorts.Count; i++)
            {
                ulong lid = convoy.Escorts[i];
                if (lid == 0) continue;
                var cid = world.LastingIds.Find(new LastingId(lid));
                if (cid.IsNone || !table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical.Dead: false } cold) continue;
                if (cold.InCombat) anyInCombat = true;
                var p = table.Next[slot].Position;
                if (lead2 is null && !cold.IsImprisoned && cold.CarriedBy.IsNone && cold.SlaveState == 0
                    && cold.Medical is { Incapacitated: false, Crawling: false })
                {
                    leadId = lid;
                    lead2 = new Vector2(p.X, p.Z);
                }
                if (!cold.IsImprisoned && cold.CarriedBy.IsNone)
                {
                    float rw = cold.Race?.WalkSpeed is > 0f and var w ? w : 15f;
                    if (rw < pace) pace = rw;
                }
            }

            float leadGoalDist = (lead2 is { } l2 && goalCentre is { } gc) ? Vector2.Distance(l2, gc) : 0f;
            float maxBehindLead = 0f;
            bool hasStandingFollower = false;
            bool allStandingFollowersAhead = true;
            float minFollowerAhead = float.MaxValue;
            _convoyMarchersScratch.Clear();

            void InspectFollower(ulong lid, bool isEscort)
            {
                if (lid == 0 || lid == leadId) return;
                var cid = world.LastingIds.Find(new LastingId(lid));
                if (cid.IsNone || !table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive) return;
                if (table.Cold(slot) is not { Medical.Dead: false } cold) return;
                if (cold.InCombat) anyInCombat = true;
                if (cold.IsImprisoned || !cold.CarriedBy.IsNone || (isEscort && cold.SlaveState != 0)) return;

                if (!isEscort)
                {
                    float rw = cold.Race?.WalkSpeed is > 0f and var w ? w : 15f;
                    if (rw < pace) pace = rw;
                }

                if (cold.Medical is { Incapacitated: true } || (isEscort && cold.Medical is { Crawling: true })) return;
                var p = table.Next[slot].Position;
                var m2 = new Vector2(p.X, p.Z);
                float sep;
                float signedBehind;
                float latBehind;
                if (lead2 is { } lp && goalCentre is { } mgc)
                {
                    latBehind = ConvoyLateralOrBehind(m2, lp, mgc, leadGoalDist, out sep, out signedBehind);
                }
                else
                {
                    sep = lead2 is { } lpOnly ? Vector2.Distance(m2, lpOnly) : 0f;
                    signedBehind = sep;
                    latBehind = sep;
                }
                float effectiveBehind = ConvoyEffectiveLag(signedBehind, latBehind);
                _convoyMarchersScratch.Add((lid, signedBehind, sep));
                hasStandingFollower = true;

                if (convoy.Stage is (PrisonerConvoyStage.Outbound or PrisonerConvoyStage.Returning) && sep <= 2800f)
                {
                    if (effectiveBehind > 0f && sep > 70f && effectiveBehind > maxBehindLead)
                        maxBehindLead = effectiveBehind;
                    if (sep > 75f && signedBehind < -75f && latBehind <= 85f)
                    {
                        float ahead = -signedBehind;
                        if (ahead < minFollowerAhead) minFollowerAhead = ahead;
                    }
                    else
                    {
                        allStandingFollowersAhead = false;
                    }
                }
                else
                {
                    allStandingFollowersAhead = false;
                }
            }

            for (int i = 0; i < convoy.Escorts.Count; i++)
                if (convoy.Escorts[i] != leadId)
                    InspectFollower(convoy.Escorts[i], isEscort: true);
            if (convoy.CarrierAnimalId != 0)
                InspectFollower(convoy.CarrierAnimalId, isEscort: false);
            for (int i = 0; i < convoy.Captives.Count; i++)
            {
                var entry = convoy.Captives[i];
                if (!entry.Delivered && entry.IsSlave)
                    InspectFollower(entry.CaptiveId, isEscort: false);
            }

            if (anyInCombat) continue;

            pace = Math.Clamp(pace, 8f, 16f);
            // Smooth C0-continuous speed curve for lead: throttles linearly across 75..185u when any follower lags behind, walks at full pace when
            // rallying back (> 185u), and ramps linearly from pace up to jog speed across 75..175u when all followers are ahead of lead.
            float leadPace;
            if (maxBehindLead > 185f)
            {
                leadPace = pace;
            }
            else if (maxBehindLead > 75f)
            {
                float t = Math.Clamp((maxBehindLead - 75f) / 110f, 0f, 1f);
                float floorPace = MathF.Max(4.5f, pace * 0.35f);
                leadPace = pace + (floorPace - pace) * t;
            }
            else if (hasStandingFollower && allStandingFollowersAhead && minFollowerAhead < float.MaxValue)
            {
                float jogMax = MathF.Max(pace * 1.85f, 28f);
                float jt = Math.Clamp((minFollowerAhead - 75f) / 100f, 0f, 1f);
                leadPace = pace + (jogMax - pace) * jt;
            }
            else
            {
                leadPace = pace;
            }

            static float QuantizeCap(float v) => MathF.Round(v * 10f) * 0.1f;

            if (leadId != 0)
            {
                float qLead = QuantizeCap(leadPace);
                if (!_desiredConvoyCapsScratch.TryGetValue(leadId, out float cur) || qLead < cur)
                    _desiredConvoyCapsScratch[leadId] = qLead;
            }

            float baseSyncPace = MathF.Min(pace, leadPace);
            for (int i = 0; i < _convoyMarchersScratch.Count; i++)
            {
                var (flid, signedBehind, sep) = _convoyMarchersScratch[i];
                float radialAhead = MathF.Max(0f, -signedBehind);
                float latBehind = MathF.Sqrt(MathF.Max(0f, sep * sep - radialAhead * radialAhead));
                float effectiveBehind = ConvoyEffectiveLag(signedBehind, latBehind);
                float fCap;
                if (convoy.Stage is (PrisonerConvoyStage.Outbound or PrisonerConvoyStage.Returning) && sep <= 2800f)
                {
                    if (sep > 75f && signedBehind < -75f && latBehind <= 85f)
                    {
                        float ahead = -signedBehind;
                        float minAheadCap = MathF.Min(3.5f, baseSyncPace);
                        float st = Math.Clamp((ahead - 75f) / 95f, 0f, 1f);
                        fCap = baseSyncPace + (minAheadCap - baseSyncPace) * st;
                    }
                    else if (effectiveBehind <= 0f)
                    {
                        fCap = baseSyncPace;
                    }
                    else if (effectiveBehind < 45f)
                    {
                        float bt = effectiveBehind / 45f;
                        fCap = baseSyncPace + (pace - baseSyncPace) * bt;
                    }
                    else
                    {
                        fCap = pace;
                    }
                }
                else
                {
                    fCap = pace;
                }
                float qCap = QuantizeCap(fCap);
                if (!_desiredConvoyCapsScratch.TryGetValue(flid, out float cur) || qCap < cur)
                    _desiredConvoyCapsScratch[flid] = qCap;
            }

            // Ensure any non-standing/caged/downed escort listed in convoy.Escorts still receives a deterministic base cap if standing next tick.
            for (int i = 0; i < convoy.Escorts.Count; i++)
            {
                ulong eid = convoy.Escorts[i];
                if (eid != 0 && !_desiredConvoyCapsScratch.ContainsKey(eid))
                    _desiredConvoyCapsScratch[eid] = QuantizeCap(pace);
            }
        }

        if (_cappedConvoyMembers.Count > 0)
        {
            _removeConvoyCapsScratch.Clear();
            foreach (var (lid, _) in _cappedConvoyMembers)
            {
                if (_desiredConvoyCapsScratch.ContainsKey(lid)) continue;
                CharacterCold? targetCold = null;
                var cid = world.LastingIds.Find(new LastingId(lid));
                if (!cid.IsNone && table.TryResolveNext(cid, out int slot))
                {
                    targetCold = table.Cold(slot);
                }
                else
                {
                    // Suspended offline multiplayer clan slots resolve LastingIds.Find to None during SlowWorld while keeping table.Cold(s) live.
                    for (int s = 0; s < table.HighWater; s++)
                    {
                        if (table.Cold(s) is { LastingId.IsNone: false } sc && sc.LastingId.Value == lid)
                        {
                            targetCold = sc;
                            break;
                        }
                    }
                }
                if (targetCold is not null)
                    EngineHooks.RemoveSpeedCap(targetCold, ConvoySpeedCapKey);
                _removeConvoyCapsScratch.Add(lid);
            }
            for (int i = 0; i < _removeConvoyCapsScratch.Count; i++)
                _cappedConvoyMembers.Remove(_removeConvoyCapsScratch[i]);
        }

        if (_desiredConvoyCapsScratch.Count > 0)
        {
            foreach (var (lid, cap) in _desiredConvoyCapsScratch)
            {
                var cid = world.LastingIds.Find(new LastingId(lid));
                if (cid.IsNone || !table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive)
                {
                    if (_cappedConvoyMembers.Remove(lid))
                    {
                        for (int s = 0; s < table.HighWater; s++)
                        {
                            if (table.Cold(s) is { LastingId.IsNone: false } sc && sc.LastingId.Value == lid)
                            {
                                EngineHooks.RemoveSpeedCap(sc, ConvoySpeedCapKey);
                                break;
                            }
                        }
                    }
                    continue;
                }
                var rawCold = table.Cold(slot);
                if (rawCold is not { Medical.Dead: false } cold)
                {
                    if (_cappedConvoyMembers.Remove(lid) && rawCold is not null)
                        EngineHooks.RemoveSpeedCap(rawCold, ConvoySpeedCapKey);
                    continue;
                }
                if (_cappedConvoyMembers.TryGetValue(lid, out float prevCap)
                    && BitConverter.SingleToInt32Bits(prevCap) == BitConverter.SingleToInt32Bits(cap)
                    && EngineHooks.HasActiveSpeedCap(cold, ConvoySpeedCapKey))
                    continue;
                EngineHooks.SetSpeedCap(cold, ConvoySpeedCapKey, cap);
                _cappedConvoyMembers[lid] = cap;
            }
        }
    }

    /// <summary>
    /// Destination cage ids reserved for incoming prisoner transfer convoys at <paramref name="destTownKey"/> so local guards and jailors
    /// never fill them while a convoy is on the road.
    /// </summary>
    void AddReservedTransferCages(string destTownKey, HashSet<string> reserved)
    {
        if (_prisonerConvoys.Count == 0) return;
        foreach (var convoy in _prisonerConvoys.Values)
        {
            if (convoy.DestTown != destTownKey || convoy.Stage == PrisonerConvoyStage.Returning) continue;
            for (int i = 0; i < convoy.Captives.Count; i++)
            {
                var entry = convoy.Captives[i];
                if (!entry.Delivered && entry.DestCageId.Length > 0)
                    reserved.Add(entry.DestCageId);
            }
        }
    }

    /// <summary>
    /// Returns free, allowed, unreserved player-owned cages at <paramref name="destTown"/> suitable for pre-departure convoy reservation.
    /// </summary>
    List<Fixture> FreeTransferCagesAt(World world, PlayerTown destTown, string destKey)
    {
        var table = world.Characters;
        var reserved = ReservedSlaveCages(world, destTown.Number, destTown.Owner);
        AddReservedTransferCages(destKey, reserved);
        foreach (var j in _captiveJobs.Values) if (j.CageId is not null) reserved.Add(j.CageId);
        foreach (var r in _jailorRounds.Values) if (r.CageId is not null) reserved.Add(r.CageId);

        var free = new List<Fixture>();
        foreach (var cage in TownCages(world, destTown.Number, destTown.Owner))
        {
            if (reserved.Contains(cage.Id) || CageGivenUp(cage.Id)) continue;
            if (FixtureRegistry.IsFree(table, cage) && CageAllowed(world, cage.Id))
                free.Add(cage);
        }
        free.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return free;
    }

    /// <summary>
    /// Counts currently free, reservable transfer cages at <paramref name="destTown"/>.
    /// </summary>
    int CountFreeTransferCages(World world, PlayerTown destTown, string destKey) =>
        FreeTransferCagesAt(world, destTown, destKey).Count;

    /// <summary>
    /// Destination town name if <paramref name="captiveId"/> is queued or actively in transit to another town, else empty string.
    /// </summary>
    string CaptiveTransferDestLabel(World world, ulong captiveId)
    {
        if (_prisonerTransfers.TryGetValue(captiveId, out var q))
            return FindTown(world, q.DestTown)?.Name ?? q.DestTown;
        foreach (var convoy in _prisonerConvoys.Values)
        {
            for (int i = 0; i < convoy.Captives.Count; i++)
                if (!convoy.Captives[i].Delivered && convoy.Captives[i].CaptiveId == captiveId)
                    return $"In transit -> {FindTown(world, convoy.DestTown)?.Name ?? convoy.DestTown}";
        }
        return "";
    }

    /// <summary>
    /// Handles <see cref="SetCaptiveTransfer"/> and <see cref="SetOverflowPrisonerTown"/> commands.
    /// </summary>
    bool ApplyPrisonerConvoyCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case SetCaptiveTransfer xfer:
                ApplySetCaptiveTransfer(world, xfer);
                return true;
            case SetOverflowPrisonerTown ov:
                ApplySetOverflowPrisonerTown(world, ov);
                return true;
            case SetPrisonerConvoyRules rules:
                ApplySetPrisonerConvoyRules(world, rules);
                return true;
            default:
                return false;
        }
    }

    void ApplySetPrisonerConvoyRules(World world, SetPrisonerConvoyRules cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        int clamped = Math.Clamp(cmd.MinBatch, 1, 16);
        if (state.PrisonerConvoyMinBatch == clamped && state.ForwardAllPrisoners == cmd.ForwardAll) return;
        state.PrisonerConvoyMinBatch = clamped;
        state.ForwardAllPrisoners = cmd.ForwardAll;
        state.Tell(world.GameHours, cmd.ForwardAll
            ? $"Prisoner camp forwards all captives (min batch {clamped})"
            : $"Prisoner camp transfers on overflow (min batch {clamped})");
        Log($"{town.Name}: prisoner convoy rules set minBatch={clamped}, forwardAll={cmd.ForwardAll}");
        _dirty = true;
    }

    /// <summary>
    /// General-purpose discovery of conscious, settled in-town animals carrying one or more free mobile cage fixtures
    /// (<see cref="BuildSite.Carried"/>, matching engine carrier origin via <see cref="World.CarrierSpaces"/> or mounted offset).
    /// Zero hardcoded mod names.
    /// </summary>
    List<(ulong AnimalId, List<string> FreeCages)> FindAvailableCarrierCageAnimals(World world, PlayerTown originTown, string originKey)
    {
        var table = world.Characters;
        var byCarrier = new Dictionary<Meitou.Simulation.Carriers.CarrierId, (Vector3 Origin, List<string> Cages)>();
        var reservedMobile = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cv in _prisonerConvoys.Values)
            foreach (var cap in cv.Captives)
                if (!cap.Delivered && cap.MobileCageId.Length > 0) reservedMobile.Add(cap.MobileCageId);

        foreach (var site in world.Buildings.All)
        {
            if (!site.Complete || site.Destroyed || site.Stowed || site.Owner != originTown.Owner) continue;
            if (site.Carried is not { } carried || carried.Carrier.IsNone) continue;
            var freeHere = new List<string>();
            bool anyFix = false;
            foreach (var fix in world.Fixtures.OfBuilding(site.Id))
            {
                if (fix.Kind != FixtureKind.Cage) continue;
                anyFix = true;
                if (!reservedMobile.Contains(fix.Id) && FixtureRegistry.IsFree(table, fix))
                    freeHere.Add(fix.Id);
            }
            if (!anyFix && world.Fixtures.Find(site.Id) is { Kind: FixtureKind.Cage } direct
                && !reservedMobile.Contains(direct.Id) && FixtureRegistry.IsFree(table, direct))
                freeHere.Add(direct.Id);
            if (freeHere.Count == 0) continue;

            if (!byCarrier.TryGetValue(carried.Carrier, out var entry))
            {
                var carrierRot = carried.Turn.LengthSquared() > 1e-6f
                    ? site.Rotation * Quaternion.Inverse(Quaternion.Normalize(carried.Turn))
                    : site.Rotation;
                Vector3 origin = site.Position - Vector3.Transform(carried.Local, carrierRot);
                var floors = world.CarrierSpaces.Floors;
                for (int fi = 0; fi < floors.Count; fi++)
                {
                    if (floors[fi].Carrier == carried.Carrier) { origin = floors[fi].Position; break; }
                }
                entry = (origin, []);
                byCarrier[carried.Carrier] = entry;
            }
            entry.Cages.AddRange(freeHere);
        }

        var result = new List<(ulong AnimalId, List<string> FreeCages)>();
        if (byCarrier.Count == 0) return result;
        foreach (var (carrierId, (origin, cages)) in byCarrier)
        {
            ulong bestAnimal = 0;
            float bestD2 = 55f * 55f;
            foreach (var (aid, rec) in _animals)
            {
                if (rec.Town != originKey || _activeConvoyAnimals.Contains(aid)) continue;
                if (rec.Role is AnimalRole.Pack or AnimalRole.CaravanGuard && CaravanOfAnimal(aid) is { } cv && CaravanAway(world, cv, originTown))
                    continue;
                var ac = world.LastingIds.Find(new LastingId(aid));
                if (ac.IsNone || !table.TryResolveNext(ac, out int aslot) || !table.Next[aslot].Alive) continue;
                if (table.Cold(aslot) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false }, IsImprisoned: false, InCombat: false, CarriedBy.IsNone: true } acold
                    || acold.Faction != originTown.Owner)
                    continue;
                var apos = table.Next[aslot].Position;
                if (!InTown(apos, originTown)) continue;
                float d2 = Vector2.DistanceSquared(new(apos.X, apos.Z), new(origin.X, origin.Z));
                if (d2 <= bestD2 && (bestAnimal == 0 || d2 < bestD2 || (d2 == bestD2 && aid < bestAnimal)))
                {
                    bestAnimal = aid;
                    bestD2 = d2;
                }
            }
            if (bestAnimal != 0)
            {
                cages.Sort(StringComparer.Ordinal);
                result.Add((bestAnimal, cages));
            }
        }
        result.Sort(static (a, b) => b.FreeCages.Count != a.FreeCages.Count ? b.FreeCages.Count.CompareTo(a.FreeCages.Count) : a.AnimalId.CompareTo(b.AnimalId));
        return result;
    }

    void ApplySetCaptiveTransfer(World world, SetCaptiveTransfer cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } originTown || !IsFiefdom(world, originTown) || KeyOf(originTown) is not { } originKey)
            return;

        var table = world.Characters;
        ulong lid = cmd.LastingId;
        CharacterId cid = cmd.Captive;
        if (cid.IsNone && lid != 0)
            cid = world.LastingIds.Find(new LastingId(lid));
        if (!cid.IsNone && table.TryResolveNext(cid, out int slot) && table.Cold(slot) is { Medical.Dead: false } cold)
        {
            lid = world.LastingIds.GetOrGive(cid).Value;
        }
        else if (lid == 0)
        {
            return;
        }
        else
        {
            cold = null;
        }

        string destKey = (cmd.DestTownKey ?? "").Trim();
        if (destKey.Length == 0)
        {
            if (_prisonerTransfers.TryGetValue(lid, out var cancelled) && cancelled.OriginTown == originKey)
            {
                _prisonerTransfers.Remove(lid);
                TownOf(originKey).Tell(world.GameHours, $"Cancelled transfer of {cancelled.Name}");
                Log($"{originTown.Name}: cancelled queued transfer of {cancelled.Name}");
                _dirty = true;
            }
            return;
        }

        if (destKey == originKey) return;
        if (FindTown(world, destKey) is not { } destTown || IsCityProperty(destTown) || destTown.Owner != originTown.Owner) return;
        if (IsCaptiveInTransit(lid)) return;

        bool isSlave = _slaves.TryGetValue(lid, out var srec) && srec.Town == originKey;
        string name = isSlave ? srec!.Name : (cold?.Name ?? "captive");
        if (!isSlave)
        {
            // Non-slave prisoner must be caged in originTown.
            if (cold is not { IsImprisoned: true, InWhat: { Length: > 0 } cageId }
                || CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } csite
                || csite.Owner != originTown.Owner || TownOf(world, csite) != originTown.Number)
                return;
        }

        _prisonerTransfers[lid] = new QueuedCaptiveTransfer
        {
            OriginTown = originKey,
            DestTown = destKey,
            IsSlave = isSlave,
            Name = name,
        };
        TownOf(originKey).Tell(world.GameHours, $"Queued {name} for prisoner transfer to {destTown.Name}");
        Log($"{originTown.Name}: queued {(isSlave ? "slave" : "prisoner")} {name} for transfer to {destTown.Name}");
        _dirty = true;
    }

    void ApplySetOverflowPrisonerTown(World world, SetOverflowPrisonerTown cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || IsCityProperty(town) || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        string destKey = (cmd.DestTownKey ?? "").Trim();
        if (destKey.Length == 0)
        {
            if (state.OverflowPrisonerTown.Length == 0) return;
            state.OverflowPrisonerTown = "";
            state.Tell(world.GameHours, "Overflow prisoner transfer camp cleared");
            _dirty = true;
            return;
        }
        if (destKey == key) return;
        if (FindTown(world, destKey) is not { } destTown || IsCityProperty(destTown) || destTown.Owner != town.Owner) return;
        if (state.OverflowPrisonerTown == destKey) return;
        state.OverflowPrisonerTown = destKey;
        state.Tell(world.GameHours, $"Overflow prisoner camp set to {destTown.Name}");
        Log($"{town.Name}: overflow prisoner camp set to {destTown.Name} ({destKey})");
        _dirty = true;
    }

    /// <summary>
    /// Selects conscious, paid, available escorts in <paramref name="originTown"/> (preferring idle caravan guards, then on-shift patrol guards,
    /// then jailors), all gated through <see cref="CanStartAssignedDuty"/>.
    /// </summary>
    List<ulong> FindAvailableConvoyEscorts(World world, PlayerTown originTown, string originKey, int needed, bool keepOneJailorHome = false)
    {
        var picks = new List<ulong>(needed);
        if (needed <= 0) return picks;
        var table = world.Characters;
        var added = new HashSet<ulong>();

        bool IsEligibleEscort(ulong id)
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != originKey) return false;
            if (IsInPrisonerConvoy(id)) return false;
            if (_pay.TryGetValue(id, out var pay) && pay.Unpaid > 0) return false;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) return false;
            if (table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false } } cold || cold.Faction != originTown.Owner) return false;
            if (!InTown(table.Next[slot].Position, originTown)) return false;
            if (_caravanGuards.ContainsKey(id) && CaravanOfGuard(id) is { } cv && CaravanAway(world, cv, originTown)) return false;
            if (cold.InCombat || cold.Fleeing || cold.IsImprisoned || cold.SlaveState != 0 || !cold.CarriedBy.IsNone || !cold.Carrying.IsNone
                || Orders.Holding(cold) || _mustered.ContainsKey(originKey) || _musterActive.ContainsKey(c) || _hunts.ContainsKey(c)
                || _executions.ContainsKey(id) || _treating.ContainsKey(id) || _kitTrips.ContainsKey(id) || _bedHealing.ContainsKey(id)
                || _corpseJobs.ContainsKey(id) || _captiveJobs.ContainsKey(id) || _jailorRounds.ContainsKey(id) || _rounds.ContainsKey(id)
                || _butcherRounds.ContainsKey(id) || _handlerRounds.ContainsKey(id) || _stewardDuty.ContainsKey(id) || _unloadRounds.ContainsKey(id)
                || _incinerateRounds.ContainsKey(id)
                || IsResidentAwayCaptured(world, id, originKey))
                return false;
            return true;
        }

        void Scan(IEnumerable<ulong> pool)
        {
            foreach (ulong id in pool)
            {
                if (picks.Count >= needed) break;
                if (!added.Contains(id) && IsEligibleEscort(id))
                {
                    added.Add(id);
                    picks.Add(id);
                }
            }
        }

        Scan(_caravanGuards.Where(p => p.Value == originKey).Select(p => p.Key));
        if (picks.Count < needed) Scan(_patrolGuards.Where(p => p.Value == originKey).Select(p => p.Key));
        if (picks.Count < needed)
        {
            Scan(_customJobHolders.Keys.Where(cid =>
                _residents.TryGetValue(cid, out var cr) && cr.Town == originKey
                && CustomDutyActive(world, cid, CustomDutyKind.TownPatrol)
                && !HasCustomDuty(cid, CustomDutyKind.Jailor)));
        }
        if (picks.Count < needed)
        {
            var eligibleJailors = _jailors.Where(p => p.Value == originKey && IsEligibleEscort(p.Key)).Select(p => p.Key).ToList();
            bool hasCustomJailorAtHome = _customJobHolders.Keys.Any(jid =>
                _residents.TryGetValue(jid, out var jr) && jr.Town == originKey
                && CustomDutyActive(world, jid, CustomDutyKind.Jailor)
                && CustomJobOf(jid) is { } cjDef && CustomJobShiftOf(cjDef, jid) is Shift.Always or Shift.Day
                && !IsInPrisonerConvoy(jid)
                && PayOf(jid).Unpaid == 0
                && !IsResidentAwayCaptured(world, jid, originKey)
                && world.LastingIds.Find(new LastingId(jid)) is { IsNone: false } jc
                && table.TryResolveNext(jc, out int jslot) && table.Next[jslot].Alive
                && table.Cold(jslot) is { Medical: { Dead: false, Incapacitated: false }, IsImprisoned: false, SlaveState: 0 }
                && InTown(table.Next[jslot].Position, originTown));
            if (keepOneJailorHome && !hasCustomJailorAtHome)
            {
                if (eligibleJailors.Count > 1)
                    Scan(eligibleJailors.Take(eligibleJailors.Count - 1));
            }
            else
            {
                Scan(eligibleJailors);
            }
        }
        return picks;
    }

    /// <summary>
    /// Runs every second in <see cref="SlowWorldSteps"/>: queues overflow prison transfers, launches ready prisoner/slave convoys with
    /// pre-reserved destination cages, drives active convoys, handles escort wipeouts, and transfers cages/slaves cleanly on arrival.
    /// </summary>
    void StepPrisonerConvoys(World world)
    {
        if (world.Tick % 30 != 0) return;

        // 1. Periodic overflow camp queuing (every 10 seconds) when a town has an overflow prison camp configured.
        if (world.Tick % 300 == 0)
            QueueOverflowPrisonerTransfers(world);

        if (_prisonerTransfers.Count == 0 && _prisonerConvoys.Count == 0) return;

        // 2. Prune stale queued transfers and launch convoys whenever destination cages and escorts are available.
        if (_prisonerTransfers.Count > 0)
        {
            PruneAndLaunchPrisonerConvoys(world);
        }

        // 3. Drive active convoys.
        if (_prisonerConvoys.Count > 0)
        {
            foreach (var convoy in _prisonerConvoys.Values.ToList())
                DrivePrisonerConvoy(world, convoy);
            RebuildConvoyRuntimeCaches();
        }
    }

    void QueueOverflowPrisonerTransfers(World world)
    {
        var table = world.Characters;
        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town)) continue;
            if (state.OverflowPrisonerTown.Length == 0 || state.OverflowPrisonerTown == state.Key) continue;
            if (FindTown(world, state.OverflowPrisonerTown) is not { } destTown || IsCityProperty(destTown) || destTown.Owner != town.Owner) continue;
            int freeAtDest = CountFreeTransferCages(world, destTown, state.OverflowPrisonerTown);
            int alreadyQueued = _prisonerTransfers.Values.Count(q => q.OriginTown == state.Key && q.DestTown == state.OverflowPrisonerTown);
            int slotsLeft = freeAtDest - alreadyQueued;
            if (slotsLeft <= 0) continue;

            // Queue caged prisoners (not sentenced to Free, Execute, or Recruit) when local cages are full or ForwardAllPrisoners is enabled.
            int freeAtOrigin = CountFreeTransferCages(world, town, state.Key);
            if (!state.ForwardAllPrisoners && freeAtOrigin > 1) continue;

            for (int s = 0; s < table.HighWater && slotsLeft > 0; s++)
            {
                if (!table.Next[s].Alive || table.Cold(s) is not { IsImprisoned: true, InWhat: { Length: > 0 } cageId, Medical.Dead: false } cold) continue;
                if (cold.Faction == town.Owner || SquadRegistry.IsAnimal(cold)) continue;
                if (CageBuildingOf(world, cageId) is not { Complete: true, Destroyed: false } csite
                    || csite.Owner != town.Owner || TownOf(world, csite) != town.Number) continue;
                var cid = table.IdOf(s);
                ulong lid = world.LastingIds.GetOrGive(cid).Value;
                if (_prisonerTransfers.ContainsKey(lid) || IsCaptiveInTransit(lid)) continue;
                bool isSlave = _slaves.TryGetValue(lid, out var srec) && srec.Town == state.Key;
                if (!isSlave && _sentences.TryGetValue(lid, out var sent) && sent.Sentence is Sentence.Free or Sentence.Execute or Sentence.Recruit) continue;

                _prisonerTransfers[lid] = new QueuedCaptiveTransfer
                {
                    OriginTown = state.Key,
                    DestTown = state.OverflowPrisonerTown,
                    IsSlave = isSlave,
                    Name = cold.Name,
                };
                slotsLeft--;
                _dirty = true;
            }
        }
    }

    void PruneAndLaunchPrisonerConvoys(World world)
    {
        var table = world.Characters;
        var grouped = new SortedDictionary<string, (string Origin, string Dest, List<(ulong Id, QueuedCaptiveTransfer Xfer)> Items)>(StringComparer.Ordinal);

        foreach (var (lid, q) in _prisonerTransfers.ToList())
        {
            if (IsCaptiveInTransit(lid)) { _prisonerTransfers.Remove(lid); continue; }
            if (FindTown(world, q.OriginTown) is not { } originTown || IsCityProperty(originTown)
                || FindTown(world, q.DestTown) is not { } destTown || IsCityProperty(destTown) || destTown.Owner != originTown.Owner)
            {
                _prisonerTransfers.Remove(lid);
                _dirty = true;
                continue;
            }
            var cid = world.LastingIds.Find(new LastingId(lid));
            if (cid.IsNone || !table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical.Dead: false } cold)
            {
                _prisonerTransfers.Remove(lid);
                _dirty = true;
                continue;
            }
            bool stillSlave = _slaves.TryGetValue(lid, out var srec) && srec.Town == q.OriginTown && cold.SlaveState == 1 && cold.SlaveOwner == originTown.Owner;
            if (q.IsSlave && !stillSlave)
            {
                _prisonerTransfers.Remove(lid);
                _dirty = true;
                continue;
            }
            if (!q.IsSlave && (!cold.IsImprisoned || cold.InWhat is not { Length: > 0 } cageId
                || CageBuildingOf(world, cageId) is not { } csite || TownOf(world, csite) != originTown.Number))
            {
                _prisonerTransfers.Remove(lid);
                _dirty = true;
                continue;
            }

            string routeKey = $"{q.OriginTown}\0{q.DestTown}";
            if (!grouped.TryGetValue(routeKey, out var entryGroup))
                grouped[routeKey] = entryGroup = (q.OriginTown, q.DestTown, []);
            entryGroup.Items.Add((lid, q));
        }

        foreach (var (_, (originKey, destKey, batch)) in grouped)
        {
            if (_mustered.ContainsKey(originKey)) continue;
            if (FindTown(world, originKey) is not { } originTown || FindTown(world, destKey) is not { } destTown) continue;
            var originState = TownOf(originKey);
            int minBatch = Math.Clamp(originState.PrisonerConvoyMinBatch, 1, 16);
            if (batch.Count < minBatch) continue;

            var freeCages = FreeTransferCagesAt(world, destTown, destKey);
            if (freeCages.Count < minBatch) continue;

            // Fit up to 16 captives per convoy (limited by free destination cages and available escorts / mobile carrier-cage beasts).
            var candidates = batch.Take(Math.Min(16, freeCages.Count)).ToList();
            var carrierBeasts = FindAvailableCarrierCageAnimals(world, originTown, originKey);
            ulong carrierAnimalId = carrierBeasts.Count > 0 ? carrierBeasts[0].AnimalId : 0;
            var mobileCages = carrierBeasts.Count > 0 ? carrierBeasts[0].FreeCages : [];

            int candUnenslaved = candidates.Count(c => !c.Xfer.IsSlave);
            int candMobile = Math.Min(candUnenslaved, mobileCages.Count);
            int candShoulder = candUnenslaved - candMobile;
            int candSlaves = candidates.Count(c => c.Xfer.IsSlave);
            int escortsNeeded = RequiredEscortsForConvoy(candShoulder, candSlaves, candMobile);
            var candidateIds = new HashSet<ulong>(candidates.Select(c => c.Id));
            bool slavesRemainingHome = _slaves.Any(kv => kv.Value.Town == originKey && !candidateIds.Contains(kv.Key));
            var escorts = FindAvailableConvoyEscorts(world, originTown, originKey, escortsNeeded, keepOneJailorHome: slavesRemainingHome);
            if (escorts.Count == 0) continue;

            // Assign unenslaved prisoners to mobile carrier cages first (frees escorts' shoulders), then to escort shoulders.
            var selected = new List<(ulong Id, QueuedCaptiveTransfer Xfer, string MobileCageId)>();
            int mobileUsed = 0;
            int shoulderUsed = 0;
            int slavesUsed = 0;
            int maxSlaves = escorts.Count * 4;
            foreach (var cand in candidates)
            {
                if (!cand.Xfer.IsSlave)
                {
                    if (mobileUsed < mobileCages.Count)
                    {
                        selected.Add((cand.Id, cand.Xfer, mobileCages[mobileUsed++]));
                    }
                    else if (shoulderUsed < escorts.Count)
                    {
                        shoulderUsed++;
                        selected.Add((cand.Id, cand.Xfer, ""));
                    }
                }
                else
                {
                    if (slavesUsed >= maxSlaves) continue;
                    slavesUsed++;
                    selected.Add((cand.Id, cand.Xfer, ""));
                }
            }
            if (selected.Count < minBatch) continue;

            int needActual = RequiredEscortsForConvoy(shoulderUsed, slavesUsed, mobileUsed);
            if (escorts.Count > needActual) escorts.RemoveRange(needActual, escorts.Count - needActual);
            if (mobileUsed == 0) carrierAnimalId = 0;

            var convoy = new PrisonerConvoy
            {
                Serial = ++_serial,
                OriginTown = originKey,
                DestTown = destKey,
                Stage = PrisonerConvoyStage.Gathering,
                StartedAt = world.GameHours,
                ExpectedArrive = world.GameHours + 6.0,
                Escorts = escorts,
                CarrierAnimalId = carrierAnimalId,
            };

            int carrierIdx = 0;
            for (int i = 0; i < selected.Count; i++)
            {
                var (lid, xfer, mobCage) = selected[i];
                var cage = freeCages[i];
                // Assign shoulder carriers from the tail of escorts so escorts[0] stays free to load mobile saddle cages when extra escorts exist.
                ulong carrier = (!xfer.IsSlave && mobCage.Length == 0) ? escorts[escorts.Count - 1 - (carrierIdx++ % escorts.Count)] : 0;
                convoy.Captives.Add(new PrisonerConvoyEntry
                {
                    CaptiveId = lid,
                    IsSlave = xfer.IsSlave,
                    Name = xfer.Name,
                    DestCageId = cage.Id,
                    CarrierEscortId = carrier,
                    MobileCageId = mobCage,
                });
                _prisonerTransfers.Remove(lid);
            }

            _prisonerConvoys[convoy.Serial] = convoy;
            RebuildConvoyRuntimeCaches();
            foreach (ulong eid in escorts)
            {
                var ec = world.LastingIds.Find(new LastingId(eid));
                if (!ec.IsNone && table.TryResolveNext(ec, out int eslot) && table.Next[eslot].Alive && table.Cold(eslot) is { } ecold)
                    WakeForDuty(world, ec, eslot, ecold, eid);
            }
            TownOf(originKey).Tell(world.GameHours, $"Assembling prisoner convoy of {convoy.Captives.Count} captive(s) to {destTown.Name}");
            Log($"{originTown.Name}: launched prisoner convoy #{convoy.Serial} to {destTown.Name} ({convoy.Captives.Count} captive(s), {convoy.Escorts.Count} escort(s))");
            _dirty = true;
        }
    }

    void DrivePrisonerConvoy(World world, PrisonerConvoy convoy)
    {
        var table = world.Characters;
        var originTown = FindTown(world, convoy.OriginTown);
        var destTown = FindTown(world, convoy.DestTown);

        // Count standing escorts; check wipeout rule!
        var standingEscorts = new List<(ulong Id, CharacterId Cid, int Slot, CharacterCold Cold, Vector3 Pos)>();
        for (int i = 0; i < convoy.Escorts.Count; i++)
        {
            ulong eid = convoy.Escorts[i];
            var ec = world.LastingIds.Find(new LastingId(eid));
            if (ec.IsNone || !table.TryResolveNext(ec, out int eslot) || !table.Next[eslot].Alive) continue;
            if (table.Cold(eslot) is not { } ecold || !Standing(table, eslot, ecold)) continue;
            standingEscorts.Add((eid, ec, eslot, ecold, table.Next[eslot].Position));
        }

        if (EscortPartyWipedOut(standingEscorts.Count))
        {
            HandleConvoyEscortWipeout(world, convoy, originTown, destTown);
            return;
        }

        var lead = standingEscorts[0];
        if (originTown is not null)
            SyncConvoyRoadSquad(world, convoy, originTown, standingEscorts);

        if (convoy.Stage != PrisonerConvoyStage.Returning && (originTown is null || destTown is null || destTown.Owner != originTown.Owner))
        {
            AbortPrisonerConvoyHome(world, convoy, originTown, standingEscorts, "destination town is no longer available");
            return;
        }

        switch (convoy.Stage)
        {
            case PrisonerConvoyStage.Gathering:
            {
                // Reserve one standing escort for mobile-cage loading when any captive is not yet inside its saddle cage so multi-escort
                // convoys cannot deadlock with every escort holding a shoulder captive.
                ulong reservedMobileLoaderId = 0;
                var pendingMobileCaptive = convoy.Captives.FirstOrDefault(mc =>
                    !mc.IsSlave && mc.MobileCageId.Length > 0
                    && world.LastingIds.Find(new LastingId(mc.CaptiveId)) is { IsNone: false } mcc
                    && table.TryResolveNext(mcc, out int mcs) && table.Cold(mcs)?.InWhat != mc.MobileCageId);
                if (pendingMobileCaptive is not null)
                {
                    var pmCid = world.LastingIds.Find(new LastingId(pendingMobileCaptive.CaptiveId));
                    var holdingLoader = standingEscorts.FirstOrDefault(e => e.Cold.Carrying == pmCid);
                    if (holdingLoader.Id != 0) reservedMobileLoaderId = holdingLoader.Id;
                    else reservedMobileLoaderId = standingEscorts.FirstOrDefault(e => e.Cold.Carrying.IsNone).Id;
                }

                bool allReady = true;
                bool leadBusyGathering = reservedMobileLoaderId == lead.Id;
                Vector3? firstUncagedSlaveToMeet = null;
                for (int i = convoy.Captives.Count - 1; i >= 0; i--)
                {
                    var entry = convoy.Captives[i];
                    var cc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
                    if (cc.IsNone || !table.TryResolveNext(cc, out int cslot) || !table.Next[cslot].Alive
                        || table.Cold(cslot) is not { Medical.Dead: false } ccold)
                    {
                        convoy.Captives.RemoveAt(i);
                        continue;
                    }

                    if (!entry.IsSlave && entry.MobileCageId.Length > 0)
                    {
                        if (ccold.IsImprisoned && ccold.InWhat == entry.MobileCageId) continue;
                        allReady = false;
                        if (world.Fixtures.Find(entry.MobileCageId) is not { Kind: FixtureKind.Cage } mobCage)
                        {
                            entry.MobileCageId = "";
                            entry.CarrierEscortId = lead.Id;
                            continue;
                        }
                        var shoulderAssigned = new HashSet<ulong>();
                        for (int si = 0; si < convoy.Captives.Count; si++)
                        {
                            var se = convoy.Captives[si];
                            if (!se.IsSlave && se.MobileCageId.Length == 0 && se.CarrierEscortId != 0) shoulderAssigned.Add(se.CarrierEscortId);
                        }
                        var loader = standingEscorts.FirstOrDefault(e => e.Cold.Carrying == cc);
                        if (loader.Id == 0) loader = standingEscorts.FirstOrDefault(e => e.Cold.Carrying.IsNone && !shoulderAssigned.Contains(e.Id));
                        if (loader.Id == 0) loader = standingEscorts.FirstOrDefault(e => e.Cold.Carrying.IsNone);
                        if (loader.Id == 0) continue;
                        if (loader.Id == lead.Id) leadBusyGathering = true;

                        if (loader.Cold.Carrying == cc)
                        {
                            float dMob = Vector2.Distance(new(loader.Pos.X, loader.Pos.Z), new(mobCage.Position.X, mobCage.Position.Z));
                            if (dMob <= 55f)
                            {
                                if (FixtureRegistry.IsFree(table, mobCage) && ccold.Carrying.IsNone)
                                {
                                    _carry?.LetGo(world, loader.Slot);
                                    world.Fixtures.Imprison(world, cc, mobCage, prisonTime: 100f);
                                }
                            }
                            else if (!IsOrderedWalkToward(world, table, loader.Slot, mobCage.Position, 30f))
                            {
                                world.GiveOrder(loader.Cid, TaskType.MoveCusOrdered, point: mobCage.Position);
                            }
                        }
                        else if (ccold.IsImprisoned && ccold.InWhat is { Length: > 0 } origCageId && CageBuildingOf(world, origCageId) is { } origCageSite)
                        {
                            var cagePos = CagePositionOf(world, origCageId, origCageSite);
                            float d = Vector2.Distance(new(loader.Pos.X, loader.Pos.Z), new(cagePos.X, cagePos.Z));
                            if (d <= 40f)
                            {
                                if (world.Fixtures.Find(origCageId) is { Lock.Locked: true } origCage) origCage.Lock.Locked = false;
                                if (table.Next[loader.Slot].Task != (byte)CharacterTask.PickUp && !PlayerOrders.Holds(world, loader.Slot))
                                    EnqueueOrderForChar(world, loader.Cid, new PickUpOrder([loader.Cid], cc) { Tick = world.Tick + 1 });
                            }
                            else if (!IsOrderedWalkToward(world, table, loader.Slot, cagePos, 25f))
                            {
                                world.GiveOrder(loader.Cid, TaskType.MoveCusOrdered, point: cagePos);
                            }
                        }
                        else if (ccold.CarriedBy.IsNone && table.Next[loader.Slot].Task != (byte)CharacterTask.PickUp && !PlayerOrders.Holds(world, loader.Slot))
                        {
                            EnqueueOrderForChar(world, loader.Cid, new PickUpOrder([loader.Cid], cc) { Tick = world.Tick + 1 });
                        }
                    }
                    else if (!entry.IsSlave)
                    {
                        // Find carrier escort (reassign to another free standing escort if original carrier fell).
                        var carrier = standingEscorts.FirstOrDefault(e => e.Id == entry.CarrierEscortId);
                        if (carrier.Id == 0)
                        {
                            carrier = standingEscorts.FirstOrDefault(e => e.Cold.Carrying.IsNone || e.Cold.Carrying == cc);
                            if (carrier.Id == 0) { convoy.Captives.RemoveAt(i); continue; }
                            entry.CarrierEscortId = carrier.Id;
                        }
                        // Hold shoulder pickup on the reserved mobile-cage loader (or the sole escort) while a mobile-cage prisoner awaits loading.
                        if (reservedMobileLoaderId != 0 && carrier.Id == reservedMobileLoaderId && carrier.Cold.Carrying != cc)
                        {
                            allReady = false;
                            continue;
                        }

                        if (carrier.Cold.Carrying == cc) continue; // Ready!
                        allReady = false;
                        if (carrier.Id == lead.Id) leadBusyGathering = true;

                        if (ccold.IsImprisoned && ccold.InWhat is { Length: > 0 } origCageId
                            && CageBuildingOf(world, origCageId) is { } origCageSite)
                        {
                            var cagePos = CagePositionOf(world, origCageId, origCageSite);
                            float d = Vector2.Distance(new(carrier.Pos.X, carrier.Pos.Z), new(cagePos.X, cagePos.Z));
                            if (d <= 40f)
                            {
                                // Unlock the player-owned cage in place and lift directly out of the open cage; releasing a conscious hostile first
                                // causes CarrySystem.Liftable to reject PickUpOrder.
                                if (world.Fixtures.Find(origCageId) is { Lock.Locked: true } origCage)
                                    origCage.Lock.Locked = false;
                                if (table.Next[carrier.Slot].Task != (byte)CharacterTask.PickUp && !PlayerOrders.Holds(world, carrier.Slot))
                                    EnqueueOrderForChar(world, carrier.Cid, new PickUpOrder([carrier.Cid], cc) { Tick = world.Tick + 1 });
                            }
                            else if (!IsOrderedWalkToward(world, table, carrier.Slot, cagePos, 25f))
                            {
                                world.GiveOrder(carrier.Cid, TaskType.MoveCusOrdered, point: cagePos);
                            }
                        }
                        else if (ccold.CarriedBy.IsNone)
                        {
                            if (table.Next[carrier.Slot].Task != (byte)CharacterTask.PickUp && !PlayerOrders.Holds(world, carrier.Slot))
                                EnqueueOrderForChar(world, carrier.Cid, new PickUpOrder([carrier.Cid], cc) { Tick = world.Tick + 1 });
                        }
                    }
                    else
                    {
                        // Shackled town slave: release from cage if caged, clear daytime work jobs, and form up within 130u of lead before departing.
                        if (ccold.IsImprisoned && ccold.InWhat is { Length: > 0 } origCageId
                            && CageBuildingOf(world, origCageId) is { } origCageSite)
                        {
                            allReady = false;
                            var cagePos = CagePositionOf(world, origCageId, origCageSite);
                            float d = Vector2.Distance(new(lead.Pos.X, lead.Pos.Z), new(cagePos.X, cagePos.Z));
                            if (d <= 45f)
                            {
                                world.Fixtures.Release(world, cc, originTown!.Owner, jailer: true);
                                if (ccold.Jobs.Count > 0) ClearSlaveJobs(world, cslot, ccold);
                                EnsureSlaveSquadAndPackage(world, cslot, cc, ccold, originTown.Name);
                                EnsureSingleLockedSlaveShackles(world, originTown.Number, ccold);
                                if (lead.Cold.SquadId >= 0) ccold.SlaveMaster = lead.Cold.SquadId;
                            }
                            else if (!leadBusyGathering)
                            {
                                leadBusyGathering = true;
                                if (!IsOrderedWalkToward(world, table, lead.Slot, cagePos, 25f))
                                    world.GiveOrder(lead.Cid, TaskType.MoveCusOrdered, point: cagePos);
                            }
                        }
                        else
                        {
                            if (ccold.Jobs.Count > 0) ClearSlaveJobs(world, cslot, ccold);
                            EnsureSlaveSquadAndPackage(world, cslot, cc, ccold, originTown!.Name);
                            EnsureSingleLockedSlaveShackles(world, originTown.Number, ccold);
                            if (lead.Cold.SquadId >= 0) ccold.SlaveMaster = lead.Cold.SquadId;
                            if (ccold.CarriedBy.IsNone && ccold.Medical is { Incapacitated: false })
                            {
                                var spos = table.Next[cslot].Position;
                                float dLead = Vector2.Distance(new(spos.X, spos.Z), new(lead.Pos.X, lead.Pos.Z));
                                if (dLead > 130f)
                                {
                                    allReady = false;
                                    if (!IsOrderedWalkToward(world, table, cslot, lead.Pos, 55f))
                                        world.GiveOrder(cc, TaskType.MoveCusOrdered, point: lead.Pos);
                                    firstUncagedSlaveToMeet = spos;
                                }
                            }
                        }
                    }
                }

                if (!leadBusyGathering && firstUncagedSlaveToMeet is { } meetPos && lead.Cold.Carrying.IsNone
                    && !convoy.Captives.Any(e => !e.IsSlave && e.CarrierEscortId == lead.Id))
                {
                    leadBusyGathering = true;
                    if (!IsOrderedWalkToward(world, table, lead.Slot, meetPos, 55f))
                        world.GiveOrder(lead.Cid, TaskType.MoveCusOrdered, point: meetPos);
                }

                if (convoy.Captives.Count == 0)
                {
                    FinishPrisonerConvoy(world, convoy);
                    return;
                }

                if (allReady || world.GameHours >= convoy.ExpectedArrive)
                {
                    // Drop any ungathered unenslaved prisoners or still-imprisoned origin slaves on timeout so the convoy never stalls at destination.
                    for (int i = convoy.Captives.Count - 1; i >= 0; i--)
                    {
                        var entry = convoy.Captives[i];
                        var cc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
                        if (entry.IsSlave)
                        {
                            bool stillCaged = cc.IsNone || !table.TryResolveNext(cc, out int ss) || table.Cold(ss)?.IsImprisoned == true;
                            if (stillCaged) convoy.Captives.RemoveAt(i);
                            continue;
                        }
                        bool loadedMobile = entry.MobileCageId.Length > 0 && !cc.IsNone && table.TryResolveNext(cc, out int ms) && table.Cold(ms)?.InWhat == entry.MobileCageId;
                        if (!loadedMobile && !standingEscorts.Any(e => e.Cold.Carrying == cc))
                            convoy.Captives.RemoveAt(i);
                    }
                    if (convoy.Captives.Count == 0)
                    {
                        FinishPrisonerConvoy(world, convoy);
                        return;
                    }

                    var destCentre = Centre(destTown!);
                    float dist = Vector2.Distance(new(lead.Pos.X, lead.Pos.Z), destCentre);
                    convoy.Stage = PrisonerConvoyStage.Outbound;
                    convoy.StartedAt = world.GameHours;
                    convoy.ExpectedArrive = world.GameHours + Math.Clamp(dist / 50.0, 36.0, 144.0);
                    convoy.LastWalkTick = 0;
                    convoy.PathRetries = 0;
                    TownOf(convoy.OriginTown).Tell(world.GameHours, $"Prisoner convoy departed for {destTown!.Name} with {convoy.Captives.Count} captive(s)");
                    Log($"{originTown!.Name}: prisoner convoy #{convoy.Serial} outbound to {destTown.Name} ({convoy.Captives.Count} captive(s), {dist:0}u away)");
                    _dirty = true;
                }
                break;
            }

            case PrisonerConvoyStage.Outbound:
            {
                Vector3? combatRallyPos = null;
                float combatRallyDist = float.MaxValue;
                foreach (var esc in standingEscorts)
                {
                    if (esc.Cold.InCombat)
                    {
                        combatRallyPos = esc.Pos;
                        combatRallyDist = 0f;
                        break;
                    }
                }

                var marchingSlaves = new List<(CharacterId Cid, int Slot, CharacterCold Cold, Vector3 Pos)>();
                Vector3? downedMemberPos = null;
                bool carrierConfirmedDead = false;
                if (convoy.CarrierAnimalId != 0)
                {
                    if (!_animals.ContainsKey(convoy.CarrierAnimalId))
                    {
                        carrierConfirmedDead = true;
                    }
                    else
                    {
                        var cac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                        if (!cac.IsNone && table.TryResolveNext(cac, out int cas)
                            && (!table.Next[cas].Alive || table.Cold(cas) is not { Medical.Dead: false }))
                        {
                            carrierConfirmedDead = true;
                        }
                    }
                }

                // Prune any unenslaved captive who was dropped/escaped or died mid-road, and track marching shackled slaves.
                for (int i = convoy.Captives.Count - 1; i >= 0; i--)
                {
                    var entry = convoy.Captives[i];
                    var cc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
                    if (cc.IsNone || !table.TryResolveNext(cc, out int cslot) || !table.Next[cslot].Alive
                        || table.Cold(cslot) is not { Medical.Dead: false } ccold)
                    {
                        convoy.Captives.RemoveAt(i);
                        continue;
                    }
                    if (!entry.IsSlave)
                    {
                        bool carrierDead = carrierConfirmedDead;
                        bool inMobileCage = !carrierDead && entry.MobileCageId.Length > 0 && ccold.IsImprisoned && ccold.InWhat == entry.MobileCageId;
                        bool carriedByEscort = standingEscorts.Any(e => e.Cold.Carrying == cc);
                        if (!inMobileCage && !carriedByEscort && ccold.CarriedBy.IsNone && ccold.Medical is { Incapacitated: false })
                        {
                            TownOf(convoy.OriginTown).Tell(world.GameHours, $"{entry.Name} broke free from the prisoner convoy on the road");
                            convoy.Captives.RemoveAt(i);
                        }
                        else if (carrierDead && entry.MobileCageId.Length > 0 && ccold.IsImprisoned && ccold.InWhat == entry.MobileCageId)
                        {
                            // Carrier beast fell mid-road: leave captive safely released so Delivering doesn't wait forever on a dead beast.
                            if (originTown is not null) world.Fixtures.Release(world, cc, originTown.Owner, jailer: false);
                            convoy.Captives.RemoveAt(i);
                        }
                    }
                    else
                    {
                        if (lead.Cold.SquadId >= 0) ccold.SlaveMaster = lead.Cold.SquadId;
                        var spos = table.Next[cslot].Position;
                        if (ccold.InCombat)
                        {
                            float cd = Vector2.Distance(new(spos.X, spos.Z), new(lead.Pos.X, lead.Pos.Z));
                            if (cd <= 1500f && cd < combatRallyDist)
                            {
                                combatRallyDist = cd;
                                combatRallyPos = spos;
                            }
                        }
                        else if (ccold.CarriedBy.IsNone && !ccold.IsImprisoned)
                        {
                            if (ccold.Medical is { Incapacitated: true })
                            {
                                if (Vector2.Distance(new(spos.X, spos.Z), new(lead.Pos.X, lead.Pos.Z)) <= 2800f)
                                    downedMemberPos ??= spos;
                            }
                            else
                            {
                                marchingSlaves.Add((cc, cslot, ccold, spos));
                            }
                        }
                    }
                }

                if (carrierConfirmedDead)
                {
                    convoy.CarrierAnimalId = 0;
                    _dirty = true;
                }

                for (int i = 0; i < convoy.Escorts.Count; i++)
                {
                    ulong eid = convoy.Escorts[i];
                    if (eid == lead.Id) continue;
                    var ec = world.LastingIds.Find(new LastingId(eid));
                    if (ec.IsNone || !table.TryResolveNext(ec, out int eslot) || !table.Next[eslot].Alive) continue;
                    if (table.Cold(eslot) is not { Medical.Dead: false } ecold) continue;
                    if ((ecold.Medical is { Incapacitated: true } || ecold.Medical is { Crawling: true })
                        && !ecold.IsImprisoned && ecold.CarriedBy.IsNone && ecold.SlaveState == 0)
                    {
                        var epos = table.Next[eslot].Position;
                        if (Vector2.Distance(new(epos.X, epos.Z), new(lead.Pos.X, lead.Pos.Z)) <= 2800f)
                            downedMemberPos ??= epos;
                    }
                }

                if (convoy.CarrierAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                    if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { Medical.Dead: false } acold)
                    {
                        var apos = table.Next[aslot].Position;
                        if (acold.InCombat)
                        {
                            float cd = Vector2.Distance(new(apos.X, apos.Z), new(lead.Pos.X, lead.Pos.Z));
                            if (cd <= 1500f && cd < combatRallyDist)
                            {
                                combatRallyDist = cd;
                                combatRallyPos = apos;
                            }
                        }
                        else if (acold.Medical is { Incapacitated: true }
                            && Vector2.Distance(new(apos.X, apos.Z), new(lead.Pos.X, lead.Pos.Z)) <= 2800f)
                        {
                            downedMemberPos ??= apos;
                        }
                    }
                }

                if (convoy.Captives.Count == 0)
                {
                    BeginConvoyReturn(world, convoy, originTown!, standingEscorts);
                    return;
                }

                var destCentre = Centre(destTown!);
                var destPoint = new Vector3(destCentre.X, destTown!.Position.Y, destCentre.Y);
                float arriveRadius = MathF.Max(destTown.Radius, 220f);
                float distToDest = Vector2.Distance(new(lead.Pos.X, lead.Pos.Z), destCentre);

                // Require all surviving escorts, marching slaves (including knocked-out survivors recovering after an ambush), and any carrier beast
                // to be near the destination camp before switching to Delivering.
                bool allMarchersNearDest = downedMemberPos is null
                    || Vector2.Distance(new(downedMemberPos.Value.X, downedMemberPos.Value.Z), destCentre) <= arriveRadius + 140f;
                for (int i = 1; i < standingEscorts.Count && allMarchersNearDest; i++)
                {
                    var se = standingEscorts[i];
                    if (Vector2.Distance(new(se.Pos.X, se.Pos.Z), destCentre) > arriveRadius + 140f)
                        allMarchersNearDest = false;
                }
                for (int i = 0; i < marchingSlaves.Count && allMarchersNearDest; i++)
                {
                    var ms = marchingSlaves[i];
                    if (Vector2.Distance(new(ms.Pos.X, ms.Pos.Z), destCentre) > arriveRadius + 140f)
                        allMarchersNearDest = false;
                }
                if (allMarchersNearDest && convoy.CarrierAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                    if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { Medical.Dead: false })
                    {
                        var apos = table.Next[aslot].Position;
                        if (Vector2.Distance(new(apos.X, apos.Z), destCentre) > arriveRadius + 140f)
                            allMarchersNearDest = false;
                    }
                }

                if (distToDest <= arriveRadius && allMarchersNearDest && combatRallyPos is null && downedMemberPos is null)
                {
                    convoy.Stage = PrisonerConvoyStage.Delivering;
                    convoy.ExpectedArrive = world.GameHours + 8.0;
                    convoy.PathRetries = 0;
                    convoy.LastWalkTick = 0;
                    Log($"{destTown.Name}: prisoner convoy #{convoy.Serial} arrived, delivering {convoy.Captives.Count} captive(s)");
                    _dirty = true;
                    return;
                }

                if (world.GameHours >= convoy.ExpectedArrive)
                {
                    AbortPrisonerConvoyHome(world, convoy, originTown, standingEscorts, "could not reach the destination camp in time");
                    return;
                }

                // Active road defense: if any marching slave, carrier beast, or escort is fighting, rush idle escorts to protect them.
                if (combatRallyPos is { } fightAt)
                {
                    convoy.LastWalkTick = 0;
                    foreach (var esc in standingEscorts)
                    {
                        if (esc.Cold.InCombat || table.Next[esc.Slot].Task == (byte)CharacterTask.Treat) continue;
                        float ed = Vector2.Distance(new(esc.Pos.X, esc.Pos.Z), new(fightAt.X, fightAt.Z));
                        if (ed > 35f && !IsOrderedWalkToward(world, table, esc.Slot, fightAt, 55f))
                        {
                            world.GiveOrder(esc.Cid, TaskType.MoveCusOrdered, point: fightAt);
                        }
                    }
                    return;
                }

                // Severe lag behind lead or knocked-out follower (> 185u further from destination than lead): walk escorts back toward the straggler
                // via MoveCusOrdered (never clearing OrderQueue to empty, which would drop a shoulder-carried prisoner). Moderate lag (75..185u) and
                // followers ahead of lead are handled smoothly by SyncConvoySpeedCaps without stopping or ratcheting.
                Vector3? rallyLaggardPos = downedMemberPos;
                float maxLag = 0f;
                var lead2 = new Vector2(lead.Pos.X, lead.Pos.Z);
                for (int i = 1; i < standingEscorts.Count; i++)
                {
                    var se = standingEscorts[i];
                    float elat = ConvoyLateralOrBehind(new(se.Pos.X, se.Pos.Z), lead2, destCentre, distToDest, out float ed, out float ebehind);
                    float eff = ConvoyEffectiveLag(ebehind, elat);
                    if (eff > 185f && ed > 185f && ed <= 2800f && eff > maxLag)
                    {
                        maxLag = eff;
                        rallyLaggardPos = se.Pos;
                    }
                }
                for (int i = 0; i < marchingSlaves.Count; i++)
                {
                    var ms = marchingSlaves[i];
                    float slat = ConvoyLateralOrBehind(new(ms.Pos.X, ms.Pos.Z), lead2, destCentre, distToDest, out float sd, out float behind);
                    float eff = ConvoyEffectiveLag(behind, slat);
                    if (eff > 185f && sd > 185f && sd <= 2800f && eff > maxLag)
                    {
                        maxLag = eff;
                        rallyLaggardPos = ms.Pos;
                    }
                }
                if (convoy.CarrierAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                    if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false })
                    {
                        var apos = table.Next[aslot].Position;
                        float alat = ConvoyLateralOrBehind(new(apos.X, apos.Z), lead2, destCentre, distToDest, out float ad, out float abehind);
                        float eff = ConvoyEffectiveLag(abehind, alat);
                        if (eff > 195f && ad > 195f && ad <= 2800f && eff > maxLag)
                        {
                            maxLag = eff;
                            rallyLaggardPos = apos;
                        }
                    }
                }

                if (rallyLaggardPos is { } holdAt)
                {
                    convoy.LastWalkTick = 0;
                    foreach (var esc in standingEscorts)
                    {
                        if (esc.Cold.InCombat || table.Next[esc.Slot].Task == (byte)CharacterTask.Treat) continue;
                        float ed = Vector2.Distance(new(esc.Pos.X, esc.Pos.Z), new(holdAt.X, holdAt.Z));
                        if (ed > 35f && !IsOrderedWalkToward(world, table, esc.Slot, holdAt, 55f))
                            world.GiveOrder(esc.Cid, TaskType.MoveCusOrdered, point: holdAt);
                    }
                    for (int i = 0; i < marchingSlaves.Count; i++)
                    {
                        var ms = marchingSlaves[i];
                        float sd = Vector2.Distance(new(ms.Pos.X, ms.Pos.Z), new(holdAt.X, holdAt.Z));
                        if (sd > 45f && !IsOrderedWalkToward(world, table, ms.Slot, holdAt, 65f))
                            world.GiveOrder(ms.Cid, TaskType.MoveCusOrdered, point: holdAt);
                    }
                    if (convoy.CarrierAnimalId != 0)
                    {
                        var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                        if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                            && table.Cold(aslot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false }
                            && Vector2.Distance(new(table.Next[aslot].Position.X, table.Next[aslot].Position.Z), new(holdAt.X, holdAt.Z)) > 55f
                            && !IsOrderedWalkToward(world, table, aslot, holdAt, 350f))
                        {
                            world.GiveOrder(ac, TaskType.MoveCusOrdered, point: holdAt);
                        }
                    }
                    return;
                }

                var step = (convoy.PathRetries > 0 && convoy.PathRetries % 2 == 1)
                    ? UnstuckStep(lead.Pos, destPoint, lead.Id, convoy.PathRetries)
                    : destPoint;

                bool leadNeedsOrder = !IsOrderedWalkToward(world, table, lead.Slot, step, 85f);
                bool retryDue = world.Tick - convoy.LastWalkTick >= 150;
                if (leadNeedsOrder || retryDue)
                {
                    if (retryDue && lead.Cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished && leadNeedsOrder
                        && convoy.LastWalkTick != 0 && distToDest > arriveRadius)
                    {
                        convoy.PathRetries++;
                        if (convoy.PathRetries >= 10)
                        {
                            AbortPrisonerConvoyHome(world, convoy, originTown, standingEscorts, "could not find a road to the destination camp");
                            return;
                        }
                        step = (convoy.PathRetries > 0 && convoy.PathRetries % 2 == 1)
                            ? UnstuckStep(lead.Pos, destPoint, lead.Id, convoy.PathRetries)
                            : destPoint;
                    }
                    if (!lead.Cold.InCombat && table.Next[lead.Slot].Task != (byte)CharacterTask.Treat
                        && Vector2.Distance(lead2, new(step.X, step.Z)) > 50f
                        && !IsOrderedWalkToward(world, table, lead.Slot, step, 85f))
                    {
                        world.GiveOrder(lead.Cid, TaskType.MoveCusOrdered, point: step);
                    }
                    if (retryDue || convoy.LastWalkTick == 0)
                        convoy.LastWalkTick = world.Tick;
                }

                // Trail lead.Pos across mountain ramps and switchbacks when > 95u off lead, switching smoothly to step within <= 75u.
                for (int i = 0; i < marchingSlaves.Count; i++)
                {
                    var ms = marchingSlaves[i];
                    OrderConvoyFollowerStep(world, table, ms.Cid, ms.Slot, ms.Pos, lead.Pos, step, destCentre, distToDest, 85f);
                }
                for (int i = 1; i < standingEscorts.Count; i++)
                {
                    var esc = standingEscorts[i];
                    if (esc.Cold.InCombat || table.Next[esc.Slot].Task == (byte)CharacterTask.Treat) continue;
                    OrderConvoyFollowerStep(world, table, esc.Cid, esc.Slot, esc.Pos, lead.Pos, step, destCentre, distToDest, 85f);
                }
                if (convoy.CarrierAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                    if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false })
                    {
                        OrderConvoyFollowerStep(world, table, ac, aslot, table.Next[aslot].Position, lead.Pos, step, destCentre, distToDest, 350f);
                    }
                }
                break;
            }

            case PrisonerConvoyStage.Delivering:
            {
                bool anyUndelivered = false;
                int deliveredNow = 0;
                for (int i = 0; i < convoy.Captives.Count; i++)
                {
                    var entry = convoy.Captives[i];
                    if (entry.Delivered) continue;

                    var cc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
                    if (cc.IsNone || !table.TryResolveNext(cc, out int cslot) || !table.Next[cslot].Alive
                        || table.Cold(cslot) is not { Medical.Dead: false } ccold)
                    {
                        entry.Delivered = true;
                        continue;
                    }

                    // Validate reserved destination cage or pick a fallback free cage at destination camp.
                    Fixture? cage = entry.DestCageId.Length > 0 ? world.Fixtures.Find(entry.DestCageId) : null;
                    if (cage is null || cage.Kind != FixtureKind.Cage || !FixtureRegistry.IsFree(table, cage)
                        || !CageAllowed(world, cage.Id)
                        || CageBuildingOf(world, cage.Id) is not { Complete: true, Destroyed: false } csite
                        || csite.Owner != destTown!.Owner || TownOf(world, csite) != destTown.Number)
                    {
                        var fallbacks = FreeTransferCagesAt(world, destTown!, convoy.DestTown);
                        cage = fallbacks.Count > 0 ? fallbacks[0] : null;
                        entry.DestCageId = cage?.Id ?? "";
                    }

                    if (cage is null)
                    {
                        // Every cage at destination disappeared while in transit: leave captive safely uncaged / release cleanly.
                        TownOf(convoy.DestTown).Tell(world.GameHours, $"Prisoner convoy arrived with {entry.Name}, but no free cage remained");
                        if (!entry.IsSlave)
                        {
                            var carrier = standingEscorts.FirstOrDefault(e => e.Cold.Carrying == cc);
                            if (carrier.Id != 0) PutCaptiveDown(world, carrier.Cid, carrier.Slot, cc);
                        }
                        else if (_slaves.TryGetValue(entry.CaptiveId, out var srec))
                        {
                            srec.Town = convoy.DestTown;
                            srec.CageId = "";
                            srec.WorkSite = "";
                            int destJailor = ActiveJailorSquad(world, convoy.DestTown);
                            ccold.SlaveMaster = destJailor;
                        }
                        entry.Delivered = true;
                        continue;
                    }

                    bool fromMobileCage = !entry.IsSlave && entry.MobileCageId.Length > 0 && ccold.IsImprisoned && ccold.InWhat == entry.MobileCageId;
                    var carrierEsc = !entry.IsSlave ? standingEscorts.FirstOrDefault(e => e.Cold.Carrying == cc) : lead;
                    if (!entry.IsSlave && !fromMobileCage && carrierEsc.Id == 0)
                    {
                        // Captive is neither carried nor in a mobile cage: do not measure lead's position or teleport captive into the cage.
                        entry.Delivered = true;
                        continue;
                    }

                    var actorPos = entry.IsSlave || fromMobileCage ? table.Next[cslot].Position : carrierEsc.Pos;
                    float distCage = Vector2.Distance(new(actorPos.X, actorPos.Z), new(cage.Position.X, cage.Position.Z));
                    if (distCage <= 55f)
                    {
                        if (!FixtureRegistry.IsFree(table, cage) || !ccold.Carrying.IsNone)
                        {
                            anyUndelivered = true;
                            continue;
                        }
                        if (fromMobileCage) world.Fixtures.Release(world, cc, destTown!.Owner, jailer: true);
                        else if (!entry.IsSlave && carrierEsc.Cold.Carrying == cc) _carry?.LetGo(world, carrierEsc.Slot);
                        if (entry.IsSlave) ClearSlaveJobs(world, cslot, ccold);
                        if (world.Fixtures.Imprison(world, cc, cage, prisonTime: 100f))
                        {
                            if (entry.IsSlave && _slaves.TryGetValue(entry.CaptiveId, out var srec))
                            {
                                EnsureSingleLockedSlaveShackles(world, destTown!.Number, ccold);
                                srec.Town = convoy.DestTown;
                                srec.CageId = cage.Id;
                                srec.WorkSite = "";
                                int destJailor = ActiveJailorSquad(world, convoy.DestTown);
                                ccold.SlaveMaster = destJailor;
                            }
                            else if (!entry.IsSlave && _sentences.TryGetValue(entry.CaptiveId, out var sm) && !sm.ByPlayer)
                            {
                                _sentences.Remove(entry.CaptiveId);
                            }
                            entry.Delivered = true;
                            deliveredNow++;
                            Log($"{destTown!.Name}: prisoner convoy #{convoy.Serial} delivered {(entry.IsSlave ? "slave" : "prisoner")} {entry.Name} into cage {cage.Id}");
                        }
                        else
                        {
                            if (fromMobileCage && world.Fixtures.Find(entry.MobileCageId) is { Kind: FixtureKind.Cage } mobBack
                                && FixtureRegistry.IsFree(table, mobBack))
                            {
                                world.Fixtures.Imprison(world, cc, mobBack, prisonTime: 100f);
                            }
                            anyUndelivered = true;
                        }
                    }
                    else
                    {
                        anyUndelivered = true;
                        if (entry.IsSlave)
                        {
                            if (!IsOrderedWalkToward(world, table, cslot, cage.Position, 35f))
                                world.GiveOrder(cc, TaskType.MoveCusOrdered, point: cage.Position);
                            if (!IsOrderedWalkToward(world, table, lead.Slot, cage.Position, 35f))
                                world.GiveOrder(lead.Cid, TaskType.MoveCusOrdered, point: cage.Position);
                        }
                        else
                        {
                            if (fromMobileCage && convoy.CarrierAnimalId != 0)
                            {
                                var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                                if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                                    && !IsOrderedWalkToward(world, table, aslot, cage.Position, 350f))
                                    world.GiveOrder(ac, TaskType.MoveCusOrdered, point: cage.Position);
                            }
                            if (carrierEsc.Id != 0 && !IsOrderedWalkToward(world, table, carrierEsc.Slot, cage.Position, 35f))
                                world.GiveOrder(carrierEsc.Cid, TaskType.MoveCusOrdered, point: cage.Position);
                            else if (fromMobileCage && !IsOrderedWalkToward(world, table, lead.Slot, cage.Position, 35f))
                                world.GiveOrder(lead.Cid, TaskType.MoveCusOrdered, point: cage.Position);
                        }
                    }
                }

                if (deliveredNow > 0)
                {
                    TownOf(convoy.DestTown).Tell(world.GameHours, $"Received {deliveredNow} transferred captive(s) from {originTown!.Name}");
                    _dirty = true;
                }

                if (!anyUndelivered || world.GameHours >= convoy.ExpectedArrive)
                {
                    BeginConvoyReturn(world, convoy, originTown!, standingEscorts);
                }
                break;
            }

            case PrisonerConvoyStage.Returning:
            {
                if (originTown is null)
                {
                    FinishPrisonerConvoy(world, convoy);
                    return;
                }
                var homeCentre = Centre(originTown);
                var homePoint = new Vector3(homeCentre.X, originTown.Position.Y, homeCentre.Y);
                float homeRadius = MathF.Max(originTown.Radius, 200f);
                float leadHomeDist = Vector2.Distance(new(lead.Pos.X, lead.Pos.Z), homeCentre);
                var lead2 = new Vector2(lead.Pos.X, lead.Pos.Z);

                var returningSlaves = new List<(ulong Id, CharacterId Cid, int Slot, CharacterCold Cold, Vector3 Pos)>();
                Vector3? retCombatPos = null;
                float retCombatDist = float.MaxValue;
                Vector3? retDownedPos = null;

                bool carrierDeadOnReturn = false;
                if (convoy.CarrierAnimalId != 0)
                {
                    if (!_animals.ContainsKey(convoy.CarrierAnimalId))
                    {
                        carrierDeadOnReturn = true;
                    }
                    else
                    {
                        var cac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                        if (!cac.IsNone && table.TryResolveNext(cac, out int cas)
                            && (!table.Next[cas].Alive || table.Cold(cas) is not { Medical.Dead: false }))
                        {
                            carrierDeadOnReturn = true;
                        }
                    }
                    if (carrierDeadOnReturn)
                    {
                        for (int i = 0; i < convoy.Captives.Count; i++)
                        {
                            var entry = convoy.Captives[i];
                            if (entry.Delivered || entry.IsSlave || entry.MobileCageId.Length == 0) continue;
                            var mcc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
                            if (!mcc.IsNone && table.TryResolveNext(mcc, out int mcs)
                                && table.Cold(mcs) is { IsImprisoned: true } mcold && mcold.InWhat == entry.MobileCageId)
                            {
                                world.Fixtures.Release(world, mcc, originTown.Owner, jailer: false);
                            }
                            entry.Delivered = true;
                        }
                        convoy.CarrierAnimalId = 0;
                    }
                }

                foreach (var esc in standingEscorts)
                {
                    if (esc.Cold.InCombat)
                    {
                        float d = Vector2.Distance(new(esc.Pos.X, esc.Pos.Z), lead2);
                        if (d < retCombatDist) { retCombatDist = d; retCombatPos = esc.Pos; }
                    }
                }
                for (int i = 0; i < convoy.Escorts.Count; i++)
                {
                    ulong eid = convoy.Escorts[i];
                    if (eid == lead.Id) continue;
                    var ec = world.LastingIds.Find(new LastingId(eid));
                    if (ec.IsNone || !table.TryResolveNext(ec, out int eslot) || !table.Next[eslot].Alive) continue;
                    if (table.Cold(eslot) is not { Medical.Dead: false } ecold) continue;
                    if ((ecold.Medical is { Incapacitated: true } || ecold.Medical is { Crawling: true })
                        && !ecold.IsImprisoned && ecold.CarriedBy.IsNone && ecold.SlaveState == 0)
                    {
                        var epos = table.Next[eslot].Position;
                        if (Vector2.Distance(new(epos.X, epos.Z), lead2) <= 2800f)
                            retDownedPos ??= epos;
                    }
                }
                if (convoy.CarrierAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                    if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { Medical.Dead: false } acold)
                    {
                        var apos = table.Next[aslot].Position;
                        if (acold.InCombat)
                        {
                            float cd = Vector2.Distance(new(apos.X, apos.Z), lead2);
                            if (cd <= 1500f && cd < retCombatDist) { retCombatDist = cd; retCombatPos = apos; }
                        }
                        else if (acold.Medical is { Incapacitated: true }
                            && Vector2.Distance(new(apos.X, apos.Z), lead2) <= 2800f)
                        {
                            retDownedPos ??= apos;
                        }
                    }
                }
                for (int i = 0; i < convoy.Captives.Count; i++)
                {
                    var entry = convoy.Captives[i];
                    if (entry.Delivered || !entry.IsSlave) continue;
                    var sc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
                    if (sc.IsNone || !table.TryResolveNext(sc, out int sslot) || !table.Next[sslot].Alive
                        || table.Cold(sslot) is not { Medical.Dead: false } scold)
                    {
                        entry.Delivered = true;
                        continue;
                    }
                    if (!_slaves.TryGetValue(entry.CaptiveId, out var srec) || scold.SlaveState != 1 || scold.SlaveOwner != originTown.Owner)
                    {
                        entry.Delivered = true;
                        continue;
                    }
                    if (lead.Cold.SquadId >= 0) scold.SlaveMaster = lead.Cold.SquadId;
                    var spos = table.Next[sslot].Position;
                    if (scold.InCombat)
                    {
                        float cd = Vector2.Distance(new(spos.X, spos.Z), lead2);
                        if (cd <= 1500f && cd < retCombatDist) { retCombatDist = cd; retCombatPos = spos; }
                    }
                    if (scold.IsImprisoned || !scold.CarriedBy.IsNone) continue;
                    if (scold.Medical is { Incapacitated: true })
                    {
                        if (Vector2.Distance(new(spos.X, spos.Z), lead2) <= 2800f)
                            retDownedPos ??= spos;
                        continue;
                    }
                    if (scold.Jobs.Count > 0) ClearSlaveJobs(world, sslot, scold);
                    srec.WorkSite = "";
                    returningSlaves.Add((entry.CaptiveId, sc, sslot, scold, spos));
                }

                if (retCombatPos is { } rFight)
                {
                    convoy.LastWalkTick = 0;
                    foreach (var esc in standingEscorts)
                    {
                        if (esc.Cold.InCombat || table.Next[esc.Slot].Task == (byte)CharacterTask.Treat) continue;
                        if (Vector2.Distance(new(esc.Pos.X, esc.Pos.Z), new(rFight.X, rFight.Z)) > 35f
                            && !IsOrderedWalkToward(world, table, esc.Slot, rFight, 55f))
                            world.GiveOrder(esc.Cid, TaskType.MoveCusOrdered, point: rFight);
                    }
                    return;
                }

                Vector3? retLaggardPos = retDownedPos;
                float retMaxLag = 0f;
                for (int i = 1; i < standingEscorts.Count; i++)
                {
                    var se = standingEscorts[i];
                    float elat = ConvoyLateralOrBehind(new(se.Pos.X, se.Pos.Z), lead2, homeCentre, leadHomeDist, out float ed, out float ebehind);
                    float eff = ConvoyEffectiveLag(ebehind, elat);
                    if (eff > 185f && ed > 185f && ed <= 2800f && eff > retMaxLag)
                    {
                        retMaxLag = eff;
                        retLaggardPos = se.Pos;
                    }
                }
                for (int i = 0; i < returningSlaves.Count; i++)
                {
                    var ms = returningSlaves[i];
                    float slat = ConvoyLateralOrBehind(new(ms.Pos.X, ms.Pos.Z), lead2, homeCentre, leadHomeDist, out float sd, out float behind);
                    float eff = ConvoyEffectiveLag(behind, slat);
                    if (eff > 185f && sd > 185f && sd <= 2800f && eff > retMaxLag)
                    {
                        retMaxLag = eff;
                        retLaggardPos = ms.Pos;
                    }
                }
                if (convoy.CarrierAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                    if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false })
                    {
                        var apos = table.Next[aslot].Position;
                        float alat = ConvoyLateralOrBehind(new(apos.X, apos.Z), lead2, homeCentre, leadHomeDist, out float ad, out float abehind);
                        float eff = ConvoyEffectiveLag(abehind, alat);
                        if (eff > 195f && ad > 195f && ad <= 2800f && eff > retMaxLag)
                        {
                            retMaxLag = eff;
                            retLaggardPos = apos;
                        }
                    }
                }
                if (retLaggardPos is { } rHold)
                {
                    convoy.LastWalkTick = 0;
                    foreach (var esc in standingEscorts)
                    {
                        if (esc.Cold.InCombat || table.Next[esc.Slot].Task == (byte)CharacterTask.Treat) continue;
                        if (Vector2.Distance(new(esc.Pos.X, esc.Pos.Z), new(rHold.X, rHold.Z)) > 35f
                            && !IsOrderedWalkToward(world, table, esc.Slot, rHold, 55f))
                            world.GiveOrder(esc.Cid, TaskType.MoveCusOrdered, point: rHold);
                    }
                    for (int i = 0; i < returningSlaves.Count; i++)
                    {
                        var ms = returningSlaves[i];
                        if (Vector2.Distance(new(ms.Pos.X, ms.Pos.Z), new(rHold.X, rHold.Z)) > 45f
                            && !IsOrderedWalkToward(world, table, ms.Slot, rHold, 65f))
                            world.GiveOrder(ms.Cid, TaskType.MoveCusOrdered, point: rHold);
                    }
                    if (convoy.CarrierAnimalId != 0)
                    {
                        var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                        if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                            && table.Cold(aslot) is { Medical: { Dead: false, Incapacitated: false }, InCombat: false }
                            && Vector2.Distance(new(table.Next[aslot].Position.X, table.Next[aslot].Position.Z), new(rHold.X, rHold.Z)) > 55f
                            && !IsOrderedWalkToward(world, table, aslot, rHold, 350f))
                        {
                            world.GiveOrder(ac, TaskType.MoveCusOrdered, point: rHold);
                        }
                    }
                    return;
                }

                var leadStep = (convoy.PathRetries > 0 && convoy.PathRetries % 2 == 1)
                    ? UnstuckStep(lead.Pos, homePoint, lead.Id, convoy.PathRetries)
                    : homePoint;
                bool retryDue = world.Tick - convoy.LastWalkTick >= 150;
                if (retryDue && convoy.LastWalkTick != 0 && leadHomeDist > homeRadius
                    && lead.Cold.WalkEnd is WalkEnd.Failed or WalkEnd.Finished
                    && !IsOrderedWalkToward(world, table, lead.Slot, leadStep, 85f))
                {
                    convoy.PathRetries++;
                    leadStep = (convoy.PathRetries > 0 && convoy.PathRetries % 2 == 1)
                        ? UnstuckStep(lead.Pos, homePoint, lead.Id, convoy.PathRetries)
                        : homePoint;
                }
                bool allHome = retDownedPos is null && leadHomeDist <= homeRadius;
                for (int i = 0; i < returningSlaves.Count; i++)
                {
                    var ms = returningSlaves[i];
                    if (Vector2.Distance(new(ms.Pos.X, ms.Pos.Z), homeCentre) > homeRadius + 140f)
                        allHome = false;
                    OrderConvoyFollowerStep(world, table, ms.Cid, ms.Slot, ms.Pos, lead.Pos, leadStep, homeCentre, leadHomeDist, 85f);
                }
                for (int i = 1; i < standingEscorts.Count; i++)
                {
                    var esc = standingEscorts[i];
                    float d = Vector2.Distance(new(esc.Pos.X, esc.Pos.Z), homeCentre);
                    if (d > homeRadius)
                    {
                        allHome = false;
                        if (!esc.Cold.InCombat && table.Next[esc.Slot].Task != (byte)CharacterTask.Treat)
                            OrderConvoyFollowerStep(world, table, esc.Cid, esc.Slot, esc.Pos, lead.Pos, leadStep, homeCentre, leadHomeDist, 85f);
                    }
                }
                if (convoy.CarrierAnimalId != 0)
                {
                    var ac = world.LastingIds.Find(new LastingId(convoy.CarrierAnimalId));
                    if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Next[aslot].Alive
                        && table.Cold(aslot) is { Medical.Dead: false } acold)
                    {
                        var apos = table.Next[aslot].Position;
                        float ad = Vector2.Distance(new(apos.X, apos.Z), homeCentre);
                        if (ad > homeRadius)
                        {
                            allHome = false;
                            if (acold.Medical is { Incapacitated: false } && !acold.InCombat)
                                OrderConvoyFollowerStep(world, table, ac, aslot, apos, lead.Pos, leadStep, homeCentre, leadHomeDist, 350f);
                        }
                    }
                }
                if ((leadHomeDist > homeRadius || !allHome)
                    && !lead.Cold.InCombat && table.Next[lead.Slot].Task != (byte)CharacterTask.Treat
                    && Vector2.Distance(lead2, new(leadStep.X, leadStep.Z)) > 65f
                    && !IsOrderedWalkToward(world, table, lead.Slot, leadStep, 85f))
                {
                    world.GiveOrder(lead.Cid, TaskType.MoveCusOrdered, point: leadStep);
                }
                if (retryDue || convoy.LastWalkTick == 0)
                    convoy.LastWalkTick = world.Tick;
                if (allHome || world.GameHours >= convoy.ExpectedArrive || convoy.PathRetries >= 12)
                {
                    UnloadReturningCaptivesAtOrigin(world, convoy, originTown, standingEscorts);
                    TownOf(convoy.OriginTown).Tell(world.GameHours, $"Prisoner convoy escorts returned from {destTown?.Name ?? convoy.DestTown}");
                    Log($"{originTown.Name}: prisoner convoy #{convoy.Serial} escorts returned from {destTown?.Name ?? convoy.DestTown}");
                    FinishPrisonerConvoy(world, convoy);
                }
                break;
            }
        }
    }

    void HandleConvoyEscortWipeout(World world, PrisonerConvoy convoy, PlayerTown? originTown, PlayerTown? destTown)
    {
        var table = world.Characters;
        int escaped = 0;
        for (int i = 0; i < convoy.Captives.Count; i++)
        {
            var entry = convoy.Captives[i];
            if (entry.Delivered) continue;
            var cc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
            if (cc.IsNone || !table.TryResolveNext(cc, out int cslot) || !table.Next[cslot].Alive
                || table.Cold(cslot) is not { Medical.Dead: false } ccold)
                continue;

            if (entry.IsSlave)
            {
                ClearSlaveJobs(world, cslot, ccold);
                if (ccold.CarriedBy.IsNone && !ccold.IsImprisoned)
                {
                    FixtureRegistry.TagEscaped(world, ccold);
                    RestoreReleasedSlaveAi(world, ccold);
                    _slaves.Remove(entry.CaptiveId);
                    _slaveUnwatchedSince.Remove(entry.CaptiveId);
                    escaped++;
                }
            }
            else if (entry.MobileCageId.Length > 0 && ccold.IsImprisoned && ccold.InWhat == entry.MobileCageId)
            {
                int releaseOwner = originTown?.Owner ?? destTown?.Owner ?? -1;
                if (releaseOwner >= 0) world.Fixtures.Release(world, cc, releaseOwner, jailer: false);
                escaped++;
            }
            else if (ccold.CarriedBy.IsNone && !ccold.IsImprisoned)
            {
                escaped++;
            }
        }

        string destLabel = destTown?.Name ?? convoy.DestTown;
        if (originTown is not null)
        {
            TownOf(convoy.OriginTown).Tell(world.GameHours,
                $"Prisoner convoy to {destLabel} lost its escorts on the road ({escaped} captive(s) escaped)");
            Log($"{originTown.Name}: prisoner convoy #{convoy.Serial} to {destLabel} wiped out ({escaped} escaped)");
        }
        FinishPrisonerConvoy(world, convoy);
    }

    void AbortPrisonerConvoyHome(World world, PrisonerConvoy convoy, PlayerTown? originTown,
        List<(ulong Id, CharacterId Cid, int Slot, CharacterCold Cold, Vector3 Pos)> escorts, string reason)
    {
        // When originTown still exists, keep carried prisoners hoisted, mobile-caged captives caged, and marching slaves tracked in convoy.Captives
        // so the convoy marches everyone safely back home to originTown instead of stranding captives on the road.
        foreach (var entry in convoy.Captives)
        {
            if (entry.Delivered || entry.IsSlave) continue;
            var cc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
            var carrier = escorts.FirstOrDefault(e => e.Cold.Carrying == cc);
            if (carrier.Id != 0)
            {
                if (originTown is null)
                {
                    PutCaptiveDown(world, carrier.Cid, carrier.Slot, cc);
                    entry.Delivered = true;
                }
            }
            else if (entry.MobileCageId.Length > 0 && !cc.IsNone
                && world.Characters.TryResolveNext(cc, out int mcs) && world.Characters.Cold(mcs)?.InWhat == entry.MobileCageId)
            {
                if (originTown is null)
                {
                    world.Fixtures.Release(world, cc, world.Characters.Cold(mcs)!.Faction, jailer: true);
                    entry.Delivered = true;
                }
            }
            else
            {
                entry.Delivered = true;
            }
        }
        RebuildConvoyRuntimeCaches();
        TownOf(convoy.OriginTown).Tell(world.GameHours, $"Prisoner convoy aborted: {reason}");
        if (originTown is not null) BeginConvoyReturn(world, convoy, originTown, escorts);
        else FinishPrisonerConvoy(world, convoy);
    }

    void UnloadReturningCaptivesAtOrigin(World world, PrisonerConvoy convoy, PlayerTown? originTown,
        List<(ulong Id, CharacterId Cid, int Slot, CharacterCold Cold, Vector3 Pos)> escorts)
    {
        var table = world.Characters;
        foreach (var entry in convoy.Captives)
        {
            if (entry.Delivered) continue;
            var cc = world.LastingIds.Find(new LastingId(entry.CaptiveId));
            if (cc.IsNone || !table.TryResolveNext(cc, out int cslot) || !table.Next[cslot].Alive
                || table.Cold(cslot) is not { Medical.Dead: false } ccold)
                continue;

            if (entry.IsSlave)
            {
                if (_slaves.TryGetValue(entry.CaptiveId, out var srec))
                {
                    srec.WorkSite = "";
                    if (originTown is not null && !ccold.IsImprisoned && ccold.CarriedBy.IsNone
                        && Vector2.Distance(new(table.Next[cslot].Position.X, table.Next[cslot].Position.Z), Centre(originTown)) <= MathF.Max(originTown.Radius, 200f) + 200f)
                    {
                        foreach (var homeCage in TownCages(world, originTown.Number, originTown.Owner))
                        {
                            if (!FixtureRegistry.IsFree(table, homeCage) || !CageAllowed(world, homeCage.Id)) continue;
                            ClearSlaveJobs(world, cslot, ccold);
                            if (world.Fixtures.Imprison(world, cc, homeCage, prisonTime: 100f))
                            {
                                EnsureSingleLockedSlaveShackles(world, originTown.Number, ccold);
                                srec.CageId = homeCage.Id;
                                break;
                            }
                        }
                    }
                }
                entry.Delivered = true;
                continue;
            }

            if (entry.MobileCageId.Length > 0 && ccold.IsImprisoned && ccold.InWhat == entry.MobileCageId)
            {
                var ownerFaction = originTown?.Owner ?? ccold.Faction;
                world.Fixtures.Release(world, cc, ownerFaction, jailer: true);
                if (originTown is not null)
                {
                    foreach (var homeCage in TownCages(world, originTown.Number, originTown.Owner))
                    {
                        if (!FixtureRegistry.IsFree(table, homeCage) || !CageAllowed(world, homeCage.Id)) continue;
                        if (world.Fixtures.Imprison(world, cc, homeCage, prisonTime: 100f))
                        {
                            Log($"{originTown.Name}: unloaded returning mobile-caged captive {entry.Name} into home cage {homeCage.Id}");
                            break;
                        }
                    }
                }
                entry.Delivered = true;
                continue;
            }

            var carrier = escorts.FirstOrDefault(e => e.Cold.Carrying == cc);
            if (carrier.Id != 0)
            {
                bool cagedHome = false;
                if (originTown is not null
                    && Vector2.Distance(new(carrier.Pos.X, carrier.Pos.Z), Centre(originTown)) <= MathF.Max(originTown.Radius, 200f) + 200f)
                {
                    foreach (var homeCage in TownCages(world, originTown.Number, originTown.Owner))
                    {
                        if (!FixtureRegistry.IsFree(table, homeCage) || !CageAllowed(world, homeCage.Id)) continue;
                        _carry?.LetGo(world, carrier.Slot);
                        if (world.Fixtures.Imprison(world, cc, homeCage, prisonTime: 100f))
                        {
                            Log($"{originTown.Name}: re-caged returning shoulder-carried captive {entry.Name} into home cage {homeCage.Id}");
                            cagedHome = true;
                        }
                        break;
                    }
                }
                if (!cagedHome && carrier.Cold.Carrying == cc)
                    PutCaptiveDown(world, carrier.Cid, carrier.Slot, cc);
                entry.Delivered = true;
            }
        }
    }

    void BeginConvoyReturn(World world, PrisonerConvoy convoy, PlayerTown originTown,
        List<(ulong Id, CharacterId Cid, int Slot, CharacterCold Cold, Vector3 Pos)> escorts)
    {
        var homeCentre = Centre(originTown);
        float dist = escorts.Count > 0 ? Vector2.Distance(new(escorts[0].Pos.X, escorts[0].Pos.Z), homeCentre) : 0f;
        convoy.Stage = PrisonerConvoyStage.Returning;
        convoy.ExpectedArrive = world.GameHours + Math.Clamp(dist / 50.0, 36.0, 144.0);
        convoy.LastWalkTick = 0;
        convoy.PathRetries = 0;
        _dirty = true;
    }

    void FinishPrisonerConvoy(World world, PrisonerConvoy convoy)
    {
        _prisonerConvoys.Remove(convoy.Serial);
        RebuildConvoyRuntimeCaches();
        SyncConvoySpeedCaps(world);
        if (FindTown(world, convoy.OriginTown) is { } ot && TaggedSquad(world, ConvoyRoadTagOf(convoy)) is { Members.Count: > 0 } csq)
            SendRoadHome(world, ot, convoy.OriginTown, $"Prisoner convoy {convoy.Serial}", csq);
        _dirty = true;
    }

    #endregion

    #region Prisoner convoy persistence & hash

    void WritePrisonerConvoys(BinaryWriter w)
    {
        w.Write(_prisonerTransfers.Count);
        foreach (var (lid, q) in _prisonerTransfers)
        {
            w.Write(lid);
            w.Write(q.OriginTown);
            w.Write(q.DestTown);
            w.Write(q.IsSlave);
            w.Write(q.Name);
        }
        w.Write(_prisonerConvoys.Count);
        foreach (var convoy in _prisonerConvoys.Values)
        {
            w.Write(convoy.Serial);
            w.Write(convoy.OriginTown);
            w.Write(convoy.DestTown);
            w.Write((byte)convoy.Stage);
            w.Write(convoy.StartedAt);
            w.Write(convoy.ExpectedArrive);
            w.Write(convoy.Escorts.Count);
            foreach (ulong eid in convoy.Escorts) w.Write(eid);
            w.Write(convoy.Captives.Count);
            foreach (var cap in convoy.Captives)
            {
                w.Write(cap.CaptiveId);
                w.Write(cap.IsSlave);
                w.Write(cap.Name);
                w.Write(cap.DestCageId);
                w.Write(cap.CarrierEscortId);
                w.Write(cap.Delivered);
                w.Write(cap.MobileCageId);
            }
            w.Write(convoy.CarrierAnimalId);
        }
    }

    void ReadPrisonerConvoys(BinaryReader r, int version)
    {
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong lid = r.ReadUInt64();
            _prisonerTransfers[lid] = new QueuedCaptiveTransfer
            {
                OriginTown = r.ReadString(),
                DestTown = r.ReadString(),
                IsSlave = r.ReadBoolean(),
                Name = r.ReadString(),
            };
        }
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var convoy = new PrisonerConvoy
            {
                Serial = r.ReadInt32(),
                OriginTown = r.ReadString(),
                DestTown = r.ReadString(),
                Stage = (PrisonerConvoyStage)r.ReadByte(),
                StartedAt = r.ReadDouble(),
                ExpectedArrive = r.ReadDouble(),
            };
            for (int e = r.ReadInt32(); e > 0; e--) convoy.Escorts.Add(r.ReadUInt64());
            for (int c = r.ReadInt32(); c > 0; c--)
            {
                var entry = new PrisonerConvoyEntry
                {
                    CaptiveId = r.ReadUInt64(),
                    IsSlave = r.ReadBoolean(),
                    Name = r.ReadString(),
                    DestCageId = r.ReadString(),
                    CarrierEscortId = r.ReadUInt64(),
                    Delivered = r.ReadBoolean(),
                };
                if (version >= 46) entry.MobileCageId = r.ReadString();
                convoy.Captives.Add(entry);
            }
            if (version >= 46) convoy.CarrierAnimalId = r.ReadUInt64();
            _prisonerConvoys[convoy.Serial] = convoy;
        }
        RebuildConvoyRuntimeCaches();
    }

    void HashPrisonerConvoys(ref StateHasher h)
    {
        h.Add(_prisonerTransfers.Count + 4200);
        foreach (var (lid, q) in _prisonerTransfers)
        {
            h.Add(lid);
            h.Add(Rng.StableHash(q.OriginTown));
            h.Add(Rng.StableHash(q.DestTown));
            h.Add(q.IsSlave ? 1 : 0);
        }
        h.Add(_prisonerConvoys.Count + 4250);
        foreach (var convoy in _prisonerConvoys.Values)
        {
            h.Add(convoy.Serial);
            h.Add(Rng.StableHash(convoy.OriginTown));
            h.Add(Rng.StableHash(convoy.DestTown));
            h.Add((int)convoy.Stage);
            h.Add((long)(convoy.StartedAt * 100));
            h.Add((long)(convoy.ExpectedArrive * 100));
            h.Add(convoy.Escorts.Count);
            foreach (ulong eid in convoy.Escorts) h.Add(eid);
            h.Add(convoy.Captives.Count);
            h.Add(convoy.CarrierAnimalId);
            foreach (var cap in convoy.Captives)
            {
                h.Add(cap.CaptiveId);
                h.Add(cap.IsSlave ? 1 : 0);
                h.Add(Rng.StableHash(cap.DestCageId));
                h.Add(cap.CarrierEscortId);
                h.Add(Rng.StableHash(cap.MobileCageId));
                h.Add(cap.Delivered ? 1 : 0);
            }
        }
    }

    #endregion
}
