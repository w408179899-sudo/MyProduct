using Wow.Application.Scheduling;


internal static class DailyScheduleTests
{
    internal sealed class Clock : TimeProvider
    {
        private readonly object _sync = new();
        private DateTimeOffset _now;
        public Clock(string time) { _now = At(time); }
        public override DateTimeOffset GetUtcNow() { lock (_sync) return _now.ToUniversalTime(); }
        public void Set(string time) { lock (_sync) _now = At(time); }
    }
    internal static DateTimeOffset At(string time) => DateTimeOffset.Parse(time + "+08:00");
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    internal static Task WindowsAndMidnightAsync()
    {
        var multi = new DailyScheduleSettings
        {
            OnlineEnabled = true, OnlineEnd = "12:00",
            AdditionalWindows = [new("22:00", "02:00"), new("12:00", "14:00"), new("02:00", "03:00")]
        }.Normalize();
        DateTimeOffset Today(string time) => At("2026-10-30T" + time);
        Check(DailySchedule.Window(multi, Today("12:00")) == (true, Today("08:00")), "adjacent windows stay online");
        Check(DailySchedule.Window(multi, Today("02:30")) == (true, Today("22:00").AddDays(-1)), "overnight chain");
        Check(DailySchedule.Window(multi, Today("14:00")) == (false, Today("14:00")), "gap");
        Check(DailySchedule.NextResume(multi, Today("10:00")) == Today("22:00"), "resume skips shared edges");
        Check(DailySchedule.NextOccurrence(multi, Today("23:00"))?.Occurrence == Today("03:00").AddDays(1), "next day exit");
        foreach (var extra in new DailyWindow[] { new("01:00","05:00"), new("07:00","15:00"), new("08:00","12:00") })
        {
            var bad = multi.Clone();
            bad.AdditionalWindows!.Add(extra);
            try { bad.Normalize(); throw new InvalidOperationException("overlap accepted"); }
            catch (FormatException) { }
        }
        var full = new DailyScheduleSettings { OnlineEnabled = true, AdditionalWindows = [new("22:00", "08:00")] }.Normalize();
        Check(DailySchedule.NextOccurrence(full, Today("09:00")) is null &&
            DailySchedule.Window(full, Today("09:00")) == DailySchedule.Window(full, Today("23:00")), "continuous day");
        var settings = new DailyScheduleSettings { OnlineEnabled = true };
        foreach (var (time, online) in new[] { ("07:59:59", false), ("08:00:00", true), ("21:59:59", true), ("22:00:00", false) })
            Check(DailySchedule.Window(settings, At("2026-10-30T" + time)).Online == online, "daytime boundary " + time);
        settings.OnlineStart = "22:00"; settings.OnlineEnd = "08:00";
        Check(DailySchedule.Window(settings, At("2026-10-31T00:05:00")) == (true, At("2026-10-30T22:00:00")), "midnight retains previous evening's occurrence");
        Check(!DailySchedule.Window(settings, At("2026-10-31T08:00:00")).Online, "overnight end is exclusive");
        Check(DailySchedule.Window(settings, At("2026-10-30T23:00:00").ToUniversalTime()).Online, "same instant uses Beijing time regardless of caller offset");
        return Task.CompletedTask;
    }

    internal static Task FixedSlotsAndOfflinePriorityAsync()
    {
        var settings = new DailyScheduleSettings { OnlineEnabled = true, RestartEnabled = true, RestartTimes = ["10:00", "18:00", "22:00"] };
        var state = new DailyScheduleState { LastOnlineStart = At("2026-10-30T08:00:00") };
        var due = DailySchedule.Decide(settings, state, At("2026-10-30T09:59:59"), At("2026-10-30T10:00:12"));
        Check(due == new DailyScheduleDecision(DailyScheduleAction.Restart, At("2026-10-30T10:00:00")), "delayed poll observes fixed slot once");
        DailySchedule.Record(state, due!);
        Check(DailySchedule.Decide(settings, state, At("2026-10-30T09:59:59"), At("2026-10-30T10:00:30")) == null, "persisted completion rejects duplicate slot");
        Check(DailySchedule.Decide(settings, state, At("2026-10-30T21:59:59"), At("2026-10-30T22:00:00"))?.Action == DailyScheduleAction.Exit, "offline beats simultaneous restart");
        Check(DailySchedule.Decide(settings, state, At("2026-10-30T12:00:00"), At("2026-10-30T12:00:01")) == null, "late opening does not replay morning slot");
        Check(DailySchedule.Decide(settings, state, At("2026-10-30T12:00:00"), At("2026-10-30T11:59:00")) == null, "clock rollback cannot replay fixed login");
        return Task.CompletedTask;
    }

