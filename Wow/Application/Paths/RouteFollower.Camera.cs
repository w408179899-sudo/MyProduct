using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed class CameraFeedbackTimeoutException() : TimeoutException("没有取得新的稳定镜头读数。");

internal sealed class RouteCameraInputState
{
    internal bool RightDown { get; set; }
    internal int TurnsWithoutChange { get; set; }
    internal double? YawPixelsPerDegree { get; set; }
    internal double? PitchPixelsPerDegree { get; set; }

    internal void Clear()
    {
        RightDown = false;
        TurnsWithoutChange = 0;
        YawPixelsPerDegree = PitchPixelsPerDegree = null;
    }
}

internal sealed partial class RouteFollower
{
    internal const double PreLockYawTolerance = 30;
    private const double InteractionYawTolerance = 3;
    private static readonly TimeSpan AnglePoll = TimeSpan.FromMilliseconds(10);
    private readonly RouteDragOptions _drag = dragOptions ?? new();
    private readonly RouteCameraInputState _cameraInput = cameraInput ?? new();

    private Task EnsureRightMouseDownAsync(CancellationToken token) =>
        _cameraInput.RightDown ? Task.CompletedTask : PressRightMouseAsync(token);

    private async Task PressRightMouseAsync(CancellationToken token)
    {
        _cameraInput.RightDown = true; // A missing acknowledgement still requires release.
        Check(await input.MouseDownAsync(InputMouseButton.Right, token).ConfigureAwait(false), "按下鼠标右键");
    }

