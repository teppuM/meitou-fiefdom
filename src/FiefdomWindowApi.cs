using System.Globalization;
using System.Reflection;
using Meitou.Game.Ui;

namespace Fiefdom;

/// <summary>
/// What another code mod implements to change Fiefdom's town window and Fiefdom's building panel buttons. Register it with
/// <see cref="FiefdomWindow.RegisterHook"/>. Every method has an empty default, so a hook implements only what it needs. All of them are called
/// on the interface's thread, every frame the window is open or the building panel is laid out, so they must be cheap; they read only their
/// context and <see cref="FiefdomSystem.View"/>, never the world, and change the world only by queueing commands. Nothing a hook does is saved.
/// A method that throws switches its hook off for the rest of the session, and Fiefdom writes one line to the game's log about it.
/// </summary>
public interface IFiefdomWindowHook
{
    /// <summary>
    /// Called each frame the window is open, before the tab buttons are drawn, with the tabs in the order they will show: Fiefdom's five
    /// (<see cref="FiefdomWindow.OverviewTab"/>, <see cref="FiefdomWindow.WorkTab"/>, <see cref="FiefdomWindow.ResidentsTab"/>,
    /// <see cref="FiefdomWindow.SettlersTab"/>, <see cref="FiefdomWindow.PoliciesTab"/>) as changed by the hooks called before this one. Add,
    /// remove, reorder or rename tabs, or give any tab a <see cref="FiefdomWindowTab.Build"/> of your own to replace its content. The list must
    /// hold no null entries. The context's <see cref="FiefdomWindowContext.Body"/> is still empty here.
    /// </summary>
    void ShapeTabs(FiefdomWindowContext context, IList<FiefdomWindowTab> tabs) { }

    /// <summary>
    /// Called each frame the window is open, after the whole window is built for the frame. <paramref name="window"/> is the window's root: the
    /// clear backdrop that closes the window on a click outside it (Fiefdom id <c>window-backdrop</c>), holding the window panel (<c>window</c>),
    /// which holds the header (<c>win-header</c>), the tab buttons (<c>tab-0</c>, <c>tab-1</c> and on, by position) and the tab body
    /// (<c>win-body</c>, also <see cref="FiefdomWindowContext.Body"/>). Edit, move, hide, remove or add any node; <see cref="FiefdomWindow"/> has
    /// helpers to find, copy, hide, replace and remove Fiefdom's nodes. Use only style keys that are registered: an unknown style key stops the game
    /// from drawing the whole window for that frame.
    /// </summary>
    void ShapeWindow(FiefdomWindowContext context, UiNode window) { }

    /// <summary>
    /// Called whenever the game lays out the panel of a selected building or placed piece (which can be every frame), with the buttons Fiefdom
    /// would show on it, possibly none, as changed by the hooks called before this one. Add, remove, reorder or replace buttons. Every button
    /// must have a caption and a press; a list that breaks this counts as a throw. A press runs on the interface's thread and changes the world
    /// only through <see cref="UiBuildingContext.Enqueue"/> (on <see cref="FiefdomBuildingContext.Panel"/>).
    /// </summary>
    void ShapeBuildingButtons(FiefdomBuildingContext context, IList<UiBuildingAction> buttons) { }
}

/// <summary>
/// One tab of Fiefdom's town window: its id, the caption on its button, and what fills its body when it is chosen. Fiefdom makes its own five
/// afresh each frame, so a change a hook makes to one lasts only while the hook keeps making it.
/// </summary>
public sealed class FiefdomWindowTab
{
    string _caption;

    /// <summary>
    /// A tab with id <paramref name="id"/>, caption <paramref name="caption"/> and body builder <paramref name="build"/> (null: Fiefdom's own content
    /// when the id is one of Fiefdom's tab ids, else an empty body).
    /// </summary>
    public FiefdomWindowTab(string id, string caption, Action<FiefdomWindowContext>? build = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(caption);
        Id = id;
        _caption = caption;
        Build = build;
    }

