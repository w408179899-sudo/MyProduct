using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wow.Updater;

internal sealed record UpdateFeedSettings(string ManifestUrl, string PublicKeyPem)
{
    public Uri Address => UpdateProtocol.RequireHttps(ManifestUrl);
}

internal sealed record UpdateFile(string Path, long Size, string Sha256);
internal sealed record UpdateManifest(int Schema, string Version, string Commit, string Package,
    long PackageSize, string PackageSha256, UpdateFile[] Files);
internal sealed record SignedManifest(string Payload, string Signature);
internal sealed record InstalledUpdate(string Version, string Commit);
internal sealed record UpdateResult(string Message);

internal static class UpdateProtocol
{
    internal const string ManifestName = "latest.json";
    internal const int MaxManifestBytes = 512 * 1024;
    internal const long MaxPackageBytes = 1024L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal static string[] RequiredFiles => RequiredFilesFor(new ProductConfiguration());

    internal static string[] RequiredFilesFor(ProductConfiguration product) =>
        [product.ClientExecutable, product.ClientAssembly, product.ClientAssemblyName + ".deps.json",
         product.ClientAssemblyName + ".runtimeconfig.json", "Hardware.Dma.dll", "Hardware.KmBox.dll",
         "FTD3XX.dll", "Wow.Runtime.dll", "BehaviorEngine.dll"];

    internal static string PackageName(string version, ProductConfiguration? product = null) =>
        $"{(product ?? new ProductConfiguration()).PackageId}-update-{version}.zip";

    internal static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);

    internal static T Parse<T>(byte[] bytes) where T : class =>
        JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("更新数据为空。");

    internal static T Read<T>(string path) where T : class
    {
        if (new FileInfo(path).Length > MaxManifestBytes)
            throw new InvalidDataException("更新数据文件过大。");
        return Parse<T>(File.ReadAllBytes(path));
    }

    internal static Uri RequireHttps(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("更新地址必须是有效的 HTTPS 地址。");
        return uri;
    }

    internal static Version ReadVersion(string? value)
    {
        if (!Version.TryParse(value, out var version))
            throw new InvalidDataException("更新版本号无效。");
        return new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    }

    internal static bool IsRuntimePath(string? path, ProductConfiguration? product = null)
    {
        product ??= new ProductConfiguration();
        if (!TrySplitSafePath(path, out var parts))
            return false;
        var file = path!;
        if (parts.Length == 1)
            return !file.StartsWith(product.InstallerPrefix, StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".Tests.dll", StringComparison.OrdinalIgnoreCase) &&
                (RequiredFilesFor(product).Contains(file, StringComparer.OrdinalIgnoreCase) ||
                 file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
        if (parts[0].Equals("assets", StringComparison.OrdinalIgnoreCase))
            return product.RuntimeAssets.Contains(file, StringComparer.OrdinalIgnoreCase);
        return parts.Length >= 4 && parts[0].Equals("runtimes", StringComparison.OrdinalIgnoreCase) &&
            (parts[2].Equals("native", StringComparison.OrdinalIgnoreCase) ||
             parts[2].Equals("lib", StringComparison.OrdinalIgnoreCase)) &&
            file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAssetPath(string? path) =>
        TrySplitSafePath(path, out var parts) &&
        parts.Length >= 2 && parts[0].Equals("assets", StringComparison.OrdinalIgnoreCase);

    private static bool TrySplitSafePath(string? path, out string[] parts)
    {
        parts = path is { Length: > 0 and <= 240 } ? path.Split('/') : [];
        return parts.Length > 0 && parts.All(part => part.Length is > 0 and <= 100 &&
            part[0] != '.' && part[^1] != '.' && !IsReservedDeviceName(part) &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'));
    }

    internal static bool IsReservedDeviceName(string part)
    {
        var stem = part.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                 stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]);
    }

    internal static UpdateManifest Verify(byte[] document, string publicKeyPem, ProductConfiguration? product = null)
    {
        if (document.Length > MaxManifestBytes)
            throw new InvalidDataException("更新清单过大。");
        var signed = Parse<SignedManifest>(document);
        var payload = Convert.FromBase64String(signed.Payload);
        using var key = RSA.Create();
        key.ImportFromPem(publicKeyPem);
        if (key.KeySize < 2048 || !key.VerifyData(payload, Convert.FromBase64String(signed.Signature),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new InvalidDataException("更新清单签名校验失败。");
        var manifest = Parse<UpdateManifest>(payload);
        Validate(manifest, product);
        return manifest;
    }

    internal static byte[] Sign(UpdateManifest manifest, string privateKeyPem, ProductConfiguration? product = null)
    {
        Validate(manifest, product);
        using var key = RSA.Create();
        key.ImportFromPem(privateKeyPem);
        if (key.KeySize < 2048)
            throw new InvalidDataException("更新签名密钥需要至少 2048 位。");
        var data = Serialize(manifest);
        return Serialize(new SignedManifest(Convert.ToBase64String(data),
            Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))));
    }

    internal static void Validate(UpdateManifest manifest, ProductConfiguration? product = null)
    {
        _ = ReadVersion(manifest.Version);
        if (manifest.Schema != 1 || manifest.Commit is null || manifest.Commit.Length != 40 ||
            !manifest.Commit.All(char.IsAsciiHexDigit) || manifest.Package is null ||
            !manifest.Package.Equals(PackageName(manifest.Version, product), StringComparison.Ordinal) ||
            manifest.PackageSize is <= 0 or > MaxPackageBytes || !IsDigest(manifest.PackageSha256) ||
            manifest.Files is null || manifest.Files.Length is 0 or > 512)
            throw new InvalidDataException("更新清单格式无效。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null || !IsRuntimePath(file.Path, product) || !names.Add(file.Path) ||
                file.Size is <= 0 or > MaxPackageBytes || !IsDigest(file.Sha256))
                throw new InvalidDataException("更新清单含有无效文件。");
            total += file.Size;
        }
        if (total > MaxPackageBytes || RequiredFilesFor(product ?? new ProductConfiguration()).Any(path => !names.Contains(path)))
            throw new InvalidDataException("更新包超出容量限制，或缺少必需的程序文件。");
    }

    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    internal static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static void VerifyFile(string path, long size, string hash)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != size || !Digest(path).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("文件校验失败：" + Path.GetFileName(path));
    }

    internal static string MutexName(string root) =>
        @"Local\WOWwow.Update." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
}
