using System.Numerics;
using Wow.Core.Inventory;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowItemKindRangeException(uint entryId, uint itemClass, uint itemSubclass, bool packed)
    : IOException("物品类型字段超出范围。")
{
    internal uint EntryId { get; } = entryId;
    internal uint ItemClass { get; } = itemClass;
    internal uint ItemSubclass { get; } = itemSubclass;
    internal string RecordLayout { get; } = packed ? "packed" : "expanded";
}

internal sealed class WowInventoryCatalog(WowSkillMemory memory, WowInventoryLayout layout)
{
    private ItemIndex? _items;
    private Table? _sparse;
    private byte[]? _instanceIndex;
    private readonly Dictionary<uint, (uint Class, uint Subclass)> _classes = [];
    private readonly Dictionary<uint, string?> _names = [];
    private readonly Dictionary<uint, ulong> _sparseRows = [];
    private readonly Dictionary<ulong, IndexEntry> _indexEntries = [];
    private readonly HashSet<IndexEntry> _matchedEntries = [];

    internal (uint Class, uint Subclass) Kind(uint id)
    {
        if (_classes.TryGetValue(id, out var kind)) return kind;
        var items = _items ??= LoadItems();
        var packed = FindPacked(items, id, out var index);
        if (packed)
        {
            var columns = items.Columns ??= memory.Read(Pointer(items.Table.Header.AsSpan(0x10)) + 8, 36);
            var first = Field(columns);
            var second = Field(columns.AsSpan(24));
            var start = Math.Min(first.Bit, second.Bit) / 8;
            var end = (Math.Max(first.Bit + first.Width, second.Bit + second.Width) + 7) / 8;
            var address = Pointer(items.Table.Storage.AsSpan(8)) + (ulong)index * items.Stride;
            var row = memory.Read(address + start, (int)(end - start));
            var palettes = items.Palettes ??= memory.Read(Pointer(items.Table.Header.AsSpan(0x28)), 32);
            kind = (ReadColumn(0, first), ReadColumn(24, second));

            (uint Bit, uint Width) Field(ReadOnlySpan<byte> column)
            {
                var mode = ReadUInt32LittleEndian(column);
                var bit = ReadUInt32LittleEndian(column[4..]);
                var width = ReadUInt32LittleEndian(column[8..]);
                Require(mode == 3 && width is > 0 and <= 8 && bit + (ulong)width <= items.Stride * 8,
                    "物品类型字段的压缩布局不匹配。");
                return (bit, width);
            }

            uint ReadColumn(int offset, (uint Bit, uint Width) field)
            {
                var bit = field.Bit - start * 8;
                uint value = 0;
                for (uint i = 0; i < field.Width; i++)
                    value |= (uint)((row[(bit + i) / 8] >> (int)((bit + i) % 8)) & 1) << (int)i;
                return ReadUInt32LittleEndian(memory.Read(Pointer(palettes.AsSpan(offset)) + value * 4, 4));
            }
        }
        else
        {
            var address = FindSortedRecord(items.Table, 0xD0, id);
            Require(address != 0, "客户端物品表缺少背包或弹药类型。");
            var row = memory.Read(address, 5);
            kind = (ReadUInt32LittleEndian(row), row[4]);
        }
        if (kind.Class >= 32 || kind.Subclass >= 64)
            throw new WowItemKindRangeException(id, kind.Class, kind.Subclass, packed);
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

    internal (ItemQuality? Quality, uint? VendorSellPriceCopper, bool PriceUnobserved) Details(
        uint id, ulong item, Func<ulong, int, byte[]> capture,
        out bool readFailed, bool qualityOnly = false)
    {
        readFailed = false;
        ItemQuality? adjusted = null;
        uint? price = null;
        var priceObserved = false;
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
            if (qualityOnly && qualityOverride) return (adjusted, null, true);
            var descriptor = capture(item + 0x108, 0x39);
            if (ReadUInt32LittleEndian(descriptor) != id) return (adjusted, null, false);
            var needsInstanceRecord = ReadUInt64LittleEndian(descriptor.AsSpan(0x10)) != 0 ||
                ReadUInt64LittleEndian(descriptor.AsSpan(0x28)) != 0 || descriptor[0x38] != 0;
            var row = needsInstanceRecord ? FindInstanceRecord(descriptor, capture) : SparseRow(id);
            if (row == 0) return (adjusted, null, false);
            uint qualityFlags;
            if (qualityOnly)
                qualityFlags = ReadUInt32LittleEndian(capture(row + 0x120, 4));
            else
            {
                var flags = capture(row + 0x11C, 12);
                qualityFlags = ReadUInt32LittleEndian(flags.AsSpan(4));
                var flags1 = ReadUInt32LittleEndian(flags);
                var noValue = (flags1 & 0x1000) != 0 || (ReadUInt32LittleEndian(flags.AsSpan(8)) & 0x80000) != 0;
                try
                {
                    price = noValue ? 0u : (flags1 & 0x4000) != 0
                        ? ReadUInt32LittleEndian(capture(row + 0x104, 4)) : null;
                    priceObserved = true;
                }
                catch (Exception error) when (IsReadIssue(error)) { readFailed = true; }
            }
            if (!qualityOverride)
            {
                if (id is 122270 or 122284) adjusted = ItemQuality.Token;
                else if ((qualityFlags & 0x200) != 0) adjusted = ItemQuality.Heirloom;
                else adjusted = Known(capture(row + 0x17C, 1)[0]);
            }
        }
        catch (Exception error) when (IsReadIssue(error))
        {
            readFailed = true;
        }
        return (adjusted, price, !priceObserved);

        static ItemQuality? Known(byte value) => value <= (byte)ItemQuality.Token ? (ItemQuality)value : null;
    }

