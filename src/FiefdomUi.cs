using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// Fiefdom's interface. One line on the outpost panel: "Make a town" on an outpost that is not one, "Town window" on one that is, which opens the
/// Fiefdom window with five tabs: Overview, Work, Residents, Settlers (including allowed races), and Policies. On the panel of a selected building
/// in a Fiefdom town, two buttons switch its rules (residents live here; every box inside is town stock); on a storage box's panel, one button
/// switches it between town stock and the player's own. A notice at the top of the screen asks about a group waiting at a town while the window is
/// closed. Right-clicking one of the player's characters in a town offers Make steward (or Stop being steward), and a resident offers Evict, which
/// asks first. Everything here runs on the interface's thread: it reads only <see cref="FiefdomSystem.View"/> and the contexts it is given, and
/// changes the world only by queueing commands. Other code mods may reshape the window (its tabs and any of its nodes) and the building buttons
/// through <see cref="FiefdomWindow"/>; with no hook registered, all of it is built exactly as described here.
/// </summary>
sealed class FiefdomUi : IUiExtension
{
    #region Interface scale

    /// <summary>
    /// The game's interface scale (the screen's height over 1080, times the player's Interface scale setting), read once a frame. The game
    /// draws a mod's text at least this many times its 1080-line size, but places the mod's controls in plain screen pixels, so Fiefdom's
    /// window, laid out for a 1080-line screen at 100%, multiplies its own sizes by it to keep every box as large as its text.
    /// </summary>
    internal static float UiScale { get; set; } = 1f;

    /// <summary>
    /// The scale Fiefdom's layout is drawn at: the interface scale, never below 1 (below 1 the game's text does not shrink with it).
    /// </summary>
    internal static float G => float.IsFinite(UiScale) ? Math.Max(1f, UiScale) : 1f;

    /// <summary>
    /// A length laid out for a 1080-line screen, at the drawn scale: its pixels scaled, its share of the parent kept.
    /// </summary>
    static UiLength Sc(UiLength length) => new(length.Pixels * G, length.Fraction);

    /// <summary>
    /// <paramref name="pixels"/> laid out for a 1080-line screen, at the drawn scale.
    /// </summary>
    internal static float Px(float pixels) => pixels * G;

    /// <summary>
    /// A placement laid out for a 1080-line screen (the same arguments as <see cref="UiPlacement"/>'s), at the drawn scale.
    /// </summary>
    internal static UiPlacement P(UiLength Width, UiLength Height, UiLength Left = default, UiLength Top = default, UiLength? Right = null,
        UiLength? Bottom = null) => new(Sc(Width), Sc(Height), Sc(Left), Sc(Top), Right is { } r ? Sc(r) : null, Bottom is { } b ? Sc(b) : null);

    /// <summary>
    /// The screen in layout units (pixels of a 1080-line screen at 100%).
    /// </summary>
    static UiRect LayoutView(UiFrameContext frame) => new(0, 0, frame.Viewport.Width / G, frame.Viewport.Height / G);

    #endregion

    #region Open windows

    /// <summary>
    /// The open Fiefdom window: the town it shows.
    /// </summary>
    sealed record Window(int Town);

    /// <summary>
    /// The eviction waiting for the player's yes: the resident, their name and their town's.
    /// </summary>
    sealed record Confirm(CharacterId Character, string Name, string Town);

    /// <summary>
    /// The open window and its tab (by tab id, so it holds when the window hooks reorder the tabs), and the eviction asked about; null when closed.
    /// Set and read on the interface's thread.
    /// </summary>
    static Window? s_window;
    static string s_tabId = FiefdomWindow.OverviewTab;
    static Confirm? s_confirm;

    /// <summary>
    /// The five top-level tabs' names, and their ids in the same order.
    /// </summary>
    static readonly string[] Tabs = ["Overview", "Work", "Residents", "Settlers", "Policies"];
    static readonly string[] TabIds =
        [FiefdomWindow.OverviewTab, FiefdomWindow.WorkTab, FiefdomWindow.ResidentsTab, FiefdomWindow.SettlersTab, FiefdomWindow.PoliciesTab];

    /// <summary>
    /// Work tab state: search query, occupancy filter (0 All, 1 Open, 2 Assigned), sort mode (0 By Type, 1 Alphabetical, 2 By Building),
    /// category filter (0 All, 1 Production, 2 Shops, 3 Defense, 4 Town Roles, 5 Animals), selected work line key, and whether the inline
    /// "Assign by name" picker is expanded.
    /// </summary>
    static string s_workSearch = "";
    static int s_workFilter;
    static int s_workSort;
    static int s_workCat;
    static string? s_line;
    static bool s_picking;
    static bool s_creatingCustomJob;
    static string s_newCustomName = "";
    static string s_newCustomBaseline = "";
    static bool s_cjAddingDuty;

    /// <summary>
    /// Residents tab state: sub-tab (0 People, 1 Homes, 2 Animals, 3 Slaves, 4 Prisoners), search query, and status filter (0 All, 1 Working,
    /// 2 Idle).
    /// </summary>
    static int s_resSubTab;
    static string s_resSearch = "";
    static int s_resFilter;
    static string? s_bedPickSite;

    /// <summary>
    /// Policies tab state: search query for the races or factions seen near town, and which of the two lists shows.
    /// </summary>
    static string s_policySearch = "";
    static bool s_policyFactions;

    /// <summary>
    /// Live text-box drafts for job title editors (keyed by title key), so typing is responsive even while paused and spaces are preserved mid-word.
    /// </summary>
    static readonly Dictionary<string, JobTitle> s_titleDrafts = new(StringComparer.Ordinal);
    static bool s_editCaptainTitle;

    static readonly string[] WorkCategoryNames = ["All", "Production", "Shops", "Defense", "Town Roles", "Animals", "Custom"];
    static readonly string[] WorkSortLabels = ["Sort: By Type", "Sort: A to Z", "Sort: By Building"];

    /// <summary>
    /// The extension's id (its registrations' prefix).
    /// </summary>
    public string Id => FiefdomSystem.ModId;

    #endregion

    #region Registration

    /// <summary>
    /// The text colours: the game's panel ink, a dimmer one for notes, the lit button's gold, and subtle status colours.
    /// </summary>
    static readonly Vector4 Ink = new(0.86f, 0.82f, 0.71f, 1),
        Dim = new(0.62f, 0.59f, 0.52f, 1),
        Lit = new(1f, 0.85f, 0.45f, 1),
        Good = new(0.56f, 0.79f, 0.48f, 1),
        Bad = new(0.88f, 0.51f, 0.46f, 1);

    const string HexInk = "#DBD1B5", HexBright = "#F2E6C8", HexDim = "#9C937E", HexGold = "#FFD973", HexGood = "#8EC97A", HexBad = "#E08275";

    /// <summary>
    /// The style and action keys, and the node ids.
    /// </summary>
    sealed record Keys(
        string Panel, string Card, string HeaderBar, string Pill, string GroupHead, string NoticeBar,
        string RowEven, string RowOdd, string RowSelected, string RowBtn, string RowBtnSelected,
        string Title, string TitleLeft, string CardTitle, string Text, string RightText, string LitText, string CenterText, string Note,
        string Button, string Chosen, string Small, string SmallChosen, string Danger,
        string Input, string Backdrop, string GoldAccent,
        string Do, string TextAction, Func<string, string> Node);

    /// <summary>
    /// Registers the panel line, the building buttons, the right-click rows, the display-only title hook, the styles, the actions and the overlay's windows.
    /// </summary>
    public void Register(UiRegistration registration)
    {
        registration.AddTownPanelLines(TownLines);
        registration.AddBuildingActions(BuildingButtons);
        registration.AddCharacterMenuVerbs(MenuRows);
        registration.AddText(FiefdomSystem.FormatShownText);
        FiefdomSystem.BindTextRefresh(registration.RefreshText);
        EngineHooks.RegisterMapMarkerFilter(registration);

        var buttonStyle = new UiStyle { Skin = "Kenshi_Button1Skin", Text = Ink, TextAlign = "Center", FontName = "Kenshi_PaintedTextFont_Medium" };
        var smallBtn = buttonStyle with { FontName = "Kenshi_StandardFont_Medium", TextScale = 0.86f };
        var keys = new Keys(
            Panel: registration.RegisterStyle("panel", new UiStyle { Skin = "Kenshi_FloatingPanelSkin", Background = new(0.10f, 0.09f, 0.08f, 0.96f), Text = Ink }),
            Card: registration.RegisterStyle("card", new UiStyle { Background = new(0.08f, 0.07f, 0.06f, 0.92f), Text = Ink }),
            HeaderBar: registration.RegisterStyle("header-bar", new UiStyle { Background = new(0.14f, 0.12f, 0.10f, 0.96f), Text = Ink }),
            Pill: registration.RegisterStyle("pill", new UiStyle { Background = new(0.08f, 0.07f, 0.06f, 0.92f), Text = Ink, TextAlign = "Center", TextScale = 0.85f }),
            GroupHead: registration.RegisterStyle("group-head", new UiStyle { Background = new(0.15f, 0.13f, 0.10f, 0.95f), Text = new(0.76f, 0.68f, 0.48f, 1), TextScale = 0.82f, TextPadding = new(8, 0, 8, 0) }),
            NoticeBar: registration.RegisterStyle("notice-bar", new UiStyle { Background = new(0.19f, 0.14f, 0.09f, 0.96f), Text = Ink }),
            RowEven: registration.RegisterStyle("row-even", new UiStyle { Background = new(0.10f, 0.09f, 0.07f, 0.85f), Text = Ink }),
            RowOdd: registration.RegisterStyle("row-odd", new UiStyle { Background = new(0.12f, 0.10f, 0.08f, 0.85f), Text = Ink }),
            RowSelected: registration.RegisterStyle("row-selected", new UiStyle { Background = new(0.20f, 0.16f, 0.11f, 0.96f), Text = Lit }),
            RowBtn: registration.RegisterStyle("row-btn", new UiStyle
            {
                Background = new(0, 0, 0, 0), Hover = new(0.22f, 0.18f, 0.14f, 0.55f), Active = new(0.26f, 0.21f, 0.15f, 0.70f),
                Text = Ink, TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f, TextPadding = new(8, 0, 4, 0),
            }),
            RowBtnSelected: registration.RegisterStyle("row-btn-sel", new UiStyle
            {
                Background = new(0, 0, 0, 0), Hover = new(0.24f, 0.19f, 0.13f, 0.55f), Active = new(0.28f, 0.22f, 0.15f, 0.70f),
                Text = Lit, TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f, TextPadding = new(8, 0, 4, 0),
            }),
            Title: registration.RegisterStyle("title", new UiStyle { Text = Ink, TextAlign = "Center", FontName = "Kenshi_StandardFont_Medium" }),
            TitleLeft: registration.RegisterStyle("title-left", new UiStyle { Text = new(0.95f, 0.89f, 0.75f, 1), TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 1.08f }),
            CardTitle: registration.RegisterStyle("card-title", new UiStyle { Text = new(0.76f, 0.70f, 0.57f, 1), TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.85f }),
            Text: registration.RegisterStyle("text", new UiStyle { Text = Ink, TextScale = 0.90f }),
            RightText: registration.RegisterStyle("right-text", new UiStyle { Text = Ink, TextAlign = "Right VCenter", TextScale = 0.90f }),
            LitText: registration.RegisterStyle("lit-text", new UiStyle { Text = Lit, FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f }),
            CenterText: registration.RegisterStyle("center-text", new UiStyle { Text = Ink, TextAlign = "Center", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.88f }),
            Note: registration.RegisterStyle("note", new UiStyle { Text = Dim, TextScale = 0.85f }),
            Button: registration.RegisterStyle("button", buttonStyle),
            Chosen: registration.RegisterStyle("chosen", buttonStyle with { Text = Lit }),
            Small: registration.RegisterStyle("small", smallBtn),
            SmallChosen: registration.RegisterStyle("small-chosen", smallBtn with { Text = Lit }),
            Danger: registration.RegisterStyle("danger", smallBtn with { Text = Bad }),
            Input: registration.RegisterStyle("input", new UiStyle { Skin = "Kenshi_EditBox", Background = new(0.05f, 0.045f, 0.04f, 0.95f), Text = Ink, FontName = "Kenshi_StandardFont_Medium", TextScale = 0.88f }),
            Backdrop: registration.RegisterStyle("backdrop", new UiStyle()),
            GoldAccent: registration.RegisterStyle("gold-accent", new UiStyle { Background = Lit }),
            Do: registration.RegisterAction("do", c => Do(c.Argument)),
            TextAction: registration.RegisterAction("text", c => OnText(c.Argument, c.Text)),
            Node: registration.Key);
        FiefdomWindow.Styles = new FiefdomStyles
        {
            Panel = keys.Panel, Card = keys.Card, HeaderBar = keys.HeaderBar, Pill = keys.Pill, GroupHead = keys.GroupHead, NoticeBar = keys.NoticeBar,
            RowEven = keys.RowEven, RowOdd = keys.RowOdd, RowSelected = keys.RowSelected, RowButton = keys.RowBtn, RowButtonSelected = keys.RowBtnSelected,
            Title = keys.Title, TitleLeft = keys.TitleLeft, CardTitle = keys.CardTitle, Text = keys.Text, RightText = keys.RightText,
            LitText = keys.LitText, CenterText = keys.CenterText, Note = keys.Note, Button = keys.Button, Chosen = keys.Chosen, Small = keys.Small,
            SmallChosen = keys.SmallChosen, Danger = keys.Danger, Input = keys.Input, Backdrop = keys.Backdrop, GoldAccent = keys.GoldAccent,
        };

        registration.Contribute(UiSlots.Overlay, frame => BuildConfirm(frame, keys), order: 1003);
        registration.Contribute(UiSlots.Overlay, frame => BuildHireTalk(frame, keys), order: 1002);
        registration.Contribute(UiSlots.Overlay, frame => BuildWindow(frame, keys), order: 1000);
        registration.Contribute(UiSlots.Overlay, frame => BuildNotice(frame, keys), order: 999);
    }

    /// <summary>
    /// Queues a command for the world at the tick now.
    /// </summary>
    static void Send(SimCommand command)
    {
        if (FiefdomSystem.Context is { } context) context.Enqueue(command with { Tick = context.Tick });
    }

    /// <summary>
    /// Escapes literal hash characters so dynamic names never accidentally start a MyGUI inline colour tag.
    /// </summary>
    static string Esc(string text) => text.IndexOf('#') >= 0 ? text.Replace("#", "##") : text;

    #endregion

    #region The outpost panel line

    /// <summary>
    /// The outpost panel's line: one line for every outpost of the player's, always the same shape.
    /// </summary>
    static IEnumerable<UiTownLine> TownLines(UiTownContext context)
    {
        if (!context.Owned) return [];

        int town = context.Town.Number;
        if (!FiefdomSystem.View.Towns.Contains(town))
        {
            const string makeTip = "Turn this outpost into a Fiefdom town. Nothing changes until you let residents live in a building and open it to settlers.";
            return [new UiTownLine("Fiefdom", "Make a town", makeTip, () => context.Enqueue(new SetTown(town, true) { Tick = context.Tick }))];
        }

        const string openTip = "Open the Fiefdom window: overview, work posts, residents, settlers and policies.";
        return [new UiTownLine("Fiefdom", "Town window", openTip, () => Open(town))];
    }

    /// <summary>
    /// Opens the window on a town, on its Overview tab.
    /// </summary>
    static void Open(int town)
    {
        s_window = new Window(town);
        s_tabId = FiefdomWindow.OverviewTab;
    }

    #endregion

    #region The building buttons

    /// <summary>
    /// The selected building's buttons as the panel shows them: Fiefdom's own, shaped by the window hooks when any is registered.
    /// </summary>
    static IEnumerable<UiBuildingAction> BuildingButtons(UiBuildingContext context)
    {
        var own = OwnBuildingButtons(context);
        return FiefdomWindow.HasHooks ? FiefdomWindow.ShapeBuildingButtons(context, own) : own;
    }

    /// <summary>
    /// The selected building's own Fiefdom buttons: its two rules for a building that can take rules, the storage mark for a storage box; nothing
    /// for anything else or anything outside a Fiefdom town.
    /// </summary>
    static IEnumerable<UiBuildingAction> OwnBuildingButtons(UiBuildingContext context)
    {
        var building = context.Building;
        var view = FiefdomSystem.View;
        if (!building.Owned || building.SiteId is not { } site || !view.SiteTown.ContainsKey(site)) return [];

        if (view.Shops.TryGetValue(site, out var shop)) return [ShopButton(shop)];
        if (view.Beds.TryGetValue(site, out var bed)) return BedButtons(context, bed);
        if (view.Marks.TryGetValue(site, out var mark)) return [MarkButton(context, site, mark)];
        if (view.CosmeticEligible.Contains(site))
        {
            bool marked = view.CosmeticPosts.Contains(site);
            return
            [
                new UiBuildingAction(marked ? "Work post: Yes" : "Work post: No",
                    marked ? "This cosmetic furniture is a Fiefdom work post (staff it on the Work tab). Press to unmark it."
                        : "Mark this cosmetic furniture as a Fiefdom work post so a resident can be assigned to staff it.",
                    () => context.Enqueue(new SetCosmeticPost(site, !marked) { Tick = context.Tick })),
            ];
        }
        if (building.Record is not { } record || !FiefdomSystem.RuleRecords.Contains(record)) return [];

        var rules = view.Rules.GetValueOrDefault(site);
        bool home = (rules & BuildingRule.Residents) != 0, guards = (rules & BuildingRule.Guards) != 0,
            guests = (rules & BuildingRule.Guests) != 0, stock = (rules & BuildingRule.TownStock) != 0;
        var living = guests ? Living.Guests : guards ? Living.Guards : home ? Living.Residents : Living.Nobody;
        var next = (Living)(((int)living + 1) % 4);
        string tip = living switch
        {
            Living.Residents => "Settlers move in here, one per bed. Press to make it a guardhouse instead (once nobody lives here).",
            Living.Guards => "The town's guards live here, one per bed: choose who in the Fiefdom window's Work tab. Press to make it a guest inn (once the guards are off).",
            Living.Guests => "Visiting travellers rent beds here for the night when the building is open to the public. Press to house nobody.",
            _ => "Nobody the town places lives here. Press to let settlers move in, one per bed.",
        };
        string livingLabel = living switch
        {
            Living.Residents => "Residents",
            Living.Guards => "Guards",
            Living.Guests => "Guests",
            _ => "Nobody",
        };
        return
        [
            new UiBuildingAction($"Lives here: {livingLabel}", tip,
                () => context.Enqueue(new SetLiving(site, next) { Tick = context.Tick })),
            new UiBuildingAction(stock ? "Boxes inside: All town stock" : "Boxes inside: As marked",
                stock ? "Every storage box inside is town stock, whatever its own mark. Press to go by each box's own mark."
                    : "Each storage box inside keeps its own mark. Press to make every box inside town stock.",
                () => context.Enqueue(new SetRule(site, BuildingRule.TownStock, !stock) { Tick = context.Tick })),
        ];
    }

    /// <summary>
    /// The shop counter button: shows what this counter sells and who runs it, and opens the Fiefdom window straight to this counter on the Work tab.
    /// </summary>
    static UiBuildingAction ShopButton(CounterShopView shop)
    {
        string who = shop.MerchantName is { } name ? $"{name}, {shop.Purse:N0} cats" : "no merchant";
        string caption = $"Shop: {FiefdomSystem.GoodsSummary(shop.Sells)} ({who})";
        const string tip = "Open this shop counter's settings: choose what it sells, whether it buys town surplus, and assign its merchant.";
        return new UiBuildingAction(caption, tip, () =>
        {
            s_window = new Window(shop.Town);
            s_tabId = FiefdomWindow.WorkTab;
            s_workSearch = "";
            s_workFilter = 0;
            s_workCat = 0;
            s_line = FiefdomSystem.ShopLine + shop.Site;
            s_picking = false;
        });
    }

    /// <summary>
    /// The bed buttons: forbid or allow Fiefdom use on any bed, and open Residents -&gt; Homes focused on a regular bed to assign owners.
    /// </summary>
    static IEnumerable<UiBuildingAction> BedButtons(UiBuildingContext context, BedView bed)
    {
        var actions = new List<UiBuildingAction>(2)
        {
            new UiBuildingAction(
                bed.Forbidden ? "Bed: Forbidden" : "Bed: Allowed",
                bed.Forbidden
                    ? "Forbidden for Fiefdom use: excluded from town bed counts and blocked for townsfolk, guards, visitors, and town healing (your own squad can still use it). Any assignment pauses until allowed again. Press to allow."
                    : "Townsfolk, guards, visitors, and town healing may use this bed. Press to forbid Fiefdom use (your own squad can still use it).",
                () => context.Enqueue(new SetBedForbidden(bed.Site, !bed.Forbidden) { Tick = context.Tick })),
        };
        if (!bed.IsRepairBed)
        {
            string paused = bed.Forbidden ? " (paused)" : "";
            string ownerLabel = bed.Owners.Count == 0
                ? "Bed owner: Anyone"
                : bed.Owners.Count == 1
                    ? $"Bed owner: {bed.Owners[0].Name}{paused}"
                    : $"Bed owner: {bed.Owners[0].Name} +{bed.Owners.Count - 1}{paused}";
            actions.Add(new UiBuildingAction(
                ownerLabel,
                "Choose which town residents may use this bed (opens Residents -> Homes). Robots and animals cannot be assigned to regular beds.",
                () =>
                {
                    s_window = new Window(bed.Town);
                    s_tabId = FiefdomWindow.ResidentsTab;
                    s_resSubTab = 1; // Homes sub-tab
                    s_bedPickSite = bed.Site;
                }));
        }
        return actions;
    }

