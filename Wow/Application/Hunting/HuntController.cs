using Wow.Application.Paths;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController(AccountAutomationSettings settings, IHuntSession game, IAppLogger logger,
    IReadOnlyList<string> excludedNames, IReadOnlyList<string> priorities, TimeProvider? timeProvider = null,
    IHuntNavigation? navigation = null, IHuntMaintenanceSession? maintenance = null,
    IHuntBagExpansionSession? bagExpansion = null, Action? onKillConfirmed = null, IHuntTaxiSession? taxi = null,
    HuntProgressMonitor? progressMonitor = null,
    Func<HuntWorld, CancellationToken, Task>? observeIdle = null, IWorkflowStore? workflows = null,
    HuntActionEngine? actions = null, Action<string>? reportActivity = null, Func<bool>? settingsPending = null,
    CombatLearningSession? learning = null, bool combatReposition = false, HuntLossModel? exitModel = null,
    bool applyExitModel = false, bool escapeEnabled = false, HuntLossModel? retreatModel = null,
    bool collectTargets = false, HuntLossModel? targetModel = null, bool applyTargetModel = false, byte targetClass = 0,
    bool applyPressureModel = false, bool supplementPressureSurvey = false, bool waitForPull = false,
    HuntLossModel? pullPredictor = null, bool applyPull = false, bool moveForPull = false,
    HuntLossModel? shiftPredictor = null,bool applyShift = false,bool chainPull = false,bool packMove = false,
    HuntLossModel? trailModel = null,bool applyTrail = false,
    HuntLossModel? legModel = null,bool applyLeg = false,
    HuntLossModel? placeModel = null,bool applyPlace = false,
    HuntLossModel? respawnModel = null,bool applyRespawn = false,HuntLossModel? returnModel = null,
    bool returnTrial = false, bool applyReturn = false, bool compareReturnWait = false,
    HuntLossModel? approachModel=null,bool applyApproach=false,bool applySafeTime=false,HuntLossModel? cycleModel=null,bool cycleTrial=false,HuntLossModel? areaModel=null,
    bool areaTrial=false,Func<bool>? areaRecording=null,HuntLossModel? clearanceModel=null,bool clearanceTrial=false,bool previewRetreat=false,HuntLossModel? routeLossModel=null,bool routeTrial=false, HuntLossModel? switchRiskModel=null, bool applySwitchRisk=false, bool switchTrial=false)
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan FixedRouteTimeout = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan TargetTimeout = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan InputWait = TimeSpan.FromMilliseconds(350);
    internal static readonly TimeSpan MovingScanInterval = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan PetSummonWait = TimeSpan.FromSeconds(2);
    // Allow the long revive cast and the following pet publication to finish.
    private static readonly TimeSpan PetReviveWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PetSummonRetry = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PetCastGrace = TimeSpan.FromSeconds(8);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly HashSet<uint> _chaseUtilities = settings.Skills.ForAttack().Priority
        .Where(s => RoguePlanner.Identify(s) is RogueAction.Sprint or RogueAction.Escape)
        .Select(s => s.SpellId).ToHashSet();
    private readonly SkillRotation _skills = new(settings.Skills, game, logger, timeProvider, huntOpening: true)
        { Learning = learning, OpeningThrowLimit = settings.AttackLimit };
    private CombatPreferences CombatStyle(HuntWorld frame, Guid target) =>
        actions?.CombatStyle(frame.Session.Player, target) ?? default;
    private readonly MonsterAvoidanceSettings _monsterAvoidance = settings.EffectiveMonsterAvoidance;
    private readonly MonsterAvoidanceSettings _combatAvoidance = settings.EffectiveMonsterAvoidance.ForCombat();
    private bool _playersInRange;
    private bool _revealedForCombat;
    private DateTimeOffset _nextRevealAttempt;
    private readonly StatusSkillRotation _statusSkills = new(
        settings.Skills with { Status = settings.ObservedStatusSkills() }, logger, timeProvider);
    private readonly MonsterExclusions _excludedNames = new(excludedNames);
    private readonly Dictionary<string, int> _monsterRanks = MonsterSelection.NormalizeNames(priorities)
        .Select((name, index) => (name, index)).ToDictionary(item => item.name, item => item.index, MonsterSelection.Names);
    private readonly Dictionary<Guid, DateTimeOffset> _skipped = [];
    private CancellationTokenSource? _stepDeadline;
    private (uint Pid, ulong Module, Guid Player)? _actor;
    private SkillGameSession? _scope;
    private HuntRoutePoint? _home;
    private uint _homeMap;
    private bool _returnAfterFight;
    private Guid _engaged;
    private Guid _lastCountedKill;
    private readonly HashSet<Guid> _confirmedDead = [];
    private DateTimeOffset _lastProgress;
    private Guid _nominated;
    private bool _nominatedDefense;
    private bool _engagedDefense;
    private DateTimeOffset? _selectedAt;
    private PetAttempt _petAttempt;
    private DateTimeOffset _petWaitUntil;
    private DateTimeOffset _nextPetSummon;

    internal HuntState State { get; private set; }
    private bool _leavingDanger;
    private int _confirmedKills;
    private (SkillGameSession Owner,Task<PlaceEvent[]> Events)? _restoredPlaces;
    private Task<Dictionary<string,FightPace>?>? _restoredRates;
    internal void ResumePlaces(SkillGameSession owner,Task<PlaceEvent[]> events,FightRateTraining? rates=null)
    {
        _restoredPlaces=(owner,events);
        _restoredRates=rates==null?null:ReadRatesAsync(events,rates);
    }

    private static async Task<Dictionary<string,FightPace>?> ReadRatesAsync(Task<PlaceEvent[]> loaded,FightRateTraining rates)
    {
        await loaded.ConfigureAwait(false);
        return rates.Finish();
    }
    private TargetChoice? _targetChoice;
    private ApproachCandidates? _approachCandidates;
    private SearchEvidence? _searchEvidence;
    private ApproachChange? _approachChange;
    private ApproachObservation? _plannedApproach;
    private RetainedObservation? _retainedApproach;
    private DateTimeOffset _nextSwitchTrial;
    internal Func<Guid> SwitchTrialId { get; init; } = Guid.NewGuid;

    private bool CanVetoSwitch => applySwitchRisk && collectTargets && targetClass > 0 &&
        settings.Mode == HuntMode.Free && settings.SmartTargeting && settings.SmoothNavigation &&
        !settings.ContestMonster && switchRiskModel is { Model: RetainedApproach.Family, Revision: not null };

    private void RecordApproachChange(string reason, double? previousWalk = null, bool? surveyComplete = null, Guid? trial = null)
    {
        if (collectTargets && _initiatedTarget != Guid.Empty && _engaged == Guid.Empty)
            _approachChange = new(game.WorldGeneration, _initiatedTarget, reason, previousWalk, surveyComplete, trial);
    }
    private Guid _targetChoiceId;
    // A proactive target can start fighting back. Its original nomination remains proactive.
    private Guid _initiatedTarget;
    private ExitDecision? _exitDecision;
    private SkillGameSession? _exitSession;
    internal HuntPolicy TrainingPolicy(HuntLossModel? pressure) => new(
        settings.Mode.ToString(), targetModel?.Revision, exitModel?.Revision, pressure?.Revision, retreatModel?.Revision,
        applyTargetModel && targetModel != null, applyExitModel && exitModel != null,
        escapeEnabled && applyPressureModel && pressure != null, escapeEnabled, combatReposition, supplementPressureSurvey,
        HuntLossModel.Embedded?.Revision) { CompareReturnWait=compareReturnWait,ReturnTrial=CanTrialReturn,ApplyReturn=CanApplyReturn,ReturnModel=returnModel?.Revision,RespawnModel=respawnModel?.Revision,ApplyRespawn=CanApplyRespawn,
        PlaceModel=placeModel?.Revision,ApplyPlace=CanApplyPlace,
        AreaPayoff=settings.Mode==HuntMode.Path && areaModel?.Model==AreaForecast.Payoff,
        AreaModel=settings.Mode==HuntMode.Path?areaModel?.Revision:null,AreaTrial=CanTrialArea,CheckAreaRoutes=CanTrialArea,
        RouteLossModel=previewRetreat && combatReposition && escapeEnabled?routeLossModel?.Revision:null,
        RouteTrial=CanTrialRoute,
        ClearanceModel=settings.Mode==HuntMode.Free?clearanceModel?.Revision:null,ClearanceTrial=CanTrialClearance,
        CycleModel=cycleModel?.Revision,CycleTrial=CanTrialCycle,
        ApproachModel=approachModel?.Revision,ApplyApproach=CanApplyApproach,
        SwitchRiskModel=switchRiskModel?.Revision, ApplySwitchRisk=CanVetoSwitch, SwitchTrial=CanVetoSwitch && switchTrial,
        ApplySafeTime=CanApplySafeTime && pressure!=null,ConfirmRetreat=escapeEnabled,
        LegModel=legModel?.Revision,ApplyLeg=CanApplyLeg,
        TrailModel=trailModel?.Revision,ApplyTrail=CanApplyTrail,
            ApplyPack=CanPack,ChainPull=CanChain,WaitForPull=CanWaitForPull,MoveForPull=CanWaitForPull && moveForPull,
            ShiftPredictor=CanWaitForPull && moveForPull ? shiftPredictor?.Revision : null,ApplyShift=CanApplyShift,
            PullPredictor=CanWaitForPull ? pullPredictor?.Revision : null,ApplyPull=CanApplyPull };

    internal HuntTrainingContext TrainingContext() => new(State, _leavingDanger, learning?.ActiveBattle,
        _nominated, _engaged, _confirmedKills, _exitDecision, _exitSession, _retreatGeneration==game.WorldGeneration?_retreatEvent:null, _scope,
        _targetChoice, _targetChoiceId, _lastCountedKill, _initiatedTarget, _pullEvent, _shiftEvent,_chainTrace,_chainOriginal,_chainNext,_supplies,_formation,_placeMemory,_placeMemory?.Blocks,_respawns,_returnDecision,_returnGeneration,_returnResult,_approachCandidates,_searchEvidence,_patrolObservation,_approachChange,_plannedApproach,_retainedApproach,_race.Last,_race.Target);

    internal async Task RunAsync(Func<bool> authorized, CancellationToken token)
    {
        using var lifecycle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var check = MonitorAuthorizationAsync(lifecycle);
        try
        {
            logger.Info("hunt.started", new Dictionary<string, object?>
            {
                ["mode"] = settings.Mode.ToString(),
                ["radius"] = settings.Mode switch
                {
                    HuntMode.Stationary => settings.StationaryRadius,
                    HuntMode.Path => settings.HuntAreas.FirstOrDefault()?.Radius ?? settings.PathRadius,
                    _ => (decimal?)null
                },
                ["targetAcquireDistance"] = settings.TargetAcquireDistance
            });
            await RunLoopAsync(lifecycle.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && lifecycle.IsCancellationRequested)
        {
            throw new InvalidOperationException("主界面的授权会话已结束。");
        }
        finally
        {
            learning?.End(lifecycle.IsCancellationRequested ? "cancelled" : "stopped");
            learning?.StopCycle();
            learning?.CloseDeferred();
            ResetEscape("controller_stopped");
            if (lifecycle.IsCancellationRequested && _startupStage is not null)
                logger.Info("hunt.startup.stopped", StartupFields());
            lifecycle.Cancel();
            await check.ConfigureAwait(false);
        }

        async Task MonitorAuthorizationAsync(CancellationTokenSource owner)
        {
            try
            {
                while (authorized())
                    await Task.Delay(TimeSpan.FromSeconds(1), _clock, owner.Token).ConfigureAwait(false);
                owner.Cancel();
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        }
    }

    private bool _switchSettings;

    internal static bool CanSwitchSettings(HuntWorld frame, HuntState state, bool busy) =>
        !busy && frame.Life == HuntLife.Alive && frame.OnTaxi != true && !frame.PlayerCastingOrChanneling &&
        !frame.Target.Defending && state is not (HuntState.Fight or HuntState.Approach or HuntState.Loot or
            HuntState.ReleaseSpirit or HuntState.ReachCorpse or HuntState.ReclaimCorpse or HuntState.ReviveReturn or
            HuntState.SpiritHealer or HuntState.HearthstoneReturn);

    private async Task RunLoopAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var recovery = progressMonitor?.TakeAction();
            if (recovery == HuntRecoveryAction.Local)
            {
                reportActivity?.Invoke("尝试恢复");
                logger.Warn("hunt.progress.recovering", new Dictionary<string, object?>
                {
                    ["state"] = State, ["action"] = recovery.ToString(), ["startupStage"] = _startupStage,
                    ["operation"] = _failedOperation, ["processId"] = _scope?.ProcessId
                });
                await RecoverInputAsync(token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && !_inputReleasePending && _scope is { } expected)
                    await game.RecoverCharacterAsync(expected, token).ConfigureAwait(false);
                continue;
            }
            using var deadline = new CancellationTokenSource(StepTimeout, _clock);
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            _stepDeadline = deadline;
            try { await TickAsync(tick.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && tick.IsCancellationRequested)
            {
                reportActivity?.Invoke("尝试恢复");
                var fields = StepFields();
                fields["budgetMs"] = StepTimeout.TotalMilliseconds;
                logger.Warn("hunt.step.timeout", fields);
                await RecoverInputAsync(token).ConfigureAwait(false);
            }
            catch (InvalidOperationException error) when (!token.IsCancellationRequested)
            {
                reportActivity?.Invoke("尝试恢复");
                var fields = StepFields();
                fields["reason"] = error.Message;
                fields["errorType"] = error.GetType().Name;
                logger.Warn("hunt.step.failed", fields);
                await RecoverInputAsync(token).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(500), _clock, token).ConfigureAwait(false);
            }
            finally { _stepDeadline = null; }
            if (_switchSettings) return;
            await Task.Delay(_skills.NextPollDelay(), _clock, token).ConfigureAwait(false);
        }
    }

    private async Task TickCoreAsync(CancellationToken token)
    {
        actions?.UpdateModel();
        _blockedHeading = null;
        TrackStartup("world");
        var retreatOnly = _retreat is not null &&
            settings.PlayerStrategy is NearbyPlayerStrategy.AvoidCompetition or NearbyPlayerStrategy.RogueStealth;
        var frame = retreatOnly ? await game.ReadSafetyWorldAsync(token).ConfigureAwait(false)
            : await game.ReadWorldAsync(token).ConfigureAwait(false);
        learning?.ObserveWorld(frame, State, game.LastWorldVersion);
        var actor = (frame.Session.ProcessId, frame.Session.Module, frame.Session.Player);
        if (_actor != actor)
        {
            _actor = actor;
            ScheduleCityBuff();
            _playersInRange = false;
            _revealedForCombat = false;
            _nextRevealAttempt = default;
            _area = null;
            ResetHearthstone();
            ResetSpiritHealer();
            _home = null;
            _recoveryState = null;
            _returnAfterFight = false;
            _skipped.Clear();
            _freeStarted = false;
            ResetEngagement();
        }
        if (_scope != frame.Session)
        {
            if (_scope is { } prior && prior.Map != frame.Session.Map)
            {
                _home = _area?.Center.Point;
                if (UseStartingPosition)
                    _area = null;
                if (Limited) _freeStarted = false;
            }
            if (_scope is not null) CancelBreak();
            _scope = frame.Session;
            _placeMemory=null;
            if (collectTargets && settings.Mode==HuntMode.Free)
                _placeMemory=_restoredPlaces is { } history && history.Owner==frame.Session &&
                    frame.Position.MapId==history.Owner.Map
                    ? new(game.WorldGeneration,history.Owner.Map,history.Events) : new();
            _race.BeginSession(_restoredPlaces?.Owner==frame.Session ? _restoredRates : null);
            _restoredRates=null;
            _restoredPlaces=null;
            _respawns=_placeMemory==null?null:new(respawnModel);
            ResetRetreat();
            _nextPressureSurvey = default;
            _targetChoice = null;
            _approachCandidates=null;
            _searchEvidence=null;
            _approachChange=null;
            _plannedApproach=null;
            _retainedApproach=null;
            _nextSwitchTrial=default;
            _areaRotationRemaining=0;
            _nextClearance=default;
            _pullEvent = null;
            _shiftEvent = null;
            _supplies=new(0,0,0,0);
            _chainTrace=null;
            _formation=null;
            _packPatrol=new();
            _chainPending=null;
            _targetChoiceId = Guid.Empty;
            _exitDecision = null;
            _patrolObservation=null;
            _nextRouteTrial=default;
            _nextReposition = default;
            _preferredExit = null;
            _restored = false;
            _clearedLowAggressor = Guid.Empty;
            _recentExploration.Clear();
            _recentRecoverySteps.Clear();
            ResetEscape("session_changed");
            _blocks.Clear();
            _nextNavigationRecovery = default;
            ResetAreaRetry();
            _nextExploration = default;
            _nextFreeCenterRetry = default;

            _freeCenterLanding = null;
            _reportedPetCandidate = null;
            ResetPetRecovery();
            ResetPetDefenseSelection();
            _confirmedDead.Clear();
            if (IsFreeHunt) _skipped.Clear();
            ResetEngagement();
            ClearLoot();
            ResetBagExpansion();
            ResetMaintenance();
            _merchantLevelReached = false;
            _pointTaxi = null;
            _nextAutoEquip = _clock.GetUtcNow().AddSeconds(5);
            ResetCare("session_changed");
            _returnAfterFight = false;
        }

        if (_retreatGeneration!=game.WorldGeneration) ResetRetreat();
        if (!retreatOnly) await UpdateStealthAsync(frame, token).ConfigureAwait(false);
        _trailMemory?.Update(frame,game.WorldGeneration,_clock.GetUtcNow());
        RecordTrail(frame);
        RestoreWorkflow(frame);
        if (Limited && _area is null && frame.Life == HuntLife.Alive)
        {
            SetArea(frame, 0);
            _freeStarted = _area!.Center.MapId == frame.Position.MapId &&
                IsAtNavigationPoint(frame.Position.Point, _area.Center.Point, AreaReach);
        }
        if (settingsPending?.Invoke() == true && CanSwitchSettings(frame, State,
            _maintenanceTrip is not null || _pointTaxi?.Snapshot is not null || _hearthstoneAttempt is not null || _hearthstoneWork is not null ||
            _recoveryState is not null || _inputReleasePending || _engaged != Guid.Empty || _retreat != null ||
            _huntLoot.Active is not null || _huntLoot.Pending.Count > 0))
        {
            _switchSettings = true;
            return;
        }
        if (frame.Life != HuntLife.Alive)
        {
            if (_retreat != null) FinishRetreat("died",frame);
            CancelBreak();
            _breakAfter = _clock.GetUtcNow().AddMinutes(2);
        }
        _stepStage = "panels";
        if (game is IHuntPanels panels)
            await panels.UpdatePanelsAsync(frame, frame.Life == HuntLife.Alive && _retreat==null && !_recoverAfterRetreat && _maintenanceTrip is null &&
                (_pointTaxi is null || frame.OnTaxi == true) && _hearthstoneAttempt is null && _huntLoot.Active is null &&
                _huntLoot.Pending.Count == 0, token).ConfigureAwait(false);
        if (frame.Life != HuntLife.Alive)
        {
            learning?.End("death");
            TrackStartup("revive");
            _pointTaxi = null;
            _hearthstoneAttempt = null;
            ResetCare("player_not_alive");
            await TickCorpseRecoveryAsync(frame, token).ConfigureAwait(false);
            return;
        }
        if (_pointTaxi?.WaitForFlight(frame) ?? frame.OnTaxi == true)
        {
            reportActivity?.Invoke("乘坐飞机");
            TrackStartup("taxi");
            if (_pointTaxi?.TakeRecoveryRequest() == true) await RecoverInputAsync(token).ConfigureAwait(false);
            return;
        }
        if (_hearthstoneAttempt is not null) TrackStartup("hearthstone");
        _stepStage = "hearthstone";
        if (await WaitForHearthstoneAsync(frame, token).ConfigureAwait(false)) return;
        if (_maintenanceTrip is { Phase: MaintenancePhase.AuctionClose })
        {
            TrackStartup("maintenance");
            await TickMaintenanceAsync(frame, token).ConfigureAwait(false);
            return;
        }
        if (_recoveryState is not (null or HuntState.ReviveReturn))
        {
            // The healer is in the graveyard. A corpse return can lead a character with broken gear away from repairs.
            if (Limited) _freeStarted = false;
            _recoveryState = _recoveryState == HuntState.SpiritHealer ? null : HuntState.ReviveReturn;
            logger.Info("hunt.revive.confirmed");
        }
        if (escapeEnabled && IsFreeHunt && navigation != null &&
            await TickRetreatAsync(frame,token).ConfigureAwait(false)) return;
        // A stopped retreat or changed session must obtain a normal roster before selecting targets.
        if (retreatOnly) return;
        _stepStage = "pet_care";
        if (_careRecovery is null && (_maintenanceTrip is null || _maintenanceTrip.IsTraveling) &&
            await TickMendPetAsync(frame, token).ConfigureAwait(false))
        {
            _maintenanceTrip?.Progress?.Pause(_clock.GetTimestamp());
            return;
        }
        var missingPet = settings.HunterEnabled && settings.AllowsPetCare(frame.PlayerLevel) && !frame.HasActivePet;
        if (missingPet) TrackStartup("pet_recovery");
        var defendBeforePetRecovery = missingPet && frame.MeetsPetLevelRequirement &&
            await ShouldDefendAsync(frame, Guid.Empty, token).ConfigureAwait(false);
        if (missingPet && _careRecovery?.RestingPet is not null &&
            await TickCareAsync(frame, allowRecovery: !defendBeforePetRecovery && !frame.Target.Defending, token).ConfigureAwait(false)) return;
        if (!defendBeforePetRecovery && await RestorePetIfMissingAsync(frame, token).ConfigureAwait(false)) return;

        var checkDanger = PrioritizeDangerExit(frame);
        if (_engaged != Guid.Empty)
        {
            TrackStartup("combat");
            if (checkDanger)
            {
                var combatSurvey = await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
                if (combatSurvey?.Session != frame.Session) return;
                if (await TryLeaveDangerCircleAsync(frame, MonsterObstacles(frame, combatSurvey.Units), token)
                    .ConfigureAwait(false)) return;
            }
            if (_chainPending!=null && await ContinueChainAsync(frame,token).ConfigureAwait(false)) return;
            if (await ContinueCombatAsync(frame, token).ConfigureAwait(false)) return;
        }

        TrackStartup("nearby_monsters");
        var searchGeneration=collectTargets ? game.WorldGeneration : Guid.Empty;
        var searchAt=collectTargets ? _clock.GetUtcNow().ToUnixTimeMilliseconds() : 0;
        var survey = await ReadNearbySnapshotAsync(frame, token, planning: true).ConfigureAwait(false);
        if (survey?.Session != frame.Session) return;
        var nearby = survey.Units;
        // The nearby list can still contain an attacker after its death was confirmed.
        // Forget the exclusion once it leaves the list or is explicitly seen alive again.
        _confirmedDead.RemoveWhere(id => frame.Target.Id == id && frame.Target.Health > 0 ||
            !nearby.Any(unit => unit.Id == id));
        var monsterObstacles = MonsterObstacles(frame, survey.Units);
        if (checkDanger && (_monsterAvoidance.CombatAvoidance || !nearby.Any(unit => frame.IsDefenseTarget(unit))) &&
            await TryLeaveDangerCircleAsync(frame, monsterObstacles, token).ConfigureAwait(false)) return;
        TrackStartup("defense");
        if (_careRecovery is not null && HasPriorityCombatTarget(frame, nearby, monsterObstacles) &&
            await TickCareAsync(frame, allowRecovery: false, token).ConfigureAwait(false)) return;
        if (_maintenanceTrip is { Phase: MaintenancePhase.Trade or MaintenancePhase.Close } &&
            HasPriorityCombatTarget(frame, nearby, monsterObstacles) &&
            !await CloseMerchantForDefenseAsync(frame, token).ConfigureAwait(false)) return;
        if (await TickDefenseAsync(frame, nearby, token, monsterObstacles).ConfigureAwait(false))
        {
            _preferredExit = null;
            return;
        }
        if (game is IHuntPanels { ViewingBags: true } && actions?.BreakActive != true) return;
        if (_recoveryState == HuntState.ReviveReturn)
        {
            TrackStartup("revive_return");
            if (await TryPendingLootAsync(frame, token).ConfigureAwait(false)) return;
            await ResumeAfterReviveAsync(frame, token).ConfigureAwait(false);
            return;
        }
        if (ShouldFinishCorpseBeforeBagExpansion())
        {
            TrackStartup("loot");
            if (await TryPendingLootAsync(frame, token).ConfigureAwait(false)) return;
        }
        TrackStartup("bag_expansion");
        if (_hearthstoneWork is null && await TickBagExpansionAsync(frame, token).ConfigureAwait(false)) return;
        TrackStartup("equipment");
        if (await TickEquipmentAsync(frame, token).ConfigureAwait(false)) return;
        TrackStartup("maintenance");
        if (await TickMaintenanceAsync(frame, token).ConfigureAwait(false)) return;
        TrackStartup("loot");
        if (await TryPendingLootAsync(frame, _huntLoot, false, token, survey).ConfigureAwait(false)) return;
        _stepStage = "before_hunting";
        if (await WaitBeforeHuntingAsync(frame, token).ConfigureAwait(false)) return;
        _stepStage = "break";
        if (actions is not null && await TickBreakAsync(frame, survey, token).ConfigureAwait(false)) return;

        if (!_freeStarted && CurrentCenter is { } start) TrackStartup("free_start", start.MapId);
        if (!await ReachFreeStartAsync(frame, nearby, monsterObstacles, token).ConfigureAwait(false)) return;
        if (_returnAfterFight) TrackStartup("return_home");
        if (_returnAfterFight && await ReturnHomeAsync(frame, settings.ReturnHomeDistance, token).ConfigureAwait(false)) return;
        _returnAfterFight = false;

        TrackStartup("target_search");
        if (await TryFinishSelectionAsync(frame, nearby, token, monsterObstacles).ConfigureAwait(false)) return;

        if (IsFreeHunt)
        {
            _stepStage = "free_target";
            var eligible = SelectFreeHuntCandidates(frame, nearby, monsterObstacles).ToArray();
            _cycleCheck=null;
            SearchEvidence? currentSearch = null;
            bool areas=settings.Mode==HuntMode.Path && settings.HuntAreas.Count>1 && _area?.Center.MapId==frame.Position.MapId;
            if ((settings.Mode==HuntMode.Free || areas && game.LastWorldVersion>0 && survey.Publication>game.LastWorldVersion) &&
                searchGeneration!=Guid.Empty &&
                searchGeneration==game.WorldGeneration && survey.Publication>0 &&
                (_searchEvidence?.Generation!=searchGeneration || survey.Publication>_searchEvidence.Search.Survey))
            {
                bool complete = survey.SurveyIssue == null;
                int avoided=complete && eligible.Length==0 ? nearby.Count(u=>
                    u.Id!=Guid.Empty && !u.Tapped && u.Position is { } point && !frame.IsDefenseTarget(u) &&
                    MatchesHuntFilters(frame,u,point,false) && (u.IsElite || monsterObstacles.BlocksTarget(u.Id,point))) : 0;
                var observation = new SearchEvidence(searchGeneration,
                    new(survey.Publication, searchAt, complete, nearby.Count, eligible.Length, avoided)
                    { SurveyIssue = survey.SurveyIssue });
                currentSearch = observation;
                if (!areas) _searchEvidence=observation;
                if (!areas && complete && game.LastWorldVersion>0 && survey.Publication>game.LastWorldVersion &&
                    nearby.All(u=>u.Level>0 && u.Position!=null && u.Rank!=null))
                    _cycleCheck=_searchEvidence;
            }
            learning?.Search(frame, nearby, eligible);
            await TickFreeTargetAsync(frame, eligible,
                defense: false, token, monsterObstacles, allUnits: nearby,
                scoreTargets: !survey.Incomplete && survey.Contacts.Count == 0,currentSearch:currentSearch)
                .ConfigureAwait(false);
            return;
        }

        var candidate = Nominate(frame, nearby, monsterObstacles);
        if (candidate is { } unit)
        {
            _stepStage = "target_candidate";
            ReportStartupReady(nearby.Count, "target_candidate", unit.Id);
            await ApproachCandidateAsync(frame, unit, defense: false, token).ConfigureAwait(false);
            return;
        }

        ReportStartupReady(nearby.Count, "wait_for_target");
        progressMonitor?.WaitingForTargets();
        SetState(HuntState.Acquire);
        if (observeIdle is not null) await observeIdle(frame, token).ConfigureAwait(false);
    }

    private async Task<bool> TryFinishSelectionAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token,
        HuntMonsterObstacles monsterObstacles, bool deferCombat = false)
    {
        if (IsFreeHunt && SkipExpiredFreeSelection(frame)) return false;
        if (_selectedAt is not { } pressed) return false;
        if (frame.Target.Id == _nominated && frame.Target is { Health: > 0, BlockedByClaim: true })
        {
            AbandonClaimedTarget(_nominated);
            return false;
        }
        if (frame.Target.Id == _nominated && frame.Target is { Eligible: true, Health: > 0 })
        {
            if (!_nominatedDefense && (OutsideArea(frame) || YieldSelectedTarget(frame)))
            {
                ResetEngagement();
                return false;
            }
            if (!_nominatedDefense && frame.Target.Position is { } aim && monsterObstacles.CoversDanger(aim))
            {
                RecordApproachChange("danger");
                if (IsFreeHunt) LogFreeSelection("dangerous_monster_nearby", frame.Target.Id, _clock.GetUtcNow() - pressed);
                ResetEngagement();
                return false;
            }
            if (IsFreeHunt && _nominatedClearsFor == Guid.Empty && !settings.FreeHunt.Allows(frame.PlayerLevel, frame.Target.Level))
            {
                LogFreeSelection("level_out_of_range", frame.Target.Id, _clock.GetUtcNow() - pressed);
                Exclude(_nominated);
            }
            else if (IsFreeHunt && (monsterObstacles.Contains(frame.Target.Id) ||
                frame.Target.Position is { } destination && monsterObstacles.Blocks(frame.Position.Point, destination)))
            {
                RecordApproachChange("group");
                LogFreeSelection("aggressive_group", frame.Target.Id, _clock.GetUtcNow() - pressed);
                ResetEngagement();
                return false;
            }
            else if (IsFreeHunt && !SelectedMatchesLowAggressorPriority(frame, nearby, monsterObstacles))
            {
                RecordApproachChange("blocker");
                LogFreeSelection("low_aggressor_priority_changed", frame.Target.Id, _clock.GetUtcNow() - pressed);
                ResetEngagement();
                return false;
            }
            else await EngageAsync(frame, pressed, defense: false, token, clearingAggressor: _nominatedClearsFor != Guid.Empty,
                    deferCombat: deferCombat, monster: nearby.FirstOrDefault(unit => unit.Id == frame.Target.Id))
                .ConfigureAwait(false);
            return true;
        }
        if (_clock.GetUtcNow() - pressed < InputWait) return true;
        _selectedAt = null;
        if (IsFreeHunt) FinishFreeSelectionAttempt(frame, pressed);
        return false;
    }

    private async Task<bool> RestorePetIfMissingAsync(HuntWorld frame, CancellationToken token)
    {
        if (!settings.HunterEnabled) return false;
        var now = _clock.GetUtcNow();
        if (!frame.MeetsPetLevelRequirement || !settings.AllowsPetCare(frame.PlayerLevel))
        {
            if (_petAttempt != PetAttempt.None || State == HuntState.SummonPet) FinishPetWait(now);
            return false;
        }
        if (_petAttempt == PetAttempt.None && State == HuntState.SummonPet) SetState(HuntState.Acquire);
        if (frame.HasActivePet)
        {
            if (_petAttempt != PetAttempt.None)
            {
                logger.Info(_petAttempt == PetAttempt.Revive ? "hunt.pet.revive_confirmed" : "hunt.pet.summon_confirmed");
                FinishPetWait(now);
            }
            else _nextPetSummon = default;
            return false;
        }
        if (_petAttempt != PetAttempt.None && (now < _petWaitUntil ||
            frame.PlayerCastingOrChanneling && now < _petWaitUntil + PetCastGrace)) return true;
        if (_petAttempt != PetAttempt.None && frame.PlayerCastingOrChanneling)
        {
            logger.Warn("hunt.pet.cast_wait_expired");
            FinishPetWait(now);
            _nextPetSummon = now + PetSummonRetry;
            return false;
        }
        if (_petAttempt == PetAttempt.Revive)
        {
            logger.Info("hunt.pet.revive_unconfirmed");
            FinishPetWait(now);
            _nextPetSummon = now + PetSummonRetry;
            return false;
        }

        var revive = _petAttempt == PetAttempt.Summon;
        if (revive)
        {
            if (frame.PetKeys.Revive is not { } reviveKey)
            {
                FinishPetWait(now);
                _nextPetSummon = now + PetSummonRetry;
                return false;
            }
            if ((_careRecovery is not null || !frame.CanRevivePet) &&
                await TickCareAsync(frame, allowRecovery: !frame.Target.Defending, token).ConfigureAwait(false)) return true;
            var canRevive = frame.CanRevivePet && now >= _nextPetSummon;
            if (!canRevive || !await game.TryRevivePetAsync(frame, reviveKey, token).ConfigureAwait(false))
            {
                if (canRevive) _nextPetSummon = now + RecoveryBackoff;
                if (State == HuntState.SummonPet) SetState(HuntState.Acquire);
                return false;
            }
        }
        else
        {
            if (!frame.CanSummonPet || now < _nextPetSummon || frame.PetKeys.Summon is not { } summonKey) return false;
            if (!await game.TrySummonPetAsync(frame, summonKey, token).ConfigureAwait(false))
            {
                _nextPetSummon = now + PetSummonRetry;
                return false;
            }
        }

        _petAttempt = revive ? PetAttempt.Revive : PetAttempt.Summon;
        _petWaitUntil = _clock.GetUtcNow() + (revive ? PetReviveWait : PetSummonWait);
        PauseLoot();
        SetState(HuntState.SummonPet);
        logger.Info(revive ? "hunt.pet.revive_requested" : "hunt.pet.summon_requested");
        return true;
    }

    private void FinishPetWait(DateTimeOffset now)
    {
        if (_nominated != Guid.Empty || _engaged != Guid.Empty) _lastProgress = now;
        ResetPetRecovery();
        if (State == HuntState.SummonPet) SetState(HuntState.Acquire);
    }

    private void ResetPetRecovery()
    {
        _petAttempt = PetAttempt.None;
        _petWaitUntil = _nextPetSummon = default;
    }

    private enum PetAttempt { None, Summon, Revive }

    private async Task ApproachCandidateAsync(HuntWorld frame, NearbyMonster unit, bool defense, CancellationToken token)
    {
        if (_nominated != unit.Id)
        {
            _selectingTarget = Guid.Empty;
            _nominated = unit.Id;
            _initiatedTarget = defense ? Guid.Empty : unit.Id;
            _lastProgress = _clock.GetUtcNow();
        }
        _nominatedDefense = defense;
        if (_clock.GetUtcNow() - _lastProgress >= TargetTimeout)
        {
            Exclude(unit.Id);
            return;
        }
        await ApproachOrSelectAsync(frame, unit.Id, unit.Position!.Value, frame.CombatPriority(unit) > 0, token).ConfigureAwait(false);
    }

    private async Task EngageAsync(HuntWorld frame, DateTimeOffset? pressed, bool defense, CancellationToken token,
        bool clearingAggressor = false, bool deferCombat = false, NearbyMonster? monster = null,
        bool respondingToPull = false)
    {
        _selectingTarget = Guid.Empty;
        _reachedRangedStopDistance = frame.TargetDistance <= settings.AttackDistance;
        _skills.OpeningThrowLeftRange ??= () => _reachedRangedStopDistance = false;
        if (respondingToPull) _initiatedTarget = frame.Target.Id;
        else if (_nominated != frame.Target.Id)
            _initiatedTarget = defense || frame.Target.Defending ? Guid.Empty : frame.Target.Id;
        _engaged = _nominated = frame.Target.Id;
        _engagedClearingAggressor = clearingAggressor;
        StartEngagementProgress(frame);
        _engagedDefense = defense || frame.Target.Defending;
        learning?.Begin(frame, monster, _engagedDefense || clearingAggressor || settings.ContestMonster);
        _skills.CombatStyle = _engagedDefense || clearingAggressor ? default : CombatStyle(frame, _engaged);
        if (_skills.CombatStyle is { Enabled: true } style)
            logger.Info("hunt.combat.preference", new Dictionary<string, object?>
            {
                ["targetId"] = _engaged, ["distance"] = frame.TargetDistance, ["opener"] = style.Opener,
                ["resource"] = style.Resource, ["finisher"] = style.Finisher, ["sustain"] = style.Sustain,
                ["durationPreference"] = style.Duration
            });
        _lastProgress = _clock.GetUtcNow();
        _selectedAt = null;
        if (IsFreeHunt && pressed is { } sent) LogFreeSelection("confirmed", frame.Target.Id, _lastProgress - sent);
        if (defense) logger.Info("hunt.defense.engaged", new Dictionary<string, object?> { ["targetId"] = _engaged });
        if (!deferCombat) await ContinueCombatAsync(frame, token).ConfigureAwait(false);
    }

    private async Task ApproachOrSelectAsync(HuntWorld frame, Guid candidate, HuntRoutePoint position,
        bool petSupport, CancellationToken token)
    {
        var candidateAim = position;
        var closestDistance = RouteFollower.Distance(frame.Position.Point, position);
        var inRange = InAcquireRange(frame, position, candidate);
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        var obstacles = await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false);
        if (obstacles is null || obstacles.CoversDanger(position)) return;
        if (obstacles.BlocksDanger(frame.Position.Point, position))
        {
            SetState(HuntState.Approach);
            await MoveToPlannedPointAsync(frame, position, settings.TargetAcquireDistance, MaintainCandidateAsync, token,
                combatApproach: true).ConfigureAwait(false);
            return;
        }
        if (inRange && CanPlanShot(frame, await SelectionViewAsync(frame, token).ConfigureAwait(false), position, token, out var mouseAvailable))
        {
            SetState(HuntState.Acquire);
            nextScan = _clock.GetUtcNow() + FacingScanInterval;
            var ready = await PrepareDirectSelectionAsync(frame, candidate, position, mouseAvailable, token,
                MaintainCandidateAsync, () => candidateAim).ConfigureAwait(false);
            if (ready is null) return;
            if (IsSelectedFreeCandidate(ready, candidate) || await SelectEnemyAsync(ready, token, candidate: candidate, directShot: true).ConfigureAwait(false))
            {
                _straightShotTarget = candidate;
                _selectedAt = _clock.GetUtcNow();
            }
            return;
        }
        _straightShotTarget = Guid.Empty;
        if (!inRange || !game.IsDirectMovementClear(frame.Position, position))
        {
            SetState(HuntState.Approach);
            nextScan = _clock.GetUtcNow() + FacingScanInterval;
            var guard = GuardMovementAgainstMonsterGroups(frame, async (next, ct) =>
            {
                var previous = candidateAim;
                if (!await MaintainCandidateAsync(next, ct).ConfigureAwait(false)) return false;
                return previous == candidateAim || game.IsDirectMovementClear(next.Position, candidateAim) &&
                    !obstacles.Blocks(next.Position.Point, candidateAim);
            }, (next, observed) =>
            {
                obstacles = observed;
                return !observed.BlocksDanger(next.Position.Point, candidateAim);
            });
            var chase = ChasePoint(frame, position, settings.TargetAcquireDistance) with { MovingTarget = () => candidateAim };
            var moved = await MoveAsync(frame, chase, guard, token).ConfigureAwait(false);
            if (moved == HuntMove.Arrived) _lastProgress = _clock.GetUtcNow();
            if (moved == HuntMove.Blocked) Exclude(candidate);
            return;
        }

        SetState(HuntState.Acquire);
        BeginSelection(candidate);
        nextScan = _clock.GetUtcNow() + FacingScanInterval;
        var faced = await FaceMonsterAsync(frame, position, MaintainCandidateAsync, token, () => candidateAim).ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived) return;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            !await CheckCandidateAsync(current, token, checkNow: petSupport).ConfigureAwait(false) ||
            !InAcquireRange(current, candidateAim, candidate) ||
            !game.IsDirectMovementClear(current.Position, candidateAim)) return;
        if (petSupport && current.Target.Id == candidate && current.Target is { Eligible: true, Health: > 0 })
        {
            _selectedAt = _clock.GetUtcNow();
            return;
        }
        if (await SelectEnemyAsync(current, token).ConfigureAwait(false))
            _selectedAt = _clock.GetUtcNow();
        else if (!_snap.Hybrid || !_hybridTab)
            Exclude(candidate);

        Task<bool> MaintainCandidateAsync(HuntWorld current, CancellationToken cancellation) =>
            CheckCandidateAsync(current, cancellation);

        async Task<bool> CheckCandidateAsync(HuntWorld current, CancellationToken cancellation, bool checkNow = false)
        {
            var now = _clock.GetUtcNow();
            var remaining = RouteFollower.Distance(current.Position.Point, position);
            if (closestDistance - remaining >= 0.5)
            {
                closestDistance = remaining;
                _lastProgress = now;
            }
            if (!checkNow && now < nextScan) return true;
            nextScan = now + (State == HuntState.Acquire ? FacingScanInterval : MovingScanInterval);
            var snapshot = await game.ReadMonstersInSessionAsync(current.Session, cancellation).ConfigureAwait(false);
            if (snapshot is null || snapshot.Session != current.Session) return false;
            var unit = snapshot.Units.FirstOrDefault(value => value.Id == candidate);
            var valid = unit is not null && IsSelectable(current, unit) && RouteFollower.Distance(unit.Position!.Value, position) < 3 &&
                (_nominatedDefense || !MonsterObstacles(current, snapshot.Units).CoversDanger(unit.Position.Value)) &&
                (!_nominatedDefense || IsPriorityCombatTarget(current, unit)) &&
                !HasHigherCombatPriority(current, unit, snapshot.Units);
            if (valid) candidateAim = unit!.Position!.Value;
            return valid;
        }
    }

    private async Task<bool> ContinueCombatAsync(HuntWorld frame, CancellationToken token)
    {
        var selected = frame.Target.Id == _engaged;
        var dead = selected && frame.Target.Health == 0;
        var corpsePosition = dead ? frame.Target.Position : null;
        if (!selected)
        {
            if (await ShouldDefendAsync(frame, _engaged, token).ConfigureAwait(false))
            {
                CurrentLoot.InterruptedTargets.Add(_engaged);
                learning?.End(defer: true);
                logger.Info("hunt.kill.deferred_for_defense", new Dictionary<string, object?> { ["targetId"] = _engaged });
                ResetEngagement();
                return false;
            }
            HuntEngagement? original;
            try { original = await game.ReadEngagementAsync(frame.Session, _engaged, token).ConfigureAwait(false); }
            catch (HuntSnapshotTimeoutException) when (!token.IsCancellationRequested) { original = null; }
            if (original?.Session != frame.Session || original.Id != _engaged) original = null;
            corpsePosition = original?.CorpsePosition;
            dead = corpsePosition is not null;
            if (!dead) return await RecoverLostEngagementAsync(frame, original, token).ConfigureAwait(false);
        }
        if (dead)
        {
            var lootQueue = CurrentLoot;
            lootQueue.InterruptedTargets.Remove(_engaged);
            RecordConfirmedKill(_engaged,frame,corpsePosition);
            if (_engagedClearingAggressor) _clearedLowAggressor = _engaged;
            if (settings.EnableLoot) lootQueue.Enqueue(_engaged, corpsePosition);
            ResetEngagement();
            _returnAfterFight |= settings.ReturnHomeAfterCombat && settings.Mode == HuntMode.Stationary;
            return false;
        }

        if (frame.Target.BlockedByClaim)
        {
            AbandonClaimedTarget(_engaged);
            return false;
        }

        if (YieldSelectedTarget(frame))
        {
            learning?.End("nearby_player");
            ResetEngagement();
            return false;
        }

        if (supplementPressureSurvey && !combatReposition && frame.Target.Defending && game.CurrentPressure == null &&
            _clock.GetUtcNow() >= _nextPressureSurvey)
        {
            _nextPressureSurvey = _clock.GetUtcNow().AddMilliseconds(1250);
            var started = _clock.GetTimestamp();
            var updated = await game.ReadMonstersInSessionAsync(frame.Session,token).ConfigureAwait(false);
            logger.Info("hunt.pressure.survey", new Dictionary<string, object?>
            {
                ["elapsedMs"] = _clock.GetElapsedTime(started).TotalMilliseconds,
                ["publication"] = updated?.Publication,
                ["complete"] = updated is { Incomplete: false, Contacts.Count: 0 },
                ["units"] = updated?.Units.Count
            });
            if (updated?.Session != frame.Session) return PausePursuit();
        }
        if (_monsterAvoidance.CombatAvoidance && combatReposition && frame.Target.Defending && await TryRepositionAsync(frame, token).ConfigureAwait(false))
            return PausePursuit();

        if (await ShouldDefendAsync(frame, _engaged, token).ConfigureAwait(false))
        {
            learning?.End("defense_switch");
            ResetEngagement();
            return false;
        }

        if (!_engagedDefense && OutsideArea(frame))
        {
            learning?.End("outside_area");
            ResetEngagement();
            return false;
        }
        _engagedDefense |= frame.Target.Defending;
        var inRange = WithinAttackDistance(frame);
        var sight = inRange ? AttackLine(frame, token) : (AttackSight?)null;
        learning?.ObserveSight(inRange, sight switch { AttackSight.Clear => true, AttackSight.Blocked => false, _ => null });
        ObserveEngagementProgress(frame, sight);
        if (await TickCareAsync(frame, allowRecovery: false, token).ConfigureAwait(false)) return PausePursuit();
        if (await RecoverStalledEngagementAsync(frame, token).ConfigureAwait(false)) return false;
        if (!frame.Target.Eligible ||
            !_engagedDefense && !_engagedClearingAggressor && IsFreeHunt && !settings.FreeHunt.Allows(frame.PlayerLevel, frame.Target.Level)) return PausePursuit();

        if (frame.TargetDistance <= settings.AttackLimit && frame.Target.Position is { } aimed && !_engagedDefense && ShouldAvoidMonsters(frame))
        {
            var obstacles = await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false);
            if (obstacles is null) return PausePursuit();
            if (obstacles.CoversDanger(aimed))
            {
                learning?.End("unsafe_area");
                ResetEngagement();
                return false;
            }
            if (await TryLeaveDangerCircleAsync(frame, obstacles, token).ConfigureAwait(false)) return PausePursuit();
        }

        var combat = await game.ReadAsync(token).ConfigureAwait(false);
        if (combat.Session != frame.Session || combat.Target != _engaged) return PausePursuit();
        if (!_skills.CheckOpeningThrowLimit(combat)) inRange = false;
        learning?.RecordPublishedCombat(combat, _skills.CombatStyle);
        if (combat.BlockedByClaim)
        {
            AbandonClaimedTarget(_engaged);
            return false;
        }
        if (!combat.CanFight || frame.Target.Position is not { } position) return PausePursuit();
        if (await WaitForRogueRevealAsync(frame, combat, token).ConfigureAwait(false)) return true;
        if (_skills.HoldingControl(combat))
        {
            SetState(HuntState.Fight);
            return true;
        }
        if (_skills.FinishingThrowPending)
        {
            SetState(HuntState.Fight);
            await _skills.TickAsync(combat, token, allowedSpells: NoSpells, allowPriority: false).ConfigureAwait(false);
            return true;
        }
        if (CanWaitForPull && await WaitForIncomingAsync(frame,combat,sight,token).ConfigureAwait(false))
            return true;
        if (CanChain && await StartChainAsync(frame,combat,sight,token).ConfigureAwait(false)) return true;
        if (CanPack && await TryPackAsync(frame,combat,sight,token).ConfigureAwait(false)) return true;
        if (ConsiderPursuitThrow(frame, combat, inRange && sight == AttackSight.Clear))
        {
            await TryPursuitThrowAsync(frame, combat, position, token).ConfigureAwait(false);
            return true;
        }
        if (_skills.RogueMeleePhase(combat) && frame.TargetDistance > settings.MeleeReach)
        {
            if (_skills.HasPendingAction)
                await _skills.TickAsync(combat, token, allowedSpells: NoSpells, allowPriority: false).ConfigureAwait(false);
            else if (sight == AttackSight.Clear && combat.TargetDistance > 15 &&
                _chaseUtilities.Any(id => combat.ReadyKey(id) != null))
                await _skills.TickAsync(combat, token, allowedSpells: _chaseUtilities, allowOpening: false).ConfigureAwait(false);
            if (combat.CastingSpell != 0 || combat.ChannelSpell != 0 || sight == AttackSight.Unavailable)
                SetState(HuntState.Fight);
            else
            {
                var started = _clock.GetTimestamp();
                await FollowLockedTargetAsync(frame, position, (float)settings.MeleeReach, token).ConfigureAwait(false);
                learning?.ObserveChase(combat, (int)_clock.GetElapsedTime(started).TotalMilliseconds);
            }
            return true;
        }
        if (await TryStartMeleeAsync(combat, token).ConfigureAwait(false)) return true;
        var outOfArrows = sight is not (AttackSight.Blocked or AttackSight.Unavailable) &&
            !EnteredHunterMeleeRange(combat) &&
            await HunterHasNoArrowsAsync(frame, token).ConfigureAwait(false);
        if ((!inRange && !outOfArrows && combat.HunterRange != HunterRange.TooClose) ||
            (!outOfArrows && combat.HunterRange == HunterRange.TooFar) || sight is AttackSight.Blocked or AttackSight.Unavailable)
        {
            if (_skills.HasPendingAction)
                await _skills.TickAsync(combat, token, allowedSpells: NoSpells, allowPriority: false).ConfigureAwait(false);

            if (combat.CastingSpell != 0 || combat.ChannelSpell != 0 || sight == AttackSight.Unavailable)
                SetState(HuntState.Fight);
            else
                await FollowLockedTargetAsync(frame, position,
                        inRange && combat.HunterRange != HunterRange.TooFar && frame.TargetDistance > settings.AttackDistance
                        ? settings.AttackLimit : settings.AttackDistance, token)
                    .ConfigureAwait(false);
            return true;
        }

        if (!outOfArrows && combat.HunterRange == HunterRange.Pending) return true;
        if (outOfArrows || EnteredHunterMeleeRange(combat))
        {
            await ContinueHunterMeleeAsync(frame, combat, position,
                PathRecordingBuffer.Distance(frame.Position.Point, position), outOfArrows, token).ConfigureAwait(false);
            return true;
        }
        combat = RangedCombatFrame(combat);
        if (combat.Busy || combat.HasReadySkill || _skills.ReadyToStartAttack(combat) ||
            _skills.HasPendingAction || _skills.HasReadyOpening(combat))
        {
            SetState(HuntState.Fight);
            if (_hunterRangedSpells is null && !combat.Busy && !_skills.HasPendingAction)
            {
                var faced = await FaceLockedMonsterAsync(frame, position,
                    (current, _) => Task.FromResult(TryGetCombatTarget(current, combat, out var aim) &&
                        WithinAttackDistance(current) && RouteFollower.Distance(aim, position) < 3),
                    token).ConfigureAwait(false);
                if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
                if (faced != HuntMove.Arrived) return true;
            }
            Task<bool>? facing = null;
            if (navigation is not null && _skills.TryDirectApproach(frame, combat)) return true;
            var handled = await _skills.TickAsync(combat, token, beforeInput: cancellation => facing ??= _hunterRangedSpells is null
                ? ConfirmCastDistanceAsync(combat, cancellation)
                : ConfirmHunterFacingAsync(combat, melee: false, cancellation), beforeOpeningInput: cancellation =>
                _hunterRangedSpells is null && !_skills.OpeningThrowPending ? ConfirmCastDistanceAsync(combat, cancellation) :
                    ConfirmHunterFacingAsync(combat, melee: false, cancellation)).ConfigureAwait(false);
            if (handled) return true;
        }

        _skills.LogRangedUnavailable(combat);
        var approachRange = _skills.OpeningApproachRange(combat) ?? (combat.ShouldApproach ? combat.ApproachRange : null);
        if (approachRange is not { } range ||
            !_engagedDefense && !InsideHuntArea(frame, position)) return true;

        var approachObstacles = await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false);
        if (approachObstacles is null) return true;
        if (StraightShot || IsFreeHunt || approachObstacles.BlocksDanger(frame.Position.Point, position))
        {
            await FollowLockedTargetAsync(frame, position, range, token).ConfigureAwait(false);
            return true;
        }

        // Stop just inside the usable range to allow for position changes between reads.
        var reach = Math.Min(settings.AttackDistance, (decimal)(range - Math.Min(.5f, range * .1f)));
        var horizontal = RouteFollower.Distance(frame.Position.Point, position);
        var height = (double)(frame.Position.Point.Z - position.Z);
        if (horizontal * horizontal + height * height <= (double)(reach * reach)) return true;

        SetState(HuntState.Approach);
        var directAim = position;
        var straightGuard = GuardMovementAgainstMonsterGroups(frame, async (next, cancellation) =>
        {
            if (next.Target.Id != _engaged || YieldSelectedTarget(next) || !next.Target.Eligible || next.Target.Health == 0 ||
                next.Target.Position is not { } moving || RouteFollower.Distance(moving, position) >= 3) return false;
            if (await CheckRangedApproachAsync(next, frame.Session, cancellation).ConfigureAwait(false) is not null) return false;
            if (moving != directAim && (approachObstacles.Blocks(next.Position.Point, moving) ||
                !game.IsDirectMovementClear(next.Position, moving) || !_engagedDefense && !InsideHuntArea(next, moving))) return false;
            directAim = moving;
            return true;
        }, (next, observed) =>
        {
            approachObstacles = observed;
            return !observed.BlocksDanger(next.Position.Point, directAim);
        });
        var moved = await MoveAsync(frame, ChasePoint(frame, position, reach) with { MovingTarget = () => directAim },
            straightGuard, token).ConfigureAwait(false);
        logger.Info("hunt.combat.approach", new Dictionary<string, object?>
        {
            ["targetId"] = frame.Target.Id, ["distance"] = Math.Sqrt(horizontal * horizontal + height * height),
            ["skillRange"] = range, ["stopDistance"] = reach, ["result"] = moved.ToString()
        });
        return true;
    }

    private static readonly IReadOnlySet<uint> NoSpells = new HashSet<uint>();

    private async Task<bool> ConfirmCastDistanceAsync(SkillCombatFrame combat, CancellationToken token)
    {
        var frame = await game.ReadWorldAsync(token).ConfigureAwait(false);
        return TryGetCombatTarget(frame, combat, out _) && WithinAttackDistance(frame) &&
            await ConfirmAttackAvoidanceAsync(frame, combat, token).ConfigureAwait(false);
    }

    private bool InAvoidanceCombat(HuntWorld frame) =>
        frame.PlayerInCombat == true || frame.Target.Defending || _engagedDefense;

    private bool ShouldAvoidMonsters(HuntWorld frame) =>
        _monsterAvoidance.CombatAvoidance || !InAvoidanceCombat(frame);

    private bool PrioritizeDangerExit(HuntWorld frame) =>
        ShouldAvoidMonsters(frame) &&
        _maintenanceTrip is not { Phase: MaintenancePhase.Open or MaintenancePhase.Trade or MaintenancePhase.Close } &&
        (_recoveryState is not null || _maintenanceTrip is not { IsTraveling: true }) &&
        actions?.BreakActive != true && game is not IHuntPanels { ViewingBags: true };

    private async Task<bool> ConfirmAttackAvoidanceAsync(HuntWorld frame, SkillCombatFrame combat, CancellationToken token)
    {
        if (AttackLine(frame, token) != AttackSight.Clear) return false;
        var trial = learning?.PendingSequenceChange(combat) == true ? learning : null;
        var defending = trial is null && (_engagedDefense || frame.Target.Defending);
        if (defending && !PrioritizeDangerExit(frame)) return true;
        if (frame.Target.Position is not { } target) return false;

        var survey = await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
        if (trial is not null && !trial.ConfirmSequenceSafety(combat, frame, survey)) return false;
        if (survey?.Session != frame.Session) return false;
        var obstacles = MonsterObstacles(frame, survey.Units);
        if (PrioritizeDangerExit(frame) && obstacles.CoversDanger(frame.Position.Point)) return false;
        return OpeningStillSafe(frame, survey.Units, obstacles) &&
            (defending || !ShouldAvoidMonsters(frame) || !obstacles.CoversDanger(target));
    }

    private NearbyMonster? Nominate(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles)
    {
        var byDistance = nearby.Where(unit => IsSelectable(frame, unit) &&
                (frame.IsDefenseTarget(unit) || !obstacles.CoversDanger(unit.Position!.Value)))
            .OrderBy(unit => RouteFollower.Distance(frame.Position.Point, unit.Position!.Value) +
                (frame.IsDefenseTarget(unit) ? 0 : obstacles.PatrolPenalty(frame.Position.Point, unit.Position.Value))).ToArray();
        if (frame.LocalPets.Count > 0 && byDistance
            .Where(unit => !_excludedNames.Contains(unit.Name) && frame.PetCombatPriority(unit) > 0)
            .MaxBy(frame.PetCombatPriority) is { } petTarget)
            return petTarget;
        var name = MonsterSelection.OrderEligible(byDistance.Select(unit => unit.Name), _excludedNames,
            priorities).FirstOrDefault();
        return name is null ? null : byDistance.First(unit => MonsterSelection.Names.Equals(unit.Name, name));
    }

    private bool IsSelectable(HuntWorld frame, NearbyMonster unit, bool allowBelowLevel = false) =>
        !_confirmedDead.Contains(unit.Id) && unit.Position is { } position &&
        (frame.IsDefenseTarget(unit) ||
            (!unit.IsElite && MatchesHuntFilters(frame,unit,position,allowBelowLevel)));

    private bool StealthPatrol(HuntWorld frame) => frame.OtherPlayers.Any(player =>
        player.Key != frame.Session.Player && PathRecordingBuffer.Distance(frame.Position.Point, player.Value) <= settings.PlayerRadius);

    private async Task<bool> WaitForRogueRevealAsync(HuntWorld frame, SkillCombatFrame combat, CancellationToken token)
    {
        if (combat.Rogue is not { Stealthed: true })
        {
            if (combat.Rogue is not null && !combat.CombatPageBlocked) _nextRevealAttempt = default;
            return combat.Rogue is not null && combat.CombatPageBlocked;
        }
        if (frame.StealthKey is not { } key || _clock.GetUtcNow() < _nextRevealAttempt) return true;
        _nextRevealAttempt = _clock.GetUtcNow().AddSeconds(2);
        var sent = await game.ToggleStealthAsync(key, token).ConfigureAwait(false);
        if (_playersInRange) _revealedForCombat = true;
        logger.Info("hunt.stealth.reveal", new Dictionary<string, object?> { ["targetId"] = combat.Target, ["sent"] = sent });
        return true;
    }

    private async Task UpdateStealthAsync(HuntWorld frame, CancellationToken token)
    {
        if (settings.PlayerStrategy != NearbyPlayerStrategy.RogueStealth || frame.Life != HuntLife.Alive || frame.OnTaxi == true) return;
        var nearby = StealthPatrol(frame);
        if (nearby == _playersInRange) return;
        _playersInRange = nearby;
        if (!nearby && _revealedForCombat)
        {
            _revealedForCombat = false;
            return;
        }
        if (frame.StealthKey is not { } key)
        {
            if (nearby) logger.Warn("skill.status.binding_missing", new Dictionary<string, object?> { ["skillName"] = "潜行" });
            return;
        }
        var sent = await game.ToggleStealthAsync(key, token).ConfigureAwait(false);
        if (!nearby) _nextRevealAttempt = _clock.GetUtcNow().AddSeconds(2);
        logger.Info("hunt.stealth.toggle", new Dictionary<string, object?> { ["nearby"] = nearby, ["sent"] = sent });
    }

    private bool YieldSelectedTarget(HuntWorld frame) =>
        !frame.Target.Defending && frame.Target.Position is { } point &&
        NearOtherPlayer(frame, frame.Target.Id, point);

    private bool NearOtherPlayer(HuntWorld frame, Guid id, HuntRoutePoint point)
    {
        if (settings.PlayerStrategy is not (NearbyPlayerStrategy.AvoidCompetition or NearbyPlayerStrategy.RogueStealth) ||
            frame.IsPetAttacking(id) ||
            (id == _engaged && (_engagedDefense || frame.PlayerInCombat == true))) return false;
        if (settings.PlayerStrategy == NearbyPlayerStrategy.RogueStealth) return StealthPatrol(frame);
        var radius = settings.PlayerRadius;
        foreach (var (player, position) in frame.OtherPlayers)
        {
            if (player == frame.Session.Player || Math.Abs(position.Z - point.Z) > _monsterAvoidance.FloorTolerance) continue;
            var dx = position.X - point.X;
            var dy = position.Y - point.Y;
            if (dx * dx + dy * dy <= radius * radius) return true;
        }
        return false;
    }

    private bool MatchesHuntFilters(HuntWorld frame, NearbyMonster unit, HuntRoutePoint position, bool allowBelowLevel) =>
        !NearOtherPlayer(frame, unit.Id, position) &&
        !_skipped.ContainsKey(unit.Id) && (!unit.Tapped || settings.ContestMonster || frame.PetCombatPriority(unit) > 0) && InsideHuntArea(frame, position) &&
             (!IsFreeHunt || (allowBelowLevel || settings.FreeHunt.Allows(frame.PlayerLevel, unit.Level)) &&
              !_excludedNames.Contains(unit.Name) && !IsPassiveRabbit(frame, unit));

    private static bool IsPassiveRabbit(HuntWorld frame, NearbyMonster unit) =>
        !unit.Aggressive && frame.PetCombatPriority(unit) == 0 &&
        (MonsterSelection.Names.Equals(unit.Name, "兔子") || MonsterSelection.Names.Equals(unit.Name, "Rabbit"));

    private bool HasHigherCombatPriority(HuntWorld frame, NearbyMonster current, IReadOnlyList<NearbyMonster> units)
    {
        var priority = frame.CombatPriority(current);
        return units.Any(unit => unit.Id != _stalledAttacker && frame.CombatPriority(unit) > priority && IsSelectable(frame, unit) &&
            (frame.IsDefenseTarget(unit) || !_excludedNames.Contains(unit.Name)));
    }

    private bool InsideHuntArea(HuntWorld frame, HuntRoutePoint position) =>
        !Limited || _area?.Contains(frame.Position.MapId, position) == true;

    private async Task<bool> ReturnHomeAsync(HuntWorld frame, decimal reach, CancellationToken token,
        bool searchWhileMoving = false)
    {
        if (_home is not { } point) return false;
        if (IsAtNavigationPoint(frame.Position.Point, point, reach) && game.IsDirectMovementClear(frame.Position, point))
        {
            if (searchWhileMoving) progressMonitor?.WaitingForTargets();
            return false;
        }
        SetState(HuntState.ReturnHome);
        var keepMoving = searchWhileMoving ? HuntTravelMovementGuard() : DefenseMovementGuard();
        var moved = await MoveToPlannedPointAsync(frame, point, reach, keepMoving, token, useStairNavigation: true, navigationReach: settings.NavigationReach).ConfigureAwait(false);
        return moved != HuntMove.Blocked ||
            await TryRecoverNavigationAsync(frame, point, keepMoving, token).ConfigureAwait(false) != HuntMove.Blocked;
    }

    private GroundTrace? _travelTrace;

    private async Task<HuntMove> MoveAsync(HuntWorld frame, RouteExecutionRequest request,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token,
        Action<HuntRoutePoint>? onBlockedWaypoint = null, bool recoveryStep = false)
    {
        _blockedHeading = null;
        // A precise route with its own progress deadline can outlast a controller tick.
        var hasWalkingBudget = request.PreciseNavigation &&
            (request.RefreshRoute is null || request.PreciseProgressTimeout is not null);
        var deadline = hasWalkingBudget ? _stepDeadline : null;
        deadline?.CancelAfter(FixedRouteTimeout);
        bool IsCombatMovement() => _engaged != Guid.Empty && (State == HuntState.Approach || _shiftEvent?.Result=="moving" ||
            _formation?.Result=="moving");
        HuntMove result;
        var previousTrace = _travelTrace;
        var nextDangerScan = DateTimeOffset.MinValue;
        try
        {
            _travelTrace = IsFreeHunt && !Limited ? request.SmoothGround?.Open() : null;
            result = await game.MoveAsync(frame, request, KeepMovingWithCombatPriorityAsync, token)
                .ConfigureAwait(false);
        }
        catch (RouteWalkBlockedException error) when (!token.IsCancellationRequested)
        {
            _placeMemory?.Blocked();
            _blockedHeading = error.BlockedWaypoint ?? error.StalledHeading;
            if (error.BlockedWaypoint is { } waypoint) onBlockedWaypoint?.Invoke(waypoint);
            logger.Warn("hunt.navigation.blocked", new Dictionary<string, object?> { ["state"] = State, ["reason"] = error.Message });
            return HuntMove.Blocked;
        }
        finally
        {
            _travelTrace = previousTrace;
            deadline?.CancelAfter(StepTimeout);
        }
        if (result == HuntMove.Blocked) _placeMemory?.Blocked();
        if (result == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        return result;

        async Task<bool> KeepMovingWithCombatPriorityAsync(HuntWorld next, CancellationToken cancellation)
        {
            // Player positions are intentionally absent while escaping.
            if (!request.IsEscape) await UpdateStealthAsync(next, cancellation).ConfigureAwait(false);
            if (IsFreeHunt && next.Session == frame.Session && !recoveryStep)
            {
                if (_escape is not null && State is HuntState.TravelToStart or HuntState.Explore &&
                    PathRecordingBuffer.Distance(frame.Position.Point, next.Position.Point) >= 1)
                    ResetEscape("normal_walk_progress", next.Position.Point);
                RecordTrail(next);
            }
            if (next.Session == frame.Session && next.Life == frame.Life && !recoveryStep &&
                State is HuntState.TravelToStart or HuntState.ReturnHome or HuntState.Patrol or HuntState.Explore or
                    HuntState.ReachCorpse or HuntState.ReviveReturn or HuntState.TravelToMerchant or
                    HuntState.TravelToAuction or HuntState.TravelToCityBuff or HuntState.MaintenanceReturn)
            {
                _blocks.ObserveWalk(next.Position.Point);
            }
            if (_leavingDanger) return await keepMoving(next, cancellation).ConfigureAwait(false);
            if (escapeEnabled && IsFreeHunt && _retreat==null && IsCombatMovement() &&
                next.Session==frame.Session && next.Life==HuntLife.Alive &&
                game.CombatSurvey is { } paired && paired.Session==next.Session &&
                _race.Evaluate(next,paired,_clock.GetUtcNow(),targetClass,applyPressureModel?retreatModel:null,
                    CanApplySafeTime)?.Action=="leave")
                return false;
            if (_engagedDefense && IsCombatMovement() && PrioritizeDangerExit(next) && _clock.GetUtcNow() >= nextDangerScan)
            {
                nextDangerScan = _clock.GetUtcNow() + MovingScanInterval;
                var survey = await game.ReadMonstersInSessionAsync(frame.Session, cancellation).ConfigureAwait(false);
                if (next.Session != frame.Session || survey?.Session != frame.Session ||
                    MonsterObstacles(next, survey.Units).CoversDanger(next.Position.Point)) return false;
            }
            return (!IsCombatMovement() || !await ShouldDefendAsync(next, _engaged, cancellation).ConfigureAwait(false)) &&
                await keepMoving(next, cancellation).ConfigureAwait(false) &&
                (_retreat != null || _mendPetRules.Length == 0 && (!_hasCombatCare || !IsCombatMovement()) ||
                 !await ShouldPauseMovementForCareAsync(next, cancellation, onlyMendPet: !IsCombatMovement()).ConfigureAwait(false));
        }
    }

    private RouteExecutionRequest ChasePoint(HuntWorld frame, HuntRoutePoint target, decimal reach) =>
        SinglePoint(frame, target, reach) with
        {
            ChaseStartAngle = () => settings.ChaseStartAngle,
            CombatApproach = true,
            SmoothPursuit = settings.SmoothNavigation,
            CombatYawTolerance = (double)settings.CombatYawTolerance
        };

    private static RouteExecutionRequest SinglePoint(HuntWorld frame, HuntRoutePoint point, decimal distance) =>
        new(new() { MapId = frame.Position.MapId, Points = [point], Loop = false }, distance, FromStart: true);

    private void AbandonClaimedTarget(Guid target)
    {
        if (_engaged == target) learning?.End("claimed");
        logger.Info("hunt.combat.claim_lost", new Dictionary<string, object?> { ["targetId"] = target });
        Exclude(target);
    }

    private void Exclude(Guid target)
    {
        Skip(target);
        ResetEngagement();
    }

    private void RecordConfirmedKill(Guid target,HuntWorld frame,HuntRoutePoint? corpse)
    {
        _confirmedDead.Add(target);
        if (_lastCountedKill == target) return;
        if (corpse is { } point) _trailMemory?.Kill(frame,point,game.WorldGeneration,_clock.GetUtcNow());
        _lastCountedKill = target;
        _confirmedKills++;
        if (_scope is { } scope) learning?.Kill(scope, target);
        onKillConfirmed?.Invoke();
        logger.Info("hunt.kill.confirmed", new Dictionary<string, object?> { ["targetId"] = target });
    }

    private void ResetEngagement()
    {
        if (_chainPending!=null) EndChain("interrupted");
        _resumePull=null;
        FinishPull("interrupted");
        learning?.End();
        _startedAttack = null;
        _straightShotTarget = Guid.Empty;
        _selectingTarget = Guid.Empty;
        _initiatedTarget = _engaged = _nominated = Guid.Empty;
        _skills.CombatStyle = default;
        _reachedRangedStopDistance = false;
        _nominatedClearsFor = Guid.Empty;
        _openingRejected = false;
        _engagedClearingAggressor = false;
        _nominatedDefense = _engagedDefense = false;
        _holdExitUntil = default;
        _lastCombatSurvey = null;
        _lastCombatHazards = null;
        _nextUrgentDefenseScan = default;
        _selectedAt = null;
        _freeSelectAttempts = 0;
        _skills.Reset();
    }

    internal static string ActivityName(HuntState state) => state switch
    {
        HuntState.Acquire => "寻找怪物",
        HuntState.Patrol => "巡逻中",
        HuntState.Approach => "接近怪物",
        HuntState.Fight => "战斗中",
        HuntState.Loot => "拾取中",
        HuntState.ReturnHome => "返回中心",
        HuntState.ReleaseSpirit => "释放灵魂",
        HuntState.ReachCorpse => "跑尸中",
        HuntState.ReclaimCorpse => "复活中",
        HuntState.ReviveReturn => "复活返程",
        HuntState.TravelToStart => "前往挂机点",
        HuntState.Explore => "探索中",
        HuntState.SummonPet => "召唤宠物",
        HuntState.TravelToMerchant => "前往商人",
        HuntState.MerchantMaintenance => "商人整备",
        HuntState.MaintenanceReturn => "整备返程",
        HuntState.TravelToCityBuff => "前往主城飞行师",
        HuntState.WaitingForCityBuff => "等待主城双 Buff",
        HuntState.MaintenanceBlocked => "整备等待",
        HuntState.Care => "恢复中",
        HuntState.HearthstoneReturn => "炉石回城",
        HuntState.SpiritHealer => "灵魂医者",
        HuntState.TravelToAuction => "前往拍卖行",
        HuntState.AuctionMaintenance => "拍卖上架",
        HuntState.Resting => "休息中",
        HuntState.TravelToRest => "前往休息点",
        _ => "后台运行中"
    };

    private void SetState(HuntState state, string? activity = null)
    {
        reportActivity?.Invoke(activity ?? state switch
        {
            HuntState.Acquire when _nominated != Guid.Empty => "选择目标",
            HuntState.SummonPet when _petAttempt == PetAttempt.Revive => "复活宠物",
            _ => ActivityName(state)
        });
        if (State == state) return;
        learning?.Phase(state);
        if (state is HuntState.Approach or HuntState.Fight) _pointTaxi?.AbandonUnsubmittedPlan();
        var previous = State;
        State = state;
        var fields = new Dictionary<string, object?>
        {
            ["state"] = state.ToString(), ["previousState"] = previous.ToString(),
            ["stepId"] = _stepId, ["stage"] = _stepStage, ["targetId"] = _engaged
        };
        if (_escape is not null) fields["escapeId"] = _escape.Id;
        logger.Info("hunt.state", fields);
    }
}
