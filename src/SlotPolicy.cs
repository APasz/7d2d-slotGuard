using System;
using System.Collections.Generic;

namespace SlotGuard;

internal enum InventoryKind
{
    Other,
    Backpack,
    Container,
    Vehicle,
}

internal static class SlotPolicy
{
    internal static ProtectionScope Scope { get; set; } = ModSettings.LoadDefault();
    private static InventoryAdapter Adapter => InventoryAdapter.Current;

    internal static bool Protects(InventoryKind kind)
    {
        return Scope switch
        {
            ProtectionScope.BackpackOnly => kind == InventoryKind.Backpack,
            ProtectionScope.ContainersAndVehiclesOnly => kind == InventoryKind.Container || kind == InventoryKind.Vehicle,
            ProtectionScope.Both => kind == InventoryKind.Backpack || kind == InventoryKind.Container || kind == InventoryKind.Vehicle,
            _ => throw new InvalidOperationException($"Unsupported protection scope: {Scope}."),
        };
    }

    internal static bool IsReserved(Bag bag, int index)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        if (Adapter.Api == InventoryApi.Modern) return IsGridReserved(Adapter.BagGrid!(bag), index);
        object? owner = Adapter.BagOwner!(bag);
        bool protects = owner is EntityPlayerLocal ? Protects(InventoryKind.Backpack)
            : (owner is EntityVehicle || owner is EntityDrone) && Protects(InventoryKind.Vehicle);
        return protects && Adapter.BagLocked!(bag, index);
    }

    private static bool IsGridReserved(object grid, int index)
    {
        int location = Adapter.GridLocation!(grid);
        InventoryKind kind = location == Adapter.BackpackLocation ? InventoryKind.Backpack
            : location == Adapter.ContainerLocation ? InventoryKind.Container
            : location == Adapter.VehicleLocation ? InventoryKind.Vehicle : InventoryKind.Other;
        return Protects(kind) && (kind != InventoryKind.Backpack || Adapter.GridOwner!(grid) is EntityPlayerLocal)
            && Adapter.GridLocked!(grid, index);
    }

    private static bool IsStorageReserved(object storage, int index)
    {
        return Adapter.Api == InventoryApi.Modern ? IsGridReserved(Adapter.StorageGrid!(storage), index)
            : Protects(InventoryKind.Container) && Adapter.StorageLocked!(storage, index);
    }

    internal static bool EmptyBagSlot(ItemStack stack, Bag bag, int index) => stack.IsEmpty() && !IsReserved(bag, index);
    internal static bool EmptyGridSlot(ItemStack stack, object grid, int index) => stack.IsEmpty() && !IsGridReserved(grid, index);
    internal static bool EmptyStorageSlot(ItemStack stack, object storage, int index) => stack.IsEmpty() && !IsStorageReserved(storage, index);

    internal static bool CanUseBagSlot(ItemStack stack, Bag bag, int index) => !stack.IsEmpty() || !IsReserved(bag, index);
    internal static bool CanUseGridSlot(ItemStack stack, object grid, int index) => !stack.IsEmpty() || !IsGridReserved(grid, index);
    internal static bool CanUseStorageSlot(ItemStack stack, object storage, int index) => !stack.IsEmpty() || !IsStorageReserved(storage, index);
    internal static bool CanUseBackpackSlot(ItemStack stack, XUiM_PlayerInventory inventory, int index) => CanUseBagSlot(stack, inventory.Backpack, index);

    internal static bool EmptyBackpackSlot(ItemStack stack, XUiM_PlayerInventory inventory, int index) => EmptyBagSlot(stack, inventory.Backpack, index);

    internal static List<ItemStack> NormalizeSwapSnapshot(List<ItemStack> slots)
    {
        // Legacy snapshots can share live stacks, so replace stale entries only in the list.
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i].IsEmpty() && !Adapter.StackValue(slots[i]).IsEmpty()) slots[i] = new ItemStack();
        }
        return slots;
    }

    internal static bool EmptyCombinedInventorySlot(ItemStack stack, XUiM_PlayerInventory inventory, int index)
    {
        return stack.IsEmpty() && !IsCombinedSlotReserved(inventory, index);
    }

    private static bool IsCombinedSlotReserved(XUiM_PlayerInventory inventory, int index)
    {
        Bag bag = inventory.Backpack;
        return index < bag.SlotCount && IsReserved(bag, index);
    }

    internal static int FreedSlotCapacity(int capacity, XUiM_PlayerInventory inventory, int index)
    {
        return IsCombinedSlotReserved(inventory, index) ? 0 : capacity;
    }

    internal static ItemStack[] FilterQuestBackpack(ItemStack[] clones, Quest quest)
    {
        Bag bag = Adapter.PlayerBag(quest.OwnerJournal.OwnerPlayer);
        if (clones.Length != bag.SlotCount) throw new InvalidOperationException("Quest backpack snapshot has an unexpected size.");
        if (!Protects(InventoryKind.Backpack)) return clones;
        int reservedEmptyCount = 0;
        for (int i = 0; i < clones.Length; i++)
        {
            if (clones[i].IsEmpty() && IsReserved(bag, i)) reservedEmptyCount++;
        }
        if (reservedEmptyCount == 0) return clones;

        // Quest reward checks simulate insertion into a copy; remove only unusable empty slots.
        var usable = new ItemStack[clones.Length - reservedEmptyCount];
        int destination = 0;
        for (int i = 0; i < clones.Length; i++)
        {
            if (!clones[i].IsEmpty() || !IsReserved(bag, i)) usable[destination++] = clones[i];
        }
        return usable;
    }

    internal static int AddToBag(ItemStack[] slots, ItemStack stack, int maxItemCount, Bag bag)
    {
        if (slots == null) throw new ArgumentNullException(nameof(slots));
        if (stack == null) throw new ArgumentNullException(nameof(stack));
        if (bag == null) throw new ArgumentNullException(nameof(bag));
        int incomingCount = Adapter.StackCount(stack);
        if (incomingCount < 0) throw new ArgumentOutOfRangeException(nameof(stack), incomingCount, "Incoming item count cannot be negative.");

        // Validate every slot before a merge can clear a source held elsewhere in the bag.
        for (int i = 0; i < slots.Length; i++)
        {
            ItemStack slot = slots[i] ?? throw new ArgumentException($"Bag slot {i} is null.", nameof(slots));
            if (ReferenceEquals(slot, stack)) throw new ArgumentException("Incoming stack is already in the bag.", nameof(stack));
            if (Adapter.StackCount(slot) < 0) throw new ArgumentException($"Bag slot {i} has a negative item count.", nameof(slots));
        }

        for (int i = 0; i < slots.Length; i++)
        {
            if (!CanUseBagSlot(slots[i], bag, i) || !slots[i].CanStackWith(stack, false)) continue;
            int combinedCount = checked(Adapter.StackCount(slots[i]) + incomingCount);
            Adapter.SetStackCount(slots[i], combinedCount);
            Adapter.SetStackCount(stack, 0);
            return i;
        }

        int limit = maxItemCount < 0 ? slots.Length : Math.Min(slots.Length, maxItemCount);
        for (int i = 0; i < limit; i++)
        {
            if (!EmptyBagSlot(slots[i], bag, i)) continue;
            slots[i] = stack;
            return i;
        }
        return -1;
    }
}
