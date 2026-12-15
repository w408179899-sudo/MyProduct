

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

    // On a validated schedule, matching start/end edges are continuous play.
    private static Dictionary<TimeOnly, bool> Edges(DailyScheduleSettings settings)
    {
        var edges = new Dictionary<TimeOnly, bool>();
        Add(settings.OnlineStart, true);
        Add(settings.OnlineEnd, false);
        if (settings.AdditionalWindows is { } windows)
            foreach (var window in windows)
            {
                Add(window.Start, true);
                Add(window.End, false);
            }
        return edges;

        void Add(string text, bool online)
        {
            var time = DailyScheduleSettings.Parse(text);
            if (!edges.TryAdd(time, online)) edges.Remove(time);
        }
    }

    public static (bool Online, DateTimeOffset Boundary) Window(DailyScheduleSettings settings, DateTimeOffset now)
    {
        now = now.ToOffset(settings.UtcOffset);
        (bool Online, DateTimeOffset Boundary) latest = (true, DateTimeOffset.MinValue);
        foreach (var (time, online) in Edges(settings))
        {
            var at = At(now, time);
            if (at > now) at = at.AddDays(-1);
            if (at > latest.Boundary) latest = (online, at);
        }
        return latest;
    }

    public static DateTimeOffset? NextResume(DailyScheduleSettings settings, DateTimeOffset now)
    {
        now = now.ToOffset(settings.UtcOffset);
        if (settings.OnlineEnabled)
        {
            var starts = Edges(settings).Where(edge => edge.Value).Select(edge => edge.Key);
            // For 24-hour coverage, a manual stop lasts until the first configured start.
            return starts.DefaultIfEmpty(DailyScheduleSettings.Parse(settings.OnlineStart))
                .Select(time => At(now, time)).Select(at => at > now ? at : at.AddDays(1)).Min();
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
            foreach (var (time, online) in Edges(settings))
            {
                var at = NextTime(time);
                if (next is null || at < next.Occurrence)
                    next = new(online ? DailyScheduleAction.Start : DailyScheduleAction.Exit, at);
            }
        }

        if (settings.RestartEnabled)
            foreach (var slot in settings.RestartTimes)
            {
                var at = NextTime(DailyScheduleSettings.Parse(slot));
                if ((!settings.OnlineEnabled || Window(settings, at).Online) && (next is null || at <= next.Occurrence))
                    next = new(DailyScheduleAction.Restart, at);
            }
        return next;

        DateTimeOffset NextTime(TimeOnly time)
        {
            var today = At(local, time);
            return today > local ? today : today.AddDays(1);
        }
    }

    public static DailyScheduleDecision? Decide(DailyScheduleSettings settings, DailyScheduleState state,
        DateTimeOffset observedAt, DateTimeOffset now)
    {
        if (!settings.Enabled || state.ManualResumeAt > now) return null;
        var window = settings.OnlineEnabled ? Window(settings, now) : default;
        if (settings.OnlineEnabled)
        {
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
                .Where(t => !settings.OnlineEnabled || t >= window.Boundary)
                .OrderDescending().FirstOrDefault();
            if (due != default) return new(DailyScheduleAction.Restart, due);
        }
        if (settings.OnlineEnabled && state.LastOnlineStart != window.Boundary)
            return new(DailyScheduleAction.Start, window.Boundary);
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
