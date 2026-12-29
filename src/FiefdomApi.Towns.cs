using System.Numerics;
using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// One of the player's Fiefdom towns, as other mods read it.
/// </summary>
/// <param name="Key">The town's lasting key, used by every other call and event.</param>
/// <param name="Number">The game's number for the outpost the town is built on.</param>
/// <param name="Name">The outpost's name.</param>
/// <param name="Centre">The town's centre on the ground (world X and Z).</param>
/// <param name="Radius">The town's radius in world units.</param>
/// <param name="Steward">The steward's lasting id, or 0.</param>
/// <param name="Captain">The guard captain's lasting id, or 0.</param>
/// <param name="Law">What happens to a caught resident while town crime is on.</param>
/// <param name="EnslavePrisoners">Whether the town's jailors may enslave prisoners.</param>
/// <param name="OpenToSettlers">Whether the town takes settlers.</param>
/// <param name="MarkedRaces">Races the guards attack on sight (race string ids).</param>
/// <param name="MarkedFactions">Factions the guards attack on sight (faction string ids).</param>
public sealed record FiefdomTownInfo(string Key, int Number, string Name, Vector2 Centre, float Radius, ulong Steward, ulong Captain, LawPolicy Law,
    bool EnslavePrisoners, bool OpenToSettlers, IReadOnlyList<string> MarkedRaces, IReadOnlyList<string> MarkedFactions);

/// <summary>
/// A prisoner in one of a town's cages, as other mods read it.
/// </summary>
/// <param name="Character">The prisoner.</param>
/// <param name="LastingId">The prisoner's lasting id, or 0 when they have none yet.</param>
/// <param name="Name">The prisoner's name.</param>
/// <param name="CageSite">The cage's building id.</param>
/// <param name="Sentence">The prisoner's sentence (<see cref="Sentence.None"/>: left to the steward).</param>
public sealed record FiefdomPrisonerInfo(CharacterId Character, ulong LastingId, string Name, string CageSite, Sentence Sentence);

/// <summary>
/// Action: moves money. <paramref name="From"/> and <paramref name="To"/> are lasting ids of characters, whose squad's purse pays or receives,
/// or 0 for the player's own money. Pays as much as the payer has, up to <paramref name="Amount"/>; <paramref name="Reason"/>, when given, goes
/// into the town's news of the payer's (or receiver's) town. Enqueue it like any command (from the simulation, on <c>world.Commands</c> for a
/// later tick).
/// </summary>
public sealed record PayCharacter(ulong From, ulong To, long Amount, string Reason = "") : SimCommand;

/// <summary>
/// Action: a townsperson owes <paramref name="Amount"/>, taken from their next wages before they are paid out (as a fine is). A negative
/// amount forgives that much of what they owe.
/// </summary>
public sealed record OweFromWage(ulong Character, long Amount) : SimCommand;

/// <summary>
/// Action: adds <paramref name="Text"/> to the town's news, as Fiefdom's own lines are.
/// </summary>
public sealed record PostTownNews(string TownKey, string Text) : SimCommand;

/// <summary>
/// Action: a resident buys one thing at a stocked merchant's counter of their town, costing at most <paramref name="MaxPrice"/> and half their
/// squad's purse; the player gets their cut as from any sale (reported as a <see cref="FiefdomTownEventKind.SaleMade"/> with the resident as
/// buyer). <paramref name="Kinds"/> (none: any) limits it to those kinds of goods, <paramref name="Items"/> (null or empty: any) to those item
/// records, <paramref name="Site"/> (empty: any) to the counter with that id or the counters inside the building with that id. With
/// <paramref name="UseUp"/> the thing is used up on the spot (a drink at the bar, a meal at a stall) rather than carried away, so it needs no
/// room in their pack. Nothing happens if they are away from town, down, fighting, or nothing suits.
/// </summary>
public sealed record ResidentShops(ulong Character, long MaxPrice, Goods Kinds = Goods.None, string Site = "", bool UseUp = false,
    IReadOnlyList<string>? Items = null) : SimCommand;

