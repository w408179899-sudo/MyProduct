using Wow.Application.Scheduling;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed class OnlineRest(TimeProvider? time = null)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private DateTimeOffset _retryAt;
    private DateTimeOffset? _jumpAt;
    internal bool Arrived => _jumpAt.HasValue;

    internal static async Task RunAsync(Func<DailyScheduleAction> scheduledAction, Func<bool> authorized,
        Func<CancellationToken, Task> work, Func<CancellationToken, Task> rest,
        Func<CancellationToken, Task> release, CancellationToken token)
    {
        while (authorized())
        {
            token.ThrowIfCancellationRequested();
            var action = scheduledAction();
            using var phase = CancellationTokenSource.CreateLinkedTokenSource(token);
            var running = action switch
            {
                DailyScheduleAction.Rest => rest(phase.Token),
                // Let the manager drain this worker and exit without starting a new hunt.
                DailyScheduleAction.Exit => Task.Delay(Timeout.Infinite, phase.Token),
                _ => work(phase.Token)
            };
            try
            {
                while (!token.IsCancellationRequested && !running.IsCompleted && authorized() && scheduledAction() == action)
                    await Task.WhenAny(running, Task.Delay(500, token)).ConfigureAwait(false);
                if (running.IsCompleted) return;
            }
            finally
            {
                phase.Cancel();
                try { await running.ConfigureAwait(false); }
                catch (OperationCanceledException) when (phase.IsCancellationRequested) { }
            }
            token.ThrowIfCancellationRequested();
            await release(token).ConfigureAwait(false);
        }
    }

    internal async Task TryHearthstoneAsync(Func<Task<HearthstoneUseResult>> hearthstone, IAppLogger logger)
    {
        if (Arrived || _clock.GetUtcNow() < _retryAt) return;
        var result = await hearthstone().ConfigureAwait(false);
        if (result == HearthstoneUseResult.AtBindPoint) _jumpAt = NextJump(_clock.GetUtcNow());
        _retryAt = _clock.GetUtcNow().AddSeconds(result switch
        {
            HearthstoneUseResult.Deferred => 3,
            HearthstoneUseResult.Sent => 30,
            _ => 60
        });
        logger.Info("schedule.rest.hearthstone", new Dictionary<string, object?> { ["result"] = result.ToString() });
    }

    internal async Task JumpIfDueAsync(Func<Task<bool>> jump, IAppLogger logger)
    {
        var now = _clock.GetUtcNow();
        if (_jumpAt is not { } due || now < due) return;
        if (await jump().ConfigureAwait(false))
        {
            logger.Info("schedule.rest.jump");
            _jumpAt = NextJump(_clock.GetUtcNow());
        }
        else _jumpAt = now.AddSeconds(3);
    }

    private static DateTimeOffset NextJump(DateTimeOffset now) => now.AddSeconds(Random.Shared.Next(240, 301));
}
