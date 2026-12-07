using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record CharacterSelectionView(string Screen, CursorSnapshot? Cursor = null, ulong Frame = 0,
    Rectangle Target = default, bool Ambiguous = false, Rectangle ScrollArea = default, double? ScrollPosition = null);

internal sealed partial class WowRecoveryUi
{
    internal CharacterSelectionView ReadCharacterSelection(string characterName, CancellationToken token)
    {
        var (state, globals) = ReadFrameScript();
        var root = Table(Get(globals, "GlueParent"));
        var screen = Get(root, "currentScreen");
        if (screen.Kind != String) return new("");
        var name = Text(screen);
        if (name != "charselect") return new(name);
        var viewport = ReadViewport(root);
        var panel = Table(Get(globals, "CharacterSelectCharacterFrame"));
        var scroll = Table(Get(panel, "ScrollBox"));
        var view = Table(Get(scroll, "view"));
        var frames = Table(Get(view, "frames"));
        var displayed = ReadShownDialogArray(memory, frames);
        var scrollArea = viewport.Hit(ReadRect(Native(scroll)));
        var matches = new List<(ulong Frame, Rectangle Bounds)>();
        foreach (var frame in displayed)
        {
            token.ThrowIfCancellationRequested();
            var info = Get(frame, "characterInfo");
            if (info.Kind != TableType) continue;
            var character = Get(info.Address, "characterName");
            if (character.Kind != String || !GameAutoLogin.Matches(Text(character), characterName)) continue;
            var bounds = Rectangle.Intersect(viewport.Hit(ReadRect(Native(frame))), scrollArea);
            if (bounds.Width >= 40 && bounds.Height >= 16) matches.Add((frame, bounds));
        }
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state && Get(root, "currentScreen") == screen &&
            Get(view, "frames") == (TableType, frames) && displayed.AsSpan().SequenceEqual(ReadShownDialogArray(memory, frames)),
            "游戏角色选择界面在读取期间发生变化。");
        var selected = matches.Count == 1 ? matches[0] : default;
        return new(name, viewport.Cursor, selected.Frame, selected.Bounds, matches.Count > 1,
            scrollArea, NumberField(scroll, "panExtentPercentage"));
    }
}
