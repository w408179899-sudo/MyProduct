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
    SkillObservation<MerchantSellUi> ObserveMerchantServices(SkillGameSession session, MerchantServices services, CancellationToken token);
    SkillObservation<RepairInventory> ObserveRepairInventory(SkillGameSession session, CancellationToken token);
}

internal interface IWowMerchantInteractionSource
{
    SkillObservation<MerchantInteraction> ObserveMerchantInteraction(SkillGameSession session, CancellationToken token);
}

internal sealed record MerchantInteraction(SkillGameSession Session, bool Alive, HuntRoutePoint Position, Guid Target,
    CleanupNpcBinding? Npc, string? InteractKey, string? SelectFriendlyKey)
{
    internal const double Reach = 4;

    internal bool CanInteractWith(CleanupNpcBinding binding) =>
        Alive && Target != Guid.Empty && InteractKey is not null &&
        Npc is { Position: { } location } && (binding.SellsGoods ? Npc.SellsGoods : binding.CanRepair && Npc.CanRepair) &&
        Npc.EntryId == binding.EntryId && Npc.MapId == binding.MapId &&
        Session.Map == binding.MapId && PathRecordingBuffer.Distance(Position, location) <= Reach &&
        binding.Position is { } bound && PathRecordingBuffer.Distance(location, bound) <= 8;
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly TimeSpan ManualMerchantWindowTimeout = TimeSpan.FromSeconds(3);
    private static readonly Channel<MerchantSellUi> Merchant = new("maintenance.merchant",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchant(session, true, token));

    private static readonly Channel<MerchantSellUi> MerchantCursor = new("maintenance.merchant_cursor",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchant(session, false, token));

    private static readonly Channel<MerchantSellUi> MerchantShop = new("maintenance.merchant_services",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchantServices(session, MerchantServices.Arrows, token));

    private static readonly Channel<MerchantSellUi> MerchantRepair = new("maintenance.merchant_repair",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchantServices(session, MerchantServices.Repair, token));

    private static readonly Channel<RepairInventory> RepairItems = new("maintenance.repair_items",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveRepairInventory(session, token));

    private static readonly Channel<MerchantInteraction> MerchantInteractionTarget = new("maintenance.interaction_target",
        (source, session, _, token) => ((IWowMerchantInteractionSource)source).ObserveMerchantInteraction(session, token));

    internal Task<MerchantSellUi> ReadMerchantAsync(CancellationToken token, bool readSlots = true, bool forHunt = false) =>
        forHunt ? ReadForHuntAsync(readSlots ? Merchant : MerchantCursor, token) :
            readSlots ? ReadAsync(Merchant, token) : ReadManualMerchantWindowAsync(token);

    private async Task<MerchantSellUi> ReadManualMerchantWindowAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ManualMerchantWindowTimeout);
        try
        {
            return await ReadAsync(MerchantCursor, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("未能读取游戏中的商人面板。");
        }
    }

    internal Task<MerchantSellUi> ReadMerchantServicesAsync(CancellationToken token) => ReadAsync(MerchantShop, token);

    internal Task<MerchantSellUi> ReadMerchantRepairAsync(CancellationToken token) =>
        ReadAsync(MerchantRepair, token);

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
                PathRecordingBuffer.Distance(target.Position, point) <= MerchantInteraction.Reach)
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

    internal async Task<WowSnapshotStamp?> TrySellBagItemAsync(MerchantSellUi expected, BagItem item, MerchantBagSlot slot,
        BagFilterSettings filter, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        string? blocked = null;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string? inventoryIssue = null;
            var items = Capture(Inventory, token, observed =>
            {
                var current = observed.Value.Items.SingleOrDefault(value => value.Id == item.Id);
                // Classification is checked against the current item when the selected rule requires it.
                inventoryIssue = current switch
                {
                    null => "item_missing",
                    _ when (current with { IsEquipment = item.IsEquipment }) != item => "item_changed",
                    _ when observed.UnobservedBagDetails.Contains(item.Id) => "item_details_unverified",
                    _ when !filter.CanSell(current) => "sale_rule_rejected",
                    _ => null
                };
                return inventoryIssue is null;
            });
            blocked = _session != expected.Session ? "session_changed" :
                items is null ? inventoryIssue ?? "inventory_unavailable" : null;
            if (blocked is not null) return null;
            var generation = _publicationGeneration;
            var ui = Capture(Merchant, token);
            blocked = ui switch
            {
                _ when generation != _publicationGeneration => "session_changed",
                null => "merchant_unavailable",
                _ when !SameMerchant(expected, ui) => "merchant_changed",
                { BlockingPopup: true } => "popup_blocked",
                _ when ui.Held != MerchantCursorItem.Empty => "cursor_holding_item",
                _ when !ui.Slots.Contains(slot) => "slot_changed",
                _ when (slot.Bag, slot.Slot, slot.Quantity) != (item.Bag, item.Slot, item.Quantity) => "slot_item_mismatch",
                _ when !slot.Bounds.Contains(ui.Cursor.Position) => "cursor_outside_slot",
                _ => null
            };
            if (blocked is not null) return null;
            token.ThrowIfCancellationRequested();
            var submitted = PublicationBoundary(Inventory);
            await dispatch(token).ConfigureAwait(false);
            return submitted;
        }
        finally
        {
            _gate.Release();
            if (blocked is not null)
                logger.Info("maintenance.sale.input_blocked", new Dictionary<string, object?>
                {
                    ["entryId"] = expected.EntryId, ["processId"] = expected.Session.ProcessId,
                    ["itemEntryId"] = item.EntryId, ["item"] = item.Name, ["bag"] = item.Bag,
                    ["slot"] = item.Slot, ["quantity"] = item.Quantity, ["reason"] = blocked
                });
        }
    }

    internal async Task<bool> ConfirmSaleAsync(MerchantSellUi expected, Guid item, WowSnapshotStamp submitted, CancellationToken token) =>
        await ConfirmMerchantChangeAsync(expected, Inventory, submitted,
            items => items.Items.All(value => value.Id != item), token, requireComplete: false).ConfigureAwait(false) is not null;

    internal static bool SameMerchant(MerchantSellUi expected, MerchantSellUi? current) =>
        current is not null && expected.Merchant != Guid.Empty && current.Session == expected.Session && current.Merchant == expected.Merchant;

    internal Task<RepairInventory> ReadRepairInventoryAsync(CancellationToken token) =>
        ReadAsync(RepairItems, token);

    internal async Task<MerchantWallet?> ReadCurrentWalletAsync(CancellationToken token) =>
        await ReadForHuntAsync(Wallet, token).ConfigureAwait(false);

    internal async Task<PublishedWowSnapshot<RepairInventory>?> TryRepairAllAsync(MerchantSellUi expected, Rectangle target,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var baseline = CapturePublication(RepairItems, token, static observed => observed.Complete);
            if (baseline is null || !baseline.Value.Damaged.Any() || _session != expected.Session ||
                !CanClick(MerchantRepair, expected, target, controls => controls.RepairAll, token) ||
                baseline.Stamp.Generation != _publicationGeneration) return null;
            await dispatch(token).ConfigureAwait(false);
            return baseline;
        }
        finally { _gate.Release(); }
    }

    internal async Task<ArrowPurchaseAttempt?> TryBuyArrowsAsync(MerchantSellUi expected, MerchantArrowButton button,
        Func<CancellationToken, Task> dispatch, CancellationToken token, bool limitStarterStock = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var carried = limitStarterStock ? CaptureComplete(CarriedArrows, token) : null;
            if (limitStarterStock && (carried is not { CanBuyStarterBundle: true } || carried.Session != expected.Session)) return null;
            var baseline = carried?.Quiver ?? CaptureComplete(QuiverArrows, token);
            var generation = _publicationGeneration;
            if (baseline is null || baseline.FreeSlots == 0 || _session != expected.Session ||
                !CanClick(MerchantShop, expected, button.Bounds,
                    controls => controls.ArrowButtons.Contains(button) ? button.Bounds : Rectangle.Empty, token)) return null;
            var wallet = CaptureComplete(Wallet, token);
            if (wallet is null || wallet.Session != expected.Session || generation != _publicationGeneration) return null;
            if (wallet.Copper < (ulong)button.Offer.Copper) return new(baseline, wallet.Copper, Submitted: null);
            var submitted = PublicationBoundary(QuiverArrows);
            await dispatch(token).ConfigureAwait(false);
            return new(baseline, wallet.Copper, submitted);
        }
        finally { _gate.Release(); }
    }

    internal async Task<WowSnapshotStamp?> TryChangeMerchantPageAsync(MerchantSellUi expected, MerchantPageAction action, Rectangle target,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanClick(MerchantShop, expected, target, controls => PageButton(controls, action), token)) return null;
            var submitted = PublicationBoundary(MerchantShop);
            await dispatch(token).ConfigureAwait(false);
            return submitted;
        }
        finally { _gate.Release(); }
    }

    internal static Rectangle PageButton(MerchantControls controls, MerchantPageAction action) => action switch
    {
        MerchantPageAction.Shop => controls.ShopTab,
        MerchantPageAction.Previous => controls.Previous,
        _ => controls.Next
    };

    internal Task<MerchantSellUi?> ConfirmMerchantPageAsync(MerchantSellUi expected, MerchantPageAction action,
        WowSnapshotStamp submitted, CancellationToken token) =>
        ConfirmMerchantChangeAsync(expected, MerchantShop, submitted, ui => SameMerchant(expected, ui) && !ui.BlockingPopup &&
            ui.Controls is { Tab: 1 } controls &&
            (action == MerchantPageAction.Shop || controls.Page ==
                expected.Controls!.Page + (action == MerchantPageAction.Previous ? -1 : 1)), token);

    internal async Task<bool> ConfirmRepairAsync(MerchantSellUi expected, PublishedWowSnapshot<RepairInventory> baseline, CancellationToken token)
    {
        var damaged = baseline.Value.Damaged.ToArray();
        return await ConfirmMerchantChangeAsync(expected, RepairItems, baseline.Stamp, current => damaged.All(before =>
            current.Items.Any(after => after.Id == before.Id && after.Current == before.Maximum && after.Maximum == before.Maximum)),
            token).ConfigureAwait(false) is not null;
    }

    internal Task<QuiverArrowStock?> ConfirmArrowPurchaseAsync(MerchantSellUi expected, uint entryId, QuiverArrowStock baseline,
        WowSnapshotStamp submitted, CancellationToken token) => ConfirmMerchantChangeAsync(expected, QuiverArrows, submitted, current =>
            current.QuantityOf(entryId) >= baseline.QuantityOf(entryId) + QuiverArrowStock.StackSize, token);

    private bool CanClick(Channel<MerchantSellUi> channel, MerchantSellUi expected, Rectangle target,
        Func<MerchantControls, Rectangle> select, CancellationToken token)
    {
        var ui = CaptureComplete(channel, token);
        return SameMerchant(expected, ui) && !ui!.BlockingPopup && ui.Held == MerchantCursorItem.Empty && ui.Controls is { } controls &&
            expected.Controls is { } previous && controls.Tab == previous.Tab && controls.Page == previous.Page &&
            !target.IsEmpty && target == select(controls) && target.Contains(ui.Cursor.Position);
    }

    private T? CaptureComplete<T>(Channel<T> channel, CancellationToken token) where T : class =>
        Capture(channel, token, observed => observed.Complete);

    private async Task<T?> ConfirmMerchantChangeAsync<T>(MerchantSellUi expected, Channel<T> channel, WowSnapshotStamp submitted,
        Func<T, bool> confirmed, CancellationToken token, bool requireComplete = true) where T : class
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var ui = CaptureComplete(MerchantCursor, token);
                if (_publicationGeneration != submitted.Generation) return null;
                if (ui is not null)
                {
                    if (!SameMerchant(expected, ui) || ui.BlockingPopup) return null;
                    var update = CaptureAfter(channel, submitted, token, requireComplete);
                    if (_publicationGeneration != submitted.Generation) return null;
                    if (update is not null && confirmed(update)) return update;
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }
}

internal enum MerchantPageAction { Shop, Previous, Next }

internal sealed record ArrowPurchaseAttempt(QuiverArrowStock Baseline, ulong Copper, WowSnapshotStamp? Submitted);
