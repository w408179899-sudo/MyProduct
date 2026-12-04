using Wow.Core.Inventory;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowInventoryCatalog(WowSkillMemory memory, WowInventoryLayout layout)
{
    private ItemIndex? _items;
    private Table? _sparse;
    private byte[]? _sparseIndex;
    private readonly Dictionary<uint, (uint Class, uint Subclass)> _classes = [];
    private readonly Dictionary<uint, string?> _names = [];
    private readonly Dictionary<uint, ulong> _sparseRows = [];

    internal (uint Class, uint Subclass) Kind(uint id)
    {
        if (_classes.TryGetValue(id, out var kind)) return kind;
        var items = _items ??= LoadItems();
        if (items.Packed.TryGetValue(id, out var index))
        {
            var stride = ReadUInt32LittleEndian(items.Table.Storage.AsSpan(0x38));
            var row = memory.Read(Pointer(items.Table.Storage.AsSpan(8)) + (ulong)index * stride, (int)stride);
            kind = (ReadColumn(0), ReadColumn(1));

            uint ReadColumn(int field)
            {
                var column = items.Columns.AsSpan(field * 24, 24);
                var mode = ReadUInt32LittleEndian(column[8..]);
                var bit = ReadUInt32LittleEndian(column[12..]);
                var width = ReadUInt32LittleEndian(column[16..]);
                Require(mode == 3 && width is > 0 and <= 8 && bit + (ulong)width <= (ulong)row.Length * 8,
                    "物品类型字段的压缩布局不匹配。");
                uint value = 0;
                for (uint i = 0; i < width; i++)
                    value |= (uint)((row[(bit + i) / 8] >> (int)((bit + i) % 8)) & 1) << (int)i;
                return ReadUInt32LittleEndian(memory.Read(Pointer(items.Palettes.AsSpan(field * 24)) + value * 4, 4));
            }
        }
        else
        {
            Require(items.Expanded.TryGetValue(id, out var address), "客户端物品表缺少背包或弹药类型。");
            var row = memory.Read(address, 5);
            kind = (ReadUInt32LittleEndian(row), row[4]);
        }
        Require(kind.Class < 32 && kind.Subclass < 64, "物品类型字段超出范围。");
        _classes.Add(id, kind);
        return kind;
    }

    internal string? Name(uint id)
    {
        if (_names.TryGetValue(id, out var name)) return name;
        try
        {
            var row = SparseRow(id);
            if (row != 0)
            {
                var text = memory.String(memory.UInt64(row + 0x40), 192).Trim();
                if (text.Length != 0 && !text.Any(char.IsControl)) name = text;
            }
        }
        catch (Exception error) when (IsReadIssue(error)) { }
        _names.Add(id, name);
        return name;
    }

    internal bool? ObserveIsEquipment(uint id)
    {
        try { return Kind(id).Class is 2 or 4; }
        catch (Exception error) when (IsReadIssue(error)) { return null; }
    }

    internal (ItemQuality? Quality, bool? HasNoVendorValue) Details(uint id, ulong item, Func<ulong, int, byte[]> capture,
        out bool readFailed)
    {
        readFailed = false;
        ItemQuality? adjusted = null;
        bool? hasNoVendorValue = null;
        var qualityOverride = false;
        try
        {
            var modifiers = capture(item + 0x1C8, 16);
            var count = BoundedCount(ReadUInt64LittleEndian(modifiers.AsSpan(8)), 256);
            if (count != 0)
            {
                var values = capture(Pointer(modifiers), count * 8);
                for (var index = 0; index < values.Length; index += 8)
                {
                    if (values[index] != 4) continue;
                    qualityOverride = ReadUInt32LittleEndian(values.AsSpan(index + 4)) != 0;
                    if (qualityOverride) adjusted = Known(values[index + 7]);
                    break;
                }
            }
            var descriptor = capture(item + 0x108, 0x30);
            if (ReadUInt32LittleEndian(descriptor) != id || ReadUInt64LittleEndian(descriptor.AsSpan(0x10)) != 0 ||
                ReadUInt64LittleEndian(descriptor.AsSpan(0x28)) != 0)
                return (adjusted, null);

            var row = SparseRow(id);
            if (row == 0 || Name(id) is null) return (adjusted, null);
            var flags = capture(row + 0x11C, 12);
            var flags1 = ReadUInt32LittleEndian(flags);
            var noValue = (flags1 & 0x1000) != 0 || (ReadUInt32LittleEndian(flags.AsSpan(8)) & 0x80000) != 0;
            hasNoVendorValue = noValue ? true : (flags1 & 0x4000) != 0
                ? ReadUInt32LittleEndian(capture(row + 0x104, 4)) == 0 : null;
            if (qualityOverride) return (adjusted, hasNoVendorValue);
            if (id is 122270 or 122284) return (ItemQuality.Token, hasNoVendorValue);
            if ((ReadUInt32LittleEndian(flags.AsSpan(4)) & 0x200) != 0) return (ItemQuality.Heirloom, hasNoVendorValue);
            return (Known(capture(row + 0x17C, 1)[0]), hasNoVendorValue);
        }
        catch (Exception error) when (IsReadIssue(error))
        {
            readFailed = true;
            return (adjusted, hasNoVendorValue);
        }

        static ItemQuality? Known(byte value) => value <= (byte)ItemQuality.Token ? (ItemQuality)value : null;
    }

    private ulong SparseRow(uint id)
    {
        if (_sparseRows.TryGetValue(id, out var address)) return address;
        var table = _sparse ??= ReadTable(layout.ItemSparseTable, "ItemSparse", 0x90);
        var rows = _sparseIndex ??= ReadIndex(table.Storage, 0x80, 16);
        var lo = 0;
        var hi = rows.Length / 16;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            var row = rows.AsSpan(mid * 16, 16);
            var entry = ReadUInt32LittleEndian(row);
            if (entry < id) lo = mid + 1;
            else if (entry > id) hi = mid;
            else
            {
                address = Pointer(row[8..]);
                break;
            }
        }
        _sparseRows.Add(id, address);
        return address;
    }

    internal void Validate()
    {
        if (_items is { } items) Validate(items.Table, 0xB0, 0x30);
        if (_sparse is { } sparse) Validate(sparse, 0x80, 0x10);
    }

    private ItemIndex LoadItems()
    {
        var table = ReadTable(layout.ItemTable, "Item", 0xE0);
        var storage = table.Storage;
        var min = ReadUInt32LittleEndian(storage.AsSpan(0x40));
        var max = ReadUInt32LittleEndian(storage.AsSpan(0x44));
        var stride = ReadUInt32LittleEndian(storage.AsSpan(0x38));
        var count = ReadUInt16LittleEndian(storage.AsSpan(0x48));
        Require(min <= max && count > 0 && stride is >= 2 and <= 128, "物品表记录布局无效。");
        var packed = new Dictionary<uint, ushort>();
        var rows = ReadIndex(storage, 0xB0, 8);
        for (var offset = 0; offset < rows.Length; offset += 8)
        {
            var id = min + (ulong)ReadUInt32LittleEndian(rows.AsSpan(offset));
            var row = ReadUInt16LittleEndian(rows.AsSpan(offset + 4));
            if (id <= max && row < count) packed[(uint)id] = row;
        }
        var expanded = new Dictionary<uint, ulong>();
        rows = ReadIndex(storage, 0xD0, 16);
        for (var offset = 0; offset < rows.Length; offset += 16)
        {
            var id = ReadUInt32LittleEndian(rows.AsSpan(offset));
            var address = ReadUInt64LittleEndian(rows.AsSpan(offset + 8));
            if (id != 0 && IsPointer(address)) expanded[id] = address;
        }
        return new(table, packed, expanded, memory.Read(Pointer(table.Header.AsSpan(0x10)), 48),
            memory.Read(Pointer(table.Header.AsSpan(0x28)), 48));
    }

    private Table ReadTable(uint rva, string name, int storageSize)
    {
        var header = memory.Relative(rva, 0x168);
        Require(memory.String(memory.UInt64(Pointer(header.AsSpan(8))), 64) == name, "背包客户端数据表身份无效。");
        var address = Pointer(header.AsSpan(0x160));
        return new(rva, header, address, memory.Read(address, storageSize));
    }

    private void Validate(Table table, int indexOffset, int length)
    {
        Require(ReadUInt64LittleEndian(memory.Relative(table.Rva + 0x160, 8)) == table.Address &&
            memory.Read(table.Address + (uint)indexOffset, length).AsSpan().SequenceEqual(table.Storage.AsSpan(indexOffset, length)),
            "背包客户端数据索引在读取期间变化。");
    }

    private byte[] ReadIndex(byte[] storage, int offset, int stride)
    {
        var count = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(offset + 8)), 500000);
        return count == 0 ? [] : memory.Read(Pointer(storage.AsSpan(offset)), count * stride);
    }

    private sealed record Table(uint Rva, byte[] Header, ulong Address, byte[] Storage);
    private sealed record ItemIndex(Table Table, Dictionary<uint, ushort> Packed, Dictionary<uint, ulong> Expanded, byte[] Columns, byte[] Palettes);
}
