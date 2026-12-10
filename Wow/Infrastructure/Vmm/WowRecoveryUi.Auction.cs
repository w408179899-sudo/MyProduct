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

internal sealed record AuctionWindowUi(SkillGameSession Session, CursorSnapshot Cursor, Rectangle Window, bool Blocked);

internal interface IAuctionUi
{
    AuctionWindowUi View { get; }
}

internal sealed record AuctionSellTabUi(AuctionWindowUi View, bool Selling, Rectangle Tab) : IAuctionUi;
internal sealed record AuctionSellState(AuctionWindowUi View, bool Selling, bool HasDraft) : IAuctionUi;
internal sealed record AuctionDraftUi(AuctionWindowUi View, bool Selling, AuctionDraft? Draft) : IAuctionUi;
internal sealed record AuctionCloseUi(AuctionWindowUi View, bool HasDraft, Rectangle Button) : IAuctionUi;
internal sealed record AuctionBagUi(AuctionWindowUi View, AuctionBagLocation Location, bool Selling, bool HasDraft, bool BagsOpen,
    MerchantBagSlot? Slot) : IAuctionUi;

internal readonly record struct AuctionBagLocation(int Bag, int Slot)
{
    // The provider uses Guid keys for partitions. A one-based slot keeps the key distinct from its unpartitioned sentinel.
    internal Guid Partition => new(Slot, checked((short)Bag), 0, 0, 0, 0, 0, 0, 0, 0, 0);

    internal static AuctionBagLocation FromPartition(Guid partition)
    {
        Span<byte> bytes = stackalloc byte[16];
        partition.TryWriteBytes(bytes);
        return new(ReadInt16LittleEndian(bytes[4..]), ReadInt32LittleEndian(bytes));
    }
}

internal sealed partial class WowRecoveryUi
{
    internal AuctionWindowUi ReadAuctionWindow(SkillGameSession session) =>
        ReadAuction(session, static _ => false, static (_, _) => { }).View;

    internal AuctionSellTabUi ReadAuctionSellTab(SkillGameSession session)
    {
        var (view, detail) = ReadAuction(session, context =>
            SellPanel(context).IsEmpty
                ? (Selling: false, Tab: VisibleFrame(context.Viewport, Get(context.Globals, "AuctionHouseFrameSellTab")))
                : (Selling: true, Tab: Rectangle.Empty),
            static (before, after) =>
            {
                Require(before.Selling == after.Selling, "读取期间拍卖出售页显示状态发生变化。");
                Require(before.Tab == after.Tab, "读取期间拍卖出售标签位置发生变化。");
            });
        return new(view, detail.Selling, detail.Tab);
    }

    internal AuctionSellState ReadAuctionSellState(SkillGameSession session)
    {
        var (view, detail) = ReadAuction(session, ReadSellState, VerifySellState);
        return new(view, detail.Selling, detail.HasDraft);
    }

