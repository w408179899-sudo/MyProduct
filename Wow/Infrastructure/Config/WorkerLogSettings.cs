using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Config;

internal sealed class WorkerLogSettings(WowDataPaths paths, bool? globalOverride = null)
{
    private readonly JsonManagerSettingsStore _settings = new(paths.Settings);
    private FileLogSettings _lastGood = new();

    public FileLogSettings Read()
    {
        try
        {
            var settings = _settings.ReadPublished();
            var enabled = globalOverride ?? settings.EnableFileLogging;
            _lastGood = settings with { EnableFileLogging = enabled };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // External edits can briefly be unreadable. Keep the last validated logging policy.
        }
        return _lastGood;
    }
}
