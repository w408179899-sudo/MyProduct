using Wow.Application.Scheduling;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed class OnlineRest
{
    private readonly TimeProvider _clock;
    private readonly Random _random;
    private readonly Func<DateTimeOffset?>? _restUntil;
    private DateTimeOffset _retryAt;
    private DateTimeOffset _actionAt;
    private string? _pending;
    private int _spaces;
    internal bool Arrived { get; private set; }

    internal OnlineRest(TimeProvider? time = null, Random? random = null, Func<DateTimeOffset?>? restUntil = null)
    {
        _clock = time ?? TimeProvider.System;
        _random = random ?? Random.Shared;
        _restUntil = restUntil;
        _actionAt = NextAction();
    }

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

    internal async Task TryHearthstoneAsync(Func<Task<HearthstoneUseResult>> hearthstone, IAppLogger logger,
        Action? onArrived = null)
    {
        if (Arrived || _clock.GetUtcNow() < _retryAt) return;
        var result = await hearthstone().ConfigureAwait(false);
        if (result == HearthstoneUseResult.AtBindPoint)
        {
            onArrived?.Invoke();
            Arrived = true;
        }
        _retryAt = _clock.GetUtcNow().AddSeconds(result switch
        {
            HearthstoneUseResult.Deferred => 3,
            HearthstoneUseResult.Sent => 30,
            _ => 60
        });
        logger.Info("schedule.rest.hearthstone", new Dictionary<string, object?> { ["result"] = result.ToString() });
    }

    internal async Task ActIfDueAsync(Func<string, Task<bool>> press, IAppLogger logger)
    {
        var now = _clock.GetUtcNow();
        if (now < _actionAt) return;
        var until = _restUntil == null ? DateTimeOffset.MaxValue : _restUntil();
        if (until == null || until <= now) return;

        // Reserve one full interval for the opposite key, including a small polling margin.
        bool last = until - now <= TimeSpan.FromSeconds(305);
        var key = _pending is { } opposite
            ? (last || _spaces >= 3 || _random.Next(2) == 0 ? opposite : "Space")
            : last ? "Space" : _random.Next(3) switch { 1 => "A", 2 => "D", _ => "Space" };
        if (!await press(key).ConfigureAwait(false))
        {
            _actionAt = _clock.GetUtcNow().AddSeconds(3);
            return;
        }
        if (key != "Space")
        {
            _pending = _pending != null ? null : key == "A" ? "D" : "A";
            _spaces = 0;
        }
        else if (_pending != null) _spaces++;
        _actionAt = NextAction();
        logger.Info("schedule.rest.key", new Dictionary<string, object?> { ["key"] = key, ["pending"] = _pending });
    }

    private DateTimeOffset NextAction() => _clock.GetUtcNow().AddSeconds(_random.Next(180, 301));
}
