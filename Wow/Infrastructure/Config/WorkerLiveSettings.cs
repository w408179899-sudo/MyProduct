using System.Text.Json;
using Wow.Application.Accounts;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Input;

namespace Wow.Infrastructure.Config;

// Owned by the account's single automation loop. Cloud resolution can span multiple ticks.
internal sealed class WorkerLiveSettings(AccountProfile initial, AccountRunConfiguration configuration,
    long initialStamp, Func<long> readStamp,
    Func<CancellationToken, Task<(AccountProfile Profile, AccountRunConfiguration Run)>> resolve,
    IAppLogger logger, CancellationToken token = default, Action<long, bool, bool>? report = null)
{
    internal sealed record Change(AccountRunConfiguration Configuration, PointMouseMovementMode Movement);
    private long _stamp = initialStamp;
    private long _loadingStamp;
    private long _retryAfter;
    private Task<(AccountProfile Profile, AccountRunConfiguration Run)>? _loading;
    private Change _active = new(configuration, initial.PointMouseMovement);
    private BagFilterSettings _filter = configuration.Automation.Maintenance.BagFilter;
    internal string Character { get; private set; } = initial.CharacterName;
    private Change? _pending;
    internal Change? Pending => _loading is null ? _pending : null;

    internal static long Stamp(WowDataPaths paths) => unchecked(
        ((File.GetLastWriteTimeUtc(paths.Accounts).Ticks * 397 + File.GetLastWriteTimeUtc(paths.SharedRoutes).Ticks) * 397 +
        File.GetLastWriteTimeUtc(paths.SharedMonsterFilters).Ticks) * 397 + File.GetLastWriteTimeUtc(paths.MaintenanceSchemes).Ticks);

    internal BagFilterSettings Filter(BagFilterSettings _)
    {
        Poll();
        return _filter;
    }

    internal void Poll()
    {
        if (token.IsCancellationRequested || Environment.TickCount64 < _retryAfter) return;
        try
        {
            var stamp = readStamp();
            if (_loading is null)
            {
                if (stamp == _stamp) return;
                _loadingStamp = stamp;
                _loading = resolve(token);
            }
            if (!_loading.IsCompleted) return;
            var (profile, run) = _loading.GetAwaiter().GetResult();
            _loading = null;
            if (_loadingStamp != readStamp()) return;
            if (profile.Id != initial.Id || run.Automation.AutoHuntEnabled && !run.Automation.CanResolveSkills)
                throw new InvalidDataException("Invalid account or skill settings");
            var candidate = new Change(run, profile.PointMouseMovement);
            var filter = run.Automation.Maintenance.BagFilter;
            var pending = !Same(WithoutFilter(_active), WithoutFilter(candidate));
            var changed = !Same(_filter, filter) || Character != profile.CharacterName || !Same(Pending, pending ? candidate : null);
            _stamp = _loadingStamp;
            Character = profile.CharacterName;
            _filter = filter;
            _pending = pending ? candidate : null;
            report?.Invoke(_stamp, pending, false);
            if (changed) logger.Info(pending ? "settings.pending" : "settings.applied",
                new Dictionary<string, object?> { ["accountId"] = initial.Id, ["bagRulesActive"] = true,
                    ["characterOnLogin"] = Character != initial.CharacterName, ["mode"] = run.Automation.Mode });
        }
        catch (Exception error)
        {
            _loading = null;
            _pending = null;
            _retryAfter = Environment.TickCount64 + 2000;
            report?.Invoke(_loadingStamp, Pending is not null, true);
            if (!token.IsCancellationRequested) logger.Warn("settings.reload_failed",
                new Dictionary<string, object?> { ["accountId"] = initial.Id, ["reason"] = error.Message });
        }
    }

    internal void Apply(Change change)
    {
        _active = change;
        _pending = null;
        report?.Invoke(_stamp, false, false);
        logger.Info("settings.applied", new Dictionary<string, object?> { ["accountId"] = initial.Id,
            ["mode"] = change.Configuration.Automation.Mode });
    }

    internal static bool RouteChanged(AccountAutomationSettings current, AccountAutomationSettings next) =>
        current.Mode != next.Mode || (next.Mode == HuntMode.Free
            ? !Same(current.FreeHunt.Start, next.FreeHunt.Start)
            : next.Mode == HuntMode.Stationary
                ? current.StationaryCenter != next.StationaryCenter || current.StationaryRadius != next.StationaryRadius
                : !current.HuntAreas.SequenceEqual(next.HuntAreas) || current.PathRadius != next.PathRadius);

    internal static bool Same<T>(T a, T b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    private static Change WithoutFilter(Change change)
    {
        var run = change.Configuration;
        var automation = run.Automation;
        return change with { Configuration = run with { Automation = automation with
            { Maintenance = automation.Maintenance with { BagFilter = new() } } } };
    }
}
