namespace Wow.Application.Hunting;

internal sealed class HuntStallTracker(Action requestRecovery, TimeProvider? clock = null, Func<bool>? pendingTrade = null)
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(6);
    private TimeSpan _unresponsive;
    private int _requested;
    internal MovementStallTracker Movement { get; } = new(clock ?? TimeProvider.System);
    internal HuntProgressMonitor Progress { get; } = new(clock ?? TimeProvider.System);

    public void Observe(TimeSpan unresponsive, bool progressed)
    {
        if (Volatile.Read(ref _requested) != 0) return;
        _unresponsive = progressed ? TimeSpan.Zero : _unresponsive + unresponsive;
        if (_unresponsive < Limit) return;
        RequestRecovery();
    }

    internal void RequestRecovery()
    {
        if (pendingTrade?.Invoke() == true || Interlocked.Exchange(ref _requested, 1) != 0) return;
        requestRecovery();
    }
}
