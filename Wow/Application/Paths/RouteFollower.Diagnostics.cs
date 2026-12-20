using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower
{
    // Like the held-button state, this belongs to one sequential follower execution.
    private TurnTrace? _turn;
    private static long _nextTurnId;

    private sealed class TurnTrace
    {
        public readonly long Id = Interlocked.Increment(ref _nextTurnId);
        public readonly MotionMetrics Stats = new();
        public RouteFollowPose? First, Last;
        public int Passes, Dx, Dy;

        public void Observe(RouteFollowPose pose)
        {
            First ??= pose;
            Last = pose;
        }

        public void BeginPass(int dx, int dy, bool correction)
        {
            Stats.BeginBatch();
            Stats.Stage = "drag";
            Passes++;
            Dx = dx;
            Dy = dy;
            if (correction) Stats.Corrections++;
        }
    }

    private async Task<T> TraceTurnAsync<T>(string context, HuntRoutePoint target, Func<Task<T>> action,
        Func<T, bool> confirmed, RouteFollowPose? initial = null)
    {
        if (logger is null || _turn != null) return await action().ConfigureAwait(false);
        var trace = _turn = new TurnTrace();
        if (initial != null) trace.Observe(initial);
        var stats = trace.Stats;
        bool success = false;
        try
        {
            var result = await action().ConfigureAwait(false);
            success = confirmed(result);
            stats.Outcome = context == "moving" ? "adjusted" : success ? "aligned" : "outside_tolerance";
            return result;
        }
        catch (Exception ex)
        {
            stats.Outcome = ex switch
            {
                CameraFeedbackTimeoutException => "feedback_timeout",
                OperationCanceledException => "cancelled",
                _ => ex.GetType().Name
            };
            throw;
        }
        finally
        {
            _turn = null;
            if (!success || stats.Rejected > 0 || (context != "moving" && stats.Sends > 0) || stats.ElapsedMs >= 100)
            {
                var route = context is "route" or "moving";
                var last = trace.Last;
                var errors = last == null ? ((double Yaw, double Pitch)?)null : AngleErrors(last, target, route);
                stats.Publish(logger, "route.camera.result", success, new()
                {
                    ["turnId"] = trace.Id, ["context"] = context, ["precision"] = _drag.PrecisionTurning,
                    ["map"] = last?.Position.MapId, ["targetX"] = target.X, ["targetY"] = target.Y,
                    ["startYaw"] = trace.First?.Camera.Yaw, ["lastYaw"] = last?.Camera.Yaw,
                    ["lastPitch"] = last?.Camera.PitchDown, ["lastYawError"] = errors?.Yaw,
                    ["lastPitchError"] = errors?.Pitch, ["passes"] = trace.Passes,
                    ["lastPlannedDx"] = trace.Dx, ["lastPlannedDy"] = trace.Dy,
                    ["rightDown"] = _cameraInput.RightDown
                });
            }
        }
    }
}
