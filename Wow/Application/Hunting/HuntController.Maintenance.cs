using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private const decimal MerchantReach = 2.75m;
    private const decimal ResumeReach = 2.25m;
    private const double MaintenanceLegLength = 120;
    private static readonly TimeSpan SupplyCheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MerchantRetry = TimeSpan.FromSeconds(3);
    private MaintenanceTrip? _maintenanceTrip;
    private DateTimeOffset _nextSupplyCheck;

    private void ResetMaintenance()
    {
        _maintenanceTrip = null;
        _nextSupplyCheck = default;
    }

    private async Task<bool> TickMaintenanceAsync(HuntWorld frame, CancellationToken token)
    {
        if (maintenance is null || navigation is null) return false;
        var now = _clock.GetUtcNow();
        if (_maintenanceTrip is null)
        {
            if (now < _nextSupplyCheck) return false;
            var cleanup = CleanupMerchant(frame.Position.MapId);
            var arrow = settings.HunterEnabled
                ? SameMapVendor(settings.Maintenance.ArrowNpc, frame.Position.MapId) ?? cleanup : null;
            if (cleanup is null && arrow is null) return false;
            _nextSupplyCheck = now + SupplyCheckInterval;
            var stock = await maintenance.ReadSuppliesAsync(token).ConfigureAwait(false);
            if (stock.Session != frame.Session) return true;
            var bagsFull = cleanup is not null && stock.BagsFull;
            var lowArrows = arrow is not null && stock.NeedsArrows(settings.Maintenance.ArrowRestockThreshold);
            if (!bagsFull && !lowArrows) return false;

            var resume = settings.Mode == HuntMode.Stationary && _homeMap == frame.Position.MapId && _home is { } home
                ? home : frame.Position.Point;
            if (IsFreeHunt && _freeStartState != FreeStartState.Started &&
                settings.FreeHunt.Start is { } start && start.MapId == frame.Position.MapId)
                resume = start.Point;
            _maintenanceTrip = new(resume, BuildMerchantStops(cleanup, arrow, bagsFull, lowArrows),
                bagsFull, lowArrows);
            PauseLoot();
            ResetEngagement();
            logger.Info("hunt.maintenance.started", new Dictionary<string, object?>
            {
                ["bagsFull"] = bagsFull, ["lowArrows"] = lowArrows, ["freeBagSlots"] = stock.FreeBagSlots,
                ["arrows"] = stock.Arrows.Quantity, ["stops"] = _maintenanceTrip.Stops.Length
            });
        }

        var trip = _maintenanceTrip;
        if (now < trip.RetryAt) return true;
        switch (trip.Phase)
        {
            case MaintenancePhase.Travel:
                SetState(HuntState.TravelToMerchant);
                var stop = trip.CurrentStop;
                var isAnchor = trip.Waypoint < stop.Anchors.Count;
                var destination = isAnchor ? stop.Anchors[trip.Waypoint] : stop.Npc.Position!.Value;
                var outbound = await TravelForMaintenanceAsync(frame, destination, isAnchor ? ResumeReach : MerchantReach, token)
                    .ConfigureAwait(false);
                if (outbound == HuntMove.Arrived)
                {
                    if (isAnchor) trip.Waypoint++;
                    else trip.Phase = MaintenancePhase.Open;
                }
                else if (outbound == HuntMove.Blocked) trip.RetryAt = _clock.GetUtcNow() + SupplyCheckInterval;
                break;
            case MaintenancePhase.Open:
                SetState(HuntState.MerchantMaintenance);
                if (!AtMaintenancePoint(frame.Position.Point, trip.CurrentStop.Npc.Position!.Value, MerchantReach))
                {
                    trip.Phase = MaintenancePhase.Travel;
                    trip.FacedMerchant = false;
                    break;
                }
                if (await maintenance.TryOpenMerchantAsync(frame, trip.CurrentStop.Npc, token).ConfigureAwait(false))
                {
                    trip.Phase = MaintenancePhase.Trade;
                    break;
                }
                trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                if (!trip.FacedMerchant)
                {
                    var faced = await game.FaceAsync(frame, trip.CurrentStop.Npc.Position!.Value, DefenseMovementGuard(), token).ConfigureAwait(false);
                    trip.FacedMerchant = faced == HuntMove.Arrived;
                    if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
                }
                logger.Warn("hunt.maintenance.merchant_not_open", new Dictionary<string, object?>
                    { ["entryId"] = trip.CurrentStop.Npc.EntryId });
                break;
            case MaintenancePhase.Trade:
                // Advance before dispatch so cancellation or an unknown result cannot replay this visit.
                trip.Phase = MaintenancePhase.Close;
                trip.StoppedEarly = true;
                try
                {
                    var result = await maintenance.ServiceMerchantAsync(frame, trip.CurrentStop.Npc, settings.Maintenance,
                        trip.CurrentStop.Services, KeepTradingAsync, token).ConfigureAwait(false);
                    trip.StoppedEarly = result.Unconfirmed is not null ||
                        result.Repair is RepairOutcome.Interrupted or RepairOutcome.Unconfirmed ||
                        result.Arrows is ArrowSupplyOutcome.Interrupted or ArrowSupplyOutcome.Unconfirmed;
                    logger.Info("hunt.maintenance.serviced", new Dictionary<string, object?>
                    {
                        ["entryId"] = trip.CurrentStop.Npc.EntryId, ["sold"] = result.Sold.Length,
                        ["repair"] = result.Repair.ToString(), ["arrows"] = result.Arrows.ToString(),
                        ["purchases"] = result.ArrowPurchases, ["confirmed"] = !trip.StoppedEarly
                    });
                }
                catch (MerchantTradingPausedException)
                {
                    // Already dispatched transactions have been confirmed before a pause between actions.
                    trip.ReopenAfterClose = true;
                    logger.Info("hunt.maintenance.paused");
                }
                break;
            case MaintenancePhase.Close:
                if (await maintenance.TryCloseMerchantAsync(frame, trip.CurrentStop.Npc, token).ConfigureAwait(false))
                    AdvanceMerchantStop(trip);
                else trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                break;
            case MaintenancePhase.Verify:
                var after = await maintenance.ReadSuppliesAsync(token).ConfigureAwait(false);
                if (after.Session != frame.Session) break;
                if (trip.BagsFull && after.BagsFull ||
                    trip.LowArrows && (after.Arrows.SlotCount == 0 || after.NeedsArrows(settings.Maintenance.ArrowRestockThreshold)))
                {
                    if (State != HuntState.MaintenanceBlocked)
                        logger.Warn("hunt.maintenance.supplies_unresolved", new Dictionary<string, object?>
                            { ["freeBagSlots"] = after.FreeBagSlots, ["arrows"] = after.Arrows.Quantity });
                    SetState(HuntState.MaintenanceBlocked);
                    trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                }
                else trip.Phase = MaintenancePhase.Return;
                break;
            case MaintenancePhase.Return:
                SetState(HuntState.MaintenanceReturn);
                var returning = await TravelForMaintenanceAsync(frame, trip.Resume, ResumeReach, token).ConfigureAwait(false);
                if (returning == HuntMove.Arrived)
                {
                    ResetMaintenance();
                    _nextSupplyCheck = _clock.GetUtcNow() + SupplyCheckInterval;
                    _returnAfterFight = false;
                    if (IsFreeHunt) _freeStartState = FreeStartState.Started;
                    SetState(HuntState.Acquire);
                    logger.Info("hunt.maintenance.resumed");
                }
                else if (returning == HuntMove.Blocked) trip.RetryAt = _clock.GetUtcNow() + SupplyCheckInterval;
                break;
        }
        return true;

        async Task<bool> KeepTradingAsync(CancellationToken cancellation)
        {
            var current = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
            return current.Session == frame.Session && current.Life == HuntLife.Alive &&
                !await HasDefenseTargetsAsync(current, cancellation).ConfigureAwait(false);
        }
    }

    private async Task<bool> CloseMerchantForDefenseAsync(HuntWorld frame, CancellationToken token)
    {
        if (_maintenanceTrip is not { Phase: MaintenancePhase.Trade or MaintenancePhase.Close } trip) return true;
        if (!await maintenance!.TryCloseMerchantAsync(frame, trip.CurrentStop.Npc, token).ConfigureAwait(false)) return false;
        if (trip.Phase == MaintenancePhase.Close) AdvanceMerchantStop(trip);
        else trip.Phase = MaintenancePhase.Open;
        return true;
    }

    private async Task<HuntMove> TravelForMaintenanceAsync(HuntWorld frame, HuntRoutePoint destination, decimal reach, CancellationToken token)
    {
        if (AtMaintenancePoint(frame.Position.Point, destination, reach)) return HuntMove.Arrived;
        var route = navigation!.PlanStart(frame.Position, destination, token);
        if (route is null || route.MapId != frame.Position.MapId || route.Waypoints.Count == 0)
        {
            logger.Warn("hunt.maintenance.route_unreachable", new Dictionary<string, object?> { ["mapId"] = frame.Position.MapId });
            return HuntMove.Blocked;
        }
        var plannedFrom = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (plannedFrom.Session != frame.Session || plannedFrom.Life != HuntLife.Alive ||
            !AtMaintenancePoint(plannedFrom.Position.Point, route.Start, 1.5m))
            return HuntMove.Interrupted;
        var walk = route.ToWalkRequest();
        var (points, complete) = MaintenanceLeg(route);
        var request = walk with
        {
            Route = walk.Route with { Points = points },
            ReachDistance = complete ? reach : walk.ReachDistance,
            CornerReachDistance = walk.CornerReachDistance ?? walk.ReachDistance
        };
        var moved = await MoveAsync(plannedFrom, request, DefenseMovementGuard(), token).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive) return HuntMove.Interrupted;
        if (AtMaintenancePoint(current.Position.Point, destination, reach)) return HuntMove.Arrived;
        return complete ? HuntMove.Blocked : HuntMove.Interrupted;
    }

    private static bool AtMaintenancePoint(HuntRoutePoint current, HuntRoutePoint point, decimal reach) =>
        RouteFollower.Distance(current, point) <= (double)reach && Math.Abs(current.Z - point.Z) <= 2.5m;

    private static (IReadOnlyList<HuntRoutePoint> Points, bool Complete) MaintenanceLeg(CoordinateRoute route)
    {
        var last = route.Start;
        var remaining = MaintenanceLegLength;
        List<HuntRoutePoint> points = [];
        foreach (var point in route.Waypoints)
        {
            var length = PathRecordingBuffer.Distance(last, point);
            if (length > remaining)
            {
                if (remaining > 0)
                {
                    var fraction = (decimal)(remaining / length);
                    points.Add(new(last.X + (point.X - last.X) * fraction, last.Y + (point.Y - last.Y) * fraction,
                        last.Z + (point.Z - last.Z) * fraction));
                }
                return (points, false);
            }
            points.Add(point);
            last = point;
            remaining -= length;
        }
        return (points, true);
    }

    private CleanupNpcBinding? CleanupMerchant(uint map)
    {
        if (settings.Maintenance.CleanupNpc is { } selected) return SameMapVendor(selected, map);
        var route = settings.CleanupRoute;
        if (route.CleanupNpc is not { IsValid: true, SellsGoods: true } npc || npc.MapId != map) return null;
        if (npc.Position is not null) return npc;
        return route.MapId == map && route.Points.Count != 0 ? npc with { Position = route.Points[^1] } : null;
    }

    private MerchantStop[] BuildMerchantStops(CleanupNpcBinding? cleanup, CleanupNpcBinding? arrow, bool bagsFull, bool lowArrows)
    {
        var same = cleanup is not null && arrow is not null && cleanup.EntryId == arrow.EntryId && cleanup.MapId == arrow.MapId &&
            PathRecordingBuffer.Distance(cleanup.Position!.Value, arrow.Position!.Value) <= 8;
        var route = settings.CleanupRoute;
        IReadOnlyList<HuntRoutePoint> anchors = cleanup is not null && route.MapId == cleanup.MapId &&
            (route.CleanupNpc is null || route.CleanupNpc.EntryId == cleanup.EntryId) ? route.Points : [];
        List<MerchantStop> stops = [];
        if (bagsFull)
            stops.Add(new(cleanup!, anchors, same ? MerchantServices.Sale | MerchantServices.Arrows : MerchantServices.Sale));
        if (lowArrows && (!bagsFull || !same))
            stops.Add(same
                ? new(cleanup!, anchors, MerchantServices.Sale | MerchantServices.Arrows)
                : new(arrow!, [], MerchantServices.Arrows));
        return stops.ToArray();
    }

    private static CleanupNpcBinding? SameMapVendor(CleanupNpcBinding? npc, uint map) =>
        npc is { IsValid: true, SellsGoods: true, Position: not null } && npc.MapId == map ? npc : null;

    private static void AdvanceMerchantStop(MaintenanceTrip trip)
    {
        if (trip.ReopenAfterClose)
        {
            trip.ReopenAfterClose = false;
            trip.FacedMerchant = false;
            trip.Phase = MaintenancePhase.Open;
            return;
        }
        if (trip.StoppedEarly || trip.StopIndex + 1 == trip.Stops.Length)
        {
            trip.Phase = MaintenancePhase.Verify;
            return;
        }
        trip.StopIndex++;
        trip.Waypoint = 0;
        trip.FacedMerchant = false;
        trip.Phase = MaintenancePhase.Travel;
    }

    private enum MaintenancePhase { Travel, Open, Trade, Close, Verify, Return }
    private sealed record MerchantStop(CleanupNpcBinding Npc, IReadOnlyList<HuntRoutePoint> Anchors, MerchantServices Services);

    private sealed class MaintenanceTrip(HuntRoutePoint resume, MerchantStop[] stops, bool bagsFull, bool lowArrows)
    {
        internal HuntRoutePoint Resume { get; } = resume;
        internal MerchantStop[] Stops { get; } = stops;
        internal bool BagsFull { get; } = bagsFull;
        internal bool LowArrows { get; } = lowArrows;
        internal MaintenancePhase Phase { get; set; }
        internal int StopIndex { get; set; }
        internal int Waypoint { get; set; }
        internal bool FacedMerchant { get; set; }
        internal bool StoppedEarly { get; set; }
        internal bool ReopenAfterClose { get; set; }
        internal DateTimeOffset RetryAt { get; set; }
        internal MerchantStop CurrentStop => Stops[StopIndex];
    }
}
