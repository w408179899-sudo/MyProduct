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

    internal WowSpellRange? Read(uint id, ushort difficulty)
    {
        if (_difficulty == difficulty && _published.TryGetValue(id, out var range)) return range;
        var row = FindMisc(id, difficulty);
        if (row == 0) return null;
        var table = memory.Relative(memory.Layout.SpellMisc, 0x168);
        var index = checked((ushort)ReadField(table, row, field: 5, unpackedOffset: 0x4C, bitBase: 0x44, unpackedSize: 2));
        return index == 0 ? default(WowSpellRange) : ReadRange(index);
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

    private WowSpellRange ReadRange(ushort id)
    {
        var table = memory.Relative(memory.Layout.SpellRange, 0x168);
        var storage = memory.Read(Pointer(table.AsSpan(0x160)), 0xC0);
        var first = ReadUInt32LittleEndian(storage.AsSpan(0x40));
        var last = ReadUInt32LittleEndian(storage.AsSpan(0x44));
        Require(id >= first && id <= last, "技能射程编号超出表范围。");
        var count = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xB8)), 16384);
        var index = memory.Read(Pointer(storage.AsSpan(0xB0)), count * 4);
        var row = -1;
        for (var p = 0; p < index.Length; p += 4)
            if (ReadUInt16LittleEndian(index.AsSpan(p)) == id - first) { row = index[p + 2]; break; }
        Require(row >= 0 && row < storage[0x48], "技能射程记录不在已验证的压缩存储中。");
        var stride = ReadUInt32LittleEndian(storage.AsSpan(0x38));
        Require(stride is >= 12 and <= 128, "技能射程记录长度无效。");
        var address = Pointer(storage.AsSpan(8)) + stride * (uint)row;
        var flags = ReadField(table, address, field: 2, unpackedOffset: 8, bitBase: 8, unpackedSize: 1);
        var minimum = ReadPalette(3, 0x18);
        var maximum = ReadPalette(4, 0x20);
        Require(float.IsFinite(minimum) && float.IsFinite(maximum) && minimum >= 0 &&
            maximum >= minimum && maximum <= 1000, "技能射程字段无效。");
        return new(minimum, maximum, flags);

        float ReadPalette(int field, uint slot)
        {
            var column = memory.Read(Pointer(table.AsSpan(0x10)) + (uint)field * 0x18, 0x18);
            Require(ReadUInt32LittleEndian(column.AsSpan(8)) == 4, "技能射程浮点存储模式无效。");
            var entry = Bits(address + 8, column);
            var palette = Pointer(memory.Read(Pointer(table.AsSpan(0x40)) + slot, 8));
            return ReadSingleLittleEndian(memory.Read(palette + entry * 8UL, 4));
        }
    }

    private uint ReadField(byte[] table, ulong address, int field, uint unpackedOffset, uint bitBase, int unpackedSize)
    {
        var storage = memory.Read(Pointer(table.AsSpan(0x160)), 0x4A);
        var first = ReadUInt64LittleEndian(storage.AsSpan(8));
        var stride = ReadUInt32LittleEndian(storage.AsSpan(0x38));
        var count = ReadUInt16LittleEndian(storage.AsSpan(0x48));
        if (address < first || address - first >= (ulong)stride * count)
        {
            var raw = memory.Read(address + unpackedOffset, unpackedSize);
            return unpackedSize == 1 ? raw[0] : ReadUInt16LittleEndian(raw);
        }
        var info = memory.Read(Pointer(table.AsSpan(0x10)) + (uint)field * 0x18, 0x18);
        var value = Bits(address + bitBase, info);
        switch (ReadUInt32LittleEndian(info.AsSpan(8)))
        {
            case 1: return value;
            case 3:
                var palette = Pointer(memory.Read(Pointer(table.AsSpan(0x28)) + (uint)field * 0x18, 8));
                var packed = memory.Read(palette + value * 4UL, unpackedSize);
                return unpackedSize == 1 ? packed[0] : ReadUInt16LittleEndian(packed);
            default: throw new InvalidDataException("技能属性读取遇到未识别的存储模式。");
        }
    }

    private uint Bits(ulong address, byte[] info)
    {
        var offset = ReadUInt32LittleEndian(info.AsSpan(0xC));
        var bits = ReadInt32LittleEndian(info.AsSpan(0x10));
        Require(offset < 1024 && bits is > 0 and <= 24, "技能属性位宽无效。");
        var start = (int)(offset % 8);
        var bytes = memory.Read(address + offset / 8, (start + bits + 7) / 8);
        uint value = 0;
        for (var i = 0; i < bytes.Length; i++) value |= (uint)bytes[i] << (i * 8);
        return (value >> start) & ((1u << bits) - 1);
    }
}
