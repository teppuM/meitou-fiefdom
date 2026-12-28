using Meitou.Localisation;
using Meitou.Simulation;
using Meitou.Simulation.Production;

namespace Fiefdom;

/// <summary>
/// How a job title appears in dialogue, speech bubbles, and spoken name tokens (<see cref="ShownPlace.Dialogue"/>).
/// </summary>
public enum JobTitleDialogueMode : byte
{
    /// <summary>Show the full formatted title (or full replacement) in dialogue.</summary>
    Full = 0,

    /// <summary>Show only the first part (prefix + name, dropping any suffix) in dialogue.</summary>
    PrefixOnly = 1,

    /// <summary>Exclude the job title from dialogue, showing only the character's regular name.</summary>
    None = 2,
}

/// <summary>
/// Non-dialogue places where a job title appears. Dialogue is controlled separately by <see cref="JobTitleDialogueMode"/>.
/// </summary>
[Flags]
public enum JobTitlePlaces : byte
{
    None = 0,
    Label = 1 << 0,
    Squad = 1 << 1,
    Panel = 1 << 2,
    Window = 1 << 3,
    Tooltip = 1 << 4,
    Menu = 1 << 5,
    Notice = 1 << 6,
    All = Label | Squad | Panel | Window | Tooltip | Menu | Notice,
}

