using Meitou.Localisation;
using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// A display-only title prepended before and/or appended after a character's shown name.
/// </summary>
public readonly record struct JobTitle(string Before, string After)
{
    /// <summary>No title.</summary>
    public static readonly JobTitle Empty = new("", "");

    /// <summary>Whether both sides are empty.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Before) && string.IsNullOrWhiteSpace(After);

    /// <summary>
    /// Formats <paramref name="name"/> with <see cref="Before"/> and <see cref="After"/>.
    /// Adds a single space between parts unless the joining edge already carries punctuation.
    /// </summary>
    public string Format(string name)
    {
        string before = Before.Trim();
        string after = After.Trim();
        if (before.Length == 0 && after.Length == 0) return name;

        string result = name;
        if (before.Length > 0)
        {
            char last = before[^1];
            result = last is '-' or '\'' ? $"{before}{result}" : $"{before} {result}";
        }
        if (after.Length > 0)
        {
            char first = after[0];
            result = first is ',' or '.' or ':' or ';' or '\'' or '-' ? $"{result}{after}" : $"{result} {after}";
        }
        return result;
    }

    /// <summary>
    /// Normalizes user input: strips line breaks, trims outer whitespace, and caps length to 24 characters.
    /// </summary>
    public static string Clean(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = raw.Replace("\r", "").Replace("\n", "").Trim();
        return s.Length <= 24 ? s : s[..24];
    }
}

/// <summary>
/// Sets or clears the display title for a job kind (shared across all Fiefdom settlements). Runs even while paused so the player sees names update
/// immediately as they type.
/// </summary>
public sealed record SetJobTitle(string TitleKey, string Before, string After) : SimCommand, IPausedCommand;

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

    /// <summary>Title key for a furniture work post (shared across all towns using the same building record and job offer).</summary>
    public static string RecordTitleKey(string record, int offer) => offer > 0 ? $"record:{record}:{offer}" : $"record:{record}";

    /// <summary>Title key for a custom job kind registered through <see cref="FiefdomApi.RegisterJobKind"/>.</summary>
    public static string CustomTitleKey(string kindId) => $"custom:{kindId}";

    /// <summary>
    /// Configured display titles by title key, shared across all towns in this save.
    /// </summary>
    readonly SortedDictionary<string, JobTitle> _titles = new(StringComparer.Ordinal);

    /// <summary>
    /// Active display titles per character lasting id, swapped atomically for thread-safe lookup by <see cref="FormatShownText"/>.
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
    /// Display-only hook registered with <c>registration.AddText</c>. Prepends and/or appends a character's job title without modifying their saved
    /// name. Runs on any thread and touches only the immutable <see cref="s_charTitles"/> snapshot.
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
        return title.Format(context.Text);
    }

    /// <summary>
    /// Returns the effective title for <paramref name="titleKey"/>: the saved override if present, else a custom job kind's registered default
    /// (if any), else empty.
    /// </summary>
    internal JobTitle EffectiveTitle(string titleKey)
    {
        if (string.IsNullOrEmpty(titleKey)) return JobTitle.Empty;
        if (_titles.TryGetValue(titleKey, out var saved)) return saved;
        if (titleKey.StartsWith("custom:", StringComparison.Ordinal))
        {
            var kind = FiefdomApi.FindJobKind(titleKey["custom:".Length..]);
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

    /// <summary>
    /// Applies a <see cref="SetJobTitle"/> command and immediately refreshes shown names.
    /// </summary>
    internal void Apply(World world, SetJobTitle command)
    {
        if (string.IsNullOrWhiteSpace(command.TitleKey)) return;
        string key = command.TitleKey.Trim();
        var title = new JobTitle(JobTitle.Clean(command.Before), JobTitle.Clean(command.After));
        if (title.IsEmpty && !HasCustomDefault(key)) _titles.Remove(key);
        else _titles[key] = title;
        _dirty = true;
        RebuildTitles(world);
        View = Build(world);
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
        foreach (var (key, title) in _titles)
        {
            if (title.IsEmpty) map.Remove(key);
            else map[key] = title;
        }
        return map;
    }

    /// <summary>
    /// Recomputes the per-character title lookup table and notifies the engine's shown-text cache only when something changed.
    /// Priority: Steward, then Guard Captain, then active work post (custom, shop counter, or furniture), then Porter, then Guard (gate or patrol).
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

        // 2. Residents holding a work post (custom job, shop counter, or furniture).
        foreach (var (id, h) in _holders)
        {
            if (next.ContainsKey(id)) continue;
            string? key = null;
            if (!string.IsNullOrEmpty(h.CustomKind)) key = CustomTitleKey(h.CustomKind);
            else if (world.Buildings.Find(h.Site) is { } site)
                key = CounterRecords.Contains(site.Record) ? CounterTitleKey : RecordTitleKey(site.Record, h.Offer);
            if (key is null) continue;
            var title = EffectiveTitle(key);
            if (!title.IsEmpty) next[id] = title;
        }

        // 3. Porters / food runners, jailors, and town traders.
        var runnerTitle = EffectiveTitle(RunnerTitleKey);
        if (!runnerTitle.IsEmpty)
            foreach (ulong id in _runners.Keys)
                if (!next.ContainsKey(id)) next[id] = runnerTitle;

        var jailorTitle = EffectiveTitle(JailorTitleKey);
        if (!jailorTitle.IsEmpty)
            foreach (ulong id in _jailors.Keys)
                if (!next.ContainsKey(id)) next[id] = jailorTitle;

        var traderTitle = EffectiveTitle(TraderTitleKey);
        if (!traderTitle.IsEmpty)
            foreach (ulong id in _traders.Keys)
                if (!next.ContainsKey(id)) next[id] = traderTitle;

        var caravanGuardTitle = EffectiveTitle(CaravanGuardTitleKey);
        if (!caravanGuardTitle.IsEmpty)
            foreach (ulong id in _caravanGuards.Keys)
                if (!next.ContainsKey(id)) next[id] = caravanGuardTitle;

        // 4. Guards (patrol or gate duty, by their guardhouse's rule).
        var patrolTitle = EffectiveTitle(GuardPatrolTitleKey);
        var gateTitle = EffectiveTitle(GuardGateTitleKey);
        if (!patrolTitle.IsEmpty || !gateTitle.IsEmpty)
        {
            foreach (var (id, r) in _residents)
            {
                if (next.ContainsKey(id) || !IsGuard(id)) continue;
                bool gate = (_rules.GetValueOrDefault(r.Home) & BuildingRule.GateDuty) != 0;
                var title = gate ? gateTitle : patrolTitle;
                if (!title.IsEmpty) next[id] = title;
            }
        }

        if (TitlesEqual(s_charTitles, next)) return;
        s_charTitles = next;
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
        }
    }

    void ReadTitles(BinaryReader r)
    {
        _titles.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
            _titles[r.ReadString()] = new JobTitle(r.ReadString(), r.ReadString());
    }

    void HashTitles(ref StateHasher hasher)
    {
        hasher.Add(_titles.Count + 400);
        foreach (var (key, title) in _titles)
        {
            hasher.Add(Rng.StableHash(key));
            hasher.Add(Rng.StableHash(title.Before));
            hasher.Add(Rng.StableHash(title.After));
        }
    }
}
