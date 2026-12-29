using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// When a post holder works: by day, by night, or around the clock.
/// </summary>
public enum Shift : byte
{
    Day,
    Night,
    Always,
}

/// <summary>
/// What kind of post a piece of furniture makes.
/// </summary>
public enum PostKind : byte
{
    /// <summary>A machine people work: a research bench, farm, mine or well, refinery, crafting bench (the game's operate job).</summary>
    Machine,

    /// <summary>A gun turret (the game's turret guard job).</summary>
    Turret,

    /// <summary>A shop counter inside a building (the mod's merchant job: keeps it stocked from town stock).</summary>
    Counter,

    /// <summary>A guard's bed in a guardhouse (the guard squad's own package: patrols or the gates).</summary>
    Guard,

    /// <summary>A food runner (the mod's job: carries meals from town stock to hungry residents and guards).</summary>
    Runner,

    /// <summary>A building another code mod offers one of its jobs on, for people (the game's job offers): the holder gets that job there.</summary>
    Offer,

    /// <summary>A custom work post kind registered by another code mod via <see cref="FiefdomApi.RegisterJobKind"/>.</summary>
    Custom,

    /// <summary>A piece of cosmetic furniture marked by the player as a work post.</summary>
    Cosmetic,

    /// <summary>A town jailor (cages downed hostiles, enslaves caged prisoners when policy allows, and feeds hungry prisoners).</summary>
    Jailor,

    /// <summary>A town trader (carries surplus town-stock goods to friendly NPC towns and sells them).</summary>
    Trader,

    /// <summary>A player-defined custom job with an ordered priority list of duties (save format 32).</summary>
    CustomJob,

    /// <summary>A caravan guard (walks with town traders on caravan runs and fights off threats along the road).</summary>
    CaravanGuard,

    /// <summary>A beast handler (feeds organic town animals, tops up animal feeders, bandages/repairs hurt animals, and runs basic beast training).</summary>
    BeastHandler,

    /// <summary>A town animal role line (Guard animals, Pack animals, or Caravan guard animals).</summary>
    AnimalRole,

    /// <summary>An animal-only job offered on a town building by another code mod.</summary>
    AnimalOffer,

    /// <summary>A Patrol leader (leads a Road patrol along the road to a town the player picks).</summary>
    PatrolLeader,

    /// <summary>A Road guard (walks with a Road patrol and fights what it meets on the road).</summary>
    RoadGuard,

    /// <summary>A gate guard (stands in flanking formation inside a finished wall gate, up to four per gate).</summary>
    GateGuard,

    /// <summary>An item furnace incinerator worker (empties Raw Iron output and burns unwanted items from disposal boxes or loose ground).</summary>
    Furnace,
}

/// <summary>
/// The hours a line of work keeps: around the clock (the default, like a squad job), by day, by night, or in two shifts (one person by day and
/// another by night on each place).
/// </summary>
public enum Hours : byte
{
    DayAndNight,
    Day,
    Night,
    TwoShifts,
}

/// <summary>
/// A resident's post: the town, the furniture's building id (empty for town-wide custom jobs), the shift, the offered job when the post is
/// another mod's job on that building (0 for the furniture's own job), and the custom job kind id when registered via <see cref="FiefdomApi"/>.
/// </summary>
public sealed record PostHolder(string Town, string Site, Shift Shift, int Offer = 0, string? CustomKind = null);

/// <summary>
/// A job Fiefdom put on a townsperson's job list: its type and building. Fiefdom only ever takes off the jobs it gave, so a job the player or
/// another mod gave the same person stays.
/// </summary>
public readonly record struct GivenJob(TaskType Type, string Site);

/// <summary>
/// Puts someone on a line of work (the same furniture in the same building): <paramref name="Character"/>, or with none the first resident
/// without a post.
/// </summary>
public sealed record AddWorker(int Town, string Line, CharacterId Character) : SettlerCommand, IPausedCommand;

/// <summary>
/// Takes the most recently added worker off a line of work.
/// </summary>
public sealed record RemoveWorker(int Town, string Line) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets the hours a line of work keeps; its workers' shifts follow, and any who no longer fit lose the post.
/// </summary>
public sealed record SetLineHours(int Town, string Line, Hours Hours) : SettlerCommand, IPausedCommand;

/// <summary>
/// Sets how many may work a line of work on each shift, from 0 (closed) up to its furniture's places; -1 takes the limit off. Workers past the
/// new number lose the post, and nothing that fills posts (the steward, the fill button, the mining duty, covering similar work) goes past it.
/// </summary>
public sealed record SetLinePlaces(int Town, string Line, int Places) : SettlerCommand, IPausedCommand;

/// <summary>
/// Hides or restores a work line in the Work tab. Hidden lines are skipped by automatic staffing while current manual workers keep working.
/// </summary>
public sealed record SetLineHidden(int Town, string Line, bool Hidden) : SettlerCommand, IPausedCommand;

/// <summary>
/// Puts every resident of the town without a post on the first line with a place free.
/// </summary>
public sealed record PutIdleToWork(int Town) : SettlerCommand, IPausedCommand;

/// <summary>
/// Puts a resident of the town on a post (a work machine or turret of the town with a place free on the shift).
/// </summary>
public sealed record AssignPost(int Town, CharacterId Character, string Site, int Offer = 0) : SettlerCommand, IPausedCommand;

/// <summary>
/// Takes a resident off their post.
/// </summary>
public sealed record ClearPost(CharacterId Character) : SettlerCommand, IPausedCommand
{
    /// <summary>Optional lasting id fallback when unassigning an unloaded/missing resident.</summary>
    public ulong LastingId { get; init; }
}

/// <summary>
/// Changes the shift of a resident's post.
/// </summary>
public sealed record SetShift(CharacterId Character, Shift Shift) : SettlerCommand, IPausedCommand;

/// <summary>
/// For testing: every resident of the town without a post takes an open one.
/// </summary>
public sealed record TakePosts(int Town) : SettlerCommand;

/// <summary>
/// For testing: plans one piece of furniture (<paramref name="Record"/>) in every home of the town, at <paramref name="Offset"/> from the home's
/// middle, for the selection to build.
/// </summary>
public sealed record PlanFurniture(int Town, string Record, Vector3 Offset) : SettlerCommand;

/// <summary>
/// For testing: puts <paramref name="Count"/> of item <paramref name="Record"/> into the town's first town-stock box.
/// </summary>
public sealed record FillTownStock(int Town, string Record, int Count) : SettlerCommand;

/// <summary>
/// For testing: puts <paramref name="Count"/> of item <paramref name="Record"/> into the stock of every active merchant shop in the town.
/// </summary>
public sealed record FillTownShops(int Town, string Record, int Count) : SettlerCommand;

