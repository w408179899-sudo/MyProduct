using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private RadarWalk? _radarWalk;
    private long _radarRequestedUntil;
    private long _nextIdleRadarScan;
    private RadarUnitPublication? _radarUnits;
    private sealed record RadarUnitPublication(SkillGameSession Session, Guid Generation, RadarUnits Units, long NextScan);

    private bool RadarSurveyDue => Environment.TickCount64 < Volatile.Read(ref _radarRequestedUntil) &&
        (_radarUnits is not { } last || Environment.TickCount64 >= last.NextScan);

    private void PublishRadarUnits(HuntMonsters survey, HuntRoutePoint[]? enemies)
    {
        var units = new RadarUnits(DateTimeOffset.UtcNow, survey.Units.Where(m => m.Position.HasValue).ToArray(), enemies ?? []);
        Volatile.Write(ref _radarUnits, new(survey.Session, _publicationGeneration, units, Environment.TickCount64 + 900));
    }

    // The idle position stream owns its provider. A running worker instead reuses its normal nearby scans.
    internal RoutePosition? CaptureIdleRadar(CancellationToken token)
    {
        Volatile.Write(ref _radarRequestedUntil, Environment.TickCount64 + 1500);
        if (RadarSurveyDue && Environment.TickCount64 >= _nextIdleRadarScan)
        {
            _nextIdleRadarScan = Environment.TickCount64 + 900;
            Capture(Nearby, token);
        }
        return Capture(Position, token) is null ? null : WithActiveRadarRoute(_radarPosition);
    }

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
        var units = Volatile.Read(ref _radarUnits);
        var sample = units is not null && units.Generation == position.Generation && units.Session == position.Session &&
            Environment.TickCount64 < units.NextScan + 2500
            ? position.Position with { RadarUnits = units.Units } : position.Position;
        return walk is not null && walk.Session == position.Session && walk.Generation == position.Generation &&
            Volatile.Read(ref walk.Route) is { } route ? sample with { ActiveRoute = route } : sample;
    }

    private sealed record RadarPositionPublication(SkillGameSession Session, Guid Generation, RoutePosition Position);

    private sealed record RadarWalk(SkillGameSession Session, Guid Generation)
    {
        internal RadarActiveRoute? Route;
    }
}
