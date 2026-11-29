using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wow.Core.Common;
using Wow.Core.Licensing;

namespace Wow.Infrastructure.Licensing;

public sealed class SignedOwnerLicenseGrantProvider : IOwnerLicenseGrantProvider
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _path;
    private readonly IDeviceIdentityProvider _deviceIdentityProvider;
    private readonly string _publicKeyPath;
    private readonly string _productId;

    public SignedOwnerLicenseGrantProvider(
        string path,
        IDeviceIdentityProvider deviceIdentityProvider,
        string publicKeyPath, string productId = "WOWwow")
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? throw new ArgumentException("Owner license grant path cannot be empty.", nameof(path))
            : Path.GetFullPath(path);
        _deviceIdentityProvider = deviceIdentityProvider
            ?? throw new ArgumentNullException(nameof(deviceIdentityProvider));
        _publicKeyPath = Path.GetFullPath(publicKeyPath);
        _productId = productId;
    }

    public async Task<OperationResult<bool>> IsAuthorizedAsync(
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
        {
            return OperationResult<bool>.Ok(false);
        }

        try
        {
            var json = await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false);
            var document = JsonSerializer.Deserialize<OwnerLicenseGrantDocument>(json, JsonOptions);
            if (document is null
                || document.Version != CurrentVersion
                || !IsSha256Hex(document.DeviceHash)
                || string.IsNullOrWhiteSpace(document.Signature))
            {
                return OperationResult<bool>.Fail("Owner license grant format is invalid.");
            }

            var deviceResult = _deviceIdentityProvider.GetDeviceHash();
            if (!deviceResult.Success || !IsSha256Hex(deviceResult.Value))
            {
                return OperationResult<bool>.Fail(
                    deviceResult.Error ?? "Current device identity is unavailable.");
            }

            var normalizedGrantHash = document.DeviceHash.Trim().ToLowerInvariant();
            var normalizedDeviceHash = deviceResult.Value!.Trim().ToLowerInvariant();
            if (!string.Equals(normalizedGrantHash, normalizedDeviceHash, StringComparison.Ordinal))
            {
                return OperationResult<bool>.Fail("Owner license grant does not match this device.");
            }

            var signature = Convert.FromBase64String(document.Signature);
            var payload = SignaturePayload(_productId, normalizedGrantHash);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(await File.ReadAllTextAsync(_publicKeyPath, cancellationToken).ConfigureAwait(false));
            if (!ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256))
            {
                return OperationResult<bool>.Fail("Owner license grant signature is invalid.");
            }

            return OperationResult<bool>.Ok(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is IOException
                or UnauthorizedAccessException
                or CryptographicException
                or JsonException
                or FormatException or ArgumentException)
        {
            return OperationResult<bool>.Fail("Failed to read owner license grant: " + ex.Message);
        }
    }

    public static void Issue(string grantFile, string privateKeyFile, string productId, string deviceHash)
    {
        if (!IsSha256Hex(deviceHash))
            throw new ArgumentException("设备标识必须是 64 位十六进制摘要。", nameof(deviceHash));
        ArgumentException.ThrowIfNullOrWhiteSpace(productId);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(File.ReadAllText(privateKeyFile));
        var normalized = deviceHash.ToLowerInvariant();
        var grant = new OwnerLicenseGrantDocument
        {
            Version = CurrentVersion,
            DeviceHash = normalized,
            Signature = Convert.ToBase64String(ecdsa.SignData(SignaturePayload(productId, normalized), HashAlgorithmName.SHA256))
        };
        using var stream = new FileStream(grantFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, grant, JsonOptions);
        stream.Flush(flushToDisk: true);
    }

    private static byte[] SignaturePayload(string productId, string hash) =>
        Encoding.UTF8.GetBytes(productId + ".OwnerLicenseGrant.v1|" + hash);

    private static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        return value.All(character =>
            character is >= '0' and <= '9'
            or >= 'a' and <= 'f'
            or >= 'A' and <= 'F');
    }

    private sealed class OwnerLicenseGrantDocument
    {
        public int Version { get; set; }

        public string DeviceHash { get; set; } = string.Empty;

        public string Signature { get; set; } = string.Empty;
    }
}
