using System;
using System.Reflection;
using System.Reflection.Emit;

namespace SlotGuard;

internal enum InventoryApi
{
    Legacy14,
    Legacy26,
    Modern,
}

/// <summary>Binds supported inventory layouts once without referencing version-specific game types.</summary>
internal sealed class InventoryAdapter
{
    internal static InventoryAdapter Current { get; }
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal InventoryApi Api { get; }
    internal Type? GridType { get; }
    internal Type? StorageType { get; }
    internal MethodInfo CountSpace { get; }
    internal MethodInfo QuestSnapshot { get; }
    internal Func<EntityPlayer, Bag> PlayerBag { get; }
    internal Func<ItemStack, ItemValue> StackValue { get; }
    internal Func<ItemStack, int> StackCount { get; }
    internal Action<ItemStack, int> SetStackCount { get; }
    internal Func<Bag, object?>? BagOwner { get; }
    internal Func<Bag, int, bool>? BagLocked { get; }
    internal Func<Bag, object>? BagGrid { get; }
    internal Func<object, object?>? GridOwner { get; }
    internal Func<object, int>? GridLocation { get; }
    internal Func<object, int, bool>? GridLocked { get; }
    internal Func<object, object>? StorageGrid { get; }
    internal Func<object, int, bool>? StorageLocked { get; }
    internal int BackpackLocation { get; }
    internal int ContainerLocation { get; }
    internal int VehicleLocation { get; }

    static InventoryAdapter()
    {
        // Probe the game only when client initialisation first requests the adapter.
        Current = new InventoryAdapter();
    }

    private InventoryAdapter()
    {
        StackValue = BindReader<ItemStack, ItemValue>(typeof(ItemStack), Member(typeof(ItemStack), "itemValue"));
        MemberInfo count = Member(typeof(ItemStack), "count");
        StackCount = BindReader<ItemStack, int>(typeof(ItemStack), count);
        SetStackCount = BindWriter<ItemStack, int>(typeof(ItemStack), count);
        PlayerBag = BindReader<EntityPlayer, Bag>(typeof(EntityPlayer), Field(typeof(EntityPlayer), "bag"));
        Type bag = typeof(Bag);
        Assembly game = bag.Assembly;
        PropertyInfo? gridProperty = bag.GetProperty("ItemGrid", InstanceMembers);
        if (gridProperty != null)
        {
            Api = InventoryApi.Modern;
            GridType = game.GetType("ItemStackGrid", throwOnError: true)!;
            StorageType = game.GetType("TEFeatureStorage", throwOnError: true)!;
            RequireType(gridProperty.PropertyType, GridType);
            BagGrid = BindReader<Bag, object>(bag, gridProperty);
            GridOwner = BindReader<object, object?>(GridType, Field(GridType, "holder"));
            PropertyInfo location = Property(GridType, "StackLocation");
            Type locationType = location.PropertyType;
            if (!locationType.IsEnum || Enum.GetUnderlyingType(locationType) != typeof(int))
                throw new InvalidOperationException($"Unsupported inventory location type: {locationType}.");
            GridLocation = BindReader<object, int>(GridType, location);
            BackpackLocation = EnumValue(locationType, nameof(InventoryKind.Backpack));
            ContainerLocation = EnumValue(locationType, "LootContainer");
            VehicleLocation = EnumValue(locationType, nameof(InventoryKind.Vehicle));
            if (BackpackLocation == ContainerLocation || BackpackLocation == VehicleLocation || ContainerLocation == VehicleLocation)
                throw new InvalidOperationException("Inventory locations must be distinct.");
            GridLocked = BindLocks<object>(GridType, Property(GridType, "SlotLocks"));
            PropertyInfo storageGrid = Property(StorageType, "ItemGrid");
            RequireType(storageGrid.PropertyType, GridType);
            StorageGrid = BindReader<object, object>(StorageType, storageGrid);
            QuestSnapshot = InventoryPatches.RequireMethod(GridType, "CloneItems", Type.EmptyTypes);
        }
        else
        {
            PropertyInfo locks = Property(bag, "LockedSlots");
            Api = locks.PropertyType == typeof(bool[]) ? InventoryApi.Legacy14 : InventoryApi.Legacy26;
            FieldInfo owner = Field(bag, "entity");
            RequireType(owner.FieldType, typeof(EntityAlive));
            BagOwner = BindReader<Bag, object?>(bag, owner);
            BagLocked = BindLocks<Bag>(bag, locks);
            QuestSnapshot = InventoryPatches.RequireMethod(bag, "CloneItemStack", Type.EmptyTypes);
            if (Api == InventoryApi.Legacy26)
            {
                StorageType = game.GetType("TileEntityLootContainer", throwOnError: true)!;
                StorageLocked = BindLocks<object>(StorageType, Property(StorageType, "SlotLocks"));
            }
        }
        RequireType(QuestSnapshot.ReturnType, typeof(ItemStack[]));
        CountSpace = Api == InventoryApi.Legacy14
            ? InventoryPatches.RequireMethod(typeof(XUiM_PlayerInventory), "CountAvailabileSpaceForItem", new[] { typeof(ItemValue) })
            : InventoryPatches.RequireMethod(typeof(XUiM_PlayerInventory), "CountAvailableSpaceForItem", new[] { typeof(ItemValue), typeof(bool) });
        RequireType(CountSpace.ReturnType, typeof(int));
    }

