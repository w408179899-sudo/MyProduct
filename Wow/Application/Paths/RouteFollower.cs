using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower(
    Func<CancellationToken, Task<RouteFollowPose>> read,
    IKeyboardInput input,
    IProgress<RouteExecutionProgress>? progress = null,
    TimeProvider? clock = null,
    RouteDragOptions? dragOptions = null)
{
    private const double StartingYawTolerance = 10;
    private const double MovingYawTolerance = 1.5;
    private const double RestartYawThreshold = 15;
    private const double MovingAdjustmentDistance = 15;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan StuckTime = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan MovementTick = TimeSpan.FromMilliseconds(80);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private bool _right;
    private bool _forward;

    public async Task ExecuteAsync(RouteExecutionRequest request, CancellationToken token)
    {
        var points = request.Route.Points.ToArray();
        if (points.Length == 0 || request.ReachDistance <= 0)
            throw new ArgumentException("请先录制路径点并设置有效的到点距离。", nameof(request));
        Exception? failure = null;
        try
        {
            var pose = await read(token).ConfigureAwait(false);
            var map = request.Route.MapId ?? pose.Position.MapId;
            ValidatePose(pose, map);
            var index = request.FromStart ? 0 :
                Enumerable.Range(0, points.Length).MinBy(candidate => Distance(pose.Position.Point, points[candidate]));
            var direction = 1;
            var loop = request.Route.Loop && points.Length > 1;
            var precise = request.PreciseNavigation;
            while (true)
            {
                var target = points[index];
                var reach = (double)(index < points.Length - 1 ? request.CornerReachDistance ?? request.ReachDistance : request.ReachDistance);
                var bestDistance = Distance(pose.Position.Point, target);
                var lastAdvance = _clock.GetTimestamp();
                var progressPoint = pose.Position.Point;
                var lastProgress = _clock.GetTimestamp();
                var lastJump = lastProgress;
                var jumpsWithoutProgress = 0;
                HuntRoutePoint? previousForwardPoint = null;
                var crossedDuringAdjustment = false;
                var finalPoint = precise && !loop && index == points.Length - 1;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    ValidatePose(pose, map);
                    var current = pose.Position.Point;
                    var distance = Distance(current, target);
                    if (Reached(current, target, distance, reach, precise) ||
                        precise && (crossedDuringAdjustment ||
                            previousForwardPoint is { } from && CrossedArrivalRadius(from, current, target, reach)))
                    {
                        await StopForwardAsync(token).ConfigureAwait(false);
                        if (finalPoint) pose = await ConfirmNavigationStopAsync(pose, map, token).ConfigureAwait(false);
                        progress?.Report(new(index + 1, points.Length, Distance(pose.Position.Point, target), pose.Position));
                        break;
                    }
                    if (precise)
                    {
                        if (distance <= reach && _clock.GetElapsedTime(lastAdvance) >= StuckTime)
                            throw new InvalidOperationException("角色与航点高度不符，寻路已停止。");
                        if (distance < bestDistance - 0.15)
                        {
                            bestDistance = distance;
                            lastAdvance = _clock.GetTimestamp();
                        }
                        if (_clock.GetElapsedTime(lastAdvance) >= TimeSpan.FromSeconds(7))
                            throw new InvalidOperationException("角色无法继续向航点前进，寻路已停止。");
                        if (distance <= reach)
                        {
                            await StopForwardAsync(token).ConfigureAwait(false);
                            previousForwardPoint = null;
                            await Delay(PollInterval, token).ConfigureAwait(false);
                            pose = await read(token).ConfigureAwait(false);
                            continue;
                        }
                    }

                    var camera = pose.Camera;
                    var angles = TargetAngles(current, target, distance);
                    var yawError = ShortestYaw(angles.Yaw - camera.Yaw);
                    var restart = _forward && Math.Abs(yawError) > RestartYawThreshold;
                    if (restart)
                    {
                        await StopForwardAsync(token).ConfigureAwait(false);
                        previousForwardPoint = null;
                    }
                    if (!_forward)
                    {
                        if (!_right)
                        {
                            _right = true; // A missing ACK still requires release.
                            Check(await input.MouseDownAsync(InputMouseButton.Right, token).ConfigureAwait(false), "按下鼠标右键");
                        }
                        if (restart || Math.Abs(yawError) > (precise ? 3.5 : StartingYawTolerance) ||
                            Math.Abs(angles.Pitch - camera.PitchDown) > PitchTolerance)
                        {
                            var turn = await AlignAsync(target, map, fixedMove: restart, token).ConfigureAwait(false);
                            pose = turn.Pose;
                            if (!turn.Aligned)
                            {
                                await Delay(MovementTick, token).ConfigureAwait(false);
                                pose = await read(token).ConfigureAwait(false);
                                continue;
                            }
                        }
                        var remaining = Distance(pose.Position.Point, target);
                        if (remaining <= reach)
                            continue;
                        _forward = true;
                        Check(await input.KeyDownAsync("W", token).ConfigureAwait(false), "按下 W");
                        progressPoint = pose.Position.Point;
                        lastJump = lastProgress = _clock.GetTimestamp();
                        jumpsWithoutProgress = 0;
                    }
                    else
                    {
                        if (distance > MovingAdjustmentDistance)
                        {
                            (pose, crossedDuringAdjustment) = await AdjustWhileMovingAsync(pose, target, reach, map, precise, token)
                                .ConfigureAwait(false);
                            current = pose.Position.Point;
                            var remaining = Distance(current, target);
                            if (crossedDuringAdjustment || remaining <= reach ||
                                Math.Abs(ShortestYaw(TargetAngles(current, target, remaining).Yaw - pose.Camera.Yaw)) > RestartYawThreshold) continue;
                        }
                        var now = _clock.GetTimestamp();
                        if (Distance(current, progressPoint) >= 0.5)
                        {
                            progressPoint = current;
                            lastProgress = now;
                            jumpsWithoutProgress = 0;
                        }
                        if (_clock.GetElapsedTime(lastProgress, now) >= StuckTime && _clock.GetElapsedTime(lastJump, now) >= StuckTime)
                        {
                            if (precise) throw new InvalidOperationException("角色停止前进，寻路已停止。");
                            if (jumpsWithoutProgress == 2)
                                throw new InvalidOperationException("跳跃脱困两次后角色仍未前进，路径已停止。");
                            lastJump = now;
                            Check(await input.PressKeyAsync("Space", TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false), "按下空格");
                            jumpsWithoutProgress++;
                        }
                    }
                    previousForwardPoint = precise && _forward ? pose.Position.Point : null;
                    await Delay(PollInterval, token).ConfigureAwait(false);
                    pose = await read(token).ConfigureAwait(false);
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
                token.ThrowIfCancellationRequested();
                if (loop) await Delay(PollInterval, token).ConfigureAwait(false);
                pose = await read(token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            try { await ReleaseAsync().ConfigureAwait(false); }
            catch (Exception releaseError) when (failure is not null)
            {
                throw new InvalidOperationException("路径执行中断，且未能确认按键已释放。", new AggregateException(failure, releaseError));
            }
        }
    }

    private async Task<(RouteFollowPose Pose, bool CrossedWaypoint)> AdjustWhileMovingAsync(RouteFollowPose pose, HuntRoutePoint target,
        double reach, uint map, bool precise, CancellationToken token)
    {
        var point = pose.Position.Point;
        var angles = TargetAngles(point, target, Distance(point, target));
        var yawError = ShortestYaw(angles.Yaw - pose.Camera.Yaw);
        var pitchError = angles.Pitch - pose.Camera.PitchDown;
        var remainingX = Math.Abs(yawError) > MovingYawTolerance ? Math.Abs(DragX(yawError / 2, _yawGain, false)) : 0;
        var remainingY = Math.Abs(pitchError) > PitchTolerance ? Math.Abs(DragY(pitchError / 2, _pitchGain, false)) : 0;
        var yawFirst = true;
        while (remainingX > 0 || remainingY > 0)
        {
            point = pose.Position.Point;
            var distance = Distance(point, target);
            if (distance <= reach) break;
            var camera = pose.Camera;
            angles = TargetAngles(point, target, distance);
            yawError = ShortestYaw(angles.Yaw - camera.Yaw);
            pitchError = angles.Pitch - camera.PitchDown;
            if (Math.Abs(yawError) > RestartYawThreshold) break;
            var canX = remainingX > 0 && Math.Abs(yawError) > MovingYawTolerance;
            var canY = remainingY > 0 && Math.Abs(pitchError) > PitchTolerance;
            if (!canX && !canY) break;
            var adjustX = canX && (yawFirst || !canY);
            var dx = adjustX ? -Math.Sign(yawError) * Math.Min(2, remainingX) : 0;
            var dy = adjustX ? 0 : Math.Sign(pitchError) * Math.Min(2, remainingY);
            Check(await input.MoveMouseRelativeAsync(dx, dy, token).ConfigureAwait(false), "微调鼠标");
            remainingX -= Math.Abs(dx);
            remainingY -= Math.Abs(dy);
            yawFirst = !adjustX;
            await Delay(TimeSpan.FromMilliseconds(20), token).ConfigureAwait(false);
            pose = await read(token).ConfigureAwait(false);
            ValidatePose(pose, map);
            if (precise && CrossedArrivalRadius(point, pose.Position.Point, target, reach))
                return (pose, true);
        }
        return (pose, false);
    }

    private async Task StopForwardAsync(CancellationToken token)
    {
        if (!_forward) return;
        Check(await input.KeyUpAsync("W", token).ConfigureAwait(false), "松开 W");
        _forward = false;
    }

    private async Task ReleaseAsync()
    {
        if (!_forward && !_right) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            try { await StopForwardAsync(timeout.Token).ConfigureAwait(false); }
            finally
            {
                if (_right)
                {
                    Check(await input.MouseUpAsync(InputMouseButton.Right, timeout.Token).ConfigureAwait(false), "松开鼠标右键");
                    _right = false;
                }
            }
        }
        catch when (input is IInputStateReset)
        {
            using var reset = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            Check(await ((IInputStateReset)input).ReleaseAllAsync(reset.Token).ConfigureAwait(false), "释放键鼠状态");
            _forward = _right = false;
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

    private static bool Reached(HuntRoutePoint current, HuntRoutePoint target, double distance, double reach, bool precise) =>
        distance <= reach && (!precise || Math.Abs(current.Z - target.Z) <= NavigationHeightTolerance);

    private static (double Yaw, double Pitch) TargetAngles(HuntRoutePoint current, HuntRoutePoint target, double distance) =>
        (Math.Atan2((double)(target.Y - current.Y), (double)(target.X - current.X)) * 180 / Math.PI,
         Math.Clamp(Math.Atan2((double)(current.Z - target.Z), Math.Max(.001, distance)) * 180 / Math.PI + 10, -65, 85));
}