    internal AuctionDraftUi ReadAuctionDraft(SkillGameSession session)
    {
        var (view, detail) = ReadAuction(session, ReadDraft, static (before, after) =>
        {
            Require(before.Selling == after.Selling, "读取期间拍卖出售页显示状态发生变化。");
            Require((before.Draft?.Bag, before.Draft?.Slot, before.Draft?.Commodity) ==
                (after.Draft?.Bag, after.Draft?.Slot, after.Draft?.Commodity), "读取期间拍卖登记格位或物品类型发生变化。");
            Require(before.Draft?.MarketPrice == after.Draft?.MarketPrice, "读取期间拍卖参考价发生变化。");
            Require(before.Draft?.TotalPrice == after.Draft?.TotalPrice, "读取期间拍卖总价发生变化。");
            Require(before.Draft?.Post == after.Draft?.Post, "读取期间创建拍卖按钮位置或启用状态发生变化。");
        });
        return new(view, detail.Selling, detail.Draft);

        (bool Selling, AuctionDraft? Draft) ReadDraft(AuctionReadContext context)
        {
            var panel = SellPanel(context);
            if (panel.IsEmpty) return (false, null);
            var sellTable = panel.Table;
            var location = Get(sellTable, "itemLocation");
            if (location.Kind == Nil) return (true, null);
            var bag = Integer(Get(Table(location), "bagID"), 0, 5);
            var slot = Integer(Get(Table(location), "slotIndex"), 1, 128);
            Require(bag.HasValue && slot.HasValue, "拍卖登记来源格位无效。");
            var amount = Copper(Get(sellTable, "searchResultPrice"));
            var total = Table(Get(Table(Get(sellTable, "TotalPrice")), "MoneyDisplayFrame"));
            var totalPrice = Copper(Get(total, "rawCopper"));
            var post = EnabledAuctionButton(context.Viewport, Get(sellTable, "PostButton"));
            if (!context.Bounds.Contains(post)) post = Rectangle.Empty;
            return (true, new(bag!.Value, slot!.Value, amount, totalPrice, post, panel.Commodity));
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

    internal AuctionCloseUi ReadAuctionClose(SkillGameSession session)
    {
        var (view, detail) = ReadAuction(session, context =>
            (HasDraft: ReadSellState(context).HasDraft,
             Button: AuctionCloseHit(context.Bounds,
                 EnabledAuctionButton(context.Viewport, Get(context.Globals, "AuctionHouseFrameCloseButton")))),
            static (before, after) =>
            {
                Require(before.HasDraft == after.HasDraft, "读取期间拍卖登记状态发生变化。");
                Require(before.Button == after.Button, "读取期间拍卖关闭按钮位置或启用状态发生变化。");
            });
        return new(view, detail.HasDraft, detail.Button);
    }

    internal AuctionBagUi ReadAuctionBag(SkillGameSession session, AuctionBagLocation location, CancellationToken token)
    {
        var (view, detail) = ReadAuction(session, context =>
        {
            var sell = ReadSellState(context);
            if (!sell.Selling || sell.HasDraft) return (sell, BagsOpen: false, Slot: (MerchantBagSlot?)null);
            _ = _merchantGuid ??= ResolveMerchantGuid(); // Verifies the shared bag frame layout.
            var slots = ReadBagSlots(context.Globals, context.Viewport, context.Bounds, token,
                out var open, clipObstructed: true, target: (location.Bag, location.Slot));
            return (sell, BagsOpen: open, Slot: slots.SingleOrDefault());
        },
        static (before, after) =>
        {
            VerifySellState(before.sell, after.sell);
            Require(before.BagsOpen == after.BagsOpen, "读取期间拍卖背包窗口显示状态发生变化。");
            Require(before.Slot == after.Slot, "读取期间待登记的背包格位、数量或点击区域发生变化。");
        });
        return new(view, location, detail.sell.Selling, detail.sell.HasDraft, detail.BagsOpen, detail.Slot);
    }

    private (AuctionWindowUi View, T Detail) ReadAuction<T>(SkillGameSession session,
        Func<AuctionReadContext, T> read, Action<T, T> verify)
    {
        var (state, globals, viewport) = ReadViewport();
        var frame = Get(globals, "AuctionHouseFrame");
        var bounds = VisibleFrame(viewport, frame);
        var popup = ShownDialogs(globals);
        _merchantCursorMode ??= Resolve(memory, CursorModeCode, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF");
        var held = memory.Relative(_merchantCursorMode.Value, 1)[0];
        var busy = IsShown("AuctionHouseMultisellProgressFrame");
        var merchantOpen = IsShown("MerchantFrame");
        var blocked = popup.Length != 0 || held != 0 || busy || merchantOpen;
        var context = new AuctionReadContext(globals, viewport, bounds, frame);
        T detail = default!;
        if (!bounds.IsEmpty && !blocked)
        {
            detail = read(context);
            verify(detail, read(context));
        }

        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state, "读取期间拍卖界面脚本状态发生变化。");
        Require(Get(globals, "AuctionHouseFrame") == frame && VisibleFrame(viewport, frame) == bounds,
            "读取期间拍卖窗口身份、可见性或位置发生变化。");
        Require(popup.AsSpan().SequenceEqual(ShownDialogs(globals)), "读取期间拍卖弹窗状态发生变化。");
        Require(memory.Relative(_merchantCursorMode.Value, 1)[0] == held, "读取期间拍卖鼠标持有物品状态发生变化。");
        Require(IsShown("AuctionHouseMultisellProgressFrame") == busy, "读取期间批量拍卖进度窗口状态发生变化。");
        Require(IsShown("MerchantFrame") == merchantOpen, "读取期间商人窗口状态发生变化。");
        return (new(session, viewport.Cursor, bounds, blocked), detail);

        bool IsShown(string name) => !VisibleFrame(viewport, Get(globals, name)).IsEmpty;
    }

    private static void VerifySellState((bool Selling, bool HasDraft) before, (bool Selling, bool HasDraft) after)
    {
        Require(before.Selling == after.Selling, "读取期间拍卖出售页显示状态发生变化。");
        Require(before.HasDraft == after.HasDraft, "读取期间拍卖登记状态发生变化。");
    }

    private (bool Selling, bool HasDraft) ReadSellState(AuctionReadContext context)
    {
        var panel = SellPanel(context);
        return (!panel.IsEmpty, !panel.IsEmpty && Get(panel.Table, "itemLocation").Kind != Nil);
    }

    private AuctionSellPanel SellPanel(AuctionReadContext context)
    {
        var table = Table(context.Frame);
        var commodities = Get(table, "CommoditiesSellFrame");
        if (!VisibleFrame(context.Viewport, commodities).IsEmpty) return new(Table(commodities), true);
        var item = Get(table, "ItemSellFrame");
        return VisibleFrame(context.Viewport, item).IsEmpty ? default : new(Table(item), false);
    }

    private Rectangle EnabledAuctionButton(UiViewport viewport, (byte Kind, ulong Address) frame)
    {
        if (frame.Kind != TableType) return Rectangle.Empty;
        var button = Native(Table(frame));
        var hit = VisibleFrame(viewport, button);
        if (hit.IsEmpty) return Rectangle.Empty;
        var (offset, mask) = _merchantButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
        return (memory.Read(button + offset, 1)[0] & mask) != 0 ? hit : Rectangle.Empty;
    }

    private readonly record struct AuctionReadContext(ulong Globals, UiViewport Viewport, Rectangle Bounds, (byte Kind, ulong Address) Frame);
    private readonly record struct AuctionSellPanel(ulong Table, bool Commodity)
    {
        internal bool IsEmpty => Table == 0;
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
