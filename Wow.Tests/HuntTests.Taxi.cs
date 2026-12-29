using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void MaintenanceTaxiDefaults()
    {
        var old = JsonSerializer.Deserialize<MaintenanceSettings>("{}")!.Normalize();
        Check(old.TaxiDistanceThreshold == 800, "旧整备配置仍能读取默认距离值。");
        var custom = JsonSerializer.Deserialize<MaintenanceSettings>("{\"TaxiDistanceThreshold\":1200}")!.Normalize();
        Check(custom.TaxiDistanceThreshold == 1200, "保存旧配置时保留历史距离字段。");
    }

    internal static async Task TaxiLearnsOriginAsync()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "camp-npcs.json");
            var logger = new InMemoryAppLogger();
            var directory = new Wow.Infrastructure.Paths.RadarTaxiDirectory(file, logger);
            var origin = TaxiStation.Catalog.Single(s => s.EntryId == 12616) with
                { EntryId = 8020, ChineseName = "", EnglishName = "", Slot = 0 };
            var npc = new CampNpc(Guid.NewGuid(), origin.EntryId, "夏恩", 1, origin.Master, CampNpcServices.Flight);
            Wow.Infrastructure.Paths.RadarNpcCollector.Save(file, [npc], logger, "manual");
            var fixture = new TaxiBoardingFixture();
            fixture.ObserveWindow = window => window.Detail == "你在这里"
                ? window with { Label = "莫沙彻营地，菲拉斯" } : window;
            await fixture.BoardAsync(directory: directory, source: origin);
            var learned = directory.Load(1, Scope.Player).Single(s => s.EntryId == 8020);
            Check(learned.Slot == 14 && learned.MatchesName("莫沙彻营地，菲拉斯") && !learned.MatchesName(""),
                "以实际悬停的本站标记识别槽位，不按预设槽位或空标签认站。");
            Check(fixture.TicketClicks == 1 && fixture.Submissions == 1, "识别本站只允许悬停，购票仅一次。");
        }
        finally { root.Delete(true); }
    }

    internal static void MojacheTaxi()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "camp-npcs.json");
            var master = new HuntRoutePoint(-4421.943m, 198.1458m, 25.0631m);
            var shop = new HuntRoutePoint(-4483.175m, 234.0564m, 48.3475m);
            var city = new HuntRoutePoint(1687.257m, -4464.714m, 20.06493m);
            var npc = new CampNpc(Guid.NewGuid(), 8020, "夏恩", 1, master, CampNpcServices.Flight);
            var logger = new InMemoryAppLogger();
            var blocked = shop with { Y = shop.Y + 8 };
            Wow.Infrastructure.Paths.RadarNpcCollector.Save(path, [npc,
                npc with { ObjectId = Guid.NewGuid(), EntryId = 123456, Position = blocked },
                npc with { ObjectId = Guid.NewGuid(), EntryId = 9548, Position = shop, Services = CampNpcServices.Vendor }],
                logger, "manual");
            var player = Guid.NewGuid();
            var directory = new Wow.Infrastructure.Paths.RadarTaxiDirectory(path, logger);
            Check(logger.Entries.Count(e => e.EventName == "taxi.directory.station_changed") == 2,
                "仅记录已入库的两名飞行师。");
            var navigation = new FakeHuntNavigation
            {
                Taxis = directory,
                MaintenanceLeg = (start, goal, _) => goal != blocked && PathRecordingBuffer.Distance(start.Point, goal) < 400
                    ? GroundRoute(start, goal) : null
            };
            PointTaxiRoute? Choose(HuntRoutePoint start, HuntRoutePoint end) => PointTaxiRoute.Choose(
                navigation, Position(start), end, RouteArrival.Auctioneer, 800, null, HuntMonsterObstacles.Empty, default, out _, player);
            Check(directory.Load(1, player).All(s => s.EntryId != 9548), "普通商人不能成为候选飞行师。");
            Check(Choose(shop, city) is { From.EntryId: 8020, To.EntryId: 3310 }, "更近的飞行师不可达时应选择夏恩去奥格瑞玛。");
            Check(Choose(city, shop)?.To is { Slot: 0, HintSlot: 8 }, "内置资料只提供候选，不授予角色解锁记录。");
            var source = Choose(shop, city)!.From;
            directory.Observe(source, player, [2, 8], 8, "莫沙彻营地，菲拉斯");
            Check(Choose(city, shop) is { From.EntryId: 3310, To.EntryId: 8020 }, "已核实航点后可以返程。");
            Check(!directory.Load(0, player).Any(s => s.EntryId == 8020), "不能跨地图规划。");
            directory.Observe(source, player, [2], 8, "无效提示");
            Check(Choose(city, shop)?.To.EntryId == 8020, "单次缺少按钮应保留本角色历史站点。");
            directory.Observe(source, player, [2, 8], 0, "");
            Check(Choose(city, shop)?.To.MatchesName("莫沙彻营地，菲拉斯") == true, "缺失提示不能清空已核实的名称。");
            var landing = master with { X = master.X + 2 };
            directory.Landed(source, landing, 3310, TimeSpan.FromSeconds(420));
            var shared = new Wow.Infrastructure.Paths.RadarTaxiDirectory(path, logger);
            Check(shared.Load(1, player).Single(s => s.EntryId == 8020).Landing == landing, "应使用实测落点。");
            Check(shared.FlightSeconds(3310, 8020) == 420 &&
                shared.FlightSeconds(8020, 3310) == TaxiStationSeeds.FlightSeconds(8020, 3310),
                "实测耗时按航线方向共享，不能颠倒使用。");
            var other = Guid.NewGuid();
            Check(shared.Load(1, other).Single(s => s.EntryId == 8020).Slot == 0, "不能共用角色解锁记录。");
            shared.Observe(TaxiStation.Catalog.Single(s => s.EntryId == 3310), other, [2, 8], 2, "奥格瑞玛，杜隆塔尔");
            Check(shared.Load(1, other).Single(s => s.EntryId == 8020).Slot == 8, "另一角色自己见过该槽位后应能使用共享站名。");
            var flight = new TaxiTravel.Flight("maintenance", 8020, Position(city), DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(7), null, Choose(city, shop)!.To, 3310);
            var restored = JsonSerializer.Deserialize<TaxiTravel.Flight>(JsonSerializer.Serialize(flight));
            Check(restored?.Destination is { EntryId: 8020, Slot: 8 } && restored.OriginEntry == 3310,
                "重启后应保留非内置目的地和航线方向。");
        }
        finally { root.Delete(true); }
    }

    internal static void ShadowpreyTaxiIsAvailableInBothDirections()
    {
        var repair = new HuntRoutePoint(-1675.718m, 3075.301m, 34.53747m);
        var auction = new HuntRoutePoint(1687.257m, -4464.714m, 20.06493m);
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (start, goal, _) => PathRecordingBuffer.Distance(start.Point, goal) < 400
                ? GroundRoute(start, goal) : null
        };

        var outbound = Choose(repair, auction);
        Check(outbound is { From.EntryId: 6726, To.EntryId: 3310 }, "葬影村修理后应从本地飞行点前往奥格瑞玛。");
        var returning = Choose(auction, repair);
        Check(returning is { From.EntryId: 3310, To.EntryId: 6726 }, "奥格瑞玛返程应采用葬影村落点。");
        Check(returning!.To.MatchesName("葬影村，凄凉之地") && returning.To.MatchesName("Shadowprey Village, Desolace"),
            "返程应能核对中英文航点提示。");

        using var cancel = new CancellationTokenSource();
        var trace = new InMemoryAppLogger();
        navigation.MaintenanceLeg = (_, _, _) =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        };
        try
        {
            PointTaxiRoute.Choose(navigation, Position(repair), auction, RouteArrival.Auctioneer, 800, null,
                HuntMonsterObstacles.Empty, cancel.Token, out _, trace: trace.Info);
            throw new InvalidOperationException("规划取消必须传播。");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        var candidates = trace.Entries.Single(e => e.EventName == "candidates").Fields;
        var leg = trace.Entries.Single(e => e.EventName == "leg").Fields;
        Check(candidates["pairOrder"] is string order && order == "6726>3310" &&
            leg["station"] is 6726u && leg["stage"] is "departure" && leg["cancelled"] is true &&
            leg["result"] is "interrupted" && leg.ContainsKey("legMs"), "取消时应留下未完成的接驳段和剩余候选顺序。");

        PointTaxiRoute? Choose(HuntRoutePoint start, HuntRoutePoint end) => PointTaxiRoute.Choose(
            navigation, Position(start), end, RouteArrival.Auctioneer, 800, null, HuntMonsterObstacles.Empty, default, out _);
    }

    internal static async Task AuctionFlightRetriesAsync(bool restart = false)
    {
        var start = new HuntRoutePoint(-1676.816m, 3074.955m, 34.53744m);
        var auction = new HuntRoutePoint(1687.257m, -4464.714m, 20.06493m);
        var source = TaxiStation.Catalog.Single(station => station.EntryId == 6726);
        var city = TaxiStation.Catalog.Single(station => station.EntryId == 3310);
        var game = MaintenanceGame();
        var clock = new Clock();
        game.World = game.World with { Position = Position(start), OnTaxi = false };
        game.WorldRead = _ => Task.FromResult(game.World with { Position = game.World.Position with { CapturedAt = clock.GetUtcNow() } });
        var service = new MaintenanceFake(game) { Supplies = Supplies(0, 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(8, 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        service.OnAuction = (_, _, _) => new AuctionListingResult(1, 1, 1) { WindowClosed = true };
        var taxi = new TaxiFake(game, available: false);
        var logger = new InMemoryAppLogger();
        var approaches = 0;
        var localAttempts = 0;
        var planner = new FakeHuntNavigation
        {
            TransferProbe = (goal, taxiLeg) =>
            {
                if (goal == source.Master || goal == auction)
                    Check(taxiLeg, "选站、起飞前步行和落地后重规划必须沿用同一种接驳寻路。");
            },
            MaintenanceLeg = (from, goal, _) =>
            {
                Check(from.Point != start || goal != auction, "跨区去奥格瑞玛不能试算直达拍卖行的步行路线。");
                if (goal == auction && game.World.Position.Point == city.Landing && ++localAttempts <= 6) return null;
                return PathRecordingBuffer.Distance(from.Point, goal) < 400 ? GroundRoute(from, goal) : null;
            }
        };
        game.FollowMovement = (walk, _, _) =>
        {
            var goal = walk.Route.Points[^1];
            if (goal == source.Master && ++approaches <= 4)
            {
                clock.Advance(31_000);
                return Task.FromResult(HuntMove.Blocked);
            }
            Check(goal == source.Master || goal == auction && game.World.Position.Point == city.Landing,
                "未乘机前只能接近飞行师，落地后才能步行到拍卖行。");
            game.World = game.World with { Position = Position(goal) };
            return Task.FromResult(HuntMove.Arrived);
        };
        var config = Settings with
        {
            Maintenance = new()
            {
                CleanupNpc = Merchant(12045, 0) with { Position = start },
                BagFilter = new() { Auction = ["皮革"] },
                AuctionNpc = Merchant(8673, 0) with { CanAuction = true, SellsGoods = false, Position = auction }
            }
        };
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            HuntController Launch() => new(config, game, logger, [], [], clock, planner, service, taxi: taxi,
                workflows: restart ? new WorkerWorkflowStore(folder.FullName) : null);
            var bot = Launch();
            await TickUntilAsync(bot, clock, () => taxi.Attempts == 1);
            await bot.TickAsync(default);
            Check(taxi.Attempts == 1 && taxi.Tickets.Count == 0, "未提交机票时应让出本轮，不能立即重复发键。");
            if (restart) bot = Launch();
            taxi.Available = true;
            await TickUntilAsync(bot, clock, () => taxi.Tickets.Count == 1);
            if (restart)
            {
                bot = Launch();
                clock.Advance(2000);
            }
            await bot.TickAsync(default);
            if (restart)
            {
                bot = Launch();
                clock.Advance(1000);
                await bot.TickAsync(default);
                Check(taxi.Tickets.Count == 1 && service.Work.Count == 1, "飞行中恢复不能重买或重做整备");
            }
            game.World = game.World with { OnTaxi = false, Position = Position(city.Landing) };
            await TickUntilAsync(bot, clock, () => service.Events.Contains("auction:8673"));
            Check(approaches == 5 && localAttempts > 6 && service.Work.Count == 1 &&
                taxi.Tickets.Single() == (source.EntryId, city.EntryId) &&
                !logger.Entries.Any(e => e.EventName is "hunt.maintenance.taxi_ground_fallback" or "hunt.maintenance.auction_route_deferred"),
                "多次阻塞仍应从葬影村起飞一次、落地后重试进城接驳、按原计划继续拍卖。");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task OrgrimmarFlightCannotFallBackAsync()
    {
        var from = TaxiStation.Catalog.Single(station => station.EntryId == 12616);
        var goal = new HuntRoutePoint(1622.9m, -4369.06m, 11.81m);
        var game = new Fake { World = FrameWorld() with { Position = Position(from.Master), OnTaxi = false } };
        var taxi = new TaxiFake(game, available: false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        taxi.OnAttempt = () => { if (taxi.Attempts == 2) stop.Cancel(); };
        try
        {
            await DmaPointTaxi.BeforeGroundWalkAsync("coordinate_navigation", game, taxi, new FakeHuntNavigation(),
                game.World, goal, RouteArrival.Coordinate(false), 10000, GroundRoute(game.World.Position, goal), NoOpAppLogger.Instance, stop.Token);
        }
        catch (OperationCanceledException) when (taxi.Attempts == 2 && game.Moves.Count == 0)
        {
            return;
        }
        throw new InvalidOperationException("前往奥格瑞玛银行必须乘机，即使低于阈值且有地面路线也不能回退步行。");
    }

    internal static async Task MaintenanceTaxiRoundTripAsync(bool available, bool recoverAfterLanding = false)
    {
        var origin = TaxiStation.Catalog.Single(point => point.EntryId == 10378);
        var target = TaxiStation.Catalog.Single(point => point.EntryId == 3615);
        var home = origin.Master with { X = origin.Master.X + 60 };
        var shop = target.Master with { X = target.Master.X + 100 };
        var merchant = Merchant(3488, shop.X) with { Position = shop };
        var clock = new Clock();
        var game = MaintenanceGame();
        game.World = game.World with { Position = Position(home), OnTaxi = false };
        game.WorldRead = _ => Task.FromResult(game.World with { Position = game.World.Position with { CapturedAt = clock.GetUtcNow() } });
        var service = new MaintenanceFake(game) { Supplies = Supplies(0, 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(10, 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var taxi = new TaxiFake(game, available);
        var planner = new FakeHuntNavigation
        {
            Near = (start, goal, _) => new(start.MapId, start.Point, [goal], PathRecordingBuffer.Distance(start.Point, goal))
        };
        var lowVitals = CareFrame(inCombat: false);
        var healthy = lowVitals with { Player = lowVitals.Player with { Health = new(100, 100), Mana = new(100, 100) } };
        game.Care = healthy;
        var planningLog = new InMemoryAppLogger();
        var bot = new HuntController(Settings with
        {
            Maintenance = new() { CleanupNpc = merchant },
            Care = new() { Rest = new() { Enabled = recoverAfterLanding } }
        }, game,
            planningLog, [], [], clock, planner, service, taxi: taxi);

        await TickUntilAsync(bot, clock, () => taxi.Attempts == 1);
        var id = planningLog.Entries.First(e => e.EventName == "hunt.maintenance.taxi_planned").Fields["planId"];
        var planning = planningLog.Entries.Where(e => Equals(e.Fields.GetValueOrDefault("planId"), id)).ToArray();
        Check(planning.Any(e => e.EventName == "hunt.maintenance.taxi_candidates" && e.Fields["budgetMs"] is int total && total >= 120000) &&
            planning.Any(e => e.EventName == "hunt.maintenance.taxi_leg" && e.Fields["stage"] is "departure" &&
                e.Fields.GetValueOrDefault("legBudgetMs") is 60000) &&
            !planning.Any(e => e.EventName == "hunt.maintenance.taxi_leg" && e.Fields["stage"] is "landing"),
            "购票前只规划到起飞站的路。");
        if (!available)
        {
            await TickUntilAsync(bot, clock, () => taxi.Attempts >= 2);
            Check(game.World.Position.Point == origin.Master && service.Events.Count == 0 && taxi.Tickets.Count == 0 &&
                planningLog.Entries.Count(e => e.EventName == "hunt.maintenance.taxi_planned") == 1,
                "整备航点不可用时留在原站重试。");
            return;
        }
        Check(taxi.Tickets.Single() == (origin.EntryId, target.EntryId), "应走到起飞管理员并飞往靠近商人的航点。");
        game.World = game.World with { OnTaxi = null };
        await bot.TickAsync(default);
        Check(taxi.Tickets.Count == 1 && service.Events.Count == 0, "购票后的短读不能重复提交或开始整备。");
        game.World = game.World with { OnTaxi = true };
        await bot.TickAsync(default);
        SetDown(target);
        await TickUntilAsync(bot, clock, () => taxi.Tickets.Count == 2);
        Check(service.Work.Count == 1 && taxi.Tickets[^1] == (target.EntryId, origin.EntryId), "到达商人整备后应按反方向飞回。");
        if (recoverAfterLanding) game.Care = lowVitals;
        await bot.TickAsync(default);
        Check(!bot.IsRecovering, "还在飞行时等待落地，不开始恢复。");
        SetDown(origin);
        if (recoverAfterLanding)
        {
            await TickUntilAsync(bot, clock, () => bot.IsRecovering || game.World.Position.Point == home);
            Check(bot.IsRecovering && game.World.Position.Point == origin.Landing,
                "确认落地后，血蓝不足先在落脚处原地恢复。");
            game.Care = healthy;
        }
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == home && service.Work.Count == 1);
        Check(taxi.Tickets.Count == 2, "确认每一程最多提交一次。");
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]), "商人服务只执行一次。");
        if (recoverAfterLanding) Check(!bot.IsRecovering, "恢复后继续走回原挂机点。");

        void SetDown(TaxiStation station) => game.World = game.World with { OnTaxi = false, Position = Position(station.Landing) };
    }

    internal static void TaxiOfferRequiresAnActualFare()
    {
        Check(TaxiWindow.TryReadFare("4|A:coin-silver:14:14:2:0|a 77|A:coin-copper:14:14:2:0|a", out var fare) && fare == 477,
            "银铜组合应使用实读票价。");
        Check(!TaxiWindow.TryReadFare("你在这里", out _) && !TaxiWindow.TryReadFare("到不了 77|A:coin-copper:14:14:2:0|a", out _) &&
            !TaxiWindow.TryReadFare("77|A:coin-copper:14:14:2:0|a 77|A:coin-copper:14:14:2:0|a", out _),
            "当前点、不可达说明和重复币种均不得当成票价。");
    }

    internal static async Task TaxiWaitsForPanelAsync(bool mapAlreadyVisible)
    {
        var fixture = new TaxiBoardingFixture();
        fixture.ObserveWindow = window =>
            fixture.ServiceClick.Elapsed < TimeSpan.FromMilliseconds(2200) && window.MapOpen
                ? window with { MapOpen = mapAlreadyVisible, Buttons = [] }
                : window;

        await fixture.BoardAsync();

        Check(fixture.ServiceClicks == 1 && fixture.TicketClicks == 1 && fixture.Submissions == 1,
            "点击空运服务后，应等航线图和航点都就绪再选点，并只提交一次购票。" + fixture.Failures);
    }

    internal static async Task TaxiPressesBeforeReadingInteractionWindowsAsync(bool blocked)
    {
        var fixture = new TaxiBoardingFixture();
        var readsBeforeKey = 0;
        var readsAfterKey = 0;
        fixture.BeforeInteractionRead = () =>
        {
            if (fixture.InteractKeys == 0) readsBeforeKey++;
        };
        fixture.ObserveWindow = window =>
        {
            if (fixture.InteractKeys == 0)
            {
                readsBeforeKey++;
                throw new IOException("航线窗口在交互前持续短读。");
            }
            if (++readsAfterKey <= 2) throw new IOException("等待交互后的窗口刷新。");
            return window with { Blocked = blocked };
        };

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try { await fixture.BoardAsync(limit.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { }

        Check(readsBeforeKey == 0 && fixture.FlightKeyPresses.Select(press => press.Key).SequenceEqual(["F"]) && readsAfterKey > 2,
            "朝向飞行师后应先发一次 F，再核对角色和窗口。" + fixture.Failures);
        if (blocked)
            Check(fixture.ServiceClicks == 0 && fixture.Submissions == 0,
                "按 F 后确认存在阻挡窗口，应停止点击和购票。");
        else
            Check(fixture.ServiceClicks == 1 && fixture.Submissions == 1,
                "按 F 后窗口恢复发布，应继续完成选点。" + fixture.Failures);
    }

    internal static async Task TaxiOpeningSnapshotWaitCanBeCancelledAsync()
    {
        using var stop = new CancellationTokenSource();
        var fixture = new TaxiBoardingFixture();
        var reads = 0;
        fixture.ObserveWindow = _ =>
        {
            if (++reads == 3) stop.Cancel();
            throw new IOException("交互前窗口始终无法读取。");
        };
        var cancelled = false;
        try { await fixture.BoardAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { cancelled = true; }

        Check(cancelled && reads == 3 && fixture.InteractKeys == 1 && fixture.ServiceClicks == 0 &&
            fixture.Failures.Length == 0, "按 F 后等待窗口时，停止必须中断等待，且不能补发 F 或误记为开窗失败。");
    }

    internal static async Task TaxiRecoversPersistentUiReadAsync(string scenario)
    {
        using var stop = new CancellationTokenSource();
        var reads = 0;
        var serviceInputStarted = false;
        var fixture = new TaxiBoardingFixture
        {
            ReloadPopup = scenario == "popup",
            ReloadChatOpen = scenario == "chat_open",
            KeepOldReloadUi = scenario == "old_ui",
            SimulateLoading = scenario == "recovers",
            ChangeSessionOnReload = scenario == "new_role",
            PendingRepair = scenario == "pending_trade",
            FailReloadText = scenario == "typing_failed"
        };
        if (scenario == "stop_after_command") fixture.ReloadObservation = () =>
        {
            if (fixture.ReloadCommands != 0) stop.Cancel();
        };
        if (scenario == "stop_after_space") fixture.KeyPressed = key =>
        {
            if (key == "Space") stop.Cancel();
        };
        if (scenario == "service_timeout") fixture.BeforeInteractionRead = () => serviceInputStarted = true;
        fixture.ObserveWindow = window =>
        {
            if (scenario == "closed") return window with { GossipOpen = false, Service = null };
            if (scenario == "submitted" && fixture.Submissions == 0) return window;
            if (scenario == "service_timeout" && (!serviceInputStarted || fixture.ReloadCommands != 0)) return window;
            if (scenario == "transient" && ++reads > 2 ||
                scenario is "recovers" or "old_ui" or "stop_after_space" && fixture.ReloadCommands != 0)
                return window;
            if (scenario == "stopped" && ++reads == 3) stop.Cancel();
            throw new TaxiWindowReadException(new(scenario == "other_read" ? "gossip" : "taxi_frame"),
                new WowDmaShortReadException("航线图可见标志持续短读。", 0x1AF35577444, 1, 0, 0));
        };

        try
        {
            await fixture.BoardAsync(stop.Token, repeat: scenario == "persistent");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        if (scenario is "recovers" or "service_timeout")
        {
            Check(fixture.ReloadCommands == 1 && fixture.TicketClicks == 1 && fixture.Submissions == 1 &&
                fixture.InteractKeys == 2,
                "同一飞行窗口持续短读后应重载一次，正式窗口恢复后继续购票一次。" + fixture.Failures);
            var presses = fixture.FlightKeyPresses;
            Check(presses.Select(press => press.Key).SequenceEqual(["F", "Space", "F"]) &&
                presses[1].ConfirmedFacings == 2 &&
                Stopwatch.GetElapsedTime(presses[1].Timestamp, presses[2].Timestamp) >= TimeSpan.FromMilliseconds(990),
                "重载后须先确认朝向飞行师，再按一次空格，至少等待 1000 毫秒后按 F。");
        }
        else if (scenario == "stop_after_space")
        {
            Check(stop.IsCancellationRequested && fixture.ReloadCommands == 1 && fixture.Submissions == 0 &&
                fixture.FlightKeyPresses.Select(press => press.Key).SequenceEqual(["F", "Space"]),
                "空格发出后手动停止，必须取消后续 F 和购票。");
        }
        else if (scenario is "persistent" or "old_ui" or "new_role" or "stop_after_command")
        {
            Check(fixture.ReloadCommands == 1 && fixture.Submissions == 0 &&
                (scenario == "persistent" || fixture.InteractKeys == 1),
                "重载后须核实新界面与航线快照，同一读取故障跨登机调用也只能重载一次。" + fixture.Failures);
        }
        else
        {
            Check(fixture.ReloadCommands == 0 && fixture.Submissions == (scenario is "transient" or "submitted" ? 1 : 0),
                "偶发短读、可读的关闭窗口、阻挡弹窗、已提交机票和手动停止均不触发界面重载。" + fixture.Failures);
            if (scenario == "pending_trade")
                Check(fixture.Logs.Any(entry => entry.EventName == "game.ui_reload.skipped" &&
                    Equals(entry.Fields.GetValueOrDefault("reason"), "trade_pending")), "已提交且未确认的修理必须拦住重载。");
            if (scenario == "typing_failed")
                Check(fixture.ReloadChatCloseKeys == 1 && fixture.ReloadEnterKeys == 1,
                    "命令输入失败后关闭已核实的聊天框，不发送提交键。");
        }
    }

    internal static async Task TaxiRetriesAfterUiReloadAsync(string scenario)
    {
        var fixture = new TaxiBoardingFixture();
        if (scenario == "left_station")
            fixture.ObserveInteraction = actor => fixture.ReloadCommands == 1 && fixture.InteractKeys == 2
                ? actor with { Position = actor.Position with { X = actor.Position.X + 4 } }
                : actor;
        fixture.ObserveWindow = window =>
        {
            if (fixture.ReloadCommands == 0)
                throw new TaxiWindowReadException(new("taxi_frame"),
                    new WowDmaShortReadException("航线图可见标志持续短读。", 0x1AF35577444, 1, 0, 0));
            return fixture.InteractKeys < 3 || scenario == "exhausted"
                ? window with { GossipOpen = false, Service = null }
                : window;
        };

        await fixture.BoardAsync();

        if (scenario == "left_station")
        {
            Check(fixture.InteractKeys == 2 && fixture.ServiceClicks == 0 && fixture.Submissions == 0 &&
                fixture.Failures.Contains("station_out_of_range", StringComparison.Ordinal),
                "重载后开窗超时，离站时禁止再次交互。" + fixture.Failures);
            return;
        }
        var exhausted = scenario == "exhausted";
        var expectedTickets = exhausted ? 0 : 1;
        var retries = fixture.Logs.Where(entry => entry.EventName == "hunt.maintenance.taxi_boarding_retry")
            .Select(entry => (int)entry.Fields["boardingAttempt"]!);
        Check(fixture.ReloadCommands == 1 && fixture.InteractKeys == (exhausted ? 4 : 3) &&
            fixture.ServiceClicks == expectedTickets && fixture.TicketClicks == expectedTickets &&
            fixture.Submissions == expectedTickets && retries.SequenceEqual(exhausted ? [2, 3, 5, 6] : [2, 3, 5]),
            "重载后首次开窗超时应在原行程内补试，最多补试两次，机票最多提交一次。" + fixture.Failures);
    }

    internal static async Task TaxiWindowWaitEndsWhenSessionChangesAsync()
    {
        var from = TaxiStation.Catalog.Single(station => station.EntryId == 12616);
        var reader = new FakeReader();
        var windowReads = 0;
        reader.TaxiInteractionRead = () => new(reader.Scope, true, false, from.Master);
        reader.TaxiWindowRead = () =>
        {
            if (++windowReads == 2) reader.Scope = reader.Scope with { Player = Guid.NewGuid() };
            throw new IOException("窗口短读。");
        };
        using var snapshots = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var dispatched = false;

        var result = await snapshots.TryTaxiInputAsync(Scope, from, _ => true, _ =>
        {
            dispatched = true;
            return Task.CompletedTask;
        }, limit.Token);

        Check(windowReads == 2 && !result && !dispatched, "窗口恢复前发生角色切换时，应取消旧会话的交互。");
    }

    internal static async Task TaxiOpeningRequiresNewCompleteWindowAsync()
    {
        var from = TaxiStation.Catalog.Single(station => station.EntryId == 12616);
        var reader = new FakeReader();
        var closed = new TaxiWindow(reader.Scope, new CursorSnapshot(Point.Empty, new(0, 0, 1280, 720)),
            false, false, null, false, [], "", "");
        var windowReads = 0;
        reader.TaxiInteractionRead = () => new(reader.Scope, true, false, from.Master);
        reader.TaxiWindowObservation = () => ++windowReads switch
        {
            1 => new(closed, true),
            2 => throw new IOException("交互前窗口短读。"),
            3 => new(closed, false),
            _ => new(closed with { Blocked = true }, true)
        };
        using var snapshots = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await snapshots.ReadTaxiWindowAsync(limit.Token);
        var checkedWindows = 0;
        var dispatched = false;

        var result = await snapshots.TryTaxiInputAsync(Scope, from, _ =>
        {
            checkedWindows++;
            return true;
        }, _ =>
        {
            dispatched = true;
            return Task.CompletedTask;
        }, limit.Token);

        Check(windowReads == 4 && checkedWindows == 0 && !result && !dispatched,
            "前一份关闭快照和未发布的部分采集均不能授权交互，应等新的完整快照确认阻挡。");
    }

    internal static async Task TaxiWaitsForDestinationTooltipAsync()
    {
        var fixture = new TaxiBoardingFixture();
        var offerDelay = new Stopwatch();
        fixture.ObserveWindow = window =>
        {
            if (!fixture.Destination.Bounds.Contains(window.Cursor.Position)) return window;
            if (!offerDelay.IsRunning) offerDelay.Start();
            if (offerDelay.Elapsed < TimeSpan.FromMilliseconds(240)) throw new IOException("航点提示正在切换。");
            return window;
        };

        await fixture.BoardAsync();

        Check(fixture.TicketClicks == 1 && fixture.Submissions == 1,
            "航点提示切换期间应继续等待同一个航点的报价，确认后只购票一次。" + fixture.Failures);
    }

    internal static async Task TaxiWaitsBeforeMovingOnMapAsync()
    {
        var mapOpened = new Stopwatch();
        TimeSpan? firstMove = null;
        var fixture = new TaxiBoardingFixture
        {
            MoveOnMap = (_, target) =>
            {
                firstMove ??= mapOpened.Elapsed;
                return target;
            }
        };
        fixture.ObserveWindow = window =>
        {
            if (window.MapOpen) mapOpened.Start();
            return window;
        };

        await fixture.BoardAsync();

        var search = fixture.Logs.First(entry => entry.EventName == "hunt.maintenance.taxi_button_search");
        Check(search.Fields.GetValueOrDefault("settleDelayMs") is int delay && delay is >= 300 and <= 500 &&
            firstMove is { } move && move.TotalMilliseconds >= delay - 15 && fixture.TicketClicks == 1,
            "面板打开后，应先完成选定的 300–500 毫秒等待，再移动光标。");
    }

    internal static async Task TaxiFindsDestinationPublishedAfterSearchStartsAsync()
    {
        var fixture = new TaxiBoardingFixture();
        var readsDuringSearch = 0;
        fixture.ObserveWindow = window =>
        {
            if (!window.MapOpen) return window;
            var searching = fixture.Logs.Any(entry => entry.EventName == "hunt.maintenance.taxi_button_search" &&
                Equals(entry.Fields["phase"], "destination"));
            return searching && ++readsDuringSearch >= 3
                ? window
                : window with { Buttons = window.Buttons.Where(button => button != fixture.Destination).ToArray() };
        };

        await fixture.BoardAsync();

        Check(readsDuringSearch >= 3 && fixture.TicketClicks == 1 && fixture.Submissions == 1,
            "开始查找后才发布的目的地航点也应纳入候选，并只购票一次。" + fixture.Failures);
    }

    internal static async Task TaxiLogsButtonSearchAsync(string scenario)
    {
        var fixture = new TaxiBoardingFixture
        {
            ButtonScan = scenario == "missing_origin"
                ? new(new(15, 45, 553, 570), new(0, 0, 1280, 720), 14, 0, 1, 0, 0, null, [new(14, "hidden")])
                : null
        };
        fixture.ObserveWindow = window => !window.MapOpen ? window : scenario switch
        {
            "missing_origin" => window with { Buttons = [fixture.Destination] },
            "wrong_origin_detail" when window.Label == "碎木岗哨，灰谷" => window with { Detail = "你就在这里" },
            "invalid_destination_fare" when window.Label == "十字路口，贫瘠之地" => window with { Detail = "无法直达" },
            _ => window
        };
        var directory = Directory.CreateTempSubdirectory("wow-taxi-button-log-");
        try
        {
            using var file = new FileAppLogger(directory.FullName);
            await fixture.BoardAsync(additionalLogger: file);
            var hasValidFare = scenario != "invalid_destination_fare";
            var expectedPurchases = hasValidFare ? 1 : 0;
            Check(fixture.TicketClicks == expectedPurchases && fixture.Submissions == expectedPurchases,
                "出发航点缺失或提示变化时仍可购买有效目的地，目的地无有效票价时不提交。" + fixture.Failures);

            var entries = File.ReadLines(Path.Combine(directory.FullName, "latest.log")).Select(FileLogCodec.Parse).ToArray();
            var search = entries.Single(entry => entry.EventName == "hunt.maintenance.taxi_button_search");
            Check(Text(search, "phase") == "destination" && Number(search, "expectedSlot") == 3 &&
                Text(search, "taxiButtonSlots") == (scenario == "missing_origin" ? "3" : "14,3") && Boolean(search, "expectedSlotVisible"),
                "实际 R1 日志只应记录目的地查找，并保留候选槽位。");
            var hover = entries.Single(entry => entry.EventName == "hunt.maintenance.taxi_button_hover" &&
                Text(entry, "phase") == "destination" && Number(entry, "slot") == 3);
            Check(Text(hover, "label") == "十字路口，贫瘠之地" && Boolean(hover, "cursorInside") &&
                Number(hover, "cursorX") > 0 && Number(hover, "cursorY") > 0 &&
                (hasValidFare ? Text(hover, "outcome") == "matched" :
                    Text(hover, "reason") == "fare_invalid" && Text(hover, "detail") == "无法直达" && Number(hover, "elapsedMs") >= 600),
                "实际 R1 日志应保留目的地坐标、完整悬停文案和匹配结果。");
            Check(entries.Any(entry => entry.EventName == "skill.snapshot.taxi_map" && Text(entry, "outcome") == "published" &&
                Text(entry, "taxiButtonSlots") == Text(search!, "taxiButtonSlots") &&
                (scenario != "missing_origin" || Text(entry, "rejectedSlots") == "14:hidden")),
                "Provider 应在带版本号的日志中记录实际发布的可见槽位和出发槽位的过滤原因。");
        }
        finally { directory.Delete(recursive: true); }

        static JsonElement Field(FileLogEntry entry, string name) => (JsonElement)entry.Fields[name]!;
        static string? Text(FileLogEntry entry, string name) =>
            entry.Fields.TryGetValue(name, out var value) && value is JsonElement element ? element.GetString() : null;
        static int Number(FileLogEntry entry, string name) => Field(entry, name).GetInt32();
        static bool Boolean(FileLogEntry entry, string name) => Field(entry, name).GetBoolean();
    }

    internal static async Task TaxiButtonRecoveryAsync(string scenario)
    {
        var fixture = new TaxiBoardingFixture { OpensServiceMap = n => scenario != "empty" || n == 3 };
        fixture.ObserveWindow = window =>
        {
            if (scenario == "late" && fixture.InteractKeys < 3)
                return window with { GossipOpen = false, Service = null };
            if (!window.MapOpen || fixture.ReloadCommands != 0) return window;
            if (scenario == "empty")
                return fixture.ServiceClick.ElapsedMilliseconds < 6000 ? window with { Buttons = [] } : window;
            if (scenario == "closed")
            {
                if (fixture.ServiceClicks != 1 || fixture.ServiceClick.ElapsedMilliseconds < 250) return window;
                fixture.ServiceClick.Reset();
                return window with { MapOpen = false, Buttons = [] };
            }
            if (scenario == "late" && fixture.ServiceClick.ElapsedMilliseconds > 5600) return window;
            throw new TaxiWindowReadException(new("taxi_buttons", "visible"),
                new WowDmaShortReadException("航点可见标志短读", 0x12345, 1, 0, 0));
        };
        await fixture.BoardAsync();
        Check(fixture.Submissions == 1 && fixture.TicketClicks == 1 &&
            fixture.ReloadCommands == (scenario == "persistent" ? 1 : 0) &&
            fixture.InteractKeys == (scenario is "late" or "empty" ? 3 : scenario == "closed" ? 2 : 1),
            "只在窗口确实关闭时重新交互，恢复后只能提交一次。" + fixture.Failures);
    }

    internal static async Task TaxiRetriesBoardingAsync(string scenario)
    {
        var fixture = new TaxiBoardingFixture
        {
            OpensServiceMap = attempt => scenario == "late_map" || scenario == "recovers" && attempt == 3
        };
        if (scenario == "late_map")
            fixture.ObserveWindow = window => window.MapOpen && fixture.ServiceClick.ElapsedMilliseconds < 5750
                ? window with { MapOpen = false, Buttons = [] } : window;

        var directory = Directory.CreateTempSubdirectory("wow-taxi-boarding-retry-");
        try
        {
            using var file = new FileAppLogger(directory.FullName);
            await fixture.BoardAsync(additionalLogger: file);
            var expectedClicks = scenario == "late_map" ? 1 : 3;
            var expectedPurchases = scenario == "exhausted" ? 0 : 1;
            Check(fixture.InteractKeys == expectedClicks && fixture.ServiceClicks == expectedClicks &&
                fixture.TicketClicks == expectedPurchases && fixture.Submissions == expectedPurchases,
                "开图超时最多重新交互两次，迟到的面板直接继续，购票最多提交一次。");

            var entries = File.ReadLines(Path.Combine(directory.FullName, "latest.log")).Select(FileLogCodec.Parse).ToArray();
            var retries = entries.Where(entry => entry.EventName == "hunt.maintenance.taxi_boarding_retry").ToArray();
            var expectedAttempts = scenario == "late_map" ? new[] { 2 } : new[] { 2, 3 };
            Check(retries.Select(entry => Field(entry, "boardingAttempt").GetInt32()).SequenceEqual(expectedAttempts) &&
                retries.All(entry => Field(entry, "reason").GetString() == "window_timeout" &&
                    Field(entry, "waitFor").GetString() == "map_open" && Field(entry, "retryDelayMs").GetInt32() is >= 2000 and <= 2300),
                "落盘日志应保留补试轮次、触发阶段和延迟。");
        }
        finally { directory.Delete(recursive: true); }

        static JsonElement Field(FileLogEntry entry, string name) => (JsonElement)entry.Fields[name]!;
    }

    internal static async Task TaxiLogsEmptyMapAndRetainedSnapshotAsync()
    {
        var map = new Rectangle(15, 45, 553, 570);
        var outside = new TaxiButton(6, new(570, 350, 15, 15));
        var fixture = new TaxiBoardingFixture
        {
            ButtonScan = new(map, new(0, 0, 1280, 720), 6, 1, 2, 2, 1, outside,
                [new(1, "hidden"), new(2, "hidden"), new(3, "missing_frame"),
                    new(4, "empty_bounds"), new(5, "empty_bounds"), new(6, "outside_map")])
        };
        var mapReads = 0;
        fixture.ObserveWindow = window =>
        {
            if (!window.MapOpen) return window;
            if (++mapReads == 1) return window with { Buttons = [] };
            throw new IOException("航线图持续短读。");
        };

        await fixture.BoardAsync();

        Check(fixture.ServiceClicks == 1 && fixture.MapMoves == 0 && fixture.TicketClicks == 0 && fixture.Submissions == 0,
            "可见面板没有可用航点时，应在移动光标之前退出。");
        var entries = fixture.Logs;
        var published = entries.FirstOrDefault(entry => entry.EventName == "skill.snapshot.taxi_map" &&
            Equals(entry.Fields["outcome"], "published"));
        Check(published is not null && Equals(published.Fields["mapOpen"], true) &&
            Equals(published.Fields["taxiButtonCount"], 0) && Equals(published.Fields["declaredButtonCount"], 6) &&
            Equals(published.Fields["missingButtonFrames"], 1) && Equals(published.Fields["hiddenButtonFrames"], 2) &&
            Equals(published.Fields["emptyButtonBounds"], 2) && Equals(published.Fields["outsideMapButtons"], 1) &&
            Equals(published.Fields["firstOutsideSlot"], outside.Slot) &&
            Equals(published.Fields["firstOutsideBounds"], outside.Bounds.ToString()),
            "应记录空航点列表是如何筛选出来的。");
        var retained = entries.Where(entry => entry.EventName == "skill.snapshot.taxi_map" &&
            Equals(entry.Fields["outcome"], "retained")).ToArray();
        Check(retained.Length >= 1 && retained.Length < mapReads - 1 &&
            retained.All(entry => Equals(entry.Fields["snapshotVersion"], published!.Fields["snapshotVersion"])),
            "持续短读时应限频记录沿用同一份空航点快照。");
        var timeout = entries.First(entry => entry.EventName == "hunt.maintenance.taxi_unavailable");
        Check(Equals(timeout.Fields["reason"], "window_timeout") && Equals(timeout.Fields["phase"], "flight_map") &&
            timeout.Fields["waitElapsedMs"] is long elapsed && elapsed >= 4900,
            "航线图等待超时应记录实际等待时间。");
        Check(Equals(timeout.Fields.GetValueOrDefault("waitFor"), "buttons"), "面板已发布时应记录等待的是航点。");
    }

    internal static async Task TaxiLogsServiceClickAndMapTransitionAsync(bool failedDown)
    {
        var fixture = new TaxiBoardingFixture(failLeftDown: failedDown, failLeftUp: !failedDown)
            { OpensServiceMap = _ => false };
        var postClickReads = 0;
        fixture.ObserveWindow = window =>
        {
            if (fixture.ServiceClicks == 0 || window.GossipOpen) return window;
            if (!failedDown && ++postClickReads == 1)
                throw new TaxiWindowReadException(new("blocking_panels", "visible", new(15, 45, 553, 570)),
                    new WowDmaShortReadException("模拟开图后窗口采集短读。", 0x12000, 1, 0, null, "VisibleFrame"));
            return window;
        };
        var directory = Directory.CreateTempSubdirectory("wow-taxi-open-log-");
        try
        {
            using var file = new FileAppLogger(directory.FullName);
            await fixture.BoardAsync(additionalLogger: file);
            Check(fixture.ServiceClicks == 3 && fixture.TicketClicks == 0 && fixture.Submissions == 0,
                "开图未确认时补试两轮，始终不提交购票。");

            var entries = File.ReadLines(Path.Combine(directory.FullName, "latest.log")).Select(FileLogCodec.Parse).ToArray();
            var clickIndex = Array.FindIndex(entries, entry => entry.EventName == "hunt.maintenance.taxi_service_click");
            Check(clickIndex >= 0, "R1 日志应记录空运点击的设备结果。");
            var click = entries[clickIndex];
            Check(Field(click, "attempt").GetInt32() == 1 && Field(click, "serviceId").GetInt32() == 1 &&
                Field(click, "cursorX").GetInt32() == 164 && Field(click, "cursorY").GetInt32() == 220 &&
                Field(click, "downSucceeded").GetBoolean() == !failedDown && Field(click, "upSucceeded").GetBoolean() == failedDown &&
                Field(click, failedDown ? "downError" : "upError").GetString()?.Contains("lost mouse-") == true,
                "应分别记录按下、释放的回执及临点击时确认的坐标。");

            var afterClick = entries.Skip(clickIndex + 1).ToArray();
            var closed = afterClick.Where(entry => entry.EventName == "skill.snapshot.taxi_window_state" &&
                !Field(entry, "mapOpen").GetBoolean() && !Field(entry, "gossipOpen").GetBoolean()).ToArray();
            Check(closed.Length == 3 && Field(closed[0], "snapshotVersion").GetInt64() > 0,
                "每轮从对话切到均未打开时应记录新发布版本，相同状态只记录一次。");
            if (!failedDown)
            {
                var read = afterClick.Single(entry => entry.EventName == "skill.snapshot.read" &&
                    Field(entry, "channel").GetString() == "maintenance.taxi_map");
                Check(Field(read, "sessionGeneration").GetString() == Field(closed[0], "sessionGeneration").GetString() &&
                    Field(read, "taxiReadStep").GetString() == "blocking_panels" &&
                    Field(read, "observedTaxiFrame").GetString() == "visible" &&
                    Field(read, "freshBytes").GetInt32() == 0 && Field(read, "requestedBytes").GetInt32() == 1 &&
                    Field(read, "snapshotVersion").GetInt64() < Field(closed[0], "snapshotVersion").GetInt64(),
                    "窗口读错应记录原始可见状态、失败步骤和沿用版本，便于和后续成功发布关联。");
            }
            var timeout = afterClick.First(entry => entry.EventName == "hunt.maintenance.taxi_unavailable");
            Check(Field(timeout, "waitFor").GetString() == "map_open" && Field(timeout, "waitElapsedMs").GetInt64() >= 4900,
                "应区分开图确认超时与等待航点超时。");
        }
        finally { directory.Delete(recursive: true); }

        static JsonElement Field(FileLogEntry entry, string name) => (JsonElement)entry.Fields[name]!;
    }

    internal static async Task TaxiLogsMissingServiceAndRetainedGossipAsync()
    {
        var scan = new GossipButtonScan { Result = "no_clickable_button", OptionCount = 1, MatchCount = 1, FrameCount = 1 };
        scan.Options.Add(new(95852, 132057, 0, null, "id_match"));
        scan.RejectFrame("different_option_table");
        var fixture = new TaxiBoardingFixture { GossipScan = scan };
        var gossipReads = 0;
        fixture.ObserveWindow = window =>
        {
            if (!window.GossipOpen) return window;
            if (++gossipReads == 1) return window with { Service = null };
            throw new IOException("对话选项持续短读。");
        };

        await fixture.BoardAsync();

        Check(fixture.ServiceClicks == 0 && fixture.TicketClicks == 0 && fixture.Submissions == 0,
            "没有已验证的空运选项时不能点击对话或购票。");
        var entries = fixture.Logs.Where(entry => entry.EventName == "skill.snapshot.taxi_gossip").ToArray();
        var published = entries.FirstOrDefault(entry => Equals(entry.Fields.GetValueOrDefault("outcome"), "published"));
        Check(published is not null && Equals(published.Fields.GetValueOrDefault("gossipOpen"), true) &&
            Equals(published.Fields.GetValueOrDefault("serviceFound"), false) &&
            Equals(published.Fields.GetValueOrDefault("result"), "no_clickable_button") &&
            Equals(published.Fields.GetValueOrDefault("matchCount"), 1) &&
            published.Fields["frameRejections"] is IReadOnlyDictionary<string, int> rejected &&
            rejected.GetValueOrDefault("different_option_table") == 1,
            "应记录对话已显示而空运按钮未通过核对的首次发布。");
        var retained = entries.Where(entry => Equals(entry.Fields.GetValueOrDefault("outcome"), "retained")).ToArray();
        Check(retained.Length >= 1 && retained.Length < gossipReads - 1 &&
            retained.All(entry => Equals(entry.Fields["snapshotVersion"], published!.Fields["snapshotVersion"]) &&
                Equals(entry.Fields.GetValueOrDefault("result"), "no_clickable_button")),
            "对话短读应限频记录沿用的版本。");
        var timeout = fixture.Logs.First(entry => entry.EventName == "hunt.maintenance.taxi_unavailable");
        Check(Equals(timeout.Fields.GetValueOrDefault("phase"), "master_window") &&
            Equals(timeout.Fields.GetValueOrDefault("serviceFound"), false) &&
            timeout.Fields.GetValueOrDefault("waitElapsedMs") is long elapsed && elapsed >= 1900,
            "对话等待超时应记录实际等待耗时和最后一次按钮识别状态。");
    }

    internal static async Task TaxiStopsAtBlockedPanelAsync()
    {
        var fixture = new TaxiBoardingFixture();
        fixture.ObserveWindow = window => window with { Blocked = window.MapOpen };

        await fixture.BoardAsync();

        Check(fixture.ServiceClicks == 1 && fixture.TicketClicks == 0 && fixture.Submissions == 0 &&
            fixture.Failures.Contains("window_blocked", StringComparison.Ordinal) &&
            fixture.Logs.All(entry => entry.EventName != "hunt.maintenance.taxi_boarding_retry"),
            "航线图上的阻挡窗口必须阻止购票，并记录具体原因。" + fixture.Failures);
    }

    internal static async Task TaxiBoardingIgnoresSelectionAsync(string scenario)
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var fixture = new TaxiBoardingFixture();
        fixture.ObserveInteraction = actor => scenario == "purchase" && fixture.PurchaseChecks == 0
            ? actor : memory.ReadTaxiActor(actor.Position, shortTarget: scenario == "short_target");

        await fixture.BoardAsync();

        Check(fixture.InteractKeys == 1 && fixture.ServiceClicks == 1 && fixture.TicketClicks == 1 &&
            fixture.Submissions == 1 && fixture.PurchaseChecks > 0 && memory.TaxiTargetReads == 0,
            $"空运和购票不应依赖选中目标。服务点击 {fixture.ServiceClicks}，购票 {fixture.TicketClicks}，" +
            $"目标读取 {memory.TaxiTargetReads}。" + fixture.Failures);
    }

    internal static void TaxiStationRangeUsesMapAndDistance()
    {
        var city = TaxiStation.Catalog.Single(station => station.EntryId == 3310);
        var nearTower = new TaxiInteraction(Scope, true, false, new(1675.686m, -4315.831m, 61.5156m));
        Check(nearTower.AtStation(city), "奥格瑞玛此次回退步行时记录的位置仍在站点范围内。");
        foreach (var station in TaxiStation.Catalog)
        {
            var atLimit = new TaxiInteraction(Scope with { Map = station.MapId }, true, false,
                station.Master with { X = station.Master.X + 3 });
            Check(atLimit.AtStation(station) &&
                !(atLimit with { Position = atLimit.Position with { Z = atLimit.Position.Z + 1 } }).AtStation(station) &&
                !(atLimit with { Session = Scope with { Map = station.MapId + 1 } }).AtStation(station),
                $"站点 {station.EntryId} 只允许同地图且三维距离不超过 3 码。");
        }
    }

    internal static async Task TaxiBoardingRequiresStationAsync(string scenario)
    {
        var fixture = new TaxiBoardingFixture();
        fixture.ObserveInteraction = actor =>
        {
            if (scenario != "service" && fixture.PurchaseChecks == 0) return actor;
            if (scenario == "short_position") throw new IOException("购票前角色位置短读。");
            return actor with { Position = actor.Position with { Z = actor.Position.Z + 3.01m } };
        };

        await fixture.BoardAsync();

        Check(fixture.ServiceClicks == (scenario == "service" ? 0 : 1) &&
            fixture.TicketClicks == 0 && fixture.Submissions == 0,
            "离开站点或无法复核当前位置时必须拦住相应点击。" + fixture.Failures);
    }

    internal static async Task TaxiDestinationDriftAsync(int misses)
    {
        var fixture = new TaxiBoardingFixture { DestinationDrifts = misses };
        await fixture.BoardAsync();
        var hovers = fixture.Logs.Where(entry => entry.EventName == "hunt.maintenance.taxi_button_hover" &&
            Equals(entry.Fields["slot"], fixture.Destination.Slot)).ToArray();
        Check(hovers.Length == Math.Min(misses + 1, 4) &&
            hovers.Take(misses).All(entry => Equals(entry.Fields["reason"], "cursor_outside")),
            $"鼠标偏出后最多重新定位三次，实际悬停 {hovers.Length} 次，{fixture.Failures}");
        var expected = misses <= 3 ? 1 : 0;
        Check(fixture.ServiceClicks == 1 && fixture.InteractKeys == 1 &&
            fixture.TicketClicks == expected && fixture.Submissions == expected,
            "重新定位只移动鼠标，命中后只购票一次，连续偏出不购票。");
    }

    internal static async Task TaxiEdgeHoverAsync()
    {
        var fixture = new TaxiBoardingFixture { CursorWhenMapOpens = new Point(314, 352) };
        fixture.ObserveWindow = window => window.MapOpen && window.Cursor.Position.X == 314
            ? window with { Label = "", Detail = "" } : window;
        await fixture.BoardAsync();
        Check(fixture.MapMoves == 1 && fixture.TicketClicks == 1 && fixture.Submissions == 1,
            "航点边缘无提示时应移到图标内侧，核实票价后只提交一次。");
    }

    internal static async Task TaxiAcceptsCursorInsideVerifiedButtonAsync(bool startsInside)
    {
        var observedHit = new Point(324, 357);
        var fixture = new TaxiBoardingFixture
        {
            CursorWhenMapOpens = startsInside ? observedHit : new Point(321, 330),
            MoveOnMap = (_, target) => target == new Point(321, 356) ? observedHit : target
        };

        await fixture.BoardAsync();

        Check(fixture.TicketClicks == 1 && fixture.Submissions == 1 && fixture.MapMoves == (startsInside ? 0 : 1),
            "光标命中已核对的航点后应停止定位，避免继续向按钮中心微调，并只购票一次。" + fixture.Failures);
    }

    internal static async Task TaxiNaturalBoardAsync()
    {
        var fixture = new TaxiBoardingFixture { Natural = true, BudgetMs = 7800 };
        await fixture.BoardAsync();
        var motions = fixture.Logs.Where(entry => entry.EventName == "mouse.move").ToArray();
        Check(fixture.ServiceClicks == 1 && fixture.TicketClicks == 1 && fixture.Submissions == 1 &&
            motions.Length >= 2 && motions.All(m => Convert.ToInt32(m.Fields["timeoutMs"]) == 7800),
            "对话和航点使用账号时限，复核后只提交一次。" + fixture.Failures);
    }

    internal static async Task TaxiStopsWaitingForUnresponsiveCursorAsync()
    {
        var fixture = new TaxiBoardingFixture { MoveOnMap = (position, _) => position, BudgetMs = 900 };

        await fixture.BoardAsync();

        Check(fixture.ServiceClicks == 1 && fixture.MapMoves == 1 && fixture.TicketClicks == 0 && fixture.Submissions == 0 &&
            fixture.ServiceClick.Elapsed >= TimeSpan.FromMilliseconds(850) && fixture.ServiceClick.Elapsed < TimeSpan.FromSeconds(3),
            "鼠标持续不响应时，应按账号 900 毫秒移动时限退出，避免连续发送位移或购票。" + fixture.Failures);
    }

    internal static async Task TaxiPurchaseChecksCurrentOfferAsync(string scenario)
    {
        var walletReads = 0;
        var destinationReads = 0;
        var fixture = new TaxiBoardingFixture();
        fixture.ReadWallet = session =>
        {
            walletReads++;
            if (scenario == "wallet_recovers" && walletReads == 1 || scenario == "wallet_unavailable")
                throw new IOException("钱包短读。");
            return new(session, scenario == "insufficient" ? 476UL : 500UL);
        };
        fixture.ObserveWindow = window =>
        {
            if (fixture.PurchaseChecks == 0 || fixture.Failures.Length != 0) return window;
            destinationReads++;
            if (destinationReads == 1 && scenario == "map_recovers") throw new IOException("航线图短读。");
            return destinationReads == 1 && scenario == "wrong_offer" ? window with { Label = "别的航点" } : window;
        };

        await fixture.BoardAsync();

        var shouldSubmit = scenario is "wallet_recovers" or "map_recovers";
        Check(fixture.Submissions == (shouldSubmit ? 1 : 0) && fixture.TicketClicks == fixture.Submissions,
            "购票前只复核短读，核对通过后只提交一次。" + fixture.Failures);
        if (scenario == "wallet_unavailable") Check(walletReads > 1, "持续短读应在限时内复核后退出。");
        if (scenario == "insufficient") Check(walletReads == 1, "已确认余额不足就退出。");
        if (scenario == "wrong_offer") Check(destinationReads == 1 && fixture.PurchaseChecks == 1, "航点已确认不符就退出。");
    }

    internal static async Task PointTaxiDefersGroundAsync()
    {
        var source = TaxiStation.Catalog.Single(s => s.EntryId == 10378) with { Master = Start };
        var destination = TaxiStation.Catalog.Single(s => s.EntryId == 2995) with { Landing = new(2090, 0, 1000) };
        var goal = new HuntRoutePoint(2100, 0, 1000);
        var stations = new NamedStations([source, destination]);
        foreach (var threshold in new[] { 800, 2100, 5000 })
        {
            var game = new Fake { World = FrameWorld() with { OnTaxi = false } };
            var taxi = new TaxiFake(game, available: false);
            int searches = 0, transfers = 0;
            var ground = new Lazy<CoordinateRoute?>(() =>
            {
                searches++;
                return new(Scope.Map, Start, [goal], 2100);
            });
            var navigation = new FakeHuntNavigation
            {
                Taxis = stations,
                MaintenanceLeg = (from, to, _) =>
                {
                    transfers++;
                    return null;
                }
            };
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            taxi.OnAttempt = () => { if (taxi.Attempts == 2) stop.Cancel(); };
            HuntWorld? end = null;
            try
            {
                end = await DmaPointTaxi.BeforeGroundWalkAsync("coordinate_navigation", game, taxi, navigation,
                    game.World, goal, RouteArrival.Coordinate(false), threshold, null, NoOpAppLogger.Instance, stop.Token,
                    deferredGround: ground);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && taxi.Attempts == 2) { }
            if (threshold > 2100)
            {
                Check(end == game.World && searches == 1 && transfers == 0 && taxi.Attempts == 0,
                    "坐标导航在配置门槛内只查一次步行路线，不尝试购票。");
                continue;
            }
            Check(end is null && taxi.Attempts == 2 && searches == 0 && transfers == 0,
                "达到门槛时站内直接购票，重试不计算全程步行路线。");
        }
    }

    internal static async Task PointTaxiReplansBlockedStationApproachAsync(bool confirmedObstruction = false, bool twoStairs = false)
    {
        var city = TaxiStation.Catalog.Single(station => station.EntryId == 3310);
        var crossroads = TaxiStation.Catalog.Single(station => station.EntryId == 3615);
        var origin = new HuntRoutePoint(1686.421m, -4461.672m, 18.821m);
        var blockedAt = new HuntRoutePoint(1671.456m, -4337.424m, 60.508m);
        var second = blockedAt with { X = blockedAt.X + 64 };
        var ahead = blockedAt with { Y = blockedAt.Y + 2 };
        var game = new Fake { World = FrameWorld() with { Position = Position(origin), OnTaxi = false } };
        var taxi = new TaxiFake(game, available: false);
        var plannedStarts = new List<HuntRoutePoint>();
        var navigation = new FakeHuntNavigation
        {
            TransferProbe = (goal, taxiLeg) =>
            {
                if (goal == city.Master)
                    Check(taxiLeg, "手动前往飞行师及遇阻重规划都应保留接驳寻路参数。");
            },
            MaintenanceLeg = (start, goal, _) =>
            {
                if (goal == city.Master) plannedStarts.Add(start.Point);
                return new(start.MapId, start.Point, [goal], PathRecordingBuffer.Distance(start.Point, goal)) { DetailedGround = true };
            }
        };
        game.FollowMovement = (_, _, _) =>
        {
            if (game.Moves.Count == 1)
            {
                game.World = game.World with { Position = Position(blockedAt) };
                throw new RouteWalkBlockedException("角色停在楼梯转角。") { BlockedWaypoint = confirmedObstruction ? ahead : null };
            }
            if (twoStairs && game.Moves.Count == 2)
            {
                game.World = game.World with { Position = Position(second) };
                throw new RouteWalkBlockedException("另一栋楼的楼梯转角");
            }
            if (confirmedObstruction && game.Moves.Count == 2)
            {
                var side = game.Moves[^1].Route.Points.Single();
                Check(side.X < blockedAt.X - 2 && side.Y < blockedAt.Y, "受阻后应先移到旁边核实可走的位置。");
                game.World = game.World with { Position = Position(side) };
                return Task.FromResult(HuntMove.Arrived);
            }
            game.World = game.World with { Position = Position(city.Master) };
            return Task.FromResult(HuntMove.Arrived);
        };

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        taxi.OnAttempt = stop.Cancel;
        try
        {
            await DmaPointTaxi.BeforeGroundWalkAsync("test", game, taxi, navigation, game.World,
                crossroads.Landing, RouteArrival.Coordinate(false), 800, null, NoOpAppLogger.Instance, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && taxi.Attempts == 1) { }
        var retryStart = twoStairs ? second : confirmedObstruction ? game.Moves[1].Route.Points.Single() : blockedAt;
        Check(game.Moves.Count == (confirmedObstruction || twoStairs ? 3 : 2) && plannedStarts[^1] == retryStart && taxi.Attempts == 1,
            "走向飞行管理员受阻时，从最新发布的楼梯坐标重规划，抵达后只尝试一次登机。");
    }

    internal static async Task TaxiConfirmationRecoversAsync(string scenario)
    {
        var from = TaxiStation.Catalog.Single(station => station.EntryId == (scenario == "long_route" ? 6726 : 12616));
        var to = TaxiStation.Catalog.Single(station => station.EntryId == (scenario == "long_route" ? 3310 : 3615));
        var clock = new Clock();
        var game = new Fake { World = FrameWorld() with { Position = Position(from.Master), OnTaxi = false } };
        var taxi = new TaxiFake(game, available: true);
        var logger = new InMemoryAppLogger();
        var navigation = new FakeHuntNavigation
        {
            Near = (start, goal, _) => new(start.MapId, start.Point, [goal], PathRecordingBuffer.Distance(start.Point, goal))
        };
        var travel = new TaxiTravel(game, taxi, navigation, logger, clock, 800);
        var flightCallbacks = 0;
        if (scenario is "retry" or "retry_with_ground")
        {
            taxi.Available = false;
            await TryTravelAsync();
            Check(await TryTravelAsync() == HuntMove.Interrupted && taxi.Attempts == 1,
                "等待重试期间不能转步行或连续交互。");
            clock.Advance(2100);
            taxi.Available = true;
            await TryTravelAsync();
            Check(taxi.Attempts == 2 && taxi.Tickets.Single() == (from.EntryId, to.EntryId) && travel.AwaitingFlight &&
                logger.Entries.Count(e => e.EventName == "hunt.travel.taxi_planned") == 1 &&
                !logger.Entries.Any(e => e.EventName == "hunt.travel.taxi_ground_fallback"),
                "未提交可重试，提交后必须等待起飞。");
            return;
        }
        await TryTravelAsync();
        Check(taxi.Tickets.Count == 1, "先从起点购票一次。");

        switch (scenario)
        {
            case "grounded":
                Check(Observe(false, from.Master, 10_100), "先等待第二份地面读数。");
                Check(TimedOut("departure"), "到期仍未确认起飞时进入恢复。");
                Check(Observe(false, from.Master, 800) && !travel.WaitForFlight(game.World), "新鲜地面读数确认后继续地面流程。");
                Check(flightCallbacks == 0, "未起飞不能按飞行抵达处理。");
                Check(await TryTravelAsync() == HuntMove.Interrupted && taxi.Tickets.Count == 2 && travel.AwaitingFlight,
                    "确认仍在原站后重新交互，不能切换步行。");
                return;
            case "unknown":
                Check(Observe(null, from.Master, 10_100) && TimedOut("departure"), "起飞状态持续短读也要进入恢复。");
                Check(await TryTravelAsync() == HuntMove.Interrupted && taxi.Tickets.Count == 1, "恢复期间不能重新购票或转地面。");
                Check(Observe(true, from.Master, 100), "读数恢复且已起飞时继续观察。");
                goto case "landed";
            case "late_landing":
                Check(Observe(true, from.Master, 100), "先确认起飞。");
                Check(Observe(true, to.Landing, 361_000) && TimedOut("landing"), "飞行超过落地时限也要记录，仍在空中时等落地。");
                Check(await TryTravelAsync() == HuntMove.Interrupted && taxi.Tickets.Count == 1, "空中不转为地面行动。");
                goto case "landed";
            case "long_route":
                Check(taxi.Tickets.Single() == (from.EntryId, to.EntryId), "应购入葬影村至奥格瑞玛的已选航班。");
                Check(Observe(true, from.Master, 100), "长航线先确认起飞。");
                Check(Observe(true, to.Landing, 361_000) && !TimedOut("landing") && !travel.TakeRecoveryRequest(),
                    "葬影村至奥格瑞玛仍在正常飞行时，六分钟不能触发恢复。");
                Check(await TryTravelAsync() == HuntMove.Interrupted && taxi.Tickets.Count == 1,
                    "等待长航线时不能重复购票。");
                goto case "landed";
            case "stale_ground":
                Check(Observe(true, from.Master, 100), "先确认起飞。");
                game.World = game.World with { OnTaxi = false, Position = Position(to.Landing) };
                Check(travel.WaitForFlight(game.World), "比购票和起飞都早的地面数据不能用于落地确认。");
                Check(Observe(false, to.Landing, 800) && travel.WaitForFlight(game.World) && flightCallbacks == 0,
                    "旧数据不能充当地面稳定期的第一帧，同一份新数据也不能确认两次。");
                Check(Observe(false, to.Landing, 800) && !travel.WaitForFlight(game.World) && flightCallbacks == 1,
                    "两份新鲜的稳定地面读数才能确认落地。");
                break;
            case "landed":
                Check(Observe(false, to.Landing, 100) && Observe(false, to.Landing, 800) &&
                    !travel.WaitForFlight(game.World) && flightCallbacks == 1, "确认落地后从实际落点续走。");
                break;
        }
        Check(await TryTravelAsync() is null && taxi.Tickets.Count == 1, "同一段路恢复后不重复购票。");

        bool Observe(bool? onTaxi, HuntRoutePoint point, long milliseconds)
        {
            clock.Advance(milliseconds);
            game.World = game.World with { OnTaxi = onTaxi, Position = Position(point) with { CapturedAt = clock.GetUtcNow() } };
            return travel.WaitForFlight(game.World);
        }

        bool TimedOut(string stage) => logger.Entries.Count(entry => entry.EventName == "hunt.travel.taxi_confirmation_timeout" &&
            Equals(entry.Fields.GetValueOrDefault("stage"), stage)) == 1;

        Task<HuntMove?> TryTravelAsync() => travel.TryTravelAsync("free_start", game.World, to.Landing, RouteArrival.Ground(2),
            scenario == "retry_with_ground" ? GroundRoute(game.World.Position, to.Landing) with { Length = 10000 } : null,
            HuntMonsterObstacles.Empty, (_, _) => Task.FromResult(true),
            (_, _, _) => throw new InvalidOperationException("该测试从航点出发。"), default, () => flightCallbacks++);
    }

    private sealed class TaxiBoardingFixture
    {
        private readonly TaxiStation _from = TaxiStation.Catalog.Single(point => point.EntryId == 12616);
        private readonly TaxiStation _to = TaxiStation.Catalog.Single(point => point.EntryId == 3615);
        private readonly TaxiButton _origin = new(14, new(313, 287, 15, 15));
        private readonly RecoveryButton _service = new(1, new(22, 213, 282, 15));
        private readonly Guid _npc = Guid.NewGuid();
        private readonly InMemoryAppLogger _log = new();
        private readonly RecordingInput _input = new();
        private Point _cursor = new(164, 220);
        internal bool Natural { get; init; }
        internal int BudgetMs { get; init; } = MouseMotionSettings.Default.BudgetMs;

        internal TaxiButton Destination { get; } = new(3, new(314, 349, 15, 15));
        internal Stopwatch ServiceClick { get; } = new();
        internal Func<int, bool> OpensServiceMap { get; init; } = _ => true;
        internal Func<TaxiWindow, TaxiWindow> ObserveWindow { get; set; } = window => window;
        internal Action? BeforeInteractionRead { get; set; }
        internal bool ReloadPopup { get; init; }
        internal bool ReloadChatOpen { get; init; }
        internal bool KeepOldReloadUi { get; init; }
        internal bool SimulateLoading { get; init; }
        internal bool ChangeSessionOnReload { get; init; }
        internal bool PendingRepair { get; init; }
        internal bool FailReloadText { get; init; }
        internal Action? ReloadObservation { get; set; }
        internal Action<string>? KeyPressed { get; set; }
        internal List<(string Key, long Timestamp, int ConfirmedFacings)> FlightKeyPresses { get; } = [];
        internal int ReloadCommands => _input.SubmittedText.Count(text => text == "/reload");
        internal int ReloadEnterKeys => _input.Keys.Count(key => key == "Enter");
        internal int ReloadChatCloseKeys => _input.Keys.Count(key => key == "Escape");
        internal Func<TaxiInteraction, TaxiInteraction> ObserveInteraction { get; set; } = actor => actor;
        internal TaxiButtonScan? ButtonScan { get; init; }
        internal GossipButtonScan? GossipScan { get; init; }
        internal Func<SkillGameSession, MerchantWallet> ReadWallet { get; set; } = session => new(session, 500);
        internal Point? CursorWhenMapOpens { get; init; }
        internal Func<Point, Point, Point> MoveOnMap { get; init; } = (_, target) => target;
        internal int MapMoves { get; private set; }
        internal int DestinationDrifts { get; set; }
        private bool _wasInsideDestination;
        internal int ServiceClicks { get; private set; }
        internal int InteractKeys => _input.Keys.Count(key => key == "F");
        internal int TicketClicks { get; private set; }
        internal int Submissions { get; private set; }
        internal int PurchaseChecks { get; private set; }
        internal IReadOnlyList<AppLogEntry> Logs => _log.Entries;
        internal string Failures => string.Join(", ", _log.Entries
            .Where(entry => entry.EventName == "hunt.maintenance.taxi_unavailable")
            .Select(entry => entry.Fields["reason"]));

        internal TaxiBoardingFixture(bool failLeftDown = false, bool failLeftUp = false)
        {
            _input.FailLeftDown = failLeftDown;
            _input.FailLeftUp = failLeftUp;
            _input.OnKeyPress = key =>
            {
                if (key is "F" or "Space")
                    FlightKeyPresses.Add((key, Stopwatch.GetTimestamp(), _log.Entries.Count(entry =>
                        entry.EventName == "route.camera.precise_facing" && Equals(entry.Fields["confirmed"], true))));
                KeyPressed?.Invoke(key);
            };
            _input.OnMouseMove = (x, y) =>
            {
                var target = new Point(_cursor.X + x, _cursor.Y + y);
                if (ServiceClick.IsRunning)
                {
                    MapMoves++;
                    _cursor = MoveOnMap(_cursor, target);
                }
                else _cursor = target;
            };
            _input.OnLeftDown = () =>
            {
                if (!ServiceClick.IsRunning && _service.Bounds.Contains(_cursor))
                {
                    ServiceClicks++;
                    if (OpensServiceMap(ServiceClicks)) ServiceClick.Start();
                    if (CursorWhenMapOpens is { } position) _cursor = position;
                }
                else if (ServiceClick.IsRunning && Destination.Bounds.Contains(_cursor)) TicketClicks++;
                else throw new InvalidOperationException("飞行流程点击了意料之外的位置。");
            };
        }

        internal async Task BoardAsync(CancellationToken token = default, IAppLogger? additionalLogger = null, bool repeat = false,
            ITaxiDirectory? directory = null, TaxiStation? source = null, TaxiStation? destination = null)
        {
            var readsDuringLoad = 0;
            var nextSession = Scope with { Player = Guid.NewGuid() };
            _input.FailTextInput = FailReloadText;
            var reader = new FakeReader
            {
                World = FrameWorld() with { Position = Position(_from.Master), OnTaxi = false, PlayerLevel = 40 },
                WorldComplete = !SimulateLoading,
                PoseRead = () => new(new(Scope, new(Position(_from.Master with { X = _from.Master.X - 1 }), new(0, 10, DateTimeOffset.UtcNow), false)), true),
                SessionRead = () => ReloadCommands == 0 ? Scope : ChangeSessionOnReload ? nextSession :
                    SimulateLoading && ++readsDuringLoad <= 4 ? null : Scope,
                UiReloadRead = () =>
                {
                    ReloadObservation?.Invoke();
                    return new(Scope, ReloadCommands == 0 || KeepOldReloadUi ? (1UL, 2UL) : (3UL, 4UL),
                        ReloadPopup, !ReloadChatOpen && ReloadEnterKeys % 2 == 0 ? 0UL : 1UL);
                },
                TaxiInteractionRead = () =>
                {
                    BeforeInteractionRead?.Invoke();
                    if (Destination.Bounds.Contains(_cursor) && Failures.Length == 0) PurchaseChecks++;
                    var actor = new TaxiInteraction(Scope, true, false, _from.Master);
                    return InteractKeys == 0 ? actor : ObserveInteraction(actor);
                },
                TaxiWindowRead = ReadWindow,
                TaxiButtonScan = ButtonScan,
                TaxiGossipScan = GossipScan,
                TaxiWalletRead = ReadWallet
            };
            IAppLogger logger = additionalLogger is null ? _log : new CompositeAppLogger(_log, additionalLogger);
            using var provider = new WowSkillSnapshotProvider(reader, logger);
            _input.Motion = MouseMotionSettings.Default with { BudgetMs = BudgetMs };
            if (Natural) _cursor = new(765, 383);
            var game = new DmaHuntSession(provider, _input, _input, logger: logger,
                pointMouseMovement: Natural ? PointMouseMovementMode.Natural : PointMouseMovementMode.Standard);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(45));
            if (PendingRepair)
            {
                Rectangle repair = new(10, 10, 20, 20);
                var merchant = new MerchantSellUi(Scope, new(repair.Location, new(0, 0, 1280, 720)), _npc, false, [])
                {
                    Controls = new(0, 1, repair, Rectangle.Empty, Rectangle.Empty, Rectangle.Empty, [], [])
                };
                reader.ReloadTestMerchant = merchant;
                Check(await provider.TryRepairAllAsync(merchant, repair, _ => Task.CompletedTask, limit.Token) is not null,
                    "模拟上一笔修理已经提交，尚未确认。");
            }
            await game.TryBoardTaxiAsync(reader.World, source ?? _from, destination ?? _to, (_, _) => Task.FromResult(true),
                () => Submissions++, limit.Token, directory);
            if (repeat && Submissions == 0)
                await game.TryBoardTaxiAsync(reader.World, _from, _to, (_, _) => Task.FromResult(true),
                    () => Submissions++, limit.Token);
        }

        private TaxiWindow ReadWindow()
        {
            var map = ServiceClick.IsRunning;
            // 移动已确认命中，下一帧读取悬停提示时鼠标滑出按钮。
            if (_wasInsideDestination && DestinationDrifts > 0 && Destination.Bounds.Contains(_cursor))
            {
                _cursor.Y = Destination.Bounds.Bottom + 5;
                DestinationDrifts--;
            }
            _wasInsideDestination = map && Destination.Bounds.Contains(_cursor);
            var gossip = !map && InteractKeys > ServiceClicks + ReloadCommands;
            var atOrigin = map && _origin.Bounds.Contains(_cursor);
            var atDestination = map && Destination.Bounds.Contains(_cursor);
            return ObserveWindow(new(Scope, new CursorSnapshot(_cursor, new(0, 0, 1280, 720)), false,
                gossip, gossip ? _service : null, map, map ? [_origin, Destination] : [],
                atOrigin ? _from.ChineseName : atDestination ? _to.ChineseName : "",
                atOrigin ? "你在这里" : atDestination ? "4|A:coin-silver:14:14:2:0|a 77|A:coin-copper:14:14:2:0|a" : ""));
        }
    }

    private sealed partial class FakeReader : IWowTaxiObservationSource, IWowWalletObservationSource, IWowUiReloadObservationSource,
        IWowMerchantObservationSource
    {
        internal Func<TaxiInteraction>? TaxiInteractionRead;
        internal Func<TaxiWindow>? TaxiWindowRead;
        internal Func<SkillObservation<TaxiWindow>>? TaxiWindowObservation;
        internal TaxiButtonScan? TaxiButtonScan;
        internal GossipButtonScan? TaxiGossipScan;
        internal Func<SkillGameSession, MerchantWallet>? TaxiWalletRead;
        internal Func<GameUiReloadState>? UiReloadRead;
        internal MerchantSellUi? ReloadTestMerchant;

        public SkillObservation<TaxiInteraction> ObserveTaxiInteraction(SkillGameSession session, CancellationToken token) =>
            new(TaxiInteractionRead!(), true);

        public SkillObservation<TaxiWindow> ObserveTaxiWindow(SkillGameSession session, CancellationToken token) =>
            TaxiWindowObservation?.Invoke() ??
            new(TaxiWindowRead!(), true) { TaxiButtons = TaxiButtonScan, TaxiGossip = TaxiGossipScan };

        public SkillObservation<MerchantWallet> ObserveWallet(SkillGameSession session, CancellationToken token) =>
            new(TaxiWalletRead?.Invoke(session) ?? new(session, 500), true);

        public SkillObservation<GameUiReloadState> ObserveUiReload(SkillGameSession session, CancellationToken token) =>
            new(UiReloadRead?.Invoke() ?? throw new NotSupportedException(), true);

        public SkillObservation<MerchantSellUi> ObserveMerchant(SkillGameSession session, bool readSlots, CancellationToken token) =>
            new(RecoveryMerchantRead?.Invoke() ?? ReloadTestMerchant ?? throw new NotSupportedException(), true);

        public SkillObservation<MerchantSellUi> ObserveMerchantServices(SkillGameSession session, MerchantServices services, CancellationToken token) =>
            ObserveMerchant(session, false, token);

        public SkillObservation<RepairInventory> ObserveRepairInventory(SkillGameSession session, CancellationToken token) =>
            new(new([new(Guid.NewGuid(), 1, 2)]), true);
    }

    internal static async Task OnlineRestFreeHuntTaxiAsync()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkerWorkflowStore(folder.FullName);
            var saved = new HuntController.Checkpoint(Scope.Player, Scope.Map, HuntMode.Free, null, FreeStarted: true);
            var log = NoOpAppLogger.Instance;
            foreach (var other in new[] { saved with { Player = Guid.NewGuid() }, saved with { Map = 0 },
                saved with { Mode = HuntMode.Path }, saved with { Mode = HuntMode.Stationary } })
            {
                store.Save("hunt", other);
                HuntController.ResumeAfterOnlineRest(store, Scope, log);
                Check(store.Read<HuntController.Checkpoint>("hunt") == other, "休息回城不能改写其他角色、地图或模式的进度。");
            }

            store.Save("hunt", saved);
            var clock = new Clock();
            var rest = new OnlineRest(clock);
            void Arrived() => HuntController.ResumeAfterOnlineRest(store, Scope, log);
            await rest.TryHearthstoneAsync(() => Task.FromResult(HearthstoneUseResult.Sent), log, Arrived);
            Check(store.Read<HuntController.Checkpoint>("hunt") == saved, "仅发出炉石不能重置自由打怪进度。");
            clock.Advance(31_000);
            await rest.TryHearthstoneAsync(() => Task.FromResult(HearthstoneUseResult.AtBindPoint), log, Arrived);
            Check(store.Read<HuntController.Checkpoint>("hunt") == (saved with { FreeStarted = false }),
                "确认休息回城后应只重置自由打怪出发标记。");
            await FreeHuntStartupUsesTaxiAsync(new WorkerWorkflowStore(folder.FullName));
        }
        finally { folder.Delete(true); }
    }

    internal static async Task StationBlockMemoryAsync(bool mixed, int index, bool recover)
    {
        var station = TaxiStation.Catalog.Single(p => p.EntryId == 10378);
        var landing = TaxiStation.Catalog.Single(p => p.EntryId == 2995).Landing;
        var home = landing with { Y = landing.Y - 7, Z = landing.Z - 12 };
        var away = station.Master with { X = station.Master.X + 60 };
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { Position = Position(away), OnTaxi = false };
        game.WorldRead = _ => Task.FromResult(game.World with { Position = game.World.Position with { CapturedAt = clock.GetUtcNow() } });
        var directions = new List<HuntRoutePoint?>();
        var toward = away with { X = away.X + 12 };
        var planner = new FakeHuntNavigation
        {
            Near = (from, to, _) => to != station.Master ? GroundRoute(from, to) :
                GroundRoute(from, to) with
                {
                    Waypoints = [toward, toward, to],
                    RecordedPassages = mixed ? 1 : 0,
                    PlannedLegs = mixed ? new HashSet<int> { 0, 2 } : null
                },
            Recover = (from, direction, _) =>
            {
                directions.Add(direction);
                return GroundRoute(from, away with { Y = away.Y + 2 });
            }
        };
        var taxi = new TaxiFake(game, true);
        var settings = Settings with { Mode = HuntMode.Free, EnableLoot = false, FreeHunt = new() { Start = new(Scope.Map, home) } };
        var controller = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, planner, taxi: taxi);
        var stalls = 0;
        game.FollowMovement = (walk, _, _) =>
        {
            var end = walk.Route.Points[^1];
            if (end == station.Master)
            {
                stalls++;
                walk.WaypointChanged?.Invoke(walk.Route.Points, index);
                game.World = game.World with { Position = Position(away) };
                throw new RouteWalkBlockedException("blocked") { BlockedWaypoint = walk.Route.Points[index] };
            }
            game.World = game.World with { Position = Position(end) };
            return Task.FromResult(HuntMove.Arrived);
        };
        for (var tick = 0; tick < 6; tick++)
        {
            await controller.TickAsync(default);
            clock.Advance(3100);
        }
        Check(stalls > 0 && taxi.Tickets.Count == 0, $"必须模拟前往飞行点受阻，且不能购票，实际受阻 {stalls} 次。");
        if (!recover)
        {
            Check(directions.Count == 0, "固定通道不应触发记忆脱困。");
            return;
        }
        Check(directions.Count == 3 && directions[0]?.Y > away.Y && directions[1]?.Y < away.Y &&
            directions[2]?.X < away.X, $"飞行点 A* 路段应依次左右、后退，实际 {directions.Count} 次。");
        Check(planner.NearObstacles.Any(o => o?.Blocks(away, toward) == true), "飞行点重算必须避开重复卡住的方向。");
    }

    internal static async Task FreeHuntStartupUsesTaxiAsync(IWorkflowStore? workflows = null)
    {
        var afterRest = workflows is not null;
        var origin = TaxiStation.Catalog.Single(point => point.EntryId == (afterRest ? TaxiStation.OrgrimmarEntry : 10378u));
        // With the complete catalog Valormok is the closest landing to this hunting area.
        var target = TaxiStation.Catalog.Single(point => point.EntryId == (afterRest ? 8610u : 2995u));
        var away = afterRest ? new HuntRoutePoint(1639.802m, -4445.034m, 16.33546m) : origin.Master with { X = origin.Master.X + 60 };
        var home = afterRest ? new HuntRoutePoint(3961.773m, -5214.203m, 114.23m) :
            target.Landing with { Y = target.Landing.Y - 7, Z = target.Landing.Z - 12 };
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { Position = Position(away), OnTaxi = false };
        game.WorldRead = _ => Task.FromResult(game.World with { Position = game.World.Position with { CapturedAt = clock.GetUtcNow() } });
        var planner = new FakeHuntNavigation
        {
            Start = Ground,
            Near = (from, to, _) => Ground(from, to)
        };
        CoordinateRoute? Ground(RoutePosition from, HuntRoutePoint to) =>
            afterRest && from.Point == away && to == home ? null :
            from.Point == target.Landing && to == home
                ? new(from.MapId, from.Point, [from.Point with { X = from.Point.X + 4 }, to], PathRecordingBuffer.Distance(from.Point, to) + 4) :
                new(from.MapId, from.Point, [to], PathRecordingBuffer.Distance(from.Point, to));
        var taxi = new TaxiFake(game, true);
        var options = Settings with
        {
            NavigationReach = 3.75m, Mode = HuntMode.Free, EnableLoot = false, FreeHunt = new() { Start = new(Scope.Map, home) }
        };
        var controller = new HuntController(options, game, NoOpAppLogger.Instance, [], [], clock, planner, taxi: taxi, workflows: workflows);

        await controller.TickAsync(default);
        Check(taxi.Tickets.SequenceEqual([(origin.EntryId, target.EntryId)]),
            $"自由打怪启动前往远处挂机点应比较航线。实际航线 {string.Join(",", taxi.Tickets)}，位置 {game.World.Position.Point}");
        var departureWalks = game.Moves.Count;
        await controller.TickAsync(default);
        game.World = game.World with { OnTaxi = null };
        await controller.TickAsync(default);
        Check(game.Moves.Count == departureWalks && taxi.Tickets.Count == 1, "短读和飞行中不能提交第二张票或发送步行命令。");
        game.World = game.World with { OnTaxi = false, Position = Position(target.Landing) };
        await TickUntilAsync(controller, clock, () => game.World.Position.Point == home);
        Check(game.Moves[^1].Route.Points[^1] == home, "应按实际落点重算到原目的地的地面路线。");
        Check(game.Moves[^1] is { CornerReachDistance: 3.75m, ReachDistance: 2.25m, Route.Points.Count: 2 },
            "飞行落地后普通拐点跟随游标，挂机中心仍须走到 2.25 码。");
    }

    internal static async Task RoutineHuntTravelStaysOnGroundAsync(HuntMode mode)
    {
        var origin = TaxiStation.Catalog.Single(point => point.EntryId == 10378);
        var target = TaxiStation.Catalog.Single(point => point.EntryId == 2995);
        var away = origin.Master with { X = origin.Master.X + 60 };
        var home = target.Landing with { Y = target.Landing.Y - 8 };
        var game = FreeGame();
        game.World = game.World with { Position = Position(mode == HuntMode.Path ? away : home), OnTaxi = false };
        var clock = new Clock();
        var planned = new List<HuntRoutePoint>();
        var planner = new FakeHuntNavigation { Start = Ground, Near = (from, to, _) => Ground(from, to) };
        var taxi = new TaxiFake(game, true);
        var options = Settings with
        {
            Mode = mode, EnableLoot = false, ReturnHomeWhenIdle = true,
            FreeHunt = new() { Start = new(Scope.Map, home) },
            HuntAreas = [new(new(Scope.Map, away), 10), new(new(Scope.Map, home), 20)]
        };
        var controller = new HuntController(options, game, NoOpAppLogger.Instance, [], [], clock, planner, taxi: taxi);
        await controller.TickAsync(default);
        planned.Clear();
        game.Moves.Clear();
        game.World = game.World with { Position = Position(away) };

        await controller.TickAsync(default);
        if (mode == HuntMode.Path)
        {
            Check(taxi.Tickets.Single() == (origin.EntryId, target.EntryId) && !planned.Contains(home),
                "切换到跨站挂机点时先乘机，落地后再寻路。");
            return;
        }
        Check(planned.Count != 0 && planned.All(point => point == home) && taxi.Attempts == 0 &&
            game.Moves.Single().Route.Points[^1] == home && game.World.Position.Point == home,
            "空闲回中心、定点回位和巡逻接点超过门槛时仍只规划到目标的地面路径。");

        CoordinateRoute Ground(RoutePosition from, HuntRoutePoint to)
        {
            planned.Add(to);
            return new(from.MapId, from.Point, [to], PathRecordingBuffer.Distance(from.Point, to));
        }
    }

    internal static async Task NonCombatTravelFallsBackAsync(bool shortTrip)
    {
        var origin = TaxiStation.Catalog.Single(point => point.EntryId == 10378);
        var target = TaxiStation.Catalog.Single(point => point.EntryId == 2995);
        var start = origin.Master with { X = origin.Master.X + 60 };
        var end = shortTrip ? start with { X = start.X + 100 } : target.Landing with { Y = target.Landing.Y - 8 };
        var game = FreeGame();
        game.World = game.World with { Position = Position(start), OnTaxi = false };
        var clock = new Clock();
        var taxi = new TaxiFake(game, available: false);
        var planner = new FakeHuntNavigation
        {
            Taxis = shortTrip ? new NamedStations([origin with { ChineseName = "", EnglishName = "" }, target]) : null,
            Near = (from, to, _) => new(from.MapId, from.Point, [to], PathRecordingBuffer.Distance(from.Point, to))
        };
        var controller = new HuntController(Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, end) } },
            game, NoOpAppLogger.Instance, [], [], clock, planner, taxi: taxi);

        if (!shortTrip)
        {
            await TickUntilAsync(controller, clock, () => taxi.Attempts >= 2);
            Check(taxi.Tickets.Count == 0 && game.World.Position.Point == origin.Master,
                "启动航线不可用时留在原站重试。");
            return;
        }
        await TickUntilAsync(controller, clock, () => game.World.Position.Point == end);
        Check(planner.StartCalls == 1 && taxi.Attempts == 0 && game.Moves.Single().Route.Points[^1] == end,
            "近站缺名时短程只规划一次，复用该路线直接步行。");
        game.World = game.World with { Position = Position(start) };
        await TickUntilAsync(controller, clock, () => game.World.Position.Point == end);
        Check(taxi.Attempts == 0, "进入挂机后的空闲回中心只走地面。");
    }

    internal static async Task ManualMerchantTravelComparesTaxiAsync()
    {
        var origin = TaxiStation.Catalog.Single(point => point.EntryId == 10378);
        var target = TaxiStation.Catalog.Single(point => point.EntryId == 2995);
        var destination = target.Landing with { Y = target.Landing.Y - 8 };
        var game = MaintenanceGame();
        game.World = game.World with { Position = Position(origin.Master with { X = origin.Master.X + 60 }), OnTaxi = false };
        var taxi = new TaxiFake(game, available: false);
        game.ManualTaxi = taxi;
        var planner = new FakeHuntNavigation
        {
            Near = (from, to, _) => new(from.MapId, from.Point, [to], PathRecordingBuffer.Distance(from.Point, to))
        };
        var merchant = Merchant(3488, destination.X) with { Position = destination };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        taxi.OnAttempt = () => { if (taxi.Attempts == 2) stop.Cancel(); };
        try
        {
            await DmaMerchantSale.ApproachMerchantAsync(merchant, game, planner, game.World, stop.Token);
            throw new InvalidOperationException("手动整备未购票时不能继续走向商人。");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && taxi.Attempts == 2) { }
        Check(taxi.Tickets.Count == 0 && game.World.Position.Point == origin.Master &&
            game.Moves.Select(move => move.Route.Points[^1]).SequenceEqual([origin.Master]),
            "手动整备无法购票时只重试原站。");
    }

    private sealed partial class Fake : IHuntTaxiSession
    {
        internal IHuntTaxiSession? ManualTaxi;

        public Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
            Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token, ITaxiDirectory? directory = null) =>
            ManualTaxi?.TryBoardTaxiAsync(expected, from, to, keepSafe, submitted, token) ?? Task.CompletedTask;
    }

    internal static async Task MaintenanceTaxiWalksShortStairsBothWaysAsync()
    {
        var lower = new HuntRoutePoint(-1197.062m, 23.18438m, 164.85210m);
        var upper = lower with { Z = 176.9493m };
        var stairs = new HuntRoutePoint(-1191.990m, 33.45474m, 171.34320m);
        var clock = new Clock();
        var game = MaintenanceGame();
        game.World = game.World with { Position = Position(lower), OnTaxi = false };
        var service = new MaintenanceFake(game) { Supplies = Supplies(0, 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(10, 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var planner = new FakeHuntNavigation
        {
            Near = (_, _, _) => null,
            MaintenanceLeg = (from, to, _) => new CoordinateRoute(from.MapId, from.Point, [stairs, to], 41) { DetailedGround = true }
        };
        var taxi = new TaxiFake(game, true);
        var merchant = Merchant(3488, upper.X) with { Position = upper };
        var logger = new InMemoryAppLogger();
        var controller = new HuntController(Settings with { Maintenance = new() { CleanupNpc = merchant } }, game,
            logger, [], [], clock, planner, service, taxi: taxi);

        await controller.TickAsync(default);
        Check(game.Moves.Any(move => move.Route.Points.SequenceEqual([stairs, upper])),
            "同 XY 不同楼层，普通网格不通时须走细网格楼梯。");
        await TickUntilAsync(controller, clock, () => game.World.Position.Point == lower && service.Work.Count == 1);
        Check(taxi.Tickets.Count == 0 && game.Moves.Count == 2 && game.Moves[1].Route.Points.SequenceEqual([stairs, lower]) &&
            game.Moves.All(move => move.CornerReachOverride?.Invoke(0) == .90m), "短距离整备往返应双向走楼梯，保持转角精度且不购票。");
        var planned = logger.Entries.Where(entry => entry.EventName == "hunt.navigation.point_planned").ToArray();
        Check(planned.Length == 2 && planned.All(entry => entry.Fields.GetValueOrDefault("detailedGround") is true),
            "整备去程和返程日志都应标明已生成细网格路线。");
    }

    internal static void TaxiComparisonUsesGateAndBothWalkingLegs()
    {
        var camp = TaxiStation.Catalog.Single(point => point.EntryId == 10378);
        var bluff = TaxiStation.Catalog.Single(point => point.EntryId == 2995);
        var start = Position(camp.Master with { X = camp.Master.X + 15 });
        var end = bluff.Landing with { Y = bluff.Landing.Y - 7, Z = bluff.Landing.Z - 12 };
        var legs = new List<(HuntRoutePoint From, HuntRoutePoint To)>();
        double? stairs = 37;
        var planner = new FakeHuntNavigation
        {
            Near = (from, to, _) =>
            {
                legs.Add((from.Point, to));
                return (from.Point, to) switch
                {
                    var leg when leg == (start.Point, camp.Master) => new(from.MapId, from.Point, [to], 16),
                    var leg when leg == (bluff.Landing, end) && stairs is { } length => new(from.MapId, from.Point, [to], length),
                    _ => null
                };
            }
        };
        var ground = new CoordinateRoute(start.MapId, start.Point, [end], 3000);
        var obstacles = HuntMonsterObstacles.Empty;
        Check(Choose(10000) is null, "可步行时应使用配置的水平距离门槛。");
        Check(Choose(800) is { From.EntryId: 10378, To.EntryId: 2995 } && legs.Contains((start.Point, camp.Master)) &&
            !legs.Contains((bluff.Landing, end)), "飞行前只检查去起飞点的路径。");
        stairs = null;
        Check(Choose(800)?.To == bluff, "楼层路线留到落地后规划。");
        stairs = 2600;
        Check(Choose(800) is { From.EntryId: 10378, To.EntryId: 2995 }, "落地后绕路较长但可达时仍应乘机。");

        PointTaxiRoute? Choose(int threshold) => PointTaxiRoute.Choose(planner, start, end, RouteArrival.Ground(2.75),
            threshold, ground, obstacles, default, out _);
    }

    internal static void TaxiHorizontalThreshold()
    {
        var start = Position(new(-711.48m, -515.48m, 25.83471m));
        var goal = new HuntRoutePoint(-649.7915m, -541.0112m, 29.57m);
        var from = TaxiStation.Catalog.Single(s => s.EntryId == 10378) with
            { Master = start.Point, ChineseName = "", EnglishName = "" };
        var to = TaxiStation.Catalog.Single(s => s.EntryId == 2995);
        var nav = new FakeHuntNavigation { Taxis = new NamedStations([from, to]) };
        bool Walk(HuntRoutePoint end, bool reachable = true)
        {
            var plan = PointTaxiRoute.Choose(nav, start, end, RouteArrival.Ground(2), 800,
                reachable ? new CoordinateRoute(start.MapId, start.Point, [end], 1500) : null,
                HuntMonsterObstacles.Empty, default, out var reason, purpose: "free_start");
            Check(plan?.To == to || reason == "within_threshold", "只允许短途步行或选中跨站航班。");
            return plan is null;
        }
        Check(Walk(goal), "客户起点约67码，附近站点缺名也应先步行。");
        Check(!Walk(goal, false), "短途无地面路线时允许乘机。");
        Check(Walk(start.Point with { X = start.Point.X + 799.99m, Z = 900 }), "高度和绕路长度不影响水平距离。");
        Check(!Walk(start.Point with { X = start.Point.X + 800 }), "恰好800码仍可乘机。");
    }

    internal static void TaxiCanReachDestinationWhenNoGroundRouteExists()
    {
        var camp = TaxiStation.Catalog.Single(point => point.EntryId == 10378);
        var bluff = TaxiStation.Catalog.Single(point => point.EntryId == 2995);
        var start = Position(camp.Master with { X = camp.Master.X + 15 });
        var goal = bluff.Landing with { Y = bluff.Landing.Y - 7, Z = bluff.Landing.Z - 12 };
        var landingOpen = true;
        var planner = new FakeHuntNavigation
        {
            Near = (from, to, _) =>
                (from.Point, to) == (start.Point, camp.Master) ||
                landingOpen && (from.Point, to) == (bluff.Landing, goal)
                    ? new(from.MapId, from.Point, [to], 1500)
                    : null
        };

        CoordinateRoute ground = new(start.MapId, start.Point, [goal], 2800);
        Check(Choose(ground) is { From.EntryId: 10378, To.EntryId: 2995 }, "超过门槛且接驳可达时，即使步行更快也应乘机。");
        Check(Choose(null) is { From.EntryId: 10378, To.EntryId: 2995 },
            "步行没有可走路线时，应接受起飞和落地两段已验证的航线。");
        landingOpen = false;
        Check(Choose(null)?.To == bluff, "落地前不预判下楼路径。");

        decimal stationOffset = 2;
        planner.Near = (from, to, _) =>
            (from.Point, to) == (start.Point, camp.Master)
                ? new(from.MapId, from.Point, [to with { X = to.X + stationOffset }], 15)
                : (from.Point, to) == (bluff.Landing, goal)
                    ? new(from.MapId, from.Point, [to with { Z = to.Z + 3 }], 20)
                    : null;
        var highGoal = RouteArrival.Coordinate(false) with { Radius = 4 };
        Check(WithLimit(highGoal) is not null && WithLimit(RouteArrival.Auctioneer) is not null,
            "目的地高度不影响起飞。");
        stationOffset = 3;
        Check(WithLimit(highGoal) is null, "放宽目标半径不能放宽起飞点半径。");

        PointTaxiRoute? WithLimit(RouteArrival limit) => PointTaxiRoute.Choose(planner, start, goal, limit,
            800, null, HuntMonsterObstacles.Empty, default, out _);

        PointTaxiRoute? Choose(CoordinateRoute? walk) => PointTaxiRoute.Choose(planner, start, goal, RouteArrival.Ground(2.75),
            800, walk, HuntMonsterObstacles.Empty, default, out _);
    }

    internal static async Task TaxiLogsUnreachableLandingLegAsync()
    {
        var from = TaxiStation.Catalog.Single(station => station.EntryId == 12616);
        var to = TaxiStation.Catalog.Single(station => station.EntryId == 3310);
        var game = new Fake { World = FrameWorld() with { Position = Position(from.Master), OnTaxi = false } };
        var destination = to.Landing with { Y = to.Landing.Y - 100, Z = to.Landing.Z - 25 };
        var taxi = new TaxiFake(game, available: true);
        var logger = new InMemoryAppLogger();
        var travel = new TaxiTravel(game, taxi, new FakeHuntNavigation { Near = (_, _, _) => null }, logger, new Clock(), 800);

        var result = await travel.TryTravelAsync("coordinate_navigation", game.World, destination, RouteArrival.Coordinate(false), null,
            HuntMonsterObstacles.Empty, (_, _) => Task.FromResult(true),
            (_, _, _) => throw new InvalidOperationException("Already standing at the departure station."), default);

        Check(result == HuntMove.Interrupted && taxi.Tickets.Single() == (from.EntryId, to.EntryId) &&
            logger.Entries.Any(entry => entry.EventName == "hunt.travel.taxi_submitted"),
            "站在飞行师旁，未规划落地路线也应提交一次机票。");
    }

    internal static void TaxiLayoutComesFromVerifiedInstructions()
    {
        var flags = new Dictionary<uint, byte[]>
        {
            [0x1E4EC6B] = Convert.FromHexString("4885C07412F780581E0000000010007406400FB6C7EB0232C0"),
            [0x2773DF6] = Convert.FromHexString("F783041D000000200000741A488BD6488BCBE8F3")
        };
        byte[] Read(uint rva, int count) => flags[rva][..count];
        var layout = WowTaxiLayout.Resolve(Read);
        Check(layout == new WowTaxiLayout(0x1E58, 0x00100000, 0x1D04, 0x2000), "飞行和管理员的标志须从验证通过的指令解析。");
        flags[0x1E4EC6B][0] ^= 1;
        try { WowTaxiLayout.Resolve(Read); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("飞行指令不匹配时不得沿用旧字段。");
    }

    private sealed class TaxiFake(Fake game, bool available, bool useStationReach = false) : IHuntTaxiSession
    {
        public bool Available { get; set; } = available;
        public Action? OnAttempt { get; set; }
        public List<(uint From, uint To)> Tickets { get; } = [];
        public int Attempts { get; private set; }

        public Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
            Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token, ITaxiDirectory? directory = null)
        {
            Check(expected.Session == game.World.Session && (useStationReach
                ? RouteArrival.FlightMaster.Contains(game.World.Position.Point, from.Master)
                : game.World.Position.Point == from.Master), "从确认抵达的飞行管理员上机。");
            Attempts++;
            OnAttempt?.Invoke();
            if (Available)
            {
                submitted();
                Tickets.Add((from.EntryId, to.EntryId));
                game.World = game.World with { OnTaxi = true };
            }
            return Task.CompletedTask;
        }
    }
}
