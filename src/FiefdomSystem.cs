using Meitou.Data;
using Meitou.Data.Gameplay.Ai;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace Fiefdom;

/// <summary>
/// Makes one of the player's outposts a Fiefdom town, or stops it being one. <paramref name="Town"/> is the outpost's
/// <see cref="PlayerTown.Number"/>.
/// </summary>
public sealed record SetTown(int Town, bool On) : SimCommand, IPausedCommand;

/// <summary>
/// For testing: sets the player's faction's relation with the factions of this name, both ways (-100 to 100).
/// </summary>
public sealed record SetFactionRelation(string Faction, float Value) : SimCommand;

/// <summary>
/// Sets or clears one rule of the player's building <paramref name="Site"/> (its <see cref="BuildSite.Id"/>).
/// </summary>
public sealed record SetRule(string Site, BuildingRule Rule, bool On) : SimCommand, IPausedCommand;

/// <summary>
/// Marks the player's storage box <paramref name="Site"/> (its <see cref="BuildSite.Id"/>) as town stock or the player's own.
/// </summary>
public sealed record SetMark(string Site, StorageMark Mark) : SimCommand, IPausedCommand;

/// <summary>
/// Fiefdom's state in the world: which outposts are towns (a tag on the outpost, saved by the game with it, whose value is the town's key), each
/// building's rules and each storage box's mark (keyed by the building's id), each town's settler settings, steward and news, the groups on
/// their way, and the residents (keyed by lasting id), all in the mod's own save data. It takes the interface's commands in its serial input
/// step, checks each against the world, runs the settlers in its slow step, and publishes <see cref="View"/> for the interface.
/// </summary>
public sealed partial class FiefdomSystem : ITickSystem, IPausedCommandHandler, IModSaveData, IWorldReady, IStateHashed, ICharacterDeathObserver, ISnapshotSource, Meitou.Simulation.Carrying.IInventoryAccessFilter, Meitou.Simulation.Combat.ICombatEngageFilter, Meitou.Simulation.Locks.IHeldStateObserver
{
    #region State

    /// <summary>
    /// The mod's id, the key of its tags on towns and squads.
    /// </summary>
    public const string ModId = "fiefdom";

    /// <summary>
    /// A Fiefdom town's tag value starts with this, then its key.
    /// </summary>
    const string OnPrefix = "town:";

    /// <summary>
    /// A former Fiefdom town's tag value starts with this, then its key, so its settings come back when it is made a town again.
    /// </summary>
    const string OffPrefix = "off:";

    /// <summary>
    /// The tag value of a town made by the first build of the mod, which had no keys; given a key at the first slow step.
    /// </summary>
    const string OldTag = "town";

    /// <summary>
    /// The save data's format number. Each format adds to the one before and older ones still load; FEATURES.md "How it is built" lists what
    /// each adds.
    /// </summary>
    internal const int SaveVersion = 48;

    /// <summary>
    /// How often, in ticks, simulation pruning runs and the view is rebuilt while the Town window is open (or in multiplayer).
    /// </summary>
    const int RefreshEvery = 100;

    /// <summary>
    /// How often, in ticks, the UI view is rebuilt in single-player while the Town window is closed and nothing changed.
    /// </summary>
    const int ClosedWindowRefreshEvery = 300;

    static int s_viewRequested;
    static FiefdomSystem? s_uiSystem;
    long _lastViewBuildTick = -1000;
    volatile FiefdomView _publishedView = FiefdomView.Empty;

    bool IsUiSystem => ReferenceEquals(Volatile.Read(ref s_uiSystem), this);

    void PublishBuiltView(World world)
    {
        var built = Build(world);
        _publishedView = built;
        if (IsUiSystem) View = built;
    }

    /// <summary>
    /// Requests a fresh <see cref="View"/> snapshot on the next slow step (for example, when the player opens the Town window).
    /// Never mutates simulation state.
    /// </summary>
    internal static void RequestViewRefresh() => Interlocked.Exchange(ref s_viewRequested, 1);

    /// <summary>
    /// The latest view, for the interface's thread.
    /// </summary>
    public static volatile FiefdomView View = FiefdomView.Empty;

    /// <summary>
    /// The mod's context, for its log. Set when the mod starts.
    /// </summary>
    public static ModContext? Context { get; set; }

    /// <summary>
    /// The BUILDING records that can take rules (a building with an inside: houses and gates, not furniture or plain walls). Set once from the game
    /// data when the mod starts.
    /// </summary>
    public static IReadOnlySet<string> RuleRecords { get; set; } = new HashSet<string>();

    /// <summary>
    /// The BUILDING records that are storage (the game's own storage functions, with an inventory).
    /// </summary>
    public static IReadOnlySet<string> StorageRecords { get; set; } = new HashSet<string>();

    /// <summary>
    /// The BUILDING records that are shop counters (function 9).
    /// </summary>
    public static IReadOnlySet<string> CounterRecords { get; set; } = new HashSet<string>();

    /// <summary>
    /// The BUILDING records that are real wall gates (<c>is wall gate</c>).
    /// </summary>
    public static IReadOnlySet<string> GateRecords { get; set; } = new HashSet<string>();

    /// <summary>
    /// The BUILDING records that are item furnaces (function 14 with output).
    /// </summary>
    public static IReadOnlySet<string> FurnaceRecords { get; set; } = new HashSet<string>();

    /// <summary>
    /// Each building's rules, by building id (only buildings with some).
    /// </summary>
    readonly SortedDictionary<string, BuildingRule> _rules = new(StringComparer.Ordinal);

    /// <summary>
    /// The storage boxes marked town stock, by building id (a box not here is the player's).
    /// </summary>
    readonly SortedDictionary<string, StorageMark> _marks = new(StringComparer.Ordinal);

    /// <summary>
    /// Each town's own state, by key.
    /// </summary>
    readonly SortedDictionary<string, TownState> _towns = new(StringComparer.Ordinal);

    /// <summary>
    /// The groups on their way or at a gate, by serial.
    /// </summary>
    readonly SortedDictionary<int, SettlerGroup> _groups = [];

    /// <summary>
    /// The residents, by lasting id.
    /// </summary>
    readonly SortedDictionary<ulong, Resident> _residents = [];

    /// <summary>
    /// The last number given to a town key or a group.
    /// </summary>
    int _serial;

    /// <summary>
    /// Whether the view must be rebuilt at the next slow step.
    /// </summary>
    bool _dirty = true;

    /// <summary>
    /// The building registry's revision the view was last built from.
    /// </summary>
    long _seenRevision = -1;

    /// <summary>
    /// The population data, the population system, the AI, the player system and the faction relations of this world.
    /// </summary>
    readonly PopulationData _data;
    readonly PopulationSystem? _population;
    readonly AiSystem? _ai;
    readonly PlayerSystem? _player;
    readonly AggroSystem? _aggro;
    readonly ConstructionSystem? _construction;
    readonly ProductionSystem? _production;
    readonly TradeSystem? _trade;
    readonly Meitou.Simulation.Carrying.CarrySystem? _carry;
    readonly Meitou.Simulation.Combat.CombatSystem? _combat;

