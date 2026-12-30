using Wow.Core.Inventory;
using System.Drawing;
using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record AuctionQuoteUi(AuctionWindowUi View, CommodityQuote Quote) : IAuctionUi;
internal readonly record struct CommodityQuote(int Id, string Name, int Quantity, long Copper,
    Rectangle Refresh, Rectangle Buy, bool Dialog, Rectangle Confirm, ulong Results, Rectangle Notice = default, Rectangle Cancel = default, bool Rejected = false, bool Processing = false, string Message = "");

internal sealed partial class WowRecoveryUi
{
    internal static bool IsAuctionRejection(string message) =>
        message.Contains("该物品已不存在", StringComparison.Ordinal) ||
        message.Contains("该物品不存在", StringComparison.Ordinal) ||
        message.Contains("缺货", StringComparison.Ordinal) ||
        message.Contains("已售罄", StringComparison.Ordinal) ||
        message.Contains("购买失败", StringComparison.Ordinal);

    internal AuctionQuoteUi ReadCommodity(SkillGameSession session)
    {
        var (view, quote) = ReadAuction(session, ReadCommodityQuote,
            static (a, b) => Require(a == b, "读取期间购买报价变化。"));
        return new(view, quote);
    }

    private CommodityQuote ReadCommodityQuote(AuctionReadContext context)
    {
        var root = Table(context.Frame);
        var page = Get(root, "CommoditiesBuyFrame");
        if (VisibleFrame(context.Viewport, page, "CommoditiesBuyFrame", true).IsEmpty) return default;
        var list = Table(Get(page.Address, "ItemList"));
        var display = Table(Get(page.Address, "BuyDisplay"));
        var item = Table(Get(display, "ItemDisplay"));
        var id = Integer(Get(list, "itemID"), 1, int.MaxValue);
        if (id is null || Integer(Get(item, "item"), 1, int.MaxValue) != id) return default;
        var link = Get(item, "itemLink");
        if (link.Kind != String) return default;
        var text = Text(link);
        var start = text.IndexOf("|h[", StringComparison.Ordinal);
        var end = text.LastIndexOf("]|h", StringComparison.Ordinal);
        if (start < 0 || end <= start + 3 || !text.Contains($"|Hitem:{id}:", StringComparison.Ordinal)) return default;
        var name = text[(start + 3)..end];
        var dialog = Get(root, "BuyDialog");
        if (!VisibleFrame(context.Viewport, dialog, "BuyDialog", true).IsEmpty)
        {
            var same = Integer(Get(dialog.Address, "itemID"), 1, int.MaxValue) == id;
            var count = Integer(Get(dialog.Address, "quantity"), 1, int.MaxValue) ?? 0;
            var confirm = Button(dialog.Address, "BuyNowButton");
            var notice = same && confirm.IsEmpty ? Button(dialog.Address, "OkayButton") : default;
            var processing = confirm.IsEmpty && notice.IsEmpty &&
                !VisibleFrame(context.Viewport, Get(dialog.Address, "LoadingSpinner"), "LoadingSpinner", true).IsEmpty;
            var rejected = false;
            var message = "";
            if (same && confirm.IsEmpty)
            {
                var notification = Get(dialog.Address, "Notification");
                if (!VisibleFrame(context.Viewport, notification, "Notification", true).IsEmpty)
                {
                    var label = Get(notification.Address, "Text");
                    if (!VisibleFrame(context.Viewport, label, "Text", true).IsEmpty)
                    {
                        message = ReadLabel(memory, Native(Table(label)), 512);
                        rejected = IsAuctionRejection(message);
                    }
                }
            }
            var cancel = same && notice.IsEmpty ? Button(dialog.Address, "CancelButton") : default;
            return new(id.Value, name, count, same && notice.IsEmpty ? Price(Table(Get(dialog.Address, "PriceFrame"))) : 0,
                default, default, true, confirm, 0, notice, cancel, rejected, processing, message);
        }
        if (!VisibleFrame(context.Viewport, Get(root, "DialogOverlay"), "DialogOverlay", true).IsEmpty) return default;
        var refresh = Button(Table(Get(list, "RefreshFrame")), "RefreshButton");
        var quantity = Integer(Get(list, "quantitySelected"), 1, int.MaxValue) ?? 0;
        var ready = NumberField(list, "state") == 4;
        var total = ready ? Price(Table(Get(Table(Get(display, "TotalPrice")), "MoneyDisplayFrame"))) : 0;
        var buy = ready ? Button(display, "BuyButton") : default;
        var view = Table(Get(Table(Get(list, "ScrollBox")), "view"));
        var results = Get(view, "dataProvider") is (TableType, var provider) ? provider : 0;
        return new(id.Value, name, quantity, total, refresh, buy, false, default, results);

        Rectangle Button(ulong owner, string key) => EnabledAuctionButton(context.Viewport, Get(owner, key), key, true);
        long Price(ulong frame) => NumberField(frame, "rawCopper") is > 0 and < 1e14 and { } value &&
            value == Math.Truncate(value) ? (long)value : 0;
    }
}

internal interface ICommoditySource
{
    SkillObservation<AuctionQuoteUi> ObserveCommodity(SkillGameSession session);
}

internal sealed partial class WowSkillReader : ICommoditySource
{
    public SkillObservation<AuctionQuoteUi> ObserveCommodity(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadCommodity(session), true);
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<AuctionQuoteUi> Commodity = new("auction.commodity",
        (source, session, _, _) => ((ICommoditySource)source).ObserveCommodity(session));

    internal Task<AuctionQuoteUi?> ReadCommodityAsync(SkillGameSession session, CancellationToken token) =>
        ReadAuctionStepAsync(Commodity, session, token);

    internal Task<MerchantWallet> ReadScanWalletAsync(CancellationToken token) => ReadAsync(Wallet, token);

    internal Task<MerchantWallet?> ReadAuctionWalletAsync(SkillGameSession session, CancellationToken token) =>
        ReadAuctionStepAsync(Wallet, session, token);

    internal Task<WowSnapshotStamp?> TryCommodityDialogAsync(AuctionWindowUi opened, Func<AuctionQuoteUi, bool> check,
        Func<CancellationToken, Task> click, CancellationToken token) =>
        TryAuctionControlAsync(Commodity, opened, Rectangle.Empty, ui =>
        {
            if (!check(ui) || !ui.Quote.Dialog) return false;
            var q = ui.Quote;
            if (q.Confirm.IsEmpty == q.Notice.IsEmpty) return false;
            var button = q.Confirm.IsEmpty ? q.Notice : q.Confirm;
            return opened.Window.Contains(button) && button.Contains(ui.View.Cursor.Position);
        }, () => PublicationBoundary(Commodity), click, token);

    internal Task<WowSnapshotStamp?> ClickCommodityAsync(AuctionWindowUi opened, Rectangle hit, Func<CommodityQuote, bool> check,
        Func<CancellationToken, Task> click, CancellationToken token) =>
        hit.IsEmpty ? Task.FromResult<WowSnapshotStamp?>(null) :
        TryAuctionControlAsync(Commodity, opened, hit, ui => check(ui.Quote), () => PublicationBoundary(Commodity), click, token);
}
