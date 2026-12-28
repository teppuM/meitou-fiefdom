using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;

namespace Fiefdom;

/// <summary>
/// Which of the player's storage boxes Fiefdom's townspeople may use when the game picks one for them, built in the serial slow step and read from
/// the AI's worker threads: each of the mod's squads (homes and guardhouses) with its town, each of the player's complete storage boxes with
/// the town whose town stock it is (0 for a box kept for the player), and which of those boxes are specialized (restricted by item list or item
/// type rather than general storage). Never changed once built; a new one replaces it, so reading it from any thread is safe.
/// </summary>
sealed class TownStores
{
    /// <summary>
    /// A mod squad's town when its home or guardhouse is gone: no box of the player's matches it.
    /// Uses <see cref="int.MinValue"/> so negative City Property town numbers (<c>-1, -2, ...</c>) never collide.
    /// </summary>
    public const int NoTown = int.MinValue;

    /// <summary>
    /// None: no Fiefdom squads or town slaves, so every storage is allowed.
    /// </summary>
    public static readonly TownStores Empty = new([], [], new Dictionary<string, int>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));

    /// <summary>
    /// Each of the mod's squads, by squad id, with its town's number (<see cref="NoTown"/> when its building is gone).
    /// </summary>
    readonly Dictionary<int, int> _squadTown;

    /// <summary>
    /// Each live enslaved town worker, by character id, with their town's number.
    /// </summary>
    readonly Dictionary<CharacterId, int> _slaveTown;

    /// <summary>
    /// Each of the player's complete storage boxes, by building id, with the number of the town whose town stock it is (0 for a kept box).
    /// </summary>
    readonly Dictionary<string, int> _boxTown;

    /// <summary>
    /// Complete player storage boxes that are specialized (<c>StorageLimit.Count &gt; 0</c> or <c>ItemTypeLimit != Item</c>).
    /// </summary>
    readonly HashSet<string> _specialized;

    /// <summary>
    /// A snapshot of the squads, town slaves, boxes, and specialized box ids; the collections are never changed afterwards.
    /// </summary>
    public TownStores(Dictionary<int, int> squadTown, Dictionary<CharacterId, int> slaveTown, Dictionary<string, int> boxTown, HashSet<string> specialized)
    {
        _squadTown = squadTown;
        _slaveTown = slaveTown;
        _boxTown = boxTown;
        _specialized = specialized;
    }

    bool TryTownOf(World world, CharacterId who, out int town)
    {
        if (_slaveTown.Count > 0 && _slaveTown.TryGetValue(who, out town)) return true;
        if (_squadTown.Count > 0)
        {
            var table = world.Characters;
            if (table.IsAlive(who) && table.Cold(who.Slot) is { } cold && _squadTown.TryGetValue(cold.SquadId, out town))
                return true;
        }
        town = 0;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="who"/> may use <paramref name="storage"/>: anyone not of the mod's squads or town slaves may use anything (the
    /// game's own rules); a townsperson, guard, or enslaved town worker may use any storage that is not one of the player's boxes (a machine,
    /// someone else's container) and, of the player's boxes, only the town stock of their own town. Reads only the last finished tick's state
    /// (<see cref="CharacterTable.IsAlive"/> and the character's cold data, which the parallel steps do not change). Thread-safe, and allocates nothing.
    /// </summary>
    public bool Allows(World world, CharacterId who, string storage)
    {
        if (_squadTown.Count == 0 && _slaveTown.Count == 0) return true;
        if (!_boxTown.TryGetValue(storage, out int boxTown)) return true;
        if (!TryTownOf(world, who, out int town)) return true;

        return boxTown == town;
    }

    /// <summary>
    /// For <see cref="StorageUse.Put"/> by a Fiefdom townsperson or enslaved worker into their own town's town stock, ranks general storage chests
    /// (and guardhouse armories) as <see cref="StoragePriority.Deferred"/> so specialized storage containers (<see cref="StoragePriority.Normal"/>)
    /// win over them regardless of distance, while any player-set box priority (such as <see cref="StoragePriority.Preferred"/> on a general chest)
    /// still outranks unset specialized containers in <see cref="World.StorageRank(CharacterId, string, StorageUse, string?)"/>. Thread-safe, and
    /// allocates nothing.
    /// </summary>
    public StoragePriority Priority(World world, CharacterId who, string storage, StorageUse use)
    {
        if (use != StorageUse.Put || (_squadTown.Count == 0 && _slaveTown.Count == 0)) return StoragePriority.Normal;
        if (!_boxTown.TryGetValue(storage, out int boxTown)) return StoragePriority.Normal;
        if (!TryTownOf(world, who, out int town)) return StoragePriority.Normal;
        if (boxTown != town) return StoragePriority.Forbidden;

        return _specialized.Contains(storage) ? StoragePriority.Normal : StoragePriority.Deferred;
    }
}

