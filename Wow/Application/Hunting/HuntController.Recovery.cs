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
        ResetPetSummon();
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
        var route = navigation?.PlanStart(frame.Position, corpse.Point, token);
        if (route is null || route.Waypoints.Count == 0)
        {
            logger.Warn("hunt.corpse.path_unavailable", new Dictionary<string, object?> { ["mapId"] = corpse.MapId });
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
        await MoveAsync(current, route.ToWalkRequest(), (world, _) => Task.FromResult(IsRecoveringCorpse(world)), token)
            .ConfigureAwait(false);

        bool IsRecoveringCorpse(HuntWorld world) => world is { Life: HuntLife.Ghost, Corpse: { } target } &&
            target.MapId == corpse.MapId && target.Point == corpse.Point;
    }

    private async Task ResumeAfterReviveAsync(HuntWorld frame, CancellationToken token)
    {
        var route = settings.ReviveRoute;
        var onMap = (route.MapId ?? frame.Position.MapId) == frame.Position.MapId;
        if (route.Points.Count > 0 && (!IsFreeHunt || onMap))
        {
            SetState(HuntState.ReviveReturn);
            if (!onMap) return;
            var request = SinglePoint(frame, route.Points[_revivePoint], settings.PathReachDistance);
            if (await MoveAsync(frame, request, DefenseMovementGuard(), token).ConfigureAwait(false) != HuntMove.Arrived) return;
            if (++_revivePoint < route.Points.Count) return;
        }
        else if (_home is not null && _homeMap == frame.Position.MapId &&
            await ReturnHomeAsync(frame, (double)settings.PathReachDistance, token).ConfigureAwait(false)) return;

        _recoveryState = null;
        _pathPoint = null;
        _direction = 1;
        _patrolFinished = false;
        if (!IsFreeHunt) SetHome(frame);
        SetState(HuntState.Acquire);
    }
}
