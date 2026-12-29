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
        decimal reach, Lazy<CoordinateRoute?> ground, HuntMonsterObstacles obstacles,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token, Action? onFlight = null,
        Func<HuntWorld, CancellationToken, Task<bool>>? keepApproaching = null, bool ignoreDanger = false)
    {
        if (taxi is null || navigation is null)
            return Task.FromResult<HuntMove?>(TaxiStation.RequiresOrgrimmarFlight(frame.Position, destination)
                ? HuntMove.Interrupted : null);
        _pointTaxi ??= NewTaxiTravel();
        var returningTrip = purpose is "maintenance" or "city_out" && _maintenanceTrip?.Phase == MaintenancePhase.Return
            ? _maintenanceTrip : null;
        return _pointTaxi.TryTravelAsync(purpose, frame, destination, RouteArrival.Ground((double)reach), null, obstacles, keepMoving,
            (current, station, cancellation) => MoveToPlannedPointAsync(current, station, RouteArrival.StationReach,
                keepApproaching ?? keepMoving, cancellation, useStairNavigation: true, preciseEnd: false,
                ignoreDanger: ignoreDanger, recoverStationApproach: true,
                returningTrip: returningTrip), token, onFlight, returningTrip?.ReturnStation ?? 0,
            deferredGround: ground, returning: returningTrip != null);
    }

    private TaxiTravel NewTaxiTravel() => new(game, taxi!, navigation!, logger, _clock,
        settings.Maintenance.TaxiDistanceThreshold, SaveWorkflow,
        () => progressMonitor?.WaitingForTaxiRoute(),
        station => { if (_maintenanceTrip is { ReturnStation: 0 } trip) trip.ReturnStation = station; },
        SetTaxiPlanningBudget);

    private void SetTaxiPlanningBudget(int? milliseconds)
    {
        _stepDeadline?.CancelAfter(milliseconds is int ms ? TimeSpan.FromMilliseconds(ms) : StepTimeout);
        progressMonitor?.SetTaxiPlanningBudget(milliseconds);
    }

    private CoordinateRoute? PlanTaxiWalk(Func<CoordinateRoute?> plan)
    {
        SetTaxiPlanningBudget(PointTaxiRoute.LegBudgetMs);
        try { return plan(); }
        finally { SetTaxiPlanningBudget(null); }
    }

    private void FinishTaxiLeg(string purpose) => _pointTaxi?.Finish(purpose);
}