public sealed partial class FiefdomSystem : IStorageFilter, IStoragePriority, IDitchItemFilter
{
    #region Storage use

    /// <summary>
    /// The news line a town with townspeople and no town stock gets.
    /// </summary>
    const string NoStockLine = "No town stock: townspeople eat and work only from boxes marked Town stock, never from yours";

    /// <summary>
    /// The latest snapshot of which boxes the townspeople may use, for the storage searches on any thread.
    /// </summary>
    volatile TownStores _stores = TownStores.Empty;

    /// <summary>
    /// Characters whose carried items are kept out of automatic resource ditching (all assigned caravan traders, plus active porters, jailors and
    /// beast handlers). Replaced atomically once a game second for lock-free parallel reads.
    /// </summary>
    volatile HashSet<CharacterId> _keepDitch = [];

    /// <summary>
    /// Per-world lookup from <see cref="World"/> to its <see cref="FiefdomSystem"/> so <see cref="IsTownSlave"/> stays strictly per-world even
    /// when multiple worlds run concurrently in one process.
    /// </summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<World, FiefdomSystem> s_byWorld = new();

    /// <summary>
    /// Live enslaved town workers' <see cref="CharacterId"/>s mapped to their owning faction index, for lock-free reads by the inventory access hook.
    /// </summary>
    volatile Dictionary<CharacterId, int> _townSlaveOwners = [];

    /// <summary>
    /// Grants free inventory access to managed Fiefdom town slaves for characters of the slave's owning faction only (so rival clans in Free Clans
    /// mode cannot loot another faction's town slaves without theft).
    /// </summary>
    public Meitou.Simulation.Carrying.InventoryAccess Access(World world, in Meitou.Simulation.Carrying.InventoryAccessAsk ask)
    {
        var map = _townSlaveOwners;
        if (map.Count > 0 && map.TryGetValue(ask.Target, out int ownerFaction))
        {
            if (ask.Opener.IsNone) return new Meitou.Simulation.Carrying.InventoryAccess(true, true);
            if (world.Characters.TryResolveNext(ask.Opener, out int oSlot) && world.Characters.Cold(oSlot) is { } oCold && oCold.Faction == ownerFaction)
                return new Meitou.Simulation.Carrying.InventoryAccess(true, true);
        }
        return ask.Access;
    }

    /// <summary>
    /// Whether <paramref name="target"/> is currently a managed Fiefdom town slave in <paramref name="world"/> (lock-free, safe on any thread).
    /// </summary>
    public static bool IsTownSlave(World world, CharacterId target)
    {
        if (!s_byWorld.TryGetValue(world, out var sys)) return false;
        var map = sys._townSlaveOwners;
        return map.Count > 0 && map.ContainsKey(target);
    }

    /// <summary>
    /// Live Fiefdom residents, animals and town slaves' <see cref="CharacterId"/>s (excluding mobile patrols, caravans, convoys, and relocating
    /// residents) whose map pins hide when <see cref="FiefdomSettings.HideSettlersOnMap"/> is enabled.
    /// </summary>
    internal static volatile HashSet<CharacterId> MapHiddenCharacters = [];

    /// <summary>
    /// Live mobile Fiefdom characters (patrols, caravans, pack/guard animals, prisoner convoy escorts, in-transit captives, and relocating
    /// residents) mapped to their owning faction index, drawn in bright cyan on the world map regardless of resident hiding.
    /// </summary>
    internal static volatile Dictionary<CharacterId, int> MapMobileCharacters = [];

