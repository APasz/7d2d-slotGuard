using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;
using System.Xml;
using SlotGuard;
#if GAME_MODERN
using Storage = TEFeatureStorage;
#elif !GAME_V14
using Storage = TileEntityLootContainer;
#endif

internal static class InventoryChecks
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Run()
    {
        var methods = new Dictionary<(Type Owner, string Name), Delegate>();
        int compiled = 0;
        foreach ((MethodInfo original, MethodInfo transpiler) in InventoryPatches.Targets())
        {
            methods.Add((original.DeclaringType!, original.Name), MethodCompiler.Compile(original, transpiler));
            Console.WriteLine($"PASS compiled actual {original.DeclaringType!.Name}.{original.Name}");
            compiled++;
        }
#if GAME_V14
        const InventoryApi expectedApi = InventoryApi.Legacy14;
        const int expectedTargets = 9;
#elif GAME_MODERN
        const InventoryApi expectedApi = InventoryApi.Modern;
        const int expectedTargets = 11;
#else
        const InventoryApi expectedApi = InventoryApi.Legacy26;
        const int expectedTargets = 11;
#endif
        Assert(InventoryAdapter.Current.Api == expectedApi, "Wrong runtime adapter selected.");
        Assert(compiled == expectedTargets, "Missing inventory patch targets.");
        Type[] productionTypes = typeof(SlotGuardMod).Assembly.GetTypes();
        Assert(productionTypes.Length > 0, "Production assembly has no types.");
        RuntimeHelpers.RunClassConstructor(typeof(SlotGuardMod).TypeHandle);
        foreach (MethodInfo method in productionTypes.SelectMany(type => type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)))
        {
            if (!method.ContainsGenericParameters && method.GetMethodBody() != null) RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }
        Console.WriteLine($"PASS all production types and non-generic method signatures ({expectedApi})");
        CheckSettings();
        CheckUnsupportedShape();
#if GAME_MODERN
        CheckQuestSnapshotOwnership();
#endif
        CheckSlots(methods);
#if !GAME_MODERN
        CheckBagInsertionSafety((Func<Bag, ItemStack, bool>)methods[(typeof(Bag), nameof(Bag.AddItem))]);
