using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan CorpseUpdateWait = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan LootTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LootOpenTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SkinTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LootWindowTimeout = TimeSpan.FromMilliseconds(1500);
    private readonly List<PendingLoot> _pendingLoot = [];
    private Guid _lootTarget;
    private bool _lootKillConfirmed;
    private DateTimeOffset? _lootPausedAt;
    private DateTimeOffset _nextLootApproach;
    private DateTimeOffset? _lootSince;
    private LootPhase _lootPhase;
    private DateTimeOffset? _skinResultAt;
    private DateTimeOffset? _lootWindowOpenedAt;
    private bool _lootWindowSeen;
    private bool _lootWasSubmitted;
    private bool _skinCastSeen;
    private bool _lootFaced;

    private async Task<bool> TryPendingLootAsync(HuntWorld frame, CancellationToken token)
    {
        if (_lootTarget == Guid.Empty)
        {
            if (_pendingLoot.Count == 0) return false;
            var pending = await TakeNearestLootAsync(frame, token).ConfigureAwait(false);
            (_lootTarget, _lootKillConfirmed) = (pending.Target, pending.ConfirmedDead);
        }
        if (_lootPausedAt is { } started)
        {
            var pause = _clock.GetUtcNow() - started;
            _lootSince += pause;
            _skinResultAt += pause;
            _lootWindowOpenedAt += pause;
            _lootPausedAt = null;
        }
        var loot = await ReadPendingLootAsync(token).ConfigureAwait(false);
        if (loot is null)
        {
            LogLoot("hunt.loot.open_timeout");
            // Auto-loot may have changed the bags before its result was observed.
            ScheduleLootInventoryChecks();
            ResetLootTarget();
            return true;
        }
        if (!_lootKillConfirmed && (loot.Session != frame.Session || loot.Id != _lootTarget || loot.Corpse is null))
        {
            ResetLootTarget();
            return _pendingLoot.Count != 0;
        }
        if (!_lootKillConfirmed && settings.ReturnHomeAfterCombat && settings.Mode == HuntMode.Stationary)
            _returnAfterFight = true;
        _lootKillConfirmed = true;
        if (!await LootAsync(frame, loot, token).ConfigureAwait(false)) ResetLootTarget();
        return true;
    }

    private async Task<HuntLoot?> ReadPendingLootAsync(CancellationToken token)
    {
        if (_lootPhase is not (LootPhase.WaitLoot or LootPhase.WaitSkin))
            return await game.ReadLootAsync(_lootTarget, token).ConfigureAwait(false);
        // A window found already open was observed without an input from this controller.
        if (!_lootWasSubmitted) return await game.ReadLootAsync(_lootTarget, token).ConfigureAwait(false);
        if (_lootPhase == LootPhase.WaitSkin || _lootWindowSeen || _lootSince is not { } requestedAt)
            return await game.ReadLootConfirmationAsync(_lootTarget, token).ConfigureAwait(false);

        var remaining = LootOpenTimeout - (_clock.GetUtcNow() - requestedAt);
        if (remaining <= TimeSpan.Zero) return null;

        using var deadline = new CancellationTokenSource(remaining, _clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try
        {
            var loot = await game.ReadLootConfirmationAsync(_lootTarget, wait.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return deadline.IsCancellationRequested || _clock.GetUtcNow() - requestedAt >= LootOpenTimeout ? null : loot;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<PendingLoot> TakeNearestLootAsync(HuntWorld frame, CancellationToken token)
    {
        var nearest = 0;
        var bestDistance = double.PositiveInfinity;
        if (_pendingLoot.Count > 1)
        {
            for (var index = 0; index < _pendingLoot.Count; index++)
            {
                var entry = _pendingLoot[index];
                if (entry.Position is not { } position)
                {
                    // Death can be known before the selected target exposes a corpse position.
                    HuntLoot observed;
                    try { observed = await game.ReadLootAsync(entry.Target, token).ConfigureAwait(false); }
                    catch (HuntSnapshotTimeoutException error) when (!token.IsCancellationRequested)
                    {
                        logger.Warn("hunt.loot.position_unavailable", new Dictionary<string, object?>
                            { ["target"] = entry.Target, ["channel"] = error.Channel });
                        continue;
                    }
                    if (observed.Session != frame.Session || observed.Id != entry.Target || observed.Corpse is not { } corpse) continue;
                    position = corpse.Position;
                    _pendingLoot[index] = entry with { Position = position };
                }

                var distance = PathRecordingBuffer.Distance(frame.Position.Point, position);
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                nearest = index;
            }
        }
        var pending = _pendingLoot[nearest];
        _pendingLoot.RemoveAt(nearest);
        return pending;
    }

    private void QueueLoot(Guid target, bool confirmedDead, HuntRoutePoint? position)
    {
        if (target != _lootTarget && !_pendingLoot.Any(pending => pending.Target == target))
            _pendingLoot.Add(new(target, confirmedDead, position));
    }

    private void PauseLoot()
    {
        if (_lootTarget != Guid.Empty) _lootPausedAt ??= _clock.GetUtcNow();
    }

    private void ClearLoot()
    {
        _pendingLoot.Clear();
        ResetLootTarget();
    }

    private void ResetLootTarget()
    {
        _lootTarget = Guid.Empty;
        _lootKillConfirmed = false;
        SetLootPhase(LootPhase.Find, null);
        _skinResultAt = _lootPausedAt = null;
        _bagExpansionLootDeadline = null;
        _skinCastSeen = false;
    }

    private async Task<bool> LootAsync(HuntWorld frame, HuntLoot loot, CancellationToken token)
    {
        if (loot.Session != frame.Session || loot.Id != _lootTarget || loot.Life != HuntLife.Alive) return false;
        SetState(HuntState.Loot);
        var now = _clock.GetUtcNow();
        var elapsed = now - (_lootSince ??= now);
        var ownWindow = loot.WindowOpen && loot.OwnWindow;
        if (_lootPhase == LootPhase.Find && ownWindow) SetLootPhase(LootPhase.WaitLoot, now);
        _lootWindowSeen |= ownWindow;

        if (_lootPhase == LootPhase.WaitSkin && loot.Skinning)
        {
            _skinCastSeen = true;
            _lootSince = now;
            return true;
        }

        if (ownWindow && _lootPhase is LootPhase.WaitLoot or LootPhase.WaitSkin)
        {
            if (now - (_lootWindowOpenedAt ??= now) < LootWindowTimeout) return true;
            logger.Info("hunt.loot.window_skipped", new Dictionary<string, object?>
            {
                ["target"] = _lootTarget, ["phase"] = _lootPhase.ToString(), ["reason"] = "window_timeout"
            });
            return false;
        }

        if (_lootPhase == LootPhase.WaitSkin)
        {
            if (loot.WindowOpen || loot.Busy)
                return WaitForLoot(elapsed, SkinTimeout, "hunt.skin.unconfirmed");
            if (_lootWindowSeen)
            {
                LogLoot("hunt.skin.confirmed");
                return false;
            }
            if (loot.Corpse is { Skinnable: true } or { Lootable: true })
            {
                _skinResultAt = null;
                return WaitForLoot(elapsed, SkinTimeout, "hunt.skin.unconfirmed");
            }
            // Auto-loot can consume every result between polls. Allow the result window time to open first.
            if (!_skinCastSeen || now - (_skinResultAt ??= now) < CorpseUpdateWait)
                return WaitForLoot(elapsed, SkinTimeout, "hunt.skin.unconfirmed");
            LogLoot("hunt.skin.confirmed");
            return false;
        }

        if (_lootPhase == LootPhase.WaitLoot)
        {
            if (loot.WindowOpen || loot.Corpse is { Lootable: true })
                return WaitForLoot(elapsed, LootTimeout, "hunt.loot.unconfirmed");
            if (loot.Corpse is null && !_lootWindowSeen)
                return WaitForLoot(elapsed, LootTimeout, "hunt.loot.unconfirmed");

            LogLoot("hunt.loot.confirmed");
            ScheduleLootInventoryChecks();
            SetLootPhase(LootPhase.CheckSkin, now);
            elapsed = TimeSpan.Zero;
        }

        var action = _lootPhase == LootPhase.Find && loot.Corpse is { Lootable: true }
            ? HuntLootAction.Loot : HuntLootAction.Skin;
        var timeout = action == HuntLootAction.Loot ? LootTimeout : SkinTimeout;
        if (loot.Selected != Guid.Empty && loot.Selected != _lootTarget)
        {
            if (loot.Corpse is not null && frame.Target.Id == loot.Selected && frame.Target.Health == 0 && elapsed < timeout)
                return true;
            LogLoot("hunt.loot.target_changed");
            return false;
        }

        if (loot.Corpse is null)
            return _lootPhase == LootPhase.Find && elapsed < CorpseUpdateWait;

        if (action == HuntLootAction.Skin && (elapsed < CorpseUpdateWait || loot.Corpse.Lootable || !loot.Corpse.Skinnable))
            return elapsed < CorpseUpdateWait;

        if (elapsed >= timeout)
            return WaitForLoot(elapsed, timeout, action == HuntLootAction.Loot
                ? "hunt.loot.unconfirmed" : "hunt.skin.unconfirmed");
        if (loot.WindowOpen || loot.Busy || loot.InteractKey is null) return true;

        var position = loot.Corpse.Position;
        var target = _lootTarget;
        var noDefense = DefenseMovementGuard();
        var interruptedForDefense = false;
        var approaching = !loot.CorpseWithinReach;
        var reachedInteractionRange = false;
        if (approaching)
        {
            if (now < _nextLootApproach) return true;
            var moved = await (IsFreeHunt
                ? MoveToPlannedPointAsync(frame, position, HuntLoot.Reach, KeepCorpseAsync, token)
                : MoveAsync(frame, SinglePoint(frame, position, HuntLoot.Reach), KeepCorpseAsync, token)).ConfigureAwait(false);
            if (!interruptedForDefense && !reachedInteractionRange && moved is HuntMove.Blocked or HuntMove.Interrupted)
            {
                if (_nextLootApproach == default)
                    logger.Info("hunt.loot.approach", new Dictionary<string, object?> { ["target"] = target, ["result"] = moved.ToString() });
                _nextLootApproach = _clock.GetUtcNow() + InputWait;
            }
            return true;
        }
        if (!loot.CanDirectInteraction(action))
        {
            if (_lootFaced) return true;
            var faced = await game.FaceAsync(frame, position, KeepCorpseAsync, token).ConfigureAwait(false);
            _lootFaced = !interruptedForDefense;
            if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
            return true;
        }

        if (await HasDefenseTargetsAsync(frame, token).ConfigureAwait(false)) return true;
        var priorPhase = _lootPhase;
        var priorSince = _lootSince;
        var priorSubmission = _lootWasSubmitted;
        SetLootPhase(action == HuntLootAction.Loot ? LootPhase.WaitLoot : LootPhase.WaitSkin, now);
        _lootWasSubmitted = true;
        if (await game.TryLootAsync(loot, action, token).ConfigureAwait(false))
        {
            if (action == HuntLootAction.Loot) _lootSince = _clock.GetUtcNow();
            LogLoot(action == HuntLootAction.Loot ? "hunt.loot.request" : "hunt.skin.request");
        }
        else
        {
            _lootPhase = priorPhase;
            _lootSince = priorSince;
            _lootWasSubmitted = priorSubmission;
        }
        return true;

        async Task<bool> KeepCorpseAsync(HuntWorld current, CancellationToken cancellation)
        {
            if (!await noDefense(current, cancellation).ConfigureAwait(false))
            {
                interruptedForDefense = true;
                return false;
            }
            var value = await game.ReadLootAsync(target, cancellation).ConfigureAwait(false);
            var sameCorpse = value.Session == current.Session && value.Life == HuntLife.Alive &&
                (value.Selected == Guid.Empty || value.Selected == target) && value.Corpse is { } corpse &&
                (action == HuntLootAction.Loot ? corpse.Lootable : !corpse.Lootable && corpse.Skinnable);
            if (!approaching || !sameCorpse) return sameCorpse;
            reachedInteractionRange = value.CorpseWithinReach;
            return !reachedInteractionRange;
        }
    }

    private void ScheduleLootInventoryChecks()
    {
        _nextAutoEquip = default;
        _bagExpansionPending = bagExpansion is not null;
    }

    private void SetLootPhase(LootPhase phase, DateTimeOffset? now)
    {
        _lootPhase = phase;
        _lootSince = now;
        _lootWindowOpenedAt = null;
        _nextLootApproach = default;
        _lootWindowSeen = false;
        _lootWasSubmitted = false;
        _lootFaced = false;
    }

    private bool WaitForLoot(TimeSpan elapsed, TimeSpan limit, string timeoutEvent)
    {
        if (elapsed < limit) return true;
        LogLoot(timeoutEvent);
        return false;
    }

    private void LogLoot(string eventName) => logger.Info(eventName, new Dictionary<string, object?> { ["target"] = _lootTarget });

    private sealed record PendingLoot(Guid Target, bool ConfirmedDead, HuntRoutePoint? Position);
    private enum LootPhase { Find, WaitLoot, CheckSkin, WaitSkin }
}
