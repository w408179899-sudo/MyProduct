using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DotRecast.Detour;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Infrastructure.Paths;

internal sealed partial class NavigationMeshCache
{
    // One immutable, file-backed image per map. Each directory entry addresses all
    // four layers. Heights, column indexes and faces are already expanded on disk.
    internal const string ImageName = "world-v1.map";
    private const int BlockSize = 8 + 4 + 32;
    private const int EntrySize = 8 + 4 * BlockSize;
    private const int HeaderSize = 32 + 4 + 32;
    private static byte[] ImageId(string identity, uint map) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{ImageName}/{identity}/{map}")));

    private sealed class Image : IDisposable
    {
        private readonly SharedMapFile _file;
        private readonly int _count;
        private readonly int[] _checked;

        internal Image(string path, string identity, uint map, int expected)
        {
            _file = new SharedMapFile(path);
            try
            {
                var head = _file.Slice(0, HeaderSize);
                _count = ReadInt32LittleEndian(head[32..]);
                if (_count != expected || !head[..32].SequenceEqual(ImageId(identity, map)) ||
                    !SHA256.HashData(_file.Slice(HeaderSize, checked(_count * EntrySize))).AsSpan().SequenceEqual(head[36..]))
                    throw new InvalidDataException($"共享地图 {map} 索引无效。");
                _checked = new int[_count];
            }
            catch { _file.Dispose(); throw; }
        }

        public void Dispose() => _file.Dispose();

        internal SharedTile? Find(int x, int z, SharedLayer layer, bool residentOnly, out bool first)
        {
            first = false;
            int low = 0, high = _count - 1;
            while (low <= high)
            {
                int i = (low + high) / 2;
                var entry = _file.Slice(HeaderSize + i * EntrySize, EntrySize);
                int comparison = (ReadInt32LittleEndian(entry[4..]), ReadInt32LittleEndian(entry)).CompareTo((z,x));
                if (comparison < 0) { low = i + 1; continue; }
                if (comparison > 0) { high = i - 1; continue; }
                var slot = entry.Slice(8 + (int)layer * BlockSize, BlockSize);
                var tile = new SharedTile(_file, ReadInt64LittleEndian(slot), ReadInt32LittleEndian(slot[8..]));
                var bit = 1 << (int)layer;
                if ((Volatile.Read(ref _checked[i]) & bit) == 0)
                {
                    if (residentOnly) return null;
                    if (!SHA256.HashData(tile.Data).AsSpan().SequenceEqual(slot[12..]))
                        throw new InvalidDataException($"共享地图校验失败 {x}/{z} {layer}。");
                    first = (Interlocked.Or(ref _checked[i], bit) & bit) == 0;
                }
                return tile;
            }
            throw new InvalidDataException($"共享地图未包含区块 {x}/{z}。");
        }
    }

    private readonly ConcurrentDictionary<string, Image> _images = new(StringComparer.OrdinalIgnoreCase);

    // Called only after all queries and live ground traces have finished.
    public void Dispose() => ReleaseViews();

    private void ReleaseViews()
    {
        RadarOverview.Close(this);
        foreach (var file in _images.Values) file.Dispose();
        _images.Clear();
    }

    internal SharedTile? SharedTileFor(IWowNavigationArchive archive, uint map, int x, int z, SharedLayer layer,
        bool residentOnly = false)
    {
        var prepared = Prepared(archive, map);
        if (prepared is null || !prepared.Tiles.Contains((x,z))) return null;
        var owner = SourceMap(archive, map, x, z);
        if (owner != map)
            prepared = Prepared(archive, owner) ?? throw new InvalidDataException($"缺少父地图 {owner}。");
        var path = Path.Combine(prepared.Directory, ImageName);
        if (!_images.TryGetValue(path, out var image))
        {
            if (residentOnly) return null;
            if (!File.Exists(path))
            {
                if (preparedOnly) throw new InvalidDataException($"共享地图 {owner} 数据文件缺失。");
                return null;
            }
            lock (_images)
            {
                if (!_images.TryGetValue(path, out image))
                    _images[path] = image = new Image(path, Identity(archive), owner,
                        prepared.Tiles.Count - prepared.Inherited.Count);
            }
        }
        var block = image.Find(x, z, layer, residentOnly, out var first);
        if (first) Interlocked.Increment(ref _diskHits);
        else if (block.HasValue) Interlocked.Increment(ref _memoryHits);
        return block;
    }

