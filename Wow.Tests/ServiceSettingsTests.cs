using Wow.Core.Accounts;
using Wow.Core.Configuration;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Diagnostics;
using Wow.Updater;

namespace Wow.Tests;

internal static class ServiceSettingsTests
{
    public static void EnvironmentPrecedence()
    {
        var install = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "wow-service-options"));
        var product = new ProductConfiguration
        {
            DataRoot = "configured-data",
            LicenseServerUrl = "https://configured.example.test/",
            LicenseRequestTimeoutSeconds = 22,
            LicenseHeartbeatSeconds = 123,
            LicenseHeartbeatRetryCount = 5
        };
        var values = new Dictionary<string, string?>
        {
            ["WOWWOW_DATA_ROOT"] = " data ",
            ["WOWWOW_CONFIG_ROOT"] = "config-override",
            ["WOWWOW_ACCOUNT_CONFIG_PATH"] = @"files\accounts.json",
            ["WOWWOW_LOG_DIRECTORY"] = "log-override",
            ["WOWWOW_LICENSE_CREDENTIAL_PATH"] = @"licenses\local.dat",
            ["WOWWOW_OWNER_LICENSE_GRANT_PATH"] = @"licenses\grant.json",
            ["WOWWOW_LICENSE_PUBLIC_KEY_PATH"] = @"licenses\public.pem",
            ["WOWWOW_LICENSE_SERVER_URL"] = " https://fixture.example.test/api-base ",
            ["WOWWOW_ENABLE_LOGGING"] = " OFF ",
            ["WOWWOW_LICENSE_HEARTBEAT_SECONDS"] = "1.125",
            ["WOWWOW_LICENSE_HEARTBEAT_RETRY_COUNT"] = "0",
            ["WOWWOW_LICENSE_HEARTBEAT_RETRY_DELAY_SECONDS"] = "0.01",
            ["WOWWOW_LICENSE_REQUEST_TIMEOUT_SECONDS"] = "0.5"
        };
        var environment = new WowServiceEnvironment(key => values.GetValueOrDefault(key));
        var paths = environment.ResolvePaths(install, product);
        var worker = Guid.NewGuid();
        Require(paths.Root == Path.Combine(install, "data") &&
            paths.Config == Path.Combine(install, "config-override") &&
            paths.Hardware == Path.Combine(paths.Config, "hardware.json") &&
            paths.Accounts == Path.Combine(install, "files", "accounts.json") &&
            paths.Workers == Path.Combine(paths.Root, "workers") &&
            paths.Logs == Path.Combine(install, "log-override") &&
            paths.WorkerLogs(worker) == Path.Combine(paths.Logs, "workers", worker.ToString("N")) &&
            paths.LicenseCredential == Path.Combine(install, "licenses", "local.dat") &&
            paths.OwnerGrant == Path.Combine(install, "licenses", "grant.json") &&
            paths.LicensePublicKey == Path.Combine(install, "licenses", "public.pem"),
            "Specific paths override the config root, and relative paths resolve against the installation.");
        var license = environment.LicenseOptions(product, "test-version");
        Require(environment.LicenseServer(product) == "https://fixture.example.test/api-base" &&
            environment.FileLoggingOverride == false &&
            environment.LicenseRequestTimeout(product) == TimeSpan.FromMilliseconds(500) &&
            license.HeartbeatInterval == TimeSpan.FromMilliseconds(1125) &&
            license.HeartbeatRetryDelay == TimeSpan.FromMilliseconds(10) &&
            license.HeartbeatRetryCount == 0 && license.ClientVersion == "test-version",
            "Valid typed environment overrides reach the licensing and logging options.");

        foreach (var invalid in new[] { "NaN", "Infinity", "-Infinity", "0", "-2", "0.00000001", "86401" })
        {
            values["WOWWOW_LICENSE_HEARTBEAT_SECONDS"] = invalid;
            values["WOWWOW_LICENSE_HEARTBEAT_RETRY_DELAY_SECONDS"] = invalid;
            values["WOWWOW_LICENSE_REQUEST_TIMEOUT_SECONDS"] = invalid;
            values["WOWWOW_LICENSE_HEARTBEAT_RETRY_COUNT"] = "11";
            values["WOWWOW_ENABLE_LOGGING"] = "unknown";
            var resolved = environment.LicenseOptions(product, "test-version");
            Require(resolved.HeartbeatInterval == TimeSpan.FromSeconds(123) &&
                resolved.HeartbeatRetryDelay == TimeSpan.FromSeconds(product.LicenseHeartbeatRetryDelaySeconds) &&
                resolved.HeartbeatRetryCount == 5 && environment.LicenseRequestTimeout(product) == TimeSpan.FromSeconds(22) &&
                environment.FileLoggingOverride is null, "Invalid overrides preserve the configured defaults.");
        }
        values.Clear();
        paths = environment.ResolvePaths(install, product);
        Require(paths.Root == Path.Combine(install, "configured-data") &&
            paths.WorkerLogs(worker) == Path.Combine(paths.Workers, worker.ToString("N"), "logs") &&
            environment.LicenseServer(product) == product.LicenseServerUrl, "File configuration works independently.");

        var defaultProduct = new ProductConfiguration { LicenseServerUrl = null };
        Require(environment.LicenseServer(defaultProduct) == "https://account-auth-server.w408179899.workers.dev/" &&
            !defaultProduct.RequireAuthorization,
            "A package with no license server configured uses the shared server without requiring authorization.");
    }

    public static void LoggingPolicy()
    {
        var root = Directory.CreateTempSubdirectory("wow-log-policy-");
        try
        {
            var paths = new WowDataPaths(root.FullName);
            var worker = Guid.NewGuid();
            var accounts = new JsonAccountProfileStore(paths.Accounts);
            var settings = new JsonManagerSettingsStore(paths.Settings);
            var policy = new WorkerLogSettings(paths);
            Directory.CreateDirectory(paths.Config);
            File.WriteAllText(paths.Accounts, $$"""{"version":1,"profiles":[{"id":"{{worker}}","name":"fixture","characterName":""}]}""");
            Require(policy.Read().EnableFileLogging, "Previous account files default to enabled.");
            File.WriteAllText(paths.Settings, """{"CloseToTray":true,"EnableFileLogging":false,"LogRetentionHours":48,"LogDirectoryMiB":12}""");
            var previous = settings.Load();
            Require(previous.CloseToTray && !previous.EnableFileLogging && previous.LogRetentionHours == 48 &&
                previous.LogDirectoryMiB == 12, "Legacy flat settings preserve every supported field.");
            settings.Save(new ManagerSettings { EnableFileLogging = false, LogRetentionHours = 72 });
            Require(!policy.Read().EnableFileLogging && policy.Read().LogRetentionHours == 72,
                "The global toggle applies to an existing worker, and shares retention settings.");
            Require(new WorkerLogSettings(paths, true).Read().EnableFileLogging,
                "The environment may override the global toggle.");
            settings.Save(new ManagerSettings());
            accounts.Update(items => items.Select(item => item with { EnableFileLogging = false }).ToArray());
            Require(policy.Read().EnableFileLogging && new WorkerLogSettings(paths, true).Read().EnableFileLogging,
                "The global toggle applies even to accounts with an old opt-out.");

            File.WriteAllText(paths.Accounts, "{");
            Require(policy.Read().EnableFileLogging, "The logging policy does not depend on the account store.");
            File.Delete(paths.Accounts);
            accounts.Update(_ => [new AccountProfile(worker, "fixture", "", null)]);
            var directory = paths.WorkerLogs(worker);
            using var logger = new FileAppLogger(directory, globalSettings: policy.Read);
            logger.Warn("worker.task_retry", new Dictionary<string, object?> { ["error"] = "fixture" });
            settings.Save(new ManagerSettings { EnableFileLogging = false });
            logger.Warn("worker.task_retry", new Dictionary<string, object?> { ["error"] = "fixture" });
            settings.Save(new ManagerSettings());
            logger.Warn("worker.task_retry", new Dictionary<string, object?> { ["error"] = "fixture" });
            Require(File.ReadAllLines(Path.Combine(directory, "latest.log")).Length == 2,
                "Re-enabling logging clears sampled entries from the previous logging session.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Require(bool valid, string detail)
    {
        if (!valid) throw new InvalidOperationException(detail);
    }
}
