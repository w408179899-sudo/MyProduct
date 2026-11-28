using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Roadhog;
using Roadhog.Core.Accounts;
using Roadhog.Infrastructure.WorkerProcesses;
using Roadhog.Updater;

internal static class RoadhogUpdateTests
{
    public static async Task SignedInstallAsync()
    {
        using var fixture = new UpdateFixture();
        using var http = new HttpClient(fixture.Server);
        var stage = await fixture.Prepare(http) ?? throw new Exception("Expected an update.");
        var steps = fixture.Server.Requests.Select(uri => uri.AbsolutePath).ToArray();
        Require(steps.SequenceEqual(new[] { "/release/latest.json", "/release/Roadhog-update-2.0.0.0.zip" }),
            "download signed manifest and matching package from the same release path");
        Require(fixture.ReadClient("Roadhog.dll") == "old Roadhog.dll", "download leaves current files intact");
        var result = UpdateInstaller.Apply(fixture.Storage, stage.JobId, "1.0", id =>
        {
            Require(id == stage.JobId && !UpdateClient.ManagerCanStart(fixture.Client),
                "the normal manager is blocked while the installed version is checked");
            return fixture.ReadClient("Roadhog.dll") == "new Roadhog.dll";
        });
        Require(result.Version == "2.0.0.0" && UpdateClient.InstalledVersion(fixture.Client, "1.0") == "2.0.0.0",
            "confirmed installation records the new version");
        Require(fixture.ReadClient("Source/Login/captcha.json") == "new resource" &&
            fixture.ReadClient("Roadhog.Updater.exe") == "stable updater" &&
            UpdateClient.ManagerCanStart(fixture.Client), "runtime resources install and the update gate reopens");
        fixture.CheckCustomerFiles();
        fixture.Server.Requests.Clear();
        Require(await fixture.Prepare(http) is null && fixture.Server.Requests.Count == 1,
            "same version checks only the manifest");
        var stale = fixture.NewManifest() with { Version = "1.9.0.0", Package = "Roadhog-update-1.9.0.0.zip" };
        fixture.Server.Manifest = UpdateProtocol.Sign(stale, fixture.PrivateKey);
        Require(await fixture.Prepare(http) is null && fixture.Server.Requests.Count == 2,
            "an older release cannot replace the installed version");
    }

    public static async Task RejectCorruptUpdatesAsync()
    {
        using var fixture = new UpdateFixture();
        using var http = new HttpClient(fixture.Server);
        var original = fixture.Server.Manifest;
        var signed = UpdateProtocol.Parse<SignedManifest>(original);
        var signature = Convert.FromBase64String(signed.Signature);
        signature[0] ^= 1;
        fixture.Server.Manifest = UpdateProtocol.Serialize(signed with { Signature = Convert.ToBase64String(signature) });
        await ExpectAsync<InvalidDataException>(() => fixture.Prepare(http));
        Require(fixture.Server.Requests.Count == 1, "a failed signature never requests a payload");

        fixture.Server.Manifest = original;
        fixture.Server.Package[0] ^= 1; // Preserve length so only the package digest can detect this.
        await ExpectAsync<InvalidDataException>(() => fixture.Prepare(http));
        fixture.Server.Package[0] ^= 1;
        fixture.Server.FailPackageDownload = true;
        await ExpectAsync<HttpRequestException>(() => fixture.Prepare(http));
        Require(fixture.ReadClient("Roadhog.dll") == "old Roadhog.dll" && !File.Exists(fixture.Storage.VersionPath),
            "download and integrity failures leave the current version in place");
        fixture.CheckCustomerFiles();
        var stage = Path.GetDirectoryName(fixture.Storage.PendingPath)!;
        Require(!Directory.Exists(stage) || !Directory.EnumerateDirectories(stage).Any(),
            "download failures remove the temporary job");
    }

