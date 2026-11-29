using Wow.Core.Diagnostics;

namespace Wow.Application.Scheduling;

public static class PeriodicWork
{
    public static async Task RunAsync(Func<CancellationToken, Task> work, IAppLogger logger, TimeSpan interval,
        int maxRetries, TimeSpan retryDelay, CancellationToken token, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        var clock = timeProvider ?? TimeProvider.System;
        while (!token.IsCancellationRequested)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await work(token).ConfigureAwait(false);
                    break;
                }
                catch (Exception error) when (error is IOException or TimeoutException)
                {
                    logger.Warn("worker.task_retry", new Dictionary<string, object?>
                    {
                        ["attempt"] = attempt + 1, ["error"] = error.Message, ["willRetry"] = attempt < maxRetries
                    });
                    if (attempt == maxRetries) break;
                    await Task.Delay(retryDelay, clock, token).ConfigureAwait(false);
                }
            }
            await Task.Delay(interval, clock, token).ConfigureAwait(false);
        }
    }
}
