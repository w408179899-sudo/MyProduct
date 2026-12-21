using Wow.Core.Paths;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowCampNpcObservationSource
{
    SkillObservation<CampNpcSurvey> ObserveCampNpcs(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader : IWowCampNpcObservationSource
{
    public SkillObservation<CampNpcSurvey> ObserveCampNpcs(SkillGameSession session, CancellationToken token) =>
        _units.ReadCampNpcs(session, TaxiLayout() ?? throw new IOException("当前客户端飞行管理员布局尚未核实。"), token);
}

internal sealed partial class WowSkillUnits
{
    internal SkillObservation<CampNpcSurvey> ReadCampNpcs(SkillGameSession session, WowTaxiLayout taxi, CancellationToken token)
    {
        const int stride = 32;
        var world = memory.Layout.World;
        var manager = Pointer(memory.Relative(world.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var playerFaction = Faction(player.Object);
        var factions = new WowMonsterFactionTable(memory.ModuleAddress(0), memory.Read);
        var hostility = new Dictionary<uint, bool>();
        var table = manager + 0x88;
        var header = memory.Read(table, 16);
        var size = BoundedCount(ReadUInt64LittleEndian(header), 524288) * stride;
        var address = size == 0 ? 0 : Pointer(header.AsSpan(8));
        var slots = MonsterObjectSlots.Read(size, stride, (offset, length) => memory.Read(address + (uint)offset, length), token);
        var npcs = new Dictionary<Guid, CampNpc>();
        var skipped = 0;
        for (var offset = 0; offset < size; offset += stride)
        {
            token.ThrowIfCancellationRequested();
            var row = slots.At(offset);
            if (row.IsEmpty || ReadUInt64LittleEndian(row[8..]) >> 58 is not (8 or 10)) continue;
            try
            {
                var unit = ResolveEntity(manager, new Guid(row[..16]), row);
                var kind = memory.Read(unit.Object + 0x24, 1)[0];
                Require(kind < 14, "营地 NPC 对象类型无效。");
                var mask = ReadUInt32LittleEndian(memory.Relative(world.TypeTableRva + (uint)kind * 4, 4));
                if ((mask & 0x60) != 0x20 || !WowMonsterOwnership.Read(unit.Object, memory.Read).IsWild) continue;
                var flags = memory.UInt64(unit.Object + world.NpcFlagsOffset);
                var faction = Faction(unit.Object);
                if (IsHostile(faction)) continue;
                var entry = ReadUInt32LittleEndian(memory.Read(unit.Object + 0x90, 4));
                var template = Pointer(memory.Read(unit.Object + 0x120, 8));
                Require(entry != 0 && entry == (ReadUInt64LittleEndian(row[8..]) >> 6 & 0x7FFFFF) &&
                    entry == ReadUInt32LittleEndian(memory.Read(template + 0x2B0, 4)), "营地 NPC 模板与对象身份不一致。");
                var name = memory.String(Pointer(memory.Read(template + 0x170, 8)), 128).Trim();
                var services = CampNpcServices.None;
                if ((flags & 0x40) != 0)
                {
                    var title = memory.UInt64(template);
                    if (IsPointer(title) && SkinningTraining.MatchesTitle(memory.String(title, 128).Trim()))
                        services |= CampNpcServices.Skinning;
                }
                if ((flags & 0x80) != 0) services |= CampNpcServices.Vendor;
                if ((flags & 0x1000) != 0) services |= CampNpcServices.Repair;
                if ((flags & 0x200000) != 0) services |= CampNpcServices.Auction;
                if ((ReadUInt32LittleEndian(memory.Read(unit.Object + taxi.NpcOffset, 4)) & taxi.NpcMask) != 0)
                    services |= CampNpcServices.Flight;
                var npc = new CampNpc(unit.Guid, entry, name, session.Map, ToPoint(Position(unit)), services);
                Require(npc.IsValid && Valid(unit) && Faction(unit.Object) == faction &&
                    memory.UInt64(unit.Object + world.NpcFlagsOffset) == flags &&
                    memory.Read(address + (uint)offset, stride).AsSpan().SequenceEqual(row), "营地 NPC 身份或服务在读取期间变化。");
                npcs[npc.ObjectId] = npc;
            }
            catch (Exception error) when (IsReadIssue(error)) { skipped++; }
        }
        factions.Confirm();
        Require(Valid(player) && Faction(player.Object) == playerFaction && memory.Read(table, 16).AsSpan().SequenceEqual(header),
            "营地 NPC 对象表或角色阵营在读取期间变化。");
        var complete = slots.Complete && skipped == 0;
        Require(complete || npcs.Count != 0, "营地 NPC 扫描尚未核实任何对象。");
        return new(new(session, npcs.Values.ToArray()), complete)
        {
            Issue = complete ? null : $"营地 NPC 扫描有未核实项，已核实 {npcs.Count} 个，跳过 {skipped} 个槽位。",
            SlotReadIssue = slots.ReadIssue("camp_npcs", table)
        };

        uint Faction(ulong unit) => ReadUInt32LittleEndian(memory.Read(unit + WowMonsterFactionTable.FactionTemplateOffset, 4));

        bool IsHostile(uint faction)
        {
            if (faction == 0 || faction == playerFaction) return false;
            if (!hostility.TryGetValue(faction, out var hostile))
                hostility[faction] = hostile = factions.IsHostileToPlayer(playerFaction, faction);
            return hostile;
        }
    }
}
