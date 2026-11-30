using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower
{
    private const double TurnYawTolerance = 2.5;
    private const double PitchTolerance = 5;
    private const double MeaningfulAngleChange = .25;
    private static readonly TimeSpan AnglePoll = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan TurnSettle = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan AngleChangeTimeout = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan AngleStableWindow = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan AngleStableTimeout = TimeSpan.FromMilliseconds(1500);
    private readonly RouteDragOptions _drag = dragOptions ?? new();
    private double _yawGain = 11;
    private double _pitchGain = 13;
    private bool _yawCalibrated;
    private bool _pitchCalibrated;
    private int _turnsWithoutChange;

    internal async Task<bool> FaceAsync(HuntRoutePoint target, CancellationToken token)
    {
        var pose = await read(token).ConfigureAwait(false);
        var map = pose.Position.MapId;
        ValidatePose(pose, map);
        if (Distance(pose.Position.Point, target) < 0.1 || Math.Abs(AngleErrors(pose, target).Yaw) <= StartingYawTolerance)
            return true;
        try
        {
            _right = true;
            Check(await input.MouseDownAsync(InputMouseButton.Right, token).ConfigureAwait(false), "按下鼠标右键");
            var result = await AlignAsync(target, map, fixedMove: false, token).ConfigureAwait(false);
            return result.Aligned || Math.Abs(AngleErrors(result.Pose, target).Yaw) <= StartingYawTolerance;
        }
        finally { await ReleaseAsync().ConfigureAwait(false); }
    }

    private async Task<(RouteFollowPose Pose, bool Aligned)> AlignAsync(HuntRoutePoint target, uint map,
        bool fixedMove, CancellationToken token)
    {
        await Delay(TurnSettle, token).ConfigureAwait(false);
        var pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
        pose = await CalibrateAsync(pose, target, map, token).ConfigureAwait(false);
        var changed = false;
        for (var pass = 0; pass < 2; pass++)
        {
            if (pass > 0)
            {
                await Delay(TurnSettle, token).ConfigureAwait(false);
                pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            }

            var before = AngleErrors(pose, target);
            if (WithinTurnTolerance(before))
            {
                _turnsWithoutChange = 0;
                return (pose, true);
            }

            var dx = !fixedMove || Math.Abs(before.Yaw) > TurnYawTolerance ? DragX(before.Yaw, _yawGain, fixedMove) : 0;
            var dy = !fixedMove || Math.Abs(before.Pitch) > TurnYawTolerance ? DragY(before.Pitch, _pitchGain, fixedMove) : 0;
            var observed = await DragAndObserveAsync(pose.Camera, dx, dy, map, token).ConfigureAwait(false);
            if (observed is null) break;

            changed = true;
            pose = observed;
            var after = AngleErrors(pose, target);
            if (WithinTurnTolerance(after))
            {
                _turnsWithoutChange = 0;
                return (pose, true);
            }

            if (!Improved(before.Yaw, after.Yaw) && !Improved(before.Pitch, after.Pitch)) break;
        }

        if (changed) _turnsWithoutChange = 0;
        else if (++_turnsWithoutChange >= 2)
        {
            await RecoverRightMouseAsync(token).ConfigureAwait(false);
            _turnsWithoutChange = 0;
        }
        return (pose, false);
    }

    // WoW supplies its own device sensitivity. The drag algorithm consumes counts per degree.
    private async Task<RouteFollowPose> CalibrateAsync(RouteFollowPose pose, HuntRoutePoint target, uint map,
        CancellationToken token)
    {
        var errors = AngleErrors(pose, target);
        var x = !_yawCalibrated && Math.Abs(errors.Yaw) > StartingYawTolerance ? -Math.Sign(errors.Yaw) * 20 : 0;
        var y = !_pitchCalibrated && Math.Abs(errors.Pitch) > PitchTolerance ? Math.Sign(errors.Pitch) * 20 : 0;
        if (x == 0 && y == 0) return pose;
        var observed = await DragAndObserveAsync(pose.Camera, x, y, map, token).ConfigureAwait(false);
        if (observed is null) return pose;

        var yawPerCount = x == 0 ? 0 : ShortestYaw(observed.Camera.Yaw - pose.Camera.Yaw) / -x;
        var pitchPerCount = y == 0 ? 0 : (observed.Camera.PitchDown - pose.Camera.PitchDown) / y;
        if (yawPerCount is >= .01 and <= 2) { _yawGain = 1 / yawPerCount; _yawCalibrated = true; }
        if (pitchPerCount is >= .01 and <= 2) { _pitchGain = 1 / pitchPerCount; _pitchCalibrated = true; }
        return observed;
    }

    private async Task<RouteFollowPose?> DragAndObserveAsync(RouteCamera previous, int x, int y, uint map,
        CancellationToken token)
    {
        await MoveAsync(x, y, token).ConfigureAwait(false);
        await Delay(TurnSettle, token).ConfigureAwait(false);
        var started = _clock.GetTimestamp();
        do
        {
            var pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            if (AngleChanged(previous, pose.Camera))
                return await WaitForStableAnglesAsync(pose, map, token).ConfigureAwait(false);
            await Delay(AnglePoll, token).ConfigureAwait(false);
        } while (_clock.GetElapsedTime(started) <= AngleChangeTimeout);
        return null;
    }

    private async Task<RouteFollowPose> WaitForStableAnglesAsync(RouteFollowPose baseline, uint map, CancellationToken token)
    {
        var started = _clock.GetTimestamp();
        var steadySince = started;
        do
        {
            var pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
            if (AngleChanged(baseline.Camera, pose.Camera))
            {
                baseline = pose;
                steadySince = _clock.GetTimestamp();
            }
            else if (_clock.GetElapsedTime(steadySince) >= AngleStableWindow)
                return baseline;
            await Delay(AnglePoll, token).ConfigureAwait(false);
        } while (_clock.GetElapsedTime(started) <= AngleStableTimeout);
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
            Check(await input.MoveMouseRelativeAsync(stepX, stepY, token).ConfigureAwait(false), "移动鼠标");
            if (index >= prime && _drag.StepDelayMs > 0)
                await Delay(TimeSpan.FromMilliseconds(_drag.StepDelayMs), token).ConfigureAwait(false);
        }
    }

    private async Task RecoverRightMouseAsync(CancellationToken token)
    {
        Check(await input.MouseUpAsync(InputMouseButton.Right, token).ConfigureAwait(false), "恢复转向时松开右键");
        _right = false;
        await Delay(TimeSpan.FromMilliseconds(80), token).ConfigureAwait(false);
        Check(await ScreenPointMouseMover.MoveToAsync(input, _drag.RecoveryX, _drag.RecoveryY,
            cancellationToken: token).ConfigureAwait(false), "复位光标");
        _right = true;
        Check(await input.MouseDownAsync(InputMouseButton.Right, token).ConfigureAwait(false), "恢复转向时按下右键");
        await Delay(TimeSpan.FromMilliseconds(80), token).ConfigureAwait(false);
    }

    private static (double Yaw, double Pitch) AngleErrors(RouteFollowPose pose, HuntRoutePoint target)
    {
        var point = pose.Position.Point;
        var angles = TargetAngles(point, target, Distance(point, target));
        return (ShortestYaw(angles.Yaw - pose.Camera.Yaw), angles.Pitch - pose.Camera.PitchDown);
    }

    private static bool WithinTurnTolerance((double Yaw, double Pitch) errors) =>
        Math.Abs(errors.Yaw) <= TurnYawTolerance && Math.Abs(errors.Pitch) <= PitchTolerance;

    private static bool AngleChanged(RouteCamera baseline, RouteCamera current) =>
        Math.Abs(ShortestYaw(current.Yaw - baseline.Yaw)) >= MeaningfulAngleChange ||
        Math.Abs(current.PitchDown - baseline.PitchDown) >= MeaningfulAngleChange;

    private static bool Improved(double before, double after) =>
        Math.Abs(before) > .0001 && Math.Abs(after) < Math.Abs(before);

    internal static int DragX(double error, double gain, bool minimum) =>
        SignedDrag(-error * gain, error > 0 ? -1 : 1, minimum);

    internal static int DragY(double error, double gain, bool minimum) =>
        SignedDrag(error * gain, error > 0 ? 1 : -1, minimum);

    private static int SignedDrag(double amount, int fallback, bool minimum)
    {
        var counts = (int)Math.Round(amount, MidpointRounding.AwayFromZero);
        if (counts == 0) counts = fallback;
        return minimum && Math.Abs(counts) < 20 ? Math.Sign(counts) * 20 : counts;
    }
}
