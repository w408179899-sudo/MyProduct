using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal enum HuntRecoveryAction { None, Local, Reload, RestartWorker }

// The independent timer can interrupt a step, but only the hunt loop owns input.
internal sealed class HuntProgressMonitor(TimeProvider clock)
{
    private static readonly TimeSpan LocalDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReloadDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RestartDelay = TimeSpan.FromMinutes(2);
    private readonly object _gate = new();
    private long _since = clock.GetTimestamp();
    private HuntWorld? _last;
    private HuntRoutePoint _anchor;
    private HuntRecoveryAction _queued;
    private bool _local;
    private bool _reload;
    private CancellationTokenSource? _step;

    internal void ObserveWorld(HuntWorld world)
    {
        lock (_gate)
        {
            var previous = _last;
            _last = world;
            if (previous is null || previous.Session != world.Session || previous.Life != world.Life ||
                PathRecordingBuffer.Distance(_anchor, world.Position.Point) >= .5)
            {
                _anchor = world.Position.Point;
                Reset();
            }
            else if ((world.Target.Id != Guid.Empty && previous.Target.Id == world.Target.Id &&
                      world.Target.Health < previous.Target.Health) || (!previous.HasActivePet && world.HasActivePet))
                Reset();
            else if (world.OnTaxi == true || world.PlayerCastingOrChanneling)
                Reset(keepReload: true);
        }
    }

    internal void Confirmed() { lock (_gate) Reset(); }
    internal void Waiting() { lock (_gate) Reset(keepReload: true); }
    internal bool ReloadSent { get { lock (_gate) return _reload; } }

    private void Reset(bool keepReload = false)
    {
        _since = clock.GetTimestamp();
        _queued = HuntRecoveryAction.None;
        _local = false;
        if (!keepReload) _reload = false;
    }

    internal void ReloadSubmitted()
    {
        lock (_gate)
        {
            Reset();
            _reload = true;
        }
    }

    internal HuntRecoveryAction Poll(bool pendingTrade)
    {
        lock (_gate)
        {
            if (pendingTrade)
            {
                Reset(keepReload: true);
                return HuntRecoveryAction.None;
            }
            var elapsed = clock.GetElapsedTime(_since);
            if (elapsed >= (_reload ? RestartDelay : ReloadDelay + RestartDelay))
            {
                _queued = HuntRecoveryAction.None;
                return HuntRecoveryAction.RestartWorker;
            }
            if (_reload) return HuntRecoveryAction.None;
            if (elapsed >= ReloadDelay)
            {
                if (_queued == HuntRecoveryAction.Reload) return HuntRecoveryAction.None;
                _queued = HuntRecoveryAction.Reload;
                // A long route or merchant step may have extended its normal deadline.
                if (_step is { } step) _ = step.CancelAsync();
                return _queued;
            }
            if (_local || elapsed < LocalDelay) return HuntRecoveryAction.None;
            _local = true;
            return _queued = HuntRecoveryAction.Local;
        }
    }

    internal HuntRecoveryAction TakeAction()
    {
        lock (_gate)
        {
            var action = _queued;
            _queued = HuntRecoveryAction.None;
            if (action == HuntRecoveryAction.Reload)
            {
                // Even if chat is unsafe, bound the wait without retrying Enter indefinitely.
                _since = clock.GetTimestamp();
                _reload = true;
            }
            return action;
        }
    }

    internal void SetStep(CancellationTokenSource? step) { lock (_gate) _step = step; }

    internal async Task WatchAsync(Func<bool> pendingTrade, Action restart, IAppLogger logger, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var action = Poll(pendingTrade());
                if (action != HuntRecoveryAction.None)
                {
                    logger.Warn("hunt.progress.stalled", new Dictionary<string, object?> { ["action"] = action.ToString() });
                    if (action == HuntRecoveryAction.RestartWorker &&
                        Poll(pendingTrade()) == HuntRecoveryAction.RestartWorker && !token.IsCancellationRequested)
                    {
                        restart();
                        return;
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
