using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal interface IWowAuctionObservationSource
{
    SkillObservation<AuctionWindowUi> ObserveAuctionWindow(SkillGameSession session);
    SkillObservation<AuctionSellTabUi> ObserveAuctionSellTab(SkillGameSession session);
    SkillObservation<AuctionSellState> ObserveAuctionSellState(SkillGameSession session);
    SkillObservation<AuctionDraftUi> ObserveAuctionDraft(SkillGameSession session);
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
    private static readonly Channel<AuctionDraftUi> AuctionDraftPrice = new("maintenance.auction_draft",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveAuctionDraft(session));
    private static readonly Channel<AuctionCloseUi> AuctionClose = new("maintenance.auction_close",
        (source, session, _, _) => ((IWowAuctionObservationSource)source).ObserveAuctionClose(session));
    private static readonly Channel<AuctionBagUi> AuctionBag = new("maintenance.auction_bag",
        (source, session, partition, token) => ((IWowAuctionObservationSource)source)
            .ObserveAuctionBag(session, AuctionBagLocation.FromPartition(partition), token), Partitioned: true);

    internal Task<AuctionWindowUi?> ReadAuctionWindowAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(AuctionWindow, session, token);

    internal Task<AuctionSellTabUi?> ReadAuctionSellTabAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(AuctionSellTab, session, token);

    internal Task<AuctionCloseUi?> ReadAuctionCloseAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(AuctionClose, session, token);

    internal async Task<AuctionBagUi?> ReadAuctionBagAsync(SkillGameSession session, AuctionBagLocation location, CancellationToken token) =>
        (await ReadPublishedAsync(AuctionBag, token, location.Partition, expectedSession: session).ConfigureAwait(false))?.Value;

    internal Task<BagInventory?> ReadAuctionInventoryAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(Inventory, session, token);

    internal async Task<(WowSnapshotStamp? Sent, AuctionWindowUi? Opened)> TryOpenAuctionAsync(
        HuntWorld expected, CleanupNpcBinding auctioneer, Func<string, CancellationToken, Task> press,
        CancellationToken token, bool stepForward)
    {
        var acceptOpenWindow = stepForward;
        var selected = false;
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var target = CaptureComplete(MerchantInteractionTarget, token);
                var ui = CaptureComplete(AuctionWindow, token);
                if (_session != expected.Session || ui is { Blocked: true }) return default;
                if (ui is { Window.IsEmpty: false }) return acceptOpenWindow ? (null, ui) : default;
                if (target is not null && ui is not null)
                {
                    if (!target.Alive || auctioneer.Position is not { } point || !IsNearAuctioneer(target, point)) return default;
                    if (MatchesAuctioneer(target, point))
                    {
                        if (stepForward)
                        {
                            await press("W", token).ConfigureAwait(false);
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
                        selected = true;
                    }
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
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
        Func<CancellationToken, Task> dispatch, CancellationToken token) =>
        TryAuctionControlAsync(AuctionBag, opened, Rectangle.Empty, ui => ui.Selling && !ui.HasDraft && !ui.BagsOpen,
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
                if (_session != opened.Session || _pendingAuction is not null) return null;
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
        MerchantBagSlot slot, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        var location = new AuctionBagLocation(item.Bag, item.Slot);
        return TryAuctionItemAsync(opened, filter, item, slot.Bounds,
            () => Capture(AuctionBag, token, requireComplete: true, partition: location.Partition) is { } ui
                ? (ui.View, ui.Selling && !ui.HasDraft && ui.Slot == slot &&
                    (slot.Bag, slot.Slot, slot.Quantity) == (item.Bag, item.Slot, item.Quantity))
                : null,
            () => PublicationBoundary(AuctionDraftPrice), dispatch, token);
    }

    internal Task<WowSnapshotStamp?> TryPostAuctionItemAsync(AuctionWindowUi opened, BagFilterSettings filter, BagItem item,
        AuctionDraft draft, Func<CancellationToken, Task> dispatch, CancellationToken token) =>
        TryAuctionItemAsync(opened, filter, item, draft.Post,
            () => CaptureComplete(AuctionDraftPrice, token) is { } ui
                ? (ui.View, ui.Selling && SameAuctionDraft(draft, ui.Draft, item))
                : null,
            () =>
            {
                var stamp = PublicationBoundary(TransactionItem, item.Id);
                var quantity = draft.QuantityFor(item);
                var trace = new TradeTrace("maintenance.auction", opened.Session, TransactionItem, stamp, item,
                    quantity: quantity, totalCopper: draft.TotalPrice);
                _pendingAuction = new(trace, opened, item, quantity);
                return stamp;
            }, cancellation => DispatchTradeAsync(_pendingAuction!.Trace, dispatch, cancellation), token);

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
                if (_session != opened.Session || _pendingAuction is not null) return null;
                if (inventory is not null && observed is { } ui)
                {
                    var current = inventory.Items.SingleOrDefault(candidate => candidate.Id == item.Id);
                    if (!SameAuction(opened, ui.View) || !ui.Accepted || !bounds.Contains(ui.View.Cursor.Position) || current is null ||
                        (current.EntryId, current.Bag, current.Slot, current.Quantity) != (item.EntryId, item.Bag, item.Slot, item.Quantity) ||
                        !filter.CanAuctionAtLowestPrice(current)) return null;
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
        CancellationToken token) =>
        WaitForAuctionAsync(AuctionBag, opened, sent, ui => ui.Selling && !ui.HasDraft && ui.BagsOpen, token, location.Partition);

    internal async Task<AuctionDraft?> ConfirmAuctionDraftAsync(AuctionWindowUi opened, WowSnapshotStamp sent, BagItem item,
        CancellationToken token) =>
        (await WaitForAuctionAsync(AuctionDraftPrice, opened, sent, ui => ui.Selling && ui.Draft?.QuantityFor(item) > 0, token)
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
            () => _pendingAuction = null, token, wait: wait, finishOnNoChange: false);

        TradeSample<AuctionPostConfirmation> Observe()
        {
            var current = ReadTradeResult(TransactionItem, pending.Trace.Stamp, token);
            string? uiMissing = null;
            if (pending.DraftClearedVersion is null && _publicationGeneration == pending.Trace.Stamp.Generation)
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
            if (pending.DraftClearedVersion is not null && observedQuantity == pending.Item.Quantity - pending.Quantity &&
                (remaining is null || remaining.EntryId == pending.Item.EntryId))
            {
                var next = remaining is null ? null : pending.Item with
                    { Bag = remaining.Bag, Slot = remaining.Slot, Quantity = remaining.Quantity };
                result = new(next, pending.Quantity);
            }
            return new(result, Missing: current is null ? "item_inventory" : uiMissing, Version: current?.Stamp.Version,
                Quantity: observedQuantity, DraftClearedVersion: pending.DraftClearedVersion,
                WaitingFor: pending.DraftClearedVersion is null ? "draft_clearance" : "item_quantity_change");
        }
    }

    internal static bool SameAuction(AuctionWindowUi opened, AuctionWindowUi current) => current.Session == opened.Session &&
        !current.Blocked && !current.Window.IsEmpty && current.Window == opened.Window;

    private static bool SameAuctionDraft(AuctionDraft expected, AuctionDraft? current, BagItem item)
    {
        var quantity = expected.QuantityFor(item);
        return current is not null && expected.Post == current.Post && expected.TotalPrice == current.TotalPrice &&
            quantity != 0 && current.QuantityFor(item) == quantity;
    }
}

internal sealed record AuctionPostConfirmation(BagItem? Remaining, uint Quantity);