/// <summary>
/// A display-only title for a job kind: prefix/suffix around the character's name or a full replacement template (with optional <c>{$n}</c>
/// placeholder for the character's regular name), plus separate dialogue behavior and non-dialogue display place flags.
/// </summary>
public readonly record struct JobTitle(
    string Before,
    string After,
    string Replace,
    JobTitleDialogueMode Dialogue,
    JobTitlePlaces Places)
{
    /// <summary>Maximum length of <see cref="Before"/> and <see cref="After"/>.</summary>
    public const int MaxPartLength = 24;

    /// <summary>Maximum length of <see cref="Replace"/>.</summary>
    public const int MaxReplaceLength = 48;

    /// <summary>Case-insensitive placeholder in <see cref="Replace"/> substituted with the character's regular name.</summary>
    public const string NameToken = "{$n}";

    /// <summary>Backwards-compatible constructor for prefix + suffix shown everywhere.</summary>
    public JobTitle(string before, string after)
        : this(before, after, "", JobTitleDialogueMode.Full, JobTitlePlaces.All) { }

    /// <summary>No title.</summary>
    public static readonly JobTitle Empty = new("", "", "", JobTitleDialogueMode.Full, JobTitlePlaces.All);

    /// <summary>Whether prefix, suffix, and replacement are all empty.</summary>
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Before)
        && string.IsNullOrWhiteSpace(After)
        && string.IsNullOrWhiteSpace(Replace);

    /// <summary>Whether a replacement template or full re-title is configured.</summary>
    public bool HasReplace => !string.IsNullOrWhiteSpace(Replace);

    /// <summary>
    /// Formats <paramref name="name"/> for normal display: uses <see cref="Replace"/> when non-empty (substituting <c>{$n}</c> with
    /// <paramref name="name"/>, or fully replacing <paramref name="name"/> when <c>{$n}</c> is absent), else combines <see cref="Before"/> and
    /// <see cref="After"/> with smart spacing and duplicate-word suppression.
    /// </summary>
    public string Format(string name)
    {
        string replace = (Replace ?? "").Trim();
        if (replace.Length > 0)
            return replace.Replace(NameToken, name, StringComparison.OrdinalIgnoreCase);

        // A title is shown in the player's language when the catalogue has it (the default job titles); a title the player typed stays as typed.
        string before = FiefdomText.T((Before ?? "").Trim());
        string after = FiefdomText.T((After ?? "").Trim());
        if (before.Length == 0 && after.Length == 0) return name;

        string result = ApplyPrefix(name, before);
        if (after.Length > 0 && !AlreadyEndsWithTitle(result, after))
        {
            char first = after[0];
            result = first is ',' or '.' or ':' or ';' or '\'' or '-' ? $"{result}{after}" : $"{result} {after}";
        }
        return result;
    }

    /// <summary>
    /// Formats <paramref name="name"/> for dialogue (<see cref="ShownPlace.Dialogue"/>) according to <see cref="Dialogue"/>:
    /// full title, prefix/first part only (dropping any suffix), or the regular name alone.
    /// </summary>
    public string FormatDialogue(string name)
    {
        if (IsEmpty || Dialogue == JobTitleDialogueMode.None) return name;
        if (Dialogue == JobTitleDialogueMode.Full) return Format(name);

        // PrefixOnly: drop any suffix while preserving the leading title + name.
        string replace = (Replace ?? "").Trim();
        if (replace.Length > 0)
        {
            int idx = replace.IndexOf(NameToken, StringComparison.OrdinalIgnoreCase);
            return idx >= 0
                ? replace[..(idx + NameToken.Length)].Replace(NameToken, name, StringComparison.OrdinalIgnoreCase).Trim()
                : replace;
        }
        return ApplyPrefix(name, FiefdomText.T((Before ?? "").Trim()));
    }

    /// <summary>
    /// Whether this title applies to non-dialogue display place <paramref name="place"/>.
    /// </summary>
    public bool AppliesToNonDialogue(ShownPlace place) => place switch
    {
        ShownPlace.Label => (Places & JobTitlePlaces.Label) != 0,
        ShownPlace.Squad => (Places & JobTitlePlaces.Squad) != 0,
        ShownPlace.Panel => (Places & JobTitlePlaces.Panel) != 0,
        ShownPlace.Window => (Places & JobTitlePlaces.Window) != 0,
        ShownPlace.Tooltip => (Places & JobTitlePlaces.Tooltip) != 0,
        ShownPlace.Menu => (Places & JobTitlePlaces.Menu) != 0,
        ShownPlace.Notice => (Places & JobTitlePlaces.Notice) != 0,
        ShownPlace.Unknown => Places == JobTitlePlaces.All,
        _ => false,
    };

    /// <summary>
    /// Formats <paramref name="name"/> for <paramref name="place"/>, returning null when the title is empty, excluded at that place,
    /// or leaves <paramref name="name"/> unchanged.
    /// </summary>
    public string? FormatAt(string name, ShownPlace place)
    {
        if (IsEmpty) return null;
        if (place == ShownPlace.Dialogue)
        {
            if (Dialogue == JobTitleDialogueMode.None) return null;
            string spoken = FormatDialogue(name);
            return string.Equals(spoken, name, StringComparison.Ordinal) ? null : spoken;
        }
        if (!AppliesToNonDialogue(place)) return null;
        string shown = Format(name);
        return string.Equals(shown, name, StringComparison.Ordinal) ? null : shown;
    }

    static string ApplyPrefix(string name, string before)
    {
        if (before.Length == 0 || AlreadyStartsWithTitle(name, before)) return name;
        char last = before[^1];
        return last is '-' or '\'' ? $"{before}{name}" : $"{before} {name}";
    }

    static bool IsBoundaryChar(char c) => char.IsWhiteSpace(c) || c is '-' or '\'' or ',' or '.' or ':' or ';';

    static bool AlreadyStartsWithTitle(string name, string prefix)
    {
        var span = name.AsSpan().TrimStart();
        var token = prefix.AsSpan();
        if (span.Length < token.Length || !span.StartsWith(token, StringComparison.OrdinalIgnoreCase)) return false;
        return span.Length == token.Length || IsBoundaryChar(span[token.Length]);
    }

    static bool AlreadyEndsWithTitle(string name, string suffix)
    {
        var span = name.AsSpan().TrimEnd();
        var token = suffix.AsSpan();
        if (span.Length < token.Length || !span.EndsWith(token, StringComparison.OrdinalIgnoreCase)) return false;
        return span.Length == token.Length || IsBoundaryChar(span[span.Length - token.Length - 1]);
    }

    /// <summary>
    /// Normalizes prefix/suffix input: strips line breaks, trims outer whitespace, and caps length to <see cref="MaxPartLength"/> characters.
    /// </summary>
    public static string Clean(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = raw.Replace("\r", "").Replace("\n", "").Trim();
        return s.Length <= MaxPartLength ? s : s[..MaxPartLength];
    }

    /// <summary>
    /// Normalizes full replacement input: strips line breaks, trims outer whitespace, and caps length to <see cref="MaxReplaceLength"/> characters.
    /// </summary>
    public static string CleanReplace(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = raw.Replace("\r", "").Replace("\n", "").Trim();
        return s.Length <= MaxReplaceLength ? s : s[..MaxReplaceLength];
    }

    /// <summary>Clamps <paramref name="mode"/> to a valid <see cref="JobTitleDialogueMode"/>.</summary>
    public static JobTitleDialogueMode CleanDialogue(JobTitleDialogueMode mode) =>
        mode <= JobTitleDialogueMode.None ? mode : JobTitleDialogueMode.Full;

    /// <summary>Masks <paramref name="places"/> to valid <see cref="JobTitlePlaces"/> flags.</summary>
    public static JobTitlePlaces CleanPlaces(JobTitlePlaces places) => places & JobTitlePlaces.All;

    /// <summary>The seven non-dialogue display places for the optional places picker.</summary>
    public static readonly (JobTitlePlaces Flag, string Label, string Description)[] AllPlaces =
    [
        (JobTitlePlaces.Label, "Overhead label", "Name floating above the character in the world"),
        (JobTitlePlaces.Squad, "Squad lists", "Squad bar portraits and squad lists"),
        (JobTitlePlaces.Panel, "Character panels", "Status panel, inventory, stats, and jobs"),
        (JobTitlePlaces.Window, "Other windows", "Trade, crafting, faction, and other windows"),
        (JobTitlePlaces.Tooltip, "Tooltips", "Item owner and crafter tooltips"),
        (JobTitlePlaces.Menu, "Right-click menu", "Right-click context menu title"),
        (JobTitlePlaces.Notice, "Notices & log", "Notices, world floaters, and the event log"),
    ];
}

/// <summary>
/// Sets or clears the display title for a job kind (shared across all Fiefdom settlements). Runs even while paused so the player sees names update
/// immediately as they type.
/// </summary>
public sealed record SetJobTitle(
    string TitleKey,
    string Before,
    string After,
    string Replace,
    JobTitleDialogueMode Dialogue,
    JobTitlePlaces Places) : SimCommand, IPausedCommand
{
    /// <summary>Backwards-compatible constructor for prefix + suffix shown everywhere.</summary>
    public SetJobTitle(string titleKey, string before, string after)
        : this(titleKey, before, after, "", JobTitleDialogueMode.Full, JobTitlePlaces.All) { }
}