    /// <summary>
    /// The storage button: shows the box's mark and switches it, unless it stands in a building whose boxes are all town stock.
    /// </summary>
    static UiBuildingAction MarkButton(UiBuildingContext context, string site, StorageMark mark)
    {
        if (FiefdomSystem.View.InStorehouse.Contains(site))
            return new UiBuildingAction("Storage: Town stock (building)", "Every box in this building is town stock: change it on the building's own panel.", static () => { });

        var next = mark == StorageMark.TownStock ? StorageMark.KeepForMe : StorageMark.TownStock;
        string tip = mark == StorageMark.TownStock
            ? "Town stock: townspeople eat from it, fetch their machines' goods from it and put what they make in it; merchants stock their counters from it. Press to keep it for yourself."
            : "Kept for you: townspeople and guards never take from it or put anything in it. Press to make it town stock.";
        return new UiBuildingAction($"Storage: {Names.Of(mark)}", tip, () => context.Enqueue(new SetMark(site, next) { Tick = context.Tick }));
    }

    #endregion

    #region Right-click rows

    /// <summary>
    /// The rows on one of the player's characters: Evict on a resident; on anyone standing in a Fiefdom town, Make steward, or Stop being steward
    /// on the town's steward.
    /// </summary>
    static IEnumerable<UiMenuVerb> MenuRows(UiMenuContext context)
    {
        var target = context.Target;
        var view = FiefdomSystem.View;
        if (!target.IsPlayer)
        {
            if (view.Slaves.TryGetValue(target.Id, out int slaveTown))
            {
                var sid = target.Id;
                return
                [
                    new UiMenuVerb("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], sid) { Tick = 0 })),
                    new UiMenuVerb("Free slave", () => Send(new FreeTownSlave(slaveTown, sid) { Tick = 0 })),
                ];
            }
            return [];
        }

        var rows = new List<UiMenuVerb>();
        if (view.Animals.TryGetValue(target.Id, out var animalInfo))
        {
            var aid = target.Id;
            rows.Add(new UiMenuVerb("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], aid) { Tick = 0 })));
            if (animalInfo.FromPlayer)
                rows.Add(new UiMenuVerb("Rejoin squad", () => Send(new ReclaimAnimal(aid) { Tick = 0 })));
            rows.Add(new UiMenuVerb("Evict from town", () => Send(new EvictAnimal(aid) { Tick = 0 })));
            return rows;
        }
        if (view.Residents.TryGetValue(target.Id, out int home) && view.Details.TryGetValue(home, out var homeTown))
        {
            var tid = target.Id;
            rows.Add(new UiMenuVerb("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], tid) { Tick = 0 })));
            var who = new Confirm(target.Id, target.Name, homeTown.Name);
            rows.Add(new UiMenuVerb("Evict from town", () => s_confirm = who));
            if (view.Reclaimable.Contains(target.Id))
            {
                var rid = target.Id;
                rows.Add(new UiMenuVerb("Rejoin squad", () => Send(new ReclaimResident(rid) { Tick = 0 })));
            }
            else
            {
                var hid = target.Id;
                rows.Add(new UiMenuVerb("Talk / Hire into squad", () => Send(new StartHireTalk(CharacterId.None, hid) { Tick = 0 })));
            }
        }

        var at = new Vector2(target.Position.X, target.Position.Z);
        foreach (var area in view.Areas)
        {
            if (Vector2.Distance(at, area.Centre) > area.Radius) continue;

            int town = area.Town;
            var id = target.Id;
            if (view.Settleable.Contains(id))
                rows.Add(new UiMenuVerb("Settle in town", () => Send(new SettleMember(town, id) { Tick = 0 })));
            bool steward = view.Details.TryGetValue(town, out var detail) && detail.StewardId == id;
            if (steward)
                rows.Add(new UiMenuVerb("Stop being steward", () => Send(new AppointSteward(town, CharacterId.None) { Tick = 0 })));
            else if (!target.Animal && view.Residents.TryGetValue(id, out int livesIn) && livesIn == town)
                rows.Add(new UiMenuVerb("Make town steward", () => Send(new AppointSteward(town, id) { Tick = 0 })));
            bool captain = detail is not null && detail.CaptainId == id;
            if (captain)
                rows.Add(new UiMenuVerb("Stop being guard captain", () => Send(new AppointCaptain(town, CharacterId.None) { Tick = 0 })));
            else if (!target.Animal)
                rows.Add(new UiMenuVerb("Make guard captain", () => Send(new AppointCaptain(town, id) { Tick = 0 })));
            if (!target.Animal)
                rows.Add(new UiMenuVerb("Set as guard uniform", () => Send(new SetUniform(town, id) { Tick = 0 })));
            if (detail is { Uniform.Length: > 0 })
                rows.Add(new UiMenuVerb("Clear guard uniform", () => Send(new SetUniform(town, CharacterId.None) { Tick = 0 })));
            break;
        }
        return rows;
    }

    /// <summary>
    /// The eviction question: the resident's name, Evict and Cancel, over a clear backdrop that cancels it.
    /// </summary>
    static UiNode BuildConfirm(UiFrameContext frame, Keys keys)
    {
        if (s_confirm is not { } confirm) return new UiNode(keys.Node("confirm-backdrop")) { Visible = false };

        var sheet = new Sheet(keys, 460);
        sheet.Title("confirm-title", $"Evict {confirm.Name}?");
        sheet.Line("confirm-text", $"They leave {confirm.Town} and your faction for good, as a dismissed character does.", note: true);
        sheet.Buttons(("confirm-yes", "Evict", "evict", false), ("confirm-no", "Cancel", "cancel-evict", false));
        return sheet.Centred(LayoutView(frame), "confirm", keys.Do, "cancel-evict");
    }

    /// <summary>
    /// The townsperson hiring conversation panel: their spoken line, stat summary, and choices to hire or leave.
    /// </summary>
    static UiNode BuildHireTalk(UiFrameContext frame, Keys keys)
    {
        if (FiefdomSystem.View.HireTalk is not { } talk) return new UiNode(keys.Node("hire-backdrop")) { Visible = false };

        var sheet = new Sheet(keys, 560);
        sheet.Title("hire-title", $"{talk.Name} ({talk.Role})");
        sheet.Line("hire-line", $"\"{talk.Line}\"");
        if (talk.StatsSummary.Length > 0) sheet.Line("hire-stats", $"Skills: {talk.StatsSummary}", note: true);
        sheet.Line("hire-money", $"Your money: {talk.PlayerMoney:N0} cats", note: true);
        string acceptLabel = talk.Fee > 0
            ? (talk.CanAfford ? $"1. Here is {talk.Fee:N0} cats. Welcome to the squad." : $"1. Need {talk.Fee:N0} cats to hire")
            : "1. Welcome to the squad.";
        sheet.Buttons(("hire-accept", acceptLabel, "hire-accept", talk.CanAfford));
        sheet.Buttons(("hire-close", "2. Maybe another time.", "hire-close", false));
        return sheet.Centred(LayoutView(frame), "hire", keys.Do, "hire-close");
    }

    #endregion

    #region Actions

    /// <summary>
    /// Chooses the window's tab <paramref name="tabId"/> (a click on a tab button, or <see cref="FiefdomWindow.SelectTab"/>), closing the Work tab's
    /// name picker and title editors.
    /// </summary>
    internal static void SelectTab(string tabId)
    {
        s_tabId = tabId;
        s_picking = false;
        s_editCaptainTitle = false;
        s_titleDrafts.Clear();
    }

    /// <summary>
    /// The window's, the notice's and the question's buttons, by their argument.
    /// </summary>
    static void Do(string argument)
    {
        int colon = argument.IndexOf(':');
        string verb = colon < 0 ? argument : argument[..colon], value = colon < 0 ? "" : argument[(colon + 1)..];
        var window = s_window;
        var town = window is null ? null : FiefdomSystem.View.Details.GetValueOrDefault(window.Town);
        switch (verb)
        {
            case "tab":
                SelectTab(TabIds[Math.Clamp(Number(value), 0, Tabs.Length - 1)]);
                break;
            case "tab-id":
                SelectTab(value);
                break;
            case "group" when town is not null:
                var members = town.Races.Where(r => r.Group == value).ToList();
                bool block = members.Any(r => !r.Blocked);
                foreach (var r in members)
                    if (r.Blocked != block) Send(new SetRaceBlocked(town.Number, r.Id, block) { Tick = 0 });
                break;
            case "close":
                s_window = null;
                s_editCaptainTitle = false;
                s_titleDrafts.Clear();
                break;
            case "stop" when window is not null:
                s_window = null;
                Send(new SetTown(window.Town, false) { Tick = 0 });
                break;
            case "open" when town is not null:
                Send(new SetOpen(town.Number, !town.Open) { Tick = 0 });
                break;
            case "cap" when town is not null:
                Send(new SetCap(town.Number, town.Cap + Number(value)) { Tick = 0 });
                break;
            case "animal-cap" when town is not null:
                Send(new SetAnimalCap(town.Number, town.AnimalCap + Number(value)) { Tick = 0 });
                break;
            case "reclaim-animal" when town is not null && Pick(town.Animals, Number(value)) is { FromPlayer: true } settledAnimal:
                Send(new ReclaimAnimal(settledAnimal.Id) { Tick = 0 });
                break;
            case "add-animal" when town is not null && ActiveLine(town) is { } aLine && Pick(town.FreeAnimals, Number(value)) is { } pickAnimal:
                Send(new AddWorker(town.Number, aLine.Key, pickAnimal.Id) { Tick = 0 });
                s_picking = false;
                break;
            case "animal-off" when town is not null && ActiveLine(town) is { } aOffLine && Pick(aOffLine.Holders, Number(value)) is { } offAnimal:
                Send(new SetAnimalRole(town.Number, offAnimal.Id, AnimalRole.Free) { Tick = 0 });
                break;
            case "pace" when town is not null:
                Send(new SetPace(town.Number, (ArrivalPace)(((int)town.Pace + 1) % 3)) { Tick = 0 });
                break;
            case "harmed" when town is not null:
                Send(new SetAllowHarmed(town.Number, !town.AllowHarmed) { Tick = 0 });
                break;
            case "race" when town is not null && town.Races.FirstOrDefault(r => r.Id == value) is { } race:
                Send(new SetRaceBlocked(town.Number, race.Id, !race.Blocked) { Tick = 0 });
                break;
            case "steward-clear" when town is not null:
                Send(new AppointSteward(town.Number, CharacterId.None) { Tick = 0 });
                break;
            case "accept":
                Send(new AnswerGroup(Number(value), true) { Tick = 0 });
                break;
            case "refuse":
                Send(new AnswerGroup(Number(value), false) { Tick = 0 });
                break;
            case "show":
                Open(Number(value));
                s_tabId = FiefdomWindow.OverviewTab; // Overview pins waiting groups at the top
                break;
            case "evict" when s_confirm is { } confirm:
                s_confirm = null;
                Send(new EvictResident(confirm.Character) { Tick = 0 });
                break;
            case "cancel-evict":
                s_confirm = null;
                break;
            case "work-filter":
                s_workFilter = Math.Clamp(Number(value), 0, 2);
                break;
            case "work-sort":
                s_workSort = (s_workSort + 1) % 3;
                break;
            case "work-cat":
                s_workCat = Math.Clamp(Number(value), 0, WorkCategoryNames.Length - 1);
                break;
            case "clear-search":
                if (value == "work") s_workSearch = "";
                else if (value == "res") s_resSearch = "";
                else if (value == "policy") s_policySearch = "";
                break;
            case "res-sub":
                s_resSubTab = Math.Clamp(Number(value), 0, 5);
                break;
            case "policy-kind":
                s_policyFactions = value == "1";
                break;
            case "res-filter":
                s_resFilter = Math.Clamp(Number(value), 0, 2);
                break;
            case "work-idle" when town is not null:
                Send(new PutIdleToWork(town.Number) { Tick = 0 });
                break;
            case "hours" when town is not null && Pick(town.Lines, Number(value)) is { } cycled:
                Send(new SetLineHours(town.Number, cycled.Key, (Hours)(((int)cycled.Hours + 1) % 4)) { Tick = 0 });
                break;
            case "set-hours" when town is not null && ActiveLine(town) is { } shown:
                Send(new SetLineHours(town.Number, shown.Key, (Hours)Number(value)) { Tick = 0 });
                break;
            case "plus" when town is not null && Pick(town.Lines, Number(value)) is { } more:
                Send(new AddWorker(town.Number, more.Key, CharacterId.None) { Tick = 0 });
                break;
            case "minus" when town is not null && Pick(town.Lines, Number(value)) is { } fewer:
                Send(new RemoveWorker(town.Number, fewer.Key) { Tick = 0 });
                break;
            case "people" when town is not null && Pick(town.Lines, Number(value)) is { } opened:
                s_line = opened.Key;
                s_picking = false;
                s_creatingCustomJob = false;
                s_cjAddingDuty = false;
                s_editCaptainTitle = false;
                s_titleDrafts.Clear();
                break;
            case "cj-open-new":
                s_creatingCustomJob = !s_creatingCustomJob;
                if (s_creatingCustomJob)
                {
                    s_newCustomName = "";
                    s_newCustomBaseline = "";
                }
                break;
            case "cj-base":
                s_newCustomBaseline = value;
                if (string.IsNullOrWhiteSpace(s_newCustomName) && town is not null)
                {
                    var match = town.CustomJobBaselines.FirstOrDefault(b => b.Key == value);
                    if (match is not null && !string.IsNullOrEmpty(match.Key))
                    {
                        string lbl = match.Label.StartsWith("Copy: ", StringComparison.Ordinal) ? match.Label[6..]
                            : match.Label.StartsWith("Copy custom: ", StringComparison.Ordinal) ? match.Label[13..]
                            : match.Label;
                        int paren = lbl.IndexOf(" (", StringComparison.Ordinal);
                        s_newCustomName = paren > 0 ? lbl[..paren] : lbl;
                    }
                }
                break;
            case "cj-create" when town is not null:
                Send(new CreateCustomJob(town.Number, s_newCustomName, s_newCustomBaseline) { Tick = 0 });
                s_creatingCustomJob = false;
                s_newCustomName = "";
                s_newCustomBaseline = "";
                break;
            case "cj-cap" when town is not null && ActiveLine(town)?.CustomJob is { } cjCap:
                int nextCap = cjCap.Capacity switch { 0 => 1, 1 => 2, 2 => 4, 4 => 8, _ => 0 };
                Send(new SetCustomJobCapacity(cjCap.Id, nextCap) { Tick = 0 });
                break;
            case "cj-guard" when town is not null && ActiveLine(town)?.CustomJob is { } cjGuard:
                Send(new SetCustomJobGuardClass(cjGuard.Id, !cjGuard.GuardClass) { Tick = 0 });
                break;
            case "cj-steward" when town is not null && ActiveLine(town)?.CustomJob is { } cjStew:
                Send(new SetCustomJobStewardFills(cjStew.Id, !cjStew.StewardFills) { Tick = 0 });
                break;
            case "cj-delete" when town is not null && ActiveLine(town)?.CustomJob is { } cjDel:
                Send(new DeleteCustomJob(cjDel.Id) { Tick = 0 });
                s_line = null;
                s_cjAddingDuty = false;
                break;
            case "cj-toggle-add":
                s_cjAddingDuty = !s_cjAddingDuty;
                break;
            case "cj-add-tw" when town is not null && ActiveLine(town)?.CustomJob is { } cjTw:
                Send(new AddCustomJobDuty(cjTw.Id, (CustomDutyKind)Number(value)) { Tick = 0 });
                break;
            case "cj-add-opt" when town is not null && ActiveLine(town)?.CustomJob is { } cjOpt:
                int oi = Number(value);
                if (oi >= 0 && oi < town.CustomDutyOptions.Count)
                {
                    var opt = town.CustomDutyOptions[oi];
                    Send(new AddCustomJobDuty(cjOpt.Id, opt.Kind, opt.Site, opt.Offer) { Tick = 0 });
                }
                break;
            case "cj-rem-duty" when town is not null && ActiveLine(town)?.CustomJob is { } cjRem:
                Send(new RemoveCustomJobDuty(cjRem.Id, Number(value)) { Tick = 0 });
                break;
            case "cj-up" when town is not null && ActiveLine(town)?.CustomJob is { } cjUp:
                Send(new MoveCustomJobDuty(cjUp.Id, Number(value), -1) { Tick = 0 });
                break;
            case "cj-down" when town is not null && ActiveLine(town)?.CustomJob is { } cjDown:
                Send(new MoveCustomJobDuty(cjDown.Id, Number(value), 1) { Tick = 0 });
                break;
            case "title-clear" when value.Length > 0:
                s_titleDrafts[value] = JobTitle.Empty;
                Send(new SetJobTitle(value, "", "") { Tick = 0 });
                break;
            case "toggle-captain-title":
                s_editCaptainTitle = !s_editCaptainTitle;
                break;
            case "pick":
                s_picking = !s_picking;
                break;
            case "add-name" when town is not null && ActiveLine(town) is { } into && Pick(town.Unposted, Number(value)) is { } person:
                s_picking = false;
                Send(new AddWorker(town.Number, into.Key, person.Id) { Tick = 0 });
                break;
            case "swap" when town is not null && ActiveLine(town) is { } swapped && Pick(swapped.Holders, Number(value)) is { } mover:
                Send(new SetShift(mover.Id, mover.Shift == Shift.Day ? Shift.Night : Shift.Day) { Tick = 0 });
                break;
            case "take-off" when town is not null && ActiveLine(town) is { } from && Pick(from.Holders, Number(value)) is { } leaver:
                Send(new ClearPost(leaver.Id) { Tick = 0 });
                break;
            case "attack" when town is not null && town.Policies.FirstOrDefault(p => !p.Faction && p.Id == value) is { } race:
                Send(new SetAttackOnSight(town.Number, race.Id, !race.Attack) { Tick = 0 });
                break;
            case "attack-faction" when town is not null && town.Policies.FirstOrDefault(p => p.Faction && p.Id == value) is { } faction:
                Send(new SetFactionAttack(town.Number, faction.Id, !faction.Attack) { Tick = 0 });
                break;
            case "duty" when town is not null && Pick(town.Lines, Number(value)) is { } guarded:
                Send(new SetDuty(guarded.Sites[0], !guarded.Gate) { Tick = 0 });
                break;
            case "set-duty" when town is not null && ActiveLine(town) is { Sites.Count: > 0 } duty:
                Send(new SetDuty(duty.Sites[0], value == "1") { Tick = 0 });
                break;
            case "guard-off" when town is not null && ActiveLine(town) is { } house && Pick(house.Holders, Number(value)) is { } guard:
                Send(new ReleaseGuard(guard.Id) { Tick = 0 });
                break;
            case "sells" when town is not null && ActiveLine(town) is { } counters:
                foreach (var site in counters.Sites) Send(new SetSells(site, counters.Sells ^ (Goods)Number(value)) { Tick = 0 });
                break;
            case "buy-surplus" when town is not null && ActiveLine(town) is { } shopLine && shopLine.Sites.Count > 0:
                Send(new SetBuySurplus(shopLine.Sites[0], !shopLine.BuySurplus) { Tick = 0 });
                break;
            case "reclaim" when town is not null && Pick(town.People, Number(value)) is { FromPlayer: true } settled:
                Send(new ReclaimResident(settled.Id) { Tick = 0 });
                break;
            case "enslave" when town is not null:
                Send(new SetEnslavePolicy(town.Number, !town.EnslavePrisoners) { Tick = 0 });
                break;
            case "law" when town is not null:
                Send(new SetLawPolicy(town.Number, (LawPolicy)Math.Clamp(Number(value), 0, 4)) { Tick = 0 });
                break;
            case "crime" when town is not null:
            {
                string[] parts = value.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[0], out int serial) && int.TryParse(parts[1], out int act))
                    Send(new ResolveCrime(town.Number, serial, (CrimeAction)act) { Tick = 0 });
                break;
            }
            case "set-uniform" when town is not null && value.Length > 0:
                Send(new SetJobUniform(town.Number, value, CharacterId.None, Clear: false) { Tick = 0 });
                break;
            case "clear-uniform" when town is not null && value.Length > 0:
                Send(new SetJobUniform(town.Number, value, CharacterId.None, Clear: true) { Tick = 0 });
                break;
            case "free-slave" when town is not null && town.Slaves.FirstOrDefault(s => IdText(s.Id) == value) is { } freedSlave:
                Send(new FreeTownSlave(town.Number, freedSlave.Id) { Tick = 0 });
                break;
            case "sentence" when town is not null && town.Prisoners.FirstOrDefault(p => IdText(p.Id) == value) is { } sentenced:
                Send(new SetSentence(town.Number, sentenced.Id, NextSentence(sentenced)) { Tick = 0 });
                break;
            case "let-go" when town is not null && town.Prisoners.FirstOrDefault(p => IdText(p.Id) == value) is { } freed:
                Send(new SetSentence(town.Number, freed.Id, Sentence.Free) { Tick = 0 });
                break;
            case "caravan-approve" when town is not null && ActiveLine(town) is { } tline && Pick(tline.Holders, Number(value)) is { Group: > 0 } leader:
                Send(new SetCaravanApproved(town.Number, leader.Group, !leader.Approved) { Tick = 0 });
                break;
            case "caravan-cycle" when town is not null && ActiveLine(town) is { } gline && Pick(gline.Holders, Number(value)) is { } cguard:
                Send(new SetGuardCaravan(town.Number, cguard.Id, NextCaravan(gline.Caravans, cguard.Group)) { Tick = 0 });
                break;
            case "animal-caravan-cycle" when town is not null && ActiveLine(town) is { } aline && Pick(aline.Holders, Number(value)) is { } canimal:
                Send(new SetAnimalCaravan(town.Number, canimal.Id, NextCaravan(aline.Caravans, canimal.Group)) { Tick = 0 });
                break;
            case "caravan-arrange" when town is not null:
                Send(new ArrangeCaravans(town.Number) { Tick = 0 });
                break;
            case "patrol-road" when town is not null && ActiveLine(town) is { } pline && Pick(pline.Holders, Number(value)) is { Group: > 0 } pleader:
                Send(new SetPatrolRoad(town.Number, pleader.Group, NextPatrolRoad(town, pline.Patrols.FirstOrDefault(pt => pt.Number == pleader.Group)?.Road ?? "")) { Tick = 0 });
                break;
            case "patrol-cycle" when town is not null && ActiveLine(town) is { } rline && Pick(rline.Holders, Number(value)) is { } rguard:
                Send(new SetRoadGuardPatrol(town.Number, rguard.Id, NextPatrol(rline.Patrols, rguard.Group)) { Tick = 0 });
                break;
            case "patrol-arrange" when town is not null:
                Send(new ArrangePatrols(town.Number) { Tick = 0 });
                break;
            case "patrol-defend" when town is not null && ActiveLine(town) is { } dline:
                Send(new SetPatrolsDefend(town.Number, !dline.PatrolsDefend) { Tick = 0 });
                break;
            case "trader-dest" when town is not null:
                string nextDest = NextTradeDestination(town);
                Send(new SetTraderDestination(town.Number, nextDest) { Tick = 0 });
                break;
            case "trader-goods" when town is not null:
                var kind = (Goods)Number(value);
                bool on = (town.TraderGoods & kind) == 0;
                Send(new SetTraderGoods(town.Number, kind, on) { Tick = 0 });
                break;
            case "hire-accept":
                if (FiefdomSystem.View.HireTalk is { CanAfford: true } openHire)
                    Send(new HireResident(openHire.Resident) { Tick = 0 });
                break;
            case "hire-close":
                Send(new CloseHireTalk { Tick = 0 });
                break;
            case "bed-forbid" when town is not null:
                if (int.TryParse(value, out int bfi) && bfi >= 0 && bfi < town.TownBeds.Count)
                {
                    var b = town.TownBeds[bfi];
                    Send(new SetBedForbidden(b.Site, !b.Forbidden) { Tick = 0 });
                }
                break;
            case "bed-assign" when town is not null:
                if (int.TryParse(value, out int bai) && bai >= 0 && bai < town.TownBeds.Count)
                {
                    string bSite = town.TownBeds[bai].Site;
                    s_bedPickSite = s_bedPickSite == bSite ? null : bSite;
                }
                break;
            case "bed-clear" when town is not null:
                if (int.TryParse(value, out int bci) && bci >= 0 && bci < town.TownBeds.Count)
                    Send(new ClearBedOwners(town.TownBeds[bci].Site) { Tick = 0 });
                break;
            case "bed-toggle" when town is not null:
                int sep = value.IndexOf(',');
                if (sep > 0
                    && int.TryParse(value[..sep], out int bti) && bti >= 0 && bti < town.TownBeds.Count
                    && ulong.TryParse(value[(sep + 1)..], out ulong rid))
                {
                    Send(new ToggleBedOwner(town.TownBeds[bti].Site, rid) { Tick = 0 });
                }
                break;
        }
    }

    /// <summary>
    /// The pack animals and caravan guard animals lines, whose animals each go with one caravan.
    /// </summary>
    static bool IsCaravanAnimalLine(WorkLine line) => line.Kind == PostKind.AnimalRole
        && (line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal) || line.Key.StartsWith(FiefdomSystem.CaravanAnimalLine, StringComparison.Ordinal));

    /// <summary>
    /// "2 guards, 1 pack animal": a caravan's guards, then its animals of each kind when it has any.
    /// </summary>
    static string CaravanCounts(CaravanLine cv)
    {
        string text = cv.Guards == 1 ? "1 guard" : $"{cv.Guards} guards";
        if (cv.PackAnimals > 0) text += cv.PackAnimals == 1 ? ", 1 pack animal" : $", {cv.PackAnimals} pack animals";
        if (cv.GuardAnimals > 0) text += cv.GuardAnimals == 1 ? ", 1 guard animal" : $", {cv.GuardAnimals} guard animals";
        return text;
    }

    /// <summary>
    /// The caravan after <paramref name="current"/> in number order, then none (0), then the first again.
    /// </summary>
    static int NextCaravan(IReadOnlyList<CaravanLine> caravans, int current)
    {
        // The caravans at home after the current one in number order, then none (0), then round again; those out are skipped, as a move into
        // one is refused.
        int start = 0;
        for (int i = 0; i < caravans.Count; i++)
            if (caravans[i].Number == current) start = i + 1;
        for (int i = start; i < caravans.Count; i++)
            if (!caravans[i].Away) return caravans[i].Number;
        if (current != 0) return 0;
        for (int i = 0; i < caravans.Count; i++)
            if (!caravans[i].Away) return caravans[i].Number;
        // Every caravan is out: name the first, so the move is refused with the reason rather than keeping the guard out of every caravan.
        return caravans.Count > 0 ? caravans[0].Number : 0;
    }

    /// <summary>
    /// The Road patrol after <paramref name="current"/> in number order, then none (0), then the first again.
    /// </summary>
    static int NextPatrol(IReadOnlyList<PatrolLine> patrols, int current)
    {
        // The patrols at home after the current one in number order, then none (0), then round again; those out are skipped, as a move into one
        // is refused.
        int start = 0;
        for (int i = 0; i < patrols.Count; i++)
            if (patrols[i].Number == current) start = i + 1;
        for (int i = start; i < patrols.Count; i++)
            if (!patrols[i].Away) return patrols[i].Number;
        if (current != 0) return 0;
        for (int i = 0; i < patrols.Count; i++)
            if (!patrols[i].Away) return patrols[i].Number;
        // Every patrol is out: name the first, so the move is refused with the reason rather than keeping the guard out of every patrol.
        return patrols.Count > 0 ? patrols[0].Number : 0;
    }

    /// <summary>
    /// The town after <paramref name="current"/> among the towns a patrol may walk to (nearest first), then no road, then the nearest again.
    /// </summary>
    static string NextPatrolRoad(TownView town, string current)
    {
        if (town.TradeTowns.Count == 0) return "";
        if (current.Length == 0) return town.TradeTowns[0].Id;
        for (int i = 0; i < town.TradeTowns.Count; i++)
            if (town.TradeTowns[i].Id == current) return i + 1 < town.TradeTowns.Count ? town.TradeTowns[i + 1].Id : "";
        return "";
    }

    static string NextTradeDestination(TownView town)
    {
        if (town.TradeTowns.Count == 0) return "";
        if (string.IsNullOrEmpty(town.TraderDestination)) return town.TradeTowns[0].Id;
        for (int i = 0; i < town.TradeTowns.Count; i++)
            if (town.TradeTowns[i].Id == town.TraderDestination)
                return i + 1 < town.TradeTowns.Count ? town.TradeTowns[i + 1].Id : "";
        return "";
    }

    /// <summary>
    /// Characters of note text that fit across the Work tab's inspector column on one line (labels do not wrap by themselves).
    /// </summary>
    const int InspectorNoteChars = 50;

    static IEnumerable<string> WrapText(string text, int maxChars)
    {
        if (text.Length <= maxChars) { yield return text; yield break; }
        int start = 0;
        while (start < text.Length)
        {
            if (text.Length - start <= maxChars) { yield return text[start..]; yield break; }
            int cut = text.LastIndexOf(' ', start + maxChars, maxChars);
            if (cut <= start) cut = start + maxChars;
            yield return text[start..cut];
            start = cut + (cut < text.Length && text[cut] == ' ' ? 1 : 0);
        }
    }

    /// <summary>
    /// Returns the live draft for <paramref name="titleKey"/> when being edited, else the saved title from <see cref="FiefdomSystem.View"/>.
    /// </summary>
    static JobTitle CurrentTitle(string titleKey) =>
        s_titleDrafts.TryGetValue(titleKey, out var draft) ? draft : FiefdomSystem.View.Titles.GetValueOrDefault(titleKey, JobTitle.Empty);

    /// <summary>
    /// Handles text changes from search boxes and Before / After title edit boxes.
    /// </summary>
    static void OnText(string argument, string text)
    {
        int colon = argument.IndexOf(':');
        if (colon < 0) return;
        string kind = argument[..colon], target = argument[(colon + 1)..];
        string raw = text.Replace("\r", "").Replace("\n", "");
        if (kind == "search")
        {
            if (raw.Length > 40) raw = raw[..40];
            if (target == "work") s_workSearch = raw;
            else if (target == "res") s_resSearch = raw;
            else if (target == "policy") s_policySearch = raw;
            return;
        }
        if (kind == "cj-new-name")
        {
            s_newCustomName = raw.Length > 36 ? raw[..36] : raw;
            return;
        }
        if (kind == "cj-rename" && target.Length > 0)
        {
            string trimmed = raw.Length > 36 ? raw[..36] : raw;
            if (trimmed.Trim().Length > 0) Send(new RenameCustomJob(target, trimmed) { Tick = 0 });
            return;
        }
        if (target.Length == 0) return;
        if (raw.Length > 24) raw = raw[..24];
        var cur = CurrentTitle(target);
        var next = kind == "before" ? cur with { Before = raw } : kind == "after" ? cur with { After = raw } : cur;
        s_titleDrafts[target] = next;
        Send(new SetJobTitle(target, next.Before, next.After) { Tick = 0 });
    }

    /// <summary>
    /// A whole number from an argument (0 when it is not one).
    /// </summary>
    /// <summary>
    /// A character's id as a button's argument, so a list that changes before the click acts on no one rather than on whoever took the row.
    /// </summary>
    static string IdText(CharacterId id) => string.Create(CultureInfo.InvariantCulture, $"{id.Slot}.{id.Generation}");

    static int Number(string text) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : 0;

    /// <summary>
    /// The item at <paramref name="index"/>, or null.
    /// </summary>
    static T? Pick<T>(IReadOnlyList<T> list, int index) where T : class => index >= 0 && index < list.Count ? list[index] : null;

    /// <summary>
    /// The player's next sentence for a prisoner: the steward decides, then keep caged, then enslave, then round again.
    /// </summary>
    static Sentence NextSentence(PrisonerLine prisoner) =>
        !prisoner.ByPlayer ? Sentence.Keep : prisoner.Sentence == Sentence.Keep ? Sentence.Enslave : Sentence.None;

    /// <summary>
    /// A prisoner's sentence as the Prisoners list shows it.
    /// </summary>
    static string SentenceText(PrisonerLine prisoner, TownView town)
    {
        string by = prisoner.ByPlayer ? "by you" : "by the steward";
        return prisoner.Sentence switch
        {
            Sentence.Keep => $"kept caged ({by})",
            Sentence.Enslave when !town.EnslavePrisoners => $"to be enslaved ({by}); slavery is off in Policies",
            Sentence.Enslave => $"to be enslaved ({by})",
            _ when town.StewardId.IsNone => "no sentence: stays caged until you or a steward give one",
            _ => "awaiting the steward's sentence",
        };
    }

    /// <summary>
    /// The selected work line in <paramref name="town"/>, or null when none is selected or it no longer exists.
    /// </summary>
    static WorkLine? ActiveLine(TownView town) =>
        s_line is { } key ? town.Lines.FirstOrDefault(l => l.Key == key) : null;

    /// <summary>
    /// Work category index (1 Production, 2 Shops, 3 Defense, 4 Town Roles, 5 Animals).
    /// </summary>
    static int WorkCategoryOf(WorkLine line) => line.Kind switch
    {
        PostKind.Counter => 2,
        PostKind.Guard or PostKind.GateGuard or PostKind.Turret or PostKind.PatrolLeader or PostKind.RoadGuard => 3,
        PostKind.Runner or PostKind.Jailor or PostKind.Trader or PostKind.CaravanGuard or PostKind.BeastHandler => 4,
        PostKind.AnimalRole or PostKind.AnimalOffer => 5,
        PostKind.CustomJob => 6,
        _ => 1,
    };

    #endregion

    #region The Fiefdom window

    /// <summary>
    /// The five-tab Fiefdom window (920 by 600 at 1080 lines and 100%, scaled with the interface) over a clear backdrop that closes it on a
    /// click outside.
    /// </summary>
    static UiNode BuildWindow(UiFrameContext frame, Keys keys)
    {
        var hidden = new UiNode(keys.Node("window-backdrop")) { Visible = false };
        if (s_window is not { } window) return hidden;

        var fiefdom = FiefdomSystem.View;
        if (!fiefdom.Towns.Contains(window.Town) || !fiefdom.Details.TryGetValue(window.Town, out var town))
        {
            s_window = null;
            return hidden;
        }

        // Laid out in pixels of a 1080-line screen at 100% and drawn at the interface scale, so on a large screen or a raised Interface
        // scale the window grows with its text; it never outgrows the screen.
        var view = LayoutView(frame);
        float winW = Math.Min(Math.Clamp(view.Width - 24f, 640f, 920f), Math.Max(320f, view.Width - 16f));
        float winH = Math.Min(Math.Clamp(view.Height - 24f, 460f, 600f), Math.Max(240f, view.Height - 16f));
        float winX = Math.Max(8f, (view.Width - winW) / 2f);
        float winY = Math.Max(8f, (view.Height - winH) / 2f);

        var panel = new UiNode(keys.Node("window")) { Placement = P(winW, winH, winX, winY), Style = keys.Panel };

        // Header strip (title, live status pills, close button)
        const float pad = 10f, headerH = 36f;
        float headerW = winW - pad * 2;
        var header = new UiNode(keys.Node("win-header")) { Placement = P(headerW, headerH, pad, 8f), Style = keys.HeaderBar };

        long net = town.Budget.NetPerDay;
        string netHex = net >= 0 ? HexGood : HexBad;
        string netSign = net >= 0 ? "+" : "";
        string openHex = town.Open ? HexGood : HexBad;
        string idleHex = town.Unposted.Count > 0 ? HexGold : HexDim;
        (string Id, string Text, float W, bool Essential)[] pills =
        [
            ("pill-res", $"Residents {HexBright}{town.Residents}/{town.Cap}", 112f, true),
            ("pill-beds", $"Beds {HexBright}{town.FreeBeds} free", 92f, false),
            ("pill-idle", $"Idle {idleHex}{town.Unposted.Count}", 62f, false),
            ("pill-net", $"Net {netHex}{netSign}{net:N0}/d", 112f, true),
            ("pill-open", $"Settlers {openHex}{(town.Open ? "Open" : "Closed")}", 104f, true),
        ];
        bool compactHeader = headerW < 780f;
        float pillRight = 34f; // leave space for X close button
        for (int p = pills.Length - 1; p >= 0; p--)
        {
            var pill = pills[p];
            if (compactHeader && !pill.Essential) continue;
            header.Children.Add(new UiNode(keys.Node(pill.Id), UiNodeKind.Label)
            {
                Placement = P(pill.W, 24f, Right: pillRight, Top: 6f), Style = keys.Pill, Text = pill.Text,
            });
            pillRight += pill.W + 5f;
        }

        float titleW = Math.Max(120f, headerW - pillRight - 16f);
        header.Children.Add(new UiNode(keys.Node("window-title"), UiNodeKind.Label)
        {
            Placement = P(titleW, headerH, 10f, 0f), Style = keys.TitleLeft, Text = $"Fiefdom: {Esc(town.Name)}",
        });

        header.Children.Add(new UiNode(keys.Node("window-close"), UiNodeKind.Button)
        {
            Placement = P(24f, 24f, Right: 5f, Top: 6f), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "close",
        });
        panel.Children.Add(header);

        // Body container (made before the tab buttons for the window hooks, which get it; it joins the panel after them either way)
        const float bodyY = TabY + TabH + 8f;
        float bodyW = winW - pad * 2;
        float bodyH = winH - bodyY - 10f;
        var body = new UiNode(keys.Node("win-body")) { Placement = P(bodyW, bodyH, pad, bodyY), Pickable = false };

        // With a window hook registered the tabs and the window are shaped by the hooks; a hook that fails is switched off and the window is
        // built again without it.
        if (FiefdomWindow.HasHooks) return BuildShapedWindow(frame, keys, fiefdom, window, town, panel, body, winW, bodyW, bodyH) ?? BuildWindow(frame, keys);

        // Five top-level tabs
        int tab = Array.IndexOf(TabIds, s_tabId);
        if (tab < 0)
        {
            tab = 0;
            s_tabId = TabIds[0];
        }
        for (int i = 0; i < Tabs.Length; i++) AddTabButton(panel, keys, winW, i, Tabs.Length, Tabs[i], i == tab, $"tab:{i}");

        BuildOwnTab(tab, body, bodyW, bodyH, keys, fiefdom, window, town);
        panel.Children.Add(body);
        return WindowRoot(keys, panel);
    }

    /// <summary>
    /// The tab bar's top and height and the gap between its buttons, in layout pixels.
    /// </summary>
    const float TabY = 48f, TabH = 28f, TabGap = 6f;

    /// <summary>
    /// Adds tab button <paramref name="i"/> of <paramref name="count"/> (node id <c>tab-</c>i) to <paramref name="panel"/>, a window
    /// <paramref name="winW"/> wide: <paramref name="caption"/>, lit when <paramref name="chosen"/>, running Fiefdom's action with
    /// <paramref name="argument"/>.
    /// </summary>
    static void AddTabButton(UiNode panel, Keys keys, float winW, int i, int count, string caption, bool chosen, string argument)
    {
        const float pad = 10f;
        float tabW = (winW - pad * 2 - TabGap * (count - 1)) / count;
        panel.Children.Add(new UiNode(keys.Node($"tab-{i}"), UiNodeKind.Button)
        {
            Placement = P(tabW, TabH, pad + i * (tabW + TabGap), TabY),
            Style = chosen ? keys.Chosen : keys.Button,
            Text = caption,
            Action = keys.Do,
            Argument = argument,
        });
    }

    /// <summary>
    /// Fills <paramref name="body"/> with Fiefdom's own tab number <paramref name="tab"/> (an index into <see cref="TabIds"/>).
    /// </summary>
    static void BuildOwnTab(int tab, UiNode body, float bodyW, float bodyH, Keys keys, FiefdomView fiefdom, Window window, TownView town)
    {
        switch (tab)
        {
            case 1:
                BuildWorkTab(body, bodyW, bodyH, keys, town);
                break;
            case 2:
                BuildResidentsTab(body, bodyW, bodyH, keys, town);
                break;
            case 3:
                BuildSettlersTab(body, bodyW, bodyH, keys, town);
                break;
            case 4:
                BuildPoliciesTab(body, bodyW, bodyH, keys, town);
                break;
            default:
                BuildOverviewTab(body, bodyW, bodyH, keys, fiefdom.Counts.GetValueOrDefault(window.Town), town);
                break;
        }
    }

    /// <summary>
    /// The window's root: the clear backdrop that closes the window on a click outside it, holding <paramref name="panel"/>.
    /// </summary>
    static UiNode WindowRoot(Keys keys, UiNode panel)
    {
        var root = new UiNode(keys.Node("window-backdrop")) { Style = keys.Backdrop, Action = keys.Do, Argument = "close" };
        root.Children.Add(panel);
        return root;
    }

    /// <summary>
    /// The rest of the window while window hooks are registered: the hooks shape the tab list, the chosen tab fills <paramref name="body"/> (its own
    /// builder, else Fiefdom's for one of Fiefdom's ids), and the hooks shape the finished window. Null when a hook failed: it is switched off by
    /// then, and the caller builds the window again without it.
    /// </summary>
    static UiNode? BuildShapedWindow(UiFrameContext frame, Keys keys, FiefdomView fiefdom, Window window, TownView town, UiNode panel, UiNode body,
        float winW, float bodyW, float bodyH)
    {
        var hooks = FiefdomWindow.Hooks;
        int shapeFrame = FiefdomWindow.NextFrame();
        var context = new FiefdomWindowContext(frame, town, body, bodyW, bodyH, s_tabId);
        var tabs = new List<FiefdomWindowTab>(Tabs.Length + 2);
        for (int i = 0; i < Tabs.Length; i++) tabs.Add(new FiefdomWindowTab(TabIds[i], Tabs[i]));

        foreach (var (id, hook) in hooks)
        {
            try
            {
                hook.ShapeTabs(context, tabs);
                if (tabs.Contains(null!)) throw new InvalidOperationException("The tab list holds a null tab.");
            }
            catch (Exception e)
            {
                FiefdomWindow.SwitchOff(id, hook, nameof(IFiefdomWindowHook.ShapeTabs), e);
                return null;
            }
            FiefdomWindow.ClaimBuilders(tabs, id, shapeFrame);
        }

        int chosen = tabs.FindIndex(t => t.Id == s_tabId);
        if (chosen < 0 && tabs.Count > 0)
        {
            chosen = 0;
            s_tabId = tabs[0].Id;
        }
        for (int i = 0; i < tabs.Count; i++) AddTabButton(panel, keys, winW, i, tabs.Count, tabs[i].Caption, i == chosen, $"tab-id:{tabs[i].Id}");

        context.SelectedTab = chosen >= 0 ? tabs[chosen].Id : "";
        if (chosen >= 0 && tabs[chosen] is { } shown)
        {
            if (shown.Build is { } build)
            {
                try
                {
                    build(context);
                }
                catch (Exception e)
                {
                    // Every builder in the list was claimed this frame by the hook that left it there, so the owner is one of these hooks.
                    var (owner, builder) = hooks.FirstOrDefault(h => h.Id == shown.BuildOwner);
                    if (builder is null)
                    {
                        body.Children.Clear();
                        FiefdomSystem.Log($"window tab {shown.Id}: its builder failed: {e}");
                    }
                    else
                    {
                        FiefdomWindow.SwitchOff(owner, builder, $"builder for tab {shown.Id}", e);
                        return null;
                    }
                }
            }
            else if (Array.IndexOf(TabIds, shown.Id) is var own and >= 0)
            {
                BuildOwnTab(own, body, bodyW, bodyH, keys, fiefdom, window, town);
            }
        }
        panel.Children.Add(body);

        var root = WindowRoot(keys, panel);
        foreach (var (id, hook) in hooks)
        {
            try
            {
                hook.ShapeWindow(context, root);
            }
            catch (Exception e)
            {
                FiefdomWindow.SwitchOff(id, hook, nameof(IFiefdomWindowHook.ShapeWindow), e);
                return null;
            }
        }
        return root;
    }

    #endregion

    #region Tab 0: Overview

    static void BuildOverviewTab(UiNode parent, float w, float h, Keys keys, TownCounts? counts, TownView town)
    {
        counts ??= new TownCounts(0, 0, 0, 0, 0);
        float y = 0f;

        // Pin waiting and incoming settler groups right at the top
        foreach (var group in town.Groups)
        {
            float btnArea = !group.Waiting ? 0f : group.CannotAccept is null ? 156f : 80f;
            float txtW = Math.Max(160f, w - btnArea - 20f);
            int maxChars = Math.Max(28, (int)(txtW / 7.2f));
            string prefix = group.Waiting ? "At the gate: " : "On their way: ";
            var lines = WrapText(prefix + group.Text, maxChars).ToList();
            var whyLines = group.Waiting && group.CannotAccept is { } why ? WrapText($"Cannot accept: {why}.", maxChars).ToList() : [];
            float barH = Math.Max(32f, (lines.Count + whyLines.Count) * 18f + 12f);

            var bar = new UiNode(keys.Node($"ov-group-{group.Serial}")) { Placement = P(w, barH, 0f, y), Style = group.Waiting ? keys.NoticeBar : keys.RowOdd };
            float ly = 6f;
            for (int li = 0; li < lines.Count; li++)
            {
                string lineTxt = li == 0
                    ? $"{(group.Waiting ? HexGold : HexBright)}{prefix}{HexInk}{Esc(lines[li][prefix.Length..])}"
                    : $"{HexInk}{Esc(lines[li])}";
                bar.Children.Add(new UiNode(keys.Node($"ov-group-txt-{group.Serial}-{li}"), UiNodeKind.Label)
                {
                    Placement = P(txtW, 18f, 10f, ly), Style = keys.Text, Text = lineTxt,
                });
                ly += 18f;
            }
            for (int wi = 0; wi < whyLines.Count; wi++)
            {
                bar.Children.Add(new UiNode(keys.Node($"ov-group-why-{group.Serial}-{wi}"), UiNodeKind.Label)
                {
                    Placement = P(txtW, 18f, 10f, ly), Style = keys.Note, Text = $"{HexBad}{Esc(whyLines[wi])}",
                });
                ly += 18f;
            }
            if (group.Waiting)
            {
                if (group.CannotAccept is null)
                {
                    bar.Children.Add(new UiNode(keys.Node($"ov-accept-{group.Serial}"), UiNodeKind.Button)
                    {
                        Placement = P(70f, 24f, Right: 82f, Top: 4f), Style = keys.SmallChosen, Text = "Accept", Action = keys.Do, Argument = $"accept:{group.Serial}",
                    });
                }
                bar.Children.Add(new UiNode(keys.Node($"ov-refuse-{group.Serial}"), UiNodeKind.Button)
                {
                    Placement = P(70f, 24f, Right: 6f, Top: 4f), Style = keys.Small, Text = "Refuse", Action = keys.Do, Argument = $"refuse:{group.Serial}",
                });
            }
            parent.Children.Add(bar);
            y += barH + 6f;
        }

        float remH = h - y;
        const float colGap = 10f;
        float colW = (w - colGap) / 2f;

        // Left column: Town Summary card + scrollable Town News card
        string visNote = town.VisitorDrawNote.StartsWith("Visitors: ", StringComparison.OrdinalIgnoreCase)
            ? town.VisitorDrawNote[10..] : town.VisitorDrawNote;
        int maxVisChars = Math.Max(24, (int)((colW - 110f) / 7.2f));
        var visLines = WrapText(visNote, maxVisChars).ToList();
        float summaryH = 128f + Math.Max(1, visLines.Count) * 18f;
        var summary = MakeCard(keys, "ov-summary", "TOWN SUMMARY", town.Region, 0f, y, colW, summaryH);
        int totalPlaces = town.Lines.Sum(l => l.Capacity == int.MaxValue || l.Kind is PostKind.CaravanGuard or PostKind.RoadGuard ? l.Holders.Count : l.Capacity);
        int filledPlaces = town.Lines.Sum(l => l.Holders.Count);
        float sy = 28f;
        sy = AddKvRow(summary, keys, "ov-s-bld", sy, 0, "Buildings", $"{counts.Buildings} ({counts.Homes} homes, {counts.Storehouses} storehouses)");
        sy = AddKvRow(summary, keys, "ov-s-posts", sy, 1, "Work posts", $"{filledPlaces} of {totalPlaces} places filled");
        sy = AddKvRow(summary, keys, "ov-s-boxes", sy, 2, "Storage boxes", $"{counts.TownStock} town stock, {counts.Boxes - counts.TownStock} kept for you");
        var visRow = new UiNode(keys.Node("ov-s-vis"))
        {
            Placement = P(new UiLength(-12f, 1f), visLines.Count * 18f + 6f, 6f, sy), Style = keys.RowOdd, Pickable = false,
        };
        visRow.Children.Add(new UiNode(keys.Node("ov-s-vis-k"), UiNodeKind.Label)
        {
            Placement = P(96f, 18f, 6f, 3f), Style = keys.Text, Text = "Visitor draw",
        });
        for (int vi = 0; vi < visLines.Count; vi++)
        {
            visRow.Children.Add(new UiNode(keys.Node($"ov-s-vis-v-{vi}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-108f, 1f), 18f, Right: 6f, Top: 3f + vi * 18f), Style = keys.RightText, Text = Esc(visLines[vi]),
            });
        }
        summary.Children.Add(visRow);
        parent.Children.Add(summary);

        float newsY = y + summaryH + 8f;
        float newsH = Math.Max(80f, h - newsY);
        var newsCard = MakeCard(keys, "ov-news", "TOWN NEWS", "", 0f, newsY, colW, newsH);
        var newsScroll = new UiNode(keys.Node("ov-news-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(colW - 12f, newsH - 34f, 6f, 28f), Flow = UiFlow.Column, Gap = Px(2f), ScrollBar = true, ScrollStep = Px(24f),
        };
        if (town.News.Count == 0)
        {
            newsScroll.Children.Add(new UiNode(keys.Node("ov-news-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 22f), Style = keys.Note, Text = "Nothing yet.",
            });
        }
        else
        {
            int maxNewsChars = Math.Max(26, (int)((colW - 42f) / 7.2f));
            int idx = 0;
            for (int i = town.News.Count - 1; i >= 0; i--)
            {
                var wrapped = WrapText(town.News[i], maxNewsChars).ToList();
                var entry = new UiNode(keys.Node($"ov-news-{i}"))
                {
                    Placement = P(UiLength.Fill, wrapped.Count * 18f + 4f),
                    Style = idx % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    Pickable = false,
                };
                for (int wi = 0; wi < wrapped.Count; wi++)
                {
                    entry.Children.Add(new UiNode(keys.Node($"ov-news-{i}-{wi}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-12f, 1f), 18f, 6f, 2f + wi * 18f), Style = keys.Text, Text = Esc(wrapped[wi]),
                    });
                }
                newsScroll.Children.Add(entry);
                idx++;
            }
        }
        newsCard.Children.Add(newsScroll);
        parent.Children.Add(newsCard);

        // Right column: Daily Budget card + compact footer with "Stop being a town"
        float rightX = colW + colGap;
        float budgetH = Math.Max(140f, remH - 34f);
        var b = town.Budget;
        string netSign = b.NetPerDay >= 0 ? "+" : "";
        string netStr = $"{(b.NetPerDay >= 0 ? HexGood : HexBad)}{netSign}{b.NetPerDay:N0} cats/day";
        var budget = MakeCard(keys, "ov-budget", "DAILY BUDGET (ESTIMATE)", netStr, rightX, y, colW, budgetH);
        float by = 28f;
        by = AddKvRow(budget, keys, "ov-b-w", by, 0, "Worker wages", $"{HexBad}-{b.WorkerWagesPerDay:N0} cats");
        by = AddKvRow(budget, keys, "ov-b-g", by, 1, "Guard wages", $"{HexBad}-{b.GuardWagesPerDay:N0} cats");
        by = AddKvRow(budget, keys, "ov-b-r", by, 2, "Town role wages", $"{HexBad}-{b.RoleWagesPerDay:N0} cats");
        by = AddKvRow(budget, keys, "ov-b-wt", by, 3, $"{HexBright}Total projected wages", $"{HexBad}-{b.TotalWagesPerDay:N0} cats/day");
        by += 6f;
        by = AddKvRow(budget, keys, "ov-b-mc", by, 4, "Merchant cuts (yesterday)", $"{HexGood}+{b.YesterdayMerchantCut:N0} cats");
        by = AddKvRow(budget, keys, "ov-b-ds", by, 5, "Direct sales & inn (yesterday)", $"{HexGood}+{b.YesterdayDirectSales:N0} cats");
        by = AddKvRow(budget, keys, "ov-b-tr", by, 6, "Caravan profit (yesterday)", $"{HexGood}+{b.YesterdayTraderProfit:N0} cats");
        by = AddKvRow(budget, keys, "ov-b-tt", by, 7, $"{HexBright}Yesterday's total takings", $"{HexGood}+{b.YesterdayTakings:N0} cats");
        by += 6f;
        by = AddKvRow(budget, keys, "ov-b-td", by, 8, "Today's takings so far", $"{HexGold}+{b.TodayTakings:N0} cats");
        if (town.LastPaid > 0 || town.LastUnpaid > 0)
        {
            string unpaidPart = town.LastUnpaid > 0 ? $", {HexBad}{town.LastUnpaid} unpaid" : "";
            AddKvRow(budget, keys, "ov-b-last", by, 9, "Last day change", $"{HexInk}{town.LastPaid:N0} cats paid{unpaidPart}");
        }
        parent.Children.Add(budget);

        float footY = y + budgetH + 6f;
        parent.Children.Add(new UiNode(keys.Node("ov-hint"), UiNodeKind.Label)
        {
            Placement = P(colW - 144f, 26f, rightX, footY), Style = keys.Note, Text = "Select a building or box to set its rules.",
        });
        parent.Children.Add(new UiNode(keys.Node("window-stop"), UiNodeKind.Button)
        {
            Placement = P(138f, 26f, rightX + colW - 138f, footY), Style = keys.Danger, Text = "Stop being a town", Action = keys.Do, Argument = "stop",
        });
    }

    #endregion

    #region Tab 1: Work

    static void BuildWorkTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        if (town.Lines.Count == 0)
        {
            var empty = MakeCard(keys, "work-empty", "WORK POSTS", "", 0f, 0f, w, h);
            empty.Children.Add(new UiNode(keys.Node("work-none"), UiNodeKind.Label)
            {
                Placement = P(w - 24f, 24f, 12f, 36f), Style = keys.Text, Text = "No work posts yet.",
            });
            empty.Children.Add(new UiNode(keys.Node("work-none-how"), UiNodeKind.Label)
            {
                Placement = P(w - 24f, 44f, 12f, 64f), Style = keys.Note,
                Text = "Build benches, farms, wells, mines, turrets or shop counters, or set a building's Lives here to Guards.",
            });
            parent.Children.Add(empty);
            return;
        }

        // Row 1: Toolbar (Search + Clear, All/Open/Assigned, Sort, Put idle to work)
        float x = 0f;
        const float barH = 26f;
        parent.Children.Add(new UiNode(keys.Node("work-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(58f, barH, x, 0f), Style = keys.Note, Text = "Search:",
        });
        x += 60f;
        float idleBtnW = town.Unposted.Count > 0 ? 166f : 0f;
        float maxSearch = Math.Clamp(w - 384f - idleBtnW, 84f, 168f);
        float searchW = s_workSearch.Length > 0 ? Math.Max(66f, maxSearch - 24f) : maxSearch;
        parent.Children.Add(new UiNode(keys.Node("work-search"), UiNodeKind.TextBox)
        {
            Placement = P(searchW, barH, x, 0f), Style = keys.Input, Text = s_workSearch, Action = keys.TextAction, Argument = "search:work", MaxLength = 40,
        });
        x += searchW + 3f;
        if (s_workSearch.Length > 0)
        {
            parent.Children.Add(new UiNode(keys.Node("work-search-clr"), UiNodeKind.Button)
            {
                Placement = P(21f, barH, x, 0f), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:work",
            });
            x += 24f;
        }
        x += 4f;

        (string Id, string Label, int Val, float W)[] filters =
        [
            ("work-all", "All", 0, 44f),
            ("work-open", "Open", 1, 56f),
            ("work-assigned", "Assigned", 2, 74f),
        ];
        foreach (var f in filters)
        {
            parent.Children.Add(new UiNode(keys.Node(f.Id), UiNodeKind.Button)
            {
                Placement = P(f.W, barH, x, 0f), Style = s_workFilter == f.Val ? keys.SmallChosen : keys.Small,
                Text = f.Label, Action = keys.Do, Argument = $"work-filter:{f.Val}",
            });
            x += f.W + 2f;
        }
        x += 6f;

        parent.Children.Add(new UiNode(keys.Node("work-sort"), UiNodeKind.Button)
        {
            Placement = P(126f, barH, x, 0f), Style = keys.Small, Text = WorkSortLabels[s_workSort], Action = keys.Do, Argument = "work-sort",
        });

        parent.Children.Add(new UiNode(keys.Node("work-new-custom"), UiNodeKind.Button)
        {
            Placement = P(122f, barH, Right: town.Unposted.Count > 0 ? 168f : 0f, Top: 0f),
            Style = s_creatingCustomJob ? keys.SmallChosen : keys.Small,
            Text = "+ New custom job", Action = keys.Do, Argument = "cj-open-new",
        });

        if (town.Unposted.Count > 0)
        {
            parent.Children.Add(new UiNode(keys.Node("work-idle"), UiNodeKind.Button)
            {
                Placement = P(162f, barH, Right: 0f, Top: 0f), Style = keys.SmallChosen,
                Text = $"Put {town.Unposted.Count} idle to work", Action = keys.Do, Argument = "work-idle",
            });
        }

        // Row 2: Category pills with counts
        int[] catCounts = new int[WorkCategoryNames.Length];
        catCounts[0] = town.Lines.Count;
        foreach (var line in town.Lines) catCounts[WorkCategoryOf(line)]++;
        if (s_workCat > 0 && catCounts[s_workCat] == 0) s_workCat = 0;
        float cx = 0f;
        const float catY = 30f, catH = 22f;
        for (int c = 0; c < WorkCategoryNames.Length; c++)
        {
            if (c > 0 && catCounts[c] == 0) continue;
            string cap = $"{WorkCategoryNames[c]} ({catCounts[c]})";
            float cw = Math.Max(64f, cap.Length * 7.2f + 16f);
            parent.Children.Add(new UiNode(keys.Node($"work-cat-{c}"), UiNodeKind.Button)
            {
                Placement = P(cw, catH, cx, catY), Style = s_workCat == c ? keys.SmallChosen : keys.Small,
                Text = cap, Action = keys.Do, Argument = $"work-cat:{c}",
            });
            cx += cw + 4f;
        }

        // Filter and sort work lines (retaining their original index in town.Lines for action arguments)
        string q = s_workSearch.Trim();
        var visible = new List<int>(town.Lines.Count);
        for (int i = 0; i < town.Lines.Count; i++)
        {
            var line = town.Lines[i];
            if (s_workCat > 0 && WorkCategoryOf(line) != s_workCat) continue;
            if (s_workFilter == 1 && line.Kind is not (PostKind.CaravanGuard or PostKind.RoadGuard) && line.Holders.Count >= line.Capacity) continue;
            if (s_workFilter == 2 && line.Holders.Count == 0) continue;
            if (q.Length > 0
                && !line.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !line.Where.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !WorkCategoryNames[WorkCategoryOf(line)].Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            visible.Add(i);
        }

        if (s_workSort == 0)
        {
            visible.Sort((a, b) =>
            {
                int cmp = WorkCategoryOf(town.Lines[a]).CompareTo(WorkCategoryOf(town.Lines[b]));
                if (cmp != 0) return cmp;
                cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
            });
        }
        else if (s_workSort == 1)
        {
            visible.Sort((a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
            });
        }
        else
        {
            visible.Sort((a, b) =>
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Where, town.Lines[b].Where);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(town.Lines[a].Name, town.Lines[b].Name);
            });
        }

        // Ensure a valid selected line from the visible list for the right-hand inspector
        WorkLine? selected = s_line is { } selKey ? town.Lines.FirstOrDefault(l => l.Key == selKey) : null;
        if ((selected is null || (visible.Count > 0 && !visible.Any(vi => town.Lines[vi].Key == selected.Key))) && visible.Count > 0)
        {
            selected = town.Lines[visible[0]];
            s_line = selected.Key;
        }

        // Split panes: left scrollable list (59%), right scrollable inspector (41%)
        const float splitY = catY + catH + 6f, splitGap = 8f;
        float splitH = Math.Max(120f, h - splitY);
        float leftW = MathF.Floor((w - splitGap) * 0.59f);
        float rightW = w - splitGap - leftW;

        var leftCard = new UiNode(keys.Node("work-left")) { Placement = P(leftW, splitH, 0f, splitY), Style = keys.Card };
        var colHead = new UiNode(keys.Node("work-col-head")) { Placement = P(leftW - 4f, 22f, 2f, 2f), Style = keys.HeaderBar, Pickable = false };
        colHead.Children.Add(new UiNode(keys.Node("work-ch-name"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-178f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "WORKSTATION & LOCATION",
        });
        colHead.Children.Add(new UiNode(keys.Node("work-ch-hours"), UiNodeKind.Label)
        {
            Placement = P(74f, 20f, Right: 96f, Top: 1f), Style = keys.CardTitle, Text = "SHIFT",
        });
        colHead.Children.Add(new UiNode(keys.Node("work-ch-staff"), UiNodeKind.Label)
        {
            Placement = P(82f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = $"{HexDim}STAFF",
        });
        leftCard.Children.Add(colHead);

        var leftScroll = new UiNode(keys.Node("work-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 4f, splitH - 28f, 2f, 26f), Flow = UiFlow.Column, Gap = Px(1f), ScrollBar = true, ScrollStep = Px(28f),
        };

        if (visible.Count == 0)
        {
            leftScroll.Children.Add(new UiNode(keys.Node("work-none-match"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 28f), Style = keys.Note, Text = "  No workstations match the current filter.",
            });
        }
        else
        {
            int lastCat = -1;
            int rowIdx = 0;
            foreach (int i in visible)
            {
                var line = town.Lines[i];
                int cat = WorkCategoryOf(line);
                if (s_workSort == 0 && s_workCat == 0 && cat != lastCat)
                {
                    lastCat = cat;
                    leftScroll.Children.Add(new UiNode(keys.Node($"work-gh-{cat}"), UiNodeKind.Label)
                    {
                        Placement = P(UiLength.Fill, 20f), Style = keys.GroupHead, Text = WorkCategoryNames[cat].ToUpperInvariant(),
                    });
                }

                bool isSel = selected is not null && selected.Key == line.Key;
                var row = new UiNode(keys.Node($"work-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 28f),
                    Style = isSel ? keys.RowSelected : (rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd),
                };
                if (isSel)
                {
                    row.Children.Add(new UiNode(keys.Node($"work-sel-bar-{i}"))
                    {
                        Placement = P(3f, 28f, 0f, 0f), Style = keys.GoldAccent, Pickable = false,
                    });
                }

                string shortWhere = line.Where.StartsWith("in the ", StringComparison.OrdinalIgnoreCase) ? line.Where[7..] : line.Where;
                string wageTag = line.CustomWage is { } cw ? $" {HexDim}({cw}c)" : "";
                string labelText = $"{(isSel ? HexGold : HexBright)}{Esc(line.Name)} {HexDim}· {Esc(shortWhere)}{wageTag}";
                row.Children.Add(new UiNode(keys.Node($"work-people-{i}"), UiNodeKind.Button)
                {
                    Placement = P(new UiLength(-174f, 1f), 26f, 3f, 1f),
                    Style = isSel ? keys.RowBtnSelected : keys.RowBtn,
                    Text = labelText,
                    Action = keys.Do,
                    Argument = $"people:{i}",
                });

                // Shift cell (keeps work-hours-{i} ID for test harness)
                bool fixedHours = line.Kind is PostKind.Runner or PostKind.Jailor or PostKind.Trader or PostKind.CaravanGuard or PostKind.BeastHandler or PostKind.AnimalRole or PostKind.AnimalOffer or PostKind.RoadGuard;
                if (fixedHours)
                {
                    row.Children.Add(new UiNode(keys.Node($"work-hours-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(74f, 22f, Right: 92f, Top: 3f), Style = keys.Note, Text = line.Kind == PostKind.RoadGuard ? "As patrol" : "All day",
                    });
                }
                else
                {
                    row.Children.Add(new UiNode(keys.Node($"work-hours-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(74f, 22f, Right: 92f, Top: 3f), Style = line.Hours != Hours.DayAndNight ? keys.SmallChosen : keys.Small,
                        Text = HoursShort(line.Hours), Action = keys.Do, Argument = $"hours:{i}",
                    });
                }

                // Minus, Count, Plus stepper (keeps work-minus-{i} / work-plus-{i} IDs)
                row.Children.Add(new UiNode(keys.Node($"work-minus-{i}"), UiNodeKind.Button)
                {
                    Placement = P(22f, 22f, Right: 66f, Top: 3f), Style = keys.Small, Text = "-", Action = keys.Do, Argument = $"minus:{i}",
                    Enabled = line.Holders.Count > 0,
                });

                bool unlimited = line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard
                    || (line.Kind == PostKind.CustomJob && line.Capacity == int.MaxValue);
                string countHex = line.Holders.Count == 0 ? HexDim : (!unlimited && line.Holders.Count >= line.Capacity ? HexGood : HexGold);
                string countText = unlimited ? $"{countHex}{line.Holders.Count}" : $"{countHex}{line.Holders.Count}/{line.Capacity}";
                row.Children.Add(new UiNode(keys.Node($"work-n-{i}"), UiNodeKind.Label)
                {
                    Placement = P(38f, 22f, Right: 26f, Top: 3f), Style = keys.CenterText, Text = countText,
                });

                bool canAdd = unlimited || line.Holders.Count < line.Capacity;
                row.Children.Add(new UiNode(keys.Node($"work-plus-{i}"), UiNodeKind.Button)
                {
                    Placement = P(22f, 22f, Right: 2f, Top: 3f), Style = keys.Small, Text = "+", Action = keys.Do, Argument = $"plus:{i}",
                    Enabled = canAdd,
                });

                leftScroll.Children.Add(row);
                rowIdx++;
            }
        }

        leftCard.Children.Add(leftScroll);
        parent.Children.Add(leftCard);

        // Right pane: Inspector for selected work line
        var rightCard = new UiNode(keys.Node("work-right")) { Placement = P(rightW, splitH, leftW + splitGap, splitY), Style = keys.Card };
        var detailScroll = new UiNode(keys.Node("work-detail-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 8f, splitH - 8f, 4f, 4f), Flow = UiFlow.Column, Gap = Px(5f), Padding = Px(4f), ScrollBar = true, ScrollStep = Px(26f),
        };
        if (s_creatingCustomJob)
            BuildNewCustomJobPanel(detailScroll, keys, town);
        else if (selected is not null)
            BuildWorkInspector(detailScroll, keys, town, selected);
        else
            detailScroll.Children.Add(new UiNode(keys.Node("work-det-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f), Style = keys.Note, Text = "Select a workstation on the left.",
            });
        rightCard.Children.Add(detailScroll);
        parent.Children.Add(rightCard);
    }

    static void BuildNewCustomJobPanel(UiNode into, Keys keys, TownView town)
    {
        into.Children.Add(new UiNode(keys.Node("cj-new-head"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 26f), Style = keys.GroupHead, Text = $"  {HexGold}New Custom Job",
        });
        into.Children.Add(new UiNode(keys.Node("cj-new-tip"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 22f), Style = keys.Note,
            Text = "  Name your job and optionally copy an existing job as a baseline.",
        });

        var nameRow = new UiNode(keys.Node("cj-new-name-row")) { Placement = P(UiLength.Fill, 26f), Pickable = false };
        nameRow.Children.Add(new UiNode(keys.Node("cj-new-name-lbl"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, 4f, 2f), Style = keys.Note, Text = "Name:",
        });
        nameRow.Children.Add(new UiNode(keys.Node("cj-new-name-box"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-66f, 1f), 22f, 62f, 2f), Style = keys.Input,
            Text = s_newCustomName, Action = keys.TextAction, Argument = "cj-new-name:0", MaxLength = 36,
        });
        into.Children.Add(nameRow);

        var actRow = new UiNode(keys.Node("cj-new-act-row")) { Placement = P(UiLength.Fill, 26f), Pickable = false };
        actRow.Children.Add(new UiNode(keys.Node("cj-create-btn"), UiNodeKind.Button)
        {
            Placement = P(140f, 22f, 4f, 2f), Style = keys.SmallChosen,
            Text = "Create custom job", Action = keys.Do, Argument = "cj-create",
        });
        actRow.Children.Add(new UiNode(keys.Node("cj-cancel-btn"), UiNodeKind.Button)
        {
            Placement = P(72f, 22f, 150f, 2f), Style = keys.Small,
            Text = "Cancel", Action = keys.Do, Argument = "cj-open-new",
        });
        into.Children.Add(actRow);

        into.Children.Add(new UiNode(keys.Node("cj-base-hdr"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 22f), Style = keys.Text, Text = $"  {HexGold}Baseline (optional):",
        });
        for (int i = 0; i < town.CustomJobBaselines.Count; i++)
        {
            var b = town.CustomJobBaselines[i];
            bool chosen = s_newCustomBaseline == b.Key;
            into.Children.Add(new UiNode(keys.Node($"cj-base-{i}"), UiNodeKind.Button)
            {
                Placement = P(UiLength.Fill, 22f), Style = chosen ? keys.SmallChosen : keys.Small,
                Text = $"{(chosen ? "[x] " : "[ ] ")}{Esc(b.Label)}", Action = keys.Do, Argument = $"cj-base:{b.Key}",
            });
        }
    }

    static void BuildCustomJobEditor(UiNode into, Keys keys, TownView town, CustomJobView cj)
    {
        var nameRow = new UiNode(keys.Node("cj-edit-name-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        nameRow.Children.Add(new UiNode(keys.Node("cj-edit-name-lbl"), UiNodeKind.Label)
        {
            Placement = P(46f, 22f, 0f, 1f), Style = keys.Note, Text = "Name:",
        });
        nameRow.Children.Add(new UiNode(keys.Node("cj-edit-name-box"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-126f, 1f), 22f, 48f, 1f), Style = keys.Input,
            Text = cj.Name, Action = keys.TextAction, Argument = $"cj-rename:{cj.Id}", MaxLength = 36,
        });
        nameRow.Children.Add(new UiNode(keys.Node("cj-delete-btn"), UiNodeKind.Button)
        {
            Placement = P(72f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
            Text = "Delete", Action = keys.Do, Argument = "cj-delete",
        });
        into.Children.Add(nameRow);

        var optRow = new UiNode(keys.Node("cj-opt-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        optRow.Children.Add(new UiNode(keys.Node("cj-cap-btn"), UiNodeKind.Button)
        {
            Placement = P(112f, 22f, 0f, 1f), Style = keys.Small,
            Text = cj.Capacity == 0 ? "Limit: None" : $"Limit: {cj.Capacity}", Action = keys.Do, Argument = "cj-cap",
        });
        string guardText = cj.EffectiveGuardClass && !cj.GuardClass ? "Guard: Yes (duty)"
            : cj.GuardClass ? "Guard: Yes" : "Guard: No";
        optRow.Children.Add(new UiNode(keys.Node("cj-guard-btn"), UiNodeKind.Button)
        {
            Placement = P(120f, 22f, 116f, 1f), Style = cj.EffectiveGuardClass ? keys.SmallChosen : keys.Small,
            Text = guardText, Action = keys.Do, Argument = "cj-guard",
        });
        optRow.Children.Add(new UiNode(keys.Node("cj-steward-btn"), UiNodeKind.Button)
        {
            Placement = P(124f, 22f, 240f, 1f), Style = cj.StewardFills ? keys.SmallChosen : keys.Small,
            Text = cj.StewardFills ? "Steward fills: Yes" : "Steward fills: No", Action = keys.Do, Argument = "cj-steward",
        });
        into.Children.Add(optRow);

        into.Children.Add(new UiNode(keys.Node("cj-wage-note"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 20f), Style = keys.Note,
            Text = $"Wage: {HexBright}{cj.DailyWageEstimate:N0} cats/day{HexDim} (automatic from role and shift)",
        });

        var dutyHdr = new UiNode(keys.Node("cj-duty-hdr")) { Placement = P(UiLength.Fill, 22f), Pickable = false };
        dutyHdr.Children.Add(new UiNode(keys.Node("cj-duty-hdr-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-100f, 1f), 20f, 0f, 1f), Style = keys.Text,
            Text = $"{HexGold}Duties (priority order):",
        });
        dutyHdr.Children.Add(new UiNode(keys.Node("cj-add-duty-btn"), UiNodeKind.Button)
        {
            Placement = P(94f, 20f, Right: 0f, Top: 1f), Style = s_cjAddingDuty ? keys.SmallChosen : keys.Small,
            Text = s_cjAddingDuty ? "Hide picker" : "+ Add duty", Action = keys.Do, Argument = "cj-toggle-add",
        });
        into.Children.Add(dutyHdr);

        if (cj.Duties.Count == 0)
        {
            into.Children.Add(new UiNode(keys.Node("cj-duty-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "  No duties yet. Press + Add duty.",
            });
        }
        else
        {
            for (int i = 0; i < cj.Duties.Count; i++)
            {
                var d = cj.Duties[i];
                var drow = new UiNode(keys.Node($"cj-duty-{i}"))
                {
                    Placement = P(UiLength.Fill, 24f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-lbl-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-86f, 1f), 22f, 6f, 1f), Style = keys.Text,
                    Text = $"{HexGold}{i + 1}.{HexBright} {Esc(d.Label)}",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-up-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 58f, Top: 2f), Style = keys.Small, Text = "^",
                    Enabled = i > 0, Action = keys.Do, Argument = $"cj-up:{i}",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-dn-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 30f, Top: 2f), Style = keys.Small, Text = "v",
                    Enabled = i < cj.Duties.Count - 1, Action = keys.Do, Argument = $"cj-down:{i}",
                });
                drow.Children.Add(new UiNode(keys.Node($"cj-duty-rm-{i}"), UiNodeKind.Button)
                {
                    Placement = P(24f, 20f, Right: 2f, Top: 2f), Style = keys.Small, Text = "x",
                    Action = keys.Do, Argument = $"cj-rem-duty:{i}",
                });
                into.Children.Add(drow);
            }
        }

        if (s_cjAddingDuty)
        {
            into.Children.Add(new UiNode(keys.Node("cj-pick-tw-hdr"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "  Town-wide duties:",
            });
            for (int i = 0; i < CustomDuty.AllTownWide.Length; i++)
            {
                var k = CustomDuty.AllTownWide[i];
                bool has = cj.Duties.Any(d => d.Kind == k);
                into.Children.Add(new UiNode(keys.Node($"cj-pick-tw-{i}"), UiNodeKind.Button)
                {
                    Placement = P(UiLength.Fill, 20f), Style = has ? keys.SmallChosen : keys.Small,
                    Text = $"{(has ? "[added] " : "+ ")}{CustomDuty.TownWideLabel(k)}",
                    Enabled = !has, Action = keys.Do, Argument = $"cj-add-tw:{(int)k}",
                });
            }
            if (town.CustomDutyOptions.Count > 0)
            {
                into.Children.Add(new UiNode(keys.Node("cj-pick-bld-hdr"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "  Town buildings & posts:",
                });
                for (int i = 0; i < town.CustomDutyOptions.Count; i++)
                {
                    var opt = town.CustomDutyOptions[i];
                    bool has = cj.Duties.Any(d => d.Kind == opt.Kind && d.Site == opt.Site && d.Offer == opt.Offer);
                    into.Children.Add(new UiNode(keys.Node($"cj-pick-opt-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(UiLength.Fill, 20f), Style = has ? keys.SmallChosen : keys.Small,
                        Text = $"{(has ? "[added] " : "+ ")}{Esc(opt.Label)}",
                        Enabled = !has, Action = keys.Do, Argument = $"cj-add-opt:{i}",
                    });
                }
            }
        }
    }

    static void BuildWorkInspector(UiNode into, Keys keys, TownView town, WorkLine line)
    {
        bool unlimited = line.Kind is PostKind.Guard or PostKind.CaravanGuard or PostKind.RoadGuard
            || (line.Kind == PostKind.CustomJob && line.Capacity == int.MaxValue);
        bool isAnimal = line.Kind is PostKind.AnimalRole or PostKind.AnimalOffer;
        bool isGuard = line.Kind is PostKind.Guard or PostKind.GateGuard;

        // Inspector header row
        var head = new UiNode(keys.Node("insp-head")) { Placement = P(UiLength.Fill, 26f), Style = keys.GroupHead };
        head.Children.Add(new UiNode(keys.Node("insp-title"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-84f, 1f), 24f, 4f, 1f), Style = keys.Text,
            Text = $"{HexBright}{Esc(line.Name)} {HexDim}· {Esc(line.Where)}",
        });
        head.Children.Add(new UiNode(keys.Node("insp-cap"), UiNodeKind.Label)
        {
            Placement = P(78f, 24f, Right: 4f, Top: 1f), Style = keys.RightText,
            Text = unlimited ? $"{HexGold}{line.Holders.Count} assigned" : $"{HexGold}{line.Holders.Count} / {line.Capacity}",
        });
        into.Children.Add(head);

        // Station-specific controls
        if (isGuard)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours));
            into.Children.Add(new UiNode(keys.Node("people-duty-how"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note,
                Text = line.Kind == PostKind.GateGuard
                    ? "Flanks the inside of the gate facing out; sleeps in barracks first, else resident beds."
                    : "Patrols buildings on shift; sleeps in barracks first, else resident beds.",
            });

            var capRow = new UiNode(keys.Node("insp-cap-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            capRow.Children.Add(new UiNode(keys.Node("people-captain"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-108f, 1f), 22f, 0f, 1f), Style = keys.Text, Text = $"Captain: {Esc(town.Captain)}",
            });
            capRow.Children.Add(new UiNode(keys.Node("people-captain-title-btn"), UiNodeKind.Button)
            {
                Placement = P(104f, 22f, Right: 0f, Top: 1f), Style = s_editCaptainTitle ? keys.SmallChosen : keys.Small,
                Text = s_editCaptainTitle ? "Hide title" : "Captain title", Action = keys.Do, Argument = "toggle-captain-title",
            });
            into.Children.Add(capRow);
            if (s_editCaptainTitle)
                AddCompactTitleEditor(into, keys, "people-captain-title", FiefdomSystem.CaptainTitleKey,
                    town.Captain is "none" or "away" ? "Steve" : town.Captain, "Captain title");
        }
        else if (line.Kind == PostKind.CustomJob && line.CustomJob is { } cj)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours));
            BuildCustomJobEditor(into, keys, town, cj);
        }
        else if (line.Kind == PostKind.Counter)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours));
            var tier = FiefdomSystem.ShopTierOf(line.Sells);
            into.Children.Add(new UiNode(keys.Node("people-shop-status"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note,
                Text = $"Purse: {HexBright}{line.Purse:N0}c  {HexDim}|  Stock: {HexBright}{line.StockCount}  {HexDim}|  {HexGold}{tier.Label}",
            });
            AddGoodsGrid(into, keys, "people-sells", "sells", line.Sells);
            var surp = new UiNode(keys.Node("insp-surplus")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            surp.Children.Add(new UiNode(keys.Node("insp-surplus-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-72f, 1f), 22f, 0f, 1f), Style = keys.Text,
                Text = $"Buy town surplus ({FiefdomSettings.Current.MerchantWholesalePercent}% wholesale)",
            });
            surp.Children.Add(new UiNode(keys.Node("people-buy-surplus"), UiNodeKind.Button)
            {
                Placement = P(66f, 22f, Right: 0f, Top: 1f), Style = line.BuySurplus ? keys.SmallChosen : keys.Small,
                Text = line.BuySurplus ? "On" : "Off", Action = keys.Do, Argument = "buy-surplus",
            });
            into.Children.Add(surp);
        }
        else if (line.Kind == PostKind.Trader)
        {
            string destName = "Nearest friendly town";
            if (!string.IsNullOrEmpty(town.TraderDestination))
                destName = town.TradeTowns.FirstOrDefault(t => t.Id == town.TraderDestination)?.Name ?? "Nearest friendly town";
            var destRow = new UiNode(keys.Node("insp-dest")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            destRow.Children.Add(new UiNode(keys.Node("insp-dest-lbl"), UiNodeKind.Label)
            {
                Placement = P(90f, 22f, 0f, 1f), Style = keys.Text, Text = "Destination:",
            });
            destRow.Children.Add(new UiNode(keys.Node("people-trader-dest"), UiNodeKind.Button)
            {
                Placement = P(new UiLength(-94f, 1f), 22f, 94f, 1f), Style = !string.IsNullOrEmpty(town.TraderDestination) ? keys.SmallChosen : keys.Small,
                Text = destName, Action = keys.Do, Argument = "trader-dest",
            });
            into.Children.Add(destRow);
            into.Children.Add(new UiNode(keys.Node("people-trader-goods"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 18f), Style = keys.Note, Text = "Surplus goods to export:",
            });
            AddGoodsGrid(into, keys, "people-tgoods", "trader-goods", town.TraderGoods);
            int noteLine = 0;
            foreach (string part in WrapText("Each trader leads a caravan of their own. A caravan waits at home until you press Send out; Hold keeps it home once its current run is over.", InspectorNoteChars))
                into.Children.Add(new UiNode(keys.Node(noteLine++ == 0 ? "people-trader-caravans" : $"people-trader-caravans-{noteLine}"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 18f), Style = keys.Note, Text = part,
                });
            foreach (var cv in line.Caravans)
            {
                string where = cv.Stage.Length > 0 ? (cv.Approved ? cv.Stage : $"{cv.Stage}, then held") : cv.Approved ? "at home" : "held at home";
                string leader = cv.Leader.Length > 0 ? cv.Leader : "no trader";
                into.Children.Add(new UiNode(keys.Node($"insp-caravan-{cv.Number}"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 18f), Style = keys.Text,
                    Text = Esc($"Caravan {cv.Number}: {leader}, {CaravanCounts(cv)} · {where}"),
                });
            }
        }
        else if (line.Kind is PostKind.Machine or PostKind.Turret or PostKind.Offer or PostKind.Custom or PostKind.Cosmetic)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours));
        }
        else if (line.Kind == PostKind.PatrolLeader)
        {
            into.Children.Add(MakeShiftRow(keys, line.Hours));
            var defendRow = new UiNode(keys.Node("insp-patrol-defend")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
            defendRow.Children.Add(new UiNode(keys.Node("insp-patrol-defend-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-72f, 1f), 22f, 0f, 1f), Style = keys.Text, Text = "Come home to defend the town in a raid",
            });
            defendRow.Children.Add(new UiNode(keys.Node("people-patrol-defend"), UiNodeKind.Button)
            {
                Placement = P(66f, 22f, Right: 0f, Top: 1f), Style = line.PatrolsDefend ? keys.SmallChosen : keys.Small,
                Text = line.PatrolsDefend ? "On" : "Off", Action = keys.Do, Argument = "patrol-defend",
            });
            into.Children.Add(defendRow);
            int noteLine = 0;
            foreach (string part in WrapText($"Each leader takes a Road patrol along the road to the town you pick (click a leader's road to change it) and fights what it meets ({FiefdomSettings.Current.PatrolWagePerDay}c/day). A short road is walked back and forth all shift; a long one once a shift, resting at the far end.", InspectorNoteChars))
                into.Children.Add(new UiNode(keys.Node(noteLine++ == 0 ? "people-patrol-note" : $"people-patrol-note-{noteLine}"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 18f), Style = keys.Note, Text = part,
                });
            foreach (var pt in line.Patrols)
            {
                string leader = pt.Leader.Length > 0 ? pt.Leader : "no leader";
                string guards = pt.Guards == 1 ? "1 road guard" : $"{pt.Guards} road guards";
                string road = pt.RoadName.Length > 0 ? $"road to {pt.RoadName}" : "no road";
                int part = 0;
                foreach (string piece in WrapText($"Road patrol {pt.Number}: {leader}, {guards}, {road} · {pt.Stage}", InspectorNoteChars))
                    into.Children.Add(new UiNode(keys.Node(part++ == 0 ? $"insp-patrol-{pt.Number}" : $"insp-patrol-{pt.Number}-{part}"), UiNodeKind.Label)
                    {
                        Placement = P(UiLength.Fill, 18f), Style = keys.Text, Text = Esc(piece),
                    });
            }
        }
        else
        {
            string roleNote = line.Kind switch
            {
                PostKind.Jailor => $"Cages hostiles and feeds prisoners ({FiefdomSettings.Current.WagePerShift * 2}c/day).",
                PostKind.CaravanGuard => $"Each walks with their own caravan and rescues its downed ({FiefdomSettings.Current.WagePerShift * 2}c/day). Click a guard's caravan to move them (* = set by hand).",
                PostKind.BeastHandler => $"Feeds and trains town animals up to skill {FiefdomSettings.Current.BeastTrainingCap} ({FiefdomSettings.Current.WagePerShift * 2}c/day).",
                PostKind.Runner => $"Brings food to hungry townspeople and tidies ground items ({FiefdomSettings.Current.WagePerShift * 2}c/day).",
                PostKind.RoadGuard => $"Each walks the road with their own Road patrol, keeping its hours, and carries its downed home ({FiefdomSettings.Current.PatrolWagePerDay}c/day). Click a guard's patrol to move them (* = set by hand).",
                _ when line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal) => "Pack animals wearing a backpack haul extra goods for their own caravan's trader. Click an animal's caravan to move it (* = set by hand).",
                _ when line.Key.StartsWith(FiefdomSystem.GuardAnimalLine, StringComparison.Ordinal) => "Guard animals patrol and muster with your town guards.",
                _ when line.Key.StartsWith(FiefdomSystem.CaravanAnimalLine, StringComparison.Ordinal) => "Caravan guard animals walk and fight alongside their own caravan's trader. Click an animal's caravan to move it (* = set by hand).",
                _ => "Town animals assigned to this building's job.",
            };
            int noteLine = 0;
            foreach (string part in WrapText(roleNote, InspectorNoteChars))
                into.Children.Add(new UiNode(keys.Node(noteLine++ == 0 ? "insp-role-note" : $"insp-role-note-{noteLine}"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 18f), Style = keys.Note, Text = part,
                });
            if (line.Kind == PostKind.CaravanGuard || IsCaravanAnimalLine(line))
            {
                var arrangeRow = new UiNode(keys.Node("insp-caravan-arrange")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
                string caravanSummary = line.Caravans.Count == 0 ? "No caravans yet: assign a caravan trader."
                    : string.Join("  ", line.Caravans.Select(cv => $"{cv.Number}: {(cv.Leader.Length > 0 ? cv.Leader : "no trader")} ({(line.Kind == PostKind.CaravanGuard ? cv.Guards : line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal) ? cv.PackAnimals : cv.GuardAnimals)})"));
                arrangeRow.Children.Add(new UiNode(keys.Node("insp-caravan-summary"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-150f, 1f), 22f, 0f, 1f), Style = keys.Note, Text = Esc(caravanSummary),
                });
                arrangeRow.Children.Add(new UiNode(keys.Node("people-caravan-arrange"), UiNodeKind.Button)
                {
                    Placement = P(140f, 22f, Right: 2f, Top: 1f), Style = keys.Small,
                    Text = "Arrange evenly", Action = keys.Do, Argument = "caravan-arrange",
                });
                into.Children.Add(arrangeRow);
            }
            if (line.Kind == PostKind.RoadGuard)
            {
                var arrangeRow = new UiNode(keys.Node("insp-patrol-arrange")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
                string summary = line.Patrols.Count == 0 ? "No road patrols yet: assign a patrol leader."
                    : string.Join("  ", line.Patrols.Select(pt => $"{pt.Number}: {(pt.Leader.Length > 0 ? pt.Leader : "no leader")} ({pt.Guards})"));
                arrangeRow.Children.Add(new UiNode(keys.Node("insp-patrol-summary"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-150f, 1f), 22f, 0f, 1f), Style = keys.Note, Text = Esc(summary),
                });
                arrangeRow.Children.Add(new UiNode(keys.Node("people-patrol-arrange"), UiNodeKind.Button)
                {
                    Placement = P(140f, 22f, Right: 2f, Top: 1f), Style = keys.Small,
                    Text = "Arrange evenly", Action = keys.Do, Argument = "patrol-arrange",
                });
                into.Children.Add(arrangeRow);
            }
        }

        // Assigned holders section
        into.Children.Add(new UiNode(keys.Node("insp-assigned-head"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 18f), Style = keys.CardTitle, Text = "ASSIGNED",
        });

        if (line.Holders.Count == 0)
        {
            into.Children.Add(new UiNode(keys.Node("insp-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "Nobody assigned yet.",
            });
        }
        else
        {
            for (int j = 0; j < line.Holders.Count; j++)
            {
                var h = line.Holders[j];
                bool canSwap = !isGuard && !isAnimal && line.Hours == Hours.TwoShifts;
                bool caravanBtn = line.Kind is PostKind.Trader or PostKind.CaravanGuard or PostKind.PatrolLeader or PostKind.RoadGuard || IsCaravanAnimalLine(line);
                string status = h.Unpaid ? $" {HexBad}(unpaid)" : h.Eating ? $" {HexDim}(eating)" : "";
                string shiftStr = isAnimal ? "" : $" {HexDim}· {Names.Of(h.Shift)}";
                var wrow = new UiNode(keys.Node($"insp-wrow-{j}"))
                {
                    Placement = P(UiLength.Fill, 24f), Style = j % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                float btnsW = canSwap || caravanBtn ? 160f : 68f;
                wrow.Children.Add(new UiNode(keys.Node($"people-name-{j}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-btnsW - 8f, 1f), 22f, 6f, 1f), Style = keys.Text,
                    // A trader's or patrol leader's group is shown beside their name here only, so the job title preview keeps the bare name.
                    Text = $"{HexBright}{Esc(h.Name)}{line.Kind switch
                    {
                        PostKind.Trader when h.Group > 0 => $" (Caravan {h.Group})",
                        PostKind.PatrolLeader when h.Group > 0 => $" (Road patrol {h.Group})",
                        _ => "",
                    }}{shiftStr}{status}",
                });
                if (caravanBtn)
                {
                    string caravanText = line.Kind switch
                    {
                        PostKind.Trader => h.Approved ? "Hold" : "Send out",
                        PostKind.PatrolLeader => line.Patrols.FirstOrDefault(pt => pt.Number == h.Group) is { RoadName.Length: > 0 } led ? led.RoadName : "No road",
                        PostKind.RoadGuard => (h.Group == 0 ? "No patrol" : $"Patrol {h.Group}") + (h.Pinned ? "*" : ""),
                        _ => (h.Group == 0 ? "No caravan" : $"Caravan {h.Group}") + (h.Pinned ? "*" : ""),
                    };
                    wrow.Children.Add(new UiNode(keys.Node($"people-caravan-{j}"), UiNodeKind.Button)
                    {
                        Placement = P(88f, 20f, Right: 70f, Top: 2f),
                        Style = line.Kind == PostKind.Trader && !h.Approved ? keys.SmallChosen : keys.Small,
                        Text = caravanText, Action = keys.Do,
                        Argument = line.Kind switch
                        {
                            PostKind.Trader => $"caravan-approve:{j}",
                            PostKind.PatrolLeader => $"patrol-road:{j}",
                            PostKind.RoadGuard => $"patrol-cycle:{j}",
                            _ => IsCaravanAnimalLine(line) ? $"animal-caravan-cycle:{j}" : $"caravan-cycle:{j}",
                        },
                    });
                }
                if (canSwap)
                {
                    wrow.Children.Add(new UiNode(keys.Node($"people-swap-{j}"), UiNodeKind.Button)
                    {
                        Placement = P(64f, 20f, Right: 70f, Top: 2f), Style = keys.Small,
                        Text = h.Shift == Shift.Day ? "To night" : "To day", Action = keys.Do, Argument = $"swap:{j}",
                    });
                }
                string offArg = isAnimal ? $"animal-off:{j}" : isGuard ? $"guard-off:{j}" : $"take-off:{j}";
                wrow.Children.Add(new UiNode(keys.Node($"people-off-{j}"), UiNodeKind.Button)
                {
                    Placement = P(64f, 20f, Right: 2f, Top: 2f), Style = keys.Small,
                    Text = "Take off", Action = keys.Do, Argument = offArg,
                });
                into.Children.Add(wrow);
            }
        }

        // Inline Assign by name picker
        if (unlimited || line.Holders.Count < line.Capacity)
        {
            int avail = isAnimal ? town.FreeAnimals.Count : town.Unposted.Count;
            string pickLabel = s_picking ? "Close picker"
                : isAnimal ? $"+ Assign town animal ({avail} free)" : $"+ Assign by name ({avail} idle)";
            into.Children.Add(new UiNode(keys.Node("people-pick"), UiNodeKind.Button)
            {
                Placement = P(UiLength.Fill, 24f), Style = s_picking ? keys.SmallChosen : keys.Small,
                Text = pickLabel, Action = keys.Do, Argument = "pick",
            });
            if (s_picking)
            {
                if (avail == 0)
                {
                    into.Children.Add(new UiNode(keys.Node("people-pick-none"), UiNodeKind.Label)
                    {
                        Placement = P(UiLength.Fill, 20f), Style = keys.Note,
                        Text = isAnimal ? "No free town animals." : "Every resident already has a post.",
                    });
                }
                else if (isAnimal)
                {
                    bool packLine = line.Key.StartsWith(FiefdomSystem.PackAnimalLine, StringComparison.Ordinal);
                    for (int i = 0; i < Math.Min(town.FreeAnimals.Count, 24); i += 2)
                    {
                        var pair = town.FreeAnimals.Skip(i).Take(2)
                            .Select((a, k) => ($"people-person-{i + k}", packLine ? $"{a.Name}{(a.HasBackpack ? " [pack]" : "")}" : a.Name, $"add-animal:{i + k}", false))
                            .ToArray();
                        into.Children.Add(MakeButtonRow(keys, $"insp-apick-{i}", 22f, pair));
                    }
                }
                else
                {
                    for (int i = 0; i < Math.Min(town.Unposted.Count, 24); i += 2)
                    {
                        var pair = town.Unposted.Skip(i).Take(2)
                            .Select((p, k) => ($"people-person-{i + k}", p.Name, $"add-name:{i + k}", false))
                            .ToArray();
                        into.Children.Add(MakeButtonRow(keys, $"insp-pick-{i}", 22f, pair));
                    }
                }
            }
        }

        else if (isGuard)
        {
            into.Children.Add(new UiNode(keys.Node("people-full"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = "Every bed is taken: build more beds here for more guards.",
            });
        }

        // Uniform section
        string uniKey = isGuard ? FiefdomSystem.GuardUniformKey : line.UniformKey;
        string uniText = isGuard ? town.Uniform : line.Uniform;
        if (!isAnimal && uniKey.Length > 0)
            AddCompactUniformRow(into, keys, "people-uniform", "Uniform", uniText, uniKey);

        // Job title editor
        if (!isAnimal && line.TitleKey.Length > 0)
            AddCompactTitleEditor(into, keys, "people-title-edit", line.TitleKey, line.Holders.Count > 0 ? line.Holders[0].Name : "Bob", "Job title");
    }

    static UiNode MakeShiftRow(Keys keys, Hours current)
    {
        Hours[] all = [Hours.DayAndNight, Hours.Day, Hours.Night, Hours.TwoShifts];
        return MakeButtonRow(keys, "insp-shifts", 22f,
            [.. all.Select(h => ($"people-hours-{(int)h}", HoursShort(h), $"set-hours:{(int)h}", current == h))]);
    }

    static void AddGoodsGrid(UiNode into, Keys keys, string idPrefix, string verb, Goods current)
    {
        Goods[] kinds = [Goods.Food, Goods.Medicine, Goods.Drugs, Goods.Weapons, Goods.Armour, Goods.Bags, Goods.Robotics, Goods.Other];
        var row1 = kinds[..4].Select(k => ($"{idPrefix}-{(int)k}", GoodsName(k), $"{verb}:{(int)k}", (current & k) != 0)).ToArray();
        var row2 = kinds[4..].Select(k => ($"{idPrefix}-{(int)k}", GoodsName(k), $"{verb}:{(int)k}", (current & k) != 0)).ToArray();
        into.Children.Add(MakeButtonRow(keys, $"{idPrefix}-r1", 22f, row1));
        into.Children.Add(MakeButtonRow(keys, $"{idPrefix}-r2", 22f, row2));
    }

    static void AddCompactUniformRow(UiNode into, Keys keys, string prefix, string label, string uniformText, string uniformKey)
    {
        var row = new UiNode(keys.Node(prefix + "-row")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        bool has = uniformText.Length > 0;
        float btnW = has ? 148f : 106f;
        row.Children.Add(new UiNode(keys.Node(prefix), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-btnW - 6f, 1f), 22f, 0f, 1f), Style = keys.Note,
            Text = has ? $"{label}: {HexInk}{Esc(uniformText)}" : $"{label}: none",
        });
        row.Children.Add(new UiNode(keys.Node(prefix + "-set"), UiNodeKind.Button)
        {
            Placement = P(has ? 92f : 104f, 22f, Right: has ? 52f : 0f, Top: 1f), Style = keys.Small,
            Text = has ? "Use selected" : "Use selected", Action = keys.Do, Argument = $"set-uniform:{uniformKey}",
        });
        if (has)
        {
            row.Children.Add(new UiNode(keys.Node(prefix + "-clear"), UiNodeKind.Button)
            {
                Placement = P(48f, 22f, Right: 0f, Top: 1f), Style = keys.Small,
                Text = "Clear", Action = keys.Do, Argument = $"clear-uniform:{uniformKey}",
            });
        }
        into.Children.Add(row);
    }

    static void AddCompactTitleEditor(UiNode into, Keys keys, string idPrefix, string titleKey, string sampleName, string heading)
    {
        var cur = CurrentTitle(titleKey);
        var head = new UiNode(keys.Node(idPrefix + "-head-row")) { Placement = P(UiLength.Fill, 18f), Pickable = false };
        head.Children.Add(new UiNode(keys.Node(idPrefix + "-head"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(0f, 0.46f), 18f, 0f, 0f), Style = keys.Note, Text = $"{heading} (all towns):",
        });
        head.Children.Add(new UiNode(keys.Node(idPrefix + "-preview"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(0f, 0.54f), 18f, new UiLength(0f, 0.46f), 0f), Style = keys.RightText,
            Text = cur.IsEmpty ? $"{HexDim}Shown as: {Esc(sampleName)}" : $"{HexGold}Shown as: {Esc(cur.Format(sampleName))}",
        });
        into.Children.Add(head);

        var row = new UiNode(keys.Node(idPrefix + "-inputs")) { Placement = P(UiLength.Fill, 24f), Pickable = false };
        row.Children.Add(new UiNode(keys.Node(idPrefix + "-lbl1"), UiNodeKind.Label)
        {
            Placement = P(52f, 22f, 0f, 1f), Style = keys.Note, Text = "Prefix:",
        });
        row.Children.Add(new UiNode(keys.Node(idPrefix + "-before"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-82f, 0.50f), 22f, 54f, 1f), Style = keys.Input, Text = cur.Before,
            Action = keys.TextAction, Argument = $"before:{titleKey}", MaxLength = 24,
        });
        row.Children.Add(new UiNode(keys.Node(idPrefix + "-lbl2"), UiNodeKind.Label)
        {
            Placement = P(52f, 22f, new UiLength(-24f, 0.50f), 1f), Style = keys.Note, Text = "Suffix:",
        });
        row.Children.Add(new UiNode(keys.Node(idPrefix + "-after"), UiNodeKind.TextBox)
        {
            Placement = P(new UiLength(-82f, 0.50f), 22f, new UiLength(30f, 0.50f), 1f), Style = keys.Input, Text = cur.After,
            Action = keys.TextAction, Argument = $"after:{titleKey}", MaxLength = 24,
        });
        row.Children.Add(new UiNode(keys.Node(idPrefix + "-clear"), UiNodeKind.Button)
        {
            Placement = P(46f, 22f, Right: 0f, Top: 1f), Style = keys.Small, Text = "Clear", Action = keys.Do, Argument = $"title-clear:{titleKey}",
        });
        into.Children.Add(row);
    }

    #endregion

    #region Tab 2: Residents

    static void BuildResidentsTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        bool showSlaves = town.Slaves.Count > 0 || town.EnslavePrisoners;
        if (!showSlaves && s_resSubTab == 3) s_resSubTab = 0;
        bool showPrisoners = town.Prisoners.Count > 0;
        if (!showPrisoners && s_resSubTab == 4) s_resSubTab = 0;
        bool showLaw = town.Crimes.Count > 0;
        if (!showLaw && s_resSubTab == 5) s_resSubTab = 0;

        // Top sub-tabs + People search/filter
        float x = 0f;
        const float barH = 26f;
        (string Id, string Label, int Val, bool Show)[] subs =
        [
            ("res-sub-0", $"People ({town.People.Count})", 0, true),
            ("res-sub-1", $"Homes ({town.Homes.Count})", 1, true),
            ("res-sub-2", $"Animals ({town.Animals.Count}/{town.AnimalCap})", 2, true),
            ("res-sub-3", $"Slaves ({town.Slaves.Count})", 3, showSlaves),
            ("res-sub-4", $"Prisoners ({town.Prisoners.Count})", 4, showPrisoners),
            ("res-sub-5", $"Law ({town.Crimes.Count})", 5, showLaw),
        ];
        foreach (var s in subs)
        {
            if (!s.Show) continue;
            float sw = Math.Max(78f, s.Label.Length * 7.5f + 18f);
            parent.Children.Add(new UiNode(keys.Node(s.Id), UiNodeKind.Button)
            {
                Placement = P(sw, barH, x, 0f), Style = s_resSubTab == s.Val ? keys.SmallChosen : keys.Small,
                Text = s.Label, Action = keys.Do, Argument = $"res-sub:{s.Val}",
            });
            x += sw + 4f;
        }

        if (s_resSubTab == 0)
        {
            float right = 0f;
            (string Id, string Label, int Val, float W)[] rfilt =
            [
                ("res-f-2", "Idle", 2, 44f),
                ("res-f-1", "Working", 1, 64f),
                ("res-f-0", "All", 0, 38f),
            ];
            foreach (var rf in rfilt)
            {
                parent.Children.Add(new UiNode(keys.Node(rf.Id), UiNodeKind.Button)
                {
                    Placement = P(rf.W, barH, Right: right, Top: 0f), Style = s_resFilter == rf.Val ? keys.SmallChosen : keys.Small,
                    Text = rf.Label, Action = keys.Do, Argument = $"res-filter:{rf.Val}",
                });
                right += rf.W + 2f;
            }
            right += 6f;
            if (s_resSearch.Length > 0)
            {
                parent.Children.Add(new UiNode(keys.Node("res-search-clr"), UiNodeKind.Button)
                {
                    Placement = P(21f, barH, Right: right, Top: 0f), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:res",
                });
                right += 24f;
            }
            parent.Children.Add(new UiNode(keys.Node("res-search"), UiNodeKind.TextBox)
            {
                Placement = P(156f, barH, Right: right, Top: 0f), Style = keys.Input, Text = s_resSearch,
                Action = keys.TextAction, Argument = "search:res", MaxLength = 40,
            });
            parent.Children.Add(new UiNode(keys.Node("res-search-lbl"), UiNodeKind.Label)
            {
                Placement = P(58f, barH, Right: right + 160f, Top: 0f), Style = keys.Note, Text = "Search:",
            });
        }

        const float cardY = barH + 8f;
        float cardH = Math.Max(100f, h - cardY);
        var card = new UiNode(keys.Node("res-card")) { Placement = P(w, cardH, 0f, cardY), Style = keys.Card };
        var rhead = new UiNode(keys.Node("res-col-head")) { Placement = P(w - 6f, 22f, 3f, 3f), Style = keys.HeaderBar, Pickable = false };
        if (s_resSubTab == 0)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(0f, 0.34f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "NAME" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(new UiLength(-166f, 0.66f), 20f, new UiLength(8f, 0.34f), 1f), Style = keys.CardTitle, Text = "ASSIGNED POST" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-3"), UiNodeKind.Label) { Placement = P(120f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = $"{HexDim}STATUS" });
        }
        else if (s_resSubTab == 1)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-220f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "BUILDING" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(210f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = $"{HexDim}BEDS OCCUPIED" });
        }
        else if (s_resSubTab == 2)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(0f, 0.44f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "ANIMAL" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(new UiLength(-104f, 0.56f), 20f, new UiLength(8f, 0.44f), 1f), Style = keys.CardTitle, Text = "ROLE" });
        }
        else if (s_resSubTab == 4)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-206f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "PRISONER & SENTENCE" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(196f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = $"{HexDim}SENTENCE" });
        }
        else if (s_resSubTab == 5)
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-280f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "CAUGHT RESIDENT & OFFENSE" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(270f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = $"{HexDim}JUDGMENT" });
        }
        else
        {
            rhead.Children.Add(new UiNode(keys.Node("res-ch-1"), UiNodeKind.Label) { Placement = P(new UiLength(-84f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = "NAME & STATUS" });
            rhead.Children.Add(new UiNode(keys.Node("res-ch-2"), UiNodeKind.Label) { Placement = P(76f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = $"{HexDim}ACTION" });
        }
        card.Children.Add(rhead);

        var scroll = new UiNode(keys.Node("res-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(w - 6f, cardH - 30f, 3f, 27f), Flow = UiFlow.Column, Gap = Px(1f), ScrollBar = true, ScrollStep = Px(28f),
        };

        if (s_resSubTab == 0)
        {
            string q = s_resSearch.Trim();
            int shown = 0;
            for (int i = 0; i < town.People.Count; i++)
            {
                var p = town.People[i];
                bool working = p.Post.Length > 0;
                if (s_resFilter == 1 && !working) continue;
                if (s_resFilter == 2 && working) continue;
                if (q.Length > 0 && !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.Post.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;

                var row = new UiNode(keys.Node($"res-person-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                row.Children.Add(new UiNode(keys.Node($"res-person-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(0f, 0.34f), 24f, 8f, 1f), Style = keys.Text, Text = $"{HexBright}{Esc(p.Name)}",
                });
                row.Children.Add(new UiNode(keys.Node($"res-post-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-166f, 0.66f), 24f, new UiLength(8f, 0.34f), 1f), Style = keys.Text,
                    Text = working ? $"{HexInk}{Esc(p.Post)}" : $"{HexDim}No post",
                });
                row.Children.Add(new UiNode(keys.Node($"res-state-{i}"), UiNodeKind.Label)
                {
                    Placement = P(68f, 24f, Right: p.FromPlayer ? 92f : 8f, Top: 1f), Style = keys.RightText,
                    Text = working ? $"{HexGood}Working" : $"{HexGold}Idle",
                });
                if (p.FromPlayer)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-reclaim-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(82f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Rejoin squad", Action = keys.Do, Argument = $"reclaim:{i}",
                    });
                }
                scroll.Children.Add(row);
                shown++;
            }
            if (shown == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-people-empty"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note,
                    Text = town.People.Count == 0 ? "  No residents yet." : "  No residents match the current filter.",
                });
            }
        }
        else if (s_resSubTab == 1)
        {
            if (town.Homes.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-nohome"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No homes yet: select a building with beds and let residents live there.",
                });
            }
            else
            {
                for (int i = 0; i < town.Homes.Count; i++)
                {
                    var hm = town.Homes[i];
                    int free = Math.Max(0, hm.Beds - hm.Residents);
                    var row = new UiNode(keys.Node($"res-home-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    row.Children.Add(new UiNode(keys.Node($"res-home-n-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-220f, 1f), 24f, 8f, 1f), Style = keys.Text, Text = $"{HexBright}{Esc(hm.Name)}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-home-b-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(210f, 24f, Right: 8f, Top: 1f), Style = keys.RightText,
                        Text = $"{hm.Residents} / {hm.Beds} beds ({(free > 0 ? HexGood : HexDim)}{free} free{HexInk})",
                    });
                    scroll.Children.Add(row);
                }
            }

            scroll.Children.Add(new UiNode(keys.Node("res-beds-hdr"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f, Top: 8f), Style = keys.Text, Text = $"  {HexGold}Town Beds",
            });
            scroll.Children.Add(new UiNode(keys.Node("res-beds-caveat"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 22f), Style = keys.Note,
                Text = "  Forbid beds to keep townsfolk out (assignments pause until allowed). Robots and animals cannot be assigned to regular beds.",
            });

            if (town.TownBeds.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-beds-empty"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No built beds in this town yet.",
                });
            }
            else
            {
                if (s_bedPickSite is not null && !town.TownBeds.Any(b => b.Site == s_bedPickSite))
                    s_bedPickSite = null;

                for (int i = 0; i < town.TownBeds.Count; i++)
                {
                    var bed = town.TownBeds[i];
                    bool picking = s_bedPickSite == bed.Site;

                    string statusText;
                    if (bed.IsRepairBed)
                        statusText = bed.Forbidden ? $"{HexBad}Forbidden (repair bed){HexInk}" : $"{HexDim}Repair bed (forbid only){HexInk}";
                    else if (bed.Owners.Count == 0)
                        statusText = bed.Forbidden ? $"{HexBad}Forbidden{HexInk}" : $"{HexDim}Anyone{HexInk}";
                    else
                    {
                        string names = string.Join(", ", bed.Owners.Select(o => o.Name));
                        statusText = bed.Forbidden
                            ? $"{HexBad}Forbidden{HexInk} {HexDim}(paused: {Esc(names)}){HexInk}"
                            : $"{HexGood}{Esc(names)}{HexInk}";
                    }

                    var row = new UiNode(keys.Node($"res-bed-{i}"))
                    {
                        Placement = P(UiLength.Fill, 28f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    row.Children.Add(new UiNode(keys.Node($"res-bed-name-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-250f, 1f), 24f, 8f, 2f), Style = keys.Text,
                        Text = $"{HexBright}{Esc(bed.Name)} {HexDim}({Esc(bed.BuildingName)}){HexInk}  {statusText}",
                    });

                    float rightX = 8f;
                    row.Children.Add(new UiNode(keys.Node($"res-bed-forbid-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(70f, 22f, Right: rightX, Top: 3f),
                        Style = bed.Forbidden ? keys.SmallChosen : keys.Small,
                        Text = bed.Forbidden ? "Allow" : "Forbid",
                        Action = keys.Do,
                        Argument = $"bed-forbid:{i}",
                    });
                    rightX += 76f;

                    if (!bed.IsRepairBed)
                    {
                        row.Children.Add(new UiNode(keys.Node($"res-bed-assign-{i}"), UiNodeKind.Button)
                        {
                            Placement = P(70f, 22f, Right: rightX, Top: 3f),
                            Style = picking ? keys.SmallChosen : keys.Small,
                            Text = picking ? "Close" : "Assign",
                            Action = keys.Do,
                            Argument = $"bed-assign:{i}",
                        });
                        rightX += 76f;

                        if (bed.Owners.Count > 0)
                        {
                            row.Children.Add(new UiNode(keys.Node($"res-bed-clear-{i}"), UiNodeKind.Button)
                            {
                                Placement = P(62f, 22f, Right: rightX, Top: 3f),
                                Style = keys.Small,
                                Text = "Clear",
                                Action = keys.Do,
                                Argument = $"bed-clear:{i}",
                            });
                        }
                    }

                    scroll.Children.Add(row);

                    if (picking && !bed.IsRepairBed)
                    {
                        scroll.Children.Add(new UiNode(keys.Node($"res-bed-pick-note-{i}"), UiNodeKind.Label)
                        {
                            Placement = P(UiLength.Fill, 22f), Style = keys.Note,
                            Text = "    Assign residents to this bed (robots and animals cannot use regular beds):",
                        });

                        if (town.BedEligibleResidents.Count == 0)
                        {
                            scroll.Children.Add(new UiNode(keys.Node($"res-bed-pick-none-{i}"), UiNodeKind.Label)
                            {
                                Placement = P(UiLength.Fill, 24f), Style = keys.Note,
                                Text = "    No eligible organic residents in this town.",
                            });
                        }
                        else
                        {
                            var assignedSet = new HashSet<ulong>(bed.Owners.Select(o => o.Id));
                            for (int rIdx = 0; rIdx < town.BedEligibleResidents.Count; rIdx++)
                            {
                                var (rid, rname) = town.BedEligibleResidents[rIdx];
                                bool isAssigned = assignedSet.Contains(rid);
                                var pickRow = new UiNode(keys.Node($"res-bed-pick-row-{i}-{rIdx}"))
                                {
                                    Placement = P(UiLength.Fill, 24f), Style = keys.RowOdd,
                                };
                                pickRow.Children.Add(new UiNode(keys.Node($"res-bed-pick-{i}-{rIdx}"), UiNodeKind.Button)
                                {
                                    Placement = P(240f, 20f, 20f, 2f),
                                    Style = isAssigned ? keys.SmallChosen : keys.Small,
                                    Text = $"{(isAssigned ? "[x]" : "[ ]")} {Esc(rname)}",
                                    Action = keys.Do,
                                    Argument = $"bed-toggle:{i},{rid}",
                                });
                                scroll.Children.Add(pickRow);
                            }
                        }
                    }
                }
            }
        }
        else if (s_resSubTab == 2)
        {
            if (town.Animals.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-noanimal"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No town animals yet. Right-click your animal in town and choose Settle in town.",
                });
            }
            else
            {
                for (int i = 0; i < town.Animals.Count; i++)
                {
                    var a = town.Animals[i];
                    string tags = a.Robot ? " [machine]" : a.HasBackpack ? " [backpack]" : "";
                    var row = new UiNode(keys.Node($"res-animal-row-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    row.Children.Add(new UiNode(keys.Node($"res-animal-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(0f, 0.44f), 24f, 8f, 1f), Style = keys.Text,
                        Text = $"{HexBright}{Esc(a.Name)} {HexDim}({Esc(a.Race)}{tags})",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-animal-role-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-104f, 0.56f), 24f, new UiLength(8f, 0.44f), 1f), Style = keys.Text, Text = Esc(a.Role),
                    });
                    if (a.FromPlayer)
                    {
                        row.Children.Add(new UiNode(keys.Node($"res-reclaim-animal-{i}"), UiNodeKind.Button)
                        {
                            Placement = P(86f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Rejoin squad", Action = keys.Do, Argument = $"reclaim-animal:{i}",
                        });
                    }
                    scroll.Children.Add(row);
                }
            }
        }
        else if (s_resSubTab == 4)
        {
            for (int i = 0; i < town.Prisoners.Count; i++)
            {
                var pr = town.Prisoners[i];
                var row = new UiNode(keys.Node($"res-prisoner-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                string faction = pr.Faction.Length == 0 ? "" : $" {HexDim}· {HexInk}{Esc(pr.Faction)}{(pr.Enemy ? " (enemy)" : "")}";
                row.Children.Add(new UiNode(keys.Node($"res-prisoner-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-206f, 1f), 24f, 8f, 1f), Style = keys.Text,
                    Text = $"{HexBright}{Esc(pr.Name)}{faction} {HexDim}· {HexInk}{Esc(SentenceText(pr, town))}",
                });
                row.Children.Add(new UiNode(keys.Node($"res-sentence-{i}"), UiNodeKind.Button)
                {
                    Placement = P(126f, 20f, Right: 70f, Top: 3f), Style = pr.ByPlayer ? keys.SmallChosen : keys.Small,
                    Text = !pr.ByPlayer ? "Steward decides" : pr.Sentence == Sentence.Enslave ? "Enslave" : "Keep caged",
                    Action = keys.Do, Argument = $"sentence:{IdText(pr.Id)}",
                });
                row.Children.Add(new UiNode(keys.Node($"res-let-go-{i}"), UiNodeKind.Button)
                {
                    Placement = P(62f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Let go", Action = keys.Do, Argument = $"let-go:{IdText(pr.Id)}",
                });
                scroll.Children.Add(row);
            }
        }
        else if (s_resSubTab == 5)
        {
            for (int i = 0; i < town.Crimes.Count; i++)
            {
                var cr = town.Crimes[i];
                var row = new UiNode(keys.Node($"res-crime-row-{i}"))
                {
                    Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                };
                row.Children.Add(new UiNode(keys.Node($"res-crime-{i}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-286f, 1f), 24f, 8f, 1f), Style = keys.Text,
                    Text = $"{HexBright}{Esc(cr.CulpritName)} {HexDim}· {HexBad}{Esc(cr.Offense)} {HexDim}(by {Esc(cr.Witness)}; {Esc(cr.SentenceStatus)})",
                });
                if (cr.Caged)
                {
                    row.Children.Add(new UiNode(keys.Node($"res-crime-rel-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(60f, 20f, Right: 214f, Top: 3f), Style = keys.Small, Text = "Release",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Release}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-fine-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 158f, Top: 3f), Style = keys.Small, Text = "Fine",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Fine}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-keep-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 102f, Top: 3f), Style = cr.Indefinite ? keys.SmallChosen : keys.Small, Text = "Keep",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.KeepCaged}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-exile-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(46f, 20f, Right: 52f, Top: 3f), Style = keys.Small, Text = "Exile",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Exile}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-enslave-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(46f, 20f, Right: 4f, Top: 3f), Style = keys.Danger, Text = "Slave",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Enslave}",
                    });
                }
                else
                {
                    row.Children.Add(new UiNode(keys.Node($"res-crime-fine-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 214f, Top: 3f), Style = keys.Small, Text = "Fine",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Fine}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-strip-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(52f, 20f, Right: 158f, Top: 3f), Style = keys.Small, Text = "Strip",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.StripPost}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-cage-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(50f, 20f, Right: 104f, Top: 3f), Style = keys.Small, Text = "Cage",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Arrest}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-exile-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(48f, 20f, Right: 52f, Top: 3f), Style = keys.Small, Text = "Exile",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Exile}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-crime-drop-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(44f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Drop",
                        Action = keys.Do, Argument = $"crime:{cr.Serial}:{(int)CrimeAction.Dismiss}",
                    });
                }
                scroll.Children.Add(row);
            }
        }
        else
        {
            if (town.Slaves.Count == 0)
            {
                scroll.Children.Add(new UiNode(keys.Node("res-noslaves"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 26f), Style = keys.Note, Text = "  No enslaved workers in town.",
                });
            }
            else
            {
                for (int i = 0; i < town.Slaves.Count; i++)
                {
                    var s = town.Slaves[i];
                    var row = new UiNode(keys.Node($"res-slave-row-{i}"))
                    {
                        Placement = P(UiLength.Fill, 26f), Style = i % 2 == 0 ? keys.RowEven : keys.RowOdd,
                    };
                    row.Children.Add(new UiNode(keys.Node($"res-slave-{i}"), UiNodeKind.Label)
                    {
                        Placement = P(new UiLength(-84f, 1f), 24f, 8f, 1f), Style = keys.Text,
                        Text = $"{HexBright}{Esc(s.Name)} {HexDim}· {HexInk}{Esc(s.Status)}",
                    });
                    row.Children.Add(new UiNode(keys.Node($"res-free-slave-{i}"), UiNodeKind.Button)
                    {
                        Placement = P(68f, 20f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Free", Action = keys.Do, Argument = $"free-slave:{IdText(s.Id)}",
                    });
                    scroll.Children.Add(row);
                }
            }
        }

        card.Children.Add(scroll);
        parent.Children.Add(card);
    }

    #endregion

    #region Tab 3: Settlers (includes Allowed Races)

    static void BuildSettlersTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        const float gap = 10f;
        float leftW = MathF.Floor((w - gap) * 0.52f);
        float rightW = w - gap - leftW;

        // Left card: single-line settler rules and steward
        var left = MakeCard(keys, "set-left", "SETTLER RULES AND STEWARD", "", 0f, 0f, leftW, h);
        var lscroll = new UiNode(keys.Node("set-left-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 10f, h - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(4f), Padding = Px(3f), ScrollBar = true, ScrollStep = Px(26f),
        };

        // Settlers Open/Closed
        var rOpen = MakeSettingRow(keys, "set-r-open", 0, "Settlers");
        rOpen.Children.Add(new UiNode(keys.Node("set-open"), UiNodeKind.Button)
        {
            Placement = P(78f, 22f, Right: 4f, Top: 3f), Style = town.Open ? keys.SmallChosen : keys.Small,
            Text = town.Open ? "Open" : "Closed", Action = keys.Do, Argument = "open",
        });
        lscroll.Children.Add(rOpen);

        lscroll.Children.Add(new UiNode(keys.Node("set-next"), UiNodeKind.Label)
        {
            Placement = P(UiLength.Fill, 20f), Style = keys.Note, Text = $"  {Esc(town.NextGroup)}",
        });

        // Resident cap
        var rCap = MakeSettingRow(keys, "set-r-cap", 1, "Resident cap");
        rCap.Children.Add(new UiNode(keys.Node("set-cap-down"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 96f, Top: 3f), Style = keys.Small, Text = "-5", Action = keys.Do, Argument = "cap:-5",
        });
        rCap.Children.Add(new UiNode(keys.Node("set-cap"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, Right: 38f, Top: 3f), Style = keys.CenterText, Text = $"{town.Residents} / {town.Cap}",
        });
        rCap.Children.Add(new UiNode(keys.Node("set-cap-up"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = "+5", Action = keys.Do, Argument = "cap:5",
        });
        lscroll.Children.Add(rCap);

        // Animal cap
        var rACap = MakeSettingRow(keys, "set-r-acap", 2, "Animal cap");
        rACap.Children.Add(new UiNode(keys.Node("set-acap-down"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 96f, Top: 3f), Style = keys.Small, Text = "-2", Action = keys.Do, Argument = "animal-cap:-2",
        });
        rACap.Children.Add(new UiNode(keys.Node("set-acap"), UiNodeKind.Label)
        {
            Placement = P(56f, 22f, Right: 38f, Top: 3f), Style = keys.CenterText, Text = $"{town.Animals.Count} / {town.AnimalCap}",
        });
        rACap.Children.Add(new UiNode(keys.Node("set-acap-up"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = "+2", Action = keys.Do, Argument = "animal-cap:2",
        });
        lscroll.Children.Add(rACap);

        // Arrival pace
        var rPace = MakeSettingRow(keys, "set-r-pace", 3, "Arrival pace");
        rPace.Children.Add(new UiNode(keys.Node("set-pace"), UiNodeKind.Button)
        {
            Placement = P(96f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = town.Pace.ToString(), Action = keys.Do, Argument = "pace",
        });
        lscroll.Children.Add(rPace);

        // Weather & harmed settlers
        string weatherLabel = town.Harms.Length > 0 ? $"Weather ({town.Harms})" : $"Weather ({town.Region}: none)";
        var rWeather = MakeSettingRow(keys, "set-r-weather", 4, weatherLabel);
        rWeather.Children.Add(new UiNode(keys.Node("set-harmed"), UiNodeKind.Button)
        {
            Placement = P(132f, 22f, Right: 4f, Top: 3f), Style = town.AllowHarmed ? keys.SmallChosen : keys.Small,
            Text = town.AllowHarmed ? "Allow harmed: Yes" : "Allow harmed: No", Action = keys.Do, Argument = "harmed",
        });
        lscroll.Children.Add(rWeather);

        // Town pull
        var rPull = MakeSettingRow(keys, "set-r-pull", 5, "Town pull");
        rPull.Children.Add(new UiNode(keys.Node("set-pull"), UiNodeKind.Label)
        {
            Placement = P(90f, 22f, Right: 8f, Top: 3f), Style = keys.RightText, Text = $"{HexGold}{town.Pull} / 100",
        });
        lscroll.Children.Add(rPull);
        if (town.PullReasons.Count > 0)
        {
            int maxPullChars = Math.Max(28, (int)((leftW - 36f) / 6.8f));
            int pi = 0;
            foreach (string chunk in WrapText(string.Join(", ", town.PullReasons), maxPullChars))
            {
                lscroll.Children.Add(new UiNode(keys.Node($"set-pull-why-{pi++}"), UiNodeKind.Label)
                {
                    Placement = P(UiLength.Fill, 17f), Style = keys.Note, Text = $"  {Esc(chunk)}",
                });
            }
        }

        // Steward
        var rStew = MakeSettingRow(keys, "set-r-steward", 6, $"Steward: {town.Steward}");
        if (!town.StewardId.IsNone)
        {
            rStew.Children.Add(new UiNode(keys.Node("set-steward-clear"), UiNodeKind.Button)
            {
                Placement = P(74f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = "Remove", Action = keys.Do, Argument = "steward-clear",
            });
        }
        lscroll.Children.Add(rStew);
        int si = 0, maxNoteChars = Math.Max(28, (int)((leftW - 36f) / 6.8f));
        foreach (string chunk in WrapText(town.StewardNote, maxNoteChars))
        {
            lscroll.Children.Add(new UiNode(keys.Node(si == 0 ? "set-steward-note" : $"set-steward-note-{si}"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 17f), Style = keys.Note, Text = $"  {Esc(chunk)}",
            });
            si++;
        }

        string stewardSample = town.Steward is "none" or "away" ? "Bob"
            : town.Steward.IndexOf(" (", StringComparison.Ordinal) is int paren and > 0 ? town.Steward[..paren] : town.Steward;
        AddCompactTitleEditor(lscroll, keys, "set-steward-title", FiefdomSystem.StewardTitleKey, stewardSample, "Steward title");

        left.Children.Add(lscroll);
        parent.Children.Add(left);

        // Right card: Allowed Races (scrollable, grouped by race group)
        int keptCount = town.Races.Count(r => r.Blocked);
        string raceSummary = town.Races.Count == 0 ? "None in region" : $"{town.Races.Count - keptCount} welcome, {keptCount} out";
        var right = MakeCard(keys, "set-right", "ALLOWED RACES (SETTLERS)", raceSummary, leftW + gap, 0f, rightW, h);
        var rscroll = new UiNode(keys.Node("race-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 10f, h - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(4f), Padding = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };

        if (town.Races.Count == 0)
        {
            rscroll.Children.Add(new UiNode(keys.Node("race-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f), Style = keys.Note, Text = "  No settler groups come from this region.",
            });
        }
        else
        {
            int n = 0;
            foreach (var group in town.Races.GroupBy(r => r.Group))
            {
                var races = group.ToList();
                int kept = races.Count(r => r.Blocked);
                string state = kept == 0 ? "All welcome" : kept == races.Count ? "All kept out" : $"{kept}/{races.Count} out";
                var gh = new UiNode(keys.Node($"race-gh-{n}")) { Placement = P(UiLength.Fill, 24f), Style = keys.GroupHead };
                gh.Children.Add(new UiNode(keys.Node($"race-gh-lbl-{n}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-112f, 1f), 22f, 6f, 1f), Style = keys.CardTitle, Text = group.Key.ToUpperInvariant(),
                });
                gh.Children.Add(new UiNode(keys.Node($"race-group-{n++}"), UiNodeKind.Button)
                {
                    Placement = P(102f, 20f, Right: 4f, Top: 2f), Style = kept == 0 ? keys.SmallChosen : keys.Small,
                    Text = state, Action = keys.Do, Argument = $"group:{group.Key}",
                });
                rscroll.Children.Add(gh);

                for (int i = 0; i < races.Count; i += 2)
                {
                    var pair = races.Skip(i).Take(2)
                        .Select(r => ($"race-{n++}", r.Blocked ? $"{r.Name}: out" : r.Name, $"race:{r.Id}", !r.Blocked))
                        .ToArray();
                    rscroll.Children.Add(MakeButtonRow(keys, $"race-row-{n}", 24f, pair));
                }
            }
        }

        right.Children.Add(rscroll);
        parent.Children.Add(right);
    }

    #endregion

    #region Tab 4: Policies

    static void BuildPoliciesTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        // Compact top card: Enslavement toggle + Slave uniform + Town Law policy
        // The Town law row shows only while crime can happen (a mod supplies resident traits) or a caught case is still open.
        bool lawShown = town.LawShown;
        float topH = lawShown ? 94f : 66f;
        var top = new UiNode(keys.Node("pol-top")) { Placement = P(w, topH, 0f, 0f), Style = keys.Card };
        var r1 = new UiNode(keys.Node("pol-r1")) { Placement = P(w - 12f, 26f, 6f, 6f), Style = keys.RowEven };
        r1.Children.Add(new UiNode(keys.Node("pol-ens-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-78f, 1f), 24f, 8f, 1f), Style = keys.Text,
            Text = $"{HexBright}Allow slavery  {HexDim}· Jailors enslave prisoners sentenced to it (Residents, Prisoners) and put slaves to work by day",
        });
        r1.Children.Add(new UiNode(keys.Node("policy-enslave"), UiNodeKind.Button)
        {
            Placement = P(66f, 22f, Right: 4f, Top: 2f), Style = town.EnslavePrisoners ? keys.SmallChosen : keys.Small,
            Text = town.EnslavePrisoners ? "On" : "Off", Action = keys.Do, Argument = "enslave",
        });
        top.Children.Add(r1);

        var r2 = new UiNode(keys.Node("pol-r2")) { Placement = P(w - 12f, 26f, 6f, 34f), Style = keys.RowOdd };
        bool hasSlaveUni = town.SlaveUniform.Length > 0;
        r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(hasSlaveUni ? -210f : -160f, 1f), 24f, 8f, 1f), Style = keys.Text,
            Text = hasSlaveUni ? $"{HexBright}Slave uniform: {HexInk}{Esc(town.SlaveUniform)}" : $"{HexBright}Slave uniform: {HexDim}none (stripped to shackles)",
        });
        r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform-set"), UiNodeKind.Button)
        {
            Placement = P(146f, 22f, Right: hasSlaveUni ? 58f : 4f, Top: 2f), Style = keys.Small,
            Text = hasSlaveUni ? "Update from selected" : "Use selected outfit", Action = keys.Do, Argument = $"set-uniform:{FiefdomSystem.SlaveUniformKey}",
        });
        if (hasSlaveUni)
        {
            r2.Children.Add(new UiNode(keys.Node("policy-slave-uniform-clear"), UiNodeKind.Button)
            {
                Placement = P(50f, 22f, Right: 4f, Top: 2f), Style = keys.Small,
                Text = "Clear", Action = keys.Do, Argument = $"clear-uniform:{FiefdomSystem.SlaveUniformKey}",
            });
        }
        top.Children.Add(r2);

        if (lawShown)
        {
            var r3 = new UiNode(keys.Node("pol-r3")) { Placement = P(w - 12f, 26f, 6f, 62f), Style = keys.RowEven };
            r3.Children.Add(new UiNode(keys.Node("policy-law-lbl"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-316f, 1f), 24f, 8f, 1f), Style = keys.Text,
                Text = $"{HexBright}Town law  {HexDim}· When a resident is caught committing a crime:",
            });
            LawPolicy[] lawChoices = [LawPolicy.NotifyOnly, LawPolicy.FineAuto, LawPolicy.Exile, LawPolicy.ArrestAndCage, LawPolicy.StewardDecides];
            for (int li = 0; li < lawChoices.Length; li++)
            {
                var lp = lawChoices[li];
                float rightOffset = 4f + (lawChoices.Length - 1 - li) * 62f;
                r3.Children.Add(new UiNode(keys.Node($"policy-law-{(int)lp}"), UiNodeKind.Button)
                {
                    Placement = P(58f, 22f, Right: rightOffset, Top: 2f), Style = town.Law == lp ? keys.SmallChosen : keys.Small,
                    Text = CrimeRecord.PolicyLabel(lp), Action = keys.Do, Argument = $"law:{(int)lp}",
                });
            }
            top.Children.Add(r3);
        }
        parent.Children.Add(top);

        // Races or factions, then the search toolbar
        float barY = topH + 8f;
        const float barH = 26f;
        float sx = 0f;
        int raceCount = 0, factionCount = 0;
        foreach (var line in town.Policies)
        {
            if (line.Faction) factionCount++;
            else raceCount++;
        }
        (string Id, string Label, bool Factions)[] kinds =
        [
            ("policy-kind-0", $"Races ({raceCount})", false),
            ("policy-kind-1", $"Factions ({factionCount})", true),
        ];
        foreach (var k in kinds)
        {
            float kw = Math.Max(78f, k.Label.Length * 7.5f + 18f);
            parent.Children.Add(new UiNode(keys.Node(k.Id), UiNodeKind.Button)
            {
                Placement = P(kw, barH, sx, barY), Style = s_policyFactions == k.Factions ? keys.SmallChosen : keys.Small,
                Text = k.Label, Action = keys.Do, Argument = $"policy-kind:{(k.Factions ? 1 : 0)}",
            });
            sx += kw + 4f;
        }
        sx += 8f;
        parent.Children.Add(new UiNode(keys.Node("policy-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(58f, barH, sx, barY), Style = keys.Note, Text = "Search:",
        });
        sx += 60f;
        parent.Children.Add(new UiNode(keys.Node("policy-search"), UiNodeKind.TextBox)
        {
            Placement = P(196f, barH, sx, barY), Style = keys.Input, Text = s_policySearch,
            Action = keys.TextAction, Argument = "search:policy", MaxLength = 40,
        });
        sx += 200f;
        if (s_policySearch.Length > 0)
        {
            parent.Children.Add(new UiNode(keys.Node("policy-search-clr"), UiNodeKind.Button)
            {
                Placement = P(22f, barH, sx, barY), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "clear-search:policy",
            });
            sx += 26f;
        }
        parent.Children.Add(new UiNode(keys.Node("policy-how"), UiNodeKind.Label)
        {
            Placement = P(w - sx - 4f, barH, sx + 6f, barY), Style = keys.Note,
            Text = s_policyFactions
                ? "Guards attack anyone of a marked faction on sight inside town, whatever their race (costs relations)."
                : "Guards attack marked races on sight inside town (costs faction relations).",
        });

        // Scrollable race or faction list
        float listY = barY + barH + 8f;
        float listH = Math.Max(80f, h - listY);
        var card = new UiNode(keys.Node("pol-card")) { Placement = P(w, listH, 0f, listY), Style = keys.Card };
        var phead = new UiNode(keys.Node("pol-col-head")) { Placement = P(w - 6f, 22f, 3f, 3f), Style = keys.HeaderBar, Pickable = false };
        phead.Children.Add(new UiNode(keys.Node("pol-ch-1"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-136f, 1f), 20f, 8f, 1f), Style = keys.CardTitle, Text = s_policyFactions ? "FACTION & LAST SEEN" : "RACE & LAST SEEN",
        });
        phead.Children.Add(new UiNode(keys.Node("pol-ch-2"), UiNodeKind.Label)
        {
            Placement = P(126f, 20f, Right: 8f, Top: 1f), Style = keys.RightText, Text = $"{HexDim}GUARD RESPONSE",
        });
        card.Children.Add(phead);

        var scroll = new UiNode(keys.Node("policy-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(w - 6f, listH - 30f, 3f, 27f), Flow = UiFlow.Column, Gap = Px(1f), ScrollBar = true, ScrollStep = Px(28f),
        };

        string q = s_policySearch.Trim();
        int shown = 0;
        for (int i = 0; i < town.Policies.Count; i++)
        {
            var p = town.Policies[i];
            if (p.Faction != s_policyFactions) continue;
            if (q.Length > 0 && !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            var row = new UiNode(keys.Node($"policy-row-{i}"))
            {
                Placement = P(UiLength.Fill, 26f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            row.Children.Add(new UiNode(keys.Node($"policy-name-{i}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-136f, 1f), 24f, 8f, 1f), Style = keys.Text,
                Text = $"{HexBright}{Esc(p.Name)} {HexDim}· {Esc(p.Seen)}",
            });
            row.Children.Add(new UiNode(keys.Node($"policy-attack-{i}"), UiNodeKind.Button)
            {
                Placement = P(122f, 22f, Right: 4f, Top: 2f), Style = p.Attack ? keys.SmallChosen : keys.Small,
                Text = p.Attack ? "Attack on sight" : "Leave be", Action = keys.Do, Argument = p.Faction ? $"attack-faction:{p.Id}" : $"attack:{p.Id}",
            });
            scroll.Children.Add(row);
            shown++;
        }
        if (shown == 0)
        {
            scroll.Children.Add(new UiNode(keys.Node("policy-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 26f), Style = keys.Note,
                Text = (s_policyFactions ? factionCount : raceCount) == 0 ? "  Nobody outside your faction has come near the town lately."
                    : s_policyFactions ? "  No factions match your search." : "  No races match your search.",
            });
        }

        card.Children.Add(scroll);
        parent.Children.Add(card);
    }

    #endregion

    #region Shared UI helpers

    static UiNode MakeCard(Keys keys, string id, string title, string rightNote, float x, float y, float w, float h)
    {
        var card = new UiNode(keys.Node(id)) { Placement = P(w, h, x, y), Style = keys.Card };
        card.Children.Add(new UiNode(keys.Node(id + "-t"), UiNodeKind.Label)
        {
            Placement = P(w - 196f, 22f, 8f, 4f), Style = keys.CardTitle, Text = title,
        });
        if (rightNote.Length > 0)
        {
            card.Children.Add(new UiNode(keys.Node(id + "-r"), UiNodeKind.Label)
            {
                Placement = P(185f, 22f, Right: 8f, Top: 4f), Style = keys.RightText, Text = rightNote,
            });
        }
        return card;
    }

    static float AddKvRow(UiNode card, Keys keys, string id, float y, int rowIdx, string keyText, string valueText)
    {
        var row = new UiNode(keys.Node(id))
        {
            Placement = P(new UiLength(-12f, 1f), 24f, 6f, y), Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
        };
        row.Children.Add(new UiNode(keys.Node(id + "-k"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(0f, 0.56f), 22f, 6f, 1f), Style = keys.Text, Text = keyText,
        });
        row.Children.Add(new UiNode(keys.Node(id + "-v"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-12f, 0.44f), 22f, Right: 6f, Top: 1f), Style = keys.RightText, Text = valueText,
        });
        card.Children.Add(row);
        return y + 25f;
    }

    static UiNode MakeSettingRow(Keys keys, string id, int rowIdx, string label)
    {
        var row = new UiNode(keys.Node(id))
        {
            Placement = P(UiLength.Fill, 28f), Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
        };
        row.Children.Add(new UiNode(keys.Node(id + "-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-148f, 1f), 24f, 8f, 2f), Style = keys.Text, Text = Esc(label),
        });
        return row;
    }

    static UiNode MakeButtonRow(Keys keys, string id, float height, params (string Id, string Caption, string Arg, bool Lit)[] buttons)
    {
        var row = new UiNode(keys.Node(id)) { Placement = P(UiLength.Fill, height), Pickable = false };
        if (buttons.Length == 0) return row;
        float share = 1f / buttons.Length;
        for (int i = 0; i < buttons.Length; i++)
        {
            var (bid, cap, arg, lit) = buttons[i];
            row.Children.Add(new UiNode(keys.Node(bid), UiNodeKind.Button)
            {
                Placement = P(new UiLength(i == buttons.Length - 1 ? 0f : -4f, share), height, new UiLength(0f, i * share), 0f),
                Style = lit ? keys.SmallChosen : keys.Small,
                Text = cap,
                Action = keys.Do,
                Argument = arg,
            });
        }
        return row;
    }

    /// <summary>
    /// Compact shift label for single-line work rows.
    /// </summary>
    static string HoursShort(Hours hours) => hours switch
    {
        Hours.Day => "Day only",
        Hours.Night => "Night only",
        Hours.TwoShifts => "Two shifts",
        _ => "All day",
    };

    /// <summary>
    /// A goods kind's name.
    /// </summary>
    static string GoodsName(Goods kind) => kind switch
    {
        Goods.Medicine => "Medicine",
        Goods.Drugs => "Drugs",
        Goods.Weapons => "Weapons",
        Goods.Armour => "Armor",
        Goods.Bags => "Bags",
        Goods.Robotics => "Robotics",
        Goods.Other => "Other",
        _ => "Food",
    };

    #endregion

    #region The notice

    /// <summary>
    /// The notice at the top of the screen while a group waits for the player's answer and the window is closed: what the group is, Accept (when
    /// it can be taken in), Refuse and Town window.
    /// </summary>
    static UiNode BuildNotice(UiFrameContext frame, Keys keys)
    {
        var hidden = new UiNode(keys.Node("notice")) { Visible = false };
        if (s_window is not null) return hidden;

        foreach (var town in FiefdomSystem.View.Details.Values)
        {
            if (town.Groups.FirstOrDefault(g => g.Waiting) is not { } group) continue;

            var sheet = new Sheet(keys, 640);
            sheet.Title("notice-title", $"Settlers at {town.Name}");
            sheet.Line("notice-text", group.Text);
            if (group.CannotAccept is { } why) sheet.Line("notice-why", $"Can't take them in: {why}.", note: true);
            var buttons = new List<(string, string, string, bool)>();
            if (group.CannotAccept is null) buttons.Add(("notice-accept", "Accept", $"accept:{group.Serial}", false));
            buttons.Add(("notice-refuse", "Refuse", $"refuse:{group.Serial}", false));
            buttons.Add(("notice-open", "Town window", $"show:{town.Number}", false));
            sheet.Buttons([.. buttons]);
            return sheet.At(new Vector2((LayoutView(frame).Width - sheet.Width) / 2, 70), "notice");
        }
        return hidden;
    }

    #endregion

    #region Popup layout (Confirm, HireTalk, Notice)

    /// <summary>
    /// A simple top-to-bottom popup sheet used for small modal dialogs (Evict confirmation, Hiring dialogue, Settler notice).
    /// </summary>
    sealed class Sheet(Keys keys, float width)
    {
        const float Pad = 12, LineH = 22, ButtonH = 28, TitleH = 30;
        readonly List<UiNode> _nodes = [];
        float _y = Pad / 2;

        public float Width => width;

        public void Title(string id, string text)
        {
            _nodes.Add(new UiNode(keys.Node(id), UiNodeKind.Label) { Placement = P(width - Pad * 2, TitleH, Pad, _y), Style = keys.Title, Text = text });
            _y += TitleH;
        }

        public void Line(string id, string text, bool note = false)
        {
            int indent = 0;
            while (indent < text.Length && text[indent] == ' ') indent++;
            string prefix = indent > 0 ? text[..indent] : "";
            string body = indent > 0 ? text[indent..] : text;
            int maxChars = Math.Max(24, (int)((width - Pad * 2) / 7.8f) - indent);
            int part = 0;
            foreach (string chunk in WrapText(body, maxChars))
            {
                string nodeId = part == 0 ? id : $"{id}-w{part}";
                _nodes.Add(new UiNode(keys.Node(nodeId), UiNodeKind.Label)
                {
                    Placement = P(width - Pad * 2, LineH, Pad, _y), Style = note ? keys.Note : keys.Text, Text = prefix + chunk,
                });
                _y += LineH;
                part++;
            }
        }

        public void Buttons(params (string Id, string Caption, string Argument, bool Lit)[] buttons)
        {
            if (buttons.Length == 0) return;
            float bw = (width - Pad * (buttons.Length + 1)) / buttons.Length;
            for (int i = 0; i < buttons.Length; i++)
            {
                var (id, caption, argument, lit) = buttons[i];
                _nodes.Add(new UiNode(keys.Node(id), UiNodeKind.Button)
                {
                    Placement = P(bw, ButtonH, Pad + i * (bw + Pad), _y), Style = lit ? keys.Chosen : keys.Button, Text = caption,
                    Action = keys.Do, Argument = argument,
                });
            }
            _y += ButtonH + 4;
        }

        public UiNode At(Vector2 at, string id)
        {
            var panel = new UiNode(keys.Node(id)) { Placement = P(width, _y + Pad / 2, at.X, at.Y), Style = keys.Panel };
            panel.Children.AddRange(_nodes);
            return panel;
        }

        public UiNode Centred(UiRect view, string id, string action, string argument)
        {
            float h = _y + Pad / 2;
            var panel = At(new Vector2((view.Width - width) / 2, Math.Max(10, (view.Height - h) / 2)), id);
            var root = new UiNode(keys.Node(id + "-backdrop")) { Style = keys.Backdrop, Action = action, Argument = argument };
            root.Children.Add(panel);
            return root;
        }
    }

    #endregion
}
