#if WOW_LOCAL_AUCTION
using System.Drawing;
using System.Globalization;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Inventory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaAuctionListing
{
    internal async Task<(bool Complete, string Message)> ListAtThirdPriceAsync(AuctionWindowUi opened, AuctionScanSettings rule,
        IProgress<string> progress, Func<Rectangle, CancellationToken, Task> move, CancellationToken token)
    {
        var session = opened.Session;
        var inventory = await snapshots.ReadListingInventoryAsync(session, token)
            ?? throw new InvalidOperationException("角色已变化，未读取到背包。");
        var candidates = inventory.Items.Where(item => item.EntryId > 0 && item.Name == rule.Item &&
            (rule.ItemId == 0 || item.EntryId == rule.ItemId)).ToArray();
        if (candidates.Length == 0) return (true, $"背包里没有「{rule.Item}」，未上架。");
        if (candidates.Any(item => item.EntryId != candidates[0].EntryId))
            return (false, $"背包里有多个同名「{rule.Item}」，请从材料列表选定后再上架。");
        var filter = new BagFilterSettings { Auction = [rule.Item] };
        var listed = 0;
        long quantity = 0;
        var skipped = 0;
        foreach (var original in candidates)
        {
            var item = original;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                progress.Report($"已上架 {listed} 笔，跳过 {skipped} 格，正在登记 {item.Name}");

                var sent = false;
                var staged = false;
                var reason = "登记未成功";
                try
                {
                    using var prepare = CancellationTokenSource.CreateLinkedTokenSource(token);
                    prepare.CancelAfter(TimeSpan.FromSeconds(30));
                    await StageAsync(opened, filter, item, () => { }, prepare.Token, scanMove: move);
                    staged = true;
                    reason = await PrepareAndPostAsync(item, filter, async ct =>
                    {
                        sent = true;
                        await DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, ct);
                    }, prepare.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    if (staged && !sent) return (false, $"{item.Name} 上架准备超时，已停止，未清除草稿。");
                    reason = "准备超时";
                }
                catch (Exception error) when (error is RegistrationRejected or TimeoutException or IOException ||
                    sent && error is InvalidOperationException)
                {
                    reason = error.Message;
                }
                if (!sent)
                {
                    skipped++;
                    logger?.Info("auction.scan.list_skipped", new Dictionary<string, object?>
                        { ["item"] = item.Name, ["entryId"] = item.EntryId, ["reason"] = reason });
                    progress.Report($"跳过 {item.Name}，{reason}");
                    using var clear = CancellationTokenSource.CreateLinkedTokenSource(token);
                    clear.CancelAfter(TimeSpan.FromSeconds(5));
                    var ui = await ReadAsync(clear.Token);
                    if (ui.Draft is not null)
                    {
                        if (!ui.Matches(item) || !await ClickAsync(ui, x => x.Fields!.Remove, clear.Token, InputMouseButton.Right))
                            throw new InvalidOperationException("登记物品变化，已停止上架。");
                        while ((await ReadAsync(clear.Token)).Draft is not null) await Task.Delay(100, clear.Token);
                    }
                    break;
                }
                using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(token);
                confirmation.CancelAfter(ManualPostConfirmationWindow);
                AuctionPostConfirmation? receipt = null;
                try { receipt = await snapshots.ConfirmPendingAuctionAsync(session, confirmation.Token, wait: true); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                if (receipt is null)
                    return (false, $"已上架 {listed} 笔，{item.Name} 已提交但未确认，停止上架，请核对。");
                listed++;
                quantity += receipt.Quantity;
                if (receipt.Remaining is not { } rest || rest.Quantity == 0) break;
                if (rest.Id != item.Id || rest.EntryId != item.EntryId || rest.Quantity >= item.Quantity)
                    return (false, "上架后物品变化，已停止。");
                item = rest;
            }
        }
        return (true, $"「{rule.Item}」上架完成，共 {listed} 笔、{quantity} 件，跳过 {skipped} 格。");

        async Task<ScanListingUi> ReadAsync(CancellationToken ct)
        {
            var ui = await snapshots.ReadScanListingAsync(session, ct);
            return ui is not null && WowSkillSnapshotProvider.SameAuction(opened, ui.View) ? ui :
                throw new InvalidOperationException("上架期间角色、拍卖行或弹窗状态已变化。");
        }

        async Task<bool> ClickAsync(ScanListingUi ui, Func<ScanListingUi, Rectangle> control,
            CancellationToken ct, InputMouseButton button = InputMouseButton.Left)
        {
            if (ui.Fields is null || ui.Draft is null) return false;
            var hit = control(ui);
            if (hit.IsEmpty || !opened.Window.Contains(hit)) return false;
            await move(hit, ct);
            return await snapshots.TryListingControlAsync(opened, hit, next =>
                next.Fields is not null && next.Draft is { } d && d.Bag == ui.Draft.Bag && d.Slot == ui.Draft.Slot &&
                d.Commodity == ui.Draft.Commodity && (button == InputMouseButton.Right || next.Offer?.EntryId == ui.Offer?.EntryId) &&
                control(next) == hit,
                cancel => DmaMerchantSale.ClickAsync(input, button, cancel), ct) is not null;
        }

        async Task<string> PrepareAndPostAsync(BagItem item, BagFilterSettings filter,
            Func<CancellationToken, Task> submit, CancellationToken ct)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            ScanListingUi ui;
            while (true)
            {
                await Task.Delay(120, ct);
                ui = await ReadAsync(ct);
                if (ui.Draft is null && clock.ElapsedMilliseconds > 1800) return "物品不可登记";
                if (ui.Matches(item) && ui.Fields is not null && ui.Offer?.EntryId == item.EntryId) break;
                if (clock.ElapsedMilliseconds > 9000) return "未取得该商品的搜索结果";
            }
            if (ui.PriceFor(item) is null)
                return "请确认列表从第一行按单价升序显示，至少三条且减价后不少于 1 铜";
            var commodity = ui.Draft!.Commodity;
            if (!ui.Fields.TwoHours)
            {
                if (!await ClickAsync(ui, x => x.Fields!.Duration, ct)) return "时限菜单不可用";
                await Task.Delay(240, ct);
                ui = await ReadAsync(ct);
                if (!ui.Matches(item) || ui.Offer?.EntryId != item.EntryId || !await ClickAsync(ui, x => x.Fields!.FirstOption, ct))
                    return "未找到 2 小时选项";
                await Task.Delay(240, ct);
                ui = await ReadAsync(ct);
            }
            var retry = "";
            while (true)
            {
                if (retry.Length != 0)
                {
                    logger?.Info("auction.scan.list_retry", new Dictionary<string, object?>
                        { ["item"] = item.Name, ["reason"] = retry });
                    progress.Report($"{item.Name} · {retry}，保留草稿重新核价");
                    await Task.Delay(250, ct);
                    ui = await ReadAsync(ct);
                }
                if (!ui.Matches(item) || ui.Draft!.Commodity != commodity ||
                    ui.Offer is { } offer && offer.EntryId != item.EntryId) return "登记商品变化";
                if (ui.Fields is not { TwoHours: true }) return "未确认 2 小时";
                if (ui.Offer is null) { retry = "等待报价刷新"; continue; }
                if (ui.PriceFor(item) is not long price) return "有效报价不足三条或单价顺序异常";
                progress.Report($"{item.Name} · 2 小时 · 第三行单价 {price + 1} 铜，登记单价 {price} 铜");
                try
                {
                    if (!await FillPriceAsync(ui, price))
                    {
                        retry = "价格输入中断";
                        continue;
                    }
                }
                catch (Exception error) when (error is IOException or TimeoutException)
                {
                    retry = $"价格输入中断，{error.Message}";
                    continue;
                }
                await Task.Delay(250, ct);
                ui = await ReadAsync(ct);
                if (!ui.CanPost(item, price) || ui.Draft!.Commodity != commodity)
                {
                    retry = ui.PriceFor(item) != price ? "报价变化" : "总价或时限待确认";
                    continue;
                }
                if (!opened.Window.Contains(ui.Draft.Post)) return "创建拍卖按钮位置异常";
                await move(ui.Draft.Post, ct);
                if (await snapshots.TryPostScanListingAsync(opened, filter, item, ui, price, submit, ct) is not null)
                    return "";
                // A null result means the provider rejected the input before dispatch.
                ui = await ReadAsync(ct);
                if (ui.Offer is not null && (!Editable(ui) || ui.PriceFor(item) == price))
                    return "提交前物品、时限或控件变化";
                retry = "提交前报价变化";
            }

            bool Editable(ScanListingUi snapshot) => snapshot.Matches(item) && snapshot.Draft!.Commodity == commodity &&
                snapshot.Offer?.EntryId == item.EntryId && snapshot.Fields is { TwoHours: true };

            async Task<bool> FillPriceAsync(ScanListingUi snapshot, long price)
            {
                var quantity = commodity ? item.Quantity : 1;
                long? current = quantity > 0 && snapshot.Draft!.TotalPrice is long total && total % quantity == 0
                    ? total / quantity : null;
                return (current / 10000 == price / 10000 || await EnterAsync(x => x.Fields!.Gold, price / 10000)) &&
                    (current / 100 % 100 == price / 100 % 100 || await EnterAsync(x => x.Fields!.Silver, price / 100 % 100)) &&
                    (current % 100 == price % 100 || await EnterAsync(x => x.Fields!.Copper, price % 100));
            }

            async Task<bool> EnterAsync(Func<ScanListingUi, Rectangle> field, long amount)
            {
                var before = await ReadAsync(ct);
                if (!Editable(before) ||
                    !await ClickAsync(before, field, ct)) return false;
                foreach (var key in amount.ToString(CultureInfo.InvariantCulture).Select(c => $"D{c}").Prepend("Ctrl+A"))
                {
                    if (await snapshots.TryListingControlAsync(opened, field(before), x =>
                        Editable(x) && field(x) == field(before),
                        async cancel =>
                        {
                            try { await PressAsync(key, cancel); }
                            catch (InvalidOperationException error) { throw new IOException(error.Message, error); }
                        }, ct) is null) return false;
                }
                return true;
            }
        }
    }
}
#endif
