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
        if (stock.FreeSlots == 0) return FinishStocked();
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
            var offer = controls.ArrowOffers.Where(offer => !hiddenOffers.Contains(offer))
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
                    ["entryId"] = offer.EntryId, ["before"] = baseline.Quantity, ["after"] = after?.Quantity,
                    ["capacity"] = baseline.Capacity, ["purchased"] = after is null ? null : QuiverArrowStock.StackSize,
                    ["copper"] = offer.Copper
                });
            if (after is null) return Finish(ArrowSupplyOutcome.Unconfirmed);
            purchases++;
            stock = after;
            if (stock.FreeSlots == 0) return FinishStocked();
            ui = await snapshots.ReadMerchantServicesAsync(token).ConfigureAwait(false);
        }
        return Finish(ArrowSupplyOutcome.Interrupted);

        MerchantSaleResult Finish(ArrowSupplyOutcome outcome) =>
            result with { Quiver = stock, ArrowPurchases = purchases, Arrows = outcome };

        MerchantSaleResult FinishStocked() =>
            Finish(stock.Quantity == stock.Capacity ? ArrowSupplyOutcome.Full : ArrowSupplyOutcome.NoFreeSlots);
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