    internal static Task ManualStopAndNextDayAsync()
    {
        var settings = new DailyScheduleSettings { OnlineEnabled = true, RestartEnabled = true, RestartTimes = ["10:00"] };
        var resume = DailySchedule.NextResume(settings, At("2026-10-30T09:00:00"));
        Check(resume == At("2026-10-31T08:00:00"), "manual stop suppresses remaining daily window, including fixed restarts");
        var state = new DailyScheduleState { ManualResumeAt = resume };
        Check(DailySchedule.Decide(settings, state, At("2026-10-30T09:59:59"), At("2026-10-30T10:00:01")) == null, "fixed restart cannot undo manual stop");
        Check(DailySchedule.Decide(settings, state, At("2026-10-31T07:59:59"), resume!.Value)?.Action == DailyScheduleAction.Start, "next daily window releases pause");
        settings.OnlineEnabled = false;
        Check(DailySchedule.NextResume(settings, At("2026-10-30T09:00:00")) == At("2026-10-30T10:00:00"), "standalone fixed login is next planned online event");
        return Task.CompletedTask;
    }

    internal static Task NextOccurrenceFollowsTheWindowAsync()
    {
        var settings = new DailyScheduleSettings { OnlineEnabled = true, RestartEnabled = true, RestartTimes = ["22:00"] };
        Check(DailySchedule.NextOccurrence(settings, At("2026-10-30T21:55:00")) ==
            new DailyScheduleDecision(DailyScheduleAction.Exit, At("2026-10-30T22:00:00")), "closing the window wins over a matching restart");
        settings.OnlineStart = "22:00";
        settings.OnlineEnd = "08:00";
        settings.RestartTimes = ["02:10", "21:00"];
        Check(DailySchedule.NextOccurrence(settings, At("2026-10-30T23:55:00")) ==
            new DailyScheduleDecision(DailyScheduleAction.Restart, At("2026-10-31T02:10:00")), "a restart can be the next event across midnight");
        Check(DailySchedule.NextOccurrence(settings, At("2026-10-30T20:00:00")) ==
            new DailyScheduleDecision(DailyScheduleAction.Start, At("2026-10-30T22:00:00")), "restart outside the window is excluded");
        settings.OnlineStart = "08:00";
        settings.OnlineEnd = "22:00";
        settings.UtcOffset = TimeSpan.FromMinutes(330);
        var now = new DateTimeOffset(2026, 10, 30, 2, 0, 0, TimeSpan.Zero);
        Check(DailySchedule.NextOccurrence(settings, now) is { Action: DailyScheduleAction.Start } upcoming &&
            upcoming.Occurrence.Offset == settings.UtcOffset && upcoming.Occurrence.Hour == 8, "preview uses the saved offset");
        return Task.CompletedTask;
    }

    internal static Task ValidationAndCloneAsync()
    {
        var input = new DailyScheduleSettings { RestartEnabled = true, RestartTimes = ["18:00", "10:00", "10:00"] };
        Check(input.Normalize().RestartTimes.SequenceEqual(new[] { "10:00", "18:00" }), "fixed times canonicalized and deduplicated");
        var clone = input.Clone();
        clone.RestartTimes.Clear();
        Check(input.RestartTimes.Count == 3, "schedule clones cannot mutate the original settings");
        foreach (var invalid in new[] { "24:00", "10:61", "bad", "8:00" })
        {
            try { new DailyScheduleSettings { OnlineEnabled = true, OnlineStart = invalid }.Normalize(); throw new InvalidOperationException("accepted " + invalid); }
            catch (FormatException) { }
        }
        try { new DailyScheduleSettings { OnlineEnabled = true, OnlineStart = "08:00", OnlineEnd = "08:00" }.Normalize(); throw new InvalidOperationException("ambiguous full day accepted"); }
        catch (FormatException) { }
        Check(DailySchedule.Decide(new(), new(), At("2026-10-30T07:00:00"), At("2026-10-30T10:00:00")) == null, "legacy default has no schedule actions");
        return Task.CompletedTask;
    }
}
