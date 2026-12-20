using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale
{
    internal static async Task<MerchantSaleResult> SellAsync(MaintenanceSettings settings, WowSkillSnapshotProvider snapshots,
        IKeyboardInput input, IAppLogger logger, CancellationToken token,
        MerchantServices services = MerchantServices.Sale | MerchantServices.Arrows | MerchantServices.Repair,
        MerchantSellUi? expectedWindow = null, Func<CancellationToken, Task<bool>>? keepTrading = null, bool limitStarterStock = false,
        PointMouseMovementMode pointMouseMovement = PointMouseMovementMode.Standard, Action<string>? reportActivity = null)
    {
        var vendor = settings.CleanupNpc ?? throw new InvalidOperationException("请先绑定清包商人。");
        using var open = CancellationTokenSource.CreateLinkedTokenSource(token);
        open.CancelAfter(snapshots.SalePreparationTimeout);
        var ui = await snapshots.ReadSaleWindowAsync(open.Token, readSlots: false).ConfigureAwait(false);
        if (ui.BlockingPopup) throw new InvalidOperationException("请先处理游戏中的弹窗。");
        if (expectedWindow is not null && !CurrentMerchant(expectedWindow, ui))
            throw new InvalidOperationException("开始整备前商人窗口已变化。");
        if (ui.Merchant == Guid.Empty)
        {
            var opened = await snapshots.TryOpenMerchantAsync(ui, vendor, async cancellation =>
            {
                var pressed = await input.PressKeyAsync(HuntWorld.InteractionKey, TimeSpan.FromMilliseconds(50), cancellation).ConfigureAwait(false);
                if (!pressed.Success) throw new InvalidOperationException(pressed.Error ?? "交互按键发送失败。");
            }, open.Token).ConfigureAwait(false);
            if (!opened) throw new InvalidOperationException("请靠近并选中已绑定的清包商人。");
            try
            {
                do
                {
                    await Task.Delay(80, open.Token).ConfigureAwait(false);
                    ui = await snapshots.ReadSaleWindowAsync(open.Token, readSlots: false).ConfigureAwait(false);
                }
                while (ui.Merchant == Guid.Empty && !ui.BlockingPopup);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException("按 F 后未看到商人窗口，请靠近商人并检查交互按键。");
            }
        }
        if (ui.BlockingPopup || ui.EntryId != vendor.EntryId || ui.Session.Map != vendor.MapId)
            throw new InvalidOperationException("当前窗口与已绑定的清包商人不一致。");
        if (services.HasFlag(MerchantServices.Sale)) reportActivity?.Invoke("出售物品");
        var result = services.HasFlag(MerchantServices.Sale)
            ? await SellBagItemsAsync(ui, settings, snapshots, input, logger, keepTrading, pointMouseMovement, token).ConfigureAwait(false)
            : new MerchantSaleResult(0, [], [], null);
        if (settings.City is not null && result.Unconfirmed is null && services.HasFlag(MerchantServices.Arrows) &&
            services.HasFlag(MerchantServices.Repair))
        {
            result = await MaintainAsync(ui, result, snapshots, input, logger, MerchantServices.Arrows, keepTrading,
                limitStarterStock, pointMouseMovement, token, reportActivity).ConfigureAwait(false);
            if (result.Arrows is ArrowSupplyOutcome.Interrupted or ArrowSupplyOutcome.Unconfirmed) return result;
            services = MerchantServices.Repair;
        }
        return result.Unconfirmed is not null ? result :
            await MaintainAsync(ui, result, snapshots, input, logger, services, keepTrading, limitStarterStock, pointMouseMovement, token, reportActivity).ConfigureAwait(false);
    }

    private static async Task<MerchantSaleResult> SellBagItemsAsync(MerchantSellUi merchant, MaintenanceSettings settings,
        WowSkillSnapshotProvider snapshots, IKeyboardInput input, IAppLogger logger,
        Func<CancellationToken, Task<bool>>? keepTrading, PointMouseMovementMode pointMouseMovement,
        CancellationToken token)
    {
        List<BagItem> sold = [];
        var skipped = 0;
        var resumed = await snapshots.ConfirmPendingSaleAsync(token, CheckSafetyAsync).ConfigureAwait(false);
        if (resumed is not null)
        {
            ReportSale(resumed.Item, resumed.Outcome, resumed: true);
            if (resumed.Outcome == SaleOutcome.Unconfirmed) return new(1, [], [], resumed.Item);
            if (resumed.Outcome == SaleOutcome.Confirmed) sold.Add(resumed.Item);
            else skipped++;
        }
        var resumedCount = sold.Count;
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
        opening.CancelAfter(snapshots.SalePreparationTimeout);
        var open = opening.Token;
        var inventory = await snapshots.ReadSaleInventoryAsync(merchant.Session, open).ConfigureAwait(false);
        var candidates = inventory.Items.Where(snapshots.CurrentRules(settings.BagFilter).MatchesSaleRule)
            .OrderByDescending(item => item.Quality == ItemQuality.Poor).ToArray();
        var noValue = candidates.Where(item => item.HasNoVendorValue == true).ToArray();
        var candidateCount = candidates.Length + resumedCount;
        var unmatchedSlots = 0;
        var inputRejected = 0;
        var submissions = 0;
        int? visibleSlots = null;
        long? bagBeforeVersion = null, bagFeedbackVersion = null;
        var bagFeedbackCount = 0;
        BagItem? firstUnmatched = null;
        uint? firstObservedQuantity = null;
        var outcome = "interrupted";
        try
        {
            if (candidates.Length == noValue.Length)
            {
                outcome = candidates.Length == 0 ? "no_candidates" : "no_vendor_value";
                return new(candidateCount, sold.ToArray(), noValue, null);
            }

            var slots = await snapshots.ReadSaleSlotsAsync(merchant.Session, null, open).ConfigureAwait(false);
            var ui = slots.Value;
            visibleSlots = ui.Slots.Length;
            if (CurrentMerchant(merchant, ui) && visibleSlots == 0)
            {
                outcome = "waiting_for_bag_slots";
                bagBeforeVersion = slots.Stamp.Version;
                var opened = await input.PressKeyAsync("Shift+B", TimeSpan.FromMilliseconds(50), open).ConfigureAwait(false);
                if (!opened.Success) throw new InvalidOperationException(opened.Error ?? "打开背包按键发送失败。");
                do
                {
                    await Task.Delay(80, open).ConfigureAwait(false);
                    slots = await snapshots.ReadSaleSlotsAsync(merchant.Session, slots.Stamp, open).ConfigureAwait(false);
                    bagFeedbackVersion = slots.Stamp.Version;
                    bagFeedbackCount++;
                    ui = slots.Value;
                    visibleSlots = ui.Slots.Length;
                }
                while (CurrentMerchant(merchant, ui) && visibleSlots == 0);
                outcome = "interrupted";
            }

            foreach (var item in candidates)
            {
                if (item.HasNoVendorValue == true) continue;
                if (resumed is { Outcome: SaleOutcome.Skipped } &&
                    (item.Id == resumed.Item.Id || (item.Bag, item.Slot) == (resumed.Item.Bag, resumed.Item.Slot))) continue;
                ui = await snapshots.ReadSaleWindowAsync(token).ConfigureAwait(false);
                visibleSlots = ui.Slots.Length;
                if (!CurrentMerchant(merchant, ui))
                {
                    outcome = "merchant_window_changed";
                    return new(candidateCount, sold.ToArray(), noValue, null);
                }
                var slot = ui.Slots.SingleOrDefault(slot => (slot.Bag, slot.Slot, slot.Quantity) == (item.Bag, item.Slot, item.Quantity));
                if (slot is null)
                {
                    unmatchedSlots++;
                    if (firstUnmatched is null)
                    {
                        firstUnmatched = item;
                        firstObservedQuantity = ui.Slots.FirstOrDefault(slot => (slot.Bag, slot.Slot) == (item.Bag, item.Slot))?.Quantity;
                    }
                    continue;
                }
                await MoveToMerchantControlAsync(merchant, slot.Bounds, snapshots, input, pointMouseMovement, token).ConfigureAwait(false);
                await CheckTradingAsync(keepTrading, token).ConfigureAwait(false);
                var submitted = await snapshots.TrySellBagItemAsync(merchant, item, slot, settings.BagFilter,
                    cancellation => ClickAsync(input, InputMouseButton.Right, cancellation), token).ConfigureAwait(false);
                if (submitted is null)
                {
                    inputRejected++;
                    continue;
                }
                submissions++;
                var confirmation = await snapshots.ConfirmPendingSaleAsync(token, CheckSafetyAsync).ConfigureAwait(false);
                var sale = confirmation?.Item.Id == item.Id ? confirmation.Outcome : SaleOutcome.Unconfirmed;
                ReportSale(item, sale, resumed: false);
                if (sale == SaleOutcome.Skipped)
                {
                    skipped++;
                    continue;
                }
                if (sale != SaleOutcome.Confirmed)
                {
                    outcome = "unconfirmed";
                    return new(candidateCount, sold.ToArray(), noValue, item);
                }
                sold.Add(item);
            }
            outcome = "completed";
            return new(candidateCount, sold.ToArray(), noValue, null);
        }
        finally
        {
            logger.Info("maintenance.sale.summary", new Dictionary<string, object?>
            {
                ["entryId"] = merchant.EntryId, ["processId"] = merchant.Session.ProcessId, ["outcome"] = outcome,
                ["inventoryItems"] = inventory.Items.Length, ["candidates"] = candidateCount, ["noVendorValue"] = noValue.Length,
                ["visibleSlots"] = visibleSlots, ["unmatchedSlots"] = unmatchedSlots, ["inputRejected"] = inputRejected,
                ["bagBeforeVersion"] = bagBeforeVersion, ["bagFeedbackVersion"] = bagFeedbackVersion,
                ["bagFeedbackCount"] = bagFeedbackCount,
                ["submitted"] = submissions, ["sold"] = sold.Count, ["skippedUnchanged"] = skipped,
                ["firstUnmatchedItemEntryId"] = firstUnmatched?.EntryId, ["firstUnmatchedBag"] = firstUnmatched?.Bag,
                ["firstUnmatchedSlot"] = firstUnmatched?.Slot, ["firstUnmatchedExpectedQuantity"] = firstUnmatched?.Quantity,
                ["firstUnmatchedObservedQuantity"] = firstObservedQuantity
            });
        }

        Task CheckSafetyAsync(CancellationToken cancellation) => CheckTradingAsync(keepTrading, cancellation);

        void ReportSale(BagItem item, SaleOutcome result, bool resumed) => logger.Info(
            result switch
            {
                SaleOutcome.Confirmed => "maintenance.sale.confirmed",
                SaleOutcome.Skipped => "maintenance.sale.skipped_unchanged",
                _ => "maintenance.sale.unconfirmed"
            },
            new Dictionary<string, object?> { ["itemId"] = item.Id, ["entryId"] = item.EntryId, ["item"] = item.Name,
                ["bag"] = item.Bag, ["slot"] = item.Slot, ["quantity"] = item.Quantity, ["resumed"] = resumed });
    }

    private static bool CurrentMerchant(MerchantSellUi expected, MerchantSellUi ui) =>
        WowSkillSnapshotProvider.SameMerchant(expected, ui) && !ui.BlockingPopup;

    private static async Task CheckTradingAsync(Func<CancellationToken, Task<bool>>? keepTrading, CancellationToken token)
    {
        if (keepTrading is not null && !await keepTrading(token).ConfigureAwait(false))
            throw new MerchantTradingPausedException();
    }

    private static Task MoveToMerchantControlAsync(MerchantSellUi merchant, Rectangle bounds, WowSkillSnapshotProvider snapshots,
        IKeyboardInput input, PointMouseMovementMode pointMouseMovement, CancellationToken token)
    {
        var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        return new FeedbackMouseMover(input, async cancellation =>
        {
            var current = await snapshots.ReadSaleWindowAsync(cancellation, readSlots: false).ConfigureAwait(false);
            if (!CurrentMerchant(merchant, current)) throw new InvalidOperationException("移动鼠标时商人窗口已变化。");
            return current.Cursor;
        }, movementMode: pointMouseMovement, logger: snapshots.MotionLogger, context: "merchant").MoveAsync(center, token, arrivalTolerance: 3, targetSize: bounds.Size);
    }

    internal static async Task ClickAsync(IKeyboardInput input, InputMouseButton button, CancellationToken token)
    {
        try
        {
            var pressed = await input.MouseDownAsync(button, token).ConfigureAwait(false);
            if (!pressed.Success) throw new InvalidOperationException(pressed.Error ?? "商人鼠标按键发送失败。");
            await Task.Delay(45, token).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseMerchantButtonAsync(input, button).ConfigureAwait(false);
        }
    }

    private static async Task ReleaseMerchantButtonAsync(IKeyboardInput input, InputMouseButton button)
    {
        using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if ((await input.MouseUpAsync(button, release.Token).ConfigureAwait(false)).Success) return;
        }
        catch (OperationCanceledException) when (release.IsCancellationRequested) { }

        if (input is IInputStateReset reset)
        {
            using var resetDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                if ((await reset.ReleaseAllAsync(resetDeadline.Token).ConfigureAwait(false)).Success) return;
            }
            catch (OperationCanceledException error) when (resetDeadline.IsCancellationRequested)
            {
                throw new HuntInputReleaseException("商人操作后释放键鼠超时。", error);
            }
        }
        throw new HuntInputReleaseException("商人操作后未能确认键鼠已释放。");
    }
}
