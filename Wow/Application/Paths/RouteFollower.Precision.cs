using System.Diagnostics;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower
{
    private const double PrecisionYawTolerance = .5;
    private const double FineYawTolerance = .24;
    private const int MaxFeedbackRetries = 3;
    private bool CanRetryFeedback => readTurnFeedback is not null && _drag.PrecisionTurning;
    private enum TurnPace { Normal, Escape, Combat }

    private async Task<(RouteFollowPose Pose, bool Aligned)> AlignPrecisionAsync(
        HuntRoutePoint target, uint map, bool routeMovement, CancellationToken token, int startAngle, double? combatYawTolerance,
        TurnPace pace, bool capture, Func<HuntRoutePoint>? currentAim)
    {
        var urgent = pace != TurnPace.Normal;
        var combat = pace == TurnPace.Combat;
        var tickMs = combat ? 2 : NaturalMotion.TickMs;
        // Allow the game to capture the right drag before the first relative report.
        if (!urgent || capture) await DelayMs(urgent ? 50 : 95, token).ConfigureAwait(false);
        var pose = await ReadTurnStartAsync(map, token).ConfigureAwait(false);
        var errors = AngleErrors(pose, currentAim?.Invoke() ?? target, routeMovement);
        var stopYaw = combatYawTolerance ?? startAngle;
        if (stopYaw > 0 ? Math.Abs(errors.Yaw) <= stopYaw : WithinTurnTolerance(errors, PrecisionYawTolerance, yawOnly: routeMovement))
            return (pose, true);

        var parts = Math.Abs(errors.Yaw) > 100 ? 2 : 1;
        var coarseYaw = errors.Yaw / parts;
        var coarseGain = _drag.YawPixelsPerDegree;
        var responded = false;
        for (var pass = 0; pass < parts + 5; pass++)
        {
            var coarse = pass < parts;
            var batchLimit = combat && coarse ? 100 : 90;
            // After the first batch the observed heading supersedes the planned second half.
            var yaw = pass == 0 ? coarseYaw : Math.Clamp(errors.Yaw, -batchLimit, batchLimit);
            // Leave the last part of a pursuit turn for the moving controller.
            // The next published heading, never the estimated drag, authorizes W.
            if (startAngle > 0 && coarse && pass == parts - 1)
            {
                var residual = startAngle * .65;
                if (combat) residual = Math.Min(residual, 4);
                yaw = errors.Yaw - Math.CopySign(residual, errors.Yaw);
                if (urgent) yaw = Math.Clamp(yaw, -batchLimit, batchLimit);
            }
            var gain = coarse ? coarseGain : _drag.CorrectionCountsPerDegree;
            var dx = Math.Abs(errors.Yaw) <= FineYawTolerance ? 0 : DragX(yaw, gain, !coarse, 2);
            var dy = Math.Abs(errors.Pitch) <= _drag.PitchTolerance ? 0 :
                DragY(Math.Clamp(errors.Pitch, -30, 30), _drag.PitchPixelsPerDegree, false, invert: _drag.InvertPitch);
            if (dx == 0 && dy == 0) break;

            _turn?.BeginPass(dx, dy, !coarse);
            var ticks = await DragPrecisionAsync(dx, dy, token, urgent, tickMs).ConfigureAwait(false);
            if (_turn != null) _turn.Stats.Stage = "feedback";
            var previous = pose.Camera;
            pose = await ReadSettledTurnAsync(previous, map, token,
                stopYaw > 0 ? current => Math.Abs(AngleErrors(current, currentAim?.Invoke() ?? target, routeMovement).Yaw) <= stopYaw : null,
                urgent).ConfigureAwait(false);
            var after = AngleErrors(pose, currentAim?.Invoke() ?? target, routeMovement);
            var changed = !SamePrecisionAngles(previous, pose.Camera);
            if (routeMovement && changed) onRouteTurn?.Invoke();
            responded |= changed;
            logger?.Info("route.camera.turn", new Dictionary<string, object?>
            {
                ["turnId"] = _turn?.Id, ["correction"] = !coarse, ["precision"] = true, ["pass"] = pass + 1, ["dx"] = dx, ["dy"] = dy,
                ["yawError"] = errors.Yaw, ["pitchError"] = errors.Pitch,
                ["finalYawError"] = after.Yaw, ["finalPitchError"] = after.Pitch,
                ["profile"] = "minimum_jerk", ["urgent"] = urgent, ["combatTurn"] = combat, ["plannedDragMs"] = ticks * tickMs,
                ["yawCountsPerDegree"] = gain, ["observed"] = changed
            });
            errors = after;
            if (stopYaw > 0 && Math.Abs(errors.Yaw) <= stopYaw)
            {
                _cameraInput.TurnsWithoutChange = 0;
                return (pose, true);
            }
            if (WithinTurnTolerance(errors, FineYawTolerance, yawOnly: routeMovement)) break;
            if (urgent && Math.Abs(dx) > 8)
            {
                var observed = ShortestYaw(pose.Camera.Yaw - previous.Yaw);
                // A pitch change alone does not prove that horizontal dragging worked.
                // Abort the walk as well as this batch on reversed input.
                if (Math.Abs(observed) >= .2 && observed * yaw < 0) throw new RouteHazardException();
                if (Math.Abs(observed) < .2)
                {
                    responded = false;
                    break;
                }
                // Only the second half of this combat turn may use its own observed gain.
                // Measure the camera, never the target's displacement. Do not persist it.
                if (pass == 0 && parts == 2 && combat && Math.Abs(observed) >= 30)
                    coarseGain = Math.Clamp(Math.Abs(dx / observed), gain * .85, gain * 1.15);
            }
            // Do not repeat a large drag when the camera did not respond.
            if (!changed && Math.Max(Math.Abs(dx), Math.Abs(dy)) > 8) break;
        }

        var aligned = WithinTurnTolerance(errors, PrecisionYawTolerance, yawOnly: routeMovement);
        if (aligned || responded) _cameraInput.TurnsWithoutChange = 0;
        else if (++_cameraInput.TurnsWithoutChange >= 2)
        {
            await RecoverRightMouseAsync(token).ConfigureAwait(false);
            _cameraInput.TurnsWithoutChange = 0;
        }
        return (pose, aligned);
    }

    private async Task<int> DragPrecisionAsync(int dx, int dy, CancellationToken token, bool urgent, int tickMs)
    {
        var distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
        // Give short turns room to accelerate without stretching tiny corrections.
        var steps = Math.Max(NaturalMotion.Ticks(distance, NaturalMotion.AxisLimit),
            Math.Min(urgent ? 10 : 18, distance * 2));
        int sentX = 0, sentY = 0;
        for (var i = 1; i <= steps; i++)
        {
            var start = Stopwatch.GetTimestamp();
            token.ThrowIfCancellationRequested();
            var progress = NaturalMotion.Progress((double)i / steps);
            var x = (int)Math.Round(dx * progress, MidpointRounding.AwayFromZero);
            var y = (int)Math.Round(dy * progress, MidpointRounding.AwayFromZero);
            if (x != sentX || y != sentY)
                await SendCameraStepAsync(x - sentX, y - sentY, token).ConfigureAwait(false);
            sentX = x;
            sentY = y;
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < tickMs)
            {
                token.ThrowIfCancellationRequested();
                Thread.SpinWait(16);
            }
        }
        return steps;
    }

    private Task<RouteFollowPose> ReadTurnStartAsync(uint map, CancellationToken token) =>
        ConfirmWithRetriesAsync(attempt => ReadTurnPoseAsync(map, token, feedback: attempt > 0), token);

    private Task<RouteFollowPose> ReadSettledTurnAsync(RouteCamera previous, uint map, CancellationToken token,
        Func<RouteFollowPose, bool>? canStart = null, bool urgent = false) =>
        ConfirmWithRetriesAsync(_ => ConfirmTurnAsync(previous, map, token, canStart, urgent), token);

    private Task<RouteFollowPose> ReadQuickTurnFeedbackAsync(RouteCamera previous, uint map, CancellationToken token) =>
        ConfirmWithRetriesAsync(async _ =>
        {
            // The first frame can include only part of a multi-report drag.
            var pose = await ReadTurnPoseAsync(map, token, feedback: true).ConfigureAwait(false);
            for (var retry = 0; retry < 2 && (Math.Abs(ShortestYaw(pose.Camera.Yaw - previous.Yaw)) < .2 ||
                    pose.Camera.CapturedAt <= previous.CapturedAt); retry++)
            {
                await DelayMs(22, token).ConfigureAwait(false);
                pose = await ReadTurnPoseAsync(map, token, feedback: true).ConfigureAwait(false);
            }
            if (pose.Camera.CapturedAt <= previous.CapturedAt) throw new CameraFeedbackTimeoutException();
            return pose;
        }, token);

    // Only repeat observation of the same input. A late response must never replay a drag.
    private async Task<RouteFollowPose> ConfirmWithRetriesAsync(Func<int, Task<RouteFollowPose>> observe,
        CancellationToken token, int retries = MaxFeedbackRetries)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await observe(attempt).ConfigureAwait(false); }
            catch (CameraFeedbackTimeoutException) when (CanRetryFeedback && !_forward)
            {
                await CheckSafetyAsync(token).ConfigureAwait(false);
                if (attempt >= retries) throw;
                logger?.Info("route.camera.confirm_retry", new Dictionary<string, object?>
                    { ["turnId"] = _turn?.Id, ["retry"] = attempt + 1 });
                await Delay(AnglePoll, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<RouteFollowPose> RecoverWalkPoseAsync(RouteCamera previous, uint map, CancellationToken token)
    {
        await StopForwardAsync(token, "camera_feedback").ConfigureAwait(false);
        await CheckSafetyAsync(token).ConfigureAwait(false);
        // The first timeout already happened while walking. Confirm the camera while
        // stationary, then get the actual post-brake position before steering again.
        return await ConfirmWithRetriesAsync(async _ =>
        {
            var angle = await ReadTurnPoseAsync(map, token, feedback: true).ConfigureAwait(false);
            if (angle.Camera.CapturedAt <= previous.CapturedAt) throw new CameraFeedbackTimeoutException();
            var stopped = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            if (stopped.Camera.CapturedAt < angle.Camera.CapturedAt) throw new CameraFeedbackTimeoutException();
            return stopped;
        }, token, MaxFeedbackRetries - 1).ConfigureAwait(false);
    }

    private async Task<RouteFollowPose> ConfirmTurnAsync(RouteCamera previous, uint map, CancellationToken token,
        Func<RouteFollowPose, bool>? canStart, bool urgent)
    {
        await DelayMs(urgent ? 32 : 75, token).ConfigureAwait(false);
        var start = _clock.GetTimestamp();
        RouteCamera? first = null;
        do
        {
            var pose = await ReadTurnPoseAsync(map, token, feedback: true).ConfigureAwait(false);
            if (pose.Camera.CapturedAt > (first ?? previous).CapturedAt)
            {
                if (canStart?.Invoke(pose) == true) return pose;
                if (first is not null && SamePrecisionAngles(first, pose.Camera)) return pose;
                first = pose.Camera;
                await DelayMs(urgent ? 22 : 45, token).ConfigureAwait(false);
            }
            else
            {
                if (_turn != null) _turn.Stats.StaleReads++;
                await Delay(AnglePoll, token).ConfigureAwait(false);
            }
        } while (_clock.GetElapsedTime(start).TotalMilliseconds <= _drag.AngleChangeTimeoutMs);
        throw new CameraFeedbackTimeoutException();
    }

    private static bool SamePrecisionAngles(RouteCamera a, RouteCamera b) =>
        Math.Abs(ShortestYaw(a.Yaw - b.Yaw)) < .015 && Math.Abs(a.PitchDown - b.PitchDown) < .015;
}
