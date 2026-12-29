using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;

namespace Fiefdom;

/// <summary>
/// The role a lent squad serves while under Fiefdom's care.
/// </summary>
public enum LendRole : byte
{
    /// <summary>Lives in a town home, takes work posts, eats from town stock and is bandaged by guards or neighbors.</summary>
    Residents = 0,

    /// <summary>Lives in a town guardhouse (sharing it with other guard squads), runs guard shifts, patrols, musters and bandaging.</summary>
    Guards = 1,
}

/// <summary>
/// Terms set by a lending mod when lending an existing squad to a Fiefdom town.
/// </summary>
/// <param name="LenderId">The lending mod's stable identifier (used to match <see cref="ILendCallbacks"/> across save and load).</param>
/// <param name="FiefdomPaysWages">Whether Fiefdom pays wages and outside income for members of this squad; false when the lender pays or feeds them itself.</param>
/// <param name="CanLeaveOrBeEvicted">Whether Fiefdom may evict members or let them leave unpaid or hungry; false keeps the squad intact for the lender.</param>
/// <param name="PreferredBuildingId">Optional complete home or guardhouse building id in the target town; null picks the first suitable building.</param>
public sealed record LendTerms(
    string LenderId,
    bool FiefdomPaysWages = true,
    bool CanLeaveOrBeEvicted = false,
    string? PreferredBuildingId = null);

/// <summary>
/// Callbacks a lending mod registers once at startup (by its <c>LenderId</c>) so Fiefdom can notify it when a lent member dies or a lent squad
/// is handed back (recalled, town turned off, or its building destroyed). Every call is guarded so a throwing callback is logged and never stops
/// Fiefdom.
/// </summary>
public interface ILendCallbacks
{
    /// <summary>Called when a member of a lent squad dies.</summary>
    void OnLentMemberDied(World world, int squadId, ulong lastingId, string townKey) { }

    /// <summary>Called after a lent squad is handed back to the lender and its original autonomy, package and home have been restored.</summary>
    void OnSquadReturned(World world, int squadId, string townKey, string reason) { }
}

/// <summary>
/// A custom work post kind registered by another code mod with <see cref="FiefdomApi.RegisterJobKind"/>.
/// </summary>
public sealed record FiefdomJobKind
{
    /// <summary>Unique, stable identifier saved with holders and line hours (for example, "kageyama:servant").</summary>
    public required string Id { get; init; }

    /// <summary>Display name shown on the Work tab (for town-wide posts) or beside the furniture name.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The engine task row given to holders on shift (a built-in <see cref="TaskType"/> or a mod row claimed with <c>AddJobType</c>).</summary>
    public required TaskType Task { get; init; }

    /// <summary>Optional <see cref="IJobSource"/> registered on Fiefdom's chooser for <see cref="Task"/> when the mod does not register its own chooser.</summary>
    public IJobSource? JobSource { get; init; }

    /// <summary>Building record string ids that create a post of this kind (null or empty when matched by <see cref="BuildingFunction"/> or town-wide).</summary>
    public IReadOnlySet<string>? BuildingRecords { get; init; }

    /// <summary>Optional building function number (for example, 9 for a shop counter) that creates a post of this kind.</summary>
    public int? BuildingFunction { get; init; }

    /// <summary>Number of worker places per matching furniture piece (default 1).</summary>
    public int PlacesPerSite { get; init; } = 1;

    /// <summary>
    /// For a town-wide post with no furniture (like Porters): returns how many places a town has given its living resident count. Null for
    /// furniture-based posts.
    /// </summary>
    public Func<int, int>? TownPlaces { get; init; }

    /// <summary>Default shift hours for lines of this kind.</summary>
    public Hours DefaultHours { get; init; } = Hours.DayAndNight;

    /// <summary>
    /// Wage per shift worked in cats; 0 is valid (unpaid / covered elsewhere); null uses Fiefdom's global <see cref="FiefdomSettings.WagePerShift"/>.
    /// </summary>
    public long? WagePerShift { get; init; }

    /// <summary>Optional default title prepended before a holder's name (blank by default; editable by the player in the Fiefdom window).</summary>
    public string? DefaultTitleBefore { get; init; }

    /// <summary>Optional default title appended after a holder's name (blank by default; editable by the player in the Fiefdom window).</summary>
    public string? DefaultTitleAfter { get; init; }

    /// <summary>Whether this kind is a town-wide post with no furniture.</summary>
    public bool IsTownWide => TownPlaces is not null;
}

/// <summary>
/// Command to lend an existing player-faction squad to a Fiefdom town (may be enqueued through <c>world.Commands.Enqueue</c>).
/// </summary>
public sealed record LendSquadCommand(int SquadId, int Town, LendRole Role, LendTerms Terms) : SimCommand;

