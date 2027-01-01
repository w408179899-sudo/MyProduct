using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct WowSpellRange(float Minimum, float Maximum, uint Flags)
{
    internal bool Contains(float distance, float reach)
    {
        var maximum = EffectiveMaximum(reach);
        var minimum = (Flags & 1) != 0 ? 0 : (Flags & 2) != 0 ? Minimum + MeleeReach(reach) : Minimum;
        return maximum == 0 || distance >= minimum && distance <= maximum;
    }

    internal float? ApproachRange(float distance, float reach)
    {
        var maximum = EffectiveMaximum(reach);
        return maximum > 0 && distance > maximum ? maximum : null;
    }

    private float EffectiveMaximum(float reach) => (Flags & 1) != 0 ? MeleeReach(reach) : Maximum;
    private static float MeleeReach(float reach) => Math.Max(5, reach + 1.3333334f);
}

internal sealed class WowSkillRanges(WowSkillMemory memory)
{
    private readonly Dictionary<uint, WowSpellRange> _published = [];
    private ushort? _difficulty;

    internal ushort ReadDifficulty() => ReadUInt16LittleEndian(memory.Relative(memory.Layout.WorldDifficulty, 2));

    // One instance per combat capture. Only published ranges may survive the capture.
    internal sealed class Sample(ushort difficulty)
    {
        internal ushort Difficulty { get; } = difficulty;
        internal byte[]? MiscTable;
        internal byte[]? MiscStorage;
        internal byte[]? RangeTable;
        internal byte[]? RangeStorage;
        internal Dictionary<(ulong Address, int Size), byte[]>? RangeIndexPages;
        internal byte[]? RangeColumns;
        internal byte[]? RangePalettes;
        internal Dictionary<ushort, WowSpellRange>? Ranges;
    }

    internal WowSpellRange? Read(uint id, Sample sample)
    {
        var difficulty = sample.Difficulty;
        if (_difficulty == difficulty && _published.TryGetValue(id, out var range)) return range;
        var row = FindMisc(id, difficulty);
        if (row == 0) return null;
        var table = sample.MiscTable ??= memory.Relative(memory.Layout.SpellMisc, 0x168);
        var storage = sample.MiscStorage ??= memory.Read(Pointer(table.AsSpan(0x160)), 0x4A);
        var index = checked((ushort)ReadField(table, storage, row, field: 5, unpackedOffset: 0x4C, bitBase: 0x44, unpackedSize: 2));
        if (index == 0) return default(WowSpellRange);
        var ranges = sample.Ranges ??= [];
        if (!ranges.TryGetValue(index, out range)) ranges[index] = range = ReadRange(index, sample);
        return range;
    }

    internal void Accept(PublishedWowSnapshot<CombatActionReadings> publication)
    {
        if (publication.Value.Difficulty is not { } difficulty) return;
        if (_difficulty != difficulty)
        {
            _published.Clear();
            _difficulty = difficulty;
        }
        foreach (var spell in publication.Value.Spells)
            if (spell.Range is { } range) _published[spell.SpellId] = range;
    }

    private ulong FindMisc(uint id, ushort difficulty)
    {
        Require(difficulty == ReadUInt16LittleEndian(memory.Relative(memory.Layout.CacheDifficulty, 2)),
            "技能详情缓存与当前难度不同。");
        var cache = Pointer(memory.Relative(memory.Layout.MiscCache, 8));
        var header = memory.Read(cache + 0x40, 16);
        var count = BoundedCount(ReadUInt64LittleEndian(header), 65536);
        if (count == 0) return 0;
        Require(BitOperations.IsPow2(count), "技能详情哈希容量无效。");
        var slot = Pointer(header.AsSpan(8)) + (Mix(id) & ((uint)count - 1)) * 8;
        var pointer = memory.UInt64(slot);
        var first = pointer;
        HashSet<ulong> visited = [];
        while (pointer != 0)
        {
            Require(visited.Add(pointer) && visited.Count <= 256, "技能详情哈希链无效。");
            var node = memory.Read(pointer, 24);
            if (ReadUInt32LittleEndian(node.AsSpan(8)) == id)
            {
                Require(memory.UInt64(slot) == first &&
                    memory.Read(cache + 0x40, 16).AsSpan().SequenceEqual(header), "技能详情索引在读取期间变化。");
                return Pointer(node.AsSpan(16));
            }
            pointer = ReadUInt64LittleEndian(node);
        }
        return 0;
    }

