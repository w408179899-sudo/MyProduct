using System.Diagnostics;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class RadarAtlasTests
{
    internal static void NpcArrival()
    {
        var npc = new RadarMark(7936, "莱恩·山心", new(-4588.630m, -1225.200m, 503.465m), RadarLayer.Quest);
        HuntRoutePoint landing = new(-4589.050m, -1224.358m, 503.5186m);
        Check(!RouteArrival.Coordinate(false).Contains(landing, npc.Point), "普通坐标仍需精确到达");
        foreach (var kind in new[] { RadarLayer.Quest, RadarLayer.Trainer, RadarLayer.Bank, RadarLayer.Inn,
                     RadarLayer.Npc, RadarLayer.Vendor, RadarLayer.Repair })
        {
            var arrival = (npc with { Kind = kind }).ServiceArrival;
            Check(arrival?.Contains(landing, npc.Point) == true, $"{kind} 应接受同层可达落点");
            Check(arrival?.Contains(new(npc.Point.X, npc.Point.Y, npc.Point.Z + 2.51m), npc.Point) == false,
                $"{kind} 不可跨层到达");
        }
        Check((npc with { Kind = RadarLayer.Quest | RadarLayer.Flight }).ServiceArrival == RouteArrival.FlightMaster &&
              (npc with { Kind = RadarLayer.Quest | RadarLayer.Auction }).ServiceArrival == RouteArrival.Auctioneer,
            "保留飞行和拍卖专用距离");
        Check((npc with { Entry = 0 }).ServiceArrival is null &&
              (npc with { Kind = RadarLayer.Creature }).ServiceArrival is null, "地名和生物不使用服务距离");
    }

    internal static void Boundaries()
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.DeclaredOnly;
        foreach (var owner in new[] { typeof(RadarNpcCollector), typeof(RadarNpcDatabase), typeof(RadarAtlas) })
        {
            var inputs = owner.GetMethods(flags).SelectMany(m => m.GetParameters()).Select(p => p.ParameterType)
                .Concat(owner.GetFields(flags).Select(f => f.FieldType));
            foreach (var input in inputs) Check(Allowed(input), $"{owner.Name} 直接依赖采集对象 {input.Name}");
        }

        static bool Allowed(Type type) => type.Namespace != typeof(WowSkillReader).Namespace &&
            (!type.IsGenericType || type.GetGenericArguments().All(Allowed));
    }

    internal static void ZoomedNpc()
    {
        var atlas = RadarAtlas.Reference(0);
        var inn = atlas.Marks.Single(m => m.Entry == 5111 && m.Point.X == -4840.670m);
        using var canvas = new NavigationRadarCanvas { Size = new(1094, 476), Floor = 493.47m, Atlas = atlas };
        canvas.Center(inn.Point, null);
        using var image = new Bitmap(canvas.Width, canvas.Height);
        var center = new Point(canvas.Width / 2, canvas.Height / 2);
        var wheel = typeof(NavigationRadarCanvas).GetMethod("OnMouseWheel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        // 7 px/yd -> 2.81 (20 yd scale) -> 4.86 (10 yd scale) -> maximum zoom -> back out.
        foreach (var ticks in new[] { -5, 3, 20, -18 })
        {
            wheel.Invoke(canvas, [new MouseEventArgs(MouseButtons.None, 0, center.X, center.Y, ticks * 120)]);
            canvas.DrawToBitmap(image, canvas.ClientRectangle);
            Check(canvas.MarkAt(inn.Point) == inn &&
                image.GetPixel(center.X, center.Y).ToArgb() == Color.LightGreen.ToArgb(),
                $"丹莫罗楼层 493.47 放大后旅店老板仍应可见、可点选，滚轮 {ticks}。");
        }
        canvas.ServiceFocus = true;
        canvas.DrawToBitmap(image, canvas.ClientRectangle);
        Check(canvas.MarkAt(inn.Point) is null, "只看拍卖和飞行时应隐藏旅店老板。");
    }

    internal static void NearbyMarkers()
    {
        CampNpc[] sites =
        [
            new(Guid.NewGuid(), 1001, "商人甲", 0, new(1, 8, 0), CampNpcServices.Vendor),
            new(Guid.NewGuid(), 1002, "商人乙", 0, new(1, 7.3m, 0), CampNpcServices.Vendor),
            new(Guid.NewGuid(), 1003, "商人丙", 0, new(3, 4, 0), CampNpcServices.Vendor)
        ];
        using var canvas = new NavigationRadarCanvas
        {
            Size = new(600, 300), Atlas = RadarAtlas.Reference(0).Merge(0, sites, DateTimeOffset.UnixEpoch),
            Layers = RadarLayer.Vendor
        };
        canvas.Center(default, null);
        using var image = new Bitmap(canvas.Width, canvas.Height);
        canvas.DrawToBitmap(image, canvas.ClientRectangle);
        foreach (var site in sites)
            Check(canvas.MarkAt(site.Position)?.Entry == site.EntryId, $"相邻图标或名称不能抢占 {site.Name} 的圆点。");
    }

    internal static void NpcFloorModes()
    {
        var sites = new[] { -40.01m, -40m, 40m, 40.01m }.Select((z, i) =>
            new CampNpc(Guid.NewGuid(), (uint)(1000 + i), $"商人{i}", 0, new(0, 45 - i * 30, z), CampNpcServices.Vendor)).ToArray();
        using var canvas = new NavigationRadarCanvas
        {
            Size = new(1000, 420), Atlas = RadarAtlas.Reference(0).Merge(0, sites, DateTimeOffset.UnixEpoch),
            Layers = RadarLayer.Vendor
        };
        canvas.Center(default, null);
        using var image = new Bitmap(canvas.Width, canvas.Height);
        Render(true, true, true, true);
        canvas.ManualUnitFloor = true;
        Render(false, true, true, false);
        canvas.ManualUnitFloor = false;
        Render(true, true, true, true);
        canvas.Overlay = true;
        Render(true, true, true, true);
        canvas.Layers = RadarLayer.None;
        Render(false, false, false, false);

        void Render(params bool[] expected)
        {
            canvas.DrawToBitmap(image, canvas.ClientRectangle);
            Check(sites.Select(s => canvas.MarkAt(s.Position)?.Entry == s.EntryId).SequenceEqual(expected),
                $"NPC 点选与图层、手动楼层上下 40 码边界应一致，手动={canvas.ManualUnitFloor}，叠加={canvas.Overlay}。");
        }
    }

    internal static void Services()
    {
        var atlas = RadarAtlas.Reference(1);
        var points = ServiceSites();
        var merged = atlas.Merge(1, points, DateTimeOffset.UtcNow);
        using var canvas = new NavigationRadarCanvas { Size = new(1100, 680), Floor = 23.911m, Atlas = merged,
            Player = new(1657.221m, -4365.383m, 23.911m), ServiceFocus = true };
        canvas.FocusServices();
        using var image = new Bitmap(canvas.Width, canvas.Height);
        canvas.DrawToBitmap(image, canvas.ClientRectangle);
        foreach (var npc in points)
        {
            var mark = canvas.MarkAt(npc.Position);
            Check(mark?.Name == npc.Name && mark.Observed.HasValue, $"实测位置可点选 {npc.Name}");
            Check(merged.Marks.Count(m => m.Entry == npc.EntryId && PathRecordingBuffer.Distance(m.Point, npc.Position) <= 6) == 1,
                $"参考点去重 {npc.Name}");
        }
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        var db = new RadarNpcDatabase(file);
        try
        {
            db.Save(points, DateTimeOffset.UtcNow);
            db.Save(points.Take(1).ToArray(), DateTimeOffset.UtcNow);
            Check(db.Load(1).Length == 4, "局部刷新不能删除其他拍卖师");
            File.WriteAllText(db.FileName, "invalid");
            var log = new InMemoryAppLogger();
            try { RadarNpcCollector.Save(file, points, log, "manual"); throw new InvalidOperationException("损坏库被覆盖"); }
            catch (IOException) { Check(log.Entries.Any(x => x.EventName == "radar.npc.database_failed"), "记录资料库异常"); }
        }
        finally { File.Delete(db.FileName); }
    }

    private static CampNpc[] ServiceSites() => [
        new(Guid.NewGuid(), 3310, "多拉斯", 1, new(1676.252m, -4313.452m, 61.56843m), CampNpcServices.Flight),
        new(Guid.NewGuid(), 8724, "拍卖师瓦巴恩", 1, new(1667.619m, -4463.757m, 20.06587m), CampNpcServices.Auction),
        new(Guid.NewGuid(), 8673, "拍卖师萨苏恩", 1, new(1687.257m, -4464.714m, 20.06593m), CampNpcServices.Auction),
        new(Guid.NewGuid(), 9856, "拍卖师格里夫", 1, new(1695.919m, -4455.554m, 20.0643m), CampNpcServices.Auction)];

    internal static void Controls()
    {
        using var form = new NavigationRadarForm(new JsonNavigationRadarStore(".", 71139),
            _ => throw new InvalidOperationException(), null, null, "", new(), RadarPreviewKind.ClientMesh);
        foreach (var name in new[] { "radarLayers", "radarFloorMode", "radarSearch", "radarSearchResults" })
            Check(form.Controls.Find(name, true).Length == 1, name);
    }

    internal static void Floors()
    {
        var scene = new RadarScene(1, [
            new(1, 1, [new(0, 0, 1), new(10, 0, 3), new(0, 10, 1)]),
            new(2, 1, [new(0, 0, 12), new(10, 0, 12), new(0, 10, 12)]),
            new(3, 1, [new(0, 0, 12), new(10, 0, 12), new(0, 10, 12)])], [], [], [], false);
        Check(RadarFloors.At(scene, new(5, 3, 0)).SequenceEqual([2m, 12m]), "斜坡插值和相邻多边形去重");
        Check(RadarFloors.At(scene, new(9, 9, 0)).Length == 0, "三角形外的未知地面");
        Check(!RadarFloors.OnFloor(scene.Polygons[1], 2), "楼层隔离");
    }

    internal static void Catalog()
    {
        var data = RadarAtlas.Reference(1);
        Check(data.Marks.Any(m => m.Name == "葬影村") && data.Marks.Any(m => m.Name == "奥格瑞玛"), "中文地名");
        Check(data.Marks.Any(m => m.Entry == 8673 && m.Kind.HasFlag(RadarLayer.Auction)), "拍卖服务");
        Check(data.Marks.Any(m => m.Entry == 3310 && m.Kind.HasFlag(RadarLayer.Flight)), "飞行服务");
        Check(data.Visible(new(-1772, 3260, -1769, 3264), true).Any(m => m.Name == "萨隆"), "负坐标区块");
        Check(data.Visible(new(-1772, 3260, -1769, 3264), false).All(m => m.Place), "远景只显示地名");
        Check(ReferenceEquals(data, RadarAtlas.Reference(1)), "共享底图");
        var maps = RadarAtlas.MapNames().ToArray();
        Check(maps.Length == 69 && maps.Select(m => m.Id).Distinct().Count() == maps.Length, "地图索引完整");
        Check(maps.All(map => map.Name.Any(c => c >= '一' && c <= '龥') &&
            RadarAtlas.Reference(map.Id).Marks.Where(m => m.Place || (m.Kind & (RadarLayer.Auction | RadarLayer.Flight)) != 0)
            .All(m => m.Name.Any(c => c >= '一' && c <= '龥'))), "地图、区域、拍卖与飞行服务中文可见");
        Check(maps.Sum(map => RadarAtlas.Reference(map.Id).Marks.Count(m => !m.Place)) == 63508, "参考点覆盖");
    }

    private static readonly CampNpc Site = new(Guid.NewGuid(), 6726, "萨隆", 1, new(-1770, 3262, 5), CampNpcServices.Flight);

    internal static void Sharing()
    {
        var root = Directory.CreateTempSubdirectory("radar-sharing-");
        try
        {
            var file = Path.Combine(root.FullName, "camp-npcs.json");
            var log = new InMemoryAppLogger();
            var reads = 0;
            var scans = 0;
            using var form = new NavigationRadarForm(new CloudNavigationRadarStore(71139, []), _ =>
            {
                reads++;
                return Task.FromResult(new RoutePosition(1, Site.Position, DateTimeOffset.UtcNow));
            }, null, null, "", new(), RadarPreviewKind.ClientMesh, npcFile: file, logger: log, scanCampNpcs: _ =>
            {
                scans++;
                return Task.FromResult(RadarNpcCollector.Save(file, ServiceSites(), log, "manual"));
            });
            form.Show();
            var canvas = (NavigationRadarCanvas)form.Controls.Find("navigationRadarCanvas", true).Single();
            Wait(() => canvas.Atlas is not null);
            var writer = new RadarNpcCollector(file, log);
            writer.Offer(Site);
            writer.Offer(Site);
            writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Wait(() => canvas.Atlas!.Marks.Any(m => m.Observed.HasValue));
            Check(canvas.Atlas!.Marks.Count(m => m.Entry == 6726 && m.Point == Site.Position) == 1 && reads == 1,
                "共享更新只使用资料库");
            var db = new RadarNpcDatabase(file);
            RadarNpcCollector.Save(file, [Site], log, "manual");
            Check(db.Observed(RadarNpcDatabase.Block(1, Site.Position)), "首次手动扫描登记观测区块");
            var stamp = File.GetLastWriteTimeUtc(db.FileName);
            var saved = RadarNpcCollector.Save(file, [Site], log, "manual");
            Check(saved.Updated == 0 && File.GetLastWriteTimeUtc(db.FileName) == stamp, "重复结果不写盘");
            Parallel.For(0, 6, i => db.Save([Site with
                { ObjectId = Guid.NewGuid(), Position = new(i * 10, 7, 1) }], DateTimeOffset.UtcNow));
            Check(db.Load(1).Length == 7, "并发保存不同站位");
            ((TextBox)form.Controls.Find("radarSearch", true).Single()).Text = "3310";
            ((Button)form.Controls.Find("radarFind", true).Single()).PerformClick();
            Check(canvas.Goal is { Z: > 60 }, "搜索飞行塔楼层");
            var refresh = (Button)form.Controls.Find("radarRefreshNpcs", true).Single();
            refresh.PerformClick();
            Wait(() => canvas.Atlas!.Marks.Any(m => m.Entry == 8673 && m.Observed.HasValue));
            Check(scans == 1, "手动补扫一次");
            var browse = form.BrowseAsync(0, "东部王国");
            Wait(() => browse.IsCompleted && canvas.Atlas?.MapName == "东部王国");
            Check(canvas.Player is null && canvas.Goal is null && reads == 1, "浏览地图不读角色");
            Check(!refresh.Enabled, "浏览其他地图时禁止扫描");
            form.Close();
        }
        finally { root.Delete(true); }
    }

    internal static void BuiltInNpcs()
    {
        var root = Directory.CreateTempSubdirectory("radar-seed-");
        try
        {
            var db = new RadarNpcDatabase(Path.Combine(root.FullName, "camp-npcs.json"));
            db.ImportBuiltIn();
            var sites = db.Load(0);
            Check(sites.Length >= 718 && db.Load(1).Length >= 76 &&
                sites.Any(s => s.EntryId == 1572 && s.Services.HasFlag(CampNpcServices.Flight)), "内置站位完整");
            var first = sites.First();
            Check(first.ObservedAt.HasValue && !db.Observed(RadarNpcDatabase.Block(0, first.Position)),
                "保留原时间，不标记本机已扫描");
            var local = new RadarNpcDatabase(Path.Combine(root.FullName, "local.json"));
            var saved = first with { Name = "本地名称" };
            local.Save([saved], DateTimeOffset.UnixEpoch);
            local.ImportBuiltIn();
            local.ImportBuiltIn();
            var merged = local.Load(0);
            Check(merged.Length == sites.Length && merged.Single(s => s.ObjectId == saved.ObjectId).Name == saved.Name,
                "重复启动只补缺失站位");
            Check(local.Save([first], DateTimeOffset.UtcNow.AddDays(1)).Updated == 1, "仍能刷新站位");

            var file = Path.Combine(root.FullName, "camp-npcs.json");
            var otherAccount = new RadarNpcDatabase(file);
            foreach (var service in new[] { CampNpcServices.Vendor, CampNpcServices.Repair, CampNpcServices.Auction })
            {
                var seed = sites.First(n => n.Services.HasFlag(service));
                var old = RadarNpcDatabase.MaintenanceSites(file, null, 0, []);
                Check(old.Find(service, seed.Position)?.EntryId == seed.EntryId, "首次可选内置站位");
                var added = seed with { ObjectId = Guid.NewGuid(), EntryId = 900000u + (uint)service,
                    Services = service, Position = seed.Position with { X = seed.Position.X + 50 } };
                otherAccount.Save([added], DateTimeOffset.UtcNow);
                var next = RadarNpcDatabase.MaintenanceSites(file, null, 0, []);
                Check(next.Find(service, seed.Position)?.EntryId == added.EntryId, "下次整备优先使用其他账号新增站位");
                var moved = added with { Position = added.Position with { Y = added.Position.Y + 15 } };
                otherAccount.Save([moved], DateTimeOffset.UtcNow.AddMinutes(1));
                Check(RadarNpcDatabase.MaintenanceSites(file, null, 0, []).Find(service, seed.Position)?.Position == moved.Position,
                    "下次整备使用刷新后的坐标");
            }
        }
        finally { root.Delete(true); }
    }

    internal static void Migration()
    {
        var root = Directory.CreateTempSubdirectory("radar-import-");
        try
        {
            var file = Path.Combine(root.FullName, "camp-npcs.json");
            new JsonCampNpcStore(file).Save([Site]);
            var log = new InMemoryAppLogger();
            var db = new RadarNpcDatabase(file, log);
            Check(db.Load(1).Single().ObjectId == Site.ObjectId && db.Load(0).Length == 0, "旧配置自动导入");
            Check(db.Observed(RadarNpcDatabase.Block(1, Site.Position)), "手动采集共享区块");
            Check(!db.Observed(RadarNpcDatabase.Block(1, Site.Position with { Z = 25 })), "楼层隔离");
            File.WriteAllText(file, "{");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
            Check(db.Load(1).Length == 1 && log.Entries.Any(e => e.EventName == "radar.npc.import_failed"), "旧文件异常隔离");
            var next = Site with { ObjectId = Guid.NewGuid() };
            Check(db.Save([next], DateTimeOffset.UtcNow).Updated == 1, "固定站位刷新");
            Check(db.Load(1).Single().ObjectId == next.ObjectId, "重启后保留新站位");
        }
        finally { root.Delete(true); }
    }

    internal static void Scanning()
    {
        var root = Directory.CreateTempSubdirectory("radar-scans-");
        try
        {
            var file = Path.Combine(root.FullName, "camp-npcs.json");
            var frame = new HuntWorld(new(1, 2, 3, Guid.NewGuid(), 1), new(1, Site.Position, DateTimeOffset.UtcNow),
                HuntLife.Alive, new(Guid.Empty, 0, false, false), null);
            var calls = 0;
            long clock = 1000;
            var log = new InMemoryAppLogger();
            void WaitAtSite(HuntWorld world)
            {
                var worker = new RadarNpcCollector(file, log, () => clock);
                for (var i = 0; i < 6; i++)
                {
                    clock += 800;
                    worker.IdleAsync(world, _ =>
                    {
                        calls++;
                        return Task.FromResult(new CampNpcSurvey(frame.Session, [Site]));
                    }, default).GetAwaiter().GetResult();
                }
                worker.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            File.WriteAllText(RadarNpcCollector.IdleOff(file), "1");
            WaitAtSite(frame);
            Check(calls == 0, "手动关闭后不补扫");
            File.Delete(RadarNpcCollector.IdleOff(file));
            WaitAtSite(frame with { Life = HuntLife.Ghost });
            WaitAtSite(frame with { OnTaxi = true });
            WaitAtSite(frame with { PlayerCastingOrChanneling = true });
            WaitAtSite(frame with { Target = new(Guid.NewGuid(), 1, true, false) });
            Check(calls == 0, "忙时不补扫");
            WaitAtSite(frame);
            Check(calls == 1, "无设置时默认开启空闲补扫");
            WaitAtSite(frame);
            Check(calls == 1 && log.Entries.Any(e => e.EventName == "radar.npc.skipped" &&
                Equals(e.Fields["reason"], "observed")), "不同账号共享采集进度");
        }
        finally { root.Delete(true); }
    }

    internal static int VerifyBundle(string directory, string output)
    {
        Directory.CreateDirectory(output);
        using var archive = BundledNavigationArchive.Open(directory);
        var covered = 0;
        foreach (var (name, map, point) in new (string, uint, HuntRoutePoint)[] {
            ("tower", 1, new(1676, -4313, 61)), ("street", 1, new(1676, -4313, 16)),
            ("inn", 1, new(-1593, 3150, 46)), ("cave", 1, new(1450, -4817, 29)),
            ("mine", 1, new(1350, -3617, 92)), ("crossroads", 1, new(-437, -2596, 96)),
            ("thunder", 1, new(-1196, 29, 176)), ("undercity", 0, new(1585, 240, -52)),
            ("deadmines", 36, new(-16, -383, 62)) })
        {
            var timer = Stopwatch.StartNew();
            using var canvas = new NavigationRadarCanvas { Size = new(1064, 630), Floor = point.Z, Atlas = RadarAtlas.Reference(map) };
            canvas.Center(point, null);
            var view = canvas.VisibleTerrain;
            canvas.Terrain = new WowMapGeometry(archive, map).ReadRadarTerrain(map, view, default);
            var scene = ClientGroundNavigation.Inspect(directory, new(map, point, default), point.Z, null, [], default, viewport: view.Bounds);
            canvas.Scene = scene;
            var levels = RadarFloors.At(scene, point);
            var count = scene.Polygons.Count(p => p.Underground);
            if (name is "cave" or "mine") covered += count;
            using var bmp = new Bitmap(canvas.Width, canvas.Height);
            canvas.DrawToBitmap(bmp, canvas.ClientRectangle);
            bmp.Save(Path.Combine(output, name + ".png"));
            Console.WriteLine($"{name} {scene.Polygons.Length} polygons underground={count} transitions={scene.Polygons.Count(p => p.Transition)} levels={string.Join(',', levels)} ms={timer.ElapsedMilliseconds}");
            Check(scene.Polygons.Length > 0, name);
        }
        Check(covered > 0, "真实地图样本需要有地下通道");
        var stair = new RoutePosition(1, new(1677.96m, -4339.101m, 38.67334m), DateTimeOffset.UnixEpoch);
        var master = new HuntRoutePoint(1676.252m, -4313.452m, 61.56843m);
        var preview = DmaHuntNavigation.PreviewRadar(directory, stair, master, new(1, 71139, [], []), new(),
            new NavigationMeshCache(Path.Combine(output, "preview-mesh")), NoOpAppLogger.Instance, default);
        Check(preview.Reached && preview.Route.Length > 2 &&
            PathRecordingBuffer.Distance(preview.Route[^1], master) <= .85, "飞行塔楼梯中层必须能预览到多拉斯");
        Console.WriteLine($"stair preview waypoints={preview.Route.Length}");
        var street = new RoutePosition(1, new(1657.221m, -4365.383m, 23.911m), DateTimeOffset.UnixEpoch);
        var cache = new NavigationMeshCache(Path.Combine(output, "preview-mesh"));
        foreach (var site in ServiceSites())
        {
            var auction = site.Services.HasFlag(CampNpcServices.Auction);
            var path = DmaHuntNavigation.PreviewRadar(directory, street, site.Position,
                new(1, 71139, [], []), new(), cache, NoOpAppLogger.Instance, default, auction);
            var remaining = PathRecordingBuffer.Distance(path.Route.LastOrDefault(street.Point), site.Position);
            Check(path.Reached && remaining <= (auction ? CleanupNpcBinding.AuctionApproachReach : .85), site.Name);
            Console.WriteLine($"service {site.EntryId} waypoints={path.Route.Length} distance={remaining:F3}");
        }
        return 0;
    }

    private static void Wait(Func<bool> ready)
    {
        var watch = Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(7))
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(5);
        }
        Check(ready(), "等待地图更新超时");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
