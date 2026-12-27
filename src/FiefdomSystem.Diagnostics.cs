using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// Severity of a town health diagnostic alert shown on the Overview tab.
/// </summary>
public enum HealthSeverity : byte
{
    Info = 0,
    Warning = 1,
    Blocker = 2,
}

/// <summary>
/// One plain-English diagnostic finding for a Fiefdom town (e.g., private boxes inside an active workshop, missing inputs, full output,
/// low food/medkits, unpaid wages, or missing residents).
/// </summary>
public sealed record TownHealthAlert(
    HealthSeverity Severity,
    string Summary,
    string Detail,
    string ActionTab = "",
    string ActionArg = "");

/// <summary>
/// What a town resident is actually doing right now (shown in Residents -> People instead of only Working / Idle).
/// </summary>
public enum ResidentActivityKind : byte
{
    Idle = 0,
    Working = 1,
    Eating = 2,
    Resting = 3,
    OffShift = 4,
    Unloading = 5,
    Healing = 6,
    Combat = 7,
    Stalled = 8,
    Away = 9,
}

/// <summary>
/// Pure inputs for town health threshold checks, separated for direct deterministic unit testing.
/// </summary>
internal readonly record struct TownHealthMetrics(
    int Residents,
    int OrganicResidents,
    int RoboticResidents,
    int AwayResidents,
    int EnslavedResidents,
    int UnpaidResidents,
    int TownStockBoxes,
    int FoodUnits,
    int FoodKeptPerResident,
    int FirstAidKits,
    int RobotRepairKits,
    int Slaves,
    int Jailors,
    int UnsentencedPrisoners,
    bool HasSteward,
    bool OpenRecruitment,
    int Cap,
    int HomesCount,
    int FreeBeds,
    int PrivateWorkshopBoxes,
    string PrivateWorkshopNames,
    int UnpoweredMachines,
    string UnpoweredNames,
    int FullOutputMachines,
    string FullOutputNames,
    int MissingInputMachines,
    string MissingInputDetail,
    int ReachFailCount,
    string ReachFailNames,
    bool OutpostClosedToPublic = false,
    int PrivatePublicBuildings = 0,
    string PrivatePublicBuildingNames = "",
    bool CanBuyFoodInHostCity = false);

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Evaluates town health alerts from measured metrics in deterministic priority order (Blockers first, then Warnings, then Info).
    /// Pure static helper so unit tests verify every threshold and severity directly.
    /// </summary>
    internal static List<TownHealthAlert> BuildHealthAlertList(in TownHealthMetrics m)
    {
        var alerts = new List<TownHealthAlert>();

        if (m.AwayResidents > 0)
        {
            string summary = m.EnslavedResidents > 0
                ? FiefdomText.Plural("{1} resident enslaved or missing", "{1} residents enslaved or missing", m.AwayResidents, m.AwayResidents)
                : FiefdomText.Plural("{1} resident missing from town", "{1} residents missing from town", m.AwayResidents, m.AwayResidents);
            string detail = FiefdomText.T("Job slots stay reserved until you unassign or evict them on the Residents tab.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Blocker, summary, detail, FiefdomWindow.ResidentsTab, "jump-missing"));
        }

        if (m.UnpaidResidents > 0)
        {
            string summary = FiefdomText.Plural("{1} worker stopped (unpaid wages)", "{1} workers stopped (unpaid wages)", m.UnpaidResidents, m.UnpaidResidents);
            string detail = FiefdomText.T("Not enough cats at day change. Unpaid workers stop working and leave after three unpaid days.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Blocker, summary, detail, FiefdomWindow.ResidentsTab, "jump-stalled"));
        }

        if ((m.Residents > 0 || m.Slaves > 0) && m.TownStockBoxes == 0)
        {
            alerts.Add(new TownHealthAlert(
                HealthSeverity.Blocker,
                FiefdomText.T("No storage boxes marked as Town stock"),
                FiefdomText.T("Townspeople eat, haul, and work only from boxes marked Town stock (or inside a storehouse building). Select a storage box or building and mark it as Town stock."),
                FiefdomWindow.OverviewTab, ""));
        }

        if (m.OrganicResidents > 0 && m.TownStockBoxes > 0 && !m.CanBuyFoodInHostCity)
        {
            int targetFood = m.OrganicResidents * Math.Max(1, m.FoodKeptPerResident);
            if (m.FoodUnits <= 0)
            {
                alerts.Add(new TownHealthAlert(
                    HealthSeverity.Blocker,
                    FiefdomText.T("No food left in town stock"),
                    FiefdomText.T($"Townspeople have {m.FoodUnits} food units in town stock for {m.OrganicResidents} organic residents. Starving residents stop working and leave town."),
                    FiefdomWindow.OverviewTab, ""));
            }
            else if (m.FoodUnits < targetFood)
            {
                alerts.Add(new TownHealthAlert(
                    HealthSeverity.Warning,
                    FiefdomText.T($"Low food in town stock ({m.FoodUnits} units for {m.OrganicResidents} residents)"),
                    FiefdomText.T($"Below the reserve target of {targetFood} food units. Add food to town-stock containers or increase farm/cooking output."),
                    FiefdomWindow.OverviewTab, ""));
            }
        }

        if (m.PrivateWorkshopBoxes > 0)
        {
            string summary = FiefdomText.Plural(
                "{1} private box inside an active workshop",
                "{1} private boxes inside active workshops",
                m.PrivateWorkshopBoxes, m.PrivateWorkshopBoxes);
            string detail = FiefdomText.T($"Town workers cannot use private boxes inside: {m.PrivateWorkshopNames}. Mark the building as Town stock or flip the boxes inside.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Warning, summary, detail, FiefdomWindow.WorkTab, ""));
        }

        if (m.UnpoweredMachines > 0)
        {
            string summary = FiefdomText.Plural(
                "{1} staffed station has no power",
                "{1} staffed stations have no power",
                m.UnpoweredMachines, m.UnpoweredMachines);
            string detail = FiefdomText.T($"Check generators or batteries for: {m.UnpoweredNames}.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Warning, summary, detail, FiefdomWindow.WorkTab, ""));
        }

        if (m.FullOutputMachines > 0)
        {
            string summary = FiefdomText.Plural(
                "{1} staffed station has full output",
                "{1} staffed stations have full output",
                m.FullOutputMachines, m.FullOutputMachines);
            string detail = FiefdomText.T($"No matching town-stock storage has room for output from: {m.FullOutputNames}. Mark a matching storage box as Town stock.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Warning, summary, detail, FiefdomWindow.WorkTab, ""));
        }

        if (m.MissingInputMachines > 0)
        {
            string summary = FiefdomText.Plural(
                "{1} staffed station is missing input materials",
                "{1} staffed stations are missing input materials",
                m.MissingInputMachines, m.MissingInputMachines);
            string detail = FiefdomText.T($"Missing in town stock: {m.MissingInputDetail}.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Warning, summary, detail, FiefdomWindow.WorkTab, ""));
        }

        if (m.OrganicResidents > 0 && m.TownStockBoxes > 0 && m.FirstAidKits <= 0)
        {
            alerts.Add(new TownHealthAlert(
                HealthSeverity.Warning,
                FiefdomText.T("No first aid kits in town stock"),
                FiefdomText.T("Guards, medics, and residents have no spare first aid kits in town stock to resupply after fights."),
                FiefdomWindow.OverviewTab, ""));
        }

        if (m.RoboticResidents > 0 && m.TownStockBoxes > 0 && m.RobotRepairKits <= 0)
        {
            alerts.Add(new TownHealthAlert(
                HealthSeverity.Warning,
                FiefdomText.T("No robot repair kits in town stock"),
                FiefdomText.T($"Your town has {m.RoboticResidents} robotic residents or animals and 0 skeleton repair kits in town stock."),
                FiefdomWindow.OverviewTab, ""));
        }

        if (m.Slaves > 0 && m.Jailors <= 0)
        {
            alerts.Add(new TownHealthAlert(
                HealthSeverity.Warning,
                FiefdomText.Plural("{1} town slave with no jailor assigned", "{1} town slaves with no jailor assigned", m.Slaves, m.Slaves),
                FiefdomText.T("Assign a Jailor (or a custom job with Jailor duty) on the Work tab to feed caged slaves and handle escapes."),
                FiefdomWindow.WorkTab, ""));
        }

        if (m.ReachFailCount > 0)
        {
            string summary = FiefdomText.Plural(
                "{1} worker cannot reach a station or post",
                "{1} workers cannot reach a station or post",
                m.ReachFailCount, m.ReachFailCount);
            string detail = FiefdomText.T($"Repeated pathfinding failures for: {m.ReachFailNames}. Check locked doors, blocked stairs, or cramped furniture.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Warning, summary, detail, FiefdomWindow.ResidentsTab, "jump-stalled"));
        }

        if (m.OutpostClosedToPublic)
        {
            alerts.Add(new TownHealthAlert(
                HealthSeverity.Warning,
                FiefdomText.T("Outpost is closed to the public"),
                FiefdomText.T("This outpost has shops or a guest inn, but is set to Private. Switch the outpost panel to Public so travelers can visit, shop, and rent beds."),
                FiefdomWindow.OverviewTab, ""));
        }

        if (m.PrivatePublicBuildings > 0)
        {
            string summary = FiefdomText.Plural(
                "{1} shop or guest building is private or locked",
                "{1} shop or guest buildings are private or locked",
                m.PrivatePublicBuildings, m.PrivatePublicBuildings);
            string detail = FiefdomText.T($"Travelers cannot enter: {m.PrivatePublicBuildingNames}. Select the building, set it to Public, and keep a door unlocked.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Warning, summary, detail, FiefdomWindow.OverviewTab, ""));
        }

        if (m.OpenRecruitment && m.Residents < m.Cap && (m.HomesCount == 0 || m.FreeBeds <= 0))
        {
            string summary = m.HomesCount == 0
                ? FiefdomText.T("Recruitment is open, but no building is marked as a home")
                : FiefdomText.T("Recruitment is open, but no free beds remain");
            string detail = m.HomesCount == 0
                ? FiefdomText.T("Select a building with beds and set Lives here: Residents so arriving settlers can move in.")
                : FiefdomText.T("Build more beds in a residents' home or raise housing capacity so arriving settler groups fit.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Warning, summary, detail, FiefdomWindow.SettlersTab, ""));
        }

        if (m.UnsentencedPrisoners > 0 && !m.HasSteward)
        {
            string summary = FiefdomText.Plural(
                "{1} unsentenced prisoner waiting (no active steward)",
                "{1} unsentenced prisoners waiting (no active steward)",
                m.UnsentencedPrisoners, m.UnsentencedPrisoners);
            string detail = FiefdomText.T("Appoint a Steward on the Settlers tab or sentence prisoners manually under Residents -> Prisoners.");
            alerts.Add(new TownHealthAlert(HealthSeverity.Info, summary, detail, FiefdomWindow.ResidentsTab, "jump-prisoners"));
        }

        return alerts;
    }

    /// <summary>
    /// Formats an off-shift status string showing when the worker's next shift begins.
    /// </summary>
    internal static string FormatOffShiftActivity(Shift shift) => shift switch
    {
        Shift.Day => FiefdomText.T($"Off shift (until {DayShiftStarts:00}:00)"),
        Shift.Night => FiefdomText.T($"Off shift (until {NightShiftStarts:00}:00)"),
        _ => FiefdomText.T("Off shift"),
    };

    /// <summary>
    /// Collects the distinct item record ids currently present (quantity &gt; 0) across all town-stock containers of <paramref name="town"/>.
    /// </summary>
    HashSet<string> TownStockRecordSet(World world, PlayerTown town, out int stockBoxCount, out int foodUnits, out int firstAidKits, out int robotKits,
        out List<(Machine Box, Inventory Stock)> townStockBoxes)
    {
        var records = new HashSet<string>(StringComparer.Ordinal);
        stockBoxCount = 0;
        foodUnits = 0;
        firstAidKits = 0;
        robotKits = 0;
        townStockBoxes = [];

        foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
        {
            if (!StorageRecords.Contains(site.Record) || !IsTownStock(world, site)) continue;
            if (world.Machines.Find(site.Id) is not { Closed: false, Storage: { } stock } m) continue;
            stockBoxCount++;
            townStockBoxes.Add((m, stock));
            foreach (var item in stock.Items)
            {
                if (item.Quantity <= 0) continue;
                records.Add(item.Record);
                if (item.IsFood) foodUnits += item.Quantity;
                if (TownReserve.IsFirstAidKit(item)) firstAidKits += item.Quantity;
                if (TownReserve.IsRobotKit(item)) robotKits += item.Quantity;
            }
        }
        return records;
    }

    bool AnyTownStockCanStore(string record, List<(Machine Box, Inventory Stock)> boxes)
    {
        if (boxes.Count == 0 || _data.Items.Create(record, 1) is not { } sample) return false;
        foreach (var (box, stock) in boxes)
        {
            if (!box.Data.IsStorage) continue;
            if (box.Data.StorageLimit.Count > 0 && !box.Data.StorageLimit.Contains(record)) continue;
            if (box.Data.ItemTypeLimit != FcsRecordType.Item && box.Data.ItemTypeLimit != sample.Type) continue;
            if (stock.HasRoomFor(sample)) return true;
        }
        return false;
    }

    string DisplayItemName(string record) =>
        _data.Db.Find(record) is { Name.Length: > 0 } rec ? rec.Name : record;

    /// <summary>
    /// Checks whether a staffed machine at <paramref name="siteId"/> is currently stalled (no power, full output with nowhere to unload,
    /// or missing input material in both machine and town stock).
    /// </summary>
    bool TryDescribeMachineStall(World world, string siteId, HashSet<string> stockRecords, List<(Machine Box, Inventory Stock)> stockBoxes,
        out string reason, out bool isPower, out bool isFullOutput, out bool isMissingInput, out string missingItemName)
    {
        reason = "";
        isPower = false;
        isFullOutput = false;
        isMissingInput = false;
        missingItemName = "";

        if (string.IsNullOrEmpty(siteId) || world.Machines.Find(siteId) is not { } m) return false;
        if (m.Data.IsStorageBuilding || m.Data.Function == ShopCounterFunction) return false;

        if (m.Data.IsConsumer && (!m.HasPower || (m.Demand > 0f && m.Power <= 0.01f)))
        {
            isPower = true;
            reason = FiefdomText.T("Waiting for power");
            return true;
        }

        if (m.Output is { Full: true } mo)
        {
            if (!AnyTownStockCanStore(mo.Recipe.Item, stockBoxes))
            {
                isFullOutput = true;
                reason = FiefdomText.T("Output full (needs storage)");
                return true;
            }
        }
        else if (m.Craft is { Queue.Count: > 0, Done.Count: > 0 } craft && m.Status == 1)
        {
            if (!AnyTownStockCanStore(craft.Done[0].Record, stockBoxes))
            {
                isFullOutput = true;
                reason = FiefdomText.T("Output full (needs storage)");
                return true;
            }
        }

        if (m.Inputs.Length > 0 && m.Craft is not { Queue.Count: 0 })
        {
            foreach (var input in m.Inputs)
            {
                if (input.Idle || input.Rate <= 0f || input.Count > 0 || input.Level > 0.001f) continue;
                if (!stockRecords.Contains(input.Item))
                {
                    isMissingInput = true;
                    missingItemName = DisplayItemName(input.Item);
                    reason = FiefdomText.T($"Waiting on {missingItemName}");
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the full list of plain-English town health diagnostics for <paramref name="town"/>.
    /// Runs only when building <see cref="TownView"/> (never per-tick).
    /// </summary>
    List<TownHealthAlert> BuildTownHealthAlerts(World world, PlayerTown town, TownState state, int residents, int freeBeds, int homesCount,
        IReadOnlyList<PersonLine> people, HashSet<string> stockRecords, int stockBoxCount, int foodUnits, int firstAidKits, int robotKits,
        List<(Machine Box, Inventory Stock)> stockBoxes)
    {
        var table = world.Characters;
        int organic = 0, robotic = 0, away = 0, enslaved = 0, unpaid = 0;
        var reachFailNames = new List<string>();

        foreach (var p in people)
        {
            if (p.Status != ResidentStatus.Normal)
            {
                away++;
                if (p.Status == ResidentStatus.Enslaved) enslaved++;
            }
            if (_pay.TryGetValue(p.LastingId, out var pay) && StoppedUnpaid(p.LastingId, pay.Unpaid)) unpaid++;

            if (!p.Id.IsNone && table.TryResolveNext(p.Id, out int slot) && table.Next[slot].Alive && table.Cold(slot) is { } cold)
            {
                if (IsRobot(cold)) robotic++;
                else organic++;
            }

            if (p.Status == ResidentStatus.Normal && HasActiveReachFail(world, p.LastingId))
                reachFailNames.Add(p.Name);
        }

        // Count robotic town animals for robot repair kit warning
        foreach (var (aid, a) in _animals)
        {
            if (a.Town != state.Key) continue;
            var ac = world.LastingIds.Find(new LastingId(aid));
            if (!ac.IsNone && table.TryResolveNext(ac, out int aslot) && table.Cold(aslot) is { } acold && IsRoboticAnimal(acold))
                robotic++;
        }

        // Collect all staffed workstation / shop counter sites and their parent buildings (sorted for deterministic output)
        var staffedSites = new SortedSet<string>(StringComparer.Ordinal);
        var activeWorkBuildings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, h) in _holders)
        {
            if (h.Town != state.Key || h.Site.Length == 0) continue;
            staffedSites.Add(h.Site);
            if (world.Buildings.Find(h.Site) is { } hSite && ResolveCanonicalParentKey(world, hSite) is { Length: > 0 } parent)
                activeWorkBuildings.Add(parent);
        }
        foreach (var (cid, jid) in _customJobHolders)
        {
            if (!_residents.TryGetValue(cid, out var cr) || cr.Town != state.Key || !_customJobs.TryGetValue(jid, out var def)) continue;
            foreach (var d in def.Duties)
            {
                if (d.Kind is CustomDutyKind.OperateMachine or CustomDutyKind.ManTurret && d.Site.Length > 0)
                {
                    staffedSites.Add(d.Site);
                    if (world.Buildings.Find(d.Site) is { } dSite && ResolveCanonicalParentKey(world, dSite) is { Length: > 0 } parent)
                        activeWorkBuildings.Add(parent);
                }
            }
        }

        // Private storage boxes sitting inside active workshops
        int privateWorkshopBoxes = 0;
        var privateWorkshopBuildingNames = new SortedSet<string>(StringComparer.Ordinal);
        if (activeWorkBuildings.Count > 0)
        {
            foreach (var site in GetWorldIndex(world).ForTown(town.Number).CompleteSites)
            {
                if (!StorageRecords.Contains(site.Record) || IsTownStock(world, site) || IsDisposalBox(site.Id)) continue;
                if (ResolveCanonicalParentKey(world, site) is not { Length: > 0 } parent || !activeWorkBuildings.Contains(parent)) continue;
                privateWorkshopBoxes++;
                if (FindParentSiteOrShell(world, site) is { } parentSite)
                    privateWorkshopBuildingNames.Add(EngineHooks.SiteDisplayName(parentSite));
            }
        }

        // Check staffed stations for power, full output, and missing inputs
        int unpowered = 0, fullOutput = 0, missingInput = 0;
        var unpoweredNames = new List<string>();
        var fullOutputNames = new List<string>();
        var missingInputDetails = new List<string>();
        foreach (string siteId in staffedSites)
        {
            if (!TryDescribeMachineStall(world, siteId, stockRecords, stockBoxes, out _, out bool isPow, out bool isFull, out bool isMiss, out string itemName))
                continue;
            string sName = NameOfSite(world, siteId);
            if (isPow)
            {
                unpowered++;
                if (unpoweredNames.Count < 3) unpoweredNames.Add(sName);
            }
            else if (isFull)
            {
                fullOutput++;
                if (fullOutputNames.Count < 3) fullOutputNames.Add(sName);
            }
            else if (isMiss)
            {
                missingInput++;
                if (missingInputDetails.Count < 3) missingInputDetails.Add($"{itemName} ({sName})");
            }
        }

        // Count slaves, jailors (including custom-job jailors), and unsentenced prisoners
        int slaves = 0;
        foreach (var (_, sl) in _slaves) if (sl.Town == state.Key) slaves++;
        int jailors = 0;
        foreach (var (_, jt) in _jailors) if (jt == state.Key) jailors++;
        foreach (var (cid, jid) in _customJobHolders)
        {
            if (!_residents.TryGetValue(cid, out var cr) || cr.Town != state.Key || !_customJobs.TryGetValue(jid, out var def)) continue;
            if (def.Duties.Any(d => d.Kind == CustomDutyKind.Jailor)) jailors++;
        }

        int unsentenced = 0;
        foreach (var pr in PrisonerLines(world, town, state))
            if (pr.Sentence == Sentence.None) unsentenced++;

        // Detect closed outpost / private or locked shop and guest buildings so players see why travelers stay away
        bool hasAnyShopOrInn = false;
        var privatePublicBuildingIds = new HashSet<string>(StringComparer.Ordinal);
        var privatePublicBuildingNames = new List<string>();
        void NotePrivatePublic(BuildSite host)
        {
            if (privatePublicBuildingIds.Add(host.Id))
                privatePublicBuildingNames.Add(EngineHooks.SiteDisplayName(host));
        }
        foreach (var (id, rules) in _rules)
        {
            if ((rules & BuildingRule.Guests) == 0) continue;
            if (FindSiteOrShell(world, id) is not { Complete: true, Destroyed: false, Ruined: false } gb || TownOf(world, gb) != town.Number) continue;
            hasAnyShopOrInn = true;
            if (!IsBuildingAccessibleToVisitors(world, gb)) NotePrivatePublic(gb);
        }
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (m.Data.Function != ShopCounterFunction) continue;
            bool staffedOrStocked = (m.Storage is { Items.Count: > 0 }) || MerchantOf(world, site.Id).HasValue;
            if (!staffedOrStocked) continue;
            hasAnyShopOrInn = true;
            if (site.Parent is not null
                && FindParentSiteOrShell(world, site) is { Complete: true, Destroyed: false, Ruined: false } host
                && !IsBuildingAccessibleToVisitors(world, host))
                NotePrivatePublic(host);
        }
        privatePublicBuildingNames.Sort(StringComparer.OrdinalIgnoreCase);

        var metrics = new TownHealthMetrics(
            Residents: residents,
            OrganicResidents: organic,
            RoboticResidents: robotic,
            AwayResidents: away,
            EnslavedResidents: enslaved,
            UnpaidResidents: unpaid,
            TownStockBoxes: stockBoxCount,
            FoodUnits: foodUnits,
            FoodKeptPerResident: FiefdomSettings.Current.FoodKeptPerResident,
            FirstAidKits: firstAidKits,
            RobotRepairKits: robotKits,
            Slaves: slaves,
            Jailors: jailors,
            UnsentencedPrisoners: unsentenced,
            HasSteward: StewardHere(world, town, state) is not null,
            OpenRecruitment: state.Open,
            Cap: state.Cap,
            HomesCount: homesCount,
            FreeBeds: freeBeds,
            PrivateWorkshopBoxes: privateWorkshopBoxes,
            PrivateWorkshopNames: JoinSample(privateWorkshopBuildingNames, privateWorkshopBoxes),
            UnpoweredMachines: unpowered,
            UnpoweredNames: JoinSample(unpoweredNames, unpowered),
            FullOutputMachines: fullOutput,
            FullOutputNames: JoinSample(fullOutputNames, fullOutput),
            MissingInputMachines: missingInput,
            MissingInputDetail: JoinSample(missingInputDetails, missingInput),
            ReachFailCount: reachFailNames.Count,
            ReachFailNames: JoinSample(reachFailNames, reachFailNames.Count),
            OutpostClosedToPublic: !IsCityProperty(town) && hasAnyShopOrInn && !town.Public,
            PrivatePublicBuildings: privatePublicBuildingIds.Count,
            PrivatePublicBuildingNames: JoinSample(privatePublicBuildingNames, privatePublicBuildingIds.Count),
            CanBuyFoodInHostCity: IsCityProperty(town) && state.LocalResidentLife && OpenNpcCityFoodShops(world, town).Count > 0);

        return BuildHealthAlertList(in metrics);
    }

    static string JoinSample(IEnumerable<string> names, int totalCount)
    {
        var list = names.Take(3).ToList();
        if (list.Count == 0) return "";
        int extra = totalCount - list.Count;
        return extra > 0 ? $"{string.Join(", ", list)} (+{extra} more)" : string.Join(", ", list);
    }

    /// <summary>
    /// Computes what resident <paramref name="id"/> is doing right now and why they may have stepped off their assigned post.
    /// </summary>
    (ResidentActivityKind Kind, string Text) DescribeResidentActivity(
        World world,
        PlayerTown town,
        TownState state,
        ulong id,
        CharacterId c,
        ResidentStatus status,
        HashSet<string> stockRecords,
        List<(Machine Box, Inventory Stock)> stockBoxes)
    {
        if (status != ResidentStatus.Normal)
        {
            return status switch
            {
                ResidentStatus.Enslaved => (ResidentActivityKind.Away, FiefdomText.T("Enslaved")),
                ResidentStatus.Captured => (ResidentActivityKind.Away, FiefdomText.T("Captured")),
                _ => (ResidentActivityKind.Away, FiefdomText.T("Missing")),
            };
        }

        if (_relocations.TryGetValue(id, out var rel))
        {
            string destName = rel.Returning
                ? (FindTown(world, rel.OriginTown)?.Name ?? rel.OriginTown)
                : (FindTown(world, rel.DestTown)?.Name ?? rel.DestTown);
            return (ResidentActivityKind.Working, rel.Returning
                ? FiefdomText.T($"Returning to {destName}")
                : FiefdomText.T($"Relocating to {destName}"));
        }

        var table = world.Characters;
        if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { } cold)
            return (ResidentActivityKind.Idle, FiefdomText.T("Unloaded"));

        // Combat & musters take top priority
        if (cold.InCombat)
            return (ResidentActivityKind.Combat, FiefdomText.T("Fighting"));
        if (_musterActive.ContainsKey(c))
            return (ResidentActivityKind.Combat, FiefdomText.T("Holding muster post"));
        if (_hunts.ContainsKey(c))
            return (ResidentActivityKind.Combat, FiefdomText.T("Chasing intruder"));
        if (_executions.ContainsKey(id))
            return (ResidentActivityKind.Combat, FiefdomText.T("Carrying out execution"));

        // Medical / healing states
        if (cold.Medical?.Incapacitated == true)
            return (ResidentActivityKind.Healing, FiefdomText.T("Unconscious"));
        if (_bedHealing.ContainsKey(id))
            return (ResidentActivityKind.Healing, FiefdomText.T("Healing in bed"));
        if (_treating.ContainsKey(id))
            return (ResidentActivityKind.Healing, FiefdomText.T("Treating wounded"));
        if (_kitTrips.ContainsKey(id))
            return (ResidentActivityKind.Healing, _kitTripIsRobot.Contains(id) ? FiefdomText.T("Fetching repair kit") : FiefdomText.T("Fetching first aid kit"));

        // Unpaid stop
        var pay = _pay.GetValueOrDefault(id);
        if (pay is not null && StoppedUnpaid(id, pay.Unpaid))
            return (ResidentActivityKind.Stalled, FiefdomText.T("Stopped (unpaid)"));

        // Eating / hungry break (including City Property residents walking to an NPC shop to buy a meal)
        if (_npcMealWalks.TryGetValue(id, out var mealWalk))
            return (ResidentActivityKind.Eating, FiefdomText.T($"Buying food at {mealWalk.ShopName}"));
        var task = cold.Running?.Row ?? default;
        if ((pay?.Eating ?? false) || task is TaskType.AquireFoodAtHomebase or TaskType.GrabOneFood)
            return (ResidentActivityKind.Eating, FiefdomText.T("Getting food"));

        // Excess-item unloading
        if (_unloadRounds.ContainsKey(id))
            return (ResidentActivityKind.Unloading, FiefdomText.T("Offloading extra items"));

        // Item furnace incineration
        if (_incinerateRounds.TryGetValue(id, out var incRound))
            return (ResidentActivityKind.Working, incRound.EmptyingOutput ? FiefdomText.T("Emptying furnace") : FiefdomText.T("Incinerating items"));

        // Active reach failure checks
        if (HasActiveReachFail(world, id))
            return (ResidentActivityKind.Stalled, FiefdomText.T("Cannot reach station"));

        // Check role-specific shift, stalls, and active tasks
        var role = RoleOf(id);
        switch (role)
        {
            case TownRole.Post when _holders.TryGetValue(id, out var h):
            {
                if (!OnShiftFor(world, id, h.Shift, world.GameHours, healthyAndFed: true))
                    return (ResidentActivityKind.OffShift, FormatOffShiftActivity(h.Shift));
                if (IsMerchant(world, h))
                    return (ResidentActivityKind.Working, _trips.ContainsKey(id) ? FiefdomText.T("Restocking shop") : FiefdomText.T("Tending shop counter"));
                if (h.Site.Length > 0 && TryDescribeMachineStall(world, h.Site, stockRecords, stockBoxes, out string stallReason, out _, out _, out _, out _))
                    return (ResidentActivityKind.Stalled, stallReason);
                if (task is TaskType.OperateMachinery or TaskType.OperateAutomaticMachinery or TaskType.OperateStorage or TaskType.UseTurret or TaskType.ManATurret or TaskType.ManATurretPlayerJob)
                    return (ResidentActivityKind.Working, FiefdomText.T($"Working at {NameOfSite(world, h.Site)}"));
                if (task == (TaskType)StandPostRow || _cosmeticWalking.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T($"At {NameOfSite(world, h.Site)}"));
                return (ResidentActivityKind.Working, FiefdomText.T($"Heading to {NameOfSite(world, h.Site)}"));
            }
            case TownRole.Porter:
            {
                if (_rounds.TryGetValue(id, out var round))
                {
                    if (round.GroundId != 0 || round.TidyBox is not null)
                        return (ResidentActivityKind.Working, FiefdomText.T("Tidying ground items"));
                    if (round.SupplyBox is not null)
                        return (ResidentActivityKind.Working, FiefdomText.T("Supplying armory"));
                    return (ResidentActivityKind.Working, FiefdomText.T("Delivering meals"));
                }
                if (task is TaskType.OperateStorage or TaskType.OperateAutomaticMachinery)
                    return (ResidentActivityKind.Working, FiefdomText.T("Hauling town supplies"));
                if (task is (TaskType)RestRow or (TaskType)IdleRestRow)
                    return (ResidentActivityKind.Resting, FiefdomText.T("Resting"));
                return (ResidentActivityKind.Working, FiefdomText.T("Hauling around town"));
            }
            case TownRole.Jailor:
            {
                if (_jailorRounds.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T("Feeding prisoners"));
                if (_captiveJobs.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T("Hauling captive"));
                return (ResidentActivityKind.Working, FiefdomText.T("Watching cages"));
            }
            case TownRole.BeastHandler:
            {
                if (_butcherRounds.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T("Butchering animals"));
                if (_handlerRounds.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T("Tending animals"));
                return (ResidentActivityKind.Working, FiefdomText.T("Watching town animals"));
            }
            case TownRole.Trader:
                return _traderTrips.TryGetValue(id, out var trip)
                    ? (ResidentActivityKind.Working, FiefdomText.T($"Caravan: {trip.Stage.ToString().ToLowerInvariant()}"))
                    : (ResidentActivityKind.Working, FiefdomText.T("At home (caravan)"));
            case TownRole.CaravanGuard:
                return (ResidentActivityKind.Working, FiefdomText.T("Escorting caravan"));
            case TownRole.PatrolLeader:
            case TownRole.RoadGuard:
                return (ResidentActivityKind.Working, FiefdomText.T("Road patrol"));
            case TownRole.GateGuard:
            {
                var info = _gateGuards[id];
                var hours = HoursOf(state.Key, GateGuardLine + info.Gate);
                var shift = ShiftForGuardIndex(hours, id, state.Key, info.Gate);
                if (!OnShiftFor(world, id, shift, world.GameHours, healthyAndFed: true))
                    return (ResidentActivityKind.OffShift, FormatOffShiftActivity(shift));
                return (ResidentActivityKind.Working, FiefdomText.T($"Guarding {NameOfSite(world, info.Gate)}"));
            }
            case TownRole.Guard:
            {
                var hours = HoursOf(state.Key, PatrolGuardLine + state.Key);
                var shift = ShiftForPatrolGuardIndex(hours, id, state.Key);
                if (!OnShiftFor(world, id, shift, world.GameHours, healthyAndFed: true))
                    return (ResidentActivityKind.OffShift, FormatOffShiftActivity(shift));
                return (ResidentActivityKind.Working, FiefdomText.T("Patrolling town"));
            }
            case TownRole.Steward:
                return (ResidentActivityKind.Working, FiefdomText.T("Stewarding town"));
            case TownRole.CustomJob when CustomJobOf(id) is { } def:
            {
                var shift = CustomJobShiftOf(def, id);
                if (!OnShiftFor(world, id, shift, world.GameHours, healthyAndFed: true))
                    return (ResidentActivityKind.OffShift, FormatOffShiftActivity(shift));
                if (_butcherRounds.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T("Butchering animals"));
                if (_rounds.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T("Hauling / tidying"));
                if (_jailorRounds.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T("Tending prisoners"));
                if (_handlerRounds.ContainsKey(id))
                    return (ResidentActivityKind.Working, FiefdomText.T("Tending animals"));
                if (task is (TaskType)RestRow or (TaskType)IdleRestRow)
                    return (ResidentActivityKind.Resting, FiefdomText.T("Resting"));
                // Check if all specific machine duties in this custom job are stalled
                foreach (var d in def.Duties)
                {
                    if (d.Kind == CustomDutyKind.OperateMachine && d.Site.Length > 0
                        && TryDescribeMachineStall(world, d.Site, stockRecords, stockBoxes, out string cjStall, out _, out _, out _, out _))
                    {
                        if (task is not (TaskType.OperateMachinery or TaskType.OperateAutomaticMachinery or TaskType.OperateStorage or TaskType.UseTurret or TaskType.ManATurret or TaskType.ManATurretPlayerJob))
                            return (ResidentActivityKind.Stalled, cjStall);
                    }
                }
                return (ResidentActivityKind.Working, FiefdomText.T($"Working: {def.Name}"));
            }
        }

        // Unassigned residents
        if (task is (TaskType)RestRow or (TaskType)IdleRestRow or TaskType.Rest or TaskType.UseBed or TaskType.SitAround)
            return (ResidentActivityKind.Resting, FiefdomText.T("Resting"));
        return (ResidentActivityKind.Idle, FiefdomText.T("Idle (no post)"));
    }

    bool HasActiveReachFail(World world, ulong id) =>
        (_merchantWalkRetry.TryGetValue(id, out long mRetry) && mRetry > world.Tick)
        || (_gateRetry.TryGetValue(id, out long gRetry) && gRetry > world.Tick);

    Shift ShiftForPatrolGuardIndex(Hours hours, ulong id, string townKey)
    {
        if (hours == Hours.Day) return Shift.Day;
        if (hours == Hours.Night) return Shift.Night;
        if (hours != Hours.TwoShifts) return Shift.Always;
        int idx = 0;
        foreach (var (gid, tKey) in _patrolGuards)
        {
            if (tKey != townKey) continue;
            if (gid == id) return idx % 2 == 0 ? Shift.Day : Shift.Night;
            idx++;
        }
        return Shift.Always;
    }

    Shift ShiftForGuardIndex(Hours hours, ulong id, string townKey, string gateId)
    {
        if (hours == Hours.Day) return Shift.Day;
        if (hours == Hours.Night) return Shift.Night;
        if (hours != Hours.TwoShifts) return Shift.Always;
        int idx = 0;
        foreach (var (gid, info) in _gateGuards)
        {
            if (info.Town != townKey || info.Gate != gateId) continue;
            if (gid == id) return idx % 2 == 0 ? Shift.Day : Shift.Night;
            idx++;
        }
        return Shift.Always;
    }
}
