using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Radar;

namespace Wow.Core.Paths;

internal sealed class RouteHazardException() : InvalidOperationException("行进路线出现动态障碍，已中断移动。");

internal sealed class RouteWalkBlockedException(string message) : InvalidOperationException(message)
{
    internal HuntRoutePoint? StoppedAt { get; init; }
    internal HuntRoutePoint? StalledHeading { get; init; }
    internal HuntRoutePoint? BlockedWaypoint { get; init; }
}

// A long walk may cross several unrelated stairs. Never spend another attempt on
// the same obstruction, even after a side step (up to seven yards) or a loop.
internal sealed class WalkReplans
{
    private readonly List<HuntRoutePoint?> _stops = [];

    internal bool TryAdd(HuntRoutePoint? stop)
    {
        if (_stops.Count >= 4) return false;
        foreach (var previous in _stops)
            if (previous is not { } a || stop is not { } b || PathRecordingBuffer.Distance(a, b) < 8)
                return false;
        _stops.Add(stop);
        return true;
    }
}

internal sealed record CoordinateNavigationRequest(string ClientDirectory, HuntRoutePoint Destination, bool Walk,
    CameraTurnCalibration? CameraCalibration = null)
{
    internal bool Auctioneer { get; init; }
    internal bool? SmoothNavigation { get; init; }
    internal RouteArrival? ServiceArrival { get; init; }
    internal RouteArrival Arrival => ServiceArrival ?? RouteArrival.Coordinate(Auctioneer);
    // Only the planner can prove that an offset stand has continuous, unobstructed ground.
    internal RouteArrival PlanningArrival => ServiceArrival ?? (Auctioneer ? RouteArrival.Auctioneer : RouteArrival.RadarCoordinate);
    internal RouteExecutionRequest WalkRoute(CoordinateRoute route, decimal tolerance) =>
        (Auctioneer || ServiceArrival.HasValue || route.Waypoints.Count == 0 ? route.ToWalkRequest() :
        PathRecordingBuffer.Distance(route.Waypoints[^1], Destination) > .85 ? route.ToWalkRequest(tolerance) :
        route.GroundWalk(tolerance - (decimal)PathRecordingBuffer.Distance(route.Waypoints[^1], Destination), tolerance))
        with { RecoverStalledStep = true };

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
    internal HuntRoutePoint? StartCorrection { get; init; }
    internal SmoothGround? SmoothGround { get; init; }
    internal bool BuiltInCityRoute { get; init; }
    internal bool TemporaryRetreat { get; init; }
    internal bool AtFootOfSlope { get; init; }
    internal bool DetailedGround { get; init; }
    internal IReadOnlyCollection<HuntRoutePoint> CenteredCorners { get; init; } = [];
    internal IReadOnlyList<int> JumpWaypoints { get; init; } = [];
    internal IReadOnlyCollection<HuntRoutePoint> PreciseCorners { get; init; } = [];
    // Only explicitly paired off-mesh endpoints can bypass the continuous ground trace.
    internal IReadOnlyList<int> DoorExits { get; init; } = [];
    internal bool SupportsSmoothGround => RecordedPassages == 0 &&
        (JumpWaypoints.Count == 0 || SmoothGround?.PreciseLegs is { } precise && JumpWaypoints.All(precise.Contains)) &&
        (!ThroughDoor || DoorExits.Count > 0 && DoorExits.All(i => i > 0 && i < Waypoints.Count &&
            PreciseCorners.Contains(Waypoints[i - 1]) && PreciseCorners.Contains(Waypoints[i])));
    internal int RecordedPassages { get; init; }
    // Each index describes the incoming segment. A recorded entrance can also be an A* endpoint.
    internal IReadOnlySet<int>? PlannedLegs { get; init; }
    internal bool IsPlannedLeg(int index) => index >= 0 && index < Waypoints.Count &&
        (PlannedLegs?.Contains(index) ?? (RecordedPassages == 0 &&
            (!ThroughDoor || PreciseCorners.Count > 0 && !PreciseCorners.Contains(Waypoints[index])) &&
            !JumpWaypoints.Contains(index)));

    internal IEnumerable<int> PlannedIndices() => Enumerable.Range(0, Waypoints.Count).Where(IsPlannedLeg);
    internal decimal FinalReach { get; init; } = .85m;
    internal bool CanReplanGround => !ThroughDoor && RecordedPassages == 0 && PlannedLegs is null &&
        JumpWaypoints.Count == 0 && PreciseCorners.Count == 0 &&
        !(DetailedGround && MapId == 1 && Enumerable.Range(0, Waypoints.Count).Any(i => FlightStairCornerReach(i).HasValue));

    // Arrival limits apply to the destination only, independently of ordinary turns.
    internal RouteExecutionRequest GroundWalk(decimal tolerance, decimal cornerTolerance)
    {
        var walk = ToWalkRequest(cornerTolerance);
        if (tolerance <= FinalReach || FinalReach != .85m || ThroughDoor || RecordedPassages > 0 ||
            Waypoints.Count == 0 || JumpWaypoints.Contains(Waypoints.Count - 1) ||
            walk.CornerReachOverride?.Invoke(Waypoints.Count - 1) is not null)
            return walk;
        return walk with { ReachDistance = Math.Min(5m, tolerance), CornerReachDistance = walk.CornerReachDistance ?? FinalReach };
    }

    public RouteExecutionRequest ToWalkRequest(decimal? navigationReach = null)
    {
        decimal? original = DetailedGround ? .45m : ThroughDoor ? .6m : null;
        // Older door and recorded routes have no per-point passage information.
        var useSlider = navigationReach.HasValue && (!ThroughDoor && RecordedPassages == 0 || PreciseCorners.Count > 0);
        return new(new HuntRouteSettings { MapId = MapId, Points = Waypoints, Loop = false }, FinalReach,
            FromStart: true, PreciseNavigation: true, CornerReachDistance: useSlider ? navigationReach : original)
        {
            NavigationReach = navigationReach,
            StartCorrection = StartCorrection is { } stand && Waypoints.Count > 0 && Waypoints[0] == stand ? stand : null,
            DoorExits = ThroughDoor && SupportsSmoothGround ? DoorExits : [],
            SmoothGround = !SupportsSmoothGround || SmoothGround is null
                ? null : SmoothGround with { AllowReplan = SmoothGround.AllowReplan && CanReplanGround,
                    CenteredCorners = CenteredCorners },
            IsOrdinaryPlannedCorner = index => index < Waypoints.Count - 1 && IsPlannedLeg(index) &&
                !PreciseCorners.Contains(Waypoints[index]) && !JumpWaypoints.Contains(index),
            CornerReachOverride = index => TurnReach(index) ??
                (useSlider && (PreciseCorners.Contains(Waypoints[index]) || JumpWaypoints.Contains(index)) ? original ?? FinalReach : null),
            JumpWaypoints = JumpWaypoints,
            ShowOnRadar = true
        };
    }

    private decimal? TurnReach(int index) =>
        index == 0 && StartCorrection == Waypoints[index] ? .4m :
        DetailedGround && MapId == 1 && FlightStairCornerReach(index) is { } stairReach ? stairReach :
        CenteredCorners.Contains(Waypoints[index]) ? .35m : null;

    private decimal? FlightStairCornerReach(int index)
    {
        if (JumpWaypoints.Contains(index)) return null;

        var waypoint = Waypoints[index];
        // Reach the outside of the Orgrimmar stair turn before aiming up the next flight.
        if (waypoint is { X: >= 1676m and <= 1676.65m, Y: >= -4334.75m and <= -4334.10m, Z: >= 55.9m and <= 56.4m } &&
            index + 1 < Waypoints.Count && Waypoints[index + 1].Z > waypoint.Z)
            return .38m;

        // Orgrimmar flight tower and Thunder Bluff totem tower stair bounds, from verified routes.
        return waypoint is
            { X: >= 1669.8m and <= 1677.4m, Y: >= -4339.5m and <= -4332m, Z: >= 33m and <= 61.3m } or
            { X: >= -1198.5m and <= -1190.3m, Y: >= 22m and <= 37.25m, Z: > 165m and < 176.5m }
            ? .90m : null;
    }
}

internal sealed record CoordinateNavigationProgress(string Message, CoordinateRoute? Route = null,
    RouteExecutionProgress? Movement = null, RoutePosition? PlanningStart = null, RoutePosition? CurrentPosition = null);

internal delegate Task NavigateToCoordinate(CoordinateNavigationRequest request,
    IProgress<CoordinateNavigationProgress> progress, CancellationToken token);
