namespace Wow.Infrastructure.Config;

internal sealed class WowDataPaths(string root)
{
    public static WowDataPaths Current { get; } = new(DefaultRoot("WOWwow"));

    public static string DefaultRoot(string packageId) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), packageId);

    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    public string? ConfigDirectory { private get; init; }
    public string? AccountsFile { private get; init; }
    public string? LogDirectory { private get; init; }
    public string? LicenseFile { private get; init; }
    public string? OwnerGrantFile { private get; init; }
    public string? LicensePublicKeyFile { private get; init; }
    public string? SharedNavigationSettingsFile { private get; init; }
    public string Config => ConfigDirectory ?? Path.Combine(Root, "config");
    public string Accounts => AccountsFile ?? Path.Combine(Config, "accounts.json");
    public string AccountSchemes => Path.Combine(Config, "account-schemes.json");
    public string MaintenanceSchemes => Path.Combine(Config, "maintenance-schemes.json");
    public string CampNpcs => Path.Combine(Config, "camp-npcs.json");
    public string FreeHuntPoints => Path.Combine(Config, "free-hunt-points.json");
    public string SharedRoutes => Path.Combine(Config, "shared-routes.json");
    public string CleanupRoutes => Path.Combine(Config, "cleanup-routes.json");
    public string SharedMonsterFilters => Path.Combine(Config, "shared-monster-filters.json");
    public string Hardware => Path.Combine(Config, "hardware.json");
    public string Settings => Path.Combine(Config, "settings.json");
    public string NavigationSettings => SharedNavigationSettingsFile ?? Path.Combine(Config, "navigation-client.json");
    public string Logs => LogDirectory ?? Path.Combine(Root, "logs");
    public string RadarMaps => Path.Combine(Config, "radar-maps");
    public string RadarViewportCache => Path.Combine(Root, "radar-viewport-cache.v1.json");
    public string NavigationCache => Path.Combine(Root, "navigation-mesh-cache");
    public string Workers => Path.Combine(Root, "workers");
    public string LicenseCredential => LicenseFile ?? Path.Combine(Config, "license.dat");
    public string OwnerGrant => OwnerGrantFile ?? Path.Combine(Config, "owner-license.json");
    public string LicensePublicKey => LicensePublicKeyFile ?? Path.Combine(Config, "license-public.pem");

    public string WorkerLogs(Guid id) => LogDirectory is null
        ? Path.Combine(Workers, id.ToString("N"), "logs")
        : Path.Combine(LogDirectory, "workers", id.ToString("N"));
}
