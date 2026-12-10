using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillUnits
{
    private UnitRef? _merchantTarget;

    internal SkillObservation<MerchantInteraction> ReadMerchantInteraction(SkillGameSession session, WowHuntLayout hunt, uint softAddress,
        WowActionBindings bindings, CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var position = ToPoint(Position(player));
        var alive = Life(player, hunt) == HuntLife.Alive;
        var soft = memory.Relative(softAddress, 16);
        var selected = memory.Relative(memory.Layout.SelectedTarget, 20);
        var useSoft = soft.AsSpan().ContainsAnyExcept((byte)0);
        ReadOnlySpan<byte> target = useSoft ? soft : selected.AsSpan(0, 16);
        var high = ReadUInt64LittleEndian(target[8..]);
        var id = new Guid(target);
        var npc = alive && id != Guid.Empty && high >> 58 is 8 or 10 &&
            (useSoft || ReadUInt32LittleEndian(selected.AsSpan(16)) != 4) &&
            Find(ref _merchantTarget, manager, 0x88, id, token) is { } unit
            ? ReadServiceNpc(unit, high, session.Map, includeAuctioneer: true) : null;
        var interact = alive ? bindings.ObserveCommandKey("INTERACTTARGET", "F", token) : CommandKeyObservation.Unbound;
        var select = alive ? bindings.ObserveCommandKey("TARGETNEARESTFRIEND", "CTRL-TAB", token) : CommandKeyObservation.Unbound;
        Require(Valid(player) && memory.UInt64(session.Module + memory.Layout.World.ObjectManagerRva) == manager &&
            memory.Relative(softAddress, 16).AsSpan().SequenceEqual(soft) &&
            memory.Relative(memory.Layout.SelectedTarget, 20).AsSpan().SequenceEqual(selected),
            "读取期间商人交互目标发生变化。");
        return new(new(session, alive, position, id, npc, interact.Key, select.Key), true)
            { SelectKeyObserved = select.Observed, InteractKeyObserved = interact.Observed };
    }

    internal SelectedCleanupNpc ReadCleanupNpc(SkillGameSession session, CancellationToken token)
    {
        var selector = memory.Relative(memory.Layout.SelectedTarget, 20);
        var guid = new Guid(selector.AsSpan(0, 16));
        var high = ReadUInt64LittleEndian(selector.AsSpan(8));
        var mode = ReadUInt32LittleEndian(selector.AsSpan(16));
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var npc = mode != 4 && guid != Guid.Empty && high >> 58 is 8 or 10
            ? ReadServiceNpc(Resolve(ref _target, manager, 0x88, guid, token), high, session.Map, includeAuctioneer: true) : null;
        Require(memory.Relative(memory.Layout.SelectedTarget, 20).AsSpan().SequenceEqual(selector) &&
            memory.UInt64(session.Module + memory.Layout.World.ObjectManagerRva) == manager,
            "读取期间选中的清包 NPC 发生变化。");
        return new(npc);
    }

    private CleanupNpcBinding? ReadServiceNpc(UnitRef unit, ulong guidHigh, uint map, bool includeAuctioneer = false)
    {
        var layout = memory.Layout.World;
        var kind = memory.Read(unit.Object + 0x24, 1)[0];
        Require(kind < 14, "清包 NPC 对象类型无效。");
        var typeMask = ReadUInt32LittleEndian(memory.Relative(layout.TypeTableRva + (uint)kind * 4, 4));
        var flags = memory.UInt64(unit.Object + layout.NpcFlagsOffset);
        const ulong vendor = 0x80;
        const ulong repair = 0x1000; // See the repair NPC signature.
        const ulong auctioneer = 0x200000; // Build 71346 tests bit 21 of the NPC service flags.
        var services = vendor | repair | (includeAuctioneer ? auctioneer : 0);
        CleanupNpcBinding? result = null;
        if ((typeMask & 0x60) == 0x20 && (flags & services) != 0 && Health(unit.Object).Alive &&
            !memory.Read(unit.Object + 0x1D68, 48).AsSpan().ContainsAnyExcept((byte)0))
        {
            var entry = ReadUInt32LittleEndian(memory.Read(unit.Object + 0x90, 4));
            var template = Pointer(memory.Read(unit.Object + 0x120, 8));
            Require(entry == ((guidHigh >> 6) & 0x7FFFFF) &&
                entry == ReadUInt32LittleEndian(memory.Read(template + 0x2B0, 4)), "清包 NPC 模板与目标身份不一致。");
            var name = memory.String(Pointer(memory.Read(template + 0x170, 8)), 128).Trim();
            result = new(entry, name, map)
            {
                Position = ToPoint(Position(unit)),
                SellsGoods = (flags & vendor) != 0,
                CanRepair = (flags & repair) != 0,
                CanAuction = (flags & auctioneer) != 0
            };
            Require(result.IsValid, "清包 NPC 的编号或名称无效。");
        }
        Require(Valid(unit) && memory.UInt64(unit.Object + layout.NpcFlagsOffset) == flags, "清包 NPC 在读取期间变化。");
        return result;
    }
}
