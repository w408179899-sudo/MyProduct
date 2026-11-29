using System.Text.Json;
using Wow.Core.Common;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Config;

public sealed class JsonKmBoxNetDeviceConfigStore
{
    private readonly string _path;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true
    };

    public JsonKmBoxNetDeviceConfigStore(string path)
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? throw new ArgumentException("KMBox Net config path cannot be empty.", nameof(path))
            : path;
    }

    public OperationResult<KmBoxNetDeviceConfig> Load()
    {
        try
        {
            if (!AtomicJsonFile.Exists(_path))
            {
                return OperationResult<KmBoxNetDeviceConfig>.Ok(new KmBoxNetDeviceConfig());
            }

            using var stream = AtomicJsonFile.OpenRead(_path);
            using var document = JsonDocument.Parse(stream,
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var config = Deserialize(document);
            return OperationResult<KmBoxNetDeviceConfig>.Ok(config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return OperationResult<KmBoxNetDeviceConfig>.Fail(ex.Message);
        }
    }

    public async Task<OperationResult<KmBoxNetDeviceConfig>> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!AtomicJsonFile.Exists(_path))
            {
                return OperationResult<KmBoxNetDeviceConfig>.Ok(new KmBoxNetDeviceConfig());
            }

            await using var stream = AtomicJsonFile.OpenRead(_path);
            using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }, cancellationToken)
                .ConfigureAwait(false);
            return OperationResult<KmBoxNetDeviceConfig>.Ok(Deserialize(document));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return OperationResult<KmBoxNetDeviceConfig>.Fail(ex.Message);
        }
    }

    private KmBoxNetDeviceConfig Deserialize(JsonDocument document)
    {
        var config = document.RootElement.Deserialize<KmBoxNetDeviceConfig>(_jsonOptions) ?? new();
        if (string.IsNullOrWhiteSpace(config.IpAddress) && document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("ip", out var legacyIp) && legacyIp.ValueKind == JsonValueKind.String)
            config.IpAddress = legacyIp.GetString()!;
        return config;
    }

    public async Task<OperationResult> SaveAsync(KmBoxNetDeviceConfig config, CancellationToken cancellationToken = default)
    {
        if (!config.Validate(out var error))
        {
            return OperationResult.Fail(error);
        }

        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var writeLock = await AtomicJsonFile.AcquireWriteLockAsync(_path, cancellationToken).ConfigureAwait(false);
            await AtomicJsonFile.WriteAsync(_path, config, _jsonOptions, cancellationToken).ConfigureAwait(false);
            return OperationResult.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return OperationResult.Fail(ex.Message);
        }
    }
}
