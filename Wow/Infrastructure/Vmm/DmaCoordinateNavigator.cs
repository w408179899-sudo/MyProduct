using System.Diagnostics;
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
    INavigationRadarStore? radarMaps = null, NavigationMeshCache? cache = null)
{
    private static readonly TimeSpan PositionProgressInterval = TimeSpan.FromMilliseconds(100);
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
        CoordinateRoute? preparedGround = null;
        var movementProgress = new NavigationMovementProgress(progress, point => lastWaypoint = point);
        logger?.Info("coordinate_navigation.started", LogFields());
        try
        {
            if (request.Walk)
                await executor.ExecutePreparedAsync(account, PrepareWalkAsync,
                    movementProgress, token, request.ExpectedMapId.HasValue ? ReportPosition : null, TryCompleteFlightTravelAsync)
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
            var log = logger ?? NoOpAppLogger.Instance;
            using var provider = new WowSkillSnapshotProvider(new WowSkillReader(vmm), log);
            var address = binding.KmBox;
            using var input = new KmBoxNetKeyboardInput(new() { IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac });
            var game = new DmaHuntSession(provider, input, input, cameraCalibration: request.CameraCalibration ?? account.Automation.CameraCalibration,
                logger: log, movementProgress: movementProgress, pointMouseMovement: account.PointMouseMovement);
            using var navigation = new DmaHuntNavigation(() => request.ClientDirectory, radarMaps, account.Automation.Obstacle,
                cache, log, request.RadarDoors);
            var start = await game.ReadWorldAsync(exclusive).ConfigureAwait(false);
            request.EnsureStart(start.Position);
            if (start.Life != HuntLife.Alive) throw new InvalidOperationException(UiText.Get("角色死亡，地面寻路已停止。"));
            if (start.OnTaxi == true) throw new InvalidOperationException(UiText.Get("角色正在飞行，请落地后再开始移动。"));
            progress.Report(new(UiText.Format("正在规划 · 地图 {0}", start.Position.MapId), PlanningStart: start.Position));
            const decimal reach = .85m;
            var initial = navigation.PlanTravelLeg(start.Position, request.Destination, (double)reach, exclusive);
            var reportedFlight = false;
            var end = await DmaPointTaxi.BeforeGroundWalkAsync("coordinate_navigation", game, game, navigation, start,
                request.Destination, reach, account.Automation.Maintenance.Normalize().TaxiDistanceThreshold,
                initial, log, exclusive, ReportFlight, releaseInput: true).ConfigureAwait(false);
            if (end.Position.Point == start.Position.Point)
            {
                preparedGround = initial;
                return false;
            }

            for (var attempt = 0; ; attempt++)
            {
                var route = Plan(end.Position, exclusive, navigation.PlanTravelLeg(end.Position, request.Destination, (double)reach, exclusive));
                if (route.Waypoints.Count == 0) return true;
                var current = await game.ReadWorldAsync(exclusive).ConfigureAwait(false);
                if (!StillMoving(current) || PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 0.75)
                    throw new InvalidOperationException(UiText.Get("规划期间角色位置已变化，请停下后重新开始。"));
                stage = "walk";
                try
                {
                    if (await game.MoveAsync(current, route.ToWalkRequest(), (frame, _) => Task.FromResult(StillMoving(frame)), exclusive)
                            .ConfigureAwait(false) != HuntMove.Arrived)
                        throw new InvalidOperationException(UiText.Get("规划期间角色状态或地图已变化。"));
                    return true;
                }
                catch (RouteWalkBlockedException) when (attempt == 0 && !exclusive.IsCancellationRequested)
                {
                    end = await game.ReadWorldAsync(exclusive).ConfigureAwait(false);
                    if (!StillMoving(end)) throw;
                    logger?.Info("coordinate_navigation.walk_retry", LogFields());
                }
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

        async Task<RouteExecutionRequest?> PrepareWalkAsync(Func<CancellationToken, Task<RouteFollowPose>> read, CancellationToken exclusive)
        {
            stage = "read_position";
            var start = await read(exclusive).ConfigureAwait(false);
            if (start.IsDead) throw new InvalidOperationException(UiText.Get("角色死亡，地面寻路已停止。"));
            var known = preparedGround is { } candidate && candidate.MapId == start.Position.MapId &&
                RouteFollower.Distance(candidate.Start, start.Position.Point) <= 0.75 && Math.Abs(candidate.Start.Z - start.Position.Point.Z) <= 0.75m
                ? candidate : null;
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
            return route.ToWalkRequest() with { CameraCalibration = request.CameraCalibration };
        }

        CoordinateRoute Plan(RoutePosition position, CancellationToken cancellation, CoordinateRoute? known = null)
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
            var route = known ?? ClientGroundNavigation.Plan(request.ClientDirectory, position, request.Destination, cancellation,
                logger is null ? null : details =>
                {
                    var attempt = LogFields();
                    foreach (var pair in details) attempt.Add(pair.Key, pair.Value);
                    logger.Info("coordinate_navigation.search_attempt", attempt);
                }, doors, cache);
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
