using System.Numerics;
using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

internal sealed partial class WowMapGeometry
{
    internal bool HasTerrainCover(float x, float y, float z) =>
        (_prepared is null ? this : _coverSource ??= new WowMapGeometry(_archive, _worldId))
            .GetTile(TileIndex(y), TileIndex(x))?.Terrain.HasCover(x, y, z) == true;

    private const int RadarTileCacheSize = 24;
    private readonly Dictionary<uint, WowTerrainTile> _radarTiles = [];
    private readonly Queue<uint> _radarTileOrder = [];
    private RadarBounds[]? _radarCoverage;

    internal RadarTerrainScene ReadRadarTerrain(uint mapId, RadarTerrainView view, CancellationToken token)
    {
        if (view.Step is not (0 or 1 or 2 or 4 or 8))
            throw new ArgumentOutOfRangeException(nameof(view));
        token.ThrowIfCancellationRequested();
        var coverage = _radarCoverage ??= NavigationRegions(token, padding: 0)
            .Select(area => new RadarBounds(area.MinX, area.MinZ, area.MaxX, area.MaxZ)).Distinct().ToArray();
        if (coverage.Length == 0) return new(mapId, view, default, [], []);
        var extent = new RadarBounds(coverage.Min(area => area.MinX), coverage.Min(area => area.MinY),
            coverage.Max(area => area.MaxX), coverage.Max(area => area.MaxY));
        if (view.IsOverview || !view.Bounds.Intersects(extent))
            return new(mapId, view, extent, coverage, []);

        var triangles = new List<RadarTerrainTriangle>();
        var bounds = view.Bounds;
        for (var y = TileIndex(bounds.MaxX); y <= TileIndex(bounds.MinX); y++)
        for (var x = TileIndex(bounds.MaxY); x <= TileIndex(bounds.MinY); x++)
        {
            token.ThrowIfCancellationRequested();
            var file = RadarTerrainId(y * 64 + x);
            if (file == 0) continue;
            if (!_radarTiles.TryGetValue(file, out var tile))
            {
                tile = new(_archive.Read(file));
                if (_radarTiles.Count == RadarTileCacheSize) _radarTiles.Remove(_radarTileOrder.Dequeue());
                _radarTiles.Add(file, tile);
                _radarTileOrder.Enqueue(file);
            }
            tile.AppendRadar(view, triangles, token);
        }
        AppendRadarModels(bounds, triangles, token);
        return new(mapId, view, extent, coverage, triangles.ToArray());
    }

    private uint RadarTerrainId(int tile)
    {
        var local = ReadTileIds(_index.Span, tile).Terrain;
        return local != 0 ? local : _parent?.RadarTerrainId(tile) ?? 0;
    }

    private void AppendRadarModels(RadarBounds bounds, List<RadarTerrainTriangle> triangles, CancellationToken token)
    {
        _parent?.AppendRadarModels(bounds, triangles, token);
        if (_globalPlacements.Length == 0) return;
        var geometry = new TriangleGeometry();
        AppendGlobalGeometry(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY, geometry, token, includePortals: false);
        var floors = new List<RadarTerrainTriangle>();
        for (var i = 0; i < geometry.Triangles.Count; i += 3)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var a = Vertex(i);
            var b = Vertex(i + 1);
            var c = Vertex(i + 2);
            if (Math.Abs(Vector3.Cross(b - a, c - a).Z) > .01f) floors.Add(new(a, b, c, Model: true));
        }
        triangles.AddRange(floors.OrderBy(floor => floor.A.Z + floor.B.Z + floor.C.Z));

        Vector3 Vertex(int i)
        {
            var offset = geometry.Triangles[i] * 3;
            return new(geometry.Vertices[offset], geometry.Vertices[offset + 2], geometry.Vertices[offset + 1]);
        }
    }
}
