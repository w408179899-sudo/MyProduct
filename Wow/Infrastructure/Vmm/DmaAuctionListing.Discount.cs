using System.Drawing;
using System.Globalization;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Inventory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaAuctionListing
{
    // False means there is no outstanding draft or submission and the queue can advance.
    private async Task<bool> PostDiscountAsync(AuctionWindowUi opened, BagFilterSettings filter, BagItem item,
        int percent, Func<CancellationToken, Task> submit, CancellationToken token)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        ScanListingUi ui;
        while (true)
        {
            await Task.Delay(120, token).ConfigureAwait(false);
            ui = await ReadAsync().ConfigureAwait(false);
            if (ui.Draft is null)
            {
                if (timer.ElapsedMilliseconds < 2000) continue;
                return false;
            }
            if (!ui.Matches(item)) throw new InvalidOperationException("登记物品变化，停止折扣上架。");
            if (ui.Fields is null || ui.Offer is { } other && other.EntryId != item.EntryId) continue;
            if (ui.Offer is null && timer.ElapsedMilliseconds < 7000) continue;
            if (ui.DiscountedPrice(item, percent) is not null) break;
            if (ui.Offer?.Size > 0 && timer.ElapsedMilliseconds < 1800) continue;
            var remove = ui.Fields.Remove;
            await ClickAsync(remove, x => x.Matches(item) && x.Fields?.Remove == remove &&
                x.Offer?.EntryId == ui.Offer?.EntryId && x.DiscountedPrice(item, percent) is null, InputMouseButton.Right);
            while ((await ReadAsync().ConfigureAwait(false)).Draft is not null)
                await Task.Delay(100, token).ConfigureAwait(false);
            return false;
        }

        var commodity = ui.Draft.Commodity;
        var price = ui.DiscountedPrice(item, percent)!.Value;
        var count = commodity ? item.Quantity : 1;
        if (count == 0 || price > 99_999_999_999_999L / count)
            throw new InvalidOperationException("拍卖数量或总价超出范围。");
        bool Editable(ScanListingUi current) => current.Fields is not null && current.Draft?.Commodity == commodity &&
            current.DiscountedPrice(item, percent) == price && snapshots.CurrentRules(filter).DiscountPercent(item) == percent;

        await EnterAsync(f => f.Gold, price / 10000);
        await EnterAsync(f => f.Silver, price / 100 % 100);
        await EnterAsync(f => f.Copper, price % 100);
        await Task.Delay(250, token).ConfigureAwait(false);
        var ready = await ReadAsync().ConfigureAwait(false);
        if (!Editable(ready) || !ready.CanPostDiscount(item, percent, price) || !opened.Window.Contains(ready.Draft!.Post))
            throw new InvalidOperationException("未确认折扣单价、数量或总价，停止上架。");
        await MoveAsync(opened, ready.Draft.Post, token).ConfigureAwait(false);
        if (await snapshots.TryPostDiscountAsync(opened, filter, item, ready, percent, price, submit, token)
            .ConfigureAwait(false) is null)
            throw new InvalidOperationException("提交前物品、报价或折扣变化，未创建拍卖。");
        return true;

        async Task<ScanListingUi> ReadAsync()
        {
            var view = await snapshots.ReadScanListingAsync(opened.Session, token).ConfigureAwait(false);
            return view is not null && WowSkillSnapshotProvider.SameAuction(opened, view.View) ? view :
                throw new InvalidOperationException("拍卖行窗口或角色已变化。");
        }

        async Task ClickAsync(Rectangle hit, Func<ScanListingUi, bool> check, InputMouseButton button)
        {
            if (hit.IsEmpty || !opened.Window.Contains(hit)) throw new InvalidOperationException("拍卖控件位置异常。");
            await MoveAsync(opened, hit, token).ConfigureAwait(false);
            if (await snapshots.TryListingControlAsync(opened, hit, check,
                ct => DmaMerchantSale.ClickAsync(input, button, ct), token).ConfigureAwait(false) is null)
                throw new InvalidOperationException("拍卖控件或报价已变化。");
        }

        async Task EnterAsync(Func<ScanSellFields, Rectangle> field, long amount)
        {
            var hit = field(ui.Fields);
            bool Valid(ScanListingUi current) => Editable(current) && field(current.Fields!) == hit;
            await ClickAsync(hit, Valid, InputMouseButton.Left).ConfigureAwait(false);
            foreach (var key in amount.ToString(CultureInfo.InvariantCulture).Select(c => $"D{c}").Prepend("Ctrl+A"))
                if (await snapshots.TryListingControlAsync(opened, hit, Valid, ct => PressAsync(key, ct), token)
                    .ConfigureAwait(false) is null)
                    throw new InvalidOperationException("价格输入中断，未创建拍卖。");
        }
    }
}
