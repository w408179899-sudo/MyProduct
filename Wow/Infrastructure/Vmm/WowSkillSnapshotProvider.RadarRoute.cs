using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private RadarWalk? _radarWalk;

    internal async Task ExecuteRadarRouteAsync(HuntWorld expected, RouteExecutionRequest request,
        Func<RouteExecutionRequest, CancellationToken, Task> execute, CancellationToken token)
    {
        RadarWalk? walk = null;
        IReadOnlyList<HuntRoutePoint>? lastWaypoints = null;
        RadarActiveRoute? route = null;
        try
        {
            await execute(request with { WaypointChanged = PublishWaypoint }, token).ConfigureAwait(false);
        }
        finally
        {
            if (walk is not null) Interlocked.CompareExchange(ref _radarWalk, null, walk);
        }

        void PublishWaypoint(IReadOnlyList<HuntRoutePoint> points, int nextWaypoint)
        {
            if (Volatile.Read(ref _radarPosition) is { } pose && pose.Session == expected.Session)
            {
                if (walk is null)
                {
                    walk = new(pose.Session, pose.Generation);
                    Volatile.Write(ref _radarWalk, walk);
                }
                if (walk.Generation == pose.Generation)
                {
                    if (route is null || !ReferenceEquals(lastWaypoints, points))
                        route = new(Guid.NewGuid(), pose.Position.Point, points.ToArray(), nextWaypoint);
                    else
                        route = route with { NextWaypoint = nextWaypoint };
                    lastWaypoints = points;
                    Volatile.Write(ref walk.Route, route);
                }
            }
            request.WaypointChanged?.Invoke(points, nextWaypoint);
        }
    }

    private RoutePosition? WithActiveRadarRoute(RadarPositionPublication? position)
    {
        if (position is null) return null;
        var walk = Volatile.Read(ref _radarWalk);
        return walk is not null && walk.Session == position.Session && walk.Generation == position.Generation &&
            Volatile.Read(ref walk.Route) is { } route ? position.Position with { ActiveRoute = route } : position.Position;
    }

    private sealed record RadarPositionPublication(SkillGameSession Session, Guid Generation, RoutePosition Position);

    private sealed record RadarWalk(SkillGameSession Session, Guid Generation)
    {
        internal RadarActiveRoute? Route;
    }
}
