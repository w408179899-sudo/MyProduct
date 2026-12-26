using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Wow.Updater;

if (args is ["--probe-protected-client", var installation])
{
    ProtectedClientProbe.Verify(installation);
    await UpdateSmokeTests.RealManagerStartupProbeAsync(installation);
    Console.WriteLine("PASS Protected WOWwow apphost startup probe");
    return;
}

(string Name, Func<Task> Run)[] tests =
[
    ("Verified install, retention and version check", UpdateSmokeTests.SignedInstallAsync),
    ("Reject corrupted signature and archive", UpdateSmokeTests.RejectCorruptUpdatesAsync),
    ("Reject unsafe paths and changed staged files", UpdateSmokeTests.RejectPathsAndPayloadChangesAsync),
    ("Roll back on startup check failure", UpdateSmokeTests.RollbackAfterProbeFailureAsync),
    ("Recover interrupted install idempotently", UpdateSmokeTests.InterruptedInstallRecoveryAsync),
    ("Block concurrent manager and locked files", UpdateSmokeTests.LockedFilesAndManagerAdmissionAsync),
    ("Ship, verify and roll back explicitly allowlisted runtime assets", UpdateSmokeTests.RuntimeAssetsAsync),
    ("Reject invalid runtime asset paths and heartbeat timeouts", UpdateSmokeTests.InvalidProductSettingsAsync),
    ("Read local status without creating updater state", UpdateSmokeTests.LocalStatusAsync)
];
foreach (var test in tests)
{
    await test.Run();
    Console.WriteLine($"PASS {test.Name}");
}
if (args is ["--probe-client", var buildOutput])
{
    await UpdateSmokeTests.RealManagerStartupProbeAsync(buildOutput);
    Console.WriteLine("PASS Real WOWwow apphost startup probe");
}
if (args is ["--upgrade-client", _, _] or ["--upgrade-hunt-client", _, _, _])
{
    await RealUpgradeScenario.RunAsync(args[1], args[2], args.Length == 4 ? Path.GetFullPath(args[3]) : null);
    Console.WriteLine("PASS Real signed upgrade, rollback and configuration retention");
}

