using System.Globalization;
using Wow.Application.Accounts;
using Wow.Application.Licensing;
using Wow.Application.Shell;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;
using Wow.Updater;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountManagerForm
{
    private const string ConfigurationBusy = "正在修改配置，请完成当前操作后再试。";
    private readonly ConsoleWorkspace _workspace;
    private readonly MainWindowOperations _operations = new();
    private readonly SemaphoreSlim _configurationGate = new(1);
    private readonly HashSet<Guid> _workerToggles = [];
    private readonly System.Windows.Forms.Timer _bagAlert = new() { Interval = 600 };
    private bool _showBagAlert = true;
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 2000 };
    private readonly System.Windows.Forms.Timer _schedulePoll = new() { Interval = 2000 };
    private NotifyIcon? _tray;
    private PreparedUpdate? _prepared;
    private Guid? _hardwareEditorAccountId;
    private bool _checkingUpdate;
    private bool _closing;
    private bool _mayClose;
    private bool _explicitExit;
    private bool _released;

    private void BindRuntimeEvents()
    {
        _workspace.License.StateChanged += LicenseChanged;
        _bagAlert.Tick += (_, _) =>
        {
            var any = false;
            _showBagAlert = !_showBagAlert;
            foreach (DataGridViewRow row in _grid.Rows)
                if (row.Tag is AccountProfile account && _workspace.Runtime.Get(account.Id).BagReturnStopped)
                {
                    any = true;
                    PaintBagAlert(row, _showBagAlert);
                }
            if (!any)
            {
                _bagAlert.Stop();
                _showBagAlert = true;
            }
        };
        _poll.Tick += async (_, _) => await RefreshWorkersAsync();
        _schedulePoll.Tick += async (_, _) => await TickSchedulesAsync();
        Shown += async (_, _) =>
        {
            await ConfigureAndReportAsync(async token =>
            {
                await ReloadAsync(token);
                return _grid.Rows.Count == 0 ? UiText.Get("点击「添加账号」创建第一条配置。") : UiText.Get("账号配置已载入。");
            });
            await RunUiAsync(async token =>
            {
                var result = await Task.Run(() => UpdateClient.TakeResult(_workspace.InstallRoot), token);
                if (result is not null) SetStatus(TranslateUpdateMessage(result));
                if (_workspace.License.IsAuthorized) return;
                var state = await Task.Run(() => _workspace.License.InitializeAsync(token), token);
                if (_workspace.Product.RequireAuthorization && state.RequiresStop)
                    await _workspace.Runtime.StopAllAsync(token);
            });
            await RefreshWorkersAsync();
            if (!_closing && !IsDisposed) _schedulePoll.Start();
        };
        FormClosed += (_, _) => ReleaseRuntimeEvents();
        Disposed += (_, _) => ReleaseRuntimeEvents();
    }

    private void ReleaseRuntimeEvents()
    {
        if (_released) return;
        _released = true;
        foreach (var radar in _radarWindows.Values.ToArray()) radar.Dispose();
        foreach (var monitor in _combatWindows.Values.ToArray()) monitor.Dispose();
        foreach (var form in _settingsWindows.Values.ToArray()) form.Dispose();
        _workspace.License.StateChanged -= LicenseChanged;
        _bagAlert.Dispose();
        _poll.Dispose();
        _schedulePoll.Dispose();
        if (_tray is not null)
        {
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
        }
        _operations.Dispose();
    }

    private Task RunWorkersAsync(IEnumerable<Guid> ids, bool start, Guid? toggleAccountId = null)
    {
        return RunUiAsync(async token =>
        {
            var selection = ids.ToHashSet();
            var profiles = ProfilesOnScreen().Where(profile => selection.Contains(profile.Id)).ToArray();
            if (profiles.Length == 0) return;
            if (start && profiles.Any(p => p.Id == _combatEditorAccountId))
                throw new InvalidOperationException(UiText.Get(ConfigurationBusy));
            if (toggleAccountId is Guid accountId && !_workerToggles.Add(accountId)) return;
            string[] errors;
            try
            {
                SetStatus(start ? UiText.Get("正在启动后台任务…") : UiText.Get("正在停止后台任务…"));
                if (start) TrackLaunches(profiles, 1);
                errors = await Task.Run(() => _workspace.Schedules.RunBatchAsync(profiles, start, token), token);
            }
            finally
            {
                if (toggleAccountId is Guid completed) _workerToggles.Remove(completed);
                if (start) TrackLaunches(profiles, -1);
            }
            RefreshWorkerRows();
            if (errors.Length > 0)
                SetStatus(UiText.Get(start ? "启动失败。 " : "部分任务未完成。 ") + string.Join(UiText.Get("；"), errors),
                    isError: true);
            else
                SetStatus(start ? UiText.Get("后台任务已启动。") : UiText.Get("后台任务已停止。"));
        });
    }

    private Task TickSchedulesAsync() => RunUiAsync(async token =>
    {
        var profiles = ProfilesOnScreen().Where(profile => profile.Id != _hardwareEditorAccountId &&
            profile.Id != _combatEditorAccountId).ToArray();
        TrackLaunches(profiles, 1);
        try
        {
            await Task.Run(() => Task.WhenAll(_workspace.Schedules.TickAsync(profiles, token),
                _workspace.RestPlans.EnsureAsync(profiles.Where(p => p.Schedule?.OnlineRest != true), _workspace.Logger, token)), token);
        }
        finally { TrackLaunches(profiles, -1); }
    });

    private AccountProfile[] ProfilesOnScreen() => _grid.Rows.Cast<DataGridViewRow>()
        .Select(row => (AccountProfile)row.Tag!).ToArray();

    private async Task RefreshWorkersAsync()
    {
        _poll.Stop();
        await RunUiAsync(async token =>
        {
            var profiles = ProfilesOnScreen();
            if (profiles.Length == 0) return;
            await Task.Run(async () =>
            {
                foreach (var profile in profiles)
                    await _workspace.Runtime.RefreshAsync(profile.Id, token).ConfigureAwait(false);
            }, token);
            RefreshWorkerRows();
        });
        if (!_closing && !IsDisposed) _poll.Start();
    }

    private void RefreshWorkerRows()
    {
        foreach (DataGridViewRow row in _grid.Rows)
            if (row.Tag is AccountProfile account)
                UpdateWorkerRow(row, account);
    }

    private static void PaintBagAlert(DataGridViewRow row, bool show)
    {
        var color = show ? Color.FromArgb(115, 235, 150) : Color.Empty;
        row.DefaultCellStyle.BackColor = color;
        row.DefaultCellStyle.SelectionBackColor = color;
    }

    private void UpdateWorkerRow(DataGridViewRow row, AccountProfile account)
    {
        var worker = _workspace.Runtime.Get(account.Id);
        PaintBagAlert(row, worker.BagReturnStopped && _showBagAlert);
        if (worker.BagReturnStopped) _bagAlert.Start();
        if (_settingsWindows.TryGetValue(account.Id, out var settings) && !settings.IsDisposed)
            settings.UpdateSettingsReceipt(worker);
        var character = worker.Active ? worker.Character : null;
        var kills = worker.Active ? worker.KillCount : null;
        var deaths = worker.Active ? worker.DeathCount : null;
        TimeSpan? elapsed = worker.Active && worker.Started is { } started ? DateTimeOffset.UtcNow - started : null;
        var level = character?.Level?.ToString(CultureInfo.InvariantCulture) ?? "—";
        var name = character?.Name ?? account.CharacterName;
        SetValue("role", $"{level} | {CharacterClassName(character?.ClassId)} | {(string.IsNullOrWhiteSpace(name) ? "—" : name)}");
        var pendingSchedule = !worker.BagReturnStopped && !worker.Active && _workspace.Schedules.HasPendingWork(account.Id);
        var state = pendingSchedule ? UiText.Get("定时任务执行中或等待重试") : FormatActivity(worker, DateTimeOffset.UtcNow);
        SetValue("state", state);
        if (_radarWindows.TryGetValue(account.Id, out var radar)) radar.UpdateAccountState(state);
        if (settings is { IsDisposed: false }) settings.UpdateRadarState(state);
        SetValue(WalletColumn, character?.WalletCopper is { } copper
            ? UiText.Format("{0}金{1}银{2}铜", copper / 10000, copper / 100 % 100, copper % 100)
            : "—");
        SetValue(KillCountColumn, kills?.ToString(CultureInfo.InvariantCulture) ?? "—");
        SetValue(KillsPerHourColumn, kills is { } count && elapsed is { TotalHours: > 0 } running
            ? (count / running.TotalHours).ToString("0", CultureInfo.InvariantCulture) : "—");
        SetValue(RunDurationColumn, FormatRunDuration(elapsed));
        SetValue(DeathCountColumn, deaths?.ToString(CultureInfo.InvariantCulture) ?? "—");
        SetValue(WorkerToggleColumn, worker.Active || pendingSchedule);

        void SetValue(string name, object value)
        {
            var cell = row.Cells[name];
            if (!Equals(cell.Value, value)) cell.Value = value;
        }
    }

    internal static string FormatActivity(AccountWorkerView worker, DateTimeOffset now)
    {
        if (!worker.Active || worker.Activity is not { Name.Length: > 0 } activity)
            return UiText.Get(worker.Status);
        var duration = now > activity.Since ? now - activity.Since : TimeSpan.Zero;
        var timer = duration.TotalHours >= 1 ? FormatRunDuration(duration) :
            duration.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        return $"{UiText.Get(activity.Name)} {timer}";
    }

    private static string FormatRunDuration(TimeSpan? elapsed)
    {
        if (elapsed is not { } duration) return "—";
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
        return string.Create(CultureInfo.InvariantCulture, $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}");
    }

    internal static string CharacterClassName(byte? classId) => UiText.Get(classId switch
    {
        1 => "战士",
        2 => "圣骑士",
        3 => "猎人",
        4 => "潜行者",
        5 => "牧师",
        6 => "死亡骑士",
        7 => "萨满祭司",
        8 => "法师",
        9 => "术士",
        10 => "武僧",
        11 => "德鲁伊",
        12 => "恶魔猎手",
        13 => "唤魔师",
        _ => "—"
    });

    private async Task RunUiAsync(Func<CancellationToken, Task> action)
    {
        try { await _operations.RunAsync(action); }
        catch (OperationCanceledException) when (_operations.IsClosing || IsDisposed) { }
        catch (Exception error)
        {
            _workspace.Logger.Error("manager.operation_failed", error);
            if (!IsDisposed) SetStatus(UiText.Get(error.Message), isError: true);
        }
    }

    private void SetStatus(string text, bool isError = false)
    {
        _status.ForeColor = isError ? SettingsPalette.Danger : SettingsPalette.Muted;
        _status.Text = text;
    }

    internal Task RunConfigurationAsync(Func<CancellationToken, Task> action) => ConfigureAndReportAsync(async token =>
    {
        await action(token);
        return null;
    });

    private Task ConfigureAndReportAsync(Func<CancellationToken, Task<string?>> action) => RunUiAsync(async token =>
    {
        string? result = null;
        await WithConfigurationGateAsync(async () => result = await action(token), token);
        if (result is not null && !IsDisposed) SetStatus(result);
    });

    private async Task WithConfigurationGateAsync(Func<Task> action, CancellationToken token)
    {
        if (!await _configurationGate.WaitAsync(0, token))
            throw new InvalidOperationException(UiText.Get(ConfigurationBusy));
        try { await action(); }
        finally { _configurationGate.Release(); }
    }

    private void LicenseChanged(object? sender, LicenseStateChangedEventArgs e)
    {
        if (!IsHandleCreated || IsDisposed || !_workspace.Product.RequireAuthorization || !e.State.RequiresStop) return;
        try
        {
            BeginInvoke(new Action(async () => await RunUiAsync(async token =>
            {
                await _workspace.Runtime.StopAllAsync(token);
                RefreshWorkerRows();
                SetStatus(LicenseUiText.FormatStatus(e.State) + UiText.Get("，后台任务已停止。"), isError: true);
            })));
        }
        catch (InvalidOperationException) when (IsDisposed || !IsHandleCreated) { }
    }

    private Task OpenAccountLogsAsync()
    {
        if (SelectedAccount is not { } account) return Task.CompletedTask;
        var directory = _workspace.Paths.WorkerLogs(account.Id);
        return RunUiAsync(token => Task.Run(() => OpenFolder(directory), token));
    }

    private void OpenFolder(string directory)
    {
        var result = _folders.Open(directory);
        if (!result.Success) throw new InvalidOperationException(result.Error);
    }

    private async Task ShowGlobalSettings(CancellationToken token)
    {
        var hardwareOpened = false;
        using var settings = new GlobalSettingsDialog(_workspace.Product.ProductName, _workspace.CurrentSettings,
            owner => { ManageHardware(owner); hardwareOpened = true; },
            () => OpenFolder(_workspace.Paths.Config), () => OpenFolder(_workspace.Paths.Logs),
            owner =>
            {
                var state = _workspace.License.State;
                if (state.IsAuthorized)
                    ThemedMessage.Show(owner, LicenseUiText.FormatStatus(state), _workspace.Product.ProductName);
                else
                {
                    using var action = new LicenseActivationForm(_workspace.License, state, _workspace.Product.ProductName);
                    OwnedDialogs.Show(action, owner);
                }
            }, _workspace.SaveSettings, _workspace.NavigationClient.ReadConfiguredDirectory(), _workspace.NavigationClient.Save);
        if (OwnedDialogs.Show(settings, this) == DialogResult.OK &&
            UiText.Language != _workspace.CurrentSettings.UiLanguage)
        {
            UiText.Language = _workspace.CurrentSettings.UiLanguage;
            ApplyLanguage();
            SetStatus(UiText.Get("语言设置已保存。"));
        }
        if (hardwareOpened) await ReloadAsync(token);
    }

    private async Task CheckForUpdateAsync()
    {
        if (_checkingUpdate || _closing) return;
        _checkingUpdate = true;
        SetStatus(UiText.Get("正在检查更新…"));
        try
        {
            await RunUiAsync(async token =>
            {
                var progress = new Progress<string>(message =>
                {
                    if (!IsDisposed) SetStatus(TranslateUpdateMessage(message));
                });
                _prepared = await Task.Run(() => UpdateClient.PrepareAsync(_workspace.InstallRoot, _workspace.AssemblyVersion,
                    ((IProgress<string>)progress).Report, token), token);
                if (_prepared is not { } update) { SetStatus(UiText.Get("当前已经是最新版本。")); return; }
                if (ThemedMessage.Show(this, UiText.Format("安装版本 {0}？安装前会关闭后台任务，安装后会重新打开主界面。", update.Version),
                        _workspace.Product.ProductName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    return;
                DiscardUpdate();
                SetStatus(UiText.Get("已取消安装。"));
            });
            if (_prepared is not null && !_closing) ExitApplication();
        }
        finally { _checkingUpdate = false; }
    }

    private static string TranslateUpdateMessage(string message)
    {
        const string download = "正在下载版本 ";
        const string installed = "已更新到 ";
        if (message.StartsWith(download, StringComparison.Ordinal) && message.EndsWith('…'))
            return UiText.Format("正在下载版本 {0}…", message[download.Length..^1]);
        if (message.StartsWith(installed, StringComparison.Ordinal) && message.EndsWith('。'))
            return UiText.Format("已更新到 {0}。", message[installed.Length..^1]);
        return UiText.Get(message);
    }

    private void ExitApplication()
    {
        _explicitExit = true;
        Close();
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (_mayClose) { base.OnFormClosing(e); return; }
        if (!_explicitExit && e.CloseReason == CloseReason.UserClosing && _workspace.CurrentSettings.CloseToTray)
        {
            e.Cancel = true;
            MoveToTray();
            return;
        }
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        SetStatus(UiText.Get("正在退出程序…"));
        Enabled = false;
        _poll.Stop();
        _schedulePoll.Stop();
        _operations.BeginShutdown();
        try
        {
            OwnedDialogs.CloseDescendants(this);
            foreach (var radar in _radarWindows.Values.ToArray())
            {
                OwnedDialogs.CloseDescendants(radar);
                if (!radar.IsDisposed) radar.Close();
            }
            foreach (var form in _settingsWindows.Values.ToArray())
            {
                OwnedDialogs.CloseDescendants(form);
                if (!form.IsDisposed) form.Close();
            }
            await _operations.DrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.Run(() => _workspace.Runtime.StopAllAsync(deadline.Token), deadline.Token);
            if (_prepared is { } update)
            {
                UpdateClient.LaunchInstaller(_workspace.InstallRoot, update, _workspace.AssemblyVersion);
                _prepared = null;
            }
            _mayClose = true;
            BeginInvoke(new Action(Close));
        }
        catch (Exception error)
        {
            DiscardUpdate();
            _workspace.Logger.Error("manager.shutdown_failed", error);
            SetStatus(UiText.Get(error.Message), isError: true);
            Enabled = true;
            _explicitExit = _closing = false;
            if (_operations.DrainAsync().IsCompleted)
            {
                _operations.Resume();
                _poll.Start();
                _schedulePoll.Start();
            }
        }
    }

    private void DiscardUpdate()
    {
        if (_prepared is not { } update) return;
        _prepared = null;
        try { UpdateClient.Discard(_workspace.InstallRoot, update); }
        catch (Exception error) { _workspace.Logger.Error("manager.update_discard_failed", error); }
    }

    private void MoveToTray()
    {
        if (_tray is null)
        {
            _tray = new NotifyIcon { Icon = DesktopTheme.ApplicationIcon,
                Text = _workspace.Product.ProductName[..Math.Min(_workspace.Product.ProductName.Length, 63)] };
            var menu = DesktopTheme.Menu();
            menu.Items.Add(UiText.Get("还原窗口"), null, (_, _) => RestoreFromTray());
            menu.Items.Add(UiText.Get("退出程序"), null, (_, _) => ExitApplication());
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (_, _) => RestoreFromTray();
        }
        _tray.Visible = true;
        Hide();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        if (_tray is not null) _tray.Visible = false;
    }
}
