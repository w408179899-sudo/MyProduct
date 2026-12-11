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
    private const int AuctionOpenRetries = 5;
    private static readonly TimeSpan AuctionOpenInputTimeout = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan AuctionOpenConfirmationTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AutomaticPostConfirmationWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ManualPostConfirmationWindow = TimeSpan.FromSeconds(30);

    internal async Task<AuctionListingResult> ListAsync(HuntWorld arrived, CleanupNpcBinding auctioneer, BagFilterSettings filter,
        CancellationToken token, Func<CancellationToken, Task<bool>>? keepTrading = null, Action<AuctionWindowUi>? onOpened = null)
    {
        var opened = await OpenAsync(arrived, auctioneer, token).ConfigureAwait(false);
        onOpened?.Invoke(opened);
        logger?.Info("maintenance.auction.opened", new Dictionary<string, object?> { ["entryId"] = auctioneer.EntryId });
        var result = await ListFromWindowAsync(opened, filter, keepTrading, token).ConfigureAwait(false);
        if (result.Failure is not null || result.Pending is not null || result.Listed != result.Candidates) return result;
        var closed = await TryCloseAsync(opened, token).ConfigureAwait(false);
        if (closed) logger?.Info("maintenance.auction.closed");
        return result with { WindowClosed = closed };
    }

    private async Task<AuctionListingResult> ListFromWindowAsync(AuctionWindowUi opened, BagFilterSettings filter,
        Func<CancellationToken, Task<bool>>? keepTrading, CancellationToken token)
    {
        if (snapshots.PendingAuctionItem(opened.Session) is { } pending &&
            await snapshots.ConfirmPendingAuctionAsync(opened.Session, token, wait: false).ConfigureAwait(false) is null)
            return new(0, 0, 0, pending, "上一笔拍卖仍在等待确认。");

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
                : await ListOneAsync(opened, filter, item, keepTrading is not null, cancellation).ConfigureAwait(false), token)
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

    internal async Task<AuctionWindowUi> OpenAsync(HuntWorld arrived, CleanupNpcBinding auctioneer, CancellationToken token)
    {
        for (var retry = 0; retry <= AuctionOpenRetries; retry++)
        {
            (WowSnapshotStamp? Sent, AuctionWindowUi? Opened) attempt;
            using (var inputDeadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                inputDeadline.CancelAfter(AuctionOpenInputTimeout);
                try
                {
                    attempt = await snapshots.TryOpenAuctionAsync(arrived, auctioneer, PressAsync, inputDeadline.Token,
                        stepForward: retry > 0).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && inputDeadline.IsCancellationRequested)
                {
                    break;
                }
            }
            if (attempt.Opened is { } alreadyOpen) return alreadyOpen;
            if (attempt.Sent is not { } sent) break;

            using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(token);
            confirmation.CancelAfter(AuctionOpenConfirmationTimeout);
            try
            {
                if (await snapshots.ConfirmAuctionWindowAsync(arrived.Session, sent, open: true, confirmation.Token)
                    .ConfigureAwait(false) is { Blocked: false, Window.IsEmpty: false } opened)
                    return opened;
                break;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && confirmation.IsCancellationRequested) { }
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("到达并对准拍卖师后，未能用 F 打开已绑定拍卖师的窗口。");
    }

    internal async Task<bool> TryCloseAsync(AuctionWindowUi opened, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            var current = await snapshots.ReadAuctionCloseAsync(opened.Session, deadline.Token).ConfigureAwait(false);
            if (current is { View.Window.IsEmpty: true }) return true;
            if (current is null || !WowSkillSnapshotProvider.SameAuction(opened, current.View))
                return CloseUnconfirmed("window_changed_or_blocked");
            if (current.HasDraft) return CloseUnconfirmed("draft_present");
            if (current.Button.IsEmpty) return CloseUnconfirmed("close_button_unavailable");

            var button = current.Button;
            await MoveAsync(opened, button, deadline.Token).ConfigureAwait(false);
            var clicked = await snapshots.TryCloseAuctionWindowAsync(opened, button,
                cancellation => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, cancellation), deadline.Token).ConfigureAwait(false);
            if (clicked is not { } sent) return CloseUnconfirmed("click_rejected");
            return await snapshots.ConfirmAuctionWindowAsync(opened.Session, sent, open: false, deadline.Token).ConfigureAwait(false) is
                { Window.IsEmpty: true } || CloseUnconfirmed("close_not_observed");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return CloseUnconfirmed("timeout");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { return false; }
        catch (Exception error) when (!token.IsCancellationRequested && error is (InvalidOperationException or IOException or TimeoutException))
        {
            logger?.Error("maintenance.auction.close_failed", error);
            return false;
        }

        bool CloseUnconfirmed(string reason)
        {
            logger?.Warn("maintenance.auction.close_unconfirmed", new Dictionary<string, object?> { ["reason"] = reason });
            return false;
        }
    }

    private async Task PressAsync(string key, CancellationToken token)
    {
        var pressed = await input.PressKeyAsync(key, TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        if (!pressed.Success) throw new InvalidOperationException(pressed.Error ?? "拍卖行按键发送失败。");
    }

    private async Task<AuctionDraft> StageAsync(AuctionWindowUi opened,
        BagFilterSettings filter, BagItem item, CancellationToken token)
    {
        await EnsureSellingAsync(opened, token).ConfigureAwait(false);
        var ui = await EnsureAuctionBagsAsync(opened, new(item.Bag, item.Slot), token).ConfigureAwait(false);
        if (ui.Slot is not { } slot || (slot.Bag, slot.Slot, slot.Quantity) != (item.Bag, item.Slot, item.Quantity))
            throw new InvalidOperationException("未找到与待上架物品一致的可见背包格。");
        await MoveAsync(opened, slot.Bounds, token).ConfigureAwait(false);
        if (await snapshots.TryStageAuctionItemAsync(opened, filter, item, slot,
            cancellation => DmaMerchantSale.ClickAsync(input, InputMouseButton.Right, cancellation), token).ConfigureAwait(false) is not { } staged)
            throw new InvalidOperationException("背包物品或拍卖行状态已变化，未登记物品。");
        return await snapshots.ConfirmAuctionDraftAsync(opened, staged, item, token).ConfigureAwait(false) ??
            throw new InvalidOperationException("未能确认拍卖行已登记物品和最低价。");
    }

    private async Task<AuctionItemResult> ListOneAsync(AuctionWindowUi opened, BagFilterSettings filter, BagItem item,
        bool automatic, CancellationToken token)
    {
        var submitted = false;
        var stage = "registration";
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(16));
            try
            {
                var draft = await StageAsync(opened, filter, item, deadline.Token).ConfigureAwait(false);
                stage = "submit";
                await MoveAsync(opened, draft.Post, deadline.Token).ConfigureAwait(false);
                if (await snapshots.TryPostAuctionItemAsync(opened, filter, item, draft, async cancellation =>
                {
                    submitted = true;
                    await DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, cancellation).ConfigureAwait(false);
                }, deadline.Token).ConfigureAwait(false) is null)
                    return BeforeSubmitFailure("创建拍卖前物品、价格或窗口已变化。");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                if (!submitted) return BeforeSubmitFailure(stage == "registration"
                    ? "未能在限时内确认拍卖行登记及价格。"
                    : "未能在限时内核对创建拍卖所需的物品、价格及按钮。");
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is (InvalidOperationException or IOException or TimeoutException))
            {
                if (!submitted) return BeforeSubmitFailure(error.Message);
            }
        }

        using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(token);
        confirmation.CancelAfter(automatic ? AutomaticPostConfirmationWindow : ManualPostConfirmationWindow);
        try
        {
            if (await snapshots.ConfirmPendingAuctionAsync(opened.Session, confirmation.Token, wait: true).ConfigureAwait(false) is { } confirmed)
            {
                logger?.Info("maintenance.auction.listed", new Dictionary<string, object?>
                    { ["itemId"] = item.Id, ["item"] = item.Name, ["entryId"] = item.EntryId, ["quantity"] = confirmed.Quantity });
                return new(confirmed, true, null);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && confirmation.IsCancellationRequested) { }
        logger?.Warn("maintenance.auction.unconfirmed", new Dictionary<string, object?>
            { ["itemId"] = item.Id, ["item"] = item.Name, ["entryId"] = item.EntryId, ["slot"] = item.Slot, ["bag"] = item.Bag });
        return new(null, true, "创建拍卖已发送，但上架结果未确认。");

        AuctionItemResult BeforeSubmitFailure(string reason)
        {
            logger?.Warn("maintenance.auction.item_failed", new Dictionary<string, object?>
            {
                ["item"] = item.Name, ["entryId"] = item.EntryId, ["bag"] = item.Bag, ["slot"] = item.Slot,
                ["stage"] = stage, ["reason"] = reason
            });
            return new(null, false, reason);
        }
    }

    private async Task EnsureSellingAsync(AuctionWindowUi opened, CancellationToken token)
    {
        var ui = await snapshots.ReadAuctionSellTabAsync(opened.Session, token).ConfigureAwait(false);
        if (ui is null || !WowSkillSnapshotProvider.SameAuction(opened, ui.View))
            throw new InvalidOperationException("拍卖行窗口已变化或有弹窗。");
        if (ui.Selling) return;
        var tab = ui.Tab;
        if (tab.IsEmpty) throw new InvalidOperationException("未找到拍卖行出售标签。");
        await MoveAsync(opened, tab, token).ConfigureAwait(false);
        if (await snapshots.TrySelectAuctionSellTabAsync(opened, tab,
            cancellation => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, cancellation), token).ConfigureAwait(false) is not { } sent ||
            !await snapshots.ConfirmAuctionSellingAsync(opened, sent, token).ConfigureAwait(false))
            throw new InvalidOperationException("未确认拍卖行已切换到出售标签。");
    }

    private async Task<AuctionBagUi> EnsureAuctionBagsAsync(AuctionWindowUi opened, AuctionBagLocation location, CancellationToken token)
    {
        var ui = await snapshots.ReadAuctionBagAsync(opened.Session, location, token).ConfigureAwait(false);
        if (ui is null || !WowSkillSnapshotProvider.SameAuction(opened, ui.View) || !ui.Selling)
            throw new InvalidOperationException("拍卖行出售页已变化或有弹窗。");
        if (ui.HasDraft) throw new InvalidOperationException("拍卖行已有待提交物品。");
        if (ui.BagsOpen) return ui;
        if (await snapshots.TryOpenAuctionBagsAsync(opened, location,
                cancellation => PressAsync("Shift+B", cancellation), token).ConfigureAwait(false) is not { } bags ||
            await snapshots.ConfirmAuctionBagsAsync(opened, bags, location, token).ConfigureAwait(false) is not { } ready)
            throw new InvalidOperationException("拍卖行操作未能打开背包。");
        return ready;
    }

    private async Task<AuctionWindowUi> ReadOpenAsync(AuctionWindowUi opened, CancellationToken token) =>
        await snapshots.ReadAuctionWindowAsync(opened.Session, token).ConfigureAwait(false) is { } ui &&
        WowSkillSnapshotProvider.SameAuction(opened, ui) ? ui : throw new InvalidOperationException("拍卖行窗口已变化或有弹窗。");

    private Task MoveAsync(AuctionWindowUi opened, Rectangle bounds, CancellationToken token) =>
        new FeedbackMouseMover(input, async cancellation => (await ReadOpenAsync(opened, cancellation).ConfigureAwait(false)).Cursor,
            movementMode: movementMode).MoveAsync(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2),
            token, arrivalTolerance: 3, targetSize: bounds.Size);
}

internal sealed record AuctionItemResult(AuctionPostConfirmation? Confirmation, bool Submitted, string? Failure);
