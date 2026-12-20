using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;
using Wow.Application.Input;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record TaxiButton(int Slot, Rectangle Bounds)
{
    // The transparent rim of a flight icon can be inside Bounds without triggering a tooltip.
    internal Rectangle HoverBounds => Rectangle.Inflate(Bounds, -(Bounds.Width / 4), -(Bounds.Height / 4));
}
internal readonly record struct TaxiButtonRejection(int Slot, string Reason);
internal readonly record struct TaxiButtonScan(Rectangle MapBounds, Rectangle ViewportBounds, int DeclaredCount,
    int MissingFrames, int HiddenFrames, int EmptyBounds, int OutsideMap, TaxiButton? FirstOutsideMap,
    TaxiButtonRejection[] RejectedSlots);

internal readonly record struct TaxiFrameRead(string Step, string? FrameState = null, Rectangle Bounds = default,
    string? InvalidBounds = null);
internal sealed class TaxiWindowReadException(TaxiFrameRead read, Exception inner) : IOException(inner.Message, inner)
{
    internal TaxiFrameRead Read { get; } = read;
}

internal sealed record TaxiWindow(SkillGameSession Session, CursorSnapshot Cursor, bool Blocked, bool GossipOpen,
    RecoveryButton? Service, bool MapOpen, TaxiButton[] Buttons, string Label, string Detail)
{
    internal Rectangle MapBounds { get; init; }

    private static readonly Regex Coins = new(@"\G\s*(\d+)\|A:coin-(gold|silver|copper):14:14:2:0\|a",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    internal static bool TryReadFare(string detail, out ulong fare)
    {
        fare = 0;
        var total = 0UL;
        var end = 0;
        var denominations = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match coin in Coins.Matches(detail))
        {
            if (coin.Index != end || !denominations.Add(coin.Groups[2].Value) ||
                !uint.TryParse(coin.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)) return false;
            total += count * (coin.Groups[2].Value switch { "gold" => 10000UL, "silver" => 100UL, _ => 1UL });
            end += coin.Length;
        }
        if (end == 0 || end != detail.Length) return false;
        fare = total;
        return true;
    }
}

