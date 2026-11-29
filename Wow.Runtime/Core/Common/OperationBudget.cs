namespace Wow.Core.Common;

/// <summary>Passes a per-operation time limit and caller cancellation down an async call chain.</summary>
public static class OperationBudget
{
    private static readonly AsyncLocal<TimeSpan?> Limit = new();
    private static readonly AsyncLocal<CancellationToken> Caller = new();

    public static bool IsCallerCancelled => Caller.Value.IsCancellationRequested;

    public static IDisposable Enter(TimeSpan timeout)
    {
        ValidateTimeout(timeout);
        var previous = Limit.Value;
        Limit.Value = timeout;
        return new Scope(() => Limit.Value = previous);
    }

    public static IDisposable EnterCancellation(CancellationToken cancellationToken)
    {
        var previous = Caller.Value;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(previous, cancellationToken);
        Caller.Value = linked.Token;
        return new Scope(() =>
        {
            try { linked.Cancel(); }
            finally
            {
                Caller.Value = previous;
                linked.Dispose();
            }
        });
    }

    public static CancellationTokenSource CreateCancellation(CancellationToken cancellationToken = default)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Caller.Value);
        if (Limit.Value is { } timeout)
            source.CancelAfter(timeout);
        return source;
    }

    internal static void ValidateTimeout(TimeSpan timeout)
    {
        if (timeout != Timeout.InfiniteTimeSpan && (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    private sealed class Scope(Action restore) : IDisposable
    {
        private Action? _restore = restore;
        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }
}
