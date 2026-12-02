using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal interface IWowMerchantObservationSource
{
    SkillObservation<MerchantSellUi> ObserveMerchant(SkillGameSession session, bool readSlots, CancellationToken token);
    SkillObservation<MerchantSellUi> ObserveMerchantServices(SkillGameSession session, CancellationToken token);
    SkillObservation<RepairInventory> ObserveRepairInventory(SkillGameSession session, CancellationToken token);
}

internal interface IWowMerchantInteractionSource
{
    SkillObservation<MerchantInteraction> ObserveMerchantInteraction(SkillGameSession session, CancellationToken token);
}

internal sealed record MerchantInteraction(SkillGameSession Session, bool Alive, HuntRoutePoint Position, Guid Target,
    CleanupNpcBinding? Npc, string? InteractKey, string? SelectFriendlyKey)
{
    internal bool CanInteractWith(CleanupNpcBinding binding) =>
        Alive && Target != Guid.Empty && InteractKey is not null &&
        Npc is { Position: { } location } && (binding.SellsGoods ? Npc.SellsGoods : binding.CanRepair && Npc.CanRepair) &&
        Npc.EntryId == binding.EntryId && Npc.MapId == binding.MapId &&
        Session.Map == binding.MapId && PathRecordingBuffer.Distance(Position, location) <= 4 &&
        binding.Position is { } bound && PathRecordingBuffer.Distance(location, bound) <= 8;
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<MerchantSellUi> Merchant = new("maintenance.merchant",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchant(session, true, token));

    private static readonly Channel<MerchantSellUi> MerchantCursor = new("maintenance.merchant_cursor",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchant(session, false, token));

    private static readonly Channel<MerchantSellUi> MerchantServices = new("maintenance.merchant_services",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchantServices(session, token));

    private static readonly Channel<RepairInventory> RepairItems = new("maintenance.repair_items",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveRepairInventory(session, token));

    private static readonly Channel<MerchantInteraction> MerchantInteractionTarget = new("maintenance.interaction_target",
        (source, session, _, token) => ((IWowMerchantInteractionSource)source).ObserveMerchantInteraction(session, token));

    internal Task<MerchantSellUi> ReadMerchantAsync(CancellationToken token, bool readSlots = true) =>
        ReadAsync(readSlots ? Merchant : MerchantCursor, token);

    internal Task<MerchantSellUi> ReadMerchantServicesAsync(CancellationToken token) => ReadAsync(MerchantServices, token);

    internal async Task<Guid?> TryMerchantInteractionAsync(HuntWorld expected, CleanupNpcBinding binding,
        Func<string, CancellationToken, Task<bool>> press, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var selectObserved = false;
            var interactObserved = false;
            var target = Capture(MerchantInteractionTarget, token, attempt =>
            {
                selectObserved = attempt.SelectKeyObserved;
                interactObserved = attempt.InteractKeyObserved;
                return true;
            });
            var ui = CaptureComplete(MerchantCursor, token);
            if (target is not { Alive: true } || target.Session != expected.Session ||
                ui is null || ui.Session != expected.Session || ui.Merchant != Guid.Empty ||
                ui.BlockingPopup || ui.Held != MerchantCursorItem.Empty) return null;
            if (target.CanInteractWith(binding))
            {
                if (!interactObserved) return null;
                // Once a press is sent, confirm the opened window even if the input acknowledgement is lost.
                await press(target.InteractKey!, token).ConfigureAwait(false);
                return target.Target;
            }
            if (selectObserved && target.SelectFriendlyKey is { } select &&
                binding.Position is { } point && expected.Session.Map == binding.MapId &&
                PathRecordingBuffer.Distance(target.Position, point) <= 4)
                await press(select, token).ConfigureAwait(false);
            return null;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryCloseMerchantWindowAsync(HuntWorld expected, MerchantSellUi opened,
        Func<CancellationToken, Task<bool>> close, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ui = CaptureComplete(MerchantCursor, token);
            return SameMerchant(opened, ui) && ui!.Session == expected.Session && !ui.BlockingPopup &&
                ui.Held == MerchantCursorItem.Empty && await close(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryOpenMerchantAsync(MerchantSellUi expected, CleanupNpcBinding vendor,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var selected = Capture(CleanupNpc, token)?.Npc;
            var ui = Capture(MerchantCursor, token);
            if (ui is null || ui.Session != expected.Session || ui.BlockingPopup || ui.Merchant != Guid.Empty ||
                ui.Held != MerchantCursorItem.Empty ||
                selected is not { SellsGoods: true } || selected.MapId != vendor.MapId || selected.EntryId != vendor.EntryId)
                return false;
            token.ThrowIfCancellationRequested();
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TrySellBagItemAsync(MerchantSellUi expected, BagItem item, MerchantBagSlot slot,
        BagFilterSettings filter, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var items = Capture(Inventory, token, observed =>
            {
                var current = observed.Value.Items.SingleOrDefault(value => value.Id == item.Id);
                return current is not null && current == item && !observed.UnobservedBagDetails.Contains(item.Id) && filter.CanSell(current);
            });
            if (items is null || _session != expected.Session) return false;
            var ui = Capture(Merchant, token);
            if (!SameMerchant(expected, ui) || ui!.BlockingPopup || ui.Held != MerchantCursorItem.Empty || !ui.Slots.Contains(slot) ||
                (slot.Bag, slot.Slot, slot.Quantity) != (item.Bag, item.Slot, item.Quantity) ||
                !slot.Bounds.Contains(ui.Cursor.Position)) return false;
            token.ThrowIfCancellationRequested();
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> ConfirmSaleAsync(MerchantSellUi expected, Guid item, CancellationToken token)
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var ui = Capture(MerchantCursor, token);
                if (ui is not null)
                {
                    if (!SameMerchant(expected, ui) || ui.BlockingPopup) return false;
                    var items = Capture(Inventory, token);
                    if (_session != expected.Session) return false;
                    if (items is not null && items.Items.All(value => value.Id != item)) return true;
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal static bool SameMerchant(MerchantSellUi expected, MerchantSellUi? current) =>
        current is not null && expected.Merchant != Guid.Empty && current.Session == expected.Session && current.Merchant == expected.Merchant;

    internal Task<RepairInventory> ReadRepairInventoryAsync(CancellationToken token) => ReadAsync(RepairItems, token);

    internal async Task<RepairInventory?> TryRepairAllAsync(MerchantSellUi expected, Rectangle target,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var baseline = CaptureComplete(RepairItems, token);
            if (baseline is null || !baseline.Damaged.Any() || _session != expected.Session ||
                !CanClick(expected, target, controls => controls.RepairAll, token)) return null;
            await dispatch(token).ConfigureAwait(false);
            return baseline;
        }
        finally { _gate.Release(); }
    }

    internal async Task<MerchantArrowStock?> TryBuyArrowsAsync(MerchantSellUi expected, MerchantArrowButton button,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var baseline = CaptureArrowStock(token);
            if (baseline is null || baseline.Quiver.SpaceFor(button.Offer.EntryId) == 0 || _session != expected.Session ||
                !CanClick(expected, button.Bounds,
                    controls => controls.ArrowButtons.Contains(button) ? button.Bounds : Rectangle.Empty, token)) return null;
            await dispatch(token).ConfigureAwait(false);
            return baseline;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryChangeMerchantPageAsync(MerchantSellUi expected, MerchantPageAction action, Rectangle target,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanClick(expected, target, controls => PageButton(controls, action), token)) return false;
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal static Rectangle PageButton(MerchantControls controls, MerchantPageAction action) => action switch
    {
        MerchantPageAction.Shop => controls.ShopTab,
        MerchantPageAction.Previous => controls.Previous,
        _ => controls.Next
    };

    internal Task<MerchantSellUi?> ConfirmMerchantPageAsync(MerchantSellUi expected, MerchantPageAction action, CancellationToken token) =>
        ConfirmMerchantChangeAsync(expected, MerchantServices, ui => SameMerchant(expected, ui) && !ui.BlockingPopup &&
            ui.Controls is { Tab: 1 } controls &&
            (action == MerchantPageAction.Shop || controls.Page ==
                expected.Controls!.Page + (action == MerchantPageAction.Previous ? -1 : 1)), token);

    internal async Task<bool> ConfirmRepairAsync(MerchantSellUi expected, RepairInventory baseline, CancellationToken token)
    {
        var damaged = baseline.Damaged.ToArray();
        return await ConfirmMerchantChangeAsync(expected, RepairItems, current => damaged.All(before =>
            current.Items.Any(after => after.Id == before.Id && after.Current == before.Maximum && after.Maximum == before.Maximum)),
            token).ConfigureAwait(false) is not null;
    }

    internal Task<MerchantArrowStock?> ConfirmArrowPurchaseAsync(MerchantSellUi expected, uint entryId, MerchantArrowStock baseline,
        CancellationToken token) => ConfirmMerchantChangeAsync(expected, CaptureArrowStock, (current, _) =>
            current.QuantityOf(entryId) >= baseline.QuantityOf(entryId) + QuiverArrowStock.StackSize, token);

    internal async Task<bool> TryMoveArrowsAsync(MerchantSellUi expected, MerchantBagSlot slot, MerchantArrowTransfer transfer,
        ArrowTransferStep step, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var stock = CaptureArrowStock(token);
            if (stock is null || _session != expected.Session) return false;
            var ui = CaptureComplete(Merchant, token);
            if (!SameMerchant(expected, ui) || ui!.BlockingPopup ||
                !ui.Slots.Contains(slot) || !slot.Bounds.Contains(ui.Cursor.Position)) return false;
            var source = transfer.Source;
            var target = transfer.Target;
            var origin = stock.Bags.Items.SingleOrDefault(item => item.Bag == source.Bag && item.Slot == source.Slot);
            var destinationUnchanged = stock.Quiver.Stacks.Contains(target);
            var originalStack = origin is not null && (origin.Id, origin.EntryId, origin.Quantity) == (source.Id, source.EntryId, source.Quantity);
            var remainder = origin is not null && origin.EntryId == source.EntryId && origin.Quantity == transfer.Remainder;
            var allowed = step switch
            {
                ArrowTransferStep.PickUp => ui.Held == MerchantCursorItem.Empty && destinationUnchanged &&
                    originalStack && (slot.Bag, slot.Slot, slot.Quantity) == (source.Bag, source.Slot, source.Quantity),
                ArrowTransferStep.Merge => ui.Held == MerchantCursorItem.Item && destinationUnchanged && (origin is null || originalStack) &&
                    (slot.Bag, slot.Slot, slot.Quantity) == (target.Bag, target.Slot, target.Quantity),
                _ => ui.Held == MerchantCursorItem.Item && (origin is null || originalStack || remainder) &&
                    (slot.Bag, slot.Slot, slot.Quantity) == (source.Bag, source.Slot, origin?.Quantity ?? 0)
            };
            if (!allowed) return false;
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal Task<MerchantArrowMove?> ConfirmArrowMoveAsync(MerchantSellUi expected, MerchantArrowTransfer move,
        ArrowTransferStep step, CancellationToken token)
    {
        return ConfirmMerchantChangeAsync(expected, CaptureMove, (result, _) =>
        {
            var origin = result.Stock.Bags.Items.SingleOrDefault(item => item.Bag == move.Source.Bag && item.Slot == move.Source.Slot);
            if (step == ArrowTransferStep.PickUp)
                // The client can keep the original slot occupied until the destination accepts the stack.
                return result.Held == MerchantCursorItem.Item &&
                    (origin is null || (origin.Id, origin.Quantity) == (move.Source.Id, move.Source.Quantity));
            var merged = result.Stock.Quiver.Stacks.Any(item => item.Bag == move.Target.Bag && item.Slot == move.Target.Slot &&
                item.EntryId == move.Target.EntryId && item.Quantity == move.Target.Quantity + move.Quantity);
            var sourceConfirmed = move.Remainder == 0 ? origin is null :
                origin is not null && origin.EntryId == move.Source.EntryId && origin.Quantity == move.Remainder;
            return merged && (sourceConfirmed && result.Held == MerchantCursorItem.Empty ||
                step == ArrowTransferStep.Merge && result.Held == MerchantCursorItem.Item && (sourceConfirmed || origin is null));
        }, token);

        MerchantArrowMove? CaptureMove(CancellationToken cancellation)
        {
            var stock = CaptureArrowStock(cancellation);
            var ui = CaptureComplete(MerchantCursor, cancellation);
            return stock is not null && SameMerchant(expected, ui) && !ui!.BlockingPopup ? new(stock, ui.Held) : null;
        }
    }

    private MerchantArrowStock? CaptureArrowStock(CancellationToken token)
    {
        var quiver = CaptureComplete(QuiverArrows, token);
        var session = _session;
        // The bag reader validates identities, positions and quantities as a unit. Only display details can be partial.
        var bags = Capture(Inventory, token);
        return quiver is not null && bags is not null && session == _session ? new(quiver, bags) : null;
    }

    private bool CanClick(MerchantSellUi expected, Rectangle target, Func<MerchantControls, Rectangle> select, CancellationToken token)
    {
        var ui = CaptureComplete(MerchantServices, token);
        return SameMerchant(expected, ui) && !ui!.BlockingPopup && ui.Held == MerchantCursorItem.Empty && ui.Controls is { } controls &&
            expected.Controls is { } previous && controls.Tab == previous.Tab && controls.Page == previous.Page &&
            !target.IsEmpty && target == select(controls) && target.Contains(ui.Cursor.Position);
    }

    private T? CaptureComplete<T>(Channel<T> channel, CancellationToken token) where T : class =>
        Capture(channel, token, observed => observed.Complete);

    private Task<T?> ConfirmMerchantChangeAsync<T>(MerchantSellUi expected, Channel<T> channel, Func<T, bool> confirmed,
        CancellationToken token) where T : class =>
        ConfirmMerchantChangeAsync(expected, cancellation => CaptureComplete(channel, cancellation), (value, _) => confirmed(value), token);

    private async Task<T?> ConfirmMerchantChangeAsync<T>(MerchantSellUi expected, Func<CancellationToken, T?> capture,
        Func<T, MerchantSellUi, bool> confirmed,
        CancellationToken token) where T : class
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var ui = CaptureComplete(MerchantCursor, token);
                if (ui is not null)
                {
                    if (!SameMerchant(expected, ui) || ui.BlockingPopup) return null;
                    var update = capture(token);
                    if (_session != expected.Session) return null;
                    if (update is not null && confirmed(update, ui)) return update;
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }
}

internal enum MerchantPageAction { Shop, Previous, Next }
internal enum ArrowTransferStep { PickUp, Merge, PutBack }

internal sealed record MerchantArrowStock(QuiverArrowStock Quiver, BagInventory Bags)
{
    internal long QuantityOf(uint entryId) => Quiver.QuantityOf(entryId) +
        Bags.Items.Where(item => item.EntryId == entryId).Sum(item => (long)item.Quantity);
}

internal sealed record MerchantArrowTransfer(BagItem Source, QuiverArrowStack Target)
{
    internal uint Quantity => Math.Min(Source.Quantity, QuiverArrowStock.StackSize - Target.Quantity);
    internal uint Remainder => Source.Quantity - Quantity;
}

internal sealed record MerchantArrowMove(MerchantArrowStock Stock, MerchantCursorItem Held);
