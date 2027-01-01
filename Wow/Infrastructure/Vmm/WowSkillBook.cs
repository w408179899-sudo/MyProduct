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
        var book = memory.Relative(memory.Layout.Book, includePet ? 0xA8 : 0x70);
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
        var offset = memory.Layout.Book + 0x58;
        var header = memory.Relative(offset, 24);
        var count = BoundedCount(ReadUInt64LittleEndian(header), 65536);
        var published = BoundedCount(ReadUInt64LittleEndian(header.AsSpan(16)), 65536);
        Require(count == 0 ? published == 0 : BitOperations.IsPow2(count), "技能簿哈希表桶数量无效。");
        Exception? failure = null;
        var learned = false;
        if (count > 0)
        {
            var buckets = Pointer(header.AsSpan(8));
            var mask = (uint)count - 1;
            var first = Mix(8613) & mask;
            var second = Mix(1240952) & mask;
            learned = CheckBucket(first) || (second != first && CheckBucket(second));

            bool CheckBucket(ulong bucket)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var address = buckets + bucket * 8;
                    var head = memory.UInt64(address);
                    HashSet<ulong> seen = [];
                    var found = false;
                    for (var node = head; node != 0;)
                    {
                        token.ThrowIfCancellationRequested();
                        Require(seen.Add(node) && seen.Count <= published, "已学技能簿链表无效。");
                        var row = memory.Read(node, 12);
                        var id = ReadUInt32LittleEndian(row.AsSpan(8));
                        Require(id is > 0 and <= int.MaxValue && (Mix(id) & mask) == bucket, "技能簿桶与技能不符。");
                        if (id is 8613 or 1240952) { found = true; break; }
                        node = ReadUInt64LittleEndian(row);
                    }
                    Require(memory.UInt64(address) == head, "技能簿桶指针已变化。");
                    return found;
                }
                catch (Exception error) when (IsReadIssue(error))
                {
                    failure ??= error;
                    return false;
                }
            }
        }
        if (!learned && failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        Require(memory.Relative(offset, 24).AsSpan().SequenceEqual(header), "剥皮技能未核实");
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
        HashSet<uint> result = [];
        HashSet<ulong> seen = [];
        var complete = true;
        var verifiedPages = 0;
        Exception? missing = null;
        for (var start = 0; start < count;)
        {
            token.ThrowIfCancellationRequested();
            var address = buckets + (uint)(start * 8);
            var batch = TablePages.Batch(address, count - start, 8);
            var first = start;
            start += batch;
            byte[] raw;
            try { raw = memory.Read(address, batch * 8); }
            catch (Exception error) when (IsReadIssue(error))
            {
                missing ??= error;
                complete = false;
                continue;
            }
            var page = new HashSet<uint>();
            for (var index = first; index < start; index++)
            {
                var node = ReadUInt64LittleEndian(raw.AsSpan((index - first) * 8));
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
                        expectedBucket != (uint)index ? "bucket_mismatch" : !page.Add(id) ? "duplicate_id" : null;
                    if (fault is not null)
                        throw new InvalidDataException($"已学技能记录不一致。{fault} id={id} bucket={index} expected={expectedBucket} buckets={count} row={seen.Count}/{publishedCount}");
                    node = ReadUInt64LittleEndian(row);
                }
            }
            byte[] current;
            try { current = memory.Read(address, raw.Length); }
            catch (Exception error) when (IsReadIssue(error))
            {
                missing ??= error;
                complete = false;
                continue;
            }
            Require(current.AsSpan().SequenceEqual(raw), "技能簿桶指针发生变化。");
            verifiedPages++;
            result.UnionWith(page);
        }
        if (verifiedPages == 0 && missing != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(missing);
        Require(!complete || result.Count == publishedCount, "技能簿记录数量发生变化。");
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
            var storage = memory.Read(data, 0xC0);
            var stride = ReadUInt32LittleEndian(storage.AsSpan(0x38));
            var low = ReadUInt32LittleEndian(storage.AsSpan(0x40));
            var high = ReadUInt32LittleEndian(storage.AsSpan(0x44));
            var physical = ReadUInt16LittleEndian(storage.AsSpan(0x48));
            var packedRows = ReadUInt64LittleEndian(storage.AsSpan(8));
            Require(stride == 4 && low <= high, "技能名称表记录布局无效。");
            var denseIds = ids.Count(id => id >= low && id <= high);
            var found = new Dictionary<uint, string>();
            if (denseIds > 0 && physical != 0 && IsPointer(packedRows)) ReadIndex(storage.AsSpan(0xB0), 1000000, 8, denseIds, (tableRows, offset) =>
            {
                var row = tableRows.AsSpan(offset);
                var id = (ulong)ReadUInt32LittleEndian(row) + low;
                var rowNumber = ReadUInt16LittleEndian(row[4..]);
                if (id <= high && ids.Contains((uint)id) && rowNumber < physical && IsPointer(packedRows))
                    ReadName((uint)id, packedRows + stride * rowNumber);
            });
            byte[]? sparse = null;
            if (found.Count < ids.Count)
            {
                try { sparse = memory.Read(data + 0xD0, 16); }
                catch (Exception error) when (IsReadIssue(error)) { }
            }
            if (sparse is not null) ReadIndex(sparse, 500000, 16, ids.Count, (tableRows, offset) =>
            {
                var row = tableRows.AsSpan(offset);
                var id = ReadUInt32LittleEndian(row);
                if (ids.Contains(id) && ReadUInt64LittleEndian(row[8..]) is var pointer && IsPointer(pointer))
                    ReadName(id, pointer);
            });
            Require(memory.Relative(memory.Layout.SpellNames + 0x160, 8).AsSpan().SequenceEqual(table.AsSpan(0x160)) &&
                memory.Read(data + 0xB0, 16).AsSpan().SequenceEqual(storage.AsSpan(0xB0)) &&
                (sparse is null || memory.Read(data + 0xD0, 16).AsSpan().SequenceEqual(sparse)), "技能名称表在读取期间变化。");
            return found;

            void ReadIndex(ReadOnlySpan<byte> header, int maximum, int rowSize, int needed, Action<byte[], int> readRow)
            {
                var count = BoundedCount(ReadUInt64LittleEndian(header[8..]), maximum);
                var address = ReadUInt64LittleEndian(header);
                if (!IsPointer(address)) return;
                // Probe one page first. Bound later batches without making a DMA call for every page.
                for (var remaining = count; remaining > 0 && found.Count < needed;)
                {
                    token.ThrowIfCancellationRequested();
                    var page = TablePages.Batch(address, remaining, rowSize);
                    var rows = remaining == count ? page : Math.Min(remaining, 65536 / rowSize);
                    if (!ReadRows(address, rows) && rows > page)
                    {
                        // Retry only the failed batch page by page, preserving names from other pages.
                        for (var offset = 0; offset < rows && found.Count < needed;)
                        {
                            token.ThrowIfCancellationRequested();
                            var start = address + (uint)(offset * rowSize);
                            var size = TablePages.Batch(start, rows - offset, rowSize);
                            ReadRows(start, size);
                            offset += size;
                        }
                    }
                    address += (uint)(rows * rowSize);
                    remaining -= rows;
                }

                bool ReadRows(ulong start, int rows)
                {
                    byte[] bytes;
                    try { bytes = memory.Read(start, rows * rowSize); }
                    catch (Exception error) when (IsReadIssue(error)) { return false; }
                    for (var offset = 0; offset < bytes.Length && found.Count < needed; offset += rowSize) readRow(bytes, offset);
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
