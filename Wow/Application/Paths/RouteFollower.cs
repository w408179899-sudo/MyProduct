using Wow.Application.Hunting;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Diagnostics;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower(
    Func<CancellationToken, Task<RouteFollowPose>> read,
    IKeyboardInput input,
    IProgress<RouteExecutionProgress>? progress = null,
    TimeProvider? clock = null,
    RouteDragOptions? dragOptions = null,
    RouteCameraInputState? cameraInput = null,
    IAppLogger? logger = null, Action? onCameraInput = null, Action? onRouteTurn = null,
    Func<HuntRoutePoint, double, CancellationToken, Task>? randomJump = null, HuntActionEngine? actions = null)
{
    private TimeSpan PollInterval => TimeSpan.FromMilliseconds(_drag.PathPollMs);
    private static readonly TimeSpan StuckTime = TimeSpan.FromMilliseconds(2500);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private bool _forward;
    internal bool HasForwardInput => _forward && _cameraInput.RightDown;

    public async Task ExecuteAsync(RouteExecutionRequest request, CancellationToken token)
    {
        var points = request.Route.Points.ToArray();
        if (points.Length == 0 || request.ReachDistance <= 0)
            throw new ArgumentException("请先录制路径点并设置有效的到点距离。", nameof(request));
        var refreshRoute = request.RefreshRoute;
        var activeWalk = request;
        Exception? failure = null;
        try
        {
            var pose = await read(token).ConfigureAwait(false);
            var map = request.Route.MapId ?? pose.Position.MapId;
            ValidatePose(pose, map);
            var index = request.FromStart ? 0 :
                Enumerable.Range(0, points.Length).MinBy(candidate => Distance(pose.Position.Point, points[candidate]));
            request.WaypointChanged?.Invoke(points, index);
            var direction = 1;
            var loop = request.Route.Loop && points.Length > 1;
            var precise = request.PreciseNavigation;
            var forwardProgressTimeout = precise ? request.PreciseProgressTimeout ?? StuckTime : StuckTime;
            var waypointAdvanceTimeout = request.PreciseProgressTimeout ?? TimeSpan.FromSeconds(7);
            while (true)
            {
                var target = points[index];
                var cornerReach = index == points.Length - 1 ? null : activeWalk.CornerReachOverride?.Invoke(index);
                var checkHeight = precise && (cornerReach.HasValue || activeWalk.IsOrdinaryPlannedCorner?.Invoke(index) != true);
                var reach = (double)(index == points.Length - 1 ? request.ReachDistance :
                    cornerReach ?? activeWalk.CornerReachDistance ?? request.ReachDistance);
                var bestDistance = Distance(pose.Position.Point, target);
                var jumps = randomJump is not null && !activeWalk.JumpWaypoints.Contains(index)
                    ? actions?.StartSegment(bestDistance - reach, token) : null;
                var lastAdvance = _clock.GetTimestamp();
                var progressPoint = pose.Position.Point;
                var lastProgress = _clock.GetTimestamp();
                var lastJump = lastProgress;
                var jumpsWithoutProgress = 0;
                HuntRoutePoint? previousForwardPoint = null;
                var crossedDuringAdjustment = false;
                var finalPoint = !loop && index == points.Length - 1;
                var jumpPending = activeWalk.JumpWaypoints.Contains(index);
                if (jumpPending) await StopForwardAsync(token).ConfigureAwait(false);
                CoordinateRoute? replacement;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    ValidatePose(pose, map);
                    var current = pose.Position.Point;
                    if (request.MovingTarget?.Invoke() is { } latest && latest != target)
                    {
                        // Measure the player's progress independently of the target's movement.
                        bestDistance += Distance(current, latest) - Distance(current, target);
                        target = latest;
                        points[index] = target;
                        request.WaypointChanged?.Invoke(points, index);
                        crossedDuringAdjustment = false;
                        previousForwardPoint = null;
                    }
                    var distance = Distance(current, target);
                    var reached = Reached(current, target, distance, reach, checkHeight) ||
                        precise && (crossedDuringAdjustment ||
                            previousForwardPoint is { } from && CrossedArrivalRadius(from, current, target, reach, checkHeight));
                    replacement = refreshRoute?.Invoke(pose.Position, finalPoint && reached, token);
                    if (replacement is not null) break;
                    if (reached)
                    {
                        if (refreshRoute is null || finalPoint)
                            await StopForwardAsync(token, refreshRoute is null ? null : "route_end").ConfigureAwait(false);
                        if (precise && finalPoint && refreshRoute is null)
                            pose = await ConfirmNavigationStopAsync(pose, map, token).ConfigureAwait(false);
                        progress?.Report(new(index + 1, points.Length, Distance(pose.Position.Point, target), pose.Position));
                        break;
                    }
                    if (precise)
                    {
                        if (distance <= reach && _clock.GetElapsedTime(lastAdvance) >= StuckTime)
                            throw Blocked("waypoint_height", "角色与航点高度不符，寻路已停止。", lastAdvance);
                        if (distance < bestDistance - 0.15)
                        {
                            bestDistance = distance;
                            lastAdvance = _clock.GetTimestamp();
                        }
                        if (_clock.GetElapsedTime(lastAdvance) >= waypointAdvanceTimeout)
                            throw Blocked("waypoint_not_approached", "角色无法继续向航点前进，寻路已停止。", lastAdvance);
                        if (distance <= reach)
                        {
                            await StopForwardAsync(token, refreshRoute is null ? null : "waypoint_height").ConfigureAwait(false);
                            previousForwardPoint = null;
                            await Delay(PollInterval, token).ConfigureAwait(false);
                            pose = await read(token).ConfigureAwait(false);
                            continue;
                        }
                    }

                    var errors = AngleErrors(pose, target);
                    var chaseAngle = _drag.PrecisionTurning && finalPoint && !jumpPending
                        ? request.ChaseStartAngle?.Invoke() : null;
                    var startAngle = chaseAngle ?? 0;
                    var restartAngle = Math.Max(startAngle, _drag.RestartYawThreshold);
                    var restart = _forward && Math.Abs(errors.Yaw) > restartAngle;
                    if (restart)
                    {
                        await StopForwardAsync(token, refreshRoute is null ? null : "turn").ConfigureAwait(false);
                        previousForwardPoint = null;
                    }
                    if (!_forward)
                    {
                        await EnsureRightMouseDownAsync(token).ConfigureAwait(false);
                        if (startAngle > 0 ? Math.Abs(errors.Yaw) > startAngle : restart || !WithinTurnTolerance(errors, _drag.PathYawTolerance))
                        {
                            var tolerance = Math.Min(_drag.TurnYawTolerance, _drag.PathYawTolerance);
                            var turnStarted = _clock.GetTimestamp();
                            var turn = await TraceTurnAsync("route", target,
                                () => AlignAsync(target, map, tolerance, fixedMove: restart, token, startAngle: startAngle), result => result.Aligned)
                                .ConfigureAwait(false);
                            pose = turn.Pose;
                            if (!turn.Aligned)
                            {
                                await Delay(PollInterval, token).ConfigureAwait(false);
                                pose = await read(token).ConfigureAwait(false);
                            }
                            // The waypoint deadline measures walking, excluding stationary mouse recovery.
                            lastAdvance += _clock.GetTimestamp() - turnStarted;
                            if (!turn.Aligned) continue;
                        }
                        var remaining = Distance(pose.Position.Point, target);
                        if (remaining <= reach)
                            continue;
                        _forward = true;
                        Check(await input.KeyDownAsync("W", token).ConfigureAwait(false), "按下 W");
                        if (jumpPending)
                        {
                            Check(await input.PressKeyAsync("Space", TimeSpan.FromMilliseconds(55), token).ConfigureAwait(false), "按下空格");
                            jumpPending = false;
                        }
                        if (refreshRoute is not null) logger?.Info("route.forward.down");
                        progressPoint = pose.Position.Point;
                        lastJump = lastProgress = _clock.GetTimestamp();
                        jumpsWithoutProgress = 0;
                    }
                    else
                    {
                        if (chaseAngle.HasValue || distance > _drag.DisableMovingAdjustmentDistance)
                        {
                            var movingTolerance = chaseAngle.HasValue ? request.CombatYawTolerance : _drag.MovingYawTolerance;
                            (pose, crossedDuringAdjustment) = await TraceTurnAsync("moving", target,
                                () => AdjustWhileMovingAsync(pose, target, reach, map, precise, checkHeight, restartAngle, movingTolerance, chaseAngle.HasValue, token), _ => true, pose)
                                .ConfigureAwait(false);
                            current = pose.Position.Point;
                            var remaining = Distance(current, target);
                            if (crossedDuringAdjustment || remaining <= reach ||
                                Math.Abs(AngleErrors(pose, target).Yaw) > restartAngle) continue;
                        }
                        var now = _clock.GetTimestamp();
                        if (Distance(current, progressPoint) >= 0.5)
                        {
                            progressPoint = current;
                            lastProgress = now;
                            jumpsWithoutProgress = 0;
                            if (jumps is not null && Math.Abs(AngleErrors(pose, target).Yaw) <= _drag.MovingYawTolerance &&
                                jumps.Take(Distance(current, target) - reach, _clock.GetElapsedTime(lastJump, now)))
                            {
                                await randomJump!(target, reach, token).ConfigureAwait(false);
                                lastJump = now;
                            }
                        }
                        if (_clock.GetElapsedTime(lastProgress, now) >= forwardProgressTimeout &&
                            _clock.GetElapsedTime(lastJump, now) >= forwardProgressTimeout)
                        {
                            if (precise) throw Blocked("no_forward_progress", "角色停止前进，寻路已停止。", lastProgress);
                            if (jumpsWithoutProgress == 2)
                                throw Blocked("jump_recovery_exhausted", "跳跃脱困两次后角色仍未前进，路径已停止。", lastProgress);
                            lastJump = now;
                            Check(await input.PressKeyAsync("Space", TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false), "按下空格");
                            jumpsWithoutProgress++;
                        }
                    }
                    previousForwardPoint = precise && _forward ? pose.Position.Point : null;
                    await Delay(PollInterval, token).ConfigureAwait(false);
                    pose = await read(token).ConfigureAwait(false);
                }

                RouteWalkBlockedException Blocked(string reason, string message, long lastProgressAt)
                {
                    if (logger is not null)
                    {
                        var point = pose.Position.Point;
                        logger.Warn("route.walk_blocked", new Dictionary<string, object?>
                        {
                            ["reason"] = reason, ["mapId"] = map, ["waypoint"] = index + 1, ["waypointCount"] = points.Length,
                            ["currentX"] = point.X, ["currentY"] = point.Y, ["currentZ"] = point.Z,
                            ["targetX"] = target.X, ["targetY"] = target.Y, ["targetZ"] = target.Z,
                            ["distanceToWaypoint"] = Distance(point, target), ["heightDelta"] = target.Z - point.Z,
                            ["reach"] = reach, ["yawError"] = AngleErrors(pose, target).Yaw,
                            ["idleMs"] = _clock.GetElapsedTime(lastProgressAt).TotalMilliseconds, ["forwardHeld"] = _forward,
                            ["precise"] = precise, ["jumps"] = jumpsWithoutProgress
                        });
                    }
                    return new RouteWalkBlockedException(message)
                    {
                        BlockedWaypoint = reason == "no_forward_progress" ? target : null,
                        StalledHeading = reason is "jump_recovery_exhausted" or "waypoint_not_approached" ? target : null
                    };
                }

                if (replacement is not null)
                {
                    if (replacement.Waypoints.Count == 0) return;
                    points = replacement.Waypoints.ToArray();
                    activeWalk = replacement.ToWalkRequest(request.NavigationReach);
                    index = 0;
                    request.WaypointChanged?.Invoke(points, index);
                    continue;
                }

                var next = index + direction;
                if (next < 0 || next >= points.Length)
                {
                    if (!loop) break;
                    if (request.Route.ReverseAtEnd)
                    {
                        direction = -direction;
                        next = index + direction;
                    }
                    else
                        next = 0;
                }

                index = next;
                request.WaypointChanged?.Invoke(points, index);
                token.ThrowIfCancellationRequested();
                if (loop) await Delay(PollInterval, token).ConfigureAwait(false);
                if (refreshRoute is null) pose = await read(token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            try { await ReleaseAsync(refreshRoute is null ? null : "route_exit").ConfigureAwait(false); }
            catch (Exception releaseError) when (failure is not null)
            {
                throw new InvalidOperationException("路径执行中断，且未能确认按键已释放。", new AggregateException(failure, releaseError));
            }
        }
    }

    private async Task<(RouteFollowPose Pose, bool CrossedWaypoint)> AdjustWhileMovingAsync(RouteFollowPose pose, HuntRoutePoint target,
        double reach, uint map, bool precise, bool checkHeight, double restartAngle, double yawTolerance, bool chasing, CancellationToken token)
    {
        const int maxStepCounts = 3;
        var errors = AngleErrors(pose, target);
        var remainingX = Math.Abs(errors.Yaw) > yawTolerance
            ? Math.Abs(DragX(errors.Yaw / 2, _drag.YawPixelsPerDegree, false)) : 0;
        var remainingY = Math.Abs(errors.Pitch) > _drag.PitchTolerance
            ? Math.Abs(DragY(errors.Pitch / 2, _drag.PitchPixelsPerDegree, false, invert: _drag.InvertPitch)) : 0;
        using var xs = _drag.PrecisionTurning ? NaturalMotion.MovingSteps(remainingX, maxStepCounts).GetEnumerator() : null;
        using var ys = _drag.PrecisionTurning ? NaturalMotion.MovingSteps(remainingY, maxStepCounts).GetEnumerator() : null;
        static int NextStep(IEnumerator<int>? steps, int remaining) =>
            steps?.MoveNext() == true ? steps.Current : Math.Min(maxStepCounts, remaining);

        while (remainingX > 0 || remainingY > 0)
        {
            if (!CanAdjust()) break;
            var moved = false;
            if (remainingX > 0 && Math.Abs(errors.Yaw) > yawTolerance)
            {
                var dx = Math.Sign(DragX(errors.Yaw, _drag.YawPixelsPerDegree, false)) * NextStep(xs, remainingX);
                if (await SendAndReadAsync(dx, 0).ConfigureAwait(false)) return (pose, true);
                remainingX -= Math.Abs(dx);
                moved = true;
            }

            if (!CanAdjust()) break;
            if (remainingY > 0 && Math.Abs(errors.Pitch) > _drag.PitchTolerance)
            {
                var dy = Math.Sign(DragY(errors.Pitch, _drag.PitchPixelsPerDegree, false, invert: _drag.InvertPitch)) *
                    NextStep(ys, remainingY);
                if (await SendAndReadAsync(0, dy).ConfigureAwait(false)) return (pose, true);
                remainingY -= Math.Abs(dy);
                moved = true;
            }
            if (!moved) break;
        }
        return (pose, false);

        bool CanAdjust()
        {
            errors = AngleErrors(pose, target);
            return !Reached(pose.Position.Point, target, Distance(pose.Position.Point, target), reach, checkHeight) &&
                Math.Abs(errors.Yaw) <= restartAngle && !WithinTurnTolerance(errors, yawTolerance, chasing);
        }

        async Task<bool> SendAndReadAsync(int dx, int dy)
        {
            var before = pose;
            _turn?.BeginPass(dx, dy, false);
            await SendCameraStepAsync(dx, dy, token).ConfigureAwait(false);
            if (_turn != null) _turn.Stats.Stage = "feedback";
            var started = _clock.GetTimestamp();
            do
            {
                pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
                if (precise && CrossedArrivalRadius(before.Position.Point, pose.Position.Point, target, reach, checkHeight)) return true;
                if (pose.Camera.CapturedAt != before.Camera.CapturedAt ||
                    Reached(pose.Position.Point, target, Distance(pose.Position.Point, target), reach, checkHeight)) break;
                if (_clock.GetElapsedTime(started).TotalMilliseconds >= _drag.AdjustPollWaitMs) break;
                await DelayMs(1, token).ConfigureAwait(false);
            } while (true);
            return false;
        }
    }

    private async Task StopForwardAsync(CancellationToken token, string? reason = null)
    {
        if (!_forward) return;
        Check(await input.KeyUpAsync("W", token).ConfigureAwait(false), "松开 W");
        _forward = false;
        if (reason is not null) logger?.Info("route.forward.up", new Dictionary<string, object?> { ["reason"] = reason });
    }

    private async Task ReleaseAsync(string? forwardReason = null, bool forceRightUp = false)
    {
        var ownsRight = _cameraInput.RightDown && (forceRightUp || !_cameraInput.KeepRightDown);
        if (!_forward && !ownsRight) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            try
            {
                await StopForwardAsync(timeout.Token, forwardReason).ConfigureAwait(false);
            }
            finally
            {
                if (ownsRight)
                {
                    Check(await input.MouseUpAsync(InputMouseButton.Right, timeout.Token).ConfigureAwait(false), "松开鼠标右键");
                    _cameraInput.RightDown = false;
                }
            }
        }
        catch when (input is IInputStateReset)
        {
            using var reset = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            Check(await ((IInputStateReset)input).ReleaseAllAsync(reset.Token).ConfigureAwait(false), "释放键鼠状态");
            _forward = false;
            _cameraInput.Clear();
        }
    }

    private static void Check(OperationResult result, string action)
    {
        if (!result.Success) throw new InvalidOperationException(action + "失败。");
    }

    private static void ValidatePose(RouteFollowPose pose, uint map)
    {
        if (pose.Position.MapId != map) throw new InvalidOperationException("当前地图与执行路径不一致。");
        if (pose.IsDead) throw new InvalidOperationException("角色已死亡，路径执行停止。");
    }

    private Task Delay(TimeSpan delay, CancellationToken token) => Task.Delay(delay, _clock, token);

    internal static double ShortestYaw(double degrees)
    {
        degrees %= 360;
        if (degrees > 180) return degrees - 360;
        if (degrees <= -180) return degrees + 360;
        return degrees;
    }

    internal static double Distance(HuntRoutePoint current, HuntRoutePoint target)
    {
        var x = (double)(target.X - current.X);
        var y = (double)(target.Y - current.Y);
        return Math.Sqrt(x * x + y * y);
    }

    private static bool Reached(HuntRoutePoint current, HuntRoutePoint target, double distance, double reach, bool checkHeight) =>
        distance <= reach && (!checkHeight || Math.Abs(current.Z - target.Z) <= NavigationHeightTolerance);

    private (double Yaw, double Pitch) TargetAngles(HuntRoutePoint current, HuntRoutePoint target, double distance,
        bool routeMovement)
    {
        var yaw = Math.Atan2((double)(target.Y - current.Y), (double)(target.X - current.X)) * 180 / Math.PI;
        var pitch = _drag.UseWorldPitch
            ? Math.Clamp(Math.Atan2((double)(current.Z - target.Z), Math.Max(.001, distance)) * 180 / Math.PI + 10,
                Math.Min(_drag.MinTargetPitch, _drag.MaxTargetPitch), Math.Max(_drag.MinTargetPitch, _drag.MaxTargetPitch))
            : _drag.TargetPitch;
        if (_drag.UseWowCameraFeedback) pitch = routeMovement ? Math.Clamp(pitch, 5, 35) : Math.Clamp(pitch, -15, 45);
        return (yaw, pitch);
    }
}
