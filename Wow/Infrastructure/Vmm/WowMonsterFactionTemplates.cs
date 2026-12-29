using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed class FactionTemplateUnavailableException(string message) : IOException(message);

// Readers own a single capture's device lease. Only DB2 data can cross captures.
internal sealed class WowMonsterFactionTemplates(ulong module, Func<ulong, int, byte[]> read)
{
    private const uint TemplatesRva = 0x7FFCA40; // UnitReaction faction template storage, 71619 RIP reference.
    private const int PageSize = 0x1000;
    private const int IndexStride = 2 * sizeof(ushort);
    private const int RowStride = 7;
    private const int FieldStride = 24;
    private const int MemberListSize = 8 * sizeof(uint);
    private const int StorageActivityStart = 0x68;
    private const int StorageActivityEnd = StorageActivityStart + 3 * sizeof(uint);
    private readonly ulong _table = module + TemplatesRva;
    private Table? _current;
    private Action<Table?>? _save;

    internal sealed class SessionCache(ulong moduleBase)
    {
        private Table? _verified;

        internal WowMonsterFactionTemplates Open(Func<ulong, int, byte[]> currentRead) =>
            new(moduleBase, currentRead) { _current = _verified, _save = table => _verified = table };
    }

    internal void Refresh()
    {
        var header = Read(_table, 0x168);
        var storage = Read(Pointer(header.AsSpan(0x160)), 0xC0);
        if (_current is { IndexComplete: true } complete && complete.Matches(header, storage)) return;
        var table = _current is { } last && last.Matches(header, storage)
            ? last : ReadLayout(header, storage);
        try
        {
            ReadMissingIndexPages(table);
            Confirm(table);
            _current = table;
            _save?.Invoke(table);
        }
        catch
        {
            _current = null;
            _save?.Invoke(null);
            throw;
        }
    }

    internal void Confirm()
    {
        if (_current is { } table) Confirm(table);
    }

    internal FactionTemplate Template(uint id)
    {
        var table = Current();
        if (table.Templates.TryGetValue(id, out var template)) return template;
        if (!table.Index.TryGetValue(id, out var record))
        {
            if (table.IndexIssue is { } issue && id >= table.FirstId && id <= table.LastId)
                throw new FactionTemplateUnavailableException($"阵营模板 {id} 尚未核实。{issue}");
            throw new InvalidDataException("单位阵营模板未通过校验。");
        }

        try
        {
            var row = Read(table.Records + (ulong)record * RowStride, RowStride);
            ulong bits = 0;
            for (var b = 0; b < row.Length; b++) bits |= (ulong)row[b] << (b * 8);
            uint Value(int column) => (uint)(bits >> table.Fields[column].Offset & ((1u << table.Fields[column].Width) - 1));
            var maskIndex = Value(3);
            Require(maskIndex < table.Fields[3].DataBytes / sizeof(uint), "友方阵营掩码索引无效。");
            var friendMask = Read(table.FriendlyMasks + maskIndex * sizeof(uint), sizeof(uint))[0];
            template = new(Value(0), Value(1), Value(2), friendMask, Value(4), Value(5), Value(6));
            table.Templates.Add(id, template);
            return template;
        }
        catch (Exception error) when (IsReadIssue(error))
        {
            throw new FactionTemplateUnavailableException($"阵营模板 {id} 读取失败。{error.Message}");
        }
    }

    internal bool Includes(int column, uint index, uint faction)
    {
        if (faction == 0) return false;
        var table = Current();
        var key = (column, index);
        if (!table.MemberLists.TryGetValue(key, out var list))
        {
            try
            {
                var pointer = Pointer(Read(table.MemberPointers + (uint)column * sizeof(ulong), sizeof(ulong)));
                Require(index < table.Fields[column].DataBytes / MemberListSize, "阵营关系列表索引无效。");
                list = Read(pointer + index * MemberListSize, MemberListSize);
                table.MemberLists.Add(key, list);
            }
            catch (Exception error) when (IsReadIssue(error))
            {
                throw new FactionTemplateUnavailableException($"阵营关系列表读取失败。{error.Message}");
            }
        }
        for (var offset = 0; offset < list.Length; offset += sizeof(uint))
        {
            var member = ReadUInt16LittleEndian(list.AsSpan(offset));
            if (member == 0) break;
            if (member == faction) return true;
        }
        return false;
    }

