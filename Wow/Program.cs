using Hardware.Dma;
using System.Text.Json;
using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Desktop.Accounts;
using Wow.Desktop.Hardware;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Licensing;
using Wow.Infrastructure.Processes;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.WorkerProcesses;
using Wow.Updater;

namespace Wow;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--probe-ft601", var endpoint])
        {
            try { return Ft601TransportProbe.OpenAndClose(DmaReadEndpoint.Parse(endpoint)); }
            catch (ArgumentException) { return Ft601TransportProbe.InvalidEndpoint; }
        }
        if (args is [WowRoutePositionProbe.Command or WowRoutePositionProbe.StreamCommand or WowMonsterProbe.Command, var probeEndpoint])
        {
            Console.SetIn(new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8));
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
            return args[0] == WowMonsterProbe.Command ? WowMonsterProbe.Run(probeEndpoint)
                : WowRoutePositionProbe.Run(probeEndpoint, stream: args[0] == WowRoutePositionProbe.StreamCommand);
        }

        var root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var paths = WowDataPaths.Current;
        var desktop = args.Length == 0 || args is ["--hardware"];
        ConsoleWorkspace? workspace = null;
        try
        {
            if (args is ["--decode-log", var input, var output])
            {
                FileLogCodec.DecodeFile(input, output);
                return 0;
            }
            if (args is ["--pick-key"] or ["--pick-key", _])
            {
                ApplicationConfiguration.Initialize();
                using var picker = new KeyboardPickerDialog(args.Length == 2 ? args[1] : null);
                if (picker.ShowDialog() != DialogResult.OK) return 2;
                Console.WriteLine(picker.SelectedKey);
                return 0;
            }
            var product = ProductConfiguration.Load(root);
            if (args is ["--update-probe", var job])
            {
                var probePaths = new WowDataPaths(UpdateClient.VerifyProbeJob(root, job));
                ApplicationConfiguration.Initialize();
                workspace = new ConsoleWorkspace(root, probePaths, product);
                using var probe = CreateForm(workspace, hardwareOnly: false);
                _ = probe.Handle;
                return 0;
            }
            var serviceEnvironment = new WowServiceEnvironment();
            paths = serviceEnvironment.ResolvePaths(root, product);

            if (args is ["--worker", var launch, var expectedPipe])
                return RunWorker(launch, paths, product, expectedPipe, serviceEnvironment.FileLoggingOverride);
            if (args is ["--device-id"])
            {
                var identity = new WindowsDeviceIdentityProvider(product.PackageId).GetDeviceHash();
                if (!identity.Success) throw new InvalidOperationException(identity.Error);
                Console.WriteLine(identity.Value);
                return 0;
            }
            if (args is ["--list-processes", var name])
            {
                Console.WriteLine(JsonSerializer.Serialize(new WindowsProcessResolver(new WindowsProcessResolverOptions())
                    .ListTargets(name)));
                return 0;
            }
            if (args is ["--discover-devices"])
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                Console.WriteLine(JsonSerializer.Serialize(new WindowsHardwareDevices()
                    .DiscoverAsync(timeout.Token).GetAwaiter().GetResult()));
                return 0;
            }

            var commandWorker = args is ["--worker-start" or "--worker-status" or "--worker-stop", _];
            if (!desktop && !commandWorker) return 2;
            if (!UpdateClient.ManagerCanStart(root))
                throw new InvalidOperationException("有更新正在安装或等待恢复，请运行 " + product.InstallerExecutable + "。");

            using var manager = new Mutex(false, @"Local\WOWwow.Manager." + WorkerProcessFiles.Identity(paths.Root), out var first);
            if (!first) throw new InvalidOperationException("这个数据目录已有主界面或管理命令正在运行。");
            if (!UpdateClient.ManagerCanStart(root))
                throw new InvalidOperationException("更新已开始，客户端稍后自动打开。");
            if (commandWorker && args[0] == "--worker-start" && product.RequireAuthorization)
                throw new InvalidOperationException("启用授权的后台任务请从主界面启动，主界面负责续期。");

            workspace = new ConsoleWorkspace(root, paths, product, serviceEnvironment: serviceEnvironment);
            if (commandWorker)
            {
                ChildProcess.KeepStandardHandlesLocal();
                if (!Guid.TryParse(args[1], out var id) || id == Guid.Empty) return 2;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var runtime = workspace.Runtime;
                if (args[0] == "--worker-start") runtime.StartAsync(id, timeout.Token).GetAwaiter().GetResult();
                if (args[0] == "--worker-stop") runtime.StopAsync(id, timeout.Token).GetAwaiter().GetResult();
                runtime.RefreshAsync(id, timeout.Token).GetAwaiter().GetResult();
                Console.WriteLine(JsonSerializer.Serialize(runtime.Get(id)));
                return 0;
            }

            ApplicationConfiguration.Initialize();
            System.Windows.Forms.Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using var form = CreateForm(workspace, hardwareOnly: args is ["--hardware"]);
            System.Windows.Forms.Application.Run(form);
            return 0;
        }
        catch (Exception error)
        {
            if (workspace is not null) workspace.Logger.Error("manager.unhandled_failure", error);
            else if (desktop) WriteStartupError(paths, error);
            if (desktop) ThemedMessage.Show(null, error.Message, "启动错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            if (workspace is not null)
            {
                try { workspace.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(); }
                catch (Exception error) { WriteStartupError(paths, error); }
            }
        }
    }

    private static Form CreateForm(ConsoleWorkspace workspace, bool hardwareOnly)
    {
        var guard = workspace.Product.HonorRoadhogHardwareLocks ? new DeviceProbeGuard()
            : new DeviceProbeGuard(Path.Combine(workspace.Paths.Root, "device-leases.json"), sharedRoadhogLocks: false);
        var hardware = new JsonHardwareProfileStore(workspace.Paths.Hardware);
        var accounts = new JsonAccountProfileStore(workspace.Paths.Accounts);
        var setup = new HardwareSetup(hardware,
            new WindowsHardwareDevices(Path.Combine(workspace.InstallRoot, workspace.Product.ClientExecutable), guard),
            () => AccountSetup.ReadDmaOccupancy(accounts, hardware, workspace.Runtime));
        var executable = Path.Combine(workspace.InstallRoot, workspace.Product.ClientExecutable);
        var snapshots = new DmaGameSnapshotReader(setup, guard, executable);
        var routeExecutor = new DmaRouteExecutor(snapshots, guard, executable);
        return hardwareOnly ? new HardwareForm(setup) { Text = workspace.Product.ProductName + " · 硬件配置" }
            : new AccountManagerForm(new AccountSetup(accounts, setup, new WindowsLoginPasswordProtector()), setup, workspace,
                snapshots.ReadPositionAsync, routeExecutor.ExecuteAsync, snapshots.ReadMonstersAsync);
    }

    private static int RunWorker(string launch, WowDataPaths paths, ProductConfiguration product, string expectedPipe,
        bool? loggingOverride)
    {
        var file = Path.GetFullPath(launch);
        var folder = Path.GetDirectoryName(file)!;
        if (!string.Equals(Path.GetDirectoryName(folder), paths.Workers, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileName(folder), "N", out var workerId) || Path.GetFileName(file) != "launch.json")
            throw new InvalidDataException("后台启动配置不在当前数据目录。");
        var settings = new WorkerLogSettings(paths, workerId, loggingOverride);
        using var logger = new FileAppLogger(paths.WorkerLogs(workerId), globalSettings: settings.Read);
        try
        {
            return WorkerProcessHost.RunAsync(file, (_, token) =>
            {
                if (product.RequireAuthorization && !WorkerAuthorization.CanRun(paths.Root))
                    throw new InvalidOperationException("主界面的授权会话已结束。");
                return Task.Delay(100, token);
            }, logger,
                TimeSpan.FromSeconds(2), expectedProduct: product.PackageId, expectedPipe: expectedPipe).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            logger.Error("worker.unhandled_failure", error);
            throw;
        }
    }

    private static void WriteStartupError(WowDataPaths paths, Exception error)
    {
        try
        {
            using var log = new FileAppLogger(paths.Logs);
            log.Error("manager.startup_failed", error);
        }
        catch { }
    }
}