    /// <summary>
    /// The tab's stable id, which the window remembers the chosen tab by. Fiefdom's own are <see cref="FiefdomWindow.OverviewTab"/>,
    /// <see cref="FiefdomWindow.WorkTab"/>, <see cref="FiefdomWindow.ResidentsTab"/>, <see cref="FiefdomWindow.SettlersTab"/> and
    /// <see cref="FiefdomWindow.PoliciesTab"/>; another mod's should start with its own id (for example <c>yourmod:stores</c>). Keep ids unique in
    /// the list: a click on a tab chooses the first tab with its id.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// The text on the tab's button, shown as given (MyGUI colour tags such as <c>#FFD973</c> work; write <c>##</c> for a plain #).
    /// </summary>
    public string Caption
    {
        get => _caption;
        set => _caption = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Fills the tab's body while the tab is chosen, called once a frame after every hook's <see cref="IFiefdomWindowHook.ShapeTabs"/>: add nodes to
    /// <see cref="FiefdomWindowContext.Body"/>, sized to <see cref="FiefdomWindowContext.BodyWidth"/> by
    /// <see cref="FiefdomWindowContext.BodyHeight"/> (see <see cref="FiefdomWindowParts"/>). Null: Fiefdom's own content for one of Fiefdom's tab
    /// ids, else an empty body. A builder that throws switches off the hook that set it.
    /// </summary>
    public Action<FiefdomWindowContext>? Build { get; set; }

    /// <summary>
    /// The hook that set <see cref="Build"/> in the frame numbered <see cref="ClaimedFrame"/>, and the builder it set, so a throwing builder
    /// switches off the right hook.
    /// </summary>
    internal string? BuildOwner;
    internal Action<FiefdomWindowContext>? OwnedBuild;
    internal int ClaimedFrame;
}

/// <summary>
/// What the window hooks get each frame the window is open: the frame, the town the window shows, the tab body and its size, and the chosen tab.
/// </summary>
public sealed class FiefdomWindowContext
{
    /// <summary>
    /// The context for one frame of the window on <paramref name="town"/>, its body <paramref name="body"/> of <paramref name="bodyWidth"/> by
    /// <paramref name="bodyHeight"/> layout pixels, with <paramref name="selectedTab"/> chosen.
    /// </summary>
    internal FiefdomWindowContext(UiFrameContext frame, TownView town, UiNode body, float bodyWidth, float bodyHeight, string selectedTab)
    {
        Frame = frame;
        Town = town;
        Body = body;
        BodyWidth = bodyWidth;
        BodyHeight = bodyHeight;
        SelectedTab = selectedTab;
    }

    /// <summary>
    /// The game's interface frame the window is built in (its screen size, its bound texts, text measuring).
    /// </summary>
    public UiFrameContext Frame { get; }

    /// <summary>
    /// Everything the window shows about the town, from <see cref="FiefdomSystem.View"/>.
    /// </summary>
    public TownView Town { get; }

    /// <summary>
    /// The town's lasting key, the one <see cref="FiefdomApi.GetTowns"/>, the decision and crime hooks and the town events use.
    /// </summary>
    public string TownKey => Town.Key;

    /// <summary>
    /// The town's number (the outpost's town number in the game).
    /// </summary>
    public int TownNumber => Town.Number;

    /// <summary>
    /// The town's name.
    /// </summary>
    public string TownName => Town.Name;

    /// <summary>
    /// The tab body (Fiefdom id <c>win-body</c>): empty during <see cref="IFiefdomWindowHook.ShapeTabs"/>, filled by the chosen tab after it, and
    /// in the window during <see cref="IFiefdomWindowHook.ShapeWindow"/>. Its children are placed by their own placements; it takes no clicks
    /// itself, its children do.
    /// </summary>
    public UiNode Body { get; }

    /// <summary>
    /// The body's width in layout pixels (pixels of a 1080-line screen at 100% interface scale); pass layout pixels to
    /// <see cref="FiefdomWindowParts.Place"/>, which scales them.
    /// </summary>
    public float BodyWidth { get; }

