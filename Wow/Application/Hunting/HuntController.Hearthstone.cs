using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan HearthstoneConfirmationWindow = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan HearthstonePreparationWindow = TimeSpan.FromSeconds(8);
    private const double HearthstonePositionJump = 40;
    private bool _hearthstoneTried;
    private DateTimeOffset? _hearthstonePrepareUntil;
    internal Action? StopAfterBagReturn { get; init; }
    private HearthstoneAttempt? _hearthstoneAttempt;
    private RoutePosition? _hearthstoneResume;
    internal sealed record HearthstoneWork(bool BagsFull, bool NeedsRepair, string? FixedCity);
    private HearthstoneWork? _hearthstoneWork;

    private void ResetHearthstone()
    {
        _hearthstoneTried = false;
        _hearthstonePrepareUntil = null;
        _hearthstoneAttempt = null;
        _hearthstoneResume = null;
        _hearthstoneWork = null;
    }

    private bool HasConfiguredRepairVendor()
    {
        var cleanup = settings.Maintenance.CleanupNpc ?? settings.CleanupRoute.CleanupNpc;
        return settings.Maintenance.RepairNpc is { IsValid: true, CanRepair: true, Position: not null } ||
            cleanup is not null && CleanupMerchant(cleanup.MapId) is { CanRepair: true } ||
            settings.HunterEnabled &&
            settings.Maintenance.ArrowNpc is { IsValid: true, CanRepair: true, SellsGoods: true, Position: not null };
    }

    private async Task<bool> TryStartHearthstoneAsync(HuntWorld frame, bool needsRepair, bool bagsFull,
        HuntRoutePoint resume, CancellationToken token, bool forCityBuff = false)
    {
        var city = settings.Maintenance.City;
        if (city is not null && !settings.Maintenance.UseCityHearthstone) return false;
        if (!needsRepair && !(city is not null && (bagsFull || forCityBuff)))
        {
            ResetHearthstone();
            return false;
        }
        if (_hearthstoneTried || city is null && !HasConfiguredRepairVendor()) return false;

        var result = city is not null ? await maintenance!.TryCityHearthstoneAsync(frame, city, token).ConfigureAwait(false) :
            await maintenance!.TryUseHearthstoneAsync(frame, token).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        if (result == HearthstoneUseResult.Deferred)
        {
            _hearthstonePrepareUntil ??= now + HearthstonePreparationWindow;
            if (now < _hearthstonePrepareUntil)
            {
                _waitingForCriticalSupplies = true;
                SetState(HuntState.HearthstoneReturn);
                return true;
            }
        }

        _hearthstonePrepareUntil = null;
        _hearthstoneTried = true;
        if (result == HearthstoneUseResult.AtBindPoint)
        {
            logger.Info("hunt.maintenance.hearthstone_at_bind_point");
            return false;
        }
        if (result != HearthstoneUseResult.Sent)
        {
            logger.Info("hunt.maintenance.hearthstone_unavailable", new Dictionary<string, object?> { ["result"] = result.ToString() });
            return false;
        }
        PauseLoot();
        ResetEngagement();
        _hearthstoneAttempt = new(frame.Position, new(frame.Position.MapId, resume, frame.Position.CapturedAt),
            frame.Position, now + HearthstoneConfirmationWindow);
        if (!forCityBuff) _hearthstoneWork = new(bagsFull, needsRepair, city?.Key);
        SaveWorkflow();
        SetState(HuntState.HearthstoneReturn);
        logger.Info("hunt.maintenance.hearthstone_requested", new Dictionary<string, object?>
            { ["bagsFull"] = bagsFull, ["needsRepair"] = needsRepair, ["cityBuff"] = forCityBuff });
        return true;
    }

    private async Task<bool> WaitForHearthstoneAsync(HuntWorld frame, CancellationToken token)
    {
        if (_hearthstoneAttempt is not { } attempt) return false;
        var point = frame.Position;
        if (point.CapturedAt > attempt.LastPosition.CapturedAt)
        {
            var returned = point.MapId != attempt.Origin.MapId ||
                PathRecordingBuffer.Distance(point.Point, attempt.LastPosition.Point) >= HearthstonePositionJump &&
                PathRecordingBuffer.Distance(point.Point, attempt.Origin.Point) >= HearthstonePositionJump;
            if (returned)
            {
                if (_hearthstoneWork is { BagsFull: true } && settings.Maintenance.StopAfterBagHearthstone &&
                    StopAfterBagReturn is { } stop)
                {
                    logger.Info("hunt.maintenance.bag_hearthstone_stop",
                        new Dictionary<string, object?> { ["mapId"] = point.MapId });
                    stop();
                    return true;
                }
                _hearthstoneResume = attempt.Resume;
                _hearthstoneAttempt = null;
                _nextSupplyCheck = default;
                SaveWorkflow();
                logger.Info("hunt.maintenance.hearthstone_confirmed",
                    new Dictionary<string, object?> { ["mapId"] = point.MapId });
                return false;
            }
            _hearthstoneAttempt = attempt with { LastPosition = point };
        }

        if (_clock.GetUtcNow() >= attempt.Deadline)
            logger.Warn("hunt.maintenance.hearthstone_unconfirmed");
        else if (await ShouldDefendAsync(frame, Guid.Empty, token).ConfigureAwait(false))
            logger.Info("hunt.maintenance.hearthstone_defense");
        else
        {
            SetState(HuntState.HearthstoneReturn);
            return true;
        }

        _hearthstoneAttempt = null;
        _hearthstoneWork = null;
        _nextSupplyCheck = default;
        return false;
    }

    internal sealed record HearthstoneAttempt(RoutePosition Origin, RoutePosition Resume, RoutePosition LastPosition, DateTimeOffset Deadline);
}
