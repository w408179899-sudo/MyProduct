using System.Collections.Immutable;
using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowSkillBook(WowSkillMemory memory)
{
    private ImmutableDictionary<uint, string> _publishedNames = ImmutableDictionary<uint, string>.Empty;

    internal (ImmutableArray<LearnedSkill> Learned, bool PlayerComplete, ImmutableDictionary<uint, string> Names)
        Read(CancellationToken token, bool includePet = true)
    {
        var book = memory.Relative(memory.Layout.Book, 0xA8);
        var (learned, playerComplete) = ReadPlayerBook(book, token);
        var pets = includePet ? ReadPetBook(book) : [];
        var length = includePet ? 0x50 : 0x18;
        Require(memory.Relative(memory.Layout.Book + 0x58, length).AsSpan().SequenceEqual(book.AsSpan(0x58, length)),
            "技能簿在读取期间发生变化。");
        var names = ObserveNames(learned.Concat(pets), token);
        var entries = learned.Order().Select(id => new LearnedSkill(id, Name(id), false))
            .Concat(pets.Order().Select(id => new LearnedSkill(id, Name(id), true))).ToImmutableArray();
        return (entries, playerComplete, names);

        string Name(uint id) => names.TryGetValue(id, out var name) ? name : $"技能 #{id}";
    }

    internal bool HasSkinning(CancellationToken token)
    {
        var book = memory.Relative(memory.Layout.Book, 0x70);
        var (spells, complete) = ReadPlayerBook(book, token);
        var learned = spells.Contains(8613) || spells.Contains(1240952);
        Require((complete || learned) && memory.Relative(memory.Layout.Book + 0x58, 0x18).AsSpan()
            .SequenceEqual(book.AsSpan(0x58, 0x18)), "剥皮技能未核实");
        return learned;
    }

    internal void Accept(PublishedWowSnapshot<SkillNamesSnapshot> publication) => _publishedNames = publication.Value.Names;

    internal ImmutableDictionary<uint, string> ObserveNames(IEnumerable<uint> ids, CancellationToken token)
    {
        var requested = ids.ToHashSet();
        return ReadNames(requested.Where(id => !_publishedNames.ContainsKey(id)).ToHashSet(), token)
            .Concat(requested.Where(_publishedNames.ContainsKey).Select(id => KeyValuePair.Create(id, _publishedNames[id])))
            .ToImmutableDictionary();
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
                var expectedBucket = Mix(id) & ((uint)count - 1);
                var fault = id is 0 or > int.MaxValue ? "invalid_id" :
                    expectedBucket != (uint)index ? "bucket_mismatch" : !result.Add(id) ? "duplicate_id" : null;
                if (fault is not null)
                    throw new InvalidDataException($"已学技能记录不一致。{fault} id={id} bucket={index} expected={expectedBucket} buckets={count} row={seen.Count}/{publishedCount}");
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

    private static readonly IReadOnlyDictionary<uint, string> NoNames = ImmutableDictionary<uint, string>.Empty;

    private IReadOnlyDictionary<uint, string> ReadNames(HashSet<uint> ids, CancellationToken token)
    {
        if (ids.Count == 0) return NoNames;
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
            var packedRows = ReadUInt64LittleEndian(storage.AsSpan(8));
            Require(stride == 4 && low <= high, "技能名称表记录布局无效。");
            var indexCount = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xB8)), 1000000);
            var sparseCount = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xD8)), 500000);
            var found = new Dictionary<uint, string>();
            ReadIndex(0xB0, indexCount, 8, (tableRows, offset) =>
            {
                var row = tableRows.AsSpan(offset);
                var id = (ulong)ReadUInt32LittleEndian(row) + low;
                var rowNumber = ReadUInt16LittleEndian(row[4..]);
                if (id <= high && ids.Contains((uint)id) && rowNumber < physical && IsPointer(packedRows))
                    ReadName((uint)id, packedRows + stride * rowNumber);
            });
            ReadIndex(0xD0, sparseCount, 16, (tableRows, offset) =>
            {
                var row = tableRows.AsSpan(offset);
                var id = ReadUInt32LittleEndian(row);
                if (ids.Contains(id) && ReadUInt64LittleEndian(row[8..]) is var pointer && IsPointer(pointer))
                    ReadName(id, pointer);
            });
            Require(memory.Relative(memory.Layout.SpellNames + 0x160, 8).AsSpan().SequenceEqual(table.AsSpan(0x160)) &&
                memory.Read(data + 0xB0, 0x30).AsSpan().SequenceEqual(storage.AsSpan(0xB0)), "技能名称表在读取期间变化。");
            return found;

            void ReadIndex(int field, int count, int rowSize, Action<byte[], int> readRow)
            {
                if (count == 0) return;
                token.ThrowIfCancellationRequested();
                var address = ReadUInt64LittleEndian(storage.AsSpan(field));
                if (!IsPointer(address)) return;
                if (ReadRows(address, count)) return;

                // A short read on one page does not invalidate the other index rows.
                for (var remaining = count; remaining > 0;)
                {
                    token.ThrowIfCancellationRequested();
                    var pageBytes = (int)(0x1000 - (address & 0xFFF));
                    var rows = Math.Min(remaining, Math.Max(1, pageBytes / rowSize));
                    ReadRows(address, rows);
                    address += (uint)(rows * rowSize);
                    remaining -= rows;
                }

                bool ReadRows(ulong start, int rows)
                {
                    byte[] bytes;
                    try { bytes = memory.Read(start, rows * rowSize); }
                    catch (Exception error) when (IsReadIssue(error)) { return false; }
                    for (var offset = 0; offset < bytes.Length; offset += rowSize) readRow(bytes, offset);
                    return true;
                }
            }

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
        catch (Exception error) when (IsReadIssue(error)) { return NoNames; }
    }
}
