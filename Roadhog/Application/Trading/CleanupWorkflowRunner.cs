using Roadhog.Application.BagCleanup;
using Roadhog.Application.Workers;
using Roadhog.Application.Travel;
using Roadhog.Core.Accounts;
using Roadhog.Core.Input;
using Roadhog.Core.Model;
using Roadhog.Core.Paths;
using static Roadhog.Application.Trading.TradingActions;

namespace Roadhog.Application.Trading;

public sealed partial class CleanupWorkflowRunner(IKeyboardInput input, ISharedPathStore paths,
    BagCleanupPathExecutor executePath, IAuctionListingJournal journal,
    Func<AccountConfig, ISharedAccountConfiguration?>? sharedConfigurationFactory = null,
    IGroceryShopSuccessStore? grocerySuccessStore = null,
    Func<int, CancellationToken, Task>? groceryDelay = null, Func<DateTimeOffset>? groceryClock = null)
{
    public async Task RunAsync(AccountWorkerContext source, CleanupRequest request,
        Func<AccountWorkerContext, Task>? returnToCombat = null, Action? onTravelStarting = null)
    {
        // A cleanup is a multi-step transaction, not a combat tick. Keep provider retries
        // at the current await so a transient read cannot unwind and replay submitted input.
        // The per-read limit still bounds unavailable channels and respects account Stop.
        using var readBudget = Roadhog.Core.Api.SnapshotReadBudget.Enter(TimeSpan.FromSeconds(30));
        if (sharedConfigurationFactory?.Invoke(source.Config) is { } shared)
            await SharedConfigurationRefresh.CaptureCleanupAsync(shared, request, source.StopToken).ConfigureAwait(false);
        var context = source.ForCleanup(request.Settings); var token = context.StopToken;
        context.WorkflowOwnsCleanup = true;
        var settings = context.Config.ScriptSettings!; var flow = settings.Maintenance.CleanupWorkflow;
        var actions = new TradingActions(input, context.Snapshots, token);
        var documents = new Dictionary<string, SharedPathDocument>();
        async Task<SharedPathDocument> Load(string name)
        {
            Require(!string.IsNullOrWhiteSpace(name), "请配置所选流程的路径。");
            if (documents.TryGetValue(name, out var cached)) return cached;
            var result = await paths.LoadAsync(name, token);
            Require(result.Success && result.Value is { PointCount: > 0 }, "路径无法加载：" + name + "，" + result.Error);
            return documents[name] = result.Value!.Clone();
        }
        async Task Follow(string name, bool reverse = false)
        {
            var document = await Load(name);
            var points = document.Points.Select(p => p.ToVector3()).ToArray();
            if (reverse) Array.Reverse(points);
            Report((reverse ? "原路返回：" : "前往：") + name);
            Check(reverse ? await executePath(context, name, points) : await CleanupPathTravel.FollowAsync(context, document, executePath));
            token.ThrowIfCancellationRequested();
        }
        void Report(string text)
        {
            context.RuntimeStates.MarkHeartbeat(context.Config.AccountName);
            context.RuntimeStates.MarkCleanupProgress(context.Config.AccountName, text);
        }
        if (request.ItemTransfer)
        {
            var inventoryForTransfer = (await context.Snapshots.ReadInventoryAsync().WaitAsync(token)).Value;
            var transferPlan = PlanItemTransfer(inventoryForTransfer, settings);
            Require(transferPlan.Count > 0, "背包没有可倒货的名单物品。");
            var destination = await Load(settings.Paths.StallPathName);
            Report($"倒货：共 {transferPlan.Count} 项，每件 1 金币，准备前往 {destination.Name}");
            try
            {
                await actions.Reset();
                await new GroceryReturnSequence(input, groceryDelay, groceryClock).RunAsync(context, destination,
                    settings.Paths.StallReturnItemName, Report, "倒货回程", "item_transfer.return.retry", viaResetPoint: false,
                    resume: request.ItemTransferReturn ??= new(), refreshScrollHover: true);
                request.ItemTransferReturn = null;
                await Follow(settings.Paths.StallPathName);
                await new ConfiguredPersonalShopSequence(input, groceryDelay).RunAsync(context.Snapshots, transferPlan, Report, token, viaResetPoint: false);
                token.ThrowIfCancellationRequested();
                request.SoldOutConfirmed = true;
                Report("倒货已售罄，准备停止并重新启动脚本");
            }
            finally { await actions.Reset(); }
            return;
        }
        // Both grocery modes exhaust local discard before backpack-triggered departure.
        // Scheduled/manual requests enter their selected town workflow directly.
        if (request.GroceryShop)
        {
            try { await RunGroceryShopAsync(context, request, Report, returnToCombat, onTravelStarting); }
            finally
            {
                if (request.GroceryTrigger == GroceryShopTrigger.Scheduled && request.RequestsRestart &&
                    groceryScheduleStates.TryGetValue(source, out var schedule) && schedule.PendingDue is { } due)
                    schedule.CompletedDue = due;
            }
            return;
        }
        if (request.StandaloneShop)
        {
            try
            {
                await DiscountedPersonalShopWorkflow.RunAsync(context.Snapshots, settings.Maintenance,
                    plan => new ConfiguredPersonalShopSequence(input).RunAsync(context.Snapshots, plan, Report, token, flow.StandaloneShopDiscount),
                    () =>
                    {
                        Report("全部售罄，准备停止并重新启动脚本");
                        return Task.CompletedTask;
                    }, Report, token);
            }
            finally { await actions.Reset(); }
            return;
        }
        var usesAuctionScroll = flow.Auction && !string.IsNullOrWhiteSpace(settings.Paths.AuctionReturnItemName);
        settings.Paths.AuctionReturnItemName = (settings.Paths.AuctionReturnItemName ?? string.Empty).Trim();
        settings.Paths.StallReturnItemName = (settings.Paths.StallReturnItemName ?? string.Empty).Trim();
        var preservedScrollNames = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.Paths.BagCleanupReturnItemName))
            preservedScrollNames.Add(settings.Paths.BagCleanupReturnItemName.Trim());
        if (usesAuctionScroll) preservedScrollNames.Add(settings.Paths.AuctionReturnItemName);
        if ((flow.TransferGold || flow.PersonalShop) && !string.IsNullOrWhiteSpace(settings.Paths.StallReturnItemName))
            preservedScrollNames.Add(settings.Paths.StallReturnItemName);
        // Preserve the selected scrolls before automatic cleanup can discard locally.
        foreach (var name in preservedScrollNames)
        {
            if (!settings.Maintenance.BagCleanupExcludedItemNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                settings.Maintenance.BagCleanupExcludedItemNames.Add(name);
        }
        if (!request.Manual && !request.TownReturnCompleted && !request.ArrowRestock)
        {
            bool needsTown;
            try
            {
                await actions.Reset();
                needsTown = await PrepareAutomaticCleanupAsync(context, request, Report);
            }
            finally { await actions.Reset(); }
            if (!needsTown)
            {
                Report("原地清包结束，继续挂机");
                context.Logger.Info("cleanup_workflow.complete", new Dictionary<string, object?>
                { ["account"] = context.Config.AccountName, ["fullCleanup"] = false });
                return;
            }
        }
        // Validate all town stages before recalling. Manual requests also validate before discarding.
        var inventory = (await context.Snapshots.ReadInventoryAsync().WaitAsync(token)).Value;
        var hasNpcSale = flow.NpcCleanup && request.AllowNpcSell &&
            BagCleanupItemMatcher.SelectSellRegistrationItems(inventory, settings.Maintenance).Count > 0;
        var needsArrows = flow.NpcCleanup && await NpcArrowPurchaseSequence.NeededAsync(context);
        if (request.ArrowRestock && !needsArrows)
        {
            Report("弓箭已充足，继续挂机");
            return;
        }
        var hasNpcVisit = hasNpcSale || needsArrows;
        var hasWarehouseStage = flow.TransferGold || flow.PersonalShop;
        var needsInitialTownReturn = !request.TownReturnCompleted &&
            (hasNpcVisit || flow.Auction && !usesAuctionScroll || !hasWarehouseStage && !usesAuctionScroll);
        var travelPlan = new ReturnItemPlan((await context.Snapshots.ReadChannelTransitionAsync().WaitAsync(token)).Value);
        if (hasNpcVisit)
            Require(!string.IsNullOrWhiteSpace((await Load(settings.Paths.MaintenancePathName)).CleanupNpcName), "清包路径缺少 NPC 名字。");
        if (needsInitialTownReturn)
        {
            var entryPath = await Load(hasNpcVisit ? settings.Paths.MaintenancePathName
                : flow.Auction ? settings.Paths.AuctionPathName : settings.Paths.RevivePathName);
            if (!string.IsNullOrWhiteSpace(settings.Paths.BagCleanupReturnItemName))
            {
                Require(entryPath.MapId is > 0, "清包回程物品需要带地图的路径。");
                travelPlan.ReturnTo(entryPath, settings.Paths.BagCleanupReturnItemName);
            }
            else
            {
                Require(!travelPlan.NeedsReturn(entryPath) || !string.IsNullOrWhiteSpace(settings.Paths.BagCleanupTownReturnKey) ||
                    !string.IsNullOrWhiteSpace(settings.Paths.TownReturnKey), "清包前需要配置清包回城物品或按键。");
                travelPlan.ReturnTo(entryPath, null);
            }
            await Load(settings.Paths.RevivePathName);
        }
        if (hasNpcVisit)
        {
            var reverse = settings.Paths.BagCleanupReturnByReversePath || string.IsNullOrWhiteSpace(settings.Paths.TownReturnKey);
            travelPlan.Add(await Load(settings.Paths.MaintenancePathName), null, finishAtStart: reverse);
            if (!reverse) travelPlan.ReturnTo(await Load(settings.Paths.RevivePathName), null);
        }
        if (flow.Auction)
        {
            var destination = await Load(settings.Paths.AuctionPathName);
            if (usesAuctionScroll)
            {
                Require(destination.MapId is > 0, "拍卖行路径需要录制地图及卷轴落点入口。");
            }
            travelPlan.Add(destination, usesAuctionScroll ? settings.Paths.AuctionReturnItemName : null, finishAtStart: true);
            if (usesAuctionScroll && !hasWarehouseStage)
                Require(!travelPlan.NeedsReturn(await Load(settings.Paths.RevivePathName)) || !string.IsNullOrWhiteSpace(settings.Paths.TownReturnKey),
                    "拍卖行卷轴回程结束后需要回城按键和复活路径。");
        }
        if (flow.TransferGold || flow.PersonalShop)
        {
            var destination = await Load(settings.Paths.StallPathName);
            Require(destination.MapId is > 0, "转移到仓库号路径需要录制地图及卷轴落点入口。");
            travelPlan.Add(destination, settings.Paths.StallReturnItemName);
            Require(!travelPlan.NeedsReturn(await Load(settings.Paths.RevivePathName)) || !string.IsNullOrWhiteSpace(settings.Paths.TownReturnKey),
                "摆摊区域结束后需要回城按键和复活路径。");
        }
        if (flow.TransferGold) Require(!string.IsNullOrWhiteSpace(flow.WarehouseName) && !string.IsNullOrWhiteSpace(flow.WarehouseSelectionKey), "请填写仓库角色名和选仓库号按键。");
        CleanupPathTravel.RequireItems(travelPlan, inventory);
        context.Logger.Info("cleanup_workflow.start", new Dictionary<string, object?> { ["account"] = context.Config.AccountName, ["manual"] = request.Manual, ["stages"] = flow.Describe() });
        try
        {
            var cleanup = new BagCleanupController(input, paths, executePath);
            request.PreparationStage = needsInitialTownReturn
                ? CleanupPreparationStage.ReturningToTown : flow.NpcCleanup ? CleanupPreparationStage.Discarding : CleanupPreparationStage.None;
            await actions.Reset();
            onTravelStarting?.Invoke();
            if (needsInitialTownReturn)
            {
                var entryPath = hasNpcVisit
                    ? settings.Paths.MaintenancePathName : flow.Auction ? settings.Paths.AuctionPathName
                    : settings.Paths.RevivePathName;
                await cleanup.ReturnToTownRequestedAsync(context, Report, entryPath);
                request.TownReturnCompleted = true;
            }
            request.FullCleanupStarted = true;
            if (request.Manual && flow.NpcCleanup && !request.ArrowRestock)
            {
                request.PreparationStage = CleanupPreparationStage.Discarding;
                await RunOptionalDiscardAsync(context, Report, afterSale: false);
            }
            request.PreparationStage = CleanupPreparationStage.None;
            if (flow.NpcCleanup && (request.AllowNpcSell || needsArrows))
                await cleanup.RunSellRequestedAsync(context, Report, allowSale: request.AllowNpcSell);
            if (flow.Auction)
            {
                if (usesAuctionScroll)
                {
                    await new GroceryReturnSequence(input, groceryDelay, groceryClock).RunAsync(context,
                        await Load(settings.Paths.AuctionPathName), settings.Paths.AuctionReturnItemName, Report,
                        "拍卖行回程", "cleanup_workflow.auction_return.retry");
                    request.TownReturnCompleted = true;
                }
                await Follow(settings.Paths.AuctionPathName);
                var auctionPath = await Load(settings.Paths.AuctionPathName);
                await new AuctionTradingSequence(input, journal).RunAsync(context.Snapshots, context.Config.AccountName,
                    settings.Maintenance, Report, token, auctionPath.AuctionNpcName, preservedScrollNames);
                await Follow(settings.Paths.AuctionPathName, reverse: true);
                if (usesAuctionScroll && !hasWarehouseStage)
                    await cleanup.ReturnToReviveRequestedAsync(context, Report);
            }
            if (flow.TransferGold || flow.PersonalShop)
            {
                await new GroceryReturnSequence(input, groceryDelay, groceryClock).RunAsync(context,
                    await Load(settings.Paths.StallPathName), settings.Paths.StallReturnItemName, Report,
                    "仓库回程", "cleanup_workflow.warehouse_return.retry");
                request.TownReturnCompleted = true;
                // Freeze quantities before buying, so purchased warehouse goods cannot enter this run's stall.
                inventory = (await context.Snapshots.ReadInventoryAsync().WaitAsync(token)).Value;
                var stallPlan = inventory.Where(i => !preservedScrollNames.Contains(i.Name, StringComparer.OrdinalIgnoreCase))
                    .Select(i => (Item: i, Rule: CleanupTradePolicy.Rule(i, settings.Maintenance, false)))
                    .Where(p => p.Rule?.EffectiveUnitPrice is > 0).Select(p => new PlannedShopItem(p.Item, checked((ulong)p.Rule!.EffectiveUnitPrice!.Value))).ToArray();
                await Follow(settings.Paths.StallPathName);
                if (flow.TransferGold) await new WarehousePurchaseSequence(input).RunAsync(context.Snapshots, flow, Report, token);
                if (flow.PersonalShop) await new ConfiguredPersonalShopSequence(input).RunAsync(context.Snapshots, stallPlan, Report, token);
                Report("交易完成，回城后走复活路径返回挂机点");
                await cleanup.ReturnToReviveRequestedAsync(context, Report);
            }
            if (request.TownReturnCompleted || flow.TransferGold || flow.PersonalShop)
            {
                Report("清包结束，沿复活路径返回挂机点");
                if (returnToCombat != null) await returnToCombat(context);
                else await Follow(settings.Paths.RevivePathName);
            }
            token.ThrowIfCancellationRequested();
            Report("清包流程完成，继续挂机");
            context.Logger.Info("cleanup_workflow.complete", new Dictionary<string, object?> { ["account"] = context.Config.AccountName });
        }
        finally { await actions.Reset(); }
    }
    internal static IReadOnlyList<PlannedShopItem> PlanItemTransfer(IReadOnlyList<InventoryItemSnapshot> inventory, ScriptSettings settings)
    {
        var keywords = settings.Maintenance.ItemTransferItemNameKeywords;
        var scrollNames = new[] { settings.Paths.StallReturnItemName, settings.Paths.BagCleanupReturnItemName,
            settings.Paths.AuctionReturnItemName };
        return inventory.Where(item => !item.IsEquipped && item.Slot >= 0 && item.Count > 0 &&
                !scrollNames.Any(name => string.Equals(item.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                keywords.Any(keyword => CleanupTradePolicy.Matches(item.Name, keyword)) &&
                CleanupTradePolicy.Rule(item, settings.Maintenance, auction: true) is null)
            .Select(item => new PlannedShopItem(item, CleanupTradePolicy.ItemTransferUnitPrice)).ToArray();
    }

    private static double Distance(Vector3Snapshot a, Vector3Snapshot b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2) + Math.Pow(a.Z - b.Z, 2));
}
