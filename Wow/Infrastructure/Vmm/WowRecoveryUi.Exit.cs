using System.Drawing;
using Wow.Application.Input;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal enum ExitPanel { World, Menu, Confirmation, OtherPopup }

internal sealed record GameExitView(ExitPanel Panel, CursorSnapshot Cursor, ulong Frame = 0, Rectangle Bounds = default);

internal sealed partial class WowRecoveryUi
{
    private static readonly byte[] FrameVisibilitySignature = Convert.FromHexString("8B831C010000D1E84022C7");
    private bool _exitVisibilityVerified;
    private (uint Offset, byte Mask)? _exitButtonEnabled;

    internal GameExitView ReadGameExit(CancellationToken token)
    {
        VerifyFrameVisibility();

        var (_, globals, viewport) = ReadViewport();
        var cursor = viewport.Cursor;
        token.ThrowIfCancellationRequested();
        var popups = ShownDialogs(globals);
        if (popups.Length != 0)
        {
            if (popups.Length != 1 || Get(popups[0], "which") is not (String, var kind) || Text((String, kind)) != "QUIT")
                return new(ExitPanel.OtherPopup, cursor);
            var popup = popups[0];
            var slot = Enumerable.Range(1, 4).FirstOrDefault(i => Get(globals, $"StaticPopup{i}") == (TableType, popup));
            if (slot == 0 || !ExitFrameVisible(popup, $"StaticPopup{slot}")) return new(ExitPanel.OtherPopup, cursor);
            if (Get(globals, $"StaticPopup{slot}Button1") is (TableType, var button))
            {
                var bounds = ExitBounds(viewport, button, $"StaticPopup{slot}Button1");
                var label = Text(Get(globals, "QUIT_NOW"));
                if (label is ("立刻退出" or "立即退出" or "Quit Now") && !bounds.IsEmpty &&
                    ExitBounds(viewport, popup, $"StaticPopup{slot}").Contains(bounds) && ExitButtonMatches(button, label))
                    return new(ExitPanel.Confirmation, cursor, button, bounds);
            }
            return new(ExitPanel.Confirmation, cursor);
        }

        var menu = Table(Get(globals, "GameMenuFrame"));
        var panel = ExitBounds(viewport, menu, "GameMenuFrame");
        if (panel.IsEmpty) return new(ExitPanel.World, cursor);

        var buttons = ReadShownDialogArray(memory, Table(Get(menu, "buttons")))
            .Select(frame => (Frame: frame, Bounds: ExitBounds(viewport, frame, "MenuButton", child: true)))
            .Where(row => !row.Bounds.IsEmpty && panel.Contains(row.Bounds))
            .OrderBy(row => row.Bounds.Top).ToArray();
        if (buttons.Length == 9 && Get(menu, "closeButton") == (TableType, buttons[^1].Frame))
        {
            var (button, bounds) = buttons[^2];
            var label = Text(Get(globals, "EXIT_GAME"));
            if (label is ("退出游戏" or "Exit Game") && ExitButtonMatches(button, label))
                return new(ExitPanel.Menu, cursor, button, bounds);
        }
        return new(ExitPanel.Menu, cursor);
    }

    private void VerifyFrameVisibility()
    {
        if (_exitVisibilityVerified) return;
        Require(memory.Relative(FrameVisibilityCode + 4, FrameVisibilitySignature.Length).AsSpan().SequenceEqual(FrameVisibilitySignature),
            "当前客户端未匹配界面可见性特征。");
        _exitVisibilityVerified = true;
    }

    private bool ExitFrameVisible(ulong table, string key, bool child = false) => FrameShown(Native(table), key, child);

    private Rectangle ExitBounds(UiViewport viewport, ulong frame, string key, bool child = false) => ExitFrameVisible(frame, key, child)
        ? viewport.Hit(ReadRect(Native(frame)) with { Visible = true }) : Rectangle.Empty;

    private bool ExitButtonMatches(ulong frame, string label)
    {
        var native = Native(frame);
        var (offset, mask) = _exitButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
        if (!ButtonEnabled(native, offset, mask, "ExitButton", child: true)) return false;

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
