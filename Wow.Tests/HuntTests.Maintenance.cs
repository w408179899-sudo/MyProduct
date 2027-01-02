using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task CityBuffAsync()
    {
        var city = OrgrimmarMaintenance.Route;
        var game = MaintenanceGame();
        var start = city.Flight with { X = city.Flight.X + 15 };
        game.World = game.World with { Position = game.World.Position with { Point = start } };
        var clock = new Clock();
        var service = new MaintenanceFake(game);
        var config = Settings with { Maintenance = new() { FixedCity = city.Key, CityBuffEnabled = true, CityBuffMinutes = 1 } };
        var folder = Directory.CreateTempSubdirectory();
        HuntController Restart() => new(config, game, new InMemoryAppLogger(), [], [], clock, new FakeHuntNavigation(), service,
            workflows: new WorkerWorkflowStore(folder.FullName));
        try
        {
            var bot = Restart();
            game.Status = new() { Unavailable = true };
            await bot.TickAsync(default);
            clock.Advance(59999);
            await bot.TickAsync(default);
            Check(game.World.Position.Point == start, "间隔未到不回城");
            clock.Advance(1);
            await TickUntilAsync(bot, clock, () => bot.State == HuntState.WaitingForCityBuff);
            Check(RouteArrival.FlightMaster.Contains(game.World.Position.Point, city.Flight), "到固定主城飞行师等待");
            bot = Restart();
            await bot.TickAsync(default);
            Check(bot.State == HuntState.WaitingForCityBuff, "重启后接着等待");
            game.Status.Unavailable = false;
            game.Status.Read = _ => throw new InvalidOperationException("等主城增益不读取状态技能键位。");
            var both = StatusFrame() with { Auras = [460939, 22888] };
            foreach (var status in new[] { both with { Auras = [460939] }, both with { Auras = [22888] },
                both with { Session = Scope with { Map = 0 } }, both with { Life = HuntLife.Ghost } })
            {
                game.Status.Frame = status;
                clock.Advance(5000);
                await bot.TickAsync(default);
                Check(bot.State == HuntState.WaitingForCityBuff, "单个增益、异会话和死亡快照不能放行");
            }
            game.Status.Frame = both;
            await TickUntilAsync(bot, clock, () => bot.State == HuntState.MaintenanceReturn);
            await TickUntilAsync(bot, clock, () => game.World.Position.Point == start);
            Check(service.Work.Count == 0 && game.Status.Inputs.Count == 0, "不交易、不主动施法");
            clock.Advance(10000);
            await bot.TickAsync(default);
            Check(game.World.Position.Point == start, "双增益到齐后重新计时");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task CityBuffFlightAsync()
    {
        var origin = TaxiStation.Catalog.Single(s => s.EntryId == 10378);
        var city = TaxiStation.Catalog.Single(s => s.EntryId == TaxiStation.OrgrimmarEntry);
        var home = origin.Master with { X = origin.Master.X + 60 };
        var clock = new Clock();
        var game = MaintenanceGame();
        game.World = game.World with { Position = Position(home), OnTaxi = false };
        game.WorldRead = _ => Task.FromResult(game.World with { Position = game.World.Position with { CapturedAt = clock.GetUtcNow() } });
        game.Status = new() { Frame = StatusFrame() with { Auras = [22888] } };
        var taxi = new TaxiFake(game, true, useStationReach: true);
        var planner = new FakeHuntNavigation
        {
            Near = (start, goal, _) => new(start.MapId, start.Point, [goal], PathRecordingBuffer.Distance(start.Point, goal))
        };
        var config = Settings with { Maintenance = new() { FixedCity = "Orgrimmar", CityBuffEnabled = true, CityBuffMinutes = 1 } };
        var bot = new HuntController(config, game, new InMemoryAppLogger(), [], [], clock, planner, new MaintenanceFake(game), taxi: taxi);
        await bot.TickAsync(default);
        clock.Advance(60000);
        await TickUntilAsync(bot, clock, () => taxi.Tickets.Count == 1);
        Check(taxi.Tickets.Single() == (origin.EntryId, city.EntryId), "飞往绑定主城");
        await bot.TickAsync(default);
        game.World = game.World with { OnTaxi = false, Position = Position(city.Landing) };
        await TickUntilAsync(bot, clock, () => bot.State == HuntState.WaitingForCityBuff);
        clock.Advance(120000);
        await bot.TickAsync(default);
        Check(taxi.Tickets.Count == 1, "缺增益不能买返程票");
        game.Status.Frame = StatusFrame() with { Auras = [22888, 460939] };
        await TickUntilAsync(bot, clock, () => taxi.Tickets.Count == 2);
        Check(taxi.Tickets.Last() == (city.EntryId, origin.EntryId), "双增益到齐后飞回原站");
        await bot.TickAsync(default);
        game.World = game.World with { OnTaxi = false, Position = Position(origin.Landing) };
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == home);
    }

    internal static async Task CityBuffHearthstoneAsync()
    {
        var city = IronforgeMaintenance.GunRoute;
        var game = MaintenanceGame();
        var session = Scope with { Map = 0 };
        game.World = game.World with { Session = session, Position = new(0, city.Flight with { X = city.Flight.X + 800 }, Now) };
        game.Monsters = new(session, []);
        var service = new MaintenanceFake(game)
        {
            Supplies = Supplies(5, 2000) with { Session = session }, HearthResult = HearthstoneUseResult.Sent
        };
        var clock = new Clock();
        var config = Settings with
        {
            Maintenance = new() { FixedCity = city.Key, CityBuffEnabled = true, CityBuffMinutes = 1, UseCityHearthstone = true, StopAfterBagHearthstone = true }
        };
        var bot = new HuntController(config, game, new InMemoryAppLogger(), [], [], clock, new FakeHuntNavigation(), service)
        { StopAfterBagReturn = () => throw new InvalidOperationException("定时回城拿 Buff 不应停机") };
        await bot.TickAsync(default);
        clock.Advance(60000);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.HearthstoneReturn && service.HearthCalls == 1, "空包且不需修理也可回城，等待期间不重复炉石");
        game.World = game.World with { Position = new(0, city.Mail, Now.AddSeconds(72)) };
        await TickUntilAsync(bot, clock, () => bot.State == HuntState.WaitingForCityBuff);
        Check(service.HearthCalls == 1 && service.Work.Count == 0, "炉石落地后直接去铁炉堡飞行师");
    }

    internal static async Task HearthstoneWorkAsync(bool deferred, bool allAuction = false, bool stop = false)
    {
        var city = IronforgeMaintenance.GunRoute;
        var game = MaintenanceGame();
        var session = Scope with { Map = 0 };
        var field = new HuntRoutePoint(-5246.53m, -2909.896m, 340.64m);
        game.World = game.World with { Session = session, PlayerLevel = 11, Position = new(0, field, Now) };
        game.Monsters = new(session, []);
        var service = new MaintenanceFake(game)
        {
            GunEquipped = true, ExpectedStand = city.Merchant.Position,
            Supplies = Supplies(0, 2000) with { Session = session }, HearthResult = HearthstoneUseResult.Sent
        };
        var cleanup = new BagExpansionFake();
        cleanup.Run = () => cleanup.FullChecks == 0 || !deferred && cleanup.FullChecks == 1
            ? BagExpansionResult.Finished : BagExpansionResult.Deferred;
        var log = new InMemoryAppLogger();
        var clock = new Clock();
        var settings = Settings with { HunterEnabled = false, Maintenance = new()
        {
            FixedCity = city.Key, UseCityHearthstone = true, StopAfterBagHearthstone = stop, BagFilter = new() { Discard = ["破布"], AllAuction = allAuction },
            AuctionNpc = allAuction && !stop ? new(8720, "拍卖师雷姆斯", 0)
                { CanAuction = true, Position = new(-4963.188m, -904.619m, 505.0881m) } : null
        } };
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkerWorkflowStore(folder.FullName);
            var stopped = false;
            HuntController Launch() => new(settings, game, log, [], [], clock, new FakeHuntNavigation(),
                service, cleanup, workflows: store)
            {
                StopAfterBagReturn = () => { store.MarkBagReturnStopped(); stopped = true; }
            };
            var bot = Launch();
            await TickUntilAsync(bot, clock, () => service.HearthCalls == 1);
            Check(!stopped && cleanup.FullChecks == 1 && game.Moves.Count == 0, "出发前至多一次满包清理");
            game.World = game.World with { Position = new(0, new(-4840.62m, -862.73m, 501.91m), Now.AddSeconds(13)) };
            service.Supplies = Supplies(2, 2000) with { Session = session };
            service.SupplyTimeout = true;
            clock.Advance(13000);
            bot = Launch();
            await bot.TickAsync(default);
            if (stop)
            {
                Check(stopped && service.Work.Count == 0 && game.Moves.Count == 0, "包满炉石落地应停止且不再整备");
                store.Begin(true);
                store.Begin(false, true);
                Check(WorkerWorkflowStore.BagReturnStopped(folder.FullName), "恢复和定时任务保留停机");
                store.Begin(false);
                Check(!WorkerWorkflowStore.BagReturnStopped(folder.FullName), "手动启动清除停机");
                return;
            }
            Check(log.Entries.Any(e => e.EventName == "hunt.maintenance.hearthstone_confirmed") &&
                bot.State == HuntState.MaintenanceBlocked && game.Moves.Count == 0, "落地短读等待整备");
            service.SupplyTimeout = false;
            bot = Launch();
            await TickUntilAsync(bot, clock, () => service.Work.Count > 0);
            Check((allAuction ? service.Work.Single() == MerchantServices.Repair : service.Work.Single().HasFlag(MerchantServices.Sale)) && cleanup.FullChecks == 1 &&
                service.HearthCalls == 1 && !log.Entries.Any(e => e.EventName == "hunt.free.navigation_failed"),
                "落地后即使空出格子也要按原计划整备，不再丢弃或重复炉石");
            service.SupplyTimeout = true;
            for (var i = 0; i < 5; i++) { clock.Advance(10000); await bot.TickAsync(default); }
            Check(store.Read<HuntController.Checkpoint>("hunt")?.Trip?.Phase == HuntController.MaintenancePhase.Verify &&
                service.Work.Count == 1, "整备后复核超时必须留在原阶段，不得重发交易或提前返程");
            service.SupplyTimeout = false;
            if (allAuction)
            {
                service.AuctionItem = null;
                await TickUntilAsync(bot, clock, () => service.InventoryReads > 0);
                Check(bot.State == HuntState.MaintenanceBlocked, "拍卖背包短读不能视为空包");
                service.AuctionItem = "皮革";
                service.OnAuction = (_, _, _) => new AuctionListingResult(1, 1, 1) { WindowClosed = true };
                await TickUntilAsync(bot, clock, () => store.Read<HuntController.Checkpoint>("hunt")?.Trip?.Phase ==
                    HuntController.MaintenancePhase.AuctionTravel);
                bot = Launch();
                await TickUntilAsync(bot, clock, () => service.Events.Contains("auction:8720"));
            }
            await TickUntilAsync(bot, clock, () => store.Read<HuntController.Checkpoint>("hunt")?.Trip?.Phase ==
                HuntController.MaintenancePhase.Return);
            Check(service.Work.Count == 1, "确认后才返程");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task RepairHearthstoneAsync()
    {
        foreach (var scenario in new[] { "cross", "pending", "level", "local" })
        {
            var game = MaintenanceGame();
            if (scenario == "level") game.World = game.World with { PlayerLevel = 2 };
            var service = new MaintenanceFake(game)
            {
                HasPendingTrade = scenario == "pending",
                Supplies = Supplies(4, 2000) with { NeedsRepair = true },
                HearthResult = HearthstoneUseResult.Sent
            };
            var config = Settings with
            {
                Maintenance = scenario == "local"
                    ? new() { RepairNpc = Merchant(3488, 40) with { CanRepair = true } }
                    : new() { FixedCity = scenario == "cross" ? "Stormwind" : "Orgrimmar", UseCityHearthstone = true, StopAfterBagHearthstone = true }
            };
            var log = new InMemoryAppLogger();
            var bot = new HuntController(config, game, log, [], [], new Clock(), new FakeHuntNavigation(), service)
            { StopAfterBagReturn = () => throw new InvalidOperationException("单独修理不应停机") };
            await bot.TickAsync(default);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.HearthstoneReturn && service.HearthCalls == 1 &&
                service.Work.Count == 0 && game.Moves.Count == 0, scenario + " must wait for hearthstone arrival");
            if (scenario is not ("cross" or "pending")) continue;
            var city = config.Maintenance.City!;
            var landed = Scope with { Map = city.MapId };
            game.World = game.World with
            {
                Session = landed, Position = new(city.MapId, city.Mail, Now.AddSeconds(12))
            };
            game.Monsters = new(landed, []);
            service.Supplies = service.Supplies with { Session = landed };
            await bot.TickAsync(default);
            Check(log.Entries.Any(e => e.EventName == "hunt.maintenance.hearthstone_confirmed") &&
                service.HearthCalls == 1, "新位置确认回城且不再使用炉石");
            if (scenario == "pending")
                Check(service.HasPendingTrade && service.Work.Count == 0 && bot.State == HuntState.MaintenanceBlocked,
                    "回城后保留待确认记录，不再交易");
            else
                Check(log.Entries.Any(e => e.EventName == "hunt.maintenance.started"), "跨图抵达目的地后开始整备");
        }
    }

    internal static async Task RepairWaitAsync()
    {
        foreach (var level in new int?[] { 1, 2, null })
        {
            var starter = MaintenanceGame();
            starter.World = starter.World with { PlayerLevel = level };
            var merchant = Merchant(3158, 55);
            var low = new MaintenanceFake(starter) { Supplies = Supplies(0, 200) with { NeedsRepair = true } };
            var timer = new Clock();
            var controller = new HuntController(Settings with
            {
                Maintenance = new() { CleanupNpc = merchant, RepairNpc = merchant, ArrowNpc = merchant }
            }, starter, NoOpAppLogger.Instance, [], [], timer, new FakeHuntNavigation(), low);
            await TickUntilAsync(controller, timer, () => low.Work.Count > 0);
            Check(low.Work.Single() == MerchantServices.Repair && !starter.Inputs.Contains(HuntInput.SelectEnemy),
                "低等级或等级未知时只执行维修");
        }

        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        var game = MaintenanceGame();
        var service = new MaintenanceFake(game) { Supplies = Supplies(4, 2000) with { NeedsRepair = true } };
        var bot = new HuntController(Settings with { Maintenance = new() }, game, new InMemoryAppLogger(),
            [], [], clock, new FakeHuntNavigation(), service, progressMonitor: monitor);
        for (var i = 0; i < 36; i++)
        {
            await bot.TickAsync(default);
            clock.Advance(2100);
            Check(monitor.Poll(false) == HuntRecoveryAction.None && bot.State == HuntState.MaintenanceBlocked &&
                !game.Inputs.Contains(HuntInput.SelectEnemy) && service.HearthCalls == 0, "无维修商人时等待，不重启或乱用炉石");
        }
        service.Supplies = Supplies(4, 2000);
        await bot.TickAsync(default);
        Check(bot.State != HuntState.MaintenanceBlocked, "手动维修后解除等待");
    }

    internal static async Task IronforgeMerchantAsync()
    {
        foreach (var (hunter, gun) in new[] { (true, true), (true, false), (false, true) })
        {
            var city = gun ? IronforgeMaintenance.GunRoute : IronforgeMaintenance.BowRoute;
            var game = MaintenanceGame();
            game.World = game.World with
            {
                Session = Scope with { Map = 0 }, PlayerLevel = 49,
                Position = new(0, city.Flight, DateTimeOffset.UnixEpoch)
            };
            var clock = new Clock();
            var service = new MaintenanceFake(game)
            {
                RejectAmmo = !hunter, GunEquipped = gun, Supplies = Supplies(0, 2000) with { Session = game.World.Session },
                ExpectedStand = city.Merchant.Position!.Value
            };
            game.Monsters = new(game.World.Session, []);
            var config = Settings with { HunterEnabled = hunter, Maintenance = new() { FixedCity = "Ironforge" } };
            var bot = new HuntController(config, game, new InMemoryAppLogger(), [], [], clock, new FakeHuntNavigation(), service);
            await TickUntilAsync(bot, clock, () => service.Events.Contains($"open:{city.Merchant.EntryId}"));
            Check(game.World.Position.Point == city.Merchant.Position, "铁炉堡按当前远程装备到达对应楼层。");
        }
    }

    internal static async Task OrgrimmarRestartAsync(bool skipAuction = false)
    {
        var city = OrgrimmarMaintenance.Route;
        var game = MaintenanceGame();
        game.World = game.World with { PlayerLevel = 49, Position = game.World.Position with { Point = city.Flight } };
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var service = new MaintenanceFake(game)
        {
            Supplies = Supplies(free: 0, arrows: 2000),
            ExpectedStand = city.Legs[0].Approach[^1],
            OnAuction = (_, npc, _) =>
            {
                Check(npc == city.Auction && game.World.Position.Point == city.Legs[2].Approach[^1], "应到达萨苏恩。");
                return new AuctionListingResult(1, 1, 1) { WindowClosed = true };
            }
        };
        service.OnService = (npc, _, _) =>
        {
            Check(npc == city.Merchant, "应使用金索拉，忽略旧商人绑定。");
            service.Supplies = Supplies(free: 7, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var config = Settings with
        {
            NavigationReach = 3.65m,
            Maintenance = new()
            {
                FixedCity = "Orgrimmar", AuctionNpc = skipAuction ? null : city.Auction, CleanupNpc = Merchant(3488, 40), BagFilter = new() { Auction = ["皮革"] }
            }
        };
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            HuntController Restart() => new(config, game, logger, [], [], clock,
                new FakeHuntNavigation
                {
                    // Only the station search fails. Joining the fallback still uses the terrain planner.
                    MaintenanceLeg = (start, goal, _) => city.Legs.Any(leg => leg.Destination == goal)
                        ? null : GroundRoute(start, goal)
                }, service,
                workflows: new WorkerWorkflowStore(folder.FullName));
            await TickUntilAsync(Restart(), clock, () => service.Events.Contains("close:3410"));
            if (!skipAuction) await TickUntilAsync(Restart(), clock, () => service.Events.Contains("auction:8673"));
            await TickUntilAsync(Restart(), clock, () => logger.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"));
            var outbound = game.Moves.First(move => move.Route.Points[^1] == city.Legs[0].Approach[^1]);
            var street = outbound.Route.Points.ToList().IndexOf(city.InnToMerchant![5]);
            Check(street >= 0 && outbound.CornerReachDistance == 3.65m &&
                outbound.CornerReachOverride?.Invoke(street) is null &&
                outbound.CornerReachOverride?.Invoke(outbound.Route.Points.Count - 2) == .45m &&
                outbound.ReachDistance == .35m, "奥格道路使用账号精度，商店入口和交互终点保留原精度。");
            Check(RouteArrival.FlightMaster.Contains(game.World.Position.Point, city.Flight) &&
                service.Events.Count(e => e == "service:3410") == 1 && service.Events.Count(e => e == "auction:8673") == (skipAuction ? 0 : 1) &&
                (!skipAuction || service.InventoryReads == 0 && !game.Moves.Any(m => m.Route.Points.Contains(city.Legs[2].Approach[^1]))),
                "恢复后应沿第四段上塔，不重复交易。");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task MerchantCounterAsync()
    {
        foreach (var distance in new[] { 3.2m, 4.1m })
        {
            var game = MaintenanceGame();
            var clock = new Clock();
            var merchant = Merchant(1298, 40);
            var stand = merchant.Position!.Value with { X = 40 - distance };
            var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000), ExpectedStand = stand };
            var reaches = new List<double>();
            var nav = new FakeHuntNavigation
            {
                MaintenanceLeg = (position, goal, reach) =>
                {
                    reaches.Add(reach);
                    return reach < 4 ? null : GroundRoute(position, stand);
                }
            };
            var bot = new HuntController(Settings with { EnableLoot = false, Maintenance = new() { CleanupNpc = merchant } },
                game, NoOpAppLogger.Instance, [], [], clock, nav, service);
            for (var tick = 0; tick < 8 && !service.WindowOpen; tick++)
            {
                await bot.TickAsync(default);
                clock.Advance(250);
            }
            Check(reaches.FirstOrDefault() == 4 && service.WindowOpen == (distance <= 4),
                $"柜台停靠 {distance} 码，寻路半径 {string.Join(',', reaches)}，打开商人 {service.WindowOpen}");
        }
    }

    internal static async Task WaitForMaintenanceBeforeHuntAsync()
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        game.World = game.World with { PlayerLevel = 9 };
        var service = new MaintenanceFake(game) { SupplyTimeout = true };
        var log = new InMemoryAppLogger();
        var settings = Settings with { Maintenance = new() { RepairNpc = Merchant(3488, 60) } };
        var bot = new HuntController(settings, game, log, [], [], clock, new FakeHuntNavigation(), service);
        await bot.TickAsync(default);
        clock.Advance(500);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.MaintenanceBlocked && !log.Entries.Any(e => e.EventName == "hunt.startup.ready"),
            "维修快照超时和重试间隔内都不能开始找怪");
        service.SupplyTimeout = false;
        service.Supplies = service.Supplies with { NeedsRepair = true };
        clock.Advance(2500);
        await bot.TickAsync(default);
        Check(log.Entries.Any(e => e.EventName == "hunt.maintenance.started"), "耐久恢复可读后应先去维修");
    }

    internal static async Task InvalidWorkflowAsync()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkerWorkflowStore(folder.FullName);
            var trade = Path.Combine(folder.FullName, "workflow-trade-pending.json");
            File.WriteAllText(trade, "pending");
            foreach (var data in new[] { "{", "null" })
            {
                File.WriteAllText(Path.Combine(folder.FullName, "workflow-hunt.json"), data);
                store.Begin(recovery: true);
                var log = new InMemoryAppLogger();
                var bot = new HuntController(Settings, new Fake(), log, [], [], new Clock(), new FakeHuntNavigation(), workflows: store);
                await bot.TickAsync(default);
                await bot.TickAsync(default);
                Check(log.Entries.Count(e => e.EventName == "hunt.workflow.discarded") == 1 &&
                    store.Read<HuntController.Checkpoint>("hunt")?.Player == Scope.Player &&
                    File.ReadAllText(trade) == "pending", "仅跳过损坏的挂机进度一次并保存新进度");
            }
        }
        finally { folder.Delete(true); }
    }

    internal static async Task PatrolWorkflowAsync()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkerWorkflowStore(folder.FullName);
            var config = Settings with { Mode = HuntMode.Path,
                HuntAreas = [new(new(1, Start), 5), new(new(1, Point2), 10), new(new(1, Point3), 20)] };
            var game = new Fake();
            var log = new InMemoryAppLogger();
            HuntController Launch() => new(config, game, log, [], [], new Clock(), new FakeHuntNavigation(), workflows: store);
            await Launch().TickAsync(default);
            Check(store.Read<HuntController.Checkpoint>("hunt")?.AreaIndex == 1, "保存巡逻下一点");
            await Launch().TickAsync(default);
            Check(game.World.Position.Point == Point2 && store.Read<HuntController.Checkpoint>("hunt")?.AreaIndex == 1,
                "新后台应接着去下一点，不能重新选最近点");
            var saved = store.Read<HuntController.Checkpoint>("hunt")!;
            HuntController.ResumeAfterOnlineRest(store, Scope, log);
            Check(store.Read<HuntController.Checkpoint>("hunt") == (saved with { FreeStarted = false }),
                "休息结束只重置到达状态，不重置第二点");
            game.World = game.World with { Position = Position(Start) };
            await Launch().TickAsync(default);
            Check(game.World.Position.Point == Point2, "休息续接仍返回第二点");
            var cleared = new HuntController(config with { HuntAreas = [] }, game, log, [], [], new Clock(),
                new FakeHuntNavigation(), workflows: store);
            game.World = game.World with { Position = Position(Point3) };
            await cleared.TickAsync(default);
            Check(store.Read<HuntController.Checkpoint>("hunt")?.Area?.Center.Point == Point3,
                "离线清空全部打怪点后使用启动位置，不沿用之前配置的点");
            store.Save("hunt", new HuntController.Checkpoint(Guid.NewGuid(), 1, HuntMode.Path, null, AreaIndex: 0));
            await Launch().TickAsync(default);
            Check(game.World.Position.Point == Start && log.Entries.Any(e => e.EventName == "hunt.workflow.discarded"),
                "角色变化不得执行其他人的巡逻进度");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task AutomaticAuctionLastAsync(string scenario)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var merchant = Merchant(3488, 40);
        var repair = Merchant(3290, 65) with { SellsGoods = false };
        var auctioneer = new CleanupNpcBinding(8673, "拍卖师萨苏恩", 1)
            { CanAuction = true, SellsGoods = false, Position = new(110, 0, 0) };
        if (scenario == "missing_flight") auctioneer = auctioneer with { Position = new(2300, 0, 0) };
        var auctionPoint = auctioneer.Position!.Value;
        var stairs = new HuntRoutePoint(92, 18, 22);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.AuctionItem = scenario switch { "empty" => "石头", "unreadable" => null, _ => "皮革" };
        var filter = new BagFilterSettings { Auction = ["皮革"] };
        if (scenario is "all" or "all_only") filter = new() { AllAuction = true };
        if (scenario == "manual_only") filter = filter with
            { AuctionPriceModes = new Dictionary<string, AuctionPriceMode> { ["皮革"] = AuctionPriceMode.Manual } };
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) => to == auctionPoint || from.Point == auctionPoint
                ? new CoordinateRoute(from.MapId, from.Point, [stairs, to], 150)
                    { DetailedGround = true, PreciseCorners = [stairs], JumpWaypoints = from.Point == auctionPoint ? [0] : [] }
                : GroundRoute(from, to)
        };
        var config = Settings with
        {
            Maintenance = new()
            {
                CleanupNpc = scenario == "all_only" ? null : merchant with { CanRepair = false },
                RepairNpc = scenario == "all_only" ? null : repair,
                AuctionNpc = scenario == "unbound" ? null : auctioneer, BagFilter = filter
            }
        };
        var bot = new HuntController(config, game, logger, [], [], clock, navigation, service);
        var tries = 0;
        var unconfirmed = new BagItem(Guid.NewGuid(), 12, "皮革", 0, null, 1, 1);
        service.OnService = (npc, _, _) =>
        {
            service.Supplies = Supplies(free: scenario is "still_full" or "all" or "switch_all" ? 0 : 7, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [],
                npc == repair && scenario == "merchant_unconfirmed" ? unconfirmed : null));
        };
        service.OnAuction = (expected, npc, appliedFilter) =>
        {
            Check(expected.Session == game.World.Session && game.World.Position.Point == npc.Position && npc == auctioneer &&
                appliedFilter == filter && !service.WindowOpen, "商人全部关窗后才在绑定拍卖师处执行上架。");
            if (scenario == "open_retry" && ++tries == 1)
            {
                service.AuctionWindowClosed = true;
                throw new TimeoutException("模拟首次开窗失败");
            }
            return scenario is "pending" or "pending_recovers"
                ? new(1, 0, 0, Pending: unconfirmed)
                : new AuctionListingResult(2, 2, 21) { WindowClosed = true };
        };

        if (scenario == "switch_all")
        {
            await bot.TickAsync(default);
            service.LiveAuctionRules = filter with { AllAuction = true };
        }
        if (scenario is "all" or "all_only" or "switch_all")
        {
            await TickUntilAsync(bot, clock, () => service.Events.Contains("auction:8673"));
            Check(!service.Events.Contains("open:3488") && (scenario == "all_only" ? service.Work.Count == 0 :
                service.Work.SequenceEqual([MerchantServices.Repair])), "全拍卖只执行修理，不能走出售商人。");
            return;
        }

        if (scenario == "missing_flight")
        {
            game.World = game.World with { OnTaxi = false };
            var taxi = new TaxiFake(game, false);
            var searches = 0;
            navigation.TransferProbe = (target, taxiLeg) =>
            {
                if (!taxiLeg && target == auctionPoint) searches++;
            };
            navigation.MaintenanceLeg = (from, to, _) => to == Start || to == merchant.Position || to == repair.Position
                ? GroundRoute(from, to) : null;
            bot = new HuntController(config, game, logger, [], [], clock, navigation, service, taxi: taxi);
            for (var i = 0; i < 40 && !logger.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"); i++)
            {
                clock.Advance(1000);
                await bot.TickAsync(default);
            }
            Check(logger.Entries.Any(e => e.EventName == "hunt.maintenance.resumed") &&
                logger.Entries.Count(e => e.EventName == "hunt.maintenance.taxi_plan_exhausted") == 1 &&
                logger.Entries.Any(e => e.EventName == "hunt.maintenance.auction_route_deferred") &&
                game.World.Position.Point == Start && !service.Events.Contains("auction:8673") &&
                taxi.Attempts == 0 && searches == 0, $"航线缺失时应暂缓拍卖并返回，实际规划 {searches} 次");
            return;
        }
        if (scenario is "restart" or "restart_empty" or "restart_unbound")
        {
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                HuntController Restart() => new(config, game, logger, [], [], clock, navigation, service,
                    workflows: new WorkerWorkflowStore(folder.FullName));
                bot = Restart();
                await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3488"));
                bot = Restart();
                await TickUntilAsync(bot, clock, () => service.InventoryReads > 0);
                if (scenario == "restart_empty") service.AuctionItem = "石头";
                if (scenario == "restart_unbound") config = config with { Maintenance = config.Maintenance with { AuctionNpc = null } };
                if (scenario != "restart")
                {
                    bot = Restart();
                    await TickUntilAsync(bot, clock, () => logger.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"));
                    Check(!service.Events.Contains("auction:8673") && !game.Moves.Any(m => m.Route.Points.Contains(auctionPoint)) &&
                        service.InventoryReads == (scenario == "restart_empty" ? 2 : 1), "恢复时须复核绑定和背包，禁止沿用旧拍卖行程");
                    return;
                }
                await TickUntilAsync(bot, clock, () => bot.State == HuntState.TravelToAuction);
                bot = Restart();
                await TickUntilAsync(bot, clock, () => service.Events.Contains("auction:8673"));
                bot = Restart();
                await TickUntilAsync(bot, clock, () => logger.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"));
                var store = new WorkerWorkflowStore(folder.FullName);
                store.Begin(true);
                Check(store.Read<HuntController.Checkpoint>("hunt") is { Trip: null }, "已结束的行程不能再次返回");
                store.Begin(false);
                Check(store.Read<HuntController.Checkpoint>("hunt") is null, "手动重新开始不续接旧行程");
            }
            finally { folder.Delete(true); }
        }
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
            else
            {
                service.AuctionWindowClosed = true;
                await bot.TickAsync(default);
                Check(game.World.Position.Point == auctionPoint, "窗口消失不能证明成交");
                service.HasPendingTrade = true;
                clock.Advance(31000);
            }
        }

        await TickUntilAsync(bot, clock, () => logger.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        string[] merchantSteps = ["open:3488", "service:3488", "close:3488", "open:3290", "service:3290", "close:3290"];
        var expectedSteps = scenario is "unbound" or "merchant_unconfirmed" or "empty" or "manual_only" or "unreadable" ? merchantSteps : [.. merchantSteps, "auction:8673"];
        if (scenario is "empty" or "manual_only" or "unreadable")
            Check(service.InventoryReads == 1 && !game.Moves.Any(m => m.Route.Points.Contains(auctionPoint)) &&
                logger.Entries.Any(e => e.EventName == "maintenance.auction.skipped"), "没有可上架物品时不得前往拍卖行");
        if (scenario == "unbound") Check(service.InventoryReads == 0, "未绑定时无需查询拍卖背包");
        if (scenario == "open_retry") expectedSteps = [.. expectedSteps, "auction:8673"];
        Check(service.Events.SequenceEqual(expectedSteps), $"实际整备顺序：{string.Join(", ", service.Events)}");
        Check(game.World.Position.Point == Start, "拍卖行最后一站处理后返回原挂机点。");
        if (scenario == "pending")
        {
            clock.Advance(31000);
            await bot.TickAsync(default);
            Check(service.AuctionCloseInputs == 0 && service.TradeChecks == 1 && service.HasPendingTrade &&
                bot.State != HuntState.MaintenanceBlocked, "待确认上架应保留原单，返程后继续挂机并复查。");
            await bot.TickAsync(default);
            Check(service.TradeChecks == 1, "不能每帧反复核对旧单。");
            service.AuctionPostConfirmed = true;
            clock.Advance(3100);
            await bot.TickAsync(default);
            Check(!service.HasPendingTrade && service.TradeChecks == 2, "迟到的成交确认应解除交易限制。");
        }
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
                toAuction.CornerReachOverride?.Invoke(0) == .45m && fromAuction.CornerReachOverride?.Invoke(0) == .45m,
                "自动整备进拍卖行和返程都保留 A* 楼梯转角、分段航点及单向过渡跳跃。");
        }
    }

    internal static async Task MaintenanceOutboundRestoresVitalsAsync(bool toAuction)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 40);
        var auctioneer = Merchant(8673, 110) with { CanAuction = true, SellsGoods = false, CanRepair = false };
        var destination = (toAuction ? auctioneer : merchant).Position!.Value;
        var halfway = new HuntRoutePoint(20, 0, 0);
        var restPoint = toAuction ? merchant.Position!.Value : halfway;
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, CareSkill, BelowPercent: 75);
        var healthy = CareFrame(inCombat: false);
        healthy = healthy with
        {
            Player = healthy.Player with { Health = new(100, 100), Mana = new(100, 100) },
            Pet = healthy.Pet! with { Health = new(100, 100) }
        };
        game.Care = healthy;
        var depleted = healthy with
        {
            Player = healthy.Player with { Mana = new(35, 100) },
            Pet = healthy.Pet! with { Health = new(60, 100) }
        };
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            if (toAuction) game.Care = depleted;
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        service.OnAuction = (_, _, _) => new AuctionListingResult(1, 1, 1) { WindowClosed = true };
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var goal = request.Route.Points[^1];
            if (!toAuction && goal == destination && game.World.Position.Point == Start)
            {
                Check(await keepMoving(game.World, token), "满血满蓝时可开始整备去程。");
                game.World = game.World with { Position = Position(halfway) };
                game.Care = depleted;
                clock.Advance(31000);
                Check(!await keepMoving(game.World, token) && game.CareActions.Count == 0,
                    "去商人途中血蓝跌破阈值，先停步，再由主循环维护。");
                return HuntMove.Interrupted;
            }
            game.World = game.World with { Position = Position(goal) };
            return HuntMove.Arrived;
        };
        var bot = new HuntController(Settings with
        {
            Maintenance = new() { CleanupNpc = merchant, AuctionNpc = toAuction ? auctioneer : null, BagFilter = new() { Auction = ["皮革"] } },
            Care = new() { Rules = [heal], Rest = new() { Enabled = true } }
        }, game, log, [], [], clock, new FakeHuntNavigation(), service);

        await TickUntilAsync(bot, clock, () => game.CareActions.Count > 0 || game.World.Position.Point == destination);
        Check(game.CareActions.SequenceEqual([heal]) && game.World.Position.Point == restPoint && !service.WindowOpen,
            "去交易下一站前，在无交易窗口时先治疗低血量的宝宝。");
        game.Care = depleted with { Pet = healthy.Pet };
        await bot.TickAsync(default);
        Check(bot.IsRecovering && game.World.Position.Point == restPoint,
            "宝宝回血后，角色蓝量不足时在同一位置原地恢复。");
        game.Care = healthy;
        await TickUntilAsync(bot, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        string[] merchantEvents = ["open:3488", "service:3488", "close:3488"];
        Check(!bot.IsRecovering && game.World.Position.Point == Start &&
            service.Events.SequenceEqual(toAuction ? [.. merchantEvents, "auction:8673"] : merchantEvents) &&
            !log.Entries.Any(entry => entry.EventName == "hunt.maintenance.route_stalled"),
            "恢复后继续同一趟整备，交易只执行一次并回到原挂机点。");
    }

    internal static async Task MaintenanceReturnRestoresVitalsAsync(bool duringWalk)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 40);
        var halfway = new HuntRoutePoint(36, 0, 0);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var heal = new CareRule(CareSubject.PlayerHealth, CareTiming.Always, CarePotion);
        var buff = new CareRule(CareSubject.PlayerAura, CareTiming.Always, CareSkill, AuraId: 123);
        var initialCare = CareFrame(inCombat: false);
        SetVitals(100, 100);
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            if (!duringWalk) SetVitals(39, 35);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var plans = new List<HuntRoutePoint>();
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) =>
            {
                if (to == Start) plans.Add(from.Point);
                return GroundRoute(from, to);
            }
        };
        var interrupted = false;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var goal = request.Route.Points[^1];
            if (duringWalk && goal == Start && !interrupted && game.World.Position.Point == merchant.Position)
            {
                Check(await keepMoving(game.World, token), "血蓝充足时继续返程。");
                game.World = game.World with { Position = Position(halfway) };
                clock.Advance(31000);
                SetVitals(39, 35);
                interrupted = !await keepMoving(game.World, token);
                Check(interrupted && game.CareActions.Count == 0, "途中跌破阈值先停止移动，移动中不发维护键。");
                return HuntMove.Interrupted;
            }
            game.World = game.World with { Position = Position(goal) };
            return HuntMove.Arrived;
        };
        var bot = new HuntController(Settings with
        {
            Maintenance = new() { CleanupNpc = merchant },
            Care = new() { Rules = [buff, heal], Rest = new() { Enabled = true } }
        }, game, log, [], [], clock, navigation, service);
        await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3488"));
        await TickUntilAsync(bot, clock, () => game.CareActions.Count > 0 || game.World.Position.Point == Start);
        var restingAt = duringWalk ? halfway : merchant.Position!.Value;
        Check(game.CareActions.SequenceEqual([heal]) && game.World.Position.Point == restingAt && !service.WindowOpen,
            "关闭交易窗口后，返程时血量不足先使用回血药。");

        clock.Advance(1000);
        await bot.TickAsync(default);
        Check(game.CareActions.SequenceEqual([heal]) && !bot.IsRecovering && game.World.Position.Point == restingAt,
            "血量恢复尚未确认时，等原动作结果，不重复使用药水或重新走路。");

        SetVitals(90, 35);
        await bot.TickAsync(default);
        Check(bot.IsRecovering && game.World.Position.Point == restingAt,
            "回血确认后，蓝量不足仍需原地恢复。");
        for (var mana = 40; mana <= 75; mana += 5)
        {
            clock.Advance(5000);
            SetVitals(90, mana);
            await bot.TickAsync(default);
        }
        Check(bot.IsRecovering && game.World.Position.Point == restingAt &&
            !log.Entries.Any(entry => entry.EventName == "hunt.maintenance.return_blocked"),
            "蓝量逐步恢复时保持等待，恢复用时不计为返程卡点。");

        SetVitals(90, 86);
        await TickUntilAsync(bot, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        Check(game.World.Position.Point == Start && !bot.IsRecovering &&
            game.CareActions.SequenceEqual([heal]) && service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]) &&
            plans.SequenceEqual(duringWalk ? [merchant.Position!.Value, halfway] : [merchant.Position!.Value]),
            "恢复达标后，从实际恢复的位置继续回原挂机点且不重开整备。");

        void SetVitals(long health, long mana) => game.Care = initialCare with
        {
            Player = initialCare.Player with { Health = new(health, 100), Mana = new(mana, 100) }
        };
    }

    internal static async Task MaintenanceReturnSurveyDiagnosticsAsync()
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            game.Monsters = new(Scope, []) { Incomplete = true, Publication = 42 };
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var navigation = new FakeHuntNavigation { MaintenanceLeg = (from, to, _) => GroundRoute(from, to) };
        var hunt = new HuntController(Settings with { Maintenance = new() { CleanupNpc = Merchant(3488, 40) } },
            game, log, [], [], clock, navigation, service);
        for (var i = 0; i < 60; i++)
        {
            clock.Advance(1000);
            await hunt.TickAsync(default);
        }
        Check(game.World.Position.Point == Start &&
            log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed") &&
            !log.Entries.Any(entry => entry.EventName == "hunt.maintenance.return_blocked"),
            "怪物快照持续不完整也应走回挂机点。");
    }

    internal static async Task MaintenanceReturnStopsRepeatingRecoveryStepsAsync()
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 40);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var returning = false;
        var routeAvailable = false;
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) => returning && to == Start && !routeAvailable ? null : GroundRoute(from, to),
            Recover = (from, _, _) => GroundRoute(from, from.Point with { X = from.Point.X + 2 })
        };
        service.OnService = (_, _, _) =>
        {
            returning = true;
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var hunt = new HuntController(Settings with { Maintenance = new() { CleanupNpc = merchant } },
            game, log, [], [], clock, navigation, service);
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(5000);
            await hunt.TickAsync(default);
        }
        Check(returning && navigation.RecoveryCalls is > 0 and <= 3 &&
            log.Entries.Any(entry => entry.EventName == "hunt.maintenance.return_blocked"),
            "挪了几步但仍无整段返程路线时，必须收手并报告当前卡点。");

        routeAvailable = true;
        clock.Advance(31000);
        await TickUntilAsync(hunt, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        Check(game.World.Position.Point == Start, "后续出现可信返程路线时继续回原挂机点。");
    }

    internal static async Task MaintenanceTravelDefersAfterNoProgressAsync(bool onlyRecoverySteps = false)
    {
        if (!onlyRecoverySteps) await MaintenanceWalkTimeoutExcludesPlanningAsync();
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 120);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var openingBlocked = true;
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) => onlyRecoverySteps && openingBlocked ? null : GroundRoute(from, to),
            Recover = onlyRecoverySteps ? (from, _, _) => GroundRoute(from, from.Point with { X = from.Point.X + 2 }) : null
        };
        game.FollowMovement = (request, _, _) =>
        {
            if (openingBlocked && !onlyRecoverySteps) return Task.FromResult(HuntMove.Interrupted);
            game.World = game.World with { Position = Position(request.Route.Points[^1]) };
            return Task.FromResult(HuntMove.Arrived);
        };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var hunt = new HuntController(Settings with { Maintenance = new() { CleanupNpc = merchant } },
            game, log, [], [], clock, navigation, service);
        await TickUntilAsync(hunt, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.route_deferred"));
        if (onlyRecoverySteps)
            Check(navigation.RecoveryCalls == 3, $"反复挪动短步也要在有限次数内结束脱困，实际 {navigation.RecoveryCalls} 次。");
        else
            Check(log.Entries.Any(entry => entry.EventName == "hunt.maintenance.route_stalled" &&
                Equals(entry.Fields["reason"], "no_progress")), "反复走路无进展时记录原因。");
        Check(service.Events.Count == 0, "没有到达商人时不得开始交易。");
        var moves = game.Moves.Count;
        await hunt.TickAsync(default);
        Check(game.Moves.Count == moves, "延后重算期间不得重复原地出发。");

        openingBlocked = false;
        clock.Advance(31000);
        await TickUntilAsync(hunt, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]),
            "安全路线恢复后只服务一次并继续挂机。");
    }

    private static async Task MaintenanceWalkTimeoutExcludesPlanningAsync()
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) =>
            {
                clock.Advance(20_000);
                return GroundRoute(from, to);
            }
        };
        game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Interrupted);
        var hunt = new HuntController(Settings with { Maintenance = new() { CleanupNpc = Merchant(3488, 640) } },
            game, log, [], [], clock, navigation, service);
        await hunt.TickAsync(default);
        clock.Advance(8_480);
        await hunt.TickAsync(default);
        Check(game.Moves.Count == 2 && !log.Entries.Any(e => e.EventName == "hunt.maintenance.route_stalled"),
            "两次各 20 秒的规划结束时共经过 48.48 秒，实际停滞仅 8.48 秒，仍可沿原行程出发。");
        clock.Advance(21_519);
        await hunt.TickAsync(default);
        Check(!log.Entries.Any(e => e.EventName == "hunt.maintenance.route_stalled"),
            "扣除多次规划耗时后，实际停滞 29,999 毫秒时仍未超时。");
        clock.Advance(1);
        await hunt.TickAsync(default);
        Check(log.Entries.Single(e => e.EventName == "hunt.maintenance.route_stalled").Fields["elapsedMs"] is 30_000d &&
            service.Events.Count == 0, "反复规划不能重置真实的停滞时间，累计满 30 秒时必须报告且不交易。");
    }

    internal static async Task MaintenanceReplansFromVerifiedSideStepAsync()
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 40);
        var blocked = new HuntRoutePoint(21, 0, 0);
        var stuck = new HuntRoutePoint(20, 0, 0);
        var side = new HuntRoutePoint(20, -.75m, 0);
        var movedAside = false;
        var observedRecovery = new List<RoutePosition>();
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) => to == merchant.Position && !movedAside
                ? new(from.MapId, from.Point, [blocked, to], 40) : GroundRoute(from, to),
            RecoverSide = (from, waypoint, obstacles) =>
            {
                Check(from.Point == stuck && waypoint == blocked && obstacles is not null,
                    "整备侧移使用同会话的受阻停点、实际卡点及危险范围。");
                observedRecovery.Add(from);
                return GroundRoute(from, side);
            }
        };
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        game.FollowMovement = (request, _, _) =>
        {
            var destination = request.Route.Points[^1];
            if (destination == merchant.Position && !movedAside)
            {
                game.World = game.World with { Position = Position(stuck) };
                throw new RouteWalkBlockedException("模拟去商人途中受阻。") { BlockedWaypoint = blocked };
            }
            if (destination == side)
            {
                Check(request.ReachDistance <= .30m, "位移不足一米时，到点半径必须能确认真的走开。");
                movedAside = true;
            }
            game.World = game.World with { Position = Position(destination) };
            return Task.FromResult(HuntMove.Arrived);
        };
        var hunt = new HuntController(Settings with { Maintenance = new() { CleanupNpc = merchant } },
            game, log, [], [], clock, navigation, service);
        await TickUntilAsync(hunt, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        Check(observedRecovery.Count == 1 && navigation.RecoveryCalls == 0 && movedAside && game.World.Position.Point == Start &&
            service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]),
            "整备受阻后只做一次已核实的侧移，完成同一趟服务并返回挂机点。");
    }

    internal static async Task MaintenanceLongWalkKeepsVerifiedProgressAsync(bool turnsAway = false)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 120);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var firstLegInterrupted = false;
        var detour = new HuntRoutePoint(-30, 0, 0);
        game.FollowMovement = (request, _, _) =>
        {
            if (firstLegInterrupted)
            {
                game.World = game.World with { Position = Position(request.Route.Points[^1]) };
                return Task.FromResult(HuntMove.Arrived);
            }

            firstLegInterrupted = true;
            clock.Advance(35000);
            game.World = game.World with { Position = Position(turnsAway ? detour : new HuntRoutePoint(70, 0, 0)) };
            if (turnsAway) request.WaypointChanged?.Invoke(request.Route.Points, 1);
            return Task.FromResult(HuntMove.Interrupted);
        };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) => turnsAway && !firstLegInterrupted
                ? new(from.MapId, from.Point, [detour, to], 180)
                : GroundRoute(from, to)
        };
        var hunt = new HuntController(Settings with { Maintenance = new() { CleanupNpc = merchant } },
            game, log, [], [], clock, navigation, service);
        await TickUntilAsync(hunt, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        Check(firstLegInterrupted && log.Entries.Count(entry => entry.EventName == "hunt.maintenance.started") == 1 &&
            log.Entries.All(entry => entry.EventName != "hunt.maintenance.route_deferred"),
            "长距离行走已经接近商人或到达绕路航点时，虽然途中中断，仍应继续同一趟整备。");
    }

    internal static async Task MaintenanceChecksMonsterChangesAfterSlowPlanningAsync()
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var merchant = Merchant(3488, 120);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) =>
            {
                clock.Advance(1500);
                game.Monsters = new(Scope, [GroupMonster("主动怪", new(25, 0, 0)), GroupMonster("同群主动怪", new(30, 0, 0))]);
                return GroundRoute(from, to);
            }
        };
        var hunt = new HuntController(Settings with { Mode = HuntMode.Free, Maintenance = new() { CleanupNpc = merchant } },
            game, new InMemoryAppLogger(), [], [], clock, navigation, service);

        await hunt.TickAsync(default);
        Check(game.Moves.Count == 1 && game.World.Position.Point == Start && service.Events.Count == 0,
            "算路期间新出现的主动怪抱团须在第一个移动动作前拦住该路线。");
    }

    internal static async Task MaintenanceWalksSafeSegmentsBeforeReplanningAsync()
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 150);
        var nearDanger = new HuntRoutePoint(74, 0, 0);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        var stoppedForDanger = false;
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) =>
            {
                if (from.Point == Start && !stoppedForDanger)
                {
                    clock.Advance(1500);
                    game.Monsters = new(Scope, [GroupMonster("巡逻主动怪", new(100, 0, 0)), GroupMonster("同群主动怪", new(107, 0, 0))]);
                    return new(from.MapId, from.Point, [new(60, 0, 0), to], 150);
                }
                return GroundRoute(from, to);
            }
        };
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            if (!stoppedForDanger)
            {
                Check(await keepMoving(game.World, token), "远处巡逻怪出现时，应先走仍然安全的前半段。");
                game.World = game.World with { Position = Position(nearDanger) };
                request.WaypointChanged?.Invoke(request.Route.Points, 1);
                clock.Advance(1500);
                Check(!await keepMoving(game.World, token), "接近新的抱团障碍时必须在进圈前停下。");
                stoppedForDanger = true;
                game.Monsters = new(Scope, []);
                return HuntMove.Interrupted;
            }
            game.World = game.World with { Position = Position(request.Route.Points[^1]) };
            return HuntMove.Arrived;
        };
        var hunt = new HuntController(Settings with { Mode = HuntMode.Free, Maintenance = new() { CleanupNpc = merchant } },
            game, log, [], [], clock, navigation, service);

        await TickUntilAsync(hunt, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        Check(stoppedForDanger && log.Entries.Count(entry => entry.EventName == "hunt.maintenance.started") == 1 &&
            service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]),
            "危险解除后从实际停点接着走，同一趟只交易一次。");
    }

    internal static async Task MaintenanceFindsLocalDetourBeforeGivingUpAsync()
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 150);
        var stop = new HuntRoutePoint(0, 30, 0);
        var next = new HuntRoutePoint(40, 55, 0);
        game.Monsters = new(Scope, [GroupMonster("主动怪", new(50, 0, 0)), GroupMonster("同群主动怪", new(55, 0, 0))]);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            game.Monsters = new(Scope, []);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var atDetour = false;
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) => to != merchant.Position ? GroundRoute(from, to) : from.Point == stop
                ? new(from.MapId, from.Point, [next, new(105, 55, 0), to], 200) : null,
            Local = (from, candidate, projected) => projected && from.Point == Start
                ? GroundRoute(from, candidate.Y > 15 ? stop : new(37, 0, 0)) : null
        };
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var goal = request.Route.Points[^1];
            if (!atDetour)
            {
                Check(goal == stop && await keepMoving(game.World, token),
                    "整段无路时只走已核实的安全旁路，排除进入抱团障碍的候选。");
                atDetour = true;
            }
            game.World = game.World with { Position = Position(goal) };
            return HuntMove.Arrived;
        };
        var hunt = new HuntController(Settings with { Mode = HuntMode.Free, Maintenance = new() { CleanupNpc = merchant } },
            game, log, [], [], clock, navigation, service);

        await hunt.TickAsync(default);
        Check(atDetour && service.Events.Count == 0, "到临时落脚点后仍须接着找商人。");
        await TickUntilAsync(hunt, clock, () => log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]),
            "从正式落脚点重新规划，到达原商人后执行同一趟整备。");
    }

    internal static async Task MaintenanceOutboundIgnoresDangerAsync(string scenario)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var toAuction = scenario == "auction";
        var merchant = Merchant(3488, toAuction ? 0 : 150);
        var auctioneer = Merchant(8673, 150) with { CanAuction = true, SellsGoods = false, CanRepair = false };
        var destination = (toAuction ? auctioneer : merchant).Position!.Value;
        var patrol = new NearbyMonster(Guid.NewGuid(), 25, "高等级主动怪", new(65, 0, 0), Level: 25, Aggressive: true);
        var elite = EliteAt(new(105, 0, 0));
        var recoveryPoint = new HuntRoutePoint(6, 0, 0);
        game.Monsters = new(Scope, scenario switch
        {
            "multiple" => [patrol, elite],
            "recovery" => [patrol with { Position = new(43, 0, 0) }],
            _ => []
        });
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            if (toAuction) game.Monsters = new(Scope, [patrol, elite]);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var navigation = new FakeHuntNavigation
        {
            Local = (_, _, _) => null,
            Recover = (from, _, _) => scenario == "recovery" && from.Point == Start ? GroundRoute(from, recoveryPoint) : null
        };
        navigation.Near = (from, to, _) =>
        {
            if (scenario == "recovery" && from.Point == Start) return null;
            var route = GroundRoute(from, to);
            return navigation.NearObstacles[^1]?.Blocks(route) == true ? null : route;
        };
        var stopped = false;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var goal = request.Route.Points[^1];
            if (goal == destination && scenario is "new_blocker" or "attacked")
            {
                Check(await keepMoving(game.World, token), "去程开始时可以正常走路。");
                game.World = game.World with { Position = Position(new(54, 0, 0)) };
                game.Monsters = scenario == "new_blocker"
                    ? new(Scope, [patrol, elite])
                    : new(Scope, [patrol with { Target = game.World.Session.Player }]);
                clock.Advance(1000);
            }
            if (!await keepMoving(game.World, token))
            {
                stopped = true;
                return HuntMove.Interrupted;
            }
            game.World = game.World with { Position = Position(goal) };
            return HuntMove.Arrived;
        };
        var hunt = new HuntController(Settings with
        {
            Mode = HuntMode.Free,
            Maintenance = new() { CleanupNpc = merchant, AuctionNpc = toAuction ? auctioneer : null, BagFilter = new() { Auction = ["皮革"] } }
        }, game, log, [], [], clock, navigation, service);

        await TickUntilAsync(hunt, clock, () => stopped || game.World.Position.Point == destination);
        if (scenario == "attacked")
        {
            Check(stopped && service.Events.Count == 0, "去程受击后停步，尚未交易。");
            await hunt.TickAsync(default);
            Check(game.Inputs.Contains(HuntInput.SelectEnemy), "已攻击的危险怪仍可被选中反击。");
            return;
        }
        Check(!stopped && game.World.Position.Point == destination, "危险圈不能阻止走到整备地点。");
        if (scenario == "recovery")
            Check(game.Moves.Any(move => move.Route.Points[^1] == recoveryPoint), "地形无路时可短步脱困续走。");
        if (toAuction)
            Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]), "商人关窗后继续去拍卖师。");
    }

    internal static async Task MaintenanceReturnIgnoresDangerAsync(string scenario,HuntLossModel? returnModel=null)
    {
        var game = MaintenanceGame();
        game.WorldGeneration=Guid.NewGuid();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var merchant = Merchant(3488, 150);
        var merchantPoint = merchant.Position!.Value;
        var recoveryPoint = new HuntRoutePoint(143, 0, 0);
        var highLevel = new NearbyMonster(Guid.NewGuid(), 25, "高等级主动怪", new(105, 0, 0), Level: 25, Aggressive: true);
        var elite = new NearbyMonster(Guid.NewGuid(), 26, "精英", new(60, 0, 0), Level: 15) { Rank = MonsterRank.Elite };
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            game.Monsters = new(Scope, scenario switch
            {
                "mixed" => [highLevel,highLevel with {Id=Guid.NewGuid(),Level=1,Position=new(30,0,0)}],
                "low" or "narrow" or "clears" => [highLevel with {Level=1}],
                "other_floor" => [highLevel with {Level=1, Position=new(100,0,20)}],
                "multiple" => [highLevel, elite],
                "recovery" => [highLevel],
                _ => []
            });
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var navigation = new FakeHuntNavigation
        {
            Recover = (from, _, _) => GroundRoute(from, recoveryPoint)
        };
        navigation.Near = (from, to, _) =>
        {
            if (scenario=="mixed" && to==Start && navigation.NearObstacles[^1]?.Circles.Count==1)
                return GroundRoute(from,to,270) with {Waypoints=[new(150,60,0),new(30,60,0),new(30,0,0),Start]};
            if (scenario=="low" && to==Start && navigation.NearObstacles[^1]?.Blocks(GroundRoute(from,to))==true)
                return GroundRoute(from,to,220) with {Waypoints=[new(145,35,0),new(50,35,0),Start]};
            if (scenario == "recovery" && to == Start && from.Point == merchantPoint) return null;
            var route = GroundRoute(from, to);
            return navigation.NearObstacles[^1]?.Blocks(route) == true ? null : route;
        };
        var stopped = false;
        var pausedInDanger = false;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var goal = request.Route.Points[^1];
            if (goal == Start && scenario == "resume_inside" && !pausedInDanger)
            {
                Check(await keepMoving(game.World, token), "应先离开商人位置。");
                game.World = game.World with { Position = Position(new(115, 0, 0)) };
                game.Monsters = new(Scope, [highLevel]);
                pausedInDanger = true;
                return HuntMove.Interrupted;
            }
            if (goal == Start && !stopped && scenario is "new_blocker" or "attacked" or "group")
            {
                Check(await keepMoving(game.World, token), "返程开始时可以正常走路。");
                game.World = game.World with { Position = Position(new(115, 0, 0)) };
                game.Monsters = new(Scope, scenario switch
                {
                    "attacked" => [highLevel with { Target = game.World.Session.Player }],
                    "group" =>
                    [
                        highLevel with { Level = 15 },
                        highLevel with { Id = elite.Id, Level = 15, Position = new(95, 0, 0) }
                    ],
                    _ => [highLevel, elite]
                });
                clock.Advance(1000);
            }
            if (!await keepMoving(game.World, token))
            {
                stopped = true;
                return HuntMove.Interrupted;
            }
            game.World = game.World with { Position = Position(goal) };
            return HuntMove.Arrived;
        };
        var settings = Settings with { Maintenance = new() { CleanupNpc = merchant } };
        if (scenario is "multiple" or "group") settings = settings with { Mode = HuntMode.Free };
        var hunt = new HuntController(settings, game, log, [], [], clock, navigation, service,returnModel:returnModel);

        await TickUntilAsync(hunt, clock, () => stopped || log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"));
        if (scenario is "low" or "narrow" or "clears" or "other_floor" or "mixed" or "new_blocker" or "group")
        {
            var decision = hunt.TrainingContext().ReturnPath!;
            Check(!stopped && game.World.Position.Point == Start && decision.Valid &&
                game.Moves.Last().Route.Points.SequenceEqual([Start]) && decision.Step == 1,
                "未受攻击时直接按地形路线返程，不因怪物暂停或绕行 " + scenario);
            var records=new List<HuntTrainingFrame>();
            if (returnModel!=null)
                Check(decision.Forecast is not null && hunt.TrainingPolicy(null).ReturnModel==returnModel.Revision,
                    "return delay predicted before movement "+decision);
            var recorder=new HuntTrainingRecorder(Scope.Player,4,"Adaptive",records.Add,hunt.TrainingContext,clock,
                policy:hunt.TrainingPolicy(null));
            recorder.Observe(game.World,game.WorldGeneration,1,false);
            clock.Advance(5000);
            recorder.Observe(game.World,game.WorldGeneration,2,false);
            Check(records.Count==2 && HuntTrainingFrame.Unpack(records[0].Pack()).ReturnPath==decision &&
                records[1].ReturnPath==null && records[0].ReturnResult is {Valid:true} done &&
                done.Trip==decision.Trip && done.Plans==decision.Step && done.Waits==0 &&
                records[1].ReturnResult==null,"return training record "+scenario);
        }
        else if (scenario == "attacked")
        {
            Check(stopped && game.World.Position.Point != Start, "受击时仍需停步。");
            if (scenario == "attacked")
            {
                await hunt.TickAsync(default);
                Check(game.Inputs.Contains(HuntInput.SelectEnemy), "危险怪实际攻击时可被选中反击。");
            }
        }
        else
        {
            Check(!stopped && game.World.Position.Point == Start, "危险圈不能阻止回到原挂机点。");
            if (scenario == "recovery")
                Check(game.Moves.Any(move => move.Route.Points[^1] == recoveryPoint), "地形无路时仍可执行脱困短步。");
        }
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]), "返程期间不重复交易。");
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
            BagFilter = new() { Auction = ["皮革"] }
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
        }, game, new MaintenanceFake(game) { AuctionItem = scenario == "empty" ? "石头" : "皮革" }, planner, (world, _) =>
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
            "face_blocked" or "face_session_changed" or "listing_not_run" =>
                new[] { "sale", "maintenance_completed", "close", "plan", "walk", "face" },
            "arrived" or "listed" => ["sale", "maintenance_completed", "close", "plan", "walk", "face", "list"],
            "replan" => ["sale", "maintenance_completed", "close", "plan", "walk", "plan", "walk", "face", "list"],
            "unreachable" => ["sale", "maintenance_completed", "close", "plan"],
            "empty" or "close_failed" => ["sale", "maintenance_completed", "close"],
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
            "empty" or "unbound" or "unconfirmed" => result.AuctionTravel is null,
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
        var changed = await DmaAuctionListing.RunQueueAsync(new([first, second, third with { Name = "中毛皮" }]),
            filter with { Auction = ["中皮", "中毛皮"] }, (item, _) =>
            {
                attempts.Add((item.Id, item.Quantity));
                return Task.FromResult(new AuctionItemResult(new(null, item.Quantity), true, null));
            }, default, original => attempts.Count == 0 ? original : original with { Keep = ["中皮"] });
        Check(changed is { Candidates: 2, Listed: 2, Quantity: 21 } &&
            attempts.Select(x => x.Id).SequenceEqual([first.Id, third.Id]), "中途改为保留应跳过排队的同名物品并继续其他上架。");
        attempts.Clear();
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

    internal static async Task LevelThreeSkinningAsync()
    {
        foreach (var hunter in new[] { true, false })
        foreach (var knife in new[] { true, false })
        {
            var clock = new Clock();
            var game = MaintenanceGame();
            game.World = game.World with { PlayerLevel = 3 };
            var service = new MaintenanceFake(game) { Training = new(knife, false) };
            var bot = new HuntController(Settings with
            {
                HunterEnabled = hunter, Maintenance = new() { CleanupNpc = Merchant(100, 40), ArrowNpc = Merchant(200, 60) }
            }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
            await TickUntilAsync(bot, clock, () => service.Events.Contains("learn"));
            Check(service.Events.SequenceEqual(knife ? ["learn"] :
                new[] { "open:100", "service:100", "close:100", "open:200", "service:200", "knife", "close:200", "learn" }),
                "不满包也整备，买刀后学习，已有刀继续学习");
            Check(!service.Work.Any(s => s.HasFlag(MerchantServices.Arrows)), "满箭或非猎人不补箭");
        }
        CampNpc Site(uint entry, uint map, decimal x, CampNpcServices service = CampNpcServices.Skinning) =>
            new(Guid.NewGuid(), entry, "训练师", map, new(x, 0, 0), service);
        var sites = new[] { Site(1, 0, 1), Site(2, 1, 2, CampNpcServices.Vendor), Site(3, 1, 5), Site(4, 1, 9) };
        Check(SkinningTraining.Nearest(sites, 1, new(0, 0, 0))?.EntryId == 3 &&
            SkinningTraining.Nearest(sites, 0, new(0, 0, 0))?.EntryId == 1 &&
            SkinningTraining.Nearest(sites, 530, new(0, 0, 0)) == null &&
            !SkinningTraining.MatchesTitle("初级制皮训练师"), "同地图最近的剥皮师，排除制皮与普通商人");
    }

    internal static async Task MaintenanceWaitsForLevelThreeAsync()
    {
        foreach (var mode in new[] { HuntMode.Stationary, HuntMode.Path, HuntMode.Free })
        {
            var clock = new Clock();
            var vendor = Merchant(3158, 55);
            var hunter = mode != HuntMode.Stationary;
            var game = FreeGame(FreeMonster("新手怪", 2, 5));
            var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 200) };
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
                    $"{mode} 的等级 {level?.ToString() ?? "未确认"} 只满包、缺箭时不前往商人。");
            }
            service.Supplies = service.Supplies with { NeedsRepair = true };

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

    internal static async Task MaintenanceAmmoAloneDoesNotStartTripAsync(long arrows)
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        var vendor = Merchant(3488, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(4, arrows) };
        var bot = new HuntController(Settings with
        {
            HunterEnabled = true,
            Maintenance = new() { CleanupNpc = vendor, ArrowRestockThreshold = 200 }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

        await bot.TickAsync(default);
        Check(game.Moves.Count == 0 && service.Events.Count == 0,
            "Ammo alone cannot start an automatic merchant trip.");
    }

    internal static async Task MaintenanceWithEmptyAmmoReturnsAsync(bool purchaseSucceeds)
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        var vendor = Merchant(3488, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(0, 0) };
        var bot = new HuntController(HunterMeleeSettings(HuntMode.Free) with
        {
            Maintenance = new() { CleanupNpc = vendor }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(4, purchaseSucceeds ? 2000 : 0);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null)
                { Arrows = purchaseSucceeds ? ArrowSupplyOutcome.Full : ArrowSupplyOutcome.NoOffer });
        };

        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start && service.Work.Count == 1);
        Check(service.Work.SequenceEqual([MerchantServices.Sale | MerchantServices.Repair | MerchantServices.Arrows]) &&
            !service.WindowOpen, "An independently triggered visit must still attempt to replenish arrows.");

        SetMeleeTestTarget(game, Guid.NewGuid(), new(20, 0, 0));
        await bot.TickAsync(default);
        Check(purchaseSucceeds ? game.Spells.SequenceEqual([Opening.SpellId]) :
            game.Spells.Count == 0 && bot.State == HuntState.Approach,
            "After the trip, replenished ammo permits ranged attacks and empty ammo closes for melee.");
    }

    internal static async Task MaintenanceResumesArrowSupplyAtLevelSevenAsync()
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        game.World = game.World with { PlayerLevel = 6, HasActivePet = true };
        var vendor = Merchant(3158, 55);
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 600) };
        service.OnService = (_, flags, _) =>
        {
            service.Supplies = Supplies(4, flags.HasFlag(MerchantServices.Arrows) ? 2000 : 600);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var bot = new HuntController(Settings with
        {
            HunterEnabled = true, Maintenance = new() { CleanupNpc = vendor }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

        await TickUntilAsync(bot, clock, () => service.Work.Count == 1 && game.World.Position.Point == Start);
        Check(!service.Work[0].HasFlag(MerchantServices.Arrows), "At level six, 600 carried arrows already meet the starter limit.");

        clock.Advance(2100);
        game.World = game.World with { PlayerLevel = 7 };
        service.Supplies = Supplies(0, 600);
        await TickUntilAsync(bot, clock, () => service.Work.Count == 2);
        Check(service.Work[1].HasFlag(MerchantServices.Arrows), "The next full-bag visit can replenish above 600 at level seven.");
    }

    internal static async Task DisabledMaintenanceAsync()
    {
        var game = FreeGame();
        var service = new MaintenanceFake(game) { Supplies = Supplies(0, 0) with { NeedsRepair = true } };
        var start = new HuntRoutePoint(40, 0, 0);
        var settings = Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = new(1, start) },
            Maintenance = new() { Enabled = false, CleanupNpc = Merchant(3488, 100) }
        };
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], new Clock(), new FakeHuntNavigation(), service);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == start && service.Events.Count == 0, "关闭整备后应直接到挂机起点。");

        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkerWorkflowStore(folder.FullName);
            var trip = new HuntController.TripCheckpoint(Start, [], null, HuntController.MaintenancePhase.Return);
            store.Save("hunt", new HuntController.Checkpoint(Scope.Player, Scope.Map, HuntMode.Free, trip));
            var restarted = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], new Clock(),
                new FakeHuntNavigation(), service, workflows: store);
            await restarted.TickAsync(default);
            Check(store.Read<HuntController.Checkpoint>("hunt") is { Trip: null } && game.World.Position.Point == start,
                "重启后不应继续上次的整备返程。");
        }
        finally { folder.Delete(true); }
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
        service.Supplies = Supplies(free: full ? 0 : 4, arrows: full ? 1400 : 200) with { NeedsRepair = !full };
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

    internal static async Task MaintenanceVisitsRepairAndArrowVendorsAsync()
    {
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var repair = Merchant(3490, 55) with { SellsGoods = false };
        var arrow = Merchant(3489, 90) with { CanRepair = false };
        var service = new MaintenanceFake(game)
        {
            Supplies = Supplies(free: 4, arrows: 1400) with { NeedsRepair = true }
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
        await TickUntilAsync(bot, clock, () => bot.State == HuntState.MaintenanceBlocked);
        Check(game.World.Position.Point == arrow.Position && service.Work.Count == 2,
            "未确认低耐久解除时暂不返回，也不重复提交交易。");
        service.Supplies = service.Supplies with { NeedsRepair = false };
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
        var arrows = hasArrows ? 200 : 0;
        var service = new MaintenanceFake(game) { Supplies = Supplies(0, arrows) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(4, arrows);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null)
                { Arrows = ArrowSupplyOutcome.InsufficientFunds });
        };
        var bot = new HuntController(HunterMeleeSettings(HuntMode.Free) with
        {
            FreeHunt = new() { Start = new(1, Start) },
            Maintenance = new() { CleanupNpc = merchant, ArrowNpc = merchant }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

        await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3158") &&
            game.World.Position.Point == Start);
        clock.Advance(31_000);
        await bot.TickAsync(default);
        Check(service.Events.SequenceEqual(["open:3158", "service:3158", "close:3158"]) && game.Moves.Count == 2,
            "An unaffordable refill cannot block the return or start another trip after cooldown.");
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

    internal static async Task LowDurabilityWithoutVendorAsync()
    {
        var game = FreeGame(FreeMonster("新手怪", 9, 5));
        game.World = game.World with { PlayerLevel = 9 };
        var clock = new Clock();
        var service = new MaintenanceFake(game) { Supplies = Supplies(5, 1000) with { NeedsRepair = true } };
        var bot = new HuntController(Settings with { Mode = HuntMode.Free }, game, NoOpAppLogger.Instance,
            [], [], clock, new FakeHuntNavigation(), service);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.MaintenanceBlocked && !game.Inputs.Contains(HuntInput.SelectEnemy),
            "未配置商人时也不能带着低耐久主动选怪");
        service.Supplies = service.Supplies with { NeedsRepair = false };
        clock.Advance(3000);
        await bot.TickAsync(default);
        Check(game.Inputs.Contains(HuntInput.SelectEnemy), "确认耐久正常后应恢复选怪");
    }

    internal static async Task LowDurabilityRouteRetryAsync()
    {
        var game = FreeGame(FreeMonster("新手怪", 9, 5));
        game.World = game.World with { PlayerLevel = 9 };
        var clock = new Clock();
        var service = new MaintenanceFake(game) { Supplies = Supplies(5, 1000) with { NeedsRepair = true } };
        var nav = new FakeHuntNavigation { Start = (_, _) => null };
        var settings = Settings with { Mode = HuntMode.Free, Maintenance = new() { RepairNpc = Merchant(3488, 60) } };
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, nav, service);
        for (var i = 0; i < 12; i++)
        {
            await bot.TickAsync(default);
            clock.Advance(1000);
        }
        Check(!game.Inputs.Contains(HuntInput.SelectEnemy) && service.Events.Count == 0 &&
            bot.State == HuntState.MaintenanceBlocked, "维修不可达时重试间隔及推迟期间禁止主动打怪");
    }

    internal static async Task MaintenanceDefersUnreadableMerchantServicesAsync(bool noArrows)
    {
        var game = FreeGame();
        game.World = game.World with { HasActivePet = true };
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var merchant = Merchant(3488, 55);
        var arrows = noArrows ? 0 : 150;
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: arrows) with { NeedsRepair = !noArrows } };
        var bot = new HuntController(Settings with { HunterEnabled = true, Maintenance = new() { CleanupNpc = merchant } },
            game, logger, [], [], clock, new FakeHuntNavigation(), service);
        service.OnService = (_, work, _) =>
        {
            service.Supplies = Supplies(free: 7, arrows: arrows) with { NeedsRepair = !noArrows };
            return Task.FromResult(new MerchantSaleResult(7, [], [], null)
                { Repair = work.HasFlag(MerchantServices.Repair) ? RepairOutcome.Unavailable : RepairOutcome.Skipped,
                    Arrows = ArrowSupplyOutcome.Unavailable });
        };

        if (noArrows)
            await TickUntilAsync(bot, clock, () => logger.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed") &&
                game.World.Position.Point == Start);
        else
            await TickUntilAsync(bot, clock, () => logger.Entries.Any(entry => entry.EventName == "hunt.maintenance.supplies_deferred"));
        Check(!service.WindowOpen && service.Events.SequenceEqual(
                ["open:3488", "service:3488", "close:3488", "open:3488", "service:3488", "close:3488"]) &&
            service.Work.SequenceEqual([MerchantServices.Sale | MerchantServices.Repair | MerchantServices.Arrows, MerchantServices.Arrows]),
            "补箭持续短读时只重开一次，随后关窗并结束本次访问。");
        for (var tick = 0; tick < 5; tick++)
        {
            clock.Advance(1000);
            await bot.TickAsync(default);
        }
        Check(service.Work.Count == 2 && !service.WindowOpen, "补给恢复等待期间不应立即重进商人窗口。");
        if (!noArrows)
            Check(bot.State == HuntState.MaintenanceBlocked && !logger.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"),
                "修理不可用且耐久不足时禁止恢复打猎");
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

    internal static async Task MaintenanceFullBagLootAsync(string outcome)
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        var log = new InMemoryAppLogger();
        var vendor = Merchant(3488, 80);
        var stoppedAt = outcome == "departure" ? Start : new HuntRoutePoint(45, 0, 0);
        var corpse = stoppedAt with { X = stoppedAt.X + 1 };
        var attacker = new NearbyMonster(Guid.NewGuid(), 111, "威胁", corpse, Target: Scope.Player);
        var service = new MaintenanceFake(game)
        {
            Supplies = outcome == "sale" ? Supplies(free: 4, arrows: 2000) with { NeedsRepair = true }
                : Supplies(free: 0, arrows: 2000)
        };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = vendor } },
            game, log, [], [], clock, new FakeHuntNavigation(), service, new BagExpansionFake());
        if (outcome != "departure")
        {
            game.FollowMovement = (request, _, _) =>
            {
                Check(request.Route.Points[^1] == vendor.Position, "满包后从挂机点出发去商人。");
                game.World = game.World with { Position = Position(stoppedAt) };
                return Task.FromResult(HuntMove.Interrupted);
            };
            await bot.TickAsync(default);
            Check(bot.State == HuntState.TravelToMerchant && game.World.Position.Point == stoppedAt, "已在清包去程中。");
            game.FollowMovement = null;
        }

        game.World = game.World with { Target = new(attacker.Id, 40, true, false, corpse, Defending: true) };
        game.Monsters = new(Scope, [attacker]);
        game.Combat = Frame(attacker.Id);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight, "先应对攻击。");
        game.World = game.World with { Target = new(attacker.Id, 0, false, true, corpse) };
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == stoppedAt &&
            game.LootTargets.SequenceEqual([attacker.Id]), "清包去程先对刚击杀的尸体尝试普通拾取。");

        if (outcome == "full")
        {
            game.Loot = LootFrame(attacker.Id, stoppedAt, new(corpse, true, false)) with { WindowOpen = true, OwnWindow = true };
            await bot.TickAsync(default);
            clock.Advance(1500);
            await bot.TickAsync(default);
        }
        else
        {
            if (outcome == "skin") service.Supplies = Supplies(free: 2, arrows: 2000);
            await CheckTravelSkinAsync(bot, game, clock, log, attacker.Id, stoppedAt, corpse, outcome);
        }

        await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3488"));
        Check(game.LootActions.SequenceEqual(outcome != "full"
            ? [HuntLootAction.Loot, HuntLootAction.Skin] : [HuntLootAction.Loot]) && service.Work.Count == 1 &&
            game.World.Position.Point == vendor.Position, "同一具尸体的拾取和剥皮各最多一次，随后继续去原商人完成清包。");
        var expected = outcome == "full" ? "hunt.loot.window_skipped" : "hunt.loot.confirmed";
        Check(log.Entries.Any(entry => entry.EventName == expected), "依同一具尸体的窗口和掉落状态记录结果。");
    }

    internal static async Task MaintenanceReturnLootAsync(string outcome)
    {
        var clock = new Clock();
        var game = MaintenanceGame();
        var log = new InMemoryAppLogger();
        var vendor = Merchant(3488, 80);
        var stoppedAt = new HuntRoutePoint(45, 0, 0);
        var corpse = stoppedAt with { X = outcome == "blocked" ? 51 : 46 };
        var attacker = new NearbyMonster(Guid.NewGuid(), 111, "威胁", corpse, Target: Scope.Player);
        var service = new MaintenanceFake(game)
        {
            Supplies = outcome == "picked"
                ? Supplies(free: 5, arrows: 2000) with { NeedsRepair = true }
                : Supplies(free: 0, arrows: 2000)
        };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var bot = new HuntController(Settings with { EnableLoot = outcome != "disabled", Maintenance = new() { CleanupNpc = vendor } },
            game, log, [], [], clock, new FakeHuntNavigation(), service, new BagExpansionFake());
        if (outcome == "picked")
        {
            var previous = new NearbyMonster(Guid.NewGuid(), 112, "去程前的怪", Point1, Target: Scope.Player);
            game.World = game.World with { Target = new(previous.Id, 40, true, false, Point1, Defending: true) };
            game.Monsters = new(Scope, [previous]);
            game.Combat = Frame(previous.Id);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight, "清包前先应对攻击。");
            game.World = game.World with { Target = new(previous.Id, 0, false, true, Point1) };
            game.Monsters = new(Scope, []);
            game.Corpses[previous.Id] = new(Point1, true, false);
        }
        await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3488"));

        var interrupted = false;
        var approaches = 0;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var goal = request.Route.Points[^1];
            if (goal == corpse)
            {
                approaches++;
                return HuntMove.Blocked;
            }
            if (!interrupted)
            {
                Check(goal == Start, "商人关窗后正往原挂机点返程。");
                interrupted = true;
                game.World = game.World with
                {
                    Position = Position(stoppedAt), Target = new(attacker.Id, 40, true, false, corpse, Defending: true)
                };
                game.Monsters = new(Scope, [attacker]);
                game.Combat = Frame(attacker.Id);
                Check(!await keepMoving(game.World, token), "返程中遇到攻击须停下自卫。");
                return HuntMove.Interrupted;
            }
            game.World = game.World with { Position = Position(goal) };
            return HuntMove.Arrived;
        };
        await TickUntilAsync(bot, clock, () => interrupted);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight, "停在返程途中反击。");
        game.World = game.World with { Target = new(attacker.Id, 0, false, true, corpse) };
        game.Monsters = new(Scope, []);
        var lootReads = 0;
        if (outcome == "timeout")
        {
            game.LootRead = (id, _) =>
            {
                lootReads++;
                throw new HuntSnapshotTimeoutException("hunt.loot", id);
            };
        }

        if (outcome == "loot_rejected") game.RejectedLootAction = HuntLootAction.Loot;
        await bot.TickAsync(default);
        var skin = outcome is "picked" or "skin_timeout" or "defense" or "skin_rejected";
        var confirmedLoot = skin || outcome is "gone" or "wrong_soft";
        if (confirmedLoot || outcome is "unconfirmed" or "loot_rejected")
        {
            Check(game.World.Position.Point == stoppedAt && game.LootTargets.SequenceEqual([attacker.Id]),
                "返程自卫击杀后，在停步处先对同一具尸体尝试拾取。");
            if (confirmedLoot)
                await CheckTravelSkinAsync(bot, game, clock, log, attacker.Id, stoppedAt, corpse, outcome);
            else clock.Advance(2100);
        }
        else if (outcome == "blocked")
        {
            Check(approaches == 1 && game.LootActions.Count == 0, "拾取范围外先尝试接近，接近失败时不发交互键。");
        }

        await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start);
        Check(game.World.Position.Point == Start && log.Entries.Any(entry => entry.EventName == "hunt.maintenance.resumed"),
            "拾取完成、失败或关闭拾取后，在同一次整备里继续走回原挂机点。");
        Check(game.LootActions.SequenceEqual(skin ? [HuntLootAction.Loot, HuntLootAction.Skin] :
            confirmedLoot || outcome is "unconfirmed" or "loot_rejected" ? [HuntLootAction.Loot] : []) &&
            approaches == (outcome == "blocked" ? 1 : 0) && service.Work.Count == 1,
            "返程只对原尸体交互，失败后不重发、不折返，也不重复清包。");
        if (outcome == "timeout") Check(lootReads == 1, "拾取快照等待到时限后放下该尸体，避免下一轮继续等。");
        if (outcome is "wrong_soft" or "gone")
            Check(log.Entries.Any(e => e.EventName == "hunt.skin.skipped" && Equals(e.Fields["target"], attacker.Id) &&
                Equals(e.Fields["reason"], outcome == "gone" ? "corpse_missing" : "interaction_target_changed")),
                "返程放下剥皮前应记录尸体消失或软目标不符。");
        Check(log.Entries.Any(entry => entry.EventName == "hunt.loot.confirmed") == confirmedLoot,
            "只用原尸体的拾取结果确认成功。");
    }

    private static async Task CheckTravelSkinAsync(HuntController bot, Fake game, Clock clock, InMemoryAppLogger log,
        Guid id, HuntRoutePoint stoppedAt, HuntRoutePoint corpse, string outcome)
    {
        game.World = game.World with { Target = NoTarget };
        var skin = LootFrame(id, stoppedAt, new(corpse, false, true)) with { Selected = Guid.Empty, SoftInteract = id };
        game.Loot = skin;
        await bot.TickAsync(default);
        if (outcome == "skin_rejected") game.RejectedLootAction = HuntLootAction.Skin;
        if (outcome == "gone") game.Loot = skin with { Corpse = null };
        if (outcome == "wrong_soft") game.Loot = skin with { SoftInteract = Guid.NewGuid() };
        clock.Advance(650);
        await bot.TickAsync(default);
        if (outcome is "gone" or "wrong_soft")
        {
            Check(game.LootActions.SequenceEqual([HuntLootAction.Loot]), "尸体消失或交互目标变化时不剥皮。");
            return;
        }
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot, HuntLootAction.Skin]) &&
            game.LootTargets.SequenceEqual([id, id]) && game.World.Position.Point == stoppedAt,
            "整备途中即使满包也应对同一具可剥尸体尝试剥皮。");
        if (outcome == "skin_rejected")
        {
            Check(!log.Entries.Any(e => e.EventName == "hunt.skin.request"), "复核拒绝不能算作已发键。");
            return;
        }
        if (outcome == "skin_timeout")
        {
            game.Loot = skin with { Skinning = true, Busy = true };
            clock.Advance(10500);
            await bot.TickAsync(default);
            Check(log.Entries.Any(e => e.EventName == "hunt.skin.unconfirmed"), "未确认剥皮应超时放弃。");
            return;
        }
        if (outcome == "defense")
        {
            var threat = new NearbyMonster(Guid.NewGuid(), 113, "新威胁", corpse, Target: Scope.Player);
            game.World = game.World with { Target = new(threat.Id, 40, true, false, corpse, Defending: true) };
            game.Monsters = new(Scope, [threat]);
            game.Combat = Frame(threat.Id);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight, "等待剥皮时优先自卫。");
            game.World = game.World with { Target = NoTarget };
            game.Monsters = new(Scope, []);
        }
        game.Loot = skin with { WindowOpen = true, OwnWindow = true };
        await bot.TickAsync(default);
        if (outcome == "skin_full")
        {
            clock.Advance(1500);
            await bot.TickAsync(default);
            Check(log.Entries.Any(e => e.EventName == "hunt.loot.window_skipped" && Equals(e.Fields["phase"], "WaitSkin")),
                "剥皮产物装不下时放弃，不重发。");
            return;
        }
        game.Loot = skin with { Corpse = null };
        await bot.TickAsync(default);
        Check(log.Entries.Any(e => e.EventName == "hunt.skin.confirmed"), "确认剥皮产物窗口关闭。");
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

    private sealed class DirectoryFake(Fake game, MaintenanceDirectory directory) : MaintenanceFake(game), IMaintenanceDirectory
    {
        internal int Reads;
        public Task<MaintenanceDirectory?> ReadDirectoryAsync(HuntWorld frame, CancellationToken token)
        {
            Reads++;
            return Task.FromResult<MaintenanceDirectory?>(directory);
        }
    }

    internal static async Task MaintenanceDirectoryAsync()
    {
        static CampNpc Site(uint id, decimal x, CampNpcServices flags) =>
            new(Guid.NewGuid(), id, $"商人{id}", 1, new(x, 0, 0), flags);
        var vendor = Site(101, 40, CampNpcServices.Vendor);
        var repair = Site(102, 60, CampNpcServices.Repair | CampNpcServices.Vendor);
        var auction = Site(103, 100, CampNpcServices.Auction);
        var directory = new MaintenanceDirectory(1, [vendor, repair with { MapId = 0 }],
            [repair, vendor with { EntryId = 104, Position = Start }],
            [auction, repair with { EntryId = 105, Position = Start }]);
        foreach (var scenario in new[] { "sale", "repair", "both", "bound", "idle" })
        {
            var game = MaintenanceGame();
            var clock = new Clock();
            var log = new InMemoryAppLogger();
            var service = new DirectoryFake(game, directory)
            {
                Supplies = Supplies(scenario is "repair" or "idle" ? 5 : 0, 2000) with
                    { NeedsRepair = scenario is "repair" or "both" }
            };
            var config = Settings with
            {
                HunterEnabled = false, CleanupRoute = new(),
                Maintenance = new()
                {
                    CleanupNpc = scenario == "bound" ? Merchant(106, 50) : null,
                    BagFilter = new() { Auction = scenario == "sale" ? ["皮革"] : null }
                }
            };
            var bot = new HuntController(config, game, log, [], [], clock, new FakeHuntNavigation(), service);
            service.OnService = (_, _, _) =>
            {
                service.Supplies = Supplies(5, 2000);
                return Task.FromResult(new MerchantSaleResult(1, [], [], null) { Repair = RepairOutcome.Repaired });
            };
            service.OnAuction = (_, _, _) => new AuctionListingResult(1, 1, 1) { WindowClosed = true };
            if (scenario == "idle")
            {
                await bot.TickAsync(default);
                Check(service.Reads == 0 && service.Events.Count == 0, "没有整备需求时不扫描");
                continue;
            }
            await TickUntilAsync(bot, clock, () => log.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"));
            var id = scenario switch { "sale" => 101, "bound" => 106, _ => 102 };
            List<string> expected = [$"open:{id}", $"service:{id}", $"close:{id}"];
            Check(!game.Moves.Any(move => move.Route.Points.Contains(auction.Position)), "未绑定拍卖师时不得自动从目录选择。");
            Check(service.Events.SequenceEqual(expected) && game.World.Position.Point == Start &&
                service.Reads == (scenario == "bound" ? 0 : 1), $"自动整备 {scenario} {string.Join(",", service.Events)}");
        }
    }

    private class MaintenanceFake(Fake game) : IHuntMaintenanceSession, ISkinningSession
    {
        internal BagFilterSettings? LiveAuctionRules;
        public BagFilterSettings CurrentAuctionRules(BagFilterSettings filter) => LiveAuctionRules ?? filter;
        internal string? AuctionItem = "皮革";
        internal int InventoryReads;
        public Task<BagInventory?> ReadListingInventoryAsync(SkillGameSession session, CancellationToken token)
        {
            Check(session == game.World.Session && !WindowOpen, "只在同会话的商人关窗后核对背包");
            InventoryReads++;
            if (AuctionItem is null) throw new TimeoutException("背包未确认");
            return Task.FromResult<BagInventory?>(new([new(Guid.NewGuid(), 12, AuctionItem, 0, null, 1, 1) { Quality = ItemQuality.Common }]));
        }

        internal SkinningTraining? Training;
        public Task<SkinningTraining?> CheckSkinningAsync(HuntWorld frame, CancellationToken token) => Task.FromResult(Training);
        public Task<CleanupNpcBinding?> FindTrainerAsync(HuntWorld frame, CancellationToken token) =>
            Task.FromResult<CleanupNpcBinding?>(Merchant(900, 90));
        public Task<bool> BuyKnifeAsync(HuntWorld frame, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token)
        {
            Check(WindowOpen && Training is { HasKnife: false }, "只购买缺少的小刀");
            Training = Training! with { HasKnife = true };
            Events.Add("knife");
            return Task.FromResult(true);
        }
        public Task<bool> TrainAsync(HuntWorld frame, CleanupNpcBinding trainer, CancellationToken token)
        {
            Check(!WindowOpen && Training is { HasKnife: true, Learned: false } &&
                trainer.EntryId == 900 && frame.Position.Point == trainer.Position, "携刀到训练师处学习");
            Training = null;
            Events.Add("learn");
            return Task.FromResult(true);
        }

        internal HuntMaintenanceSupplies Supplies = HuntTests.Supplies(free: 4, arrows: 2000);
        internal List<string> Events { get; } = [];
        internal List<MerchantServices> Work { get; } = [];
        internal bool CanOpen = true;
        internal HuntRoutePoint? ExpectedStand;
        internal bool CanClose = true;
        internal bool WindowOpen;
        internal bool CloseBlockedByPopup;
        internal long BackpackArrows;
        internal bool GunEquipped;
        internal Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task>? DuringService;
        internal Func<CleanupNpcBinding, MerchantServices, CancellationToken, Task<MerchantSaleResult>>? OnService;
        internal Func<HuntWorld, CleanupNpcBinding, BagFilterSettings, AuctionListingResult>? OnAuction;
        internal bool AuctionWindowClosed;
        internal int AuctionCloseInputs;
        internal bool AuctionPostConfirmed;
        internal int AuctionConfirmationChecks;
        public bool HasPendingTrade { get; set; }
        internal int TradeChecks;
        public Task<bool> ReconcileTradeOnceAsync(HuntWorld expected, CancellationToken token)
        {
            TradeChecks++;
            HasPendingTrade = !AuctionPostConfirmed;
            return Task.FromResult(!HasPendingTrade);
        }

        internal bool SupplyTimeout;
        public Task<bool?> TryHasFreeSlotAsync(SkillGameSession session, CancellationToken token) =>
            Task.FromResult<bool?>(Supplies.Session == session && !SupplyTimeout ? Supplies.FreeBagSlots > 0 : null);
        internal int RepairReads;
        public Task<bool> NeedsEquipmentRepairAsync(HuntWorld expected, CancellationToken token)
        {
            RepairReads++;
            if (SupplyTimeout) throw new HuntSnapshotTimeoutException("inventory.durability", Guid.Empty);
            return Task.FromResult(Supplies.NeedsRepair);
        }
        internal bool QuiverTimeout;
        internal int FullSupplyReads;
        public Task<HuntMaintenanceCheck> ReadMaintenanceCheckAsync(CancellationToken token) => SupplyTimeout
            ? throw new HuntSnapshotTimeoutException("inventory.maintenance_check", Guid.Empty)
            : Task.FromResult(new HuntMaintenanceCheck(Supplies.Session, Supplies.BagSlots, Supplies.FreeBagSlots,
                Supplies.NeedsRepair, Supplies.HasBrokenEquipment));
        public Task<QuiverArrowStock?> ReadRefillQuiverAsync(SkillGameSession expected, CancellationToken token) =>
            QuiverTimeout ? throw new HuntSnapshotTimeoutException("inventory.quiver_arrows", Guid.Empty)
                : Task.FromResult(Supplies.Session == expected ? Supplies.Arrows : null);
        public Task<HuntMaintenanceSupplies> ReadSuppliesAsync(CancellationToken token)
        {
            FullSupplyReads++;
            return SupplyTimeout || QuiverTimeout
                ? throw new HuntSnapshotTimeoutException("inventory.maintenance_supplies", Guid.Empty)
                : Task.FromResult(Supplies);
        }
        internal HearthstoneUseResult HearthResult;
        internal int HearthCalls;
        public Task<HearthstoneUseResult> TryUseHearthstoneAsync(HuntWorld expected, CancellationToken token)
        {
            HearthCalls++;
            return Task.FromResult(HearthResult);
        }
        public async Task<CombatAmmoState> ReadCombatAmmoAsync(CancellationToken token)
        {
            var weapon = await ReadRangedWeaponAsync(token);
            return new(weapon, weapon.IsGun ? null : (await ReadCarriedArrowsAsync(token)).HasArrows);
        }
        internal bool RejectAmmo;
        public Task<EquippedRangedWeapon> ReadRangedWeaponAsync(CancellationToken token) =>
            RejectAmmo ? throw new InvalidOperationException("当前动作无需读取远程武器。") :
            Task.FromResult(new EquippedRangedWeapon(Supplies.Session, 1, 2, GunEquipped ? 3u : 2u));
        public Task<CarriedArrowStock> ReadCarriedArrowsAsync(CancellationToken token) => Task.FromResult(new CarriedArrowStock(
            Supplies.Session, Supplies.Arrows, BackpackArrows));
        public Task<bool> TryOpenMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token)
        {
            Check(expected.Session == game.World.Session && !WindowOpen && game.World.Position.Point == (ExpectedStand ?? npc.Position),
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
