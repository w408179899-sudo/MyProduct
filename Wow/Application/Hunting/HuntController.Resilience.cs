using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan ReleaseBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RecoveryBackoff = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan EngagementProgressLimit = TimeSpan.FromSeconds(12);
    private bool _inputReleasePending;
    private string? _failedOperation;
    private DateTimeOffset _nextTickRecovery;
    private DateTimeOffset _nextRecoveryLog;
    private DateTimeOffset _nextReleaseLog;
    private DateTimeOffset _nextEngagementScan;
    private DateTimeOffset _engagementProgressAt;
    private long _previousEngagedHealth;
    private double _closestEngagedDistance;
    private bool _retriedEngagement;

    internal async Task TickAsync(CancellationToken token)
    {
        var now = _clock.GetUtcNow();
        if (now < _nextTickRecovery) return;
        if (_inputReleasePending && !await ConfirmInputReleaseAsync(token).ConfigureAwait(false)) return;
        try
        {
            await TickCoreAsync(token).ConfigureAwait(false);
            if (_failedOperation is { } recovered)
            {
                logger.Info("hunt.snapshot.resumed", new Dictionary<string, object?> { ["operation"] = recovered });
                _failedOperation = null;
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is (TimeoutException or IOException or HuntInputReleaseException or OperationCanceledException))
        {
            var read = error as HuntSnapshotTimeoutException;
            var operation = read?.Channel ?? error.GetType().Name;
            if (_failedOperation != operation || now >= _nextRecoveryLog)
            {
                logger.Warn("hunt.operation.deferred", new Dictionary<string, object?>
                {
                    ["state"] = State, ["operation"] = operation, ["channel"] = read?.Channel,
                    ["targetId"] = read is { Subject: var id } && id != Guid.Empty ? id : _engaged,
                    ["lastReadAt"] = read?.LastRead, ["sessionAvailable"] = read?.SessionAvailable, ["processId"] = _scope?.ProcessId,
                    ["elapsedMs"] = (_clock.GetUtcNow() - now).TotalMilliseconds, ["reason"] = error.Message
                });
                _nextRecoveryLog = _clock.GetUtcNow().AddSeconds(10);
            }
            if (_failedOperation != operation || error is HuntInputReleaseException)
                await RecoverInputAsync(token).ConfigureAwait(false);
            else
                _nextTickRecovery = _clock.GetUtcNow() + RecoveryBackoff;
            _failedOperation = operation;
        }
    }

    private async Task RecoverInputAsync(CancellationToken token)
    {
        _inputReleasePending = true;
        await ConfirmInputReleaseAsync(token).ConfigureAwait(false);
    }

    private async Task<bool> ConfirmInputReleaseAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ReleaseBudget);
        try
        {
            await game.ReleaseAsync(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            _inputReleasePending = false;
            return true;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is (InvalidOperationException or IOException or TimeoutException or OperationCanceledException))
        {
            var now = _clock.GetUtcNow();
            _nextTickRecovery = now + RecoveryBackoff;
            if (now >= _nextReleaseLog)
            {
                logger.Warn("hunt.input.release_unconfirmed", new Dictionary<string, object?>
                {
                    ["state"] = State, ["reason"] = error.Message
                });
                _nextReleaseLog = now.AddSeconds(10);
            }
            return false;
        }
    }

    private void StartEngagementProgress(HuntWorld frame)
    {
        _engagementProgressAt = _clock.GetUtcNow();
        _previousEngagedHealth = frame.Target.Health;
        _closestEngagedDistance = EngagedDistance(frame);
        _retriedEngagement = false;
        _nextEngagementScan = default;
    }

    private void ObserveEngagementProgress(HuntWorld frame)
    {
        _nextEngagementScan = default;
        var health = frame.Target.Health;
        var distance = EngagedDistance(frame);
        if (health < _previousEngagedHealth || distance < _closestEngagedDistance - 0.5)
        {
            _closestEngagedDistance = distance;
            _engagementProgressAt = _clock.GetUtcNow();
            _retriedEngagement = false;
        }
        _previousEngagedHealth = health;
    }

    private static double EngagedDistance(HuntWorld frame) => frame.Target.Position is { } point
        ? PathRecordingBuffer.Distance(frame.Position.Point, point) : double.PositiveInfinity;

    private async Task<bool> RecoverLostEngagementAsync(HuntWorld frame, HuntLoot? original, CancellationToken token)
    {
        HuntMonsters? nearby = null;
        var now = _clock.GetUtcNow();
        if (now >= _nextEngagementScan)
        {
            _nextEngagementScan = now + MovingScanInterval;
            nearby = await game.TryReadCurrentMonstersAsync(token).ConfigureAwait(false);
            if (nearby?.Session != frame.Session) nearby = null;
        }

        if (original is { TargetAlive: false, Selected: var selected } && selected == Guid.Empty && frame.Target.Id == Guid.Empty &&
            nearby is { Complete: true } && !nearby.Units.Any(unit => unit.Id == _engaged) &&
            !nearby.Contacts.Any(contact => contact.Id == _engaged))
        {
            logger.Info("hunt.combat.target_missing", new Dictionary<string, object?> { ["targetId"] = _engaged });
            ResetEngagement();
            return false;
        }

        if (await RecoverStalledEngagementAsync(frame, token, selected: false, nearby).ConfigureAwait(false)) return false;
        if (nearby is not null && GetVerifiedEngagedTarget(nearby) is { } target)
            await TryReacquireEngagedTargetAsync(frame, target, token).ConfigureAwait(false);
        return true;
    }

    private NearbyMonster? GetVerifiedEngagedTarget(HuntMonsters snapshot) => snapshot.UnverifiedIds.Contains(_engaged)
        ? null : snapshot.Units.FirstOrDefault(unit => unit.Id == _engaged);

    private async Task TryReacquireEngagedTargetAsync(HuntWorld frame, NearbyMonster target, CancellationToken token)
    {
        if (!CanReacquire(frame, target) || target.Position is not { } aim) return;
        var faced = await game.FaceAsync(frame, aim, (next, _) => Task.FromResult(CanReacquire(next, target)), token)
            .ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived) return;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        var snapshot = await game.TryReadCurrentMonstersAsync(token).ConfigureAwait(false);
        if (snapshot?.Session == frame.Session && GetVerifiedEngagedTarget(snapshot) is { } latest &&
            CanReacquire(current, latest) && PathRecordingBuffer.Distance(aim, latest.Position!.Value) < 3 &&
            await SelectEnemyAsync(current, token).ConfigureAwait(false))
            logger.Info("hunt.combat.reacquire_requested", new Dictionary<string, object?> { ["targetId"] = _engaged });

        bool CanReacquire(HuntWorld current, NearbyMonster unit) => current.Session == frame.Session && current.Life == HuntLife.Alive &&
            current.Target.Id != _engaged && !current.Target.Defending && IsSelectable(current, unit, allowBelowLevel: _engagedClearingAggressor) &&
            InAcquireRange(current, unit.Position!.Value) && game.IsDirectMovementClear(current.Position, unit.Position.Value);
    }

    private async Task<bool> RecoverStalledEngagementAsync(HuntWorld frame, CancellationToken token,
        bool selected = true, HuntMonsters? nearby = null)
    {
        var now = _clock.GetUtcNow();
        if (now - _engagementProgressAt < EngagementProgressLimit) return false;
        var defending = selected && frame.Target.Defending;
        var alternativeThreat = false;
        if (selected && defending && _retriedEngagement)
            nearby = await game.TryReadCurrentMonstersAsync(token).ConfigureAwait(false);
        if (nearby is not null && nearby.Session == frame.Session)
        {
            if (!selected) defending = GetVerifiedEngagedTarget(nearby) is { } original && frame.IsDefenseTarget(original);
            alternativeThreat = nearby.VerifiedUnits.Any(unit => unit.Id != _engaged &&
                frame.IsDefenseTarget(unit) && IsSelectable(frame, unit));
        }
        if (!_retriedEngagement)
        {
            _retriedEngagement = true;
            _engagementProgressAt = now;
            logger.Warn("hunt.combat.stall_retry", new Dictionary<string, object?> { ["targetId"] = _engaged });
            return false;
        }

        logger.Warn("hunt.combat.stall_released", new Dictionary<string, object?>
            { ["targetId"] = _engaged, ["defending"] = defending });
        if (defending)
        {
            _stalledAttacker = alternativeThreat ? _engaged : Guid.Empty;
            ResetEngagement();
        }
        else Exclude(_engaged);
        return true;
    }
}
