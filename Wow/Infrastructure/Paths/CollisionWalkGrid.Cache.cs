using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Wow.Core.Accounts;

namespace Wow.Infrastructure.Paths;

internal sealed partial class CollisionWalkGrid
{
    // Each 96-yard Recast tile owns the samples in its half-open world interval.
    // Extra samples cover the riser neighbours and all five clearance passes.
    private const int TileCells = 240;
    private const int Halo = 8;
    private static readonly int SampleOrigin = (int)Math.Ceiling(-WowMapGeometry.WorldOrigin / Step);
    private const int RecordBytes = 7;
    private const int MaxRecords = TileCells * TileCells * 16;
    private int _recordCount;
    private const int Blocks = TileCells * TileCells / 64;
    private const int HeaderBytes = 8 + Blocks * 12;
    private const int SurfaceBytes = 5;
    private const byte Multiple = 0xff;
    private readonly SharedTile? _shared;
    private readonly byte[]? _packed;
    private CollisionWalkGrid?[]? _tiles;
    private int _firstX, _firstY, _across;
    internal int TileBytes => _packed?.Length ?? 0;
    private ReadOnlySpan<byte> Data => _shared is { } shared ? shared.Data : _packed;

    private CollisionWalkGrid(SharedTile? shared, byte[]? packed)
    {
        _shared = shared;
        _packed = packed;
        var data = Data;
        if (data.Length < 4) throw new InvalidDataException("精细碰撞索引缺失。");
        _recordCount = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (_recordCount == 0 && data.Length == 4) return;
        if (_recordCount is <= 0 or > MaxRecords || data.Length < HeaderBytes + _recordCount * SurfaceBytes)
            throw new InvalidDataException("精细碰撞索引长度无效。");
        RestoredStepCells = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (RestoredStepCells < 0 || RestoredStepCells > _recordCount ||
            data.Length < HeaderBytes + _recordCount * SurfaceBytes + RestoredStepCells * 2)
            throw new InvalidDataException("精细碰撞台阶索引越界。");
        GC.KeepAlive(this);
    }

    internal static CollisionWalkGrid MapTile(SharedTile tile) => new(tile, null);

    private CollisionWalkGrid(int x, int y, int halo)
    {
        _left = SampleOrigin + TileCells * x - halo;
        _bottom = SampleOrigin + TileCells * y - halo;
        _height = _width = TileCells + 2 * halo;
        _columns = new Column?[_width * _height];
    }

    internal static CollisionWalkGrid FromTiles(HuntRoutePoint from, HuntRoutePoint to, bool taxiLeg, bool localTravel,
        Func<int, int, CollisionWalkGrid?> load, CancellationToken token)
    {
        var window = new CollisionWalkGrid(from, to, taxiLeg, localTravel);
        static int TileIndex(int sample) => (int)Math.Floor((sample - SampleOrigin) / (double)TileCells);
        var right = window._left + window._width - 1;
        var top = window._bottom + window._height - 1;
        var leftTile = TileIndex(window._left + 1);
        var bottomTile = TileIndex(window._bottom + 1);
        window._firstX = SampleOrigin + leftTile * TileCells;
        window._firstY = SampleOrigin + bottomTile * TileCells;
        window._across = TileIndex(right - 1) - leftTile + 1;
        var down = TileIndex(top - 1) - bottomTile + 1;
        window._tiles = new CollisionWalkGrid?[down * window._across];
        for (var y = 0; y < down; y++)
        for (var x = 0; x < window._across; x++)
        {
            token.ThrowIfCancellationRequested();
            var tile = load(leftTile + x, bottomTile + y);
            if (tile is null || tile._recordCount == 0) continue;
            window._tiles[y * window._across + x] = tile;
            if (tile.RestoredStepCells == 0) continue;
            var restored = tile.Data[^(tile.RestoredStepCells * 2)..];
            while (!restored.IsEmpty)
            {
                var index = BinaryPrimitives.ReadUInt16LittleEndian(restored);
                var px = window._firstX + x * TileCells + index % TileCells;
                var py = window._firstY + y * TileCells + index / TileCells;
                if (px > window._left && px < right && py > window._bottom && py < top)
                    window.RestoredStepCells++;
                restored = restored[2..];
            }
            GC.KeepAlive(tile);
        }
        return window;
    }

