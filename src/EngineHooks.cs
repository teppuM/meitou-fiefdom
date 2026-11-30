using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;

namespace Fiefdom;

/// <summary>
/// Runtime bindings for MeitouClient 0.24.4+ hooks (PR 1721: <c>IInventoryAccessFilter</c> for town slaves and
/// <c>UiRegistration.AddMapMarkerFilter</c> for hiding town residents on the world map). Compiled once at mod load with zero reflection in the
/// hot path, while keeping Fiefdom binary-compatible with MeitouClient 0.24.0 through 0.24.3.
/// </summary>
public static class EngineHooks
{
    static readonly object s_emitLock = new();
    static Type? s_slaveAccessType;
    static bool s_slaveAccessChecked;

    /// <summary>
    /// Registers the town-slave inventory access system when the running MeitouClient supplies <c>Meitou.Simulation.Carrying.IInventoryAccessFilter</c>.
    /// </summary>
    public static void RegisterSlaveInventoryAccess(ModContext context)
    {
        try
        {
            var type = GetOrBuildSlaveAccessType();
            if (type is null)
            {
                context.Log("this game has no inventory access hook: town slave inventory waits for MeitouClient 0.24.4+");
                return;
            }
            context.AddSystem("fiefdom.slave-inventory", _ => (ITickSystem)Activator.CreateInstance(type)!, SystemAnchor.End);
            context.Log("town slave inventory access hook active (Inventory row, no theft)");
        }
        catch (Exception e)
        {
            context.Log($"could not bind inventory access hook: {e.Message}");
        }
    }

    /// <summary>
    /// Registers the world map marker filter when the running MeitouClient supplies <c>UiRegistration.AddMapMarkerFilter</c>.
    /// </summary>
    public static void RegisterMapMarkerFilter(UiRegistration registration)
    {
        try
        {
            var addMethod = typeof(UiRegistration).GetMethod("AddMapMarkerFilter", BindingFlags.Public | BindingFlags.Instance);
            if (addMethod is null)
            {
                FiefdomSystem.Context?.Log("this game has no map marker filter: hiding town residents on the map waits for MeitouClient 0.24.4+");
                return;
            }

            var funcType = addMethod.GetParameters()[0].ParameterType;
            var askType = funcType.GetGenericArguments()[0];
            var kindProp = askType.GetProperty("Kind")!;
            var selectedProp = askType.GetProperty("Selected")!;
            var charProp = askType.GetProperty("Character")!;
            var colourProp = askType.GetProperty("Colour")!;
            object charKind = Enum.Parse(kindProp.PropertyType, "Character");

            var askParam = Expression.Parameter(askType, "ask");
            var isChar = Expression.Equal(Expression.Property(askParam, kindProp), Expression.Constant(charKind, kindProp.PropertyType));
            var helper = typeof(EngineHooks).GetMethod(nameof(FilterMapMarker), BindingFlags.Public | BindingFlags.Static)!;
            var call = Expression.Call(
                helper,
                isChar,
                Expression.Property(askParam, selectedProp),
                Expression.Property(askParam, charProp),
                Expression.Property(askParam, colourProp));

            var compiled = Expression.Lambda(funcType, call, askParam).Compile();
            addMethod.Invoke(registration, [compiled]);
            FiefdomSystem.Context?.Log("world map marker filter active (hide town residents setting)");
        }
        catch (Exception e)
        {
            FiefdomSystem.Context?.Log($"could not bind map marker filter: {e.Message}");
        }
    }

    /// <summary>
    /// Host-thread map marker filter callback: hides unselected Fiefdom town residents, animals, and town slaves when the setting is on.
    /// Reads only settings and a volatile snapshot; never touches <see cref="World"/>.
    /// </summary>
    public static Vector4? FilterMapMarker(bool isCharacter, bool selected, CharacterId character, Vector4 colour)
    {
        if (isCharacter && !selected && FiefdomSettings.Current.HideSettlersOnMap)
        {
            var hidden = FiefdomSystem.MapHiddenCharacters;
            if (hidden.Count > 0 && hidden.Contains(character)) return null;
        }
        return colour;
    }

    static Type? GetOrBuildSlaveAccessType()
    {
        lock (s_emitLock)
        {
            if (s_slaveAccessChecked) return s_slaveAccessType;
            s_slaveAccessChecked = true;

            var simAsm = typeof(World).Assembly;
            var filterIface = simAsm.GetType("Meitou.Simulation.Carrying.IInventoryAccessFilter");
            var askType = simAsm.GetType("Meitou.Simulation.Carrying.InventoryAccessAsk");
            var accessType = simAsm.GetType("Meitou.Simulation.Carrying.InventoryAccess");
            if (filterIface is null || askType is null || accessType is null) return null;

            var ifaceMethod = filterIface.GetMethod("Access");
            var targetGetter = askType.GetProperty("Target")?.GetGetMethod();
            var accessGetter = askType.GetProperty("Access")?.GetGetMethod();
            var accessCtor = accessType.GetConstructor([typeof(bool), typeof(bool)]);
            var isSlaveMethod = typeof(FiefdomSystem).GetMethod(nameof(FiefdomSystem.IsTownSlave), BindingFlags.Public | BindingFlags.Static);
            if (ifaceMethod is null || targetGetter is null || accessGetter is null || accessCtor is null || isSlaveMethod is null)
                return null;

            var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Fiefdom.EngineHooks.Dynamic"), AssemblyBuilderAccess.Run);
            var modBuilder = asmBuilder.DefineDynamicModule("Main");
            var tb = modBuilder.DefineType(
                "Fiefdom.SlaveInventoryAccessSystem",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
                typeof(object),
                [typeof(ITickSystem), filterIface]);

            var ifaceParams = ifaceMethod.GetParameters();
            var paramTypes = Array.ConvertAll(ifaceParams, p => p.ParameterType);
            var reqMods = Array.ConvertAll(ifaceParams, p => p.GetRequiredCustomModifiers());
            var optMods = Array.ConvertAll(ifaceParams, p => p.GetOptionalCustomModifiers());

            var mb = tb.DefineMethod(
                "Access",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                CallingConventions.HasThis,
                accessType,
                null,
                null,
                paramTypes,
                reqMods,
                optMods);
            for (int i = 0; i < ifaceParams.Length; i++)
                mb.DefineParameter(i + 1, ifaceParams[i].Attributes, ifaceParams[i].Name);

            var il = mb.GetILGenerator();
            var notSlave = il.DefineLabel();

            // if (FiefdomSystem.IsTownSlave(world, ask.Target)) return new InventoryAccess(true, true);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, targetGetter);
            il.Emit(OpCodes.Call, isSlaveMethod);
            il.Emit(OpCodes.Brfalse_S, notSlave);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newobj, accessCtor);
            il.Emit(OpCodes.Ret);

            // return ask.Access;
            il.MarkLabel(notSlave);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, accessGetter);
            il.Emit(OpCodes.Ret);

            tb.DefineMethodOverride(mb, ifaceMethod);
            s_slaveAccessType = tb.CreateType();
            return s_slaveAccessType;
        }
    }
}
