using Wow.Core.Accounts;

namespace Wow.Core.Paths;

// Route endpoint acceptance is separate from the follower's steering and stopping tolerances.
internal readonly record struct RouteArrival(double Radius, decimal? MaxHeight)
{
    internal const decimal StationReach = 2.75m;
    internal const decimal MerchantInteractionReach = 4m;
    internal static RouteArrival FlightMaster => new((double)StationReach, 2.5m);
    internal static RouteArrival Auctioneer => new(CleanupNpcBinding.AuctionApproachReach, 2.5m);
    internal static RouteArrival Ground(double radius) => new(radius, 2.5m);
    internal static RouteArrival RadarCoordinate => new(3, 1.75m);
    internal static RouteArrival Coordinate(bool auctioneer) => auctioneer ? Auctioneer : new(.85, null);

    internal bool Contains(HuntRoutePoint point, HuntRoutePoint target) =>
        (MaxHeight is null || Math.Abs(point.Z - target.Z) <= MaxHeight) &&
        PathRecordingBuffer.Distance(point, target) <= Radius;
}
