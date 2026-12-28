using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// Engine UI and building bindings: direct MeitouClient 0.27.0+ calls for <see cref="BuildSite.CustomName"/> and
/// <see cref="UiRegistration.AddMapMarkerFilter"/>, plus a load-time expression binding for <c>UiRegistration.AddNameTagOverrides</c> on builds
/// that include PR #2761.
/// </summary>
public static class EngineHooks
{
    static readonly Vector4 SlaveSubtitleColour = new(0.86f, 0.72f, 0.42f, 1f);
    static readonly Vector4 MobileMapColour = new(0.12f, 0.92f, 0.98f, 1f);

    /// <summary>
    /// Host-thread map of characters whose interior opening was refused during the current frame to the building id they stand in, paired with
    /// <see cref="s_openedBuildings"/> (buildings opened by another character in the same frame) and a 1-bool <see cref="s_sawNameTags"/> handshake
    /// that works identically across both Vulkan (<c>AddFrame -> Interior -> NameTags</c>) and Metal (<c>Interior -> AddFrame -> NameTags</c>).
    /// </summary>
    static readonly Dictionary<CharacterId, string> s_refusedInteriorBuilding = [];
    static readonly HashSet<string> s_openedBuildings = new(StringComparer.Ordinal);
    static bool s_sawNameTags;

    /// <summary>
    /// Whether the running MeitouClient build supplies <c>UiRegistration.AddInteriorOpenerFilter</c>.
    /// </summary>
    internal static bool SupportsInteriorOpenerFilter { get; private set; }

    /// <summary>
    /// Compiled zero-reflection delegate for <c>FixtureRegistry.CustomNameOf(string)</c> on 0.28+ builds (null on 0.27.0).
    /// </summary>
    static readonly Func<Meitou.Simulation.Locks.FixtureRegistry, string, string?>? s_fixtureCustomName = BindFixtureCustomName();
    static readonly Func<Meitou.Simulation.Production.ProductionSystem, Meitou.Data.Gameplay.Construction.IResourceNodes?>? s_getResourceNodes = BindGetResourceNodes();
    static readonly Func<Meitou.Simulation.Production.ProductionSystem, string, BuildSite?>? s_resolveNaturalSite = BindResolveNaturalSite();
    static readonly Func<Meitou.Simulation.Production.ProductionSystem, World, string, string>? s_canonicalSiteId = BindCanonicalSiteId();

