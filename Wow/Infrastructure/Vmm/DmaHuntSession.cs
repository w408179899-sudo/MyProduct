using System.Diagnostics;
using System.Drawing;
using System.Threading.Channels;
using Wow.Application.Hunting;
using Wow.Application.Input;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession(WowSkillSnapshotProvider snapshots, IKeyboardInput input,
    IInputStateReset reset,
    INavigationRadarStore? radarMaps = null, ObstacleSettings? obstacles = null, IAppLogger? logger = null,
    CameraTurnCalibration cameraCalibration = default, IProgress<RouteExecutionProgress>? movementProgress = null,
    PointMouseMovementMode pointMouseMovement = PointMouseMovementMode.Standard, HuntStallTracker? stall = null,
    MonsterAvoidanceSettings? monsterAvoidance = null, HuntActionEngine? actions = null,
    bool keepRightMouseDown = false, Action<string>? reportActivity = null,
    MonsterSnapSettings? monsterSnap = null, bool releaseRightInCombat = false, bool useMiddleMouse = false,
    bool includePlayers = false) :
    IHuntSession, ISkinningSession, IHuntMaintenanceSession, IHuntCareSession, IMaintenanceDirectory,
    IHuntEquipmentSession, IHuntBagExpansionSession, ISpiritHealerRecoverySession, IStatusSkillSession, ICityBuffSession, IHuntMovementReadiness,
    ITravelSurveySource
{
    private readonly MonsterSnapSettings? _snap = monsterSnap?.ForCombat;
    private readonly HandDrawnRadar _radar = new();
    private readonly RouteDragOptions _dragOptions = RouteDragOptions.ForCamera(cameraCalibration);
    private readonly RouteCameraInputState _cameraInput = new()
    {
        UseMiddleMouse = useMiddleMouse,
        KeepRightDown = !useMiddleMouse && keepRightMouseDown,
        AlwaysHoldRight = !useMiddleMouse && keepRightMouseDown && !releaseRightInCombat
    };
    private readonly bool _combatRightMode = !useMiddleMouse && keepRightMouseDown && releaseRightInCombat;
    private int _movementDepth;
    private Func<CancellationToken, ValueTask<(bool Pending, HuntMonsters? Survey)>>? _pollTravel;

    public async ValueTask<(bool Pending, HuntMonsters? Survey)> PollTravelSurveyAsync(HuntWorld frame, CancellationToken token)
    {
        if (_pollTravel is { } poll) return await poll(token).ConfigureAwait(false);
        return (false, await ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false));
    }
    private const int SafetyPollMs = 100;
    private SkillGameSession? _cameraSession;
    public long LastWorldVersion { get; private set; }
    public Guid WorldGeneration { get; private set; }
    internal HuntTrainingRecorder? Training { get; set; }
    internal HuntPressureMonitor? PressureMonitor { get; set; }
    public HuntMonsters? CombatSurvey { get; private set; }
    public CombatPressure? CurrentPressure { get; private set; }
    public ClearanceChoice? CaptureClearance(HuntWorld world,long survey,long observed,TargetChoice pick,Guid[] candidates)=>
        Training?.CaptureClearance(world,WorldGeneration,survey,observed,pick,candidates);
    public PackSignal? CurrentPack => Training?.CurrentPack;
    public ChainSignal? CurrentChain => Training?.CurrentChain;
    private CameraFeedbackBoundary? _cameraRetryAfter;
    private WalkingCastCheck? _walkingCast;
    private WowSnapshotStamp? _lootSubmitted;
    private DateTimeOffset _nextRadarFailureLog;
    private static TimeSpan Tap => InputTiming.Interaction();
    private static TimeSpan MouseHold => InputTiming.MouseHold();
    private static TimeSpan JumpHold => InputTiming.Jump();
    private readonly InputCadence _tabs = new(InputTiming.TabInterval);
    private readonly InputCadence _repeatTab = new(InputTiming.TabRetry);
    private (SkillGameSession Session, Guid Candidate)? _lastTab;
    private readonly InputCadence _panels = new(InputTiming.PanelInterval);

    private Task<Wow.Core.Common.OperationResult> PressPanelAsync(string key, CancellationToken token)
    {
        _panels.MarkPress();
        return input.PressKeyAsync(key, Tap, token);
    }

    // Escape keeps the normal combat evidence but has no player-competition decision.
    public async Task<HuntWorld> ReadSafetyWorldAsync(CancellationToken token) =>
        await ApplyWorldAsync(await snapshots.ReadHuntWorldPublicationAsync(token,
            movement: (_cameraSession, WorldGeneration)).ConfigureAwait(false), moving: false).ConfigureAwait(false);

    public async Task<HuntWorld> ReadServiceWorldAsync(CancellationToken token) =>
        await ApplyWorldAsync(await snapshots.ReadServiceWorldPublicationAsync(token).ConfigureAwait(false),
            moving: false).ConfigureAwait(false);

    public async Task<HuntWorld> ReadWorldAsync(CancellationToken token) =>
        await ApplyWorldAsync(await snapshots.ReadHuntWorldPublicationAsync(token, includePlayers,
            _movementDepth > 0 ? (_cameraSession, WorldGeneration) : null, reuseRecentPlayers: true).ConfigureAwait(false),
            moving: false).ConfigureAwait(false);

    private async Task<HuntWorld> ApplyWorldAsync(PublishedWowSnapshot<HuntWorld> publication, bool moving)
    {
        var world = publication.Value;
        if (_cameraRetryAfter is { } pending && pending.Stamp.Generation != publication.Stamp.Generation)
            _cameraRetryAfter = null;
        if (_cameraSession != world.Session)
        {
            await ReleaseCameraAsync().ConfigureAwait(false);
            _cameraSession = world.Session;
        }
        if (_combatRightMode)
        {
            _cameraInput.KeepRightDown = world.Life == HuntLife.Alive && world.PlayerInCombat == false;
            // A running turn or chase owns the button until RouteFollower exits, including nested skill checks.
            if (_movementDepth == 0 && !_cameraInput.KeepRightDown && _cameraInput.RightDown)
                await ReleaseCameraAsync().ConfigureAwait(false);
        }
        stall?.Progress.ObservePublication(false, publication.Stamp.Generation, publication.Stamp.Version);
        if (stall is not null) ObserveActionFeedback(publication, moving);
        WorldGeneration = publication.Stamp.Generation;
        LastWorldVersion = publication.Stamp.Version;
        CurrentPressure = null;
        CombatSurvey = null;
        try
        {
            var (survey,age) = snapshots.SurveyFor(publication);
            CombatSurvey = survey;
            var (care,careAge) = PressureMonitor == null ? (null,-1) : snapshots.CareFor(publication);
            CurrentPressure = PressureMonitor?.Observe(world,publication.Stamp.Generation,publication.Stamp.Version,
                survey,age,care,careAge);
            Training?.Observe(world, publication.Stamp.Generation, publication.Stamp.Version, moving,CurrentPressure,survey,age);
        }
        catch (Exception error)
        {
            Training = null;
            PressureMonitor = null;
            CurrentPressure = null;
            logger?.Warn("hunt.training.disabled", new Dictionary<string, object?> { ["errorType"] = error.GetType().Name });
        }
        return world;
    }
    public async Task<HuntMonsters> ReadMonstersAsync(CancellationToken token)
    {
        var publication = await snapshots.ReadHuntMonsterPublicationAsync(token, sharePlan: true).ConfigureAwait(false);
        stall?.Progress.ObservePublication(true, publication.Stamp.Generation, publication.Stamp.Version);
        Training?.Survey(publication.Value);
        return publication.Value;
    }
    public async Task<bool?> ReadReclaimButtonAsync(HuntWorld expected, CancellationToken token)
    {
        var ui = await snapshots.ReadRecoveryUiInSessionAsync(expected.Session, token).ConfigureAwait(false);
        return ui is not null && ui.Session == expected.Session ? ui.ReclaimCorpse is not null : null;
    }

    public async Task<HuntMonsters?> ReadMonstersInSessionAsync(SkillGameSession session, CancellationToken token)
    {
        var survey = await snapshots.ReadMonstersInSessionAsync(session, token).ConfigureAwait(false);
        Training?.Survey(survey);
        return survey;
    }
    public Task<HuntRevivalSurvey?> ReadRevivalSurveyAsync(SkillGameSession session, CancellationToken token) =>
        snapshots.ReadRevivalSurveyAsync(session, token);
    public Task<HuntCorpseApproach?> ReadCorpseApproachAsync(SkillGameSession session, Guid id, CancellationToken token) =>
        snapshots.ReadCorpseApproachAsync(session, id, token);

    public Task<HuntEngagement?> ReadEngagementAsync(SkillGameSession session, Guid id, CancellationToken token) =>
        snapshots.ReadEngagementAsync(session, id, token);

    public Task<HuntLoot> ReadLootAsync(Guid id, CancellationToken token) => snapshots.ReadLootAsync(id, token, forHunt: true);
    public async Task<HuntLoot?> ReadLootConfirmationAsync(Guid id, CancellationToken token)
    {
        if (_lootSubmitted is not { } submitted || submitted.Partition != id) return null;
        var current = await snapshots.ReadLootAfterAsync(id, submitted, token).ConfigureAwait(false);
        if (stall is not null) ObserveLootFeedback(current);
        return current;
    }
    public async Task<SkillCombatFrame> ReadAsync(CancellationToken token)
    {
        if (stall is null) return await snapshots.ReadHuntCombatAsync(token).ConfigureAwait(false);
        var publication = await snapshots.ReadHuntCombatPublicationAsync(token).ConfigureAwait(false);
        ObserveSkillFeedback(publication);
        return publication.Value;
    }

    public TimeSpan LastCastInputDuration => snapshots.LastCastInputDuration;
    public bool? LastCastAcknowledged { get; private set; }

    public async Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected, uint spellId, CancellationToken token,
        bool opening = false, bool melee = false, CombatPreferences style = default,
        Func<SkillCombatFrame, bool>? confirmCast = null)
    {
        if (spellId == 2764 && _movementDepth != 0) return null;
        bool acknowledged = false;
        var dispatched = await snapshots.TryCastWithFeedbackAsync(expected, spellId, publication =>
        {
            acknowledged = true;
            if (stall is not null) RecordSkillInput(publication, spellId);
        }, token, opening, melee, style, confirmCast, _walkingCast).ConfigureAwait(false);
        LastCastAcknowledged = dispatched is null ? null : acknowledged;
        return dispatched;
    }

    public Task<HuntCareSnapshot?> ReadCareForRulesAsync(SkillGameSession session, CareRule[] rules,
        CareRestSettings? rest, CancellationToken token) => snapshots.ReadCareForRulesAsync(session, rules, rest, token);

    public Task<HuntCareSnapshot> ReadCareAsync(CancellationToken token) => snapshots.ReadCareAsync(token, forHunt: true);

    public Task<CityBuffState?> ReadCityBuffsAsync(CancellationToken token) => snapshots.ReadCityBuffsAsync(token);

    public Task<StatusAuraFeedback?> ReadStatusFeedbackAsync(CancellationToken token) =>
        snapshots.ReadStatusFeedbackAsync(token);
    public Task<StatusSkillFrame?> ReadStatusAsync(CancellationToken token) => snapshots.ReadStatusForMaintenanceAsync(token);

    public Task<bool> TryStatusSkillAsync(StatusSkillFrame expected, StatusSkill skill, StatusSkillAction action, CancellationToken token) =>
        snapshots.TryStatusSkillAsync(expected, skill, action, token);

    public Task<bool> TryCarePostureAsync(HuntCareSnapshot expected, CareRestSettings rest, bool sit, CancellationToken token) =>
        snapshots.TryCarePostureAsync(expected, rest, sit, token);

    public Task<bool> TryCareActionAsync(HuntCareSnapshot expected, CareRule rule, CancellationToken token) =>
        rule.Action.UsesBagItem ? TryUseCareBagItemAsync(expected, rule, token) : snapshots.TryCareActionAsync(expected, rule, token);


    public async Task<bool> TryInputAsync(HuntWorld expected, HuntInput action, CancellationToken token, Guid petEnemy = default,
        Guid candidate = default, decimal? selectionReach = null, bool requireAttacker = false, ShotGuard? shotGuard = null,
        Action? onSelectionOutOfRange = null, Action? onMouseMiss = null, Action<HuntSelectionVeto>? onSelectionBlocked = null)
    {
        if (action is HuntInput.ReleaseSpirit or HuntInput.ReclaimCorpse)
            return await ClickResurrectionPopupAsync(expected, action, token).ConfigureAwait(false);
        if (action == HuntInput.SelectEnemy && _snap is { UseLeftClick: true })
            return await SelectWithMouseAsync(expected, candidate == Guid.Empty ? petEnemy : candidate, petEnemy,
                selectionReach, requireAttacker, _snap.Normalize(), shotGuard, onSelectionOutOfRange, onMouseMiss,
                onSelectionBlocked, token).ConfigureAwait(false);
        if (action == HuntInput.SelectEnemyTab && _snap?.Hybrid != true) return false;
        if (action is HuntInput.SelectEnemy or HuntInput.SelectEnemyTab)
        {
            var sameCandidate = candidate != Guid.Empty && _lastTab == (expected.Session, candidate);
            var retry = sameCandidate && !requireAttacker && petEnemy == Guid.Empty && !expected.Target.Defending;
            await (retry ? _repeatTab : _tabs).WaitAsync(token).ConfigureAwait(false);
        }
        return await snapshots.TryHuntInputAsync(expected, (now, cancellation) => action switch
        {
            HuntInput.SelectEnemyTab => DispatchHybridTabAsync(now, cancellation),
            HuntInput.SelectEnemy => DispatchEnemySelectionAsync(expected, now, petEnemy, candidate, cancellation),
            _ => Task.FromResult(false)
        }, token, action: action, selection: candidate, selectionReach: selectionReach,
            onDispatched: stall is null ? null : RecordSelection, requireAttacker: requireAttacker,
            tabShotGuard: shotGuard, onSelectionOutOfRange: onSelectionOutOfRange, onSelectionBlocked: onSelectionBlocked).ConfigureAwait(false);

        async Task<bool> DispatchHybridTabAsync(HuntWorld now, CancellationToken cancellation) =>
            now.OnTaxi != true &&
            await DispatchEnemySelectionAsync(expected, now, petEnemy, candidate, cancellation).ConfigureAwait(false);
    }

    private async Task<bool> DispatchEnemySelectionAsync(HuntWorld expected, HuntWorld now, Guid petEnemy, Guid candidate,
        CancellationToken token)
    {
        if (!CanSelect(expected, now, petEnemy, candidate, mouse: false)) return false;
        var started = Stopwatch.GetTimestamp();
        _tabs.MarkPress();
        var result = await input.PressKeyAsync(HuntWorld.SelectEnemyKey, InputTiming.Tab(), token).ConfigureAwait(false);
        _lastTab = (expected.Session, candidate);
        _repeatTab.MarkPress();
        snapshots.LogSelectionInput(expected, candidate, "keyboard", result.Success ? "acknowledged" : "failed",
            error: result.Error, inputDevice: input.GetType().Name, elapsedMs: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return result.Success;
    }

    private bool CanSelect(HuntWorld expected, HuntWorld now, Guid petEnemy, Guid candidate, bool mouse)
    {
        var blocked = now switch
        {
            { Life: not HuntLife.Alive } => "player_not_alive",
            _ when now.Target.Id != expected.Target.Id => "selected_target_changed",
            _ when petEnemy != Guid.Empty && !now.IsPetAttacking(petEnemy) => "pet_target_changed",
            _ => null
        };
        if (blocked is null) return true;
        snapshots.LogSelectionInput(expected, candidate, "preflight", "blocked", reason: blocked, mouse: mouse);
        return false;
    }

    public Task<bool> TryLootAsync(HuntLoot expected, HuntLootAction action, CancellationToken token, Func<HuntLoot, bool>? canInteract = null) =>
        snapshots.TryLootInputAsync(expected, action, async (now, submitted, trace, cancellation) =>
        {
            var step = action == HuntLootAction.StepAway;
            if (step)
            {
                if (!expected.CanStepAway || !now.CanStepAway) return trace.Block("step_not_allowed");
                if (now.Limit != expected.Limit) return trace.Block("limit_changed");
            }
            else
            {
                if (now.Corpse is not { } corpse) return trace.Block("corpse_missing");
                if (now.Busy) return trace.Block("busy");
                if (now.WindowOpen) return trace.Block("window_open");
                if (!now.CanDirectInteraction(action)) return trace.Block("interaction_target_changed");
                if (!now.CorpseWithinReach) return trace.Block("out_of_reach");
                if (canInteract?.Invoke(now) == false) return trace.Block("line_blocked");
                if (action == HuntLootAction.Loot ? !corpse.Lootable : corpse.Lootable || !corpse.Skinnable)
                    return trace.Block("corpse_flags_changed");
            }

            // Either key may reach the game even when its acknowledgement is lost.
            _lootSubmitted = submitted;
            trace.Device = input.GetType().Name;
            trace.SentAt = Stopwatch.GetTimestamp();
            var result = await input.PressKeyAsync(step ? "W" : HuntWorld.InteractionKey, step ? InputTiming.Step() : Tap, cancellation).ConfigureAwait(false);
            trace.Reply = result;
            if (!step && stall is not null)
                _lootFeedback = result.Success ? new(now.Session, now.Id, action, Stopwatch.GetTimestamp()) : null;
            return true;
        }, token);

    public async Task<bool> ToggleStealthAsync(string key, CancellationToken token) =>
        (await input.PressKeyAsync(key, Tap, token).ConfigureAwait(false)).Success;

    public Task<bool> TrySummonPetAsync(HuntWorld expected, string key, CancellationToken token) =>
        TryPetRecoveryInputAsync(expected, key, revive: false, token);

    public Task<bool> TryRevivePetAsync(HuntWorld expected, string key, CancellationToken token) =>
        TryPetRecoveryInputAsync(expected, key, revive: true, token);

    private async Task<bool> TryPetRecoveryInputAsync(HuntWorld expected, string key, bool revive,
        CancellationToken token)
    {
        bool CanDispatch(HuntWorld world) => revive
            ? world.CanRevivePet && world.PetKeys.Revive == key
            : world.CanSummonPet && world.PetKeys.Summon == key;
        if (string.IsNullOrWhiteSpace(key) || !CanDispatch(expected)) return false;
        await ReleaseCameraAsync().ConfigureAwait(false);
        return await snapshots.TryHuntInputAsync(expected, async (_, cancellation) =>
        {
            var result = await input.PressKeyAsync(key, InputTiming.Care(), cancellation).ConfigureAwait(false);
            if (!result.Success) logger?.Warn("hunt.pet.input_unacknowledged", new Dictionary<string, object?> { ["key"] = key });
            return true;
        }, token, CanDispatch, verifyPetLevel: true, verifyPetMana: revive).ConfigureAwait(false);
    }

    public async Task<bool> PrepareMovementPlanAsync(HuntWorld frame, CancellationToken token)
    {
        if (!await RetryMovementPanelsAsync(frame, token).ConfigureAwait(false)) return false;
        if (_cameraRetryAfter is not { } prior) return true;
        // Replanning cannot recover a stalled camera. Only probe after local retries failed.
        // Retain the boundary until the first post-recovery walking pose is also fresh.
        return await snapshots.ReadHuntCameraAsync(frame.Session, prior, SafetyPollMs, token)
            .ConfigureAwait(false) is not null;
    }

    public async Task<HuntMove> MoveAsync(HuntWorld expected, RouteExecutionRequest request,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token)
        => await RunMovementAsync("move", expected, keepMoving, async (follower, cancellation) =>
        {
            if (!request.PreciseNavigation && expected.Life == HuntLife.Alive && radarMaps is not null)
            {
                try
                {
                    var settings = obstacles ?? new();
                    var map = BuiltInRadarWalls.Merge(radarMaps.Load(expected.Position.MapId), settings.Enabled);
                    var prepared = _radar.Prepare(expected.Position, request, map, BuiltInRadarWalls.Settings(settings), cancellation);
                    if (prepared is null)
                    {
                        LogRadarFailure(expected.Position.MapId, "no_detour");
                        return HuntMove.Blocked;
                    }
                    var detoured = prepared.Route.Points.Count > request.Route.Points.Count;
                    if (detoured)
                        logger?.Info("hunt.navigation.radar_detour", new Dictionary<string, object?>
                        {
                            ["mapId"] = expected.Position.MapId, ["waypointCount"] = prepared.Route.Points.Count
                        });
                    request = detoured ? prepared with { ShowOnRadar = true } : prepared;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    LogRadarFailure(expected.Position.MapId, error.Message);
                    return HuntMove.Blocked;
                }
            }
            if (stall is not null)
            {
                var prior = request.WaypointChanged;
                request = request with { WaypointChanged = (points, index) =>
                {
                    stall.Progress.Waypoint(points[index]);
                    prior?.Invoke(points, index);
                } };
            }
            if (request.ShowOnRadar)
                await snapshots.ExecuteRadarRouteAsync(expected, request, follower.ExecuteAsync, cancellation).ConfigureAwait(false);
            else
                await follower.ExecuteAsync(request, cancellation).ConfigureAwait(false);
            return HuntMove.Arrived;
        }, token, request.CombatYawTolerance, request.IsEscape).ConfigureAwait(false);

    public bool IsDirectMovementClear(RoutePosition position, HuntRoutePoint target)
    {
        if (radarMaps is null) return true;
        var settings = obstacles ?? new();
        try { return HandDrawnRadar.IsDirect(position.Point, target,
            BuiltInRadarWalls.Merge(radarMaps.Load(position.MapId), settings.Enabled), BuiltInRadarWalls.Settings(settings)); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LogRadarFailure(position.MapId, error.Message);
            return false;
        }
    }

    private void LogRadarFailure(uint mapId, string reason)
    {
        var now = DateTimeOffset.UtcNow;
        if (now < _nextRadarFailureLog) return;
        _nextRadarFailureLog = now.AddSeconds(3);
        logger?.Warn("hunt.navigation.radar_blocked", new Dictionary<string, object?> { ["mapId"] = mapId, ["reason"] = reason });
    }

    public Task<HuntMove> FaceAsync(HuntWorld expected, HuntRoutePoint target,
        Func<HuntWorld, CancellationToken, Task<bool>> keepFacing, CancellationToken token, bool precise = false,
        double? combatYawTolerance = null, Func<HuntRoutePoint>? currentAim = null) =>
        RunMovementAsync("face", expected, keepFacing,
            async (follower, cancellation) => await follower.FaceAsync(target, cancellation, precise, combatYawTolerance, currentAim).ConfigureAwait(false)
                ? HuntMove.Arrived : HuntMove.Interrupted, token);

    private async Task<HuntMove> RunMovementAsync(string action, HuntWorld expected, Func<HuntWorld, CancellationToken, Task<bool>> keepMoving,
        Func<RouteFollower, CancellationToken, Task<HuntMove>> move, CancellationToken token, double? walkingTolerance = null,
        bool escaping = false)
    {
        var trackPlayers = includePlayers && !escaping;
        if (!snapshots.CanStartMovement ||
            !await ClearActionPanelsAsync(expected.Session, token, action).ConfigureAwait(false))
            return HuntMove.Interrupted;
        RouteFollower? follower = null;
        CameraFeedbackBoundary? lastPose = null;
        RouteFollowPose? lastPosition = null;
        var world = expected;
        var checkedRightDown = false;
        var initialized = false;
        var checkedForward = false;
        var generation = WorldGeneration;
        var phase = 0;
        using var refresh = new SemaphoreSlim(0, 1);
        var checks = Channel.CreateBounded<(int Phase, PublishedWowSnapshot<HuntWorld> World)>(new BoundedChannelOptions(1)
            { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
        using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var movement = CancellationTokenSource.CreateLinkedTokenSource(token);
        var interrupted = new TaskCompletionSource<HuntMove>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task players = Task.CompletedTask;
        Task safety = Task.CompletedTask;
        Task<PublishedWowSnapshot<HuntMonsters>?>? survey = null;
        var previousPoll = _pollTravel;
        long scanStarted = 0;
        long deliveredAtVersion = -1;
        HuntMonsters? delivered = null;
        _pollTravel = PollAsync;
        var previousCast = _walkingCast;
        _walkingCast = null;
        ResetMovementFeedback();
        _movementDepth++;
        try
        {
            safety = MonitorSafetyAsync(monitoring.Token);
            follower = new RouteFollower(ReadMovementPoseAsync, input, movementProgress, dragOptions: _dragOptions,
                cameraInput: _cameraInput, logger: logger, onCameraInput: RecordCameraInput,
                onRouteTurn: stall is null ? null : ObserveRouteTurn,
                randomJump: actions is not null && expected.Life == HuntLife.Alive ? JumpAsync : null, actions: actions,
                readTurnFeedback: ReadTurnFeedbackAsync, checkSafety: CheckDuringInputAsync);
            var result = await move(follower, movement.Token).ConfigureAwait(false);
            movement.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && interrupted.Task.IsCompletedSuccessfully)
        {
            await ReleaseCameraAsync().ConfigureAwait(false);
            return await interrupted.Task.ConfigureAwait(false);
        }
        catch (CameraFeedbackTimeoutException)
        {
            // Keep the boundary across route replans and right-button resets.
            _cameraRetryAfter = lastPose ?? _cameraRetryAfter;
            await ReleaseCameraAsync().ConfigureAwait(false);
            return HuntMove.Interrupted;
        }
        catch (RouteHazardException)
        {
            await ReleaseCameraAsync().ConfigureAwait(false);
            logger?.Info("hunt.navigation.hazard_interrupted");
            return HuntMove.Interrupted;
        }
        catch (RouteGuardStoppedException)
        {
            return HuntMove.Interrupted;
        }
        catch (MoveStopped stop)
        {
            if (stop.ReleaseCamera) await ReleaseCameraAsync().ConfigureAwait(false);
            return stop.Result;
        }
        catch (Exception error)
        {
            try { await ReleaseCameraAsync().ConfigureAwait(false); }
            catch (Exception releaseError)
            {
                throw new HuntInputReleaseException("转向中断，且未能确认鼠标右键已释放。",
                    new AggregateException(error, releaseError));
            }
            if (error is RouteWalkBlockedException && _movementEvidence > TimeSpan.Zero)
                ObserveStall(_movementEvidence, progressed: false);
            throw;
        }
        finally
        {
            _pollTravel = previousPoll;
            _movementDepth--;
            _walkingCast = previousCast;
            stall?.Progress.EndRoute();
            ResetMovementFeedback();
            monitoring.Cancel();
            if (survey is not null)
                await ((Task)survey).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try { await Task.WhenAll(safety, players).ConfigureAwait(false); }
            catch (OperationCanceledException) when (monitoring.IsCancellationRequested) { }
        }

        async ValueTask<(bool Pending, HuntMonsters? Survey)> PollAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // One scan per walk at a time. Never advance the obstacle version on a pending scan.
            if (deliveredAtVersion == LastWorldVersion) return (false, delivered);
            if (scanStarted == 0 && snapshots.DepartureSurvey(expected.Session, generation, LastWorldVersion) is { } seed)
            {
                scanStarted = seed.At;
                deliveredAtVersion = LastWorldVersion;
                delivered = seed.Publication.Value;
                return (false, delivered);
            }
            if (survey is null)
            {
                if (scanStarted != 0 && Stopwatch.GetElapsedTime(scanStarted) < HuntController.MovingScanInterval)
                    return (true, null);
                scanStarted = Stopwatch.GetTimestamp();
                survey = snapshots.ReadTravelSurveyAsync(expected.Session, monitoring.Token);
            }
            // A planned walk keeps its current obstacles until a new survey is published.
            // World, pose and session checks still run independently on every movement cycle.
            if (!survey.IsCompleted) return (true, null);
            var completed = survey;
            survey = null;
            PublishedWowSnapshot<HuntMonsters>? result;
            try { result = await completed.ConfigureAwait(false); }
            catch (HuntSnapshotTimeoutException error) when (error.Channel == "hunt.monsters" &&
                !ct.IsCancellationRequested && !monitoring.IsCancellationRequested)
            {
                return (true, null);
            }
            if (result is null || result.Stamp.Generation != generation || result.Value.Session != expected.Session)
                return (false, null);
            deliveredAtVersion = LastWorldVersion;
            delivered = result.Value;
            stall?.Progress.ObservePublication(true, result.Stamp.Generation, result.Stamp.Version);
            Training?.Survey(result.Value);
            return (false, result.Value);
        }

        async Task JumpAsync(HuntRoutePoint target, double reach, CancellationToken cancellation)
        {
            if (follower is not { HasForwardInput: true }) return;
            if (await snapshots.TryHuntInputAsync(expected, async (world, ct) =>
                world.OnTaxi != true && RouteFollower.Distance(world.Position.Point, target) >= reach + 16 &&
                (await input.PressKeyAsync("Space", JumpHold, ct).ConfigureAwait(false)).Success, cancellation).ConfigureAwait(false))
                logger?.Info("hunt.navigation.random_jump_sent");
        }

        async Task MonitorSafetyAsync(CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    var sampledPhase = Volatile.Read(ref phase);
                    var publication = await snapshots.ReadHuntWorldPublicationAsync(ct, trackPlayers, (expected.Session, generation))
                        .ConfigureAwait(false);
                    var next = publication.Value;
                    if (generation == Guid.Empty) generation = publication.Stamp.Generation;
                    if (next.Session != expected.Session || generation != publication.Stamp.Generation || next.Life != expected.Life)
                    {
                        var died = next.Session.Player == expected.Session.Player &&
                            next.Session.ProcessId == expected.Session.ProcessId && next.Session.Module == expected.Session.Module &&
                            expected.Life == HuntLife.Alive && next.Life != HuntLife.Alive;
                        interrupted.TrySetResult(died ? HuntMove.Died : HuntMove.Interrupted);
                        movement.Cancel();
                        return;
                    }
                    checks.Writer.TryWrite((sampledPhase, publication));
                    await refresh.WaitAsync(SafetyPollMs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch
            {
                movement.Cancel();
                throw;
            }
            finally { checks.Writer.TryComplete(); }
        }

        // Death and identity changes cancel the follower directly. The route guard
        // mutates waypoints, so consume its input serially even within a long drag.
        ValueTask CheckDuringInputAsync(CancellationToken cancellation) =>
            CheckSafetyAsync(false, cancellation);

        async ValueTask CheckSafetyAsync(bool walking, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var transition = _cameraInput.RightDown && !checkedRightDown || walking && !checkedForward;
            var required = !initialized || transition;
            checkedForward = walking || checkedForward && follower is { HasForwardInput: true };
            checkedRightDown = _cameraInput.RightDown;
            if (transition && initialized)
            {
                // Never authorize the first drag or walking cast with a pre-input sample.
                Interlocked.Increment(ref phase);
                if (refresh.CurrentCount == 0) refresh.Release();
            }
            PublishedWowSnapshot<HuntWorld> publication;
            do
            {
                if (!checks.Reader.TryRead(out var sample))
                {
                    if (!required) return;
                    if (!await checks.Reader.WaitToReadAsync(cancellation).ConfigureAwait(false))
                        cancellation.ThrowIfCancellationRequested();
                    continue;
                }
                if (sample.Phase != phase || WorldGeneration == sample.World.Stamp.Generation &&
                    sample.World.Stamp.Version < LastWorldVersion) continue;
                publication = sample.World;
                break;
            } while (true);
            if (!initialized && trackPlayers && expected.Life == HuntLife.Alive)
                players = snapshots.RefreshMovementPlayersAsync(expected.Session, monitoring.Token);
            initialized = true;
            world = await ApplyWorldAsync(publication, walking).ConfigureAwait(false);
            var frame = world;
            if (walking && lastPosition is not null && lastPose is { } boundary && walkingTolerance is { } tolerance)
            {
                frame = world with { ForwardYaw = lastPosition.Camera.Yaw };
                _walkingCast = new(boundary, tolerance);
            }
            try
            {
                if (!await keepMoving(frame, cancellation).ConfigureAwait(false))
                {
                    if (_cameraInput.AlwaysHoldRight && frame.Life == HuntLife.Alive &&
                        frame.OnTaxi != true && !cancellation.IsCancellationRequested)
                        throw new RouteGuardStoppedException();
                    throw new MoveStopped(HuntMove.Interrupted, releaseCamera: !walking);
                }
            }
            finally { _walkingCast = null; }
        }

        // A stalled pose or camera must not prevent a completed safety check from stopping movement.
        async Task<T> ReadGuardedAsync<T>(Func<CancellationToken, Task<T>> sample, bool walking, CancellationToken cancellation)
        {
            if (!walking || !initialized) await CheckSafetyAsync(false, cancellation).ConfigureAwait(false);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var pending = sample(read.Token);
            try
            {
                while (!pending.IsCompleted)
                {
                    var ready = checks.Reader.WaitToReadAsync(read.Token).AsTask();
                    if (await Task.WhenAny(pending, ready).ConfigureAwait(false) == pending) break;
                    if (!await ready.ConfigureAwait(false)) cancellation.ThrowIfCancellationRequested();
                    // Let an in-flight pose supply the heading for this guard. Never wait
                    // on a stuck pose or attach a pre-turn direction to a newer world.
                    if (walking && !pending.IsCompleted)
                        await Task.WhenAny(pending, Task.Delay(20, read.Token)).ConfigureAwait(false);
                    if (!pending.IsCompleted) await CheckSafetyAsync(false, cancellation).ConfigureAwait(false);
                }
                return await pending.ConfigureAwait(false);
            }
            finally
            {
                read.Cancel();
                if (!pending.IsCompleted)
                    await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        async Task<RouteFollowPose> ReadTurnFeedbackAsync(CancellationToken cancellation)
        {
            if (lastPosition is null || lastPose is not { } prior)
                return await ReadMovementPoseAsync(cancellation).ConfigureAwait(false);
            var (camera, stamp) = await ReadGuardedAsync(ct => snapshots.ReadHuntCameraAsync(expected.Session, prior,
                _dragOptions.AngleChangeTimeoutMs, ct), false, cancellation).ConfigureAwait(false)
                ?? throw new CameraFeedbackTimeoutException();
            lastPose = new(stamp, camera.CapturedAt);
            lastPosition = lastPosition with { Camera = camera };
            ObserveCameraFeedback(world, camera, stamp, false);
            await CheckSafetyAsync(false, cancellation).ConfigureAwait(false);
            return lastPosition;
        }

        async Task<RouteFollowPose> ReadMovementPoseAsync(CancellationToken cancellation)
        {
            var walking = follower is { HasForwardInput: true };
            var feedback = _cameraRetryAfter ?? (_cameraFeedback is { } sent
                ? new CameraFeedbackBoundary(sent.Boundary, sent.Camera.CapturedAt) : (CameraFeedbackBoundary?)null);
            var (scope, pose, stamp) = await ReadGuardedAsync(ct => snapshots.ReadHuntPosePublicationAsync(
                feedback, _dragOptions.AngleChangeTimeoutMs, ct), walking, cancellation).ConfigureAwait(false)
                ?? throw new CameraFeedbackTimeoutException();
            lastPose = new(stamp, pose.Camera.CapturedAt);
            _cameraRetryAfter = null;
            if (scope != expected.Session || stamp.Generation != generation)
            {
                await ReleaseCameraAsync().ConfigureAwait(false);
                throw new MoveStopped(HuntMove.Interrupted);
            }
            if (pose.IsDead && expected.Life == HuntLife.Alive) throw new MoveStopped(HuntMove.Died);
            lastPosition = expected.Life == HuntLife.Ghost ? pose with { IsDead = false } : pose;
            ObserveCameraFeedback(world, pose.Camera, stamp, walking);
            await CheckSafetyAsync(walking && follower is { HasForwardInput: true }, cancellation).ConfigureAwait(false);
            // Ghost movement is allowed only while the official world state matches the original ghost.
            return lastPosition;
        }
    }

    public async Task ReleaseAsync(CancellationToken token)
    {
        if (!(await reset.ReleaseAllAsync(token).ConfigureAwait(false)).Success)
            throw new HuntInputReleaseException("挂机无法释放键鼠输入。");
        _cameraInput.Clear();
    }

    private async Task ReleaseCameraAsync()
    {
        if (_cameraInput.RightDown)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            if (!(await input.MouseUpAsync(InputMouseButton.Right, timeout.Token).ConfigureAwait(false)).Success)
                await ReleaseAsync(timeout.Token).ConfigureAwait(false);
        }
        _cameraInput.Clear();
    }

    private async Task<bool> ClickResurrectionPopupAsync(HuntWorld expected, HuntInput action, CancellationToken token,
        HuntSpiritHealer? healer = null)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        if (!CanClick(expected)) return false;
        var ui = await ReadUiAsync(token).ConfigureAwait(false);
        if (ui?.Session != expected.Session || ui.Button(action) is not { } target) return false;
        await ReleaseCameraAsync().ConfigureAwait(false);
        var center = new Point(target.Bounds.X + target.Bounds.Width / 2, target.Bounds.Y + target.Bounds.Height / 2);
        var mover = new FeedbackMouseMover(input, async cancellation =>
        {
            var current = await ReadUiAsync(cancellation).ConfigureAwait(false);
            if (current?.Session != expected.Session || current.Button(action) != target)
                throw new RecoveryButtonChanged();
            return current.Cursor;
        }, movementMode: pointMouseMovement, logger: logger, context: "recovery");
        try
        {
            await mover.MoveAsync(center, token, arrivalTolerance: 3, targetSize: target.Bounds.Size).ConfigureAwait(false);
        }
        catch (MouseMovementTimeoutException error)
        {
            logger?.Warn("hunt.recovery.cursor_timeout", new Dictionary<string, object?> { ["reason"] = error.Message });
            return false;
        }
        catch (RecoveryButtonChanged) { return false; }
        return await snapshots.TryRecoveryClickAsync(expected, action, target, async (world, cancellation) =>
        {
            if (!CanClick(world)) return false;
            try
            {
                var down = await input.MouseDownAsync(InputMouseButton.Left, cancellation).ConfigureAwait(false);
                if (!down.Success)
                {
                    if (action == HuntInput.ReleaseSpirit) return false;
                    logger?.Warn("hunt.revive.input_unacknowledged");
                    return true;
                }
                await Task.Delay(MouseHold, cancellation).ConfigureAwait(false);
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (!(await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                    await ReleaseAsync(release.Token).ConfigureAwait(false);
            }
            return true;
        }, token, healer, monsterAvoidance).ConfigureAwait(false);

        async Task<HuntRecoveryUi?> ReadUiAsync(CancellationToken cancellation) => healer is not null
            ? await snapshots.TryReadSpiritHealerUiAsync(expected.Session, cancellation).ConfigureAwait(false)
            : await snapshots.ReadRecoveryUiAsync(cancellation, forHunt: true).ConfigureAwait(false);

        bool CanClick(HuntWorld world) => action switch
        {
            HuntInput.ReleaseSpirit => world.Life == HuntLife.Dead,
            HuntInput.ConfirmSpiritHealer or HuntInput.AcceptSpiritHealerWarning or HuntInput.SelectSpiritHealerOption =>
                healer?.InReach(world) == true,
            _ => world.MatchesGhostCorpse(expected) &&
                PathRecordingBuffer.Distance(world.Position.Point, expected.Position.Point) <= .85
        };
    }

    private sealed class RecoveryButtonChanged : Exception;

    private sealed class MoveStopped(HuntMove result, bool releaseCamera = true) : Exception
    {
        public bool ReleaseCamera { get; } = releaseCamera;
        internal HuntMove Result { get; } = result;
    }
}
