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
    private static readonly TimeSpan MaintenanceNoProgressLimit = TimeSpan.FromSeconds(30);
    private const double MaintenanceProgressDistance = 8;
    private const double MaintenanceMonsterLookAhead = 12;
    private static readonly int[] MaintenanceDetourAngles = [-135, -105, -80, -55, -25, 0, 25, 55, 80, 105, 135, 180];
    private static readonly int[] MaintenanceDetourRadii = [15, 25, 37];
    private const int MerchantAttemptLimit = 3;
    private const int RouteFailureLimit = 3;
    private const int OutboundRecoveryLimit = 3;
    private const int ReturnRecoveryLimit = 3;
    private const int SupplyVerifyLimit = 2;
    private const int MinimumMerchantMaintenanceLevel = 3;
    private MaintenanceTrip? _maintenanceTrip;
    private DateTimeOffset _nextSupplyCheck;
    private DateTimeOffset _nextBagSpaceCheck;
    private bool _merchantLevelReached;
    private DateTimeOffset _nextTradeCheck;
    private bool _waitingForCriticalSupplies;
    private DateTimeOffset _nextSupplyReadLog;

    private void ResetMaintenance()
    {
        FinishTaxiLeg("maintenance");
        FinishTaxiLeg("city_in");
        FinishTaxiLeg("city_out");
        _maintenanceTrip = null;
        _nextSupplyCheck = default;
        _nextBagSpaceCheck = default;
        _waitingForCriticalSupplies = false;
        _nextSupplyReadLog = default;
    }

    private DateTimeOffset _nextCityBuff;

    private void ScheduleCityBuff() =>
        _nextCityBuff = _clock.GetUtcNow().AddMinutes(settings.Maintenance.CityBuffMinutes);

    private bool CityBuffDue(DateTimeOffset now, CityRoute city) =>
        settings.Maintenance.CityBuffEnabled && settings.Maintenance.FixedCity == city.Key && now >= _nextCityBuff;

    private DateTimeOffset _nextSkinningCheck;
    private async Task<bool> TickMaintenanceAsync(HuntWorld frame, CancellationToken token)
    {
        if (maintenance is null) return false;
        var now = _clock.GetUtcNow();
        // One journal per character. Keep old submissions intact and never start a second trade over them.
        if (maintenance.HasPendingTrade && _maintenanceTrip?.Phase is not
            (MaintenancePhase.AuctionClose or MaintenancePhase.Close or MaintenancePhase.Return))
        {
            if (now >= _nextTradeCheck)
            {
                _nextTradeCheck = now + MerchantRetry;
                if (await maintenance.ReconcileTradeOnceAsync(frame, token).ConfigureAwait(false))
                    logger.Info("hunt.maintenance.trade_reconciled");
            }
            if (settings.Maintenance.Enabled && maintenance.HasPendingTrade)
            {
                if (_maintenanceTrip is { } interrupted)
                    DeferPendingTrade(interrupted);
                else if (_hearthstoneWork is not null)
                {
                    SetState(HuntState.MaintenanceBlocked);
                    return true;
                }
                else
                    return now < _nextSupplyCheck ? _waitingForCriticalSupplies :
                        await CheckRepairReturnAsync(frame, "pending_trade", token).ConfigureAwait(false);
            }
        }
        if (!settings.Maintenance.Enabled) return false;
        if (_maintenanceTrip is null && _hearthstoneWork is null && navigation is not null && settings.Maintenance.City is { } hub &&
            hub.MapId == frame.Position.MapId && CityBuffDue(now, hub))
        {
            _maintenanceTrip = new(MaintenanceResume(frame), [], false, false, false)
            {
                City = hub, Phase = MaintenancePhase.CityBuff
            };
            PauseLoot();
            ResetEngagement();
            SaveWorkflow();
            logger.Info("hunt.city_buff.started", new Dictionary<string, object?> { ["city"] = hub.Key });
        }
        if (_maintenanceTrip is null)
        {
            var pending = _hearthstoneWork;
            var eligible = frame.PlayerLevel is >= MinimumMerchantMaintenanceLevel;
            if (_merchantLevelReached != eligible)
            {
                _merchantLevelReached = eligible;
                _nextSupplyCheck = _nextBagSpaceCheck = default;
            }
            if (now < _nextSupplyCheck) return pending is not null || _waitingForCriticalSupplies;
            if (navigation is null)
                return await CheckRepairReturnAsync(frame, "navigation", token).ConfigureAwait(false);
            var effective = CityRoute.Resolve(settings.Maintenance);
            if (effective.City is { } selected && frame.Position.MapId != selected.MapId)
                return await CheckRepairReturnAsync(frame, "city_map", token).ConfigureAwait(false);
            var cleanup = effective.City is not null ? effective.CleanupNpc : CleanupMerchant(frame.Position.MapId);
            var configuredRepair = effective.RepairNpc is { IsValid: true, CanRepair: true, Position: not null } npc &&
                npc.MapId == frame.Position.MapId ? npc : null;
            var supplier = SameMapVendor(effective.ArrowNpc, frame.Position.MapId) ?? cleanup ??
                SameMapVendor(configuredRepair, frame.Position.MapId);
            var arrow = settings.HunterEnabled ? supplier : null;
            var repair = configuredRepair ?? ((cleanup, arrow) switch
            {
                ({ CanRepair: true }, _) => cleanup,
                (_, { CanRepair: true }) => arrow,
                _ => null
            });
            var bagRules = maintenance.CurrentAuctionRules(settings.Maintenance.BagFilter);
            var allAuction = bagRules.AllAuction;
            var localAuction = allAuction && effective.AuctionNpc is { IsValid: true, CanAuction: true, Position: not null } ah &&
                ah.MapId == frame.Position.MapId;
            var hasLocalMerchant = localAuction || cleanup is not null || arrow is not null || repair is not null ||
                supplier is not null && frame.PlayerLevel >= MinimumMerchantMaintenanceLevel && maintenance is ISkinningSession;
            var directory = effective.City is null ? maintenance as IMaintenanceDirectory : null;
            if (!hasLocalMerchant && directory is null && (_hearthstoneTried || !HasConfiguredRepairVendor()))
            {
                if (_hearthstoneResume is not null)
                {
                    logger.Warn("hunt.maintenance.hearthstone_no_local_vendor",
                        new Dictionary<string, object?> { ["mapId"] = frame.Position.MapId });
                    _hearthstoneResume = null;
                }
                return await CheckRepairReturnAsync(frame, "no_vendor", token).ConfigureAwait(false);
            }
            var repairOnly = !eligible;
            _nextSupplyCheck = now + SupplyCheckInterval;
            bool lowDurability;
            try
            {
                lowDurability = pending?.NeedsRepair == true ||
                    await maintenance.NeedsEquipmentRepairAsync(frame, token).ConfigureAwait(false);
            }
            catch (HuntSnapshotTimeoutException)
            {
                _waitingForCriticalSupplies = true;
                SetState(HuntState.MaintenanceBlocked);
                return true;
            }
            if (pending?.NeedsRepair != true)
                learning?.ObserveEquipment(frame.Session, maintenance.LastEquipmentSignature);
            // Missing optional space evidence never authorizes cleanup. Retry on a later tick.
            var serviceBags = !repairOnly && pending?.BagsFull == true;
            if (!repairOnly && !serviceBags && now >= _nextBagSpaceCheck)
            {
                var space = await maintenance.TryHasFreeSlotAsync(frame.Session, token).ConfigureAwait(false);
                serviceBags = space == false;
                _nextBagSpaceCheck = space == true ? now.AddSeconds(10) : now + SupplyCheckInterval;
            }
            _waitingForCriticalSupplies = lowDurability;
            if (!lowDurability && pending is null && State == HuntState.MaintenanceBlocked) SetState(HuntState.Acquire);
            // A full bag bypasses the batch size, never the item or input guards.
            if (pending is null && serviceBags && bagExpansion is not null && bagRules.CanDiscard(frame.PlayerLevel) &&
                (bagRules.Discard.Count > 0 || bagRules.CanAutoDiscardPoor(frame.PlayerLevel)))
            {
                if (_huntLoot.Active is not null || _selectedAt.HasValue || _careRecovery is not null ||
                    frame.Life != HuntLife.Alive || frame.Target.Defending || frame.LocalPets.Any(pet => pet.InCombat))
                    return false;
                var cleanupResult = await bagExpansion.TryExpandBagsAsync(frame, token, fullBag: true).ConfigureAwait(false);
                if (cleanupResult == BagExpansionResult.Sent)
                {
                    _bagExpansionPending = true;
                    _nextSupplyCheck = _nextBagSpaceCheck = default;
                    return true;
                }
                if (cleanupResult == BagExpansionResult.Deferred)
                {
                    if (!lowDurability && (effective.City is null || !effective.UseCityHearthstone)) return false;
                    logger.Info("hunt.maintenance.discard_deferred");
                }
            }
            var resume = MaintenanceResume(frame);
            var canReturnForBags = serviceBags && (!allAuction || localAuction || effective.StopAfterBagHearthstone);
            if (pending is null && await TryStartHearthstoneAsync(frame, lowDurability, canReturnForBags, resume, token).ConfigureAwait(false)) return true;
            var auction = effective.AuctionNpc;
            var autoSell = !allAuction && serviceBags && cleanup is null;
            var autoRepair = lowDurability && repair is null;
            if (directory is not null && (autoSell || autoRepair))
            {
                var candidates = await ReadMaintenanceAsync(ct => directory.ReadDirectoryAsync(frame, ct), token).ConfigureAwait(false);
                if (candidates is not null)
                {
                    if (autoRepair) repair = candidates.Find(CampNpcServices.Repair, frame.Position.Point);
                    if (autoSell)
                        cleanup = lowDurability && repair is { SellsGoods: true } ? repair :
                            candidates.Find(CampNpcServices.Vendor, frame.Position.Point);
                    hasLocalMerchant |= cleanup is not null || repair is not null;
                }
            }
            if (lowDurability && repair is null)
            {
                WaitForRepair(frame, "no_repair_vendor");
                return true;
            }
            if (!hasLocalMerchant) return false;
            SkinningTraining? training = null;
            if (!repairOnly && now >= _nextSkinningCheck && maintenance is ISkinningSession learner)
            {
                training = await learner.CheckSkinningAsync(frame, token).ConfigureAwait(false);
                _nextSkinningCheck = now.AddMinutes(2);
                if (training is { HasKnife: false } && supplier is null)
                {
                    logger.Warn("hunt.skinning.no_supplier");
                    training = null;
                }
            }
            var bagsFull = serviceBags && (allAuction ? localAuction : cleanup is not null);
            if (pending?.BagsFull == true && !bagsFull && !lowDurability)
            {
                logger.Warn("hunt.maintenance.no_bag_service");
                ResetHearthstone();
                return false;
            }
            if (!bagsFull && !lowDurability && training is null) return false;

            var lessonOnly = training is { HasKnife: true, Learned: false } && !bagsFull && !lowDurability;
            if (settings.HunterEnabled && !lessonOnly && effective.FixedCity == "Ironforge")
            {
                var weapon = await ReadMaintenanceAsync(maintenance.ReadRangedWeaponAsync, token).ConfigureAwait(false);
                if (weapon is null || weapon.Session != frame.Session) return true;
                effective = CityRoute.Resolve(effective, weapon);
                cleanup = effective.CleanupNpc;
                configuredRepair = repair = effective.RepairNpc;
                supplier = effective.ArrowNpc;
                arrow = settings.HunterEnabled ? supplier : null;
            }

            QuiverArrowStock? quiver = null;
            var refillArrows = false;
            if (!repairOnly && !lessonOnly && arrow is not null)
            {
                try
                {
                    quiver = await maintenance.ReadRefillQuiverAsync(frame.Session, token).ConfigureAwait(false);
                    if (quiver is null) return true;
                    refillArrows = quiver.FreeSlots > 0;
                    if (refillArrows && CarriedArrowStock.HasStarterLimit(frame.PlayerLevel))
                    {
                        var carried = await maintenance.ReadCarriedArrowsAsync(token).ConfigureAwait(false);
                        if (carried.Session != frame.Session) return true;
                        refillArrows = carried.CanBuyStarterBundle && carried.Quiver.FreeSlots > 0;
                    }
                }
                catch (HuntSnapshotTimeoutException error) when (!token.IsCancellationRequested)
                {
                    refillArrows = false;
                    logger.Warn("hunt.maintenance.refill_deferred", new Dictionary<string, object?> { ["channel"] = error.Channel });
                }
            }

            if (_hearthstoneResume is { } before && before.MapId == frame.Position.MapId) resume = before.Point;
            var sell = !allAuction && !repairOnly && cleanup is not null && (bagsFull || lowDurability || training is not null);
            var repairStop = (autoSell || sell && refillArrows && SameMerchantLocation(cleanup, arrow) ? configuredRepair : null) ??
                (sell && cleanup is { CanRepair: true } ? cleanup : null) ??
                (refillArrows && arrow is { CanRepair: true } ? arrow : null) ?? repair ??
                (autoSell ? null : sell ? cleanup : refillArrows ? arrow : cleanup ?? arrow);
            if (allAuction) repairStop = repair;
            var fromInn = effective.City is { } city && city.DirectFromHearthstone(
                _hearthstoneResume is not null, frame.Position);
            var stops = BuildMerchantStops(cleanup, sell, repairStop, refillArrows ? arrow : null, fromInn).ToList();
            if (lessonOnly && maintenance is ISkinningSession resumeLesson)
            {
                var trainer = await resumeLesson.FindTrainerAsync(frame, token).ConfigureAwait(false);
                if (trainer is null)
                {
                    logger.Warn("hunt.skinning.no_trainer");
                    return false;
                }
                stops = [new(trainer, [], MerchantServices.TrainSkinning)];
            }
            if (training is { HasKnife: false })
            {
                var index = stops.FindIndex(s => SameMerchantLocation(s.Npc, supplier));
                if (index == stops.Count - 1 && index >= 0)
                    stops[index] = stops[index] with { Services = stops[index].Services | MerchantServices.Knife };
                else stops.Add(new(supplier!, [], MerchantServices.Knife));
            }
            if (training is { Learned: false } && stops.Count > 0)
                stops[^1] = stops[^1] with { Services = stops[^1].Services | MerchantServices.TrainSkinning };
            if (stops.Count == 0 && !localAuction) return false;
            _maintenanceTrip = new(resume, stops.ToArray(),
                bagsFull, lowDurability, refillArrows)
            {
                Phase = stops.Count == 0 ? MaintenancePhase.Verify : MaintenancePhase.Travel,
                City = lessonOnly ? null : effective.City,
                Auctioneer = !lessonOnly && !repairOnly && auction is { IsValid: true, CanAuction: true, Position: not null } auctioneer &&
                    auctioneer.MapId == frame.Position.MapId ? auctioneer : null
            };
            _hearthstoneWork = null;
            SaveWorkflow();
            PauseLoot();
            ResetEngagement();
            logger.Info("hunt.maintenance.started", new Dictionary<string, object?>
            {
                ["bagsFull"] = bagsFull, ["lowDurability"] = lowDurability,
                ["arrows"] = quiver?.Quantity, ["stops"] = _maintenanceTrip.Stops.Length,
                ["autoVendor"] = autoSell ? cleanup?.EntryId : null, ["autoRepair"] = autoRepair ? repair?.EntryId : null,
                ["configuredAuctioneer"] = _maintenanceTrip.Auctioneer?.EntryId
            });
        }

        var trip = _maintenanceTrip;
        if ((trip.IsTraveling && await TickCareAsync(frame, allowRecovery: true, token, resourcesOnly: true).ConfigureAwait(false)) ||
            (TravelLoot is { } travelLoot && await TryMaintenanceLootAsync(frame, travelLoot, token).ConfigureAwait(false)))
        {
            trip.Progress?.Pause(_clock.GetTimestamp());
            return true;
        }
        if (now < trip.RetryAt)
            return trip.City is not null || trip.LowDurability || trip.Phase is MaintenancePhase.Open or MaintenancePhase.Trade or MaintenancePhase.Close or
                MaintenancePhase.AuctionTravel or MaintenancePhase.AuctionClose or MaintenancePhase.Return;
        // A restored trip or a live settings edit can leave a sale-only stop on the old route.
        if (trip.Phase is MaintenancePhase.Travel or MaintenancePhase.Open &&
            trip.CurrentStop.Services == MerchantServices.Sale &&
            maintenance.CurrentAuctionRules(settings.Maintenance.BagFilter).AllAuction)
        {
            trip.Progress = null;
            AdvanceMerchantStop(trip);
            return true;
        }
        switch (trip.Phase)
        {
            case MaintenancePhase.CityBuff:
                await TickCityBuffAsync(trip, frame, token).ConfigureAwait(false);
                break;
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
                if (!AtMaintenancePoint(frame.Position.Point, trip.CurrentStop.Npc.Position!.Value, trip.MerchantArrival))
                {
                    trip.Phase = MaintenancePhase.Travel;
                    trip.FacedMerchant = false;
                    break;
                }
                if (trip.CurrentStop.Services == MerchantServices.TrainSkinning && maintenance is ISkinningSession lesson)
                {
                    _stepDeadline?.CancelAfter(MerchantTradeTimeout);
                    var learned = await lesson.TrainAsync(frame, trip.CurrentStop.Npc, token).ConfigureAwait(false);
                    logger.Info("hunt.skinning.training", new Dictionary<string, object?>
                        { ["entryId"] = trip.CurrentStop.Npc.EntryId, ["confirmed"] = learned });
                    _nextSkinningCheck = _clock.GetUtcNow().AddMinutes(2);
                    trip.Phase = MaintenancePhase.Verify;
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
                        trip.DeferSupplies = true;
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
                    if (maintenance.CurrentAuctionRules(settings.Maintenance.BagFilter).AllAuction)
                        services &= ~MerchantServices.Sale;
                    _stepDeadline?.CancelAfter(MerchantTradeTimeout);
                    var result = await maintenance.ServiceMerchantAsync(frame, merchantStop.Npc, settings.Maintenance with
                        { FixedCity = trip.City?.Key },
                        services, KeepTradingAsync, token).ConfigureAwait(false);
                    if (result.Arrows == ArrowSupplyOutcome.StockLimitReached) trip.ArrowStockLimitReached = true;
                    if (result.Repair == RepairOutcome.Unavailable)
                    {
                        trip.RepairUnavailable = true;
                        trip.DeferSupplies = true;
                    }
                    trip.StoppedEarly = result.Unconfirmed is not null ||
                        result.Repair is RepairOutcome.Interrupted or RepairOutcome.Unconfirmed ||
                        result.Arrows is ArrowSupplyOutcome.Interrupted or ArrowSupplyOutcome.Unconfirmed;
                    if (!trip.StoppedEarly && merchantStop.Services.HasFlag(MerchantServices.Knife) &&
                        result.Arrows != ArrowSupplyOutcome.Unavailable && maintenance is ISkinningSession buyer)
                    {
                        var bought = await buyer.BuyKnifeAsync(frame, KeepTradingAsync, token).ConfigureAwait(false);
                        logger.Info("hunt.skinning.knife", new Dictionary<string, object?> { ["confirmed"] = bought });
                        if (!bought) trip.StoppedEarly = true;
                    }
                    if (result.Arrows == ArrowSupplyOutcome.Unavailable)
                    {
                        if (trip.RetryingArrows || trip.StoppedEarly) trip.DeferSupplies = true;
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
                catch (OperationCanceledException) when (token.IsCancellationRequested && workflows is not null)
                {
                    // Reopen and inspect the remaining inventory only after the journal is reconciled.
                    trip.Phase = MaintenancePhase.Open;
                    trip.StoppedEarly = false;
                    throw;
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
                {
                    if (!trip.StoppedEarly && !trip.ReopenAfterClose && trip.CurrentStop.Services.HasFlag(MerchantServices.TrainSkinning)
                        && trip.StopIndex == trip.Stops.Length - 1 && maintenance is ISkinningSession finder)
                    {
                        var trainer = await finder.FindTrainerAsync(frame, token).ConfigureAwait(false);
                        if (trainer is null) logger.Warn("hunt.skinning.no_trainer");
                        else trip.Stops = [.. trip.Stops, new(trainer, [], MerchantServices.TrainSkinning)];
                    }
                    AdvanceMerchantStop(trip);
                }
                break;
            case MaintenancePhase.Verify:
                var verifyArrows = trip.RefillArrows && !trip.ArrowStockLimitReached;
                HuntMaintenanceCheck? after = null;
                QuiverArrowStock? arrows = null;
                bool? repairNeeded = null;
                if (trip.BagsFull)
                {
                    after = verifyArrows
                        ? await ReadMaintenanceAsync(maintenance.ReadSuppliesAsync, token).ConfigureAwait(false)
                        : await ReadMaintenanceAsync(maintenance.ReadMaintenanceCheckAsync, token).ConfigureAwait(false);
                    if (after?.Session == frame.Session)
                    {
                        repairNeeded = after.NeedsRepair;
                        arrows = (after as HuntMaintenanceSupplies)?.Arrows;
                    }
                }
                else
                {
                    // No capacity decision follows a repair-only visit.
                    try
                    {
                        repairNeeded = await maintenance.NeedsEquipmentRepairAsync(frame, token).ConfigureAwait(false);
                        if (verifyArrows)
                            arrows = await maintenance.ReadRefillQuiverAsync(frame.Session, token).ConfigureAwait(false);
                    }
                    catch (HuntSnapshotTimeoutException) { repairNeeded = null; }
                }
                if (repairNeeded is not { } stillDamaged || verifyArrows && arrows is null)
                {
                    trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                    if (_hearthstoneResume is not null)
                    {
                        SetState(HuntState.MaintenanceBlocked);
                        return true;
                    }
                    if (++trip.VerifyAttempts >= SupplyVerifyLimit)
                        DeferUnresolvedSupplies(trip, trip.LowDurability);
                    return trip.LowDurability || _waitingForCriticalSupplies;
                }
                var needsAuction = !maintenance.CurrentAuctionRules(settings.Maintenance.BagFilter).AllAuction ||
                    trip.BagsFull && (after?.BagsFull == true || _hearthstoneResume is not null);
                var decision = needsAuction && !stillDamaged && !trip.StoppedEarly
                    ? await CheckAuctionAsync().ConfigureAwait(false) : false;
                if (decision is null) return true;
                var visitAuction = decision.Value;
                if (!stillDamaged && !visitAuction) trip.Auctioneer = null;
                // Items reserved for the auctioneer can still occupy every bag slot after a confirmed sale.
                trip.LowDurability = stillDamaged;
                _waitingForCriticalSupplies = stillDamaged;
                if (trip.BagsFull && after?.BagsFull == true && !visitAuction || stillDamaged)
                {
                    if (State != HuntState.MaintenanceBlocked)
                        logger.Warn("hunt.maintenance.supplies_unresolved", new Dictionary<string, object?>
                            { ["freeBagSlots"] = after?.FreeBagSlots, ["arrows"] = arrows?.Quantity, ["needsRepair"] = stillDamaged });
                    SetState(HuntState.MaintenanceBlocked);
                    trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                    if (++trip.VerifyAttempts >= SupplyVerifyLimit)
                        DeferUnresolvedSupplies(trip, stillDamaged);
                }
                else
                {
                    if (!stillDamaged) ResetHearthstone();
                    if (arrows is not null && (arrows.SlotCount == 0 || arrows.FreeSlots > 0))
                    {
                        trip.DeferSupplies = true;
                        logger.Warn("hunt.maintenance.arrows_incomplete", new Dictionary<string, object?>
                            { ["arrows"] = arrows.Quantity, ["freeArrowSlots"] = arrows.FreeSlots });
                    }
                    trip.Phase = visitAuction ? MaintenancePhase.AuctionTravel : MaintenancePhase.Return;
                }
                break;
            case MaintenancePhase.AuctionTravel:
                // Restored trips and retries must recheck the current bag before moving.
                var recheck = trip.AuctionChecked ? true : await CheckAuctionAsync().ConfigureAwait(false);
                if (recheck is null) return true;
                if (!recheck.Value)
                {
                    FinishTaxiLeg("maintenance");
                    trip.Auctioneer = null;
                    trip.Progress = null;
                    trip.Phase = MaintenancePhase.Return;
                    break;
                }
                SetState(HuntState.TravelToAuction);
                var mailbox = trip.MailboxVisited ? null : game as IAuctionMailboxSession;
                var toAuction = await TravelForMaintenanceAsync(trip, frame, trip.City is not null && mailbox is not null
                        ? trip.City.Mail : trip.Auctioneer!.Position!.Value,
                    mailbox is null ? (decimal)CleanupNpcBinding.AuctionApproachReach : trip.City is not null ? 3m : IAuctionMailboxSession.AreaReach,
                    token).ConfigureAwait(false);
                if (toAuction == HuntMove.Arrived)
                {
                    trip.RouteFailures = 0;
                    if (mailbox is null) trip.Phase = MaintenancePhase.AuctionTrade;
                    else
                    {
                        var mailboxStart = await game.ReadServiceWorldAsync(token).ConfigureAwait(false);
                        if (mailboxStart.Session != frame.Session || mailboxStart.Life != HuntLife.Alive || mailboxStart.OnTaxi != false)
                            return true;
                        _stepDeadline?.CancelAfter(TimeSpan.FromMinutes(2));
                        // This optional step must never be replayed after a restart during collection.
                        trip.MailboxVisited = true;
                        SaveWorkflow();
                        reportActivity?.Invoke("收取邮件");
                        await mailbox.VisitMailboxAsync(mailboxStart, trip.Auctioneer!, navigation!, KeepTradingAsync, token,
                            trip.City?.MailEntry)
                            .ConfigureAwait(false);
                        trip.Progress = null;
                    }
                }
                else if (toAuction == HuntMove.Blocked)
                {
                    if (trip.City is null && _pointTaxi?.PlanningExhausted == true)
                    {
                        // A missing cross-zone route affects the mailbox and auction alike.
                        FinishTaxiLeg("maintenance");
                        trip.Progress = null;
                        trip.RouteFailures = 0;
                        trip.DeferSupplies = true;
                        trip.Phase = MaintenancePhase.Return;
                        logger.Warn("hunt.maintenance.auction_route_deferred");
                        break;
                    }
                    if (mailbox is null) return RetryMaintenanceRoute(trip);
                    trip.MailboxVisited = true;
                    trip.RouteFailures = 0;
                    trip.Progress = null;
                    logger.Warn("mailbox.area_unreachable", new Dictionary<string, object?> { ["entryId"] = trip.Auctioneer!.EntryId });
                }
                break;
            case MaintenancePhase.AuctionTrade:
                SetState(HuntState.AuctionMaintenance);
                trip.Phase = MaintenancePhase.AuctionClose;
                trip.RetryAuction = true;
                trip.CanCloseAuction = true;
                var auctioneer = trip.Auctioneer!;
                _stepDeadline?.CancelAfter(AuctionTradeTimeout);
                try
                {
                    var listing = await maintenance.ServiceAuctionAsync(frame, auctioneer, settings.Maintenance.BagFilter,
                        KeepTradingAsync, token).ConfigureAwait(false);
                    trip.CanCloseAuction = listing.Pending is null;
                    if (!trip.CanCloseAuction) trip.ConfirmationDeadline = _clock.GetUtcNow() + TimeSpan.FromSeconds(30);
                    trip.RetryAuction = listing.Failure is not null || listing.Pending is null && listing.Listed != listing.Candidates;
                    if (listing is { WindowClosed: true, Pending: null }) FinishAuctionWindow(trip);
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
                if (!trip.CanCloseAuction)
                {
                    if (now >= trip.ConfirmationDeadline) DeferPendingTrade(trip);
                    else trip.RetryAt = now + MerchantRetry;
                    break;
                }
                if (trip.RetryAuction && maintenance.HasRegisteredAuction(frame))
                {
                    FinishAuctionWindow(trip);
                    break;
                }
                var allowAuctionClose = now >= trip.CloseInputAt;
                if (allowAuctionClose) trip.CloseInputAt = now + MerchantCloseRecoveryRetry;
                if (await maintenance.TryCloseAuctionAsync(frame, allowAuctionClose, token).ConfigureAwait(false))
                {
                    FinishAuctionWindow(trip);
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
                trip.ReturnStart ??= _clock.GetTimestamp();
                SetState(HuntState.MaintenanceReturn);
                if (trip.City is not null && !trip.AtReturnStation)
                {
                    var station = await TravelForMaintenanceAsync(trip, frame, trip.City.Flight,
                        RouteArrival.StationReach, token).ConfigureAwait(false);
                    if (station == HuntMove.Blocked) return RetryMaintenanceRoute(trip);
                    if (station == HuntMove.Arrived)
                    {
                        if (CityBuffDue(now, trip.City))
                            trip.Phase = MaintenancePhase.CityBuff;
                        else
                            trip.AtReturnStation = true;
                        trip.Progress = null;
                        SaveWorkflow();
                    }
                    break;
                }
                var returning = await TravelForMaintenanceAsync(trip, frame, trip.Resume, ResumeReach, token).ConfigureAwait(false);
                if (returning == HuntMove.Arrived)
                {
                    if (trip.ReturnStep>0 && _returnGeneration==game.WorldGeneration && _returnDecision?.Trip==trip.ReturnId)
                        _returnResult=new(trip.ReturnId,(long)_clock.GetElapsedTime(trip.ReturnStart.Value).TotalMilliseconds,
                            trip.ReturnStep,trip.WaitedForReturn?1:0,trip.ReturnDetours,trip.ReturnCrossings,trip.ReturnTaxi);
                    ResetMaintenance();
                    if (!maintenance.HasPendingTrade)
                        _nextSupplyCheck = _clock.GetUtcNow() + (trip.DeferSupplies ? UnreachableMerchantRetry : SupplyCheckInterval);
                    _returnAfterFight = false;
                    if (IsFreeHunt) _freeStarted = !Limited || CurrentCenter is { } center &&
                        center.MapId == frame.Position.MapId && center.Point == trip.Resume;
                    SetState(HuntState.Acquire);
                    logger.Info("hunt.maintenance.resumed");
                }
                else if (returning == HuntMove.Blocked) return RetryMaintenanceRoute(trip);
                break;
        }
        return true;

        async Task<bool?> CheckAuctionAsync()
        {
            var configured = CityRoute.Resolve(settings.Maintenance).AuctionNpc;
            if (configured is not { IsValid: true, CanAuction: true, Position: not null } ||
                configured.MapId != frame.Session.Map || configured != trip.Auctioneer)
            {
                logger.Info("maintenance.auction.skipped", new Dictionary<string, object?> { ["reason"] = "no_configured_auctioneer" });
                return false;
            }
            // Listing inventory can require four 12-second reads including retries.
            _stepDeadline?.CancelAfter(TimeSpan.FromMinutes(1));
            var result = await AuctionDeparture.CheckAsync(maintenance, frame.Session,
                settings.Maintenance.BagFilter, logger, token).ConfigureAwait(false);
            if (result is null && trip.BagsFull && (_hearthstoneResume is not null || trip.City is not null))
            {
                trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
                SetState(HuntState.MaintenanceBlocked);
                return null;
            }
            trip.AuctionChecked = result == true;
            return trip.AuctionChecked;
        }

        async Task<bool> KeepTradingAsync(CancellationToken cancellation)
        {
            var current = await game.ReadServiceWorldAsync(cancellation).ConfigureAwait(false);
            return current.Session == frame.Session && current.Life == HuntLife.Alive &&
                !await HasDefenseTargetsAsync(current, cancellation).ConfigureAwait(false);
        }
    }

    private void DeferPendingTrade(MaintenanceTrip trip)
    {
        trip.DeferSupplies = true;
        trip.Phase = MaintenancePhase.Return;
        trip.RetryAt = default;
        trip.Progress = null;
        logger.Warn("hunt.maintenance.trade_deferred");
    }

    private void FinishAuctionWindow(MaintenanceTrip trip)
    {
        trip.Phase = trip.RetryAuction ? MaintenancePhase.AuctionTravel : MaintenancePhase.Return;
        if (!trip.RetryAuction) return;
        trip.AuctionChecked = false;
        trip.RetryAt = _clock.GetUtcNow() + MerchantRetry;
        trip.CloseInputAt = default;
        trip.Progress = null;
        logger.Warn("hunt.maintenance.auction_retry");
    }

    private async Task TickCityBuffAsync(MaintenanceTrip trip, HuntWorld frame, CancellationToken token)
    {
        var city = trip.City!;
        if (!AtMaintenancePoint(frame.Position.Point, city.Flight, RouteArrival.StationReach))
        {
            SetState(HuntState.TravelToCityBuff);
            if (!city.InCity(frame.Position.Point) && !trip.UsedTaxi &&
                await TryStartHearthstoneAsync(frame, false, false, trip.Resume, token, forCityBuff: true).ConfigureAwait(false))
                return;
            var moved = await TravelForMaintenanceAsync(trip, frame, city.Flight, RouteArrival.StationReach, token)
                .ConfigureAwait(false);
            if (moved == HuntMove.Blocked) RetryMaintenanceRoute(trip);
            return;
        }

        FinishTaxiLeg("city_in");
        trip.Progress = null;
        SetState(HuntState.WaitingForCityBuff);
        progressMonitor?.Waiting();
        var status = game is ICityBuffSession source
            ? await source.ReadCityBuffsAsync(token).ConfigureAwait(false) : null;
        if (status is not { Life: HuntLife.Alive, InCombat: false, Auras: not null } || status.Session != frame.Session ||
            !status.Auras.Contains(460939) || !status.Auras.Contains(22888))
        {
            trip.RetryAt = _clock.GetUtcNow().AddSeconds(1);
            return;
        }

        ResetHearthstone();
        ScheduleCityBuff();
        trip.AtReturnStation = true;
        trip.Phase = MaintenancePhase.Return;
        SaveWorkflow();
        SetState(HuntState.MaintenanceReturn);
        logger.Info("hunt.city_buff.confirmed");
    }

    private HuntRoutePoint MaintenanceResume(HuntWorld frame)
    {
        var resume = settings.Mode == HuntMode.Stationary && _homeMap == frame.Position.MapId && _home is { } home
            ? home : frame.Position.Point;
        if (IsFreeHunt && (Limited || !_freeStarted) &&
            CurrentCenter is { } start && start.MapId == frame.Position.MapId)
            resume = start.Point;
        return resume;
    }

    private async Task<bool> CheckRepairReturnAsync(HuntWorld frame, string reason, CancellationToken token)
    {
        _waitingForCriticalSupplies = await maintenance!.NeedsEquipmentRepairAsync(frame, token).ConfigureAwait(false);
        learning?.ObserveEquipment(frame.Session, maintenance.LastEquipmentSignature);
        _nextSupplyCheck = _clock.GetUtcNow() + SupplyCheckInterval;
        if (_waitingForCriticalSupplies)
        {
            if (await TryStartHearthstoneAsync(frame, true, false, MaintenanceResume(frame), token).ConfigureAwait(false))
                return true;
            WaitForRepair(frame, reason);
        }
        else
        {
            ResetHearthstone();
            if (State == HuntState.MaintenanceBlocked) SetState(HuntState.Acquire);
        }
        return _waitingForCriticalSupplies;
    }

    private void WaitForRepair(HuntWorld frame, string reason)
    {
        if (State != HuntState.MaintenanceBlocked)
            logger.Warn("hunt.maintenance.repair_required", new Dictionary<string, object?>
            {
                ["reason"] = reason, ["mapId"] = frame.Position.MapId, ["city"] = settings.Maintenance.FixedCity,
                ["playerLevel"] = frame.PlayerLevel, ["hearthstoneTried"] = _hearthstoneTried
            });
        SetState(HuntState.MaintenanceBlocked);
        progressMonitor?.WaitingForTargets();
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

    private async Task<T?> ReadMaintenanceAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken token) where T : class?
    {
        try { return await read(token).ConfigureAwait(false); }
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
        if (++trip.RouteFailures < RouteFailureLimit)
        {
            trip.RetryAt = _clock.GetUtcNow() + SupplyCheckInterval;
            return true;
        }
        if (trip.City is not null && (trip.Phase is MaintenancePhase.Return or MaintenancePhase.CityBuff ||
            _hearthstoneResume is not null && trip.Phase == MaintenancePhase.Travel))
        {
            trip.RouteFailures = 0;
            trip.Progress = null;
            trip.RetryAt = _clock.GetUtcNow() + UnreachableMerchantRetry;
            logger.Warn("hunt.maintenance.city_return_retry");
            return true;
        }
        if (trip.Phase == MaintenancePhase.AuctionTravel)
        {
            trip.AuctionChecked = false;
            logger.Warn("hunt.maintenance.auction_route_retry");
            FinishTaxiLeg("maintenance");
            trip.Progress = null;
            trip.RetryAt = _clock.GetUtcNow() + SupplyCheckInterval;
            trip.RouteFailures = 0;
            return true;
        }
        if (trip.LowDurability)
        {
            DeferUnresolvedSupplies(trip, critical: true);
            return true;
        }
        if (trip.UsedTaxi)
        {
            trip.Phase = MaintenancePhase.Return;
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
        var remaining = RouteFollower.Distance(frame.Position.Point, destination);
        var now = _clock.GetTimestamp();
        if (trip.Progress is not { } progress || progress.Phase != trip.Phase || progress.Destination != destination)
        {
            progress = trip.Progress = new(trip.Phase, destination, remaining, now);
        }
        else if (progress.Advance(remaining, now)) trip.RouteFailures = 0;

        if (trip.City is null && _pointTaxi?.WaitingForMaintenancePlan(destination) == true)
        {
            if (trip.Phase == MaintenancePhase.Return) TraceReturn(trip, frame, destination, "taxi", "waiting_for_plan");
            progress.Pause(now);
            progressMonitor?.WaitingForTaxiRoute();
            return HuntMove.Interrupted;
        }
        var moved = await TryTravelForMaintenanceAsync(trip, frame, destination, reach, token).ConfigureAwait(false);
        if (moved == HuntMove.Interrupted && _pointTaxi?.WaitingForRoute == true)
        {
            progress.Pause(_clock.GetTimestamp());
            return moved;
        }
        if (moved != HuntMove.Interrupted || _pointTaxi?.AwaitingFlight == true ||
            TaxiStation.RequiresOrgrimmarFlight(frame.Position, destination) ||
            _clock.GetElapsedTime(progress.LastProgress) < MaintenanceNoProgressLimit)
            return moved;

        var current = await game.ReadServiceWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive || current.OnTaxi == true)
            return moved;
        if (AtMaintenancePoint(current.Position.Point, destination, reach))
        {
            _blocks.Arrived(destination);
            FinishTaxiLeg("maintenance");
            return HuntMove.Arrived;
        }
        remaining = RouteFollower.Distance(current.Position.Point, destination);
        if (progress.Advance(remaining, _clock.GetTimestamp()))
        {
            trip.RouteFailures = 0;
            return moved;
        }

        const string reason = "no_progress";
        if (trip.Phase == MaintenancePhase.Return)
        {
            if (_pointTaxi?.HasPendingFlight == true) return moved;
            progress.Pause(_clock.GetTimestamp());
            TraceReturn(trip, current, destination, "recovery", reason);
            return await TryRecoverMaintenanceNavigationAsync(trip, current, destination,
                DefenseMovementGuard(), reason, token).ConfigureAwait(false);
        }

        logger.Warn("hunt.maintenance.route_stalled", new Dictionary<string, object?>
        {
            ["phase"] = trip.Phase.ToString(), ["mapId"] = current.Position.MapId, ["reason"] = reason,
            ["distance"] = remaining, ["elapsedMs"] = _clock.GetElapsedTime(progress.LastProgress).TotalMilliseconds,
            ["startX"] = current.Position.Point.X, ["startY"] = current.Position.Point.Y, ["startZ"] = current.Position.Point.Z,
            ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z
        });
        trip.RouteFailures = RouteFailureLimit - 1;
        return HuntMove.Blocked;
    }

    private async Task<HuntMove> TryTravelForMaintenanceAsync(MaintenanceTrip trip, HuntWorld frame, HuntRoutePoint destination,
        decimal reach, CancellationToken token)
    {
        if (AtMaintenancePoint(frame.Position.Point, destination, reach))
        {
            _blocks.Arrived(destination);
            FinishTaxiLeg("maintenance");
            return HuntMove.Arrived;
        }
        var keepMoving = DefenseMovementGuard();
        var keepWalking = WithTravelCare(keepMoving);
        var returning = trip.Phase == MaintenancePhase.Return;
        // A field merchant can send us to the Ironforge auction without a fixed city itinerary.
        // Resume the flight leg before attempting a wilderness survey or a cross-map walk.
        var ironforge = IronforgeMaintenance.GunRoute;
        var auctionFlight = returning && trip.City is null && taxi is not null && trip.UsedTaxi &&
            trip.ReturnStation != 0 && trip.ReturnStation != IronforgeMaintenance.FlightEntry &&
            trip.Auctioneer is { MapId: 0, Position: { } auction } && frame.Position.MapId == 0 &&
            ironforge.InCity(auction) && ironforge.InCity(frame.Position.Point) && !ironforge.InCity(destination);
        var cityOut = auctionFlight || trip.City is not null && returning && trip.AtReturnStation &&
            !trip.City.InCity(destination) && trip.City.InCity(frame.Position.Point);
        var generation = game.WorldGeneration;
        var monsterObstacles = returning ? HuntMonsterObstacles.Empty :
            await ReadMovementMonsterObstaclesAsync(frame, token, ignoreDanger: true).ConfigureAwait(false);
        if (monsterObstacles is null) return HuntMove.Interrupted;
        var planner = navigation!;
        var liveObstacles = monsterObstacles;
        monsterObstacles = WithBlocks(monsterObstacles);
        var merchant = trip.Phase == MaintenancePhase.Travel && reach == MerchantReach;
        var searchReach = merchant ? RouteArrival.MerchantInteractionReach : reach;
        // The checkpoint preserves the flight anchor only for arrivals via the flight master.
        var fromInn = trip.City is not null && merchant && trip.CurrentStop.Anchors.Count == 0;
        var fixedLeg = trip.City is not null && (merchant && trip.CurrentStop.Services != MerchantServices.TrainSkinning || trip.Phase == MaintenancePhase.AuctionTravel ||
            trip.Phase == MaintenancePhase.CityBuff && trip.City.InCity(frame.Position.Point) ||
            returning && !trip.AtReturnStation);
        var cityIn = trip.City is not null && !returning && !fixedLeg && !trip.City.InCity(frame.Position.Point);
        CoordinateRoute? PlanGround(HuntMonsterObstacles avoid) => merchant || trip.UsedTaxi
            ? planner.PlanArrival(frame.Position, destination, RouteArrival.Ground((double)searchReach), token, avoid, taxiLeg: trip.UsedTaxi)
            : planner.PlanTravelLeg(frame.Position, destination, (double)searchReach, token, avoid);
        CoordinateRoute? Plan(HuntMonsterObstacles avoid) => fixedLeg ?
            trip.City!.Plan(frame.Position, destination, planner, avoid, token, fromInn,
                fromMerchant: returning && trip.Auctioneer is null) :
            PlanGround(avoid);
        // A confirmed landing commits this return to its final walk, including after a restart.
        var checkTaxi = !(returning && trip.ReturnTaxi) && (cityIn || cityOut || trip.City is null);
        if (returning && checkTaxi)
            TraceReturn(trip, frame, destination, "taxi", cityOut ? "city_departure" : "checking");
        var ground = new Lazy<CoordinateRoute?>(() => trip.UsedTaxi || fixedLeg
            ? PlanTaxiWalk(() => Plan(monsterObstacles)) : Plan(monsterObstacles));
        if (checkTaxi &&
            await TryTravelByTaxiAsync(cityIn ? "city_in" : cityOut ? "city_out" : "maintenance", frame, destination, reach, ground, monsterObstacles, keepMoving, token,
                onFlight: () =>
                {
                    trip.UsedTaxi = true;
                    if (returning) trip.ReturnTaxi = true;
                    trip.ReturnRecoveryAttempts = 0;
                    trip.Progress = null;
                }, keepApproaching: keepWalking, ignoreDanger: true).ConfigureAwait(false) is { } flight)
        {
            if (returning) TraceReturn(trip, frame, destination, "taxi_result", flight.ToString());
            return flight;
        }
        if (checkTaxi && (cityIn || cityOut) && taxi is null) return HuntMove.Blocked;
        var observedAt = _clock.GetTimestamp();
        if (returning) TraceReturn(trip, frame, destination, "ground",
            trip.ReturnTaxi ? "landing_walk" : fixedLeg ? "city_leg" : "planning");
        var route = ground.Value;
        var planningTicks = _clock.GetTimestamp() - observedAt;
        if (returning) TraceReturn(trip, frame, destination, "ground", route is null ? "no_route" : "planned",
            route: route, started: observedAt);
        if (merchant)
        {
            // Only allow the extra stopping distance when a counter forces a stand away from the NPC.
            if (route is { Waypoints.Count: > 0 } &&
                RouteFollower.Distance(route.Waypoints[^1], destination) > (double)(MerchantReach - .85m))
                reach = searchReach;
            trip.MerchantArrival = reach;
        }
        var detourStarted = _clock.GetTimestamp();
        var detour = !fixedLeg && route is null && trip.Phase == MaintenancePhase.Travel && monsterObstacles.Circles.Count > 0 &&
            trip.Progress is { } routeProgress && RouteFollower.Distance(frame.Position.Point, destination) > MaintenanceDetourRadii[^1]
            ? PlanMaintenanceDetour(frame.Position, destination, routeProgress, monsterObstacles, token) : null;
        if (detour is not null) planningTicks += _clock.GetTimestamp() - detourStarted;
        var walkRoute = route ?? detour;
        var walkGoal = detour?.Waypoints[^1] ?? destination;
        if (walkRoute is null || walkRoute.MapId != frame.Position.MapId || walkRoute.Waypoints.Count == 0 ||
            monsterObstacles.Blocks(walkRoute) ||
            CreatePointWalk(walkRoute, walkGoal, detour is null ? reach : .85m,
                preciseEnd: fixedLeg || detour is not null) is not { } request)
        {
            if (liveObstacles.Circles.Count > 0 &&
                PlanGround(WithBlocks(HuntMonsterObstacles.Empty)) is not null)
            {
                trip.RetryAt = _clock.GetUtcNow() + ExplorationRetry;
                return HuntMove.Interrupted;
            }
            logger.Warn("hunt.maintenance.route_unreachable", new Dictionary<string, object?>
            {
                ["mapId"] = frame.Position.MapId, ["phase"] = trip.Phase.ToString(),
                ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z
            });
            return await TryRecoverMaintenanceNavigationAsync(trip, frame, destination, keepWalking, "no_route", token)
                .ConfigureAwait(false);
        }
        // Discount only the cost of planning a usable walk. Replanning must not reset time already spent stuck.
        if (trip.Progress is { } travelProgress) travelProgress.Pause(travelProgress.LastProgress + planningTicks);
        var plannedFrom = await game.ReadServiceWorldAsync(token).ConfigureAwait(false);
        if (plannedFrom.Session != frame.Session || plannedFrom.Life != HuntLife.Alive ||
            !AtMaintenancePoint(plannedFrom.Position.Point, walkRoute.Start, 1.5m))
            return InterruptReturn(plannedFrom, plannedFrom.Session != frame.Session ? "session_changed" :
                plannedFrom.Life != HuntLife.Alive ? "not_alive" : "route_start_changed");
        if (returning)
        {
            if (generation != game.WorldGeneration) return InterruptReturn(plannedFrom, "generation_changed");
            SetState(HuntState.MaintenanceReturn);
            RecordReturn(trip, "clear", 0, 0, 0, walkRoute, walkRoute.Length, generation);
        }
        LogPlannedPoint(walkRoute);
        if (detour is not null)
        {
            trip.Progress?.DetourPoints.Add(plannedFrom.Position.Point);
            trip.Progress?.DetourPoints.Add(walkGoal);
            logger.Info("hunt.maintenance.detour", new Dictionary<string, object?>
            {
                ["mapId"] = plannedFrom.Position.MapId, ["distance"] = detour.Length,
                ["targetX"] = walkGoal.X, ["targetY"] = walkGoal.Y, ["targetZ"] = walkGoal.Z
            });
        }
        var progress = new HuntRouteProgress(WithBlocks);
        // Check for group movement close enough to affect the next steps.
        var guard = returning ? ContinueReturnAsync :
            GuardMovementAgainstMonsterGroups(plannedFrom, keepWalking,
            (next, observed) => !progress.BlocksWithin(next, observed, MaintenanceMonsterLookAhead), observedAt, ignoreDanger: true);
        if (merchant && trip.CurrentStop.Services == MerchantServices.TrainSkinning)
        {
            request = SkinningTraining.TrainerWalk(walkRoute, request);
        }
        var walk = progress.Track(request);
        ObserveRouteDistance();
        HuntRoutePoint? blockedWaypoint = null;
        if (returning)
        {
            trip.ReturnRecoveryAttempts = 0;
            TraceReturn(trip, plannedFrom, destination, "walk", "started", route: walkRoute);
        }
        var moved = await MoveAsync(plannedFrom, walk, guard, token, waypoint => blockedWaypoint = waypoint).ConfigureAwait(false);
        if (returning) TraceReturn(trip, plannedFrom, destination, "walk_result", moved.ToString(), route: walkRoute);
        if (moved is HuntMove.Interrupted or HuntMove.Blocked) ObserveRouteDistance();
        if (moved == HuntMove.Blocked)
            return await TryRecoverMaintenanceNavigationAsync(trip, plannedFrom, destination, WithTravelCare(DefenseMovementGuard()),
                "route_blocked", token, blockedWaypoint).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;
        if (detour is not null) return HuntMove.Interrupted;
        var current = await game.ReadServiceWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive) return HuntMove.Interrupted;
        if (!AtMaintenancePoint(current.Position.Point, destination, reach))
            return returning
                ? await TryRecoverMaintenanceNavigationAsync(trip, current, destination, keepWalking, "destination_not_reached", token)
                    .ConfigureAwait(false)
                : HuntMove.Blocked;
        _blocks.Arrived(destination);
        FinishTaxiLeg("maintenance");
        return HuntMove.Arrived;

        async Task<bool> ContinueReturnAsync(HuntWorld next, CancellationToken cancellation)
        {
            if (next.Session != frame.Session || generation != game.WorldGeneration || next.Life != HuntLife.Alive)
            {
                TraceReturn(trip, next, destination, "walk_guard", "world_changed");
                return false;
            }
            if (await keepWalking(next, cancellation).ConfigureAwait(false)) return true;
            TraceReturn(trip, next, destination, "walk_guard", "defense_or_care");
            return false;
        }

        HuntMove InterruptReturn(HuntWorld current, string reason)
        {
            if (returning) TraceReturn(trip, current, destination, "route_check", reason, route: route, started: observedAt);
            return HuntMove.Interrupted;
        }

        Func<HuntWorld, CancellationToken, Task<bool>> WithTravelCare(Func<HuntWorld, CancellationToken, Task<bool>> keepSafe) =>
            !_hasResourceCare ? keepSafe : async (current, cancellation) =>
            {
                if (!await keepSafe(current, cancellation).ConfigureAwait(false)) return false;
                if (!await ShouldPauseMovementForCareAsync(current, cancellation, resourcesOnly: true).ConfigureAwait(false)) return true;
                trip.Progress?.Pause(_clock.GetTimestamp());
                return false;
            };

        void ObserveRouteDistance()
        {
            if (detour is null && trip.Progress?.AdvanceAlongRoute(progress.DistanceRemaining(plannedFrom.Position.Point),
                    _clock.GetTimestamp()) == true)
                trip.RouteFailures = 0;
        }
    }

    private CoordinateRoute? PlanMaintenanceDetour(RoutePosition origin, HuntRoutePoint goal, MaintenanceRouteProgress progress,
        HuntMonsterObstacles obstacles, CancellationToken token)
    {
        var start = origin.Point;
        var heading = Math.Atan2((double)(goal.Y - start.Y), (double)(goal.X - start.X));
        var candidates = from angle in MaintenanceDetourAngles
                         from radius in MaintenanceDetourRadii
                         let direction = heading + angle * Math.PI / 180
                         select start with { X = start.X + radius * (decimal)Math.Cos(direction),
                             Y = start.Y + radius * (decimal)Math.Sin(direction) };
        return navigation!.PlanLocal(origin, candidates.ToArray(), projectGround: true, token, obstacles).OfType<CoordinateRoute>()
            .Where(route => route.MapId == origin.MapId && route.Start == start && route.Waypoints.Count > 0 &&
                RouteFollower.Distance(start, route.Waypoints[^1]) >= MaintenanceProgressDistance &&
                !obstacles.Blocks(route) &&
                progress.DetourPoints.All(point => RouteFollower.Distance(point, route.Waypoints[^1]) > 9))
            .MinBy(route => RouteFollower.Distance(route.Waypoints[^1], goal) + route.Length * .45);
    }

    private async Task<HuntMove> TryRecoverMaintenanceNavigationAsync(MaintenanceTrip trip, HuntWorld frame,
        HuntRoutePoint destination, Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, string reason, CancellationToken token,
        HuntRoutePoint? blockedWaypoint = null)
    {
        if (trip.Phase != MaintenancePhase.Return)
        {
            if (trip.Progress is { RecoveryAttempts: >= OutboundRecoveryLimit }) return HuntMove.Blocked;
            if (_clock.GetUtcNow() < _nextNavigationRecovery)
            {
                trip.RetryAt = _nextNavigationRecovery;
                return HuntMove.Interrupted;
            }
            if (trip.Progress is { } progress) progress.RecoveryAttempts++;
            var attempt = await TryRecoverNavigationAsync(frame, destination, keepMoving, token, blockedWaypoint, ignoreDanger: true)
                .ConfigureAwait(false);
            trip.RetryAt = _nextNavigationRecovery;
            return attempt;
        }

        if (trip.ReturnRecoveryAttempts >= ReturnRecoveryLimit)
            return RetryMaintenanceReturn(trip, frame, destination, reason);

        if (_clock.GetUtcNow() < _nextNavigationRecovery)
        {
            trip.RetryAt = _nextNavigationRecovery;
            return HuntMove.Interrupted;
        }
        trip.ReturnRecoveryAttempts++;
        var moved = await TryRecoverNavigationAsync(frame, destination, keepMoving, token, blockedWaypoint, ignoreDanger: true)
            .ConfigureAwait(false);
        trip.RetryAt = _nextNavigationRecovery;
        return moved == HuntMove.Died ? moved : HuntMove.Interrupted;
    }

    private HuntMove RetryMaintenanceReturn(MaintenanceTrip trip, HuntWorld frame, HuntRoutePoint destination, string reason)
    {
        if (State != HuntState.MaintenanceBlocked)
        {
            SetState(HuntState.MaintenanceBlocked);
            logger.Warn("hunt.maintenance.return_blocked", new Dictionary<string, object?>
            {
                ["mapId"] = frame.Position.MapId, ["reason"] = reason, ["attempts"] = trip.ReturnRecoveryAttempts,
                ["tripId"] = trip.ReturnId, ["lastStage"] = trip.LastReturnStage, ["lastReason"] = trip.LastReturnReason,
                ["noProgressMs"] = trip.Progress is { } progress ? _clock.GetElapsedTime(progress.LastProgress).TotalMilliseconds : null,
                ["startX"] = frame.Position.Point.X, ["startY"] = frame.Position.Point.Y, ["startZ"] = frame.Position.Point.Z,
                ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z
            });
        }
        trip.RetryAt = _clock.GetUtcNow() + ExplorationRetry;
        return HuntMove.Interrupted;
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

    private MerchantStop[] BuildMerchantStops(CleanupNpcBinding? cleanup, bool sell, CleanupNpcBinding? repair,
        CleanupNpcBinding? arrow, bool fromInn)
    {
        var route = settings.CleanupRoute;
        IReadOnlyList<HuntRoutePoint> anchors = settings.Maintenance.City is { } city ? (fromInn ? [] : [city.Flight]) :
            cleanup is not null && route.MapId == cleanup.MapId &&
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

    internal enum MaintenancePhase { Travel, Open, Trade, Close, Verify, AuctionTravel, AuctionTrade, AuctionClose, Return, CityBuff }
    internal sealed record MerchantStop(CleanupNpcBinding Npc, IReadOnlyList<HuntRoutePoint> Anchors, MerchantServices Services);
    private sealed class MaintenanceRouteProgress(MaintenancePhase phase, HuntRoutePoint destination, double remaining, long now)
    {
        internal MaintenancePhase Phase { get; } = phase;
        internal HuntRoutePoint Destination { get; } = destination;
        private double _remaining = remaining;
        private double? _remainingAlongRoute;
        internal long LastProgress { get; private set; } = now;
        internal int RecoveryAttempts;
        internal List<HuntRoutePoint> DetourPoints { get; } = [];

        internal void Pause(long timestamp) => LastProgress = timestamp;

        internal bool Advance(double currentRemaining, long timestamp)
        {
            if (_remaining - currentRemaining < MaintenanceProgressDistance) return false;
            _remaining = currentRemaining;
            LastProgress = timestamp;
            return true;
        }

        internal bool AdvanceAlongRoute(double currentRemaining, long timestamp)
        {
            if (_remainingAlongRoute is null)
            {
                _remainingAlongRoute = currentRemaining;
                return false;
            }
            if (_remainingAlongRoute.Value - currentRemaining < MaintenanceProgressDistance) return false;
            _remainingAlongRoute = currentRemaining;
            LastProgress = timestamp;
            return true;
        }
    }

    private sealed class MaintenanceTrip(HuntRoutePoint resume, MerchantStop[] stops, bool bagsFull, bool lowDurability,
        bool refillArrows)
    {
        internal Guid ReturnId { get; } = Guid.NewGuid();
        internal readonly Dictionary<(string Stage, string Reason), (long Time, int Skipped)> ReturnSamples = new();
        internal string? LastReturnStage, LastReturnReason;
        internal int ReturnStep;
        internal long? ReturnStart;
        internal int ReturnDetours, ReturnCrossings;
        internal bool ReturnTaxi, ComparedReturn;
        internal bool WaitedForReturn;
        internal bool UsedTaxi;
        internal MaintenanceRouteProgress? Progress;
        internal LootQueue Loot { get; } = new();
        internal HuntRoutePoint Resume { get; } = resume;
        internal MerchantStop[] Stops { get; set; } = stops;
        internal CleanupNpcBinding? Auctioneer { get; set; }
        internal bool AuctionChecked;
        internal bool MailboxVisited;
        internal bool BagsFull { get; } = bagsFull;
        internal bool LowDurability { get; set; } = lowDurability;
        internal bool RefillArrows { get; } = refillArrows;
        internal bool RetryingArrows { get; set; }
        internal bool ArrowStockLimitReached { get; set; }
        internal bool RepairUnavailable { get; set; }
        internal MaintenancePhase Phase { get; set; }
        internal bool IsTraveling => Phase is MaintenancePhase.CityBuff or MaintenancePhase.Travel or MaintenancePhase.AuctionTravel or MaintenancePhase.Return;
        internal int StopIndex { get; set; }
        internal int Waypoint { get; set; }
        internal int RouteFailures { get; set; }
        internal int ReturnRecoveryAttempts { get; set; }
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
        internal DateTimeOffset ConfirmationDeadline;
        internal bool RetryAuction;
        internal DateTimeOffset RetryAt { get; set; }
        internal MerchantStop CurrentStop => Stops[StopIndex];
        internal decimal MerchantArrival = MerchantReach;
        internal CityRoute? City;
        internal bool AtReturnStation;
        internal uint ReturnStation;
    }
}
