using Vmmsharp;
using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Vmm;

// One reader tracks a single process. Loading, a missing world and failures in unrelated
// fields are not evidence of a broken player-identity read.
internal sealed class DmaReadRecovery(IAppLogger logger, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(5);
    private uint? _pid;
    private int _failures;

    internal bool IdentityFailed(WowDmaShortReadException failure)
    {
        if (failure.Operation is not ("session.player_identity" or "session.verify_player_identity")) return false;
        if (_pid != failure.ProcessId) Reset();
        _pid = failure.ProcessId;
        return ++_failures == 3;
    }

    internal void Reset() { _pid = null; _failures = 0; }

    // Cancel the complete owner first. The callback returns only after all snapshot readers
    // have drained, input has been released and the old device has been disposed.
    internal async Task<T> RunAsync<T>(Func<Action, CancellationToken, Task<T>> run, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var owner = CancellationTokenSource.CreateLinkedTokenSource(token);
            var reconnect = 0;
            void Request()
            {
                if (Interlocked.Exchange(ref reconnect, 1) == 0) _ = owner.CancelAsync();
            }
            try
            {
                var result = await run(Request, owner.Token).ConfigureAwait(false);
                if (Volatile.Read(ref reconnect) == 0) return result;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && Volatile.Read(ref reconnect) != 0) { }
            catch (VmmException error) when (!token.IsCancellationRequested)
            {
                logger.Error("vmm.connection.init_failed", error, new Dictionary<string, object?> { ["retryAfterMs"] = 5000 });
            }
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref reconnect) != 0)
                logger.Warn("vmm.connection.reset", new Dictionary<string, object?>
                    { ["reason"] = "player_read_failed", ["retryAfterMs"] = 5000 });
            await (delay ?? Task.Delay)(Cooldown, token).ConfigureAwait(false);
        }
    }
}