    private ulong FindInstanceRecord(byte[] descriptor, Func<ulong, int, byte[]> capture)
    {
        if (layout.InstanceRecords == 0) return 0;
        var index = _instanceIndex ??= capture(memory.ModuleAddress(layout.InstanceRecords), 16);
        var capacity = BoundedCount(ReadUInt64LittleEndian(index), 524288);
        if (capacity == 0) return 0;
        Require(BitOperations.IsPow2(capacity), "物品实例缓存容量无效。");
        var table = Pointer(index.AsSpan(8));
        var bonuses = ReadEntries(descriptor, 8, 4);
        var properties = ReadEntries(descriptor, 0x20, 8);
        var entryId = ReadUInt32LittleEndian(descriptor);
        var variant = descriptor[0x38];

        var hash = 0xCBF29CE484222325UL;
        Hash(descriptor.AsSpan(0, 4));
        Hash(bonuses);
        for (var offset = 0; offset < properties.Length; offset += 8)
        {
            Hash(properties.AsSpan(offset, 1));
            Hash(properties.AsSpan(offset + 4, 4));
        }
        Hash(descriptor.AsSpan(0x38, 1));

        var mask = (ulong)capacity - 1;
        var bucket = hash & mask;
        // The client advances by 1, then 2, then 3 slots. Require the full key after a hash hit.
        for (var distance = 1; distance <= Math.Min(capacity, 128); distance++)
        {
            var key = capture(table + bucket * 0x48, 0x48);
            var cachedId = ReadUInt32LittleEndian(key);
            if (cachedId == 0) break;
            if (cachedId == entryId && key[0x38] == variant &&
                ReadUInt64LittleEndian(key.AsSpan(0x10)) == (ulong)bonuses.Length / 4 &&
                ReadUInt64LittleEndian(key.AsSpan(0x28)) == (ulong)properties.Length / 8 &&
                ReadEntries(key, 8, 4).AsSpan().SequenceEqual(bonuses) &&
                SameProperties(ReadEntries(key, 0x20, 8), properties))
            {
                var record = ReadUInt64LittleEndian(key.AsSpan(0x40));
                return record == 0 ? 0 : Pointer(key.AsSpan(0x40));
            }
            bucket = (bucket + (uint)distance) & mask;
        }
        return 0;

        byte[] ReadEntries(byte[] key, int offset, int stride)
        {
            var count = BoundedCount(ReadUInt64LittleEndian(key.AsSpan(offset + 8)), 256);
            return count == 0 ? [] : capture(Pointer(key.AsSpan(offset)), count * stride);
        }

        void Hash(ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes) hash = unchecked((hash ^ value) * 0x100000001B3UL);
        }

