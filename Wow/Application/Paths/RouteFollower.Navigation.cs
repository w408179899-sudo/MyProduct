using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower
{
    private const decimal NavigationHeightTolerance = 1.65m;
    private static readonly TimeSpan StopSampleInterval = TimeSpan.FromMilliseconds(70);
    private static readonly TimeSpan StopStableWindow = TimeSpan.FromMilliseconds(210);
    private static readonly TimeSpan StopObservationWindow = TimeSpan.FromMilliseconds(700);

    private async Task<RouteFollowPose> ConfirmNavigationStopAsync(RouteFollowPose pose, uint map, CancellationToken token)
    {
        await ReleaseAsync().ConfigureAwait(false);
        var (observed, settled) = await ObserveStopAsync(pose, map, token).ConfigureAwait(false);
        if (settled) return observed;

        if (input is IInputStateReset reset)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            Check(await reset.ReleaseAllAsync(deadline.Token).ConfigureAwait(false), "到达终点后重新释放键鼠");
            (observed, settled) = await ObserveStopAsync(observed, map, token).ConfigureAwait(false);
            if (settled) return observed;
        }

        throw new InvalidOperationException("已释放脚本按键，但角色仍在移动。请检查游戏自动奔跑或其他输入。");
    }

    private async Task<(RouteFollowPose Pose, bool Settled)> ObserveStopAsync(RouteFollowPose pose, uint map, CancellationToken token,
        TimeSpan? window = null)
    {
        var started = _clock.GetTimestamp();
        var steadySince = started;
        var anchor = pose.Position.Point;
        do
        {
            await Delay(StopSampleInterval, token).ConfigureAwait(false);
            pose = await read(token).ConfigureAwait(false);
            ValidatePose(pose, map);
            var now = _clock.GetTimestamp();
            var point = pose.Position.Point;
            if (Distance(anchor, point) > .12 || Math.Abs(anchor.Z - point.Z) > .25m)
            {
                anchor = point;
                steadySince = now;
            }
            else if (_clock.GetElapsedTime(steadySince, now) >= StopStableWindow)
                return (pose, true);
        } while (_clock.GetElapsedTime(started) < (window ?? StopObservationWindow));
        return (pose, false);
    }

    private static bool CrossedArrivalRadius(HuntRoutePoint from, HuntRoutePoint to, HuntRoutePoint target, double reach, bool checkHeight)
    {
        var dx = (double)(to.X - from.X);
        var dy = (double)(to.Y - from.Y);
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared <= .01 || lengthSquared > 64) return false;
        var x = (double)(target.X - from.X);
        var y = (double)(target.Y - from.Y);
        var t = (x * dx + y * dy) / lengthSquared;
        if (t <= 0 || t >= 1) return false;
        var missX = x - t * dx;
        var missY = y - t * dy;
        var height = from.Z + (decimal)t * (to.Z - from.Z);
        return missX * missX + missY * missY <= reach * reach && (!checkHeight || Math.Abs(height - target.Z) <= NavigationHeightTolerance);
    }
}