    private Cell? PreparedCell(int index, float z, float tolerance)
    {
        var row = index / _width;
        var col = index % _width;
        // A* requires an empty guard ring around the window.
        if (row <= 0 || col <= 0 || row >= _height - 1 || col >= _width - 1) return null;
        var x = _left + col - _firstX;
        var y = _bottom + row - _firstY;
        var tile = _tiles![(y / TileCells) * _across + x / TileCells];
        if (tile is null) return null;
        var found = FindCell(tile.Data, y % TileCells * TileCells + x % TileCells, index, z, tolerance);
        GC.KeepAlive(tile);
        return found;
    }

    private static Cell? FindCell(ReadOnlySpan<byte> data, int column, int index, float z, float tolerance)
    {
        var block = data[(8 + (column >> 6) * 12)..];
        var occupied = BinaryPrimitives.ReadUInt64LittleEndian(block);
        var bit = 1UL << (column & 63);
        if ((occupied & bit) == 0) return null;
        var offset = BinaryPrimitives.ReadInt32LittleEndian(block[8..]) +
            BitOperations.PopCount(occupied & (bit - 1)) * SurfaceBytes;
        var entry = data[offset..];
        if (entry[0] != Multiple)
        {
            var height = BinaryPrimitives.ReadSingleLittleEndian(entry[1..]);
            return Math.Abs(height - z) <= tolerance ? new(index, height, entry[0]) : null;
        }
        // Keep the same closest-floor tie break as the mutable builder.
        entry = data[BinaryPrimitives.ReadInt32LittleEndian(entry[1..])..];
        Cell? best = null;
        while (true)
        {
            var height = BinaryPrimitives.ReadSingleLittleEndian(entry[1..]);
            var gap = Math.Abs(height - z);
            if (gap <= tolerance)
            {
                best = new(index, height, entry[0] & 31);
                tolerance = gap;
            }
            if ((entry[0] & 128) == 0) return best;
            entry = entry[SurfaceBytes..];
        }
    }