    private WowSpellRange ReadRange(ushort id, Sample sample)
    {
        var table = sample.RangeTable ??= memory.Relative(memory.Layout.SpellRange, 0x168);
        var storage = sample.RangeStorage ??= memory.Read(Pointer(table.AsSpan(0x160)), 0xC0);
        var first = ReadUInt32LittleEndian(storage.AsSpan(0x40));
        var last = ReadUInt32LittleEndian(storage.AsSpan(0x44));
        Require(id >= first && id <= last, "技能射程编号超出表范围。");
        var count = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xB8)), 16384);
        var index = TablePages.First(memory, Pointer(storage.AsSpan(0xB0)), count, 4, 3,
            entry => ReadUInt16LittleEndian(entry) == id - first, sample.RangeIndexPages ??= []);
        var row = index is null ? -1 : index[2];
        Require(row >= 0 && row < storage[0x48], "技能射程记录不在已验证的压缩存储中。");
        var stride = ReadUInt32LittleEndian(storage.AsSpan(0x38));
        Require(stride is >= 12 and <= 128, "技能射程记录长度无效。");
        var address = Pointer(storage.AsSpan(8)) + stride * (uint)row;
        // The index and stride above already establish that this is a packed row.
        // Fields 2..4 share the same bit base, and may even share a byte.
        var columns = sample.RangeColumns ??= memory.Read(Pointer(table.AsSpan(0x10)) + 2 * 0x18 + 8, 2 * 0x18 + 12);
        var flagField = Column(columns);
        var minField = Column(columns.AsSpan(0x18));
        var maxField = Column(columns.AsSpan(2 * 0x18));
        Require(minField.Mode == 4 && maxField.Mode == 4, "技能射程浮点存储模式无效。");
        var start = Math.Min(flagField.Start, Math.Min(minField.Start, maxField.Start));
        var end = Math.Max(flagField.End, Math.Max(minField.End, maxField.End));
        Require(8 + end <= stride, "技能射程字段超出压缩记录。");
        var packed = memory.Read(address + 8 + (uint)start, end - start);
        var flags = Decode(table, 2, flagField.Mode, flagField.Extract(packed, start), 1);
        var palettes = sample.RangePalettes ??= memory.Read(Pointer(table.AsSpan(0x40)) + 0x18, 16);
        var minimum = ReadPalette(Pointer(palettes), minField.Extract(packed, start));
        var maximum = ReadPalette(Pointer(palettes.AsSpan(8)), maxField.Extract(packed, start));
        Require(float.IsFinite(minimum) && float.IsFinite(maximum) && minimum >= 0 &&
            maximum >= minimum && maximum <= 1000, "技能射程字段无效。");
        return new(minimum, maximum, flags);

        float ReadPalette(ulong palette, uint entry) =>
            ReadSingleLittleEndian(memory.Read(palette + entry * 8UL, 4));
    }

    private uint ReadField(byte[] table, byte[] storage, ulong address, int field, uint unpackedOffset, uint bitBase, int unpackedSize)
    {
        var first = ReadUInt64LittleEndian(storage.AsSpan(8));
        var stride = ReadUInt32LittleEndian(storage.AsSpan(0x38));
        var count = ReadUInt16LittleEndian(storage.AsSpan(0x48));
        if (address < first || address - first >= (ulong)stride * count)
        {
            var raw = memory.Read(address + unpackedOffset, unpackedSize);
            return unpackedSize == 1 ? raw[0] : ReadUInt16LittleEndian(raw);
        }
        var info = Column(memory.Read(Pointer(table.AsSpan(0x10)) + (uint)field * 0x18 + 8, 12));
        Require((address - first) % stride + bitBase + (uint)info.End <= stride, "技能详情字段超出压缩记录。");
        var bytes = memory.Read(address + bitBase + (uint)info.Start, info.End - info.Start);
        return Decode(table, field, info.Mode, info.Extract(bytes, info.Start), unpackedSize);
    }

    private uint Decode(byte[] table, int field, uint mode, uint value, int unpackedSize)
    {
        switch (mode)
        {
            case 1: return value;
            case 3:
                var palette = Pointer(memory.Read(Pointer(table.AsSpan(0x28)) + (uint)field * 0x18, 8));
                var packed = memory.Read(palette + value * 4UL, unpackedSize);
                return unpackedSize == 1 ? packed[0] : ReadUInt16LittleEndian(packed);
            default: throw new InvalidDataException("技能属性读取遇到未识别的存储模式。");
        }
    }

    private static PackedColumn Column(ReadOnlySpan<byte> info)
    {
        var offset = ReadUInt32LittleEndian(info[4..]);
        var bits = ReadInt32LittleEndian(info[8..]);
        Require(offset < 1024 && bits is > 0 and <= 24, "技能属性位宽无效。");
        return new(ReadUInt32LittleEndian(info), (int)offset, bits);
    }

    private readonly record struct PackedColumn(uint Mode, int Offset, int Width)
    {
        internal int Start => Offset / 8;
        internal int End => (Offset + Width + 7) / 8;

        internal uint Extract(ReadOnlySpan<byte> data, int firstByte)
        {
            var bytes = data.Slice(Start - firstByte, End - Start);
            uint value = 0;
            for (var i = 0; i < bytes.Length; i++) value |= (uint)bytes[i] << (i * 8);
            return (value >> (Offset % 8)) & ((1u << Width) - 1);
        }
    }
}
