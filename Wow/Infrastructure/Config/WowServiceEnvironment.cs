using System.Globalization;
using Wow.Application.Licensing;
using Wow.Updater;

namespace Wow.Infrastructure.Config;

internal sealed class WowServiceEnvironment
{
    private readonly Func<string, string?> _read;

    public WowServiceEnvironment(Func<string, string?>? read = null) =>
        _read = read ?? Environment.GetEnvironmentVariable;

    public WowDataPaths ResolvePaths(string installRoot, ProductConfiguration product)
    {
        var root = PathValue(Text("DATA_ROOT") ?? product.DataRoot) ?? WowDataPaths.DefaultRoot(product.PackageId);
        return new WowDataPaths(root)
        {
            ConfigDirectory = PathValue(Text("CONFIG_ROOT")),
            AccountsFile = PathValue(Text("ACCOUNT_CONFIG_PATH")),
            LogDirectory = PathValue(Text("LOG_DIRECTORY")),
            LicenseFile = PathValue(Text("LICENSE_CREDENTIAL_PATH")),
            OwnerGrantFile = PathValue(Text("OWNER_LICENSE_GRANT_PATH")),
            LicensePublicKeyFile = PathValue(Text("LICENSE_PUBLIC_KEY_PATH")),
            SharedNavigationSettingsFile = WowDataPaths.Current.NavigationSettings
        };

        string? PathValue(string? value) => string.IsNullOrWhiteSpace(value) ? null :
            Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim()), installRoot);
    }

    public string LicenseServer(ProductConfiguration product) =>
        Text("LICENSE_SERVER_URL") ?? product.LicenseServerUrl ?? "https://account-auth-server.w408179899.workers.dev/";

    public string? CloudUrl => Text("CLOUD_URL");
    public string? CloudToken => Text("CLOUD_TOKEN");

    public TimeSpan LicenseRequestTimeout(ProductConfiguration product) =>
        Seconds("LICENSE_REQUEST_TIMEOUT_SECONDS", product.LicenseRequestTimeoutSeconds);

    public LicenseCoordinatorOptions LicenseOptions(ProductConfiguration product, string version) => new()
    {
        ClientVersion = version,
        HeartbeatInterval = Seconds("LICENSE_HEARTBEAT_SECONDS", product.LicenseHeartbeatSeconds),
        HeartbeatRetryCount = int.TryParse(Text("LICENSE_HEARTBEAT_RETRY_COUNT"), NumberStyles.None,
            CultureInfo.InvariantCulture, out var count) && count is >= 0 and <= 10
            ? count : product.LicenseHeartbeatRetryCount,
        HeartbeatRetryDelay = Seconds("LICENSE_HEARTBEAT_RETRY_DELAY_SECONDS", product.LicenseHeartbeatRetryDelaySeconds)
    };

    public bool? FileLoggingOverride => Text("ENABLE_LOGGING")?.ToLowerInvariant() switch
    {
        "true" or "1" or "yes" or "y" or "on" or "enabled" => true,
        "false" or "0" or "no" or "n" or "off" or "disabled" => false,
        _ => null
    };

    private string? Text(string key)
    {
        var value = _read("WOWWOW_" + key);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private TimeSpan Seconds(string key, int defaultSeconds)
    {
        if (double.TryParse(Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            double.IsFinite(seconds) && seconds is >= .001 and <= 86_400)
            return TimeSpan.FromSeconds(seconds);
        return TimeSpan.FromSeconds(defaultSeconds);
    }
}
