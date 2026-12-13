namespace Wow.Application.Hunting;

internal sealed class HuntStallTracker(Action requestRecovery, TimeProvider? clock = null)
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(6);
    private TimeSpan _unresponsive;
    private bool _requested;
    internal MovementStallTracker Movement { get; } = new(clock ?? TimeProvider.System);

    public void Observe(TimeSpan unresponsive, bool progressed)
    {
        if (_requested) return;
        _unresponsive = progressed ? TimeSpan.Zero : _unresponsive + unresponsive;
        if (_unresponsive < Limit) return;
        RequestRecovery();
    }

    internal void RequestRecovery()
    {
        if (_requested) return;
        _requested = true;
        requestRecovery();
    }
}
