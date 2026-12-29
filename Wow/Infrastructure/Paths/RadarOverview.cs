using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Numerics;
using System.Security.Cryptography;
using DotRecast.Detour;
using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

// A map-wide zoom must never assemble a map-wide Detour mesh. Store a reduced image of
// each ordinary tile with vertical intervals, so changing the selected floor still works.
internal static class RadarOverview
{
    private const int Tile = 96;
    private const int Cell = 4;
    private const int Side = Tile / Cell;
    private const int Count = Side * Side;
    private const float Origin = -WowMapGeometry.WorldOrigin;
    private const int Magic = 0x31524F57;
    internal const string Packed = "radar-v1.pack";
    private const int MaxBytes = 4 * 1024 * 1024;

    private static string Folder(NavigationMeshCache cache, IWowNavigationArchive archive, uint map) =>
        Path.Combine(cache.PreparedDirectory(archive, map), "overview");

    internal static void Prepare(NavigationMeshCache cache, IWowNavigationArchive archive, WowMapGeometry source,
        uint map, int x, int z, DtNavMeshCreateParams? tile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folder = Folder(cache, archive, map);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{x}_{z}.r1");
        if (File.Exists(path) && Valid(ReadBlock(path), x, z)) return;
        var left = Origin + x * Tile;
        var bottom = Origin + z * Tile;
        var bounds = new RadarBounds(left, bottom, left + Tile, bottom + Tile);
        var terrain = source.ReadRadarTerrain(map, new(bounds, 1), token);
        var shapes = source.Read(left, bottom, bounds.MaxX, bounds.MaxY, token);
        var data = Sample(bounds, tile, terrain.Triangles, shapes, token);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(x);
        writer.Write(z);
        writer.Write(data);
        writer.Write(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        if (stream.Length > MaxBytes) throw new InvalidDataException("雷达预生成区块超出大小限制。");
        Write(path, file => stream.WriteTo(file));
    }

    // A published parent may retain only the packed overview. Its records have the
    // same checked byte layout as the staging files, so no terrain rebuild is needed.
    internal static void CopyInherited(NavigationMeshCache cache, IWowNavigationArchive archive, uint parent,
        uint map, int x, int z, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folder = Folder(cache, archive, map);
        Directory.CreateDirectory(folder);
        var name = $"{x}_{z}.r1";
        var target = Path.Combine(folder, name);
        var source = Folder(cache, archive, parent);
        var package = Open(cache, archive, parent, Path.GetFullPath(Path.Combine(source, Packed)), token);
        if (package is null)
        {
            var bytes = ReadBlock(Path.Combine(source, name));
            if (!Valid(bytes, x, z)) throw new InvalidDataException($"父地图 {parent} 雷达区块 ({x}, {z}) 校验失败。");
            NavigationMeshCache.WriteAtomically(target, bytes);
            return;
        }
        try
        {
            if (!package.Lookup.Value.TryGetValue((x, z), out var block))
                throw new InvalidDataException($"父地图 {parent} 雷达总览缺少区块 ({x}, {z})。");
            var data = package.File.Slice(block.Offset, block.Length);
            if (!Valid(data, x, z)) throw new InvalidDataException($"父地图 {parent} 雷达总览区块 ({x}, {z}) 校验失败。");
            token.ThrowIfCancellationRequested();
            Write(target, output => output.Write(package.File.Slice(block.Offset, block.Length)));
        }
        finally
        {
            GC.KeepAlive(package.File);
            lock (Gate) Release(package);
        }
    }

    private static byte[] ReadBlock(string path)
    {
        // A second preparer may atomically replace an invalid tile during this read.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is < Count or > MaxBytes) return [];
        var bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static bool Valid(ReadOnlySpan<byte> data, int x, int z) => data.Length >= 8 + Count + 32 && (data.Length - 8 - Count - 32) % 6 == 0 &&
        BinaryPrimitives.ReadInt32LittleEndian(data) == x && BinaryPrimitives.ReadInt32LittleEndian(data[4..]) == z &&
        SHA256.HashData(data[..^32]).AsSpan().SequenceEqual(data[^32..]);

    internal static void Complete(NavigationMeshCache cache, IWowNavigationArchive archive, uint map, CancellationToken token,
        IReadOnlyList<(int X, int Z)> expected)
    {
        var folder = Folder(cache, archive, map);
        Directory.CreateDirectory(folder);
        var destination = Path.Combine(folder, Packed);
        using var lease = cache.LockPreparation(destination, token);
        Write(destination, file =>
        {
            using var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, true);
            writer.Write(Magic);
            writer.Write(map);
            var seen = new HashSet<(int, int)>();
            foreach (var (x, z) in expected)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.Combine(folder, $"{x}_{z}.r1");
                if (!seen.Add((x, z)) || !File.Exists(path))
                    throw new InvalidDataException($"地图 {map} 雷达区块 ({x}, {z}) 重复、缺失或长度无效。");
                var data = ReadBlock(path);
                if (!Valid(data, x, z)) throw new InvalidDataException("雷达预生成区块校验失败。");
                writer.Write(data.Length);
                writer.Write(data);
            }
        });
        // An in-process replacement need not rely on file-system timestamp resolution.
        lock (Gate) Packages.Remove(Path.GetFullPath(destination));
    }

