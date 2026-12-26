using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Application.Hunting;
using Wow.Infrastructure.Diagnostics;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void DisconnectedCenterReplay()
    {
        if (Environment.GetEnvironmentVariable("WOW_ESCAPE_MAP") is not { } directory) return;
        var scope = Scope with { Map = 1 };
        var start = new HuntRoutePoint(4482.669m, -5955.902m, 100.5299m);
        var goal = new HuntRoutePoint(4701.036m, -6071.874m, 102.63m);
        var game = FreeGame();
        game.World = game.World with { Session = scope, Position = new(1, start, DateTimeOffset.UnixEpoch) };
        game.Monsters = new(scope, []);
        var clock = new Clock();
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "escape-mesh"));
        var root = Path.Combine(AppContext.BaseDirectory, "escape-logs", Guid.NewGuid().ToString("N"));
        using var log = new FileAppLogger(root);
        using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, log);
        Check(!nav.IsOutsideWalkableGround(game.World.Position, default), "应复现未判定脱网的起点。");
        var bot = new HuntController(Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = new(1, goal) }
        }, game, log, [], [], clock, nav);
        for (var i = 0; i < 15; i++)
        {
            clock.Advance(3500);
            bot.TickAsync(default).GetAwaiter().GetResult();
            Console.WriteLine($"tick {i} {game.World.Position.Point} moves={game.Moves.Count} {bot.State}");
            if (PathRecordingBuffer.Distance(game.World.Position.Point, goal) < 7) break;
        }
        var events = File.ReadLines(Path.Combine(root, "latest.log")).Select(FileLogCodec.Parse).Select(e => e.EventName).ToArray();
        Check(events.Contains("hunt.free.stationary_escape") && events.Contains("hunt.escape.step") &&
            events.Contains("hunt.escape.route") && PathRecordingBuffer.Distance(game.World.Position.Point, goal) < 7,
            $"应触发原地脱困并恢复回中心路线，日志 {root}");
    }

    internal static void EscapeMemory()
    {
        HuntRoutePoint a = new(0, 0, 1), b = new(5, 0, 1), c = new(5, 5, 1);
        var memory = new HuntEscape(c, [a, b, c]);
        Check(memory.Previous(c) == b, "应优先沿来路返回");
        memory.Observe(c, new(b, EscapeKind.Trail), c, true);
        Check(memory.Previous(c) is null && memory.Failed(c, b with { X = 5.5m }) && !memory.Failed(c, a)
            && !memory.Failed(c with { Z = 8 }, b), "失败方向仅限当前楼层的邻近扇区");
        memory.Observe(c, new(a, EscapeKind.Explore), a, false);
        Check(memory.Parent == c && memory.Visited(a with { X = .3m }), "以实际移动记录路径");
        memory.Observe(a, new(c, EscapeKind.Backtrack), c, false);
        Check(memory.Parent is null && memory.Visited(a) && !new HuntEscape(c, []).Visited(a), "回溯后保留死路，下一次不继承");
    }

    internal static void EscapeCorridor()
    {
        NavigationBundleTests.WithHuntPlatforms([(20, 40, 0, 40, 7), (0, 20, 19.5f, 20.5f, 7)], (directory, cache) =>
        {
            using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance);
            var start = new RoutePosition(34, new(-2, -20, 7), DateTimeOffset.UnixEpoch);
            var goal = new HuntRoutePoint(-30, -20, 7);
            var memory = new HuntEscape(start.Point, []);
            var step = nav.PlanEscape(start, goal, memory, HuntMonsterObstacles.Empty, default);
            Check(step is { Kind: EscapeKind.Exit, Exit: { X: < -19 } } && step.Point == step.Exit,
                $"应直达狭道另一端的有效落点 {step}");
            memory.Observe(start.Point, step!, step!.Point, false);
            var second = start with { Point = step.Point };
            var forward = nav.PlanEscape(second, goal, memory, HuntMonsterObstacles.Empty, default)!;
            memory.Observe(second.Point, forward, second.Point, true);
            var alternate = nav.PlanEscape(second, goal, memory, HuntMonsterObstacles.Empty, default);
            Check(alternate != null && !memory.Failed(second.Point, alternate.Point), "碰壁后须换方向");
        });
        NavigationBundleTests.WithHuntPlatforms([(20, 40, 0, 40, 7)], (directory, cache) =>
        {
            using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance);
            var start = new RoutePosition(34, new(-2, -20, 7), DateTimeOffset.UnixEpoch);
            var previous = new HuntRoutePoint(-2, -16, 8);
            var memory = new HuntEscape(start.Point, [previous, start.Point]);
            var trail = nav.PlanEscape(start, null, memory, HuntMonsterObstacles.Empty, default);
            Check(trail is { Kind: EscapeKind.Trail } && trail.Point == previous, "网格外应直接沿来路返回");
            memory.Observe(start.Point, trail!, start.Point, false);
            var exit = nav.PlanEscape(start, new(200, 200, 7), memory, HuntMonsterObstacles.Empty, default);
            Check(exit is { Kind: EscapeKind.Exit, Point.X: <= -20 } && exit.Point == exit.Exit &&
                PathRecordingBuffer.Distance(start.Point, exit.Point) <= 30, $"无位移后应跨缺口直达网格，后续路线可不通 {exit}");
            var far = start with { Point = new(12, -20, 7) };
            Check(nav.PlanEscape(far, null, new(far.Point, []), HuntMonsterObstacles.Empty, default) is null,
                "30 码内无落脚点时不能扩大范围或盲走");
            var back = new HuntEscape(start.Point, []);
            back.Observe(start.Point, new(far.Point, EscapeKind.Exit), far.Point, false);
            Check(nav.PlanEscape(far, null, back, HuntMonsterObstacles.Empty, default) is
                { Kind: EscapeKind.Backtrack } parent && parent.Point == start.Point, "没有其他落点时可按实际轨迹回溯");
        });
    }

    internal static void WaterEscapeReplay()
    {
        if (Environment.GetEnvironmentVariable("WOW_ESCAPE_MAP") is not { } directory) return;
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "escape-mesh"));
        using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance);
        var start = new RoutePosition(0, new(-5693.308m, -3495.146m, 297.3183m), DateTimeOffset.UnixEpoch);
        var previous = new HuntRoutePoint(-5696.509m, -3493.995m, 297.9913m);
        var goal = new HuntRoutePoint(-5802.661m, -3394.183m, 305.82m);
        var memory = new HuntEscape(start.Point, [previous, start.Point]);
        var trail = nav.PlanEscape(start, goal, memory, HuntMonsterObstacles.Empty, default);
        Check(trail is { Kind: EscapeKind.Trail } && trail.Point == previous, $"入水后优先原路返回 {trail}");
        memory.Observe(start.Point, trail!, start.Point, true);
        foreach (var attempt in new[] { memory, new HuntEscape(start.Point, []) })
        {
            var step = nav.PlanEscape(start, goal, attempt, HuntMonsterObstacles.Empty, default);
            Console.WriteLine($"water escape failedDirections={attempt.FailedDirections} step={step}");
            Check(step is { Kind: EscapeKind.Exit } && step.Point == step.Exit &&
                !attempt.Failed(start.Point, step.Point) && PathRecordingBuffer.Distance(start.Point, step.Point) <= 30,
                "入水退回失败或无历史轨迹时应找到 30 码内的可走落点");
        }
    }

    internal static void OutsideGroundReplay(bool withCenter)
    {
        if (Environment.GetEnvironmentVariable("WOW_ESCAPE_MAP") is not { } directory) return;
        var scope = Scope with { Map = 1 };
        var start = new HuntRoutePoint(-5132.096m, 109.5586m, 69.1401m);
        var center = new HuntRoutePoint(-5257.310m, 463.522m, 51.48m);
        var game = FreeGame();
        game.World = game.World with { Session = scope, Position = new(1, start, DateTimeOffset.UnixEpoch) };
        game.Monsters = new(scope, []);
        var clock = new Clock();
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "escape-mesh"));
        var root = Path.Combine(AppContext.BaseDirectory, "escape-logs", Guid.NewGuid().ToString("N"));
        using var log = new FileAppLogger(root);
        using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, log);
        Check(nav.IsOutsideWalkableGround(game.World.Position, default) &&
            nav.PlanStart(game.World.Position, center, default) is null, "应复现起点脱网");
        var bot = new HuntController(Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = withCenter ? new(1, center) : null }
        }, game, log, [], [], clock, nav);
        void VerifyLog()
        {
            var events = File.ReadLines(Path.Combine(root, "latest.log")).Select(FileLogCodec.Parse)
                .Where(e => e.EventName.StartsWith("hunt.escape.", StringComparison.Ordinal)).ToArray();
            bool Has(string name, string field) => events.Any(e => e.EventName == "hunt.escape." + name && e.Fields.ContainsKey(field));
            Check(events.Select(e => e.Fields["escapeId"]?.ToString()).Distinct().Count() == 1 &&
                events.First().EventName == "hunt.escape.begin" && events.Last().EventName == "hunt.escape.end" &&
                Has("plan", "candidates") && Has("move", "step") && Has("step", "moved") && Has("route", "length"),
                "R1 应能串联规划、发起移动、实际反馈和恢复");
            if (withCenter) Check(events.Any(e => e.EventName == "hunt.escape.step" &&
                e.Fields["result"]?.ToString() == "Blocked") && Has("plan", "failedHeading"),
                "R1 应能确认碰壁后避开原方向");
            else Check(events.Any(e => e.EventName == "hunt.escape.paused" &&
                e.Fields["reason"]?.ToString() == "casting" && e.Fields["stage"]?.ToString() == "move"),
                "施法中断应保留阶段和原因");
        }
        if (withCenter) game.MoveOutcome = HuntMove.Blocked;
        else game.OnMove = () =>
        {
            game.World = game.World with { PlayerCastingOrChanneling = true };
            game.OnMove = null;
        };
        for (var i = 0; i < 18; i++)
        {
            clock.Advance(3500);
            bot.TickAsync(default).GetAwaiter().GetResult();
            game.World = game.World with { PlayerCastingOrChanneling = false };
            var p = game.World.Position;
            Console.WriteLine($"tick {i} {p.Point} moves={game.Moves.Count} {bot.State}");
            if (!withCenter && game.Moves.Count >= 2 && !nav.IsOutsideWalkableGround(p, default) &&
                PathRecordingBuffer.Distance(start, p.Point) > 10)
            {
                VerifyLog();
                return;
            }
            if (PathRecordingBuffer.Distance(p.Point, center) < 7)
            {
                Check(game.Moves.Count >= 3 && PathRecordingBuffer.Distance(game.Moves[0].Route.Points.Single(),
                    game.Moves[1].Route.Points.Single()) > 2, "第一次撞墙后要换方向");
                VerifyLog();
                return;
            }
        }
        Check(false, "46级卡点未恢复正常回中心");
    }
}