    private static int EnumValue(Type type, string name) => Convert.ToInt32(Enum.Parse(type, name));

    private static MemberInfo Member(Type type, string name) => (MemberInfo?)type.GetField(name, InstanceMembers) ?? Property(type, name);

    private static FieldInfo Field(Type type, string name) => type.GetField(name, InstanceMembers)
        ?? throw new MissingFieldException(type.FullName, name);

    private static PropertyInfo Property(Type type, string name) => type.GetProperty(name, InstanceMembers)
        ?? throw new MissingMemberException(type.FullName, name);

    private static void RequireType(Type actual, Type expected)
    {
        if (actual != expected) throw new InvalidOperationException($"Unsupported inventory member type: expected {expected}, found {actual}.");
    }

    private static DynamicMethod Reader(Type input, Type result, bool indexed)
    {
        return new DynamicMethod("SlotGuard_Read", result, indexed ? new[] { input, typeof(int) } : new[] { input },
            typeof(InventoryAdapter).Module, skipVisibility: true);
    }

    private static Type LoadMember(ILGenerator code, MemberInfo member)
    {
        if (member is FieldInfo field && !field.IsStatic)
        {
            code.Emit(OpCodes.Ldfld, field);
            return field.FieldType;
        }
        MethodInfo? getter = member is PropertyInfo property ? property.GetGetMethod(nonPublic: true) : member as MethodInfo;
        if (getter == null || getter.IsStatic || getter.ContainsGenericParameters || getter.GetParameters().Length != 0)
            throw new InvalidOperationException($"Unsupported inventory reader: {member}.");
        code.Emit(OpCodes.Callvirt, getter);
        return getter.ReturnType;
    }

    private static void LoadOwner<T>(ILGenerator code, Type owner) where T : class
    {
        if (!owner.IsClass) throw new InvalidOperationException($"Expected an inventory class, found {owner}.");
        code.Emit(OpCodes.Ldarg_0);
        if (typeof(T) == typeof(object)) code.Emit(OpCodes.Castclass, owner);
        else RequireType(owner, typeof(T));
    }

