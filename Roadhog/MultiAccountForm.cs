using Roadhog.Application.Licensing;
using Roadhog.Application.Shell;
using Roadhog.Core.Accounts;
using Roadhog.Infrastructure.Composition;
using Roadhog.Infrastructure.Shell;
using Roadhog.Infrastructure.WorkerProcesses;

namespace Roadhog;

public sealed partial class MultiAccountForm : Form
{
    private readonly MultiAccountWorkspace _workspace;
    private readonly MainWindowOperations _operations = new();
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private Task? _initializationTask;
    private Task? _exitTask;
    private Task? _workspaceDisposeTask;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly DataGridView _grid = new();
    private readonly Label _summary = new();
    private readonly Label _detail = new();
    private readonly Label _message = new();
    private readonly RoundedTextBox _search = new();
    private readonly RoundedComboBox _filter = new();
    private readonly NotifyIcon _tray = new();
    private readonly HashSet<string> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AccountSettingsForm> _settingsWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly TableLayoutPanel _layout = new();
    private List<AccountConfig> _accounts = [];
    private int _fittedRowCount = -1;
    private bool _hasFittedAccountRows;
    private bool _exiting;
    private bool _allowClose;
    private bool _initialized;
    private CancellationTokenSource? _discoveryCancellation;
    private Dictionary<string, string> _discoveryMessages = new();
    private const int DiscoveryAttempts = 3;

    public MultiAccountForm(MultiAccountWorkspace? workspace = null)
    {
        _workspace = workspace ?? new();
        Text = "Roadhog · 多账号管理";
        Font = new Font("Microsoft YaHei UI", 9F);
        Width = 1120;
        MinimumSize = new Size(Width, 260);
        MaximumSize = new Size(Width, SystemInformation.MaxWindowTrackSize.Height);
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = SettingsPalette.Page;
        ForeColor = SettingsPalette.Text;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        BuildUi();
        _timer.Tick += (_, _) => RefreshRows();
        Shown += (_, _) => _initializationTask ??= RunUiActionAsync(InitializeAsync, requireInitialized: false);
        FormClosing += OnClosing;
    }

