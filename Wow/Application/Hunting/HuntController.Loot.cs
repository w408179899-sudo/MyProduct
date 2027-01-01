using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan CorpseUpdateWait = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan CorpseDiscoveryWait = TimeSpan.FromSeconds(2);
    private const double MaxLootDistance = 50;
    private static readonly TimeSpan LootTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LootOpenTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SkinTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SkinFeedbackWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LootWindowTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan MaintenanceLootTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LootPlanLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LootFailureLimit = TimeSpan.FromSeconds(5);
    private readonly LootQueue _huntLoot = new();
    // Keep pre-trip corpses separate unless the full-bag departure already owns the hunt queue.
    private LootQueue? TravelLoot => _maintenanceTrip switch
    {
        { Phase: MaintenancePhase.Travel, BagsFull: true } => _huntLoot,
        { Phase: MaintenancePhase.Travel } trip when trip.Stops.Any(stop =>
            (stop.Services & MerchantServices.Sale) != 0) => trip.Loot,
        { Phase: MaintenancePhase.Return } trip => trip.Loot,
        _ => null
    };
    private LootQueue CurrentLoot => TravelLoot ?? _huntLoot;

    private Task<bool> TryPendingLootAsync(HuntWorld frame, CancellationToken token) =>
        TryPendingLootAsync(frame, _huntLoot, bestEffort: false, token);

    private async Task<bool> TryMaintenanceLootAsync(HuntWorld frame, LootQueue queue, CancellationToken token)
    {
        if (queue.Active is null && queue.Pending.Count == 0 && queue.InterruptedTargets.Count == 0) return false;
        using var deadline = new CancellationTokenSource(MaintenanceLootTimeout, _clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            return await TryPendingLootAsync(frame, queue, bestEffort: true, wait.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is HuntSnapshotTimeoutException || error is OperationCanceledException && deadline.IsCancellationRequested))
        {
            if (queue.Active is { } attempt)
            {
                LogLootEnd(attempt, error is HuntSnapshotTimeoutException ? "snapshot_timeout" : "maintenance_timeout",
                    attempt.Phase == LootPhase.WaitSkin ? "hunt.skin.unconfirmed" : "hunt.loot.unconfirmed");
                if (attempt.WasSubmitted) ScheduleLootInventoryChecks();
                FinishLootAttempt(queue);
            }
            return true;
        }
    }

    private async Task<bool> TryPendingLootAsync(HuntWorld frame, LootQueue queue, bool bestEffort, CancellationToken token,
        HuntMonsters? survey=null)
    {
        // Pet assistance can end between selecting a live enemy and engaging it.
        // Leave fresh corpses queued for distance ordering after combat.
        if (!bestEffort && frame.Target is { Eligible: true, Health: > 0 } && frame.Target.Id != Guid.Empty &&
            queue.Active is null or { Phase: LootPhase.Find, WasSubmitted: false })
        {
            queue.Active?.Pause(_clock.GetUtcNow());
            return false;
        }
        // Reconsider an interrupted walk only before input. A submitted interaction owns its feedback.
        if (!bestEffort && queue.Active is { Paused: true, Phase: LootPhase.Find, WasSubmitted: false } paused &&
            (queue.InterruptedTargets.Count != 0 || queue.Pending.Count != 0))
        {
            queue.Active = null;
            queue.Enqueue(paused.Target, null);
        }
        if (queue.Active is null)
        {
            if (queue.InterruptedTargets.Count != 0)
                await ConfirmKillsAfterDefenseAsync(frame, queue, bestEffort, token).ConfigureAwait(false);
            if (queue.Pending.Count == 0) return false;
            var pending = bestEffort
                ? queue.TakeAt(Math.Max(0, queue.Pending.FindIndex(pending => pending.Target == frame.Target.Id)))
                : await TakeNearestLootAsync(frame, queue, survey, token).ConfigureAwait(false);
            queue.Start(pending);
        }
        var attempt = queue.Active;
        attempt.Resume(_clock.GetUtcNow());
        var loot = await ReadPendingLootAsync(attempt, token).ConfigureAwait(false);
        if (loot is null)
        {
            if (attempt.OpenDeadline is { } outcome)
                LogLootEnd(attempt, "open_timeout", "hunt.loot.open_timeout", budget: LootOpenTimeout, waitOutcome: outcome);
            else
                LogLootEnd(attempt, "no_matching_publication",
                    attempt.Phase == LootPhase.WaitSkin ? "hunt.skin.unconfirmed" : "hunt.loot.unconfirmed");
            // Auto-loot may have changed the bags before its result was observed.
            ScheduleLootInventoryChecks();
            FinishLootAttempt(queue);
            return true;
        }
        if (!await LootAsync(frame, loot, attempt, bestEffort, token).ConfigureAwait(false))
        {
            FinishLootAttempt(queue);
            if (!bestEffort && attempt.Completed && queue.Pending.Count == 0 && queue.InterruptedTargets.Count == 0 &&
                game is IHuntPanels panels)
                await panels.AfterLootAsync(frame, token).ConfigureAwait(false);
        }
        return true;
    }

    private void FinishLootAttempt(LootQueue queue)
    {
        queue.Active = null;
        if (queue == _huntLoot) _bagExpansionLootDeadline = null;
    }

    private async Task ConfirmKillsAfterDefenseAsync(HuntWorld frame, LootQueue queue, bool bestEffort, CancellationToken token)
    {
        while (queue.InterruptedTargets.Count != 0)
        {
            var target = queue.InterruptedTargets.First();
            if (bestEffort) queue.InterruptedTargets.Remove(target);
            var original = await game.ReadEngagementAsync(frame.Session, target, token).ConfigureAwait(false);
            if (!bestEffort) queue.InterruptedTargets.Remove(target);
            if (original?.Session != frame.Session || original.Id != target || original.CorpsePosition is not { } position)
            {
                learning?.FinishDeferred(target, killed: false);
                continue;
            }

            RecordConfirmedKill(target, frame, position);
            if (settings.EnableLoot) queue.Enqueue(target, position);
            _returnAfterFight |= settings.ReturnHomeAfterCombat && settings.Mode == HuntMode.Stationary;
        }
    }

    private async Task<HuntLoot?> ReadPendingLootAsync(LootAttempt attempt, CancellationToken token)
    {
        if (attempt.Phase is not (LootPhase.WaitLoot or LootPhase.WaitSkin))
            return await game.ReadLootAsync(attempt.Target, token).ConfigureAwait(false);
        // A window found already open was observed without an input from this controller.
        if (!attempt.WasSubmitted) return await game.ReadLootAsync(attempt.Target, token).ConfigureAwait(false);
        if (attempt.Phase == LootPhase.WaitSkin || attempt.WindowSeen || attempt.Since is not { } requestedAt)
            return await game.ReadLootConfirmationAsync(attempt.Target, token).ConfigureAwait(false);

        var remaining = LootOpenTimeout - (_clock.GetUtcNow() - requestedAt);
        if (remaining <= TimeSpan.Zero)
        {
            attempt.OpenDeadline = "deadline_before_read";
            return null;
        }

        using var deadline = new CancellationTokenSource(remaining, _clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            var loot = await game.ReadLootConfirmationAsync(attempt.Target, wait.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!deadline.IsCancellationRequested && _clock.GetUtcNow() - requestedAt < LootOpenTimeout) return loot;
            attempt.OpenDeadline = "deadline_after_read";
            return null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            attempt.OpenDeadline = "deadline_during_read";
            return null;
        }
    }

    private async Task<PendingLoot> TakeNearestLootAsync(HuntWorld frame, LootQueue queue, HuntMonsters? survey, CancellationToken token)
    {
        var nearest = 0;
        var bestDistance = double.PositiveInfinity;
        var bestRank = int.MaxValue;
        if (queue.Pending.Count > 1)
        {
            for (var index = 0; index < queue.Pending.Count; index++)
            {
                var entry = queue.Pending[index];
                if (entry.Position is not { } position)
                {
                    // Death can be known before the selected target exposes a corpse position.
                    HuntEngagement? observed;
                    try { observed = await game.ReadEngagementAsync(frame.Session, entry.Target, token).ConfigureAwait(false); }
                    catch (HuntSnapshotTimeoutException error) when (!token.IsCancellationRequested)
                    {
                        logger.Warn("hunt.loot.position_unavailable", new Dictionary<string, object?>
                            { ["target"] = entry.Target, ["channel"] = error.Channel });
                        continue;
                    }
                    if (observed?.Session != frame.Session || observed.Id != entry.Target ||
                        observed.CorpsePosition is not { } point) continue;
                    position = point;
                    queue.Pending[index] = entry with { Position = position };
                }

                var distance = PathRecordingBuffer.Distance(frame.Position.Point, position);
                // Recheck a distant entry against its own loot snapshot before walking to another corpse.
                if (distance > MaxLootDistance) return queue.TakeAt(index);
                var rank = !ClearLootLine(frame.Position, position, token) ? 2 :
                    distance <= (double)HuntLoot.Reach ? 0 : 1;
                if (rank > bestRank || rank == bestRank && distance >= bestDistance) continue;
                bestRank = rank;
                bestDistance = distance;
                nearest = index;
            }
        }
        if (bestRank==1 && queue.Pending.Count>1 && queue.Pending[nearest].Position is { } original &&
            survey is {Incomplete:false,Contacts.Count:0} && survey.Session==frame.Session &&
            _maintenanceTrip==null && _recoveryState==null && frame.PeaceConfirmed &&
            !frame.LocalPets.Any(p=>p.InCombat) && ActiveRespawnZones(frame) is {Length:>0} warnings &&
            HuntMonsterObstacles.ForBreak(survey) is { } current)
        {
            var here=frame.Position.Point;
            var clear=current.WithForecasts(warnings.ToList());
            int alternate=-1;
            double limit=Math.Min(25,bestDistance+5);
            for (int i=0;i<queue.Pending.Count;i++)
            {
                if (i==nearest || queue.Pending[i].Position is not { } other || clear.CoversDanger(other) ||
                    clear.Blocks(here,other) || Math.Abs(here.Z-other.Z)>_monsterAvoidance.FloorTolerance) continue;
                var distance=PathRecordingBuffer.Distance(here,other);
                if (distance>limit || !ClearLootLine(frame.Position,other,token)) continue;
                alternate=i;
                limit=distance;
            }
            if (alternate>=0 && AvoidRespawn(frame,Guid.NewGuid(),"loot","order",original)) nearest=alternate;
        }
        return queue.TakeAt(nearest);
    }

    private void PauseLoot()
    {
        var now = _clock.GetUtcNow();
        _huntLoot.Active?.Pause(now);
        _maintenanceTrip?.Loot.Active?.Pause(now);
    }

    private void ClearLoot()
    {
        _huntLoot.Clear();
        _maintenanceTrip?.Loot.Clear();
        _bagExpansionLootDeadline = null;
    }

    private async Task<bool> LootAsync(HuntWorld frame, HuntLoot loot, LootAttempt attempt, bool bestEffort, CancellationToken token)
    {
        if (loot.Session != frame.Session || loot.Id != attempt.Target || loot.Life != HuntLife.Alive)
        {
            LogLootEnd(attempt, loot.Session != frame.Session ? "session_changed" :
                loot.Id != attempt.Target ? "corpse_changed" : "player_not_alive", snapshot: loot);
            return false;
        }
        SetState(HuntState.Loot);
        var now = _clock.GetUtcNow();
        var elapsed = now - (attempt.Since ??= now);
        var lootTimeout = bestEffort ? MaintenanceLootTimeout : LootTimeout;
        var ownWindow = loot.WindowOpen && loot.OwnWindow;
        if (attempt.StepRequested)
        {
            LogLoot(ownWindow ? "hunt.loot.step_window_still_open" : "hunt.loot.step_window_gone", attempt, loot);
            return false;
        }
        if (attempt.SkinRetry && attempt.Phase == LootPhase.CheckSkin && (ownWindow || loot.Skinning))
            attempt.SetPhase(LootPhase.WaitSkin, now);
        if (attempt.Phase == LootPhase.Find && ownWindow) attempt.SetPhase(LootPhase.WaitLoot, now);
        attempt.WindowSeen |= ownWindow;

        if (attempt.Phase == LootPhase.WaitSkin && loot.Skinning)
        {
            attempt.DefenseInterrupted = false;
            attempt.SkinCastSeen = true;
            if (bestEffort) return WaitForLoot(attempt, loot, elapsed, SkinTimeout, "hunt.skin.unconfirmed");
            attempt.Since = now;
            return true;
        }

        if (ownWindow && attempt.Phase is LootPhase.WaitLoot or LootPhase.WaitSkin)
        {
            if (loot.CanStepAway && await game.TryLootAsync(loot, HuntLootAction.StepAway, token).ConfigureAwait(false))
            {
                logger.Info("hunt.loot.step_requested", new Dictionary<string, object?>
                {
                    ["target"] = attempt.Target, ["itemId"] = loot.Limit!.EntryId,
                    ["carried"] = loot.Limit.Carried, ["maximum"] = loot.Limit.Maximum
                });
                ScheduleLootInventoryChecks();
                attempt.StepRequested = true;
                attempt.WasSubmitted = true;
                return true;
            }
            if (now - (attempt.WindowOpenedAt ??= now) < LootWindowTimeout) return true;
            LogLootEnd(attempt, "window_timeout", "hunt.loot.window_skipped", loot, LootWindowTimeout,
                waitMs: (now - attempt.WindowOpenedAt.Value).TotalMilliseconds);
            return false;
        }

        if (attempt.Phase == LootPhase.WaitSkin)
        {
            if (loot.WindowOpen || loot.Busy)
                return WaitForLoot(attempt, loot, elapsed, SkinTimeout, "hunt.skin.unconfirmed");
            if (attempt.WindowSeen)
            {
                progressMonitor?.Confirmed();
                LogLoot("hunt.skin.confirmed", attempt, loot, "window_closed");
                attempt.Completed = true;
                return false;
            }
            // Only a still-skinnable corpse with no active interaction permits a second input.
            if (!bestEffort && (attempt.DefenseInterrupted || elapsed >= SkinFeedbackWait) &&
                loot.Corpse is { Skinnable: true, Lootable: false } corpse && !loot.TargetAlive)
            {
                if (attempt.SkinRetry)
                {
                    LogLootEnd(attempt, "retry_unconfirmed", "hunt.skin.unconfirmed", loot, SkinFeedbackWait);
                    return false;
                }
                var current = loot.Selected != Guid.Empty && loot.Selected != attempt.Target
                    ? loot.Selected : loot.SoftInteract;
                var index = _huntLoot.Pending.FindIndex(p => p.Target == current);
                LogLoot("hunt.skin.retry_pending", attempt, loot,
                    index >= 0 ? "other_corpse_first" : attempt.DefenseInterrupted ? "defense" : "no_feedback");
                if (index >= 0)
                {
                    var next = _huntLoot.TakeAt(index);
                    _huntLoot.Pending.Add(new(attempt.Target, corpse.Position, SkinRetry: true));
                    _huntLoot.Start(next);
                }
                else attempt.PrepareSkinRetry();
                return true;
            }
            if (!bestEffort && !attempt.SkinCastSeen && elapsed >= SkinFeedbackWait)
                return WaitForLoot(attempt, loot, elapsed, SkinFeedbackWait, "hunt.skin.unconfirmed");
            if (loot.Corpse is { Skinnable: true } or { Lootable: true })
            {
                attempt.SkinResultAt = null;
                return WaitForLoot(attempt, loot, elapsed, SkinTimeout, "hunt.skin.unconfirmed");
            }
            // Auto-loot can consume every result between polls. Allow the result window time to open first.
            if (!attempt.SkinCastSeen || now - (attempt.SkinResultAt ??= now) < CorpseUpdateWait)
                return WaitForLoot(attempt, loot, elapsed, SkinTimeout, "hunt.skin.unconfirmed");
            progressMonitor?.Confirmed();
            LogLoot("hunt.skin.confirmed", attempt, loot,
                loot.Corpse is null ? "cast_seen_corpse_gone" : "cast_seen_flags_cleared");
            attempt.Completed = true;
            return false;
        }

        if (attempt.Phase == LootPhase.WaitLoot)
        {
            if (loot.WindowOpen || loot.Corpse is { Lootable: true })
                return WaitForLoot(attempt, loot, elapsed, lootTimeout, "hunt.loot.unconfirmed");
            if (loot.Corpse is null && !attempt.WindowSeen)
                return WaitForLoot(attempt, loot, elapsed, lootTimeout, "hunt.loot.unconfirmed");

            progressMonitor?.Confirmed();
            LogLoot("hunt.loot.confirmed", attempt, loot, attempt.WindowSeen ? "window_closed" : "loot_flag_cleared");
            ScheduleLootInventoryChecks();
            attempt.SetPhase(LootPhase.CheckSkin, now);
            elapsed = TimeSpan.Zero;
        }

        var action = attempt.Phase == LootPhase.Find && loot.Corpse is { Lootable: true }
            ? HuntLootAction.Loot : HuntLootAction.Skin;
        var timeout = action == HuntLootAction.Loot ? lootTimeout : attempt.SkinRetry ? SkinFeedbackWait : SkinTimeout;
        // Resolve submitted interactions above before considering a new approach.
        if (attempt.SkinRetry && loot.TargetAlive) return false;
        if (SkipDistantCorpse(loot)) return false;
        if (loot.Selected != Guid.Empty && loot.Selected != attempt.Target)
        {
            if (loot.Corpse is not null && frame.Target.Id == loot.Selected && frame.Target.Health == 0 && elapsed < timeout)
                return true;
            LogLootEnd(attempt, "target_changed", "hunt.loot.target_changed", loot);
            return false;
        }

        if (attempt.Phase == LootPhase.CheckSkin && loot.Corpse is null or { Skinnable: false, Lootable: false } &&
            (loot.Corpse is null || elapsed >= CorpseUpdateWait) && !loot.WindowOpen && !loot.Busy)
            attempt.Completed = true;
        if (loot.Corpse is null)
        {
            if (attempt.Phase != LootPhase.Find)
            {
                LogLootEnd(attempt, "corpse_missing", "hunt.skin.skipped", loot);
                return false;
            }
            if (elapsed < CorpseDiscoveryWait) return true;
            LogLootEnd(attempt, "corpse_missing", snapshot: loot, budget: CorpseDiscoveryWait);
            return false;
        }

        if (attempt.Phase == LootPhase.Find && !loot.Corpse.Lootable && !loot.Corpse.Skinnable)
        {
            if (elapsed < CorpseDiscoveryWait) return true;
            LogLootEnd(attempt, "no_loot_or_skin", snapshot: loot, budget: CorpseDiscoveryWait);
            return false;
        }

        if (action == HuntLootAction.Skin &&
            (elapsed < CorpseUpdateWait || loot.Corpse.Lootable || !loot.Corpse.Skinnable))
            return elapsed < CorpseUpdateWait;

        if (elapsed >= timeout)
        {
            LogLootEnd(attempt, attempt.Approaching || !loot.CorpseWithinReach ? "approach_timeout" : "interaction_timeout",
                action == HuntLootAction.Loot ? "hunt.loot.unconfirmed" : "hunt.skin.unconfirmed", loot, timeout);
            return false;
        }
        if (loot.WindowOpen || loot.Busy) return true;

        var position = loot.Corpse.Position;
        var target = attempt.Target;
        var noDefense = DefenseMovementGuard();
        var interruptedForDefense = false;
        var outsideRange = false;
        var clear = ClearLootLine(loot.Position, position, token);
        var approaching = !loot.CorpseWithinReach || !clear;
        attempt.Approaching = approaching;
        var walkingStraight = false;
        var reachedInteractionRange = false;
        var planFailed = false;
        var planTimedOut = false;
        if (approaching)
        {
            if (attempt.FailedFrom is { } origin &&
                (PathRecordingBuffer.Distance(origin, loot.Position.Point) > 1.5 ||
                 PathRecordingBuffer.Distance(attempt.FailedGoal, position) >= .5))
                attempt.ResetFailures();
            if (now < attempt.NextApproach) return true;
            attempt.Faced = false;
            var moved = await ApproachCorpseAsync().ConfigureAwait(false);
            if (outsideRange) return false;
            if (planFailed)
            {
                attempt.PlanFailures++;
                LogLoot("hunt.loot.plan_failed", attempt, loot, planTimedOut ? "plan_timeout" : "no_valid_route");
                if (attempt.PlanFailures >= 2 || _clock.GetUtcNow() - attempt.PlanStarted >= LootFailureLimit)
                {
                    LogLootEnd(attempt, "approach_failed", "hunt.loot.unconfirmed", loot, LootFailureLimit);
                    return false;
                }
            }
            if (walkingStraight && moved == HuntMove.Blocked) attempt.PlanApproach = true;
            if (!interruptedForDefense && !reachedInteractionRange && moved is HuntMove.Blocked or HuntMove.Interrupted)
            {
                if (attempt.NextApproach == default)
                    logger.Info("hunt.loot.approach", new Dictionary<string, object?>
                    {
                        ["target"] = target, ["result"] = moved.ToString(), ["clearLine"] = clear,
                        ["movement"] = walkingStraight ? "straight" : "planned"
                    });
                if (bestEffort)
                {
                    LogLootEnd(attempt, "approach_failed", snapshot: loot);
                    return false;
                }
                attempt.NextApproach = _clock.GetUtcNow() + InputWait;
            }
            return true;
        }
        attempt.ResetFailures();
        attempt.NextApproach = default;
        if (!loot.CanDirectInteraction(action))
        {
            if (attempt.Faced)
            {
                if (bestEffort)
                    LogLootEnd(attempt, "interaction_target_changed",
                        action == HuntLootAction.Skin ? "hunt.skin.skipped" : "hunt.loot.skipped", loot);
                return !bestEffort;
            }
            var faced = await game.FaceAsync(frame, position, KeepCorpseAsync, token).ConfigureAwait(false);
            if (outsideRange) return false;
            attempt.Faced = !interruptedForDefense;
            if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
            return true;
        }

        if (await HasDefenseTargetsAsync(frame, token).ConfigureAwait(false)) return true;
        var priorPhase = attempt.Phase;
        var priorSince = attempt.Since;
        var priorSubmission = attempt.WasSubmitted;
        attempt.SetPhase(action == HuntLootAction.Loot ? LootPhase.WaitLoot : LootPhase.WaitSkin, now);
        attempt.WasSubmitted = true;
        if (await game.TryLootAsync(loot, action, token, current => current.Corpse is { } live &&
            ClearLootLine(current.Position, live.Position, token)).ConfigureAwait(false))
        {
            if (action == HuntLootAction.Loot || !bestEffort) attempt.Since = _clock.GetUtcNow();
            LogLoot(action == HuntLootAction.Loot ? "hunt.loot.request" : "hunt.skin.request", attempt, loot);
        }
        else
        {
            if (bestEffort)
            {
                LogLoot(action == HuntLootAction.Loot ? "hunt.loot.not_sent" : "hunt.skin.not_sent", attempt, loot, submitted: false);
                return false;
            }
            attempt.Phase = priorPhase;
            attempt.Since = priorSince;
            attempt.WasSubmitted = priorSubmission;
        }
        return true;

        async Task<HuntMove> ApproachCorpseAsync()
        {
            if (navigation is null) return HuntMove.Blocked;
            var start = frame with { Position = loot.Position };
            var obstacles = await ReadMovementMonsterObstaclesAsync(start, token).ConfigureAwait(false);
            if (obstacles is null) return HuntMove.Interrupted;
            if (clear && !attempt.PlanApproach && !obstacles.Blocks(start.Position.Point, position))
            {
                walkingStraight = true;
                var guard = GuardMovementAgainstMonsterGroups(start, KeepCorpseAsync,
                    (current, observed) => !observed.Blocks(current.Position.Point, position));
                var request = SinglePoint(start, position, .85m) with { PreciseNavigation = true, SmoothPursuit = settings.SmoothNavigation };
                return await MoveAsync(start, request, guard, token).ConfigureAwait(false);
            }

            var observedAt = _clock.GetTimestamp();
            var avoid = WithBlocks(obstacles);
            var bounded = !bestEffort && action == HuntLootAction.Loot;
            CoordinateRoute? route;
            if (bounded)
            {
                var started = _clock.GetUtcNow();
                attempt.PlanStarted ??= started;
                attempt.FailedFrom = start.Position.Point;
                attempt.FailedGoal = position;
                var left = LootFailureLimit - (started - attempt.PlanStarted.Value);
                if (left <= TimeSpan.Zero)
                {
                    planFailed = planTimedOut = true;
                    return HuntMove.Blocked;
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(left < LootPlanLimit ? left : LootPlanLimit);
                try
                {
                    route = Plan(deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    planFailed = planTimedOut = true;
                    return HuntMove.Blocked;
                }
            }
            else route = Plan(token);
            if (route is null)
            {
                planFailed = bounded;
                return HuntMove.Blocked;
            }
            attempt.ResetFailures();

            var current = await game.ReadServiceWorldAsync(token).ConfigureAwait(false);
            if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
                PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5 ||
                !await KeepCorpseAsync(current, token).ConfigureAwait(false)) return HuntMove.Interrupted;
            var progress = new HuntRouteProgress(WithBlocks);
            var follow = GuardMovementAgainstMonsterGroups(current, KeepCorpseAsync,
                (next, live) => !progress.Blocks(next, live), observedAt);
            LogPlannedPoint(route);
            var walk = route.ToWalkRequest(settings.NavigationReach);
            return await MoveAsync(current, progress.Track(walk with { ReachDistance = Math.Min(.3m, walk.ReachDistance) }),
                follow, token).ConfigureAwait(false);

            CoordinateRoute? Plan(CancellationToken planning)
            {
                var path = navigation.PlanLootApproach(start.Position, position, avoid, AcceptLanding, planning);
                return path is not null && path.MapId == start.Position.MapId && path.Waypoints.Count > 0 &&
                    !avoid.Blocks(path) && AcceptLanding(path.Waypoints[^1]) ? path : null;

                bool AcceptLanding(HuntRoutePoint point) =>
                    PathRecordingBuffer.Distance(point, position) <= (double)HuntLoot.Reach &&
                    ClearLootLine(start.Position with { Point = point }, position, planning);
            }
        }

        bool SkipDistantCorpse(HuntLoot snapshot)
        {
            if (snapshot.Corpse is not { } body ||
                PathRecordingBuffer.Distance(snapshot.Position.Point, body.Position) <= MaxLootDistance) return false;
            LogLootEnd(attempt, "too_far", snapshot: snapshot);
            return true;
        }

        async Task<bool> KeepCorpseAsync(HuntWorld current, CancellationToken cancellation)
        {
            if (!await noDefense(current, cancellation).ConfigureAwait(false))
            {
                interruptedForDefense = true;
                return false;
            }
            if (current.Session != frame.Session) return false;
            var value = await game.ReadCorpseApproachAsync(frame.Session, target, cancellation).ConfigureAwait(false);
            if (value?.Session != frame.Session || value.Id != target ||
                value.Life != HuntLife.Alive || value.Selected != Guid.Empty && value.Selected != target ||
                value.Corpse is not { } corpse ||
                (action == HuntLootAction.Loot ? !corpse.Lootable : corpse.Lootable || !corpse.Skinnable)) return false;
            var distance = PathRecordingBuffer.Distance(value.Position.Point, corpse.Position);
            if (distance > MaxLootDistance)
            {
                outsideRange = true;
                LogLootEnd(attempt, "too_far", approach: value);
            }
            if (outsideRange) return false;
            if (!approaching) return true;
            var withinReach = distance <= (double)HuntLoot.Reach;
            if (!walkingStraight && !withinReach) return true;
            var visible = ClearLootLine(value.Position, corpse.Position, cancellation);
            reachedInteractionRange = withinReach && visible;
            if (reachedInteractionRange) return false;
            return (!walkingStraight || visible) && PathRecordingBuffer.Distance(position, corpse.Position) < .5;
        }
    }

    private bool ClearLootLine(RoutePosition from, HuntRoutePoint corpse, CancellationToken token) =>
        navigation is not null && game.IsDirectMovementClear(from, corpse) &&
        navigation.HasClearShot(from, null, corpse, HuntLoot.CorpseRayHeight, token);

    private void ScheduleLootInventoryChecks()
    {
        _nextAutoEquip = default;
        _nextBagSpaceCheck = default;
        if (_nextSupplyCheck <= _clock.GetUtcNow() + SupplyCheckInterval) _nextSupplyCheck = default;
        _bagExpansionPending = bagExpansion is not null;
    }

    private void LogLootEnd(LootAttempt attempt, string reason, string eventName = "hunt.loot.skipped",
        HuntLoot? snapshot = null, TimeSpan? budget = null, string? waitOutcome = null, double? waitMs = null,
        HuntCorpseApproach? approach = null)
    {
        var fields = LootFields(attempt, snapshot);
        if (approach?.Corpse is { } corpse)
        {
            fields["distance"] = PathRecordingBuffer.Distance(approach.Position.Point, corpse.Position);
            fields["heightDelta"] = corpse.Position.Z - approach.Position.Point.Z;
            fields["selectedId"] = approach.Selected;
            fields["lootable"] = corpse.Lootable;
            fields["skinnable"] = corpse.Skinnable;
        }
        fields["reason"] = reason;
        fields["budgetMs"] = budget?.TotalMilliseconds;
        fields["waitOutcome"] = waitOutcome;
        fields["waitMs"] = waitMs ?? fields["elapsedMs"];
        logger.Info(eventName, fields);
    }

    private bool WaitForLoot(LootAttempt attempt, HuntLoot loot, TimeSpan elapsed, TimeSpan limit, string timeoutEvent)
    {
        if (elapsed < limit) return true;
        LogLootEnd(attempt, "confirmation_timeout", timeoutEvent, loot, limit, waitMs: elapsed.TotalMilliseconds);
        return false;
    }

    private void LogLoot(string eventName, LootAttempt attempt, HuntLoot snapshot, string? evidence = null,
        bool? submitted = null)
    {
        var fields = LootFields(attempt, snapshot);
        if (evidence is not null) fields["evidence"] = evidence;
        if (submitted.HasValue) fields["submitted"] = submitted.Value;
        logger.Info(eventName, fields);
    }

    private Dictionary<string, object?> LootFields(LootAttempt attempt, HuntLoot? snapshot) => new()
    {
        ["stepId"] = _stepId, ["processId"] = _scope?.ProcessId, ["mapId"] = _scope?.Map,
        ["queueSize"] = attempt.QueueSize, ["planFailures"] = attempt.PlanFailures,
        ["distance"] = snapshot?.Corpse is { } corpse ? PathRecordingBuffer.Distance(snapshot.Position.Point, corpse.Position) : null,
        ["heightDelta"] = snapshot?.Corpse is { } body ? body.Position.Z - snapshot.Position.Point.Z : null,
        ["target"] = attempt.Target, ["phase"] = attempt.Phase.ToString(),
        ["submitted"] = attempt.WasSubmitted, ["elapsedMs"] = (_clock.GetUtcNow() - attempt.Since)?.TotalMilliseconds,
        ["windowSeen"] = attempt.WindowSeen, ["skinCastSeen"] = attempt.SkinCastSeen,
        ["windowOpen"] = snapshot?.WindowOpen, ["ownWindow"] = snapshot?.OwnWindow,
        ["busy"] = snapshot?.Busy, ["selectedId"] = snapshot?.Selected, ["softInteract"] = snapshot?.SoftInteract,
        ["lootable"] = snapshot?.Corpse?.Lootable, ["skinnable"] = snapshot?.Corpse?.Skinnable
    };

    private sealed class LootQueue
    {
        internal readonly HashSet<Guid> InterruptedTargets = [];
        internal readonly List<PendingLoot> Pending = [];
        internal LootAttempt? Active;

        internal void Enqueue(Guid target, HuntRoutePoint? position)
        {
            if (Active?.Target != target && !Pending.Any(pending => pending.Target == target))
                Pending.Add(new(target, position));
        }

        [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(Active))]
        internal void Start(PendingLoot pending)
        {
            Active = new(pending.Target) { QueueSize = Pending.Count + 1 };
            if (pending.SkinRetry) Active.PrepareSkinRetry();
        }

        internal PendingLoot TakeAt(int index)
        {
            var pending = Pending[index];
            Pending.RemoveAt(index);
            return pending;
        }

        internal void Clear()
        {
            InterruptedTargets.Clear();
            Pending.Clear();
            Active = null;
        }
    }

    private sealed class LootAttempt(Guid target)
    {
        internal Guid Target { get; } = target;
        internal LootPhase Phase;
        internal DateTimeOffset? Since;
        internal DateTimeOffset NextApproach;
        internal DateTimeOffset? SkinResultAt;
        internal DateTimeOffset? WindowOpenedAt;
        internal bool WindowSeen;
        internal string? OpenDeadline;
        internal bool StepRequested;
        internal bool Completed;
        internal bool WasSubmitted;
        internal bool SkinCastSeen;
        internal bool DefenseInterrupted;
        internal bool SkinRetry;

        internal void PrepareSkinRetry()
        {
            SetPhase(LootPhase.CheckSkin, null);
            SkinRetry = true;
            DefenseInterrupted = false;
            SkinCastSeen = false;
            SkinResultAt = null;
        }
        internal bool Faced;
        internal bool PlanApproach;
        internal bool Approaching;
        internal int QueueSize;
        internal bool Paused => _pausedAt.HasValue;
        internal int PlanFailures;
        internal DateTimeOffset? PlanStarted;
        internal HuntRoutePoint? FailedFrom;
        internal HuntRoutePoint FailedGoal;

        internal void ResetFailures()
        {
            PlanFailures = 0;
            PlanStarted = null;
            FailedFrom = null;
        }
        private DateTimeOffset? _pausedAt;

        internal void Pause(DateTimeOffset now) => _pausedAt ??= now;

        internal void Resume(DateTimeOffset now)
        {
            if (_pausedAt is not { } started) return;
            var pause = now - started;
            Since += pause;
            PlanStarted += pause;
            SkinResultAt += pause;
            WindowOpenedAt += pause;
            _pausedAt = null;
        }

        internal void SetPhase(LootPhase phase, DateTimeOffset? now)
        {
            ResetFailures();
            Phase = phase;
            Since = now;
            WindowOpenedAt = null;
            NextApproach = default;
            WindowSeen = false;
            WasSubmitted = false;
            Faced = false;
            PlanApproach = false;
            Approaching = false;
        }
    }

    private sealed record PendingLoot(Guid Target, HuntRoutePoint? Position, bool SkinRetry = false);
    private enum LootPhase { Find, WaitLoot, CheckSkin, WaitSkin }
}
