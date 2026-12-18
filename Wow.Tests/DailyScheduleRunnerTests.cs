using System.Text.Json;
using Wow.Infrastructure.Config;
using Wow.Application.Accounts;
using Wow.Application.Hunting;
using Wow.Core.Hunting;
using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;

namespace Wow.Tests;

internal static class DailyScheduleRunnerTests
{
    public static async Task OnlineRestSwitchAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var events = new List<string>();
        var idle = false;
        var starts = 0;
        await OnlineRest.RunAsync(() => idle ? DailyScheduleAction.Rest : DailyScheduleAction.Start, () => true, ct =>
        {
            events.Add("work");
            idle = true;
            return ++starts == 2 ? Task.CompletedTask : Task.Delay(Timeout.Infinite, ct);
        }, ct =>
        {
            events.Add("rest");
            idle = false;
            return Task.Delay(Timeout.Infinite, ct);
        }, ct =>
        {
            events.Add("release");
            return Task.CompletedTask;
        }, timeout.Token);
        Require(events.SequenceEqual(["work", "release", "rest", "release", "work"]),
            "Drain work and release input on both schedule transitions.");
    }

    public static async Task OnlineRestTimingAsync()
    {
        var clock = new TestClock("2026-12-15T12:00:00+08:00");
        var rest = new OnlineRest(clock);
        var uses = 0;
        var jumps = 0;
        async Task Tick()
        {
            await rest.ActIfDueAsync(_ => Task.FromResult(++jumps > 0), NoOpAppLogger.Instance);
            await rest.TryHearthstoneAsync(() => Task.FromResult(++uses == 1 ? HearthstoneUseResult.Sent :
                HearthstoneUseResult.AtBindPoint), NoOpAppLogger.Instance);
        }
        await Tick();
        clock.Set("2026-12-15T12:00:29+08:00");
        await Tick();
        Require(uses == 1 && !rest.Arrived, "A click alone cannot confirm arrival or trigger a second click.");
        clock.Set("2026-12-15T12:06:00+08:00");
        await Tick();
        Require(jumps == 0, "A sent hearthstone must not enable jumps before arrival.");
        Require(rest.Arrived, "Confirm the bind point.");
        clock.Set("2026-12-15T12:08:59+08:00");
        await Tick();
        Require(jumps == 0, "No early jump.");
        clock.Set("2026-12-15T12:11:00+08:00");
        await Tick();
        await Tick();
        Require(jumps == 1 && uses == 2, "One jump per interval, no repeated hearth.");
        clock.Set("2026-12-15T12:16:00+08:00");
        await Tick();
        Require(jumps == 2, "Reschedule every jump.");

        rest = new OnlineRest(clock);
        clock.Set("2026-12-15T12:22:00+08:00");
        await rest.ActIfDueAsync(_ => Task.FromResult(++jumps > 0), NoOpAppLogger.Instance);
        Require(jumps == 2 && !rest.Arrived, "A new rest needs its own arrival confirmation.");
    }

    private sealed class RestRandom(params int[] choices) : Random
    {
        private int _index;
        public override int Next(int maxValue)
        {
            var choice = choices[_index++];
            Require(choice >= 0 && choice < maxValue, "Invalid key choice");
            return choice;
        }
        public override int Next(int minValue, int maxValue)
        {
            Require(minValue == 180 && maxValue == 301, "Rest action interval");
            return minValue;
        }
    }

    public static async Task OnlineRestPairedKeysAsync()
    {
        var clock = new TestClock("2026-12-15T12:00:00+08:00");
        var end = clock.GetUtcNow().AddMinutes(34);
        var rest = new OnlineRest(clock, new RestRandom(1, 1, 1, 0, 0, 2, 1, 1, 1), () => end);
        var keys = new List<string>();
        await rest.TryHearthstoneAsync(() => Task.FromResult(HearthstoneUseResult.AtBindPoint), NoOpAppLogger.Instance);
        async Task Tick(int minute, int second = 0, bool success = true)
        {
            clock.Set($"2026-12-15T12:{minute:00}:{second:00}+08:00");
            await rest.ActIfDueAsync(key =>
            {
                if (success) keys.Add(key);
                else Require(key == "D", "Failed closing key");
                return Task.FromResult(success);
            }, NoOpAppLogger.Instance);
        }
        await Tick(2, 59);
        Require(keys.Count == 0, "Nothing before three minutes");
        await Tick(3);
        await Tick(6);
        await Tick(9);
        await Tick(12, success: false);
        await Tick(12, 2);
        Require(keys.SequenceEqual(["A", "Space", "Space"]), "Spaces or rejection changed pending pair");
        await Tick(12, 3);
        for (int i = 15; i <= 30; i += 3) await Tick(i, 3);
        Require(keys.SequenceEqual(["A", "Space", "Space", "D", "D", "Space", "Space", "Space", "A", "Space"]),
            "Reverse pair, space cap and no new pair near the end");
        await Tick(34);
        Require(keys.Count == 10, "No dispatch outside rest");

        var ending = new OnlineRest(clock, new RestRandom(2), () => end.AddMinutes(9));
        await ending.TryHearthstoneAsync(() => Task.FromResult(HearthstoneUseResult.AtBindPoint), NoOpAppLogger.Instance);
        foreach (var minute in new[] { 37, 40 })
        {
            clock.Set($"2026-12-15T12:{minute:00}:00+08:00");
            await ending.ActIfDueAsync(k => { keys.Add(k); return Task.FromResult(true); }, NoOpAppLogger.Instance);
        }
        Require(keys.TakeLast(2).SequenceEqual(["D", "A"]), "Close pair at the last opportunity");
    }

    public static Task RestValidationAsync()
    {
        var schedule = new DailyScheduleSettings { OnlineEnabled = true, OnlineRest = true, OnlineStart = "06:00",
            OnlineEnd = "12:00", AdditionalWindows = [new("13:00", "17:00"), new("18:00", "23:59")] };
        schedule.RestWindows = DailySchedule.RestDefaults(schedule);
        Require(schedule.RestWindows is [{ Start: "12:00", End: "13:00" }, { Start: "17:00", End: "18:00" },
            { Start: "23:59", End: "06:00" }], "Seed all gaps, including the overnight window.");
        var saved = schedule.Normalize();
        schedule.RestWindows.Clear();
        Require(saved.RestWindows?.Count == 3, "Rest rows must be independent copies.");
        foreach (var bad in new DailyWindow[] { new("05:59","06:01"), new("12:10","12:40"), new("23:00","07:00") })
        {
            var draft = saved.Clone();
            draft.RestWindows!.Add(bad);
            try { draft.Normalize(); throw new InvalidOperationException("Rest overlap accepted."); }
            catch (FormatException) { }
        }
        Require(saved.OnlineRest && !saved.OnlineEnabled && saved.Enabled, "Legacy double selection becomes online rest only.");
        saved.RestWindows = [new("09:00","10:00")];
        saved = saved.Normalize();
        Require(DailySchedule.IsResting(saved, DateTimeOffset.Parse("2026-12-15T09:15:00+08:00")),
            "Inactive upper times must not conflict.");
        var allDay = new DailyScheduleSettings { OnlineRest = true,
            RestWindows = [new("00:00","12:00"), new("12:00","00:00")] }.Normalize();
        var noon = DateTimeOffset.Parse("2026-12-15T12:00:00+08:00");
        Require(DailySchedule.IsResting(allDay, noon) && DailySchedule.NextResume(allDay, noon) > noon,
            "Adjacent all-day rest must respect manual stop.");
        saved.OnlineRest = false;
        saved.OnlineEnabled = true;
        Require(DailySchedule.Current(saved, DateTimeOffset.Parse("2026-12-15T12:00:00+08:00")).Action ==
            DailyScheduleAction.Exit, "Disabled rest must preserve the logout behavior.");
        return Task.CompletedTask;
    }

    public static async Task CustomRestAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-rest-window-");
        try
        {
            var clock = new TestClock("2026-12-15T12:15:00+08:00");
            var runtime = new Runtime();
            var settings = JsonSerializer.Deserialize<DailyScheduleSettings>(
                """{"OnlineEnabled":false,"OnlineRest":true,"OnlineStart":"06:00","OnlineEnd":"12:00","RestWindows":[{"Start":"12:30","End":"13:00"},{"Start":"23:59","End":"06:00"}]}""")!.Normalize();
            var profile = new AccountProfile(Guid.NewGuid(), "rest", "TestHunter", null) { Schedule = settings };
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            Require(!DailySchedule.IsResting(settings, clock.GetUtcNow()), "Outside rest, hunt normally.");
            Require(DailySchedule.NextOccurrence(settings, clock.GetUtcNow())?.Action == DailyScheduleAction.Rest,
                "Preview the next rest start.");
            await schedules.TickAsync([profile], default);
            clock.Set("2026-12-15T12:30:00+08:00");
            await schedules.TickAsync([profile], default);
            Require(runtime.Lifecycle.SequenceEqual(["login","start"]), "Continue online when the rest begins.");
            await schedules.ManualAsync(profile, false, default);
            await schedules.ManualAsync(profile, true, default);
            Require(runtime.Actions.Last() == "start", "Allow manual start while resting.");
            clock.Set("2026-12-15T13:00:00+08:00");
            await schedules.TickAsync([profile], default);
            Require(!runtime.Lifecycle.Contains("exit") && DailySchedule.Current(settings, clock.GetUtcNow()).Action ==
                DailyScheduleAction.Start, "Resume hunting without logging out.");
            clock.Set("2026-12-16T05:59:00+08:00");
            Require(DailySchedule.IsResting(settings, clock.GetUtcNow()), "Overnight rest.");
            Require(DailySchedule.NextOccurrence(settings, clock.GetUtcNow())?.Action == DailyScheduleAction.Start,
                "Resume at 06:00 without exiting.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task OnlineRestAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-rest-");
        try
        {
            var clock = new TestClock("2026-12-15T06:00:00+08:00");
            var runtime = new Runtime();
            var settings = JsonSerializer.Deserialize<DailyScheduleSettings>(
                """{"OnlineEnabled":true,"OnlineRest":true,"OnlineStart":"06:00","OnlineEnd":"12:00","AdditionalWindows":[{"Start":"13:00","End":"17:00"},{"Start":"18:00","End":"23:59"}]}""")!;
            var profile = new AccountProfile(Guid.NewGuid(), "fixture", "TestHunter", null) { Schedule = settings };
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            foreach (var time in new[] { "06:00", "12:00", "13:00", "17:00", "18:00", "23:59" })
            {
                clock.Set($"2026-12-15T{time}:00+08:00");
                Require(DailySchedule.IsResting(settings, clock.GetUtcNow()) == (time is "12:00" or "17:00" or "23:59"),
                    "Only the gaps are rest time.");
                await schedules.TickAsync([profile], CancellationToken.None);
            }
            Require(runtime.Lifecycle.SequenceEqual(["login", "start"]), "Online rest must keep the worker and game running through all three gaps.");
        }
        finally { root.Delete(recursive: true); }
    }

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
            Require(runtime.ScheduledStarts == 2, "首次定时启动和定时重启都不能触发手动清理。");
            Require(runtime.Resumed is { KillCount: 12, DeathCount: 1 } stats && stats.Started == DateTimeOffset.UnixEpoch,
                "定时重启应把原运行时长和统计交给新后台。");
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

    public static async Task WeeklyRestWhileManuallyStoppedAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-weekly-pause-");
        try
        {
            var clock = new TestClock("2026-12-18T23:55:00+08:00");
            var runtime = new Runtime();
            var profile = new AccountProfile(Guid.NewGuid(), "fixture", "", null)
            {
                Schedule = new DailyScheduleSettings { OnlineEnabled = true, OnlineEnd = "23:59" }
            };
            var schedules = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            var store = new WeeklyRestPlanStore(root.FullName, clock);
            await schedules.TickAsync([profile], default);
            await store.EnsureAsync([profile], NoOpAppLogger.Instance, default);
            string path = Path.Combine(root.FullName, profile.Id.ToString("N"), "weekly-rest.json");
            Require(File.Exists(path), "Automatic plan creation");
            var original = (await store.LoadAsync(profile.Id, DailySchedule.Offset, default))!;
            await schedules.ManualAsync(profile, false, default);
            clock.Set("2026-12-19T00:01:00+08:00");
            await store.EnsureAsync([profile], NoOpAppLogger.Instance, default);
            var rolled = JsonSerializer.Deserialize<WeeklyRestPlan>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Require(rolled.Days[0].Date == new DateOnly(2026,12,19) &&
                JsonSerializer.Serialize(original.Days.Skip(1)) == JsonSerializer.Serialize(rolled.Days.Take(6)), "Rollover while stopped");
            var reopened = new AccountWorkerSchedules(root.FullName, runtime, runtime, NoOpAppLogger.Instance, clock);
            await reopened.TickAsync([profile], default);
            Require(runtime.Lifecycle.SequenceEqual(["login", "start", "stop"]), "Planning must not wake a stopped account");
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
        public AccountRunStats? Resumed { get; private set; }
        public int ScheduledStarts { get; private set; }
        public AccountWorkerView Get(Guid id) => new("fixture", Started: DateTimeOffset.UnixEpoch,
            Active: Actions.LastOrDefault() == "start", KillCount: 12, DeathCount: 1);
        public Task RefreshAsync(Guid id, CancellationToken token) => Task.CompletedTask;
        public Task StartAsync(Guid id, CancellationToken token, AccountRunStats? resume = null, bool scheduled = false)
        {
            if (scheduled) ScheduledStarts++;
            Resumed = resume;
            Actions.Add("start");
            Lifecycle.Add("start");
            return Task.CompletedTask;
        }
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
