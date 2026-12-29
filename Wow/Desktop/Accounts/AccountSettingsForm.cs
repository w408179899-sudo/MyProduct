using System.Globalization;
using Wow.Application.Accounts;
using Wow.Application.Paths;
using Wow.Cloud;
using Wow.Core.Accounts;
using Wow.Application.Scheduling;
using Wow.Core.Localization;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Core.Skills;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm : Form
{
    private readonly AccountProfile _account;
    private readonly Dictionary<RadarPurpose, NavigationRadarForm> _radarWindows = [];
    private enum RadarPurpose { Obstacles, Destination, FreeStart }
    private readonly AccountSetup _accounts;
    private readonly IAccountSchemeStore _schemes;
    private readonly Label _status = new() { Name = "accountSettingsStatus", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Button _save = Button(UiText.Get("保存账号设置"), "saveAccountSettings", primary: true);
    private readonly TabControl _tabs = new SkyTabs { Name = "accountSettingsTabs", Dock = DockStyle.Fill };
    private readonly TabControl _pathTabs = new SkyTabs { Name = "pathSettingsTabs", Dock = DockStyle.Fill };
    private readonly TabPage _pathPage = Page(UiText.Get("路径"), "pathSettingsPage");
    private readonly TabPage _skillPage = Page(UiText.Get("技能"), "skillSettingsPage");
    private RouteSettingsEditor? _reviveRoute;
    private RouteSettingsEditor? _huntRoute;
    private RouteSettingsEditor? _cleanupRoute;
    private RouteSettingsEditor[] _routeEditors = [];
    private ObstacleSettingsEditor? _obstacle;
    private CoordinateNavigationPage? _navigation;
    private MouseMotionEditor? _motion;
    private AccountAutomationSettings _settings = new();
    private DailyScheduleSettings? _scheduleDraft;
    private readonly NumericUpDown _pointSpacing = Number("pathPointSpacing", 0.3m, 100, 1);
    private readonly TextBox _cameraYaw = TextField("cameraYawPixelsPerDegree");
    private readonly TextBox _cameraPitch = TextField("cameraPitchPixelsPerDegree");
    private bool _loading;
    private bool _editingSettings;
    private bool _closeAfterEdit;
    private bool _closeAfterExecution;
    private bool _draftCloseConfirmed;
    private int _schemeLoadVersion;
    private readonly string _accountName;

    public bool HasSaved { get; private set; }
    internal Func<Func<Task>, Task>? SaveAndRefreshAsync { private get; init; }

    public AccountSettingsForm(AccountProfile account, AccountSetup accounts, IAccountSchemeStore schemes,
        Func<CancellationToken, Task<RoutePosition>>? readRoutePosition = null, ISharedRouteStore? sharedRoutes = null,
        string? routesFolder = null, ExecuteRoute? runRoute = null, ISharedMonsterFilters? monsterFilters = null,
        Func<CancellationToken, Task<NearbyMonster[]>>? readMonsters = null,
        Func<CancellationToken, Task<SkillCatalog>>? readSkills = null,
        ISharedRouteStore? cleanupRoutes = null, Func<CancellationToken, Task<CleanupNpcBinding?>>? readCleanupNpc = null,
        NavigateToCoordinate? navigate = null, Func<CancellationToken, Task<RoutePosition>>? readNavigationPosition = null,
        INavigationRadarStore? radarMaps = null, InspectNavigationRadar? inspectRadar = null,
        ValidateRadarDoor? validateRadarDoor = null, CloudPlanClient? cloud = null,
        ConsoleWorkspace? workspace = null, CloudPlanDocument? cloudDocument = null, Func<string>? readNavigationDirectory = null,
        Func<CancellationToken, Task<BagInventory>>? readInventory = null,
        Func<MaintenanceSettings, CancellationToken, Task<MerchantSaleResult>>? sellInventory = null,
        bool showManualNavigation = false, Func<CancellationToken, IAsyncEnumerable<RoutePosition?>>? watchRadarPosition = null,
        IMaintenanceSchemeStore? maintenanceSchemes = null, IFreeHuntPointStore? freeHuntPoints = null,
        Func<CancellationToken, Task<CampNpcSaveResult>>? scanCampNpcs = null,
        Func<MouseTrial, CancellationToken, Task>? testMouse = null
#if WOW_LOCAL_AUCTION
        , Func<AuctionScanSettings, AuctionScanProgress, CancellationToken, Task<string>>? scanAuction = null,
        Func<AuctionScanSettings, IProgress<string>, CancellationToken, Task<AuctionMaterial[]>>? refreshMaterials = null,
        Func<CancellationToken, Task<AuctionMailboxBinding>>? readScanMailbox = null,
        Func<AuctionMailboxBinding, IProgress<string>, CancellationToken, Task<string>>? collectScanMail = null,
        Func<AuctionScanSettings, IProgress<string>, CancellationToken, Task<string>>? listScanBags = null
#endif
        )
    {
        _account = account;
        _bagBaseline = SharedBagRules.Rules(account).Normalize();
        _accounts = accounts;
        _schemes = schemes;
        _monsterRoutes = sharedRoutes;
        _monsterFilters = monsterFilters;
        _readMonsters = readMonsters;
        _readSkills = readSkills;
        _cloud = cloud;
        _workspace = workspace;
        _cloudDocument = cloudDocument;
        _maintenanceSchemes = cloudDocument is not null ? null : maintenanceSchemes ?? (workspace is null
            ? null : new JsonMaintenanceSchemeStore(workspace.Paths.MaintenanceSchemes));
        _freeHuntPoints = freeHuntPoints ?? (workspace is null ? null : new JsonFreeHuntPointStore(workspace.Paths.FreeHuntPoints));
        if (cloudDocument is not null)
        {
            _cloudDraft = CloudPlanSettings.Read(cloudDocument, forEditing: true);
            _cloudRadar = new(WowNavigationMaps.DataBuild.Revision, _cloudDraft.RadarMaps);
            radarMaps = _cloudRadar;
            _save.Text = UiText.Get("保存云端方案");
        }
        else if (cloud is not null)
        {
            var localRadar = radarMaps;
            _localRadar = localRadar;
            _makeCloudEditor = document => new AccountSettingsForm(account, accounts, schemes, readRoutePosition,
                runRoute: runRoute, readSkills: readSkills, readCleanupNpc: readCleanupNpc, navigate: navigate,
                readNavigationPosition: readNavigationPosition, inspectRadar: inspectRadar,
                validateRadarDoor: validateRadarDoor, cloud: cloud, cloudDocument: document, readNavigationDirectory: ReadNavigationDirectory,
                readInventory: readInventory, showManualNavigation: showManualNavigation,
                watchRadarPosition: watchRadarPosition, freeHuntPoints: _freeHuntPoints, testMouse: testMouse);
        }
        var radarPosition = readNavigationPosition ?? readRoutePosition;
        NavigateToCoordinate? navigateWithSettings = navigate is null ? null : (request, progress, token) =>
            navigate(request.Walk ? request with
            {
                CameraCalibration = ReadCameraCalibration(),
                SmoothNavigation = _smoothNavigation.Checked
            } : request, progress, token);
        var canOpenRadar = radarPosition is not null && radarMaps is not null;
        Action<FreeHuntStart>? pointReceiver = null;
        if (canOpenRadar)
            _pickArea = apply =>
            {
                pointReceiver = apply;
                OpenRadar(RadarPreviewKind.ClientMesh, setFreeStart: point => pointReceiver?.Invoke(point));
            };
        _accountName = account.Name;
        Name = _cloudDocument is null ? "accountConfigurationDialog" : "cloudSchemeEditor";
        Text = _cloudDocument is { } document ? UiText.Format("云端方案 - {0}", document.Info.Name) :
            UiText.Format("账号设置 - {0}", account.Name);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        if (_cloudDocument is null)
        {
            AccountWindowLayout.ApplyFixedSize(this);
        }
        else
        {
            ClientSize = new Size(946, 670);
            MinimumSize = new Size(770, 560);
        }

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(12, 8, 12, 10) };
        root.SuspendLayout();
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = SettingsPalette.Input };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(_status, 0, 0);
        header.Controls.Add(_save, 1, 0);
        _save.MinimumSize = new Size(140, 34);
        root.Controls.Add(DesktopTheme.Card(header, SettingsPalette.Surface, new Padding(12, 4, 8, 4)), 0, 0);
        root.Controls.Add(_tabs, 0, 1);
        var navigationPage = showManualNavigation ? Page(UiText.Get("寻路"), "coordinateNavigationPage") : null;
        _tabs.TabPages.Add(CreateHuntPage());
        if (navigationPage is not null) _tabs.TabPages.Add(navigationPage);
        var motionPage = Page(UiText.Get("鼠标移动"), "mouseMotionPage");
        var specialPage = Page(UiText.Get("特殊设置"), "specialSettingsPage");
        _tabs.TabPages.AddRange([_maintenancePage, _carePage, _skillPage, motionPage, specialPage]);
        _tabs.TabPages.Add(_pathPage);
#if WOW_LOCAL_AUCTION
        var scanPage = CreateScanPage(scanAuction, refreshMaterials, readCleanupNpc, readScanMailbox, collectScanMail, listScanBags);
        _tabs.TabPages.Add(scanPage);
#endif
        Disposed += (_, _) =>
        {
#if WOW_LOCAL_AUCTION
            _auctionRequest?.Cancel();
#endif
            _manualMaintenanceRequest?.Cancel();
            _settingsHelpTip.Dispose();
            if (!_pathPage.IsDisposed) _pathPage.Dispose();
        };
        root.ResumeLayout(false);
        Controls.Add(root);

        _loading = true;
        try
        {
            DesktopTheme.Apply(this, () =>
            {
                var schemeName = _cloudDocument?.Info.Name ?? account.SchemeName ?? "";
                _schemeName.Text = schemeName;
                _currentScheme.Text = SchemeCaption(schemeName);
                ApplySettings(_cloudDraft?.Automation ?? account.Automation ?? new());
                if (_cloudDraft is null && _cloud is not null)
                {
                    _cloudSource.Checked = account.CloudPlan is not null;
                    _localSource.Checked = !_cloudSource.Checked;
                    UpdateSourceControls();
                }
                _status.Text = UiText.Format("{0} · 无未保存修改", _accountName);
            });
        }
        finally { _loading = false; }

        if (_cloudDraft is null) Shown += async (_, _) =>
        {
            try
            {
                await RefreshSchemesAsync(account.SchemeName ?? "");
                if (_cloudSource.Checked && !IsDisposed)
                    await EditSettingsAsync(() => RefreshCloudPlansAsync(account.CloudPlan?.Id));
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error) && !IsDisposed)
            {
                _status.Text = UiText.Get(error.Message);
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error) && IsDisposed) { }
        };
        _save.Click += async (_, _) => await EditSettingsAsync(() => SaveAndRefreshAsync?.Invoke(SaveAsync) ?? SaveAsync());
        _tabs.Selecting += (_, args) => args.Cancel =
