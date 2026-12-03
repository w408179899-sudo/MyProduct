using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan CorpseUpdateWait = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan LootTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SkinTimeout = TimeSpan.FromSeconds(10);
    private readonly Queue<(Guid Target, bool ConfirmedDead)> _pendingLoot = new();
    private Guid _lootTarget;
    private bool _lootKillConfirmed;
    private DateTimeOffset? _lootPausedAt;
    private DateTimeOffset _nextLootClear;
    private DateTimeOffset _nextLootApproach;
    private DateTimeOffset? _lootSince;
    private LootPhase _lootPhase;
    private DateTimeOffset? _skinResultAt;
    private bool _lootWindowSeen;
    private bool _skinCastSeen;
    private bool _lootFaced;

    private async Task<bool> TryPendingLootAsync(HuntWorld frame, CancellationToken token)
    {
        if (_lootTarget == Guid.Empty)
        {
            if (!_pendingLoot.TryDequeue(out var pending)) return false;
            (_lootTarget, _lootKillConfirmed) = pending;
        }
        if (_lootPausedAt is { } started)
        {
            var pause = _clock.GetUtcNow() - started;
            _lootSince += pause;
            _skinResultAt += pause;
            _lootPausedAt = null;
        }
        var loot = await game.ReadLootAsync(_lootTarget, token).ConfigureAwait(false);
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

    private void QueueLoot(Guid target, bool confirmedDead)
    {
        if (target != _lootTarget && !_pendingLoot.Any(pending => pending.Target == target))
            _pendingLoot.Enqueue((target, confirmedDead));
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
        _lootSince = _skinResultAt = _lootPausedAt = null;
        _nextLootClear = _nextLootApproach = default;
        _lootPhase = LootPhase.Find;
        _lootWindowSeen = _skinCastSeen = _lootFaced = false;
    }

    private async Task<bool> LootAsync(HuntWorld frame, HuntLoot loot, CancellationToken token)
    {
        if (loot.Session != frame.Session || loot.Id != _lootTarget || loot.Life != HuntLife.Alive) return false;
        SetState(HuntState.Loot);
        var now = _clock.GetUtcNow();
        var elapsed = now - (_lootSince ??= now);
        _lootWindowSeen |= loot.OwnWindow;

        if (_lootPhase == LootPhase.WaitSkin)
        {
            if (loot.Skinning)
            {
                _skinCastSeen = true;
                _lootSince = now;
                return true;
            }
            if (loot.OwnWindow)
            {
                _lootSince = now;
                return true;
            }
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

        if (_lootPhase == LootPhase.Find && loot.OwnWindow)
        {
            SetLootPhase(LootPhase.WaitLoot, now);
            _lootWindowSeen = true;
            return true;
        }

        if (_lootPhase == LootPhase.WaitLoot)
        {
            if (loot.OwnWindow)
            {
                _lootSince = now;
                return true;
            }
            if (loot.WindowOpen || loot.Corpse is { Lootable: true })
                return WaitForLoot(elapsed, LootTimeout, "hunt.loot.unconfirmed");
            if (loot.Corpse is null && !_lootWindowSeen)
                return WaitForLoot(elapsed, LootTimeout, "hunt.loot.unconfirmed");

            LogLoot("hunt.loot.confirmed");
            SetLootPhase(LootPhase.CheckSkin, now);
            elapsed = TimeSpan.Zero;
        }

        var action = _lootPhase == LootPhase.Find && loot.Corpse is { Lootable: true }
            ? HuntLootAction.Loot : HuntLootAction.Skin;
        var timeout = action == HuntLootAction.Loot ? LootTimeout : SkinTimeout;
        if (loot.Selected != Guid.Empty && loot.Selected != _lootTarget)
        {
            if (loot.Corpse is not null && frame.Target.Id == loot.Selected && frame.Target.Health == 0 && elapsed < timeout)
            {
                if (!loot.WindowOpen && !loot.Busy && now >= _nextLootClear &&
                    !await HasDefenseTargetsAsync(frame, token).ConfigureAwait(false))
                {
                    _nextLootClear = now + InputWait;
                    await game.TryInputAsync(frame, HuntInput.ClearDeadTarget, token).ConfigureAwait(false);
                }
                return true;
            }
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
        SetLootPhase(action == HuntLootAction.Loot ? LootPhase.WaitLoot : LootPhase.WaitSkin, now);
        if (await game.TryLootAsync(loot, action, token).ConfigureAwait(false))
            LogLoot(action == HuntLootAction.Loot ? "hunt.loot.request" : "hunt.skin.request");
        else
        {
            _lootPhase = priorPhase;
            _lootSince = priorSince;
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

    private void SetLootPhase(LootPhase phase, DateTimeOffset now)
    {
        _lootPhase = phase;
        _lootSince = now;
        _nextLootApproach = default;
        _lootWindowSeen = false;
        _lootFaced = false;
    }

    private bool WaitForLoot(TimeSpan elapsed, TimeSpan limit, string timeoutEvent)
    {
        if (elapsed < limit) return true;
        LogLoot(timeoutEvent);
        return false;
    }

    private void LogLoot(string eventName) => logger.Info(eventName, new Dictionary<string, object?> { ["target"] = _lootTarget });

    private enum LootPhase { Find, WaitLoot, CheckSkin, WaitSkin }
}
