using Wow.Core.Accounts;

namespace Wow.Application.Accounts;

internal sealed record AccountWorkerView(string Status, int? ProcessId = null, DateTimeOffset? Started = null,
    bool Active = false, long? KillCount = null, CharacterIdentity? Character = null, long? DeathCount = null);

internal interface IAccountRuntime
{
    AccountWorkerView Get(Guid accountId);
    Task RefreshAsync(Guid accountId, CancellationToken token);
    Task StartAsync(Guid accountId, CancellationToken token, bool scheduled = false);
    Task StopAsync(Guid accountId, CancellationToken token);
    Task StopAllAsync(CancellationToken token);
}
