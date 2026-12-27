using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Meitou.Simulation;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Settler and visitor groups spawned so the call holds across game releases: <see cref="PopulationSystem.SpawnPlatoon"/> gains optional
/// parameters between releases (member cap, then unified <c>SpawnOptions</c> with <c>AllowedRaces</c> and <c>Female</c>), so the spawn goes
/// through a zero-allocation delegate compiled once at mod load for whichever overload the running game exposes.
/// </summary>
static class Spawns
{
    delegate int OptionsPlatoonInvoker(
        PopulationSystem population, World world, int faction, string templateId, int homeSite,
        Vector2 around, float minRadius, float maxRadius, long money, int maxMembers, IReadOnlySet<string>? allowedRaces, bool? female);

    delegate int LegacyPlatoonInvoker(
        PopulationSystem population, World world, int faction, string templateId, int homeSite,
        Vector2 around, float minRadius, float maxRadius, long money, int maxMembers);

    /// <summary>
    /// Compiled invoker for <c>PopulationSystem.SpawnPlatoon(..., SpawnOptions)</c> when the running MeitouClient provides
    /// <c>SpawnOptions.AllowedRaces</c>; null on older 0.27.0 builds.
    /// </summary>
    static readonly OptionsPlatoonInvoker? OptionsInvoker = BuildOptionsInvoker();

    /// <summary>
    /// Compiled invoker for the running game's widest legacy <see cref="PopulationSystem.SpawnPlatoon"/> overload (taking <c>long money</c>);
    /// null only if a future build removes all legacy overloads in favor of <c>SpawnOptions</c>.
    /// </summary>
    static readonly LegacyPlatoonInvoker? LegacyInvoker = BuildLegacyInvoker();
    static int s_missingSpawnLogged;

    /// <summary>
    /// True when the running MeitouClient supports <c>SpawnOptions.AllowedRaces</c> on <see cref="PopulationSystem.SpawnPlatoon"/>.
    /// </summary>
    public static bool SupportsAllowedRaces => OptionsInvoker is not null;

    /// <summary>
    /// Spawns a platoon of <paramref name="templateId"/> for <paramref name="faction"/> between <paramref name="minRadius"/> and
    /// <paramref name="maxRadius"/> of <paramref name="around"/>, carrying <paramref name="money"/>; when <paramref name="allowedRaces"/> is
    /// non-empty and the running game supports <c>SpawnOptions.AllowedRaces</c>, narrows each member's race pool to those races at spawn time.
    /// Returns its platoon id, or -1 when no place was found.
    /// </summary>
    public static int Platoon(PopulationSystem population, World world, int faction, string templateId, int homeSite, Vector2 around,
        float minRadius, float maxRadius, long money, IReadOnlySet<string>? allowedRaces = null, bool? female = null, int maxMembers = 0)
    {
        if (OptionsInvoker is { } invoke)
        {
            var filter = allowedRaces is { Count: > 0 } ? allowedRaces : null;
            return invoke(population, world, faction, templateId, homeSite, around, minRadius, maxRadius, money, maxMembers, filter, female);
        }

        if (LegacyInvoker is { } legacy)
            return legacy(population, world, faction, templateId, homeSite, around, minRadius, maxRadius, money, maxMembers);

        if (Interlocked.Exchange(ref s_missingSpawnLogged, 1) == 0)
            FiefdomSystem.Log("warning: no compatible PopulationSystem.SpawnPlatoon overload found on this MeitouClient build");
        return -1;
    }