public sealed partial class FiefdomSystem
{
    /// <summary>Well-known title keys shared across all Fiefdom towns.</summary>
    public const string CounterTitleKey = "counter";
    public const string RunnerTitleKey = "runner";
    public const string JailorTitleKey = "jailor";
    public const string TraderTitleKey = "trader";
    public const string CaravanGuardTitleKey = "caravan-guard";
    public const string GuardPatrolTitleKey = "guard:patrol";
    public const string GuardGateTitleKey = "guard:gate";
    public const string StewardTitleKey = "steward";
    public const string CaptainTitleKey = "captain";
    public const string FurnaceTitleKey = "furnace";

    /// <summary>Title key for a furniture work post (shared across all towns using the same building record and job offer).</summary>
    public static string RecordTitleKey(string record, int offer) => offer > 0 ? $"record:{record}:{offer}" : $"record:{record}";

    /// <summary>Title key for a custom job kind registered through <see cref="FiefdomApi.RegisterJobKind"/>.</summary>
    public static string CustomTitleKey(string kindId) => $"custom:{kindId}";

    /// <summary>Title key for a player-defined Custom Job on the Work tab.</summary>
    public static string CustomJobTitleKey(string jobId) => CustomJobLine + jobId;

    /// <summary>
    /// Configured display titles by title key, shared across all towns in this save.
    /// </summary>
    readonly SortedDictionary<string, JobTitle> _titles = new(StringComparer.Ordinal);

    /// <summary>
    /// Per-world active display titles per character lasting id for this <see cref="FiefdomSystem"/>'s published view.
    /// </summary>
    Dictionary<ulong, JobTitle> _charTitles = [];

    /// <summary>
    /// Active display titles per character lasting id for the local UI world, swapped atomically for thread-safe lookup by <see cref="FormatShownText"/>.
    /// </summary>
    static volatile Dictionary<ulong, JobTitle> s_charTitles = [];

    /// <summary>
    /// Callback from <see cref="Meitou.Game.Ui.UiRegistration.RefreshText"/> to clear the engine's shown-text cache when titles change.
    /// </summary>
    static Action? s_refreshText;

    /// <summary>
    /// Connects the UI's <c>RefreshText</c> delegate so title changes update names on screen immediately.
    /// </summary>
    internal static void BindTextRefresh(Action refresh) => s_refreshText = refresh;

    /// <summary>
    /// Replaces <see cref="s_charTitles"/> on a replica client from the replicated <see cref="FiefdomView.CharTitles"/> and refreshes shown text
    /// when the mapping changed.
    /// </summary>
    internal static void SyncReplicaTitles(IReadOnlyDictionary<ulong, JobTitle> titles)
    {
        var current = s_charTitles;
        if (current.Count == titles.Count)
        {
            bool same = true;
            foreach (var (k, v) in titles)
                if (!current.TryGetValue(k, out var existing) || existing != v) { same = false; break; }
            if (same) return;
        }
        s_charTitles = titles is Dictionary<ulong, JobTitle> d ? d : new Dictionary<ulong, JobTitle>(titles);
        s_refreshText?.Invoke();
    }

    /// <summary>
    /// Syncs <see cref="s_charRawNames"/> on a multiplayer replica client from the replicated <see cref="FiefdomView"/> so
    /// <see cref="FormatShownText"/> always has raw base names even on engine versions without <c>ShownTextContext.Original</c>.
    /// </summary>
    internal static void SyncReplicaRawNames(FiefdomView view)
    {
        var raw = new Dictionary<ulong, string>();
        foreach (var d in view.Details.Values)
        {
            for (int i = 0; i < d.People.Count; i++)
            {
                var p = d.People[i];
                if (p.LastingId != 0 && p.EffectiveRawName.Length > 0)
                    raw[p.LastingId] = p.EffectiveRawName;
            }
            for (int i = 0; i < d.Unposted.Count; i++)
            {
                var u = d.Unposted[i];
                if (u.LastingId != 0 && u.EffectiveRawName.Length > 0)
                    raw.TryAdd(u.LastingId, u.EffectiveRawName);
            }
            foreach (var line in d.Lines)
            {
                for (int hi = 0; hi < line.Holders.Count; hi++)
                {
                    var h = line.Holders[hi];
                    if (h.LastingId != 0 && h.EffectiveRawName.Length > 0)
                        raw.TryAdd(h.LastingId, h.EffectiveRawName);
                }
            }
        }
        s_charRawNames = raw;
    }

    static volatile Func<ulong, bool>? s_extSuppress;
    static volatile Func<ulong, bool>? s_extIgnoresJobTitle;
    static volatile Func<ulong, string, ShownPlace, string?>? s_extFormatAt;
    static volatile Func<long>? s_extRevision;
    static volatile Func<CharacterId, bool>? s_extOpenEditor;
    static int s_extCheckedAsmCount = -1;
    static bool s_extFound;
    long _lastExternalTitleRevision = -1;

