using Wow.Core.Diagnostics;
using Wow.Infrastructure.Accounts;

namespace Wow.Infrastructure.Config;

internal sealed class WorkerLogSettings(WowDataPaths paths, Guid workerId, bool? globalOverride = null)
{
    private readonly JsonManagerSettingsStore _settings = new(paths.Settings);
    private readonly JsonAccountProfileStore _accounts = new(paths.Accounts);
    private FileLogSettings _lastGood = new() { EnableFileLogging = false };

    public FileLogSettings Read()
    {
        try
        {
            var settings = _settings.ReadPublished();
            var enabled = (globalOverride ?? settings.EnableFileLogging) && _accounts.FileLoggingEnabledFor(workerId);
            _lastGood = settings with { EnableFileLogging = enabled };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // External edits can briefly be unreadable. Keep the last validated logging policy.
        }
        return _lastGood;
    }
}