#endif
        CheckRuntimeBindings(methods);
        CheckCapacity(methods);
    }

    private static void CheckSlots(IReadOnlyDictionary<(Type Owner, string Name), Delegate> methods)
    {
        var itemClass = Blank<ItemClass>();
        itemClass.Stacknumber = new DataItem<int>(100);
        var itemClasses = new ItemClass[102];
        itemClasses[100] = itemClass;
        itemClasses[101] = itemClass;
        Field(typeof(ItemClass), "list").SetValue(null, itemClasses);
#if GAME_MODERN
        Field(typeof(ItemClass), "MaxStackSizeModifier").SetValue(null, 1f);
#endif
        var player = Blank<EntityPlayerLocal>();
        var slots = new[] { Stack(0, 0), Stack(0, 0), Stack(100, 7) };
        Bag bag = MakeBag(player, slots, new[] { true, false, true });
        player.bag = bag;
        var inventory = Blank<XUiM_PlayerInventory>();
        Field(typeof(XUiM_PlayerInventory), "backpack").SetValue(inventory, bag);

        SlotPolicy.Scope = ProtectionScope.Both;
        Assert(!SlotPolicy.EmptyBagSlot(slots[0], bag, 0), "Empty locked backpack slot is available.");
        Assert(SlotPolicy.EmptyBagSlot(slots[1], bag, 1), "Unlocked backpack slot is unavailable.");
        Assert(!SlotPolicy.EmptyBagSlot(slots[2], bag, 2), "Occupied slot was reported empty.");
        Assert(!SlotPolicy.EmptyBackpackSlot(slots[0], inventory, 0), "Capacity check includes a locked backpack slot.");
        Assert(!SlotPolicy.EmptyBackpackSlot(Stack(0, 0), inventory, 0), "A cloned backpack stack bypassed its lock.");
        Assert(SlotPolicy.FreedSlotCapacity(100, inventory, 0) == 0, "Consuming the final item would free a protected destination.");
        Assert(SlotPolicy.FreedSlotCapacity(100, inventory, slots.Length) == 100, "Backpack locks suppress hotbar capacity.");

        var remote = Blank<EntityPlayer>();
        Bag remoteBag = MakeBag(remote, new[] { Stack(0, 0) }, new[] { true });
        Assert(SlotPolicy.EmptyBagSlot(BackpackSlot(remoteBag, 0), remoteBag, 0), "Host setting affects a remote player's backpack.");
        Bag vehicleBag = MakeBag(Blank<EntityVehicle>(), new[] { Stack(0, 0) }, new[] { true });
        Assert(!SlotPolicy.EmptyBagSlot(BackpackSlot(vehicleBag, 0), vehicleBag, 0), "Vehicle locks are ignored in Both mode.");
        SlotPolicy.Scope = ProtectionScope.BackpackOnly;
        Assert(SlotPolicy.EmptyBagSlot(BackpackSlot(vehicleBag, 0), vehicleBag, 0), "BackpackOnly protects vehicle slots.");
        SlotPolicy.Scope = ProtectionScope.ContainersAndVehiclesOnly;
        Assert(SlotPolicy.EmptyBagSlot(slots[0], bag, 0), "Containers-only mode protects backpack slots.");
        SlotPolicy.Scope = ProtectionScope.Both;

        var quest = Blank<Quest>();
        quest.OwnerJournal = Blank<QuestJournal>();
        quest.OwnerJournal.OwnerPlayer = player;
        ItemStack[] snapshot = { Stack(0, 0), Stack(0, 0), Stack(100, 7) };
        ItemStack[] filtered = SlotPolicy.FilterQuestBackpack(snapshot, quest);
        Assert(filtered.Length == 2 && ReferenceEquals(filtered[0], snapshot[1]) && ReferenceEquals(filtered[1], snapshot[2]), "Quest capacity does not preserve top-ups while excluding reserved empty slots.");
        Assert(snapshot.Length == 3 && snapshot[0].IsEmpty(), "Quest capacity changed the original inventory snapshot.");

        var incoming = Stack(100, 3);
#if GAME_MODERN
        var insert = (Func<ItemStackGrid, ItemStack, int, int>)methods[(typeof(ItemStackGrid), nameof(ItemStackGrid.AddItem))];
        Assert(insert(bag.ItemGrid, incoming, -1) == 2, "Locked existing stack did not accept a top-up.");
#else
        var insert = (Func<Bag, ItemStack, bool>)methods[(typeof(Bag), nameof(Bag.AddItem))];
        int notifications = 0;
        bag.OnBackpackItemsChangedInternal += () => notifications++;
        Assert(insert(bag, incoming), "Locked existing stack did not accept a top-up.");
        Assert(notifications == 1, "Native backpack change notification was lost or duplicated.");
#endif
        Assert(slots[2].count == 10 && incoming.count == 0 && slots[0].IsEmpty(), "Top-up lost or duplicated items, or filled a reserved slot.");

        var freshSlots = new[] { Stack(0, 0), Stack(0, 0) };
        Bag freshBag = MakeBag(player, freshSlots, new[] { true, false });
        incoming = Stack(100, 4);
#if GAME_MODERN
        Assert(insert(freshBag.ItemGrid, incoming, -1) == 1, "Insertion selected the reserved destination.");
#else
        Assert(insert(freshBag, incoming), "Insertion into the available slot failed.");
#endif
        Assert(freshSlots[0].IsEmpty() && freshSlots[1].count == 4 && incoming.count == 4, "Insertion filled the wrong destination or changed the source count.");
#if !GAME_MODERN
        Assert(ReferenceEquals(freshSlots[1], incoming), "Insertion changed the native source-reference semantics.");
#endif

        Bag fullBag = MakeBag(player, new[] { Stack(0, 0) }, new[] { true });
        incoming = Stack(100, 4);
#if GAME_MODERN
        Assert(insert(fullBag.ItemGrid, incoming, -1) == -1, "Insertion accepted a fully reserved inventory.");
#else
        Assert(!insert(fullBag, incoming), "Insertion accepted a fully reserved inventory.");
#endif
        Assert(incoming.count == 4 && BackpackSlot(fullBag, 0).IsEmpty(), "Rejected insertion lost or duplicated items.");
        var canStack = (Func<Bag, ItemStack, bool>)methods[(typeof(Bag), nameof(Bag.CanStack))];
        var canTake = (Func<Bag, ItemStack, bool>)methods[(typeof(Bag), nameof(Bag.CanTakeItem))];
        Assert(!canStack(fullBag, incoming) && !canTake(fullBag, incoming), "Capacity checks count reserved empty slots.");

        Bag staleBag = MakeBag(player, new[] { Stack(100, 0) }, new[] { true });
        var tryStack = (Func<Bag, int, ItemStack, (bool AnyMoved, bool AllMoved)>)methods[(typeof(Bag), nameof(Bag.TryStackItem))];
        incoming = Stack(100, 4);
        Assert(tryStack(staleBag, 0, incoming) == (false, false), "Stacking refilled an empty locked slot retaining an old item type.");
        Assert(!canStack(staleBag, incoming) && !canTake(staleBag, incoming), "Capacity checks include an empty locked slot retaining an old type.");
        Assert(!((Func<Bag, ItemStack, bool>)methods[(typeof(Bag), nameof(Bag.CanStackNoEmpty))])(staleBag, incoming), "Top-up capacity counts an empty locked slot.");
#if GAME_MODERN
        Assert(insert(staleBag.ItemGrid, incoming, -1) == -1, "Grid insertion refilled an empty locked slot retaining an old type.");
#else
        Assert(!insert(staleBag, incoming), "Bag insertion refilled an empty locked slot retaining an old type.");
#endif
        Assert(incoming.count == 4 && BackpackSlot(staleBag, 0).count == 0, "Rejected stale-slot insertion changed item counts.");
        ItemStack stale = Stack(100, 0);
        var swapSnapshot = new List<ItemStack> { stale, slots[2] };
        SlotPolicy.NormalizeSwapSnapshot(swapSnapshot);
        Assert(swapSnapshot[0].itemValue.IsEmpty() && !ReferenceEquals(swapSnapshot[0], stale)
            && stale.itemValue.type == 100 && ReferenceEquals(swapSnapshot[1], slots[2]), "Consumption simulation mutated live stacks or changed occupied entries.");

        Assert(!InventoryPatches.Targets().Any(target => target.Original.Name == "SetSlot" || target.Original.Name == "UpdateSlot" || target.Original.Name == "SetItem"), "Manual placement or network updates were intercepted.");
        CheckAllocations(bag, slots[0]);
        Console.WriteLine("PASS actual insertion, top-ups, rejection, capacity, quest snapshots, modes and remote-player isolation");
    }

