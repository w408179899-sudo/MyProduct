using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Accounts;

namespace Wow.Infrastructure.Config;

internal sealed class WorkerRhythmSettings(string path, JsonAccountProfileStore accounts, AccountProfile initial, IAppLogger logger)
{
    private HuntRhythm _current = (initial.Rhythm ?? new()).Normalize();
    private DateTime _stamp;
    private bool _logged;

    internal HuntRhythm Read()
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            if (stamp != _stamp)
            {
                var account = accounts.ReadPublished().SingleOrDefault(item => item.Id == initial.Id);
                if (account is not null) _current = (account.Rhythm ?? new()).Normalize();
                _stamp = stamp;
                _logged = false;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Text.Json.JsonException or InvalidOperationException)
        {
            if (!_logged) logger.Warn("hunt.rhythm.reload_failed", new Dictionary<string, object?> { ["error"] = error.Message });
            _logged = true;
        }
        return _current;
    }
}
