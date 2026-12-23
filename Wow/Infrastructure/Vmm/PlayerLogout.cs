using Wow.Application.Accounts;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Vmm;

internal sealed class PlayerLogout(WowSkillSnapshotProvider session, WowLoginSnapshotProvider login,
    Func<AccountAutomationSettings> readSettings, Func<bool> authorized, Func<CancellationToken, Task> release,
    IAppLogger logger, Action<string>? reportActivity = null)
{
    internal async Task WatchPlayersAsync(GameLoginSnapshot online, CancellationToken ct)
    {
        while (true)
        {
            var settings = readSettings();
            if (settings.LogoutNearPlayers && authorized() && !session.HasPendingTrade())
            {
                var players = await session.ReadPlayersAsync(ct).ConfigureAwait(false);
                if (players.Session.Player == online.Actor?.Player && players.Session.ProcessId == online.ProcessId &&
                    players.Within(settings.PlayerRadius) && await session.CanLogoutAsync(players.Session, ct).ConfigureAwait(false))
                {
                    logger.Info("players.nearby", new Dictionary<string, object?>
                        { ["distance"] = players.Distances.Values.Min(), ["radius"] = settings.PlayerRadius });
                    return;
                }
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    internal async Task<TimeSpan?> LogoutAsync(GameLoginSnapshot online, CancellationToken ct)
    {
        var settings = readSettings();
        if (!settings.LogoutNearPlayers || !authorized()) return null;
        await release(ct).ConfigureAwait(false);
        var current = await login.ReadRecoveryAsync(ct).ConfigureAwait(false);
        if (current.Stage != LoginStage.InWorld || current.ProcessIdentity != online.ProcessIdentity ||
            current.Actor is not { } actor || actor.Player != online.Actor?.Player ||
            !await session.TryLogoutAsync(actor, settings.PlayerRadius, authorized, ct).ConfigureAwait(false))
            return null;
        reportActivity?.Invoke("小退中");
        return TimeSpan.FromSeconds(settings.ReentrySeconds);
    }
}
