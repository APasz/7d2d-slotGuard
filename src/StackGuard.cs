using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace SlotGuard;

/// <summary>Preserves the native stacking signature, including version-specific out parameters.</summary>
internal static class StackGuard
{
    internal static DynamicMethod Create(MethodInfo native, MethodInfo canUseSlot, bool destinationIsArgument)
    {
        ParameterInfo[] parameters = native.GetParameters();
        Type[] nativeTypes = parameters.Select(parameter => parameter.ParameterType).ToArray();
        bool supported = native.Name switch
        {
            nameof(ItemStack.CanStackWith) => nativeTypes.SequenceEqual(new[] { typeof(ItemStack), typeof(bool) }),
            nameof(ItemStack.CanStackPartly) => nativeTypes.SequenceEqual(new[] { typeof(int).MakeByRefType() }) && !parameters[0].IsOut,
            nameof(ItemStack.CanStackPartlyWith) => nativeTypes.SequenceEqual(new[] { typeof(ItemStack) })
                || (nativeTypes.SequenceEqual(new[] { typeof(ItemStack), typeof(int).MakeByRefType() }) && parameters[1].IsOut),
            _ => false,
        };
        if (!supported || native.IsStatic || native.ContainsGenericParameters || native.DeclaringType != typeof(ItemStack)
            || native.ReturnType != typeof(bool) || (destinationIsArgument && native.Name != nameof(ItemStack.CanStackWith)))
            throw new InvalidOperationException($"Unsupported native stacking signature: {native}.");

        ParameterInfo[] guard = canUseSlot.GetParameters();
        if (!canUseSlot.IsStatic || canUseSlot.ReturnType != typeof(bool) || guard.Length != 3
            || guard[0].ParameterType != typeof(ItemStack) || !guard[1].ParameterType.IsClass || guard[2].ParameterType != typeof(int))
            throw new InvalidOperationException($"Unsupported slot guard signature: {canUseSlot}.");
        Type[] signature = new[] { typeof(ItemStack) }.Concat(nativeTypes).Concat(new[] { guard[1].ParameterType, typeof(int) }).ToArray();
        var replacement = new DynamicMethod("SlotGuard_" + native.Name, typeof(bool), signature, typeof(StackGuard).Module, skipVisibility: true);
        ILGenerator code = replacement.GetILGenerator();
        Label allowed = code.DefineLabel();
        code.Emit(OpCodes.Ldarg, (short)(destinationIsArgument ? 1 : 0));
        code.Emit(OpCodes.Ldarg, (short)(signature.Length - 2));
        code.Emit(OpCodes.Ldarg, (short)(signature.Length - 1));
        code.Emit(OpCodes.Call, canUseSlot);
        code.Emit(OpCodes.Brtrue, allowed);
        for (int i = 0; i < parameters.Length; i++)
        {
            if (!parameters[i].IsOut) continue;
            code.Emit(OpCodes.Ldarg, (short)(i + 1));
            code.Emit(OpCodes.Ldc_I4_0);
            code.Emit(OpCodes.Stind_I4);
        }
        code.Emit(OpCodes.Ldc_I4_0);
        code.Emit(OpCodes.Ret);
        code.MarkLabel(allowed);
        for (int i = 0; i <= parameters.Length; i++) code.Emit(OpCodes.Ldarg, (short)i);
        code.Emit(OpCodes.Callvirt, native);
        code.Emit(OpCodes.Ret);
        return replacement;
    }
}
