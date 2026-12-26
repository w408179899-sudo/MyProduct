using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal static class StormwindMageTower
{
    // 71619 AreaTrigger.db2, map 0, record 704. Walk to supported ground inside
    // the sphere. Only an observed position on the lower floor completes transit.
    internal static readonly HuntRoutePoint Trigger = new(-9020.09m, 880.502m, 151.576m);
    internal static readonly HuntRoutePoint Entrance = new(-9018m, 879.2m, 148.6184m);
    internal static bool NeedsPortal(RoutePosition start, HuntRoutePoint target, RouteArrival? service) =>
        start.MapId == 0 && service == RouteArrival.Ground(4) &&
        PathRecordingBuffer.Distance(start.Point, StormwindMaintenance.Flight) < 30 &&
        target is { X: >= -9020 and <= -8980, Y: >= 840 and <= 895, Z: >= 28 and <= 31 };

    internal static bool InTrigger(HuntRoutePoint point, decimal tolerance = 0) =>
        PathRecordingBuffer.Distance(point, Trigger) + (double)tolerance <= 7;

    internal static bool Landed(RoutePosition position) => position.MapId == 0 &&
        RouteArrival.Ground(8).Contains(position.Point, new(-9008.812m, 876.7883m, 29.6207m));
}