    /// <summary>
    /// A system for one world.
    /// </summary>
    FiefdomSystem(SystemBuildContext context)
    {
        _data = context.Data;
        _population = context.Find<PopulationSystem>();
        _ai = context.Find<AiSystem>();
        _player = context.Find<PlayerSystem>();
        _aggro = context.Find<AggroSystem>();
        _construction = context.Find<ConstructionSystem>();
        _production = context.Find<ProductionSystem>();
        _trade = context.Find<TradeSystem>();
        _carry = context.Find<Meitou.Simulation.Carrying.CarrySystem>();
        _combat = context.Find<Meitou.Simulation.Combat.CombatSystem>();
        JobOffers.Bind(_player);
    }

    /// <summary>
    /// Isolated constructor for unit tests that exercise pure/world-level FiefdomSystem logic without a full simulation context.
    /// </summary>
    internal FiefdomSystem()
    {
        _data = null!;
    }

    /// <summary>
    /// The factory the mod registers.
    /// </summary>
    public static ITickSystem Create(SystemBuildContext context) => new FiefdomSystem(context);

    /// <summary>
    /// Writes a line to the game's log.
    /// </summary>
    internal static void Log(string line) => Context?.Log(line);

    #endregion

    #region Commands

    /// <summary>
    /// Takes the tick's Fiefdom commands.
    /// </summary>
    bool _needConvoySpeedCapSync;

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        _hookWorld = world;
        Interlocked.CompareExchange(ref s_uiSystem, this, null);
        s_byWorld.AddOrUpdate(world, this);
        if (_needConvoySpeedCapSync)
        {
            _needConvoySpeedCapSync = false;
            if (_prisonerConvoys.Count > 0 || _cappedConvoyMembers.Count > 0)
                SyncConvoySpeedCaps(world);
        }
        bool refreshView = false;
        foreach (var command in commands)
        {
            if (IsEngineViewRefreshCommand(command))
            {
                _dirty = true;
                refreshView = true;
                continue;
            }
            if (MpBridge.CommandSeat(command) > 0 && !AllowCommand(world, command)) continue;
            switch (command)
            {
                case SetTown t:
                    Apply(world, t);
                    refreshView = true;
                    break;
                case SetCityProperty cp:
                    ApplySetCityProperty(world, cp);
                    refreshView = true;
                    break;
                case SetPublicTownJobs ptj:
                    ApplySetPublicTownJobs(world, ptj);
                    refreshView = true;
                    break;
                case SetAllowMembersManage am:
                    ApplySetAllowMembersManage(world, am);
                    refreshView = true;
                    break;
                case SetAutoCageHostiles ac:
                    ApplySetAutoCageHostiles(world, ac);
                    refreshView = true;
                    break;
                case SetCiviliansJoinFights cj:
                    ApplySetCiviliansJoinFights(world, cj);
                    refreshView = true;
                    break;
                case SetLocalResidentLife lrl:
                    ApplySetLocalResidentLife(world, lrl);
                    refreshView = true;
                    break;
                case SetTownEconomy ec:
                    ApplySetTownEconomy(world, ec, command);
                    refreshView = true;
                    break;
                case SetRule p:
                    Apply(world, p);
                    refreshView = true;
                    break;
                case SetMark m:
                    Apply(world, m);
                    refreshView = true;
                    break;
                case SetLiving l:
                    Apply(world, l);
                    refreshView = true;
                    break;
                case SettlerCommand s:
                    Apply(world, s);
                    refreshView = true;
                    break;
                case SetFactionRelation r:
                    Apply(world, r);
                    break;
                case LendSquadCommand lend:
                    LendSquad(world, lend.SquadId, lend.Town, lend.Role, lend.Terms);
                    refreshView = true;
                    break;
                case TakeBackSquadCommand back:
                    TakeBackSquad(world, back.SquadId, back.Reason);
                    refreshView = true;
                    break;
                case SetJobTitle jt:
                    Apply(world, jt);
                    break;
                case SetCosmeticPost cp:
                    ApplyCosmeticPost(world, cp);
                    refreshView = true;
                    break;
                case StartHireTalk ht:
                    ApplyStartHireTalk(world, ht);
                    break;
                case HireResident hr:
                    ApplyHireResident(world, hr);
                    break;
                case CloseHireTalk cht:
                    ApplyCloseHireTalk(world, cht);
                    break;
                case RelocateResident reloc:
                    ApplyRelocateResident(world, reloc);
                    refreshView = true;
                    break;
                default:
                    if (ApplyOtherCommand(world, command))
                        refreshView = true;
                    break;
            }
        }
        if (refreshView && (_dirty || world.Buildings.Revision != _seenRevision))
        {
            EnsureTownNaturalResourceMachines(world);
            Forget(world);
            BuildStores(world, rebuildBoxes: true);
            RebuildBedFilter();
            RebuildTitles(world);
            _lastViewBuildTick = world.Tick;
            PublishBuiltView(world);
        }
    }

    static bool IsEngineViewRefreshCommand(SimCommand command) =>
        command is Meitou.Simulation.Construction.SetTownPublic
            or Meitou.Simulation.Construction.SetBuildingPublic
            or Meitou.Simulation.Locks.ToggleDoorLocksOrder
            or Meitou.Simulation.Locks.ToggleDoorsOrder
        || command.GetType().Name is "SetSiteAccessTier" or "SetSitePublicUse";

    bool ApplyOtherCommand(World world, SimCommand command) =>
        ApplyCrimeCommand(world, command)
        || ApplyBedCommand(world, command)
        || ApplyActionCommand(world, command)
        || ApplyStorageBatchCommand(world, command)
        || ApplyCaravanRouteCommand(world, command)
        || ApplyPrisonerConvoyCommand(world, command)
        || ApplyIncineratorCommand(world, command)
        || ApplyCustomJobCommand(world, command);

    /// <summary>
    /// For testing: sets the relation between the player's faction and every faction whose name is the command's (ignoring case), both ways,
    /// through the debug menu's own relation command. Logs what it did, or that no faction has the name.
    /// </summary>
    void Apply(World world, SetFactionRelation command)
    {
        if (_aggro is null) return;
        var relations = _aggro.Relations;
        int player = world.Player.Faction;
        int found = 0;
        for (int f = 0; f < relations.Count; f++)
        {
            if (f == player || !string.Equals(relations.Factions[f].Name, command.Faction, StringComparison.OrdinalIgnoreCase)) continue;
            world.Commands.Enqueue(new DebugSetRelation(player, f, command.Value) { Tick = world.Tick + 1 });
            found++;
        }
        Log(found > 0 ? $"relation with {command.Faction} set to {command.Value} (testing, {found} faction(s))" : $"no faction named {command.Faction} (testing)");
    }

    /// <summary>
    /// Tags or untags the outpost, when it still exists and the player's faction owns it. Rules, marks and settings stay, so a town switched
    /// off and on again keeps them.
    /// </summary>
    void Apply(World world, SetTown command)
    {
        if (world.Buildings.FindTown(command.Town) is not { } town || !IsHumanFaction(world, town.Owner)) return;
        if (MpBridge.CommandSeat(command) > 0 && SeatOf(world, command).FactionIndex != town.Owner) return;
        TurnTown(world, town, command.On, ActorPrefix(world, command));
    }

    /// <summary>
    /// <see cref="FiefdomApi.SetTown"/>: the same as the command, for another mod on the simulation thread. False when refused.
    /// </summary>
    internal bool SetTownApi(World world, int townNumber, bool on)
    {
        if (world.Buildings.FindTown(townNumber) is not { } town || !IsHumanFaction(world, town.Owner)) return false;
        TurnTown(world, town, on, "");
        return IsFiefdom(world, town) == on;
    }

    /// <summary>
    /// Tags or untags an outpost already checked, and tells the town's news, naming who did it with <paramref name="actor"/>.
    /// </summary>
    void TurnTown(World world, PlayerTown town, bool on, string actor)
    {
        bool was = IsFiefdom(world, town);
        string? existingKey = KeyOf(town);
        if (on == was && existingKey is not null) return;
        string key = existingKey ?? NewKey();
        town.ModTags[ModId] = (on ? OnPrefix : OffPrefix) + key;
        if (!on && was)
        {
            if (_mustered.TryGetValue(key, out var activeMuster))
                StandDownMuster(world, town, key, activeMuster);
            ReturnLentForTown(world, key, "town turned off");
            var table = world.Characters;
            foreach (var (rid, res) in _residents)
            {
                if (res.Town != key) continue;
                var c = world.LastingIds.Find(new LastingId(rid));
                if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold
                    && (cold.Orders & Meitou.Simulation.Player.CharacterOrders.Passive) != 0)
                {
                    cold.Orders &= ~Meitou.Simulation.Player.CharacterOrders.Passive;
                    Meitou.Simulation.Ai.DecisionSystem.Request(cold);
                }
            }
        }
        if (on != was) TownOf(key).Tell(world.GameHours, $"{actor}{(on ? "became a Fiefdom town" : "stopped being a Fiefdom town")}");
        InvalidateWorldIndex();
        if (on) EnsureTownNaturalResourceMachines(world);
        _dirty = true;
    }

    /// <summary>
    /// Sets or clears a building's rule, when it is the player's, stands in a Fiefdom town and can take rules.
    /// </summary>
    void Apply(World world, SetRule command)
    {
        if (OwnedInTown(world, command.Site) is not { } site || !RuleRecords.Contains(site.Record)) return;

        var rules = _rules.GetValueOrDefault(site.Id);
        rules = command.On ? rules | command.Rule : rules & ~command.Rule;
        if (rules == BuildingRule.None) _rules.Remove(site.Id);
        else _rules[site.Id] = rules;
        if (!command.On && command.Rule == BuildingRule.TownStock)
        {
            int townNum = TownOf(world, site);
            if (townNum != 0) PruneNeverSellBoxesOutsideTownStock(world, townNum);
        }
        _dirty = true;
    }

    /// <summary>
    /// Marks a storage box, when it is the player's and stands in a Fiefdom town.
    /// </summary>
    void Apply(World world, SetMark command)
    {
        if (OwnedInTown(world, command.Site) is not { } site || !StorageRecords.Contains(site.Record) || IsDisposalBox(site.Id)) return;

        if (command.Mark == StorageMark.KeepForMe)
        {
            _marks.Remove(site.Id);
            _neverSellBoxes.Remove(site.Id);
        }
        else _marks[site.Id] = command.Mark;
        _dirty = true;
    }

    /// <summary>
    /// The player's building <paramref name="id"/> (or bought city building shell) when it stands in one of the player's Fiefdom towns or active
    /// City Properties; null otherwise.
    /// </summary>
    BuildSite? OwnedInTown(World world, string id)
    {
        if (FindSiteOrShell(world, id) is not { } site) return null;
        if (FindTownByNumber(world, TownOf(world, site)) is not { } town || !IsFiefdom(world, town)) return null;
        return site.Owner == town.Owner ? site : null;
    }

    /// <summary>
    /// The player town or active City Property a building belongs to: its own outpost, its parent's outpost, or an active City Property owning the
    /// building or its host house; 0 for none.
    /// </summary>
    int TownOf(World world, BuildSite site)
    {
        if (site.Town > 0) return site.Town;
        if (site.Parent is { } parent && world.Buildings.Find(parent) is { Town: > 0 } outer) return outer.Town;
        if (_cityProperties.Count > 0 && EnsureCityPropertyRuntime(world).SiteToTown.TryGetValue(site.Id, out int cityNum))
            return cityNum;
        return 0;
    }

    /// <summary>
    /// Whether outpost or City Property <paramref name="number"/> is one of the player's and managed by Fiefdom.
    /// </summary>
    bool IsFiefdom(World world, int number) => FindTownByNumber(world, number) is { } town && IsFiefdom(world, town);

    /// <summary>
    /// Whether the outpost is the player's and a Fiefdom town.
    /// </summary>
    static bool IsFiefdom(World world, PlayerTown town) =>
        IsHumanFaction(world, town.Owner) && town.ModTags.TryGetValue(ModId, out string? tag) && tag.StartsWith(OnPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Publishes this world's latest <see cref="FiefdomView"/> into <see cref="WorldSnapshot.Extras"/> so a multiplayer server replicates it to replica clients
    /// without cross-world static leakage.
    /// </summary>
    public object? Publish(World world) => _publishedView;

    /// <summary>
    /// The town's key from its tag (on or off), or null when it has none.
    /// </summary>
    static string? KeyOf(PlayerTown town)
    {
        if (!town.ModTags.TryGetValue(ModId, out string? tag)) return null;
        if (tag.StartsWith(OnPrefix, StringComparison.Ordinal)) return tag[OnPrefix.Length..];
        if (tag.StartsWith(OffPrefix, StringComparison.Ordinal)) return tag[OffPrefix.Length..];
        return null;
    }

    /// <summary>
    /// A new town key.
    /// </summary>
    string NewKey() => $"t{++_serial}";

    /// <summary>
    /// The state of the town with <paramref name="key"/>, made when it has none.
    /// </summary>
    TownState TownOf(string key)
    {
        if (!_towns.TryGetValue(key, out var town)) _towns[key] = town = new TownState { Key = key };
        return town;
    }

    /// <summary>
    /// The player's Fiefdom towns and active City Properties now, with their states, in deterministic order (outposts by town number, then active
    /// City Properties by persisted key).
    /// </summary>
    List<(PlayerTown Town, TownState State)> LiveTowns(World world)
    {
        var list = new List<(PlayerTown, TownState)>();
        foreach (var town in world.Buildings.Towns)
            if (IsFiefdom(world, town) && KeyOf(town) is { } key) list.Add((town, TownOf(key)));
        if (_cityProperties.Count > 0)
        {
            foreach (var (cityTown, entry) in EnsureCityPropertyRuntime(world).ActiveList)
                list.Add((cityTown, TownOf(entry.Key)));
        }
        return list;
    }

    /// <summary>
    /// The Fiefdom town or active City Property with <paramref name="key"/> now, or null when none carries it.
    /// </summary>
    PlayerTown? FindTown(World world, string key)
    {
        foreach (var town in world.Buildings.Towns)
            if (IsFiefdom(world, town) && KeyOf(town) == key) return town;
        if (_cityProperties.Count > 0 && EnsureCityPropertyRuntime(world).ByKey.TryGetValue(key, out var cityTown))
            return cityTown;
        return null;
    }

    /// <summary>
    /// Gives a key to every town still carrying the first build's keyless tag.
    /// </summary>
    void KeyOldTowns(World world)
    {
        foreach (var town in world.Buildings.Towns)
        {
            if (town.ModTags.TryGetValue(ModId, out string? tag) && tag == OldTag)
            {
                town.ModTags[ModId] = OnPrefix + NewKey();
                _dirty = true;
            }
        }
    }

    #endregion

    #region The slow step

    /// <summary>
    /// Runs the settlers every second and rebuilds the view when something changed: a command, a building added, finished or removed, a load, or
    /// every <see cref="RefreshEvery"/> ticks.
    /// </summary>
    public void SlowWorld(World world)
    {
        SlowWorldSteps(world);
        ReportAllRoleChanges(world);
    }

    /// <summary>
    /// The slow step's work; see <see cref="SlowWorld"/>.
    /// </summary>
    void SlowWorldSteps(World world)
    {
        _hookWorld = world;
        Interlocked.CompareExchange(ref s_uiSystem, this, null);
        long phase = world.Tick % SettlerEvery;
        bool settle = phase == 0;
        int bedFilterVer = FiefdomApi.BedFilterVersion;
        if ((FiefdomApi.HasBedFilters || _refusedBeds.Count > 0)
            && (settle || world.Buildings.Revision != _seenRevision || _seenBedFilterVersion != bedFilterVer))
        {
            _seenBedFilterVersion = bedFilterVer;
            RefreshRefusedBeds(world);
        }
        if (_pendingVanillaReleases.Count > 0) DrainPendingVanillaReleases(world);
        if (_captiveJobs.Count > 0) CatchCaptivePickups(world);
        if (_corpseJobs.Count > 0) CatchCorpsePickups(world);
        if (_executions.Count > 0) StepExecutions(world);
        if (settle)
        {
            KeyOldTowns(world);
            EnsureTownNaturalResourceMachines(world);
            EnsureCityPropertyPublicMachines(world);
            StepReleaseAmnesty(world);
            StepSettlers(world);
            StepCosmeticPosts(world);
            StepJailors(world);
            StepSlaves(world);
            StepCorpseDisposal(world);
            StepCaptives(world);
            StepTraders(world);
            StepPrisonerConvoys(world);
            StepRelocations(world);
            StepPolicies(world);
            StepAnimals(world);
            if (world.Tick % 300 == 0) MigrateHomelessRobots(world);
            StepCrimes(world);
            StepBeds(world);
            StepCustomJobs(world);
        }
        else if (phase == 10)
        {
            StepPatrols(world);
            StepStewards(world);
        }
        if (_prisonerConvoys.Count > 0 || _cappedConvoyMembers.Count > 0)
            SyncConvoySpeedCaps(world);

        bool extTitlesChanged = SyncExternalTitleRevision();
        bool built = world.Buildings.Revision != _seenRevision;
        bool dirtyOrBuilt = _dirty || built || extTitlesChanged;
        bool simRefresh = dirtyOrBuilt || world.Tick % RefreshEvery == 0;
        bool viewRequested = IsUiSystem && Interlocked.Exchange(ref s_viewRequested, 0) != 0;

        if (!simRefresh)
        {
            if (settle) BuildStores(world, rebuildBoxes: StoresBoxesDue(world));
            if (viewRequested)
            {
                _lastViewBuildTick = world.Tick;
                PublishBuiltView(world);
            }
            return;
        }

        _seenRevision = world.Buildings.Revision;
        _dirty = false;
        Forget(world);
        BuildStores(world, rebuildBoxes: true);
        RebuildBedFilter();

        bool viewDue = dirtyOrBuilt
            || viewRequested
            || (IsUiSystem && FiefdomUi.IsWindowOpen)
            || MpBridge.SeatCount(world) > 1
            || world.Tick < _lastViewBuildTick
            || world.Tick - _lastViewBuildTick >= ClosedWindowRefreshEvery;
        if (viewDue)
        {
            _lastViewBuildTick = world.Tick;
            PublishBuiltView(world);
        }
    }

    /// <summary>
    /// Drops the rules and marks of buildings that are gone (dismantled, destroyed for good), so the save does not grow without end.
    /// </summary>
    void Forget(World world)
    {
        foreach (string id in _rules.Keys.Where(id => FindSiteOrShell(world, id) is null && !IsInactiveCityBuildingKey(world, id)).ToList()) _rules.Remove(id);
        foreach (string id in _marks.Keys.Where(id => world.Buildings.Find(id) is null).ToList()) _marks.Remove(id);
        foreach (string id in _shops.Keys.Where(id => world.Buildings.Find(id) is null).ToList()) _shops.Remove(id);
        foreach (string id in _sells.Keys.Where(id => world.Buildings.Find(id) is null).ToList()) _sells.Remove(id);
        foreach (string id in _cosmeticPosts.Where(id => world.Buildings.Find(id) is null).ToList()) _cosmeticPosts.Remove(id);
        PruneBeds(world);
        PruneDemolishedGateGuards(world);
        PruneCustomJobs(world);
        if (_visitorShopPlans.Count > 0)
            foreach (int serial in _visitorShopPlans.Keys.Where(s => !_groups.ContainsKey(s)).ToList())
                _visitorShopPlans.Remove(serial);
        if (_visitorShopDoneAt.Count > 0)
            foreach (int serial in _visitorShopDoneAt.Keys.Where(s => !_groups.ContainsKey(s)).ToList())
                _visitorShopDoneAt.Remove(serial);
        if (_cityShopperPlans.Count > 0)
        {
            foreach (string ckey in _cityShopperPlans.Keys.ToList())
                if (FindTown(world, ckey) is null)
                    CancelCityPropertyShopper(world, ckey);
        }
        if (_cityInnStays.Count > 0)
        {
            var goneTowns = _cityInnStays.Values
                .Select(static s => s.TownKey)
                .Distinct(StringComparer.Ordinal)
                .Where(k => FindTown(world, k) is null)
                .OrderBy(static k => k, StringComparer.Ordinal)
                .ToList();
            foreach (string goneKey in goneTowns)
                WakeCityInnGuestsIn(world, townKey: goneKey);
        }
        if (_cityNextInnAt.Count > 0)
        {
            foreach (string ckey in _cityNextInnAt.Keys.Where(k => FindTown(world, k) is null).ToList())
                _cityNextInnAt.Remove(ckey);
        }
        if (_disposalBoxes.Count > 0)
            foreach (string id in _disposalBoxes.Where(id => world.Buildings.Find(id) is not { } dbs || IsArmory(dbs)).ToList())
                _disposalBoxes.Remove(id);
        if (_neverSellBoxes.Count > 0)
            foreach (string id in _neverSellBoxes.Where(id => world.Buildings.Find(id) is not { } nsb || IsArmory(nsb) || IsDisposalBox(nsb.Id) || !IsTownStock(world, nsb)).ToList())
                _neverSellBoxes.Remove(id);
    }

    bool IsInactiveCityBuildingKey(World world, string buildingId)
    {
        if (_cityProperties.Count == 0) return false;
        foreach (var entry in _cityProperties.Values)
            if (world.Fixtures.OwnsBuilding(buildingId, entry.OwnerFaction)) return true;
        return false;
    }

    /// <summary>
    /// Clears any non-guard role (work post, porter, jailor, trader) held by <paramref name="id"/> before assigning a new role or hiring them out.
    /// </summary>
    void ClearOtherRoles(World world, ulong id)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        int slot = -1;
        var cold = !c.IsNone && world.Characters.TryResolveNext(c, out slot) ? world.Characters.Cold(slot) : null;
        if (_residents.TryGetValue(id, out var res) && JobUniformKeyOf(world, id) is { } oldKey && cold is not null)
            HandInJobUniform(world, cold, res.Town, oldKey);
        if (_unloadRounds.Remove(id) && cold is not null) DropRow(world, slot, cold, UnloadRow);
        if (_holders.Remove(id)) DropGiven(world, id);
        StopRoles(world, id);
    }

    #endregion

    #region Save, load and hash

    /// <summary>
    /// After a load or a new game: find the groups' platoons again and rebuild the view at the next slow step.
    /// </summary>
    public void Ready(World world, bool fromSave)
    {
        _hookWorld = world;
        Volatile.Write(ref s_uiSystem, this);
        ClearTransientRuntimeState();
        RebuildConvoyRuntimeCaches();
        SyncConvoySpeedCaps(world);
        _needConvoySpeedCapSync = _prisonerConvoys.Count > 0 || _cappedConvoyMembers.Count > 0;
        ConnectDynamicNamesFromWorld(world);
        FiefdomApi.UnregisterCrime(TestingCrimeId);
        foreach (var (rid, rrec) in _residents)
            _lastResidentStatus[rid] = ResidentStatusOf(world, rid, rrec.Town);
        FiefdomApi.Bind(world, this);
        _dirty = true;
        _reattach = true;
        Interlocked.Exchange(ref s_viewRequested, 0);
        ResetStoreCache();
        _seenBedFilterVersion = FiefdomApi.BedFilterVersion;
        RefreshRefusedBeds(world);
        ReattachLent(world);
        EnsureTownNaturalResourceMachines(world);
        if (fromSave)
        {
            MigrateLocalizedLineKeys(world);
            CleanNonGateGuards(world);
            PruneDemolishedGateGuards(world);
            ClearMusterRowsOnLoad(world);
            AdoptReloadedBedHealers(world, clearPending: false);
            AdoptReloadedCityInnGuests(world, clearPending: false);
            RecoverOrphanedTownAnimals(world);
            MigrateHomelessRobots(world);
            ClearStrayRestOrders(world);
            KeepPackages(world);
        }
        BuildStores(world, rebuildBoxes: true);
        RebuildBedFilter();
        _lastViewBuildTick = world.Tick;
        PublishBuiltView(world);
    }

    /// <summary>
    /// Writes the rules, marks, towns, groups, residents and posts.
    /// </summary>
    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(SaveVersion);
        w.Write(_rules.Count);
        foreach (var (id, rules) in _rules)
        {
            w.Write(id);
            w.Write((byte)rules);
        }
        w.Write(_marks.Count);
        foreach (var (id, mark) in _marks)
        {
            w.Write(id);
            w.Write((byte)mark);
        }
        w.Write(_serial);
        w.Write(_towns.Count);
        foreach (var town in _towns.Values) town.Write(w);
        w.Write(_groups.Count);
        foreach (var group in _groups.Values) group.Write(w);
        w.Write(_residents.Count);
        foreach (var (id, r) in _residents)
        {
            w.Write(id);
            w.Write(r.Town);
            w.Write(r.Home);
            w.Write(r.Since);
            w.Write(r.Name);
            w.Write(r.FromPlayer);
        }
        w.Write(_paidDay);
        w.Write(_starvingSince.Count);
        foreach (var (id, since) in _starvingSince)
        {
            w.Write(id);
            w.Write(since);
        }
        w.Write(_sells.Count);
        foreach (var (id, goods) in _sells)
        {
            w.Write(id);
            w.Write((byte)goods);
        }
        w.Write(_carrying.Count);
        foreach (var (id, goods) in _carrying)
        {
            w.Write(id);
            w.Write(goods.Count);
            foreach (var (record, units) in goods)
            {
                w.Write(record);
                w.Write(units);
            }
        }
        w.Write(_holders.Count);
        foreach (var (id, h) in _holders)
        {
            w.Write(id);
            w.Write(h.Town);
            w.Write(h.Site);
            w.Write((byte)h.Shift);
            w.Write(h.Offer);
            w.Write(h.CustomKind ?? "");
        }
        w.Write(_lineHours.Count);
        foreach (var (line, hours) in _lineHours)
        {
            w.Write(line);
            w.Write((byte)hours);
        }
        w.Write(_pay.Count);
        foreach (var (id, pay) in _pay)
        {
            w.Write(id);
            w.Write(pay.Worked);
            w.Write(pay.Unpaid);
        }
        w.Write(_runners.Count);
        foreach (var (id, key) in _runners)
        {
            w.Write(id);
            w.Write(key);
        }
        w.Write(_given.Count);
        foreach (var (id, jobs) in _given)
        {
            w.Write(id);
            w.Write(jobs.Count);
            foreach (var job in jobs)
            {
                w.Write((int)job.Type);
                w.Write(job.Site);
            }
        }
        w.Write(_shareOwed.Count);
        foreach (var (id, owed) in _shareOwed)
        {
            w.Write(id);
            w.Write(owed);
        }
        w.Write(_sharesToday.Count);
        foreach (var (key, cats) in _sharesToday)
        {
            w.Write(key);
            w.Write(cats);
        }
        w.Write(_shops.Count);
        foreach (var (id, shop) in _shops)
        {
            w.Write(id);
            w.Write(shop.BuySurplus);
            w.Write(shop.NextTrickle);
            w.Write(shop.TrickleSeq);
        }
        w.Write(_playerCutToday.Count);
        foreach (var (key, cats) in _playerCutToday)
        {
            w.Write(key);
            w.Write(cats);
        }
        WriteLent(w);
        WriteTitles(w);
        w.Write(_cosmeticPosts.Count);
        foreach (string site in _cosmeticPosts) w.Write(site);
        w.Write(_jailors.Count);
        foreach (var (id, key) in _jailors)
        {
            w.Write(id);
            w.Write(key);
        }
        w.Write(_traders.Count);
        foreach (var (id, key) in _traders)
        {
            w.Write(id);
            w.Write(key);
        }
        w.Write(_traderTrips.Count);
        foreach (var (id, trip) in _traderTrips)
        {
            w.Write(id);
            trip.Write(w);
        }
        w.Write(_directTakingsToday.Count);
        foreach (var (key, cats) in _directTakingsToday)
        {
            w.Write(key);
            w.Write(cats);
        }
        w.Write(_traderProfitToday.Count);
        foreach (var (key, cats) in _traderProfitToday)
        {
            w.Write(key);
            w.Write(cats);
        }
        w.Write(_yesterdayTakings.Count);
        foreach (var (key, t) in _yesterdayTakings)
        {
            w.Write(key);
            w.Write(t.MerchantCut);
            w.Write(t.DirectSales);
            w.Write(t.TraderProfit);
        }
        w.Write(_caravanGuards.Count);
        foreach (var (id, key) in _caravanGuards)
        {
            w.Write(id);
            w.Write(key);
        }
        w.Write(_slaves.Count);
        foreach (var (id, s) in _slaves)
        {
            w.Write(id);
            w.Write(s.Town);
            w.Write(s.Name);
            w.Write(s.CageId);
            w.Write(s.WorkSite);
        }
        w.Write(_animals.Count);
        foreach (var (id, a) in _animals)
        {
            w.Write(id);
            a.Write(w);
        }
        w.Write(_handlers.Count);
        foreach (var (id, key) in _handlers)
        {
            w.Write(id);
            w.Write(key);
        }
        w.Write(_packManifests.Count);
        foreach (var (id, records) in _packManifests.OrderBy(p => p.Key))
        {
            w.Write(id);
            w.Write(records.Count);
            foreach (string rec in records) w.Write(rec);
        }
        WriteCaravans(w);
        WriteRoads(w);
        WritePatrols(w);
        WriteSentences(w);
        WriteGuards(w);
        WriteBeds(w);
        WriteCustomJobs(w);
        WriteCrimes(w);
        WriteCaravanTrade(w);
        WriteErrands(w);
        WritePolicies(w);
        w.Write(_linePlaces.Count);
        foreach (var (line, places) in _linePlaces)
        {
            w.Write(line);
            w.Write(places);
        }
        w.Write(_lineSexRules.Count);
        foreach (var (line, rule) in _lineSexRules)
        {
            w.Write(line);
            w.Write((byte)rule);
        }
        w.Write(_pendingDismiss.Count);
        foreach (ulong pid in _pendingDismiss) w.Write(pid);
        WritePrisonerConvoys(w);
        WriteLocalLife(w);
        WriteCityProperties(w);
        WriteRecruitTries(w);
        WriteRelocations(w);
        w.Write(_hijackedHaulRecords.Count);
        foreach (string rec in _hijackedHaulRecords) w.Write(rec);
        w.Write(_visitorShopPlans.Count);
        foreach (var (serial, plan) in _visitorShopPlans)
        {
            w.Write(serial);
            w.Write(plan.CounterIds.Count);
            foreach (string cid in plan.CounterIds) w.Write(cid);
            w.Write(plan.NextIndex);
            w.Write(plan.BoughtTotal);
            w.Write(plan.SpentTotal);
            w.Write(plan.PlayerCutTotal);
            w.Write(plan.TouchedCounters);
            w.Write(plan.StalledWalks);
            w.Write(plan.BestDist3D);
            w.Write(plan.TradingTargetId);
        }
        w.Write(_disposalBoxes.Count);
        foreach (string db in _disposalBoxes) w.Write(db);
        w.Write(_neverSellBoxes.Count);
        foreach (string ns in _neverSellBoxes) w.Write(ns);
        WriteReleaseAmnesty(w);
    }

    /// <summary>
    /// Reads what <see cref="Write"/> wrote (format 1 has only purposes and marks). A newer format than this build knows is left unread, keeping
    /// nothing.
    /// </summary>
    public void Read(Stream stream)
    {
        using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        ClearTransientRuntimeState();
        ClearReleaseAmnesty();
        _hijackedHaulRecords.Clear();
        _visitorShopPlans.Clear();
        _disposalBoxes.Clear();
        _neverSellBoxes.Clear();
        _rules.Clear();
        _marks.Clear();
        _towns.Clear();
        _groups.Clear();
        _residents.Clear();
        _starvingSince.Clear();
        _pendingDismiss.Clear();
        _holders.Clear();
        _sells.Clear();
        _carrying.Clear();
        _lineHours.Clear();
        _linePlaces.Clear();
        _lineSexRules.Clear();
        _pay.Clear();
        _runners.Clear();
        _given.Clear();
        _shareOwed.Clear();
        _sharesToday.Clear();
        _shops.Clear();
        _playerCutToday.Clear();
        _lent.Clear();
        _titles.Clear();
        _cosmeticPosts.Clear();
        _jailors.Clear();
        _patrolGuards.Clear();
        _gateGuards.Clear();
        _slaves.Clear();
        _townSlaveOwners = [];
        _publishedView = FiefdomView.Empty;
        _charTitles = [];
        if (IsUiSystem)
        {
            MapHiddenCharacters = [];
            MapMobileCharacters = [];
            s_charTitles = [];
            View = FiefdomView.Empty;
            Interlocked.CompareExchange(ref s_uiSystem, null, this);
        }
        _animals.Clear();
        _handlers.Clear();
        _packManifests.Clear();
        _packCargoRepairPending = true;
        _traders.Clear();
        _caravanGuards.Clear();
        _caravans.Clear();
        _benchedGuards.Clear();
        _benchedAnimals.Clear();
        _roadHomeless.Clear();
        ClearPatrols();
        _sentences.Clear();
        _policySentences.Clear();
        _enslavedAt.Clear();
        ClearCrimeState();
        ClearBedState();
        ClearCustomJobState();
        ClearPrisonerConvoyState();
        ClearLocalLifeState();
        ClearCityPropertyState();
        ClearRecruitState();
        ClearRelocationState();
        _errands.Clear();
        _caravanTradedAt.Clear();
        _caravansFromOldSave = false;
        _caravanAnimalsFromOldSave = false;
        _traderTrips.Clear();
        _directTakingsToday.Clear();
        _traderProfitToday.Clear();
        _yesterdayTakings.Clear();
        _loadedLent = null;
        _nextLentKey = 1;
        _adoptJobs = false;
        _paidDay = -1;
        _serial = 0;
        int version = r.ReadInt32();
        if (version > SaveVersion) return;

        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string id = r.ReadString();
            byte value = r.ReadByte();
            var rules = version >= 4 ? (BuildingRule)value
                : value == (byte)OldPurpose.Home ? BuildingRule.Residents
                : value == (byte)OldPurpose.Storehouse ? BuildingRule.TownStock : BuildingRule.None;
            if (rules != BuildingRule.None) _rules[id] = rules;
        }
        for (int n = r.ReadInt32(); n > 0; n--) _marks[r.ReadString()] = (StorageMark)r.ReadByte();
        if (version >= 2)
        {
            _serial = r.ReadInt32();
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                var town = TownState.Read(r, version);
                _towns[town.Key] = town;
            }
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                var group = SettlerGroup.Read(r, version);
                _groups[group.Serial] = group;
            }
            for (int n = r.ReadInt32(); n > 0; n--)
                _residents[r.ReadUInt64()] = new Resident(r.ReadString(), r.ReadString(), r.ReadDouble(), r.ReadString(), version >= 13 && r.ReadBoolean());
        }
        if (version >= 3)
        {
            _paidDay = r.ReadInt32();
            for (int n = r.ReadInt32(); n > 0; n--) _starvingSince[r.ReadUInt64()] = r.ReadDouble();
        }
        if (version >= 4)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _sells[r.ReadString()] = (Goods)r.ReadByte();
            for (int n = version >= 5 ? r.ReadInt32() : 0; n > 0; n--)
            {
                var goods = new SortedDictionary<string, int>(StringComparer.Ordinal);
                ulong id = r.ReadUInt64();
                for (int m = r.ReadInt32(); m > 0; m--) goods[r.ReadString()] = r.ReadInt32();
                _carrying[id] = goods;
            }
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                ulong id = r.ReadUInt64();
                string town = r.ReadString();
                string site = r.ReadString();
                var shift = (Shift)r.ReadByte();
                int offer = version >= 10 ? r.ReadInt32() : 0;
                string? custom = version >= 17 ? (r.ReadString() is { Length: > 0 } ck ? ck : null) : null;
                _holders[id] = new PostHolder(town, site, shift, offer, custom);
            }
        }
        if (version >= 6)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _lineHours[r.ReadString()] = (Hours)r.ReadByte();
            for (int n = r.ReadInt32(); n > 0; n--) _pay[r.ReadUInt64()] = new PayState { Worked = r.ReadByte(), Unpaid = r.ReadByte() };
        }
        if (version >= 7)
            for (int n = r.ReadInt32(); n > 0; n--) _runners[r.ReadUInt64()] = r.ReadString();
        if (version >= 10) ReadGiven(r);
        else _adoptJobs = version >= 4;
        if (version >= 11)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _shareOwed[r.ReadUInt64()] = r.ReadInt64();
            for (int n = r.ReadInt32(); n > 0; n--) _sharesToday[r.ReadString()] = r.ReadInt64();
        }
        if (version >= 12)
        {
            for (int n = r.ReadInt32(); n > 0; n--)
                _shops[r.ReadString()] = new ShopState { BuySurplus = r.ReadBoolean(), NextTrickle = r.ReadDouble(), TrickleSeq = r.ReadInt32() };
            for (int n = r.ReadInt32(); n > 0; n--) _playerCutToday[r.ReadString()] = r.ReadInt64();
        }
        if (version >= 17)
        {
            ReadLent(r);
            if (r.BaseStream.Position < r.BaseStream.Length) ReadTitles(r, version);
        }
        if (version >= 18)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _cosmeticPosts.Add(r.ReadString());
            for (int n = r.ReadInt32(); n > 0; n--) _jailors[r.ReadUInt64()] = r.ReadString();
            for (int n = r.ReadInt32(); n > 0; n--) _traders[r.ReadUInt64()] = r.ReadString();
            for (int n = r.ReadInt32(); n > 0; n--) _traderTrips[r.ReadUInt64()] = TraderTrip.Read(r, version);
            for (int n = r.ReadInt32(); n > 0; n--) _directTakingsToday[r.ReadString()] = r.ReadInt64();
            for (int n = r.ReadInt32(); n > 0; n--) _traderProfitToday[r.ReadString()] = r.ReadInt64();
            for (int n = r.ReadInt32(); n > 0; n--) _yesterdayTakings[r.ReadString()] = new TownTakings(r.ReadInt64(), r.ReadInt64(), r.ReadInt64());
        }
        if (version >= 19)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _caravanGuards[r.ReadUInt64()] = r.ReadString();
        }
        if (version >= 20)
        {
            for (int n = r.ReadInt32(); n > 0; n--)
                _slaves[r.ReadUInt64()] = new SlaveRecord { Town = r.ReadString(), Name = r.ReadString(), CageId = r.ReadString(), WorkSite = r.ReadString() };
        }
        if (version >= 22)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _animals[r.ReadUInt64()] = TownAnimal.Read(r);
            for (int n = r.ReadInt32(); n > 0; n--) _handlers[r.ReadUInt64()] = r.ReadString();
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                ulong id = r.ReadUInt64();
                int cnt = r.ReadInt32();
                var list = new List<string>(cnt);
                for (int j = 0; j < cnt; j++) list.Add(r.ReadString());
                _packManifests[id] = list;
            }
        }
        if (version >= 23) ReadCaravans(r, version);
        else
        {
            _caravansFromOldSave = _traders.Count > 0;
            _caravanAnimalsFromOldSave = true;
        }
        if (version >= 24) ReadRoads(r);
        if (version >= 27) ReadPatrols(r);
        if (version >= 28) ReadSentences(r);
        if (version >= 29) ReadGuards(r);
        else MigrateOldGuards();
        if (version >= 31) ReadBeds(r);
        if (version >= 32) ReadCustomJobs(r);
        if (version >= 33) ReadCrimes(r);
        if (version >= 34)
        {
            ReadCaravanTrade(r);
            ReadErrands(r);
        }
        if (version >= 36) ReadPolicies(r);
        if (version >= 37)
            for (int n = r.ReadInt32(); n > 0; n--) _linePlaces[r.ReadString()] = r.ReadInt32();
        if (version >= 38)
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                string line = r.ReadString();
                var rule = (WorkSexRule)r.ReadByte();
                if (rule is WorkSexRule.MenOnly or WorkSexRule.WomenOnly) _lineSexRules[line] = rule;
            }
        if (version >= 41)
            for (int n = r.ReadInt32(); n > 0; n--) _pendingDismiss.Add(r.ReadUInt64());
        if (version >= 42)
            ReadPrisonerConvoys(r, version);
        if (version >= 43)
            ReadLocalLife(r, version);
        if (version >= 44)
            ReadCityProperties(r);
        if (version >= 45)
        {
            ReadRecruitTries(r);
            ReadRelocations(r);
        }
        if (version >= 46)
        {
            for (int n = r.ReadInt32(); n > 0; n--) _hijackedHaulRecords.Add(r.ReadString());
            for (int n = r.ReadInt32(); n > 0; n--)
            {
                int serial = r.ReadInt32();
                var plan = new VisitorShopPlan();
                for (int c = r.ReadInt32(); c > 0; c--) plan.CounterIds.Add(r.ReadString());
                plan.NextIndex = r.ReadInt32();
                plan.BoughtTotal = r.ReadInt32();
                plan.SpentTotal = r.ReadInt64();
                plan.PlayerCutTotal = r.ReadInt64();
                plan.TouchedCounters = r.ReadBoolean();
                plan.StalledWalks = r.ReadInt32();
                plan.BestDist3D = r.ReadSingle();
                plan.TradingTargetId = r.ReadString();
                _visitorShopPlans[serial] = plan;
            }
            for (int n = r.ReadInt32(); n > 0; n--) _disposalBoxes.Add(r.ReadString());
            for (int n = r.ReadInt32(); n > 0; n--) _neverSellBoxes.Add(r.ReadString());
        }
        if (version >= 48)
            ReadReleaseAmnesty(r);
        _dirty = true;
    }

    /// <summary>
    /// Reads the jobs Fiefdom gave each townsperson (format 10).
    /// </summary>
    void ReadGiven(BinaryReader r)
    {
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            var jobs = new List<GivenJob>();
            for (int m = r.ReadInt32(); m > 0; m--) jobs.Add(new GivenJob((TaskType)r.ReadInt32(), r.ReadString()));
            _given[id] = jobs;
        }
    }

    /// <summary>
    /// Adds the mod's state to the world's state hash (the town tags are hashed with the towns).
    /// </summary>
    public void Hash(ref StateHasher hasher)
    {
        HashSentences(ref hasher);
        HashPolicies(ref hasher);
        foreach (var (line, places) in _linePlaces)
        {
            hasher.Add(Rng.StableHash(line));
            hasher.Add(places + 1200);
        }
        foreach (var (line, rule) in _lineSexRules)
        {
            hasher.Add(Rng.StableHash(line));
            hasher.Add((int)rule + 1250);
        }
        foreach (ulong pid in _pendingDismiss) hasher.Add(pid ^ 0x51A7E000UL);
        HashGuards(ref hasher);
        HashCrimes(ref hasher);
        HashBeds(ref hasher);
        HashCustomJobs(ref hasher);
        foreach (var (id, rules) in _rules)
        {
            hasher.Add(Rng.StableHash(id));
            hasher.Add((int)rules);
        }
        foreach (var (id, mark) in _marks)
        {
            hasher.Add(Rng.StableHash(id));
            hasher.Add((int)mark + 100);
        }
        hasher.Add(_serial);
        foreach (var town in _towns.Values) town.Hash(ref hasher);
        foreach (var group in _groups.Values)
        {
            hasher.Add(group.Serial);
            hasher.Add((int)group.Stage);
            hasher.Add(group.Accepted);
            hasher.Add(group.Walks);
            hasher.Add(group.Visiting);
            hasher.Add(group.Trading);
            hasher.Add(group.Shopped);
            hasher.Add(group.StayedNight);
            hasher.Add(double.IsNaN(group.LeaveAt) ? -1.0 : group.LeaveAt);
        }
        foreach (var (id, r) in _residents)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(r.Home));
            hasher.Add(r.FromPlayer);
        }
        hasher.Add(_paidDay);
        foreach (var (id, since) in _starvingSince)
        {
            hasher.Add(id);
            hasher.Add(since);
        }
        foreach (var (id, goods) in _sells)
        {
            hasher.Add(Rng.StableHash(id));
            hasher.Add((int)goods + 200);
        }
        foreach (var (id, goods) in _carrying)
            foreach (var (record, units) in goods)
            {
                hasher.Add(id);
                hasher.Add(Rng.StableHash(record));
                hasher.Add(units);
            }
        foreach (var (id, h) in _holders)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(h.Site));
            hasher.Add((int)h.Shift);
            hasher.Add(h.Offer);
            if (h.CustomKind is not null) hasher.Add(Rng.StableHash(h.CustomKind) + 17);
        }
        foreach (var (line, hours) in _lineHours)
        {
            hasher.Add(Rng.StableHash(line));
            hasher.Add((int)hours + 300);
        }
        foreach (var (id, pay) in _pay)
        {
            hasher.Add(id);
            hasher.Add(pay.Worked + pay.Unpaid * 4);
        }
        foreach (var (id, key) in _runners)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(key) + 400);
        }
        foreach (var (id, jobs) in _given)
            foreach (var job in jobs)
            {
                hasher.Add(id);
                hasher.Add((int)job.Type);
                hasher.Add(Rng.StableHash(job.Site));
            }
        foreach (var (id, owed) in _shareOwed)
        {
            hasher.Add(id);
            hasher.Add(owed + 500);
        }
        foreach (var (key, cats) in _sharesToday)
        {
            hasher.Add(Rng.StableHash(key));
            hasher.Add(cats + 600);
        }
        foreach (var (id, shop) in _shops)
        {
            hasher.Add(Rng.StableHash(id));
            hasher.Add(shop.BuySurplus);
            hasher.Add(double.IsNaN(shop.NextTrickle) ? -1.0 : shop.NextTrickle);
            hasher.Add(shop.TrickleSeq + 700);
        }
        foreach (var (key, cats) in _playerCutToday)
        {
            hasher.Add(Rng.StableHash(key));
            hasher.Add(cats + 800);
        }
        HashLent(ref hasher);
        HashTitles(ref hasher);
        foreach (string site in _cosmeticPosts) hasher.Add(Rng.StableHash(site) + 900);
        foreach (var (id, key) in _jailors)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(key) + 910);
        }
        foreach (var (id, key) in _traders)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(key) + 920);
        }
        foreach (var (id, key) in _caravanGuards)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(key) + 925);
        }
        foreach (var (id, trip) in _traderTrips)
        {
            hasher.Add(id);
            trip.Hash(ref hasher);
        }
        foreach (var (key, cats) in _directTakingsToday)
        {
            hasher.Add(Rng.StableHash(key));
            hasher.Add(cats + 930);
        }
        foreach (var (key, cats) in _traderProfitToday)
        {
            hasher.Add(Rng.StableHash(key));
            hasher.Add(cats + 940);
        }
        foreach (var (key, t) in _yesterdayTakings)
        {
            hasher.Add(Rng.StableHash(key));
            hasher.Add(t.Total + 950);
        }
        foreach (var (id, s) in _slaves)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(s.Town) + 960);
            hasher.Add(Rng.StableHash(s.CageId));
            hasher.Add(Rng.StableHash(s.WorkSite));
        }
        foreach (var (id, a) in _animals)
        {
            hasher.Add(id);
            a.Hash(ref hasher);
        }
        foreach (var (id, key) in _handlers)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(key) + 970);
        }
        foreach (var (id, records) in _packManifests.OrderBy(p => p.Key))
        {
            hasher.Add(id);
            hasher.Add(records.Count);
            foreach (string rec in records) hasher.Add(Rng.StableHash(rec) + 980);
        }
        HashCaravans(ref hasher);
        HashPatrols(ref hasher);
        HashRoads(ref hasher);
        HashCaravanTrade(ref hasher);
        HashErrands(ref hasher);
        HashPrisonerConvoys(ref hasher);
        HashLocalLife(ref hasher);
        HashCityProperties(ref hasher);
        HashRecruitTries(ref hasher);
        HashRelocations(ref hasher);
        hasher.Add(_hijackedHaulRecords.Count + 1400);
        foreach (string rec in _hijackedHaulRecords) hasher.Add(Rng.StableHash(rec) + 1401);
        hasher.Add(_visitorShopPlans.Count + 1410);
        foreach (var (serial, plan) in _visitorShopPlans)
        {
            hasher.Add(serial + 1411);
            hasher.Add(plan.CounterIds.Count);
            foreach (string cid in plan.CounterIds) hasher.Add(Rng.StableHash(cid) + 1413);
            hasher.Add(plan.NextIndex);
            hasher.Add(plan.BoughtTotal);
            hasher.Add(plan.SpentTotal);
            hasher.Add(plan.PlayerCutTotal);
            hasher.Add(plan.TouchedCounters);
            hasher.Add(plan.StalledWalks);
            hasher.Add(float.IsFinite(plan.BestDist3D) ? plan.BestDist3D : -1f);
            hasher.Add(Rng.StableHash(plan.TradingTargetId) + 1417);
        }
        hasher.Add(_disposalBoxes.Count + 1423);
        foreach (string db in _disposalBoxes) hasher.Add(Rng.StableHash(db) + 1427);
        hasher.Add(_neverSellBoxes.Count + 1429);
        foreach (string ns in _neverSellBoxes) hasher.Add(Rng.StableHash(ns) + 1433);
        HashReleaseAmnesty(ref hasher);
    }

    #endregion
}
