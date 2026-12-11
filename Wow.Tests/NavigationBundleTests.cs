using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class NavigationBundleTests
{
    internal static void VerifyInnDoorway(string directory)
    {
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "inn-doorway-test-mesh"));
        using var navigation = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance);
        var room = new HuntRoutePoint(-1600.051m, 3137.420m, 46.49479m);
        var merchant = new HuntRoutePoint(-1701.760m, 3112.569m, 32.64042m);
        var porch = new HuntRoutePoint(-1607.333m, 3128.501m, 47.359m);
        var start = new RoutePosition(1, room, DateTimeOffset.UnixEpoch);

        var outward = navigation.PlanTravelLeg(start, merchant, 2.75, default);
        Check(outward is { ThroughDoor: true, Waypoints.Count: > 0 } &&
            outward.Waypoints.Any(point => PathRecordingBuffer.Distance(point, porch) < 4) &&
            PointTaxiRoute.WithinReach(outward.Waypoints[^1], merchant, 2.75),
            "自动寻路须从旅店右下的门口出去并到达图克，无需手动画门线。");

        var inward = navigation.PlanTravelLeg(start with { Point = merchant }, room, 1.4, default);
        Check(inward is { ThroughDoor: true, Waypoints.Count: > 0 } &&
            inward.Waypoints.Any(point => PathRecordingBuffer.Distance(point, porch) < 4) &&
            PointTaxiRoute.WithinReach(inward.Waypoints[^1], room, 1.4),
            "同一门口的反向路线须从图克走回旅店。");
        Console.WriteLine($"Verified automatic inn doorway in both directions ({outward!.Length:F1}/{inward!.Length:F1} yd).");
    }

    internal static void VerifyOrgrimmarRepairRoundtrip(string directory)
    {
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "orgrimmar-test-mesh"));
        using var navigation = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance);
        var city = TaxiStation.Catalog.Single(station => station.EntryId == 3310);
        var crossroads = TaxiStation.Catalog.Single(station => station.EntryId == 3615);
        var auction = new HuntRoutePoint(1686.421m, -4461.672m, 18.82142m);
        var repair = new HuntRoutePoint(-351.1844m, -2556.512m, 95.78769m);
        var origin = new RoutePosition(1, auction, DateTimeOffset.UnixEpoch);
        var blockedAt = origin with { Point = new(1671.463m, -4337.423m, 60.50653m) };

        var recovery = navigation.PlanTravelLeg(blockedAt, city.Master, 2.75, default);
        Check(recovery is { Waypoints.Count: > 0 } &&
            PointTaxiRoute.WithinReach(recovery.Waypoints[^1], city.Master, 2.75),
            "停在奥格瑞玛上层楼梯拐角后，正式选线仍需找到到多拉斯的路。");

        var outbound = navigation.PlanTravelLeg(origin, city.Master, 2.75, default);
        var inbound = navigation.PlanTravelLeg(origin with { Point = city.Landing }, auction, .85, default);
        Check(outbound is { DetailedGround: true, Waypoints.Count: > 10, RecordedPassages: > 0, JumpWaypoints.Count: 1 } &&
            PointTaxiRoute.WithinReach(outbound.Waypoints[^1], city.Master, 2.75),
            "从拍卖师出发要连续接入街道与飞行塔楼梯，到达多拉斯。");
        Check(inbound is { DetailedGround: true, Waypoints.Count: > 10, RecordedPassages: > 0, JumpWaypoints.Count: 0 } &&
            PointTaxiRoute.WithinReach(inbound.Waypoints[^1], auction, .85),
            "降落后要连续下楼梯、接入街道并回到拍卖师出发点。");
        foreach (var walk in new[] { outbound!.ToWalkRequest(), inbound!.ToWalkRequest() })
        {
            var corners = Enumerable.Range(0, walk.Route.Points.Count - 1).ToArray();
            Check(corners.Any(index => walk.CornerReachOverride?.Invoke(index) == .90m) &&
                corners.Any(index => walk.Route.Points[index].Y < -4400m && walk.CornerReachOverride?.Invoke(index) is null) &&
                walk.JumpWaypoints.All(index => walk.CornerReachOverride?.Invoke(index) is null),
                "奥格瑞玛实际地图的上下塔路线中，楼梯可放宽，拍卖区街道和记录跳点沿用原判定。");
        }
        var toRepair = PointTaxiRoute.Choose(navigation, origin, repair, .85m, 800, null,
            HuntMonsterObstacles.Empty, default, out var outboundReason);
        var toAuction = PointTaxiRoute.Choose(navigation, origin with { Point = repair }, auction, .85m, 800, null,
            HuntMonsterObstacles.Empty, default, out var inboundReason);
        var boundAuctioneer = new HuntRoutePoint(1687.257m, -4464.714m, 20.06493m);
        var auctionApproach = navigation.PlanTravelLeg(origin with { Point = city.Landing }, boundAuctioneer, 6, default);
        Check(auctionApproach is { RecordedPassages: > 0, Waypoints.Count: > 10 } &&
            PointTaxiRoute.WithinReach(auctionApproach.Waypoints[^1], boundAuctioneer, 6),
            "手动整备最后一段可以下塔并到已绑定拍卖师附近。");
        Check(toRepair?.From == city && toRepair.To == crossroads,
            $"去程应使用奥格瑞玛到十字路口的正常航线。{outboundReason}");
        Check(toAuction?.From == crossroads && toAuction.To == city,
            $"返程应使用十字路口到奥格瑞玛的正常航线。{inboundReason}");
        Console.WriteLine($"Verified Orgrimmar ↔ Crossroads. City walks: {outbound!.Waypoints.Count}/{inbound!.Waypoints.Count} waypoints.");
    }

    public static void RegistersMapsUnlockedBy71346()
    {
        var hyjal = WowNavigationMaps.All.SingleOrDefault(map => map.Id == 2981);
        var barrowDeeps = WowNavigationMaps.All.SingleOrDefault(map => map.Id == 3052);
        Check(hyjal is { WdtId: 7096265, ParentMapId: -1, Name: "Hyjal Summit" },
            "71346 Map.db2 registers the Hyjal Summit terrain.");
        Check(barrowDeeps is { WdtId: 7642759, ParentMapId: -1, Name: "The Barrow Deeps" },
            "71346 Map.db2 registers the Barrow Deeps terrain.");
        Check(WowNavigationMaps.DataBuild == new Version(1, 60, 1, 71139),
            "The map registry must keep the resource version of the existing navigation ZIP.");
    }

    public static void ExportsReferencedFiles()
    {
        var index = new byte[64 * 64 * 32];
        Put(index, 0, 101);
        Put(index, 4, 102);
        Put(index, 32, 101);
        Put(index, 36, 102);
        var doodad = new byte[36];
        Put(doodad, 0, 103);
        doodad[34] = 0x40;
        var building = new byte[64];
        Put(building, 0, 104);
        building[56] = 8;
        var root = new byte[8];
        Put(root, 4, 3);
        var groups = new byte[12];
        Put(groups, 0, 105);
        Put(groups, 4, 106);
        var points = new byte[36];
        var vertices = new[] { 2f, 3f, 7f, 3f, 3f, 7f, 2f, 4f, 7f };
        for (var i = 0; i < vertices.Length; i++) Put(points, i * 4, BitConverter.SingleToUInt32Bits(vertices[i]));
        var files = new Dictionary<uint, byte[]>
        {
            [775971] = Chunk("MAID", index),
            [782779] = Chunk("MAID", index),
            [791060] = Chunk("MODF", building),
            [101] = [1, 2, 3],
            [102] = [.. Chunk("MDDF", doodad), .. Chunk("MODF", building)],
            [103] = [4, 5],
            [104] = [.. Chunk("MOHD", root), .. Chunk("GFID", groups)],
            [105] = Chunk("MOGP", [.. new byte[68], .. Chunk("MOVT", points),
                .. Chunk("MOVI", [0, 0, 1, 0, 2, 0]), .. Chunk("MOPY", [8, 0])]),
            [106] = Chunk("MOGP", new byte[68])
        };
        var folder = Directory.CreateTempSubdirectory("wow-nav-bundle-");
        try
        {
            using var source = new FixtureArchive(files);
            var export = Path.Combine(folder.FullName, "script");
            var maps = new[] { WowNavigationMaps.Get(0), WowNavigationMaps.Get(1), WowNavigationMaps.Get(34), WowNavigationMaps.Get(3217) };
            var result = NavigationDataExporter.Export(source, export, null, default, maps);
            Check(result.Resources == files.Count && result.Maps.Count(map => map.Included) == 3, "The resource closure is incomplete.");
            Check(!File.Exists(Path.Combine(export, ".build.info")), "The test unexpectedly has a game installation.");
            using (var archive = ZipFile.OpenRead(Path.Combine(export, BundledNavigationArchive.FileName)))
            using (var manifest = new StreamReader(archive.GetEntry("manifest.txt")!.Open(), Encoding.UTF8))
                Check(manifest.ReadToEnd() == "WOWwow-navigation/1\n1.60.1.71139\n",
                    "The release must read and write the existing navigation bundle manifest when the map geometry is unchanged.");
            using (var packed = BundledNavigationArchive.Open(export))
            {
                foreach (var (id, bytes) in files)
                    Check(packed.Read(id).AsSpan().SequenceEqual(bytes), $"Resource {id} changed during packaging.");
                var stockade = new WowMapGeometry(packed, 34);
                var near = stockade.Read(-5, -5, 0, 0, default);
                var far = stockade.Read(-50, -50, -6, -6, default);
                Check(near.Triangles.Count == 3 && near.Vertices.Contains(-2f) && far.Triangles.Count == 0,
                    "The global WMO was not placed and clipped in world space.");
                var terrain = stockade.ReadRadarTerrain(34, new(new(-5, -5, 0, 0), 1), default);
                Check(terrain.Triangles is [{ A.Z: 7, B.Z: 7, C.Z: 7 }] && terrain.Coverage.Length == 1,
                    "室内没有 ADT 地形时绘制全局建筑的地面。");
            }
            var prebuilt = Path.Combine(folder.FullName, "navigation-mesh");
            var reported = new List<(uint Map, int Done, int Total)>();
            ClientGroundNavigation.Prebuild(export, new(prebuilt, memoryTileLimit: 0, requireStorage: true), 34,
                (map, done, total) => reported.Add((map, done, total)), default);
            Check(reported is [{ Map: 34, Done: 0 }, .., { Map: 34 }] && reported[^1].Total > 0 &&
                reported[^1].Done == reported[^1].Total &&
                Directory.GetFiles(prebuilt, "*.bin", SearchOption.AllDirectories).Length == reported[^1].Total,
                "Prebuilding did not publish every covered indoor tile.");
            var broken = Path.Combine(folder.FullName, "broken");
            files.Remove(106);
            Throws(() => NavigationDataExporter.Export(source, broken, null, default, maps));
            Check(!Directory.EnumerateFiles(broken).Any(), "An incomplete resource pack was published.");
            Throws(() => NavigationDataExporter.Export(source, export, null, default, maps));
        }
        finally { folder.Delete(recursive: true); }
    }

    public static void RadarTerrainFromClientTiles()
    {
        var index = new byte[64 * 64 * 32];
        Put(index, (32 * 64 + 32) * 32, 101);
        Put(index, (33 * 64 + 32) * 32, 102);
        using var archive = new FixtureArchive(new()
        {
            [782779] = Chunk("MAID", index),
            [101] = TerrainTile(32, 32, 22, hole: true),
            [102] = TerrainTile(33, 32, 96)
        });
        var geometry = new WowMapGeometry(archive, 1);
        var viewport = new RadarTerrainView(new(-630, -75, -3, -1), 1);
        var scene = geometry.ReadRadarTerrain(1, viewport, default);
        Check(scene.Triangles.Any(triangle => triangle.A.Z == 22 && triangle.A.X > -12) &&
            scene.Triangles.Any(triangle => triangle.A.Z == 96 && triangle.A.X < -600),
            "同一视野完整读取相邻地块，地面高度相差几十码也都显示。");
        var hole = new RadarTerrainView(new(-7, -7, -1, -1), 1);
        Check(geometry.ReadRadarTerrain(1, hole, default).Triangles.Length == 0, "细节图保留客户端地洞。");
        var coarse = geometry.ReadRadarTerrain(1, viewport with { Step = 4 }, default);
        Check(coarse.Triangles.Length > 0 && coarse.Triangles.Length < scene.Triangles.Length / 4,
            "缩小时降低三角形密度，仍绘制可见地块。");
        var overview = geometry.ReadRadarTerrain(1, viewport with { Step = 0 }, default);
        Check(overview.Coverage.Length == 2 && overview.Extent.MinX < -1000 && overview.Triangles.Length == 0,
            "全图范围来自整张地图地块索引，包含视野外的地形。");
        var outside = new RadarTerrainView(new(-800, 100, -20, 200), 1);
        Check(geometry.ReadRadarTerrain(1, outside, default).Triangles.Length == 0, "没有客户端地形的地方保持空白。");

        static byte[] TerrainTile(int x, int y, float height, bool hole = false)
        {
            const float width = 1600f / 3;
            var heights = Chunk("MCVT", new byte[145 * 4]);
            using var bytes = new MemoryStream();
            for (var row = 0; row < 16; row++)
            for (var column = 0; column < 16; column++)
            {
                var header = new byte[128];
                Put(header, 4, (uint)column);
                Put(header, 8, (uint)row);
                Put(header, 0x68, BitConverter.SingleToUInt32Bits(WowMapGeometry.WorldOrigin - (x + row / 16f) * width));
                Put(header, 0x6c, BitConverter.SingleToUInt32Bits(WowMapGeometry.WorldOrigin - (y + column / 16f) * width));
                Put(header, 0x70, BitConverter.SingleToUInt32Bits(height));
                if (hole && row == 0 && column == 0) header[0x3c] = 1;
                bytes.Write(Chunk("MCNK", [.. header, .. heights]));
            }
            return bytes.ToArray();
        }
    }

    public static void RadarPreviewsDistantClientRoute()
    {
        WithHuntPlatforms([(0, 340, 0, 45, 7)], (directory, cache) =>
        {
            var start = new RoutePosition(34, new(-10, -20, 7), DateTimeOffset.UnixEpoch);
            var target = new HuntRoutePoint(-310, -20, 7);
            var route = ClientGroundNavigation.Plan(directory, start, target, default, cache: cache);
            Check(route is { Length: > 290, Waypoints.Count: > 0 }, "测试地面必须支持约 300 码的路线。");

            var preview = ClientGroundNavigation.Inspect(directory, start, target.Z, target, [], default, cache);
            Check(preview.Reached && preview.Route.SequenceEqual(route.Waypoints),
                "雷达应能预览约 300 码的可走路线，显示与执行规划一致的航点。");
            Check(preview.Polygons.Length > 0, "远距离预览保留角色附近的可走区域。");
        });
    }

    public static void FreeHuntLocalNavigation()
    {
        WithHuntPlatforms([
            (0, 40, 0, 40, 7), (60, 100, 0, 40, 7), (40, 60, 30, 40, 7),
            (120, 160, 0, 40, 7), (9, 20, 15, 26, 14)
        ], (directory, cache) =>
        {
            var start = new RoutePosition(34, new(-10, -20, 7), DateTimeOffset.UnixEpoch);
            HuntRoutePoint[] goals = [new(-25, -20, 7), new(-135, -20, 7), new(-25, -24, 14), new(100_000, 0, 0)];
            using (var archive = BundledNavigationArchive.Open(directory))
            {
                var routes = ClientGroundNavigation.PlanLocal(archive, start, goals, false, [], cache, default);
                Check(routes.Count == 4 && routes[0] is { Waypoints.Count: > 0, Length: > 10 } &&
                    routes[1] is null && routes[2] is null && routes[3] is null, "目标路线只接受可达且同高程的坐标，按输入索引返回。");
                var exploration = ClientGroundNavigation.PlanLocal(archive, start, goals, true, [], cache, default);
                Check(exploration[1] is null && exploration[2] is { } projected && Math.Abs(projected.Waypoints[^1].Z - 7) < 1m,
                    "探索投影到可达地面，不跨断开的导航网格。");
                var aroundGap = new HuntRoutePoint(-75, -20, 7);
                var upperFloor = new HuntRoutePoint(-14, -20, 14);
                var detour = ClientGroundNavigation.PlanLocal(archive, start, [aroundGap], false, [], cache, default)[0];
                Check(detour is { Waypoints.Count: > 1 }, "两块地面经侧面连接，可以绕过缺口。");
                Check(ClientGroundNavigation.FindDirect(archive, start,
                    [upperFloor, aroundGap, goals[1], goals[0]], cache, default) == 3,
                    "直达检测跳过重叠楼层、需要绕行的缺口和断开地面，保留输入顺序。");
                Check(ClientGroundNavigation.FindDirect(archive, start with { Point = new(-13, -21, 14) },
                    [upperFloor], cache, default) == 0 &&
                    ClientGroundNavigation.FindDirect(archive, start with { Point = new(-10, -35, 7) },
                        [new(-75, -35, 7)], cache, default) == 0,
                    "同楼层走直线有效，直线可穿过多个相连的导航多边形。");

                var outside = new HuntRoutePoint(-42, -20, 7);
                var nearest = ClientGroundNavigation.Plan(archive, start, outside, default, cache: cache, goalReach: 7);
                Check(nearest.ProjectedGoal is { } foot && foot.X < -36 && foot.X > -42 && Math.Abs(foot.Y - outside.Y) < 1 &&
                    Math.Abs(foot.Z - outside.Z) < 1m, "终点在网格外时沿最近垂线投影到同楼层的导航边。");

                var offMesh = start with { Point = new(-.6m, -20, 7) };
                var emptyRadar = new NavigationRadarMap(34, 71139, [], []);
                var recovery = ClientGroundNavigation.PlanRecovery(archive, offMesh, outside, [], emptyRadar, _ => true, cache, default);
                Check(recovery is { Waypoints.Count: 1 } && recovery.Waypoints[0].X < -1.8m &&
                    ClientGroundNavigation.FindDirect(archive, offMesh with { Point = recovery.Waypoints[0] }, [goals[0]], cache, default) == 0,
                    "离开导航网格边缘时只走有真实地面支撑的短段，并能从落脚点重新规划。");
                Check(ClientGroundNavigation.PlanRecovery(archive, offMesh with { Point = new(1, -20, 7) }, outside, [],
                    emptyRadar, _ => true, cache, default) is null, "脚下是地洞或无支撑时不发盲走指令。");
            }

            var wall = new RadarWall(new(-20, -23, 7), new(-20, -17, 7));
            var radar = new CloudNavigationRadarStore(71139, [new(34, 71139, [wall], [])]);
            var selectedDirectory = directory;
            var sameSide = new HuntRoutePoint(-14, -15, 7);
            var package = Path.Combine(directory, BundledNavigationArchive.FileName);
            using (var navigation = new DmaHuntNavigation(() => selectedDirectory, radar, new() { Enabled = true }, cache, NoOpAppLogger.Instance))
            {
                Check(navigation.FindDirect(start, [goals[0], sameSide], default) == 1 &&
                    navigation.PlanStart(start, sameSide, default) is not null &&
                    navigation.PlanLocal(start, [sameSide], false, default)[0] is not null,
                    "直达检测、起点和接近寻路共享地图档案，直达检测同时保留手绘墙和原始索引。");
                var wallBlocked = navigation.PlanStart(start, goals[0], default);
                Check(wallBlocked is { ProjectedGoal: { } safeGoal } && safeGoal != goals[0] &&
                    HandDrawnRadar.IsDirect(start.Point, safeGoal, radar.Load(34), new() { Enabled = true }),
                    "导航网格路径被手绘墙截断时，自动选墙外可走的替代终点。");
                selectedDirectory = "";
                Check(navigation.FindDirect(start, [sameSide], default) < 0, "清空目录后停止使用先前的地图档案。");
                using (File.Open(package, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                selectedDirectory = directory;
                Check(navigation.FindDirect(start, [sameSide], default) == 0, "目录恢复后重新打开地图档案。");
            }
            using (File.Open(package, FileMode.Open, FileAccess.Read, FileShare.None)) { }

            HuntRoutePoint[] corners = [new(-27, -22, 7), new(-23, -22, 7), new(-23, -18, 7), new(-27, -18, 7)];
            var polygon = corners.Select((point, index) => new RadarWall(point, corners[(index + 1) % corners.Length])).ToArray();
            var enclosed = new CloudNavigationRadarStore(71139, [new(34, 71139, polygon, [])]);
            using var enclosureNavigation = new DmaHuntNavigation(() => directory, enclosed, new() { Enabled = true },
                cache, NoOpAppLogger.Instance);
            var enclosureRoute = enclosureNavigation.PlanNear(start, goals[0], reach: 5, default);
            Check(enclosureRoute is { ProjectedGoal: { } outsideGoal } && outsideGoal.X > -23 &&
                Math.Abs(outsideGoal.Y - goals[0].Y) < .5m && PathRecordingBuffer.Distance(outsideGoal, goals[0]) <= 4.15,
                $"目标位于封闭的手绘多边形内时，沿靠近角色这一边的垂线投影，并保留尸体交互距离。落脚点 {enclosureRoute?.ProjectedGoal}");
        });
    }

    public static void LogsFailedStairPlanning()
    {
        WithHuntPlatforms([(0, 40, 0, 40, 7), (60, 100, 0, 40, 14)], (directory, cache) =>
        {
            var logger = new InMemoryAppLogger();
            var start = new RoutePosition(34, new(-10, -20, 7), DateTimeOffset.UnixEpoch);
            var goal = new HuntRoutePoint(-75, -20, 14);
            using var navigation = new DmaHuntNavigation(() => directory, null, new(), cache, logger);

            Check(navigation.PlanTravelLeg(start, goal, 2.75, default) is null, "Disconnected floors have no route.");
            var failure = logger.Entries.Single(entry => entry.EventName == "hunt.free.navigation_failed");
            Check(failure.Fields.TryGetValue("operation", out var operation) && operation is "travel" &&
                failure.Fields["targetZ"] is 14m && failure.Fields["failureKind"] is "path_unavailable" &&
                failure.Fields["searchOutcome"] is "PartialCorridor" &&
                failure.Fields["detailedSearchOutcome"] is "PartialCorridor" &&
                failure.Fields["detailedBudgetMs"] is 15000,
                "A failed travel leg records both search modes and the target floor.");

            Check(navigation.PlanTravelLeg(start, goal, 2.75, default) is null &&
                logger.Entries.Count(entry => entry.EventName == "hunt.free.navigation_failed") == 1,
                "Retries share the existing log throttle.");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { navigation.PlanTravelLeg(start, goal, 2.75, cancelled.Token); }
            catch (OperationCanceledException)
            {
                Check(logger.Entries.Count(entry => entry.EventName == "hunt.free.navigation_failed") == 1,
                    "Caller cancellation sends no planner failure warning.");
                return;
            }
            throw new InvalidOperationException("Caller cancellation was swallowed.");
        });
    }

    internal static void WithHuntPlatforms((float Left, float Right, float Bottom, float Top, float Height)[] platforms,
        Action<string, NavigationMeshCache> test)
    {
        var building = new byte[64];
        Put(building, 0, 104);
        building[56] = 8;
        var vertices = platforms.SelectMany(p => new[] { p.Left, p.Bottom, p.Height, p.Right, p.Bottom, p.Height,
            p.Left, p.Top, p.Height, p.Right, p.Top, p.Height }).ToArray();
        var points = new byte[vertices.Length * 4];
        for (var index = 0; index < vertices.Length; index++)
            Put(points, index * 4, BitConverter.SingleToUInt32Bits(vertices[index]));
        var indices = Enumerable.Range(0, platforms.Length).SelectMany(index =>
            new[] { 0, 1, 2, 2, 1, 3 }.SelectMany(vertex => new byte[] { (byte)(index * 4 + vertex), 0 })).ToArray();
        var materials = Enumerable.Range(0, platforms.Length * 2).SelectMany(_ => new byte[] { 8, 0 }).ToArray();
        var files = new Dictionary<uint, byte[]>
        {
            [791060] = Chunk("MODF", building),
            [104] = [.. Chunk("MOHD", [0, 0, 0, 0, 1, 0, 0, 0]), .. Chunk("GFID", [105, 0, 0, 0])],
            [105] = Chunk("MOGP", [.. new byte[68], .. Chunk("MOVT", points),
                .. Chunk("MOVI", indices), .. Chunk("MOPY", materials)])
        };
        var folder = Directory.CreateTempSubdirectory("wow-free-hunt-nav-");
        try
        {
            using var source = new FixtureArchive(files);
            NavigationDataExporter.Export(source, folder.FullName, null, default, [WowNavigationMaps.Get(34)]);
            test(folder.FullName, new NavigationMeshCache(Path.Combine(folder.FullName, "mesh-cache")));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void Put(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);

    private static byte[] Chunk(string name, byte[] content)
    {
        var bytes = new byte[8 + content.Length];
        Encoding.ASCII.GetBytes(name).CopyTo(bytes, 0);
        bytes.AsSpan(0, 4).Reverse();
        Put(bytes, 4, (uint)content.Length);
        content.CopyTo(bytes, 8);
        return bytes;
    }

    public static void CompareRealRoute(string clientDirectory, string bundleDirectory)
    {
        Check(BundledNavigationArchive.Exists(bundleDirectory) &&
            !File.Exists(Path.Combine(bundleDirectory, ".build.info")), "Choose the standalone bundle directory.");
        using var original = BundledNavigationArchive.Open(clientDirectory);
        using var packed = BundledNavigationArchive.Open(bundleDirectory);
        var coverage = ((BundledNavigationArchive)packed).Coverage;
        foreach (var item in coverage.Where(map => map.Included))
        {
            var map = new WowMapGeometry(packed, item.Id);
            if (item.GlobalModels > 0)
            {
                var model = map.Read(-12000, -12000, 12000, 12000, default);
                Check(model.Triangles.Count > 0, $"Map {item.Id} has no readable global collision.");
                continue;
            }
            if (item.TerrainTiles == 0) continue;
            var index = WowMapGeometry.ReadIndex(WowMapBinary.ReadChunks(packed.Read(WowNavigationMaps.Get(item.Id).WdtId)));
            var tile = Enumerable.Range(0, 64 * 64).First(i => WowMapGeometry.ReadTileIds(index.Span, i).Terrain != 0);
            const float tileSize = 1600f / 3;
            var x = WowMapGeometry.WorldOrigin - (tile / 64 + .5f) * tileSize;
            var y = WowMapGeometry.WorldOrigin - (tile % 64 + .5f) * tileSize;
            Check(map.Read(x - 18, y - 18, x + 18, y + 18, default).VertexCount > 0,
                $"Map {item.Id} has no readable terrain sample.");
        }
        Console.WriteLine($"Verified geometry samples for {coverage.Count(map => map.Included)}/{coverage.Count} maps.");
        foreach (var (map, x, y) in new[] { (0u, -9464f, 64f), (1u, -335f, -2304f) })
        {
            var expected = new WowMapGeometry(original, map).Read(x - 18, y - 18, x + 18, y + 18, default, includePortals: true);
            var actual = new WowMapGeometry(packed, map).Read(x - 18, y - 18, x + 18, y + 18, default, includePortals: true);
            Check(actual.Triangles.Count > 0 && expected.Vertices.SequenceEqual(actual.Vertices) &&
                expected.Triangles.SequenceEqual(actual.Triangles) && expected.Portals.SequenceEqual(actual.Portals),
                $"Bundled geometry differs for map {map}.");
            Console.WriteLine($"Map {map}: {actual.VertexCount} vertices, {actual.Triangles.Count / 3} triangles match.");
        }

        var start = new RoutePosition(1, new(-334.927m, -2304.128m, 96.412m), DateTimeOffset.UtcNow);
        var goal = new HuntRoutePoint(-329.927m, -2304.128m, 96.412m);
        var direct = ClientGroundNavigation.Plan(clientDirectory, start, goal, default);
        var portable = ClientGroundNavigation.Plan(bundleDirectory, start, goal, default);
        Check(portable.Waypoints.Count > 0 && direct.Waypoints.SequenceEqual(portable.Waypoints) &&
            direct.Length == portable.Length, "Standalone A* produced a different route.");
        Console.WriteLine($"A*: {portable.Waypoints.Count} matching waypoints, {portable.Length:F2} yd.");
        CompareCachedRoute(bundleDirectory, start, goal, portable);

        if (!coverage.Any(map => map.Id == 34 && map.Included)) return;
        var expectedWmo = new WowMapGeometry(original, 34).Read(-512, -512, 512, 512, default, includePortals: true);
        var bundledWmo = new WowMapGeometry(packed, 34).Read(-512, -512, 512, 512, default, includePortals: true);
        Check(bundledWmo.Triangles.Count > 0 && expectedWmo.Vertices.SequenceEqual(bundledWmo.Vertices) &&
            expectedWmo.Triangles.SequenceEqual(bundledWmo.Triangles), "Stockade indoor collision differs.");
        Console.WriteLine($"Stockade: {bundledWmo.Triangles.Count / 3} indoor collision triangles match.");
        if (coverage.Any(map => map.Id == 2868 && map.Included))
        {
            var parent = new WowMapGeometry(packed, 0).Read(-9482, 46, -9446, 82, default);
            var phase = new WowMapGeometry(packed, 2868).Read(-9482, 46, -9446, 82, default);
            Check(parent.Vertices.SequenceEqual(phase.Vertices) && parent.Triangles.SequenceEqual(phase.Triangles),
                "The phase did not inherit its base terrain.");
            Console.WriteLine("Map 2868: base map terrain inheritance verified.");
        }
    }

    private static void CompareCachedRoute(string directory, RoutePosition start, HuntRoutePoint goal, CoordinateRoute baseline)
    {
        var folder = Directory.CreateTempSubdirectory("wow-navigation-verify-");
        try
        {
            var cache = new NavigationMeshCache(folder.FullName);
            var cold = Measure("first build", cache, "builtNavTiles");
            var diskCache = new NavigationMeshCache(folder.FullName);
            var disk = Measure("after restart", diskCache, "cachedNavTilesDisk");
            var memory = Measure("in memory", diskCache, "cachedNavTilesMemory");
            var startup = new NavigationMeshCache(folder.FullName);
            ClientGroundNavigation.WarmAround(directory, start, startup, default);
            _ = Measure("after startup prewarm", startup, "cachedNavTilesMemory");
            Console.WriteLine($"A* timings (no live position read): {cold:F1} ms build, {disk:F1} ms disk, {memory:F1} ms memory.");

            var door = new RadarDoor(start.Point, goal, true);
            Check(ClientGroundNavigation.ValidateDoor(directory, start.MapId, door, default) ==
                ClientGroundNavigation.ValidateDoor(directory, start.MapId, door, default, diskCache),
                "Door validation changed with cached geometry.");
            var wrongFloor = goal with { Z = goal.Z + 500 };
            Check(ClientGroundNavigation.ValidateDoor(directory, start.MapId,
                new(wrongFloor, wrongFloor with { X = wrongFloor.X + 4 }, true), default, diskCache) is null,
                "A door without ground on its floor was accepted.");
            var expected = ClientGroundNavigation.Inspect(directory, start, start.Point.Z, goal, [], default);
            var radar = ClientGroundNavigation.Inspect(directory, start, start.Point.Z, goal, [], default, diskCache);
            Check(expected.Reached == radar.Reached && expected.Route.SequenceEqual(radar.Route) &&
                expected.Collision.SequenceEqual(radar.Collision) && expected.Candidates.SequenceEqual(radar.Candidates) &&
                expected.Polygons.SelectMany(p => p.Boundary).SequenceEqual(radar.Polygons.SelectMany(p => p.Boundary)),
                "The cached radar route or floor geometry changed.");

            double Measure(string stage, NavigationMeshCache tiles, string counter)
            {
                IReadOnlyDictionary<string, object?> details = new Dictionary<string, object?>();
                var elapsed = Stopwatch.StartNew();
                var result = ClientGroundNavigation.Plan(directory, start, goal, default, value => details = value, cache: tiles);
                var milliseconds = elapsed.Elapsed.TotalMilliseconds;
                Check(result.Waypoints.SequenceEqual(baseline.Waypoints) && result.Length == baseline.Length &&
                    result.ThroughDoor == baseline.ThroughDoor, $"The route changed during {stage}.");
                Check(details[counter] is int count && count > 0 &&
                    (counter == "builtNavTiles" || details["builtNavTiles"] is 0), $"Incorrect tile source during {stage}.");
                return milliseconds;
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Throws(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Expected a resource or destination error.");
    }

    private sealed class FixtureArchive(Dictionary<uint, byte[]> files) : IWowNavigationArchive
    {
        public byte[] Read(uint fileId) => files.TryGetValue(fileId, out var file) ? file :
            throw new FileNotFoundException($"Missing fixture resource {fileId}.");
        public void Dispose() { }
    }
}
