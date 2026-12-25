using System.Diagnostics;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private TaxiTravel? _pointTaxi;

    private Task<HuntMove?> TryTravelByTaxiAsync(string purpose, HuntWorld frame, HuntRoutePoint destination,
        decimal reach, CoordinateRoute? ground, HuntMonsterObstacles obstacles,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token, Action? onFlight = null,
        Func<HuntWorld, CancellationToken, Task<bool>>? keepApproaching = null, bool ignoreDanger = false)
    {
        if (taxi is null || navigation is null)
            return Task.FromResult<HuntMove?>(TaxiStation.RequiresOrgrimmarFlight(frame.Position, destination)
                ? HuntMove.Interrupted : null);
        _pointTaxi ??= NewTaxiTravel();
        return _pointTaxi.TryTravelAsync(purpose, frame, destination, RouteArrival.Ground((double)reach), ground, obstacles, keepMoving,
            (current, station, cancellation) => MoveToPlannedPointAsync(current, station, RouteArrival.StationReach,
                keepApproaching ?? keepMoving, cancellation, useStairNavigation: true, preciseEnd: false,
                ignoreDanger: ignoreDanger, recoverStationApproach: true), token, onFlight,
            purpose == "city_out" ? _maintenanceTrip?.ReturnStation ?? 0 : 0);
    }

    private TaxiTravel NewTaxiTravel() => new(game, taxi!, navigation!, logger, _clock,
        settings.Maintenance.TaxiDistanceThreshold, SaveWorkflow,
        () => progressMonitor?.WaitingForTaxiRoute(),
        station => { if (_maintenanceTrip is { } trip) trip.ReturnStation = station; });

    private void FinishTaxiLeg(string purpose) => _pointTaxi?.Finish(purpose);
}

