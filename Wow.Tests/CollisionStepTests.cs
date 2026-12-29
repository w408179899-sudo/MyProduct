using System.Diagnostics;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class CollisionStepTests
{
    private static readonly RoutePosition Street = new(0, new(-4, 0, 0), DateTimeOffset.UnixEpoch);
    private static readonly HuntRoutePoint Upper = new(4, 0, .51975m);

    internal static void PreparedTiles()
    {
        // The four 96-yard tiles meet at the first owned sample (21.6, 21.6).
        // A step at that seam requires supporting treads from both neighbours.
        var start = Street with { Point = new(17.6m, 21.6m, 0) };
        HuntRoutePoint end = new(25.6m, 21.6m, .51975m);
        var mesh = new TriangleGeometry();
        Strip(14, 0, 21.75f, 0);
        Strip(21.75f, 0, 21.75f, .51975f);
        Strip(21.75f, .51975f, 30, .51975f);
        Strip(14, 8, 30, 8);
        var reference = new CollisionWalkGrid(start.Point, end, (_, _, _, _) => mesh, default);
        var saved = new Dictionary<(int X, int Y), byte[]>();
        foreach (var y in new[] { 177, 178 })
        foreach (var x in new[] { 177, 178 })
            saved.Add((x, y), CollisionWalkGrid.EncodeTile(Key(x, y), x, y, (_, _, _, _) => mesh, default));
        var tiles = saved.ToDictionary(p => p.Key, p =>
            CollisionWalkGrid.DecodeTile(p.Value, Key(p.Key.X, p.Key.Y), p.Key.X, p.Key.Y));
        var prepared = CollisionWalkGrid.FromTiles(start.Point, end, false, false, (x, y) => tiles[(x, y)], default);
        if (prepared.RestoredStepCells == 0 || prepared.RestoredStepCells != reference.RestoredStepCells ||
            prepared.Trace(start.Point, end) is not { } hit || hit != reference.Trace(start.Point, end) ||
            prepared.Trace(end, start.Point) is null ||
            prepared.Trace(start.Point with { Z = 8 }, end with { Z = 8 }) is null ||
            prepared.Trace(start.Point, end with { Z = 8 }) is not null)
            throw new InvalidOperationException("预制碰撞跨区块门槛或多层高度与原始网格不一致。");
        var route = prepared.Search(start, end, .5, null, default);
        if (route is null || !route.Waypoints.SequenceEqual(reference.Search(start, end, .5, null, default)!.Waypoints) ||
            prepared.Search(start, end, .5, HuntMonsterObstacles.Empty.WithTerrainExclusion(new(21.6m, 21.6m, 0)), default) is not null ||
            prepared.Search(start, end, .5, null, default) is null)
            throw new InvalidOperationException("预制碰撞网格未保持动态避让隔离。");
        WithinMappedFolder(folder =>
        {
            var path = Path.Combine(folder.FullName, "surface.map");
            var offsets = new Dictionary<(int X, int Y), (long Offset, int Size)>();
            using (var output = File.Create(path))
            foreach (var ((x, y), dataBlock) in saved)
            {
                var packed = CollisionWalkGrid.PackTile(dataBlock, Key(x, y), x, y);
                offsets[(x, y)] = (output.Position, packed.Length);
                output.Write(packed);
            }
            using var owner = new SharedMapFile(path);
            var mapped = CollisionWalkGrid.FromTiles(start.Point, end, false, false, (x, y) =>
            {
                var range = offsets[(x, y)];
                return CollisionWalkGrid.MapTile(new(owner, range.Offset, range.Size));
            }, default);
            if (mapped.Trace(start.Point, end) != hit ||
                mapped.Search(start, end, .5, null, default)?.Waypoints.SequenceEqual(route.Waypoints) != true ||
                mapped.Trace(start.Point with { Z = 8 }, end with { Z = 8 }) is null)
                throw new InvalidOperationException("映射区块的多层高度、探照和寻路应与预制数据一致。");
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++) _ = mapped.Trace(start.Point, end);
            if (GC.GetAllocatedBytesForCurrentThread() - before > 1024)
                throw new InvalidOperationException("直接探照共享区块不应重复创建逐格地面对象。");
        });
        var data = saved[(177, 177)];
        if (CollisionWalkGrid.ValidTile(data, Key(178, 177)))
            throw new InvalidOperationException("区块索引不匹配时不应复用缓存。");
        data[34] ^= 1;
        try
        {
            CollisionWalkGrid.DecodeTile(data, Key(177, 177), 177, 177);
            throw new InvalidOperationException("损坏区块不应加载。");
        }
        catch (InvalidDataException) { }
        var key = Key(177, 177);
        var empty = CollisionWalkGrid.EncodeTile(key, 177, 177, (_, _, _, _) => new(), default);
        _ = CollisionWalkGrid.DecodeTile(empty, key, 177, 177);
        if (Environment.GetEnvironmentVariable("WOW_COLLISION_MAP") is { Length: > 0 } directory)
            VerifyPreparedIronforge(directory);

        static byte[] Key(int x, int y) => CollisionWalkGrid.TileKey("offline", 0, x, y);
        void Strip(float x, float z, float nextX, float nextZ)
        {
            var i = mesh.VertexCount;
            mesh.AddVertex(new(x, z, 19.6f));
            mesh.AddVertex(new(x, z, 23.6f));
            mesh.AddVertex(new(nextX, nextZ, 23.6f));
            mesh.AddVertex(new(nextX, nextZ, 19.6f));
            mesh.AddTriangle(i, i + 1, i + 2);
            mesh.AddTriangle(i, i + 2, i + 3);
        }
    }

    private static void WithinMappedFolder(Action<DirectoryInfo> run)
    {
        var folder = Directory.CreateTempSubdirectory();
        try { run(folder); }
        finally { folder.Delete(true); }
    }

    private static void VerifyPreparedIronforge(string directory)
    {
        WithinMappedFolder(folder =>
        {
            using var archive = BundledNavigationArchive.Open(directory);
            var source = new WowMapGeometry(archive, 0);
            using var writer = new NavigationMeshCache(folder.FullName, requireStorage: true);
            HuntRoutePoint a = new(-4821, -1157, 502), b = new(-4740, -1116, 502);
            var tiles = new HashSet<(int X, int Y)>();
            _ = CollisionWalkGrid.FromTiles(a, b, false, false, (x, y) => { tiles.Add((x, y)); return null; }, default);
            foreach (var (x, y) in tiles)
            {
                writer.PrepareCollision(archive, source, 0, x, y, default);
                writer.PrepareSurface(archive, source, 0, x, y, default);
            }
            writer.CommitMap(archive, 0, [.. tiles]);
            using var reader = new NavigationMeshCache(folder.FullName);
            Check(reader.LoadCollision(archive, 0, a, b, false, false, default));
            var before = reader.Statistics;
            if (before.DiskHits != tiles.Count || before.Builds != 0)
                throw new InvalidOperationException("首轮应只读取预制区块。");
            var files = Directory.GetFiles(folder.FullName, "*.grid", SearchOption.AllDirectories);
            foreach (var file in files) File.Move(file, file + ".hold");
            for (var i = 0; i < 3; i++) Check(reader.LoadCollision(archive, 0, b, a, false, false, default));
            if (reader.Statistics != before with { MemoryHits = 3 * tiles.Count })
                throw new InvalidOperationException("重复寻路应仅从内存读取预制区块。");
            var logger = new InMemoryAppLogger();
            using (var navigation = new DmaHuntNavigation(() => directory, null, new(), reader, logger)
                { SmoothNavigation = true })
            {
                var start = new RoutePosition(0, new(-4752.1m,-1143.8m,502.208m), DateTimeOffset.UnixEpoch);
                var goal = new HuntRoutePoint(-4758.2m,-1133.4m,502.3182m);
                if (navigation.PlanArrival(start, goal, RouteArrival.Ground(.85), default, taxiLeg: true) is not
                        { DetailedGround: true, SmoothGround: not null } ||
                    reader.Statistics.MemoryHits <= 3 * tiles.Count || reader.Statistics.Builds != 0 ||
                    reader.Statistics.Decodes != tiles.Count)
                    throw new InvalidOperationException($"实际赶路入口未复用已加载的精细碰撞区块。{reader.Statistics} " +
                        string.Join(", ", logger.Entries.Select(e => e.Fields.GetValueOrDefault("result"))));
                if (navigation.PlanArrival(start, goal, RouteArrival.RadarCoordinate, default, taxiLeg: true) is not
                        { DetailedGround: true } || reader.Statistics.Decodes <= tiles.Count || reader.Statistics.Builds != 0)
                    throw new InvalidOperationException("落点扩大检查未通过预制碰撞表面。");
                var expanded = reader.Statistics;
                if (navigation.PlanArrival(start, goal, RouteArrival.RadarCoordinate, default, taxiLeg: true) is null ||
                    reader.Statistics.Decodes != expanded.Decodes || reader.Statistics.Builds != 0)
                    throw new InvalidOperationException("重复落点检查不应重建或解码。");
            }
            try
            {
                using var cold = new NavigationMeshCache(folder.FullName);
                cold.LoadCollision(archive, 0, a, b, false, false, default);
                throw new InvalidOperationException("预制区块缺失时不应重建或放行。");
            }
            catch (InvalidDataException) { }
            Console.WriteLine($"铁炉堡预制碰撞 {tiles.Count} 块，{reader.Statistics}");
            foreach (var file in files) File.Move(file + ".hold", file);
            var id = NavigationMeshCache.Identity(archive);
            foreach (var (x, y) in tiles)
            {
                writer.Get(id, 0, x, y, () => null, default);
                writer.Get(id + ClientGroundNavigation.DetailedCacheSuffix, 0, x, y, () => null, default);
            }
            writer.Pack(archive, 0, [.. tiles.OrderBy(t => t.Y).ThenBy(t => t.X)], new HashSet<(int, int)>(), default);
            foreach (var file in files) File.Delete(file);
            using var mapped = new NavigationMeshCache(folder.FullName, preparedOnly: true);
            Check(mapped.LoadCollision(archive, 0, a, b, false, false, default));
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var shared = mapped.LoadCollision(archive, 0, b, a, false, false, default);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Check(shared);
            if (mapped.Statistics is not { Builds: 0, Decodes: 0 } || mapped.Statistics.MemoryHits != tiles.Count ||
                bytes > 128 * 1024)
                throw new InvalidOperationException($"复用共享区块时额外创建了静态网格。{bytes} bytes, {mapped.Statistics}");
            Console.WriteLine($"铁炉堡映射 {tiles.Count} 块，复用分配 {bytes} bytes, {mapped.Statistics}");
        });

        static void Check(CollisionWalkGrid grid)
        {
            Walkable(grid, new(-4752.1m,-1143.8m,502.208m), new(-4758.2m,-1133.4m,502.3182m), .5);
            Walkable(grid, new(-4753.5m,-1138.4m,502.5164m), new(-4737.2m,-1116.1m,502.2126m), .5);
            Walkable(grid, new(-4820.6m,-1156.6m,502.2114m), new(-4796.5m,-1161m,502.5164m), .5);
            Walkable(grid, new(-4860m,-1138.3m,502.1792m), new(-4846.1m,-1154m,502.1789m), .5);
        }
    }

    internal static void ArrivalPriority()
    {
        var grid = Build();
        // The float estimate from -3.2 rounds to .5, but the published point is outside.
        var precise = new HuntRoutePoint(-2.69999999m, 0, 0);
        var near = grid.Search(Street, precise, .5, null, default);
        if (near is null || near.Waypoints[^1].X != -2.8m ||
            PathRecordingBuffer.Distance(near.Waypoints[^1], precise) > .5)
            throw new InvalidOperationException("候选站位复算超出半径时应继续寻找更近的落点。");
        var route = grid.Search(Street, Upper, 3.15, null, default, acceptLanding: _ => true);
        if (route is null || PathRecordingBuffer.Distance(route.Waypoints[^1], Upper) > .85)
            throw new InvalidOperationException("可直达时不应停在范围边缘");
        var farther = grid.Search(Street, Upper, 3.15, null, default, acceptLanding: p => p.X <= 2);
        if (farther is null || farther.Waypoints[^1].X != 2)
            throw new InvalidOperationException("近处不可用时应选最近的安全位置");
        var request = new CoordinateNavigationRequest("", Upper, true);
        var walk = request.WalkRoute(farther, 5);
        if (walk.ReachDistance != .85m || walk.CornerReachDistance != 5 ||
            !request.PlanningArrival.Contains(farther.Waypoints[^1], Upper) ||
            request.PlanningArrival.Contains(Upper with { X = 7.01m }, Upper) ||
            grid.Search(Street, Upper, 3.15, null, default, acceptLanding: _ => false) is not null)
            throw new InvalidOperationException("落点或停车容差越界");
    }

    internal static void ArrivalBarriers()
    {
        HuntRoutePoint from = new(-1, 0, 0), to = new(1, 0, 0);
        foreach (var coordinate in new[] { false, true })
        {
            if (!Scene().SupportsArrival(from, to, coordinate) ||
                Scene(wall: 3).SupportsArrival(from, to, coordinate) ||
                Scene(wall: 1).SupportsArrival(from, to, coordinate) ||
                Scene(gap: .6f).SupportsArrival(from, to, coordinate) ||
                Scene().SupportsArrival(from, to with { Z = 3 }, coordinate) ||
                new RadarSurfaceProbe(new()).SupportsArrival(from, to, coordinate))
                throw new InvalidOperationException("落点必须有同层地面并且无遮挡");
        }
        if (Scene(width: .15f).SupportsArrival(from, to, true) ||
            Scene(counter: true).SupportsArrival(from, to, true) ||
            !Scene(counter: true).SupportsArrival(from, to, false))
            throw new InvalidOperationException("坐标不能跨栏杆或悬空窄桥");
        static RadarSurfaceProbe Scene(float wall = 0, float gap = 0, float width = 2, bool counter = false)
        {
            var mesh = new TriangleGeometry();
            if (counter)
            {
                gap = .55f;
                Strip(-gap, 0, -gap, .9f);
                Strip(-gap, .9f, gap, .9f);
                Strip(gap, .9f, gap, 0);
            }
            Strip(-3, 0, -gap, 0);
            Strip(gap, 0, 3, 0);
            if (wall > 0) Strip(0, 0, 0, wall);
            return new(mesh);
            void Strip(float x, float z, float nextX, float nextZ)
            {
                var i = mesh.VertexCount;
                mesh.AddVertex(new(x, z, -width));
                mesh.AddVertex(new(x, z, width));
                mesh.AddVertex(new(nextX, nextZ, width));
                mesh.AddVertex(new(nextX, nextZ, -width));
                mesh.AddTriangle(i, i + 1, i + 2);
                mesh.AddTriangle(i, i + 2, i + 3);
            }
        }
    }

    internal static void PassableStep()
    {
        var grid = Build();
        var upstairs = Street with { Point = Upper };
        var exclusion = HuntMonsterObstacles.Empty.WithTerrainExclusion(default);
        if (grid.RestoredStepCells == 0 ||
            grid.Trace(Street.Point, Upper) is null || grid.Trace(Upper, Street.Point) is null ||
            grid.Search(Street, Upper, .5, null, default) is null ||
            grid.Search(upstairs, Street.Point, .5, null, default) is null ||
            grid.Search(Street, Upper, .5, exclusion, default) is not null ||
            grid.Search(Street, Upper, .5, null, default) is null)
            throw new InvalidOperationException("台阶应支持双向行走，每次搜索仍需单独检查动态障碍。");
        var narrow = HuntMonsterObstacles.Empty.WithForecasts([new(new(-3.8m, 0, 0), .04m, 1, true)]);
        if (grid.Search(Street, Upper, .5, narrow, default) is not { } detour || narrow.Blocks(detour))
            throw new InvalidOperationException("相邻两格之间的小禁区不能漏检。");
    }

    internal static void RejectBarriers()
    {
        CheckGridCorners();
        Reject("只有矮墙", Build(fence: true), Upper with { Z = 0 });
        Reject("缺少上层落脚面", Build(gap: true), Upper);
        Reject("踏面上方有低顶", Build(ceiling: true), Upper);
        Reject("台阶超过攀爬高度", Build(height: .65f), Upper with { Z = .65m });

        static void Reject(string name, CollisionWalkGrid grid, HuntRoutePoint goal)
        {
            if (grid.Trace(Street.Point, goal) is not null || grid.Search(Street, goal, .5, null, default) is not null)
                throw new InvalidOperationException($"{name}时不应接通两侧地面。");
        }
    }

    private static void CheckGridCorners()
    {
        // The A* detour around the missing middle cell must survive waypoint shortening.
        var mesh = new TriangleGeometry();
        for (var x = -5; x <= 5; x++)
        for (var y = -5; y <= 5; y++)
            if (x != 0 || y != 0) Cell(x, y, 0);
        var grid = new CollisionWalkGrid(new(-2,-2,0), new(2,2,0), (_, _, _, _) => mesh, default);
        Walkable(grid, new(-.8m,-.4m,0), new(0,.4m,0), .05);

        // The side cells connect to the low corner, but not to the opposite raised corner.
        mesh = new TriangleGeometry();
        Cell(0, 0, 0);
        Cell(1, 0, -.5f);
        Cell(0, 1, -.5f);
        Cell(1, 1, .5f);
        var high = new HuntRoutePoint(.4m, .4m, .5m);
        grid = new(default, high, (_, _, _, _) => mesh, default);
        if (grid.Trace(default, high) is not null || grid.Trace(high, default) is not null ||
            grid.Search(new(0, default, default), high, .05, null, default) is not null)
            throw new InvalidOperationException("对角两侧落差过大，不得从低层斜穿至高层。");

        void Cell(int x, int y, float height)
        {
            var px = x * .4f;
            var py = y * .4f;
            var i = mesh.VertexCount;
            mesh.AddVertex(new(px - .18f, height, py - .18f));
            mesh.AddVertex(new(px - .18f, height, py + .18f));
            mesh.AddVertex(new(px + .18f, height, py + .18f));
            mesh.AddVertex(new(px + .18f, height, py - .18f));
            mesh.AddTriangle(i, i + 1, i + 2);
            mesh.AddTriangle(i, i + 2, i + 3);
        }
    }

    private static void Walkable(CollisionWalkGrid grid, HuntRoutePoint start, HuntRoutePoint end, double radius)
    {
        var leg = grid.Search(new(0, start, default), end, radius, null, default)
            ?? throw new InvalidOperationException($"缺少可达路线 {start} -> {end}");
        var prior = start;
        foreach (var point in leg.Waypoints)
        {
            if (grid.Trace(prior, point, leg.StartCorrection == point) is not { } hit || Math.Abs(hit.End.Z - point.Z) > .1m)
                throw new InvalidOperationException($"压缩后的拐角无法连续行走 {prior} -> {point}");
            prior = point;
        }
    }

    internal static void CorrectDeparture()
    {
        var grid = Build();
        var raised = Street with { Point = Street.Point with { Z = .983m } };
        var route = grid.Search(raised, Upper, .5, null, default);
        if (route?.StartCorrection is not { } stand || route.Start != raised.Point ||
            route.Waypoints[0] != stand || route.ToWalkRequest(5).CornerReachOverride!(0) != .4m ||
            grid.Trace(raised.Point, stand) != null || grid.Trace(raised.Point, stand, true) == null ||
            grid.Search(Street, Upper, .5, null, default)?.StartCorrection != null)
            throw new InvalidOperationException("纠偏只适用于起点，不能受普通拐点滑块影响。");
        foreach (var z in new[] { 1.26m, -1m, 5m })
            if (grid.Search(Street with { Point = Street.Point with { Z = z } }, Upper, .5, null, default) != null)
                throw new InvalidOperationException("不得跨楼层或从地面以下吸附。");
        foreach (var blocked in new[] { Build(gap: true), Build(ceiling: true), Build(height: 1), Build(fence: true) })
            if (blocked.Search(raised, Upper, .5, null, default) != null)
                throw new InvalidOperationException("纠偏不得跨墙、越过断层或低顶。");
        if (grid.Search(raised, Upper, .5, HuntMonsterObstacles.Empty.WithTerrainExclusion(default), default) != null)
            throw new InvalidOperationException("纠偏不能穿过动态禁区。");
        if (Build(lowRoof: true).Search(raised, Upper, .5, null, default) is not null)
            throw new InvalidOperationException("起点上方净空不足不能向下吸附。");
        if (grid.Search(Street, Upper, .5, null, default, verifyDeparture: true)?.StartCorrection is null)
            throw new InvalidOperationException("普通网格起点失配时可使用已核实的同层碰撞地面。");
        foreach (var (inner, outer) in new[] { (0, 1), (1, 3), (3, 5), (5, 0) })
        {
            var limits = HuntMonsterObstacles.Empty.WithForecasts([new(Street.Point, inner + .1m, 2, true)]);
            var next = grid.Search(raised, Upper, .5, limits, default);
            if (outer == 0 && next == null) continue;
            if (next?.StartCorrection is not { } point || point.X - Street.Point.X <= inner ||
                point.X - Street.Point.X > outer || limits.Blocks(next))
                throw new InvalidOperationException($"纠偏落脚点未按 {inner} 到 {outer} 码的范围选择。");
        }
        try
        {
            grid.Search(raised, Upper, .5, null, new CancellationToken(true));
            throw new InvalidOperationException("已取消的规划不能继续纠偏。");
        }
        catch (OperationCanceledException) { }
    }

    // The vertical face is between samples. Its padded upper edge overlaps
    // the last street cell, like the 0.51975 yd rise at the Ironforge entrance.
    private static CollisionWalkGrid Build(float height = .51975f, bool fence = false,
        bool gap = false, bool ceiling = false, bool lowRoof = false)
    {
        var mesh = new TriangleGeometry();
        const float edge = .15f;
        Strip(-6, 0, edge, 0);
        Strip(edge, 0, edge, height);
        Strip(gap ? 1 : edge, fence ? 0 : height, 6, fence ? 0 : height);
        if (ceiling) Strip(1, 1.8f, -.2f, 1.8f);
        if (lowRoof) Strip(-3, 2.6f, -5, 2.6f);
        return new(Street.Point, Upper, (_, _, _, _) => mesh, default);

        void Strip(float x, float z, float nextX, float nextZ)
        {
            var i = mesh.VertexCount;
            mesh.AddVertex(new(x, z, -2));
            mesh.AddVertex(new(x, z, 2));
            mesh.AddVertex(new(nextX, nextZ, 2));
            mesh.AddVertex(new(nextX, nextZ, -2));
            mesh.AddTriangle(i, i + 1, i + 2);
            mesh.AddTriangle(i, i + 2, i + 3);
        }
    }

    internal static void VerifyIronforgeTaxi(string directory)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "camp-npcs.json");
            var log = new InMemoryAppLogger();
            var cursor = 0;
            using var nav = new DmaHuntNavigation(() => directory, null, new(), new NavigationMeshCache(folder.FullName),
                log, npcFile: file) { SmoothNavigation = true };
            Check(new(-5345.445m,-2933.259m,324.361m), new(-4963.188m,-904.619m,505.0881m), 38, 1572, 1573);
            Check(new(-4960.676m,-908.723m,503.8368m), new(-5138.221m,-2774.372m,332.4728m), 2.25, 1573, 1572);
            Check(new(-4959.707m,-908.5015m,503.8369m), new(-5005.441m,-3621.24m,298.898m), 2.25, 1573, 1572);
            var hub = TaxiStation.Catalog.Single(s => s.EntryId == 1573);
            var exact = hub.Landing with { X = hub.Landing.X + 196.8m, Y = hub.Landing.Y + 262.4m };
            var far = hub.Landing with { X = hub.Landing.X + 228, Y = hub.Landing.Y + 304 };
            if (!CollisionWalkGrid.WithinDistance(hub.Landing, exact, CollisionWalkGrid.MaxDistance) ||
                !CollisionWalkGrid.WithinDistance(hub.Landing, far, CollisionWalkGrid.MaxTaxiDistance) ||
                CollisionWalkGrid.WithinDistance(hub.Landing, far with { X = far.X + .01m }, CollisionWalkGrid.MaxTaxiDistance))
                throw new InvalidOperationException("接驳网格应包括 328 和 380 码边界，不能扩大到更远目标。");
            var trainer = RadarAtlas.Reference(0).Marks.Single(m => m.Entry == 5147);
            var stand = ColdWalk("1573 -> 5147", hub.Landing, trainer.Point, trainer.ServiceArrival!.Value);
            ColdWalk("5147 -> 1573", stand, hub.Master, RouteArrival.FlightMaster);
            var mage = RadarAtlas.Reference(0).Marks.Single(m => m.Entry == 7312);
            var beside = new RoutePosition(0, new(-4612.839m, -928.1461m, 501.0674m), DateTimeOffset.UtcNow);
            var range = mage.ServiceArrival!.Value;
            if (nav.PlanArrival(beside, mage.Point, range, default) is not { Waypoints.Count: 0 })
                throw new InvalidOperationException("同层已在训练师交互范围，应原地到达。");
            if (nav.PlanArrival(beside with { Point = beside.Point with { Z = 504.2m } }, mage.Point, range, default)
                is { Waypoints.Count: 0 })
                throw new InvalidOperationException("训练师在另一层时不可原地到达。");

            HuntRoutePoint ColdWalk(string stage, HuntRoutePoint start, HuntRoutePoint goal, RouteArrival limit)
            {
                using var cold = new DmaHuntNavigation(() => directory, null, new(), null, log) { SmoothNavigation = true };
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var timer = Stopwatch.StartNew();
                try
                {
                    var leg = cold.PlanArrival(new(0, start, DateTimeOffset.UtcNow), goal, limit, budget.Token, taxiLeg: true);
                    if (leg is not { Waypoints.Count: > 0, SmoothGround: { } ground } || !limit.Contains(leg.Waypoints[^1], goal))
                        throw new InvalidOperationException($"长距离斜向接驳失败 {stage}");
                    var trace = ground.Open();
                    var prior = start;
                    foreach (var waypoint in leg.Waypoints)
                    {
                        if (trace(prior, waypoint) is not { } hit || Math.Abs(hit.End.Z - waypoint.Z) > .1m)
                            throw new InvalidOperationException($"斜向接驳地面断开 {stage} {prior} -> {waypoint}");
                        prior = waypoint;
                    }
                    return prior;
                }
                finally { Report($"cold {stage}", timer.ElapsedMilliseconds); }
            }

            void Check(HuntRoutePoint start, HuntRoutePoint end, double reach, uint from, uint to)
            {
                using var budget = new CancellationTokenSource(PointTaxiRoute.SelectionBudgetMs);
                var timer = Stopwatch.StartNew();
                var plan = PointTaxiRoute.Choose(nav, new(0, start, DateTimeOffset.UtcNow), end, RouteArrival.Ground(reach),
                    800, null, HuntMonsterObstacles.Empty, budget.Token, out var reason, Guid.NewGuid(), (stage, fields) =>
                    {
                        if (stage == "leg") Report($"choose {fields["stage"]} {fields["station"]}", fields["legMs"]);
                    }, purpose: "maintenance");
                Console.WriteLine($"Choose {from} -> {to} {reason} elapsedMs={timer.ElapsedMilliseconds}");
                if (plan?.From.EntryId != from || plan.To.EntryId != to || plan.To.Verified || File.Exists(Path.ChangeExtension(file, ".db")))
                    throw new InvalidOperationException($"缺少本地资料时接驳失败 {from} -> {to} {reason}");
                // Plan each walk from the observed position. Only the departure has a preflight grid.
                Walk($"departure {from}", start, plan.From.Master, RouteArrival.FlightMaster);
                Walk($"landing {to}", plan.To.Landing, end, RouteArrival.Ground(reach));
                Console.WriteLine($"Verified {from} -> {to}, estimated flight {plan.Seconds:F1}s");
            }

            void Walk(string stage, HuntRoutePoint origin, HuntRoutePoint to, RouteArrival limit)
            {
                var departure = stage.StartsWith("departure", StringComparison.Ordinal);
                using var budget = new CancellationTokenSource(PointTaxiRoute.LegBudgetMs);
                var timer = Stopwatch.StartNew();
                var first = cursor;
                try
                {
                    var actual = origin with { X = origin.X + .05m };
                    var leg = nav.PlanArrival(new(0, actual, DateTimeOffset.UtcNow), to, limit, budget.Token, taxiLeg: true);
                    if (leg is not { Waypoints.Count: > 0 } || leg.Start != actual || !limit.Contains(leg.Waypoints[^1], to))
                        throw new InvalidOperationException($"实际步行阶段接驳失败 {stage} {actual} -> {to}");
                    if (departure &&
                        !log.Entries.Skip(first).Any(e => e.EventName == "hunt.navigation.collision_grid" &&
                        e.Fields["cached"] is true && e.Fields["result"] is "planned"))
                        throw new InvalidOperationException($"接驳重规划未复用选站的静态网格 {stage}");
                }
                finally { Report($"walk {stage}", timer.ElapsedMilliseconds); }
            }

            void Report(string stage, object? elapsed)
            {
                var entries = log.Entries;
                var grid = entries.Skip(cursor).LastOrDefault(e => e.EventName == "hunt.navigation.collision_grid");
                var detail = grid?.Fields is { } f ? $"gridMs={f["elapsedMs"]} gridReadyMs={f["gridReadyMs"]} " +
                    $"margin={f["gridMargin"]} cached={f["cached"]} phase={f["phase"]} result={f["result"]}" : "grid=none";
                Console.WriteLine($"{stage} elapsedMs={elapsed:F0} {detail}");
                cursor = entries.Count;
            }
        }
        finally { folder.Delete(true); }
    }

    internal static void VerifyIronforge(string directory)
    {
        using (var archive = BundledNavigationArchive.Open(directory))
        {
            var terrain = new WowMapGeometry(archive, 0);
            var grid = new CollisionWalkGrid(new(-4821,-1157,502), new(-4740,-1116,502),
                (x, y, x2, y2) => terrain.Read(x, y, x2, y2, default), default);
            Walkable(grid, new(-4752.1m,-1143.8m,502.208m), new(-4758.2m,-1133.4m,502.3182m), .5);
            Walkable(grid, new(-4753.5m,-1138.4m,502.5164m), new(-4737.2m,-1116.1m,502.2126m), .5);
            Walkable(grid, new(-4820.6m,-1156.6m,502.2114m), new(-4796.5m,-1161m,502.5164m), .5);
            Walkable(grid, new(-4860m,-1138.3m,502.1792m), new(-4846.1m,-1154m,502.1789m), .5);
        }
        var start = new RoutePosition(0, new(-4926.515m, -950.5002m, 501.56m), DateTimeOffset.UnixEpoch);
        var log = new InMemoryAppLogger();
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "ironforge-test-mesh"));
        using var preview = new DmaHuntNavigation(() => directory, null, new(), cache, log);
        using var walking = new DmaHuntNavigation(() => directory, null, new(), cache, log) { SmoothNavigation = true };
        var counter = start with { Point = new(-4962.039m, -905.6172m, 503.8383m) };
        HuntRoutePoint field = new(-5412.270m, -905.905m, 393.31m);
        var exit = walking.PlanTravelLeg(counter, field, 2.25, default);
        if (exit is not { SmoothGround: { } exitGround, Waypoints.Count: > 0 } ||
            PathRecordingBuffer.Distance(exit.Waypoints[^1], field) + (double)exit.FinalReach > 2.25)
            throw new InvalidOperationException("铁炉堡拍卖行出城路线未抵达挂机点。");
        var traceExit = exitGround.Open();
        var priorExit = counter.Point;
        foreach (var next in exit.Waypoints)
        {
            if (traceExit(priorExit, next) is not { } hit || Math.Abs(hit.End.Z - next.Z) > .1m)
                throw new InvalidOperationException($"出城路线地面不连续 {priorExit} -> {next}");
            priorExit = next;
        }
        Console.WriteLine($"Ironforge exit length={exit.Length:F1} points={exit.Waypoints.Count}");
        var returnStart = start with { Point = new(-5412.409m, -905.3181m, 392.5973m) };
        HuntRoutePoint remus = new(-4963.188m, -904.619m, 505.0867m);
        var inbound = walking.PlanArrival(returnStart, remus, RouteArrival.Auctioneer, default);
        var displayed = preview.PlanArrival(returnStart, remus, RouteArrival.Auctioneer, default);
        if (inbound is not { SmoothGround: { } returnGround, Waypoints.Count: > 0 } ||
            displayed is null || !displayed.Waypoints.SequenceEqual(inbound.Waypoints) ||
            !RouteArrival.Auctioneer.Contains(inbound.Waypoints[^1], remus))
            throw new InvalidOperationException("丹莫罗返程预览和行走必须到达雷姆斯交互范围。");
        var traceReturn = returnGround.Open();
        var previous = returnStart.Point;
        foreach (var next in inbound.Waypoints)
        {
            if (traceReturn(previous, next) is not { } hit || Math.Abs(hit.End.Z - next.Z) > .1m)
                throw new InvalidOperationException($"回城地面不连续 {previous} -> {next}");
            previous = next;
        }
        Console.WriteLine($"Ironforge return length={inbound.Length:F1} points={inbound.Waypoints.Count}");
        var quest = RadarAtlas.Reference(0).Marks.Single(m => m.Entry == 7936);
        var plaza = start with { Point = new(-4751.365m, -1051.625m, 502.2126m) };
        foreach (var limit in new[] { RouteArrival.RadarCoordinate, quest.ServiceArrival!.Value })
        {
            var shown = preview.PlanArrival(plaza, quest.Point, limit, default);
            var path = walking.PlanArrival(plaza, quest.Point, limit, default);
            if (shown is null || path is not { Waypoints.Count: > 0 } || !shown.Waypoints.SequenceEqual(path.Waypoints) ||
                !limit.Contains(path.Waypoints[^1], quest.Point)) throw new InvalidOperationException("7936 预览与执行落点不一致");
            Console.WriteLine($"7936 radius={limit.Radius} distance={PathRecordingBuffer.Distance(path.Waypoints[^1], quest.Point):F3}");
        }
        foreach (var entry in new uint[] { 8720, 9859, 8671 })
        {
            var npc = RadarAtlas.Reference(0).Marks.Single(m => m.Entry == entry);
            var arrival = RouteArrival.Auctioneer;
            var shown = preview.PlanArrival(start, npc.Point, arrival, default);
            var route = walking.PlanArrival(start, npc.Point, arrival, default);
            if (shown == null || route is not { Waypoints.Count: > 0, SmoothGround: { } ground } ||
                !route.Waypoints.SequenceEqual(shown.Waypoints) || !arrival.Contains(route.Waypoints[^1], npc.Point))
                throw new InvalidOperationException($"{npc.Name} 预览与执行路线不一致或未到交互范围。");
            var trace = ground.Open();
            var from = start.Point;
            foreach (var point in route.Waypoints)
            {
                if (trace(from, point) is not { } hit || Math.Abs(hit.End.Z - point.Z) > .1m)
                    throw new InvalidOperationException($"{npc.Name} 地面不连续，{from} 到 {point}。");
                from = point;
            }
            Console.WriteLine($"{entry} {npc.Name} length={route.Length:F3} points={route.Waypoints.Count} " +
                $"distance={PathRecordingBuffer.Distance(from, npc.Point):F3} height={Math.Abs(from.Z - npc.Point.Z):F3}");
        }
        var inn = new HuntRoutePoint(-4840.670m,-857.094m,501.997m);
        foreach (var origin in new HuntRoutePoint[] { new(-4823.029m,-1153.439m,502.2097m),
            new(-4864.89m,-1109.99m,502.21m), new(-4863.732m,-1109.558m,502.6942m) })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var detour = walking.PlanArrival(start with { Point = origin }, inn, RouteArrival.Ground(4), deadline.Token);
            Console.WriteLine($"5111 from={origin} length={detour?.Length} first={detour?.Waypoints.First()}");
            if (detour is null || !RouteArrival.Ground(4).Contains(detour.Waypoints[^1], inn) ||
                !walking.AllowsFixedRoute(detour)) throw new InvalidOperationException("铁炉堡旅店路线未绕开内置墙。");
        }
        var departure = start with { Point = new(-4962.265m, -907.0222m, 504.8201m) };
        var master = new HuntRoutePoint(-4821.125m, -1152.396m, 502.2125m);
        foreach (var planner in new[] { preview, walking })
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var leg = planner.PlanArrival(departure, master, RouteArrival.FlightMaster, budget.Token);
            Console.WriteLine($"1573 elapsed={timer.ElapsedMilliseconds} length={leg?.Length} correction={leg?.StartCorrection} end={leg?.Waypoints.Last()}");
            if (leg?.StartCorrection is not { } first || leg.Waypoints[0] != first ||
                !RouteArrival.FlightMaster.Contains(leg.Waypoints[^1], master))
                throw new InvalidOperationException("拍卖行起点纠偏后未能到达铁炉堡飞行师。");
            if (planner == preview) continue;
            var trace = leg.SmoothGround!.Open();
            var prior = departure.Point;
            foreach (var point in leg.Waypoints)
            {
                if (trace(prior, point) is not { } hit || Math.Abs(hit.End.Z - point.Z) > .1m)
                    throw new InvalidOperationException($"纠偏路线地面断开 {prior} -> {point}");
                prior = point;
            }
        }
    }
}
