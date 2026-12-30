using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Core.Paths;

// Station coordinates describe the endpoints. Walk only the approach points, keeping the player off counters.
internal sealed record CityLeg(HuntRoutePoint Origin, HuntRoutePoint Destination, HuntRoutePoint[] Approach);

internal sealed record CityRoute(string Key, HuntRoutePoint Flight, CleanupNpcBinding Merchant, uint MailEntry,
    HuntRoutePoint Mail, CleanupNpcBinding Auction, HuntRoutePoint[][] paths, HuntRoutePoint[]? InnToMerchant = null,
    HuntRoutePoint? TowerJump = null)
{
    internal IReadOnlyList<CityLeg> Legs { get; } =
    [
        new(Flight, Merchant.Position!.Value, paths[0]),
        new(Merchant.Position.Value, Mail, paths[1]),
        new(Mail, Auction.Position!.Value, paths[2]),
        new(Auction.Position.Value, Flight, paths[3])
    ];

    internal HuntRoutePoint[] MerchantToFlight { get; init; } = paths[0].Reverse().ToArray();
    internal uint MapId => Merchant.MapId;

    internal static CityRoute? Find(string? key, uint? merchantEntry = null) => key switch
    {
        "Stormwind" => StormwindMaintenance.Route,
        "Orgrimmar" => OrgrimmarMaintenance.Route,
        "Ironforge" => merchantEntry == IronforgeMaintenance.Bow.EntryId
            ? IronforgeMaintenance.BowRoute : IronforgeMaintenance.GunRoute,
        _ => null
    };

    internal static MaintenanceSettings Resolve(MaintenanceSettings settings, EquippedRangedWeapon? weapon = null)
    {
        var city = settings.City;
        if (city?.Key == "Ironforge" && weapon is not null)
            city = weapon is { ItemClass: 2, Subclass: 2 or 18 }
                ? IronforgeMaintenance.BowRoute : IronforgeMaintenance.GunRoute;
        return city is null ? settings : settings with
        {
            CleanupNpc = city.Merchant, RepairNpc = city.Merchant, ArrowNpc = city.Merchant,
            AuctionNpc = settings.AuctionNpc is { IsValid: true, CanAuction: true, Position: not null } bound &&
                bound.EntryId == city.Auction.EntryId && bound.MapId == city.MapId ? city.Auction : null
        };
    }

    internal bool InCity(HuntRoutePoint p) => MapId == 1 ? TaxiStation.InOrgrimmar(p) :
        PathRecordingBuffer.Distance(p, Flight) < 320;

    internal bool DirectFromHearthstone(bool confirmed, RoutePosition landing) =>
        confirmed && landing.MapId == MapId && InCity(landing.Point);

    internal CoordinateRoute? Plan(RoutePosition start, HuntRoutePoint destination, IHuntNavigation navigation,
        HuntMonsterObstacles? obstacles, CancellationToken token, bool fromInn = false, bool fromMerchant = false)
    {
        token.ThrowIfCancellationRequested();
        if (start.MapId != MapId) return null;
        if (!Legs.Any(leg => leg.Destination == destination)) return null;
        var arrival = destination == Flight ? RouteArrival.FlightMaster :
            destination == Auction.Position ? RouteArrival.Auctioneer :
            RouteArrival.Ground(destination == Mail ? 3 : (double)RouteArrival.MerchantInteractionReach);
        var planned = navigation.PlanCityArrival(start, destination, arrival, obstacles, token);
        token.ThrowIfCancellationRequested();
        if (planned is { Waypoints.Count: > 0 } && planned.MapId == MapId && planned.Start == start.Point &&
            arrival.Contains(planned.Waypoints[^1], destination) && obstacles?.Blocks(planned) != true)
            return planned;
        return PlanFixed(start, destination, navigation, obstacles, token, fromInn, fromMerchant);
    }

    internal CoordinateRoute? PlanFixed(RoutePosition start, HuntRoutePoint destination, IHuntNavigation navigation,
        HuntMonsterObstacles? obstacles, CancellationToken token, bool fromInn = false, bool fromMerchant = false)
    {
        var route = BuildRoute(start, destination, navigation, obstacles, token, fromInn, fromMerchant);
        if (route is null) return null;
        return route with { BuiltInCityRoute = true, SmoothGround = navigation.PrepareFixedGround(route, obstacles, token) };
    }

    private CoordinateRoute? BuildRoute(RoutePosition start, HuntRoutePoint destination, IHuntNavigation navigation,
        HuntMonsterObstacles? obstacles, CancellationToken token, bool fromInn = false, bool fromMerchant = false)
    {
        token.ThrowIfCancellationRequested();
        if (start.MapId != MapId) return null;
        if (Key == "Stormwind" && destination == Auction.Position &&
            PathRecordingBuffer.Distance(start.Point, Flight) <= 30 && Math.Abs(start.Point.Z - Flight.Z) <= 2)
        {
            var toMail = BuildRoute(start, Mail, navigation, obstacles, token);
            if (toMail is null) return null;
            var toAuction = BuildRoute(start with { Point = toMail.Waypoints[^1] }, destination, navigation, obstacles, token);
            if (toAuction is null) return null;
            var offset = toMail.Waypoints.Count;
            var combined = toMail with
            {
                Waypoints = toMail.Waypoints.Concat(toAuction.Waypoints).ToArray(),
                Length = toMail.Length + toAuction.Length,
                ProjectedGoal = toAuction.ProjectedGoal,
                PreciseCorners = toMail.PreciseCorners.Concat(toAuction.PreciseCorners).ToHashSet(),
                PlannedLegs = toMail.PlannedIndices().Concat(toAuction.PlannedIndices().Select(i => i + offset)).ToHashSet()
            };
            return obstacles?.Blocks(combined) == true || !navigation.AllowsFixedRoute(combined) ? null : combined;
        }
        if (Key == "Orgrimmar" && destination == Flight &&
            OrgrimmarInnRoute.TryCreate(start, destination) is { } ascent)
            return obstacles?.Blocks(ascent) == true || !navigation.AllowsFixedRoute(ascent) ? null : ascent;
        var leg = Legs.FirstOrDefault(candidate => candidate.Destination == destination);
        if (leg is null) return null;
        var merchant = destination == Merchant.Position;
        var path = fromMerchant && destination == Flight ? MerchantToFlight :
            fromInn && merchant && InnToMerchant is not null ? InnToMerchant : leg.Approach;
        var nearest = Enumerable.Range(0, path.Length).MinBy(i => PathRecordingBuffer.Distance(start.Point, path[i]));
        var distance = PathRecordingBuffer.Distance(start.Point, path[nearest]);
        var first = distance <= 1.2 && nearest < path.Length - 1 ? nearest + 1 : nearest;
        List<HuntRoutePoint> points = [];
        HashSet<int> plannedLegs = [];
        HashSet<HuntRoutePoint> precise = [];
        if (distance > 3 || Math.Abs(start.Point.Z - path[nearest].Z) > 1.5m)
        {
            var join = navigation.PlanTravelLeg(start, path[nearest], .85, token, obstacles);
            if (join is null || join.MapId != MapId || PathRecordingBuffer.Distance(join.Waypoints.LastOrDefault(start.Point), path[nearest]) > .85)
                return null;
            points.AddRange(join.Waypoints);
            plannedLegs.UnionWith(join.PlannedIndices());
            precise.UnionWith(join.PreciseCorners);
            precise.UnionWith(join.CenteredCorners);
            precise.Add(path[nearest]);
            first = nearest + 1;
        }
        points.AddRange(path.Skip(first));
        if (points.Count == 0) return null;
        var length = points.Prepend(start.Point).Zip(points, PathRecordingBuffer.Distance).Sum();
        var jump = TowerJump is { } step && destination == Flight ? points.IndexOf(step) : -1;
        if (Key == "Orgrimmar") precise.UnionWith(OrgrimmarMaintenance.PreciseCorners);
        else precise.UnionWith(points);
        var route = new CoordinateRoute(MapId, start.Point, points, length)
        {
            PreciseCorners = precise,
            PlannedLegs = plannedLegs,
            JumpWaypoints = jump < 0 ? [] : [jump],
            DetailedGround = true, FinalReach = merchant ? .35m : .85m, ProjectedGoal = points[^1]
        };
        return obstacles?.Blocks(route) == true || !navigation.AllowsFixedRoute(route) ? null : route;
    }
}
