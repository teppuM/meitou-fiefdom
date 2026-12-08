using System.Globalization;
using System.Numerics;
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
}

/// <summary>
/// One friendly NPC town selectable as a destination for town traders.
/// </summary>
public sealed record TradeTownOption(string Id, string Name, int Distance);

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
/// A race the town's region could send, its group (the game's race group, else its own name) and whether the player keeps it out.
/// </summary>
public sealed record RaceChoice(string Id, string Name, string Group, bool Blocked);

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
}

/// <summary>
/// One caught internal resident crime for the Residents -> Law sub-tab.
/// </summary>
public sealed record CrimeLine(int Serial, string CulpritName, string Offense, string Witness, long Amount, bool Caged, bool Indefinite, string SentenceStatus);

/// <summary>
/// One prisoner in the town's cages: who they are, whether their faction is the player's enemy, and their sentence (none: the steward decides)
/// and who gave it.
/// </summary>
public sealed record PrisonerLine(CharacterId Id, string Name, string Faction, bool Enemy, Sentence Sentence, bool ByPlayer);

/// <summary>
/// One settled town animal for the Residents tab and animal role pickers.
/// </summary>
public sealed record AnimalLine(CharacterId Id, string Name, string Race, string Role, bool Robot, bool HasBackpack, bool FromPlayer);

/// <summary>
/// One enslaved town worker: who they are and what they are currently doing (working a machine, returning to cage, caged, or escaped).
/// </summary>
public sealed record SlaveLine(CharacterId Id, string Name, string Status);

/// <summary>
/// A race (people or animals) or a faction for the Policies tab: its string id and name, whether the guards attack it on sight, when it was last
/// seen near town, and whether it is a faction.
/// </summary>
public sealed record PolicyLine(string Id, string Name, bool Attack, string Seen, bool Faction = false);

/// <summary>
/// One line of work: the same furniture in the same building (or outside). Its key, the furniture's name with how many there are, where it
/// stands, its kind, the places on each shift across all of them, the hours it keeps, its workers, its posts' building ids, and for counters
/// what they sell.
/// </summary>
public sealed record WorkLine(string Key, string Name, string Where, PostKind Kind, int Places, Hours Hours, IReadOnlyList<HolderLine> Holders,
    IReadOnlyList<string> Sites, Goods Sells)
{
    /// <summary>
    /// How many may work the line in all: twice the places when it keeps two shifts.
    /// </summary>
    public int Capacity => Hours == Hours.TwoShifts ? Places * 2 : Places;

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
}

/// <summary>
/// One post: the furniture's building id, its name (with the building it stands in), its kind, how many may work it on each shift, its holders,
/// whether the day and the night shift have a place free, and for a counter what it sells.
/// </summary>
public sealed record PostLine(string Site, string Name, PostKind Kind, int Places, IReadOnlyList<HolderLine> Holders, bool DayOpen, bool NightOpen,
    Goods Sells);