    /// <summary>
    /// The body's height in layout pixels.
    /// </summary>
    public float BodyHeight { get; }

    /// <summary>
    /// The chosen tab's id. During <see cref="IFiefdomWindowHook.ShapeTabs"/> it is the id the window remembers, which may not be in the list; after
    /// it, the id of the tab shown, or empty when the list is empty.
    /// </summary>
    public string SelectedTab { get; internal set; }

    /// <summary>
    /// The scale the window is drawn at (<see cref="FiefdomWindowParts.Scale"/>).
    /// </summary>
    public float Scale => FiefdomWindowParts.Scale;

    /// <summary>
    /// Fiefdom's style keys (<see cref="FiefdomWindow.Styles"/>).
    /// </summary>
    public FiefdomStyles Styles => FiefdomWindow.Styles;
}

/// <summary>
/// What <see cref="IFiefdomWindowHook.ShapeBuildingButtons"/> gets: the game's context for the panel and the Fiefdom town the building stands in.
/// </summary>
public sealed class FiefdomBuildingContext
{
    /// <summary>
    /// The context for the panel <paramref name="panel"/> of a building in <paramref name="town"/> (null: in none).
    /// </summary>
    internal FiefdomBuildingContext(UiBuildingContext panel, TownView? town)
    {
        Panel = panel;
        Town = town;
    }

    /// <summary>
    /// The game's context for the panel: the selected building or piece, the snapshot on screen, the tick, and the command queue a press changes
    /// the world through.
    /// </summary>
    public UiBuildingContext Panel { get; }

    /// <summary>
    /// The Fiefdom town the building stands in when it is the player's and in one; null otherwise.
    /// </summary>
    public TownView? Town { get; }
}

/// <summary>
/// The style keys Fiefdom registers for its window, by name, for other mods' nodes in the window to look like Fiefdom's. Style keys are global
/// in the game, so any mod's node may use them. Each is empty (the game's plain style) until Fiefdom has registered its interface.
/// </summary>
public sealed class FiefdomStyles
{
    /// <summary>The window panel: the game's floating panel skin on a dark fill.</summary>
    public string Panel { get; internal init; } = "";

    /// <summary>A card: a darker box that groups a part of a tab.</summary>
    public string Card { get; internal init; } = "";

    /// <summary>The header strip along the window's top.</summary>
    public string HeaderBar { get; internal init; } = "";

    /// <summary>A small boxed figure in the header (centred, small text).</summary>
    public string Pill { get; internal init; } = "";

    /// <summary>A group heading inside a list (gold-brown small text on a raised fill).</summary>
    public string GroupHead { get; internal init; } = "";

    /// <summary>A highlighted notice bar (a waiting group).</summary>
    public string NoticeBar { get; internal init; } = "";

    /// <summary>An even row of a list.</summary>
    public string RowEven { get; internal init; } = "";

    /// <summary>An odd row of a list.</summary>
    public string RowOdd { get; internal init; } = "";

    /// <summary>The chosen row of a list (gold text).</summary>
    public string RowSelected { get; internal init; } = "";

    /// <summary>A whole row that is a button (clear until hovered, text on the left).</summary>
    public string RowButton { get; internal init; } = "";

    /// <summary>The chosen whole-row button (gold text).</summary>
    public string RowButtonSelected { get; internal init; } = "";

    /// <summary>A centred title (dialogs).</summary>
    public string Title { get; internal init; } = "";

    /// <summary>The window's own title, on the left of the header (slightly larger, bright text).</summary>
    public string TitleLeft { get; internal init; } = "";

    /// <summary>A card's heading (small muted capitals by convention).</summary>
    public string CardTitle { get; internal init; } = "";

    /// <summary>Ordinary text.</summary>
    public string Text { get; internal init; } = "";

    /// <summary>Ordinary text set against the right edge.</summary>
    public string RightText { get; internal init; } = "";

    /// <summary>Gold text that stands out.</summary>
    public string LitText { get; internal init; } = "";