    internal async Task<bool> FaceAsync(HuntRoutePoint target, CancellationToken token, bool precise = false)
    {
        var tolerance = precise ? InteractionYawTolerance : PreLockYawTolerance;
        var attempts = precise ? 2 : 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            uint map;
            try
            {
                var pose = await read(token).ConfigureAwait(false);
                map = pose.Position.MapId;
                ValidatePose(pose, map);
                var aligned = WithinTurnTolerance(AngleErrors(pose, target, routeMovement: false), tolerance);
                if (!precise || !aligned)
                {
                    await EnsureRightMouseDownAsync(token).ConfigureAwait(false);
                    if (!aligned)
                        aligned = (await AlignAsync(target, map, tolerance, fixedMove: false, token, routeMovement: false)
                            .ConfigureAwait(false)).Aligned;
                }
                if (!precise) return aligned;
            }
            finally { await ReleaseAsync(releaseSharedCamera: precise).ConfigureAwait(false); }

            await DelayMs(_drag.AngleChangeSettleMs, token).ConfigureAwait(false);
            var released = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            var stable = await WaitForStableAnglesAsync(released, map, token).ConfigureAwait(false);
            var errors = AngleErrors(stable, target, routeMovement: false);
            var confirmed = WithinTurnTolerance(errors, tolerance);
            logger?.Info("route.camera.precise_facing", new Dictionary<string, object?>
            {
                ["attempt"] = attempt + 1, ["confirmed"] = confirmed,
                ["yawError"] = errors.Yaw, ["pitchError"] = errors.Pitch,
                ["yawTolerance"] = tolerance, ["pitchTolerance"] = _drag.PitchTolerance
            });
            if (confirmed) return true;
        }
        return false;
    }

    private async Task<(RouteFollowPose Pose, bool Aligned)> AlignAsync(HuntRoutePoint target, uint map,
        double yawTolerance, bool fixedMove, CancellationToken token, bool routeMovement = true)
    {
        RouteFollowPose pose = null!;
        var aligned = false;
        var moved = false;
        var changed = false;
        var resetTurn = false;
        for (var pass = 1; pass <= _drag.MaxPasses; pass++)
        {
            await DelayMs(_drag.SettleMs, token).ConfigureAwait(false);
            pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            var before = AngleErrors(pose, target, routeMovement);
            if (WithinTurnTolerance(before, yawTolerance))
            {
                aligned = true;
                break;
            }

            var wow = _drag.UseWowCameraFeedback;
            var yawGain = YawGain(before.Yaw);
            var pitchGain = PitchGain(before.Pitch);
            // Keep each drag batch below a half turn so the camera readback can measure its signed response.
            var yaw = wow ? Math.Clamp(before.Yaw, -100, 100) : before.Yaw;
            var pitch = wow ? Math.Clamp(before.Pitch, -30, 30) : before.Pitch;
            var dx = (!wow && !fixedMove) || Math.Abs(before.Yaw) > yawTolerance
                ? DragX(yaw, yawGain, fixedMove && !wow, _drag.MinCorrectionPixels) : 0;
            var pitchTolerance = fixedMove && !wow ? yawTolerance : _drag.PitchTolerance;
            var dy = (!wow && !fixedMove) || Math.Abs(before.Pitch) > pitchTolerance
                ? DragY(pitch, pitchGain, fixedMove && !wow, _drag.MinCorrectionPixels, _drag.InvertPitch) : 0;
            await MoveAsync(dx, dy, token).ConfigureAwait(false);
            moved |= dx != 0 || dy != 0;
            await DelayMs(_drag.HoldAfterMoveMs, token).ConfigureAwait(false);
            RouteFollowPose? observed;
            try { observed = await WaitForChangedAnglesAsync(pose.Camera, map, token).ConfigureAwait(false); }
            catch (CameraFeedbackTimeoutException)
            {
                logger?.Warn("route.camera.read_timeout");
                throw;
            }
            var after = observed is null ? before : AngleErrors(observed, target, routeMovement);
            if (wow && observed is not null) LearnCameraResponse(pose.Camera, observed.Camera, dx, dy);
            logger?.Info("route.camera.turn", new Dictionary<string, object?>
            {
                ["pass"] = pass, ["fixed"] = fixedMove, ["yawTolerance"] = yawTolerance,
                ["yawError"] = before.Yaw, ["pitchError"] = before.Pitch, ["dx"] = dx, ["dy"] = dy,
                ["observed"] = observed is not null, ["finalYawError"] = after.Yaw, ["finalPitchError"] = after.Pitch,
                ["cameraPitch"] = pose.Camera.PitchDown, ["targetPitch"] = pose.Camera.PitchDown + before.Pitch,
                ["finalPitch"] = observed?.Camera.PitchDown, ["yawCountsPerDegree"] = yawGain, ["pitchCountsPerDegree"] = pitchGain
            });
            if (routeMovement) onRouteTurn?.Invoke();
            if (observed is null) break;

            changed = true;
            pose = observed;
            if (WithinTurnTolerance(after, yawTolerance))
            {
                aligned = true;
                break;
            }
            if (!Improved(before.Yaw, after.Yaw) && !Improved(before.Pitch, after.Pitch))
            {
                resetTurn = wow && routeMovement;
                break;
            }
        }

        if (aligned || changed) _cameraInput.TurnsWithoutChange = 0;
        else if (moved) _cameraInput.TurnsWithoutChange++;
        if (resetTurn || _cameraInput.TurnsWithoutChange >= 2)
        {
            logger?.Info("route.camera.reset", new Dictionary<string, object?>
                { ["reason"] = resetTurn ? "turn_diverged" : "no_response", ["x"] = _drag.RecoveryX, ["y"] = _drag.RecoveryY });
            await RecoverRightMouseAsync(token).ConfigureAwait(false);
            _cameraInput.TurnsWithoutChange = 0;
        }
        await DelayMs(_drag.DurationMs, token).ConfigureAwait(false);
        return (pose, aligned);
    }

    private async Task<RouteFollowPose?> WaitForChangedAnglesAsync(RouteCamera previous, uint map, CancellationToken token)
    {
        await DelayMs(_drag.AngleChangeSettleMs, token).ConfigureAwait(false);
        var started = _clock.GetTimestamp();
        var fresh = false;
        do
        {
            var pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            if (!_drag.UseWowCameraFeedback || pose.Camera.CapturedAt > previous.CapturedAt)
            {
                fresh = true;
                if (AngleChanged(previous, pose.Camera))
                    return await WaitForStableAnglesAsync(pose, map, token).ConfigureAwait(false);
            }
            if (_drag.AngleChangeTimeoutMs == 0) break;
            await Delay(AnglePoll, token).ConfigureAwait(false);
        } while (_clock.GetElapsedTime(started).TotalMilliseconds <= _drag.AngleChangeTimeoutMs);
        if (!fresh) throw new CameraFeedbackTimeoutException();
        return null;
    }

    private async Task<RouteFollowPose> WaitForStableAnglesAsync(RouteFollowPose baseline, uint map, CancellationToken token)
    {
        if (_drag.AngleStableMs <= 0) return baseline;
        var started = _clock.GetTimestamp();
        var steadySince = started;
        var lastSample = baseline.Camera.CapturedAt;
        var timeout = Math.Max(_drag.AngleStableMs, _drag.AngleStableTimeoutMs);
        do
        {
            var pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            if (_drag.UseWowCameraFeedback && pose.Camera.CapturedAt <= lastSample)
            {
                await Delay(AnglePoll, token).ConfigureAwait(false);
                continue;
            }
            lastSample = pose.Camera.CapturedAt;
            if (AngleChanged(baseline.Camera, pose.Camera))
            {
                baseline = pose;
                steadySince = _clock.GetTimestamp();
            }
            else if (_clock.GetElapsedTime(steadySince).TotalMilliseconds >= _drag.AngleStableMs)
                return baseline;
            await Delay(AnglePoll, token).ConfigureAwait(false);
        } while (_clock.GetElapsedTime(started).TotalMilliseconds <= timeout);
        if (_drag.UseWowCameraFeedback) throw new CameraFeedbackTimeoutException();
        return baseline;
    }

    private async Task<RouteFollowPose> ReadTurnPoseAsync(uint map, CancellationToken token)
    {
        var pose = await read(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        ValidatePose(pose, map);
        return pose;
    }

    private async Task MoveAsync(int x, int y, CancellationToken token)
    {
        var xs = Chunks(x, _drag);
        var ys = Chunks(y, _drag);
        var count = Math.Max(xs.Length, ys.Length);
        var prime = Math.Min(_drag.Prime, Math.Max(Math.Abs(x), Math.Abs(y)));
        for (var index = 0; index < count; index++)
        {
            var stepX = index < xs.Length ? xs[index] : 0;
            var stepY = index < ys.Length ? ys[index] : 0;
            await SendCameraStepAsync(stepX, stepY, token).ConfigureAwait(false);
            if (index >= prime) await DelayMs(_drag.StepDelayMs, token).ConfigureAwait(false);
        }
    }

    private async Task SendCameraStepAsync(int x, int y, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await input.MoveMouseRelativeAsync(x, y, token).ConfigureAwait(false);
        if (result.Success)
        {
            if (x != 0 || y != 0) onCameraInput?.Invoke();
        }
        else
            logger?.Warn("route.camera.move_failed", new Dictionary<string, object?>
                { ["dx"] = x, ["dy"] = y, ["reason"] = result.Error });
    }

    private async Task RecoverRightMouseAsync(CancellationToken token)
    {
        var up = await input.MouseUpAsync(InputMouseButton.Right, token).ConfigureAwait(false);
        _cameraInput.RightDown = !up.Success;
        await DelayMs(80, token).ConfigureAwait(false);
        var reset = up.Success && (await ScreenPointMouseMover.MoveToAsync(input, _drag.RecoveryX, _drag.RecoveryY,
            cancellationToken: token).ConfigureAwait(false)).Success;
        if (!up.Success || !reset)
        {
            logger?.Warn("route.camera.recovery_failed", new Dictionary<string, object?>
                { ["mouseUp"] = up.Success, ["cursorReset"] = reset });
            throw new IOException("未确认释放右键或复位光标，暂停拖动。");
        }
        await PressRightMouseAsync(token).ConfigureAwait(false);
        await DelayMs(80, token).ConfigureAwait(false);
    }

    private double YawGain(double error) => EffectiveGain(_drag.YawPixelsPerDegree, _cameraInput.YawPixelsPerDegree, error);
    private double PitchGain(double error) => EffectiveGain(_drag.PitchPixelsPerDegree, _cameraInput.PitchPixelsPerDegree, error);

    private double EffectiveGain(double initial, double? measured, double error)
    {
        if (!_drag.UseWowCameraFeedback || measured is not { } gain) return initial;
        return Math.Abs(error) < 20 ? Math.Min(gain, initial) : gain;
    }

    private void LearnCameraResponse(RouteCamera before, RouteCamera after, int dx, int dy)
    {
        if (_drag.LearnYawGain)
            _cameraInput.YawPixelsPerDegree = ObserveGain(_cameraInput.YawPixelsPerDegree, -dx,
                ShortestYaw(after.Yaw - before.Yaw));
        if (_drag.LearnPitchGain)
            _cameraInput.PitchPixelsPerDegree = ObserveGain(_cameraInput.PitchPixelsPerDegree, _drag.InvertPitch ? -dy : dy,
                after.PitchDown - before.PitchDown);

        static double? ObserveGain(double? previous, int counts, double degrees)
        {
            if (Math.Abs(counts) < 24 || Math.Abs(degrees) < 1 || counts * degrees <= 0) return previous;
            var measured = counts / degrees;
            return measured is >= .5 and <= 50 ? measured * .96 : previous;
        }
    }

    private (double Yaw, double Pitch) AngleErrors(RouteFollowPose pose, HuntRoutePoint target, bool routeMovement = true)
    {
        var point = pose.Position.Point;
        var angles = TargetAngles(point, target, Distance(point, target), routeMovement);
        return (ShortestYaw(angles.Yaw - pose.Camera.Yaw), angles.Pitch - pose.Camera.PitchDown);
    }

    private bool WithinTurnTolerance((double Yaw, double Pitch) errors, double yawTolerance) =>
        Math.Abs(errors.Yaw) <= yawTolerance && Math.Abs(errors.Pitch) <= _drag.PitchTolerance;

    private bool AngleChanged(RouteCamera baseline, RouteCamera current) =>
        Math.Abs(ShortestYaw(current.Yaw - baseline.Yaw)) >= _drag.MinAngleChange ||
        Math.Abs(current.PitchDown - baseline.PitchDown) >= _drag.MinAngleChange;

    private Task DelayMs(int milliseconds, CancellationToken token) =>
        milliseconds > 0 ? Delay(TimeSpan.FromMilliseconds(milliseconds), token) : Task.CompletedTask;

    private static bool Improved(double before, double after) =>
        Math.Abs(before) > .0001 && Math.Abs(after) < Math.Abs(before);

    internal static int DragX(double error, double gain, bool minimum, int minCorrectionPixels = 20) =>
        SignedDrag(-error * gain, error > 0 ? -1 : 1, minimum ? minCorrectionPixels : 0);

    internal static int DragY(double error, double gain, bool minimum, int minCorrectionPixels = 20, bool invert = false)
    {
        var direction = invert ? -1 : 1;
        return SignedDrag(error * gain * direction, (error > 0 ? 1 : -1) * direction,
            minimum ? minCorrectionPixels : 0);
    }

    private static int SignedDrag(double amount, int fallback, int minimum)
    {
        var counts = (int)Math.Round(amount, MidpointRounding.AwayFromZero);
        if (counts == 0) counts = fallback;
        return Math.Abs(counts) < minimum ? Math.Sign(counts) * minimum : counts;
    }
}