internal sealed partial class WowRecoveryUi
{
    internal TaxiWindow ReadTaxiWindow(SkillGameSession session, CancellationToken token,
        out TaxiButtonScan? scan, out GossipButtonScan? gossipScan, out TaxiFrameRead read)
    {
        scan = null;
        read = new("viewport");
        var (state, globals, viewport) = ReadViewport();
        read = new("taxi_frame");
        var menu = Get(globals, "TaxiFrame");
        var native = menu.Kind == TableType ? Native(Table(menu)) : 0UL;
        var shown = menu.Kind == TableType && FrameShown(native, "TaxiFrame");
        var rect = shown ? ReadRect(native) : default;
        var invalid = shown && (!UiViewport.ValidPoint(rect.Left, rect.Top) ||
                                !UiViewport.ValidPoint(rect.Right, rect.Bottom));
        var map = shown && !invalid ? viewport.Hit(rect) : Rectangle.Empty;
        read = new("taxi_frame", menu.Kind != TableType ? "missing_frame" :
            !shown ? "hidden" : invalid ? "invalid_bounds" : map.IsEmpty ? "empty_bounds" : "visible",
            map, invalid ? rect.ToString() : null);
        // A dormant TaxiFrame can claim visibility while the flight master's dialogue owns the UI.
        // Never infer a closed map from invalid geometry alone.
        if (invalid) Require(NumberField(globals, "NUM_TAXI_BUTTONS") == 0, "航线图坐标异常，无法确认航点状态。");
        read = read with { Step = "blocking_panels" };
        var blocked = ShownDialogs(globals).Length > 0 || HasManagedPanel(globals, "TradeFrame", "MailFrame", "MerchantFrame");
        read = read with { Step = "gossip" };
        gossipScan = blocked || !map.IsEmpty ? null : new GossipButtonScan();
        var gossip = gossipScan is null ? default : ReadGossipButton(globals, viewport, IsTaxiService, token, gossipScan);
        if (invalid)
        {
            Require(!blocked && gossip.Open && gossip.Button != null, "航线图坐标异常，未确认空运服务。");
            read = read with { FrameState = "invalid_bounds_gossip" };
        }
        List<TaxiButton> buttons = [];
        var label = "";
        var detail = "";
        if (!blocked && !map.IsEmpty)
        {
            read = read with { Step = "taxi_buttons" };
            var count = NumberField(globals, "NUM_TAXI_BUTTONS");
            Require(count is >= 0 and <= 512 && Math.Truncate(count.Value) == count, "航线图航点数量无效。");
            var missing = 0;
            var hidden = 0;
            var emptyBounds = 0;
            var outsideMap = 0;
            TaxiButton? firstOutside = null;
            List<TaxiButtonRejection> rejectedSlots = [];
            for (var i = 1; i <= (int)count!.Value; i++)
            {
                token.ThrowIfCancellationRequested();
                var buttonKey = $"TaxiButton{i}";
                var frame = Get(globals, buttonKey);
                if (frame.Kind != TableType)
                {
                    missing++;
                    rejectedSlots.Add(new(i, "missing_frame"));
                    continue;
                }
                var bounds = VisibleFrame(viewport, Native(Table(frame)), out var buttonShown, buttonKey);
                if (!buttonShown)
                {
                    hidden++;
                    rejectedSlots.Add(new(i, "hidden"));
                }
                else if (bounds.IsEmpty)
                {
                    emptyBounds++;
                    rejectedSlots.Add(new(i, "empty_bounds"));
                }
                else if (!map.Contains(bounds))
                {
                    outsideMap++;
                    firstOutside ??= new(i, bounds);
                    rejectedSlots.Add(new(i, "outside_map"));
                }
                else buttons.Add(new(i, bounds));
            }
            scan = new(map, viewport.Bounds, (int)count.Value, missing, hidden, emptyBounds, outsideMap, firstOutside,
                rejectedSlots.ToArray());
            read = read with { Step = "tooltip" };
            if (!Bounds("GameTooltip").IsEmpty)
            {
                label = TooltipLine("GameTooltipTextLeft1");
                detail = TooltipLine("GameTooltipTextLeft2");
                Require(label == TooltipLine("GameTooltipTextLeft1") && detail == TooltipLine("GameTooltipTextLeft2"),
                    "读取期间航点提示发生变化。");
            }
        }
        read = read with { Step = "verify_frame" };
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state, "读取期间航线图发生变化：Lua 状态已切换。");
        Require(Get(globals, "TaxiFrame") == menu, "读取期间航线图发生变化：TaxiFrame 对象已切换。");
        if (invalid)
            Require(Native(Table(menu)) == native && FrameShown(native, "TaxiFrame") && ReadRect(native) == rect &&
                NumberField(globals, "NUM_TAXI_BUTTONS") == 0 && ShownDialogs(globals).Length == 0 &&
                !HasManagedPanel(globals, "TradeFrame", "MailFrame", "MerchantFrame"),
                "读取空运对话期间航线窗口发生变化。");
        else
            Require(VisibleFrame(viewport, menu, "TaxiFrame") == map, "读取期间航线图发生变化：TaxiFrame 可见区域已变化。");
        return new(session, viewport.Cursor, blocked, gossip.Open, gossip.Button, !map.IsEmpty, buttons.ToArray(), label, detail) { MapBounds = map };

        Rectangle Bounds(string name) => VisibleFrame(viewport, Get(globals, name), name);
        string TooltipLine(string name)
        {
            var value = Get(globals, name);
            return !VisibleFrame(viewport, value, name).IsEmpty
                ? ReadLabel(memory, Native(Table(value)), maximum: 160) : "";
        }
        bool IsTaxiService(ulong option, GossipButtonScan? diagnostic)
        {
            var icon = NumberField(option, "icon");
            if (icon != 132057) return Record(false, "icon_mismatch");
            var status = NumberField(option, "status");
            if (status != 0) return Record(false, "status_mismatch", status);
            var id = NumberField(option, "gossipOptionID");
            if (id is 95583 or 95852 or 95853 or 98541 or 98025) return Record(true, "id_match", status, id);
            var nameValue = Get(option, "name");
            var name = nameValue.Kind == String ? Text(nameValue) : null;
            var matches = name is "我需要空运服务。" or "告诉我可以飞到哪里去。";
            return Record(matches, matches ? "name_match" : "name_mismatch", status, id, name);

            bool Record(bool matches, string result, double? observedStatus = null, double? observedId = null, string? observedName = null)
            {
                if (diagnostic is { Options.Count: < 8 })
                    diagnostic.Options.Add(new(Finite(observedId), Finite(icon), Finite(observedStatus), observedName, result));
                return matches;
            }

            static double? Finite(double? number) => number is { } value && double.IsFinite(value) ? value : null;
        }
    }
}