#if !GAME_MODERN
    private static void CheckBagInsertionSafety(Func<Bag, ItemStack, bool> insert)
    {
        ItemStack resident = Stack(100, 7);
        CheckRejectedBagInsertion<ArgumentException>(insert, new[] { resident }, resident);
        resident = Stack(100, 100);
        CheckRejectedBagInsertion<ArgumentException>(insert, new[] { Stack(0, 0), resident }, resident);
        resident = Stack(100, 3);
        CheckRejectedBagInsertion<ArgumentException>(insert, new[] { Stack(100, 7), resident }, resident);

        CheckRejectedBagInsertion<ArgumentOutOfRangeException>(insert, new[] { Stack(100, 7), Stack(0, 0) }, Stack(100, -3));
        CheckRejectedBagInsertion<ArgumentOutOfRangeException>(insert, Array.Empty<ItemStack>(), Stack(100, -1));
        CheckRejectedBagInsertion<ArgumentException>(insert, new[] { Stack(100, 7), Stack(101, -1) }, Stack(100, 3));
        CheckRejectedBagInsertion<ArgumentException>(insert, new[] { Stack(100, 7), null! }, Stack(100, 3));
        CheckRejectedBagInsertion<OverflowException>(insert, new[] { Stack(100, 7), Stack(0, 0) }, Stack(100, int.MaxValue));
        CheckRejectedBagInsertion<OverflowException>(insert, new[] { Stack(100, int.MaxValue) }, Stack(100, 1));

        var slots = new[] { Stack(0, 0) };
        Bag bag = MakeBag(Blank<EntityPlayerLocal>(), slots, new[] { false });
        ItemStack incoming = Stack(100, 3);
        AssertThrows<ArgumentNullException>(() => SlotPolicy.AddToBag(null!, incoming, -1, bag));
        AssertThrows<ArgumentNullException>(() => SlotPolicy.AddToBag(slots, null!, -1, bag));
        AssertThrows<ArgumentNullException>(() => SlotPolicy.AddToBag(slots, incoming, -1, null!));
        Assert(slots[0].IsEmpty() && incoming.count == 3, "Invalid insertion arguments changed item counts.");
        Console.WriteLine("PASS bag insertion rejects aliases, negative counts, overflow and nulls without mutation or notifications");
    }

    private static void CheckRejectedBagInsertion<TException>(Func<Bag, ItemStack, bool> insert, ItemStack[] slots, ItemStack incoming)
        where TException : Exception
    {
        ItemStack[] originalSlots = (ItemStack[])slots.Clone();
        int?[] originalCounts = slots.Select(slot => slot?.count).ToArray();
        int incomingCount = incoming.count;
        Bag bag = MakeBag(Blank<EntityPlayerLocal>(), slots, new bool[slots.Length]);
        int notifications = 0;
        bag.OnBackpackItemsChangedInternal += () => notifications++;

        AssertThrows<TException>(() => insert(bag, incoming));
        Assert(incoming.count == incomingCount && notifications == 0, "Invalid insertion consumed items or notified a change.");
        for (int i = 0; i < slots.Length; i++)
        {
            Assert(ReferenceEquals(slots[i], originalSlots[i]) && slots[i]?.count == originalCounts[i],
                $"Invalid insertion changed bag slot {i}.");
        }
    }

    private static void AssertThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
