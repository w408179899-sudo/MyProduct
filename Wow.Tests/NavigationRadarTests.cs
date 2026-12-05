using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class NavigationRadarTests
{
    public static void DetourAndGap()
    {
        var start = new HuntRoutePoint(-5, 0, 20);
        var end = new HuntRoutePoint(5, 0, 20);
        var wall = new RadarWall(new(0, -3, 20), new(0, 3, 20));
        var map = new NavigationRadarMap(1, 71139, [wall], []);
        var settings = new ObstacleSettings { Enabled = true };
        var navigator = new HandDrawnRadar();
        var requested = new RouteExecutionRequest(new() { MapId = 1, Points = [end] }, 1m);
        var pose = new RoutePosition(1, start, DateTimeOffset.UtcNow);

        var detour = navigator.Plan(start, end, map, settings, default);
        Check(detour.Success && !detour.Direct && detour.Points.Count == 3, "封住直线时应从墙端绕行。");
        var prepared = navigator.Prepare(pose, requested, map, settings, default);
        Check(prepared is { CornerReachDistance: .6m } && prepared.Route.Points.Count == 2 &&
            prepared.Route.Points[^1] == end && !prepared.Route.Loop, "实际跟路要经过绕行点并保留原终点。");

        var gap = NavigationRadarForm.SplitWall(wall, new(0, .7m, 20), new(0, -.7m, 20));
        Check(gap.Length == 2 && gap[0].End.Y == -.7m && gap[1].Start.Y == .7m, "缺口应保留原墙两端。");
        Check(navigator.Plan(start, end, map with { Walls = gap }, settings, default).Direct, "直线通过缺口。");
        Check(navigator.Plan(start with { Z = 25 }, end with { Z = 25 }, map, settings, default).Direct, "上层不受下层墙影响。");
        Check(navigator.Prepare(pose, requested, map, settings with { Enabled = false }, default) == requested, "关闭绕障保留原请求。");
        var legacy = settings with { Segments = [new(0, -3, 0, 3)] };
        Check(!navigator.Plan(start, end, map with { Walls = [] }, legacy, default).Direct, "旧线段仍可参与绕行。");
        var closed = new HuntRoutePoint[] { new(4, -1, 20), new(6, -1, 20), new(6, 1, 20), new(4, 1, 20) };
        var room = map with { Walls = closed.Select((p, i) => new RadarWall(p, closed[(i + 1) % 4])).ToArray() };
        Check(navigator.Prepare(pose, requested, room, settings, default) is null, "封闭区域不可发出穿墙移动。");
    }

    public static void DoorGeometry()
    {
        var geometry = new TriangleGeometry();
        AddQuad(new(-4, 0, -3), new(-4, 0, 3), new(4, 0, 3), new(4, 0, -3));
        AddWall(-3, -.8f);
        AddWall(.8f, 3);
        var probe = new RadarSurfaceProbe(geometry);
        var open = new RadarDoor(new(-2, 0, 0), new(2, 0, 0));
        Check(probe.Check(open) && probe.Check(new(open.Inside, open.Outside)), "门两端都应能通过敞开的通道。");
        Check(!probe.Check(new(new(-2, 2, 0), new(2, 2, 0))), "禁止越过实墙。");
        Check(!probe.Check(new(new(-2, .7m, 0), new(2, .7m, 0))), "检测两侧碰撞。");
        Check(!probe.Check(new(new(-2, 0, 8), new(2, 0, 8))), "禁止连接到其他楼层。");
        Check(probe.Slice(-3, -3, 3, 3, 0).Length == 4, "墙截面保留门口。");
        AddWall(-.8f, .8f);
        Check(!probe.Check(open), "补上墙段后关闭通道。");

        void AddWall(float lo, float hi) => AddQuad(new(0, 0, lo), new(0, 3, lo), new(0, 3, hi), new(0, 0, hi));
        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            var i = geometry.VertexCount;
            foreach (var point in new[] { a, b, c, d }) geometry.AddVertex(point);
            geometry.AddTriangle(i, i + 1, i + 2);
            geometry.AddTriangle(i, i + 2, i + 3);
        }
    }

    public static void StoreAndEditor()
    {
        var directory = Path.Combine(Path.GetTempPath(), "wow-radar-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonNavigationRadarStore(directory, WowNavigationMaps.DataBuild.Revision);
            var other = new JsonNavigationRadarStore(directory, 71139);
            var initial = other.Load(1);
            var position = new RoutePosition(1, new(-40, -50, 20), DateTimeOffset.UtcNow);
            using var radar = new NavigationRadarForm(store, _ => Task.FromResult(position), null, null, "",
                new() { Enabled = true }, RadarPreviewKind.HandDrawn);
            radar.Show();
            var tool = Find<ComboBox>("radarTool");
            Wait(() => tool.Enabled);
            tool.SelectedIndex = 1;
            var canvas = Find<NavigationRadarCanvas>("navigationRadarCanvas");
            var center = new Point(canvas.Width / 2, canvas.Height / 2);
            Pick(center with { Y = center.Y - 35 });
            Pick(center with { Y = center.Y + 35 });
            Check(canvas.Walls.Length == 1, "雷达左键画线。");
            tool.SelectedIndex = 2;
            Pick(center);
            Pick(center with { Y = center.Y + 7 });
            Pick(center with { Y = center.Y - 7 });
            Check(canvas.Walls.Length == 2, "雷达可以切开已选墙段。");
            Find<Button>("radarUndo").PerformClick();
            Check(canvas.Walls.Length == 1, "撤销应恢复原始墙段。");
            Find<Button>("radarSave").PerformClick();
            Wait(() => tool.Enabled && !Find<Button>("radarSave").Enabled);
            var saved = other.Load(1);
            Check(saved.Walls.SequenceEqual(canvas.Walls) && saved.Revision != initial.Revision, "保存后另一个进程可重新读取。");
            var cloud = new CloudNavigationRadarStore(WowNavigationMaps.DataBuild.Revision, [saved]);
            Check(cloud.Load(1).Walls.SequenceEqual(saved.Walls), "当前客户端继续读取同一地形的旧版云端墙线。");
            Check(other.Load(0).Walls.Length == 0 && new JsonNavigationRadarStore(directory, 99999).Load(1).Walls.Length == 0,
                "楼层外还需按客户端构建和地图隔离。");
            var conflicted = false;
            try { other.SaveAsync(initial, default).GetAwaiter().GetResult(); }
            catch (InvalidOperationException) { conflicted = true; }
            Check(conflicted && other.Load(1).Revision == saved.Revision, "阻止另一窗口覆盖已保存修改。");

            T Find<T>(string name) where T : Control => (T)radar.Controls.Find(name, true).Single();
            void Pick(Point point) => Click(canvas, point);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static void TerrainFollowsViewport()
    {
        var position = new RoutePosition(1, new(-750, -2700, 94), DateTimeOffset.UnixEpoch);
        var extent = new RadarBounds(-12000, -9000, 10000, 11000);
        var store = new CloudNavigationRadarStore(71139, []);
        var reads = new List<(uint Map, RadarTerrainView View, CancellationToken Token)>();
        TaskCompletionSource<RadarTerrainScene>? delayed = null;
        using var radar = new NavigationRadarForm(store, _ => Task.FromResult(position), null, null, "",
            new(), RadarPreviewKind.ClientMesh, readTerrain: (map, view, token) =>
            {
                reads.Add((map, view, token));
                if (reads.Count == 2)
                {
                    delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return delayed.Task;
                }
                return Task.FromResult(new RadarTerrainScene(map, view, extent, [extent], []));
            });
        radar.Show();
        var canvas = Find<NavigationRadarCanvas>("navigationRadarCanvas");
        Wait(() => canvas.Terrain is not null);
        var initial = canvas.Terrain!;
        Check(reads.Count == 1 && initial.Covers(canvas.VisibleTerrain) && initial.View.Bounds.Width > 144,
            "打开雷达直接加载整个画布和周边余量。");
        Find<NumericUpDown>("radarFloor").Value += 50;
        Check(ReferenceEquals(canvas.Terrain, initial), "切换楼层后保留所有高度的地形底图。");

        Pan(420);
        Wait(() => delayed is not null);
        Check(canvas.Enabled && ReferenceEquals(canvas.Terrain, initial), "拖动期间保留已加载地形和交互。");
        Pan(460);
        Wait(() => reads.Count >= 3 && canvas.Terrain != initial);
        Check(reads[1].Token.IsCancellationRequested && canvas.Terrain!.Covers(canvas.VisibleTerrain),
            "补读最新视野，取消上一个请求。");
        var latest = canvas.Terrain;
        delayed!.SetResult(new(1, reads[1].View, extent, [extent], []));
        System.Windows.Forms.Application.DoEvents();
        Check(ReferenceEquals(canvas.Terrain, latest), "迟到的旧视野不得覆盖新视野。");

        Find<Button>("radarFullTerrain").PerformClick();
        Wait(() => canvas.Terrain is { View.IsOverview: true });
        Check(canvas.VisibleTerrain.Bounds.Contains(extent), "全图缩放包含当前地图的所有地形范围。");
        Mouse("OnMouseWheel", MouseButtons.None, canvas.Width / 2, canvas.Height / 2, 2400);
        Wait(() => canvas.Terrain is { View.IsOverview: false } detail && detail.Covers(canvas.VisibleTerrain));

        position = position with { MapId = 0, Point = new(100, 100, 15) };
        Find<Button>("radarReadPosition").PerformClick();
        Wait(() => canvas.Terrain?.MapId == 0);
        Check(reads[^1].Map == 0 && canvas.Player == position.Point, "跨地图重新定位后只使用新地图的地形。");
        radar.Close();

        T Find<T>(string name) where T : Control => (T)radar.Controls.Find(name, true).Single();
        void Pan(int delta)
        {
            var x = canvas.Width / 2;
            var y = canvas.Height / 2;
            Mouse("OnMouseDown", MouseButtons.Middle, x, y);
            Mouse("OnMouseMove", MouseButtons.Middle, x + delta, y);
            Mouse("OnMouseUp", MouseButtons.Middle, x + delta, y);
        }

        void Mouse(string method, MouseButtons button, int x, int y, int delta = 0) =>
            typeof(NavigationRadarCanvas).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(canvas, [new MouseEventArgs(button, 1, x, y, delta)]);
    }

    public static void LeftDragPansAndLoadsTerrain()
    {
        const uint mouseMove = 0x0200, leftDown = 0x0201, leftUp = 0x0202;
        var position = new RoutePosition(1, new(-750, -2700, 94), DateTimeOffset.UtcNow);
        var extent = new RadarBounds(-12000, -9000, 10000, 11000);
        var reads = 0;
        using var radar = new NavigationRadarForm(new CloudNavigationRadarStore(71139, []),
            _ => Task.FromResult(position), null, null, "", new(), RadarPreviewKind.HandDrawn,
            readTerrain: (map, view, _) =>
            {
                reads++;
                return Task.FromResult(new RadarTerrainScene(map, view, extent, [extent], []));
            });
        radar.Show();
        var tool = (ComboBox)radar.Controls.Find("radarTool", true).Single();
        var canvas = (NavigationRadarCanvas)radar.Controls.Find("navigationRadarCanvas", true).Single();
        Wait(() => canvas.Terrain is not null);

        tool.SelectedIndex = 4;
        var x = canvas.Width / 2;
        var y = canvas.Height / 2;
        var initial = canvas.VisibleTerrain;
        var initialTerrain = canvas.Terrain;
        Mouse(leftDown, x, y, pressed: true);
        Check(canvas.Goal is null, "左键按下时等待区分轻点和拖动。");
        Mouse(mouseMove, x + 420, y, pressed: true);
        Check(canvas.VisibleTerrain.Bounds.MinX < initial.Bounds.MinX && ReferenceEquals(canvas.Terrain, initialTerrain),
            "按着左键时地图跟随光标，保留已画出的底图。");
        for (var index = 0; index < 25 && reads == 1; index++)
        {
            Mouse(mouseMove, x + 421 + index * 2, y, pressed: true);
            var frame = System.Diagnostics.Stopwatch.StartNew();
            Wait(() => frame.ElapsedMilliseconds >= 18);
        }
        Check(reads > 1 && canvas.Capture && canvas.Terrain!.Covers(canvas.VisibleTerrain),
            "持续拖动且还未松手时，底图已按当前视野补读。");
        Mouse(leftUp, x + 470, y);
        Check(canvas.Goal is null && !canvas.Capture, "松开拖动的左键不设置目标并释放鼠标捕获。");

        var view = canvas.VisibleTerrain;
        Mouse(leftDown, x, y, pressed: true);
        Mouse(mouseMove, x + 1, y, pressed: true);
        Mouse(leftUp, x + 1, y);
        Check(canvas.Goal.HasValue && canvas.VisibleTerrain == view, "轻点有一像素抖动时仍选择目标。");

        tool.SelectedIndex = 1;
        Mouse(leftDown, x, y, pressed: true);
        Mouse(leftUp, x, y);
        var anchor = canvas.StrokeStart;
        Mouse(leftDown, x, y, pressed: true);
        Mouse(mouseMove, x + 80, y, pressed: true);
        Mouse(leftUp, x + 80, y);
        Check(anchor.HasValue && canvas.StrokeStart == anchor && canvas.Walls.Length == 0,
            "画墙时可拖动视野，原来的墙起点不动也不追加墙段。");
        Mouse(leftDown, x, y, pressed: true);
        canvas.Capture = false;
        Mouse(leftUp, x, y);
        Check(canvas.StrokeStart == anchor && canvas.Walls.Length == 0, "鼠标捕获丢失时取消待提交的轻点。");
        radar.Close();

        void Mouse(uint message, int px, int py, bool pressed = false) =>
            SendMessage(canvas.Handle, message, pressed ? 1 : 0, (py << 16) | (px & 0xffff));
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendMessage(nint window, uint message, nint flags, nint point);

    public static void CollisionFollowsPannedViewport()
    {
        var position = new RoutePosition(1, new(-410.34m, -2644.82m, 96.22m), DateTimeOffset.UtcNow);
        var requests = new List<(decimal Floor, RadarBounds Bounds, CancellationToken Token)>();
        var waiting = new TaskCompletionSource<RadarScene>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var radar = new NavigationRadarForm(new CloudNavigationRadarStore(71139, []),
            _ => Task.FromResult(position), (_, origin, floor, goal, _, viewport, token) =>
            {
                Check(goal is null && viewport.HasValue, "视野补读只请求固定范围的碰撞和可走区域。");
                requests.Add((floor, viewport!.Value, token));
                return requests.Count == 2 ? waiting.Task.WaitAsync(token) : Task.FromResult(Scene(origin.MapId, requests.Count));
            }, null, "fixture", new(), RadarPreviewKind.HandDrawn);
        radar.Show();
        var canvas = (NavigationRadarCanvas)radar.Controls.Find("navigationRadarCanvas", true).Single();
        var floor = (NumericUpDown)radar.Controls.Find("radarFloor", true).Single();
        Wait(() => canvas.Scene is { Collision.Length: 1 });
        var first = canvas.Scene;
        var route = new[] { position.Point with { X = position.Point.X + 30 } };
        canvas.Route = route;
        canvas.RouteStart = position.Point;

        Drag(520);
        Wait(() => requests.Count == 2, "拖出角色附近后，碰撞和可走区域必须补读新的视野。");
        Check(canvas.Enabled && ReferenceEquals(canvas.Scene, first), "补读期间保留已显示的碰撞图层，可以继续拖动。");
        Drag(720);
        Wait(() => requests.Count >= 3 && !ReferenceEquals(canvas.Scene, first));
        Check(requests[1].Token.IsCancellationRequested && requests[^1].Bounds.Contains(canvas.VisibleTerrain.Bounds) &&
            !requests[^1].Bounds.Contains(new((float)position.Point.X, (float)position.Point.Y, (float)position.Point.X, (float)position.Point.Y)) &&
            canvas.Scene is { Polygons.Length: 1, Collision.Length: 1 } &&
            ReferenceEquals(canvas.Route, route) && canvas.RouteStart == position.Point && canvas.Player == position.Point,
            "旧视野取消，刷新碰撞图层时保留预览路线和角色位置。");

        floor.Value += 10;
        Wait(() => requests[^1].Floor == floor.Value);
        var scan = (Button)radar.Controls.Find("radarInspectScene", true).Single();
        var beforeScan = requests.Count;
        scan.PerformClick();
        Wait(() => requests.Count > beforeScan && requests[^1].Bounds.Contains(canvas.VisibleTerrain.Bounds));
        canvas.FitTerrain(new(-12000, -9000, 10000, 11000));
        Check(canvas.Scene is null && !scan.Enabled,
            "全图总览不生成整张地图的碰撞网格。");
        radar.Close();

        RadarScene Scene(uint map, int id)
        {
            var end = position.Point with { X = position.Point.X + 5 };
            return new(map, [new(id, 1, [position.Point, end, end with { Y = end.Y + 5 }])], [new(position.Point, end)], [], [], false);
        }

        void Drag(int dx)
        {
            var x = canvas.Width / 2;
            var y = canvas.Height / 2;
            SendMessage(canvas.Handle, 0x0201, 1, (y << 16) | x);
            SendMessage(canvas.Handle, 0x0200, 1, (y << 16) | (x + dx));
            SendMessage(canvas.Handle, 0x0202, 0, (y << 16) | (x + dx));
        }
    }

    public static void LivePositionFollowsMovement()
    {
        var position = new RoutePosition(1, new(-40, -50, 20), DateTimeOffset.UtcNow);
        var store = new CloudNavigationRadarStore(WowNavigationMaps.DataBuild.Revision, []);
        var samples = Channel.CreateUnbounded<RoutePosition?>();
        var active = 0;
        var oneShotReads = 0;
        var terrainReads = 0;
        var mapScans = 0;
        var monsterReads = 0;
        var mapExtent = new RadarBounds(-400, -400, 400, 400);
        using var radar = new NavigationRadarForm(store, _ =>
            {
                Check(active == 0, "手动 DMA 读取前释放实时会话。");
                oneShotReads++;
                return Task.FromResult(position);
            }, (_, origin, _, _, _, _, _) =>
            {
                mapScans++;
                return Task.FromResult(new RadarScene(origin.MapId, [], [], [], [], false));
            }, null, "fixture", new(), RadarPreviewKind.HandDrawn,
            readMonsters: _ =>
            {
                Check(active == 0, "读取怪物前等待实时 DMA 会话退出。");
                monsterReads++;
                return Task.FromResult(Array.Empty<NearbyMonster>());
            },
            readTerrain: (map, view, _) =>
            {
                terrainReads++;
                return Task.FromResult(new RadarTerrainScene(map, view, mapExtent, [mapExtent], []));
            }, watchPosition: Watch);
        radar.Show();
        var canvas = Find<NavigationRadarCanvas>("navigationRadarCanvas");
        var live = Find<CheckBox>("radarLivePosition");
        var floor = Find<NumericUpDown>("radarFloor");
        var label = Find<Label>("radarPositionStatus");
        Wait(() => active == 1);
        Publish(1, position.Point);
        Wait(() => canvas.Player == position.Point && canvas.Terrain is not null && mapScans == 1);
        floor.Value = 21;
        Wait(() => mapScans == 2);
        var terrain = canvas.Terrain;
        var route = new HuntRoutePoint[] { new(-38, -47, 20) };
        canvas.RouteStart = position.Point;
        canvas.Route = route;
        var capturedStart = canvas.RouteStart;
        var terrainView = canvas.VisibleTerrain;
        using var frame = new Bitmap(canvas.Width, canvas.Height);
        canvas.DrawToBitmap(frame, canvas.ClientRectangle);
        var layer = MapLayer();
        Publish(1, new(-42, -54, 22));
        Wait(() => canvas.Player == position.Point);
        canvas.DrawToBitmap(frame, canvas.ClientRectangle);
        Check(oneShotReads == 0 && mapScans == 2 && terrainReads == 1 &&
            ReferenceEquals(terrain, canvas.Terrain) && ReferenceEquals(layer, MapLayer()) &&
            canvas.VisibleTerrain == terrainView && floor.Value == 21 && ReferenceEquals(canvas.Route, route) &&
            canvas.RouteStart == capturedStart && label.Text.Contains($"{position.Point.X:F2}", StringComparison.Ordinal),
            "角色移动只刷新蓝点和坐标，复用底图、楼层、视野与预览路径。");
        samples.Writer.TryWrite(position with { Point = new(-30, -40, 20), CapturedAt = position.CapturedAt.AddMilliseconds(-50) });
        System.Windows.Forms.Application.DoEvents();
        Check(canvas.Player == position.Point, "迟到的旧坐标不会覆盖当前蓝点。");

        var tools = Find<ComboBox>("radarTool");
        tools.SelectedIndex = 1;
        var midpoint = new Point(canvas.Width / 2, canvas.Height / 2);
        Pick(midpoint);
        Pick(midpoint with { X = midpoint.X + 24 });
        Check(canvas.Walls.Length == 1, "已添加未保存的墙。");
        Publish(0, new(100, 100, 15));
        Wait(() => canvas.Player is null);
        Check(canvas.Walls.Length == 1 && canvas.Terrain?.MapId == 1, "换图时保留未保存的旧地图编辑。");
        var save = Find<Button>("radarSave");
        save.PerformClick();
        Wait(() => !save.Enabled);
        Publish(0, position.Point);
        Wait(() => canvas.Player == position.Point && canvas.Terrain?.MapId == 0 && canvas.Scene?.MapId == 0);
        Check(floor.Value == 15 && canvas.Walls.Length == 0 && canvas.Route.Length == 0, "切换到新地图并加载地形和楼层。");

        live.Checked = false;
        Wait(() => active == 0);
        Publish(0, new(103, 104, 15));
        Check(canvas.Player != position.Point, "暂停时不消费后续位置。");
        live.Checked = true;
        Wait(() => active == 1 && canvas.Player == position.Point);
        Find<Button>("radarReadMonsters").PerformClick();
        Wait(() => monsterReads == 1 && oneShotReads == 1 && active == 1);
        radar.Close();
        Wait(() => active == 0 && !radar.Visible);

        void Publish(uint map, HuntRoutePoint point)
        {
            position = new(map, point, DateTimeOffset.UtcNow);
            samples.Writer.TryWrite(position);
        }

        async IAsyncEnumerable<RoutePosition?> Watch([EnumeratorCancellation] CancellationToken token)
        {
            active++;
            try
            {
                await foreach (var sample in samples.Reader.ReadAllAsync(token)) yield return sample;
            }
            finally { active--; }
        }

        T Find<T>(string name) where T : Control => (T)radar.Controls.Find(name, true).Single();
        object? MapLayer() => typeof(NavigationRadarCanvas).GetField("_mapLayer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(canvas);
        void Pick(Point point) => Click(canvas, point);
    }

    internal static void Click(NavigationRadarCanvas canvas, Point point)
    {
        var position = (point.Y << 16) | (point.X & 0xffff);
        SendMessage(canvas.Handle, 0x0201, 1, position);
        SendMessage(canvas.Handle, 0x0202, 0, position);
    }

    private static void Wait(Func<bool> ready, string message = "等待雷达操作超时。")
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(4))
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(1);
        }
        Check(ready(), message);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
