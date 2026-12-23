using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowMonsterReputation(ulong module, Func<ulong, int, byte[]> read)
{
    private const uint LookupRva = 0x2B6EB6D;
    private const uint StandingRva = 0x82B59C0;
    private const int StandingStride = 16;
    private const int StandingSlots = 1000;
    private const int FactionRowStride = 20;
    private const int ReputationIndexOffset = 8;
    private readonly Dictionary<(ulong Address, int Length), byte[]> _standing = [];
    private Dictionary<uint, int>? _rows;
    private readonly Dictionary<uint, int> _indices = [];
    private ulong _records;
    private ulong _factionTable;
    private byte[]? _factionHeader;

    internal bool? IsAtWar(uint faction)
    {
        if (faction == 0) return null;
        _rows ??= LoadRows();
        if (!_rows.TryGetValue(faction, out var rowNumber)) return FindSparseStanding(faction);
        if (rowNumber < 0) throw new InvalidDataException($"阵营声望编号重复（阵营 {faction}）。");
        if (!_indices.TryGetValue(faction, out var index))
        {
            index = (sbyte)read(_records + (uint)(rowNumber * FactionRowStride + ReputationIndexOffset), 1)[0];
            if (index < -1) throw new InvalidDataException($"阵营声望索引无效（阵营 {faction}，行 {rowNumber}，索引 {index}）。");
            _indices.Add(faction, index);
        }
        if (index == -1) return null;
        var row = ReadStanding(module + StandingRva + (uint)index * StandingStride, StandingStride);
        var id = ReadUInt32LittleEndian(row);
        Require(id == 0 || id == faction, "角色声望记录与阵营编号不一致。");
        return id == 0 ? null : AtWar(row);
    }

    internal void Confirm()
    {
        if (_factionHeader is { } header)
            Require(read(_factionTable, header.Length).AsSpan().SequenceEqual(header), "阵营声望索引在读取期间变化。");
        foreach (var ((address, length), expected) in _standing)
            Require(read(address, length).AsSpan().SequenceEqual(expected), "角色声望状态在读取期间变化。");
    }

    private Dictionary<uint, int> LoadRows()
    {
        const string signature = "48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 85 C0 74 ?? 48 8D 48 08 BA 02 00 00 00";
        var code = read(module + LookupRva, 26);
        Require(WowSkillSignatures.Matches(code, signature), "阵营声望索引特征码未匹配。");
        var tableRva = LookupRva + 7L + ReadInt32LittleEndian(code.AsSpan(3));
        Require(tableRva is > 0x1000 and < WowClientOffsets.ImageSize, "阵营声望表地址无效。");
        var table = module + (ulong)tableRva;
        var header = read(table, 0x168);
        var name = Pointer(read(Pointer(header.AsSpan(8)), sizeof(ulong)));
        Require(read(name, 8).AsSpan().SequenceEqual("Faction\0"u8) && ReadUInt64LittleEndian(header.AsSpan(0x18)) == 21,
            "阵营声望表身份无效。");
        var field = read(Pointer(header.AsSpan(0x10)) + 2 * 24, 24);
        Require(ReadInt32LittleEndian(field.AsSpan(8)) == 5 && ReadInt32LittleEndian(field.AsSpan(12)) == 0 &&
            ReadInt32LittleEndian(field.AsSpan(16)) == 8, "阵营声望索引字段布局无效。");

        var storage = read(Pointer(header.AsSpan(0x160)), 0xC0);
        var count = BoundedCount(ReadUInt32LittleEndian(storage.AsSpan(0x48)), 254);
        var first = ReadUInt32LittleEndian(storage.AsSpan(0x40));
        var last = ReadUInt32LittleEndian(storage.AsSpan(0x44));
        var idCount = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xB8)), 65536);
        Require(count > 0 && idCount >= count && first is > 0 and <= int.MaxValue && last >= first &&
            last - first <= ushort.MaxValue && ReadInt32LittleEndian(storage.AsSpan(0x38)) == FactionRowStride,
            "阵营声望记录布局无效。");
        _records = Pointer(storage.AsSpan(8));
        var ids = read(Pointer(storage.AsSpan(0xB0)), idCount * 4);
        var rows = new Dictionary<uint, int>(count);
        for (var offset = 0; offset < ids.Length; offset += 4)
        {
            var entry = ids.AsSpan(offset);
            var id = first + ReadUInt16LittleEndian(entry);
            Require(id <= last, "阵营声望编号超出范围。");
            var row = entry[2]; // The client uses a byte index for this storage and handles sparse entries separately.
            if (row >= count) continue;
            // A duplicate makes only this faction ambiguous. Never choose either row.
            if (!rows.TryAdd(id, row)) rows[id] = -1;
        }
        _factionTable = table;
        _factionHeader = header;
        return rows;
    }

    private bool? FindSparseStanding(uint faction)
    {
        var end = module + StandingRva + StandingSlots * StandingStride;
        Exception? unread = null;
        for (var address = module + StandingRva; address < end;)
        {
            var length = (int)Math.Min(end - address, 0x1000 - (address & 0xFFF));
            try
            {
                var chunk = ReadStanding(address, length);
                for (var offset = 0; offset < length; offset += StandingStride)
                {
                    var row = chunk.AsSpan(offset, StandingStride);
                    if (ReadUInt32LittleEndian(row) == faction) return AtWar(row);
                }
            }
            catch (Exception error) when (IsReadIssue(error)) { unread ??= error; }
            address += (uint)length;
        }
        if (unread is not null)
            throw new InvalidDataException("无法确认稀疏阵营的声望记录。", unread);
        return null;
    }

    private byte[] ReadStanding(ulong address, int length)
    {
        if (_standing.TryGetValue((address, length), out var snapshot)) return snapshot;
        var bytes = read(address, length);
        _standing[(address, length)] = bytes;
        return bytes;
    }

    private static bool AtWar(ReadOnlySpan<byte> row) => (ReadUInt16LittleEndian(row[12..]) & 2) != 0;
}
