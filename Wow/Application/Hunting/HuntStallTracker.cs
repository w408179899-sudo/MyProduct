using Wow.Core.Diagnostics;

namespace Wow.Application.Hunting;

internal sealed class HuntStallTracker(Action requestRecovery, TimeProvider? clock = null, Func<bool>? pendingTrade = null,
    IAppLogger? logger = null)
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(6);
    private TimeSpan _unresponsive;
    private int _requested;
    private string? _lastSkip;
    internal HuntProgressMonitor Progress { get; } = new(clock ?? TimeProvider.System);

    public void Observe(TimeSpan unresponsive, bool progressed)
    {
        if (Volatile.Read(ref _requested) != 0) return;
        _unresponsive = progressed ? TimeSpan.Zero : _unresponsive + unresponsive;
        if (_unresponsive < Limit)
        {
            if (progressed) Interlocked.Exchange(ref _lastSkip, null);
            return;
        }
        Dispatch("action_failures");
    }

    internal void RequestRecovery() => Dispatch("snapshot_wait");
    internal void RequestProgressRecovery() => Dispatch("progress_monitor");

    private void Dispatch(string source)
    {
        var blocked = pendingTrade?.Invoke() == true ? "pending_trade" :
            Interlocked.Exchange(ref _requested, 1) != 0 ? "already_requested" : null;
        if (blocked is null) requestRecovery();
        else if (Interlocked.Exchange(ref _lastSkip, blocked) == blocked) return;
        logger?.Warn(blocked is null ? "hunt.recovery.requested" : "hunt.recovery.skipped", new Dictionary<string, object?>
        {
            ["source"] = source, ["reason"] = blocked, ["workerProcessId"] = Environment.ProcessId,
            ["unresponsiveMs"] = (long)_unresponsive.TotalMilliseconds,
            ["thresholdMs"] = source == "action_failures" ? (long)Limit.TotalMilliseconds : null
        });
    }
}
