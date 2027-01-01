using Wow.Application.Hardware;
using Wow.Application.Input;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Diagnostics;
using Wow.Core.Hardware;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class RouteExecutionTests
{
    private static readonly HuntRoutePoint[] Points = [new(0, 0, 0), new(0, 30, 0), new(30, 30, 0)];

    internal static async Task DistinctStallsAsync()
    {
        var mine = new HuntRoutePoint(-4703.149m, -1123.367m, 507.5027m);
        var trainer = new HuntRoutePoint(-4639.534m, -1131.414m, 507.1609m);
        var goal = new HuntRoutePoint(-4647.56m, -1124.38m, 501.967m);
        var walk = new CoordinateRoute(0, mine, [goal], 340).ToWalkRequest();
        await Verify([mine, trainer], 2, true);
        await Verify([mine, mine with { X = mine.X + 3.5m }], 1, false);
        await Verify([mine, trainer, mine], 2, false);
        await Verify([.. Enumerable.Range(0, 5).Select(i => mine with { X = mine.X + i * 10 })], 4, false);

        async Task Verify(HuntRoutePoint[] stops, int expected, bool success)
        {
            var retries = 0;
            var done = false;
            try
            {
                await DmaRouteExecutor.ExecutePreparedRouteAsync(walk, (_, _) =>
                {
                    if (retries < stops.Length) throw new RouteWalkBlockedException("楼梯") { StoppedAt = stops[retries] };
                    return Task.CompletedTask;
                }, (error, _) =>
                {
                    Check(error.StoppedAt == stops[retries++], "本次停下的位置应跟随新的失败信息");
                    return Task.FromResult<RouteExecutionRequest?>(walk);
                }, default);
                done = true;
            }
            catch (RouteWalkBlockedException) when (!success) { }
            Check(retries == expected && done == success, "不同路段各自恢复，同一障碍、往返循环和持续失败有界停止");
        }
    }

    public static async Task CoordinateTravelRelocatesAtMostOnceAsync(bool stillBlocked)
    {
        var blocked = new HuntRoutePoint(-1700, 3111, 32.64m);
        var recoveredFrom = new HuntRoutePoint(-1703, 3110, 32.64m);
        var merchant = new HuntRoutePoint(-1701.76m, 3112.569m, 32.64m);
        var initial = new CoordinateRoute(1, new(-1706, 3109, 32.64m), [blocked, merchant], 8).ToWalkRequest();
        var replacement = new CoordinateRoute(1, recoveredFrom, [new(-1704, 3113, 32.64m), merchant], 7).ToWalkRequest();
        var requests = new List<RouteExecutionRequest>();
        var recoveryCount = 0;

        Task Follow(RouteExecutionRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requests.Add(request);
            if (requests.Count == 1 || stillBlocked)
                throw new RouteWalkBlockedException("模拟 NPC 走路受阻。") { BlockedWaypoint = request.Route.Points[0] };
            return Task.CompletedTask;
        }

        Task<RouteExecutionRequest?> Replan(RouteWalkBlockedException error, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            recoveryCount++;
            Check(error.BlockedWaypoint == blocked, "重算应保留第一次实际卡住的航点。");
            return Task.FromResult<RouteExecutionRequest?>(replacement);
        }

        if (stillBlocked)
            await ThrowsAsync<RouteWalkBlockedException>(() => DmaRouteExecutor.ExecutePreparedRouteAsync(initial, Follow, Replan, default));
        else
            await DmaRouteExecutor.ExecutePreparedRouteAsync(initial, Follow, Replan, default);
        Check(recoveryCount == 1 && requests.SequenceEqual([initial, replacement]) &&
            requests[^1].Route.Points[^1] == merchant, "从新位置重算一次同一目标，再受阻即退出。");
    }

    public static async Task CoordinateTravelStepsAsideAfterBlockedAsync(bool sideStepAvailable)
    {
        var stopped = new HuntRoutePoint(1671.096m, -4337.002m, 60.83204m);
        var corner = new HuntRoutePoint(1671.334m, -4337.416m, 60.80891m);
        var side = new HuntRoutePoint(1670.220m, -4337.520m, 60.7m);
        var goal = new HuntRoutePoint(1686.845m, -4460.421m, 18.844m);
        var initial = new CoordinateRoute(1, stopped, [corner, goal], 195).ToWalkRequest();
        var escape = new CoordinateRoute(1, stopped, [side], 1).ToWalkRequest();
        var replacement = new CoordinateRoute(1, side, [goal], 194).ToWalkRequest();
        var observed = stopped;
        var requests = new List<RouteExecutionRequest>();

        Task Follow(RouteExecutionRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requests.Add(request);
            if (request == initial)
                throw new RouteWalkBlockedException("模拟楼梯旗杆挡路。") { BlockedWaypoint = corner };
            observed = request.Route.Points[^1];
            return Task.CompletedTask;
        }

        Task<RouteExecutionRequest?> Replan(RouteWalkBlockedException _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(observed == (sideStepAvailable ? side : stopped), "重算必须用刚确认的坐标。");
            return Task.FromResult<RouteExecutionRequest?>(replacement);
        }

        await DmaRouteExecutor.ExecutePreparedRouteAsync(initial, Follow, Replan, default, (error, token) =>
        {
            token.ThrowIfCancellationRequested();
            Check(error.BlockedWaypoint == corner && observed == stopped, "侧移必须从受阻位置核对原航点。");
            return Task.FromResult<RouteExecutionRequest?>(sideStepAvailable ? escape : null);
        });
        Check(requests.SequenceEqual(sideStepAvailable ? [initial, escape, replacement] : [initial, replacement]) &&
            observed == goal, "只执行一次已核实的侧移，随后重算并走完原目的地。");
    }

    internal static async Task ConfirmCorrectionAsync()
    {
        var start = new HuntRoutePoint(0, 0, .98m);
        var stand = new HuntRoutePoint(0, .8m, 0);
        foreach (var last in new[] { false, true })
        foreach (var settled in new[] { true, false })
        {
            var walk = new CoordinateRoute(1, start, last ? [stand] : [stand, Points[1]], last ? .8 : 30)
                { StartCorrection = stand, PreciseCorners = [stand] }.ToWalkRequest(5);
            var input = new SimulatedInput(90, 10);
            var reads = 0;
            var follower = new RouteFollower(_ =>
            {
                if (input.Starts == 1 && !input.Walking) reads++;
                var p = input.Starts switch
                {
                    0 => start, 1 => settled && reads > 0 ? stand : stand with { Z = start.Z }, _ => Points[1]
                };
                return Task.FromResult(Pose(p, input));
            }, input, new Reports());
            if (settled) await follower.ExecuteAsync(walk, default);
            else await ThrowsAsync<RouteWalkBlockedException>(() => follower.ExecuteAsync(walk, default));
            Check(reads > 0 && !input.Walking && input.Starts == (settled && !last ? 2 : 1),
                $"纠偏点即使是终点也要先走到并停稳，只有确认落脚后才能继续。末点 {last}，落脚 {settled}");
        }
    }

    public static async Task FollowsThreePointsAsync()
    {
        var input = new SimulatedInput(350, 60);
        var reports = new Reports();
        var calls = 0;
        var follower = new RouteFollower(_ =>
        {
            calls++;
            var point = input.Walking switch
            {
                false when input.Starts == 0 => Points[0],
                true when input.Starts == 1 => new HuntRoutePoint(0, 29, 100),
                _ when input.Starts == 1 => Points[1],
                _ => Points[2]
            };
            return Task.FromResult(Pose(point, input));
        }, input, reports);
        await follower.ExecuteAsync(Request(), CancellationToken.None);
        Check(reports.Points.Select(p => p.PointNumber).SequenceEqual(new[] { 1, 2, 3 }), "Three ordered arrivals");
        Check(reports.Points[1].Distance == 1 && reports.Points[1].Position.Point.Z == 100, "Arrival must use XY");
        Check(input.Moves[0] is { X: < 0, Y: < 0 }, "Turn left and aim up through north");
        Check(input.Events.First() == "right-down" && input.Events.Last() == "right-up", "Right button spans the route");
        Check(input.Events.Where(e => e is "w-down" or "w-up").SequenceEqual(new[] { "w-down", "w-up", "w-down", "w-up" }),
            "A distinct W release at both moving arrivals");
        Check(calls > 4 && !input.Walking && !input.Right, "Readback and final release");
        Check(RouteFollower.Chunks(-23).Sum() == -23 && RouteFollower.Chunks(1).Count(x => x != 0) == 1 &&
            RouteFollower.ShortestYaw(-350) == 10, "Signed chunks and angle wrap");
    }

    public static async Task AdjustsAndRecoversAsync()
    {
        var input = new SimulatedInput(90, 10);
        var turnInjected = false;
        var reports = new Reports();
        var follower = new RouteFollower(_ =>
        {
            if (!input.Walking) return Task.FromResult(Pose(Points[0], input));
            if (!turnInjected)
            {
                turnInjected = true;
                input.DriftYaw(8);
            }
            var point = input.Moves.Count == 0 ? new HuntRoutePoint(0, 6, 0) : new(0, 29, 0);
            return Task.FromResult(Pose(point, input));
        }, input, reports);
        var request = Request() with { Route = new() { MapId = 1, Points = [Points[1]] } };
        await follower.ExecuteAsync(request, CancellationToken.None);
        Check(input.Moves.Single() == (3, 0) && input.Events.SequenceEqual(new[] { "right-down", "w-down", "move", "w-up", "right-up" }),
            "Arrival interrupts the remaining correction after one three-count step");

        var reorienting = new SimulatedInput(90, 10);
        var changed = false;
        await new RouteFollower(_ =>
        {
            if (reorienting.Walking && !changed)
            {
                changed = true;
                reorienting.DriftYaw(25);
            }
            return Task.FromResult(Pose(reorienting.Starts == 2 ? Points[1] : new(0, 6, 0), reorienting));
        }, reorienting).ExecuteAsync(request, CancellationToken.None);
        Check(reorienting.Events.Take(4).SequenceEqual(new[] { "right-down", "w-down", "w-up", "move" }) &&
            reorienting.Starts == 2, "Large drift releases W before turning and resumes only after alignment");

        var blocked = new SimulatedInput(90, 10);
        await ThrowsAsync<InvalidOperationException>(() => new RouteFollower(_ => Task.FromResult(Pose(Points[0], blocked)),
            blocked, clock: new FastClock()).ExecuteAsync(request, CancellationToken.None));
        Check(blocked.Events.Count(e => e == "Space") == 2 &&
            blocked.Events.TakeLast(2).SequenceEqual(new[] { "w-up", "right-up" }), "Two unsuccessful jumps release held input");
    }

    public static async Task StopsSafelyAsync()
    {
        var neutral = new SimulatedInput(0, 10);
        var reports = new Reports();
        await new RouteFollower(_ => Task.FromResult(Pose(Points[2], neutral)), neutral, reports)
            .ExecuteAsync(Request(), CancellationToken.None);
        Check(reports.Points.Single().PointNumber == 3 && neutral.Events.Count == 0, "Nearest endpoint only");
        await ThrowsAsync<InvalidOperationException>(() => new RouteFollower(_ => Task.FromResult(Pose(Points[0], neutral, map: 2)), neutral)
            .ExecuteAsync(Request(), CancellationToken.None));
        Check(neutral.Events.Count == 0, "Wrong map sends no input");

        var death = new SimulatedInput(90, 10);
        await ThrowsAsync<InvalidOperationException>(() => new RouteFollower(_ => Task.FromResult(Pose(Points[0], death, dead: death.Walking)), death)
            .ExecuteAsync(Request(), CancellationToken.None));
        Check(death.Events.SequenceEqual(new[] { "right-down", "w-down", "w-up", "right-up" }), "Death releases W and right button");

        using var stop = new CancellationTokenSource();
        var cancelled = new SimulatedInput(90, 10) { OnWalk = stop.Cancel };
        await ThrowsAsync<OperationCanceledException>(() => new RouteFollower(_ => Task.FromResult(Pose(Points[0], cancelled)), cancelled)
            .ExecuteAsync(Request(), stop.Token));
        Check(!cancelled.Walking && !cancelled.Right && cancelled.Events.TakeLast(2).SequenceEqual(new[] { "w-up", "right-up" }),
            "Cancel uses an independent release token");

        var failed = new SimulatedInput(90, 10) { RejectWalk = true };
        await ThrowsAsync<InvalidOperationException>(() => new RouteFollower(_ => Task.FromResult(Pose(Points[0], failed)), failed)
            .ExecuteAsync(Request(), CancellationToken.None));
        Check(!failed.Walking && !failed.Right && failed.Events.Contains("w-up"), "Release attempted input on missing ACK");

        var middle = new SimulatedInput(90, 10) { RejectWalk = true };
        await ThrowsAsync<InvalidOperationException>(() => new RouteFollower(_ => Task.FromResult(Pose(Points[0], middle)),
            middle, cameraInput: new() { UseMiddleMouse = true }).ExecuteAsync(Request(), CancellationToken.None));
        Check(middle.Events.SequenceEqual(["middle-down", "middle-up"]), "中键按下未确认也要松开");
    }

    public static async Task SliderAppliesAfterReplanningAsync()
    {
        var near = new HuntRoutePoint(0, 2, 0);
        var replacement = new CoordinateRoute(1, default, [near, default], 4) { DetailedGround = true };
        foreach (var tolerance in new[] { 1m, 3m })
        {
            var input = new SimulatedInput(90, 10);
            var refreshed = false;
            var request = new CoordinateRoute(1, default, [Points[1]], 30).ToWalkRequest(tolerance) with
            {
                RefreshRoute = (_, _, _) =>
                {
                    if (refreshed) return null;
                    refreshed = true;
                    return replacement;
                }
            };
            var reports = new Reports();
            await new RouteFollower(_ => Task.FromResult(Pose(input.Starts == 1 ? near : default, input)),
                input, reports, clock: new FastClock()).ExecuteAsync(request, CancellationToken.None);
            Check(reports.Points.Count == 2 && input.Starts == (tolerance == 3m ? 0 : 2),
                $"重算后距离两码的拐点须按 {tolerance} 码判断。");
        }
    }

    public static async Task FollowsPlannedCornersAsync()
    {
        var near = new HuntRoutePoint(0, 2, 0);
        var request = new RouteExecutionRequest(new() { MapId = 1, Points = [near] }, .85m, FromStart: true, PreciseNavigation: true);
        var input = new SimulatedInput(90, 10);
        var reports = new Reports();
        await new RouteFollower(_ => Task.FromResult(Pose(input.Starts == 0 ? Points[0] : near, input)), input, reports)
            .ExecuteAsync(request, CancellationToken.None);
        Check(reports.Points.Count == 1 && input.Events.SequenceEqual(new[] { "right-down", "w-down", "w-up", "right-up" }),
            "The close corner is reached with one forward hold and input is released");

        var wrongFloor = new SimulatedInput(90, 10);
        await ThrowsAsync<InvalidOperationException>(() => new RouteFollower(
            _ => Task.FromResult(Pose(near with { Z = 6 }, wrongFloor)), wrongFloor, clock: new FastClock())
            .ExecuteAsync(request, CancellationToken.None));
        Check(wrongFloor.Events.Count == 0, "Same XY on a different floor does not complete or send movement");
    }

    internal static async Task PlannedCornerHeightAsync()
    {
        var start = new HuntRoutePoint(4024.761m, -5139.183m, 113.037m);
        var corner = new HuntRoutePoint(4025.334m, -5141.416m, 115.3184m);
        var goal = start with { Y = start.Y - 10 };
        var route = new CoordinateRoute(1, start, [corner, goal], 15);
        foreach (var replan in new[] { false, true })
        {
            var input = new SimulatedInput(270, 10);
            var reports = new Reports();
            var walk = route.ToWalkRequest(3m);
            if (replan)
            {
                var replaced = false;
                walk = (route with { Waypoints = [goal] }).ToWalkRequest(3m) with
                {
                    RefreshRoute = (_, _, _) =>
                    {
                        if (replaced) return null;
                        replaced = true;
                        return route;
                    }
                };
            }
            await new RouteFollower(_ => Task.FromResult(Pose(input.Starts == 0 ? start : goal, input)),
                input, reports, new FastClock()).ExecuteAsync(walk, CancellationToken.None);
            Check(reports.Points.Count == 2 && input.Starts == 1, "Pass the hillside corner and walk to the goal");
        }

        var below = corner with { Z = start.Z };
        foreach (var strict in new[]
        {
            route with { ThroughDoor = true, PreciseCorners = [corner] },
            route with { RecordedPassages = 1 },
            route with { JumpWaypoints = [0] },
            route with { CenteredCorners = [corner] },
            route with { Waypoints = [corner] }
        })
        {
            var input = new SimulatedInput(90, 10);
            var reports = new Reports();
            await ThrowsAsync<RouteWalkBlockedException>(() => new RouteFollower(
                _ => Task.FromResult(Pose(below, input)), input, reports, new FastClock())
                .ExecuteAsync(strict.ToWalkRequest(3m), CancellationToken.None));
            Check(reports.Points.Count == 0 && input.Starts == 0, "Protected corners and destinations still require matching height");
        }
    }

    internal static async Task InterruptDragAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var precision in new[] { false, true })
        {
            var input = new SimulatedInput(50, 10);
            var options = RouteDragOptions.ForCamera(new() { PrecisionTurning = precision });
            var follower = new RouteFollower(_ => Task.FromResult(Pose(Points[0], input)), input, dragOptions: options,
                checkSafety: _ => input.Moves.Count == 0 ? ValueTask.CompletedTask : throw new RouteHazardException());
            await ThrowsAsync<RouteHazardException>(() => follower.FaceAsync(Points[1], limit.Token));
            Check(input.Moves.Count == 1 && !input.Walking && !input.Right, $"危险应在下一次拖动前打断 precision={precision}");
        }
    }

    internal static async Task ConfirmDelayedTurnAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var options = RouteDragOptions.ForCamera(new() { PrecisionTurning = true });
        foreach (var mode in new[] { "face", "route", "capture", "stalled" })
        {
            var input = new SimulatedInput(70, 10) { YawDegreesPerCount = 1 / 4.45 };
            var sent = 0;
            var confirms = 0;
            var preparations = 0;
            var acknowledged = false;
            var follower = new RouteFollower(_ =>
            {
                Check(input.Moves.Count == 0 || confirms >= 4, "原地等待角度期间不能改读坐标");
                if (mode == "capture" && input.Right && input.Moves.Count == 0) throw new CameraFeedbackTimeoutException();
                return Task.FromResult(Pose(input.Starts == 0 ? Points[0] : Points[1], input));
            }, input, dragOptions: options, cameraInput: new() { KeepRightDown = mode == "stalled" },
            onRouteTurn: () => acknowledged = confirms >= 4, readTurnFeedback: _ =>
            {
                if (mode == "capture" && input.Moves.Count == 0 && ++preparations < 3) throw new CameraFeedbackTimeoutException();
                if (input.Moves.Count > 0 && input.Right)
                {
                    if (sent == 0) sent = input.Moves.Count;
                    Check(input.Moves.Count == sent && !input.Walking, "未确认角度时不能重复拖动或起步");
                    if (++confirms <= 3 || mode == "stalled") throw new CameraFeedbackTimeoutException();
                }
                return Task.FromResult(Pose(Points[0], input));
            });
            if (mode == "stalled")
                await ThrowsAsync<CameraFeedbackTimeoutException>(() => follower.FaceAsync(Points[1], limit.Token));
            else if (mode == "face")
                Check(await follower.FaceAsync(Points[1], limit.Token), "完成原地对准");
            else
                await follower.ExecuteAsync(new(new() { Points = [Points[1]], MapId = 1, Loop = false }, 1), limit.Token);
            var route = mode is "route" or "capture";
            Check(acknowledged == route, "确认转向后再通知路径进度");
            Check(confirms is >= 4 and <= 8 && input.Starts == (route ? 1 : 0) && (mode != "capture" || preparations == 3) &&
                input.Events.Count(e => e == "right-down") == 1 && !input.Right && !input.Walking &&
                input.Moves.Count == sent && sent > 0, $"连续超时原地重取角度，持续异常有界松键 {mode}");
        }
    }

    internal static async Task PauseQuickTurnAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var options = RouteDragOptions.ForCamera(new() { PrecisionTurning = true });
        var input = new SimulatedInput(54, 10) { YawDegreesPerCount = 1 / 4.45 };
        var sent = 0;
        var confirms = 0;
        var follower = new RouteFollower(_ =>
        {
            Check(input.Moves.Count == 0 || confirms >= 4, "快转过程中只读取角度确认");
            return Task.FromResult(Pose(input.Starts == 0 ? Points[0] : Points[1], input));
        }, input, dragOptions: options, onRouteTurn: () => Check(confirms >= 4, "快转确认后再通知路径进度"), readTurnFeedback: _ =>
        {
            var pose = Pose(Points[0], input);
            if (input.Moves.Count == 0) return Task.FromResult(pose);
            if (sent == 0) sent = input.Moves.Count;
            Check(input.Moves.Count == sent && input.Right && !input.Walking, "快转等待期间不重复发拖动");
            if (++confirms <= 2) throw new CameraFeedbackTimeoutException();
            return Task.FromResult(confirms == 3 ? pose with { Camera = pose.Camera with { CapturedAt = DateTimeOffset.UnixEpoch } } : pose);
        });
        var plan = new CoordinateRoute(1, Points[0], [Points[1]], 30)
        {
            SmoothGround = new(() => (_, end) => new GroundSample(end, 2), HuntMonsterObstacles.Empty)
        };
        await follower.ExecuteAsync(plan.ToWalkRequest(3) with
        {
            SmoothPursuit = true, RefreshRoute = (_, _, _) => null, ChaseStartAngle = () => 15
        }, limit.Token);
        Check(confirms >= 4 && sent > 0 && input.Moves.Count == sent && input.Starts == 1 && !input.Walking && !input.Right,
            "快转从原路线恢复");
    }

    internal static async Task CorrectSecondTurnAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var options = RouteDragOptions.ForCamera(new() { PrecisionTurning = true });
        var input = new SimulatedInput(290, 10) { YawDegreesPerCount = 1 / 4.45 };
        var firstBatch = 0;
        var follower = new RouteFollower(_ => Task.FromResult(Pose(Points[0], input)), input, dragOptions: options,
            readTurnFeedback: _ =>
            {
                if (firstBatch == 0 && input.Moves.Count > 0)
                {
                    firstBatch = input.Moves.Count;
                    input.DriftYaw(100 - input.Yaw);
                    throw new CameraFeedbackTimeoutException();
                }
                return Task.FromResult(Pose(Points[0], input));
            });
        Check(await follower.FaceAsync(Points[1], limit.Token) && firstBatch > 0 &&
            input.Moves.Skip(firstBatch).First(move => move.X != 0).X > 0,
            "反馈已转过目标，后半段应反向修正，不能照原计划继续转");
    }

    internal static async Task HeldSteeringRetryAsync()
    {
        await HeldSteeringRetryAsync(false);
        await HeldSteeringRetryAsync(true);
    }

    private static async Task HeldSteeringRetryAsync(bool stalled)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var input = new SimulatedInput(90, 10) { CameraNeedsRecovery = true };
        var camera = new RouteCameraInputState { KeepRightDown = true, AlwaysHoldRight = true };
        var timestamp = DateTimeOffset.UtcNow;
        var follower = new RouteFollower(_ =>
        {
            if (input.Starts > 0) input.DriftYaw((input.Walking ? 80 : 90) - input.Yaw);
            var pose = Pose(!stalled && input.Starts >= 2 ? Points[1] : Points[0], input);
            timestamp = timestamp.AddMilliseconds(100);
            return Task.FromResult(pose with { Camera = pose.Camera with { CapturedAt = timestamp } });
        }, input, cameraInput: camera, dragOptions: RouteDragOptions.ForCamera(new() { PrecisionTurning = true }));
        Task Walk() => follower.ExecuteAsync(new(new() { Points = [Points[1]], MapId = 1, Loop = false }, 1, FromStart: true)
        {
            SmoothPursuit = true, ChaseStartAngle = () => 15, CombatYawTolerance = 3
        }, limit.Token);
        if (stalled) await ThrowsAsync<RouteHazardException>(Walk);
        else await Walk();
        Check(input.Moves.Count > 0 && input.Starts == 2 && !input.Walking && input.Right == !stalled &&
            input.Events.Count(e => e == "right-down") == 1 && input.CursorMoves.Count == 0,
            "行进微调反馈延迟时应停步重读并保留右键 " + string.Join(",", input.Events));
    }

    internal static async Task PauseForCameraAsync(bool interrupt)
    {
        var options = RouteDragOptions.ForCamera(new() { PrecisionTurning = true }) with { PathPollMs = 5 };
        foreach (var mode in interrupt ? new[] { "cancel", "danger", "switch", "stalled" } : new[] { "walk", "guarded", "adjust", "stale" })
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var input = new SimulatedInput(90, 10) { YawDegreesPerCount = 1 / 4.45 };
            var reports = new Reports();
            var sent = -1;
            var confirms = 0;
            var checkedPosition = false;
            var waypoints = 0;
            var follower = new RouteFollower(_ =>
            {
                if (input.Starts == 0) return Task.FromResult(Pose(Points[0], input));
                if (input.Starts == 1 && input.Walking)
                {
                    if (mode is "adjust" or "stale" && input.Moves.Count == 0)
                    {
                        input.DriftYaw(-6);
                        return Task.FromResult(Pose(new(0, 2, 0), input));
                    }
                    sent = input.Moves.Count;
                    if (mode == "stale")
                    {
                        Check(sent == 1, "旧角度不能授权下一次移动中微调");
                        return Task.FromResult(Pose(new(0, 2, 0), input) with { Camera = new(84, 10, DateTimeOffset.UnixEpoch) });
                    }
                    throw new CameraFeedbackTimeoutException();
                }
                if (input.Starts == 1)
                {
                    Check(confirms >= 3 && input.Right, "先停步等到角度，再复核坐标");
                    checkedPosition = true;
                    return Task.FromResult(Pose(new(0, 3, 0), input));
                }
                Check(checkedPosition, "起步前需要停下后的新姿态");
                return Task.FromResult(Pose(Points[1], input));
            }, input, reports, dragOptions: options, cameraInput: new() { KeepRightDown = mode == "stalled" },
            readTurnFeedback: _ =>
            {
                Check(!input.Walking && input.Right && input.Moves.Count == sent, "保留右键，角度未确认不能继续走或拖动");
                confirms++;
                if (mode == "cancel") limit.Cancel();
                if (mode == "danger") throw new RouteHazardException();
                if (mode == "switch") return Task.FromResult(Pose(Points[0], input, map: 2));
                if (mode == "stalled" || confirms < 3) throw new CameraFeedbackTimeoutException();
                input.DriftYaw(90 - input.Yaw);
                return Task.FromResult(Pose(Points[0], input));
            });
            Task Walk() => follower.ExecuteAsync(new(new() { Points = [Points[1]], MapId = 1, Loop = false }, 1, FromStart: true)
            {
                SmoothPursuit = mode == "guarded", WaypointChanged = (_, _) => waypoints++
            }, limit.Token);
            if (mode == "cancel") await ThrowsAsync<OperationCanceledException>(Walk);
            else if (mode == "danger") await ThrowsAsync<RouteHazardException>(Walk);
            else if (mode == "switch") await ThrowsAsync<InvalidOperationException>(Walk);
            else if (mode == "stalled") await ThrowsAsync<CameraFeedbackTimeoutException>(Walk);
            else await Walk();
            Check(waypoints == 1 && !input.Walking && !input.Right && input.Events.Count(e => e == "right-down") == 1 &&
                input.Starts == (interrupt ? 1 : 2) && reports.Points.Count == (interrupt ? 0 : 1) &&
                (mode != "adjust" || sent > 0) && input.Moves.Count == sent &&
                (mode is "cancel" or "switch" or "danger" ? confirms == 1 : confirms is >= 3 and <= 6),
                $"只在确认后恢复同一路线，异常立即松键 {mode}");
        }
    }

    internal static async Task CombatYawAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var options = RouteDragOptions.ForCamera(new() { PrecisionTurning = true });
        var delayed = new SimulatedInput(70, 10) { YawDegreesPerCount = 1 / 4.45 };
        var sent = 0;
        var confirmations = 0;
        var retry = new RouteFollower(_ => Task.FromResult(Pose(Points[0], delayed)), delayed, dragOptions: options,
            readTurnFeedback: _ =>
            {
                if (++confirmations == 1)
                {
                    sent = delayed.Moves.Count;
                    throw new CameraFeedbackTimeoutException();
                }
                Check(delayed.Moves.Count == sent, "角度未确认前不能重复拖动");
                return Task.FromResult(Pose(Points[0], delayed));
            });
        Check(await retry.FaceAsync(Points[1], stop.Token, combatYawTolerance: 2) && confirmations >= 2 &&
            sent > 0 && !delayed.Right, "一次角度确认超时应在原地重读并完成转向");
        foreach (var (error, tolerance, turn) in new (double, double?, bool)[]
            { (5, 5, false), (-4, 5, false), (5.1, 5, true), (4, 3.5, true), (3.5, 3.5, false), (4, null, true),
                (176, 15, true), (-176, 15, true) })
        {
            var device = new SimulatedInput(90 - error, turn ? 10 : 40) { YawDegreesPerCount = 1 / 4.6 };
            var follower = new RouteFollower(_ => Task.FromResult(Pose(Points[0], device)), device, dragOptions: options);
            Check(await follower.FaceAsync(Points[1], stop.Token, combatYawTolerance: tolerance) &&
                (device.Moves.Count > 0) == turn && !device.Walking && !device.Right,
                $"战斗朝向误差 {error}° 容差 {tolerance}° 修正={turn}");
        }
        var input = new SimulatedInput(50, 10) { YawDegreesPerCount = .2 };
        var log = new InMemoryAppLogger();
        var face = new RouteFollower(_ => Task.FromResult(Pose(Points[0], input)), input, dragOptions: options, logger: log);
        Check(await face.FaceAsync(Points[1], stop.Token, combatYawTolerance: 5) &&
            Math.Abs(input.Yaw - 90) is > .5 and <= 5 && log.Entries.Count(e => e.EventName == "route.camera.turn") == 1,
            "一次转向进入容差后不再精调");
    }

    internal static async Task FastCombatTurnAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var options = RouteDragOptions.ForCamera(new() { PrecisionTurning = true });
        foreach (var yaw in new[] { 176, -176 })
        foreach (var combat in new[] { false, true })
        {
            var input = new SimulatedInput(90 - yaw, 10) { YawDegreesPerCount = 1 / 4.9 };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var follower = new RouteFollower(_ => Task.FromResult(Pose(Points[0], input)), input, dragOptions: options);
            var ok = await follower.FaceAsync(Points[1], stop.Token, combatYawTolerance: combat ? 15 : null);
            var peak = input.Moves.Max(m => Math.Max(Math.Abs(m.X), Math.Abs(m.Y)));
            Console.WriteLine($"turn yaw={yaw} combat={combat} ms={watch.ElapsedMilliseconds} reports={input.Moves.Count} peak={peak}");
            Check(ok && Math.Abs(RouteFollower.ShortestYaw(input.Yaw - 90)) <= (combat ? 15 : .5) &&
                !input.Walking && !input.Right && peak <= 8,
                $"turn step limit combat={combat} yaw={input.Yaw} peak={peak}");
        }
    }

    internal static async Task FastTurnInputAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var options = RouteDragOptions.ForCamera(new() { PrecisionTurning = true });
        foreach (var gain in new[] { 3.8, 4.45, 5.8 })
        {
            var input = new SimulatedInput(266, 10) { YawDegreesPerCount = 1 / gain };
            var camera = new RouteCameraInputState { RightDown = true, KeepRightDown = true };
            await input.MouseDownAsync(InputMouseButton.Right, stop.Token);
            var follower = new RouteFollower(_ => Task.FromResult(Pose(Points[0], input)), input,
                dragOptions: options, cameraInput: camera);
            Check(await follower.FaceAsync(Points[1], stop.Token, combatYawTolerance: 5) &&
                Math.Abs(RouteFollower.ShortestYaw(input.Yaw - 90)) <= 5 &&
                input.Moves.All(m => Math.Abs(m.X) <= 8 && Math.Abs(m.Y) <= 8) &&
                input.Events.Count(e => e == "right-down") == 1 && input.Right && !input.Walking,
                $"recheck actual yaw and preserve held button gain={gain}");
            await input.MouseUpAsync(InputMouseButton.Right, stop.Token);
        }
        foreach (var escape in new[] { false, true })
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var input = new SimulatedInput(265, 10) { YawDegreesPerCount = 1 / 4.45 };
            var follower = new RouteFollower(_ => Task.FromResult(Pose(Points[0], input)), input,
                dragOptions: options, onCameraInput: () => { if (input.Moves.Count == 3) cancel.Cancel(); });
            var request = new CoordinateRoute(1, Points[0], [Points[1]], 30).ToWalkRequest() with { EscapeTurn = true };
            await ThrowsAsync<OperationCanceledException>(() => escape
                ? follower.ExecuteAsync(request, cancel.Token)
                : follower.FaceAsync(Points[1], cancel.Token, combatYawTolerance: 15));
            Check(input.Moves.Count == 3 && !input.Right && !input.Walking && input.Starts == 0,
                "cancellation cuts off the current drag and releases the owned button");
        }
    }

    internal static async Task ChaseStartAngleAsync()
    {
        foreach (var middle in new[] { false, true })
        foreach (var (angle, error) in new[] { (1, 1), (1, 10), (15, 4), (15, 15), (30, 25), (15, 20), (15, 120), (0, 10) })
        {
            var input = new SimulatedInput(90 - error, 10) { YawDegreesPerCount = 1 / 4.6 };
            var start = new HuntRoutePoint(0, 0, 6);
            var goal = new HuntRoutePoint(0, 40, 6);
            var request = new RouteExecutionRequest(new() { MapId = 1, Points = [goal] }, .85m,
                FromStart: true, PreciseNavigation: true) { ChaseStartAngle = () => angle };
            double? atStart = null;
            double? withinTolerance = null;
            var alignedReads = 0;
            input.Walked += () => atStart ??= Math.Abs(input.Yaw - 90);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var follower = new RouteFollower(_ =>
            {
                if (input.Walking && Math.Abs(input.Yaw - 90) <= request.CombatYawTolerance)
                {
                    withinTolerance ??= input.Yaw;
                    alignedReads++;
                }
                var arrived = alignedReads >= 3;
                return Task.FromResult(Pose(arrived ? goal : start, input));
            }, input, dragOptions: RouteDragOptions.ForCamera(new() { PrecisionTurning = true }),
                cameraInput: new() { UseMiddleMouse = middle });
            await follower.ExecuteAsync(request, stop.Token);
            if (middle)
                Check(input.Events.Contains("middle-down") && input.Events.Last() == "middle-up" &&
                    !input.Events.Contains("w-down") && !input.Right, "中键行进转向后停步");
            Check(input.Starts == 1 && !input.Walking && input.Yaw == withinTolerance &&
                Math.Abs(input.Yaw - 90) <= request.CombatYawTolerance &&
                (error <= angle ? atStart == error : angle == 0 ? atStart <= .5 : atStart > .5 && atStart <= angle),
                $"吸附 {angle}°，初始误差 {error}°，起步误差 {atStart}°，行走期间继续修正");
        }
    }

    public static async Task MovingTargetRetainsStopGuardsAsync()
    {
        foreach (var cancel in new[] { true, false })
        {
            var input = new SimulatedInput(90, 10);
            var start = new HuntRoutePoint(0, 0, 6);
            var aim = new HuntRoutePoint(0, 40, 6);
            var request = new RouteExecutionRequest(new() { MapId = 1, Points = [aim] }, .85m,
                FromStart: true, PreciseNavigation: true) { MovingTarget = () => aim };
            var clock = new FastClock();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var follower = new RouteFollower(_ =>
            {
                if (input.Walking)
                {
                    aim = aim with { Y = aim.Y + 1 };
                    if (cancel && aim.Y >= 42) stop.Cancel();
                    clock.Skip(TimeSpan.FromMilliseconds(500));
                }
                return Task.FromResult(Pose(start, input));
            }, input, clock: clock);
            if (cancel)
                await ThrowsAsync<OperationCanceledException>(() => follower.ExecuteAsync(request, stop.Token));
            else
                await ThrowsAsync<RouteWalkBlockedException>(() => follower.ExecuteAsync(request, stop.Token));
            Check(aim.Y >= 42 && input.Starts == 1 && !input.Walking && !input.Right,
                "连续更新目标时，主动停止和角色卡住都要释放前进键及鼠标右键。");
        }
    }

    public static async Task LogsBlockedWaypointAsync()
    {
        var input = new SimulatedInput(90, 10);
        var logger = new InMemoryAppLogger();
        var start = new HuntRoutePoint(0, 0, 6);
        var target = new HuntRoutePoint(0, 30, 6);
        var request = new RouteExecutionRequest(new() { MapId = 1, Points = [target] }, .85m,
            FromStart: true, PreciseNavigation: true);
        await ThrowsAsync<RouteWalkBlockedException>(() => new RouteFollower(
            _ => Task.FromResult(Pose(start, input)), input, clock: new FastClock(), logger: logger)
            .ExecuteAsync(request, default));

        var blocked = logger.Entries.Single(entry => entry.EventName == "route.walk_blocked");
        Check(blocked.Fields["reason"] is "no_forward_progress" && blocked.Fields["waypoint"] is 1 &&
            blocked.Fields["currentZ"] is 6m && blocked.Fields["targetY"] is 30m &&
            blocked.Fields["forwardHeld"] is true && blocked.Fields["idleMs"] is double idle && idle >= 2500,
            "A walking stall records the failed waypoint and observed pose before releasing input.");
        Check(!input.Walking && !input.Right, "Failure logging preserves input release.");

        var wrongFloor = new SimulatedInput(90, 10);
        await ThrowsAsync<RouteWalkBlockedException>(() => new RouteFollower(
            _ => Task.FromResult(Pose(target with { Z = 12 }, wrongFloor)), wrongFloor, clock: new FastClock(), logger: logger)
            .ExecuteAsync(request, default));
        Check(logger.Entries.Count(entry => entry.EventName == "route.walk_blocked") == 2 &&
            logger.Entries.Last().Fields["reason"] is "waypoint_height" &&
            logger.Entries.Last().Fields["forwardHeld"] is false,
            "An arrival on the wrong floor has its own reason and sends no movement.");
    }

    public static async Task StopsAtPlannedDestinationAsync()
    {
        var target = new HuntRoutePoint(0, 7, 0);
        var request = new RouteExecutionRequest(new() { MapId = 1, Points = [target] }, .85m,
            FromStart: true, PreciseNavigation: true);
        var input = new SimulatedInput(90, 10);
        var reports = new Reports();
        var observed = Points[0];
        var walkingReads = 0;
        await new RouteFollower(_ =>
        {
            if (input.Walking) observed = ++walkingReads == 1 ? new(0, 4.5m, 0) : new(0, 8.5m, 0);
            return Task.FromResult(Pose(observed, input));
        }, input, reports).ExecuteAsync(request, CancellationToken.None);
        Check(input.Events.SequenceEqual(new[] { "right-down", "w-down", "w-up", "right-up" }) &&
            walkingReads == 2 && reports.Points.Single().Position.Point.Y == 8.5m,
            "Hold forward across samples, then release without turning back");

        await VerifyPostReleaseMovementAsync(stopsAfterReset: true);
        await VerifyPostReleaseMovementAsync(stopsAfterReset: false);

        async Task VerifyPostReleaseMovementAsync(bool stopsAfterReset)
        {
            var device = new ResettableNavigationInput();
            var coordinate = 7m;
            var completions = new Reports();
            var follower = new RouteFollower(_ =>
            {
                if (device.Starts == 0) return Task.FromResult(Pose(Points[0], device));
                if (!device.Right && (!stopsAfterReset || device.Resets == 0)) coordinate += .4m;
                return Task.FromResult(Pose(new(0, coordinate, 0), device));
            }, device, completions, new FastClock());
            if (stopsAfterReset) await follower.ExecuteAsync(request, CancellationToken.None);
            else await ThrowsAsync<InvalidOperationException>(() => follower.ExecuteAsync(request, CancellationToken.None));
            Check(device.Resets == 1 && device.Starts == 1 && !device.Walking &&
                completions.Points.Count == (stopsAfterReset ? 1 : 0), "Arrival is reported only if the character settles after input release");
        }
    }

    public static async Task FollowsPlannedRouteOnceAsync()
    {
        var plan = new CoordinateRoute(1, Points[0], [new(0, 7, 0), new(0, 14, 0)], 14);
        var request = plan.ToWalkRequest();
        Check(!request.Route.Loop && !request.Route.ReverseAtEnd && request.FromStart && request.PreciseNavigation,
            "A planned coordinate route explicitly opts out of the manual route loop");
        var posesWhileWalking = new Queue<HuntRoutePoint>([new(0, 4.5m, 0), new(0, 8.5m, 0), new(0, 12.5m, 0), new(0, 15.5m, 0)]);
        var observed = plan.Start;
        var input = new SimulatedInput(90, 10);
        var reports = new Reports();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await new RouteFollower(_ =>
        {
            if (input.Walking) observed = posesWhileWalking.Dequeue();
            return Task.FromResult(Pose(observed, input));
        }, input, reports).ExecuteAsync(request, deadline.Token);

        Check(reports.Points.Select(point => point.PointNumber).SequenceEqual(new[] { 1, 2 }) &&
            reports.Points[^1].Position.Point.Y == 15.5m && posesWhileWalking.Count == 0 &&
            input.Events.SequenceEqual(new[] { "right-down", "w-down", "w-up", "w-down", "w-up", "right-up" }),
            "Each leg uses one forward hold, and crossing the final waypoint finishes the trip without repeating");
    }

    public static async Task RelaxesOnlyFlightMasterStairCornersAsync()
    {
        var orgrimmarStair = new HuntRoutePoint(1671.334m, -4337.416m, 60.80891m);
        var thunderBluffStair = new HuntRoutePoint(-1192.166m, 33.58398m, 171.66220m);
        foreach (var (map, stair, gap, reachedAtStart) in new (uint, HuntRoutePoint, decimal, bool)[]
        {
            (1, orgrimmarStair, .90m, true),
            (1, thunderBluffStair, .90m, true),
            (1, orgrimmarStair, .91m, false),
            (1, thunderBluffStair, .91m, false),
            (1, orgrimmarStair with { Z = 19m }, .90m, false),
            (0, orgrimmarStair, .90m, false)
        })
        {
            var start = stair with { Y = stair.Y - gap };
            var ground = stair with { Y = stair.Y + 10m };
            var goal = ground with { Y = ground.Y + 5m };
            var beforeGround = ground with { Y = ground.Y - .70m };
            var beforeGoal = goal with { Y = goal.Y - .875m };
            var plan = new CoordinateRoute(map, start, [stair, ground, goal], 15) { DetailedGround = true };
            var observed = start;
            var reports = new Reports();
            var input = new SimulatedInput(90, 10);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await new RouteFollower(_ =>
            {
                if (input.Walking)
                    observed = reports.Points.Count switch
                    {
                        0 => stair,
                        1 => observed == beforeGround ? ground : beforeGround,
                        _ => observed == beforeGoal ? goal : beforeGoal
                    };
                return Task.FromResult(Pose(observed, input, map));
            }, input, reports).ExecuteAsync(plan.ToWalkRequest(), deadline.Token);

            Check(reports.Points[0].Position.Point == (reachedAtStart ? start : stair),
                $"Expected reached at start: {reachedAtStart} for a gap of {gap} yd (map {map}, {stair}).");
            Check(reports.Points[1].Position.Point == ground && reports.Points[2].Position.Point == goal,
                "The same route should still walk into the existing radii at its ground waypoint and destination.");
        }
    }

    public static async Task WalksIntoOrgrimmarUphillTurnBeforeClimbingAsync()
    {
        var start = new HuntRoutePoint(1675.823m, -4334.400m, 55.65908m);
        var turn = new HuntRoutePoint(1676.334m, -4334.416m, 56.10891m);
        var next = new HuntRoutePoint(1676.084m, -4337.666m, 58.00891m);
        var upper = new HuntRoutePoint(1675.584m, -4338.416m, 58.40891m);
        var route = new CoordinateRoute(1, start, [turn, next, upper], 5) { DetailedGround = true };
        var input = new SimulatedInput(272.8, 10);
        var reports = new Reports();
        var position = start;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        await new RouteFollower(_ =>
        {
            if (input.Walking) position = route.Waypoints[reports.Points.Count];
            return Task.FromResult(Pose(position, input));
        }, input, reports, new FastClock()).ExecuteAsync(route.ToWalkRequest(), deadline.Token);

        Check(reports.Points.Select(step => step.Position.Point).SequenceEqual(route.Waypoints),
            "The uphill turn must be walked into before the character heads for the higher stair waypoint.");
        Check(route.ToWalkRequest().CornerReachOverride?.Invoke(1) == .90m &&
            (route with { Start = next, Waypoints = [turn, start] }).ToWalkRequest().CornerReachOverride?.Invoke(0) == .90m,
            "The next stair waypoint and the downhill approach still use the normal stair radius.");
    }

    public static async Task JumpsOnlyAtRecordedPassageAsync()
    {
        var approach = new HuntRoutePoint(0, 5, 0);
        var exit = new HuntRoutePoint(0, 8, 1.4m);
        var goal = new HuntRoutePoint(0, 13, 1.4m);
        var plan = new CoordinateRoute(1, Points[0], [approach, exit, goal], 13)
        {
            DetailedGround = true,
            JumpWaypoints = [1]
        };
        var observed = plan.Start;
        var input = new SimulatedInput(90, 10);
        var reports = new Reports();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await new RouteFollower(_ =>
        {
            if (input.Walking)
                observed = input.Starts switch { 1 => approach, 2 when input.Events.Contains("Space") => exit, 3 => goal, _ => observed };
            return Task.FromResult(Pose(observed, input));
        }, input, reports).ExecuteAsync(plan.ToWalkRequest(), deadline.Token);

        Check(reports.Points.Select(point => point.Position.Point).SequenceEqual(plan.Waypoints) &&
            input.Events.Count(action => action == "Space") == 1 && input.Starts == 3 && !input.Walking && !input.Right,
            "The route must jump once at the recorded crossing and continue to the remaining waypoint.");
    }

    public static async Task PreciseFacingConfirmsAfterMouseReleaseAsync()
    {
        var target = new HuntRoutePoint(5, 0, 0);
        foreach (var alwaysDrifts in new[] { false, true })
        {
            var input = new SimulatedInput(19, 22) { AllowCursorReset = true, YawDegreesPerCount = 1d / 5.8, PitchDegreesPerCount = 1d / 8.4 };
            var camera = new RouteCameraInputState { KeepRightDown = true };
            var releases = 0;
            var options = new RouteDragOptions(StepDelayMs: 0, SettleMs: 0, AngleChangeSettleMs: 0, AngleStableMs: 0,
                YawPixelsPerDegree: 5.8, PitchPixelsPerDegree: 8.4, UseWowCameraFeedback: true);
            var follower = new RouteFollower(_ =>
            {
                if (!input.Right && input.Events.Count(action => action == "right-up") > releases)
                {
                    releases++;
                    if (alwaysDrifts || releases == 1) input.DriftYaw(12);
                }
                return Task.FromResult(Pose(Points[0], input));
            }, input, dragOptions: options, cameraInput: camera);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var faced = await follower.FaceAsync(target, limit.Token, precise: true);
            Check(faced == !alwaysDrifts && input.CursorMoves.Count == 3 && releases == 2 && !input.Right && !camera.RightDown && input.Starts == 0,
                "松开右键后的偏角必须触发一次复核转向，持续偏离最终判为失败，过程中不前进。");
            if (faced)
                Check(Math.Abs(RouteFollower.ShortestYaw(input.Yaw)) <= 3 && Math.Abs(input.Pitch - 10) <= 5,
                    "精准对准同时核对水平朝向和俯仰。");
        }
    }

    public static async Task MatchesRoadhogTurnAsync()
    {
        Check(RouteFollower.Chunks(-26).SequenceEqual(new[] { -1, -1, -1, -3, -3, -3, -2, -2, -2, -2, -2, -2, -2 }),
            "Roadhog assigns the remainder to the first middle steps");
        Check(RouteFollower.Chunks(15, new(Prime: 2, Tail: 1, Gradient: true, MaxStep: 3))
                .SequenceEqual(new[] { 1, 1, 1, 2, 3, 3, 2, 1, 1 }),
            "Roadhog gradient increases from the edges toward the middle");
        Check(RouteFollower.DragX(0, 11, false) == 1 && RouteFollower.DragY(0, 13, false) == -1 &&
            RouteFollower.DragX(3, 2, true) == -20 && RouteFollower.DragY(-3, 2, true) == -20 &&
            RouteFollower.ShortestYaw(-180) == 180, "Roadhog's rounding, fixed minimum and signed angle boundaries");

        var input = new SimulatedInput(110, 30);
        var sawPartialTurn = false;
        long? observedFullTurnAt = null;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var follower = new RouteFollower(_ =>
        {
            var pose = Pose(input.Walking ? Points[1] : Points[0], input);
            if (input.Moves.Count == 13 && !input.Walking)
            {
                if (!sawPartialTurn)
                {
                    sawPartialTurn = true;
                    return Task.FromResult(pose with { Camera = pose.Camera with { PitchDown = 18 } });
                }
                observedFullTurnAt ??= TimeProvider.System.GetTimestamp();
            }
            return Task.FromResult(pose);
        }, input, dragOptions: new(StepDelayMs: 0));
        TimeSpan? stableBeforeWalking = null;
        input.Walked += () =>
        {
            if (observedFullTurnAt is long stamp) stableBeforeWalking = TimeProvider.System.GetElapsedTime(stamp);
        };
        var request = Request() with { Route = new() { MapId = 1, Points = [Points[1]] } };
        await follower.ExecuteAsync(request, stop.Token);
        var turn = input.Moves.ToArray();
        Check(sawPartialTurn && stableBeforeWalking >= TimeSpan.FromMilliseconds(160) && turn.Length == 13,
            "A partial angle movement must settle before the next command or W-down");
        Check(turn[0] == (1, -1) && turn.Sum(move => move.X) == 220 &&
            turn.Select(move => move.Y).SequenceEqual(new[] { -1, -1, -1, -26, -26, -26, -26, -26, -26, -26, -25, -25, -25 }),
            "Ordinary turns use configured counts on both axes, with no calibration drag");
    }

    public static async Task RecoversUnchangedCameraAsync()
    {
        var input = new SimulatedInput(110, 30) { CameraNeedsRecovery = true };
        var clock = new FastClock();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var follower = new RouteFollower(_ => Task.FromResult(Pose(input.Walking ? Points[1] : Points[0], input)),
            input, clock: clock, dragOptions: new(StepDelayMs: 0));
        var request = Request() with { Route = new() { MapId = 1, Points = [Points[1]] } };
        await follower.ExecuteAsync(request, stop.Token);
        Check(input.CursorMoves.SequenceEqual(new[] { (-2000, -2000), (-2000, -2000), (10, 10) }),
            "Right-button recovery resets the cursor to (10, 10) before pressing again");
        Check(input.Events.Where(e => e != "move").SequenceEqual(
                new[] { "right-down", "right-up", "cursor-move", "cursor-move", "cursor-move", "right-down", "w-down", "w-up", "right-up" }) &&
            input.UnchangedCameraMoves == 13,
            "One unconfirmed turn recovers the held button before any attempt to walk");
    }

    public static async Task MatchesRoadhogPreLockStepsAsync()
    {
        var goal = new HuntRoutePoint(30, 0, 0);
        var settings = new RouteDragOptions(StepDelayMs: 0, AngleStableMs: 0);
        var input = new SimulatedInput(330, 15);
        Check(await Face(input) && input.Moves.Count == 0, "Pre-lock includes the 30-degree yaw and 5-degree pitch boundaries");

        input = new(0, 16);
        Check(await Face(input) && input.Moves.SequenceEqual(
            [(1, -1), (0, -1), (0, -1), (0, -8), (0, -8), (0, -8), (0, -8), (0, -8),
                (0, -7), (0, -7), (0, -7), (0, -7), (0, -7)]),
            "Pitch outside tolerance initiates the exact Roadhog sequence with an aligned yaw");

        input = new(225, 34);
        Check(await Face(input) && input.Moves.SequenceEqual(
            [(-1, -1), (-1, -1), (-1, -1), (-149, -31), (-149, -31), (-148, -31), (-148, -31),
                (-148, -31), (-148, -31), (-148, -31), (-148, -31), (-148, -31), (-148, -30)]),
            "A-to-B wrap uses the shortest yaw and exact combined X/Y steps with separate remainders");

        input = new(300, 30) { YawDegreesPerCount = 4, PitchDegreesPerCount = -4.0 / 3 };
        settings = settings with { Prime = 2, Tail = 1, Gradient = true, MaxStep = 3,
            YawPixelsPerDegree = .25, PitchPixelsPerDegree = .75, InvertPitch = true };
        Check(await Face(input) && input.Moves.SequenceEqual([(-1, 1), (-1, 1), (-1, 1), (-2, 2), (-3, 3),
            (-3, 3), (-2, 2), (-1, 1), (-1, 1)]),
            "Gradient mode preserves each prime, ramp, tail and inverted Y step");

        Task<bool> Face(SimulatedInput device) =>
            new RouteFollower(_ => Task.FromResult(Pose(Points[0], device)), device, dragOptions: settings).FaceAsync(goal, default);
    }

    public static async Task MatchesRoadhogPreciseTurnAsync()
    {
        var input = new SimulatedInput(98, 10);
        var injected = false;
        var follower = new RouteFollower(_ =>
        {
            if (input.Walking && input.Starts == 1 && !injected)
            {
                input.DriftYaw(20);
                input.DriftPitch(4);
                injected = true;
            }
            return Task.FromResult(Pose(input.Starts >= 2 ? Points[1] : new(0, 6, 0), input));
        }, input, dragOptions: new(StepDelayMs: 0, AngleStableMs: 0));
        await follower.ExecuteAsync(Request() with
        {
            Route = new() { MapId = 1, Points = [Points[1]] }, PreciseNavigation = true
        }, default);
        Check(input.Events.Take(4).SequenceEqual(["right-down", "w-down", "w-up", "move"]) && input.Starts == 2,
            "Precise A* uses Roadhog's 10-degree start gate and releases W before a large running yaw correction");
        Check(input.Moves.SequenceEqual(
            [(1, -1), (1, -1), (1, -1), (31, -5), (31, -5), (31, -5), (31, -5), (31, -5),
                (30, -5), (30, -5), (30, -5), (30, -5), (30, -4)]),
            "Fixed restart applies the Roadhog axis gate and the exact combined steps");
    }

    public static async Task MatchesRoadhogMovingStepsAsync()
    {
        var goal = new HuntRoutePoint(0, 100, 0);
        var input = new SimulatedInput(90, 10);
        var staleReturned = false;
        RouteFollowPose? initialMoving = null;
        var follower = new RouteFollower(_ =>
        {
            if (!input.Walking) return Task.FromResult(Pose(Points[0], input));
            if (input.Moves.Count == 0)
            {
                var initial = Pose(new(0, 6, 0), input);
                return Task.FromResult(initialMoving = initial with { Camera = initial.Camera with { Yaw = 92, PitchDown = 16 } });
            }
            if (!staleReturned)
            {
                staleReturned = true;
                return Task.FromResult(initialMoving!);
            }
            var pose = Pose(input.Moves.Count == 4 ? goal : new(0, 6, 0), input);
            return Task.FromResult(pose with { Camera = pose.Camera with { Yaw = 92, PitchDown = 4 } });
        }, input, dragOptions: new(YawPixelsPerDegree: 4, PitchPixelsPerDegree: 1.5));
        await follower.ExecuteAsync(Request() with { Route = new() { MapId = 1, Points = [goal] } }, default);
        Check(staleReturned && input.Moves.SequenceEqual([(3, 0), (0, 3), (1, 0), (0, 2)]),
            "Moving correction rechecks pitch after X and limits both axes to three counts with exact remainders");
    }

    public static async Task AdjustsPitchWithoutReleasingForwardAsync()
    {
        var goal = new HuntRoutePoint(0, 40, 0);
        var options = new RouteDragOptions(PitchPixelsPerDegree: 2, UseWowCameraFeedback: true, PathPollMs: 1);
        foreach (var pitchDrift in new[] { -24, 24 })
        {
            var input = new SimulatedInput(90, 10) { PitchDegreesPerCount = .5 };
            var position = Points[0];
            var reports = new Reports();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var follower = new RouteFollower(_ =>
            {
                if (input.Walking)
                {
                    if (position == Points[0]) input.DriftPitch(pitchDrift);
                    position = position with { Y = Math.Min(position.Y + 1, goal.Y) };
                }
                return Task.FromResult(Pose(position, input));
            }, input, reports, dragOptions: options);

            await follower.ExecuteAsync(new CoordinateRoute(1, Points[0], [goal], 40).ToWalkRequest(), deadline.Token);

            Check(input.Moves.Count > 0 && input.Moves.All(move => move.X == 0 && move.Y * pitchDrift < 0) &&
                Math.Abs(input.Pitch - 10) <= options.PitchTolerance,
                $"The moving character must correct the {pitchDrift} degree pitch drift using vertical input.");
            Check(input.Events.Take(2).SequenceEqual(["right-down", "w-down"]) &&
                input.Events.Skip(2).SkipLast(2).All(action => action == "move") &&
                input.Events.TakeLast(2).SequenceEqual(["w-up", "right-up"]) &&
                reports.Points.Count == 1 && reports.Points[0].Position.Point == goal,
                "Hold W through every pitch correction and release it once at arrival.");
        }
    }

    public static async Task StartsBeforePitchCorrectionAsync()
    {
        var goal = new HuntRoutePoint(0, 40, 0);
        foreach (var mode in new[] { "ordinary", "smooth", "pursuit", "chase" })
        foreach (var drift in new[] { -24, 24 })
        {
            var input = new SimulatedInput(90, 10 + drift) { PitchDegreesPerCount = .5 };
            var position = Points[0];
            var route = new CoordinateRoute(1, position, [goal], 40)
                { SmoothGround = mode == "smooth" ? SmoothExecutionTests.OpenFloor : null };
            var request = route.ToWalkRequest() with
            {
                SmoothPursuit = mode == "pursuit",
                ChaseStartAngle = mode == "chase" ? () => 10 : null
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var follower = new RouteFollower(_ =>
            {
                if (input.Walking) position = position with { Y = Math.Min(position.Y + 1, goal.Y) };
                return Task.FromResult(Pose(position, input));
            }, input, dragOptions: new(PitchPixelsPerDegree: 2, UseWowCameraFeedback: true, PathPollMs: 1)
                { PrecisionTurning = mode != "ordinary" });
            await follower.ExecuteAsync(request, deadline.Token);
            Check(input.Events.Take(2).SequenceEqual(["right-down", "w-down"]) &&
                input.Events.Skip(2).SkipLast(2).All(action => action == "move") &&
                input.Events.TakeLast(2).SequenceEqual(["w-up", "right-up"]) &&
                input.Moves.Count > 0 && input.Moves.All(move => move.X == 0 && move.Y * drift < 0 && Math.Abs(move.Y) <= 3) &&
                Math.Abs(input.Pitch - 10) <= 5, $"{mode} must start before correcting pitch {drift} and keep W held.");
        }
    }

    public static async Task RetriesStationaryTurnAfterMouseResetAsync(bool cancel)
    {
        var input = new SimulatedInput(0, 10) { CameraNeedsRecovery = true };
        var clock = new FastClock();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var disturbed = false;
        var follower = new RouteFollower(_ =>
        {
            if (!disturbed && input.Moves.Count > input.UnchangedCameraMoves)
            {
                disturbed = true;
                input.DriftYaw(-110);
                input.DriftPitch(-35);
                clock.Skip(TimeSpan.FromSeconds(8));
            }
            if (cancel && input.CursorMoves.Count >= 6) stop.Cancel();
            return Task.FromResult(Pose(input.Starts > 0 ? Points[1] : Points[0], input));
        }, input, clock: clock, dragOptions: new(UseWowCameraFeedback: true, StepDelayMs: 0,
            AngleStableMs: 0, AngleChangeTimeoutMs: 0, SettleMs: 0));
        var request = new CoordinateRoute(1, Points[0], [Points[1]], 30).ToWalkRequest();
        if (cancel)
            await ThrowsAsync<OperationCanceledException>(() => follower.ExecuteAsync(request, stop.Token));
        else
            await follower.ExecuteAsync(request, stop.Token);
        Check(disturbed && input.CursorMoves.Count >= 6 && !input.Right && !input.Walking &&
            input.Starts == (cancel ? 0 : 1), "原地转向失控应再次复位，转向耗时不得算作走路受阻，取消应释放输入。");
    }

    public static async Task CachedCameraCannotConfirmTurnAsync()
    {
        var input = new SimulatedInput(0, 10);
        var held = Pose(Points[0], input);
        var follower = new RouteFollower(_ => Task.FromResult(held), input, clock: new FastClock(),
            dragOptions: new(UseWowCameraFeedback: true, StepDelayMs: 0, SettleMs: 0,
                AngleChangeSettleMs: 0, AngleChangeTimeoutMs: 20, AngleStableMs: 10, AngleStableTimeoutMs: 30));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        for (var i = 0; i < 2; i++)
            await ThrowsAsync<CameraFeedbackTimeoutException>(() => follower.FaceAsync(Points[1], stop.Token, precise: true));
        Check(!input.Right && input.CursorMoves.Count == 0, "旧镜头不能被判成转向无响应并复位鼠标。");
        await ThrowsAsync<CameraFeedbackTimeoutException>(() => follower.FaceAsync(
            new(Points[0].X + 10, Points[0].Y, Points[0].Z), stop.Token, precise: true));
    }

    public static async Task RetriesOvershotTurnAsync()
    {
        var movesBeforeWalking = 0;
        var input = new SimulatedInput(0, 10) { AllowCursorReset = true, YawDegreesPerCount = .14 };
        input.Walked += () => movesBeforeWalking = input.Moves.Count;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var follower = new RouteFollower(_ => Task.FromResult(Pose(input.Walking ? Points[1] : Points[0], input)),
            input, clock: new FastClock(), dragOptions: new(StepDelayMs: 0));
        var request = Request() with { Route = new() { MapId = 1, Points = [Points[1]] } };
        await follower.ExecuteAsync(request, stop.Token);
        Check(input.CursorMoves.Count >= 3 && movesBeforeWalking > 26 && input.Events.Count(e => e == "w-down") == 1 &&
            input.Moves.Take(13).Sum(move => move.X) == -990 && input.Moves.Skip(13).Take(13).Sum(move => move.X) == 535,
            "After measurable overshoot the second batch corrects the remaining error before walking");
    }

    public static async Task WowCameraFeedbackConvergesWithoutRockingAsync()
    {
        var goal = new HuntRoutePoint(30, 0, 0);
        var input = new SimulatedInput(180, 10) { AllowCursorReset = true, YawDegreesPerCount = .151, PitchDegreesPerCount = .114 };
        var options = new RouteDragOptions(StepDelayMs: 0, AngleStableMs: 0, YawPixelsPerDegree: 5.8,
            PitchPixelsPerDegree: 8.4, UseWowCameraFeedback: true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var follower = new RouteFollower(_ => Task.FromResult(Pose(input.Walking ? goal : Points[0], input)), input,
            dragOptions: options);
        await follower.ExecuteAsync(Request() with { Route = new() { MapId = 1, Points = [goal] } }, stop.Token);
        var first = input.Moves.Take(13).ToArray();
        Check(first.SequenceEqual(RouteFollower.Chunks(-580).Select(x => (x, 0))) &&
            input.Moves.Skip(13).Take(13).Sum(move => move.X) == -536 &&
            input.Moves.Count <= 39 && input.Moves.All(move => move is { X: < 0, Y: 0 }) &&
            Math.Abs(RouteFollower.ShortestYaw(input.Yaw)) <= 10 && input.Starts == 1,
            "Fixed WoW gains correct a half turn without reversing, and the stable pitch receives no commands.");
    }

    public static async Task WowRouteKeepsGroundedPitchAsync()
    {
        var options = new RouteDragOptions(StepDelayMs: 0, AngleStableMs: 0, YawPixelsPerDegree: 5.8,
            PitchPixelsPerDegree: 8.4, UseWowCameraFeedback: true);
        foreach (var (height, startingPitch, minimum, maximum) in
            new[] { (30m, -38d, 0d, 12d), (-30m, 10d, 29d, 42d) })
        {
            var destination = new HuntRoutePoint(0, 5, height);
            var input = new SimulatedInput(90, startingPitch) { PitchDegreesPerCount = .116 };
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var position = Points[0];
            var follower = new RouteFollower(_ =>
            {
                if (input.Walking)
                {
                    var y = position.Y + .03m;
                    position = destination.Y - y <= .8m ? destination : new(0, y, height * y / destination.Y);
                }
                return Task.FromResult(Pose(position, input));
            }, input, dragOptions: options with { PathPollMs = 1 });
            await follower.ExecuteAsync(Request() with
            {
                Route = new() { MapId = 1, Points = [destination] }, ReachDistance = .8m, PreciseNavigation = true
            }, stop.Token);
            Check(input.Moves.Count > 0 && input.Moves.All(move => move is { X: 0, Y: > 0 }) &&
                input.Pitch >= minimum && input.Pitch <= maximum,
                "Nearby uphill waypoints cannot pull the view upward, and downhill waypoints keep a usable pitch.");
        }
    }

    internal static async Task PrecisionTurningAsync()
    {
        for (var distance = 0; distance <= 1024; distance++)
        {
            var steps = NaturalMotion.MovingSteps(distance, 3).ToArray();
            Check(steps.Sum() == distance && steps.All(n => n is > 0 and <= 3), "跑动自然微调要保持累计位移和单步上限");
        }
        var profile = NaturalMotion.MovingSteps(30, 3).ToArray();
        Check(profile[0] == 1 && profile[^1] == 1 && profile.Max() == 3, "跑动微调首尾减速");
        var calibration = new CameraTurnCalibration { PrecisionTurning = true };
        var options = RouteDragOptions.ForCamera(calibration.Normalize());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        foreach (var delta in new[] { 2d, 12, -45, 90, 180, -125 })
        {
            var device = new SimulatedInput((450 - delta) % 360, 10) { YawDegreesPerCount = 1 / 4.6 };
            var log = new InMemoryAppLogger();
            var follower = new RouteFollower(_ => Task.FromResult(Pose(Points[0], device)), device, dragOptions: options, logger: log);
            Check(await follower.FaceAsync(Points[1], limit.Token, precise: delta < 0) &&
                Math.Abs(RouteFollower.ShortestYaw(device.Yaw - 90)) <= .5 &&
                !device.Right && device.Moves.Count > 0 && device.Moves.All(m => Math.Abs(m.X) <= 8 && m.Y == 0),
                $"精准转向 {delta} 度必须小步修正、松键并落在目标附近");
            var firstPass = log.Entries.First(e => e.EventName == "route.camera.turn").Fields!;
            var planned = (int)firstPass["dx"]!;
            var sent = 0;
            var steps = new List<int>();
            foreach (var move in device.Moves)
            {
                Check(move.X * Math.Sign(planned) > 0 && move.Y == 0, "水平转向不应反向或发送空步");
                steps.Add(Math.Abs(move.X));
                sent += move.X;
                if (sent == planned) break;
            }
            Check(sent == planned && (delta == 2 || (steps[0] < steps.Max() && steps[^1] < steps.Max() &&
                steps[steps.Count / 2] >= steps.Max() - 1)), "自然转向应慢起、加速、减速且准确发送计划位移");
            var result = log.Entries.Single(e => e.EventName == "route.camera.result").Fields!;
            Check(Equals(result["sends"], device.Moves.Count) && Equals(result["outcome"], "aligned") &&
                log.Entries.Where(e => e.EventName == "route.camera.turn").All(e => Equals(e.Fields!["turnId"], result["turnId"])),
                "每次转向汇总实际发送次数并关联各轮修正");
        }
        var stale = new SimulatedInput(0, 10);
        var staleLog = new InMemoryAppLogger();
        var frozen = Pose(Points[0], stale);
        var blocked = new RouteFollower(_ => Task.FromResult(frozen), stale,
            logger: staleLog, dragOptions: options with { AngleChangeTimeoutMs = 60 });
        await ThrowsAsync<CameraFeedbackTimeoutException>(() => blocked.FaceAsync(Points[1], limit.Token));
        Check(!stale.Right && stale.CursorMoves.Count == 0, "旧镜头不能确认转向，也不能触发复位");
        var failure = staleLog.Entries.Single(e => e.EventName == "route.camera.result").Fields!;
        Check((int)failure["staleReads"]! > 0 && Equals(failure["outcome"], "feedback_timeout"), "旧快照超时应可定位");

        var manual = RouteDragOptions.ForCamera(new(5, 7) { PrecisionTurning = true });
        Check(manual.YawPixelsPerDegree == 5 && manual.CorrectionCountsPerDegree == 5 &&
            manual.PitchPixelsPerDegree == 7 && !RouteDragOptions.ForCamera(default).PrecisionTurning,
            "手填比例覆盖精准转向初转和补转，旧配置沿用原模式");
        var walk = new SimulatedInput(82, -10) { YawDegreesPerCount = .2, PitchDegreesPerCount = 1d / 7 };
        var path = new RouteFollower(_ => Task.FromResult(Pose(walk.Walking ? Points[1] : Points[0], walk)),
            walk, dragOptions: manual);
        await path.ExecuteAsync(Request() with { Route = new() { MapId = 1, Points = [Points[1]] } }, limit.Token);
        Check(walk.Starts == 1 && !walk.Right && !walk.Walking && Math.Abs(walk.Yaw - 90) <= .5 &&
            Math.Abs(walk.Pitch - 10) <= 5 && walk.Moves.All(m => Math.Max(Math.Abs(m.X), Math.Abs(m.Y)) <= 8),
            "精准跑图应先校准双轴再起步，结束释放 W 和右键");

        using var cancel = new CancellationTokenSource();
        var interrupted = new SimulatedInput(0, 10);
        var turn = new RouteFollower(_ => Task.FromResult(Pose(Points[0], interrupted)), interrupted,
            dragOptions: options, onCameraInput: cancel.Cancel);
        await ThrowsAsync<OperationCanceledException>(() => turn.FaceAsync(Points[1], cancel.Token));
        Check(!interrupted.Right && interrupted.Moves.Count == 1, "取消时松开右键，不补发余下位移");
    }

    public static async Task ManualCameraCalibrationControlsDragAsync()
    {
        var defaults = RouteDragOptions.ForCamera(default);
        var partial = RouteDragOptions.ForCamera(new(8, null));
        Check(partial.YawPixelsPerDegree == 8 && partial.PitchPixelsPerDegree == defaults.PitchPixelsPerDegree,
            "Leaving one field blank keeps the fixed default on that axis.");

        await CheckFixedDragAsync(RouteDragOptions.ForCamera(new(8, 7.5m)));
        await CheckFixedDragAsync(defaults with { YawPixelsPerDegree = 8, PitchPixelsPerDegree = 7.5 });
    }

    private static async Task CheckFixedDragAsync(RouteDragOptions calibration)
    {
        var goal = new HuntRoutePoint(30, 0, 0);
        var input = new SimulatedInput(180, -20) { AllowCursorReset = true, YawDegreesPerCount = .115, PitchDegreesPerCount = .08 };
        var options = calibration with
        {
            Prime = 3, Tail = 0, Gradient = false, StepDelayMs = 0, AngleStableMs = 0, MaxPasses = 2,
            UseWorldPitch = false, TargetPitch = 10, InvertPitch = false, PathYawTolerance = 10, PitchTolerance = 5
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var follower = new RouteFollower(_ => Task.FromResult(Pose(input.Walking ? goal : Points[0], input)), input,
            dragOptions: options);
        await follower.ExecuteAsync(Request() with { Route = new() { MapId = 1, Points = [goal] } }, stop.Token);
        var expected = RouteFollower.Chunks(-800).Zip(RouteFollower.Chunks(225))
            .Concat(RouteFollower.Chunks(-704).Zip(RouteFollower.Chunks(90)));
        Check(input.Moves.SequenceEqual(expected) && input.Starts == 1,
            "Both drag batches use the configured per-axis calibration after reading the actual angles.");
    }

    public static async Task PublishesTrustedPoseAsync()
    {
        var process = new RouteProcess(123, 0x10000);
        var input = new SimulatedInput(90, 10);
        var first = Pose(Points[0], input);
        var actor = new RouteActor(process, 1, 2, 0x10000, first.Position.MapId);
        var samples = new Queue<RouteFollowObservation>([
            new(process, actor, new(first.Position, first.Camera, null)),
            new(process, actor, new(first.Position, null, false)),
            new(process, actor, null),
            new(process, actor, new(first.Position with { Point = Points[1] }, null, null)),
            new(process, actor with { Map = actor.Map + 1 }, null)]);
        var provider = new RouteFollowSnapshotProvider(samples.Dequeue);
        Check(await provider.ReadAsync(CancellationToken.None) == first, "Publish initial pose");
        using var deadline = new CancellationTokenSource(1000);
        var partial = await provider.ReadAsync(deadline.Token);
        Check(partial.Position.Point == Points[1] && partial.Camera == first.Camera, "Healthy position and last camera retain their capture times");
        var sequence = new Queue<RouteFollowObservation>([
            new(process, actor, new(first.Position, first.Camera, false)),
            new(process, actor, new(first.Position, null, false)),
            new(process, actor, new(first.Position with { Point = Points[1] }, first.Camera with { Yaw = 36 }, null))
        ]);
        var feedback = new RouteFollowSnapshotProvider(sequence.Dequeue);
        await feedback.ReadAsync(deadline.Token);
        var confirmed = await feedback.ReadActionAsync(deadline.Token);
        Check(confirmed.Camera.Yaw == 36 && confirmed.Position.Point == Points[1] && sequence.Count == 0,
            "执行中的移动反馈只累计当前请求的姿态字段");
        await ThrowsAsync<InvalidOperationException>(() => provider.ReadAsync(CancellationToken.None));
        await ThrowsAsync<InvalidOperationException>(() => provider.ReadAsync(CancellationToken.None));
    }

    public static async Task LoopsAndReversesAsync()
    {
        await FollowAsync(false, [1, 2, 3, 1, 2, 3]);
        await FollowAsync(true, [1, 2, 3, 2, 1, 2]);

        static async Task FollowAsync(bool reverse, int[] expected)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var input = new SimulatedInput(90, 10);
            var observed = 0;
            var reports = new Reports(_ => { if (++observed == expected.Length) stop.Cancel(); });
            var follower = new RouteFollower(_ => Task.FromResult(Pose(Points[expected[input.Starts] - 1], input)), input, reports);
            var request = Request() with { Route = new() { Points = Points, MapId = 1, Loop = true, ReverseAtEnd = reverse } };
            await ThrowsAsync<OperationCanceledException>(() => follower.ExecuteAsync(request, stop.Token));
            Check(reports.Points.Select(p => p.PointNumber).SequenceEqual(expected), "Expected repeated waypoint order");
            Check(input.Events.Count(e => e == "right-down") == 1 && input.Events.Count(e => e == "right-up") == 1 &&
                input.Events.Count(e => e == "w-up") == expected.Length - 1 && !input.Right && !input.Walking,
                "Every reached segment releases W, and cancellation releases the right button");
        }
    }

    public static async Task ReleasesDmaLeaseAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-loop-lease-");
        try
        {
            var path = Path.Combine(root.FullName, "device-leases.json");
            var guard = new DeviceProbeGuard(path, @"Local\WOWwow.Tests.Lease." + Guid.NewGuid());
            var binding = new HardwareProfile(Guid.NewGuid(), "sample", "usb-1", "instance", "fixture", "fpga://devindex=1",
                new("127.0.0.1", 1, "00000000"));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var run = guard.UseDmaLeaseAsync(binding, root.FullName, async token =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            }, stop.Token);
            try
            {
                await entered.Task.WaitAsync(stop.Token);
                var active = await guard.ReadDmaOccupancyAsync(stop.Token);
                Check(active.Single().Endpoint == binding.DmaReadEndpoint && File.ReadAllText(path).Contains("\"VmmDeviceName\""),
                    "Enumerate the Roadhog-compatible lease while an execution is active");
                var same = await guard.ForDmaAsync(binding.DmaReadEndpoint, _ => Task.FromResult(new ConnectionCheck(true, "")), stop.Token);
                var other = await guard.ForDmaAsync("fpga://devindex=2", _ => Task.FromResult(new ConnectionCheck(true, "")), stop.Token);
                Check(!same.Passed && other.Passed, "Only the chosen DMA endpoint is unavailable");
            }
            finally
            {
                stop.Cancel();
                await ThrowsAsync<OperationCanceledException>(() => run);
            }
            Check((await guard.ReadDmaOccupancyAsync(CancellationToken.None)).Count == 0, "Cancel clears the device lease");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task<int> LiveAsync(string accountName, string routeName, bool fromStart, int rounds = 1)
    {
        var progressTimeout = TimeSpan.FromSeconds(75);
        using var deadline = new CancellationTokenSource(progressTimeout);
        ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; deadline.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var paths = WowDataPaths.Current;
            var account = new JsonAccountProfileStore(paths.Accounts).Load().Single(profile => profile.Name == accountName);
            var automation = account.Automation ?? throw new InvalidOperationException("账号缺少路径设置。");
            var route = new[] { automation.ReviveRoute, automation.HuntRoute }.First(settings => settings.Name == routeName);
            var saved = new JsonSharedRouteStore(paths.SharedRoutes).Load().Single(item => item.Name == routeName);
            Check(route.Points.Count == 3 && route.MapId.HasValue && route.MapId == saved.MapId &&
                route.Points.Select(p => (p.X, p.Y, p.Z)).SequenceEqual(saved.Points.Select(p => (p.X, p.Y, p.Z))),
                "实测限于账号已保存并与共享库一致的三点路径。");
            var executable = Path.Combine(AppContext.BaseDirectory, "WOWwow.Hardware.exe");
            var guard = new DeviceProbeGuard();
            var hardware = new HardwareSetup(new JsonHardwareProfileStore(paths.Hardware), new WindowsHardwareDevices(executable, guard));
            var reader = new DmaGameSnapshotReader(hardware, guard, executable);
            var loop = rounds > 1;
            var pointCount = route.Points.Count;
            var expected = checked(rounds * pointCount);
            var reached = 0;
            using var trial = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var reports = new Reports(p =>
            {
                var xyz = p.Position.Point;
                var round = reached / pointCount + 1;
                if (loop && p.PointNumber != reached % pointCount + 1)
                    throw new InvalidOperationException("实测到点顺序与路线不一致。");
                Console.WriteLine($"第 {round}/{rounds} 轮，到达点 {p.PointNumber}/{p.PointCount}，距离 {p.Distance:F2} 米，地图 {p.Position.MapId}，XYZ ({xyz.X:F3}, {xyz.Y:F3}, {xyz.Z:F3})");
                reached++;
                if (loop && reached == expected) trial.Cancel();
                else if (loop && !deadline.IsCancellationRequested) deadline.CancelAfter(progressTimeout);
            });
            Console.WriteLine($"执行「{route.Name}」{rounds} 轮、每轮 {pointCount} 点，地图 {route.MapId}，到点半径 {automation.PathReachDistance} 米，{(fromStart ? "从首点" : "从最近点")}开始。");
            try
            {
                await new DmaRouteExecutor(reader, guard, executable)
                    .ExecuteAsync(account, new(route with { Loop = loop, ReverseAtEnd = false }, automation.PathReachDistance, fromStart),
                        reports, trial.Token);
                Console.WriteLine($"路径已完成，键鼠已释放，共到达 {reports.Points.Count} 点。");
            }
            catch (OperationCanceledException) when (loop && reached == expected && !deadline.IsCancellationRequested)
            {
                Console.WriteLine($"{rounds} 轮实测完成，已停止并释放键鼠和设备占用。");
            }
            return reached == expected &&
                reports.Points.Select((p, index) => p.PointNumber == index % pointCount + 1).All(inOrder => inOrder) ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static RouteExecutionRequest Request() => new(new() { Points = Points, MapId = 1, Loop = false, ReverseAtEnd = true }, 5);

    private static RouteFollowPose Pose(HuntRoutePoint point, SimulatedInput input, uint map = 1, bool dead = false)
    {
        var now = DateTimeOffset.UtcNow;
        return new(new(map, point, now), new(input.Yaw, input.Pitch, now), dead);
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Reports(Action<RouteExecutionProgress>? report = null) : IProgress<RouteExecutionProgress>
    {
        public List<RouteExecutionProgress> Points { get; } = [];
        public void Report(RouteExecutionProgress value) { Points.Add(value); report?.Invoke(value); }
    }

    private sealed class FastClock : TimeProvider
    {
        private readonly long _origin = TimeProvider.System.GetTimestamp();
        private long _offset;
        internal void Skip(TimeSpan duration) => _offset += (long)(duration.TotalSeconds * TimestampFrequency);
        public override long GetTimestamp() => (TimeProvider.System.GetTimestamp() - _origin) * 20 + _offset;
    }

    internal class SimulatedInput(double yaw, double pitch) : IKeyboardInput
    {
        public double Yaw { get; private set; } = yaw;
        public double Pitch { get; private set; } = pitch;
        public List<string> Events { get; } = [];
        public List<(int X, int Y)> Moves { get; } = [];
        public bool Walking { get; private set; }
        private bool _middle;
        public bool Right { get; private set; }
        public int Starts { get; private set; }
        public Action? OnWalk { get; init; }
        public double YawDegreesPerCount { get; init; } = 1.0 / 11;
        public double PitchDegreesPerCount { get; init; } = 1.0 / 13;
        public event Action? Walked;
        public bool RejectWalk { get; init; }
        public bool RejectFirstDrag { get; init; }
        public bool AllowCursorReset { get; init; }
        public bool CameraNeedsRecovery { get; init; }
        public List<(int X, int Y)> CursorMoves { get; } = [];
        public int UnchangedCameraMoves { get; private set; }

        public void DriftYaw(double degrees) => Yaw = (Yaw + degrees) % 360;
        public void DriftPitch(double degrees) => Pitch += degrees;

        public Task<OperationResult> KeyDownAsync(string key, CancellationToken token)
            => StartWalk("w-down");

        private Task<OperationResult> StartWalk(string name)
        {
            Walking = true;
            Starts++;
            OnWalk?.Invoke();
            Walked?.Invoke();
            Add(name);
            return Task.FromResult(RejectWalk ? OperationResult.Fail("No ACK") : OperationResult.Ok());
        }

        public Task<OperationResult> KeyUpAsync(string key, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Walking = false;
            return Add("w-up");
        }

        public Task<OperationResult> MouseDownAsync(InputMouseButton button, CancellationToken token)
        {
            if (button == InputMouseButton.Middle)
            {
                Check(!Right, "前进前先松开原地转向的右键");
                _middle = true;
                return StartWalk("middle-down");
            }
            Right = true;
            return Add("right-down");
        }

        public Task<OperationResult> MouseUpAsync(InputMouseButton button, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (button == InputMouseButton.Middle)
            {
                Walking = _middle = false;
                return Add("middle-up");
            }
            Right = false;
            return Add("right-up");
        }

        public Task<OperationResult> MoveMouseRelativeAsync(int x, int y, CancellationToken token)
        {
            if (!Right && !_middle && (CameraNeedsRecovery || AllowCursorReset || RejectFirstDrag))
            {
                CursorMoves.Add((x, y));
                return Add("cursor-move");
            }
            Check(Right || _middle, "Camera input requires a held mouse button");
            Moves.Add((x, y));
            if (RejectFirstDrag && Moves.Count == 1) return Task.FromResult(OperationResult.Fail("No ACK"));
            if (CameraNeedsRecovery && CursorMoves.Count == 0)
            {
                UnchangedCameraMoves++;
                return Add("move");
            }
            Yaw = (Yaw - x * YawDegreesPerCount + 360) % 360;
            Pitch = Math.Clamp(Pitch + y * PitchDegreesPerCount, -40, 88);
            return Add("move");
        }

        public Task<OperationResult> PressKeyAsync(string key, TimeSpan hold, CancellationToken token) => Add(key);
        public Task<OperationResult> ScrollMouseAsync(int delta, CancellationToken token) => Add("scroll");

        private Task<OperationResult> Add(string name)
        {
            Events.Add(name);
            return Task.FromResult(OperationResult.Ok());
        }
    }

    private sealed class ResettableNavigationInput() : SimulatedInput(90, 10), IInputStateReset
    {
        public int Resets { get; private set; }
        public Task<OperationResult> ReleaseAllAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Resets++;
            return Task.FromResult(OperationResult.Ok());
        }
    }
}
