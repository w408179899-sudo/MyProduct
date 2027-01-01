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
    private volatile string _stepStage = "start";
    private string? _failedStage;
    private long? _failedReadId;
    private DateTimeOffset _failureStarted;
    private DateTimeOffset _nextStepReport;
    private int _failureCount;
    private int _releaseFailures;
    private long _stepId;
    private bool _stepCompleted;

    private Dictionary<string, object?> StepFields() => new()
    {
        ["stepId"] = _stepId, ["state"] = State, ["stage"] = _stepStage,
        ["startupStage"] = _startupStage, ["processId"] = _scope?.ProcessId,
        ["mapId"] = _scope?.Map, ["targetId"] = _engaged, ["candidateId"] = _nominated,
        ["maintenancePhase"] = _maintenanceTrip?.Phase.ToString(),
        ["lootPhase"] = _huntLoot.Active?.Phase.ToString(),
        ["releasePending"] = _inputReleasePending
    };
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
        var id = ++_stepId;
        _stepStage = "begin";
        _stepCompleted = false;
        var now = _clock.GetUtcNow();
        try
        {
            await RunWatchedStepAsync(id, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var fields = StepFields();
            fields["elapsedMs"] = (_clock.GetUtcNow() - now).TotalMilliseconds;
            fields["errorType"] = error.GetType().Name;
            if (error is OperationCanceledException && token.IsCancellationRequested)
                logger.Info("hunt.step.cancelled", fields);
            else
            {
                fields["reason"] = error.Message;
                logger.Warn("hunt.step.interrupted", fields);
            }
            throw;
        }
        finally
        {
            if (_openingRejected) ResetEngagement();
        }

        // Report only after workflow persistence and the session's step wrapper have returned.
        if (!_stepCompleted) return;
        var finished = _clock.GetUtcNow();
        if (_nextStepReport == default) _nextStepReport = now.AddSeconds(30);
        if (finished >= _nextStepReport || finished - now >= TimeSpan.FromSeconds(3))
        {
            var fields = StepFields();
            fields["elapsedMs"] = (finished - now).TotalMilliseconds;
            logger.Info("hunt.step.completed", fields);
            _nextStepReport = finished.AddSeconds(30);
        }
    }

    private async Task RunWatchedStepAsync(long id, CancellationToken token)
    {
        var started = Environment.TickCount64;
        // The tick may block synchronously. Only inspect the stage marker from the timer thread.
        await using var watch = new System.Threading.Timer(_ =>
        {
            try
            {
                logger.Warn("hunt.step.waiting", new Dictionary<string, object?>
                {
                    ["stepId"] = id, ["stage"] = _stepStage,
                    ["elapsedMs"] = Environment.TickCount64 - started,
                    ["cancellationRequested"] = token.IsCancellationRequested
                });
            }
            catch (Exception) { /* Diagnostics must not terminate the worker on a timer thread. */ }
        }, null, 3000, 30000);
        await game.RunStepAsync(TickWithRecoveryAsync, token).ConfigureAwait(false);
    }

    private async Task TickWithRecoveryAsync(CancellationToken token)
    {
        if (!_restedLastTick) actions?.Breaks.Pause();
        _restedLastTick = false;
        var now = _clock.GetUtcNow();
        if (now < _nextTickRecovery) return;
        if (_inputReleasePending)
        {
            TrackStartup("input_release");
            if (!await ConfirmInputReleaseAsync(token).ConfigureAwait(false)) return;
        }
        try
        {
            await TickCoreAsync(token).ConfigureAwait(false);
            ReportStartupWait();
            if (_failedOperation is { } recovered)
            {
                var fields = StepFields();
                fields["operation"] = recovered;
                fields["failedStage"] = _failedStage;
                fields["readId"] = _failedReadId;
                fields["failureCount"] = _failureCount;
                fields["elapsedMs"] = (_clock.GetUtcNow() - _failureStarted).TotalMilliseconds;
                logger.Info("hunt.snapshot.resumed", fields);
                _failureCount = 0;
                _failedOperation = null;
            }
            _stepCompleted = true;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is (TimeoutException or IOException or HuntInputReleaseException or OperationCanceledException))
        {
            var read = error as HuntSnapshotTimeoutException;
            // Include the failed read itself in the pause, not just the recovery backoff.
            // Travel loot keeps its separate best-effort deadline.
            if (read is not null && _huntLoot.Active is { } loot && TravelLoot is null)
            {
                loot.Pause(loot.Since is { } since && since > now ? since : now);
                if (_failedOperation != read.Channel || now >= _nextRecoveryLog)
                    logger.Info("hunt.loot.snapshot_paused", new Dictionary<string, object?>
                    {
                        ["target"] = loot.Target, ["phase"] = loot.Phase.ToString(),
                        ["submitted"] = loot.WasSubmitted, ["channel"] = read.Channel
                    });
            }
            if (read is not null) progressMonitor?.ObserveReadTimeout(read.Channel);
            reportActivity?.Invoke(read?.Channel switch
            {
                null => "尝试恢复",
                "hunt.world" => "读取世界",
                "hunt.monsters" => "读取周围怪物",
                "inventory.discard_prices" or "inventory.discard_candidates" => "检查背包",
                _ => "等待数据"
            });
            if (read is { MissingInitialWorldObjects: true } && workflows is not null &&
                _maintenanceTrip is null && _pointTaxi?.Snapshot is null && _hearthstoneAttempt is null)
            {
                await RecoverInputAsync(token).ConfigureAwait(false);
                throw;
            }
            var operation = read?.Channel ?? error.GetType().Name;
            if (_failureCount++ == 0) _failureStarted = now;
            _failedStage = _stepStage;
            _failedReadId = read?.ReadId;
            if (_failedOperation != operation || now >= _nextRecoveryLog)
            {
                logger.Warn("hunt.operation.deferred", new Dictionary<string, object?>
                {
                    ["state"] = State, ["operation"] = operation, ["channel"] = read?.Channel,
                    ["stepId"] = _stepId, ["stage"] = _stepStage, ["failureCount"] = _failureCount, ["readId"] = read?.ReadId,
                    ["failureElapsedMs"] = (_clock.GetUtcNow() - _failureStarted).TotalMilliseconds,
                    ["errorType"] = error.GetType().Name, ["mapId"] = _scope?.Map,
                    ["maintenancePhase"] = _maintenanceTrip?.Phase.ToString(),
                    ["startupStage"] = _startupStage,
                    ["targetId"] = read is { Subject: var id } && id != Guid.Empty ? id : _engaged,
                    ["processId"] = _scope?.ProcessId,
                    ["elapsedMs"] = (_clock.GetUtcNow() - now).TotalMilliseconds, ["reason"] = error.Message
                });
                _nextRecoveryLog = _clock.GetUtcNow().AddSeconds(10);
            }
            if (read is not null || _failedOperation != operation || error is HuntInputReleaseException)
                await RecoverInputAsync(token).ConfigureAwait(false);
            else
                _nextTickRecovery = _clock.GetUtcNow() + RecoveryBackoff;
            _failedOperation = operation;
        }
        finally { SaveWorkflow(); }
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
            if (_releaseFailures > 0)
            {
                var fields = StepFields();
                fields["failureCount"] = _releaseFailures;
                logger.Info("hunt.input.release_recovered", fields);
                _releaseFailures = 0;
            }
            return true;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is (InvalidOperationException or IOException or TimeoutException or OperationCanceledException))
        {
            var now = _clock.GetUtcNow();
            _nextTickRecovery = now + RecoveryBackoff;
            _releaseFailures++;
            if (now >= _nextReleaseLog)
            {
                logger.Warn("hunt.input.release_unconfirmed", new Dictionary<string, object?>
                {
                    ["state"] = State, ["reason"] = error.Message, ["stepId"] = _stepId,
                    ["errorType"] = error.GetType().Name, ["failureCount"] = _releaseFailures,
                    ["budgetMs"] = ReleaseBudget.TotalMilliseconds, ["retryMs"] = RecoveryBackoff.TotalMilliseconds
                });
                _nextReleaseLog = now.AddSeconds(10);
            }
            return false;
        }
    }

    private double _bestDetourRemaining;

    private void ObserveDetourProgress(double remaining)
    {
        if (remaining >= _bestDetourRemaining - .5) return;
        if (double.IsFinite(_bestDetourRemaining))
        {
            _engagementProgressAt = _clock.GetUtcNow();
            _retriedEngagement = false;
        }
        _bestDetourRemaining = remaining;
    }

    private void StartEngagementProgress(HuntWorld frame)
    {
        _bestDetourRemaining = double.PositiveInfinity;
        _lastAttackSight = null;
        _engagementProgressAt = _clock.GetUtcNow();
        _previousEngagedHealth = frame.Target.Health;
        _closestEngagedDistance = EngagedDistance(frame);
        _retriedEngagement = false;
        _nextEngagementScan = default;
    }

    private void ObserveEngagementProgress(HuntWorld frame, AttackSight? sight)
    {
        _nextEngagementScan = default;
        var health = frame.Target.Health;
        var distance = EngagedDistance(frame);
        if (sight == AttackSight.Clear) _bestDetourRemaining = double.PositiveInfinity;
        // Pet damage must not keep a blocked or unavailable firing position alive.
        if ((sight == AttackSight.Clear && health < _previousEngagedHealth) || distance < _closestEngagedDistance - 0.5)
        {
            _closestEngagedDistance = distance;
            _engagementProgressAt = _clock.GetUtcNow();
            _retriedEngagement = false;
        }
        _previousEngagedHealth = health;
    }

    private static double EngagedDistance(HuntWorld frame) => frame.Target.Position is { } point
        ? PathRecordingBuffer.Distance(frame.Position.Point, point) : double.PositiveInfinity;

    private async Task<bool> RecoverLostEngagementAsync(HuntWorld frame, HuntEngagement? original, CancellationToken token)
    {
        HuntMonsters? nearby = null;
        var now = _clock.GetUtcNow();
        if (now >= _nextEngagementScan)
        {
            _nextEngagementScan = now + MovingScanInterval;
            nearby = await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
            if (nearby?.Session != frame.Session) nearby = null;
        }

        if (original is { TargetAlive: false, Selected: var selected } && selected == Guid.Empty && frame.Target.Id == Guid.Empty &&
            nearby is not null && !nearby.Units.Any(unit => unit.Id == _engaged) &&
            !nearby.Contacts.Any(contact => contact.Id == _engaged))
        {
            logger.Info("hunt.combat.target_missing", new Dictionary<string, object?> { ["targetId"] = _engaged });
            learning?.End("target_missing");
            ResetEngagement();
            return false;
        }

        if (await RecoverStalledEngagementAsync(frame, token, selected: false, nearby).ConfigureAwait(false)) return false;
        if (nearby is not null && GetEngagedTarget(nearby) is { } target)
            await TryReacquireEngagedTargetAsync(frame, target, token).ConfigureAwait(false);
        return true;
    }

    private NearbyMonster? GetEngagedTarget(HuntMonsters snapshot) => snapshot.Units.FirstOrDefault(unit => unit.Id == _engaged);

    private async Task TryReacquireEngagedTargetAsync(HuntWorld frame, NearbyMonster target, CancellationToken token)
    {
        if (!CanReacquire(frame, target) || target.Position is not { } aim) return;
        var lastScan = _clock.GetTimestamp();
        var faced = await FaceMonsterAsync(frame, aim, TrackAsync, token, () => target.Position!.Value).ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived) return;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        var snapshot = await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
        if (snapshot?.Session == frame.Session && GetEngagedTarget(snapshot) is { } latest &&
            CanReacquire(current, latest) && PathRecordingBuffer.Distance(aim, latest.Position!.Value) < 3 &&
            await SelectEnemyAsync(current, token, candidate: _engaged).ConfigureAwait(false))
            logger.Info("hunt.combat.reacquire_requested", new Dictionary<string, object?> { ["targetId"] = _engaged });

        async Task<bool> TrackAsync(HuntWorld next, CancellationToken ct)
        {
            if (!CanReacquire(next, target)) return false;
            if (_clock.GetElapsedTime(lastScan) < FacingScanInterval) return true;
            var survey = await game.ReadMonstersInSessionAsync(frame.Session, ct).ConfigureAwait(false);
            if (survey?.Session != frame.Session || GetEngagedTarget(survey) is not { } updated ||
                !CanReacquire(next, updated) || PathRecordingBuffer.Distance(aim, updated.Position!.Value) >= 3) return false;
            target = updated;
            lastScan = _clock.GetTimestamp();
            return true;
        }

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
            nearby = await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
        if (nearby is not null && nearby.Session == frame.Session)
        {
            if (!selected) defending = GetEngagedTarget(nearby) is { } original && frame.IsDefenseTarget(original);
            alternativeThreat = nearby.Units.Any(unit => unit.Id != _engaged &&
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
        learning?.End("stalled");
        if (defending)
        {
            _stalledAttacker = alternativeThreat ? _engaged : Guid.Empty;
            ResetEngagement();
        }
        else Exclude(_engaged);
        return true;
    }
}
