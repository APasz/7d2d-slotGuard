using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SlotGuard;

internal static class InventoryPatches
{
    private static readonly MethodInfo IsEmpty = RequireMethod(typeof(ItemStack), nameof(ItemStack.IsEmpty), Type.EmptyTypes);
    private static InventoryAdapter Adapter => InventoryAdapter.Current;
    private static string CountSpaceMethod => Adapter.CountSpace.Name;

    internal static void Apply(Harmony harmony)
    {
        foreach ((MethodInfo original, MethodInfo transpiler) in Targets())
            harmony.Patch(original, transpiler: new HarmonyMethod(transpiler));
    }

    internal static IEnumerable<(MethodInfo Original, MethodInfo Transpiler)> Targets()
    {
        if (Adapter.Api == InventoryApi.Modern)
            yield return Target(RequireMethod(Adapter.GridType!, "AddItem", new[] { typeof(ItemStack), typeof(int) }), nameof(EmptySlots));
        else
            yield return Target(RequireMethod(typeof(Bag), nameof(Bag.AddItem), new[] { typeof(ItemStack) }), nameof(BagInsertion));
        if (Adapter.StorageType != null)
        {
            yield return Target(RequireMethod(Adapter.StorageType, "AddItem", new[] { typeof(ItemStack) }), nameof(EmptySlots));
            yield return Target(RequireMethod(Adapter.StorageType, "TryStackItem", new[] { typeof(int), typeof(ItemStack) }), nameof(Stacking));
        }
        yield return Target(RequireMethod(typeof(Bag), nameof(Bag.CanStack), new[] { typeof(ItemStack) }), nameof(EmptySlots));
        yield return Target(RequireMethod(typeof(Bag), nameof(Bag.CanTakeItem), new[] { typeof(ItemStack) }), nameof(EmptySlots));
        yield return Target(RequireMethod(typeof(Bag), nameof(Bag.CanStackNoEmpty), new[] { typeof(ItemStack) }), nameof(Stacking));
        yield return Target(RequireMethod(typeof(Bag), nameof(Bag.TryStackItem), new[] { typeof(int), typeof(ItemStack) }), nameof(Stacking));
        yield return Target(Adapter.CountSpace, nameof(EmptySlots));
        yield return Target(RequireMethod(typeof(XUiM_PlayerInventory), nameof(XUiM_PlayerInventory.AddItemsUsingPreferenceTracker), new[] { typeof(XUiC_ItemStackGrid), typeof(PreferenceTracker) }), nameof(EmptySlots));
        yield return Target(RequireMethod(typeof(XUiM_PlayerInventory), nameof(XUiM_PlayerInventory.CanSwapItems), new[] { typeof(ItemStack), typeof(ItemStack), typeof(int) }), nameof(SwapCapacity));
        yield return Target(RequireMethod(typeof(Quest), nameof(Quest.CanTurnInQuest), new[] { typeof(List<BaseReward>) }), nameof(QuestCapacity));
    }

    private static (MethodInfo Original, MethodInfo Transpiler) Target(MethodInfo original, string transpiler)
    {
        return (original, RequireMethod(typeof(InventoryPatches), transpiler, new[] { typeof(IEnumerable<CodeInstruction>), typeof(MethodBase) }));
    }

    internal static MethodInfo RequireMethod(Type type, string name, Type[] parameters)
    {
        return type.GetMethod(name, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null, parameters, null) ?? throw new MissingMethodException(type.FullName, name);
    }

    private static MethodInfo PolicyMethod(string name)
    {
        return typeof(SlotPolicy).GetMethod(name, BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeof(SlotPolicy).FullName, name);
    }

    private static CodeInstruction LoadOwner(CodeInstruction call, MethodBase original)
    {
        if (call.blocks.Count != 0) throw new InvalidOperationException($"Unsupported exception boundary at an inventory call in {original}.");
        return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(call);
    }

