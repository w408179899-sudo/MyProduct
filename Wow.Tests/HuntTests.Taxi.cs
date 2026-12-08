using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void MaintenanceTaxiDefaults()
    {
        var old = JsonSerializer.Deserialize<MaintenanceSettings>("{}")!.Normalize();
        Check(old.TaxiDistanceThreshold == 800, "旧整备配置应默认在 800 码开始比较航线。");
        var custom = JsonSerializer.Deserialize<MaintenanceSettings>("{\"TaxiDistanceThreshold\":1200}")!.Normalize();
        Check(custom.TaxiDistanceThreshold == 1200, "整备配置应保留用户设置的飞行比较距离。");
    }

    internal static async Task MaintenanceTaxiRoundTripAsync(bool available)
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
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = merchant } }, game,
            NoOpAppLogger.Instance, [], [], clock, planner, service, taxi: taxi);

        await TickUntilAsync(bot, clock, () => available ? taxi.Tickets.Count == 1 : service.Work.Count == 1);
        if (available)
        {
            Check(taxi.Tickets.Single() == (origin.EntryId, target.EntryId), "应走到起飞管理员并飞往靠近商人的航点。");
            game.World = game.World with { OnTaxi = null };
            await bot.TickAsync(default);
            Check(taxi.Tickets.Count == 1 && service.Events.Count == 0, "购票后的短读不能重复提交或开始整备。");
            game.World = game.World with { OnTaxi = true };
            await bot.TickAsync(default);
            SetDown(target);
            await TickUntilAsync(bot, clock, () => taxi.Tickets.Count == 2);
            Check(service.Work.Count == 1 && taxi.Tickets[^1] == (target.EntryId, origin.EntryId), "到达商人整备后应按反方向飞回。");
            await bot.TickAsync(default);
            SetDown(origin);
        }
        await TickUntilAsync(bot, clock, () => game.World.Position.Point == home && service.Work.Count == 1);
        Check(taxi.Tickets.Count == (available ? 2 : 0), "确认每一程最多提交一次，航点不可用时完成地面往返。");
        Check(service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]), "商人服务只执行一次。");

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

    internal static async Task TaxiStopsAtBlockedPanelAsync()
    {
        var fixture = new TaxiBoardingFixture();
        fixture.ObserveWindow = window => window with { Blocked = window.MapOpen };

        await fixture.BoardAsync();

        Check(fixture.ServiceClicks == 1 && fixture.TicketClicks == 0 && fixture.Submissions == 0 &&
            fixture.Failures.Contains("window_blocked", StringComparison.Ordinal),
            "航线图上的阻挡窗口必须阻止购票，并记录具体原因。" + fixture.Failures);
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

        internal TaxiButton Destination { get; } = new(3, new(314, 349, 15, 15));
        internal Stopwatch ServiceClick { get; } = new();
        internal Func<TaxiWindow, TaxiWindow> ObserveWindow { get; set; } = window => window;
        internal int ServiceClicks { get; private set; }
        internal int TicketClicks { get; private set; }
        internal int Submissions { get; private set; }
        internal string Failures => string.Join(", ", _log.Entries
            .Where(entry => entry.EventName == "hunt.maintenance.taxi_unavailable")
            .Select(entry => entry.Fields["reason"]));

        internal TaxiBoardingFixture()
        {
            _input.OnMouseMove = (x, y) => _cursor.Offset(x, y);
            _input.OnLeftDown = () =>
            {
                if (!ServiceClick.IsRunning && _service.Bounds.Contains(_cursor))
                {
                    ServiceClicks++;
                    ServiceClick.Start();
                }
                else if (ServiceClick.IsRunning && Destination.Bounds.Contains(_cursor)) TicketClicks++;
                else throw new InvalidOperationException("飞行流程点击了意料之外的位置。");
            };
        }

        internal async Task BoardAsync()
        {
            var reader = new FakeReader
            {
                World = FrameWorld() with { Position = Position(_from.Master), OnTaxi = false },
                TaxiInteractionRead = () => new(Scope, true, false, _from.Master, _npc, _npc, _from.EntryId, _from.Master, "F"),
                TaxiWindowRead = ReadWindow
            };
            using var provider = new WowSkillSnapshotProvider(reader, _log);
            var game = new DmaHuntSession(provider, _input, _input, logger: _log);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await game.TryBoardTaxiAsync(reader.World, _from, _to, (_, _) => Task.FromResult(true),
                () => Submissions++, limit.Token);
        }

        private TaxiWindow ReadWindow()
        {
            var map = ServiceClick.IsRunning;
            var gossip = !map && _input.Keys.Contains("F");
            var atOrigin = map && _origin.Bounds.Contains(_cursor);
            var atDestination = map && Destination.Bounds.Contains(_cursor);
            return ObserveWindow(new(Scope, new CursorSnapshot(_cursor, new(0, 0, 1280, 720)), false,
                gossip, gossip ? _service : null, map, map ? [_origin, Destination] : [],
                atOrigin ? _from.ChineseName : atDestination ? _to.ChineseName : "",
                atOrigin ? "你在这里" : atDestination ? "4|A:coin-silver:14:14:2:0|a 77|A:coin-copper:14:14:2:0|a" : ""));
        }
    }

    private sealed partial class FakeReader : IWowTaxiObservationSource, IWowWalletObservationSource
    {
        internal Func<TaxiInteraction>? TaxiInteractionRead;
        internal Func<TaxiWindow>? TaxiWindowRead;

        public SkillObservation<TaxiInteraction> ObserveTaxiInteraction(SkillGameSession session, CancellationToken token) =>
            new(TaxiInteractionRead!(), true);

        public SkillObservation<TaxiWindow> ObserveTaxiWindow(SkillGameSession session, CancellationToken token) =>
            new(TaxiWindowRead!(), true);

        public SkillObservation<MerchantWallet> ObserveWallet(SkillGameSession session, CancellationToken token) =>
            new(new(session, 500), true);
    }

    internal static async Task FreeHuntStartupUsesTaxiAsync()
    {
        var origin = TaxiStation.Catalog.Single(point => point.EntryId == 10378);
        var target = TaxiStation.Catalog.Single(point => point.EntryId == 2995);
        var away = origin.Master with { X = origin.Master.X + 60 };
        var home = target.Landing with { Y = target.Landing.Y - 7, Z = target.Landing.Z - 12 };
        var clock = new Clock();
        var game = FreeGame();
        game.World = game.World with { Position = Position(away), OnTaxi = false };
        game.WorldRead = _ => Task.FromResult(game.World with { Position = game.World.Position with { CapturedAt = clock.GetUtcNow() } });
        var planner = new FakeHuntNavigation
        {
            Near = (from, to, _) => new(from.MapId, from.Point, [to], PathRecordingBuffer.Distance(from.Point, to))
        };
        var taxi = new TaxiFake(game, true);
        var options = Settings with
        {
            Mode = HuntMode.Free, EnableLoot = false, FreeHunt = new() { Start = new(Scope.Map, home) }
        };
        var controller = new HuntController(options, game, NoOpAppLogger.Instance, [], [], clock, planner, taxi: taxi);

        await controller.TickAsync(default);
        Check(taxi.Tickets.SequenceEqual([(origin.EntryId, target.EntryId)]), "自由打怪启动前往远处挂机点应比较航线。");
        var departureWalks = game.Moves.Count;
        await controller.TickAsync(default);
        game.World = game.World with { OnTaxi = null };
        await controller.TickAsync(default);
        Check(game.Moves.Count == departureWalks && taxi.Tickets.Count == 1, "短读和飞行中不能提交第二张票或发送步行命令。");
        game.World = game.World with { OnTaxi = false, Position = Position(target.Landing) };
        await TickUntilAsync(controller, clock, () => game.World.Position.Point == home);
        Check(game.Moves[^1].Route.Points[^1] == home, "应按实际落点重算到原目的地的地面路线。");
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
            HuntRoute = new() { MapId = Scope.Map, Points = [away, home], Loop = false }
        };
        var controller = new HuntController(options, game, NoOpAppLogger.Instance, [], [], clock, planner, taxi: taxi);
        await controller.TickAsync(default);
        planned.Clear();
        game.Moves.Clear();
        game.World = game.World with { Position = Position(away) };

        await controller.TickAsync(default);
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
            Near = (from, to, _) => new(from.MapId, from.Point, [to], PathRecordingBuffer.Distance(from.Point, to))
        };
        var controller = new HuntController(Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, end) } },
            game, NoOpAppLogger.Instance, [], [], clock, planner, taxi: taxi);

        await TickUntilAsync(controller, clock, () => game.World.Position.Point == end);
        Check(taxi.Tickets.Count == 0 && taxi.Attempts == (shortTrip ? 0 : 1) && game.Moves[^1].Route.Points[^1] == end,
            "短程直接步行，长程的航线不可用时只尝试一次，再走到原目标。");
        game.World = game.World with { Position = Position(start) };
        await TickUntilAsync(controller, clock, () => game.World.Position.Point == end);
        Check(taxi.Attempts == (shortTrip ? 0 : 1), "进入挂机后的空闲回中心只走地面。");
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
        var arrived = await DmaMerchantSale.ApproachMerchantAsync(merchant, game, planner, game.World, default);
        Check(taxi.Attempts == 1 && taxi.Tickets.Count == 0 && arrived.Position.Point == destination &&
            game.Moves.Select(move => move.Route.Points[^1]).SequenceEqual([origin.Master, destination]),
            "手动整备应尝试合适的航线，无法购票时从实际位置走到原商人。");
    }

    private sealed partial class Fake : IHuntTaxiSession
    {
        internal IHuntTaxiSession? ManualTaxi;

        public Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
            Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token) =>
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
        var controller = new HuntController(Settings with { Maintenance = new() { CleanupNpc = merchant } }, game,
            NoOpAppLogger.Instance, [], [], clock, planner, service, taxi: taxi);

        await controller.TickAsync(default);
        Check(game.Moves.Any(move => move.Route.Points.SequenceEqual([stairs, upper])),
            "同 XY 不同楼层，普通网格不通时须走细网格楼梯。");
        await TickUntilAsync(controller, clock, () => game.World.Position.Point == lower && service.Work.Count == 1);
        Check(taxi.Tickets.Count == 0 && game.Moves.Count == 2 && game.Moves[1].Route.Points.SequenceEqual([stairs, lower]) &&
            game.Moves.All(move => move.CornerReachDistance == .45m), "短距离整备往返应双向走楼梯，保持转角精度且不购票。");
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
        Check(Choose(3000) is null && legs.Count == 0, "达到门槛但未超过时应保留地面路线。");
        Check(Choose(800) is { From.EntryId: 10378, To.EntryId: 2995 } && legs.Contains((start.Point, camp.Master)) &&
            legs.Contains((bluff.Landing, end)), "飞行前应确认去起飞点与下楼到目的地的两段地面路径。");
        stairs = null;
        Check(Choose(800) is null, "落点到指定楼层不通时不得选这条航线。");
        stairs = 2600;
        Check(Choose(800) is null, "绕路过长且不能节时的航线应被放弃。");

        PointTaxiRoute? Choose(int threshold) => PointTaxiRoute.Choose(planner, start, end, 2.75m,
            threshold, ground, obstacles, default);
    }

    internal static void TaxiLayoutComesFromVerifiedInstructions()
    {
        var flags = new Dictionary<uint, byte[]>
        {
            [0x1DE03CB] = Convert.FromHexString("4885C07412F780581E0000000010007406400FB6C7EB0232C0"),
            [0x26FC776] = Convert.FromHexString("F783041D000000200000741A488BD6488BCBE8E3")
        };
        byte[] Read(uint rva, int count) => flags[rva][..count];
        var layout = WowTaxiLayout.Resolve(Read);
        Check(layout == new WowTaxiLayout(0x1E58, 0x00100000, 0x1D04, 0x2000), "飞行和管理员的标志须从验证通过的指令解析。");
        flags[0x1DE03CB][0] ^= 1;
        try { WowTaxiLayout.Resolve(Read); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("飞行指令不匹配时不得沿用旧字段。");
    }

    private sealed class TaxiFake(Fake game, bool available) : IHuntTaxiSession
    {
        public List<(uint From, uint To)> Tickets { get; } = [];
        public int Attempts { get; private set; }

        public Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
            Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token)
        {
            Check(expected.Session == game.World.Session && game.World.Position.Point == from.Master, "从确认抵达的飞行管理员上机。");
            Attempts++;
            if (available)
            {
                submitted();
                Tickets.Add((from.EntryId, to.EntryId));
                game.World = game.World with { OnTaxi = true };
            }
            return Task.CompletedTask;
        }
    }
}
