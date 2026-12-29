using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaAuctionListing(WowSkillSnapshotProvider snapshots, IKeyboardInput input, IAppLogger? logger = null,
    PointMouseMovementMode movementMode = PointMouseMovementMode.Standard, DmaHuntSession? game = null)
{
    private const int AuctionOpenRetries = 5;
    private const int RegistrationRetries = 2;
    private sealed class RegistrationRejected(string message) : InvalidOperationException(message);
    internal sealed class OpenConfirmationTimeout() : InvalidOperationException("等待拍卖行开窗确认超时。");
    private sealed class OpenInputTimeout() : TimeoutException("拍卖师交互前未能在限时内完成核验。");
    private static readonly TimeSpan AuctionOpenInputTimeout = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan AuctionOpenConfirmationTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AutomaticPostConfirmationWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ManualPostConfirmationWindow = TimeSpan.FromSeconds(30);

    internal async Task<AuctionListingResult> ListAsync(HuntWorld arrived, CleanupNpcBinding auctioneer, BagFilterSettings filter,
        CancellationToken token, Func<CancellationToken, Task<bool>>? keepTrading = null, Action<AuctionWindowUi>? onOpened = null)
    {
        if (snapshots.PendingAuctionItem(arrived.Session) is { } pending &&
            await snapshots.ConfirmPendingAuctionAsync(arrived.Session, token, wait: false).ConfigureAwait(false) is null)
            return new(0, 0, 0, pending, "上一笔拍卖仍在等待确认。");

        var reloaded = false;
        var completed = new HashSet<Guid>();
        var skipped = new HashSet<Guid>();
        long quantity = 0;
        while (true)
        {
            AuctionWindowUi opened;
            try { opened = await OpenAsync(arrived, auctioneer, token).ConfigureAwait(false); }
            catch (OpenInputTimeout) when (!reloaded && game is not null)
            {
                if (!await RecoverAsync(opening: true).ConfigureAwait(false)) throw;
                continue;
            }
            onOpened?.Invoke(opened);
            logger?.Info("maintenance.auction.opened", new Dictionary<string, object?>
                { ["entryId"] = auctioneer.EntryId, ["afterReload"] = reloaded });

            var needsReload = false;
            var result = await RunBatchAsync(review: false).ConfigureAwait(false);
            if (result.Failure is null && result.Pending is null && result.Listed == result.Candidates)
                result = await RunBatchAsync(review: true).ConfigureAwait(false);
            if (needsReload && result.Pending is null && await RecoverAsync(opening: false).ConfigureAwait(false)) continue;
            if (result.Failure is not null || result.Pending is not null || result.Listed != result.Candidates) return result;
            var closed = await TryCloseAsync(opened, token).ConfigureAwait(false);
            if (closed) logger?.Info("maintenance.auction.closed");
            return result with { WindowClosed = closed };

            // One final scan catches items whose names became available while listing.
            // A confirmed instance can never re-enter the queue, even across a reload.
            async Task<AuctionListingResult> RunBatchAsync(bool review)
            {
                var inventory = await InventoryAsync().ConfigureAwait(false);
                filter = snapshots.CurrentRules(filter);
                var before = completed.Count;
                var registered = snapshots.RegisteredItem(arrived.Session);
                var remaining = RegistrationOrder(inventory.Items.Where(item =>
                    !completed.Contains(item.Id) && !skipped.Contains(item.Id)), filter, registered);
                if (review) logger?.Info("maintenance.auction.review", new Dictionary<string, object?>
                    { ["listed"] = before, ["remaining"] = remaining.Length });
                var batch = await RunQueueAsync(new(remaining), filter, ListItemAsync, token, snapshots.ReadBagRules).ConfigureAwait(false);
                quantity += batch.Quantity;
                return batch with { Listed = completed.Count, Candidates = before + batch.Candidates, Quantity = quantity };
            }

            async Task<AuctionItemResult> ListItemAsync(BagItem item, CancellationToken cancellation)
            {
                for (var attempt = 0; ; attempt++)
                {
                    if (keepTrading is not null && !await keepTrading(cancellation).ConfigureAwait(false))
                        return new(null, false, "角色状态变化，已在下一笔上架前暂停。");
                    var outcome = await ListOneAsync(opened, filter, item, keepTrading is not null, cancellation).ConfigureAwait(false);
                    if (outcome.Skipped) skipped.Add(item.Id);
                    if (outcome.Confirmation is { Remaining: null }) completed.Add(item.Id);
                    if (!outcome.RetryRegistration || outcome.Submitted || snapshots.HasPendingTrade()) return outcome;

                    var stock = await InventoryAsync().ConfigureAwait(false);
                    var current = stock.Items.SingleOrDefault(candidate => candidate.Id == item.Id);
                    if (current is null || current.EntryId != item.EntryId || current.Quantity != item.Quantity ||
                        !snapshots.CurrentRules(filter).CanAuctionAtLowestPrice(current))
                        return new(null, false, "待登记物品已移除、数量或拍卖条件已变化。");
                    if (attempt >= RegistrationRetries)
                    {
                        needsReload = !reloaded;
                        return outcome;
                    }
                    item = current;
                    logger?.Info("maintenance.auction.registration_retry", new Dictionary<string, object?>
                    {
                        ["attempt"] = attempt + 1, ["itemId"] = item.Id, ["item"] = item.Name,
                        ["bag"] = item.Bag, ["slot"] = item.Slot, ["reason"] = outcome.Failure, ["afterReload"] = reloaded
                    });
                    await Task.Delay(InputTiming.AuctionRetry(), cancellation).ConfigureAwait(false);
                }
            }
        }

        async Task<BagInventory> InventoryAsync() =>
            await snapshots.ReadListingInventoryAsync(arrived.Session, token, snapshots.CurrentRules(filter).AllAuction).ConfigureAwait(false) ??
                throw new InvalidOperationException("拍卖行操作期间角色会话已变化。");

        async Task<bool> RecoverAsync(bool opening)
        {
            if (game is null || reloaded || snapshots.HasPendingTrade() ||
                keepTrading is not null && !await keepTrading(token).ConfigureAwait(false)) return false;
            reloaded = true;
            logger?.Info("maintenance.auction.recovery", new Dictionary<string, object?>
                { ["stage"] = opening ? "open" : "registration", ["listed"] = completed.Count, ["quantity"] = quantity });
            var restored = await game.ReloadAuctionAsync(arrived, auctioneer, opening, token).ConfigureAwait(false);
            if (restored is null || keepTrading is not null && !await keepTrading(token).ConfigureAwait(false)) return false;
            arrived = restored;
            return true;
        }
    }

    internal static BagItem[] RegistrationOrder(IEnumerable<BagItem> items, BagFilterSettings filter, BagItem? registered)
    {
        var queue = items.Where(filter.CanAuctionAtLowestPrice).ToArray();
        var draft = registered is null ? -1 : Array.FindIndex(queue, i => i.Id == registered.Id);
        if (draft >= 0) (queue[0], queue[draft]) = (queue[draft], queue[0]);
        TradeOrder.Shuffle(queue.AsSpan(draft >= 0 ? 1 : 0));
        return queue;
    }

    internal static async Task<AuctionListingResult> RunQueueAsync(BagInventory inventory, BagFilterSettings filter,
        Func<BagItem, CancellationToken, Task<AuctionItemResult>> list, CancellationToken token,
        Func<BagFilterSettings, BagFilterSettings>? readRules = null)
    {
        var candidates = inventory.Items.Where(filter.CanAuctionAtLowestPrice).ToArray();
        var listed = 0;
        var eligible = candidates.Length;
        long quantity = 0;
        foreach (var item in candidates)
        {
            BagItem? remaining = item;
            while (remaining is not null)
            {
                token.ThrowIfCancellationRequested();
                if (readRules is not null && !readRules(filter).CanAuctionAtLowestPrice(remaining))
                {
                    eligible--;
                    break;
                }
                var outcome = await list(remaining, token).ConfigureAwait(false);
                if (outcome.Skipped && !outcome.Submitted)
                {
                    eligible--;
                    break;
                }
                if (outcome.Confirmation is not { } confirmation)
                    return new(eligible, listed, quantity, outcome.Submitted ? remaining : null, outcome.Failure);
                quantity += confirmation.Quantity;
                remaining = confirmation.Remaining;
            }
            if (remaining is null) listed++;
        }
        return new(eligible, listed, quantity);
    }

    internal async Task<AuctionWindowUi> OpenAsync(HuntWorld arrived, CleanupNpcBinding auctioneer, CancellationToken token)
    {
        for (var retry = 0; retry <= AuctionOpenRetries; retry++)
        {
            if (retry > 0 && !await snapshots.PrepareServiceRetryAsync(UiRemedy.Auction, arrived.Session, token)
                .ConfigureAwait(false)) break;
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
                    throw new OpenInputTimeout();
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
            catch (OperationCanceledException) when (!token.IsCancellationRequested && confirmation.IsCancellationRequested)
            {
                if (retry == AuctionOpenRetries) throw new OpenConfirmationTimeout();
            }
        }
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("到达并对准拍卖师后，未能用 F 打开已绑定拍卖师的窗口。");
    }

    internal async Task<bool> TryCloseAsync(AuctionWindowUi opened, CancellationToken token,
        Func<Rectangle, CancellationToken, Task>? scanMove = null)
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
            if (scanMove is null)
                await MoveAsync(opened, button, deadline.Token).ConfigureAwait(false);
            else if (!Rectangle.Inflate(button, -2, -2).Contains(current.View.Cursor.Position))
                await scanMove(button, deadline.Token).ConfigureAwait(false);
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
        var hold = key switch
        {
            "W" => InputTiming.Step(),
            "Shift+B" => InputTiming.Chord(),
            _ => InputTiming.Interaction()
        };
        var pressed = await input.PressKeyAsync(key, hold, token).ConfigureAwait(false);
        if (!pressed.Success) throw new InvalidOperationException(pressed.Error ?? "拍卖行按键发送失败。");
    }

    private async Task<WowSnapshotStamp> StageAsync(AuctionWindowUi opened,
        BagFilterSettings filter, BagItem item, Action onRightClick, CancellationToken token,
        Func<Rectangle, CancellationToken, Task>? scanMove = null)
    {
        var direct = scanMove is not null;
        if (!direct) await EnsureSellingAsync(opened, token).ConfigureAwait(false);
        if (!direct && await snapshots.ResumeDraftAsync(opened, item, token).ConfigureAwait(false) is { } prior)
        {
            logger?.Info("maintenance.auction.draft_resumed", new Dictionary<string, object?>
                { ["itemId"] = item.Id, ["bag"] = item.Bag, ["slot"] = item.Slot });
            onRightClick();
            return prior;
        }
        var ui = await EnsureAuctionBagsAsync(opened, new(item.Bag, item.Slot), token, direct).ConfigureAwait(false);
        if (ui.Slot is not { } slot || (slot.Bag, slot.Slot, slot.Quantity) != (item.Bag, item.Slot, item.Quantity))
            throw new RegistrationRejected("未找到与待上架物品一致的可见背包格。");
        if (scanMove is null)
            await MoveAsync(opened, slot.Bounds, token).ConfigureAwait(false);
        else
            await scanMove(slot.Bounds, token).ConfigureAwait(false);
        return await snapshots.TryStageAuctionItemAsync(opened, filter, item, slot, cancellation =>
        {
            onRightClick();
            return DmaMerchantSale.ClickAsync(input, InputMouseButton.Right, cancellation);
        }, token, direct).ConfigureAwait(false) ?? throw new RegistrationRejected("背包物品或拍卖行状态已变化，未登记物品。");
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
                WowSnapshotStamp staged;
                using (var registration = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
                {
                    registration.CancelAfter(TimeSpan.FromSeconds(6));
                    try
                    {
                        staged = await StageAsync(opened, filter, item, () => stage = "draft", registration.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && registration.IsCancellationRequested)
                    {
                        return BeforeSubmitFailure("未能在限时内完成拍卖登记。", retry: stage == "registration");
                    }
                }
                async Task SubmitAsync(CancellationToken cancellation)
                {
                    submitted = true;
                    await DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, cancellation).ConfigureAwait(false);
                }
                if (filter.DiscountPercent(item) is int percent)
                {
                    stage = "discount";
                    if (!await PostDiscountAsync(opened, filter, item, percent, SubmitAsync, deadline.Token).ConfigureAwait(false))
                    {
                        logger?.Info("maintenance.auction.skipped", new Dictionary<string, object?>
                            { ["itemId"] = item.Id, ["item"] = item.Name, ["reason"] = "not_listable_or_no_quote" });
                        return new(null, false, null, Skipped: true);
                    }
                }
                else
                {
                    var draft = await snapshots.ConfirmAuctionDraftAsync(opened, staged, item, deadline.Token).ConfigureAwait(false) ??
                        throw new InvalidOperationException("未能确认拍卖行已登记物品并启用创建按钮。");
                    stage = "submit";
                    await MoveAsync(opened, draft.Post, deadline.Token).ConfigureAwait(false);
                    if (await snapshots.TryPostAuctionItemAsync(opened, filter, item, draft, SubmitAsync, deadline.Token).ConfigureAwait(false) is null)
                        return BeforeSubmitFailure("创建拍卖前物品、按钮或窗口已变化。");
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                if (!submitted) return BeforeSubmitFailure(stage != "submit"
                    ? "未能在限时内确认拍卖行登记及创建按钮。"
                    : "未能在限时内核对创建拍卖所需的物品及按钮。");
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is (InvalidOperationException or IOException or TimeoutException))
            {
                if (!submitted) return BeforeSubmitFailure(error.Message, retry: error is RegistrationRejected);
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

        AuctionItemResult BeforeSubmitFailure(string reason, bool retry = false)
        {
            logger?.Warn("maintenance.auction.item_failed", new Dictionary<string, object?>
            {
                ["item"] = item.Name, ["entryId"] = item.EntryId, ["bag"] = item.Bag, ["slot"] = item.Slot,
                ["stage"] = stage, ["reason"] = reason
            });
            return new(null, false, reason, retry);
        }
    }

    private async Task EnsureSellingAsync(AuctionWindowUi opened, CancellationToken token)
    {
        var ui = await snapshots.ReadAuctionSellTabAsync(opened.Session, token).ConfigureAwait(false);
        if (ui is null || !WowSkillSnapshotProvider.SameAuction(opened, ui.View))
            throw new InvalidOperationException("拍卖行窗口已变化或有弹窗。");
        if (ui.Selling) return;
        var tab = ui.Tab;
        if (tab.IsEmpty) throw new RegistrationRejected("未找到拍卖行出售标签。");
        await MoveAsync(opened, tab, token).ConfigureAwait(false);
        if (await snapshots.TrySelectAuctionSellTabAsync(opened, tab,
            cancellation => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, cancellation), token).ConfigureAwait(false) is not { } sent ||
            !await snapshots.ConfirmAuctionSellingAsync(opened, sent, token).ConfigureAwait(false))
            throw new RegistrationRejected("未确认拍卖行已切换到出售标签。");
    }

    private async Task<AuctionBagUi> EnsureAuctionBagsAsync(AuctionWindowUi opened, AuctionBagLocation location, CancellationToken token, bool direct)
    {
        var ui = await snapshots.ReadAuctionBagAsync(opened.Session, location, token).ConfigureAwait(false);
        if (ui is null || !WowSkillSnapshotProvider.SameAuction(opened, ui.View))
            throw new InvalidOperationException("拍卖行出售页已变化或有弹窗。");
        if (ui.HasDraft) throw new InvalidOperationException("拍卖行已有待提交物品。");
        if (!direct && !ui.Selling) throw new RegistrationRejected("未保持在拍卖行出售页。");
        if (ui.BagsOpen) return ui;
        if (await snapshots.TryOpenAuctionBagsAsync(opened, location,
                cancellation => PressAsync("Shift+B", cancellation), token, direct).ConfigureAwait(false) is not { } bags ||
            await snapshots.ConfirmAuctionBagsAsync(opened, bags, location, token, direct).ConfigureAwait(false) is not { } ready)
            throw new RegistrationRejected("拍卖行操作未能打开背包。");
        return ready;
    }

    private async Task<AuctionWindowUi> ReadOpenAsync(AuctionWindowUi opened, CancellationToken token) =>
        await snapshots.ReadAuctionWindowAsync(opened.Session, token).ConfigureAwait(false) is { } ui &&
        WowSkillSnapshotProvider.SameAuction(opened, ui) ? ui : throw new InvalidOperationException("拍卖行窗口已变化或有弹窗。");

    private async Task MoveAsync(AuctionWindowUi opened, Rectangle bounds, CancellationToken token)
    {
        var initial = true;
        async Task<CursorSnapshot> ReadCursorAsync(CancellationToken cancellation)
        {
            if (initial || movementMode != PointMouseMovementMode.Natural)
            {
                initial = false;
                return (await ReadOpenAsync(opened, cancellation).ConfigureAwait(false)).Cursor;
            }
            var pointer = await snapshots.ReadPointerInSessionAsync(opened.Session, cancellation).ConfigureAwait(false);
            return pointer?.Session == opened.Session ? pointer.Cursor : throw new InvalidOperationException("拍卖角色会话已变化。");
        }
        var mover = new FeedbackMouseMover(input, ReadCursorAsync, movementMode: movementMode, logger: logger, context: "auction")
            { AuctionWindowFeedback = true };
        var target = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await mover.MoveAsync(target, token, arrivalTolerance: 3, targetSize: bounds.Size).ConfigureAwait(false);
                return;
            }
            catch (MouseMovementTimeoutException ex) when (ex.DeadlineExpired && movementMode == PointMouseMovementMode.Natural &&
                attempt < mover.Motion.Retries && !token.IsCancellationRequested)
            {
                initial = true;
                logger?.Info("maintenance.auction.pointer_retry", new Dictionary<string, object?>
                    { ["targetX"] = target.X, ["targetY"] = target.Y, ["attempt"] = attempt + 2 });
            }
        }
    }
}

internal sealed record AuctionItemResult(AuctionPostConfirmation? Confirmation, bool Submitted, string? Failure,
    bool RetryRegistration = false, bool Skipped = false);
