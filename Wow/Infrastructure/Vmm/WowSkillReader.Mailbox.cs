using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record MailboxObject(Guid Id, uint EntryId, HuntRoutePoint Position)
{
    internal const double Reach = 4;
}

internal sealed record MailboxSurvey(SkillGameSession Session, IReadOnlyList<MailboxObject> Objects);
internal sealed record MailboxTarget(SkillGameSession Session, HuntRoutePoint Position, bool Alive);

internal interface IWowMailboxObservationSource
{
    SkillObservation<MailboxSurvey> ObserveMailboxes(SkillGameSession session, CancellationToken token);
    SkillObservation<MailboxTarget> ObserveMailboxTarget(SkillGameSession session, CancellationToken token);
    SkillObservation<MailboxWindow> ObserveMailboxWindow(SkillGameSession session);
}

internal sealed partial class WowSkillReader : IWowMailboxObservationSource
{
    public SkillObservation<MailboxSurvey> ObserveMailboxes(SkillGameSession session, CancellationToken token) =>
        _units.ReadMailboxes(session, token);

    public SkillObservation<MailboxTarget> ObserveMailboxTarget(SkillGameSession session, CancellationToken token)
    {
        var hunt = (_hunt ??= WowHuntLayout.Resolve(_memory.Relative));
        return new(_units.ReadMailboxTarget(session, hunt, token), true);
    }

    internal bool CheckInbox { get; init; }
    public SkillObservation<MailboxWindow> ObserveMailboxWindow(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadMailboxWindow(session, CheckInbox), true);
}

internal sealed partial class WowSkillUnits
{
    internal SkillObservation<MailboxSurvey> ReadMailboxes(SkillGameSession session, CancellationToken token)
    {
        const int stride = 32;
        const int objectTableOffset = 0x1A0;
        const uint gameObjectMask = 0x100;
        var world = memory.Layout.World;
        var manager = Pointer(memory.Relative(world.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var table = manager + objectTableOffset;
        var header = memory.Read(table, 16);
        var size = BoundedCount(ReadUInt64LittleEndian(header), 524288) * stride;
        var address = size == 0 ? 0 : Pointer(header.AsSpan(8));
        var slots = MonsterObjectSlots.Read(size, stride, (offset, length) => memory.Read(address + (uint)offset, length), token);
        var mailboxes = new Dictionary<Guid, MailboxObject>();
        var incomplete = 0;
        for (var offset = 0; offset < size; offset += stride)
        {
            token.ThrowIfCancellationRequested();
            var row = slots.At(offset);
            if (row.IsEmpty || ReadUInt64LittleEndian(row[8..]) >> 58 != 11) continue;
            try
            {
                var item = ResolveEntity(manager, new Guid(row[..16]), row);
                var kind = memory.Read(item.Object + 0x24, 1)[0];
                Require(kind < 14, "邮箱对象类型无效。");
                if ((ReadUInt32LittleEndian(memory.Relative(world.TypeTableRva + (uint)kind * 4, 4)) & gameObjectMask) == 0) continue;
                var entry = ReadUInt32LittleEndian(memory.Read(item.Object + 0x90, 4));
                var descriptor = Pointer(memory.Read(item.Object + 0xF0, 8));
                var name = memory.String(Pointer(memory.Read(descriptor + 0xE0, 8)), 128).Trim();
                if (!IsMailboxName(name)) continue;
                var point = ToPoint(Position(item));
                Require(entry != 0 && entry == (ReadUInt64LittleEndian(row[8..]) >> 6 & 0x7FFFFF) &&
                    Valid(item) && memory.UInt64(item.Object + 0xF0) == descriptor &&
                    memory.Read(address + (uint)offset, stride).AsSpan().SequenceEqual(row), "邮箱对象身份发生变化。");
                mailboxes[item.Guid] = new(item.Guid, entry, point);
            }
            catch (Exception error) when (IsReadIssue(error)) { incomplete++; }
        }
        Require(Valid(player) && memory.UInt64(session.Module + world.ObjectManagerRva) == manager &&
            memory.Read(table, 16).AsSpan().SequenceEqual(header), "邮箱扫描期间角色或对象表已变化。");
        // Some non-mail objects only publish a display record once they have loaded.
        return new(new(session, mailboxes.Values.ToArray()), slots.Complete && incomplete == 0)
        {
            Issue = incomplete > 0 ? $"邮箱扫描有 {incomplete} 个尚未核实的场景对象。" : null,
            SlotReadIssue = slots.ReadIssue("mailbox_objects", table)
        };
    }

    internal MailboxTarget ReadMailboxTarget(SkillGameSession session, WowHuntLayout hunt, CancellationToken token)
    {
        var managerAddress = memory.Layout.World.ObjectManagerRva;
        var manager = Pointer(memory.Relative(managerAddress, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var target = new MailboxTarget(session, ToPoint(Position(player)), Life(player, hunt) == HuntLife.Alive);
        Require(Valid(player) && memory.UInt64(session.Module + managerAddress) == manager, "邮箱交互期间角色已变化。");
        return target;
    }

    internal static bool IsMailboxName(string name) => name is "邮箱" or "郵箱" or "信箱" ||
        name.Equals("Mailbox", StringComparison.OrdinalIgnoreCase);
}