        static bool SameProperties(byte[] actual, byte[] expected)
        {
            for (var offset = 0; offset < expected.Length; offset += 8)
                if (actual[offset] != expected[offset] ||
                    ReadUInt32LittleEndian(actual.AsSpan(offset + 4)) != ReadUInt32LittleEndian(expected.AsSpan(offset + 4)))
                    return false;
            return true;
        }
    }

    internal int PossessionLimit(uint id)
    {
        var row = SparseRow(id);
        // 71427 expanded ItemSparse: Stackable at EC, MaxCount at F0.
        return row == 0 ? 0 : ReadInt32LittleEndian(memory.Read(row + 0xF0, 4));
    }

    private readonly Dictionary<uint, bool> _openable = [];

    internal bool HasLootFlag(uint id)
    {
        if (_openable.TryGetValue(id, out var found)) return found;
        try
        {
            var row = SparseRow(id);
            // 71427 ItemSparse Flags[0]. The visible tooltip is still required for dispatch.
            return _openable[id] = row != 0 && (ReadUInt32LittleEndian(memory.Read(row + 0x118, 4)) & 4) != 0;
        }
        catch (Exception error) when (IsReadIssue(error)) { return false; }
    }

    private ulong SparseRow(uint id)
    {
        if (_sparseRows.TryGetValue(id, out var record)) return record;
        var table = _sparse ??= ReadTable(layout.ItemSparseTable, "ItemSparse", 16, storageOffset: 0x80);
        record = FindSortedRecord(table, 0x80, id);
        _sparseRows.Add(id, record);
        return record;
    }

    private ulong FindSortedRecord(Table table, int offset, uint id)
    {
        var lo = 0;
        var header = table.At(offset);
        var hi = BoundedCount(ReadUInt64LittleEndian(header[8..]), 500000);
        var index = hi == 0 ? 0 : Pointer(header);
        // Read only the entries visited by the binary search. Other index pages may be unreadable.
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            var address = index + (ulong)mid * 16;
            if (!_indexEntries.TryGetValue(address, out var entry))
            {
                entry = ReadIndexEntry(address);
                _indexEntries.Add(address, entry);
            }
            if (entry.Id < id) lo = mid + 1;
            else if (entry.Id > id) hi = mid;
            else
            {
                Require(IsPointer(entry.Record), "背包物品记录指针无效。");
                _matchedEntries.Add(entry);
                return entry.Record;
            }
        }
        return 0;
    }

    private IndexEntry ReadIndexEntry(ulong address)
    {
        var row = memory.Read(address, 16);
        return new(address, ReadUInt32LittleEndian(row), ReadUInt64LittleEndian(row.AsSpan(8)));
    }

    internal void Validate()
    {
        foreach (var entry in _matchedEntries)
            Require(ReadIndexEntry(entry.Address) == entry, "背包物品记录索引在读取期间变化。");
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
        return new(table, min, max, stride, count);
    }

    private bool FindPacked(ItemIndex items, uint id, out ushort index)
    {
        if (items.Packed.TryGetValue(id, out index)) return true;
        if (id < items.Min || id > items.Max) return false;
        var storage = items.Table.Storage;
        var count = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xB8)), 500000);
        const int stride = 8;
        while (items.Next < count)
        {
            var address = Pointer(storage.AsSpan(0xB0)) + (uint)(items.Next * stride);
            var remaining = count - items.Next;
            var batch = items.Next == 0 ? TablePages.Batch(address, remaining, stride) :
                Math.Min(remaining, 65536 / stride);
            foreach (var rows in ReadPackedIndex(address, batch * stride))
            {
                for (var offset = 0; offset < rows.Length; offset += stride)
                {
                    var entry = items.Min + (ulong)ReadUInt32LittleEndian(rows.AsSpan(offset));
                    var row = ReadUInt16LittleEndian(rows.AsSpan(offset + 4));
                    if (entry <= items.Max && row < items.Count) items.Packed[(uint)entry] = row;
                }
            }
            items.Next += batch;
            if (items.Packed.TryGetValue(id, out index)) return true;
        }
        return false;
    }

    private Table ReadTable(uint rva, string name, int storageSize, int storageOffset = 0)
    {
        var header = memory.Relative(rva, 0x168);
        Require(memory.String(memory.UInt64(Pointer(header.AsSpan(8))), 64) == name, "背包客户端数据表身份无效。");
        var address = Pointer(header.AsSpan(0x160));
        return new(rva, header, address, memory.Read(address + (uint)storageOffset, storageSize), storageOffset);
    }

    private void Validate(Table table, int indexOffset, int length)
    {
        Require(ReadUInt64LittleEndian(memory.Relative(table.Rva + 0x160, 8)) == table.Address &&
            memory.Read(table.Address + (uint)indexOffset, length).AsSpan().SequenceEqual(table.At(indexOffset)[..length]),
            "背包客户端数据索引在读取期间变化。");
    }

    private IEnumerable<byte[]> ReadPackedIndex(ulong address, int length)
    {
        const int stride = 8;
        // Never parse a short buffer. Split only failed ranges, keeping whole records together.
        var pending = new Stack<(ulong Address, int Length)>();
        pending.Push((address, length));
        while (pending.TryPop(out var range))
        {
            byte[] rows;
            try { rows = memory.Read(range.Address, range.Length); }
            catch (WowDmaShortReadException)
            {
                var pageRemaining = 4096 - (int)(range.Address & 4095);
                if (range.Length <= pageRemaining || range.Length == stride) continue;
                var split = pageRemaining + ((range.Length - pageRemaining) / 8192) * 4096;
                split = Math.Max(stride, split / stride * stride);
                pending.Push((range.Address + (uint)split, range.Length - split));
                pending.Push((range.Address, split));
                continue;
            }
            yield return rows;
        }
    }

    private sealed record Table(uint Rva, byte[] Header, ulong Address, byte[] Storage, int StorageOffset)
    {
        internal ReadOnlySpan<byte> At(int offset) => Storage.AsSpan(offset - StorageOffset);
    }
    private readonly record struct IndexEntry(ulong Address, uint Id, ulong Record);
    private sealed record ItemIndex(Table Table, uint Min, uint Max, uint Stride, ushort Count)
    {
        internal readonly Dictionary<uint, ushort> Packed = [];
        internal int Next;
        internal byte[]? Columns;
        internal byte[]? Palettes;
    }
}