/// <summary>
/// A resident with their post (or none) and whether they came from the player's own squad.
/// </summary>
public sealed record PersonLine(CharacterId Id, string Name, string Post = "", bool FromPlayer = false);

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
        var towns = new HashSet<int>();
        var details = new Dictionary<int, TownView>();
        var areas = new List<TownArea>();
        foreach (var (town, state) in LiveTowns(world))
        {
            towns.Add(town.Number);
            details[town.Number] = Detail(world, town, state);
            areas.Add(new TownArea(town.Number, town.Name, Centre(town), town.Radius));
        }

        var siteTown = new Dictionary<string, int>(StringComparer.Ordinal);
        var shops = new Dictionary<string, CounterShopView>(StringComparer.Ordinal);
        var cosmeticEligible = new HashSet<string>(StringComparer.Ordinal);
        var beds = new Dictionary<string, BedView>(StringComparer.Ordinal);
        foreach (var site in world.Buildings.All)
        {
            if (site.Owner != world.Player.Faction) continue;
            bool isCounter = CounterRecords.Contains(site.Record);
            bool isCosmetic = CanBeCosmeticPost(world, site);
            var bedFixture = site.Complete && !site.Destroyed && world.Fixtures.Find(site.Id + "@bed0") is { Kind: FixtureKind.Bed } bf ? bf : null;
            if (!RuleRecords.Contains(site.Record) && !StorageRecords.Contains(site.Record) && !isCounter && !isCosmetic && bedFixture is null) continue;

            int number = TownOf(world, site);
            if (!towns.Contains(number)) continue;
            siteTown[site.Id] = number;
            if (isCosmetic) cosmeticEligible.Add(site.Id);

            if (bedFixture is not null)
                beds[site.Id] = MakeBedView(world, site, number, bedFixture);

            if (isCounter && site.Complete)
            {
                ulong? mid = MerchantOf(world, site.Id);
                string? mname = mid is { } id && _residents.TryGetValue(id, out var r) ? r.Name : null;
                var shopSquad = ShopSquadOf(world, site.Id);
                shops[site.Id] = new CounterShopView(site.Id, number, SellsAt(site.Id), BuysSurplusAt(site.Id), mname,
                    shopSquad?.Money ?? 0, shopSquad?.Shop?.Stock.Items.Count ?? 0);
            }
        }

        var inStorehouse = new HashSet<string>(StringComparer.Ordinal);
        var marks = EffectiveMarks(world, siteTown, inStorehouse);
        RebuildTitles(world);
        return new FiefdomView(towns, siteTown, new Dictionary<string, BuildingRule>(_rules), marks, inStorehouse, Count(siteTown, marks), details,
            ResidentIds(world), ReclaimableIds(world), areas, shops, SnapshotTitles(),
            new HashSet<string>(_cosmeticPosts, StringComparer.Ordinal), cosmeticEligible, BuildHireTalkView(world), SlaveIds(world), AnimalIds(world),
            beds, SettleableIds(world));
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
            if (squad.Dead || squad.Independent || squad.Faction != world.Player.Faction) continue;
            if (squad.ModTags.ContainsKey(ModId)) continue;
            foreach (var c in squad.Members)
            {
                if (!table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { IsPlayer: true, DiedTick: < 0, IsImprisoned: false } cold) continue;
                if (!cold.LastingId.IsNone && (_residents.ContainsKey(cold.LastingId.Value) || _animals.ContainsKey(cold.LastingId.Value))) continue;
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
    static HashSet<string> PlayerRaces(World world, bool includeAnimals = true)
    {
        var races = new HashSet<string>(StringComparer.Ordinal);
        var table = world.Characters;
        for (int i = 0; i < table.Next.Length; i++)
        {
            if (!table.Next[i].Alive || table.Cold(i) is not { IsPlayer: true, DiedTick: < 0, Race.StringId: { } race } cold) continue;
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

        var raceIds = new SortedSet<string>(StringComparer.Ordinal);
        if (region is not null)
            foreach (var t in region.Templates) raceIds.UnionWith(t.Races);
        raceIds.UnionWith(PlayerRaces(world, includeAnimals: false));
        // A race kept out that the data no longer has (its mod removed) stays in the save but is not shown.
        raceIds.UnionWith(state.BlockedRaces.Where(id => SettlerData.Races.ContainsKey(id) && !SettlerData.AnimalRaces.Contains(id)));
        var races = raceIds.Select(id => new RaceChoice(id, SettlerData.RaceName(id), SettlerData.GroupOf(id), state.BlockedRaces.Contains(id)))
            .OrderBy(r => r.Group, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();

        string steward = "none", note = "Right-click one of the town's people and choose Make town steward.";
        var stewardId = CharacterId.None;
        if (state.Steward != 0)
        {
            var c = world.LastingIds.Find(new LastingId(state.Steward));
            if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            {
                int personality = PersonalityOf(world, slot, cold);
                bool here = StewardHere(world, town, state) is not null;
                stewardId = c;
                steward = $"{cold.Name} ({Steward.NameOf(personality)})";
                note = here ? $"{Steward.Describe(personality)} {Steward.DescribePrisoners(personality)}"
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

        string captain = "none";
        var captainId = CharacterId.None;
        if (state.Captain != 0)
        {
            var cc = world.LastingIds.Find(new LastingId(state.Captain));
            if (!cc.IsNone && world.Characters.TryResolveNext(cc, out int cslot) && world.Characters.Cold(cslot) is { } ccold)
            {
                captainId = cc;
                captain = CaptainHere(world, town, state) is not null ? ccold.Name : $"{ccold.Name} (away or down)";
            }
            else captain = "away";
        }

        bool robotCanCome = free <= 0 && homes.Count > 0 && state.Cap > residents
            && Candidates(world, town, state, 0, state.Cap - residents).Count > 0;
        var tradeTowns = FriendlyTradeTowns(world, town)
            .Take(12)
            .Select(t => new TradeTownOption(t.Id, t.Name, (int)MathF.Round(t.Distance)))
            .ToList();

        var animalLines = AnimalLines(world, state, out var freeAnimals);
        return new TownView(town.Number, town.Name, region?.Name ?? "unknown", state.Open, state.Cap, state.Pace, state.AllowHarmed,
            region is { Harms.Count: > 0 } ? string.Join(", ", region.Harms.Select(SettlerData.NameOf)) : "",
            races, steward, note, pull, reasons, NextGroupText(world, state, groups.Count > 0, homes.Count > 0, free, residents, pull, robotCanCome), residents,
            homes.Sum(h => h.Beds), free, [.. homes.Select(h => new HomeLine(EngineHooks.SiteDisplayName(h.Site), h.Members, h.Beds))], groups, [.. state.News], stewardId,
            PostLines(world, town, state, out var unposted), unposted, WorkLines(world, town, state), PeopleLines(world, state),
            _lastBill.GetValueOrDefault(state.Key).Paid, _lastBill.GetValueOrDefault(state.Key).Unpaid, PolicyLines(world, state), captain, captainId,
            state.Uniform.Count == 0 ? "" : UniformNames(state), ComputeBudget(world, state), state.EnslavePrisoners,
            state.TraderDestination, state.TraderGoods, tradeTowns, SlaveLines(world, state),
            UniformNames(state.JobUniforms.GetValueOrDefault(SlaveUniformKey)),
            state.AnimalCap, animalLines, freeAnimals, VisitorDrawSummary(world, town), PrisonerLines(world, town, state),
            state.Law, CrimeActive || _crimes.Values.Any(c => c.Town == state.Key), CrimeLines(world, state), TownBedViews(world, town), BedEligibleResidentList(world, state),
            TownCustomJobViews(world, state), TownCustomDutyOptionList(world, town), TownCustomJobBaselineList(world, town, state)) { Key = state.Key };
    }

    CustomJobView MakeCustomJobView(World world, CustomJobDef def)
    {
        var duties = new List<CustomDutyView>(def.Duties.Count);
        foreach (var d in def.Duties)
            duties.Add(new CustomDutyView(d.Kind, d.Site, d.Offer, DutyLabel(world, d)));
        return new CustomJobView(def.Id, def.Name, def.Capacity, def.GuardClass, def.EffectiveGuardClass,
            def.StewardFills, CustomJobDailyWage(def), duties);
    }

    List<CustomJobView> TownCustomJobViews(World world, TownState state)
    {
        var list = new List<CustomJobView>();
        foreach (var def in _customJobs.Values)
            if (def.Town == state.Key) list.Add(MakeCustomJobView(world, def));
        return list;
    }

    List<CustomDutyOption> TownCustomDutyOptionList(World world, PlayerTown town)
    {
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
            string dedup = $"{(int)k}|{p.Site.Id}|{p.Offer}";
            if (!seen.Add(dedup)) continue;
            var d = new CustomDuty(k, p.Site.Id, p.Offer);
            list.Add(new CustomDutyOption(k, p.Site.Id, p.Offer, DutyLabel(world, d)));
        }
        foreach (var gate in world.Buildings.All)
        {
            if (gate.Owner != world.Player.Faction || !gate.Complete || gate.Destroyed || !GateRecords.Contains(gate.Record) || TownOf(world, gate) != town.Number) continue;
            var d = new CustomDuty(CustomDutyKind.GuardGate, gate.Id);
            list.Add(new CustomDutyOption(d.Kind, d.Site, 0, DutyLabel(world, d)));
        }
        foreach (var (box, _) in TownStock(world, town.Number))
        {
            string dedup = $"{(int)CustomDutyKind.HaulStorage}|{box.Id}|0";
            if (!seen.Add(dedup)) continue;
            var d = new CustomDuty(CustomDutyKind.HaulStorage, box.Id);
            list.Add(new CustomDutyOption(d.Kind, d.Site, 0, DutyLabel(world, d)));
        }
        list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label));
        return list;
    }

    List<CustomJobBaseline> TownCustomJobBaselineList(World world, PlayerTown town, TownState state)
    {
        var list = new List<CustomJobBaseline>
        {
            new("", "Blank (no duties)"),
            new("warden", "Prison Warden (Captain + Jailor + Patrol)"),
            new("porter", "Copy: Town Porter"),
            new("jailor", "Copy: Town Jailor"),
            new("patrol", "Copy: Patrol Guard"),
            new("captain", "Copy: Guard Captain"),
            new("medic", "Copy: Field Medic (Aid + Robotics + Rescue)"),
            new("engineer", "Copy: Town Engineer"),
            new("handler", "Copy: Beast Handler"),
            new("steward", "Copy: Town Steward"),
        };
        foreach (var gate in world.Buildings.All)
            if (gate.Owner == world.Player.Faction && gate.Complete && !gate.Destroyed && GateRecords.Contains(gate.Record) && TownOf(world, gate) == town.Number)
                list.Add(new CustomJobBaseline("gate:" + gate.Id, $"Copy: Gate guard ({EngineHooks.SiteDisplayName(gate)})"));
        foreach (var p in PostsOf(world, town.Number))
        {
            if (p.Kind is not (PostKind.Machine or PostKind.Turret or PostKind.Cosmetic or PostKind.Offer)) continue;
            list.Add(new CustomJobBaseline("post:" + p.Site.Id, $"Copy: {NameOf(p)}"));
        }
        foreach (var def in _customJobs.Values)
        {
            string townLabel = def.Town == state.Key ? "" : " (other town)";
            list.Add(new CustomJobBaseline("copy:" + def.Id, $"Copy custom: {def.Name}{townLabel}"));
        }
        return list;
    }

    BedView MakeBedView(World world, BuildSite site, int townNumber, Fixture bedFixture)
    {
        bool isRepair = bedFixture.Bed.Function == TownBuildings.SkeletonBedFunction;
        string buildingId = site.Parent ?? "";
        string buildingName = !string.IsNullOrEmpty(buildingId) && world.Buildings.Find(buildingId) is { } parentSite
            ? EngineHooks.SiteDisplayName(parentSite)
            : "Outdoors";
        var owners = new List<(ulong Id, string Name)>();
        if (_bedOwners.TryGetValue(site.Id, out var list))
        {
            foreach (ulong rid in list)
                if (_residents.TryGetValue(rid, out var r))
                    owners.Add((rid, r.Name));
        }
        return new BedView(site.Id, townNumber, EngineHooks.SiteDisplayName(site), buildingId, buildingName, isRepair,
            _forbiddenBeds.Contains(site.Id), owners);
    }

    List<BedView> TownBedViews(World world, PlayerTown town)
    {
        var list = new List<BedView>();
        foreach (var site in world.Buildings.All)
        {
            if (site.Owner != world.Player.Faction || !site.Complete || site.Destroyed) continue;
            if (TownOf(world, site) != town.Number) continue;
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
            list.Add((id, r.Name));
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
                : $"caged ({Math.Max(0, (int)Math.Ceiling(rec.ReleaseAt - world.GameHours))}h left)";
            list.Add(new CrimeLine(rec.Serial, rec.CulpritName, CrimeRecord.KindLabel(rec.Kind), rec.Witness, rec.Amount, rec.Caged, rec.Indefinite, status));
        }
        return list;
    }

    /// <summary>
    /// Computes projected daily wages (workers, guards, town roles) and recent takings for the town cost estimator.
    /// </summary>
    TownBudget ComputeBudget(World world, TownState state)
    {
        int defaultShiftWage = FiefdomSettings.Current.WagePerShift;
        int guardWage = FiefdomSettings.Current.GuardWagePerDay;

        long workerWages = 0;
        foreach (var (id, h) in _holders)
        {
            if (h.Town != state.Key || IsMerchant(world, h)) continue;
            long shiftWage = h.CustomKind is not null && FiefdomApi.FindJobKind(h.CustomKind) is { WagePerShift: { } customWage }
                ? customWage : defaultShiftWage;
            int shifts = h.Shift == Shift.Always ? 2 : 1;
            workerWages += shiftWage * shifts;
        }

        long guardWages = 0;
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key || !IsGuard(id)) continue;
            if (!ShouldFiefdomPay(world, id)) continue;
            guardWages += guardWage;
        }

        int roleCount = _runners.Count(p => p.Value == state.Key)
            + _jailors.Count(p => p.Value == state.Key)
            + _traders.Count(p => p.Value == state.Key)
            + _caravanGuards.Count(p => p.Value == state.Key)
            + _handlers.Count(p => p.Value == state.Key)
            + (state.Steward != 0 && _residents.TryGetValue(state.Steward, out var sr) && sr.Town == state.Key ? 1 : 0);
        int patrolCount = _patrolLeaders.Count(p => p.Value == state.Key) + _roadGuards.Count(p => p.Value == state.Key);
        long roleWages = (long)roleCount * defaultShiftWage * 2 + (long)patrolCount * FiefdomSettings.Current.PatrolWagePerDay;
        foreach (var (cid, jid) in _customJobHolders)
        {
            if (!_residents.TryGetValue(cid, out var cr) || cr.Town != state.Key || !ShouldFiefdomPay(world, cid)) continue;
            if (!_customJobs.TryGetValue(jid, out var def)) continue;
            long cw = CustomJobDailyWage(def);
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
        var lines = new List<WorkLine>();
        foreach (var group in PostsOf(world, town.Number).GroupBy(LineOf))
        {
            var posts = group.ToList();
            var first = posts[0].Site;
            var sites = posts.Select(p => p.Site.Id).ToList();
            var holders = new List<HolderLine>();
            foreach (var (id, h) in _holders)
            {
                if (h.Town != state.Key || h.Offer != posts[0].Offer || h.CustomKind != posts[0].CustomKind || !sites.Contains(h.Site)) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                var pay = _pay.GetValueOrDefault(id);
                if (!c.IsNone) holders.Add(new HolderLine(c, _residents.TryGetValue(id, out var r) ? r.Name : "someone", h.Shift, pay?.Eating ?? false, pay?.Unpaid > 0));
            }
            string where = first.Parent is { } parent && world.Buildings.Find(parent) is { } outer ? EngineHooks.InBuildingPhrase(outer) : "outside";
            if (posts[0].Kind == PostKind.Counter)
            {
                var sells = SellsAt(first.Id);
                var shopSquad = ShopSquadOf(world, first.Id);
                string name = $"{NameOf(posts[0])} ({GoodsSummary(sells)})";
                lines.Add(new WorkLine(group.Key, name, where, PostKind.Counter, posts.Sum(p => p.Places), HoursOf(state.Key, group.Key), holders, sites, sells)
                {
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
                        name = $"{NameOf(posts[0])} x{posts.Count}";
                    }
                    else
                    {
                        var customNames = posts.Select(p => EngineHooks.CustomSiteName(p.Site)).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.Ordinal).ToList();
                        string baseLabel = posts[0].CustomKind is not null && custom is not null ? $"{first.Name} ({custom.DisplayName})"
                            : posts[0].Offer != 0 ? $"{first.Name} ({CaptionOf(posts[0].Offer)})" : first.Name;
                        name = customNames.Count > 0 ? $"{baseLabel} x{posts.Count} ({string.Join(", ", customNames)})" : $"{baseLabel} x{posts.Count}";
                    }
                }
                string titleKey = custom is not null ? CustomTitleKey(custom.Id) : RecordTitleKey(first.Record, posts[0].Offer);
                lines.Add(new WorkLine(group.Key, name, where, posts[0].Kind, posts.Sum(p => p.Places),
                    HoursOf(state.Key, group.Key, custom?.DefaultHours ?? Hours.DayAndNight), holders, sites, Goods.None)
                {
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
            var c = world.LastingIds.Find(new LastingId(id));
            if (key == state.Key && !c.IsNone && _residents.TryGetValue(id, out var r))
                runners.Add(new HolderLine(c, r.Name, Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0));
        }
        lines.Add(new WorkLine(RunnerLine + state.Key, "Porters", "around town", PostKind.Runner, RunnerPlaces(state.Key), Hours.DayAndNight,
            runners, [], Goods.None)
        {
            TitleKey = RunnerTitleKey,
            UniformKey = RunnerTitleKey,
            Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(RunnerTitleKey)),
        });
        int jailorPlaces = JailorPlaces(world, town.Number);
        if (jailorPlaces > 0 || _jailors.Values.Contains(state.Key))
        {
            var jailors = new List<HolderLine>();
            foreach (var (id, key) in _jailors)
            {
                var c = world.LastingIds.Find(new LastingId(id));
                if (key == state.Key && !c.IsNone && _residents.TryGetValue(id, out var r))
                    jailors.Add(new HolderLine(c, r.Name, Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0));
            }
            lines.Add(new WorkLine(JailorLine + state.Key, "Jailors", "cages & prisoners", PostKind.Jailor, Math.Max(jailorPlaces, jailors.Count),
                Hours.DayAndNight, jailors, [], Goods.None)
            {
                TitleKey = JailorTitleKey,
                UniformKey = JailorTitleKey,
                Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(JailorTitleKey)),
            });
        }
        var caravanLines = new List<CaravanLine>();
        foreach (var cv in _caravans)
            if (cv.Town == state.Key)
                caravanLines.Add(new CaravanLine(cv.Number, cv.Leader != 0 && _residents.TryGetValue(cv.Leader, out var lr) ? lr.Name : "",
                    cv.Members.Count, cv.Approved, cv.Leader != 0 ? TripStage(cv.Leader) : "",
                    CountInPool(cv.Animals, cv.Town, CaravanPool.PackAnimals), CountInPool(cv.Animals, cv.Town, CaravanPool.GuardAnimals))
                {
                    Away = CaravanAway(world, cv, town),
                });
        var traders = new List<HolderLine>();
        foreach (var (id, key) in _traders)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (key == state.Key && !c.IsNone && _residents.TryGetValue(id, out var r))
            {
                var led = CaravanLedBy(id);
                traders.Add(new HolderLine(c, r.Name, Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                {
                    Group = led?.Number ?? 0,
                    Approved = led?.Approved ?? false,
                    GroupSize = led?.Members.Count ?? 0,
                });
            }
        }
        lines.Add(new WorkLine(TraderLine + state.Key, "Caravan traders", "caravan runs", PostKind.Trader, TraderPlaces(state.Key), Hours.DayAndNight,
            traders, [], state.TraderGoods)
        {
            Caravans = caravanLines,
            TitleKey = TraderTitleKey,
            UniformKey = TraderTitleKey,
            Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(TraderTitleKey)),
        });
        var caravanGuards = new List<HolderLine>();
        foreach (var (id, key) in _caravanGuards)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (key == state.Key && !c.IsNone && _residents.TryGetValue(id, out var r))
            {
                var of = CaravanOfGuard(id);
                caravanGuards.Add(new HolderLine(c, r.Name, Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                {
                    Group = of?.Number ?? 0,
                    Pinned = of?.Pinned.Contains(id) ?? _benchedGuards.Contains(id),
                });
            }
        }
        lines.Add(new WorkLine(CaravanGuardLine + state.Key, "Caravan guards", "escorting traders", PostKind.CaravanGuard,
            int.MaxValue, Hours.DayAndNight, caravanGuards, [], Goods.None)
        {
            Caravans = caravanLines,
            TitleKey = CaravanGuardTitleKey,
            UniformKey = CaravanGuardTitleKey,
            Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(CaravanGuardTitleKey)),
        });
        var patrolLines = new List<PatrolLine>();
        foreach (var pt in _patrols)
            if (pt.Town == state.Key)
            {
                string roadName = RoadEnd(pt)?.Name ?? "";
                patrolLines.Add(new PatrolLine(pt.Number, pt.Leader != 0 && _residents.TryGetValue(pt.Leader, out var pr) ? pr.Name : "",
                    pt.Members.Count, pt.Road, roadName, PatrolStageText(pt, roadName))
                {
                    Away = PatrolAway(world, pt, town),
                });
            }
        var patrolLeaders = new List<HolderLine>();
        foreach (var (id, key) in _patrolLeaders)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (key == state.Key && !c.IsNone && _residents.TryGetValue(id, out var r))
            {
                var led = PatrolLedBy(id);
                patrolLeaders.Add(new HolderLine(c, r.Name, Shift.Always, false,
                    _pay.GetValueOrDefault(id)?.Unpaid > 0)
                {
                    Group = led?.Number ?? 0,
                    GroupSize = led?.Members.Count ?? 0,
                });
            }
        }
        lines.Add(new WorkLine(PatrolLeaderLine + state.Key, "Patrol leaders", "road patrols", PostKind.PatrolLeader, PatrolLeaderPlaces(state.Key),
            PatrolHours(state.Key), patrolLeaders, [], Goods.None)
        {
            Patrols = patrolLines,
            PatrolsDefend = PatrolsDefend(state.Key),
            TitleKey = PatrolLeaderTitleKey,
            UniformKey = PatrolLeaderTitleKey,
            Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(PatrolLeaderTitleKey)),
        });
        var roadGuards = new List<HolderLine>();
        foreach (var (id, key) in _roadGuards)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (key == state.Key && !c.IsNone && _residents.TryGetValue(id, out var r))
            {
                var of = PatrolOfGuard(id);
                roadGuards.Add(new HolderLine(c, r.Name, Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0)
                {
                    Group = of?.Number ?? 0,
                    Pinned = of?.Pinned.Contains(id) ?? _benchedRoadGuards.Contains(id),
                });
            }
        }
        lines.Add(new WorkLine(RoadGuardLine + state.Key, "Road guards", "walking the roads", PostKind.RoadGuard,
            int.MaxValue, PatrolHours(state.Key), roadGuards, [], Goods.None)
        {
            Patrols = patrolLines,
            TitleKey = RoadGuardTitleKey,
            UniformKey = RoadGuardTitleKey,
            Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(RoadGuardTitleKey)),
        });
        int handlerPlaces = HandlerPlaces(state);
        if (handlerPlaces > 0 || _handlers.Values.Contains(state.Key))
        {
            var handlers = new List<HolderLine>();
            foreach (var (id, key) in _handlers)
            {
                var c = world.LastingIds.Find(new LastingId(id));
                if (key == state.Key && !c.IsNone && _residents.TryGetValue(id, out var r))
                    handlers.Add(new HolderLine(c, r.Name, Shift.Always, false, _pay.GetValueOrDefault(id)?.Unpaid > 0));
            }
            lines.Add(new WorkLine(HandlerLine + state.Key, "Beast handlers", "town animals", PostKind.BeastHandler,
                Math.Max(handlerPlaces, handlers.Count), Hours.DayAndNight, handlers, [], Goods.None)
            {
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
                        ? (HasBackpack(acold) ? $"{a.Name} (backpack)" : $"{a.Name} (needs backpack)")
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
                foreach (var site in world.Buildings.All)
                {
                    if (!site.Complete || site.Owner != world.Player.Faction || TownOf(world, site) != town.Number) continue;
                    if (!offer.Buildings.Contains(site.Record)) continue;
                    string where = site.Parent is { } parent && world.Buildings.Find(parent) is { } outer ? EngineHooks.InBuildingPhrase(outer) : "outside";
                    string key = $"{AnimalOfferLine}{site.Id}|{offer.Type}";
                    var holders = AnimalHolders(AnimalRole.ModJob, site.Id, offer.Type);
                    lines.Add(new WorkLine(key, $"{EngineHooks.SiteDisplayName(site)}: {offer.Caption}", where, PostKind.AnimalOffer, Math.Max(1, holders.Count),
                        Hours.DayAndNight, holders, [site.Id], Goods.None));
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
                if (!c.IsNone) cholders.Add(new HolderLine(c, _residents.TryGetValue(id, out var r) ? r.Name : "someone", h.Shift, pay?.Eating ?? false, pay?.Unpaid > 0));
            }
            string customKey = CustomTitleKey(kind.Id);
            lines.Add(new WorkLine(lineKey, kind.DisplayName, "around town", PostKind.Custom, Math.Max(0, kind.TownPlaces!(residentCount)),
                HoursOf(state.Key, lineKey, kind.DefaultHours), cholders, [], Goods.None)
            {
                CustomWage = kind.WagePerShift,
                TitleKey = customKey,
                UniformKey = customKey,
                Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(customKey)),
            });
        }
        // Town-wide Patrol guards line (no guardhouse required; Lives here: Guards buildings are preferred barracks capacity).
        {
            string patrolKey = PatrolGuardLine + state.Key;
            var patrolHours = HoursOf(state.Key, patrolKey);
            var patrolHolders = new List<HolderLine>();
            int patrolIdx = 0;
            foreach (var (id, tKey) in _patrolGuards)
            {
                if (tKey != state.Key || !_residents.TryGetValue(id, out var r)) continue;
                var m = world.LastingIds.Find(new LastingId(id));
                if (m.IsNone || !world.Characters.TryResolveNext(m, out int slot) || !world.Characters.Next[slot].Alive) continue;
                var shift = patrolHours switch
                {
                    Hours.Day => Shift.Day,
                    Hours.Night => Shift.Night,
                    Hours.TwoShifts => patrolIdx % 2 == 0 ? Shift.Day : Shift.Night,
                    _ => Shift.Always,
                };
                patrolIdx++;
                patrolHolders.Add(new HolderLine(m, r.Name, shift, false, _pay.GetValueOrDefault(id)?.Unpaid > 0));
            }
            lines.Add(new WorkLine(patrolKey, "Patrol guards", "patrolling the town", PostKind.Guard,
                Math.Max(1, patrolHolders.Count), patrolHours, patrolHolders, [], Goods.None)
            {
                TitleKey = GuardPatrolTitleKey,
                UniformKey = GuardUniformKey,
                Uniform = state.Uniform.Count == 0 ? "" : UniformNames(state),
            });
        }
        // Per-gate Gate guards lines (4 guards per finished wall gate, standing in flanking formation on the inside facing out).
        foreach (var gate in FinishedGates(world, town))
        {
            string gateKey = GateGuardLine + gate.Id;
            var gateHours = HoursOf(state.Key, gateKey);
            var gateHolders = new List<HolderLine>();
            int gateIdx = 0;
            foreach (var (id, info) in _gateGuards)
            {
                if (info.Town != state.Key || info.Gate != gate.Id || !_residents.TryGetValue(id, out var r)) continue;
                var m = world.LastingIds.Find(new LastingId(id));
                if (m.IsNone || !world.Characters.TryResolveNext(m, out int slot) || !world.Characters.Next[slot].Alive) continue;
                var shift = gateHours switch
                {
                    Hours.Day => Shift.Day,
                    Hours.Night => Shift.Night,
                    Hours.TwoShifts => gateIdx % 2 == 0 ? Shift.Day : Shift.Night,
                    _ => Shift.Always,
                };
                gateIdx++;
                gateHolders.Add(new HolderLine(m, r.Name, shift, false, _pay.GetValueOrDefault(id)?.Unpaid > 0));
            }
            lines.Add(new WorkLine(gateKey, "Gate guards", EngineHooks.SiteDisplayName(gate), PostKind.GateGuard,
                GuardsPerGate, gateHours, gateHolders, [gate.Id], Goods.None)
            {
                Gate = true,
                TitleKey = GuardGateTitleKey,
                UniformKey = GuardUniformKey,
                Uniform = state.Uniform.Count == 0 ? "" : UniformNames(state),
            });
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
                if (m.IsNone) continue;
                var pay = _pay.GetValueOrDefault(cid);
                holders.Add(new HolderLine(m, r.Name, CustomJobShiftOf(def, cid), pay?.Eating ?? false, pay?.Unpaid > 0));
            }
            string where = def.Duties.Count == 0 ? "no duties yet"
                : def.Duties.Count == 1 ? DutyLabel(world, def.Duties[0])
                : $"{DutyLabel(world, def.Duties[0])} +{def.Duties.Count - 1}";
            lines.Add(new WorkLine(lineKey, def.Name, where, PostKind.CustomJob,
                def.Capacity == 0 ? int.MaxValue : def.Capacity, hours, holders, [], Goods.None)
            {
                TitleKey = lineKey,
                UniformKey = lineKey,
                Uniform = UniformNames(state.JobUniforms.GetValueOrDefault(lineKey)),
                CustomJob = MakeCustomJobView(world, def),
            });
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
        if ((sells & Goods.Drugs) != 0) parts.Add("Drugs");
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
    List<PolicyLine> PolicyLines(World world, TownState state)
    {
        var races = new SortedSet<string>(state.Seen.Keys, StringComparer.Ordinal);
        races.UnionWith(state.AttackOnSight);
        var own = PlayerRaces(world);
        races.UnionWith(own);
        return [.. races.Select(id =>
        {
            string seen = state.Seen.TryGetValue(id, out double at)
                ? world.GameHours - at < 1 ? "here now" : world.GameHours - at < 24 ? "seen today" : $"seen {Math.Floor((world.GameHours - at) / 24)} days ago"
                : own.Contains(id) ? "in your faction" : "not seen lately";
            return new PolicyLine(id, SettlerData.RaceName(id), state.AttackOnSight.Contains(id), seen);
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
                ? world.GameHours - at < 1 ? "here now" : world.GameHours - at < 24 ? "seen today" : $"seen {Math.Floor((world.GameHours - at) / 24)} days ago"
                : "not seen lately";
            string name = FactionName(id) is { } known ? known : $"{id} (not in this game)";
            return new PolicyLine(id, name, state.AttackFactions.Contains(id), seen, Faction: true);
        }).OrderBy(p => p.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// The town's residents with what they do: their post, or none.
    /// </summary>
    List<PersonLine> PeopleLines(World world, TownState state)
    {
        var people = new List<PersonLine>();
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone) continue;
            string post = RoleOf(id) switch
            {
                TownRole.Post => $"{NameOfPost(world, _holders[id])}, {Names.Of(_holders[id].Shift)}",
                TownRole.Porter => "porter, day and night",
                TownRole.Jailor => "jailor, day and night",
                TownRole.Trader => _traderTrips.TryGetValue(id, out var tr) ? $"trader ({tr.Stage.ToString().ToLowerInvariant()} {tr.DestinationName})" : "town trader",
                TownRole.CaravanGuard => "caravan guard",
                TownRole.BeastHandler => "beast handler, day and night",
                TownRole.PatrolLeader => PatrolLedBy(id) is { } led ? $"patrol leader, Road patrol {led.Number} ({PatrolStageText(led, RoadEnd(led)?.Name ?? "")})" : "patrol leader",
                TownRole.RoadGuard => PatrolOfGuard(id) is { } walks ? $"road guard, Road patrol {walks.Number}" : "road guard, in no patrol",
                TownRole.Steward => StewardDutyText(id),
                TownRole.Guard => $"patrol guard ({NameOfSite(world, r.Home)})",
                TownRole.GateGuard => $"gate guard, {NameOfSite(world, _gateGuards[id].Gate)}",
                TownRole.CustomJob => CustomJobOf(id)?.Name ?? "custom job",
                TownRole.None => "",
            };
            people.Add(new PersonLine(c, r.Name, post, r.FromPlayer));
        }
        return people;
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
                if (!c.IsNone) holders.Add(new HolderLine(c, _residents.TryGetValue(id, out var r) ? r.Name : "someone", h.Shift));
            }
            string name = post.Site.Parent is { } parent && world.Buildings.Find(parent) is { } outer ? $"{NameOf(post)} {EngineHooks.InBuildingPhrase(outer)}" : NameOf(post);
            lines.Add(new PostLine(post.Site.Id, name, post.Kind, post.Places, holders,
                HoldersOn(post, Shift.Day) < post.Places, HoldersOn(post, Shift.Night) < post.Places,
                post.Kind == PostKind.Counter ? SellsAt(post.Site.Id) : Goods.None));
        }

        unposted = [];
        foreach (var (id, r) in _residents)
        {
            if (r.Town != state.Key || HasRole(id)) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone) unposted.Add(new PersonLine(c, r.Name));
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
            return new GroupLine(g.Serial, g.Stage == GroupStage.Travelling ? $"Visitors ({name}) are on their way." : $"Visitors ({name}) are in town.", false, null);
        if (g.Stage == GroupStage.Travelling) return new GroupLine(g.Serial, $"A group ({name}) is on its way.", false, null);

        if (PlatoonOf(world, g) is not { State: PlatoonState.Loaded } p || world.Squads.Find(p.SquadId) is not { } squad)
            return new GroupLine(g.Serial, g.Accepted ? $"A group ({name}) you took in will move in when you are near."
                : $"A group ({name}) waits outside town for your answer.", !g.Accepted, null);

        var members = Applying(world, p, squad);
        if (members.Count == 0) return new GroupLine(g.Serial, $"A group ({name}) has no one left to settle.", false, null);

        var a = Assess(world, town, state, p, squad, members);
        var races = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var id in members)
            if (world.Characters.TryResolveNext(id, out int slot) && world.Characters.Cold(slot)?.Race is { } race)
                races.Add(SettlerData.RaceName(race.StringId));
        // Their money is their own: on moving in it goes to their home's purse, never from the player.
        string text = $"{members.Count} {(members.Count == 1 ? "person" : "people")} ({string.Join(", ", races)}) {(members.Count == 1 ? "asks" : "ask")} to live here";
        if (a.RuleBroken is { } broken) text += $" ({broken})";
        text += squad.Money > 0 ? $". They bring {squad.Money:N0} cats of their own into their home's purse" : ". They bring no money";
        text += a.Armed ? " and carry weapons." : " and come unarmed.";
        return new GroupLine(g.Serial, text, !g.Accepted, a.HardRefusal);
    }

    /// <summary>
    /// When the next group comes, in words.
    /// </summary>
    static string NextGroupText(World world, TownState state, bool coming, bool hasHome, int free, int residents, int pull, bool robotCanCome)
    {
        if (!state.Open) return "Closed: no settlers come.";
        if (coming) return "A group is coming: no other comes until it has settled or gone.";
        if (!hasHome) return "No home yet: let residents live in a building (its own panel).";
        if (free <= 0 && !robotCanCome) return "No free bed: build beds in a residents' home (robotic races need no bed).";
        if (residents >= state.Cap) return "The town is at its cap.";
        if (pull < NoArrivalsBelow) return $"The pull is below {NoArrivalsBelow}: nobody wants to come.";
        if (double.IsNaN(state.NextArrival)) return "Working out when the next group comes.";

        double hours = state.NextArrival - world.GameHours;
        if (hours <= 1) return "The next group is due now.";
        return hours < 48
            ? $"The next group is due in about {Math.Ceiling(hours).ToString(CultureInfo.InvariantCulture)} hours."
            : $"The next group is due in about {Math.Round(hours / 24, 1).ToString(CultureInfo.InvariantCulture)} days.";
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

            bool stored = site.Parent is { } parent && (_rules.GetValueOrDefault(parent) & BuildingRule.TownStock) != 0;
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
            string status = cold.SlaveState >= 2 ? "escaped"
                : cold.IsImprisoned ? "in cage"
                : rec.WorkSite.Length > 0 && world.Buildings.Find(rec.WorkSite) is { } site ? $"working at {EngineHooks.SiteDisplayName(site)} (unpaid)"
                : "returning to cage";
            list.Add(new SlaveLine(c, cold.Name, status));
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
