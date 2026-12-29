using System.Drawing;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record ScanOffer(uint EntryId, ulong Results, int First, int Size, long[] Prices)
{
    public bool Equals(ScanOffer? other) => other is not null && EntryId == other.EntryId && Results == other.Results &&
        First == other.First && Size == other.Size && Prices.AsSpan().SequenceEqual(other.Prices);
    public override int GetHashCode() => HashCode.Combine(EntryId, Results, First, Size);
}
internal sealed record ScanSellFields(Rectangle Gold, Rectangle Silver, Rectangle Copper,
    Rectangle Duration, Rectangle FirstOption, bool TwoHours, Rectangle Remove);
internal sealed record ScanListingUi(AuctionWindowUi View, AuctionDraft? Draft, ScanOffer? Offer,
    ScanSellFields? Fields) : IAuctionUi
{
    internal long? DiscountedPrice(BagItem item, int percent)
    {
        if (percent is < 80 or > 100 || !Matches(item) ||
            Offer is not { Results: > 0, First: 1, Size: > 0, Prices: [> 0 and < 100_000_000_000_000, ..] } quote ||
            quote.EntryId != item.EntryId || item.EntryId == 0) return null;
        var prices = quote.Prices;
        for (var i = 1; i < prices.Length; i++)
            if (prices[i] < prices[i - 1]) return null;
        return Math.Max(1, prices[0] * percent / 100);
    }

    internal bool CanPostDiscount(BagItem item, int percent, long price) =>
        !View.Blocked && DiscountedPrice(item, percent) == price &&
        Draft!.MatchesPrice(item, Draft.Commodity ? item.Quantity : 1, price);

#if WOW_LOCAL_AUCTION
    internal static long? Target(long[] prices) =>
        prices is [> 0, > 0, > 1 and < 100_000_000_000_000, ..] &&
        prices[0] <= prices[1] && prices[1] <= prices[2] ? prices[2] - 1 : null;

#endif
    internal bool Matches(BagItem item) => Draft is { } d && d.Bag == item.Bag && d.Slot == item.Slot;

#if WOW_LOCAL_AUCTION
    internal long? PriceFor(BagItem item) =>
        Offer is { Results: > 0, First: 1, Size: >= 3 } offer && offer.EntryId == item.EntryId
            ? Target(offer.Prices) : null;

    internal bool CanPost(BagItem item, long price) => Matches(item) && !View.Blocked && Fields is { TwoHours: true } &&
        PriceFor(item) == price &&
        Draft!.MatchesPrice(item, Draft.Commodity ? item.Quantity : 1, price);
#endif
}

internal sealed partial class WowRecoveryUi
{
    private IEnumerable<(ulong Frame, ulong Data, Rectangle Hit)> AuctionRows(AuctionReadContext context, ulong list, bool items = false)
    {
        var box = Get(list, "ScrollBox");
        var clip = VisibleFrame(context.Viewport, box, "ScrollBox", true);
        if (clip.IsEmpty) yield break;
        var frames = Table(Get(Table(Get(Table(box), "view")), "frames"));
        foreach (var frame in ReadShownDialogArray(memory, frames))
        {
            var hit = Rectangle.Intersect(clip, VisibleFrame(context.Viewport, Native(frame), "AuctionRow", true));
            if (hit.Height < 8) continue;
            var data = items ? Table(Get(frame, "rowData")) : GetGossipElementData(frame, out _);
            Require(data != 0, "拍卖列表行没有对应数据。");
            yield return (frame, data, hit);
        }
    }

