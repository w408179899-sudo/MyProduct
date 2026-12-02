using Wow.Core.Configuration;
using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Config;

internal sealed class WorkerReadCacheSettings(JsonManagerSettingsStore settings, IAppLogger logger)
{
    private const int ReloadIntervalMs = 1000;
    private long _nextReloadAt = long.MinValue;
    private int _periodMs = ManagerSettings.DefaultReadCacheMs;
    private string? _lastError;

    internal int Read(long now)
    {
        if (now < _nextReloadAt) return _periodMs;
        _nextReloadAt = now + ReloadIntervalMs;
        try
        {
            _periodMs = settings.ReadPublished().ReadCacheMs;
            _lastError = null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (_lastError != error.Message)
                logger.Warn("global_settings.load_failed", new Dictionary<string, object?>
                {
                    ["error"] = error.Message,
                    ["heldReadCacheMs"] = _periodMs
                });
            _lastError = error.Message;
        }
        return _periodMs;
    }
}
