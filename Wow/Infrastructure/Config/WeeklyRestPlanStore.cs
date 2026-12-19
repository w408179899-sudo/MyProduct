using System.Collections.Concurrent;
using System.Text.Json;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Application.Scheduling;

namespace Wow.Infrastructure.Config;

internal sealed class WeeklyRestPlanStore(string workers, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConcurrentDictionary<Guid, (TimeSpan Offset, DateTimeOffset Until)> _checked = new();

    internal DateTimeOffset UtcNow => clock.GetUtcNow();

    private sealed record Calendar(TimeSpan Offset, DateOnly Day, DateTime Stamp, DailyScheduleDecision[] Edges);
    private readonly ConcurrentDictionary<Guid, Calendar> _calendars = new();

    internal async Task<DailyScheduleSettings> ResolveAsync(Guid id, DailyScheduleSettings settings, CancellationToken token)
    {
        if (!settings.OnlineRest) return settings;
        var offset = settings.UtcOffset;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(offset).DateTime);
        var path = PlanPath(id);
        var stamp = File.GetLastWriteTimeUtc(path);
        if (!_calendars.TryGetValue(id, out var calendar) || calendar.Day != today ||
            calendar.Offset != offset || calendar.Stamp != stamp)
        {
            var plan = await LoadAsync(id, offset, token).ConfigureAwait(false);
            calendar = new Calendar(offset, today, stamp, plan?.Transitions() ?? []);
            _calendars[id] = calendar;
        }
        var resolved = settings.Clone();
        resolved.RestTransitions = calendar.Edges;
        return resolved;
    }

    internal async Task EnsureAsync(IEnumerable<AccountProfile> accounts, IAppLogger logger, CancellationToken token, bool workerStarted = false)
    {
        foreach (var account in accounts)
        {
            token.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            var offset = account.Schedule?.UtcOffset ?? DailySchedule.Offset;
            if (!workerStarted && _checked.TryGetValue(account.Id, out var last) && last.Offset == offset && now < last.Until) continue;
            try
            {
                await ReadOrGenerateAsync(account.Id, offset, token, workerStarted).ConfigureAwait(false);
                var tomorrow = now.ToOffset(offset).Date.AddDays(1);
                _checked[account.Id] = (offset, new DateTimeOffset(tomorrow, offset));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                _checked[account.Id] = (offset, now.AddMinutes(5));
                logger.Error("schedule.rest_plan_failed", error, new Dictionary<string, object?> { ["workerId"] = account.Id });
            }
        }
    }

    private string PlanPath(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Missing account ID.");
        string folder = Path.Combine(workers, id.ToString("N"));
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, "weekly-rest.json");
    }

    internal async Task ResetAsync(Guid id, TimeSpan offset, CancellationToken token)
    {
        var path = PlanPath(id);
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, token).ConfigureAwait(false);
        await SavePendingAsync(path + ".reset", id, offset, null, token).ConfigureAwait(false);
    }

    private async Task<WeeklyRestPlan> SavePendingAsync(string file, Guid id, TimeSpan offset, WeeklyRestPlan? old, CancellationToken token)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(offset).DateTime);
        var plan = WeeklyRestPlan.Roll(id, offset, today, old, Random.Shared);
        if (!plan.Valid(id)) throw new InvalidDataException("Invalid weekly rest plan.");
        if (!ReferenceEquals(plan, old))
            await AtomicJsonFile.WriteAsync(file, plan, Json, token).ConfigureAwait(false);
        return plan;
    }

    internal async Task<WeeklyRestPlan?> LoadPendingAsync(Guid id, TimeSpan offset, CancellationToken token)
    {
        var path = PlanPath(id);
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, token).ConfigureAwait(false);
        var reset = path + ".reset";
        if (!File.Exists(reset)) return null;
        var pending = await ReadAsync(reset, id, token).ConfigureAwait(false);
        return await SavePendingAsync(reset, id, offset, pending, token).ConfigureAwait(false);
    }

    internal Task<WeeklyRestPlan?> LoadAsync(Guid id, TimeSpan offset, CancellationToken token) =>
        ReadOrGenerateAsync(id, offset, token, workerStarted: false);

    private async Task<WeeklyRestPlan?> ReadOrGenerateAsync(Guid id, TimeSpan offset, CancellationToken token, bool workerStarted)
    {
        string path = PlanPath(id);
        string backup = path + ".bak";
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, token).ConfigureAwait(false);
        var reset = path + ".reset";
        bool pending = workerStarted && File.Exists(reset);
        // Older resets removed the active files and left a boolean marker.
        if (!workerStarted && File.Exists(reset) && !File.Exists(path) && !File.Exists(backup)) return null;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(offset).DateTime);
        var primary = pending ? null : await ReadAsync(path, id, token).ConfigureAwait(false);
        var copy = pending ? null : await ReadAsync(backup, id, token).ConfigureAwait(false);
        var old = pending ? await ReadAsync(reset, id, token).ConfigureAwait(false) : primary ?? copy;
        if (!pending && old == null && (AtomicJsonFile.Exists(path) || AtomicJsonFile.Exists(backup)))
            throw new InvalidDataException("No valid weekly rest plan. Existing files were preserved.");
        var plan = WeeklyRestPlan.Roll(id, offset, today, old, Random.Shared);
        if (!plan.Valid(id)) throw new InvalidDataException("Invalid weekly rest plan.");
        if (!ReferenceEquals(primary, plan))
            await AtomicJsonFile.WriteAsync(path, plan, Json, token).ConfigureAwait(false);
        if (!ReferenceEquals(old, plan) || copy?.Version != plan.Version || copy.UtcOffset != offset || copy.Days[0].Date != today)
            await AtomicJsonFile.WriteAsync(backup, plan, Json, token).ConfigureAwait(false);
        if (pending)
        {
            File.Delete(reset);
            _calendars.TryRemove(id, out _);
        }
        return plan;
    }

    private static async Task<WeeklyRestPlan?> ReadAsync(string file, Guid id, CancellationToken token)
    {
        if (!AtomicJsonFile.Exists(file)) return null;
        try
        {
            await using var input = AtomicJsonFile.OpenRead(file);
            var saved = await JsonSerializer.DeserializeAsync<WeeklyRestPlan>(input, Json, token).ConfigureAwait(false);
            return saved?.Valid(id) == true ? saved : null;
        }
        catch (JsonException) { return null; }
    }
}