    internal ScanListingUi ReadScanListing(SkillGameSession session)
    {
        var (view, data) = ReadAuction(session, ReadListing, static (first, second) =>
            Require(first == second, "读取期间上架商品、报价或时限变化。"));
        return new(view, data.Draft, data.Offer, data.Fields);

        (AuctionDraft? Draft, ScanOffer? Offer, ScanSellFields? Fields) ReadListing(AuctionReadContext context)
        {
            var panel = SellPanel(context);
            if (panel.IsEmpty || Get(panel.Table, "itemLocation") is not (TableType, var location)) return default;
            var bag = Integer(Get(location, "bagID"), 0, 5);
            var slot = Integer(Get(location, "slotIndex"), 1, 128);
            Require(bag.HasValue && slot.HasValue, "上架格位无效。");
            var sell = panel.Table;
            Rectangle Hit(ulong owner, string key)
            {
                var hit = VisibleFrame(context.Viewport, Get(owner, key), key, true);
                return context.Bounds.Contains(hit) ? hit : default;
            }
            var post = EnabledAuctionButton(context.Viewport, Get(sell, "PostButton"), "PostButton", true);
            var money = Table(Get(Table(Get(sell, "PriceInput")), "MoneyInputFrame"));
            var total = Table(Get(Table(Get(sell, "TotalPrice")), "MoneyDisplayFrame"));
            var amount = NumberField(total, "rawCopper");
            var draft = new AuctionDraft(bag!.Value, slot!.Value, null,
                amount is > 0 and < 1e14 && amount == Math.Truncate(amount.Value) ? (long)amount.Value : null,
                context.Bounds.Contains(post) ? post : default, panel.Commodity);
            var time = Table(Get(sell, "Duration"));
            var dropdown = Table(Get(time, "Dropdown"));
            var duration = Hit(time, "Dropdown");
            var twoHours = Integer(Get(time, "durationIndex"), 1, 3) == 1 &&
                Get(dropdown, "Text") is (TableType, var label) && IsTwoHours(ReadLabel(memory, Native(label)));
            var first = Rectangle.Empty;
            if (Get(dropdown, "menu").Kind == TableType && !duration.IsEmpty &&
                Get(context.Globals, "AUCTION_DURATION_ONE") is (String, var text) && IsTwoHours(Text((String, text))))
            {
                // The first radio row is anchored below the duration dropdown. Recheck the selected label before posting.
                var row = new Rectangle(duration.Left + 8, duration.Bottom + 8, duration.Width - 16, 16);
                if (context.Bounds.Contains(row) && row.Width > 0) first = row;
            }
            var display = Table(Get(sell, "ItemDisplay"));
            var listKey = panel.Commodity ? "CommoditiesSellList" : "ItemSellList";
            var list = Table(Get(Table(context.Frame), listKey));
            var fields = new ScanSellFields(Hit(money, "GoldBox"), Hit(money, "SilverBox"), Hit(money, "CopperBox"),
                duration, first, twoHours, Hit(display, "ItemButton"));
            var id = panel.Commodity ? Integer(Get(list, "itemID"), 1, int.MaxValue) :
                Get(sell, "listDisplayedItemKey") is (TableType, var key) ? Integer(Get(key, "itemID"), 1, int.MaxValue) : null;
            if (!id.HasValue) return (draft, null, fields);
            var state = NumberField(list, "state");
            if (state == 2) return (draft, new((uint)id.Value, 0, 0, 0, []), fields);
            if (state != 4) return (draft, null, fields);
            var scroll = Table(Get(Table(Get(list, "ScrollBox")), "view"));
            if (Get(scroll, "dataProvider") is not (TableType, var provider) ||
                Integer(Get(scroll, "dataIndexBegin"), 1, 100000) is not int firstIndex) return (draft, null, fields);
            var size = Integer(Get(provider, "size"), 1, 100000);
            var prices = new List<long>();
            var rows = AuctionRows(context, list, items: true).OrderBy(row => row.Hit.Y).ToArray();
            if (rows.Length == 0 || !size.HasValue) return (draft, null, fields);
            foreach (var row in rows.Take(3))
            {
                if (Get(row.Data, "itemKey") is (TableType, var itemKey) &&
                    Integer(Get(itemKey, "itemID"), 1, int.MaxValue) != id) return (draft, null, fields);
                var price = NumberField(row.Data, panel.Commodity ? "unitPrice" : "buyoutAmount");
                prices.Add(price is > 0 and < 1e14 && price == Math.Truncate(price.Value) ? (long)price.Value : 0);
            }
            if (firstIndex + rows.Length - 1 > size.Value) return (draft, null, fields);
            return (draft, new((uint)id.Value, provider, firstIndex, size.Value,
                prices.ToArray()), fields);
        }
    }

    internal static bool IsTwoHours(string text) => System.Text.RegularExpressions.Regex.IsMatch(text,
        @"^\s*2\s*(?:小时|小時|hours?|hrs?|h)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
