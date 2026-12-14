using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal static class DmaPointTaxi
{
    internal static async Task<HuntWorld> BeforeGroundWalkAsync(string purpose, IHuntSession game, IHuntTaxiSession taxi,
        IHuntNavigation navigation, HuntWorld start, HuntRoutePoint destination, decimal reach, int threshold,
        CoordinateRoute? ground, IAppLogger logger, CancellationToken token, Action<HuntWorld>? progress = null,
        bool releaseInput = false)
    {
        var required = TaxiStation.RequiresOrgrimmarFlight(start.Position, destination);
        if (required && (start.Life != HuntLife.Alive || start.OnTaxi != false))
            throw new InvalidOperationException("角色当前无法乘机前往奥格瑞玛。");
        if (start.Life != HuntLife.Alive || start.OnTaxi != false || PointTaxiRoute.WithinReach(start.Position.Point, destination, (double)reach))
            return start;
        var nextScan = DateTimeOffset.MinValue;
        var travel = new TaxiTravel(game, taxi, navigation, logger, TimeProvider.System, threshold);
        using var landingDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await travel.TryTravelAsync(purpose, start, destination, reach, ground, HuntMonsterObstacles.Empty,
                SafeAsync, WalkToStationAsync, token).ConfigureAwait(false);
            if (required && !travel.AwaitingFlight)
                throw new InvalidOperationException("未能乘机前往奥格瑞玛，已停止本次移动。");
            if (!travel.AttemptedInput) return start;
            landingDeadline.CancelAfter(travel.ObservationBudget);
            while (true)
            {
                var current = await game.ReadWorldAsync(landingDeadline.Token).ConfigureAwait(false);
                if (current.Session != start.Session || current.Life != HuntLife.Alive)
                    throw new InvalidOperationException("移动期间角色状态或地图已变化。");
                progress?.Invoke(current);
                if (!travel.WaitForFlight(current))
                {
                    if (required && !TaxiStation.InOrgrimmar(current.Position.Point))
                        throw new InvalidOperationException("未确认在奥格瑞玛落地，已停止本次移动。");
                    return current;
                }
                await Task.Delay(400, landingDeadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && landingDeadline.IsCancellationRequested)
        {
            throw new InvalidOperationException(UiText.Get("未能确认飞行落地，移动已停止。"));
        }
        finally
        {
            if (releaseInput && travel.AttemptedInput)
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await game.ReleaseAsync(release.Token).ConfigureAwait(false);
            }
        }

        async Task<bool> SafeAsync(HuntWorld frame, CancellationToken cancellation)
        {
            if (frame.Session != start.Session || frame.Life != HuntLife.Alive || frame.OnTaxi != false ||
                frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return false;
            if (DateTimeOffset.UtcNow < nextScan) return true;
            var nearby = await game.ReadMonstersAsync(cancellation).ConfigureAwait(false);
            if (nearby.Session != frame.Session || nearby.Units.Any(unit => frame.CombatPriority(unit) > 0)) return false;
            nextScan = DateTimeOffset.UtcNow.AddMilliseconds(650);
            return true;
        }

        async Task<HuntMove> WalkToStationAsync(HuntWorld frame, HuntRoutePoint station, CancellationToken cancellation)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var route = navigation.PlanTravelLeg(frame.Position, station, (double)TaxiTravel.StationReach, cancellation);
                if (route is not { Waypoints.Count: > 0 } || route.MapId != frame.Position.MapId ||
                    !PointTaxiRoute.WithinReach(route.Waypoints[^1], station, (double)TaxiTravel.StationReach)) return HuntMove.Blocked;
                var current = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
                if (PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5 ||
                    !await SafeAsync(current, cancellation).ConfigureAwait(false)) return HuntMove.Interrupted;
                HuntRoutePoint? blockedWaypoint = null;
                try
                {
                    var moved = await game.MoveAsync(current, route.ToWalkRequest(), SafeAsync, cancellation).ConfigureAwait(false);
                    if (moved != HuntMove.Blocked) return moved;
                }
                catch (RouteWalkBlockedException error) when (!cancellation.IsCancellationRequested)
                { blockedWaypoint = error.BlockedWaypoint; }
                if (attempt != 0) break;

                frame = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
                if (!await SafeAsync(frame, cancellation).ConfigureAwait(false)) return HuntMove.Interrupted;
                if (PointTaxiRoute.WithinReach(frame.Position.Point, station, (double)TaxiTravel.StationReach)) return HuntMove.Arrived;
                if (blockedWaypoint is { } blocked && PlanSideStep(frame.Position, blocked, cancellation) is { } step)
                {
                    try
                    {
                        var moved = await game.MoveAsync(frame, step.ToWalkRequest(), SafeAsync, cancellation).ConfigureAwait(false);
                        if (moved is HuntMove.Died or HuntMove.Interrupted) return moved;
                    }
                    catch (RouteWalkBlockedException) when (!cancellation.IsCancellationRequested) { }
                    frame = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
                    if (!await SafeAsync(frame, cancellation).ConfigureAwait(false)) return HuntMove.Interrupted;
                }
                logger.Info("hunt.travel.taxi_approach_retry", new Dictionary<string, object?>
                {
                    ["purpose"] = purpose, ["mapId"] = frame.Position.MapId,
                    ["startX"] = frame.Position.Point.X, ["startY"] = frame.Position.Point.Y, ["startZ"] = frame.Position.Point.Z
                });
            }
            return HuntMove.Blocked;
        }

        CoordinateRoute? PlanSideStep(RoutePosition position, HuntRoutePoint blocked, CancellationToken cancellation)
        {
            var point = position.Point;
            var dx = (double)(blocked.X - point.X);
            var dy = (double)(blocked.Y - point.Y);
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length < .25) return null;
            var forwardX = (decimal)(dx / length);
            var forwardY = (decimal)(dy / length);
            var back = point with { X = point.X - 1.5m * forwardX, Y = point.Y - 1.5m * forwardY };
            HuntRoutePoint[] sides =
            [
                back with { X = back.X - 3.5m * forwardY, Y = back.Y + 3.5m * forwardX },
                back with { X = back.X + 3.5m * forwardY, Y = back.Y - 3.5m * forwardX }
            ];
            return navigation.PlanLocal(position, sides, projectGround: true, cancellation).FirstOrDefault(route =>
                route is { Waypoints.Count: > 0, Length: <= 7 } && route.MapId == position.MapId &&
                Math.Abs(route.Waypoints[^1].Z - point.Z) <= 1.5m);
        }
    }
}
