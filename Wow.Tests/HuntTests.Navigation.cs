using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Diagnostics;
using Wow.Application.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task HuntNavigationRecoversFromBlockedStartAsync()
    {
        var goal = new HuntRoutePoint(60, 0, 0);
        var landing = new HuntRoutePoint(56, 0, 0);
        var escape = new HuntRoutePoint(0, 3, 0);
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(1, goal) } };
        var game = FreeGame();
        var nav = new FakeHuntNavigation
        {
            Start = (position, _) => position.Point == escape
                ? GroundRoute(position, landing) with { ProjectedGoal = landing }
                : null,
            Recover = (position, requested, tried) =>
            {
                Check(requested == goal && tried.Count == 0, "从实际位置找脱困点并保留原目的地用于重规划。");
                return GroundRoute(position, escape);
            }
        };
        var clock = new Clock();
        var bot = FreeBot(game, clock, nav, settings);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == escape && game.Moves.Single().PreciseNavigation && nav.StartCalls == 1,
            "起点无 A* 路线时先走经过验证的短段。");
        clock.Advance(3100);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == landing && nav.StartCalls == 2,
            "脱困后从新位置规划，接受原终点附近的可达替代点。");
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Explore && game.Moves.Count == 3, "到替代终点后正常探索。");

        game = FreeGame();
        clock = new Clock();
        nav = new FakeHuntNavigation
        {
            Start = (_, _) => null,
            Recover = (position, _, tried) => tried.Count == 0 ? GroundRoute(position, escape) : null
        };
        bot = FreeBot(game, clock, nav, settings);
        game.MoveOutcome = HuntMove.Blocked;
        await bot.TickAsync(default);
        Check(game.World.Position.Point == Start && game.Moves.Count == 1, "短段实际被卡时不算脱困成功。");
        await bot.TickAsync(default);
        Check(nav.RecoveryCalls == 1, "同一帧不连续发送脱困指令。");
        for (var attempts = 0; attempts < 2; attempts++)
        {
            clock.Advance(3100);
            await bot.TickAsync(default);
        }
        await bot.TickAsync(default);
        Check(nav.StartCalls == 3 && game.Moves.Count == 2 && bot.State == HuntState.Explore &&
            game.World.Position.Point != Start, "原目标多次失败后改在当前位置附近挂机。");
    }

    internal static async Task GhostReachesCorpseFromProjectedGoalAsync()
    {
        var corpse = Position(Point3);
        var escape = new HuntRoutePoint(3, 0, 0);
        var landing = new HuntRoutePoint(25, 10, 0);
        var game = new Fake { World = FrameWorld() with { Life = HuntLife.Ghost, Corpse = corpse } };
        var nav = new FakeHuntNavigation
        {
            Near = (position, target, reach) => position.Point == escape && target == corpse.Point && reach == 5
                ? GroundRoute(position, landing) with { ProjectedGoal = landing }
                : null,
            Recover = (position, _, _) => GroundRoute(position, escape)
        };
        var clock = new Clock();
        var bot = FreeBot(game, clock, nav);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == escape && game.Inputs.Count == 0, "鬼魂离开卡点后才重算可达的尸体周边。");
        clock.Advance(4100);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == landing && game.Inputs.Count == 0, "先走到尸体附近的落脚点。");
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.ReclaimCorpse]), "以实际可复活距离继续点击。");
    }

    internal static async Task HuntingContinuesAfterBlockedPatrolAndMerchantAsync()
    {
        var clock = new Clock();
        var patrol = new Fake();
        var navigation = new FakeHuntNavigation();
        var patrolBot = FreeBot(patrol, clock, navigation, Settings with
        {
            Mode = HuntMode.Path,
            HuntRoute = new() { MapId = Scope.Map, Points = [Point2, Point3] }
        });
        patrol.FollowMovement = (_, _, _) => throw new RouteWalkBlockedException("模拟行进受阻");
        await patrolBot.TickAsync(default);
        Check(patrol.Moves.Single().Route.Points.Single() == Point2 && navigation.RecoveryCalls == 1,
            "巡逻步实际被卡时尝试短步脱困。");
        patrol.FollowMovement = null;
        await patrolBot.TickAsync(default);
        Check(patrol.World.Position.Point == Point3 && patrol.Moves.Count == 2, "没有安全退路时改试下一巡逻点。");

        clock = new Clock();
        var game = new Fake();
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 4, arrows: 2000) };
        navigation = new FakeHuntNavigation { Start = (_, _) => null };
        var vendor = Merchant(3488, 60);
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = vendor } },
            game, NoOpAppLogger.Instance, [], [], clock, navigation, service);
        var enemy = FreeMonster("可用怪物", 15, 5);
        game.Monsters = new(Scope, [enemy]);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && navigation.StartCalls == 0,
            "正式库存显示仍有空格时继续选择怪物。");
        game.Monsters = new(Scope, []);
        service.Supplies = Supplies(free: 0, arrows: 2000);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            clock.Advance(3100);
            await bot.TickAsync(default);
        }
        Check(navigation.StartCalls == 3 && service.Events.Count == 0 && game.Moves.Count == 0,
            "商人一直不可达时暂缓整备，避免开启未经到达确认的交易。");
        game.Monsters = new(Scope, [enemy]);
        clock.Advance(3100);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemy]) && navigation.StartCalls == 3,
            "商人退避期间继续挂机。");
    }
}