#endif

    private delegate bool PartialStack(ItemStack slot, ref int count, Bag bag, int index);
#if GAME_MODERN
    private delegate bool PartialWithCount(ItemStack slot, ItemStack incoming, out int count, Bag bag, int index);
#endif

    private static void CheckRuntimeBindings(IReadOnlyDictionary<(Type Owner, string Name), Delegate> methods)
    {
        var player = Blank<EntityPlayerLocal>();
        Bag bag = MakeBag(player, new[] { Stack(100, 0), Stack(100, 98) }, new[] { true, true });
        ItemStack stale = BackpackSlot(bag, 0);
        ItemStack occupied = BackpackSlot(bag, 1);
        MethodInfo predicate = InventoryPatches.RequireMethod(typeof(SlotPolicy), nameof(SlotPolicy.CanUseBagSlot), new[] { typeof(ItemStack), typeof(Bag), typeof(int) });
        MethodInfo native = InventoryPatches.RequireMethod(typeof(ItemStack), nameof(ItemStack.CanStackPartly), new[] { typeof(int).MakeByRefType() });
        var partial = (PartialStack)StackGuard.Create(native, predicate, destinationIsArgument: false).CreateDelegate(typeof(PartialStack));
        int count = 4;
        Assert(!partial(stale, ref count, bag, 0) && count == 4, "A blocked guard changed a ref count.");
        Assert(partial(occupied, ref count, bag, 1) && count == 2, "Native partial-stack capacity changed.");
        var incoming = Stack(100, 4);
#if GAME_MODERN
        native = InventoryPatches.RequireMethod(typeof(ItemStack), nameof(ItemStack.CanStackPartlyWith), new[] { typeof(ItemStack), typeof(int).MakeByRefType() });
        var partialWith = (PartialWithCount)StackGuard.Create(native, predicate, destinationIsArgument: false).CreateDelegate(typeof(PartialWithCount));
        Assert(!partialWith(stale, incoming, out count, bag, 0) && count == 0, "A blocked guard did not initialise its out count.");
        Assert(partialWith(occupied, incoming, out count, bag, 1) && count == 2, "Native out-count stacking changed.");
#else
        native = InventoryPatches.RequireMethod(typeof(ItemStack), nameof(ItemStack.CanStackPartlyWith), new[] { typeof(ItemStack) });
        var partialWith = (Func<ItemStack, ItemStack, Bag, int, bool>)StackGuard.Create(native, predicate, destinationIsArgument: false).CreateDelegate(typeof(Func<ItemStack, ItemStack, Bag, int, bool>));
        Assert(!partialWith(stale, incoming, bag, 0) && partialWith(occupied, incoming, bag, 1), "Native partial stacking changed.");
#endif
        InventoryAdapter adapter = InventoryAdapter.Current;
        adapter.SetStackCount(incoming, 9);
        Assert(adapter.StackCount(incoming) == 9 && incoming.count == 9 && ReferenceEquals(adapter.StackValue(incoming), incoming.itemValue), "Stack field/property binding changed values.");
        Bag shortLocks = MakeBag(player, new[] { Stack(0, 0), Stack(0, 0) }, new[] { true });
        Assert(SlotPolicy.EmptyBagSlot(BackpackSlot(shortLocks, 1), shortLocks, 1), "Short lock masks reserve missing entries.");
#if GAME_MODERN
        Field(typeof(ItemStackGrid), "slotLocks").SetValue(shortLocks.ItemGrid, null);
        var container = Blank<TEFeatureStorage>();
        var containerGrid = MakeGrid(container, new[] { Stack(100, 0), Stack(0, 0) }, new[] { true, true }, XUiC_ItemStack.StackLocationTypes.LootContainer);
        Field(typeof(TEFeatureStorage), "itemGrid").SetValue(container, containerGrid);
        foreach (XUiC_ItemStack.StackLocationTypes location in new[] { XUiC_ItemStack.StackLocationTypes.ToolBelt, XUiC_ItemStack.StackLocationTypes.Workstation })
        {
            ItemStackGrid other = MakeGrid(player, new[] { Stack(0, 0) }, new[] { true }, location);
            Assert(SlotPolicy.EmptyGridSlot(other[0], other, 0), $"Runtime location {location} was protected.");
        }
        ItemStack[] containerSlots = { containerGrid[0], containerGrid[1] };
#elif !GAME_V14
        shortLocks.LockedSlots = null;
        var container = Blank<TileEntityLootContainer>();
        var containerSlots = new[] { Stack(100, 0), Stack(0, 0) };
        Field(typeof(TileEntityLootContainer), "itemsArr").SetValue(container, containerSlots);
        container.SlotLocks = Locks(new[] { true, true });
#else
        shortLocks.LockedSlots = null;
#endif
        Assert(SlotPolicy.EmptyBagSlot(BackpackSlot(shortLocks, 0), shortLocks, 0), "Null lock masks reserve slots.");
#if !GAME_V14
        Assert(!SlotPolicy.EmptyStorageSlot(containerSlots[0], container, 0), "Container lock was ignored.");
        SlotPolicy.Scope = ProtectionScope.BackpackOnly;
        Assert(SlotPolicy.EmptyStorageSlot(containerSlots[0], container, 0), "BackpackOnly protects container slots.");
        SlotPolicy.Scope = ProtectionScope.Both;
        var add = (Func<Storage, ItemStack, bool>)methods[(container.GetType(), "AddItem")];
        Assert(!add(container, incoming), "Actual storage insertion filled an empty locked slot.");
        var tryStackStorage = (Func<Storage, int, ItemStack, (bool AnyMoved, bool AllMoved)>)methods[(container.GetType(), "TryStackItem")];
        Assert(tryStackStorage(container, 0, incoming) == (false, false), "Actual storage stacking refilled a stale empty locked slot.");
        Assert(incoming.count == 9 && containerSlots.All(slot => slot.count == 0), "Storage rejection changed item counts.");
#endif
        Console.WriteLine("PASS runtime field/property bindings, ref/out stacking, lock masks and storage rejection");
    }

    private static void CheckCapacity(IReadOnlyDictionary<(Type Owner, string Name), Delegate> methods)
    {
        var player = Blank<EntityPlayerLocal>();
        ItemStack shared = Stack(100, 0);
        Bag bag = MakeBag(player, new[] { shared }, new[] { true });
        var hotbar = Enumerable.Range(0, 21).Select(_ => Stack(101, 100)).ToArray();
        hotbar[0] = shared;
        XUiM_PlayerInventory inventory = MakeInventory(player, bag, hotbar);
        int available = CountSpace(methods, inventory, Stack(100, 1).itemValue);
        Assert(available == 100, $"Shared empty stack references hid usable hotbar capacity: {available}.");

        ItemStack[] fullHotbar = Enumerable.Range(0, 21).Select(_ => Stack(101, 100)).ToArray();
        bag = MakeBag(player, new[] { Stack(100, 1) }, new[] { true });
        inventory = MakeInventory(player, bag, fullHotbar);
        var swap = (Func<XUiM_PlayerInventory, ItemStack, ItemStack, int, bool>)methods[(typeof(XUiM_PlayerInventory), nameof(XUiM_PlayerInventory.CanSwapItems))];
        Assert(!swap(inventory, Stack(100, 1), Stack(101, 1), 0), "Actual consumption capacity freed an empty locked destination.");
        Assert(BackpackSlot(bag, 0).count == 1 && fullHotbar.All(stack => stack.count == 100), "Capacity simulation changed live item counts.");
        SlotPolicy.Scope = ProtectionScope.ContainersAndVehiclesOnly;
        Assert(swap(inventory, Stack(100, 1), Stack(101, 1), 0), "Disabled backpack protection still restricted consumption capacity.");
        SlotPolicy.Scope = ProtectionScope.Both;
        bag = MakeBag(player, new[] { Stack(100, 7) }, new[] { true });
        inventory = MakeInventory(player, bag, fullHotbar);
        Assert(swap(inventory, Stack(101, 1), Stack(100, 1), -1), "Actual consumption capacity rejected an occupied locked top-up.");
        available = CountSpace(methods, inventory, Stack(100, 1).itemValue);
        Assert(available == 93, $"Actual capacity miscounted occupied locked top-ups: {available}.");
        Console.WriteLine("PASS actual capacity, consumption simulation and shared-stack hotbar fallback");
    }

    private static int CountSpace(IReadOnlyDictionary<(Type Owner, string Name), Delegate> methods, XUiM_PlayerInventory inventory, ItemValue item)
    {
        Delegate method = methods[(typeof(XUiM_PlayerInventory), InventoryAdapter.Current.CountSpace.Name)];
#if GAME_V14
        return ((Func<XUiM_PlayerInventory, ItemValue, int>)method)(inventory, item);
#else
        return ((Func<XUiM_PlayerInventory, ItemValue, bool, int>)method)(inventory, item, true);
#endif
    }

    private static XUiM_PlayerInventory MakeInventory(EntityPlayerLocal player, Bag bag, ItemStack[] hotbar)
    {
        var toolbelt = Blank<Inventory>();
#if GAME_MODERN
        Field(typeof(Inventory), "<ItemGrid>k__BackingField").SetValue(toolbelt, MakeGrid(player, hotbar, Array.Empty<bool>(), XUiC_ItemStack.StackLocationTypes.ToolBelt));
#else
        ItemInventoryData[] slots = hotbar.Select(stack =>
        {
            var data = Blank<ItemInventoryData>();
            data.itemStack = stack;
            return data;
        }).ToArray();
        Field(typeof(Inventory), "slots").SetValue(toolbelt, slots);
#endif
        var inventory = Blank<XUiM_PlayerInventory>();
        Field(typeof(XUiM_PlayerInventory), "backpack").SetValue(inventory, bag);
        Field(typeof(XUiM_PlayerInventory), "toolbelt").SetValue(inventory, toolbelt);
        return inventory;
    }

