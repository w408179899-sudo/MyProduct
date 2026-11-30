using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Application.Shell;
using Wow.Core.Accounts;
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
    private readonly Func<AccountProfile, CoordinateNavigationRequest, IProgress<CoordinateNavigationProgress>, CancellationToken, Task>? _navigate;
    private readonly Func<AccountProfile, CancellationToken, Task<RoutePosition>>? _readNavigationPosition;
    private readonly INavigationRadarStore? _radarMaps;
    private readonly InspectNavigationRadar? _inspectRadar;
    private readonly ValidateRadarDoor? _validateRadarDoor;
    private const string CheckedColumn = "checked";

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
    private readonly Button _startSelected = Button("启动所选", "startSelected");
    private readonly Button _stopSelected = Button("停止所选", "stopSelected");
    private readonly Button _removeSelected = Button("删除所选", "removeSelected");
    private readonly Button _openAccountLogs = Button("账号日志", "openAccountLogs", primary: true);
    private GridSelectionHeader _selectionHeader = null!;
    private bool _filling;

    public AccountManagerForm(AccountSetup accounts, HardwareSetup hardware, ConsoleWorkspace workspace,
        Func<AccountProfile, CancellationToken, Task<RoutePosition>>? readRoutePosition = null,
        Func<AccountProfile, RouteExecutionRequest, IProgress<RouteExecutionProgress>, CancellationToken, Task>? runRoute = null,
        Func<AccountProfile, CancellationToken, Task<NearbyMonster[]>>? readMonsters = null,
        Func<AccountProfile, CancellationToken, Task<SkillCatalog>>? readSkills = null,
        IFolderLauncher? folders = null,
        Func<AccountProfile, CoordinateNavigationRequest, IProgress<CoordinateNavigationProgress>, CancellationToken, Task>? navigate = null,
        Func<AccountProfile, CancellationToken, Task<RoutePosition>>? readNavigationPosition = null,
        INavigationRadarStore? radarMaps = null, InspectNavigationRadar? inspectRadar = null,
        ValidateRadarDoor? validateRadarDoor = null)
    {
        _accounts = accounts;
        _hardware = hardware;
        _workspace = workspace;
        _folders = folders ?? new WindowsFolderLauncher();
        _readRoutePosition = readRoutePosition;
        _navigate = navigate;
        _readNavigationPosition = readNavigationPosition;
        _radarMaps = radarMaps;
        _inspectRadar = inspectRadar;
        _validateRadarDoor = validateRadarDoor;
        _runRoute = runRoute;
        _readMonsters = readMonsters;
        _readSkills = readSkills;
        Name = "accountManager";
        Text = workspace.Product.ProductName + " · 账号管理";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        Size = MinimumSize = MaximumSize = new Size(1363, 784);
        BuildLayout();
        ConfigureGrid();
        DesktopTheme.Apply(this);

        _startSelected.Click += async (_, _) => await RunWorkersAsync(CheckedIds(), start: true);
        _stopSelected.Click += async (_, _) => await RunWorkersAsync(CheckedIds(), start: false);
        _removeSelected.Click += async (_, _) => await RemoveSelectedAsync();
        _openAccountLogs.Click += async (_, _) => await OpenAccountLogsAsync();
        _grid.SelectionChanged += (_, _) => UpdateAccountLogButton();
        _selectionHeader.Click += (_, _) => UpdateSelection();
        _grid.CellValueChanged += (_, e) =>
        {
            if (!_filling && !_selectionHeader.IsApplyingSelection && e.RowIndex >= 0 &&
                e.ColumnIndex == _grid.Columns[CheckedColumn].Index)
                UpdateSelection();
        };
        _grid.CellContentClick += async (_, e) => await RowActionAsync(e);
        UpdateSelection();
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
        top.Controls.Add(new Label
        {
            Text = "账号管理", AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty,
            Font = new Font(Font.FontFamily, 19, FontStyle.Bold)
        }, 0, 0);
        top.Controls.Add(_summary, 1, 0);
        var global = Button("全局设置", "globalSettings");
        var exit = Button("退出程序", "exitApp");
        var update = Button("检查更新", "checkUpdates");
        global.Click += async (_, _) => await RunConfigurationAsync(ShowGlobalSettings);
        update.Click += async (_, _) => await CheckForUpdateAsync();
        exit.Click += (_, _) => ExitApplication();
        top.Controls.Add(Buttons(global, update, exit), 2, 0);
        root.Controls.Add(top, 0, 0);

        var add = Button("添加账号", "addAccount", primary: true);
        add.Click += async (_, _) => await ConfigureAndReportAsync(async token =>
        {
            using var form = new HardwareForm(_hardware, addAccount: _accounts)
            { Text = _workspace.Product.ProductName + " · 添加账号" };
            if (OwnedDialogs.Show(form, this) != DialogResult.OK || form.CreatedAccountId is not Guid created)
                return null;
            await ReloadAsync(token, created);
            return "账号已添加。";
        });
        root.Controls.Add(Buttons(add, _startSelected, _stopSelected, _removeSelected), 0, 1);
        root.Controls.Add(DesktopTheme.Card(_grid, SettingsPalette.Surface, new Padding(3, 3, 3, 5)), 0, 2);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(3, 0, 3, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _openAccountLogs.Anchor = AnchorStyles.Right;
        _openAccountLogs.Margin = new Padding(10, 0, 0, 0);
        footer.Controls.Add(_status, 0, 0);
        footer.Controls.Add(_openAccountLogs, 1, 0);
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
        AddText("account", "账号", 110);
        AddText("role", "角色", 86);
        AddText("endpoint", "读取编号", 108);
        AddText("state", "状态", 78);
        AddAction("settings", "设置", 70);
        AddAction("deviceRole", "设备/角色", 97);
        AddAction("schedule", "计划", 64);
        AddAction("start", "启动", 64);
        AddAction("stop", "停止", 64);
        SettingsActionCell.TrackInteraction(_grid);
        var actionFont = new Font(Font, FontStyle.Bold);
        foreach (var column in _grid.Columns.Cast<DataGridViewColumn>().OfType<DataGridViewButtonColumn>())
            column.DefaultCellStyle.Font = actionFont;
        Disposed += (_, _) => actionFont.Dispose();
        return;

        void AddText(string name, string label, int width) => _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = name, HeaderText = label, FillWeight = width, MinimumWidth = width - 22,
            ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable
        });

        void AddAction(string name, string label, int width) => _grid.Columns.Add(new DataGridViewButtonColumn
        {
            CellTemplate = new SettingsActionCell(),
            Name = name, HeaderText = label, Text = label, UseColumnTextForButtonValue = true, Width = width,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None, SortMode = DataGridViewColumnSortMode.NotSortable
        });
    }

    private async Task ReloadAsync(CancellationToken token, Guid? focus = null)
    {
        var (profiles, devices) = await Task.Run(() =>
            (_accounts.Load(), _accounts.ListHardware().ToDictionary(device => device.Id)), token);
        token.ThrowIfCancellationRequested();
        var checkedIds = CheckedIds();
        _filling = true;
        try
        {
            _grid.Rows.Clear();
            foreach (var account in profiles)
            {
                var endpoint = "未绑定";
                if (account.HardwareProfileId is Guid id)
                    endpoint = devices.TryGetValue(id, out var device) ? device.DmaReadEndpoint : "配置已删除";
                var index = _grid.Rows.Add(checkedIds.Contains(account.Id), account.Name,
                    string.IsNullOrWhiteSpace(account.CharacterName) ? "—" : account.CharacterName, endpoint,
                    _workspace.Runtime.Get(account.Id).Status);
                _grid.Rows[index].Tag = account;
                if (account.Id == focus)
                    _grid.CurrentCell = _grid.Rows[index].Cells["account"];
            }
        }
        finally { _filling = false; }
        UpdateSelection();
        UpdateAccountLogButton();
    }

    private Task RowActionAsync(DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count || e.ColumnIndex < 0 ||
            _grid.Rows[e.RowIndex].Tag is not AccountProfile account)
            return Task.CompletedTask;
        return _grid.Columns[e.ColumnIndex].Name switch
        {
            "settings" => ConfigureAndReportAsync(async token =>
            {
                using var form = new AccountSettingsForm(account, _accounts, new JsonAccountSchemeStore(_workspace.Paths.AccountSchemes),
                    _readRoutePosition is null ? null : token => _readRoutePosition(account, token),
                    new JsonSharedRouteStore(_workspace.Paths.SharedRoutes), _workspace.Paths.Config,
                    _runRoute is null ? null : (request, progress, token) => _runRoute(account, request, progress, token),
                    new JsonSharedMonsterFilters(_workspace.Paths.SharedMonsterFilters),
                    _readMonsters is null ? null : token => _readMonsters(account, token),
                    _readSkills is null ? null : token => _readSkills(account, token),
                    _navigate is null ? null : (request, progress, cancellation) => _navigate(account, request, progress, cancellation),
                    _readNavigationPosition is null ? null : token => _readNavigationPosition(account, token),
                    _radarMaps, _inspectRadar, _validateRadarDoor);
                OwnedDialogs.Show(form, this);
                if (!form.HasSaved)
                    return null;
                await ReloadAsync(token, account.Id);
                return "账号设置已保存。";
            }),
            "deviceRole" => ConfigureAndReportAsync(token => EditDeviceRoleAsync(account, token)),
            "schedule" => ConfigureAndReportAsync(async token =>
            {
                if (!AccountEditDialogs.ShowSchedule(this, account, settings => _accounts.SaveSchedule(account.Id, settings)))
                    return null;
                await ReloadAsync(token, account.Id);
                return "后台任务计划已保存。";
            }),
            "start" => RunWorkersAsync([account.Id], start: true),
            "stop" => RunWorkersAsync([account.Id], start: false),
            _ => Task.CompletedTask
        };
    }

    private async Task<string?> EditDeviceRoleAsync(AccountProfile account, CancellationToken token)
    {
        _hardwareEditorAccountId = account.Id;
        try
        {
            using var form = new HardwareForm(_hardware, _accounts, account, PrepareAsync)
            {
                Text = $"{_workspace.Product.ProductName} · 设备/角色"
            };
            if (OwnedDialogs.Show(form, this) != DialogResult.OK)
                return null;
            await ReloadAsync(token, account.Id);
            return "设备与角色配置已保存。";
        }
        finally { _hardwareEditorAccountId = null; }

        async Task<bool> PrepareAsync(IWin32Window owner, CancellationToken formToken)
        {
            using var check = CancellationTokenSource.CreateLinkedTokenSource(formToken, token);
            var cancellation = check.Token;
            await Task.Run(() => _workspace.Runtime.RefreshAsync(account.Id, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            var worker = _workspace.Runtime.Get(account.Id);
            if (!worker.Active && !worker.ProcessId.HasValue) return true;
            if (worker.Active && ThemedMessage.Show(owner,
                $"需要先停止「{account.Name}」才能编辑设备和进行联通测试。现在停止后台任务？",
                "设备/角色", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return false;
            await Task.Run(() => _workspace.Schedules.ManualAsync(account, start: false, cancellation), cancellation);
            cancellation.ThrowIfCancellationRequested();
            RefreshWorkerRows();
            var remaining = _workspace.Runtime.Get(account.Id);
            if (remaining.Active || remaining.ProcessId.HasValue)
                throw new InvalidOperationException("后台任务尚未退出，请停止后再编辑设备。");
            return true;
        }
    }

    private void ManageHardware(IWin32Window owner)
    {
        using var form = new HardwareForm(_hardware) { Text = _workspace.Product.ProductName + " · 硬件配置" };
        OwnedDialogs.Show(form, owner);
    }

    private Task RemoveSelectedAsync() => ConfigureAndReportAsync(async token =>
    {
        var ids = CheckedIds();
        if (ids.Count == 0 || ThemedMessage.Show(this, $"删除已勾选的 {ids.Count} 条账号配置？", Text,
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return null;
        _status.Text = "正在删除所选账号…";
        var profiles = ProfilesOnScreen().Where(profile => ids.Contains(profile.Id)).ToArray();
        var count = await Task.Run(async () =>
        {
            foreach (var profile in profiles)
                await _workspace.Schedules.ManualAsync(profile, start: false, token).ConfigureAwait(false);
            return _accounts.Remove(ids);
        }, token);
        _workspace.Schedules.Forget(ids);
        await ReloadAsync(token);
        return $"已删除 {count} 条账号配置。";
    });

    private HashSet<Guid> CheckedIds() => _grid.Rows.Cast<DataGridViewRow>()
        .Where(x => x.Cells[CheckedColumn].Value is true).Select(x => ((AccountProfile)x.Tag!).Id).ToHashSet();

    private void UpdateSelection()
    {
        var count = CheckedIds().Count;
        _startSelected.Enabled = _stopSelected.Enabled = _removeSelected.Enabled = count > 0;
        _summary.Text = $"{_grid.Rows.Count} 个账号  ·  已选 {count}";
    }

    private AccountProfile? SelectedAccount => _grid.SelectedRows.Count == 0
        ? null : _grid.SelectedRows[0].Tag as AccountProfile;

    private void UpdateAccountLogButton() => _openAccountLogs.Enabled = SelectedAccount is not null;

    private static FlowLayoutPanel Buttons(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private static Button Button(string label, string name, bool primary = false)
    {
        var button = DesktopTheme.Button(label, name, primary);
        button.MinimumSize = new Size(89, 33);
        button.Margin = new Padding(0, 5, 8, 4);
        return button;
    }
}
