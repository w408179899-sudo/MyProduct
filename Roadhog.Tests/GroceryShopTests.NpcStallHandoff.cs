using Roadhog.Application.SemiAuto;
using Roadhog.Application.StationaryCombat;
using Roadhog.Application.Trading;
using Roadhog.Application.Workers;
using Roadhog.Core.Accounts;
using Roadhog.Core.Model;

internal static partial class GroceryShopTests
{
    private static void AddNpcStallGoods(Trip trip, uint id, string name, int slot, ulong vendorPrice)
    {
        trip.Api.InventoryItems = trip.Api.InventoryItems.Append(
            new InventoryItemSnapshot(2, id, name, 3, slot, false, VendorSellUnitPrice: vendorPrice)).ToArray();
    }

    public static async Task NpcStallAfterRegistrationTimeoutAsync()
    {
        foreach (var trigger in new[] { GroceryShopTrigger.Manual, GroceryShopTrigger.Scheduled, GroceryShopTrigger.Backpack })
        {
            using var trip = new Trip();
            NpcMode(trip);
            var settings = trip.Config.ScriptSettings!;
            settings.Maintenance.BagCleanupEnabled = true;
            settings.Maintenance.BagCleanupSellItemNameKeywords.Add("goods");
            trip.Api.InventoryCapacity = 3;
            trip.BulkJunkIds.Add(13);
            AddNpcStallGoods(trip, 13, "goods first", 2, 20000);
            var read = trip.Api.InventoryInteractionRead!;
            var staleHover = false;
            var timedOut = false;
            trip.Api.InventoryInteractionRead = () =>
            {
                var ui = read();
                staleHover = !timedOut && trip.NpcBatches.Count == 1 && trip.Api.NpcTradeRead!().IsSelling && ui.HoveredInstanceId == 12;
                return staleHover ? ui with { HoveredInstanceId = 0 } : ui;
            };
            trip.DelayOverride = (ms, _) =>
            {
                if (ms == 100 && staleHover && !timedOut)
                {
                    timedOut = true;
                    throw new TradingActions.ConfirmationTimeoutException();
                }
                return Task.CompletedTask;
            };
            var request = new CleanupRequest(settings, trigger == GroceryShopTrigger.Manual) { GroceryTrigger = trigger };
            await trip.Runner().RunAsync(trip.Context, request);
            Check(timedOut && trip.NpcSubmittedItems.Single().SequenceEqual(new ulong[] { 13 }),
                "registration timeout preserves the confirmed NPC batch without submitting the next one: " + trigger);
            Check(request.SoldOutConfirmed && trip.ShopStarts == 1 && trip.Success.Saves == 1 && !trip.Api.InventoryItems.Any(i => i.InstanceId == 12),
                "the same cleanup switches to stall and sells the remaining eligible item: " + trigger);
        }

        using var late = new Trip();
        NpcMode(late);
        late.BulkJunkIds.Add(13);
        AddNpcStallGoods(late, 13, "goods first", 6, 20000);
        late.AddDiscardCandidates(3);
        var readNpc = late.Api.NpcTradeRead!;
        var registrationPending = false;
        var registrationTimedOut = false;
        late.Api.NpcTradeRead = () =>
        {
            var ui = readNpc();
            if (registrationTimedOut || ui.Basket.Count != 3) return ui;
            registrationPending = true;
            return ui with { Basket = ui.Basket.Take(2).ToArray() };
        };
        late.DelayOverride = (ms, _) =>
        {
            if (ms == 100 && registrationPending && !registrationTimedOut)
            {
                registrationTimedOut = true;
                throw new TradingActions.ConfirmationTimeoutException();
            }
            return Task.CompletedTask;
        };
        var lateRequest = new CleanupRequest(late.Config.ScriptSettings!, true) { GroceryTrigger = GroceryShopTrigger.Manual };
        await late.Runner().RunAsync(late.Context, lateRequest);
        Check(registrationTimedOut && late.NpcSubmittedItems.Single().SequenceEqual(new ulong[] { 13 }) &&
            late.Api.InventoryItems.Count(i => i.InstanceId is >= 100 and <= 102) == 3 && lateRequest.SoldOutConfirmed,
            "cancel a partially registered batch, including a late final entry, before opening the stall");
    }