#if GAME_MODERN
    private static void CheckQuestSnapshotOwnership()
    {
        MethodInfo original = InventoryPatches.RequireMethod(typeof(Quest), nameof(Quest.CanTurnInQuest), new[] { typeof(List<BaseReward>) });
        MethodInfo clone = InventoryAdapter.Current.QuestSnapshot;
        MethodInfo bagGrid = InventoryPatches.RequireMethod(typeof(Bag), "get_ItemGrid", Type.EmptyTypes);
        MethodInfo hotbarGrid = InventoryPatches.RequireMethod(typeof(Inventory), "get_ItemGrid", Type.EmptyTypes);
        var hotbarSnapshot = new CodeInstruction(OpCodes.Callvirt, clone);
        var bagSnapshot = new CodeInstruction(OpCodes.Callvirt, clone);
        // Another transpiler may reorder snapshots or store a grid in a local using an integer operand.
        CodeInstruction[] reordered =
        {
            new(OpCodes.Callvirt, hotbarGrid), hotbarSnapshot,
            new(OpCodes.Callvirt, bagGrid),
            new(OpCodes.Stloc, (short)0), new(OpCodes.Ldloc, (short)0), bagSnapshot,
        };
        CodeInstruction[] rewritten = InventoryPatches.QuestCapacity(reordered, original).ToArray();
        Assert(rewritten.Length == reordered.Length + 2 && ReferenceEquals(rewritten[1], hotbarSnapshot)
            && rewritten[2].Calls(bagGrid) && ReferenceEquals(rewritten[5], bagSnapshot)
            && rewritten[7].operand is MethodInfo filter && filter.Name == nameof(SlotPolicy.FilterQuestBackpack), "Quest snapshot filtering followed call order instead of inventory ownership.");
        try
        {
            InventoryPatches.QuestCapacity(new[]
            {
                new CodeInstruction(OpCodes.Callvirt, bagGrid), bagSnapshot,
                new CodeInstruction(OpCodes.Callvirt, bagGrid), bagSnapshot,
            }, original).ToArray();
            throw new InvalidOperationException("Ambiguous quest snapshots were accepted.");
        }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("Unsupported inventory code in ", StringComparison.Ordinal)) { }
        Console.WriteLine("PASS reordered quest snapshots, local operands and ambiguous-snapshot rejection");
    }
