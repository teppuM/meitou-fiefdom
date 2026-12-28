using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// Fiefdom's interface. One line on the outpost panel: "Make a town" on an outpost that is not one, "Town window" on one that is, which opens the
/// Fiefdom window with seven tabs: Overview, Work, Residents, Settlers, Law &amp; Defense, Economy &amp; Stock, and Settings. On the panel of a selected building
/// in a Fiefdom town, two buttons switch its rules (residents live here; every box inside is town stock); on a storage box's panel, one button
/// switches it between town stock and the player's own. A notice at the top of the screen asks about a group waiting at a town while the window is
/// closed. Right-clicking one of the player's characters in a town offers Make steward (or Stop being steward), and a resident offers Evict, which
/// asks first. Everything here runs on the interface's thread: it reads only <see cref="FiefdomSystem.View"/> and the contexts it is given, and
/// changes the world only by queueing commands. Other code mods may reshape the window (its tabs and any of its nodes) and the building buttons
/// through <see cref="FiefdomWindow"/>; with no hook registered, all of it is built exactly as described here.
/// </summary>
sealed partial class FiefdomUi : IUiExtension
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
    /// Kind of confirmation dialog currently open.
    /// </summary>
    enum ConfirmKind : byte
    {
        EvictResident = 0,
        StopTown = 1,
        BatchTownStock = 2,
    }

    /// <summary>
    /// The confirmation waiting for the player's yes: eviction, stopping a town, or marking all storage boxes in town as Town stock.
    /// </summary>
    sealed record Confirm(CharacterId Character, string Name, string Town, ulong LastingId = 0, ConfirmKind Kind = ConfirmKind.EvictResident, int TownNumber = 0);

    /// <summary>
    /// The open window and its tab (by tab id, so it holds when the window hooks reorder the tabs), and the confirmation asked about; null when closed.
    /// Set and read on the interface's thread.
    /// </summary>
    static Window? s_openWindow;
    static Vector2? s_winPos;
    static Vector2? s_dragOrigin;
    static float s_lastWinW = 1140f, s_lastWinH = 720f;
    static Vector2 s_lastWinDefault = new(100f, 80f);

    internal static Vector2 ClampWindowPos(Vector2 pos, float winW, float winH, float viewW, float viewH)
    {
        float minX = -(winW - 96f);
        float maxX = Math.Max(minX, viewW - 96f);
        float maxY = Math.Max(0f, viewH - 48f);
        return new Vector2(Math.Clamp(pos.X, minX, maxX), Math.Clamp(pos.Y, 0f, maxY));
    }

    static Window? s_window
    {
        get => s_openWindow;
        set
        {
            bool opening = value is not null && s_openWindow is null;
            s_openWindow = value;
            if (opening) FiefdomSystem.RequestViewRefresh();
            if (value is null)
            {
                CloseDropdown();
            }
        }
    }
    internal static bool IsWindowOpen => s_openWindow is not null;
    static string s_tabId = FiefdomWindow.OverviewTab;
    static Confirm? s_confirm;
    static CharacterId s_targetedCharId = CharacterId.None;
    static string s_targetedCharName = "";

    /// <summary>
    /// Tracks the currently targeted humanoid character on screen (preferring an inspected uncontrolled character, else the first selected
    /// character) so uniform buttons can copy outfits from any NPC, resident, guard, slave, or player character.
    /// </summary>
    internal static void SyncTargetedCharacter(WorldSnapshot snapshot)
    {
        CharacterId picked = CharacterId.None;
        string pickedName = "";
        CharacterId firstSel = CharacterId.None;
        string firstSelName = "";
        CharacterId anySel = CharacterId.None;
        string anySelName = "";

        var chars = snapshot.Characters;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (!c.Inspected && !c.FirstSelected && !c.Selected) continue;
            if (c.Body is not { Dead: false }) continue;
            if (SettlerData.AnimalCharacterRecords.Contains(c.RecordId)) continue;
            if (c.Inspected)
            {
                picked = c.Id;
                pickedName = c.Name;
                break;
            }
            if (c.FirstSelected && firstSel.IsNone)
            {
                firstSel = c.Id;
                firstSelName = c.Name;
            }
            else if (c.Selected && anySel.IsNone)
            {
                anySel = c.Id;
                anySelName = c.Name;
            }
        }
        if (picked.IsNone)
        {
            if (!firstSel.IsNone) { picked = firstSel; pickedName = firstSelName; }
            else { picked = anySel; pickedName = anySelName; }
        }
        s_targetedCharId = picked;
        s_targetedCharName = pickedName;
    }

    /// <summary>
    /// The seven top-level tabs' names, and their ids in the same order.
    /// </summary>
    static readonly string[] Tabs = ["Overview", "Work", "Residents", "Settlers", "Law & Defense", "Economy & Stock", "Settings"];
    static readonly string[] TabIds =
    [
        FiefdomWindow.OverviewTab, FiefdomWindow.WorkTab, FiefdomWindow.ResidentsTab, FiefdomWindow.SettlersTab,
        FiefdomWindow.PoliciesTab, FiefdomWindow.EconomyTab, FiefdomWindow.SettingsTab,
    ];

    /// <summary>
    /// Overview / Settlers / Economy search and filter state.
    /// </summary>
    static string s_newsSearch = "";
    static int s_newsCat;
    static string s_raceSearch = "";
    static int s_raceFilter;
    static string s_stockSearch = "";
    static string s_salesSearch = "";
    static bool s_salesOpen;
    static string s_presetFeedback = "";

    static readonly string[] NewsCategoryLabels = ["All news", "Economy", "Defense", "Settlers", "Work", "Crime"];
    static readonly string[] RaceFilterLabels = ["All races", "Welcome", "Partial", "Kept out"];

    /// <summary>
    /// Work tab state: search query, occupancy filter (0 All, 1 Open, 2 Assigned), sort mode (0 By Type, 1 Alphabetical, 2 By Building),
    /// category filter (0 All, 1 Production, 2 Shops, 3 Defense, 4 Town Roles, 5 Animals), selected work line key, and whether the inline
    /// "Assign by name" picker is expanded.
    /// </summary>
    static string s_workSearch = "";
    static int s_workFilter;
    static bool s_showHiddenWork;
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
    static ulong s_statsLastingId;

    /// <summary>
    /// Policies tab state: search query for the races or factions seen near town, and which of the two lists shows.
    /// </summary>
    static string s_policySearch = "";
    static bool s_policyFactions;

    /// <summary>
    /// Live text-box drafts for job title editors (keyed by title key), so typing is responsive even while paused and spaces are preserved mid-word.
    /// </summary>
    static readonly Dictionary<string, JobTitle> s_titleDrafts = new(StringComparer.Ordinal);
    static int s_titleEditGen;
    static bool s_editCaptainTitle;
    static string? s_titlePlacesKey;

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
    const float SmallButtonScale = 0.78f;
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
        EngineHooks.RegisterNameTagOverrides(registration);
        EngineHooks.RegisterInteriorOpenerFilter(registration);
        registration.AddMapMarkers(PatrolMapMarkers);

        string RegStyle(string name, UiStyle style) => FiefdomText.NoteStyle(registration.RegisterStyle(name, style), style);
        var buttonStyle = new UiStyle { Skin = "Kenshi_Button1Skin", Text = Ink, TextAlign = "Center", FontName = "Kenshi_PaintedTextFont_Medium" };
        var smallBtn = buttonStyle with { FontName = "Kenshi_StandardFont_Medium", TextScale = SmallButtonScale };
        var keys = new Keys(
            Panel: RegStyle("panel", new UiStyle { Skin = "Kenshi_FloatingPanelSkin", Background = new(0.10f, 0.09f, 0.08f, 0.96f), Text = Ink }),
            Card: RegStyle("card", new UiStyle { Background = new(0.08f, 0.07f, 0.06f, 0.92f), Text = Ink }),
            HeaderBar: RegStyle("header-bar", new UiStyle { Background = new(0.14f, 0.12f, 0.10f, 0.96f), Text = Ink }),
            Pill: RegStyle("pill", new UiStyle { Background = new(0.08f, 0.07f, 0.06f, 0.92f), Text = Ink, TextAlign = "Center", TextScale = 0.85f }),
            GroupHead: RegStyle("group-head", new UiStyle { Background = new(0.15f, 0.13f, 0.10f, 0.95f), Text = new(0.76f, 0.68f, 0.48f, 1), TextScale = 0.82f, TextPadding = new(8, 0, 8, 0) }),
            NoticeBar: RegStyle("notice-bar", new UiStyle { Background = new(0.19f, 0.14f, 0.09f, 0.96f), Text = Ink }),
            RowEven: RegStyle("row-even", new UiStyle { Background = new(0.10f, 0.09f, 0.07f, 0.85f), Text = Ink }),
            RowOdd: RegStyle("row-odd", new UiStyle { Background = new(0.12f, 0.10f, 0.08f, 0.85f), Text = Ink }),
            RowSelected: RegStyle("row-selected", new UiStyle { Background = new(0.20f, 0.16f, 0.11f, 0.96f), Text = Lit }),
            RowBtn: RegStyle("row-btn", new UiStyle
            {
                Background = new(0, 0, 0, 0), Hover = new(0.22f, 0.18f, 0.14f, 0.55f), Active = new(0.26f, 0.21f, 0.15f, 0.70f),
                Text = Ink, TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f, TextPadding = new(8, 0, 4, 0),
            }),
            RowBtnSelected: RegStyle("row-btn-sel", new UiStyle
            {
                Background = new(0, 0, 0, 0), Hover = new(0.24f, 0.19f, 0.13f, 0.55f), Active = new(0.28f, 0.22f, 0.15f, 0.70f),
                Text = Lit, TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f, TextPadding = new(8, 0, 4, 0),
            }),
            Title: RegStyle("title", new UiStyle { Text = Ink, TextAlign = "Center", FontName = "Kenshi_StandardFont_Medium" }),
            TitleLeft: RegStyle("title-left", new UiStyle { Text = new(0.95f, 0.89f, 0.75f, 1), TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 1.08f }),
            CardTitle: RegStyle("card-title", new UiStyle { Text = new(0.76f, 0.70f, 0.57f, 1), TextAlign = "Left VCenter", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.85f }),
            Text: RegStyle("text", new UiStyle { Text = Ink, TextScale = 0.90f }),
            RightText: RegStyle("right-text", new UiStyle { Text = Ink, TextAlign = "Right VCenter", TextScale = 0.90f }),
            LitText: RegStyle("lit-text", new UiStyle { Text = Lit, FontName = "Kenshi_StandardFont_Medium", TextScale = 0.90f }),
            CenterText: RegStyle("center-text", new UiStyle { Text = Ink, TextAlign = "Center", FontName = "Kenshi_StandardFont_Medium", TextScale = 0.88f }),
            Note: RegStyle("note", new UiStyle { Text = Dim, TextScale = 0.85f }),
            Button: RegStyle("button", buttonStyle),
            Chosen: RegStyle("chosen", buttonStyle with { Text = Lit }),
            Small: RegStyle("small", smallBtn),
            SmallChosen: RegStyle("small-chosen", smallBtn with { Text = Lit }),
            Danger: RegStyle("danger", smallBtn with { Text = Bad }),
            Input: RegStyle("input", new UiStyle { Skin = "Kenshi_EditBox", Background = new(0.05f, 0.045f, 0.04f, 0.95f), Text = Ink, FontName = "Kenshi_StandardFont_Medium", TextScale = 0.88f }),
            Backdrop: RegStyle("backdrop", new UiStyle()),
            GoldAccent: RegStyle("gold-accent", new UiStyle { Background = Lit }),
            Do: registration.RegisterAction("do", HandleDo),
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

        registration.AddKeyInput(HandleKeyInput);
        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildDropdown(frame, keys)), order: 1005);
        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildConfirm(frame, keys)), order: 1003);
        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildHireTalk(frame, keys)), order: 1002);
        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildWindow(frame, keys)), order: 1000);
        registration.Contribute(UiSlots.Overlay, frame => FiefdomText.Localize(BuildNotice(frame, keys)), order: 999);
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
        int town = context.Town.Number;
        if (!context.Owned)
        {
            if (town >= 0) return [];
            var ownCity = FiefdomSystem.View.Details.Values.FirstOrDefault(t =>
                t.IsCityProperty && t.CitySiteIndex == -town - 1 && FiefdomSystem.LocalViewer.OwnsFaction(t.OwnerFaction));
            if (ownCity is null)
            {
                if (!FiefdomSystem.LocalViewer.LeadsFaction) return [];
                const string makeCityTip = "Manage your owned buildings in this settlement as a scoped Fiefdom property (residents, guest inns, work posts, shops, storage, and porters; no guards, settlers, or town laws).";
                return [new UiTownLine(FiefdomText.T("Fiefdom"), FiefdomText.T("Make city property"), FiefdomText.T(makeCityTip), () => context.Enqueue(new SetCityProperty(town, true) { Tick = context.Tick }))];
            }
            const string openCityTip = "Open the Fiefdom window for your owned buildings in this settlement.";
            return [new UiTownLine(FiefdomText.T("Fiefdom"), FiefdomText.T("Property window"), FiefdomText.T(openCityTip), () => Open(ownCity.Number))];
        }

        if (!FiefdomSystem.View.Towns.Contains(town))
        {
            if (!FiefdomSystem.LocalViewer.LeadsFaction) return [];
            const string makeTip = "Turn this outpost into a Fiefdom town. Nothing changes until you let residents live in a building and open it to settlers.";
            return [new UiTownLine(FiefdomText.T("Fiefdom"), FiefdomText.T("Make a town"), FiefdomText.T(makeTip), () => context.Enqueue(new SetTown(town, true) { Tick = context.Tick }))];
        }

        const string openTip = "Open the Fiefdom window: overview, work posts, residents, settlers and policies.";
        return [new UiTownLine(FiefdomText.T("Fiefdom"), FiefdomText.T("Town window"), FiefdomText.T(openTip), () => Open(town))];
    }

    /// <summary>
    /// Opens the window on a town, on its Overview tab.
    /// </summary>
    static void ClearTitleUiState()
    {
        s_editCaptainTitle = false;
        s_titlePlacesKey = null;
        s_titleDrafts.Clear();
        s_statsLastingId = 0;
    }

    static void Open(int town)
    {
        s_window = new Window(town);
        s_tabId = FiefdomWindow.OverviewTab;
        ClearTitleUiState();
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
        string? site = building.SiteId ?? building.Instance;
        if (!building.Owned || string.IsNullOrEmpty(site) || !view.SiteTown.TryGetValue(site, out int townNum)) return [];
        bool isCity = view.Details.TryGetValue(townNum, out var townDetail) && townDetail.IsCityProperty;
        if (townDetail is not null
            && (!FiefdomSystem.LocalViewer.OwnsFaction(townDetail.OwnerFaction) || !FiefdomSystem.LocalViewer.CanManage(townDetail)))
            return [];

        if (view.Shops.TryGetValue(site, out var shop)) return [ShopButton(shop)];
        if (view.Beds.TryGetValue(site, out var bed)) return BedButtons(context, bed);
        if (view.Marks.TryGetValue(site, out var mark))
        {
            if (mark == StorageMark.TownStock && !view.DisposalBoxes.Contains(site))
                return [MarkButton(context, site, mark), NeverSellButton(context, site, view.NeverSellBoxes.Contains(site))];
            return [MarkButton(context, site, mark)];
        }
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
        var next = isCity
            ? living switch
            {
                Living.Nobody => Living.Residents,
                Living.Residents => Living.Guests,
                _ => Living.Nobody,
            }
            : (Living)(((int)living + 1) % 4);
        string tip = isCity
            ? living switch
            {
                Living.Residents => "Residents live here, one per bed (robots need no bed). Press to make it a guest inn (guardhouses are unavailable in city properties).",
                Living.Guests => "City locals and travelers rent beds here at night when the building is open to the public. Press to house nobody (guardhouses are unavailable in city properties).",
                _ => "Nobody lives here. Press to let residents move in, one per bed (guardhouses are unavailable in city properties).",
            }
            : living switch
            {
                Living.Residents => "Settlers live here, one per bed (robots need no bed). Press to switch to Guards (residents automatically move to other homes with room).",
                Living.Guards => "The town's guards live here, one per bed. Press to make it a guest inn (guards automatically move to another guardhouse or home with room).",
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
            new UiBuildingAction(FiefdomText.T($"Lives here: {livingLabel}"), tip,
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
        string who = shop.MerchantName is { } name ? FiefdomText.T($"{name}, {FiefdomView.FormatNum(shop.Purse)} cats") : "no merchant";
        string caption = FiefdomText.T($"Shop: {FiefdomSystem.GoodsSummary(shop.Sells)} ({who})");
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
            ClearTitleUiState();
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
                    ? FiefdomText.T($"Bed owner: {bed.Owners[0].Name}{paused}")
                    : FiefdomText.T($"Bed owner: {bed.Owners[0].Name} +{bed.Owners.Count - 1}{paused}");
            actions.Add(new UiBuildingAction(
                ownerLabel,
                "Choose which town residents may use this bed (opens Residents -> Homes). Robots and animals cannot be assigned to regular beds.",
                () =>
                {
                    s_window = new Window(bed.Town);
                    s_tabId = FiefdomWindow.ResidentsTab;
                    s_resSubTab = 1; // Homes sub-tab
                    ClearTitleUiState();
                    if (FiefdomSystem.View.Details.TryGetValue(bed.Town, out var tv))
                    {
                        int idx = -1;
                        for (int bi = 0; bi < tv.TownBeds.Count; bi++)
                            if (tv.TownBeds[bi].Site == bed.Site) { idx = bi; break; }
                        if (idx >= 0) OpenFiefdomDropdown(tv, $"bed-owner:{idx}");
                    }
                }));
        }
        return actions;
    }

    /// <summary>
    /// The storage button: shows the box's mark and switches it, unless it stands in a building whose boxes are all town stock.
    /// </summary>
    static UiBuildingAction MarkButton(UiBuildingContext context, string site, StorageMark mark)
    {
        if (FiefdomSystem.View.DisposalBoxes.Contains(site))
            return new UiBuildingAction("Storage: Disposal box (furnace)", "Marked as an Item Furnace disposal box (excluded from Town Stock). Change it under Disposal boxes on an Item Furnace work line.", static () => { });
        if (FiefdomSystem.View.InStorehouse.Contains(site))
            return new UiBuildingAction("Storage: Town stock (building)", "Every box in this building is town stock: change it on the building's own panel.", static () => { });

        var next = mark == StorageMark.TownStock ? StorageMark.KeepForMe : StorageMark.TownStock;
        string tip = mark == StorageMark.TownStock
            ? "Town stock: townspeople eat from it, fetch their machines' goods from it and put what they make in it; merchants stock their counters from it. Press to keep it for yourself."
            : "Kept for you: townspeople and guards never take from it or put anything in it. Press to make it town stock.";
        return new UiBuildingAction(FiefdomText.T($"Storage: {Names.Of(mark)}"), tip, () => context.Enqueue(new SetMark(site, next) { Tick = context.Tick }));
    }

    static UiBuildingAction NeverSellButton(UiBuildingContext context, string site, bool neverSell)
    {
        string tip = neverSell
            ? "Never sell is On: cooks, workers, and porters can still use this container, and its items still count toward town reserves, but Buy town surplus, Caravan Traders, and outgoing surplus exports will never take from it. Press to allow selling surplus from it."
            : "Never sell is Off: extra items in this container above town reserves may be sold by merchants or exported by caravans. Press to keep this container off sales and exports while leaving it usable by town workers.";
        return new UiBuildingAction(
            neverSell ? "Never sell: On" : "Never sell: Off",
            tip,
            () => context.Enqueue(new SetBoxNeverSell(site, !neverSell) { Tick = context.Tick }));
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
        var viewer = FiefdomSystem.LocalViewer;
        bool CanManageTownNumber(int townNum) =>
            view.Details.TryGetValue(townNum, out var tv) && viewer.OwnsFaction(tv.OwnerFaction) && viewer.CanManage(tv);
        bool OwnsTownNumber(int townNum) =>
            !view.Details.TryGetValue(townNum, out var tv) || viewer.OwnsFaction(tv.OwnerFaction);

        if (view.Slaves.TryGetValue(target.Id, out int slaveTown))
        {
            if (!OwnsTownNumber(slaveTown)) return [];
            var sid = target.Id;
            var srows = new List<UiMenuVerb> { new("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], sid) { Tick = 0 })) };
            if (CanManageTownNumber(slaveTown))
            {
                if (!target.Animal)
                    srows.Add(new UiMenuVerb("Set as slave uniform", () => Send(new SetJobUniform(slaveTown, FiefdomSystem.SlaveUniformKey, sid, Clear: false) { Tick = 0 })));
                srows.Add(new UiMenuVerb("Free slave", () => Send(new FreeTownSlave(slaveTown, sid) { Tick = 0 })));
            }
            return srows;
        }
        if (!target.IsPlayer
            && !view.Animals.ContainsKey(target.Id)
            && !view.Residents.ContainsKey(target.Id)
            && !view.Settleable.Contains(target.Id))
        {
            return [];
        }

        var rows = new List<UiMenuVerb>();
        if (view.Animals.TryGetValue(target.Id, out var animalInfo))
        {
            if (!OwnsTownNumber(animalInfo.Town)) return rows;
            var aid = target.Id;
            rows.Add(new UiMenuVerb("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], aid) { Tick = 0 })));
            if (CanManageTownNumber(animalInfo.Town))
            {
                if (animalInfo.FromPlayer)
                    rows.Add(new UiMenuVerb("Rejoin squad", () => Send(new ReclaimAnimal(aid) { Tick = 0 })));
                rows.Add(new UiMenuVerb("Evict from town", () => Send(new EvictAnimal(aid) { Tick = 0 })));
            }
            return rows;
        }
        if (view.Residents.TryGetValue(target.Id, out int home) && view.Details.TryGetValue(home, out var homeTown))
        {
            if (!viewer.OwnsFaction(homeTown.OwnerFaction)) return rows;
            var tid = target.Id;
            rows.Add(new UiMenuVerb("Manage inventory", () => Send(new Meitou.Simulation.Carrying.OpenLootOrder([], tid) { Tick = 0 })));
            bool canManageHome = viewer.CanManage(homeTown);
            if (canManageHome)
            {
                var who = new Confirm(target.Id, target.Name, homeTown.Name);
                rows.Add(new UiMenuVerb("Evict from town", () => s_confirm = who));
            }
            if (canManageHome && homeTown.RelocateTowns.Count > 0)
            {
                int pIdx = -1;
                for (int pi = 0; pi < homeTown.People.Count; pi++)
                {
                    if (homeTown.People[pi].Id == target.Id && homeTown.People[pi].Status == ResidentStatus.Normal)
                    {
                        pIdx = pi;
                        break;
                    }
                }
                if (pIdx >= 0)
                {
                    int openHome = home;
                    int openIdx = pIdx;
                    rows.Add(new UiMenuVerb("Relocate to another settlement...", () =>
                    {
                        s_window = new Window(openHome);
                        s_tabId = FiefdomWindow.ResidentsTab;
                        s_resSubTab = 0;
                        s_resFilter = 0;
                        s_resSearch = "";
                        ClearTitleUiState();
                        if (FiefdomSystem.View.Details.TryGetValue(openHome, out var tvNow))
                            OpenFiefdomDropdown(tvNow, $"relocate-resident:{openIdx}");
                    }));
                }
            }
            if (view.Reclaimable.Contains(target.Id))
            {
                if (canManageHome)
                {
                    var rid = target.Id;
                    rows.Add(new UiMenuVerb("Rejoin squad", () => Send(new ReclaimResident(rid) { Tick = 0 })));
                }
            }
            else
            {
                var hid = target.Id;
                rows.Add(new UiMenuVerb("Talk / Hire into squad", () => Send(new StartHireTalk(CharacterId.None, hid) { Tick = 0 })));
            }
        }
        if (!target.Animal && view.CharJobUniforms.TryGetValue(target.Id, out var jobUni) && CanManageTownNumber(jobUni.Town))
        {
            var uid = target.Id;
            int uTown = jobUni.Town;
            string uKey = jobUni.UniformKey;
            rows.Add(new UiMenuVerb(FiefdomText.T($"Set as {jobUni.JobLabel} uniform"), () => Send(new SetJobUniform(uTown, uKey, uid, Clear: false) { Tick = 0 })));
        }

        var at = new Vector2(target.Position.X, target.Position.Z);
        TownArea? bestArea = null;
        foreach (var area in view.Areas)
        {
            if (Vector2.Distance(at, area.Centre) > area.Radius) continue;
            if (!CanManageTownNumber(area.Town)) continue;
            if (bestArea is null
                || (area.Town > 0 && bestArea.Town < 0)
                || (area.Town > 0 == bestArea.Town > 0 && area.Radius < bestArea.Radius))
            {
                bestArea = area;
            }
        }
        if (bestArea is { } pickedArea)
        {
            int town = pickedArea.Town;
            var id = target.Id;
            var detail = view.Details.GetValueOrDefault(town);
            if (detail is { IsCityProperty: true })
            {
                if (!target.Animal && view.Settleable.Contains(id))
                    rows.Add(new UiMenuVerb("Settle in town", () => Send(new SettleMember(town, id) { Tick = 0 })));
                bool steward = detail.StewardId == id;
                if (steward)
                    rows.Add(new UiMenuVerb("Stop being steward", () => Send(new AppointSteward(town, CharacterId.None) { Tick = 0 })));
                else if (!target.Animal && view.Residents.TryGetValue(id, out int livesIn) && livesIn == town)
                    rows.Add(new UiMenuVerb("Make town steward", () => Send(new AppointSteward(town, id) { Tick = 0 })));
            }
            else
            {
                if (view.Settleable.Contains(id))
                    rows.Add(new UiMenuVerb("Settle in town", () => Send(new SettleMember(town, id) { Tick = 0 })));
                bool steward = detail is not null && detail.StewardId == id;
                if (steward)
                    rows.Add(new UiMenuVerb("Stop being steward", () => Send(new AppointSteward(town, CharacterId.None) { Tick = 0 })));
                else if (!target.Animal && view.Residents.TryGetValue(id, out int livesIn) && livesIn == town)
                    rows.Add(new UiMenuVerb("Make town steward", () => Send(new AppointSteward(town, id) { Tick = 0 })));
                bool captain = detail is not null && detail.CaptainId == id;
                if (captain)
                    rows.Add(new UiMenuVerb("Stop being guard captain", () => Send(new AppointCaptain(town, CharacterId.None) { Tick = 0 })));
                else if (!target.Animal)
                    rows.Add(new UiMenuVerb("Make guard captain", () => Send(new AppointCaptain(town, id) { Tick = 0 })));
            }
        }
        return rows;
    }

    /// <summary>
    /// The eviction question: the resident's name, Evict and Cancel, over a clear backdrop that cancels it.
    /// </summary>
    static UiNode BuildConfirm(UiFrameContext frame, Keys keys)
    {
        if (s_confirm is not { } confirm) return new UiNode(keys.Node("confirm-backdrop")) { Visible = false };

        var sheet = new Sheet(keys, 480);
        if (confirm.Kind == ConfirmKind.StopTown && confirm.TownNumber < 0)
        {
            sheet.Title("confirm-title", FiefdomText.T($"Stop managing city property in {confirm.Town}?"));
            sheet.Line("confirm-text", "Wages, shifts, and jobs inside your owned buildings stop here. Saved building rules and storage marks stay if you turn it back on later.", note: true);
            sheet.Buttons(("confirm-yes", "Stop city property", "evict", false), ("confirm-no", "Cancel", "cancel-evict", false));
        }
        else if (confirm.Kind == ConfirmKind.StopTown)
        {
            sheet.Title("confirm-title", FiefdomText.T($"Stop {confirm.Town} being a Fiefdom town?"));
            sheet.Line("confirm-text", "Settler arrivals, wages, shifts, and town jobs stop here. Your saved building rules and storage marks stay if you turn it back on later.", note: true);
            sheet.Buttons(("confirm-yes", "Stop being a town", "evict", false), ("confirm-no", "Cancel", "cancel-evict", false));
        }
        else if (confirm.Kind == ConfirmKind.BatchTownStock)
        {
            sheet.Title("confirm-title", FiefdomText.T($"Mark all storage boxes in {confirm.Town} as Town stock?"));
            sheet.Line("confirm-text", "Every non-armory storage box in this town will become Town stock so residents, porters, and workers can use it. You can still mark individual boxes private afterwards.", note: true);
            sheet.Buttons(("confirm-yes", "Mark all Town stock", "evict", false), ("confirm-no", "Cancel", "cancel-evict", false));
        }
        else
        {
            sheet.Title("confirm-title", FiefdomText.T($"Evict {confirm.Name}?"));
            sheet.Line("confirm-text", FiefdomText.T($"They leave {confirm.Town} and your faction for good, as a dismissed character does."), note: true);
            sheet.Buttons(("confirm-yes", "Evict", "evict", false), ("confirm-no", "Cancel", "cancel-evict", false));
        }
        return sheet.Centred(LayoutView(frame), "confirm", keys.Do, "cancel-evict");
    }

    /// <summary>
    /// The townsperson hiring conversation panel: their spoken line, stat summary, and choices to hire or leave.
    /// </summary>
    static UiNode BuildHireTalk(UiFrameContext frame, Keys keys)
    {
        var viewer = FiefdomSystem.LocalViewer;
        var view = FiefdomSystem.View;
        if (view.HireTalkFor(viewer.SeatId) is not { } talk) return new UiNode(keys.Node("hire-backdrop")) { Visible = false };

        bool canManage = !view.Residents.TryGetValue(talk.Resident, out int rTown)
            || !view.Details.TryGetValue(rTown, out var tv)
            || viewer.CanManage(tv);
        bool canHire = canManage && talk.CanAfford;

        var sheet = new Sheet(keys, 560);
        sheet.Title("hire-title", $"{talk.Name} ({talk.Role})");
        sheet.Line("hire-line", $"\"{talk.Line}\"");
        if (talk.StatsSummary.Length > 0) sheet.Line("hire-stats", FiefdomText.T($"Skills: {talk.StatsSummary}"), note: true);
        sheet.Line("hire-money", FiefdomText.T($"Faction money: {FiefdomView.FormatNum(talk.PlayerMoney)} cats"), note: true);
        string acceptLabel = !canManage
            ? "1. Leader permission needed to hire"
            : talk.Fee > 0
                ? (talk.CanAfford ? FiefdomText.T($"1. Here is {FiefdomView.FormatNum(talk.Fee)} cats. Welcome to the squad.") : FiefdomText.T($"1. Need {FiefdomView.FormatNum(talk.Fee)} cats to hire"))
                : "1. Welcome to the squad.";
        sheet.Buttons(("hire-accept", acceptLabel, "hire-accept", canHire));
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
        s_presetFeedback = "";
        CloseDropdown();
        ClearTitleUiState();
    }

    /// <summary>
    /// Routes button presses and window-header drag events.
    /// </summary>
    static void HandleDo(UiActionContext context)
    {
        if (context.Argument == "win-drag")
        {
            var view = LayoutView(context.Frame);
            switch (context.Kind)
            {
                case UiEventKind.Press:
                    CloseDropdown();
                    s_dragOrigin = s_winPos ?? s_lastWinDefault;
                    break;
                case UiEventKind.Drag:
                    var origin = s_dragOrigin ??= (s_winPos ?? s_lastWinDefault);
                    var moved = origin + (context.Position - context.Start) / G;
                    s_winPos = ClampWindowPos(moved, s_lastWinW, s_lastWinH, view.Width, view.Height);
                    break;
                case UiEventKind.Release:
                    s_dragOrigin = null;
                    break;
            }
            return;
        }
        if (context.Kind == UiEventKind.Press)
            Do(context.Argument);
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
                bool hasTwo = members.Any(r => r.TwoSexes);
                if (!hasTwo)
                {
                    var nextMask = members.Any(r => r.BlockedMask == SexMask.None) ? SexMask.Both : SexMask.None;
                    foreach (var r in members)
                        if (r.BlockedMask != nextMask) Send(new SetTownPolicy(town.Number, PolicyKind.SettlerRaceSex, r.Id, (byte)nextMask) { Tick = 0 });
                }
                else
                {
                    bool allNone = members.All(r => r.BlockedMask == SexMask.None);
                    bool menOnly = members.All(r => r.TwoSexes ? r.BlockedMask == SexMask.Female : r.BlockedMask == SexMask.Both);
                    bool womenOnly = members.All(r => r.TwoSexes ? r.BlockedMask == SexMask.Male : r.BlockedMask == SexMask.Both);
                    foreach (var r in members)
                    {
                        var target = allNone ? (r.TwoSexes ? SexMask.Female : SexMask.Both)
                            : menOnly ? (r.TwoSexes ? SexMask.Male : SexMask.Both)
                            : womenOnly ? SexMask.Both
                            : SexMask.None;
                        if (r.BlockedMask != target) Send(new SetTownPolicy(town.Number, PolicyKind.SettlerRaceSex, r.Id, (byte)target) { Tick = 0 });
                    }
                }
                break;
            case "close":
                s_window = null;
                ClearTitleUiState();
                break;
            case "stop" when window is not null:
                s_window = null;
                ClearTitleUiState();
                if (window.Town < 0)
                    Send(new SetCityProperty(window.Town, false) { Tick = 0 });
                else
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
                {
                    var nextMask = !race.TwoSexes
                        ? (race.BlockedMask == SexMask.None ? SexMask.Both : SexMask.None)
                        : race.BlockedMask switch
                        {
                            SexMask.None => SexMask.Female,  // Men only
                            SexMask.Female => SexMask.Male,  // Women only
                            SexMask.Male => SexMask.Both,    // Kept out
                            _ => SexMask.None,               // All welcome
                        };
                    Send(new SetTownPolicy(town.Number, PolicyKind.SettlerRaceSex, race.Id, (byte)nextMask) { Tick = 0 });
                }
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
                if (confirm.Kind == ConfirmKind.StopTown)
                {
                    s_window = null;
                    ClearTitleUiState();
                    if (confirm.TownNumber < 0)
                        Send(new SetCityProperty(confirm.TownNumber, false) { Tick = 0 });
                    else
                        Send(new SetTown(confirm.TownNumber, false) { Tick = 0 });
                }
                else if (confirm.Kind == ConfirmKind.BatchTownStock)
                {
                    Send(new BatchSetTownStock(confirm.TownNumber, "", true) { Tick = 0 });
                }
                else
                {
                    Send(new EvictResident(confirm.Character) { Tick = 0, LastingId = confirm.LastingId });
                }
                break;
            case "ask-stop-town" when town is not null:
                CloseDropdown();
                s_confirm = new Confirm(CharacterId.None, "", town.Name, 0, ConfirmKind.StopTown, town.Number);
                break;
            case "ask-batch-stock" when town is not null:
                CloseDropdown();
                s_confirm = new Confirm(CharacterId.None, "", town.Name, 0, ConfirmKind.BatchTownStock, town.Number);
                break;
            case "cancel-evict":
                s_confirm = null;
                break;
            case "dd-close":
                CloseDropdown();
                break;
            case "dd-pick" when s_dropdown is { } activeDd && town is not null:
                if (activeDd.RequiresManage && !FiefdomSystem.LocalViewer.CanManage(town))
                {
                    CloseDropdown();
                    break;
                }
                activeDd.OnPick(town, value);
                if (!activeDd.KeepOpenOnPick && ReferenceEquals(s_dropdown, activeDd)) CloseDropdown();
                break;
            case "dd" when town is not null:
                OpenFiefdomDropdown(town, value);
                break;
            case "cj-save-preset" when town is not null && ActiveLine(town)?.CustomJob is { } saveCj:
            {
                var preset = CustomJobPresets.FromView(saveCj, out int skipped);
                if (CustomJobPresets.Save(preset))
                {
                    s_presetFeedback = skipped > 0
                        ? FiefdomText.T($"Saved preset '{preset.Name}' ({preset.Duties.Count} duties; {skipped} site-specific omitted).")
                        : FiefdomText.T($"Saved preset '{preset.Name}' ({preset.Duties.Count} duties).");
                }
                else
                {
                    s_presetFeedback = FiefdomText.T("Could not save preset.");
                }
                break;
            }
            case "captain-clear" when town is not null:
                Send(new AppointCaptain(town.Number, CharacterId.None) { Tick = 0 });
                break;
            case "work-filter":
                s_workFilter = Math.Clamp(Number(value), 0, 2);
                break;
            case "work-show-hidden":
                s_showHiddenWork = !s_showHiddenWork;
                break;
            case "hide-line" when town is not null && ActiveLine(town) is { } hideLine:
                Send(new SetLineHidden(town.Number, hideLine.Key, !hideLine.Hidden) { Tick = 0 });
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
                else if (value == "news") s_newsSearch = "";
                else if (value == "race") s_raceSearch = "";
                else if (value == "stock") s_stockSearch = "";
                else if (value == "sales") s_salesSearch = "";
                else if (value == "dd" && s_dropdown is not null) s_dropdown.Query = "";
                break;
            case "res-sub":
                s_resSubTab = Math.Clamp(Number(value), 0, 5);
                if (s_resSubTab != 0) s_statsLastingId = 0;
                break;
            case "policy-kind":
                s_policyFactions = value == "1";
                break;
            case "res-filter":
                s_resFilter = Math.Clamp(Number(value), 0, 4);
                break;
            case "jump-missing":
                SelectTab(FiefdomWindow.ResidentsTab);
                s_resSubTab = 0;
                s_resFilter = 3;
                s_resSearch = "";
                break;
            case "jump-stalled":
                SelectTab(FiefdomWindow.ResidentsTab);
                s_resSubTab = 0;
                s_resFilter = 4;
                s_resSearch = "";
                break;
            case "jump-prisoners":
                SelectTab(FiefdomWindow.ResidentsTab);
                s_resSubTab = 4;
                break;
            case "jump-tab":
                if (value.Length > 0) SelectTab(value);
                break;
            case "sales-toggle":
                s_salesOpen = !s_salesOpen;
                break;
            case "sales-clear" when town is not null:
                Send(new ClearTraderSalesHistory(town.Number) { Tick = 0 });
                break;
            case "inc-cat" when town is not null:
            {
                var bit = (IncinerateCategory)Number(value);
                var next = town.IncinerateCategories ^ bit;
                Send(new SetIncinerateFilter(town.Number, next, town.IncinerateMaxGrade) { Tick = 0 });
                break;
            }
            case "work-idle" when town is not null:
                Send(new PutIdleToWork(town.Number) { Tick = 0 });
                break;
            case "econ" when town is not null:
            {
                var ec = town.Economy;
                switch (value)
                {
                    case "worker-minus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.WorkerWage, Math.Max(FiefdomSystem.MinWorkerWage, ec.EffectiveWorkerWage - FiefdomSystem.WorkerWageStep)) { Tick = 0 });
                        break;
                    case "worker-plus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.WorkerWage, Math.Min(FiefdomSystem.MaxWorkerWage, ec.EffectiveWorkerWage + FiefdomSystem.WorkerWageStep)) { Tick = 0 });
                        break;
                    case "worker-default":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.WorkerWage, null) { Tick = 0 });
                        break;
                    case "guard-minus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.GuardWage, Math.Max(FiefdomSystem.MinGuardWage, ec.EffectiveGuardWage - FiefdomSystem.GuardWageStep)) { Tick = 0 });
                        break;
                    case "guard-plus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.GuardWage, Math.Min(FiefdomSystem.MaxGuardWage, ec.EffectiveGuardWage + FiefdomSystem.GuardWageStep)) { Tick = 0 });
                        break;
                    case "guard-default":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.GuardWage, null) { Tick = 0 });
                        break;
                    case "inn-minus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.InnPrice, Math.Max(FiefdomSystem.MinInnPrice, ec.EffectiveInnPrice - FiefdomSystem.InnPriceStep)) { Tick = 0 });
                        break;
                    case "inn-plus":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.InnPrice, Math.Min(FiefdomSystem.MaxInnPrice, ec.EffectiveInnPrice + FiefdomSystem.InnPriceStep)) { Tick = 0 });
                        break;
                    case "inn-default":
                        Send(new SetTownEconomy(town.Number, TownEconomyField.InnPrice, null) { Tick = 0 });
                        break;
                }
                break;
            }
            case "hours" when town is not null && Pick(town.Lines, Number(value)) is { } cycled:
                Send(new SetLineHours(town.Number, cycled.Key, (Hours)(((int)cycled.Hours + 1) % 4)) { Tick = 0 });
                break;
            case "set-hours" when town is not null && ActiveLine(town) is { } shown:
                Send(new SetLineHours(town.Number, shown.Key, (Hours)Number(value)) { Tick = 0 });
                break;
            case "set-places" when town is not null && ActiveLine(town) is { AllPlaces: >= 0 } limited:
            {
                // "all" takes the limit off; a number at or past the line's places does too.
                int want = value == "all" ? -1 : Number(value);
                Send(new SetLinePlaces(town.Number, limited.Key, want < 0 || want >= limited.AllPlaces ? -1 : want) { Tick = 0 });
                break;
            }
            case "set-sex-rule" when town is not null && ActiveLine(town) is { } srLine
                && srLine.Kind is not (PostKind.AnimalRole or PostKind.AnimalOffer):
            {
                byte rule = (byte)Math.Clamp(Number(value), 0, 2);
                Send(new SetTownPolicy(town.Number, PolicyKind.LineSexRule, srLine.Key, rule) { Tick = 0 });
                break;
            }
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
                ClearTitleUiState();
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
                s_titleEditGen++;
                Send(new SetJobTitle(value, "", "", "", JobTitleDialogueMode.Full, JobTitlePlaces.All) { Tick = 0 });
                break;
            case "title-dlg" when value.Length > 0:
            {
                int dlgSep = value.IndexOf(':');
                if (dlgSep > 0 && dlgSep + 1 < value.Length)
                {
                    var mode = JobTitle.CleanDialogue((JobTitleDialogueMode)Number(value[..dlgSep]));
                    string key = value[(dlgSep + 1)..];
                    var cur = CurrentTitle(key);
                    var next = cur with { Dialogue = mode };
                    s_titleDrafts[key] = next;
                    Send(new SetJobTitle(key, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
                }
                break;
            }
            case "title-places-toggle" when value.Length > 0:
                s_titlePlacesKey = s_titlePlacesKey == value ? null : value;
                break;
            case "title-place" when value.Length > 0:
            {
                int plSep = value.IndexOf(':');
                if (plSep > 0 && plSep + 1 < value.Length)
                {
                    var flag = JobTitle.CleanPlaces((JobTitlePlaces)Number(value[..plSep]));
                    string key = value[(plSep + 1)..];
                    var cur = CurrentTitle(key);
                    var next = cur with { Places = JobTitle.CleanPlaces(cur.Places ^ flag) };
                    s_titleDrafts[key] = next;
                    Send(new SetJobTitle(key, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
                }
                break;
            }
            case "title-places-all" when value.Length > 0:
            {
                var cur = CurrentTitle(value);
                var next = cur with { Places = JobTitlePlaces.All };
                s_titleDrafts[value] = next;
                Send(new SetJobTitle(value, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
                break;
            }
            case "title-places-none" when value.Length > 0:
            {
                var cur = CurrentTitle(value);
                var next = cur with { Places = JobTitlePlaces.None };
                s_titleDrafts[value] = next;
                Send(new SetJobTitle(value, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
                break;
            }
            case "toggle-captain-title":
                s_editCaptainTitle = !s_editCaptainTitle;
                if (!s_editCaptainTitle && s_titlePlacesKey == FiefdomSystem.CaptainTitleKey) s_titlePlacesKey = null;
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
                Send(new ClearPost(leaver.Id) { Tick = 0, LastingId = leaver.LastingId });
                break;
            case "attack" when town is not null && town.Policies.FirstOrDefault(p => !p.Faction && p.Id == value) is { } race:
                {
                    var nextMask = !race.TwoSexes
                        ? (race.AttackMask == SexMask.None ? SexMask.Both : SexMask.None)
                        : race.AttackMask switch
                        {
                            SexMask.None => SexMask.Male,
                            SexMask.Male => SexMask.Female,
                            SexMask.Female => SexMask.Both,
                            _ => SexMask.None,
                        };
                    Send(new SetTownPolicy(town.Number, PolicyKind.AttackRaceSex, race.Id, (byte)nextMask) { Tick = 0 });
                }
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
                Send(new ReleaseGuard(guard.Id) { Tick = 0, LastingId = guard.LastingId });
                break;
            case "sells" when town is not null && ActiveLine(town) is { } counters:
                foreach (var site in counters.Sites) Send(new SetSells(site, counters.Sells ^ (Goods)Number(value)) { Tick = 0 });
                break;
            case "buy-surplus" when town is not null && ActiveLine(town) is { } shopLine && shopLine.Sites.Count > 0:
                Send(new SetBuySurplus(shopLine.Sites[0], !shopLine.BuySurplus) { Tick = 0 });
                break;
            case "reclaim" when town is not null && Pick(town.People, Number(value)) is { FromPlayer: true, Status: ResidentStatus.Normal } settled:
                Send(new ReclaimResident(settled.Id) { Tick = 0 });
                break;
            case "res-unassign" when town is not null && Pick(town.People, Number(value)) is { Post.Length: > 0 } unassigning:
                Send(new ClearPost(unassigning.Id) { Tick = 0, LastingId = unassigning.LastingId });
                break;
            case "res-evict" when town is not null && Pick(town.People, Number(value)) is { } evicting:
                s_confirm = new Confirm(evicting.Id, evicting.Name, town.Name, evicting.LastingId);
                break;
            case "char-title" when town is not null && Pick(town.People, Number(value)) is { } person:
                if (!person.Id.IsNone) FiefdomSystem.OpenCustomTitleEditor(person.Id);
                break;
            case "char-stats":
                s_statsLastingId = ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong sid) ? sid : 0UL;
                break;
            case "char-stats-close":
                s_statsLastingId = 0;
                break;
            case "char-stats-step" when town is not null && town.People.Count > 0:
            {
                int cur = -1;
                for (int pi = 0; pi < town.People.Count; pi++)
                    if (town.People[pi].LastingId == s_statsLastingId) { cur = pi; break; }
                int delta = Number(value) >= 0 ? 1 : -1;
                int next = cur < 0 ? 0 : (cur + delta + town.People.Count) % town.People.Count;
                s_statsLastingId = town.People[next].LastingId;
                break;
            }
            case "enslave" when town is not null:
                Send(new SetEnslavePolicy(town.Number, !town.EnslavePrisoners) { Tick = 0 });
                break;
            case "recruit-prisoners" when town is not null:
                Send(new SetRecruitPolicy(town.Number, !town.RecruitPrisoners) { Tick = 0 });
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
                Send(new SetJobUniform(town.Number, value, s_targetedCharId, Clear: false) { Tick = 0 });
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
            case "allow-members" when town is not null && FiefdomSystem.LocalViewer.LeadsFaction:
                Send(new SetAllowMembersManage(town.Number, !town.AllowMembersManage) { Tick = 0 });
                break;
            case "fate" when town is not null && town.Policies.FirstOrDefault(p => !p.Faction && p.Id == value) is { } fr:
                Send(new SetTownPolicy(town.Number, PolicyKind.RaceFate, fr.Id, (byte)NextFate(fr.Fate)) { Tick = 0 });
                break;
            case "fate-faction" when town is not null && town.Policies.FirstOrDefault(p => p.Faction && p.Id == value) is { } ff:
                Send(new SetTownPolicy(town.Number, PolicyKind.FactionFate, ff.Id, (byte)NextFate(ff.Fate)) { Tick = 0 });
                break;
            case "no-steward" when town is not null:
                Send(new SetTownPolicy(town.Number, PolicyKind.NoStewardSentence, "", (byte)(town.NoStewardSentence switch
                {
                    Sentence.Keep => Sentence.Free,
                    Sentence.Free => Sentence.Recruit,
                    Sentence.Recruit => Sentence.Enslave,
                    Sentence.Enslave => Sentence.Execute,
                    _ => Sentence.Keep,
                })) { Tick = 0 });
                break;
            case "runaways" when town is not null:
                Send(new SetTownPolicy(town.Number, PolicyKind.Runaways, "", (byte)(((int)town.Runaways + 1) % 3)) { Tick = 0 });
                break;
            case "free-after" when town is not null:
                Send(new SetTownPolicy(town.Number, PolicyKind.FreeAfterDays, "", (byte)(town.FreeAfterDays switch { 0 => 15, 15 => 30, _ => 0 })) { Tick = 0 });
                break;
            case "loot" when town is not null:
                Send(new SetTownPolicy(town.Number, PolicyKind.Loot, "", (byte)(((int)town.Loot + 1) % 3)) { Tick = 0 });
                break;
            case "auto-cage" when town is not null:
                Send(new SetAutoCageHostiles(town.Number, !town.AutoCageHostiles) { Tick = 0 });
                break;
            case "civ-fights" when town is not null:
                Send(new SetCiviliansJoinFights(town.Number, !town.CiviliansJoinFights) { Tick = 0 });
                break;
            case "toggle-local-life" when town is not null:
                Send(new SetLocalResidentLife(town.Number, !town.LocalResidentLife) { Tick = 0 });
                break;
            case "toggle-public-jobs" when town is not null && town.IsCityProperty:
                Send(new SetPublicTownJobs(town.Number, !town.PublicTownJobs) { Tick = 0 });
                break;
            case "toggle-map-hide":
                FiefdomSettings.SetHideSettlersOnMap(!FiefdomSettings.Current.HideSettlersOnMap);
                break;
            case "toggle-name-hide":
                FiefdomSettings.SetHideResidentNames(!FiefdomSettings.Current.HideResidentNames);
                break;
            case "toggle-interior-hide":
                FiefdomSettings.SetHideResidentInteriors(!FiefdomSettings.Current.HideResidentInteriors);
                break;
            case "hire-accept":
                if (FiefdomSystem.View.HireTalkFor(FiefdomSystem.LocalViewer.SeatId) is { CanAfford: true } openHire)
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
        string text = FiefdomText.Plural("{1} guard", "{1} guards", cv.Guards, cv.Guards);
        if (cv.PackAnimals > 0) text += ", " + FiefdomText.Plural("{1} pack animal", "{1} pack animals", cv.PackAnimals, cv.PackAnimals);
        if (cv.GuardAnimals > 0) text += ", " + FiefdomText.Plural("{1} guard animal", "{1} guard animals", cv.GuardAnimals, cv.GuardAnimals);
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
    /// Conservative character capacity for one line of text inside <paramref name="widthPx"/> layout pixels at <paramref name="scale"/>
    /// (MeitouClient draws UiNode labels without clipping or auto-wrapping).
    /// </summary>
    /// <summary>
    /// A small button's width: <paramref name="width"/>, sized for the English, or wider when <paramref name="english"/>'s translation needs it.
    /// </summary>
    static float ButtonW(string english, float width) => Math.Max(width, FiefdomText.ShownWidth(FiefdomText.T(english), SmallButtonScale) + 14f);

    static int CharsFor(float widthPx, float scale = 0.90f) =>
        Math.Max(6, (int)MathF.Floor(Math.Max(0f, widthPx) / (8.15f * FiefdomText.Widen * scale)));

    /// <summary>
    /// Truncates plain <paramref name="text"/> to fit within <paramref name="widthPx"/> layout pixels at <paramref name="scale"/>, appending "..."
    /// when shortened. Never breaks inline colour tags (always call before <see cref="Esc"/> and before prepending colour codes).
    /// </summary>
    static string FitText(string text, float widthPx, float scale = 0.90f)
    {
        text = FiefdomText.T(text);
        int max = CharsFor(widthPx, scale);
        if (ColumnsOf(text) <= max) return text;
        return max <= 3 ? Columns(text, 0, max) : string.Concat(Columns(text, 0, max - 3).TrimEnd(), "...");
    }

    /// <summary>
    /// How many character widths a character takes: 2 for Chinese, Japanese and Korean characters and full-width forms, 1 for the rest.
    /// </summary>
    static int ColumnsOf(char c) => c >= '\u2E80' ? 2 : 1;

    /// <summary>
    /// Whether a line may break before <paramref name="at"/> without a space: next to a Chinese, Japanese or Korean character, which run
    /// without spaces, but never before closing punctuation or after an opening bracket.
    /// </summary>
    static bool CanBreakBefore(string text, int at) =>
        (ColumnsOf(text[at]) == 2 || ColumnsOf(text[at - 1]) == 2)
        && "\uFF0C\u3002\uFF1A\uFF1B\u3001\uFF09\uFF01\uFF1F\u300D\u300F".IndexOf(text[at]) < 0 && "\uFF08\u300C\u300E".IndexOf(text[at - 1]) < 0;

    static int ColumnsOf(string text)
    {
        int n = 0;
        foreach (char c in text) n += ColumnsOf(c);
        return n;
    }

    /// <summary>The longest part of <paramref name="text"/> from <paramref name="start"/> within <paramref name="columns"/> widths.</summary>
    static string Columns(string text, int start, int columns) => text[start..ColumnsEnd(text, start, columns)];

    static int ColumnsEnd(string text, int start, int columns)
    {
        int end = start, n = 0;
        while (end < text.Length && n + ColumnsOf(text[end]) <= columns) n += ColumnsOf(text[end++]);
        return end;
    }

    /// <summary>
    /// Appends one or more wrapped labels into a column-flow container so prose never overflows <paramref name="widthPx"/>.
    /// </summary>
    static void AddWrappedLines(UiNode into, Keys keys, string idPrefix, string text, float widthPx, string style, float scale = 0.85f,
        float lineH = 18f, string linePrefix = "")
    {
        int max = Math.Max(12, CharsFor(widthPx - 12f, scale) - linePrefix.Length);
        int n = 0;
        foreach (string chunk in WrapText(text, max))
        {
            into.Children.Add(new UiNode(keys.Node(n == 0 ? idPrefix : $"{idPrefix}-{n}"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, lineH), Style = style, Text = linePrefix + Esc(chunk),
            });
            n++;
        }
    }

    /// <summary>
    /// <paramref name="text"/> (translated first) in lines of at most <paramref name="maxChars"/> character widths, broken at spaces where
    /// there are any (Chinese has none, so it breaks anywhere).
    /// </summary>
    static IEnumerable<string> WrapText(string text, int maxChars)
    {
        text = FiefdomText.T(text);
        if (ColumnsOf(text) <= maxChars) { yield return text; yield break; }
        int start = 0;
        while (start < text.Length)
        {
            int end = ColumnsEnd(text, start, maxChars);
            if (end <= start) end = start + 1;
            if (end >= text.Length) { yield return text[start..]; yield break; }
            int cut = start;
            for (int k = end; k > start; k--)
                if (text[k] == ' ' || CanBreakBefore(text, k)) { cut = k; break; }
            if (cut <= start) cut = end;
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
            else if (target == "news") s_newsSearch = raw;
            else if (target == "race") s_raceSearch = raw;
            else if (target == "stock") s_stockSearch = raw;
            else if (target == "sales") s_salesSearch = raw;
            else if (target == "dd" && s_dropdown is not null) s_dropdown.Query = raw;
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
        var cur = CurrentTitle(target);
        JobTitle next;
        if (kind == "before")
        {
            if (raw.Length > JobTitle.MaxPartLength) raw = raw[..JobTitle.MaxPartLength];
            next = cur with { Before = raw };
        }
        else if (kind == "after")
        {
            if (raw.Length > JobTitle.MaxPartLength) raw = raw[..JobTitle.MaxPartLength];
            next = cur with { After = raw };
        }
        else if (kind == "replace")
        {
            if (raw.Length > JobTitle.MaxReplaceLength) raw = raw[..JobTitle.MaxReplaceLength];
            next = cur with { Replace = raw };
        }
        else return;
        s_titleDrafts[target] = next;
        Send(new SetJobTitle(target, next.Before, next.After, next.Replace, next.Dialogue, next.Places) { Tick = 0 });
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
    /// The next fate a race or faction row's button gives: cage, recruit, enslave, execute, then round again.
    /// </summary>
    internal static DownedFate NextFate(DownedFate fate) => fate switch
    {
        DownedFate.Cage => DownedFate.Recruit,
        DownedFate.Recruit => DownedFate.Enslave,
        DownedFate.Enslave => DownedFate.Execute,
        _ => DownedFate.Cage,
    };

    /// <summary>
    /// The player's next sentence for a prisoner: the town decides (steward or policy), then hold, recruit, enslave, execute, then round again.
    /// </summary>
    internal static Sentence NextSentence(PrisonerLine prisoner) =>
        !prisoner.ByPlayer ? Sentence.Keep
        : prisoner.Sentence switch
        {
            Sentence.Keep => Sentence.Recruit,
            Sentence.Recruit => Sentence.Enslave,
            Sentence.Enslave => Sentence.Execute,
            _ => Sentence.None,
        };

    /// <summary>
    /// The Prisoners list's sentence button.
    /// </summary>
    internal static string SentenceButton(PrisonerLine prisoner) =>
        !prisoner.ByPlayer ? "Town decides"
        : prisoner.Sentence switch
        {
            Sentence.Recruit => "Recruit",
            Sentence.Enslave => "Enslave",
            Sentence.Execute => "Execute",
            _ => "Hold",
        };

    /// <summary>
    /// A prisoner's sentence as the Prisoners list shows it.
    /// </summary>
    static string SentenceText(PrisonerLine prisoner, TownView town)
    {
        string by = prisoner.ByPlayer ? "by you" : prisoner.ByPolicy ? "by town policy" : "by the steward";
        return prisoner.Sentence switch
        {
            Sentence.Keep => FiefdomText.T($"held indefinitely ({by})"),
            Sentence.Recruit => prisoner.RecruitStatus.Length > 0
                ? FiefdomText.T($"attempting recruitment ({by}; {prisoner.RecruitStatus})")
                : FiefdomText.T($"attempting recruitment ({by})"),
            Sentence.Execute => FiefdomText.T($"to be executed ({by})"),
            Sentence.Enslave when !town.EnslavePrisoners => FiefdomText.T($"to be enslaved ({by}); slavery is off in Policies"),
            Sentence.Enslave => FiefdomText.T($"to be enslaved ({by})"),
            _ when town.StewardId.IsNone && town.NoStewardSentence == Sentence.Keep => "no sentence: held until you or a steward give one",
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
    /// The seven-tab Fiefdom window (up to 1140 by 720 at 1080 lines and 100%, scaled with the interface and clamped cleanly inside smaller
    /// viewports) over a clear backdrop that closes it on a click outside.
    /// </summary>
    static UiNode BuildWindow(UiFrameContext frame, Keys keys)
    {
        var hidden = new UiNode(keys.Node("window-backdrop")) { Visible = false };
        if (s_window is not { } window) return hidden;

        var fiefdom = FiefdomSystem.View;
        if (!fiefdom.Towns.Contains(window.Town) || !fiefdom.Details.TryGetValue(window.Town, out var town)
            || !FiefdomSystem.LocalViewer.OwnsFaction(town.OwnerFaction))
        {
            s_window = null;
            ClearTitleUiState();
            return hidden;
        }

        // Laid out in pixels of a 1080-line screen at 100% and drawn at the interface scale, so on a large screen or a raised Interface
        // scale the window grows with its text; it never outgrows the screen.
        var view = LayoutView(frame);
        float winW = Math.Min(Math.Clamp(view.Width - 40f, 700f, 1140f), Math.Max(320f, view.Width - 16f));
        float winH = Math.Min(Math.Clamp(view.Height - 40f, 500f, 720f), Math.Max(240f, view.Height - 16f));
        float defX = Math.Max(8f, (view.Width - winW) / 2f);
        float defY = Math.Max(8f, (view.Height - winH) / 2f);
        s_lastWinW = winW;
        s_lastWinH = winH;
        s_lastWinDefault = new Vector2(defX, defY);
        var pos = s_winPos is { } saved ? ClampWindowPos(saved, winW, winH, view.Width, view.Height) : s_lastWinDefault;
        if (s_winPos.HasValue) s_winPos = pos;
        float winX = pos.X;
        float winY = pos.Y;

        var panel = new UiNode(keys.Node("window")) { Placement = P(winW, winH, winX, winY), Style = keys.Panel };

        // Draggable header strip (title, live status pills); interactive buttons sit on panel above header so clicking them never starts a drag.
        const float pad = 10f, headerH = 36f;
        float headerW = winW - pad * 2;
        long net = town.Budget.NetPerDay;
        string netHex = net >= 0 ? HexGood : HexBad;
        string netSign = net >= 0 ? "+" : "";
        string openHex = town.Open ? HexGood : HexBad;
        string idleHex = town.Unposted.Count > 0 ? HexGold : HexDim;
        (string Id, string Text, float W, bool Essential)[] pills = town.IsCityProperty
            ?
            [
                ("pill-res", FiefdomText.T($"Residents {HexBright}{town.Residents}"), 104f, true),
                ("pill-beds", FiefdomText.T($"Beds {HexBright}{town.FreeBeds} free"), 92f, false),
                ("pill-idle", FiefdomText.T($"Idle {idleHex}{town.Unposted.Count}"), 62f, false),
                ("pill-net", FiefdomText.T($"Net {netHex}{netSign}{FiefdomView.FormatNum(net)}/d"), 124f, true),
                ("pill-city", $"{HexGold}{FiefdomText.T("City Property")}", 104f, true),
            ]
            :
            [
                ("pill-res", FiefdomText.T($"Residents {HexBright}{town.Residents}/{town.Cap}"), 112f, true),
                ("pill-beds", FiefdomText.T($"Beds {HexBright}{town.FreeBeds} free"), 92f, false),
                ("pill-idle", FiefdomText.T($"Idle {idleHex}{town.Unposted.Count}"), 62f, false),
                ("pill-net", FiefdomText.T($"Net {netHex}{netSign}{FiefdomView.FormatNum(net)}/d"), 124f, true),
                ("pill-open", FiefdomText.T($"Settlers {openHex}{(town.Open ? "Open" : "Closed")}"), 104f, true),
            ];
        bool compactHeader = headerW < 800f;
        float pillRight = 34f; // leave space for X close button
        var pillNodes = new List<UiNode>(pills.Length);
        for (int p = pills.Length - 1; p >= 0; p--)
        {
            var pill = pills[p];
            if (compactHeader && !pill.Essential) continue;
            float pillW = Math.Max(pill.W, FiefdomText.ShownWidth(pill.Text, 0.85f) + 12f);
            pillNodes.Add(new UiNode(keys.Node(pill.Id), UiNodeKind.Label)
            {
                Placement = P(pillW, 24f, Right: pillRight, Top: 6f), Style = keys.Pill, Text = pill.Text, Pickable = false,
            });
            pillRight += pillW + 5f;
        }

        var ownedTowns = fiefdom.Details.Values
            .Where(t => FiefdomSystem.LocalViewer.OwnsFaction(t.OwnerFaction))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Number)
            .ToList();
        bool showSwitcher = ownedTowns.Count >= 2;

        float titleW = Math.Max(110f, headerW - pillRight - 16f);
        bool canManage = FiefdomSystem.LocalViewer.CanManage(town);
        string readOnly = FiefdomText.T("(Read-only)");
        string fullTitle = canManage ? FiefdomText.T($"Fiefdom: {town.Name}") : FiefdomText.T($"Fiefdom: {town.Name}") + " " + readOnly;
        string fitTitle = showSwitcher ? fullTitle : FitText(fullTitle, titleW, 1.08f);
        string headerTip = !showSwitcher && fitTitle != fullTitle
            ? $"{Esc(fullTitle)} - {FiefdomText.T("Drag to move window")}"
            : "Drag to move window";
        var header = new UiNode(keys.Node("win-header"))
        {
            Placement = P(headerW, headerH, pad, 8f),
            Style = keys.HeaderBar,
            Action = keys.Do,
            Argument = "win-drag",
            Pointer = UiPointerEvents.Drag | UiPointerEvents.Release,
            Tooltip = headerTip,
        };
        foreach (var pn in pillNodes) header.Children.Add(pn);

        UiNode? switcherBtn = null;
        if (showSwitcher)
        {
            float switchW = Math.Clamp(titleW, 140f, 340f);
            string swLabel = FiefdomText.T($"{town.Name} ({ownedTowns.Count} towns) v");
            switcherBtn = new UiNode(keys.Node("window-town-switch"), UiNodeKind.Button)
            {
                Placement = P(switchW, 24f, pad + 8f, 14f), Style = keys.SmallChosen,
                Text = Esc(FitText(swLabel, switchW - 12f, SmallButtonScale)),
                Tooltip = Esc(fullTitle + " - click to switch between your Fiefdom towns"),
                Action = keys.Do, Argument = "dd:switch-town",
            };
        }
        else
        {
            string titleText = !canManage && fitTitle.EndsWith(readOnly, StringComparison.Ordinal)
                ? $"{Esc(fitTitle[..^readOnly.Length])}{HexDim}{Esc(readOnly)}"
                : Esc(fitTitle);
            header.Children.Add(new UiNode(keys.Node("window-title"), UiNodeKind.Label)
            {
                Placement = P(titleW, headerH, 10f, 0f), Style = keys.TitleLeft, Text = titleText, Pickable = false,
            });
        }

        panel.Children.Add(header);
        if (switcherBtn is not null) panel.Children.Add(switcherBtn);
        panel.Children.Add(new UiNode(keys.Node("window-close"), UiNodeKind.Button)
        {
            Placement = P(24f, 24f, Right: pad + 5f, Top: 14f), Style = keys.Small, Text = "X", Action = keys.Do, Argument = "close",
        });

        // Body container (made before the tab buttons for the window hooks, which get it; it joins the panel after them either way)
        const float bodyY = TabY + TabH + 8f;
        float bodyW = winW - pad * 2;
        float bodyH = winH - bodyY - 10f;
        var body = new UiNode(keys.Node("win-body")) { Placement = P(bodyW, bodyH, pad, bodyY), Pickable = false };

        // With a window hook registered the tabs and the window are shaped by the hooks; a hook that fails is switched off and the window is
        // built again without it.
        if (FiefdomWindow.HasHooks) return BuildShapedWindow(frame, keys, fiefdom, window, town, panel, body, winW, bodyW, bodyH) ?? BuildWindow(frame, keys);

        // Seven top-level tabs (six on a scoped City Property: Law & Defense is omitted)
        var shownTabIds = new List<string>(TabIds.Length);
        var shownTabNames = new List<string>(Tabs.Length);
        for (int i = 0; i < TabIds.Length; i++)
        {
            if (town.IsCityProperty && TabIds[i] == FiefdomWindow.PoliciesTab) continue;
            shownTabIds.Add(TabIds[i]);
            shownTabNames.Add(Tabs[i]);
        }
        int shownIdx = shownTabIds.IndexOf(s_tabId);
        if (shownIdx < 0)
        {
            shownIdx = 0;
            s_tabId = FiefdomWindow.OverviewTab;
        }
        int tab = Array.IndexOf(TabIds, s_tabId);
        if (tab < 0) tab = 0;
        for (int i = 0; i < shownTabIds.Count; i++)
            AddTabButton(panel, keys, winW, i, shownTabIds.Count, shownTabNames[i], i == shownIdx, $"tab-id:{shownTabIds[i]}");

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
        string shown = FiefdomText.T(caption);
        bool compact = tabW < 130f || FiefdomText.ShownWidth(shown, 1f) + 12f > tabW;
        float scale = compact ? SmallButtonScale : 1f;
        bool hasColor = shown.IndexOf('#') >= 0;
        string fit = hasColor ? shown : FitText(shown, Math.Max(40f, tabW - 10f), scale);
        panel.Children.Add(new UiNode(keys.Node($"tab-{i}"), UiNodeKind.Button)
        {
            Placement = P(tabW, TabH, pad + i * (tabW + TabGap), TabY),
            Style = compact ? (chosen ? keys.SmallChosen : keys.Small) : (chosen ? keys.Chosen : keys.Button),
            Text = hasColor ? fit : Esc(fit),
            Tooltip = fit != shown ? Esc(shown) : "",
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
            case 5:
                BuildEconomyTab(body, bodyW, bodyH, keys, fiefdom.Counts.GetValueOrDefault(window.Town), town);
                break;
            case 6:
                BuildSettingsTab(body, bodyW, bodyH, keys, town);
                break;
            default:
                BuildOverviewTab(body, bodyW, bodyH, keys, fiefdom.Counts.GetValueOrDefault(window.Town), town);
                break;
        }
    }

    /// <summary>
    /// The window's root: a transparent pass-through popup-layer container (preserving the <c>window-backdrop</c> hook id) so clicks inside the
    /// window always sit above every game panel and HUD bar while clicks outside pass through to the world after moving the window aside.
    /// </summary>
    static UiNode WindowRoot(Keys keys, UiNode panel)
    {
        var root = new UiNode(keys.Node("window-backdrop")) { Pickable = false, Layer = UiOverlayLayer.Popup };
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
        if (town.IsCityProperty && s_tabId == FiefdomWindow.PoliciesTab)
            s_tabId = FiefdomWindow.OverviewTab;
        var context = new FiefdomWindowContext(frame, town, body, bodyW, bodyH, s_tabId);
        var tabs = new List<FiefdomWindowTab>(Tabs.Length + 2);
        for (int i = 0; i < Tabs.Length; i++)
        {
            if (town.IsCityProperty && TabIds[i] == FiefdomWindow.PoliciesTab) continue;
            tabs.Add(new FiefdomWindowTab(TabIds[i], Tabs[i]));
        }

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

    #region Shared UI helpers

    static UiNode MakeCard(Keys keys, string id, string title, string rightNote, float x, float y, float w, float h)
    {
        var card = new UiNode(keys.Node(id)) { Placement = P(w, h, x, y), Style = keys.Card };
        float rightW = rightNote.Length > 0 ? Math.Min(185f, MathF.Floor(w * 0.44f)) : 0f;
        float titleW = Math.Max(80f, w - rightW - 20f);
        string fitTitle = FitText(title, titleW, 0.85f);
        card.Children.Add(new UiNode(keys.Node(id + "-t"), UiNodeKind.Label)
        {
            Placement = P(titleW, 22f, 8f, 4f), Style = keys.CardTitle, Text = fitTitle,
            Tooltip = fitTitle != title ? title : "",
        });
        if (rightNote.Length > 0)
        {
            string shownRight = rightNote.IndexOf('#') >= 0 ? rightNote : FitText(rightNote, rightW, 0.90f);
            card.Children.Add(new UiNode(keys.Node(id + "-r"), UiNodeKind.Label)
            {
                Placement = P(rightW, 22f, Right: 8f, Top: 4f), Style = keys.RightText, Text = shownRight,
                Tooltip = shownRight != rightNote ? rightNote : "",
            });
        }
        return card;
    }

    static float AddKvRow(UiNode card, Keys keys, string id, float y, int rowIdx, string keyText, string valueText, float rowW = 420f)
    {
        var row = new UiNode(keys.Node(id))
        {
            Placement = P(new UiLength(-12f, 1f), 24f, 6f, y), Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
        };
        float keyPx = Math.Max(80f, rowW * 0.50f - 8f);
        float valPx = Math.Max(80f, rowW * 0.50f - 10f);
        string shownKey = keyText.IndexOf('#') >= 0 ? keyText : FitText(keyText, keyPx, 0.90f);
        string shownVal = valueText.IndexOf('#') >= 0 ? valueText : FitText(valueText, valPx, 0.90f);
        row.Children.Add(new UiNode(keys.Node(id + "-k"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-6f, 0.50f), 22f, 6f, 1f), Style = keys.Text, Text = shownKey,
            Tooltip = shownKey != keyText ? keyText : "",
        });
        row.Children.Add(new UiNode(keys.Node(id + "-v"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-10f, 0.50f), 22f, Right: 6f, Top: 1f), Style = keys.RightText, Text = shownVal,
            Tooltip = shownVal != valueText ? valueText : "",
        });
        card.Children.Add(row);
        return y + 25f;
    }

    static UiNode MakeSettingRow(Keys keys, string id, int rowIdx, string label, float labelMaxPx = 280f)
    {
        var row = new UiNode(keys.Node(id))
        {
            Placement = P(UiLength.Fill, 28f), Style = rowIdx % 2 == 0 ? keys.RowEven : keys.RowOdd,
        };
        string fit = FitText(label, labelMaxPx, 0.90f);
        row.Children.Add(new UiNode(keys.Node(id + "-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-148f, 1f), 24f, 8f, 2f), Style = keys.Text, Text = Esc(fit),
            Tooltip = fit != label ? label : "",
        });
        return row;
    }

    static UiNode MakeButtonRow(Keys keys, string id, float height, float rowWidthPx, params (string Id, string Caption, string Arg, bool Lit)[] buttons)
    {
        var row = new UiNode(keys.Node(id)) { Placement = P(UiLength.Fill, height), Pickable = false };
        if (buttons.Length == 0) return row;
        float share = 1f / buttons.Length;
        float btnTextW = Math.Max(36f, rowWidthPx * share - 12f);
        for (int i = 0; i < buttons.Length; i++)
        {
            var (bid, cap, arg, lit) = buttons[i];
            string fit = FitText(cap, btnTextW, SmallButtonScale);
            row.Children.Add(new UiNode(keys.Node(bid), UiNodeKind.Button)
            {
                Placement = P(new UiLength(i == buttons.Length - 1 ? 0f : -4f, share), height, new UiLength(0f, i * share), 0f),
                Style = lit ? keys.SmallChosen : keys.Small,
                Text = fit,
                Tooltip = fit != cap ? cap : "",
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
        Goods.Drugs => "Drinks & Drugs",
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
            if (!FiefdomSystem.LocalViewer.OwnsFaction(town.OwnerFaction) || !FiefdomSystem.LocalViewer.CanManage(town)) continue;
            if (town.Groups.FirstOrDefault(g => g.Waiting) is not { } group) continue;

            var sheet = new Sheet(keys, 640);
            sheet.Title("notice-title", FiefdomText.T($"Settlers at {town.Name}"));
            sheet.Line("notice-text", group.Text);
            if (group.CannotAccept is { } why) sheet.Line("notice-why", FiefdomText.T($"Can't take them in: {why}."), note: true);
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
            string fit = FitText(text, width - Pad * 2, 1.0f);
            _nodes.Add(new UiNode(keys.Node(id), UiNodeKind.Label)
            {
                Placement = P(width - Pad * 2, TitleH, Pad, _y), Style = keys.Title, Text = fit,
                Tooltip = fit != text ? text : "",
            });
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
            var root = new UiNode(keys.Node(id + "-backdrop")) { Style = keys.Backdrop, Action = action, Argument = argument, Layer = UiOverlayLayer.Popup };
            root.Children.Add(panel);
            return root;
        }
    }

    /// <summary>
    /// Places a gold map marker on the world map for every Road patrol that has a destination town picked, so settlements with duplicate names
    /// (such as Waystations or Slave Farms) are unmistakable on the map.
    /// </summary>
    static IEnumerable<UiMapMarker> PatrolMapMarkers(UiMapContext _)
    {
        var view = FiefdomSystem.View;
        if (view.Details.Count == 0) yield break;
        var viewer = FiefdomSystem.LocalViewer;
        var colour = new Vector4(1f, 0.82f, 0.25f, 1f);
        foreach (var town in view.Details.Values)
        {
            if (!viewer.OwnsFaction(town.OwnerFaction)) continue;
            foreach (var line in town.Lines)
            {
                if (line.Kind != PostKind.PatrolLeader) continue;
                foreach (var pt in line.Patrols)
                {
                    if (pt.Road.Length == 0 || pt.RoadPos == Vector2.Zero) continue;
                    string region = pt.RoadRegion.Length > 0 ? $" ({FiefdomText.T(pt.RoadRegion)})" : "";
                    yield return new UiMapMarker(
                        pt.RoadPos,
                        "Movement",
                        colour,
                        Label: FiefdomText.T($"Patrol {pt.Number}: {pt.RoadName}"),
                        Tooltip: FiefdomText.T($"{town.Name} - Road patrol {pt.Number} ({pt.Stage})\nDestination: {pt.RoadName}{region}"),
                        FromLevel: 0,
                        Scale: 1.15f);
                }
            }
        }
    }

    #endregion
}
