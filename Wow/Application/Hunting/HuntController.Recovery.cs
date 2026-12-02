using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan ReviveRetry = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(600);
    // Defense can temporarily change State after resurrection while the return route is pending.
    private HuntState? _recoveryState;
    private DateTimeOffset _nextReviveInput;
    private DateTimeOffset _nextCorpsePlan;
    private int _revivePoint;

    private async Task TickCorpseRecoveryAsync(HuntWorld frame, CancellationToken token)
    {
        var phase = HuntState.ReleaseSpirit;
        RoutePosition? corpse = null;
        if (frame.Life == HuntLife.Ghost)
        {
            if (frame.Corpse is { } target && target.MapId == frame.Position.MapId)
            {
                corpse = target;
                phase = frame.IsNearCorpse(target)
                    ? HuntState.ReclaimCorpse : HuntState.ReachCorpse;
            }
            else
            {
                // The corpse can disappear before the live character update arrives.
                phase = _recoveryState == HuntState.ReclaimCorpse ? HuntState.ReclaimCorpse : HuntState.ReachCorpse;
            }
        }

        if (_recoveryState is null or HuntState.ReviveReturn ||
            phase == HuntState.ReleaseSpirit && _recoveryState != phase)
            await BeginRecoveryAsync(token, phase).ConfigureAwait(false);
        else if (_recoveryState != phase)
        {
            _recoveryState = phase;
            _nextReviveInput = default;
            _nextCorpsePlan = default;
            SetState(phase);
        }

        switch (phase)
        {
            case HuntState.ReleaseSpirit:
                await ReviveInputAsync(frame, HuntInput.ReleaseSpirit, token).ConfigureAwait(false);
                break;
            case HuntState.ReachCorpse when corpse is not null:
                await ReachCorpseAsync(frame, corpse, token).ConfigureAwait(false);
                break;
            case HuntState.ReclaimCorpse when corpse is not null:
                await ReviveInputAsync(frame, HuntInput.ReclaimCorpse, token).ConfigureAwait(false);
                break;
        }
    }

    private async Task BeginRecoveryAsync(CancellationToken token, HuntState phase = HuntState.ReleaseSpirit)
    {
        _returnAfterFight = false;
        ResetPetRecovery();
        ResetEngagement();
        ClearLoot();
        SetState(phase);
        await game.ReleaseAsync(token).ConfigureAwait(false);
        _recoveryState = phase;
        _revivePoint = 0;
        _nextReviveInput = _clock.GetUtcNow() + ReleaseDelay;
        _nextCorpsePlan = default;
        logger.Info("hunt.death.observed");
    }

    private async Task ReviveInputAsync(HuntWorld frame, HuntInput action, CancellationToken token)
    {
        if (_clock.GetUtcNow() < _nextReviveInput) return;
        _nextReviveInput = _clock.GetUtcNow() + ReviveRetry;
        if (await game.TryInputAsync(frame, action, token).ConfigureAwait(false))
            logger.Info(action == HuntInput.ReleaseSpirit ? "hunt.spirit.request" : "hunt.revive.request");
    }

    private async Task ReachCorpseAsync(HuntWorld frame, RoutePosition corpse, CancellationToken token)
    {
        if (_clock.GetUtcNow() < _nextCorpsePlan) return;
        _nextCorpsePlan = _clock.GetUtcNow() + ReviveRetry;
        var route = navigation?.PlanNear(frame.Position, corpse.Point, HuntWorld.CorpseReach, token);
        if (route is null || route.Waypoints.Count == 0)
        {
            logger.Warn("hunt.corpse.path_unavailable", new Dictionary<string, object?> { ["mapId"] = corpse.MapId });
            await TryRecoverNavigationAsync(frame, corpse.Point, KeepRecoveringAsync, token).ConfigureAwait(false);
            return;
        }

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || !IsRecoveringCorpse(current) ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5) return;
        logger.Info("hunt.corpse.path_planned", new Dictionary<string, object?>
        {
            ["mapId"] = route.MapId,
            ["waypointCount"] = route.Waypoints.Count,
            ["length"] = route.Length
        });
        if (await MoveAsync(current, route.ToWalkRequest(), KeepRecoveringAsync, token).ConfigureAwait(false) == HuntMove.Blocked)
            await TryRecoverNavigationAsync(current, corpse.Point, KeepRecoveringAsync, token).ConfigureAwait(false);

        bool IsRecoveringCorpse(HuntWorld world) => world is { Life: HuntLife.Ghost, Corpse: { } target } &&
            target.MapId == corpse.MapId && target.Point == corpse.Point;
        Task<bool> KeepRecoveringAsync(HuntWorld world, CancellationToken _) => Task.FromResult(IsRecoveringCorpse(world));
    }

    private async Task<bool> TryInterceptReviveReturnAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token)
    {
        if (await TryFinishSelectionAsync(frame, token).ConfigureAwait(false)) return true;
        if (IsFreeHunt)
        {
            SkipStalledFreeTarget(frame);
            var started = _clock.GetTimestamp();
            if (FindFreeTravelTarget(frame, nearby, token) is not { } target) return false;
            await StartFreeTargetAsync(frame, target, defense: false, started, token).ConfigureAwait(false);
        }
        else
        {
            if (Nominate(frame, nearby) is not { } target) return false;
            await ApproachCandidateAsync(frame, target, defense: false, token).ConfigureAwait(false);
        }
        return true;
    }

    private async Task ResumeAfterReviveAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token)
    {
        var route = settings.ReviveRoute;
        var onMap = (route.MapId ?? frame.Position.MapId) == frame.Position.MapId;
        if (route.Points.Count > 0 && (!IsFreeHunt || onMap))
        {
            if (onMap && await TryInterceptReviveReturnAsync(frame, nearby, token).ConfigureAwait(false)) return;
            SetState(HuntState.ReviveReturn);
            if (!onMap) return;
            var request = SinglePoint(frame, route.Points[_revivePoint], settings.PathReachDistance);
            var keepMoving = HuntTravelMovementGuard();
            var moved = await MoveAsync(frame, request, keepMoving, token).ConfigureAwait(false);
            if (moved == HuntMove.Blocked)
                moved = await TryRecoverNavigationAsync(frame, route.Points[_revivePoint], keepMoving, token).ConfigureAwait(false);
            if (moved is not (HuntMove.Arrived or HuntMove.Blocked)) return;
            if (++_revivePoint < route.Points.Count) return;
        }
        else if (_home is { } home && _homeMap == frame.Position.MapId &&
            NeedsHomeReturn(frame, home, (double)settings.PathReachDistance))
        {
            if (await TryInterceptReviveReturnAsync(frame, nearby, token).ConfigureAwait(false) ||
                await ReturnHomeAsync(frame, (double)settings.PathReachDistance, token, searchWhileMoving: true).ConfigureAwait(false)) return;
        }

        _recoveryState = null;
        _pathPoint = null;
        _direction = 1;
        _patrolFinished = false;
        if (!IsFreeHunt) SetHome(frame);
        SetState(HuntState.Acquire);
    }
}
