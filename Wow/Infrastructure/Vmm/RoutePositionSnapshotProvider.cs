using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct RouteProcess(uint Pid, ulong ModuleBase);
internal readonly record struct RoutePositionObservation(RouteProcess? Process, RoutePosition? Position, RouteActor? Actor = null,
    bool Invalidated = false);

// One typed Stable channel per DMA connection and account request. A world position is one tuple.
internal sealed class RoutePositionSnapshotProvider(Func<RoutePositionObservation> capture)
{
    private readonly SemaphoreSlim _gate = new(1);
    private RouteProcess? _process;
    private RouteActor? _actor;
    private RoutePosition? _published;

    public async Task<RoutePosition> ReadAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                RoutePositionObservation observation;
                try { observation = capture(); }
                catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
                {
                    token.ThrowIfCancellationRequested();
                    if (_published is not null) return _published;
                    await Task.Delay(100, token).ConfigureAwait(false);
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (observation.Invalidated || observation.Process != _process ||
                    observation.Actor is { } actor && actor != _actor)
                {
                    _process = observation.Process;
                    _actor = observation.Actor;
                    _published = null;
                }
                if (!observation.Invalidated && observation.Position is { } position &&
                    observation.Actor is { } owner && owner.Process == _process && owner.Map == position.MapId)
                    _published = position;
                if (_published is not null) return _published;
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }
}
