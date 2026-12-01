using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowMonsterFactionTable(ulong module, Func<ulong, int, byte[]> read)
{
    // 71139: UnitReaction's template lookup, and the active character's reputation state.
    private const uint TemplatesRva = 0x7F54A40;
    private const uint ReputationRva = 0x820D9C0;
    private const int ReputationStride = 16;
    private const int ReputationSlots = 1000;
    private const int AtWar = 2;
    private const int RowStride = 7;
    private const int FieldStride = 24;
    private const int MemberListSize = 8 * sizeof(uint);

    private readonly ulong _table = module + TemplatesRva;
    private byte[]? _header;
    private byte[]? _reputation;
    private byte[] _records = [];
    private Field[] _fields = [];
    private Dictionary<uint, int> _index = [];
    private Dictionary<uint, bool> _atWar = [];
    private readonly Dictionary<uint, bool> _eligible = [];
    private readonly Dictionary<uint, FactionTemplate> _templates = [];
    private readonly Dictionary<(int Column, uint Index), byte[]> _memberLists = [];
    private ulong _friendlyMasks;
    private ulong _memberPointers;

    internal bool AllowsTarget(WowMonsterPlayerFaction player, uint templateId)
    {
        if (_eligible.TryGetValue(templateId, out var eligible)) return eligible;
        if (_header is null) LoadTemplates();
        var target = Template(templateId);
        var forced = player.ForcedReaction(target.Faction);
        eligible = forced is { } reaction ? reaction < 4 : CanAttack(player, target);
        _eligible.Add(templateId, eligible);
        return eligible;
    }

    internal bool IsHostileToPlayer(WowMonsterPlayerFaction player, uint templateId)
    {
        if (_header is null) LoadTemplates();
        var actor = Template(player.TemplateId);
        var target = Template(templateId);
        return (target.EnemyMask & actor.GroupMask) != 0 || Includes(5, target.EnemyList, actor.Faction);
    }

    internal void Confirm()
    {
        Require(_header is null || read(_table, _header.Length).AsSpan().SequenceEqual(_header),
            "阵营模板表在读取期间变化。");
        Require(_reputation is null || read(module + ReputationRva, _reputation.Length).AsSpan().SequenceEqual(_reputation),
            "角色声望状态在读取期间变化。");
    }

    private bool CanAttack(WowMonsterPlayerFaction player, FactionTemplate target)
    {
        if ((target.Flags & 0x1000) != 0 && (player.PlayerFlags & 0x100) != 0) return true;
        if (_reputation is null) LoadReputation();
        if (_atWar.TryGetValue(target.Faction, out var atWar))
        {
            if ((player.UnitFlags2 & 4) == 0) return atWar;
            return (target.EnemyMask & Template(player.TemplateId).GroupMask) != 0;
        }

        var actor = Template(player.TemplateId);
        return !IsFriendly(target, actor) && !IsFriendly(actor, target);
    }

    private bool IsFriendly(FactionTemplate source, FactionTemplate target)
    {
        if ((source.EnemyMask & target.GroupMask) != 0 || Includes(5, source.EnemyList, target.Faction))
            return false;
        return (source.FriendMask & target.GroupMask) != 0 || Includes(6, source.FriendList, target.Faction);
    }

    private bool Includes(int column, uint index, uint faction)
    {
        if (faction == 0) return false;
        var key = (column, index);
        if (!_memberLists.TryGetValue(key, out var list))
        {
            var pointer = Pointer(read(_memberPointers + (uint)column * sizeof(ulong), sizeof(ulong)));
            Require(index < _fields[column].DataBytes / MemberListSize, "阵营关系列表索引无效。");
            list = read(pointer + index * MemberListSize, MemberListSize);
            _memberLists.Add(key, list);
        }
        for (var offset = 0; offset < list.Length; offset += sizeof(uint))
        {
            var member = ReadUInt16LittleEndian(list.AsSpan(offset));
            if (member == 0) break;
            if (member == faction) return true;
        }
        return false;
    }

    private FactionTemplate Template(uint id)
    {
        if (_templates.TryGetValue(id, out var template)) return template;
        Require(id != 0 && _index.TryGetValue(id, out _), "单位阵营模板未通过校验。");
        var row = _index[id];
        ulong bits = 0;
        for (var index = 0; index < RowStride; index++)
            bits |= (ulong)_records[row * RowStride + index] << (index * 8);
        uint Value(int column) => (uint)(bits >> _fields[column].Offset) & ((1u << _fields[column].Width) - 1);

        var maskIndex = Value(3);
        Require(maskIndex < _fields[3].DataBytes / sizeof(uint), "友方阵营掩码索引无效。");
        var friendMask = read(_friendlyMasks + maskIndex * sizeof(uint), sizeof(uint))[0];
        template = new(Value(0), Value(1), Value(2), friendMask, Value(4), Value(5), Value(6));
        _templates.Add(id, template);
        return template;
    }

    private void LoadTemplates()
    {
        int[] compression = [1, 5, 1, 3, 1, 4, 4];
        var header = read(_table, 0x168);
        var metadata = Pointer(read(Pointer(header.AsSpan(8)), sizeof(ulong)));
        Require(read(metadata, 16).AsSpan().SequenceEqual("FactionTemplate\0"u8) &&
            ReadUInt64LittleEndian(header.AsSpan(0x18)) == (uint)compression.Length, "阵营模板表身份无效。");
        var fields = read(Pointer(header.AsSpan(0x10)), compression.Length * FieldStride);
        _fields = new Field[compression.Length];
        for (var index = 0; index < _fields.Length; index++)
        {
            var field = fields.AsSpan(index * FieldStride, FieldStride);
            var offset = ReadInt32LittleEndian(field[12..]);
            var width = ReadInt32LittleEndian(field[16..]);
            Require(ReadInt32LittleEndian(field[8..]) == compression[index] &&
                offset is >= 0 and < 56 && width is > 0 and <= 16 && offset + width <= 56 &&
                (index < 5 || ReadInt32LittleEndian(field[20..]) == 8), "阵营模板字段布局无效。");
            _fields[index] = new(offset, width, ReadUInt32LittleEndian(field[4..]));
        }
        _friendlyMasks = Pointer(read(Pointer(header.AsSpan(0x28)) + 3 * FieldStride, sizeof(ulong)));
        _memberPointers = Pointer(header.AsSpan(0x40));
        var storage = read(Pointer(header.AsSpan(0x160)), 0xC0);
        var count = BoundedCount(ReadUInt32LittleEndian(storage.AsSpan(0x48)), 65533);
        var firstId = ReadUInt32LittleEndian(storage.AsSpan(0x40));
        var lastId = ReadUInt32LittleEndian(storage.AsSpan(0x44));
        var indexCount = BoundedCount(ReadUInt64LittleEndian(storage.AsSpan(0xB8)), 65536);
        Require(count > 0 && indexCount >= count && firstId is > 0 and <= int.MaxValue &&
            lastId >= firstId && lastId - firstId <= ushort.MaxValue &&
            ReadInt32LittleEndian(storage.AsSpan(0x38)) == RowStride, "阵营模板记录布局无效。");
        _records = read(Pointer(storage.AsSpan(8)), count * RowStride);
        var ids = read(Pointer(storage.AsSpan(0xB0)), indexCount * 4);
        var recordIndex = new Dictionary<uint, int>(indexCount);
        for (var offset = 0; offset < ids.Length; offset += 4)
        {
            var id = firstId + ReadUInt16LittleEndian(ids.AsSpan(offset));
            var row = ReadUInt16LittleEndian(ids.AsSpan(offset + 2));
            Require(id <= lastId, "阵营模板编号超出范围。");
            // Multiple IDs can reference the same physical record; special entries use a separate record store.
            if (row < count) Require(recordIndex.TryAdd(id, row), "阵营模板编号重复。");
        }
        _index = recordIndex;
        _header = header;
    }

    private void LoadReputation()
    {
        var rows = read(module + ReputationRva, ReputationSlots * ReputationStride);
        var atWar = new Dictionary<uint, bool>();
        for (var offset = 0; offset < rows.Length; offset += ReputationStride)
        {
            var id = ReadUInt32LittleEndian(rows.AsSpan(offset));
            if (id == 0) continue;
            var flags = ReadUInt16LittleEndian(rows.AsSpan(offset + 12));
            Require(atWar.TryAdd(id, (flags & AtWar) != 0), "角色声望阵营编号重复。");
        }
        _atWar = atWar;
        _reputation = rows;
    }

    private readonly record struct Field(int Offset, int Width, uint DataBytes);
    private readonly record struct FactionTemplate(uint Faction, uint Flags, uint GroupMask,
        uint FriendMask, uint EnemyMask, uint EnemyList, uint FriendList);
}

internal sealed record WowMonsterPlayerFaction(uint TemplateId, uint UnitFlags2, uint PlayerFlags, byte[] Overrides)
{
    internal int? ForcedReaction(uint faction)
    {
        if (faction == 0) return null;
        for (var offset = 0; offset < Overrides.Length; offset += 8)
        {
            if (ReadUInt32LittleEndian(Overrides.AsSpan(offset)) != faction) continue;
            var reaction = ReadInt32LittleEndian(Overrides.AsSpan(offset + 4));
            Require(reaction is >= 0 and <= 7, "角色强制阵营反应无效。");
            return reaction;
        }
        return null;
    }
}
