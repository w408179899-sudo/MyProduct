using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal sealed class RouteWalkBlockedException(string message) : InvalidOperationException(message);

internal sealed record CoordinateNavigationRequest(string ClientDirectory, HuntRoutePoint Destination, bool Walk,
    CameraTurnCalibration? CameraCalibration = null);

internal sealed record CoordinateRoute(uint MapId, HuntRoutePoint Start, IReadOnlyList<HuntRoutePoint> Waypoints, double Length,
    bool ThroughDoor = false)
{
    internal HuntRoutePoint? ProjectedGoal { get; init; }

    public RouteExecutionRequest ToWalkRequest() =>
        new(new HuntRouteSettings { MapId = MapId, Points = Waypoints, Loop = false }, .85m,
            FromStart: true, PreciseNavigation: true, CornerReachDistance: ThroughDoor ? .6m : null);
}

internal sealed record CoordinateNavigationProgress(string Message, CoordinateRoute? Route = null,
    RouteExecutionProgress? Movement = null, RoutePosition? PlanningStart = null);

internal delegate Task NavigateToCoordinate(CoordinateNavigationRequest request,
    IProgress<CoordinateNavigationProgress> progress, CancellationToken token);
