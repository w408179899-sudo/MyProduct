using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Accounts;

namespace Wow.Infrastructure.Config;

internal sealed class WorkerRhythmSettings(string path, JsonAccountProfileStore accounts, AccountProfile initial, IAppLogger logger,
    WeeklyRestPlanStore plans)
{
    private HuntRhythm _current = initial.Rhythm ?? new();
    private DailyScheduleSettings? _schedule = initial.Schedule?.Normalize();
    private DateTime _stamp;
    private readonly object _sync = new();

    private DailyScheduleSettings? Schedule()
    {
        Reload();
        if (_schedule is not { OnlineRest: true }) return _schedule;
        return plans.ResolveAsync(initial.Id, _schedule, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal DailyScheduleAction ScheduledAction()
    {
        lock (_sync)
        {
            var schedule = Schedule();
            return schedule is { HasWindows: true }
                ? DailySchedule.Current(schedule, plans.UtcNow).Action
                : DailyScheduleAction.Start;
        }
    }
    private bool _logged;

    internal DateTimeOffset? RestUntil()
    {
        lock (_sync)
        {
            var schedule = Schedule();
            var now = plans.UtcNow;
            return DailySchedule.IsResting(schedule, now) ? DailySchedule.NextResume(schedule!, now) : null;
        }
    }

    internal HuntRhythm Read()
    {
        lock (_sync) return Reload();
    }

    private HuntRhythm Reload()
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            if (stamp != _stamp)
            {
                var account = accounts.ReadPublished().SingleOrDefault(item => item.Id == initial.Id);
                if (account is not null)
                {
                    _schedule = account.Schedule?.Normalize();
                    _current = account.Rhythm ?? new();
                }
                _stamp = stamp;
                _logged = false;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            if (!_logged) logger.Warn("hunt.rhythm.reload_failed", new Dictionary<string, object?> { ["error"] = error.Message });
            _logged = true;
        }
        return _current;
    }
}
