using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal enum HuntReadStall { None, World, Monsters }
internal enum HuntRecoveryAction { None, Local, RestartWorker }

// The timer requests a worker replacement even if the current step cannot yield.
internal sealed class HuntProgressMonitor(TimeProvider clock)
{
    internal static readonly TimeSpan ReadDelay = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan LocalDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(60);
    private readonly object _gate = new();
    private long _since = clock.GetTimestamp();
    private long? _uiRecoveryStart;
    private long? _taxiPlanningStart;
    private TimeSpan _taxiPlanningLimit;

    internal void SetTaxiPlanningBudget(int? milliseconds)
    {
        lock (_gate)
        {
            if (milliseconds is int ms)
            {
                _taxiPlanningStart = clock.GetTimestamp();
                _taxiPlanningLimit = TimeSpan.FromMilliseconds(ms);
            }
            else if (_taxiPlanningStart is long start)
            {
                // Exclude planning time from movement inactivity while retaining publication deadlines.
                _since += clock.GetTimestamp() - Math.Max(_since, start);
                _taxiPlanningStart = null;
            }
        }
    }

    internal void SetUiRecovery(bool active)
    {
        lock (_gate) _uiRecoveryStart = active ? clock.GetTimestamp() : null;
    }
    private HuntWorld? _last;
    private string _lastProgress = "started";
    private HuntRoutePoint _anchor;
    private HuntRoutePoint? _waypoint;
    private double _closest;
    private bool _following;

    internal void Waypoint(HuntRoutePoint point)
    {
        lock (_gate)
        {
            _following = true;
            if (_waypoint is { } old && PathRecordingBuffer.Distance(old, point) < .5) return;
            _waypoint = point;
            _closest = _last is null ? 0 : PathRecordingBuffer.Distance(_last.Position.Point, point);
        }
    }

    internal void EndRoute() { lock (_gate) _following = false; }

    private bool Advanced(HuntRoutePoint point)
    {
        if (!_following || _waypoint is not { } goal)
            return PathRecordingBuffer.Distance(_anchor, point) >= 3;
        var remaining = PathRecordingBuffer.Distance(point, goal);
        if (remaining > _closest - .5) return false;
        _closest = remaining;
        return true;
    }

    private HuntRecoveryAction _queued;
    private bool _local;
    private bool _reload;
    private readonly PublicationAge _world = new();
    private readonly PublicationAge _monsters = new();
    private Guid _generation;
    private int _readAttempts;
    private bool _readQueued;

    // Only age a channel while the hunt keeps requesting it. An unused survey during
    // travel, a long cast or a merchant interaction is not a failed read.
    private sealed class PublicationAge
    {
        private long _version;
        internal long? Version => _version > 0 ? _version : null;
        private long _sample;
        private long _fresh;
        private bool _held;
        public bool AwaitingReload { get; private set; }
        private static readonly TimeSpan SampleGap = TimeSpan.FromSeconds(5);

        public void Observe(TimeProvider time, long version)
        {
            var now = time.GetTimestamp();
            if (_version != version) AwaitingReload = false;
            _held = _version == version && (AwaitingReload || time.GetElapsedTime(_sample, now) <= SampleGap);
            if (!_held) _fresh = now;
            _sample = now;
            _version = version;
        }

        public TimeSpan Age(TimeProvider time) => _held && time.GetElapsedTime(_sample) <= SampleGap
            ? time.GetElapsedTime(_fresh) : TimeSpan.Zero;

        public void Missed(TimeProvider time)
        {
            // Keep tracking a requested channel without handing the held value to a decision.
            if (_version > 0) Observe(time, _version);
        }

        public void Clear() { AwaitingReload = _held = false; _version = -1; }
        public void Restart(TimeProvider time, long now)
        {
            AwaitingReload = Age(time) >= ReadDelay;
            _fresh = now;
        }
    }

    internal void ObservePublication(bool monsters, Guid generation, long version)
    {
        lock (_gate)
        {
            if (_generation != generation)
            {
                _generation = generation;
                ClearReads();
                Reset("session_generation");
            }
            var read = monsters ? _monsters : _world;
            var resuming = read.AwaitingReload;
            read.Observe(clock, version);
            if (resuming && !_world.AwaitingReload && !_monsters.AwaitingReload)
                _reload = false;
            if (_readAttempts > 0 && ReadAge() < ReadDelay)
            {
                _readAttempts = 0;
                _readQueued = false;
            }
        }
    }

