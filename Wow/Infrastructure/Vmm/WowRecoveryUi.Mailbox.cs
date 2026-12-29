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
    internal bool? InboxEmpty { get; init; }
    internal bool Open => !Bounds.IsEmpty;
    internal Rectangle Button(MailboxControl control) => control switch
    {
        MailboxControl.OpenAll => Loading || Collecting ? Rectangle.Empty : OpenAll,
        MailboxControl.Close => Close,
        _ => Rectangle.Empty
    };
}

internal sealed class MailboxWindowReadException(string step, bool verifying, bool? visible, Exception inner)
    : IOException(inner.Message, inner)
{
    internal string Step { get; } = step;
    internal bool Verifying { get; } = verifying;
    internal bool? Visible { get; } = visible;
}

internal sealed partial class WowRecoveryUi
{
    internal MailboxWindow ReadMailboxWindow(SkillGameSession session, bool checkInbox = false)
    {
        var step = "viewport";
        var verifying = false;
        bool? visible = null;
        try
        {
            var (state, globals, viewport) = ReadViewport();
            step = "MailFrame.lookup";
            var frame = Get(globals, "MailFrame");
            step = "MailFrame.visible";
            var bounds = VisibleFrame(viewport, frame, "MailFrame");
            visible = !bounds.IsEmpty;
            var blocked = ReadBlocked();
            var details = ReadDetails();
            verifying = true;
            const string changed = "读取期间邮箱界面发生变化。";
            step = "script";
            Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state, changed);
            step = "MailFrame.lookup";
            Require(Get(globals, "MailFrame") == frame, changed);
            step = "MailFrame.visible";
            Require(VisibleFrame(viewport, frame, "MailFrame") == bounds, changed);
            var checkedBlocked = ReadBlocked();
            step = "blocked.compare";
            Require(checkedBlocked == blocked, changed);
            var checkedDetails = ReadDetails();
            step = "details.compare";
            Require(details == checkedDetails, changed);
            return new(session, viewport.Cursor, frame.Address, bounds, blocked, details.Loading, details.Collecting,
                details.All, details.Close) { InboxEmpty = details.Empty };

            bool ReadBlocked()
            {
                step = "cursor.resolve";
                _merchantCursorMode ??= Resolve(memory, CursorModeCode, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF");
                step = "dialogs";
                if (ShownDialogs(globals).Length != 0) return true;
                step = "cursor.mode";
                return memory.Relative(_merchantCursorMode.Value, 1)[0] != 0;
            }

            (bool Loading, bool Collecting, Rectangle All, Rectangle Close, bool? Empty) ReadDetails()
            {
                if (bounds.IsEmpty || blocked) return default;
                step = "MailFrame.table";
                var container = Table(frame);
                step = "InboxFrame.lookup";
                var inbox = Get(globals, "InboxFrame");
                step = "CloseButton";
                var close = Rectangle.Intersect(bounds, EnabledAuctionButton(viewport, Get(container, "CloseButton"), "MailFrame.CloseButton", child: true));
                step = "InboxFrame.visible";
                if (inbox.Kind != TableType || VisibleFrame(viewport, inbox, "InboxFrame").IsEmpty)
                    return (false, false, default, close, null);
                step = "InboxFrame.table";
                var table = Table(inbox);
                step = "OpenAllMail.lookup";
                var all = Get(table, "OpenAllMail");
                step = "OpenAllMail.timeUntilNextRetrieval";
                var collecting = all.Kind == TableType && Get(Table(all), "timeUntilNextRetrieval").Kind == Number;
                step = "inboxBeingChecked";
                var loading = MailFlag(Get(container, "inboxBeingChecked"));
                step = "refreshQueued";
                loading = loading || MailFlag(Get(container, "refreshQueued"));
                step = "OpenAllMail.button";
                var button = Hit(all);
                bool? empty = null;
                if (checkInbox && !loading && !collecting && !button.IsEmpty)
                {
                    step = "InboxFrame.firstPage";
                    var page = Get(table, "pageNum");
                    var first = Get(globals, "MailItem1Button");
                    var overflow = Get(table, "overflowMails");
                    if (page.Kind == Number && first.Kind == TableType)
                    {
                        var shown = FrameShown(Native(Table(first)), "MailItem1Button", child: true);
                        empty = BitConverter.UInt64BitsToDouble(page.Address) == 1 && overflow.Kind == Nil && !shown;
                        if (empty == true)
                        {
                            step = "InboxFrame.firstRowText";
                            var sender = Get(globals, "MailItem1Sender");
                            var subject = Get(globals, "MailItem1Subject");
                            if (sender.Kind != TableType || subject.Kind != TableType) empty = null;
                            else empty = ReadLabel(memory, Native(Table(sender))).Length == 0 &&
                                ReadLabel(memory, Native(Table(subject))).Length == 0;
                        }
                    }
                }
                return (loading, collecting, button, close, empty);
            }

            Rectangle Hit((byte Kind, ulong Address) value)
            {
                var button = EnabledAuctionButton(viewport, value, "InboxFrame.OpenAllMail", child: true);
                return bounds.Contains(button) ? button : Rectangle.Empty;
            }
        }
        catch (Exception error) when (IsReadIssue(error))
        {
            throw new MailboxWindowReadException(step, verifying, visible, error);
        }
    }

    private static bool MailFlag((byte Kind, ulong Address) value) => value.Kind == Boolean && (uint)value.Address != 0;
}