    private void BuildUi()
    {
        var root = _layout;
        root.Dock = DockStyle.Fill; root.Padding = new Padding(16); root.ColumnCount = 1; root.RowCount = 5;
        root.RowStyles.Add(new(SizeType.Absolute, 48)); root.RowStyles.Add(new(SizeType.Absolute, 42));
        root.RowStyles.Add(new(SizeType.Percent, 100)); root.RowStyles.Add(new(SizeType.Absolute, 64)); root.RowStyles.Add(new(SizeType.Absolute, 30));
        Controls.Add(root);
        var tools = new FlowLayoutPanel { Name = "accountToolbar", Dock = DockStyle.Fill, WrapContents = true };
        tools.Layout += (_, _) => FitToolbarRows(tools);
        tools.Controls.Add(new Label { Text = "账号列表", AutoSize = true, Font = new Font(Font.FontFamily, 14, FontStyle.Bold), Margin = new Padding(0, 5, 18, 0) });
        tools.Controls.Add(Button("添加账号", () => RunConfigurationActionAsync(() => EditHardwareAsync(null))));
        tools.Controls.Add(Button("启动所选", () => BatchAsync(true)));
        tools.Controls.Add(Button("停止所选", () => BatchAsync(false)));
        tools.Controls.Add(Button("删除所选", () => RunConfigurationActionAsync(() => DeleteSelectedAsync())));
        tools.Controls.Add(Button("重新登录", () => ReloginSelectedAsync()));
        tools.Controls.Add(Button("清包", () => CleanupSelectedAsync(itemTransfer: false), width: 76));
        tools.Controls.Add(Button("倒货", () => CleanupSelectedAsync(itemTransfer: true), width: 76));
        var update = Button("更新版本", UpdateVersionAsync, exitAction: true);
        update.Name = "updateVersionButton";
        tools.Controls.Add(update);
        tools.Controls.Add(Button("退出程序", () => ExitAsync(), exitAction: true));
        root.Controls.Add(tools, 0, 0);
        var filters = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        _filter.DropDownStyle = ComboBoxStyle.DropDownList; _filter.Size = new Size(110, 28);
        _filter.BackColor = _search.BackColor = SettingsPalette.Input;
        _filter.Items.AddRange(["全部", "运行中", "已停止", "需关注"]); _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (_, _) => RefreshRows();
        _search.PlaceholderText = "搜索账号 / 角色"; _search.Size = new Size(220, 28);
        _search.Controls.OfType<TextBox>().Single().TextChanged += (_, _) => RefreshRows();
        _summary.AutoSize = true; _summary.Margin = new Padding(16, 5, 0, 0);
        filters.Controls.AddRange([_filter, _search,
            Button("自动识别设备", () => RunConfigurationActionAsync(DiscoverDevicesAsync)),
            Button("取消识别", () => { _discoveryCancellation?.Cancel(); return Task.CompletedTask; }), _summary]);
        var filtersRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        filtersRow.ColumnStyles.Add(new(SizeType.Percent, 100));
        filtersRow.ColumnStyles.Add(new(SizeType.AutoSize));
        filtersRow.Controls.Add(filters, 0, 0);
        var globalSettings = Button("全局设置", OpenGlobalSettingsAsync, width: 132);
        globalSettings.Name = "globalSettingsButton";
        globalSettings.Margin = new Padding(4, 3, 22, 0);
        filtersRow.Controls.Add(globalSettings, 1, 0);
        root.Controls.Add(filtersRow, 0, 1);
        _grid.Dock = DockStyle.Fill; _grid.ReadOnly = false; _grid.AllowUserToAddRows = false; _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false; _grid.RowHeadersVisible = false; _grid.MultiSelect = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect; _grid.BackgroundColor = Color.White;
        _grid.BorderStyle = BorderStyle.None; _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.RowTemplate.Height = 42; _grid.ColumnHeadersHeight = 34;
        _grid.EnableHeadersVisualStyles = false; _grid.ColumnHeadersDefaultCellStyle.BackColor = SettingsPalette.Input;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = SettingsPalette.Text;
        _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = SettingsPalette.Input;
        _grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = SettingsPalette.Text;
        _grid.ColumnHeadersDefaultCellStyle.Font = new Font(Font, FontStyle.Bold);
        _grid.DefaultCellStyle.BackColor = Color.White;
        _grid.DefaultCellStyle.ForeColor = SettingsPalette.Text;
        _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(207, 235, 216);
        _grid.DefaultCellStyle.SelectionForeColor = SettingsPalette.Text;
        _grid.GridColor = Color.FromArgb(202, 222, 209);
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        _grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(247, 251, 247);
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "", Width = 32, AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        AddTextColumn("账号 / 角色", 20);
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "WorkerProcessId",
            HeaderText = "进程 PID",
            ReadOnly = true,
            Width = 84,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleCenter }
        });
        AddTextColumn("设备", 20); AddTextColumn("状态", 10);
        AddSessionCountColumn("DeathCount", "死亡次数", 76, "本次脚本启动以来的死亡次数；复活后再次死亡才增加。重新启动清零。");
        AddSessionCountColumn("KillCount", "累计击杀", 100, "本次脚本启动以来记录的击杀总数。重新启动清零。");
        AddTextColumn("杀怪/h", 8); AddTextColumn("时长", 11);
        _grid.Columns[1].DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        foreach (var action in new[] { "设置", "硬件", "启动", "停止" })
            _grid.Columns.Add(new DataGridViewButtonColumn { CellTemplate = new SettingsActionCell(), HeaderText = "", Name = action, Text = action == "硬件" ? "设备/角色" : action,
                UseColumnTextForButtonValue = true, Width = action == "硬件" ? 85 : 55, AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
        _grid.CurrentCellDirtyStateChanged += (_, _) => { if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _grid.CellContentClick += GridAction;
        _grid.SelectionChanged += (_, _) => ShowDetail();
        _ = new AccountSelectionHeader(_grid);
        root.Controls.Add(_grid, 0, 2);
        var detailPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(0, 10, 0, 0) };
        detailPanel.ColumnStyles.Add(new(SizeType.Percent, 100)); detailPanel.ColumnStyles.Add(new(SizeType.Absolute, 105)); detailPanel.ColumnStyles.Add(new(SizeType.Absolute, 105));
        _detail.Dock = DockStyle.Fill; _detail.AutoEllipsis = true;
        detailPanel.Controls.Add(_detail, 0, 0);
        detailPanel.Controls.Add(Button("账号日志", OpenLogsAsync), 1, 0);
        detailPanel.Controls.Add(Button("账号授权", () => RunConfigurationActionAsync(AuthorizeSelectedAsync)), 2, 0);
        root.Controls.Add(detailPanel, 0, 3);
        _message.Dock = DockStyle.Fill; _message.ForeColor = Color.FromArgb(74, 105, 84); _message.AutoEllipsis = true;
        _message.Text = "“设备/角色”可编辑 DMA、KMBox 并测试读取角色；关闭窗口收进托盘。";
        root.Controls.Add(_message, 0, 4);
        _tray.Icon = Icon; _tray.Text = "Roadhog 多账号管理"; _tray.Visible = true;
        FitHeightToRows();
        _tray.DoubleClick += (_, _) => RestoreWindow();
        var menu = new ContextMenuStrip(); menu.Items.Add("显示主界面", null, (_, _) => RestoreWindow());
        menu.Items.Add("退出程序", null, async (_, _) => await ExitAsync()); _tray.ContextMenuStrip = menu;
    }

    private void FitHeightToRows()
    {
        if (_fittedRowCount == _grid.Rows.Count) return;
        _fittedRowCount = _grid.Rows.Count;

        var fixedHeight = _layout.Padding.Vertical;
        for (var i = 0; i < _layout.RowStyles.Count; i++)
            if (i != 2 && _layout.RowStyles[i].SizeType == SizeType.Absolute)
                fixedHeight += (int)_layout.RowStyles[i].Height;

        var rowsHeight = _grid.ColumnHeadersHeight + _grid.Rows.Cast<DataGridViewRow>()
            .Where(row => row.Visible).Sum(row => row.Height);
        var desiredClientHeight = fixedHeight + rowsHeight;
        var nonClientHeight = Height - ClientSize.Height;
        var workArea = Screen.FromControl(this).WorkingArea;
        var minimumClientHeight = fixedHeight + _grid.ColumnHeadersHeight;
        desiredClientHeight = Math.Min(desiredClientHeight,
            Math.Max(minimumClientHeight, workArea.Height - nonClientHeight));

        if (ClientSize.Height != desiredClientHeight)
        {
            ClientSize = new Size(ClientSize.Width, desiredClientHeight);
            if (!_hasFittedAccountRows && _grid.Rows.Count > 0 && Visible)
            {
                var bounds = Screen.FromControl(this).WorkingArea;
                Location = new Point(bounds.Left + (bounds.Width - Width) / 2,
                    bounds.Top + (bounds.Height - Height) / 2);
            }
        }
        if (_grid.Rows.Count > 0) _hasFittedAccountRows = true;
    }

    private Button Button(string text, Func<Task> action, bool exitAction = false, int width = 96)
    {
        var button = new RoundedButton { Text = text, Size = new Size(width, 32), Margin = new Padding(3, 3, 6, 3),
            BackColor = SettingsPalette.Primary, ForeColor = Color.White, BorderColor = SettingsPalette.Border,
            Font = new Font(Font.FontFamily, 8.5F, FontStyle.Bold), UseVisualStyleBackColor = false };
        button.Click += async (_, _) =>
        {
            button.Enabled = false;
            try { if (exitAction) await action(); else await RunUiActionAsync(action); }
            finally { if (!button.IsDisposed) button.Enabled = true; }
        };
        return button;
    }

    private void AddTextColumn(string title, float weight) => _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, ReadOnly = true, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable });

    private void AddSessionCountColumn(string name, string title, int width, string description) =>
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = name, HeaderText = title, ToolTipText = description, ReadOnly = true,
            Width = width, AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleCenter }
        });

    private async Task InitializeAsync()
    {
        var accounts = await _workspace.InitializeAsync(_operations.Token);
        if (_operations.IsClosing || IsDisposed) return;
        _accounts = accounts.ToList(); _initialized = true; RefreshRows(); _timer.Start();
        if (_accounts.Any(a => !Infrastructure.Hardware.HardwareVerificationSession.IsCurrent(a)
            && !string.IsNullOrWhiteSpace(a.CharacterName) && !string.IsNullOrWhiteSpace(a.HardwareVerificationSessionId)))
            await RunConfigurationActionAsync(DiscoverDevicesAsync);
        ReportUpdateResult();
    }

    private async Task DiscoverDevicesAsync()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_operations.Token);
        _discoveryCancellation = cancellation;
        _discoveryMessages = new Dictionary<string, string>();
        Report("正在自动获取 mapping，请保持设备接线不变；完成后由你点击启动。");
        try
        {
            for (var attempt = 1; attempt <= DiscoveryAttempts; attempt++)
            {
                var result = await _workspace.DiscoverDevicesAsync(cancellation.Token);
                _accounts = result.Accounts.ToList();
                _discoveryMessages = result.Messages.ToDictionary(p => p.Key, p => p.Value);
                var succeeded = result.Messages.Count(p => p.Value.StartsWith("已识别 ", StringComparison.Ordinal));
                var skipped = result.Messages.Count(p => p.Value.Contains("正在使用设备", StringComparison.Ordinal));
                var failed = result.Messages.Count - succeeded - skipped;
                RefreshRows();
                if (failed == 0)
                {
                    Report($"Mapping 获取成功：{succeeded} 个账号就绪" +
                        (skipped > 0 ? $"，{skipped} 个运行中跳过。" : "。") + " 可全选后点击“启动所选”。");
                    break;
                }
                if (attempt < DiscoveryAttempts && result.Messages.Values.Any(IsTransientDiscoveryFailure))
                {
                    Report($"Mapping 已识别 {succeeded} 个，{failed} 个暂未就绪；5 秒后自动重试（{attempt}/{DiscoveryAttempts}）。");
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellation.Token);
                    continue;
                }
                Report($"Mapping 获取结果：成功 {succeeded} 个，失败 {failed} 个" +
                    (skipped > 0 ? $"，运行中跳过 {skipped} 个。" : "。") + " 请查看账号行中的原因；成功账号可勾选启动。");
                break;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { Report("已取消设备识别；已完成的账号结果会保留，可稍后重新识别。"); }
        finally { _discoveryCancellation = null; RefreshRows(); }
    }

    private static bool IsTransientDiscoveryFailure(string message) =>
        message.StartsWith("扫描未完整", StringComparison.Ordinal) ||
        message.StartsWith("未找到原角色", StringComparison.Ordinal) ||
        message.StartsWith("KMBox 验证失败", StringComparison.Ordinal) ||
        message.StartsWith("原物理设备身份已变化或离线", StringComparison.Ordinal);

    private async Task RunUiActionAsync(Func<Task> action, bool requireInitialized = true)
    {
        if (_operations.IsClosing || IsDisposed) return;
        if (requireInitialized && !_initialized) { Report("账号配置尚未加载完成，请稍后再操作。"); return; }
        try { await _operations.RunAsync(action); }
        catch (OperationCanceledException) when (_operations.IsClosing || IsDisposed) { }
        catch (Exception ex)
        {
            _workspace.Logger.Error("manager.ui.operation_failed", ex);
            Report(ex.Message);
        }
    }

    private async Task RunConfigurationActionAsync(Func<Task> action)
    {
        if (!await _configurationGate.WaitAsync(0, _operations.Token))
            throw new InvalidOperationException("正在修改账号配置，请完成当前操作后再试。");
        try { await action(); }
        finally { _configurationGate.Release(); }
    }

    private IDisposable? BeginSettingsSave() =>
        !_operations.IsClosing && !IsDisposed && _configurationGate.Wait(0)
            ? new ConfigurationSaveLease(_configurationGate) : null;

    private sealed class ConfigurationSaveLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private void RefreshRows()
    {
        if (!_initialized || _exiting || IsDisposed) return;
        var checkedIds = _grid.Rows.Cast<DataGridViewRow>().Where(r => r.Cells[0].Value is true).Select(r => (string)r.Tag!).ToHashSet();
        var selected = SelectedId();
        var views = _workspace.Processes.Snapshot();
        _summary.Text = $"主界面 PID：{Environment.ProcessId} · 共 {views.Count} 个账号 · {views.Count(v => v.Worker?.IsRunning == true)} 个运行中";
        var query = _search.Text.Trim();
        var shown = views.Where(v => (query.Length == 0 || (v.Config.AccountName + v.Config.CharacterName).Contains(query, StringComparison.OrdinalIgnoreCase)) &&
            (_filter.SelectedIndex == 0 || _filter.SelectedIndex == 1 && v.Worker?.IsRunning == true || _filter.SelectedIndex == 2 && v.State is "stopped" or "idle" or "verification_required" || _filter.SelectedIndex == 3 && v.State is "failed" or "recovering" or "verification_required")).ToArray();
        // Update existing rows in place so a timer never moves a button under the pointer.
        var ids = shown.Select(v => v.Config.InstanceId).ToArray();
        if (!_grid.Rows.Cast<DataGridViewRow>().Select(r => (string)r.Tag!).SequenceEqual(ids))
        {
            _grid.Rows.Clear();
            foreach (var view in shown) { var index = _grid.Rows.Add(); _grid.Rows[index].Tag = view.Config.InstanceId; }
        }
        foreach (DataGridViewRow row in _grid.Rows)
        {
            var view = shown.First(v => v.Config.InstanceId == (string)row.Tag!);
            var snapshot = view.Worker?.Snapshot;
            row.Cells[0].Value = checkedIds.Contains(view.Config.InstanceId);
            var character = string.IsNullOrWhiteSpace(snapshot?.CharacterName) ? view.Config.CharacterName : snapshot.CharacterName;
            row.Cells[1].Value = view.Config.AccountName + (string.IsNullOrWhiteSpace(character) ? "" : " / " + character);
            if (snapshot is { CharacterLevel: > 0 } || !string.IsNullOrWhiteSpace(snapshot?.CharacterClass))
            {
                var level = snapshot!.CharacterLevel > 0 ? snapshot.CharacterLevel + "级" : "等级未知";
                var characterClass = string.IsNullOrWhiteSpace(snapshot.CharacterClass) ? "职业未知" : snapshot.CharacterClass.Trim();
                row.Cells[1].Value += "\n" + level + " · " + characterClass;
            }
            row.Cells[1].ToolTipText = row.Cells[1].Value?.ToString();
            row.Cells[2].Value = view.WorkerProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
            row.Cells[3].Value = string.IsNullOrWhiteSpace(view.Config.VmmDeviceName) ? "待配置" : view.Config.VmmDeviceName;
            row.Cells[3].ToolTipText = DiscoveryMessage(view);
            row.Cells[4].Value = StateText(view);
            row.Cells[4].ToolTipText = DiscoveryMessage(view);
            var elapsed = snapshot?.StartedAt is { } started ? (snapshot.StoppedAt ?? DateTimeOffset.Now) - started : TimeSpan.Zero;
            row.Cells["DeathCount"].Value = snapshot?.DeathCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
            row.Cells["KillCount"].Value = snapshot?.KillCount.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
            row.Cells[7].Value = elapsed.TotalHours > 0 ? (snapshot!.KillCount / elapsed.TotalHours).ToString("0") : "—";
            row.Cells[8].Value = elapsed > TimeSpan.Zero ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}" : "—";
            row.DefaultCellStyle.ForeColor = view.State is "failed" or "recovering" or "verification_required" ? Color.DarkOrange : Color.FromArgb(30, 65, 43);
            if (view.Config.InstanceId == selected) row.Selected = true;
        }
        ShowDetail();
        FitHeightToRows();
    }

    private string StateText(AccountProcessView view) => DiscoveryMessage(view) is { } discovery
        ? discovery.StartsWith("已识别 ", StringComparison.Ordinal) ? "映射成功 · 待启动" : "映射失败 · " + discovery
        : string.IsNullOrWhiteSpace(view.Config.VmmDeviceName) || view.Config.KmBox is null ? "待配置"
        : !Infrastructure.Hardware.HardwareVerificationSession.IsCurrent(view.Config) ? "待验证" : view.State switch
    {
        "logging_in" => "登录中", "logged_in" => "已登录 · 待启动", "starting" => "启动中", "stopping" => "停止中", "recovering" => "恢复中", "failed" => "需处理",
        "idle" => "已停止 · 设置连接中",
        "running" when view.Worker?.PendingGameSessionOperation is { } operation => operation == Application.GameSessions.GameSessionOperation.Relogin ? "重登中" : "退出游戏中",
        "running" => view.Worker?.Snapshot?.CleanupProgress is { Length: > 0 } progress
            ? progress.StartsWith("等待仓库号", StringComparison.Ordinal) ? "等仓库" : progress.StartsWith("等待摆摊售罄", StringComparison.Ordinal) ? "摆摊中" : "清包中"
            : "运行中", _ => "已停止"
    };
    private string? SelectedId() => _grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Tag as string : null;
    private string? DiscoveryMessage(AccountProcessView view) => view.WorkerProcessId is null && !view.DesiredRunning
        ? _discoveryMessages.GetValueOrDefault(view.Config.InstanceId) : null;
    private void ShowDetail()
    {
        var id = SelectedId(); var view = _workspace.Processes.Snapshot().FirstOrDefault(v => v.Config.InstanceId == id);
        _detail.Text = view is null ? "选择账号查看状态；勾选后可批量操作。" :
            $"{view.Config.AccountName} · {StateText(view)} · 自动恢复：{(view.Config.AutoRecover ? "开启" : "关闭")}\n" +
            ((view.Error != Infrastructure.Hardware.HardwareVerificationSession.RequiredMessage ? view.Error : null)
                ?? DiscoveryMessage(view) ?? view.Error
                ?? view.Worker?.Snapshot?.LastWarning ?? view.Worker?.Snapshot?.CleanupProgress ?? "");
    }

    private async void GridAction(object? sender, DataGridViewCellEventArgs e)
    {
        await RunUiActionAsync(async () =>
        {
        if (e.RowIndex < 0 || e.ColumnIndex < 0 || _grid.Columns[e.ColumnIndex] is not DataGridViewButtonColumn) return;
        var id = (string)_grid.Rows[e.RowIndex].Tag!;
        var action = _grid.Columns[e.ColumnIndex].Name;
        if (action == "设置" && _settingsWindows.TryGetValue(id, out var settings))
        {
            if (settings.WindowState == FormWindowState.Minimized) settings.WindowState = FormWindowState.Normal;
            settings.Activate();
            return;
        }
        if (action == "停止")
        {
            try { Check(await _workspace.Processes.StopAsync(id)); }
            catch (Exception ex) { Report(ex.Message); }
            finally { RefreshRows(); }
            return;
        }
        if (action == "硬件" && _settingsWindows.ContainsKey(id))
        {
            Report("请先关闭该账号的设置窗口，再修改设备与角色。");
            return;
        }
        if (!_busy.Add(id)) return;
        try
        {
            if (action == "启动") await RunAsync(id, false);
            else if (action == "停止") Check(await _workspace.Processes.StopAsync(id));
            else if (action == "硬件") await RunConfigurationActionAsync(() => EditHardwareAsync(id));
            else if (action == "设置") await OpenSettingsAsync(id);
        }
        catch (Exception ex)
        {
            Report(ex.Message);
            if (action == "硬件" && !IsDisposed && !_operations.IsClosing)
                MessageBox.Show(this, ex.Message, "设备与角色", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _busy.Remove(id); RefreshRows(); }
        });
    }

    private async Task RunAsync(string id, bool cleanup)
    {
        Check(await _workspace.Processes.StartAsync(id, cleanup, _operations.Token));
    }

    private string[] SelectedAccountIds()
    {
        _grid.EndEdit();
        return _grid.Rows.Cast<DataGridViewRow>().Where(row => row.Cells[0].Value is true).Select(row => (string)row.Tag!).ToArray();
    }

    private async Task CleanupSelectedAsync(bool itemTransfer, Func<string, bool>? confirm = null)
    {
        await ReloadAccountsAsync();
        var ids = SelectedAccountIds();
        if (ids.Length == 0) { Report("请先勾选账号。"); return; }
        var selected = _accounts.Where(account => ids.Contains(account.InstanceId)).ToArray();
        var action = itemTransfer ? "倒货" : "清包";
        var instructions = itemTransfer
            ? "使用各账号的转移到仓库号路径和回程卷轴，到终点后按每件 1 金币公开摆摊。任何玩家均可购买，请先准备好仓库号。"
            : "执行手动杂货摆摊，剩余物品按各账号配置处理。";
        var message = $"账号：{string.Join("、", selected.Select(account => account.AccountName))}\n\n{instructions}\n\n完成后重启挂机，停止按钮可取消流程。";
        var accepted = confirm?.Invoke(message) ?? MessageBox.Show(this, message, "确认" + action,
            MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        if (!accepted) return;
        var errors = await Task.WhenAll(selected.Select(async account =>
        {
            try
            {
                if (itemTransfer) Check(await _workspace.Processes.RequestItemTransferAsync(account.InstanceId, _operations.Token));
                else await StartManualGroceryShopAsync(account);
                return null;
            }
            catch (Exception exception) { return account.AccountName + "：" + exception.Message; }
        }));
        Report(errors.Any(error => error is not null) ? string.Join("；", errors.Where(error => error is not null)) : $"所选账号已提交{action}任务。");
        RefreshRows();
    }

    private async Task StartManualGroceryShopAsync(AccountConfig account)
    {
        var built = await new Application.AccountStartConfigBuilder(
            _workspace.Profiles, _workspace.NameListsFor(account), _workspace.Logger)
            .BuildAsync(account, _operations.Token);
        if (!built.Success || built.Value?.ScriptSettings is not { } settings)
            throw new InvalidOperationException(built.Error ?? "无法读取账号摆摊配置。");
        Check(await _workspace.Processes.StartAsync(account.InstanceId, cancellationToken: _operations.Token,
            groceryShopSettings: settings));
    }

    private static void Check(Core.Common.OperationResult result) { if (!result.Success) throw new InvalidOperationException(result.Error); }
    private async Task ReloginSelectedAsync(Func<string, bool>? confirm = null)
    {
        await ReloadAccountsAsync();
        var ids = SelectedAccountIds();
        if (ids.Length == 0) { Report("请先勾选账号。"); return; }
        var names = string.Join("、", _accounts.Where(a => ids.Contains(a.InstanceId)).Select(a => a.AccountName));
        var message = $"账号：{names}\n\n等待当前战斗结束后退出游戏，再重新登录并启动挂机。\n停止按钮可取消后续流程。";
        var accepted = confirm?.Invoke(message) ?? MessageBox.Show(this, message,
            "确认重新登录", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        if (!accepted) return;
        var errors = await Task.WhenAll(ids.Select(async id =>
        {
            try { Check(await _workspace.Processes.RequestGameSessionAsync(id, Application.GameSessions.GameSessionOperation.Relogin, _operations.Token)); return null; }
            catch (Exception exception) { return _accounts.Single(a => a.InstanceId == id).AccountName + "：" + exception.Message; }
        }));
        Report(errors.Any(error => error is not null) ? string.Join("；", errors.Where(error => error is not null)) : "所选账号已提交重新登录任务。");
        RefreshRows();
    }

    private async Task BatchAsync(bool start)
    {
        var ids = SelectedAccountIds();
        if (ids.Length == 0) { Report("请先勾选账号。"); return; }
        var errors = await Task.WhenAll(ids.Select(async id =>
        {
            try { Check(start ? await _workspace.Processes.StartAsync(id, cancellationToken: _operations.Token) : await _workspace.Processes.StopAsync(id)); return null; }
            catch (Exception ex) { return _accounts.Single(a => a.InstanceId == id).AccountName + "：" + ex.Message; }
        }));
        Report(errors.Any(e => e is not null) ? string.Join("；", errors.Where(e => e is not null)) : $"已{(start ? "启动" : "停止")}所选账号。"); RefreshRows();
    }

    private async Task DeleteSelectedAsync(Func<string, bool>? confirm = null)
    {
        _grid.EndEdit();
        var ids = _grid.Rows.Cast<DataGridViewRow>().Where(row => row.Cells[0].Value is true)
            .Select(row => (string)row.Tag!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) { Report("请先勾选要删除的账号。"); return; }
        var blocked = _workspace.Processes.Snapshot().Where(view => ids.Contains(view.Config.InstanceId) &&
            (view.DesiredRunning || view.WorkerProcessId.HasValue || _settingsWindows.ContainsKey(view.Config.InstanceId)))
            .Select(view => view.Config.AccountName).ToArray();
        if (blocked.Length > 0)
        {
            Report("请先停止以下账号并关闭其设置窗口，等待后台进程退出后再删除：" + string.Join("、", blocked));
            return;
        }
        var names = _accounts.Where(account => ids.Contains(account.InstanceId))
            .Select(account => account.AccountName + (string.IsNullOrWhiteSpace(account.CharacterName) ? "" : " / " + account.CharacterName));
        var message = $"确定删除以下 {ids.Count} 个账号的配置吗？\n\n{string.Join("\n", names)}\n\n相关路径、方案、日志和授权文件将保留。";
        var confirmed = confirm?.Invoke(message) ?? MessageBox.Show(this, message, "确认删除账号",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        if (!confirmed) return;
        _operations.Token.ThrowIfCancellationRequested();
        // Read the latest persisted settings so deleting one account cannot overwrite edits to another.
        var loaded = await _workspace.Accounts.LoadAllAsync(_operations.Token);
        if (!loaded.Success || loaded.Value is null) throw new InvalidOperationException(loaded.Error);
        var next = loaded.Value.Where(account => !ids.Contains(account.InstanceId)).ToList();
        // SaveAccountsAsync rechecks running/background processes after the confirmation dialog.
        await _workspace.SaveAccountsAsync(next, _operations.Token);
        _accounts = next;
        RefreshRows();
        Report($"已删除 {loaded.Value.Count - next.Count} 个账号配置；相关资料文件已保留。");
    }

    private async Task OpenSettingsAsync(string id)
    {
        if (_configurationGate.CurrentCount == 0) throw new InvalidOperationException("正在修改账号配置，请完成当前操作后再试。");
        var account = _accounts.Single(a => a.InstanceId == id);
        using var form = CreateAccountSettingsForm(account);
        form.StartPosition = FormStartPosition.CenterScreen;
        form.BeginAccountSettingsSave = BeginSettingsSave;
        form.AccountConfigurationSaved += saved =>
        {
            _accounts = _workspace.Processes.Snapshot().Select(v => v.Config.InstanceId == saved.InstanceId ? saved : v.Config).ToList();
            _workspace.Processes.UpdateAccounts(_accounts);
            RefreshRows();
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed()
        {
            if (closed.TrySetResult()) _settingsWindows.Remove(id);
        }
        form.FormClosed += (_, _) => OnClosed();
        form.Disposed += (_, _) => OnClosed();
        _settingsWindows.Add(id, form);
        form.Show();
        await closed.Task;
        if (_operations.IsClosing || IsDisposed) return;
        try { await ReloadAccountsAsync(); }
        finally
        {
            if (!_operations.IsClosing && !IsDisposed &&
                _workspace.Processes.Snapshot().Any(view => view.Config.InstanceId == id && !view.DesiredRunning))
                Check(await _workspace.Processes.ReleaseIdleWorkerAsync(id));
        }
    }

    private AccountSettingsForm CreateAccountSettingsForm(AccountConfig account) =>
        new(account.AccountName, _workspace.Processes.RuntimeFor(account.InstanceId), _workspace.Accounts,
            _workspace.Paths, _workspace.Profiles, new WindowsFolderLauncher(), _workspace.Options.PathLibraryDirectory,
            account.CharacterName, _workspace.NameListsFor(account), _workspace.RadarMapsFor(account),
            async settings =>
            {
                await ReloadAccountsAsync();
                return await _workspace.Processes.StartAsync(account.InstanceId, cancellationToken: _operations.Token,
                    standaloneShopSettings: settings);
            },
            async settings =>
            {
                await ReloadAccountsAsync();
                return await _workspace.Processes.StartAsync(account.InstanceId, cancellationToken: _operations.Token,
                    groceryShopSettings: settings);
            }, _workspace.AdvancedSkillProfiles);

    private async Task ReloadAccountsAsync()
    {
        var token = _operations.Token;
        await _configurationGate.WaitAsync(token);
        try
        {
            var accounts = await _workspace.LoadConfiguredAccountsAsync(token);
            token.ThrowIfCancellationRequested();
            _workspace.Processes.UpdateAccounts(accounts);
            _accounts = accounts.ToList(); RefreshRows();
        }
        finally { _configurationGate.Release(); }
    }

    private async Task EditHardwareAsync(string? id)
    {
        if (!_initialized) return;
        var existing = _accounts.FirstOrDefault(a => a.InstanceId == id);
        if (id is not null && !await PrepareHardwareEditingAsync(id)) return;
        var draft = existing?.Clone() ?? new AccountConfig { InstanceId = Guid.NewGuid().ToString("D"), AccountName = "账号" + (_accounts.Count + 1), ScriptSettings = new() };
        var devices = Infrastructure.Hardware.SavedHardwareBindingPolicy.ForEditor(_workspace.Hardware.ListDevices(), _accounts);
        using var form = new AccountHardwareForm(draft, devices, async (config, cancellationToken) =>
        {
            _workspace.Processes.UpdateAccounts(_accounts.Where(a => a.InstanceId != config.InstanceId).Append(config).ToArray());
            return await _workspace.Processes.VerifyHardwareAsync(config, cancellationToken);
        }, async (config, owner) =>
        {
            if (!_accounts.Any(a => a.InstanceId == config.InstanceId))
            {
                // Activation creates durable credentials. Keep the account identity even if setup is cancelled.
                var pending = new AccountConfig { InstanceId = config.InstanceId, AccountName = config.AccountName, ScriptSettings = new() };
                var withPending = _accounts.Append(pending).ToList();
                await _workspace.SaveAccountsAsync(withPending, _operations.Token);
                _accounts = withPending;
                Report("已建立待配置账号；取消硬件设置也会保留其授权。");
            }
            await using var coordinator = _workspace.CreateLicenseCoordinator(config);
            var state = await coordinator.InitializeAsync(_operations.Token);
            if (state.Kind == LicenseRuntimeStateKind.ActivationRequired)
            { using var activation = new LicenseActivationForm(coordinator, state); activation.ShowDialog(owner); }
            if (!coordinator.IsAuthorized) throw new InvalidOperationException(LicenseUiText.Describe(coordinator.State));
        }, () => Infrastructure.Hardware.SavedHardwareBindingPolicy.ForEditor(_workspace.Hardware.ListDevices(), _accounts),
            () => _workspace.HardwareAvailability(draft.InstanceId),
            _workspace.TestDmaConnectionAsync, _workspace.TestKmBoxConnectionAsync);
        try
        {
            if (form.ShowDialog(this) != DialogResult.OK) return;
            var next = _accounts.Where(a => a.InstanceId != draft.InstanceId).Append(form.Config).ToList();
            await _workspace.SaveHardwareDraftAsync(next, _operations.Token); _accounts = next; Report("账号配置已保存。");
            _discoveryMessages.Remove(draft.InstanceId);
        }
        finally { _workspace.Processes.UpdateAccounts(_accounts); RefreshRows(); }
    }

    private async Task<bool> PrepareHardwareEditingAsync(string id)
    {
        var view = _workspace.Processes.Snapshot().Single(v => v.Config.InstanceId == id);
        if (!view.DesiredRunning && !view.WorkerProcessId.HasValue) return true;
        if (view.Worker?.IsRunning == true && MessageBox.Show(this,
                $"需要先停止“{view.Config.AccountName}”，才能编辑设备或测试读取角色。\n\n现在停止此账号并打开设备设置？",
                "设备与角色", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return false;
        Report($"正在停止 {view.Config.AccountName} 并释放设备，随后打开角色测试…");
        Check(await _workspace.Processes.StopAsync(id));
        _operations.Token.ThrowIfCancellationRequested();
        RefreshRows();
        return true;
    }

    private async Task AuthorizeSelectedAsync()
    {
        var id = SelectedId(); if (id is null) return;
        var view = _workspace.Processes.Snapshot().Single(v => v.Config.InstanceId == id);
        if (view.DesiredRunning || view.WorkerProcessId.HasValue) throw new InvalidOperationException("请先停止此账号，再修改授权。");
        await using var coordinator = _workspace.CreateLicenseCoordinator(view.Config);
        var state = await coordinator.InitializeAsync(_operations.Token);
        if (state.Kind == LicenseRuntimeStateKind.ActivationRequired)
        { using var form = new LicenseActivationForm(coordinator, state); form.ShowDialog(this); }
        Report(LicenseUiText.Describe(coordinator.State));
    }

    private Task OpenLogsAsync()
    {
        var view = _workspace.Processes.Snapshot().FirstOrDefault(v => v.Config.InstanceId == SelectedId());
        if (view is not null) { Directory.CreateDirectory(view.LogDirectory); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(view.LogDirectory) { UseShellExecute = true }); }
        return Task.CompletedTask;
    }

    private void Report(string text) { if (!IsDisposed) _message.Text = text; }
    private void RestoreWindow() { Show(); WindowState = FormWindowState.Normal; Activate(); }
    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (_allowClose) return;
        if (e.CloseReason == CloseReason.WindowsShutDown)
        {
            CloseForSystemShutdown();
            _allowClose = true;
            e.Cancel = false;
            return;
        }
        e.Cancel = true;
        if (e.CloseReason == CloseReason.UserClosing) Hide();
        else _ = ExitAsync();
    }
    private Task ExitAsync() => _exitTask ??= ExitCoreAsync();

    private async Task ExitCoreAsync()
    {
        // Assign _exitTask before a synchronous failure can reset it for a later retry.
        await Task.Yield();
        _exiting = true; _timer.Stop(); Enabled = false;
        var shutdownPending = false;
        try
        {
            if (_workspaceDisposeTask is null)
            {
                foreach (var settings in _settingsWindows.Values.ToArray())
                {
                    CloseOwnedForms(settings);
                    if (!settings.IsDisposed) settings.Close();
                }
                if (_settingsWindows.Count > 0)
                {
                    Report("请先完成设置窗口中的操作或关闭设置窗口，再退出程序。");
                    _exiting = false; Enabled = true;
                    if (_initialized) _timer.Start();
                    _exitTask = null;
                    return;
                }
                _workspace.Processes.BeginShutdown();
                _operations.BeginShutdown();
                CloseOwnedForms(this);
                try { await _operations.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (TimeoutException)
                {
                    _workspace.Logger.Warn("manager.ui.drain_timeout", new Dictionary<string, object?>());
                    shutdownPending = true;
                    await WaitForShutdownAsync(_workspace.Processes.ForceStopAllAsync(), TimeSpan.FromSeconds(5));
                    throw new TimeoutException("界面操作取消后尚未结束，后台已请求停止；请稍后再次退出。");
                }
                var stopping = _workspace.Processes.StopAllAsync();
                try { await WaitForShutdownAsync(stopping, TimeSpan.FromSeconds(15)); }
                catch (TimeoutException)
                {
                    shutdownPending = true;
                    await WaitForShutdownAsync(_workspace.Processes.ForceStopAllAsync(), TimeSpan.FromSeconds(5));
                    throw new TimeoutException("后台停止或停止状态保存尚未完成，请稍后再次退出。");
                }
                var results = await stopping;
                var errors = results.Where(p => !p.Value.Success).ToArray();
                if (errors.Length != 0) throw new InvalidOperationException(string.Join("；", errors.Select(p => p.Key + ": " + p.Value.Error)));
                _workspaceDisposeTask = _workspace.DisposeAsync().AsTask();
            }
            await WaitForShutdownAsync(_workspaceDisposeTask, TimeSpan.FromSeconds(5));
            StartPreparedUpdate();
            _allowClose = true; _tray.Visible = false; Close();
        }
        catch (Exception ex)
        {
            _workspace.Logger.Error("manager.ui.exit_failed", ex);
            if (shutdownPending || _workspaceDisposeTask is not null || !_operations.DrainAsync().IsCompleted)
            {
                Report("退出尚未完成，已暂停新操作；可稍后再次点击退出：" + ex.Message);
                Enabled = true;
                _exitTask = null;
                return;
            }
            _workspace.Processes.CancelShutdown(); _operations.Resume();
            Report("退出未完成：" + ex.Message); _exiting = false; Enabled = true;
            if (_initialized) _timer.Start();
            _exitTask = null;
        }
    }

    private static void CloseOwnedForms(Form owner)
    {
        foreach (var child in owner.OwnedForms)
        {
            // Closing an inner modal dialog lets its parent's pending authorization/verification finish.
            CloseOwnedForms(child);
            if (!child.IsDisposed) child.Close();
        }
    }

    private async Task WaitForShutdownAsync(Task work, TimeSpan timeout)
    {
        try { await work.WaitAsync(timeout); }
        catch (TimeoutException)
        {
            // A native call or file writer may finish after the UI deadline; retain its failure observation.
            _ = work.ContinueWith(task => _workspace.Logger.Error("manager.ui.late_shutdown_failure", task.Exception!),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private void CloseForSystemShutdown()
    {
        _exiting = true; _timer.Stop(); _tray.Visible = false;
        // Windows requires a bounded answer to its shutdown message. Do not cancel system shutdown or await UI continuations.
        try
        {
            _workspace.Processes.BeginShutdown();
            _operations.BeginShutdown();
            var stop = Task.Run(async () =>
            {
                try { await WaitForShutdownAsync(_workspace.Processes.StopAllAsync(), TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (Exception exception) { _workspace.Logger.Error("manager.system_shutdown.stop_failed", exception); }
                await WaitForShutdownAsync(_workspace.Processes.ForceStopAllAsync(), TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            });
            stop.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (Exception exception) { _workspace.Logger.Error("manager.system_shutdown.deadline", exception); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose(); _tray.Dispose(); _operations.Dispose();
            foreach (var settings in _settingsWindows.Values.ToArray()) settings.Dispose();
        }
        base.Dispose(disposing);
    }
}
