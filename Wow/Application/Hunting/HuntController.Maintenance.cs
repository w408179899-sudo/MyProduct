using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private const decimal MerchantReach = 2.75m;
    private const decimal ResumeReach = 2.25m;
    private static readonly TimeSpan SupplyCheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MerchantRetry = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MerchantCloseRecoveryRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MerchantTradeTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AuctionTradeTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UnreachableMerchantRetry = TimeSpan.FromSeconds(30);
    private const int MerchantAttemptLimit = 3;
    private const int SupplyVerifyLimit = 2;
    private const int MinimumMerchantMaintenanceLevel = 3;
    private MaintenanceTrip? _maintenanceTrip;
    private DateTimeOffset _nextSupplyCheck;
    private bool _waitingForCriticalSupplies;
    private DateTimeOffset _nextSupplyReadLog;
    private MerchantArrowQuote? _lastArrowQuote;

    private void ResetMaintenance()
    {
        FinishTaxiLeg("maintenance");
        _maintenanceTrip = null;
        _nextSupplyCheck = default;
        _waitingForCriticalSupplies = false;
        _nextSupplyReadLog = default;
    }

    private async Task<bool> TickMaintenanceAsync(HuntWorld frame, CancellationToken token)
    {
        if (maintenance is null || navigation is null) return false;
        var now = _clock.GetUtcNow();
        if (_maintenanceTrip is null)
        {
            if (frame.PlayerLevel is not >= MinimumMerchantMaintenanceLevel) return false;
            if (now < _nextSupplyCheck) return _waitingForCriticalSupplies;
            var cleanup = CleanupMerchant(frame.Position.MapId);
            var configuredRepair = settings.Maintenance.RepairNpc is { IsValid: true, CanRepair: true, Position: not null } npc &&
                npc.MapId == frame.Position.MapId ? npc : null;
            var arrow = settings.HunterEnabled
                ? SameMapVendor(settings.Maintenance.ArrowNpc, frame.Position.MapId) ?? cleanup ??
                  SameMapVendor(configuredRepair, frame.Position.MapId) : null;
            var repair = configuredRepair ?? ((cleanup, arrow) switch
            {
                ({ CanRepair: true }, _) => cleanup,
                (_, { CanRepair: true }) => arrow,
                _ => null
            });
            var hasLocalMerchant = cleanup is not null || arrow is not null || repair is not null;
            if (!hasLocalMerchant && (_hearthstoneTried || !HasConfiguredRepairVendor()))
            {
                if (_hearthstoneResume is not null)
                {
                    logger.Warn("hunt.maintenance.hearthstone_no_local_vendor",
                        new Dictionary<string, object?> { ["mapId"] = frame.Position.MapId });
                    _hearthstoneResume = null;
                }
                return false;
            }
            _nextSupplyCheck = now + SupplyCheckInterval;
            var stock = await ReadMaintenanceSuppliesAsync(token).ConfigureAwait(false);
            if (stock is null || stock.Session != frame.Session) return _waitingForCriticalSupplies;
            _waitingForCriticalSupplies = false;
            var resume = settings.Mode == HuntMode.Stationary && _homeMap == frame.Position.MapId && _home is { } home
                ? home : frame.Position.Point;
            if (IsFreeHunt && !_freeStarted &&
                settings.FreeHunt.Start is { } start && start.MapId == frame.Position.MapId)
                resume = start.Point;
            if (await TryStartHearthstoneAsync(frame, stock, resume, token).ConfigureAwait(false)) return true;
            if (!hasLocalMerchant) return false;
            var bagsFull = cleanup is not null && stock.BagsFull;
            var lowArrows = arrow is not null && stock.NeedsArrows(settings.Maintenance.ArrowRestockThreshold);
            var lowDurability = stock.NeedsRepair;
            var refillArrows = arrow is not null && stock.CanRefillArrows;
            if (refillArrows && (lowArrows || bagsFull || lowDurability) && CarriedArrowStock.HasStarterLimit(frame.PlayerLevel))
            {
                var carried = await maintenance.ReadCarriedArrowsAsync(token).ConfigureAwait(false);
                if (carried.Session != frame.Session) return false;
                refillArrows = carried.CanBuyStarterBundle && carried.Quiver.FreeSlots > 0;
                lowArrows = refillArrows && carried.Quiver.Quantity <= settings.Maintenance.ArrowRestockThreshold;
            }
            if (!bagsFull && !lowArrows && !lowDurability) return false;
            if (lowArrows && !bagsFull && !lowDurability && _lastArrowQuote is { Copper: > 0 } quote &&
                quote.Session == frame.Session && SameMerchantLocation(quote.Merchant, arrow))
            {
                var wallet = await maintenance.ReadCurrentWalletAsync(token).ConfigureAwait(false);
                if (wallet is null || wallet.Session != frame.Session || wallet.Copper < (ulong)quote.Copper) return false;
            }

            if (_hearthstoneResume is { } before && before.MapId == frame.Position.MapId) resume = before.Point;
            var sell = cleanup is not null && (bagsFull || lowDurability || lowArrows && SameMerchantLocation(cleanup, arrow));
            var repairStop = (sell && refillArrows && SameMerchantLocation(cleanup, arrow) ? configuredRepair : null) ??
                (sell && cleanup is { CanRepair: true } ? cleanup : null) ??
                (refillArrows && arrow is { CanRepair: true } ? arrow : null) ?? repair ??
                (sell ? cleanup : refillArrows ? arrow : cleanup ?? arrow);
            _maintenanceTrip = new(resume, BuildMerchantStops(cleanup, sell, repairStop, refillArrows ? arrow : null),
                bagsFull, lowDurability, lowArrows, refillArrows)
            {
                Auctioneer = settings.Maintenance.AuctionNpc is { IsValid: true, CanAuction: true, Position: not null } auctioneer &&
                    auctioneer.MapId == frame.Position.MapId ? auctioneer : null
            };
            PauseLoot();
            ResetEngagement();
            logger.Info("hunt.maintenance.started", new Dictionary<string, object?>
            {
                ["bagsFull"] = bagsFull, ["lowArrows"] = lowArrows, ["lowDurability"] = lowDurability, ["freeBagSlots"] = stock.FreeBagSlots,
                ["arrows"] = stock.Arrows.Quantity, ["stops"] = _maintenanceTrip.Stops.Length
            });
        }

        var trip = _maintenanceTrip;
        if (now < trip.RetryAt)
            return trip.WaitingForSafeRoute || trip.Phase is MaintenancePhase.Open or MaintenancePhase.Trade or MaintenancePhase.Close or
                MaintenancePhase.AuctionClose;
        switch (trip.Phase)
        {
            case MaintenancePhase.Travel:
                SetState(HuntState.TravelToMerchant);
                var stop = trip.CurrentStop;
                var isAnchor = trip.Waypoint < stop.Anchors.Count;
                var destination = isAnchor ? stop.Anchors[trip.Waypoint] : stop.Npc.Position!.Value;
                var outbound = await TravelForMaintenanceAsync(trip, frame, destination, isAnchor ? ResumeReach : MerchantReach, token)
                    .ConfigureAwait(false);
                if (outbound == HuntMove.Arrived)
                {
                    trip.RouteFailures = 0;
                    if (isAnchor) trip.Waypoint++;
                    else trip.Phase = MaintenancePhase.Open;
                }
                else if (outbound == HuntMove.Blocked) return RetryMaintenanceRoute(trip);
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
                    if (trip.RetryingArrows) LogArrowRetry(trip, frame, "reopened");
                    trip.OpenAttempts = 0;
                    trip.Phase = MaintenancePhase.Trade;
                    break;
                }
                trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                if (++trip.OpenAttempts >= MerchantAttemptLimit)
                {
                    trip.StoppedEarly = !trip.RetryingArrows;
                    if (trip.RetryingArrows)
                    {
                        trip.MarkArrowsUnavailable();
                        LogArrowRetry(trip, frame, "reopen_failed");
                    }
                    trip.OpenAbandoned = true;
                    trip.Phase = MaintenancePhase.Close;
                }
                if (!trip.OpenAbandoned && !trip.FacedMerchant && await maintenance.TryCloseMerchantAsync(frame,
                        trip.CurrentStop.Npc, token, allowInput: false).ConfigureAwait(false))
                {
                    var faced = await game.FaceAsync(frame, trip.CurrentStop.Npc.Position!.Value, DefenseMovementGuard(), token).ConfigureAwait(false);
                    trip.FacedMerchant = faced == HuntMove.Arrived;
                    if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
                }
                logger.Warn("hunt.maintenance.merchant_not_open", new Dictionary<string, object?>
                    { ["entryId"] = trip.CurrentStop.Npc.EntryId, ["attempt"] = trip.OpenAttempts, ["arrowRetry"] = trip.RetryingArrows });
                break;
            case MaintenancePhase.Trade:
                // Advance before dispatch so cancellation or an unknown result cannot replay this visit.
                trip.Phase = MaintenancePhase.Close;
                trip.StoppedEarly = true;
                try
                {
                    var merchantStop = trip.CurrentStop;
                    var retryingArrows = trip.RetryingArrows;
                    var services = retryingArrows ? MerchantServices.Arrows : merchantStop.Services;
                    _stepDeadline?.CancelAfter(MerchantTradeTimeout);
                    var result = await maintenance.ServiceMerchantAsync(frame, merchantStop.Npc, settings.Maintenance,
                        services, KeepTradingAsync, token).ConfigureAwait(false);
                    if (result.LowestArrowPriceCopper is { } price) _lastArrowQuote = new(frame.Session, merchantStop.Npc, price);
                    else if (result.Arrows == ArrowSupplyOutcome.NoOffer && SameMerchantLocation(_lastArrowQuote?.Merchant, merchantStop.Npc))
                        _lastArrowQuote = null;
                    if (result.Arrows == ArrowSupplyOutcome.NoOffer) trip.ArrowsUnavailable = true;
                    if (result.Arrows == ArrowSupplyOutcome.InsufficientFunds) trip.ArrowsUnaffordable = true;
                    if (result.Arrows == ArrowSupplyOutcome.StockLimitReached) trip.ArrowStockLimitReached = true;
                    if (result.Repair == RepairOutcome.Unavailable) trip.UnavailableServices |= MerchantServices.Repair;
                    trip.DeferSupplies |= trip.UnavailableServices != 0;
                    trip.StoppedEarly = result.Unconfirmed is not null ||
                        result.Repair is RepairOutcome.Interrupted or RepairOutcome.Unconfirmed ||
                        result.Arrows is ArrowSupplyOutcome.Interrupted or ArrowSupplyOutcome.Unconfirmed;
                    if (result.Arrows == ArrowSupplyOutcome.Unavailable)
                    {
                        if (trip.RetryingArrows || trip.StoppedEarly) trip.MarkArrowsUnavailable();
                        else
                        {
                            trip.RetryingArrows = true;
                            trip.ReopenAfterClose = true;
                            LogArrowRetry(trip, frame, "scheduled", result.ArrowPurchases);
                        }
                    }
                    logger.Info("hunt.maintenance.serviced", new Dictionary<string, object?>
                    {
                        ["entryId"] = merchantStop.Npc.EntryId, ["services"] = services.ToString(), ["sold"] = result.Sold.Length,
                        ["repair"] = result.Repair.ToString(), ["arrows"] = result.Arrows.ToString(),
                        ["purchases"] = result.ArrowPurchases, ["confirmed"] = !trip.StoppedEarly,
                        ["arrowRetry"] = retryingArrows
                    });
                }
                catch (MerchantTradingPausedException)
                {
                    // Already dispatched transactions have been confirmed before a pause between actions.
                    trip.ReopenAfterClose = true;
                    logger.Info("hunt.maintenance.paused");
                }
                catch (TimeoutException error) when (error is not HuntSnapshotTimeoutException && !token.IsCancellationRequested)
                {
                    logger.Warn("hunt.maintenance.trade_timeout", new Dictionary<string, object?>
                        { ["entryId"] = trip.CurrentStop.Npc.EntryId, ["reason"] = error.Message });
                }
                break;
            case MaintenancePhase.Close:
                if (await ConfirmMerchantClosedAsync(frame, trip, token).ConfigureAwait(false))
                    AdvanceMerchantStop(trip);
                break;
            case MaintenancePhase.Verify:
                var after = await ReadMaintenanceSuppliesAsync(token).ConfigureAwait(false);
                if (after is null || after.Session != frame.Session)
                {
                    trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                    if (++trip.VerifyAttempts >= SupplyVerifyLimit)
                        DeferUnresolvedSupplies(trip, trip.LowDurability || trip.LowArrows);
                    return _waitingForCriticalSupplies;
                }
                var arrowsUnresolved = trip.RefillArrows && !trip.ArrowStockLimitReached && (after.Arrows.SlotCount == 0 || trip switch
                {
                    { ArrowsUnaffordable: true } => after.Arrows.Quantity == 0,
                    { ArrowsUnavailable: true } => after.NeedsArrows(settings.Maintenance.ArrowRestockThreshold),
                    _ => after.CanRefillArrows
                });
                if (trip.BagsFull && after.BagsFull || trip.LowDurability && after.NeedsRepair || arrowsUnresolved)
                {
                    if (State != HuntState.MaintenanceBlocked)
                        logger.Warn("hunt.maintenance.supplies_unresolved", new Dictionary<string, object?>
                            { ["freeBagSlots"] = after.FreeBagSlots, ["arrows"] = after.Arrows.Quantity, ["needsRepair"] = after.NeedsRepair });
                    SetState(HuntState.MaintenanceBlocked);
                    trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                    if (++trip.VerifyAttempts >= SupplyVerifyLimit)
                    {
                        var criticalRepair = trip.LowDurability && after.NeedsRepair &&
                            (!trip.UnavailableServices.HasFlag(MerchantServices.Repair) || after.HasBrokenEquipment);
                        var minimumArrows = trip.UnavailableServices.HasFlag(MerchantServices.Arrows)
                            ? 0 : settings.Maintenance.ArrowRestockThreshold;
                        DeferUnresolvedSupplies(trip, criticalRepair || arrowsUnresolved && after.Arrows.Quantity <= minimumArrows);
                    }
                }
                else
                {
                    if (!after.NeedsRepair) ResetHearthstone();
                    trip.DeferSupplies |= trip.ArrowsUnaffordable;
                    trip.Phase = trip.Auctioneer is not null && !trip.StoppedEarly ? MaintenancePhase.AuctionTravel : MaintenancePhase.Return;
                }
                break;
            case MaintenancePhase.AuctionTravel:
                SetState(HuntState.TravelToAuction);
                var toAuction = await TravelForMaintenanceAsync(trip, frame, trip.Auctioneer!.Position!.Value,
                    (decimal)CleanupNpcBinding.AuctionApproachReach, token).ConfigureAwait(false);
                if (toAuction == HuntMove.Arrived)
                {
                    trip.RouteFailures = 0;
                    trip.Phase = MaintenancePhase.AuctionTrade;
                }
                else if (toAuction == HuntMove.Blocked) return RetryMaintenanceRoute(trip);
                break;
            case MaintenancePhase.AuctionTrade:
                SetState(HuntState.AuctionMaintenance);
                trip.Phase = MaintenancePhase.AuctionClose;
                var auctioneer = trip.Auctioneer!;
                _stepDeadline?.CancelAfter(AuctionTradeTimeout);
                try
                {
                    var listing = await maintenance.ServiceAuctionAsync(frame, auctioneer, settings.Maintenance.BagFilter,
                        KeepTradingAsync, token).ConfigureAwait(false);
                    trip.CanCloseAuction = listing.Pending is null;
                    if (listing is { WindowClosed: true, Pending: null }) trip.Phase = MaintenancePhase.Return;
                    trip.DeferSupplies |= listing.Failure is not null || listing.Pending is not null;
                    logger.Info("hunt.maintenance.auction_serviced", new Dictionary<string, object?>
                    {
                        ["entryId"] = auctioneer.EntryId, ["candidates"] = listing.Candidates,
                        ["listed"] = listing.Listed, ["quantity"] = listing.Quantity, ["pending"] = listing.Pending is not null,
                        ["windowClosed"] = listing.WindowClosed, ["reason"] = listing.Failure
                    });
                    if (listing.WindowClosed == false) trip.CloseInputAt = _clock.GetUtcNow() + MerchantCloseRecoveryRetry;
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is not HuntInputReleaseException &&
                    error is (InvalidOperationException or IOException or TimeoutException))
                {
                    trip.DeferSupplies = true;
                    logger.Warn("hunt.maintenance.auction_failed", new Dictionary<string, object?>
                        { ["entryId"] = auctioneer.EntryId, ["reason"] = error.Message });
                }
                break;
            case MaintenancePhase.AuctionClose:
                if (!trip.CanCloseAuction && await maintenance.TryConfirmPendingAuctionAsync(frame, token).ConfigureAwait(false))
                {
                    trip.CanCloseAuction = true;
                    trip.CloseInputAt = default;
                    logger.Info("hunt.maintenance.auction_reconciled", new Dictionary<string, object?>
                        { ["entryId"] = trip.Auctioneer?.EntryId, ["processId"] = frame.Session.ProcessId });
                }
                var allowAuctionClose = trip.CanCloseAuction && now >= trip.CloseInputAt;
                if (allowAuctionClose) trip.CloseInputAt = now + MerchantCloseRecoveryRetry;
                if (await maintenance.TryCloseAuctionAsync(frame, allowAuctionClose, token).ConfigureAwait(false))
                {
                    trip.Phase = MaintenancePhase.Return;
                    break;
                }
                trip.RetryAt = now + MerchantRetry;
                if (State != HuntState.MaintenanceBlocked)
                {
                    SetState(HuntState.MaintenanceBlocked);
                    logger.Warn("hunt.maintenance.auction_window_unresolved");
                    await RecoverInputAsync(token).ConfigureAwait(false);
                }
                break;
            case MaintenancePhase.Return:
                SetState(HuntState.MaintenanceReturn);
                var returning = await TravelForMaintenanceAsync(trip, frame, trip.Resume, ResumeReach, token).ConfigureAwait(false);
                if (returning == HuntMove.Arrived)
                {
                    ResetMaintenance();
                    _nextSupplyCheck = _clock.GetUtcNow() + (trip.DeferSupplies ? UnreachableMerchantRetry : SupplyCheckInterval);
                    _returnAfterFight = false;
                    if (IsFreeHunt) _freeStarted = true;
                    SetState(HuntState.Acquire);
                    logger.Info("hunt.maintenance.resumed");
                }
                else if (returning == HuntMove.Blocked) return RetryMaintenanceRoute(trip);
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

    private void DeferUnresolvedSupplies(MaintenanceTrip trip, bool critical)
    {
        logger.Warn("hunt.maintenance.supplies_deferred", new Dictionary<string, object?> { ["critical"] = critical });
        if (critical)
        {
            ResetMaintenance();
            _waitingForCriticalSupplies = true;
            _nextSupplyCheck = _clock.GetUtcNow() + UnreachableMerchantRetry;
            SetState(HuntState.MaintenanceBlocked);
        }
        else
        {
            trip.DeferSupplies = true;
            trip.Phase = MaintenancePhase.Return;
            trip.RetryAt = default;
        }
    }

    private async Task<HuntMaintenanceSupplies?> ReadMaintenanceSuppliesAsync(CancellationToken token)
    {
        try { return await maintenance!.ReadSuppliesAsync(token).ConfigureAwait(false); }
        catch (HuntSnapshotTimeoutException error)
        {
            var now = _clock.GetUtcNow();
            if (now >= _nextSupplyReadLog)
            {
                _nextSupplyReadLog = now.AddSeconds(10);
                logger.Warn("hunt.maintenance.snapshot_timeout", new Dictionary<string, object?>
                    { ["channel"] = error.Channel });
            }
            return null;
        }
    }

    private bool RetryMaintenanceRoute(MaintenanceTrip trip)
    {
        if (++trip.RouteFailures < 3)
        {
            trip.RetryAt = _clock.GetUtcNow() + SupplyCheckInterval;
            return true;
        }
        if (trip.Phase == MaintenancePhase.AuctionTravel)
        {
            logger.Warn("hunt.maintenance.auction_route_deferred");
            trip.DeferSupplies = true;
            trip.Phase = MaintenancePhase.Return;
            trip.RetryAt = default;
            trip.RouteFailures = 0;
            return true;
        }
        if (trip.UsedTaxi)
        {
            trip.Phase = MaintenancePhase.Return;
            trip.WaitingForSafeRoute = true;
            trip.RetryAt = _clock.GetUtcNow() + UnreachableMerchantRetry;
            trip.RouteFailures = 0;
            logger.Warn("hunt.maintenance.taxi_return_deferred");
            return true;
        }
        ResetMaintenance();
        _nextSupplyCheck = _clock.GetUtcNow() + UnreachableMerchantRetry;
        logger.Warn("hunt.maintenance.route_deferred", new Dictionary<string, object?> { ["phase"] = trip.Phase.ToString() });
        return false;
    }

    private async Task<bool> CloseMerchantForDefenseAsync(HuntWorld frame, CancellationToken token)
    {
        if (_maintenanceTrip is not { Phase: MaintenancePhase.Trade or MaintenancePhase.Close } trip) return true;
        if (!await ConfirmMerchantClosedAsync(frame, trip, token).ConfigureAwait(false)) return false;
        if (trip.Phase == MaintenancePhase.Close) AdvanceMerchantStop(trip);
        else trip.Phase = MaintenancePhase.Open;
        return true;
    }

    private async Task<bool> ConfirmMerchantClosedAsync(HuntWorld frame, MaintenanceTrip trip, CancellationToken token)
    {
        var now = _clock.GetUtcNow();
        if (now < trip.RetryAt) return false;
        var allowInput = !trip.OpenAbandoned && now >= trip.CloseInputAt;
        if (await maintenance!.TryCloseMerchantAsync(frame, trip.CurrentStop.Npc, token, allowInput).ConfigureAwait(false))
        {
            if (trip.RetryingArrows && trip.ReopenAfterClose) LogArrowRetry(trip, frame, "closed");
            trip.CloseAttempts = 0;
            trip.CloseInputAt = default;
            trip.RetryAt = default;
            return true;
        }
        if (allowInput) trip.CloseAttempts++;
        trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
        if (trip.CloseAttempts < MerchantAttemptLimit && !trip.OpenAbandoned) return false;

        var enteringRecovery = trip.CloseInputAt == default;
        if (enteringRecovery || allowInput)
            trip.CloseInputAt = _clock.GetUtcNow() + MerchantCloseRecoveryRetry;
        if (enteringRecovery)
        {
            SetState(HuntState.MaintenanceBlocked);
            logger.Warn("hunt.maintenance.window_unresolved", new Dictionary<string, object?>
                { ["entryId"] = trip.CurrentStop.Npc.EntryId, ["attempts"] = trip.CloseAttempts, ["arrowRetry"] = trip.RetryingArrows });
            await RecoverInputAsync(token).ConfigureAwait(false);
        }
        return false;
    }

    private void LogArrowRetry(MaintenanceTrip trip, HuntWorld frame, string phase, int? purchases = null) =>
        logger.Info("hunt.maintenance.arrows_retry", new Dictionary<string, object?>
        {
            ["entryId"] = trip.CurrentStop.Npc.EntryId, ["processId"] = frame.Session.ProcessId,
            ["mapId"] = frame.Session.Map, ["phase"] = phase, ["attempt"] = trip.OpenAttempts, ["purchases"] = purchases,
            ["reason"] = phase == "scheduled" ? "unavailable" : null
        });

    private async Task<HuntMove> TravelForMaintenanceAsync(MaintenanceTrip trip, HuntWorld frame, HuntRoutePoint destination,
        decimal reach, CancellationToken token)
    {
        trip.WaitingForSafeRoute = false;
        if (AtMaintenancePoint(frame.Position.Point, destination, reach))
        {
            FinishTaxiLeg("maintenance");
            return HuntMove.Arrived;
        }
        var keepMoving = DefenseMovementGuard();
        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false);
        if (monsterObstacles is null) return HuntMove.Interrupted;
        var route = navigation!.PlanTravelLeg(frame.Position, destination, (double)reach, token, monsterObstacles);
        if (await TryTravelByTaxiAsync("maintenance", frame, destination, reach, route, monsterObstacles, keepMoving, token,
                onFlight: () => trip.UsedTaxi = true).ConfigureAwait(false) is { } flight)
            return flight;
        if (route is null || route.MapId != frame.Position.MapId || route.Waypoints.Count == 0 ||
            monsterObstacles.Blocks(route) || CreatePointWalk(route, destination, reach, preciseEnd: false) is not { } request)
        {
            if (DangerBlocksGroundRoute(frame, destination, reach, monsterObstacles, route, token))
            {
                trip.WaitingForSafeRoute = true;
                trip.RetryAt = _clock.GetUtcNow() + SupplyCheckInterval;
                return HuntMove.Interrupted;
            }
            logger.Warn("hunt.maintenance.route_unreachable", new Dictionary<string, object?>
            {
                ["mapId"] = frame.Position.MapId, ["phase"] = trip.Phase.ToString(),
                ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z
            });
            return await TryRecoverNavigationAsync(frame, destination, keepMoving, token).ConfigureAwait(false);
        }
        var plannedFrom = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (plannedFrom.Session != frame.Session || plannedFrom.Life != HuntLife.Alive ||
            !AtMaintenancePoint(plannedFrom.Position.Point, route.Start, 1.5m))
            return HuntMove.Interrupted;
        LogPlannedPoint(route);
        var progress = new HuntRouteProgress();
        var guard = GuardMovementAgainstMonsterGroups(plannedFrom, keepMoving, (next, observed) => !progress.Blocks(next, observed));
        var moved = await MoveAsync(plannedFrom, progress.Track(request), guard, token).ConfigureAwait(false);
        if (moved == HuntMove.Blocked)
            return await TryRecoverNavigationAsync(plannedFrom, destination, DefenseMovementGuard(), token).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive) return HuntMove.Interrupted;
        if (!AtMaintenancePoint(current.Position.Point, destination, reach)) return HuntMove.Blocked;
        FinishTaxiLeg("maintenance");
        return HuntMove.Arrived;
    }

    private static bool AtMaintenancePoint(HuntRoutePoint current, HuntRoutePoint point, decimal reach) =>
        RouteFollower.Distance(current, point) <= (double)reach && Math.Abs(current.Z - point.Z) <= 2.5m;

    private CleanupNpcBinding? CleanupMerchant(uint map)
    {
        if (settings.Maintenance.CleanupNpc is { } selected) return SameMapVendor(selected, map);
        var route = settings.CleanupRoute;
        if (route.CleanupNpc is not { IsValid: true, SellsGoods: true } npc || npc.MapId != map) return null;
        if (npc.Position is not null) return npc;
        return route.MapId == map && route.Points.Count != 0 ? npc with { Position = route.Points[^1] } : null;
    }

    private MerchantStop[] BuildMerchantStops(CleanupNpcBinding? cleanup, bool sell, CleanupNpcBinding? repair, CleanupNpcBinding? arrow)
    {
        var route = settings.CleanupRoute;
        IReadOnlyList<HuntRoutePoint> anchors = cleanup is not null && route.MapId == cleanup.MapId &&
            (route.CleanupNpc is null || route.CleanupNpc.EntryId == cleanup.EntryId) ? route.Points : [];
        List<MerchantStop> stops = [];
        if (sell) Add(cleanup, MerchantServices.Sale);
        Add(repair, MerchantServices.Repair);
        Add(arrow, MerchantServices.Arrows);
        return stops.ToArray();

        void Add(CleanupNpcBinding? npc, MerchantServices service)
        {
            if (npc is null) return;
            var previous = stops.FindIndex(stop => SameMerchantLocation(stop.Npc, npc));
            if (previous < 0)
            {
                stops.Add(new(npc, SameMerchantLocation(cleanup, npc) ? anchors : [], service));
                return;
            }
            var stop = stops[previous];
            stops[previous] = stop with
            {
                Services = stop.Services | service,
                Npc = stop.Npc with { CanRepair = stop.Npc.CanRepair || npc.CanRepair, SellsGoods = stop.Npc.SellsGoods || npc.SellsGoods }
            };
        }
    }

    private static bool SameMerchantLocation(CleanupNpcBinding? first, CleanupNpcBinding? second) =>
        first is { Position: { } from } && second is { Position: { } to } &&
        first.EntryId == second.EntryId && first.MapId == second.MapId && PathRecordingBuffer.Distance(from, to) <= 8;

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
        trip.OpenAttempts = 0;
        trip.OpenAbandoned = false;
        trip.RetryingArrows = false;
        trip.FacedMerchant = false;
        trip.Phase = MaintenancePhase.Travel;
    }

    private enum MaintenancePhase { Travel, Open, Trade, Close, Verify, AuctionTravel, AuctionTrade, AuctionClose, Return }
    private sealed record MerchantStop(CleanupNpcBinding Npc, IReadOnlyList<HuntRoutePoint> Anchors, MerchantServices Services);
    private sealed record MerchantArrowQuote(SkillGameSession Session, CleanupNpcBinding Merchant, int Copper);

    private sealed class MaintenanceTrip(HuntRoutePoint resume, MerchantStop[] stops, bool bagsFull, bool lowDurability,
        bool lowArrows, bool refillArrows)
    {
        internal bool WaitingForSafeRoute;
        internal bool UsedTaxi;
        internal HuntRoutePoint Resume { get; } = resume;
        internal MerchantStop[] Stops { get; } = stops;
        internal CleanupNpcBinding? Auctioneer { get; init; }
        internal bool BagsFull { get; } = bagsFull;
        internal bool LowDurability { get; } = lowDurability;
        internal bool LowArrows { get; } = lowArrows;
        internal bool RefillArrows { get; } = refillArrows;
        internal bool RetryingArrows { get; set; }
        internal bool ArrowsUnavailable { get; set; }
        internal bool ArrowsUnaffordable { get; set; }
        internal bool ArrowStockLimitReached { get; set; }
        internal MerchantServices UnavailableServices { get; set; }
        internal MaintenancePhase Phase { get; set; }
        internal int StopIndex { get; set; }
        internal int Waypoint { get; set; }
        internal int RouteFailures { get; set; }
        internal int OpenAttempts { get; set; }
        internal int CloseAttempts { get; set; }
        internal DateTimeOffset CloseInputAt { get; set; }
        internal int VerifyAttempts { get; set; }
        internal bool OpenAbandoned { get; set; }
        internal bool DeferSupplies { get; set; }
        internal bool FacedMerchant { get; set; }
        internal bool StoppedEarly { get; set; }
        internal bool ReopenAfterClose { get; set; }
        internal bool CanCloseAuction { get; set; }
        internal DateTimeOffset RetryAt { get; set; }
        internal MerchantStop CurrentStop => Stops[StopIndex];

        internal void MarkArrowsUnavailable()
        {
            ArrowsUnavailable = true;
            UnavailableServices |= MerchantServices.Arrows;
            DeferSupplies = true;
        }
    }
}
