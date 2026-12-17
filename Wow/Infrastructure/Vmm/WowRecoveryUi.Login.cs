using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record CharacterRow(string Name, ulong Frame, Rectangle Bounds);
internal sealed record CharacterSelectionView(string Screen, IReadOnlyList<CharacterRow>? Rows = null,
    Rectangle ScrollArea = default, double? ScrollPosition = null, CursorSnapshot? Cursor = null, bool Foreground = false);

internal sealed partial class WowRecoveryUi
{
    // 71427: the "App is foreground/background" setter and foreground FPS selector
    // must reference the same byte. Never infer focus from the cursor position.
    private uint? _foreground;

    internal bool ReadAppForeground()
    {
        var address = _foreground ??= ResolveForeground();
        var value = memory.ReadUncached(memory.ModuleAddress(address), 1)[0];
        Require(value <= 1, "游戏前台状态无效。");
        return value == 1;
    }

    private uint ResolveForeground()
    {
        var write = Resolve(memory, 0x3BF09CF, "881D", "4883C4205BC3");
        var read = Resolve(memory, 0x3BF27B7, "0FB605", "84C0B8080000000F45CA");
        Require(write == read, "游戏前台状态读写位置不一致。");
        return read;
    }

    internal LoginStage ReadLoginScreen(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (state, globals) = ReadFrameScript();
        var root = Table(Get(globals, "GlueParent"));
        var screen = Get(root, "currentScreen");
        var stage = screen.Kind == String ? Text(screen) switch
        {
            "charselect" => LoginStage.CharacterSelection,
            "login" when HasDisconnectDialog(globals) => LoginStage.Disconnected,
            _ => LoginStage.Waiting
        } : LoginStage.Waiting;
        Require(ReadFrameScript() == (state, globals) && Get(root, "currentScreen") == screen &&
            (stage != LoginStage.Disconnected || HasDisconnectDialog(globals)), "游戏登录界面在读取期间发生变化。");
        return stage;
    }

    private bool HasDisconnectDialog(ulong globals)
    {
        if (Get(globals, "GlueDialog") is not (TableType, var dialog)) return false;
        VerifyFrameVisibility();
        if (!ExitFrameVisible(dialog) || Get(dialog, "which") is not (String, var kind) || Text((String, kind)) != "OKAY")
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
        if (name != "charselect") return new(name);
        if (!ReadAppForeground()) return new(name);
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
        var cursor = viewport.Cursor;
        if (!ReadAppForeground()) return new(name);
        return new(name, rows.ToArray(), scrollArea, position, cursor, true);
    }
}