#endif

    private static void CheckAllocations(Bag bag, ItemStack slot)
    {
        CheckAllocations(() => SlotPolicy.EmptyBagSlot(slot, bag, 0), expected: false, "slot checks");
#if !GAME_MODERN
        var slots = new[] { Stack(100, 98), Stack(0, 0) };
        Bag insertionBag = MakeBag(Blank<EntityPlayerLocal>(), slots, new[] { true, true });
        ItemStack incoming = Stack(100, 4);
        CheckAllocations(() => SlotPolicy.AddToBag(slots, incoming, -1, insertionBag) >= 0, expected: false, "bag insertion rejections");
        CheckAllocations(() =>
        {
            slots[0].count = 7;
            incoming.count = 4;
            return SlotPolicy.AddToBag(slots, incoming, -1, insertionBag) == 0 && slots[0].count == 11 && incoming.count == 0;
        }, expected: true, "bag top-ups");
#endif
    }

    private static void CheckAllocations(Func<bool> operation, bool expected, string description)
    {
        const int iterations = 100000;
        var allocated = (Func<long>)typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Static | BindingFlags.Public)!.CreateDelegate(typeof(Func<long>));
        for (int i = 0; i < 10000; i++) operation();
        long before = allocated();
        int matching = 0;
        for (int i = 0; i < iterations; i++) if (operation() == expected) matching++;
        long used = allocated() - before;
        Assert(matching == iterations && used == 0, $"Unexpected results or {used} allocated bytes in {iterations} {description}.");
        Console.WriteLine($"PASS {iterations} {description} allocate zero bytes");
    }

    private static Bag MakeBag(EntityAlive owner, ItemStack[] slots, bool[] locks)
    {
        var bag = Blank<Bag>();
#if GAME_MODERN
        ItemStackGrid grid = MakeGrid((IItemStackGridHolder)owner, slots, locks, owner is EntityVehicle ? XUiC_ItemStack.StackLocationTypes.Vehicle : XUiC_ItemStack.StackLocationTypes.Backpack);
        Field(typeof(Bag), "itemGrid").SetValue(bag, grid);
#else
        Field(typeof(Bag), "entity").SetValue(bag, owner);
        Field(typeof(Bag), "items").SetValue(bag, slots);
#if GAME_V14
        bag.LockedSlots = locks;
#else
        bag.LockedSlots = Locks(locks);
#endif
#endif
        return bag;
    }

