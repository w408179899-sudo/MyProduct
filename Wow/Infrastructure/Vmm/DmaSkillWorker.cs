using Hardware.Dma;
using Wow.Application.Accounts;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hardware;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Radar;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaSkillWorker(DeviceProbeGuard guard, string installRoot, IAppLogger logger, INavigationRadarStore? radarMaps = null,
    Func<DmaHuntNavigation>? createHuntNavigation = null, Func<long, int>? readCachePeriod = null)
{
    internal Task RunAsync(AccountAutomationSettings automation, HardwareProfile hardware, Func<bool> authorized,
        IReadOnlyList<string> excludedNames, IReadOnlyList<string> priorities, CancellationToken token,
        WorkerSnapshotAccess snapshotAccess, Action onKillConfirmed, HuntDeathCounter deaths, string loginCharacter,
        PointMouseMovementMode pointMouseMovement) =>
        guard.UseDmaLeaseAsync(hardware, installRoot, cancellation => guard.UseKmBoxExclusiveAsync(hardware.KmBox,
            async exclusive =>
            {
                using var vmm = new WowReadOnlyVmm(DmaReadEndpoint.Parse(hardware.DmaReadEndpoint).ToString(), logger, readCachePeriod);
                var address = hardware.KmBox;
                using var keyboard = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
                {
                    IpAddress = address.IpAddress,
                    Port = address.Port,
                    Mac = address.Mac
                });
                var reader = new WowSkillReader(vmm,
                    contest: !automation.AutoHuntEnabled || automation.ContestMonster,
                    freeHunt: automation.AutoHuntEnabled && automation.Mode == HuntMode.Free,
                    checkPetSummon: automation.AutoHuntEnabled && automation.HunterEnabled,
                    limitHuntSkillReach: automation.AutoHuntEnabled, care: automation.Care,
                    observeCombatLife: !automation.AutoHuntEnabled,
                    statusSkills: automation.Skills.Enabled ? automation.Skills.Status : []);
                using var session = new WowSkillSnapshotProvider(reader, logger, keyboard, observePlayerLife: deaths.Observe);
                return await snapshotAccess.WhileActiveAsync(session, RunAutomationAsync, exclusive).ConfigureAwait(false);

                async Task<bool> RunAutomationAsync()
                {
                    try
                    {
                        var connected = await keyboard.ConnectAsync(exclusive).ConfigureAwait(false);
                        if (!connected.Success) throw new InvalidOperationException("游戏后台无法连接账号绑定的 KMBox。");
                        using (var login = new WowLoginSnapshotProvider(vmm, reader, session, loginCharacter, logger))
                            await new GameAutoLogin(new WowGameLoginSession(login, keyboard, authorized, pointMouseMovement), logger)
                                .RunAsync(loginCharacter, exclusive).ConfigureAwait(false);
                        if (automation is { AutoHuntEnabled: true, HasSkillWork: false })
                            throw new InvalidOperationException("自动挂机需要启用技能释放并配置至少一个技能。");
                        if (!automation.HasSkillWork) return true;
                        reader.ConfigureCombatSkills(automation);
                        var runAutomation = await StartupSkillConfiguration.ResolveAsync(automation, session.ReadStartupCatalogAsync,
                            logger, exclusive).ConfigureAwait(false);
                        reader.ConfigureCombatSkills(runAutomation);
                        if (runAutomation.AutoHuntEnabled)
                        {
                            using var huntNavigation = createHuntNavigation?.Invoke();
                            var game = new DmaHuntSession(session, keyboard, keyboard,
                                radarMaps, runAutomation.Obstacle, logger, runAutomation.CameraCalibration, pointMouseMovement: pointMouseMovement);
                            await new HuntController(runAutomation, game, logger, excludedNames, priorities,
                                    navigation: huntNavigation, maintenance: game, bagExpansion: game,
                                    onKillConfirmed: onKillConfirmed, taxi: game)
                                .RunAsync(authorized, exclusive).ConfigureAwait(false);
                        }
                        else
                            await new SkillRotation(runAutomation.Skills, session, logger).RunAsync(authorized, exclusive).ConfigureAwait(false);
                        return true;
                    }
                    finally
                    {
                        using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try
                        {
                            var result = await keyboard.ReleaseAllAsync(release.Token).ConfigureAwait(false);
                            if (!result.Success) logger.Warn("skill.input.release_failed",
                                new Dictionary<string, object?> { ["reason"] = result.Error });
                        }
                        catch (OperationCanceledException) when (release.IsCancellationRequested)
                        {
                            logger.Warn("skill.input.release_timeout");
                        }
                    }
                }
            }, cancellation), token);
}
