using Wow.Application.Hunting;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Diagnostics;
using Wow.Core.Input;
using Wow.Core.Localization;
using Wow.Core.Paths;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower(
    Func<CancellationToken, Task<RouteFollowPose>> read,
    IKeyboardInput input,
    IProgress<RouteExecutionProgress>? progress = null,
    TimeProvider? clock = null,
    RouteDragOptions? dragOptions = null,
    RouteCameraInputState? cameraInput = null,
    IAppLogger? logger = null, Action? onCameraInput = null, Action? onRouteTurn = null,
    Func<HuntRoutePoint, double, CancellationToken, Task>? randomJump = null, HuntActionEngine? actions = null,
    Func<CancellationToken, Task<RouteFollowPose>>? readTurnFeedback = null,
    Func<CancellationToken, ValueTask>? checkSafety = null)
{
    private TimeSpan PollInterval => TimeSpan.FromMilliseconds(_drag.PathPollMs);
    private static readonly TimeSpan StuckTime = TimeSpan.FromMilliseconds(2500);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private volatile bool _forward;
    private int _movingDragX;
    internal bool HasForwardInput => _forward && (_cameraInput.UseMiddleMouse || _cameraInput.RightDown);

    public async Task ExecuteAsync(RouteExecutionRequest request, CancellationToken token)
    {
        var recoveryFailed = false;
        var points = request.Route.Points.ToArray();
        if (points.Length == 0 || request.ReachDistance <= 0)
            throw new ArgumentException("请先录制路径点并设置有效的到点距离。", nameof(request));
        var refreshRoute = request.RefreshRoute;
        var activeWalk = request;
        var retreating = false;
        long? waitingSince = null;
        // Combat owns the target and its replans. A replacement can change both the mesh
        // and the movement type, including a return to straight pursuit with no mesh.
        var pursuit = request.SmoothPursuit && request.FromStart && !request.Route.Loop;
        // Only an active pre-lock approach supplies both route updates and a direct
        // chase angle. Keep locked combat, facing, loot and ordinary navigation separate.
        var approach = pursuit && refreshRoute is not null && request.ChaseStartAngle is not null && _drag.PrecisionTurning;
        SmoothSteering? Steering(RouteExecutionRequest walk) =>
            walk is { PreciseNavigation: true, FromStart: true, Route.Loop: false, SmoothGround: { } ground } &&
                (walk.JumpWaypoints.Count == 0 || ground.PreciseLegs is { } preciseLegs && walk.JumpWaypoints.All(preciseLegs.Contains)) &&
                (pursuit || request is { MovingTarget: null, RefreshRoute: null, ChaseStartAngle: null })
                ? new SmoothSteering(ground, logger, pursuit) : null;
        var groundSteering = Steering(request);
        using var brake = new ForwardBrake(this);
        long? lastReadStarted = null;
        SmoothDetour? Detour() => !pursuit && groundSteering is not null && request.MovementObstacles is not null &&
            request.SmoothGround is { AllowReplan: true } resident
            ? new SmoothDetour(resident, logger, token) : null;
        var detour=Detour();
        if (pursuit) logger?.Info("route.smooth.pursuit", new Dictionary<string, object?>
        {
            ["ground"] = groundSteering is not null, ["updates"] = refreshRoute is not null,
            ["tracking"] = request.MovingTarget is not null, ["prediction"] = request.PursuitHeading is not null
        });
        Exception? failure = null;
        try
        {
            var pose = await read(token).ConfigureAwait(false);
            var map = request.Route.MapId ?? pose.Position.MapId;
            ValidatePose(pose, map);
            groundSteering?.Center(pose.Position.Point, points, activeWalk);
            var index = request.FromStart ? 0 :
                Enumerable.Range(0, points.Length).MinBy(candidate => Distance(pose.Position.Point, points[candidate]));
            request.WaypointChanged?.Invoke(points, index);
            var direction = 1;
            var loop = request.Route.Loop && points.Length > 1;
            var precise = request.PreciseNavigation;
            var forwardProgressTimeout = precise ? request.PreciseProgressTimeout ?? StuckTime : StuckTime;
            var waypointAdvanceTimeout = request.PreciseProgressTimeout ?? TimeSpan.FromSeconds(7);
            // A continuous W press has one physical progress deadline even if moving
            // obstacles repeatedly replace the current waypoint or change its index.
            var progressPoint = pose.Position.Point;
            var lastProgress = _clock.GetTimestamp();
            var lastJump = lastProgress;
            long? randomJumpAt = null;
            HuntRoutePoint[]? local = null;
            var triedLocal = false;
            while (true)
            {
                var target = local?[0] ?? points[index];
                // A door connects disconnected polygons. Keep the trace up to the entrance
                // and resume it from the observed position after the precise crossing.
                var crossing = groundSteering is not null && activeWalk.DoorExits.Contains(index);
                var entrance = groundSteering is not null && activeWalk.DoorExits.Contains(index + 1);
                var resumeGround = crossing && !entrance && index + 1 < points.Length &&
                    index + 1 >= activeWalk.SmoothGround?.FirstSmoothLeg;
                var steering = crossing || index < activeWalk.SmoothGround?.FirstSmoothLeg ||
                    activeWalk.SmoothGround?.PreciseLegs?.Contains(index) == true ? null : groundSteering;
                var cornerReach = index == points.Length - 1 ? null : activeWalk.CornerReachOverride?.Invoke(index);
                var checkHeight = precise && (steering is not null || cornerReach.HasValue || activeWalk.IsOrdinaryPlannedCorner?.Invoke(index) != true);
                var reach = (double)(index == points.Length - 1 ? activeWalk.ReachDistance :
                    cornerReach ?? activeWalk.CornerReachDistance ?? request.ReachDistance);
                // A short path can end on its departure correction. The wider arrival
                // radius must not let us stop before taking the step onto the floor.
                var correcting = index == 0 && activeWalk.StartCorrection == target;
                var extended = false;
                if (correcting && points.Length == 1 && activeWalk.CornerReachOverride?.Invoke(index) is { } correctionReach)
                    reach = Math.Min(reach, (double)correctionReach);
                var bestDistance = Distance(pose.Position.Point, target);
                var jumps = local is null && randomJump is not null && !activeWalk.JumpWaypoints.Contains(index)
                    ? actions?.StartSegment(bestDistance - reach, token) : null;
                var lastAdvance = _clock.GetTimestamp();
                if ((!pursuit && steering is null) || !_forward)
                {
                    progressPoint = pose.Position.Point;
                    lastJump = lastProgress = lastAdvance;
                }
                var jumpsWithoutProgress = 0;
                var turnBatches = 0;
                var turnResets = 0;
                var movingRetry = false;
                RouteCamera? movingBaseline = null;
                var pendingX = 0;
                var pausesWithoutProgress = 0;
                HuntRoutePoint? previousForwardPoint = null;
                var crossedDuringAdjustment = false;
                var finalPoint = local is null && !loop && index == points.Length - 1;
                if (local is not null) reach = .35;
                var restartLeg = false;
                if (steering is not null && !finalPoint && !cornerReach.HasValue)
                    reach = Math.Min(.72, reach);
                var jumpPending = activeWalk.JumpWaypoints.Contains(index);
                if (jumpPending) await StopForwardAsync(token).ConfigureAwait(false);
                var continuedFlight=false;
                CoordinateRoute? replacement;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    ValidatePose(pose, map);
                    var current = pose.Position.Point;
                    // A near-goal plan can contain several tiny funnel vertices inside the
                    // interaction radius. Do not turn back to them once the actual goal is met.
                    if (request.UpdateFlight==null && !pursuit && steering is not null && !retreating && !finalPoint &&
                        Reached(current, points[^1], Distance(current, points[^1]), (double)request.ReachDistance, true) &&
                        Enumerable.Range(index, points.Length - 1 - index).All(i =>
                            activeWalk.IsOrdinaryPlannedCorner?.Invoke(i) == true &&
                            activeWalk.CornerReachOverride?.Invoke(i) is null) &&
                        steering.Connects(activeWalk, current, points[^1]))
                    {
                        await StopForwardAsync(token, "route_end").ConfigureAwait(false);
                        pose = await ConfirmNavigationStopAsync(pose, map, token).ConfigureAwait(false);
                        if (!steering.Connects(activeWalk, pose.Position.Point, points[^1]))
                            throw Blocked("arrival_disconnected", "停稳后未能确认通往终点的地面。", lastAdvance);
                        request.WaypointChanged?.Invoke(points, points.Length - 1);
                        progress?.Report(new(points.Length, points.Length, Distance(pose.Position.Point, points[^1]), pose.Position));
                        return;
                    }
                    if (request.MovingTarget?.Invoke() is { } latest && latest != target)
                    {
                        // Measure the player's progress independently of the target's movement.
                        bestDistance += Distance(current, latest) - Distance(current, target);
                        target = latest;
                        points[index] = target;
                        request.WaypointChanged?.Invoke(points, index);
                        crossedDuringAdjustment = false;
                        previousForwardPoint = null;
                    }
                    if (steering is not null && request.TakeAvoidance?.Invoke(pose.Position) is { } urgent)
                    {
                        var extending = retreating && urgent.TemporaryRetreat;
                        if (_forward && !extending && (urgent.TemporaryRetreat || request.MovementObstacles!().Clearance(current) < 3))
                        {
                            steering.Stopped();
                            await StopForwardAsync(token, "hazard_brake").ConfigureAwait(false);
                        }
                        logger?.Info("route.smooth.immediate", new Dictionary<string, object?>
                        {
                            ["mapId"] = map, ["length"] = urgent.Length, ["count"] = urgent.Waypoints.Count,
                            ["waypoint"] = index + 1, ["held"] = _forward, ["retreat"] = urgent.TemporaryRetreat,
                            ["resume"] = retreating && !urgent.TemporaryRetreat,
                            ["targetX"] = urgent.Waypoints[0].X, ["targetY"] = urgent.Waypoints[0].Y
                        });
                        detour?.Invalidate();
                        replacement = urgent;
                        break;
                    }
                    if (!retreating && detour is not null && detour.Update(pose.Position, points, index,
                            request.PlanningObstacles?.Invoke() ?? request.MovementObstacles!()) is { } repaired)
                    {
                        replacement = repaired;
                        break;
                    }
                    var distance = Distance(current, target);
                    // The normal door radius can end inside the off-mesh gap. Finish
                    // the mapped crossing before handing the next leg to the mesh.
                    if (resumeGround && distance <= reach && !groundSteering!.Connects(activeWalk, current, target))
                        reach = Math.Min(reach, .15);
                    if (local is null && steering is not null && !entrance && !finalPoint && _forward && reach > .42 && distance <= reach &&
                        !steering.CanLeaveCorner(activeWalk, current, points[index + 1]))
                        reach = .42;
                    var approachStart = approach && !_forward && steering is not null && !jumpPending &&
                        activeWalk.CornerReachOverride?.Invoke(index) is null;
                    var escapeStart = activeWalk is { EscapeTurn: true, EscapeArcClear: not null, DoorExits.Count: 0,
                        StartCorrection: null, JumpWaypoints.Count: 0 } && _drag.PrecisionTurning &&
                        !_forward && steering is not null && !jumpPending && !retreating &&
                        activeWalk.CornerReachOverride?.Invoke(index) is null;
                    var motion = steering?.Evaluate(pose, activeWalk, local ?? points, local is null ? index : 0,
                        _forward, reach, local is null && (approachStart || escapeStart));
                    var reached = Reached(current, target, distance, reach, checkHeight) ||
                        motion is { Advance: true } ||
                        precise && (crossedDuringAdjustment ||
                            previousForwardPoint is { } from && CrossedArrivalRadius(from, current, target, reach, checkHeight));
                    if (!retreating && !correcting && !jumpPending && !entrance && !crossing &&
                        (finalPoint && reached || _forward && steering!=null && motion is not {Mode:"blocked" or "brake"}) &&
                        request.UpdateFlight?.Invoke(pose.Position,finalPoint && reached) is { } extension)
                    {
                        // Keep the same physical W press and forward progress deadline.
                        detour?.Dispose();
                        steering?.Report("flight_extended");
                        request=extension with {WaypointChanged=request.WaypointChanged};
                        activeWalk=request;
                        groundSteering=Steering(request);
                        detour=Detour();
                        points=request.Route.Points.ToArray();
                        groundSteering?.Center(current,points,request);
                        index=0;
                        request.WaypointChanged?.Invoke(points,index);
                        replacement=null;
                        continuedFlight=true;
                        break;
                    }
                    replacement = refreshRoute?.Invoke(pose.Position, finalPoint && reached, token);
                    if (replacement is not null) break;
                    if (reached)
                    {
                        if (local is not null)
                        {
                            steering!.Stopped();
                            await StopForwardAsync(token, "local_step").ConfigureAwait(false);
                            pose = await ConfirmNavigationStopAsync(pose, map, token).ConfigureAwait(false);
                            local = null;
                            restartLeg = true;
                            break;
                        }
                        if (correcting)
                        {
                            steering?.Stopped();
                            await StopForwardAsync(token, "start_correction").ConfigureAwait(false);
                            pose = await ConfirmNavigationStopAsync(pose, map, token).ConfigureAwait(false);
                            current = pose.Position.Point;
                            distance = Distance(current, target);
                            // The first projected stand can still be on top of an unmapped object.
                            // Extend once along the same checked leg and require a new stopped pose.
                            if (!extended && !finalPoint && distance <= .85 && current.Z - target.Z is > .69m and <= 1.25m &&
                                steering?.NextStand(activeWalk, current, points[index + 1]) is { } stand)
                            {
                                extended = true;
                                previousForwardPoint = null;
                                crossedDuringAdjustment = false;
                                points[index] = target = stand;
                                bestDistance = Distance(current, stand);
                                lastAdvance = _clock.GetTimestamp();
                                logger?.Info("route.start_correction_extended", new Dictionary<string, object?>
                                    { ["mapId"] = map, ["x"] = stand.X, ["y"] = stand.Y, ["z"] = stand.Z });
                                continue;
                            }
                            if (distance > .85 || Math.Abs(current.Z - target.Z) > .69m)
                                throw Blocked("start_correction_unconfirmed", "起点纠偏后未确认落脚位置，已停止移动。", lastAdvance);
                            logger?.Info("route.start_corrected", new Dictionary<string, object?>
                                { ["mapId"] = map, ["x"] = current.X, ["y"] = current.Y, ["z"] = current.Z });
                        }
                        if (steering is not null && finalPoint && !steering.Connects(activeWalk, current, target))
                            throw Blocked("arrival_disconnected", "当前位置与终点之间没有确认可行的地面。", lastAdvance);
                        if (steering is not null && !entrance && !finalPoint && motion is not { Advance: true } &&
                            distance > .2 && !steering.CanLeaveCorner(activeWalk, current, points[index + 1]))
                        {
                            // The tolerance circle begins before the entrance to a narrow turn.
                            // Observe the actual stop before deciding whether another step is needed.
                            if (_forward)
                            {
                                steering.Stopped();
                                await StopForwardAsync(token, "corner_entry").ConfigureAwait(false);
                                previousForwardPoint = null;
                                await Delay(StopSampleInterval, token).ConfigureAwait(false);
                                pose = await read(token).ConfigureAwait(false);
                            }
                            else reach = Math.Min(reach, .2);
                            continue;
                        }
                        if (retreating && finalPoint)
                        {
                            await StopForwardAsync(token, "refuge").ConfigureAwait(false);
                            waitingSince ??= _clock.GetTimestamp();
                            if (_clock.GetElapsedTime(waitingSince.Value) >= TimeSpan.FromSeconds(6))
                                throw new RouteHazardException();
                            // Continue the normal session, combat and monster guards while
                            // stationary. A temporary destination can never report arrival.
                            await Delay(PollInterval, token).ConfigureAwait(false);
                            pose = await read(token).ConfigureAwait(false);
                            continue;
                        }
                        if (entrance || crossing)
                        {
                            await StopForwardAsync(token, crossing ? "door_exit" : "door_entry").ConfigureAwait(false);
                            groundSteering!.Stopped();
                            if (resumeGround)
                            {
                                pose = await read(token).ConfigureAwait(false);
                                ValidatePose(pose, map);
                                if (!groundSteering.Connects(activeWalk, pose.Position.Point, target))
                                    throw Blocked("door_exit_disconnected", UiText.Get("前方未找到连续可通行的地面，已停止移动。"), lastAdvance);
                            }
                        }
                        else if (refreshRoute is null && steering is null || finalPoint)
                            await StopForwardAsync(token, refreshRoute is null && steering is null ? null : "route_end").ConfigureAwait(false);
                        if (precise && finalPoint && refreshRoute is null && !correcting)
                        {
                            pose = await ConfirmNavigationStopAsync(pose, map, token).ConfigureAwait(false);
                            if (steering is not null && !steering.Connects(activeWalk, pose.Position.Point, target))
                                throw Blocked("arrival_disconnected", "停稳后未能确认通往终点的地面。", lastAdvance);
                        }
                        progress?.Report(new(index + 1, points.Length, Distance(pose.Position.Point, target), pose.Position));
                        break;
                    }
                    if (motion is { Mode: "blocked" })
                        throw new RouteHazardException();
                    // The first missing ground sample can be airborne even without a scripted jump.
                    // Do not plan a correction from a moving pose.
                    var jumping = randomJumpAt is { } jumpAt && _clock.GetElapsedTime(jumpAt) < TimeSpan.FromSeconds(1);
                    if ((jumping || _forward) && motion is { Mode: "brake" or "unconfirmed" })
                    {
                        randomJumpAt = null;
                        steering!.Stopped();
                        await StopForwardAsync(token, jumping ? "jump_landing" : "ground_check").ConfigureAwait(false);
                        previousForwardPoint = null;
                        var landing = await ObserveStopAsync(pose, map, token, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        pose = landing.Pose;
                        if (!landing.Settled) throw Blocked("landing_unconfirmed", "未确认落脚位置，已停止移动。", lastAdvance);
                        if (jumping || motion is { Mode: "brake" } || Distance(current, pose.Position.Point) > .12 ||
                            Math.Abs(current.Z - pose.Position.Point.Z) > .25m) continue;
                    }
                    if (motion is { Mode: "unconfirmed" })
                    {
                        if (TryLocalStep(false)) break;
                        throw Blocked("no_safe_step", UiText.Get("前方未找到连续可通行的地面，已停止移动。"), lastAdvance);
                    }
                    if (precise)
                    {
                        if (distance <= reach && _clock.GetElapsedTime(lastAdvance) >= StuckTime)
                            throw Blocked("waypoint_height", "角色与航点高度不符，寻路已停止。", lastAdvance);
                        if (distance < bestDistance - 0.15)
                        {
                            bestDistance = distance;
                            lastAdvance = _clock.GetTimestamp();
                        }
                        if (_clock.GetElapsedTime(lastAdvance) >= waypointAdvanceTimeout)
                        {
                            if (await RecoverStallAsync().ConfigureAwait(false)) break;
                            throw Blocked("waypoint_not_approached", "角色无法继续向航点前进，寻路已停止。", lastAdvance);
                        }
                        if (distance <= reach)
                        {
                            if (_forward) steering?.Stopped();
                            await StopForwardAsync(token, refreshRoute is null && steering is null ? null : "waypoint_height").ConfigureAwait(false);
                            previousForwardPoint = null;
                            await Delay(PollInterval, token).ConfigureAwait(false);
                            pose = await read(token).ConfigureAwait(false);
                            continue;
                        }
                    }

                    var errors = AngleErrors(pose, target);
                    var combatTurn = request.CombatApproach && _drag.PrecisionTurning && !jumpPending && !retreating;
                    var chaseAngle = _drag.PrecisionTurning && finalPoint && !jumpPending
                        ? request.ChaseStartAngle?.Invoke() : null;
                    var startAngle = chaseAngle ?? 0;
                    // A large turn stops for a new surface and arc check. Only rolling_start
                    // can actually take a step with residual yaw (turn_start is over 18°).
                    if (escapeStart && motion is { Mode: "turn_start" or "rolling_start" }) startAngle = 12;
                    if (approachStart)
                    {
                        // The user's direct-chase setting remains the upper bound (zero
                        // keeps precision alignment). Planned links have no chase angle.
                        if (motion is not { Mode: "rolling_start" }) startAngle = Math.Min(startAngle, 1);
                        else if (chaseAngle is null)
                            startAngle = SmoothSteering.ApproachStartAngle;
                    }
                    var restartAngle = Math.Max(startAngle, _drag.RestartYawThreshold);
                    var restart = _forward && (motion is { Mode: "brake" } ||
                        motion is not { Mode: "follow" or "detour" or "narrow" or "edge" or "approach" } &&
                        Math.Abs(errors.Yaw) > restartAngle);
                    if (restart)
                    {
                        steering?.Stopped();
                        await StopForwardAsync(token, steering is not null ? "precision_turn" : refreshRoute is null ? null : "turn").ConfigureAwait(false);
                        previousForwardPoint = null;
                    }
                    var wasMoving = _forward;
                    try
                    {
                        if (!_forward)
                        {
                            var quickTurn = (approachStart || escapeStart && request.UpdateFlight!=null) && motion is { Mode: "turn_start" or "rolling_start" } &&
                                chaseAngle != 0 && Math.Abs(errors.Yaw) > Math.Max(1, startAngle);
                            var turnInPlace = quickTurn || retreating && Math.Abs(errors.Yaw) > 2.5;
                            var align = !retreating && (startAngle > 0 ? Math.Abs(errors.Yaw) > startAngle : restart || Math.Abs(errors.Yaw) > _drag.PathYawTolerance);
                            var capture = !_cameraInput.RightDown;
                            if (!_cameraInput.UseMiddleMouse || turnInPlace || align)
                                await EnsureRightMouseDownAsync(token).ConfigureAwait(false);
                            if (quickTurn && capture)
                            {
                                // Let the game acquire the drag and recheck the target before
                                // sending a large turn on a newly pressed right button.
                                await DelayMs(combatTurn ? 50 : 95, token).ConfigureAwait(false);
                                pose = await ReadTurnStartAsync(map, token).ConfigureAwait(false);
                                continue;
                            }
                            if (turnInPlace)
                            {
                                // A precision turn can take longer than a moving pack takes
                                // to close the gap. Recheck the published pose after each batch.
                                if (turnBatches >= 8)
                                {
                                    await ResetWalkTurnAsync("batch_limit", 1).ConfigureAwait(false);
                                    continue;
                                }
                                turnBatches++;
                                var turnStarted = _clock.GetTimestamp();
                                var before = pose.Camera;
                                var pitch = quickTurn && Math.Abs(errors.Pitch) > _drag.PitchTolerance
                                    ? Math.Clamp(errors.Pitch, -30, 30) : 0;
                                await SteerAsync(Math.Clamp(errors.Yaw, -75, 75), token, pitch).ConfigureAwait(false);
                                await DelayMs(42, token).ConfigureAwait(false);
                                double observed;
                                try { pose = await ReadQuickTurnFeedbackAsync(before, map, token).ConfigureAwait(false); }
                                finally
                                {
                                    // Count a dispatched batch exactly once even if confirmation failed.
                                    var fresh = pose.Camera.CapturedAt > before.CapturedAt;
                                    observed = ShortestYaw(pose.Camera.Yaw - before.Yaw);
                                    logger?.Info(quickTurn ? "route.smooth.approach_turn" : "route.smooth.escape_turn", new Dictionary<string, object?>
                                    {
                                        ["pass"] = turnBatches, ["requestedYaw"] = errors.Yaw, ["observedYaw"] = fresh ? observed : null,
                                        ["requestedPitch"] = pitch, ["observedPitch"] = fresh ? pose.Camera.PitchDown - before.PitchDown : null,
                                        ["elapsedMs"] = _clock.GetElapsedTime(turnStarted).TotalMilliseconds, ["fresh"] = fresh
                                    });
                                }
                                lastAdvance += _clock.GetTimestamp() - turnStarted;
                                if (Math.Abs(observed) < .2 || observed * errors.Yaw < 0)
                                {
                                    await ResetWalkTurnAsync(quickTurn && approachStart ? "approach_no_response" : "escape_turn", 1)
                                        .ConfigureAwait(false);
                                    continue;
                                }
                                onRouteTurn?.Invoke();
                                continue;
                            }
                            if (align)
                            {
                                var tolerance = Math.Min(_drag.TurnYawTolerance, _drag.PathYawTolerance);
                                var turnStarted = _clock.GetTimestamp();
                                var turn = await TraceTurnAsync("route", target,
                                    () => AlignAsync(target, map, tolerance, fixedMove: restart, token, startAngle: startAngle,
                                        pace: combatTurn ? TurnPace.Combat : activeWalk.EscapeTurn ? TurnPace.Escape : TurnPace.Normal,
                                        capture: capture,
                                        currentAim: combatTurn ? request.MovingTarget : null), result => result.Aligned)
                                    .ConfigureAwait(false);
                                // Stationary turns are not time spent walking, even when the turn fails.
                                lastAdvance += _clock.GetTimestamp() - turnStarted;
                                pose = turn.Pose;
                                if (!turn.Aligned)
                                {
                                    await ResetWalkTurnAsync("outside_tolerance", combatTurn || activeWalk.EscapeTurn ? 1 : 2)
                                        .ConfigureAwait(false);
                                    continue;
                                }
                                // Stationary alignment can receive a new hazard or replacement path.
                                // Revalidate that pose before committing to a forward step.
                                if (steering is not null ||
                                    combatTurn && (refreshRoute != null || request.MovingTarget?.Invoke() is { } updated && updated != target))
                                    continue;
                            }
                            var remaining = Distance(pose.Position.Point, target);
                            if (remaining <= reach)
                                continue;
                            if (_cameraInput.UseMiddleMouse && _cameraInput.RightDown)
                                await ReleaseRightAsync(token).ConfigureAwait(false);
                            await CheckSafetyAsync(token).ConfigureAwait(false);
                            movingBaseline = null;
                            turnBatches = 0;
                            if (!movingRetry) turnResets = 0;
                            _forward = true;
                            lastReadStarted = null;
                            if (_cameraInput.UseMiddleMouse)
                                Check(await input.MouseDownAsync(InputMouseButton.Middle, token).ConfigureAwait(false), "按下鼠标中键");
                            else
                                Check(await input.KeyDownAsync("W", token).ConfigureAwait(false), "按下 W");
                            if (jumpPending)
                            {
                                Check(await input.PressKeyAsync("Space", InputTiming.Jump(), token).ConfigureAwait(false), "按下空格");
                                jumpPending = false;
                            }
                            if (refreshRoute is not null || steering is not null || crossing) logger?.Info("route.forward.down");
                            progressPoint = pose.Position.Point;
                            lastJump = lastProgress = _clock.GetTimestamp();
                            jumpsWithoutProgress = 0;
                        }
                        else
                        {
                            if (movingBaseline is not null && pose.Camera.CapturedAt > movingBaseline.CapturedAt)
                            {
                                var delta = ShortestYaw(pose.Camera.Yaw - movingBaseline.Yaw);
                                // A single published frame can precede the mouse report.
                                if (Math.Abs(delta) >= .2 && delta * pendingX < 0)
                                {
                                    movingBaseline = null;
                                    movingRetry = false;
                                    turnResets = 0;
                                }
                                else if (Math.Abs(pendingX) > 8 &&
                                    (pose.Camera.CapturedAt - movingBaseline.CapturedAt).TotalMilliseconds >= 80)
                                {
                                    await ResetWalkTurnAsync("moving_no_response", 1, preserveHold: _cameraInput.AlwaysHoldRight).ConfigureAwait(false);
                                    continue;
                                }
                            }
                            var beforeAdjustment = pose.Camera;
                            _movingDragX = 0;
                            if (pursuit && steering is null && finalPoint && points.Length == 1 &&
                                activeWalk.JumpWaypoints.Count == 0 && (request.ChaseStartAngle is null || chaseAngle.HasValue || request.MovingTarget is not null))
                            {
                                // Keep the real attack/interaction point as the only arrival reference.
                                var yaw = request.PursuitHeading?.Invoke(pose.Position.CapturedAt) is { } lead && distance > 5
                                    ? AngleErrors(pose, lead).Yaw : errors.Yaw;
                                if (Math.Abs(yaw) > Math.Min(1, request.CombatYawTolerance) && distance > reach)
                                    await SteerAsync(Math.Clamp(yaw * .82, -21, 21), token).ConfigureAwait(false);
                                await AdjustMovingPitchAsync(errors.Pitch, token).ConfigureAwait(false);
                            }
                            else if (steering is not null && motion is { } control)
                            {
                                // Issue one bounded relative step, then recompute on the next published pose.
                                // Never wait for a full stationary alignment while W is held.
                                if (Math.Abs(control.Turn) > .75 && distance > Math.Min(1.1, reach + .25))
                                {
                                    var step = Math.Clamp(control.Turn * .82, -21, 21);
                                    await SteerAsync(step, token).ConfigureAwait(false);
                                    steering.Corrected();
                                }
                                await AdjustMovingPitchAsync(errors.Pitch, token).ConfigureAwait(false);
                            }
                            else if (chaseAngle.HasValue || distance > _drag.DisableMovingAdjustmentDistance)
                            {
                                var movingTolerance = chaseAngle.HasValue ? request.CombatYawTolerance : _drag.MovingYawTolerance;
                                if (combatTurn) movingTolerance = Math.Min(movingTolerance, 4);
                                var adjusting = _clock.GetTimestamp();
                                try
                                {
                                    (pose, crossedDuringAdjustment) = await TraceTurnAsync("moving", target,
                                        () => AdjustWhileMovingAsync(pose, target, reach, map, precise, checkHeight, restartAngle,
                                            movingTolerance, token, combatTurn ? request.MovingTarget : null), _ => true, pose)
                                        .ConfigureAwait(false);
                                }
                                catch (CameraFeedbackTimeoutException) when (CanRetryFeedback)
                                {
                                    await PauseForFeedbackAsync(adjusting).ConfigureAwait(false);
                                    continue;
                                }
                                if (combatTurn && request.MovingTarget?.Invoke() is { } movedAim && movedAim != target) continue;
                                current = pose.Position.Point;
                                var remaining = Distance(current, target);
                                if (crossedDuringAdjustment || remaining <= reach ||
                                    Math.Abs(AngleErrors(pose, target).Yaw) > restartAngle) continue;
                            }
                            else
                            {
                                await AdjustMovingPitchAsync(errors.Pitch, token).ConfigureAwait(false);
                            }
                            if (_movingDragX != 0)
                            {
                                if (movingBaseline is null || Math.Sign(_movingDragX) != Math.Sign(pendingX))
                                {
                                    movingBaseline = beforeAdjustment;
                                    pendingX = 0;
                                }
                                pendingX += _movingDragX;
                            }
                            else
                            {
                                movingBaseline = null;
                                movingRetry = false;
                                turnResets = 0;
                            }
                        }
                    }
                    catch (CameraMoveFailedException) when (turnResets == 0)
                    {
                        await ResetWalkTurnAsync("move_failed", 1).ConfigureAwait(false);
                        continue;
                    }
                    if (wasMoving && _forward)
                    {
                        var now = _clock.GetTimestamp();
                        if (Distance(current, progressPoint) >= 0.5)
                        {
                            pausesWithoutProgress = 0;
                            progressPoint = current;
                            lastProgress = now;
                            jumpsWithoutProgress = 0;
                            if (jumps is not null && (steering is null ||
                                    motion is { Mode: "follow", Clearance: >= 1 } && distance > 8) &&
                                Math.Abs(AngleErrors(pose, target).Yaw) <= _drag.MovingYawTolerance &&
                                jumps.Take(Distance(current, target) - reach, _clock.GetElapsedTime(lastJump, now)))
                            {
                                await randomJump!(target, reach, token).ConfigureAwait(false);
                                randomJumpAt = now;
                                lastJump = now;
                            }
                        }
                        if (_clock.GetElapsedTime(lastProgress, now) >= forwardProgressTimeout &&
                            _clock.GetElapsedTime(lastJump, now) >= forwardProgressTimeout)
                        {
                            if (precise && await RecoverStallAsync().ConfigureAwait(false)) break;
                            if (precise) throw Blocked("no_forward_progress", "角色停止前进，寻路已停止。", lastProgress);
                            if (jumpsWithoutProgress == 2)
                                throw Blocked("jump_recovery_exhausted", "跳跃脱困两次后角色仍未前进，路径已停止。", lastProgress);
                            lastJump = now;
                            Check(await input.PressKeyAsync("Space", InputTiming.Jump(), token).ConfigureAwait(false), "按下空格");
                            jumpsWithoutProgress++;
                        }
                    }
                    previousForwardPoint = precise && _forward ? pose.Position.Point : null;
                    var window = steering?.ForwardWindow(pose) ?? 500;
                    var poll = window < 180 || steering is not null && motion is { } sample && Math.Abs(sample.Turn) > 2
                        ? TimeSpan.FromMilliseconds(Math.Min(22, _drag.PathPollMs)) : PollInterval;
                    if (_forward && (pursuit || steering is not null && (window < 500 || request.TakeAvoidance is not null)))
                    {
                        var beforeRead = _clock.GetTimestamp();
                        // Survey and camera feedback may finish well after the position was
                        // captured. Do not give that time back to a narrow approach.
                        var age = window < 500 && lastReadStarted is { } prior
                            ? Math.Clamp((_clock.GetUtcNow() - pose.Position.CapturedAt).TotalMilliseconds,
                                0, _clock.GetElapsedTime(prior, beforeRead).TotalMilliseconds) : 0;
                        lastReadStarted = beforeRead;
                        try { pose = await ReadGuardedWalkAsync(token, poll, brake, window, (int)age).ConfigureAwait(false); }
                        catch (CameraFeedbackTimeoutException) when (CanRetryFeedback)
                        {
                            // ReadGuardedWalkAsync has disarmed the brake and joined any key-up.
                            await PauseForFeedbackAsync(beforeRead).ConfigureAwait(false);
                            continue;
                        }
                        if (!_forward)
                        {
                            // Discard the late result and any pre-brake background route.
                            // Re-evaluate the next published position only after a new scan.
                            detour?.Invalidate();
                            previousForwardPoint = null;
                            steering?.Stopped();
                            if (window < 500 && _clock.GetElapsedTime(beforeRead) < TimeSpan.FromMilliseconds(500))
                            {
                                // A terrain brake may occur while a normal read is in flight.
                                // Reassess the corner from the stationary position, not that late pose.
                                await Delay(StopSampleInterval, token).ConfigureAwait(false);
                                pose = await read(token).ConfigureAwait(false);
                                continue;
                            }
                            // A combat callback can select or cast. Let the owner obtain a new
                            // world state before deciding whether pursuit is still appropriate.
                            if (pursuit) throw new RouteHazardException();
                            // A successful stationary rescan restores this route, even after repeated brakes.
                            if (request.ObstacleScan is not { } scan) throw new RouteHazardException();
                            pose = await AwaitStationaryScanAsync(map, pose, scan, token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        await Delay(poll, token).ConfigureAwait(false);
                        var beforeRead = _clock.GetTimestamp();
                        try { pose = await read(token).ConfigureAwait(false); }
                        catch (CameraFeedbackTimeoutException) when (CanRetryFeedback)
                        {
                            await PauseForFeedbackAsync(beforeRead).ConfigureAwait(false);
                        }
                    }
                }

                bool CanProbe() => steering is not null && !triedLocal && !pursuit && !retreating &&
                    !correcting && !entrance && !crossing && !jumpPending && !cornerReach.HasValue &&
                    !activeWalk.EscapeTurn && request.UpdateFlight is null &&
                    (finalPoint || activeWalk.IsOrdinaryPlannedCorner?.Invoke(index) == true);

                async Task<bool> RecoverStallAsync()
                {
                    if (!_forward || !request.RecoverStalledStep || !CanProbe()) return false;
                    steering!.Stopped();
                    await StopForwardAsync(token, "local_stall").ConfigureAwait(false);
                    pose = await ConfirmNavigationStopAsync(pose, map, token).ConfigureAwait(false);
                    return TryLocalStep(true);
                }

                bool TryLocalStep(bool stalled)
                {
                    if (!CanProbe() || steering!.LocalStep(activeWalk, pose.Position.Point, target, stalled) is not { } step)
                        return false;
                    token.ThrowIfCancellationRequested();
                    detour?.Invalidate();
                    local = [step];
                    triedLocal = true;
                    restartLeg = true;
                    logger?.Info("route.smooth.local_step", new Dictionary<string, object?>
                    {
                        ["waypoint"] = index + 1, ["stalled"] = stalled,
                        ["x"] = step.X, ["y"] = step.Y, ["z"] = step.Z
                    });
                    return true;
                }

                async Task ResetWalkTurnAsync(string reason, int limit, bool preserveHold = false)
                {
                    recoveryFailed = true;
                    if (++turnResets > limit) throw new RouteHazardException();
                    var started = _clock.GetTimestamp();
                    movingRetry |= _forward;
                    await StopForwardAsync(token, "camera_reset").ConfigureAwait(false);
                    steering?.Stopped();
                    detour?.Invalidate();
                    previousForwardPoint = null;
                    crossedDuringAdjustment = false;
                    movingBaseline = null;
                    turnBatches = 0;
                    if (preserveHold && _cameraInput.RightDown)
                    {
                        // A late steering update can arrive after braking. Recheck before dragging again.
                        await DelayMs(80, token).ConfigureAwait(false);
                        await CheckSafetyAsync(token).ConfigureAwait(false);
                    }
                    else await RecoverRightMouseAsync(reason, token).ConfigureAwait(false);
                    pose = await ReadTurnStartAsync(map, token).ConfigureAwait(false);
                    recoveryFailed = false;
                    lastAdvance += _clock.GetTimestamp() - started;
                }

                async Task PauseForFeedbackAsync(long started)
                {
                    token.ThrowIfCancellationRequested();
                    if (++pausesWithoutProgress > MaxFeedbackRetries) throw new CameraFeedbackTimeoutException();
                    var scan = request.ObstacleScan?.Invoke();
                    pose = await RecoverWalkPoseAsync(pose.Camera, map, token).ConfigureAwait(false);
                    detour?.Invalidate();
                    steering?.Stopped();
                    previousForwardPoint = null;
                    crossedDuringAdjustment = false;
                    if (scan.HasValue && request.ObstacleScan is { } latest && latest() == scan)
                        pose = await AwaitStationaryScanAsync(map, pose, latest, token).ConfigureAwait(false);
                    lastAdvance += _clock.GetTimestamp() - started;
                    logger?.Info("route.camera.resumed", new Dictionary<string, object?>
                        { ["waypoint"] = index + 1, ["elapsedMs"] = _clock.GetElapsedTime(started).TotalMilliseconds });
                }

                RouteWalkBlockedException Blocked(string reason, string message, long lastProgressAt)
                {
                    var point = pose.Position.Point;
                    // A missing surface on this floor can recur on every replan. Remember
                    // its heading without claiming that the player physically hit the wall.
                    var missingGround = reason == "no_safe_step" &&
                        Math.Abs(point.Z - target.Z) <= NavigationHeightTolerance;
                    if (logger is not null)
                    {
                        logger.Warn("route.walk_blocked", new Dictionary<string, object?>
                        {
                            ["reason"] = reason, ["mapId"] = map, ["waypoint"] = index + 1, ["waypointCount"] = points.Length,
                            ["currentX"] = point.X, ["currentY"] = point.Y, ["currentZ"] = point.Z,
                            ["targetX"] = target.X, ["targetY"] = target.Y, ["targetZ"] = target.Z,
                            ["distanceToWaypoint"] = Distance(point, target), ["heightDelta"] = target.Z - point.Z,
                            ["reach"] = reach, ["yawError"] = AngleErrors(pose, target).Yaw,
                            ["idleMs"] = _clock.GetElapsedTime(lastProgressAt).TotalMilliseconds, ["forwardHeld"] = _forward,
                            ["precise"] = precise, ["jumps"] = jumpsWithoutProgress
                        });
                    }
                    return new RouteWalkBlockedException(message)
                    {
                        StoppedAt = point,
                        BlockedWaypoint = reason == "no_forward_progress" ? target : null,
                        StalledHeading = missingGround || reason is "jump_recovery_exhausted" or "waypoint_not_approached" ? target : null
                    };
                }

                if (restartLeg) continue;
                local = null;
                triedLocal = false;
                if (continuedFlight) continue;
                if (replacement is not null)
                {
                    if (replacement.Waypoints.Count == 0) return;
                    points = replacement.Waypoints.ToArray();
                    retreating = replacement.TemporaryRetreat;
                    waitingSince = null;
                    activeWalk = replacement.ToWalkRequest(request.NavigationReach) with
                    {
                        ReachDistance = retreating ? .85m : request.ReachDistance,
                        EscapeTurn = request.EscapeTurn, EscapeArcClear = request.EscapeArcClear,
                        MovementObstacles = request.MovementObstacles
                    };
                    if (pursuit)
                    {
                        steering?.Report("target_updated");
                        groundSteering = Steering(activeWalk);
                        groundSteering?.Center(pose.Position.Point, points, activeWalk);
                    }
                    index = 0;
                    request.WaypointChanged?.Invoke(points, index);
                    continue;
                }

                var next = index + direction;
                if (next < 0 || next >= points.Length)
                {
                    if (!loop) break;
                    if (request.Route.ReverseAtEnd)
                    {
                        direction = -direction;
                        next = index + direction;
                    }
                    else
                        next = 0;
                }

                index = next;
                request.WaypointChanged?.Invoke(points, index);
                token.ThrowIfCancellationRequested();
                if (loop) await Delay(PollInterval, token).ConfigureAwait(false);
                if (refreshRoute is null && (steering is null || entrance)) pose = await read(token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            detour?.Dispose();
            try
            {
                await ReleaseAsync(refreshRoute is null && groundSteering is null ? null : "route_exit",
                    forceRightUp: failure is CameraFeedbackTimeoutException or CameraMoveFailedException ||
                        recoveryFailed && failure is not RouteGuardStoppedException).ConfigureAwait(false);
            }
            catch (Exception releaseError) when (failure is not null)
            {
                throw new InvalidOperationException("路径执行中断，且未能确认按键已释放。", new AggregateException(failure, releaseError));
            }
            finally { groundSteering?.Report(failure is null ? "arrived" : failure.GetType().Name); }
        }
    }

    private async Task<(RouteFollowPose Pose, bool CrossedWaypoint)> AdjustWhileMovingAsync(RouteFollowPose pose, HuntRoutePoint target,
        double reach, uint map, bool precise, bool checkHeight, double restartAngle, double yawTolerance,
        CancellationToken token, Func<HuntRoutePoint>? currentAim)
    {
        var errors = AngleErrors(pose, target);
        var remainingX = Math.Abs(errors.Yaw) > yawTolerance
            ? Math.Abs(DragX(errors.Yaw / 2, _drag.YawPixelsPerDegree, false)) : 0;
        var remainingY = Math.Abs(errors.Pitch) > _drag.PitchTolerance
            ? Math.Abs(DragY(errors.Pitch / 2, _drag.PitchPixelsPerDegree, false, invert: _drag.InvertPitch)) : 0;
        using var xs = _drag.PrecisionTurning ? NaturalMotion.MovingSteps(remainingX, MovingStepLimit).GetEnumerator() : null;
        using var ys = _drag.PrecisionTurning ? NaturalMotion.MovingSteps(remainingY, MovingStepLimit).GetEnumerator() : null;
        static int NextStep(IEnumerator<int>? steps, int remaining) =>
            steps?.MoveNext() == true ? steps.Current : Math.Min(MovingStepLimit, remaining);

        while (remainingX > 0 || remainingY > 0)
        {
            if (!CanAdjust()) break;
            var moved = false;
            if (remainingX > 0 && Math.Abs(errors.Yaw) > yawTolerance)
            {
                var dx = Math.Sign(DragX(errors.Yaw, _drag.YawPixelsPerDegree, false)) * NextStep(xs, remainingX);
                if (await SendAndReadAsync(dx, 0).ConfigureAwait(false)) return (pose, true);
                remainingX -= Math.Abs(dx);
                moved = true;
            }

            if (!CanAdjust()) break;
            if (remainingY > 0 && Math.Abs(errors.Pitch) > _drag.PitchTolerance)
            {
                var dy = Math.Sign(DragY(errors.Pitch, _drag.PitchPixelsPerDegree, false, invert: _drag.InvertPitch)) *
                    NextStep(ys, remainingY);
                if (await SendAndReadAsync(0, dy).ConfigureAwait(false)) return (pose, true);
                remainingY -= Math.Abs(dy);
                moved = true;
            }
            if (!moved) break;
        }
        return (pose, false);

        bool CanAdjust()
        {
            if (currentAim != null && currentAim() != target) return false;
            errors = AngleErrors(pose, target);
            return !Reached(pose.Position.Point, target, Distance(pose.Position.Point, target), reach, checkHeight) &&
                Math.Abs(errors.Yaw) <= restartAngle && !WithinTurnTolerance(errors, yawTolerance);
        }

        async Task<bool> SendAndReadAsync(int dx, int dy)
        {
            var before = pose;
            _turn?.BeginPass(dx, dy, false);
            await SendCameraStepAsync(dx, dy, token).ConfigureAwait(false);
            if (_turn != null) _turn.Stats.Stage = "feedback";
            var started = _clock.GetTimestamp();
            do
            {
                pose = await ReadTurnPoseAsync(map, token).ConfigureAwait(false);
                if (precise && CrossedArrivalRadius(before.Position.Point, pose.Position.Point, target, reach, checkHeight)) return true;
                if (pose.Camera.CapturedAt > before.Camera.CapturedAt ||
                    Reached(pose.Position.Point, target, Distance(pose.Position.Point, target), reach, checkHeight)) break;
                if (_clock.GetElapsedTime(started).TotalMilliseconds >= _drag.AdjustPollWaitMs)
                {
                    if (CanRetryFeedback) throw new CameraFeedbackTimeoutException();
                    break;
                }
                await DelayMs(1, token).ConfigureAwait(false);
            } while (true);
            return false;
        }
    }

    // Arm before calling read: a guard can block synchronously as well as asynchronously.
    // The release must finish before this walk can issue any further movement input.
    private async Task<RouteFollowPose> ReadGuardedWalkAsync(CancellationToken token, TimeSpan poll,
        ForwardBrake brake, int window, int age)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        brake.Arm(window, age);
        RouteFollowPose pose;
        try
        {
            await Delay(poll, limit.Token).ConfigureAwait(false);
            pose = await read(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new RouteHazardException();
        }
        finally
        {
            await brake.DisarmAsync().ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (limit.IsCancellationRequested) throw new RouteHazardException();
        return pose;
    }

    private async Task<RouteFollowPose> AwaitStationaryScanAsync(uint map, RouteFollowPose late,
        Func<long> scan, CancellationToken token)
    {
        var previous = scan();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMilliseconds(1300));
        try
        {
            while (true)
            {
                await Delay(PollInterval, limit.Token).ConfigureAwait(false);
                var next = await read(limit.Token).ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
                ValidatePose(next, map);
                if (scan() == previous || next.Position.CapturedAt <= late.Position.CapturedAt) continue;
                logger?.Info("route.smooth.guard_resumed", new Dictionary<string, object?>
                {
                    ["scan"] = scan(), ["drift"] = Distance(late.Position.Point, next.Position.Point)
                });
                return next;
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new RouteHazardException();
        }
    }

    private const int MovingStepLimit = 3;

    // Keep the steering loop responsive. Recheck pitch on the next published pose.
    private Task AdjustMovingPitchAsync(double pitch, CancellationToken token)
    {
        if (Math.Abs(pitch) <= _drag.PitchTolerance) return Task.CompletedTask;
        var dy = DragY(pitch, _drag.PitchPixelsPerDegree, false, invert: _drag.InvertPitch);
        return SendCameraStepAsync(0, Math.Clamp(dy, -MovingStepLimit, MovingStepLimit), token);
    }

    private async Task SteerAsync(double yaw, CancellationToken token, double pitch = 0)
    {
        var dx = DragX(yaw, _drag.YawPixelsPerDegree, false);
        var dy = pitch == 0 ? 0 : DragY(pitch, _drag.PitchPixelsPerDegree, false, invert: _drag.InvertPitch);
        while (dx != 0 || dy != 0)
        {
            var x = Math.Clamp(dx, -NaturalMotion.AxisLimit, NaturalMotion.AxisLimit);
            var y = Math.Clamp(dy, -NaturalMotion.AxisLimit, NaturalMotion.AxisLimit);
            await SendCameraStepAsync(x, y, token).ConfigureAwait(false);
            dx -= x;
            dy -= y;
        }
    }

    private async Task StopForwardAsync(CancellationToken token, string? reason = null)
    {
        if (!_forward) return;
        if (_cameraInput.UseMiddleMouse)
            Check(await input.MouseUpAsync(InputMouseButton.Middle, token).ConfigureAwait(false), "松开鼠标中键");
        else
            Check(await input.KeyUpAsync("W", token).ConfigureAwait(false), "松开 W");
        _forward = false;
        if (reason is not null) logger?.Info("route.forward.up", new Dictionary<string, object?> { ["reason"] = reason });
    }

    private async Task ReleaseRightAsync(CancellationToken token)
    {
        Check(await input.MouseUpAsync(InputMouseButton.Right, token).ConfigureAwait(false), "松开鼠标右键");
        _cameraInput.RightDown = false;
    }

    private async Task ReleaseAsync(string? forwardReason = null, bool forceRightUp = false)
    {
        var ownsRight = _cameraInput.RightDown && (forceRightUp || !_cameraInput.KeepRightDown);
        if (!_forward && !ownsRight) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            try
            {
                await StopForwardAsync(timeout.Token, forwardReason).ConfigureAwait(false);
            }
            finally
            {
                if (ownsRight)
                    await ReleaseRightAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch when (input is IInputStateReset)
        {
            using var reset = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            Check(await ((IInputStateReset)input).ReleaseAllAsync(reset.Token).ConfigureAwait(false), "释放键鼠状态");
            _forward = false;
            _cameraInput.Clear();
        }
    }

    private static void Check(OperationResult result, string action)
    {
        if (!result.Success) throw new InvalidOperationException(action + "失败。");
    }

    private static void ValidatePose(RouteFollowPose pose, uint map)
    {
        if (pose.Position.MapId != map) throw new InvalidOperationException("当前地图与执行路径不一致。");
        if (pose.IsDead) throw new InvalidOperationException("角色已死亡，路径执行停止。");
    }

    private Task Delay(TimeSpan delay, CancellationToken token) => Task.Delay(delay, _clock, token);

    internal static double ShortestYaw(double degrees)
    {
        degrees %= 360;
        if (degrees > 180) return degrees - 360;
        if (degrees <= -180) return degrees + 360;
        return degrees;
    }

    internal static double Distance(HuntRoutePoint current, HuntRoutePoint target)
    {
        var x = (double)(target.X - current.X);
        var y = (double)(target.Y - current.Y);
        return Math.Sqrt(x * x + y * y);
    }

    private static bool Reached(HuntRoutePoint current, HuntRoutePoint target, double distance, double reach, bool checkHeight) =>
        distance <= reach && (!checkHeight || Math.Abs(current.Z - target.Z) <= NavigationHeightTolerance);

    private (double Yaw, double Pitch) TargetAngles(HuntRoutePoint current, HuntRoutePoint target, double distance,
        bool routeMovement)
    {
        var yaw = Math.Atan2((double)(target.Y - current.Y), (double)(target.X - current.X)) * 180 / Math.PI;
        var pitch = _drag.UseWorldPitch
            ? Math.Clamp(Math.Atan2((double)(current.Z - target.Z), Math.Max(.001, distance)) * 180 / Math.PI + 10,
                Math.Min(_drag.MinTargetPitch, _drag.MaxTargetPitch), Math.Max(_drag.MinTargetPitch, _drag.MaxTargetPitch))
            : _drag.TargetPitch;
        if (_drag.UseWowCameraFeedback) pitch = routeMovement ? Math.Clamp(pitch, 5, 35) : Math.Clamp(pitch, -15, 45);
        return (yaw, pitch);
    }
}
