using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class NavigationRadarTests
{
    public static void LiveUnitColors()
    {
        using var canvas = new NavigationRadarCanvas
        {
            Size = new(630, 300), Floor = 10,
            Monsters = [new(Guid.NewGuid(), 1, "passive", new(0, 10, 10)),
                new(Guid.NewGuid(), 2, "active", new(0, 0, 10), Aggressive: true),
                new(Guid.NewGuid(), 3, "upstairs", new(0, -20, 50)), new(Guid.NewGuid(), 4, "outside", new(0, -30, 50.01m))],
            Players = [new(Guid.NewGuid(), new(0, -10, 10), true, 8), new(Guid.NewGuid(), new(0, 20, 10), false, 4)]
        };
        canvas.Center(new(0, 0, 10), null);
        using var image = new Bitmap(canvas.Width, canvas.Height);
        canvas.DrawToBitmap(image, canvas.ClientRectangle);
        bool Is(int x, Color color) => image.GetPixel(x, 150).ToArgb() == color.ToArgb();
        Check(NavigationRadarCanvas.MonsterLabel(canvas.Monsters[0] with { Level = 12 }).Contains("12") &&
            NavigationRadarCanvas.MonsterLabel(canvas.Monsters[0]) == "passive", "怪物显示等级，缺等级时只显示名称。");
        Check(Is(175, NavigationRadarCanvas.AllyColor) && Is(245, NavigationRadarCanvas.PassiveColor) && Is(315, NavigationRadarCanvas.AggressiveColor) &&
            Is(385, NavigationRadarCanvas.EnemyColor), "被动绿、主动红、敌对玩家深红。");
        Check(Is(525, NavigationRadarCanvas.PassiveColor), "自动楼层不受手动高度限制。");
        canvas.ManualUnitFloor = true;
        canvas.DrawToBitmap(image, canvas.ClientRectangle);
        Check(Is(389, NavigationRadarCanvas.EnemyColor) && !Is(319, NavigationRadarCanvas.AggressiveColor) &&
            Is(455, NavigationRadarCanvas.PassiveColor) && !Is(525, NavigationRadarCanvas.PassiveColor),
            "敌对玩家图标更大，手动楼层显示上方 40 码以内的怪物。");
        Check(canvas.UnitVisible(new(0, 0, -30)) && !canvas.UnitVisible(new(0, 0, -30.01m)),
            "手动楼层包含下方 40 码边界，超出则隐藏。");
        canvas.Layers &= ~RadarLayer.Monsters;
        canvas.DrawToBitmap(image, canvas.ClientRectangle);
        Check(!Is(175, NavigationRadarCanvas.AllyColor) && !Is(245, NavigationRadarCanvas.PassiveColor) && !Is(385, NavigationRadarCanvas.EnemyColor),
            "关闭图层时怪物和敌方玩家同时隐藏。");
    }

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

    internal static void BuiltInIronforgeWall()
    {
        BuiltInMapAndDoorOverrides();
        var blank = new NavigationRadarMap(0, 71139, [], []);
        var wall = new RadarWall(new(-4863.654m,-1109.207m,502.83m), new(-4866.677m,-1109.938m,502.83m));
        var enabled = BuiltInRadarWalls.Merge(blank, false);
        Check(enabled.Walls.Contains(wall), "首次启动默认使用铁炉堡墙");
        var a = new HuntRoutePoint(-4865, -1112, 502.21m);
        var b = new HuntRoutePoint(-4865, -1106, 502.21m);
        var settings = new ObstacleSettings();
        var second = new RadarWall(new(-4889.368m, -899.688m, 501.66m), new(-4890.849m, -896.635m, 501.66m));
        Check(enabled.Walls.Contains(second) &&
            !HandDrawnRadar.IsDirect(new(-4894, -898, 501.66m), new(-4886, -898, 501.66m), enabled, settings) &&
            BuiltInRadarWalls.Merge(blank with { Walls = [second] }, true).Walls.Count(w => w == second) == 1,
            "铁炉堡第二条墙默认阻挡穿越，与本地同一条墙去重");
        var third = new RadarWall(new(-4779.996m, -1042.018m, 502.21m), new(-4779.018m, -1038.751m, 502.21m));
        Check(enabled.Walls.Contains(third) &&
            !HandDrawnRadar.IsDirect(new(-4783, -1040, 502.21m), new(-4776, -1040, 502.21m), enabled, settings) &&
            BuiltInRadarWalls.Merge(blank with { Walls = [third] }, true).Walls.Count(w => w == third) == 1,
            "铁炉堡第三条墙默认阻挡穿越，与本地同一条墙去重");
        var fourth = new RadarWall(new(-4754.804m, -1141.353m, 502.21m), new(-4752.611m, -1145.007m, 502.21m));
        var fifth = new RadarWall(new(-4814.582m, -1161.055m, 502.21m), new(-4814.465m, -1164.02m, 502.21m));
        Check(enabled.Walls.Contains(fourth) &&
            !HandDrawnRadar.IsDirect(new(-4757, -1143, 502.21m), new(-4750, -1143, 502.21m), enabled, settings),
            "铁炉堡第四条墙默认阻挡穿越");
        Check(enabled.Walls.Contains(fifth) &&
            !HandDrawnRadar.IsDirect(new(-4818, -1163, 502.21m), new(-4811, -1163, 502.21m), enabled, settings),
            "铁炉堡第五条墙默认阻挡穿越");
        var merged = BuiltInRadarWalls.Merge(blank with { Walls = [fourth, fifth] }, true);
        Check(merged.Walls.SequenceEqual(enabled.Walls), "铁炉堡两条本地墙内置后不重复");
        Check(!HandDrawnRadar.IsDirect(a, b, enabled, settings) &&
            HandDrawnRadar.IsDirect(a with { Z = 506 }, b with { Z = 506 }, enabled, settings), "内置墙按层生效");
        Check(!BuiltInRadarWalls.Merge(blank with { MapId = 1 }, true).Walls.Contains(wall) &&
            !BuiltInRadarWalls.Merge(blank with { ClientBuild = 2 }, true).Walls.Contains(wall), "地图和构建隔离");
        var local = new RadarWall(new(1,2,3), new(2,3,3));
        var edited = BuiltInRadarWalls.Merge(blank with { Walls = [new(wall.End, wall.Start), local] }, true);
        Check(edited.Walls.Count(w => w == wall) == 1 && !edited.Walls.Contains(new(wall.End, wall.Start)) &&
            edited.Walls.Contains(local) && !BuiltInRadarWalls.Merge(edited, false).Walls.Contains(local), "反向去重和开关");
        var gap = NavigationRadarForm.SplitWall(wall, new(-4864.1m,-1109.315m,502.83m), new(-4866.2m,-1109.823m,502.83m));
        var saved = BuiltInRadarWalls.LocalOnly(edited with { Walls = [.. edited.Walls.Where(w => w != wall), .. gap] });
        var reopened = BuiltInRadarWalls.Merge(JsonSerializer.Deserialize<NavigationRadarMap>(JsonSerializer.Serialize(saved))!, true);
        Check(!reopened.Walls.Contains(wall) && gap.All(reopened.Walls.Contains) &&
            HandDrawnRadar.IsDirect(a,b,reopened,settings), "保存缺口后内置墙不会自动补回");
    }

    private static readonly RadarDoor WestDoor = new(new(-603.773m, -4194.982m, 41.29361m), new(-604.058m, -4202.125m, 40.80182m));

    private static void BuiltInMapAndDoorOverrides()
    {
        var east = new NavigationRadarMap(0, 71139, [], []);
        var west = east with { MapId = 1 };
        var wall = new RadarWall(new(-9153.133m, 7.908m, 79.29m), new(-9160.562m, .479m, 79.29m));
        var door = WestDoor;
        Check(BuiltInRadarWalls.Merge(east, false).Walls.Contains(wall), "空目录也应有暴风城墙");
        Check(BuiltInRadarWalls.Merge(west, false).Doors.Contains(door) &&
            !BuiltInRadarWalls.Merge(east, true).Doors.Contains(door) &&
            !BuiltInRadarWalls.Merge(west with { ClientBuild = 2 }, true).Doors.Contains(door), "内置门口按构建和地图隔离");
        var reverse = new RadarDoor(door.Inside, door.Outside);
        var local = new RadarDoor(new(14, 4, 0), new(14, 6, 0), false);
        var other = new RadarDoor(local.Inside, local.Outside, false);
        var edited = BuiltInRadarWalls.Merge(west with { Doors = [reverse, local, other] }, true);
        Check(edited.Doors.SequenceEqual([door, local, other]), "双向门口去重，单向门口保留方向");
        var saved = BuiltInRadarWalls.LocalOnly(edited);
        Check(saved.Doors.SequenceEqual([local, other]), "本地只保存新增门口");
        var removed = BuiltInRadarWalls.LocalOnly(edited with { Doors = [local] });
        var reopened = BuiltInRadarWalls.Merge(JsonSerializer.Deserialize<NavigationRadarMap>(JsonSerializer.Serialize(removed))!, false);
        Check(reopened.Doors.SequenceEqual([local]), "删除内置门口并重开，不受手绘墙开关影响");
        var restored = BuiltInRadarWalls.LocalOnly(reopened with { Doors = [local, reverse] });
        Check(BuiltInRadarWalls.Merge(restored, true).Doors.SequenceEqual([door, local]), "重新添加内置门口后清除本地删除记录");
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

        geometry = new();
        AddQuad(new(-4, 0, -3), new(-4, 0, 3), new(0, 0, 3), new(0, 0, -3));
        AddQuad(new(0, .68f, -3), new(0, .68f, 3), new(4, .68f, 3), new(4, .68f, -3));
        AddQuad(new(0, 0, -3), new(0, .68f, -3), new(0, .68f, 3), new(0, 0, 3));
        probe = new RadarSurfaceProbe(geometry);
        var step = new RadarDoor(new(-2, 0, 0), new(2, 0, .68m));
        Check(!probe.Check(step) && !probe.Check(step, checkSideSupport: true), "普通地面和脱困短步仍限制台阶高度。");
        Check(probe.Check(step, allowDoorThreshold: true) &&
            probe.Check(new(step.Inside, step.Outside), allowDoorThreshold: true), "门槛两侧有地面和净空时可双向穿过。");
        AddQuad(new(-.8f, 2, -1), new(0, 2, -1), new(0, 2, 1), new(-.8f, 2, 1));
        Check(!probe.Check(step, allowDoorThreshold: true), "跨门槛抬高后的头顶碰撞仍须阻止连接。");

        geometry = new();
        AddQuad(new(-4, 0, -3), new(-4, 0, 3), new(4, 2, 3), new(4, 2, -3));
        Check(new RadarSurfaceProbe(geometry).Slice(-3, -3, 3, 3, 0).Length == 0,
            "可走斜坡穿过角色高度时不能画成棕色墙线。");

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
            radar.UpdateAccountState("恢复中 00:02");
            var state = Find<Label>("radarAccountState");
            Check(state.Visible && state.Width > 100 && state.Text == "恢复中 00:02", "雷达应显示账号动作和计时。");
            radar.UpdateAccountState("未运行");
            Check(state.Text == "未运行" && Find<Label>("radarStatus").Width > 0, "停止后应清除计时并保留操作提示。");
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
        Check(reads.Count == 1 && initial.Covers(canvas.VisibleTerrain) && initial.View.Bounds.Height > 144,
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

    public static void NorthUpEastRight()
    {
        using var canvas = new NavigationRadarCanvas { Floor = 96.22m };
        using var host = new Form { ClientSize = new(840, 420), ShowInTaskbar = false, Opacity = 0 };
        host.Controls.Add(canvas);
        host.Show();
        var origin = new HuntRoutePoint(1876.21m, -2172.55m, canvas.Floor);
        var north = origin with { X = origin.X + 10 };
        var east = origin with { Y = origin.Y - 10 };
        var south = origin with { X = origin.X - 10 };
        canvas.Center(origin, null);
        var center = new Point(canvas.Width / 2, canvas.Height / 2);
        var northPixel = new Point(center.X, center.Y - 70);
        var eastPixel = new Point(center.X + 70, center.Y);
        var southPixel = new Point(center.X, center.Y + 70);
        Check(Project(north) == northPixel && Project(east) == eastPixel && Project(south) == southPixel,
            "游戏 X 减小时正南朝下，X 增大时正北朝上，Y 减小时正东朝右。");
        Check(Pick(northPixel) == north && Pick(eastPixel) == east && Pick(southPixel) == south,
            "鼠标从北、东、南三个方向取点时返回正确的世界坐标。");

        var northArea = new RadarBounds((float)north.X - 3, (float)north.Y - 3, (float)north.X + 3, (float)north.Y + 3);
        canvas.Terrain = new(1, new(northArea, 0), northArea, [northArea], []);
        canvas.Scene = new(1, [], [new(east with { X = east.X - 3 }, east with { X = east.X + 3 })], [], [], false);
        using var frame = new Bitmap(canvas.Width, canvas.Height);
        canvas.DrawToBitmap(frame, canvas.ClientRectangle);
        Check(frame.GetPixel(northPixel.X, northPixel.Y).ToArgb() == Color.FromArgb(34, 66, 72).ToArgb() &&
            frame.GetPixel(eastPixel.X, eastPixel.Y).ToArgb() == Color.FromArgb(90, 51, 31).ToArgb(),
            "地形总览的色块与碰撞线也按同一方位绘制。");

        var cursor = new Point(center.X + 105, center.Y - 63);
        var beforeZoom = Pick(cursor);
        typeof(NavigationRadarCanvas).GetMethod("OnMouseWheel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(canvas, [new MouseEventArgs(MouseButtons.None, 0, cursor.X, cursor.Y, 240)]);
        Check(Pick(cursor) == beforeZoom, "滚轮缩放时鼠标下的世界位置保持固定。");

        canvas.Center(origin, null);
        var end = new Point(center.X + 70, center.Y + 35);
        SendMessage(canvas.Handle, 0x0201, 1, (center.Y << 16) | center.X);
        SendMessage(canvas.Handle, 0x0200, 1, (end.Y << 16) | end.X);
        SendMessage(canvas.Handle, 0x0202, 0, (end.Y << 16) | end.X);
        Check(Project(origin) == end && Pick(center) == origin with { X = origin.X + 5, Y = origin.Y + 10 },
            "画布沿拖动方向移动，拖完后仍能准确取点。");

        var goal = origin with { X = origin.X + 120, Y = origin.Y - 135 };
        canvas.Center(origin, goal);
        Check(canvas.ClientRectangle.Contains(Point.Round(Project(origin))) && canvas.ClientRectangle.Contains(Point.Round(Project(goal))),
            "长方形画布按上北右东的轴向同时容纳角色和目标。");
        var extent = new RadarBounds(1600, -2230, 2200, -2110);
        canvas.FitTerrain(extent);
        Check(canvas.VisibleTerrain.Bounds.Contains(extent), "全图适配按世界 X 计算画布高度、按世界 Y 计算宽度。");
        host.Close();

        PointF Project(HuntRoutePoint point) => (PointF)typeof(NavigationRadarCanvas).GetMethod("Project",
            BindingFlags.Instance | BindingFlags.NonPublic, [typeof(HuntRoutePoint)])!.Invoke(canvas, [point])!;

        HuntRoutePoint? Pick(Point point)
        {
            HuntRoutePoint? picked = null;
            void Record(HuntRoutePoint value) => picked = value;
            canvas.PointPicked += Record;
            Click(canvas, point);
            canvas.PointPicked -= Record;
            return picked;
        }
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
        Check(canvas.VisibleTerrain.Bounds.MaxY > initial.Bounds.MaxY && ReferenceEquals(canvas.Terrain, initialTerrain),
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
        Wait(() => requests[^1].Bounds.OverviewStep > 0 && requests[^1].Bounds.Contains(canvas.VisibleTerrain.Bounds));
        Check(canvas.Scene is not null && scan.Enabled, "缩小到全图仍保留碰撞和可走区域并请求远景。");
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

    public static void ReturningToLoadedAreaReusesLayers()
    {
        var position = new RoutePosition(1, new(-410.34m, -2644.82m, 96.22m), DateTimeOffset.UtcNow);
        var extent = new RadarBounds(-12000, -9000, 10000, 11000);
        var sceneReads = 0;
        var terrainReads = 0;
        using var radar = new NavigationRadarForm(new CloudNavigationRadarStore(71139, []),
            _ => Task.FromResult(position), (_, origin, _, _, _, _, _) =>
            {
                sceneReads++;
                return Task.FromResult(new RadarScene(origin.MapId, [], [], [], [], false));
            }, null, "fixture", new(), RadarPreviewKind.HandDrawn, readTerrain: (map, view, _) =>
            {
                terrainReads++;
                return Task.FromResult(new RadarTerrainScene(map, view, extent, [extent], []));
            });
        radar.Show();
        var canvas = (NavigationRadarCanvas)radar.Controls.Find("navigationRadarCanvas", true).Single();
        Wait(() => canvas.Scene is not null && canvas.Terrain is not null);
        var scene = canvas.Scene;
        var terrain = canvas.Terrain;
        var original = canvas.VisibleTerrain;
        Pan(600);
        Wait(() => !ReferenceEquals(canvas.Scene, scene) && !ReferenceEquals(canvas.Terrain, terrain));
        Check(sceneReads == 2 && terrainReads == 2, "新区域各加载一次。");
        Pan(-600);
        Wait(() => canvas.Terrain?.Covers(original) == true &&
            (ReferenceEquals(canvas.Scene, scene) || sceneReads >= 3));
        Check(sceneReads == 2 && terrainReads == 2 && ReferenceEquals(canvas.Scene, scene) && ReferenceEquals(canvas.Terrain, terrain),
            "拖回已加载的区域时复用原有地形和碰撞图层，无需再读。");
        radar.Close();

        void Pan(int dx)
        {
            var x = canvas.Width / 2;
            var y = canvas.Height / 2;
            SendMessage(canvas.Handle, 0x0201, 1, (y << 16) | (x & 0xffff));
            SendMessage(canvas.Handle, 0x0200, 1, (y << 16) | ((x + dx) & 0xffff));
            SendMessage(canvas.Handle, 0x0202, 0, (y << 16) | ((x + dx) & 0xffff));
        }
    }

    public static void OverviewLayers()
    {
        var bounds = new RadarBounds(0, 0, 96, 96);
        var mesh = new DotRecast.Detour.DtNavMeshCreateParams
        {
            bmin = new(0, 0, 0), cs = 1, ch = 1, nvp = 4, polyCount = 2,
            verts = [0, 10, 0, 0, 10, 24, 24, 10, 24, 24, 10, 0,
                     0, 30, 0, 0, 30, 24, 24, 30, 24, 24, 30, 0],
            polys = [0, 1, 2, 3, 0, 0, 0, 0, 4, 5, 6, 7, 0, 0, 0, 0]
        };
        var walls = new TriangleGeometry();
        walls.AddVertex(new(2, 8, 0));
        walls.AddVertex(new(2, 12, 0));
        walls.AddVertex(new(2, 12, 8));
        walls.AddTriangle(0, 1, 2);
        var tile = RadarOverview.Sample(bounds, mesh, [new(new(0, 0, 9), new(3, 0, 9), new(0, 3, 9), Water: true)], walls, default);
        RadarPixel At(int level, int cell = 0)
        {
            var data = tile.ToArray();
            RadarOverview.ApplyFloor(data, (short)(level * 8));
            return (RadarPixel)data[cell];
        }
        Check(At(10).HasFlag(RadarPixel.Ground | RadarPixel.Wall | RadarPixel.Water) &&
            At(30).HasFlag(RadarPixel.Ground) && !At(30).HasFlag(RadarPixel.Wall) &&
            !At(20).HasFlag(RadarPixel.Ground) && !At(10, 12).HasFlag(RadarPixel.Ground),
            "总览保留可走区、水和碰撞，桥上下的楼层之间不能凭空生成地面。");

        using var canvas = new NavigationRadarCanvas { Size = new(640, 320), Floor = 10 };
        canvas.Center(new(0, 0, 10), null);
        canvas.FitTerrain(new(-1000, -1600, 1000, 1600));
        var wide = canvas.SceneBounds;
        Check(wide.OverviewStep > 0 && !new RadarSceneView(0, 10, wide, []).Covers(new(0, 10, bounds, [])),
            "总览不能替代近景的完整可走高度数据。");
        canvas.Scene = new RadarScene(0, [], [], [], [], false)
        {
            Overview = new(wide, 8, 8, Enumerable.Repeat((byte)RadarPixel.Ground, 64).ToArray())
        };
        using var image = new Bitmap(canvas.Width, canvas.Height);
        canvas.DrawToBitmap(image, canvas.ClientRectangle);
        Check(image.GetPixel(280, 140).R >= 120, "远景仍显示灰色可走区域。");
        var detail = new RadarScene(0,
            [new(1, 1, [new(0, 0, 14), new(20, 0, 14), new(0, 20, 14)])], [], [], [], false);
        Check(SubmitWalk(new(0, new(0, 0, 10), DateTimeOffset.UtcNow), detail, new(4, 4, 10), canvas.Scene).Z == 14,
            "在远景选点时重新查询精细地面，不能使用缩略图或当前楼层猜测高度。");
        if (Environment.GetEnvironmentVariable("WOW_RADAR_BUNDLE") is { } bundle) CheckMap(bundle);

        static void CheckMap(string directory)
        {
            using var temp = new TemporaryRadarDirectory();
            using var archive = BundledNavigationArchive.Open(directory);
            using var cache = new NavigationMeshCache(temp.Path, requireStorage: true);
            var source = new WowMapGeometry(archive, 0);
            var here = new RoutePosition(0, new(-5801.77m, 83.69m, 362.67m), DateTimeOffset.UtcNow);
            var native = ClientGroundNavigation.Inspect(directory, here, here.Point.Z, null, [], default, cache);
            Check(native.Polygons.Any(p => RadarFloors.OnFloor(p, here.Point.Z)), "截图位置应有近景可走地面。");
            var x = (int)Math.Floor(((float)here.Point.X + WowMapGeometry.WorldOrigin) / 96);
            var z = (int)Math.Floor(((float)here.Point.Y + WowMapGeometry.WorldOrigin) / 96);
            var tile = cache.GetResident(NavigationMeshCache.Identity(archive), 0, x, z);
            Check(tile is not null, "截图位置的普通导航区块已生成。");
            RadarOverview.Prepare(cache, archive, source, 0, x, z, tile, default);
            RadarOverview.Complete(cache, archive, 0, default, [(x, z)]);
            Parallel.For(0, 32, _ => RadarOverview.Complete(cache, archive, 0, default, [(x, z)]));
            var stats = cache.Statistics;
            foreach (var radius in new[] { 600, 4000, 9000, 24000 })
            {
                var view = new RadarBounds(-5802 - radius, 84 - radius, -5802 + radius, 84 + radius);
                var image = RadarOverview.Read(cache, archive, 0, view, here.Point.Z, default)!;
                var px = (int)((image.Bounds.MaxY - (float)here.Point.Y) / view.OverviewStep);
                var py = (int)((image.Bounds.MaxX - (float)here.Point.X) / view.OverviewStep);
                Check(((RadarPixel)image.Pixels[py * image.Width + px]).HasFlag(RadarPixel.Ground),
                    $"截图位置在 {radius} 码总览中的可走地面与近景一致。");
            }
            Check(cache.Statistics == stats, "总览缩放不再创建或解码导航网格。");
            var folder = Path.Combine(cache.PreparedDirectory(archive, 0), "overview");
            var file = Path.Combine(folder, $"{x}_{z}.r1");
            var other = Path.Combine(folder, $"{x + 1}_{z}.r1");
            var old = File.ReadAllBytes(Path.Combine(folder, "radar-v1.pack"));
            void Reject()
            {
                try { RadarOverview.Complete(cache, archive, 0, default, [(x, z), (x + 1, z)]); }
                catch (InvalidDataException) { return; }
                throw new InvalidOperationException("合并时未拒绝错误区块。");
            }
            Reject();
            File.Copy(file, other);
            Reject();
            File.WriteAllBytes(other, [1, 2, 3]);
            Reject();
            Check(File.ReadAllBytes(Path.Combine(folder, "radar-v1.pack")).SequenceEqual(old),
                "缺块、坐标对调、截断均不能覆盖完整总览。");
            var packed = Path.Combine(folder, "radar-v1.pack");
            var wideView = new RadarBounds(-6402, -516, -5202, 684);
            byte[] Read(NavigationMeshCache owner, decimal floor) =>
                RadarOverview.Read(owner, archive, 0, wideView, floor, default)!.Pixels;
            using var second = new NavigationMeshCache(temp.Path, requireStorage: true);
            var normal = Read(cache, here.Point.Z);
            var upper = Read(second, here.Point.Z + 1000);
            Check(!normal.SequenceEqual(upper), "同一地图不同楼层的视图应能独立绘制。");
            Parallel.For(0, 40, i =>
            {
                var atPlayer = (i & 1) == 0;
                var pixels = Read(i % 3 == 0 ? second : cache, atPlayer ? here.Point.Z : here.Point.Z + 1000);
                Check(pixels.SequenceEqual(atPlayer ? normal : upper), "多账号并发读取不得改写共享的楼层或地形。");
            });
            void Replace(byte[] contents)
            {
                var tempFile = packed + ".new";
                File.WriteAllBytes(tempFile, contents);
                File.Move(tempFile, packed, true);
            }
            var alternate = old.ToArray();
            alternate[20] ^= (byte)RadarPixel.Water;
            System.Security.Cryptography.SHA256.HashData(alternate.AsSpan(12, alternate.Length - 44), alternate.AsSpan(alternate.Length - 32));
            Replace(alternate);
            Check(!Read(second, here.Point.Z).SequenceEqual(normal), "同长度文件被替换后必须刷新共享总览。");
            Replace(old);
            Check(Read(cache, here.Point.Z).SequenceEqual(normal), "替换后另一账号也须读取最新文件。");
            Replace(old[..^1]);
            try
            {
                _ = Read(cache, here.Point.Z);
                throw new InvalidOperationException("新文件截断时不能继续使用旧的共享总览。");
            }
            catch (InvalidDataException) { }
            File.Delete(packed);
            Check(RadarOverview.Read(cache, archive, 0, wideView, here.Point.Z, default) is null, "文件缺失必须使旧映射失效。");
            Replace(old);
            Check(Read(second, here.Point.Z).SequenceEqual(normal), "文件恢复后重新加载共享总览。");
            // Only the compact parent is available during a standalone child rebuild.
            File.Delete(file);
            File.Delete(other);
            RadarOverview.CopyInherited(cache, archive, 0, 2868, x, z, default);
            RadarOverview.Complete(cache, archive, 2868, default, [(x, z)]);
            var child = RadarOverview.Read(cache, archive, 2868, wideView, here.Point.Z, default)!;
            Check(child.Pixels.SequenceEqual(normal) && !File.Exists(file),
                "子地图应直接复用已打包的父地图雷达数据，且不能向父目录回写中间文件。");
            try
            {
                RadarOverview.CopyInherited(cache, archive, 0, 2868, x + 1, z, default);
                throw new InvalidOperationException("必须拒绝父地图雷达总览缺失的区块。");
            }
            catch (InvalidDataException) { }
            var damaged = old.ToArray();
            damaged[20] ^= 1;
            Replace(damaged);
            try
            {
                RadarOverview.CopyInherited(cache, archive, 0, 2868, x, z, default);
                throw new InvalidOperationException("必须拒绝父地图雷达总览校验失败的区块。");
            }
            catch (InvalidDataException) { }
            Replace(old);
            cache.Dispose();
            Check(Read(second, here.Point.Z).SequenceEqual(normal), "关闭一个账号不能使另一账号共享的地图失效。");
            second.Dispose();
            File.Delete(packed);
            if (Environment.GetEnvironmentVariable("WOW_RADAR_PREPARED") is { } prepared)
            {
                using var runtime = new NavigationMeshCache(prepared, preparedOnly: true);
                var interior = new RoutePosition(34, new(0, 0, 0), DateTimeOffset.UnixEpoch);
                var detail = ClientGroundNavigation.Inspect(directory, interior, 0, null, [], default, runtime,
                    new(-180, -180, 280, 220));
                var ground = detail.Polygons.OrderByDescending(p =>
                    (p.Boundary.Max(b => b.X) - p.Boundary.Min(b => b.X)) * (p.Boundary.Max(b => b.Y) - p.Boundary.Min(b => b.Y))).First();
                var zFloor = ground.Boundary.Average(p => p.Z);
                var before = runtime.Statistics;
                var wide = ClientGroundNavigation.Inspect(directory, interior, zFloor, null, [], default, runtime,
                    new(-1200, -1200, 1200, 1200));
                Check(wide.Overview is { } view && view.Pixels.Any(p => ((RadarPixel)p).HasFlag(RadarPixel.Ground)) &&
                    runtime.Statistics == before && before.Builds == 0, "完整预制地图的近景和远景必须直接复用同一地图数据。");
                if (runtime.IsPrepared(archive, 0))
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    foreach (var span in new[] { 448, 449, 896, 897, 1200, 40000, 897, 896 })
                    {
                        var area = new RadarBounds(-5802 - span * .2f, 84 - span * .5f, -5802 + span * .2f, 84 + span * .5f);
                        var seen = ClientGroundNavigation.Inspect(directory, here, here.Point.Z, null, [], default, runtime, area);
                        if (area.CanScanScene)
                            Check(RadarFloors.At(seen, here.Point).Length > 0 && seen.Overview is null, "近景地面数据缺失。");
                        else
                        {
                            var image = seen.Overview!;
                            var px = (int)((image.Bounds.MaxY - (float)here.Point.Y) / area.OverviewStep);
                            var py = (int)((image.Bounds.MaxX - (float)here.Point.X) / area.OverviewStep);
                            Check(((RadarPixel)image.Pixels[py * image.Width + px]).HasFlag(RadarPixel.Ground), "全图总览缺少角色处灰色地面。");
                        }
                        Console.WriteLine($"Radar map 0, {span} yd, {watch.ElapsedMilliseconds} ms, builds={runtime.Statistics.Builds}");
                        watch.Restart();
                    }
                    Check(runtime.Statistics.Builds == 0, "跨越远近景边界不可触发静态网格重建。");
                }
            }
        }
    }

    public static void RadarViewsSurviveClosingAndRestart()
    {
        using var directory = new TemporaryRadarDirectory();
        var marker = Path.Combine(directory.Path, ".build.info");
        File.WriteAllText(marker, "fixture build 1");
        var file = Path.Combine(directory.Path, "radar-cache.json");
        var shared = new RadarViewportCache(file);
        var first = new HuntRoutePoint(-410.34m, -2644.82m, 96.223m);
        var second = new HuntRoutePoint(-408m, -2646m, 96.224m);
        var triangle = new RadarTerrainTriangle(new(-410, -2640, 96), new(-409, -2642, 95), new(-407, -2644, 97));
        var wall = new RadarWall(first, second);
        var extent = new RadarBounds(-12000, -9000, 10000, 11000);
        var sceneReads = 0;
        var terrainReads = 0;
        using (var radar = Open(first, shared))
        {
            WaitForLayers(radar);
            radar.Close();
        }
        using (var radar = Open(second, shared))
        {
            WaitForLayers(radar);
            Check(sceneReads == 1 && terrainReads == 1, "另一个账号打开同一区域时复用窗口关闭前的结果。");
            radar.Close();
        }

        var save = shared.SaveAsync();
        Wait(() => save.IsCompleted);
        save.GetAwaiter().GetResult();
        Check(File.Exists(file), "最近使用的视野写入本地缓存。");
        var restarted = new RadarViewportCache(file);
        using (var radar = Open(second, restarted))
        {
            var canvas = WaitForLayers(radar);
            Check(sceneReads == 1 && terrainReads == 1 && canvas.Terrain!.Triangles.SequenceEqual([triangle]) &&
                canvas.Scene!.Collision.SequenceEqual([wall]), "重启后直接还原底图顶点和碰撞线，无需重复计算。");
            var source = RadarSource.Open(directory.Path);
            var bounds = canvas.VisibleTerrain.Bounds;
            Check(restarted.FindScene(source, new(1, 96.22m, bounds, [new(first, second)])) is null &&
                restarted.FindScene(source, new(1, 97.22m, bounds, [])) is null &&
                restarted.FindTerrain(source, 0, canvas.VisibleTerrain) is null &&
                restarted.FindTerrain(source, 1, canvas.VisibleTerrain with { Step = 4 }) is null,
                "共享缓存按门口方案、楼层、地图和地形细节级别匹配。");
            File.WriteAllText(marker, "fixture build 2 replacement");
            Check(restarted.FindTerrain(RadarSource.Open(directory.Path), 1, canvas.VisibleTerrain) is null,
                "替换地图资源后，同一安装路径也不会命中旧视野。");
            radar.Close();
        }

        NavigationRadarForm Open(HuntRoutePoint point, RadarViewportCache cache)
        {
            var radar = new NavigationRadarForm(new CloudNavigationRadarStore(71139, []),
                _ => Task.FromResult(new RoutePosition(1, point, DateTimeOffset.UtcNow)), (_, origin, _, _, _, _, _) =>
                {
                    sceneReads++;
                    return Task.FromResult(new RadarScene(origin.MapId, [], [wall], [], [], false));
                }, null, directory.Path, new(), RadarPreviewKind.HandDrawn, readTerrain: (map, view, _) =>
                {
                    terrainReads++;
                    return Task.FromResult(new RadarTerrainScene(map, view, extent, [extent], [triangle]));
                }, viewportCache: cache) { ShowInTaskbar = false, Opacity = 0 };
            radar.Show();
            return radar;
        }

        static NavigationRadarCanvas WaitForLayers(NavigationRadarForm radar)
        {
            var canvas = (NavigationRadarCanvas)radar.Controls.Find("navigationRadarCanvas", true).Single();
            Wait(() => canvas.Scene is not null && canvas.Terrain is not null);
            return canvas;
        }
    }

    public static void RadarViewportCacheRespectsBudget()
    {
        var source = RadarSource.Open("fixture");
        var cache = new RadarViewportCache(byteLimit: 900);
        var first = Terrain(0);
        var second = Terrain(30);
        var third = Terrain(60);
        cache.Remember(source, first);
        cache.Remember(source, second);
        Check(cache.FindTerrain(source, first.MapId, first.View) == first, "命中后保留较常使用的区域。");
        cache.Remember(source, third);
        Check(cache.FindTerrain(source, second.MapId, second.View) is null &&
            cache.FindTerrain(source, first.MapId, first.View) == first && cache.FindTerrain(source, third.MapId, third.View) == third,
            "达到内存上限后淘汰最久没用的视野。");
        var large = Terrain(90) with { Triangles = new RadarTerrainTriangle[40] };
        cache.Remember(source, large);
        Check(cache.FindTerrain(source, large.MapId, large.View) is null && cache.FindTerrain(source, first.MapId, first.View) == first,
            "单份超出预算的视野不挤掉已缓存的小视野。");

        static RadarTerrainScene Terrain(float offset)
        {
            var bounds = new RadarBounds(offset, 0, offset + 20, 20);
            return new(1, new(bounds, 1), bounds, [bounds], [default]);
        }
    }

    private sealed class TemporaryRadarDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("wow-radar-cache-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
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
            canvas.VisibleTerrain != terrainView && floor.Value == 21 && ReferenceEquals(canvas.Route, route) &&
            canvas.RouteStart == capturedStart && label.Text.Contains($"{position.Point.X:F2}", StringComparison.Ordinal),
            "角色移动时视野跟随，复用附近地形、碰撞、楼层与预览路径。");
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
        Check(canvas.BuiltInWalls.Any(w => w.IsOnFloor(502.83m)) && !canvas.BuiltInWalls.Any(w => w.IsOnFloor(floor.Value)),
            "地图 0 的内置墙不写入本地编辑，也不显示在其他楼层。");

        live.Checked = false;
        Wait(() => active == 0);
        Publish(0, new(103, 104, 15));
        Check(canvas.Player != position.Point, "暂停时不消费后续位置。");
        live.Checked = true;
        Wait(() => active == 1 && canvas.Player == position.Point);
        var liveUnits = new RadarUnits(DateTimeOffset.UtcNow, [new(Guid.NewGuid(), 7, "wolf", position.Point)], [new(Guid.NewGuid(), position.Point, false, 8)]);
        samples.Writer.TryWrite(position with { CapturedAt = DateTimeOffset.UtcNow, RadarUnits = liveUnits });
        Wait(() => canvas.Monsters.Length == 1 && canvas.Players.Length == 1);
        samples.Writer.TryWrite(position with { CapturedAt = DateTimeOffset.UtcNow });
        Wait(() => canvas.Monsters.Length == 0 && canvas.Players.Length == 0);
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

    public static void TrackingReusesGroundRaster()
    {
        var start = new HuntRoutePoint(10, 20, 30);
        var turn = start with { X = 24 };
        var wall = new RadarWall(new(7, 10, 30), new(13, 10, 30));
        using var canvas = new NavigationRadarCanvas
        {
            Size = new(800, 400), Floor = 30, Player = start, Scene = new(1, [], [wall], [], [], false),
            ActiveRoute = new(Guid.NewGuid(), start, [turn], 0)
        };
        canvas.SetTracking(true, true);
        using var frame = new Bitmap(canvas.Width, canvas.Height);
        var key = typeof(NavigationRadarCanvas).GetField("_mapLayerKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
        canvas.DrawToBitmap(frame, canvas.ClientRectangle);
        var initial = key.GetValue(canvas);
        canvas.Player = start with { X = 12, Y = 17 };
        canvas.FollowPosition();
        canvas.DrawToBitmap(frame, canvas.ClientRectangle);
        Check(Equals(initial, key.GetValue(canvas)), "小幅跟随平移不重绘地形和碰撞。");
        Check(frame.GetPixel(400, 200).ToArgb() == Color.FromArgb(110, 198, 255).ToArgb() &&
            frame.GetPixel(449, 214).ToArgb() == Color.FromArgb(90, 51, 31).ToArgb() &&
            frame.GetPixel(379, 116).ToArgb() == Color.FromArgb(200, 159, 255).ToArgb(),
            "蓝点在中心，复用后墙和紫线终点按同一世界坐标移动。");
        canvas.FitTerrain(new(-800, -800, 800, 800));
        var overview = canvas.VisibleTerrain;
        canvas.Player = start;
        canvas.FollowPosition();
        Check(canvas.VisibleTerrain == overview, "主动查看全图时保留浏览视野。");
        canvas.LocatePlayer(start, null);
        canvas.DrawToBitmap(frame, canvas.ClientRectangle);
        Check(canvas.VisibleTerrain != overview && frame.GetPixel(400, 200).ToArgb() == Color.FromArgb(110, 198, 255).ToArgb(),
            "定位角色后恢复跟随。");
    }

    public static void RemainingRouteFollowsPlayer()
    {
        var start = new HuntRoutePoint(-1256.73m, 232.80m, 117);
        var samples = Channel.CreateUnbounded<RoutePosition?>();
        var areas = new List<RadarBounds>();
        using var radar = new NavigationRadarForm(new CloudNavigationRadarStore(71139, []),
            _ => throw new InvalidOperationException(), (_, origin, _, _, _, area, _) =>
            {
                areas.Add(area!.Value);
                return Task.FromResult(new RadarScene(origin.MapId, [], [], [], [], false));
            }, null, "fixture", new(), RadarPreviewKind.ClientMesh,
            setFreeStart: _ => { }, watchPosition: token => samples.Reader.ReadAllAsync(token));
        radar.Show();
        var canvas = (NavigationRadarCanvas)radar.Controls.Find("navigationRadarCanvas", true).Single();
        var project = typeof(NavigationRadarCanvas).GetMethod("Project", BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(HuntRoutePoint)])!;
        Publish(start, null);
        var normal = canvas.PickRadius;
        var bend = start with { X = start.X + 500 };
        var end = start with { Y = start.Y - 200 };
        var route = new RadarActiveRoute(Guid.NewGuid(), start, [bend, end], 0);
        Publish(start, route);
        Check(Centered() && Fits(bend) && Fits(end), "角色居中，最远拐点和终点都需留边。");
        Wait(() => areas.Count > 0 && canvas.Scene is not null);
        Check(!canvas.VisibleTerrain.Bounds.CanScanScene && areas[^1].Contains(canvas.VisibleTerrain.Bounds),
            "远距离全显时仍请求完整视野的碰撞和可走区域。");
        var center = (CheckBox)radar.Controls.Find("radarCenterPlayer", true).Single();
        var fit = (CheckBox)radar.Controls.Find("radarFitRoute", true).Single();
        var avoidance = (CheckBox)radar.Controls.Find("radarObstacleEnabled", true).Single();
        Check(avoidance.Visible && avoidance.Right <= avoidance.Parent!.ClientSize.Width &&
            (radar.DeviceDpi != 96 || UiText.Language != UiText.Chinese ||
                (avoidance.Top == fit.Top && avoidance.Left >= fit.Right)),
            $"Radar toolbar: fit={fit.Bounds}, avoidance={avoidance.Bounds}, width={fit.Parent!.ClientSize.Width}");
        Check(center.Checked && fit.Checked, "两个开关默认开启。");
        var far = canvas.VisibleTerrain.Bounds.Width;
        var scans = areas.Count;
        Publish(start with { X = start.X + 3 }, route);
        Check(areas.Count == scans && areas[^1].Contains(canvas.SceneBounds), "小幅移动复用附近的碰撞数据。");
        var moved = start with { X = start.X + 100 };
        Publish(moved, route);
        Wait(() => canvas.VisibleTerrain.Bounds.Width < far * .95, "同一路段内随角色接近而放大。");
        Check(Centered() && Fits(bend) && Fits(end), "没有切换航点也要跟随。");
        radar.Height -= 130;
        Check(Centered() && Fits(bend) && Fits(end), "缩小窗口后仍能看全剩余路线。");
        Publish(start, route with { NextWaypoint = 1 });
        Wait(() => !Fits(bend) && canvas.VisibleTerrain.Bounds.Height < 510, "走过的远拐点不再影响缩放。");
        Check(Centered() && Fits(end), "只剩终点时仍保留边距。");
        var detour = start with { Y = start.Y + 1200 };
        Publish(start, new(Guid.NewGuid(), start, [detour, end], 0));
        Check(Centered() && Fits(detour) && Fits(end), "重算后两侧拐点立即完整显示。");
        center.Checked = false;
        Check(!Centered() && Fits(start) && Fits(detour) && Fits(end), "关闭居中后独立适配剩余紫线。");
        center.Checked = true;
        fit.Checked = false;
        Wait(() => Math.Abs(canvas.PickRadius - normal) < .001);
        Check(Centered() && !Fits(detour), "关闭全显后仍居中并恢复原比例。");
        typeof(NavigationRadarCanvas).GetMethod("OnMouseWheel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(canvas, [new MouseEventArgs(MouseButtons.None, 0, 10, 20, 120)]);
        var zoom = canvas.PickRadius;
        Check(Centered() && zoom < normal, "滚轮以角色为中心缩放。");
        fit.Checked = true;
        Check(Centered() && Fits(detour), "重新开启全显立即适配。");
        var anchor = new Point(canvas.Width / 2, canvas.Height / 2);
        var dragged = new Point(anchor.X + 85, anchor.Y - 42);
        var picked = false;
        canvas.PointPicked += _ => picked = true;
        SendMessage(canvas.Handle, 0x0201, 1, (anchor.Y << 16) | anchor.X);
        SendMessage(canvas.Handle, 0x0200, 1, (dragged.Y << 16) | dragged.X);
        SendMessage(canvas.Handle, 0x0202, 0, (dragged.Y << 16) | dragged.X);
        Check(Point.Round(Pixel(start)) == dragged && !picked && !center.Checked, "居中和紫线全显时也能左键拖图，松手不选点。");
        var manual = canvas.VisibleTerrain;
        Publish(moved, new(Guid.NewGuid(), moved, [end], 0));
        Check(!Centered() && canvas.VisibleTerrain == manual, "角色移动及紫线重算都不能抢回手动视野。");
        var locate = (Button)radar.Controls.Find("radarReadPosition", true).Single();
        locate.PerformClick();
        Wait(() => center.Checked && Centered());
        Publish(start, route);
        Check(Centered(), "点击定位后继续跟随角色。");
        Publish(moved, null);
        Wait(() => Math.Abs(canvas.PickRadius - zoom) < .001, "结束后恢复用户缩放比例。");
        Check(Centered(), "结束后仍跟随角色。");
        center.Checked = false;
        var free = canvas.VisibleTerrain;
        Publish(start, null);
        Check(canvas.VisibleTerrain == free, "关闭居中且没有路线时保留手动视野。");
        radar.Close();
        Wait(() => !radar.Visible);

        void Publish(HuntRoutePoint point, RadarActiveRoute? active)
        {
            samples.Writer.TryWrite(new(1, point, DateTimeOffset.UtcNow) { ActiveRoute = active });
            Wait(() => canvas.Player == point && canvas.ActiveRoute == active);
        }
        PointF Pixel(HuntRoutePoint p) => (PointF)project.Invoke(canvas, [p])!;
        bool Centered() => Pixel(canvas.Player!.Value) == new PointF(canvas.Width / 2f, canvas.Height / 2f);
        bool Fits(HuntRoutePoint p)
        {
            var pixel = Pixel(p);
            return Math.Abs(pixel.X - canvas.Width / 2f) <= canvas.Width * .41 &&
                Math.Abs(pixel.Y - canvas.Height / 2f) <= canvas.Height * .41;
        }
    }

    public static void LiveRouteReplacesPlannedPathWithoutErasingPreview()
    {
        var start = new HuntRoutePoint(-40, -50, 20);
        var samples = Channel.CreateUnbounded<RoutePosition?>();
        var store = new CloudNavigationRadarStore(71139, []);
        using var radar = new NavigationRadarForm(store, _ => Task.FromResult(new RoutePosition(1, start, DateTimeOffset.UtcNow)),
            null, null, "", new(), RadarPreviewKind.ClientMesh, watchPosition: token => samples.Reader.ReadAllAsync(token));
        radar.Show();
        var canvas = (NavigationRadarCanvas)radar.Controls.Find("navigationRadarCanvas", true).Single();
        var checkBox = (CheckBox)radar.Controls.Find("radarLivePosition", true).Single();
        samples.Writer.TryWrite(new(1, start, DateTimeOffset.UtcNow));
        Wait(() => canvas.Player == start);
        var preview = new HuntRoutePoint[] { new(-44, -54, 20) };
        canvas.Route = preview;
        canvas.RouteStart = start;
        var first = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var next = new HuntRoutePoint(-38, -42, 20);
        Publish(first, [next, new(-30, -34, 20)], 0);
        Wait(() => canvas.ActiveRoute?.Id == first, "雷达应画出后台已选用的路线。");
        using (var frame = new Bitmap(canvas.Width, canvas.Height))
        {
            canvas.DrawToBitmap(frame, canvas.ClientRectangle);
            var project = typeof(NavigationRadarCanvas).GetMethod("Project", BindingFlags.Instance | BindingFlags.NonPublic,
                [typeof(HuntRoutePoint)])!;
            var midpoint = Point.Round((PointF)project.Invoke(canvas, [new HuntRoutePoint(-39, -46, 20)])!);
            Check(frame.GetPixel(midpoint.X, midpoint.Y).ToArgb() == Color.FromArgb(200, 159, 255).ToArgb(),
                "活动路线应实际绘成紫线。");
        }
        var firstView = canvas.VisibleTerrain;
        Publish(first, [next, new(-30, -34, 20)], 1);
        Wait(() => canvas.ActiveRoute?.NextWaypoint == 1);
        Check(canvas.VisibleTerrain == firstView, "同一条路线推进时不应反复改变视野。");
        Publish(replacement, [new(140, 140, 20), new(180, 170, 20)], 0);
        Wait(() => canvas.ActiveRoute?.Id == replacement);
        Check(ReferenceEquals(canvas.Route, preview) && canvas.RouteStart == start,
            "实时路线替换时保留独立的手动预览。");
        samples.Writer.TryWrite(new(1, start, DateTimeOffset.UtcNow));
        Wait(() => canvas.ActiveRoute is null);
        Publish(replacement, [next], 0);
        Wait(() => canvas.ActiveRoute is not null);
        checkBox.Checked = false;
        Wait(() => canvas.ActiveRoute is null);
        checkBox.Checked = true;
        Publish(replacement, [next], 0);
        Wait(() => canvas.ActiveRoute is not null);
        samples.Writer.TryWrite(new(0, new(100, 100, 15), DateTimeOffset.UtcNow));
        Wait(() => canvas.ActiveRoute is null && canvas.Player?.Z == 15);
        radar.Close();
        Wait(() => !radar.Visible);

        void Publish(Guid id, HuntRoutePoint[] waypoints, int nextWaypoint) =>
            samples.Writer.TryWrite(JsonSerializer.SerializeToElement(new
            {
                MapId = 1, Point = start, CapturedAt = DateTimeOffset.UtcNow,
                ActiveRoute = new { Id = id, Start = start, Waypoints = waypoints, NextWaypoint = nextWaypoint }
            }).Deserialize<RoutePosition>());
    }

    public static void NavigationLabelsAreLocalized()
    {
        var previousLanguage = UiText.Language;
        var previousContext = SynchronizationContext.Current;
        try
        {
            foreach (var (language, walk, preview, door, target) in new[]
            {
                (UiText.Chinese, "走过去", "客户端路线预览", "标记门口", "填入寻路目标"),
                (UiText.English, "Walk there", "Client Route Preview", "Mark Doorway", "Set Navigation Target")
            })
            {
                UiText.Language = language;
                var enabled = language == UiText.English;
                bool? updated = null;
                using var radar = new NavigationRadarForm(new CloudNavigationRadarStore(71139, []),
                    _ => throw new InvalidOperationException("Unexpected position read."),
                    null, null, "fixture", new() { Enabled = enabled }, RadarPreviewKind.ClientMesh, setDestination: _ => { },
                    navigate: (_, _, _) => Task.CompletedTask, setObstacleEnabled: value => updated = value);
                var avoidance = (CheckBox)radar.Controls.Find("radarObstacleEnabled", true).Single();
                var fit = radar.Controls.Find("radarFitRoute", true).Single();
                var actions = fit.Parent!.Controls;
                Check(actions.IndexOf(avoidance) == actions.IndexOf(fit) + 1 &&
                    avoidance.Text == (language == UiText.Chinese ? "启用绕障" : "Enable Obstacle Avoidance") &&
                    avoidance.Checked == enabled && updated is null, "雷达绕障紧跟紫线全显并读取账号开关。");
                avoidance.Checked = !enabled;
                Check(updated == !enabled, "雷达绕障同步账号开关。");
                Check(radar.Controls.Find("radarWalk", true).Single().Text == walk, "雷达走路按钮使用简明文案。");
                Check(radar.Controls.Find("radarCenterPlayer", true).Single().Text == (language == UiText.Chinese ? "角色居中" : "Center on Player") &&
                    radar.Controls.Find("radarFitRoute", true).Single().Text == (language == UiText.Chinese ? "紫线全显" : "Fit Active Route"),
                    "雷达跟随选项提供中英文文案。");
                Check(radar.Controls.Find("radarApplyGoal", true).Single().Text == target, "填入目标操作使用简明文案。");
                var items = ComboItems(radar).ToArray();
                Check(items.Contains(preview) && items.Contains(door), "雷达下拉列表使用简明文案。");
            }
        }
        finally
        {
            UiText.Language = previousLanguage;
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        static IEnumerable<string> ComboItems(Control parent) => parent.Controls.Cast<Control>().SelectMany(control =>
            control is ComboBox combo ? combo.Items.Cast<string>() : ComboItems(control));
    }

    public static void ArrivalLimits()
    {
        var target = new HuntRoutePoint(0, 0, 0);
        var request = new CoordinateNavigationRequest("fixture", target, true);
        var auction = request with { Auctioneer = true };
        Check(request.Arrival.MaxHeight is null && auction.Arrival == RouteArrival.Auctioneer,
            "Coordinate and auction arrivals must use their own rules.");
        var relaxed = request.Arrival with { Radius = 4 };
        Check(relaxed.Contains(new(0, 0, 3), target) && !auction.Arrival.Contains(new(0, 0, 3), target) &&
            !RouteArrival.FlightMaster.Contains(new(0, 0, 3), target), "Independent coordinate height policy.");
        bool Radar(HuntRoutePoint p) => request.Arrival.Contains(p, target);
        bool Auction(HuntRoutePoint p) => auction.Arrival.Contains(p, target);
        bool Station(HuntRoutePoint p) => RouteArrival.FlightMaster.Contains(p, target);
        Check(Radar(new(0, 0, .85m)) && !Radar(new(.7m, 0, .5m)), "普通坐标按三维 0.85 码验收。");
        Check(Station(new(2.75m, 0, 0)) && !Station(new(2.76m, 0, 0)) && !Radar(new(2, 0, 0)),
            "飞行管理员半径独立于坐标目标。");
        Check(Auction(new(6, 0, 0)) && !Auction(new(6.01m, 0, 0)) && !Station(new(6, 0, 0)),
            "拍卖师半径独立于飞行管理员。");
        Check(Station(new(0, 0, 2.5m)) && Auction(new(0, 0, 2.5m)) &&
            !Station(new(0, 0, 2.51m)) && !Auction(new(0, 0, 2.51m)), "NPC 同层高度边界。");
    }

    public static void DetailSurface()
    {
        var lower = new RadarPolygon(1, 1, [new(0, 0, 10), new(8, 0, 10), new(8, 8, 10), new(0, 8, 10)])
        {
            Samples = [new(4, 4, 8)],
            Triangles = [0, 1, 4, 1, 2, 4, 2, 3, 4, 3, 0, 4]
        };
        var upper = new RadarPolygon(2, 2, [new(0, 0, 15), new(16, 0, 15), new(0, 16, 15)]);
        var scene = new RadarScene(1, [lower, upper], [], [], [], false);
        Check(RadarFloors.At(scene, new(4, 4, 15)).SequenceEqual([8m, 15m]), "内凹地面与上层应分别保留");
        Check(RadarFloors.At(scene, new(6, 4, 8)).SequenceEqual([9m, 15m]), "内部采样点与边界之间应插值");
        using var temp = new TemporaryRadarDirectory();
        var file = Path.Combine(temp.Path, "detail.json");
        var cache = new RadarViewportCache(file);
        var source = RadarSource.Open(temp.Path);
        var view = new RadarSceneView(1, 10, new(0, 0, 8, 8), []);
        cache.Remember(source, view, scene);
        var save = cache.SaveAsync();
        Wait(() => save.IsCompleted);
        save.GetAwaiter().GetResult();
        var restored = new RadarViewportCache(file);
        var restore = restored.RestoreAsync();
        Wait(() => restore.IsCompleted);
        restore.GetAwaiter().GetResult();
        Check(RadarFloors.At(restored.FindScene(source, view)?.Scene, new(4, 4, 10)).SequenceEqual([8m, 15m]),
            "重启后保留详细地面");
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        legacy[0]!["Scene"]!.AsObject().Remove("HasDetailMesh");
        File.WriteAllText(file, legacy.ToJsonString());
        var oldCache = new RadarViewportCache(file);
        var load = oldCache.RestoreAsync();
        Wait(() => load.IsCompleted);
        load.GetAwaiter().GetResult();
        Check(oldCache.FindScene(source, view) is null, "旧视野没有详细地面标记，应重新扫描");
        Check(SubmitWalk(new(1, new(0, 0, 10), DateTimeOffset.UtcNow),
            scene with { Polygons = [lower] }, new(4, 4, 10)).Z == 8, "走路请求使用内部采样高度");
        if (Environment.GetEnvironmentVariable("WOW_SLOPE_MAP") is { } map)
        {
            var origin = new RoutePosition(1, new(-4482.99m, 233.95m, 48.34m), DateTimeOffset.UtcNow);
            var click = new HuntRoutePoint(-4471.01m, 306.28m, 48.34m);
            var local = ClientGroundNavigation.Inspect(map, origin, click.Z, null, [], default);
            var goal = SubmitWalk(origin, local, click);
            var mesh = new NavigationMeshCache(Path.Combine(temp.Path, "mesh"));
            var preview = Wow.Infrastructure.Vmm.DmaHuntNavigation.PreviewRadar(map, origin, goal,
                new(1, 71427, [], []), new(), mesh, Wow.Core.Diagnostics.NoOpAppLogger.Instance, default);
            using var navigation = new Wow.Infrastructure.Vmm.DmaHuntNavigation(() => map, null, new(), mesh,
                Wow.Core.Diagnostics.NoOpAppLogger.Instance);
            var arrival = RouteArrival.Coordinate(false);
            var route = navigation.PlanTravelLeg(origin, goal, arrival.Radius, default);
            Console.WriteLine($"Mojache goal={goal.Z} end={route?.Waypoints.Last().Z} length={route?.Length}");
            Check(preview.Reached && arrival.Contains(preview.Route.Last(), goal), "莫沙彻预览无法到达");
            Check(route is not null && arrival.Contains(route.Waypoints.Last(), goal), "莫沙彻绕行终点未通过普通坐标验收");
        }
    }

    public static void WalkOnSlope()
    {
        var start = new RoutePosition(0, new(-9415.188m, 24.07376m, 58.28784m), DateTimeOffset.UtcNow);
        var directory = Environment.GetEnvironmentVariable("WOW_SLOPE_MAP");
        var scene = directory is null ? new RadarScene(0, [
            new(1, 1, [new(-9420, 15, 58), new(-9400, 15, 60), new(-9420, 35, 58)])
        ], [], [], [], false) : ClientGroundNavigation.Inspect(directory, start, 57.61m, null, [], default);
        foreach (var point in new HuntRoutePoint[] { new(-9412.387m, 21.888m, 57.61m), new(-9409.895m, 19.463m, 57.61m) })
        {
            var height = RadarFloors.At(scene, point).Single();
            var goal = SubmitWalk(start, scene, point);
            if (directory != null)
            {
                var end = ClientGroundNavigation.Plan(directory, start, goal, default).Waypoints[^1];
                Console.WriteLine($"click={point} height={height} end={end}");
                Check(PathRecordingBuffer.Distance(end, goal) <= .85, "终点超出走路容差");
            }
            Check(goal == point with { Z = height }, $"点击处地面 {height}，走路目标 {goal.Z}");
        }
    }

    private static HuntRoutePoint SubmitWalk(RoutePosition start, RadarScene scene, HuntRoutePoint point, RadarScene? shown = null)
    {
        CoordinateNavigationRequest? submitted = null;
        using var radar = new NavigationRadarForm(new CloudNavigationRadarStore(71427, []), _ => Task.FromResult(start),
            (_, _, _, _, _, _, _) => Task.FromResult(scene), null, "fixture", new(), RadarPreviewKind.ClientMesh,
            navigate: (request, _, _) => { submitted = request; return Task.CompletedTask; })
            { ShowInTaskbar = false, Opacity = 0 };
        radar.Show();
        var canvas = (NavigationRadarCanvas)radar.Controls.Find("navigationRadarCanvas", true).Single();
        var walk = (Button)radar.Controls.Find("radarWalk", true).Single();
        Wait(() => canvas.Player.HasValue);
        canvas.Scene = shown ?? scene;
        var pick = typeof(NavigationRadarForm).GetMethod("PickAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((Task)pick.Invoke(radar, [point, CancellationToken.None])!).GetAwaiter().GetResult();
        walk.PerformClick();
        Wait(() => submitted != null && walk.Enabled);
        return submitted!.Destination;
    }

    public static void WalkUsesConfigurableDistanceLimit()
    {
        var start = new RoutePosition(1, new(-40, -50, 20), DateTimeOffset.UtcNow);
        var destination = start.Point with { X = 2_360, Y = 3_150, Z = 30 };
        var previewed = false;
        CoordinateNavigationRequest? submitted = null;
        var acceptedWalks = 0;
        using var radar = new NavigationRadarForm(new CloudNavigationRadarStore(71139, []), _ => Task.FromResult(start),
            (_, position, _, goal, _, _, _) =>
            {
                if (goal == destination) previewed = true;
                return Task.FromResult(new RadarScene(position.MapId, [], [], [], [], false));
            }, null, "fixture", new(), RadarPreviewKind.ClientMesh, target: destination,
            navigate: (request, _, _) =>
            {
                submitted = request;
                request.EnsureStart(start);
                acceptedWalks++;
                return Task.CompletedTask;
            }) { ShowInTaskbar = false, Opacity = 0 };
        radar.Show();
        var limit = Find<NumericUpDown>("radarWalkDistanceLimit");
        var walk = Find<Button>("radarWalk");
        var preview = Find<Button>("radarPreview");
        var status = Find<Label>("radarStatus");
        Wait(() => walk.Enabled && preview.Enabled);
        Check(limit is { Value: 30_000, Enabled: true, Visible: true }, "雷达走路默认 30000 码，可在窗口内调整。");
        walk.PerformClick();
        Wait(() => acceptedWalks == 1 && walk.Enabled);
        Check(submitted is { WalkDistanceLimit: 30_000 }, "默认上限应允许走到 4000 码外的目标。");

        limit.Value = 3_000;
        preview.PerformClick();
        Wait(() => previewed && walk.Enabled, "超过走路上限的目标仍可预览。");
        walk.PerformClick();
        Wait(() => submitted is { WalkDistanceLimit: 3_000 } && status.Text.Contains("超过走路上限", StringComparison.Ordinal));
        Check(acceptedWalks == 1, "超限目标应在走路前拒绝。");

        limit.Value = 4_000;
        walk.PerformClick();
        Wait(() => acceptedWalks == 2 && walk.Enabled);
        Check(walk.Text == "走过去", "走路完成后恢复同一按钮文案。");
        Check(submitted is { WalkDistanceLimit: 4_000 }, "调高上限后，平面距离恰好 4000 码的目标应能走过去。");

        T Find<T>(string name) where T : Control => (T)radar.Controls.Find(name, true).Single();
    }

    public static void WalkStopsAndRestoresLivePosition()
    {
        var start = new HuntRoutePoint(-40, -50, 20);
        var door = new RadarDoor(start with { Y = -52 }, start with { Y = -54 });
        var store = new CloudNavigationRadarStore(71139, [new(1, 71139, [], [door])]);
        var firstReadIsStopping = false;
        var allowReaderExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWalkerExit = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var cancellations = 0;
        var walks = 0;
        var readers = 0;
        var activeReaders = 0;
        var movingPoint = start with { Y = -51 };
        var bend = start with { X = -43, Y = -52 };
        HuntRoutePoint? destination = null;
        using var radar = new NavigationRadarForm(store, _ => throw new InvalidOperationException("Unexpected snapshot request."),
            null, null, "fixture", new(), RadarPreviewKind.ClientMesh, watchPosition: Watch, navigate: Navigate)
            { ShowInTaskbar = false, Opacity = 0 };
        radar.Show();
        var canvas = Find<NavigationRadarCanvas>("navigationRadarCanvas");
        var walk = Find<Button>("radarWalk");
        var status = Find<Label>("radarStatus");
        try
        {
            Wait(() => activeReaders == 1 && canvas.Player == start);
            Check(!walk.Enabled, "选择目标以前不会启动走路。");
            Click(canvas, new(canvas.Width / 2 + 35, canvas.Height / 2));
            Wait(() => walk.Enabled);
            destination = canvas.Goal;
            walk.PerformClick();
            Wait(() => firstReadIsStopping);
            Check(walks == 0 && activeReaders == 1, "实时读取退出之前不开始走路，也不抢设备。");
            Check(status.Text == "正在准备走路…", "等待实时读取退出时显示准备提示。");
            allowReaderExit.SetResult();

            Wait(() => walks == 1 && walk.Text == "停止走路" && canvas.Player == movingPoint);
            Check(canvas.RouteStart == start && canvas.Reached && canvas.Route.SequenceEqual([bend, destination!.Value]),
                "开始走路时显示寻路器生成的多航点路线。");
            Check(canvas.ActiveRoute is { } active && active.Waypoints.SequenceEqual(canvas.Route),
                "手动走路使用同一个活动路线图层。");
            Check(canvas.Enabled, "走路时仍能拖动地图。");
            var view = canvas.VisibleTerrain;
            var position = (canvas.Height / 2 << 16) | (canvas.Width / 2);
            SendMessage(canvas.Handle, 0x0201, 1, position);
            SendMessage(canvas.Handle, 0x0200, 1, position + 100);
            SendMessage(canvas.Handle, 0x0202, 0, position + 100);
            Check(canvas.VisibleTerrain != view && !Find<CheckBox>("radarCenterPlayer").Checked,
                "左键拖动改变视野并暂停角色居中。");
            Click(canvas, new(100, 100));
            Check(canvas.Goal == destination && canvas.ActiveRoute is not null && cancellations == 0,
                "走路时拖动和单击不改变目标或中断路线。");
            walk.PerformClick();
            Wait(() => cancellations == 1);
            Check(activeReaders == 0 && !walk.Enabled, "等待走路释放设备时保持实时读取暂停。");
            allowWalkerExit[0].SetResult();
            Wait(() => activeReaders == 1 && walk.Enabled && status.Text == "已停止。");
            Check(canvas.ActiveRoute is null, "手动停止同时清除活动路线。");

            walk.PerformClick();
            Wait(() => walks == 2);
            radar.Close();
            Wait(() => cancellations == 2, "关闭走路窗口时应取消移动。");
            Check(radar.Visible && activeReaders == 0, "窗口等走路任务退出后再关闭。");
            allowWalkerExit[1].SetResult();
            Wait(() => !radar.Visible);
            Check(readers == 2 && activeReaders == 0, "关闭时不重启实时读取。");
        }
        finally
        {
            allowReaderExit.TrySetResult();
            foreach (var completion in allowWalkerExit) completion.TrySetResult();
        }

        T Find<T>(string name) where T : Control => (T)radar.Controls.Find(name, true).Single();

        async IAsyncEnumerable<RoutePosition?> Watch([EnumeratorCancellation] CancellationToken token)
        {
            var sequence = ++readers;
            activeReaders++;
            try
            {
                yield return new(1, start, DateTimeOffset.UtcNow);
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                if (sequence == 1)
                {
                    firstReadIsStopping = true;
                    await allowReaderExit.Task;
                }
                activeReaders--;
            }
        }

        async Task Navigate(CoordinateNavigationRequest request, IProgress<CoordinateNavigationProgress> progress, CancellationToken token)
        {
            var sequence = walks++;
            Check(activeReaders == 0, $"开始第 {sequence + 1} 次走路前，实时读取应已退出。活动读取数 {activeReaders}。");
            Check(request.Walk && request.Destination == destination && request.ExpectedMapId == 1 &&
                request.RadarDoors?.SequenceEqual([WestDoor, door]) == true, "使用雷达目标、原地图和内置及本地门口进行 A* 走路。");
            var position = new RoutePosition(1, start, DateTimeOffset.UtcNow);
            request.EnsureStart(position);
            try
            {
                request.EnsureStart(position with { MapId = 0 });
                throw new Exception("角色换到其他地图时应阻止走路。");
            }
            catch (InvalidOperationException) { }
            using var registration = token.Register(() => cancellations++);
            progress.Report(new("路线已生成", Route: new(1, start, [bend, request.Destination], 10)));
            progress.Report(new("正在移动", CurrentPosition: new(1, movingPoint, DateTimeOffset.UtcNow)));
            await allowWalkerExit[sequence].Task;
            token.ThrowIfCancellationRequested();
        }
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