/// <summary>
/// Command to recall a lent squad back to its lender (may be enqueued through <c>world.Commands.Enqueue</c>).
/// </summary>
public sealed record TakeBackSquadCommand(int SquadId, string Reason = "recalled") : SimCommand;

/// <summary>
/// Notable town life events broadcast to external code mods registered via <see cref="FiefdomApi.RegisterTownEventListener"/>.
/// </summary>
public enum FiefdomTownEventKind : byte
{
    /// <summary>A settler joined the town: actor the settler.</summary>
    SettlerAdmitted = 0,

    /// <summary>A resident was evicted: actor the resident.</summary>
    ResidentEvicted = 1,

    /// <summary>A resident left over unpaid wages: actor the resident.</summary>
    ResidentLeftUnpaid = 2,

    /// <summary>A resident left starving: actor the resident.</summary>
    ResidentLeftHungry = 3,

    /// <summary>The guard captain mustered the town against a raid: actor the captain, detail where they rally.</summary>
    RaidMuster = 4,

    /// <summary>A resident was caught at a town crime (only while town crime is on): actor the culprit, target whoever caught them (one of the
    /// player's people, a guard, a resident, or the steward whose audit found it; 0 when none is known), detail what they did.</summary>
    CrimeDiscovered = 5,

    /// <summary>A caught resident's case moved on: actor the culprit, detail what happened ("fined 150c", "stripped of post", "exiled",
    /// "caged 24h", "caged indefinitely", "enslaved", "released", "dismissed"). Every case that ends sends one.</summary>
    CrimeSentenced = 6,

    /// <summary>A caravan set out: actor the trader.</summary>
    CaravanDeparted = 7,

    /// <summary>A caravan came home: actor the trader.</summary>
    CaravanReturned = 8,

    /// <summary>A group of visitors arrived: detail the group.</summary>
    VisitorGroupArrived = 9,

    /// <summary>A caught resident named another to lighten their own sentence: actor the culprit, target the one named, detail the crime.</summary>
    ResidentInformedOn = 10,

    /// <summary>A townsperson was paid their day's wage: actor the townsperson, <see cref="FiefdomTownEvent.Amount"/> what they were paid
    /// before any fine was docked. Sent once per paid townsperson per day.</summary>
    WagesPaid = 11,

    /// <summary>A resident accused another of a crime nobody committed (only while town crime is on): actor the accuser, target the
    /// accused.</summary>
    ResidentAccused = 12,

    /// <summary>Hush money changed hands to keep a crime quiet (only while town crime is on): actor the payer, target the receiver,
    /// <see cref="FiefdomTownEvent.Amount"/> how much.</summary>
    HushMoneyPaid = 13,

    /// <summary>Something sold at a town shop counter, to visitors, townspeople (their shopping, uniforms, first aid kits) or the game's own
    /// shoppers: actor the merchant (0 at a counter with none), target the buyer when they have a lasting id (else 0), detail the item,
    /// <see cref="FiefdomTownEvent.Amount"/> the price. A sale to the game's own shoppers is reported from inside the engine's sale notice, where
    /// a listener must not change items, characters or other world state directly; it sends a command instead.</summary>
    SaleMade = 14,

    /// <summary>A prisoner in one of the town's cages was sentenced: actor who sentenced them (the steward; 0 for the player), target the
    /// prisoner, detail the sentence ("keep", "enslave", "free").</summary>
    PrisonerSentenced = 15,

    /// <summary>A prisoner was let out of one of the town's cages on a sentence: target the prisoner.</summary>
    PrisonerReleased = 16,

    /// <summary>The town's steward or guard captain changed: actor the new one (0 when the post is left empty), target the one before (0 for
    /// none), detail "steward" or "captain".</summary>
    RoleChanged = 17,

    /// <summary>A trader caravan traded with the town's merchants (one brought by Fiefdom, the game's own caravan visit, or one passing through):
    /// target the caravan's leader, detail the caravan's name, <see cref="FiefdomTownEvent.Amount"/> what it paid the merchants (each kind of goods
    /// sold is also reported as a <see cref="SaleMade"/>).</summary>
    CaravanTraded = 18,

    /// <summary>A resident left the town because another mod said so (<see cref="ResidentLeaves"/>): actor the resident, detail the reason.
    /// </summary>
    ResidentLeft = 19,

    /// <summary>A resident's errand ended or was refused (<see cref="ResidentErrand"/>): actor the resident, detail the errand's reason,
    /// <see cref="FiefdomTownEvent.Amount"/> the whole game minutes they sat in the building (0 when refused or never seated).</summary>
    ErrandEnded = 20,
}