    internal void ObserveReadTimeout(string channel)
    {
        lock (_gate)
        {
            if (channel == "hunt.world") _world.Missed(clock);
            if (channel == "hunt.monsters") _monsters.Missed(clock);
        }
    }

    private void ClearReads()
    {
        if (_world.AwaitingReload || _monsters.AwaitingReload) _reload = false;
        _world.Clear();
        _monsters.Clear();
        _readAttempts = 0;
        _readQueued = false;
    }

    private TimeSpan ReadAge() => TimeSpan.FromTicks(Math.Max(_world.Age(clock).Ticks, _monsters.Age(clock).Ticks));

    internal HuntReadStall StalledRead
    {
        get
        {
            lock (_gate)
                return _world.Age(clock) >= ReadDelay ? HuntReadStall.World :
                    _monsters.Age(clock) >= ReadDelay ? HuntReadStall.Monsters : HuntReadStall.None;
        }
    }

    internal void ObserveWorld(HuntWorld world)
    {
        lock (_gate)
        {
            var previous = _last;
            _last = world;
            if (world.OnTaxi == true || world.PlayerCastingOrChanneling)
            {
                ClearReads();
                Reset(world.OnTaxi == true ? "taxi" : "casting", keepReload: true);
                return;
            }
            var changed = previous is null || previous.Session != world.Session || previous.Life != world.Life;
            if (changed) _waypoint = null;
            if (changed || Advanced(world.Position.Point))
            {
                _anchor = world.Position.Point;
                Reset(previous is null || previous.Session != world.Session ? "session" :
                    previous.Life != world.Life ? "life" : "movement");
            }
            else if (previous is not null && ((world.Target.Id != Guid.Empty && previous.Target.Id == world.Target.Id &&
                      world.Target.Health < previous.Target.Health) || (!previous.HasActivePet && world.HasActivePet)))
                Reset(!previous.HasActivePet && world.HasActivePet ? "pet_active" : "target_damage");
        }
    }

    internal void Confirmed() { lock (_gate) Reset("confirmed"); }
    internal void Waiting() { lock (_gate) { ClearReads(); Reset("waiting", keepReload: true); } }
    internal void WaitingForTaxiRoute()
    {
        lock (_gate)
        {
            // Only defer movement inactivity. Publication age still drives read recovery.
            _lastProgress = "waiting_for_taxi_route";
            _since = clock.GetTimestamp();
        }
    }

    internal void WaitingForTargets() { lock (_gate) Reset("waiting_for_targets", keepReload: true); }
    internal bool ReloadSent { get { lock (_gate) return _reload; } }

    private void Reset(string reason, bool keepReload = false)
    {
        _lastProgress = reason;
        _since = clock.GetTimestamp();
        _queued = HuntRecoveryAction.None;
        _local = false;
        if (!keepReload && !_world.AwaitingReload && !_monsters.AwaitingReload) _reload = false;
    }

    internal void ReloadSubmitted()
    {
        lock (_gate)
        {
            Reset("reload_submitted");
            _reload = true;
            _world.Restart(clock, _since);
            _monsters.Restart(clock, _since);
            _readAttempts = 0;
            _readQueued = false;
        }
    }

    internal HuntRecoveryAction Poll(bool pendingTrade) => Poll(pendingTrade, out _);

