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
    SkillObservation<MerchantInteraction> ObserveMerchantInteraction(SkillGameSession session, CancellationToken token,
        bool readFriendlyKey);
}

internal sealed record MerchantInteraction(SkillGameSession Session, bool Alive, HuntRoutePoint Position, Guid Target,
    CleanupNpcBinding? Npc, string? SelectFriendlyKey)
{
    internal const double Reach = (double)RouteArrival.MerchantInteractionReach;

    internal bool CanInteractWith(CleanupNpcBinding binding) =>
        Alive && Target != Guid.Empty &&
        Npc is { Position: { } location } && (binding.SellsGoods ? Npc.SellsGoods : binding.CanRepair && Npc.CanRepair) &&
        Npc.EntryId == binding.EntryId && Npc.MapId == binding.MapId &&
        Session.Map == binding.MapId && PathRecordingBuffer.Distance(Position, location) <= Reach &&
        binding.Position is { } bound && PathRecordingBuffer.Distance(location, bound) <= 8;
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly TimeSpan ManualMerchantWindowTimeout = TimeSpan.FromSeconds(3);
    private const int ArrowConfirmationIntervalMs = 80;
    private const int ArrowConfirmationProgressMs = 3_000;
    private const int ArrowConfirmationNoIncreaseMs = 3_000;
    private const int ArrowConfirmationSafetyCheckMs = 1_000;
    private PendingArrowPurchase? _pendingArrowPurchase;
    private static readonly Channel<MerchantSellUi> Merchant = new("maintenance.merchant",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchant(session, true, token),
        Action: new(AssembleMerchantSlots));

    private sealed class MerchantSlotRound
    {
        internal MerchantSlotSample? Sample;
        internal MerchantSellUi? Window;
        internal Field<MerchantBagSlot?>[] Slots = [];

        internal bool SameLayout(MerchantSellUi ui, MerchantSlotSample sample)
        {
            if (Window is not { } window || Sample is not { } prior ||
                window.Session != ui.Session || window.Merchant != ui.Merchant || window.Held != ui.Held ||
                window.Cursor.Bounds != ui.Cursor.Bounds || prior.Script != sample.Script ||
                prior.Vendor != sample.Vendor || prior.VendorHit != sample.VendorHit ||
                prior.Buttons.Length != sample.Buttons.Length) return false;
            for (var i = 0; i < sample.Buttons.Length; i++)
            {
                var button = sample.Buttons[i];
                var old = prior.Buttons[i];
                if (old.Container != button.Container || old.Items != button.Items || old.Button != button.Button)
                    return false;
                if (!button.Observed || !Slots[i].Present) continue;
                var a = Slots[i].Value;
                var b = button.Slot;
                if (a?.Bag != b?.Bag || a?.Slot != b?.Slot || a?.Bounds != b?.Bounds) return false;
            }
            return true;
        }
    }

    private static SkillObservation<MerchantSellUi>? AssembleMerchantSlots(SnapshotRound round,
        SkillObservation<MerchantSellUi> observation)
    {
        if (observation.Complete) return observation;
        var state = round.State<MerchantSlotRound>();
        var ui = observation.Value;
        if (observation.MerchantSlots is not { Buttons.Length: > 0 } sample ||
            ui.Merchant == Guid.Empty || ui.BlockingPopup)
        {
            state.Sample = null;
            return null;
        }

        // Each version covers an entire Lua button. A hidden button is an observed null,
        // distinct from a button we have not been able to read in this request.
        var buttons = sample.Buttons;
        if (!state.SameLayout(ui, sample)) state.Slots = new Field<MerchantBagSlot?>[buttons.Length];
        state.Sample = sample;
        state.Window = ui;
        for (var i = 0; i < buttons.Length; i++)
            if (buttons[i].Observed) state.Slots[i] = new(round.Attempt, buttons[i].Slot);
        var ready = state.Slots.Count(s => s.Present);
        round.Report(buttons.Length, ready, ready == buttons.Length ? "" :
            $"merchant_bag_button[{Array.FindIndex(state.Slots, s => !s.Present)}]");
        if (ready != buttons.Length) return null;
        var slots = state.Slots.Select(s => s.Value).OfType<MerchantBagSlot>().ToArray();
        if (slots.DistinctBy(slot => (slot.Bag, slot.Slot)).Count() != slots.Length)
        {
            state.Sample = null;
            return null;
        }
        return new(ui with { Slots = slots }, true);
    }

    private static readonly Channel<MerchantSellUi> MerchantCursor = new("maintenance.merchant_cursor",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchant(session, false, token));

    private static readonly Channel<MerchantSellUi> MerchantShop = new("maintenance.merchant_services",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchantServices(session, MerchantServices.Arrows, token));

    private static readonly Channel<MerchantSellUi> MerchantJunk = new("maintenance.merchant_junk",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchantServices(session, MerchantServices.Sale, token));

    internal Task<MerchantSellUi?> ReadJunkWindowAsync(CancellationToken token) =>
        ReadServiceAsync(MerchantJunk, ct => ReadAsync(MerchantJunk, ct), token);

    private static readonly Channel<MerchantSellUi> MerchantRepair = new("maintenance.merchant_repair",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveMerchantServices(session, MerchantServices.Repair, token));

    private static readonly Channel<RepairInventory> RepairItems = new("maintenance.repair_items",
        (source, session, _, token) => ((IWowMerchantObservationSource)source).ObserveRepairInventory(session, token));

    private static readonly Channel<MerchantInteraction> MerchantInteractionTarget = new("maintenance.interaction_target",
        (source, session, _, token) => ((IWowMerchantInteractionSource)source).ObserveMerchantInteraction(session, token, false));
    private static readonly Channel<MerchantInteraction> MerchantFriendlyTarget = new("maintenance.friendly_target",
        (source, session, _, token) => ((IWowMerchantInteractionSource)source).ObserveMerchantInteraction(session, token, true));

    internal TimeSpan SalePreparationTimeout => TimeSpan.FromSeconds(InHuntStep ? 10 : 8);

    // Only repeat the requested publication. Never restart a trade or replay an input.
    private async Task<T> ReadTradePreparationAsync<T>(string channel, Func<Task<T>> read,
        CancellationToken token)
    {
        const int retries = 3;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await read().ConfigureAwait(false); }
            catch (TimeoutException) when (InHuntStep && attempt < retries &&
                !token.IsCancellationRequested && !HasPendingTrade())
            {
                logger.Info("maintenance.trade.read_retry", new Dictionary<string, object?>
                {
                    ["channel"] = channel, ["retry"] = attempt + 1, ["limit"] = retries
                });
                await Task.Delay(250, token).ConfigureAwait(false);
            }
        }
    }

    internal Task<BagInventory> ReadSaleInventoryAsync(SkillGameSession session, CancellationToken token) =>
        ReadTradePreparationAsync(Inventory.Name, async () =>
            (await ReadPublishedAsync(Inventory, token, expectedSession: session, action: SaleInventory)
                .ConfigureAwait(false))?.Value ?? throw new InvalidOperationException("读取出售清单时游戏会话已变化。"), token);

    internal Task<MerchantSellUi> ReadSaleWindowAsync(CancellationToken token, bool readSlots = true) =>
        ReadTradePreparationAsync((readSlots ? Merchant : MerchantCursor).Name, () => ReadMerchantAsync(token, readSlots), token);

    internal Task<PublishedWowSnapshot<MerchantSellUi>> ReadSaleSlotsAsync(SkillGameSession session,
        WowSnapshotStamp? after, CancellationToken token) =>
        ReadTradePreparationAsync(Merchant.Name, async () =>
            await ReadPublishedAsync(Merchant, token, after: after, expectedSession: session).ConfigureAwait(false)
                ?? throw new InvalidOperationException("读取出售格位时游戏会话已变化。"), token);

    // The service deadline applies to each read, not to all retries combined.
    private Task<T?> ReadServiceAsync<T>(Channel<T> channel, Func<CancellationToken, Task<T>> read,
        CancellationToken token) where T : class =>
        ReadTradePreparationAsync(channel.Name, async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try { return await read(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                return null;
            }
        }, token);

    internal Task<QuiverArrowStock?> ReadPurchaseStockAsync(CancellationToken token) =>
        ReadServiceAsync(QuiverArrows, ReadQuiverArrowStockAsync, token);

    internal Task<CarriedArrowStock?> ReadPurchaseCarriedAsync(CancellationToken token) =>
        ReadServiceAsync(CarriedArrows, ReadCarriedArrowsAsync, token);

    internal Task<MerchantSellUi?> ReadPurchaseShopAsync(CancellationToken token) =>
        ReadServiceAsync(MerchantShop, ReadMerchantServicesAsync, token);

    internal Task<MerchantSellUi?> ReadRepairWindowAsync(CancellationToken token) =>
        ReadServiceAsync(MerchantRepair, ReadMerchantRepairAsync, token);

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

    internal Task<MerchantSellUi> ReadMerchantServicesAsync(CancellationToken token) =>
        ReadAsync(MerchantShop, token);

    internal Task<MerchantSellUi> ReadMerchantRepairAsync(CancellationToken token) =>
        ReadAsync(MerchantRepair, token);

    internal async Task<Guid?> TryMerchantInteractionAsync(HuntWorld expected, CleanupNpcBinding binding,
        Func<string, CancellationToken, Task<bool>> press, CancellationToken token, Guid? retryTarget = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (HasPendingTrade() || _uiReloadInProgress) return null;
            if (retryTarget is not null)
            {
                if (!_blockages.TryGetValue(MerchantCursor.Name, out var fault) ||
                    fault.Count < 2 || _accountClock.GetElapsedTime(fault.Last) > WaitGap ||
                    !SafeUiRecovery(expected.Session, fault.Generation, token)) return null;
            }
            var target = CaptureComplete(MerchantInteractionTarget, token);
            var ui = CaptureComplete(MerchantCursor, token);
            if (target is not { Alive: true } || target.Session != expected.Session || HasPendingTrade() ||
                ui is null || ui.Session != expected.Session ||
                ui.BlockingPopup || ui.Held != MerchantCursorItem.Empty) return null;
            if (retryTarget is { } original)
            {
                if (target.Target != original || !target.CanInteractWith(binding)) return null;
                if (ui.Merchant == original) return original;
                if (ui.Merchant != Guid.Empty) return null;
                logger.Info("recovery.service_retry", new Dictionary<string, object?>
                    { ["strategy"] = "Merchant", ["processId"] = expected.Session.ProcessId, ["entryId"] = binding.EntryId });
            }
            if (ui.Merchant != Guid.Empty) return null;
            if (target.CanInteractWith(binding))
            {
                // Once a press is sent, confirm the opened window even if the input acknowledgement is lost.
                await press(HuntWorld.InteractionKey, token).ConfigureAwait(false);
                return target.Target;
            }
            if (binding.Position is { } point && expected.Session.Map == binding.MapId &&
                PathRecordingBuffer.Distance(target.Position, point) <= MerchantInteraction.Reach &&
                CaptureMerchantFriendlyTarget(expected.Session, token) is { SelectFriendlyKey: { } select } selecting &&
                PathRecordingBuffer.Distance(selecting.Position, point) <= MerchantInteraction.Reach &&
                !selecting.CanInteractWith(binding))
                await press(select, token).ConfigureAwait(false);
            return null;
        }
        finally { _gate.Release(); }
    }

    private MerchantInteraction? CaptureMerchantFriendlyTarget(SkillGameSession session, CancellationToken token)
    {
        var target = CaptureInputPublication(MerchantFriendlyTarget, token, default, out var fields)?.Value;
        return fields.SelectKey && target is { Alive: true } && target.Session == session ? target : null;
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

    internal Func<BagFilterSettings, BagFilterSettings>? ReadBagRules { get; init; }
    internal BagFilterSettings CurrentRules(BagFilterSettings filter) => ReadBagRules?.Invoke(filter) ?? filter;

    internal async Task<MerchantSellUi?> OpenJunkPromptAsync(MerchantSellUi expected, Rectangle target,
        Func<CancellationToken, Task> dispatch, CancellationToken token, BagFilterSettings? filter = null)
    {
        WowSnapshotStamp before;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (CurrentRules(filter ?? new()).AllAuction || HasPendingTrade() || !CanClick(MerchantJunk, expected, target, c => c.SellJunk, token)) return null;
            before = PublicationBoundary(MerchantJunk);
            await dispatch(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        do
        {
            var update = await ReadPublishedAsync(MerchantJunk, token, after: before, expectedSession: expected.Session)
                .ConfigureAwait(false);
            if (update is null || !SameMerchant(expected, update.Value)) return null;
            if (update.Value.BlockingPopup) return update.Value.ConfirmJunk.IsEmpty ? null : update.Value;
            before = update.Stamp;
            await Task.Delay(60, token).ConfigureAwait(false);
        } while (true);
    }

    internal async Task<BagItem[]?> TrySellJunkAsync(MerchantSellUi expected, Rectangle target,
        Func<CancellationToken, Task> dispatch, CancellationToken token, BagFilterSettings? filter = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var inventory = CapturePublication(Inventory, token, requireComplete: true);
            if (inventory is null || _session != expected.Session || HasPendingTrade()) return null;
            var junk = inventory.Value.Items.Where(item => item.Quality == ItemQuality.Poor &&
                item.HasNoVendorValue == false).ToArray();
            var prompt = CaptureComplete(MerchantJunk, token);
            if (CurrentRules(filter ?? new()).AllAuction || junk.Length == 0 || target.IsEmpty || expected.ConfirmJunk != target ||
                !SameMerchant(expected, prompt) || prompt is not { BlockingPopup: true, Held: MerchantCursorItem.Empty } ||
                prompt.ConfirmJunk != target || !target.Contains(prompt.Cursor.Position) ||
                inventory.Stamp.Generation != _publicationGeneration) return null;
            token.ThrowIfCancellationRequested();
            var trace = new TradeTrace("maintenance.sale", expected.Session, Inventory, inventory.Stamp,
                junk[0], quantity: (uint)junk.Length, merchant: expected.EntryId);
            _pendingSale = new(trace, junk[0], junk);
            await DispatchTradeAsync(trace, dispatch, token).ConfigureAwait(false);
            return junk;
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
            var items = CaptureInputPublication(Inventory, token, new(ItemId: item.Id), out var fields)?.Value;
            var current = items?.Items.SingleOrDefault(value => value.Id == item.Id);
            blocked = current switch
            {
                _ when _session != expected.Session => "session_changed",
                _ when _pendingSale is not null => "previous_sale_pending",
                _ when HasPendingTrade() => "previous_trade_pending",
                _ when items is null => "inventory_unavailable",
                null => "item_missing",
                _ when (current with { IsEquipment = item.IsEquipment }) != item => "item_changed",
                _ when !fields.ItemDetails || !fields.ItemPrice => "item_details_unverified",
                // Keep named sale rules usable when the current classification cannot be confirmed.
                _ when !CurrentRules(filter).CanSell(current with { IsEquipment = fields.ItemEquipment ? current.IsEquipment : null }) =>
                    "sale_rule_rejected",
                _ => null
            };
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
            var submitted = PublicationBoundary(TransactionItem, item.Id);
            var trace = new TradeTrace("maintenance.sale", expected.Session, TransactionItem, submitted, item,
                quantity: item.Quantity, merchant: expected.EntryId);
            _pendingSale = new(trace, item);
            await DispatchTradeAsync(trace, dispatch, token).ConfigureAwait(false);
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

    internal static bool SameMerchant(MerchantSellUi expected, MerchantSellUi? current) =>
        current is not null && expected.Merchant != Guid.Empty && current.Session == expected.Session && current.Merchant == expected.Merchant;

    internal Task<RepairInventory?> ReadRepairInventoryAsync(CancellationToken token) =>
        ReadServiceAsync(RepairItems, ct => ReadAsync(RepairItems, ct), token);

    internal async Task<PublishedWowSnapshot<RepairInventory>?> TryRepairAllAsync(MerchantSellUi expected, Rectangle target,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        string? blocked = null;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var baseline = CapturePublication(RepairItems, token, requireComplete: true);
            blocked = baseline switch
            {
                _ when _session != expected.Session => "session_changed",
                _ when _pendingRepair is not null => "previous_repair_pending",
                _ when HasPendingTrade() => "previous_trade_pending",
                null => "durability_unverified",
                _ when !baseline.Value.Damaged.Any() => "nothing_damaged",
                _ when !CanClick(MerchantRepair, expected, target, controls => controls.RepairAll, token) => "repair_button_or_cursor_unverified",
                _ when baseline.Stamp.Generation != _publicationGeneration => "session_changed",
                _ => null
            };
            if (blocked is not null || baseline is null) return null;
            var damaged = baseline.Value.Damaged.ToArray();
            var trace = new TradeTrace("maintenance.repair", expected.Session, RepairResult,
                PublicationBoundary(RepairResult, Guid.NewGuid()), merchant: expected.EntryId, damaged: damaged.Length);
            _pendingRepair = new(trace, damaged, damaged.Select(item => item.Id).ToHashSet());
            await DispatchTradeAsync(trace, dispatch, token).ConfigureAwait(false);
            return baseline;
        }
        finally
        {
            _gate.Release();
            if (blocked is not null) logger.Info("maintenance.repair.not_submitted", new Dictionary<string, object?>
                { ["processId"] = expected.Session.ProcessId, ["merchantEntryId"] = expected.EntryId, ["reason"] = blocked });
        }
    }

    internal async Task<ArrowPurchaseAttempt?> TryBuyArrowsAsync(MerchantSellUi expected, MerchantArrowButton button,
        Func<CancellationToken, Task> dispatch, CancellationToken token, bool limitStarterStock = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (button.Offer.EntryId == 7005) return null;
            var carried = limitStarterStock ? CaptureComplete(CarriedArrows, token) : null;
            if (limitStarterStock && (carried is not { CanBuyStarterBundle: true } || carried.Session != expected.Session))
                return Reject("starter_stock");
            var baseline = carried?.Quiver ?? CaptureComplete(QuiverArrows, token);
            var generation = _publicationGeneration;
            if (baseline is null) return Reject("quiver_unverified");
            if (_session != expected.Session) return Reject("session_changed");
            if (_pendingArrowPurchase is not null) return Reject("previous_purchase_pending");
            if (HasPendingTrade()) return Reject("previous_trade_pending");
            if (!baseline.Accepts(button.Offer.EntryId)) return Reject("weapon_ammo_mismatch");
            if (baseline.FreeSlots == 0) return Reject("quiver_no_free_slots");
            if (!CanClick(MerchantShop, expected, button.Bounds,
                    controls => controls.ArrowButtons.Contains(button) ? button.Bounds : Rectangle.Empty, token))
                return Reject("shop_button_or_cursor_unverified");
            var wallet = CaptureComplete(Wallet, token);
            if (wallet is null || wallet.Session != expected.Session || generation != _publicationGeneration)
                return Reject("wallet_or_session_unverified");
            if (wallet.Copper < (ulong)button.Offer.Copper) return new(baseline, wallet.Copper, Submitted: null);
            var submitted = PublicationBoundary(QuiverArrows);
            var purchase = new PendingArrowPurchase(expected.Session, expected.EntryId, button.Offer, baseline, submitted, Environment.TickCount64);
            // A cancelled input call may already have delivered the click.
            _pendingArrowPurchase = purchase;
            TradeStore?.Save(TradeKey(expected.Session.Player), new TradeIntent(expected.Session.Player,
                Offer: button.Offer, Before: baseline, Merchant: expected.EntryId));
            try
            {
                await dispatch(token).ConfigureAwait(false);
            }
            catch
            {
                logger.Warn("maintenance.arrows.dispatch_unverified", ArrowPurchaseFields(purchase));
                throw;
            }
            logger.Info("maintenance.arrows.submitted", ArrowPurchaseFields(purchase));
            return new(baseline, wallet.Copper, submitted);
        }
        finally { _gate.Release(); }

        ArrowPurchaseAttempt? Reject(string reason)
        {
            logger.Warn("maintenance.arrows.not_submitted", new Dictionary<string, object?>
            {
                ["processId"] = expected.Session.ProcessId, ["merchantEntryId"] = expected.EntryId,
                ["entryId"] = button.Offer.EntryId, ["copper"] = button.Offer.Copper, ["reason"] = reason
            });
            return null;
        }
    }

    internal async Task<WowSnapshotStamp?> TryChangeMerchantPageAsync(MerchantSellUi expected, MerchantPageAction action, Rectangle target,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var channel = expected.KnifeOnly ? KnifeShop : MerchantShop;
            if (!CanClick(channel, expected, target, controls => PageButton(controls, action), token)) return null;
            var submitted = PublicationBoundary(channel);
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
        ConfirmMerchantChangeAsync(expected, expected.KnifeOnly ? KnifeShop : MerchantShop, submitted, ui => SameMerchant(expected, ui) && !ui.BlockingPopup &&
            ui.Controls is { Tab: 1 } controls &&
            (action == MerchantPageAction.Shop || controls.Page ==
                expected.Controls!.Page + (action == MerchantPageAction.Previous ? -1 : 1)), token);

    internal async Task<ArrowPurchaseConfirmation?> ConfirmPendingArrowPurchaseAsync(CancellationToken token,
        Func<CancellationToken, Task>? checkTrading = null, bool wait = true)
    {
        if (Volatile.Read(ref _pendingArrowPurchase) is not { } purchase) return null;
        return await ConfirmMerchantAsync(purchase, "maintenance.arrows", wait,
            ct => ConfirmArrowsAsync(purchase, ct, checkTrading, wait), token).ConfigureAwait(false)
            ?? new ArrowPurchaseConfirmation(null);
    }

    private async Task<ArrowPurchaseConfirmation?> ConfirmArrowsAsync(PendingArrowPurchase purchase, CancellationToken token,
        Func<CancellationToken, Task>? checkTrading, bool wait)
    {
        var required = purchase.Baseline.QuantityOf(purchase.Offer.EntryId) + QuiverArrowStock.StackSize;
        var nextReport = Environment.TickCount64 + ArrowConfirmationProgressMs;
        var nextSafetyCheck = Environment.TickCount64 + ArrowConfirmationSafetyCheckMs;
        long? noIncreaseSince = null;
        PublishedWowSnapshot<QuiverArrowStock>? last = null;
        var captures = 0;
        var missedCaptures = 0;
        var captureMs = 0L;
        ReadTrace? read = null;
        var stage = "poll";
        try
        {
            while (true)
            {
                stage = "poll";
                read = new ReadTrace(QuiverArrows.Name, Guid.Empty, purchase.Stamp);
                var result = await ReadOnceAsync(QuiverArrows, Guid.Empty, Poll, token, confirmation: read)
                    .ConfigureAwait(false);
                if (result is not null || !wait) return result;

                ArrowPurchaseConfirmation? Poll()
                {
                    if (_pendingArrowPurchase != purchase) return Finish("purchase_no_longer_pending");
                    var started = Environment.TickCount64;
                    var current = CapturePublication(QuiverArrows, token, requireComplete: true);
                    token.ThrowIfCancellationRequested();
                    var now = Environment.TickCount64;
                    captureMs += now - started;
                    captures++;
                    if (_publicationGeneration != purchase.Stamp.Generation) return Finish("session_changed");
                    if (current is null || !current.Stamp.IsAfter(purchase.Stamp))
                    {
                        // Only a run of valid post-click observations can establish no increase.
                        missedCaptures++;
                        noIncreaseSince = null;
                    }
                    else
                    {
                        last = current;
                        if (current.Value.QuantityOf(purchase.Offer.EntryId) >= required)
                            return Finish("confirmed", current.Value);
                        noIncreaseSince ??= now;
                        if (TradeStore is null && now - noIncreaseSince >= ArrowConfirmationNoIncreaseMs) return Finish("no_confirmed_increase");
                    }
                    return null;
                }

                var elapsedAt = Environment.TickCount64;
                if (elapsedAt >= nextReport)
                {
                    logger.Warn("maintenance.arrows.confirmation_waiting", ConfirmationFields("awaiting_quiver_increase"));
                    nextReport = elapsedAt + ArrowConfirmationProgressMs;
                }
                if (checkTrading is not null && elapsedAt >= nextSafetyCheck)
                {
                    stage = "safety_check";
                    await checkTrading(token).ConfigureAwait(false);
                    nextSafetyCheck = Environment.TickCount64 + ArrowConfirmationSafetyCheckMs;
                }
                stage = "retry_delay";
                await Task.Delay(ArrowConfirmationIntervalMs, token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or MerchantTradingPausedException)
        {
            logger.Warn("maintenance.arrows.confirmation_wait_paused", ConfirmationFields(
                error is MerchantTradingPausedException ? "trading_paused" : "wait_cancelled"));
            throw;
        }

        ArrowPurchaseConfirmation Finish(string outcome, QuiverArrowStock? stock = null)
        {
            if (stock is not null) TradeStore?.Clear(TradeKey(purchase.Session.Player));
            if (_pendingArrowPurchase == purchase) _pendingArrowPurchase = null;
            if (stock is not null) TradeConfirmed?.Invoke();
            logger.Info("maintenance.arrows.confirmation_finished", ConfirmationFields(outcome));
            return new(stock);
        }

        Dictionary<string, object?> ConfirmationFields(string outcome)
        {
            var fields = ArrowPurchaseFields(purchase);
            fields["readId"] = read?.Id;
            fields["confirmationStage"] = stage;
            fields["outcome"] = outcome;
            fields["snapshotVersion"] = last?.Stamp.Version;
            fields["observedItemQuantity"] = last?.Value.QuantityOf(purchase.Offer.EntryId);
            fields["observedQuiverQuantity"] = last?.Value.Quantity;
            fields["captures"] = captures;
            fields["missedCaptures"] = missedCaptures;
            fields["captureMs"] = captureMs;
            return fields;
        }
    }

    private static Dictionary<string, object?> ArrowPurchaseFields(PendingArrowPurchase purchase) => new()
    {
        ["processId"] = purchase.Session.ProcessId, ["merchantEntryId"] = purchase.MerchantEntryId,
        ["entryId"] = purchase.Offer.EntryId, ["copper"] = purchase.Offer.Copper,
        ["channel"] = purchase.Stamp.Channel, ["sessionGeneration"] = purchase.Stamp.Generation,
        ["submittedVersion"] = purchase.Stamp.Version, ["before"] = purchase.Baseline.Quantity,
        ["beforeItemQuantity"] = purchase.Baseline.QuantityOf(purchase.Offer.EntryId),
        ["expectedItemQuantity"] = purchase.Baseline.QuantityOf(purchase.Offer.EntryId) + QuiverArrowStock.StackSize,
        ["freeSlots"] = purchase.Baseline.FreeSlots, ["elapsedMs"] = Environment.TickCount64 - purchase.SubmittedAt
    };

    private sealed record PendingArrowPurchase(SkillGameSession Session, uint MerchantEntryId, MerchantArrowOffer Offer,
        QuiverArrowStock Baseline, WowSnapshotStamp Stamp, long SubmittedAt);

    private bool CanClick(Channel<MerchantSellUi> channel, MerchantSellUi expected, Rectangle target,
        Func<MerchantControls, Rectangle> select, CancellationToken token)
    {
        var ui = CaptureComplete(channel, token);
        return SameMerchant(expected, ui) && !ui!.BlockingPopup && ui.Held == MerchantCursorItem.Empty && ui.Controls is { } controls &&
            expected.Controls is { } previous && controls.Tab == previous.Tab && controls.Page == previous.Page &&
            !target.IsEmpty && target == select(controls) && target.Contains(ui.Cursor.Position);
    }

    private T? CaptureComplete<T>(Channel<T> channel, CancellationToken token) where T : class =>
        Capture(channel, token, requireComplete: true);

    private async Task<T?> ConfirmMerchantChangeAsync<T>(MerchantSellUi expected, Channel<T> channel, WowSnapshotStamp submitted,
        Func<T, bool> confirmed, CancellationToken token, bool requireComplete = true) where T : class
    {
        while (true)
        {
            var (valid, update) = await ReadOnceAsync(channel, submitted.Partition, Poll, token,
                confirmation: new ReadTrace(channel.Name, submitted.Partition, submitted)).ConfigureAwait(false);
            if (!valid) return null;
            if (update is not null && confirmed(update)) return update;
            await Task.Delay(80, token).ConfigureAwait(false);
        }

        (bool Valid, T? Update) Poll()
        {
            var ui = CaptureComplete(MerchantCursor, token);
            if (_publicationGeneration != submitted.Generation) return (false, null);
            if (ui is null) return (true, null);
            if (!SameMerchant(expected, ui) || ui.BlockingPopup) return (false, null);
            var update = CaptureAfter(channel, submitted, token, requireComplete);
            return (_publicationGeneration == submitted.Generation, update);
        }
    }
}

internal enum MerchantPageAction { Shop, Previous, Next }

internal sealed record ArrowPurchaseAttempt(QuiverArrowStock Baseline, ulong Copper, WowSnapshotStamp? Submitted);
internal sealed record ArrowPurchaseConfirmation(QuiverArrowStock? Stock);