/// <summary>
/// Immutable payload describing one town event broadcast to registered <see cref="ITownEventListener"/> implementations.
/// </summary>
public readonly record struct FiefdomTownEvent(
    FiefdomTownEventKind Kind,
    string TownKey,
    string TownName,
    ulong ActorLastingId = 0,
    ulong TargetLastingId = 0,
    string Detail = "")
{
    /// <summary>The money the event is about (a wage, a price, hush money), or 0.</summary>
    public long Amount { get; init; }
}

/// <summary>
/// Read-only snapshot of a Fiefdom town resident exposed to external code mods.
/// </summary>
public sealed record ResidentSummary(
    ulong LastingId,
    string TownKey,
    string HomeSiteId,
    string Name,
    bool IsGuard,
    bool IsSteward,
    bool IsCaptain)
{
    /// <summary>The building id of the post they hold, or empty when they hold none.</summary>
    public string PostSite { get; init; } = "";

    /// <summary>The shift of the post they hold (<see cref="Shift.Always"/> when they hold none).</summary>
    public Shift Shift { get; init; } = Shift.Always;

    /// <summary>How many days in a row they have gone unpaid (0 when paid or not on wages).</summary>
    public int UnpaidDays { get; init; }

    /// <summary>Their spending money: the purse of their squad, where their wages go (0 when their squad keeps none).</summary>
    public long Purse { get; init; }

    /// <summary>Whether they are at work now by their schedule: a guard by their line's hours, a post holder by their shift (other mods'
    /// answers on duty are not asked); false for anyone else.</summary>
    public bool AtWork { get; init; }

    /// <summary>The building of the errand they are on (<see cref="ResidentErrand"/>), or empty.</summary>
    public string Errand { get; init; } = "";
}

/// <summary>
/// Immutable snapshot of a staffed or configured Fiefdom shop counter exposed to external economy and trade mods. Query on the simulation
/// thread via <see cref="FiefdomApi.GetTownShops"/>.
/// </summary>
public sealed record ShopSummary(
    string CounterSiteId,
    string TownKey,
    int TownNumber,
    int SquadId,
    Goods Sells,
    bool BuySurplus,
    bool HasOpenShop);

/// <summary>
/// Listener interface for external code mods observing Fiefdom town events. Every call is guarded so a throwing listener is logged
/// and never interrupts Fiefdom.
/// </summary>
public interface ITownEventListener
{
    void OnTownEvent(World world, in FiefdomTownEvent ev);
}

/// <summary>
/// Integer-deterministic behavior modifiers returned by an external <see cref="IBehaviorProvider"/> to steer how a resident
/// responds to wages, unpaid patience, and town crime without Fiefdom coupling to any specific personality mod. Every default changes nothing.
/// </summary>
public sealed record ResidentBehaviorModifiers
{
    public static readonly ResidentBehaviorModifiers Default = new();

    /// <summary>Wage asked, in percent of the usual (25 to 300; several providers multiply).</summary>
    public int WagePercent { get; init; } = 100;

    /// <summary>Days added to how long the resident works on unpaid before leaving (-2 to 10; several providers add).</summary>
    public int UnpaidPatienceDaysDelta { get; init; } = 0;

    /// <summary>How likely the resident is to commit a town crime, in percent of what the crime hooks say (0 never, 100 as they say, up to
    /// 300; several providers multiply). Has no effect while town crime is off.</summary>
    public int CrimeRiskPercent { get; init; } = 100;

    public ResidentBehaviorModifiers() { }

    public ResidentBehaviorModifiers(int wagePercent = 100, int unpaidPatienceDaysDelta = 0)
    {
        WagePercent = wagePercent;
        UnpaidPatienceDaysDelta = unpaidPatienceDaysDelta;
    }

    public ResidentBehaviorModifiers(int wagePercent, int unpaidPatienceDaysDelta, int crimeRiskPercent)
    {
        WagePercent = wagePercent;
        UnpaidPatienceDaysDelta = unpaidPatienceDaysDelta;
        CrimeRiskPercent = crimeRiskPercent;
    }
}

/// <summary>
/// Provider interface allowing an external character-behavior mod to modulate Fiefdom's resident behaviors with simple numbers. For anything
/// more, answer Fiefdom's decisions instead (<see cref="IFiefdomDecisions"/>, <see cref="FiefdomApi.RegisterDecisions"/>). Every call is made
/// on the simulation thread and must give the same answer for the same world state; a provider that throws is logged and left out of that call.
/// </summary>
public interface IBehaviorProvider
{
    /// <summary>
    /// Returns integer behavior modifiers for <paramref name="lastingId"/> in <paramref name="townKey"/>.
    /// </summary>
    ResidentBehaviorModifiers GetModifiers(World world, ulong lastingId, string townKey) => ResidentBehaviorModifiers.Default;
}

