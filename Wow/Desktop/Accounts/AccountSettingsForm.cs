using System.Globalization;
using Wow.Application.Accounts;
using Wow.Application.Paths;
using Wow.Cloud;
using Wow.Core.Accounts;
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
    private readonly AccountSetup _accounts;
    private readonly IAccountSchemeStore _schemes;
    private readonly Label _status = new() { Name = "accountSettingsStatus", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly Button _save = Button(UiText.Get("保存账号设置"), "saveAccountSettings", primary: true);
    private readonly TabControl _tabs = new SkyTabs { Name = "accountSettingsTabs", Dock = DockStyle.Fill };
    private readonly TabControl _pathTabs = new SkyTabs { Name = "pathSettingsTabs", Dock = DockStyle.Fill };
    private readonly TabPage _pathPage = Page(UiText.Get("路径"), "pathSettingsPage");
    private readonly TabPage _navigationPage = Page(UiText.Get("A* 寻路"), "coordinateNavigationPage");
    private readonly TabPage _skillPage = Page(UiText.Get("技能"), "skillSettingsPage");
    private readonly TabPage _identityPage = Page(UiText.Get("账号"), "identitySettingsPage");
    private RouteSettingsEditor? _reviveRoute;
    private RouteSettingsEditor? _huntRoute;
    private RouteSettingsEditor? _cleanupRoute;
    private RouteSettingsEditor[] _routeEditors = [];
    private ObstacleSettingsEditor? _obstacle;
    private CoordinateNavigationPage? _navigation;
    private AccountAutomationSettings _settings = new();
    private readonly NumericUpDown _pointSpacing = Number("pathPointSpacing", 0.3m, 100, 1);
    private readonly TextBox _cameraYaw = TextField("cameraYawPixelsPerDegree");
    private readonly TextBox _cameraPitch = TextField("cameraPitchPixelsPerDegree");
    private readonly TextBox _targetNames = new()
    {
        Name = "targetNames", Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical,
        BackColor = SettingsPalette.Input
    };
    private readonly TextBox _name = TextField("accountName");
    private readonly TextBox _login = TextField("gameLoginAccount");
    private readonly TextBox _password = TextField("gameLoginPassword");
    private readonly CheckBox _clearPassword = Check(UiText.Get("清除已保存密码"), "clearSavedPassword");
    private readonly CheckBox _logging = Check(UiText.Get("保存此后台的诊断日志"), "enableAccountFileLogging");
    private bool _loading;
    private bool _editingSettings;
    private bool _closeAfterEdit;
    private bool _closeAfterExecution;
    private bool _draftCloseConfirmed;
    private int _schemeLoadVersion;
    private string _accountName;

    public bool HasSaved { get; private set; }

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
        Func<MaintenanceSettings, CancellationToken, Task<MerchantSaleResult>>? sellInventory = null)
    {
        _account = account;
        _accounts = accounts;
        _schemes = schemes;
        _monsterRoutes = sharedRoutes;
        _monsterFilters = monsterFilters;
        _readMonsters = readMonsters;
        _readSkills = readSkills;
        _cloud = cloud;
        _workspace = workspace;
        _cloudDocument = cloudDocument;
        if (cloudDocument is not null)
        {
            _cloudDraft = CloudPlanSettings.Read(cloudDocument, forEditing: true);
            _cloudRadar = new(Wow.Infrastructure.Vmm.WowClientOffsets.Current.SourceBuild.Revision, _cloudDraft.RadarMaps);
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
                readInventory: readInventory);
        }
        _accountName = account.Name;
        Name = _cloudDocument is null ? "accountConfigurationDialog" : "cloudSchemeEditor";
        Text = _cloudDocument is { } document ? UiText.Format("云端方案 - {0}", document.Info.Name) :
            UiText.Format("账号设置 - {0}", account.Name);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        ClientSize = new Size(946, 670);
        MinimumSize = new Size(770, 560);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(8) };
        root.SuspendLayout();
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = SettingsPalette.Input };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(_status, 0, 0);
        header.Controls.Add(_save, 1, 0);
        root.Controls.Add(DesktopTheme.Card(header, SettingsPalette.Input, new Padding(8, 3, 6, 4)), 0, 0);
        root.Controls.Add(_tabs, 0, 1);
        _tabs.TabPages.AddRange([CreateHuntPage(), _pathPage, _navigationPage, _maintenancePage, _skillPage]);
        if (_cloudDraft is null) _tabs.TabPages.Add(_identityPage);
        root.ResumeLayout(false);
        Controls.Add(root);

        _loading = true;
        try
        {
            DesktopTheme.Apply(this, () =>
            {
                _name.Text = account.Name;
                _login.Text = account.GameLoginAccount;
                _clearPassword.Enabled = account.ProtectedGameLoginPassword.Length > 0;
                _logging.Checked = account.EnableFileLogging;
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
        _save.Click += async (_, _) => await EditSettingsAsync(SaveAsync);
        _tabs.Selecting += (_, args) => args.Cancel = RouteRunning || RouteEditing ||
            (_cloudDraft is null && _cloudSource.Checked &&
                (args.TabPage == _pathPage || args.TabPage == _skillPage || args.TabPage == _navigationPage || args.TabPage == _maintenancePage));
        var radarPosition = readNavigationPosition ?? readRoutePosition;
        var canOpenRadar = radarPosition is not null && radarMaps is not null;
        _pickFreeStart.Enabled = canOpenRadar;
        _pickFreeStart.Click += (_, _) =>
        {
            OpenRadar(RadarPreviewKind.ClientMesh, setFreeStart: start =>
            {
                ApplyFreeHuntStart(start);
                MarkDirty();
            });
        };
        BuildOnSelection(_tabs, _pathPage, () => PopulatePathPage(readRoutePosition, sharedRoutes, routesFolder, runRoute,
            cleanupRoutes, readCleanupNpc, canOpenRadar ? () =>
                OpenRadar(RadarPreviewKind.HandDrawn) : null));
        BuildOnSelection(_tabs, _navigationPage, () =>
        {
            _navigation = new(navigate is null ? null : (request, progress, token) => navigate(request.Walk
                    ? request with { CameraCalibration = ReadCameraCalibration() } : request, progress, token),
                radarPosition, canOpenRadar ? (target, setTarget) =>
                OpenRadar(RadarPreviewKind.ClientMesh, target, setTarget) : null,
                workspace is null ? null : position => workspace.WarmNavigation(position), ReadNavigationDirectory);
            _navigation.ExecutionFinished += CloseAfterRouteExecution;
            _navigationPage.Controls.Add(_navigation);
        });
        BuildOnSelection(_tabs, _skillPage, () =>
        {
            PopulateSkillPage(_skillPage);
            ApplySkillSettings(_settings.Skills);
        });
        BuildOnSelection(_tabs, _maintenancePage, () => PopulateMaintenancePage(readCleanupNpc, readInventory, sellInventory));
        BuildOnSelection(_tabs, _identityPage, PopulateIdentityPage);
        _tabs.Selected += (_, _) => RefreshRouteLibraries();
        _pathTabs.Selecting += (_, args) => args.Cancel = RouteRunning || RouteEditing;
        FormClosing += async (_, args) =>
        {
            if (_editingSettings)
            {
                _closeAfterEdit = true;
                args.Cancel = true;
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
        TrackChanges(_pointSpacing, _cameraYaw, _cameraPitch, _targetNames, _name, _login, _password, _clearPassword, _logging);

        string ReadNavigationDirectory() =>
            readNavigationDirectory?.Invoke() ?? workspace?.ReadNavigationDirectory() ?? WowClientDirectory.Find() ?? "";

        async void OpenRadar(RadarPreviewKind kind, HuntRoutePoint? target = null,
            Action<HuntRoutePoint>? setTarget = null, Action<FreeHuntStart>? setFreeStart = null)
        {
            if (RouteRunning || RouteEditing || RouteReading) return;
            try
            {
                var directory = ReadNavigationDirectory();
                await using var terrain = string.IsNullOrWhiteSpace(directory) ? null : new ClientRadarTerrain(directory);
                using var radar = new NavigationRadarForm(_localPortableRadar ?? radarMaps!, radarPosition!, inspectRadar, validateRadarDoor,
                    directory, _obstacle?.ReadSettings() ?? _settings.Obstacle, kind, target, setTarget, readMonsters, setFreeStart,
                    terrain is null ? null : terrain.ReadAsync);
                OwnedDialogs.Show(radar, this);
            }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
            {
                _status.Text = UiText.Get(error.Message);
            }
        }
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
        tabs.TabPages.AddRange([CreateBasicPage(), targets]);
        BuildOnSelection(tabs, targets, () =>
        {
            if (_cloudDraft is null) PopulateTargetsPage(targets);
            else PopulateCloudRules(targets);
        });
        tabs.Selecting += (_, args) =>
        {
            if (_cloudDraft is null && _cloudSource.Checked && args.TabPage == targets) args.Cancel = true;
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
            editor.SettingsChanged += (_, _) => { UpdateRouteLinks(); MarkDirty(); };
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
        var toolbar = Row(Caption(UiText.Get("末尾加点间距")), _pointSpacing, Caption(UiText.Get("米")), obstacle);
        toolbar.AutoSize = false;
        toolbar.Height = 38;
        layout.Controls.Add(_pathTabs);
        layout.Controls.Add(toolbar);
        _pathPage.Controls.Add(layout);
    }

    private Panel CreatePathDiagnostics()
    {
        _cameraYaw.Width = _cameraPitch.Width = 80;
        var defaults = RouteDragOptions.FromEnvironment();
        _cameraYaw.PlaceholderText = defaults.YawPixelsPerDegree.ToString(CultureInfo.InvariantCulture);
        _cameraPitch.PlaceholderText = defaults.PitchPixelsPerDegree.ToString(CultureInfo.InvariantCulture);
        var body = Stack();
        Section(body, UiText.Get("镜头校准"), Row(Caption(UiText.Get("水平")), _cameraYaw,
            Caption(UiText.Get("俯仰")), _cameraPitch, Caption(UiText.Get("计数/度，留空自动校准"))));
        return body;
    }

    private CameraTurnCalibration ReadCameraCalibration() => TryReadCameraCalibration(out var calibration) ? calibration :
        throw new ArgumentException(UiText.Get("镜头校准请输入 0.1 至 100 之间的数值，或留空使用自动校准。"));

    private bool TryReadCameraCalibration(out CameraTurnCalibration calibration)
    {
        var yawValid = TryRead(_cameraYaw.Text, out var yaw);
        var pitchValid = TryRead(_cameraPitch.Text, out var pitch);
        calibration = new(yaw, pitch);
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

    private void PopulateIdentityPage()
    {
        _name.Width = _login.Width = _password.Width = 300;
        _password.UseSystemPasswordChar = true;
        _password.PlaceholderText = UiText.Get("留空保留已保存的密码");
        _clearPassword.CheckedChanged += (_, _) => _password.Enabled = !_clearPassword.Checked;
        var body = Stack();
        body.SuspendLayout();
        Section(body, UiText.Get("账号信息"),
            Row(Caption(UiText.Get("账号名称")), _name), Row(Caption(UiText.Get("游戏账号")), _login), Row(Caption(UiText.Get("游戏密码")), _password),
            Row(_clearPassword), Row(_logging));
        body.ResumeLayout(false);
        _identityPage.Controls.Add(body);
    }

    private void ApplySettings(AccountAutomationSettings settings)
    {
        var normalized = settings.Normalize();
        _settings = normalized;
        if (_cloudDraft is null)
        {
            _localPortableRadar = normalized.PortableRules is { } portable
                ? new CloudNavigationRadarStore(Wow.Infrastructure.Vmm.WowClientOffsets.Current.SourceBuild.Revision, portable.RadarMaps ?? [])
                : null;
        }
        ApplyHuntSettings(normalized);
        ApplyMaintenanceSettings(normalized.Maintenance);
        _pointSpacing.Value = normalized.PathPointSpacing;
        _cameraYaw.Text = normalized.CameraCalibration.YawPixelsPerDegree?.ToString(CultureInfo.InvariantCulture) ?? "";
        _cameraPitch.Text = normalized.CameraCalibration.PitchPixelsPerDegree?.ToString(CultureInfo.InvariantCulture) ?? "";
        _targetNames.Lines = normalized.TargetNames.ToArray();
        _reviveRoute?.LoadSettings(normalized.ReviveRoute);
        _huntRoute?.LoadSettings(normalized.HuntRoute);
        _cleanupRoute?.LoadSettings(normalized.CleanupRoute);
        _obstacle?.LoadSettings(normalized.Obstacle);
        if (_skillPage.HasChildren) ApplySkillSettings(normalized.Skills);
        UpdateRouteLinks();
    }

    private AccountAutomationSettings ReadAutomationSettings() => ReadHuntSettings() with
    {
        PathPointSpacing = _pointSpacing.Value,
        CameraCalibration = ReadCameraCalibration(),
        TargetNames = _targetNames.Lines,
        ReviveRoute = CurrentReviveRoute,
        HuntRoute = CurrentHuntRoute,
        CleanupRoute = CurrentCleanupRoute,
        Maintenance = ReadMaintenanceSettings(),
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
            return;
        }
        var name = AccountScheme.NormalizeName(_schemeName.Text);
        var settings = ReadAutomationSettings();
        var password = _clearPassword.Checked ? "" : _password.TextLength > 0 ? _password.Text : null;
        var accountName = _name.Text;
        var login = _login.Text;
        var logging = _logging.Checked;
        _status.Text = UiText.Get("正在保存账号设置…");
        await Task.Run(() =>
        {
            if (!string.IsNullOrWhiteSpace(_account.Automation?.FreeHunt?.LegacyClientDirectory))
                _workspace?.NavigationClient.ReadConfiguredDirectory();
            _accounts.SaveConfiguration(_account.Id, accountName, login, password, logging, name, settings, _schemes);
        });

        HasSaved = true;
        foreach (var editor in _routeEditors) editor.MarkDraftSaved();
        _loading = true;
        try
        {
            _accountName = accountName.Trim();
            Text = UiText.Format("账号设置 - {0}", _accountName);
            if (password is not null)
                _clearPassword.Enabled = password.Length > 0;
            _clearPassword.Checked = false;
            _password.Clear();
            _schemeName.Text = name;
            _currentScheme.Text = SchemeCaption(name);
            _status.Text = name.Length == 0 ? UiText.Get("账号设置已保存。") : UiText.Format("账号设置和方案「{0}」已保存。", name);
        }
        finally { _loading = false; }
        await RefreshSchemesAsync(name);
    }

    private async Task LoadSchemeAsync()
    {
        RequireIdleRoutes();
        if (_savedSchemes.SelectedItem is not AccountScheme selection) return;
        if (!await ResolveRouteDraftsAsync()) return;
        _status.Text = UiText.Get("正在加载方案…");
        var scheme = (await Task.Run(_schemes.Load)).SingleOrDefault(x => AccountScheme.NameComparer.Equals(x.Name, selection.Name))
            ?? throw new InvalidOperationException(UiText.Get("此方案已删除，请重新选择。"));
        _loading = true;
        try
        {
            ApplySettings(scheme.Settings);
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
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error)) { _status.Text = UiText.Get(error.Message); }
        finally
        {
            _editingSettings = false;
            if (!IsDisposed)
            {
                _save.Enabled = _tabs.Enabled = true;
                if (_closeAfterEdit) BeginInvoke(Close);
            }
        }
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

    private static FlowLayoutPanel Row(params Control[] fields)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 1, 0, 2) };
        row.Controls.AddRange(fields);
        return row;
    }

    private static Panel Stack() => new()
    {
        Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12, 8, 12, 8)
    };

    private static void Section(Panel page, string title, params Control[] rows)
    {
        var heading = Caption(title);
        heading.Dock = DockStyle.Top;
        heading.Padding = new Padding(7, 3, 0, 3);
        heading.BackColor = SettingsPalette.Input;
        AddRow(heading);
        foreach (var row in rows) AddRow(row);

        void AddRow(Control control)
        {
            if (control is FlowLayoutPanel row)
                row.Padding = new Padding(0, row.Margin.Top, 0, row.Margin.Bottom);
            control.Dock = DockStyle.Top;
            page.Controls.Add(control);
            // Dock layout visits siblings from the back of the z-order.
            page.Controls.SetChildIndex(control, 0);
        }
    }
}