    internal static IEnumerable<CodeInstruction> BagInsertion(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var codes = instructions.ToList();
        MethodInfo nativeAdd = RequireMethod(typeof(ItemStack), nameof(ItemStack.AddToItemStackArray), new[] { typeof(ItemStack[]), typeof(ItemStack), typeof(int) });
        CodeInstruction[] matches = codes.Where(code => code.Calls(nativeAdd)).ToArray();
        Expect(original, matches.Length, 1);
        foreach (CodeInstruction code in codes)
        {
            if (!ReferenceEquals(code, matches[0]))
            {
                yield return code;
                continue;
            }
            yield return LoadOwner(code, original);
            yield return new CodeInstruction(OpCodes.Call, PolicyMethod(nameof(SlotPolicy.AddToBag)));
        }
    }

    internal static IEnumerable<CodeInstruction> EmptySlots(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        return RewriteEmptySlots(RewriteStackChecks(instructions.ToList(), original), original);
    }

    internal static IEnumerable<CodeInstruction> Stacking(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        return RewriteStackChecks(instructions.ToList(), original);
    }

    private static List<CodeInstruction> RewriteStackChecks(List<CodeInstruction> codes, MethodBase original)
    {
        string nativeName;
        string helper;
        if (original.DeclaringType == typeof(Bag))
        {
            helper = nameof(SlotPolicy.CanUseBagSlot);
            nativeName = original.Name switch
            {
                nameof(Bag.TryStackItem) => nameof(ItemStack.CanStackPartly),
                nameof(Bag.CanStack) => nameof(ItemStack.CanStackWith),
                _ => nameof(ItemStack.CanStackPartlyWith),
            };
        }
        else if (original.DeclaringType == Adapter.GridType)
        {
            nativeName = nameof(ItemStack.CanStackWith);
            helper = nameof(SlotPolicy.CanUseGridSlot);
        }
        else if (original.DeclaringType == Adapter.StorageType && original.Name == "TryStackItem")
        {
            nativeName = nameof(ItemStack.CanStackPartly);
            helper = nameof(SlotPolicy.CanUseStorageSlot);
        }
        else if (original.Name == CountSpaceMethod)
        {
            nativeName = nameof(ItemStack.CanStackWith);
            helper = nameof(SlotPolicy.CanUseBackpackSlot);
        }
        else return codes;

        int changed = 0;
        MethodInfo? native = null;
        DynamicMethod? replacement = null;
        var result = new List<CodeInstruction>();
        for (int i = 0; i < codes.Count; i++)
        {
            CodeInstruction code = codes[i];
            if ((code.opcode != OpCodes.Call && code.opcode != OpCodes.Callvirt)
                || code.operand is not MethodInfo method || method.DeclaringType != typeof(ItemStack) || method.Name != nativeName)
            {
                result.Add(code);
                continue;
            }
            int accessEnd = original.Name == CountSpaceMethod ? i - 1 : i - method.GetParameters().Length;
            if (!TryGetSlotIndex(codes, accessEnd, out CodeInstruction[]? index, out int collectionEnd))
                throw new InvalidOperationException($"Unsupported stacking destination in {original}.");
            if (original.Name == CountSpaceMethod && !IsBackpackCollection(codes, collectionEnd, original))
            {
                result.Add(code);
                continue;
            }
            result.Add(LoadOwner(code, original));
            result.AddRange(index!.Select(load => new CodeInstruction(load.opcode, load.operand)));
            if (native != null && native != method) throw new InvalidOperationException($"Ambiguous native stacking signature in {original}.");
            native = method;
            replacement ??= StackGuard.Create(method, PolicyMethod(helper), original.Name == CountSpaceMethod);
            result.Add(new CodeInstruction(OpCodes.Call, replacement));
            changed++;
        }
        Expect(original, changed, 1);
        return result;
    }

