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

// Permissions are resolved once per worker. Each rebuilt controller binds the current
// models, including models that become available after a bundle switch.
internal readonly record struct HuntAutomationPolicy(bool Escape, bool Reposition, bool Exit,
    bool Target, bool Adds, bool Pressure)
{
    internal HuntAutomationPolicy ForAccount(MonsterAvoidanceSettings settings) =>
        settings.AutoRetreat ? this : this with { Escape = false, Pressure = false };

    internal static HuntAutomationPolicy Resolve(CombatLearningMode mode, Func<string,string?> read)
    {
        bool adaptive = mode == CombatLearningMode.Adaptive;
        bool Enabled(string key) => read(key)?.Trim() switch
        {
            null or "" => adaptive,
            "1" => true,
            _ => false
        };
        bool escape = Enabled("WOWWOW_HUNT_ESCAPE");
        return new(escape, Enabled("WOWWOW_COMBAT_REPOSITION"),
            adaptive && Enabled("WOWWOW_APPLY_EXIT_MODEL"),
            adaptive && Enabled("WOWWOW_APPLY_TARGET_MODEL"),
            adaptive && Enabled("WOWWOW_APPLY_ADDS_MODEL"),
            adaptive && escape && Enabled("WOWWOW_APPLY_PRESSURE_MODEL"));
    }
}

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
                    var learningMode = Environment.GetEnvironmentVariable("WOWWOW_COMBAT_LEARNING")?.Trim().ToLowerInvariant() switch
                    {
                        null or "" or "adaptive" => CombatLearningMode.Adaptive,
                        "shadow" => CombatLearningMode.Shadow,
                        "collect" => CombatLearningMode.Collect,
                        _ => CombatLearningMode.Off
                    };
                    var runtimePolicy = HuntAutomationPolicy.Resolve(learningMode, Environment.GetEnvironmentVariable);
                    var policy = runtimePolicy.ForAccount(automation.EffectiveMonsterAvoidance);
                    var reader = new WowSkillReader(vmm,
                        contest: !automation.AutoHuntEnabled || automation.ContestMonster,
                        freeHunt: automation.AutoHuntEnabled,
                        checkPetSummon: false,
                        limitHuntSkillReach: automation.AutoHuntEnabled, attackLimit: automation.AttackLimit, care: automation.Care,
                        observeCombatLife: !automation.AutoHuntEnabled,
                        statusSkills: automation.ObservedStatusSkills(), requestReconnect: reconnect)
                        {
                            PanelLogger = logger,
                            EnableRetreat = policy.Escape,
                            ReadPlayerCombat = automation.AutoHuntEnabled && (automation.KeepRightMouseDown && automation.ReleaseRightInCombat ||
                                policy.Escape && automation.Mode == HuntMode.Free)
                        };
                    await using var collector = npcFile is null ? null : new RadarNpcCollector(npcFile, logger);
                    await using var models = learningMode != CombatLearningMode.Off &&
                        npcFile is not null && Path.GetDirectoryName(npcFile) is { Length: > 0 } sharedDirectory
                        ? new WorkerModels(sharedDirectory,logger,ModelLibrary.Default) : null;
                    models?.Start();
                    var combatStore=models?.Store;
                    reader.RecordCombatDetails = combatStore is not null;
                    CombatLearningSession? learning = null;
                    (SkillGameSession, byte)? learningOwner = null;
                    using var session = new WowSkillSnapshotProvider(reader, logger, keyboard, observePlayerLife: deaths.Observe,
                        petLevelLimit: automation.EffectivePetLevelLimit,
                        useStartupStealth: automation.PlayerStrategy == NearbyPlayerStrategy.RogueStealth,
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
                                    throw new InvalidOperationException("请启用技能释放，并配置技能或绑定当前模式支持的快捷栏技能。");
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
                                    useMiddleMouse: automation.UseMiddleMouse,
                                    cameraCalibration: automation.CameraCalibration, pointMouseMovement: pointMouseMovement);
                                using var restNavigation = automation.AutoHuntEnabled ? createHuntNavigation?.Invoke() : null;
                                HuntController? defense = null;
                                if (automation.AutoHuntEnabled)
                                {
                                    var restSettings = await ResolveCharacterSkillsAsync(ct).ConfigureAwait(false);
                                    await session.ConfigureAutomationAsync(restSettings, ct).ConfigureAwait(false);
                                    defense = new HuntController(restSettings, game, logger, excludedNames, priorities,
                                        navigation: restNavigation, reportActivity: reportActivity);
                                }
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
                                        (defense is null ||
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
                                return (live?.Pending is not null || models?.Pending==true) && !session.HasPendingTrade();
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
                                    var setup = automation with
                                    {
                                        HunterEnabled = classId == 3,
                                        Skills = automation.Skills with { Rogue = automation.Skills.Rogue with { Enabled = classId == 4 } }
                                    };
                                    await session.ConfigureAutomationAsync(setup, ct).ConfigureAwait(false);
                                    var catalog = classId == 4 || classId == 3 && setup.Skills.SelectionMode != SkillSelectionMode.Manual
                                        ? await session.ReadStartupCatalogAsync(ct).ConfigureAwait(false) : null;
                                    if (catalog is not null && catalog.Session != character.Session) continue;
                                    var selected = StartupSkillConfiguration.ForClass(automation, classId, catalog);
                                    logger.Info("skill.startup.class", new Dictionary<string, object?>
                                    {
                                        ["hunter"] = selected.HunterEnabled, ["classId"] = classId, ["rogue"] = selected.Skills.Rogue.Enabled,
                                        ["selectionMode"] = selected.Skills.SelectionMode.ToString(),
                                        ["discovered"] = selected.Skills.Discovered.ToArray(),
                                        ["priority"] = selected.Skills.Priority.Select(s => s.SpellId).ToArray()
                                    });
                                    if (selected.AutoHuntEnabled && !selected.HasSkillWork)
                                        throw new InvalidOperationException("请启用技能释放，并配置技能或绑定当前模式支持的快捷栏技能。");
                                    // Reuse the published catalog that resolved the configured spell ranks for every class.
                                    var startup = catalog;
                                    var resolved = await StartupSkillConfiguration.ResolveAsync(selected,
                                        startup == null ? session.ReadStartupCatalogAsync : _ => Task.FromResult(startup),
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
                                    if (automation.CanResolveSkills) reportActivity?.Invoke("读取角色");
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
                                    if (!authorized()) return;
                                    if (models?.Pending==true)
                                    {
                                        await ReleaseForTransitionAsync(cancellationToken).ConfigureAwait(false);
                                        await models.ApplyAsync().ConfigureAwait(false);
                                        combatStore=models.Store;
                                        learning=null;
                                        learningOwner=null;
                                        continue;
                                    }
                                    if (live?.Pending is not { } change) return;
                                    await ReleaseForTransitionAsync(cancellationToken).ConfigureAwait(false);
                                    var run = change.Configuration;
                                    var next = run.Automation;
                                    if (WorkerLiveSettings.RouteChanged(automation, next))
                                        workflows?.Clear("hunt");
                                    actions = next.AutoHuntEnabled ? engine.Value : null;
                                    model?.SetAttached(actions is not null);
                                    automation = next;
                                    policy = runtimePolicy.ForAccount(next.EffectiveMonsterAvoidance);
                                    reader.EnableRetreat = policy.Escape;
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
                                    includePlayers: runAutomation.PlayerStrategy is NearbyPlayerStrategy.AvoidCompetition or NearbyPlayerStrategy.RogueStealth,
                                    useMiddleMouse: runAutomation.UseMiddleMouse,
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
                                reportActivity?.Invoke("读取世界");
                                using var huntNavigation = createHuntNavigation?.Invoke();
                                var controller = new HuntController(runAutomation, game, logger, excludedNames, priorities,
                                        navigation: huntNavigation, actions: actions, maintenance: game, bagExpansion: game,
                                        reportActivity: reportActivity, learning: learning,
                                        combatReposition: policy.Reposition,
                                        escapeEnabled: reader.EnableRetreat,
                                        previewRetreat: Environment.GetEnvironmentVariable("WOWWOW_RETREAT_PREVIEW")=="1",
                                        routeLossModel: learningOwner!=null && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.RouteLossModel : null,
                                        switchRiskModel: learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                            ? HuntLossModel.SwitchRiskModel : null,
                                        switchTrial: Environment.GetEnvironmentVariable("WOWWOW_SWITCH_TRIAL") == "1",
                                        applySwitchRisk: learningMode == CombatLearningMode.Adaptive &&
                                            Environment.GetEnvironmentVariable("WOWWOW_APPLY_SWITCH_RISK") == "1",
                                        routeTrial: learningMode==CombatLearningMode.Adaptive &&
                                            Environment.GetEnvironmentVariable("WOWWOW_ROUTE_TRIAL")=="1",
                                        waitForPull: learningMode==CombatLearningMode.Adaptive && combatStore!=null &&
                                            Environment.GetEnvironmentVariable("WOWWOW_HUNT_TRAINING")!="0" &&
                                            Environment.GetEnvironmentVariable("WOWWOW_PULL_WAIT")=="1",
                                        pullPredictor: HuntLossModel.PullPredictor,
                                        applyPull: Environment.GetEnvironmentVariable("WOWWOW_APPLY_PULL_MODEL")=="1",
                                        moveForPull: Environment.GetEnvironmentVariable("WOWWOW_PULL_MOVE")=="1",
                                        shiftPredictor: HuntLossModel.ShiftPredictor,
                                        applyShift: Environment.GetEnvironmentVariable("WOWWOW_APPLY_SHIFT_MODEL")=="1",
                                        compareReturnWait: Environment.GetEnvironmentVariable("WOWWOW_COMPARE_RETURN_WAIT")=="1",
                                        returnTrial: Environment.GetEnvironmentVariable("WOWWOW_RETURN_TRIAL")=="1",
                                        applyReturn: Environment.GetEnvironmentVariable("WOWWOW_APPLY_RETURN_MODEL")=="1",
                                        returnModel: learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.ReturnModel : null,
                                        respawnModel: learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.RespawnModel : null,
                                        applyRespawn: Environment.GetEnvironmentVariable("WOWWOW_APPLY_RESPAWN_MODEL")=="1",
                                        placeModel: learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.PlaceModel : null,
                                        applyPlace: Environment.GetEnvironmentVariable("WOWWOW_APPLY_PLACE_MODEL")=="1",
                                        legModel: reader.EnableRetreat && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.LegModel : null,
                                        applyLeg: Environment.GetEnvironmentVariable("WOWWOW_APPLY_LEG_MODEL")=="1",
                                        trailModel: reader.EnableRetreat && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.TrailModel : null,
                                        applyTrail: Environment.GetEnvironmentVariable("WOWWOW_APPLY_TRAIL_MODEL")=="1",
                                        packMove: learningMode==CombatLearningMode.Adaptive &&
                                            Environment.GetEnvironmentVariable("WOWWOW_PACK_LIMIT")=="2" &&
                                            HuntLossModel.PackModel!=null,
                                        chainPull: Environment.GetEnvironmentVariable("WOWWOW_CHAIN_LIMIT")=="2" &&
                                            HuntLossModel.CapacityModel!=null && HuntLossModel.FinishModel!=null,
                                        applySafeTime: learningMode==CombatLearningMode.Adaptive &&
                                            Environment.GetEnvironmentVariable("WOWWOW_APPLY_SAFE_TIME")=="1",
                                        applyPressureModel: policy.Pressure,
                                        supplementPressureSurvey: combatStore != null &&
                                            Environment.GetEnvironmentVariable("WOWWOW_HUNT_TRAINING") != "0" &&
                                            Environment.GetEnvironmentVariable("WOWWOW_PRESSURE_SURVEY") == "1",
                                        collectTargets: combatStore != null && Environment.GetEnvironmentVariable("WOWWOW_HUNT_TRAINING") != "0",
                                        targetClass: learningOwner?.Item2 ?? 0,
                                        targetModel: learningOwner != null && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.TargetModel : null,
                                        approachModel: learningOwner!=null && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.ApproachModel : null,
                                        areaTrial: learningMode==CombatLearningMode.Adaptive &&
                                            Environment.GetEnvironmentVariable("WOWWOW_AREA_TRIAL")=="1",
                                        areaRecording: ()=>game.Training!=null,
                                        areaModel: learningOwner!=null && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.AreaModel : null,
                                        cycleModel: learningOwner!=null && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.CycleModel : null,
                                        clearanceModel: learningOwner!=null && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.ClearanceModel : null,
                                        clearanceTrial: learningMode==CombatLearningMode.Adaptive &&
                                            Environment.GetEnvironmentVariable("WOWWOW_CLEARANCE_TRIAL")=="1",
                                        cycleTrial: learningMode==CombatLearningMode.Adaptive &&
                                            Environment.GetEnvironmentVariable("WOWWOW_CYCLE_TRIAL")=="1",
                                        applyApproach: learningMode==CombatLearningMode.Adaptive &&
                                            Environment.GetEnvironmentVariable("WOWWOW_APPLY_APPROACH_MODEL")=="1",
                                        applyTargetModel: HuntLossModel.TargetModel?.Model == HuntLossModel.Adds
                                            ? policy.Adds : policy.Target,
                                        retreatModel: reader.EnableRetreat && learningMode is (CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
                                            ? HuntLossModel.RetreatModel : null,
                                        exitModel: learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                            ? HuntLossModel.ExitModel : null,
                                        applyExitModel: policy.Exit,
                                        onKillConfirmed: () =>
                                        {
                                            stall.Observe(TimeSpan.Zero, progressed: true);
                                            stall.Progress.Confirmed();
                                            onKillConfirmed();
                                        }, taxi: game, progressMonitor: stall.Progress,
                                        observeIdle: collector is null ? null :
                                            (frame, ct) => collector.IdleAsync(frame, session.ReadCampNpcsAsync, ct), workflows: workflows, settingsPending: SettingsPending);
                                if (combatStore is not null && learningOwner is { } owner &&
                                    CombatLearningStore.Profile(learningAccount, owner.Item1.Player, owner.Item2,
                                        owner.Item2==4 ? CombatProgress.BaselineVersion : CombatProgress.BuiltInVersion) is { } scope &&
                                    Environment.GetEnvironmentVariable("WOWWOW_HUNT_TRAINING") != "0")
                                {
                                    var roleKey = CombatLearningStore.Profile(learningAccount,owner.Item1.Player,owner.Item2,"hunt-role-v1");
                                    if (runAutomation.Mode==HuntMode.Free && roleKey!=null)
                                    {
                                        var rates=policy.Pressure ? new FightRateTraining() : null;
                                        controller.ResumePlaces(owner.Item1,combatStore.RestorePlacesAsync(scope,roleKey,
                                            owner.Item2,owner.Item1.Map,DateTimeOffset.UtcNow,cancellationToken,rates),rates);
                                    }
                                    var pressureModel = learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                        ? HuntLossModel.PressurePredictor : null;
                                    game.PressureMonitor = new(owner.Item2,runAutomation.EffectiveMonsterAvoidance.DangerLevelDifference,
                                        pressureModel,TimeProvider.System,runAutomation.Care);
                                    var capacity=learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                        ? HuntLossModel.CapacityModel : null;
                                    var finish=learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                        ? HuntLossModel.FinishModel : null;
                                    var pack=learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                        ? HuntLossModel.PackModel : null;
                                    var patrol=learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                        ? HuntLossModel.PatrolModel : null;
                                    var cycle=learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                        ? HuntLossModel.CycleModel : null;
                                    var approach=learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                        ? HuntLossModel.ApproachModel : null;
                                    var switchRisk = learningMode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
                                        ? HuntLossModel.SwitchRiskModel : null;
                                    var trainingPolicy=controller.TrainingPolicy(pressureModel) with { SwitchRiskModel = switchRisk?.Revision };
                                    var routeLoss=trainingPolicy.RouteLossModel!=null
                                        ? HuntLossModel.RouteLossModel : null;
                                    var clearance=trainingPolicy.ClearanceModel!=null
                                        ? HuntLossModel.ClearanceModel : null;
                                    game.Training = new(owner.Item1.Player, owner.Item2, learningMode.ToString(),
                                        frame => { combatStore.RecordHunt(scope, frame,roleKey); controller.ObserveFight(frame); }, controller.TrainingContext,
                                        TimeProvider.System, runAutomation.EffectiveMonsterAvoidance,
                                        trainingPolicy with { CapacityModel=capacity?.Revision, FinishModel=finish?.Revision,
                                            PackModel=pack?.Revision,ApproachModel=approach?.Revision,CycleModel=cycle?.Revision,PatrolModel=patrol?.Revision },capacity,finish,pack,approach,cycle,patrol,clearance,routeLoss,
                                        switchRiskModel: switchRisk);
                                    if (learning!=null) learning.SkillObserved=game.Training.Skill;
                                }
                                try { await controller.RunAsync(authorized, cancellationToken).ConfigureAwait(false); }
                                finally { if (learning!=null) learning.SkillObserved=null; }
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
        var version = classId==4 ? CombatProgress.BaselineVersion : CombatProgress.BuiltInVersion;
        var key = CombatLearningStore.Profile(accountId, owner.Player, classId, version);
        var state = key is null || mode is CombatLearningMode.Off or CombatLearningMode.Collect
            ? default : store.Restore(key);
        var control = key is null ? (Revision:0L,Frozen:true) : store.Control(key);
        var frozen = control.Frozen;
        if (classId==4 && key!=null && control.Revision==0 && mode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow)
        {
            var compatible=store.Profiles(accountId).FirstOrDefault(p=>p.ClassId==4 && p.Key!=key &&
                p.Version.StartsWith(CombatEvolution.Version+"-",StringComparison.Ordinal) &&
                p.Key==CombatLearningStore.Profile(accountId,owner.Player,classId,p.Version));
            if(compatible!=null)
            {
                state=(0,compatible.State);
                frozen|=compatible.Frozen;
            }
        }
        var history = classId == 4 && mode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow
            ? store.Resume(accountId, owner.Player) : default;
        var session = new CombatLearningSession(classId, store, log, mode, model: history.Model,
            owner: owner, historyKey: history.Key);
        session.Attach(key, mode==CombatLearningMode.Collect ? control.Revision : state.Revision, state.State, frozen || classId == 4 && history.Key is null);
        return session;
    }
}
