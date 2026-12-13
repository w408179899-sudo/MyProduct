using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal enum MailboxControl { OpenAll, Close }

internal sealed record MailboxWindow(SkillGameSession Session, CursorSnapshot Cursor, ulong Frame, Rectangle Bounds,
    bool Blocked, bool Loading, bool Collecting, Rectangle OpenAll, Rectangle Close)
{
    internal bool Open => !Bounds.IsEmpty;
    internal Rectangle Button(MailboxControl control) => control switch
    {
        MailboxControl.OpenAll => Loading || Collecting ? Rectangle.Empty : OpenAll,
        MailboxControl.Close => Close,
        _ => Rectangle.Empty
    };
}

internal sealed partial class WowRecoveryUi
{
    internal MailboxWindow ReadMailboxWindow(SkillGameSession session)
    {
        var (state, globals, viewport) = ReadViewport();
        var frame = Get(globals, "MailFrame");
        var bounds = VisibleFrame(viewport, frame);
        var blocked = ReadBlocked();
        var details = ReadDetails();
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state &&
            Get(globals, "MailFrame") == frame && VisibleFrame(viewport, frame) == bounds &&
            ReadBlocked() == blocked && details == ReadDetails(), "读取期间邮箱界面发生变化。");
        return new(session, viewport.Cursor, frame.Address, bounds, blocked, details.Loading, details.Collecting,
            details.All, details.Close);

        bool ReadBlocked()
        {
            _merchantCursorMode ??= Resolve(memory, CursorModeCode, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF");
            return ShownDialogs(globals).Length != 0 || memory.Relative(_merchantCursorMode.Value, 1)[0] != 0;
        }

        (bool Loading, bool Collecting, Rectangle All, Rectangle Close) ReadDetails()
        {
            if (bounds.IsEmpty || blocked) return default;
            var container = Table(frame);
            var inbox = Get(globals, "InboxFrame");
            var close = Rectangle.Intersect(bounds, EnabledAuctionButton(viewport, Get(container, "CloseButton")));
            if (inbox.Kind != TableType || VisibleFrame(viewport, inbox).IsEmpty)
                return (false, false, default, close);
            var table = Table(inbox);
            var all = Get(table, "OpenAllMail");
            var collecting = all.Kind == TableType && Get(Table(all), "timeUntilNextRetrieval").Kind == Number;
            var loading = MailFlag(Get(container, "inboxBeingChecked")) || MailFlag(Get(container, "refreshQueued"));
            return (loading, collecting, Hit(all), close);
        }

        Rectangle Hit((byte Kind, ulong Address) value)
        {
            var button = EnabledAuctionButton(viewport, value);
            return bounds.Contains(button) ? button : Rectangle.Empty;
        }
    }

    private static bool MailFlag((byte Kind, ulong Address) value) => value.Kind == Boolean && (uint)value.Address != 0;
}
