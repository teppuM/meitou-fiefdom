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
/// Public entry points for other code mods integrating with Fiefdom: registering custom work post kinds, registering lender callbacks, and
/// lending or recalling squads.
/// </summary>
public static class FiefdomApi
{
    static readonly object s_gate = new();
    static readonly List<FiefdomJobKind> s_jobKinds = [];
    static readonly Dictionary<string, FiefdomJobKind> s_jobKindsById = new(StringComparer.Ordinal);
    static readonly Dictionary<string, ILendCallbacks> s_lenders = new(StringComparer.Ordinal);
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
    public static bool SetJobTitle(World world, string titleKey, string before, string after)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (SystemOf(world) is not { } sys) return false;
        sys.Apply(world, new SetJobTitle(titleKey, before, after) { Tick = world.Tick });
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
}
