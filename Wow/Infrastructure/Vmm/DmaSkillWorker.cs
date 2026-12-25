using Hardware.Dma;
using Wow.Application.Accounts;
using Wow.Application.Hunting;
using Wow.Application.Scheduling;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hardware;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Radar;
using Wow.Core.Skills;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;
using Wow.Infrastructure.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaSkillWorker(DeviceProbeGuard guard, string installRoot, IAppLogger logger, INavigationRadarStore? radarMaps = null,
    Func<DmaHuntNavigation>? createHuntNavigation = null, Func<long, int>? readCachePeriod = null, string? npcFile = null,
    IWorkflowStore? workflows = null, int worldRestarts = 0, Action<int>? requestWorldRestart = null,
    Func<IHuntActionPolicy>? createActionPolicy = null, Func<HuntRhythm>? readRhythm = null, Func<DailyScheduleAction>? scheduledAction = null,
    Action<string>? reportActivity = null, WorkerLiveSettings? live = null,
    Func<AccountRunConfiguration, INavigationRadarStore>? updateNavigation = null, HuntBehavior? behavior = null,
    Action<WorkerBehavior?>? reportBehavior = null, Func<DateTimeOffset?>? restUntil = null,
    Guid learningAccount = default)
{
    internal Task RunAsync(AccountAutomationSettings automation, HardwareProfile hardware, Func<bool> authorized,
        IReadOnlyList<string> excludedNames, IReadOnlyList<string> priorities, CancellationToken token,
        WorkerSnapshotAccess snapshotAccess, Action onKillConfirmed, HuntDeathCounter deaths, string loginCharacter,
        PointMouseMovementMode pointMouseMovement, Action requestWorkerRestart) =>
        guard.UseDmaLeaseAsync(hardware, installRoot, cancellation => guard.UseKmBoxExclusiveAsync(hardware.KmBox,
            async lease =>
            {
                deaths.Rule = automation.DeathStop;
                var recoveryCharacter = loginCharacter.Trim();
                var currentRadar = radarMaps;
                using var model = behavior is null ? new HuntModelRuntime(logger, report: reportBehavior) : null;
                var engine = new Lazy<HuntActionEngine>(() =>
                {
                    var selected = new HuntActionEngine(createActionPolicy?.Invoke() ?? new RandomHuntPolicy(Random.Shared),
                        readRhythm: readRhythm, behavior: behavior, model: model);
                    selected.UpdateModel();
                    logger.Info("hunt.actions.selected", new Dictionary<string, object?>
                    {
                        ["randomJumps"] = selected.JumpsEnabled,
                        ["first"] = selected.Panels.First.ToString(),
                        ["second"] = selected.Panels.Second?.ToString() ?? "Bags"
                    });
                    return selected;
                });
                var actions = automation.AutoHuntEnabled ? engine.Value : null;
                return await new DmaReadRecovery(logger).RunAsync(RunConnectionAsync, lease).ConfigureAwait(false);

                async Task<bool> RunConnectionAsync(Action reconnect, CancellationToken exclusive)
                {
                    reportActivity?.Invoke("连接设备");
                    using var vmm = new WowReadOnlyVmm(DmaReadEndpoint.Parse(hardware.DmaReadEndpoint).ToString(), logger, readCachePeriod);
                    var address = hardware.KmBox;
                    using var keyboard = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
                    {
                        IpAddress = address.IpAddress,
                        Port = address.Port,
                        Mac = address.Mac
                    });
                    keyboard.Motion = automation.MouseMotion;
                    var reader = new WowSkillReader(vmm,
                        contest: !automation.AutoHuntEnabled || automation.ContestMonster,
                        freeHunt: automation.AutoHuntEnabled,
                        checkPetSummon: false,
                        limitHuntSkillReach: automation.AutoHuntEnabled, attackLimit: automation.AttackLimit, care: automation.Care,
                        observeCombatLife: !automation.AutoHuntEnabled,
                        statusSkills: automation.Skills.Enabled ? automation.Skills.Status : [], requestReconnect: reconnect)
                        {
                            PanelLogger = logger,
                            ReadPlayerCombat = automation.AutoHuntEnabled && automation.KeepRightMouseDown && automation.ReleaseRightInCombat
                        };
                    await using var collector = npcFile is null ? null : new RadarNpcCollector(npcFile, logger);
                    var learningMode = Environment.GetEnvironmentVariable("WOWWOW_COMBAT_LEARNING")?.Trim().ToLowerInvariant() switch
                    {
                        null or "" or "adaptive" => CombatLearningMode.Adaptive,
                        "shadow" => CombatLearningMode.Shadow,
                        "collect" => CombatLearningMode.Collect,
                        _ => CombatLearningMode.Off
                    };
                    await using var combatStore = learningMode != CombatLearningMode.Off &&
                        npcFile is not null && Path.GetDirectoryName(npcFile) is { Length: > 0 } sharedDirectory
                        ? new CombatLearningStore(sharedDirectory, logger) : null;
                    reader.RecordCombatDetails = combatStore is not null;
                    CombatLearningSession? learning = null;
                    (SkillGameSession, byte)? learningOwner = null;
                    using var session = new WowSkillSnapshotProvider(reader, logger, keyboard, observePlayerLife: deaths.Observe,
                        petLevelLimit: automation.EffectivePetLevelLimit,
                        observeMerchant: collector is null ? null : collector.Offer) { TradeStore = workflows, ReadBagRules = live is null ? null : live.Filter };
                    return await snapshotAccess.WhileActiveAsync(session, RunAutomationAsync, exclusive).ConfigureAwait(false);

                    async Task<bool> RunAutomationAsync()
                    {
                        using var automationScope = session.BeginAutomation();
                        try
                        {
                            var connected = await keyboard.ConnectAsync(exclusive).ConfigureAwait(false);
                            if (!connected.Success) throw new InvalidOperationException("游戏后台无法连接账号绑定的 KMBox。");
                            // A replaced worker may have left keys held on the device.
                            await ReleaseForTransitionAsync(exclusive).ConfigureAwait(false);
                            // Desktop capture has its own reader state while the active automation publishes game data.
                            var desktopReader = new WowSkillReader(vmm, requestReconnect: reconnect) { PanelLogger = logger };
                            using var login = new WowLoginSnapshotProvider(vmm, desktopReader, session, recoveryCharacter, logger);
                            var playerLogout = new PlayerLogout(session, login, () => automation, authorized, ReleaseForTransitionAsync, logger, reportActivity);
                            var hasEntered = false;
                            var originalCharacter = loginCharacter.Trim();
                            if (automation.CanResolveSkills || automation.LogoutNearPlayers || live is not null)
                                await new GameRecovery(logger, requestWorkerRestart: requestWorkerRestart,
                                    worldRestarts: worldRestarts, requestWorldRestart: automation.AutoHuntEnabled ? requestWorldRestart : null,
                                    watchPlayers: playerLogout.WatchPlayersAsync, logout: playerLogout.LogoutAsync)
                                    .RunAsync(LoginAsync, login.ReadRecoveryAsync, RunScheduledAsync, ExitAsync, exclusive)
                                    .ConfigureAwait(false);
                            else
                                await LoginAsync(exclusive).ConfigureAwait(false);
                            return true;

                            async Task<GameLoginSnapshot> LoginAsync(CancellationToken cancellationToken)
                            {
                                reportActivity?.Invoke("登录中");
                                if (hasEntered)
                                {
                                    await ReleaseForTransitionAsync(cancellationToken).ConfigureAwait(false);
                                    await session.ResetGameSessionAsync(cancellationToken).ConfigureAwait(false);
                                }
                                live?.Poll();
                                if (live is not null && live.Character != loginCharacter)
                                {
                                    loginCharacter = live.Character;
                                    recoveryCharacter = loginCharacter.Trim();
                                }
                                using var pinnedLogin = recoveryCharacter == originalCharacter ? null :
                                    new WowLoginSnapshotProvider(vmm, desktopReader, session, recoveryCharacter, logger);
                                var loginSession = new WowGameLoginSession(pinnedLogin ?? login, keyboard, authorized, pointMouseMovement, logger);
                                var current = await new GameAutoLogin(loginSession, logger).RunAsync(recoveryCharacter, cancellationToken)
                                    .ConfigureAwait(false);
                                hasEntered = true;
                                recoveryCharacter = current.CharacterName!;
                                if (automation is { AutoHuntEnabled: true, CanResolveSkills: false })
                                    throw new InvalidOperationException("自动挂机需要启用技能释放并配置至少一个技能。");
                                return current;
                            }

                            async Task ExitAsync(GameLoginSnapshot target, Action onExitDispatched, CancellationToken cancellationToken)
                            {
                                reportActivity?.Invoke("退出游戏");
                                await ReleaseForTransitionAsync(cancellationToken).ConfigureAwait(false);
                                using var exit = new WowExitSnapshotProvider(vmm, desktopReader, session, recoveryCharacter, logger,
                                    target, login.ReadRecoveryAsync);
                                await new GameAutoExit(new WowGameExitSession(exit, keyboard, authorized, pointMouseMovement, logger), logger)
                                    .RunRecoveryAsync(cancellationToken, onExitDispatched: onExitDispatched).ConfigureAwait(false);
                            }

                            async Task ReleaseForTransitionAsync(CancellationToken cancellationToken)
                            {
                                using var release = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                                release.CancelAfter(TimeSpan.FromSeconds(2));
                                try
                                {
                                    if (!(await keyboard.ReleaseAllAsync(release.Token).ConfigureAwait(false)).Success)
                                        throw new InvalidOperationException("切换游戏状态前无法确认键鼠已释放。");
                                }
                                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && release.IsCancellationRequested)
                                {
                                    throw new TimeoutException("切换游戏状态前等待键鼠释放超时。");
                                }
                            }

                            async Task RunScheduledAsync(Action requestRecovery, CancellationToken cancellationToken)
                            {
                                await OnlineRest.RunAsync(scheduledAction ?? (() => DailyScheduleAction.Start), authorized,
                                    ct => RunWorkAsync(requestRecovery, ct), RestAsync, ReleaseForTransitionAsync,
                                    cancellationToken).ConfigureAwait(false);
                            }

                            async Task RestAsync(CancellationToken ct)
                            {
                                reportActivity?.Invoke("在线休息");
                                var game = new DmaHuntSession(session, keyboard, keyboard, logger: logger,
                                    cameraCalibration: automation.CameraCalibration, pointMouseMovement: pointMouseMovement);
                                using var restNavigation = automation.AutoHuntEnabled ? createHuntNavigation?.Invoke() : null;
                                var restSettings = await ResolveCharacterSkillsAsync(ct).ConfigureAwait(false);
                                await session.ConfigureAutomationAsync(restSettings, ct).ConfigureAwait(false);
                                var defense = new HuntController(restSettings, game, logger, excludedNames, priorities,
                                    navigation: restNavigation, reportActivity: reportActivity);
                                var rest = new OnlineRest(restUntil: restUntil);
                                SkillGameSession? arrival = null;
                                Task RestKeysAsync(SkillGameSession current) =>
                                    rest.ActIfDueAsync(key => game.RestKeyAsync(current, key, ct,
                                        () => authorized() && (scheduledAction == null || scheduledAction() == DailyScheduleAction.Rest)), logger);
                                logger.Info("schedule.rest.started");
                                while (authorized())
                                {
                                    ct.ThrowIfCancellationRequested();
                                    live?.Poll();
                                    if (arrival is { } arrivedSession)
                                    {
                                        await RestKeysAsync(arrivedSession).ConfigureAwait(false);
                                        await Task.Delay(500, ct).ConfigureAwait(false);
                                        continue;
                                    }
                                    var frame = await game.ReadWorldAsync(ct).ConfigureAwait(false);
                                    if (frame.Life == HuntLife.Alive && frame.OnTaxi != true && !frame.PlayerCastingOrChanneling &&
                                        (!automation.AutoHuntEnabled ||
                                         !await defense.DefendDuringRestAsync(frame, ct).ConfigureAwait(false)))
                                    {
                                        reportActivity?.Invoke("在线休息");
                                        await RestKeysAsync(frame.Session).ConfigureAwait(false);
                                        await rest.TryHearthstoneAsync(() => game.RestHearthstoneAsync(frame, ct), logger,
                                            () => HuntController.ResumeAfterOnlineRest(workflows, frame.Session, logger)).ConfigureAwait(false);
                                        if (rest.Arrived) arrival = frame.Session;
                                    }
                                    await Task.Delay(300, ct).ConfigureAwait(false);
                                }
                            }

                            bool SettingsPending()
                            {
                                live?.Poll();
                                return live?.Pending is not null && !session.HasPendingTrade();
                            }

                            async Task<AccountAutomationSettings> ResolveCharacterSkillsAsync(CancellationToken ct)
                            {
                                if (!automation.CanResolveSkills) return automation;
                                while (true)
                                {
                                    var character = await session.ReadCharacterAsync(ct).ConfigureAwait(false);
                                    if (character.ClassId is not { } classId)
                                    {
                                        await Task.Delay(100, ct).ConfigureAwait(false);
                                        continue;
                                    }
                                    var setup = automation with { HunterEnabled = classId == 3 };
                                    await session.ConfigureAutomationAsync(setup, ct).ConfigureAwait(false);
                                    var catalog = classId == 4 ? await session.ReadStartupCatalogAsync(ct).ConfigureAwait(false) : null;
                                    if (catalog is not null && catalog.Session != character.Session) continue;
                                    var selected = StartupSkillConfiguration.ForClass(automation, classId, catalog);
                                    logger.Info("skill.startup.class", new Dictionary<string, object?>
                                    {
                                        ["hunter"] = selected.HunterEnabled, ["classId"] = classId, ["rogue"] = selected.Skills.Rogue.Enabled,
                                        ["priority"] = selected.Skills.Priority.Select(s => s.SpellId).ToArray()
                                    });
                                    if (selected.AutoHuntEnabled && !selected.HasSkillWork)
                                        throw new InvalidOperationException("自动挂机需要启用技能释放并配置至少一个技能。");
                                    // Reuse the published catalog that resolved the configured spell ranks for every class.
                                    var resolved = await StartupSkillConfiguration.ResolveAsync(selected, session.ReadStartupCatalogAsync,
                                            logger, ct, published => catalog = published).ConfigureAwait(false);
                                    if (catalog is not null && catalog.Session != character.Session) continue;
                                    if (combatStore is not null && resolved.AutoHuntEnabled)
                                    {
                                        if (learningOwner != (character.Session, classId))
                                        {
                                            learningOwner = (character.Session, classId);
                                            learning = StartLearning(combatStore, logger, learningMode, learningAccount,
                                                character.Session, classId);
                                        }
                                        learning?.Configure(resolved.Skills, catalog, character.Level);
                                    }
                                    return resolved;
                                }
                            }

                            async Task RunWorkAsync(Action requestRecovery, CancellationToken cancellationToken)
                            {
                                var reconcile = true;
                                while (authorized())
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    if (automation.CanResolveSkills) reportActivity?.Invoke("准备挂机");
                                    var resolved = await ResolveCharacterSkillsAsync(cancellationToken).ConfigureAwait(false);
                                    if (!resolved.HasSkillWork)
                                    {
                                        reportActivity?.Invoke("待命中");
                                        while (authorized() && !SettingsPending())
                                            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        await session.ConfigureAutomationAsync(resolved, cancellationToken).ConfigureAwait(false);
                                        await RunPhaseAsync(requestRecovery, resolved, reconcile, cancellationToken).ConfigureAwait(false);
                                        if (resolved.AutoHuntEnabled) reconcile = false;
                                    }
                                    cancellationToken.ThrowIfCancellationRequested();
                                    if (live?.Pending is not { } change || !authorized()) return;
                                    await ReleaseForTransitionAsync(cancellationToken).ConfigureAwait(false);
                                    var run = change.Configuration;
                                    var next = run.Automation;
                                    if (WorkerLiveSettings.RouteChanged(automation, next))
                                        workflows?.Clear("hunt");
                                    actions = next.AutoHuntEnabled ? engine.Value : null;
                                    model?.SetAttached(actions is not null);
                                    automation = next;
                                    deaths.Rule = next.DeathStop;
                                    keyboard.Motion = next.MouseMotion;
                                    excludedNames = run.ExcludedMonsters;
                                    priorities = run.RevivePriorities;
                                    pointMouseMovement = change.Movement;
                                    currentRadar = updateNavigation?.Invoke(run) ?? radarMaps;
                                    if (!next.CanResolveSkills)
                                        await session.ConfigureAutomationAsync(next, cancellationToken).ConfigureAwait(false);
                                    live.Apply(change);
                                }
                            }

                            async Task RunPhaseAsync(Action requestRecovery, AccountAutomationSettings runAutomation, bool reconcile,
                                CancellationToken cancellationToken)
                            {
                                var stall = new HuntStallTracker(requestRecovery, pendingTrade: session.HasActiveTrade, logger: logger);
                                using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                                session.TradeConfirmed += stall.Progress.Confirmed;
                                var monitor = automation.AutoHuntEnabled
                                    ? stall.Progress.WatchAsync(session.HasActiveTrade, stall.RequestProgressRecovery, logger, watch.Token)
                                    : Task.CompletedTask;
                                try { await RunSkillsAsync(stall, runAutomation, reconcile, cancellationToken).ConfigureAwait(false); }
                                finally
                                {
                                    watch.Cancel();
                                    session.TradeConfirmed -= stall.Progress.Confirmed;
                                    await monitor.ConfigureAwait(false);
                                }
                            }

                            async Task RunSkillsAsync(HuntStallTracker stall, AccountAutomationSettings runAutomation, bool reconcile,
                                CancellationToken cancellationToken)
                            {
                                var game = new DmaHuntSession(session, keyboard, keyboard,
                                    currentRadar, runAutomation.Obstacle, logger, runAutomation.CameraCalibration,
                                    pointMouseMovement: pointMouseMovement, stall: stall,
                                    monsterAvoidance: runAutomation.EffectiveMonsterAvoidance,
                                    keepRightMouseDown: runAutomation.AutoHuntEnabled && runAutomation.KeepRightMouseDown,
                                    actions: actions, reportActivity: reportActivity,
                                    monsterSnap: runAutomation.MonsterSnap, releaseRightInCombat: runAutomation.ReleaseRightInCombat)
                                {
                                    CampDirectoryFile = npcFile,
                                    DiscardRules = runAutomation.Maintenance.BagFilter.Normalize()
                                };
                                if (!runAutomation.AutoHuntEnabled)
                                {
                                    reportActivity?.Invoke("技能循环");
                                    await new SkillRotation(runAutomation.Skills, game, logger).RunAsync(authorized, cancellationToken, SettingsPending)
                                        .ConfigureAwait(false);
                                    return;
                                }
                                if (workflows is not null && (reconcile || session.HasPendingTrade()))
                                {
                                    reportActivity?.Invoke("核对交易");
                                    await game.ReconcileTradeOnStartAsync(ReleaseForTransitionAsync, cancellationToken).ConfigureAwait(false);
                                }
                                reportActivity?.Invoke("等待数据");
                                using var huntNavigation = createHuntNavigation?.Invoke();
                                await new HuntController(runAutomation, game, logger, excludedNames, priorities,
                                        navigation: huntNavigation, actions: actions, maintenance: game, bagExpansion: game,
                                        reportActivity: reportActivity, learning: learning,
                                        onKillConfirmed: () =>
                                        {
                                            stall.Observe(TimeSpan.Zero, progressed: true);
                                            stall.Progress.Confirmed();
                                            onKillConfirmed();
                                        }, taxi: game, progressMonitor: stall.Progress,
                                        observeIdle: collector is null ? null :
                                            (frame, ct) => collector.IdleAsync(frame, session.ReadCampNpcsAsync, ct), workflows: workflows, settingsPending: SettingsPending)
                                    .RunAsync(authorized, cancellationToken).ConfigureAwait(false);
                            }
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
                }
            }, cancellation), token);
    internal static CombatLearningSession StartLearning(CombatLearningStore store, IAppLogger log,
        CombatLearningMode mode, Guid accountId, SkillGameSession owner, byte classId)
    {
        var version = CombatProgress.BaselineVersion;
        var key = CombatLearningStore.Profile(accountId, owner.Player, classId, version);
        var state = key is null || mode is CombatLearningMode.Off or CombatLearningMode.Collect
            ? default : store.Restore(key);
        var control = key is null ? (Revision:0L,Frozen:true) : store.Control(key);
        var frozen = control.Frozen;
        var history = classId == 4 && mode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
            ? store.Resume(accountId, owner.Player) : default;
        var session = new CombatLearningSession(classId, store, log, mode, model: history.Model,
            owner: owner, historyKey: history.Key);
        session.Attach(key, mode==CombatLearningMode.Collect ? control.Revision : state.Revision, state.State, frozen || classId == 4 && history.Key is null);
        return session;
    }
}
