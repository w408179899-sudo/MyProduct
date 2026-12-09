using System.Collections.Immutable;
using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowSkillBook(WowSkillMemory memory)
{
    private readonly Dictionary<uint, string> _verifiedNames = [];

    internal (ImmutableArray<LearnedSkill> Learned, bool PlayerComplete) Read(CancellationToken token, bool includePet = true)
    {
        var book = memory.Relative(memory.Layout.Book, 0xA8);
        var (learned, playerComplete) = ReadPlayerBook(book, token);
        var pets = includePet ? ReadPetBook(book) : [];
        var length = includePet ? 0x50 : 0x18;
        Require(memory.Relative(memory.Layout.Book + 0x58, length).AsSpan().SequenceEqual(book.AsSpan(0x58, length)),
            "技能簿在读取期间发生变化。");
        ReadNames(learned.Concat(pets).ToHashSet(), token);
        var entries = learned.Order().Select(id => new LearnedSkill(id, Name(id), false))
            .Concat(pets.Order().Select(id => new LearnedSkill(id, Name(id), true))).ToImmutableArray();
        return (entries, playerComplete);
    }

    private string Name(uint id) => _verifiedNames.TryGetValue(id, out var name) ? name : $"技能 #{id}";

    internal IReadOnlyDictionary<uint, string> ObserveNames(IEnumerable<uint> ids, CancellationToken token)
    {
        ReadNames(ids.ToHashSet(), token);
        return _verifiedNames;
    }

    internal (HashSet<uint> Skills, bool Complete) ReadPlayerBook(byte[] book, CancellationToken token)
    {
        var count = BoundedCount(ReadUInt64LittleEndian(book.AsSpan(0x58)), 65536);
        var publishedCount = BoundedCount(ReadUInt64LittleEndian(book.AsSpan(0x68)), 65536);
        if (count == 0)
        {
            Require(publishedCount == 0, "已学技能簿数量不一致。");
            return ([], true);
        }
        Require(BitOperations.IsPow2(count), "技能簿哈希表桶数量无效。");
        var buckets = Pointer(book.AsSpan(0x60));
        var raw = memory.Read(buckets, count * 8);
        HashSet<uint> result = [];
        HashSet<ulong> seen = [];
        var complete = true;
        for (var index = 0; index < count; index++)
        {
            var node = ReadUInt64LittleEndian(raw.AsSpan(index * 8));
            while (node != 0)
            {
                token.ThrowIfCancellationRequested();
                Require(seen.Add(node) && seen.Count <= publishedCount, "已学技能簿链表无效。");
                byte[] row;
                try { row = memory.Read(node, 12); }
                catch (Exception error) when (IsReadIssue(error))
                {
                    complete = false;
                    break;
                }
                var id = ReadUInt32LittleEndian(row.AsSpan(8));
                Require(id is > 0 and <= int.MaxValue && (Mix(id) & ((uint)count - 1)) == (uint)index && result.Add(id),
                    "已学技能记录不一致。");
                node = ReadUInt64LittleEndian(row);
            }
        }
        Require((!complete || result.Count == publishedCount) && memory.Read(buckets, raw.Length).AsSpan().SequenceEqual(raw),
            "技能簿记录数量或桶指针发生变化。");
        return (result, complete);
    }

    private HashSet<uint> ReadPetBook(byte[] book)
    {
        var count = BoundedCount(ReadUInt32LittleEndian(book.AsSpan(0x98)), 4096);
        if (count == 0) return [];
        var array = Pointer(book.AsSpan(0xA0));
        var rows = memory.Read(array, count * 8);
        HashSet<uint> result = [];
        for (var index = 0; index < count; index++)
        {
            var slot = ReadUInt64LittleEndian(rows.AsSpan(index * 8));
            if (slot == 0) continue;
            var record = memory.Read(slot, 12);
            var kind = ReadUInt32LittleEndian(record.AsSpan(4));
            var action = ReadUInt32LittleEndian(record.AsSpan(8));
            var id = kind switch
            {
                1 => action,
                3 when ((action >> 24) & 0x3F) == 1 => action & 0xFFFFFF,
                _ => 0u
            };
            if (id is > 0 and <= int.MaxValue) result.Add(id);
        }
        Require(memory.Read(array, rows.Length).AsSpan().SequenceEqual(rows), "宝宝技能簿在读取期间发生变化。");
        return result;
    }

    private void ReadNames(HashSet<uint> ids, CancellationToken token)
    {
        ids.ExceptWith(_verifiedNames.Keys);
        if (ids.Count == 0) return;
        try
        {
            var table = memory.Relative(memory.Layout.SpellNames, 0x168);
            var meta = Pointer(table.AsSpan(8));
            Require(memory.String(memory.UInt64(meta), 64) == "SpellName", "技能名称表身份无效。");
            var data = Pointer(table.AsSpan(0x160));
            var storage = memory.Read(data, 0xE0);
            var stride = ReadUInt32LittleEndian(storage.AsSpan(0x38));
            var low = ReadUInt32LittleEndian(storage.AsSpan(0x40));
            var high = ReadUInt32LittleEndian(storage.AsSpan(0x44));
            var physical = ReadUInt16LittleEndian(storage.AsSpan(0x48));
            Require(stride == 4 && low <= high, "技能名称表记录布局无效。");
            var indexCount = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xB8)), 1000000);
            var sparseCount = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xD8)), 500000);
            var index = indexCount == 0 ? [] : memory.Read(Pointer(storage.AsSpan(0xB0)), indexCount * 8);
            var sparse = sparseCount == 0 ? [] : memory.Read(Pointer(storage.AsSpan(0xD0)), sparseCount * 16);
            var found = new Dictionary<uint, string>();
            for (var offset = 0; offset < index.Length; offset += 8)
            {
                var row = index.AsSpan(offset);
                var id = (ulong)ReadUInt32LittleEndian(row) + low;
                var rowNumber = ReadUInt16LittleEndian(row[4..]);
                if (id <= high && ids.Contains((uint)id) && rowNumber < physical)
                    ReadName((uint)id, Pointer(storage.AsSpan(8)) + stride * rowNumber);
            }
            for (var offset = 0; offset < sparse.Length; offset += 16)
            {
                var row = sparse.AsSpan(offset);
                var id = ReadUInt32LittleEndian(row);
                if (ids.Contains(id) && ReadUInt64LittleEndian(row[8..]) is var pointer && IsPointer(pointer))
                    ReadName(id, pointer);
            }
            Require(memory.Relative(memory.Layout.SpellNames + 0x160, 8).AsSpan().SequenceEqual(table.AsSpan(0x160)) &&
                memory.Read(data + 0xB0, 0x30).AsSpan().SequenceEqual(storage.AsSpan(0xB0)), "技能名称表在读取期间变化。");
            foreach (var entry in found) _verifiedNames[entry.Key] = entry.Value;

            void ReadName(uint id, ulong address)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var displacement = ReadInt32LittleEndian(memory.Read(address, 4));
                    if (displacement == 0) return;
                    var name = memory.String((ulong)((long)address + displacement), 192).Trim();
                    if (name.Length != 0 && !name.Any(char.IsControl)) found[id] = name;
                }
                catch (Exception error) when (IsReadIssue(error)) { }
            }
        }
        catch (Exception error) when (IsReadIssue(error)) { }
    }
}
