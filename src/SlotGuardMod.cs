using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SlotGuard;

public sealed class SlotGuardMod : IModApi
{
    private static readonly Action<string> WriteError = BindErrorLogger(typeof(Log));

    public void InitMod(Mod _modInstance)
    {
        if (GameManager.IsDedicatedServer)
        {
            Log.Out("[SlotGuard] Client inventory mod; skipping dedicated server.");
            return;
        }

        var harmony = new Harmony("apasz.SlotGuard");
        try
        {
            SlotPolicy.Scope = ModSettings.Load(_modInstance.Path);
            InventoryPatches.Apply(harmony);
            Log.Out($"[SlotGuard] Enabled ({InventoryAdapter.Current.Api}): {SlotPolicy.Scope}. Empty locked slots are reserved; top-ups and manual placement are allowed.");
        }
        catch (Exception exception)
        {
            try
            {
                harmony.UnpatchSelf();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("SlotGuard initialisation and patch cleanup both failed.", exception, rollbackException);
            }
            WriteError($"[SlotGuard] Could not enable the mod: {exception}");
            throw;
        }
    }

    internal static Action<string> BindErrorLogger(Type logType)
    {
        MethodInfo[] matches = logType.GetMethods(BindingFlags.Static | BindingFlags.Public).Where(method =>
        {
            if (method.Name != "Error" || method.ReturnType != typeof(void) || method.ContainsGenericParameters) return false;
            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Length > 0 && parameters[0].ParameterType == typeof(string)
                && parameters.Skip(1).All(parameter => parameter.IsOptional && parameter.DefaultValue == null
                    && !parameter.ParameterType.IsByRef && !parameter.ParameterType.IsPointer
                    && (!parameter.ParameterType.IsValueType || Nullable.GetUnderlyingType(parameter.ParameterType) != null));
        }).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException($"Expected one supported {logType.FullName}.Error overload accepting a message and optional null arguments.");

        // Newer games add optional arguments; bind their defaults without embedding that signature.
        var logger = new DynamicMethod("SlotGuard_LogError", typeof(void), new[] { typeof(string) }, typeof(SlotGuardMod).Module, skipVisibility: true);
        ILGenerator code = logger.GetILGenerator();
        code.Emit(OpCodes.Ldarg_0);
        foreach (ParameterInfo parameter in matches[0].GetParameters().Skip(1))
        {
            if (parameter.ParameterType.IsValueType)
            {
                LocalBuilder value = code.DeclareLocal(parameter.ParameterType);
                code.Emit(OpCodes.Ldloca, value);
                code.Emit(OpCodes.Initobj, parameter.ParameterType);
                code.Emit(OpCodes.Ldloc, value);
            }
            else code.Emit(OpCodes.Ldnull);
        }
        code.Emit(OpCodes.Call, matches[0]);
        code.Emit(OpCodes.Ret);
        return (Action<string>)logger.CreateDelegate(typeof(Action<string>));
    }
}