    private HuntRecoveryAction Poll(bool pendingTrade, out Dictionary<string, object?>? report)
    {
        lock (_gate)
        {
            report = null;
            if (pendingTrade)
            {
                ClearReads();
                Reset("pending_trade", keepReload: true);
                return HuntRecoveryAction.None;
            }
            if (_uiRecoveryStart is { } started && clock.GetElapsedTime(started) < TimeSpan.FromSeconds(70))
                return HuntRecoveryAction.None;
            var elapsed = _taxiPlanningStart is long planning && clock.GetElapsedTime(planning) < _taxiPlanningLimit
                ? TimeSpan.Zero : clock.GetElapsedTime(_since);
            var worldAge = _world.Age(clock);
            var monsterAge = _monsters.Age(clock);
            var age = worldAge >= monsterAge ? worldAge : monsterAge;
            if (elapsed >= RestartDelay || age >= RestartDelay)
            {
                _queued = HuntRecoveryAction.None;
                _readQueued = false;
                report = StallFields(HuntRecoveryAction.RestartWorker, elapsed, worldAge, monsterAge, RestartDelay);
                return HuntRecoveryAction.RestartWorker;
            }
            // Keep the original 30s opportunity if combat or UI state blocked the early attempt.
            var readThreshold = _readAttempts == 0 ? ReadDelay : LocalDelay;
            if (!_reload && _readAttempts < 2 && age >= readThreshold)
            {
                _readAttempts = age >= LocalDelay ? 2 : 1;
                _readQueued = true;
                _local = true;
                report = StallFields(HuntRecoveryAction.Local, elapsed, worldAge, monsterAge, readThreshold);
                return HuntRecoveryAction.Local;
            }
            if (_reload || _readAttempts > 0 || _local || elapsed < LocalDelay) return HuntRecoveryAction.None;
            _local = true;
            report = StallFields(HuntRecoveryAction.Local, elapsed, worldAge, monsterAge, LocalDelay);
            return _queued = HuntRecoveryAction.Local;
        }
    }

    // Snapshot the decision under _gate. File I/O and the restart callback run outside it.
    private Dictionary<string, object?> StallFields(HuntRecoveryAction action, TimeSpan elapsed,
        TimeSpan worldAge, TimeSpan monsterAge, TimeSpan threshold)
    {
        var trigger = (worldAge >= threshold, monsterAge >= threshold) switch
        {
            (true, true) => "both",
            (true, false) => "hunt.world",
            (false, true) => "hunt.monsters",
            _ => null
        };
        var waypoint = _following ? _waypoint : null;
        return new()
        {
            ["action"] = action.ToString(), ["stalledRead"] = StalledRead.ToString(),
            ["reason"] = trigger is not null ? "publication_stalled" : "no_progress",
            ["triggerChannel"] = trigger, ["workerProcessId"] = Environment.ProcessId,
            ["thresholdMs"] = (long)threshold.TotalMilliseconds,
            ["lastProgress"] = _lastProgress, ["progressAgeMs"] = (long)elapsed.TotalMilliseconds,
            ["sessionGeneration"] = _generation == Guid.Empty ? null : _generation,
            ["worldVersion"] = _world.Version, ["worldAgeMs"] = (long)worldAge.TotalMilliseconds,
            ["monsterVersion"] = _monsters.Version, ["monsterAgeMs"] = (long)monsterAge.TotalMilliseconds,
            ["readAttempts"] = _readAttempts, ["reloadSent"] = _reload,
            ["processId"] = _last?.Session.ProcessId, ["mapId"] = _last?.Session.Map,
            ["life"] = _last?.Life.ToString(), ["targetId"] = _last?.Target.Id, ["targetHealth"] = _last?.Target.Health,
            ["positionX"] = _last?.Position.Point.X, ["positionY"] = _last?.Position.Point.Y,
            ["positionZ"] = _last?.Position.Point.Z, ["waypointX"] = waypoint?.X,
            ["waypointY"] = waypoint?.Y, ["waypointZ"] = waypoint?.Z,
            ["bestRemaining"] = waypoint.HasValue && _last is not null ? _closest : null
        };
    }

    internal HuntRecoveryAction TakeAction()
    {
        lock (_gate)
        {
            var action = _readQueued && ReadAge() >= ReadDelay ? HuntRecoveryAction.Local : _queued;
            _readQueued = false;
            _queued = HuntRecoveryAction.None;
            return action;
        }
    }

    internal async Task WatchAsync(Func<bool> pendingTrade, Action restart, IAppLogger logger, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var action = Poll(pendingTrade(), out var report);
                if (report is not null) logger.Warn("hunt.progress.stalled", report);
                if (action == HuntRecoveryAction.RestartWorker)
                {
                    var trading = pendingTrade();
                    if (Poll(trading) == HuntRecoveryAction.RestartWorker && !token.IsCancellationRequested)
                    {
                        restart();
                        logger.Warn("hunt.progress.restart_forwarded", report);
                        return;
                    }
                    logger.Info("hunt.progress.restart_skipped", new Dictionary<string, object?>
                    {
                        ["reason"] = token.IsCancellationRequested ? "cancelled" : trading ? "pending_trade" : "condition_cleared",
                        ["processId"] = report?["processId"], ["sessionGeneration"] = report?["sessionGeneration"]
                    });
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
