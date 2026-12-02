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
    /// </summary>
    public const int NoTown = -1;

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
    /// Live enslaved town workers' <see cref="CharacterId"/>s in this world, for lock-free reads by the inventory access hook.
    /// </summary>
    volatile HashSet<CharacterId> _townSlaveIds = [];

    /// <summary>
    /// Whether <paramref name="target"/> is currently a managed Fiefdom town slave in <paramref name="world"/> (lock-free, safe on any thread).
    /// </summary>
    public static bool IsTownSlave(World world, CharacterId target)
    {
        if (!s_byWorld.TryGetValue(world, out var sys)) return false;
        var set = sys._townSlaveIds;
        return set.Count > 0 && set.Contains(target);
    }

    /// <summary>
    /// Live Fiefdom residents, animals and town slaves' <see cref="CharacterId"/>s, for lock-free reads on the host thread by the world map marker
    /// filter (<c>UiRegistration.AddMapMarkerFilter</c>).
    /// </summary>
    internal static volatile HashSet<CharacterId> MapHiddenCharacters = [];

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
    void BuildStores(World world)
    {
        if (_traders.Count == 0 && _traderTrips.Count == 0 && _rounds.Count == 0 && _jailorRounds.Count == 0 && _handlerRounds.Count == 0)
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
            _keepDitch = keep;
        }

        // Refresh per-world lock-free CharacterId sets for the PR 1721 inventory access and world map marker filter hooks.
        s_byWorld.AddOrUpdate(world, this);
        if (_slaves.Count == 0)
        {
            if (_townSlaveIds.Count > 0) _townSlaveIds = [];
        }
        else
        {
            var slaveSet = new HashSet<CharacterId>();
            foreach (ulong id in _slaves.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) slaveSet.Add(c);
            _townSlaveIds = slaveSet;
        }

        if (_residents.Count == 0 && _animals.Count == 0 && _slaves.Count == 0)
        {
            if (MapHiddenCharacters.Count > 0) MapHiddenCharacters = [];
        }
        else
        {
            var hidden = new HashSet<CharacterId>();
            var chars = world.Characters;
            foreach (ulong id in _residents.Keys)
            {
                if (world.LastingIds.Find(new LastingId(id)) is not { IsNone: false } c) continue;
                // Keep enslaved, imprisoned, or kidnapped residents visible on the world map so the player can find and rescue them.
                if (chars.TryResolveNext(c, out int rslot) && chars.Cold(rslot) is { } rcold
                    && (rcold.SlaveState > 0 || rcold.IsImprisoned || !rcold.CarriedBy.IsNone))
                    continue;
                hidden.Add(c);
            }
            foreach (ulong id in _animals.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) hidden.Add(c);
            foreach (ulong id in _slaves.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) hidden.Add(c);
            MapHiddenCharacters = hidden;
        }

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
    static Dictionary<int, int> SquadTowns(World world)
    {
        var towns = new Dictionary<int, int>();
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Faction != world.Player.Faction || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (tag.StartsWith(AnimalTag, StringComparison.Ordinal))
            {
                string townKey = tag[AnimalTag.Length..];
                towns[squad.Id] = FindTown(world, townKey) is { } animalTown ? animalTown.Number : TownStores.NoTown;
                continue;
            }
            if (TownOfRoadTag(tag) is { } roadTown)
            {
                towns[squad.Id] = FindTown(world, roadTown) is { } caravanTown ? caravanTown.Number : TownStores.NoTown;
                continue;
            }
            if (SiteOfTag(tag) is not { } id) continue;

            towns[squad.Id] = world.Buildings.Find(id) is { } site && TownOf(world, site) is > 0 and var town ? town : TownStores.NoTown;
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
        foreach (var m in world.Machines.All)
        {
            if (!m.Data.IsStorage || m.Storage is null) continue;
            if (world.Buildings.Find(m.Site) is not { Complete: true } site || site.Owner != world.Player.Faction) continue;

            boxes[site.Id] = IsTownStock(site) ? TownOf(world, site) : 0;
            if (!IsArmory(site) && (m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != FcsRecordType.Item))
                specialized.Add(site.Id);
        }
        return (boxes, specialized);
    }

    /// <summary>
    /// Whether a box is town stock: marked so, or standing in a building whose boxes are all town stock.
    /// </summary>
    bool IsTownStock(BuildSite box) =>
        _marks.GetValueOrDefault(box.Id) == StorageMark.TownStock
        || box.Parent is { } parent && (_rules.GetValueOrDefault(parent) & BuildingRule.TownStock) != 0;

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
