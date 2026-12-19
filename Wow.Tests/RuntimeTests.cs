using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Hardware.Dma;
using Wow.Application.Licensing;
using Wow.Application.Accounts;
using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Configuration;
using Wow.Core.Diagnostics;
using Wow.Core.Hardware;
using Wow.Core.Licensing;
using Wow.Core.Localization;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Licensing;
using Wow.Infrastructure.Processes;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Tests;

internal static class RuntimeTests
{
    public static async Task ConfigurationAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-config-");
        try
        {
            var path = Path.Combine(root.FullName, "settings.json");
            await File.WriteAllTextAsync(path, """{"closeToTray":true}""");
            var store = new JsonManagerSettingsStore(path);
            var legacy = store.Load();
            Require(legacy.CloseToTray && legacy.EnableFileLogging, "Legacy settings preserve user choice and apply new defaults.");
            store.Save(legacy with { LogRetentionHours = 72, EnableFileLogging = false });
            using var oldReader = AtomicJsonFile.OpenRead(path);
            store.Save(legacy with { LogRetentionHours = 24 });
            using var old = await JsonDocument.ParseAsync(oldReader);
            Require(old.RootElement.GetProperty("profiles")[0].GetProperty("logRetentionHours").GetInt32() == 72 &&
                store.Load().LogRetentionHours == 24, "Open readers see a complete original document.");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await ExpectAsync<OperationCanceledException>(() => AtomicJsonFile.WriteAsync(path, new { }, new(), cancelled.Token));
            Require(store.Load().LogRetentionHours == 24, "Cancelled writes preserve data.");

            var kmPath = Path.Combine(root.FullName, "kmbox.json");
            await File.WriteAllTextAsync(kmPath, """{"ip":"127.0.0.1","port":12345,"mac":"0A0B0C0D"}""");
            var kmBox = new JsonKmBoxNetDeviceConfigStore(kmPath);
            var config = await kmBox.LoadAsync();
            Require(config.Success && config.Value?.IpAddress == "127.0.0.1", "Legacy KMBox ip alias is retained.");
            Require((await kmBox.SaveAsync(config.Value!)).Success && kmBox.Load().Value?.Port == 12345,
                "Normalized KMBox configuration round trips.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task LicenseHttpAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-http-license-");
        try
        {
            var handler = new FakeLicenseServer();
            var credentials = new DpapiLicenseCredentialStore(Path.Combine(root.FullName, "license.dat"));
            LicenseCoordinator Create() => new(new HttpLicenseApiClient(new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://license.example.test/"),
                Timeout = TimeSpan.FromSeconds(2)
            }), credentials, new FixedDevice(), NoOpAppLogger.Instance, new LicenseCoordinatorOptions
            {
                ClientVersion = "1.0.0.0",
                HeartbeatInterval = TimeSpan.FromMilliseconds(50)
            });

            await using (var first = Create())
            {
                Require((await first.InitializeAsync()).Kind == LicenseRuntimeStateKind.ActivationRequired,
                    "Initialization requires activation with no stored credentials.");
                var activated = await first.ActivateAsync("ABCD-EFGH-JKLM-NPQR-STUV-WXYZ-2345-6789");
                Require(activated.IsAuthorized && (await credentials.LoadAsync()).Value?.Activated == true,
                    "Online activation persists the encrypted credential.");
                await handler.Heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            await using (var second = Create())
                Require((await second.InitializeAsync()).IsAuthorized, "A new process can authenticate with the saved credential.");
            Require(handler.Activations == 1 && handler.Logins == 1, "Activation and login use distinct endpoints.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static void LicenseForm()
    {
        var root = Directory.CreateTempSubdirectory("wow-winf-license-");
        var credentials = new DpapiLicenseCredentialStore(Path.Combine(root.FullName, "license.dat"));
        var handler = new FakeLicenseServer();
        var coordinator = new LicenseCoordinator(new HttpLicenseApiClient(new HttpClient(handler)
        {
            BaseAddress = new Uri("https://license.example.test/"), Timeout = TimeSpan.FromSeconds(2)
        }), credentials, new FixedDevice(), NoOpAppLogger.Instance, new LicenseCoordinatorOptions());
        var authorization = new WorkerAuthorization(root.FullName, coordinator);
        try
        {
            Require(!WorkerAuthorization.CanRun(root.FullName), "A pending license cannot run workers.");
            var state = coordinator.InitializeAsync().GetAwaiter().GetResult();
            using var form = new LicenseActivationForm(coordinator, state, "Fixture Product") { Opacity = 0 };
            using var deadline = new System.Windows.Forms.Timer { Interval = 5000 };
            deadline.Tick += (_, _) => form.Close();
            form.Shown += (_, _) =>
            {
                form.Controls.Find("licenseKeyInput", searchAllChildren: true).Single().Text =
                    "ABCD-EFGH-JKLM-NPQR-STUV-WXYZ-2345-6789";
                ((Button)form.Controls.Find("activateLicense", searchAllChildren: true).Single()).PerformClick();
            };
            deadline.Start();
            Require(form.Text.Contains("Fixture Product", StringComparison.Ordinal) && form.ShowDialog() == DialogResult.OK,
                "The WinForms activation action supports the configured product and server.");
            Require(WorkerAuthorization.CanRun(root.FullName), "An authorized live manager signals workers.");
        }
        finally
        {
            coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            authorization.Dispose();
            Require(!WorkerAuthorization.CanRun(root.FullName), "Exiting the manager clears its worker authorization.");
            root.Delete(recursive: true);
        }
    }

    public static async Task UnauthorizedWorkerStartAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-license-admission-");
        try
        {
            var manager = new WorkerProcessManager(Path.Combine(root.FullName, "workers"),
                Path.Combine(root.FullName, "missing-fixture.exe"), "fixture", NoOpAppLogger.Instance);
            await using var license = new LicenseCoordinator(new HttpLicenseApiClient(null),
                new DpapiLicenseCredentialStore(Path.Combine(root.FullName, "license.dat")),
                new FixedDevice(), NoOpAppLogger.Instance, new LicenseCoordinatorOptions());
            var runtime = new AccountWorkerRuntime(manager, license, requireAuthorization: true, NoOpAppLogger.Instance);
            var id = Guid.NewGuid();
            await ExpectAsync<InvalidOperationException>(() => runtime.StartAsync(id, CancellationToken.None)).ConfigureAwait(false);
            Require(!runtime.Get(id).Active && !Directory.Exists(Path.Combine(root.FullName, "workers")) &&
                license.State.Kind == LicenseRuntimeStateKind.ActivationRequired,
                "Admission rejects an unlicensed start before creating process files or launching a worker.");
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task WorkerRpcAsync()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var pipeName = "wow-test-" + Guid.NewGuid().ToString("N");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new WorkerRpcServer(pipeName, "test-only", async (method, arguments, progress, token) =>
        {
            if (method == "delay")
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { if (token.IsCancellationRequested) cancelled.TrySetResult(); }
            }
            progress.Report("partial progress");
            return arguments[0].GetInt32() + 1;
        });
        var running = server.RunAsync(lifetime.Token);
        try
        {
            await ExpectAsync<WorkerRpcException>(() =>
                new WorkerRpcClient(pipeName, "other-token").CallAsync<int>("add", [5], lifetime.Token));
            var client = new WorkerRpcClient(pipeName, "test-only");
            var updates = new List<string>();
            Require(await client.CallAsync<int>("add", [5], lifetime.Token, new CaptureProgress(updates)) == 6 &&
                updates.SequenceEqual(["partial progress"]), "Pipe transports authenticated results and progress.");
            using var call = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var pending = client.CallAsync<int>("delay", [], call.Token);
            await entered.Task.WaitAsync(lifetime.Token);
            call.Cancel();
            await ExpectAsync<OperationCanceledException>(() => pending);
            await cancelled.Task.WaitAsync(lifetime.Token);
            Require(await client.CallAsync<int>("add", [2], lifetime.Token) == 3, "The server handles requests after caller cancellation.");
        }
        finally
        {
            await lifetime.CancelAsync();
            await running;
        }
    }

    public static async Task PeriodicWorkAsync()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var logger = new InMemoryAppLogger();
        var count = 0;
        await ExpectAsync<OperationCanceledException>(() => PeriodicWork.RunAsync(_ =>
        {
            if (++count < 3) throw new IOException("simulated transient");
            lifetime.Cancel();
            return Task.CompletedTask;
        }, logger, TimeSpan.FromSeconds(1), 2, TimeSpan.FromMilliseconds(5), lifetime.Token));
        Require(count == 3 && logger.Entries.Count(x => x.EventName == "worker.task_retry") == 2,
            "Retry budget and cancellation are observed.");
        Require(logger.Entries.Any(e => e.EventName == "worker.task_resumed" && e.Fields["failureCount"] is 2L) &&
            logger.Entries.First().Fields["errorType"] is "IOException", "recovered work must close the retry episode");
    }

    public static async Task WorkerFaultDiagnosticsAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-worker-fault-");
        try
        {
            var id = Guid.NewGuid();
            var dir = root.CreateSubdirectory(id.ToString("N"));
            var path = Path.Combine(dir.FullName, "launch.json");
            var launch = new WorkerLaunch(id, Path.Combine(dir.FullName, "worker.json"),
                "wow-test-" + Guid.NewGuid().ToString("N"), new string('a', 64), "test", DateTimeOffset.UtcNow,
                Recovery: true, WorldRestarts: 2);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(launch, WorkerProcessFiles.Json));
            var log = new InMemoryAppLogger();
            using var deadline = new CancellationTokenSource(5000);
            await ExpectAsync<InvalidOperationException>(() => WorkerProcessHost.RunAsync(path,
                (_, _) => throw new InvalidOperationException("fixture"), log, TimeSpan.FromSeconds(1), deadline.Token));
            var start = log.Entries.Single(e => e.EventName == "worker.started").Fields;
            var exit = log.Entries.Single(e => e.EventName == "worker.loop.exit").Fields;
            Require(Equals(start.GetValueOrDefault("processId"), Environment.ProcessId) &&
                start["recovery"] is true && start["worldRestarts"] is 2 &&
                Equals(start["startedAt"], exit["startedAt"]) && exit["reason"] is "loop_faulted" &&
                exit["loop"] is "work" && exit["errorType"] is "InvalidOperationException" &&
                !JsonSerializer.Serialize(log.Entries).Contains(launch.Token),
                "start and failed exit share the process instance, fault type and recovery context without launch secrets");
        }
        finally { root.Delete(true); }
    }

    public static async Task WorkerProcessesAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-worker-");
        var id = Guid.NewGuid();
        var installRoot = LocateClient();
        var executable = Path.Combine(installRoot, "WOWwow.Hardware.exe");
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var first = await Invoke("--worker-start");
            var second = await Invoke("--worker-start");
            var attached = await Invoke("--worker-status");
            Require(first.Active && first.ProcessId > 0 && first.ProcessId == second.ProcessId &&
                first.ProcessId == attached.ProcessId, "A new manager adopts a surviving worker without launching a duplicate.");
            Require(attached.KillCount == 0, "The real worker publishes a zero count before any confirmed kills.");
            var ended = await Invoke("--worker-stop");
            Require(!ended.Active && ended.KillCount is null && !File.Exists(Path.Combine(root.FullName, "workers", id.ToString("N"), "worker.json")),
                "Worker exits and clears its discovery record.");
            var log = Path.Combine(root.FullName, "workers", id.ToString("N"), "logs", "latest.log");
            var exit = File.ReadAllLines(log).Select(FileLogCodec.Parse).Single(item => item.EventName == "worker.loop.exit");
            Require(exit.Fields.TryGetValue("reason", out var reason) && reason is JsonElement outcome &&
                outcome.GetString() == "shutdown_requested" &&
                exit.Fields["processId"] is JsonElement processId && processId.GetInt32() == first.ProcessId &&
                exit.Fields["elapsedMs"] is JsonElement elapsed && elapsed.GetInt64() >= 0,
                "The real child's exit telemetry identifies an acknowledged stop and the affected process.");
        }
        finally
        {
            try
            {
                var cleanup = WorkerCommand(executable, root.FullName, "--worker-stop", id);
                await ChildProcess.RunCapturedAsync(cleanup, TimeSpan.FromSeconds(10));
            }
            finally { root.Delete(recursive: true); }
        }

        async Task<AccountWorkerView> Invoke(string command)
        {
            var start = WorkerCommand(executable, root.FullName, command, id);
            var result = await ChildProcess.RunCapturedAsync(start, TimeSpan.FromSeconds(15), token.Token);
            Require(result.ExitCode == 0, result.StandardError);
            return JsonSerializer.Deserialize<AccountWorkerView>(result.StandardOutput)
                ?? throw new InvalidDataException("Missing worker state.");
        }
    }

    public static async Task WorkerLoggingChangesAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-worker-logging-");
        var paths = new WowDataPaths(root.FullName);
        var executable = Path.Combine(LocateClient(), "WOWwow.Hardware.exe");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var settings = new JsonManagerSettingsStore(paths.Settings);
        var accounts = new JsonAccountProfileStore(paths.Accounts);
        try
        {
            accounts.Update(_ => [
                new AccountProfile(first, "first-fixture", "", null),
                new AccountProfile(second, "second-fixture", "", null) { EnableFileLogging = false }
            ]);
            settings.Save(new ManagerSettings { EnableFileLogging = false });
            await Invoke("--worker-start", first);
            Require(!Directory.Exists(paths.WorkerLogs(first)), "Globally disabled logging creates no worker log directory.");
            settings.Save(new ManagerSettings());
            await Invoke("--worker-stop", first);
            Require(File.ReadAllLines(Log(first)).Select(FileLogCodec.Parse).Any(x => x.EventName == "worker.loop.exit"),
                "An existing worker sees the global toggle without a restart.");

            await Invoke("--worker-start", second);
            await Invoke("--worker-stop", second);
            Require(File.ReadAllLines(Log(second)).Select(FileLogCodec.Parse).Any(x => x.EventName == "worker.loop.exit"),
                "The global preference also applies to a worker with a legacy per-account opt-out.");

            await Invoke("--worker-start", first);
            var before = File.ReadAllText(Log(first));
            settings.Save(new ManagerSettings { EnableFileLogging = false });
            await Invoke("--worker-stop", first);
            Require(File.ReadAllText(Log(first)) == before,
                "Disabling logging leaves existing log bytes unchanged.");
        }
        finally
        {
            try
            {
                foreach (var id in new[] { first, second })
                    await ChildProcess.RunCapturedAsync(WorkerCommand(executable, paths.Root, "--worker-stop", id),
                        TimeSpan.FromSeconds(10));
            }
            finally { root.Delete(recursive: true); }
        }

        string Log(Guid id) => Path.Combine(paths.WorkerLogs(id), "latest.log");

        async Task Invoke(string verb, Guid id)
        {
            var result = await ChildProcess.RunCapturedAsync(WorkerCommand(executable, paths.Root, verb, id),
                TimeSpan.FromSeconds(15));
            Require(result.ExitCode == 0, result.StandardError);
            var status = JsonSerializer.Deserialize<AccountWorkerView>(result.StandardOutput);
            Require(status is not null && status.Active == (verb == "--worker-start"), "Worker responds to the lifecycle command.");
        }
    }

    public static async Task WorkerStartReportsDmaCauseAsync()
    {
        var binding = new HardwareProfile(Guid.NewGuid(), "账号 1", "port:original", "usb:original", "FT601",
            "fpga://devindex=4", new("127.0.0.1", 50272, "00000000"));
        var connected = new DmaDeviceChoice("port:original", "usb:original", "FT601", "original", true, []);
        var unrelated = connected with { BindingKey = "port:other", InstanceId = "usb:other" };
        var online = new DmaDeviceList([connected], []);
        var missing = new DmaDeviceList([unrelated], []);
        var boundIndex = new Ft601DriverIndex(4, false, 0);
        const string offline = "未检测到账号绑定的 DMA 设备（读取编号 4）。请接回原设备，在「设备/角色」测试连接。";
        Check(missing, () => throw new Exception("原设备离线时无需枚举读取编号。"), offline);
        Check(new DmaDeviceList([connected with { InstanceId = "usb:replacement" }], []), () => [boundIndex], "设备已变化");
        Check(online, () => [new(0, false, 0)], "读取编号 4 不可用");
        Check(online, () => [boundIndex with { Opened = true }], "正在使用");
        WindowsHardwareDevices.ValidateWorkerDma(binding, online, () => [boundIndex]);

        var language = UiText.Language;
        try
        {
            UiText.Language = UiText.English;
            Check(missing, () => [], "was not detected (read index 4)");
        }
        finally { UiText.Language = language; }

        var root = Directory.CreateTempSubdirectory("wow-dma-start-admission-");
        try
        {
            var workerRoot = Path.Combine(root.FullName, "workers");
            var log = new InMemoryAppLogger();
            var manager = new WorkerProcessManager(workerRoot, Path.Combine(root.FullName, "missing-fixture.exe"), "fixture",
                log, (_, _) =>
                {
                    WindowsHardwareDevices.ValidateWorkerDma(binding, missing, () => []);
                    return Task.CompletedTask;
                });
            try { await manager.StartAsync(Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false); }
            catch (InvalidOperationException error) when (error.Message == offline)
            {
                Require(!Directory.Exists(workerRoot), "Device validation rejects startup before creating a worker.");
                Require(log.Entries.Any(e => e.EventName == "worker.start_interrupted" &&
                    e.Fields["stage"] is "validation" && Equals(e.Fields["reason"], offline) && e.Fields["processId"] is null),
                    "validation failure must explain why no worker process or worker log appeared");
                return;
            }
            throw new InvalidOperationException("启动流程应直接报告绑定设备离线。");
        }
        finally { root.Delete(recursive: true); }

        void Check(DmaDeviceList devices, Func<IReadOnlyList<Ft601DriverIndex>> indices, string reason)
        {
            try { WindowsHardwareDevices.ValidateWorkerDma(binding, devices, indices); }
            catch (InvalidOperationException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { return; }
            throw new InvalidOperationException($"未报告预期的 DMA 启动原因：{reason}");
        }
    }

    public static async Task WorkerStartChecksLegacyAccountBindingAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-worker-login-start-");
        var paths = new WowDataPaths(root.FullName);
        var executable = Path.Combine(LocateClient(), "WOWwow.Hardware.exe");
        var id = Guid.NewGuid();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(paths.Accounts)!);
            await File.WriteAllTextAsync(paths.Accounts, $$"""
                {"version":1,"profiles":[{"id":"{{id}}","name":"legacy-fixture","characterName":"路","hardwareProfileId":"{{Guid.NewGuid()}}","autoLoginEnabled":false}]}
                """);
            Require(new JsonAccountProfileStore(paths.Accounts).Load().Single().Id == id, "The legacy fixture must load.");
            var command = WorkerCommand(executable, paths.Root, "--worker-start", id);
            await ChildProcess.RunCapturedAsync(command, TimeSpan.FromSeconds(15));

            var log = Path.Combine(paths.WorkerLogs(id), "latest.log");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (!deadline.IsCancellationRequested)
            {
                if (File.Exists(log) && File.ReadAllLines(log).Select(FileLogCodec.Parse).Any(entry =>
                        entry.EventName == "worker.unhandled_failure" &&
                        entry.Error?.Contains("请先为这个账号绑定 DMA 和 KMBox", StringComparison.Ordinal) == true))
                    return;
                await Task.Delay(50);
            }
            throw new InvalidOperationException("显式启动旧账号应进入登录入口并检查它的设备绑定。");
        }
        finally
        {
            try { await ChildProcess.RunCapturedAsync(WorkerCommand(executable, paths.Root, "--worker-stop", id), TimeSpan.FromSeconds(10)); }
            finally { root.Delete(recursive: true); }
        }
    }

    private static ProcessStartInfo WorkerCommand(string executable, string dataRoot, string command, Guid id)
    {
        var start = ChildProcess.StartInfo(executable, command, id.ToString());
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("WOWWOW_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        start.Environment["WOWWOW_DATA_ROOT"] = dataRoot;
        return start;
    }

    public static Task ProcessIdentityAsync()
    {
        using var process = Process.GetCurrentProcess();
        var started = new DateTimeOffset(process.StartTime.ToUniversalTime());
        var identity = new WindowsProcessIdentityPresenceProbe();
        Require(identity.Check(process.Id, started) == ProcessIdentityPresence.Alive &&
            identity.Check(process.Id, started.AddMinutes(-1)) == ProcessIdentityPresence.Gone,
            "A reused PID cannot claim an existing process identity.");
        var resolver = new WindowsProcessResolver(new WindowsProcessResolverOptions());
        Require(resolver.ListTargets(process.ProcessName).Any(item => item.ProcessId == process.Id) &&
            resolver.BindByPid("fixture", process.Id, process.ProcessName).Success, "Process enumeration and explicit identity binding agree.");
        var root = Directory.CreateTempSubdirectory("wow-lease-");
        try
        {
            var leases = new DeviceLeaseStore(Path.Combine(root.FullName, "leases.json"), isProcessAlive: (_, _) => true);
            Require(leases.TryAcquire(101, started, root.FullName, "USB1", "fpga").Success, "First device is leased.");
            Require(leases.TryAcquire(102, started, root.FullName, "USB2", "fpga://devindex=0").Conflict?.ProcessId == 101,
                "Alias endpoints share the same lease.");
            Require(leases.Release(101, started).Success && leases.ReadActive().Value?.Count == 0,
                "Explicit identity release clears the lease.");
        }
        finally { root.Delete(recursive: true); }
        return Task.CompletedTask;
    }

    public static async Task NativeCacheAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-native-");
        try
        {
            var source = root.CreateSubdirectory("source").FullName;
            var cache = root.CreateSubdirectory("cache").FullName;
            var primary = Path.Combine(source, "device.dll");
            await File.WriteAllTextAsync(primary, "synthetic version 1");
            string Stage() => NativeRuntimeCache.Stage(source, cache, ["device.dll"], ["optional.dll"]);
            var staged = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(Stage)));
            Require(staged.Distinct().Count() == 1 && Directory.GetFiles(staged[0]).Length == 1,
                "Concurrent workers share one complete staged bundle.");
            var stagedFile = Path.Combine(staged[0], "device.dll");
            await File.WriteAllTextAsync(stagedFile, "tampered");
            Require(Stage() == staged[0] && File.ReadAllText(stagedFile) == "synthetic version 1",
                "A damaged cached file is restored by verified replacement.");
            await File.WriteAllTextAsync(primary, "synthetic version 2");
            Require(Stage() != staged[0] && File.ReadAllText(stagedFile) == "synthetic version 1",
                "A new bundle gets a distinct directory and preserves the old one.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static string LocateClient()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "WOWwow.Hardware.exe")))
            return AppContext.BaseDirectory;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "WOWwow.sln")))
                return Path.Combine(dir.FullName, "Wow", "bin",
                    AppContext.BaseDirectory.Contains(@"\Debug\", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release",
                    "net8.0-windows");
        throw new DirectoryNotFoundException("Cannot locate the built client.");
    }

    private static async Task ExpectAsync<T>(Func<Task> work) where T : Exception
    {
        try { await work(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static void Require(bool value, string description)
    {
        if (!value) throw new InvalidOperationException(description);
    }

    private sealed class CaptureProgress(List<string> messages) : IProgress<string>
    {
        public void Report(string value) => messages.Add(value);
    }

    private sealed class FixedDevice : IDeviceIdentityProvider
    {
        public Wow.Core.Common.OperationResult<string> GetDeviceHash() => Wow.Core.Common.OperationResult<string>.Ok(new string('a', 64));
    }

    private sealed class FakeLicenseServer : HttpMessageHandler
    {
        public int Activations;
        public int Logins;
        public readonly TaskCompletionSource Heartbeat = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.Method == HttpMethod.Post, "License requests use POST.");
            switch (request.RequestUri?.AbsolutePath)
            {
                case "/api/activate":
                case "/api/login":
                    using (var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var fields = document.RootElement;
                        Require(fields.GetProperty("clientInstanceId").GetString()!.Length > 0 &&
                            fields.GetProperty("installSecret").GetString()!.Length > 0 &&
                            fields.GetProperty("deviceHash").GetString() == new string('a', 64), "Credential identity is serialized.");
                    }
                    if (request.RequestUri.AbsolutePath == "/api/activate") Interlocked.Increment(ref Activations);
                    else Interlocked.Increment(ref Logins);
                    break;
                case "/api/heartbeat":
                    Require(request.Headers.Authorization?.Parameter == "fixture-token", "Heartbeat sends a bearer token.");
                    Heartbeat.TrySetResult();
                    break;
                default: throw new InvalidOperationException("Unknown simulated route.");
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    success = true, licenseId = 123, activationGeneration = 1, token = "fixture-token",
                    tokenExpiresAt = now + 3600, licenseExpiresAt = now + 86400, serverTime = now
                }), Encoding.UTF8, "application/json")
            };
        }
    }
}