    /// <summary>
    /// Immediately adds <paramref name="lastingId"/> to <see cref="_keepDitch"/> so a newly assigned trader never gets hijacked by resource ditching
    /// before the next 1-second <see cref="BuildStores"/> refresh.
    /// </summary>
    void ProtectFromDitchNow(World world, ulong lastingId)
    {
        if (world.LastingIds.Find(new LastingId(lastingId)) is not { IsNone: false } c) return;
        var next = new HashSet<CharacterId>(_keepDitch) { c };
        _keepDitch = next;
    }

    /// <summary>
    /// Keeps carried items with town traders, porters, jailors and beast handlers so resident resource ditching never dumps their cargo.
    /// </summary>
    public bool Keeps(World world, in DitchItemAsk ask) => _keepDitch.Count > 0 && _keepDitch.Contains(ask.Character);

    /// <summary>
    /// Asked by the game for each storage its own searches would pick for a character (a meal, a machine's input or output, a stash, building
    /// materials): Fiefdom's townspeople and guards use only their own town's town stock among the player's boxes, so a box marked Keep for me
    /// stays the player's. The player's own characters, other squads and what the player does by hand are never refused. Called on the AI's
    /// worker threads, up to many times a tick; with no Fiefdom squads it is one count check.
    /// </summary>
    public bool Allows(World world, CharacterId who, string storage, StorageUse use, string? record) => _stores.Allows(world, who, storage);

    /// <summary>
    /// Ranks specialized town-stock storage ahead of general storage chests when a Fiefdom townsperson deposits items (<see cref="StorageUse.Put"/>),
    /// so ditched resources and hauled outputs land in dedicated containers before general chests. Player-set box priorities still win.
    /// </summary>
    public StoragePriority Priority(World world, CharacterId who, string storage, StorageUse use, string? record) =>
        _stores.Priority(world, who, storage, use);

    /// <summary>
    /// Builds a new snapshot from the mod's squads and the player's boxes, and tells a Fiefdom town with townspeople and no town stock how to
    /// give them some. Runs in the serial slow step once a game second, and when a save has loaded or a new game started.
    /// </summary>
    ulong _lastStoresSignature;
    bool _hasStoresSignature;
    long _lastStoresBoxTick = -1000;

    void ResetStoreCache()
    {
        _lastStoresSignature = 0;
        _hasStoresSignature = false;
        _lastStoresBoxTick = -1000;
    }

