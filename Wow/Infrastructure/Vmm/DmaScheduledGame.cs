using Hardware.Dma;
using Wow.Application.Accounts;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hardware;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaScheduledGame(IAccountProfileStore accounts, IHardwareProfileStore hardware,
    Func<DeviceProbeGuard> createGuard, string installRoot, IAppLogger logger,
    Func<CancellationToken, Task<bool>> ensureAuthorized, Func<bool> authorized) : IScheduledGame
{
    public Task LoginAsync(Guid id, CancellationToken token) => RunAsync(id, login: true, token);
    public Task ExitAsync(Guid id, CancellationToken token) => RunAsync(id, login: false, token);

    private async Task RunAsync(Guid id, bool login, CancellationToken token)
    {
        if (!await ensureAuthorized(token).ConfigureAwait(false))
            throw new InvalidOperationException("请先激活许可证，再执行定时计划。");
        var account = accounts.Load().SingleOrDefault(profile => profile.Id == id)
            ?? throw new InvalidOperationException("账号已不存在，请重新载入列表。");
        var character = account.CharacterName.Trim();
        if (character.Length == 0) throw new InvalidOperationException("启用定时计划前，请先填写游戏角色名。");
        var binding = hardware.Load().SingleOrDefault(item => item.Id == account.HardwareProfileId)
            ?? throw new InvalidOperationException("请先为这个账号绑定 DMA 和 KMBox。");

        var guard = createGuard();
        await guard.UseDmaLeaseAsync(binding, installRoot, leased => guard.UseKmBoxExclusiveAsync(binding.KmBox,
            async exclusive =>
            {
                using var vmm = new WowReadOnlyVmm(DmaReadEndpoint.Parse(binding.DmaReadEndpoint).ToString(), logger);
                var address = binding.KmBox;
                using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
                    { IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac }) { Motion = account.Automation.MouseMotion };
                if (!(await input.ConnectAsync(exclusive).ConfigureAwait(false)).Success)
                    throw new InvalidOperationException("定时计划无法连接账号绑定的 KMBox。");
                var reader = new WowSkillReader(vmm) { PanelLogger = logger };
                using var snapshots = new WowSkillSnapshotProvider(reader, logger);
                using var automationScope = snapshots.BeginAutomation();
                try
                {
                    if (login)
                    {
                        using var loginSnapshots = new WowLoginSnapshotProvider(vmm, reader, snapshots, character, logger);
                        await new GameAutoLogin(new WowGameLoginSession(loginSnapshots, input, authorized, account.PointMouseMovement,
                            logger, offlineRest: account.Schedule is { OnlineRest: true, OfflineRest: true }), logger)
                            .RunAsync(character, exclusive).ConfigureAwait(false);
                    }
                    else
                    {
                        using var exitSnapshots = new WowExitSnapshotProvider(vmm, reader, snapshots, character, logger);
                        await new GameAutoExit(new WowGameExitSession(exitSnapshots, input, authorized, account.PointMouseMovement, logger), logger)
                            .RunAsync(exclusive).ConfigureAwait(false);
                    }
                    return true;
                }
                finally
                {
                    using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        if (!(await input.ReleaseAllAsync(release.Token).ConfigureAwait(false)).Success)
                            logger.Warn("schedule.input_release_failed", new Dictionary<string, object?> { ["workerId"] = id });
                    }
                    catch (OperationCanceledException) when (release.IsCancellationRequested)
                    {
                        logger.Warn("schedule.input_release_timeout", new Dictionary<string, object?> { ["workerId"] = id });
                    }
                }
            }, leased), token).ConfigureAwait(false);
    }
}
