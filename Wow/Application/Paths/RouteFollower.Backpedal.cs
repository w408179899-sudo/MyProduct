using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower
{
    private bool _backward;

    internal async Task BackpedalAsync(Func<HuntRoutePoint> lockedTarget, CancellationToken token)
    {
        var pose = await read(token).ConfigureAwait(false);
        var map = pose.Position.MapId;
        var bestDistance = PathRecordingBuffer.Distance(pose.Position.Point, lockedTarget());
        var lastProgress = _clock.GetTimestamp();
        try
        {
            await EnsureRightMouseDownAsync(token).ConfigureAwait(false);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                ValidatePose(pose, map);
                var target = lockedTarget();
                var distance = PathRecordingBuffer.Distance(pose.Position.Point, target);
                if (distance >= bestDistance + .25)
                {
                    bestDistance = distance;
                    lastProgress = _clock.GetTimestamp();
                }
                if (_clock.GetElapsedTime(lastProgress) >= StuckTime) return;

                if (!WithinTurnTolerance(AngleErrors(pose, target, routeMovement: false), _drag.PathYawTolerance))
                {
                    await StopBackwardAsync(token).ConfigureAwait(false);
                    var turn = await AlignAsync(target, map, _drag.PathYawTolerance, fixedMove: false, token, routeMovement: false)
                        .ConfigureAwait(false);
                    if (!turn.Aligned) return;
                }
                else if (!_backward)
                {
                    _backward = true;
                    Check(await input.KeyDownAsync("S", token).ConfigureAwait(false), "按下 S");
                }

                await Delay(PollInterval, token).ConfigureAwait(false);
                pose = await read(token).ConfigureAwait(false);
            }
        }
        finally { await ReleaseAsync().ConfigureAwait(false); }
    }

    private async Task StopBackwardAsync(CancellationToken token)
    {
        if (!_backward) return;
        Check(await input.KeyUpAsync("S", token).ConfigureAwait(false), "松开 S");
        _backward = false;
    }
}
