using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal enum MovementRecovery { None, Reload, RestartWorker }

// A turn can span many mouse packets. Count only acknowledged attempts that
// finished without a response, across route retries but not across idle periods.
internal sealed class MovementStallTracker(TimeProvider clock)
{
    private static readonly TimeSpan MaximumGap = TimeSpan.FromSeconds(5);
    private HuntWorld? _anchor;
    private long? _sent;
    private long? _previous;
    private TimeSpan _elapsed;
    private bool _reloaded;

    // True only on the first confirmed displacement after dispatch, not on a UI change.
    internal bool ObserveWorld(HuntWorld world)
    {
        var resumed = false;
        if (_anchor is null || world.Session != _anchor.Session || world.Life != _anchor.Life ||
            world.Life == HuntLife.Ghost && !world.MatchesGhostCorpse(_anchor))
        {
            Reset();
            _anchor = world;
        }
        else if (PathRecordingBuffer.Distance(_anchor.Position.Point, world.Position.Point) >= .5)
        {
            resumed = _reloaded;
            Reset();
            _anchor = world;
        }
        if (world.OnTaxi == true || world.PlayerCastingOrChanneling) ClearTurns();
        return resumed;
    }

    internal void CameraSent() => _sent ??= clock.GetTimestamp();
    internal void EndAttempt() => _sent = null;

    internal MovementRecovery TurnFinished(bool changed)
    {
        var first = _sent;
        _sent = null;
        if (changed || first is null || _anchor is not { Life: HuntLife.Alive or HuntLife.Ghost })
        {
            ClearTurns();
            return MovementRecovery.None;
        }
        var now = clock.GetTimestamp();
        if (clock.GetElapsedTime(first.Value, now) > MaximumGap)
        {
            ClearTurns();
            return MovementRecovery.None;
        }
        if (_previous is { } last && clock.GetElapsedTime(last, first.Value) > MaximumGap)
            ClearTurns();
        _elapsed += clock.GetElapsedTime(_previous ?? first.Value, now);
        _previous = now;
        if (_elapsed < TimeSpan.FromSeconds(_reloaded ? 60 : 30)) return MovementRecovery.None;
        ClearTurns();
        return _reloaded ? MovementRecovery.RestartWorker : MovementRecovery.Reload;
    }

    internal void ReloadDispatched()
    {
        _reloaded = true;
        ClearTurns();
    }

    internal void Reset()
    {
        _anchor = null;
        _reloaded = false;
        ClearTurns();
    }

    private void ClearTurns()
    {
        _sent = _previous = null;
        _elapsed = TimeSpan.Zero;
    }
}
