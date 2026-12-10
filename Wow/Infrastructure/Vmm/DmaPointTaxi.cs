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
        if (start.Life != HuntLife.Alive || start.OnTaxi != false || PointTaxiRoute.WithinReach(start.Position.Point, destination, (double)reach))
            return start;
        var nextScan = DateTimeOffset.MinValue;
        var travel = new TaxiTravel(game, taxi, navigation, logger, TimeProvider.System, threshold);
        using var landingDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await travel.TryTravelAsync(purpose, start, destination, reach, ground, HuntMonsterObstacles.Empty,
                SafeAsync, WalkToStationAsync, token).ConfigureAwait(false);
            if (!travel.AttemptedInput) return start;
            landingDeadline.CancelAfter(TimeSpan.FromMinutes(6));
            while (true)
            {
                var current = await game.ReadWorldAsync(landingDeadline.Token).ConfigureAwait(false);
                if (current.Session != start.Session || current.Life != HuntLife.Alive)
                    throw new InvalidOperationException("移动期间角色状态或地图已变化。");
                progress?.Invoke(current);
                if (!travel.WaitForFlight(current)) return current;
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
                try
                {
                    var moved = await game.MoveAsync(current, route.ToWalkRequest(), SafeAsync, cancellation).ConfigureAwait(false);
                    if (moved != HuntMove.Blocked) return moved;
                }
                catch (RouteWalkBlockedException) when (!cancellation.IsCancellationRequested) { }
                if (attempt != 0) break;

                frame = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
                if (!await SafeAsync(frame, cancellation).ConfigureAwait(false)) return HuntMove.Interrupted;
                if (PointTaxiRoute.WithinReach(frame.Position.Point, station, (double)TaxiTravel.StationReach)) return HuntMove.Arrived;
                logger.Info("hunt.travel.taxi_approach_retry", new Dictionary<string, object?>
                {
                    ["purpose"] = purpose, ["mapId"] = frame.Position.MapId,
                    ["startX"] = frame.Position.Point.X, ["startY"] = frame.Position.Point.Y, ["startZ"] = frame.Position.Point.Z
                });
            }
            return HuntMove.Blocked;
        }
    }
}