internal sealed class TaxiTravel(IHuntSession game, IHuntTaxiSession taxi, IHuntNavigation navigation, IAppLogger logger,
    TimeProvider clock, int threshold, Action? checkpoint = null,
    Action? waiting = null, Action<uint>? rememberOrigin = null)
{
    private static readonly TimeSpan TaxiConfirmation = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TaxiLandingConfirmation = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan TaxiLandingGrace = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TaxiSettle = TimeSpan.FromMilliseconds(700);
    private (string Purpose, HuntRoutePoint Destination)? _leg;
    private PointTaxiRoute? _plan;
    private DateTimeOffset _retryFlightAt;
    private int _failures;
    private int _failedPlans;
    private const int PlanningFailureLimit = 3;
    internal bool PlanningExhausted => _failedPlans >= PlanningFailureLimit;
    internal bool WaitingForMaintenancePlan(HuntRoutePoint destination) =>
        _leg == ("maintenance", destination) && clock.GetUtcNow() < _retryFlightAt;
    private (uint From, uint To)? _lastMiss;
    private readonly Dictionary<(uint From, uint To), DateTimeOffset> _excluded = new();
    internal bool WaitingForRoute => _retryFlightAt != default && _transit is null;
    private void ClearRetries()
    {
        _failures = 0;
        _failedPlans = 0;
        _lastMiss = null;
        _excluded.Clear();
        _retryFlightAt = default;
    }
    private TaxiTransit? _transit;
    private bool _recoveryRequested;
    internal sealed record Flight(string Purpose, uint Station, RoutePosition Origin, DateTimeOffset SubmittedAt,
        TimeSpan Budget, DateTimeOffset? DepartedAt, TaxiStation? Destination = null, uint OriginEntry = 0);
    internal Flight? Snapshot => _transit is { } t ?
        new(t.Purpose, t.Station.EntryId, t.Origin, t.SubmittedAt, t.LandingBudget, t.DepartedAt, t.Station, t.OriginEntry) : null;

    internal void Restore(Flight flight, Action onFlight)
    {
        var station = flight.Destination ?? TaxiStation.Catalog.Single(s => s.EntryId == flight.Station);
        _transit = new(flight.Purpose, station, flight.Origin, flight.SubmittedAt, flight.Budget, onFlight, flight.OriginEntry)
            { DepartedAt = flight.DepartedAt };
    }

    internal bool AttemptedInput { get; private set; }
    internal bool AwaitingFlight => _transit is not null;
    internal TimeSpan ObservationBudget => TaxiConfirmation + (_transit?.LandingBudget ?? TimeSpan.Zero) + TaxiSettle;

    internal void Finish(string purpose)
    {
        if (_leg?.Purpose != purpose || _transit is not null) return;
        _leg = null;
        _plan = null;
        ClearRetries();
    }

    internal void AbandonUnsubmittedPlan()
    {
        if (_plan is null) return;
        _leg = null;
        _plan = null;
    }

    internal async Task<HuntMove?> TryTravelAsync(string purpose, HuntWorld frame, HuntRoutePoint destination,
        RouteArrival arrival, CoordinateRoute? ground, HuntMonsterObstacles obstacles,
        Func<HuntWorld, CancellationToken, Task<bool>> keepSafe,
        Func<HuntWorld, HuntRoutePoint, CancellationToken, Task<HuntMove>> approachStation,
        CancellationToken token, Action? onFlight = null, uint preferred = 0, Lazy<CoordinateRoute?>? deferredGround = null)
    {
        if (_transit is not null || frame.OnTaxi == true) return HuntMove.Interrupted;
        var required = TaxiStation.RequiresOrgrimmarFlight(frame.Position, destination) ||
            frame.Position.MapId is 0 or 1 && purpose is "city_in" or "city_out";
        if (frame.Life != HuntLife.Alive || frame.OnTaxi != false) return required ? HuntMove.Interrupted : null;
        if (frame.Position.MapId == 1 && TaxiStation.InOrgrimmar(destination) && !required)
        {
            Finish(purpose);
            return null;
        }
        // Only an unsubmitted attempt schedules another boarding. A completed transit also
        // clears _plan, but must not buy a second ticket when the landing walk is unavailable.
        if (_leg != (purpose, destination)) ClearRetries();
        var retryWithoutWalk = _leg == (purpose, destination) && _retryFlightAt != default && ground is null;
        if ((required || retryWithoutWalk) && _leg == (purpose, destination) && _plan is null)
        {
            if (clock.GetUtcNow() < _retryFlightAt)
            {
                waiting?.Invoke();
                return HuntMove.Interrupted;
            }
            _leg = null;
        }
        if (_leg != (purpose, destination))
        {
            _leg = (purpose, destination);
            _plan = null;
            _retryFlightAt = default;
            var planning = Stopwatch.StartNew();
            var planId = Stopwatch.GetTimestamp();
            const int budgetMs = 25_000;
            void Trace(string action, Dictionary<string, object?> fields)
            {
                fields["planId"] = planId;
                fields["purpose"] = purpose;
                fields["elapsedMs"] = planning.ElapsedMilliseconds;
                fields["budgetMs"] = budgetMs;
                logger.Info(Event(purpose, action), fields);
            }
            string reason;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(budgetMs);
            try
            {
                _plan = PointTaxiRoute.Choose(navigation, frame.Position, destination, arrival, threshold, ground, obstacles,
                    budget.Token, out reason, frame.Session.Player, Trace, purpose, preferred,
                    (from, to) => _excluded.GetValueOrDefault((from, to)) > clock.GetUtcNow(), token);
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
            {
                reason = "planning_timeout";
                logger.Warn(Event(purpose, "plan_timeout"), new Dictionary<string, object?>
                {
                    ["planId"] = planId, ["budgetMs"] = budgetMs,
                    ["purpose"] = purpose, ["mapId"] = frame.Position.MapId, ["elapsedMs"] = planning.ElapsedMilliseconds
                });
            }
            // The full walk has its own deadline. Resolve it only if the fastest
            // verified flight cannot already beat the straight-line lower bound.
            if (deferredGround is not null)
            {
                if (_plan is { } candidate)
                {
                    _plan = candidate.CompareWalk(frame.Position.Point, destination, deferredGround);
                    if (_plan is null) reason = "insufficient_time_saving";
                }
                if (_plan is null || deferredGround.IsValueCreated) ground = deferredGround.Value;
                token.ThrowIfCancellationRequested();
            }
            if (_plan is { } chosen)
            {
                _failedPlans = 0;
                logger.Info(Event(purpose, "planned"), new Dictionary<string, object?>
                {
                    ["planId"] = planId, ["purpose"] = purpose, ["from"] = chosen.From.EntryId, ["to"] = chosen.To.EntryId,
                    ["taxiSeconds"] = chosen.Seconds, ["groundSeconds"] = chosen.GroundSeconds, ["elapsedMs"] = planning.ElapsedMilliseconds
                });
            }
            else
            {
                var distance = PointTaxiRoute.GroundDistance(frame.Position.Point, destination, ground);
                var retryPlan = required || retryWithoutWalk || ground is null &&
                    reason is "departure_walk_unavailable" or "landing_walk_unavailable" or "planning_timeout";
                // Repeated successful departure walks do not prove the landing is reachable.
                // Keep mandatory flights and boarding retries on their own recovery paths.
                if (retryPlan && !required && purpose == "maintenance" && ++_failedPlans >= PlanningFailureLimit)
                {
                    logger.Warn(Event(purpose, "plan_exhausted"), new Dictionary<string, object?>
                    {
                        ["planId"] = planId, ["reason"] = reason, ["attempt"] = _failedPlans,
                        ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z
                    });
                    return HuntMove.Blocked;
                }
                logger.Info(Event(purpose, retryPlan ? "retry" : "walk_selected"), new Dictionary<string, object?>
                {
                    ["planId"] = planId, ["purpose"] = purpose, ["distance"] = distance, ["threshold"] = threshold,
                    ["reason"] = reason, ["mapId"] = frame.Position.MapId, ["groundRouteAvailable"] = ground is not null,
                    ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z,
                    ["elapsedMs"] = planning.ElapsedMilliseconds
                });
                if (retryPlan) return ScheduleFlightRetry();
            }
        }
        if (_plan is not { } plan) return null;
        var mustRetry = required || ground is null && deferredGround is not { IsValueCreated: false };
        if (!AtStation(frame))
        {
            AttemptedInput = true;
            var approach = await approachStation(frame, plan.From.Master, token).ConfigureAwait(false);
            if (approach != HuntMove.Arrived)
            {
                if (approach == HuntMove.Blocked)
                {
                    _plan = null;
                    logger.Info(Event(purpose, mustRetry ? "retry" : "ground_fallback"), new Dictionary<string, object?>
                    {
                        ["purpose"] = purpose, ["reason"] = "airport_unreachable", ["from"] = plan.From.EntryId, ["to"] = plan.To.EntryId
                    });
                    // Walking obstruction is handled by route recovery, not evidence against the flight.
                    if (mustRetry) return ScheduleFlightRetry();
                }
                return approach == HuntMove.Blocked ? HuntMove.Interrupted : approach;
            }
        }

        var atStation = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (atStation.Session != frame.Session || atStation.Life != HuntLife.Alive || atStation.OnTaxi != false ||
            !AtStation(atStation) || !await keepSafe(atStation, token).ConfigureAwait(false)) return HuntMove.Interrupted;
        _plan = null;
        AttemptedInput = true;
        await taxi.TryBoardTaxiAsync(atStation, plan.From, plan.To, keepSafe, () =>
        {
            var estimatedLandingBudget = TimeSpan.FromSeconds(PointTaxiRoute.EstimateFlightSeconds(plan.From, plan.To, navigation.Taxis)) + TaxiLandingGrace;
            var landingBudget = estimatedLandingBudget > TaxiLandingConfirmation ? estimatedLandingBudget : TaxiLandingConfirmation;
            _transit = new(purpose, plan.To, atStation.Position, clock.GetUtcNow(), landingBudget, onFlight, plan.From.EntryId);
            checkpoint?.Invoke();
            logger.Info(Event(purpose, "submitted"), new Dictionary<string, object?> { ["purpose"] = purpose, ["to"] = plan.To.EntryId });
        }, token, navigation.Taxis).ConfigureAwait(false);
        if (_transit is null)
        {
            logger.Info(Event(purpose, mustRetry ? "retry" : "ground_fallback"), new Dictionary<string, object?>
            {
                ["purpose"] = purpose, ["reason"] = "boarding_not_submitted", ["from"] = plan.From.EntryId, ["to"] = plan.To.EntryId
            });
            if (mustRetry)
            {
                var pair = (plan.From.EntryId, plan.To.EntryId);
                if (_lastMiss == pair)
                {
                    _excluded[pair] = clock.GetUtcNow().AddSeconds(45);
                    _lastMiss = null;
                }
                else _lastMiss = pair;
                return ScheduleFlightRetry();
            }
        }
        else ClearRetries();
        return HuntMove.Interrupted;

        HuntMove ScheduleFlightRetry()
        {
            var delay = ++_failures <= 2 ? 2 : Math.Min(20, 2 * _failures);
            _retryFlightAt = clock.GetUtcNow().AddSeconds(delay);
            waiting?.Invoke();
            logger.Info(Event(purpose, "backoff"), new Dictionary<string, object?>
                { ["purpose"] = purpose, ["attempt"] = _failures, ["seconds"] = delay });
            return HuntMove.Interrupted;
        }

        bool AtStation(HuntWorld current) => RouteArrival.FlightMaster.Contains(current.Position.Point, plan.From.Master);
    }

    internal bool WaitForFlight(HuntWorld frame)
    {
        if (_transit is not { } transit) return frame.OnTaxi == true;
        var now = clock.GetUtcNow();
        var deadline = transit.DepartedAt is { } departed ? departed + transit.LandingBudget : transit.SubmittedAt + TaxiConfirmation;
        var fresh = frame.Position.CapturedAt > transit.LastCapture;
        var atLanding = frame.OnTaxi == false && (fresh || now - transit.GroundAt < TaxiSettle) &&
            frame.Position.MapId == transit.Station.MapId &&
            PathRecordingBuffer.Distance(frame.Position.Point, transit.Station.Landing) <= 12;
        if (!transit.TimedOut && now >= deadline && !(atLanding && transit.DepartedAt.HasValue))
        {
            transit.TimedOut = true;
            _recoveryRequested = true;
            logger.Warn(Event(transit.Purpose, "confirmation_timeout"), new Dictionary<string, object?>
            {
                ["stage"] = transit.DepartedAt is null ? "departure" : "landing",
                ["to"] = transit.Station.EntryId, ["onTaxi"] = frame.OnTaxi
            });
        }

        if (!fresh) return true;
        transit.LastCapture = frame.Position.CapturedAt;
        if (frame.OnTaxi is null)
        {
            transit.GroundAt = null;
            return true;
        }
        if (frame.OnTaxi == true)
        {
            transit.ObservedInFlight = true;
            if (transit.DepartedAt is null)
            {
                transit.DepartedAt = now;
                transit.TimedOut = false;
                logger.Info(Event(transit.Purpose, "departed"));
            }
            transit.GroundAt = null;
            return true;
        }

        if (transit.DepartedAt is null && now < deadline) return true;
        if (transit.GroundAt is null || PathRecordingBuffer.Distance(transit.Ground, frame.Position.Point) > 0.5)
        {
            transit.GroundAt = now;
            transit.Ground = frame.Position.Point;
            return true;
        }
        if (now - transit.GroundAt < TaxiSettle) return true;

        _transit = null;
        var sawFlight = transit.DepartedAt is not null;
        var changedPosition = PathRecordingBuffer.Distance(transit.Origin.Point, frame.Position.Point) > 15;
        if (sawFlight || changedPosition) transit.OnFlight?.Invoke();
        if (atLanding && transit.DepartedAt is { } tookOff)
        {
            if (transit.Purpose is "city_in" or "maintenance" && transit.OriginEntry != 0) rememberOrigin?.Invoke(transit.OriginEntry);
            // If work resumed on the ground, the checkpoint cannot tell when the player landed.
            var elapsed = transit.ObservedInFlight ? now - tookOff : TimeSpan.Zero;
            navigation.Taxis?.Landed(transit.Station, frame.Position.Point, transit.OriginEntry, elapsed);
            navigation.Taxis?.Confirm(transit.Station, frame.Session.Player, transit.Station.SearchSlot, default, transit.OriginEntry);
            checkpoint?.Invoke();
        }
        logger.Info(Event(transit.Purpose, atLanding && sawFlight ? "arrived" : "unconfirmed"),
            new Dictionary<string, object?> { ["purpose"] = transit.Purpose, ["to"] = transit.Station.EntryId });
        return true;
    }

    internal bool TakeRecoveryRequest()
    {
        var requested = _recoveryRequested;
        _recoveryRequested = false;
        return requested;
    }

    private static string Event(string purpose, string action) =>
        $"{(purpose == "maintenance" ? "hunt.maintenance" : "hunt.travel")}.taxi_{action}";

    private sealed class TaxiTransit(string purpose, TaxiStation station, RoutePosition origin, DateTimeOffset submittedAt,
        TimeSpan landingBudget, Action? onFlight, uint originEntry)
    {
        internal uint OriginEntry { get; } = originEntry;
        internal string Purpose { get; } = purpose;
        internal TaxiStation Station { get; } = station;
        internal RoutePosition Origin { get; } = origin;
        internal DateTimeOffset SubmittedAt { get; } = submittedAt;
        internal TimeSpan LandingBudget { get; } = landingBudget;
        internal Action? OnFlight { get; } = onFlight;
        internal DateTimeOffset? DepartedAt;
        internal bool ObservedInFlight;
        internal bool TimedOut;
        internal DateTimeOffset? GroundAt;
        internal DateTimeOffset LastCapture = origin.CapturedAt;
        internal HuntRoutePoint Ground;
    }
}

internal sealed record PointTaxiRoute(TaxiStation From, TaxiStation To, double Seconds, double? GroundSeconds)
{
    private const double RunSpeed = 7;
    private const double MinimumSaving = 20;
    private const double BoardingSeconds = 12;
    internal static PointTaxiRoute? Choose(IHuntNavigation navigation, RoutePosition start, HuntRoutePoint destination,
        RouteArrival arrival, int threshold, CoordinateRoute? ground, HuntMonsterObstacles obstacles, CancellationToken token,
        out string reason, Guid player = default, Action<string, Dictionary<string, object?>>? trace = null, string? purpose = null,
        uint preferred = 0, Func<uint, uint, bool>? excluded = null, CancellationToken? caller = null,
        int pairBudgetMs = 8000)
    {
        var required = TaxiStation.RequiresOrgrimmarFlight(start, destination);
        var groundDistance = GroundDistance(start.Point, destination, ground);
        reason = "within_threshold";
        var city = start.MapId is 0 or 1 && purpose is "city_in" or "city_out";
        if (!required && !city && groundDistance <= threshold) return null;
        double? groundSeconds = required || ground is null ? null : groundDistance / RunSpeed;
        var maximumSeconds = city ? double.PositiveInfinity : groundSeconds - MinimumSaving ?? double.PositiveInfinity;
        var loadStart = Stopwatch.GetTimestamp();
        var stations = (navigation.Taxis?.Load(start.MapId, player) ?? TaxiStation.Catalog).Where(station => station.MapId == start.MapId).ToArray();
        var ironforge = city && start.MapId == 0 && IronforgeMaintenance.GunRoute.InCity(
            purpose == "city_in" ? destination : start.Point);
        var loadMs = Stopwatch.GetElapsedTime(loadStart).TotalMilliseconds;
        var sources = stations.OrderBy(station => Distance(start.Point, station.Master)).Take(2).ToArray();
        bool Here(TaxiStation s) => RouteArrival.FlightMaster.Contains(start.Point, s.Master);
        // A slot only orders the live lookup. A destination needs a full name to verify the fare.
        var destinations = stations.Where(s => s.HasStationName && !Here(s)).ToArray();
        var targets = required ? destinations.Where(station => station.EntryId == TaxiStation.OrgrimmarEntry).ToArray()
            : destinations.OrderBy(station => Distance(station.Landing, destination)).Take(3).ToArray();
        if (city)
        {
            var hub = start.MapId == 1 ? TaxiStation.OrgrimmarEntry : ironforge ? IronforgeMaintenance.FlightEntry : 352u;
            sources = purpose == "city_in" ? stations.Where(s => s.EntryId != hub)
                .OrderBy(s => Distance(start.Point, s.Master)).Take(1).ToArray() : stations.Where(s => s.EntryId == hub).ToArray();
            targets = purpose == "city_in" ? destinations.Where(s => s.EntryId == hub).ToArray() :
                destinations.Where(s => s.EntryId != hub).OrderByDescending(s => s.EntryId == preferred)
                    .ThenBy(s => Distance(s.Landing, destination)).Take(3).ToArray();
        }
        var options = (from source in sources from target in targets where source.EntryId != target.EntryId && excluded?.Invoke(source.EntryId, target.EntryId) != true
                        select (source, target, flight: EstimateFlightSeconds(source, target, navigation.Taxis)))
            .OrderByDescending(option => Here(option.source))
            .ThenByDescending(option => option.target.EntryId == preferred)
            .ThenByDescending(option => option.target.Verified)
            .ThenBy(option => option.flight +
            (Distance(start.Point, option.source.Master) + Distance(option.target.Landing, destination)) / RunSpeed).ToArray();
        trace?.Invoke("candidates", new()
        {
            ["mapId"] = start.MapId, ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
            ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z,
            ["required"] = required, ["threshold"] = threshold, ["distance"] = groundDistance,
            ["groundSeconds"] = groundSeconds, ["minimumSaving"] = MinimumSaving, ["directoryMs"] = loadMs,
            ["stationIds"] = string.Join(",", stations.Select(s => s.EntryId)),
            ["preferredReturn"] = preferred,
            ["lookupOnly"] = string.Join(",", destinations.Where(s => s.Slot == 0).Select(s => s.EntryId)),
            ["unlockedSlots"] = string.Join(",", destinations.Where(s => s.Slot > 0).Select(s => $"{s.EntryId}={s.Slot}")),
            ["sources"] = string.Join(" | ", sources.Select(s => Describe(s, s.Master, start.Point))),
            ["targets"] = string.Join(" | ", targets.Select(s => Describe(s, s.Landing, destination))),
            ["pairOrder"] = string.Join(",", options.Select(o => $"{o.source.EntryId}>{o.target.EntryId}"))
        });
        static string Describe(TaxiStation station, HuntRoutePoint point, HuntRoutePoint origin) =>
            FormattableString.Invariant($"{station.EntryId} {station.ChineseName} ({point.X},{point.Y},{point.Z}) {Distance(origin, point):F1}yd");
        var departures = new Dictionary<TaxiStation, double?>();
        var arrivals = new Dictionary<TaxiStation, double?>();
        PointTaxiRoute? best = null;
        var timedOut = false;
        var hasStationPair = false;
        foreach (var (source, target, flight) in options)
        {
            hasStationPair = true;
            var optimistic = flight + BoardingSeconds + (Distance(start.Point, source.Master) + Distance(target.Landing, destination)) / RunSpeed;
            var cachedOut = departures.TryGetValue(source, out var walkOut);
            var cachedIn = arrivals.TryGetValue(target, out var walkIn);
            void Report(string result, double? total = null) => trace?.Invoke("pair", new()
            {
                ["from"] = source.EntryId, ["to"] = target.EntryId, ["result"] = result,
                ["flightSeconds"] = flight, ["optimisticSeconds"] = optimistic, ["bestSeconds"] = best?.Seconds,
                ["departureCached"] = cachedOut, ["landingCached"] = cachedIn,
                ["departureYards"] = walkOut, ["landingYards"] = walkIn, ["totalSeconds"] = total
            });
            if (token.IsCancellationRequested && caller is { IsCancellationRequested: false } && best is not null) break;
            if (token.IsCancellationRequested) Report("cancelled_before_pair");
            token.ThrowIfCancellationRequested();
            if (optimistic > maximumSeconds || optimistic >= best?.Seconds)
            {
                Report(optimistic > maximumSeconds ? "insufficient_time_saving" : "cannot_beat_best");
                continue;
            }
            // Both walking legs share this pair's budget. A slow second leg cannot consume
            // the time reserved for the next pair, or invalidate an earlier usable plan.
            using var pair = CancellationTokenSource.CreateLinkedTokenSource(token);
            pair.CancelAfter(pairBudgetMs);
            if (!cachedOut)
                departures[source] = walkOut = Leg("departure", source.EntryId, start, source.Master, RouteArrival.FlightMaster, obstacles, pair.Token);
            if (walkOut is null) { Report("departure_walk_unavailable"); continue; }
            if (!cachedIn)
                arrivals[target] = walkIn = Leg("landing", target.EntryId, start with { Point = target.Landing }, destination, arrival, null, pair.Token);
            if (walkIn is null)
            {
                // A timeout after a long approach says nothing about another pair's landing walk.
                if (pair.IsCancellationRequested) arrivals.Remove(target);
                Report("landing_walk_unavailable");
                continue;
            }
            var seconds = BoardingSeconds + flight + (walkOut.Value + walkIn.Value) / RunSpeed;
            Report(seconds > maximumSeconds ? "insufficient_time_saving" : seconds >= best?.Seconds ? "slower" : "new_best", seconds);
            if (seconds <= maximumSeconds && (best is null || seconds < best.Seconds))
                best = new(source, target, seconds, groundSeconds);
        }
        reason = best is not null ? "flight_selected" :
            timedOut ? "planning_timeout" : !hasStationPair ? "no_station_pair" :
            departures.Count == 0 || arrivals.Values.Any(walk => walk.HasValue) ? "insufficient_time_saving" :
            arrivals.Count == 0 ? "departure_walk_unavailable" : "landing_walk_unavailable";
        return best;

        double? Leg(string stage, uint station, RoutePosition from, HuntRoutePoint to, RouteArrival limit, HuntMonsterObstacles? avoid, CancellationToken slice)
        {
            var started = Stopwatch.GetTimestamp();
            var result = "interrupted";
            CoordinateRoute? found = null;
            try
            {
                if (limit.Contains(from.Point, to)) { result = "already_there"; return 0; }
                try
                {
                    found = navigation.PlanArrival(from, to, limit, slice, avoid, taxiLeg: true);
                    slice.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (slice.IsCancellationRequested &&
                    (!token.IsCancellationRequested || caller is { IsCancellationRequested: false } && best is not null))
                {
                    timedOut = true;
                    result = "leg_timeout";
                    return null;
                }
                result = found is null ? "no_route" : found.Waypoints.Count == 0 ? "empty_route" :
                    found.MapId != from.MapId ? "wrong_map" : !limit.Contains(found.Waypoints[^1], to) ? "short_endpoint" :
                    avoid?.Blocks(found) == true ? "blocked" : "ok";
                return result == "ok" ? found!.Length : null;
            }
            finally
            {
                trace?.Invoke("leg", new()
                {
                    ["stage"] = stage, ["station"] = station, ["result"] = result,
                    ["cancelled"] = token.IsCancellationRequested, ["legMs"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    ["length"] = found?.Length, ["waypoints"] = found?.Waypoints.Count, ["reach"] = limit.Radius
                });
            }
        }
    }

    internal static double GroundDistance(HuntRoutePoint start, HuntRoutePoint destination, CoordinateRoute? ground) =>
        Math.Max(ground?.Length ?? 0, Distance(start, destination));

    internal PointTaxiRoute? CompareWalk(HuntRoutePoint start, HuntRoutePoint destination, Lazy<CoordinateRoute?> walk)
    {
        if (Seconds <= GroundDistance(start, destination, null) / RunSpeed - MinimumSaving) return this;
        if (walk.Value is not { } route) return this;
        var seconds = GroundDistance(start, destination, route) / RunSpeed;
        return Seconds <= seconds - MinimumSaving ? this with { GroundSeconds = seconds } : null;
    }

    private static double Distance(HuntRoutePoint a, HuntRoutePoint b)
    {
        var x = (double)(a.X - b.X);
        var y = (double)(a.Y - b.Y);
        return Math.Sqrt(x * x + y * y);
    }

    internal static double EstimateFlightSeconds(TaxiStation source, TaxiStation target, ITaxiDirectory? directory = null) =>
        directory?.FlightSeconds(source.EntryId, target.EntryId) ?? TaxiStationSeeds.FlightSeconds(source.EntryId, target.EntryId)
            ?? Distance(source.Master, target.Landing) / 20 + 25;
}