internal static class UpdateSmokeTests
{
    public static async Task SignedInstallAsync()
    {
        using var fixture = new UpdateFixture();
        using var http = new HttpClient(fixture.Server);
        var stage = await fixture.Prepare(http) ?? throw new Exception("Expected an update.");
        var steps = fixture.Server.Requests.Select(uri => uri.AbsolutePath).ToArray();
        Require(steps.SequenceEqual(new[] { "/release/latest.json", "/release/WOWwow-update-2.0.0.0.zip" }),
            "download signed manifest and matching package from the same release path");
        Require(fixture.ReadClient("WOWwow.Hardware.dll") == "old WOWwow.Hardware.dll", "download leaves current files intact");
        var result = UpdateInstaller.Apply(fixture.Storage, stage.JobId, "1.0", id =>
        {
            Require(id == stage.JobId && !UpdateClient.ManagerCanStart(fixture.Client),
                "the normal manager is blocked while the installed version is checked");
            return fixture.ReadClient("WOWwow.Hardware.dll") == "new WOWwow.Hardware.dll";
        });
        Require(result.Version == "2.0.0.0" && UpdateClient.InstalledVersion(fixture.Client, "1.0") == "2.0.0.0",
            "confirmed installation records the new version");
        Require(fixture.ReadClient("runtimes/win-x64/native/test-resource.dll") == "new resource" &&
            fixture.ReadClient("Wow.Updater.exe") == "stable updater" &&
            UpdateClient.ManagerCanStart(fixture.Client), "runtime resources install and the update gate reopens");
        fixture.CheckCustomerFiles();
        fixture.Server.Requests.Clear();
        Require(await fixture.Prepare(http) is null && fixture.Server.Requests.Count == 1,
            "same version checks only the manifest");
        var stale = fixture.NewManifest() with { Version = "1.9.0.0", Package = "WOWwow-update-1.9.0.0.zip" };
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
        Require(fixture.ReadClient("WOWwow.Hardware.dll") == "old WOWwow.Hardware.dll" && !File.Exists(fixture.Storage.VersionPath),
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
            !UpdateProtocol.IsRuntimePath("../WOWwow.Hardware.dll") &&
            !UpdateProtocol.IsRuntimePath("C:/WOWwow.Hardware.dll") &&
            !UpdateProtocol.IsRuntimePath("WOWwow.Hardware.dll:stream") &&
            !UpdateProtocol.IsRuntimePath("NUL.dll") &&
            !UpdateProtocol.IsRuntimePath("Wow.Updater.dll"), "only managed runtime destinations are allowed");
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
        Require(fixture.ReadClient("WOWwow.Hardware.dll") == "old WOWwow.Hardware.dll", "invalid ZIP writes no live files");
        fixture.Server.Package = originalPackage;
        fixture.Server.Manifest = originalManifest;
        var job = await fixture.Prepare(http) ?? throw new Exception("Expected an update.");
        File.WriteAllText(UpdateStorage.Under(fixture.Storage.Job(job.JobId), "payload/WOWwow.Hardware.dll"), "corrupt before apply");
        await ExpectAsync<InvalidDataException>(() => Task.FromResult(
            UpdateInstaller.Apply(fixture.Storage, job.JobId, "1.0", _ => throw new Exception("Must not launch probe"))));
        fixture.CheckCustomerFiles();
        Require(fixture.ReadClient("WOWwow.Hardware.dll") == "old WOWwow.Hardware.dll" && !File.Exists(fixture.Storage.PendingPath),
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
                Require(fixture.ReadClient("WOWwow.Hardware.dll") == "new WOWwow.Hardware.dll", "installed files are verified before smoke check");
                return false;
            })));
        Require(UpdateProtocol.RequiredFiles.All(file => fixture.ReadClient(file) == "old " + file) &&
            !File.Exists(Path.Combine(fixture.Client, "runtimes", "win-x64", "native", "test-resource.dll")) &&
            UpdateClient.InstalledVersion(fixture.Client, "1.0") == "1.5.0.0" &&
            !File.Exists(fixture.Storage.PendingPath), "rollback restores all files, removes new additions, restores installed version");
        fixture.CheckCustomerFiles();
    }

    public static async Task InterruptedInstallRecoveryAsync()
    {
        using var fixture = new UpdateFixture();
        var job = Guid.NewGuid().ToString("N");
        var backup = UpdateStorage.Under(fixture.Storage.Job(job), "backup/runtime/WOWwow.Hardware.dll");
        UpdateStorage.Copy(Path.Combine(fixture.Client, "WOWwow.Hardware.dll"), backup);
        var size = new FileInfo(backup).Length;
        UpdateStorage.Write(fixture.Storage.PendingPath,
            UpdateProtocol.Serialize(new PendingUpdate(job, [new("WOWwow.Hardware.dll", size, UpdateProtocol.Digest(backup))], null, null)));
        File.WriteAllText(Path.Combine(fixture.Client, "WOWwow.Hardware.dll"), "partially installed");
        Require(!UpdateClient.ManagerCanStart(fixture.Client), "a pending transaction blocks startup even after process exit");
        var original = File.ReadAllText(backup);
        File.WriteAllText(backup, "bad backup");
        await ExpectAsync<InvalidDataException>(() => Task.FromResult(UpdateInstaller.Rollback(fixture.Storage)));
        Require(File.Exists(fixture.Storage.PendingPath) && fixture.ReadClient("WOWwow.Hardware.dll") == "partially installed",
            "backup verification must pass before any recovery mutations");
        File.WriteAllText(backup, original);
        Require(UpdateInstaller.Rollback(fixture.Storage) && fixture.ReadClient("WOWwow.Hardware.dll") == "old WOWwow.Hardware.dll" &&
            UpdateClient.ManagerCanStart(fixture.Client) && !UpdateInstaller.Rollback(fixture.Storage),
            "recovery restores the old runtime and its completion is idempotent");
        fixture.CheckCustomerFiles();
    }

    public static async Task LockedFilesAndManagerAdmissionAsync()
    {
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
        using var locked = new FileStream(Path.Combine(fixture.Client, "WOWwow.Hardware.dll"), FileMode.Open, FileAccess.Read, FileShare.None);
        await ExpectAsync<IOException>(() => Task.FromResult(
            UpdateInstaller.Apply(fixture.Storage, stage.JobId, "1.0", _ => throw new Exception("Must not launch probe"))));
        Require(!File.Exists(fixture.Storage.PendingPath) && fixture.ReadClient("WOWwow.Hardware.exe") == "old WOWwow.Hardware.exe",
            "a locked program file blocks the transaction before changing any files");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    public static Task LocalStatusAsync()
    {
        using var fixture = new UpdateFixture();
        var snapshot = UpdateClient.GetStatus(fixture.Client, "1.0");
        Require(snapshot.FeedConfigured && !snapshot.RecoveryPending && snapshot.InstalledVersion == "1.0.0.0",
            "status uses installed assembly version before any update");
        Require(!Directory.Exists(Path.GetDirectoryName(fixture.Storage.PendingPath)),
            "status does not stage or install an update");
        File.Delete(fixture.Storage.FeedPath);
        Require(!UpdateClient.IsFeedConfigured(fixture.Client) && !UpdateClient.GetStatus(fixture.Client, "1.0").FeedConfigured,
            "an independent installation has no stock feed");
        return Task.CompletedTask;
    }

    public static async Task RuntimeAssetsAsync()
    {
        const string asset = "assets/help/guide.txt";
        const string unrelated = "assets/help/local-notes.txt";
        using var fixture = new UpdateFixture(asset, unrelated);
        var manifest = fixture.NewManifest();
        Require(manifest.Files.Any(file => file.Path == asset) && !manifest.Files.Any(file => file.Path == unrelated),
            "only the explicitly allowed asset is signed and packaged");
        using var http = new HttpClient(fixture.Server);
        var failed = await fixture.Prepare(http) ?? throw new Exception("Expected an update.");
        await ExpectAsync<InvalidOperationException>(() => Task.FromResult(
            UpdateInstaller.Apply(fixture.Storage, failed.JobId, "1.0", _ =>
            {
                Require(fixture.ReadClient(asset) == "new asset", "the verified asset is applied before probe");
                return false;
            })));
        Require(fixture.ReadClient(asset) == "old asset", "the asset is restored if startup fails");
        var retry = await fixture.Prepare(http) ?? throw new Exception("Expected an update.");
        UpdateInstaller.Apply(fixture.Storage, retry.JobId, "1.0", _ => true);
        Require(fixture.ReadClient(asset) == "new asset" && fixture.ReadClient(unrelated) == "local asset",
            "retry updates the included asset and preserves unlisted files");
        fixture.CheckCustomerFiles();
    }

    public static async Task InvalidProductSettingsAsync()
    {
        using var fixture = new UpdateFixture();
        var path = UpdateStorage.Under(fixture.Client, "product.json");
        var defaults = new ProductConfiguration();
        ProductConfiguration[] invalid =
        [
            defaults with { RuntimeAssets = ["config/accounts.json"] },
            defaults with { RuntimeAssets = ["assets/../app.txt"] },
            defaults with { RuntimeAssets = ["assets/CON.txt"] },
            defaults with { RuntimeAssets = ["assets/file.txt", "ASSETS/File.txt"] },
            defaults with { LicenseHeartbeatSeconds = 86401 },
            defaults with { LicenseHeartbeatRetryDelaySeconds = 86401 }
        ];
        foreach (var configuration in invalid)
        {
            UpdateStorage.Write(path, UpdateProtocol.Serialize(configuration));
            await ExpectAsync<InvalidDataException>(() => Task.FromResult(ProductConfiguration.Load(fixture.Client)));
        }
    }

    public static async Task RealManagerStartupProbeAsync(string buildOutput)
    {
        using var fixture = new UpdateFixture();
        var product = ProductConfiguration.Load(buildOutput);
        foreach (var source in Directory.EnumerateFiles(buildOutput))
        {
            var name = Path.GetFileName(source);
            if (UpdateProtocol.IsRuntimePath(name, product) || name == product.InstallerPrefix + "dll" || name == "product.json")
                File.Copy(source, Path.Combine(fixture.Client, name), overwrite: true);
        }

        var job = Guid.NewGuid().ToString("N");
        UpdateStorage.Write(fixture.Storage.PendingPath,
            UpdateProtocol.Serialize(new PendingUpdate(job, [new(product.ClientAssembly, null, null)], null, null)));
        Require(await RunProbe(job) == 0, "the Release apphost verifies workflow storage and constructs the WinForms manager");
        Require(await RunProbe(Guid.NewGuid().ToString("N")) == 1, "the apphost only accepts the pending probe job");
        fixture.CheckCustomerFiles();

        async Task<int> RunProbe(string id)
        {
            var start = new ProcessStartInfo(Path.Combine(fixture.Client, product.ClientExecutable))
            {
                WorkingDirectory = fixture.Client,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.ArgumentList.Add("--update-probe");
            start.ArgumentList.Add(id);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start manager.");
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                if (id == job && process.ExitCode != 0) Console.Error.WriteLine(await errors);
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
        private readonly string _root = Directory.CreateTempSubdirectory("wowwow-update-test-").FullName;
        private readonly ProductConfiguration _releaseProduct;
        internal readonly string Commit = new('a', 40);
        private readonly Dictionary<string, string> _customer = new()
        {
            ["config/accounts.json"] = "original accounts", ["config/preferences.json"] = "original preferences",
            ["config/hardware.json"] = "original bindings", ["config/layout.json"] = "original layout",
            ["config/profiles/my-profile.json"] = "original profile", ["logs/manager/latest.log"] = "original logs"
        };
        internal string Client { get; }
        internal UpdateStorage Storage { get; }
        internal string PrivateKey { get; }
        internal TestFeed Server { get; }

        internal UpdateFixture(string? asset = null, string? unrelatedAsset = null)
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
            if (asset is not null && unrelatedAsset is not null)
            {
                var product = UpdateProtocol.Serialize(new ProductConfiguration { RuntimeAssets = [asset] });
                UpdateStorage.Write(UpdateStorage.Under(Client, "product.json"), product);
                UpdateStorage.Write(UpdateStorage.Under(release, "product.json"), product);
                WriteClient(asset, "old asset");
                WriteClient(unrelatedAsset, "local asset");
                Write(release, asset, "new asset");
                Write(release, unrelatedAsset, "not packaged");
            }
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
            WriteClient("Wow.Updater.exe", "stable updater");
            Write(release, "Wow.Updater.exe", "updater must not update itself");
            Write(release, "runtimes/win-x64/native/test-resource.dll", "new resource");
            UpdateStorage.Write(Storage.FeedPath,
                UpdateProtocol.Serialize(new UpdateFeedSettings("https://updates.example.test/release/latest.json",
                    key.ExportSubjectPublicKeyInfoPem())));
            _releaseProduct = ProductConfiguration.Load(release);
            UpdatePackage.Build(release, output, "2.0", Commit, privateKeyPath);
            Server = new TestFeed(File.ReadAllBytes(Path.Combine(output, "latest.json")),
                File.ReadAllBytes(Path.Combine(output, "WOWwow-update-2.0.0.0.zip")));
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
                "customer accounts, preferences, device config, layout, profiles and logs survive");
            using var archive = new ZipArchive(new MemoryStream(Server.Package), ZipArchiveMode.Read);
            Require(archive.Entries.All(entry => UpdateProtocol.IsRuntimePath(entry.FullName, _releaseProduct)),
                "release archive contains only runtime paths");
        }

        public void Dispose()
        {
            var resolved = Path.GetFullPath(_root);
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (!string.Equals(Path.GetDirectoryName(resolved), temp, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(resolved).StartsWith("wowwow-update-test-", StringComparison.Ordinal) ||
                (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Refusing to delete a directory outside this test fixture.");
            Directory.Delete(resolved, recursive: true);
        }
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
