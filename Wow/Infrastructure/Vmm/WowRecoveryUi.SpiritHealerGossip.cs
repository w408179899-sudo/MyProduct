using System.Drawing;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record GossipOptionScan(double? Id, double? Icon, double? Status, string? Name, string Result);

internal sealed class GossipButtonScan
{
    internal string Result { get; set; } = "closed";
    internal Rectangle PanelBounds { get; set; }
    internal int? OptionCount { get; set; }
    internal int? MatchCount { get; set; }
    internal int? FrameCount { get; set; }
    internal List<GossipOptionScan> Options { get; } = [];
    internal Dictionary<string, int> FrameRejections { get; } = [];
    internal double? FirstWrongButtonType { get; set; }
    internal Rectangle? FirstOutsideBounds { get; set; }

    internal void RejectFrame(string reason) => FrameRejections[reason] = FrameRejections.GetValueOrDefault(reason) + 1;
}

internal sealed partial class WowRecoveryUi
{
    private const int SpiritHealerOptionIcon = 132054;
    private const int SpiritHealerOptionId = 96031;

    private (bool Open, RecoveryButton? Button) ReadSpiritHealerGossip(ulong globals, UiViewport viewport, CancellationToken token) =>
        ReadGossipButton(globals, viewport, (option, _) => IsSpiritHealerOption(option), token);

    private (bool Open, RecoveryButton? Button) ReadGossipButton(ulong globals, UiViewport viewport,
        Func<ulong, GossipButtonScan?, bool> accepts, CancellationToken token, GossipButtonScan? scan = null)
    {
        var gossip = Get(globals, "GossipFrame");
        var panel = VisibleFrame(viewport, gossip, "GossipFrame");
        if (panel.IsEmpty) return default;
        if (scan is not null) scan.PanelBounds = panel;
        var frame = Table(gossip);
        var options = Get(frame, "gossipOptions");
        if (options.Kind != TableType) return Missing("missing_gossip_options");
        var entries = ReadShownDialogArray(memory, Table(options));
        var matches = entries.Where(option => accepts(option, scan)).ToArray();
        if (scan is not null)
        {
            scan.OptionCount = entries.Length;
            scan.MatchCount = matches.Length;
        }
        if (matches.Length != 1) return Missing(matches.Length == 0 ? "no_service_option" : "multiple_service_options");

        var greeting = Get(frame, "GreetingPanel");
        if (greeting.Kind != TableType) return Missing("missing_greeting_panel");
        var scroll = Get(greeting.Address, "ScrollBox");
        if (scroll.Kind != TableType) return Missing("missing_scroll_box");
        var view = Get(scroll.Address, "view");
        if (view.Kind != TableType) return Missing("missing_scroll_view");
        var frames = Get(view.Address, "frames");
        if (frames.Kind != TableType) return Missing("missing_scroll_frames");

        RecoveryButton? button = null;
        var children = ReadShownDialogArray(memory, Table(frames));
        if (scan is not null) scan.FrameCount = children.Length;
        foreach (var child in children)
        {
            token.ThrowIfCancellationRequested();
            var data = GetGossipElementData(child, out var issue);
            if (data == 0)
            {
                scan?.RejectFrame(issue!);
                continue;
            }
            var buttonType = NumberField(data, "buttonType");
            if (buttonType != 3)
            {
                if (scan is not null && buttonType is { } type && double.IsFinite(type)) scan.FirstWrongButtonType ??= type;
                scan?.RejectFrame(buttonType is null ? "missing_button_type" : "wrong_button_type");
                continue;
            }
            var info = Get(data, "info");
            if (info != (TableType, matches[0]))
            {
                scan?.RejectFrame(info.Kind != TableType ? "missing_info_table" : "different_option_table");
                continue;
            }
            var bounds = VisibleFrame(viewport, Native(child), out var shown, "GossipOption", child: true);
            if (bounds.IsEmpty)
            {
                scan?.RejectFrame(shown ? "empty_button_bounds" : "hidden_button");
                continue;
            }
            if (!panel.Contains(bounds))
            {
                if (scan is not null) scan.FirstOutsideBounds ??= bounds;
                scan?.RejectFrame("outside_panel");
                continue;
            }
            if (button is not null) return Missing("multiple_clickable_buttons");
            button = new((int)(NumberField(matches[0], "gossipOptionID") ?? 0), bounds);
            Require(GetGossipElementData(child, out _) == data && VisibleFrame(viewport, Native(child), "GossipOption", child: true) == bounds,
                "NPC 对话选项正在变化。");
        }

        Require(Get(globals, "GossipFrame") == gossip && VisibleFrame(viewport, gossip, "GossipFrame") == panel &&
            Get(frame, "gossipOptions") == options && accepts(matches[0], null) &&
            Get(view.Address, "frames") == frames, "NPC 对话窗口正在变化。");
        if (scan is not null) scan.Result = button is null ? "no_clickable_button" : "ready";
        return (true, button);

        (bool Open, RecoveryButton? Button) Missing(string reason)
        {
            if (scan is not null) scan.Result = reason;
            return (true, null);
        }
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

    private ulong GetGossipElementData(ulong frame, out string? issue)
    {
        // ScrollBox GetElementData returns its sole captured Lua table.
        var function = Get(frame, "GetElementData");
        issue = "missing_element_function";
        if (function.Kind != Function) return 0;
        var closure = memory.Read(function.Address, 0x40);
        issue = "unexpected_element_closure";
        if (closure[0x12] != 0 || closure[0x13] != 1) return 0;
        var upvalue = memory.Read(Pointer(closure.AsSpan(0x38)), 0x20);
        var data = memory.Read(Pointer(upvalue.AsSpan(0x18)), ValueSize);
        issue = "element_value_not_table";
        if (data[8] != TableType) return 0;
        issue = null;
        return Table((data[8], ReadUInt64LittleEndian(data)));
    }
}
