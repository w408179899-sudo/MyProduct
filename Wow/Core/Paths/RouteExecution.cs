using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Core.Paths;

internal sealed record RouteCamera(double Yaw, double PitchDown, DateTimeOffset CapturedAt)
{
    internal CameraProjection? Projection { get; init; }
}
internal sealed record RouteFollowPose(RoutePosition Position, RouteCamera Camera, bool IsDead);
internal sealed record RadarActiveRoute(Guid Id, HuntRoutePoint Start, IReadOnlyList<HuntRoutePoint> Waypoints, int NextWaypoint);
internal sealed record RouteExecutionRequest(HuntRouteSettings Route, decimal ReachDistance, bool FromStart = false,
    bool PreciseNavigation = false, decimal? CornerReachDistance = null, CameraTurnCalibration? CameraCalibration = null)
{
    // Null keeps the current route. A replacement with no waypoints ends movement.
    internal Func<RoutePosition, bool, CancellationToken, CoordinateRoute?>? RefreshRoute { get; init; }
    // A detour can switch to direct pursuit during the same walk. Null keeps normal route precision.
    internal Func<int?>? ChaseStartAngle { get; init; }
    internal bool SmoothPursuit { get; init; }
    // Smooth pursuit is also used to approach corpses. Only monster approaches
    // opt into fast turns, independently of the smooth navigation setting.
    internal bool CombatApproach { get; init; }
    // Escape turns may be fast on any surface. Starting before full alignment
    // additionally requires a traced arc and a current threat check on each chord.
    internal bool EscapeTurn { get; init; }
    // A short recovery step out of danger uses regular steering but no competition scan.
    internal bool DangerRecovery { get; init; }
    internal bool IsEscape => EscapeTurn || DangerRecovery;
    internal Func<RoutePosition, bool, RouteExecutionRequest?>? UpdateFlight { get; init; }
    internal Func<HuntRoutePoint, HuntRoutePoint, bool>? EscapeArcClear { get; init; }
    internal Func<DateTimeOffset, HuntRoutePoint?>? PursuitHeading { get; init; }
    internal double CombatYawTolerance { get; init; } = AccountAutomationSettings.DefaultCombatYawTolerance;
    // Update a single pursuit point without restarting the walk or its progress timers.
    internal Func<HuntRoutePoint>? MovingTarget { get; init; }
    internal Action<IReadOnlyList<HuntRoutePoint>, int>? WaypointChanged { get; init; }
    internal bool ShowOnRadar { get; init; }
    internal SmoothGround? SmoothGround { get; init; }
    internal IReadOnlyList<int> DoorExits { get; init; } = [];
    internal HuntRoutePoint? StartCorrection { get; init; }
    internal Func<HuntMonsterObstacles>? MovementObstacles { get; init; }
    internal Func<HuntMonsterObstacles>? PlanningObstacles { get; init; }
    internal Func<long>? ObstacleScan { get; init; }
    internal Func<RoutePosition, CoordinateRoute?>? TakeAvoidance { get; init; }
    internal TimeSpan? PreciseProgressTimeout { get; init; }
    internal bool RecoverStalledStep { get; init; }
    internal decimal? NavigationReach { get; init; }
    internal Func<int, bool>? IsOrdinaryPlannedCorner { get; init; }
    internal Func<int, decimal?>? CornerReachOverride { get; init; }
    internal IReadOnlyList<int> JumpWaypoints { get; init; } = [];
}
internal sealed record RouteExecutionProgress(int PointNumber, int PointCount, double Distance, RoutePosition Position);
internal delegate Task ExecuteRoute(RouteExecutionRequest request, IProgress<RouteExecutionProgress> progress, CancellationToken token);