#if WOW_LOCAL_AUCTION
            _auctionRequest is not null ||
#endif
            RouteRunning || RouteEditing ||
            (_cloudDraft is null && _cloudSource.Checked &&
                (
#if WOW_LOCAL_AUCTION
                    args.TabPage == scanPage ||
#endif
                    args.TabPage == _pathPage || args.TabPage == _skillPage ||
                    (navigationPage is not null && args.TabPage == navigationPage) ||
                    args.TabPage == _maintenancePage || args.TabPage == _carePage || args.TabPage == motionPage || args.TabPage == specialPage));
        BuildOnSelection(_tabs, specialPage, () =>
        {
            var stack = Stack();
            Section(stack, UiText.Get("死亡保护"),
                Row(_deathStopEnabled, Caption(UiText.Get("统计时长（分钟）")), _deathStopMinutes,
                    Caption(UiText.Get("死亡次数")), _deathStopCount),
                Row(Caption(UiText.Get("例如，设为 30 分钟、2 次，同一角色在任意 30 分钟内第 2 次死亡时停止挂机。"))),
                Row(Caption(UiText.Get("停挂后定时计划暂停，手动启动账号可清除记录。"))));
            var english = UiText.Language == UiText.English;
            Section(stack, english ? "Nearby players" : "周边玩家",
                Row(Caption(english ? "Radius (yd)" : "半径（码）"), _playerRadius,
                    Caption(english ? "Strategy" : "策略"), _playerStrategy,
                    Caption(english ? "Rejoin delay (s)" : "小退后等待（秒）"), _reentry),
                Row(_playerHint));
            specialPage.Controls.Add(stack);
        });
        BuildOnSelection(_tabs, motionPage, () =>
        {
            _motion = new MouseMotionEditor(_settings.MouseMotion, MarkDirty, testMouse);
            motionPage.Controls.Add(_motion);
        });
        _pickFreeStart.Enabled = canOpenRadar;
        _pickFreeStart.Click += (_, _) =>
        {
            _pickArea?.Invoke(start =>
            {
                ApplyFreeHuntStart(start);
                MarkDirty();
            });
        };
        BuildOnSelection(_tabs, _pathPage, () => PopulatePathPage(readRoutePosition, sharedRoutes, routesFolder, runRoute,
            cleanupRoutes, readCleanupNpc, canOpenRadar ? () =>
                OpenRadar(RadarPreviewKind.HandDrawn) : null));
        if (navigationPage is not null)
        {
            BuildOnSelection(_tabs, navigationPage, () =>
            {
                _navigation = new(navigateWithSettings,
                    radarPosition, canOpenRadar ? (target, setTarget) =>
                        OpenRadar(RadarPreviewKind.ClientMesh, target, setTarget) : null,
                    workspace is null ? null : position => workspace.WarmNavigation(position), ReadNavigationDirectory);
                _navigation.ExecutionFinished += CloseAfterRouteExecution;
                navigationPage.Controls.Add(_navigation);
            });
        }
        BuildOnSelection(_tabs, _skillPage, () =>
        {
            PopulateSkillPage(_skillPage);
            ApplySkillSettings(_settings.Skills);
        });
        BuildOnSelection(_tabs, _maintenancePage, () => PopulateMaintenancePage(readCleanupNpc, readInventory, sellInventory, scanCampNpcs));
        _tabs.Selected += async (_, args) =>
        {
            if (args.TabPage == _maintenancePage) await RefreshMaintenanceSchemesAsync();
        };
        BuildOnSelection(_tabs, _carePage, () => PopulateCarePage(readInventory));
        _tabs.Selected += (_, _) => RefreshRouteLibraries();
        _pathTabs.Selecting += (_, args) => args.Cancel = RouteRunning || RouteEditing;
        FormClosing += async (_, args) =>
        {
#if WOW_LOCAL_AUCTION
            if (_auctionRequest is { } scan)
            {
                args.Cancel = true;
                _closeAfterScan = true;
                scan.Cancel();
                return;
            }
#endif
            if (_editingSettings)
            {
                _closeAfterEdit = true;
                args.Cancel = true;
                _manualMaintenanceRequest?.Cancel();
                return;
            }
            if (RouteRunning || RouteEditing)
            {
                _closeAfterExecution = true;
                foreach (var editor in _routeEditors) editor.CancelExecution();
                _navigation?.Cancel();
                args.Cancel = true;
                return;
            }
            if (args.CloseReason == CloseReason.UserClosing && !RouteReading && _cloudDraft is not null &&
                HasCloudDraftChanges() && ThemedMessage.Show(this, UiText.Get("关闭并放弃尚未保存的云端方案修改？"),
                    UiText.Get("关闭云端方案"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                args.Cancel = true;
                return;
            }
            if (args.CloseReason == CloseReason.UserClosing && !RouteReading && !_draftCloseConfirmed &&
                _routeEditors.Any(editor => editor.HasUnsavedDraft))
            {
                args.Cancel = true;
                await EditSettingsAsync(async () =>
                {
                    _draftCloseConfirmed = await ResolveRouteDraftsAsync();
                    _closeAfterEdit = _draftCloseConfirmed;
                });
                return;
            }
            foreach (var editor in _routeEditors) editor.CancelPositionRead();
            _monsterRefresh?.Cancel();
            _skillRefresh?.Cancel();
        };
        TrackChanges(_pointSpacing, _cameraYaw, _cameraPitch);

        string ReadNavigationDirectory() =>
            readNavigationDirectory?.Invoke() ?? workspace?.ReadNavigationDirectory() ?? WowClientDirectory.Find() ?? "";

        async void OpenRadar(RadarPreviewKind kind, HuntRoutePoint? target = null,
            Action<HuntRoutePoint>? setTarget = null, Action<FreeHuntStart>? setFreeStart = null)
        {
            if (RouteRunning || RouteEditing || RouteReading) return;
            // Each picker writes back to a different field in this account's draft.
            var purpose = setFreeStart is not null ? RadarPurpose.FreeStart :
                setTarget is not null ? RadarPurpose.Destination : RadarPurpose.Obstacles;
            if (_radarWindows.TryGetValue(purpose, out var existing))
            {
                if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
                existing.Activate();
                return;
            }
            try
            {
                var directory = ReadNavigationDirectory();
                var views = workspace?.RadarViews;
                await using (var terrain = string.IsNullOrWhiteSpace(directory) ? null : new ClientRadarTerrain(directory))
                using (var radar = new NavigationRadarForm(_localPortableRadar ?? radarMaps!, radarPosition!, inspectRadar, validateRadarDoor,
                    directory, _obstacle?.ReadSettings() ?? _settings.Obstacle, kind, target, setTarget, readMonsters, setFreeStart,
                    terrain is null ? null : terrain.ReadAsync, watchRadarPosition, views, navigateWithSettings,
                    workspace?.Paths.CampNpcs, workspace?.Logger, workspace?.NavigationCache, scanCampNpcs, SetObstacleEnabled,
                    accountName: _accountName))
                {
                    radar.UpdateAccountState(_radarState);
                    _radarWindows.Add(purpose, radar);
                    await radar.ShowModelessAsync(() => _radarWindows.Remove(purpose), this);
                }
                if (views is not null) await views.SaveAsync();
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
            {
                _status.Text = UiText.Get(error.Message);
            }
        }
    }

    private void SetObstacleEnabled(bool enabled)
    {
        if (_obstacle is not null)
        {
            _obstacle.SetAvoidanceEnabled(enabled);
            return;
        }

        // The path tab is created only when first selected.
        _settings = _settings with { Obstacle = _settings.Obstacle with { Enabled = enabled } };
        MarkDirty();
    }

    private void BuildOnSelection(TabControl tabs, TabPage page, Action build)
    {
        tabs.Selecting += Initialize;
        void Initialize(object? sender, TabControlCancelEventArgs args)
        {
            if (args.Cancel || args.TabPage != page) return;
            var loading = _loading;
            _loading = true;
            page.SuspendLayout();
            try
            {
                build();
                DesktopTheme.BatchLayout(page, () => DesktopTheme.ApplyChildren(page));
                tabs.Selecting -= Initialize;
            }
            finally
            {
                page.ResumeLayout();
                _loading = loading;
            }
        }
    }

    private TabPage CreateHuntPage()
    {
        var page = Page(UiText.Get("挂机"), "huntSettingsPage");
        var tabs = new SkyTabs { Name = "huntSettingsTabs", Dock = DockStyle.Fill };
        var targets = Page(UiText.Get("打哪些怪"), "targetSettingsPage");
        var avoidance = Page(UiText.Get("躲怪"), "monsterAvoidancePage");
        tabs.TabPages.AddRange([CreateBasicPage(), targets, avoidance]);
        if (_cloudDraft is null)
        {
            var rhythm = Page(UiText.Language == UiText.English ? "Behavior" : "行为模型", "rhythmPage");
            tabs.TabPages.Add(rhythm);
            BuildOnSelection(tabs, rhythm, () => PopulateRhythmPage(rhythm));
        }
        BuildOnSelection(tabs, avoidance, () => PopulateMonsterAvoidancePage(avoidance));
        BuildOnSelection(tabs, targets, () =>
        {
            if (_cloudDraft is null) PopulateTargetsPage(targets);
            else PopulateCloudRules(targets);
        });
        tabs.Selecting += (_, args) =>
        {
            if (_cloudDraft is null && _cloudSource.Checked && (args.TabPage == targets || args.TabPage == avoidance)) args.Cancel = true;
        };
        page.Controls.Add(tabs);
        return page;
    }

    private void PopulatePathPage(Func<CancellationToken, Task<RoutePosition>>? readRoutePosition,
        ISharedRouteStore? sharedRoutes, string? routesFolder, ExecuteRoute? runRoute, ISharedRouteStore? cleanupRoutes,
        Func<CancellationToken, Task<CleanupNpcBinding?>>? readCleanupNpc, Action? openRadar)
    {
        ExecuteRoute? execute = runRoute is null ? null : (request, progress, token) =>
            runRoute(request with { CameraCalibration = ReadCameraCalibration() }, progress, token);
        _reviveRoute = new("reviveRoute", true, readRoutePosition, () => _pointSpacing.Value, sharedRoutes, routesFolder,
            execute, () => _reachDistance.Value);
        _huntRoute = new("huntRoute", false, readRoutePosition, () => _pointSpacing.Value, sharedRoutes, routesFolder,
            execute, () => _reachDistance.Value);
        _cleanupRoute = new("cleanupRoute", false, readRoutePosition, () => _pointSpacing.Value, cleanupRoutes, routesFolder,
            execute, () => _reachDistance.Value, cleanup: true, readCleanupNpc: readCleanupNpc);
        _routeEditors = [_reviveRoute, _huntRoute, _cleanupRoute];
        _obstacle = new(openRadar);
        _reviveRoute.LoadSettings(_settings.ReviveRoute);
        _huntRoute.LoadSettings(_settings.HuntRoute);
        _cleanupRoute.LoadSettings(_settings.CleanupRoute);
        _obstacle.LoadSettings(_settings.Obstacle);
        foreach (var editor in _routeEditors)
        {
            editor.SettingsChanged += (_, _) => MarkDirty();
            editor.RoutesChanged += (_, _) => RefreshRouteLibraries();
            editor.ExecutionFinished += CloseAfterRouteExecution;
            editor.LibraryEditFinished += CloseAfterRouteExecution;
        }
        _obstacle.SettingsChanged += (_, _) => MarkDirty();
        _pathTabs.TabPages.AddRange([
            EditorTab(UiText.Get("复活路径"), "reviveRoutePage", _reviveRoute),
            EditorTab(UiText.Get("打怪路径"), "huntRoutePage", _huntRoute),
            EditorTab(UiText.Get("清包路径"), "cleanupRoutePage", _cleanupRoute),
            EditorTab(UiText.Get("工具与诊断"), "pathDiagnosticsPage", CreatePathDiagnostics()),
            EditorTab(UiText.Get("绕障"), "obstaclePage", _obstacle)
        ]);
        var obstacle = Button(UiText.Get("绕障设置"), "openObstacleSettings");
        obstacle.Click += (_, _) => _pathTabs.SelectTab("obstaclePage");
        var layout = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 0, 6, 0) };
        var toolbar = Row(Caption(UiText.Get("末尾加点间距")), _pointSpacing, Caption(UiText.Get("米")),
            Caption(UiText.Get("到点判定距离")), _reachDistance, Caption(UiText.Get("米")), obstacle);
        toolbar.AutoSize = false;
        toolbar.Height = 38;
        layout.Controls.Add(_pathTabs);
        layout.Controls.Add(toolbar);
        _pathPage.Controls.Add(layout);
    }

    private Panel CreatePathDiagnostics()
    {
        _cameraYaw.Width = _cameraPitch.Width = 80;
        var defaults = RouteDragOptions.ForCamera(new() { PrecisionTurning = true });
        _cameraYaw.PlaceholderText = defaults.YawPixelsPerDegree.ToString(CultureInfo.InvariantCulture);
        _cameraPitch.PlaceholderText = defaults.PitchPixelsPerDegree.ToString(CultureInfo.InvariantCulture);
        var body = Stack();
        Section(body, UiText.Get("镜头校准"), Row(Caption(UiText.Get("水平")), _cameraYaw,
            Caption(UiText.Get("俯仰")), _cameraPitch, Caption(UiText.Get("计数/度，留空用默认值"))));
        return body;
    }

    private CameraTurnCalibration ReadCameraCalibration() => TryReadCameraCalibration(out var calibration) ? calibration :
        throw new ArgumentException(UiText.Get("镜头校准请输入 0.1 至 100 之间的数值，或留空使用默认值。"));

    private bool TryReadCameraCalibration(out CameraTurnCalibration calibration)
    {
        var yawValid = TryRead(_cameraYaw.Text, out var yaw);
        var pitchValid = TryRead(_cameraPitch.Text, out var pitch);
        calibration = new(yaw, pitch) { PrecisionTurning = true };
        return yawValid && pitchValid;

        static bool TryRead(string text, out decimal? result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            const NumberStyles style = NumberStyles.AllowDecimalPoint;
            if (!(decimal.TryParse(text.Trim(), style, CultureInfo.InvariantCulture, out var value) ||
                  decimal.TryParse(text.Trim(), style, CultureInfo.CurrentCulture, out value)) ||
                value is < CameraTurnCalibration.Minimum or > CameraTurnCalibration.Maximum) return false;
            result = value;
            return true;
        }
    }

    private void ApplySettings(AccountAutomationSettings settings)
    {
        var normalized = settings.Normalize();
        _settings = normalized;
        _motion?.LoadProfile(normalized.MouseMotion);
        if (_cloudDraft is null)
        {
            _localPortableRadar = normalized.PortableRules is { } portable
                ? new CloudNavigationRadarStore(WowNavigationMaps.DataBuild.Revision, portable.RadarMaps ?? [])
                : null;
        }
#if WOW_LOCAL_AUCTION
        ApplyAuctionScan(normalized.AuctionScan);
#endif
        ApplyHuntSettings(normalized);
        ApplyMonsterAvoidance(normalized.EffectiveMonsterAvoidance);
        ApplyMaintenanceSettings(normalized.Maintenance);
        ApplyCareSettings(normalized.Care);
        _pointSpacing.Value = normalized.PathPointSpacing;
        _cameraYaw.Text = normalized.CameraCalibration.YawPixelsPerDegree?.ToString(CultureInfo.InvariantCulture) ?? "";
        _cameraPitch.Text = normalized.CameraCalibration.PitchPixelsPerDegree?.ToString(CultureInfo.InvariantCulture) ?? "";
        _reviveRoute?.LoadSettings(normalized.ReviveRoute);
        _huntRoute?.LoadSettings(normalized.HuntRoute);
        _cleanupRoute?.LoadSettings(normalized.CleanupRoute);
        _obstacle?.LoadSettings(normalized.Obstacle);
        if (_skillPage.HasChildren) ApplySkillSettings(normalized.Skills);
    }

    private AccountAutomationSettings ReadAutomationSettings() => ReadHuntSettings() with
    {
#if WOW_LOCAL_AUCTION
        AuctionScan = ReadAuctionScan(),
#endif
        MouseMotion = _motion?.Profile ?? _settings.MouseMotion,
        PathPointSpacing = _pointSpacing.Value,
        MonsterAvoidance = ReadMonsterAvoidance().NormalizeOverride(),
        CameraCalibration = ReadCameraCalibration(),
        ReviveRoute = CurrentReviveRoute,
        UnboundMonsterPriorities = _settings.UnboundMonsterPriorities,
        HuntRoute = CurrentHuntRoute,
        CleanupRoute = CurrentCleanupRoute,
        Maintenance = ReadMaintenanceSettings(),
        Care = ReadCareSettings(),
        Obstacle = _obstacle?.ReadSettings() ?? _settings.Obstacle,
        Skills = _skillPage.HasChildren ? ReadSkillSettings() : _settings.Skills,
        PortableRules = _settings.PortableRules is { } portable && _localPortableRadar is { } radar
            ? portable with { RadarMaps = MergeRadarMaps(portable.RadarMaps ?? [], radar) }
            : _settings.PortableRules
    };

    private static NavigationRadarMap[] MergeRadarMaps(NavigationRadarMap[] original, CloudNavigationRadarStore draft)
    {
        var edited = draft.Maps.ToDictionary(map => (map.ClientBuild, map.MapId));
        return [.. original.Where(map => !edited.ContainsKey((map.ClientBuild, map.MapId))), .. edited.Values];
    }

    private string? _savedMessage;

    private void TrackSavedSettings()
    {
        if (_workspace?.Runtime.Get(_account.Id) is not { Active: true } worker) return;
        _savedMessage = _status.Text;
        UpdateSettingsReceipt(worker);
    }

    private Action<AccountWorkerView>? _refreshBehavior;
    private string _radarState = "";

    internal void UpdateRadarState(string state)
    {
        _radarState = state;
        foreach (var radar in _radarWindows.Values) radar.UpdateAccountState(state);
    }

    internal void UpdateSettingsReceipt(AccountWorkerView worker)
    {
        _refreshBehavior?.Invoke(worker);
        if (_savedMessage is null || _workspace is null) return;
        if (!worker.Active || _status.Text != _savedMessage)
        {
            _savedMessage = null;
            return;
        }
        var english = UiText.Language == UiText.English;
        var activity = worker.Activity;
        var received = activity?.SettingsStamp == Infrastructure.Config.WorkerLiveSettings.Stamp(_workspace.Paths);
        var applied = received && activity is { SettingsPending: false, SettingsFailed: false };
        _status.Text = !received ? (english ? "Saved. Waiting for worker confirmation." : "已保存，等待挂机进程确认。")
            : activity!.SettingsFailed ? (english ? "Reload failed. Retrying with previous settings active." : "更新失败，沿用原设置并重试。")
            : applied ? (english ? "Applied. Character changes take effect on next login." : "已保存并生效。角色变更在下次登录时使用。")
            : (english ? "Bag rules applied. Other changes are pending." : "背包规则已生效，其他设置等待当前操作完成。");
        _savedMessage = applied ? null : _status.Text;
    }

    private async Task SaveAsync()
    {
        RequireIdleRoutes();
        if (_cloudDraft is not null)
        {
            await SaveCloudDraftAsync();
            return;
        }
        if (_cloudSource.Checked)
        {
            await SaveCloudBindingAsync();
            if (HasSaved) TrackSavedSettings();
            return;
        }
        var name = AccountScheme.NormalizeName(_schemeName.Text);
        var settings = ReadAutomationSettings();
        var baseline = _bagBaseline;
        var character = _loginCharacter.Text;
        var schedule = _scheduleDraft;
        _status.Text = UiText.Get("正在保存账号设置…");
        await Task.Run(() =>
        {
            if (!string.IsNullOrWhiteSpace(_account.Automation?.FreeHunt?.LegacyClientDirectory))
                _workspace?.NavigationClient.ReadConfiguredDirectory();
            _accounts.SaveConfiguration(_account.Id, name, settings, _schemes, character, schedule, baseline);
        });

        _bagBaseline = settings.Maintenance.BagFilter.Normalize();
        HasSaved = true;
        foreach (var editor in _routeEditors) editor.MarkDraftSaved();
        _loading = true;
        try
        {
            _schemeName.Text = name;
            _currentScheme.Text = SchemeCaption(name);
            ApplyMaintenanceNpcSettings(settings.Maintenance);
            _status.Text = name.Length == 0 ? UiText.Get("账号设置已保存。") : UiText.Format("账号设置和方案「{0}」已保存。", name);
        }
        finally { _loading = false; }
        TrackSavedSettings();
        await RefreshSchemesAsync(name);
    }

    private async Task SaveLocalSchemeAsync()
    {
        RequireIdleRoutes();
        var name = AccountScheme.NormalizeName(_schemeName.Text);
        if (name.Length == 0) return;
        var scheme = new AccountScheme(name, ReadAutomationSettings().Normalize()) { Revision = Guid.NewGuid() };
        await Task.Run(() => _schemes.Update(existing =>
            [.. existing.Where(item => !AccountScheme.NameComparer.Equals(item.Name, name)), scheme]));
        await RefreshSchemesAsync(name);
        _status.Text = UiText.Format("已保存本地方案「{0}」，账号设置未写入。", name);
    }

    private async Task LoadSchemeAsync()
    {
        RequireIdleRoutes();
        if (_savedSchemes.SelectedItem is not AccountScheme selection) return;
        if (!await ResolveRouteDraftsAsync()) return;
        _status.Text = UiText.Get("正在加载方案…");
        var scheme = (await Task.Run(_schemes.Load)).SingleOrDefault(x => AccountScheme.NameComparer.Equals(x.Name, selection.Name))
            ?? throw new InvalidOperationException(UiText.Get("此方案已删除，请重新选择。"));
        if (_maintenanceSchemes is not null)
        {
            _maintenanceSchemeOptions = await Task.Run(_maintenanceSchemes.Load);
            _maintenanceSchemeOptionsLoaded = true;
        }
        _loading = true;
        try
        {
            ApplySettings(scheme.Settings.WithLists(ReadMaintenanceSettings().BagFilter));
            _schemeName.Text = scheme.Name;
            _currentScheme.Text = SchemeCaption(scheme.Name);
        }
        finally { _loading = false; }
        _status.Text = UiText.Format("已载入「{0}」，请保存账号设置。", scheme.Name);
        RefreshRouteLibraries();
    }

    private void RequireIdleRoutes()
    {
        if (RouteRunning) throw new InvalidOperationException(UiText.Get("请先停止路径或等待执行完成。"));
        if (RouteReading)
            throw new InvalidOperationException(UiText.Get("请等待当前读取完成，或取消本次读取。"));
        if (RouteEditing) throw new InvalidOperationException(UiText.Get("请等待当前路径操作完成。"));
    }

    private bool RouteRunning => _navigation?.IsRunning == true || _routeEditors.Any(editor => editor.IsExecuting);
    private bool RouteReading => _routeEditors.Any(editor => editor.IsReading);
    private bool RouteEditing => _routeEditors.Any(editor => editor.IsEditingLibrary);
    private async Task<bool> ResolveRouteDraftsAsync()
    {
        foreach (var editor in _routeEditors)
        {
            if (!await editor.ResolveDraftAsync()) return false;
        }
        return true;
    }
    private HuntRouteSettings CurrentReviveRoute => _reviveRoute?.ReadSettings() ?? _settings.ReviveRoute;
    private HuntRouteSettings CurrentHuntRoute => _huntRoute?.ReadSettings() ?? _settings.HuntRoute;
    private HuntRouteSettings CurrentCleanupRoute => _cleanupRoute?.ReadSettings() ?? _settings.CleanupRoute;

    private void CloseAfterRouteExecution(object? sender, EventArgs args)
    {
        if (!_closeAfterExecution || RouteRunning || RouteEditing) return;
        _closeAfterExecution = false;
        BeginInvoke(Close);
    }

    private void RefreshRouteLibraries()
    {
        if (_tabs.SelectedTab != _pathPage) return;
        foreach (var editor in _routeEditors) editor.RefreshLibrary();
    }

    private async Task DeleteSchemeAsync()
    {
        if (_savedSchemes.SelectedItem is not AccountScheme scheme) return;
        if (ThemedMessage.Show(this, UiText.Format("删除共享方案「{0}」？", scheme.Name), UiText.Get("删除方案"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        _status.Text = UiText.Get("正在删除方案…");
        _status.Text = await Task.Run(() => _schemes.Delete(scheme.Name)) ? UiText.Format("已删除方案「{0}」。", scheme.Name) : UiText.Get("此方案已删除。");
        if (AccountScheme.NameComparer.Equals(_schemeName.Text.Trim(), scheme.Name))
        {
            _schemeName.Clear();
            _currentScheme.Text = SchemeCaption("");
            _status.Text = UiText.Format("已删除方案「{0}」。", scheme.Name);
        }
        await RefreshSchemesAsync("");
    }

    private async Task RefreshSchemesAsync(string select)
    {
        var version = ++_schemeLoadVersion;
        var schemes = await Task.Run(_schemes.Load);
        if (IsDisposed || version != _schemeLoadVersion) return;
        _savedSchemes.Items.Clear();
        _savedSchemes.Items.AddRange(schemes.Cast<object>().ToArray());
        _savedSchemes.SelectedItem = schemes.SingleOrDefault(x => AccountScheme.NameComparer.Equals(x.Name, select));
        UpdateSchemeActions();
    }

    private async Task EditSettingsAsync(Func<Task> action)
    {
        if (_editingSettings) return;
        _editingSettings = true;
        _save.Enabled = _tabs.Enabled = false;
        try { await action(); }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            UpdateSettingsUi(() => _status.Text = UiText.Get(error.Message));
        }
        finally
        {
            UpdateSettingsUi(() =>
            {
                _editingSettings = false;
                _save.Enabled = _tabs.Enabled = true;
                if (_closeAfterEdit) BeginInvoke(Close);
            });
        }
    }

    private void UpdateSettingsUi(Action update)
    {
        if (IsDisposed || Disposing) return;
        if (!InvokeRequired) { update(); return; }
        // The delayed free-hunt card refresh can race closing the account window
        // while Invoke is queued. Only suppress cancellation of the dispatch.
        var entered = false;
        try
        {
            Invoke(() =>
            {
                if (IsDisposed || Disposing) return;
                entered = true;
                update();
            });
        }
        catch (InvalidOperationException) when (!entered && (IsDisposed || Disposing || !IsHandleCreated)) { }
    }

    private void MarkDirty()
    {
        if (!_loading) _status.Text = UiText.Format("{0} · 有未保存修改", _accountName);
    }

    private void TrackChanges(params Control[] fields)
    {
        foreach (var field in fields)
        {
            switch (field)
            {
                case CheckBox check: check.CheckedChanged += (_, _) => MarkDirty(); break;
                case NumericUpDown number: number.ValueChanged += (_, _) => MarkDirty(); break;
                case ComboBox combo: combo.SelectedIndexChanged += (_, _) => MarkDirty(); break;
                default: field.TextChanged += (_, _) => MarkDirty(); break;
            }
        }
    }

    private static TabPage EditorTab(string text, string name, Control editor)
    {
        var tab = Page(text, name);
        tab.Controls.Add(editor);
        return tab;
    }

    private static TabPage Page(string text, string name) => new(text) { Name = name, BackColor = SettingsPalette.Page };
    private static string SchemeCaption(string name) => name.Length == 0 ? UiText.Get("当前方案 · 未使用") : UiText.Format("当前方案 · {0}", name);
    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(3, 7, 4, 4) };
    private static TextBox TextField(string name) => new() { Name = name, BackColor = SettingsPalette.Input, Width = 226 };
    private static CheckBox Check(string text, string name) => new() { Name = name, Text = text, AutoSize = true, Margin = new Padding(3, 5, 10, 4) };
    private static NumericUpDown Number(string name, decimal min, decimal max, int decimals = 0) => new()
    {
        Name = name, Minimum = min, Maximum = max, DecimalPlaces = decimals, Increment = decimals == 0 ? 1 : 0.1m,
        Width = 82, BackColor = SettingsPalette.Input
    };

    private static Button Button(string text, string name, bool primary = false) => DesktopTheme.Button(text, name, primary);

    private sealed class SettingsRow : FlowLayoutPanel
    {
        protected override void OnLayout(LayoutEventArgs e)
        {
            // The first native layout has the final font and width of the containing tab.
            if (IsHandleCreated) base.OnLayout(e);
        }
    }

    private static FlowLayoutPanel Row(params Control[] fields)
    {
        var row = new SettingsRow { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 1, 0, 2) };
        SettingsLayout.AddRowFields(row, fields);
        return row;
    }

    private static TableLayoutPanel Stack()
    {
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 1, Padding = new Padding(12, 8, 12, 8)
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return stack;
    }

    private static void Section(TableLayoutPanel page, string title, params Control[] rows) =>
        page.Controls.Add(SettingsLayout.Section(title, rows));
}