internal sealed class TaxiTravel(IHuntSession game, IHuntTaxiSession taxi, IHuntNavigation navigation, IAppLogger logger,
    TimeProvider clock, int threshold, Action? checkpoint = null,
    Action? waiting = null, Action<uint>? rememberOrigin = null, Action<int?>? planningBudget = null)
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
    internal bool HasPendingFlight => _plan is not null;
    internal bool WaitingForRoute => _retryFlightAt != default && _transit is null;
    private void ClearRetries()
    {
        _failures = 0;
        _failedPlans = 0;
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
        if (_plan is null || _transit is not null) return;
        _leg = null;
        _plan = null;
    }

    internal async Task<HuntMove?> TryTravelAsync(string purpose, HuntWorld frame, HuntRoutePoint destination,
        RouteArrival arrival, CoordinateRoute? ground, HuntMonsterObstacles obstacles,
        Func<HuntWorld, CancellationToken, Task<bool>> keepSafe,
        Func<HuntWorld, HuntRoutePoint, CancellationToken, Task<HuntMove>> approachStation,
        CancellationToken token, Action? onFlight = null, uint preferred = 0, Lazy<CoordinateRoute?>? deferredGround = null,
        bool returning = false)
    {
        if (_transit is not null || frame.OnTaxi == true) return HuntMove.Interrupted;
        var required = TaxiStation.RequiresOrgrimmarFlight(frame.Position, destination) ||
            frame.Position.MapId is 0 or 1 && purpose is "city_in" or "city_out";
        var sameLeg = _leg == (purpose, destination);
        if (frame.Life != HuntLife.Alive || frame.OnTaxi != false)
            return required || sameLeg && HasPendingFlight ? HuntMove.Interrupted : null;
        if (frame.Position.MapId == 1 && TaxiStation.InOrgrimmar(destination) && !required && !(sameLeg && HasPendingFlight))
        {
            Finish(purpose);
            return null;
        }
        if (!sameLeg) ClearRetries();
        var retryWithoutWalk = sameLeg && WaitingForRoute && ground is null;
        if (sameLeg && WaitingForRoute && (required || retryWithoutWalk || HasPendingFlight))
        {
            if (clock.GetUtcNow() < _retryFlightAt)
            {
                waiting?.Invoke();
                return HuntMove.Interrupted;
            }
            _retryFlightAt = default;
            if (_plan is null) _leg = null;
        }
        if (_leg != (purpose, destination))
        {
            _leg = (purpose, destination);
            _plan = null;
            _retryFlightAt = default;
            var planning = Stopwatch.StartNew();
            var planId = Stopwatch.GetTimestamp();
            const int budgetMs = PointTaxiRoute.SelectionBudgetMs;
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
            planningBudget?.Invoke(budgetMs + 1000);
            budget.CancelAfter(budgetMs);
            try
            {
                _plan = PointTaxiRoute.Choose(navigation, frame.Position, destination, arrival, threshold, ground, obstacles,
                    budget.Token, out reason, frame.Session.Player, Trace, purpose, preferred, deferredGround: deferredGround);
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
            finally { planningBudget?.Invoke(null); }
            if (_plan is { } chosen)
            {
                _failedPlans = 0;
                logger.Info(Event(purpose, "planned"), new Dictionary<string, object?>
                {
                    ["planId"] = planId, ["purpose"] = purpose, ["from"] = chosen.From.EntryId, ["to"] = chosen.To.EntryId,
                    ["taxiSeconds"] = chosen.Seconds, ["elapsedMs"] = planning.ElapsedMilliseconds
                });
            }
            else
            {
                var retryPlan = required && reason != "same_station" || reason == "planning_timeout" ||
                    purpose == "maintenance" && reason == "departure_walk_unavailable";
                // Retrying a departure approach never consumes the direct walk to the auctioneer.
                if (deferredGround is not null && !required && !retryPlan)
                {
                    ground = deferredGround.Value;
                    token.ThrowIfCancellationRequested();
                }
                if (reason == "within_threshold") _leg = null; // Recheck reachability after a blocked walk.
                var distance = PointTaxiRoute.Distance(frame.Position.Point, destination);
                if (retryPlan && (returning || !required && purpose == "maintenance") && ++_failedPlans >= PlanningFailureLimit)
                {
                    logger.Warn(Event(purpose, "plan_exhausted"), new Dictionary<string, object?>
                    {
                        ["planId"] = planId, ["reason"] = reason, ["attempt"] = _failedPlans,
                        ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z
                    });
                    // Keep the same leg with no pending ticket so subsequent ticks continue walking.
                    return returning ? null : HuntMove.Blocked;
                }
                logger.Info(Event(purpose, retryPlan ? "retry" : "walk_selected"), new Dictionary<string, object?>
                {
                    ["planId"] = planId, ["purpose"] = purpose, ["distance"] = distance,
                    ["threshold"] = threshold, ["groundLength"] = ground?.Length,
                    ["reason"] = reason, ["mapId"] = frame.Position.MapId, ["groundRouteAvailable"] = ground is not null,
                    ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z,
                    ["elapsedMs"] = planning.ElapsedMilliseconds
                });
                if (retryPlan) return ScheduleFlightRetry();
            }
        }
        if (_plan is not { } plan) return null;
        // Retain the selected pair until submission, including across UI recovery.
        if (!AtStation(frame))
        {
            AttemptedInput = true;
            if (purpose == "city_out")
                logger.Info(Event(purpose, "approach"), new Dictionary<string, object?>
                {
                    ["purpose"] = purpose, ["from"] = plan.From.EntryId, ["to"] = plan.To.EntryId,
                    ["distance"] = PathRecordingBuffer.Distance(frame.Position.Point, plan.From.Master)
                });
            var approach = await approachStation(frame, plan.From.Master, token).ConfigureAwait(false);
            if (approach != HuntMove.Arrived)
            {
                if (approach == HuntMove.Blocked)
                {
                    logger.Info(Event(purpose, "retry"), new Dictionary<string, object?>
                    {
                        ["purpose"] = purpose, ["reason"] = "airport_unreachable", ["from"] = plan.From.EntryId, ["to"] = plan.To.EntryId
                    });
                    // Walking obstruction is handled by route recovery, not evidence against the flight.
                    return ScheduleFlightRetry();
                }
                return approach;
            }
        }

        var atStation = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (atStation.Session != frame.Session || atStation.Life != HuntLife.Alive || atStation.OnTaxi != false ||
            !AtStation(atStation) || !await keepSafe(atStation, token).ConfigureAwait(false)) return HuntMove.Interrupted;
        AttemptedInput = true;
        await taxi.TryBoardTaxiAsync(atStation, plan.From, plan.To, keepSafe, () =>
        {
            var estimatedLandingBudget = TimeSpan.FromSeconds(plan.Seconds) + TaxiLandingGrace;
            var landingBudget = estimatedLandingBudget > TaxiLandingConfirmation ? estimatedLandingBudget : TaxiLandingConfirmation;
            _transit = new(purpose, plan.To, atStation.Position, clock.GetUtcNow(), landingBudget, onFlight, plan.From.EntryId);
            checkpoint?.Invoke();
            logger.Info(Event(purpose, "submitted"), new Dictionary<string, object?> { ["purpose"] = purpose, ["to"] = plan.To.EntryId });
        }, token, navigation.Taxis).ConfigureAwait(false);
        if (_transit is null)
        {
            logger.Info(Event(purpose, "retry"), new Dictionary<string, object?>
            {
                ["purpose"] = purpose, ["reason"] = "boarding_not_submitted", ["from"] = plan.From.EntryId, ["to"] = plan.To.EntryId
            });
            return ScheduleFlightRetry();
        }
        ClearRetries();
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
        if (sawFlight || changedPosition || atLanding) _plan = null;
        if (!atLanding && (sawFlight || changedPosition)) _leg = null;
        if (atLanding) transit.OnFlight?.Invoke();
        if (atLanding && (transit.Purpose is "city_in" or "maintenance") && transit.OriginEntry != 0)
            rememberOrigin?.Invoke(transit.OriginEntry);
        if (atLanding && transit.DepartedAt is { } tookOff)
        {
            // If work resumed on the ground, the checkpoint cannot tell when the player landed.
            var elapsed = transit.ObservedInFlight ? now - tookOff : TimeSpan.Zero;
            navigation.Taxis?.Landed(transit.Station, frame.Position.Point, transit.OriginEntry, elapsed);
            navigation.Taxis?.Confirm(transit.Station, frame.Session.Player, transit.Station.SearchSlot, default, transit.OriginEntry);
        }
        checkpoint?.Invoke();
        logger.Info(Event(transit.Purpose, atLanding ? "arrived" : "unconfirmed"),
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

internal sealed record PointTaxiRoute(TaxiStation From, TaxiStation To, double Seconds)
{
    internal const int LegBudgetMs = 60_000;
    private const int MaxDepartureStations = 2;
    internal const int SelectionBudgetMs = MaxDepartureStations * LegBudgetMs + 5_000;

    internal static PointTaxiRoute? Choose(IHuntNavigation navigation, RoutePosition start, HuntRoutePoint destination,
        RouteArrival arrival, int threshold, CoordinateRoute? ground, HuntMonsterObstacles obstacles, CancellationToken token,
        out string reason, Guid player = default, Action<string, Dictionary<string, object?>>? trace = null, string? purpose = null,
        uint preferred = 0, Func<uint, uint, bool>? excluded = null,
        int pairBudgetMs = LegBudgetMs, Lazy<CoordinateRoute?>? deferredGround = null)
    {
        token.ThrowIfCancellationRequested();
        if (purpose is not ("city_in" or "city_out") && !TaxiStation.RequiresOrgrimmarFlight(start, destination) &&
            Distance(start.Point, destination) < threshold)
        {
            ground ??= deferredGround?.Value;
            token.ThrowIfCancellationRequested();
            if (ground is { Waypoints.Count: > 0 } && ground.MapId == start.MapId && !obstacles.Blocks(ground))
            {
                reason = "within_threshold";
                return null;
            }
        }
        var stations = (navigation.Taxis?.Load(start.MapId, player) ?? TaxiStation.Catalog)
            .Where(station => station.MapId == start.MapId).ToArray();
        var from = stations.MinBy(station => Distance(start.Point, station.Master));
        var to = stations.Where(station => station.HasStationName)
            .MinBy(station => Distance(destination, station.Landing));

        // The remembered departure is the return destination even when another landing is closer.
        if (preferred != 0)
            to = stations.FirstOrDefault(station => station.EntryId == preferred && station.HasStationName) ?? to;
        if (TaxiStation.RequiresOrgrimmarFlight(start, destination) || purpose == "city_in")
        {
            var hub = start.MapId == 1 ? TaxiStation.OrgrimmarEntry :
                IronforgeMaintenance.GunRoute.InCity(destination) ? IronforgeMaintenance.FlightEntry : 352u;
            to = stations.FirstOrDefault(station => station.EntryId == hub && station.HasStationName);
        }
        if (purpose == "city_out")
        {
            var hub = start.MapId == 1 ? TaxiStation.OrgrimmarEntry :
                IronforgeMaintenance.GunRoute.InCity(start.Point) ? IronforgeMaintenance.FlightEntry : 352u;
            from = stations.FirstOrDefault(station => station.EntryId == hub);
        }

        token.ThrowIfCancellationRequested();
        reason = from is null || to is null ? "no_station_pair" :
            from.EntryId == to.EntryId ? "same_station" :
            excluded?.Invoke(from.EntryId, to.EntryId) == true ? "excluded" : "flight_selected";
        trace?.Invoke("candidates", new()
        {
            ["mapId"] = start.MapId, ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
            ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z,
            ["preferredReturn"] = preferred, ["from"] = from?.EntryId, ["to"] = to?.EntryId, ["reason"] = reason,
            ["pairOrder"] = reason == "flight_selected" ? $"{from!.EntryId}>{to!.EntryId}" : ""
        });
        if (from is null || to is null || reason != "flight_selected") return null;
        // Validate only the departure approach. The landing walk starts at the observed landing position.
        var sources = purpose == "city_out" ? [from] : stations.Where(s => s.EntryId != to.EntryId)
            .OrderBy(s => Distance(start.Point, s.Master)).Take(MaxDepartureStations).ToArray();
        foreach (var source in sources)
        {
            if (excluded?.Invoke(source.EntryId, to.EntryId) == true) continue;
            if (RouteArrival.FlightMaster.Contains(start.Point, source.Master) || CanReach(source))
                return new(source, to, EstimateFlightSeconds(source, to, navigation.Taxis));
        }
        reason = "departure_walk_unavailable";
        return null;

        bool CanReach(TaxiStation station)
        {
            using var slice = CancellationTokenSource.CreateLinkedTokenSource(token);
            slice.CancelAfter(pairBudgetMs);
            var started = Stopwatch.GetTimestamp();
            var result = "interrupted";
            try
            {
                var path = navigation.PlanArrival(start, station.Master, RouteArrival.FlightMaster,
                    slice.Token, obstacles, taxiLeg: true);
                slice.Token.ThrowIfCancellationRequested();
                var reachable = path is { Waypoints.Count: > 0 } && path.MapId == start.MapId &&
                    RouteArrival.FlightMaster.Contains(path.Waypoints[^1], station.Master) && !obstacles.Blocks(path);
                result = reachable ? "ok" : "no_route";
                return reachable;
            }
            catch (OperationCanceledException) when (slice.IsCancellationRequested && !token.IsCancellationRequested)
            {
                result = "leg_timeout";
                return false;
            }
            finally
            {
                trace?.Invoke("leg", new()
                {
                    ["stage"] = "departure", ["station"] = station.EntryId, ["result"] = result, ["legBudgetMs"] = pairBudgetMs,
                    ["legMs"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds, ["cancelled"] = token.IsCancellationRequested
                });
            }
        }
    }

    internal static double Distance(HuntRoutePoint a, HuntRoutePoint b)
    {
        var x = (double)(a.X - b.X);
        var y = (double)(a.Y - b.Y);
        return Math.Sqrt(x * x + y * y);
    }

    internal static double EstimateFlightSeconds(TaxiStation source, TaxiStation target, ITaxiDirectory? directory = null) =>
        directory?.FlightSeconds(source.EntryId, target.EntryId) ?? TaxiStationSeeds.FlightSeconds(source.EntryId, target.EntryId)
            ?? Distance(source.Master, target.Landing) / 20 + 25;
}
