using System.Collections.Concurrent;
using Wow.Application.Licensing;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Application.Accounts;

internal sealed class AccountWorkerRuntime(WorkerProcessManager workers, LicenseCoordinator license,
    bool requireAuthorization, IAppLogger logger) : IAccountRuntime
{
    private readonly ConcurrentDictionary<Guid, AccountWorkerView> _statuses = new();

    public AccountWorkerView Get(Guid accountId) => _statuses.TryGetValue(accountId, out var view) ? view : new("未运行");

    public async Task RefreshAsync(Guid accountId, CancellationToken token)
    {
        if (await workers.StatusAsync(accountId, token).ConfigureAwait(false) is { } status)
        {
            var view = ToView(status);
            _statuses[accountId] = view;
            if (await TryReadCharacterAsync(accountId, token).ConfigureAwait(false) is { } character)
                _statuses.TryUpdate(accountId, view with { Character = character }, view);
        }
        else
            _statuses.TryRemove(accountId, out _);
    }

    private async Task<CharacterIdentity?> TryReadCharacterAsync(Guid accountId, CancellationToken token)
    {
        // Character display is optional for older workers and must not hold up status refresh.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            return (await workers.ReadSnapshotAsync<CharacterIdentity>(accountId, WorkerSnapshotAccess.Character, deadline.Token)
                .ConfigureAwait(false))?.Snapshot;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is OperationCanceledException or InvalidOperationException or IOException or TimeoutException)
        {
            return null;
        }
    }

    private static AccountWorkerView ToView(WorkerProcessStatus status) =>
        new("后台运行中", status.ProcessId, status.StartedAt, true, status.KillCount, DeathCount: status.DeathCount);

    public async Task StartAsync(Guid accountId, CancellationToken token)
    {
        if (requireAuthorization && !license.IsAuthorized &&
            !(await license.InitializeAsync(token).ConfigureAwait(false)).IsAuthorized)
            throw new InvalidOperationException("请在全局设置中激活许可证后启动后台任务。");
        var status = await workers.StartAsync(accountId, token).ConfigureAwait(false);
        if (requireAuthorization && !license.IsAuthorized)
        {
            await workers.StopAsync(accountId, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException("授权状态已变化，后台进程已退出。");
        }
        _statuses[accountId] = ToView(status);
        logger.Info("manager.worker_started", new Dictionary<string, object?> { ["workerId"] = accountId });
    }

    public async Task StopAsync(Guid accountId, CancellationToken token)
    {
        await workers.StopAsync(accountId, token).ConfigureAwait(false);
        _statuses.TryRemove(accountId, out _);
    }

    public async Task StopAllAsync(CancellationToken token)
    {
        await workers.StopAllAsync(token).ConfigureAwait(false);
        _statuses.Clear();
    }
}
