using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal sealed record RouteCamera(double Yaw, double PitchDown, DateTimeOffset CapturedAt);
internal sealed record RouteFollowPose(RoutePosition Position, RouteCamera Camera, bool IsDead);
internal sealed record RouteExecutionRequest(HuntRouteSettings Route, decimal ReachDistance, bool FromStart = false,
    bool PreciseNavigation = false, decimal? CornerReachDistance = null, CameraTurnCalibration? CameraCalibration = null);
internal sealed record RouteExecutionProgress(int PointNumber, int PointCount, double Distance, RoutePosition Position);
internal delegate Task ExecuteRoute(RouteExecutionRequest request, IProgress<RouteExecutionProgress> progress, CancellationToken token);