/// <summary>
/// For testing: every active merchant shop of a town sells <paramref name="Sells"/> (None leaves it) and restocks from outside now.
/// </summary>
public sealed record RestockTownShops(int Town, Goods Sells) : SettlerCommand;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The hours the day shift starts and the night shift starts.
    /// </summary>
    public const int DayShiftStarts = 7, NightShiftStarts = 19;

    /// <summary>
    /// The building function of a shop counter (the game's player shops look for it inside a building).
    /// </summary>
    public const int ShopCounterFunction = 9;

    /// <summary>
    /// A worker below this hunger leaves the job to eat (the game's own "hungry" line in dialogue), and goes back once at or above
    /// <see cref="Fed"/> (where the game stops a character eating more).
    /// </summary>
    const float Hungry = 1.7f, Fed = 2.5f;

    /// <summary>
    /// A worker's pay record: which shifts they worked today (bit 1 day, 2 night), how many day changes in a row went unpaid, and whether they are
    /// off eating (saved, but for the eating flag, which the next step works out again).
    /// </summary>
    sealed class PayState
    {
        public byte Worked;
        public byte Unpaid;
        public bool Eating;
    }

    /// <summary>
    /// The workers' pay records, by lasting id.
    /// </summary>
    readonly SortedDictionary<ulong, PayState> _pay = [];

    /// <summary>
    /// A worker's pay record, made when first asked for.
    /// </summary>
    PayState PayOf(ulong id) => _pay.TryGetValue(id, out var p) ? p : _pay[id] = new PayState();

    /// <summary>
    /// What each town's workers were last paid at a day change, by town key (for the window only, not saved).
    /// </summary>
    readonly Dictionary<string, (long Paid, int Unpaid)> _lastBill = new(StringComparer.Ordinal);

    /// <summary>
    /// At a day change: every worker is paid the wage for each shift they worked that day, from the player's money into their home's purse, in
    /// lasting-id order while the money lasts. One left unpaid stops working until paid; three day changes unpaid in a row and they leave the town.
    /// Merchants are paid no wage: they live on their share of the takings (<see cref="PayShares"/>).
    /// </summary>
    void PayWages(World world)
    {
        var table = world.Characters;
        _lastBill.Clear();
        foreach (var (id, holder) in _holders.ToList())
        {
            if (IsResidentAwayCaptured(world, id, holder.Town)) continue;
            var pay = PayOf(id);
            int shifts = (pay.Worked & 1) + (pay.Worked >> 1 & 1);
            pay.Worked = 0;
            if (IsMerchant(world, holder) || !ShouldFiefdomPay(world, id))
            {
                pay.Unpaid = 0;
                continue;
            }

            long wage = TownWage(id, ShiftWageOf(holder), world, holder.Town);
            if (wage <= 0)
            {
                pay.Unpaid = 0;
                continue;
            }

            // One who stopped working unpaid is owed a shift's back pay, which puts them back to work.
            long owed = wage * (shifts > 0 ? shifts : pay.Unpaid > 0 ? 1 : 0);
            var bill = _lastBill.GetValueOrDefault(holder.Town);
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold || !IsHumanMember(world, cold)) continue;
            string name = _residents.TryGetValue(id, out var r) ? r.Name : cold.Name;
            Log($"{name}: worked {shifts} shift(s) today, owed {owed}, hunger {cold.Medical?.Hunger ?? 0:0.00}{(pay.Unpaid > 0 ? $", unpaid {pay.Unpaid} day(s)" : "")}");

            if (owed > 0 && TrySpendTownMoney(world, holder.Town, owed))
            {
                long takeHome = DockFineFromWage(world, id, owed);
                if (world.Squads.Find(cold.SquadId) is { OwnPurse: true } home) home.Money += takeHome;
                if (pay.Unpaid > 0) TownOf(holder.Town).Tell(world.GameHours, $"{name} was paid and is back at work");
                pay.Unpaid = 0;
                if (FiefdomApi.HasTownEventListeners)
                    EmitTownEvent(world, FiefdomTownEventKind.WagesPaid, holder.Town, FindTown(world, holder.Town)?.Name ?? holder.Town, actorLastingId: id,
                        amount: owed);
                _lastBill[holder.Town] = (bill.Paid + owed, bill.Unpaid);
            }
            else if (owed > 0 || pay.Unpaid > 0)
            {
                pay.Unpaid++;
                _lastBill[holder.Town] = (bill.Paid, bill.Unpaid + 1);
                int leaveDays = UnpaidLeaveDays(id, world, holder.Town);
                if (pay.Unpaid >= leaveDays && CanLeaveOrEvict(world, id))
                {
                    TownOf(holder.Town).Tell(world.GameHours, pay.Unpaid == 1, $"{name} left the town: unpaid 1 day running", $"{name} left the town: unpaid {pay.Unpaid} days running");
                    Log($"{name}: unpaid {pay.Unpaid} day(s), leaving");
                    HandInCurrentJobUniform(world, id);
                    _holders.Remove(id);
                    _pay.Remove(id);
                    Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
                }
                else if (StoppedUnpaid(id, pay.Unpaid))
                {
                    TownOf(holder.Town).Tell(world.GameHours, $"{name} went unpaid and stopped working");
                    Log($"{name}: unpaid ({pay.Unpaid} day(s)), owed {owed}, faction has {TownMoney(world, holder.Town)}");
                }
            }
        }
        PayRunners(world);
        PayJailors(world);
        PayStewards(world);
        PayTraders(world);
        PayHandlers(world);
        PayCaravanGuards(world);
        PayRoadPatrols(world);
        PayGuards(world);
        PayCustomJobs(world);
        CheckLowWageTurnover(world);
        foreach (var id in _pay.Keys.Where(k => !HasRole(k)).ToList()) _pay.Remove(id);
        foreach (var (town, (paid, unpaid)) in _lastBill) Log($"wages for {town}: {paid} cats paid, {unpaid} unpaid, faction has {TownMoney(world, town)}");
        _dirty = true;
    }

    /// <summary>
    /// Pays one non-post town role (guard, porter, jailor, steward, trader, handler, road patrol), with the wage and unpaid patience other
    /// mods' decisions give, and any fine owed docked. Returns true if paid, false if unpaid (with <paramref name="shouldLeave"/>
    /// set when the unpaid day count reached the character's personal limit and they can leave).
    /// </summary>
    bool TryPayRoleWage(World world, ulong id, string townKey, long baseWage, PayState pay, Meitou.Simulation.Factions.Squad? squad, out long owed, out bool shouldLeave)
    {
        owed = 0;
        shouldLeave = false;
        if (!ShouldFiefdomPay(world, id)) { pay.Unpaid = 0; return true; }
        if (IsResidentAwayCaptured(world, id, townKey)) return true;

        owed = TownWage(id, baseWage, world, townKey);
        if (owed <= 0) { pay.Unpaid = 0; return true; }

        var bill = _lastBill.GetValueOrDefault(townKey);
        if (TrySpendTownMoney(world, townKey, owed))
        {
            long takeHome = DockFineFromWage(world, id, owed);
            if (squad is { OwnPurse: true }) squad.Money += takeHome;
            pay.Unpaid = 0;
            if (FiefdomApi.HasTownEventListeners)
                EmitTownEvent(world, FiefdomTownEventKind.WagesPaid, townKey, FindTown(world, townKey)?.Name ?? townKey, actorLastingId: id, amount: owed);
            _lastBill[townKey] = (bill.Paid + owed, bill.Unpaid);
            return true;
        }

        pay.Unpaid++;
        _lastBill[townKey] = (bill.Paid, bill.Unpaid + 1);
        int leaveDays = UnpaidLeaveDays(id, world, townKey);
        shouldLeave = pay.Unpaid >= leaveDays && CanLeaveOrEvict(world, id);
        return false;
    }

    /// <summary>
    /// The residents' posts, by lasting id (saved).
    /// </summary>
    readonly SortedDictionary<ulong, PostHolder> _holders = [];

    /// <summary>
    /// The hours each line of work keeps, by town key and line key; a line not listed keeps the default, day and night (saved).
    /// </summary>
    readonly SortedDictionary<string, Hours> _lineHours = new(StringComparer.Ordinal);

    /// <summary>
    /// A post: the furniture's building, what kind it is, how many may work it on each shift (the data's max operators; a turret takes one), the
    /// offered job for another mod's work (0 for the furniture's own), and the kind of work its holder also covers elsewhere in town while on
    /// shift (null for none; see <see cref="CoverOf"/>).
    /// </summary>
    public readonly record struct WorkPost(BuildSite Site, PostKind Kind, int Places, int Offer = 0, string? Cover = null, string? CustomKind = null)
    {
        /// <summary>
        /// The order that gives a holder of this post its job on the building.
        /// </summary>
        public TaskType Order => Kind switch
        {
            PostKind.Turret => TaskType.UseTurret,
            PostKind.Counter => (TaskType)MerchantRow,
            PostKind.Furnace => (TaskType)IncinerateRow,
            PostKind.Cosmetic => (TaskType)StandPostRow,
            PostKind.Offer or PostKind.Custom => (TaskType)Offer,
            _ => TaskType.OperateMachinery,
        };

        /// <summary>
        /// The job type the list then holds: the game stores some orders as another type (a turret's as its man-a-turret job).
        /// </summary>
        public TaskType Job => PermaJobs.JobOf(Order) ?? Order;

        /// <summary>
        /// Whether <paramref name="holder"/> holds this post.
        /// </summary>
        public bool HeldBy(PostHolder holder) => holder.Site == Site.Id && holder.Offer == Offer && holder.CustomKind == CustomKind;
    }

    /// <summary>
    /// A post's line of work using its language-invariant English <c>BaseName</c> so saved and hashed work-line settings never break or desync
    /// across localized clients: each shop counter is its own line (<see cref="ShopLine"/> + its building id); other furniture of the same kind in
    /// one building shares a line; another mod's job on it is a line of its own.
    /// </summary>
    string LineOf(BuildSite site, int offer = 0, string? customKind = null)
    {
        if (customKind is null && offer == 0 && CounterRecords.Contains(site.Record))
            return ShopLine + site.Id;
        string name = InvariantSiteName(site);
        string prefix = ProductionSystem.IsTownWork(site.Id) ? "pub:" : (site.Parent ?? "");
        return customKind is not null ? $"{prefix}|custom:{customKind}|{name}"
            : offer != 0 ? $"{prefix}|offer:{offer}|{name}"
            : $"{prefix}|{name}";
    }

    static string LegacyLocalizedLineOf(BuildSite site, int offer = 0, string? customKind = null) =>
        customKind is not null ? $"{site.Parent ?? ""}|custom:{customKind}|{site.Name}"
        : offer != 0 ? $"{site.Parent ?? ""}|{site.Name}: {CaptionOf(offer)}"
        : CounterRecords.Contains(site.Record) ? ShopLine + site.Id
        : $"{site.Parent ?? ""}|{site.Name}";

    string LegacyInvariantCaptionLineOf(BuildSite site, int offer) =>
        $"{site.Parent ?? ""}|{InvariantSiteName(site)}: {CaptionOf(offer)}";

    /// <summary>
    /// Migrates pre-overhaul localized or caption-keyed work-line keys (<c>_lineHours</c>, <c>_linePlaces</c>, <c>_lineSexRules</c>)
    /// onto their language-invariant <see cref="LineOf(BuildSite, int, string?)"/> keys on save load.
    /// </summary>
    void MigrateLocalizedLineKeys(World world)
    {
        if (_lineHours.Count == 0 && _linePlaces.Count == 0 && _lineSexRules.Count == 0
            && !_towns.Values.Any(static t => t.HiddenLines.Count > 0)) return;

        void MigrateKey(string key, string oldFull, string newFull, string oldLine, string newLine)
        {
            if (string.Equals(oldFull, newFull, StringComparison.Ordinal)) return;
            if (_lineHours.Remove(oldFull, out var h) && !_lineHours.ContainsKey(newFull)) _lineHours[newFull] = h;
            if (_linePlaces.Remove(oldFull, out int p) && !_linePlaces.ContainsKey(newFull)) _linePlaces[newFull] = p;
            if (_lineSexRules.Remove(oldFull, out var sr) && !_lineSexRules.ContainsKey(newFull)) _lineSexRules[newFull] = sr;
            if (_towns.TryGetValue(key, out var tstate) && tstate.HiddenLines.Remove(oldLine)) tstate.HiddenLines.Add(newLine);
        }

        var migrateTowns = new List<PlayerTown>();
        foreach (var town in world.Buildings.Towns) migrateTowns.Add(town);
        if (_cityProperties.Count > 0)
            foreach (var (cityTown, _) in EnsureCityPropertyRuntime(world).ActiveList)
                migrateTowns.Add(cityTown);

        foreach (var town in migrateTowns)
        {
            if (KeyOf(town) is not { } key) continue;
            foreach (var post in WorkPosts(world, town.Number))
            {
                string newLine = LineOf(post);
                string newFull = key + "#" + newLine;
                string oldLoc = LegacyLocalizedLineOf(post.Site, post.Offer, post.CustomKind);
                MigrateKey(key, key + "#" + oldLoc, newFull, oldLoc, newLine);
                if (post.Offer != 0 && post.CustomKind is null)
                {
                    string oldCap = LegacyInvariantCaptionLineOf(post.Site, post.Offer);
                    MigrateKey(key, key + "#" + oldCap, newFull, oldCap, newLine);
                }
            }
        }
    }

    string LineDisplayLabel(World world, int townNumber, string line)
    {
        if (line.StartsWith(ShopLine, StringComparison.Ordinal)
            && world.Buildings.Find(line[ShopLine.Length..]) is { } shopSite)
            return EngineHooks.SiteDisplayName(shopSite);
        foreach (var p in PostsOf(world, townNumber))
            if (LineOf(p) == line) return NameOf(p);
        return LineDisplayLabel(line);
    }

    /// <summary>
    /// An offered job's caption, or its number when no mod offers it any more (its holders lose the post at the next step).
    /// </summary>
    static string CaptionOf(int offer) => JobOffers.Of(offer)?.Caption ?? $"job {offer}";

    /// <summary>
    /// The line of work of a post.
    /// </summary>
    string LineOf(WorkPost post) => LineOf(post.Site, post.Offer, post.CustomKind);

    /// <summary>
    /// The line of work a holder's post belongs to, or null when its building (or natural resource node) is gone.
    /// </summary>
    string? LineOf(World world, PostHolder holder) =>
        holder.Site.Length == 0 && holder.CustomKind is not null ? TownCustomLineKey(holder.CustomKind, holder.Town)
        : FindSiteOrShell(world, holder.Site) is { } site ? LineOf(site, holder.Offer, holder.CustomKind)
        : ProductionSystem.IsNatural(holder.Site) && FindTown(world, holder.Town) is { } ntown && !IsCityProperty(ntown) && TryMakeNaturalSite(world, holder.Site, ntown, out var nsite)
            ? LineOf(nsite, holder.Offer, holder.CustomKind)
        : null;

    /// <summary>
    /// The kind of work a machine's holder covers beyond their own post: any farm for a farmer (every crop is its own machine type), else the
    /// machine type (the functionality record, which a machine's tiers share: Well, Well II and Well III are one); null for a machine without one.
    /// </summary>
    static string? CoverOf(MachineData data) =>
        data.Farm is not null ? "farm" : data.Functionality is { } functionality ? "machine:" + functionality : null;

    /// <summary>
    /// The hours a line keeps.
    /// </summary>
    Hours HoursOf(string town, string line, Hours fallback = Hours.DayAndNight) => _lineHours.GetValueOrDefault(town + "#" + line, fallback);

    /// <summary>
    /// The places a shift the player has left on each line of work (key "town#line"), from 0 (closed) up; a line not listed takes as many as its
    /// furniture has places.
    /// </summary>
    readonly SortedDictionary<string, int> _linePlaces = new(StringComparer.Ordinal);

    /// <summary>The places a shift the player has left on a line, or null when the line takes as many as its furniture has.</summary>
    int? PlacesLimit(string town, string line) => _linePlaces.Count > 0 && _linePlaces.TryGetValue(town + "#" + line, out int n) ? n : null;

    /// <summary>
    /// Per-line worker sex eligibility rules (key "town#line"; omitted means <see cref="WorkSexRule.Anyone"/>; saved in format 38).
    /// </summary>
    readonly SortedDictionary<string, WorkSexRule> _lineSexRules = new(StringComparer.Ordinal);

    /// <summary>The worker sex rule for <paramref name="line"/> in town <paramref name="town"/>.</summary>
    WorkSexRule LineSexRuleOf(string town, string line) =>
        _lineSexRules.Count > 0 && _lineSexRules.TryGetValue(town + "#" + line, out var rule) ? rule : WorkSexRule.Anyone;

    /// <summary>
    /// Whether resident <paramref name="residentId"/> satisfies <paramref name="rule"/>. Single-sex races match only
    /// <see cref="WorkSexRule.Anyone"/> and are skipped by <see cref="WorkSexRule.MenOnly"/> and <see cref="WorkSexRule.WomenOnly"/>.
    /// </summary>
    bool MatchesWorkSexRule(World world, ulong residentId, WorkSexRule rule)
    {
        if (rule == WorkSexRule.Anyone) return true;
        var c = world.LastingIds.Find(new LastingId(residentId));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { Race.StringId: { } raceId } cold)
            return false;
        if (!SettlerData.HasTwoSexes(raceId)) return false;
        bool female = CharacterIsFemale(cold);
        return rule == WorkSexRule.WomenOnly ? female : !female;
    }

    /// <summary>Whether resident <paramref name="residentId"/> is eligible to hold <paramref name="line"/> in town <paramref name="townKey"/>.</summary>
    bool EligibleForLine(World world, string townKey, string line, ulong residentId) =>
        !IsResidentAwayCaptured(world, residentId, townKey) && MatchesWorkSexRule(world, residentId, LineSexRuleOf(townKey, line))
        && PersonAllowed(world, residentId);

    /// <summary>The first idle resident of <paramref name="townKey"/> eligible for <paramref name="line"/>, or 0 when none qualifies.</summary>
    ulong FirstEligibleIdle(World world, string townKey, string line)
    {
        foreach (ulong id in IdleResidents(world, townKey))
            if (EligibleForLine(world, townKey, line, id)) return id;
        return 0;
    }

    /// <summary>
    /// Updates a work line's worker sex rule and immediately steps off any current holders who no longer match it.
    /// </summary>
    void ApplyLineSexRule(World world, PlayerTown town, TownState state, string line, WorkSexRule rule, string actor)
    {
        if (string.IsNullOrEmpty(line) || rule > WorkSexRule.WomenOnly) return;
        if (TryParseAnimalLine(line, out _, out _, out _)) return;
        string key = state.Key;
        string dictKey = key + "#" + line;
        var old = LineSexRuleOf(key, line);
        if (old == rule) return;
        if (rule == WorkSexRule.Anyone) _lineSexRules.Remove(dictKey);
        else _lineSexRules[dictKey] = rule;

        int steppedOff = 0;
        if (rule != WorkSexRule.Anyone)
            steppedOff = RemoveIneligibleHolders(world, town, key, line, rule);

        string label = LineDisplayLabel(line);
        string ruleWords = rule switch
        {
            WorkSexRule.MenOnly => "men only",
            WorkSexRule.WomenOnly => "women only",
            _ => "anyone",
        };
        if (steppedOff == 0) state.Tell(world.GameHours, $"{actor}{label} now takes {ruleWords}");
        else state.Tell(world.GameHours, steppedOff == 1, $"{actor}{label} now takes {ruleWords} (1 worker stepped off)",
            $"{actor}{label} now takes {ruleWords} ({steppedOff} workers stepped off)");
        Log($"{town.Name}: line {line} sex rule set to {rule}; {steppedOff} holder(s) stepped off");
        _dirty = true;
    }

    string LineDisplayLabel(string line)
    {
        if (line.StartsWith(PatrolGuardLine, StringComparison.Ordinal)) return "Town guards";
        if (line.StartsWith(GateGuardLine, StringComparison.Ordinal)) return "Gate guards";
        if (line.StartsWith(RunnerLine, StringComparison.Ordinal)) return "Porters";
        if (line.StartsWith(JailorLine, StringComparison.Ordinal)) return "Jailors";
        if (line.StartsWith(TraderLine, StringComparison.Ordinal)) return "Caravan traders";
        if (line.StartsWith(CaravanGuardLine, StringComparison.Ordinal)) return "Caravan guards";
        if (line.StartsWith(PatrolLeaderLine, StringComparison.Ordinal)) return "Road patrol leaders";
        if (line.StartsWith(RoadGuardLine, StringComparison.Ordinal)) return "Road patrol guards";
        if (line.StartsWith(HandlerLine, StringComparison.Ordinal)) return "Beast handlers";
        if (line.StartsWith(CustomJobLine, StringComparison.Ordinal)
            && _customJobs.TryGetValue(line[CustomJobLine.Length..], out var def)) return def.Name;
        int bar = line.IndexOf('|');
        if (bar >= 0 && bar + 1 < line.Length)
        {
            string rest = line[(bar + 1)..];
            if (rest.StartsWith("offer:", StringComparison.Ordinal))
            {
                int bar2 = rest.IndexOf('|');
                if (bar2 > 6 && int.TryParse(rest.AsSpan(6, bar2 - 6), out int offerId) && bar2 + 1 < rest.Length)
                    return $"{rest[(bar2 + 1)..]}: {CaptionOf(offerId)}";
            }
            if (rest.StartsWith("custom:", StringComparison.Ordinal))
            {
                int bar2 = rest.IndexOf('|');
                if (bar2 > 7 && bar2 + 1 < rest.Length)
                    return rest[(bar2 + 1)..];
            }
            return rest;
        }
        return line;
    }

    int RemoveIneligibleHolders(World world, PlayerTown town, string key, string line, WorkSexRule rule)
    {
        int removed = 0;
        if (line.StartsWith(PatrolGuardLine, StringComparison.Ordinal))
        {
            foreach (ulong id in _patrolGuards.Where(p => p.Value == key).Select(p => p.Key).ToList())
                if (CanLeaveOrEvict(world, id) && !MatchesWorkSexRule(world, id, rule)) { Release(world, town, id); removed++; }
        }
        else if (line.StartsWith(GateGuardLine, StringComparison.Ordinal))
        {
            string gateId = line[GateGuardLine.Length..];
            foreach (ulong id in _gateGuards.Where(p => p.Value.Town == key && p.Value.Gate == gateId).Select(p => p.Key).ToList())
                if (CanLeaveOrEvict(world, id) && !MatchesWorkSexRule(world, id, rule)) { Release(world, town, id); removed++; }
        }
        else if (line.StartsWith(RunnerLine, StringComparison.Ordinal))
        {
            foreach (ulong id in _runners.Where(p => p.Value == key).Select(p => p.Key).ToList())
                if (!MatchesWorkSexRule(world, id, rule)) { StopRunner(world, id); removed++; }
        }
        else if (line.StartsWith(JailorLine, StringComparison.Ordinal))
        {
            foreach (ulong id in _jailors.Where(p => p.Value == key).Select(p => p.Key).ToList())
                if (!MatchesWorkSexRule(world, id, rule)) { StopJailor(world, id); removed++; }
        }
        else if (line.StartsWith(TraderLine, StringComparison.Ordinal))
        {
            foreach (ulong id in _traders.Where(p => p.Value == key).Select(p => p.Key).ToList())
                if (!MatchesWorkSexRule(world, id, rule)) { StopTrader(world, id); removed++; }
        }
        else if (line.StartsWith(CaravanGuardLine, StringComparison.Ordinal))
        {
            foreach (ulong id in _caravanGuards.Where(p => p.Value == key).Select(p => p.Key).ToList())
                if (!MatchesWorkSexRule(world, id, rule)) { StopCaravanGuard(world, id); removed++; }
        }
        else if (line.StartsWith(PatrolLeaderLine, StringComparison.Ordinal))
        {
            foreach (ulong id in _patrolLeaders.Where(p => p.Value == key).Select(p => p.Key).ToList())
                if (!MatchesWorkSexRule(world, id, rule)) { StopPatrolLeader(world, id); removed++; }
        }
        else if (line.StartsWith(RoadGuardLine, StringComparison.Ordinal))
        {
            foreach (ulong id in _roadGuards.Where(p => p.Value == key).Select(p => p.Key).ToList())
                if (!MatchesWorkSexRule(world, id, rule)) { StopRoadGuard(world, id); removed++; }
        }
        else if (line.StartsWith(HandlerLine, StringComparison.Ordinal))
        {
            foreach (ulong id in _handlers.Where(p => p.Value == key).Select(p => p.Key).ToList())
                if (!MatchesWorkSexRule(world, id, rule)) { StopHandler(world, id); removed++; }
        }
        else if (line.StartsWith(CustomJobLine, StringComparison.Ordinal))
        {
            string jobId = line[CustomJobLine.Length..];
            foreach (ulong id in _customJobHolders.Where(p => p.Value == jobId).Select(p => p.Key).ToList())
                if (!MatchesWorkSexRule(world, id, rule)) { StopCustomJob(world, id); removed++; }
        }
        else
        {
            foreach (var (id, h) in _holders.Where(p => p.Value.Town == key && LineOf(world, p.Value) == line).ToList())
            {
                if (MatchesWorkSexRule(world, id, rule)) continue;
                string? jobKey = JobUniformKeyOf(world, id);
                if (_holders.Remove(id))
                {
                    DropGiven(world, id);
                    if (jobKey is not null) HandInCurrentJobUniform(world, id, jobKey);
                    removed++;
                }
            }
        }
        return removed;
    }

    /// <summary>
    /// The one way to ask whether a post has a place free on a shift: its own places and the line's limit both. Never compare
    /// <see cref="HoldersOn"/> with <see cref="WorkPost.Places"/> alone where a worker is being placed.
    /// </summary>
    bool HasPlace(World world, string key, WorkPost post, int? limit, Shift shift, ulong except) =>
        HoldersOn(post, shift, except) < post.Places && (limit is not { } n || HoldersOnLine(world, key, LineOf(post), shift, except) < n);

    /// <summary>
    /// How many hold a post of line <paramref name="line"/> in town <paramref name="key"/> on <paramref name="shift"/>.
    /// </summary>
    int HoldersOnLine(World world, string key, string line, Shift shift, ulong except = 0)
    {
        int count = 0;
        foreach (var (id, holder) in _holders)
            if (id != except && holder.Town == key && Overlap(shift, holder.Shift) && LineOf(world, holder) == line) count++;
        return count;
    }

    /// <summary>
    /// The shift a new worker on a post of a line with <paramref name="hours"/> takes, or null when the post (or its line's limit) is full for
    /// those hours.
    /// </summary>
    Shift? FreeShift(World world, string key, WorkPost post, Hours hours, ulong except = 0)
    {
        int? limit = PlacesLimit(key, LineOf(post));
        if (limit == 0) return null;
        return hours switch
        {
            Hours.Day => HasPlace(world, key, post, limit, Shift.Day, except) ? Shift.Day : null,
            Hours.Night => HasPlace(world, key, post, limit, Shift.Night, except) ? Shift.Night : null,
            Hours.TwoShifts => HasPlace(world, key, post, limit, Shift.Day, except) ? Shift.Day
                : HasPlace(world, key, post, limit, Shift.Night, except) ? Shift.Night : null,
            _ => HasPlace(world, key, post, limit, Shift.Always, except) ? Shift.Always : null,
        };
    }

    /// <summary>
    /// Puts a worker on the first post of a line with a place free for its hours; false when the line is full.
    /// </summary>
    bool AddToLine(World world, PlayerTown town, string key, string line, ulong id, bool tell = true, bool automatic = false, bool skipWageCheck = false) =>
        AddToLine(world, town, key, line, id, out _, tell, automatic, skipWageCheck);

    bool AddToLine(World world, PlayerTown town, string key, string line, ulong id, out bool refusedForWage, bool tell = true, bool automatic = false, bool skipWageCheck = false)
    {
        refusedForWage = false;
        if (!EligibleForLine(world, key, line, id)) return false;
        if (ParseTownCustomKind(line, key) is { } kindId && FiefdomApi.FindJobKind(kindId) is { IsTownWide: true } kind)
        {
            var chours = HoursOf(key, line, kind.DefaultHours);
            int cap = Math.Max(0, kind.TownPlaces!(ResidentsOf(key)));
            if (PlacesLimit(key, line) is { } limit) cap = Math.Min(cap, limit);
            Shift? shift = chours switch
            {
                Hours.Day => CountTownCustom(key, kindId, Shift.Day, id) < cap ? Shift.Day : null,
                Hours.Night => CountTownCustom(key, kindId, Shift.Night, id) < cap ? Shift.Night : null,
                Hours.TwoShifts => CountTownCustom(key, kindId, Shift.Day, id) < cap ? Shift.Day
                    : CountTownCustom(key, kindId, Shift.Night, id) < cap ? Shift.Night : null,
                _ => CountTownCustom(key, kindId, Shift.Always, id) < cap ? Shift.Always : null,
            };
            if (shift is not { } s) return false;
            if (!skipWageCheck && RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: false, automatic, out string? cwhy, customKind: kindId))
            {
                refusedForWage = true;
                if (!automatic && tell && cwhy is not null) PostFactionMessage(world, town.Owner, cwhy);
                return false;
            }
            DropGiven(world, id);
            _holders[id] = new PostHolder(key, "", s, (int)kind.Task, kindId);
            if (tell) TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} took the post: {kind.DisplayName} ({Names.Of(s)})");
            Log($"{town.Name}: {_residents[id].Name} on custom job {kind.DisplayName} ({kindId}), {Names.Of(s)}");
            _dirty = true;
            return true;
        }

        bool isMerchantLine = line.StartsWith(ShopLine, StringComparison.Ordinal);
        var linePosts = new List<WorkPost>();
        bool anyMine = false;
        foreach (var p in PostsOf(world, town.Number))
        {
            if (LineOf(p) != line) continue;
            linePosts.Add(p);
            if (!anyMine && p.Kind == PostKind.Machine
                && world.Machines.Find(p.Site.Id) is { Data.Function: MachineData.MineFunction or MachineData.NaturalMineFunction })
                anyMine = true;
        }
        if (anyMine && linePosts.Count > 1)
        {
            linePosts.Sort((a, b) =>
            {
                float ya = world.Machines.Find(a.Site.Id)?.Yield ?? 0f;
                float yb = world.Machines.Find(b.Site.Id)?.Yield ?? 0f;
                int cmp = yb.CompareTo(ya);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Site.Id, b.Site.Id);
            });
        }
        foreach (var post in linePosts)
        {
            var fallback = FiefdomApi.FindJobKind(post.CustomKind)?.DefaultHours ?? Hours.DayAndNight;
            var hours = HoursOf(key, line, fallback);
            if (FreeShift(world, key, post, hours, id) is not { } shift) continue;
            if (!skipWageCheck && RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: isMerchantLine || post.Kind == PostKind.Counter, automatic, out string? pwhy, customKind: post.CustomKind))
            {
                refusedForWage = true;
                if (!automatic && tell && pwhy is not null) PostFactionMessage(world, town.Owner, pwhy);
                return false;
            }
            DropGiven(world, id);
            _holders[id] = new PostHolder(key, post.Site.Id, shift, post.Offer, post.CustomKind);
            if (tell) TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} took the post at the {NameOf(post)} ({Names.Of(shift)})");
            Log($"{town.Name}: {_residents[id].Name} on the {NameOf(post)} ({post.Site.Id}), {Names.Of(shift)}");
            _dirty = true;
            return true;
        }
        return false;
    }

    int CountTownCustom(string townKey, string kindId, Shift shift, ulong except = 0)
    {
        int count = 0;
        foreach (var (id, h) in _holders)
            if (id != except && h.Town == townKey && h.Site.Length == 0 && h.CustomKind == kindId && Overlap(shift, h.Shift)) count++;
        return count;
    }

    /// <summary>
    /// The residents of a town without a post, in lasting-id order (a lasting id of a living character).
    /// </summary>
    IEnumerable<ulong> IdleResidents(World world, string key) =>
        _residents.Where(p => p.Value.Town == key && !HasRole(p.Key) && !_relocations.ContainsKey(p.Key)
            && !world.LastingIds.Find(new LastingId(p.Key)).IsNone
            && !IsResidentAwayCaptured(world, p.Key, key)).Select(p => p.Key);

    /// <summary>
    /// The one role a resident holds. Every list that names roles (the Residents tab's post, job titles, job uniforms, the hiring talk's label,
    /// whether someone is idle) switches over it, and the compiler refuses a switch that leaves a role out, so a new role is added here and then
    /// wherever the build points.
    /// </summary>
    internal enum TownRole : byte { None, Post, Guard, GateGuard, Porter, Jailor, Trader, CaravanGuard, BeastHandler, PatrolLeader, RoadGuard, Steward, CustomJob }

    /// <summary>
    /// The role resident <paramref name="id"/> holds (assigning one role clears the others, so there is at most one).
    /// </summary>
    TownRole RoleOf(ulong id) =>
        _holders.ContainsKey(id) ? TownRole.Post
        : _gateGuards.ContainsKey(id) ? TownRole.GateGuard
        : _patrolGuards.ContainsKey(id) ? TownRole.Guard
        : OtherRoleOf(id);

    /// <summary>
    /// The role without a post or guard's bed of its own that resident <paramref name="id"/> holds, or none.
    /// </summary>
    TownRole OtherRoleOf(ulong id) =>
        _runners.ContainsKey(id) ? TownRole.Porter
        : _jailors.ContainsKey(id) ? TownRole.Jailor
        : _traders.ContainsKey(id) ? TownRole.Trader
        : _caravanGuards.ContainsKey(id) ? TownRole.CaravanGuard
        : _handlers.ContainsKey(id) ? TownRole.BeastHandler
        : _patrolLeaders.ContainsKey(id) ? TownRole.PatrolLeader
        : _roadGuards.ContainsKey(id) ? TownRole.RoadGuard
        : IsSteward(id) ? TownRole.Steward
        : _customJobHolders.ContainsKey(id) ? TownRole.CustomJob
        : TownRole.None;

    /// <summary>
    /// The job title and uniform key of a role with no post of its own (null for none, a post, whose key comes from its furniture, and a guard,
    /// whose title follows their guardhouse).
    /// </summary>
    static string? RoleKey(TownRole role) => role switch
    {
        TownRole.Porter => RunnerTitleKey,
        TownRole.Jailor => JailorTitleKey,
        TownRole.Trader => TraderTitleKey,
        TownRole.CaravanGuard => CaravanGuardTitleKey,
        TownRole.BeastHandler => HandlerTitleKey,
        TownRole.PatrolLeader => PatrolLeaderTitleKey,
        TownRole.RoadGuard => RoadGuardTitleKey,
        TownRole.Steward => StewardTitleKey,
        TownRole.None or TownRole.Post or TownRole.Guard or TownRole.GateGuard or TownRole.CustomJob => null,
    };

    /// <summary>
    /// Stops whatever role without a post of its own resident <paramref name="id"/> holds (porter, jailor, trader, caravan guard, beast handler),
    /// one after another should an old save have left two; a post and a guard's bed are left to their own callers.
    /// </summary>
    void StopRoles(World world, ulong id)
    {
        for (int guard = 0; guard < 8; guard++)
        {
            Action<World, ulong>? stop = OtherRoleOf(id) switch
            {
                TownRole.Porter => StopRunner,
                TownRole.Jailor => StopJailor,
                TownRole.Trader => StopTrader,
                TownRole.CaravanGuard => StopCaravanGuard,
                TownRole.BeastHandler => StopHandler,
                TownRole.PatrolLeader => StopPatrolLeader,
                TownRole.RoadGuard => StopRoadGuard,
                TownRole.Steward => StopSteward,
                TownRole.CustomJob => StopCustomJob,
                TownRole.None or TownRole.Post or TownRole.Guard or TownRole.GateGuard => null,
            };
            if (stop is null) return;
            stop(world, id);
        }
    }

    /// <summary>
    /// Whether a resident has work: any role.
    /// </summary>
    bool HasRole(ulong id) => RoleOf(id) != TownRole.None;

    internal static int? TryLineCommandTown(SettlerCommand command) => command switch
    {
        AddWorker a => a.Town,
        RemoveWorker r => r.Town,
        SetLineHours h => h.Town,
        SetLinePlaces l => l.Town,
        SetLineHidden hd => hd.Town,
        PutIdleToWork p => p.Town,
        _ => null,
    };

    /// <summary>
    /// Applies a line command; false when it is not one.
    /// </summary>
    bool ApplyLine(World world, SettlerCommand command)
    {
        if (TryLineCommandTown(command) is not { } number) return false;
        if (number == 0 || FindTownByNumber(world, number) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;

        switch (command)
        {
            case AddWorker add when add.Line.StartsWith(CustomJobLine, StringComparison.Ordinal):
                ApplyAddCustomJobWorker(world, new AddCustomJobWorker(add.Town, add.Line[CustomJobLine.Length..], add.Character) { Tick = world.Tick });
                return true;
            case AddWorker add:
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || _residents[id].Town != key || (add.Character.IsNone && IsGuard(id)) || !EligibleForLine(world, key, add.Line, id)) return true;
                bool isShop = add.Line.StartsWith(ShopLine, StringComparison.Ordinal);
                string? addCustomKind = ParseTownCustomKind(add.Line, key)
                    ?? PostsOf(world, town.Number).FirstOrDefault(p => LineOf(p) == add.Line).CustomKind;
                if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: isShop, automatic: false, out string? addWhy, customKind: addCustomKind))
                {
                    if (addWhy is not null) PostFactionMessage(world, town.Owner, addWhy);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, town, id)) return true;
                StopRoles(world, id);
                string? oldJobKey = JobUniformKeyOf(world, id);
                _holders.Remove(id, out var before);
                if (!AddToLine(world, town, key, add.Line, id) && before is not null) _holders[id] = before;
                else if (oldJobKey is not null && JobUniformKeyOf(world, id) != oldJobKey) HandInCurrentJobUniform(world, id, oldJobKey);
                return true;
            case RemoveWorker remove when remove.Line.StartsWith(CustomJobLine, StringComparison.Ordinal):
                ApplyRemoveCustomJobWorker(world, new RemoveCustomJobWorker(remove.Town, remove.Line[CustomJobLine.Length..], CharacterId.None) { Tick = world.Tick });
                return true;
            case RemoveWorker remove:
                var last = _holders.Where(h => h.Value.Town == key && LineOf(world, h.Value) == remove.Line)
                    .Select(h => h.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0)
                {
                    HandInCurrentJobUniform(world, last);
                    if (_holders.Remove(last, out var was))
                    {
                        TownOf(key).Tell(world.GameHours, $"{_residents[last].Name} left the post at the {NameOfPost(world, was)}");
                        DropGiven(world, last);
                        _dirty = true;
                    }
                }
                return true;
            case SetLineHours set:
                // Road patrols keep day hours unless set, so their line keeps every choice, day and night included.
                if (set.Hours == Hours.DayAndNight && !set.Line.StartsWith(PatrolLeaderLine, StringComparison.Ordinal)) _lineHours.Remove(key + "#" + set.Line);
                else _lineHours[key + "#" + set.Line] = set.Hours;
                if (set.Line.StartsWith(PatrolLeaderLine, StringComparison.Ordinal))
                    TownOf(key).Tell(world.GameHours, $"Road patrols now keep {set.Hours switch { Hours.Day => "day hours", Hours.Night => "night hours", Hours.TwoShifts => "two shifts, day and night", _ => "day and night" }}");
                if (set.Line.StartsWith(GateGuardLine, StringComparison.Ordinal))
                {
                    string gateId = set.Line[GateGuardLine.Length..];
                    int maxGate = EffectiveGatePlaces(key, gateId) * (set.Hours == Hours.TwoShifts ? 2 : 1);
                    int keptGate = 0;
                    foreach (var (gid, ginfo) in _gateGuards.ToList())
                    {
                        if (ginfo.Town != key || ginfo.Gate != gateId) continue;
                        if (++keptGate <= maxGate) continue;
                        string gname = _residents.TryGetValue(gid, out var gr) ? gr.Name : "A gate guard";
                        Release(world, town, gid);
                        TownOf(key).Tell(world.GameHours, $"{gname} left the gate guards: the new hours have no place for them");
                    }
                }
                if (set.Line.StartsWith(PatrolGuardLine, StringComparison.Ordinal)
                    && PlacesLimit(key, set.Line) is not null)
                {
                    int maxPatrol = EffectivePatrolGuardPlaces(key);
                    int keptPatrol = 0;
                    foreach (var (gid, gtown) in _patrolGuards.ToList())
                    {
                        if (gtown != key) continue;
                        if (++keptPatrol <= maxPatrol) continue;
                        string gname = _residents.TryGetValue(gid, out var gr) ? gr.Name : "A town guard";
                        Release(world, town, gid);
                        TownOf(key).Tell(world.GameHours, $"{gname} left the town guards: the new hours have no place for them");
                    }
                }
                var workers = _holders.Where(h => h.Value.Town == key && LineOf(world, h.Value) == set.Line)
                    .Select(h => (Id: h.Key, JobKey: JobUniformKeyOf(world, h.Key))).ToList();
                foreach (var (w, _) in workers) _holders.Remove(w);
                foreach (var (w, wKey) in workers)
                    if (!AddToLine(world, town, key, set.Line, w, tell: false, skipWageCheck: true))
                    {
                        HandInCurrentJobUniform(world, w, wKey);
                        TownOf(key).Tell(world.GameHours, $"{_residents[w].Name} has no post now: the new hours have no place for them");
                    }
                if (workers.Count > 0)
                {
                    string label = LineDisplayLabel(world, town.Number, set.Line);
                    TownOf(key).Tell(world.GameHours, $"The {label} work now keeps {set.Hours switch { Hours.Day => "day hours", Hours.Night => "night hours", Hours.TwoShifts => "two shifts", _ => "day and night" }}");
                }
                Log($"{town.Name}: line {set.Line} keeps {set.Hours}; {workers.Count} worker(s) placed again");
                _dirty = true;
                return true;
            case SetLinePlaces places:
            {
                string lineKey = key + "#" + places.Line;
                int? old = PlacesLimit(key, places.Line);
                if (places.Places < 0) _linePlaces.Remove(lineKey);
                else _linePlaces[lineKey] = places.Places;
                if (PlacesLimit(key, places.Line) == old) return true;
                var lost = new List<string>();
                int rePlaced = 0;
                if (places.Line.StartsWith(RunnerLine, StringComparison.Ordinal))
                {
                    int cap = EffectiveRunnerPlaces(key);
                    var cur = _runners.Where(r => r.Value == key).Select(r => r.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var rr)) lost.Add(rr.Name);
                        StopRunner(world, cur[i]);
                    }
                }
                else if (places.Line.StartsWith(JailorLine, StringComparison.Ordinal))
                {
                    int cap = EffectiveJailorPlaces(world, town.Number, key);
                    var cur = _jailors.Where(j => j.Value == key).Select(j => j.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var jr)) lost.Add(jr.Name);
                        StopJailor(world, cur[i]);
                    }
                }
                else if (places.Line.StartsWith(HandlerLine, StringComparison.Ordinal))
                {
                    int cap = EffectiveHandlerPlaces(TownOf(key));
                    var cur = _handlers.Where(h => h.Value == key).Select(h => h.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var hr)) lost.Add(hr.Name);
                        StopHandler(world, cur[i]);
                    }
                }
                else if (places.Line.StartsWith(GateGuardLine, StringComparison.Ordinal))
                {
                    string gateId = places.Line[GateGuardLine.Length..];
                    int cap = EffectiveGatePlaces(key, gateId) * (HoursOf(key, places.Line) == Hours.TwoShifts ? 2 : 1);
                    var cur = _gateGuards.Where(g => g.Value.Town == key && g.Value.Gate == gateId).Select(g => g.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var gr)) lost.Add(gr.Name);
                        Release(world, town, cur[i]);
                    }
                }
                else if (places.Line.StartsWith(PatrolGuardLine, StringComparison.Ordinal))
                {
                    int cap = EffectivePatrolGuardPlaces(key);
                    var cur = _patrolGuards.Where(g => g.Value == key).Select(g => g.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var gr)) lost.Add(gr.Name);
                        Release(world, town, cur[i]);
                    }
                }
                else if (places.Line.StartsWith(TraderLine, StringComparison.Ordinal))
                {
                    int cap = EffectiveTraderPlaces(key);
                    var cur = _traders.Where(t => t.Value == key).Select(t => t.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var tr)) lost.Add(tr.Name);
                        StopTrader(world, cur[i]);
                    }
                }
                else if (places.Line.StartsWith(CaravanGuardLine, StringComparison.Ordinal))
                {
                    int cap = EffectiveCaravanGuardPlaces(key);
                    var cur = _caravanGuards.Where(g => g.Value == key).Select(g => g.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var gr)) lost.Add(gr.Name);
                        StopCaravanGuard(world, cur[i]);
                    }
                }
                else if (places.Line.StartsWith(PatrolLeaderLine, StringComparison.Ordinal))
                {
                    int cap = EffectivePatrolLeaderPlaces(key);
                    var cur = _patrolLeaders.Where(p => p.Value == key).Select(p => p.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var pr)) lost.Add(pr.Name);
                        StopPatrolLeader(world, cur[i]);
                    }
                }
                else if (places.Line.StartsWith(RoadGuardLine, StringComparison.Ordinal))
                {
                    int cap = EffectiveRoadGuardPlaces(key);
                    var cur = _roadGuards.Where(g => g.Value == key).Select(g => g.Key).ToList();
                    rePlaced = cur.Count;
                    for (int i = cur.Count - 1; i >= cap; i--)
                    {
                        if (_residents.TryGetValue(cur[i], out var gr)) lost.Add(gr.Name);
                        StopRoadGuard(world, cur[i]);
                    }
                }
                else
                {
                    // Re-place the line's workers in the order they hold it, so those past the new number are the ones who lose the post.
                    var placed = _holders.Where(h => h.Value.Town == key && LineOf(world, h.Value) == places.Line)
                        .Select(h => (Id: h.Key, JobKey: JobUniformKeyOf(world, h.Key))).ToList();
                    rePlaced = placed.Count;
                    foreach (var (w, _) in placed) _holders.Remove(w);
                    foreach (var (w, wKey) in placed)
                    {
                        if (AddToLine(world, town, key, places.Line, w, tell: false, skipWageCheck: true)) continue;
                        lost.Add(_residents[w].Name);
                        DropGiven(world, w);
                        HandInCurrentJobUniform(world, w, wKey);
                        TownOf(key).Tell(world.GameHours, $"{_residents[w].Name} has no post now: the work takes fewer people");
                    }
                }
                string work = LineDisplayLabel(world, town.Number, places.Line);
                bool totalHeadcount = places.Line.StartsWith(CaravanGuardLine, StringComparison.Ordinal)
                    || places.Line.StartsWith(RoadGuardLine, StringComparison.Ordinal)
                    || places.Line.StartsWith(PatrolLeaderLine, StringComparison.Ordinal)
                    || places.Line.StartsWith(TraderLine, StringComparison.Ordinal);
                TownOf(key).Tell(world.GameHours, places.Places switch
                {
                    < 0 => $"The {work} work takes as many as it has places for again",
                    0 => $"The {work} work is closed: nobody is sent to it",
                    1 => totalHeadcount ? $"The {work} work takes at most 1 person" : $"The {work} work takes at most 1 person a shift",
                    _ => totalHeadcount ? $"The {work} work takes at most {places.Places} people" : $"The {work} work takes at most {places.Places} people a shift",
                });
                Log($"{town.Name}: line {places.Line} places {(places.Places < 0 ? "all" : places.Places.ToString())}; {rePlaced} worker(s) placed again, {lost.Count} lost the post{(lost.Count > 0 ? ": " + string.Join(", ", lost) : "")}");
                _dirty = true;
                return true;
            }
            case SetLineHidden hidden:
            {
                if (string.IsNullOrEmpty(hidden.Line)) return true;
                var hstate = TownOf(key);
                bool changed = hidden.Hidden ? hstate.HiddenLines.Add(hidden.Line) : hstate.HiddenLines.Remove(hidden.Line);
                if (!changed) return true;
                string hlabel = LineDisplayLabel(world, town.Number, hidden.Line);
                hstate.Tell(world.GameHours, hidden.Hidden ? $"Hid job line: {hlabel}" : $"Restored job line: {hlabel}");
                Log($"{town.Name}: line {hidden.Line} {(hidden.Hidden ? "hidden" : "restored")}");
                _dirty = true;
                return true;
            }
            case PutIdleToWork:
                AssignIdleWorkersBySkill(world, town, TownOf(key));
                return true;
        }
        return true;
    }

    float ScoreResidentForWorkLine(World world, PlayerTown town, string key, string line, ulong residentId)
    {
        var table = world.Characters;
        var c = world.LastingIds.Find(new LastingId(residentId));
        var stats = !c.IsNone && table.TryResolveNext(c, out int slot) ? table.Cold(slot)?.Stats : null;
        if (stats is null) return 0f;

        if (line.StartsWith(RunnerLine, StringComparison.Ordinal))
            return stats.Athletics + 0.25f * stats.Strength;
        if (line.StartsWith(JailorLine, StringComparison.Ordinal))
            return stats[StatsEnumerated.MeleeAttack] + 0.5f * stats.Toughness + 0.25f * stats.Strength;
        if (line.StartsWith(HandlerLine, StringComparison.Ordinal))
            return stats[StatsEnumerated.Medic] + stats[StatsEnumerated.Robotics] + 0.5f * stats[StatsEnumerated.MeleeAttack];
        if (line.StartsWith(CustomJobLine, StringComparison.Ordinal))
        {
            string jobId = line[CustomJobLine.Length..];
            if (!_customJobs.TryGetValue(jobId, out var def) || def.Duties.Count == 0) return 0f;
            float best = 0f;
            foreach (var d in def.Duties)
            {
                float s = d.Kind switch
                {
                    CustomDutyKind.ManTurret => stats[StatsEnumerated.Turrets] + 0.15f * stats[StatsEnumerated.Perception],
                    CustomDutyKind.TownFarming => stats[StatsEnumerated.Farming],
                    CustomDutyKind.TownMining => stats[StatsEnumerated.Labouring],
                    CustomDutyKind.TownResearch => stats[StatsEnumerated.Science],
                    CustomDutyKind.FirstAid => stats[StatsEnumerated.Medic],
                    CustomDutyKind.Robotics => stats[StatsEnumerated.Robotics],
                    CustomDutyKind.Engineer => stats[StatsEnumerated.Engineering],
                    CustomDutyKind.OperateMachine when !string.IsNullOrEmpty(d.Site) && world.Machines.Find(d.Site) is { } dm && dm.Data.Stat != 0
                        => stats[(StatsEnumerated)dm.Data.Stat],
                    CustomDutyKind.DeliverMeals or CustomDutyKind.TidyItems => stats.Athletics + 0.25f * stats.Strength,
                    CustomDutyKind.Incinerate => stats[StatsEnumerated.Labouring] + 0.2f * stats.Athletics,
                    CustomDutyKind.Jailor => stats[StatsEnumerated.MeleeAttack] + 0.5f * stats.Toughness,
                    CustomDutyKind.BeastHandler => stats[StatsEnumerated.Medic] + stats[StatsEnumerated.Robotics],
                    CustomDutyKind.TownPatrol or CustomDutyKind.GuardGate => stats[StatsEnumerated.MeleeAttack] + 0.5f * stats[StatsEnumerated.MeleeDefence],
                    _ => 0f,
                };
                if (s > best) best = s;
            }
            return best;
        }

        foreach (var post in PostsOf(world, town.Number))
        {
            if (LineOf(post) != line) continue;
            if (post.Kind == PostKind.Turret)
                return stats[StatsEnumerated.Turrets] + 0.15f * stats[StatsEnumerated.Perception];
            if (post.Kind == PostKind.Counter)
                return 0.5f * stats[StatsEnumerated.Perception] + 0.1f * stats.Athletics;
            if (post.Kind == PostKind.Furnace)
                return stats[StatsEnumerated.Labouring] + 0.2f * stats.Athletics;
            if (post.Kind == PostKind.Machine && world.Machines.Find(post.Site.Id) is { } m)
            {
                if (m.Data.Stat != 0) return stats[(StatsEnumerated)m.Data.Stat];
                return stats[StatsEnumerated.Labouring];
            }
            return 0f;
        }
        return 0f;
    }

    List<string> OpenAutoStaffRoleLines(World world, PlayerTown town, TownState state)
    {
        var result = new List<string>(3);
        string key = state.Key;

        // 1. Baseline Jailor (1 slot when unclosed, cages exist, and town currently has a caged prisoner or tracked town slave; player outposts only).
        if (!IsCityProperty(town)
            && EffectiveJailorPlaces(world, town.Number, key) >= 1
            && !_jailors.Values.Contains(key)
            && !_customJobHolders.Any(p => _residents.TryGetValue(p.Key, out var jr) && jr.Town == key && HasCustomDuty(p.Key, CustomDutyKind.Jailor))
            && TownCageCount(world, town.Number) > 0)
        {
            bool hasPrisonerOrSlave = _slaves.Values.Any(s => s.Town == key);
            if (!hasPrisonerOrSlave)
            {
                var table = world.Characters;
                foreach (var cage in TownCages(world, town.Number, town.Owner))
                    if (!cage.Occupant.IsNone && table.TryResolveNext(cage.Occupant, out int os) && table.Cold(os) is { Medical.Dead: false })
                    { hasPrisonerOrSlave = true; break; }
            }
            if (hasPrisonerOrSlave && !state.HiddenLines.Contains(JailorLine + key)) result.Add(JailorLine + key);
        }

        // 2. Baseline Beast Handler (1 slot when unclosed and actual settled animals exist, never AnimalCap > 0 alone).
        if (EffectiveHandlerPlaces(state) >= 1
            && AnimalsOf(key) > 0
            && !state.HiddenLines.Contains(HandlerLine + key)
            && !_handlers.Values.Contains(key)
            && !_customJobHolders.Any(p => _residents.TryGetValue(p.Key, out var hr) && hr.Town == key && HasCustomDuty(p.Key, CustomDutyKind.BeastHandler)))
        {
            result.Add(HandlerLine + key);
        }

        // 3. Baseline Porter (1 slot when unclosed, >= 2 residents, and at least one other worker/guard or food in Town Stock).
        if (EffectiveRunnerPlaces(key) >= 1
            && !state.HiddenLines.Contains(RunnerLine + key)
            && !_runners.Values.Contains(key)
            && !_customJobHolders.Any(p => _residents.TryGetValue(p.Key, out var rr) && rr.Town == key && (HasCustomDuty(p.Key, CustomDutyKind.DeliverMeals) || HasCustomDuty(p.Key, CustomDutyKind.TidyItems)))
            && ResidentsOf(key) >= 2)
        {
            bool hasOtherWork = _residents.Any(r => r.Value.Town == key && HasRole(r.Key));
            bool hasFood = hasOtherWork || TownStock(world, town.Number).Any(b => b.Stock.Items.Any(i => i.IsFood && i.Charges > 0f));
            if (hasFood) result.Add(RunnerLine + key);
        }

        return result;
    }

    bool TryAssignAutoLine(World world, PlayerTown town, TownState state, string line, ulong idleId, out string? assignedLabel, out bool wageRefused)
    {
        assignedLabel = null;
        wageRefused = false;
        string key = state.Key;
        if (!_residents.TryGetValue(idleId, out var res) || res.Town != key || HasRole(idleId)) return false;

        if (line.StartsWith(RunnerLine, StringComparison.Ordinal))
        {
            if (_runners.Count(r => r.Value == key) >= EffectiveRunnerPlaces(key) || !EligibleForLine(world, key, line, idleId)) return false;
            if (RefusesJobForLowWage(world, key, idleId, isGuard: false, isMerchant: false, automatic: true, out _)) { wageRefused = true; return false; }
            if (!EnsureOffGuardDuty(world, town, idleId)) return false;
            ClearOtherRoles(world, idleId);
            _runners[idleId] = key;
            state.Tell(world.GameHours, $"{res.Name} is now a town porter");
            Log($"{town.Name}: {res.Name} is a porter (auto)");
            assignedLabel = "Porters";
            _dirty = true;
            return true;
        }
        if (line.StartsWith(JailorLine, StringComparison.Ordinal))
        {
            if (_jailors.Count(j => j.Value == key) >= EffectiveJailorPlaces(world, town.Number, key) || !EligibleForLine(world, key, line, idleId)) return false;
            if (RefusesJobForLowWage(world, key, idleId, isGuard: false, isMerchant: false, automatic: true, out _)) { wageRefused = true; return false; }
            if (!EnsureOffGuardDuty(world, town, idleId)) return false;
            ClearOtherRoles(world, idleId);
            _jailors[idleId] = key;
            state.Tell(world.GameHours, $"{res.Name} is now a town jailor");
            Log($"{town.Name}: {res.Name} is a jailor (auto)");
            assignedLabel = "Jailors";
            _dirty = true;
            return true;
        }
        if (line.StartsWith(HandlerLine, StringComparison.Ordinal))
        {
            if (_handlers.Count(h => h.Value == key) >= EffectiveHandlerPlaces(state) || !EligibleForLine(world, key, line, idleId)) return false;
            if (RefusesJobForLowWage(world, key, idleId, isGuard: false, isMerchant: false, automatic: true, out _)) { wageRefused = true; return false; }
            if (!EnsureOffGuardDuty(world, town, idleId)) return false;
            ClearOtherRoles(world, idleId);
            _handlers[idleId] = key;
            var hc = world.LastingIds.Find(new LastingId(idleId));
            if (!hc.IsNone && world.Characters.TryResolveNext(hc, out int hs) && world.Characters.Cold(hs) is { } hcold)
            {
                hcold.Orders |= CharacterOrders.Jobs;
                if (!hcold.Jobs.Any(j => j.Type == (TaskType)BeastHandlerRow))
                    hcold.Jobs.Add(new PermaJob((TaskType)BeastHandlerRow, ""));
            }
            state.Tell(world.GameHours, $"{res.Name} is now a beast handler");
            Log($"{town.Name}: {res.Name} is a beast handler (auto)");
            assignedLabel = "Beast handlers";
            _dirty = true;
            return true;
        }
        if (line.StartsWith(CustomJobLine, StringComparison.Ordinal))
        {
            string jobId = line[CustomJobLine.Length..];
            if (!_customJobs.TryGetValue(jobId, out var def) || def.Town != key || !def.StewardFills || def.Duties.Count == 0) return false;
            if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) return false;
            if (!EligibleForLine(world, key, line, idleId)) return false;
            if (RefusesJobForLowWage(world, key, idleId, def.EffectiveGuardClass, isMerchant: false, automatic: true, out _)) { wageRefused = true; return false; }
            if (!AssignToCustomJob(world, town, def, idleId, automatic: true)) return false;
            assignedLabel = def.Name;
            return true;
        }

        if (AddToLine(world, town, key, line, idleId, out wageRefused, automatic: true))
        {
            assignedLabel = line;
            return true;
        }
        return false;
    }

    bool LineHasOpenSlotFor(World world, PlayerTown town, TownState state, string line, ulong idleId, out bool wageRefused)
    {
        wageRefused = false;
        string key = state.Key;
        if (state.HiddenLines.Contains(line)) return false;
        if (!EligibleForLine(world, key, line, idleId)) return false;
        if (line.StartsWith(RunnerLine, StringComparison.Ordinal))
        {
            if (_runners.Count(r => r.Value == key) >= EffectiveRunnerPlaces(key)) return false;
            if (RefusesJobForLowWage(world, key, idleId, isGuard: false, isMerchant: false, automatic: true, out _)) { wageRefused = true; return false; }
            return true;
        }
        if (line.StartsWith(JailorLine, StringComparison.Ordinal))
        {
            if (_jailors.Count(j => j.Value == key) >= EffectiveJailorPlaces(world, town.Number, key)) return false;
            if (RefusesJobForLowWage(world, key, idleId, isGuard: false, isMerchant: false, automatic: true, out _)) { wageRefused = true; return false; }
            return true;
        }
        if (line.StartsWith(HandlerLine, StringComparison.Ordinal))
        {
            if (_handlers.Count(h => h.Value == key) >= EffectiveHandlerPlaces(state)) return false;
            if (RefusesJobForLowWage(world, key, idleId, isGuard: false, isMerchant: false, automatic: true, out _)) { wageRefused = true; return false; }
            return true;
        }
        if (line.StartsWith(CustomJobLine, StringComparison.Ordinal))
        {
            string jobId = line[CustomJobLine.Length..];
            if (!_customJobs.TryGetValue(jobId, out var def) || def.Town != key || !def.StewardFills || def.Duties.Count == 0) return false;
            if (def.Capacity > 0 && CustomJobHolderCount(def.Id) >= def.Capacity) return false;
            if (RefusesJobForLowWage(world, key, idleId, def.EffectiveGuardClass, isMerchant: false, automatic: true, out _)) { wageRefused = true; return false; }
            return true;
        }
        if (PlacesLimit(key, line) == 0) return false;
        foreach (var post in PostsOf(world, town.Number))
        {
            if (LineOf(post) != line) continue;
            if (RefusesJobForLowWage(world, key, idleId, isGuard: false, isMerchant: post.Kind == PostKind.Counter, automatic: true, out _, customKind: post.CustomKind))
            {
                wageRefused = true;
                return false;
            }
            var fallback = FiefdomApi.FindJobKind(post.CustomKind)?.DefaultHours ?? Hours.DayAndNight;
            if (FreeShift(world, key, post, HoursOf(key, line, fallback), idleId) is not null) return true;
        }
        return false;
    }

    bool IsNaturalFoliageLine(World world, int townNumber, string line)
    {
        bool sawAny = false;
        foreach (var post in PostsOf(world, townNumber))
        {
            if (LineOf(post) != line) continue;
            sawAny = true;
            if (!ProductionSystem.IsNatural(post.Site.Id) && !IsFoliageResourceRecord(post.Site.Record))
                return false;
        }
        return sawAny;
    }

    string? BestOpenWorkFor(World world, PlayerTown town, TownState state, ulong idleId)
    {
        var roleLines = OpenAutoStaffRoleLines(world, town, state);
        string? bestLine = null;
        int bestTier = -1;
        float bestScore = float.MinValue;

        void Consider(string line, int tier)
        {
            if (!LineHasOpenSlotFor(world, town, state, line, idleId, out _)) return;
            float score = ScoreResidentForWorkLine(world, town, state.Key, line, idleId);
            if (bestLine is null
                || tier > bestTier
                || (tier == bestTier && (score > bestScore + 0.01f
                    || (MathF.Abs(score - bestScore) <= 0.01f && StringComparer.Ordinal.Compare(line, bestLine) < 0))))
            {
                bestLine = line;
                bestTier = tier;
                bestScore = score;
            }
        }

        foreach (string rl in roleLines) Consider(rl, tier: 2);
        var postLines = new HashSet<string>(StringComparer.Ordinal);
        foreach (var post in PostsOf(world, town.Number))
        {
            string pl = LineOf(post);
            if (postLines.Add(pl)) Consider(pl, tier: IsNaturalFoliageLine(world, town.Number, pl) ? 0 : 1);
        }
        foreach (var def in _customJobs.Values)
            if (def.Town == state.Key && def.StewardFills && def.Duties.Count > 0)
                Consider(CustomJobLine + def.Id, tier: 1);

        return bestLine;
    }

    void AssignIdleWorkersBySkill(World world, PlayerTown town, TownState state)
    {
        string key = state.Key;
        var idles = IdleResidents(world, key).ToList();
        if (idles.Count == 0) return;

        var wageRefusedSet = new HashSet<ulong>();
        var remaining = new HashSet<ulong>(idles);
        while (remaining.Count > 0)
        {
            var roleLines = OpenAutoStaffRoleLines(world, town, state);
            var candidateLines = new List<(string Line, int Tier)>(roleLines.Count + 16);
            foreach (string rl in roleLines) candidateLines.Add((rl, 2));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var post in PostsOf(world, town.Number))
            {
                string pl = LineOf(post);
                if (seen.Add(pl)) candidateLines.Add((pl, IsNaturalFoliageLine(world, town.Number, pl) ? 0 : 1));
            }
            foreach (var def in _customJobs.Values)
                if (def.Town == key && def.StewardFills && def.Duties.Count > 0)
                    candidateLines.Add((CustomJobLine + def.Id, 1));
            if (candidateLines.Count == 0) break;

            ulong bestId = 0;
            string? bestLine = null;
            int bestTier = -1;
            float bestScore = float.MinValue;
            foreach (var (line, tier) in candidateLines)
            {
                foreach (ulong rid in remaining)
                {
                    if (!LineHasOpenSlotFor(world, town, state, line, rid, out bool refu))
                    {
                        if (refu) wageRefusedSet.Add(rid);
                        continue;
                    }
                    float score = ScoreResidentForWorkLine(world, town, key, line, rid);
                    if (bestLine is null
                        || tier > bestTier
                        || (tier == bestTier && (score > bestScore + 0.01f
                            || (MathF.Abs(score - bestScore) <= 0.01f && (StringComparer.Ordinal.Compare(line, bestLine) < 0
                                || (line == bestLine && rid < bestId))))))
                    {
                        bestId = rid;
                        bestLine = line;
                        bestTier = tier;
                        bestScore = score;
                    }
                }
            }
            if (bestLine is null || bestId == 0) break;
            if (!TryAssignAutoLine(world, town, state, bestLine, bestId, out _, out bool refused))
            {
                if (refused) wageRefusedSet.Add(bestId);
                remaining.Remove(bestId);
                continue;
            }
            wageRefusedSet.Remove(bestId);
            remaining.Remove(bestId);
        }

        int wageRefusals = wageRefusedSet.Count;
        if (wageRefusals > 0)
            state.Tell(world.GameHours, wageRefusals == 1, $"1 idle resident refused work over low wages", $"{wageRefusals} idle residents refused work over low wages");
    }

    /// <summary>
    /// Each town's posts as last read (<see cref="PostsOf"/>), and the tick they were read on.
    /// </summary>
    readonly Dictionary<int, List<WorkPost>> _posts = [];

    /// <summary>
    /// The tick and building revision <see cref="_posts"/> was read at; read again when either moves.
    /// </summary>
    (long Tick, long Revision) _postsAt = (-1, -1);

    /// <summary>
    /// Building records whose auto-queued haul/fill machine jobs turned into another mod's offered job (such as a check-in desk hijacking hauler
    /// jobs) so Fiefdom stops queueing automatic haul/fill jobs on them.
    /// </summary>
    readonly SortedSet<string> _hijackedHaulRecords = new(StringComparer.Ordinal);

    /// <summary>
    /// Sites onto which Fiefdom itself auto-queued hauling or filling jobs this session (so removing a leftover legitimate mod job offer on a
    /// building Fiefdom never auto-hauled never blacklists that building record).
    /// </summary>
    readonly HashSet<string> _autoHauledSites = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether Fiefdom should queue automatic hauling or machine-filling jobs onto <paramref name="data"/> / <paramref name="record"/>.
    /// Skips dummy building-typed storage containers and records detected hijacking haul jobs into unrelated mod offers.
    /// </summary>
    internal static bool CanQueueAutoHaulOnData(MachineData data, string record, IReadOnlySet<string>? hijacked)
    {
        if (data.IsStorage && data.ItemTypeLimit == FcsRecordType.Building) return false;
        return hijacked is null || !hijacked.Contains(record);
    }

    internal bool CanQueueAutoHaulOn(Machine m, BuildSite site) =>
        CanQueueAutoHaulOnData(m.Data, site.Record, _hijackedHaulRecords);

    /// <summary>
    /// Whether a machine takes a manual operator post. Automatic, unattended, and furnace machines never take a worker to stand beside them.
    /// </summary>
    internal static bool IsAssignableWorkMachine(MachineData data) =>
        data.Operable && !data.IsAutomatic && !data.Unattended && !data.IsFurnace;

    /// <summary>
    /// The complete posts of the player's in town <paramref name="town"/>, in the machine table's order: every machine people work and every gun
    /// turret, read from the furniture's own data, so furniture other mods add makes posts too; then each job another mod offers to people on a
    /// building of the town, one post per building and job. Another mod's job covers no other building: the game keeps one job of a mod's type per
    /// character, so a second building would move the job, not add one (docs/modding.md "Mod jobs").
    /// </summary>
    IEnumerable<WorkPost> WorkPosts(World world, int town)
    {
        var townObj = FindTownByNumber(world, town);
        bool isCity = townObj is not null && IsCityProperty(townObj);
        var widx = GetWorldIndex(world);
        var bucket = widx.ForTown(town);
        if (townObj is not null && !isCity)
        {
            foreach (var m in widx.UnboundOperableMachines)
                if (IsAssignableWorkMachine(m.Data) && TryMakeNaturalSite(world, m.Site, townObj, out var natural))
                    yield return new WorkPost(natural, PostKind.Machine, Math.Max(1, m.Data.MaxOperators), Cover: CoverOf(m.Data));
        }
        foreach (var (m, site) in bucket.CompleteMachines)
        {
            if (m.Data.Function == ObjectRanges.TurretFunction) { if (!isCity) yield return new WorkPost(site, PostKind.Turret, 1); }
            else if (m.Data.Function == ShopCounterFunction && m.Storage is not null) yield return new WorkPost(site, PostKind.Counter, 1);
            else if (m.Data.IsFurnace) yield return new WorkPost(site, PostKind.Furnace, 1);
            else if (IsAssignableWorkMachine(m.Data)) yield return new WorkPost(site, PostKind.Machine, Math.Max(1, m.Data.MaxOperators), Cover: CoverOf(m.Data));
        }

        if (isCity && EnsureCityPropertyRuntime(world).PublicMachinesByTown.TryGetValue(town, out var pubSites))
        {
            foreach (var pubSite in pubSites)
                if (world.Machines.Find(pubSite.Id) is { } pm && IsAssignableWorkMachine(pm.Data))
                    yield return new WorkPost(pubSite, PostKind.Machine, Math.Max(1, pm.Data.MaxOperators), Cover: CoverOf(pm.Data));
        }

        if (_cosmeticPosts.Count > 0)
        {
            foreach (string siteId in _cosmeticPosts)
            {
                if (world.Buildings.Find(siteId) is not { Complete: true, Destroyed: false } site || !IsHumanFaction(world, site.Owner) || TownOf(world, site) != town) continue;
                yield return new WorkPost(site, PostKind.Cosmetic, 1);
            }
        }

        var offers = JobOffers.All();
        var customKinds = FiefdomApi.JobKinds;
        if (offers.Count > 0 || customKinds.Any(k => !k.IsTownWide))
        {
            foreach (var site in bucket.CompleteSites)
            {
                if (offers.Count > 0 && JobOffers.OnAny(site.Record))
                {
                    foreach (var offer in offers)
                        if (offer.Buildings.Contains(site.Record)) yield return new WorkPost(site, PostKind.Offer, 1, offer.Type);
                }
                if (customKinds.Count > 0)
                {
                    int? fn = world.Machines.Find(site.Id)?.Data.Function;
                    foreach (var kind in customKinds)
                    {
                        if (kind.IsTownWide) continue;
                        bool match = (kind.BuildingRecords is { Count: > 0 } recs && recs.Contains(site.Record))
                            || (kind.BuildingFunction is { } wantFn && fn == wantFn);
                        if (match) yield return new WorkPost(site, PostKind.Custom, Math.Max(1, kind.PlacesPerSite), (int)kind.Task, CustomKind: kind.Id);
                    }
                }
            }
        }
    }

    /// <summary>
    /// The town's posts (<see cref="WorkPosts"/>), read once a tick (again if a building changes within it) and shared by every caller. The list
    /// is not to be changed.
    /// </summary>
    List<WorkPost> PostsOf(World world, int town)
    {
        (long, long) at = (world.Tick, world.Buildings.Revision);
        if (_postsAt != at)
        {
            _posts.Clear();
            _postsAt = at;
        }

        if (!_posts.TryGetValue(town, out var posts)) _posts[town] = posts = [.. WorkPosts(world, town)];
        return posts;
    }

    /// <summary>
    /// The post at <paramref name="site"/> in town <paramref name="town"/> giving offered job <paramref name="offer"/> (0 for the furniture's own
    /// job), if it is one.
    /// </summary>
    WorkPost? PostAt(World world, int town, string site, int offer = 0, string? customKind = null)
    {
        foreach (var post in PostsOf(world, town))
            if (post.Site.Id == site && post.Offer == offer && post.CustomKind == customKind) return post;
        return null;
    }

    /// <summary>
    /// A post's name for the interface and news: the furniture's custom or default name, with another mod's job named after it.
    /// </summary>
    static string NameOf(WorkPost post)
    {
        string rawName = EngineHooks.SiteDisplayName(post.Site);
        string siteName = ProductionSystem.IsTownWork(post.Site.Id) ? FiefdomText.T($"{rawName} (public)") : rawName;
        return post.CustomKind is not null && FiefdomApi.FindJobKind(post.CustomKind) is { } kind ? $"{siteName} ({kind.DisplayName})"
            : post.Offer != 0 ? $"{siteName} ({CaptionOf(post.Offer)})" : siteName;
    }

    /// <summary>
    /// The name of a holder's post for the news, or "building" when it is gone.
    /// </summary>
    string NameOfPost(World world, PostHolder holder) =>
        holder.CustomKind is not null && FiefdomApi.FindJobKind(holder.CustomKind) is { } kind
            ? (holder.Site.Length == 0 ? kind.DisplayName : $"{NameOfSite(world, holder.Site)} ({kind.DisplayName})")
        : holder.Offer != 0 ? $"{NameOfSite(world, holder.Site)} ({CaptionOf(holder.Offer)})" : NameOfSite(world, holder.Site);

    /// <summary>
    /// Whether a shift is working at <paramref name="hours"/> (game hours).
    /// </summary>
    public static bool OnShift(Shift shift, double hours)
    {
        double h = hours % 24;
        bool day = h >= DayShiftStarts && h < NightShiftStarts;
        return shift switch { Shift.Day => day, Shift.Night => !day, _ => true };
    }

    /// <summary>
    /// Whether a worker is at their post at <paramref name="hours"/>: their shift's hours, as other mods' decisions adjust them.
    /// <paramref name="healthyAndFed"/> is kept for callers; the decision hooks read the worker's state for themselves.
    /// </summary>
    bool OnShiftFor(World world, ulong lid, Shift shift, double hours, bool healthyAndFed)
    {
        if (FiefdomApi.DecisionHooks.Length == 0) return OnShift(shift, hours);
        string townKey = _residents.TryGetValue(lid, out var r) ? r.Town : "";
        return DecideOnDuty(world, lid, townKey, shift, hours);
    }

    /// <summary>
    /// Whether a holder of <paramref name="shift"/> and one of <paramref name="other"/> work at the same time.
    /// </summary>
    static bool Overlap(Shift shift, Shift other) => shift == Shift.Always || other == Shift.Always || shift == other;

    /// <summary>
    /// How many holders of <paramref name="post"/> work during <paramref name="shift"/>, leaving out <paramref name="except"/>.
    /// </summary>
    int HoldersOn(WorkPost post, Shift shift, ulong except = 0)
    {
        int count = 0;
        foreach (var (id, holder) in _holders)
            if (id != except && post.HeldBy(holder) && Overlap(shift, holder.Shift)) count++;
        return count;
    }

    /// <summary>
    /// The lasting id of a living resident of the player's, or 0.
    /// </summary>
    ulong ResidentLasting(World world, CharacterId character, ulong fallbackId = 0)
    {
        var table = world.Characters;
        if (!character.IsNone && table.TryResolveNext(character, out int slot)
            && table.Cold(slot) is { Medical.Dead: false, LastingId.IsNone: false } cold && IsHumanMember(world, cold))
            return _residents.ContainsKey(cold.LastingId.Value) ? cold.LastingId.Value : 0;
        return fallbackId != 0 && _residents.ContainsKey(fallbackId) ? fallbackId : 0;
    }

    /// <summary>
    /// Applies a post command after checking it against the world; false when it is not one.
    /// </summary>
    bool ApplyPost(World world, SettlerCommand command)
    {
        switch (command)
        {
            case AssignPost assign:
                Assign(world, assign);
                return true;
            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var id and not 0:
                if (IsGuard(id) && FindTown(world, _residents[id].Town) is { } gtown)
                {
                    Release(world, gtown, id);
                    return true;
                }
                if (TownOf(_residents[id].Town).Steward == id)
                {
                    StopSteward(world, id);
                    return true;
                }
                if (_customJobHolders.TryGetValue(id, out var cjid))
                {
                    string cjName = _customJobs.TryGetValue(cjid, out var cjdef) ? cjdef.Name : "custom job";
                    StopCustomJob(world, id);
                    if (_residents.TryGetValue(id, out var cr)) TownOf(cr.Town).Tell(world.GameHours, $"{cr.Name} left {cjName}");
                    return true;
                }
                if (_holders.TryGetValue(id, out var was))
                {
                    var hc = clear.Character.IsNone ? world.LastingIds.Find(new LastingId(id)) : clear.Character;
                    if (!hc.IsNone && world.Characters.TryResolveNext(hc, out int pslot) && world.Characters.Cold(pslot) is { } pcold)
                        HandInJobUniform(world, pcold, was.Town, JobUniformKeyOf(world, id));
                    _holders.Remove(id);
                    var r = _residents[id];
                    TownOf(was.Town).Tell(world.GameHours, $"{r.Name} left the post at the {NameOfPost(world, was)}");
                    DropGiven(world, id);
                    _dirty = true;
                }
                return true;
            case SetShift set:
                ApplySetShift(world, set);
                return true;
            case ClearPost:
                return true;
        }
        return false;
    }

    /// <summary>
    /// Moves a resident's post to <see cref="SetShift.Shift"/> when that shift has an open place; when the target shift on a two-shift post or
    /// line is already full, swaps shifts with a worker on the target shift (preferring the same building/site first, then the same work line).
    /// </summary>
    void ApplySetShift(World world, SetShift set)
    {
        ulong id = ResidentLasting(world, set.Character);
        if (id == 0 || !_holders.TryGetValue(id, out var holder) || holder.Shift == set.Shift) return;
        if (FindTown(world, holder.Town) is not { } stown) return;

        // Town-wide mod-offered custom job (no specific building site).
        if (holder.Site.Length == 0 && holder.CustomKind is { Length: > 0 } customKind)
        {
            if (FiefdomApi.FindJobKind(customKind) is not { IsTownWide: true } kind) return;
            string cline = TownCustomLineKey(customKind, holder.Town);
            int cap = Math.Max(0, kind.TownPlaces!(ResidentsOf(holder.Town)));
            if (PlacesLimit(holder.Town, cline) is { } cl) cap = Math.Min(cap, cl);
            if (cap <= 0) return;

            if (CountTownCustom(holder.Town, customKind, set.Shift, id) < cap)
            {
                _holders[id] = holder with { Shift = set.Shift };
                return;
            }
            if (holder.Shift is Shift.Day or Shift.Night && set.Shift is Shift.Day or Shift.Night
                && HoursOf(holder.Town, cline, kind.DefaultHours) == Hours.TwoShifts)
            {
                foreach (var (otherId, other) in _holders)
                {
                    if (otherId == id || other.Town != holder.Town || other.CustomKind != customKind
                        || other.Site.Length != 0 || other.Shift != set.Shift) continue;
                    _holders[id] = holder with { Shift = set.Shift };
                    _holders[otherId] = other with { Shift = holder.Shift };
                    return;
                }
            }
            return;
        }

        if (PostAt(world, stown.Number, holder.Site, holder.Offer, holder.CustomKind) is not { } post) return;
        string line = LineOf(post);
        int? setLimit = PlacesLimit(holder.Town, line);
        if (setLimit == 0) return;

        if (HasPlace(world, holder.Town, post, setLimit, set.Shift, id))
        {
            _holders[id] = holder with { Shift = set.Shift };
            return;
        }

        if (holder.Shift is Shift.Day or Shift.Night && set.Shift is Shift.Day or Shift.Night
            && HoursOf(holder.Town, line, FiefdomApi.FindJobKind(post.CustomKind)?.DefaultHours ?? Hours.DayAndNight) == Hours.TwoShifts)
        {
            ulong swapWith = 0;
            foreach (var (otherId, other) in _holders)
            {
                if (otherId == id || other.Town != holder.Town || other.Shift != set.Shift) continue;
                if (other.Site == holder.Site && other.Offer == holder.Offer && other.CustomKind == holder.CustomKind)
                {
                    swapWith = otherId;
                    break;
                }
                if (swapWith == 0 && LineOf(world, other) == line) swapWith = otherId;
            }
            if (swapWith != 0)
            {
                var other = _holders[swapWith];
                _holders[id] = holder with { Shift = set.Shift };
                _holders[swapWith] = other with { Shift = holder.Shift };
            }
        }
    }

    /// <summary>
    /// Puts a resident of the town on a post with a place free on the day shift (else the night shift); a resident who held another post leaves
    /// it.
    /// </summary>
    void Assign(World world, AssignPost assign)
    {
        if (FindTownByNumber(world, assign.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        ulong id = ResidentLasting(world, assign.Character);
        if (id == 0 || _residents[id].Town != key || PostAt(world, town.Number, assign.Site, assign.Offer) is not { } post) return;
        if (!EligibleForLine(world, key, LineOf(post), id)) return;
        if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: post.Kind == PostKind.Counter, automatic: false, out string? assignWhy, customKind: post.CustomKind))
        {
            if (assignWhy is not null) PostFactionMessage(world, town.Owner, assignWhy);
            return;
        }

        if (FreeShift(world, key, post, HoursOf(key, LineOf(post)), id) is not { } s) return;
        if (IsGuard(id) && !EnsureOffGuardDuty(world, town, id)) return;

        // A porter, jailor, trader, caravan guard or beast handler leaves that role first (handing in its uniform), so a resident holds one role.
        if (RoleOf(id) is not (TownRole.None or TownRole.Post)) ClearOtherRoles(world, id);
        string? oldJobKey = JobUniformKeyOf(world, id);
        DropGiven(world, id);
        _holders[id] = new PostHolder(key, post.Site.Id, s, post.Offer) { CustomKind = post.CustomKind };
        if (oldJobKey is not null && JobUniformKeyOf(world, id) != oldJobKey) HandInCurrentJobUniform(world, id, oldJobKey);
        TownOf(key).Tell(world.GameHours, $"{_residents[id].Name} took the post at the {NameOf(post)} ({Names.Of(s)})");
        Log($"{town.Name}: {_residents[id].Name} on the {NameOf(post)} ({post.Site.Id}), {Names.Of(s)}");
    }

    /// <summary>
    /// For testing: plans the furniture in every home of the town.
    /// </summary>
    void PlanInHomes(World world, PlayerTown town, PlanFurniture plan)
    {
        if (_construction is null) return;
        string raw = (plan.Record ?? "").Trim();
        if (raw.Length == 0) return;
        var rec = _data.Db.Find(raw);
        if (rec is null)
        {
            string want = raw.Replace('_', ' ').Trim();
            if (want.Length > 0)
            {
                rec = _data.Db.OfType(FcsRecordType.Building).FirstOrDefault(r =>
                    string.Equals(r.BaseName, want, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.Name, want, StringComparison.OrdinalIgnoreCase));
            }
        }
        if (rec is null) return;
        var plans = Homes(world, town).Select(h => Plans.Make(rec.StringId, h.Site.Position + plan.Offset, Quaternion.Identity, 0, h.Site.Id)).ToList();
        SendConstructionForTown(world, town, new PlaceBuildings(plans) { Tick = world.Tick });
        Log($"{town.Name}: planned {plans.Count} {rec.StringId} in its homes at offset {plan.Offset} (testing)");
    }

    /// <summary>
    /// For testing: fills the town's first town-stock box with an item.
    /// </summary>
    void FillStock(World world, PlayerTown town, FillTownStock fill)
    {
        foreach (var (site, stock) in TownStock(world, town.Number))
        {
            int added = 0;
            for (int i = 0; i < fill.Count; i++)
                if (_data.Items.Create(fill.Record, 1) is { } item && stock.HasRoomIn("main", item) && stock.Add(item)) added++;
            world.Machines.Touch();
            Log($"{town.Name}: put {added} of {fill.Record} in town stock {site.Name} ({site.Id}) (testing)");
            return;
        }
        Log($"{town.Name}: no town-stock box to fill (testing)");
    }

    /// <summary>
    /// For testing: puts the goods into the stock of every active merchant shop in the town.
    /// </summary>
    void FillShops(World world, PlayerTown town, FillTownShops fill)
    {
        int shops = 0;
        foreach (var (site, _, stock) in ActiveMerchantShops(world, town).ToList())
        {
            int added = 0;
            for (int i = 0; i < fill.Count; i++)
                if (_data.Items.Create(fill.Record, 1) is { } item && stock.Add(item)) added++;
            shops++;
            Log($"{town.Name}: put {added} of {fill.Record} in the shop at {site.Name} ({site.Id}) (testing)");
        }
        if (shops == 0) Log($"{town.Name}: no active merchant shop to fill (testing)");
    }

    /// <summary>
    /// For testing: every active merchant shop of the town sells <see cref="RestockTownShops.Sells"/> (when not None; a change wipes the stock as
    /// the player's own change does) and its next trickle of outside goods is due now.
    /// </summary>
    void RestockShops(World world, PlayerTown town, RestockTownShops restock)
    {
        int shops = 0;
        foreach (var (site, _, _) in ActiveMerchantShops(world, town).ToList())
        {
            if (restock.Sells != Goods.None) Apply(world, new SetSells(site.Id, restock.Sells) { Tick = world.Tick });
            ShopOf(site.Id).NextTrickle = world.GameHours;
            shops++;
            Log($"{town.Name}: the shop at {site.Name} ({site.Id}) sells {SellsAt(site.Id)} and restocks now (testing)");
        }
        if (shops == 0) Log($"{town.Name}: no active merchant shop to restock (testing)");
        _dirty = true;
    }

    /// <summary>
    /// For testing: every resident of the town with no post takes the first post with a place free.
    /// </summary>
    void TakeOpenPosts(World world, PlayerTown town, TownState state)
    {
        var posts = PostsOf(world, town.Number);
        int idle = 0;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key || HasRole(id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone) continue;
            idle++;
            foreach (var post in posts)
            {
                string pl = LineOf(post);
                if (state.HiddenLines.Contains(pl) || !EligibleForLine(world, state.Key, pl, id)) continue;
                if (HoldersOn(post, Shift.Day) >= post.Places && HoldersOn(post, Shift.Night) >= post.Places) continue;
                Assign(world, new AssignPost(town.Number, c, post.Site.Id, post.Offer) { Tick = world.Tick });
                break;
            }
        }
        Log($"{town.Name}: {posts.Count} post(s) ({string.Join(", ", posts.Select(p => $"{p.Site.Name} x{p.Places}"))}), {idle} resident(s) had none (testing)");
    }

    /// <summary>
    /// Keeps the game's job list in step with the posts: a holder on shift has the post's job, one off shift (or whose town is no longer a town)
    /// does not, so off shift the town's own day (home, meals, bed) runs. A holder who is no longer a resident, or whose post is gone, loses it.
    /// Runs with the settler step, once a game second.
    /// </summary>
    void StepPosts(World world)
    {
        if (_production is null) return;
        RefreshTownWideJobs();
        if (_adoptJobs) AdoptJobs(world);

        var live = new Dictionary<string, PlayerTown>(StringComparer.Ordinal);
        foreach (var (town, state) in LiveTowns(world)) live[state.Key] = town;

        foreach (var (id, holder) in _holders.ToList()) StepHolder(world, id, holder, live);
        DropLeftovers(world);
        PayShares(world);
    }

    /// <summary>
    /// One holder's step: loses the post when no longer a resident or the post is gone, leaves it to eat when hungry, and otherwise keeps the jobs
    /// the post wants at this hour.
    /// </summary>
    void StepHolder(World world, ulong id, PostHolder holder, Dictionary<string, PlayerTown> live)
    {
        var table = world.Characters;
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone)
        {
            if (_residents.TryGetValue(id, out var unloaded) && unloaded.Town == holder.Town
                && world.LastingIds.KeptIds().Contains(new LastingId(id)))
                return;
            LosePost(world, id, holder, null, live.GetValueOrDefault(holder.Town));
            return;
        }
        int slot = -1;
        var cold = table.TryResolveNext(c, out slot) ? table.Cold(slot) : null;
        bool resident = _residents.TryGetValue(id, out var r) && r.Town == holder.Town && cold is { Medical.Dead: false } && IsHumanMember(world, cold);
        var town = live.GetValueOrDefault(holder.Town);
        if (!resident || town is null)
        {
            LosePost(world, id, holder, resident ? r : null, town);
            return;
        }
        if (IsResidentAwayCaptured(world, id, holder.Town))
        {
            _wanted.Clear();
            KeepJobs(world, id, c, cold!);
            return;
        }

        // Town-wide custom job (no furniture site): keep the registered TaskType on shift and drop it off shift.
        if (holder.Site.Length == 0 && holder.CustomKind is not null)
        {
            if (FiefdomApi.FindJobKind(holder.CustomKind) is not { IsTownWide: true } kind)
            {
                LosePost(world, id, holder, r, town);
                return;
            }
            double cnow = world.GameHours;
            var cpay = PayOf(id);
            bool chungry = TooHungry(cold!, cpay, r!.Name);
            bool con = OnShiftFor(world, id, holder.Shift, cnow, !chungry) && !chungry && !StoppedUnpaid(id, cpay.Unpaid);
            var cjob = new GivenJob(PermaJobs.JobOf(kind.Task) ?? kind.Task, "");
            bool chad = Has(world, cold!, cjob);
            if (con && chad) cpay.Worked |= ShiftWorkedBit(holder.Shift, cnow);
            _wanted.Clear();
            if (con) _wanted.Add((cjob, kind.Task));
            KeepJobs(world, id, c, cold!);
            bool chas = Has(world, cold!, cjob);
            if (con && !_npcMealWalks.ContainsKey(id) && ((!chad && chas) || (!InCivilianBedHours(world) && cold!.OrderQueue.Front is { Row: TaskType.UseBed })))
                WakeForDuty(world, c, slot, cold!, id);
            return;
        }

        if (PostAt(world, town.Number, holder.Site, holder.Offer, holder.CustomKind) is not { } post)
        {
            // Keep public town-machine assignments intact while the host NPC city is unloaded or still registering.
            if (IsCityProperty(town) && ProductionSystem.IsTownWork(holder.Site) && TownOf(holder.Town).PublicTownJobs
                && IsCityPropertyHostUnregistered(world, holder.Town))
                return;
            LosePost(world, id, holder, resident ? r : null, town);
            return;
        }

        double now = world.GameHours;
        var pay = PayOf(id);
        bool hungry = TooHungry(cold!, pay, r!.Name);
        bool on = OnShiftFor(world, id, holder.Shift, now, !hungry) && !hungry && !StoppedUnpaid(id, pay.Unpaid);
        var own = new GivenJob(post.Job, holder.Site);
        bool had = Has(world, cold!, own);
        if (on && had) pay.Worked |= ShiftWorkedBit(holder.Shift, now);

        WantedJobs(world, town.Number, post, on, id);
        OrderMachineFillsBeforeStorage(world);
        KeepJobs(world, id, c, cold!);
        bool has = Has(world, cold!, own);
        if (on && !_npcMealWalks.ContainsKey(id) && ((!had && has) || (!InCivilianBedHours(world) && cold!.OrderQueue.Front is { Row: TaskType.UseBed })))
            WakeForDuty(world, c, slot, cold!, id);
        if (on && !had && has) Log($"{r.Name}: on shift at the {NameOf(post)} ({Names.Of(holder.Shift)}), jobs {cold!.Jobs.Count}");
        else if (!on && had) Log($"{r.Name}: off shift ({Names.Of(holder.Shift)}), jobs {cold!.Jobs.Count}");

        if (on && !has && _refused.Add(id)) Log($"{r.Name}: could not take the job at the {NameOf(post)}; jobs {cold!.Jobs.Count}");
        else if (has) _refused.Remove(id);
    }

    /// <summary>
    /// A holder who is no longer a resident of the post's town, or whose post is gone: the post and the jobs it gave go, with a line in the news
    /// when a resident lost it.
    /// </summary>
    void LosePost(World world, ulong id, PostHolder holder, Resident? resident, PlayerTown? town)
    {
        HandInCurrentJobUniform(world, id);
        _holders.Remove(id);
        DropGiven(world, id);
        _dirty = true;
        if (resident is null || town is null) return;

        var lm = holder.Offer == 0 && holder.CustomKind is null
            && world.Buildings.Find(holder.Site) is { Complete: true, Destroyed: false, Ruined: false }
            ? world.Machines.Find(holder.Site)
            : null;
        string reason = lm is not null && lm.Data.Function != ShopCounterFunction && lm.Data.Function != ObjectRanges.TurretFunction && !lm.Data.IsFurnace
            ? (lm.Data.IsAutomatic || lm.Data.Unattended ? "runs automatically" : "is gone")
            : "is gone";
        if (reason == "is gone")
            TownOf(holder.Town).Tell(world.GameHours, $"{resident.Name} has no post now: the {NameOfPost(world, holder)} is gone");
        else
            TownOf(holder.Town).Tell(world.GameHours, $"{resident.Name} stepped off the {NameOfPost(world, holder)} ({reason})");
        Log($"{town.Name}: {resident.Name} lost the post at {holder.Site} ({reason})");
    }

    /// <summary>
    /// Whether a worker is too hungry to work: below <see cref="Hungry"/> they leave the job to eat, so the town's own day gives them a meal, and
    /// go back once at <see cref="Fed"/>.
    /// </summary>
    static bool TooHungry(CharacterCold cold, PayState pay, string name)
    {
        bool hungry = cold.Medical is { } medical && medical.Hunger < (pay.Eating ? Fed : Hungry);
        if (hungry == pay.Eating) return hungry;

        pay.Eating = hungry;
        string why = hungry ? $"hungry ({cold.Medical!.Hunger:0.00}), off to eat" : $"fed ({cold.Medical!.Hunger:0.00}), back to work";
        Log($"{name}: {why}");
        return hungry;
    }

    #region Jobs Fiefdom gives

    /// <summary>
    /// The jobs Fiefdom put on each townsperson's job list, by lasting id, in the order given (saved). Only these are ever taken off again.
    /// </summary>
    readonly SortedDictionary<ulong, List<GivenJob>> _given = [];

    /// <summary>
    /// The jobs one holder should have now, each with the order that gives it (<see cref="WantedJobs"/>), reused for each holder in turn.
    /// </summary>
    readonly List<(GivenJob Job, TaskType Order)> _wanted = [];

    /// <summary>
    /// Holders whose post's job did not go on their list (the game refused it, or they hold another of that mod job's type), so the log says so
    /// once rather than every step (not saved).
    /// </summary>
    readonly HashSet<ulong> _refused = [];

    /// <summary>
    /// Set when a save from before jobs were tracked is read: the next step takes the townspeople's post jobs as Fiefdom's
    /// (<see cref="AdoptJobs"/>).
    /// </summary>
    bool _adoptJobs;

    static byte ShiftWorkedBit(Shift shift, double now) =>
        shift == Shift.Day ? (byte)1
        : shift == Shift.Night ? (byte)2
        : (byte)(OnShift(Shift.Day, now) ? 1 : 2);

    /// <summary>
    /// Fills <see cref="_wanted"/> with the jobs a holder of <paramref name="post"/> should have: none off shift; on shift the post's own job, then
    /// the same kind of work on every other post of the town (<see cref="WorkPost.Cover"/>), as a player's worker with several jobs has them.
    /// Another mod's decision may narrow that to the post alone, or widen it to every open machine in town after the same kind.
    /// </summary>
    void WantedJobs(World world, int town, WorkPost post, bool on, ulong holderId = 0)
    {
        _wanted.Clear();
        if (!on) return;

        _wanted.Add((new GivenJob(post.Job, post.Site.Id), post.Order));
        if (post.Cover is null) return;

        var scope = holderId != 0 && FiefdomApi.DecisionHooks.Length > 0
            ? DecideCover(world, holderId, _residents.TryGetValue(holderId, out var hr) ? hr.Town : "")
            : CoverScope.SameKind;
        if (scope == CoverScope.OwnPostOnly) return;
        bool jack = scope == CoverScope.AnyMachine;
        // A line the player closed is covered by nobody either.
        string? limitKey = _linePlaces.Count > 0 && FindTownByNumber(world, town) is { } coverTown ? KeyOf(coverTown) : null;
        var peers = new List<WorkPost>();
        var jackMachines = jack ? new List<WorkPost>() : null;
        bool ownIsMine = post.Kind == PostKind.Machine && world.Machines.Find(post.Site.Id) is { Data.Function: MachineData.MineFunction or MachineData.NaturalMineFunction };
        foreach (var other in PostsOf(world, town))
        {
            if (other.Site.Id == post.Site.Id || other.Cover is null) continue;
            if (limitKey is not null && PlacesLimit(limitKey, LineOf(other)) == 0) continue;
            if (other.Cover == post.Cover) peers.Add(other);
            else if (jackMachines is not null && other.Kind == PostKind.Machine) jackMachines.Add(other);
        }
        if (peers.Count > 1)
        {
            if (ownIsMine)
            {
                peers.Sort((a, b) =>
                {
                    float ya = world.Machines.Find(a.Site.Id)?.Yield ?? 0f;
                    float yb = world.Machines.Find(b.Site.Id)?.Yield ?? 0f;
                    int cmp = yb.CompareTo(ya);
                    return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Site.Id, b.Site.Id);
                });
            }
            else
            {
                peers.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Site.Id, b.Site.Id));
                int offset = holderId != 0 ? (int)(Rng.Hash(world.Seed, holderId, RollPurpose, 0xC07E5UL) % (ulong)peers.Count) : 0;
                if (offset > 0)
                {
                    var rotated = new List<WorkPost>(peers.Count);
                    for (int i = 0; i < peers.Count; i++) rotated.Add(peers[(offset + i) % peers.Count]);
                    peers = rotated;
                }
            }
        }
        foreach (var other in peers)
            _wanted.Add((new GivenJob(other.Job, other.Site.Id), other.Order));
        if (jackMachines is not null)
        {
            foreach (var other in jackMachines)
                _wanted.Add((new GivenJob(other.Job, other.Site.Id), other.Order));
        }

        // Pair OperateStorage strictly below OperateMachinery for own + peer fillable workstations (fixes AutoHaul drought / non-AutoHaul farms
        // without mid-craft preemption), then append Function-2 TownStock storage containers at the tail for farm/producer/crafting posts.
        if (post.Kind == PostKind.Machine)
        {
            Machine? ownMachine = world.Machines.Find(post.Site.Id);
            if (ownMachine is not null && IsFillableWorkstation(ownMachine) && CanQueueAutoHaulOn(ownMachine, post.Site))
            {
                _autoHauledSites.Add(post.Site.Id);
                AddWantedUnique(new GivenJob(TaskType.OperateStorage, post.Site.Id), TaskType.OperateStorage);
            }
            foreach (var other in peers)
            {
                if (other.Kind != PostKind.Machine) continue;
                if (world.Machines.Find(other.Site.Id) is { } pm && IsFillableWorkstation(pm) && CanQueueAutoHaulOn(pm, other.Site))
                {
                    _autoHauledSites.Add(other.Site.Id);
                    AddWantedUnique(new GivenJob(TaskType.OperateStorage, other.Site.Id), TaskType.OperateStorage);
                }
            }
            if (ownMachine is not null && (ownMachine.Data.Farm is not null || ownMachine.Data.IsCrafting
                || ((ownMachine.Data.IsProductionBuilding || ownMachine.Data.Function == MachineData.NaturalMineFunction) && !ownMachine.Data.IsAutomatic
                    && ownMachine.Data.Function is not (MachineData.ResourceStorageFunction or MachineData.GeneralStorageFunction or MachineData.ItemFurnaceFunction or MachineData.ResearchFunction))))
            {
                var storageSites = new List<string>();
                foreach (var (sm, ssite) in GetWorldIndex(world).ForTown(town).CompleteMachines)
                {
                    if (sm.Closed || !sm.Data.IsStorageBuilding || sm.Storage is null || !CanQueueAutoHaulOn(sm, ssite)) continue;
                    if (!IsTownStock(world, ssite) || IsArmory(ssite)) continue;
                    storageSites.Add(ssite.Id);
                }
                storageSites.Sort(StringComparer.Ordinal);
                foreach (string sid in storageSites)
                {
                    _autoHauledSites.Add(sid);
                    AddWantedUnique(new GivenJob(TaskType.OperateStorage, sid), TaskType.OperateStorage);
                }
            }
        }
    }

    /// <summary>
    /// Brings a townsperson's job list in step with <see cref="_wanted"/>: takes off each job Fiefdom gave that is no longer wanted, and gives each
    /// wanted job the list lacks. A wanted job already on the list that Fiefdom did not give (the player's, another mod's) is left as it is and
    /// is never counted as Fiefdom's. Nor is another mod's job given to someone holding one of its type that Fiefdom did not give: the game
    /// keeps one per type and would move theirs.
    /// </summary>
    void KeepJobs(World world, ulong id, CharacterId c, CharacterCold cold, bool keepOrder = true)
    {
        if (_given.TryGetValue(id, out var given))
            for (int i = given.Count - 1; i >= 0; i--)
            {
                if (IsWanted(given[i])) continue;
                TakeGiven(world, c, cold, given[i]);
                given.RemoveAt(i);
            }

        // Sweep any orphaned vanilla workstation/hauling/turret/bodyguard jobs on a Fiefdom resident not in _wanted
        // (leaving other mods' offered jobs and Fiefdom's custom rows untouched).
        bool isIndependentBase = world.Squads.Find(cold.SquadId) is { Independent: true };
        HashSet<CharacterId>? keptFollowTargets = null;
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
        {
            var j = cold.Jobs[i];
            if (j.Type is TaskType.Bodyguard or TaskType.StayCloseToTarget && isIndependentBase)
            {
                bool wantedBg = false;
                if (!j.Character.IsNone)
                {
                    for (int wi = 0; wi < _wanted.Count; wi++)
                    {
                        var wj = _wanted[wi].Job;
                        if (wj.Type == TaskType.Bodyguard
                            && ulong.TryParse(wj.Site, out ulong wlid) && wlid != 0
                            && world.LastingIds.Find(new LastingId(wlid)) == j.Character)
                        {
                            wantedBg = true;
                            break;
                        }
                    }
                }
                if (wantedBg && j.Type == TaskType.StayCloseToTarget)
                {
                    keptFollowTargets ??= [];
                    if (!keptFollowTargets.Add(j.Character)) wantedBg = false;
                }
                if (!wantedBg)
                {
                    if (cold.Running is { Row: TaskType.Bodyguard or TaskType.StayCloseToTarget } && world.Characters.TryResolveNext(c, out int bgSlot))
                        TaskStart.End(world, bgSlot, TaskEnd.Stopped);
                    cold.FollowOrder = CharacterId.None;
                    SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
                }
                continue;
            }
            if (j.Type is not (TaskType.OperateMachinery or TaskType.OperateAutomaticMachinery
                or TaskType.OperateStorage or TaskType.ManATurretPlayerJob))
                continue;
            if (IsWanted(new GivenJob(j.Type, j.Site ?? ""))) continue;
            SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
        }
        if (!InLentSquad(cold))
        {
            bool rescueWanted = IsWanted(new GivenJob(TaskType.FindAndRescueIfTheresBeds, ""));
            bool isIndependent = world.Squads.Find(cold.SquadId) is { Independent: true };
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            {
                var j = cold.Jobs[i];
                if (isIndependent && JobOffers.Of((int)j.Type) is not null && !IsWanted(new GivenJob(j.Type, j.Site ?? "")))
                {
                    RemoveHijackedOfferJob(world, c, cold, i, j);
                    continue;
                }
                if (!IsDutyJob(j)) continue;
                var duty = new GivenJob(j.Type, "");
                if (IsWanted(duty) || (j.Type == TaskType.FindBedAndPutIn && rescueWanted))
                {
                    if (j.Type != TaskType.FindBedAndPutIn && (given is null || !given.Contains(duty))) (given ??= _given[id] = []).Add(duty);
                    continue;
                }
                given?.Remove(duty);
                if (j.Type == (TaskType)RestRow && cold.Running is { Row: (TaskType)RestRow } && world.Characters.TryResolveNext(c, out int rslot))
                    TaskStart.End(world, rslot, TaskEnd.Stopped);
                SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
            }
        }

        foreach (var (job, order) in _wanted)
        {
            if (Has(world, cold, job) || HoldsOthers(cold, job, given)) continue;
            Give(world, c, cold, job, order);
            if (!Has(world, cold, job)) continue;
            given ??= _given[id] = [];
            if (!given.Contains(job)) given.Add(job);
            if (order == TaskType.OperateAutomaticMachinery)
            {
                var comp = new GivenJob(TaskType.OperateStorage, job.Site);
                if (IsWanted(comp) && Has(world, cold, comp) && !given.Contains(comp)) given.Add(comp);
            }
        }

        if (given is { Count: 0 }) _given.Remove(id);
        if (keepOrder) KeepOrder(world, c, cold, given);
    }

    /// <summary>
    /// Where each of a custom job holder's duty rows belongs in their list (<see cref="RankRow"/>), filled with <see cref="_wanted"/> and empty
    /// for everyone else.
    /// </summary>
    readonly List<(int Row, int Rank)> _rowRanks = [];

    /// <summary>
    /// The rank of each job on the list being ordered (-1 for one <see cref="KeepOrder"/> leaves where it is), reused.
    /// </summary>
    readonly List<int> _ranks = [];

    /// <summary>
    /// The one way Fiefdom keeps a holder's list in the order they should work it: each job Fiefdom gave in <see cref="_wanted"/>'s order, and
    /// each custom duty's row (<see cref="_rowRanks"/>) at its duty's place among them. Jobs out of order move up with the engine's
    /// <see cref="MoveJob"/>, which keeps the running job's index, so nothing is taken off or given again; jobs the player or another mod gave
    /// stay where they are. Free when the list is already in order.
    /// </summary>
    void KeepOrder(World world, CharacterId c, CharacterCold cold, List<GivenJob>? given)
    {
        if (_wanted.Count + _rowRanks.Count < 2) return;
        _ranks.Clear();
        bool sorted = true;
        int top = -1;
        foreach (var j in cold.Jobs)
        {
            int r = RankOf(world, j, given);
            _ranks.Add(r);
            if (r < 0) continue;
            if (r < top) sorted = false;
            else top = r;
        }
        if (sorted) return;

        // An insertion sort over the ranked jobs: each moves up to just before the first ranked job above it that should come after it.
        for (int i = 1; i < _ranks.Count; i++)
        {
            int r = _ranks[i];
            if (r < 0) continue;
            int to = -1;
            for (int p = 0; p < i; p++)
                if (_ranks[p] > r) { to = p; break; }
            if (to < 0) continue;
            SendProductionForChar(world, c, new MoveJob(c, i, to) { Tick = world.Tick });
            _ranks.RemoveAt(i);
            _ranks.Insert(to, r);
        }
    }

    /// <summary>
    /// A job's place for <see cref="KeepOrder"/>: a duty row's rank, or a wanted job Fiefdom gave at its place in <see cref="_wanted"/>; -1 else.
    /// </summary>
    int RankOf(World world, PermaJob j, List<GivenJob>? given)
    {
        foreach (var (row, rank) in _rowRanks)
            if (j.Type == (TaskType)row) return rank;
        if (given is null) return -1;
        for (int w = 0; w < _wanted.Count; w++)
        {
            var wj = _wanted[w].Job;
            if (IsJob(world, j, wj))
                return given.Contains(wj) ? (wj.Type == TaskType.Bodyguard ? w * 64 + 62 : w * 64 + 63) : -1;
            if (j.Type == TaskType.StayCloseToTarget && wj.Type == TaskType.Bodyguard
                && !j.Character.IsNone && ulong.TryParse(wj.Site, out ulong wlid) && wlid != 0
                && world.LastingIds.Find(new LastingId(wlid)) == j.Character)
                return given.Contains(wj) ? w * 64 + 63 : -1;
        }
        return -1;
    }

    /// <summary>
    /// Whether <paramref name="job"/> is among <see cref="_wanted"/>.
    /// </summary>
    bool IsWanted(GivenJob job)
    {
        foreach (var (wanted, _) in _wanted)
            if (wanted == job) return true;
        return false;
    }

    /// <summary>
    /// Whether the list holds a job of another mod's offered type (<paramref name="job"/>'s) on another building, one Fiefdom did not give.
    /// </summary>
    static bool HoldsOthers(CharacterCold cold, GivenJob job, List<GivenJob>? given)
    {
        if (JobOffers.Of((int)job.Type) is null) return false;

        foreach (var j in cold.Jobs)
        {
            if (j.Type != job.Type || j.Site == job.Site) continue;
            if (given is null || !given.Contains(new GivenJob(j.Type, j.Site ?? ""))) return true;
        }
        return false;
    }

    /// <summary>
    /// Takes every job Fiefdom gave a townsperson off their list: on losing or leaving a post, becoming a guard or a food runner.
    /// </summary>
    void DropGiven(World world, ulong id)
    {
        if (!_given.Remove(id, out var given)) return;

        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || world.Characters.Cold(slot) is not { } cold) return;
        foreach (var job in given) TakeGiven(world, c, cold, job);
    }

    /// <summary>
    /// The one way to take one of Fiefdom's own rows (<see cref="RunnerRow"/>, <see cref="JailorRow"/> and the rest) off a character's list: the
    /// task running on the row ends, then each copy goes through the engine's <see cref="RemoveJob"/>, which keeps the running job's index
    /// pointing at its job. Never <c>cold.Jobs.RemoveAt</c> a row directly: the running index would then point at the job after it.
    /// </summary>
    void DropRow(World world, int slot, CharacterCold cold, int row, TaskEnd end = TaskEnd.Stopped)
    {
        if (cold.Running is { } run && run.Row == (TaskType)row) TaskStart.End(world, slot, end);
        var c = CharacterId.None;
        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
        {
            if (cold.Jobs[i].Type != (TaskType)row) continue;
            if (c.IsNone) c = world.Characters.IdOf(slot);
            SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
        }
    }

    /// <summary>
    /// Townspeople holding no post who still have jobs Fiefdom gave (left a post, became a guard or a runner, were evicted): those jobs go.
    /// </summary>
    void DropLeftovers(World world)
    {
        if (_given.Count > 0)
            foreach (ulong id in _given.Keys.Where(k => !_holders.ContainsKey(k) && !_customJobHolders.ContainsKey(k) && !_runners.ContainsKey(k)).ToList()) DropGiven(world, id);

        // Every ten seconds, as they only ever linger, on townspeople without a custom job: duty jobs (given before Fiefdom recorded them) on those
        // holding no post, and on anyone a custom duty's row their own role does not run (left by leaving a custom job before that dropped them).
        if (world.Tick % 300 != 0) return;
        var table = world.Characters;
        foreach (var (id, _) in _residents)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (!_musterActive.ContainsKey(c) && HasRow(cold, MusterRow))
            {
                DropRow(world, slot, cold, MusterRow);
                if (cold.Running is { Row: (TaskType)MusterRow }) TaskStart.End(world, slot, TaskEnd.Stopped);
                Log($"{cold.Name}: took off leftover muster row {MusterRow}");
            }
            if (_customJobHolders.ContainsKey(id) || InLentSquad(cold)) continue;
            foreach (int row in s_dutyRows)
            {
                if (RunsRow(world, id, row) || !HasRow(cold, row)) continue;
                DropRow(world, slot, cold, row);
                Log($"{cold.Name}: took off the leftover job row {row}, which no role of theirs runs");
            }
            if (_holders.ContainsKey(id)) continue;
            bool isIndependent = world.Squads.Find(cold.SquadId) is { Independent: true };
            bool isRoadEscort = _caravanGuards.ContainsKey(id) || _roadGuards.ContainsKey(id) || IsInPrisonerConvoy(id);
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            {
                var j = cold.Jobs[i];
                if (isIndependent && JobOffers.Of((int)j.Type) is not null)
                {
                    RemoveHijackedOfferJob(world, c, cold, i, j);
                    continue;
                }
                if (isIndependent && !isRoadEscort && j.Type is TaskType.Bodyguard or TaskType.StayCloseToTarget)
                {
                    if (cold.Running is { Row: TaskType.Bodyguard or TaskType.StayCloseToTarget })
                        TaskStart.End(world, slot, TaskEnd.Stopped);
                    cold.FollowOrder = CharacterId.None;
                    SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
                    continue;
                }
                if (IsDutyJob(j))
                {
                    if (j.Type == (TaskType)RestRow && cold.Running is { Row: (TaskType)RestRow })
                        TaskStart.End(world, slot, TaskEnd.Stopped);
                    SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
                }
            }
        }
    }

    void RemoveHijackedOfferJob(World world, CharacterId c, CharacterCold cold, int index, PermaJob job)
    {
        if (cold.Running is { } run && run.Row == job.Type && world.Characters.TryResolveNext(c, out int slot))
            TaskStart.End(world, slot, TaskEnd.Stopped);
        SendProductionForChar(world, c, new RemoveJob(c, index) { Tick = world.Tick });
        if (!string.IsNullOrEmpty(job.Site)
            && _autoHauledSites.Contains(job.Site)
            && world.Buildings.Find(job.Site) is { } hsite
            && world.Machines.Find(job.Site) is { } hm
            && (hm.Data.IsStorage || hm.Data.IsHauledAutomatic)
            && _hijackedHaulRecords.Add(hsite.Record))
        {
            Log($"{cold.Name}: cleared unrequested mod job {CaptionOf((int)job.Type)} on {hsite.Name} ({hsite.Record}); skipping automatic haul on this building type");
        }
    }

    /// <summary>
    /// The rows a custom job's duties share with a town role (or custom-only duty rows): porter, jailor, beast handler, steward, gate guard, and butcher.
    /// </summary>
    static readonly int[] s_dutyRows = [RunnerRow, JailorRow, BeastHandlerRow, StewardRow, GateGuardRow, ButcherRow, IncinerateRow];

    /// <summary>
    /// Whether the job list holds one of Fiefdom's rows.
    /// </summary>
    static bool HasRow(CharacterCold cold, int row)
    {
        foreach (var j in cold.Jobs)
            if (j.Type == (TaskType)row) return true;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="id"/>'s own town role (not a custom job) runs <paramref name="row"/>.
    /// </summary>
    bool RunsRow(World world, ulong id, int row) => row switch
    {
        RunnerRow => _runners.ContainsKey(id),
        JailorRow => _jailors.ContainsKey(id),
        BeastHandlerRow => _handlers.ContainsKey(id),
        StewardRow => IsSteward(id),
        GateGuardRow => _gateGuards.ContainsKey(id),
        ButcherRow => _handlers.ContainsKey(id),
        IncinerateRow => _holders.TryGetValue(id, out var ih) && ih.Offer == 0 && ih.CustomKind is null && ih.Site.Length > 0
            && world.Buildings.Find(ih.Site) is { } ihs && FurnaceRecords.Contains(ihs.Record),
        _ => true,
    };

    /// <summary>
    /// Whether <paramref name="cold"/> belongs to a squad another mod lent the town: its jobs are its lender's business.
    /// </summary>
    bool InLentSquad(CharacterCold cold) => _lent.ContainsKey(cold.SquadId);

    /// <summary>
    /// Whether the job list holds <paramref name="job"/>.
    /// </summary>
    static bool Has(World world, CharacterCold cold, GivenJob job)
    {
        foreach (var j in cold.Jobs)
            if (IsJob(world, j, job)) return true;
        return false;
    }

    /// <summary>
    /// The one way to tell whether a job on a character's list is <paramref name="job"/>: the engine stores an untargeted job (Engineer, Medic,
    /// Robotics, Rescue) with no building (null) where Fiefdom's records hold "", and a <see cref="TaskType.Bodyguard"/> job with
    /// <see cref="PermaJob.Character"/> where Fiefdom stores the target's lasting ID in <see cref="GivenJob.Site"/>.
    /// </summary>
    static bool IsJob(World world, PermaJob j, GivenJob job)
    {
        if (j.Type != job.Type) return false;
        if (job.Type == TaskType.Bodyguard)
            return !j.Character.IsNone && ulong.TryParse(job.Site, out ulong targetLid) && targetLid != 0
                && world.LastingIds.Find(new LastingId(targetLid)) == j.Character;
        return (j.Site ?? "") == job.Site;
    }

    /// <summary>
    /// Whether <paramref name="j"/> is an untargeted job only Fiefdom gives a townsperson: a custom job's duty (Engineer, First Aid, Robotics,
    /// Rescue and the bed finder that comes with Rescue) or the job of a town-wide job kind another mod registered. A settler's job list is
    /// cleared when they join a town and townspeople cannot take orders from the player, so such a job on one is Fiefdom's.
    /// </summary>
    bool IsDutyJob(PermaJob j) => string.IsNullOrEmpty(j.Site)
        && (j.Type is TaskType.JobBuilder or TaskType.JobMedic or TaskType.JobRepairRobot or TaskType.FindAndRescueIfTheresBeds
            or TaskType.FindBedAndPutIn or (TaskType)RestRow || _townWideJobs.Contains(j.Type));

    /// <summary>The stored job types of the town-wide job kinds other mods registered, refreshed each posts step when a kind was added.</summary>
    readonly HashSet<TaskType> _townWideJobs = [];
    int _townWideKinds = -1;

    void RefreshTownWideJobs()
    {
        if (FiefdomApi.JobKindCount == _townWideKinds) return;
        var kinds = FiefdomApi.JobKinds;
        _townWideKinds = kinds.Count;
        _townWideJobs.Clear();
        foreach (var kind in kinds)
            if (kind.IsTownWide) _townWideJobs.Add(PermaJobs.JobOf(kind.Task) ?? kind.Task);
    }

    /// <summary>
    /// Gives a job through the game's own command (the merchant's, which is Fiefdom's own, straight onto the list).
    /// </summary>
    void Give(World world, CharacterId c, CharacterCold cold, GivenJob job, TaskType order)
    {
        if (order == (TaskType)MerchantRow) GiveMerchantJob(cold, job.Site);
        else if (order == (TaskType)IncinerateRow)
        {
            if (!cold.Jobs.Any(j => j.Type == (TaskType)IncinerateRow && j.Site == job.Site))
            {
                cold.Jobs.Add(new PermaJob((TaskType)IncinerateRow, job.Site));
                cold.Orders |= Meitou.Simulation.Player.CharacterOrders.Jobs;
                DecisionSystem.Request(cold);
            }
        }
        else if (order == (TaskType)StandPostRow)
        {
            if (!cold.Jobs.Any(j => j.Type == (TaskType)StandPostRow && j.Site == job.Site))
                cold.Jobs.Add(new PermaJob((TaskType)StandPostRow, job.Site));
        }
        else if (order == (TaskType)RestRow)
        {
            if (!cold.Jobs.Any(j => j.Type == (TaskType)RestRow))
            {
                cold.Jobs.Add(new PermaJob((TaskType)RestRow, ""));
                cold.Orders |= Meitou.Simulation.Player.CharacterOrders.Jobs;
                DecisionSystem.Request(cold);
            }
        }
        else if (order == TaskType.Bodyguard)
        {
            if (ulong.TryParse(job.Site, out ulong targetLid) && targetLid != 0)
            {
                var targetChar = world.LastingIds.Find(new LastingId(targetLid));
                if (!targetChar.IsNone && targetChar != c && world.Characters.IsAlive(targetChar))
                {
                    SendProductionForChar(world, c, new AddOrderJob([c], TaskType.Bodyguard, targetChar) { Tick = world.Tick });
                    // PermaJobs.Give appends StayCloseToTarget as an unchecked companion to Bodyguard; keep at most one per target.
                    int seenFollow = 0;
                    for (int i = 0; i < cold.Jobs.Count; i++)
                        if (cold.Jobs[i].Type == TaskType.StayCloseToTarget && cold.Jobs[i].Character == targetChar)
                            seenFollow++;
                    for (int i = cold.Jobs.Count - 1; i >= 0 && seenFollow > 1; i--)
                    {
                        if (cold.Jobs[i].Type != TaskType.StayCloseToTarget || cold.Jobs[i].Character != targetChar) continue;
                        SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
                        seenFollow--;
                    }
                }
            }
        }
        else if (string.IsNullOrEmpty(job.Site))
            SendProductionForChar(world, c, new AddOrderJob([c], order, CharacterId.None) { Tick = world.Tick });
        else
        {
            SendProductionForChar(world, c, new AddJob([c], order, job.Site) { Tick = world.Tick });
            // PermaJobs.Add appends OperateStorage as an unchecked companion to OperateAutomaticMachinery; drop any duplicate or unwanted companion.
            if (order == TaskType.OperateAutomaticMachinery)
            {
                bool wantCompanion = IsWanted(new GivenJob(TaskType.OperateStorage, job.Site));
                int seen = 0;
                for (int i = 0; i < cold.Jobs.Count; i++)
                    if (cold.Jobs[i].Type == TaskType.OperateStorage && (cold.Jobs[i].Site ?? "") == job.Site)
                        seen++;
                int keep = wantCompanion ? 1 : 0;
                for (int i = cold.Jobs.Count - 1; i >= 0 && seen > keep; i--)
                {
                    if (cold.Jobs[i].Type != TaskType.OperateStorage || (cold.Jobs[i].Site ?? "") != job.Site) continue;
                    SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
                    seen--;
                }
            }
        }
    }

    /// <summary>
    /// Takes one job Fiefdom gave off the list through the production system's own command, stopping a merchant or cosmetic post worker first.
    /// </summary>
    void TakeGiven(World world, CharacterId c, CharacterCold cold, GivenJob job)
    {
        if (job.Type == TaskType.Bodyguard)
        {
            if (cold.Running is { Row: TaskType.Bodyguard or TaskType.StayCloseToTarget } && world.Characters.TryResolveNext(c, out int bgSlot))
                TaskStart.End(world, bgSlot, TaskEnd.Stopped);
            cold.FollowOrder = CharacterId.None;

            CharacterId targetChar = ulong.TryParse(job.Site, out ulong targetLid) && targetLid != 0
                ? world.LastingIds.Find(new LastingId(targetLid))
                : CharacterId.None;
            for (int i = cold.Jobs.Count - 1; i >= 0; i--)
            {
                var j = cold.Jobs[i];
                if (j.Type is not (TaskType.Bodyguard or TaskType.StayCloseToTarget)) continue;
                bool match = !targetChar.IsNone
                    ? j.Character == targetChar
                    : (j.Character.IsNone || !world.Characters.IsAlive(j.Character));
                if (match)
                    SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
            }
            return;
        }

        if ((job.Type == (TaskType)MerchantRow || job.Type == (TaskType)IncinerateRow || job.Type == (TaskType)StandPostRow || job.Type == (TaskType)RestRow)
            && cold.Running is { } run && run.Row == job.Type && world.Characters.TryResolveNext(c, out int slot))
            TaskStart.End(world, slot, TaskEnd.Stopped);

        for (int i = cold.Jobs.Count - 1; i >= 0; i--)
        {
            if (!IsJob(world, cold.Jobs[i], job)) continue;
            SendProductionForChar(world, c, new RemoveJob(c, i) { Tick = world.Tick });
            if (job.Type == TaskType.FindAndRescueIfTheresBeds)
            {
                for (int k = cold.Jobs.Count - 1; k >= 0; k--)
                    if (cold.Jobs[k].Type == TaskType.FindBedAndPutIn && string.IsNullOrEmpty(cold.Jobs[k].Site))
                        SendProductionForChar(world, c, new RemoveJob(c, k) { Tick = world.Tick });
            }
            return;
        }
    }

    /// <summary>
    /// For a save from before Fiefdom tracked its jobs: every job a resident has on one of the town posts' buildings, of the kind Fiefdom gives
    /// there (operating, a turret, a counter), is taken as Fiefdom's, which is what the old step assumed; the next steps then keep them as any
    /// other. Runs once, on the first step after such a load.
    /// </summary>
    void AdoptJobs(World world)
    {
        _adoptJobs = false;
        var posts = new HashSet<GivenJob>();
        foreach (var (town, _) in LiveTowns(world))
            foreach (var post in PostsOf(world, town.Number))
                if (post.Kind != PostKind.Offer) posts.Add(new GivenJob(post.Job, post.Site.Id));

        var table = world.Characters;
        foreach (var id in _residents.Keys)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { Jobs.Count: > 0 } cold) continue;
            foreach (var j in cold.Jobs)
                if (j.Site is { } site && posts.Contains(new GivenJob(j.Type, site))) Adopt(id, new GivenJob(j.Type, site));
        }

        Log($"jobs taken as Fiefdom's from an older save: {_given.Values.Sum(g => g.Count)}");
    }

    /// <summary>
    /// Counts a job already on a townsperson's list as one Fiefdom gave.
    /// </summary>
    void Adopt(ulong id, GivenJob job)
    {
        var given = _given.TryGetValue(id, out var list) ? list : _given[id] = [];
        if (!given.Contains(job)) given.Add(job);
    }

    #endregion

    /// <summary>
    /// A building's name, or "building" when it is gone.
    /// </summary>
    bool TryMakeNaturalSite(World world, string siteId, PlayerTown town, out BuildSite site)
    {
        site = null!;
        if (!ProductionSystem.IsNatural(siteId) || ProductionSystem.NaturalRecord(siteId) is not { } record) return false;
        if (_production is not null)
        {
            string canon = EngineHooks.CanonicalSiteId(_production, world, siteId);
            if (!string.Equals(canon, siteId, StringComparison.Ordinal)) return false;
        }
        int at = siteId.LastIndexOf('@');
        if (at < 0) return false;
        var parts = siteId[(at + 1)..].Split(',');
        if (parts.Length != 3
            || !float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z))
            return false;
        if (!NaturalRockBelongsToTown(world, town, x, z, y)) return false;

        if (_production is not null && EngineHooks.ResolveNaturalSite(_production, siteId) is { } resolved)
        {
            if (RockBlockedByExistingTown(world, town, resolved.Owner, resolved.Town, x, z, y)) return false;
            site = resolved;
            return true;
        }

        string name = _data.Db.Find(record)?.Name ?? "Resource";
        site = new BuildSite
        {
            Id = siteId,
            Record = record,
            Name = name,
            Position = new Vector3(x, y, z),
            Owner = town.Owner,
            Materials = [],
            Complete = true,
        };
        return true;
    }

    string NameOfSite(World world, string site)
    {
        if (FindSiteOrShell(world, site) is { } s)
        {
            string label = EngineHooks.SiteDisplayName(s);
            return ProductionSystem.IsTownWork(site) ? FiefdomText.T($"{label} (public)") : label;
        }
        if (ProductionSystem.IsNatural(site) && ProductionSystem.NaturalRecord(site) is { } rec)
            return _data.Db.Find(rec)?.Name ?? "Resource";
        return "building";
    }
}
