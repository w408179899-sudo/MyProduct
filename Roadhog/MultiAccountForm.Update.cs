using Roadhog.Infrastructure.WorkerProcesses;
using Roadhog.Updater;

namespace Roadhog;

public sealed partial class MultiAccountForm
{
    private PreparedUpdate? _preparedUpdate;
    private bool _checkingUpdate;
    private static string AssemblyVersion => typeof(MultiAccountForm).Assembly.GetName().Version!.ToString();

    internal static string[] AccountsBlockingUpdate(IEnumerable<AccountProcessView> accounts) =>
        accounts.Where(account => account.DesiredRunning || account.WorkerProcessId.HasValue || account.Worker?.IsRunning == true)
            .Select(account => account.Config.AccountName).ToArray();

    private void RequireUpdateReady()
    {
        var running = AccountsBlockingUpdate(_workspace.Processes.Snapshot());
        if (running.Length != 0)
            throw new InvalidOperationException("请先停止以下账号并等待后台退出：" + string.Join("、", running));
        if (_settingsWindows.Count != 0 || _discoveryCancellation is not null)
            throw new InvalidOperationException("请先关闭账号设置并等待设备识别结束，再更新。");
    }

    private async Task UpdateVersionAsync()
    {
        if (_checkingUpdate || _exiting || _operations.IsClosing || IsDisposed)
            return;
        if (!_initialized)
        {
            Report("账号配置尚未加载完成，请稍后再更新。");
            return;
        }

        _checkingUpdate = true;
        try
        {
            RequireUpdateReady();
            var root = AppContext.BaseDirectory;
            if (!File.Exists(Path.Combine(root, "Roadhog.Updater.exe")))
                throw new InvalidOperationException("客户端缺少 Roadhog.Updater.exe，请安装带更新功能的完整包。");
            Enabled = false;
            IProgress<string> status = new Progress<string>(Report);
            _preparedUpdate = await UpdateClient.PrepareAsync(root, AssemblyVersion, status.Report, _operations.Token);
            if (_preparedUpdate is null)
            {
                Report($"当前已是最新版本（{UpdateClient.InstalledVersion(root, AssemblyVersion)}）。");
                return;
            }
            RequireUpdateReady();
            Report($"已下载 {_preparedUpdate.Version}，正在退出并交给更新器安装…");
            // The button runs outside the UI operation tracker so exit can drain pending operations.
            await ExitAsync();
        }
        catch (OperationCanceledException)
        {
            Report("更新检查已取消或下载超时。");
        }
        catch (Exception error)
        {
            _workspace.Logger.Error("manager.update.prepare_failed", error);
            Report("更新未开始：" + error.Message);
        }
        finally
        {
            DiscardPreparedUpdate();
            _checkingUpdate = false;
            if (!_exiting && !IsDisposed)
                Enabled = true;
        }
    }

    private void StartPreparedUpdate()
    {
        if (_preparedUpdate is not { } update)
            return;
        try
        {
            UpdateClient.LaunchInstaller(AppContext.BaseDirectory, update, AssemblyVersion);
            _preparedUpdate = null; // The updater now owns the staged files.
        }
        catch (Exception error)
        {
            _workspace.Logger.Error("manager.update.launch_failed", error);
            DiscardPreparedUpdate();
            MessageBox.Show(this, "无法启动更新器，请重新打开客户端后再试。\n" + error.Message, "Roadhog 更新");
        }
    }

    private void DiscardPreparedUpdate()
    {
        if (_preparedUpdate is not { } update)
            return;
        _preparedUpdate = null;
        try { UpdateClient.Discard(AppContext.BaseDirectory, update); }
        catch (Exception error) { _workspace.Logger.Error("manager.update.discard_failed", error); }
    }

    private void ReportUpdateResult()
    {
        try
        {
            if (UpdateClient.TakeResult(AppContext.BaseDirectory) is { } result)
                Report(result);
        }
        catch (Exception error) { _workspace.Logger.Error("manager.update.result_failed", error); }
    }
}
