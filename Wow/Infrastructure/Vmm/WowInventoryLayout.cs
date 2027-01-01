using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal enum InventoryLayoutScope { Full, Slots, ItemKinds, LootLimit, NamedItems, Equipment }

internal sealed record WowInventoryLayout
{
    private readonly Lazy<uint> _equippedBags;
    private readonly Lazy<uint> _itemTable;
    private readonly Lazy<uint> _containerSlots;
    private readonly Lazy<uint> _sparseTable;
    private readonly Lazy<uint>? _instanceRecords;

    internal WowInventoryLayout(uint equippedBags, uint itemTable, uint itemSparseTable)
        : this(() => equippedBags, () => itemTable, () => 0xAC0, () => itemSparseTable) { }

    private WowInventoryLayout(Func<uint> bags, Func<uint> items, Func<uint> containerSlots, Func<uint> sparse,
        Func<uint>? instances = null)
    {
        // Transient signature read failures must be retried on the next request.
        _equippedBags = new(bags, LazyThreadSafetyMode.PublicationOnly);
        _itemTable = new(items, LazyThreadSafetyMode.PublicationOnly);
        _containerSlots = new(containerSlots, LazyThreadSafetyMode.PublicationOnly);
        _sparseTable = new(sparse, LazyThreadSafetyMode.PublicationOnly);
        if (instances is not null) _instanceRecords = new(instances, LazyThreadSafetyMode.PublicationOnly);
    }

    internal uint EquippedBags => _equippedBags.Value;
    internal uint ItemTable => _itemTable.Value;
    internal uint ContainerSlots => _containerSlots.Value;
    internal uint ItemSparseTable
    {
        get => _sparseTable.Value;
        init => _sparseTable = new(value);
    }
    internal uint DurabilityOffset { get; init; } = 0x19C;
    internal uint InstanceRecords
    {
        get => _instanceRecords?.Value ?? 0;
        init => _instanceRecords = new(value);
    }

