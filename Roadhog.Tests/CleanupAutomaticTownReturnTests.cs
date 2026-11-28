using Roadhog.Application;
using Roadhog.Application.SemiAuto;
using Roadhog.Application.StationaryCombat;
using Roadhog.Application.Trading;
using Roadhog.Application.Workers;
using Roadhog.Core.Accounts;
using Roadhog.Core.Common;
using Roadhog.Core.Diagnostics;
using Roadhog.Core.Model;
using Roadhog.Core.Paths;

internal static partial class CleanupWorkflowTests
{
    private static InventoryItemSnapshot SaleItem(int slot = 0) =>
        new(200, (uint)(900 + slot), "咒语书", 1, slot, false, ItemType: 31);

    private static AccountConfig AutomaticCleanupConfig(InventoryDiscardTests.Simulation game)
    {
        game.Api.TargetEntityId = 0;
        var config = new AccountConfig { AccountName = "automatic-recall", MainMode = AccountMainMode.SemiAuto, ScriptSettings = new() };
        var settings = config.ScriptSettings;
        settings.MainMode = AccountMainMode.SemiAuto;
        settings.Maintenance.BagCleanupEnabled = true;
        settings.Maintenance.BagCleanupReturnWhenFull = true;
        settings.Maintenance.BagCleanupThreshold = 2;
        settings.Maintenance.BagCleanupRules = game.Settings.BagCleanupRules;
        settings.Maintenance.BagCleanupRules.Add(new() { Key = BagCleanupRuleCatalog.SpellBook, Enabled = true, Action = BagCleanupAction.Sell });
        settings.Paths.BagCleanupTownReturnKey = "F6";
        settings.Paths.TownReturnKey = "F5";
        settings.Paths.MaintenancePathName = "merchant";
        settings.Paths.RevivePathName = "resume";
        return config;
    }

    private static InMemorySharedPathStore AutomaticCleanupPaths() => new(
        new SharedPathDocument { Name = "merchant", CleanupNpcName = "merchant", Points = new() { new() { X = 1000 } } },
        new SharedPathDocument { Name = "resume", Points = new() { new() { X = 1000 }, new() { X = 0 } } });

