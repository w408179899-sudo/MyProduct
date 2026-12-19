using Wow.Core.Diagnostics;

namespace Wow.Application.Scheduling;

public static class PeriodicWork
{
    public static async Task RunAsync(Func<CancellationToken, Task> work, IAppLogger logger, TimeSpan interval,
        int maxRetries, TimeSpan retryDelay, CancellationToken token, TimeProvider? timeProvider = null, Guid? workerId = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        var clock = timeProvider ?? TimeProvider.System;
        long failures = 0, since = 0;
        while (!token.IsCancellationRequested)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await work(token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or TimeoutException)
                {
                    if (failures++ == 0) since = clock.GetTimestamp();
                    logger.Warn("worker.task_retry", new Dictionary<string, object?>
                    {
                        ["workerId"] = workerId, ["processId"] = Environment.ProcessId,
                        ["attempt"] = attempt + 1, ["error"] = error.Message, ["willRetry"] = attempt < maxRetries,
                        ["errorType"] = error.GetType().Name, ["failureCount"] = failures,
                        ["elapsedMs"] = (long)clock.GetElapsedTime(since).TotalMilliseconds,
                        ["nextDelayMs"] = (attempt < maxRetries ? retryDelay : interval).TotalMilliseconds
                    });
                    if (attempt == maxRetries) break;
                    await Task.Delay(retryDelay, clock, token).ConfigureAwait(false);
                    continue;
                }
                if (failures > 0)
                {
                    logger.Info("worker.task_resumed", new Dictionary<string, object?>
                    {
                        ["workerId"] = workerId, ["processId"] = Environment.ProcessId, ["failureCount"] = failures,
                        ["elapsedMs"] = (long)clock.GetElapsedTime(since).TotalMilliseconds
                    });
                    failures = 0;
                }
                break;
            }
            await Task.Delay(interval, clock, token).ConfigureAwait(false);
        }
    }
}
