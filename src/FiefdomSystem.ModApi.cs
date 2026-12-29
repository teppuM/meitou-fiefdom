using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Line key prefix for town-wide custom job kinds registered via <see cref="FiefdomApi.RegisterJobKind"/>.
    /// </summary>
    public const string CustomLinePrefix = "custom|";

    /// <summary>
    /// Squad tag key Fiefdom writes on lent squads so they can be matched back to their saved <see cref="LentSquad"/> record across save and load
    /// (MeitouClient assigns squad ids anew on every load).
    /// </summary>
    const string LentTagKey = "fiefdom:lent";

    /// <summary>
    /// Saved record of a squad currently lent to a Fiefdom town by another code mod, including the squad's original state to restore on recall.
    /// </summary>
    sealed record LentSquad(
        int LentKey,
        int SquadId,
        string TownKey,
        string HomeSite,
        LendRole Role,
        string LenderId,
        bool FiefdomPaysWages,
        bool CanLeaveOrBeEvicted,
        bool OrigAutonomous,
        bool OrigIndependent,
        string? OrigOwner,
        string? OrigPackage,
        string? OrigHome);

    /// <summary>
    /// Squads currently lent to Fiefdom towns by other mods, keyed by live squad id (saved in format 17).
    /// </summary>
    readonly SortedDictionary<int, LentSquad> _lent = [];

    /// <summary>
    /// Saved lent squads waiting for <see cref="ReattachLent"/> in <see cref="Ready"/> to match them to their loaded squads.
    /// </summary>
    List<LentSquad>? _loadedLent;

    /// <summary>
    /// Next unique key assigned to a lent squad (saved in format 17).
    /// </summary>
    int _nextLentKey = 1;

    /// <summary>
    /// Whether <paramref name="squadId"/> is currently lent to a Fiefdom town.
    /// </summary>
    internal bool IsLentSquad(int squadId) => _lent.ContainsKey(squadId);

    /// <summary>
    /// The lent squad record for <paramref name="lastingId"/> if their current squad is lent to Fiefdom; null otherwise.
    /// </summary>
    LentSquad? LentOf(World world, ulong lastingId)
    {
        if (_lent.Count == 0) return null;
        var c = world.LastingIds.Find(new LastingId(lastingId));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return null;
        return _lent.GetValueOrDefault(cold.SquadId);
    }

    /// <summary>
    /// Whether Fiefdom should pay wages or outside income for <paramref name="lastingId"/> (true for Fiefdom's own residents and for lent squads
    /// whose terms ask Fiefdom to pay).
    /// </summary>
    bool ShouldFiefdomPay(World world, ulong lastingId) => LentOf(world, lastingId)?.FiefdomPaysWages ?? true;

    /// <summary>
    /// Whether <paramref name="lastingId"/> may leave the town or be evicted (true for Fiefdom's own residents and for lent squads whose terms
    /// allow leaving or eviction).
    /// </summary>
    bool CanLeaveOrEvict(World world, ulong lastingId) => LentOf(world, lastingId)?.CanLeaveOrBeEvicted ?? true;

    /// <summary>
    /// Lends an existing player-faction squad to a Fiefdom town as residents or guards. While lent, Fiefdom runs the squad (home and beds, posts
    /// or guard duty, porters, bandaging, packages and squad options) under <paramref name="terms"/>.
    /// </summary>
    internal bool LendSquad(World world, int squadId, int townNumber, LendRole role, LendTerms terms)
    {
        if (_ai is null || _player is null || _lent.ContainsKey(squadId)) return false;
        if (world.Squads.Find(squadId) is not { Dead: false } squad || !IsHumanFaction(world, squad.Faction)) return false;
        if (FindTownByNumber(world, townNumber) is not { } town || !IsFiefdom(world, town) || squad.Faction != town.Owner || KeyOf(town) is not { } key) return false;
        if (IsCityProperty(town) && role != LendRole.Residents) return false;
        foreach (var m in squad.Members)
            if (world.Characters.TryResolveNext(m, out int ms) && world.Characters.Next[ms].Alive
                && world.Characters.Cold(ms) is { Medical.Dead: false } mcold && mcold.Faction == town.Owner
                && !SquadRegistry.IsAnimal(mcold) && !PersonAllowed(world, mcold))
                return false;

        BuildSite? homeSite = null;
        if (role == LendRole.Guards)
        {
            var houses = Guardhouses(world, town);
            var picked = !string.IsNullOrEmpty(terms.PreferredBuildingId)
                ? houses.Find(h => h.Site.Id == terms.PreferredBuildingId)
                : houses.FirstOrDefault(h => h.Free > 0) ?? houses.FirstOrDefault();
            if (picked is not null) homeSite = picked.Site;
            else
            {
                var homes = Homes(world, town);
                var fallback = !string.IsNullOrEmpty(terms.PreferredBuildingId)
                    ? homes.Find(h => h.Site.Id == terms.PreferredBuildingId)
                    : homes.FirstOrDefault(h => h.Free > 0) ?? homes.FirstOrDefault();
                if (fallback is null)
                {
                    Log($"{town.Name}: cannot lend guard squad {squadId} from {terms.LenderId}: no guardhouse or home available");
                    return false;
                }
                homeSite = fallback.Site;
            }
        }
        else
        {
            var homes = Homes(world, town);
            var picked = !string.IsNullOrEmpty(terms.PreferredBuildingId)
                ? homes.Find(h => h.Site.Id == terms.PreferredBuildingId)
                : homes.FirstOrDefault(h => h.Free > 0) ?? homes.FirstOrDefault();
            if (picked is null)
            {
                Log($"{town.Name}: cannot lend resident squad {squadId} from {terms.LenderId}: no home available");
                return false;
            }
            homeSite = picked.Site;
        }

        int lentKey = _nextLentKey++;
        var lent = new LentSquad(
            LentKey: lentKey,
            SquadId: squad.Id,
            TownKey: key,
            HomeSite: homeSite.Id,
            Role: role,
            LenderId: terms.LenderId,
            FiefdomPaysWages: terms.FiefdomPaysWages,
            CanLeaveOrBeEvicted: terms.CanLeaveOrBeEvicted,
            OrigAutonomous: squad.Autonomous,
            OrigIndependent: squad.Independent,
            OrigOwner: squad.AutonomyOwner,
            OrigPackage: squad.Ai?.Current?.Id,
            OrigHome: squad.AssignedHome);
        _lent[squad.Id] = lent;

        squad.ModTags[ModId] = (role == LendRole.Guards ? GuardTag : HomeTag) + homeSite.Id;
        squad.ModTags[LentTagKey] = lentKey.ToString();
        string package = role == LendRole.Guards ? PatrolPackage : ResidentPackage;
        List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, true, Independent: true, Owner: ModId) { Tick = world.Tick }];
        if (_data.Db.Find(package) is not null) ai.Add(new ChangeAi(squad.Id, package) { Tick = world.Tick });
        ai.Add(new SetSquadHome(squad.Id, homeSite.Id) { Tick = world.Tick });
        SendAiForSquad(world, squad, ai);
        GiveTownSquadOptions(world, squad, role == LendRole.Guards ? "lent guard" : "lent resident");

        int added = 0;
        var table = world.Characters;
        foreach (var m in squad.Members)
        {
            if (!table.TryResolveNext(m, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { Medical.Dead: false } cold || cold.Faction != town.Owner) continue;
            if (SquadRegistry.IsAnimal(cold)) continue;
            ulong lastingId = world.LastingIds.GetOrGive(m).Value;
            _residents[lastingId] = new Resident(key, homeSite.Id, world.GameHours, cold.Name, FromPlayer: false);
            if (role == LendRole.Guards) _patrolGuards[lastingId] = key;
            EmitTownEvent(world, FiefdomTownEventKind.SettlerAdmitted, key, town.Name, actorLastingId: lastingId, detail: cold.Name);
            added++;
        }

        RebuildBedFilter();
        TownOf(key).Tell(world.GameHours, $"{squad.Name} ({added}) joined the town on loan as {(role == LendRole.Guards ? "guards" : "residents")}");
        Log($"{town.Name}: lent squad {squad.Id} ({squad.Name}, {added} members) from {terms.LenderId} as {role} at {homeSite.Name} ({homeSite.Id})");
        _dirty = true;
        return true;
    }

    /// <summary>
    /// Hands a lent squad back to its lender, clearing Fiefdom's jobs, tags and resident entries, restoring its original autonomy, package and
    /// home, and notifying the lender's registered <see cref="ILendCallbacks"/>.
    /// </summary>
    internal bool TakeBackSquad(World world, int squadId, string reason = "recalled")
    {
        if (!_lent.Remove(squadId, out var lent)) return false;

        var squad = world.Squads.Find(squadId);
        var table = world.Characters;
        if (squad is not null)
        {
            foreach (var m in squad.Members)
            {
                ReleaseFromMuster(world, m);
                if (!table.TryResolveNext(m, out int slot) || table.Cold(slot) is not { LastingId.IsNone: false } cold) continue;
                ulong id = cold.LastingId.Value;
                if (lent.Role == LendRole.Guards || IsGuard(id)) HandInGuardUniform(world, cold, lent.HomeSite, lent.TownKey);
                else HandInJobUniform(world, cold, lent.TownKey, JobUniformKeyOf(world, id));
                cold.Orders &= ~Meitou.Simulation.Player.CharacterOrders.Passive;
                PurgeDepartedResident(world, id, lent.TownKey, m, keepFactionCaptain: true);
            }

            squad.ModTags.Remove(ModId);
            squad.ModTags.Remove(LentTagKey);
            if (_ai is not null)
            {
                List<SimCommand> ai = [new SetSquadAutonomy(squad.Id, lent.OrigAutonomous, Independent: lent.OrigIndependent, Owner: lent.OrigOwner) { Tick = world.Tick }];
                if (lent.OrigPackage is { Length: > 0 } pkg && _data.Db.Find(pkg) is not null)
                    ai.Add(new ChangeAi(squad.Id, pkg) { Tick = world.Tick });
                if (lent.OrigHome is { Length: > 0 } home)
                    ai.Add(new SetSquadHome(squad.Id, home) { Tick = world.Tick });
                SendAiForSquad(world, squad, ai);
            }
        }

        Log($"lent squad {squadId} (lender {lent.LenderId}) returned from town {lent.TownKey}: {reason}");
        NotifySquadReturned(world, lent, reason);
        _dirty = true;
        return true;
    }

    /// <summary>
    /// Returns every lent squad belonging to <paramref name="townKey"/> (for example, when the town stops being a Fiefdom town).
    /// </summary>
    void ReturnLentForTown(World world, string townKey, string reason)
    {
        foreach (int id in _lent.Values.Where(l => l.TownKey == townKey).Select(l => l.SquadId).ToList())
            TakeBackSquad(world, id, reason);
    }

    /// <summary>
    /// Returns every lent squad housed in <paramref name="siteId"/> (for example, when its guardhouse or home is destroyed).
    /// </summary>
    void ReturnLentForBuilding(World world, string siteId, string reason)
    {
        foreach (int id in _lent.Values.Where(l => l.HomeSite == siteId).Select(l => l.SquadId).ToList())
            TakeBackSquad(world, id, reason);
    }

    /// <summary>
    /// Guarded notification to a lender when one of its lent squad's members dies.
    /// </summary>
    void NotifyLentMemberDied(World world, int squadId, ulong lastingId, string townKey)
    {
        if (!_lent.TryGetValue(squadId, out var lent) || FiefdomApi.FindLender(lent.LenderId) is not { } cb) return;
        try { cb.OnLentMemberDied(world, squadId, lastingId, townKey); }
        catch (Exception ex) { Log($"lender {lent.LenderId} OnLentMemberDied threw: {ex.Message}"); }
    }

    /// <summary>
    /// Guarded notification to a lender after a lent squad is handed back.
    /// </summary>
    static void NotifySquadReturned(World world, LentSquad lent, string reason)
    {
        if (FiefdomApi.FindLender(lent.LenderId) is not { } cb) return;
        try { cb.OnSquadReturned(world, lent.SquadId, lent.TownKey, reason); }
        catch (Exception ex) { Log($"lender {lent.LenderId} OnSquadReturned threw: {ex.Message}"); }
    }

    /// <summary>
    /// Matches saved lent squads back to their live squad ids after a load (since MeitouClient assigns squad ids anew on load).
    /// </summary>
    void ReattachLent(World world)
    {
        if (_loadedLent is null) return;
        _lent.Clear();
        var byKey = _loadedLent.ToDictionary(l => l.LentKey);
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !IsHumanFaction(world, squad.Faction)) continue;
            if (squad.Dead || !squad.ModTags.TryGetValue(LentTagKey, out string? tag) || !int.TryParse(tag, out int key)) continue;
            if (!byKey.TryGetValue(key, out var lent)) continue;
            _lent[squad.Id] = lent with { SquadId = squad.Id };
            _nextLentKey = Math.Max(_nextLentKey, key + 1);
        }
        _loadedLent = null;
    }

    /// <summary>
    /// Writes lent squads into Fiefdom's save stream (format 17).
    /// </summary>
    void WriteLent(BinaryWriter w)
    {
        w.Write(_nextLentKey);
        w.Write(_lent.Count);
        foreach (var l in _lent.Values)
        {
            w.Write(l.LentKey);
            w.Write(l.SquadId);
            w.Write(l.TownKey);
            w.Write(l.HomeSite);
            w.Write((byte)l.Role);
            w.Write(l.LenderId);
            w.Write(l.FiefdomPaysWages);
            w.Write(l.CanLeaveOrBeEvicted);
            w.Write(l.OrigAutonomous);
            w.Write(l.OrigIndependent);
            w.Write(l.OrigOwner ?? "");
            w.Write(l.OrigPackage ?? "");
            w.Write(l.OrigHome ?? "");
        }
    }

    /// <summary>
    /// Reads lent squads from Fiefdom's save stream (format 17).
    /// </summary>
    void ReadLent(BinaryReader r)
    {
        _nextLentKey = Math.Max(1, r.ReadInt32());
        _loadedLent = [];
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            int lentKey = r.ReadInt32();
            int squadId = r.ReadInt32();
            string townKey = r.ReadString();
            string homeSite = r.ReadString();
            var role = (LendRole)r.ReadByte();
            string lenderId = r.ReadString();
            bool pays = r.ReadBoolean();
            bool canLeave = r.ReadBoolean();
            bool origAuto = r.ReadBoolean();
            bool origIndep = r.ReadBoolean();
            string origOwner = r.ReadString();
            string origPkg = r.ReadString();
            string origHome = r.ReadString();
            _loadedLent.Add(new LentSquad(
                lentKey, squadId, townKey, homeSite, role, lenderId, pays, canLeave, origAuto, origIndep,
                origOwner.Length > 0 ? origOwner : null,
                origPkg.Length > 0 ? origPkg : null,
                origHome.Length > 0 ? origHome : null));
        }
    }

    /// <summary>
    /// Hashes lent squads into the deterministic state hash.
    /// </summary>
    void HashLent(ref StateHasher hasher)
    {
        hasher.Add(_nextLentKey + 899);
        foreach (var l in _lent.Values)
        {
            hasher.Add(l.LentKey + 900);
            hasher.Add(l.SquadId + 901);
            hasher.Add(Rng.StableHash(l.TownKey));
            hasher.Add(Rng.StableHash(l.HomeSite));
            hasher.Add((int)l.Role);
            hasher.Add(Rng.StableHash(l.LenderId));
            hasher.Add(l.FiefdomPaysWages);
            hasher.Add(l.CanLeaveOrBeEvicted);
        }
    }

    /// <summary>
    /// Line key for a town-wide custom job kind.
    /// </summary>
    static string TownCustomLineKey(string kindId, string townKey) => CustomLinePrefix + kindId + "|" + townKey;

    /// <summary>
    /// Parses a town-wide custom line key (<c>custom|kindId|townKey</c>); returns the kind id or null.
    /// </summary>
    static string? ParseTownCustomKind(string line, string townKey)
    {
        if (!line.StartsWith(CustomLinePrefix, StringComparison.Ordinal)) return null;
        string suffix = "|" + townKey;
        if (!line.EndsWith(suffix, StringComparison.Ordinal)) return null;
        return line[CustomLinePrefix.Length..^suffix.Length];
    }

    /// <summary>
    /// The wage per shift worked for <paramref name="holder"/>: its custom job kind's wage (0 allowed) when it has one, else the town's effective worker wage.
    /// </summary>
    long ShiftWageOf(PostHolder holder) =>
        FiefdomApi.FindJobKind(holder.CustomKind)?.WagePerShift ?? WorkerShiftWageOf(holder.Town);

    /// <summary>
    /// Broadcasts a notable town event to all registered <see cref="ITownEventListener"/> implementations (zero allocation when none exist).
    /// </summary>
    internal static void EmitTownEvent(
        World world,
        FiefdomTownEventKind kind,
        string townKey,
        string townName,
        ulong actorLastingId = 0,
        ulong targetLastingId = 0,
        string detail = "",
        long amount = 0)
    {
        if (!FiefdomApi.HasTownEventListeners) return;
        var ev = new FiefdomTownEvent(kind, townKey, townName, actorLastingId, targetLastingId, detail) { Amount = amount };
        foreach (var (id, listener) in FiefdomApi.SnapshotEventListeners())
        {
            try { listener.OnTownEvent(world, in ev); }
            catch (Exception ex) { Log($"town event listener {id} threw on {kind}: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Queries registered <see cref="IBehaviorProvider"/> implementations for integer behavior modifiers (fast default when none exist).
    /// </summary>
    internal static ResidentBehaviorModifiers ExternalBehaviorOf(World world, ulong lastingId, string townKey)
    {
        if (!FiefdomApi.HasBehaviorProviders || lastingId == 0) return ResidentBehaviorModifiers.Default;
        long wagePct = 100;
        int patienceDelta = 0;
        long crimePct = 100;
        foreach (var (id, provider) in FiefdomApi.SnapshotBehaviorProviders())
        {
            try
            {
                var m = provider.GetModifiers(world, lastingId, townKey) ?? ResidentBehaviorModifiers.Default;
                wagePct = Math.Min(100_000L, wagePct * Math.Clamp(m.WagePercent, 25, 300) / 100);
                patienceDelta += Math.Clamp(m.UnpaidPatienceDaysDelta, -2, 10);
                crimePct = Math.Min(100_000L, crimePct * Math.Clamp(m.CrimeRiskPercent, 0, 300) / 100);
            }
            catch (Exception ex)
            {
                Log($"behavior provider {id} threw for {lastingId}: {ex.Message}");
            }
        }
        return new ResidentBehaviorModifiers(
            Math.Clamp((int)wagePct, 25, 300),
            Math.Clamp(patienceDelta, -2, 10),
            Math.Clamp((int)crimePct, 0, 300));
    }

    /// <summary>
    /// Whether <paramref name="lastingId"/> is currently a resident of any Fiefdom town.
    /// </summary>
    internal bool IsTownResident(ulong lastingId) => lastingId != 0 && _residents.ContainsKey(lastingId);

    /// <summary>
    /// Returns a read-only summary for one Fiefdom town resident, or null if not registered.
    /// </summary>
    internal ResidentSummary? GetResidentSummary(World world, ulong lastingId)
    {
        if (lastingId == 0 || !_residents.TryGetValue(lastingId, out var r)) return null;
        var state = _towns.GetValueOrDefault(r.Town);
        return WithWork(world, new ResidentSummary(
            lastingId,
            r.Town,
            r.Home,
            r.Name,
            IsGuardWageRole(lastingId),
            state is not null && state.Steward == lastingId,
            state is not null && state.Captain == lastingId));
    }

    /// <summary>
    /// Fills in a summary's post, shift, unpaid days, purse, whether they are at work and their errand.
    /// </summary>
    ResidentSummary WithWork(World world, ResidentSummary summary)
    {
        ulong id = summary.LastingId;
        string postSite = "";
        var shift = Shift.Always;
        if (_holders.TryGetValue(id, out var h))
        {
            postSite = h.Site;
            shift = h.Shift;
        }
        else if (_gateGuards.TryGetValue(id, out var gg))
        {
            postSite = gg.Gate;
            shift = GuardShiftOf(summary.TownKey, id);
        }
        else if (_patrolGuards.ContainsKey(id))
        {
            shift = GuardShiftOf(summary.TownKey, id);
        }
        else if (_patrolLeaders.ContainsKey(id) || _roadGuards.ContainsKey(id))
        {
            shift = PatrolHours(summary.TownKey) switch
            {
                Hours.Day => Shift.Day,
                Hours.Night => Shift.Night,
                _ => Shift.Always,
            };
        }
        else if (_customJobHolders.TryGetValue(id, out var cjId) && _customJobs.TryGetValue(cjId, out var def))
        {
            shift = CustomJobShiftOf(def, id);
            foreach (var d in def.Duties)
                if (d.Site.Length > 0) { postSite = d.Site; break; }
        }
        return summary with
        {
            PostSite = postSite,
            Shift = shift,
            UnpaidDays = _pay.TryGetValue(id, out var p) ? p.Unpaid : 0,
            Purse = PurseOf(world, id)?.Money ?? 0,
            AtWork = AtWorkBySchedule(world, id, summary.TownKey),
            Errand = _errands.TryGetValue(id, out var e) ? e.Site : "",
        };
    }

    Shift GuardShiftOf(string townKey, ulong id)
    {
        if (_gateGuards.TryGetValue(id, out var gg))
        {
            var gh = HoursOf(townKey, GateGuardLine + gg.Gate);
            if (gh == Hours.Day) return Shift.Day;
            if (gh == Hours.Night) return Shift.Night;
            if (gh == Hours.TwoShifts)
            {
                int idx = 0;
                foreach (var (gid, ginfo) in _gateGuards)
                {
                    if (ginfo.Town != townKey || ginfo.Gate != gg.Gate) continue;
                    if (gid == id) return idx % 2 == 0 ? Shift.Day : Shift.Night;
                    idx++;
                }
            }
            return Shift.Always;
        }
        var ph = HoursOf(townKey, PatrolGuardLine + townKey);
        if (ph == Hours.Day) return Shift.Day;
        if (ph == Hours.Night) return Shift.Night;
        if (ph == Hours.TwoShifts)
        {
            int idx = 0;
            foreach (var (pid, ptown) in _patrolGuards)
            {
                if (ptown != townKey) continue;
                if (pid == id) return idx % 2 == 0 ? Shift.Day : Shift.Night;
                idx++;
            }
        }
        return Shift.Always;
    }

    /// <summary>
    /// Returns read-only summaries for all residents belonging to <paramref name="townKey"/>.
    /// </summary>
    internal IReadOnlyList<ResidentSummary> GetTownResidentSummaries(World world, string townKey)
    {
        if (string.IsNullOrEmpty(townKey)) return [];
        var state = _towns.GetValueOrDefault(townKey);
        var list = new List<ResidentSummary>();
        foreach (var (lid, r) in _residents)
        {
            if (r.Town != townKey) continue;
            list.Add(WithWork(world, new ResidentSummary(
                lid,
                r.Town,
                r.Home,
                r.Name,
                IsGuardWageRole(lid),
                state is not null && state.Steward == lid,
                state is not null && state.Captain == lid)));
        }
        return list;
    }

    /// <summary>
    /// Returns read-only summaries for Fiefdom shop counters in <paramref name="townKey"/> (or across all live Fiefdom towns when null/empty).
    /// </summary>
    internal IReadOnlyList<ShopSummary> GetShopSummaries(World world, string? townKey)
    {
        var list = new List<ShopSummary>();
        foreach (var (town, state) in LiveTowns(world))
        {
            if (!string.IsNullOrEmpty(townKey) && state.Key != townKey) continue;
            foreach (var post in PostsOf(world, town.Number))
            {
                if (post.Kind != PostKind.Counter) continue;
                var shopSquad = ShopSquadOf(world, post.Site.Id);
                list.Add(new ShopSummary(
                    post.Site.Id,
                    state.Key,
                    town.Number,
                    shopSquad?.Id ?? -1,
                    SellsAt(post.Site.Id),
                    BuysSurplusAt(post.Site.Id),
                    shopSquad?.Shop is not null));
            }
        }
        return list;
    }
}