    /// <summary>Centred text (a figure between two buttons).</summary>
    public string CenterText { get; internal init; } = "";

    /// <summary>A dimmer, smaller note.</summary>
    public string Note { get; internal init; } = "";

    /// <summary>A large button in the game's painted font (the tab buttons, dialog buttons).</summary>
    public string Button { get; internal init; } = "";

    /// <summary>A large button that is on or chosen (gold text).</summary>
    public string Chosen { get; internal init; } = "";

    /// <summary>A small button, the usual one inside a tab.</summary>
    public string Small { get; internal init; } = "";

    /// <summary>A small button that is on or chosen (gold text).</summary>
    public string SmallChosen { get; internal init; } = "";

    /// <summary>A small button for something that cannot be undone (red text).</summary>
    public string Danger { get; internal init; } = "";

    /// <summary>A one-line text box.</summary>
    public string Input { get; internal init; } = "";

    /// <summary>An invisible full-screen backdrop.</summary>
    public string Backdrop { get; internal init; } = "";

    /// <summary>A thin gold accent stripe.</summary>
    public string GoldAccent { get; internal init; } = "";
}

/// <summary>
/// The way into Fiefdom's town window and building panel buttons for other code mods: registering hooks, Fiefdom's tab ids and style keys, and
/// helpers for working on the window's node tree. With no hook registered, Fiefdom draws exactly as it does on its own. A mod's buttons in the
/// window carry the mod's own action key (from its own <c>RegisterAction</c>), and a press goes straight to that action: the game looks actions
/// up by key, whichever mod's tree the node sits in. Texts in the window and on the building buttons are looked up in Fiefdom's translations,
/// not the adding mod's, so pass text already in the player's language. A scroll view's position is kept by its node id, so give your nodes ids
/// keyed with your own registration (<c>registration.Key</c>).
/// </summary>
public static class FiefdomWindow
{
    /// <summary>
    /// Fiefdom's tab ids, in the order Fiefdom shows them.
    /// </summary>
    public const string OverviewTab = "overview", WorkTab = "work", ResidentsTab = "residents", SettlersTab = "settlers", PoliciesTab = "policies";

    static readonly object s_gate = new();

    /// <summary>
    /// The registered hooks in ordinal order of their ids; replaced whole on every change, so the interface's thread reads it without a lock.
    /// </summary>
    static volatile (string Id, IFiefdomWindowHook Hook)[] s_hooks = [];

    /// <summary>
    /// Fiefdom's style keys, set when Fiefdom registers its interface.
    /// </summary>
    public static FiefdomStyles Styles { get; internal set; } = new();

