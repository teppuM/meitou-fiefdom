using System.IO;
using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    #region Custom jobs state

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
    readonly Dictionary<string, List<Meitou.Simulation.Locks.Fixture>> _customBedCache = new(StringComparer.Ordinal);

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
            return FiefdomSettings.Current.GuardWagePerDay;
        int defaultShift = FiefdomSettings.Current.WagePerShift;
        var hours = HoursOf(def.Town, CustomJobLine + def.Id);
        int shifts = hours is Hours.Day or Hours.Night or Hours.TwoShifts ? 1 : 2;
        return (long)defaultShift * shifts;
    }

    /// <summary>
    /// Automatic fair per-shift wage for a non-guard custom job.
    /// </summary>
    long CustomJobShiftWage(CustomJobDef def) => FiefdomSettings.Current.WagePerShift;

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
    /// Human-readable label for a custom duty in <paramref name="world"/>.
    /// </summary>
    string DutyLabel(World world, CustomDuty d)
    {
        if (!d.NeedsSite) return CustomDuty.TownWideLabel(d.Kind);
        string siteName = world.Buildings.Find(d.Site) is { } s ? EngineHooks.SiteDisplayName(s) : "missing building";
        return d.Kind switch
        {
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
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;

        string id = $"cj{++_serial}";
        string name = string.IsNullOrWhiteSpace(cmd.Name) ? $"Custom job {_customJobs.Count + 1}" : cmd.Name.Trim();
        var def = new CustomJobDef { Id = id, Town = key, Name = name };
        PopulateBaselineDuties(world, town, def, cmd.BaselineKey);

        _customJobs[id] = def;
        _dirty = true;
        TownOf(key).Tell(world.GameHours, $"Created custom job: {def.Name}");
        Log($"{town.Name}: created custom job {def.Id} ({def.Name}) with {def.Duties.Count} duties (baseline '{cmd.BaselineKey}')");
    }

    void PopulateBaselineDuties(World world, PlayerTown town, CustomJobDef def, string baselineKey)
    {
        if (string.IsNullOrEmpty(baselineKey)) return;

        switch (baselineKey)
        {
            case "porter":
                def.Duties.Add(new CustomDuty(CustomDutyKind.DeliverMeals));
                def.Duties.Add(new CustomDuty(CustomDutyKind.TidyItems));
                return;
            case "jailor":
                def.Duties.Add(new CustomDuty(CustomDutyKind.Jailor));
                def.Duties.Add(new CustomDuty(CustomDutyKind.CorpseDisposal));
                return;
            case "patrol":
                def.GuardClass = true;
                def.Duties.Add(new CustomDuty(CustomDutyKind.TownPatrol));
                def.Duties.Add(new CustomDuty(CustomDutyKind.FirstAid));
                def.Duties.Add(new CustomDuty(CustomDutyKind.CorpseDisposal));
                return;
            case "captain":
                def.GuardClass = true;
                def.Duties.Add(new CustomDuty(CustomDutyKind.GuardCaptain));
                def.Duties.Add(new CustomDuty(CustomDutyKind.TownPatrol));
                def.Duties.Add(new CustomDuty(CustomDutyKind.FirstAid));
                return;
            case "warden":
                def.GuardClass = true;
                def.Duties.Add(new CustomDuty(CustomDutyKind.GuardCaptain));
                def.Duties.Add(new CustomDuty(CustomDutyKind.Jailor));
                def.Duties.Add(new CustomDuty(CustomDutyKind.TownPatrol));
                def.Duties.Add(new CustomDuty(CustomDutyKind.CorpseDisposal));
                return;
            case "handler":
                def.Duties.Add(new CustomDuty(CustomDutyKind.BeastHandler));
                return;
            case "steward":
                def.Capacity = 1;
                def.Duties.Add(new CustomDuty(CustomDutyKind.StewardDuties));
                return;
            case "medic":
                def.Duties.Add(new CustomDuty(CustomDutyKind.FirstAid));
                def.Duties.Add(new CustomDuty(CustomDutyKind.Robotics));
                def.Duties.Add(new CustomDuty(CustomDutyKind.Rescue));
                return;
            case "engineer":
                def.Duties.Add(new CustomDuty(CustomDutyKind.Engineer));
                def.Duties.Add(new CustomDuty(CustomDutyKind.TidyItems));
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
                else if (p.Kind == PostKind.Cosmetic) def.Duties.Add(new CustomDuty(CustomDutyKind.StandPost, postSite));
                else if (p.Kind == PostKind.Offer) def.Duties.Add(new CustomDuty(CustomDutyKind.ModOffer, postSite, p.Offer));
                return;
            }
            return;
        }

        if (baselineKey.StartsWith("copy:", StringComparison.Ordinal)
            && _customJobs.TryGetValue(baselineKey[5..], out var src))
        {
            def.Capacity = src.Capacity;
            def.GuardClass = src.GuardClass;
            def.StewardFills = src.StewardFills;
            foreach (var d in src.Duties)
            {
                // Keep town-wide duties always; keep building duties only if copying within the same town.
                if (!d.NeedsSite || src.Town == def.Town)
                    def.Duties.Add(d);
            }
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

    void ApplyAddCustomJobDuty(World world, AddCustomJobDuty cmd)
    {
        if (!_customJobs.TryGetValue(cmd.JobId, out var def)) return;
        var duty = new CustomDuty(cmd.Kind, cmd.Site ?? "", cmd.Offer);
        if (def.Duties.Contains(duty)) return;

        bool wasGuard = def.EffectiveGuardClass;
        def.Duties.Add(duty);
        bool nowGuard = def.EffectiveGuardClass;
        _dirty = true;
        if (wasGuard != nowGuard) SyncCustomJobGuardSquads(world, def, nowGuard);
        Log($"custom job {def.Id} ({def.Name}): added duty {DutyLabel(world, duty)}");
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
        Log($"custom job {def.Id} ({def.Name}): removed duty {DutyLabel(world, removed)}");
    }

    void CleanupRemovedDuty(World world, CustomJobDef def, CustomDuty removed)
    {
        bool stillHas = def.Duties.Any(d => d.Kind == removed.Kind);
        if (stillHas) return;
        var table = world.Characters;
        foreach (var (rid, jid) in _customJobHolders)
        {
            if (jid != def.Id) continue;
            var c = world.LastingIds.Find(new LastingId(rid));
            int slot = -1;
            bool resolved = !c.IsNone && table.TryResolveNext(c, out slot) && table.Cold(slot) is not null;
            var cold = resolved ? table.Cold(slot)! : null;
            switch (removed.Kind)
            {
                case CustomDutyKind.BeastHandler:
                    if (resolved && _handlerRounds.ContainsKey(rid)) EndHandlerRound(world, rid, slot, cold!);
                    _handlerRounds.Remove(rid);
                    if (cold is not null)
                        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                            if (cold.Jobs[i].Type == (TaskType)BeastHandlerRow) cold.Jobs.RemoveAt(i);
                    break;
                case CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems:
                    if (!def.Duties.Any(d => d.Kind is CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems))
                    {
                        _rounds.Remove(rid);
                        if (resolved) DropRunnerJob(world, c, slot, cold!);
                    }
                    break;
                case CustomDutyKind.Jailor:
                    _jailorRounds.Remove(rid);
                    if (cold is not null)
                    {
                        if (cold.Running is { Row: (TaskType)JailorRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
                            if (cold.Jobs[i].Type == (TaskType)JailorRow) cold.Jobs.RemoveAt(i);
                    }
                    break;
                case CustomDutyKind.GuardGate:
                    _gatePostActive.Remove(rid);
                    if (resolved) DropGateGuardJob(world, slot, cold!);
                    break;
                case CustomDutyKind.StewardDuties:
                    _stewardDuty.Remove(rid);
                    if (resolved) DropStewardJob(world, slot, cold!);
                    break;
                case CustomDutyKind.StandPost:
                    _cosmeticWalking.Remove(rid);
                    break;
            }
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
        if (_towns.TryGetValue(def.Town, out var state))
            state.JobUniforms.Remove(CustomJobLine + def.Id);
        _dirty = true;
        TownOf(def.Town).Tell(world.GameHours, $"Deleted custom job: {def.Name}");
        Log($"custom job {def.Id} ({def.Name}): deleted ({holders.Count} worker(s) returned to idle)");
    }

    void ApplyAddCustomJobWorker(World world, AddCustomJobWorker cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (!_customJobs.TryGetValue(cmd.JobId, out var def) || def.Town != key) return;
        if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) return;

        ulong id = cmd.Character.IsNone ? IdleResidents(world, key).FirstOrDefault() : ResidentLasting(world, cmd.Character);
        if (id == 0 || !_residents.TryGetValue(id, out var res) || res.Town != key || IsGuard(id)) return;

        AssignToCustomJob(world, town, def, id);
    }

    void ApplyRemoveCustomJobWorker(World world, RemoveCustomJobWorker cmd)
    {
        if (world.Buildings.FindTown(cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        if (!_customJobs.TryGetValue(cmd.JobId, out var def) || def.Town != key) return;

        ulong id = cmd.Character.IsNone
            ? _customJobHolders.Where(p => p.Value == def.Id).Select(p => p.Key).DefaultIfEmpty(0UL).Last()
            : ResidentLasting(world, cmd.Character);
        if (id == 0 || !_customJobHolders.TryGetValue(id, out var cur) || cur != def.Id) return;

        StopCustomJob(world, id);
        TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} left {def.Name}");
    }

    bool AssignToCustomJob(World world, PlayerTown town, CustomJobDef def, ulong id)
    {
        if (!_residents.TryGetValue(id, out var res) || res.Town != def.Town) return false;
        if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) return false;

        string? oldJobKey = JobUniformKeyOf(world, id);
        if (_holders.Remove(id)) DropGiven(world, id);
        StopRoles(world, id);

        _customJobHolders[id] = def.Id;
        if (oldJobKey is not null && oldJobKey != CustomJobLine + def.Id)
            HandInCurrentJobUniform(world, id, oldJobKey);

        if (def.EffectiveGuardClass)
            MoveCustomWorkerToGuardSquad(world, town, id);

        TownOf(def.Town).Tell(world.GameHours, $"{res.Name} started as {def.Name}");
        _dirty = true;
        return true;
    }

    void StopCustomJob(World world, ulong id)
    {
        if (!_customJobHolders.TryGetValue(id, out var jobId)) return;
        string? oldJobKey = JobUniformKeyOf(world, id);
        bool wasGuardClass = _customJobs.TryGetValue(jobId, out var def) && def.EffectiveGuardClass;

        _customJobHolders.Remove(id);
        DropGiven(world, id);
        ClearCustomDutyTracking(world, id);
        if (oldJobKey is not null) HandInCurrentJobUniform(world, id, oldJobKey);

        if (wasGuardClass && _residents.TryGetValue(id, out var res))
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                HandInGuardUniform(world, cold, res.Home, res.Town);
            if (FindTown(world, res.Town) is { } town)
                MoveCustomWorkerToHomeSquad(world, town, id);
        }

        _dirty = true;
    }

    void ClearCustomDutyTracking(World world, ulong id)
    {
        _rounds.Remove(id);
        _jailorRounds.Remove(id);
        _handlerRounds.Remove(id);
        _cosmeticWalking.Remove(id);
        _patrolWalks.Remove(id);
        _gatePostActive.Remove(id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            DropGateGuardJob(world, slot, cold);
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
                    if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                        HandInGuardUniform(world, cold, res.Home, res.Town);
                }
                MoveCustomWorkerToHomeSquad(world, town, rid);
            }
        }
    }

    void MoveCustomWorkerToGuardSquad(World world, PlayerTown town, ulong id)
    {
        if (!_residents.TryGetValue(id, out var res)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;

        bool robot = IsRobot(cold);
        BuildSite? targetSite = null;
        if (!robot)
        {
            var barracks = Guardhouses(world, town).FirstOrDefault(g => g.Free > 0);
            if (barracks is not null) targetSite = barracks.Site;
        }
        targetSite ??= world.Buildings.Find(res.Home);
        if (targetSite is null) return;

        if (GuardSquad(world, town, targetSite) is { } gsq && gsq.Id != cold.SquadId)
            MoveResidentToSquad(world, id, c, gsq, res, targetSite.Id);
    }

    void MoveCustomWorkerToHomeSquad(World world, PlayerTown town, ulong id)
    {
        if (!_residents.TryGetValue(id, out var res)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;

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
        foreach (ulong rid in _customStaleScratch) _customJobHolders.Remove(rid);
        _customBedCache.Clear();

        foreach (var (id, jobId) in _customJobHolders)
        {
            if (!_customJobs.TryGetValue(jobId, out var def) || !_residents.TryGetValue(id, out var res)) continue;
            if (FindTown(world, res.Town) is not { } town) continue;

            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold) continue;

            var shift = CustomJobShiftOf(def, id);
            var pay = PayOf(id);
            bool healthyAndFed = cold.Medical is not { Incapacitated: true } && !TooHungry(cold, pay, res.Name);
            bool on = !StoppedUnpaid(id, pay.Unpaid) && OnShiftFor(world, id, shift, now, healthyAndFed);
            if (on)
                pay.Worked |= ShiftWorkedBit(shift, now);

            // Build ordered native Kenshi perma-job list from the custom job's priority list.
            _wanted.Clear();
            if (on && !_mustered.ContainsKey(res.Town))
            {
                foreach (var d in def.Duties)
                {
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
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob(TaskType.OperateMachinery, d.Site), TaskType.OperateMachinery));
                            break;
                        case CustomDutyKind.ManTurret:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob(TaskType.ManATurretPlayerJob, d.Site), TaskType.UseTurret));
                            break;
                        case CustomDutyKind.HaulStorage:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob(TaskType.OperateStorage, d.Site), TaskType.OperateStorage));
                            break;
                        case CustomDutyKind.StandPost:
                            if (world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob((TaskType)StandPostRow, d.Site), (TaskType)StandPostRow));
                            break;
                        case CustomDutyKind.ModOffer:
                            if (d.Offer != 0 && world.Buildings.Find(d.Site) is { Complete: true, Destroyed: false })
                                _wanted.Add((new GivenJob((TaskType)d.Offer, d.Site), (TaskType)d.Offer));
                            break;
                    }
                }
            }
            KeepJobs(world, id, c, cold);
            StepCustomGuardDuties(world, town, res, def, id, c, slot, cold, on);
        }
    }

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

        bool busy = cold.InCombat || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || _mustered.ContainsKey(res.Town)
            || _jailorRounds.ContainsKey(id) || _rounds.ContainsKey(id) || _handlerRounds.ContainsKey(id)
            || _corpseJobs.ContainsKey(id) || _captiveJobs.ContainsKey(id) || _treating.ContainsKey(id)
            || _kitTrips.ContainsKey(id) || _bedHealing.ContainsKey(id);

        if (!on && def.EffectiveGuardClass)
        {
            if (_gatePostActive.Remove(id)) DropGateGuardJob(world, slot, cold);
            if (!busy && world.Tick % 120 == 0)
                SendGuardOffShift(world, c, slot, id, cold, res.Home, _customBedCache);
            return;
        }

        if (hasGate)
        {
            if (!on || busy || world.Buildings.Find(gateSiteId) is not { Complete: true, Destroyed: false } gateSite)
            {
                if (_gatePostActive.Remove(id)) DropGateGuardJob(world, slot, cold);
                return;
            }

            // Honor the 4-guard inside flanking cap per gate (counting dedicated gate guards + custom gate guards).
            int rank = 0;
            foreach (var (gid, gg) in _gateGuards)
                if (gg.Gate == gateSiteId) rank++;
            foreach (var (cid, _) in _customJobHolders)
            {
                if (cid == id) break;
                if (HasCustomDuty(cid, CustomDutyKind.GuardGate, gateSiteId)) rank++;
            }
            if (rank < GuardsPerGate)
            {
                var (spots, outDir) = GateFlankSpots(world, town, gateSite);
                float facingYaw = MathF.Atan2(outDir.X, outDir.Y);
                _gatePostActive[id] = (spots[rank], facingYaw);
                if (!cold.Jobs.Any(j => j.Type == (TaskType)GateGuardRow))
                {
                    cold.Jobs.Add(new PermaJob((TaskType)GateGuardRow, ""));
                    cold.Orders |= CharacterOrders.Jobs;
                    DecisionSystem.Request(cold);
                }
                return;
            }
            if (_gatePostActive.Remove(id)) DropGateGuardJob(world, slot, cold);
        }

        if (hasPatrol && on && !busy && world.Tick % 120 == 0
            && world.Characters.Next[slot].Task == (byte)CharacterTask.Idle && !PlayerOrders.Holds(world, slot))
        {
            var stops = new List<Vector3>();
            foreach (var site in world.Buildings.All)
                if (site.Owner == world.Player.Faction && site.Complete && !site.Destroyed && TownOf(world, site) == town.Number
                    && (RuleRecords.Contains(site.Record) || GateRecords.Contains(site.Record)))
                    stops.Add(site.Position);
            if (stops.Count > 0)
            {
                int idx = (int)((world.Tick / 120 + (long)(id % 97)) % stops.Count);
                var goal = stops[idx];
                _patrolWalks[id] = goal;
                world.GiveOrder(c, TaskType.MoveCusOrdered, point: goal);
            }
        }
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
            if (!ShouldFiefdomPay(world, id)) continue;

            if (!_pay.TryGetValue(id, out var pay)) _pay[id] = pay = new PayState();
            long baseWage;
            if (def.EffectiveGuardClass)
            {
                baseWage = FiefdomSettings.Current.GuardWagePerDay;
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
            bool paid = TryPayRoleWage(world, id, res.Town, baseWage, pay, sq, out long amount, out bool leave);
            var b = _lastBill.GetValueOrDefault(res.Town);
            if (paid) _lastBill[res.Town] = (b.Paid + amount, b.Unpaid);
            else _lastBill[res.Town] = (b.Paid, b.Unpaid + 1);

            if (leave)
            {
                TownOf(res.Town).Tell(world.GameHours, $"{res.Name} left town after going unpaid ({def.Name})");
                StopCustomJob(world, id);
                if (!c.IsNone) Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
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
            _customDutyPruneScratch.Clear();
            for (int i = 0; i < def.Duties.Count; i++)
            {
                var d = def.Duties[i];
                if (d.NeedsSite && world.Buildings.Find(d.Site) is null)
                    _customDutyPruneScratch.Add(i);
            }
            if (_customDutyPruneScratch.Count == 0) continue;

            bool wasGuard = def.EffectiveGuardClass;
            for (int k = _customDutyPruneScratch.Count - 1; k >= 0; k--)
            {
                var removed = def.Duties[_customDutyPruneScratch[k]];
                def.Duties.RemoveAt(_customDutyPruneScratch[k]);
                CleanupRemovedDuty(world, def, removed);
            }
            TownOf(def.Town).Tell(world.GameHours, $"{def.Name}: removed {_customDutyPruneScratch.Count} dismantled building duty");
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
