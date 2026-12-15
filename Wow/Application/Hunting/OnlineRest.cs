using Wow.Application.Scheduling;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed class OnlineRest(TimeProvider? time = null)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private DateTimeOffset _retryAt;
    private DateTimeOffset _castUntil;
    private DateTimeOffset? _jumpAt;
    internal bool Arrived { get; private set; }
    internal bool WaitingForJump => Arrived && _clock.GetUtcNow() < _jumpAt;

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

    internal async Task TickAsync(Func<Task<HearthstoneUseResult>> hearthstone, Func<Task<bool>> jump, IAppLogger logger)
    {
        var now = _clock.GetUtcNow();
        _jumpAt ??= NextJump(now);
        if (!Arrived && now >= _retryAt)
        {
            var result = await hearthstone().ConfigureAwait(false);
            now = _clock.GetUtcNow();
            Arrived = result == HearthstoneUseResult.AtBindPoint;
            _retryAt = now.AddSeconds(result switch
            {
                HearthstoneUseResult.Deferred => 3,
                HearthstoneUseResult.Sent => 30,
                _ => 60
            });
            if (result == HearthstoneUseResult.Sent) _castUntil = now.AddSeconds(20);
            logger.Info("schedule.rest.hearthstone", new Dictionary<string, object?> { ["result"] = result.ToString() });
            if (Arrived) _jumpAt = NextJump(now);
            if (result == HearthstoneUseResult.Sent || Arrived) return;
        }
        if (now < _jumpAt || !Arrived && now < _castUntil) return;
        if (await jump().ConfigureAwait(false))
        {
            logger.Info("schedule.rest.jump");
            _jumpAt = NextJump(_clock.GetUtcNow());
        }
        else _jumpAt = now.AddSeconds(3);
    }

    private static DateTimeOffset NextJump(DateTimeOffset now) => now.AddSeconds(Random.Shared.Next(240, 301));
}