    public static async Task AutomaticCleanupReselectsStartupRouteAfterRecallAsync()
    {
        foreach (var pathFails in new[] { false, true })
        {
            var game = new InventoryDiscardTests.Simulation(1);
            var config = AutomaticCleanupConfig(game);
            var settings = config.ScriptSettings!;
            settings.MainMode = config.MainMode = AccountMainMode.CustomCombat;
            settings.CombatMode = AccountCombatMode.Stationary;
            settings.Combat.StationaryCombatRadius = 20;
            game.Api.InventoryItems = game.Api.InventoryItems.Append(SaleItem(1)).ToArray();
            game.Api.InventoryCapacity = 2;
            game.Api.Player = game.Api.Player with
            {
                CurrentHp = 25, CurrentMp = 25, Position = new(200, 0, 0),
                CameraYawDegrees = 90, ActorYawDegrees = 90, CameraPitchDegrees = 10
            };
            var paths = new InMemorySharedPathStore(
                new SharedPathDocument { Name = "merchant", MapId = 1, CleanupNpcName = "merchant", Points = new() { new() { X = 1000 } } },
                new SharedPathDocument { Name = "resume", MapId = 1, Points = new() { new() { X = 0 }, new() { X = 1000 }, new() { X = 1150 } } });
            var press = game.Input.AfterPress;
            game.Input.AfterPress = key =>
            {
                press?.Invoke(key);
                if (key == "F5") game.Api.Player = game.Api.Player with { Position = new(1, 0, 0), CurrentHp = 100, CurrentMp = 100 };
                if (key == "F6")
                {
                    game.Api.Player = game.Api.Player with { Position = new(1000, 0, 0) };
                    if (!pathFails) game.Api.InventoryItems = Array.Empty<InventoryItemSnapshot>();
                }
            };
            game.Input.AfterKeyDown = key =>
            {
                if (key == "W" && game.Input.Keys.Contains("F6"))
                    game.Api.Player = game.Api.Player with { Position = new(1150, 0, 0) };
            };
            var pathsAttempted = 0;
            var runner = new CleanupWorkflowRunner(game.Input, paths, (_, name, _) =>
            {
                Require(pathFails && name == "merchant" && game.Api.Player.Position!.Value.X == 1000,
                    "the NPC travel failure occurs after the new landing is confirmed");
                pathsAttempted++;
                return Task.FromResult(OperationResult.Fail("simulated NPC route failure"));
            }, new Journal());
            var logger = new InMemoryRoadhogLogger();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var context = new AccountWorkerContext(config, game.Api, logger, new AccountRuntimeManager(logger),
                new() { TickInterval = TimeSpan.FromMilliseconds(5) }, stop.Token);
            var semi = new SemiAutoCombatController(game.Input);
            var combat = new StationaryCombatController(game.Input, semi, paths);
            var work = new DefaultAccountWorkerLoop(game.Input, semi, combat, cleanupWorkflow: runner).RunAsync(context);
            try
            {
                var outcome = pathFails ? "cleanup_workflow.failed_continuing" : "cleanup_workflow.complete";
                while (!logger.Entries.Any(entry => entry.EventName == outcome))
                {
                    if (work.IsCompleted) await work;
                    await Task.Delay(10, stop.Token);
                }
                Require(game.Removed.Count == 1 && game.Input.Keys.Count(key => key == "F6") == 1 &&
                    pathsAttempted == (pathFails ? 1 : 0), "one local discard and one confirmed cleanup recall precede the return");
                while (!logger.Entries.Any(entry => entry.EventName == "stationary_combat.startup_recovery.point_reached"))
                {
                    if (work.IsCompleted) await work;
                    await Task.Delay(10, stop.Token);
                }
                var events = logger.Entries.ToArray();
                Require(events.Any(entry => entry.EventName == "stationary_combat.startup_recovery.return.verify.ok"),
                    "the initial low resource recall established a route before cleanup");
                Require(events.Any(entry => entry.EventName == "stationary_combat.startup_recovery.selected" &&
                    Equals(entry.Fields.GetValueOrDefault("startPointNumber"), 2)),
                    "after cleanup travel, select the point nearest the new landing instead of the original entry");
                Require(events.First(entry => entry.EventName == "stationary_combat.startup_recovery.point_reached")
                    .Fields.TryGetValue("pointNumber", out var point) && Equals(point, 2), "new route starts at the second point");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                throw new Exception($"worker timed out with pathFails={pathFails}. Events: " +
                    string.Join(", ", logger.Entries.Select(entry => entry.EventName).Distinct()) +
                    ". Recent: " + string.Join("; ", logger.Entries.TakeLast(10).Select(entry =>
                        entry.EventName + " " + System.Text.Json.JsonSerializer.Serialize(entry.Fields))));
            }
            finally
            {
                stop.Cancel();
                try { await work.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
            }
        }
    }

    public static async Task AutomaticCleanupSkipsAuctionAsync()
    {
        var game = new InventoryDiscardTests.Simulation(0);
        var config = AutomaticCleanupConfig(game);
        var settings = config.ScriptSettings!;
        settings.Maintenance.CleanupWorkflow = new() { NpcCleanup = true, Auction = true, TransferGold = true, PersonalShop = true };
        settings.Maintenance.BagCleanupAuctionHouseItems.Add(new() { Name = "咒语书", UnitPrice = 10 });
        // Auction-only inventory: under the current discard > sale > auction policy,
        // a matching NPC-sale rule would legitimately require the merchant route.
        settings.Maintenance.BagCleanupRules.Single(r => r.Key == BagCleanupRuleCatalog.SpellBook).Enabled = false;
        game.Api.InventoryItems = new[] { SaleItem() };
        game.Api.InventoryCapacity = 1;
        Require(BagCleanupItemMatcher.SelectSellRegistrationItems(game.Api.InventoryItems, settings.Maintenance).Count == 0
            && BagCleanupItemMatcher.SelectDiscardItems(game.Api.InventoryItems, settings.Maintenance).Count == 0
            && CleanupTradePolicy.Rule(game.Api.InventoryItems.Single(), settings.Maintenance, true) is not null,
            "fixture matches only auction, not NPC sale or discard");
        game.Api.AuctionRead = () => throw new Exception("automatic cleanup must not open or read auction UI");
        var logger = new InMemoryRoadhogLogger();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var context = new AccountWorkerContext(config, game.Api, logger, new AccountRuntimeManager(logger), new(), stop.Token);
        Require(context.CleanupRequests.Request(settings, manual: false).Success, "enqueue automatic NPC cleanup");
        var runner = new CleanupWorkflowRunner(game.Input, new InMemorySharedPathStore(),
            (_, _, _) => throw new Exception("auction-only inventory must not cause automatic town travel"), new Journal());
        await runner.RunAsync(context, context.CleanupRequests.Current!);
        Require(!game.Input.Keys.Any(key => key is "F6" or "F5"), "full bag with auction items does not recall automatically");
        Require(game.Removed.Count == 0 && game.Api.InventoryItems.Count == 1, "auction-only items remain untouched by automatic cleanup");
        Require(logger.Entries.Any(entry => entry.EventName == "cleanup_workflow.complete"), "automatic cleanup finishes without auction routes");
        Require(settings.Maintenance.CleanupWorkflow is { Auction: true, TransferGold: true, PersonalShop: true }, "saved manual stages stay selected");
    }

    public static async Task AutomaticSaleAndAuctionPriorityAsync()
    {
        foreach (var scenario in new[] { "return-disabled", "category-sale", "name-sale", "missing-merchant", "capacity-recovered" })
        {
            var game = new InventoryDiscardTests.Simulation(0);
            var config = AutomaticCleanupConfig(game);
            var settings = config.ScriptSettings!;
            settings.Maintenance.BagCleanupReturnWhenFull = scenario != "return-disabled";
            settings.Maintenance.CleanupWorkflow = new() { NpcCleanup = true, Auction = true, TransferGold = true, PersonalShop = true };
            settings.Maintenance.BagCleanupAuctionHouseItems.Add(new() { Name = "咒语书", UnitPrice = 10 });
            if (scenario == "name-sale")
            {
                settings.Maintenance.BagCleanupRules.Single(r => r.Key == BagCleanupRuleCatalog.SpellBook).Enabled = false;
                settings.Maintenance.BagCleanupSellItemNameKeywords.Add("咒语书");
            }
            game.Api.InventoryItems = new[] { SaleItem() };
            game.Api.InventoryCapacity = scenario == "capacity-recovered" ? 10 : 1;
            Require(BagCleanupItemMatcher.SelectSellRegistrationItems(game.Api.InventoryItems, settings.Maintenance).Count == 1,
                "overlapping fixture must match NPC sale as well as auction");
            game.Api.AuctionRead = () => throw new Exception("automatic request cannot read auction UI even when sale and auction overlap");
            var logger = new InMemoryRoadhogLogger();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var context = new AccountWorkerContext(config, game.Api, logger, new AccountRuntimeManager(logger), new(), stop.Token);
            var press = game.Input.AfterPress;
            game.Input.AfterPress = key =>
            {
                press?.Invoke(key);
                if (key == "F6") game.Api.Player = game.Api.Player with { Position = new(1000, 0, 0) };
            };
            var followed = new List<string>();
            var runner = new CleanupWorkflowRunner(game.Input,
                scenario == "missing-merchant" ? new InMemorySharedPathStore() : AutomaticCleanupPaths(),
                (_, path, _) =>
                {
                    followed.Add(path);
                    Require(path == "merchant" && game.Input.Keys.Contains("F6") && game.Api.Player.Position!.Value.X == 1000,
                        "NPC path starts only after verified recall, never an auction or stall path");
                    stop.Cancel(); // End at the path boundary; NPC selling has its own integration tests.
                    return Task.FromCanceled<OperationResult>(stop.Token);
                }, new Journal());
            Require(context.CleanupRequests.Request(settings, manual: false).Success, "enqueue through the worker's automatic request boundary");
            var request = context.CleanupRequests.Current!;
            if (scenario == "missing-merchant")
            {
                var rejected = false;
                try { await runner.RunAsync(context, request); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("merchant")) { rejected = true; }
                Require(rejected && followed.Count == 0 && !game.Input.Keys.Contains("F6"),
                    "a genuine NPC sale without a configured route fails before recall");
            }
            else if (scenario is "capacity-recovered" or "return-disabled")
            {
                await runner.RunAsync(context, request);
                Require(followed.Count == 0 && !game.Input.Keys.Contains("F6")
                    && logger.Entries.Any(e => e.EventName == "cleanup_workflow.complete"),
                    "sale matches do not force a town trip when the bag has enough space");
            }
            else
            {
                try { await runner.RunAsync(context, request); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested && followed.Count == 1) { }
                Require(followed.SequenceEqual(new[] { "merchant" }) && game.Input.Keys.Count(k => k == "F6") == 1,
                    "a full bag with overlapping sale and auction rules takes the NPC sale route exactly once");
            }
            Require(request.Settings.Maintenance.CleanupWorkflow is { Auction: false, TransferGold: false, PersonalShop: false }
                && settings.Maintenance.CleanupWorkflow is { Auction: true, TransferGold: true, PersonalShop: true },
                "automatic stage selection preserves the saved manual workflow");
        }
    }

    public static async Task AutomaticDiscardWithSaleStaysLocalAsync()
    {
        var game = new InventoryDiscardTests.Simulation(2);
        var config = AutomaticCleanupConfig(game);
        game.Api.InventoryCapacity = 3;
        game.Api.InventoryItems = game.Api.InventoryItems.Append(SaleItem(2)).ToArray();
        config.ScriptSettings!.Maintenance.CleanupWorkflow.Auction = true;
        var logger = new InMemoryRoadhogLogger();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var context = new AccountWorkerContext(config, game.Api, logger, new AccountRuntimeManager(logger), new(), stop.Token);
        // Missing town routes must not block local discard or send the recovered bag to town.
        var runner = new CleanupWorkflowRunner(game.Input, new InMemorySharedPathStore(),
            (_, _, _) => throw new Exception("recovered capacity cannot visit any town path"), new Journal());
        await runner.RunAsync(context, new(config.ScriptSettings, false));
        Require(game.Removed.Count == 2 && !game.Open && game.Api.InventoryItems.Single().Name == "咒语书", "discard all trash and retain sale item");
        Require(!game.Input.Keys.Any(k => k is "F6" or "F5"), "sale/auction selection does not force recall after local discard");
        Require(logger.Entries.Any(e => e.EventName == "cleanup_workflow.complete"), "local request completes and can resume grinding");
    }

    public static async Task CleanupRecallSafetyAndPositionAsync()
    {
        foreach (var mode in new[] { "automatic-empty-discard", "automatic-after-discard", "manual" })
        {
            var count = mode == "automatic-empty-discard" ? 0 : 1;
            var game = new InventoryDiscardTests.Simulation(count);
            var config = AutomaticCleanupConfig(game);
            game.Api.InventoryCapacity = count + 1;
            game.Api.InventoryItems = game.Api.InventoryItems.Append(SaleItem(count)).ToArray();
            Require(BagCleanupItemMatcher.SelectSellRegistrationItems(game.Api.InventoryItems, config.ScriptSettings!.Maintenance).Count == 1, "fixture must include an NPC sale candidate");
            var logger = new InMemoryRoadhogLogger();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var recall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var traveled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var press = game.Input.AfterPress;
            game.Input.AfterPress = key =>
            {
                if (key == "F6") recall.TrySetResult();
                else press?.Invoke(key);
            };
            if (mode == "manual")
            {
                game.Api.TargetEntityId = 10;
                game.Api.TargetCurrentHp = 100;
                game.Api.TargetIsTargetingLocalPlayer = true;
            }
            var context = new AccountWorkerContext(config, game.Api, logger, new AccountRuntimeManager(logger), new(), stop.Token);
            var runner = new CleanupWorkflowRunner(game.Input, AutomaticCleanupPaths(), (_, name, _) =>
            {
                Require(name == "merchant" && recall.Task.IsCompleted && game.Api.Player.Position!.Value.X == 1000, "merchant travel requires observed recall position");
                Require(game.Removed.Count == count && !game.Open, "discard completes before merchant path");
                traveled.TrySetResult();
                stop.Cancel();
                return Task.FromCanceled<OperationResult>(stop.Token);
            }, new Journal());
            var work = runner.RunAsync(context, new(config.ScriptSettings!, mode == "manual"));
            try
            {
                if (mode == "manual")
                {
                    while (!logger.Entries.Any(e => e.EventName == "bag_cleanup.safe_wait"))
                    { if (work.IsCompleted) await work; await Task.Delay(5, stop.Token); }
                    Require(!recall.Task.IsCompleted && game.Removed.Count == 0, "manual waits for safety before recall and before discard");
                    game.Api.TargetEntityId = 0;
                }
                await recall.Task.WaitAsync(stop.Token);
                Require(game.Removed.Count == (mode == "manual" ? 0 : count), "automatic discards before recall; manual recalls before discard");
                await Task.Delay(250, stop.Token);
                Require(!traveled.Task.IsCompleted && !work.IsCompleted, "keypress without changed position cannot start merchant path");
                game.Api.Player = game.Api.Player with { Position = new(1000, 0, 0) };
                try { await work; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                Require(traveled.Task.IsCompletedSuccessfully, "confirmed recall releases merchant path");
                Require(game.Input.Keys.Count(k => k == "F6") == 1, "configured cleanup recall key is pressed once");
            }
            catch (OperationCanceledException)
            {
                throw new Exception(mode + " timed out; removed=" + game.Removed.Count + "; keys=" + string.Join(",", game.Input.Keys) +
                    "; events=" + string.Join(",", logger.Entries.TakeLast(10).Select(e => e.EventName)));
            }
            finally { stop.Cancel(); try { await work; } catch (OperationCanceledException) { } }
        }
    }

    public static async Task LocalDiscardDoesNotConsumeTownCooldownAsync()
    {
        var game = new InventoryDiscardTests.Simulation(1);
        var config = AutomaticCleanupConfig(game);
        game.Api.InventoryCapacity = 2;
        var logger = new InMemoryRoadhogLogger();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var recall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var press = game.Input.AfterPress;
        game.Input.AfterPress = key => { if (key == "F6") recall.TrySetResult(); else press?.Invoke(key); };
        var context = new AccountWorkerContext(config, game.Api, logger, new AccountRuntimeManager(logger), new() { TickInterval = TimeSpan.FromMilliseconds(1) }, stop.Token);
        var paths = AutomaticCleanupPaths();
        var runner = new CleanupWorkflowRunner(game.Input, paths, (_, _, _) => throw new Exception("unconfirmed recall cannot travel"), new Journal());
        var semi = new SemiAutoCombatController(game.Input);
        var combat = new StationaryCombatController(game.Input, semi, paths);
        var work = new DefaultAccountWorkerLoop(game.Input, semi, combat, cleanupWorkflow: runner).RunAsync(context);
        try
        {
            while (!logger.Entries.Any(e => e.EventName == "cleanup_workflow.complete") || context.CleanupRequests.Current != null)
            { if (work.IsCompleted) await work; await Task.Delay(5, stop.Token); }
            Require(game.Removed.Count == 1 && !recall.Task.IsCompleted, "first request recovers capacity locally");
            game.Api.InventoryItems = new[] { SaleItem(0), SaleItem(1) };
            await recall.Task.WaitAsync(stop.Token);
            Require(!logger.Entries.Any(e => e.EventName == "cleanup_workflow.failed_continuing"), "later full bag can recall immediately instead of consuming full-cleanup cooldown");
        }
        finally { stop.Cancel(); try { await work; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { } }
    }
}
