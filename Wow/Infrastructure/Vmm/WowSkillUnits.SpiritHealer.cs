using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillUnits
{
    private const ulong SpiritHealerFlag = 0x4000;
    private const int SpiritHealerSearchRange = 75;
    private UnitRef? _spiritHealerTarget;

    internal SpiritHealerReadings? ReadSpiritHealers(SkillGameSession session, WowHuntLayout hunt, uint softAddress,
        WowActionBindings bindings, CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        if (Life(player, hunt) != HuntLife.Ghost) return null;
        var origin = ToPoint(Position(player));
        var selector = memory.Relative(memory.Layout.SelectedTarget, 20);
        var soft = memory.Relative(softAddress, 16);
        var selected = ReadUInt32LittleEndian(selector.AsSpan(16)) != 4 ? new Guid(selector.AsSpan(0, 16)) : Guid.Empty;
        var interact = new Guid(soft);
        var candidates = new List<HuntSpiritHealer>();
        if (TryTarget(interact) is { } softTarget) candidates.Add(softTarget);
        if (candidates.Count == 0 && interact != selected && TryTarget(selected) is { } hardTarget) candidates.Add(hardTarget);
        if (candidates.Count == 0) ReadNearbyCandidates();
        var interactId = interact != Guid.Empty ? interact : selected;
        var key = candidates.Any(candidate => candidate.Id == interactId)
            ? bindings.ObserveCommandKey("INTERACTTARGET", "F", token) : CommandKeyObservation.Unbound;
        Require(Valid(player) && Life(player, hunt) == HuntLife.Ghost &&
            memory.UInt64(session.Module + memory.Layout.World.ObjectManagerRva) == manager &&
            memory.Relative(memory.Layout.SelectedTarget, 20).AsSpan().SequenceEqual(selector) &&
            memory.Relative(softAddress, 16).AsSpan().SequenceEqual(soft),
            "读取灵魂医者时角色或交互目标变化。");
        return new(origin, interact, selected, key.Observed ? key.Key : null, candidates.ToArray());

        HuntSpiritHealer? TryTarget(Guid id)
        {
            if (id == Guid.Empty || ReadUInt64LittleEndian(id.ToByteArray().AsSpan(8)) >> 58 is not (8 or 10)) return null;
            return Find(ref _spiritHealerTarget, manager, 0x88, id, token) is { } unit
                ? ReadHealer(unit) : null;
        }

        void ReadNearbyCandidates()
        {
            const int stride = 32;
            var table = manager + 0x88;
            var header = memory.Read(table, 16);
            var capacity = BoundedCount(ReadUInt64LittleEndian(header), 524288);
            if (capacity == 0) return;
            var rows = Pointer(header.AsSpan(8));
            var slots = MonsterObjectSlots.Read(capacity * stride, stride,
                (offset, size) => memory.Read(rows + (uint)offset, size), token);
            for (var index = 0; index < capacity * stride; index += stride)
            {
                token.ThrowIfCancellationRequested();
                var row = slots.At(index);
                if (row.IsEmpty || ReadUInt64LittleEndian(row[8..]) >> 58 is not (8 or 10)) continue;
                try
                {
                    var unit = ResolveEntity(manager, new Guid(row[..16]), row);
                    if (ReadHealer(unit) is not { } candidate) continue;
                    if (memory.Read(rows + (uint)index, stride).AsSpan().SequenceEqual(row))
                        candidates.Add(candidate);
                }
                catch (Exception error) when (IsReadIssue(error)) { }
            }
            Require(memory.Read(table, 16).AsSpan().SequenceEqual(header), "寻找灵魂医者时怪物对象表发生变化。");
            Require(slots.Complete || candidates.Count != 0, "尚未核实灵魂医者候选。");
        }

        HuntSpiritHealer? ReadHealer(UnitRef unit)
        {
            var offsets = memory.Layout.World;
            var flags = memory.UInt64(unit.Object + offsets.NpcFlagsOffset);
            if ((flags & SpiritHealerFlag) == 0) return null;
            var kind = memory.Read(unit.Object + 0x24, 1)[0];
            Require(kind < 14, "灵魂医者对象类型无效。");
            var type = ReadUInt32LittleEndian(memory.Relative(offsets.TypeTableRva + (uint)kind * 4, 4));
            if ((type & 0x60) != 0x20) return null;
            var entry = ReadUInt32LittleEndian(memory.Read(unit.Object + 0x90, 4));
            var template = Pointer(memory.Read(unit.Object + 0x120, 8));
            Require(entry != 0 && entry == ((ReadUInt64LittleEndian(unit.Guid.ToByteArray().AsSpan(8)) >> 6) & 0x7FFFFF) &&
                entry == ReadUInt32LittleEndian(memory.Read(template + 0x2B0, 4)), "灵魂医者的模板与对象身份不一致。");
            var name = memory.String(Pointer(memory.Read(template + 0x170, 8)), 128).Trim();
            var point = ToPoint(Position(unit));
            Require(name.Length > 0 && Valid(unit) && memory.UInt64(unit.Object + offsets.NpcFlagsOffset) == flags,
                "读取期间灵魂医者身份发生变化。");
            return PathRecordingBuffer.Distance(origin, point) <= SpiritHealerSearchRange
                ? new(session, unit.Guid, entry, name, point) : null;
        }
    }
}
