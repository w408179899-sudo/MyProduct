using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan TaxiConfirmation = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TaxiSettle = TimeSpan.FromMilliseconds(700);

    private async Task<HuntMove?> TryTravelByTaxiAsync(MaintenanceTrip trip, HuntWorld frame, HuntRoutePoint destination,
        decimal reach, CoordinateRoute? ground, HuntMonsterObstacles obstacles, CancellationToken token)
    {
        if (trip.TaxiCompared != destination)
        {
            trip.TaxiCompared = destination;
            trip.TaxiPlan = null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                trip.TaxiPlan = MaintenanceTaxiRoute.Choose(navigation!, frame.Position, destination, reach,
                    settings.Maintenance.TaxiDistanceThreshold, ground, obstacles, budget.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
            {
                logger.Warn("hunt.maintenance.taxi_plan_timeout");
            }
            if (trip.TaxiPlan is { } chosen)
                logger.Info("hunt.maintenance.taxi_planned", new Dictionary<string, object?>
                {
                    ["from"] = chosen.From.EntryId, ["to"] = chosen.To.EntryId,
                    ["taxiSeconds"] = chosen.Seconds, ["groundSeconds"] = chosen.GroundSeconds
                });
        }
        if (trip.TaxiPlan is not { } plan) return null;
        if (!AtMaintenancePoint(frame.Position.Point, plan.From.Master, MerchantReach))
        {
            var approach = await TravelForMaintenanceAsync(trip, frame, plan.From.Master, MerchantReach, token,
                considerTaxi: false).ConfigureAwait(false);
            if (approach != HuntMove.Arrived)
            {
                if (approach == HuntMove.Blocked) trip.TaxiPlan = null;
                return approach == HuntMove.Blocked ? HuntMove.Interrupted : approach;
            }
        }

        var atStation = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (atStation.Session != frame.Session || atStation.Life != HuntLife.Alive || atStation.OnTaxi != false ||
            !AtMaintenancePoint(atStation.Position.Point, plan.From.Master, MerchantReach)) return HuntMove.Interrupted;
        trip.TaxiPlan = null;
        await taxi!.TryBoardTaxiAsync(atStation, plan.From, plan.To, DefenseMovementGuard(), () =>
        {
            trip.TaxiTransit = new(plan.To, atStation.Position.Point, _clock.GetUtcNow());
            logger.Info("hunt.maintenance.taxi_submitted", new Dictionary<string, object?> { ["to"] = plan.To.EntryId });
        }, token).ConfigureAwait(false);
        if (trip.TaxiTransit is null) logger.Info("hunt.maintenance.taxi_ground_fallback");
        return HuntMove.Interrupted;
    }

    private bool WaitForMaintenanceTaxi(HuntWorld frame)
    {
        if (_maintenanceTrip is not { TaxiTransit: { } transit } trip) return frame.OnTaxi == true;
        if (frame.OnTaxi is null) return true;
        if (frame.OnTaxi == true)
        {
            if (!transit.SawFlight) logger.Info("hunt.maintenance.taxi_departed");
            transit.SawFlight = true;
            transit.GroundAt = null;
            return true;
        }

        var now = _clock.GetUtcNow();
        if (!transit.SawFlight && now - transit.SubmittedAt < TaxiConfirmation) return true;
        if (transit.GroundAt is null || PathRecordingBuffer.Distance(transit.Ground, frame.Position.Point) > 0.5)
        {
            transit.GroundAt = now;
            transit.Ground = frame.Position.Point;
            transit.GroundCapture = frame.Position.CapturedAt;
            return true;
        }
        if (frame.Position.CapturedAt <= transit.GroundCapture || now - transit.GroundAt < TaxiSettle) return true;

        trip.TaxiTransit = null;
        var changedPosition = PathRecordingBuffer.Distance(transit.Origin, frame.Position.Point) > 15;
        if (transit.SawFlight || changedPosition) trip.UsedTaxi = true;
        var atLanding = frame.Position.MapId == transit.Station.MapId &&
            PathRecordingBuffer.Distance(frame.Position.Point, transit.Station.Landing) <= 12;
        logger.Info(atLanding && transit.SawFlight ? "hunt.maintenance.taxi_arrived" : "hunt.maintenance.taxi_unconfirmed",
            new Dictionary<string, object?> { ["to"] = transit.Station.EntryId });
        return true;
    }

    private sealed class TaxiTransit(TaxiStation station, HuntRoutePoint origin, DateTimeOffset submittedAt)
    {
        internal TaxiStation Station { get; } = station;
        internal HuntRoutePoint Origin { get; } = origin;
        internal DateTimeOffset SubmittedAt { get; } = submittedAt;
        internal bool SawFlight;
        internal DateTimeOffset? GroundAt;
        internal DateTimeOffset GroundCapture;
        internal HuntRoutePoint Ground;
    }
}

