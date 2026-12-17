using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal enum HuntRecoveryAction { None, Local, RestartWorker }

// The timer requests a worker replacement even if the current step cannot yield.
internal sealed class HuntProgressMonitor(TimeProvider clock)
{
    private static readonly TimeSpan LocalDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(60);
    private readonly object _gate = new();
    private long _since = clock.GetTimestamp();
    private HuntWorld? _last;
    private HuntRoutePoint _anchor;
    private HuntRecoveryAction _queued;
    private bool _local;
    private bool _reload;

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
            if (elapsed >= RestartDelay)
            {
                _queued = HuntRecoveryAction.None;
                return HuntRecoveryAction.RestartWorker;
            }
            if (_reload || _local || elapsed < LocalDelay) return HuntRecoveryAction.None;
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
            return action;
        }
    }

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
