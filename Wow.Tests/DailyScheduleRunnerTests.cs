using System.Text.Json;
using Wow.Application.Accounts;
using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;

namespace Wow.Tests;

internal static class DailyScheduleRunnerTests
{
    public static async Task MultipleWindowsAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-schedule-windows-");
        try
        {
            var clock = new TestClock("2026-11-29T08:00:00+08:00");
            var runtime = new Runtime();
            var profile = new AccountProfile(Guid.NewGuid(), "fixture", "TestHunter", null)
            {
                Schedule = new DailyScheduleSettings
                {
                    OnlineEnabled = true, OnlineEnd = "10:00",
                    AdditionalWindows = [new("10:00","12:00"), new("14:00","16:00")],
                    RestartEnabled = true, RestartTimes = ["13:00","15:00"]
                }
            };
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            foreach (var hour in new[] { 8, 10, 12, 13, 14, 15, 16 })
            {
                clock.Set($"2026-11-29T{hour:00}:00:00+08:00");
                await schedules.TickAsync([profile], CancellationToken.None);
            }
            Require(runtime.Lifecycle.SequenceEqual(["login", "start", "stop", "exit",
                "login", "start", "stop", "exit", "login", "start", "stop", "exit"]),
                "Adjacent windows run continuously and only the afternoon restart is eligible.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task ScheduleRunsGameLifecycleAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-schedule-game-");
        try
        {
            var clock = new TestClock("2026-11-29T08:00:00+08:00");
            var runtime = new Runtime();
            var profile = new AccountProfile(Guid.NewGuid(), "fixture", "TestHunter", null)
            {
                Schedule = new DailyScheduleSettings { OnlineEnabled = true, RestartEnabled = true, RestartTimes = ["10:00"] }
            };
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            clock.Set("2026-11-29T10:00:00+08:00");
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            clock.Set("2026-11-29T22:00:00+08:00");
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            Require(runtime.Lifecycle.SequenceEqual(["login", "start", "stop", "exit", "login", "start", "stop", "exit"]),
                "The start, restart and close boundaries must operate on the game as well as the worker.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task RestartRetryResumesAtLoginAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-schedule-restart-retry-");
        try
        {
            var clock = new TestClock("2026-11-29T09:59:59+08:00");
            var runtime = new Runtime();
            var profile = new AccountProfile(Guid.NewGuid(), "fixture", "TestHunter", null)
                { Schedule = new DailyScheduleSettings { RestartEnabled = true, RestartTimes = ["10:00"] } };
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            runtime.FailNextLogin = true;
            clock.Set("2026-11-29T10:00:00+08:00");
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            Require(runtime.Lifecycle.SequenceEqual(["stop", "exit", "login"]), "A failed login must not start the worker.");
            clock.Set("2026-11-29T10:00:30+08:00");
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            Require(runtime.Lifecycle.SequenceEqual(["stop", "exit", "login", "login", "start"]),
                "Retrying a fixed occurrence should resume after the confirmed exit.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task PersistAndRetryFixedOccurrenceAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-daily-restart-");
        try
        {
            var path = Path.Combine(root.FullName, "schedule.json");
            var settings = new DailyScheduleSettings { OnlineEnabled = true, RestartEnabled = true, RestartTimes = ["10:00"] };
            var clock = new TestClock("2026-11-29T08:00:00+08:00");
            var actions = new List<DailyScheduleAction>();
            var logger = new InMemoryAppLogger();
            var attempts = 0;
            Task Dispatch(DailyScheduleDecision decision, CancellationToken _)
            {
                actions.Add(decision.Action);
                if (decision.Action == DailyScheduleAction.Restart)
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    Require(document.RootElement.GetProperty("state").GetProperty("lastRestart").GetDateTimeOffset() ==
                        decision.Occurrence, "The occurrence is durable before the callback can start.");
                    if (++attempts == 1) throw new IOException("fixture transient");
                }
                return Task.CompletedTask;
            }
            var runner = new DailyScheduleRunner(path, Dispatch, logger, clock);
            await runner.TickAsync(settings).ConfigureAwait(false);
            await runner.TickAsync(settings).ConfigureAwait(false);
            clock.Set("2026-11-29T10:00:00+08:00");
            await runner.TickAsync(settings).ConfigureAwait(false);
            clock.Set("2026-11-29T10:00:10+08:00");
            await runner.TickAsync(settings).ConfigureAwait(false);
            Require(actions.SequenceEqual([DailyScheduleAction.Start, DailyScheduleAction.Restart]) &&
                logger.Entries.Count(x => x.EventName == "schedule.retry") == 1, "Failed actions honor retry backoff.");
            clock.Set("2026-11-29T10:00:30+08:00");
            await runner.TickAsync(settings).ConfigureAwait(false);
            var resumed = new DailyScheduleRunner(path, Dispatch, logger, clock);
            await resumed.TickAsync(settings).ConfigureAwait(false);
            Require(actions.SequenceEqual([DailyScheduleAction.Start, DailyScheduleAction.Restart, DailyScheduleAction.Restart]),
                "An in-process failed action can retry, and a new manager does not replay a saved occurrence.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task ManualStopPersistsUntilNextWindowAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-daily-pause-");
        try
        {
            var clock = new TestClock("2026-11-29T08:00:00+08:00");
            var runtime = new Runtime();
            var profile = new AccountProfile(Guid.NewGuid(), "fixture", "", null)
            {
                Schedule = new DailyScheduleSettings { OnlineEnabled = true, RestartEnabled = true, RestartTimes = ["10:00"] }
            };
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            await schedules.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            clock.Set("2026-11-29T09:00:00+08:00");
            await schedules.ManualAsync(profile, start: false, CancellationToken.None).ConfigureAwait(false);
            var reopened = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            clock.Set("2026-11-29T10:00:00+08:00");
            await reopened.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            Require(runtime.Actions.SequenceEqual(["start", "stop"]), "A persisted manual stop holds through the restart slot.");
            clock.Set("2026-11-30T08:00:00+08:00");
            await reopened.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            clock.Set("2026-11-30T10:00:00+08:00");
            await reopened.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            clock.Set("2026-11-30T22:00:00+08:00");
            await reopened.TickAsync([profile], CancellationToken.None).ConfigureAwait(false);
            Require(runtime.Actions.SequenceEqual(["start", "stop", "start", "stop", "start", "stop"]),
                "The next window starts, a due restart stops then starts, and the closing boundary stops.");
            try
            {
                await reopened.ManualAsync(profile, start: true, CancellationToken.None).ConfigureAwait(false);
                throw new Exception("Expected start admission to reject the closed window.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("运行窗口之外")) { }
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task WindowEndCancelsInFlightWorkAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-daily-deadline-");
        try
        {
            var clock = new TestClock("2026-11-29T21:59:59+08:00");
            var settings = new DailyScheduleSettings { OnlineEnabled = true };
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actions = new List<DailyScheduleAction>();
            var runner = new DailyScheduleRunner(Path.Combine(root.FullName, "schedule.json"), async (decision, token) =>
            {
                actions.Add(decision.Action);
                if (decision.Action == DailyScheduleAction.Start)
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
            }, NoOpAppLogger.Instance, clock);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var running = runner.TickAsync(settings, lifetime.Token);
            await entered.Task.WaitAsync(lifetime.Token).ConfigureAwait(false);
            clock.Set("2026-11-29T22:00:01+08:00");
            await runner.TickAsync(settings, lifetime.Token).ConfigureAwait(false);
            await running.WaitAsync(lifetime.Token).ConfigureAwait(false);
            await runner.TickAsync(settings, lifetime.Token).ConfigureAwait(false);
            await runner.TickAsync(settings, lifetime.Token).ConfigureAwait(false);
            Require(actions.SequenceEqual([DailyScheduleAction.Start, DailyScheduleAction.Exit]),
                "Closing the window cancels an in-flight start, then dispatches one exit.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task DamagedStateIsPreservedAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-daily-corrupt-");
        try
        {
            var path = Path.Combine(root.FullName, "schedule.json");
            File.WriteAllText(path, "{bad");
            var dispatched = false;
            var runner = new DailyScheduleRunner(path, (_, _) => { dispatched = true; return Task.CompletedTask; },
                NoOpAppLogger.Instance, new TestClock("2026-11-29T08:00:00+08:00"));
            var settings = new DailyScheduleSettings { OnlineEnabled = true };
            try
            {
                await runner.TickAsync(settings).ConfigureAwait(false);
                throw new Exception("Expected the invalid journal to block dispatch.");
            }
            catch (InvalidDataException) { }
            Require(!dispatched && File.ReadAllText(path) == "{bad", "A corrupt journal is preserved for recovery.");
            File.Delete(path);
            await runner.TickAsync(settings).ConfigureAwait(false);
            Require(dispatched, "The runner resumes after the corrupt state is removed.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task DamagedStateCannotBlockManualStopAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-daily-stop-");
        try
        {
            var runtime = new Runtime();
            var worker = Guid.NewGuid();
            var profile = new AccountProfile(worker, "fixture", "", null)
                { Schedule = new DailyScheduleSettings { OnlineEnabled = true } };
            var path = Path.Combine(root.CreateSubdirectory(worker.ToString("N")).FullName, "daily-schedule.json");
            File.WriteAllText(path, "{bad");
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance);
            await schedules.ManualAsync(profile, start: false, CancellationToken.None).ConfigureAwait(false);
            Require(runtime.Actions.SequenceEqual(["stop"]) && File.ReadAllText(path) == "{bad",
                "Invalid persisted state never prevents explicit stop or gets overwritten by it.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task BatchActionsIsolateFailuresAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-batch-worker-");
        try
        {
            var clock = new TestClock("2026-11-29T23:00:00+08:00");
            var runtime = new Runtime();
            var paused = new AccountProfile(Guid.NewGuid(), "closed-window", "", null)
                { Schedule = new DailyScheduleSettings { OnlineEnabled = true } };
            var independent = new AccountProfile(Guid.NewGuid(), "ready", "", null);
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            var failures = await schedules.RunBatchAsync([paused, independent], start: true, CancellationToken.None)
                .ConfigureAwait(false);
            Require(failures.Length == 1 && failures[0].Contains("closed-window") && runtime.Actions.SequenceEqual(["start"]),
                "An ineligible worker does not block other selected starts.");
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class TestClock(string initial) : TimeProvider
    {
        private long _ticks = DateTimeOffset.Parse(initial).UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Set(string time) => Interlocked.Exchange(ref _ticks, DateTimeOffset.Parse(time).UtcTicks);
    }

    private sealed class Runtime : IAccountRuntime, IScheduledGame
    {
        public List<string> Actions { get; } = [];
        public List<string> Lifecycle { get; } = [];
        public bool FailNextLogin { get; set; }
        public AccountWorkerView Get(Guid id) => new("fixture");
        public Task RefreshAsync(Guid id, CancellationToken token) => Task.CompletedTask;
        public Task StartAsync(Guid id, CancellationToken token) { Actions.Add("start"); Lifecycle.Add("start"); return Task.CompletedTask; }
        public Task StopAsync(Guid id, CancellationToken token) { Actions.Add("stop"); Lifecycle.Add("stop"); return Task.CompletedTask; }
        public Task StopAllAsync(CancellationToken token) => Task.CompletedTask;
        public Task LoginAsync(Guid id, CancellationToken token)
        {
            Lifecycle.Add("login");
            if (!FailNextLogin) return Task.CompletedTask;
            FailNextLogin = false;
            throw new IOException("Fixture login failed.");
        }
        public Task ExitAsync(Guid id, CancellationToken token) { Lifecycle.Add("exit"); return Task.CompletedTask; }
    }

    private static void Require(bool valid, string detail)
    {
        if (!valid) throw new InvalidOperationException(detail);
    }
}
