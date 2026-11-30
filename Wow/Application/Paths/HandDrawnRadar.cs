using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Radar;

namespace Wow.Application.Paths;

internal sealed class HandDrawnRadar
{
    private readonly RadarRoutePlanner _planner = new();
    private RadarNavigationGraph? _graph;
    private RadarWall[] _graphWalls = [];
    private ObstacleSegment[] _graphLegacy = [];

    public static bool IsDirect(HuntRoutePoint start, HuntRoutePoint end, NavigationRadarMap map, ObstacleSettings settings)
        => RadarGeometry.IsPathClear(ToRadar(start), ToRadar(end), MakeObstacles(OnFloor(map, start.Z), settings.Segments));

    public RadarRoutePlan Plan(HuntRoutePoint start, HuntRoutePoint end, NavigationRadarMap map, ObstacleSettings settings,
        CancellationToken token)
    {
        var walls = OnFloor(map, start.Z);
        var obstacles = MakeObstacles(walls, settings.Segments);
        var origin = ToRadar(start);
        var goal = ToRadar(end);
        var precision = (double)settings.Precision;
        if (RadarGeometry.IsPathClear(origin, goal, obstacles))
            return _planner.Plan(new(origin, goal, obstacles));

        if (_graph is null || _graph.ExtensionMeters != precision || !_graphWalls.SequenceEqual(walls) ||
            !_graphLegacy.SequenceEqual(settings.Segments))
        {
            _graph = RadarNavigationGraphBuilder.Prepare(obstacles, cancellationToken: token, extensionMeters: precision);
            _graphWalls = walls;
            _graphLegacy = settings.Segments.ToArray();
        }
        return _planner.Plan(new(origin, goal, obstacles, NavigationGraph: _graph));
    }

    public RouteExecutionRequest? Prepare(RoutePosition start, RouteExecutionRequest request, NavigationRadarMap map,
        ObstacleSettings settings, CancellationToken token)
    {
        if (!settings.Enabled || request.Route.Points.Count != 1 || map.MapId != start.MapId) return request;
        var target = request.Route.Points[0];
        var route = Plan(start.Point, target, map, settings, token);
        if (!route.Success) return null;
        if (route.Direct) return request;

        var corners = route.Points.Skip(1).SkipLast(1)
            .Select(point => new HuntRoutePoint((decimal)point.X, (decimal)point.Y, start.Point.Z));
        return request with
        {
            Route = request.Route with { Points = [.. corners, target], Loop = false, ReverseAtEnd = false },
            FromStart = true, CornerReachDistance = .6m
        };
    }

    private static RadarWall[] OnFloor(NavigationRadarMap map, decimal height) =>
        map.Walls.Where(wall => wall.IsOnFloor(height)).ToArray();

    private static RadarObstacleSegment[] MakeObstacles(RadarWall[] walls, IReadOnlyList<ObstacleSegment> legacy) =>
        [.. walls.Select(wall => new RadarObstacleSegment { Start = ToRadar(wall.Start), End = ToRadar(wall.End) }),
            .. legacy.Select(s => new RadarObstacleSegment { Start = new((double)s.X1, (double)s.Y1), End = new((double)s.X2, (double)s.Y2) })];

    private static RadarPoint ToRadar(HuntRoutePoint point) => new((double)point.X, (double)point.Y);
}
