using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

internal sealed class ClientRadarTerrain(string directory) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private IWowNavigationArchive? _archive;
    private (uint MapId, WowMapGeometry Geometry)? _map;
    private bool _disposed;

    internal async Task<RadarTerrainScene> ReadAsync(uint mapId, RadarTerrainView view, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() =>
            {
                _archive ??= BundledNavigationArchive.Open(directory);
                token.ThrowIfCancellationRequested();
                if (_map is not { } map || map.MapId != mapId)
                    _map = (mapId, new WowMapGeometry(_archive, mapId));
                return _map.Value.Geometry.ReadRadarTerrain(mapId, view, token);
            }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            _map = null;
            _archive?.Dispose();
            _archive = null;
        }
        finally { _gate.Release(); }
    }
}
