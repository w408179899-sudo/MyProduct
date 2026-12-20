using System.Collections.Concurrent;
using System.Text.Json;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Application.Scheduling;

namespace Wow.Infrastructure.Config;

internal sealed class WeeklyRestPlanStore(string workers, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConcurrentDictionary<Guid, (TimeSpan Offset, RestRules? Rules, DateTimeOffset Until)> _checked = new();

    internal DateTimeOffset UtcNow => clock.GetUtcNow();

    private sealed record Calendar(TimeSpan Offset, RestRules? Rules, DateOnly Day, DateTime Stamp, DailyScheduleDecision[] Edges);
    private readonly ConcurrentDictionary<Guid, Calendar> _calendars = new();

    internal async Task<DailyScheduleSettings> ResolveAsync(Guid id, DailyScheduleSettings settings, CancellationToken token)
    {
        if (!settings.OnlineRest) return settings;
        var offset = settings.UtcOffset;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(offset).DateTime);
        var path = PlanPath(id);
        var stamp = File.GetLastWriteTimeUtc(path);
        if (!_calendars.TryGetValue(id, out var calendar) || calendar.Day != today ||
            calendar.Rules != settings.RestRules || calendar.Offset != offset || calendar.Stamp != stamp)
        {
            var plan = await LoadAsync(id, offset, token, settings.RestRules).ConfigureAwait(false);
            calendar = new Calendar(offset, settings.RestRules, today, stamp, plan?.Transitions() ?? []);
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
            var rules = account.Schedule?.RestRules;
            if (!workerStarted && _checked.TryGetValue(account.Id, out var last) && last.Offset == offset && last.Rules == rules && now < last.Until) continue;
            try
            {
                await ReadOrGenerateAsync(account.Id, offset, token, workerStarted, rules).ConfigureAwait(false);
                var tomorrow = now.ToOffset(offset).Date.AddDays(1);
                _checked[account.Id] = (offset, rules, new DateTimeOffset(tomorrow, offset));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                _checked[account.Id] = (offset, rules, now.AddMinutes(5));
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

    internal async Task ResetAsync(Guid id, TimeSpan offset, CancellationToken token, RestRules? rules = null)
    {
        var path = PlanPath(id);
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, token).ConfigureAwait(false);
        await SavePendingAsync(path + ".reset", id, offset, null, token, rules).ConfigureAwait(false);
    }

    private async Task<WeeklyRestPlan> SavePendingAsync(string file, Guid id, TimeSpan offset, WeeklyRestPlan? old, CancellationToken token, RestRules? rules)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(offset).DateTime);
        var plan = WeeklyRestPlan.Roll(id, offset, today, old, Random.Shared, rules);
        if (!plan.Valid(id)) throw new InvalidDataException("Invalid weekly rest plan.");
        if (!ReferenceEquals(plan, old))
            await AtomicJsonFile.WriteAsync(file, plan, Json, token).ConfigureAwait(false);
        return plan;
    }

    internal async Task<WeeklyRestPlan?> LoadPendingAsync(Guid id, TimeSpan offset, CancellationToken token, RestRules? rules = null)
    {
        var path = PlanPath(id);
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, token).ConfigureAwait(false);
        var reset = path + ".reset";
        if (!File.Exists(reset)) return null;
        var pending = await ReadAsync(reset, id, token).ConfigureAwait(false);
        if (pending != null && (pending.Rules ?? new RestRules()) != (rules ?? new RestRules())) return null;
        return await SavePendingAsync(reset, id, offset, pending, token, rules).ConfigureAwait(false);
    }

    internal Task<WeeklyRestPlan?> LoadAsync(Guid id, TimeSpan offset, CancellationToken token, RestRules? rules = null) =>
        ReadOrGenerateAsync(id, offset, token, workerStarted: false, rules);

    private async Task<WeeklyRestPlan?> ReadOrGenerateAsync(Guid id, TimeSpan offset, CancellationToken token, bool workerStarted, RestRules? rules)
    {
        string path = PlanPath(id);
        string backup = path + ".bak";
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, token).ConfigureAwait(false);
        var reset = path + ".reset";
        bool hasReset = File.Exists(reset);
        var staged = workerStarted && hasReset ? await ReadAsync(reset, id, token).ConfigureAwait(false) : null;
        bool pending = workerStarted && hasReset && (staged == null ||
            (staged.Rules ?? new RestRules()) == (rules ?? new RestRules()));
        // Older resets removed the active files and left a boolean marker.
        if (!workerStarted && File.Exists(reset) && !File.Exists(path) && !File.Exists(backup)) return null;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(offset).DateTime);
        var primary = pending ? null : await ReadAsync(path, id, token).ConfigureAwait(false);
        var copy = pending ? null : await ReadAsync(backup, id, token).ConfigureAwait(false);
        var old = pending ? staged : primary ?? copy;
        if (!pending && old == null && (AtomicJsonFile.Exists(path) || AtomicJsonFile.Exists(backup)))
            throw new InvalidDataException("No valid weekly rest plan. Existing files were preserved.");
        var plan = BuildPlan(id, offset, today, old, rules);
        if (!plan.Valid(id)) throw new InvalidDataException("Invalid weekly rest plan.");
        if (!ReferenceEquals(primary, plan))
            await AtomicJsonFile.WriteAsync(path, plan, Json, token).ConfigureAwait(false);
        if (!ReferenceEquals(old, plan) || copy?.Version != plan.Version || copy.Rules != plan.Rules ||
            copy.UtcOffset != offset || copy.Days[0].Date != today)
            await AtomicJsonFile.WriteAsync(backup, plan, Json, token).ConfigureAwait(false);
        if (workerStarted && hasReset)
        {
            File.Delete(reset);
            _calendars.TryRemove(id, out _);
        }
        return plan;
    }

    internal static WeeklyRestPlan BuildPlan(Guid id, TimeSpan offset, DateOnly today, WeeklyRestPlan? old, RestRules? rules)
    {
        if (rules?.PreviewSeed is int seed && (old?.Rules != rules || old.UtcOffset != offset))
        {
            var start = rules.PreviewStart ?? today;
            if (today.DayNumber - start.DayNumber is >= 0 and <= 7)
                old = WeeklyRestPlan.Roll(id, offset, start, null, new Random(seed), rules);
        }
        return WeeklyRestPlan.Roll(id, offset, today, old, Random.Shared, rules);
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
