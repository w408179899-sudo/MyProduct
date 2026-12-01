using Wow.Application.Accounts;
using Wow.Application.Licensing;
using Wow.Core.Configuration;
using Wow.Core.Diagnostics;
using Wow.Core.Localization;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Licensing;
using Wow.Infrastructure.WorkerProcesses;
using Wow.Updater;

namespace Wow.Desktop.Accounts;

internal sealed class ConsoleWorkspace : IAsyncDisposable
{
    private readonly WorkerAuthorization? _workerAuthorization;
    private ManagerSettings _currentSettings;

    public ConsoleWorkspace(string installRoot, WowDataPaths paths, ProductConfiguration product,
        IAccountRuntime? runtime = null, WowServiceEnvironment? serviceEnvironment = null)
    {
        serviceEnvironment ??= new WowServiceEnvironment(_ => null);
        InstallRoot = Path.GetFullPath(installRoot);
        Paths = paths;
        Product = product;
        Settings = new(paths.Settings);
        _currentSettings = Settings.Load();
        var loggingOverride = serviceEnvironment.FileLoggingOverride;
        Logger = new FileAppLogger(paths.Logs, globalSettings: () =>
        {
            var settings = CurrentSettings;
            return loggingOverride is { } enabled ? settings with { EnableFileLogging = enabled } : settings;
        });
        AssemblyVersion = typeof(ConsoleWorkspace).Assembly.GetName().Version?.ToString() ?? "1.0.0.0";
        try { License = CreateLicense(product, paths, AssemblyVersion, Logger, serviceEnvironment); }
        catch { Logger.Dispose(); throw; }
        CloudPlans = new(paths, serviceEnvironment);
        if (product.RequireAuthorization)
            _workerAuthorization = new WorkerAuthorization(paths.Root, License);
        Runtime = runtime ?? new AccountWorkerRuntime(new WorkerProcessManager(paths.Workers,
            Path.Combine(InstallRoot, product.ClientExecutable), product.PackageId, Logger), License,
            product.RequireAuthorization, Logger);
        Schedules = new AccountWorkerSchedules(paths.Workers, Runtime, Logger);
    }

    public string InstallRoot { get; }
    public WowDataPaths Paths { get; }
    public ProductConfiguration Product { get; }
    public IAccountRuntime Runtime { get; }
    public AccountWorkerSchedules Schedules { get; }
    public JsonManagerSettingsStore Settings { get; }
    public ManagerSettings CurrentSettings => Volatile.Read(ref _currentSettings);
    public FileAppLogger Logger { get; }
    public LicenseCoordinator License { get; }
    public Wow.Infrastructure.Accounts.CloudPlanClient CloudPlans { get; }
    public string AssemblyVersion { get; }

    public void SaveSettings(ManagerSettings settings)
    {
        Settings.Save(settings);
        Volatile.Write(ref _currentSettings, settings);
    }

    public async ValueTask DisposeAsync()
    {
        try { await License.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            _workerAuthorization?.Dispose();
            CloudPlans.Dispose();
            Logger.Dispose();
        }
    }

    private static LicenseCoordinator CreateLicense(ProductConfiguration product, WowDataPaths paths,
        string version, IAppLogger logger, WowServiceEnvironment serviceEnvironment)
    {
        HttpClient? client = null;
        var serverUrl = serviceEnvironment.LicenseServer(product);
        if (!string.IsNullOrWhiteSpace(serverUrl))
        {
            if (!Uri.TryCreate(serverUrl.TrimEnd('/') + "/", UriKind.Absolute, out var address) ||
                address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0 ||
                address.Query.Length != 0 || address.Fragment.Length != 0)
                throw new InvalidDataException(UiText.Get("授权服务地址必须是有效的 HTTPS 基础地址。"));
            client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = address,
                Timeout = serviceEnvironment.LicenseRequestTimeout(product)
            };
        }
        var identity = new WindowsDeviceIdentityProvider(product.PackageId);
        return new LicenseCoordinator(new HttpLicenseApiClient(client),
            new DpapiLicenseCredentialStore(paths.LicenseCredential, product.PackageId), identity, logger,
            serviceEnvironment.LicenseOptions(product, version), ownerLicenseGrantProvider: new SignedOwnerLicenseGrantProvider(
                paths.OwnerGrant, identity, paths.LicensePublicKey, product.PackageId));
    }
}