    /// <summary>
    /// Registers <paramref name="hook"/> under <paramref name="hookId"/> (your mod's id, or one starting with it), replacing any hook already under
    /// that id. Hooks are called in ordinal order of their ids, each seeing what the ones before it did. Call it at any time, from any thread; it
    /// takes effect from the next frame. A hook switched off for throwing comes back only when registered again.
    /// </summary>
    public static void RegisterHook(string hookId, IFiefdomWindowHook hook)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hookId);
        ArgumentNullException.ThrowIfNull(hook);
        lock (s_gate)
        {
            (string Id, IFiefdomWindowHook Hook)[] hooks =
                [.. s_hooks.Where(h => !string.Equals(h.Id, hookId, StringComparison.Ordinal)), (hookId, hook)];
            Array.Sort(hooks, static (a, b) => string.CompareOrdinal(a.Id, b.Id));
            s_hooks = hooks;
        }
    }

    /// <summary>
    /// Removes the hook under <paramref name="hookId"/>; false when there is none.
    /// </summary>
    public static bool UnregisterHook(string hookId)
    {
        if (string.IsNullOrWhiteSpace(hookId)) return false;
        lock (s_gate)
        {
            var hooks = s_hooks;
            var kept = hooks.Where(h => !string.Equals(h.Id, hookId, StringComparison.Ordinal)).ToArray();
            if (kept.Length == hooks.Length) return false;
            s_hooks = kept;
            return true;
        }
    }

    /// <summary>
    /// Chooses the window's tab with id <paramref name="tabId"/>, as a click on its button does (one of Fiefdom's ids or a hook's). Call it on the
    /// interface's thread, for example from your own action. A tab id not in the list when the window is next drawn chooses the first tab.
    /// </summary>
    public static void SelectTab(string tabId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        FiefdomUi.SelectTab(tabId);
    }

    /// <summary>
    /// The full node id Fiefdom gives the node it calls <paramref name="fiefdomNodeId"/> (for example <c>tab-1</c> or <c>win-body</c>).
    /// </summary>
    public static string NodeKey(string fiefdomNodeId) => $"{FiefdomSystem.ModId}:{fiefdomNodeId}";

    /// <summary>
    /// The first node under <paramref name="root"/> (itself included, depth first) that Fiefdom calls <paramref name="fiefdomNodeId"/>; null when
    /// there is none.
    /// </summary>
    public static UiNode? Find(UiNode root, string fiefdomNodeId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(fiefdomNodeId);
        return FindKey(root, NodeKey(fiefdomNodeId));
    }

    /// <summary>
    /// The node under <paramref name="root"/> whose children hold the node Fiefdom calls <paramref name="fiefdomNodeId"/>; null when there is
    /// none, or when that node is <paramref name="root"/> itself.
    /// </summary>
    public static UiNode? FindParent(UiNode root, string fiefdomNodeId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(fiefdomNodeId);
        return FindParentOf(root, NodeKey(fiefdomNodeId));
    }

    /// <summary>
    /// Takes the node Fiefdom calls <paramref name="fiefdomNodeId"/> out of the tree under <paramref name="root"/>, with its children; false when
    /// it is not there.
    /// </summary>
    public static bool Remove(UiNode root, string fiefdomNodeId)
    {
        if (Locate(root, fiefdomNodeId) is not var (parent, at)) return false;
        parent.Children.RemoveAt(at);
        return true;
    }

    /// <summary>
    /// Puts <paramref name="replacement"/> where the node Fiefdom calls <paramref name="fiefdomNodeId"/> sits under <paramref name="root"/>; false
    /// when it is not there.
    /// </summary>
    public static bool Replace(UiNode root, string fiefdomNodeId, UiNode replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (Locate(root, fiefdomNodeId) is not var (parent, at)) return false;
        parent.Children[at] = replacement;
        return true;
    }

    /// <summary>
    /// Hides the node Fiefdom calls <paramref name="fiefdomNodeId"/> under <paramref name="root"/> and its children (it stays in the tree, so
    /// <see cref="Find"/> still finds it); false when it is not there.
    /// </summary>
    public static bool Hide(UiNode root, string fiefdomNodeId)
    {
        if (Locate(root, fiefdomNodeId) is not var (parent, at)) return false;
        parent.Children[at] = Copy(parent.Children[at], visible: false);
        return true;
    }

    /// <summary>
    /// Where the node Fiefdom calls <paramref name="fiefdomNodeId"/> sits under <paramref name="root"/>: its parent and its place among the
    /// parent's children (the same node <see cref="Find"/> finds); null when it is not there or is the root.
    /// </summary>
    static (UiNode Parent, int At)? Locate(UiNode root, string fiefdomNodeId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(fiefdomNodeId);
        string key = NodeKey(fiefdomNodeId);
        return FindParentOf(root, key) is { } parent ? (parent, parent.Children.FindIndex(c => c.Id == key)) : null;
    }

    /// <summary>
    /// A copy of <paramref name="node"/> with every setting the same except those given, holding the same child nodes. A node's settings cannot
    /// change once it is made, so this is how to edit one: copy it with the changes and put the copy in its place (<see cref="Replace"/>).
    /// </summary>
    public static UiNode Copy(UiNode node, string? id = null, UiPlacement? placement = null, string? style = null, string? text = null,
        string? action = null, string? argument = null, bool? enabled = null, bool? visible = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        var copy = new UiNode(id ?? node.Id, node.Kind)
        {
            Placement = placement ?? node.Placement,
            Style = style ?? node.Style,
            Text = text ?? node.Text,
            Action = action ?? node.Action,
            Argument = argument ?? node.Argument,
            Enabled = enabled ?? node.Enabled,
            Visible = visible ?? node.Visible,
        };
        foreach (var property in s_copied) property.SetValue(copy, property.GetValue(node));
        copy.Children.AddRange(node.Children);
        return copy;
    }

    /// <summary>
    /// The node settings <see cref="Copy"/> carries over as they are: every settable one but those it takes as arguments, read from the game's
    /// own node type so settings a newer game adds are copied too.
    /// </summary>
    static readonly PropertyInfo[] s_copied = typeof(UiNode).GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.SetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0
            && p.Name is not (nameof(UiNode.Placement) or nameof(UiNode.Style) or nameof(UiNode.Text) or nameof(UiNode.Action)
                or nameof(UiNode.Argument) or nameof(UiNode.Enabled) or nameof(UiNode.Visible)))
        .ToArray();

    /// <summary>
    /// The first node under <paramref name="node"/> (itself included) with id <paramref name="key"/>.
    /// </summary>
    static UiNode? FindKey(UiNode node, string key)
    {
        if (node.Id == key) return node;
        foreach (var child in node.Children)
            if (FindKey(child, key) is { } found) return found;
        return null;
    }

    /// <summary>
    /// The parent of the first node below <paramref name="node"/> with id <paramref name="key"/>, searched in the same order as
    /// <see cref="FindKey"/>.
    /// </summary>
    static UiNode? FindParentOf(UiNode node, string key)
    {
        foreach (var child in node.Children)
        {
            if (child.Id == key) return node;
            if (FindParentOf(child, key) is { } found) return found;
        }
        return null;
    }

    #region Calling the hooks (Fiefdom's own)

    /// <summary>
    /// Whether any hook is registered: the window and the building buttons take Fiefdom's own path when none is.
    /// </summary>
    internal static bool HasHooks => s_hooks.Length > 0;

    /// <summary>
    /// The registered hooks now, in calling order.
    /// </summary>
    internal static (string Id, IFiefdomWindowHook Hook)[] Hooks => s_hooks;

    /// <summary>
    /// Switches off hook <paramref name="hook"/> under <paramref name="id"/> (if it is still the one registered there) because its
    /// <paramref name="where"/> threw <paramref name="error"/> or broke the rules, and writes one line to the game's log.
    /// </summary>
    internal static void SwitchOff(string id, IFiefdomWindowHook hook, string where, Exception error)
    {
        lock (s_gate)
        {
            var hooks = s_hooks;
            int at = Array.FindIndex(hooks, h => string.Equals(h.Id, id, StringComparison.Ordinal) && ReferenceEquals(h.Hook, hook));
            if (at < 0) return;
            s_hooks = [.. hooks[..at], .. hooks[(at + 1)..]];
        }
        FiefdomSystem.Log($"window hook {id} switched off for the rest of the session: its {where} failed: {error}");
    }

    /// <summary>
    /// Counts the window frames built with hooks, so a tab a hook keeps from one frame to the next is claimed afresh each frame.
    /// </summary>
    static int s_frame;

    /// <summary>
    /// A new number for a window frame built with hooks (never 0, which a new tab holds).
    /// </summary>
    internal static int NextFrame() => s_frame = s_frame == int.MaxValue ? 1 : s_frame + 1;

    /// <summary>
    /// Notes hook <paramref name="id"/>, just called in frame <paramref name="frame"/>, as the owner of every tab builder in
    /// <paramref name="tabs"/> that no earlier hook of the frame left as it is.
    /// </summary>
    internal static void ClaimBuilders(IList<FiefdomWindowTab> tabs, string id, int frame)
    {
        foreach (var tab in tabs)
        {
            if (tab.Build is null || tab.ClaimedFrame == frame && ReferenceEquals(tab.Build, tab.OwnedBuild)) continue;
            tab.ClaimedFrame = frame;
            tab.OwnedBuild = tab.Build;
            tab.BuildOwner = id;
        }
    }

    /// <summary>
    /// Fiefdom's building buttons <paramref name="own"/> for the panel <paramref name="panel"/>, as the hooks shape them. A hook that throws or
    /// leaves a button without a caption or a press is switched off and its changes undone, so the game never drops Fiefdom's buttons for it.
    /// </summary>
    internal static IEnumerable<UiBuildingAction> ShapeBuildingButtons(UiBuildingContext panel, IEnumerable<UiBuildingAction> own)
    {
        var view = FiefdomSystem.View;
        var building = panel.Building;
        TownView? town = building.Owned && building.SiteId is { } site && view.SiteTown.TryGetValue(site, out int number)
            ? view.Details.GetValueOrDefault(number)
            : null;
        var context = new FiefdomBuildingContext(panel, town);
        var buttons = new List<UiBuildingAction>(own);
        foreach (var (id, hook) in Hooks)
        {
            var before = buttons.ToArray();
            try
            {
                hook.ShapeBuildingButtons(context, buttons);
                if (buttons.Exists(b => b is null || string.IsNullOrWhiteSpace(b.Caption) || b.Press is null))
                    throw new InvalidOperationException("A building panel button needs a caption and a press.");
            }
            catch (Exception e)
            {
                SwitchOff(id, hook, nameof(IFiefdomWindowHook.ShapeBuildingButtons), e);
                buttons.Clear();
                buttons.AddRange(before);
            }
        }
        return buttons;
    }

    #endregion
}