    private static Func<T, TResult> BindReader<T, TResult>(Type owner, MemberInfo member) where T : class
    {
        DynamicMethod reader = Reader(typeof(T), typeof(TResult), indexed: false);
        ILGenerator code = reader.GetILGenerator();
        LoadOwner<T>(code, owner);
        Type result = LoadMember(code, member);
        bool compatible = (typeof(TResult).IsAssignableFrom(result) && (result == typeof(TResult) || !result.IsValueType))
            || (typeof(TResult) == typeof(int) && result.IsEnum && Enum.GetUnderlyingType(result) == typeof(int));
        if (!compatible) throw new InvalidOperationException($"Unsupported inventory reader result: {member} -> {typeof(TResult)}.");
        code.Emit(OpCodes.Ret);
        return (Func<T, TResult>)reader.CreateDelegate(typeof(Func<T, TResult>));
    }

    private static Action<T, TValue> BindWriter<T, TValue>(Type owner, MemberInfo member) where T : class
    {
        var writer = new DynamicMethod("SlotGuard_Write", typeof(void), new[] { typeof(T), typeof(TValue) }, typeof(InventoryAdapter).Module, skipVisibility: true);
        ILGenerator code = writer.GetILGenerator();
        LoadOwner<T>(code, owner);
        code.Emit(OpCodes.Ldarg_1);
        if (member is FieldInfo field && !field.IsStatic && !field.IsInitOnly && !field.IsLiteral)
        {
            RequireType(field.FieldType, typeof(TValue));
            code.Emit(OpCodes.Stfld, field);
        }
        else if (member is PropertyInfo property && property.GetSetMethod(nonPublic: true) is MethodInfo setter
            && !setter.IsStatic && !setter.ContainsGenericParameters && property.GetIndexParameters().Length == 0)
        {
            RequireType(property.PropertyType, typeof(TValue));
            code.Emit(OpCodes.Callvirt, setter);
        }
        else throw new InvalidOperationException($"Unsupported inventory writer: {member}.");
        code.Emit(OpCodes.Ret);
        return (Action<T, TValue>)writer.CreateDelegate(typeof(Action<T, TValue>));
    }

    private static Func<T, int, bool> BindLocks<T>(Type owner, MemberInfo member) where T : class
    {
        DynamicMethod reader = Reader(typeof(T), typeof(bool), indexed: true);
        ILGenerator code = reader.GetILGenerator();
        LoadOwner<T>(code, owner);
        Type locksType = LoadMember(code, member);
        bool array = locksType == typeof(bool[]);
        if (!array && (locksType.FullName != "PackedBoolArray" || !locksType.IsClass))
            throw new InvalidOperationException($"Unsupported slot lock representation: {locksType}.");
        LocalBuilder locks = code.DeclareLocal(locksType);
        code.Emit(OpCodes.Stloc, locks);
        Label unavailable = code.DefineLabel();
        code.Emit(OpCodes.Ldloc, locks);
        code.Emit(OpCodes.Brfalse, unavailable);
        code.Emit(OpCodes.Ldarg_1);
        code.Emit(OpCodes.Ldloc, locks);
        MethodInfo? indexer = null;
        if (array) code.Emit(OpCodes.Ldlen);
        else
        {
            MethodInfo length = InventoryPatches.RequireMethod(locksType, "get_Length", Type.EmptyTypes);
            indexer = InventoryPatches.RequireMethod(locksType, "get_Item", new[] { typeof(int) });
            RequireType(length.ReturnType, typeof(int));
            RequireType(indexer.ReturnType, typeof(bool));
            code.Emit(OpCodes.Callvirt, length);
        }
        code.Emit(OpCodes.Conv_I4);
        code.Emit(OpCodes.Bge_Un, unavailable);
        code.Emit(OpCodes.Ldloc, locks);
        code.Emit(OpCodes.Ldarg_1);
        if (array) code.Emit(OpCodes.Ldelem_U1);
        else code.Emit(OpCodes.Callvirt, indexer!);
        code.Emit(OpCodes.Ret);
        code.MarkLabel(unavailable);
        code.Emit(OpCodes.Ldc_I4_0);
        code.Emit(OpCodes.Ret);
        return (Func<T, int, bool>)reader.CreateDelegate(typeof(Func<T, int, bool>));
    }
}