/// <summary>
/// Public entry points for other code mods integrating with Fiefdom: registering custom work post kinds, registering lender callbacks,
/// lending or recalling squads, observing town events, querying residents, and steering resident behavior modifiers.
/// </summary>
public static partial class FiefdomApi
{
    static readonly object s_gate = new();
    static readonly List<FiefdomJobKind> s_jobKinds = [];
    static readonly Dictionary<string, FiefdomJobKind> s_jobKindsById = new(StringComparer.Ordinal);
    static readonly Dictionary<string, ILendCallbacks> s_lenders = new(StringComparer.Ordinal);
    static readonly List<(string Id, ITownEventListener Listener)> s_eventListeners = [];
    static readonly List<(string Id, IBehaviorProvider Provider)> s_behaviorProviders = [];
    static volatile bool s_hasEventListeners;
    static volatile bool s_hasBehaviorProviders;
    static readonly ConditionalWeakTable<World, FiefdomSystem> s_systems = [];

    /// <summary>
    /// Binds a <see cref="FiefdomSystem"/> instance to its <see cref="World"/> when the world becomes ready.
    /// </summary>
    internal static void Bind(World world, FiefdomSystem system) => s_systems.AddOrUpdate(world, system);

    static FiefdomSystem? SystemOf(World world) => s_systems.TryGetValue(world, out var sys) ? sys : null;

    /// <summary>
    /// Registers a custom work post kind so Fiefdom lists it on the Work tab, assigns shifts and jobs, and pays its configured wage (0 allowed).
    /// Call once during mod initialization. Returns false if an entry with the same <see cref="FiefdomJobKind.Id"/> is already registered.
    /// </summary>
    public static bool RegisterJobKind(FiefdomJobKind kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (string.IsNullOrWhiteSpace(kind.Id)) throw new ArgumentException("Job kind Id is required.", nameof(kind));
        if (string.IsNullOrWhiteSpace(kind.DisplayName)) throw new ArgumentException("Job kind DisplayName is required.", nameof(kind));
        if (kind.Task == 0) throw new ArgumentException("Job kind Task must be non-zero.", nameof(kind));

        lock (s_gate)
        {
            if (s_jobKindsById.ContainsKey(kind.Id)) return false;
            s_jobKinds.Add(kind);
            s_jobKindsById[kind.Id] = kind;
            return true;
        }
    }

    /// <summary>
    /// All registered custom work post kinds, in registration order.
    /// </summary>
    public static IReadOnlyList<FiefdomJobKind> JobKinds
    {
        get { lock (s_gate) return [.. s_jobKinds]; }
    }

    /// <summary>How many job kinds are registered (kinds are only ever added), so a cache of them knows when to refresh without copying the list.</summary>
    internal static int JobKindCount
    {
        get { lock (s_gate) return s_jobKinds.Count; }
    }

    /// <summary>
    /// Looks up a registered custom work post kind by its <see cref="FiefdomJobKind.Id"/>.
    /// </summary>
    public static FiefdomJobKind? FindJobKind(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (s_gate) return s_jobKindsById.GetValueOrDefault(id);
    }

    /// <summary>
    /// Registers callbacks for <paramref name="lenderId"/> so Fiefdom can notify the lending mod when a lent member dies or a squad is returned.
    /// Call once during mod initialization.
    /// </summary>
    public static void RegisterLender(string lenderId, ILendCallbacks callbacks)
    {
        if (string.IsNullOrWhiteSpace(lenderId)) throw new ArgumentException("LenderId is required.", nameof(lenderId));
        ArgumentNullException.ThrowIfNull(callbacks);
        lock (s_gate) s_lenders[lenderId] = callbacks;
    }

    /// <summary>
    /// Looks up registered callbacks for a lender id.
    /// </summary>
    internal static ILendCallbacks? FindLender(string? lenderId)
    {
        if (string.IsNullOrEmpty(lenderId)) return null;
        lock (s_gate) return s_lenders.GetValueOrDefault(lenderId);
    }

