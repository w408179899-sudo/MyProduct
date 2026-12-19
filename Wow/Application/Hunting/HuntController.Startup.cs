using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly HashSet<string> _startupStages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _startupWaits = new(StringComparer.Ordinal);
    private long? _startupStarted;
    private bool _startupReady;
    private string? _startupStage;
    private uint? _startupRouteMap;

    private void TrackStartup(string stage, uint? routeMap = null)
    {
        _stepStage = stage;
        if (_startupReady) return;
        _startupStarted ??= _clock.GetTimestamp();
        _startupStage = stage;
        _startupRouteMap = routeMap;
        if (_startupStages.Add(stage)) logger.Info("hunt.startup.stage", StartupFields());
    }

    private void ReportStartupWait()
    {
        if (_startupStage is not { } stage) return;
        var now = _clock.GetTimestamp();
        if (_startupWaits.TryGetValue(stage, out var last) && _clock.GetElapsedTime(last, now) < TimeSpan.FromSeconds(10)) return;
        _startupWaits[stage] = now;
        logger.Info("hunt.startup.pending", StartupFields());
    }

    private void ReportStartupReady(int nearbyCount, string nextAction, Guid? candidate = null, int? candidateCount = null)
    {
        if (_startupReady) return;
        _startupStage = "target_search";
        _startupRouteMap = null;
        var fields = StartupFields();
        fields["nearbyCount"] = nearbyCount;
        fields["nextAction"] = nextAction;
        if (candidate is { } id) fields["targetId"] = id;
        if (candidateCount is { } count) fields["candidateCount"] = count;
        logger.Info("hunt.startup.ready", fields);
        _startupReady = true;
        _startupStage = null;
        _startupStages.Clear();
        _startupWaits.Clear();
    }

    private Dictionary<string, object?> StartupFields()
    {
        var fields = new Dictionary<string, object?>
        {
            ["stage"] = _startupStage, ["state"] = State.ToString(), ["mode"] = settings.Mode.ToString(),
            ["processId"] = _scope?.ProcessId, ["mapId"] = _scope?.Map,
            ["elapsedMs"] = _startupStarted is { } started ? (long)_clock.GetElapsedTime(started).TotalMilliseconds : 0L
        };
        if (_startupRouteMap is { } routeMap) fields["routeMapId"] = routeMap;
        return fields;
    }
}
