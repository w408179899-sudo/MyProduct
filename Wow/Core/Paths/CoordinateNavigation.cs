using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Radar;

namespace Wow.Core.Paths;

internal sealed class RouteWalkBlockedException(string message) : InvalidOperationException(message);

internal sealed record CoordinateNavigationRequest(string ClientDirectory, HuntRoutePoint Destination, bool Walk,
    CameraTurnCalibration? CameraCalibration = null)
{
    internal uint? ExpectedMapId { get; init; }
    internal IReadOnlyList<RadarDoor>? RadarDoors { get; init; }
    internal decimal? WalkDistanceLimit { get; init; }

    internal void EnsureStart(RoutePosition current)
    {
        if (ExpectedMapId is { } expected && current.MapId != expected)
            throw new InvalidOperationException(UiText.Get("角色已换地图，请在当前地图重新选择目标。"));
        if (!Walk || WalkDistanceLimit is not { } limit) return;

        var dx = (double)(Destination.X - current.Point.X);
        var dy = (double)(Destination.Y - current.Point.Y);
        var distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance > (double)limit)
            throw new InvalidOperationException(UiText.Format(
                "目标距角色 {0:F1} 码，超过走路上限 {1:0} 码。请选择中途点或调高上限。", distance, limit));
    }
}

internal sealed record CoordinateRoute(uint MapId, HuntRoutePoint Start, IReadOnlyList<HuntRoutePoint> Waypoints, double Length,
    bool ThroughDoor = false)
{
    internal HuntRoutePoint? ProjectedGoal { get; init; }
    internal bool DetailedGround { get; init; }
    internal IReadOnlyList<int> JumpWaypoints { get; init; } = [];
    internal int RecordedPassages { get; init; }

    public RouteExecutionRequest ToWalkRequest() =>
        new(new HuntRouteSettings { MapId = MapId, Points = Waypoints, Loop = false }, .85m,
            FromStart: true, PreciseNavigation: true, CornerReachDistance: DetailedGround ? .45m : ThroughDoor ? .6m : null)
        {
            CornerReachOverride = DetailedGround && MapId == 1 ? FlightStairCornerReach : null,
            JumpWaypoints = JumpWaypoints
        };

    private decimal? FlightStairCornerReach(int index)
    {
        if (JumpWaypoints.Contains(index)) return null;

        // Orgrimmar flight tower and Thunder Bluff totem tower stair bounds, from verified routes.
        return Waypoints[index] is
            { X: >= 1669.8m and <= 1677.4m, Y: >= -4339.5m and <= -4332m, Z: >= 33m and <= 61.3m } or
            { X: >= -1198.5m and <= -1190.3m, Y: >= 22m and <= 37.25m, Z: > 165m and < 176.5m }
            ? .90m : null;
    }
}

internal sealed record CoordinateNavigationProgress(string Message, CoordinateRoute? Route = null,
    RouteExecutionProgress? Movement = null, RoutePosition? PlanningStart = null, RoutePosition? CurrentPosition = null);

internal delegate Task NavigateToCoordinate(CoordinateNavigationRequest request,
    IProgress<CoordinateNavigationProgress> progress, CancellationToken token);
