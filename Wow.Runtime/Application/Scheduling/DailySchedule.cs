

namespace Wow.Application.Scheduling;

public enum DailyScheduleAction { Start, Exit, Restart, Rest }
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
    public static bool IsResting(DailyScheduleSettings? settings, DateTimeOffset now) =>
        settings is { OnlineRest: true } && Current(settings, now).Action == DailyScheduleAction.Rest;

    // Older schedules only had a checkbox. Seed the editor with the gaps once.
    public static List<DailyWindow> RestDefaults(DailyScheduleSettings settings)
    {
        var edges = Edges([new(settings.OnlineStart, settings.OnlineEnd), .. settings.AdditionalWindows ?? []]).OrderBy(pair => pair.Key).ToArray();
        var gaps = new List<DailyWindow>();
        for (var i = 0; i < edges.Length; i++)
            if (!edges[i].Value)
                gaps.Add(new(DailyScheduleSettings.Format(edges[i].Key),
                    DailyScheduleSettings.Format(edges[(i + 1) % edges.Length].Key)));
        return gaps;
    }

    private static DateTimeOffset At(DateTimeOffset day, TimeOnly time) =>
        new(day.Year, day.Month, day.Day, time.Hour, time.Minute, 0, day.Offset);

    // On a validated schedule, matching start/end edges are continuous play.
    private static Dictionary<TimeOnly, bool> Edges(IEnumerable<DailyWindow> windows)
    {
        var edges = new Dictionary<TimeOnly, bool>();
        foreach (var window in windows)
        {
            Add(window.Start, true);
            Add(window.End, false);
        }
        return edges;

        void Add(string text, bool start)
        {
            var time = DailyScheduleSettings.Parse(text);
            if (!edges.TryAdd(time, start)) edges.Remove(time);
        }
    }

    private static Dictionary<TimeOnly, DailyScheduleAction> Transitions(DailyScheduleSettings settings)
    {
        if (settings.OnlineRest)
            return Edges(settings.RestWindows ?? RestDefaults(settings)).ToDictionary(pair => pair.Key,
                pair => pair.Value ? DailyScheduleAction.Rest : DailyScheduleAction.Start);
        return Edges([new(settings.OnlineStart, settings.OnlineEnd), .. settings.AdditionalWindows ?? []])
            .ToDictionary(pair => pair.Key, pair => pair.Value ? DailyScheduleAction.Start : DailyScheduleAction.Exit);
    }

    public static DailyScheduleDecision Current(DailyScheduleSettings settings, DateTimeOffset now)
    {
        now = now.ToOffset(settings.UtcOffset);
        var latest = new DailyScheduleDecision(settings.OnlineRest ? DailyScheduleAction.Rest : DailyScheduleAction.Start,
            DateTimeOffset.MinValue);
        foreach (var (time, action) in Transitions(settings))
        {
            var at = At(now, time);
            if (at > now) at = at.AddDays(-1);
            if (at > latest.Occurrence) latest = new(action, at);
        }
        return latest;
    }

    public static (bool Online, DateTimeOffset Boundary) Window(DailyScheduleSettings settings, DateTimeOffset now)
    {
        var current = Current(settings, now);
        return (current.Action == DailyScheduleAction.Start, current.Occurrence);
    }

    public static DateTimeOffset? NextResume(DailyScheduleSettings settings, DateTimeOffset now)
    {
        now = now.ToOffset(settings.UtcOffset);
        if (settings.HasWindows)
        {
            var starts = Transitions(settings).Where(edge => edge.Value == DailyScheduleAction.Start).Select(edge => edge.Key);
            // With continuous rest there is no hunting boundary to clear a manual stop.
            if (settings.OnlineRest && !starts.Any()) return DateTimeOffset.MaxValue;
            // For 24-hour coverage, a manual stop lasts until the first configured start.
            return starts.DefaultIfEmpty(settings.OnlineRest ? default : DailyScheduleSettings.Parse(settings.OnlineStart))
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
        if (settings.HasWindows)
        {
            foreach (var (time, action) in Transitions(settings))
            {
                var at = NextTime(time);
                if (next is null || at < next.Occurrence)
                    next = new(action, at);
            }
        }

        if (settings.RestartEnabled)
            foreach (var slot in settings.RestartTimes)
            {
                var at = NextTime(DailyScheduleSettings.Parse(slot));
                if ((!settings.HasWindows || Window(settings, at).Online) && (next is null || at <= next.Occurrence))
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
        var current = settings.HasWindows ? Current(settings, now) : null;
        if (current is { Action: not DailyScheduleAction.Start })
            return state.LastOfflineStart == current.Occurrence ? null : current;
        if (settings.RestartEnabled && now >= observedAt)
        {
            // Only occurrences observed after the current application's start can trigger a restart.
            var local = now.ToOffset(settings.UtcOffset);
            var due = settings.RestartTimes.Select(DailyScheduleSettings.Parse)
                .SelectMany(t => new[] { At(local, t), At(local.AddDays(-1), t) })
                .Where(t => t > observedAt && t <= now && (!state.LastRestart.HasValue || t > state.LastRestart.Value))
                .Where(t => current is null || t >= current.Occurrence)
                .OrderDescending().FirstOrDefault();
            if (due != default) return new(DailyScheduleAction.Restart, due);
        }
        if (current is not null && state.LastOnlineStart != current.Occurrence)
            return current;
        return null;
    }

    public static void Record(DailyScheduleState state, DailyScheduleDecision decision)
    {
        switch (decision.Action)
        {
            case DailyScheduleAction.Start: state.LastOnlineStart = decision.Occurrence; break;
            case DailyScheduleAction.Rest:
            case DailyScheduleAction.Exit: state.LastOfflineStart = decision.Occurrence; break;
            case DailyScheduleAction.Restart: state.LastRestart = decision.Occurrence; break;
        }
    }
}