    static OptionsPlatoonInvoker? BuildOptionsInvoker()
    {
        try
        {
            var optionsType = typeof(PopulationSystem).Assembly.GetType("Meitou.Simulation.Population.SpawnOptions");
            if (optionsType is null) return null;

            var moneyProp = optionsType.GetProperty("Money", BindingFlags.Public | BindingFlags.Instance);
            var maxMembersProp = optionsType.GetProperty("MaxMembers", BindingFlags.Public | BindingFlags.Instance);
            var racesProp = optionsType.GetProperty("AllowedRaces", BindingFlags.Public | BindingFlags.Instance);
            var femaleProp = optionsType.GetProperty("Female", BindingFlags.Public | BindingFlags.Instance);
            if (moneyProp is null || moneyProp.PropertyType != typeof(long) || !moneyProp.CanWrite) return null;
            if (maxMembersProp is not null && (maxMembersProp.PropertyType != typeof(int) || !maxMembersProp.CanWrite)) maxMembersProp = null;
            if (racesProp is null || racesProp.PropertyType != typeof(IReadOnlySet<string>) || !racesProp.CanWrite) return null;
            if (femaleProp is not null && (femaleProp.PropertyType != typeof(bool?) || !femaleProp.CanWrite)) femaleProp = null;

            var ctor = optionsType.GetConstructor([typeof(float), typeof(bool)]);
            if (ctor is null) return null;

            var method = typeof(PopulationSystem).GetMethod(
                nameof(PopulationSystem.SpawnPlatoon),
                BindingFlags.Public | BindingFlags.Instance,
                [typeof(World), typeof(int), typeof(string), typeof(int), typeof(Vector2), typeof(float), typeof(float), optionsType]);
            if (method is null || method.ReturnType != typeof(int)) return null;

            var popParam = Expression.Parameter(typeof(PopulationSystem), "population");
            var worldParam = Expression.Parameter(typeof(World), "world");
            var factionParam = Expression.Parameter(typeof(int), "faction");
            var templateParam = Expression.Parameter(typeof(string), "templateId");
            var homeParam = Expression.Parameter(typeof(int), "homeSite");
            var aroundParam = Expression.Parameter(typeof(Vector2), "around");
            var minParam = Expression.Parameter(typeof(float), "minRadius");
            var maxParam = Expression.Parameter(typeof(float), "maxRadius");
            var moneyParam = Expression.Parameter(typeof(long), "money");
            var maxMembersParam = Expression.Parameter(typeof(int), "maxMembers");
            var racesParam = Expression.Parameter(typeof(IReadOnlySet<string>), "allowedRaces");
            var femaleParam = Expression.Parameter(typeof(bool?), "female");

            var bindings = new List<MemberBinding>(4)
            {
                Expression.Bind(moneyProp, moneyParam),
                Expression.Bind(racesProp, racesParam),
            };
            if (maxMembersProp is not null) bindings.Add(Expression.Bind(maxMembersProp, maxMembersParam));
            if (femaleProp is not null) bindings.Add(Expression.Bind(femaleProp, femaleParam));

            var newOptions = Expression.MemberInit(
                Expression.New(ctor, Expression.Constant(1f), Expression.Constant(false)),
                bindings);

            var call = Expression.Call(popParam, method, worldParam, factionParam, templateParam, homeParam, aroundParam, minParam, maxParam, newOptions);
            return Expression.Lambda<OptionsPlatoonInvoker>(
                call, popParam, worldParam, factionParam, templateParam, homeParam, aroundParam, minParam, maxParam, moneyParam, maxMembersParam, racesParam, femaleParam).Compile();
        }
        catch
        {
            return null;
        }
    }

    static LegacyPlatoonInvoker? BuildLegacyInvoker()
    {
        try
        {
            var method = typeof(PopulationSystem).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == nameof(PopulationSystem.SpawnPlatoon) && m.ReturnType == typeof(int)
                    && m.GetParameters().Any(p => p.Name == "money" && p.ParameterType == typeof(long)))
                .OrderByDescending(m => m.GetParameters().Length)
                .FirstOrDefault();
            if (method is null) return null;

            var popParam = Expression.Parameter(typeof(PopulationSystem), "population");
            var worldParam = Expression.Parameter(typeof(World), "world");
            var factionParam = Expression.Parameter(typeof(int), "faction");
            var templateParam = Expression.Parameter(typeof(string), "templateId");
            var homeParam = Expression.Parameter(typeof(int), "homeSite");
            var aroundParam = Expression.Parameter(typeof(Vector2), "around");
            var minParam = Expression.Parameter(typeof(float), "minRadius");
            var maxParam = Expression.Parameter(typeof(float), "maxRadius");
            var moneyParam = Expression.Parameter(typeof(long), "money");
            var maxMembersParam = Expression.Parameter(typeof(int), "maxMembers");

            var parameters = method.GetParameters();
            var args = new Expression[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                args[i] = p.Name switch
                {
                    "world" when p.ParameterType == typeof(World) => worldParam,
                    "faction" when p.ParameterType == typeof(int) => factionParam,
                    "templateId" when p.ParameterType == typeof(string) => templateParam,
                    "homeSite" when p.ParameterType == typeof(int) => homeParam,
                    "around" when p.ParameterType == typeof(Vector2) => aroundParam,
                    "minRadius" when p.ParameterType == typeof(float) => minParam,
                    "maxRadius" when p.ParameterType == typeof(float) => maxParam,
                    "money" when p.ParameterType == typeof(long) => moneyParam,
                    "maxMembers" when p.ParameterType == typeof(int) => maxMembersParam,
                    _ => p.HasDefaultValue && p.DefaultValue is { } val && val is not DBNull
                        ? Expression.Convert(Expression.Constant(val), p.ParameterType)
                        : Expression.Default(p.ParameterType),
                };
            }

            return Expression.Lambda<LegacyPlatoonInvoker>(
                Expression.Call(popParam, method, args),
                popParam, worldParam, factionParam, templateParam, homeParam, aroundParam, minParam, maxParam, moneyParam, maxMembersParam).Compile();
        }
        catch
        {
            return null;
        }
    }
}