    private static unsafe DtNavMeshCreateParams? QueryParameters(SharedTile block, TileKey key)
    {
        // Detour needs writable arrays for this search's links. Never retain those
        // per-query arrays in a worker cache or modify the shared mapping.
        try
        {
            var data = block.Data;
            fixed (byte* p = data)
            {
                using var stream = new UnmanagedMemoryStream(p, data.Length);
                return Decode(stream, key);
            }
        }
        finally { GC.KeepAlive(block.Owner); }
    }

    internal void Pack(IWowNavigationArchive archive, uint map, (int X,int Z)[] tiles,
        IReadOnlySet<(int X,int Z)> inherited, CancellationToken token)
    {
        if (!requireStorage) throw new InvalidOperationException("共享地图必须从离线缓存生成。");
        var id = Identity(archive);
        var fineId = id + ClientGroundNavigation.DetailedCacheSuffix;
        var directory = PreparedDirectory(archive, map);
        var path = Path.Combine(directory, ImageName);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var entries = new byte[(tiles.Length - inherited.Count) * EntrySize];
        var cursor = 0;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072))
            {
                output.Position = HeaderSize + entries.Length;
                foreach (var (x,z) in tiles)
                {
                    token.ThrowIfCancellationRequested();
                    if (inherited.Contains((x,z))) continue;
                    WriteInt32LittleEndian(entries.AsSpan(cursor), x);
                    WriteInt32LittleEndian(entries.AsSpan(cursor + 4), z);
                    cursor += 8;
                    PutMesh(new TileKey(id, map, x, z));
                    PutMesh(new TileKey(fineId, map, x, z));
                    var grid = File.ReadAllBytes(CollisionPath(directory, x, z));
                    Put(CollisionWalkGrid.PackTile(grid, CollisionWalkGrid.TileKey(id, map, x, z), x, z));
                    var faces = File.ReadAllBytes(SurfacePath(directory, x, z));
                    if (!Valid(faces, SurfaceKey(id, map, x, z))) throw new InvalidDataException("碰撞表面损坏。");
                    using var compressed = new DeflateStream(new MemoryStream(faces, 32, faces.Length - 64), CompressionMode.Decompress);
                    using var raw = new MemoryStream();
                    compressed.CopyTo(raw);
                    if (raw.Length > MaxSurfaceBytes + 12) throw new InvalidDataException("碰撞表面过大。");
                    Put(raw.GetBuffer().AsSpan(0, (int)raw.Length));
                }
                output.Position = 0;
                using var writer = new BinaryWriter(output, Encoding.UTF8, true);
                writer.Write(ImageId(id, map));
                writer.Write(entries.Length / EntrySize);
                writer.Write(SHA256.HashData(entries));
                writer.Write(entries);

                void PutMesh(TileKey key)
                {
                    if (!TryRead(TilePath(root, key), key, out var data, out _))
                        throw new InvalidDataException($"无效的网格 {key.Map}/{key.X}/{key.Z}。");
                    Put(data.AsSpan(0, data!.Length - 32));
                }
                void Put(ReadOnlySpan<byte> data)
                {
                    var block = entries.AsSpan(cursor, BlockSize);
                    WriteInt64LittleEndian(block, output.Position);
                    WriteInt32LittleEndian(block[8..], data.Length);
                    SHA256.HashData(data, block[12..]);
                    output.Write(data);
                    cursor += BlockSize;
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
