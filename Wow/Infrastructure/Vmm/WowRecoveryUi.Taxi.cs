using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;
using Wow.Application.Input;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record TaxiButton(int Slot, Rectangle Bounds);
internal sealed record TaxiWindow(SkillGameSession Session, CursorSnapshot Cursor, bool Blocked, bool GossipOpen,
    RecoveryButton? Service, bool MapOpen, TaxiButton[] Buttons, string Label, string Detail)
{
    private static readonly Regex Coins = new(@"\G\s*(\d+)\|A:coin-(gold|silver|copper):14:14:2:0\|a",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    internal bool CurrentStation => Detail is "你在这里" or "You are here" or "You are here.";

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
    internal TaxiWindow ReadTaxiWindow(SkillGameSession session, CancellationToken token)
    {
        var (state, globals, viewport) = ReadViewport();
        var menu = Get(globals, "TaxiFrame");
        var map = VisibleFrame(viewport, menu);
        var blocked = ShownDialogs(globals).Length > 0 || HasTradeOrMailPanel(globals, includeMerchant: true);
        var gossip = blocked || !map.IsEmpty ? default : ReadGossipButton(globals, viewport, IsTaxiService, token);
        List<TaxiButton> buttons = [];
        var label = "";
        var detail = "";
        if (!blocked && !map.IsEmpty)
        {
            var count = NumberField(globals, "NUM_TAXI_BUTTONS");
            Require(count is >= 0 and <= 512 && Math.Truncate(count.Value) == count, "航线图航点数量无效。");
            for (var i = 1; i <= (int)count!.Value; i++)
            {
                token.ThrowIfCancellationRequested();
                var button = Bounds($"TaxiButton{i}");
                if (!button.IsEmpty && map.Contains(button)) buttons.Add(new(i, button));
            }
            if (!Bounds("GameTooltip").IsEmpty)
            {
                label = TooltipLine("GameTooltipTextLeft1");
                detail = TooltipLine("GameTooltipTextLeft2");
                Require(label == TooltipLine("GameTooltipTextLeft1") && detail == TooltipLine("GameTooltipTextLeft2"),
                    "读取期间航点提示发生变化。");
            }
        }
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state && Get(globals, "TaxiFrame") == menu &&
            VisibleFrame(viewport, menu) == map, "读取期间航线图发生变化。");
        return new(session, viewport.Cursor, blocked, gossip.Open, gossip.Button, !map.IsEmpty, buttons.ToArray(), label, detail);

        Rectangle Bounds(string name) => VisibleFrame(viewport, Get(globals, name));
        string TooltipLine(string name)
        {
            var value = Get(globals, name);
            return !VisibleFrame(viewport, value).IsEmpty
                ? ReadLabel(memory, Native(Table(value)), maximum: 160) : "";
        }
        bool IsTaxiService(ulong option)
        {
            if (NumberField(option, "icon") != 132057 || NumberField(option, "status") != 0) return false;
            if (NumberField(option, "gossipOptionID") is 95583 or 95852 or 95853 or 98541 or 98025) return true;
            var name = Get(option, "name");
            return name.Kind == String && Text(name) is "我需要空运服务。" or "告诉我可以飞到哪里去。";
        }
    }
}