    private static List<CodeInstruction> RewriteEmptySlots(List<CodeInstruction> codes, MethodBase original)
    {
        string helper = original.DeclaringType == typeof(Bag) ? nameof(SlotPolicy.EmptyBagSlot)
            : original.DeclaringType == Adapter.GridType ? nameof(SlotPolicy.EmptyGridSlot)
            : original.DeclaringType == Adapter.StorageType ? nameof(SlotPolicy.EmptyStorageSlot)
            : original.Name == nameof(XUiM_PlayerInventory.CanSwapItems) ? nameof(SlotPolicy.EmptyCombinedInventorySlot)
            : nameof(SlotPolicy.EmptyBackpackSlot);

        var result = new List<CodeInstruction>();
        int changed = 0;
        for (int i = 0; i < codes.Count; i++)
        {
            CodeInstruction code = codes[i];
            if (!code.Calls(IsEmpty) || !TryGetSlotIndex(codes, i, out CodeInstruction[]? index, out int collectionEnd))
            {
                result.Add(code);
                continue;
            }
            if (original.DeclaringType == typeof(XUiM_PlayerInventory) && original.Name != nameof(XUiM_PlayerInventory.CanSwapItems)
                && !IsBackpackCollection(codes, collectionEnd, original))
            {
                result.Add(code);
                continue;
            }
            result.Add(LoadOwner(code, original));
            result.AddRange(index!.Select(load => new CodeInstruction(load.opcode, load.operand)));
            result.Add(new CodeInstruction(OpCodes.Call, PolicyMethod(helper)));
            changed++;
        }
        Expect(original, changed, 1);
        return result;
    }

    private static bool TryGetSlotIndex(IReadOnlyList<CodeInstruction> codes, int isEmptyIndex, out CodeInstruction[]? index, out int collectionEnd)
    {
        index = null;
        collectionEnd = -1;
        if (isEmptyIndex < 2) return false;
        int accessIndex = ResolveLocalProducer(codes, isEmptyIndex - 1);
        if (accessIndex < 1) return false;
        CodeInstruction access = codes[accessIndex];
        bool indexedRead = access.opcode == OpCodes.Ldelem_Ref
            || ((access.opcode == OpCodes.Call || access.opcode == OpCodes.Callvirt)
                && access.operand is MethodInfo method && (method.Name == "get_Item" || method.Name == "GetItem")
                && method.ReturnType == typeof(ItemStack) && method.GetParameters().Length == 1
                && method.GetParameters()[0].ParameterType == typeof(int));
        CodeInstruction load = codes[accessIndex - 1];
        if (!indexedRead) return false;
        if (load.IsLdloc()) index = new[] { load };
        else if (accessIndex >= 2 && load.opcode == OpCodes.Ldfld && load.operand is FieldInfo field
            && field.FieldType == typeof(int) && codes[accessIndex - 2].IsLdloc())
            index = new[] { codes[accessIndex - 2], load };
        else return false;
        collectionEnd = accessIndex - index.Length - 1;
        return collectionEnd >= 0;
    }

    private static int ResolveLocalProducer(IReadOnlyList<CodeInstruction> codes, int end)
    {
        while (end >= 0 && codes[end].IsLdloc())
        {
            int local = LocalIndex(codes[end]);
            int store = end - 1;
            while (store >= 0 && (!codes[store].IsStloc() || LocalIndex(codes[store]) != local)) store--;
            end = store - 1;
        }
        return end;
    }

    /// <summary>Identifies ownership without relying on stack identity or loop order.</summary>
    private static bool IsBackpackCollection(IReadOnlyList<CodeInstruction> codes, int end, MethodBase original)
    {
        end = ResolveLocalProducer(codes, end);
        if (end >= 0)
        {
            CodeInstruction source = codes[end];
            if ((source.opcode == OpCodes.Call || source.opcode == OpCodes.Callvirt) && source.operand is MethodInfo method
                && !method.IsStatic && method.GetParameters().Length == 0 && (method.Name == "GetSlots" || method.Name == "get_ItemGrid"))
            {
                if (method.DeclaringType == typeof(Bag)) return true;
                if (method.DeclaringType == typeof(Inventory)) return false;
            }
            if (source.opcode == OpCodes.Ldfld && source.operand is FieldInfo field && field.FieldType == typeof(Inventory)) return false;
        }
        throw new InvalidOperationException($"Unsupported inventory collection in {original}.");
    }

