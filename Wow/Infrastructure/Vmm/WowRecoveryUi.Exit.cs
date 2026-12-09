using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record GameExitView(GameExitStage Stage, CursorSnapshot Cursor, GameExitAction Action = GameExitAction.None,
    ulong Frame = 0, Rectangle Bounds = default, string? Detail = null);

internal sealed partial class WowRecoveryUi
{
    private static readonly byte[] FrameVisibilitySignature = Convert.FromHexString("8B831C010000D1E84022C7");
    private bool _exitVisibilityVerified;
    private (uint Offset, byte Mask)? _exitButtonEnabled;

    internal GameExitView ReadGameExit(CancellationToken token)
    {
        if (!_exitVisibilityVerified)
        {
            Require(memory.Relative(FrameVisibilityCode + 4, FrameVisibilitySignature.Length).AsSpan().SequenceEqual(FrameVisibilitySignature),
                "当前客户端未匹配退出界面可见性特征。");
            _exitVisibilityVerified = true;
        }

        var (_, globals, viewport) = ReadViewport();
        var cursor = viewport.Cursor;
        var popups = new List<(int Slot, ulong Frame)>();
        for (var slot = 1; slot <= 4; slot++)
        {
            token.ThrowIfCancellationRequested();
            if (Get(globals, $"StaticPopup{slot}") is (TableType, var frame) && ExitFrameVisible(frame))
                popups.Add((slot, frame));
        }

        if (popups.Count != 0)
        {
            if (popups.Count != 1 || Get(popups[0].Frame, "which") is not (String, var kind) || Text((String, kind)) != "QUIT")
                return new(GameExitStage.Waiting, cursor, Detail: "有其他游戏弹窗，等待退出界面。");
            var (slot, popup) = popups[0];
            if (Get(globals, $"StaticPopup{slot}Button1") is (TableType, var button))
            {
                var bounds = ExitBounds(viewport, button);
                var label = Text(Get(globals, "QUIT_NOW"));
                if (label is ("立刻退出" or "立即退出" or "Quit Now") && !bounds.IsEmpty &&
                    ExitBounds(viewport, popup).Contains(bounds) && ExitButtonMatches(button, label))
                    return new(GameExitStage.Confirmation, cursor, GameExitAction.QuitNow, button, bounds);
            }
            return new(GameExitStage.Confirmation, cursor, Detail: "等待识别立刻退出按钮。");
        }

        var menu = Table(Get(globals, "GameMenuFrame"));
        var panel = ExitBounds(viewport, menu);
        if (panel.IsEmpty) return new(GameExitStage.World, cursor, GameExitAction.OpenMenu);

        var buttons = ReadShownDialogArray(memory, Table(Get(menu, "buttons")))
            .Select(frame => (Frame: frame, Bounds: ExitBounds(viewport, frame)))
            .Where(row => !row.Bounds.IsEmpty && panel.Contains(row.Bounds))
            .OrderBy(row => row.Bounds.Top).ToArray();
        if (buttons.Length == 9 && Get(menu, "closeButton") == (TableType, buttons[^1].Frame))
        {
            var (button, bounds) = buttons[^2];
            var label = Text(Get(globals, "EXIT_GAME"));
            if (label is ("退出游戏" or "Exit Game") && ExitButtonMatches(button, label))
                return new(GameExitStage.Menu, cursor, GameExitAction.ExitGame, button, bounds);
        }
        return new(GameExitStage.Menu, cursor, Detail: "等待识别退出游戏按钮。");
    }

    private bool ExitFrameVisible(ulong table) => (memory.Read(Native(table) + 0x11C, 1)[0] & 2) != 0;

    private Rectangle ExitBounds(UiViewport viewport, ulong frame) => ExitFrameVisible(frame)
        ? viewport.Hit(ReadRect(Native(frame)) with { Visible = true }) : Rectangle.Empty;

    private bool ExitButtonMatches(ulong frame, string label)
    {
        var native = Native(frame);
        var (offset, mask) = _exitButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
        if ((memory.Read(native + offset, 1)[0] & mask) == 0) return false;

        // UI traversal notes describe the intrusive Region list and the link's offset in the Region.
        var head = native + 0x1A0;
        var visited = new HashSet<ulong>();
        Exception? incomplete = null;
        for (var link = memory.UInt64(head); link != head && IsPointer(link) && visited.Count < 24 && visited.Add(link);
             link = memory.UInt64(link))
        {
            try { if (ReadLabel(memory, link - 0x150) == label) return true; }
            catch (Exception error) when (IsReadIssue(error)) { incomplete ??= error; }
        }
        if (incomplete is not null) throw new IOException("退出按钮文字读取不完整。", incomplete);
        return false;
    }
}
