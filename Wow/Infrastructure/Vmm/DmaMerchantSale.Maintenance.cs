using System.Diagnostics;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale
{
    private static async Task<MerchantSaleResult> MaintainAsync(MerchantSellUi merchant, MerchantSaleResult result,
        WowSkillSnapshotProvider snapshots, IKeyboardInput input, IAppLogger logger, MerchantServices services,
        Func<CancellationToken, Task<bool>>? keepTrading, bool limitStarterStock, PointMouseMovementMode pointMouseMovement,
        CancellationToken token, Action<string>? reportActivity)
    {
        if (services.HasFlag(MerchantServices.Repair))
        {
            reportActivity?.Invoke("修理装备");
            var resumedRepair = await snapshots.ConfirmPendingRepairAsync(token, RecheckTradingAsync).ConfigureAwait(false);
            var repair = resumedRepair switch
            {
                true => RepairOutcome.Repaired,
                false => RepairOutcome.Unconfirmed,
                _ => await RepairAtMerchantAsync().ConfigureAwait(false)
            };
            result = result with { Repair = repair };
            if (repair != RepairOutcome.Skipped)
                logger.Info("maintenance.repair.result", new Dictionary<string, object?> { ["outcome"] = repair.ToString() });
            if (repair is RepairOutcome.Interrupted or RepairOutcome.Unconfirmed) return result;
        }
        if (!services.HasFlag(MerchantServices.Arrows))
            return result;

        reportActivity?.Invoke("补充箭矢");
        var arrowServiceStarted = Stopwatch.GetTimestamp();
        var purchases = 0;
        int? lowestPriceCopper = null;
        var resumed = await snapshots.ConfirmPendingArrowPurchaseAsync(token, RecheckTradingAsync).ConfigureAwait(false);
        var stock = resumed?.Stock;
        if (resumed is { Stock: null }) return Finish(ArrowSupplyOutcome.Unconfirmed);
        stock ??= await snapshots.ReadPurchaseStockAsync(token).ConfigureAwait(false);
        if (stock is null) return Finish(ArrowSupplyOutcome.Unavailable, "quiver_read");
        if (stock.SlotCount == 0) return result;
        if (stock.FreeSlots == 0) return FinishStocked(stock);
        var ui = await ReadShopAsync().ConfigureAwait(false);
        if (ui is null) return Finish(ArrowSupplyOutcome.Unavailable, "shop_read");
        if (!CurrentMerchant(merchant, ui)) return Finish(ArrowSupplyOutcome.Interrupted);
        if (ui.Controls is { Tab: 2 })
        {
            var shop = await ChangePageAsync(ui, MerchantPageAction.Shop, snapshots, input, pointMouseMovement, token).ConfigureAwait(false);
            if (shop is null) return Finish(ArrowSupplyOutcome.Interrupted);
            ui = shop;
        }

        HashSet<MerchantArrowOffer> hiddenOffers = [];
        HashSet<MerchantArrowOffer> unaffordableOffers = [];
        while (CurrentMerchant(merchant, ui) && ui.Controls is { Tab: 1 } controls)
        {
            lowestPriceCopper = controls.ArrowOffers.Where(o => stock.Accepts(o.EntryId)).Select(offer => (int?)offer.Copper).Min();
            if (limitStarterStock)
            {
                var carried = await snapshots.ReadPurchaseCarriedAsync(token).ConfigureAwait(false);
                if (carried is null) return Finish(ArrowSupplyOutcome.Unavailable, "carried_arrows_read");
                if (carried.Session != merchant.Session) return Finish(ArrowSupplyOutcome.Interrupted);
                if (stock.ForGun != carried.Quiver.ForGun) return Finish(ArrowSupplyOutcome.Interrupted);
                stock = carried.Quiver;
                if (!carried.CanBuyStarterBundle) return Finish(ArrowSupplyOutcome.StockLimitReached);
                if (stock.FreeSlots == 0) return FinishStocked(stock);
            }
            var offer = controls.ArrowOffers.Where(offer => stock.Accepts(offer.EntryId) && !hiddenOffers.Contains(offer) && !unaffordableOffers.Contains(offer))
                .OrderByDescending(offer => stock.QuantityOf(offer.EntryId))
                .ThenByDescending(offer => stock.SpaceFor(offer.EntryId))
                .ThenBy(offer => offer.Copper)
                .FirstOrDefault();
            if (offer is null) return Finish(controls.ArrowOffers.Any(unaffordableOffers.Contains)
                ? ArrowSupplyOutcome.InsufficientFunds : ArrowSupplyOutcome.NoOffer);

            var located = await FindArrowButtonAsync(ui, offer, snapshots, input, pointMouseMovement, token).ConfigureAwait(false);
            if (located.Ui is null) return Finish(ArrowSupplyOutcome.Interrupted);
            ui = located.Ui;
            if (located.Button is not { } button)
            {
                hiddenOffers.Add(offer);
                continue;
            }
            await MoveToMerchantControlAsync(ui, button.Bounds, snapshots, input, pointMouseMovement, token).ConfigureAwait(false);
            await CheckTradingAsync(keepTrading, token).ConfigureAwait(false);
            var purchase = await snapshots.TryBuyArrowsAsync(ui, button,
                cancellation => ClickAsync(input, InputMouseButton.Right, cancellation), token, limitStarterStock).ConfigureAwait(false);
            if (purchase is null) return Finish(ArrowSupplyOutcome.Interrupted);
            if (purchase.Submitted is null)
            {
                unaffordableOffers.Add(offer);
                logger.Info("maintenance.arrows.insufficient_funds", new Dictionary<string, object?>
                {
                    ["entryId"] = offer.EntryId, ["copper"] = offer.Copper, ["balanceCopper"] = purchase.Copper
                });
                continue;
            }
            var baseline = purchase.Baseline;
            var after = (await snapshots.ConfirmPendingArrowPurchaseAsync(token, RecheckTradingAsync).ConfigureAwait(false))?.Stock;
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
            if (stock.FreeSlots == 0) return FinishStocked(stock);
            unaffordableOffers.Clear();
            var refreshed = await ReadShopAsync().ConfigureAwait(false);
            if (refreshed is null) return Finish(ArrowSupplyOutcome.Unavailable, "shop_refresh");
            ui = refreshed;
        }
        return Finish(ArrowSupplyOutcome.Interrupted);

        Task<MerchantSellUi?> ReadShopAsync() =>
            snapshots.ReadPurchaseShopAsync(token);

        Task RecheckTradingAsync(CancellationToken cancellation) => CheckTradingAsync(keepTrading, cancellation);

        async Task<RepairOutcome> RepairAtMerchantAsync()
        {
            var repairUi = await snapshots.ReadRepairWindowAsync(token).ConfigureAwait(false);
            if (repairUi is null) return RepairOutcome.Unavailable;
            return CurrentMerchant(merchant, repairUi)
                ? await RepairAsync(repairUi, snapshots, input, keepTrading, pointMouseMovement, token).ConfigureAwait(false)
                : RepairOutcome.Interrupted;
        }

        MerchantSaleResult Finish(ArrowSupplyOutcome outcome, string? phase = null)
        {
            if (outcome == ArrowSupplyOutcome.Unavailable)
                logger.Warn("maintenance.arrows.unavailable", new Dictionary<string, object?>
                {
                    ["entryId"] = merchant.EntryId, ["processId"] = merchant.Session.ProcessId,
                    ["mapId"] = merchant.Session.Map, ["phase"] = phase, ["purchases"] = purchases,
                    ["arrows"] = stock?.Quantity, ["quiverFreeSlots"] = stock?.FreeSlots,
                    ["elapsedMs"] = (long)Stopwatch.GetElapsedTime(arrowServiceStarted).TotalMilliseconds
                });
            return result with
            {
                Quiver = stock, ArrowPurchases = purchases, Arrows = outcome,
                LowestArrowPriceCopper = outcome == ArrowSupplyOutcome.NoOffer ? null : lowestPriceCopper
            };
        }

        MerchantSaleResult FinishStocked(QuiverArrowStock current) =>
            Finish(current.Quantity == current.Capacity ? ArrowSupplyOutcome.Full : ArrowSupplyOutcome.NoFreeSlots);
    }

    private static async Task<RepairOutcome> RepairAsync(MerchantSellUi ui, WowSkillSnapshotProvider snapshots,
        IKeyboardInput input, Func<CancellationToken, Task<bool>>? keepTrading, PointMouseMovementMode pointMouseMovement,
        CancellationToken token)
    {
        if (ui.Controls is not { RepairAll.IsEmpty: false } controls) return RepairOutcome.Skipped;
        var inventory = await snapshots.ReadRepairInventoryAsync(token).ConfigureAwait(false);
        if (inventory is null) return RepairOutcome.Unavailable;
        if (!inventory.Damaged.Any()) return RepairOutcome.Skipped;

        await MoveToMerchantControlAsync(ui, controls.RepairAll, snapshots, input, pointMouseMovement, token).ConfigureAwait(false);
        await CheckTradingAsync(keepTrading, token).ConfigureAwait(false);
        var baseline = await snapshots.TryRepairAllAsync(ui, controls.RepairAll,
            cancellation => ClickAsync(input, InputMouseButton.Left, cancellation), token).ConfigureAwait(false);
        if (baseline is null) return RepairOutcome.Interrupted;
        return await snapshots.ConfirmPendingRepairAsync(token, cancellation => CheckTradingAsync(keepTrading, cancellation)).ConfigureAwait(false) == true
            ? RepairOutcome.Repaired : RepairOutcome.Unconfirmed;
    }

    private static async Task<(MerchantSellUi? Ui, MerchantArrowButton? Button)> FindArrowButtonAsync(MerchantSellUi ui,
        MerchantArrowOffer offer, WowSkillSnapshotProvider snapshots, IKeyboardInput input, PointMouseMovementMode pointMouseMovement,
        CancellationToken token)
    {
        var direction = MerchantPageAction.Previous;
        while (ui.Controls is { Tab: 1 } controls)
        {
            var button = controls.ArrowButtons.FirstOrDefault(button => button.Offer == offer);
            if (button is not null || !controls.ArrowOffers.Contains(offer)) return (ui, button);
            if (controls.Previous.IsEmpty) direction = MerchantPageAction.Next;
            if (WowSkillSnapshotProvider.PageButton(controls, direction).IsEmpty) return (ui, null);
            var page = await ChangePageAsync(ui, direction, snapshots, input, pointMouseMovement, token).ConfigureAwait(false);
            if (page is null) break;
            ui = page;
        }
        return (null, null);
    }

    private static async Task<MerchantSellUi?> ChangePageAsync(MerchantSellUi ui, MerchantPageAction action,
        WowSkillSnapshotProvider snapshots, IKeyboardInput input, PointMouseMovementMode pointMouseMovement, CancellationToken token)
    {
        var target = WowSkillSnapshotProvider.PageButton(ui.Controls!, action);
        if (target.IsEmpty) return null;
        await MoveToMerchantControlAsync(ui, target, snapshots, input, pointMouseMovement, token).ConfigureAwait(false);
        var submitted = await snapshots.TryChangeMerchantPageAsync(ui, action, target,
            cancellation => ClickAsync(input, InputMouseButton.Left, cancellation), token).ConfigureAwait(false);
        if (submitted is not { } stamp) return null;
        return await WithServiceDeadlineAsync(cancellation => snapshots.ConfirmMerchantPageAsync(ui, action, stamp, cancellation), token)
            .ConfigureAwait(false);
    }

    private static async Task<T?> WithServiceDeadlineAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await operation(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { return default; }
    }
}
