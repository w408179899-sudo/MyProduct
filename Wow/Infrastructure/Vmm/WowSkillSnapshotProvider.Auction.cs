using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal interface IWowAuctionObservationSource
{
    SkillObservation<AuctionWindowUi> ObserveAuctionWindow(SkillGameSession session);
    SkillObservation<AuctionSellTabUi> ObserveAuctionSellTab(SkillGameSession session);
    SkillObservation<AuctionSellState> ObserveAuctionSellState(SkillGameSession session);
    SkillObservation<ScanListingUi> ObserveScanListing(SkillGameSession session);
    SkillObservation<AuctionDraftUi> ObserveAuctionDraft(SkillGameSession session, bool withPrice);
    SkillObservation<AuctionCloseUi> ObserveAuctionClose(SkillGameSession session);
    SkillObservation<AuctionBagUi> ObserveAuctionBag(SkillGameSession session, AuctionBagLocation location, CancellationToken token);
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<AuctionWindowUi> AuctionWindow = new("maintenance.auction_window",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveAuctionWindow(session));
    private static readonly Channel<AuctionSellTabUi> AuctionSellTab = new("maintenance.auction_sell_tab",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveAuctionSellTab(session));
    private static readonly Channel<AuctionSellState> AuctionSaleState = new("maintenance.auction_sell_state",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveAuctionSellState(session));
    private static readonly Channel<AuctionDraftUi> AuctionDraftPrice = new("maintenance.auction_quote",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveAuctionDraft(session, withPrice: true));
    private static readonly Channel<AuctionDraftUi> AuctionPostState = new("maintenance.auction_draft",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveAuctionDraft(session, withPrice: false));
    private static readonly Channel<AuctionCloseUi> AuctionClose = new("maintenance.auction_close",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveAuctionClose(session));
    private static readonly Channel<ScanListingUi> ScanListing = new("auction.scan_listing",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveScanListing(session));

    internal Task<ScanListingUi?> ReadScanListingAsync(SkillGameSession session, CancellationToken token) =>
        ReadAuctionStepAsync(ScanListing, session, token);

    internal Task<WowSnapshotStamp?> TryListingControlAsync(AuctionWindowUi opened, Rectangle hit,
        Func<ScanListingUi, bool> check, Func<CancellationToken, Task> send, CancellationToken token) =>
        TryAuctionControlAsync(ScanListing, opened, hit, check, () => PublicationBoundary(ScanListing), send, token);

    internal Task<WowSnapshotStamp?> TryPostDiscountAsync(AuctionWindowUi opened, BagFilterSettings filter,
        BagItem item, ScanListingUi expected, int percent, long price, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        if (filter.DiscountPercent(item) != percent || !expected.CanPostDiscount(item, percent, price))
            return Task.FromResult<WowSnapshotStamp?>(null);
        return TryAuctionItemAsync(opened, filter, item, expected.Draft!.Post,
            () => CaptureComplete(ScanListing, token) is { } current
                ? (current.View, current.Draft == expected.Draft && current.CanPostDiscount(item, percent, price))
                : null, () => RegisterAuction(opened, item, expected.Draft),
            ct => DispatchTradeAsync(_pendingAuction!.Trace, dispatch, ct), token);
    }

#if WOW_LOCAL_AUCTION
    internal Task<WowSnapshotStamp?> TryPostScanListingAsync(AuctionWindowUi opened, BagFilterSettings filter,
        BagItem item, ScanListingUi expected, long price, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        if (!expected.CanPost(item, price)) return Task.FromResult<WowSnapshotStamp?>(null);
        return TryAuctionItemAsync(opened, filter, item, expected.Draft!.Post,
            () => CaptureComplete(ScanListing, token) is { } current
                ? (current.View, current.Draft == expected.Draft && current.CanPost(item, price))
                : null, () => RegisterAuction(opened, item, expected.Draft),
            ct => DispatchTradeAsync(_pendingAuction!.Trace, dispatch, ct), token);
    }
#endif
    private static readonly Channel<AuctionBagUi> AuctionBag = new("maintenance.auction_bag",
        (source, session, partition, token) => ((IWowAuctionObservationSource)source)
            .ObserveAuctionBag(session, AuctionBagLocation.FromPartition(partition), token), Partitioned: true);

    internal Task<AuctionWindowUi?> ReadAuctionWindowAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(AuctionWindow, session, token);

    internal Task<AuctionSellTabUi?> ReadAuctionSellTabAsync(SkillGameSession session, CancellationToken token) =>
        ReadAuctionStepAsync(AuctionSellTab, session, token);

    internal Task<AuctionDraftUi?> ReadAuctionQuoteAsync(SkillGameSession session, CancellationToken token) =>
        ReadAuctionStepAsync(AuctionDraftPrice, session, token);

    // For a future explicitly priced order only. The automatic lowest-price path never waits on this channel.
    internal async Task<AuctionDraft?> ConfirmAuctionQuoteAsync(AuctionWindowUi opened, BagItem item,
        uint quantity, long unitCopper, CancellationToken token)
    {
        if (quantity == 0 || quantity > item.Quantity || unitCopper <= 0) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try { return await ConfirmAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return null;
        }

        async Task<AuctionDraft?> ConfirmAsync(CancellationToken cancellation)
        {
            AuctionDraft? previous = null;
            while (true)
            {
                var ui = await ReadAuctionQuoteAsync(opened.Session, cancellation).ConfigureAwait(false);
                if (ui is not { Selling: true, Draft: { } draft } || !SameAuction(opened, ui.View) ||
                    draft.Bag != item.Bag || draft.Slot != item.Slot) return null;
                if (previous == draft && !draft.Post.IsEmpty && draft.TotalPrice is > 0)
                {
                    if (!draft.MatchesPrice(item, quantity, unitCopper)) return null;
                    var bag = await ReadAuctionInventoryAsync(opened.Session, cancellation).ConfigureAwait(false);
                    return bag?.Items.Any(x => x.Id == item.Id && x.EntryId == item.EntryId &&
                        (x.Bag, x.Slot, x.Quantity) == (item.Bag, item.Slot, item.Quantity)) == true ? draft : null;
                }
                previous = draft;
                await Task.Delay(200, cancellation).ConfigureAwait(false);
            }
        }
    }

    internal Task<AuctionCloseUi?> ReadAuctionCloseAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(AuctionClose, session, token);

    internal Task<AuctionBagUi?> ReadAuctionBagAsync(SkillGameSession session, AuctionBagLocation location, CancellationToken token) =>
        ReadAuctionStepAsync(AuctionBag, session, token, location.Partition);

    internal Task<BagInventory?> ReadListingInventoryAsync(SkillGameSession session, CancellationToken token, bool includeQuality = false) =>
        ReadTradePreparationAsync("auction.inventory", async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            try { return await ReadAuctionStepAsync(includeQuality ? QualityListing : AuctionInventory, session, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException("限时内未能确认拍卖背包。");
            }
        }, token);

    private static readonly Channel<BagInventory> QualityListing = new("auction.quality_inventory",
        (source, session, _, token) => ((IWowInventoryObservationSource)source).ObserveBagInventory(session, token),
        Action: new((round, sample) => AssembleInventory(round, sample, sale: false)));

    private static readonly Channel<BagInventory> AuctionInventory = new("auction.inventory",
        (source, session, _, token) => ((IWowInventoryObservationSource)source).ObserveAuctionInventory(session, token),
        Action: new((round, sample) => AssembleInventory(round, sample, sale: false)));

    internal Task<BagInventory?> ReadAuctionInventoryAsync(SkillGameSession session, CancellationToken token) =>
        ReadAuctionStepAsync(AuctionInventory, session, token);

    // An earlier visit can have the same window bounds and bag location. Confirm each
    // registration step within this visit, without invalidating other snapshot consumers.
    private async Task<T?> ReadAuctionStepAsync<T>(Channel<T> channel, SkillGameSession session, CancellationToken token,
        Guid partition = default) where T : class
    {
        WowSnapshotStamp? boundary;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { boundary = _session == session ? PublicationBoundary(channel, partition) : null; }
        finally { _gate.Release(); }
        return (await ReadPublishedAsync(channel, token, partition, after: boundary, expectedSession: session)
            .ConfigureAwait(false))?.Value;
    }

    internal async Task<(WowSnapshotStamp? Sent, AuctionWindowUi? Opened)> TryOpenAuctionAsync(
        HuntWorld expected, CleanupNpcBinding auctioneer, Func<string, CancellationToken, Task> press,
        CancellationToken token, bool stepForward)
    {
        var acceptOpenWindow = stepForward;
        var selected = false;
        while (true)
        {
            var pressed = false;
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var target = CaptureComplete(MerchantInteractionTarget, token);
                var ui = CaptureComplete(AuctionWindow, token);
                if (_session != expected.Session || HasPendingTrade() || ui is { Blocked: true }) return default;
                if (ui is { Window.IsEmpty: false })
                    return acceptOpenWindow || target is { Alive: true } && auctioneer.Position is { } spot &&
                        IsNearAuctioneer(target, spot) && MatchesAuctioneer(target, spot) &&
                        RegisteredItem(expected.Session) is not null ? (null, ui) : default;
                if (target is not null && ui is not null)
                {
                    if (!target.Alive || auctioneer.Position is not { } point || !IsNearAuctioneer(target, point)) return default;
                    if (MatchesAuctioneer(target, point))
                    {
                        if (stepForward)
                        {
                            await press("W", token).ConfigureAwait(false);
                            pressed = true;
                            stepForward = false;
                        }
                        else
                        {
                            var stamp = PublicationBoundary(AuctionWindow);
                            await press(HuntWorld.InteractionKey, token).ConfigureAwait(false);
                            return (stamp, null);
                        }
                    }
                    else if (!selected &&
                        CaptureMerchantFriendlyTarget(expected.Session, token) is { SelectFriendlyKey: { } key } selecting &&
                        IsNearAuctioneer(selecting, point) && !MatchesAuctioneer(selecting, point))
                    {
                        await press(key, token).ConfigureAwait(false);
                        pressed = true;
                        selected = true;
                    }
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(pressed ? InputTiming.AuctionKeyGap() : TimeSpan.FromMilliseconds(80), token).ConfigureAwait(false);
        }

        bool MatchesAuctioneer(MerchantInteraction target, HuntRoutePoint point) =>
            target.Npc is { CanAuction: true, Position: { } location } npc && target.Target != Guid.Empty &&
            npc.EntryId == auctioneer.EntryId && npc.MapId == auctioneer.MapId &&
            PathRecordingBuffer.Distance(location, point) <= 8;

        static bool IsNearAuctioneer(MerchantInteraction target, HuntRoutePoint point) =>
            Math.Abs(target.Position.Z - point.Z) <= 2.5m &&
            PathRecordingBuffer.Distance(target.Position, point) <= CleanupNpcBinding.AuctionApproachReach;
    }

    internal async Task<AuctionWindowUi?> ConfirmAuctionWindowAsync(SkillGameSession session, WowSnapshotStamp sent, bool open,
        CancellationToken token)
    {
        while (true)
        {
            var next = await ReadPublishedAsync(AuctionWindow, token, after: sent, expectedSession: session).ConfigureAwait(false);
            if (next is null || next.Value.Blocked || (!next.Value.Window.IsEmpty) == open) return next?.Value;
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal Task<WowSnapshotStamp?> TrySelectAuctionSellTabAsync(AuctionWindowUi opened, Rectangle tab,
        Func<CancellationToken, Task> dispatch, CancellationToken token) =>
        TryAuctionControlAsync(AuctionSellTab, opened, tab, ui => !ui.Selling && ui.Tab == tab,
            () => PublicationBoundary(AuctionSellTab), dispatch, token);

    internal Task<WowSnapshotStamp?> TryCloseAuctionWindowAsync(AuctionWindowUi opened, Rectangle button,
        Func<CancellationToken, Task> dispatch, CancellationToken token) =>
        TryAuctionControlAsync(AuctionClose, opened, button, ui => !ui.HasDraft && ui.Button == button,
            () => PublicationBoundary(AuctionWindow), dispatch, token);

    internal Task<WowSnapshotStamp?> TryOpenAuctionBagsAsync(AuctionWindowUi opened, AuctionBagLocation location,
        Func<CancellationToken, Task> dispatch, CancellationToken token, bool direct = false) =>
        TryAuctionControlAsync(AuctionBag, opened, Rectangle.Empty, ui => (direct || ui.Selling) && !ui.HasDraft && !ui.BagsOpen,
            () => PublicationBoundary(AuctionBag, location.Partition), dispatch, token, location.Partition);

    private async Task<WowSnapshotStamp?> TryAuctionControlAsync<T>(Channel<T> channel, AuctionWindowUi opened, Rectangle bounds,
        Func<T, bool> allowed, Func<WowSnapshotStamp> confirmationBoundary, Func<CancellationToken, Task> dispatch,
        CancellationToken token, Guid partition = default) where T : class, IAuctionUi
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var ui = Capture(channel, token, requireComplete: true, partition: partition);
                if (_session != opened.Session || HasPendingTrade()) return null;
                if (ui is not null)
                {
                    if (!SameAuction(opened, ui.View) || !allowed(ui) ||
                        !bounds.IsEmpty && !bounds.Contains(ui.View.Cursor.Position)) return null;
                    var stamp = confirmationBoundary();
                    await dispatch(token).ConfigureAwait(false);
                    return stamp;
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal Task<WowSnapshotStamp?> TryStageAuctionItemAsync(AuctionWindowUi opened, BagFilterSettings filter, BagItem item,
        MerchantBagSlot slot, Func<CancellationToken, Task> dispatch, CancellationToken token, bool direct = false)
    {
        var location = new AuctionBagLocation(item.Bag, item.Slot);
        return TryAuctionItemAsync(opened, filter, item, slot.Bounds,
            () => Capture(AuctionBag, token, requireComplete: true, partition: location.Partition) is { } ui
                ? (ui.View, (direct || ui.Selling) && !ui.HasDraft && ui.Slot == slot &&
                    (slot.Bag, slot.Slot, slot.Quantity) == (item.Bag, item.Slot, item.Quantity))
                : null,
            () => PublicationBoundary(AuctionPostState), cancellation =>
            {
                TradeStore?.Save(DraftKey(opened.Session), item);
                return dispatch(cancellation);
            }, token);
    }

    internal static string DraftKey(SkillGameSession session) => $"draft-{session.Player:N}";

    internal BagItem? RegisteredItem(SkillGameSession session) => TradeStore?.Read<BagItem>(DraftKey(session));

    internal async Task<WowSnapshotStamp?> ResumeDraftAsync(AuctionWindowUi opened, BagItem item, CancellationToken token)
    {
        var saved = RegisteredItem(opened.Session);
        if (saved is null || saved.Id != item.Id || saved.EntryId != item.EntryId ||
            (saved.Bag, saved.Slot, saved.Quantity) != (item.Bag, item.Slot, item.Quantity)) return null;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ui = CaptureComplete(AuctionPostState, token);
            return !HasPendingTrade() && ui is { Selling: true, Draft: { } draft } &&
                SameAuction(opened, ui.View) && draft.Bag == item.Bag && draft.Slot == item.Slot
                ? PublicationBoundary(AuctionPostState) : null;
        }
        finally { _gate.Release(); }
    }

    internal Task<WowSnapshotStamp?> TryPostAuctionItemAsync(AuctionWindowUi opened, BagFilterSettings filter, BagItem item,
        AuctionDraft draft, Func<CancellationToken, Task> dispatch, CancellationToken token) =>
        filter.DiscountPercent(item) is not null ? Task.FromResult<WowSnapshotStamp?>(null) :
        TryAuctionItemAsync(opened, filter, item, draft.Post,
            () => CaptureComplete(AuctionPostState, token) is { } ui
                ? (ui.View, ui.Selling && SameAuctionDraft(draft, ui.Draft, item))
                : null,
            () => RegisterAuction(opened, item, draft),
            cancellation => DispatchTradeAsync(_pendingAuction!.Trace, dispatch, cancellation), token);

    private WowSnapshotStamp RegisterAuction(AuctionWindowUi opened, BagItem item, AuctionDraft draft)
    {
        var stamp = PublicationBoundary(TransactionItem, item.Id);
        var quantity = draft.QuantityFor(item);
        var trace = new TradeTrace("maintenance.auction", opened.Session, TransactionItem, stamp, item, quantity: quantity);
        _pendingAuction = new(trace, opened, item, quantity);
        return stamp;
    }

    private async Task<WowSnapshotStamp?> TryAuctionItemAsync(AuctionWindowUi opened, BagFilterSettings filter, BagItem item,
        Rectangle bounds, Func<(AuctionWindowUi View, bool Accepted)?> read, Func<WowSnapshotStamp> confirmationBoundary,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var inventory = CaptureInputPublication(Inventory, token, new(ItemId: item.Id), out var fields)?.Value;
                var observed = read();
                if (_session != opened.Session || HasPendingTrade()) return null;
                if (inventory is not null && observed is { } ui)
                {
                    var current = inventory.Items.SingleOrDefault(candidate => candidate.Id == item.Id);
                    var rules = CurrentRules(filter);
                    var rejected = !SameAuction(opened, ui.View) ? "window_changed_or_blocked" :
                        !ui.Accepted ? "control_changed" :
                        !bounds.Contains(ui.View.Cursor.Position) ? "cursor_outside" :
                        current is null ? "item_missing" :
                        (current.EntryId, current.Bag, current.Slot, current.Quantity) != (item.EntryId, item.Bag, item.Slot, item.Quantity)
                            ? "item_changed" : !rules.CanAuctionAtLowestPrice(current) ||
                            rules.DiscountPercent(current) != filter.DiscountPercent(item) ? "filter_changed" : null;
                    if (rejected is not null)
                    {
                        logger.Warn("maintenance.auction.input_rejected", new Dictionary<string, object?>
                        {
                            ["reason"] = rejected, ["itemId"] = item.Id, ["bag"] = item.Bag, ["slot"] = item.Slot,
                            ["quantity"] = item.Quantity, ["currentBag"] = current?.Bag, ["currentSlot"] = current?.Slot,
                            ["currentQuantity"] = current?.Quantity, ["cursor"] = ui.View.Cursor.Position.ToString(),
                            ["bounds"] = bounds.ToString(), ["blocked"] = ui.View.Blocked
                        });
                        return null;
                    }
                    if (fields.ItemDetails)
                    {
                        var stamp = confirmationBoundary();
                        await dispatch(token).ConfigureAwait(false);
                        return stamp;
                    }
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal async Task<bool> ConfirmAuctionSellingAsync(AuctionWindowUi opened, WowSnapshotStamp sent, CancellationToken token) =>
        await WaitForAuctionAsync(AuctionSellTab, opened, sent, ui => ui.Selling, token).ConfigureAwait(false) is not null;

    internal Task<AuctionBagUi?> ConfirmAuctionBagsAsync(AuctionWindowUi opened, WowSnapshotStamp sent, AuctionBagLocation location,
        CancellationToken token, bool direct = false) =>
        WaitForAuctionAsync(AuctionBag, opened, sent, ui => (direct || ui.Selling) && !ui.HasDraft && ui.BagsOpen, token, location.Partition);

    internal async Task<AuctionDraft?> ConfirmAuctionDraftAsync(AuctionWindowUi opened, WowSnapshotStamp sent, BagItem item,
        CancellationToken token) =>
        (await WaitForAuctionAsync(AuctionPostState, opened, sent, ui => ui.Selling && ui.Draft?.QuantityFor(item) > 0, token)
            .ConfigureAwait(false))?.Draft;

    private async Task<T?> WaitForAuctionAsync<T>(Channel<T> channel, AuctionWindowUi opened, WowSnapshotStamp sent,
        Func<T, bool> ready, CancellationToken token, Guid partition = default) where T : class, IAuctionUi
    {
        while (true)
        {
            var next = await ReadPublishedAsync(channel, token, partition, after: sent, expectedSession: opened.Session).ConfigureAwait(false);
            if (next is null || !SameAuction(opened, next.Value.View)) return null;
            if (ready(next.Value)) return next.Value;
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal BagItem? PendingAuctionItem(SkillGameSession session) =>
        Volatile.Read(ref _pendingAuction) is { } pending && pending.Opened.Session == session ? pending.Item : null;

    internal Task<AuctionPostConfirmation?> ConfirmPendingAuctionAsync(SkillGameSession session, CancellationToken token, bool wait)
    {
        if (Volatile.Read(ref _pendingAuction) is not { } pending || pending.Opened.Session != session)
            return Task.FromResult<AuctionPostConfirmation?>(null);
        return ConfirmTradeAsync(pending.Trace, () => _pendingAuction == pending, Observe,
            () =>
            {
                TradeStore?.Clear(DraftKey(session));
                _pendingAuction = null;
            }, token, wait: wait);

        TradeSample<AuctionPostConfirmation> Observe()
        {
            var current = ReadTradeResult(TransactionItem, pending.Trace.Stamp, token);
            string? uiMissing = null;
            // An inherited listing can outlive the auction UI. Only reconcile its original item,
            // without treating the deduction as proof that the auction succeeded.
            var inherited = TradeStore?.PredatesManualStart(TradeKey(session.Player)) == true;
            if (!inherited && pending.DraftClearedVersion is null && _publicationGeneration == pending.Trace.Stamp.Generation)
            {
                var ui = CapturePublication(AuctionSaleState, token, requireComplete: true);
                if (ui is null) uiMissing = "auction_sell_state";
                else if (ui.Stamp.Generation == pending.Trace.Stamp.Generation && ui.Stamp.Version > pending.Trace.Stamp.Version &&
                    SameAuction(pending.Opened, ui.Value.View) && ui.Value.Selling && !ui.Value.HasDraft)
                    pending.DraftClearedVersion = ui.Stamp.Version;
            }
            var remaining = current?.Value.Item;
            uint? observedQuantity = current is null ? null : remaining?.Quantity ?? 0;
            AuctionPostConfirmation? result = null;
            var deducted = pending.Quantity > 0 && pending.Quantity <= pending.Item.Quantity &&
                observedQuantity == pending.Item.Quantity - pending.Quantity &&
                (remaining is null || remaining.EntryId == pending.Item.EntryId);
            if (pending.DraftClearedVersion is not null && deducted)
            {
                var next = remaining is null ? null : pending.Item with
                    { Bag = remaining.Bag, Slot = remaining.Slot, Quantity = remaining.Quantity };
                result = new(next, pending.Quantity);
            }
            return new(result, Missing: current is null ? "item_inventory" : uiMissing, Version: current?.Stamp.Version,
                RetireAfterManualStart: inherited && deducted,
                Quantity: observedQuantity, DraftClearedVersion: pending.DraftClearedVersion,
                WaitingFor: !inherited && pending.DraftClearedVersion is null ? "draft_clearance" : "item_quantity_change");
        }
    }

    internal static bool SameAuction(AuctionWindowUi opened, AuctionWindowUi current) => current.Session == opened.Session &&
        !current.Blocked && !current.Window.IsEmpty && current.Window == opened.Window;

    private static bool SameAuctionDraft(AuctionDraft expected, AuctionDraft? current, BagItem item)
    {
        var quantity = expected.QuantityFor(item);
        return current is not null && expected.Post == current.Post && expected.Commodity == current.Commodity &&
            quantity != 0 && current.QuantityFor(item) == quantity;
    }
}

internal sealed record AuctionPostConfirmation(BagItem? Remaining, uint Quantity);
