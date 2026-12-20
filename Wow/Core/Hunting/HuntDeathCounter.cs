using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal sealed record DeathWindow(Guid Player, DateTimeOffset LastDeath, bool Stopped);

internal sealed class HuntDeathCounter(TimeProvider? clock = null, DeathWindow? previous = null)
{
    private DeathWindow? _window = previous;
    internal bool Stopped => _window?.Stopped == true;
    internal Action<DeathWindow>? Changed { get; init; }
    private (uint Process, ulong Module, Guid Character)? _actor;
    private bool _wasAlive;
    private long _count;

    internal long Count => Interlocked.Read(ref _count);

    // Snapshot publication serializes observations. Status reads can run concurrently.
    internal void Observe(SkillGameSession session, HuntLife life)
    {
        var actor = (session.ProcessId, session.Module, session.Player);
        if (_actor != actor)
        {
            _actor = actor;
            _wasAlive = false;
        }

        var alive = life == HuntLife.Alive;
        var died = _wasAlive && !alive;
        _wasAlive = alive;
        if (!died) return;

        Interlocked.Increment(ref _count);
        if (Stopped) return;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var stop = _window is { } last && last.Player == session.Player &&
            now >= last.LastDeath && now - last.LastDeath <= TimeSpan.FromMinutes(30);
        _window = new(session.Player, now, stop);
        Changed?.Invoke(_window);
    }
}
