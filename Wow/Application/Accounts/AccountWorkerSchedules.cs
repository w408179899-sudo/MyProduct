using System.Collections.Concurrent;
using Wow.Application.Scheduling;
using Wow.Infrastructure.Config;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Localization;

namespace Wow.Application.Accounts;

internal interface IScheduledGame
{
    Task LoginAsync(Guid id, CancellationToken token);
    Task ExitAsync(Guid id, CancellationToken token);
}

internal sealed class AccountWorkerSchedules(string root, IAccountRuntime runtime, IScheduledGame game, IAppLogger logger,
    TimeProvider? clock = null)
{
    private readonly ConcurrentDictionary<Guid, DailyScheduleRunner> _runners = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private readonly WeeklyRestPlanStore _plans = new(root, clock ?? TimeProvider.System);

    internal bool HasPendingWork(Guid id) => _runners.TryGetValue(id, out var runner) && runner.HasPendingWork;

    internal Task TickAsync(IReadOnlyList<AccountProfile> profiles, CancellationToken token)
    {
        var tasks = new List<Task>();
        foreach (var profile in profiles)
        {
            if (profile.Schedule is { } settings)
                tasks.Add(TickOneAsync(profile.Id, Runner(profile.Id), settings, token));
            else if (_runners.TryGetValue(profile.Id, out var runner))
                tasks.Add(TickOneAsync(profile.Id, runner, new DailyScheduleSettings(), token));
        }
        return Task.WhenAll(tasks);
    }

    internal async Task ManualAsync(AccountProfile profile, bool start, CancellationToken token)
    {
        try
        {
            if (profile.Schedule is { Enabled: true } settings)
            {
                try
                {
                    settings = await _plans.ResolveAsync(profile.Id, settings, token).ConfigureAwait(false);
                }
                catch (Exception error) when (!start && error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // An unknown resume boundary holds the pause until an explicit start.
                    logger.Error("schedule.rest_plan_failed", error, new Dictionary<string, object?> { ["workerId"] = profile.Id });
                }
                if (start && settings.HasWindows && DailySchedule.Current(settings, _clock.GetUtcNow()).Action == DailyScheduleAction.Exit)
                    throw new InvalidOperationException("当前时间在设置的后台运行窗口之外。");
                await Runner(profile.Id).SetManualPauseAsync(settings, pause: !start, token).ConfigureAwait(false);
            }
            else if (_runners.TryGetValue(profile.Id, out var runner))
                await runner.SetManualPauseAsync(new DailyScheduleSettings(), pause: false, token).ConfigureAwait(false);
        }
        catch (Exception error) when (!start && error is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
        {
            logger.Error("schedule.pause_failed", error, new Dictionary<string, object?> { ["workerId"] = profile.Id });
        }
        if (start) await runtime.StartAsync(profile.Id, token).ConfigureAwait(false);
        else await runtime.StopAsync(profile.Id, token).ConfigureAwait(false);
    }

    internal async Task<string[]> RunBatchAsync(IReadOnlyList<AccountProfile> profiles, bool start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var results = await Task.WhenAll(profiles.Select(ExecuteAsync)).ConfigureAwait(false);
        return results.OfType<string>().ToArray();

        async Task<string?> ExecuteAsync(AccountProfile profile)
        {
            try
            {
                await ManualAsync(profile, start, token).ConfigureAwait(false);
                return null;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                logger.Error("worker.batch_item_failed", error, new Dictionary<string, object?> { ["workerId"] = profile.Id });
                return UiText.Format("{0}（{1}）", profile.Name, UiText.Get(error.Message));
            }
        }
    }

    internal void Forget(IEnumerable<Guid> profiles)
    {
        foreach (var id in profiles) _runners.TryRemove(id, out _);
    }

    private DailyScheduleRunner Runner(Guid workerId) => _runners.GetOrAdd(workerId, CreateRunner);

    private DailyScheduleRunner CreateRunner(Guid id)
    {
        DateTimeOffset? exitedRestart = null;
        (DateTimeOffset Occurrence, AccountRunStats? Stats)? restart = null;
        return new DailyScheduleRunner(Path.Combine(root, id.ToString("N"), "daily-schedule.json"), DispatchAsync,
            logger, _clock, executionScope: "game-lifecycle");

        async Task DispatchAsync(DailyScheduleDecision decision, CancellationToken token)
        {
            var folder = Path.Combine(root, id.ToString("N"));
            if (WorkerWorkflowStore.BagReturnStopped(folder) || WorkerDeathGuard.IsStopped(folder)) return;
            // Rest and Start both need a worker. An active worker changes mode in place.
            if (decision.Action == DailyScheduleAction.Exit ||
                decision.Action == DailyScheduleAction.Restart && exitedRestart != decision.Occurrence)
            {
                if (decision.Action == DailyScheduleAction.Exit)
                    restart = null;
                else if (restart?.Occurrence != decision.Occurrence)
                    restart = (decision.Occurrence, runtime.Get(id).Stats);
                await runtime.StopAsync(id, token).ConfigureAwait(false);
                await game.ExitAsync(id, token).ConfigureAwait(false);
                if (decision.Action == DailyScheduleAction.Exit) return;
                exitedRestart = decision.Occurrence;
            }

            await runtime.RefreshAsync(id, token).ConfigureAwait(false);
            if (!runtime.Get(id).Active)
            {
                await game.LoginAsync(id, token).ConfigureAwait(false);
                var resume = decision.Action == DailyScheduleAction.Restart && restart?.Occurrence == decision.Occurrence
                    ? restart?.Stats : null;
                await runtime.StartAsync(id, token, resume, scheduled: true).ConfigureAwait(false);
            }
            restart = null;
        }
    }

    private async Task TickOneAsync(Guid id, DailyScheduleRunner runner, DailyScheduleSettings settings, CancellationToken token)
    {
        try
        {
            var resolved = await _plans.ResolveAsync(id, settings, token).ConfigureAwait(false);
            if (resolved.OnlineRest && resolved.RestTransitions.Count == 0) return;
            await runner.TickAsync(resolved, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            logger.Error("schedule.state.invalid", error, new Dictionary<string, object?> { ["workerId"] = id });
        }
    }
}
