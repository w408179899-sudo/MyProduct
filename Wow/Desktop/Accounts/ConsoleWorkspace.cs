using Wow.Application.Accounts;
using Wow.Application.Licensing;
using Wow.Core.Configuration;
using Wow.Core.Diagnostics;
using Wow.Core.Localization;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Licensing;
using Wow.Infrastructure.Vmm;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.WorkerProcesses;
using Wow.Updater;

namespace Wow.Desktop.Accounts;

internal sealed class ConsoleWorkspace : IAsyncDisposable
{
    private readonly WorkerAuthorization? _workerAuthorization;
    private ManagerSettings _currentSettings;
    private readonly CancellationTokenSource _navigationShutdown = new();
    private readonly object _navigationGate = new();
    private Task? _navigationWarmup;
    private bool _closing;

    public ConsoleWorkspace(string installRoot, WowDataPaths paths, ProductConfiguration product,
        IAccountRuntime? runtime = null, WowServiceEnvironment? serviceEnvironment = null)
    {
        serviceEnvironment ??= new WowServiceEnvironment(_ => null);
        InstallRoot = Path.GetFullPath(installRoot);
        Paths = paths;
        RestPlans = new(paths.Workers, TimeProvider.System);
        Product = product;
        Settings = new(paths.Settings);
        NavigationClient = new(paths);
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
        NavigationCache = NavigationMeshCache.ForRuntime(paths, InstallRoot, usePreparedMap: CurrentSettings.UsePreparedNavigationMap);
        RadarViews = new(paths.RadarViewportCache);
        if (product.RequireAuthorization)
            _workerAuthorization = new WorkerAuthorization(paths.Root, License);
        var accounts = new JsonAccountProfileStore(paths.Accounts);
        var hardware = new JsonHardwareProfileStore(paths.Hardware);
        var devices = new WindowsHardwareDevices(probeGuard: Program.CreateDeviceGuard(paths, product));
        Workers = new WorkerProcessManager(paths.Workers, Path.Combine(InstallRoot, product.ClientExecutable), product.PackageId, Logger,
            async (id, token) =>
            {
                // The manager invokes this callback only after the workspace has initialized Runtime.
                if (AccountSetup.ResolveForStart(id, accounts, hardware, Runtime!) is { } binding)
                    await devices.ValidateWorkerDmaAsync(binding, token).ConfigureAwait(false);
            });
        Runtime = runtime ?? new AccountWorkerRuntime(Workers, License,
            product.RequireAuthorization, Logger);
        var scheduledGame = new DmaScheduledGame(accounts,
            hardware, () => Program.CreateDeviceGuard(paths, product), InstallRoot, Logger,
            async token => !product.RequireAuthorization || License.IsAuthorized ||
                (await License.InitializeAsync(token).ConfigureAwait(false)).IsAuthorized,
            () => !product.RequireAuthorization || License.IsAuthorized);
        Schedules = new AccountWorkerSchedules(paths.Workers, Runtime, scheduledGame, Logger);
    }

    public string InstallRoot { get; }
    public WowDataPaths Paths { get; }
    public ProductConfiguration Product { get; }
    public IAccountRuntime Runtime { get; }
    internal WorkerProcessManager Workers { get; }
    public WeeklyRestPlanStore RestPlans { get; }
    public AccountWorkerSchedules Schedules { get; }
    public JsonManagerSettingsStore Settings { get; }
    public ManagerSettings CurrentSettings => Volatile.Read(ref _currentSettings);
    public FileAppLogger Logger { get; }
    public LicenseCoordinator License { get; }
    public Wow.Infrastructure.Accounts.CloudPlanClient CloudPlans { get; }
    public NavigationMeshCache NavigationCache { get; }
    internal RadarViewportCache RadarViews { get; }
    public NavigationClientSettings NavigationClient { get; }
    public string AssemblyVersion { get; }

    public void SaveSettings(ManagerSettings settings)
    {
        Settings.Save(settings);
        Volatile.Write(ref _currentSettings, settings);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Task? warmup;
            lock (_navigationGate)
            {
                _closing = true;
                warmup = _navigationWarmup;
            }
            _navigationShutdown.Cancel();
            try
            {
                if (warmup is not null) await warmup.ConfigureAwait(false);
            }
            finally { await License.DisposeAsync().ConfigureAwait(false); }
        }
        finally
        {
            _navigationShutdown.Dispose();
            _workerAuthorization?.Dispose();
            CloudPlans.Dispose();
            Logger.Dispose();
        }
    }

    public void WarmNavigation(RoutePosition? position = null)
    {
        lock (_navigationGate)
        {
            if (_closing || _navigationWarmup is { IsCompleted: false }) return;
            var token = _navigationShutdown.Token;
            _navigationWarmup = Task.Run(() => Warm(token));
        }

        void Warm(CancellationToken token)
        {
            try
            {
                var hint = position is null ? NavigationCache.ReadHint() : null;
                var directory = ReadNavigationDirectory();
                if (string.IsNullOrWhiteSpace(directory)) return;
                if ((position ?? hint?.Position) is { } anchor)
                {
                    ClientGroundNavigation.WarmAround(directory, anchor, NavigationCache, token, logger: Logger);
                    if (position is not null) NavigationCache.SaveHint(directory, anchor);
                }
                else if (BundledNavigationArchive.Exists(directory))
                {
                    using var archive = BundledNavigationArchive.Open(directory);
                    _ = NavigationMeshCache.Identity(archive);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
            {
                Logger.Warn("coordinate_navigation.warmup_failed", new Dictionary<string, object?> { ["reason"] = error.Message });
            }
        }
    }

    public string ReadNavigationDirectory() => NavigationClient.Resolve();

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
