using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal sealed class HuntDeathCounter
{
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
        if (_wasAlive && !alive) Interlocked.Increment(ref _count);
        _wasAlive = alive;
    }
}
