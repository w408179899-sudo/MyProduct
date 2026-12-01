using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct RouteProcess(uint Pid, ulong ModuleBase);
internal readonly record struct RoutePositionObservation(RouteProcess? Process, RoutePosition? Position, RouteActor? Actor = null);

// One typed Stable channel per DMA connection and account request. A world position is one tuple.
internal sealed class RoutePositionSnapshotProvider(Func<RoutePositionObservation> capture)
{
    private readonly SemaphoreSlim _gate = new(1);
    private RouteProcess? _process;
    private RoutePosition? _published;

    public async Task<RoutePosition> ReadAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var observation = capture();
                token.ThrowIfCancellationRequested();
                if (observation.Process != _process)
                {
                    _process = observation.Process;
                    _published = null;
                }
                if (_process.HasValue && observation.Position is { } position) _published = position;
                if (_published is not null) return _published;
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }
}
