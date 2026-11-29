using Wow.Core.Common;
using Wow.Core.Diagnostics;

namespace Wow.Application.Input;

/// <summary>Releases a device after interrupted input so a later observation can choose the next action.</summary>
public sealed class InputRecovery(
    Func<Exception, bool> isRetryable,
    IAppLogger? logger = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private DateTimeOffset _nextLog;

    public async Task<bool> ExecuteAsync(Func<CancellationToken, Task<bool>> action,
        Func<CancellationToken, Task<OperationResult>> release,
        CancellationToken token, Func<bool>? awaitingOutcome = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var completed = await action(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return completed;
        }
        catch (Exception error) when (CanRecover(error))
        {
            Log(error);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var result = await release(token).WaitAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (result.Success) break;
                }
                catch (Exception failure) when (CanRecover(failure)) { Log(failure); }
                var interval = TimeSpan.FromMilliseconds(300);
                await (delay?.Invoke(interval, token) ?? Task.Delay(interval, _timeProvider, token))
                    .WaitAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            return awaitingOutcome?.Invoke() ?? false;
        }
    }

    private bool CanRecover(Exception error) => error is not (OperationCanceledException or ObjectDisposedException)
        && isRetryable(error);

    private void Log(Exception error)
    {
        var now = _timeProvider.GetUtcNow();
        if (now < _nextLog) return;
        _nextLog = now.AddSeconds(10);
        logger?.Warn("input.state_recovery", new Dictionary<string, object?>
        {
            ["exceptionType"] = error.GetType().FullName,
            ["error"] = error.Message
        });
    }
}