/// <summary>
/// Pieces drawn the way Fiefdom draws its own, for a hook's tab content or its additions to the window. Sizes are in layout pixels (pixels of a
/// 1080-line screen at 100% interface scale) placed with <see cref="Place"/>, which scales them as Fiefdom scales its own. Every id is the full
/// node id, made with your own registration's <c>Key</c>. Every button carries your own action key and argument, so a press runs your own action.
/// Texts are shown as given: MyGUI colour tags such as <c>#FFD973</c> work, and a plain # must be written <c>##</c>.
/// </summary>
public static class FiefdomWindowParts
{
    /// <summary>
    /// The scale the window is drawn at: the game's interface scale, never below 1.
    /// </summary>
    public static float Scale => FiefdomUi.G;

    /// <summary>
    /// <paramref name="layoutPixels"/> at the drawn scale, for a node's padding, gap or scroll step.
    /// </summary>
    public static float Px(float layoutPixels) => FiefdomUi.Px(layoutPixels);

    /// <summary>
    /// A placement given in layout pixels (the same arguments as <see cref="UiPlacement"/>'s), at the drawn scale; a fraction of the parent stays a
    /// fraction.
    /// </summary>
    public static UiPlacement Place(UiLength width, UiLength height, UiLength left = default, UiLength top = default, UiLength? right = null,
        UiLength? bottom = null) => FiefdomUi.P(width, height, left, top, right, bottom);