    static Func<Meitou.Simulation.Production.ProductionSystem, Meitou.Data.Gameplay.Construction.IResourceNodes?>? BindGetResourceNodes()
    {
        try
        {
            var field = typeof(Meitou.Simulation.Production.ProductionSystem).GetField(
                "_nodes",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            if (field is null || !typeof(Meitou.Data.Gameplay.Construction.IResourceNodes).IsAssignableFrom(field.FieldType))
                return null;
            var p = Expression.Parameter(typeof(Meitou.Simulation.Production.ProductionSystem), "prod");
            return Expression.Lambda<Func<Meitou.Simulation.Production.ProductionSystem, Meitou.Data.Gameplay.Construction.IResourceNodes?>>(
                Expression.Convert(Expression.Field(p, field), typeof(Meitou.Data.Gameplay.Construction.IResourceNodes)),
                p).Compile();
        }
        catch
        {
            return null;
        }
    }

    static Func<Meitou.Simulation.Production.ProductionSystem, string, BuildSite?>? BindResolveNaturalSite()
    {
        try
        {
            var method = typeof(Meitou.Simulation.Production.ProductionSystem).GetMethod(
                "Natural",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string)],
                null);
            if (method is null || method.ReturnType != typeof(BuildSite)) return null;
            return (Func<Meitou.Simulation.Production.ProductionSystem, string, BuildSite?>)Delegate.CreateDelegate(
                typeof(Func<Meitou.Simulation.Production.ProductionSystem, string, BuildSite?>),
                method);
        }
        catch
        {
            return null;
        }
    }

    static Func<Meitou.Simulation.Production.ProductionSystem, World, string, string>? BindCanonicalSiteId()
    {
        try
        {
            var method = typeof(Meitou.Simulation.Production.ProductionSystem).GetMethod(
                "CanonicalSiteId",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(World), typeof(string)],
                null);
            if (method is null || method.ReturnType != typeof(string)) return null;
            return (Func<Meitou.Simulation.Production.ProductionSystem, World, string, string>)Delegate.CreateDelegate(
                typeof(Func<Meitou.Simulation.Production.ProductionSystem, World, string, string>),
                method);
        }
        catch
        {
            return null;
        }
    }

    internal static Meitou.Data.Gameplay.Construction.IResourceNodes? GetResourceNodes(Meitou.Simulation.Production.ProductionSystem? production) =>
        production is not null && s_getResourceNodes is not null ? s_getResourceNodes(production) : null;

    internal static BuildSite? ResolveNaturalSite(Meitou.Simulation.Production.ProductionSystem? production, string siteId) =>
        production is not null && s_resolveNaturalSite is not null ? s_resolveNaturalSite(production, siteId) : null;

    internal static string CanonicalSiteId(Meitou.Simulation.Production.ProductionSystem? production, World world, string siteId)
    {
        if (string.IsNullOrEmpty(siteId)) return siteId;
        if (production is not null && s_canonicalSiteId is not null)
            return s_canonicalSiteId(production, world, siteId);
        if (!Meitou.Simulation.Production.ProductionSystem.IsNatural(siteId)) return siteId;

        const string prefix = "natural:";
        int at = siteId.LastIndexOf('@');
        if (at <= prefix.Length) return siteId;
        var span = siteId.AsSpan(at + 1);
        int c1 = span.IndexOf(',');
        if (c1 <= 0) return siteId;
        var rest = span[(c1 + 1)..];
        int c2 = rest.IndexOf(',');
        if (c2 <= 0) return siteId;
        if (!float.TryParse(span[..c1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(rest[..c2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
            || !float.TryParse(rest[(c2 + 1)..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z))
            return siteId;
        var record = siteId.AsSpan(prefix.Length, at - prefix.Length);
        foreach (var site in world.Buildings.All)
        {
            if (site.Complete && !site.Destroyed
                && site.Record.AsSpan().SequenceEqual(record)
                && MathF.Abs(site.Position.X - x) <= 2f
                && MathF.Abs(site.Position.Z - z) <= 2f)
                return site.Id;
        }
        return siteId;
    }

    static readonly Action<CharacterCold, string, float>? s_setSpeedCap = BindSetSpeedCap();
    static readonly Action<CharacterCold, string>? s_removeSpeedCap = BindRemoveSpeedCap();
    static readonly Action<CharacterCold, double>? s_setAccessPassUntil = BindSetAccessPassUntil();

    static Action<CharacterCold, double>? BindSetAccessPassUntil()
    {
        try
        {
            var prop = typeof(CharacterCold).GetProperty("AccessPassUntil", BindingFlags.Public | BindingFlags.Instance);
            if (prop is null || prop.PropertyType != typeof(double) || prop.SetMethod is not { IsPublic: true }) return null;
            var cold = Expression.Parameter(typeof(CharacterCold), "cold");
            var val = Expression.Parameter(typeof(double), "until");
            var assign = Expression.Assign(Expression.Property(cold, prop), val);
            return Expression.Lambda<Action<CharacterCold, double>>(assign, cold, val).Compile();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Sets <c>CharacterCold.AccessPassUntil</c> on MeitouClient builds that expose it (no-op on 0.27.0).
    /// </summary>
    internal static void SetAccessPassUntil(CharacterCold cold, double untilGameHours)
    {
        if (s_setAccessPassUntil is not null)
            s_setAccessPassUntil(cold, untilGameHours);
    }

    static Action<CharacterCold, string, float>? BindSetSpeedCap()
    {
        try
        {
            var capsProp = typeof(CharacterCold).GetProperty("SpeedCaps", BindingFlags.Public | BindingFlags.Instance);
            var setMethod = capsProp?.PropertyType.GetMethod(
                "Set",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string), typeof(float)],
                null);
            if (capsProp is null || setMethod is null) return null;
            var cold = Expression.Parameter(typeof(CharacterCold), "cold");
            var key = Expression.Parameter(typeof(string), "key");
            var speed = Expression.Parameter(typeof(float), "speed");
            var call = Expression.Call(Expression.Property(cold, capsProp), setMethod, key, speed);
            return Expression.Lambda<Action<CharacterCold, string, float>>(call, cold, key, speed).Compile();
        }
        catch
        {
            return null;
        }
    }

    static Action<CharacterCold, string>? BindRemoveSpeedCap()
    {
        try
        {
            var capsProp = typeof(CharacterCold).GetProperty("SpeedCaps", BindingFlags.Public | BindingFlags.Instance);
            var removeMethod = capsProp?.PropertyType.GetMethod(
                "Remove",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string)],
                null);
            if (capsProp is null || removeMethod is null) return null;
            var cold = Expression.Parameter(typeof(CharacterCold), "cold");
            var key = Expression.Parameter(typeof(string), "key");
            var call = Expression.Call(Expression.Property(cold, capsProp), removeMethod, key);
            return Expression.Lambda<Action<CharacterCold, string>>(call, cold, key).Compile();
        }
        catch
        {
            return null;
        }
    }

    static readonly Func<CharacterCold, string, bool>? s_hasSpeedCap = BindHasSpeedCap();

    static Func<CharacterCold, string, bool>? BindHasSpeedCap()
    {
        try
        {
            var capsProp = typeof(CharacterCold).GetProperty("SpeedCapsOrNull", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var allProp = capsProp?.PropertyType.GetProperty("All", BindingFlags.Public | BindingFlags.Instance);
            var containsMethod = allProp?.PropertyType.GetMethod(
                "ContainsKey",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string)],
                null);
            if (capsProp is null || allProp is null || containsMethod is null) return null;
            var cold = Expression.Parameter(typeof(CharacterCold), "cold");
            var key = Expression.Parameter(typeof(string), "key");
            var caps = Expression.Property(cold, capsProp);
            var notNull = Expression.NotEqual(caps, Expression.Constant(null, capsProp.PropertyType));
            var hasKey = Expression.Call(Expression.Property(caps, allProp), containsMethod, key);
            return Expression.Lambda<Func<CharacterCold, string, bool>>(Expression.AndAlso(notNull, hasKey), cold, key).Compile();
        }
        catch
        {
            return null;
        }
    }

    internal static bool HasActiveSpeedCap(CharacterCold cold, string key) =>
        s_setSpeedCap is not null
            ? (s_hasSpeedCap?.Invoke(cold, key) ?? false)
            : cold.ModeOverride == Meitou.Simulation.Movement.SpeedMode.Walk;

    /// <summary>
    /// Applies a keyed out-of-combat movement speed cap on 0.28+ builds via <c>CharacterCold.SpeedCaps.Set</c>, falling back to
    /// <see cref="CharacterCold.ModeOverride"/> (<see cref="Meitou.Simulation.Movement.SpeedMode.Walk"/>) on 0.27.0.
    /// </summary>
    internal static void SetSpeedCap(CharacterCold cold, string key, float speed)
    {
        if (!float.IsFinite(speed) || speed <= 0f) return;
        if (s_setSpeedCap is not null)
        {
            s_setSpeedCap(cold, key, speed);
            return;
        }
        if (!cold.InCombat)
            cold.ModeOverride = Meitou.Simulation.Movement.SpeedMode.Walk;
    }

    /// <summary>
    /// Clears a keyed movement speed cap previously set by <see cref="SetSpeedCap"/>.
    /// </summary>
    internal static void RemoveSpeedCap(CharacterCold cold, string key)
    {
        if (s_removeSpeedCap is not null)
        {
            s_removeSpeedCap(cold, key);
            return;
        }
        if (cold.ModeOverride == Meitou.Simulation.Movement.SpeedMode.Walk)
            cold.ModeOverride = null;
    }

    static Func<Meitou.Simulation.Locks.FixtureRegistry, string, string?>? BindFixtureCustomName()
    {
        try
        {
            var method = typeof(Meitou.Simulation.Locks.FixtureRegistry).GetMethod(
                "CustomNameOf",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string)],
                null);
            if (method is null || method.ReturnType != typeof(string)) return null;
            var reg = Expression.Parameter(typeof(Meitou.Simulation.Locks.FixtureRegistry), "fixtures");
            var key = Expression.Parameter(typeof(string), "buildingKey");
            var call = Expression.Call(reg, method, key);
            return Expression.Lambda<Func<Meitou.Simulation.Locks.FixtureRegistry, string, string?>>(call, reg, key).Compile();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Custom player-given name for a level building key via <c>FixtureRegistry.CustomNameOf</c> when available, else null.
    /// </summary>
    internal static string? FixtureCustomName(Meitou.Simulation.Locks.FixtureRegistry fixtures, string buildingKey) =>
        s_fixtureCustomName?.Invoke(fixtures, buildingKey);

    /// <summary>
    /// Clears per-frame interior-refusal tracking once the previous frame's name-tag pass has consumed it.
    /// </summary>
    internal static void BeginFrame()
    {
        if (!s_sawNameTags) return;
        s_sawNameTags = false;
        if (s_refusedInteriorBuilding.Count > 0) s_refusedInteriorBuilding.Clear();
        if (s_openedBuildings.Count > 0) s_openedBuildings.Clear();
    }

    internal static void ResetInteriorTracking()
    {
        s_sawNameTags = false;
        s_refusedInteriorBuilding.Clear();
        s_openedBuildings.Clear();
    }

    /// <summary>
    /// The player-given custom name on <paramref name="site"/>, or null when unnamed.
    /// </summary>
    public static string? CustomSiteName(BuildSite site) => site.CustomName;

    /// <summary>
    /// Display name for <paramref name="site"/>: its player-given <see cref="BuildSite.CustomName"/> when set, else its default <see cref="BuildSite.Name"/>.
    /// </summary>
    public static string SiteDisplayName(BuildSite site) =>
        site.CustomName is { Length: > 0 } custom ? custom : site.Name;

    /// <summary>
    /// Location phrase for a workstation or guardhouse inside <paramref name="outer"/>: <c>"in &lt;CustomName&gt;"</c> when the building has a
    /// custom name, else <c>"in the &lt;Name&gt;"</c>.
    /// </summary>
    public static string InBuildingPhrase(BuildSite outer) =>
        outer.CustomName is { Length: > 0 } custom ? $"in {custom}" : $"in the {outer.Name}";

    /// <summary>
    /// Town-slave inventory access is implemented directly on <see cref="FiefdomSystem"/> (<see cref="Meitou.Simulation.Carrying.IInventoryAccessFilter"/>).
    /// </summary>
    public static void RegisterSlaveInventoryAccess(ModContext context)
    {
        context.Log("town slave inventory access hook active (faction-scoped Inventory row, no theft)");
    }

    /// <summary>
    /// Registers the world map marker filter hiding unselected Fiefdom town residents, animals, and town slaves when enabled in settings.
    /// </summary>
    public static void RegisterMapMarkerFilter(UiRegistration registration)
    {
        registration.AddMapMarkerFilter(static ask =>
            FilterMapMarker(ask.Kind == UiMapMarkerKind.Character, ask.Selected, ask.Character, ask.Colour));
        FiefdomSystem.Context?.Log("world map marker filter active (hide town residents setting)");
    }

    /// <summary>
    /// Host-thread map marker filter callback: draws viewer-owned mobile Fiefdom teams (patrols, caravans, pack/guard animals, prisoner convoy
    /// escorts, in-transit captives, and relocating residents) in bright cyan regardless of resident hiding, and hides unselected stationary
    /// Fiefdom residents, animals, and town slaves when the setting is on. Reads only settings and volatile snapshots; never touches
    /// <see cref="World"/>.
    /// </summary>
    public static Vector4? FilterMapMarker(bool isCharacter, bool selected, CharacterId character, Vector4 colour)
    {
        if (isCharacter && !selected)
        {
            var mobile = FiefdomSystem.MapMobileCharacters;
            if (mobile.Count > 0 && mobile.TryGetValue(character, out int owner) && FiefdomSystem.LocalViewer.OwnsFaction(owner))
                return MobileMapColour;
            if (FiefdomSettings.Current.HideSettlersOnMap)
            {
                var hidden = FiefdomSystem.MapHiddenCharacters;
                if (hidden.Count > 0 && hidden.Contains(character)) return null;
            }
        }
        return colour;
    }

    /// <summary>
    /// Localized "Slave" subtitle for managed town slaves' overhead name tags.
    /// </summary>
    public static string SlaveSubtitle() => FiefdomText.T("Slave");

    /// <summary>
    /// Registers the overhead name-tag override when the running MeitouClient supplies <c>UiRegistration.AddNameTagOverrides</c> (0.34.0+):
    /// hides floating names above unselected Fiefdom town residents, animals, and town slaves when <see cref="FiefdomSettings.HideResidentNames"/>
    /// is enabled, and otherwise forces overhead names and a localized "Slave" subtitle on for managed town slaves belonging to the viewer's faction.
    /// Compiled once at load time with zero boxing on the fast path.
    /// </summary>
    public static void RegisterNameTagOverrides(UiRegistration registration)
    {
        try
        {
            var addMethod = typeof(UiRegistration).GetMethod("AddNameTagOverrides", BindingFlags.Public | BindingFlags.Instance);
            if (addMethod is null)
            {
                FiefdomSystem.Context?.Log("overhead name hook inactive (waiting for MeitouClient with AddNameTagOverrides)");
                return;
            }

            var funcType = addMethod.GetParameters()[0].ParameterType;
            var genArgs = funcType.GetGenericArguments();
            if (genArgs.Length != 2) return;
            var ctxType = genArgs[0];
            var retType = genArgs[1];
            var overType = Nullable.GetUnderlyingType(retType);
            if (overType is null) return;

            var charProp = ctxType.GetProperty("Character", BindingFlags.Public | BindingFlags.Instance);
            var ownProp = ctxType.GetProperty("Own", BindingFlags.Public | BindingFlags.Instance);
            var showNamesProp = ctxType.GetProperty("ShowNames", BindingFlags.Public | BindingFlags.Instance);
            var idProp = charProp?.PropertyType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            var selectedProp = charProp?.PropertyType.GetProperty("Selected", BindingFlags.Public | BindingFlags.Instance);
            var inspectedProp = charProp?.PropertyType.GetProperty("Inspected", BindingFlags.Public | BindingFlags.Instance);
            if (charProp is null || showNamesProp is null || idProp is null) return;

            var visibleProp = overType.GetProperty("Visible", BindingFlags.Public | BindingFlags.Instance);
            var subtitleProp = overType.GetProperty("Subtitle", BindingFlags.Public | BindingFlags.Instance);
            var colourProp = overType.GetProperty("SubtitleColour", BindingFlags.Public | BindingFlags.Instance);
            var nullableCtor = retType.GetConstructor([overType]);

            object hideValue = Activator.CreateInstance(overType)!;
            visibleProp?.SetValue(hideValue, (bool?)false);
            object nullableHide = Activator.CreateInstance(retType, hideValue)!;
            Expression whenHide = Expression.Constant(nullableHide, retType);

            Expression whenSlave;
            if (nullableCtor is not null && visibleProp is { CanWrite: true } && visibleProp.PropertyType == typeof(bool?) && subtitleProp is { CanWrite: true } && subtitleProp.PropertyType == typeof(string) && colourProp is { CanWrite: true } && colourProp.PropertyType == typeof(Vector4?))
            {
                var subtitleCall = Expression.Call(typeof(EngineHooks).GetMethod(nameof(SlaveSubtitle), BindingFlags.Public | BindingFlags.Static)!);
                var init = Expression.MemberInit(
                    Expression.New(overType),
                    Expression.Bind(visibleProp, Expression.Constant((bool?)true, typeof(bool?))),
                    Expression.Bind(subtitleProp, subtitleCall),
                    Expression.Bind(colourProp, Expression.Constant((Vector4?)SlaveSubtitleColour, typeof(Vector4?))));
                whenSlave = Expression.New(nullableCtor, init);
            }
            else
            {
                object overValue = Activator.CreateInstance(overType)!;
                visibleProp?.SetValue(overValue, (bool?)true);
                subtitleProp?.SetValue(overValue, SlaveSubtitle());
                colourProp?.SetValue(overValue, (Vector4?)SlaveSubtitleColour);
                object nullableOver = Activator.CreateInstance(retType, overValue)!;
                whenSlave = Expression.Constant(nullableOver, retType);
            }

            var ctxParam = Expression.Parameter(ctxType, "ctx");
            var charExpr = Expression.Property(ctxParam, charProp);
            var charIdExpr = Expression.Property(charExpr, idProp);
            Expression selectedExpr = selectedProp is not null && selectedProp.PropertyType == typeof(bool)
                ? Expression.Property(charExpr, selectedProp)
                : Expression.Constant(false);
            if (inspectedProp is not null && inspectedProp.PropertyType == typeof(bool))
                selectedExpr = Expression.OrElse(selectedExpr, Expression.Property(charExpr, inspectedProp));
            Expression ownExpr = ownProp is not null && ownProp.PropertyType == typeof(bool)
                ? Expression.Property(ctxParam, ownProp)
                : Expression.Constant(true);
            var showNamesExpr = Expression.Property(ctxParam, showNamesProp);
            var helper = typeof(EngineHooks).GetMethod(nameof(EvaluateNameTag), BindingFlags.Public | BindingFlags.Static)!;
            var modeVar = Expression.Variable(typeof(int), "mode");
            var body = Expression.Block(
                [modeVar],
                Expression.Assign(modeVar, Expression.Call(helper, charIdExpr, selectedExpr, ownExpr, showNamesExpr)),
                Expression.Condition(
                    Expression.Equal(modeVar, Expression.Constant(1)),
                    whenHide,
                    Expression.Condition(
                        Expression.Equal(modeVar, Expression.Constant(2)),
                        whenSlave,
                        Expression.Default(retType))));

            var compiled = Expression.Lambda(funcType, body, ctxParam).Compile();
            addMethod.Invoke(registration, [compiled]);
            FiefdomSystem.Context?.Log("overhead name hook active (AddNameTagOverrides: hide resident names + town slave labels)");
        }
        catch (Exception e)
        {
            FiefdomSystem.Context?.Log($"could not bind overhead name hook: {e.Message}");
        }
    }

    /// <summary>
    /// Registers the building interior-opener filter when the running MeitouClient supplies <c>UiRegistration.AddInteriorOpenerFilter</c>:
    /// keeps unselected, unfollowed Fiefdom town residents, animals, and town slaves from popping building roofs open when
    /// <see cref="FiefdomSettings.HideResidentInteriors"/> is enabled. Compiled once at load time with zero reflection on the hot path.
    /// </summary>
    public static void RegisterInteriorOpenerFilter(UiRegistration registration)
    {
        try
        {
            var addMethod = typeof(UiRegistration).GetMethod("AddInteriorOpenerFilter", BindingFlags.Public | BindingFlags.Instance);
            if (addMethod is null)
            {
                SupportsInteriorOpenerFilter = false;
                FiefdomSystem.Context?.Log("interior opener filter inactive (waiting for MeitouClient with AddInteriorOpenerFilter)");
                return;
            }

            var funcType = addMethod.GetParameters()[0].ParameterType;
            var genArgs = funcType.GetGenericArguments();
            if (genArgs.Length != 2 || genArgs[1] != typeof(bool?)) return;
            var ctxType = genArgs[0];

            var charProp = ctxType.GetProperty("Character", BindingFlags.Public | BindingFlags.Instance);
            var buildingProp = ctxType.GetProperty("Building", BindingFlags.Public | BindingFlags.Instance);
            var ownProp = ctxType.GetProperty("Own", BindingFlags.Public | BindingFlags.Instance);
            var followedProp = ctxType.GetProperty("Followed", BindingFlags.Public | BindingFlags.Instance);
            var opensProp = ctxType.GetProperty("Opens", BindingFlags.Public | BindingFlags.Instance);
            var idProp = charProp?.PropertyType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            var selectedProp = charProp?.PropertyType.GetProperty("Selected", BindingFlags.Public | BindingFlags.Instance);
            var inspectedProp = charProp?.PropertyType.GetProperty("Inspected", BindingFlags.Public | BindingFlags.Instance);
            if (charProp is null || idProp is null) return;

            var ctxParam = Expression.Parameter(ctxType, "ctx");
            var charExpr = Expression.Property(ctxParam, charProp);
            var charIdExpr = Expression.Property(charExpr, idProp);
            Expression buildingExpr = buildingProp is not null && buildingProp.PropertyType == typeof(string)
                ? Expression.Property(ctxParam, buildingProp)
                : Expression.Constant("");
            Expression focusedExpr = selectedProp is not null && selectedProp.PropertyType == typeof(bool)
                ? Expression.Property(charExpr, selectedProp)
                : Expression.Constant(false);
            if (inspectedProp is not null && inspectedProp.PropertyType == typeof(bool))
                focusedExpr = Expression.OrElse(focusedExpr, Expression.Property(charExpr, inspectedProp));
            Expression ownExpr = ownProp is not null && ownProp.PropertyType == typeof(bool)
                ? Expression.Property(ctxParam, ownProp)
                : Expression.Constant(true);
            Expression followedExpr = followedProp is not null && followedProp.PropertyType == typeof(bool)
                ? Expression.Property(ctxParam, followedProp)
                : Expression.Constant(false);
            Expression opensExpr = opensProp is not null && opensProp.PropertyType == typeof(bool)
                ? Expression.Property(ctxParam, opensProp)
                : Expression.Constant(true);

            var helper = typeof(EngineHooks).GetMethod(nameof(EvaluateInteriorOpener), BindingFlags.Public | BindingFlags.Static)!;
            var body = Expression.Call(helper, charIdExpr, buildingExpr, focusedExpr, ownExpr, followedExpr, opensExpr);
            var compiled = Expression.Lambda(funcType, body, ctxParam).Compile();
            addMethod.Invoke(registration, [compiled]);
            SupportsInteriorOpenerFilter = true;
            FiefdomSystem.Context?.Log("interior opener filter active (AddInteriorOpenerFilter: keep roofs closed for town residents)");
        }
        catch (Exception e)
        {
            SupportsInteriorOpenerFilter = false;
            FiefdomSystem.Context?.Log($"could not bind interior opener filter: {e.Message}");
        }
    }

    /// <summary>
    /// Host-thread interior-opener decision: returns <c>false</c> to stop an unselected, unfollowed Fiefdom resident/animal/slave from opening a
    /// building's roof when <see cref="FiefdomSettings.HideResidentInteriors"/> is on, or <c>null</c> for no opinion. Tracks refused vs opened
    /// buildings so closed-roof name-tag suppression never hides a resident when another character opens that building.
    /// </summary>
    public static bool? EvaluateInteriorOpener(CharacterId character, string building, bool focused, bool own, bool followed, bool opens)
    {
        if (s_sawNameTags)
        {
            s_sawNameTags = false;
            if (s_refusedInteriorBuilding.Count > 0) s_refusedInteriorBuilding.Clear();
            if (s_openedBuildings.Count > 0) s_openedBuildings.Clear();
        }

        if (!FiefdomSettings.Current.HideResidentInteriors || focused || followed || !opens)
        {
            if (opens && !string.IsNullOrEmpty(building)) s_openedBuildings.Add(building);
            return null;
        }

        if (own)
        {
            var hidden = FiefdomSystem.MapHiddenCharacters;
            if (hidden.Count > 0 && hidden.Contains(character))
            {
                if (!string.IsNullOrEmpty(building)) s_refusedInteriorBuilding[character] = building;
                return false;
            }
        }
        var view = FiefdomSystem.View;
        if (view.Slaves.Count > 0 && view.Slaves.TryGetValue(character, out int town)
            && (!view.TownOwners.TryGetValue(town, out int owner) || FiefdomSystem.LocalViewer.OwnsFaction(owner)))
        {
            if (!string.IsNullOrEmpty(building)) s_refusedInteriorBuilding[character] = building;
            return false;
        }
        if (!string.IsNullOrEmpty(building)) s_openedBuildings.Add(building);
        return null;
    }

    /// <summary>
    /// Host-thread name-tag decision: returns 1 to hide an unselected/uninspected Fiefdom resident/animal/slave name tag belonging to the
    /// viewer's own faction when <see cref="FiefdomSettings.HideResidentNames"/> is on (or when their interior opening was refused under a still-closed
    /// roof on this frame), 2 to show a managed town slave's tag with its subtitle, or 0 for default. Zero allocations on the fast path.
    /// </summary>
    public static int EvaluateNameTag(CharacterId character, bool focused, bool own, bool showNames)
    {
        s_sawNameTags = true;
        if (!focused && FiefdomSettings.Current.HideResidentInteriors
            && s_refusedInteriorBuilding.Count > 0
            && s_refusedInteriorBuilding.TryGetValue(character, out string? bld)
            && !s_openedBuildings.Contains(bld))
            return 1;
        if (FiefdomSettings.Current.HideResidentNames && !focused)
        {
            if (own)
            {
                var hidden = FiefdomSystem.MapHiddenCharacters;
                if (hidden.Count > 0 && hidden.Contains(character)) return 1;
            }
            var view = FiefdomSystem.View;
            if (view.Slaves.Count > 0 && view.Slaves.TryGetValue(character, out int town)
                && (!view.TownOwners.TryGetValue(town, out int owner) || FiefdomSystem.LocalViewer.OwnsFaction(owner)))
                return 1;
        }
        return ShouldShowSlaveNameTag(character, showNames) ? 2 : 0;
    }

    /// <summary>
    /// Host-thread name-tag check: true when <paramref name="character"/> is a managed town slave owned by the local viewer's faction and
    /// overhead names are turned on. Reads only the published <see cref="FiefdomView"/>; zero allocations.
    /// </summary>
    public static bool ShouldShowSlaveNameTag(CharacterId character, bool showNames)
    {
        if (!showNames) return false;
        var view = FiefdomSystem.View;
        if (view.Slaves.Count == 0 || !view.Slaves.TryGetValue(character, out int town)) return false;
        if (view.TownOwners.TryGetValue(town, out int owner) && !FiefdomSystem.LocalViewer.OwnsFaction(owner)) return false;
        return true;
    }
}
