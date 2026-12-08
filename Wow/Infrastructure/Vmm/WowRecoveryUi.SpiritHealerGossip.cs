using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowRecoveryUi
{
    private const int SpiritHealerOptionIcon = 132054;
    private const int SpiritHealerOptionId = 96031;

    private (bool Open, RecoveryButton? Button) ReadSpiritHealerGossip(ulong globals, UiViewport viewport, CancellationToken token) =>
        ReadGossipButton(globals, viewport, IsSpiritHealerOption, token);

    private (bool Open, RecoveryButton? Button) ReadGossipButton(ulong globals, UiViewport viewport,
        Func<ulong, bool> accepts, CancellationToken token)
    {
        var gossip = Get(globals, "GossipFrame");
        var panel = VisibleFrame(viewport, gossip);
        if (panel.IsEmpty) return default;
        var frame = Table(gossip);
        var options = Get(frame, "gossipOptions");
        if (options.Kind != TableType) return (true, null);
        var matches = ReadShownDialogArray(memory, Table(options)).Where(accepts).ToArray();
        if (matches.Length != 1) return (true, null);

        var greeting = Get(frame, "GreetingPanel");
        if (greeting.Kind != TableType) return (true, null);
        var scroll = Get(greeting.Address, "ScrollBox");
        if (scroll.Kind != TableType) return (true, null);
        var view = Get(scroll.Address, "view");
        if (view.Kind != TableType) return (true, null);
        var frames = Get(view.Address, "frames");
        if (frames.Kind != TableType) return (true, null);

        RecoveryButton? button = null;
        foreach (var child in ReadShownDialogArray(memory, Table(frames)))
        {
            token.ThrowIfCancellationRequested();
            var data = GetGossipElementData(child);
            if (data == 0 || NumberField(data, "buttonType") != 3 ||
                Get(data, "info") != (TableType, matches[0])) continue;
            var bounds = VisibleFrame(viewport, Native(child));
            if (bounds.IsEmpty || !panel.Contains(bounds)) continue;
            if (button is not null) return (true, null);
            button = new((int)(NumberField(matches[0], "gossipOptionID") ?? 0), bounds);
            Require(GetGossipElementData(child) == data && VisibleFrame(viewport, Native(child)) == bounds,
                "NPC 对话选项正在变化。");
        }

        Require(Get(globals, "GossipFrame") == gossip && VisibleFrame(viewport, gossip) == panel &&
            Get(frame, "gossipOptions") == options && accepts(matches[0]) &&
            Get(view.Address, "frames") == frames, "NPC 对话窗口正在变化。");
        return (true, button);
    }

    private bool IsSpiritHealerOption(ulong option)
    {
        if (NumberField(option, "status") != 0 || NumberField(option, "icon") != SpiritHealerOptionIcon) return false;
        if (NumberField(option, "gossipOptionID") == SpiritHealerOptionId) return true;
        var name = Get(option, "name");
        return name.Kind == String && Text(name) == "让我复活吧。";
    }

    private double? NumberField(ulong table, string key)
    {
        var value = Get(table, key);
        return value.Kind == Number ? BitConverter.Int64BitsToDouble(unchecked((long)value.Address)) : null;
    }

    private ulong GetGossipElementData(ulong frame)
    {
        // ScrollBox GetElementData returns its sole captured Lua table.
        var function = Get(frame, "GetElementData");
        if (function.Kind != Function) return 0;
        var closure = memory.Read(function.Address, 0x40);
        if (closure[0x12] != 0 || closure[0x13] != 1) return 0;
        var upvalue = memory.Read(Pointer(closure.AsSpan(0x38)), 0x20);
        var data = memory.Read(Pointer(upvalue.AsSpan(0x18)), ValueSize);
        return data[8] == TableType ? Table((data[8], ReadUInt64LittleEndian(data))) : 0;
    }
}