    public static async Task NpcStallAfterUncertainSubmissionAsync()
    {
        using var trip = new Trip();
        NpcMode(trip);
        var settings = trip.Config.ScriptSettings!;
        trip.BulkJunkIds.Add(13);
        trip.FailNpcSubmit = true;
        AddNpcStallGoods(trip, 13, "goods uncertain", 2, 20000);
        var settlementChecks = 0;
        trip.DelayOverride = (ms, _) =>
        {
            if (ms == 30000 && trip.Events.Contains("sold_out"))
            {
                Check(trip.Success.Saves == 0 && !trip.Api.InventoryItems.Any(i => i.InstanceId == 12),
                    "unrelated goods sell, but their proceeds never settle the uncertain NPC batch");
                switch (++settlementChecks)
                {
                    case 1: trip.Api.InventoryItems = trip.Api.InventoryItems.Where(i => i.InstanceId != 13).ToArray(); break;
                    case 2: trip.Api.InventoryMoney += 100; break;
                    default: throw new InvalidOperationException("the delayed NPC sale should now have settled");
                }
            }
            return Task.CompletedTask;
        };
        var request = new CleanupRequest(settings, true) { GroceryTrigger = GroceryShopTrigger.Manual };
        await trip.Runner().RunAsync(trip.Context, request);
        Check(trip.NpcSubmittedItems.Single().SequenceEqual(new ulong[] { 13 }) && trip.Confirms == 1 && trip.ShopStarts == 1,
            "never submit the uncertain item as either another NPC sale or a stall listing");
        Check(settlementChecks == 2 && request.SoldOutConfirmed && trip.Success.Saves == 1,
            "record completion only after the unrelated stall sale and delayed NPC inventory and money evidence");
    }

    public static async Task NpcStallAfterAllNpcGoodsSoldAsync()
    {
        foreach (var npcRouteExists in new[] { true, false })
        {
            using var trip = new Trip();
            AddNpcStages(trip);
            var settings = trip.Config.ScriptSettings!;
            if (!npcRouteExists) settings.Paths.MaintenancePathName = "missing NPC route";
            var request = new CleanupRequest(settings, true) { GroceryTrigger = GroceryShopTrigger.Manual };
            await trip.Runner().RunAsync(trip.Context, request);
            Check(trip.NpcBatches.Count == (npcRouteExists ? 3 : 0) && trip.ShopStarts == 1 && trip.Success.Saves == 1 && request.SoldOutConfirmed,
                "the stall handles existing goods both when NPC sales finish and when the NPC route fails");
        }
    }

