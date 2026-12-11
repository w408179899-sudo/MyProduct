using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task AutomaticAuctionLastAsync(string scenario)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var merchant = Merchant(3488, 40);
        var repair = Merchant(3290, 65) with { SellsGoods = false };
        var auctioneer = new CleanupNpcBinding(8673, "拍卖师萨苏恩", 1)
            { CanAuction = true, SellsGoods = false, Position = new(110, 0, 0) };
        var auctionPoint = auctioneer.Position!.Value;
        var stairs = new HuntRoutePoint(92, 18, 22);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var filter = new BagFilterSettings { Auction = ["皮革"] };
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) => to == auctionPoint || from.Point == auctionPoint
                ? new CoordinateRoute(from.MapId, from.Point, [stairs, to], 150)
                    { DetailedGround = true, JumpWaypoints = from.Point == auctionPoint ? [0] : [] }
                : GroundRoute(from, to)
        };
        var bot = new HuntController(Settings with
        {
            Maintenance = new()
            {
                CleanupNpc = merchant with { CanRepair = false }, RepairNpc = repair,
                AuctionNpc = scenario == "unbound" ? null : auctioneer, BagFilter = filter
            }
        }, game, logger, [], [], clock, navigation, service);
        var unconfirmed = new BagItem(Guid.NewGuid(), 12, "皮革", 0, null, 1, 1);
        service.OnService = (npc, _, _) =>
        {
            service.Supplies = Supplies(free: 7, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [],
                npc == repair && scenario == "merchant_unconfirmed" ? unconfirmed : null));
        };
        service.OnAuction = (expected, npc, appliedFilter) =>
        {
            Check(expected.Session == game.World.Session && game.World.Position.Point == npc.Position && npc == auctioneer &&
                appliedFilter == filter && !service.WindowOpen, "商人全部关窗后才在绑定拍卖师处执行上架。");
            return scenario is "pending" or "pending_recovers"
                ? new(1, 0, 0, Pending: unconfirmed)
                : new AuctionListingResult(2, 2, 21) { WindowClosed = true };
        };

        if (scenario is "pending" or "pending_recovers")
        {
            await TickUntilAsync(bot, clock, () => service.Events.Contains("auction:8673"));
            for (var tick = 0; tick < 4; tick++)
            {
                clock.Advance(3000);
                await bot.TickAsync(default);
            }
            Check(game.World.Position.Point == auctioneer.Position && !logger.Entries.Any(entry =>
                entry.EventName == "hunt.maintenance.resumed"), "上架结果待确认时保留拍卖窗口和现场。");
            Check(service.AuctionCloseInputs == 0, "上架待确认时不发出关窗输入。");
            if (scenario == "pending_recovers") service.AuctionPostConfirmed = true;
            else service.AuctionWindowClosed = true;
        }

        await TickUntilAsync(bot, clock, () => logger.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        string[] merchantSteps = ["open:3488", "service:3488", "close:3488", "open:3290", "service:3290", "close:3290"];
        var expectedSteps = scenario is "unbound" or "merchant_unconfirmed" ? merchantSteps : [.. merchantSteps, "auction:8673"];
        Check(service.Events.SequenceEqual(expectedSteps), $"实际整备顺序：{string.Join(", ", service.Events)}");
        Check(game.World.Position.Point == Start, "拍卖行最后一站处理后返回原挂机点。");
        if (scenario == "pending_recovers")
            Check(service.AuctionConfirmationChecks > 0 && service.AuctionCloseInputs == 1 &&
                logger.Entries.Any(entry => entry.EventName == "hunt.maintenance.auction_reconciled"),
                "核对迟到的原单后只关窗一次，并自动返程。");
        if (scenario == "listed")
        {
            var toAuction = game.Moves[^2];
            var fromAuction = game.Moves[^1];
            Check(toAuction.Route.Points.SequenceEqual([stairs, auctionPoint]) && toAuction.JumpWaypoints.Count == 0 &&
                fromAuction.Route.Points.SequenceEqual([stairs, Start]) && fromAuction.JumpWaypoints.SequenceEqual([0]) &&
                toAuction.CornerReachDistance == .45m && fromAuction.CornerReachDistance == .45m,
                "自动整备进拍卖行和返程都保留 A* 楼梯转角、分段航点及单向过渡跳跃。");
        }
    }

    internal static async Task ManualAuctionTravelAsync(string scenario)
    {
        var game = new Fake { World = FrameWorld() with { OnTaxi = false } };
        var merchant = Merchant(3488, 10);
        var auctioneer = new CleanupNpcBinding(8673, "拍卖师萨苏恩", 1)
            { CanAuction = true, SellsGoods = false, Position = new(110, 10, 21) };
        var goal = auctioneer.Position!.Value;
        var approach = goal with { X = 106, Z = 20 };
        var tower = new HuntRoutePoint(60, 15, 54);
        var blockedAt = new HuntRoutePoint(70, 14, 45);
        var settings = new MaintenanceSettings
        {
            CleanupNpc = merchant, AuctionNpc = scenario == "unbound" ? null : auctioneer,
            BagFilter = scenario is "listing_not_run" or "listed" ? new() { Auction = ["皮革"] } : new()
        };
        var original = game.World.Session;
        var sale = new MerchantSaleResult(1, [new BagItem(Guid.NewGuid(), 12, "皮革", 0, null, 1, 1)], [], null)
        {
            Repair = scenario == "unconfirmed" ? RepairOutcome.Unconfirmed : RepairOutcome.Repaired,
            Arrows = ArrowSupplyOutcome.Full
        };
        var steps = new List<string>();
        var planner = new FakeHuntNavigation
        {
            MaintenanceLeg = (start, target, reach) =>
            {
                var expectedStart = game.Moves.Count == 0 ? merchant.Position : blockedAt;
                Check(start.Point == expectedStart && target == goal && reach >= 5,
                    "最后一段以整备后角色坐标为起点，规划到拍卖师附近。");
                steps.Add("plan");
                if (start.Point == blockedAt) return new(start.MapId, start.Point, [approach], 55);
                return scenario == "unreachable" ? null :
                    new(start.MapId, start.Point, [tower, approach], 125) { DetailedGround = true, JumpWaypoints = [0] };
            }
        };
        game.OnMove = () => steps.Add("walk");
        game.OnFace = () =>
        {
            Check(game.World.Position.Point == approach && game.FacedPoints[^1] == goal,
                "停在拍卖师附近后，以拍卖师坐标为转向目标。");
            steps.Add("face");
            if (scenario == "face_session_changed")
                game.World = game.World with { Session = original with { ProcessId = 999 } };
        };
        if (scenario == "face_blocked") game.FaceOutcome = HuntMove.Blocked;
        if (scenario == "replan")
        {
            game.FollowMovement = (_, _, _) =>
            {
                steps.Add("walk");
                if (game.Moves.Count == 1)
                {
                    game.World = game.World with { Position = Position(blockedAt) };
                    throw new RouteWalkBlockedException("楼梯中途受阻。");
                }
                game.World = game.World with { Position = Position(approach) };
                return Task.FromResult(HuntMove.Arrived);
            };
        }
        using var cancellation = new CancellationTokenSource();
        var result = await DmaMerchantSale.CompleteManualMaintenanceAsync(settings, original, async token =>
        {
            steps.Add("sale");
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            game.World = game.World with { Position = Position(merchant.Position!.Value) };
            if (scenario == "session_changed") game.World = game.World with { Session = original with { ProcessId = 999 } };
            steps.Add("maintenance_completed");
            return sale;
        }, game, planner, (world, _) =>
        {
            Check(world.Session == original && world.Position.Point == merchant.Position,
                "只关闭本次整备确认的商人窗口。");
            steps.Add("close");
            return Task.FromResult(scenario != "close_failed");
        }, NoOpAppLogger.Instance, cancellation.Token, scenario == "listing_not_run" ? null : (world, binding, filter, _) =>
        {
            Check(world.Session == original && binding == auctioneer && filter.Auction!.SequenceEqual(["皮革"]) &&
                game.PreciselyFacedPoints.SequenceEqual([goal]), "绑定 NPC 到位并对准后才能进入上架流程。");
            steps.Add("list");
            return Task.FromResult(new AuctionListingResult(2, 2, 21));
        });
        Check(result.Sold.SequenceEqual(sale.Sold) && result.Repair == sale.Repair,
            "拍卖行阶段不覆盖前面已经确认的整备结果。");
        var expected = scenario switch
        {
            "arrived" or "face_blocked" or "face_session_changed" or "listing_not_run" =>
                new[] { "sale", "maintenance_completed", "close", "plan", "walk", "face" },
            "listed" => ["sale", "maintenance_completed", "close", "plan", "walk", "face", "list"],
            "replan" => ["sale", "maintenance_completed", "close", "plan", "walk", "plan", "walk", "face"],
            "unreachable" => ["sale", "maintenance_completed", "close", "plan"],
            "close_failed" => ["sale", "maintenance_completed", "close"],
            _ => ["sale", "maintenance_completed"]
        };
        Check(steps.SequenceEqual(expected), $"手动整备末段顺序错误。实际：{string.Join(", ", steps)}");
        if (scenario == "arrived")
            Check(game.World.Position.Point == approach && game.Moves.Single().JumpWaypoints.SequenceEqual([0]) &&
                game.PreciselyFacedPoints.SequenceEqual([goal]),
                "共用执行器保留楼梯跳跃标记，并在抵达后对准拍卖师。");
        Check(scenario switch
        {
            "arrived" or "replan" => result.AuctionTravel is { Auctioneer: "拍卖师萨苏恩", Failure: null },
            "listing_not_run" => result.AuctionTravel is { Failure: null, Listing.Failure.Length: > 0 },
            "listed" => result.AuctionTravel is { Failure: null, Listing: { Listed: 2, Quantity: 21, Failure: null } },
            "unbound" or "unconfirmed" => result.AuctionTravel is null,
            _ => result.AuctionTravel is { Failure.Length: > 0 }
        }, "拍卖行行程状态应区分成功、跳过和失败。");
    }

    internal static async Task ManualAuctionQueueAsync(bool confirmed)
    {
        var first = new BagItem(Guid.NewGuid(), 1, "中皮", 0, null, 2, 20);
        var second = first with { Id = Guid.NewGuid(), Slot = 3, Quantity = 4 };
        var third = first with { Id = Guid.NewGuid(), Slot = 4, Quantity = 1 };
        var protectedItem = first with { Id = Guid.NewGuid(), Name = "已保留中皮" };
        var manual = first with { Id = Guid.NewGuid(), Name = "手动中皮" };
        var discard = first with { Id = Guid.NewGuid(), Name = "破损中皮" };
        var filter = new BagFilterSettings
        {
            Auction = ["中皮", "手动中皮"], Keep = ["已保留"], Discard = ["破损"],
            AuctionPriceModes = new Dictionary<string, AuctionPriceMode> { ["手动中皮"] = AuctionPriceMode.Manual }
        }.Normalize();
        List<(Guid Id, uint Quantity)> attempts = [];
        var result = await DmaAuctionListing.RunQueueAsync(new([first, protectedItem, manual, discard, second, third]), filter,
            (item, _) =>
            {
                attempts.Add((item.Id, item.Quantity));
                if (!confirmed && item == second) return Task.FromResult(new AuctionItemResult(null, true, "上架未确认"));
                var post = item == first ? new AuctionPostConfirmation(item with { Quantity = 19 }, 1) : new(null, item.Quantity);
                return Task.FromResult(new AuctionItemResult(post, true, null));
            }, default);
        Check(result.Candidates == 3 && result.Listed == (confirmed ? 3 : 1) && result.Quantity == (confirmed ? 25 : 20),
            "上架计数只包含已确认数量，按配置保留、丢弃和其他定价模式均不能进入最低价队列。");
        Check(attempts.Take(3).SequenceEqual([(first.Id, 20u), (first.Id, 19u), (second.Id, 4u)]) &&
            (confirmed ? attempts.Count == 4 && attempts[^1].Id == third.Id && result.Pending is null :
                attempts.Count == 3 && result.Pending == second), "未确认的提交不能重发，也不能继续处理后一个背包格。");
    }

    internal static async Task ManualMerchantApproachAsync()
    {
        var game = new Fake();
        var vendor = Merchant(3158, 55);
        var destination = vendor.Position!.Value;
        var curve = destination with { X = destination.X - 8, Y = destination.Y + 12 };
        var arrival = destination with { X = destination.X - 1 };
        var planner = new FakeHuntNavigation
        {
            Near = (start, goal, reach) =>
            {
                Check(goal == destination && reach is > 0 and < 4, "A* 应规划到已绑定商人的可交互范围。");
                return new(start.MapId, start.Point, [curve, arrival], 76);
            }
        };

        var reached = await Approach();
        Check(reached.Position.Point == arrival && game.Moves.Single().PreciseNavigation &&
            game.Moves.Single().Route.Points.SequenceEqual([curve, arrival]), "从当前位置走完 A* 航点并核对到达。");
        await Approach();
        Check(game.Moves.Count == 1 && planner.StartCalls == 1, "已在商人范围内直接整备。");

        game.World = FrameWorld();
        planner.Near = (_, _, _) => null;
        await Reject();
        Check(game.Moves.Count == 1, "没有路径时不能直走或继续整备。");

        planner.Near = (start, _, _) => new(start.MapId, start.Point, [curve, arrival], 76);
        game.OnMove = () => game.World = game.World with { Session = game.World.Session with { ProcessId = 987 } };
        await Reject();
        Check(game.Moves.Count == 2, "换会话时终止寻路。");
        game.World = FrameWorld();
        game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Arrived);
        await Reject();
        Check(game.Moves.Count == 3 && game.World.Position.Point != arrival, "执行器报告成功也要复核实际抵达。");

        game.World = FrameWorld() with { Position = FrameWorld().Position with { MapId = 2 } };
        await Reject();
        Check(planner.StartCalls == 4 && game.Moves.Count == 3, "商人不在同一张地图时不规划也不走路。");

        Task<HuntWorld> Approach() => DmaMerchantSale.ApproachMerchantAsync(vendor, game, planner, game.World, default);

        async Task Reject()
        {
            try { await Approach(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("未确认抵达时应停止整备。");
        }
    }

    internal static async Task MaintenanceWaitsForLevelThreeAsync()
    {
        foreach (var mode in new[] { HuntMode.Stationary, HuntMode.Path, HuntMode.Free })
        {
            var clock = new Clock();
            var vendor = Merchant(3158, 55);
            var hunter = mode != HuntMode.Stationary;
            var game = FreeGame(FreeMonster("新手怪", 2, 5));
            var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 200) with { NeedsRepair = true } };
            var bot = new HuntController(Settings with
            {
                Mode = mode, HunterEnabled = hunter, FreeHunt = new() { Start = new(1, Start) },
                Maintenance = new() { CleanupNpc = vendor, ArrowNpc = vendor, RepairNpc = vendor }
            }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

            foreach (var level in new int?[] { 1, 2, null })
            {
                game.World = game.World with { PlayerLevel = level };
                clock.Advance(3000);
                await bot.TickAsync(default);
                Check(game.Moves.Count == 0 && service.Events.Count == 0,
                    $"{mode} 的等级 {level?.ToString() ?? "未确认"} 即使满包、缺箭、低耐久也不前往商人。");
            }
            Check(game.Inputs.Contains(HuntInput.SelectEnemy), $"{mode} 的低级角色仍会选怪。");

            game.World = game.World with { PlayerLevel = 3 };
            game.Monsters = new(Scope, []);
            await bot.TickAsync(default);
            Check(game.World.Position.Point == vendor.Position && game.Moves.Count == 1,
                $"{mode} 确认升到 3 级后的下一轮即可前往商人。");
            await TickUntilAsync(bot, clock, () => service.Work.Count == 1);
            var expectedServices = MerchantServices.Sale | MerchantServices.Repair;
            if (hunter) expectedServices |= MerchantServices.Arrows;
            Check(service.Work.Single() == expectedServices,
                $"{mode} 的 3 级角色可以执行原商人整备服务。");
        }
    }

    internal static async Task MaintenanceResumesArrowSupplyAtLevelSevenAsync()
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        game.World = game.World with { PlayerLevel = 6 };
        var vendor = Merchant(3158, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 4, arrows: 600) };
        var bot = new HuntController(Settings with
        {
            HunterEnabled = true,
            Maintenance = new() { ArrowNpc = vendor, ArrowRestockThreshold = 600 }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

        await bot.TickAsync(default);
        Check(game.Moves.Count == 0 && service.Events.Count == 0, "6 级已带 600 支箭，不为补箭回商人。");

        clock.Advance(2100);
        game.World = game.World with { PlayerLevel = 7 };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.World.Position.Point == vendor.Position,
            "同一个挂机会话升到 7 级时，箭袋有余位且达到补箭阈值即可出发。");
        await TickUntilAsync(bot, clock, () => service.Work.Count == 1);
        Check(service.Work.Single().HasFlag(MerchantServices.Arrows), "升到 7 级后，整备服务包含补箭。");
    }

    internal static async Task MaintenanceRoundTripAsync(bool full)
    {
        var clock = new Clock();
        var start = new HuntRoutePoint(40, 0, 0);
        var workPoint = new HuntRoutePoint(45, 5, 0);
        var vendor = Merchant(3488, 100);
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var nav = new FakeHuntNavigation();
        var service = new MaintenanceFake(game);
        var settings = Settings with
        {
            Mode = HuntMode.Free, HunterEnabled = true,
            FreeHunt = new() { Start = new(1, start) },
            Maintenance = new() { CleanupNpc = vendor, ArrowNpc = vendor }
        };
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, nav, service);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == start && nav.StartCalls == 1, "原始挂机入口先用 A* 到配置的起点。");
        game.World = game.World with { Position = Position(workPoint) };
        service.Supplies = Supplies(free: full ? 0 : 4, arrows: full ? 1400 : 200);
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 4, arrows: full ? 1900 : 2000, quiverFreeSlots: 0);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null)
                { Repair = RepairOutcome.Repaired, Arrows = full ? ArrowSupplyOutcome.NoFreeSlots : ArrowSupplyOutcome.Full });
        };
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == workPoint && service.Events.Contains("close:3488"));
        Check(game.Moves.Select(move => move.Route.Points[^1]).SequenceEqual([start, vendor.Position!.Value, workPoint]) &&
            game.Moves.All(move => move.PreciseNavigation), "三段移动都沿 A*，整备后返回实际出发的挂机位置。");
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]) &&
            service.Work.SequenceEqual([MerchantServices.Sale | MerchantServices.Repair | MerchantServices.Arrows]),
            "满包或恰好达到缺箭阈值时，同一商人只开窗整备一次。");

        var monster = FreeMonster("整备后可打", 15, 48);
        game.Monsters = new(Scope, [monster with { Position = workPoint with { X = 48 } }]);
        await bot.TickAsync(default);
        Check(game.Inputs.Contains(HuntInput.SelectEnemy), "回到原挂机区域后继续选怪。");
    }

    internal static async Task MaintenanceRoutesAndDestinationsAsync()
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        game.World = game.World with { HasActivePet = true };
        var cleanup = Merchant(3488, 80);
        var arrow = Merchant(3489, 120);
        var anchor = new HuntRoutePoint(40, 0, 0);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 1400) };
        var settings = Settings with
        {
            HunterEnabled = true,
            CleanupRoute = new() { MapId = 1, CleanupNpc = cleanup with { Position = null }, Points = [anchor, cleanup.Position!.Value] },
            Maintenance = new() { ArrowNpc = arrow, ArrowRestockThreshold = 0 }
        };
        service.OnService = (npc, _, _) =>
        {
            service.Supplies = npc.EntryId == cleanup.EntryId ? Supplies(free: 2, arrows: 1400) : Supplies(free: 2, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var nav = new FakeHuntNavigation();
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, nav, service);
        await TickUntilAsync(bot, clock, () => game.Moves.Count == 4);
        Check(game.Moves.Select(move => move.Route.Points[^1])
            .SequenceEqual([anchor, cleanup.Position!.Value, arrow.Position!.Value, Start]),
            "旧清包路径保留手工路点顺序，分别拜访清包和弓箭商人，再回原地。");
        Check(service.Work.SequenceEqual([MerchantServices.Sale | MerchantServices.Repair, MerchantServices.Arrows]) &&
            service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488", "open:3489", "service:3489", "close:3489"]),
            "满包出发时先出售并修理，箭量高于回程阈值也会顺路补满。");
    }

    internal static async Task MaintenanceBuysArrowsAtCleanupBeforeSeparateRepairAsync()
    {
        var game = MaintenanceGame();
        game.World = game.World with { HasActivePet = true };
        var clock = new Clock();
        var cleanup = Merchant(3488, 55);
        var repair = Merchant(3490, 90) with { SellsGoods = false };
        var service = new MaintenanceFake(game)
        {
            Supplies = Supplies(free: 0, arrows: 1400) with { NeedsRepair = true }
        };
        service.OnService = (_, work, _) =>
        {
            if (work.HasFlag(MerchantServices.Sale)) service.Supplies = service.Supplies with { FreeBagSlots = 5 };
            if (work.HasFlag(MerchantServices.Arrows)) service.Supplies = service.Supplies with { Arrows = new(2000, 10) };
            if (work.HasFlag(MerchantServices.Repair)) service.Supplies = service.Supplies with { NeedsRepair = false };
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var bot = new HuntController(Settings with
        {
            HunterEnabled = true,
            Maintenance = new() { CleanupNpc = cleanup, ArrowNpc = cleanup, RepairNpc = repair }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start && service.Events.Contains("close:3488"));

        Check(service.Work.SequenceEqual([MerchantServices.Sale | MerchantServices.Arrows, MerchantServices.Repair]),
            $"清包商人即使能修理，也应在同一窗口出售并补箭，再去绑定的修理商人。实际服务：{string.Join(", ", service.Work)}。");
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488", "open:3490", "service:3490", "close:3490"]),
            "清包和补箭共用一次开窗，关窗之后才访问修理商人。");
        Check(game.Moves.Select(move => move.Route.Points[^1]).SequenceEqual([cleanup.Position!.Value, repair.Position!.Value, Start]),
            "先到出售和补箭商人，再到修理商人，最后返回挂机点。");
    }

    internal static async Task MaintenanceVisitsRepairAndArrowVendorsAsync(bool lowDurability)
    {
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var repair = Merchant(3490, 55) with { SellsGoods = false };
        var arrow = Merchant(3489, 90) with { CanRepair = false };
        var service = new MaintenanceFake(game)
        {
            Supplies = Supplies(free: 4, arrows: lowDurability ? 1400 : 200) with { NeedsRepair = lowDurability }
        };
        var bot = new HuntController(Settings with
        {
            HunterEnabled = true,
            Maintenance = new() { RepairNpc = repair, ArrowNpc = arrow }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (npc, flags, _) =>
        {
            if (npc == arrow && flags == MerchantServices.Arrows)
                service.Supplies = service.Supplies with { Arrows = new(2000, 10) };
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        if (lowDurability)
        {
            await TickUntilAsync(bot, clock, () => bot.State == HuntState.MaintenanceBlocked);
            Check(game.World.Position.Point == arrow.Position && service.Work.Count == 2,
                "未确认低耐久解除时暂不返回，也不重复提交交易。");
            service.Supplies = service.Supplies with { NeedsRepair = false };
        }
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start && service.Events.Contains("close:3489"));
        Check(service.Events.SequenceEqual(["open:3490", "service:3490", "close:3490", "open:3489", "service:3489", "close:3489"]) &&
            service.Work.SequenceEqual([MerchantServices.Repair, MerchantServices.Arrows]) &&
            game.Moves.Select(move => move.Route.Points[^1]).SequenceEqual([repair.Position!.Value, arrow.Position!.Value, Start]),
            "耐久或箭量单独触发后，分别修理和补满弓箭，再返回原挂机点。");
    }

    internal static async Task LowDurabilitySchedulesAllMaintenanceAsync(bool sameMerchant, bool fullQuiver = false)
    {
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var cleanup = Merchant(3165, 55) with { CanRepair = sameMerchant };
        var repair = sameMerchant ? cleanup : Merchant(3160, 75) with { SellsGoods = false };
        var arrow = sameMerchant ? cleanup : Merchant(3158, 100) with { CanRepair = false };
        var service = new MaintenanceFake(game)
        {
            Supplies = Supplies(free: 4, arrows: fullQuiver ? 2000 : 1400) with { NeedsRepair = true }
        };
        var settings = Settings with
        {
            Mode = HuntMode.Free, HunterEnabled = true,
            Maintenance = new() { CleanupNpc = cleanup, RepairNpc = repair, ArrowNpc = arrow, ArrowRestockThreshold = 200 }
        };
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (_, work, _) =>
        {
            if (work.HasFlag(MerchantServices.Sale)) service.Supplies = service.Supplies with { FreeBagSlots = 5 };
            if (work.HasFlag(MerchantServices.Repair)) service.Supplies = service.Supplies with { NeedsRepair = false };
            if (work.HasFlag(MerchantServices.Arrows)) service.Supplies = service.Supplies with { Arrows = new(2000, 10) };
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };

        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start && service.Events.Any(e => e.StartsWith("close:")));
        var repairsAndSale = MerchantServices.Sale | MerchantServices.Repair;
        (CleanupNpcBinding Npc, MerchantServices Work)[] expected = sameMerchant
            ? [(cleanup, fullQuiver ? repairsAndSale : repairsAndSale | MerchantServices.Arrows)]
            : [(cleanup, MerchantServices.Sale), (repair, MerchantServices.Repair), (arrow, MerchantServices.Arrows)];
        var expectedWork = expected.Select(stop => stop.Work).ToArray();
        Check(service.Work.SequenceEqual(expectedWork),
            $"仅低耐久触发，预期 {string.Join("；", expectedWork)}，实际 {string.Join("；", service.Work)}。");
        Check(service.Events.SequenceEqual(expected.SelectMany(stop =>
            new[] { $"open:{stop.Npc.EntryId}", $"service:{stop.Npc.EntryId}", $"close:{stop.Npc.EntryId}" })),
            "同一商人合并开窗，分开的商人同一趟依次访问。");
        Check(game.Moves.Select(move => move.Route.Points[^1])
            .SequenceEqual(expected.Select(stop => stop.Npc.Position!.Value).Append(Start)),
            "处理完所需服务再返回出发点。");
    }

    internal static async Task MaintenanceReturnsWhenOptionalArrowsUnavailableAsync()
    {
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var merchant = Merchant(3488, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 1400) };
        var bot = new HuntController(Settings with { HunterEnabled = true, Maintenance = new() { CleanupNpc = merchant } },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 4, arrows: 1400);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null) { Arrows = ArrowSupplyOutcome.NoOffer });
        };
        await TickUntilAsync(bot, clock, () => game.Moves.Count == 2 && game.World.Position.Point == Start);
        Check(service.Work.SequenceEqual([MerchantServices.Sale | MerchantServices.Repair | MerchantServices.Arrows]),
            "卖完仍会尝试补箭，商人没有合适商品而剩余箭量足够时，仅访问一次并返回。");
    }

    internal static async Task MaintenanceWithUnaffordableArrowsAsync(bool hasArrows)
    {
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var merchant = Merchant(3158, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 4, arrows: hasArrows ? 200 : 0) };
        service.OnService = (_, _, _) => Task.FromResult(new MerchantSaleResult(0, [], [], null)
            { Arrows = ArrowSupplyOutcome.InsufficientFunds });
        var bot = new HuntController(Settings with
        {
            Mode = HuntMode.Free, HunterEnabled = true, FreeHunt = new() { Start = new(1, Start) },
            Maintenance = new() { ArrowNpc = merchant, ArrowRestockThreshold = 200 }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

        if (hasArrows)
        {
            await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3158") && bot.State == HuntState.Acquire &&
                game.World.Position.Point == Start);
            game.Monsters = new(Scope, [FreeMonster("返程后可选怪", 15, Start.X + 5)]);
            await bot.TickAsync(default);
            Check(game.Inputs.Contains(HuntInput.SelectEnemy), "价格超过余额但还有箭时，回打怪点继续选怪。");
        }
        else
        {
            await TickUntilAsync(bot, clock, () => bot.State == HuntState.MaintenanceBlocked);
            Check(game.World.Position.Point == merchant.Position, "箭袋已经清空时走现有的关键补给等待流程。");
        }
        Check(service.Events.SequenceEqual(["open:3158", "service:3158", "close:3158"]), "本次到访只尝试整备一次。");
    }

    internal static async Task MaintenanceRetriesArrowsAfterReopeningAsync(bool reopenFails)
    {
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var vendor = Merchant(12027, 55);
        var repair = Merchant(12045, 75);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 1400) with { NeedsRepair = true } };
        var logger = new InMemoryAppLogger();
        var bot = new HuntController(Settings with
        {
            HunterEnabled = true, Maintenance = new() { CleanupNpc = vendor, ArrowNpc = vendor, RepairNpc = repair }
        }, game, logger, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (npc, work, _) =>
        {
            if (npc == repair)
            {
                service.Supplies = service.Supplies with { NeedsRepair = false };
                return Task.FromResult(new MerchantSaleResult(0, [], [], null) { Repair = RepairOutcome.Repaired });
            }
            if (work.HasFlag(MerchantServices.Sale))
            {
                service.Supplies = service.Supplies with { FreeBagSlots = 8 };
                return Task.FromResult(new MerchantSaleResult(0, [], [], null) { Arrows = ArrowSupplyOutcome.Unavailable });
            }
            service.Supplies = service.Supplies with { Arrows = Supplies(8, 2000).Arrows };
            return Task.FromResult(new MerchantSaleResult(0, [], [], null) { Arrows = ArrowSupplyOutcome.Full, ArrowPurchases = 3 });
        };

        await TickUntilAsync(bot, clock, () => service.Work.Count == 1);
        if (reopenFails)
        {
            service.CanOpen = false;
            await TickUntilAsync(bot, clock, () => service.Events.Count(entry => entry == "open:12027") == 4);
            service.CanOpen = true;
        }
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start);

        var saleAndArrows = MerchantServices.Sale | MerchantServices.Arrows;
        MerchantServices[] expectedWork = reopenFails
            ? [saleAndArrows, MerchantServices.Repair]
            : [saleAndArrows, MerchantServices.Arrows, MerchantServices.Repair];
        string[] expectedRetry = reopenFails
            ? ["open:12027", "open:12027", "open:12027"]
            : ["open:12027", "service:12027", "close:12027"];
        Check(service.Work.SequenceEqual(expectedWork) && service.Events.SequenceEqual(
                ["open:12027", "service:12027", "close:12027", .. expectedRetry, "open:12045", "service:12045", "close:12045"]),
            "补箭读数不可用时先核实关窗，重访只补箭。重开失败时仍处理下一位修理商人。");
        var retryPhases = logger.Entries.Where(entry => entry.EventName == "hunt.maintenance.arrows_retry")
            .Select(entry => entry.Fields.GetValueOrDefault("phase"));
        Check(retryPhases.SequenceEqual(reopenFails ? ["scheduled", "closed", "reopen_failed"] : ["scheduled", "closed", "reopened"]) &&
            (reopenFails || logger.Entries.Any(entry => entry.EventName == "hunt.maintenance.serviced" &&
                Equals(entry.Fields.GetValueOrDefault("arrowRetry"), true) && Equals(entry.Fields.GetValueOrDefault("purchases"), 3))),
            "日志须记录从安排到确认关窗和重开结果，重试完成后可查本次购买组数。");
    }

    internal static async Task ArrowRestockWaitsForQuotedPriceAsync()
    {
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var merchant = Merchant(3158, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 4, arrows: 200), WalletCopper = 0 };
        service.OnService = (_, _, _) => Task.FromResult(new MerchantSaleResult(0, [], [], null)
            { Arrows = ArrowSupplyOutcome.InsufficientFunds, LowestArrowPriceCopper = 10 });
        var bot = new HuntController(Settings with
        {
            Mode = HuntMode.Free, HunterEnabled = true, FreeHunt = new() { Start = new(1, Start) },
            Maintenance = new() { CleanupNpc = merchant, ArrowNpc = merchant, ArrowRestockThreshold = 200 }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

        await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3158") && bot.State == HuntState.Acquire &&
            game.World.Position.Point == Start);

        clock.Advance(31_000);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && service.Work.Count == 1, "已知一组 10 铜，0 铜时没有第二趟纯补箭回程。");

        service.WalletCopper = 9;
        clock.Advance(3_000);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && service.Work.Count == 1, "余额 9 铜、箭量 200 支时仍在打怪区域。");

        service.WalletCopper = 10;
        clock.Advance(3_000);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 3 && game.World.Position.Point == merchant.Position, "钱包恰好达到本次已知报价即可再去补箭。");
    }

    internal static async Task MaintenanceTradeDeadlineAsync(bool expire)
    {
        var clock = new StepDeadlineClock();
        var game = MaintenanceGame();
        game.World = game.World with { HasActivePet = true };
        var vendor = Merchant(3488, 60);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 800) with { NeedsRepair = true } };
        var settings = Settings with
        {
            HunterEnabled = true, Maintenance = new() { CleanupNpc = vendor, RepairNpc = vendor, ArrowNpc = vendor }
        };
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var tradingBeforeLimit = false;
        var expiredAtLimit = false;
        service.OnService = (_, _, token) =>
        {
            clock.Advance(expire ? 119_999 : 90_000);
            tradingBeforeLimit = !token.IsCancellationRequested;
            if (expire)
            {
                clock.Advance(1);
                expiredAtLimit = token.IsCancellationRequested;
            }
            if (expire || token.IsCancellationRequested) stop.Cancel();
            token.ThrowIfCancellationRequested();

            service.Supplies = Supplies(free: 4, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null)
                { Repair = RepairOutcome.Repaired, Arrows = ArrowSupplyOutcome.Full });
        };
        game.WorldRead = token =>
        {
            if (service.Events.Contains("close:3488") && game.World.Position.Point == Start)
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
            }
            return Task.FromResult(game.World);
        };

        await Cancelled(() => bot.RunAsync(() => true, stop.Token));
        Check(service.Work.SequenceEqual([MerchantServices.Sale | MerchantServices.Repair | MerchantServices.Arrows]),
            "出售、修理和补箭共用同一次商人交易。");
        Check(tradingBeforeLimit, "超过 45 秒且未到两分钟时，商人交易应继续执行。");
        if (expire)
            Check(expiredAtLimit, "交易应在恰好两分钟时取消。");
        else
            Check(service.Supplies.Arrows.Quantity == 2000 && game.World.Position.Point == Start &&
                service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]),
                "耗时 90 秒的整备完成后，确认箭袋已满并关闭商店返程。");
    }

    internal static async Task MaintenanceRetryAndCancelAsync()
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 0), CanOpen = false };
        var vendor = Merchant(3488, 60);
        var nav = new FakeHuntNavigation { Start = (_, _) => null };
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = vendor } },
            game, NoOpAppLogger.Instance, [], [], clock, nav, service);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 0 && service.Events.Count == 0, "不可达时不发送移动或商人输入。");
        nav.Start = (p, target) =>
        {
            game.World = game.World with { Position = Position(new(10, 0, 0)) };
            return GroundRoute(p, target);
        };
        clock.Advance(3000);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 0 && service.Events.Count == 0, "角色在规划期间偏离起点时不执行旧路线。");
        game.World = game.World with { Position = Position(Start) };
        nav.Start = (p, target) => GroundRoute(p, target);
        game.MoveOutcome = HuntMove.Interrupted;
        clock.Advance(3000);
        await bot.TickAsync(default);
        Check(service.Events.Count == 0 && game.World.Position.Point == Start,
            "途中移动被打断时保留出发地，未到达不打开商店。");
        await TickUntilAsync(bot, clock, () => service.Events.Count != 0);
        Check(game.FacedPoints.Contains(vendor.Position!.Value) && service.Work.Count == 0, "交互未确认时允许转向重试。");
        service.CanOpen = true;
        await TickUntilAsync(bot, clock, () => service.Events.Count(action => action == "open:3488") == 2);
        service.OnService = (_, _, token) => Task.FromCanceled<MerchantSaleResult>(token);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await bot.TickAsync(canceled.Token);
            throw new InvalidOperationException("预期整备取消。");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }

        await TickUntilAsync(bot, clock, () => bot.State == HuntState.MaintenanceBlocked);
        Check(service.Work.Count == 1 && game.World.Position.Point == vendor.Position && !service.WindowOpen,
            "交易阶段取消后先安全关窗，满包未解除时停在整备状态，并且不会重放交易。");
        service.Supplies = Supplies(free: 1, arrows: 0);
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start);
        Check(service.Work.Count == 1, "正式库存确认释放空间后继续返程。");
    }

    internal static async Task MaintenanceWindowRetriesAreBoundedAsync()
    {
        var merchant = Merchant(3488, 55);
        var game = MaintenanceGame();
        var clock = new Clock();
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000), CanOpen = false };
        var settings = Settings with { Maintenance = new() { CleanupNpc = merchant } };
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        for (var tick = 0; tick < 9; tick++)
        {
            await bot.TickAsync(default);
            clock.Advance(3000);
        }
        Check(service.Events.Count(evt => evt == "open:3488") == 3 && game.World.Position.Point == Start,
            "开窗三次失败且界面可安全继续时，结束本次访问并返程。");

        game = MaintenanceGame();
        clock = new Clock();
        service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000), CanClose = false };
        bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 3, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        for (var tick = 0; tick < 12; tick++)
        {
            await bot.TickAsync(default);
            clock.Advance(3000);
        }
        Check(service.Events.Count(evt => evt == "close_failed:3488") == 3 && game.World.Position.Point == merchant.Position,
            "关窗失败限次后等待界面恢复，期间保持安全站位。");
        service.WindowOpen = false;
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start);
        Check(service.Work.Count == 1, "窗口恢复后返程，不重发已执行的整备。");
    }

    internal static async Task MaintenanceReturnsAfterPartialServiceAsync(ArrowSupplyOutcome outcome = ArrowSupplyOutcome.Interrupted)
    {
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var clock = new Clock();
        var merchant = Merchant(3488, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 1400) };
        var bot = new HuntController(Settings with { HunterEnabled = true, Maintenance = new() { CleanupNpc = merchant } },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (_, _, _) => Task.FromResult(new MerchantSaleResult(0, [], [], null)
            { Arrows = outcome });
        await TickUntilAsync(bot, clock, () => service.Work.Count == 1);
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start);
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]),
            "满包但战斗库存够用时，已中断的整备返程且不重发交易。");
    }

    internal static async Task MaintenanceRecoversMerchantCloseAsync(string scenario)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var merchant = Merchant(3488, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(0, 2000), CanClose = false };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(3, 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = merchant } },
            game, logger, [], [], clock, new FakeHuntNavigation(), service);
        await TickUntilAsync(bot, clock, () => bot.State == HuntState.MaintenanceBlocked);
        Check(logger.Entries.Count(entry => entry.EventName == "hunt.maintenance.window_unresolved") == 1 &&
            service.Events.Count(entry => entry == "close_failed:3488") == 3,
            "初次关窗三次未确认后，应记录一次恢复状态。");
        var movesWhileClosing = game.Moves.Count;
        switch (scenario)
        {
            case "manual":
                service.WindowOpen = false;
                break;
            case "popup":
                service.CloseBlockedByPopup = true;
                service.CanClose = true;
                clock.Advance(30_000);
                await bot.TickAsync(default);
                Check(service.WindowOpen && service.Events.All(entry => entry != "close:3488") &&
                    game.Moves.Count == movesWhileClosing, "出现其它弹窗时，下一轮恢复也不能按 Escape 或走路。");
                service.CloseBlockedByPopup = false;
                break;
            case "persistent":
                clock.Advance(30_000);
                await bot.TickAsync(default);
                Check(service.Events.Count(entry => entry == "close_failed:3488") == 4 && service.WindowOpen &&
                    game.Moves.Count == movesWhileClosing && game.Releases > 0,
                    "持续关不掉时释放输入，冷却后重试一次，避免持键或盲走。");
                break;
        }
        service.CanClose = true;
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start);
        Check(service.Work.Count == 1 && !service.WindowOpen, "窗口恢复后自动返程，已经执行的整备不能重发。");
    }

    internal static async Task MaintenanceDefersUnreadableMerchantServicesAsync(bool critical)
    {
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var merchant = Merchant(3488, 55);
        var arrows = critical ? 0 : 150;
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: arrows) with { NeedsRepair = !critical } };
        var bot = new HuntController(Settings with { HunterEnabled = true, Maintenance = new() { CleanupNpc = merchant } },
            game, logger, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (_, work, _) =>
        {
            service.Supplies = Supplies(free: 7, arrows: arrows) with { NeedsRepair = !critical };
            return Task.FromResult(new MerchantSaleResult(7, [], [], null)
                { Repair = work.HasFlag(MerchantServices.Repair) ? RepairOutcome.Unavailable : RepairOutcome.Skipped,
                    Arrows = ArrowSupplyOutcome.Unavailable });
        };

        var expectedEvent = critical ? "hunt.maintenance.supplies_deferred" : "hunt.maintenance.resumed";
        await TickUntilAsync(bot, clock, () => logger.Entries.Any(entry => entry.EventName == expectedEvent) &&
            bot.State == (critical ? HuntState.MaintenanceBlocked : HuntState.Acquire));
        Check(!service.WindowOpen && service.Events.SequenceEqual(
                ["open:3488", "service:3488", "close:3488", "open:3488", "service:3488", "close:3488"]) &&
            service.Work.SequenceEqual([MerchantServices.Sale | MerchantServices.Repair | MerchantServices.Arrows, MerchantServices.Arrows]),
            "补箭持续短读时只重开一次，随后关窗并结束本次访问。");
        if (!critical)
            Check(game.World.Position.Point == Start, "还有弹药、装备仍可用时，整备部分失败后应实际返程。");

        for (var tick = 0; tick < 5; tick++)
        {
            clock.Advance(1000);
            await bot.TickAsync(default);
        }
        Check(service.Work.Count == 2 && !service.WindowOpen, "补给恢复等待期间不应立即重进商人窗口。");
        if (critical)
        {
            service.Supplies = Supplies(free: 7, arrows: 2000);
            clock.Advance(30_000);
            await TickUntilAsync(bot, clock, () => bot.State == HuntState.Acquire);
            Check(service.Work.Count == 2, "补给恢复后应续接挂机，无需重发本次交易。");
        }
    }

    internal static async Task MaintenanceDefenseAndSessionAsync()
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var vendor = Merchant(3488, 75);
        var nav = new FakeHuntNavigation();
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = vendor } },
            game, NoOpAppLogger.Instance, [], [], clock, nav, service);
        await TickUntilAsync(bot, clock, () => service.WindowOpen);
        var attacker = new NearbyMonster(Guid.NewGuid(), 111, "威胁", new(76, 0, 0), Target: Scope.Player);
        game.World = game.World with { Target = new(attacker.Id, 40, true, false, attacker.Position, Defending: true) };
        game.Monsters = new(Scope, [attacker]);
        game.Combat = Frame(attacker.Id);
        await bot.TickAsync(default);
        Check(!service.WindowOpen && service.Work.Count == 0 && bot.State == HuntState.Fight,
            "开窗后被攻击时先关窗，确认威胁优先于交易。");
        var replacement = Scope with { ProcessId = 777, Player = Guid.NewGuid(), Map = 2 };
        game.World = FrameWorld() with { Session = replacement, Position = Position(Start) with { MapId = 2 }, PlayerLevel = 15 };
        game.Monsters = new(replacement, []);
        service.Supplies = Supplies(free: 0, arrows: 0) with { Session = replacement };
        await bot.TickAsync(default);
        Check(service.Work.Count == 0 && service.Events.SequenceEqual(["open:3488", "close:3488"]) && game.Moves.Count == 1,
            "进程、角色与地图切换后丢弃旧行程。");
    }

    internal static async Task MaintenanceResumesAfterSafeTradePauseAsync()
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        var vendor = Merchant(3488, 80);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var attacker = new NearbyMonster(Guid.NewGuid(), 111, "威胁", new(81, 0, 0), Target: Scope.Player);
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = vendor }, EnableLoot = false },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (_, _, _) =>
        {
            if (service.Work.Count == 1)
            {
                game.World = game.World with { Target = new(attacker.Id, 10, true, false, attacker.Position, Defending: true) };
                game.Monsters = new(Scope, [attacker]);
                game.Combat = Frame(attacker.Id);
                return Task.FromException<MerchantSaleResult>(new MerchantTradingPausedException());
            }
            service.Supplies = Supplies(free: 2, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        await TickUntilAsync(bot, clock, () => service.Work.Count == 1);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && !service.WindowOpen, "本次待发送交易暂停，关窗后开始自卫。");
        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, []);
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start && bot.State == HuntState.Acquire);
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488",
                    "open:3488", "service:3488", "close:3488"]) && game.Moves.Count == 2,
            "威胁解除后重新读库存整备，在同一行程完成返程。");
    }

    internal static async Task MaintenanceWalksEntireAStarRouteAsync(bool interruptedByCombat)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var vendor = Merchant(3488, 3045);
        var destination = vendor.Position!.Value;
        var corner = new HuntRoutePoint(500, 30, 0);
        var interruptedAt = new HuntRoutePoint(400, 24, 0);
        var attacker = new NearbyMonster(Guid.NewGuid(), 111, "威胁", interruptedAt with { X = 401 }, Target: Scope.Player);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        List<(HuntRoutePoint Start, HuntRoutePoint Goal)> plans = [];
        var nav = new FakeHuntNavigation
        {
            Near = (position, goal, _) =>
            {
                plans.Add((position.Point, goal));
                return GroundRoute(position, goal) with { Waypoints = [corner, goal] };
            }
        };
        var bot = new HuntController(Settings with { EnableLoot = false, Maintenance = new() { CleanupNpc = vendor } },
            game, NoOpAppLogger.Instance, [], [], clock, nav, service);
        if (interruptedByCombat)
        {
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                game.World = game.World with
                {
                    Position = Position(interruptedAt), Target = new(attacker.Id, 40, true, false, attacker.Position, Defending: true)
                };
                game.Monsters = new(Scope, [attacker]);
                game.Combat = Frame(attacker.Id);
                Check(!await keepMoving(game.World, token), "去商人途中遇到威胁就停止这次路线。");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            game.FollowMovement = null;
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && plans.SequenceEqual([(Start, destination)]) && service.Events.Count == 0,
                "未到商人时先停下自卫，保留原目的地。");
            game.World = game.World with { Target = NoTarget };
            game.Monsters = new(Scope, []);
        }

        await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3488") && game.World.Position.Point == Start);
        (HuntRoutePoint Start, HuntRoutePoint Goal)[] expectedPlans = interruptedByCombat
            ? [(Start, destination), (interruptedAt, destination), (destination, Start)]
            : [(Start, destination), (destination, Start)];
        Check(plans.SequenceEqual(expectedPlans) && game.Moves.Count == expectedPlans.Length &&
            game.Moves.All(move => move.PreciseNavigation) &&
            game.Moves[0].Route.Points.SequenceEqual([corner, destination]) &&
            game.Moves[^2].Route.Points.SequenceEqual([corner, destination]) &&
            game.Moves[^1].Route.Points.SequenceEqual([corner, Start]),
            "三千码整备去程和回程各一次完整 A*，遇战后仅从实际停下的位置重算原目的地。");
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]), "实际到达后商人交互只执行一次。");
    }

    private static async Task TickUntilAsync(HuntController bot, Clock clock, Func<bool> finished)
    {
        for (var i = 0; i < 24 && !finished(); i++)
        {
            clock.Advance(3000);
            await bot.TickAsync(default);
        }
        Check(finished(), "整备状态没有在测试步数内到达预期阶段。");
    }

    private static CleanupNpcBinding Merchant(uint entry, decimal x) => new(entry, $"商人{entry}", 1)
        { Position = new(x, 0, 0), CanRepair = true };

    private static Fake MaintenanceGame() => new() { World = FrameWorld() with { PlayerLevel = 15 } };

    private static HuntMaintenanceSupplies Supplies(int free, long arrows, int? quiverFreeSlots = null) =>
        new(Scope, 20, free, new(arrows, 10, quiverFreeSlots ?? (int)((2000 - arrows) / QuiverArrowStock.StackSize)));

    private sealed class MaintenanceFake(Fake game) : IHuntMaintenanceSession
    {
        internal HuntMaintenanceSupplies Supplies = HuntTests.Supplies(free: 4, arrows: 2000);
        internal List<string> Events { get; } = [];
        internal List<MerchantServices> Work { get; } = [];
        internal bool CanOpen = true;
        internal bool CanClose = true;
        internal bool WindowOpen;
        internal bool CloseBlockedByPopup;
        internal ulong? WalletCopper;
        internal Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task>? DuringService;
        internal Func<CleanupNpcBinding, MerchantServices, CancellationToken, Task<MerchantSaleResult>>? OnService;
        internal Func<HuntWorld, CleanupNpcBinding, BagFilterSettings, AuctionListingResult>? OnAuction;
        internal bool AuctionWindowClosed;
        internal int AuctionCloseInputs;
        internal bool AuctionPostConfirmed;
        internal int AuctionConfirmationChecks;

        public Task<HuntMaintenanceSupplies> ReadSuppliesAsync(CancellationToken token) => Task.FromResult(Supplies);
        public Task<HearthstoneUseResult> TryUseHearthstoneAsync(HuntWorld expected, CancellationToken token) =>
            Task.FromResult(HearthstoneUseResult.Unavailable);
        public Task<CarriedArrowStock> ReadCarriedArrowsAsync(CancellationToken token) => Task.FromResult(new CarriedArrowStock(
            Supplies.Session, Supplies.Arrows, 0));
        public Task<MerchantWallet?> ReadCurrentWalletAsync(CancellationToken token) => Task.FromResult(
            WalletCopper is { } copper ? new MerchantWallet(Supplies.Session, copper) : null);
        public Task<bool> TryOpenMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token)
        {
            Check(expected.Session == game.World.Session && !WindowOpen && game.World.Position.Point == npc.Position,
                "确认在正确商人处才打开。");
            Events.Add($"open:{npc.EntryId}");
            WindowOpen = CanOpen;
            return Task.FromResult(WindowOpen);
        }
        public async Task<MerchantSaleResult> ServiceMerchantAsync(HuntWorld expected, CleanupNpcBinding npc,
            MaintenanceSettings settings, MerchantServices services, Func<CancellationToken, Task<bool>> keepTrading,
            CancellationToken token)
        {
            Check(WindowOpen && await keepTrading(token), "交易前确认商人窗口和战斗状态。");
            Events.Add($"service:{npc.EntryId}");
            Work.Add(services);
            if (DuringService is { } duringService) await duringService(keepTrading, token);
            return OnService is { } service ? await service(npc, services, token) : new(0, [], [], null);
        }
        public async Task<AuctionListingResult> ServiceAuctionAsync(HuntWorld expected, CleanupNpcBinding npc,
            BagFilterSettings filter, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token)
        {
            Check(await keepTrading(token), "没有优先战斗时才能开始拍卖。");
            Events.Add($"auction:{npc.EntryId}");
            return OnAuction!(expected, npc, filter);
        }
        public Task<bool> TryCloseAuctionAsync(HuntWorld expected, bool allowInput, CancellationToken token)
        {
            if (allowInput) AuctionCloseInputs++;
            if (allowInput && AuctionPostConfirmed) AuctionWindowClosed = true;
            return Task.FromResult(AuctionWindowClosed);
        }

        public Task<bool> TryConfirmPendingAuctionAsync(HuntWorld expected, CancellationToken token)
        {
            AuctionConfirmationChecks++;
            return Task.FromResult(AuctionPostConfirmed);
        }
        public Task<bool> TryCloseMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token, bool allowInput = true)
        {
            Check(expected.Session == game.World.Session, "只关闭本会话打开的商人窗口。");
            if (CloseBlockedByPopup) return Task.FromResult(false);
            if (!WindowOpen) return Task.FromResult(true);
            if (!allowInput) return Task.FromResult(false);
            if (!CanClose)
            {
                Events.Add($"close_failed:{npc.EntryId}");
                return Task.FromResult(false);
            }
            Events.Add($"close:{npc.EntryId}");
            WindowOpen = false;
            return Task.FromResult(true);
        }
    }
}