    static void ResolveExternalTitleBridge()
    {
        if (Volatile.Read(ref s_extFound)) return;
        var asms = AppDomain.CurrentDomain.GetAssemblies();
        if (asms.Length == Volatile.Read(ref s_extCheckedAsmCount)) return;
        foreach (var asm in asms)
        {
            var t = asm.GetType("UnintrusiveCharacterTitles.TitlesMod");
            if (t is null) continue;
            var mSup = t.GetMethod("ShouldSuppressExternalTitle", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, [typeof(ulong)]);
            if (mSup is not null) s_extSuppress = mSup.CreateDelegate<Func<ulong, bool>>();
            var mOpen = t.GetMethod("OpenEditorForCharacterId", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, [typeof(CharacterId)]);
            if (mOpen is not null) s_extOpenEditor = mOpen.CreateDelegate<Func<CharacterId, bool>>();
            (s_extIgnoresJobTitle, s_extFormatAt, s_extRevision) = BuildExternalTitleAccessors(asm);
            Volatile.Write(ref s_extFound, true);
            break;
        }
        Volatile.Write(ref s_extCheckedAsmCount, asms.Length);
    }

    /// <summary>
    /// Compiles zero-allocation, thread-safe delegates (acquire semantics via <see cref="Volatile.Read{T}"/>) over
    /// <c>UnintrusiveCharacterTitles.TitlesSystem.View</c> so Fiefdom can:
    /// (1) yield ONLY when the player explicitly checked <c>IgnoresExternalTitles</c> for that character,
    /// (2) display UCT titles in Fiefdom's resident/worker lists whenever no active Fiefdom job title overrides them, and
    /// (3) detect when UCT titles changed so Fiefdom rebuilds its window view immediately.
    /// </summary>
    static (Func<ulong, bool>? Ignores, Func<ulong, string, ShownPlace, string?>? FormatAt, Func<long>? Revision)
        BuildExternalTitleAccessors(System.Reflection.Assembly asm)
    {
        try
        {
            var sysType = asm.GetType("UnintrusiveCharacterTitles.TitlesSystem");
            var ruleType = asm.GetType("UnintrusiveCharacterTitles.TitleRule");
            if (sysType is null || ruleType is null) return (null, null, null);

            var viewField = sysType.GetField("View", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (viewField is null) return (null, null, null);

            var rulesProp = viewField.FieldType.GetProperty("Rules", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var revProp = viewField.FieldType.GetProperty("Revision", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var ignoreProp = ruleType.GetProperty("IgnoresExternalTitles", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var formatAtMethod = ruleType.GetMethod("FormatAt", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                [typeof(string), typeof(ShownPlace)]);
            if (rulesProp is null || ignoreProp is null) return (null, null, null);

            var volatileRead = typeof(Volatile).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .FirstOrDefault(m => m.Name == nameof(Volatile.Read) && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                ?.MakeGenericMethod(viewField.FieldType);
            if (volatileRead is null) return (null, null, null);

            var dictInterface = typeof(IReadOnlyDictionary<,>).MakeGenericType(typeof(ulong), ruleType);
            var tryGet = dictInterface.GetMethod("TryGetValue", [typeof(ulong), ruleType.MakeByRefType()]);
            if (tryGet is null) return (null, null, null);

            // 1. IgnoresExternalTitles check
            Func<ulong, bool> ignoresDel;
            {
                var idParam = System.Linq.Expressions.Expression.Parameter(typeof(ulong), "lastingId");
                var viewVar = System.Linq.Expressions.Expression.Variable(viewField.FieldType, "view");
                var rulesVar = System.Linq.Expressions.Expression.Variable(rulesProp.PropertyType, "rules");
                var ruleVar = System.Linq.Expressions.Expression.Variable(ruleType, "rule");
                var retLabel = System.Linq.Expressions.Expression.Label(typeof(bool));

                var body = System.Linq.Expressions.Expression.Block(
                    [viewVar, rulesVar, ruleVar],
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Equal(idParam, System.Linq.Expressions.Expression.Constant(0UL)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(false))),
                    System.Linq.Expressions.Expression.Assign(viewVar, System.Linq.Expressions.Expression.Call(volatileRead, System.Linq.Expressions.Expression.Field(null, viewField))),
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Equal(viewVar, System.Linq.Expressions.Expression.Constant(null, viewField.FieldType)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(false))),
                    System.Linq.Expressions.Expression.Assign(rulesVar, System.Linq.Expressions.Expression.Property(viewVar, rulesProp)),
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Equal(rulesVar, System.Linq.Expressions.Expression.Constant(null, rulesProp.PropertyType)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(false))),
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Not(System.Linq.Expressions.Expression.Call(rulesVar, tryGet, idParam, ruleVar)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(false))),
                    System.Linq.Expressions.Expression.Return(retLabel,
                        System.Linq.Expressions.Expression.AndAlso(
                            System.Linq.Expressions.Expression.NotEqual(ruleVar, System.Linq.Expressions.Expression.Constant(null, ruleType)),
                            System.Linq.Expressions.Expression.Property(ruleVar, ignoreProp))),
                    System.Linq.Expressions.Expression.Label(retLabel, System.Linq.Expressions.Expression.Constant(false)));

                ignoresDel = System.Linq.Expressions.Expression.Lambda<Func<ulong, bool>>(body, idParam).Compile();
            }

            // 2. FormatAt delegate (used to display UCT titles in Fiefdom's window lists when no Fiefdom job title overrides them)
            Func<ulong, string, ShownPlace, string?>? formatAtDel = null;
            if (formatAtMethod is not null)
            {
                var idParam = System.Linq.Expressions.Expression.Parameter(typeof(ulong), "lastingId");
                var nameParam = System.Linq.Expressions.Expression.Parameter(typeof(string), "rawName");
                var placeParam = System.Linq.Expressions.Expression.Parameter(typeof(ShownPlace), "place");
                var viewVar = System.Linq.Expressions.Expression.Variable(viewField.FieldType, "view");
                var rulesVar = System.Linq.Expressions.Expression.Variable(rulesProp.PropertyType, "rules");
                var ruleVar = System.Linq.Expressions.Expression.Variable(ruleType, "rule");
                var retLabel = System.Linq.Expressions.Expression.Label(typeof(string));

                var body = System.Linq.Expressions.Expression.Block(
                    [viewVar, rulesVar, ruleVar],
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Equal(idParam, System.Linq.Expressions.Expression.Constant(0UL)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(null, typeof(string)))),
                    System.Linq.Expressions.Expression.Assign(viewVar, System.Linq.Expressions.Expression.Call(volatileRead, System.Linq.Expressions.Expression.Field(null, viewField))),
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Equal(viewVar, System.Linq.Expressions.Expression.Constant(null, viewField.FieldType)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(null, typeof(string)))),
                    System.Linq.Expressions.Expression.Assign(rulesVar, System.Linq.Expressions.Expression.Property(viewVar, rulesProp)),
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Equal(rulesVar, System.Linq.Expressions.Expression.Constant(null, rulesProp.PropertyType)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(null, typeof(string)))),
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Not(System.Linq.Expressions.Expression.Call(rulesVar, tryGet, idParam, ruleVar)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(null, typeof(string)))),
                    System.Linq.Expressions.Expression.IfThen(
                        System.Linq.Expressions.Expression.Equal(ruleVar, System.Linq.Expressions.Expression.Constant(null, ruleType)),
                        System.Linq.Expressions.Expression.Return(retLabel, System.Linq.Expressions.Expression.Constant(null, typeof(string)))),
                    System.Linq.Expressions.Expression.Return(retLabel,
                        System.Linq.Expressions.Expression.Call(ruleVar, formatAtMethod, nameParam, placeParam)),
                    System.Linq.Expressions.Expression.Label(retLabel, System.Linq.Expressions.Expression.Constant(null, typeof(string))));