    public static async Task NpcStallResumesAfterUiFaultAsync()
    {
        foreach (var fault in new[] { "close", "return", "stop" })
        {
            using var trip = new Trip();
            AddNpcStages(trip);
            trip.RejectNpcBatch = 2;
            trip.NpcRoute.Points[1].X = 1200;
            var read = trip.Api.InventoryInteractionRead!;
            var faultActive = false;
            var openedForClose = false;
            var injected = false;
            trip.Api.InventoryInteractionRead = () =>
            {
                if (injected || !trip.Logger.Entries.Any(e => e.EventName == "grocery_shop.npc_sale.complete")) return read();
                if (fault != "return")
                {
                    if (!openedForClose && !trip.BagOpen)
                    {
                        openedForClose = true;
                        trip.Input.AfterPress!("I");
                    }
                    faultActive = true;
                    return read() with { IsOpen = true };
                }
                var ui = read();
                faultActive = ui.IsOpen && ui.HoveredInstanceId == 11;
                return faultActive ? ui with { HoveredInstanceId = 0 } : ui;
            };
            trip.DelayOverride = (ms, token) =>
            {
                if (ms == 100 && faultActive && !injected)
                {
                    injected = true;
                    throw new TradingActions.ConfirmationTimeoutException();
                }
                if (fault == "stop" && ms == 1000 && injected)
                {
                    trip.Stop.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                return Task.CompletedTask;
            };
            var request = new CleanupRequest(trip.Config.ScriptSettings!, true) { GroceryTrigger = GroceryShopTrigger.Manual };
            var stopped = fault == "stop";
            try { await trip.Runner().RunAsync(trip.Context, request); }
            catch (OperationCanceledException) when (stopped && trip.Stop.IsCancellationRequested) { }
            Check(injected && trip.NpcBatches.Count == 2 && trip.ShopStarts == (stopped ? 0 : 1) && request.SoldOutConfirmed == !stopped,
                "continue the same stall task after a temporary UI fault without revisiting the merchant: " + fault);
            if (stopped) Check(trip.Stop.IsCancellationRequested && trip.ScrollClicks == 1 && trip.Success.Saves == 0,
                "Stop cancels the handoff recovery before a second recall or a stall submission");
        }
    }

    public static async Task NpcStallObservesScrollAfterInputFaultAsync()
    {
        using var trip = new Trip();
        AddNpcStages(trip);
        trip.RejectNpcBatch = 2;
        trip.NpcRoute.Points[1].X = 1200;
        trip.AfterScrollClick = () =>
        {
            if (trip.ScrollClicks == 2) throw new IOException("input disconnected after sending the stall return click");
        };
        var request = new CleanupRequest(trip.Config.ScriptSettings!, true) { GroceryTrigger = GroceryShopTrigger.Manual };
        await trip.Runner().RunAsync(trip.Context, request);
        Check(trip.ScrollClicks == 2 && trip.NpcBatches.Count == 2 && trip.ShopStarts == 1 && request.SoldOutConfirmed,
            "observe the scroll that may have reached the game instead of replaying it or the NPC trip");
    }

    public static async Task NpcStallWorkerResumesAfterCombatAsync()
    {
        using var trip = new Trip();
        AddNpcStages(trip);
        trip.RejectNpcBatch = 2;
        trip.NpcRoute.Points[1].X = 1200;
        var settings = trip.Config.ScriptSettings!;
        settings.MainMode = trip.Config.MainMode = AccountMainMode.SemiAuto;
        trip.AfterScrollClick = () =>
        {
            if (trip.ScrollClicks != 2) return;
            trip.Scenario = "attack";
            trip.Api.Player = trip.Api.Player with { CurrentHp = trip.Api.Player.CurrentHp - 1 };
        };
        var context = trip.Context;
        Check(context.CleanupRequests.Request(settings, false, groceryTrigger: GroceryShopTrigger.Scheduled).Success,
            "schedule accepts the NPC-first request");
        var request = context.CleanupRequests.Current;
        var paths = new InMemorySharedPathStore(trip.Route, trip.NpcRoute);
        var semi = new SemiAutoCombatController(trip.Input);
        var loop = new DefaultAccountWorkerLoop(trip.Input, semi, new StationaryCombatController(trip.Input, semi, paths),
            cleanupWorkflow: trip.Runner());
        var worker = loop.RunAsync(context);
        async Task Until(Func<bool> condition)
        {
            while (!condition())
            {
                if (worker.IsCompleted) await worker;
                await Task.Delay(10, trip.Stop.Token);
            }
        }

        try
        {
            await Until(() => trip.Logger.Entries.Any(e => e.EventName == "grocery_shop.schedule.return_interrupted"));
            Check(ReferenceEquals(context.CleanupRequests.Current, request) && trip.ShopStarts == 0,
                "combat defers the existing request during the stall recall");
            trip.Scenario = "success";
            trip.Api.TargetEntityId = 0;
            trip.Api.TargetIsTargetingLocalPlayer = false;
            trip.Now = trip.Now.AddSeconds(11);
            await Until(() => context.CleanupRequests.StandaloneShopRestartRequestId.HasValue);
            Check(trip.NpcBatches.Count == 2 && trip.ScrollClicks == 2 && trip.ShopStarts == 1 && trip.Success.Saves == 1,
                "the worker resumes the original scroll and opens the stall without returning to NPC");
        }
        finally
        {
            trip.Stop.Cancel();
            try { await worker; }
            catch (OperationCanceledException) when (trip.Stop.IsCancellationRequested) { }
        }
    }
}
