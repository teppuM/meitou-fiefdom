using System.IO;
using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Custom jobs state

    /// <summary>
    /// Building records whose machine functionality is a chair seat (chair, stool, bench, sitting pillow; excludes thrones). Filled once at mod startup.
    /// </summary>
    public static IReadOnlySet<string> SeatRecords { get; set; } = new HashSet<string>();

    /// <summary>
    /// Building records whose machine functionality is a mounted turret. Filled once at mod startup.
    /// </summary>
    public static IReadOnlySet<string> TurretRecords { get; set; } = new HashSet<string>();

    /// <summary>
    /// Fiefdom's claimed job row for the explicit <see cref="CustomDutyKind.Rest"/> custom job duty (sitting on a free chair in town). Permanent: never renumber.
    /// </summary>
    public const int RestRow = 7326;

    /// <summary>
    /// Fiefdom's claimed low-priority goal row for idle townspeople resting on a chair or strolling around town when no job has work. Permanent: never renumber.
    /// </summary>
    public const int IdleRestRow = 7327;

    /// <summary>
    /// Fiefdom's claimed row for workers walking to town stock to store unneeded inventory clutter so their packs stay clear for work. Permanent: never renumber.
    /// </summary>
    public const int UnloadRow = 7328;

    /// <summary>
    /// Work-line, title, and uniform key prefix for player-defined custom jobs.
    /// </summary>
    public const string CustomJobLine = "customjob|";

    /// <summary>
    /// Player-defined custom jobs by stable job ID (e.g. "cj1"), persisted in save format 32.
    /// </summary>
    readonly SortedDictionary<string, CustomJobDef> _customJobs = new(StringComparer.Ordinal);

    /// <summary>
    /// Residents assigned to a custom job: resident lasting ID -&gt; custom job ID.
    /// </summary>
    readonly SortedDictionary<ulong, string> _customJobHolders = [];

    /// <summary>
    /// Scratch lists for custom job stepping and pruning without tick-path allocations.
    /// </summary>
    readonly List<int> _customDutyPruneScratch = [];
    readonly List<ulong> _customStaleScratch = [];
    readonly HashSet<ulong> _customOnShift = [];
    readonly Dictionary<string, List<Meitou.Simulation.Locks.Fixture>> _customBedCache = new(StringComparer.Ordinal);
    readonly Dictionary<string, bool> _customFightCache = new(StringComparer.Ordinal);

    #endregion

    #region Custom job queries

    /// <summary>
    /// The custom job definition held by resident <paramref name="id"/>, or null.
    /// </summary>
    CustomJobDef? CustomJobOf(ulong id)
        => _customJobHolders.TryGetValue(id, out var jobId) && _customJobs.TryGetValue(jobId, out var def) ? def : null;

    /// <summary>
    /// Whether resident <paramref name="id"/> holds a Guard-class custom job.
    /// </summary>
    bool IsGuardClassCustomHolder(ulong id) => CustomJobOf(id) is { EffectiveGuardClass: true };

    /// <summary>
    /// Whether resident <paramref name="id"/> is a guard or holds a Guard-class custom job.
    /// </summary>
    bool IsGuardOrCustomGuard(ulong id) => IsGuard(id) || IsGuardClassCustomHolder(id);

    bool _stateJobUniformExists(string townKey, string uniformKey) =>
        _towns.TryGetValue(townKey, out var st) && st.JobUniforms.TryGetValue(uniformKey, out var u) && u.Count > 0;

    /// <summary>
    /// Whether resident <paramref name="id"/> holds a custom job containing <paramref name="kind"/> (and optional <paramref name="site"/>).
    /// </summary>
    bool HasCustomDuty(ulong id, CustomDutyKind kind, string? site = null)
    {
        if (CustomJobOf(id) is not { } def) return false;
        foreach (var d in def.Duties)
            if (d.Kind == kind && (site is null || d.Site == site)) return true;
        return false;
    }

    /// <summary>
    /// Whether resident <paramref name="id"/> holds a custom job containing <paramref name="kind"/> and is currently on shift and paid.
    /// </summary>
    bool CustomDutyActive(World world, ulong id, CustomDutyKind kind, string? site = null)
    {
        if (CustomJobOf(id) is not { } def) return false;
        if (!HasCustomDuty(id, kind, site)) return false;
        if (StoppedUnpaid(id, PayOf(id).Unpaid)) return false;
        return OnShiftFor(world, id, CustomJobShiftOf(def, id), world.GameHours, healthyAndFed: true);
    }

    /// <summary>
    /// The shift for custom job holder <paramref name="id"/> under <paramref name="def"/>'s configured line hours.
    /// </summary>
    Shift CustomJobShiftOf(CustomJobDef def, ulong id)
    {
        var hours = HoursOf(def.Town, CustomJobLine + def.Id);
        if (hours == Hours.Day) return Shift.Day;
        if (hours == Hours.Night) return Shift.Night;
        if (hours != Hours.TwoShifts) return Shift.Always;
        int idx = 0;
        foreach (var (rid, jid) in _customJobHolders)
        {
            if (jid != def.Id) continue;
            if (rid == id) return idx % 2 == 0 ? Shift.Day : Shift.Night;
            idx++;
        }
        return Shift.Day;
    }

    /// <summary>
    /// Automatic fair daily wage for a custom job (never player-editable): Guard wage if Guard-class, else worker wage per shift worked
    /// (taking the highest wage if the job includes a mod-offered custom job kind).
    /// </summary>
    long CustomJobDailyWage(CustomJobDef def)
    {
        if (def.EffectiveGuardClass)
            return GuardDailyWageOf(def.Town);
        int defaultShift = WorkerShiftWageOf(def.Town);
        var hours = HoursOf(def.Town, CustomJobLine + def.Id);
        int shifts = hours is Hours.Day or Hours.Night or Hours.TwoShifts ? 1 : 2;
        return (long)defaultShift * shifts;
    }

    /// <summary>
    /// Automatic fair per-shift wage for a non-guard custom job.
    /// </summary>
    long CustomJobShiftWage(CustomJobDef def) => WorkerShiftWageOf(def.Town);

    /// <summary>
    /// Number of residents currently assigned to custom job <paramref name="jobId"/>.
    /// </summary>
    int CustomJobHolderCount(string jobId)
    {
        int n = 0;
        foreach (var jid in _customJobHolders.Values)
            if (jid == jobId) n++;
        return n;
    }

    /// <summary>
    /// Deterministically ensures every living humanoid belonging to a human faction with a managed Fiefdom town has a stable <see cref="LastingId"/>
    /// (once per game second in the serial step, never from <c>BuildView</c>) so Bodyguard custom-duty options stay strictly read-only and
    /// multiplayer-deterministic.
    /// </summary>
    void EnsureBodyguardTargetLastingIds(World world)
    {
        if (world.Tick % 60 != 0 || _towns.Count == 0) return;
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { LastingId.IsNone: true, Medical.Dead: false, IsImprisoned: false, SlaveState: 0 } cold)
                continue;
            if (!IsHumanFaction(world, cold.Faction) || SquadRegistry.IsAnimal(cold)) continue;
            world.LastingIds.GetOrGive(table.IdOf(s));
        }
    }

    /// <summary>
    /// Resolves the living faction ally targeted by a <see cref="CustomDutyKind.Bodyguard"/> duty (<paramref name="site"/> stores the target's
    /// stable lasting ID). Returns false when the target is missing, dead, belongs to another faction, or is <paramref name="selfLastingId"/>.
    /// </summary>
    bool TryResolveBodyguardTarget(World world, string site, int ownerFaction, ulong selfLastingId,
        out CharacterId targetChar, out int targetSlot, out CharacterCold? targetCold)
    {
        targetChar = CharacterId.None;
        targetSlot = -1;
        targetCold = null;
        if (!ulong.TryParse(site, out ulong targetLid) || targetLid == 0 || targetLid == selfLastingId) return false;
        var c = world.LastingIds.Find(new LastingId(targetLid));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || !world.Characters.Next[slot].Alive) return false;
        if (world.Characters.Cold(slot) is not { Medical.Dead: false } cold || cold.Faction != ownerFaction) return false;
        targetChar = c;
        targetSlot = slot;
        targetCold = cold;
        return true;
    }

    /// <summary>
    /// Whether resident <paramref name="id"/> currently has an active <see cref="CustomDutyKind.Bodyguard"/> duty with a living protectee, and
    /// whether that protectee is currently outside the resident's home town.
    /// </summary>
    bool HasActiveBodyguardDuty(World world, ulong id, out bool protecteeOutsideTown)
    {
        protecteeOutsideTown = false;
        if (CustomJobOf(id) is not { } def || !_residents.TryGetValue(id, out var res)) return false;
        if (StoppedUnpaid(id, PayOf(id).Unpaid)) return false;
        if (!OnShiftFor(world, id, CustomJobShiftOf(def, id), world.GameHours, healthyAndFed: true)) return false;
        if (FindTown(world, res.Town) is not { } town) return false;

        foreach (var d in def.Duties)
        {
            if (d.Kind != CustomDutyKind.Bodyguard) continue;
            if (!TryResolveBodyguardTarget(world, d.Site, town.Owner, id, out _, out int tSlot, out _)) continue;
            protecteeOutsideTown = !InTown(world, world.Characters.Next[tSlot].Position, town);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Tops up an organic bodyguard inside their home town with up to 2 spare edible meals from Town Stock so escorting a protectee outside town
    /// does not leave them starving on the road.
    /// </summary>
    void TopUpBodyguardRoadRations(World world, PlayerTown town, CharacterCold cold, Inventory inv)
    {
        if (IsRobot(cold)) return;
        int carried = CountEdibleFoodUnitsAnywhere(cold, inv);
        if (carried >= 2) return;

        var needs = MachineNeeds(world, town.Number);
        var boxes = TownStock(world, town.Number).ToList();
        if (boxes.Count == 0) return;

        Dictionary<string, int>? totals = null;
        if (needs.Count > 0)
        {
            totals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (_, st) in boxes)
                foreach (var it in st.Items)
                    if (IsEdibleFoodFor(cold, it))
                        totals[it.Record] = totals.GetValueOrDefault(it.Record) + it.Quantity;
        }

        int taken = 0;
        foreach (var (_, stock) in boxes)
        {
            if (carried + taken >= 2) break;
            var meals = stock.Items
                .Where(i => IsEdibleFoodFor(cold, i))
                .OrderByDescending(i => i.Charges)
                .ThenByDescending(i => i.MaxCharges)
                .ToList();
            foreach (var meal in meals)
            {
                if (carried + taken >= 2) break;
                int want = 2 - (carried + taken);
                if (needs.TryGetValue(meal.Record, out int need) && totals is not null)
                {
                    int avail = totals.GetValueOrDefault(meal.Record) - need;
                    if (avail <= 0) continue;
                    want = Math.Min(want, avail);
                }
                if (!HasRoomForItem(inv, meal)) continue;
                int moved = MoveIntoCarrier(stock, meal, want, inv);
                if (moved > 0)
                {
                    taken += moved;
                    if (totals is not null) totals[meal.Record] = Math.Max(0, totals.GetValueOrDefault(meal.Record) - moved);
                }
            }
        }
        if (taken > 0)
        {
            world.Machines.Touch();
            Log($"{town.Name}: bodyguard {cold.Name} packed {taken} road meal(s) from town stock");
        }
    }

    /// <summary>
    /// Human-readable label for a custom duty in <paramref name="world"/>. When <paramref name="ownerFaction"/> is non-negative,
    /// <see cref="CustomDutyKind.Bodyguard"/> targets are strictly scoped to that faction to prevent cross-clan leakage in Free Clans.
    /// </summary>
    string DutyLabel(World world, CustomDuty d, int ownerFaction = -1)
    {
        if (d.NeedsCharacter)
        {
            if (ulong.TryParse(d.Site, out ulong targetLid) && targetLid != 0)
            {
                var tc = world.LastingIds.Find(new LastingId(targetLid));
                if (!tc.IsNone && world.Characters.TryResolveNext(tc, out int ts) && world.Characters.Cold(ts) is { } tcold
                    && (ownerFaction < 0 || tcold.Faction == ownerFaction))
                {
                    bool alive = world.Characters.Next[ts].Alive && tcold.Medical is not { Dead: true };
                    string name = WindowDisplayName(targetLid, tcold.Name);
                    return alive ? $"Bodyguard: {name}" : $"Bodyguard: {name} (dead)";
                }
                if (_residents.TryGetValue(targetLid, out var tr)
                    && (ownerFaction < 0 || (FindTown(world, tr.Town) is { } trTown && trTown.Owner == ownerFaction)))
                    return $"Bodyguard: {WindowDisplayName(targetLid, tr.Name)} (away)";
            }
            return "Bodyguard: (missing target)";
        }
        if (!d.NeedsSite) return CustomDuty.TownWideLabel(d.Kind);
        string siteName = FindSiteOrShell(world, d.Site) is { } s
            ? (ProductionSystem.IsTownWork(d.Site) ? FiefdomText.T($"{EngineHooks.SiteDisplayName(s)} (public)") : EngineHooks.SiteDisplayName(s))
            : ProductionSystem.IsNatural(d.Site) && ProductionSystem.NaturalRecord(d.Site) is { } rec
                ? (_data.Db.Find(rec)?.Name ?? "Resource")
                : "missing building";
        if (d.Kind == CustomDutyKind.HaulStorage
            && world.Machines.Find(d.Site) is { } m && (IsFillableWorkstation(m) || (m.Data.IsAutomatic && m.Data.IsProducer)))
            return $"Fill: {siteName}";
        return d.Kind switch
        {
            CustomDutyKind.OperateMachine when world.Machines.Find(d.Site) is { Data.Function: MachineData.MineFunction or MachineData.NaturalMineFunction, Yield: > 0f } mm
                => $"Operate: {siteName} ({MathF.Round(mm.Yield * 100f):0}%)",
            CustomDutyKind.OperateMachine => $"Operate: {siteName}",
            CustomDutyKind.ManTurret => $"Turret: {siteName}",
            CustomDutyKind.GuardGate => $"Guard gate: {siteName}",
            CustomDutyKind.StandPost => $"Post: {siteName}",
            CustomDutyKind.HaulStorage => $"Haul: {siteName}",
            CustomDutyKind.ModOffer => $"{siteName}: {CaptionOf(d.Offer)}",
            _ => siteName,
        };
    }

    #endregion

    #region Custom job commands

    bool ApplyCustomJobCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case CreateCustomJob c:
                ApplyCreateCustomJob(world, c);
                return true;
            case RenameCustomJob r:
                ApplyRenameCustomJob(world, r);
                return true;
            case SetCustomJobCapacity cap:
                ApplySetCustomJobCapacity(world, cap);
                return true;
            case SetCustomJobGuardClass gc:
                ApplySetCustomJobGuardClass(world, gc);
                return true;
            case SetCustomJobStewardFills sf:
                ApplySetCustomJobStewardFills(world, sf);
                return true;
            case AddCustomJobDuty ad:
                ApplyAddCustomJobDuty(world, ad);
                return true;
            case RemoveCustomJobDuty rd:
                ApplyRemoveCustomJobDuty(world, rd);
                return true;
            case MoveCustomJobDuty md:
                ApplyMoveCustomJobDuty(world, md);
                return true;
            case DeleteCustomJob del:
                ApplyDeleteCustomJob(world, del);
                return true;
            case AddCustomJobWorker aw:
                ApplyAddCustomJobWorker(world, aw);
                return true;
            case RemoveCustomJobWorker rw:
                ApplyRemoveCustomJobWorker(world, rw);
                return true;
            default:
                return false;
        }
    }

    void ApplyCreateCustomJob(World world, CreateCustomJob cmd)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;

        string id = $"cj{++_serial}";
        string name = string.IsNullOrWhiteSpace(cmd.Name) ? $"Custom job {_customJobs.Count + 1}" : cmd.Name.Trim();
        var def = new CustomJobDef { Id = id, Town = key, Name = name };
        PopulateBaselineDuties(world, town, def, cmd.BaselineKey);
        if (IsCityProperty(town))
        {
            def.GuardClass = false;
            def.Duties.RemoveAll(d => !IsAllowedCityCustomDuty(d.Kind));
        }

        _customJobs[id] = def;
        _dirty = true;
        TownOf(key).Tell(world.GameHours, $"Created custom job: {def.Name}");
        Log($"{town.Name}: created custom job {def.Id} ({def.Name}) with {def.Duties.Count} duties (baseline '{cmd.BaselineKey}')");
    }

    void PopulateBaselineDuties(World world, PlayerTown town, CustomJobDef def, string baselineKey)
    {
        if (string.IsNullOrEmpty(baselineKey)) return;

        if (TryGetBaselineDuties(baselineKey, out var sharedDuties, out bool guardClass, out int capacity))
        {
            def.GuardClass = guardClass;
            if (capacity > 0) def.Capacity = capacity;
            for (int i = 0; i < sharedDuties.Length; i++)
                def.Duties.Add(new CustomDuty(sharedDuties[i]));
            return;
        }

        if (baselineKey.StartsWith("gate:", StringComparison.Ordinal))
        {
            string gateSite = baselineKey[5..];
            if (world.Buildings.Find(gateSite) is { Complete: true, Destroyed: false })
            {
                def.GuardClass = true;
                def.Capacity = GuardsPerGate;
                def.Duties.Add(new CustomDuty(CustomDutyKind.GuardGate, gateSite));
                def.Duties.Add(new CustomDuty(CustomDutyKind.FirstAid));
            }
            return;
        }

        if (baselineKey.StartsWith("post:", StringComparison.Ordinal))
        {
            string postSite = baselineKey[5..];
            foreach (var p in PostsOf(world, town.Number))
            {
                if (p.Site.Id != postSite) continue;
                if (p.Kind == PostKind.Machine) def.Duties.Add(new CustomDuty(CustomDutyKind.OperateMachine, postSite));
                else if (p.Kind == PostKind.Turret) def.Duties.Add(new CustomDuty(CustomDutyKind.ManTurret, postSite));
                else if (p.Kind == PostKind.Furnace) def.Duties.Add(new CustomDuty(CustomDutyKind.Incinerate));
                else if (p.Kind == PostKind.Cosmetic) def.Duties.Add(new CustomDuty(CustomDutyKind.StandPost, postSite));
                else if (p.Kind == PostKind.Offer) def.Duties.Add(new CustomDuty(CustomDutyKind.ModOffer, postSite, p.Offer));
                return;
            }
            return;
        }

        if (baselineKey.StartsWith("copy:", StringComparison.Ordinal)
            && _customJobs.TryGetValue(baselineKey[5..], out var src))
        {
            bool sameOwner = src.Town == def.Town || (FindTown(world, src.Town) is { } srcTown && srcTown.Owner == town.Owner);
            def.Capacity = src.Capacity;
            def.GuardClass = src.GuardClass;
            def.StewardFills = src.StewardFills;
            foreach (var d in src.Duties)
            {
                // Keep town-wide duties always; keep building duties only within the same town and character duties only within the same faction.
                if (d.NeedsCharacter)
                {
                    if (sameOwner) def.Duties.Add(d);
                }
                else if (!d.NeedsSite || src.Town == def.Town)
                {
                    def.Duties.Add(d);
                }
            }
            if (_titles.TryGetValue(CustomJobLine + src.Id, out var srcTitle) && !srcTitle.IsEmpty)
                _titles[CustomJobLine + def.Id] = srcTitle;
        }
    }

    void ApplyRenameCustomJob(World world, RenameCustomJob cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        string trimmed = cmd.Name.Trim();
        if (trimmed.Length == 0 || trimmed == def.Name) return;
        def.Name = trimmed.Length > 36 ? trimmed[..36] : trimmed;
        _dirty = true;
        Log($"custom job {def.Id}: renamed to {def.Name}");
    }

    void ApplySetCustomJobCapacity(World world, SetCustomJobCapacity cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        def.Capacity = Math.Max(0, cmd.Capacity);
        _dirty = true;
        Log($"custom job {def.Id} ({def.Name}): capacity set to {(def.Capacity == 0 ? "unlimited" : def.Capacity)}");
    }

    void ApplySetCustomJobGuardClass(World world, SetCustomJobGuardClass cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        if (FindTown(world, def.Town) is { } dt && IsCityProperty(dt) && cmd.GuardClass) return;
        bool wasGuard = def.EffectiveGuardClass;
        def.GuardClass = cmd.GuardClass;
        bool nowGuard = def.EffectiveGuardClass;
        _dirty = true;
        if (wasGuard != nowGuard) SyncCustomJobGuardSquads(world, def, nowGuard);
        Log($"custom job {def.Id} ({def.Name}): GuardClass={def.GuardClass} (effective={nowGuard})");
    }

    void ApplySetCustomJobStewardFills(World world, SetCustomJobStewardFills cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        def.StewardFills = cmd.StewardFills;
        _dirty = true;
    }

    bool IsOwnFactionBodyguardTarget(World world, string site, int ownerFaction)
    {
        if (!ulong.TryParse(site, out ulong targetLid) || targetLid == 0) return false;
        var tc = world.LastingIds.Find(new LastingId(targetLid));
        if (!tc.IsNone && world.Characters.TryResolveNext(tc, out int ts)
            && world.Characters.Next[ts].Alive
            && world.Characters.Cold(ts) is { Medical.Dead: false } tcold
            && !SquadRegistry.IsAnimal(tcold))
            return tcold.Faction == ownerFaction;
        if (_residents.TryGetValue(targetLid, out var tr) && FindTown(world, tr.Town) is { } trTown)
            return trTown.Owner == ownerFaction;
        return false;
    }

    void ApplyAddCustomJobDuty(World world, AddCustomJobDuty cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        var dt = FindTown(world, def.Town);
        if (dt is not null && IsCityProperty(dt) && !IsAllowedCityCustomDuty(cmd.Kind)) return;
        string site = cmd.Site ?? "";
        if (cmd.Kind == CustomDutyKind.Bodyguard && (dt is null || !IsOwnFactionBodyguardTarget(world, site, dt.Owner))) return;
        var duty = new CustomDuty(cmd.Kind, site, cmd.Offer);
        if (def.Duties.Contains(duty)) return;

        bool wasGuard = def.EffectiveGuardClass;
        def.Duties.Add(duty);
        bool nowGuard = def.EffectiveGuardClass;
        _dirty = true;
        if (wasGuard != nowGuard) SyncCustomJobGuardSquads(world, def, nowGuard);
        Log($"custom job {def.Id} ({def.Name}): added duty {DutyLabel(world, duty, dt?.Owner ?? -1)}");
    }

    void ApplyRemoveCustomJobDuty(World world, RemoveCustomJobDuty cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        if (cmd.Index < 0 || cmd.Index >= def.Duties.Count) return;

        bool wasGuard = def.EffectiveGuardClass;
        var removed = def.Duties[cmd.Index];
        def.Duties.RemoveAt(cmd.Index);
        CleanupRemovedDuty(world, def, removed);
        bool nowGuard = def.EffectiveGuardClass;
        _dirty = true;
        if (wasGuard != nowGuard) SyncCustomJobGuardSquads(world, def, nowGuard);
        int ownerFaction = FindTown(world, def.Town)?.Owner ?? -1;
        Log($"custom job {def.Id} ({def.Name}): removed duty {DutyLabel(world, removed, ownerFaction)}");
    }

    void CleanupRemovedDuty(World world, CustomJobDef def, CustomDuty removed)
    {
        if (removed.Kind == CustomDutyKind.Bodyguard)
        {
            var table = world.Characters;
            var remJob = new GivenJob(TaskType.Bodyguard, removed.Site);
            foreach (var (rid, jid) in _customJobHolders)
            {
                if (jid != def.Id) continue;
                var c = world.LastingIds.Find(new LastingId(rid));
                if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } bcold)
                {
                    TakeGiven(world, c, bcold, remJob);
                    if (_given.TryGetValue(rid, out var g)) g.Remove(remJob);
                }
            }
        }
        if (removed.Kind == CustomDutyKind.GuardGate)
        {
            var table = world.Characters;
            foreach (var (rid, jid) in _customJobHolders)
            {
                if (jid != def.Id) continue;
                _gatePostActive.Remove(rid);
                _gateRetry.Remove(rid);
                var c = world.LastingIds.Find(new LastingId(rid));
                if (!c.IsNone && table.TryResolveNext(c, out int slot)
                    && table.Cold(slot) is { Running.Row: (TaskType)GateGuardRow })
                    TaskStart.End(world, slot, TaskEnd.Stopped);
            }
        }
        if (def.Duties.Any(d => d.Kind == removed.Kind)) return;
        // Meals and Tidy share the porter's row: it goes only once neither is left.
        if (removed.Kind is CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems
            && def.Duties.Any(d => d.Kind is CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems)) return;
        foreach (var (rid, jid) in _customJobHolders)
            if (jid == def.Id) EndDutyFor(world, rid, removed.Kind);
    }

    /// <summary>
    /// The custom duties Fiefdom's own systems run with a row of their own or a round in progress, ended by <see cref="EndDutyFor"/>.
    /// </summary>
    static readonly CustomDutyKind[] s_rowDuties =
    [
        CustomDutyKind.BeastHandler, CustomDutyKind.DeliverMeals, CustomDutyKind.Butcher, CustomDutyKind.Incinerate, CustomDutyKind.Jailor, CustomDutyKind.GuardGate,
        CustomDutyKind.StewardDuties, CustomDutyKind.StandPost,
    ];

    /// <summary>
    /// The one way a custom job holder stops one duty Fiefdom's own systems run (<see cref="s_rowDuties"/>): its round ends and its row comes off
    /// their list. Used when the duty leaves the job and, for every such duty, when the holder leaves the job; never drop these rows piecemeal.
    /// </summary>
    void EndDutyFor(World world, ulong rid, CustomDutyKind kind)
    {
        var table = world.Characters;
        var c = world.LastingIds.Find(new LastingId(rid));
        int slot = -1;
        var cold = !c.IsNone && table.TryResolveNext(c, out slot) ? table.Cold(slot) : null;
        switch (kind)
        {
            case CustomDutyKind.BeastHandler:
                if (cold is not null && _handlerRounds.ContainsKey(rid)) EndHandlerRound(world, rid, slot, cold);
                _handlerRounds.Remove(rid);
                if (cold is not null) DropRow(world, slot, cold, BeastHandlerRow);
                break;
            case CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems:
                _rounds.Remove(rid);
                if (cold is not null) DropRunnerJob(world, c, slot, cold);
                break;
            case CustomDutyKind.Butcher:
                CancelButcherRound(world, rid, slot, cold, dropRow: true);
                break;
            case CustomDutyKind.Incinerate:
                CancelIncinerateRound(world, rid, slot, cold, dropRow: true);
                break;
            case CustomDutyKind.Jailor:
                if (_jailorRounds.TryGetValue(rid, out var jr))
                    DropJailorCaptiveIfCarried(world, c, slot, cold, jr);
                _jailorRounds.Remove(rid);
                if (cold is not null) DropRow(world, slot, cold, JailorRow);
                break;
            case CustomDutyKind.GuardGate:
                _gatePostActive.Remove(rid);
                _gateRetry.Remove(rid);
                if (cold is not null) DropGateGuardJob(world, slot, cold);
                break;
            case CustomDutyKind.StewardDuties:
                _stewardDuty.Remove(rid);
                if (cold is not null) DropStewardJob(world, slot, cold);
                break;
            case CustomDutyKind.StandPost:
                _cosmeticWalking.Remove(rid);
                break;
        }
    }

    void ApplyMoveCustomJobDuty(World world, MoveCustomJobDuty cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        int next = cmd.Index + cmd.Delta;
        if (cmd.Index < 0 || cmd.Index >= def.Duties.Count || next < 0 || next >= def.Duties.Count) return;
        (def.Duties[cmd.Index], def.Duties[next]) = (def.Duties[next], def.Duties[cmd.Index]);
        _dirty = true;
    }

    void ApplyDeleteCustomJob(World world, DeleteCustomJob cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;

        var holders = new List<ulong>();
        foreach (var (rid, jid) in _customJobHolders)
            if (jid == cmd.JobId) holders.Add(rid);
        foreach (ulong rid in holders)
            StopCustomJob(world, rid);

        _customJobs.Remove(cmd.JobId);
        _lineHours.Remove(def.Town + "#" + CustomJobLine + def.Id);
        _linePlaces.Remove(def.Town + "#" + CustomJobLine + def.Id);
        if (_towns.TryGetValue(def.Town, out var state))
        {
            state.JobUniforms.Remove(CustomJobLine + def.Id);
            state.HiddenLines.Remove(CustomJobLine + def.Id);
        }
        _lineSexRules.Remove(def.Town + "#" + CustomJobLine + def.Id);
        _titles.Remove(CustomJobLine + def.Id);
        RebuildTitles(world);
        _dirty = true;
        TownOf(def.Town).Tell(world.GameHours, $"Deleted custom job: {def.Name}");
        Log($"custom job {def.Id} ({def.Name}): deleted ({holders.Count} worker(s) returned to idle)");
    }

    void ApplyAddCustomJobWorker(World world, AddCustomJobWorker cmd)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (!_customJobs.TryGetValue(cmd.JobId, out var def) || def.Town != key) return;
        if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) return;

        string lineKey = CustomJobLine + def.Id;
        ulong id = cmd.Character.IsNone ? FirstEligibleIdle(world, key, lineKey) : ResidentLasting(world, cmd.Character);
        if (id == 0 || !_residents.TryGetValue(id, out var res) || res.Town != key
            || (_customJobHolders.TryGetValue(id, out var curJob) && curJob == def.Id)
            || (cmd.Character.IsNone && IsGuard(id))
            || !EligibleForLine(world, key, lineKey, id)) return;

        if (RefusesJobForLowWage(world, key, id, def.EffectiveGuardClass, isMerchant: false, automatic: false, out string? addWhy))
        {
            if (addWhy is not null) PostFactionMessage(world, town.Owner, addWhy);
            return;
        }

        if (IsGuard(id))
        {
            if (def.EffectiveGuardClass)
            {
                if (!CanLeaveOrEvict(world, id)) return;
                var gc = world.LastingIds.Find(new LastingId(id));
                if (!gc.IsNone && world.Characters.TryResolveNext(gc, out int gs) && world.Characters.Cold(gs) is { } gcold
                    && (_stateJobUniformExists(key, lineKey) || (IsGateGuard(id) && _stateJobUniformExists(key, GateGuardUniformKey))))
                    HandInGuardUniform(world, gcold, res.Home, res.Town);
                ClearGuardTracking(world, id);
            }
            else if (!EnsureOffGuardDuty(world, town, id))
            {
                return;
            }
        }

        AssignToCustomJob(world, town, def, id);
    }

    void ApplyRemoveCustomJobWorker(World world, RemoveCustomJobWorker cmd)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (!_customJobs.TryGetValue(cmd.JobId, out var def) || def.Town != key) return;

        ulong id = cmd.Character.IsNone
            ? _customJobHolders.Where(p => p.Value == def.Id).Select(p => p.Key).DefaultIfEmpty(0UL).Last()
            : ResidentLasting(world, cmd.Character);
        if (id == 0 || !_customJobHolders.TryGetValue(id, out var cur) || cur != def.Id) return;

        StopCustomJob(world, id);
        TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} left {def.Name}");
    }

    bool AssignToCustomJob(World world, PlayerTown town, CustomJobDef def, ulong id, bool automatic = false)
    {
        if (!_residents.TryGetValue(id, out var res) || res.Town != def.Town) return false;
        if (!EligibleForLine(world, def.Town, CustomJobLine + def.Id, id)) return false;
        if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) return false;
        if (RefusesJobForLowWage(world, def.Town, id, def.EffectiveGuardClass, isMerchant: false, automatic, out string? why))
        {
            if (!automatic && why is not null) PostFactionMessage(world, town.Owner, why);
            return false;
        }

        string? oldJobKey = JobUniformKeyOf(world, id);
        if (_holders.Remove(id)) DropGiven(world, id);
        StopRoles(world, id);

        _customJobHolders[id] = def.Id;
        if (oldJobKey is not null && oldJobKey != CustomJobLine + def.Id)
            HandInCurrentJobUniform(world, id, oldJobKey);

        if (def.EffectiveGuardClass)
            MoveCustomWorkerToGuardSquad(world, town, id);

        TownOf(def.Town).Tell(world.GameHours, $"{res.Name} started as {def.Name}");
        RebuildTitles(world);
        _dirty = true;
        return true;
    }

    void StopCustomJob(World world, ulong id)
    {
        if (!_customJobHolders.TryGetValue(id, out var jobId)) return;
        string? oldJobKey = JobUniformKeyOf(world, id);
        bool wasGuardClass = _customJobs.TryGetValue(jobId, out var def) && def.EffectiveGuardClass;

        _customJobHolders.Remove(id);
        _customOnShift.Remove(id);
        DropGiven(world, id);
        ClearCustomDutyTracking(world, id);
        if (oldJobKey is not null) HandInCurrentJobUniform(world, id, oldJobKey);

        if (wasGuardClass && _residents.TryGetValue(id, out var res))
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone) ReleaseFromMuster(world, c);
            if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                HandInGuardUniform(world, cold, res.Home, res.Town);
            if (FindTown(world, res.Town) is { } town)
                MoveCustomWorkerToHomeSquad(world, town, id);
        }

        RebuildTitles(world);
        _dirty = true;
    }

    /// <summary>
    /// Ends every duty Fiefdom's own systems ran for a holder leaving their custom job, rows included: a porter's, jailor's, beast handler's,
    /// steward's or gate guard's row left behind kept them at that work for good.
    /// </summary>
    void ClearCustomDutyTracking(World world, ulong id)
    {
        foreach (var kind in s_rowDuties) EndDutyFor(world, id, kind);
        _patrolWalks.Remove(id);
    }

    void SyncCustomJobGuardSquads(World world, CustomJobDef def, bool nowGuard)
    {
        if (FindTown(world, def.Town) is not { } town) return;
        foreach (var (rid, jid) in _customJobHolders)
        {
            if (jid != def.Id) continue;
            if (nowGuard) MoveCustomWorkerToGuardSquad(world, town, rid);
            else
            {
                if (_residents.TryGetValue(rid, out var res))
                {
                    var c = world.LastingIds.Find(new LastingId(rid));
                    if (!c.IsNone) ReleaseFromMuster(world, c);
                    if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                        HandInGuardUniform(world, cold, res.Home, res.Town);
                }
                MoveCustomWorkerToHomeSquad(world, town, rid);
            }
        }
    }

    void MoveCustomWorkerToGuardSquad(World world, PlayerTown town, ulong id)
    {
        if (IsInPrisonerConvoy(id) || !_residents.TryGetValue(id, out var res)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold
            || InRoadSquad(world, cold.SquadId)) return;

        bool robot = IsRobot(cold);
        if (robot)
        {
            if (RobotGuardSquad(world, town, res.Town) is { } rgs && rgs.Id != cold.SquadId)
                MoveResidentToSquad(world, id, c, rgs, res, "");
            else if (res.Home.Length > 0)
                _residents[id] = res with { Home = "" };
            return;
        }
        var guardhouses = Guardhouses(world, town);
        var barracks = guardhouses.FirstOrDefault(g => g.Free > 0);
        BuildSite? targetSite = barracks?.Site ?? world.Buildings.Find(res.Home);
        if (targetSite is null) return;

        if (GuardSquad(world, town, targetSite) is { } gsq && gsq.Id != cold.SquadId)
            MoveResidentToSquad(world, id, c, gsq, res, targetSite.Id);
    }

    void MoveCustomWorkerToHomeSquad(World world, PlayerTown town, ulong id)
    {
        if (IsInPrisonerConvoy(id) || !_residents.TryGetValue(id, out var res)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold
            || InRoadSquad(world, cold.SquadId)) return;

        bool robot = IsRobot(cold);
        if (robot)
        {
            if (RobotHomeSquad(world, town, res.Town) is { } rhs && rhs.Id != cold.SquadId)
                MoveResidentToSquad(world, id, c, rhs, res, "");
            else if (res.Home.Length > 0)
                _residents[id] = res with { Home = "" };
            return;
        }
        var homes = Homes(world, town);
        var home = homes.Find(h => h.Site.Id == res.Home) ?? homes.FirstOrDefault(h => h.Free > 0);
        if (home is null) return;
        if (HomeSquad(world, town, home) is { } hsq && hsq.Id != cold.SquadId)
            MoveResidentToSquad(world, id, c, hsq, res, home.Site.Id);
    }

    void MoveResidentToSquad(World world, ulong id, CharacterId c, Squad targetSquad, Resident res, string newHomeSiteId)
    {
        if (!MoveTo(world, c, targetSquad)) return;
        _residents[id] = res with { Home = newHomeSiteId };
    }

    #endregion

    #region Custom job execution & wages

    /// <summary>
    /// Runs every second in <see cref="SlowWorld"/>: prunes dismantled building duties and syncs native Kenshi perma-jobs for all custom job
    /// holders in exact priority order while on shift.
    /// </summary>
    void StepCustomJobs(World world)
    {
        if (_customJobs.Count == 0 && _customJobHolders.Count == 0) return;

        var table = world.Characters;
        double now = world.GameHours;

        // Clean up holders whose resident record or custom job disappeared (zero-allocation when none stale).
        _customStaleScratch.Clear();
        foreach (var (rid, jid) in _customJobHolders)
            if (!_residents.ContainsKey(rid) || !_customJobs.ContainsKey(jid)) _customStaleScratch.Add(rid);
        foreach (ulong rid in _customStaleScratch)
        {
            _customJobHolders.Remove(rid);
            ClearCustomDutyTracking(world, rid);
        }
        _customBedCache.Clear();
        _customFightCache.Clear();
        var (townMinePicks, townMines) = PlanTownMining(world, table, now);
        var (townFarms, townFarmers) = PlanTownFarming(world, table, now);

        foreach (var (id, jobId) in _customJobHolders)
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !_residents.TryGetValue(id, out var res)) continue;
            if (FindTown(world, res.Town) is not { } town) continue;

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;
            if (IsResidentAwayCaptured(world, id, res.Town))
            {
                _wanted.Clear();
                KeepJobs(world, id, c, cold);
                _customOnShift.Remove(id);
                _gatePostActive.Remove(id);
                continue;
            }

            var shift = CustomJobShiftOf(def, id);
            var pay = PayOf(id);
            bool bodyguardingOutside = HasActiveBodyguardDuty(world, id, out bool protecteeOutside) && protecteeOutside;
            bool healthyAndFed = cold.Medical is not { Incapacitated: true }
                && (bodyguardingOutside || !TooHungry(cold, pay, res.Name));
            bool on = !StoppedUnpaid(id, pay.Unpaid) && OnShiftFor(world, id, shift, now, healthyAndFed);
            if (on)
                pay.Worked |= ShiftWorkedBit(shift, now);

            // Build ordered native Kenshi perma-job list from the custom job's priority list.
            _wanted.Clear();
            _rowRanks.Clear();
            bool hasPatrolDuty = false;
            bool becameOnShift = false;
            bool musteredSelf = _musterActive.ContainsKey(c) || HasRow(cold, MusterRow) || IsInPrisonerConvoy(id);
            if (on && !musteredSelf)
            {
                becameOnShift = _customOnShift.Add(id);
                for (int di = 0; di < def.Duties.Count; di++)
                {
                    var d = def.Duties[di];
                    if (d.Kind == CustomDutyKind.TownPatrol) hasPatrolDuty = true;
                    if (DutyRowOf(d.Kind) is int row and not 0) RankRow(row, di);
                    if (!d.IsNativePermaJob) continue;
                    switch (d.Kind)
                    {
                        case CustomDutyKind.FirstAid:
                            _wanted.Add((new GivenJob(TaskType.JobMedic, ""), TaskType.JobMedic));
                            break;
                        case CustomDutyKind.Robotics:
                            _wanted.Add((new GivenJob(TaskType.JobRepairRobot, ""), TaskType.JobRepairRobot));
                            break;
                        case CustomDutyKind.Rescue:
                            _wanted.Add((new GivenJob(TaskType.FindAndRescueIfTheresBeds, ""), TaskType.FindAndRescueIfTheresBeds));
                            break;
                        case CustomDutyKind.Engineer:
                            _wanted.Add((new GivenJob(TaskType.JobBuilder, ""), TaskType.JobBuilder));
                            break;
                        case CustomDutyKind.OperateMachine:
                        {
                            string opSite = _production is not null && ProductionSystem.IsNatural(d.Site)
                                ? EngineHooks.CanonicalSiteId(_production, world, d.Site)
                                : d.Site;
                            if (!string.Equals(opSite, d.Site, StringComparison.Ordinal))
                                def.Duties[di] = d = d with { Site = opSite };
                            if (PostAt(world, town.Number, opSite) is not null
                                && world.Machines.Find(opSite) is { } om
                                && IsAssignableWorkMachine(om.Data))
                            {
                                AddWantedUnique(new GivenJob(TaskType.OperateMachinery, opSite), TaskType.OperateMachinery);
                                if (om.Data.Function is MachineData.MineFunction or MachineData.NaturalMineFunction
                                    && om.Data.Output is { Item.Length: > 0 } omOut)
                                {
                                    AppendTownStockStorageForOutput(world, town, omOut.Item);
                                }
                            }
                            break;
                        }
                        case CustomDutyKind.ManTurret:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob(TaskType.ManATurretPlayerJob, d.Site), TaskType.UseTurret));
                            break;
                        case CustomDutyKind.HaulStorage:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                            {
                                var hm = world.Machines.Find(d.Site);
                                if (hm is null || !hm.Data.IsAutomatic || IsFillableWorkstation(hm))
                                    AddWantedUnique(new GivenJob(TaskType.OperateStorage, d.Site), TaskType.OperateStorage);
                                if (hm is { Data: { IsAutomatic: true, IsProducer: true } })
                                    AddWantedUnique(new GivenJob(TaskType.OperateAutomaticMachinery, d.Site), TaskType.OperateAutomaticMachinery);
                            }
                            break;
                        case CustomDutyKind.StandPost:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob((TaskType)StandPostRow, d.Site), (TaskType)StandPostRow));
                            break;
                        case CustomDutyKind.ModOffer:
                            if (d.Offer != 0 && world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob((TaskType)d.Offer, d.Site), (TaskType)d.Offer));
                            break;
                        case CustomDutyKind.HaulAllStorage:
                            AppendTownHaulStorage(world, town, CustomDutyWorkerOffset(res.Town, id, CustomDutyKind.HaulAllStorage));
                            break;
                        case CustomDutyKind.FillWorkstations:
                            AppendTownFillWorkstations(world, town, CustomDutyWorkerOffset(res.Town, id, CustomDutyKind.FillWorkstations));
                            break;
                        case CustomDutyKind.TownResearch:
                            AppendTownResearch(world, town);
                            break;
                        case CustomDutyKind.TownMining:
                            AppendTownMining(world, town, id, townMinePicks, townMines);
                            break;
                        case CustomDutyKind.TownFarming:
                            AppendTownFarming(town, id, townFarms, townFarmers);
                            break;
                        case CustomDutyKind.Rest:
                            AddWantedUnique(new GivenJob((TaskType)RestRow, ""), (TaskType)RestRow);
                            break;
                        case CustomDutyKind.Bodyguard:
                            if (TryResolveBodyguardTarget(world, d.Site, town.Owner, id, out _, out _, out _))
                            {
                                AddWantedUnique(new GivenJob(TaskType.Bodyguard, d.Site), TaskType.Bodyguard);
                                if (world.Tick % 300 == 0 && cold.Inventory is { } bgInv && InTown(world, table.Next[slot].Position, town))
                                    TopUpBodyguardRoadRations(world, town, cold, bgInv);
                            }
                            break;
                    }
                }
                OrderMachineFillsBeforeStorage(world);
            }
            else
            {
                _customOnShift.Remove(id);
            }
            KeepJobs(world, id, c, cold, keepOrder: false);
            if (on && !musteredSelf && !_npcMealWalks.ContainsKey(id)
                && (becameOnShift || ((def.EffectiveGuardClass || !InCivilianBedHours(world)) && cold.OrderQueue.Front is { Row: TaskType.UseBed })))
            {
                WakeForDuty(world, c, slot, cold, id, clearPatrolWalk: !hasPatrolDuty);
            }
            StepCustomGuardDuties(world, town, res, def, id, c, slot, cold, on);
            KeepOrder(world, c, cold, _given.GetValueOrDefault(id));
            _rowRanks.Clear();
        }
    }

    /// <summary>
    /// The row Fiefdom's own systems put on a custom job holder's list for a duty (0 for a duty given as an ordinary job, or run with no row).
    /// </summary>
    static int DutyRowOf(CustomDutyKind kind) => kind switch
    {
        CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems => RunnerRow,
        CustomDutyKind.Butcher => ButcherRow,
        CustomDutyKind.Incinerate => IncinerateRow,
        CustomDutyKind.Jailor => JailorRow,
        CustomDutyKind.BeastHandler => BeastHandlerRow,
        CustomDutyKind.StewardDuties => StewardRow,
        CustomDutyKind.GuardGate => GateGuardRow,
        _ => 0,
    };

    /// <summary>
    /// Ranks a duty's row (<see cref="DutyRowOf"/>) for <see cref="KeepOrder"/>: after every job the duties above it want, before every job those
    /// below want, and after the rows of duties above it. The first duty sharing a row (Meals and Tidy) places it.
    /// </summary>
    void RankRow(int row, int duty)
    {
        foreach (var (r, _) in _rowRanks)
            if (r == row) return;
        _rowRanks.Add((row, _wanted.Count * 64 + Math.Min(duty, 62)));
    }

    /// <summary>
    /// Appends a job to <see cref="_wanted"/> if not already present (preserving priority order).
    /// </summary>
    void AddWantedUnique(GivenJob job, TaskType order)
    {
        for (int i = 0; i < _wanted.Count; i++)
            if (_wanted[i].Job == job) return;
        _wanted.Add((job, order));
    }

    /// <summary>
    /// Time-invariant deterministic offset for rotating town-wide hauling/filling lists across custom-job holders in the same town.
    /// </summary>
    int CustomDutyWorkerOffset(string townKey, ulong workerId, CustomDutyKind duty)
    {
        int idx = 0;
        foreach (var (cid, _) in _customJobHolders)
        {
            if (!_residents.TryGetValue(cid, out var cr) || cr.Town != townKey) continue;
            if (!HasCustomDuty(cid, duty)) continue;
            if (cid == workerId) return idx;
            idx++;
        }
        return 0;
    }

    /// <summary>
    /// Dynamically adds <see cref="TaskType.OperateStorage"/> for every completed town-stock storage building and item furnace in
    /// <paramref name="town"/> (works for both vanilla and modded storage buildings while leaving the player's kept chests private).
    /// </summary>
    void AppendTownHaulStorage(World world, PlayerTown town, int workerOffset = 0)
    {
        var sites = new List<string>();
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (m.Storage is null || !CanQueueAutoHaulOn(m, site)) continue;
            if (m.Data.IsFurnace || (m.Data.IsStorageBuilding && IsTownStock(world, site) && !IsArmory(site)))
                sites.Add(site.Id);
        }
        sites.Sort(StringComparer.Ordinal);
        int n = sites.Count;
        if (n == 0) return;
        int off = workerOffset > 0 ? workerOffset % n : 0;
        for (int i = 0; i < n; i++)
        {
            string siteId = sites[(off + i) % n];
            _autoHauledSites.Add(siteId);
            AddWantedUnique(new GivenJob(TaskType.OperateStorage, siteId), TaskType.OperateStorage);
        }
    }

    /// <summary>
    /// Whether <paramref name="m"/> is a production workstation whose inputs a hauler can fill with <see cref="TaskType.OperateStorage"/>:
    /// either an automatic producer/fuel generator with inputs (Auto-Loom, Iron Refinery III/IV, Steel Refinery III, Bread Oven, Fuel Generator, etc.)
    /// or a manual production building with inputs (Iron Refinery I/II, Fabric Loom, Crafting Benches, Farms, Refineries, etc.).
    /// </summary>
    static bool IsFillableWorkstation(Machine m)
    {
        if (m.Inputs.Length == 0 && !m.Data.IsCrafting) return false;
        if (m.Data.IsHauledAutomatic) return true;
        return m.Data.IsProductionBuilding && !m.Data.IsAutomatic
            && !((m.Data.IsStorageBuilding || m.Data.IsFurnace) && m.Storage is not null);
    }

    /// <summary>
    /// Dynamically adds <see cref="TaskType.OperateStorage"/> (fill inputs) for every completed automatic or manual workstation with inputs in
    /// <paramref name="town"/>, followed by <see cref="TaskType.OperateAutomaticMachinery"/> (empty outputs) for every completed automatic producer.
    /// </summary>
    void AppendTownFillWorkstations(World world, PlayerTown town, int workerOffset = 0)
    {
        var fillSites = new List<string>();
        var autoOutSites = new List<string>();
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (!CanQueueAutoHaulOn(m, site)) continue;
            if (IsFillableWorkstation(m))
                fillSites.Add(site.Id);
            if (m.Data.IsAutomatic && m.Data.IsProducer)
                autoOutSites.Add(site.Id);
        }
        fillSites.Sort(StringComparer.Ordinal);
        autoOutSites.Sort(StringComparer.Ordinal);
        int fn = fillSites.Count;
        if (fn > 0)
        {
            int foff = workerOffset > 0 ? workerOffset % fn : 0;
            for (int i = 0; i < fn; i++)
            {
                string siteId = fillSites[(foff + i) % fn];
                _autoHauledSites.Add(siteId);
                AddWantedUnique(new GivenJob(TaskType.OperateStorage, siteId), TaskType.OperateStorage);
            }
        }
        int an = autoOutSites.Count;
        if (an > 0)
        {
            int aoff = workerOffset > 0 ? workerOffset % an : 0;
            for (int i = 0; i < an; i++)
            {
                string siteId = autoOutSites[(aoff + i) % an];
                _autoHauledSites.Add(siteId);
                AddWantedUnique(new GivenJob(TaskType.OperateAutomaticMachinery, siteId), TaskType.OperateAutomaticMachinery);
            }
        }
    }

    /// <summary>
    /// Moves machine-filling jobs (<see cref="TaskType.OperateStorage"/> on a fillable workstation and <see cref="TaskType.OperateAutomaticMachinery"/>)
    /// ahead of storage-hauling jobs (<see cref="TaskType.OperateStorage"/> on a storage container or furnace) in <see cref="_wanted"/>.
    /// Otherwise a higher-priority Haul-to-Storage job preempts the Fill-Machine job the moment the worker fetches an input from that storage and
    /// immediately puts it back in an infinite loop.
    /// </summary>
    void OrderMachineFillsBeforeStorage(World world)
    {
        int firstStore = -1;
        for (int i = 0; i < _wanted.Count; i++)
        {
            if (IsStorageHaulWanted(world, _wanted[i].Job))
            {
                firstStore = i;
                break;
            }
        }
        if (firstStore < 0) return;

        int insertAt = firstStore;
        for (int i = firstStore + 1; i < _wanted.Count; i++)
        {
            if (!IsMachineFillWanted(world, _wanted[i].Job)) continue;
            var item = _wanted[i];
            _wanted.RemoveAt(i);
            _wanted.Insert(insertAt, item);
            int lo = (insertAt + 1) * 64;
            int hi = i * 64 + 63;
            for (int r = 0; r < _rowRanks.Count; r++)
            {
                var (row, rank) = _rowRanks[r];
                if (rank >= lo && rank < hi) _rowRanks[r] = (row, rank + 64);
            }
            insertAt++;
        }
    }

    static bool IsStorageHaulWanted(World world, GivenJob job) =>
        job.Type == TaskType.OperateStorage && job.Site.Length > 0
        && world.Machines.Find(job.Site) is { Storage: not null } m
        && (m.Data.IsStorageBuilding || m.Data.IsFurnace);

    static bool IsMachineFillWanted(World world, GivenJob job) =>
        job.Type == TaskType.OperateAutomaticMachinery
        || (job.Type == TaskType.OperateStorage && job.Site.Length > 0
            && world.Machines.Find(job.Site) is { } m && IsFillableWorkstation(m));

    /// <summary>
    /// Dynamically adds <see cref="TaskType.OperateMachinery"/> for every completed research bench in <paramref name="town"/> (highest tech level first).
    /// </summary>
    void AppendTownResearch(World world, PlayerTown town)
    {
        var benches = new List<(string SiteId, int TechLevel)>();
        foreach (var post in PostsOf(world, town.Number))
        {
            if (post.Kind != PostKind.Machine) continue;
            if (world.Machines.Find(post.Site.Id) is not { Data.IsResearch: true } m) continue;
            benches.Add((post.Site.Id, m.Data.TechLevel));
        }
        benches.Sort(static (a, b) =>
        {
            int cmp = b.TechLevel.CompareTo(a.TechLevel);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.SiteId, b.SiteId);
        });
        foreach (var (siteId, _) in benches)
            AddWantedUnique(new GivenJob(TaskType.OperateMachinery, siteId), TaskType.OperateMachinery);
    }

    /// <summary>
    /// Matches on-shift <see cref="CustomDutyKind.TownMining"/> workers in each town to mines (both built mines and worked natural resource nodes),
    /// assigning the highest-skilled Labouring worker to the highest-efficiency (<see cref="Machine.Yield"/>) mine with a free slot on the current shift first.
    /// </summary>
    (Dictionary<ulong, string> Picks, Dictionary<int, List<string>> MinesByTown) PlanTownMining(World world, CharacterTable table, double now)
    {
        var assigned = new Dictionary<ulong, string>();
        var minesByTown = new Dictionary<int, List<string>>();
        Dictionary<string, List<(ulong Id, float Skill)>>? byTown = null;

        foreach (var (id, jobId) in _customJobHolders)
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !_residents.TryGetValue(id, out var res)) continue;
            if (!def.Duties.Any(static d => d.Kind == CustomDutyKind.TownMining)) continue;

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;
            if (_musterActive.ContainsKey(c) || HasRow(cold, MusterRow) || IsInPrisonerConvoy(id)) continue;
            if (IsResidentAwayCaptured(world, id, res.Town)) continue;

            var shift = CustomJobShiftOf(def, id);
            var pay = PayOf(id);
            bool healthyAndFed = cold.Medical is not { Incapacitated: true } && !TooHungry(cold, pay, res.Name);
            if (StoppedUnpaid(id, pay.Unpaid) || !OnShiftFor(world, id, shift, now, healthyAndFed)) continue;

            float skill = cold.Stats?[StatsEnumerated.Labouring] ?? 0f;
            byTown ??= new Dictionary<string, List<(ulong Id, float Skill)>>(StringComparer.Ordinal);
            if (!byTown.TryGetValue(res.Town, out var list)) byTown[res.Town] = list = [];
            list.Add((id, skill));
        }

        if (byTown is null) return (assigned, minesByTown);

        var currentShift = OnShift(Shift.Day, now) ? Shift.Day : Shift.Night;
        foreach (var (townKey, miners) in byTown)
        {
            if (FindTown(world, townKey) is not { } town) continue;
            var mines = TownMinesByYield(world, town.Number, townKey, currentShift);
            if (mines.Count == 0) continue;

            var orderedIds = new List<string>(mines.Count);
            // Fallback mines leave out lines the player limited, so only the planned picks below ever work them.
            for (int i = 0; i < mines.Count; i++) if (mines[i].Line is null) orderedIds.Add(mines[i].SiteId);
            minesByTown[town.Number] = orderedIds;

            // Highest Labouring skill gets first pick of the highest efficiency (%) mine with a free slot.
            miners.Sort(static (a, b) =>
            {
                int cmp = b.Skill.CompareTo(a.Skill);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });

            var remaining = new int[mines.Count];
            for (int i = 0; i < mines.Count; i++) remaining[i] = mines[i].FreeSlots;
            // A line the player limited takes no more miners than its places left after its post holders, shared by all its mines.
            Dictionary<string, int>? lineLeft = null;
            for (int i = 0; i < mines.Count; i++)
                if (mines[i].Line is { } limited && PlacesLimit(townKey, limited) is { } n && (lineLeft ??= new(StringComparer.Ordinal)).TryAdd(limited, 0))
                    lineLeft[limited] = Math.Max(0, n - HoldersOnLine(world, townKey, limited, currentShift));

            foreach (var (minerId, _) in miners)
            {
                for (int i = 0; i < mines.Count; i++)
                {
                    if (remaining[i] <= 0) continue;
                    if (mines[i].Line is { } limited && lineLeft is not null && lineLeft.TryGetValue(limited, out int left))
                    {
                        if (left <= 0) continue;
                        lineLeft[limited] = left - 1;
                    }
                    assigned[minerId] = mines[i].SiteId;
                    remaining[i]--;
                    break;
                }
            }
        }
        return (assigned, minesByTown);
    }

    /// <summary>
    /// The town's worked mines by yield with their free places this shift, leaving out lines the player closed; <c>Line</c> is the mine's line
    /// when the player limited it, else null.
    /// </summary>
    List<(string SiteId, float Yield, int FreeSlots, string? Line)> TownMinesByYield(World world, int townNumber, string townKey, Shift currentShift)
    {
        var list = new List<(string SiteId, float Yield, int FreeSlots, string? Line)>();
        foreach (var post in PostsOf(world, townNumber))
        {
            if (post.Kind != PostKind.Machine) continue;
            if (world.Machines.Find(post.Site.Id) is not { } m) continue;
            if (m.Data.IsAutomatic || m.Data.Function is not (MachineData.MineFunction or MachineData.NaturalMineFunction)) continue;
            string? line = null;
            if (_linePlaces.Count > 0 && PlacesLimit(townKey, LineOf(post)) is { } limit && limit > 0)
                line = LineOf(post);
            int free = Math.Max(0, post.Places - HoldersOn(post, currentShift));
            list.Add((post.Site.Id, m.Yield, free, line));
        }
        list.Sort(static (a, b) =>
        {
            int cmp = b.Yield.CompareTo(a.Yield);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.SiteId, b.SiteId);
        });
        return list;
    }

    void AppendTownMining(World world, PlayerTown town, ulong workerId, Dictionary<ulong, string> picks, Dictionary<int, List<string>> minesByTown)
    {
        HashSet<string>? minedOutputs = null;
        void NoteMineOutput(string siteId)
        {
            if (world.Machines.Find(siteId)?.Data.Output is { Item.Length: > 0 } outp)
                (minedOutputs ??= new(StringComparer.Ordinal)).Add(outp.Item);
        }

        if (picks.TryGetValue(workerId, out string? primary))
        {
            AddWantedUnique(new GivenJob(TaskType.OperateMachinery, primary), TaskType.OperateMachinery);
            NoteMineOutput(primary);
        }

        // Append remaining mines in descending efficiency order as fallbacks if the primary node's output fills up.
        if (minesByTown.TryGetValue(town.Number, out var ordered))
        {
            foreach (string siteId in ordered)
            {
                AddWantedUnique(new GivenJob(TaskType.OperateMachinery, siteId), TaskType.OperateMachinery);
                NoteMineOutput(siteId);
            }
        }

        // Append Town Stock resource storage containers accepting any mined output item below the mining jobs so Custom Job miners empty full 5/5
        // veins into Ore/Copper/Stone Storage even when HaulAllStorage was not added separately.
        if (minedOutputs is { Count: > 0 })
            AppendTownStockStorageForOutputs(world, town, minedOutputs);
    }

    void AppendTownStockStorageForOutput(World world, PlayerTown town, string outputItem)
    {
        if (string.IsNullOrEmpty(outputItem)) return;
        var storageSites = new List<string>();
        foreach (var (sm, ssite) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (sm.Closed || !sm.Data.IsStorageBuilding || sm.Storage is null || !CanQueueAutoHaulOn(sm, ssite)) continue;
            if (!IsTownStock(world, ssite) || IsArmory(ssite) || IsDisposalBox(ssite.Id)) continue;
            if (sm.Data.Accepts(outputItem, FcsRecordType.Item))
                storageSites.Add(ssite.Id);
        }
        storageSites.Sort(StringComparer.Ordinal);
        foreach (string sid in storageSites)
        {
            _autoHauledSites.Add(sid);
            AddWantedUnique(new GivenJob(TaskType.OperateStorage, sid), TaskType.OperateStorage);
        }
    }

    void AppendTownStockStorageForOutputs(World world, PlayerTown town, HashSet<string> minedOutputs)
    {
        var storageSites = new List<string>();
        foreach (var (sm, ssite) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (sm.Closed || !sm.Data.IsStorageBuilding || sm.Storage is null || !CanQueueAutoHaulOn(sm, ssite)) continue;
            if (!IsTownStock(world, ssite) || IsArmory(ssite) || IsDisposalBox(ssite.Id)) continue;
            bool takesMined = false;
            foreach (string item in minedOutputs)
            {
                if (sm.Data.Accepts(item, FcsRecordType.Item)) { takesMined = true; break; }
            }
            if (takesMined) storageSites.Add(ssite.Id);
        }
        storageSites.Sort(StringComparer.Ordinal);
        foreach (string sid in storageSites)
        {
            _autoHauledSites.Add(sid);
            AddWantedUnique(new GivenJob(TaskType.OperateStorage, sid), TaskType.OperateStorage);
        }
    }

    /// <summary>
    /// Collects all completed farm plots (outdoor crop farms and indoor hydroponics) per town and assigns every <see cref="CustomDutyKind.TownFarming"/>
    /// holder a stable rank across all holders of that duty in their town (zero allocations when unused, zero MoveJob thrashing when one farmer eats or rests).
    /// </summary>
    (Dictionary<int, List<string>>? FarmsByTown, Dictionary<int, List<ulong>>? FarmersByTown) PlanTownFarming(World world, CharacterTable table, double now)
    {
        Dictionary<int, List<string>>? farmsByTown = null;
        Dictionary<int, List<ulong>>? farmersByTown = null;

        foreach (var (id, jobId) in _customJobHolders)
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !_residents.TryGetValue(id, out var res)) continue;
            if (!def.Duties.Any(static d => d.Kind == CustomDutyKind.TownFarming)) continue;
            if (FindTown(world, res.Town) is not { } town) continue;

            farmersByTown ??= new Dictionary<int, List<ulong>>();
            if (!farmersByTown.TryGetValue(town.Number, out var flist)) farmersByTown[town.Number] = flist = [];
            flist.Add(id);

            farmsByTown ??= new Dictionary<int, List<string>>();
            if (!farmsByTown.ContainsKey(town.Number))
            {
                var sites = new List<string>();
                foreach (var post in PostsOf(world, town.Number))
                {
                    if (post.Kind != PostKind.Machine) continue;
                    if (world.Machines.Find(post.Site.Id) is not { Data.Farm: not null }) continue;
                    sites.Add(post.Site.Id);
                }
                sites.Sort(StringComparer.Ordinal);
                farmsByTown[town.Number] = sites;
            }
        }
        return (farmsByTown, farmersByTown);
    }

    /// <summary>
    /// Appends every completed farm plot in <paramref name="town"/> in a stable, per-worker rotated order so farmers naturally distribute
    /// across plots and fall through automatically to any plot that needs watering or harvesting.
    /// </summary>
    void AppendTownFarming(PlayerTown town, ulong workerId, Dictionary<int, List<string>>? farmsByTown, Dictionary<int, List<ulong>>? farmersByTown)
    {
        if (farmsByTown is null || !farmsByTown.TryGetValue(town.Number, out var farms) || farms.Count == 0) return;
        int offset = 0;
        if (farmersByTown is not null && farmersByTown.TryGetValue(town.Number, out var farmers))
        {
            int idx = farmers.IndexOf(workerId);
            if (idx > 0) offset = idx % farms.Count;
        }
        for (int i = 0; i < farms.Count; i++)
        {
            string siteId = farms[(offset + i) % farms.Count];
            AddWantedUnique(new GivenJob(TaskType.OperateMachinery, siteId), TaskType.OperateMachinery);
        }
        for (int i = 0; i < farms.Count; i++)
        {
            string siteId = farms[(offset + i) % farms.Count];
            AddWantedUnique(new GivenJob(TaskType.OperateStorage, siteId), TaskType.OperateStorage);
        }
    }

    #region Rest custom duty & lowest-priority idle life

    /// <summary>
    /// Per-tick caches of candidate seating furniture and non-gate stroll anchors in each town (rebuilt at most once per tick when checked).
    /// </summary>
    long _townSeatsTick = -1;
    readonly Dictionary<int, List<BuildSite>> _townSeatsByTown = [];
    long _townStrollTick = -1;
    readonly Dictionary<int, List<Vector3>> _townStrollByTown = [];

    /// <summary>
    /// Tick when each resident was first observed continuously <see cref="CharacterTask.Idle"/> (runtime-only, not saved), so on-shift workers
    /// with active jobs are never hijacked mid-transition into a casual town stroll before the engine checks their next haul or machine job.
    /// </summary>
    readonly Dictionary<ulong, long> _idleSince = [];

    /// <summary>
    /// One resident's active trip to store unneeded clutter items in a town-stock container (runtime-only, not saved).
    /// </summary>
    sealed class WorkerUnloadRound
    {
        public required string BoxId;
        public long WalkStarted;
        public long LastActiveTick;
        public long WalkLimit;
        public bool IncludeJobInputs;
    }

    /// <summary>
    /// Chooser job source for <see cref="UnloadRow"/>: keeps a worker's walk to a Town Stock container protected from AI package fallback goals
    /// (such as wandering or shooing strangers) while still yielding immediately to combat, urgent goals, player orders, or higher-priority jobs.
    /// </summary>
    sealed class UnloadJobSource(FiefdomSystem owner) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { LastingId.IsNone: false, Medical: { Incapacitated: false, Crawling: false }, IsImprisoned: false, InCombat: false, Fleeing: false } cold)
                return DecisionCheck.No("unavailable");
            ulong lid = cold.LastingId.Value;
            if (!owner._residents.ContainsKey(lid) || !owner._unloadRounds.TryGetValue(lid, out var round))
                return DecisionCheck.No("nothing to unload");
            if (world.Buildings.Find(round.BoxId) is not { Complete: true, Destroyed: false })
                return DecisionCheck.No("box gone");
            if (cold.Running is { Row: (TaskType)UnloadRow, Source: TaskSource.Job } run && run.Job == jobIndex
                && table.Next[slot].Task == (byte)CharacterTask.GoTo)
                return DecisionCheck.Runs;
            return DecisionCheck.Run;
        }

        public void Start(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is not { LastingId.IsNone: false } cold) return;
            if (!owner._unloadRounds.TryGetValue(cold.LastingId.Value, out var round)) return;
            if (world.Buildings.Find(round.BoxId) is not { Complete: true, Destroyed: false } site) return;
            var from = world.Characters.Next[slot].Position;
            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.GoTo, (TaskType)UnloadRow, TaskSource.Job)
            {
                Job = jobIndex,
                Point = owner.FindSiteStandSpot(world, site, from),
                Mode = (byte)SpeedMode.Free,
            });
        }

        public void Stop(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is { Running.Row: (TaskType)UnloadRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }
    }

    readonly Dictionary<ulong, WorkerUnloadRound> _unloadRounds = [];
    readonly Dictionary<(ulong Id, string BoxId), long> _unloadBoxSkip = [];
    readonly Dictionary<ulong, long> _unloadDropLog = [];
    readonly List<(Inventory Container, ItemInstance Item)> _clutterScratch = [];
    readonly HashSet<string> _neededInputsScratch = new(StringComparer.Ordinal);
    readonly HashSet<string> _ammoScratch = new(StringComparer.Ordinal);

    void ClearUnloadRuntime()
    {
        _unloadRounds.Clear();
        _unloadBoxSkip.Clear();
        _unloadDropLog.Clear();
    }

    /// <summary>
    /// Packs all loose items in <paramref name="inv"/>'s main grid tightly from (0, 0), largest footprints first, so fragmented pockets never
    /// falsely reject bulky work items such as 5x5 Water or 7x1 weapons. Computes the full layout on a scratch grid before mutating any item
    /// coordinate so nothing can be lost or corrupted if any item fails to re-place. Returns true when at least one item moved.
    /// </summary>
    static bool CompactMainGrid(Inventory inv)
    {
        int gw = inv.Width, gh = inv.Height;
        if (gw <= 0 || gh <= 0) return false;
        var items = new List<ItemInstance>();
        for (int i = 0; i < inv.Items.Count; i++)
        {
            var it = inv.Items[i];
            if (it.Section == Carried) items.Add(it);
        }
        if (items.Count == 0 || (items.Count == 1 && items[0].X == 0 && items[0].Y == 0)) return false;

        items.Sort(static (a, b) =>
        {
            int area = (b.Width * b.Height).CompareTo(a.Width * a.Height);
            if (area != 0) return area;
            int maxDim = Math.Max(b.Width, b.Height).CompareTo(Math.Max(a.Width, a.Height));
            if (maxDim != 0) return maxDim;
            int w = b.Width.CompareTo(a.Width);
            if (w != 0) return w;
            int y = a.Y.CompareTo(b.Y);
            if (y != 0) return y;
            int x = a.X.CompareTo(b.X);
            if (x != 0) return x;
            return StringComparer.Ordinal.Compare(a.Record, b.Record);
        });

        var grid = new bool[gw * gh];
        var placed = new (int X, int Y)[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            int w = Math.Max(items[i].Width, 1), h = Math.Max(items[i].Height, 1);
            bool fit = false;
            for (int y = 0; y <= gh - h && !fit; y++)
            {
                for (int x = 0; x <= gw - w && !fit; x++)
                {
                    bool free = true;
                    for (int dy = 0; dy < h && free; dy++)
                        for (int dx = 0; dx < w; dx++)
                            if (grid[(y + dy) * gw + (x + dx)]) { free = false; break; }
                    if (!free) continue;
                    for (int dy = 0; dy < h; dy++)
                        for (int dx = 0; dx < w; dx++)
                            grid[(y + dy) * gw + (x + dx)] = true;
                    placed[i] = (x, y);
                    fit = true;
                }
            }
            if (!fit) return false;
        }

        bool moved = false;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].X != placed[i].X || items[i].Y != placed[i].Y)
            {
                items[i].X = placed[i].X;
                items[i].Y = placed[i].Y;
                moved = true;
            }
        }
        return moved;
    }

    static bool CarriesRecordAnywhere(Inventory inv, string record)
    {
        foreach (var i in inv.Items)
            if (i.Section == Carried && !i.LockedOn && i.Contents is null && i.Record == record && i.Quantity > 0) return true;
        if (inv.Backpack?.Contents is { } bag)
            foreach (var i in bag.Items)
                if (i.Section == "backpack_content" && !i.LockedOn && i.Contents is null && i.Record == record && i.Quantity > 0) return true;
        return false;
    }

    /// <summary>
    /// Whether any machine or farm on <paramref name="cold"/>'s job list currently needs to fetch an empty input or pull out a finished/full output
    /// that does not fit in <paramref name="inv"/> (for example 5x5 Water for a dry farm, a harvested crop, or a 7x1 crafted club sitting in a
    /// full weapon smith output).
    /// </summary>
    bool NeedsWorkRoom(World world, CharacterCold cold, Inventory inv)
    {
        for (int k = 0; k < cold.Jobs.Count; k++)
        {
            var job = cold.Jobs[k];
            if (string.IsNullOrEmpty(job.Site)) continue;
            if (world.Machines.Find(job.Site) is not { } m) continue;

            if (job.Type == TaskType.OperateStorage)
            {
                if (!IsFillableWorkstation(m)) continue;
                if (m.Craft is { Queue.Count: 0 }) continue;
                foreach (var input in m.Inputs)
                {
                    if (input.Rate <= 0 || input.Count > 0) continue;
                    if (!CarriesRecordAnywhere(inv, input.Item)
                        && _data.Items.Create(input.Item, 1) is { } unit && !inv.HasRoomFor(unit))
                        return true;
                }
                continue;
            }

            if (job.Type == TaskType.OperateAutomaticMachinery)
            {
                if (m.Output is { Count: > 0 } ao
                    && !CarriesRecordAnywhere(inv, ao.Recipe.Item)
                    && _data.Items.Create(ao.Recipe.Item, 1) is { } unit && !inv.HasRoomFor(unit))
                    return true;
                continue;
            }

            if (job.Type != TaskType.OperateMachinery) continue;

            if (m.Farm is { } farm)
            {
                if (farm.Growth >= 1f && farm.Harvested < farm.Plants.Length && m.Output is { Full: true } fo)
                {
                    if (!CarriesRecordAnywhere(inv, fo.Recipe.Item)
                        && _data.Items.Create(fo.Recipe.Item, 1) is { } unit && !inv.HasRoomFor(unit))
                        return true;
                }
                if (m.HasEmptyInputs)
                {
                    foreach (var input in m.Inputs)
                    {
                        if (input.Rate <= 0 || input.Count > 0 || input.Level > 0.001f) continue;
                        if (!CarriesRecordAnywhere(inv, input.Item)
                            && _data.Items.Create(input.Item, 1) is { } unit && !inv.HasRoomFor(unit))
                            return true;
                    }
                }
                continue;
            }

            if (m.Craft is { Queue.Count: > 0 } craft)
            {
                if (craft.Done is [var done, ..] && !inv.HasRoomFor(done))
                    return true;
                foreach (var input in m.Inputs)
                {
                    if (input.Rate <= 0 || input.Count > 0 || input.Level > 0.001f) continue;
                    if (!CarriesRecordAnywhere(inv, input.Item)
                        && _data.Items.Create(input.Item, 1) is { } unit && !inv.HasRoomFor(unit))
                        return true;
                }
                continue;
            }

            if (m.Output is { Full: true } mo)
            {
                if (!CarriesRecordAnywhere(inv, mo.Recipe.Item)
                    && _data.Items.Create(mo.Recipe.Item, 1) is { } unit && !inv.HasRoomFor(unit))
                    return true;
            }
            foreach (var input in m.Inputs)
            {
                if (input.Rate <= 0 || input.Count > 0 || input.Level > 0.001f) continue;
                if (!CarriesRecordAnywhere(inv, input.Item)
                    && _data.Items.Create(input.Item, 1) is { } unit && !inv.HasRoomFor(unit))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Populates <paramref name="clutter"/> with loose items in <paramref name="inv"/>'s main grid and worn backpack that resident <paramref name="id"/>
    /// does not need on their person: keeps 1 best cooked meal (organics only), 1 best first aid kit, 1 robot repair kit (robots/robotics duty),
    /// 1 splint kit (combat/guard roles), ammo for an equipped crossbow, items actively tracked as town cargo in <see cref="_carrying"/>, and
    /// (unless <paramref name="includeJobInputs"/> is true) inputs of active machines on their job list. Worn equipment, locked items, and
    /// containers with contents are never touched.
    /// </summary>
    void CollectWorkerClutter(World world, ulong id, CharacterCold cold, Inventory inv, PlayerTown town, List<(Inventory Container, ItemInstance Item)> clutter, bool includeJobInputs)
    {
        clutter.Clear();
        _neededInputsScratch.Clear();
        _ammoScratch.Clear();

        if (!includeJobInputs)
        {
            bool isBuilder = false;
            for (int k = 0; k < cold.Jobs.Count; k++)
            {
                var job = cold.Jobs[k];
                if (job.Type == TaskType.JobBuilder) { isBuilder = true; continue; }
                if (string.IsNullOrEmpty(job.Site) || world.Machines.Find(job.Site) is not { } m) continue;
                if (job.Type == TaskType.OperateMachinery || (job.Type == TaskType.OperateStorage && IsFillableWorkstation(m)))
                {
                    if (m.Craft is { Queue.Count: 0 }) continue;
                    foreach (var input in m.Inputs)
                        if (input.Rate > 0 && !string.IsNullOrEmpty(input.Item))
                            _neededInputsScratch.Add(input.Item);
                }
            }
            if (isBuilder)
            {
                foreach (var site in GetWorldIndex(world).ForTown(town.Number).AllOwnedSites)
                {
                    if (site.Complete || site.Destroyed) continue;
                    foreach (var mat in site.Materials)
                        if (mat.Delivered < mat.Required && !string.IsNullOrEmpty(mat.Item))
                            _neededInputsScratch.Add(mat.Item);
                }
            }
        }

        // Keep crossbow bolts only if the resident actually has a crossbow equipped (up to the 3 fullest quivers).
        foreach (var worn in inv.Items)
        {
            if (worn.Section == Carried || worn.Section == "backpack_attach" || worn.Type != FcsRecordType.Crossbow) continue;
            if (_data.Db.Find(worn.Record) is not { } rec) continue;
            foreach (var r in rec.GetReferences("ammo")) _ammoScratch.Add(r.TargetStringId);
            foreach (var r in rec.GetReferences("meitou ammo")) _ammoScratch.Add(r.TargetStringId);
        }

        bool isRobot = IsRobot(cold);
        bool keepTwoMeals = !isRobot && (IsTurretGunner(world, id, cold) || HasCustomDuty(id, CustomDutyKind.Bodyguard));
        bool keepRobotKitFlag = isRobot || CarriesKitOnDuty(id) || _handlers.ContainsKey(id) || HasCustomDuty(id, CustomDutyKind.BeastHandler)
            || HasCustomDuty(id, CustomDutyKind.Robotics) || cold.Jobs.Any(j => j.Type == TaskType.JobRepairRobot)
            || _treating.ContainsKey(id) || (_kitFetchedHoldUntil.TryGetValue(id, out long rHold) && world.Tick < rHold);
        bool keepSplintFlag = CarriesKitOnDuty(id);

        ItemInstance? keepFood = null;
        ItemInstance? keepFood2 = null;
        ItemInstance? keepMed = null;
        ItemInstance? keepRobotKit = null;
        ItemInstance? keepSplint = null;
        List<ItemInstance>? keptBolts = null;

        foreach (var (_, item) in CarriedItems(inv))
        {
            if (item.LockedOn || item.Contents is not null) continue;
            if (!isRobot && IsEdibleFoodFor(cold, item))
            {
                bool betterThan1 = keepFood is null || item.MaxCharges > keepFood.MaxCharges
                    || (item.MaxCharges == keepFood.MaxCharges && item.Quantity > keepFood.Quantity);
                if (betterThan1)
                {
                    if (keepTwoMeals) keepFood2 = keepFood;
                    keepFood = item;
                }
                else if (keepTwoMeals && (keepFood2 is null || item.MaxCharges > keepFood2.MaxCharges
                    || (item.MaxCharges == keepFood2.MaxCharges && item.Quantity > keepFood2.Quantity)))
                {
                    keepFood2 = item;
                }
            }
            else if (item.ItemFunction == ItemInfo.FirstAidKitFunction && item.Charges > 0)
            {
                if (keepMed is null || item.Charges > keepMed.Charges) keepMed = item;
            }
            else if (keepRobotKitFlag && item.ItemFunction == ItemInfo.RobotKitFunction && item.Charges > 0)
            {
                if (keepRobotKit is null || item.Charges > keepRobotKit.Charges) keepRobotKit = item;
            }
            else if (keepSplintFlag && item.ItemFunction == ItemInfo.SplintKitFunction && item.Charges > 0)
            {
                if (keepSplint is null || item.Charges > keepSplint.Charges) keepSplint = item;
            }
            else if (_ammoScratch.Count > 0 && _ammoScratch.Contains(item.Record) && item.Charges > 0f)
            {
                (keptBolts ??= []).Add(item);
            }
        }
        if (keepTwoMeals && keepFood is { Quantity: >= 2 }) keepFood2 = null;
        if (keptBolts is { Count: > 3 })
        {
            keptBolts.Sort(static (a, b) =>
            {
                int cc = b.Charges.CompareTo(a.Charges);
                return cc != 0 ? cc : b.MaxCharges.CompareTo(a.MaxCharges);
            });
            keptBolts.RemoveRange(3, keptBolts.Count - 3);
        }

        foreach (var (container, item) in CarriedItems(inv))
        {
            if (item.LockedOn || item.Contents is not null) continue;
            if (ReferenceEquals(item, keepFood) || ReferenceEquals(item, keepFood2) || ReferenceEquals(item, keepMed)
                || ReferenceEquals(item, keepRobotKit) || ReferenceEquals(item, keepSplint))
                continue;
            if (CarriedUnits(id, item.Record) > 0) continue;
            if (keptBolts is not null && keptBolts.Contains(item)) continue;
            if (_neededInputsScratch.Count > 0 && _neededInputsScratch.Contains(item.Record)) continue;
            clutter.Add((container, item));
        }
    }

    /// <summary>
    /// Like <see cref="FindTidyBox"/>, skipping any container currently on unreachable cooldown for resident <paramref name="residentId"/>.
    /// </summary>
    string? FindTidyBoxForWorker(World world, int town, ulong residentId, ItemInstance item)
    {
        string? bestSpec = null, bestGen = null;
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Closed || m.Storage is not { } stock) continue;
            if (!IsTownStock(world, site) || IsArmory(site) || IsDisposalBox(site.Id)) continue;
            if (_unloadBoxSkip.TryGetValue((residentId, site.Id), out long skipUntil) && skipUntil > world.Tick) continue;

            bool specialized = m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != FcsRecordType.Item;
            if (specialized)
            {
                if (!m.Data.Accepts(item.Record, item.Type)) continue;
                if (bestSpec is not null && StringComparer.Ordinal.Compare(site.Id, bestSpec) >= 0) continue;
                if (!stock.HasRoomIn(Carried, item)) continue;
                bestSpec = site.Id;
            }
            else
            {
                if (!m.Data.TakesByHand(item.Record, item.Type)) continue;
                if (bestSpec is not null) continue;
                if (bestGen is not null && StringComparer.Ordinal.Compare(site.Id, bestGen) >= 0) continue;
                if (!stock.HasRoomIn(Carried, item)) continue;
                bestGen = site.Id;
            }
        }
        return bestSpec ?? bestGen;
    }

    static bool BoxAcceptsWorkerItem(Machine box, ItemInstance item)
    {
        if (!box.Data.IsStorage || box.Closed || box.Storage is not { } stock) return false;
        bool specialized = box.Data.StorageLimit.Count > 0 || box.Data.ItemTypeLimit != FcsRecordType.Item;
        bool ok = specialized ? box.Data.Accepts(item.Record, item.Type) : box.Data.TakesByHand(item.Record, item.Type);
        return ok && stock.HasRoomIn(Carried, item);
    }

    bool IsEligibleForWorkerUnload(World world, string townKey, ulong id, CharacterId c, CharacterCold cold, int slot, PlayerTown town) =>
        CanRunWorkerUnload(world, townKey, id, c, slot, cold, town, alreadyUnloading: _unloadRounds.ContainsKey(id));

    /// <summary>
    /// Clears unneeded inventory clutter from town workers so their packs never clog up and block 5x5 Water fetches, crop harvests, or 7x1
    /// crafted weapons. Walks items into matching Town Stock containers (specialized first, then General Storage Chests, never armories), compacts
    /// fragmented main grids, and drops genuinely unneeded clutter on the ground beside the worker if no Town Stock container accepts or fits it.
    /// </summary>
    void StepWorkerUnload(World world)
    {
        if (_production is null) return;

        var table = world.Characters;
        if (_unloadRounds.Count > 0)
        {
            foreach (ulong staleId in _unloadRounds.Keys.ToList())
            {
                if (_residents.ContainsKey(staleId)) continue;
                _unloadRounds.Remove(staleId);
                var sc = world.LastingIds.Find(new LastingId(staleId));
                if (!sc.IsNone && table.TryResolveNext(sc, out int sslot) && table.Cold(sslot) is { } scold)
                    DropRow(world, sslot, scold, UnloadRow);
            }
        }
        if (_residents.Count == 0) return;

        if (_unloadBoxSkip.Count > 0)
            foreach (var (k, until) in _unloadBoxSkip.ToList())
                if (until <= world.Tick) _unloadBoxSkip.Remove(k);
        if (_unloadDropLog.Count > 0)
            foreach (var (k, until) in _unloadDropLog.ToList())
                if (until <= world.Tick) _unloadDropLog.Remove(k);

        foreach (var (id, res) in _residents)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive
                || table.Cold(slot) is not { Medical: { Dead: false, Incapacitated: false, Crawling: false }, Inventory: { } inv } cold || !IsHumanMember(world, cold)
                || FindTown(world, res.Town) is not { } town)
            {
                _unloadRounds.Remove(id);
                continue;
            }

            if (!_incinerateRounds.ContainsKey(id))
                DropTaggedIncinerateBackItem(world, slot, cold);

            var task = (CharacterTask)table.Next[slot].Task;
            if (!IsEligibleForWorkerUnload(world, res.Town, id, c, cold, slot, town))
            {
                if (_unloadRounds.Remove(id) || cold.Jobs.Any(j => j.Type == (TaskType)UnloadRow))
                    DropRow(world, slot, cold, UnloadRow);
                continue;
            }

            // Active walk to a Town Stock container to deposit clutter (driven via UnloadJobSource on cold.Jobs so AI fallback goals cannot preempt it).
            if (_unloadRounds.TryGetValue(id, out var round))
            {
                if (world.Buildings.Find(round.BoxId) is not { Complete: true, Destroyed: false } site
                    || world.Machines.Find(round.BoxId) is not { Closed: false, Storage: { } stock } box
                    || !IsTownStock(world, site) || IsArmory(site))
                {
                    _unloadRounds.Remove(id);
                    DropRow(world, slot, cold, UnloadRow);
                    DecisionSystem.Request(cold);
                    continue;
                }

                if (AtSiteStandSpot(world, slot, site))
                {
                    CollectWorkerClutter(world, id, cold, inv, town, _clutterScratch, round.IncludeJobInputs);
                    int moved = 0;
                    for (int i = 0; i < _clutterScratch.Count; i++)
                    {
                        var (container, item) = _clutterScratch[i];
                        if (!BoxAcceptsWorkerItem(box, item)) continue;
                        moved += ItemMoves.Move(container, item, item.Quantity, stock, Carried);
                    }
                    if (moved > 0)
                    {
                        world.Machines.Touch();
                        Log($"{cold.Name}: stored {moved} unneeded item unit(s) in {site.Name} ({site.Id})");
                    }
                    CompactMainGrid(inv);
                    _unloadRounds.Remove(id);
                    DropRow(world, slot, cold, UnloadRow);
                    DecisionSystem.Request(cold);
                    continue;
                }

                bool runningUnload = cold.Running is { Row: (TaskType)UnloadRow };
                if (runningUnload)
                {
                    round.LastActiveTick = world.Tick;
                    if (task != CharacterTask.GoTo) DecisionSystem.Request(world, slot);
                }
                else if (world.Tick - round.LastActiveTick > PreemptedRoundTicks)
                {
                    _unloadRounds.Remove(id);
                    DropRow(world, slot, cold, UnloadRow);
                    continue;
                }

                if ((runningUnload && cold.PathFailed) || (round.WalkStarted > 0 && world.Tick - round.WalkStarted > round.WalkLimit))
                {
                    _unloadBoxSkip[(id, round.BoxId)] = world.Tick + TidySkipTicks;
                    _unloadRounds.Remove(id);
                    DropRow(world, slot, cold, UnloadRow);
                    DecisionSystem.Request(cold);
                    continue;
                }

                if (!cold.Jobs.Any(j => j.Type == (TaskType)UnloadRow))
                    EnsureUnloadJobInList(world, c, cold);
                continue;
            }

            if (cold.Jobs.Any(j => j.Type == (TaskType)UnloadRow))
                DropRow(world, slot, cold, UnloadRow);

            // Arbiter already verified no higher-priority band or active haul/service round is running.
            bool onIdleRest = cold.Running is { Row: (TaskType)IdleRestRow or (TaskType)RestRow }
                || (cold.Running is { Row: (TaskType)VisitorSitRow } && !OnErrand(id));

            bool hasJobs = cold.Jobs.Count > 0 && (cold.Orders & CharacterOrders.Jobs) != 0;
            bool spaceBlocked = hasJobs && NeedsWorkRoom(world, cold, inv);
            if (spaceBlocked && CompactMainGrid(inv))
            {
                spaceBlocked = NeedsWorkRoom(world, cold, inv);
                if (!spaceBlocked)
                {
                    if (onIdleRest) TaskStart.End(world, slot, TaskEnd.Done);
                    DecisionSystem.Request(cold);
                    continue;
                }
            }

            bool includeInputs = false;
            CollectWorkerClutter(world, id, cold, inv, town, _clutterScratch, includeJobInputs: false);
            if (_clutterScratch.Count == 0 && spaceBlocked)
            {
                includeInputs = true;
                CollectWorkerClutter(world, id, cold, inv, town, _clutterScratch, includeJobInputs: true);
            }
            if (_clutterScratch.Count == 0) continue;

            // Find the first Town Stock box that accepts any unneeded item.
            string? targetBox = null;
            for (int i = 0; i < _clutterScratch.Count; i++)
            {
                if (FindTidyBoxForWorker(world, town.Number, id, _clutterScratch[i].Item) is { } foundBox)
                {
                    targetBox = foundBox;
                    break;
                }
            }

            if (targetBox is not null && world.Buildings.Find(targetBox) is { } boxSite)
            {
                if (onIdleRest) TaskStart.End(world, slot, TaskEnd.Done);
                var at = table.Next[slot].Position;
                float dist = Vector2.Distance(new(at.X, at.Z), new(boxSite.Position.X, boxSite.Position.Z));
                _unloadRounds[id] = new WorkerUnloadRound
                {
                    BoxId = targetBox,
                    WalkStarted = world.Tick,
                    LastActiveTick = world.Tick,
                    WalkLimit = TidyWalkTimeoutTicks + (long)(dist * TidyTicksPerUnit),
                    IncludeJobInputs = includeInputs,
                };
                EnsureUnloadJobInList(world, c, cold);
                continue;
            }

            // No Town Stock container accepts or has room for the unneeded items: only drop main-grid clutter when a worker is genuinely space-blocked.
            if (!spaceBlocked || IsGuard(id)) continue;

            if (onIdleRest) TaskStart.End(world, slot, TaskEnd.Done);
            var dropPos = table.Next[slot].Position;
            int dropped = 0;
            List<string>? droppedNames = null;
            for (int i = 0; i < _clutterScratch.Count; i++)
            {
                var (container, item) = _clutterScratch[i];
                if (!ReferenceEquals(container, inv) || !inv.Items.Contains(item)) continue;
                inv.Remove(item);
                world.GroundItems.Place(item, dropPos, 0f, null, town.Owner);
                dropped++;
                (droppedNames ??= []).Add(item.Name);
                // When clearing job inputs only because of a space deadlock, stop dropping as soon as the work item fits.
                if (includeInputs)
                {
                    CompactMainGrid(inv);
                    if (!NeedsWorkRoom(world, cold, inv)) break;
                }
            }
            if (dropped > 0)
            {
                CompactMainGrid(inv);
                DecisionSystem.Request(cold);
                if (!_unloadDropLog.TryGetValue(id, out long nextLog) || nextLog <= world.Tick)
                {
                    _unloadDropLog[id] = world.Tick + 1800;
                    Log($"{cold.Name}: dropped {dropped} unneeded item(s) ({string.Join(", ", droppedNames!)}) because no town stock had room");
                }
            }
        }
    }

    /// <summary>
    /// Hunger threshold below which an organic resident yields any resting/strolling so Kenshi's eating goal (<c>AquireFoodAtHomebase</c>, 2.4)
    /// and porters always take priority over sitting on chairs.
    /// </summary>
    const float EatBeforeRestBelow = 2.4f;

    /// <summary>
    /// Urgent medical, rescue, and active town-service rows that stay ahead of <see cref="UnloadRow"/>. Routine work (machines, hauling,
    /// turrets, building, standing post, gate duty, resting) runs after <see cref="UnloadRow"/> so unneeded clutter is offloaded first.
    /// </summary>
    static bool IsHigherPriorityThanUnload(TaskType type) => type is
        TaskType.JobMedic or TaskType.JobRepairRobot or TaskType.FindAndRescueIfTheresBeds or TaskType.FindBedAndPutIn
        or TaskType.Bodyguard or TaskType.StayCloseToTarget
        or (TaskType)RunnerRow or (TaskType)JailorRow or (TaskType)BeastHandlerRow or (TaskType)ButcherRow or (TaskType)IncinerateRow or (TaskType)StewardRow;

    /// <summary>
    /// Ensures <see cref="UnloadRow"/> sits in <paramref name="cold"/>'s job list ahead of routine work (after urgent/service duties only),
    /// moving it with <see cref="MoveJob"/> so any currently running job index stays valid.
    /// </summary>
    void EnsureUnloadJobInList(World world, CharacterId c, CharacterCold cold)
    {
        int idx = 0;
        while (idx < cold.Jobs.Count && IsHigherPriorityThanUnload(cold.Jobs[idx].Type)) idx++;

        int cur = cold.Jobs.FindIndex(j => j.Type == (TaskType)UnloadRow);
        if (cur < 0)
        {
            cold.Jobs.Add(new PermaJob((TaskType)UnloadRow, ""));
            cur = cold.Jobs.Count - 1;
        }
        if (cur > idx)
            SendProductionForChar(world, c, new MoveJob(c, cur, idx) { Tick = world.Tick });
        cold.Orders |= CharacterOrders.Jobs;
        DecisionSystem.Request(cold);
    }

    /// <summary>
    /// Whether organic resident <paramref name="id"/> needs to eat (actively on an eating break or hunger below 2.4 with an empty stomach),
    /// so both explicit <see cref="RestRow"/> and automatic <see cref="IdleRestRow"/> immediately step aside for meals.
    /// </summary>
    bool NeedsToEatForRest(CharacterCold cold, ulong id)
    {
        if (IsRobot(cold) || cold.Medical is not { Dead: false } med) return false;
        if (_pay.TryGetValue(id, out var pay) && pay.Eating) return true;
        return med.Hunger < EatBeforeRestBelow && med.Fed <= 0;
    }

    /// <summary>
    /// Whether an idle/resting resident needs work room or carries unneeded clutter that <see cref="StepWorkerUnload"/> can immediately store or
    /// drop (real list jobs already preempt <see cref="IdleRestRow"/> directly through <see cref="DecisionSystem"/>).
    /// </summary>
    bool ShouldLeaveIdleForWork(World world, int slot, string townKey, ulong id, CharacterCold cold, PlayerTown town)
    {
        var c = world.Characters.IdOf(slot);
        if (cold.Inventory is { } inv && IsEligibleForWorkerUnload(world, townKey, id, c, cold, slot, town))
        {
            bool hasJobs = cold.Jobs.Count > 0 && (cold.Orders & CharacterOrders.Jobs) != 0;
            if (hasJobs && NeedsWorkRoom(world, cold, inv)) return true;
            CollectWorkerClutter(world, id, cold, inv, town, _clutterScratch, includeJobInputs: false);
            if (_clutterScratch.Count > 0)
            {
                for (int i = 0; i < _clutterScratch.Count; i++)
                    if (FindTidyBoxForWorker(world, town.Number, id, _clutterScratch[i].Item) is not null)
                        return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Complete, standing, non-work-post chair seating furniture (<see cref="SeatRecords"/>) in <paramref name="town"/> (chairs, stools, benches,
    /// sitting pillows in homes, public lounges, unlocked town buildings, or outdoors; excludes thrones). Cached once per tick per town and sorted deterministically.
    /// </summary>
    List<BuildSite> TownSeatCandidates(World world, PlayerTown town)
    {
        if (_townSeatsTick != world.Tick)
        {
            _townSeatsTick = world.Tick;
            _townSeatsByTown.Clear();
        }
        if (_townSeatsByTown.TryGetValue(town.Number, out var cached)) return cached;

        var list = new List<BuildSite>();
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (!site.Public || !SeatRecords.Contains(site.Record) || _cosmeticPosts.Contains(site.Id)) continue;
            if (site.Parent is not null)
            {
                if (FindParentSiteOrShell(world, site) is not { Complete: true, Destroyed: false, Ruined: false } parent) continue;
                if (world.Fixtures.AllDoorsLocked(parent.Id)) continue;
            }
            list.Add(site);
        }
        list.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        _townSeatsByTown[town.Number] = list;
        return list;
    }

    /// <summary>
    /// Validates that <paramref name="seatId"/> is still an available non-work-post seat in <paramref name="town"/> (not dismantled, locked,
    /// privatized, or marked as a cosmetic work post).
    /// </summary>
    bool IsSeatStillValidForRest(World world, PlayerTown town, string seatId)
    {
        if (_cosmeticPosts.Contains(seatId)) return false;
        if (world.Buildings.Find(seatId) is not { Complete: true, Destroyed: false, Public: true } site) return false;
        if (!SeatRecords.Contains(site.Record)) return false;
        if (site.Parent is not null)
        {
            if (FindParentSiteOrShell(world, site) is not { Complete: true, Destroyed: false, Ruined: false } parent) return false;
            return TownOf(world, parent) == town.Number && !world.Fixtures.AllDoorsLocked(parent.Id);
        }
        return TownOf(world, site) == town.Number;
    }

    /// <summary>
    /// Finds a free, reachable seat in <paramref name="town"/> for resident <paramref name="res"/>, preferring seats in their own home,
    /// public buildings, or outdoors before other unlocked private buildings, rotating deterministically so townspeople spread across chairs.
    /// </summary>
    BuildSite? FindTownSeatFor(World world, int slot, PlayerTown town, Resident res, ulong lid, ulong salt)
    {
        if (_production is null || world.Characters.Phase == TablePhase.Parallel) return null;
        var candidates = TownSeatCandidates(world, town);
        if (candidates.Count == 0) return null;

        int start = (int)(Rng.Hash(world.Seed, lid, RollPurpose, 0x5EA7u ^ salt) % (ulong)candidates.Count);
        BuildSite? fallback = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var site = candidates[(start + i) % candidates.Count];
            if (_production.CanSit(world, slot, site.Id) != SeatAnswer.Seated) continue;

            bool preferred = site.Parent is null
                || ResolveCanonicalParentKey(world, site) == res.Home
                || FindParentSiteOrShell(world, site) is { Public: true };
            if (preferred) return site;
            fallback ??= site;
        }
        return fallback;
    }

    /// <summary>
    /// Chooser job source for <see cref="RestRow"/> (<see cref="CustomDutyKind.Rest"/>): mandates sitting on a free chair in town at its exact
    /// priority slot in the custom job's duty list. Higher-priority jobs preempt it automatically when work appears.
    /// </summary>
    sealed class RestJobSource(FiefdomSystem system) : IJobSource
    {
        public DecisionCheck CanRun(World world, int slot, int jobIndex)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { LastingId.IsNone: false, Medical: { Incapacitated: false, Crawling: false }, IsImprisoned: false, InCombat: false, Fleeing: false } cold)
                return DecisionCheck.No("unavailable");
            if (!cold.Carrying.IsNone || !cold.CarriedBy.IsNone || Orders.Holding(cold)) return DecisionCheck.No("busy");

            ulong lid = cold.LastingId.Value;
            var cid = table.IdOf(slot);
            if (!system._residents.TryGetValue(lid, out var res)
                || system._musterActive.ContainsKey(cid)
                || HasRow(cold, MusterRow))
                return DecisionCheck.No("not available");
            if (system.NeedsToEatForRest(cold, lid))
                return DecisionCheck.No("needs to eat");
            if (system._unloadRounds.ContainsKey(lid))
                return DecisionCheck.No("clearing items");
            if (system._kitTrips.ContainsKey(lid))
                return DecisionCheck.No("fetching kit");
            if (cold.Inventory is { } rinv && system.NeedsWorkRoom(world, cold, rinv))
                return DecisionCheck.No("needs work room");
            if (system.FindTown(world, res.Town) is not { } town) return DecisionCheck.No("no town");

            if (cold.Running is { Row: (TaskType)RestRow, Source: TaskSource.Job } run
                && run.Job == jobIndex
                && table.Next[slot].Task == (byte)CharacterTask.Operate
                && !string.IsNullOrEmpty(cold.OperateSite))
            {
                if (cold.PathFailed || !system.IsSeatStillValidForRest(world, town, cold.OperateSite))
                    return DecisionCheck.No("seat gone");
                return DecisionCheck.Runs;
            }

            if (table.Phase == TablePhase.Parallel) return DecisionCheck.No("serial only");
            return system.FindTownSeatFor(world, slot, town, res, lid, (ulong)(world.Tick / 300)) is not null
                ? DecisionCheck.Run
                : DecisionCheck.No("no free chair");
        }

        public void Start(World world, int slot, int jobIndex)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { LastingId.IsNone: false } cold) return;
            ulong lid = cold.LastingId.Value;
            if (!system._residents.TryGetValue(lid, out var res) || system.FindTown(world, res.Town) is not { } town) return;

            var seat = system.FindTownSeatFor(world, slot, town, res, lid, (ulong)(world.Tick / 300));
            if (seat is null) return;

            TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Operate, (TaskType)RestRow, TaskSource.Job)
            {
                Job = jobIndex,
                Site = seat.Id,
            });
        }

        public void Stop(World world, int slot, int jobIndex)
        {
            if (world.Characters.Cold(slot) is { Running.Row: (TaskType)RestRow })
                TaskStart.End(world, slot, TaskEnd.Stopped);
        }
    }

    /// <summary>
    /// Whether resident <paramref name="id"/> is currently scheduled on shift for a work post, custom job, or guard duty (used so lowest-priority
    /// idle life lets off-shift organic residents sleep in bed during night hours).
    /// </summary>
    bool ResidentOnShiftNow(World world, ulong id, string townKey)
    {
        double now = world.GameHours;
        if (_customJobHolders.TryGetValue(id, out var jid) && _customJobs.TryGetValue(jid, out var def))
            return OnShiftFor(world, id, CustomJobShiftOf(def, id), now, healthyAndFed: true);
        if (_holders.TryGetValue(id, out var h))
            return OnShiftFor(world, id, h.Shift, now, healthyAndFed: true);
        if (IsGuard(id))
            return GuardOnShift(world, townKey, id);
        return false;
    }

    /// <summary>
    /// Ends an active <see cref="IdleRestRow"/> sit or stroll cleanly when the resident becomes busy, hungry, mustered, or goes to bed.
    /// </summary>
    static void StopIdleLife(World world, int slot, CharacterCold cold)
    {
        if (cold.Running is { Row: (TaskType)IdleRestRow })
            TaskStart.End(world, slot, TaskEnd.Done);
    }

    /// <summary>
    /// Lowest-priority idle life for all townspeople (workers whose machines/jobs have nothing to do right now, and unassigned residents): after
    /// a brief idle grace period (12s for on-shift workers with jobs, during which their jobs are re-checked) on a per-resident staggered
    /// schedule, idle residents naturally alternate between resting on free chairs in town and strolling around town. Started with
    /// <see cref="TaskSource.Job"/> (Job = -1) so <see cref="DecisionSystem.GoalsComeFirst"/> stays true and any real job, order, combat,
    /// hunger, or sleep goal preempts it immediately on the very next think turn.
    /// </summary>
    void StepIdleLife(World world)
    {
        if (_production is null || _residents.Count == 0) return;

        if (_idleSince.Count > _residents.Count)
        {
            foreach (ulong stale in _idleSince.Keys.Where(k => !_residents.ContainsKey(k)).ToList())
                _idleSince.Remove(stale);
        }

        var table = world.Characters;
        long nowTick = world.Tick;
        bool nightBeds = InCivilianBedHours(world);

        foreach (var (id, res) in _residents)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive)
            {
                _idleSince.Remove(id);
                continue;
            }
            if (table.Cold(slot) is not { } cold || !IsHumanMember(world, cold)) continue;

            if (FindTown(world, res.Town) is not { } town || !CanRunIdleLife(world, res.Town, id, c, slot, cold, town))
            {
                _idleSince.Remove(id);
                StopIdleLife(world, slot, cold);
                continue;
            }

            if (nightBeds && !IsRobot(cold) && !ResidentOnShiftNow(world, id, res.Town))
            {
                _idleSince.Remove(id);
                StopIdleLife(world, slot, cold);
                continue;
            }

            var task = (CharacterTask)table.Next[slot].Task;

            bool hasWorkJobs = cold.Jobs.Count > 0 && (cold.Orders & CharacterOrders.Jobs) != 0 && ResidentOnShiftNow(world, id, res.Town);
            long stagger = (long)(Rng.Hash(world.Seed, id, RollPurpose, 0x1D11u) % 180);
            long phased = nowTick + stagger;

            if (cold.Running is { Row: (TaskType)IdleRestRow })
            {
                _idleSince.Remove(id);
                // Stroll finished (arrived at target), seat disappeared/locked, work/clutter needs attention, or 30s rest window rolled over: end cleanly.
                bool arrived = task == CharacterTask.Idle;
                bool badSeat = task == CharacterTask.Operate
                    && (string.IsNullOrEmpty(cold.OperateSite) || !IsSeatStillValidForRest(world, town, cold.OperateSite));
                bool windowOver = phased % 900 < SettlerEvery;
                bool workWaiting = ShouldLeaveIdleForWork(world, slot, res.Town, id, cold, town);
                if (arrived || badSeat || windowOver || cold.PathFailed || workWaiting)
                {
                    TaskStart.End(world, slot, TaskEnd.Done);
                    if (workWaiting) DecisionSystem.Request(cold);
                }
                else if (hasWorkJobs && nowTick % 90 == 0)
                {
                    DecisionSystem.Request(cold);
                }
                continue;
            }

            if (task != CharacterTask.Idle || cold.Replan)
            {
                _idleSince.Remove(id);
                continue;
            }

            if (ShouldLeaveIdleForWork(world, slot, res.Town, id, cold, town))
            {
                _idleSince.Remove(id);
                DecisionSystem.Request(cold);
                continue;
            }

            if (!_idleSince.TryGetValue(id, out long sinceIdle))
            {
                _idleSince[id] = nowTick;
                continue;
            }
            long idleTicks = nowTick - sinceIdle;
            if (hasWorkJobs)
            {
                // Ask the decision system to re-check all jobs (hauling, machines, porters) before treating an on-shift worker as truly idle.
                if (idleTicks >= 90 && idleTicks < 120)
                    DecisionSystem.Request(cold);
                if (idleTicks < 360) continue;
            }

            // Deterministic 6-second staggered beat: gives normal job transitions and AI pauses room before stepping in.
            if (phased % 180 >= SettlerEvery) continue;

            _idleSince.Remove(id);
            long win = phased / 180;
            ulong roll = Rng.Hash(world.Seed, id, RollPurpose, 0x1D1Eu ^ (ulong)win);
            bool preferSit = (win & 1) == 0 || (roll % 100) < 65;

            if (preferSit && FindTownSeatFor(world, slot, town, res, id, roll) is { } seat
                && _production.SitOn(world, slot, seat.Id, (TaskType)IdleRestRow, TaskSource.Job) == SeatAnswer.Seated)
            {
                continue;
            }

            if (PickTownStrollPoint(world, town, roll) is { } spot)
                TaskStart.Walk(world, slot, spot, SpeedMode.Walk, (TaskType)IdleRestRow, TaskSource.Job);
        }
    }

    /// <summary>
    /// Cached per-tick list of complete unlocked interior building positions inside <paramref name="town"/> (excluding perimeter gates),
    /// sorted deterministically by site id.
    /// </summary>
    List<Vector3> TownStrollAnchors(World world, PlayerTown town)
    {
        if (_townStrollTick != world.Tick)
        {
            _townStrollTick = world.Tick;
            _townStrollByTown.Clear();
        }
        if (_townStrollByTown.TryGetValue(town.Number, out var cached)) return cached;

        var sites = new List<BuildSite>();
        if (IsCityProperty(town))
        {
            var rt = EnsureCityPropertyRuntime(world);
            string? firstHostKey = null;
            Vector3? firstOwnedPos = null;
            for (int i = 0; i < rt.OwnedHosts.Count; i++)
            {
                var h = rt.OwnedHosts[i];
                if (h.TownNumber != town.Number) continue;
                if (firstHostKey is null || StringComparer.Ordinal.Compare(h.HostKey, firstHostKey) < 0)
                {
                    firstHostKey = h.HostKey;
                    firstOwnedPos = h.Pos;
                }
                if (FindSiteOrShell(world, h.HostKey) is not { Ruined: false, Destroyed: false } hostSite) continue;
                if (world.Fixtures.AllDoorsLocked(hostSite.Id)) continue;
                sites.Add(hostSite);
            }
            sites.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            var cityList = new List<Vector3>(sites.Count > 0 ? sites.Count : (firstOwnedPos.HasValue ? 1 : 0));
            foreach (var s in sites) cityList.Add(s.Position);
            if (cityList.Count == 0 && firstOwnedPos is { } fallbackPos) cityList.Add(fallbackPos);
            _townStrollByTown[town.Number] = cityList;
            return cityList;
        }
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (site.Ruined || site.Parent is not null || world.Fixtures.AllDoorsLocked(site.Id)) continue;
            if (RuleRecords.Contains(site.Record) && !GateRecords.Contains(site.Record))
                sites.Add(site);
        }
        sites.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        var list = new List<Vector3>(sites.Count);
        foreach (var s in sites) list.Add(s.Position);
        _townStrollByTown[town.Number] = list;
        return list;
    }

    /// <summary>
    /// Picks a deterministic horizontal stroll point inside <paramref name="town"/> near one of its complete unlocked buildings (or town center)
    /// so idle townspeople wander naturally through the settlement with ground elevation resolved by the movement system.
    /// </summary>
    Vector2? PickTownStrollPoint(World world, PlayerTown town, ulong roll)
    {
        var stops = TownStrollAnchors(world, town);
        Vector3 anchor = stops.Count > 0 ? stops[(int)(roll % (ulong)stops.Count)] : town.Position;
        float angle = ((roll >> 8) % 360) * (MathF.PI / 180f);
        float radius = 10f + ((roll >> 16) % 18);
        return new Vector2(anchor.X + MathF.Cos(angle) * radius, anchor.Z + MathF.Sin(angle) * radius);
    }

    #endregion

    void StepCustomGuardDuties(World world, PlayerTown town, Resident res, CustomJobDef def, ulong id, CharacterId c, int slot, CharacterCold cold, bool on)
    {
        bool hasGate = false;
        string gateSiteId = "";
        bool hasPatrol = false;
        foreach (var d in def.Duties)
        {
            if (d.Kind == CustomDutyKind.GuardGate && !string.IsNullOrEmpty(d.Site) && !hasGate)
            {
                hasGate = true;
                gateSiteId = d.Site;
            }
            else if (d.Kind == CustomDutyKind.TownPatrol) hasPatrol = true;
        }
        if (!hasGate && !hasPatrol && !def.EffectiveGuardClass) return;

        if (!_mustered.ContainsKey(res.Town) && !IsCityProperty(town) && !StoppedUnpaid(id, PayOf(id).Unpaid)
            && _bedHealing.ContainsKey(id) && !TooHurtToMuster(cold))
        {
            if (!_customFightCache.TryGetValue(res.Town, out bool inFight))
                _customFightCache[res.Town] = inFight = TownInActiveFight(world, town, TownOf(res.Town));
            if (inFight)
                WakeForDuty(world, c, slot, cold, id, clearPatrolWalk: true, allowWakeHealing: true);
        }

        bool busy = !CanStartAssignedDuty(world, res.Town, id, c, slot, cold, allowWakeFromBedOrder: true);

        if (!on && def.EffectiveGuardClass)
        {
            _gatePostActive.Remove(id);
            _gateRetry.Remove(id);
            if (HasRow(cold, GateGuardRow)) DropGateGuardJob(world, slot, cold);
            if (!busy)
            {
                if (!_customFightCache.TryGetValue(res.Town, out bool inFight))
                    _customFightCache[res.Town] = inFight = TownInActiveFight(world, town, TownOf(res.Town));
                if (inFight)
                    WakeForDuty(world, c, slot, cold, id, clearPatrolWalk: true, allowWakeHealing: true);
                else if (world.Tick % 120 == 0)
                    SendGuardOffShift(world, c, slot, id, cold, res.Home, _customBedCache);
            }
            return;
        }

        if (hasGate)
        {
            if (!on || busy)
            {
                _gatePostActive.Remove(id);
                _gateRetry.Remove(id);
                if (HasRow(cold, GateGuardRow)) DropGateGuardJob(world, slot, cold);
                return;
            }
            if (world.Buildings.Find(gateSiteId) is not { Complete: true, Destroyed: false, Ruined: false, Dismantling: false } gateSite
                || !GateRecords.Contains(gateSite.Record))
            {
                _gatePostActive.Remove(id);
                _gateRetry.Remove(id);
                if (HasRow(cold, GateGuardRow)) DropGateGuardJob(world, slot, cold);
            }
            else
            {
                // Honor the 4-guard inside flanking cap per gate (counting dedicated gate guards + custom gate guards).
                int rank = 0;
                foreach (var (gid, gg) in _gateGuards)
                    if (gg.Gate == gateSiteId) rank++;
                foreach (var (cid, _) in _customJobHolders)
                {
                    if (cid == id) break;
                    if (HasCustomDuty(cid, CustomDutyKind.GuardGate, gateSiteId)) rank++;
                }
                if (rank < EffectiveGatePlaces(res.Town, gateSiteId))
                {
                    if (world.Tick % 150 == 0)
                    {
                        bool? fightRef = _customFightCache.TryGetValue(res.Town, out bool cachedFight) ? cachedFight : null;
                        if (TryUnstuckGuard(world, town, id, c, slot, cold, res.Home, gateSiteId)) return;
                        if (HandleGuardWeatherShelter(world, town, TownOf(res.Town), id, c, slot, cold, res.Home, ref fightRef, isGateGuard: true))
                        {
                            if (fightRef is { } fval) _customFightCache[res.Town] = fval;
                            return;
                        }
                        if (fightRef is { } fval2) _customFightCache[res.Town] = fval2;
                    }
                    var (spot, outYaw) = (world.Tick % 150 == 0 || !_gatePostActive.TryGetValue(id, out var existing))
                        ? ComputeGateRankPost(world, town, gateSite, rank)
                        : existing;
                    StepUnifiedGateGuardPost(world, id, slot, cold, gateSiteId, spot, outYaw, insertAtTop: false, woke: false);
                    return;
                }
                _gatePostActive.Remove(id);
                _gateRetry.Remove(id);
                if (HasRow(cold, GateGuardRow)) DropGateGuardJob(world, slot, cold);
            }
        }

        if (hasPatrol && on && !busy && world.Tick % 120 == 0)
        {
            bool? fightRef = _customFightCache.TryGetValue(res.Town, out bool cachedFight) ? cachedFight : null;
            if (TryUnstuckGuard(world, town, id, c, slot, cold, res.Home)) return;
            if (HandleGuardWeatherShelter(world, town, TownOf(res.Town), id, c, slot, cold, res.Home, ref fightRef, isGateGuard: false))
            {
                if (fightRef is { } fval) _customFightCache[res.Town] = fval;
                return;
            }
            if (fightRef is { } fval2) _customFightCache[res.Town] = fval2;
            StepUnifiedPatrolWalk(world, town, id, c, slot, useStepCounter: false);
        }
    }

    static (Vector3 Spot, float OutYaw) ComputeGateRankPost(World world, PlayerTown town, BuildSite gateSite, int rank)
    {
        var (spots, outDir) = GateFlankSpots(world, town, gateSite);
        return (spots[rank], MathF.Atan2(outDir.X, outDir.Y));
    }

    /// <summary>
    /// Pays all custom job holders at day change through <see cref="TryPayRoleWage"/>.
    /// </summary>
    void PayCustomJobs(World world)
    {
        if (_customJobHolders.Count == 0) return;

        foreach (var (id, jobId) in _customJobHolders.ToList())
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !_residents.TryGetValue(id, out var res)) continue;
            if (!ShouldFiefdomPay(world, id) || IsResidentAwayCaptured(world, id, res.Town)) continue;

            if (!_pay.TryGetValue(id, out var pay)) _pay[id] = pay = new PayState();
            long baseWage;
            if (def.EffectiveGuardClass)
            {
                baseWage = GuardDailyWageOf(res.Town);
            }
            else
            {
                int shifts = (pay.Worked & 1) + ((pay.Worked >> 1) & 1);
                if (shifts == 0)
                {
                    if (pay.Unpaid == 0) continue;
                    shifts = 1;
                }
                baseWage = CustomJobShiftWage(def) * shifts;
            }
            pay.Worked = 0;

            var c = world.LastingIds.Find(new LastingId(id));
            Squad? sq = !c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold
                && world.Squads.Find(cold.SquadId) is { OwnPurse: true } ownSq ? ownSq : null;
            bool wasUnpaid = pay.Unpaid > 0;
            bool paid = TryPayRoleWage(world, id, res.Town, baseWage, pay, sq, out _, out bool leave);
            if (paid)
            {
                if (wasUnpaid && pay.Unpaid == 0)
                    TownOf(res.Town).Tell(world.GameHours, $"{res.Name} was paid and is back on {def.Name}");
                continue;
            }

            if (leave)
            {
                TownOf(res.Town).Tell(world.GameHours, $"{res.Name} left town after going unpaid ({def.Name})");
                StopCustomJob(world, id);
                _pay.Remove(id);
                if (!c.IsNone) Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid))
            {
                TownOf(res.Town).Tell(world.GameHours, $"{res.Name} went unpaid and stopped working ({def.Name})");
            }
        }
    }

    /// <summary>
    /// Prunes dismantled or destroyed building duties from custom jobs (with a town news line) without deleting the custom job itself.
    /// </summary>
    void PruneCustomJobs(World world)
    {
        foreach (var def in _customJobs.Values)
        {
            var defTown = FindTown(world, def.Town);
            _customDutyPruneScratch.Clear();
            for (int i = 0; i < def.Duties.Count; i++)
            {
                var d = def.Duties[i];
                if (!d.NeedsSite) continue;
                if (d.Kind == CustomDutyKind.OperateMachine && ProductionSystem.IsNatural(d.Site) && _production is not null)
                {
                    string canon = EngineHooks.CanonicalSiteId(_production, world, d.Site);
                    if (!string.Equals(canon, d.Site, StringComparison.Ordinal))
                        def.Duties[i] = d = d with { Site = canon };
                }
                bool missing = d.Kind == CustomDutyKind.OperateMachine && ProductionSystem.IsNatural(d.Site)
                    ? (world.Machines.Find(d.Site) is null && (_production is null || EngineHooks.ResolveNaturalSite(_production, d.Site) is null))
                      || (defTown is not null && !TryMakeNaturalSite(world, d.Site, defTown, out _))
                    : d.Kind == CustomDutyKind.OperateMachine && ProductionSystem.IsTownWork(d.Site)
                        ? (_cityProperties.TryGetValue(def.Town, out var cpEntry)
                            ? (cpEntry.Active && (!TownOf(def.Town).PublicTownJobs
                                || (!IsCityPropertyHostUnregistered(world, def.Town)
                                    && (defTown is null || PostAt(world, defTown.Number, d.Site) is null))))
                            : true)
                    : world.Buildings.Find(d.Site) is not { } bsite
                      || bsite.Dismantling
                      || (d.Kind == CustomDutyKind.GuardGate && (bsite.Destroyed || bsite.Ruined || !GateRecords.Contains(bsite.Record)))
                      || (d.Kind == CustomDutyKind.OperateMachine && defTown is not null && !IsCityProperty(defTown)
                          && string.IsNullOrEmpty(bsite.Parent) && bsite.Town > 0 && bsite.Town != defTown.Number);
                if (missing)
                    _customDutyPruneScratch.Add(i);
            }
            if (_customDutyPruneScratch.Count == 0) continue;

            int nonGateCount = 0;
            int missingCount = 0;
            bool wasGuard = def.EffectiveGuardClass;
            for (int k = _customDutyPruneScratch.Count - 1; k >= 0; k--)
            {
                var removed = def.Duties[_customDutyPruneScratch[k]];
                if (removed.Kind == CustomDutyKind.GuardGate && world.Buildings.Find(removed.Site) is { } standingGate && !GateRecords.Contains(standingGate.Record))
                    nonGateCount++;
                else
                    missingCount++;
                def.Duties.RemoveAt(_customDutyPruneScratch[k]);
                CleanupRemovedDuty(world, def, removed);
            }
            if (missingCount > 0)
                TownOf(def.Town).Tell(world.GameHours, $"{def.Name}: removed {missingCount} dismantled building duty");
            if (nonGateCount > 0)
                TownOf(def.Town).Tell(world.GameHours, $"{def.Name}: removed {nonGateCount} Guard gate duty on a non-gate structure");
            if (wasGuard != def.EffectiveGuardClass) SyncCustomJobGuardSquads(world, def, def.EffectiveGuardClass);
            _dirty = true;
        }
    }

    #endregion

    #region Custom jobs persistence & hash

    void ClearCustomJobState()
    {
        _customJobs.Clear();
        _customJobHolders.Clear();
    }

    void WriteCustomJobs(BinaryWriter w)
    {
        w.Write(_customJobs.Count);
        foreach (var def in _customJobs.Values) def.Write(w);

        w.Write(_customJobHolders.Count);
        foreach (var (rid, jid) in _customJobHolders)
        {
            w.Write(rid);
            w.Write(jid);
        }
    }

    void ReadCustomJobs(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            var def = CustomJobDef.Read(r);
            _customJobs[def.Id] = def;
        }
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong rid = r.ReadUInt64();
            string jid = r.ReadString();
            _customJobHolders[rid] = jid;
        }
    }

    void HashCustomJobs(ref StateHasher hasher)
    {
        foreach (var def in _customJobs.Values) def.Hash(ref hasher);
        foreach (var (rid, jid) in _customJobHolders)
        {
            hasher.Add(rid);
            hasher.Add(Rng.StableHash(jid) + 1250);
        }
    }

    #endregion
}
