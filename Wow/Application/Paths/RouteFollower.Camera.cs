using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Common;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed class CameraFeedbackTimeoutException() : TimeoutException("没有取得新的稳定镜头读数。");

// The caller ended the current movement normally and may reuse the held button.
internal sealed class RouteGuardStoppedException : Exception;

internal sealed class RouteCameraInputState
{
    internal bool UseMiddleMouse { get; init; }
    internal bool AlwaysHoldRight { get; init; }
    internal bool KeepRightDown { get; set; }
    internal bool RightDown { get; set; }

    internal void Clear()
    {
        RightDown = false;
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
        var down = await input.MouseDownAsync(InputMouseButton.Right, token).ConfigureAwait(false);
        if (!down.Success) throw new CameraMoveFailedException(down.Error);
    }

    internal Task<bool> FaceAsync(HuntRoutePoint target, CancellationToken token, bool precise = false,
        double? combatYawTolerance = null, Func<HuntRoutePoint>? currentAim = null) =>
        TraceTurnAsync(precise ? "interaction" : "face", target,
            () => FaceCoreAsync(target, token, precise, combatYawTolerance, currentAim), aligned => aligned);

    private async Task<bool> FaceCoreAsync(HuntRoutePoint target, CancellationToken token, bool precise,
        double? combatYawTolerance, Func<HuntRoutePoint>? currentAim)
    {
        var tolerance = combatYawTolerance ?? (_drag.PrecisionTurning ? PrecisionYawTolerance : precise ? InteractionYawTolerance : PreLockYawTolerance);
        const int attempts = 2;
        uint? originalMap = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            uint map;
            RouteCamera beforeRelease;
            var releaseRight = precise;
            try
            {
                RouteFollowPose pose;
                using (_turn?.Stats.Read()) pose = await read(token).ConfigureAwait(false);
                originalMap ??= pose.Position.MapId;
                map = originalMap.Value;
                ValidatePose(pose, map);
                _turn?.Observe(pose);
                if (_turn != null) _turn.Stats.Stage = "right_button";
                var aligned = WithinTurnTolerance(AngleErrors(pose, currentAim?.Invoke() ?? target, routeMovement: false),
                    tolerance, combatYawTolerance.HasValue);
                var capture = !_cameraInput.RightDown;
                if (attempt > 0 && !aligned)
                {
                    await RecoverRightMouseAsync("face", token).ConfigureAwait(false);
                    capture = true;
                }
                if (!aligned || (!precise && _cameraInput.KeepRightDown))
                    await EnsureRightMouseDownAsync(token).ConfigureAwait(false);
                if (!aligned)
                    (pose, aligned) = await AlignAsync(target, map, tolerance, fixedMove: false, token, routeMovement: false,
                        combatYawTolerance: combatYawTolerance, pace: combatYawTolerance.HasValue ? TurnPace.Combat : TurnPace.Normal, capture: capture,
                        currentAim: currentAim)
                        .ConfigureAwait(false);
                if (!precise && (!_drag.PrecisionTurning || _cameraInput.KeepRightDown || !_cameraInput.RightDown))
                {
                    if (aligned) return true;
                    releaseRight = true;
                    continue;
                }
                beforeRelease = pose.Camera;
            }
            catch (CameraMoveFailedException) when (attempt == 0)
            {
                releaseRight = true;
                continue;
            }
            catch (Exception error) when (error is not RouteGuardStoppedException)
            {
                releaseRight = true;
                throw;
            }
            finally { await ReleaseAsync(forceRightUp: releaseRight).ConfigureAwait(false); }

            if (_turn != null) _turn.Stats.Stage = "release_feedback";
            RouteFollowPose stable;
            if (_drag.PrecisionTurning)
                stable = await ReadSettledTurnAsync(beforeRelease, map, token, urgent: combatYawTolerance.HasValue).ConfigureAwait(false);
            else
            {
                await DelayMs(_drag.AngleChangeSettleMs, token).ConfigureAwait(false);
                var released = await ReadTurnPoseAsync(map, token, feedback: true).ConfigureAwait(false);
                stable = await WaitForStableAnglesAsync(released, map, token).ConfigureAwait(false);
            }
            var errors = AngleErrors(stable, currentAim?.Invoke() ?? target, routeMovement: false);
            var confirmed = WithinTurnTolerance(errors, tolerance, combatYawTolerance.HasValue);
            logger?.Info("route.camera.precise_facing", new Dictionary<string, object?>
            {
                ["turnId"] = _turn?.Id, ["attempt"] = attempt + 1, ["confirmed"] = confirmed,
                ["yawError"] = errors.Yaw, ["pitchError"] = errors.Pitch,
                ["yawTolerance"] = tolerance, ["pitchTolerance"] = _drag.PitchTolerance
            });
            if (confirmed) return true;
        }
        return false;
    }

    private async Task<(RouteFollowPose Pose, bool Aligned)> AlignAsync(HuntRoutePoint target, uint map,
        double yawTolerance, bool fixedMove, CancellationToken token, bool routeMovement = true, int startAngle = 0,
        double? combatYawTolerance = null, TurnPace pace = TurnPace.Normal, bool capture = true, Func<HuntRoutePoint>? currentAim = null)
    {
        if (_drag.PrecisionTurning)
            return await AlignPrecisionAsync(target, map, routeMovement, token, startAngle, combatYawTolerance,
                pace, capture, currentAim).ConfigureAwait(false);
        RouteFollowPose pose = null!;
        var aligned = false;
        for (var pass = 1; pass <= _drag.MaxPasses; pass++)
        {
            await DelayMs(_drag.SettleMs, token).ConfigureAwait(false);
            pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            var before = AngleErrors(pose, currentAim?.Invoke() ?? target, routeMovement);
            if (WithinTurnTolerance(before, yawTolerance, routeMovement || combatYawTolerance.HasValue))
            {
                aligned = true;
                break;
            }

            var wow = _drag.UseWowCameraFeedback;
            var yawGain = _drag.YawPixelsPerDegree;
            var pitchGain = _drag.PitchPixelsPerDegree;
            // Keep each drag batch below a half turn so the camera readback can measure its signed response.
            var yaw = wow ? Math.Clamp(before.Yaw, -100, 100) : before.Yaw;
            var pitch = wow ? Math.Clamp(before.Pitch, -30, 30) : before.Pitch;
            var dx = (!wow && !fixedMove) || Math.Abs(before.Yaw) > yawTolerance
                ? DragX(yaw, yawGain, fixedMove && !wow, _drag.MinCorrectionPixels) : 0;
            var pitchTolerance = fixedMove && !wow ? yawTolerance : _drag.PitchTolerance;
            var dy = (!wow && !fixedMove) || Math.Abs(before.Pitch) > pitchTolerance
                ? DragY(pitch, pitchGain, fixedMove && !wow, _drag.MinCorrectionPixels, _drag.InvertPitch) : 0;
            _turn?.BeginPass(dx, dy, pass > 1);
            await MoveAsync(dx, dy, token).ConfigureAwait(false);
            if (_turn != null) _turn.Stats.Stage = "feedback";
            await DelayMs(_drag.HoldAfterMoveMs, token).ConfigureAwait(false);
            RouteFollowPose? observed;
            try { observed = await WaitForChangedAnglesAsync(pose.Camera, map, token).ConfigureAwait(false); }
            catch (CameraFeedbackTimeoutException)
            {
                logger?.Warn("route.camera.read_timeout");
                throw;
            }
            var after = observed is null ? before : AngleErrors(observed, currentAim?.Invoke() ?? target, routeMovement);
            logger?.Info("route.camera.turn", new Dictionary<string, object?>
            {
                ["turnId"] = _turn?.Id, ["pass"] = pass, ["fixed"] = fixedMove, ["yawTolerance"] = yawTolerance,
                ["yawError"] = before.Yaw, ["pitchError"] = before.Pitch, ["dx"] = dx, ["dy"] = dy,
                ["observed"] = observed is not null, ["finalYawError"] = after.Yaw, ["finalPitchError"] = after.Pitch,
                ["cameraPitch"] = pose.Camera.PitchDown, ["targetPitch"] = pose.Camera.PitchDown + before.Pitch,
                ["finalPitch"] = observed?.Camera.PitchDown, ["yawCountsPerDegree"] = yawGain, ["pitchCountsPerDegree"] = pitchGain
            });
            if (routeMovement) onRouteTurn?.Invoke();
            if (observed is null) break;

            pose = observed;
            if (WithinTurnTolerance(after, yawTolerance, routeMovement || combatYawTolerance.HasValue))
            {
                aligned = true;
                break;
            }
            if (!Improved(before.Yaw, after.Yaw) && !Improved(before.Pitch, after.Pitch))
            {
                break;
            }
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
            var pose = await ReadTurnPoseAsync(map, token, feedback: true).ConfigureAwait(false);
            if (!_drag.UseWowCameraFeedback || pose.Camera.CapturedAt > previous.CapturedAt)
            {
                fresh = true;
                if (AngleChanged(previous, pose.Camera))
                    return await WaitForStableAnglesAsync(pose, map, token).ConfigureAwait(false);
            }
            else if (_turn != null) _turn.Stats.StaleReads++;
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
            var pose = await ReadTurnPoseAsync(map, token, feedback: true).ConfigureAwait(false);
            if (_drag.UseWowCameraFeedback && pose.Camera.CapturedAt <= lastSample)
            {
                if (_turn != null) _turn.Stats.StaleReads++;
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

    private async Task<RouteFollowPose> ReadTurnPoseAsync(uint map, CancellationToken token, bool feedback = false)
    {
        RouteFollowPose pose;
        var sample = feedback && !_forward && readTurnFeedback is not null ? readTurnFeedback : read;
        using (_turn?.Stats.Read()) pose = await sample(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        ValidatePose(pose, map);
        _turn?.Observe(pose);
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
        await CheckSafetyAsync(token).ConfigureAwait(false);
        OperationResult result;
        using (_turn?.Stats.Send(x, y))
            result = await input.MoveMouseRelativeAsync(x, y, token).ConfigureAwait(false);
        if (result.Success)
        {
            if (_forward) _movingDragX += x;
            if (x != 0 || y != 0) onCameraInput?.Invoke();
        }
        else
        {
            if (_turn != null) _turn.Stats.Rejected++;
            logger?.Warn("route.camera.move_failed", new Dictionary<string, object?>
                { ["turnId"] = _turn?.Id, ["dx"] = x, ["dy"] = y, ["reason"] = result.Error });
            throw new CameraMoveFailedException(result.Error);
        }
    }

    private sealed class CameraMoveFailedException(string? detail) : InvalidOperationException(detail);

    private async Task RecoverRightMouseAsync(string reason, CancellationToken token)
    {
        await CheckSafetyAsync(token).ConfigureAwait(false);
        logger?.Info("route.camera.reset", new Dictionary<string, object?>
            { ["reason"] = reason, ["x"] = _drag.RecoveryX, ["y"] = _drag.RecoveryY });
        var released = !_cameraInput.RightDown ||
            (await input.MouseUpAsync(InputMouseButton.Right, token).ConfigureAwait(false)).Success;
        _cameraInput.RightDown = !released;
        await DelayMs(80, token).ConfigureAwait(false);
        await CheckSafetyAsync(token).ConfigureAwait(false);
        var reset = released && (await ScreenPointMouseMover.MoveToAsync(input, _drag.RecoveryX, _drag.RecoveryY,
            cancellationToken: token).ConfigureAwait(false)).Success;
        if (!released || !reset)
        {
            logger?.Warn("route.camera.recovery_failed", new Dictionary<string, object?>
                { ["mouseUp"] = released, ["cursorReset"] = reset });
            throw new IOException("未确认释放右键或复位光标，暂停拖动。");
        }
        await CheckSafetyAsync(token).ConfigureAwait(false);
        await PressRightMouseAsync(token).ConfigureAwait(false);
        await DelayMs(80, token).ConfigureAwait(false);
    }

    private (double Yaw, double Pitch) AngleErrors(RouteFollowPose pose, HuntRoutePoint target, bool routeMovement = true)
    {
        var point = pose.Position.Point;
        var angles = TargetAngles(point, target, Distance(point, target), routeMovement);
        return (ShortestYaw(angles.Yaw - pose.Camera.Yaw), angles.Pitch - pose.Camera.PitchDown);
    }

    private bool WithinTurnTolerance((double Yaw, double Pitch) errors, double yawTolerance, bool yawOnly = false) =>
        Math.Abs(errors.Yaw) <= yawTolerance && (yawOnly || Math.Abs(errors.Pitch) <= _drag.PitchTolerance);

    private bool AngleChanged(RouteCamera baseline, RouteCamera current) =>
        Math.Abs(ShortestYaw(current.Yaw - baseline.Yaw)) >= _drag.MinAngleChange ||
        Math.Abs(current.PitchDown - baseline.PitchDown) >= _drag.MinAngleChange;

    private async ValueTask CheckSafetyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (checkSafety is null) return;
        await checkSafety(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    private async Task DelayMs(int milliseconds, CancellationToken token)
    {
        // Consume an already published stop between drag batches without starting a new read.
        while (checkSafety is not null && milliseconds > 40)
        {
            await Delay(TimeSpan.FromMilliseconds(40), token).ConfigureAwait(false);
            await CheckSafetyAsync(token).ConfigureAwait(false);
            milliseconds -= 40;
        }
        if (milliseconds > 0) await Delay(TimeSpan.FromMilliseconds(milliseconds), token).ConfigureAwait(false);
    }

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