internal sealed record MaintenanceTaxiRoute(TaxiStation From, TaxiStation To, double Seconds, double GroundSeconds)
{
    private const double RunSpeed = 7;
    private const double MinimumSaving = 20;
    private const double BoardingSeconds = 12;
    private const double StationReach = 2.75;

    internal static MaintenanceTaxiRoute? Choose(IHuntNavigation navigation, RoutePosition start, HuntRoutePoint destination,
        decimal reach, int threshold, CoordinateRoute? ground, HuntMonsterObstacles obstacles, CancellationToken token)
    {
        var groundDistance = Math.Max(ground?.Length ?? 0, Distance(start.Point, destination));
        if (groundDistance <= threshold) return null;
        var groundSeconds = groundDistance / RunSpeed;
        var stations = TaxiStation.Catalog.Where(station => station.MapId == start.MapId).ToArray();
        var sources = stations.OrderBy(station => Distance(start.Point, station.Master)).Take(2).ToArray();
        var targets = stations.OrderBy(station => Distance(station.Landing, destination)).Take(2).ToArray();
        var options = (from source in sources from target in targets where source != target
                       select (source, target, flight: FlightSeconds(source, target))).OrderBy(option => option.flight +
            (Distance(start.Point, option.source.Master) + Distance(option.target.Landing, destination)) / RunSpeed);
        var departures = new Dictionary<TaxiStation, double?>();
        var arrivals = new Dictionary<TaxiStation, double?>();
        MaintenanceTaxiRoute? best = null;
        foreach (var (source, target, flight) in options)
        {
            token.ThrowIfCancellationRequested();
            var optimistic = flight + BoardingSeconds + (Distance(start.Point, source.Master) + Distance(target.Landing, destination)) / RunSpeed;
            if (optimistic > groundSeconds - MinimumSaving || optimistic >= best?.Seconds) continue;
            if (!departures.TryGetValue(source, out var walkOut))
                departures[source] = walkOut = Leg(start, source.Master, StationReach, obstacles);
            if (walkOut is null) continue;
            if (!arrivals.TryGetValue(target, out var walkIn))
                arrivals[target] = walkIn = Leg(start with { Point = target.Landing }, destination, (double)reach, null);
            if (walkIn is null) continue;
            var seconds = BoardingSeconds + flight + (walkOut.Value + walkIn.Value) / RunSpeed;
            if (seconds <= groundSeconds - MinimumSaving && (best is null || seconds < best.Seconds))
                best = new(source, target, seconds, groundSeconds);
        }
        return best;

        double? Leg(RoutePosition from, HuntRoutePoint to, double reachDistance, HuntMonsterObstacles? avoid)
        {
            if (WithinReach(from.Point, to, reachDistance)) return 0;
            var found = navigation.PlanMaintenanceLeg(from, to, reachDistance, token, avoid);
            return found is { Waypoints.Count: > 0 } && found.MapId == from.MapId &&
                WithinReach(found.Waypoints[^1], to, reachDistance) && avoid?.Blocks(found) != true
                ? found.Length : null;
        }
    }

    private static bool WithinReach(HuntRoutePoint point, HuntRoutePoint target, double reach) =>
        Math.Abs(point.Z - target.Z) <= 2.5m && PathRecordingBuffer.Distance(point, target) <= reach;

    private static double Distance(HuntRoutePoint a, HuntRoutePoint b)
    {
        var x = (double)(a.X - b.X);
        var y = (double)(a.Y - b.Y);
        return Math.Sqrt(x * x + y * y);
    }

    private static double FlightSeconds(TaxiStation source, TaxiStation target) => (source.EntryId, target.EntryId) switch
    {
        (3615, 16227) => 53,
        (16227, 3615) => 70,
        (3615, 12616) => 165,
        (12616, 3310) => 97,
        (3310, 2995) => 227,
        (2995, 10378) => 88,
        (10378, 2995) => 116,
        _ => Distance(source.Master, target.Landing) / 20 + 25
    };
}
