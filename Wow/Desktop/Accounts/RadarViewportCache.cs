using System.Text.Json;
using Wow.Core.Radar;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed class RadarViewportCache
{
    private const int Revision = 3;
    private const long PersistedBytes = 8 * 1024 * 1024;
    private const long MaxFileBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private readonly LinkedList<(Entry View, long Bytes)> _recent = [];
    private readonly SemaphoreSlim _writes = new(1);
    private readonly string? _file;
    private readonly int _entryLimit;
    private readonly long _byteLimit;
    private Task<Entry?[]>? _restore;
    private long _bytes;
    private long _revision;
    private long _savedRevision;

    internal RadarViewportCache(string? file = null, int entryLimit = 48, long byteLimit = 32 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entryLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLimit);
        _file = file;
        _entryLimit = entryLimit;
        _byteLimit = byteLimit;
        if (file is not null) _restore = Task.Run(() => ReadAsync(file));
    }

    internal RadarTerrainScene? FindTerrain(RadarSource source, uint map, RadarTerrainView view) =>
        Find(source, entry => entry.Terrain is { } terrain && terrain.MapId == map && terrain.Covers(view))?.Terrain;

    internal RadarViewportScene? FindScene(RadarSource source, RadarSceneView view) =>
        Find(source, entry => entry.Scene?.View.Covers(view) == true)?.Scene;

    internal void Remember(RadarSource source, RadarTerrainScene terrain) => Remember(new(source, terrain, null, Revision));

    internal void Remember(RadarSource source, RadarSceneView view, RadarScene scene) =>
        Remember(new(source, null, new(view, scene, HasDetailMesh: true), Revision));

    internal void ForgetScene(RadarSource source, RadarSceneView view)
    {
        for (var node = _recent.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.View.Source == source && node.Value.View.Scene?.View.Covers(view) == true) Remove(node);
            node = next;
        }
    }

    internal async Task RestoreAsync()
    {
        if (_restore is not { } pending) return;
        var saved = await pending;
        if (_restore != pending) return;
        _restore = null;
        for (var i = saved.Length - 1; i >= 0; i--)
            if (saved[i] is { } entry) Remember(entry);
        _savedRevision = _revision;
    }

    internal async Task SaveAsync()
    {
        if (_file is null) return;
        await _writes.WaitAsync();
        try
        {
            if (_revision == _savedRevision) return;
            var revision = _revision;
            var budget = PersistedBytes;
            var entries = new List<Entry>();
            foreach (var (view, bytes) in _recent)
            {
                if (bytes > budget || view.Scene?.View.Bounds.OverviewStep > 0) continue;
                budget -= bytes;
                entries.Add(view);
            }
            await Task.Run(() => AtomicJsonFile.WriteAsync(_file, entries, Json));
            _savedRevision = revision;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally { _writes.Release(); }
    }

    private static async Task<Entry?[]> ReadAsync(string file)
    {
        try
        {
            await using var stream = AtomicJsonFile.OpenRead(file, retryMissing: false);
            if (stream.Length > MaxFileBytes) return [];
            return await JsonSerializer.DeserializeAsync<Entry?[]>(stream, Json).ConfigureAwait(false) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private Entry? Find(RadarSource source, Predicate<Entry> matches)
    {
        for (var node = _recent.First; node is not null; node = node.Next)
        {
            if (node.Value.View.Source != source || !matches(node.Value.View)) continue;
            if (!ReferenceEquals(node, _recent.First))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
                _revision++;
            }
            return node.Value.View;
        }
        return null;
    }

    private void Remember(Entry entry)
    {
        var bytes = EstimateBytes(entry);
        if (bytes <= 0 || bytes > _byteLimit) return;
        _recent.AddFirst((entry, bytes));
        _bytes += bytes;
        _revision++;
        while (_bytes > _byteLimit || _recent.Count > _entryLimit) Remove(_recent.Last!);
    }

    private void Remove(LinkedListNode<(Entry View, long Bytes)> node)
    {
        _bytes -= node.Value.Bytes;
        _recent.Remove(node);
        _revision++;
    }

    private static long EstimateBytes(Entry entry)
    {
        // A pre-v3 scene can cover only a local collision window, even at world zoom.
        // Do not let a legacy fallback displace a subsequently prepared overview.
        if (entry.Revision != Revision || entry.Scene is { View.Bounds.OverviewStep: > 0, Scene.Overview: null })
            return 0;
        const int entryOverhead = 256;
        if (entry.Terrain is { Coverage: not null, Triangles: not null } terrain)
            return entryOverhead + 16 * terrain.Coverage.LongLength + 40 * terrain.Triangles.LongLength;
        if (entry.Scene is { HasDetailMesh: true, View.Doors: not null, Scene: { Polygons: not null, Collision: not null, Candidates: not null, Route: not null } scene } saved &&
            scene.MapId == saved.View.MapId && scene.Polygons.All(polygon =>
                polygon is { Boundary: not null, Samples: not null, Triangles: not null } &&
                polygon.Triangles.Length % 3 == 0 &&
                polygon.Triangles.All(index => index < polygon.Boundary.Length + polygon.Samples.Length)))
            return entryOverhead + (scene.Overview?.Pixels.LongLength ?? 0) + 104 * saved.View.Doors.LongLength + 96 * scene.Collision.LongLength +
                192 * scene.Candidates.LongLength + 48 * scene.Route.LongLength +
                scene.Polygons.Sum(polygon => 144 + 48 * (polygon.Boundary.LongLength + polygon.Samples.LongLength)
                    + polygon.Triangles.LongLength);
        return 0;
    }

    private sealed record Entry(RadarSource Source, RadarTerrainScene? Terrain, RadarViewportScene? Scene, int Revision);
}

internal sealed record RadarViewportScene(RadarSceneView View, RadarScene Scene, bool HasDetailMesh);

internal readonly record struct RadarSource(string? Path, long Length, DateTime ModifiedUtc)
{
    internal static RadarSource Open(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return default;
        var path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(directory));
        var resource = new FileInfo(System.IO.Path.Combine(path, BundledNavigationArchive.FileName));
        if (!resource.Exists)
            resource = new FileInfo(System.IO.Path.Combine(path, ".build.info"));
        if (!resource.Exists && System.IO.Path.GetFileName(path).Equals("_forever_", StringComparison.OrdinalIgnoreCase) &&
            System.IO.Path.GetDirectoryName(path) is { } parent)
            resource = new FileInfo(System.IO.Path.Combine(parent, ".build.info"));
        return resource.Exists ? new(resource.FullName.ToUpperInvariant(), resource.Length, resource.LastWriteTimeUtc)
            : new(path.ToUpperInvariant(), 0, default);
    }
}