    /// <summary>
    /// A line of text in Fiefdom's ordinary text, or with <paramref name="note"/> its dimmer note.
    /// </summary>
    public static UiNode Label(string id, UiPlacement placement, string text, bool note = false) =>
        new(id, UiNodeKind.Label) { Placement = placement, Style = note ? FiefdomWindow.Styles.Note : FiefdomWindow.Styles.Text, Text = text };

    /// <summary>
    /// A button that runs <paramref name="action"/> with <paramref name="argument"/>: small, as inside Fiefdom's tabs, or with
    /// <paramref name="large"/> large, as Fiefdom's tab buttons; with <paramref name="lit"/> its text is gold, as Fiefdom shows a choice that is on.
    /// </summary>
    public static UiNode Button(string id, UiPlacement placement, string caption, string action, string argument, bool lit = false,
        bool large = false)
    {
        var styles = FiefdomWindow.Styles;
        return new(id, UiNodeKind.Button)
        {
            Placement = placement,
            Style = large ? lit ? styles.Chosen : styles.Button : lit ? styles.SmallChosen : styles.Small,
            Text = caption,
            Action = action,
            Argument = argument,
        };
    }

    /// <summary>
    /// An on/off button as Fiefdom draws its own: <paramref name="onCaption"/> in gold while <paramref name="on"/>, else
    /// <paramref name="offCaption"/>. A press runs <paramref name="action"/> with <paramref name="argument"/>; the action switches the setting, and
    /// the next frame shows it.
    /// </summary>
    public static UiNode Toggle(string id, UiPlacement placement, bool on, string action, string argument, string onCaption = "On",
        string offCaption = "Off") =>
        Button(id, placement, on ? onCaption : offCaption, action, argument, lit: on);