    internal static byte[] EncodeTile(byte[] key, int x, int y,
        Func<float, float, float, float, TriangleGeometry> read, CancellationToken token)
    {
        var grid = new CollisionWalkGrid(x, y, Halo);
        var geometry = read(grid._left * Step, grid._bottom * Step, (grid._left + grid._width) * Step,
            (grid._bottom + grid._height) * Step);
        if (geometry.Triangles.Count != 0) grid.Build(geometry, token);
        using var output = new MemoryStream();
        output.Write(key);
        using (var zip = new BufferedStream(new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true), 32 * 1024))
        {
            Span<byte> record = stackalloc byte[RecordBytes];
            for (var row = 0; row < TileCells; row++)
            {
                token.ThrowIfCancellationRequested();
                for (var col = 0; col < TileCells; col++)
                for (var cell = grid._columns[(row + Halo) * grid._width + col + Halo]; cell != null; cell = cell.Next)
                {
                    if (++grid._recordCount > MaxRecords || !float.IsFinite(cell.Z))
                        throw new InvalidDataException("精细碰撞区块高度数据超出范围。");
                    BinaryPrimitives.WriteUInt16LittleEndian(record, (ushort)(row * TileCells + col));
                    record[2] = (byte)(cell.Clearance | (cell.ClearAbove ? 8 : 0) | (cell.Restored ? 16 : 0));
                    BinaryPrimitives.WriteSingleLittleEndian(record[3..], cell.Z);
                    zip.Write(record);
                }
            }
        }
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, grid._recordCount);
        output.Write(size);
        output.Write(SHA256.HashData(output.GetBuffer().AsSpan(0, (int)output.Length)));
        return output.ToArray();
    }

    internal static byte[] TileKey(string identity, uint map, int x, int y) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"collision-v1/{identity}/{map}/{x}/{y}")));

    internal static bool ValidTile(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key) =>
        data.Length >= 68 && data[..32].SequenceEqual(key) &&
        BinaryPrimitives.ReadInt32LittleEndian(data[^36..]) is >= 0 and <= MaxRecords &&
        SHA256.HashData(data[..^32]).AsSpan().SequenceEqual(data[^32..]);

    internal static CollisionWalkGrid DecodeTile(byte[] data, byte[] key, int x, int y) =>
        new(null, PackTile(data, key, x, y));

    // One 64-bit occupancy mask and one payload offset per 64 columns. A single
    // surface costs five bytes. Only stacked floors need an indirection.
    internal static byte[] PackTile(byte[] data, byte[] key, int x, int y)
    {
        if (!ValidTile(data, key)) throw new InvalidDataException($"精细碰撞区块校验失败 {x}/{y}。");
        var count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(data.Length - 36));
        if (count == 0 && data.Length == 68) return new byte[4];
        using var buffer = new MemoryStream(data, 32, data.Length - 68, writable: false);
        using var zip = new DeflateStream(buffer, CompressionMode.Decompress);
        var records = GC.AllocateUninitializedArray<byte>(count * RecordBytes);
        zip.ReadExactly(records);
        if (zip.ReadByte() != -1) throw new InvalidDataException("精细碰撞区块长度不匹配。");
        if (count == 0) return new byte[4];

        int distinct = 0, multiple = 0, restored = 0, prior = -1;
        bool stacked = false;
        for (var i = 0; i < records.Length; i += RecordBytes)
        {
            var record = records.AsSpan(i, RecordBytes);
            var index = BinaryPrimitives.ReadUInt16LittleEndian(record);
            var flags = record[2];
            var z = BinaryPrimitives.ReadSingleLittleEndian(record[3..]);
            if (index >= TileCells * TileCells || index < prior || flags >= 32 ||
                (flags & 7) is < 1 or > 6 || !float.IsFinite(z))
                throw new InvalidDataException("精细碰撞区块列数据无效。");
            if (index != prior) { distinct++; stacked = false; }
            else if (!stacked) { multiple++; stacked = true; }
            if ((flags & 16) != 0) restored++;
            prior = index;
        }

        var packed = new byte[HeaderBytes + (count + multiple) * SurfaceBytes + restored * 2];
        BinaryPrimitives.WriteInt32LittleEndian(packed, count);
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(4), restored);
        var next = HeaderBytes;
        var overflow = HeaderBytes + distinct * SurfaceBytes;
        var stairs = packed.Length - restored * 2;
        for (var i = 0; i < records.Length;)
        {
            var column = BinaryPrimitives.ReadUInt16LittleEndian(records.AsSpan(i));
            var block = packed.AsSpan(8 + (column >> 6) * 12, 12);
            var occupied = BinaryPrimitives.ReadUInt64LittleEndian(block);
            if (occupied == 0) BinaryPrimitives.WriteInt32LittleEndian(block[8..], next);
            BinaryPrimitives.WriteUInt64LittleEndian(block, occupied | (1UL << (column & 63)));
            var first = i;
            do
            {
                if ((records[i + 2] & 16) != 0)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(stairs), column);
                    stairs += 2;
                }
                i += RecordBytes;
            } while (i < records.Length && BinaryPrimitives.ReadUInt16LittleEndian(records.AsSpan(i)) == column);

            if (i == first + RecordBytes)
                records.AsSpan(first + 2, SurfaceBytes).CopyTo(packed.AsSpan(next));
            else
            {
                packed[next] = Multiple;
                BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(next + 1), overflow);
                for (var j = first; j < i; j += RecordBytes)
                {
                    records.AsSpan(j + 2, SurfaceBytes).CopyTo(packed.AsSpan(overflow));
                    if (j + RecordBytes < i) packed[overflow] |= 128;
                    overflow += SurfaceBytes;
                }
            }
            next += SurfaceBytes;
        }
        return packed;
    }
}

