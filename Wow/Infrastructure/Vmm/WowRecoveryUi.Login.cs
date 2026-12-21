using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal enum LoginButtonKind { DisconnectOkay, Reconnect }
internal sealed record LoginButton(LoginButtonKind Kind, ulong Frame, Rectangle Bounds);
internal sealed record CharacterRow(string Name, ulong Frame, Rectangle Bounds);
internal sealed record CharacterSelectionView(string Screen, IReadOnlyList<CharacterRow>? Rows = null,
    Rectangle ScrollArea = default, double? ScrollPosition = null, CursorSnapshot? Cursor = null, LoginButton? Button = null);

internal sealed partial class WowRecoveryUi
{
    internal (LoginStage Stage, LoginButtonKind? Button) ReadLoginScreen(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (state, globals) = ReadFrameScript();
        var root = Table(Get(globals, "GlueParent"));
        var screen = Get(root, "currentScreen");
        var button = screen.Kind == String && Text(screen) == "login" ? ReadLoginButton(globals, root).Button : null;
        var stage = screen.Kind == String ? Text(screen) switch
        {
            "charselect" => LoginStage.CharacterSelection,
            "login" when button != null || HasDisconnectDialog(globals) => LoginStage.Disconnected,
            _ => LoginStage.Waiting
        } : LoginStage.Waiting;
        Require(ReadFrameScript() == (state, globals) && Get(root, "currentScreen") == screen &&
            (stage != LoginStage.Disconnected || (button is null ? HasDisconnectDialog(globals) : ReadLoginButton(globals, root).Button == button)), "游戏登录界面在读取期间发生变化。");
        return (stage, button?.Kind);
    }

    private CharacterSelectionView ReadLoginButton(ulong globals, ulong root)
    {
        var waiting = new CharacterSelectionView("login");
        if (Get(globals, "GlueDialog") is not (TableType, var dialog)) return waiting;
        VerifyFrameVisibility();
        var modal = ExitFrameVisible(dialog, "GlueDialog");
        var viewport = ReadViewport(root);
        if (modal)
        {
            if (!HasDisconnectDialog(globals) || Get(dialog, "Container") is not (TableType, var panel) ||
                Get(panel, "Button1") is not (TableType, var ok)) return waiting;
            var bounds = ExitBounds(viewport, ok, "Button1", child: true);
            if (bounds.IsEmpty || !ExitBounds(viewport, panel, "Container", child: true).Contains(bounds) ||
                !ExitButtonMatches(ok, "确定") && !ExitButtonMatches(ok, "Okay")) return waiting;
            return waiting with { Cursor = viewport.Cursor, Button = new(LoginButtonKind.DisconnectOkay, ok, bounds) };
        }

        if (Get(globals, "AccountLoginUI") is not (TableType, var ui) || !ExitFrameVisible(ui, "AccountLoginUI") ||
            Get(ui, "ReconnectLoginButton") is not (TableType, var reconnect)) return waiting;
        foreach (var key in new[] { "TokenEntryDialog", "CaptchaEntryDialog", "WoWAccountSelectDialog" })
            if (Get(ui, key) is not (TableType, var popup) || ExitFrameVisible(popup, key, child: true)) return waiting;
        var target = ExitBounds(viewport, reconnect, "ReconnectLoginButton", child: true);
        if (target.IsEmpty || !viewport.Cursor.Bounds.Contains(target) ||
            !ExitButtonMatches(reconnect, "重新连接") && !ExitButtonMatches(reconnect, "Reconnect")) return waiting;
        return waiting with { Cursor = viewport.Cursor, Button = new(LoginButtonKind.Reconnect, reconnect, target) };
    }

    private bool HasDisconnectDialog(ulong globals)
    {
        if (Get(globals, "GlueDialog") is not (TableType, var dialog)) return false;
        VerifyFrameVisibility();
        if (!ExitFrameVisible(dialog, "GlueDialog") || Get(dialog, "which") is not (String, var kind) || Text((String, kind)) != "OKAY")
            return false;

        return HasCode(Get(globals, "GlueDialogText")) || HasCode(Get(dialog, "Text")) ||
            Get(dialog, "Container") is (TableType, var container) && HasCode(Get(container, "Text"));

        bool HasCode((byte Kind, ulong Address) field) => field.Kind switch
        {
            TableType => IsDisconnectText(ReadLabel(memory, Native(field.Address), maximum: 512)),
            String => IsDisconnectText(Text(field)),
            _ => false
        };
    }

    internal static bool IsDisconnectText(string text)
    {
        const string code = "WOW51900319";
        var start = text.IndexOf(code, StringComparison.OrdinalIgnoreCase);
        return start >= 0 && (start == 0 || !char.IsAsciiLetterOrDigit(text[start - 1])) &&
            (start + code.Length == text.Length || !char.IsAsciiLetterOrDigit(text[start + code.Length]));
    }

    internal CharacterSelectionView ReadCharacterSelection(CancellationToken token)
    {
        var (state, globals) = ReadFrameScript();
        var root = Table(Get(globals, "GlueParent"));
        var screen = Get(root, "currentScreen");
        if (screen.Kind != String) return new("");
        var name = Text(screen);
        if (name == "login")
        {
            var login = ReadLoginButton(globals, root);
            Require(ReadFrameScript() == (state, globals) && Get(root, "currentScreen") == screen &&
                (login.Button is null || ReadLoginButton(globals, root).Button == login.Button), "登录按钮在读取期间发生变化。");
            return login;
        }
        if (name != "charselect") return new(name);
        var viewport = ReadViewport(root);
        var panel = Table(Get(globals, "CharacterSelectCharacterFrame"));
        var scroll = Table(Get(panel, "ScrollBox"));
        var view = Table(Get(scroll, "view"));
        var frames = Table(Get(view, "frames"));
        var displayed = ReadShownDialogArray(memory, frames);
        var scrollArea = viewport.Hit(ReadRect(Native(scroll)));
        var rows = new List<CharacterRow>();
        foreach (var frame in displayed)
        {
            token.ThrowIfCancellationRequested();
            var info = Get(frame, "characterInfo");
            if (info.Kind != TableType) continue;
            var character = Get(info.Address, "characterName");
            if (character.Kind != String) continue;
            var bounds = Rectangle.Intersect(viewport.Hit(ReadRect(Native(frame))), scrollArea);
            if (bounds.Width >= 40 && bounds.Height >= 16) rows.Add(new(Text(character), frame, bounds));
        }
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state && Get(root, "currentScreen") == screen &&
            Get(view, "frames") == (TableType, frames) && displayed.AsSpan().SequenceEqual(ReadShownDialogArray(memory, frames)),
            "游戏角色选择界面在读取期间发生变化。");
        var position = NumberField(scroll, "panExtentPercentage");
        return new(name, rows.ToArray(), scrollArea, position, viewport.Cursor);
    }
}
