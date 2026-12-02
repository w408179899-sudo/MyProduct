using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale
{
    private static async Task<MerchantSaleResult> MaintainAsync(MerchantSellUi merchant, MerchantSaleResult result,
        WowSkillSnapshotProvider snapshots, IKeyboardInput input, IAppLogger logger, MerchantServices services,
        Func<CancellationToken, Task<bool>>? keepTrading, CancellationToken token)
    {
        var ui = await snapshots.ReadMerchantServicesAsync(token).ConfigureAwait(false);
        if (!CurrentMerchant(merchant, ui))
            return result with { Repair = RepairOutcome.Interrupted, Arrows = ArrowSupplyOutcome.Interrupted };

        var repair = services.HasFlag(MerchantServices.Repair)
            ? await RepairAsync(ui, snapshots, input, keepTrading, token).ConfigureAwait(false) : RepairOutcome.Skipped;
        result = result with { Repair = repair };
        if (repair != RepairOutcome.Skipped)
            logger.Info("maintenance.repair.result", new Dictionary<string, object?> { ["outcome"] = repair.ToString() });
        if (repair is RepairOutcome.Interrupted or RepairOutcome.Unconfirmed || !services.HasFlag(MerchantServices.Arrows))
            return result;

        var stock = await snapshots.ReadQuiverArrowStockAsync(token).ConfigureAwait(false);
        if (stock.SlotCount == 0) return result;
        var purchases = 0;
        if (stock.Quantity == stock.Capacity)
            return result with { Quiver = stock, Arrows = ArrowSupplyOutcome.Full };
        var bags = await snapshots.ReadBagInventoryAsync(token).ConfigureAwait(false);
        ui = await snapshots.ReadMerchantServicesAsync(token).ConfigureAwait(false);
        if (!CurrentMerchant(merchant, ui)) return Finish(ArrowSupplyOutcome.Interrupted);
        if (ui.Controls is { Tab: 2 })
        {
            var shop = await ChangePageAsync(ui, MerchantPageAction.Shop, snapshots, input, token).ConfigureAwait(false);
            if (shop is null) return Finish(ArrowSupplyOutcome.Interrupted);
            ui = shop;
        }

        HashSet<MerchantArrowOffer> hiddenOffers = [];
        while (CurrentMerchant(merchant, ui) && ui.Controls is { Tab: 1 } controls)
        {
            if (stock.Quantity == stock.Capacity) return Finish(ArrowSupplyOutcome.Full);
            var transfer = (from stack in stock.Stacks
                            where stack.Quantity < QuiverArrowStock.StackSize
                            from item in bags.Items
                            where item.EntryId == stack.EntryId
                            select new MerchantArrowTransfer(item, stack)).FirstOrDefault();
            if (transfer is not null)
            {
                await CheckTradingAsync(keepTrading, token).ConfigureAwait(false);
                var moved = await TopOffArrowStackAsync(ui, transfer, snapshots, input, token).ConfigureAwait(false);
                if (moved is null) return Finish(ArrowSupplyOutcome.Interrupted);
                stock = moved.Quiver;
                bags = moved.Bags;
                continue;
            }
            var offer = controls.ArrowOffers.Where(offer => stock.SpaceFor(offer.EntryId) > 0 && !hiddenOffers.Contains(offer))
                .OrderByDescending(offer => stock.QuantityOf(offer.EntryId))
                .ThenByDescending(offer => stock.SpaceFor(offer.EntryId))
                .ThenBy(offer => offer.Copper)
                .FirstOrDefault();
            if (offer is null) return Finish(ArrowSupplyOutcome.NoOffer);

            var located = await FindArrowButtonAsync(ui, offer, snapshots, input, token).ConfigureAwait(false);
            if (located.Ui is null) return Finish(ArrowSupplyOutcome.Interrupted);
            ui = located.Ui;
            if (located.Button is not { } button)
            {
                hiddenOffers.Add(offer);
                continue;
            }
            await MoveToMerchantControlAsync(ui, button.Bounds, snapshots, input, token).ConfigureAwait(false);
            await CheckTradingAsync(keepTrading, token).ConfigureAwait(false);
            var baseline = await snapshots.TryBuyArrowsAsync(ui, button,
                cancellation => ClickAsync(input, InputMouseButton.Right, cancellation), token).ConfigureAwait(false);
            if (baseline is null) return Finish(ArrowSupplyOutcome.Interrupted);
            var after = await ConfirmAsync(cancellation =>
                snapshots.ConfirmArrowPurchaseAsync(ui, offer.EntryId, baseline, cancellation), token).ConfigureAwait(false);
            logger.Info(after is null ? "maintenance.arrows.unconfirmed" : "maintenance.arrows.confirmed",
                new Dictionary<string, object?>
                {
                    ["entryId"] = offer.EntryId, ["before"] = baseline.Quiver.Quantity, ["after"] = after?.Quiver.Quantity,
                    ["capacity"] = baseline.Quiver.Capacity, ["purchased"] = after is null ? null : QuiverArrowStock.StackSize,
                    ["copper"] = offer.Copper
                });
            if (after is null) return Finish(ArrowSupplyOutcome.Unconfirmed);
            purchases++;
            stock = after.Quiver;
            bags = after.Bags;
            if (stock.Quantity == stock.Capacity) return Finish(ArrowSupplyOutcome.Full);
            ui = await snapshots.ReadMerchantServicesAsync(token).ConfigureAwait(false);
        }
        return Finish(ArrowSupplyOutcome.Interrupted);

        MerchantSaleResult Finish(ArrowSupplyOutcome outcome) =>
            result with { Quiver = stock, ArrowPurchases = purchases, Arrows = outcome };
    }

    private static async Task<MerchantArrowStock?> TopOffArrowStackAsync(MerchantSellUi merchant, MerchantArrowTransfer transfer,
        WowSkillSnapshotProvider snapshots, IKeyboardInput input, CancellationToken token)
    {
        var origin = (transfer.Source.Bag, transfer.Source.Slot);
        var target = (transfer.Target.Bag, transfer.Target.Slot);
        var ui = await snapshots.ReadMerchantAsync(token).ConfigureAwait(false);
        if (!CurrentMerchant(merchant, ui) || ui.Held != MerchantCursorItem.Empty) return null;
        for (var toggle = 0; !BothSlotsVisible(ui) && toggle < 2; toggle++)
        {
            var hadOpenBags = ui.Slots.Length != 0;
            var opened = await input.PressKeyAsync("Shift+B", TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
            if (!opened.Success) return null;
            ui = await ConfirmAsync(async cancellation =>
            {
                while (true)
                {
                    var recovered = await snapshots.ReadMerchantAsync(cancellation).ConfigureAwait(false);
                    if (!CurrentMerchant(merchant, recovered) || recovered.Held != MerchantCursorItem.Empty) return null;
                    if (BothSlotsVisible(recovered) || hadOpenBags && recovered.Slots.Length == 0) return recovered;
                    await Task.Delay(80, cancellation).ConfigureAwait(false);
                }
            }, token).ConfigureAwait(false);
            if (ui is null) return null;
        }

        if (!BothSlotsVisible(ui) || !await ClickSlotAsync(origin, ArrowTransferStep.PickUp).ConfigureAwait(false)) return null;
        var pickedUp = await ConfirmAsync(cancellation =>
            snapshots.ConfirmArrowMoveAsync(merchant, transfer, ArrowTransferStep.PickUp, cancellation), token).ConfigureAwait(false);
        if (pickedUp is null) return null;

        var merged = await ClickSlotAsync(target, ArrowTransferStep.Merge).ConfigureAwait(false)
            ? await ConfirmAsync(cancellation =>
                snapshots.ConfirmArrowMoveAsync(merchant, transfer, ArrowTransferStep.Merge, cancellation), token).ConfigureAwait(false)
            : null;
        if (merged is { Held: MerchantCursorItem.Empty }) return merged.Stock;

        if (!await ClickSlotAsync(origin, ArrowTransferStep.PutBack).ConfigureAwait(false) || merged is null)
            return null;
        return (await ConfirmAsync(cancellation =>
            snapshots.ConfirmArrowMoveAsync(merchant, transfer, ArrowTransferStep.PutBack, cancellation), token).ConfigureAwait(false))?.Stock;

        bool BothSlotsVisible(MerchantSellUi current) =>
            current.Slots.Any(slot => (slot.Bag, slot.Slot) == origin && slot.Quantity == transfer.Source.Quantity) &&
            current.Slots.Any(slot => (slot.Bag, slot.Slot) == target && slot.Quantity == transfer.Target.Quantity);

        async Task<bool> ClickSlotAsync((int Bag, int Slot) position, ArrowTransferStep step)
        {
            var current = await snapshots.ReadMerchantAsync(token).ConfigureAwait(false);
            if (!CurrentMerchant(merchant, current)) return false;
            var slot = current.Slots.SingleOrDefault(slot => (slot.Bag, slot.Slot) == position);
            if (slot is null) return false;
            await MoveToMerchantControlAsync(merchant, slot.Bounds, snapshots, input, token).ConfigureAwait(false);
            var dragPixels = step == ArrowTransferStep.PickUp ? Math.Clamp((slot.Bounds.Width - 8) / 2, 1, 12) : 0;
            return await snapshots.TryMoveArrowsAsync(merchant, slot, transfer, step,
                cancellation => ClickAsync(input, InputMouseButton.Left, cancellation, dragPixels), token)
                .ConfigureAwait(false);
        }
    }

    private static async Task<RepairOutcome> RepairAsync(MerchantSellUi ui, WowSkillSnapshotProvider snapshots,
        IKeyboardInput input, Func<CancellationToken, Task<bool>>? keepTrading, CancellationToken token)
    {
        if (ui.Controls is not { RepairAll.IsEmpty: false } controls ||
            !(await snapshots.ReadRepairInventoryAsync(token).ConfigureAwait(false)).Damaged.Any())
            return RepairOutcome.Skipped;

        await MoveToMerchantControlAsync(ui, controls.RepairAll, snapshots, input, token).ConfigureAwait(false);
        await CheckTradingAsync(keepTrading, token).ConfigureAwait(false);
        var baseline = await snapshots.TryRepairAllAsync(ui, controls.RepairAll,
            cancellation => ClickAsync(input, InputMouseButton.Left, cancellation), token).ConfigureAwait(false);
        if (baseline is null) return RepairOutcome.Interrupted;
        return await ConfirmAsync(cancellation => snapshots.ConfirmRepairAsync(ui, baseline, cancellation), token).ConfigureAwait(false)
            ? RepairOutcome.Repaired : RepairOutcome.Unconfirmed;
    }

    private static async Task<(MerchantSellUi? Ui, MerchantArrowButton? Button)> FindArrowButtonAsync(MerchantSellUi ui,
        MerchantArrowOffer offer, WowSkillSnapshotProvider snapshots, IKeyboardInput input, CancellationToken token)
    {
        var direction = MerchantPageAction.Previous;
        while (ui.Controls is { Tab: 1 } controls)
        {
            var button = controls.ArrowButtons.FirstOrDefault(button => button.Offer == offer);
            if (button is not null || !controls.ArrowOffers.Contains(offer)) return (ui, button);
            if (controls.Previous.IsEmpty) direction = MerchantPageAction.Next;
            if (WowSkillSnapshotProvider.PageButton(controls, direction).IsEmpty) return (ui, null);
            var page = await ChangePageAsync(ui, direction, snapshots, input, token).ConfigureAwait(false);
            if (page is null) break;
            ui = page;
        }
        return (null, null);
    }

    private static async Task<MerchantSellUi?> ChangePageAsync(MerchantSellUi ui, MerchantPageAction action,
        WowSkillSnapshotProvider snapshots, IKeyboardInput input, CancellationToken token)
    {
        var target = WowSkillSnapshotProvider.PageButton(ui.Controls!, action);
        if (target.IsEmpty) return null;
        await MoveToMerchantControlAsync(ui, target, snapshots, input, token).ConfigureAwait(false);
        if (!await snapshots.TryChangeMerchantPageAsync(ui, action, target,
            cancellation => ClickAsync(input, InputMouseButton.Left, cancellation), token).ConfigureAwait(false))
            return null;
        return await ConfirmAsync(cancellation => snapshots.ConfirmMerchantPageAsync(ui, action, cancellation), token).ConfigureAwait(false);
    }

    private static async Task<T?> ConfirmAsync<T>(Func<CancellationToken, Task<T>> confirm, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await confirm(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { return default; }
    }
}
