using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal interface IWowAuctionObservationSource
{
    SkillObservation<AuctionSellUi> ObserveAuction(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<AuctionSellUi> AuctionUi = new("maintenance.auction_ui",
        (source, session, _, token) => ((IWowAuctionObservationSource)source).ObserveAuction(session, token));

    internal Task<AuctionSellUi?> ReadAuctionAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(AuctionUi, session, token);

    internal Task<BagInventory?> ReadAuctionInventoryAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(Inventory, session, token);

    internal async Task<WowSnapshotStamp?> TryOpenAuctionAsync(HuntWorld expected, CleanupNpcBinding auctioneer,
        Func<string, CancellationToken, Task> press, CancellationToken token)
    {
        var selected = false;
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var target = CaptureInputPublication(MerchantInteractionTarget, token, default, out var fields)?.Value;
                var ui = CaptureComplete(AuctionUi, token);
                if (_session != expected.Session) return null;
                if (target is not null && ui is not null)
                {
                    if (!target.Alive || ui.Blocked || !ui.Window.IsEmpty || auctioneer.Position is not { } point ||
                        Math.Abs(target.Position.Z - point.Z) > 2.5m ||
                        PathRecordingBuffer.Distance(target.Position, point) > CleanupNpcBinding.AuctionApproachReach) return null;
                    if (target.Npc is { CanAuction: true, Position: { } location } npc && target.Target != Guid.Empty &&
                        npc.EntryId == auctioneer.EntryId && npc.MapId == auctioneer.MapId &&
                        PathRecordingBuffer.Distance(location, point) <= 8)
                    {
                        if (fields.InteractKey)
                        {
                            if (!string.Equals(target.InteractKey, "F", StringComparison.OrdinalIgnoreCase)) return null;
                            var stamp = PublicationBoundary(AuctionUi);
                            await press("F", token).ConfigureAwait(false);
                            return stamp;
                        }
                    }
                    else if (!selected && fields.SelectKey && target.SelectFriendlyKey is { } key)
                    {
                        await press(key, token).ConfigureAwait(false);
                        selected = true;
                    }
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal async Task<AuctionSellUi?> ConfirmAuctionWindowAsync(SkillGameSession session, WowSnapshotStamp sent, bool open,
        CancellationToken token)
    {
        while (true)
        {
            var next = await ReadPublishedAsync(AuctionUi, token, after: sent, expectedSession: session).ConfigureAwait(false);
            if (next is null || next.Value.Blocked || (!next.Value.Window.IsEmpty) == open) return next?.Value;
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal async Task<WowSnapshotStamp?> TryAuctionControlAsync(AuctionSellUi opened, Rectangle bounds,
        Func<AuctionSellUi, bool> allowed, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var ui = CaptureComplete(AuctionUi, token);
                if (_session != opened.Session) return null;
                if (ui is not null)
                {
                    if (!SameAuction(opened, ui) || !allowed(ui) ||
                        !bounds.IsEmpty && !bounds.Contains(ui.Cursor.Position)) return null;
                    var stamp = PublicationBoundary(AuctionUi);
                    await dispatch(token).ConfigureAwait(false);
                    return stamp;
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal async Task<WowSnapshotStamp?> TryAuctionItemAsync(AuctionSellUi opened, BagFilterSettings filter, BagItem item,
        MerchantBagSlot slot, AuctionDraft? draft, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var inventory = CaptureInputPublication(Inventory, token, new(ItemId: item.Id), out var fields)?.Value;
                var ui = CaptureComplete(AuctionUi, token);
                if (_session != opened.Session) return null;
                if (inventory is not null && ui is not null)
                {
                    var current = inventory.Items.SingleOrDefault(candidate => candidate.Id == item.Id);
                    var bounds = draft?.Post ?? slot.Bounds;
                    if (!SameAuction(opened, ui) || !ui.Selling || !SameAuctionDraft(draft, ui.Draft, item) || !ui.Slots.Contains(slot) ||
                        (slot.Bag, slot.Slot, slot.Quantity) != (item.Bag, item.Slot, item.Quantity) ||
                        !bounds.Contains(ui.Cursor.Position) || current is null ||
                        (current.EntryId, current.Bag, current.Slot, current.Quantity) != (item.EntryId, item.Bag, item.Slot, item.Quantity) ||
                        !filter.CanAuctionAtLowestPrice(current)) return null;
                    if (fields.ItemDetails)
                    {
                        var stamp = draft is null ? PublicationBoundary(AuctionUi) : PublicationBoundary(Inventory);
                        await dispatch(token).ConfigureAwait(false);
                        return stamp;
                    }
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal async Task<AuctionSellUi?> WaitForAuctionAsync(AuctionSellUi opened, WowSnapshotStamp sent,
        Func<AuctionSellUi, bool> ready, CancellationToken token)
    {
        while (true)
        {
            var next = await ReadPublishedAsync(AuctionUi, token, after: sent, expectedSession: opened.Session).ConfigureAwait(false);
            if (next is null || !SameAuction(opened, next.Value)) return null;
            if (ready(next.Value)) return next.Value;
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal async Task<AuctionPostConfirmation?> ConfirmAuctionPostedAsync(AuctionSellUi opened, BagItem item, uint quantity,
        WowSnapshotStamp sent, CancellationToken token)
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var ui = CaptureComplete(AuctionUi, token);
                if (_publicationGeneration != sent.Generation || _session != opened.Session) return null;
                if (ui is not null)
                {
                    if (ui.Window != opened.Window || !ui.Selling) return null;
                    if (!ui.Blocked && ui.Draft is null &&
                        CaptureAfter(Inventory, sent, token, requireComplete: false) is { } inventory)
                    {
                        var remaining = inventory.Items.SingleOrDefault(candidate => candidate.Id == item.Id);
                        if ((remaining?.Quantity ?? 0) == item.Quantity - quantity &&
                            (remaining is null || remaining.EntryId == item.EntryId)) return new(remaining, quantity);
                    }
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal static bool SameAuction(AuctionSellUi opened, AuctionSellUi current) => current.Session == opened.Session &&
        !current.Blocked && !current.Window.IsEmpty && current.Window == opened.Window;

    private static bool SameAuctionDraft(AuctionDraft? expected, AuctionDraft? current, BagItem item)
    {
        if (expected is null) return current is null;
        var quantity = expected.QuantityFor(item);
        return current is not null && expected.Post == current.Post && expected.TotalPrice == current.TotalPrice &&
            quantity != 0 && current.QuantityFor(item) == quantity;
    }
}

internal sealed record AuctionPostConfirmation(BagItem? Remaining, uint Quantity);