    internal static WowInventoryLayout Resolve(Func<uint, int, byte[]> read, InventoryLayoutScope scope = InventoryLayoutScope.Full)
    {
        // Mapped 71619 instructions. Verify each hint and resolve the actual RIP target.
        uint Equipped() => Rip(0x2C8F683, "48 8D 0D ?? ?? ?? ?? 48 C1 E0 04 48 03 C1");
        uint Sparse() => scope is InventoryLayoutScope.Slots or InventoryLayoutScope.ItemKinds ? 0u : Rip(0x2306D1, "48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 33 FF 48 C7 05");
        Match(0x2C8F753, "48 85 C0 74 ?? 89 3E 85 DB 0F 89 ?? ?? ?? ?? 48 8D 88 60 94 00 00 49 89 0E");
        Match(0x2853EF4, "0F B6 80 04 7D 00 00 48 83 C4 28 C3 33 C0");
        uint ContainerSlotsOffset()
        {
            Match(0x2C8F803, "E8 ?? ?? ?? ?? 48 85 C0 74 ?? 48 05 C0 0A 00 00 49 89 06");
            return 0xAC0;
        }
        Match(0x5E51F5, "48 8B 89 80 00 00 00 4D 8B 98 88 00 00 00 49 C1 E3 04");
        if (scope is InventoryLayoutScope.Slots or InventoryLayoutScope.LootLimit) return new(Equipped, () => 0, ContainerSlotsOffset, Sparse);
        uint Item() => Rip(0x23371B, "48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8D 05 ?? ?? ?? ?? 48 C7 05");
        if (scope is InventoryLayoutScope.ItemKinds or InventoryLayoutScope.NamedItems) return new(Equipped, Item, ContainerSlotsOffset, Sparse);
        Match(0x27340A3, "48 8B 83 C8 01 00 00 48 8D 14 C8 48 3B C2 74 ?? 80 38 04 74 ?? 48 83 C0 08 48 3B C2 75 ??");
        Match(0x27340C3, "48 8D 93 08 01 00 00 48 8D 4C 24 40 E8 ?? ?? ?? ?? 0F B6 83 40 01 00 00");
        Match(0x27341C2, "F7 80 20 01 00 00 00 02 00 00 74 ?? B0 07 C6 43 01 01 88 03 EB ?? 0F B6 80 7C 01 00 00 88 03 C6 43 01 01");
        uint InstanceCache()
        {
            var instanceRecords = Rip(0x253D74C, "4C 8B 2D ?? ?? ?? ?? 4C 8B 3D ?? ?? ?? ?? 49 8D 4D FF 48 8B D9 48 23 D8");
            var buckets = Rip(0x253D753, "4C 8B 3D ?? ?? ?? ?? 49 8D 4D FF 48 8B D9 48 23 D8 48 8D 04 DB 49 8D 3C C7");
            Require(buckets == instanceRecords + 8, "物品实例缓存表头布局不匹配。");
            Match(0x2535590, "0F B6 02 49 BB B3 01 00 00 00 01 00 00 48 B9 25 23 22 84 E4 9C F2 CB");
            Match(0x7E6A42, "39 01 0F 85 ?? ?? ?? ?? 48 8B 41 10 48 3B 42 10 75 ?? 48 8B 79 28 48 3B 7A 28");
            return instanceRecords;
        }
        if (scope == InventoryLayoutScope.Equipment)
            return new(Equipped, Item, ContainerSlotsOffset, Sparse, InstanceCache);
        Match(0x2738343, "8B 8E 24 01 00 00 8B D0 C1 E9 13 0A CB 80 E1 01 0F B6 C1 85 D2 B9 01 00 00 00 0F 44 C1");
        Match(0x48890A, "F7 81 1C 01 00 00 00 40 00 00 8B FA 48 8B D9 74 ?? 8B 81 04 01 00 00");
        return new(Equipped, Item, ContainerSlotsOffset, Sparse, InstanceCache);

        uint Rip(uint rva, string pattern)
        {
            var code = Match(rva, pattern);
            var target = rva + 7L + ReadInt32LittleEndian(code.AsSpan(3));
            Require(target is > 0 and <= uint.MaxValue, "背包特征码的全局地址无效。");
            return (uint)target;
        }

        byte[] Match(uint rva, string pattern)
        {
            var parts = pattern.Split(' ');
            var code = read(rva, parts.Length);
            for (var i = 0; i < parts.Length; i++)
                Require(parts[i] == "??" || code[i] == Convert.ToByte(parts[i], 16), "当前客户端未通过背包特征码校验。");
            return code;
        }
    }

    internal WowInventoryLayout WithDurability(Func<uint, int, byte[]> read)
    {
        var equipment = Convert.FromHexString("4C8DB8609400000F297424208BD3498BCFE8");
        Require(read(0x2DDFDA8, equipment.Length).AsSpan().SequenceEqual(equipment),
            "当前客户端未通过修理装备槽特征码校验。");
        var field = Convert.FromHexString("8BAF9C010000488B03488BCBFF5008A808");
        var code = read(0x2738459, field.Length);
        Require(code.AsSpan().SequenceEqual(field), "当前客户端未通过装备耐久特征码校验。");
        return this with { DurabilityOffset = ReadUInt32LittleEndian(code.AsSpan(2)) };
    }

    internal static uint ResolveWalletCopperOffset(Func<uint, int, byte[]> read)
    {
        const uint load = 0x19376A1;
        ReadOnlySpan<byte> readCopper = [0x48, 0x8B, 0x88];
        ReadOnlySpan<byte> convertToNumber = [0x48, 0x85, 0xC9, 0x78, 0x07, 0xF2, 0x48, 0x0F, 0x2A, 0xC1];
        var code = read(load, 7 + convertToNumber.Length).AsSpan();
        Require(code.Length == 7 + convertToNumber.Length && code[..3].SequenceEqual(readCopper) &&
            code[7..].SequenceEqual(convertToNumber), "当前客户端未通过角色铜币特征码校验。");
        return ReadUInt32LittleEndian(code[3..]);
    }
}