internal sealed partial class NavigationMeshCache
{
    private readonly Dictionary<string, LinkedListNode<(string Path, CollisionWalkGrid Tile)>> _collisionTiles = [];
    private readonly LinkedList<(string Path, CollisionWalkGrid Tile)> _recentCollisionTiles = [];
    private int _collisionBytes;
    private static string CollisionPath(string directory, int x, int y) =>
        Path.Combine(directory, "collision", FormattableString.Invariant($"{x}-{y}.grid"));

    internal void PrepareCollision(IWowNavigationArchive archive, WowMapGeometry source, uint map, int x, int y,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = CollisionPath(PreparedDirectory(archive, map), x, y);
        var key = CollisionWalkGrid.TileKey(Identity(archive), map, x, y);
        if (File.Exists(path) && new FileInfo(path).Length <= MaxTileBytes &&
            CollisionWalkGrid.ValidTile(File.ReadAllBytes(path), key)) return;
        var data = CollisionWalkGrid.EncodeTile(key, x, y,
            (left, bottom, right, top) => source.Read(left, bottom, right, top, token), token);
        token.ThrowIfCancellationRequested();
        if (data.Length > MaxTileBytes || !CollisionWalkGrid.ValidTile(data, key))
            throw new InvalidDataException($"预制碰撞区块 {map}/{x}/{y} 超出大小限制或校验失败。");
        WriteAtomically(path, data);
    }

    internal CollisionWalkGrid LoadCollision(IWowNavigationArchive archive, uint map, HuntRoutePoint from,
        HuntRoutePoint to, bool taxiLeg, bool localTravel, CancellationToken token)
    {
        var directory = PreparedDirectory(archive, map);
        var identity = Identity(archive);
        return CollisionWalkGrid.FromTiles(from, to, taxiLeg, localTravel, (x, y) =>
            ContainsPreparedTile(archive, map, x, y) ? LoadTile(x, y) : null, token);

        CollisionWalkGrid LoadTile(int x, int y)
        {
            if (SharedTileFor(archive, map, x, y, SharedLayer.Collision) is { } shared)
                return CollisionWalkGrid.MapTile(shared);
            var sourceMap = SourceMap(archive, map, x, y);
            var path = CollisionPath(sourceMap == map ? directory : PreparedDirectory(archive, sourceMap), x, y);
            lock (_collisionTiles)
            {
                if (_collisionTiles.TryGetValue(path, out var node))
                {
                    _recentCollisionTiles.Remove(node);
                    _recentCollisionTiles.AddFirst(node);
                    Interlocked.Increment(ref _memoryHits);
                    return node.Value.Tile;
                }
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > MaxTileBytes)
                    throw new InvalidDataException($"缺少有效的预制碰撞区块 {map}/{x}/{y}。");
                var key = CollisionWalkGrid.TileKey(identity, sourceMap, x, y);
                var tile = CollisionWalkGrid.DecodeTile(File.ReadAllBytes(path), key, x, y);
                Interlocked.Increment(ref _diskHits);
                Interlocked.Increment(ref _decodes);
                if (memoryTileLimit <= 0) return tile;
                _collisionTiles.Add(path, _recentCollisionTiles.AddFirst((path, tile)));
                _collisionBytes += tile.TileBytes;
                while (_collisionTiles.Count > memoryTileLimit || _collisionBytes > MaxMemoryBytes)
                {
                    var oldest = _recentCollisionTiles.Last!.Value;
                    _collisionBytes -= oldest.Tile.TileBytes;
                    _collisionTiles.Remove(oldest.Path);
                    _recentCollisionTiles.RemoveLast();
                }
                return tile;
            }
        }
    }
}
