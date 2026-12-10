using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaAuctionListing(WowSkillSnapshotProvider snapshots, IKeyboardInput input, IAppLogger? logger = null,
    PointMouseMovementMode movementMode = PointMouseMovementMode.Standard)
{
    internal async Task<AuctionListingResult> ListAsync(HuntWorld arrived, CleanupNpcBinding auctioneer, BagFilterSettings filter,
        CancellationToken token, Func<CancellationToken, Task<bool>>? keepTrading = null, Action<AuctionSellUi>? onOpened = null)
    {
        var opened = await OpenAsync(arrived, auctioneer, token).ConfigureAwait(false);
        onOpened?.Invoke(opened);
        logger?.Info("maintenance.auction.opened", new Dictionary<string, object?> { ["entryId"] = auctioneer.EntryId });
        var result = await ListFromWindowAsync(opened, filter, keepTrading, token).ConfigureAwait(false);
        if (result.Failure is not null || result.Pending is not null || result.Listed != result.Candidates) return result;
        var closed = await TryCloseAsync(opened, token).ConfigureAwait(false);
        if (closed) logger?.Info("maintenance.auction.closed");
        else logger?.Warn("maintenance.auction.close_unconfirmed");
        return result with { WindowClosed = closed };
    }

    private async Task<AuctionListingResult> ListFromWindowAsync(AuctionSellUi opened, BagFilterSettings filter,
        Func<CancellationToken, Task<bool>>? keepTrading, CancellationToken token)
    {
        BagInventory inventory;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            inventory = await snapshots.ReadAuctionInventoryAsync(opened.Session, deadline.Token).ConfigureAwait(false) ??
                throw new InvalidOperationException("拍卖行操作期间角色会话已变化。");
        }
        return await RunQueueAsync(inventory, filter, async (item, cancellation) =>
            keepTrading is not null && !await keepTrading(cancellation).ConfigureAwait(false)
                ? new(null, false, "角色状态变化，已在下一笔上架前暂停。")
                : await ListOneAsync(opened, filter, item, cancellation).ConfigureAwait(false), token)
            .ConfigureAwait(false);
    }

    internal static async Task<AuctionListingResult> RunQueueAsync(BagInventory inventory, BagFilterSettings filter,
        Func<BagItem, CancellationToken, Task<AuctionItemResult>> list, CancellationToken token)
    {
        var candidates = inventory.Items.Where(filter.CanAuctionAtLowestPrice).ToArray();
        var listed = 0;
        long quantity = 0;
        foreach (var item in candidates)
        {
            BagItem? remaining = item;
            while (remaining is not null)
            {
                token.ThrowIfCancellationRequested();
                var outcome = await list(remaining, token).ConfigureAwait(false);
                if (outcome.Confirmation is not { } confirmation)
                    return new(candidates.Length, listed, quantity, outcome.Submitted ? remaining : null, outcome.Failure);
                quantity += confirmation.Quantity;
                remaining = confirmation.Remaining;
            }
            listed++;
        }
        return new(candidates.Length, listed, quantity);
    }

    internal async Task<AuctionSellUi> OpenAsync(HuntWorld arrived, CleanupNpcBinding auctioneer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            if (await snapshots.TryOpenAuctionAsync(arrived, auctioneer, PressAsync, deadline.Token).ConfigureAwait(false) is { } sent &&
                await snapshots.ConfirmAuctionWindowAsync(arrived.Session, sent, open: true, deadline.Token).ConfigureAwait(false) is
                    { Blocked: false } opened && !opened.Window.IsEmpty)
                return opened;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { }
        throw new InvalidOperationException("到达并对准拍卖师后，未能用 F 打开已绑定拍卖师的窗口。");
    }

    internal async Task<bool> TryCloseAsync(AuctionSellUi opened, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            var current = await snapshots.ReadAuctionAsync(opened.Session, deadline.Token).ConfigureAwait(false);
            if (current is { Window.IsEmpty: true }) return true;
            if (current is not { Draft: null } || !WowSkillSnapshotProvider.SameAuction(opened, current) || current.CloseButton.IsEmpty)
                return false;

            var button = current.CloseButton;
            await MoveAsync(opened, button, deadline.Token).ConfigureAwait(false);
            var clicked = await snapshots.TryAuctionControlAsync(opened, button, ui => ui.Draft is null && ui.CloseButton == button,
                cancellation => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, cancellation), deadline.Token).ConfigureAwait(false);
            return clicked is { } sent &&
                await snapshots.ConfirmAuctionWindowAsync(opened.Session, sent, open: false, deadline.Token).ConfigureAwait(false) is
                    { Window.IsEmpty: true };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { return false; }
        catch (Exception error) when (!token.IsCancellationRequested && error is (InvalidOperationException or IOException or TimeoutException))
        {
            logger?.Error("maintenance.auction.close_failed", error);
            return false;
        }
    }

    private async Task PressAsync(string key, CancellationToken token)
    {
        var pressed = await input.PressKeyAsync(key, TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        if (!pressed.Success) throw new InvalidOperationException(pressed.Error ?? "拍卖行按键发送失败。");
    }

    internal async Task<(MerchantBagSlot Slot, AuctionDraft Draft)> StageAsync(AuctionSellUi opened,
        BagFilterSettings filter, BagItem item, CancellationToken token)
    {
        var ui = await EnsureSellingAsync(opened, token).ConfigureAwait(false);
        var slot = ui.Slots.SingleOrDefault(slot => (slot.Bag, slot.Slot, slot.Quantity) == (item.Bag, item.Slot, item.Quantity)) ??
            throw new InvalidOperationException("未找到与待上架物品一致的可见背包格。");
        await MoveAsync(opened, slot.Bounds, token).ConfigureAwait(false);
        if (await snapshots.TryAuctionItemAsync(opened, filter, item, slot, draft: null,
            cancellation => DmaMerchantSale.ClickAsync(input, InputMouseButton.Right, cancellation), token).ConfigureAwait(false) is not { } staged)
            throw new InvalidOperationException("背包物品或拍卖行状态已变化，未登记物品。");
        var prepared = await snapshots.WaitForAuctionAsync(opened, staged,
            current => current.Draft?.QuantityFor(item) > 0, token).ConfigureAwait(false);
        if (prepared?.Draft is not { } draft)
            throw new InvalidOperationException("未能确认拍卖行已登记物品和最低价。");
        return (slot, draft);
    }

    private async Task<AuctionItemResult> ListOneAsync(AuctionSellUi opened, BagFilterSettings filter, BagItem item,
        CancellationToken token)
    {
        var submitted = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(16));
        try
        {
            var (slot, draft) = await StageAsync(opened, filter, item, deadline.Token).ConfigureAwait(false);
            var quantity = draft.QuantityFor(item);
            await MoveAsync(opened, draft.Post, deadline.Token).ConfigureAwait(false);
            var sent = await snapshots.TryAuctionItemAsync(opened, filter, item, slot, draft, async cancellation =>
            {
                submitted = true;
                await DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, cancellation).ConfigureAwait(false);
            }, deadline.Token).ConfigureAwait(false);
            if (sent is not { } stamp)
                return new(null, false, "创建拍卖前物品、价格或窗口已变化。");

            logger?.Info("maintenance.auction.submitted", ItemFields());
            if (await snapshots.ConfirmAuctionPostedAsync(opened, item, quantity, stamp, deadline.Token).ConfigureAwait(false) is { } confirmed)
            {
                logger?.Info("maintenance.auction.listed", ItemFields());
                return new(confirmed, true, null);
            }

            Dictionary<string, object?> ItemFields() => new()
            {
                ["item"] = item.Name, ["entryId"] = item.EntryId, ["bag"] = item.Bag, ["slot"] = item.Slot,
                ["quantity"] = quantity, ["unitCopper"] = draft.TotalPrice / quantity, ["totalCopper"] = draft.TotalPrice
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            if (!submitted) return new(null, false, "未能确认拍卖行已登记物品和最低价。");
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is (InvalidOperationException or IOException or TimeoutException))
        {
            if (!submitted) return new(null, false, error.Message);
        }
        logger?.Warn("maintenance.auction.unconfirmed", new Dictionary<string, object?>
            { ["item"] = item.Name, ["entryId"] = item.EntryId, ["slot"] = item.Slot, ["bag"] = item.Bag });
        return new(null, true, "创建拍卖已发送，但上架结果未确认。");
    }

    private async Task<AuctionSellUi> EnsureSellingAsync(AuctionSellUi opened, CancellationToken token)
    {
        var ui = await ReadOpenAsync(opened, token).ConfigureAwait(false);
        if (!ui.Selling)
        {
            var tab = ui.SellTab;
            if (tab.IsEmpty) throw new InvalidOperationException("未找到拍卖行出售标签。");
            await MoveAsync(opened, tab, token).ConfigureAwait(false);
            if (await snapshots.TryAuctionControlAsync(opened, tab, current => !current.Selling && current.SellTab == tab,
                cancellation => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, cancellation), token).ConfigureAwait(false) is not { } sent ||
                await snapshots.WaitForAuctionAsync(opened, sent, current => current.Selling, token).ConfigureAwait(false) is not { } selling)
                throw new InvalidOperationException("未确认拍卖行已切换到出售标签。");
            ui = selling;
        }
        if (ui.Draft is not null) throw new InvalidOperationException("拍卖行已有待提交物品。");
        if (ui.Slots.Length != 0) return ui;
        if (await snapshots.TryAuctionControlAsync(opened, Rectangle.Empty,
                current => current.Selling && current.Draft is null && current.Slots.Length == 0,
                cancellation => PressAsync("Shift+B", cancellation), token).ConfigureAwait(false) is not { } bags ||
            await snapshots.WaitForAuctionAsync(opened, bags, current => current.Slots.Length != 0, token).ConfigureAwait(false) is not { } ready)
            throw new InvalidOperationException("拍卖行操作未能打开背包。");
        return ready;
    }

    private async Task<AuctionSellUi> ReadOpenAsync(AuctionSellUi opened, CancellationToken token) =>
        await snapshots.ReadAuctionAsync(opened.Session, token).ConfigureAwait(false) is { } ui &&
        WowSkillSnapshotProvider.SameAuction(opened, ui) ? ui : throw new InvalidOperationException("拍卖行窗口已变化或有弹窗。");

    private Task MoveAsync(AuctionSellUi opened, Rectangle bounds, CancellationToken token) =>
        new FeedbackMouseMover(input, async cancellation => (await ReadOpenAsync(opened, cancellation).ConfigureAwait(false)).Cursor,
            movementMode: movementMode).MoveAsync(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2),
            token, arrivalTolerance: 3, targetSize: bounds.Size);
}

internal sealed record AuctionItemResult(AuctionPostConfirmation? Confirmation, bool Submitted, string? Failure);