    private Table ReadLayout(byte[] header, byte[] storage)
    {
        int[] compression = [1, 5, 1, 3, 1, 4, 4];
        var metadata = Pointer(Read(Pointer(header.AsSpan(8)), sizeof(ulong)));
        Require(Read(metadata, 16).AsSpan().SequenceEqual("FactionTemplate\0"u8) &&
            ReadUInt64LittleEndian(header.AsSpan(0x18)) == (uint)compression.Length, "阵营模板表身份无效。");
        var fields = Read(Pointer(header.AsSpan(0x10)), compression.Length * FieldStride);
        var schema = new Field[compression.Length];
        for (var index = 0; index < schema.Length; index++)
        {
            var field = fields.AsSpan(index * FieldStride);
            var offset = ReadInt32LittleEndian(field[12..]);
            var width = ReadInt32LittleEndian(field[16..]);
            Require(ReadInt32LittleEndian(field[8..]) == compression[index] &&
                offset is >= 0 and < 56 && width is > 0 and <= 16 && offset + width <= 56 &&
                (index < 5 || ReadInt32LittleEndian(field[20..]) == 8), "阵营模板字段布局无效。");
            schema[index] = new(offset, width, ReadUInt32LittleEndian(field[4..]));
        }
        var count = BoundedCount(ReadUInt32LittleEndian(storage.AsSpan(0x48)), 65533);
        var first = ReadUInt32LittleEndian(storage.AsSpan(0x40));
        var last = ReadUInt32LittleEndian(storage.AsSpan(0x44));
        var indexCount = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xB8)), 65536);
        var indexAddress = Pointer(storage.AsSpan(0xB0));
        Require(count > 0 && indexCount >= count && first is > 0 and <= int.MaxValue &&
            last >= first && last - first <= ushort.MaxValue && indexAddress % IndexStride == 0 &&
            ReadInt32LittleEndian(storage.AsSpan(0x38)) == RowStride, "阵营模板记录布局无效。");
        var masks = Pointer(Read(Pointer(header.AsSpan(0x28)) + 3 * FieldStride, sizeof(ulong)));
        return new(header, storage, schema, count, first, last, indexCount, indexAddress, Pointer(storage.AsSpan(8)),
            masks, Pointer(header.AsSpan(0x40)));
    }

    private void ReadMissingIndexPages(Table table)
    {
        table.IndexIssue = null;
        if (table.IndexComplete) return;
        var end = table.IndexAddress + (ulong)table.IndexCount * IndexStride;
        for (var address = table.IndexAddress; address < end;)
        {
            var page = address;
            var length = (int)Math.Min(end - page, PageSize - page % PageSize);
            address += (uint)length;
            if (table.IndexPages.Contains(page)) continue;
            Dictionary<uint, int> entries;
            try { entries = ReadIndexPage(table, page, length); }
            catch (Exception error) when (IsReadIssue(error))
            {
                var firstRow = (page - table.IndexAddress) / IndexStride + 1;
                table.IndexIssue ??= $"阵营模板索引第 {firstRow}/{table.IndexCount} 项起的 {length} 字节未通过校验。{error.Message}";
                continue;
            }
            // A conflict between two otherwise valid pages is still ambiguous. Reject the table.
            foreach (var (id, record) in entries)
                Require(table.Index.TryAdd(id, record), "阵营模板编号重复。");
            table.IndexPages.Add(page);
        }
        table.IndexComplete = table.IndexIssue is null;
    }

    private Dictionary<uint, int> ReadIndexPage(Table table, ulong page, int length)
    {
        // Even a full-length page can contain invalid data. Validate it before touching the session cache.
        var bytes = Read(page, length);
        var entries = new Dictionary<uint, int>(length / IndexStride);
        for (var offset = 0; offset < length; offset += IndexStride)
        {
            var id = table.FirstId + ReadUInt16LittleEndian(bytes.AsSpan(offset));
            var record = ReadUInt16LittleEndian(bytes.AsSpan(offset + sizeof(ushort)));
            Require(id <= table.LastId, "阵营模板编号超出范围。");
            // The client uses a separate record store for special rows.
            if (record < table.RecordCount) Require(entries.TryAdd(id, record), "阵营模板编号重复。");
        }
        return entries;
    }

    private void Confirm(Table table)
    {
        Require(Read(_table, table.Header.Length).AsSpan().SequenceEqual(table.Header) &&
            table.MatchesStorage(Read(Pointer(table.Header.AsSpan(0x160)), table.Storage.Length)),
            "阵营模板表在读取期间变化。");
    }

    private byte[] Read(ulong address, int length)
    {
        var bytes = read(address, length);
        if (bytes.Length != length) throw new IOException($"阵营模板读取不完整（{bytes.Length}/{length} 字节）。");
        return bytes;
    }

    private Table Current() => _current ?? throw new InvalidOperationException("阵营模板尚未加载。");

    private sealed record Table(byte[] Header, byte[] Storage, Field[] Fields, int RecordCount, uint FirstId, uint LastId,
        int IndexCount, ulong IndexAddress, ulong Records, ulong FriendlyMasks, ulong MemberPointers)
    {
        internal Dictionary<uint, int> Index { get; } = [];
        internal HashSet<ulong> IndexPages { get; } = [];
        internal Dictionary<uint, FactionTemplate> Templates { get; } = [];
        internal Dictionary<(int Column, uint Index), byte[]> MemberLists { get; } = [];
        internal string? IndexIssue { get; set; }
        internal bool IndexComplete { get; set; }

        internal bool Matches(byte[] header, byte[] storage) =>
            Header.AsSpan().SequenceEqual(header) && MatchesStorage(storage);

        // On 71139 these words change during reads while the template layout and rows stay stable.
        internal bool MatchesStorage(ReadOnlySpan<byte> storage) =>
            Storage.AsSpan(0, StorageActivityStart).SequenceEqual(storage[..StorageActivityStart]) &&
            Storage.AsSpan(StorageActivityEnd).SequenceEqual(storage[StorageActivityEnd..]);
    }

    private readonly record struct Field(int Offset, int Width, uint DataBytes);
    internal readonly record struct FactionTemplate(uint Faction, uint Flags, uint GroupMask,
        uint FriendMask, uint EnemyMask, uint EnemyList, uint FriendList);
}
