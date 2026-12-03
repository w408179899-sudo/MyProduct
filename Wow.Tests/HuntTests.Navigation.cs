using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Diagnostics;
using Wow.Application.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task PatrolUsesPlannedWaypointsAsync()
    {
        var game = new Fake();
        var clock = new Clock();
        var corner = new HuntRoutePoint(5, 9, 0);
        var planDestinations = new List<HuntRoutePoint>();
        var nav = new FakeHuntNavigation
        {
            Near = (position, goal, reach) =>
            {
                Check(reach == 1, "巡逻仍用配置的到点范围。");
                planDestinations.Add(goal);
                return GroundRoute(position, goal) with { Waypoints = [corner, goal] };
            }
        };
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Path, HuntRoute = new() { MapId = Scope.Map, Points = [Point2, Point3] }
        });
        var enemy = FreeMonster("巡逻中出现的怪", 15, 7);
        game.OnMove = () => game.Monsters = new(Scope, [enemy]);
        await bot.TickAsync(default);
        Check(planDestinations.SequenceEqual([Point2]) && game.Moves.Single() is { PreciseNavigation: true } interrupted &&
            interrupted.Route.Points.SequenceEqual([corner, Point2]) && game.World.Position.Point == Start,
            "先算巡逻航点，途中遇怪中断，保留当前巡逻路点。");

        game.OnMove = null;
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(planDestinations.SequenceEqual([Point2, Point2, Point3]) &&
            game.Moves.All(move => move.PreciseNavigation) && game.World.Position.Point == Point3,
            "中断后从当前位置重算同一个点，到达后按顺序规划下一点。");

        game = new Fake();
        nav = new FakeHuntNavigation { Start = (_, _) => null };
        bot = FreeBot(game, new Clock(), nav, Settings with
        {
            Mode = HuntMode.Path, HuntRoute = new() { MapId = Scope.Map, Points = [Point2] }
        });
        await bot.TickAsync(default);
        Check(nav.StartCalls == 1 && nav.RecoveryCalls == 1 && game.Moves.Count == 0,
            "巡逻 A* 无路且无可用脱困步时不发直走。");
    }

    internal static async Task ReturnHomeUsesPlannedWaypointsAsync()
    {
        foreach (var afterFight in new[] { false, true })
        {
            var game = FreeGame();
            var clock = new Clock();
            var home = game.World.Position.Point;
            var corner = new HuntRoutePoint(4, 8, 0);
            var landing = new HuntRoutePoint(.25m, 0, 0);
            var nav = new FakeHuntNavigation
            {
                Near = (position, goal, reach) =>
                {
                    Check(position.Point == Point2 && goal == home && reach == (afterFight ? 3 : 1),
                        "回原位从当前坐标规划，并使用对应的到点距离。");
                    return GroundRoute(position, landing) with { Waypoints = [corner, landing], ProjectedGoal = landing };
                }
            };
            var bot = FreeBot(game, clock, nav, Settings with
            {
                Mode = HuntMode.Stationary, EnableLoot = false, ReturnHomeDistance = 3,
                ReturnHomeAfterCombat = afterFight, ReturnHomeWhenIdle = !afterFight
            });
            await bot.TickAsync(default);
            Check(nav.StartCalls == 0 && game.Moves.Count == 0, "已经在原位，无需移动。");

            if (afterFight)
            {
                var enemy = FreeMonster("战后回原位", 15, 5);
                game.Monsters = new(Scope, [enemy]);
                await bot.TickAsync(default);
                ConfirmTarget(game, enemy);
                await bot.TickAsync(default);
                Check(game.Spells.Count == 1, "先确认战斗已开始。");
                game.World = game.World with { Target = game.World.Target with { Health = 0 } };
                game.Monsters = new(Scope, []);
            }

            game.World = game.World with { Position = Position(Point2) };
            await bot.TickAsync(default);
            Check(nav.StartCalls == 1 && game.Moves.Single() is { PreciseNavigation: true } move &&
                move.Route.Points.SequenceEqual([corner, landing]) && move.ReachDistance <= (afterFight ? 2.75m : .75m) &&
                game.World.Position.Point == landing, "空闲和战后回原位均沿 A* 航点走，投影终点仍在到点范围内。");
        }
    }

    internal static async Task ReviveReturnUsesAStarForRouteAndHomeAsync()
    {
        foreach (var useRecordedRoute in new[] { true, false })
        {
            var game = new Fake();
            var clock = new Clock();
            var first = new HuntRoutePoint(45, 0, 0);
            var next = new HuntRoutePoint(67, 0, 0);
            var corner = new HuntRoutePoint(18, 10, 0);
            var plans = new List<(HuntRoutePoint Start, HuntRoutePoint Goal)>();
            var nav = new FakeHuntNavigation
            {
                Near = (position, goal, _) =>
                {
                    plans.Add((position.Point, goal));
                    return GroundRoute(position, goal) with { Waypoints = goal == next ? [goal] : [corner, goal] };
                }
            };
            var from = useRecordedRoute ? Start : first;
            var goal = useRecordedRoute ? first : Start;
            var bot = FreeBot(game, clock, nav, Settings with
            {
                Mode = HuntMode.Stationary,
                ReviveRoute = useRecordedRoute ? new() { MapId = Scope.Map, Points = [first, next] } : new()
            });
            await bot.TickAsync(default);
            await ObserveRevivalAsync(bot, game, from);
            await bot.TickAsync(default);

            Check(plans.SequenceEqual([(from, goal)]) && game.Moves.Single() is { PreciseNavigation: true } walk &&
                walk.Route.Points.SequenceEqual([corner, goal]), "复活后从实际位置先规划绕墙，移动按全部 A* 航点执行。");
            await bot.TickAsync(default);
            Check(plans.SequenceEqual(useRecordedRoute ? [(from, goal), (goal, next)] : new[] { (from, goal) }) &&
                bot.State == HuntState.Acquire, "到达原路点后按配置顺序前进，到最后一点后恢复挂机。");
        }
    }

    internal static async Task ReviveReturnContinuesLongPlannedRouteAsync()
    {
        var game = new Fake();
        var clock = new Clock();
        var corner = new HuntRoutePoint(0, 30, 0);
        var farCorner = new HuntRoutePoint(160, 30, 0);
        var first = new HuntRoutePoint(305, 0, 0);
        var next = new HuntRoutePoint(320, 0, 0);
        var nav = new FakeHuntNavigation
        {
            Near = (position, goal, _) => goal == first
                ? GroundRoute(position, goal, 340) with { Waypoints = [corner, farCorner, goal] }
                : GroundRoute(position, goal)
        };
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Stationary,
            ReviveRoute = new() { MapId = Scope.Map, Points = [first, next] }
        });
        await ObserveRevivalAsync(bot, game, Start);
        for (var leg = 0; leg < 3; leg++)
        {
            await bot.TickAsync(default);
            clock.Advance(24_000);
        }

        Check(nav.StartCalls == 1 && game.Moves.Count == 3 && game.Moves.All(move => move.PreciseNavigation) &&
            game.Moves[0].Route.Points[0] == corner && game.Moves[1].Route.Points.Contains(farCorner) &&
            game.World.Position.Point == first && bot.State == HuntState.ReviveReturn,
            "跨多轮沿原 A* 航点续走，经过绕墙点，走到首个录制点前不推进路线。");
        await bot.TickAsync(default);
        Check(nav.StartCalls == 2 && game.World.Position.Point == next && bot.State == HuntState.Acquire,
            "确认首点到达后才计算下一路点。");
    }

    internal static async Task ReviveReturnRecoversOrSkipsBlockedWaypointAsync()
    {
        var first = new HuntRoutePoint(40, 0, 0);
        var second = new HuntRoutePoint(58, 0, 0);
        var escape = new HuntRoutePoint(0, 3, 0);
        var landing = first with { X = 39.5m };
        var settings = Settings with
        {
            Mode = HuntMode.Stationary,
            ReviveRoute = new() { MapId = Scope.Map, Points = [first, second] }
        };
        var game = new Fake { MoveOutcome = HuntMove.Blocked };
        var clock = new Clock();
        var nav = new FakeHuntNavigation
        {
            Near = (position, goal, _) => position.Point == escape && goal == first
                ? GroundRoute(position, landing) with { ProjectedGoal = landing }
                : GroundRoute(position, goal),
            Recover = (position, goal, _) => goal == first ? GroundRoute(position, escape) : null
        };
        var bot = FreeBot(game, clock, nav, settings);
        await ObserveRevivalAsync(bot, game, Start);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == escape && game.Moves.Count == 2 && game.Moves.All(move => move.PreciseNavigation),
            "移动遇阻时先走经 A* 导航验证的脱困短步。");
        clock.Advance(3100);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == landing && game.Moves[^1].ReachDistance <= .5m,
            "脱困后重算原路点，并验证同层落脚点在原路点的到达范围内。");
        await bot.TickAsync(default);
        Check(game.World.Position.Point == second && bot.State == HuntState.Acquire, "到达后继续剩余路线。");

        game = new Fake();
        clock = new Clock();
        nav = new FakeHuntNavigation
        {
            Near = (position, goal, _) => goal == first ? null : GroundRoute(position, goal)
        };
        bot = FreeBot(game, clock, nav, settings);
        await ObserveRevivalAsync(bot, game, Start);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 0 && nav.StartCalls == 1 && nav.RecoveryCalls == 1,
            "无路线时不直走，也不在同一时刻重试或跳过。");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            clock.Advance(3100);
            await bot.TickAsync(default);
        }
        await bot.TickAsync(default);
        Check(nav.StartCalls == 4 && game.Moves.Single() is { PreciseNavigation: true } move &&
            move.Route.Points.Single() == second && bot.State == HuntState.Acquire,
            "首点有界重试后试下一可达点，避免重复顶墙。");
    }

    internal static async Task ReviveReturnResumesAfterWalkingBudgetAsync()
    {
        var game = new Fake();
        var clock = new Clock();
        var first = new HuntRoutePoint(95, 0, 0);
        var movedTo = new HuntRoutePoint(12, 0, 0);
        var plannedFrom = new List<HuntRoutePoint>();
        var nav = new FakeHuntNavigation
        {
            Near = (position, goal, _) =>
            {
                plannedFrom.Add(position.Point);
                return GroundRoute(position, goal);
            }
        };
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Stationary,
            ReviveRoute = new() { MapId = Scope.Map, Points = [first] }
        });
        await ObserveRevivalAsync(bot, game, Start);
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            clock.Advance(24_000);
            Check(await keepMoving(game.World, token), "段内预算尚未用完时可以继续。");
            game.World = game.World with { Position = Position(movedTo) };
            clock.Advance(2000);
            Check(!await keepMoving(game.World, token), "长段应在挂机全局超时之前主动让出主循环。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReviveReturn && nav.RecoveryCalls == 0, "仍然有实际进展时保留原路点。");
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(plannedFrom.SequenceEqual([Start, movedTo]) && game.World.Position.Point == first && bot.State == HuntState.Acquire,
            "下一轮从实际落脚点接回原目标。");
    }

    private static async Task ObserveRevivalAsync(HuntController bot, Fake game, HuntRoutePoint position)
    {
        game.World = game.World with { Life = HuntLife.Dead };
        await bot.TickAsync(default);
        game.World = game.World with { Life = HuntLife.Alive, Position = Position(position) };
    }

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
        Check(bot.State == HuntState.Acquire && game.Moves.Count == 2 && nav.StartCalls == 2 && game.World.Position.Point == landing,
            "到达已验证的替代落脚点后停留搜怪，不重复走向原坐标。");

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
        Check(nav.StartCalls == 3 && game.Moves.Count == 1 && bot.State == HuntState.TravelToStart &&
            game.World.Position.Point == Start, "中心暂时不可达时等待重试，避免改走探索路线。");

        nav.Start = (position, target) => GroundRoute(position, target);
        clock.Advance(3100);
        await bot.TickAsync(default);
        Check(nav.StartCalls == 4 && game.Moves.Count == 2 && game.World.Position.Point == goal,
            "中心重新可达时，从当前位置继续回中心。");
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
