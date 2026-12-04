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
    }

    private void ObserveEngagementProgress(HuntWorld frame)
    {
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

    private async Task<bool> RecoverStalledEngagementAsync(HuntWorld frame, bool selected, CancellationToken token)
    {
        var now = _clock.GetUtcNow();
        if (now - _engagementProgressAt < EngagementProgressLimit) return false;
        var defending = selected && frame.Target.Defending;
        var alternativeThreat = false;
        NearbyMonster? original = null;
        if (!selected || defending && _retriedEngagement)
        {
            var nearby = await game.ReadMonstersAsync(token).ConfigureAwait(false);
            if (nearby.Session != frame.Session) return false;
            if (!selected)
            {
                original = nearby.Units.FirstOrDefault(unit => unit.Id == _engaged);
                defending = original is not null && frame.IsDefenseTarget(original);
            }
            alternativeThreat = nearby.Units.Any(unit => unit.Id != _engaged && frame.IsDefenseTarget(unit) && IsSelectable(frame, unit));
        }
        if (!_retriedEngagement)
        {
            _retriedEngagement = true;
            _engagementProgressAt = now;
            logger.Warn("hunt.combat.stall_retry", new Dictionary<string, object?> { ["targetId"] = _engaged });
            if (original is not null && !frame.Target.Defending)
                await SelectEnemyAsync(frame, token).ConfigureAwait(false);
            return false;
        }

        logger.Warn("hunt.combat.stall_released", new Dictionary<string, object?>
            { ["targetId"] = _engaged, ["defending"] = defending });
        if (defending && !alternativeThreat) ResetEngagement();
        else Exclude(_engaged);
        return true;
    }
}
