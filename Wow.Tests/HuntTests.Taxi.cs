using System.Text.Json;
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

        MaintenanceTaxiRoute? Choose(int threshold) => MaintenanceTaxiRoute.Choose(planner, start, end, 2.75m,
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

        public Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
            Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token)
        {
            Check(expected.Session == game.World.Session && game.World.Position.Point == from.Master, "从确认抵达的飞行管理员上机。");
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