    /// <summary>
    /// A row of small buttons sharing <paramref name="placement"/>'s width, one for each of <paramref name="options"/>, the one at
    /// <paramref name="chosen"/> in gold. Button i has id <paramref name="id"/><c>-</c>i and runs <paramref name="action"/> with
    /// <paramref name="argumentPrefix"/> followed by i.
    /// </summary>
    public static UiNode Choice(string id, UiPlacement placement, IReadOnlyList<string> options, int chosen, string action, string argumentPrefix)
    {
        ArgumentNullException.ThrowIfNull(options);
        var row = new UiNode(id) { Placement = placement, Pickable = false };
        if (options.Count == 0) return row;

        float share = 1f / options.Count;
        for (int i = 0; i < options.Count; i++)
        {
            string at = i.ToString(CultureInfo.InvariantCulture);
            row.Children.Add(Button($"{id}-{at}",
                Place(new UiLength(i == options.Count - 1 ? 0f : -4f, share), UiLength.Fill, new UiLength(0f, i * share), 0f),
                options[i], action, argumentPrefix + at, lit: i == chosen));
        }
        return row;
    }

    /// <summary>
    /// A card as Fiefdom groups a part of a tab: a darker box with <paramref name="title"/> at its top left (id <paramref name="id"/><c>-t</c>) and,
    /// when given, <paramref name="rightNote"/> at its top right (<paramref name="id"/><c>-r</c>). Its content starts 28 layout pixels down.
    /// </summary>
    public static UiNode Card(string id, UiPlacement placement, string title, string rightNote = "")
    {
        var styles = FiefdomWindow.Styles;
        var card = new UiNode(id) { Placement = placement, Style = styles.Card };
        card.Children.Add(new UiNode(id + "-t", UiNodeKind.Label)
        {
            Placement = Place(new UiLength(-196f, 1f), 22f, 8f, 4f), Style = styles.CardTitle, Text = title,
        });
        if (rightNote.Length > 0)
        {
            card.Children.Add(new UiNode(id + "-r", UiNodeKind.Label)
            {
                Placement = Place(185f, 22f, right: 8f, top: 4f), Style = styles.RightText, Text = rightNote,
            });
        }
        return card;
    }

    /// <summary>
    /// A setting row as Fiefdom draws its own: striped by <paramref name="index"/> (even and odd rows alternate), <paramref name="label"/> on the
    /// left (id <paramref name="id"/><c>-lbl</c>), and the right 148 layout pixels left free for a control, such as a <see cref="Toggle"/> placed
    /// with <c>Place(78, 22, right: 4, top: 3)</c>. Placed in a column it takes the full width at 28 layout pixels high.
    /// </summary>
    public static UiNode Row(string id, int index, string label, UiPlacement? placement = null)
    {
        var styles = FiefdomWindow.Styles;
        var row = new UiNode(id) { Placement = placement ?? Place(UiLength.Fill, 28f), Style = index % 2 == 0 ? styles.RowEven : styles.RowOdd };
        row.Children.Add(new UiNode(id + "-lbl", UiNodeKind.Label)
        {
            Placement = Place(new UiLength(-148f, 1f), 24f, 8f, 2f), Style = styles.Text, Text = label,
        });
        return row;
    }
}
