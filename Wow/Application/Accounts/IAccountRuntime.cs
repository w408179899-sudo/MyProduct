using Wow.Core.Accounts;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Application.Accounts;

internal sealed record AccountWorkerView(string Status, int? ProcessId = null, DateTimeOffset? Started = null,
    bool Active = false, long? KillCount = null, CharacterIdentity? Character = null, long? DeathCount = null,
    WorkerActivity? Activity = null)
{
    internal bool BagReturnStopped { get; init; }
    internal AccountRunStats? Stats => Active && Started is { } start ? new(start, KillCount, DeathCount) : null;
}

internal sealed record AccountRunStats(DateTimeOffset Started, long? KillCount, long? DeathCount);

internal interface IAccountRuntime
{
    AccountWorkerView Get(Guid accountId);
    Task RefreshAsync(Guid accountId, CancellationToken token);
    Task StartAsync(Guid accountId, CancellationToken token, AccountRunStats? resume = null, bool scheduled = false);
    Task StopAsync(Guid accountId, CancellationToken token);
    Task StopAllAsync(CancellationToken token);
}
