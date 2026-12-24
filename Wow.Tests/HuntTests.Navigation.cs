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
            Mode = HuntMode.Path, HuntAreas = [new(new(1, Point2), 5), new(new(1, Point3), 5)]
        });
        var enemy = FreeMonster("巡逻中出现的怪", 15, 7);
        game.OnMove = () => game.Monsters = new(Scope, [enemy]);
        await bot.TickAsync(default);
        Check(planDestinations.SequenceEqual([Point2]) && game.Moves.Single() is { PreciseNavigation: true } interrupted &&
            interrupted.Route.Points.SequenceEqual([corner, Point2]) && game.World.Position.Point == Point2 && game.Inputs.Count == 0,
            "途中遇怪不中断。");

        game.OnMove = null;
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(planDestinations.SequenceEqual([Point2, Point3]) &&
            game.Moves.All(move => move.PreciseNavigation) && game.World.Position.Point == Point3,
            "到达后按顺序规划下一点。");

        game = new Fake();
        nav = new FakeHuntNavigation { Start = (_, _) => null };
        bot = FreeBot(game, new Clock(), nav, Settings with
        {
            Mode = HuntMode.Path, HuntAreas = [new(new(1, Point2), 5)]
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
            var from = first;
            var goal = Start;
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
            Check(plans.SequenceEqual(new[] { (from, goal) }) &&
                bot.State == HuntState.Acquire, "到达中心后恢复挂机，不走复活路线。");
        }
    }

    internal static async Task ReviveReturnWalksEntirePlannedRouteAsync()
    {
        var game = new Fake();
        var clock = new Clock();
        var corner = new HuntRoutePoint(0, 30, 0);
        var farCorner = new HuntRoutePoint(1600, 30, 0);
        var first = new HuntRoutePoint(3050, 0, 0);
        var next = new HuntRoutePoint(3200, 0, 0);
        var nav = new FakeHuntNavigation
        {
            Near = (position, goal, _) => goal == first
                ? GroundRoute(position, goal, 3080) with { Waypoints = [corner, farCorner, goal] }
                : GroundRoute(position, goal)
        };
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Stationary, StationaryCenter = new(Scope.Map, first),
            ReviveRoute = new() { MapId = Scope.Map, Points = [first, next] }
        });
        await ObserveRevivalAsync(bot, game, Start);
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            clock.Advance(90_000);
            Check(await keepMoving(game.World, token), "连续走向同一个回程点时，经过原先的 25 秒也继续走。");
            game.World = game.World with { Position = Position(request.Route.Points[^1]) };
            return HuntMove.Arrived;
        };
        await bot.TickAsync(default);

        Check(nav.StartCalls == 1 && game.Moves.Count == 1 && game.Moves[0].PreciseNavigation &&
            game.Moves[0].Route.Points.SequenceEqual([corner, farCorner, first]) &&
            game.World.Position.Point == first && bot.State == HuntState.Acquire,
            "超过三千码的回程首点只规划一次，完整走过全部绕墙航点。");
        await bot.TickAsync(default);
        Check(nav.StartCalls == 1 && game.World.Position.Point == first && bot.State == HuntState.Acquire,
            "到达打怪点后不再跟随录制路径。");
    }

    internal static async Task ReviveReturnRecoversOrSkipsBlockedWaypointAsync()
    {
        var first = new HuntRoutePoint(40, 0, 0);
        var second = new HuntRoutePoint(58, 0, 0);
        var escape = new HuntRoutePoint(0, 3, 0);
        var landing = first with { X = 39.5m };
        var settings = Settings with
        {
            Mode = HuntMode.Path, HuntAreas = [new(new(1, first), 10), new(new(1, second), 12)],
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

    internal static async Task PointTravelSurvivesStepDeadlineAsync(bool stopDuringTravel)
    {
        var game = FreeGame();
        var clock = new StepDeadlineClock();
        var goal = new HuntRoutePoint(3200, 0, 0);
        var nav = new FakeHuntNavigation();
        var bot = new HuntController(Settings with
        {
            Mode = HuntMode.Free,
            FreeHunt = new() { Start = new(Scope.Map, goal) }
        }, game, NoOpAppLogger.Instance, [], [], clock, nav);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        game.MonsterRead = _ => game.World.Position.Point == goal
            ? Task.FromCanceled<HuntMonsters>(Stop())
            : Task.FromResult(game.Monsters);
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            clock.Advance(90_000);
            Check(!token.IsCancellationRequested && await keepMoving(game.World, token),
                "点对点走路跨过 45 秒仍继续。");
            if (stopDuringTravel)
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
            }
            game.World = game.World with { Position = Position(goal) };
            return HuntMove.Arrived;
        };
        await Cancelled(() => bot.RunAsync(() => true, stop.Token));
        Check(nav.StartCalls == 1 && game.Moves.Count == 1 && game.Moves[0].Route.Points.SequenceEqual([goal]) &&
            game.World.Position.Point == (stopDuringTravel ? Start : goal),
            "长路在真实挂机循环只执行一次，主动停止仍能取消正在走的路线。");

        CancellationToken Stop()
        {
            stop.Cancel();
            return stop.Token;
        }
    }

    internal static async Task PointTravelStopsAtSixMinutesAsync()
    {
        var game = FreeGame();
        var clock = new StepDeadlineClock();
        var bot = new HuntController(Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, new(3200, 0, 0)) }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ranUntilLimit = false;
        var expiredAtLimit = false;
        game.FollowMovement = (_, _, token) =>
        {
            clock.Advance(359_999);
            ranUntilLimit = !token.IsCancellationRequested;
            clock.Advance(1);
            expiredAtLimit = token.IsCancellationRequested;
            stop.Cancel();
            return Task.FromCanceled<HuntMove>(token);
        };
        await Cancelled(() => bot.RunAsync(() => true, stop.Token));
        Check(ranUntilLimit && expiredAtLimit, "固定点导航在六分钟到期前继续，恰好到期时取消。");
        Check(game.Moves.Count == 1, "主动停止后不开始新行程。");
    }

    private sealed class StepDeadlineClock : TimeProvider
    {
        private StepTimer? _step;
        private long _elapsed;

        public override DateTimeOffset GetUtcNow() => Now.AddMilliseconds(_elapsed);
        public override long GetTimestamp() => _elapsed;
        public override long TimestampFrequency => 1000;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            dueTime == TimeSpan.FromSeconds(45) ? _step = new(this, callback, state, dueTime) : base.CreateTimer(callback, state, dueTime, period);

        internal void Advance(long milliseconds)
        {
            _elapsed += milliseconds;
            (_step ?? throw new InvalidOperationException("挂机循环应启动 45 秒预算。")).Expire();
        }

        private sealed class StepTimer(StepDeadlineClock clock, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            private long _due = clock._elapsed + (long)dueTime.TotalMilliseconds;

            internal void Expire()
            {
                if (clock._elapsed >= _due) callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock._elapsed + (long)dueTime.TotalMilliseconds;
                return true;
            }
            public void Dispose() => _due = long.MaxValue;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static async Task ObserveRevivalAsync(HuntController bot, Fake game, HuntRoutePoint position)
    {
        game.World = game.World with { Life = HuntLife.Dead };
        await bot.TickAsync(default);
        game.World = game.World with { Life = HuntLife.Alive, Position = Position(position) };
    }

    internal static async Task MonsterDoesNotSpendRecoveryAsync()
    {
        var goal = new HuntRoutePoint(980, 0, 0);
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, goal) } };
        var game = FreeGame(FreeMonster("危险怪", 25, 100, aggressive: true));
        var clock = new Clock();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, clock, nav, settings);
        for (var i = 0; i < 4; i++)
        {
            await bot.TickAsync(default);
            clock.Advance(3100);
        }
        Check(nav.StartCalls > 0 && nav.RecoveryCalls == 0 && game.Moves.Count == 0,
            "危险圈挡路时不能执行忽略怪物算出的路线，也不能消耗地形脱困。");
        game.Monsters = new(Scope, []);
        nav.Start = (_, _) => null;
        for (var i = 0; i < 3; i++)
        {
            await bot.TickAsync(default);
            clock.Advance(3100);
        }
        Check(nav.RecoveryCalls == 3, "怪物离开后仍有完整的地形脱困次数。");
        nav.Start = (position, target) => GroundRoute(position, target);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == goal, "怪物离开后原路可走。");
    }

    internal static void BlockMemoryLifetime()
    {
        var memory = new HuntBlockMemory();
        var goal = new HuntRoutePoint(80, 0, 0);
        var empty = HuntMonsterObstacles.Empty;
        void Block()
        {
            for (var i = 1; i <= 3; i++)
                Check(memory.Record(Start, goal, goal, Now) == i, "卡点应按实际受阻次数累计。");
        }
        Block();
        var obstacles = memory.Apply(empty, Now);
        Check(!memory.CoolingDown(new(0, 0, 5), Now), "同一水平坐标的其他楼层不受冷却影响。");
        Check(memory.Apply(empty, Now.AddSeconds(59)).Blocks(Start, goal), "到期前仍要避开原地。");
        Check(obstacles.Blocks(Start, goal) && !obstacles.Blocks(Start, new HuntRoutePoint(-5, 0, 0)) &&
            !obstacles.Blocks(Start with { Z = 5 }, goal with { Z = 5 }) && !obstacles.CoversDanger(Start) &&
            !empty.Blocks(Start, goal), "临时圈只挡同层前路，允许退回，不污染怪物快照。");
        memory.ObserveWalk(new(-11, 0, 0));
        memory.ObserveWalk(Start);
        Check(memory.Apply(empty, Now).Blocks(Start, goal), "短暂离开又折返不能重置。");
        memory.ObserveWalk(new(-10, 0, 0));
        memory.ObserveWalk(new(-13, 0, 0));
        Check(!memory.Apply(empty, Now).Blocks(Start, goal), "正常绕路持续远离卡点时应解除限制。");
        Block();
        memory.Arrived(goal);
        Check(memory.Apply(empty, Now) == empty, "到达应清除本次卡点。");
        Block();
        memory.Clear();
        Check(memory.Apply(empty, Now) == empty, "会话切换不能沿用卡点。");
        Check(memory.Record(Start, goal, null, Now) == 1 && memory.Record(new(2, 0, 0), goal, goal, Now) == 2 &&
            memory.Record(Start, goal, null, Now) == 3 && memory.Record(Start, goal, null, Now) > 3,
            "无路和走不通交替出现时共用次数。");
        Check(memory.Apply(empty, Now) == empty, "单纯算不出路线不能生成禁行圈。");
    }

    internal static async Task RememberRepeatedBlockAsync()
    {
        var goal = new HuntRoutePoint(980, 0, 0);
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, goal) } };
        var game = FreeGame();
        var clock = new Clock();
        var directions = new List<HuntRoutePoint?>();
        var nav = new FakeHuntNavigation
        {
            Recover = (position, direction, _) =>
            {
                directions.Add(direction);
                return GroundRoute(position, position.Point with { Y = 3 });
            }
        };
        game.FollowMovement = (request, _, _) =>
        {
            var end = request.Route.Points[^1];
            if (end == goal)
            {
                game.World = game.World with { Position = Position(Start) };
                throw new RouteWalkBlockedException("blocked") { BlockedWaypoint = goal };
            }
            game.World = game.World with { Position = Position(end) };
            return Task.FromResult(HuntMove.Arrived);
        };
        var bot = FreeBot(game, clock, nav, settings);
        for (var i = 0; i < 9; i++)
        {
            await bot.TickAsync(default);
            clock.Advance(3100);
        }
        Check(nav.RecoveryCalls == 3 && game.Moves.Count <= 7, "成功规划后反复撞回原点，三次短步后应停止重复撞墙。");
        Check(directions is [{ Y: > 0 }, { Y: < 0 }, { X: < 0 }], "连续受阻依次优先向两侧和后方寻找安全落脚点。");
        clock.Advance(61000);
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(game.World.Position.Point == goal, "临时避让到期后原路应重新可走。");
    }

    internal static async Task RepeatedCollisionAlternatesSidesAsync()
    {
        foreach (var firstRight in new[] { true, false })
        {
            var goal = new HuntRoutePoint(980, 0, 0);
            var settings = Settings with { Mode = HuntMode.Free, SmoothNavigation = true, FreeHunt = new() { Start = new(Scope.Map, goal) } };
            var game = FreeGame();
            var clock = new Clock();
            var nav = new FakeHuntNavigation
            {
                Start = (from, to) => GroundRoute(from, to) with { SmoothGround = SmoothExecutionTests.OpenFloor }
            };
            nav.RecoverSide = (position, _, _) =>
            {
                // Either side can be the only safe one on the first attempt.
                var right = nav.SideStepPreferences.Count == 1 ? firstRight : !nav.SideStepPreferences[^1];
                return GroundRoute(position, position.Point with { Y = right ? -2m : 2m });
            };
            game.FollowMovement = (request, _, _) =>
            {
                var end = request.Route.Points[^1];
                if (end == goal)
                {
                    game.World = game.World with { Position = Position(Start) };
                    throw new RouteWalkBlockedException("blocked") { BlockedWaypoint = goal };
                }
                game.World = game.World with { Position = Position(end) };
                return Task.FromResult(HuntMove.Arrived);
            };
            var bot = FreeBot(game, clock, nav, settings);
            for (var i = 0; i < 2; i++)
            {
                await bot.TickAsync(default);
                clock.Advance(3100);
            }
            Check(nav.SideStepPreferences.SequenceEqual([false, firstRight]),
                "再次撞回原点时优先尝试上次实际侧移的另一侧。");
        }
    }

    internal static async Task StationaryEscapeAsync()
    {
        var goal = new HuntRoutePoint(980, 0, 0);
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, goal) } };
        foreach (var (offset, outside, expected) in new[] { (1m, false, 0), (1m, true, 1), (.99m, false, 1), (0m, false, 1) })
        {
            var game = FreeGame();
            var clock = new Clock();
            var nav = new FakeHuntNavigation { Start = (_, _) => null, OutsideWalkableGround = outside };
            var bot = FreeBot(game, clock, nav, settings);
            var origin = game.World.Position.Point;
            for (var i = 0; i < 3; i++)
            {
                await bot.TickAsync(default);
                clock.Advance(3100);
            }
            Check(nav.RecoveryCalls == 3 && nav.EscapeCalls == 0, "先尝试三次短步恢复。");
            game.World = game.World with { Position = Position(origin with { Y = origin.Y + offset }) };
            await bot.TickAsync(default);
            Check(nav.EscapeCalls == expected, $"完整脱困次数错误，位移 {offset}，脱网 {outside}，次数 {nav.EscapeCalls}");
        }

        var interrupted = FreeGame();
        interrupted.MoveOutcome = HuntMove.Interrupted;
        var interruptedClock = new Clock();
        var interruptedNav = new FakeHuntNavigation
        {
            Start = (_, _) => null,
            Recover = (p, _, _) => GroundRoute(p, p.Point with { Y = p.Point.Y + 3 })
        };
        var interruptedBot = FreeBot(interrupted, interruptedClock, interruptedNav, settings);
        for (var i = 0; i < 4; i++)
        {
            await interruptedBot.TickAsync(default);
            interruptedNav.Recover = null;
            interruptedClock.Advance(3100);
        }
        Check(interrupted.Moves.Count == 1 && interruptedNav.EscapeCalls == 0, "动作中断不能算作原地恢复失败。");

        var walker = FreeGame();
        var time = new Clock();
        var planner = new FakeHuntNavigation { Start = (_, _) => null };
        var controller = FreeBot(walker, time, planner, settings);
        var first = walker.World.Position.Point;
        var middle = first with { Y = first.Y + 4 };
        var stuck = first with { Y = first.Y + 8 };
        await controller.TickAsync(default);
        walker.World = walker.World with { Position = Position(middle) };
        time.Advance(1000);
        await controller.TickAsync(default);
        walker.World = walker.World with { Position = Position(stuck) };
        time.Advance(61000);
        for (var i = 0; i < 4; i++)
        {
            await controller.TickAsync(default);
            time.Advance(3100);
        }
        Check(walker.World.Position.Point == middle, "原地三次失败后应先退回上一个轨迹点。");
        await controller.TickAsync(default);
        Check(walker.World.Position.Point == first && planner.EscapeCalls == 2, "仍无路时继续沿来路返回。");
        planner.Start = (position, target) => GroundRoute(position, target);
        time.Advance(3100);
        await controller.TickAsync(default);
        Check(walker.World.Position.Point == goal && planner.EscapeCalls == 2, "路线恢复后立即结束回退。");
    }

    internal static async Task FreeStartBoundsRecoveryAsync()
    {
        var goal = new HuntRoutePoint(980, 0, 0);
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, goal) } };
        var game = FreeGame();
        var clock = new Clock();
        var nav = new FakeHuntNavigation
        {
            Start = (_, _) => null,
            Recover = (position, _, _) => GroundRoute(position, position.Point with { Y = position.Point.Y + 2 })
        };
        var bot = FreeBot(game, clock, nav, settings);
        for (var i = 0; i < 12; i++)
        {
            await bot.TickAsync(default);
            clock.Advance(3100);
        }
        Check(nav.RecoveryCalls <= 3 && game.Moves.Count <= 3 && nav.StartCalls > 3 && nav.EscapeCalls == 0 &&
            bot.State == HuntState.TravelToStart, "无路时限制脱困次数，保留目的地并继续重算。");
        nav.Start = (position, target) => GroundRoute(position, target);
        clock.Advance(15000);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == goal, "路线恢复后仍能到达挂机起点。");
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
            HuntAreas = [new(new(1, Point2), 10), new(new(1, Point3), 10)]
        });
        patrol.FollowMovement = (_, _, _) => throw new RouteWalkBlockedException("模拟行进受阻");
        await patrolBot.TickAsync(default);
        Check(patrol.Moves.Single().Route.Points.Single() == Point2 && navigation.RecoveryCalls == 1,
            "巡逻步实际被卡时尝试短步脱困。");
        for (var i = 0; i < 2; i++)
        {
            clock.Advance(3100);
            await patrolBot.TickAsync(default);
        }
        patrol.FollowMovement = null;
        await patrolBot.TickAsync(default);
        Check(patrol.World.Position.Point == Point3 && patrol.Moves.Count == 4, "没有安全退路时改试下一巡逻点。");

        clock = new Clock();
        var game = MaintenanceGame();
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