/// <summary>
/// Action: a resident leaves the town for good, as an evicted resident does, with <paramref name="Reason"/> in the town's news ("Ama left the
/// town: no bar in this town"). Reported as <see cref="FiefdomTownEventKind.ResidentLeft"/>. A resident lent by another mod stays.
/// </summary>
public sealed record ResidentLeaves(ulong Character, string Reason) : SimCommand;

/// <summary>
/// Action: a resident off work spends <paramref name="Hours"/> game hours (at most 12) in the building <paramref name="Site"/> of their town,
/// sitting on a free seat there (a chair, stool, bench or throne). Fiefdom's own off-work moves leave them alone meanwhile. The errand ends when
/// the time is up, when they are due at work, are caged or stop being a resident, when the building is gone, or when no seat comes free there
/// within a game hour; a new errand replaces the old, and <paramref name="Hours"/> 0 ends it. Every end, and a refusal (away from town, down,
/// fighting, at work, or not a building of their town), is reported as <see cref="FiefdomTownEventKind.ErrandEnded"/> with
/// <paramref name="Reason"/> as its detail, so a mod can tell its own errands apart.
/// </summary>
public sealed record ResidentErrand(ulong Character, string Site, double Hours, string Reason = "") : SimCommand;

public static partial class FiefdomApi
{
    /// <summary>
    /// The player's Fiefdom towns, in key order. Safe on the simulation thread; builds a new list each call.
    /// </summary>
    public static IReadOnlyList<FiefdomTownInfo> GetTowns(World world)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys ? sys.TownInfos(world) : [];
    }

    /// <summary>
    /// Makes the player's outpost <paramref name="townNumber"/> (<see cref="PlayerTown.Number"/>) a Fiefdom town, or stops it being one, on
    /// the simulation thread: what the <see cref="Fiefdom.SetTown"/> command does, at once. Returns false when refused (no such outpost, or it is not
    /// a player's); true when the outpost is as asked afterwards. Like any change to the world, do the same on server and clients.
    /// </summary>
    public static bool SetTown(World world, int townNumber, bool on)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys && sys.SetTownApi(world, townNumber, on);
    }

    /// <summary>
    /// Whether a point in the world lies inside the town <paramref name="townKey"/> (its radius, or what a town area of another mod says).
    /// Call on the simulation thread.
    /// </summary>
    public static bool IsInTown(World world, string townKey, Vector3 at)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys && sys.IsInTownApi(world, townKey, at);
    }

    /// <summary>
    /// The building ids of the boxes and shelves that count as the town's stock.
    /// </summary>
    public static IReadOnlyList<string> GetTownStock(World world, string townKey)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys ? sys.TownStockSites(world, townKey) : [];
    }

    /// <summary>
    /// The prisoners in the town's cages, with their sentences.
    /// </summary>
    public static IReadOnlyList<FiefdomPrisonerInfo> GetPrisoners(World world, string townKey)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys ? sys.PrisonerInfos(world, townKey) : [];
    }

    /// <summary>
    /// Reports a trade completed directly with a Fiefdom town merchant by another code mod (after money and items have already moved between the
    /// customer and the merchant's squad). Uses only engine and primitive types so other mods can call it through soft reflection without a hard
    /// reference to Fiefdom. When <paramref name="merchantSoldToCustomer"/> is true and the customer belongs to another faction, transfers the town
    /// owner's configured merchant cut from the merchant's purse, records daily takings, and emits <see cref="FiefdomTownEventKind.SaleMade"/>.
    /// Returns true if <paramref name="merchant"/> is a Fiefdom town merchant.
    /// </summary>
    public static bool NotifyExternalMerchantTrade(World world, CharacterId merchant, CharacterId customer, string itemSummary, int units,
        long totalCats, bool merchantSoldToCustomer)
    {
        ArgumentNullException.ThrowIfNull(world);
        return SystemOf(world) is { } sys
            && sys.RecordExternalMerchantTrade(world, merchant, customer, itemSummary, units, totalCats, merchantSoldToCustomer);
    }
}
