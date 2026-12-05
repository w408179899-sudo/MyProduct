using System.Numerics;
using System.Reflection;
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
            void Pick(Point point) => typeof(NavigationRadarCanvas).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(canvas, [new MouseEventArgs(MouseButtons.Left, 1, point.X, point.Y, 0)]);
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

    private static void Wait(Func<bool> ready)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(4))
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(1);
        }
        Check(ready(), "等待雷达操作超时。");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