    public static async Task RejectPathsAndPayloadChangesAsync()
    {
        using var fixture = new UpdateFixture();
        Require(!UpdateProtocol.IsRuntimePath("config/accounts.json") &&
            !UpdateProtocol.IsRuntimePath("../Roadhog.dll") &&
            !UpdateProtocol.IsRuntimePath("C:/Roadhog.dll") &&
            !UpdateProtocol.IsRuntimePath("Roadhog.dll:stream") &&
            !UpdateProtocol.IsRuntimePath("NUL.dll") &&
            !UpdateProtocol.IsRuntimePath("Roadhog.Updater.dll"), "only managed runtime destinations are allowed");
        var originalPackage = fixture.Server.Package;
        var originalManifest = fixture.Server.Manifest;
        var manifest = fixture.NewManifest();
        using var zip = new MemoryStream();
        zip.Write(originalPackage);
        zip.Position = 0;
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Update, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry("../accounts.json").Open()))
            writer.Write("unexpected file");
        fixture.Server.Package = zip.ToArray();
        fixture.Server.Manifest = UpdateProtocol.Sign(manifest with
        {
            PackageSize = fixture.Server.Package.Length,
            PackageSha256 = Convert.ToHexString(SHA256.HashData(fixture.Server.Package))
        }, fixture.PrivateKey);
        using var http = new HttpClient(fixture.Server);
        await ExpectAsync<InvalidDataException>(() => fixture.Prepare(http));
        Require(fixture.ReadClient("Roadhog.dll") == "old Roadhog.dll", "invalid ZIP writes no live files");
        fixture.Server.Package = originalPackage;
        fixture.Server.Manifest = originalManifest;
        var job = await fixture.Prepare(http) ?? throw new Exception("Expected an update.");
        File.WriteAllText(UpdateStorage.Under(fixture.Storage.Job(job.JobId), "payload/Roadhog.dll"), "corrupt before apply");
        await ExpectAsync<InvalidDataException>(() => Task.FromResult(
            UpdateInstaller.Apply(fixture.Storage, job.JobId, "1.0", _ => throw new Exception("Must not launch probe"))));
        fixture.CheckCustomerFiles();
        Require(fixture.ReadClient("Roadhog.dll") == "old Roadhog.dll" && !File.Exists(fixture.Storage.PendingPath),
            "installer checks staged files again before writing or creating a rollback journal");
    }

    public static async Task RollbackAfterProbeFailureAsync()
    {
        using var fixture = new UpdateFixture();
        UpdateStorage.Write(fixture.Storage.VersionPath, UpdateProtocol.Serialize(new InstalledUpdate("1.5.0.0", fixture.Commit)));
        using var http = new HttpClient(fixture.Server);
        var stage = await fixture.Prepare(http) ?? throw new Exception("Expected an update.");
        await ExpectAsync<InvalidOperationException>(() => Task.FromResult(
            UpdateInstaller.Apply(fixture.Storage, stage.JobId, "1.0", _ =>
            {
                Require(fixture.ReadClient("Roadhog.dll") == "new Roadhog.dll", "installed files are verified before smoke check");
                return false;
            })));
        Require(UpdateProtocol.RequiredFiles.All(file => fixture.ReadClient(file) == "old " + file) &&
            !File.Exists(Path.Combine(fixture.Client, "Source", "Login", "captcha.json")) &&
            UpdateClient.InstalledVersion(fixture.Client, "1.0") == "1.5.0.0" &&
            !File.Exists(fixture.Storage.PendingPath), "rollback restores all files, removes new additions, restores installed version");
        fixture.CheckCustomerFiles();
    }

    public static async Task InterruptedInstallRecoveryAsync()
    {
        using var fixture = new UpdateFixture();
        var job = Guid.NewGuid().ToString("N");
        var backup = UpdateStorage.Under(fixture.Storage.Job(job), "backup/runtime/Roadhog.dll");
        UpdateStorage.Copy(Path.Combine(fixture.Client, "Roadhog.dll"), backup);
        var size = new FileInfo(backup).Length;
        UpdateStorage.Write(fixture.Storage.PendingPath,
            UpdateProtocol.Serialize(new PendingUpdate(job, [new("Roadhog.dll", size, UpdateProtocol.Digest(backup))], null, null)));
        File.WriteAllText(Path.Combine(fixture.Client, "Roadhog.dll"), "partially installed");
        Require(!UpdateClient.ManagerCanStart(fixture.Client), "a pending transaction blocks startup even after process exit");
        var original = File.ReadAllText(backup);
        File.WriteAllText(backup, "bad backup");
        await ExpectAsync<InvalidDataException>(() => Task.FromResult(UpdateInstaller.Rollback(fixture.Storage)));
        Require(File.Exists(fixture.Storage.PendingPath) && fixture.ReadClient("Roadhog.dll") == "partially installed",
            "backup verification must pass before any recovery mutations");
        File.WriteAllText(backup, original);
        Require(UpdateInstaller.Rollback(fixture.Storage) && fixture.ReadClient("Roadhog.dll") == "old Roadhog.dll" &&
            UpdateClient.ManagerCanStart(fixture.Client) && !UpdateInstaller.Rollback(fixture.Storage),
            "recovery restores the old runtime and its completion is idempotent");
        fixture.CheckCustomerFiles();
    }

    public static async Task LockedFilesAndStoppedAccountsAsync()
    {
        var accounts = new[]
        {
            new AccountProcessView(new AccountConfig { AccountName = "运行意图" }, "starting", null, null, true, null, ""),
            new AccountProcessView(new AccountConfig { AccountName = "后台尚在" }, "stopping", null, null, false, 123, ""),
            new AccountProcessView(new AccountConfig { AccountName = "已停止" }, "stopped", null, null, false, null, "")
        };
        Require(MultiAccountForm.AccountsBlockingUpdate(accounts).SequenceEqual(new[] { "运行意图", "后台尚在" }) &&
            MultiAccountForm.AccountsBlockingUpdate(accounts.Skip(2)).Length == 0,
            "update gate includes starting accounts and stopping processes");
        using var fixture = new UpdateFixture();
        using var mutex = new Mutex(false, UpdateProtocol.MutexName(fixture.Storage.Root));
        Require(UpdateStorage.TryEnter(mutex), "take installation lock");
        try
        {
            // A mutex can be re-entered by its owner. Check admission on a distinct thread.
            var admission = new TaskCompletionSource<bool>();
            var contender = new Thread(() =>
            {
                try { admission.SetResult(UpdateClient.ManagerCanStart(fixture.Client)); }
                catch (Exception error) { admission.SetException(error); }
            }) { IsBackground = true };
            contender.Start();
            Require(!admission.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(),
                "running updater blocks new manager admission");
        }
        finally { mutex.ReleaseMutex(); }

        using var http = new HttpClient(fixture.Server);
        using var token = new CancellationTokenSource();
        token.Cancel();
        await ExpectAsync<OperationCanceledException>(() => fixture.Prepare(http, token.Token));
        var stage = await fixture.Prepare(http) ?? throw new Exception("Expected an update.");
        using var locked = new FileStream(Path.Combine(fixture.Client, "Roadhog.dll"), FileMode.Open, FileAccess.Read, FileShare.None);
        await ExpectAsync<IOException>(() => Task.FromResult(
            UpdateInstaller.Apply(fixture.Storage, stage.JobId, "1.0", _ => throw new Exception("Must not launch probe"))));
        Require(!File.Exists(fixture.Storage.PendingPath) && fixture.ReadClient("Roadhog.exe") == "old Roadhog.exe",
            "a locked program file blocks the transaction before changing any files");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    public static async Task RealManagerStartupProbeAsync()
    {
        using var fixture = new UpdateFixture();
        foreach (var source in Directory.EnumerateFiles(AppContext.BaseDirectory))
        {
            var name = Path.GetFileName(source);
            if (UpdateProtocol.IsRuntimePath(name) || name == "Roadhog.Updater.dll")
                File.Copy(source, Path.Combine(fixture.Client, name), overwrite: true);
        }

        var job = Guid.NewGuid().ToString("N");
        UpdateStorage.Write(fixture.Storage.PendingPath,
            UpdateProtocol.Serialize(new PendingUpdate(job, [new("Roadhog.dll", null, null)], null, null)));
        Require(await RunProbe(job) == 0, "the Release apphost starts and constructs the WinForms manager");
        Require(await RunProbe(Guid.NewGuid().ToString("N")) == 1, "the apphost only accepts the pending probe job");
        fixture.CheckCustomerFiles();

        async Task<int> RunProbe(string id)
        {
            var start = new ProcessStartInfo(Path.Combine(fixture.Client, "Roadhog.exe"))
            {
                WorkingDirectory = fixture.Client,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("--update-probe");
            start.ArgumentList.Add(id);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start manager.");
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                return process.ExitCode;
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
        }
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private sealed class UpdateFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "roadhog-update-test-" + Guid.NewGuid().ToString("N"));
        internal readonly string Commit = new('a', 40);
        private readonly Dictionary<string, string> _customer = new()
        {
            ["config/accounts.json"] = "original accounts", ["config/owner-license.json"] = "original license",
            ["config/kmbox-net.json"] = "original bindings", ["config/paths/my-route.json"] = "original route",
            ["config/profiles/my-profile.json"] = "original profile", ["logs/manager/latest.log"] = "original logs"
        };
        internal string Client { get; }
        internal UpdateStorage Storage { get; }
        internal string PrivateKey { get; }
        internal TestFeed Server { get; }

        internal UpdateFixture()
        {
            Client = Path.Combine(_root, "client");
            var release = Path.Combine(_root, "build");
            var output = Path.Combine(_root, "release");
            Storage = new UpdateStorage(Client);
            using var key = RSA.Create(2048);
            PrivateKey = key.ExportPkcs8PrivateKeyPem();
            var privateKeyPath = Path.Combine(_root, "test-key.pem");
            Directory.CreateDirectory(_root);
            File.WriteAllText(privateKeyPath, PrivateKey);
            foreach (var file in UpdateProtocol.RequiredFiles)
            {
                WriteClient(file, "old " + file);
                Write(release, file, "new " + file);
            }
            foreach (var part in _customer)
            {
                WriteClient(part.Key, part.Value);
                Write(release, part.Key, "file must not be packaged");
            }
            WriteClient("Roadhog.Updater.exe", "stable updater");
            Write(release, "Roadhog.Updater.exe", "updater must not update itself");
            Write(release, "Source/Login/captcha.json", "new resource");
            UpdateStorage.Write(Storage.FeedPath,
                UpdateProtocol.Serialize(new UpdateFeedSettings("https://updates.example.test/release/latest.json",
                    key.ExportSubjectPublicKeyInfoPem())));
            UpdatePackage.Build(release, output, "2.0", Commit, privateKeyPath);
            Server = new TestFeed(File.ReadAllBytes(Path.Combine(output, "latest.json")),
                File.ReadAllBytes(Path.Combine(output, "Roadhog-update-2.0.0.0.zip")));
        }

        internal Task<PreparedUpdate?> Prepare(HttpClient http, CancellationToken token = default) =>
            UpdateClient.PrepareAsync(Client, "1.0", _ => { }, http, token);

        internal UpdateManifest NewManifest()
        {
            var signed = UpdateProtocol.Parse<SignedManifest>(Server.Manifest);
            return UpdateProtocol.Parse<UpdateManifest>(Convert.FromBase64String(signed.Payload));
        }

        internal string ReadClient(string file) => File.ReadAllText(UpdateStorage.Under(Client, file));
        private void WriteClient(string relative, string content) => Write(Client, relative, content);
        private static void Write(string root, string relative, string content)
        {
            var path = UpdateStorage.Under(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        internal void CheckCustomerFiles()
        {
            Require(_customer.All(file => ReadClient(file.Key) == file.Value),
                "customer accounts, authorization, device config, routes, profiles and logs survive");
            using var archive = new ZipArchive(new MemoryStream(Server.Package), ZipArchiveMode.Read);
            Require(archive.Entries.All(entry => UpdateProtocol.IsRuntimePath(entry.FullName)),
                "release archive contains only runtime paths");
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class TestFeed(byte[] manifest, byte[] package) : HttpMessageHandler
    {
        internal byte[] Manifest = manifest;
        internal byte[] Package = package;
        internal bool FailPackageDownload;
        internal List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            Requests.Add(uri);
            var isManifest = uri.AbsolutePath.EndsWith("/latest.json", StringComparison.Ordinal);
            if (!isManifest && FailPackageDownload)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(isManifest ? Manifest : Package)
            });
        }
    }
}
