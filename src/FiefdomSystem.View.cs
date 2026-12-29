using System.Globalization;
using System.Numerics;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// What the interface reads: the Fiefdom towns, and for every player building in one of them its town, its rules and its storage mark; each
/// town's settlers and residents; which characters are residents; and where each town lies. Made whole by the system and swapped in at once, so
/// the interface's thread always reads one consistent picture.
/// </summary>
public sealed record FiefdomView(
    IReadOnlySet<int> Towns,
    IReadOnlyDictionary<string, int> SiteTown,
    IReadOnlyDictionary<string, BuildingRule> Rules,
    IReadOnlyDictionary<string, StorageMark> Marks,
    IReadOnlySet<string> InStorehouse,
    IReadOnlyDictionary<int, TownCounts> Counts,
    IReadOnlyDictionary<int, TownView> Details,
    IReadOnlyDictionary<CharacterId, int> Residents,
    IReadOnlySet<CharacterId> Reclaimable,
    IReadOnlyList<TownArea> Areas,
    IReadOnlyDictionary<string, CounterShopView> Shops,
    IReadOnlyDictionary<string, JobTitle> Titles,
    IReadOnlySet<string> CosmeticPosts,
    IReadOnlySet<string> CosmeticEligible,
    HireTalkView? HireTalk,
    IReadOnlyDictionary<CharacterId, int> Slaves,
    IReadOnlyDictionary<CharacterId, (int Town, bool FromPlayer)> Animals,
    IReadOnlyDictionary<string, BedView> Beds,
    IReadOnlySet<CharacterId> Settleable)
{
    /// <summary>
    /// Nothing yet: no towns.
    /// </summary>
    public static readonly FiefdomView Empty = new(new HashSet<int>(), new Dictionary<string, int>(), new Dictionary<string, BuildingRule>(),
        new Dictionary<string, StorageMark>(), new HashSet<string>(), new Dictionary<int, TownCounts>(), new Dictionary<int, TownView>(),
        new Dictionary<CharacterId, int>(), new HashSet<CharacterId>(), [], new Dictionary<string, CounterShopView>(),
        new Dictionary<string, JobTitle>(), new HashSet<string>(), new HashSet<string>(), null, new Dictionary<CharacterId, int>(),
        new Dictionary<CharacterId, (int, bool)>(), new Dictionary<string, BedView>(), new HashSet<CharacterId>());

    static readonly IReadOnlyDictionary<int, int> s_emptyOwners = new Dictionary<int, int>();
    static readonly IReadOnlyDictionary<int, HireTalkView> s_emptyHireTalks = new Dictionary<int, HireTalkView>();
    static readonly IReadOnlyDictionary<ulong, JobTitle> s_emptyCharTitles = new Dictionary<ulong, JobTitle>();
    static readonly IReadOnlySet<CharacterId> s_emptyMapHidden = new HashSet<CharacterId>();
    static readonly IReadOnlyDictionary<CharacterId, int> s_emptyMapMobile = new Dictionary<CharacterId, int>();

    static readonly IReadOnlyDictionary<CharacterId, (int Town, string UniformKey, string JobLabel)> s_emptyCharJobUniforms =
        new Dictionary<CharacterId, (int, string, string)>();
    static readonly IReadOnlySet<string> s_emptyDisposalBoxes = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Owning faction index for each Fiefdom town number (for multiplayer faction filtering).</summary>
    public IReadOnlyDictionary<int, int> TownOwners { get; init; } = s_emptyOwners;

    /// <summary>Open hiring conversations keyed by player seat id (multiplayer per-seat isolation).</summary>
    public IReadOnlyDictionary<int, HireTalkView> HireTalks { get; init; } = s_emptyHireTalks;

    /// <summary>Active display titles by character lasting id, replicated so replica clients draw job titles too.</summary>
    public IReadOnlyDictionary<ulong, JobTitle> CharTitles { get; init; } = s_emptyCharTitles;

    /// <summary>Unselected Fiefdom town residents, animals, and slaves to hide on the world map when the setting is on.</summary>
    public IReadOnlySet<CharacterId> MapHidden { get; init; } = s_emptyMapHidden;

    /// <summary>Live mobile Fiefdom characters (patrols, caravans, pack/guard animals, convoys, relocating residents) mapped to owning faction index for cyan map dots.</summary>
    public IReadOnlyDictionary<CharacterId, int> MapMobile { get; init; } = s_emptyMapMobile;

    /// <summary>Per-character job uniform targets for right-click menus (only characters holding a job; omitted when unassigned).</summary>
    public IReadOnlyDictionary<CharacterId, (int Town, string UniformKey, string JobLabel)> CharJobUniforms { get; init; } = s_emptyCharJobUniforms;

    /// <summary>Building ids marked as Item Furnace disposal boxes (excluded from Town Stock).</summary>
    public IReadOnlySet<string> DisposalBoxes { get; init; } = s_emptyDisposalBoxes;

    /// <summary>Town Stock building ids marked Never sell (usable by workers, excluded from sales and exports).</summary>
    public IReadOnlySet<string> NeverSellBoxes { get; init; } = s_emptyDisposalBoxes;

    /// <summary>
    /// Formats a whole number with ASCII comma thousands separators using <see cref="CultureInfo.InvariantCulture"/>, avoiding locale-specific
    /// non-breaking space separators (such as French U+202F) that Kenshi's bitmap fonts render as '?'.
    /// </summary>
    internal static string FormatNum(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>
    /// The open hiring conversation for <paramref name="seatId"/>, or null when closed.
    /// </summary>
    public HireTalkView? HireTalkFor(int seatId) =>
        HireTalks.TryGetValue(seatId, out var talk) ? talk : seatId == 0 ? HireTalk : null;
}

/// <summary>
/// One sister Fiefdom town of the same faction eligible for supply convoys and prisoner/slave transfers.
/// </summary>
public sealed record SisterTownOption(string Key, string Name, int Distance, int FreeCages);

/// <summary>
/// One friendly NPC town (or sister Fiefdom town prefixed with <c>fiefdom:</c>) selectable as a destination for town traders.
/// </summary>
public sealed record TradeTownOption(string Id, string Name, int Distance, string Region = "");

/// <summary>
/// Projected daily wages, recent takings, and net daily cost/profit for one Fiefdom town.
/// </summary>
public sealed record TownBudget(
    long WorkerWagesPerDay,
    long GuardWagesPerDay,
    long RoleWagesPerDay,
    long YesterdayMerchantCut,
    long YesterdayDirectSales,
    long YesterdayTraderProfit,
    long TodayTakings)
{
    public long TotalWagesPerDay => WorkerWagesPerDay + GuardWagesPerDay + RoleWagesPerDay;
    public long YesterdayTakings => YesterdayMerchantCut + YesterdayDirectSales + YesterdayTraderProfit;
    public long NetPerDay => YesterdayTakings - TotalWagesPerDay;
}

/// <summary>
/// Summary of one shop counter in a Fiefdom town, for its building-panel button and focused shop view.
/// </summary>
public sealed record CounterShopView(string Site, int Town, Goods Sells, bool BuySurplus, string? MerchantName, long Purse, int StockCount);

/// <summary>
/// One town's numbers for the Fiefdom window: buildings that can take rules, how many residents live in and how many keep town stock, and its
/// storage boxes by mark.
/// </summary>
public sealed record TownCounts(int Buildings, int Homes, int Storehouses, int Boxes, int TownStock);

/// <summary>
/// Where a Fiefdom town lies, for the right-click rows (which town a character stands in).
/// </summary>
public sealed record TownArea(int Town, string Name, Vector2 Centre, float Radius);

/// <summary>
/// A race the town's region could send, its group (the game's race group, else its own name), whether it is wholly blocked, its settler blocked
/// sex mask, and whether it has two sexes in play.
/// </summary>
public sealed record RaceChoice(string Id, string Name, string Group, bool Blocked, SexMask BlockedMask = SexMask.None, bool TwoSexes = false);

/// <summary>
/// One home: its name, its residents and its beds.
/// </summary>
public sealed record HomeLine(string Name, int Residents, int Beds);

/// <summary>
/// A group on its way or at the town: what the window says of it, whether it waits for an answer, and why it cannot be taken in (null: it can).
/// </summary>
public sealed record GroupLine(int Serial, string Text, bool Waiting, string? CannotAccept);

/// <summary>
/// One town's settlers and residents for the Fiefdom window.
/// </summary>
public sealed record TownView(
    int Number,
    string Name,
    string Region,
    bool Open,
    int Cap,
    ArrivalPace Pace,
    bool AllowHarmed,
    string Harms,
    IReadOnlyList<RaceChoice> Races,
    string Steward,
    string StewardNote,
    int Pull,
    IReadOnlyList<string> PullReasons,
    string NextGroup,
    int Residents,
    int Beds,
    int FreeBeds,
    IReadOnlyList<HomeLine> Homes,
    IReadOnlyList<GroupLine> Groups,
    IReadOnlyList<string> News,
    CharacterId StewardId,
    IReadOnlyList<PostLine> Posts,
    IReadOnlyList<PersonLine> Unposted,
    IReadOnlyList<WorkLine> Lines,
    IReadOnlyList<PersonLine> People,
    long LastPaid,
    int LastUnpaid,
    IReadOnlyList<PolicyLine> Policies,
    string Captain,
    CharacterId CaptainId,
    string Uniform,
    TownBudget Budget,
    bool EnslavePrisoners,
    string TraderDestination,
    Goods TraderGoods,
    IReadOnlyList<TradeTownOption> TradeTowns,
    IReadOnlyList<SlaveLine> Slaves,
    string SlaveUniform,
    int AnimalCap,
    IReadOnlyList<AnimalLine> Animals,
    IReadOnlyList<AnimalLine> FreeAnimals,
    string VisitorDrawNote,
    IReadOnlyList<PrisonerLine> Prisoners,
    LawPolicy Law,
    bool LawShown,
    IReadOnlyList<CrimeLine> Crimes,
    IReadOnlyList<BedView> TownBeds,
    IReadOnlyList<(ulong Id, string Name)> BedEligibleResidents,
    IReadOnlyList<CustomJobView> CustomJobs,
    IReadOnlyList<CustomDutyOption> CustomDutyOptions,
    IReadOnlyList<CustomJobBaseline> CustomJobBaselines)
{
    /// <summary>The town's lasting key, the one every <see cref="FiefdomApi"/> call and town event uses.</summary>
    public string Key { get; init; } = "";

    /// <summary>Owning faction index of this town.</summary>
    public int OwnerFaction { get; init; } = -1;

    /// <summary>Whether regular faction Members (not just Owner and Leaders) may manage this town in multiplayer.</summary>
    public bool AllowMembersManage { get; init; }

    /// <summary>Whether guards and jailors automatically haul downed hostiles into free cages in this town.</summary>
    public bool AutoCageHostiles { get; init; } = true;

    /// <summary>Whether non-guard townspeople run to join fights in this town (default false).</summary>
    public bool CiviliansJoinFights { get; init; }

    /// <summary>The sentence for prisoners nobody sentenced while the town has no steward.</summary>
    public Sentence NoStewardSentence { get; init; } = Sentence.Keep;

    /// <summary>What the town does with runaway slaves.</summary>
    public RunawayRule Runaways { get; init; }

    /// <summary>The days of service after which slaves go free (0: never).</summary>
    public int FreeAfterDays { get; init; }

    /// <summary>What porters strip from fallen attackers.</summary>
    public LootRule Loot { get; init; }

    /// <summary>Per-town wage and inn bed price overrides, effective rates, fair ceiling, and status labels.</summary>
    public TownEconomyView Economy { get; init; } = TownEconomyView.Empty;

    /// <summary>Plain-English town health diagnostics (blockers, warnings, and advisories) in priority order.</summary>
    public IReadOnlyList<TownHealthAlert> HealthAlerts { get; init; } = [];

    /// <summary>Stock and reserves breakdown (total in Town Stock, reserved, exportable surplus) for Economy &amp; Stock.</summary>
    public IReadOnlyList<StockReserveLine> StockReserves { get; init; } = [];

    /// <summary>Per-building Town Stock vs Private storage counts for batch storage controls.</summary>
    public IReadOnlyList<BuildingBoxSummary> BuildingBoxes { get; init; } = [];

    /// <summary>Sister Fiefdom towns of the same faction available for inter-town supply routes and prisoner/slave transfer convoys.</summary>
    public IReadOnlyList<SisterTownOption> SisterTowns { get; init; } = [];

    /// <summary>Optional overflow prisoner camp town key (empty: disabled).</summary>
    public string OverflowPrisonerTown { get; init; } = "";

    /// <summary>All other live player-owned settlements (outposts and City Properties) eligible for resident relocation.</summary>
    public IReadOnlyList<RelocateTownOption> RelocateTowns { get; init; } = [];

    /// <summary>Display name of <see cref="OverflowPrisonerTown"/>, or empty when none.</summary>
    public string OverflowPrisonerTownName { get; init; } = "";

    /// <summary>Number of active outgoing or incoming prisoner/slave transfer convoys involving this town.</summary>
    public int ActivePrisonerConvoys { get; init; }

    /// <summary>Whether built-in local resident life (circular meal purchases and evening public seating) is enabled in this town.</summary>
    public bool LocalResidentLife { get; init; } = true;

    /// <summary>Settlement growth tier label (Hamlet, Village, Town, Trade Hub).</summary>
    public string SettlementTier { get; init; } = "Hamlet";

    /// <summary>Whether this managed settlement is a scoped City Property inside a non-player settlement rather than a player outpost.</summary>
    public bool IsCityProperty { get; init; }

    /// <summary>Level <c>TownSite.Index</c> when <see cref="IsCityProperty"/> is true, or <c>-1</c> for player outposts.</summary>
    public int CitySiteIndex { get; init; } = -1;

    /// <summary>Whether standing outdoor public operable town machines in the host city are included as work posts on this City Property.</summary>
    public bool PublicTownJobs { get; init; } = true;

    /// <summary>Formatted uniform piece names for the town's steward, or empty string when unset.</summary>
    public string StewardUniform { get; init; } = "";

    /// <summary>Whether jailors automatically try to recruit unsentenced eligible caged prisoners.</summary>
    public bool RecruitPrisoners { get; init; }

    /// <summary>Raw base name of the appointed town steward (without job title or personality suffix), for title editor previews.</summary>
    public string StewardRawName { get; init; } = "";

    /// <summary>Raw base name of the appointed guard captain (without job title or away suffix), for title editor previews.</summary>
    public string CaptainRawName { get; init; } = "";

    /// <summary>Itemized caravan sales completed at friendly NPC shops (most recent last, bounded to 60).</summary>
    public IReadOnlyList<TownState.TraderSaleEntry> TraderSales { get; init; } = [];

    /// <summary>Item categories permitted for town Item Furnace incineration.</summary>
    public IncinerateCategory IncinerateCategories { get; init; }

    /// <summary>Maximum gear quality bucket (0..5) allowed for town Item Furnace incineration.</summary>
    public byte IncinerateMaxGrade { get; init; } = 1;

    /// <summary>Storage containers eligible to be marked as disposal boxes (with current toggle state).</summary>
    public IReadOnlyList<DisposalBoxOption> DisposalBoxes { get; init; } = [];

    /// <summary>Custom per-pool/category minimum reserve floors in Town Stock.</summary>
    public IReadOnlyDictionary<string, int> CategoryReserveFloors { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Maximum weapon/crossbow quality bucket (0..5) NPC caravan traders may export.</summary>
    public byte TraderMaxWeaponGrade { get; init; } = 5;

    /// <summary>Maximum armor quality bucket (0..5) NPC caravan traders may export.</summary>
    public byte TraderMaxArmourGrade { get; init; } = 5;

    /// <summary>Minimum captive headcount (1..16) required before a prisoner convoy departs.</summary>
    public int PrisonerConvoyMinBatch { get; init; } = 1;

    /// <summary>When true and an overflow prison camp is set, forward all eligible captives instead of waiting for cages to fill.</summary>
    public bool ForwardAllPrisoners { get; init; }
}

/// <summary>One storage container in town selectable as an Item Furnace disposal box.</summary>
public sealed record DisposalBoxOption(string SiteId, string Name, bool IsDisposal);

/// <summary>
/// One caught internal resident crime for the Residents -> Law sub-tab.
/// </summary>
public sealed record CrimeLine(int Serial, string CulpritName, string Offense, string Witness, long Amount, bool Caged, bool Indefinite, string SentenceStatus);

/// <summary>
/// One prisoner in the town's cages: who they are, whether their faction is the player's enemy, and their sentence (none: the steward decides)
/// and who gave it.
/// </summary>
public sealed record PrisonerLine(CharacterId Id, string Name, string Faction, bool Enemy, Sentence Sentence, bool ByPlayer, bool ByPolicy = false,
    string TransferTo = "", ulong LastingId = 0, string RecruitStatus = "");

/// <summary>
/// One settled town animal for the Residents tab and animal role pickers.
/// </summary>
public sealed record AnimalLine(CharacterId Id, string Name, string Race, string Role, bool Robot, bool HasBackpack, bool FromPlayer);

/// <summary>
/// One enslaved town worker: who they are and what they are currently doing (working a machine, returning to cage, caged, or escaped).
/// </summary>
public sealed record SlaveLine(CharacterId Id, string Name, string Status, string TransferTo = "", ulong LastingId = 0);

/// <summary>
/// A race (people or animals) or a faction for the Policies tab: its string id and name, whether the guards attack it on sight, when it was last
/// seen near town, whether it is a faction, its downed fate, its per-sex attack mask, and whether it has two sexes in play.
/// </summary>
public sealed record PolicyLine(string Id, string Name, bool Attack, string Seen, bool Faction = false, DownedFate Fate = DownedFate.Cage,
    SexMask AttackMask = SexMask.None, bool TwoSexes = false);

/// <summary>
/// One line of work: the same furniture in the same building (or outside). Its key, the furniture's name with how many there are, where it
/// stands, its kind, the places on each shift across all of them, the hours it keeps, its workers, its posts' building ids, and for counters
/// what they sell.
/// </summary>
public sealed record WorkLine(string Key, string Name, string Where, PostKind Kind, int Places, Hours Hours, IReadOnlyList<HolderLine> Holders,
    IReadOnlyList<string> Sites, Goods Sells)
{
    /// <summary>
    /// How many may work the line in all: twice the places when it keeps two shifts (except total-headcount lines or unlimited capacity).
    /// </summary>
    public int Capacity =>
        Places >= int.MaxValue / 2 ? int.MaxValue
        : Hours == Hours.TwoShifts && Kind is not (PostKind.PatrolLeader or PostKind.RoadGuard or PostKind.CustomJob) ? Places * 2
        : Places;

    /// <summary>
    /// For a guard line: whether its guards watch the gates (else they patrol).
    /// </summary>
    public bool Gate { get; init; }

    /// <summary>
    /// For a shop counter line: whether the merchant buys town surplus at wholesale.
    /// </summary>
    public bool BuySurplus { get; init; }

    /// <summary>
    /// Uniform key for this work line (for guards, <see cref="FiefdomSystem.GuardUniformKey"/>; otherwise <see cref="TitleKey"/>).
    /// </summary>
    public string UniformKey { get; init; } = "";

    /// <summary>
    /// Formatted uniform piece names for this work line, or empty string when none is set.
    /// </summary>
    public string Uniform { get; init; } = "";

    /// <summary>
    /// For a shop counter line: the merchant shop squad's current purse (cats).
    /// </summary>
    public long Purse { get; init; }

    /// <summary>
    /// For a shop counter line: how many item stacks currently sit in the merchant's shop stock.
    /// </summary>
    public int StockCount { get; init; }

    /// <summary>
    /// For a custom registered job kind: its per-shift wage (0 allowed); null when using the town's standard wage.
    /// </summary>
    public long? CustomWage { get; init; }

    /// <summary>
    /// Key identifying this job kind for display-only titles (shared across all settlements).
    /// </summary>
    public string TitleKey { get; init; } = "";

    /// <summary>
    /// Worker sex eligibility rule for this line (<see cref="WorkSexRule.Anyone"/> by default).
    /// </summary>
    public WorkSexRule SexRule { get; init; }

    /// <summary>
    /// For a line whose places the player can lower: its furniture's places a shift (<see cref="Places"/> is then what the player left it);
    /// -1 for a line without that setting.
    /// </summary>
    public int AllPlaces { get; init; } = -1;

    /// <summary>Whether the player lowered this line's places (<see cref="Places"/> below <see cref="AllPlaces"/>, or set at it).</summary>
    public bool Limited { get; init; }

    /// <summary>Whether the player hid this line from the Work tab (skipped by automatic staffing while hidden).</summary>
    public bool Hidden { get; init; }

    /// <summary>
    /// For the caravan traders, caravan guards, pack animals and caravan guard animals lines: the town's caravans in number order.
    /// </summary>
    public IReadOnlyList<CaravanLine> Caravans { get; init; } = [];

    /// <summary>
    /// For the Patrol leaders and Road guards lines: the town's Road patrols in number order.
    /// </summary>
    public IReadOnlyList<PatrolLine> Patrols { get; init; } = [];

    /// <summary>
    /// For the Patrol leaders line: whether the town's Road patrols come home to defend it in a raid (the town's policy).
    /// </summary>
    public bool PatrolsDefend { get; init; }

    /// <summary>
    /// For a player-defined custom job line: its full settings and ordered priority duty list.
    /// </summary>
    public CustomJobView? CustomJob { get; init; }
}

/// <summary>
/// Captivity and presence state of a town resident: normal in town, enslaved by outsiders, captured (caged or carried by outsiders),
/// or missing off-screen while not on a town caravan or patrol.
/// </summary>
public enum ResidentStatus : byte
{
    Normal = 0,
    Enslaved = 1,
    Captured = 2,
    Missing = 3,
}

/// <summary>
/// One holder of a post: who, and on which shift.
/// </summary>
public sealed record HolderLine(CharacterId Id, string Name, Shift Shift, bool Eating = false, bool Unpaid = false)
{
    /// <summary>
    /// For a trader, caravan guard, pack animal or caravan guard animal: the number of their caravan (0: none).
    /// </summary>
    public int Group { get; init; }

    /// <summary>
    /// For a caravan guard or caravan animal: placed in their caravan (or kept out of all) by hand, so the steward and Arrange now leave them be.
    /// </summary>
    public bool Pinned { get; init; }

    /// <summary>
    /// For a trader: whether their caravan has been sent out (it trades on its own) rather than held at home.
    /// </summary>
    public bool Approved { get; init; }

    /// <summary>
    /// For a trader: how many guards their caravan has.
    /// </summary>
    public int GroupSize { get; init; }

    /// <summary>
    /// Resident's lasting id, so Take off works even when they were hauled off-screen.
    /// </summary>
    public ulong LastingId { get; init; }

    /// <summary>
    /// Captivity/presence status of this job holder (Normal, Enslaved, Captured, or Missing).
    /// </summary>
    public ResidentStatus Status { get; init; }

    /// <summary>Raw base name without active job title formatting (empty when identical to <see cref="Name"/>).</summary>
    public string RawName { get; init; } = "";

    /// <summary>Raw base name falling back to <see cref="Name"/> when empty.</summary>
    public string EffectiveRawName => RawName.Length > 0 ? RawName : Name;
}

/// <summary>
/// One of a town's caravans for the Work tab: its number, its trader's name (empty while it waits for one) and how many guards it has.
/// </summary>
public sealed record CaravanLine(int Number, string Leader, int Guards, bool Approved, string Stage, int PackAnimals = 0, int GuardAnimals = 0)
{
    /// <summary>
    /// Whether the caravan is out (loading for a run, on one, or any of its people outside the town), so nobody can be moved into or out of it.
    /// </summary>
    public bool Away { get; init; }

    /// <summary>Optional per-caravan route override id (empty: town default; <c>fiefdom:&lt;key&gt;</c>: player supply route).</summary>
    public string Destination { get; init; } = "";

    /// <summary>Display label of the caravan's effective route destination.</summary>
    public string DestinationName { get; init; } = "";

    /// <summary>Return-leg backhaul goods categories for player supply convoys.</summary>
    public Goods ReturnGoods { get; init; } = Goods.None;

    /// <summary>Whether this caravan's effective destination is another Fiefdom town (supply convoy).</summary>
    public bool IsSupplyRoute { get; init; }
}

/// <summary>
/// One of a town's Road patrols for the Work tab: its number, its leader's name (empty while it waits for one), how many Road guards it has, the
/// site id and name of the town at the far end of its road (empty: none picked), and where it stands.
/// </summary>
public sealed record PatrolLine(int Number, string Leader, int Guards, string Road, string RoadName, string Stage)
{
    /// <summary>
    /// Whether the patrol is out (on duty, or any of its people outside the town), so nobody can be moved into or out of it.
    /// </summary>
    public bool Away { get; init; }

    /// <summary>
    /// World map coordinates (X, Z) of the town at the far end of the patrol's road, or zero when no road is picked.
    /// </summary>
    public Vector2 RoadPos { get; init; }

    /// <summary>
    /// Region name of the town at the far end of the patrol's road (empty when unknown), to distinguish settlements with the same name.
    /// </summary>
    public string RoadRegion { get; init; } = "";
}

/// <summary>
/// One post: the furniture's building id, its name (with the building it stands in), its kind, how many may work it on each shift, its holders,
/// whether the day and the night shift have a place free, and for a counter what it sells.
/// </summary>
public sealed record PostLine(string Site, string Name, PostKind Kind, int Places, IReadOnlyList<HolderLine> Holders, bool DayOpen, bool NightOpen,
    Goods Sells);

/// <summary>
/// One player-owned settlement destination (outpost or City Property) for relocating a resident.
/// </summary>
public sealed record RelocateTownOption(string Key, string Name, bool IsCityProperty, int Distance, int FreeBeds, int Residents, int Cap);

/// <summary>
/// A resident with their post (or none), whether they came from the player's own squad, their captivity/presence status, and what they are doing right now.
/// </summary>
public sealed record PersonLine(CharacterId Id, string Name, string Post = "", bool FromPlayer = false, string Tag = "", bool TwoSexes = false, bool Female = false,
    ulong LastingId = 0, ResidentStatus Status = ResidentStatus.Normal, ResidentActivityKind ActivityKind = ResidentActivityKind.Idle, string Activity = "",
    bool IsRobot = false, string RelocateTo = "")
{
    /// <summary>Raw base name without active job title formatting (empty when identical to <see cref="Name"/>).</summary>
    public string RawName { get; init; } = "";

    /// <summary>Raw base name falling back to <see cref="Name"/> when empty.</summary>
    public string EffectiveRawName => RawName.Length > 0 ? RawName : Name;

    /// <summary>Total cash (cats) currently accessible to this citizen (own squad purse, plus household purse for on-shift shopkeepers).</summary>
    public long CashCats { get; init; }

    /// <summary>Plain-English explanation of where <see cref="CashCats"/> is held (shared household purse, guard purse, shop purse, or unloaded).</summary>
    public string CashNote { get; init; } = "";

    /// <summary>Compact snapshot of all 33 Kenshi stats in <see cref="CitizenStatFields"/> order (empty while unloaded).</summary>
    public short[] Stats { get; init; } = [];
}

/// <summary>
/// Canonical ordered table of all 33 stored Kenshi character stats displayed in the Residents Citizen Stats Sheet, grouped into four columns
/// (0 Attributes &amp; Athletic, 1 Melee &amp; Weapons, 2 Ranged &amp; Stealth, 3 Medical, Sciences &amp; Trades).
/// </summary>
public static class CitizenStatFields
{
    public readonly record struct Entry(StatsEnumerated Stat, string Label, byte Column);

    public static readonly Entry[] All =
    [
        // Column 0: Attributes & Athletic (7)
        new(StatsEnumerated.Strength, "Strength", 0),
        new(StatsEnumerated.Toughness, "Toughness", 0),
        new(StatsEnumerated.Dexterity, "Dexterity", 0),
        new(StatsEnumerated.Perception, "Perception", 0),
        new(StatsEnumerated.Athletics, "Athletics", 0),
        new(StatsEnumerated.Swimming, "Swimming", 0),
        new(StatsEnumerated.Dodge, "Dodge", 0),
        // Column 1: Melee & Weapons (9)
        new(StatsEnumerated.MeleeAttack, "Melee Attack", 1),
        new(StatsEnumerated.MeleeDefence, "Melee Defense", 1),
        new(StatsEnumerated.MartialArts, "Martial Arts", 1),
        new(StatsEnumerated.Katanas, "Katanas", 1),
        new(StatsEnumerated.Sabres, "Sabres", 1),
        new(StatsEnumerated.Hackers, "Hackers", 1),
        new(StatsEnumerated.HeavyWeapons, "Heavy Weapons", 1),
        new(StatsEnumerated.Blunt, "Blunt", 1),
        new(StatsEnumerated.Polearms, "Polearms", 1),
        // Column 2: Ranged & Stealth (7)
        new(StatsEnumerated.Turrets, "Turrets", 2),
        new(StatsEnumerated.Crossbows, "Crossbows", 2),
        new(StatsEnumerated.FriendlyFire, "Precision Shooting", 2),
        new(StatsEnumerated.Stealth, "Stealth", 2),
        new(StatsEnumerated.Lockpicking, "Lockpicking", 2),
        new(StatsEnumerated.Thieving, "Thieving", 2),
        new(StatsEnumerated.Assassination, "Assassination", 2),
        // Column 3: Medical, Sciences & Trades (10)
        new(StatsEnumerated.Medic, "Field Medic", 3),
        new(StatsEnumerated.Robotics, "Robotics", 3),
        new(StatsEnumerated.Science, "Science", 3),
        new(StatsEnumerated.Engineering, "Engineering", 3),
        new(StatsEnumerated.Farming, "Farming", 3),
        new(StatsEnumerated.Cooking, "Cooking", 3),
        new(StatsEnumerated.Labouring, "Labouring", 3),
        new(StatsEnumerated.SmithingWeapon, "Weapon Smith", 3),
        new(StatsEnumerated.SmithingArmour, "Armor Smith", 3),
        new(StatsEnumerated.SmithingBow, "Crossbow Smith", 3),
    ];

    public static short[] Capture(Meitou.Simulation.Bodies.CharacterStats? stats)
    {
        if (stats is null) return [];
        var values = new short[All.Length];
        for (int i = 0; i < All.Length; i++)
        {
            float raw = stats[All[i].Stat];
            int rounded = float.IsFinite(raw) ? (int)MathF.Round(raw) : 0;
            values[i] = (short)Math.Clamp(rounded, -999, 999);
        }
        return values;
    }
}

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The view: the player's Fiefdom towns, every player building in them that can take rules or is a storage box, and each town's
    /// settlers and residents.
    /// </summary>
    FiefdomView Build(World world)
    {
        FiefdomApi.AskingForDisplay = true;
        try
        {
            return BuildView(world);
        }
        finally
        {
            FiefdomApi.AskingForDisplay = false;
        }
    }

    /// <summary>
    /// Builds the view; see <see cref="Build"/>.
    /// </summary>
    FiefdomView BuildView(World world)
    {
        RebuildTitles(world);
        var towns = new HashSet<int>();
        var townOwners = new Dictionary<int, int>();
        var details = new Dictionary<int, TownView>();
        var areas = new List<TownArea>();
        foreach (var (town, state) in LiveTowns(world))
        {
            towns.Add(town.Number);
            townOwners[town.Number] = town.Owner;
            details[town.Number] = Detail(world, town, state);
            areas.Add(new TownArea(town.Number, town.Name, Centre(town), town.Radius));
        }

        var siteTown = new Dictionary<string, int>(StringComparer.Ordinal);
        var shops = new Dictionary<string, CounterShopView>(StringComparer.Ordinal);
        var cosmeticEligible = new HashSet<string>(StringComparer.Ordinal);
        var beds = new Dictionary<string, BedView>(StringComparer.Ordinal);
        foreach (var site in GetWorldIndex(world).AllHumanSites)
        {
            bool isCounter = CounterRecords.Contains(site.Record);
            bool isCosmetic = CanBeCosmeticPost(world, site);
            var bedFixture = site.Complete && !site.Destroyed && world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed } bf ? bf : null;
            if (!RuleRecords.Contains(site.Record) && !StorageRecords.Contains(site.Record) && !isCounter && !isCosmetic && bedFixture is null) continue;

            int number = TownOf(world, site);
            if (!townOwners.TryGetValue(number, out int townOwner) || site.Owner != townOwner) continue;
            siteTown[site.Id] = number;
            if (isCosmetic) cosmeticEligible.Add(site.Id);

            if (bedFixture is not null)
                beds[site.Id] = MakeBedView(world, site, number, bedFixture);

            if (isCounter && site.Complete && !site.Destroyed)
            {
                ulong? mid = MerchantOf(world, site.Id);
                string? mname = mid is { } id && _residents.TryGetValue(id, out var r) ? WindowDisplayName(id, r.Name) : null;
                var shopSquad = ShopSquadOf(world, site.Id);
                shops[site.Id] = new CounterShopView(site.Id, number, SellsAt(site.Id), BuysSurplusAt(site.Id), mname,
                    shopSquad?.Money ?? 0, shopSquad?.Shop?.Stock.Items.Count ?? 0);
            }
        }

        if (_cityProperties.Count > 0)
        {
            foreach (var shell in EnsureCityPropertyRuntime(world).ShellsByKey.Values)
            {
                if (!RuleRecords.Contains(shell.Record)) continue;
                int number = TownOf(world, shell);
                if (!townOwners.TryGetValue(number, out int townOwner) || shell.Owner != townOwner) continue;
                siteTown.TryAdd(shell.Id, number);
            }
        }

        var inStorehouse = new HashSet<string>(StringComparer.Ordinal);
        var marks = EffectiveMarks(world, siteTown, inStorehouse);
        var hireTalks = BuildHireTalkViews(world);
        var mapHidden = BuildMapHiddenSet(world);
        var mapMobile = BuildMapMobileMap(world);
        var charJobUniforms = BuildCharJobUniforms(world);
        if (IsUiSystem)
        {
            MapHiddenCharacters = mapHidden;
            MapMobileCharacters = mapMobile;
        }
        return new FiefdomView(towns, siteTown, new Dictionary<string, BuildingRule>(_rules), marks, inStorehouse, Count(siteTown, marks), details,
            ResidentIds(world), ReclaimableIds(world), areas, shops, SnapshotTitles(),
            new HashSet<string>(_cosmeticPosts, StringComparer.Ordinal), cosmeticEligible, hireTalks.GetValueOrDefault(0), SlaveIds(world), AnimalIds(world),
            beds, SettleableIds(world))
        {
            TownOwners = townOwners,
            HireTalks = hireTalks,
            CharTitles = _charTitles,
            MapHidden = mapHidden,
            MapMobile = mapMobile,
            CharJobUniforms = charJobUniforms,
            DisposalBoxes = new HashSet<string>(_disposalBoxes, StringComparer.Ordinal),
            NeverSellBoxes = new HashSet<string>(_neverSellBoxes, StringComparer.Ordinal),
        };
    }

    Dictionary<CharacterId, (int Town, string UniformKey, string JobLabel)> BuildCharJobUniforms(World world)
    {
        var map = new Dictionary<CharacterId, (int Town, string UniformKey, string JobLabel)>();
        var byKey = new Dictionary<string, PlayerTown>(StringComparer.Ordinal);
        foreach (var (t, st) in LiveTowns(world)) byKey[st.Key] = t;

        foreach (var (id, res) in _residents)
        {
            if (!byKey.TryGetValue(res.Town, out var town)) continue;
            string? uniKey;
            string label;
            if (_customJobHolders.TryGetValue(id, out var cjId))
            {
                uniKey = CustomJobLine + cjId;
                label = _customJobs.TryGetValue(cjId, out var cjDef) ? cjDef.Name : "custom job";
            }
            else if (_gateGuards.ContainsKey(id))
            {
                uniKey = GateGuardUniformKey;
                label = "gate guard";
            }
            else if (_patrolGuards.ContainsKey(id))
            {
                uniKey = GuardUniformKey;
                label = "town guard";
            }
            else
            {
                uniKey = JobUniformKeyOf(world, id);
                if (string.IsNullOrEmpty(uniKey)) continue;
                label = UniformLabel(uniKey);
            }
            if (IsCityProperty(town) && uniKey is GuardUniformKey or GateGuardUniformKey or SlaveUniformKey
                or JailorTitleKey or HandlerTitleKey or PatrolLeaderTitleKey or RoadGuardTitleKey)
                continue;
            var cid = world.LastingIds.Find(new LastingId(id));
            if (cid.IsNone) continue;
            map[cid] = (town.Number, uniKey, label);
        }
        return map;
    }

    /// <summary>
    /// Living, uncaged characters currently in a controllable (non-independent) player-faction squad who are not already held by Fiefdom in any
    /// role. Matches the eligibility of <see cref="Settle"/> and <see cref="SettleAnimal"/> so the right-click menu never offers
    /// "Settle in town" on someone already settled, lent, or in any independent squad.
    /// </summary>
    HashSet<CharacterId> SettleableIds(World world)
    {
        var ids = new HashSet<CharacterId>();
        var table = world.Characters;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || squad.Independent || !IsHumanFaction(world, squad.Faction)) continue;
            if (squad.ModTags.ContainsKey(ModId)) continue;
            foreach (var c in squad.Members)
            {
                if (!table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { DiedTick: < 0, IsImprisoned: false } cold || cold.Faction != squad.Faction) continue;
                if (!cold.LastingId.IsNone && (_residents.ContainsKey(cold.LastingId.Value) || _animals.ContainsKey(cold.LastingId.Value))) continue;
                if (!SquadRegistry.IsAnimal(cold) && !PersonAllowed(world, cold)) continue;
                ids.Add(c);
            }
        }
        return ids;
    }

    Dictionary<CharacterId, (int Town, bool FromPlayer)> AnimalIds(World world)
    {
        var map = new Dictionary<CharacterId, (int Town, bool FromPlayer)>();
        foreach (var (id, a) in _animals)
        {
            if (FindTown(world, a.Town) is not { } town) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone) map[c] = (town.Number, a.FromPlayer);
        }
        return map;
    }

    /// <summary>
    /// The residents in the world now, with their town's number.
    /// </summary>
    Dictionary<CharacterId, int> ResidentIds(World world)
    {
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (town, state) in LiveTowns(world)) byKey[state.Key] = town.Number;

        var ids = new Dictionary<CharacterId, int>();
        foreach (var (id, r) in _residents)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone && byKey.TryGetValue(r.Town, out int number)) ids[c] = number;
        }
        return ids;
    }

    /// <summary>
    /// The residents in the world now who came from the player's own squad and may be taken back.
    /// </summary>
    HashSet<CharacterId> ReclaimableIds(World world)
    {
        var ids = new HashSet<CharacterId>();
        foreach (var (id, r) in _residents)
        {
            if (!r.FromPlayer) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone) ids.Add(c);
        }
        return ids;
    }

    /// <summary>
    /// Every race held by a living character of the player's faction (your squads and your townspeople). When <paramref name="includeAnimals"/> is
    /// false, animals and animal races are excluded (settler recruitment is for people only).
    /// </summary>
    static HashSet<string> PlayerRaces(World world, int ownerFaction, bool includeAnimals = true)
    {
        var races = new HashSet<string>(StringComparer.Ordinal);
        var table = world.Characters;
        for (int i = 0; i < table.HighWater; i++)
        {
            if (!table.Next[i].Alive || table.Cold(i) is not { DiedTick: < 0, Race.StringId: { } race } cold || cold.Faction != ownerFaction) continue;
            if (!includeAnimals && (SquadRegistry.IsAnimal(cold) || SettlerData.AnimalRaces.Contains(race))) continue;
            if (SettlerData.Races.ContainsKey(race)) races.Add(race);
        }
        return races;
    }

    /// <summary>
    /// One town's settlers and residents.
    /// </summary>
    TownView Detail(World world, PlayerTown town, TownState state)
    {
        var region = RegionOf(town);
        var homes = Homes(world, town);
        int free = homes.Sum(h => h.Free), residents = ResidentsOf(state.Key);
        var (pull, reasons) = Pull(world, town, state);

        int room = Math.Max(0, state.Cap - residents);
        bool anyCandidate = room > 0
            && Candidates(world, town, state, free, room).Count > 0;
        bool wouldFitWithBeds = anyCandidate
            || (homes.Count > 0 && room > 0 && Candidates(world, town, state, room, room).Count > 0);

        var raceIds = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var r in SettlerData.Regions.Values)
            foreach (var t in r.Templates)
                raceIds.UnionWith(t.Races);
        raceIds.UnionWith(PlayerRaces(world, town.Owner, includeAnimals: false));
        // A race kept out that the data no longer has (its mod removed) stays in the save but is not shown.
        raceIds.UnionWith(state.BlockedRaces.Where(id => SettlerData.Races.ContainsKey(id) && !SettlerData.AnimalRaces.Contains(id)));
        raceIds.UnionWith(state.BlockedRaceSexes.Keys.Where(id => SettlerData.Races.ContainsKey(id) && !SettlerData.AnimalRaces.Contains(id)));
        var races = raceIds.Select(id =>
        {
            var mask = state.BlockedMaskOf(id);
            return new RaceChoice(id, SettlerData.RaceName(id), SettlerData.GroupOf(id), mask == SexMask.Both, mask, SettlerData.HasTwoSexes(id));
        }).OrderBy(r => r.Group, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();

        string steward = "none", stewardRaw = "", note = "Right-click one of the town's people and choose Make town steward.";
        var stewardId = CharacterId.None;
        if (state.Steward != 0)
        {
            var c = world.LastingIds.Find(new LastingId(state.Steward));
            if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            {
                int personality = PersonalityOf(world, slot, cold);
                bool here = StewardHere(world, town, state) is not null;
                stewardId = c;
                stewardRaw = cold.Name;
                steward = FiefdomText.T($"{WindowDisplayName(state.Steward, cold.Name)} ({Steward.NameOf(personality)})");
                note = here ? FiefdomText.T($"{Steward.Describe(personality)} {Steward.DescribePrisoners(personality)}")
                    : "Away from town, down or unpaid: groups wait for your answer and prisoners for a sentence until they are back.";
            }
            else
            {
                steward = "away";
                note = "Your steward is out of the world: groups wait for your answer.";
            }
        }

        var groups = new List<GroupLine>();
        foreach (var g in _groups.Values.Where(g => g.Town == state.Key)) groups.Add(GroupOf(world, town, state, g));

        string captain = "none", captainRaw = "";
        var captainId = CharacterId.None;
        if (state.Captain != 0)
        {
            var cc = world.LastingIds.Find(new LastingId(state.Captain));
            if (!cc.IsNone && world.Characters.TryResolveNext(cc, out int cslot) && world.Characters.Cold(cslot) is { } ccold)
            {
                captainId = cc;
                captainRaw = ccold.Name;
                string shownCaptain = WindowDisplayName(state.Captain, ccold.Name);
                captain = CaptainHere(world, town, state) is not null ? shownCaptain : FiefdomText.T($"{shownCaptain} (away or down)");
            }
            else captain = "away";
        }

        bool isCity = IsCityProperty(town);
        var sisterTowns = new List<SisterTownOption>();
        var relocateTowns = new List<RelocateTownOption>();
        var originCentre = Centre(town);
        var tradeTowns = new List<TradeTownOption>(16);
        var supplyTowns = new List<TradeTownOption>();
        foreach (var (otherTown, otherState) in LiveTowns(world))
        {
            if (otherState.Key == state.Key || otherTown.Owner != town.Owner) continue;
            int dist = (int)MathF.Round(Vector2.Distance(originCentre, Centre(otherTown)));
            bool otherCity = IsCityProperty(otherTown);
            CountInboundRelocations(otherState.Key, 0, out int inboundTotal, out int inboundOrganic);
            var otherHomes = Homes(world, otherTown);
            int netFreeBeds = Math.Max(0, otherHomes.Sum(h => h.Free) - inboundOrganic);
            relocateTowns.Add(new RelocateTownOption(otherState.Key, otherTown.Name, otherCity, dist, netFreeBeds,
                ResidentsOf(otherState.Key) + inboundTotal, otherState.Cap));
            supplyTowns.Add(new TradeTownOption(FormatPlayerTownDest(otherState.Key), otherTown.Name, dist, otherCity ? "City property" : "Your town"));
            if (!isCity && !otherCity)
                sisterTowns.Add(new SisterTownOption(otherState.Key, otherTown.Name, dist, CountFreeTransferCages(world, otherTown, otherState.Key)));
        }
        relocateTowns.Sort(static (a, b) =>
        {
            int cmp = a.Distance.CompareTo(b.Distance);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
        sisterTowns.Sort(static (a, b) =>
        {
            int cmp = a.Distance.CompareTo(b.Distance);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
        supplyTowns.Sort(static (a, b) =>
        {
            int cmp = a.Distance.CompareTo(b.Distance);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
        tradeTowns.AddRange(supplyTowns);
        foreach (var t in FriendlyTradeTowns(world, town).Take(12))
            tradeTowns.Add(new TradeTownOption(t.Id, t.Name, (int)MathF.Round(t.Distance), RegionNameAt(t.Pos)));

        int activeConvoys = 0;
        if (!isCity)
        {
            foreach (var cv in _prisonerConvoys.Values)
                if (cv.OriginTown == state.Key || cv.DestTown == state.Key) activeConvoys++;
        }
        string overflowName = !isCity && state.OverflowPrisonerTown.Length > 0
            ? (FindTown(world, state.OverflowPrisonerTown)?.Name ?? state.OverflowPrisonerTown)
            : "";

        List<AnimalLine> freeAnimals = [];
        List<AnimalLine> animalLines = isCity ? [] : AnimalLines(world, state, out freeAnimals);
        var stockRecords = TownStockRecordSet(world, town, out int stockBoxCount, out int foodUnits, out int firstAidKits, out int robotKits, out var stockBoxes);
        var people = PeopleLines(world, town, state, stockRecords, stockBoxes);
        var healthAlerts = BuildTownHealthAlerts(world, town, state, residents, free, homes.Count, people, stockRecords, stockBoxCount, foodUnits, firstAidKits, robotKits, stockBoxes);
        string visitorNote = isCity
            ? CityPropertyVisitorSummary(world, town)
            : VisitorDrawSummary(world, town);
        List<DisposalBoxOption> disposalOptions = [];
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (!m.Data.IsStorage || IsArmory(site) || m.Data.ItemTypeLimit == Meitou.Data.Fcs.FcsRecordType.Building) continue;
            disposalOptions.Add(new DisposalBoxOption(site.Id, EngineHooks.SiteDisplayName(site), IsDisposalBox(site.Id)));
        }
        disposalOptions.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.SiteId, b.SiteId);
        });
        return new TownView(town.Number, town.Name, region?.Name ?? "unknown", state.Open, state.Cap, state.Pace, state.AllowHarmed,
            region is { Harms.Count: > 0 } ? string.Join(", ", region.Harms.Select(SettlerData.NameOf)) : "",
            races, steward, note, pull, reasons, NextGroupText(world, state, groups.Count > 0, homes.Count > 0, free, residents, pull, anyCandidate, wouldFitWithBeds, isCity), residents,
            homes.Sum(h => h.Beds), free, [.. homes.Select(h => new HomeLine(EngineHooks.SiteDisplayName(h.Site), h.BedUsers, h.Beds))], groups, [.. state.News], stewardId,
            PostLines(world, town, state, out var unposted), unposted, WorkLines(world, town, state), people,
            _lastBill.GetValueOrDefault(state.Key).Paid, _lastBill.GetValueOrDefault(state.Key).Unpaid, isCity ? [] : PolicyLines(world, town, state), captain, captainId,
            state.Uniform.Count == 0 ? "" : UniformNames(state), ComputeBudget(world, state), !isCity && state.EnslavePrisoners,
            state.TraderDestination, state.TraderGoods, tradeTowns, isCity ? [] : SlaveLines(world, state),
            isCity ? "" : UniformNames(state.JobUniforms.GetValueOrDefault(SlaveUniformKey)),
            isCity ? 0 : state.AnimalCap, animalLines, freeAnimals, visitorNote, isCity ? [] : PrisonerLines(world, town, state),
            state.Law, !isCity && (CrimeActive || _crimes.Values.Any(c => c.Town == state.Key)), isCity ? [] : CrimeLines(world, state), TownBedViews(world, town), BedEligibleResidentList(world, state),
            TownCustomJobViews(world, state), TownCustomDutyOptionList(world, town), TownCustomJobBaselineList(world, town, state))
        {
            Key = state.Key, OwnerFaction = town.Owner, AllowMembersManage = state.AllowMembersManage, AutoCageHostiles = state.AutoCageHostiles,
            CiviliansJoinFights = state.CiviliansJoinFights,
            NoStewardSentence = state.NoStewardSentence, Runaways = state.Runaways, FreeAfterDays = state.FreeAfterDays, Loot = state.Loot,
            Economy = BuildTownEconomyView(world, town, state),
            HealthAlerts = healthAlerts,
            StockReserves = BuildStockReserveSummary(world, town, state),
            BuildingBoxes = BuildBuildingBoxSummaries(world, town),
            SisterTowns = sisterTowns,
            RelocateTowns = relocateTowns,
            OverflowPrisonerTown = isCity ? "" : state.OverflowPrisonerTown,
            OverflowPrisonerTownName = overflowName,
            ActivePrisonerConvoys = activeConvoys,
            LocalResidentLife = state.LocalResidentLife,
            SettlementTier = SettlementTierOf(world, town, state.Key),
            IsCityProperty = isCity,
            CitySiteIndex = isCity ? CitySiteIndexOf(world, town.Number) : -1,
            PublicTownJobs = state.PublicTownJobs,
            StewardUniform = UniformNames(state.JobUniforms.GetValueOrDefault(StewardTitleKey)),
            RecruitPrisoners = !isCity && state.RecruitPrisoners,
            StewardRawName = stewardRaw,
            CaptainRawName = captainRaw,
            TraderSales = [.. state.TraderSales],
            IncinerateCategories = state.IncinerateCategories,
            IncinerateMaxGrade = state.IncinerateMaxGrade,
            DisposalBoxes = disposalOptions,
            CategoryReserveFloors = new Dictionary<string, int>(state.CategoryReserveFloors, StringComparer.Ordinal),
            TraderMaxWeaponGrade = state.TraderMaxWeaponGrade,
            TraderMaxArmourGrade = state.TraderMaxArmourGrade,
            PrisonerConvoyMinBatch = Math.Clamp(state.PrisonerConvoyMinBatch, 1, 16),
            ForwardAllPrisoners = !isCity && state.ForwardAllPrisoners,
        };
    }

    CustomJobView MakeCustomJobView(World world, CustomJobDef def, int ownerFaction = -1)
    {
        if (ownerFaction < 0) ownerFaction = FindTown(world, def.Town)?.Owner ?? -1;
        var duties = new List<CustomDutyView>(def.Duties.Count);
        foreach (var d in def.Duties)
            duties.Add(new CustomDutyView(d.Kind, d.Site, d.Offer, DutyLabel(world, d, ownerFaction)));
        return new CustomJobView(def.Id, def.Name, def.Capacity, def.GuardClass, def.EffectiveGuardClass,
            def.StewardFills, CustomJobDailyWage(def), duties);
    }

    List<CustomJobView> TownCustomJobViews(World world, TownState state)
    {
        int ownerFaction = FindTown(world, state.Key)?.Owner ?? -1;
        var list = new List<CustomJobView>();
        foreach (var def in _customJobs.Values)
            if (def.Town == state.Key) list.Add(MakeCustomJobView(world, def, ownerFaction));
        return list;
    }

    List<CustomDutyOption> TownCustomDutyOptionList(World world, PlayerTown town)
    {
        bool isCity = IsCityProperty(town);
        var list = new List<CustomDutyOption>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in PostsOf(world, town.Number))
        {
            CustomDutyKind? kind = p.Kind switch
            {
                PostKind.Machine => CustomDutyKind.OperateMachine,
                PostKind.Turret => CustomDutyKind.ManTurret,
                PostKind.Cosmetic => CustomDutyKind.StandPost,
                PostKind.Offer => CustomDutyKind.ModOffer,
                _ => null,
            };
            if (kind is not { } k) continue;
            if (isCity && !IsAllowedCityCustomDuty(k)) continue;
            string dedup = $"{(int)k}|{p.Site.Id}|{p.Offer}";
            if (!seen.Add(dedup)) continue;
            var d = new CustomDuty(k, p.Site.Id, p.Offer);
            list.Add(new CustomDutyOption(k, p.Site.Id, p.Offer, DutyLabel(world, d)));
        }
        var bucket = GetWorldIndex(world).ForTown(town.Number);
        if (!isCity)
        {
            foreach (var gate in bucket.CompleteGates)
            {
                var d = new CustomDuty(CustomDutyKind.GuardGate, gate.Id);
                list.Add(new CustomDutyOption(d.Kind, d.Site, 0, DutyLabel(world, d)));
            }
        }
        foreach (var site in bucket.CompleteSites)
        {
            if (world.Machines.Find(site.Id) is not { } m) continue;
            bool haulable = (((m.Data.IsStorageBuilding || m.Data.IsFurnace) && m.Storage is not null)
                || IsFillableWorkstation(m)
                || (m.Data.IsAutomatic && m.Data.IsProducer))
                && !(m.Data.IsStorage && m.Data.ItemTypeLimit == Meitou.Data.Fcs.FcsRecordType.Building);
            if (!haulable) continue;
            string dedup = $"{(int)CustomDutyKind.HaulStorage}|{site.Id}|0";
            if (!seen.Add(dedup)) continue;
            var d = new CustomDuty(CustomDutyKind.HaulStorage, site.Id);
            list.Add(new CustomDutyOption(d.Kind, d.Site, 0, DutyLabel(world, d)));
        }
        list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label));

        // Add living player-faction people (controllable squad members first, then town residents) for Bodyguard duties.
        var bgPeople = new List<(bool IsSquad, string Label, string Site)>();
        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
        {
            if (!table.Next[s].Alive || table.Cold(s) is not { Medical.Dead: false, IsImprisoned: false, SlaveState: 0 } cc) continue;
            if (cc.Faction != town.Owner || SquadRegistry.IsAnimal(cc) || cc.LastingId.IsNone) continue;
            ulong lid = cc.LastingId.Value;
            if (lid == 0) continue;
            string site = lid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!seen.Add($"{(int)CustomDutyKind.Bodyguard}|{site}|0")) continue;
            bool isSquad = world.Squads.Find(cc.SquadId) is { Independent: false };
            string roleNote = isSquad ? "squad" : "resident";
            string label = $"Bodyguard: {WindowDisplayName(lid, cc.Name)} ({roleNote})";
            bgPeople.Add((isSquad, label, site));
        }
        bgPeople.Sort(static (a, b) =>
        {
            if (a.IsSquad != b.IsSquad) return a.IsSquad ? -1 : 1;
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Site, b.Site);
        });
        foreach (var p in bgPeople)
            list.Add(new CustomDutyOption(CustomDutyKind.Bodyguard, p.Site, 0, p.Label));

        return list;
    }

    List<CustomJobBaseline> TownCustomJobBaselineList(World world, PlayerTown town, TownState state)
    {
        bool isCity = IsCityProperty(town);
        var list = isCity
            ? new List<CustomJobBaseline>
            {
                new("", "Blank (no duties)"),
                new("porter", "Copy: Town Porter"),
                new("medic", "Copy: Field Medic (Aid + Robotics + Rescue)"),
                new("engineer", "Copy: Town Engineer"),
                new("farmer", "Copy: Town Farmer (All farms + Haul)"),
                new("steward", "Copy: Town Steward"),
                new("bodyguard", "Bodyguard (First Aid + Rescue)"),
            }
            : new List<CustomJobBaseline>
            {
                new("", "Blank (no duties)"),
                new("bodyguard", "Bodyguard (First Aid + Rescue)"),
                new("warden", "Prison Warden (Captain + Jailor + Town Guard)"),
                new("porter", "Copy: Town Porter"),
                new("jailor", "Copy: Town Jailor"),
                new("patrol", "Copy: Town Guard"),
                new("captain", "Copy: Guard Captain"),
                new("medic", "Copy: Field Medic (Aid + Robotics + Rescue)"),
                new("engineer", "Copy: Town Engineer"),
                new("farmer", "Copy: Town Farmer (All farms + Haul)"),
                new("butcher", "Copy: Town Butcher (Butcher + Tidy + Haul)"),
                new("handler", "Copy: Beast Handler"),
                new("steward", "Copy: Town Steward"),
            };
        if (!isCity)
        {
            foreach (var gate in GetWorldIndex(world).ForTown(town.Number).CompleteGates)
                list.Add(new CustomJobBaseline("gate:" + gate.Id, $"Copy: Gate Guard ({EngineHooks.SiteDisplayName(gate)})"));
        }
        foreach (var p in PostsOf(world, town.Number))
        {
            if (isCity && p.Kind == PostKind.Turret) continue;
            if (p.Kind is not (PostKind.Machine or PostKind.Turret or PostKind.Cosmetic or PostKind.Offer or PostKind.Furnace)) continue;
            list.Add(new CustomJobBaseline("post:" + p.Site.Id, $"Copy: {NameOf(p)}"));
        }
        foreach (var def in _customJobs.Values)
        {
            if (isCity && (def.GuardClass || def.Duties.Any(d => !IsAllowedCityCustomDuty(d.Kind)))) continue;
            string townLabel = def.Town == state.Key ? "" : " (other town)";
            list.Add(new CustomJobBaseline("copy:" + def.Id, $"Copy custom: {def.Name}{townLabel}"));
        }
        return list;
    }

    BedView MakeBedView(World world, BuildSite site, int townNumber, Fixture bedFixture)
    {
        bool isRepair = bedFixture.Bed.Function == TownBuildings.SkeletonBedFunction;
        string buildingId = ResolveCanonicalParentKey(world, site) ?? "";
        string buildingName = !string.IsNullOrEmpty(buildingId) && FindSiteOrShell(world, buildingId) is { } parentSite
            ? EngineHooks.SiteDisplayName(parentSite)
            : "Outdoors";
        var owners = new List<(ulong Id, string Name)>();
        if (_bedOwners.TryGetValue(site.Id, out var list))
        {
            foreach (ulong rid in list)
                if (_residents.TryGetValue(rid, out var r))
                    owners.Add((rid, WindowDisplayName(rid, r.Name)));
        }
        return new BedView(site.Id, townNumber, EngineHooks.SiteDisplayName(site), buildingId, buildingName, isRepair,
            _forbiddenBeds.Contains(site.Id), owners);
    }

    List<BedView> TownBedViews(World world, PlayerTown town)
    {
        var list = new List<BedView>();
        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (world.Fixtures.Find(site.Id + "@bed0") is not { Kind: FixtureKind.Bed } bed) continue;
            list.Add(MakeBedView(world, site, town.Number, bed));
        }
        list.Sort(static (a, b) =>
        {
            int c = StringComparer.OrdinalIgnoreCase.Compare(a.BuildingName, b.BuildingName);
            if (c != 0) return c;
            c = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.Site, b.Site);
        });
        return list;
    }

    List<(ulong Id, string Name)> BedEligibleResidentList(World world, TownState state)
    {
        var list = new List<(ulong Id, string Name)>();
        var table = world.Characters;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
            if (table.Cold(slot) is not { } cold || IsRobot(cold) || SquadRegistry.IsAnimal(cold)) continue;
            list.Add((id, WindowDisplayName(id, r.Name)));
        }
        list.Sort(static (a, b) =>
        {
            int c = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        });
        return list;
    }

    List<CrimeLine> CrimeLines(World world, TownState state)
    {
        var list = new List<CrimeLine>();
        foreach (var rec in _crimes.Values)
        {
            if (rec.Town != state.Key) continue;
            string status = !rec.Caged ? "awaiting decision"
                : rec.Indefinite ? "caged indefinitely"
                : double.IsNaN(rec.ReleaseAt) ? "caged"
                : FiefdomText.T($"caged ({Math.Max(0, (int)Math.Ceiling(rec.ReleaseAt - world.GameHours))}h left)");
            list.Add(new CrimeLine(rec.Serial, rec.CulpritName, CrimeRecord.KindLabel(rec.Kind), rec.Witness, rec.Amount, rec.Caged, rec.Indefinite, status));
        }
        return list;
    }

    /// <summary>
    /// Computes projected daily wages (workers, guards, town roles) and recent takings for the town cost estimator.
    /// </summary>
    TownBudget ComputeBudget(World world, TownState state)
    {
        int defaultShiftWage = WorkerShiftWageOf(state);
        int guardWage = GuardDailyWageOf(state);

        long workerWages = 0;
        foreach (var (id, h) in _holders)
        {
            if (h.Town != state.Key || IsMerchant(world, h) || !ShouldFiefdomPay(world, id)) continue;
            long baseShiftWage = h.CustomKind is not null && FiefdomApi.FindJobKind(h.CustomKind) is { WagePerShift: { } customWage }
                ? customWage : defaultShiftWage;
            long shiftWage = Math.Max(0, TownWage(id, baseShiftWage, world, state.Key));
            int shifts = h.Shift == Shift.Always ? 2 : 1;
            workerWages += shiftWage * shifts;
        }

        long guardWages = 0;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key || !IsGuard(id)) continue;
            if (!ShouldFiefdomPay(world, id)) continue;
            guardWages += Math.Max(0, TownWage(id, guardWage, world, state.Key));
        }

        int patrolWageBase = PatrolDailyWageOf(state);
        foreach (var (pid, ptown) in _patrolLeaders)
            if (ptown == state.Key && ShouldFiefdomPay(world, pid))
                guardWages += Math.Max(0, TownWage(pid, patrolWageBase, world, state.Key));
        foreach (var (rgid, rgtown) in _roadGuards)
            if (rgtown == state.Key && ShouldFiefdomPay(world, rgid))
                guardWages += Math.Max(0, TownWage(rgid, patrolWageBase, world, state.Key));

        long roleBase = (long)defaultShiftWage * 2;
        long roleWages = 0;
        void AccrueRoleWages(SortedDictionary<ulong, string> map)
        {
            foreach (var (rid, rtown) in map)
                if (rtown == state.Key && ShouldFiefdomPay(world, rid))
                    roleWages += Math.Max(0, TownWage(rid, roleBase, world, state.Key));
        }
        AccrueRoleWages(_runners);
        AccrueRoleWages(_jailors);
        AccrueRoleWages(_traders);
        AccrueRoleWages(_caravanGuards);
        AccrueRoleWages(_handlers);
        if (state.Steward != 0 && _residents.TryGetValue(state.Steward, out var sr) && sr.Town == state.Key && ShouldFiefdomPay(world, state.Steward))
            roleWages += Math.Max(0, TownWage(state.Steward, roleBase, world, state.Key));

        foreach (var (cid, jid) in _customJobHolders)
        {
            if (!_residents.TryGetValue(cid, out var cr) || cr.Town != state.Key || !ShouldFiefdomPay(world, cid)) continue;
            if (!_customJobs.TryGetValue(jid, out var def)) continue;
            long cw = Math.Max(0, TownWage(cid, CustomJobDailyWage(def), world, state.Key));
            if (def.EffectiveGuardClass) guardWages += cw;
            else roleWages += cw;
        }

        var yesterday = YesterdayTakingsOf(state.Key);
        var today = TodayTakingsOf(state.Key);
        return new TownBudget(workerWages, guardWages, roleWages, yesterday.MerchantCut, yesterday.DirectSales, yesterday.TraderProfit, today.Total);
    }

    /// <summary>
    /// The town's lines of work, in the order their first piece of furniture comes in the machine table.
    /// </summary>
    List<WorkLine> WorkLines(World world, PlayerTown town, TownState state)
    {
        bool isCity = IsCityProperty(town);
        var lines = new List<WorkLine>();
        foreach (var group in PostsOf(world, town.Number).GroupBy(LineOf))
        {
            var posts = group.ToList();
            if (isCity && posts[0].Kind == PostKind.Turret) continue;
            var first = posts[0].Site;
            var sites = posts.Select(p => p.Site.Id).ToList();
            var holders = new List<HolderLine>();
            foreach (var (id, h) in _holders)
            {
                if (h.Town != state.Key || h.Offer != posts[0].Offer || h.CustomKind != posts[0].CustomKind || !sites.Contains(h.Site)) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                var pay = _pay.GetValueOrDefault(id);
                var status = ResidentStatusOf(world, id, state.Key);
                string rawH = _residents.TryGetValue(id, out var r) ? r.Name : "someone";
                holders.Add(new HolderLine(c, WindowDisplayName(id, rawH), h.Shift, pay?.Eating ?? false, pay?.Unpaid > 0)
                {
                    LastingId = id,
                    Status = status,
                    RawName = rawH,
                });
            }
            string where = Meitou.Simulation.Production.ProductionSystem.IsTownWork(first.Id)
                ? "public in town"
                : first.Parent is not null && FindParentSiteOrShell(world, first) is { } outer ? EngineHooks.InBuildingPhrase(outer) : "outside";
            if (posts[0].Kind == PostKind.Counter)
            {
                var sells = SellsAt(first.Id);
                var shopSquad = ShopSquadOf(world, first.Id);
                string name = $"{NameOf(posts[0])} ({GoodsSummary(sells)})";
                int allCounterPlaces = posts.Sum(p => p.Places);
                int? counterLimit = PlacesLimit(state.Key, group.Key);
                lines.Add(new WorkLine(group.Key, name, where, PostKind.Counter, Math.Min(allCounterPlaces, counterLimit ?? allCounterPlaces), HoursOf(state.Key, group.Key), holders, sites, sells)
                {
                    AllPlaces = allCounterPlaces,
                    Limited = counterLimit is not null,
                    BuySurplus = BuysSurplusAt(first.Id),
                    Purse = shopSquad?.Money ?? 0,
                    StockCount = shopSquad?.Shop?.Stock.Items.Count ?? 0,
                    TitleKey = CounterTitleKey,
                    UniformKey = CounterTitleKey,
                    Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(CounterTitleKey)),
                });
            }
            else
            {
                var custom = FiefdomApi.FindJobKind(posts[0].CustomKind);
                string name;
                if (posts.Count == 1)
                {
                    name = NameOf(posts[0]);
                }
                else
                {
                    var distinctNames = posts.Select(p => EngineHooks.SiteDisplayName(p.Site)).Distinct(StringComparer.Ordinal).ToList();
                    if (distinctNames.Count == 1)
                    {
                        name = FiefdomText.T($"{NameOf(posts[0])} x{posts.Count}");
                    }
                    else
                    {
                        var customNames = posts.Select(p => EngineHooks.CustomSiteName(p.Site)).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.Ordinal).ToList();
                        string baseLabel = posts[0].CustomKind is not null && custom is not null ? $"{first.Name} ({custom.DisplayName})"
                            : posts[0].Offer != 0 ? $"{first.Name} ({CaptionOf(posts[0].Offer)})" : first.Name;
                        name = customNames.Count > 0 ? FiefdomText.T($"{baseLabel} x{posts.Count} ({string.Join(", ", customNames)})") : FiefdomText.T($"{baseLabel} x{posts.Count}");
                    }
                }
                string titleKey = posts[0].Kind == PostKind.Furnace ? FurnaceTitleKey
                    : custom is not null ? CustomTitleKey(custom.Id)
                    : RecordTitleKey(first.Record, posts[0].Offer);
                int allPlaces = posts.Sum(p => p.Places);
                int? placesLimit = PlacesLimit(state.Key, group.Key);
                lines.Add(new WorkLine(group.Key, name, where, posts[0].Kind, Math.Min(allPlaces, placesLimit ?? allPlaces),
                    HoursOf(state.Key, group.Key, custom?.DefaultHours ?? Hours.DayAndNight), holders, sites, Goods.None)
                {
                    AllPlaces = allPlaces,
                    Limited = placesLimit is not null,
                    CustomWage = custom?.WagePerShift,
                    TitleKey = titleKey,
                    UniformKey = titleKey,
                    Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(titleKey)),
                });
            }
        }
        var runners = new List<HolderLine>();
        foreach (var (id, key) in _runners)
        {
            if (key == state.Key && _residents.TryGetValue(id, out var r))
            {
                var c = world.LastingIds.Find(new LastingId(id));
                runners.Add(new HolderLine(c, WindowDisplayName(id, r.Name), Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                {
                    LastingId = id,
                    Status = ResidentStatusOf(world, id, state.Key),
                    RawName = r.Name,
                });
            }
        }
        int allRunnerPlaces = RunnerPlaces(state.Key);
        int? runnerLim = PlacesLimit(state.Key, RunnerLine + state.Key);
        int shownRunnerPlaces = runnerLim is not null ? Math.Min(allRunnerPlaces, runnerLim.Value) : Math.Max(allRunnerPlaces, runners.Count);
        lines.Add(new WorkLine(RunnerLine + state.Key, "Porters", isCity ? "owned buildings" : "around town", PostKind.Runner,
            shownRunnerPlaces, Hours.DayAndNight,
            runners, [], Goods.None)
        {
            AllPlaces = allRunnerPlaces,
            Limited = runnerLim is not null,
            TitleKey = RunnerTitleKey,
            UniformKey = RunnerTitleKey,
            Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(RunnerTitleKey)),
        });
        int jailorPlaces = isCity ? 0 : JailorPlaces(world, town.Number);
        int? jailorLim = PlacesLimit(state.Key, JailorLine + state.Key);
        if (!isCity && (jailorPlaces > 0 || _jailors.Values.Contains(state.Key) || jailorLim is not null))
        {
            var jailors = new List<HolderLine>();
            foreach (var (id, key) in _jailors)
            {
                if (key == state.Key && _residents.TryGetValue(id, out var r))
                {
                    var c = world.LastingIds.Find(new LastingId(id));
                    jailors.Add(new HolderLine(c, WindowDisplayName(id, r.Name), Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                    {
                        LastingId = id,
                        Status = ResidentStatusOf(world, id, state.Key),
                        RawName = r.Name,
                    });
                }
            }
            int shownJailorPlaces = jailorLim is not null ? Math.Min(jailorPlaces, jailorLim.Value) : Math.Max(jailorPlaces, jailors.Count);
            lines.Add(new WorkLine(JailorLine + state.Key, "Jailors", "cages & prisoners", PostKind.Jailor, shownJailorPlaces,
                Hours.DayAndNight, jailors, [], Goods.None)
            {
                AllPlaces = jailorPlaces,
                Limited = jailorLim is not null,
                TitleKey = JailorTitleKey,
                UniformKey = JailorTitleKey,
                Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(JailorTitleKey)),
            });
        }
        var caravanLines = new List<CaravanLine>();
        foreach (var cv in _caravans)
            if (cv.Town == state.Key)
            {
                string effDest = cv.Destination.Length > 0 ? cv.Destination : state.TraderDestination;
                bool isSupply = IsPlayerTownDestination(effDest, out _);
                string destLabel = cv.Destination.Length > 0
                    ? ResolveDestinationLabel(world, town, cv.Destination)
                    : (state.TraderDestination.Length > 0 ? ResolveDestinationLabel(world, town, state.TraderDestination) : "Town default");
                caravanLines.Add(new CaravanLine(cv.Number, cv.Leader != 0 && _residents.TryGetValue(cv.Leader, out var lr) ? WindowDisplayName(cv.Leader, lr.Name) : "",
                    cv.Members.Count, cv.Approved, cv.Leader != 0 ? TripStage(cv.Leader) : "",
                    CountInPool(cv.Animals, cv.Town, CaravanPool.PackAnimals), CountInPool(cv.Animals, cv.Town, CaravanPool.GuardAnimals))
                {
                    Away = CaravanAway(world, cv, town),
                    Destination = cv.Destination,
                    DestinationName = destLabel,
                    ReturnGoods = cv.ReturnGoods,
                    IsSupplyRoute = isSupply,
                });
            }
        var traders = new List<HolderLine>();
        foreach (var (id, key) in _traders)
        {
            if (key == state.Key && _residents.TryGetValue(id, out var r))
            {
                var c = world.LastingIds.Find(new LastingId(id));
                var led = CaravanLedBy(id);
                traders.Add(new HolderLine(c, WindowDisplayName(id, r.Name), Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                {
                    Group = led?.Number ?? 0,
                    Approved = led?.Approved ?? false,
                    GroupSize = led?.Members.Count ?? 0,
                    LastingId = id,
                    Status = ResidentStatusOf(world, id, state.Key),
                    RawName = r.Name,
                });
            }
        }
        int allTraderPlaces = TraderPlaces(state.Key);
        int? traderLim = PlacesLimit(state.Key, TraderLine + state.Key);
        lines.Add(new WorkLine(TraderLine + state.Key, "Caravan traders", "caravan runs", PostKind.Trader, Math.Min(allTraderPlaces, traderLim ?? allTraderPlaces), Hours.DayAndNight,
            traders, [], state.TraderGoods)
        {
            AllPlaces = allTraderPlaces,
            Limited = traderLim is not null,
            Caravans = caravanLines,
            TitleKey = TraderTitleKey,
            UniformKey = TraderTitleKey,
            Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(TraderTitleKey)),
        });
        var caravanGuards = new List<HolderLine>();
        foreach (var (id, key) in _caravanGuards)
        {
            if (key == state.Key && _residents.TryGetValue(id, out var r))
            {
                var c = world.LastingIds.Find(new LastingId(id));
                var of = CaravanOfGuard(id);
                caravanGuards.Add(new HolderLine(c, WindowDisplayName(id, r.Name), Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                {
                    Group = of?.Number ?? 0,
                    Pinned = of?.Pinned.Contains(id) ?? _benchedGuards.Contains(id),
                    LastingId = id,
                    Status = ResidentStatusOf(world, id, state.Key),
                    RawName = r.Name,
                });
            }
        }
        int? cgLim = PlacesLimit(state.Key, CaravanGuardLine + state.Key);
        lines.Add(new WorkLine(CaravanGuardLine + state.Key, "Caravan guards", "escorting traders", PostKind.CaravanGuard,
            cgLim is { } cgl ? Math.Clamp(cgl, 0, Math.Max(0, state.Cap)) : int.MaxValue, Hours.DayAndNight, caravanGuards, [], Goods.None)
        {
            AllPlaces = Math.Max(1, state.Cap),
            Limited = cgLim is not null,
            Caravans = caravanLines,
            TitleKey = CaravanGuardTitleKey,
            UniformKey = CaravanGuardTitleKey,
            Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(CaravanGuardTitleKey)),
        });
        if (!isCity)
        {
            var patrolLines = new List<PatrolLine>();
            foreach (var pt in _patrols)
                if (pt.Town == state.Key)
                {
                    var end = RoadEnd(world, pt);
                    string roadName = end?.Name ?? "";
                    var roadPos = end is { Pos: var rp } ? new Vector2(rp.X, rp.Z) : Vector2.Zero;
                    string roadRegion = "";
                    if (end is { Pos: var rp2 })
                    {
                        if (IsPlayerTownDestination(pt.Road, out string pDestKey) && FindTown(world, pDestKey) is { } pDestTown)
                            roadRegion = IsCityProperty(pDestTown) ? "City property" : "Your town";
                        else
                            roadRegion = RegionNameAt(rp2);
                    }
                    patrolLines.Add(new PatrolLine(pt.Number, pt.Leader != 0 && _residents.TryGetValue(pt.Leader, out var pr) ? WindowDisplayName(pt.Leader, pr.Name) : "",
                        pt.Members.Count, pt.Road, roadName, PatrolStageText(pt, roadName))
                    {
                        Away = PatrolAway(world, pt, town),
                        RoadPos = roadPos,
                        RoadRegion = roadRegion,
                    });
                }
            var patrolLeaders = new List<HolderLine>();
            foreach (var (id, key) in _patrolLeaders)
            {
                if (key == state.Key && _residents.TryGetValue(id, out var r))
                {
                    var c = world.LastingIds.Find(new LastingId(id));
                    var led = PatrolLedBy(id);
                    patrolLeaders.Add(new HolderLine(c, WindowDisplayName(id, r.Name), Shift.Always, false,
                        _pay.GetValueOrDefault(id)?.Unpaid > 0)
                    {
                        Group = led?.Number ?? 0,
                        GroupSize = led?.Members.Count ?? 0,
                        LastingId = id,
                        Status = ResidentStatusOf(world, id, state.Key),
                        RawName = r.Name,
                    });
                }
            }
            int allPatrolLeaderPlaces = PatrolLeaderPlaces(state.Key);
            int? plLim = PlacesLimit(state.Key, PatrolLeaderLine + state.Key);
            lines.Add(new WorkLine(PatrolLeaderLine + state.Key, "Road patrol leaders", "road patrols", PostKind.PatrolLeader, Math.Min(allPatrolLeaderPlaces, plLim ?? allPatrolLeaderPlaces),
                PatrolHours(state.Key), patrolLeaders, [], Goods.None)
            {
                AllPlaces = allPatrolLeaderPlaces,
                Limited = plLim is not null,
                Patrols = patrolLines,
                PatrolsDefend = PatrolsDefend(state.Key),
                TitleKey = PatrolLeaderTitleKey,
                UniformKey = PatrolLeaderTitleKey,
                Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(PatrolLeaderTitleKey)),
            });
            var roadGuards = new List<HolderLine>();
            foreach (var (id, key) in _roadGuards)
            {
                if (key == state.Key && _residents.TryGetValue(id, out var r))
                {
                    var c = world.LastingIds.Find(new LastingId(id));
                    var of = PatrolOfGuard(id);
                    roadGuards.Add(new HolderLine(c, WindowDisplayName(id, r.Name), Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                    {
                        Group = of?.Number ?? 0,
                        Pinned = of?.Pinned.Contains(id) ?? _benchedRoadGuards.Contains(id),
                        LastingId = id,
                        Status = ResidentStatusOf(world, id, state.Key),
                        RawName = r.Name,
                    });
                }
            }
            int? rgLim = PlacesLimit(state.Key, RoadGuardLine + state.Key);
            lines.Add(new WorkLine(RoadGuardLine + state.Key, "Road patrol guards", "walking the roads", PostKind.RoadGuard,
                rgLim is { } rgl ? Math.Clamp(rgl, 0, Math.Max(0, state.Cap)) : int.MaxValue, PatrolHours(state.Key), roadGuards, [], Goods.None)
            {
                AllPlaces = Math.Max(1, state.Cap),
                Limited = rgLim is not null,
                Patrols = patrolLines,
                TitleKey = RoadGuardTitleKey,
                UniformKey = RoadGuardTitleKey,
                Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(RoadGuardTitleKey)),
            });
            int handlerPlaces = HandlerPlaces(state);
            int? handlerLim = PlacesLimit(state.Key, HandlerLine + state.Key);
            if (handlerPlaces > 0 || _handlers.Values.Contains(state.Key) || handlerLim is not null)
            {
                var handlers = new List<HolderLine>();
                foreach (var (id, key) in _handlers)
                {
                    if (key == state.Key && _residents.TryGetValue(id, out var r))
                    {
                        var c = world.LastingIds.Find(new LastingId(id));
                        handlers.Add(new HolderLine(c, WindowDisplayName(id, r.Name), Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                        {
                            LastingId = id,
                            Status = ResidentStatusOf(world, id, state.Key),
                            RawName = r.Name,
                        });
                    }
                }
                int shownHandlerPlaces = handlerLim is not null ? Math.Min(handlerPlaces, handlerLim.Value) : Math.Max(handlerPlaces, handlers.Count);
                lines.Add(new WorkLine(HandlerLine + state.Key, "Beast handlers", "town animals", PostKind.BeastHandler,
                    shownHandlerPlaces, Hours.DayAndNight, handlers, [], Goods.None)
                {
                    AllPlaces = handlerPlaces,
                    Limited = handlerLim is not null,
                    TitleKey = HandlerTitleKey,
                    UniformKey = HandlerTitleKey,
                    Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(HandlerTitleKey)),
                });
            }
            int townAnimalCount = AnimalsOf(state.Key);
            if (townAnimalCount > 0 || state.AnimalCap > 0)
            {
                int cap = Math.Max(townAnimalCount, Math.Max(1, state.AnimalCap));
                List<HolderLine> AnimalHolders(AnimalRole role, string site = "", int jobType = 0)
                {
                    var list = new List<HolderLine>();
                    foreach (var (aid, a) in _animals)
                    {
                        if (a.Town != state.Key || a.Role != role) continue;
                        if (role == AnimalRole.ModJob && (a.ModJobSite != site || a.ModJobType != jobType)) continue;
                        var ac = world.LastingIds.Find(new LastingId(aid));
                        if (ac.IsNone) continue;
                        string tag = role == AnimalRole.Pack && world.Characters.TryResolveNext(ac, out int s) && world.Characters.Cold(s) is { } acold
                            ? (HasBackpack(acold) ? FiefdomText.T($"{a.Name} (backpack)") : FiefdomText.T($"{a.Name} (needs backpack)"))
                            : a.Name;
                        var cv = role is AnimalRole.Pack or AnimalRole.CaravanGuard ? CaravanOfAnimal(aid) : null;
                        list.Add(new HolderLine(ac, tag, Shift.Always, false, false)
                        {
                            Group = cv?.Number ?? 0,
                            Pinned = cv?.PinnedAnimals.Contains(aid) ?? _benchedAnimals.Contains(aid),
                        });
                    }
                    return list;
                }
                lines.Add(new WorkLine(PackAnimalLine + state.Key, "Caravan pack animals", "carrying surplus", PostKind.AnimalRole, cap, Hours.DayAndNight,
                    AnimalHolders(AnimalRole.Pack), [], Goods.None) { Caravans = caravanLines });
                lines.Add(new WorkLine(GuardAnimalLine + state.Key, "Guard animals", "patrolling with guards", PostKind.AnimalRole, cap, Hours.DayAndNight,
                    AnimalHolders(AnimalRole.Guard), [], Goods.None));
                lines.Add(new WorkLine(CaravanAnimalLine + state.Key, "Caravan guard animals", "escorting caravans", PostKind.AnimalRole, cap, Hours.DayAndNight,
                    AnimalHolders(AnimalRole.CaravanGuard), [], Goods.None) { Caravans = caravanLines });

                foreach (var offer in JobOffers.AllAnimals())
                {
                    foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
                    {
                        if (!offer.Buildings.Contains(site.Record)) continue;
                        string where = site.Parent is not null && FindParentSiteOrShell(world, site) is { } outer ? EngineHooks.InBuildingPhrase(outer) : "outside";
                        string key = $"{AnimalOfferLine}{site.Id}|{offer.Type}";
                        var holders = AnimalHolders(AnimalRole.ModJob, site.Id, offer.Type);
                        lines.Add(new WorkLine(key, $"{EngineHooks.SiteDisplayName(site)}: {offer.Caption}", where, PostKind.AnimalOffer, Math.Max(1, holders.Count),
                            Hours.DayAndNight, holders, [site.Id], Goods.None));
                    }
                }
            }
        }
        int residentCount = ResidentsOf(state.Key);
        foreach (var kind in FiefdomApi.JobKinds)
        {
            if (!kind.IsTownWide) continue;
            string lineKey = TownCustomLineKey(kind.Id, state.Key);
            var cholders = new List<HolderLine>();
            foreach (var (id, h) in _holders)
            {
                if (h.Town != state.Key || h.Site.Length != 0 || h.CustomKind != kind.Id) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                var pay = _pay.GetValueOrDefault(id);
                string rawCH = _residents.TryGetValue(id, out var r) ? r.Name : "someone";
                cholders.Add(new HolderLine(c, WindowDisplayName(id, rawCH), h.Shift, pay?.Eating ?? false, pay?.Unpaid > 0)
                {
                    LastingId = id,
                    Status = ResidentStatusOf(world, id, state.Key),
                    RawName = rawCH,
                });
            }
            string customKey = CustomTitleKey(kind.Id);
            int kindPlaces = Math.Max(0, kind.TownPlaces!(residentCount));
            int? kindLimit = PlacesLimit(state.Key, lineKey);
            lines.Add(new WorkLine(lineKey, kind.DisplayName, "around town", PostKind.Custom, Math.Min(kindPlaces, kindLimit ?? kindPlaces),
                HoursOf(state.Key, lineKey, kind.DefaultHours), cholders, [], Goods.None)
            {
                AllPlaces = kindPlaces,
                Limited = kindLimit is not null,
                CustomWage = kind.WagePerShift,
                TitleKey = customKey,
                UniformKey = customKey,
                Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(customKey)),
            });
        }
        if (!isCity)
        {
            // Town-wide Patrol guards line (no guardhouse required; Lives here: Guards buildings are preferred barracks capacity).
            string patrolKey = PatrolGuardLine + state.Key;
            var patrolHours = HoursOf(state.Key, patrolKey);
            var patrolHolders = new List<HolderLine>();
            int patrolIdx = 0;
            foreach (var (id, tKey) in _patrolGuards)
            {
                if (tKey != state.Key) continue;
                int myIdx = patrolIdx++;
                if (!_residents.TryGetValue(id, out var r)) continue;
                var m = world.LastingIds.Find(new LastingId(id));
                if (!m.IsNone && (!world.Characters.TryResolveNext(m, out int slot) || !world.Characters.Next[slot].Alive)) continue;
                var shift = patrolHours switch
                {
                    Hours.Day => Shift.Day,
                    Hours.Night => Shift.Night,
                    Hours.TwoShifts => myIdx % 2 == 0 ? Shift.Day : Shift.Night,
                    _ => Shift.Always,
                };
                patrolHolders.Add(new HolderLine(m, WindowDisplayName(id, r.Name), shift, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                {
                    LastingId = id,
                    Status = ResidentStatusOf(world, id, state.Key),
                    RawName = r.Name,
                });
            }
            int? pgLim = PlacesLimit(state.Key, patrolKey);
            lines.Add(new WorkLine(patrolKey, "Town guards", "patrolling the town", PostKind.Guard,
                pgLim is { } pgl ? Math.Clamp(pgl, 0, Math.Max(0, state.Cap)) : int.MaxValue, patrolHours, patrolHolders, [], Goods.None)
            {
                AllPlaces = Math.Max(1, state.Cap),
                Limited = pgLim is not null,
                TitleKey = GuardPatrolTitleKey,
                UniformKey = GuardUniformKey,
                Uniform = state.Uniform.Count == 0 ? "" : UniformNames(state),
            });

            // Per-gate Gate guards lines (4 guards per finished wall gate, standing in flanking formation on the inside facing out).
            foreach (var gate in FinishedGates(world, town))
            {
                string gateKey = GateGuardLine + gate.Id;
                var gateHours = HoursOf(state.Key, gateKey);
                var gateHolders = new List<HolderLine>();
                int gateIdx = 0;
                foreach (var (id, info) in _gateGuards)
                {
                    if (info.Town != state.Key || info.Gate != gate.Id) continue;
                    int myIdx = gateIdx++;
                    if (!_residents.TryGetValue(id, out var r)) continue;
                    var m = world.LastingIds.Find(new LastingId(id));
                    if (!m.IsNone && (!world.Characters.TryResolveNext(m, out int slot) || !world.Characters.Next[slot].Alive)) continue;
                    var shift = gateHours switch
                    {
                        Hours.Day => Shift.Day,
                        Hours.Night => Shift.Night,
                        Hours.TwoShifts => myIdx % 2 == 0 ? Shift.Day : Shift.Night,
                        _ => Shift.Always,
                    };
                    gateHolders.Add(new HolderLine(m, WindowDisplayName(id, r.Name), shift, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                    {
                        LastingId = id,
                        Status = ResidentStatusOf(world, id, state.Key),
                        RawName = r.Name,
                    });
                }
                string gateUniformText = state.JobUniforms.TryGetValue(GateGuardUniformKey, out var gateUniformEntries) && gateUniformEntries.Count > 0
                    ? UniformNames(gateUniformEntries)
                    : (state.Uniform.Count == 0 ? "" : UniformNames(state));
                int? gateLim = PlacesLimit(state.Key, gateKey);
                lines.Add(new WorkLine(gateKey, "Gate guards", EngineHooks.SiteDisplayName(gate), PostKind.GateGuard,
                    EffectiveGatePlaces(state.Key, gate.Id), gateHours, gateHolders, [gate.Id], Goods.None)
                {
                    AllPlaces = GuardsPerGate,
                    Limited = gateLim is not null,
                    Gate = true,
                    TitleKey = GuardGateTitleKey,
                    UniformKey = GateGuardUniformKey,
                    Uniform = gateUniformText,
                });
            }
        }
        foreach (var def in _customJobs.Values)
        {
            if (def.Town != state.Key) continue;
            string lineKey = CustomJobLine + def.Id;
            var hours = HoursOf(state.Key, lineKey);
            var holders = new List<HolderLine>();
            foreach (var (cid, jid) in _customJobHolders)
            {
                if (jid != def.Id || !_residents.TryGetValue(cid, out var r)) continue;
                var m = world.LastingIds.Find(new LastingId(cid));
                var pay = _pay.GetValueOrDefault(cid);
                holders.Add(new HolderLine(m, WindowDisplayName(cid, r.Name), CustomJobShiftOf(def, cid), pay?.Eating ?? false, pay?.Unpaid > 0)
                {
                    LastingId = cid,
                    Status = ResidentStatusOf(world, cid, state.Key),
                    RawName = r.Name,
                });
            }
            string where = def.Duties.Count == 0 ? "no duties yet"
                : def.Duties.Count == 1 ? DutyLabel(world, def.Duties[0], town.Owner)
                : $"{DutyLabel(world, def.Duties[0], town.Owner)} +{def.Duties.Count - 1}";
            lines.Add(new WorkLine(lineKey, def.Name, where, PostKind.CustomJob,
                def.Capacity == 0 ? int.MaxValue : def.Capacity, hours, holders, [], Goods.None)
            {
                TitleKey = CustomJobTitleKey(def.Id),
                UniformKey = lineKey,
                Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(lineKey)),
                CustomJob = MakeCustomJobView(world, def, town.Owner),
            });
        }
        if (_lineSexRules.Count > 0 || state.HiddenLines.Count > 0)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                bool hidden = state.HiddenLines.Contains(lines[i].Key);
                var sr = lines[i].Kind is PostKind.AnimalRole or PostKind.AnimalOffer
                    ? WorkSexRule.Anyone
                    : LineSexRuleOf(state.Key, lines[i].Key);
                if (hidden || sr != WorkSexRule.Anyone)
                    lines[i] = lines[i] with { SexRule = sr, Hidden = hidden };
            }
        }
        return lines;
    }

    /// <summary>
    /// Short human-readable label for a shop counter's chosen <see cref="Goods"/> flags.
    /// </summary>
    public static string GoodsSummary(Goods sells)
    {
        if (sells == Goods.None) return "nothing";
        var parts = new List<string>();
        if ((sells & Goods.Food) != 0) parts.Add("Food");
        if ((sells & Goods.Medicine) != 0) parts.Add("Medicine");
        if ((sells & Goods.Drugs) != 0) parts.Add("Drinks & Drugs");
        if ((sells & Goods.Weapons) != 0) parts.Add("Weapons");
        if ((sells & Goods.Armour) != 0) parts.Add("Armor");
        if ((sells & Goods.Bags) != 0) parts.Add("Bags");
        if ((sells & Goods.Robotics) != 0) parts.Add("Robotics");
        if ((sells & Goods.Other) != 0) parts.Add("General");
        return parts.Count <= 2 ? string.Join(" & ", parts) : $"{parts[0]} +{parts.Count - 1}";
    }

    /// <summary>
    /// The races seen near the town lately and those its guards attack on sight, by name, then the factions the same way.
    /// </summary>
    List<PolicyLine> PolicyLines(World world, PlayerTown town, TownState state)
    {
        var races = new SortedSet<string>(state.Seen.Keys, StringComparer.Ordinal);
        races.UnionWith(state.AttackOnSight);
        races.UnionWith(state.AttackRaceSexes.Keys);
        var own = PlayerRaces(world, town.Owner);
        races.UnionWith(own);
        return [.. races.Select(id =>
        {
            string seen = state.Seen.TryGetValue(id, out double at)
                ? world.GameHours - at < 1 ? "here now" : world.GameHours - at < 24 ? "seen today" : FiefdomText.T($"seen {Math.Floor((world.GameHours - at) / 24)} days ago")
                : own.Contains(id) ? "in your faction" : "not seen lately";
            var mask = state.AttackMaskOf(id);
            return new PolicyLine(id, SettlerData.RaceName(id), mask != SexMask.None, seen, Fate: state.RaceFates.GetValueOrDefault(id),
                AttackMask: mask, TwoSexes: SettlerData.HasTwoSexes(id));
        }).OrderBy(p => p.Name, StringComparer.Ordinal), .. FactionPolicyLines(world, state)];
    }

    /// <summary>
    /// The factions (other than the player's) seen near the town lately and those its guards attack on sight, by name. A marked faction whose mod
    /// was taken out stays listed by its id, so the player can clear it.
    /// </summary>
    IEnumerable<PolicyLine> FactionPolicyLines(World world, TownState state)
    {
        var factions = new SortedSet<string>(state.SeenFactions.Keys, StringComparer.Ordinal);
        factions.UnionWith(state.AttackFactions);
        return factions.Select(id =>
        {
            string seen = state.SeenFactions.TryGetValue(id, out double at)
                ? world.GameHours - at < 1 ? "here now" : world.GameHours - at < 24 ? "seen today" : FiefdomText.T($"seen {Math.Floor((world.GameHours - at) / 24)} days ago")
                : "not seen lately";
            string name = FactionName(id) is { } known ? known : FiefdomText.T($"{id} (not in this game)");
            return new PolicyLine(id, name, state.AttackFactions.Contains(id), seen, Faction: true, Fate: state.FactionFates.GetValueOrDefault(id));
        }).OrderBy(p => p.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// Race and sex summary for a resident (for example "Greenlander, man", "Shek, woman", or "Skeleton" for single-sex races).
    /// </summary>
    static (string Tag, bool TwoSexes, bool Female) ResidentTagOf(World world, CharacterId c)
    {
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { Race.StringId: { } raceId } cold)
            return ("", false, false);
        string raceName = SettlerData.RaceName(raceId);
        if (!SettlerData.HasTwoSexes(raceId)) return (raceName, false, false);
        bool female = CharacterIsFemale(cold);
        return (FiefdomText.T($"{raceName}, {(female ? "woman" : "man")}"), true, female);
    }

    /// <summary>
    /// The town's residents with what they do: their post (or none) and their live current activity.
    /// </summary>
    List<PersonLine> PeopleLines(World world, PlayerTown town, TownState state, HashSet<string> stockRecords,
        List<(Meitou.Simulation.Production.Machine Box, Meitou.Simulation.Items.Inventory Stock)> stockBoxes)
    {
        var people = new List<PersonLine>();
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            string post = RoleOf(id) switch
            {
                TownRole.Post => $"{NameOfPost(world, _holders[id])}, {Names.Of(_holders[id].Shift)}",
                TownRole.Porter => "porter, day and night",
                TownRole.Jailor => "jailor, day and night",
                TownRole.Trader => _traderTrips.TryGetValue(id, out var tr) ? FiefdomText.T($"caravan trader ({tr.Stage.ToString().ToLowerInvariant()} {tr.DestinationName})") : "caravan trader",
                TownRole.CaravanGuard => "caravan guard",
                TownRole.BeastHandler => "beast handler, day and night",
                TownRole.PatrolLeader => PatrolLedBy(id) is { } led ? FiefdomText.T($"road patrol leader, Road patrol {led.Number} ({PatrolStageText(led, RoadEnd(world, led)?.Name ?? "")})") : "road patrol leader",
                TownRole.RoadGuard => PatrolOfGuard(id) is { } walks ? FiefdomText.T($"road patrol guard, Road patrol {walks.Number}") : "road patrol guard, in no patrol",
                TownRole.Steward => StewardDutyText(id),
                TownRole.Guard => string.IsNullOrEmpty(r.Home) ? "town guard" : FiefdomText.T($"town guard ({NameOfSite(world, r.Home)})"),
                TownRole.GateGuard => FiefdomText.T($"gate guard, {NameOfSite(world, _gateGuards[id].Gate)}"),
                TownRole.CustomJob => CustomJobOf(id)?.Name ?? "custom job",
                TownRole.None => "",
            };
            var (tag, two, female) = ResidentTagOf(world, c);
            var status = ResidentStatusOf(world, id, state.Key);
            var (actKind, actText) = DescribeResidentActivity(world, town, state, id, c, status, stockRecords, stockBoxes);
            var cold = !c.IsNone && world.Characters.TryResolveNext(c, out int rSlot) ? world.Characters.Cold(rSlot) : null;
            bool isRobot = cold is not null && IsRobot(cold);
            var (cashCats, cashNote) = CitizenPurseInfo(world, id, r, cold);
            short[] statsSnapshot = CitizenStatFields.Capture(cold?.Stats);
            string relocateTo = _relocations.TryGetValue(id, out var rel)
                ? (rel.Returning ? (FindTown(world, rel.OriginTown)?.Name ?? rel.OriginTown) : (FindTown(world, rel.DestTown)?.Name ?? rel.DestTown))
                : "";
            people.Add(new PersonLine(c, WindowDisplayName(id, r.Name), post, r.FromPlayer, tag, two, female, id, status, actKind, actText, isRobot, relocateTo)
            {
                RawName = r.Name,
                CashCats = cashCats,
                CashNote = cashNote,
                Stats = statsSnapshot,
            });
        }
        return people;
    }

    (long CashCats, string CashNote) CitizenPurseInfo(World world, ulong id, Resident r, CharacterCold? cold)
    {
        if (cold is null) return (0L, FiefdomText.T("Purse unavailable while unloaded"));
        var primary = world.Squads.Find(cold.SquadId) is { OwnPurse: true } sq ? sq : null;
        if (primary is null) return (0L, FiefdomText.T("No personal or squad purse"));

        var homeSq = MerchantHomePurseSquad(world, id, primary);
        long primaryMoney = primary.Money > 0 ? primary.Money : 0L;
        long homeMoney = homeSq is { Money: > 0 } ? homeSq.Money : 0L;
        long total = primaryMoney + homeMoney;

        string tag = primary.ModTags.TryGetValue(ModId, out string? t) ? t : "";
        string note;
        if (tag.StartsWith(ShopTag, StringComparison.Ordinal))
        {
            note = homeSq is not null
                ? FiefdomText.T($"Shop counter purse: c.{FiefdomView.FormatNum(primaryMoney)} | Household purse (shared): c.{FiefdomView.FormatNum(homeMoney)}")
                : FiefdomText.T($"Shop counter purse: c.{FiefdomView.FormatNum(primaryMoney)}");
        }
        else if (tag.StartsWith(GuardTag, StringComparison.Ordinal) || ParseRobotSquadTown(tag, out bool isRg) is not null && isRg)
        {
            note = FiefdomText.T($"Guard squad purse (shared): c.{FiefdomView.FormatNum(primaryMoney)}");
        }
        else if (ParseRobotSquadTown(tag, out bool isRobotGuard) is not null && !isRobotGuard)
        {
            note = FiefdomText.T($"Robot residents purse (shared): c.{FiefdomView.FormatNum(primaryMoney)}");
        }
        else if (InRoadSquad(world, primary.Id))
        {
            note = FiefdomText.T($"Road squad purse (shared): c.{FiefdomView.FormatNum(primaryMoney)}");
        }
        else if (tag.StartsWith(HomeTag, StringComparison.Ordinal))
        {
            string homeLabel = r.Home.Length > 0 ? NameOfSite(world, r.Home) : "home";
            note = FiefdomText.T($"Household purse ({homeLabel}, shared): c.{FiefdomView.FormatNum(primaryMoney)}");
        }
        else
        {
            note = FiefdomText.T($"Squad purse (shared): c.{FiefdomView.FormatNum(primaryMoney)}");
        }
        return (total, note);
    }

    /// <summary>
    /// The town's posts with their holders, and its residents with no post.
    /// </summary>
    List<PostLine> PostLines(World world, PlayerTown town, TownState state, out List<PersonLine> unposted)
    {
        var lines = new List<PostLine>();
        foreach (var post in PostsOf(world, town.Number))
        {
            var holders = new List<HolderLine>();
            foreach (var (id, h) in _holders)
            {
                if (!post.HeldBy(h)) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (!c.IsNone)
                {
                    string rawPH = _residents.TryGetValue(id, out var r) ? r.Name : "someone";
                    holders.Add(new HolderLine(c, WindowDisplayName(id, rawPH), h.Shift) { LastingId = id, RawName = rawPH });
                }
            }
            string name = post.Site.Parent is not null && FindParentSiteOrShell(world, post.Site) is { } outer ? $"{NameOf(post)} {EngineHooks.InBuildingPhrase(outer)}" : NameOf(post);
            lines.Add(new PostLine(post.Site.Id, name, post.Kind, post.Places, holders,
                HoldersOn(post, Shift.Day) < post.Places, HoldersOn(post, Shift.Night) < post.Places,
                post.Kind == PostKind.Counter ? SellsAt(post.Site.Id) : Goods.None));
        }

        unposted = [];
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key || HasRole(id) || _relocations.ContainsKey(id)) continue;
            if (IsResidentAwayCaptured(world, id, state.Key)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone)
            {
                var (tag, two, female) = ResidentTagOf(world, c);
                unposted.Add(new PersonLine(c, WindowDisplayName(id, r.Name), "", false, tag, two, female, id, ResidentStatus.Normal) { RawName = r.Name });
            }
        }
        return lines;
    }

    /// <summary>
    /// What the window says of one group.
    /// </summary>
    GroupLine GroupOf(World world, PlayerTown town, TownState state, SettlerGroup g)
    {
        string name = _data.Db.Find(g.Template)?.Name ?? "travellers";
        if (g.Visiting)
            return new GroupLine(g.Serial, g.Stage == GroupStage.Travelling ? FiefdomText.T($"Visitors ({name}) are on their way.") : FiefdomText.T($"Visitors ({name}) are in town."), false, null);
        if (g.Stage == GroupStage.Travelling) return new GroupLine(g.Serial, FiefdomText.T($"A group ({name}) is on its way."), false, null);

        if (PlatoonOf(world, g) is not { State: PlatoonState.Loaded } p || world.Squads.Find(p.SquadId) is not { } squad)
            return new GroupLine(g.Serial, g.Accepted ? FiefdomText.T($"A group ({name}) you took in will move in when you are near.")
                : FiefdomText.T($"A group ({name}) waits outside town for your answer."), !g.Accepted, null);

        var members = Applying(world, p, squad);
        if (members.Count == 0) return new GroupLine(g.Serial, FiefdomText.T($"A group ({name}) has no one left to settle."), false, null);

        var (allowed, blocked) = PartitionByRace(world, state, members);
        bool partial = allowed.Count > 0 && blocked.Count > 0;
        var judged = partial ? allowed : members;
        var a = Assess(world, town, state, p, squad, judged);
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in judged)
        {
            if (world.Characters.TryResolveNext(id, out int slot) && world.Characters.Cold(slot) is { Race: { } race } cold)
            {
                string key = SettlerData.HasTwoSexes(race.StringId)
                    ? $"{SettlerData.RaceName(race.StringId)}|{(CharacterIsFemale(cold) ? "f" : "m")}"
                    : $"{SettlerData.RaceName(race.StringId)}|";
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
        var makeup = counts.Select(p =>
        {
            int bar = p.Key.IndexOf('|');
            string rname = p.Key[..bar], sx = p.Key[(bar + 1)..];
            string label = sx switch
            {
                "m" => p.Value == 1 ? FiefdomText.T($"{rname} man") : FiefdomText.T($"{rname} men"),
                "f" => p.Value == 1 ? FiefdomText.T($"{rname} woman") : FiefdomText.T($"{rname} women"),
                _ => rname,
            };
            return judged.Count > 1 ? $"{p.Value} {label}" : label;
        });
        string whoDesc = string.Join(", ", makeup);
        // Their money is their own: on moving in it goes to their home's purse, never from the player.
        string text = partial
            ? FiefdomText.T($"{allowed.Count} of {members.Count} people ({whoDesc}) match your settler rules and ask to live here ({blocked.Count} kept out by your rules will move on)")
            : members.Count == 1 ? FiefdomText.T($"1 person ({whoDesc}) asks to live here") : FiefdomText.T($"{members.Count} people ({whoDesc}) ask to live here");
        if (a.RuleBroken is { } broken) text += " (" + FiefdomText.T(broken) + ")";
        text += squad.Money > 0 ? FiefdomText.T($". They bring {FiefdomView.FormatNum(squad.Money)} cats of their own into their home's purse") : FiefdomText.T(". They bring no money");
        text += FiefdomText.T(a.Armed ? " and carry weapons." : " and come unarmed.");
        return new GroupLine(g.Serial, text, !g.Accepted, a.HardRefusal);
    }

    /// <summary>
    /// When the next group comes, in words.
    /// </summary>
    static string NextGroupText(World world, TownState state, bool coming, bool hasHome, int free, int residents, int pull, bool anyCandidate, bool wouldFitWithBeds, bool isCity = false)
    {
        if (!state.Open) return isCity ? "Closed: no solo applicants come." : "Closed: no settlers come.";
        if (coming) return isCity ? "An applicant is on the way: no other comes until they settle or move on." : "A group is coming: no other comes until it has settled or gone.";
        if (residents >= state.Cap) return isCity ? "This city property is at its resident cap." : "The town is at its cap.";
        if (!hasHome && !anyCandidate) return "No home yet: let residents live in a building (its own panel).";
        if (!anyCandidate)
        {
            if (!wouldFitWithBeds) return "No matching group anywhere: check the Races tab, weather setting, or faction relations.";
            return free <= 0
                ? "No free bed: build beds in a residents' home (robotic races need no bed)."
                : "Not enough free beds for any matching group: build more beds in a residents' home.";
        }
        if (pull < NoArrivalsBelow) return FiefdomText.T($"The pull is below {NoArrivalsBelow}: nobody wants to come.");
        if (residents == 0) return isCity
            ? "Open to solo workers: an occasional applicant should stop by soon."
            : "New town: settlers are looking your way and should head over soon.";

        double avg = ExpectedSettlerHours(pull, state.Pace, residents, isCity);
        if (isCity)
        {
            return avg < 48
                ? FiefdomText.T($"Solo workers roll periodically (about every {Math.Max(1, (int)Math.Round(avg)).ToString(CultureInfo.InvariantCulture)} hours on average).")
                : FiefdomText.T($"Solo workers roll periodically (about every {Math.Round(avg / 24, 1).ToString(CultureInfo.InvariantCulture)} days on average).");
        }
        return avg < 48
            ? FiefdomText.T($"Settlers roll periodically (about every {Math.Max(1, (int)Math.Round(avg)).ToString(CultureInfo.InvariantCulture)} hours on average).")
            : FiefdomText.T($"Settlers roll periodically (about every {Math.Round(avg / 24, 1).ToString(CultureInfo.InvariantCulture)} days on average).");
    }

    /// <summary>
    /// Every storage box's mark as it applies: town stock inside a building whose boxes are all town stock, whatever its own mark, else its own.
    /// Boxes in such a building are added to <paramref name="inStorehouse"/>.
    /// </summary>
    Dictionary<string, StorageMark> EffectiveMarks(World world, Dictionary<string, int> siteTown, HashSet<string> inStorehouse)
    {
        var marks = new Dictionary<string, StorageMark>(StringComparer.Ordinal);
        foreach (string id in siteTown.Keys)
        {
            if (world.Buildings.Find(id) is not { } site || !StorageRecords.Contains(site.Record)) continue;

            if (IsDisposalBox(id))
            {
                marks[id] = StorageMark.KeepForMe;
                continue;
            }
            bool stored = (site.Parent is { } parent && (_rules.GetValueOrDefault(parent) & BuildingRule.TownStock) != 0)
                || (ResolveCanonicalParentKey(world, site) is { } canon && (_rules.GetValueOrDefault(canon) & BuildingRule.TownStock) != 0);
            if (stored) inStorehouse.Add(id);
            marks[id] = stored ? StorageMark.TownStock : _marks.GetValueOrDefault(id);
        }
        return marks;
    }

    /// <summary>
    /// Each town's numbers for the window.
    /// </summary>
    Dictionary<int, TownCounts> Count(Dictionary<string, int> siteTown, Dictionary<string, StorageMark> marks)
    {
        var counts = new Dictionary<int, TownCounts>();
        foreach (var group in siteTown.GroupBy(p => p.Value))
        {
            var buildings = group.Where(p => !marks.ContainsKey(p.Key)).Select(p => p.Key).ToList();
            int homes = buildings.Count(id => (_rules.GetValueOrDefault(id) & BuildingRule.Residents) != 0);
            int stores = buildings.Count(id => (_rules.GetValueOrDefault(id) & BuildingRule.TownStock) != 0);
            var boxes = group.Where(p => marks.ContainsKey(p.Key)).Select(p => marks[p.Key]).ToList();
            counts[group.Key] = new TownCounts(buildings.Count, homes, stores, boxes.Count, boxes.Count(m => m == StorageMark.TownStock));
        }
        return counts;
    }

    /// <summary>
    /// Live enslaved town workers mapped to their town's number, for the right-click menu.
    /// </summary>
    Dictionary<CharacterId, int> SlaveIds(World world)
    {
        var map = new Dictionary<CharacterId, int>();
        var table = world.Characters;
        foreach (var (id, rec) in _slaves)
        {
            if (FindTown(world, rec.Town) is not { } town) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int s) || table.Cold(s) is not { Medical.Dead: false }) continue;
            map[c] = town.Number;
        }
        return map;
    }

    /// <summary>
    /// The town's enslaved workers for the Residents tab: name and current status.
    /// </summary>
    List<SlaveLine> SlaveLines(World world, TownState state)
    {
        var list = new List<SlaveLine>();
        var table = world.Characters;
        foreach (var (id, rec) in _slaves)
        {
            if (rec.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int s) || table.Cold(s) is not { Medical.Dead: false } cold) continue;
            string status = IsCaptiveInTransit(id) ? "in prisoner convoy"
                : cold.SlaveState >= 2 ? "escaped"
                : cold.IsImprisoned ? "in cage"
                : rec.WorkSite.Length > 0 && (world.Buildings.Find(rec.WorkSite) is not null || (Meitou.Simulation.Production.ProductionSystem.IsNatural(rec.WorkSite) && world.Machines.Find(rec.WorkSite) is not null))
                    ? FiefdomText.T($"working at {NameOfSite(world, rec.WorkSite)} (unpaid)")
                : "returning to cage";
            list.Add(new SlaveLine(c, cold.Name, status, CaptiveTransferDestLabel(world, id), id));
        }
        return list;
    }

    List<AnimalLine> AnimalLines(World world, TownState state, out List<AnimalLine> free)
    {
        var all = new List<AnimalLine>();
        free = [];
        var table = world.Characters;
        foreach (var (id, a) in _animals)
        {
            if (a.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            string race = cold.Race?.Name ?? "Animal";
            string role = a.Role switch
            {
                AnimalRole.Guard => "guard animal",
                AnimalRole.Pack => "caravan pack animal",
                AnimalRole.CaravanGuard => "caravan guard animal",
                AnimalRole.ModJob => JobOffers.Of(a.ModJobType)?.Caption ?? "assigned",
                _ => "roaming",
            };
            var line = new AnimalLine(c, a.Name, race, role, IsRoboticAnimal(cold), HasBackpack(cold), a.FromPlayer);
            all.Add(line);
            if (a.Role == AnimalRole.Free) free.Add(line);
        }
        return all;
    }
}
