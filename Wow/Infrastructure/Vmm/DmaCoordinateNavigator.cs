using System.Diagnostics;
using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hardware;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaCoordinateNavigator(DmaGameSnapshotReader snapshots, DmaRouteExecutor executor, IAppLogger? logger = null,
    INavigationRadarStore? radarMaps = null, NavigationMeshCache? cache = null, string? npcFile = null)
{
    private static readonly TimeSpan PositionProgressInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan InitialPositionBudget = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PlanningBudget = DmaHuntNavigation.TravelPlanningDeadline;
    private static readonly TimeSpan WalkBudget = TimeSpan.FromMinutes(6);
    public async Task<RoutePosition> ReadCurrentAsync(AccountProfile account, CancellationToken token)
    {
        var started = Stopwatch.StartNew();
        var fields = OperationFields(account, "read_current");
        try
        {
            var position = await snapshots.ReadPositionAsync(account, token).ConfigureAwait(false);
            fields["mapId"] = position.MapId;
            AddPoint(fields, "current", position.Point);
            fields["capturedAt"] = position.CapturedAt;
            fields["elapsedMs"] = started.ElapsedMilliseconds;
            logger?.Info("coordinate_navigation.position_read", fields);
            return position;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            fields["elapsedMs"] = started.ElapsedMilliseconds;
            logger?.Error("coordinate_navigation.position_read_failed", error, fields);
            throw;
        }
    }

    public async Task NavigateAsync(AccountProfile account, CoordinateNavigationRequest request,
        IProgress<CoordinateNavigationProgress> progress, CancellationToken token)
    {
        var started = Stopwatch.StartNew();
        var fields = OperationFields(account, request.Walk ? "walk" : "preview");
        AddPoint(fields, "target", request.Destination);
        var stage = request.Walk ? "acquire_devices" : "read_position";
        long lastPositionReport = 0;
        RouteExecutionProgress? lastWaypoint = null;
        (RoutePosition Start, Lazy<CoordinateRoute?> Route)? preparedGround = null;
        var movementProgress = new NavigationMovementProgress(progress, point => lastWaypoint = point);
        var log = logger ?? NoOpAppLogger.Instance;
        using var navigation = new DmaHuntNavigation(() => request.ClientDirectory, radarMaps, account.Automation.Obstacle,
            cache, log, request.RadarDoors, npcFile)
            { SmoothNavigation = request.Walk && (request.SmoothNavigation ?? account.Automation.SmoothNavigation) };
        logger?.Info("coordinate_navigation.started", LogFields());
        try
        {
            if (request.Walk)
                await executor.ExecutePreparedAsync(account, PrepareWalkAsync,
                    movementProgress, token, request.ExpectedMapId.HasValue ? ReportPosition : null, TryCompleteFlightTravelAsync,
                    ReplanWalkAsync, WalkBudget, PrepareSideStepAsync)
                    .ConfigureAwait(false);
            else
                Plan(await snapshots.ReadPositionAsync(account, token).ConfigureAwait(false), token);
            logger?.Info("coordinate_navigation.completed", LogFields());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            logger?.Info("coordinate_navigation.cancelled", LogFields());
            throw;
        }
        catch (Exception error)
        {
            logger?.Error(stage == "plan" ? "coordinate_navigation.plan_failed" : "coordinate_navigation.failed",
                error, LogFields());
            throw;
        }

        void ReportPosition(RoutePosition position)
        {
            if (request.ExpectedMapId is { } expected && position.MapId != expected ||
                Stopwatch.GetElapsedTime(lastPositionReport) < PositionProgressInterval) return;
            lastPositionReport = Stopwatch.GetTimestamp();
            progress.Report(new("", CurrentPosition: position));
        }

        async Task<bool> TryCompleteFlightTravelAsync(HardwareProfile binding, CancellationToken exclusive)
        {
            stage = "flight_comparison";
            using var vmm = new WowReadOnlyVmm(binding.DmaReadEndpoint);
            using var provider = WowSkillSnapshotProvider.Create(vmm, log);
            using var automationScope = provider.BeginAutomation();
            var address = binding.KmBox;
            using var input = new KmBoxNetKeyboardInput(new() { IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac }) { Motion = account.Automation.MouseMotion };
            var game = new DmaHuntSession(provider, input, input, cameraCalibration: request.CameraCalibration ?? account.Automation.CameraCalibration,
                useMiddleMouse: account.Automation.UseMiddleMouse,
                logger: log, movementProgress: movementProgress, pointMouseMovement: account.PointMouseMovement);
            var start = await ReadPointWorldAsync(game, exclusive).ConfigureAwait(false);
            request.EnsureStart(start.Position);
            if (start.Life != HuntLife.Alive) throw new InvalidOperationException(UiText.Get("角色死亡，地面寻路已停止。"));
            if (start.OnTaxi == true) throw new InvalidOperationException(UiText.Get("角色正在飞行，请落地后再开始移动。"));
            progress.Report(new(UiText.Format("正在规划 · 地图 {0}", start.Position.MapId), PlanningStart: start.Position));
            var initial = TaxiStation.RequiresOrgrimmarFlight(start.Position, request.Destination)
                ? null : new Lazy<CoordinateRoute?>(() => FindGround(start.Position, exclusive));
            var reportedFlight = false;
            var tower = StormwindMageTower.NeedsPortal(start.Position, request.Destination, request.ServiceArrival);
            var end = tower ? start : await DmaPointTaxi.BeforeGroundWalkAsync("coordinate_navigation", game, game, navigation, start,
                request.Destination, request.Arrival, account.Automation.Maintenance.Normalize().TaxiDistanceThreshold,
                null, log, exclusive, ReportFlight, releaseInput: true, deferredGround: initial).ConfigureAwait(false);
            if (!tower && end.Position.Point == start.Position.Point)
            {
                if (initial is { IsValueCreated: true }) preparedGround = (start.Position, initial);
                return false;
            }

            using var walking = CancellationTokenSource.CreateLinkedTokenSource(exclusive);
            walking.CancelAfter(WalkBudget);
            var walkToken = walking.Token;
            try
            {
                if (tower)
                {
                    stage = "tower_entrance";
                    var upper = navigation.PlanTowerEntrance(start.Position, walkToken)
                        ?? throw new InvalidOperationException("无法规划到暴风城法师塔上层入口。");
                    progress.Report(new("前往法师塔上层传送门", upper));
                    var confirmed = await ReadPointWorldAsync(game, walkToken).ConfigureAwait(false);
                    if (!StillMoving(confirmed) || confirmed.Position.MapId != 0 ||
                        PathRecordingBuffer.Distance(confirmed.Position.Point, upper.Start) > .75)
                        throw new InvalidOperationException("法师塔路线起点已变化。");
                    var move = await game.MoveAsync(confirmed, upper.ToWalkRequest(),
                        (frame, _) => Task.FromResult(StillMoving(frame) && frame.Position.MapId == 0 &&
                            frame.Position.Point.Z > 75), walkToken).ConfigureAwait(false);
                    stage = "tower_transition";
                    var wait = Stopwatch.StartNew();
                    while (true)
                    {
                        end = await ReadPointWorldAsync(game, walkToken).ConfigureAwait(false);
                        if (!StillMoving(end) || end.Position.MapId != 0)
                            throw new InvalidOperationException("法师塔换层期间角色状态变化。");
                        if (StormwindMageTower.Landed(end.Position)) break;
                        if (move != HuntMove.Arrived || !StormwindMageTower.InTrigger(end.Position.Point) ||
                            wait.Elapsed >= TimeSpan.FromSeconds(5))
                            throw new InvalidOperationException("未确认进入法师塔下层，移动已停止。");
                        await Task.Delay(100, walkToken).ConfigureAwait(false);
                    }
                }
                var retries = new WalkReplans();
                while (true)
                {
                    var route = Plan(end.Position, walkToken, taxiLeg: !tower);
                    if (route.Waypoints.Count == 0) return true;
                    var current = await ReadPointWorldAsync(game, walkToken).ConfigureAwait(false);
                    if (!StillMoving(current) || PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 0.75)
                        throw new InvalidOperationException(UiText.Get("规划期间角色位置已变化，请停下后重新开始。"));
                    stage = "walk";
                    try
                    {
                        if (await game.MoveAsync(current, request.WalkRoute(route, account.Automation.NavigationReach), (frame, _) => Task.FromResult(StillMoving(frame)), walkToken)
                                .ConfigureAwait(false) != HuntMove.Arrived)
                            throw new InvalidOperationException(UiText.Get("规划期间角色状态或地图已变化。"));
                        return true;
                    }
                    catch (RouteWalkBlockedException error) when (!walkToken.IsCancellationRequested)
                    {
                        if (!retries.TryAdd(error.StoppedAt)) throw;
                        end = await ReadPointWorldAsync(game, walkToken).ConfigureAwait(false);
                        if (!StillMoving(end)) throw;
                        if (PlanSideStep(end.Position, error, walkToken) is { } escape)
                        {
                            var confirmed = await ReadPointWorldAsync(game, walkToken).ConfigureAwait(false);
                            if (!StillMoving(confirmed)) throw;
                            if (PathRecordingBuffer.Distance(confirmed.Position.Point, escape.Start) <= .35)
                            {
                                try
                                {
                                    await game.MoveAsync(confirmed, SideStepRequest(escape),
                                        (frame, _) => Task.FromResult(StillMoving(frame)), walkToken).ConfigureAwait(false);
                                }
                                catch (RouteWalkBlockedException) when (!walkToken.IsCancellationRequested) { }
                            }
                            end = await ReadPointWorldAsync(game, walkToken).ConfigureAwait(false);
                            if (!StillMoving(end)) throw;
                        }
                        LogRetry(error);
                    }
                }
            }
            catch (OperationCanceledException) when (!exclusive.IsCancellationRequested && walkToken.IsCancellationRequested)
            {
                throw new TimeoutException("点对点走路超时，移动已停止。");
            }
            void ReportFlight(HuntWorld current)
            {
                ReportPosition(current.Position);
                if (reportedFlight || current.OnTaxi != true) return;
                reportedFlight = true;
                progress.Report(new(UiText.Get("正在乘坐飞行路线"), CurrentPosition: current.Position));
            }

            bool StillMoving(HuntWorld frame)
            {
                ReportPosition(frame.Position);
                return frame.Session == start.Session && frame.Life == HuntLife.Alive && frame.OnTaxi == false;
            }
        }

        Task<RouteExecutionRequest?> PrepareWalkAsync(Func<CancellationToken, Task<RouteFollowPose>> read, CancellationToken exclusive) =>
            PrepareGroundAsync(read, preparedGround, exclusive);

        Task<RouteExecutionRequest?> ReplanWalkAsync(Func<CancellationToken, Task<RouteFollowPose>> read,
            RouteWalkBlockedException error, CancellationToken exclusive)
        {
            LogRetry(error);
            return PrepareGroundAsync(read, null, exclusive);
        }

        async Task<RouteExecutionRequest?> PrepareSideStepAsync(Func<CancellationToken, Task<RouteFollowPose>> read,
            RouteWalkBlockedException error, CancellationToken exclusive)
        {
            var start = await read(exclusive).ConfigureAwait(false);
            request.EnsureStart(start.Position);
            if (start.IsDead || PlanSideStep(start.Position, error, exclusive) is not { } escape) return null;
            var current = await read(exclusive).ConfigureAwait(false);
            return !current.IsDead && current.Position.MapId == escape.MapId &&
                PathRecordingBuffer.Distance(current.Position.Point, escape.Start) <= .35 ? SideStepRequest(escape) : null;
        }

        CoordinateRoute? PlanSideStep(RoutePosition position, RouteWalkBlockedException error, CancellationToken cancellation)
        {
            if (error.BlockedWaypoint is not { } blocked) return null;
            var escape = navigation.PlanBlockedSideStep(position, blocked, cancellation);
            if (escape is null) return null;
            var details = LogFields();
            AddPoint(details, "sideStart", escape.Start);
            AddPoint(details, "sideTarget", escape.Waypoints[^1]);
            logger?.Info("coordinate_navigation.side_step_planned", details);
            return escape;
        }

        RouteExecutionRequest SideStepRequest(CoordinateRoute escape) => escape.ToWalkRequest() with
        {
            ReachDistance = .30m,
            CameraCalibration = request.CameraCalibration
        };

        async Task<RouteExecutionRequest?> PrepareGroundAsync(Func<CancellationToken, Task<RouteFollowPose>> read,
            (RoutePosition Start, Lazy<CoordinateRoute?> Route)? candidate, CancellationToken exclusive)
        {
            stage = "read_position";
            var start = await read(exclusive).ConfigureAwait(false);
            if (start.IsDead) throw new InvalidOperationException(UiText.Get("角色死亡，地面寻路已停止。"));
            // Reuse a failed search only at the same point. A successful plan still
            // needs its own start checked against the latest published position.
            var known = candidate is { } saved && (saved.Route.Value is { } planned
                ? planned.MapId == start.Position.MapId && RouteFollower.Distance(planned.Start, start.Position.Point) <= 0.75 &&
                    Math.Abs(planned.Start.Z - start.Position.Point.Z) <= 0.75m
                : saved.Start.MapId == start.Position.MapId && saved.Start.Point == start.Position.Point)
                ? saved.Route : null;
            var route = Plan(start.Position, exclusive, known);
            stage = "confirm_start";
            var current = await read(exclusive).ConfigureAwait(false);
            if (current.IsDead || current.Position.MapId != route.MapId)
                throw new InvalidOperationException(UiText.Get("规划期间角色状态或地图已变化。"));
            AddPoint(fields, "confirmedStart", current.Position.Point);
            if (RouteFollower.Distance(current.Position.Point, start.Position.Point) > 0.75)
                throw new InvalidOperationException(UiText.Get("规划期间角色位置已变化，请停下后重新开始。"));
            if (route.Waypoints.Count == 0) return null;
            stage = "walk";
            return request.WalkRoute(route, account.Automation.NavigationReach) with { CameraCalibration = request.CameraCalibration };
        }

        CoordinateRoute Plan(RoutePosition position, CancellationToken cancellation, Lazy<CoordinateRoute?>? known = null, bool taxiLeg = false)
        {
            stage = "plan";
            fields["mapId"] = position.MapId;
            AddPoint(fields, "start", position.Point);
            fields["startCapturedAt"] = position.CapturedAt;
            request.EnsureStart(position);
            var doors = request.RadarDoors ?? radarMaps?.Load(position.MapId).Doors;
            fields["savedDoors"] = doors?.Count ?? 0;
            progress.Report(new(UiText.Format("正在规划 · 地图 {0}", position.MapId), PlanningStart: position));
            logger?.Info("coordinate_navigation.plan_started", LogFields());
            var planning = Stopwatch.StartNew();
            var route = (known is null ? FindGround(position, cancellation, taxiLeg) : known.Value) ??
                throw new InvalidOperationException(UiText.Get("目标没有可达的同层地面路线，请检查目标坐标和 Z 高度。"));
            var end = route.Waypoints.LastOrDefault(route.Start);
            AddPoint(fields, "landing", end);
            fields["landingDistance"] = PathRecordingBuffer.Distance(end, request.Destination);
            fields["landingHeightDelta"] = end.Z - request.Destination.Z;
            fields["arrivalRadius"] = request.PlanningArrival.Radius;
            fields["arrivalMaxHeight"] = request.PlanningArrival.MaxHeight;
            if (route.MapId != position.MapId || !request.PlanningArrival.Contains(end, request.Destination))
                throw new InvalidOperationException(UiText.Get("目标没有可达的同层地面路线，请检查目标坐标和 Z 高度。"));
            fields["planElapsedMs"] = planning.ElapsedMilliseconds;
            fields["waypointCount"] = route.Waypoints.Count;
            fields["length"] = route.Length;
            fields["throughDoor"] = route.ThroughDoor;
            fields["detailedGround"] = route.DetailedGround;
            fields["recordedPassages"] = route.RecordedPassages;
            logger?.Info("coordinate_navigation.planned", LogFields());
            progress.Report(new(route.Waypoints.Count == 0 ? UiText.Get("角色已在目标附近。") :
                UiText.Format("路线已生成 · {0} 个航点 · {1:F1} 码{2}", route.Waypoints.Count, route.Length, (route.ThroughDoor ? UiText.Get(" · 经过门口") : "")), route));
            cache?.SaveHint(request.ClientDirectory, position);
            return route;
        }

        CoordinateRoute? FindGround(RoutePosition position, CancellationToken cancellation, bool taxiLeg = false)
        {
            fields["mapId"] = position.MapId;
            AddPoint(fields, "start", position.Point);
            fields["startCapturedAt"] = position.CapturedAt;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(PlanningBudget);
            try { return navigation.PlanArrival(position, request.Destination, request.PlanningArrival, deadline.Token, taxiLeg: taxiLeg); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
            { throw new TimeoutException("点对点寻路超时，移动已停止。"); }
        }

        void LogRetry(RouteWalkBlockedException reason)
        {
            var retry = LogFields();
            retry["reason"] = reason.Message;
            if (reason.BlockedWaypoint is { } waypoint) AddPoint(retry, "blocked", waypoint);
            logger?.Info("coordinate_navigation.walk_retry", retry);
        }

        Dictionary<string, object?> LogFields()
        {
            var result = new Dictionary<string, object?>(fields) { ["stage"] = stage, ["elapsedMs"] = started.ElapsedMilliseconds };
            if (lastWaypoint is { } point)
            {
                result["lastWaypoint"] = point.PointNumber;
                result["distanceToWaypoint"] = point.Distance;
                AddPoint(result, "lastPosition", point.Position.Point);
            }
            return result;
        }
    }

    private static Dictionary<string, object?> OperationFields(AccountProfile account, string action) => new()
    {
        ["requestId"] = Guid.NewGuid().ToString("N"), ["accountId"] = account.Id, ["action"] = action
    };

    private static async Task<HuntWorld> ReadPointWorldAsync(IHuntSession game, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(InitialPositionBudget);
        try { return await game.ReadWorldAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException(UiText.Get("等待路径坐标超时。")); }
    }

    private static void AddPoint(Dictionary<string, object?> fields, string prefix, HuntRoutePoint point)
    {
        fields[prefix + "X"] = point.X;
        fields[prefix + "Y"] = point.Y;
        fields[prefix + "Z"] = point.Z;
    }

    private sealed class NavigationMovementProgress(IProgress<CoordinateNavigationProgress> progress, Action<RouteExecutionProgress> capture)
        : IProgress<RouteExecutionProgress>
    {
        public void Report(RouteExecutionProgress point)
        {
            capture(point);
            progress.Report(new(point.PointNumber == point.PointCount ? UiText.Get("已确认角色停稳。") :
                UiText.Format("正在移动 · 航点 {0}/{1}", point.PointNumber, point.PointCount), Movement: point));
        }
    }
}
