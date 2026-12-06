using Roadhog.Application.BagCleanup;
using Roadhog.Application.Input;
using Roadhog.Application.Travel;
using Roadhog.Application.Workers;
using Roadhog.Core.Accounts;
using Roadhog.Core.Api;
using Roadhog.Core.Model;
using Roadhog.Core.Paths;
using static Roadhog.Application.Trading.TradingActions;

namespace Roadhog.Application.Trading;

internal sealed class GroceryNpcStallProgress
{
    public NpcSaleProgress Sale { get; } = new();
    public GroceryNpcSaleOutcome? NpcOutcome { get; set; }
    public uint? MerchantServerObjectId { get; set; }
    public GroceryReturnSequence.CombatResume Return { get; } = new();
    public bool ReturnCompleted { get; set; }
    public bool StallReached { get; set; }
    public ulong StallProceeds { get; set; }
}

public sealed partial class CleanupWorkflowRunner
{
    private async Task RunNpcFirstGroceryAsync(AccountWorkerContext context, CleanupRequest request, Action<string> report,
        Func<AccountWorkerContext, Task>? returnToCombat, Action? onTravelStarting)
    {
        var settings = context.Config.ScriptSettings!;
        var token = context.StopToken;
        var actions = new TradingActions(input, context.Snapshots, token, groceryDelay);
        var work = request.GroceryNpcStall ??= new();
        settings.Paths.BagCleanupReturnItemName = settings.Paths.BagCleanupReturnItemName.Trim();
        settings.Paths.GroceryReturnItemName = settings.Paths.GroceryReturnItemName.Trim();
        foreach (var name in new[] { settings.Paths.BagCleanupReturnItemName, settings.Paths.GroceryReturnItemName })
            if (!string.IsNullOrWhiteSpace(name) && !settings.Maintenance.BagCleanupExcludedItemNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                settings.Maintenance.BagCleanupExcludedItemNames.Add(name);

        bool IsReturnItem(InventoryItemSnapshot item) =>
            string.Equals(item.Name, settings.Paths.GroceryReturnItemName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Name, settings.Paths.BagCleanupReturnItemName, StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<PlannedShopItem> Plan(IEnumerable<InventoryItemSnapshot> items) =>
            DiscountedPersonalShopWorkflow.Plan(items.Where(i => !IsReturnItem(i)).ToArray(), settings.Maintenance, report);

        try
        {
            await actions.Reset();
            if (work.NpcOutcome is null)
            {
                if (!request.GroceryNpcStageStarted && request.GroceryTrigger == GroceryShopTrigger.Backpack &&
                    await PrepareBackpackGroceryAsync(context, request, report) == null) return;
                await RunGroceryNpcStageAsync(context, request, work, report, onTravelStarting);
            }

            await RetryGroceryStallPreparationAsync(context, request, work, actions, report, "关闭交易界面", async () =>
            {
                var recovery = new TradingWindowRecovery(input, context.Snapshots, groceryDelay);
                if (!await recovery.TryCloseAsync(report, token, includeShop: false, confirmNewState: true))
                    throw new ConfirmationTimeoutException();
                return true;
            });

            while (true)
            {
                var (bag, unsettled) = await RetryGroceryStallPreparationAsync(context, request, work, actions, report,
                    "核对摆摊背包", () => ReadGroceryStallInventoryAsync(context, work));
                var plan = Plan(bag.Where(i => unsettled?.Items.Any(item => item.InstanceId == i.InstanceId) != true));
                if (plan.Count == 0)
                {
                    if (unsettled is not null && Plan(unsettled.Items).Count != 0)
                    {
                        await WaitForGroceryStallAsync(context, request, work, actions, report, "等待 NPC 成交结果，保留本次摆摊", 30000);
                        continue;
                    }
                    break;
                }

                Require(grocerySuccessStore != null, "杂货摆摊成功记录存储未配置。");
                if (!work.StallReached)
                {
                    var loaded = await paths.LoadAsync(settings.Paths.GroceryStallPathName, token);
                    Require(loaded.Success && loaded.Value is { MapId: > 0, PointCount: > 0 }, "请录制并选择带有地图的杂货摆摊路径。");
                    var route = loaded.Value!.Clone();
                    if (!work.ReturnCompleted)
                    {
                        await RetryGroceryStallPreparationAsync(context, request, work, actions, report, "摆摊回程", async () =>
                        {
                            if (work.Return.Pending is null)
                            {
                                var travelPlan = new ReturnItemPlan((await context.Snapshots.ReadChannelTransitionAsync().WaitAsync(token)).Value);
                                travelPlan.Add(route, settings.Paths.GroceryReturnItemName);
                                CleanupPathTravel.RequireItems(travelPlan, bag);
                            }
                            await new GroceryReturnSequence(input, groceryDelay, groceryClock).RunAsync(context, route,
                                settings.Paths.GroceryReturnItemName, report, "杂货回程", "grocery_shop.return.retry",
                                viaResetPoint: true, resume: work.Return, merchantServerObjectId: work.MerchantServerObjectId,
                                retainCastProgress: true);
                            return true;
                        });
                        work.ReturnCompleted = true;
                    }
                    report("前往杂货摆摊终点，按原名单和折扣出售");
                    await FollowGroceryStallPathAsync(context, route);
                    work.StallReached = true;
                    // Rebuild from current inventory after travel, including any late NPC result.
                    continue;
                }

                await new ConfiguredPersonalShopSequence(input, groceryDelay).RunAsync(context.Snapshots, plan,
                    report, token, settings.Maintenance.CleanupWorkflow.StandaloneShopDiscount);
                work.StallProceeds = plan.Aggregate(work.StallProceeds, (total, item) => checked(total + item.Item.Count * item.UnitPrice));
                if (unsettled is null || Plan(unsettled.Items).Count == 0) break;
            }

            token.ThrowIfCancellationRequested();
            if (work.StallProceeds != 0)
            {
                var soldOutAt = groceryClock?.Invoke() ?? DateTimeOffset.UtcNow;
                request.SoldOutConfirmed = true;
                await new GroceryStageContinuation(context, input, groceryDelay).TryAsync("sold_out_record",
                    () => grocerySuccessStore!.RecordAsync(context.Config.InstanceId, soldOutAt, token));
                token.ThrowIfCancellationRequested();
                request.GroceryProcessingCompleted = true;
                report("杂货摆摊全部售罄，等待后续操作");
                context.Logger.Info("grocery_shop.sold_out", new Dictionary<string, object?>
                    { ["account"] = context.Config.AccountName, ["soldOutAt"] = soldOutAt, ["npcOutcome"] = work.NpcOutcome.ToString() });
                return;
            }

            if (work.NpcOutcome == GroceryNpcSaleOutcome.AllItemsSold)
            {
                request.GroceryProcessingCompleted = true;
                report("NPC 出售完成，背包没有符合摆摊名单的物品");
                context.Logger.Info("grocery_shop.npc_only.complete", new Dictionary<string, object?> { ["account"] = context.Config.AccountName });
                return;
            }
            if (work.NpcOutcome == GroceryNpcSaleOutcome.Failed)
                throw new InvalidOperationException("NPC 清包未完成，背包没有符合摆摊名单的物品。");
            report("NPC 尚有剩余物品，但没有符合摆摊名单的物品，本次结束并保留剩余物品");
            context.Logger.Info("grocery_shop.skipped", new Dictionary<string, object?>
                { ["account"] = context.Config.AccountName, ["reason"] = "no_stall_items_after_npc", ["npcOutcome"] = work.NpcOutcome.ToString() });
            await ReturnGroceryToCombatAsync(context, report, returnToCombat);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not (GroceryTripInterruptedException or
            CleanupCombatInterruptionException or CleanupDeathInterruptionException or GroceryTripDepartureNotReadyException))
        {
            await new TradingWindowRecovery(input, context.Snapshots, groceryDelay).TryCloseAsync(message =>
            {
                report(message);
                context.Logger.Warn("grocery_shop.recovery.ui_failed", new Dictionary<string, object?>
                    { ["account"] = context.Config.AccountName, ["error"] = message });
            }, token, includeShop: false);
            throw;
        }
        finally { await actions.Reset(); }
    }

    private async Task RunGroceryNpcStageAsync(AccountWorkerContext context, CleanupRequest request,
        GroceryNpcStallProgress work, Action<string> report, Action? onTravelStarting)
    {
        request.GroceryNpcStageStarted = true;
        var resume = request.GroceryTrigger == GroceryShopTrigger.Scheduled ? request.ScheduledGroceryReturn ??= new() : null;
        try
        {
            (work.NpcOutcome, work.MerchantServerObjectId) = await new GroceryNpcSaleSequence(input, paths, executePath, groceryDelay, groceryClock)
                .RunWithMerchantAsync(context, report, resume, onTravelStarting, work.Sale);
        }
        catch (Exception ex) when (!context.StopToken.IsCancellationRequested && ex is not CleanupSessionInterruptionException)
        {
            if (resume is not null && ex is (GroceryTripInterruptedException or CleanupDeathInterruptionException)) throw;
            work.NpcOutcome = GroceryNpcSaleOutcome.Failed;
            context.Logger.Warn("grocery_shop.npc_sale.handoff", new Dictionary<string, object?>
                { ["account"] = context.Config.AccountName, ["requestId"] = request.RequestId, ["error"] = ex.Message });
            if (ex is GroceryTripInterruptedException or CleanupDeathInterruptionException or CleanupCombatInterruptionException) throw;
        }
        finally
        {
            if (work.NpcOutcome.HasValue) request.ScheduledGroceryReturn = null;
        }
    }

    private static async Task<(IReadOnlyList<InventoryItemSnapshot> Bag, NpcSaleSubmission? Unsettled)> ReadGroceryStallInventoryAsync(
        AccountWorkerContext context, GroceryNpcStallProgress work)
    {
        var token = context.StopToken;
        var snapshots = context.Snapshots;
        var before = await snapshots.ReadInventoryAsync().WaitAsync(token);
        var pending = work.Sale.Pending;
        var bag = (await snapshots.ReadInventoryAsync(Math.Max(before.Version, pending?.InventoryVersion ?? 0)).WaitAsync(token)).Value;
        if (pending is null || pending.Items.Any(item => bag.Any(current => current.InstanceId == item.InstanceId))) return (bag, pending);
        try
        {
            using var evidenceBudget = SnapshotReadBudget.Enter(TimeSpan.FromSeconds(2));
            var money = (await snapshots.ReadInventoryMoneyAsync(pending.MoneyVersion).WaitAsync(token)).Value;
            if (pending.HasSettled(bag, money, work.StallProceeds))
            {
                work.Sale.Pending = null;
                context.Logger.Info("grocery_shop.npc_sale.late_settled", new Dictionary<string, object?>
                {
                    ["account"] = context.Config.AccountName,
                    ["count"] = pending.Items.Count,
                    ["moneyDelta"] = money - pending.MoneyBefore - work.StallProceeds
                });
            }
        }
        catch (SnapshotReadBudgetExceededException) { }
        return (bag, work.Sale.Pending);
    }

    private async Task<T> RetryGroceryStallPreparationAsync<T>(AccountWorkerContext context, CleanupRequest request,
        GroceryNpcStallProgress work, TradingActions actions, Action<string> report, string stage, Func<Task<T>> prepare)
    {
        var failures = 0;
        while (true)
        {
            context.StopToken.ThrowIfCancellationRequested();
            try { return await prepare(); }
            catch (Exception ex) when (!context.StopToken.IsCancellationRequested &&
                (ex is ConfirmationTimeoutException or SnapshotReadBudgetExceededException or ClickNotSentException or
                    MouseMovementTimeoutException or GroceryReturnInputUnconfirmedException ||
                ex is CleanupExecutionFailedException && work.Return.Pending is not null))
            {
                await WaitForGroceryStallAsync(context, request, work, actions, report, stage + "未确认：" + ex.Message,
                    ++failures <= 3 ? 1000 : 30000);
            }
        }
    }

    private static async Task WaitForGroceryStallAsync(AccountWorkerContext context, CleanupRequest request,
        GroceryNpcStallProgress work, TradingActions actions, Action<string> report, string reason, int waitMs)
    {
        report(reason + $"，{waitMs / 1000} 秒后复查");
        context.Logger.Info("grocery_shop.stall.waiting", new Dictionary<string, object?>
            { ["account"] = context.Config.AccountName, ["requestId"] = request.RequestId, ["reason"] = reason, ["retryAfterMs"] = waitMs });
        var scene = (await context.Snapshots.ReadChannelTransitionAsync().WaitAsync(context.StopToken)).Value;
        if (scene.Player?.IsDead == true) throw new CleanupDeathInterruptionException();
        if (scene.IsReady && work.Return.Pending?.Transition.SawLoading != true)
        {
            var attacker = await new BagCleanupSafetyChecker().FindAttackingTargetNameAsync(context, work.MerchantServerObjectId);
            if (!string.IsNullOrWhiteSpace(attacker)) throw new GroceryTripInterruptedException("摆摊交接遇到攻击，先战斗：" + attacker);
        }
        await actions.Pause(waitMs);
    }

    private async Task ReturnGroceryToCombatAsync(AccountWorkerContext context, Action<string> report,
        Func<AccountWorkerContext, Task>? returnToCombat)
    {
        report("没有可摆摊物品，保留剩余物品，回城后沿复活路径返回挂机点");
        await new BagCleanupController(input, paths, executePath).ReturnToReviveRequestedAsync(context, report);
        if (returnToCombat != null) await returnToCombat(context);
        else
        {
            var route = await paths.LoadAsync(context.Config.ScriptSettings!.Paths.RevivePathName, context.StopToken);
            Require(route.Success && route.Value is { PointCount: > 0 }, "返回挂机点的复活路径不可用。");
            Check(await CleanupPathTravel.FollowAsync(context, route.Value!, executePath));
        }
        context.Logger.Info("grocery_shop.return_to_combat.complete", new Dictionary<string, object?>
            { ["account"] = context.Config.AccountName });
    }
}
