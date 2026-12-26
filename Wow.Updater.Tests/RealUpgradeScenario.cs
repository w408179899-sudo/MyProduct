using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Wow.Updater;

internal static class RealUpgradeScenario
{
    internal static async Task RunAsync(string oldBuild, string newBuild, string? huntTests = null)
    {
        var fixture = Directory.CreateTempSubdirectory("wow-real-upgrade-");
        try
        {
            var oldProduct = ProductConfiguration.Load(oldBuild);
            var product = ProductConfiguration.Load(newBuild);
            if (oldProduct.PackageId != product.PackageId || oldProduct.ClientExecutable != product.ClientExecutable ||
                oldProduct.ClientAssembly != product.ClientAssembly || oldProduct.InstallerExecutable != product.InstallerExecutable)
                throw new InvalidOperationException("The old and new fixtures must describe the same product.");
            var oldVersion = ReadVersion(oldBuild, product);
            var newVersion = ReadVersion(newBuild, product);
            Require(UpdateProtocol.ReadVersion(newVersion) > UpdateProtocol.ReadVersion(oldVersion), "Fixture upgrade must increase version.");

            var install = fixture.CreateSubdirectory("install").FullName;
            CopyFixture(oldBuild, install, oldProduct);
            var storage = new UpdateStorage(install);
            using var signer = RSA.Create(2048);
            var signingKey = Path.Combine(fixture.FullName, "test-private.pem");
            await File.WriteAllTextAsync(signingKey, signer.ExportPkcs8PrivateKeyPem());
            var feed = fixture.CreateSubdirectory("feed").FullName;
            UpdatePackage.Build(newBuild, feed, newVersion, new string('b', 40), signingKey);
            UpdateStorage.Write(storage.FeedPath, UpdateProtocol.Serialize(new UpdateFeedSettings(
                "https://update-fixture.example.test/release/latest.json", signer.ExportSubjectPublicKeyInfoPem())));
            var sampleConfig = Path.Combine(install, "config", "synthetic-customer.json");
            await File.WriteAllTextAsync(sampleConfig, """{"example":"preserve"}""");
            var configBefore = UpdateProtocol.Digest(sampleConfig);
            var database = Path.Combine(install, "config", "combat-learning.db");
            async Task<string?> AppendExperience(int expected, string? digest)
            {
                if (huntTests == null) return null;
                Require(expected == 0 ? !File.Exists(database) : UpdateProtocol.Digest(database) == digest,
                    "The pending hunt database changed during installation.");
                var start = new ProcessStartInfo(huntTests)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.ArgumentList.Add("--hunt-upgrade-fixture");
                start.ArgumentList.Add(Path.GetDirectoryName(database)!);
                start.ArgumentList.Add(expected.ToString());
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Missing hunt fixture.");
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                try { await process.WaitForExitAsync(deadline.Token); }
                finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
                Console.Write(await stdout);
                Require(process.ExitCode == 0, "Hunt fixture failed. " + await stderr);
                var updated = UpdateProtocol.Digest(database);
                Require(updated != digest, "The hunt fixture did not persist new experience.");
                return updated;
            }
            var pending = await AppendExperience(0, null);
            var original = UpdateProtocol.Digest(Path.Combine(install, product.ClientAssembly));
            var expected = UpdateProtocol.Digest(Path.Combine(newBuild, product.ClientAssembly));
            using var transport = new LocalPackageTransport(feed);
            using var http = new HttpClient(transport);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

            Task<PreparedUpdate?> Prepare() => UpdateClient.PrepareAsync(install, oldVersion, _ => { }, http, timeout.Token);
            var rejected = await Prepare() ?? throw new InvalidOperationException("Missing the first staged update.");
            try
            {
                UpdateInstaller.Apply(storage, rejected.JobId, oldVersion, _ => RunProbe(Guid.NewGuid().ToString("N")));
                throw new Exception("A mismatched startup probe should have caused rollback.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("启动检查失败", StringComparison.Ordinal)) { }
            Require(ReadVersion(install, product) == oldVersion &&
                UpdateProtocol.Digest(Path.Combine(install, product.ClientAssembly)) == original &&
                UpdateProtocol.Digest(sampleConfig) == configBefore && !File.Exists(storage.PendingPath),
                "The real failed apphost probe rolls the original application back byte-for-byte.");

            pending = await AppendExperience(1, pending);
            var accepted = await Prepare() ?? throw new InvalidOperationException("Missing the second staged update.");
            UpdateInstaller.Apply(storage, accepted.JobId, oldVersion, RunProbe);
            Require(ReadVersion(install, product) == newVersion &&
                UpdateProtocol.Digest(Path.Combine(install, product.ClientAssembly)) == expected &&
                UpdateProtocol.Digest(sampleConfig) == configBefore && !File.Exists(storage.PendingPath),
                "The new apphost boots from installed binaries and preserves the synthetic customer files.");
            Require(await Prepare() is null, "A completed release cannot reinstall the same version.");
            await AppendExperience(2, pending);

            bool RunProbe(string id)
            {
                var start = new ProcessStartInfo(Path.Combine(install, product.ClientExecutable))
                {
                    WorkingDirectory = install,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("WOWWOW_", StringComparison.OrdinalIgnoreCase)).ToArray())
                    start.Environment.Remove(name);
                // An isolated update probe creates its own data paths.
                start.Environment["WOWWOW_DATA_ROOT"] = "?invalid-probe-data-root";
                start.ArgumentList.Add("--update-probe");
                start.ArgumentList.Add(id);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the probe.");
                try { return process.WaitForExit(20_000) && process.ExitCode == 0; }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        process.WaitForExit(5_000);
                    }
                }
            }
        }
        finally { fixture.Delete(recursive: true); }
    }

    private static string ReadVersion(string path, ProductConfiguration product) =>
        AssemblyName.GetAssemblyName(Path.Combine(path, product.ClientAssembly)).Version?.ToString()
        ?? throw new InvalidOperationException("Fixture client has no version.");

    private static void CopyFixture(string oldBuild, string install, ProductConfiguration product)
    {
        foreach (var file in Directory.EnumerateFiles(oldBuild, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        }))
        {
            var relative = Path.GetRelativePath(oldBuild, file);
            if (!UpdateProtocol.IsRuntimePath(relative.Replace('\\', '/'), product) &&
                relative != "product.json" && relative != product.InstallerExecutable &&
                relative != product.InstallerPrefix + "dll" && relative != product.InstallerPrefix + "deps.json" &&
                relative != product.InstallerPrefix + "runtimeconfig.json")
                continue;
            var destination = Path.Combine(install, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    private sealed class LocalPackageTransport(string feed) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = request.RequestUri;
            var file = uri?.Segments.LastOrDefault() ?? "";
            if (request.Method != HttpMethod.Get || uri?.Host != "update-fixture.example.test" ||
                uri.AbsolutePath != "/release/" + file || file.Contains('/') || file.Contains('\\'))
                throw new InvalidOperationException("The updater left the mock feed.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(File.OpenRead(Path.Combine(feed, file)))
            });
        }
    }
}
