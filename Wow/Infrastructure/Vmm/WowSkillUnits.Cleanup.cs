using Wow.Core.Paths;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillUnits
{
    internal SelectedCleanupNpc ReadCleanupNpc(SkillGameSession session, CancellationToken token)
    {
        var selector = memory.Relative(memory.Layout.SelectedTarget, 20);
        var guid = new Guid(selector.AsSpan(0, 16));
        var high = ReadUInt64LittleEndian(selector.AsSpan(8));
        var mode = ReadUInt32LittleEndian(selector.AsSpan(16));
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var npc = mode != 4 && guid != Guid.Empty && high >> 58 is 8 or 10
            ? ReadMerchant(Resolve(ref _target, manager, 0x88, guid, token), high, session.Map) : null;
        Require(memory.Relative(memory.Layout.SelectedTarget, 20).AsSpan().SequenceEqual(selector) &&
            memory.UInt64(session.Module + memory.Layout.World.ObjectManagerRva) == manager,
            "读取期间选中的清包 NPC 发生变化。");
        return new(npc);
    }

    private CleanupNpcBinding? ReadMerchant(UnitRef unit, ulong guidHigh, uint map)
    {
        var layout = memory.Layout.World;
        var kind = memory.Read(unit.Object + 0x24, 1)[0];
        Require(kind < 14, "清包 NPC 对象类型无效。");
        var typeMask = ReadUInt32LittleEndian(memory.Relative(layout.TypeTableRva + (uint)kind * 4, 4));
        var flags = memory.UInt64(unit.Object + layout.NpcFlagsOffset);
        const ulong vendor = 0x80; // Generic merchant service on 71139.
        CleanupNpcBinding? result = null;
        if ((typeMask & 0x60) == 0x20 && (flags & vendor) != 0 && Health(unit.Object).Alive &&
            !memory.Read(unit.Object + 0x1D68, 48).AsSpan().ContainsAnyExcept((byte)0))
        {
            var entry = ReadUInt32LittleEndian(memory.Read(unit.Object + 0x90, 4));
            var template = Pointer(memory.Read(unit.Object + 0x120, 8));
            Require(entry == ((guidHigh >> 6) & 0x7FFFFF) &&
                entry == ReadUInt32LittleEndian(memory.Read(template + 0x2B0, 4)), "清包 NPC 模板与目标身份不一致。");
            var name = memory.String(Pointer(memory.Read(template + 0x170, 8)), 128).Trim();
            result = new(entry, name, map);
            Require(result.IsValid, "清包 NPC 的编号或名称无效。");
        }
        Require(Valid(unit) && memory.UInt64(unit.Object + layout.NpcFlagsOffset) == flags, "清包 NPC 在读取期间变化。");
        return result;
    }
}