#if GAME_MODERN
    private static ItemStackGrid MakeGrid(IItemStackGridHolder owner, ItemStack[] slots, bool[] locks, XUiC_ItemStack.StackLocationTypes location)
    {
        var grid = Blank<ItemStackGrid>();
        Field(typeof(ItemStackGrid), "items").SetValue(grid, slots);
        Field(typeof(ItemStackGrid), "holder").SetValue(grid, owner);
        Field(typeof(ItemStackGrid), "<StackLocation>k__BackingField").SetValue(grid, location);
        Field(typeof(ItemStackGrid), "slotLocks").SetValue(grid, Locks(locks));
        return grid;
    }
#endif

#if !GAME_V14
    private static PackedBoolArray Locks(bool[] values)
    {
        var locks = new PackedBoolArray(values.Length);
        for (int i = 0; i < values.Length; i++) locks[i] = values[i];
        return locks;
    }
#endif

    private static ItemStack BackpackSlot(Bag bag, int index)
    {
#if GAME_MODERN
        return bag.ItemGrid[index];
#else
        return bag.GetSlots()[index];
#endif
    }

    private static ItemStack Stack(int type, int count)
    {
        var stack = Blank<ItemStack>();
        stack.itemValue = Blank<ItemValue>();
        stack.itemValue.type = type;
        stack.count = count;
        return stack;
    }

    private static T Blank<T>() where T : class => (T)FormatterServices.GetUninitializedObject(typeof(T));

    private static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(type.FullName, name);

    private static void CheckSettings()
    {
        Assert(ModSettings.LoadDefault() == ProtectionScope.Both, "Packaged default is not Both.");
        foreach (ProtectionScope scope in Enum.GetValues(typeof(ProtectionScope)))
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes($"<SlotGuard scope=\"{scope}\" />"));
            Assert(ModSettings.Read(stream) == scope, $"Could not read scope {scope}.");
            SlotPolicy.Scope = scope;
            Assert(SlotPolicy.Protects(InventoryKind.Backpack) == (scope != ProtectionScope.ContainersAndVehiclesOnly), "Backpack mode is incorrect.");
            Assert(SlotPolicy.Protects(InventoryKind.Vehicle) == (scope != ProtectionScope.BackpackOnly), "Vehicle mode is incorrect.");
            Assert(SlotPolicy.Protects(InventoryKind.Container) == (scope != ProtectionScope.BackpackOnly), "Container mode is incorrect.");
            Assert(!SlotPolicy.Protects(InventoryKind.Other), "An unrelated inventory category was protected.");
        }
        foreach (string xml in new[]
        {
            "<SlotGuard scope=\"Invalid\" />", "<SlotGuard scope=\"2\" />", "<SlotGuard scope=\"both\" />",
            "<SlotGuard />", "<SlotGuard scope=\"Both\" extra=\"1\" />", "<SlotGuard scope=\"Both\"><Extra /></SlotGuard>",
        })
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            try
            {
                ModSettings.Read(stream);
                throw new InvalidOperationException($"Invalid settings were accepted: {xml}");
            }
            catch (FormatException) { }
        }
        foreach (string xml in new[] { "<SlotGuard", "<!DOCTYPE SlotGuard><SlotGuard scope=\"Both\" />", new string(' ', 4097) + "<SlotGuard scope=\"Both\" />" })
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            try
            {
                ModSettings.Read(stream);
                throw new InvalidOperationException("Unsafe or malformed settings were accepted.");
            }
            catch (XmlException) { }
        }
        SlotPolicy.Scope = ModSettings.LoadDefault();
        Console.WriteLine("PASS settings modes, default and strict validation");
    }

    private static void CheckUnsupportedShape()
    {
        MethodInfo original = InventoryPatches.RequireMethod(typeof(Bag), nameof(Bag.CanStack), new[] { typeof(ItemStack) });
        try
        {
            InventoryPatches.EmptySlots(Array.Empty<CodeInstruction>(), original).ToArray();
            throw new InvalidOperationException("Unsupported inventory code was accepted.");
        }
        catch (InvalidOperationException exception) when (exception.Message.StartsWith("Unsupported inventory code in ", StringComparison.Ordinal)) { }
        Console.WriteLine("PASS unsupported inventory shapes are rejected");
    }

    internal static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
