using Wow.Application.Licensing;
using Wow.Application.Shell;
using Wow.Core.Accounts;
using Wow.Desktop.Shared;
using Wow.Updater;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountManagerForm
{
    private readonly ConsoleWorkspace _workspace;
    private readonly MainWindowOperations _operations = new();
    private readonly SemaphoreSlim _configurationGate = new(1);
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
        _poll.Tick += async (_, _) => await RefreshWorkersAsync();
        _schedulePoll.Tick += async (_, _) => await TickSchedulesAsync();
        Shown += async (_, _) =>
        {
            await ConfigureAndReportAsync(async token =>
            {
                await ReloadAsync(token);
                return _grid.Rows.Count == 0 ? "点击「添加账号」创建第一条配置。" : "账号配置已载入。";
            });
            await RunUiAsync(async token =>
            {
                var result = await Task.Run(() => UpdateClient.TakeResult(_workspace.InstallRoot), token);
                if (result is not null) _status.Text = result;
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
        _workspace.License.StateChanged -= LicenseChanged;
        _poll.Dispose();
        _schedulePoll.Dispose();
        if (_tray is not null)
        {
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
        }
        _operations.Dispose();
    }

    private async Task RunWorkersAsync(IEnumerable<Guid> ids, bool start)
    {
        await RunUiAsync(async token =>
        {
            var selection = ids.ToHashSet();
            var profiles = ProfilesOnScreen().Where(profile => selection.Contains(profile.Id)).ToArray();
            if (profiles.Length == 0) return;
            _status.Text = start ? "正在启动后台任务…" : "正在停止后台任务…";
            var errors = await Task.Run(() => _workspace.Schedules.RunBatchAsync(profiles, start, token), token);
            RefreshWorkerRows();
            _status.Text = errors.Length > 0 ? "部分任务未完成。 " + string.Join("；", errors)
                : start ? "后台任务已启动。" : "后台任务已停止。";
        });
    }

    private Task TickSchedulesAsync() => RunUiAsync(token =>
    {
        var profiles = ProfilesOnScreen().Where(profile => profile.Id != _hardwareEditorAccountId).ToArray();
        return Task.Run(() => _workspace.Schedules.TickAsync(profiles, token), token);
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
            {
                var status = _workspace.Runtime.Get(account.Id).Status;
                if (!Equals(row.Cells["state"].Value, status)) row.Cells["state"].Value = status;
            }
    }

    private async Task RunUiAsync(Func<CancellationToken, Task> action)
    {
        try { await _operations.RunAsync(action); }
        catch (OperationCanceledException) when (_operations.IsClosing || IsDisposed) { }
        catch (Exception error)
        {
            _workspace.Logger.Error("manager.operation_failed", error);
            if (!IsDisposed) _status.Text = error.Message;
        }
    }

    internal Task RunConfigurationAsync(Func<CancellationToken, Task> action) => ConfigureAndReportAsync(async token =>
    {
        await action(token);
        return null;
    });

    private Task ConfigureAndReportAsync(Func<CancellationToken, Task<string?>> action) => RunUiAsync(async token =>
    {
        if (!await _configurationGate.WaitAsync(0, token))
            throw new InvalidOperationException("正在修改配置，请完成当前操作后再试。");
        string? result;
        try { result = await action(token); }
        finally { _configurationGate.Release(); }
        if (result is not null && !IsDisposed) _status.Text = result;
    });

    private void LicenseChanged(object? sender, LicenseStateChangedEventArgs e)
    {
        if (!IsHandleCreated || IsDisposed || !_workspace.Product.RequireAuthorization || !e.State.RequiresStop) return;
        try
        {
            BeginInvoke(new Action(async () => await RunUiAsync(async token =>
            {
                await _workspace.Runtime.StopAllAsync(token);
                RefreshWorkerRows();
                _status.Text = LicenseUiText.FormatStatus(e.State) + "，后台任务已停止。";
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
            }, _workspace.SaveSettings);
        OwnedDialogs.Show(settings, this);
        if (hardwareOpened) await ReloadAsync(token);
    }

    private async Task CheckForUpdateAsync()
    {
        if (_checkingUpdate || _closing) return;
        _checkingUpdate = true;
        _status.Text = "正在检查更新…";
        try
        {
            await RunUiAsync(async token =>
            {
                var progress = new Progress<string>(message => { if (!IsDisposed) _status.Text = message; });
                _prepared = await Task.Run(() => UpdateClient.PrepareAsync(_workspace.InstallRoot, _workspace.AssemblyVersion,
                    ((IProgress<string>)progress).Report, token), token);
                if (_prepared is not { } update) { _status.Text = "当前已经是最新版本。"; return; }
                if (ThemedMessage.Show(this, $"安装版本 {update.Version}？安装前会关闭后台任务，安装后会重新打开主界面。",
                        _workspace.Product.ProductName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    return;
                DiscardUpdate();
                _status.Text = "已取消安装。";
            });
            if (_prepared is not null && !_closing) ExitApplication();
        }
        finally { _checkingUpdate = false; }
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
        _status.Text = "正在退出程序…";
        Enabled = false;
        _poll.Stop();
        _schedulePoll.Stop();
        _operations.BeginShutdown();
        try
        {
            OwnedDialogs.CloseDescendants(this);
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
            _status.Text = error.Message;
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
            menu.Items.Add("还原窗口", null, (_, _) => RestoreFromTray());
            menu.Items.Add("退出程序", null, (_, _) => ExitApplication());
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