                formatAtDel = System.Linq.Expressions.Expression.Lambda<Func<ulong, string, ShownPlace, string?>>(body, idParam, nameParam, placeParam).Compile();
            }

            // 3. Revision getter so Fiefdom republishes its window view the tick a UCT rule is edited
            Func<long>? revDel = null;
            if (revProp is not null && revProp.PropertyType == typeof(long))
            {
                var viewVar = System.Linq.Expressions.Expression.Variable(viewField.FieldType, "view");
                var body = System.Linq.Expressions.Expression.Block(
                    [viewVar],
                    System.Linq.Expressions.Expression.Assign(viewVar, System.Linq.Expressions.Expression.Call(volatileRead, System.Linq.Expressions.Expression.Field(null, viewField))),
                    System.Linq.Expressions.Expression.Condition(
                        System.Linq.Expressions.Expression.Equal(viewVar, System.Linq.Expressions.Expression.Constant(null, viewField.FieldType)),
                        System.Linq.Expressions.Expression.Constant(0L),
                        System.Linq.Expressions.Expression.Property(viewVar, revProp)));
                revDel = System.Linq.Expressions.Expression.Lambda<Func<long>>(body).Compile();
            }

            return (ignoresDel, formatAtDel, revDel);
        }
        catch
        {
            return (null, null, null);
        }
    }

    bool SyncExternalTitleRevision()
    {
        ResolveExternalTitleBridge();
        if (s_extRevision is not { } getRev) return false;
        long rev = getRev();
        if (rev == _lastExternalTitleRevision) return false;
        _lastExternalTitleRevision = rev;
        if (IsUiSystem) s_refreshText?.Invoke();
        return true;
    }

    /// <summary>
    /// Mod-to-mod entry point for Unintrusive Character Titles: returns true when Fiefdom currently assigns a non-empty job title applying to
    /// <paramref name="place"/> for <paramref name="lastingId"/>, so Fiefdom job titles cleanly overpower custom titles while the job holds.
    /// </summary>
    public static bool HasActiveJobTitleAt(ulong lastingId, ShownPlace place)
    {
        var map = s_charTitles;
        if (lastingId == 0 || map.Count == 0 || !map.TryGetValue(lastingId, out var title) || title.IsEmpty)
            return false;
        return title.FormatAt("x", place) is not null;
    }

    /// <summary>
    /// Whether Unintrusive Character Titles is loaded and exposes its per-character editor hook.
    /// </summary>
    internal static bool HasCustomTitleEditor
    {
        get
        {
            ResolveExternalTitleBridge();
            return s_extOpenEditor is not null;
        }
    }

    /// <summary>
    /// Opens Unintrusive Character Titles focused on <paramref name="characterId"/> when available.
    /// </summary>
    internal static bool OpenCustomTitleEditor(CharacterId characterId)
    {
        ResolveExternalTitleBridge();
        return s_extOpenEditor is { } open && open(characterId);
    }

    /// <summary>
    /// Optional zero-dependency bridge to Unintrusive Character Titles: yields ONLY when the player explicitly checked that character's
    /// per-character <c>IgnoreExternalTitles</c> override. Otherwise Fiefdom job titles overpower custom titles while the job holds.
    /// </summary>
    static bool SuppressedByCustomTitle(ulong lastingId)
    {
        ResolveExternalTitleBridge();
        if (s_extIgnoresJobTitle is { } checkIgnores) return checkIgnores(lastingId);
        return s_extSuppress is { } check && check(lastingId);
    }

    static string? FormatExternalCustomTitleAt(ulong lastingId, string rawName, ShownPlace place)
    {
        ResolveExternalTitleBridge();
        return s_extFormatAt?.Invoke(lastingId, rawName, place);
    }

    static readonly Func<ShownTextContext, string?> s_getShownOriginal = BuildShownOriginalGetter();

    static Func<ShownTextContext, string?> BuildShownOriginalGetter()
    {
        var prop = typeof(ShownTextContext).GetProperty("Original", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        if (prop?.PropertyType == typeof(string) && prop.GetMethod is { } getter)
        {
            try
            {
                var p = System.Linq.Expressions.Expression.Parameter(typeof(ShownTextContext), "ctx");
                return System.Linq.Expressions.Expression.Lambda<Func<ShownTextContext, string?>>(
                    System.Linq.Expressions.Expression.Property(p, getter), p).Compile();
            }
            catch { }
        }
        return static _ => null;
    }

    static volatile Dictionary<ulong, string> s_charRawNames = [];

    /// <summary>
    /// Display-only hook registered with <c>registration.AddText</c>. Prepends, appends, or replaces a character's name with their job title
    /// without modifying their saved name, formatting the original base name so Fiefdom cleanly replaces any earlier custom title.
    /// Runs on any thread and touches only immutable snapshots.
    /// </summary>
    internal static string? FormatShownText(ShownTextContext context)
    {
        var map = s_charTitles;
        if (map.Count == 0 || context.Character == 0) return null;
        if (context.Kind == ShownTextKind.Name)
        {
            if (context.Field != "character") return null;
        }
        else if (context.Kind == ShownTextKind.Record)
        {
            if (context.Field != "name") return null;
        }
        else
        {
            return null;
        }
        if (!map.TryGetValue(context.Character, out var title) || title.IsEmpty) return null;
        if (SuppressedByCustomTitle(context.Character)) return null;
        string? orig = s_getShownOriginal(context);
        string baseName = !string.IsNullOrEmpty(orig)
            ? orig
            : (s_charRawNames.TryGetValue(context.Character, out var cachedRaw) && !string.IsNullOrEmpty(cachedRaw) ? cachedRaw : context.Text);
        return title.FormatAt(baseName, context.Place);
    }

    /// <summary>
    /// Diagnostic helper matching <see cref="FormatShownText"/> for <c>LogMinds</c>: returns Fiefdom's formatted name for
    /// <paramref name="lastingId"/> at <paramref name="place"/>, falling back to Unintrusive Character Titles when no active job title overrides it.
    /// </summary>
    internal static string PreviewJobTitleAt(ulong lastingId, string name, ShownPlace place)
    {
        if (lastingId == 0) return name;
        bool ignored = SuppressedByCustomTitle(lastingId);
        var map = s_charTitles;
        if (!ignored && map.Count > 0 && map.TryGetValue(lastingId, out var title) && !title.IsEmpty
            && title.FormatAt(name, place) is { } jobFormatted)
            return jobFormatted;
        return FormatExternalCustomTitleAt(lastingId, name, place) ?? name;
    }

    /// <summary>
    /// Formats a character name for display inside Fiefdom's own window lists using <see cref="ShownPlace.Window"/>: active Fiefdom job titles
    /// overpower Unintrusive Character Titles (unless the character opted out with <c>IgnoreExternalTitles</c>), and custom UCT titles appear
    /// whenever no active Fiefdom job title overrides them. Uses this world's <see cref="_charTitles"/> so multi-world tests stay isolated.
    /// </summary>
    internal string WindowDisplayName(ulong lastingId, string rawName)
    {
        if (lastingId == 0) return rawName;
        bool ignored = SuppressedByCustomTitle(lastingId);
        if (!ignored && _charTitles.Count > 0 && _charTitles.TryGetValue(lastingId, out var title) && !title.IsEmpty
            && title.FormatAt(rawName, ShownPlace.Window) is { } jobFormatted)
            return jobFormatted;
        return FormatExternalCustomTitleAt(lastingId, rawName, ShownPlace.Window) ?? rawName;
    }

    /// <summary>
    /// Live UI-thread display name resolver for Fiefdom's Residents lists and Citizen Sheet, reflecting paused Unintrusive Character Titles
    /// edits immediately in both single-player and multiplayer without waiting for an unpaused simulation tick.
    /// </summary>
    internal static string LiveWindowDisplayName(ulong lastingId, string rawName, string fallback)
    {
        if (lastingId == 0 || string.IsNullOrEmpty(rawName)) return fallback;
        bool ignored = SuppressedByCustomTitle(lastingId);
        var map = s_charTitles;
        if (!ignored && map.Count > 0 && map.TryGetValue(lastingId, out var title) && !title.IsEmpty
            && title.FormatAt(rawName, ShownPlace.Window) is { } jobFormatted)
            return jobFormatted;
        return FormatExternalCustomTitleAt(lastingId, rawName, ShownPlace.Window) ?? rawName;
    }

    /// <summary>
    /// Returns the effective title for <paramref name="titleKey"/>: the saved override if present, else a custom job kind's registered default
    /// (if any), else empty.
    /// </summary>
    internal JobTitle EffectiveTitle(string titleKey)
    {
        if (string.IsNullOrEmpty(titleKey)) return JobTitle.Empty;
        if (_titles.TryGetValue(titleKey, out var saved)) return saved;
        if (titleKey.StartsWith(CustomJobLine, StringComparison.Ordinal)
            && _titles.TryGetValue("custom:" + titleKey[CustomJobLine.Length..], out var legacyCustom))
            return legacyCustom;
        if (titleKey.StartsWith("custom:", StringComparison.Ordinal))
        {
            string rest = titleKey["custom:".Length..];
            if (_titles.TryGetValue(CustomJobLine + rest, out var playerJobTitle))
                return playerJobTitle;
            var kind = FiefdomApi.FindJobKind(rest);
            if (kind is not null)
            {
                var def = new JobTitle(JobTitle.Clean(kind.DefaultTitleBefore), JobTitle.Clean(kind.DefaultTitleAfter));
                if (!def.IsEmpty) return def;
            }
        }
        return JobTitle.Empty;
    }

    /// <summary>
    /// Whether <paramref name="titleKey"/> has a non-empty registered default from an external mod.
    /// </summary>
    static bool HasCustomDefault(string titleKey)
    {
        if (!titleKey.StartsWith("custom:", StringComparison.Ordinal)) return false;
        var kind = FiefdomApi.FindJobKind(titleKey["custom:".Length..]);
        return kind is not null && (!string.IsNullOrWhiteSpace(kind.DefaultTitleBefore) || !string.IsNullOrWhiteSpace(kind.DefaultTitleAfter));
    }

    string NormalizeTitleKey(string rawKey)
    {
        string key = rawKey.Trim();
        if (key.StartsWith("custom:", StringComparison.Ordinal))
        {
            string id = key["custom:".Length..];
            if (_customJobs.ContainsKey(id) && FiefdomApi.FindJobKind(id) is null)
                return CustomJobTitleKey(id);
        }
        return key;
    }

    /// <summary>
    /// Applies a <see cref="SetJobTitle"/> command and immediately refreshes shown names.
    /// </summary>
    internal void Apply(World world, SetJobTitle command)
    {
        if (string.IsNullOrWhiteSpace(command.TitleKey)) return;
        string key = NormalizeTitleKey(command.TitleKey);
        if (key.StartsWith(CustomJobLine, StringComparison.Ordinal))
            _titles.Remove("custom:" + key[CustomJobLine.Length..]);
        var title = new JobTitle(
            JobTitle.Clean(command.Before),
            JobTitle.Clean(command.After),
            JobTitle.CleanReplace(command.Replace),
            JobTitle.CleanDialogue(command.Dialogue),
            JobTitle.CleanPlaces(command.Places));
        bool isDefault = title.IsEmpty && title.Dialogue == JobTitleDialogueMode.Full && title.Places == JobTitlePlaces.All;
        if (isDefault && !HasCustomDefault(key)) _titles.Remove(key);
        else _titles[key] = title;
        _dirty = true;
        RebuildTitles(world);
        PublishBuiltView(world);
    }

    /// <summary>
    /// Shared title and job-uniform key for a work-post holder, handling custom kinds, shop counters, built workstations, and natural resource nodes.
    /// </summary>
    internal string? HolderTitleKey(World world, PostHolder h)
    {
        if (!string.IsNullOrEmpty(h.CustomKind)) return CustomTitleKey(h.CustomKind);
        if (h.Site.Length == 0) return null;
        if (FindSiteOrShell(world, h.Site) is { } site)
            return h.Offer == 0 && CounterRecords.Contains(site.Record) ? CounterTitleKey
                : h.Offer == 0 && FurnaceRecords.Contains(site.Record) ? FurnaceTitleKey
                : RecordTitleKey(site.Record, h.Offer);
        if (ProductionSystem.IsNatural(h.Site) && ProductionSystem.NaturalRecord(h.Site) is { } natRec)
            return RecordTitleKey(natRec, h.Offer);
        return null;
    }

    /// <summary>
    /// Builds a snapshot of all non-empty effective titles (saved overrides plus any custom job defaults not overridden) for the interface.
    /// </summary>
    IReadOnlyDictionary<string, JobTitle> SnapshotTitles()
    {
        var map = new Dictionary<string, JobTitle>(StringComparer.Ordinal);
        foreach (var kind in FiefdomApi.JobKinds)
        {
            string key = CustomTitleKey(kind.Id);
            var def = new JobTitle(JobTitle.Clean(kind.DefaultTitleBefore), JobTitle.Clean(kind.DefaultTitleAfter));
            if (!def.IsEmpty) map[key] = def;
        }
        foreach (var (rawKey, title) in _titles)
        {
            string key = NormalizeTitleKey(rawKey);
            bool isDefault = title.IsEmpty && title.Dialogue == JobTitleDialogueMode.Full && title.Places == JobTitlePlaces.All;
            if (isDefault) map.Remove(key);
            else map[key] = title;
        }
        return map;
    }

    /// <summary>
    /// Recomputes the per-character title lookup table and notifies the engine's shown-text cache only when something changed.
    /// Priority: Steward, then Guard Captain, then active work post (custom, shop counter, or furniture), then any other role, then Guard (gate or patrol).
    /// </summary>
    void RebuildTitles(World world)
    {
        var next = new Dictionary<ulong, JobTitle>();

        // 1. Stewards and Guard Captains across live towns (may be player squad members outside _residents).
        var stewardTitle = EffectiveTitle(StewardTitleKey);
        var captainTitle = EffectiveTitle(CaptainTitleKey);
        foreach (var (_, state) in LiveTowns(world))
        {
            if (!stewardTitle.IsEmpty && state.Steward != 0) next[state.Steward] = stewardTitle;
            if (!captainTitle.IsEmpty && state.Captain != 0 && !next.ContainsKey(state.Captain)) next[state.Captain] = captainTitle;
        }

        // 2. Residents holding a work post (custom job, shop counter, built furniture, or natural resource node).
        foreach (var (id, h) in _holders)
        {
            if (next.ContainsKey(id)) continue;
            string? key = HolderTitleKey(world, h);
            if (key is null) continue;
            var title = EffectiveTitle(key);
            if (!title.IsEmpty) next[id] = title;
        }

        // 3. Every other role with a title of its own (porters, jailors, traders, caravan guards, beast handlers, custom jobs).
        foreach (ulong id in _residents.Keys)
        {
            if (next.ContainsKey(id)) continue;
            string? roleKey = _customJobHolders.TryGetValue(id, out var cjId) ? CustomJobTitleKey(cjId) : RoleKey(RoleOf(id));
            if (roleKey is null) continue;
            var title = EffectiveTitle(roleKey);
            if (!title.IsEmpty) next[id] = title;
        }

        // 4. Guards (patrol or gate duty).
        var patrolTitle = EffectiveTitle(GuardPatrolTitleKey);
        var gateTitle = EffectiveTitle(GuardGateTitleKey);
        if (!patrolTitle.IsEmpty || !gateTitle.IsEmpty)
        {
            foreach (var (id, _) in _residents)
            {
                if (next.ContainsKey(id) || !IsGuard(id)) continue;
                var title = IsGateGuard(id) ? gateTitle : patrolTitle;
                if (!title.IsEmpty) next[id] = title;
            }
        }

        if (!TitlesEqual(_charTitles, next))
            _charTitles = next;
        if (!IsUiSystem) return;
        bool titlesChanged = !TitlesEqual(s_charTitles, _charTitles);
        if (!titlesChanged && s_charRawNames.Count == _charTitles.Count) return;
        var rawNames = new Dictionary<ulong, string>(_charTitles.Count);
        foreach (ulong lid in _charTitles.Keys)
        {
            if (_residents.TryGetValue(lid, out var rr) && !string.IsNullOrEmpty(rr.Name))
            {
                rawNames[lid] = rr.Name;
                continue;
            }
            var cid = world.LastingIds.Find(new LastingId(lid));
            if (!cid.IsNone && world.Characters.TryResolveNext(cid, out int rs) && world.Characters.Cold(rs) is { Name.Length: > 0 } rc)
                rawNames[lid] = rc.Name;
        }
        s_charRawNames = rawNames;
        if (!titlesChanged) return;
        s_charTitles = _charTitles;
        s_refreshText?.Invoke();
    }

    static bool TitlesEqual(Dictionary<ulong, JobTitle> a, Dictionary<ulong, JobTitle> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (id, title) in a)
            if (!b.TryGetValue(id, out var other) || other != title) return false;
        return true;
    }

    void WriteTitles(BinaryWriter w)
    {
        w.Write(_titles.Count);
        foreach (var (key, title) in _titles)
        {
            w.Write(key);
            w.Write(title.Before);
            w.Write(title.After);
            w.Write(title.Replace);
            w.Write((byte)title.Dialogue);
            w.Write((byte)title.Places);
        }
    }

    void ReadTitles(BinaryReader r, int version)
    {
        _titles.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string key = r.ReadString();
            string before = r.ReadString();
            string after = r.ReadString();
            if (version >= 40)
            {
                string replace = r.ReadString();
                var dlg = JobTitle.CleanDialogue((JobTitleDialogueMode)r.ReadByte());
                var places = JobTitle.CleanPlaces((JobTitlePlaces)r.ReadByte());
                _titles[key] = new JobTitle(before, after, replace, dlg, places);
            }
            else
            {
                _titles[key] = new JobTitle(before, after);
            }
        }
    }

    void HashTitles(ref StateHasher hasher)
    {
        hasher.Add(_titles.Count + 400);
        foreach (var (key, title) in _titles)
        {
            hasher.Add(Rng.StableHash(key));
            hasher.Add(Rng.StableHash(title.Before));
            hasher.Add(Rng.StableHash(title.After));
            hasher.Add(Rng.StableHash(title.Replace));
            hasher.Add((int)title.Dialogue + 410);
            hasher.Add((int)title.Places + 420);
        }
    }
}
