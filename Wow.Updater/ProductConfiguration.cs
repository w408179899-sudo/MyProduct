namespace Wow.Updater;

public sealed record ProductConfiguration
{
    public string ProductName { get; init; } = "WOWwow";
    public string PackageId { get; init; } = "WOWwow";
    public string ClientExecutable { get; init; } = "WOWwow.Hardware.exe";
    public string ClientAssembly { get; init; } = "WOWwow.Hardware.dll";
    public string InstallerExecutable { get; init; } = "Wow.Updater.exe";
    public string[] RuntimeAssets { get; init; } = [];
    public string? DataRoot { get; init; }
    public string? LicenseServerUrl { get; init; }
    public bool RequireAuthorization { get; init; }
    public bool HonorRoadhogHardwareLocks { get; init; } = true;
    public int LicenseRequestTimeoutSeconds { get; init; } = 10;
    public int LicenseHeartbeatSeconds { get; init; } = 1800;
    public int LicenseHeartbeatRetryCount { get; init; } = 3;
    public int LicenseHeartbeatRetryDelaySeconds { get; init; } = 5;

    public static ProductConfiguration Load(string installationRoot)
    {
        var path = UpdateStorage.Under(installationRoot, "product.json");
        var product = File.Exists(path) ? UpdateProtocol.Read<ProductConfiguration>(path) : new ProductConfiguration();
        if (string.IsNullOrWhiteSpace(product.ProductName) || !IsName(product.PackageId) ||
            !IsFile(product.ClientExecutable, ".exe") || !IsFile(product.ClientAssembly, ".dll") ||
            !IsFile(product.InstallerExecutable, ".exe") ||
            product.ClientExecutable.Equals(product.InstallerExecutable, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileNameWithoutExtension(product.InstallerExecutable).Equals(
                Path.GetFileNameWithoutExtension(product.ClientAssembly), StringComparison.OrdinalIgnoreCase) ||
            product.LicenseRequestTimeoutSeconds is < 1 or > 300 ||
            product.LicenseHeartbeatSeconds is < 1 or > 86400 ||
            product.LicenseHeartbeatRetryCount is < 0 or > 20 ||
            product.LicenseHeartbeatRetryDelaySeconds is < 1 or > 86400)
            throw new InvalidDataException("product.json 含有无效的产品、程序文件名或授权超时设置。");
        if (product.RuntimeAssets is null || product.RuntimeAssets.Length > 512 ||
            product.RuntimeAssets.Any(path => !UpdateProtocol.IsAssetPath(path)) ||
            product.RuntimeAssets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != product.RuntimeAssets.Length)
            throw new InvalidDataException("product.json 的运行时资源须为 assets/ 下互不重复的文件路径。");
        return product;
    }

    internal string ClientProcessName => Path.GetFileNameWithoutExtension(ClientExecutable);
    internal string ClientAssemblyName => Path.GetFileNameWithoutExtension(ClientAssembly);
    internal string InstallerPrefix => Path.GetFileNameWithoutExtension(InstallerExecutable) + ".";

    private static bool IsName(string? value) => value is { Length: > 0 and <= 80 } && char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool IsFile(string? value, string extension) => IsName(value) &&
        value!.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && !UpdateProtocol.IsReservedDeviceName(value);
}