    /// <summary>
    /// Lends an existing player-faction squad to a Fiefdom town immediately on the simulation thread. Returns true when accepted.
    /// </summary>
    public static bool Lend(World world, int squadId, int townNumber, LendRole role, LendTerms terms)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(terms);
        return SystemOf(world) is { } sys && sys.LendSquad(world, squadId, townNumber, role, terms);
    }

    /// <summary>
    /// Recalls a lent squad back to its lender immediately on the simulation thread, restoring its original autonomy, package and home.
    /// </summary>
    public static bool TakeBack(World world, int squadId, string reason = "recalled")
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys && sys.TakeBackSquad(world, squadId, reason);
    }

    /// <summary>
    /// Whether <paramref name="squadId"/> is currently lent to any Fiefdom town.
    /// </summary>
    public static bool IsLent(World world, int squadId)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys && sys.IsLentSquad(squadId);
    }

    /// <summary>
    /// Sets or clears the display-only title for <paramref name="titleKey"/> (shared across all Fiefdom towns) on the simulation thread.
    /// For a custom job kind registered via <see cref="RegisterJobKind"/>, pass <c>"custom:" + kind.Id</c>.
    /// </summary>
    public static bool SetJobTitle(World world, string titleKey, string before, string after) =>
        SetJobTitle(world, titleKey, before, after, "", JobTitleDialogueMode.Full, JobTitlePlaces.All);

    /// <summary>
    /// Sets or clears the display-only title for <paramref name="titleKey"/> with optional replacement template (<c>{$n}</c> for regular name,
    /// or omit <c>{$n}</c> to fully re-title), dialogue display mode, and non-dialogue display places.
    /// </summary>
    public static bool SetJobTitle(
        World world,
        string titleKey,
        string before,
        string after,
        string replace,
        JobTitleDialogueMode dialogue = JobTitleDialogueMode.Full,
        JobTitlePlaces places = JobTitlePlaces.All)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (SystemOf(world) is not { } sys) return false;
        sys.Apply(world, new SetJobTitle(titleKey, before, after, replace, dialogue, places) { Tick = world.Tick });
        return true;
    }

    /// <summary>
    /// Returns the effective display-only title for <paramref name="titleKey"/> in <paramref name="world"/>.
    /// </summary>
    public static JobTitle GetJobTitle(World world, string titleKey)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys ? sys.EffectiveTitle(titleKey) : JobTitle.Empty;
    }

    /// <summary>
    /// Registers an <see cref="ITownEventListener"/> to receive notable Fiefdom town events (admissions, evictions, unpaid/hungry departures,
    /// raid musters, crimes, caravans, and visitor arrivals). Call once during mod initialization.
    /// </summary>
    public static void RegisterTownEventListener(string listenerId, ITownEventListener listener)
    {
        if (string.IsNullOrWhiteSpace(listenerId)) throw new ArgumentException("Listener id is required.", nameof(listenerId));
        ArgumentNullException.ThrowIfNull(listener);
        lock (s_gate)
        {
            s_eventListeners.RemoveAll(e => string.Equals(e.Id, listenerId, StringComparison.Ordinal));
            s_eventListeners.Add((listenerId, listener));
            s_hasEventListeners = s_eventListeners.Count > 0;
        }
    }

    /// <summary>
    /// Unregisters a previously registered <see cref="ITownEventListener"/>.
    /// </summary>
    public static bool UnregisterTownEventListener(string listenerId)
    {
        if (string.IsNullOrWhiteSpace(listenerId)) return false;
        lock (s_gate)
        {
            int removed = s_eventListeners.RemoveAll(e => string.Equals(e.Id, listenerId, StringComparison.Ordinal));
            s_hasEventListeners = s_eventListeners.Count > 0;
            return removed > 0;
        }
    }

    /// <summary>
    /// Registers an <see cref="IBehaviorProvider"/> to modulate resident behavior (wages, unpaid patience, crime risk). Registering again
    /// under the same id replaces the earlier provider.
    /// </summary>
    public static void RegisterBehaviorProvider(string providerId, IBehaviorProvider provider)
    {
        if (string.IsNullOrWhiteSpace(providerId)) throw new ArgumentException("Provider id is required.", nameof(providerId));
        ArgumentNullException.ThrowIfNull(provider);
        lock (s_gate)
        {
            s_behaviorProviders.RemoveAll(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));
            s_behaviorProviders.Add((providerId, provider));
            s_hasBehaviorProviders = s_behaviorProviders.Count > 0;
        }
    }

    /// <summary>
    /// Unregisters a previously registered <see cref="IBehaviorProvider"/>.
    /// </summary>
    public static bool UnregisterBehaviorProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return false;
        lock (s_gate)
        {
            int removed = s_behaviorProviders.RemoveAll(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));
            s_hasBehaviorProviders = s_behaviorProviders.Count > 0;
            return removed > 0;
        }
    }

    /// <summary>
    /// Whether <paramref name="lastingId"/> is currently a resident of any Fiefdom town. Call on the simulation thread.
    /// </summary>
    public static bool IsTownResident(World world, ulong lastingId)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys && sys.IsTownResident(lastingId);
    }

    /// <summary>
    /// Returns a read-only summary of the Fiefdom resident with <paramref name="lastingId"/>, or null if not a town resident.
    /// Call on the simulation thread.
    /// </summary>
    public static ResidentSummary? GetResident(World world, ulong lastingId)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world)?.GetResidentSummary(world, lastingId);
    }

    /// <summary>
    /// Returns read-only summaries of all living residents belonging to <paramref name="townKey"/>. Call on the simulation thread.
    /// </summary>
    public static IReadOnlyList<ResidentSummary> GetTownResidents(World world, string townKey)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys ? sys.GetTownResidentSummaries(world, townKey) : [];
    }

    /// <summary>
    /// Returns read-only summaries of all Fiefdom shop counters in <paramref name="townKey"/> (or across all live Fiefdom towns when
    /// <paramref name="townKey"/> is null or empty). Call on the simulation thread.
    /// </summary>
    public static IReadOnlyList<ShopSummary> GetTownShops(World world, string? townKey = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys ? sys.GetShopSummaries(world, townKey) : [];
    }

    static readonly List<(string Id, Func<string?, string?, bool, ulong, IReadOnlySet<string>, string?> Generator)> s_nameGenerators = [];
    static volatile bool s_hasNameGenerators;
    internal static bool HasNameGenerators => s_hasNameGenerators;

    /// <summary>
    /// Registers an optional deterministic personal-name generator for newly admitted settlers (and newly enslaved unnamed captives) who lack a
    /// personal name or collide with an existing living character's name. Receives (raceName, factionName, female, deterministicSeed, usedNames)
    /// and returns a chosen name or null to fall through.
    /// </summary>
    public static void RegisterNameGenerator(string id, Func<string?, string?, bool, ulong, IReadOnlySet<string>, string?> generator)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Generator id is required.", nameof(id));
        ArgumentNullException.ThrowIfNull(generator);
        lock (s_gate)
        {
            s_nameGenerators.RemoveAll(g => string.Equals(g.Id, id, StringComparison.Ordinal));
            s_nameGenerators.Add((id, generator));
            s_nameGenerators.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            s_hasNameGenerators = s_nameGenerators.Count > 0;
        }
    }

    /// <summary>
    /// Unregisters a previously registered settler name generator.
    /// </summary>
    public static bool UnregisterNameGenerator(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (s_gate)
        {
            int removed = s_nameGenerators.RemoveAll(g => string.Equals(g.Id, id, StringComparison.Ordinal));
            s_hasNameGenerators = s_nameGenerators.Count > 0;
            return removed > 0;
        }
    }

    internal static string? TryGenerateSettlerName(string? raceName, string? factionName, bool female, ulong seed, HashSet<string> usedNames)
    {
        if (!s_hasNameGenerators) return null;
        (string Id, Func<string?, string?, bool, ulong, IReadOnlySet<string>, string?> Generator)[] snapshot;
        lock (s_gate) snapshot = [.. s_nameGenerators];
        foreach (var (id, gen) in snapshot)
        {
            try
            {
                if (gen(raceName, factionName, female, seed, usedNames) is { Length: > 0 } picked && !usedNames.Contains(picked))
                    return picked;
            }
            catch (Exception ex)
            {
                FiefdomSystem.Log($"name generator {id} threw: {ex.Message}");
            }
        }
        return null;
    }


    internal static bool HasTownEventListeners => s_hasEventListeners;
    internal static bool HasBehaviorProviders => s_hasBehaviorProviders;


    internal static (string Id, ITownEventListener Listener)[] SnapshotEventListeners()
    {
        lock (s_gate) return [.. s_eventListeners];
    }

    internal static (string Id, IBehaviorProvider Provider)[] SnapshotBehaviorProviders()
    {
        lock (s_gate) return [.. s_behaviorProviders];
    }

    #region Caravan sale handlers

    /// <summary>
    /// The registered caravan sale handlers in id order (replaced as a whole, never changed in place).
    /// </summary>
    internal static (string Id, Func<World, string, string, string, int, long, long> Handler)[] CaravanSaleHandlers => s_caravanSales;
    static volatile (string Id, Func<World, string, string, string, int, long, long> Handler)[] s_caravanSales = [];

    /// <summary>
    /// Registers a handler told of each stack of goods a caravan trader sells in a settlement that is not a Fiefdom town, which may change what
    /// the stack makes. Receives (world, townKey, destinationId, itemRecord, units, price) and returns the price; destinationId is the
    /// settlement's instance id in the game data (its town record's id when it has none) and price is what the whole stack makes. Called once
    /// per stack, as it is sold, on the simulation thread, in handler id order (each is given the price the one before returned). A price below
    /// 0 counts as 0. A handler that throws is left out for the rest of the world and logged once. Safe to register via reflection with no
    /// compile-time reference to Fiefdom.
    /// </summary>
    public static void RegisterCaravanSaleHandler(string id, Func<World, string, string, string, int, long, long> handler)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Handler id is required.", nameof(id));
        ArgumentNullException.ThrowIfNull(handler);
        lock (s_gate)
        {
            s_caravanSales = [.. s_caravanSales.Where(h => !string.Equals(h.Id, id, StringComparison.Ordinal)).Append((id, handler))
                .OrderBy(h => h.Item1, StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// Unregisters a previously registered caravan sale handler.
    /// </summary>
    public static bool UnregisterCaravanSaleHandler(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (s_gate)
        {
            var current = s_caravanSales;
            if (!Array.Exists(current, h => string.Equals(h.Id, id, StringComparison.Ordinal))) return false;
            s_caravanSales = [.. current.Where(h => !string.Equals(h.Id, id, StringComparison.Ordinal))];
            return true;
        }
    }

    #endregion

    #region Town areas, bed filters and resident filters

    static volatile (string Id, Func<World, string, Vector3, bool?> Contains)[] s_townAreas = [];
    static volatile (string Id, Func<World, string, bool> Allows)[] s_bedFilters = [];
    static volatile (string Id, Func<World, ulong, bool> Allows)[] s_residentFilters = [];
    static int s_bedFilterVersion;

    internal static bool HasTownAreas => s_townAreas.Length > 0;
    internal static bool HasBedFilters => s_bedFilters.Length > 0;
    internal static bool HasResidentFilters => s_residentFilters.Length > 0;
    internal static int BedFilterVersion => Volatile.Read(ref s_bedFilterVersion);
    internal static (string Id, Func<World, string, Vector3, bool?> Contains)[] TownAreas => s_townAreas;
    internal static (string Id, Func<World, string, bool> Allows)[] BedFilters => s_bedFilters;
    internal static (string Id, Func<World, ulong, bool> Allows)[] ResidentFilters => s_residentFilters;

    /// <summary>
    /// Registers a say in what counts as inside a town, for towns whose ground is not a circle seen from above (a cave under open land).
    /// <paramref name="contains"/> receives the world, the town's key and a point: true means inside the town (even past its radius), false
    /// means neither in it nor near it (an enemy there raises no alarm), and null leaves it to the town's radius as always. Areas are asked in id
    /// order and the first answer that is not null counts. Asked often on the simulation thread, so it must be quick, change nothing, and
    /// answer from the world's state alone so server and clients agree. Safe to call via reflection with no compile-time reference to Fiefdom.
    /// </summary>
    public static void RegisterTownArea(string id, Func<World, string, Vector3, bool?> contains)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Area id is required.", nameof(id));
        ArgumentNullException.ThrowIfNull(contains);
        lock (s_gate) s_townAreas = WithFilter(s_townAreas, id, contains);
    }

    /// <summary>
    /// Unregisters a previously registered town area.
    /// </summary>
    public static bool UnregisterTownArea(string id)
    {
        lock (s_gate)
        {
            int had = s_townAreas.Length;
            s_townAreas = WithoutFilter(s_townAreas, id);
            return s_townAreas.Length < had;
        }
    }

    /// <summary>
    /// Registers a filter deciding whether Fiefdom may use a bed (<paramref name="allows"/> receives the world and the bed's building site id;
    /// returning false keeps the bed out of a home's count and keeps Fiefdom's residents, guards, patients and guests out of it, while the
    /// player's own setting for the bed stays as it is). Asked periodically on the simulation thread (and immediately when filters or buildings
    /// change), so it must be quick, change nothing, and answer from the world's state alone so server and clients agree. Safe to call via
    /// reflection with no compile-time reference to Fiefdom.
    /// </summary>
    public static void RegisterBedFilter(string id, Func<World, string, bool> allows)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Filter id is required.", nameof(id));
        ArgumentNullException.ThrowIfNull(allows);
        lock (s_gate)
        {
            s_bedFilters = WithFilter(s_bedFilters, id, allows);
            Interlocked.Increment(ref s_bedFilterVersion);
        }
    }

    /// <summary>
    /// Unregisters a previously registered bed filter.
    /// </summary>
    public static bool UnregisterBedFilter(string id)
    {
        lock (s_gate)
        {
            int had = s_bedFilters.Length;
            s_bedFilters = WithoutFilter(s_bedFilters, id);
            if (s_bedFilters.Length < had)
            {
                Interlocked.Increment(ref s_bedFilterVersion);
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Registers a filter deciding whether Fiefdom may take someone on (<paramref name="allows"/> receives the world and the person's lasting id;
    /// returning false keeps Fiefdom from making them a resident, giving them work or a guard's post, or making them steward or guard captain). It
    /// is asked when someone is taken on: a resident refused later stays a resident but gets no new work. Someone without a lasting id yet is not
    /// asked about. It must change nothing and answer from the world's state alone so server and clients agree. Safe to call via reflection with
    /// no compile-time reference to Fiefdom.
    /// </summary>
    public static void RegisterResidentFilter(string id, Func<World, ulong, bool> allows)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Filter id is required.", nameof(id));
        ArgumentNullException.ThrowIfNull(allows);
        lock (s_gate) s_residentFilters = WithFilter(s_residentFilters, id, allows);
    }

    /// <summary>
    /// Unregisters a previously registered resident filter.
    /// </summary>
    public static bool UnregisterResidentFilter(string id)
    {
        lock (s_gate)
        {
            int had = s_residentFilters.Length;
            s_residentFilters = WithoutFilter(s_residentFilters, id);
            return s_residentFilters.Length < had;
        }
    }

    static (string, T)[] WithFilter<T>((string Id, T Ask)[] filters, string id, T ask) =>
        [.. filters.Where(f => !string.Equals(f.Id, id, StringComparison.Ordinal)).Append((id, ask)).OrderBy(f => f.Item1, StringComparer.Ordinal)];

    static (string, T)[] WithoutFilter<T>((string Id, T Ask)[] filters, string id) =>
        [.. filters.Where(f => !string.Equals(f.Id, id, StringComparison.Ordinal))];

    #endregion

    #region Cage filters and prisoner management control

    static readonly List<(string Id, Func<World, string, bool> Allows)> s_cageFilters = [];
    static volatile bool s_hasCageFilters;

    readonly record struct PrisonerSuppression(string Id, bool AutoCaging, bool StewardSentencing, bool Slavery);
    static readonly List<PrisonerSuppression> s_prisonerControls = [];
    static volatile bool s_suppressAutoCaging;
    static volatile bool s_suppressStewardSentencing;
    static volatile bool s_suppressSlavery;

    /// <summary>
    /// Registers a filter deciding whether Fiefdom may use a cage building (<paramref name="allows"/> receives the world and the cage's building
    /// site id; returning false keeps Fiefdom's guards, jailors, steward, and porters from putting anyone in that cage or sentencing, enslaving,
    /// releasing, or feeding its occupant). Safe to call via reflection with no compile-time reference to Fiefdom.
    /// </summary>
    public static void RegisterCageFilter(string id, Func<World, string, bool> allows)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Filter id is required.", nameof(id));
        ArgumentNullException.ThrowIfNull(allows);
        lock (s_gate)
        {
            s_cageFilters.RemoveAll(f => string.Equals(f.Id, id, StringComparison.Ordinal));
            s_cageFilters.Add((id, allows));
            s_cageFilters.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            s_hasCageFilters = s_cageFilters.Count > 0;
        }
    }

    /// <summary>
    /// Unregisters a previously registered cage filter.
    /// </summary>
    public static bool UnregisterCageFilter(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (s_gate)
        {
            int removed = s_cageFilters.RemoveAll(f => string.Equals(f.Id, id, StringComparison.Ordinal));
            s_hasCageFilters = s_cageFilters.Count > 0;
            return removed > 0;
        }
    }

    /// <summary>
    /// Registers mod-level suppression flags for Fiefdom's automatic prisoner handling: <paramref name="suppressAutoCaging"/> stops guards and
    /// jailors from hauling downed hostiles into cages; <paramref name="suppressStewardSentencing"/> stops stewards from sentencing caged
    /// prisoners; <paramref name="suppressSlavery"/> stops jailors from enslaving or releasing town slaves. Re-registering the same
    /// <paramref name="id"/> replaces its flags. Safe to call via reflection.
    /// </summary>
    public static void RegisterPrisonerControl(string id, bool suppressAutoCaging = false, bool suppressStewardSentencing = false,
        bool suppressSlavery = false)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Control id is required.", nameof(id));
        lock (s_gate)
        {
            s_prisonerControls.RemoveAll(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            if (suppressAutoCaging || suppressStewardSentencing || suppressSlavery)
                s_prisonerControls.Add(new PrisonerSuppression(id, suppressAutoCaging, suppressStewardSentencing, suppressSlavery));
            RefreshPrisonerSuppressions();
        }
    }

    /// <summary>
    /// Unregisters a previously registered prisoner control entry.
    /// </summary>
    public static bool UnregisterPrisonerControl(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (s_gate)
        {
            int removed = s_prisonerControls.RemoveAll(c => string.Equals(c.Id, id, StringComparison.Ordinal));
            RefreshPrisonerSuppressions();
            return removed > 0;
        }
    }

    static void RefreshPrisonerSuppressions()
    {
        bool auto = false, steward = false, slavery = false;
        foreach (var c in s_prisonerControls)
        {
            auto |= c.AutoCaging;
            steward |= c.StewardSentencing;
            slavery |= c.Slavery;
        }
        s_suppressAutoCaging = auto;
        s_suppressStewardSentencing = steward;
        s_suppressSlavery = slavery;
    }

    internal static bool HasCageFilters => s_hasCageFilters;
    internal static bool IsAutoCagingSuppressed => s_suppressAutoCaging;
    internal static bool IsStewardSentencingSuppressed => s_suppressStewardSentencing;
    internal static bool IsSlaverySuppressed => s_suppressSlavery;

    internal static (string Id, Func<World, string, bool> Allows)[] SnapshotCageFilters()
    {
        lock (s_gate) return [.. s_cageFilters];
    }

    #endregion
}