    internal static IEnumerable<CodeInstruction> SwapCapacity(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var codes = instructions.ToList();
        int empty = codes.FindIndex(code => code.Calls(IsEmpty));
        if (empty < 0 || !TryGetSlotIndex(codes, empty, out CodeInstruction[]? slotIndex, out _)
            || empty + 5 >= codes.Count || codes[empty + 1].opcode.FlowControl != FlowControl.Cond_Branch
            || !codes[empty + 2].IsLdloc() || !codes[empty + 3].IsLdloc()
            || codes[empty + 4].opcode != OpCodes.Sub || !codes[empty + 5].IsStloc())
        {
            throw new InvalidOperationException($"Unsupported consumed-slot capacity calculation in {original}.");
        }

        int remaining = LocalIndex(codes[empty + 2]);
        int capacity = LocalIndex(codes[empty + 3]);
        var subtractions = new List<int>();
        for (int i = 2; i + 1 < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Sub && codes[i - 2].IsLdloc() && codes[i - 1].IsLdloc()
                && codes[i + 1].IsStloc() && LocalIndex(codes[i - 2]) == remaining
                && LocalIndex(codes[i - 1]) == capacity && LocalIndex(codes[i + 1]) == remaining)
            {
                subtractions.Add(i);
            }
        }
        Expect(original, subtractions.Count, 2);
        int insertion = subtractions[0];
        if (codes[insertion].labels.Count != 0 || codes[insertion].blocks.Count != 0)
            throw new InvalidOperationException($"Unexpected branch into consumed-slot calculation in {original}.");
        var guard = new List<CodeInstruction> { new CodeInstruction(OpCodes.Ldarg_0) };
        guard.AddRange(slotIndex!.Select(load => new CodeInstruction(load.opcode, load.operand)));
        guard.Add(new CodeInstruction(OpCodes.Call, PolicyMethod(nameof(SlotPolicy.FreedSlotCapacity))));
        codes.InsertRange(insertion, guard);
        MethodInfo snapshot = RequireMethod(typeof(XUiM_PlayerInventory), nameof(XUiM_PlayerInventory.GetAllItemStacks), Type.EmptyTypes);
        int snapshotAt = codes.FindIndex(code => code.Calls(snapshot));
        Expect(original, codes.Count(code => code.Calls(snapshot)), 1);
        codes.Insert(snapshotAt + 1, new CodeInstruction(OpCodes.Call, PolicyMethod(nameof(SlotPolicy.NormalizeSwapSnapshot))));
        return RewriteEmptySlots(codes, original);
    }

    private static int LocalIndex(CodeInstruction instruction)
    {
        if (instruction.opcode == OpCodes.Ldloc_0 || instruction.opcode == OpCodes.Stloc_0) return 0;
        if (instruction.opcode == OpCodes.Ldloc_1 || instruction.opcode == OpCodes.Stloc_1) return 1;
        if (instruction.opcode == OpCodes.Ldloc_2 || instruction.opcode == OpCodes.Stloc_2) return 2;
        if (instruction.opcode == OpCodes.Ldloc_3 || instruction.opcode == OpCodes.Stloc_3) return 3;
        int index = instruction.operand switch
        {
            LocalBuilder local => local.LocalIndex,
            LocalVariableInfo local => local.LocalIndex,
            byte value => value,
            ushort value => value,
            short value => value,
            int value => value,
            _ => throw new InvalidOperationException($"Unsupported local-variable instruction: {instruction}."),
        };
        return index >= 0 ? index : throw new InvalidOperationException($"Negative local-variable index: {instruction}.");
    }

    internal static IEnumerable<CodeInstruction> QuestCapacity(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var codes = instructions.ToList();
        MethodInfo clone = Adapter.QuestSnapshot;
        int expected = Adapter.Api == InventoryApi.Modern ? 2 : 1;
        Expect(original, codes.Count(code => code.Calls(clone)), expected);
        int backpackSnapshot = -1;
        int backpackCount = 0;
        for (int i = 0; i < codes.Count; i++)
        {
            CodeInstruction code = codes[i];
            if (!code.Calls(clone) || (Adapter.Api == InventoryApi.Modern && !IsBackpackCollection(codes, i - 1, original))) continue;
            if (code.blocks.Count != 0) throw new InvalidOperationException($"Unsupported exception boundary at a quest snapshot in {original}.");
            backpackSnapshot = i;
            backpackCount++;
        }
        Expect(original, backpackCount, 1);
        codes.InsertRange(backpackSnapshot + 1, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call, PolicyMethod(nameof(SlotPolicy.FilterQuestBackpack))),
        });
        return codes;
    }

    private static void Expect(MethodBase original, int found, int expected)
    {
        if (found != expected) throw new InvalidOperationException($"Unsupported inventory code in {original}: expected {expected} patch sites, found {found}.");
    }
}
