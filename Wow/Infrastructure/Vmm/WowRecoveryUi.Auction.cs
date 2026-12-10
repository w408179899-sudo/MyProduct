using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record AuctionDraft(int Bag, int Slot, long? MarketPrice, long? TotalPrice, Rectangle Post, bool Commodity = false)
{
    internal uint QuantityFor(BagItem item)
    {
        if ((Bag, Slot) != (item.Bag, item.Slot) || Post.IsEmpty || TotalPrice is not > 0 || item.Quantity == 0) return 0;
        // Search updates can clear the comparison price while leaving the client's filled price intact.
        if (MarketPrice is > 0)
        {
            var count = TotalPrice.Value / MarketPrice.Value;
            return count <= item.Quantity && TotalPrice % MarketPrice == 0 ? (uint)count : 0;
        }

        var defaultQuantity = Commodity ? item.Quantity : 1;
        return TotalPrice % defaultQuantity == 0 ? defaultQuantity : 0;
    }
}

internal sealed record AuctionSellUi(SkillGameSession Session, CursorSnapshot Cursor, Rectangle Window, bool Blocked,
    bool Selling, Rectangle SellTab, AuctionDraft? Draft, MerchantBagSlot[] Slots)
{
    internal Rectangle CloseButton { get; init; }
}

internal sealed partial class WowRecoveryUi
{
    internal AuctionSellUi ReadAuction(SkillGameSession session, CancellationToken token)
    {
        _ = _merchantGuid ??= ResolveMerchantGuid(); // Also verifies the shared frame and bag readers.
        var (state, globals, viewport) = ReadViewport();
        var popup = ShownDialogs(globals);
        var frame = Get(globals, "AuctionHouseFrame");
        var bounds = VisibleFrame(viewport, frame);
        var (offset, mask) = _merchantButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
        var (selling, tab, draft, close) = ReadControls();
        var slots = !bounds.IsEmpty && popup.Length == 0 ? ReadBagSlots(globals, viewport, bounds, token, clipObstructed: true) : [];
        _merchantCursorMode ??= Resolve(memory, CursorModeCode, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF");
        var held = memory.Relative(_merchantCursorMode.Value, 1)[0];
        var busy = !VisibleFrame(viewport, Get(globals, "AuctionHouseMultisellProgressFrame")).IsEmpty;
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state &&
            Get(globals, "AuctionHouseFrame") == frame && VisibleFrame(viewport, frame) == bounds &&
            popup.AsSpan().SequenceEqual(ShownDialogs(globals)) && ReadControls() == (selling, tab, draft, close) &&
            memory.Relative(_merchantCursorMode.Value, 1)[0] == held, "读取期间拍卖行窗口发生变化。");
        var merchantOpen = !VisibleFrame(viewport, Get(globals, "MerchantFrame")).IsEmpty;
        return new(session, viewport.Cursor, bounds, popup.Length != 0 || held != 0 || busy || merchantOpen, selling, tab, draft, slots)
            { CloseButton = close };

        (bool Selling, Rectangle Tab, AuctionDraft? Draft, Rectangle Close) ReadControls()
        {
            if (bounds.IsEmpty) return default;
            var table = Table(frame);
            var commodities = Get(table, "CommoditiesSellFrame");
            var item = Get(table, "ItemSellFrame");
            var active = !VisibleFrame(viewport, commodities).IsEmpty ? commodities : item;
            var sellVisible = !VisibleFrame(viewport, active).IsEmpty;
            var sellTab = VisibleFrame(viewport, Get(globals, "AuctionHouseFrameSellTab"));
            var closeFrame = Get(globals, "AuctionHouseFrameCloseButton");
            var closeButton = closeFrame.Kind == TableType ? AuctionCloseHit(bounds, EnabledButton(closeFrame.Address)) : Rectangle.Empty;
            if (!sellVisible) return (false, sellTab, null, closeButton);
            var sellTable = Table(active);
            var location = Get(sellTable, "itemLocation");
            if (location.Kind == Nil) return (true, sellTab, null, closeButton);

            var bag = Integer(Get(Table(location), "bagID"), 0, 5);
            var slot = Integer(Get(Table(location), "slotIndex"), 1, 128);
            Require(bag.HasValue && slot.HasValue, "拍卖登记来源格位无效。");
            var amount = Copper(Get(sellTable, "searchResultPrice"));
            var total = Table(Get(Table(Get(sellTable, "TotalPrice")), "MoneyDisplayFrame"));
            var totalPrice = Copper(Get(total, "rawCopper"));
            var post = EnabledButton(Table(Get(sellTable, "PostButton")));
            if (!bounds.Contains(post)) post = Rectangle.Empty;
            return (true, sellTab, new(bag!.Value, slot!.Value, amount, totalPrice, post, active == commodities), closeButton);
        }

        Rectangle EnabledButton(ulong table)
        {
            var button = Native(table);
            var hit = VisibleFrame(viewport, button);
            return !hit.IsEmpty && (memory.Read(button + offset, 1)[0] & mask) != 0
                ? hit : Rectangle.Empty;
        }

        static long? Copper((byte Kind, ulong Address) value)
        {
            if (value.Kind == Nil) return null;
            var amount = BitConverter.UInt64BitsToDouble(value.Address);
            Require(value.Kind == Number && double.IsFinite(amount) && amount >= 0 && amount < 1e14 &&
                amount == Math.Truncate(amount), "拍卖行价格无效。");
            return (long)amount;
        }
    }

    internal static Rectangle AuctionCloseHit(Rectangle window, Rectangle button)
    {
        var hit = Rectangle.Intersect(window, button);
        return hit.Width >= 8 && hit.Height >= 8 ? hit : Rectangle.Empty;
    }

    internal static Rectangle AuctionBagHit(Rectangle hit, Rectangle window)
    {
        if (!hit.IntersectsWith(window)) return hit;
        var overlap = Rectangle.Intersect(hit, window);
        Rectangle[] visible =
        [
            Rectangle.FromLTRB(hit.Left, hit.Top, overlap.Left, hit.Bottom),
            Rectangle.FromLTRB(overlap.Right, hit.Top, hit.Right, hit.Bottom),
            Rectangle.FromLTRB(hit.Left, hit.Top, hit.Right, overlap.Top),
            Rectangle.FromLTRB(hit.Left, overlap.Bottom, hit.Right, hit.Bottom)
        ];
        return visible.Where(region => region.Width >= 8 && region.Height >= 8)
            .DefaultIfEmpty().MaxBy(region => region.Width * region.Height);
    }
}
