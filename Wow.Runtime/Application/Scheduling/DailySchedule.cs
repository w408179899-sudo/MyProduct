

namespace Wow.Application.Scheduling;

public enum DailyScheduleAction { Start, Exit, Restart }
public sealed record DailyScheduleDecision(DailyScheduleAction Action, DateTimeOffset Occurrence);

public sealed class DailyScheduleState
{
    public DateTimeOffset? LastOnlineStart { get; set; }
    public DateTimeOffset? LastOfflineStart { get; set; }
    public DateTimeOffset? LastRestart { get; set; }
    public DateTimeOffset? ManualResumeAt { get; set; }
}

/// <summary>Computes daily action times from a window, restart slots, and completion state.</summary>
public static class DailySchedule
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static DateTimeOffset At(DateTimeOffset day, TimeOnly time) =>
        new(day.Year, day.Month, day.Day, time.Hour, time.Minute, 0, day.Offset);

    public static (bool Online, DateTimeOffset Boundary) Window(DailyScheduleSettings settings, DateTimeOffset now)
    {
        now = now.ToOffset(settings.UtcOffset);
        var start = At(now, DailyScheduleSettings.Parse(settings.OnlineStart));
        var end = At(now, DailyScheduleSettings.Parse(settings.OnlineEnd));
        if (end <= start) end = end.AddDays(1);
        if (now < start) { start = start.AddDays(-1); end = end.AddDays(-1); }
        return now < end ? (true, start) : (false, end);
    }

    public static DateTimeOffset? NextResume(DailyScheduleSettings settings, DateTimeOffset now)
    {
        now = now.ToOffset(settings.UtcOffset);
        if (settings.OnlineEnabled)
        {
            var next = At(now, DailyScheduleSettings.Parse(settings.OnlineStart));
            return next > now ? next : next.AddDays(1);
        }
        if (!settings.RestartEnabled) return null;
        return settings.RestartTimes.Select(DailyScheduleSettings.Parse)
            .Select(t => At(now, t) is var at && at > now ? at : At(now, t).AddDays(1)).Min();
    }

    public static DailyScheduleDecision? NextOccurrence(DailyScheduleSettings settings, DateTimeOffset now)
    {
        var local = now.ToOffset(settings.UtcOffset);
        DailyScheduleDecision? next = null;
        if (settings.OnlineEnabled)
        {
            var online = Window(settings, now).Online;
            next = new(online ? DailyScheduleAction.Exit : DailyScheduleAction.Start,
                NextTime(online ? settings.OnlineEnd : settings.OnlineStart));
        }

        if (settings.RestartEnabled)
            foreach (var slot in settings.RestartTimes)
            {
                var at = NextTime(slot);
                if ((!settings.OnlineEnabled || Window(settings, at).Online) && (next is null || at <= next.Occurrence))
                    next = new(DailyScheduleAction.Restart, at);
            }
        return next;

        DateTimeOffset NextTime(string text)
        {
            var today = At(local, DailyScheduleSettings.Parse(text));
            return today > local ? today : today.AddDays(1);
        }
    }

    public static DailyScheduleDecision? Decide(DailyScheduleSettings settings, DailyScheduleState state,
        DateTimeOffset observedAt, DateTimeOffset now)
    {
        if (!settings.Enabled || state.ManualResumeAt > now) return null;
        if (settings.OnlineEnabled)
        {
            var window = Window(settings, now);
            if (!window.Online)
                return state.LastOfflineStart == window.Boundary ? null : new(DailyScheduleAction.Exit, window.Boundary);
        }
        if (settings.RestartEnabled && now >= observedAt)
        {
            // Only occurrences observed after the current application's start can trigger a restart.
            var local = now.ToOffset(settings.UtcOffset);
            var due = settings.RestartTimes.Select(DailyScheduleSettings.Parse)
                .SelectMany(t => new[] { At(local, t), At(local.AddDays(-1), t) })
                .Where(t => t > observedAt && t <= now && (!state.LastRestart.HasValue || t > state.LastRestart.Value))
                .Where(t => !settings.OnlineEnabled || Window(settings, t).Online)
                .OrderDescending().FirstOrDefault();
            if (due != default) return new(DailyScheduleAction.Restart, due);
        }
        if (settings.OnlineEnabled && Window(settings, now) is var online && online.Online && state.LastOnlineStart != online.Boundary)
            return new(DailyScheduleAction.Start, online.Boundary);
        return null;
    }

    public static void Record(DailyScheduleState state, DailyScheduleDecision decision)
    {
        switch (decision.Action)
        {
            case DailyScheduleAction.Start: state.LastOnlineStart = decision.Occurrence; break;
            case DailyScheduleAction.Exit: state.LastOfflineStart = decision.Occurrence; break;
            case DailyScheduleAction.Restart: state.LastRestart = decision.Occurrence; break;
        }
    }
}