    ulong ComputeStoreSignature(World world)
    {
        ulong sig = 14695981039346656037UL;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            sig ^= (ulong)squad.Id * 1099511628211UL ^ Rng.StableHash(tag);
            sig *= 1099511628211UL;
        }
        foreach (var (slaveId, rec) in _slaves)
        {
            sig ^= slaveId ^ Rng.StableHash(rec.Town);
            sig *= 1099511628211UL;
        }
        foreach (var def in _customJobs.Values)
            foreach (var d in def.Duties)
                if (d.Kind == CustomDutyKind.HaulStorage && d.Site.Length > 0)
                    sig = (sig ^ Rng.StableHash(d.Site)) * 1099511628211UL;
        return sig;
    }

    bool StoresBoxesDue(World world) =>
        !_hasStoresSignature
        || world.Tick < _lastStoresBoxTick
        || world.Tick - _lastStoresBoxTick >= SettlerEvery * 5
        || ComputeStoreSignature(world) != _lastStoresSignature;

    /// <summary>
    /// Refreshes lock-free character sets every second, and rebuilds the town squad/box snapshot when buildings, rules, marks, squads, slaves,
    /// custom hauling duties, or the periodic safety interval require it.
    /// </summary>
    void BuildStores(World world, bool rebuildBoxes = true)
    {
        if (_traders.Count == 0 && _traderTrips.Count == 0 && _rounds.Count == 0 && _jailorRounds.Count == 0 && _handlerRounds.Count == 0 && _unloadRounds.Count == 0 && _butcherRounds.Count == 0 && _incinerateRounds.Count == 0 && _carrying.Count == 0)
        {
            if (_keepDitch.Count > 0) _keepDitch = [];
        }
        else
        {
            var keep = new HashSet<CharacterId>();
            foreach (ulong id in _traders.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _traderTrips.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _rounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _jailorRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _handlerRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _unloadRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _butcherRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _incinerateRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (var (id, goods) in _carrying)
            {
                bool any = false;
                foreach (int u in goods.Values)
                    if (u > 0) { any = true; break; }
                if (any && world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            }
            _keepDitch = keep;
        }

        // Refresh per-world lock-free CharacterId sets for inventory access and world map marker filter hooks.
        s_byWorld.AddOrUpdate(world, this);
        if (_slaves.Count == 0)
        {
            if (_townSlaveOwners.Count > 0) _townSlaveOwners = [];
        }
        else
        {
            var slaveOwners = new Dictionary<CharacterId, int>();
            foreach (var (id, rec) in _slaves)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c)
                    slaveOwners[c] = TownOwnerIndex(world, rec.Town);
            _townSlaveOwners = slaveOwners;
        }

        // Only publish world-map marker hiding and cyan mobile tracking from the active UI world when multiple World instances exist.
        if (IsUiSystem)
        {
            if (_residents.Count == 0 && _animals.Count == 0 && _slaves.Count == 0
                && _prisonerConvoys.Count == 0 && _relocations.Count == 0)
            {
                if (MapHiddenCharacters.Count > 0) MapHiddenCharacters = [];
                if (MapMobileCharacters.Count > 0) MapMobileCharacters = [];
            }
            else
            {
                MapHiddenCharacters = BuildMapHiddenSet(world);
                MapMobileCharacters = BuildMapMobileMap(world);
            }
        }

        if (!rebuildBoxes) return;

        _lastStoresSignature = ComputeStoreSignature(world);
        _hasStoresSignature = true;
        _lastStoresBoxTick = world.Tick;

        var squads = SquadTowns(world);
        var slaves = SlaveTowns(world);
        if (squads.Count == 0 && slaves.Count == 0)
        {
            _stores = TownStores.Empty;
            return;
        }

        var (boxes, specialized) = BoxTowns(world);
        _stores = new TownStores(squads, slaves, boxes, specialized);
        TellNoStock(world, squads, boxes);
    }

    /// <summary>
    /// Whether <paramref name="lastingId"/> belongs to a mobile team (road patrol, caravan trader/guard, pack/caravan-guard animal, active
    /// prisoner convoy escort, in-transit captive, or relocating resident) that stays visible on the world map as a cyan dot.
    /// </summary>
    bool IsMobileMapCharacter(ulong lastingId) =>
        _patrolLeaders.ContainsKey(lastingId)
        || _roadGuards.ContainsKey(lastingId)
        || _traders.ContainsKey(lastingId)
        || _caravanGuards.ContainsKey(lastingId)
        || (_animals.TryGetValue(lastingId, out var a) && a.Role is AnimalRole.Pack or AnimalRole.CaravanGuard)
        || (_activeConvoyEscorts.Count > 0 && _activeConvoyEscorts.Contains(lastingId))
        || (_activeConvoyAnimals.Count > 0 && _activeConvoyAnimals.Contains(lastingId))
        || IsCaptiveInTransit(lastingId)
        || _relocations.ContainsKey(lastingId)
        || HasCustomDuty(lastingId, CustomDutyKind.Bodyguard);

    /// <summary>
    /// Maps every live mobile Fiefdom character (patrols, caravans, pack/caravan-guard animals, prisoner convoy escorts, in-transit captives,
    /// and relocating residents) to its owning town's faction index for cyan world-map highlighting.
    /// </summary>
    internal Dictionary<CharacterId, int> BuildMapMobileMap(World world)
    {
        if (_patrolLeaders.Count == 0 && _roadGuards.Count == 0 && _traders.Count == 0 && _caravanGuards.Count == 0
            && _animals.Count == 0 && _activeConvoyEscorts.Count == 0 && _activeConvoyAnimals.Count == 0 && _inTransitCaptives.Count == 0
            && _relocations.Count == 0 && _customJobHolders.Count == 0)
            return [];

        var map = new Dictionary<CharacterId, int>();
        var ownerByTown = new Dictionary<string, int>(StringComparer.Ordinal);
        int OwnerOfTown(string townKey)
        {
            if (ownerByTown.TryGetValue(townKey, out int cached)) return cached;
            int owner = FindTown(world, townKey)?.Owner ?? -1;
            ownerByTown[townKey] = owner;
            return owner;
        }

        void AddMobile(ulong id, string townKey)
        {
            int owner = OwnerOfTown(townKey);
            if (owner < 0) return;
            if (world.LastingIds.Find(new LastingId(id)) is not { IsNone: false } c) return;
            map[c] = owner;
        }

        foreach (var (id, tk) in _patrolLeaders) AddMobile(id, tk);
        foreach (var (id, tk) in _roadGuards) AddMobile(id, tk);
        foreach (var (id, tk) in _traders) AddMobile(id, tk);
        foreach (var (id, tk) in _caravanGuards) AddMobile(id, tk);
        foreach (var (id, a) in _animals)
            if (a.Role is AnimalRole.Pack or AnimalRole.CaravanGuard) AddMobile(id, a.Town);
        foreach (ulong id in _activeConvoyEscorts)
            if (_residents.TryGetValue(id, out var res)) AddMobile(id, res.Town);
        foreach (ulong id in _activeConvoyAnimals)
            if (_animals.TryGetValue(id, out var ca)) AddMobile(id, ca.Town);
        foreach (var cv in _prisonerConvoys.Values)
            foreach (var cap in cv.Captives)
                if (cap.CaptiveId != 0 && !cap.Delivered) AddMobile(cap.CaptiveId, cv.OriginTown);
        foreach (var (id, rel) in _relocations) AddMobile(id, rel.OriginTown);
        foreach (var (id, _) in _customJobHolders)
            if (HasCustomDuty(id, CustomDutyKind.Bodyguard) && _residents.TryGetValue(id, out var bgRes))
                AddMobile(id, bgRes.Town);
        return map;
    }

    /// <summary>
    /// Builds the current set of living, non-captive, non-mobile Fiefdom town residents, town animals, and town slaves whose map pins hide when
    /// <see cref="FiefdomSettings.HideSettlersOnMap"/> is enabled. Enslaved, imprisoned, carried, and mobile residents stay visible.
    /// </summary>
    internal HashSet<CharacterId> BuildMapHiddenSet(World world)
    {
        if (_residents.Count == 0 && _animals.Count == 0 && _slaves.Count == 0) return [];

        var hidden = new HashSet<CharacterId>(_residents.Count + _animals.Count + _slaves.Count);
        var chars = world.Characters;
        foreach (ulong id in _residents.Keys)
        {
            if (IsMobileMapCharacter(id)) continue;
            if (world.LastingIds.Find(new LastingId(id)) is not { IsNone: false } c) continue;
            if (chars.TryResolveNext(c, out int rslot) && chars.Cold(rslot) is { } rcold
                && (rcold.SlaveState > 0 || rcold.IsImprisoned || !rcold.CarriedBy.IsNone))
                continue;
            hidden.Add(c);
        }
        foreach (ulong id in _animals.Keys)
            if (!IsMobileMapCharacter(id) && world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) hidden.Add(c);
        foreach (ulong id in _slaves.Keys)
            if (!IsMobileMapCharacter(id) && world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) hidden.Add(c);
        return hidden;
    }

    /// <summary>
    /// Each live enslaved town worker with the number of the town they belong to (<see cref="TownStores.NoTown"/> when that town is gone).
    /// </summary>
    Dictionary<CharacterId, int> SlaveTowns(World world)
    {
        var map = new Dictionary<CharacterId, int>();
        if (_slaves.Count == 0) return map;
        foreach (var (id, rec) in _slaves)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone) continue;
            map[c] = FindTown(world, rec.Town) is { } town ? town.Number : TownStores.NoTown;
        }
        return map;
    }

    /// <summary>
    /// Each living squad of the mod (a home's or a guardhouse's) with the number of the town its building stands in, whether or not that town is a
    /// Fiefdom town now (one switched off keeps its marks, and its people stay out of the player's kept boxes); <see cref="TownStores.NoTown"/>
    /// when the building is gone.
    /// </summary>
    Dictionary<int, int> SquadTowns(World world)
    {
        var towns = new Dictionary<int, int>();
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !IsHumanFaction(world, squad.Faction) || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (tag.StartsWith(AnimalTag, StringComparison.Ordinal))
            {
                string townKey = tag[AnimalTag.Length..];
                towns[squad.Id] = FindTown(world, townKey) is { } animalTown ? animalTown.Number : TownStores.NoTown;
                continue;
            }
            if (ParseRobotSquadTown(tag, out _) is { } robotTown)
            {
                towns[squad.Id] = FindTown(world, robotTown) is { } rTown ? rTown.Number : TownStores.NoTown;
                continue;
            }
            if (ParseRelocateSquadTown(tag) is { } relocateTown)
            {
                towns[squad.Id] = FindTown(world, relocateTown) is { } mTown ? mTown.Number : TownStores.NoTown;
                continue;
            }
            if (TownOfRoadTag(tag) is { } roadTown)
            {
                towns[squad.Id] = FindTown(world, roadTown) is { } caravanTown ? caravanTown.Number : TownStores.NoTown;
                continue;
            }
            if (SiteOfTag(tag) is not { } id) continue;

            towns[squad.Id] = FindSiteOrShell(world, id) is { } site && TownOf(world, site) is not 0 and var town ? town : TownStores.NoTown;
        }
        return towns;
    }

    /// <summary>
    /// The building id in a squad's tag (home, guardhouse or merchant shop), or null for another tag.
    /// </summary>
    static string? SiteOfTag(string tag)
    {
        if (tag.StartsWith(HomeTag, StringComparison.Ordinal)) return tag[HomeTag.Length..];
        if (tag.StartsWith(GuardTag, StringComparison.Ordinal)) return tag[GuardTag.Length..];
        if (tag.StartsWith(ShopTag, StringComparison.Ordinal)) return tag[ShopTag.Length..];
        return null;
    }

    /// <summary>
    /// Each of the player's complete storage boxes, with the number of the town whose town stock it is (0 when kept for the player or standing in
    /// no town), and the set of boxes that are specialized (restricted by item list or item type).
    /// </summary>
    (Dictionary<string, int> Boxes, HashSet<string> Specialized) BoxTowns(World world)
    {
        var boxes = new Dictionary<string, int>(StringComparer.Ordinal);
        var specialized = new HashSet<string>(StringComparer.Ordinal);
        var customHaulSites = new HashSet<string>(StringComparer.Ordinal);
        foreach (var def in _customJobs.Values)
            foreach (var d in def.Duties)
                if (d.Kind == CustomDutyKind.HaulStorage && d.Site.Length > 0)
                    customHaulSites.Add(d.Site);

        foreach (var (m, site) in GetWorldIndex(world).HumanStorageMachines)
        {
            boxes[site.Id] = IsDisposalBox(site.Id) ? 0
                : (IsTownStock(world, site) || customHaulSites.Contains(site.Id) ? TownOf(world, site) : 0);
            if (!IsArmory(site) && (m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != FcsRecordType.Item))
                specialized.Add(site.Id);
        }
        return (boxes, specialized);
    }

    /// <summary>
    /// Whether a box is town stock: marked so, or standing in a building whose boxes are all town stock.
    /// </summary>
    bool IsTownStock(World world, BuildSite box) =>
        !IsDisposalBox(box.Id)
        && (_marks.GetValueOrDefault(box.Id) == StorageMark.TownStock
            || (box.Parent is { } parent && (_rules.GetValueOrDefault(parent) & BuildingRule.TownStock) != 0)
            || (ResolveCanonicalParentKey(world, box) is { } canon && (_rules.GetValueOrDefault(canon) & BuildingRule.TownStock) != 0));

    /// <summary>
    /// Tells each Fiefdom town that has townspeople but no town stock box that its people take nothing from the player's kept boxes, unless its
    /// news already says so.
    /// </summary>
    void TellNoStock(World world, Dictionary<int, int> squads, Dictionary<string, int> boxes)
    {
        foreach (var (town, state) in LiveTowns(world))
        {
            if (!squads.ContainsValue(town.Number) || boxes.ContainsValue(town.Number)) continue;
            if (state.News.Exists(n => n.EndsWith(NoStockLine, StringComparison.Ordinal))) continue;

            state.Tell(world.GameHours, NoStockLine);
            Log($"{town.Name}: no town stock box; townspeople keep out of the player's boxes");
        }
    }

    #endregion
}
