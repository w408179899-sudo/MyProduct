using Wow.Application.Paths;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan CorpseUpdateWait = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan LootTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan SkinTimeout = TimeSpan.FromSeconds(10);
    private DateTimeOffset? _lootSince;
    private LootPhase _lootPhase;
    private DateTimeOffset? _skinResultAt;
    private bool _lootWindowSeen;
    private bool _skinCastSeen;
    private bool _lootFaced;

    private async Task<bool> LootAsync(HuntWorld frame, HuntLoot loot, CancellationToken token)
    {
        if (loot.Session != frame.Session || loot.Life != HuntLife.Alive) return false;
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

        if (loot.Selected != Guid.Empty && loot.Selected != _engaged)
        {
            LogLoot("hunt.loot.target_changed");
            return false;
        }

        if (loot.Corpse is null)
            return _lootPhase == LootPhase.Find && elapsed < CorpseUpdateWait;

        var action = HuntLootAction.Skin;
        if (_lootPhase == LootPhase.Find && loot.Corpse.Lootable)
            action = HuntLootAction.Loot;
        else if (elapsed < CorpseUpdateWait || loot.Corpse.Lootable || !loot.Corpse.Skinnable)
            return elapsed < CorpseUpdateWait;

        if (elapsed >= LootTimeout)
            return WaitForLoot(elapsed, LootTimeout, action == HuntLootAction.Loot
                ? "hunt.loot.unconfirmed" : "hunt.skin.unconfirmed");
        if (loot.WindowOpen || loot.Busy || loot.InteractKey is null) return true;

        var position = loot.Corpse.Position;
        var target = _engaged;
        if (RouteFollower.Distance(loot.Position.Point, position) > (double)HuntLoot.Reach ||
            !game.IsDirectMovementClear(loot.Position, position))
        {
            var moved = await MoveToCombatPointAsync(frame, position, HuntLoot.Reach, KeepCorpseAsync, token)
                .ConfigureAwait(false);
            return moved == HuntMove.Died || moved == HuntMove.Arrived;
        }
        if (!loot.CanDirectInteraction(action))
        {
            if (_lootFaced) return true;
            _lootFaced = true;
            var faced = await game.FaceAsync(frame, position, KeepCorpseAsync, token).ConfigureAwait(false);
            if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
            return true;
        }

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
            var value = await game.ReadLootAsync(target, cancellation).ConfigureAwait(false);
            return value.Session == current.Session && value.Life == HuntLife.Alive &&
                (value.Selected == Guid.Empty || value.Selected == target) && value.Corpse is { } corpse &&
                (action == HuntLootAction.Loot ? corpse.Lootable : !corpse.Lootable && corpse.Skinnable);
        }
    }

    private void SetLootPhase(LootPhase phase, DateTimeOffset now)
    {
        _lootPhase = phase;
        _lootSince = now;
        _lootWindowSeen = false;
        _lootFaced = false;
    }

    private bool WaitForLoot(TimeSpan elapsed, TimeSpan limit, string timeoutEvent)
    {
        if (elapsed < limit) return true;
        LogLoot(timeoutEvent);
        return false;
    }

    private void LogLoot(string eventName) => logger.Info(eventName, new Dictionary<string, object?> { ["target"] = _engaged });

    private enum LootPhase { Find, WaitLoot, CheckSkin, WaitSkin }
}
