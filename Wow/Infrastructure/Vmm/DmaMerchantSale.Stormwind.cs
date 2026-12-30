using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale
{
    internal static async Task<HuntWorld> EnterCityAsync(MaintenanceSettings settings, DmaHuntSession game,
        IHuntNavigation navigation, HuntWorld start, IAppLogger log, CancellationToken token, decimal navigationReach)
    {
        var city = settings.City ?? throw new InvalidOperationException("请选择整备城市。");
        if (start.Position.MapId != city.MapId || !Ready(start, start)) throw new InvalidOperationException("请在整备城市所在大陆的安全位置开始整备。");
        var frame = start;
        var flight = city.Flight;
        if (settings.UseCityHearthstone)
        {
            var outcome = await game.TryCityHearthstoneAsync(frame, city, token).ConfigureAwait(false);
            for (var retry = 0; outcome == HearthstoneUseResult.Deferred && retry < 3; retry++)
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                outcome = await game.TryCityHearthstoneAsync(frame, city, token).ConfigureAwait(false);
            }
            log.Info("maintenance.city.hearth", new Dictionary<string, object?> { ["result"] = outcome.ToString() });
            if (outcome == HearthstoneUseResult.Sent)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(TimeSpan.FromSeconds(25));
                var attempts = 0;
                do
                {
                    await Task.Delay(400, wait.Token).ConfigureAwait(false);
                    frame = await game.ReadWorldAsync(wait.Token).ConfigureAwait(false);
                    if (!Ready(start, frame)) throw new InvalidOperationException("炉石回程期间角色状态已变化。");
                } while (PathRecordingBuffer.Distance(frame.Position.Point, start.Position.Point) < 40 &&
                    ++attempts < 50);
                var confirmed = frame.Position.CapturedAt > start.Position.CapturedAt &&
                    PathRecordingBuffer.Distance(frame.Position.Point, start.Position.Point) >= 40;
                if (city.DirectFromHearthstone(confirmed, frame.Position))
                    return await WalkCityAsync(city, game, navigation, frame, city.Merchant.Position!.Value,
                        RouteArrival.Ground(MerchantInteraction.Reach), log, token, fromInn: true, navigationReach: navigationReach).ConfigureAwait(false);
            }
        }
        if (!city.InCity(frame.Position.Point))
            frame = await DmaPointTaxi.BeforeGroundWalkAsync("city_in", game, game, navigation, frame, flight,
                RouteArrival.FlightMaster, 0, null, log, token).ConfigureAwait(false);
        if (!Ready(start, frame)) throw new InvalidOperationException("前往整备城市时角色状态已变化。");
        if (!RouteArrival.FlightMaster.Contains(frame.Position.Point, flight))
            frame = await WalkCityAsync(city, game, navigation, frame, flight, RouteArrival.FlightMaster, log, token,
                navigationReach: navigationReach, fixedLeg: RouteArrival.Auctioneer.Contains(frame.Position.Point, city.Auction.Position!.Value))
                .ConfigureAwait(false);
        return await WalkCityAsync(city, game, navigation, frame, city.Merchant.Position!.Value,
            RouteArrival.Ground(MerchantInteraction.Reach), log, token, navigationReach: navigationReach).ConfigureAwait(false);
    }

    internal static async Task<HuntWorld> CityAuctionAsync(CityRoute city, IHuntSession game, IHuntNavigation navigation,
        HuntWorld departure, IAppLogger log, CancellationToken token, decimal? navigationReach)
    {
        var auction = city.Auction;
        try
        {
            var box = await WalkCityAsync(city, game, navigation, departure, city.Mail, RouteArrival.Ground(3),
                log, token, navigationReach: navigationReach).ConfigureAwait(false);
            if (game is IAuctionMailboxSession mail)
                await mail.VisitMailboxAsync(box, auction, navigation, async ct =>
                    Ready(departure, await game.ReadWorldAsync(ct).ConfigureAwait(false)), token, city.MailEntry)
                    .ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is InvalidOperationException or IOException or TimeoutException)
        {
            log.Warn("mailbox.detour_failed", new Dictionary<string, object?> { ["reason"] = e.Message });
        }
        var now = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (!Ready(departure, now)) throw new InvalidOperationException("邮箱操作后角色状态已变化。");
        var arrived = await WalkCityAsync(city, game, navigation, now, auction.Position!.Value, RouteArrival.Auctioneer, log, token, navigationReach: navigationReach)
            .ConfigureAwait(false);
        await FaceAuctioneerAsync(auction, arrived, game, token).ConfigureAwait(false);
        return arrived;
    }

    private static bool Ready(HuntWorld start, HuntWorld current) => current.Session == start.Session &&
        current.Life == HuntLife.Alive && current.OnTaxi == false && current.Target is not { Defending: true, Health: > 0 };

    internal static async Task<HuntWorld> WalkCityAsync(CityRoute city, IHuntSession game, IHuntNavigation navigation, HuntWorld start,
        HuntRoutePoint goal, RouteArrival arrival, IAppLogger log, CancellationToken token, bool fixedLeg = true,
        bool fromInn = false, decimal? navigationReach = null)
    {
        var frame = start;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!Ready(start, frame)) break;
            if (arrival.Contains(frame.Position.Point, goal)) return frame;
            var route = fixedLeg ? city.Plan(frame.Position, goal, navigation, null, token, fromInn) :
                navigation.PlanArrival(frame.Position, goal, arrival, token);
            if (route is not { Waypoints.Count: > 0 } || !arrival.Contains(route.Waypoints[^1], goal)) break;
            var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (!Ready(start, current) || PathRecordingBuffer.Distance(current.Position.Point, route.Start) > .75) break;
            log.Info("maintenance.city.walk", new Dictionary<string, object?>
                { ["fixed"] = route.BuiltInCityRoute, ["smooth"] = route.SmoothGround is not null,
                    ["points"] = route.Waypoints.Count, ["goal"] = goal, ["attempt"] = attempt });
            try
            {
                var moved = await game.MoveAsync(current, route.ToWalkRequest(navigationReach),
                    (h, _) => Task.FromResult(Ready(start, h)), token).ConfigureAwait(false);
                if (moved is HuntMove.Interrupted or HuntMove.Died) break;
            }
            catch (RouteWalkBlockedException) when (attempt == 0) { }
            frame = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (Ready(start, frame) && arrival.Contains(frame.Position.Point, goal)) return frame;
        }
        throw new InvalidOperationException($"未确认到达整备站点 {goal.X}, {goal.Y}。");
    }
}
