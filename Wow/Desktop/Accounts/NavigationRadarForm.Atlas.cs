using System.Diagnostics;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Localization;
using Wow.Core.Radar;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarForm
{
    private bool _browsing;
    private bool _fitOverview;
    private readonly ComboBox _floorMode = new() { Name = "radarFloorMode", Width = 110, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _search = new() { Name = "radarSearch", Width = 180, PlaceholderText = "地名、NPC、ID 或 XYZ" };
    private readonly ComboBox _matches = new() { Name = "radarSearchResults", Width = 240, DropDownWidth = 440, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly System.Windows.Forms.Timer _changes = new() { Interval = 1500 };
    private readonly IAppLogger _log;
    private readonly string? _npcFile;
    private readonly CancellationTokenSource _atlasLifetime = new();
    private (uint Map, DateTime Stamp, long Size)? _loadedAtlas;
    private bool _readingAtlas;
    private int _hits, _loads, _terrainLoads, _canceled, _failures;
    private long _totalLoadMs;

    private readonly Button _refreshNpcs = Button("刷新附近 NPC", "radarRefreshNpcs");
    private readonly ComboBox _services = new()
    {
        Name = "radarServices", Width = 120, DropDownWidth = 170, MaxDropDownItems = 16,
        DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "选择服务并走过去"
    };

    internal sealed record ServiceChoice(string Label, HuntRoutePoint Point, RouteArrival? Arrival, RadarAtlas Atlas)
    {
        public override string ToString() => Label;
    }

    private void LoadServices()
    {
        while (_services.Items.Count > 1)
            _services.Items.RemoveAt(_services.Items.Count - 1);
        if (_position is not { } player || _canvas.Atlas is not { } atlas) return;
        foreach (var choice in ServiceChoices(player, atlas)) _services.Items.Add(choice);
    }

    internal static IEnumerable<ServiceChoice> ServiceChoices(RoutePosition player, RadarAtlas atlas)
    {
        var city = CityAt(player.MapId, player.Point);
        var choices = atlas.Marks
            .SelectMany(mark => mark.Services.Select(label => new ServiceChoice(label, mark.Point, mark.ServiceArrival, atlas)))
            .Concat(Mailboxes(player.MapId, atlas))
            .Where(choice => CityAt(player.MapId, choice.Point) == city &&
                (city != null || PathRecordingBuffer.Distance(player.Point, choice.Point) <= 350));
        foreach (var group in choices.GroupBy(choice => choice.Label).OrderBy(group => group.Key))
        {
            var nearby = group.DistinctBy(choice => choice.Point)
                .OrderBy(choice => PathRecordingBuffer.Distance(player.Point, choice.Point)).ToArray();
            for (var i = 0; i < nearby.Length; i++)
                yield return nearby.Length == 1 ? nearby[i] : nearby[i] with { Label = $"{group.Key}{i + 1}" };
        }
    }

    private static string? CityAt(uint mapId, HuntRoutePoint point)
    {
        var x = point.X;
        var y = point.Y;
        if (mapId == 0)
        {
            if (x is >= -9150 and <= -8100 && y is >= 200 and <= 1800) return "暴风城";
            if (x is >= -5300 and <= -4500 && y is >= -1550 and <= -700) return "铁炉堡";
            if (x is >= 1250 and <= 1750 && y is >= 100 and <= 600) return "幽暗城";
        }
        if (mapId == 1)
        {
            if (x is >= 1300 and <= 2250 && y is >= -4900 and <= -3900) return "奥格瑞玛";
            if (x is >= -1550 and <= -900 && y is >= -350 and <= 450) return "雷霆崖";
            if (x is >= 9400 and <= 10400 && y is >= 1850 and <= 2850) return "达纳苏斯";
        }
        return null;
    }

    private static IEnumerable<ServiceChoice> Mailboxes(uint mapId, RadarAtlas atlas)
    {
        using var reader = new StreamReader(typeof(NavigationRadarForm).Assembly.GetManifestResourceStream("RadarMailboxes.tsv")!);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            if (uint.Parse(fields[0]) != mapId) continue;
            yield return new("邮箱", new(Number(fields[1]), Number(fields[2]), Number(fields[3])), RouteArrival.Ground(1.15), atlas);
        }

        static decimal Number(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task WalkToServiceAsync()
    {
        if (_services.SelectedItem is not ServiceChoice choice) return;
        _services.SelectedIndex = 0;
        if (!_services.Enabled || _canvas.Atlas != choice.Atlas) return;
        _serviceArrival = choice.Arrival;
        if (CanScan) _previewMode.SelectedIndex = (int)RadarPreviewKind.ClientMesh;
        _target = choice.Point;
        InvalidatePreview();
        UpdateControls();
        await WalkOrStopAsync();
    }

    private Control AtlasBar(Func<CancellationToken, Task<CampNpcSaveResult>>? scan)
    {
        _refreshNpcs.Visible = scan is not null;
        if (scan is not null)
            _refreshNpcs.Click += async (_, _) => await RunAsync(async token =>
            {
                _status.Text = "正在刷新角色附近的 NPC…";
                var result = await scan(token);
                token.ThrowIfCancellationRequested();
                if (IsDisposed) return;
                _loadedAtlas = null;
                RefreshAtlas();
                _status.Text = $"附近 {result.Found} 个 NPC · 新增 {result.Added} · 更新 {result.Updated} · 已保留其他位置";
            }, pauseLive: true);
        var layers = Button("图层", "radarLayers");
        var menu = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = false };
        var groups = new (string, RadarLayer, string)[]
        {
            ("地形", RadarLayer.Ground, "可走区域"), ("地形", RadarLayer.Blocked, "障碍与陡坡"),
            ("地形", RadarLayer.Water, "水域"), ("地形", RadarLayer.Relief, "地形明暗"),
            ("地形", RadarLayer.Levels, "多层斜纹"), ("地形", RadarLayer.Caves, "下层通道轮廓"),
            ("地形", RadarLayer.Mesh, "网格边线"), ("地形", RadarLayer.Walls, "手绘墙"),
            ("地名", RadarLayer.Map, "地图名"), ("地名", RadarLayer.Region, "区域"), ("地名", RadarLayer.Town, "城镇和地点"),
            ("NPC", RadarLayer.Vendor, "商人"), ("NPC", RadarLayer.Repair, "修理"), ("NPC", RadarLayer.Auction, "拍卖"),
            ("NPC", RadarLayer.Flight, "飞行"), ("NPC", RadarLayer.Inn, "旅店"), ("NPC", RadarLayer.Bank, "银行"),
            ("NPC", RadarLayer.Trainer, "训练师"), ("NPC", RadarLayer.Quest, "任务"),
            ("NPC", RadarLayer.Npc, "普通 NPC"), ("NPC", RadarLayer.Creature, "其他生物参考点"),
            ("实时", RadarLayer.Player, "角色"), ("实时", RadarLayer.Monsters, "怪物"),
            ("实时", RadarLayer.Routes, "实际路线"), ("实时", RadarLayer.Preview, "预览路线")
        };
        foreach (var group in groups.GroupBy(g => g.Item1))
        {
            var parent = new ToolStripMenuItem(group.Key);
            menu.Items.Add(parent);
            foreach (var (_, flag, title) in group)
            {
                var item = new ToolStripMenuItem(title) { Checked = _canvas.Layers.HasFlag(flag), CheckOnClick = true };
                item.CheckedChanged += (_, _) =>
                {
                    _canvas.Layers = item.Checked ? _canvas.Layers | flag : _canvas.Layers & ~flag;
                    if (flag == RadarLayer.Routes) _canvas.FollowPosition();
                    _canvas.Invalidate();
                };
                parent.DropDownItems.Add(item);
            }
        }
        if (_npcFile is { } file)
        {
            menu.Items.Add(new ToolStripSeparator());
            AddOption("自动保存已发布的商人资料", RadarNpcCollector.PassiveOff(file), "passive");
            AddOption("持续空闲时补扫附近 NPC（共享）", RadarNpcCollector.IdleOff(file), "idle");
        }
        void AddOption(string title, string path, string setting)
        {
            var option = new ToolStripMenuItem(title) { Checked = !File.Exists(path) };
            option.Click += (_, _) =>
            {
                try
                {
                    if (option.Checked)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        File.WriteAllText(path, "1");
                    }
                    else File.Delete(path);
                    option.Checked = !File.Exists(path);
                    _log.Info("radar.npc.option", new Dictionary<string, object?> {
                        ["setting"] = setting, ["enabled"] = option.Checked });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _status.Text = ex.Message;
                    _log.Error("radar.npc.option_failed", ex);
                }
            };
            menu.Items.Add(option);
        }
        var browse = Button("浏览地图", "radarBrowse");
        var maps = new ContextMenuStrip();
        browse.Click += (_, _) =>
        {
            if (maps.Items.Count == 0)
                foreach (var (id, name) in RadarAtlas.MapNames())
                    maps.Items.Add($"{name}  ·  {id}", null, async (_, _) => await BrowseAsync(id, name));
            maps.Show(browse, 0, browse.Height);
        };
        layers.Click += (_, _) => menu.Show(layers, 0, layers.Height);
        _floorMode.Items.AddRange(["自动楼层", "多层叠加", "手动楼层"]);
        _floorMode.SelectedIndex = 0;
        _floorMode.SelectedIndexChanged += (_, _) =>
        {
            _canvas.Overlay = _floorMode.SelectedIndex == 1;
            _canvas.ManualUnitFloor = _floorMode.SelectedIndex == 2;
            if (_floorMode.SelectedIndex == 0 && _position is { } pos) FollowFloor(pos.Point);
            _canvas.Invalidate();
        };
        var search = Button("查找", "radarFind");
        search.Click += (_, _) => SearchAtlas();
        _search.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            SearchAtlas();
        };
        _matches.SelectionChangeCommitted += (_, _) => LocateMark();
        _changes.Tick += (_, _) => RefreshAtlas();
        Shown += (_, _) => _changes.Start();
        Disposed += (_, _) =>
        {
            if (_atlasLifetime.IsCancellationRequested) return;
            _changes.Dispose();
            _atlasLifetime.Cancel();
            _atlasLifetime.Dispose();
            maps.Dispose();
            menu.Dispose();
            _log.Info("radar.view.closed", new Dictionary<string, object?> {
                ["map"] = _map?.MapId, ["terrainLoads"] = _terrainLoads, ["cacheHits"] = _hits, ["sceneLoads"] = _loads,
                ["cancelled"] = _canceled, ["failures"] = _failures, ["totalLoadMs"] = _totalLoadMs });
        };
        var focus = new CheckBox { Name = "radarServiceFocus", Text = "只看拍卖和飞行", AutoSize = true };
        focus.CheckedChanged += (_, _) =>
        {
            _canvas.ServiceFocus = focus.Checked;
            if (focus.Checked) _canvas.FocusServices();
            _canvas.Invalidate();
        };
        return Row(browse, layers, _floorMode, _search, search, _matches, focus, _refreshNpcs);
    }

    internal async Task BrowseAsync(uint mapId, string name)
    {
        if (_operation is not null || HasChanges)
        {
            _status.Text = "请先完成操作并保存雷达地图。";
            return;
        }
        await RunAsync(_ =>
        {
            var next = BuiltInRadarWalls.Merge(_store.Load(mapId), true);
            _live.Checked = false;
            _browsing = true;
            _fitOverview = true;
            _map = _saved = next;
            _position = null;
            _target = _anchor = null;
            _serviceArrival = null;
            _history.Clear();
            _canvas.Player = null;
            _canvas.Terrain = null;
            _canvas.Scene = null;
            _sceneLoaded = null;
            _canvas.Atlas = null;
            _canvas.Monsters = [];
            _canvas.EnemyPlayers = [];
            _displayedUnits = null;
            _loadedAtlas = null;
            _matches.Items.Clear();
            _floorMode.SelectedIndex = 2;
            _tools.SelectedIndex = (int)Tool.Goal;
            InvalidatePreview();
            ClearSelection("浏览地图 · 定位角色可返回实时地图");
            Text = $"导航雷达 · {name}";
            _canvas.FitTerrain(new(-17000, -17000, 17000, 17000));
            RefreshAtlas();
            return Task.CompletedTask;
        }, pauseLive: true);
    }

    private void FitOverview(RadarTerrainScene terrain)
    {
        if (!_fitOverview || terrain.Extent.Width <= 0 || terrain.Extent.Height <= 0) return;
        _fitOverview = false;
        _canvas.FitTerrain(terrain.Extent);
    }

    private async void RefreshAtlas()
    {
        if (_readingAtlas || IsDisposed || !Visible || _map is not { } map) return;
        _readingAtlas = true;
        var watch = Stopwatch.StartNew();
        var token = _atlasLifetime.Token;
        try
        {
            var database = _npcFile is null ? null : new RadarNpcDatabase(_npcFile, _log);
            var file = database is null ? null : new FileInfo(database.FileName);
            if (file is { Exists: false }) file = new FileInfo(_npcFile!);
            var stamp = file?.Exists == true ? file.LastWriteTimeUtc : DateTime.MinValue;
            var key = (map.MapId, stamp, file?.Exists == true ? file.Length : 0);
            if (_loadedAtlas == key) return;
            var atlas = await Task.Run(() =>
            {
                var reference = RadarAtlas.Reference(map.MapId);
                token.ThrowIfCancellationRequested();
                if (file is null || !file.Exists) return reference;
                try { return reference.Merge(map.MapId, database!.Load(map.MapId), stamp); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
                {
                    _log.Error("radar.npc.read_failed", ex);
                    return reference;
                }
            }, token);
            if (token.IsCancellationRequested || _map?.MapId != map.MapId) return;
            _loadedAtlas = key;
            var initial = _canvas.Atlas is null;
            _canvas.Atlas = atlas;
            UpdateControls();
            if (!initial) _matches.Items.Clear();
            if (initial && _canvas.ServiceFocus) _canvas.FocusServices();
            _canvas.Invalidate();
            _log.Info("radar.atlas.loaded", new Dictionary<string, object?> {
                ["map"] = map.MapId, ["markers"] = atlas.Marks.Length, ["shared"] = atlas.Marks.Count(m => m.Observed.HasValue),
                ["elapsedMs"] = watch.ElapsedMilliseconds, ["fileBytes"] = key.Item3 });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _log.Error("radar.atlas.failed", ex); }
        finally { _readingAtlas = false; }
    }

    private void FollowFloor(HuntRoutePoint point)
    {
        if (_floorMode.SelectedIndex == 2 || HasChanges || _anchor.HasValue ||
            Math.Abs(point.Z - _floor.Value) < 1.65m) return;
        var previous = _floor.Value;
        _settingFloor = true;
        _floor.Value = Math.Clamp(decimal.Round(point.Z, 2), _floor.Minimum, _floor.Maximum);
        _settingFloor = false;
        _canvas.Floor = _floor.Value;
        QueueSceneRefresh();
        _log.Info("radar.floor.changed", new Dictionary<string, object?> {
            ["map"] = _map?.MapId, ["previous"] = previous, ["current"] = _floor.Value });
    }

    private void SearchAtlas()
    {
        var term = _search.Text.Trim();
        _matches.Items.Clear();
        if (term.Length == 0 || _canvas.Atlas is not { } atlas) return;
        var parts = term.Split([' ', ',', '，'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 && decimal.TryParse(parts[0], out var x) && decimal.TryParse(parts[1], out var y) &&
            decimal.TryParse(parts[2], out var z) && x is >= -18000 and <= 18000 && y is >= -18000 and <= 18000 &&
            z >= _floor.Minimum && z <= _floor.Maximum)
            _matches.Items.Add(new RadarMark(0, "坐标", new(x, y, z), RadarLayer.None));
        else if (term == atlas.MapName && _canvas.Terrain is { } terrain)
        {
            _canvas.FitTerrain(terrain.Extent);
            return;
        }
        else
        {
            var numeric = uint.TryParse(term, out var id);
            _matches.Items.AddRange(atlas.Marks.Where(m => numeric ? m.Entry == id :
                m.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || m.Role.Contains(term))
                .OrderByDescending(m => m.Observed.HasValue).ThenByDescending(m => m.Place ? m.Value : 0)
                .Take(200).Cast<object>().ToArray());
        }
        if (_matches.Items.Count == 0) { _status.Text = "当前地图没有匹配项。"; return; }
        _matches.SelectedIndex = 0;
        if (_matches.Items.Count == 1) LocateMark();
        else _matches.DroppedDown = true;
    }

    private void LocateMark()
    {
        if (_operation is not null || _matches.SelectedItem is not RadarMark mark) return;
        _fitOverview = false;
        _floorMode.SelectedIndex = 2;
        _floor.Value = Math.Clamp(mark.Point.Z, _floor.Minimum, _floor.Maximum);
        _canvas.Center(mark.Point, null);
        SetServiceTarget(mark);
        _target = !mark.Place || mark.Kind == RadarLayer.None ? mark.Point : null;
        InvalidatePreview();
        _status.Text = mark.ToString();
        UpdateControls();
    }

    private void SetServiceTarget(RadarMark mark)
    {
        _serviceArrival = mark.ServiceArrival;
        if (!mark.Place)
            _log.Info("radar.npc.selected", new Dictionary<string, object?> {
                ["map"] = _map?.MapId, ["entry"] = mark.Entry, ["name"] = mark.Name, ["services"] = mark.Kind.ToString(),
                ["x"] = mark.Point.X, ["y"] = mark.Point.Y, ["z"] = mark.Point.Z, ["observed"] = mark.Observed });
        if (!mark.Place && CanScan) _previewMode.SelectedIndex = (int)RadarPreviewKind.ClientMesh;
    }

    private void ChooseLevel(HuntRoutePoint point, decimal[] heights)
    {
        var menu = new ContextMenuStrip();
        foreach (var height in heights)
            menu.Items.Add($"目标 Z {height:F2}", null, (_, _) =>
            {
                _serviceArrival = null;
                _target = point with { Z = height };
                _floorMode.SelectedIndex = 2;
                _floor.Value = height;
                InvalidatePreview();
                UpdateControls();
                _status.Text = $"X {point.X:F2}  Y {point.Y:F2}  Z {height:F2}";
            });
        menu.Closed += (_, _) => { if (!IsDisposed && IsHandleCreated) BeginInvoke(menu.Dispose); };
        menu.Show(Cursor.Position);
    }
}
