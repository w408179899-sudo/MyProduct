using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Application.Shell;
using Wow.Core.Accounts;
using Wow.Core.Hardware;
using Wow.Core.Localization;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Core.Skills;
using Wow.Desktop.Hardware;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Shell;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountManagerForm : Form
{
    private readonly Func<AccountProfile, CancellationToken, Task<SkillCatalog>>? _readSkills;
    private readonly Func<HardwareProfile, CancellationToken, Task<string>>? _readCharacter;
    private readonly Func<AccountProfile, CancellationToken, Task<CleanupNpcBinding?>>? _readCleanupNpc;
    private readonly Func<AccountProfile, CancellationToken, Task<CampNpcSaveResult>>? _scanCampNpcs;
    private readonly Func<AccountProfile, CancellationToken, Task<BagInventory>>? _readInventory;
    private readonly Func<AccountProfile, MouseTrial, CancellationToken, Task>? _testMouse;
#if WOW_LOCAL_AUCTION
    private readonly Func<AccountProfile, CancellationToken, Task<AuctionMailboxBinding>>? _readScanMailbox;
    private readonly Func<AccountProfile, AuctionScanSettings, IProgress<string>, CancellationToken, Task<string>>? _listScanBags;
    private readonly Func<AccountProfile, AuctionMailboxBinding, IProgress<string>, CancellationToken, Task<string>>? _collectScanMail;
    private readonly Func<AccountProfile, AuctionScanSettings, IProgress<string>, CancellationToken, Task<AuctionMaterial[]>>? _refreshMaterials;
    private readonly Func<AccountProfile, AuctionScanSettings, AuctionScanProgress, CancellationToken, Task<string>>? _scanAuction;
#endif
    private readonly Func<AccountProfile, MaintenanceSettings, CancellationToken, Task<MerchantSaleResult>>? _sellInventory;
    private readonly Func<AccountProfile, CoordinateNavigationRequest, IProgress<CoordinateNavigationProgress>, CancellationToken, Task>? _navigate;
    private readonly Func<AccountProfile, CancellationToken, Task<RoutePosition>>? _readNavigationPosition;
    private readonly Func<AccountProfile, CancellationToken, IAsyncEnumerable<RoutePosition?>>? _watchRadarPosition;
    private readonly INavigationRadarStore? _radarMaps;
    private readonly InspectNavigationRadar? _inspectRadar;
    private readonly ValidateRadarDoor? _validateRadarDoor;
    private const string CheckedColumn = "checked";
    private const string WorkerToggleColumn = "workerToggle";
    private const string WalletColumn = "wallet";
    private const string KillCountColumn = "killCount";
    private const string KillsPerHourColumn = "killsPerHour";
    private const string RunDurationColumn = "runDuration";
    private const string DeathCountColumn = "deathCount";

    private readonly AccountSetup _accounts;
    private readonly HardwareSetup _hardware;
    private readonly IFolderLauncher _folders;
    private readonly Func<AccountProfile, CancellationToken, Task<RoutePosition>>? _readRoutePosition;
    private readonly Func<AccountProfile, RouteExecutionRequest, IProgress<RouteExecutionProgress>, CancellationToken, Task>? _runRoute;
    private readonly Func<AccountProfile, CancellationToken, Task<NearbyMonster[]>>? _readMonsters;
    private readonly DataGridView _grid = new()
    {
        Name = "accountList", Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, AllowUserToResizeColumns = false, RowHeadersVisible = false,
        MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        BackgroundColor = SettingsPalette.Surface, BorderStyle = BorderStyle.None,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    };
    private readonly Label _summary = new()
    {
        Name = "accountSummary", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight,
        ForeColor = SettingsPalette.Muted, AutoEllipsis = true, Margin = new Padding(0, 0, 12, 0)
    };
    private readonly Label _status = new()
    {
        Name = "accountStatus", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = SettingsPalette.Muted, AutoEllipsis = true, Margin = Padding.Empty
    };
    private readonly Label _heading = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
    private readonly Button _globalSettings = Button("globalSettings");
    private readonly Button _exit = Button("exitApp");
    private readonly Button _update = Button("checkUpdates");
    private readonly Button _add = Button("addAccount", primary: true);
    private readonly Button _startSelected = Button("startSelected");
    private readonly Button _stopSelected = Button("stopSelected");
    private readonly Button _removeSelected = Button("removeSelected");
    private readonly Button _openAccountLogs = Button("openAccountLogs", primary: true);
    private readonly Button _openCombatLearning = Button("openCombatLearning");
    private readonly Dictionary<Guid, AccountSettingsForm> _settingsWindows = [];
    private readonly Dictionary<Guid, NavigationRadarForm> _radarWindows = [];
    private GridSelectionHeader _selectionHeader = null!;
    private bool _filling;

    public AccountManagerForm(AccountSetup accounts, HardwareSetup hardware, ConsoleWorkspace workspace,
        Func<AccountProfile, CancellationToken, Task<RoutePosition>>? readRoutePosition = null,
        Func<AccountProfile, RouteExecutionRequest, IProgress<RouteExecutionProgress>, CancellationToken, Task>? runRoute = null,
        Func<AccountProfile, CancellationToken, Task<NearbyMonster[]>>? readMonsters = null,
        Func<AccountProfile, CancellationToken, Task<SkillCatalog>>? readSkills = null,
        IFolderLauncher? folders = null, Func<AccountProfile, CancellationToken, Task<CleanupNpcBinding?>>? readCleanupNpc = null,
        Func<AccountProfile, CoordinateNavigationRequest, IProgress<CoordinateNavigationProgress>, CancellationToken, Task>? navigate = null,
        Func<AccountProfile, CancellationToken, Task<RoutePosition>>? readNavigationPosition = null,
        INavigationRadarStore? radarMaps = null, InspectNavigationRadar? inspectRadar = null,
        ValidateRadarDoor? validateRadarDoor = null, Func<AccountProfile, CancellationToken, Task<BagInventory>>? readInventory = null,
        Func<AccountProfile, MaintenanceSettings, CancellationToken, Task<MerchantSaleResult>>? sellInventory = null,
        Func<HardwareProfile, CancellationToken, Task<string>>? readCharacter = null,
        Func<AccountProfile, CancellationToken, IAsyncEnumerable<RoutePosition?>>? watchRadarPosition = null,
        Func<AccountProfile, CancellationToken, Task<CampNpcSaveResult>>? scanCampNpcs = null,
        Func<AccountProfile, MouseTrial, CancellationToken, Task>? testMouse = null
#if WOW_LOCAL_AUCTION
        , Func<AccountProfile, AuctionScanSettings, AuctionScanProgress, CancellationToken, Task<string>>? scanAuction = null,
        Func<AccountProfile, AuctionScanSettings, IProgress<string>, CancellationToken, Task<AuctionMaterial[]>>? refreshMaterials = null,
        Func<AccountProfile, CancellationToken, Task<AuctionMailboxBinding>>? readScanMailbox = null,
        Func<AccountProfile, AuctionMailboxBinding, IProgress<string>, CancellationToken, Task<string>>? collectScanMail = null,
        Func<AccountProfile, AuctionScanSettings, IProgress<string>, CancellationToken, Task<string>>? listScanBags = null
#endif
        )
    {
        _accounts = accounts;
        _hardware = hardware;
        _workspace = workspace;
        _folders = folders ?? new WindowsFolderLauncher();
        _readRoutePosition = readRoutePosition;
        _navigate = navigate;
        _readNavigationPosition = readNavigationPosition;
        _watchRadarPosition = watchRadarPosition;
        _radarMaps = radarMaps;
        _inspectRadar = inspectRadar;
        _validateRadarDoor = validateRadarDoor;
        _runRoute = runRoute;
        _readMonsters = readMonsters;
        _readSkills = readSkills;
        _readCleanupNpc = readCleanupNpc;
        _scanCampNpcs = scanCampNpcs;
        _readInventory = readInventory;
        _sellInventory = sellInventory;
#if WOW_LOCAL_AUCTION
        _scanAuction = scanAuction;
        _readScanMailbox = readScanMailbox;
        _collectScanMail = collectScanMail;
        _listScanBags = listScanBags;
        _refreshMaterials = refreshMaterials;
#endif
        _testMouse = testMouse;
        _readCharacter = readCharacter;
        Name = "accountManager";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        AccountWindowLayout.ApplyFixedSize(this);
        BuildLayout();
        ConfigureGrid();
        ApplyLanguage();
        DesktopTheme.Apply(this);

        _startSelected.Click += async (_, _) => await RunWorkersAsync(CheckedIds(), start: true);
        _stopSelected.Click += async (_, _) => await RunWorkersAsync(CheckedIds(), start: false);
        _removeSelected.Click += async (_, _) => await RemoveSelectedAsync();
        _openAccountLogs.Click += async (_, _) => await OpenAccountLogsAsync();
        _openCombatLearning.Click += (_, _) => OpenCombatLearning();
        _grid.SelectionChanged += (_, _) => UpdateAccountLogButton();
        _selectionHeader.Click += (_, _) => UpdateSelection();
        _grid.CellValueChanged += (_, e) =>
        {
            if (!_filling && !_selectionHeader.IsApplyingSelection && e.RowIndex >= 0 &&
                e.ColumnIndex == _grid.Columns[CheckedColumn].Index)
                UpdateSelection();
        };
        _grid.CellContentClick += async (_, e) => await RowActionAsync(e);
        UpdateAccountLogButton();
        BindRuntimeEvents();
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(22, 14, 22, 10), ColumnCount = 1, RowCount = 4
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 49));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        Controls.Add(root);
        var top = new TableLayoutPanel { ColumnCount = 3, Dock = DockStyle.Fill, Margin = Padding.Empty };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _heading.Font = new Font(Font.FontFamily, 19, FontStyle.Bold);
        top.Controls.Add(_heading, 0, 0);
        top.Controls.Add(_summary, 1, 0);
        _globalSettings.Click += async (_, _) => await RunConfigurationAsync(ShowGlobalSettings);
        _update.Click += async (_, _) => await CheckForUpdateAsync();
        _exit.Click += (_, _) => ExitApplication();
        top.Controls.Add(Buttons(_globalSettings, _update, _exit), 2, 0);
        root.Controls.Add(top, 0, 0);

        _add.Click += async (_, _) => await ConfigureAndReportAsync(async token =>
        {
            using var form = new HardwareForm(_hardware, _accounts, readCharacter: _readCharacter, addAccount: true)
            { Text = _workspace.Product.ProductName + UiText.Get(" · 添加账号") };
            if (OwnedDialogs.Show(form, this) != DialogResult.OK || form.CreatedAccountId is not Guid created)
                return null;
            await ReloadAsync(token, created);
            return UiText.Get("账号已添加。");
        });
        root.Controls.Add(Buttons(_add, _startSelected, _stopSelected, _removeSelected), 0, 1);
        root.Controls.Add(DesktopTheme.Card(_grid, SettingsPalette.Surface, new Padding(3, 3, 3, 5)), 0, 2);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = new Padding(3, 0, 3, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _openAccountLogs.Anchor = AnchorStyles.Right;
        _openAccountLogs.Margin = new Padding(10, 0, 0, 0);
        _openCombatLearning.Anchor = AnchorStyles.Right;
        _openCombatLearning.Margin = new Padding(10, 0, 0, 0);
        footer.Controls.Add(_status, 0, 0);
        footer.Controls.Add(_openCombatLearning, 1, 0);
        footer.Controls.Add(_openAccountLogs, 2, 0);
        root.Controls.Add(footer, 0, 3);
    }

    private void ConfigureGrid()
    {
        _grid.ColumnHeadersHeight = 38;
        _grid.RowTemplate.Height = 40;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = SettingsPalette.Header;
        var checkedColumn = new DataGridViewCheckBoxColumn
        {
            Name = CheckedColumn, HeaderText = string.Empty, Width = 60, AutoSizeMode = DataGridViewAutoSizeColumnMode.None
        };
        _grid.Columns.Add(checkedColumn);
        _selectionHeader = new GridSelectionHeader(checkedColumn) { Name = "selectAllAccounts" };
        AddText("account", 92);
        AddText("role", 135);
        AddText("state", 174);
        AddStatistic(WalletColumn, 138);
        AddStatistic(KillCountColumn, 92);
        AddStatistic(KillsPerHourColumn, 86);
        AddStatistic(RunDurationColumn, 94);
        AddStatistic(DeathCountColumn, 82);
        AddAction("settings", 70);
        AddAction("radar", 68);
        AddAction("deviceRole", 97);
        AddAction(WorkerToggleColumn, 64, useColumnText: false);
        _grid.CellFormatting += (_, e) =>
        {
            var columnName = _grid.Columns[e.ColumnIndex].Name;
            if (columnName == WorkerToggleColumn && e.Value is bool active)
            {
                e.Value = UiText.Get(active ? "停止" : "启动");
                e.FormattingApplied = true;
            }
        };
        SettingsActionCell.TrackInteraction(_grid);
        var actionFont = new Font(Font, FontStyle.Bold);
        foreach (var column in _grid.Columns.Cast<DataGridViewColumn>().OfType<DataGridViewButtonColumn>())
            column.DefaultCellStyle.Font = actionFont;
        Disposed += (_, _) => actionFont.Dispose();
        return;

        void AddText(string name, int width) => _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = name, FillWeight = width, MinimumWidth = width - 22,
            ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable
        });

        void AddStatistic(string name, int width) => _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = name, Width = width, AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable,
            DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleCenter }
        });

        void AddAction(string name, int width, bool useColumnText = true) => _grid.Columns.Add(new DataGridViewButtonColumn
        {
            CellTemplate = new SettingsActionCell(),
            Name = name, UseColumnTextForButtonValue = useColumnText, Width = width,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None, SortMode = DataGridViewColumnSortMode.NotSortable
        });
    }

    private void ApplyLanguage()
    {
        var productName = _workspace.Product.ProductName;
        Text = (productName == "WOWwow" ? "WOW" : productName) + UiText.Get(" · 账号管理");
        _heading.Text = UiText.Get("账号管理");
        _globalSettings.Text = UiText.Get("全局设置");
        _exit.Text = UiText.Get("退出程序");
        _update.Text = UiText.Get("检查更新");
        _add.Text = UiText.Get("添加账号");
        _startSelected.Text = UiText.Get("启动所选");
        _stopSelected.Text = UiText.Get("停止所选");
        _removeSelected.Text = UiText.Get("删除所选");
        _openAccountLogs.Text = UiText.Get("账号日志");
        _openCombatLearning.Text = UiText.Language == UiText.English ? "Combat AI" : "战斗学习";
        _selectionHeader.AccessibleName = UiText.Get("选择列表中的所有项目");
        SetColumnText("account", "账号");
        SetColumnText("role", "角色");
        SetColumnText("state", "状态");
        SetColumnText(WalletColumn, "背包金币");
        SetColumnText(KillCountColumn, "累计击杀");
        SetColumnText(KillsPerHourColumn, "杀怪/h");
        SetColumnText(RunDurationColumn, "运行时长");
        SetColumnText(DeathCountColumn, "死亡次数");
        SetColumnText("settings", "设置");
        SetColumnText("radar", "雷达");
        SetColumnText("deviceRole", "设备/角色");
        SetColumnText(WorkerToggleColumn, "操作");
        if (_tray?.ContextMenuStrip is { } trayMenu)
        {
            trayMenu.Items[0].Text = UiText.Get("还原窗口");
            trayMenu.Items[1].Text = UiText.Get("退出程序");
        }
        UpdateSelection();
        RefreshWorkerRows();
        _grid.Invalidate();

        void SetColumnText(string name, string text)
        {
            var column = _grid.Columns[name];
            column.HeaderText = UiText.Get(text);
            if (column is DataGridViewButtonColumn { UseColumnTextForButtonValue: true } button)
                button.Text = column.HeaderText;
        }
    }

    private async Task ReloadAsync(CancellationToken token, Guid? focus = null)
    {
        var profiles = await Task.Run(() => _accounts.Load(), token);
        token.ThrowIfCancellationRequested();
        var checkedIds = CheckedIds();
        _filling = true;
        try
        {
            _grid.Rows.Clear();
            foreach (var account in profiles)
            {
                var index = _grid.Rows.Add(checkedIds.Contains(account.Id), account.Name);
                var row = _grid.Rows[index];
                row.Tag = account;
                if (_settingsWindows.TryGetValue(account.Id, out var window))
                    window.RefreshSharedBagLists(SharedBagRules.Rules(account));
                UpdateWorkerRow(row, account);
                if (account.Id == focus)
                    _grid.CurrentCell = row.Cells["account"];
            }
        }
        finally { _filling = false; }
        UpdateSelection();
        UpdateAccountLogButton();
    }

    internal bool IsConfigurationBusy => _configurationGate.CurrentCount == 0;

    private Task RowActionAsync(DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count || e.ColumnIndex < 0)
            return Task.CompletedTask;
        var row = _grid.Rows[e.RowIndex];
        if (row.Tag is not AccountProfile account) return Task.CompletedTask;
        return _grid.Columns[e.ColumnIndex].Name switch
        {
            "settings" => RunUiAsync(token => OpenAccountSettingsAsync(account, token)),
            "radar" => RunUiAsync(_ => OpenAccountRadarAsync(account)),
            "deviceRole" => ConfigureAndReportAsync(token => EditDeviceRoleAsync(account, token)),
            WorkerToggleColumn when row.Cells[WorkerToggleColumn].Value is bool active =>
                RunWorkersAsync([account.Id], start: !active, toggleAccountId: account.Id),
            _ => Task.CompletedTask
        };
    }

    private async Task OpenAccountRadarAsync(AccountProfile account)
    {
        if (_radarWindows.TryGetValue(account.Id, out var existing))
        {
            if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
            existing.Activate();
            return;
        }

        var position = _readNavigationPosition ?? _readRoutePosition;
        if (position is null || _radarMaps is null) throw new InvalidOperationException(UiText.Get("雷达不可用。"));
        var settings = account.Automation.Normalize();
        var directory = _workspace.ReadNavigationDirectory();
        INavigationRadarStore maps = settings.PortableRules is { } portable
            ? new CloudNavigationRadarStore(WowNavigationMaps.DataBuild.Revision, portable.RadarMaps ?? [])
            : _radarMaps;
        await using var terrain = string.IsNullOrWhiteSpace(directory) ? null : new ClientRadarTerrain(directory);
        using var radar = new NavigationRadarForm(maps, token => position(account, token), _inspectRadar, _validateRadarDoor,
            directory, settings.Obstacle, RadarPreviewKind.ClientMesh,
            readMonsters: _readMonsters is null ? null : token => _readMonsters(account, token),
            readTerrain: terrain is null ? null : terrain.ReadAsync,
            watchPosition: _watchRadarPosition is null ? null : token => _watchRadarPosition(account, token),
            viewportCache: _workspace.RadarViews,
            navigate: _navigate is null ? null : (request, progress, token) => _navigate(account,
                request.Walk ? request with { CameraCalibration = settings.CameraCalibration } : request, progress, token),
            npcFile: _workspace.Paths.CampNpcs, logger: _workspace.Logger, navigationCache: _workspace.NavigationCache,
            scanCampNpcs: _scanCampNpcs is null ? null : token => _scanCampNpcs(account, token),
            accountName: account.Name, readOnlyMap: settings.PortableRules is not null);
        radar.UpdateAccountState(DisplayedState(account.Id));
        _radarWindows.Add(account.Id, radar);
        await radar.ShowModelessAsync(() => _radarWindows.Remove(account.Id));
        await _workspace.RadarViews.SaveAsync();
    }

    private async Task OpenAccountSettingsAsync(AccountProfile account, CancellationToken managerToken)
    {
        if (_settingsWindows.TryGetValue(account.Id, out var existing))
        {
            if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
            existing.Activate();
            return;
        }
        if (IsConfigurationBusy)
            throw new InvalidOperationException(UiText.Get(ConfigurationBusy));

        // These settings are saved independently of the manager's cached row.
        var saved = _accounts.Load().Single(x => x.Id == account.Id);
        account = account with
        {
            Rhythm = saved.Rhythm,
#if WOW_LOCAL_AUCTION
            AuctionFavorites = saved.AuctionFavorites,
#endif
        };
        using var form = new AccountSettingsForm(account, _accounts, new JsonAccountSchemeStore(_workspace.Paths.AccountSchemes),
            _readRoutePosition is null ? null : token => _readRoutePosition(account, token),
            new JsonSharedRouteStore(_workspace.Paths.SharedRoutes), _workspace.Paths.Config,
            _runRoute is null ? null : (request, progress, token) => _runRoute(account, request, progress, token),
            new JsonSharedMonsterFilters(_workspace.Paths.SharedMonsterFilters),
            _readMonsters is null ? null : token => _readMonsters(account, token),
            _readSkills is null ? null : token => _readSkills(account, token),
            new JsonSharedRouteStore(_workspace.Paths.CleanupRoutes),
            _readCleanupNpc is null ? null : token => _readCleanupNpc(account, token),
            _navigate is null ? null : (request, progress, token) => _navigate(account, request, progress, token),
            _readNavigationPosition is null ? null : token => _readNavigationPosition(account, token),
            _radarMaps, _inspectRadar, _validateRadarDoor, _workspace.CloudPlans, _workspace,
            readInventory: _readInventory is null ? null : token => _readInventory(account, token),
#if WOW_LOCAL_AUCTION
            listScanBags: _listScanBags is null ? null : (rule, progress, token) =>
                _listScanBags(ProfilesOnScreen().Single(profile => profile.Id == account.Id), rule, progress, token),
            collectScanMail: _collectScanMail is null ? null : (box, progress, token) =>
                _collectScanMail(ProfilesOnScreen().Single(profile => profile.Id == account.Id), box, progress, token),
            readScanMailbox: _readScanMailbox is null ? null : token => _readScanMailbox(account, token),
            refreshMaterials: _refreshMaterials is null ? null : (rule, progress, token) =>
                _refreshMaterials(ProfilesOnScreen().Single(profile => profile.Id == account.Id), rule, progress, token),
            scanAuction: _scanAuction is null ? null : (rule, progress, token) =>
                _scanAuction(ProfilesOnScreen().Single(profile => profile.Id == account.Id), rule, progress, token),
#endif
            sellInventory: _sellInventory is null ? null : (settings, token) =>
                _sellInventory(ProfilesOnScreen().Single(profile => profile.Id == account.Id), settings, token),
            watchRadarPosition: _watchRadarPosition is null ? null : token => _watchRadarPosition(account, token),
            testMouse: _testMouse is null ? null : (trial, token) => _testMouse(account, trial, token),
            scanCampNpcs: _scanCampNpcs is null ? null : token => _scanCampNpcs(account, token))
        {
            StartPosition = FormStartPosition.CenterScreen,
            ShowInTaskbar = true,
            MinimizeBox = true,
            SaveAndRefreshAsync = save => WithConfigurationGateAsync(async () =>
            {
                await save();
                if (_closing || IsDisposed) return;
                await ReloadAsync(CancellationToken.None, SelectedAccount?.Id);
                if (!_closing) SetStatus(UiText.Get("账号设置已保存。"));
            }, managerToken)
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        form.Disposed += (_, _) =>
        {
            _settingsWindows.Remove(account.Id);
            closed.TrySetResult();
        };
        form.UpdateRadarState(DisplayedState(account.Id));
        _settingsWindows.Add(account.Id, form);
        form.Show();
        await closed.Task;
    }

    private async Task<string?> EditDeviceRoleAsync(AccountProfile account, CancellationToken token)
    {
        if (_settingsWindows.ContainsKey(account.Id))
            throw new InvalidOperationException(UiText.Get("请先关闭该账号的设置窗口，再修改设备和角色。"));
        _hardwareEditorAccountId = account.Id;
        try
        {
            using var form = new HardwareForm(_hardware, _accounts, account, PrepareAsync, _readCharacter)
            {
                Text = UiText.Format("{0} · 设备/角色", _workspace.Product.ProductName)
            };
            if (OwnedDialogs.Show(form, this) != DialogResult.OK)
                return null;
            await ReloadAsync(token, account.Id);
            return UiText.Get("设备与角色配置已保存。");
        }
        finally { _hardwareEditorAccountId = null; }

        async Task<bool> PrepareAsync(IWin32Window owner, CancellationToken formToken)
        {
            using var check = CancellationTokenSource.CreateLinkedTokenSource(formToken, token);
            var cancellation = check.Token;
            await Task.Run(() => _workspace.Runtime.RefreshAsync(account.Id, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            var worker = _workspace.Runtime.Get(account.Id);
            RefreshWorkerRows();
            return !worker.Active && !worker.ProcessId.HasValue;
        }
    }

    private void ManageHardware(IWin32Window owner)
    {
        using var form = new HardwareForm(_hardware, _accounts) { Text = _workspace.Product.ProductName + UiText.Get(" · 硬件配置") };
        OwnedDialogs.Show(form, owner);
    }

    private Task RemoveSelectedAsync() => ConfigureAndReportAsync(async token =>
    {
        var ids = CheckedIds();
        if (ids.Any(_settingsWindows.ContainsKey))
            throw new InvalidOperationException(UiText.Get("请先关闭所选账号的设置窗口，再删除账号。"));
        if (ids.Count == 0 || ThemedMessage.Show(this, UiText.Format("删除已勾选的 {0} 个账号及其硬件配置？", ids.Count), Text,
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return null;
        SetStatus(UiText.Get("正在删除所选账号…"));
        var profiles = ProfilesOnScreen().Where(profile => ids.Contains(profile.Id)).ToArray();
        var count = await Task.Run(async () =>
        {
            foreach (var profile in profiles)
                await _workspace.Schedules.ManualAsync(profile, start: false, token).ConfigureAwait(false);
            return _accounts.Remove(ids);
        }, token);
        _workspace.Schedules.Forget(ids);
        await ReloadAsync(token);
        return UiText.Format("已删除 {0} 条账号配置。", count);
    });

    private string DisplayedState(Guid id) => _grid.Rows.Cast<DataGridViewRow>()
        .FirstOrDefault(row => row.Tag is AccountProfile profile && profile.Id == id)?.Cells["state"].Value as string ?? "";

    private HashSet<Guid> CheckedIds() => _grid.Rows.Cast<DataGridViewRow>()
        .Where(x => x.Cells[CheckedColumn].Value is true).Select(x => ((AccountProfile)x.Tag!).Id).ToHashSet();

    private void UpdateSelection()
    {
        var count = CheckedIds().Count;
        _startSelected.Enabled = _stopSelected.Enabled = _removeSelected.Enabled = count > 0;
        _summary.Text = UiText.Format("{0} 个账号  ·  已选 {1}", _grid.Rows.Count, count);
    }

    private AccountProfile? SelectedAccount => _grid.SelectedRows.Count == 0
        ? null : _grid.SelectedRows[0].Tag as AccountProfile;

    private void UpdateAccountLogButton() =>
        _openCombatLearning.Enabled = _openAccountLogs.Enabled = SelectedAccount is not null;

    private static FlowLayoutPanel Buttons(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private static Button Button(string name, bool primary = false)
    {
        var button = DesktopTheme.Button("", name, primary);
        button.MinimumSize = new Size(89, 33);
        button.Margin = new Padding(0, 5, 8, 4);
        return button;
    }
}