    private static void Write(string path, Action<Stream> write)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = File.Create(temporary)) write(stream);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // The terrain is independent of the selected floor. Keep overlapping navigation
    // levels separate so a bridge and a road below it cannot fill the air in between.
    internal static byte[] Sample(RadarBounds bounds, DtNavMeshCreateParams? tile, RadarTerrainTriangle[] terrain,
        TriangleGeometry geometry, CancellationToken token)
    {
        var colors = new byte[Count];
        foreach (var (a, b, c, water, model, _) in terrain)
        {
            var normal = Vector3.Cross(b - a, c - a);
            var steep = !model && Math.Abs(normal.Z) < normal.Length() * RadarFloors.WalkableCosine;
            var pixel = RadarPixel.Terrain | (water ? RadarPixel.Water : steep ? RadarPixel.Steep : 0);
            var centre = (a + b + c) / 3;
            var x = (int)MathF.Floor((centre.X - bounds.MinX) / Cell);
            var y = (int)MathF.Floor((centre.Y - bounds.MinY) / Cell);
            if ((uint)x < Side && (uint)y < Side) colors[x * Side + y] |= (byte)pixel;
        }
        var ranges = new List<(short Low, short High)>?[2 * Count];
        Span<Vector3> points = stackalloc Vector3[12];
        if (tile is not null)
        {
            for (var i = 0; i < tile.polyCount; i++)
            {
                token.ThrowIfCancellationRequested();
                var n = 0;
                for (; n < tile.nvp; n++)
                {
                    var index = tile.polys[2 * i * tile.nvp + n];
                    if (index == 0xffff) break;
                    var v = index * 3;
                    points[n] = new(tile.bmin.X + tile.verts[v] * tile.cs,
                        tile.bmin.Z + tile.verts[v + 2] * tile.cs, tile.bmin.Y + tile.verts[v + 1] * tile.ch);
                }
                if (n >= 3) Stamp(points[..n], false);
            }
        }
        for (var i = 0; i < geometry.Triangles.Count; i += 3)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            for (var j = 0; j < 3; j++)
            {
                var v = geometry.Triangles[i + j] * 3;
                points[j] = new(geometry.Vertices[v], geometry.Vertices[v + 2], geometry.Vertices[v + 1]);
            }
            var normal = Vector3.Cross(points[1] - points[0], points[2] - points[0]);
            if (Math.Abs(normal.Z) < normal.Length() * RadarFloors.WalkableCosine)
                Stamp(points[..3], true);
        }

        using var result = new MemoryStream();
        using var writer = new BinaryWriter(result);
        writer.Write(colors);
        for (var i = 0; i < ranges.Length; i++)
            if (ranges[i] is { } column)
                foreach (var interval in column)
                {
                    writer.Write((ushort)i);
                    writer.Write(interval.Low);
                    writer.Write(interval.High);
                }
        return result.ToArray();

        void Stamp(ReadOnlySpan<Vector3> shape, bool wall)
        {
            var lower = shape[0];
            var upper = shape[0];
            foreach (var p in shape)
            {
                lower = Vector3.Min(lower, p);
                upper = Vector3.Max(upper, p);
            }
            var low = Height(lower.Z - (wall ? .85f : 2.1f));
            var high = Height(upper.Z + (wall ? -.85f : 2.1f));
            // Scan a convex footprint. A narrow wall gets one sample even when its
            // projection is vertical and narrower than one pixel.
            var first = Math.Max(0, (int)MathF.Floor((lower.X - bounds.MinX) / Cell));
            var last = Math.Min(Side - 1, (int)MathF.Floor((upper.X - bounds.MinX) / Cell));
            for (var row = first; row <= last; row++)
            {
                var x = bounds.MinX + (row + .5f) * Cell;
                if (!wall && (x < lower.X || x > upper.X)) continue;
                x = Math.Clamp(x, lower.X, upper.X);
                var from = float.PositiveInfinity;
                var to = float.NegativeInfinity;
                var a = shape[^1];
                foreach (var b in shape)
                {
                    if (x >= Math.Min(a.X, b.X) && x <= Math.Max(a.X, b.X))
                    {
                        var y = a.X == b.X ? a.Y : a.Y + (x - a.X) / (b.X - a.X) * (b.Y - a.Y);
                        from = Math.Min(from, a.X == b.X ? Math.Min(a.Y, b.Y) : y);
                        to = Math.Max(to, a.X == b.X ? Math.Max(a.Y, b.Y) : y);
                    }
                    a = b;
                }
                if (to < from) continue;
                var start = Math.Max(0, (int)MathF.Floor((from - bounds.MinY) / Cell));
                var end = Math.Min(Side - 1, (int)MathF.Floor((to - bounds.MinY) / Cell));
                for (var col = start; col <= end; col++)
                {
                    var y = bounds.MinY + (col + .5f) * Cell;
                    if (!wall && (y < from || y > to)) continue;
                    var index = (wall ? Count : 0) + row * Side + col;
                    var column = ranges[index] ??= [];
                    var l = low;
                    var h = high;
                    for (var i = column.Count - 1; i >= 0; i--)
                    {
                        if (column[i].Low > h || column[i].High < l) continue;
                        l = Math.Min(l, column[i].Low);
                        h = Math.Max(h, column[i].High);
                        column.RemoveAt(i);
                    }
                    column.Add((l, h));
                }
            }
        }
    }

    private static short Height(float value) => (short)Math.Clamp(MathF.Round(value * 8), short.MinValue, short.MaxValue);

    private readonly record struct Block(int X, int Z, long Offset, int Length);
    private readonly record struct Stamp(long Length, DateTime Written, DateTime Created, int Expected);
    private sealed record Package(string Path, Stamp Stamp, SharedMapFile File, Block[] Blocks)
    {
        // Only offline child builds need random access. Older packs are not sorted.
        internal readonly Lazy<Dictionary<(int, int), Block>> Lookup = new(() => Blocks.ToDictionary(b => (b.X, b.Z)));
        public int References;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, WeakReference<Package>> Packages = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<NavigationMeshCache, Dictionary<string, Package>> Owners = new();

    // Each cache holds one reference. Rendering takes a short additional lease so another
    // reader can replace the file or close an account without unmapping an active span.
    private static Package? Open(NavigationMeshCache cache, IWowNavigationArchive archive, uint map, string path,
        CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            var owned = Owners.GetValue(cache, static _ => new(StringComparer.OrdinalIgnoreCase));
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                Packages.Remove(path);
                if (owned.Remove(path, out var missing)) Release(missing);
                return null;
            }
            var expected = cache.IsPrepared(archive, map) ? cache.PreparedTileCount(archive, map) : -1;
            var stamp = new Stamp(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc, expected);
            if (!Packages.TryGetValue(path, out var weak) || !weak.TryGetTarget(out var pack) || pack.Stamp != stamp)
            {
                pack = Map(cache, archive, map, path, stamp, token);
                Packages[path] = new(pack);
            }
            if (!owned.TryGetValue(path, out var previous) || !ReferenceEquals(pack, previous))
            {
                if (previous is not null) Release(previous);
                owned[path] = pack;
                pack.References++;
            }
            pack.References++;
            return pack;
        }
    }

    internal static void Close(NavigationMeshCache cache)
    {
        lock (Gate)
        {
            if (!Owners.TryGetValue(cache, out var owned)) return;
            Owners.Remove(cache);
            foreach (var package in owned.Values) Release(package);
        }
    }

    private static void Release(Package package)
    {
        if (--package.References != 0) return;
        if (Packages.TryGetValue(package.Path, out var weak) && weak.TryGetTarget(out var active) && ReferenceEquals(active, package))
            Packages.Remove(package.Path);
        package.File.Dispose();
    }

    private static Package Map(NavigationMeshCache cache, IWowNavigationArchive archive, uint map, string path, Stamp stamp,
        CancellationToken token)
    {
        var file = new SharedMapFile(path);
        try
        {
            var expected = stamp.Expected;
            var header = file.Slice(0, 8);
            if (BinaryPrimitives.ReadInt32LittleEndian(header) != Magic ||
                BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != map)
                throw new InvalidDataException("雷达总览与地图不匹配。");
            var index = new List<Block>(Math.Max(0, expected));
            var seen = new HashSet<(int, int)>();
            long position = 8;
            while (position < file.Length)
            {
                token.ThrowIfCancellationRequested();
                var entry = file.Slice(position, 12);
                var size = BinaryPrimitives.ReadInt32LittleEndian(entry);
                position += sizeof(int);
                if (size is < Count + 40 or > MaxBytes || (size - 40 - Count) % 6 != 0 || file.Length - position < size)
                    throw new InvalidDataException("雷达总览区块长度无效。");
                var x = BinaryPrimitives.ReadInt32LittleEndian(entry[4..]);
                var z = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
                if (!seen.Add((x, z)) || expected >= 0 && !cache.ContainsPreparedTile(archive, map, x, z))
                    throw new InvalidDataException("雷达总览含重复或越界区块。");
                index.Add(new(x, z, position, size));
                position += size;
            }
            if (expected >= 0 && expected != index.Count) throw new InvalidDataException("雷达总览缺少已预生成的区块。");
            return new(path, stamp, file, index.ToArray());
        }
        catch
        {
            file.Dispose();
            throw;
        }
        finally { GC.KeepAlive(file); }
    }

    internal static RadarMapImage? Read(NavigationMeshCache cache, IWowNavigationArchive archive, uint map,
        RadarBounds bounds, decimal floor, CancellationToken token)
    {
        var path = Path.GetFullPath(Path.Combine(Folder(cache, archive, map), Packed));
        var package = Open(cache, archive, map, path, token);
        if (package is null) return null;
        try { return Render(package, bounds, floor, token); }
        finally
        {
            GC.KeepAlive(package.File);
            lock (Gate) Release(package);
        }
    }

    private static RadarMapImage Render(Package package, RadarBounds bounds, decimal floor, CancellationToken token)
    {
        var step = bounds.OverviewStep;
        if (step == 0) throw new ArgumentOutOfRangeException(nameof(bounds));
        var left = Math.Clamp(MathF.Floor((bounds.MinX - Origin) / step), 0, MathF.Ceiling(-2 * Origin / step));
        var bottom = Math.Clamp(MathF.Floor((bounds.MinY - Origin) / step), 0, MathF.Ceiling(-2 * Origin / step));
        var right = Math.Clamp(MathF.Ceiling((bounds.MaxX - Origin) / step), left, MathF.Ceiling(-2 * Origin / step));
        var top = Math.Clamp(MathF.Ceiling((bounds.MaxY - Origin) / step), bottom, MathF.Ceiling(-2 * Origin / step));
        var image = new RadarMapImage(new(Origin + left * step, Origin + bottom * step, Origin + right * step, Origin + top * step),
            (int)(top - bottom), (int)(right - left), new byte[(int)((top - bottom) * (right - left))]);
        if (image.Pixels.Length == 0) return image;
        Span<byte> colors = stackalloc byte[Count];
        var level = Height((float)floor);
        Span<byte> digest = stackalloc byte[32];
        foreach (var (x, z, offset, length) in package.Blocks)
        {
            token.ThrowIfCancellationRequested();
            var row = (int)right - x * (Tile / step) - 1;
            var col = (int)top - z * (Tile / step) - 1;
            if (row < 0 || col < 0 || row >= image.Height + Tile / step || col >= image.Width + Tile / step)
                continue;
            var data = package.File.Slice(offset, length);
            SHA256.HashData(data[..^32], digest);
            if (!digest.SequenceEqual(data[^32..])) throw new InvalidDataException("雷达总览区块校验失败。");
            // Floor selection is private to each request. Only the 24x24 output pixels
            // need scratch space. The variable-size altitude intervals stay read-only.
            data.Slice(8, Count).CopyTo(colors);
            ApplyFloor(colors, data[(8 + Count)..^32], level);
            for (var i = 0; i < Count; i++)
            {
                var r = row - i / Side / (step / Cell);
                var c = col - i % Side / (step / Cell);
                if ((uint)r < image.Height && (uint)c < image.Width)
                    image.Pixels[r * image.Width + c] |= colors[i];
            }
        }
        return image;
    }

    internal static void ApplyFloor(Span<byte> data, short level) =>
        ApplyFloor(data[..Count], data[Count..], level);

    private static void ApplyFloor(Span<byte> colors, ReadOnlySpan<byte> data, short level)
    {
        for (var i = 0; i < data.Length; i += 6)
        {
            var cell = BinaryPrimitives.ReadUInt16LittleEndian(data[i..]);
            var min = BinaryPrimitives.ReadInt16LittleEndian(data[(i + 2)..]);
            var max = BinaryPrimitives.ReadInt16LittleEndian(data[(i + 4)..]);
            if (cell >= 2 * Count || min > max) throw new InvalidDataException("雷达总览楼层无效。");
            var here = min <= level && level <= max;
            if (cell < Count) colors[cell] |= (byte)(here ? RadarPixel.Ground : RadarPixel.OtherFloor);
            else if (here) colors[cell - Count] |= (byte)RadarPixel.Wall;
        }
    }
}
