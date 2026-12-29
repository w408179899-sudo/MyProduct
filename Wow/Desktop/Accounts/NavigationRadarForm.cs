using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Diagnostics;
using Wow.Core.Radar;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarForm : Form
{
    private readonly NavigationRadarCanvas _canvas = new();
    private readonly string _titlePrefix;
    private readonly bool _readOnlyMap;
    private readonly Label _accountState = new()
    {
        Name = "radarAccountState", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
        AutoEllipsis = true, Visible = false
    };

    internal void UpdateAccountState(string state)
    {
        if (IsDisposed || _accountState.Text == state) return;
        _accountState.Text = state;
        _accountState.Visible = state.Length > 0;
    }

    private readonly Label _status = new() { Name = "radarStatus", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly ComboBox _tools = new() { Name = "radarTool", DropDownStyle = ComboBoxStyle.DropDownList, Width = 155 };
    private readonly ComboBox _previewMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 138 };
    private readonly NumericUpDown _floor = new() { Name = "radarFloor", Minimum = -19999, Maximum = 19999, DecimalPlaces = 2, Increment = 1m, Width = 86 };
    private readonly Button _reload = Button(UiText.Get("定位角色"), "radarReadPosition");
    private readonly Button _record = Button(UiText.Get("记录脚下"), "radarRecordPosition");
    private readonly Button _scan = Button(UiText.Get("扫描客户端"), "radarInspectScene");
    private readonly Button _fullTerrain = Button(UiText.Get("全图"), "radarFullTerrain");
    private readonly Button _monsters = Button(UiText.Get("读取附近怪物"), "radarReadMonsters");
    private readonly Button _useCandidate = Button(UiText.Get("采用候选门"), "radarUseCandidate");
    private readonly Button _undo = Button(UiText.Get("撤销"), "radarUndo");
    private readonly Button _delete = Button(UiText.Get("删除选中"), "radarDelete");
    private readonly Button _preview = Button(UiText.Get("预览到目标"), "radarPreview");
    private readonly Button _applyGoal = Button(UiText.Get("填入寻路目标"), "radarApplyGoal");
    private readonly Button _save = Button(UiText.Get("保存雷达地图"), "radarSave", true);
    private readonly Button _cancel = Button(UiText.Get("取消读取"), "radarCancel");
    private readonly Button _walk = Button(UiText.Get("走过去"), "radarWalk", true);
    private readonly NumericUpDown _walkDistanceLimit = new()
    {
        Name = "radarWalkDistanceLimit", AccessibleName = UiText.Get("走路上限（码）"),
        Minimum = 1, Maximum = 100_000, Value = 30_000, Increment = 100, Width = 66
    };
    private readonly INavigationRadarStore _store;
    private ObstacleSettings _obstacle;
    private readonly CheckBox _avoidObstacles = new()
    {
        Name = "radarObstacleEnabled", Text = UiText.Get("启用绕障"), AutoSize = true, Anchor = AnchorStyles.Left
    };
    private readonly Func<CancellationToken, Task<RoutePosition>> _readPosition;
    private readonly Func<CancellationToken, Task<NearbyMonster[]>>? _readMonsters;
    private readonly InspectNavigationRadar? _inspect;
    private readonly ValidateRadarDoor? _validate;
    private readonly ReadRadarTerrain? _readTerrain;
    private readonly NavigateToCoordinate? _navigate;
    private readonly System.Windows.Forms.Timer _terrainRefresh = new() { Interval = 140 };
    private readonly Action<HuntRoutePoint>? _setDestination;
    private readonly NavigationMeshCache? _navigationCache;
    private readonly string _clientDirectory;
    private readonly RadarViewportCache _viewportCache;
    private readonly RadarSource _radarSource;
    private readonly Stack<NavigationRadarMap> _history = new();
    private readonly HandDrawnRadar _planner = new();
    private NavigationRadarMap? _map;
    private NavigationRadarMap? _saved;
    private RoutePosition? _position;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _terrainLoad;
    private (uint MapId, RadarTerrainView View)? _loadingTerrain;
    private HuntRoutePoint? _target;
    private RouteArrival? _serviceArrival;
    private HuntRoutePoint? _anchor;
    private RadarWall? _selectedWall;
    private RadarDoor? _selectedDoor;
    private RadarDoorCandidate? _selectedCandidate;
    private bool _settingFloor;
    private bool _closeAfterSave;
    private bool _walking;
    private bool _closeAfterWalk;

    public NavigationRadarForm(INavigationRadarStore store, Func<CancellationToken, Task<RoutePosition>> readPosition,
        InspectNavigationRadar? inspect, ValidateRadarDoor? validate, string clientDirectory, ObstacleSettings obstacle,
        RadarPreviewKind kind, HuntRoutePoint? target = null, Action<HuntRoutePoint>? setDestination = null,
        Func<CancellationToken, Task<NearbyMonster[]>>? readMonsters = null, Action<FreeHuntStart>? setFreeStart = null,
        ReadRadarTerrain? readTerrain = null, Func<CancellationToken, IAsyncEnumerable<RoutePosition?>>? watchPosition = null,
        RadarViewportCache? viewportCache = null, NavigateToCoordinate? navigate = null,
        string? npcFile = null, IAppLogger? logger = null, NavigationMeshCache? navigationCache = null,
        Func<CancellationToken, Task<CampNpcSaveResult>>? scanCampNpcs = null, Action<bool>? setObstacleEnabled = null,
        string? accountName = null, bool readOnlyMap = false)
    {
        _titlePrefix = accountName is null ? "" : accountName + " · ";
        _readOnlyMap = readOnlyMap;
        if (accountName is not null && setObstacleEnabled is null) _avoidObstacles.Visible = false;
        _navigationCache = navigationCache;
        _npcFile = npcFile;
        _log = logger ?? NoOpAppLogger.Instance;
        _store = store;
        _readPosition = readPosition;
        _watchPosition = watchPosition;
        _readMonsters = readMonsters;
        _inspect = inspect;
        _validate = validate;
        _readTerrain = readTerrain;
        _navigate = navigate;
        _clientDirectory = clientDirectory;
        _viewportCache = viewportCache ?? new();
        _radarSource = RadarSource.Open(clientDirectory);
        _obstacle = obstacle;
        _avoidObstacles.Checked = obstacle.Enabled;
        _avoidObstacles.CheckedChanged += (_, _) =>
        {
            _obstacle = _obstacle with { Enabled = _avoidObstacles.Checked };
            setObstacleEnabled?.Invoke(_obstacle.Enabled);
            InvalidatePreview();
            _status.Text = UiText.Get("配置已更新，点击保存账号设置。");
        };
        _target = target;
        _setDestination = setDestination;
        Name = "navigationRadarForm";
        Text = _titlePrefix + UiText.Get("导航雷达");
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        ClientSize = new Size(1120, 720);
        MinimumSize = new Size(870, 530);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(10), ColumnCount = 1, RowCount = 6 };
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.Percent, 100));
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.Absolute, 32));
        Controls.Add(root);
        _tools.Items.AddRange([UiText.Get("查看 / 选择"), UiText.Get("连续画绕障墙"), UiText.Get("给绕障墙留缺口"), UiText.Get("标记门口"), UiText.Get("选择目标")]);
        _tools.SelectedIndex = setFreeStart is not null || navigate is not null && kind == RadarPreviewKind.ClientMesh
            ? (int)Tool.Goal : (int)Tool.Select;
        _previewMode.Items.AddRange([UiText.Get("手绘绕障预览"), UiText.Get("客户端路线预览")]);
        _previewMode.SelectedIndex = (int)kind;
        _applyGoal.Visible = setDestination is not null || setFreeStart is not null;
        if (setFreeStart is not null) _applyGoal.Text = UiText.Get("设为打怪点");
        _monsters.Visible = readMonsters is not null;
        _fullTerrain.Visible = readTerrain is not null;
        var walkDistance = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Margin = Padding.Empty, Visible = navigate is not null
        };
        SettingsLayout.AddRowFields(walkDistance, Caption(UiText.Get("走路上限（码）")), _walkDistanceLimit);
        root.Controls.Add(Row(_reload, Caption(UiText.Get("楼层 Z")), _floor, _scan, _fullTerrain, _monsters, _tools, _record, _useCandidate, walkDistance), 0, 0);
        _live.Visible = watchPosition is not null;
        _walk.Visible = navigate is not null;
        var tracking = watchPosition is not null || navigate is not null;
        _centerPlayer.Visible = _fitRoute.Visible = tracking;
        _undo.MinimumSize = new Size(54, _undo.MinimumSize.Height);
        var actions = Row(_undo, _delete, _previewMode, _preview, _applyGoal, _save, _cancel, _live, _centerPlayer, _fitRoute, _avoidObstacles, _walk, _services);
        _services.Items.Add("常用服务");
        _services.SelectedIndex = 0;
        _services.DropDown += (_, _) => LoadServices();
        _services.SelectionChangeCommitted += async (_, _) => await WalkToServiceAsync();
        foreach (Control action in actions.Controls)
            action.Margin = new Padding(1, 3, 1, 3);
        root.Controls.Add(actions, 0, 1);
        if (tracking)
        {
            void Track() => _canvas.SetTracking(_centerPlayer.Checked, _fitRoute.Checked);
            _canvas.ManualPanStarted += () => _centerPlayer.Checked = false;
            _centerPlayer.CheckedChanged += (_, _) => Track();
            _fitRoute.CheckedChanged += (_, _) => Track();
            Track();
        }
        root.Controls.Add(AtlasBar(scanCampNpcs), 0, 2);
        root.Controls.Add(_canvas, 0, 3);
        root.Controls.Add(Caption(UiText.Get("灰 可走 · 棕 陡坡与碰撞 · 深色 未确认 · 蓝 水 · 青纹 多层 · 青边 地下 · 白圈 疑似出入口 · 橙线 墙 · 青线 门 · 黄线 预览") + UiText.Get(" · 红虚线 内置墙") +
            (watchPosition is null && navigate is null ? "" : "  ·  " + UiText.Get("紫线 正在行走"))), 0, 4);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.ColumnStyles.Add(new(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new(SizeType.Absolute, watchPosition is null ? 0 : 350));
        _accountState.Width = 200;
        footer.Controls.Add(_accountState, 0, 0);
        footer.Controls.Add(_status, 1, 0);
        if (watchPosition is not null) footer.Controls.Add(_livePosition, 2, 0);
        root.Controls.Add(footer, 0, 5);
        DesktopTheme.Apply(this);

        Shown += async (_, _) =>
        {
            await _viewportCache.RestoreAsync();
            if (IsDisposed || !Visible) return;
            if (_watchPosition is not null) StartLivePosition();
            else await RunAsync(token => LocateAsync(true, token));
        };
        _live.CheckedChanged += async (_, _) =>
        {
            if (!_live.Checked)
            {
                _livePosition.Text = UiText.Get("实时位置已暂停。");
                await StopLivePositionAsync();
            }
            StartLivePosition();
        };
        _reload.Click += async (_, _) =>
        {
            if (tracking) _centerPlayer.Checked = true;
            if (PublishedLivePosition() is { } position)
                await RunAsync(_ => { ApplyLocatedPosition(position, center: true); return Task.CompletedTask; });
            else await RunAsync(token => LocateAsync(true, token), pauseLive: true);
            if (_watchPosition is not null && !IsDisposed) _live.Checked = true;
        };
        _record.Click += async (_, _) =>
        {
            var livePosition = PublishedLivePosition();
            await RunAsync(async token =>
            {
                if (livePosition is null) await LocateAsync(false, token);
                if (_position is { } position) await PickAsync(position.Point, token);
            }, pauseLive: livePosition is null);
        };
        _scan.Click += (_, _) =>
        {
            if (CurrentSceneView() is { } visible) _viewportCache.ForgetScene(_radarSource, visible);
            _sceneLoaded = null;
            QueueTerrain();
            QueueSceneRefresh();
        };
        _fullTerrain.Click += (_, _) =>
        {
            if (_canvas.Terrain is { } terrain) _canvas.FitTerrain(terrain.Extent);
        };
        _canvas.ViewportChanged += () =>
        {
            QueueTerrain();
            QueueSceneRefresh();
        };
        _terrainRefresh.Tick += async (_, _) =>
        {
            _terrainRefresh.Stop();
            await LoadTerrainAsync();
        };
        _sceneRefresh.Tick += async (_, _) => await LoadSceneAsync();
        Disposed += (_, _) =>
        {
            _operation?.Cancel();
            _terrainRefresh.Dispose();
            _terrainLoad?.Cancel();
            _sceneRefresh.Dispose();
            _sceneLoad?.Cancel();
            _liveRead?.Cancel();
        };
        _monsters.Click += async (_, _) => await RunAsync(async token =>
        {
            _status.Text = UiText.Get("正在读取附近怪物…");
            var mapId = _map!.MapId;
            var units = _position?.MapId == mapId && _position.RadarUnits is { } cached &&
                DateTimeOffset.UtcNow - cached.CapturedAt < TimeSpan.FromSeconds(2) ? cached : null;
            if (units is null && !_live.Checked && _watchPosition is not null)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(8));
                await foreach (var sample in _watchPosition(limit.Token).WithCancellation(limit.Token))
                {
                    if (sample?.RadarUnits is not { } fresh) continue;
                    if (sample.MapId != mapId || IsDisposed) return;
                    ApplyLocatedPosition(sample, center: false);
                    units = fresh;
                    break;
                }
            }
            if (units is not null) DisplayRadarUnits(units);
            else
            {
                var nearby = await _readMonsters!(token);
                await LocateAsync(false, token);
                if (_map.MapId != mapId || IsDisposed) return;
                DisplayRadarUnits(null);
                _canvas.Monsters = nearby.Where(monster => monster.Position.HasValue).ToArray();
                _canvas.Invalidate();
            }
            _tools.SelectedIndex = (int)Tool.Goal;
            _status.Text = UiText.Format("已标出 {0} 个怪物。点击怪物标记可预览路线。", _canvas.Monsters.Length);
        }, pauseLive: true);
        _tools.SelectedIndexChanged += (_, _) => ClearSelection(ToolHint());
        _previewMode.SelectedIndexChanged += (_, _) => InvalidatePreview();
        _canvas.PointPicked += async point => await RunAsync(token => PickAsync(point, token));
        _canvas.ToolFinished += () => { if (_operation is null) ClearSelection(ToolHint()); };
        _floor.ValueChanged += (_, _) =>
        {
            if (_settingFloor) return;
            if (_floorMode.SelectedIndex == 0) _floorMode.SelectedIndex = 2;
            _canvas.Scene = null;
            ClearSelection(ToolHint());
            QueueSceneRefresh();
        };
        _useCandidate.Click += (_, _) =>
        {
            if (_selectedCandidate?.WalkablePassage is { } passage) AddDoor(passage);
        };
        _undo.Click += (_, _) =>
        {
            if (_history.TryPop(out var previous))
            {
                _map = previous;
                ClearSelection(UiText.Get("已撤销上一次修改。"));
                QueueSceneRefresh();
            }
        };
        _delete.Click += (_, _) => DeleteSelected();
        _preview.Click += async (_, _) => await RunAsync(PreviewAsync);
        _walk.Click += async (_, _) => await WalkOrStopAsync();
        _applyGoal.Click += (_, _) =>
        {
            if (_target is not { } point) return;
            if (setFreeStart is not null && _map is { } map)
            {
                setFreeStart(new(map.MapId, point));
                _status.Text = UiText.Get("已设为打怪点。");
                return;
            }
            _setDestination?.Invoke(point);
            _status.Text = UiText.Get("坐标已填入寻路页。");
        };
        _save.Click += async (_, _) => await RunAsync(SaveAsync);
        _cancel.Click += (_, _) =>
        {
            if (_walking) StopWalking();
            else _operation?.Cancel();
            if (_sceneRefresh.Enabled || _sceneLoad is { IsCancellationRequested: false })
            {
                StopSceneRefresh();
                _canvas.SceneStatus = UiText.Get("本次读取已取消。");
                UpdateTerrainControls();
            }
            if (!_terrainRefresh.Enabled && _terrainLoad is null) return;
            _terrainRefresh.Stop();
            _terrainLoad?.Cancel();
            _canvas.TerrainStatus = UiText.Get("本次读取已取消。");
            UpdateTerrainControls();
        };
        FormClosing += ConfirmClose;
        UpdateControls();
    }

    private Tool CurrentTool => (Tool)_tools.SelectedIndex;
    private bool HasChanges => _map is not null && _map != _saved;
    private bool CanScan => _inspect is not null && !string.IsNullOrWhiteSpace(_clientDirectory);

    private async Task LocateAsync(bool center, CancellationToken token)
    {
        _status.Text = UiText.Get("正在读取角色坐标…");
        var next = await _readPosition(token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed) return;
        ApplyLocatedPosition(next, center);
        _status.Text = UiText.Format("角色 X {0:F2}  Y {1:F2}  Z {2:F2}。{3}", next.Point.X, next.Point.Y, next.Point.Z, ToolHint());
    }

    private void ApplyLocatedPosition(RoutePosition next, bool center)
    {
        var browsing = _browsing;
        _browsing = _fitOverview = false;
        if (browsing) _floorMode.SelectedIndex = 0;
        if (browsing || _map?.MapId != next.MapId)
        {
            if (HasChanges) throw new InvalidOperationException(UiText.Get("角色已换地图，请先保存当前的雷达地图。"));
            if (_map is not null) { _target = null; _serviceArrival = null; }
            _map = _saved = BuiltInRadarWalls.Merge(_store.Load(next.MapId), true);
            _history.Clear();
            _canvas.Scene = null;
            _canvas.Terrain = null;
            _canvas.Monsters = [];
            _canvas.Players = [];
            _displayedUnits = null;
            _canvas.Atlas = null;
            _matches.Items.Clear();
            _loadedAtlas = null;
            RefreshAtlas();
            center = true;
        }
        _position = next;
        UpdatePlayerMarker(next.Point);
        if (center)
        {
            _settingFloor = true;
            var floor = Math.Clamp(decimal.Round(next.Point.Z, _floor.DecimalPlaces), _floor.Minimum, _floor.Maximum);
            if (_floor.Value != floor) _canvas.Scene = null;
            _floor.Value = floor;
            _settingFloor = false;
            _canvas.LocatePlayer(next.Point, _target);
            ClearSelection(ToolHint());
        }
        else _canvas.FollowPosition();
        InvalidatePreview();
        UpdateControls();
        Text = _titlePrefix + UiText.Format("导航雷达 · 地图 {0}", next.MapId);
    }

    private void QueueTerrain()
    {
        if (Disposing || IsDisposed || _readTerrain is null || _map is not { } map || _canvas.Width < 1 || _canvas.Height < 1)
            return;
        var visible = _canvas.VisibleTerrain;
        var terrain = _canvas.Terrain is { } shown && shown.MapId == map.MapId && shown.Covers(visible) ? shown
            : _viewportCache.FindTerrain(_radarSource, map.MapId, visible);
        if (terrain is not null)
        {
            _terrainRefresh.Stop();
            _terrainLoad?.Cancel();
            _canvas.Terrain = terrain;
            _canvas.TerrainStatus = TerrainStatus(terrain);
            FitOverview(terrain);
        }
        else
        {
            if (_terrainLoad is { IsCancellationRequested: false } &&
                _loadingTerrain is { } pending && pending.MapId == map.MapId && pending.View.Covers(visible)) return;
            _terrainLoad?.Cancel();
            // Repeated mouse moves keep the next terrain refresh scheduled.
            _terrainRefresh.Start();
            _canvas.TerrainStatus = UiText.Get("正在加载当前视野地形…");
        }
        UpdateTerrainControls();
    }

    private async Task LoadTerrainAsync()
    {
        if (_readTerrain is null || _map is not { } map || IsDisposed) return;
        using var request = new CancellationTokenSource();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var view = _canvas.VisibleTerrain.WithMargin();
        _loadingTerrain = (map.MapId, view);
        _terrainLoad = request;
        try
        {
            var terrain = await _readTerrain(map.MapId, view, request.Token);
            if (request.IsCancellationRequested || IsDisposed || _map?.MapId != terrain.MapId ||
                !terrain.Covers(_canvas.VisibleTerrain)) return;
            _viewportCache.Remember(_radarSource, terrain);
            if (_terrainLoads++ == 0 || watch.ElapsedMilliseconds >= 1000)
                _log.Info("radar.terrain.loaded", new Dictionary<string, object?> {
                    ["map"] = terrain.MapId, ["step"] = view.Step, ["triangles"] = terrain.Triangles.Length,
                    ["elapsedMs"] = watch.ElapsedMilliseconds });
            _canvas.Terrain = terrain;
            FitOverview(terrain);
            _canvas.TerrainStatus = TerrainStatus(terrain);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            _log.Error("radar.terrain.failed", error);
            if (!IsDisposed && !request.IsCancellationRequested)
                _canvas.TerrainStatus = UiText.Format("读取地形失败：{0}", UiText.Get(error.Message));
        }
        finally
        {
            if (ReferenceEquals(_terrainLoad, request))
            {
                _terrainLoad = null;
                _loadingTerrain = null;
                if (!IsDisposed) UpdateTerrainControls();
            }
        }
    }

    private static string TerrainStatus(RadarTerrainScene terrain) => terrain.View.IsOverview
        ? UiText.Get("地形总览 · 滚轮放大查看细节") : "";

    private async Task PreviewClientRouteAsync(CancellationToken token)
    {
        if (_position is not { } position || _map is null || !CanScan) return;
        _status.Text = UiText.Get("正在生成客户端路线…");
        var map = _map;
        var scene = _navigationCache is not null && _target is { } goal
            ? await Task.Run(() => DmaHuntNavigation.PreviewRadar(_clientDirectory, position, goal, map,
                _obstacle, _navigationCache, _log, token, serviceArrival: _serviceArrival), token)
            : await _inspect!(_clientDirectory, position, _floor.Value, _target, map.Doors, null, token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed) return;
        _canvas.RouteStart = position.Point;
        _canvas.Route = scene.Route;
        _canvas.Reached = scene.Reached;
        _status.Text = scene.Reached ? UiText.Get("客户端路线已生成。") :
            scene.Route.Length > 0 ? UiText.Get("当前扫描范围只找到部分路线，虚线到达可走边界。") :
                UiText.Get("未找到路线，请检查目标地面和楼层 Z。");
        UpdateControls();
    }

    private async Task PickAsync(HuntRoutePoint point, CancellationToken token)
    {
        if (_map is null) return;
        switch (CurrentTool)
        {
            case Tool.Select:
                Select(point);
                break;
            case Tool.DrawWall:
                if (_anchor is { } start && (start.X, start.Y) != (point.X, point.Y))
                    Apply(_map with { Walls = [.. _map.Walls, new(start, point)] });
                _anchor = point;
                _status.Text = UiText.Get("继续左键画下一段，右键结束这条墙。");
                break;
            case Tool.Gap:
                PickGap(point);
                break;
            case Tool.MarkDoor:
                if (_anchor is not { } outside)
                {
                    _anchor = point;
                    _status.Text = UiText.Get("已记录门外端。请在门内空地选择另一端。");
                    break;
                }
                if (!CanScan || _validate is null) throw new InvalidOperationException(UiText.Get("请在全局设置中选择客户端目录后标记门口。"));
                _status.Text = UiText.Get("正在验证门口两端的地面、落差和碰撞…");
                var passage = await _validate(_clientDirectory, _map.MapId, new(outside, point), token);
                token.ThrowIfCancellationRequested();
                if (IsDisposed) return;
                if (passage is null)
                    _status.Text = UiText.Get("这段通道未通过地面或碰撞检查。请重选第二端，或右键重选两端。");
                else AddDoor(passage.Value);
                break;
            case Tool.Goal:
                if (_canvas.MarkAt(point) is { Place: false } mark)
                {
                    _target = mark.Point;
                    SetServiceTarget(mark);
                    InvalidatePreview();
                    _status.Text = mark.ToString();
                    break;
                }
                var groundScene = _canvas.Scene;
                if (groundScene?.Overview is not null && _inspect is not null)
                {
                    // Never infer the click height from a downsampled map pixel.
                    var local = new RadarBounds((float)point.X - 4, (float)point.Y - 4, (float)point.X + 4, (float)point.Y + 4);
                    var request = new RadarSceneView(_map.MapId, _floor.Value, local, _map.Doors);
                    groundScene = _viewportCache.FindScene(_radarSource, request)?.Scene;
                    if (groundScene is null)
                    {
                        var centre = new RoutePosition(request.MapId, point, DateTimeOffset.UnixEpoch);
                        groundScene = await _inspect(_clientDirectory, centre, request.Floor, null, request.Doors, local, token);
                        token.ThrowIfCancellationRequested();
                        if (IsDisposed || _map?.MapId != request.MapId || groundScene.MapId != request.MapId ||
                            _floor.Value != request.Floor || !_map.Doors.AsSpan().SequenceEqual(request.Doors)) return;
                        _viewportCache.Remember(_radarSource, request, groundScene);
                    }
                }
                var heights = RadarFloors.At(groundScene, point);
                if (heights.Length > 1)
                {
                    ChooseLevel(point, heights);
                    return;
                }
                var monster = _canvas.Monsters.Where(monster => monster.Position is { } nearby &&
                    _canvas.UnitVisible(nearby) && Distance(point, nearby) <= _canvas.PickRadius)
                    .MinBy(monster => Distance(point, monster.Position!.Value));
                _serviceArrival = null;
                _target = monster?.Position ?? (heights is [var ground] ? point with { Z = ground } : point);
                InvalidatePreview();
                var destination = _target.Value;
                _status.Text = UiText.Format("目标 {0} · X {1:F2}  Y {2:F2}  Z {3:F2}", monster?.Name ?? UiText.Get("坐标"), destination.X, destination.Y, destination.Z);
                break;
        }
        UpdateControls();
    }

    private void Select(HuntRoutePoint point)
    {
        _selectedCandidate = _canvas.Scene?.Candidates
            .Where(candidate => Distance(point, candidate.Center) <= _canvas.PickRadius)
            .MinBy(candidate => Distance(point, candidate.Center));
        _selectedWall = null;
        _selectedDoor = null;
        _selectedWall = FindWall(point);
        _selectedDoor = _map!.Doors.Where(door => new RadarWall(door.Outside, door.Inside).IsOnFloor(_floor.Value))
            .Select(door => (Door: door, Distance: Distance(point, OnSegment(new(door.Outside, door.Inside), point))))
            .Where(door => door.Distance <= _canvas.PickRadius).OrderBy(door => door.Distance)
            .Select(door => (RadarDoor?)door.Door).FirstOrDefault();
        if (_selectedCandidate is { } candidate)
            _status.Text = UiText.Format("门口候选 · WMO {0} / {1} · ", candidate.ModelId, candidate.PortalIndex) +
                (candidate.WalkablePassage.HasValue ? UiText.Get("已找到静态可通行段，可采用。") : UiText.Get("静态几何未找到可通行段。"));
        else _status.Text = _selectedWall.HasValue ? UiText.Get("已选中手绘墙。") : _selectedDoor.HasValue ? UiText.Get("已选中手绘门口。") : ToolHint();
    }

    private void PickGap(HuntRoutePoint point)
    {
        if (_selectedWall is not { } wall)
        {
            _selectedWall = FindWall(point);
            _status.Text = _selectedWall.HasValue ? UiText.Get("已选中墙。请在墙上点击缺口的第一端。") : UiText.Get("请先点击要开缺口的橙色墙。");
            return;
        }
        if (Distance(point, OnSegment(wall, point)) > _canvas.PickRadius)
        {
            _status.Text = UiText.Get("请在选中的墙上取点。");
            return;
        }
        if (_anchor is not { } first)
        {
            _anchor = OnSegment(wall, point);
            _status.Text = UiText.Get("请在同一段墙上点击缺口的第二端。");
            return;
        }
        var second = OnSegment(wall, point);
        if (Distance(first, second) < .25)
        {
            _status.Text = UiText.Get("缺口过小，请在墙上选择更远的第二端。");
            return;
        }
        var remaining = SplitWall(wall, first, second);
        Apply(_map! with { Walls = [.. _map!.Walls.Where(value => value != wall), .. remaining] });
        ClearSelection(UiText.Format("已留下 {0:F2} 码的缺口。", Distance(first, second)));
    }

    internal static RadarWall[] SplitWall(RadarWall wall, HuntRoutePoint first, HuntRoutePoint second)
    {
        if (Distance(wall.Start, first) > Distance(wall.Start, second)) (first, second) = (second, first);
        var parts = new List<RadarWall>(2);
        if (Distance(wall.Start, first) > .01) parts.Add(new(wall.Start, first));
        if (Distance(second, wall.End) > .01) parts.Add(new(second, wall.End));
        return parts.ToArray();
    }

    private RadarWall? FindWall(HuntRoutePoint point) =>
        _map!.Walls.Where(wall => wall.IsOnFloor(_floor.Value))
            .Select(wall => (Wall: wall, Distance: Distance(point, OnSegment(wall, point))))
            .Where(wall => wall.Distance <= _canvas.PickRadius).OrderBy(wall => wall.Distance)
            .Select(wall => (RadarWall?)wall.Wall).FirstOrDefault();

    private static HuntRoutePoint OnSegment(RadarWall wall, HuntRoutePoint point)
    {
        var x = wall.End.X - wall.Start.X;
        var y = wall.End.Y - wall.Start.Y;
        var t = Math.Clamp(((point.X - wall.Start.X) * x + (point.Y - wall.Start.Y) * y) / (x * x + y * y), 0, 1);
        return new(wall.Start.X + x * t, wall.Start.Y + y * t, wall.Start.Z + (wall.End.Z - wall.Start.Z) * t);
    }

    private static double Distance(HuntRoutePoint a, HuntRoutePoint b) => RouteFollower.Distance(a, b);

    private async Task PreviewAsync(CancellationToken token)
    {
        if (_target is not { } target || _position is not { } start || _map is not { } map) return;
        if ((RadarPreviewKind)_previewMode.SelectedIndex == RadarPreviewKind.ClientMesh)
        {
            await PreviewClientRouteAsync(token);
            return;
        }
        _status.Text = UiText.Get("正在计算手绘绕障路线…");
        var plan = await Task.Run(() => _planner.Plan(start.Point, target, map, _obstacle, token), token);
        token.ThrowIfCancellationRequested();
        if (IsDisposed) return;
        _canvas.RouteStart = start.Point;
        _canvas.Route = plan.Points.Skip(1).Select(point => new HuntRoutePoint((decimal)point.X, (decimal)point.Y, start.Point.Z)).ToArray();
        _canvas.Reached = plan.Success;
        _status.Text = plan.Success ? plan.Direct ? UiText.Get("可直接到达目标。") : UiText.Format("绕障路线已生成 · {0} 个航点。", _canvas.Route.Length) :
            UiText.Get("手绘墙之间没有可行路线。请检查缺口、墙线以及绕障精度。");
        _canvas.Invalidate();
    }

    private void AddDoor(RadarDoor door)
    {
        if (_map is null) return;
        if (!_map.Doors.Contains(door)) Apply(_map with { Doors = [.. _map.Doors, door] });
        ClearSelection(UiText.Get("已标记双向门口。保存后，寻路时会尝试连接门口两侧。"));
        _selectedDoor = door;
        UpdateControls();
    }

    private void DeleteSelected()
    {
        if (_map is not { } map) return;
        if (_selectedWall is { } wall) Apply(map with { Walls = map.Walls.Where(value => value != wall).ToArray() });
        else if (_selectedDoor is { } door) Apply(map with { Doors = map.Doors.Where(value => value != door).ToArray() });
        ClearSelection(UiText.Get("已删除选中项。"));
    }

    private void Apply(NavigationRadarMap next)
    {
        _history.Push(_map!);
        _map = BuiltInRadarWalls.Edited(next);
        InvalidatePreview();
        QueueSceneRefresh();
    }

    private async Task SaveAsync(CancellationToken token)
    {
        if (_map is null || !HasChanges) return;
        _map = _saved = BuiltInRadarWalls.Merge(await _store.SaveAsync(BuiltInRadarWalls.LocalOnly(_map), token), true);
        _history.Clear();
        _status.Text = UiText.Format("地图 {0} 已保存 · {1} 段墙 · {2} 个门口。", _map.MapId, _map.Walls.Length, _map.Doors.Length);
    }

    internal Task ShowModelessAsync(Action unregister, Form? owner = null)
    {
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = MinimizeBox = true;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Disposed += (_, _) =>
        {
            unregister();
            closed.TrySetResult();
        };
        if (owner is null) Show();
        else Show(owner);
        return closed.Task;
    }

    private void ConfirmClose(object? sender, FormClosingEventArgs e)
    {
        if (_operation is not null)
        {
            e.Cancel = true;
            if (_walking)
            {
                _closeAfterWalk = true;
                StopWalking();
            }
            else _operation.Cancel();
            return;
        }
        if (HasChanges && !_closeAfterSave && !_closeApproved)
        {
            var answer = ThemedMessage.Show(this, UiText.Get("要保存这张雷达地图的修改吗？"), UiText.Get("导航雷达"), MessageBoxButtons.YesNoCancel);
            if (answer != DialogResult.No)
            {
                e.Cancel = true;
                if (answer == DialogResult.Yes)
                    BeginInvoke(async () => await RunAsync(async token =>
                    {
                        await SaveAsync(token);
                        _closeAfterSave = true;
                    }));
                return;
            }
        }
        ConfirmLivePositionClose(e);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, bool pauseLive = false, bool walking = false)
    {
        if (_operation is not null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _walking = walking;
        UpdateControls();
        if (walking) _status.Text = UiText.Get("正在准备走路…");
        try
        {
            if (pauseLive) await StopLivePositionAsync();
            operation.Token.ThrowIfCancellationRequested();
            await action(operation.Token);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed) _status.Text = UiText.Get(walking && operation.IsCancellationRequested ? "已停止。" : "本次读取已取消。");
        }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed) _status.Text = UiText.Get(error.Message);
        }
        finally
        {
            _operation = null;
            _walking = false;
            if (!IsDisposed)
            {
                UpdateControls();
                if (_closeAfterSave || _closeAfterWalk)
                {
                    _closeAfterWalk = false;
                    Close();
                }
                StartLivePosition();
            }
        }
    }

    private void ClearSelection(string message)
    {
        _anchor = null;
        _selectedWall = null;
        _selectedDoor = null;
        _selectedCandidate = null;
        _status.Text = message;
        UpdateControls();
    }

    private void InvalidatePreview()
    {
        _canvas.Route = [];
        _canvas.RouteStart = null;
        _canvas.Reached = false;
        _canvas.Invalidate();
    }

    private void UpdateControls()
    {
        var idle = _operation is null;
        var ready = idle && _map is not null;
        _reload.Enabled = _avoidObstacles.Enabled = idle;
        // Keep pan and zoom available during a walk. RunAsync still blocks point edits.
        _canvas.Enabled = ready || (_walking && _map is not null);
        _tools.Enabled = _floor.Enabled = _previewMode.Enabled = ready;
        _refreshNpcs.Enabled = !_browsing && ready && _position is not null;
        _monsters.Enabled = !_browsing && ready && _readMonsters is not null;
        _record.Enabled = !_browsing && ready && CurrentTool is Tool.DrawWall or Tool.MarkDoor or Tool.Goal;
        _delete.Enabled = !_readOnlyMap && ready && (_selectedWall.HasValue || _selectedDoor.HasValue);
        _undo.Enabled = ready && _history.Count > 0;
        _preview.Enabled = !_browsing && ready && _target.HasValue && ((RadarPreviewKind)_previewMode.SelectedIndex == RadarPreviewKind.HandDrawn || CanScan);
        UpdateWalkControl(ready && !_browsing);
        _services.Enabled = ready && !_browsing && CanWalk && _position is not null && _canvas.Atlas is not null;
        _applyGoal.Enabled = !_browsing && ready && _target.HasValue;
        _save.Enabled = ready && HasChanges;
        if (_browsing || _readOnlyMap) _tools.Enabled = false;
        _canvas.Floor = _floor.Value;
        _canvas.Goal = _target;
        _canvas.StrokeStart = _anchor;
        var walls = _map?.Walls ?? [];
        var seeds = _map is null ? [] : BuiltInRadarWalls.For(_map);
        _canvas.BuiltInWalls = seeds.Length == 0 ? [] : walls.Intersect(seeds).ToArray();
        _canvas.Walls = seeds.Length == 0 ? walls : walls.Except(seeds).ToArray();
        _canvas.LegacyWalls = _obstacle.Segments.Select(segment =>
            new RadarWall(new(segment.X1, segment.Y1, 0), new(segment.X2, segment.Y2, 0))).ToArray();
        _canvas.Doors = _map?.Doors ?? [];
        _canvas.SelectedWall = _selectedWall;
        _canvas.SelectedDoor = _selectedDoor;
        _canvas.SelectedCandidate = _selectedCandidate;
        UpdateTerrainControls();
    }

    private void UpdateTerrainControls()
    {
        _scan.Enabled = _operation is null && CurrentSceneView().HasValue;
        _useCandidate.Enabled = _operation is null && _selectedCandidate?.WalkablePassage is not null;
        _fullTerrain.Enabled = _canvas.Terrain is { Extent: { Width: > 0, Height: > 0 } };
        _cancel.Enabled = _operation is not null || _terrainRefresh.Enabled ||
            _terrainLoad is { IsCancellationRequested: false } || _sceneRefresh.Enabled ||
            _sceneLoad is { IsCancellationRequested: false };
        _canvas.Invalidate();
    }

    private string ToolHint() => CurrentTool switch
    {
        Tool.DrawWall => UiText.Get("左键画墙或记录脚下，右键结束一条线。"),
        Tool.Gap => UiText.Get("点击橙色墙，再点出缺口的两端。"),
        Tool.MarkDoor => UiText.Get("分别选择门外和门内的地面，也可记录脚下。"),
        Tool.Goal => UiText.Get("在雷达上选择目标，Z 取当前楼层。"),
        _ => UiText.Get("左键轻点选择，按住拖动地图，滚轮缩放。")
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new(0, 0, 0, 4) };
        SettingsLayout.AddRowFields(row, controls);
        return row;
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new(5, 7, 5, 4) };
    private static Button Button(string text, string name, bool primary = false) => DesktopTheme.Button(text, name, primary);
    private enum Tool { Select, DrawWall, Gap, MarkDoor, Goal }
}
