using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Core.Skills;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;
using Wow.Infrastructure.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale(DmaGameSnapshotReader reader, DeviceProbeGuard guard, string executable,
    IAppLogger logger, Func<string> readClientDirectory, INavigationRadarStore radarMaps, NavigationMeshCache navigationCache,
    string? npcFile = null)
{
    private const double ManualMerchantReach = 2.75;

    internal static (CleanupNpcBinding Npc, MerchantServices Services)[] ManualStops(MaintenanceSettings settings, bool hunter)
    {
        var cleanup = settings.CleanupNpc;
        const MerchantServices upkeep = MerchantServices.Repair | MerchantServices.Arrows;
        if (!settings.BagFilter.AllAuction)
            return [(cleanup ?? throw new InvalidOperationException("请先绑定清包商人。"), upkeep | MerchantServices.Sale)];
        var repair = settings.RepairNpc ?? (cleanup is { CanRepair: true } ? cleanup : null);
        var arrows = hunter ? settings.ArrowNpc ?? cleanup : null;
        if (repair is null) return arrows is null ? [] : [(arrows, MerchantServices.Arrows)];
        if (arrows is null) return [(repair, MerchantServices.Repair)];
        if (repair.MapId == arrows.MapId && repair.EntryId == arrows.EntryId &&
            (repair.Position == arrows.Position || repair.Position is { } from && arrows.Position is { } to &&
                PathRecordingBuffer.Distance(from, to) <= 8))
            return [(repair with { SellsGoods = true }, upkeep)];
        return [(repair, MerchantServices.Repair), (arrows, MerchantServices.Arrows)];
    }

    internal async Task<MerchantSaleResult> ExecuteAsync(AccountProfile account, MaintenanceSettings settings, CancellationToken token)
    {
        settings = CityRoute.Resolve(settings.Normalize());
        if (!settings.BagFilter.AllAuction && settings.CleanupNpc is null)
            throw new InvalidOperationException("请先绑定清包商人。");
        var hardware = await reader.GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        return await guard.UseDmaLeaseAsync(hardware, Path.GetDirectoryName(executable)!, cancellation =>
            guard.UseKmBoxExclusiveAsync(hardware.KmBox, RunAsync, cancellation), token).ConfigureAwait(false);

        async Task<MerchantSaleResult> RunAsync(CancellationToken exclusive)
        {
            using var vmm = new WowReadOnlyVmm(hardware.DmaReadEndpoint);
            using var snapshots = WowSkillSnapshotProvider.Create(vmm, logger);
            using var automationScope = snapshots.BeginAutomation();
            var address = hardware.KmBox;
            using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
            {
                IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac
            }) { Motion = account.Automation.MouseMotion };
            try
            {
                var connected = await input.ConnectAsync(exclusive).ConfigureAwait(false);
                if (!connected.Success) throw new InvalidOperationException(connected.Error ?? "无法连接账号绑定的 KMBox。");

                var window = await snapshots.ReadMerchantAsync(exclusive, readSlots: false).ConfigureAwait(false);
                if (window.BlockingPopup || window.Held != MerchantCursorItem.Empty)
                    throw new InvalidOperationException("请先处理游戏弹窗或放下鼠标携带的物品。");
                if (account.Automation.HunterEnabled && settings.FixedCity == "Ironforge")
                {
                    var weapon = await snapshots.ReadRangedWeaponAsync(exclusive).ConfigureAwait(false);
                    if (weapon.Session != window.Session) throw new InvalidOperationException("整备期间角色或地图已变化。");
                    settings = CityRoute.Resolve(settings, weapon);
                }
                using var navigation = new DmaHuntNavigation(readClientDirectory, radarMaps, account.Automation.Obstacle,
                    navigationCache, logger, npcFile: npcFile) { SmoothNavigation = account.Automation.SmoothNavigation };
                var game = new DmaHuntSession(snapshots, input, input, cameraCalibration: account.Automation.CameraCalibration,
                    useMiddleMouse: account.Automation.UseMiddleMouse,
                    logger: logger, pointMouseMovement: account.PointMouseMovement);
                var stops = ManualStops(settings, account.Automation.HunterEnabled);
                if (stops.Length == 0 && window.Merchant != Guid.Empty)
                    throw new InvalidOperationException("请先关闭当前商人窗口。");
                var origin = window.Session;
                return await CompleteManualMaintenanceAsync(settings, origin, ServiceStopsAsync,
                    game, game, navigation, (frame, cancellation) => stops.Length == 0 ? Task.FromResult(true) :
                        game.TryCloseManualMerchantAsync(frame, stops[^1].Npc, window, cancellation),
                    logger, exclusive, (frame, auctioneer, filter, cancellation) =>
                        new DmaAuctionListing(snapshots, input, logger, account.PointMouseMovement, game)
                            .ListAsync(frame, auctioneer, filter, cancellation), account.Automation.NavigationReach).ConfigureAwait(false);

                async Task<MerchantSaleResult> ServiceStopsAsync(CancellationToken cancellation)
                {
                    var result = new MerchantSaleResult(0, [], [], null);
                    for (int index = 0; index < stops.Length; index++)
                    {
                        var (npc, services) = stops[index];
                        if (index > 0 || window.Merchant == Guid.Empty)
                        {
                            var start = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
                            if (start.Session != origin || npc.MapId != origin.Map)
                                throw new InvalidOperationException("整备期间角色或地图已变化。");
                            var arrived = settings.City is not null
                                ? await EnterCityAsync(settings, game, navigation, start, logger, cancellation, account.Automation.NavigationReach).ConfigureAwait(false)
                                : await ApproachMerchantAsync(npc, game, navigation, start, cancellation,
                                    settings.TaxiDistanceThreshold, logger).ConfigureAwait(false);
                            window = await game.OpenManualMerchantAsync(arrived, npc, cancellation).ConfigureAwait(false);
                        }
                        var next = await SellAsync(settings with { CleanupNpc = npc }, snapshots, input, logger, cancellation,
                            services, expectedWindow: window, pointMouseMovement: account.PointMouseMovement).ConfigureAwait(false);
                        result = index == 0 ? next : next with { Repair = result.Repair };
                        if (index + 1 == stops.Length || result.Repair is RepairOutcome.Interrupted or RepairOutcome.Unconfirmed)
                            return result;
                        var frame = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
                        if (frame.Session != origin || !await game.TryCloseManualMerchantAsync(frame, npc, window, cancellation).ConfigureAwait(false))
                            throw new InvalidOperationException("未确认修理窗口关闭。");
                    }
                    return result;
                }
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await input.ReleaseAllAsync(release.Token).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<MerchantSaleResult> CompleteManualMaintenanceAsync(MaintenanceSettings settings,
        SkillGameSession session, Func<CancellationToken, Task<MerchantSaleResult>> sell, IHuntSession game,
        IAuctionInventorySession inventory, IHuntNavigation navigation, Func<HuntWorld, CancellationToken, Task<bool>> closeMerchant,
        IAppLogger logger, CancellationToken token,
        Func<HuntWorld, CleanupNpcBinding, BagFilterSettings, CancellationToken, Task<AuctionListingResult>>? list = null,
        decimal? navigationReach = null)
    {
        MerchantSaleResult result;
        using (var tradeDeadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            tradeDeadline.CancelAfter(TimeSpan.FromMinutes(3));
            result = await sell(tradeDeadline.Token).ConfigureAwait(false);
        }
        if (settings.AuctionNpc is not { IsValid: true, CanAuction: true, Position: not null } auctioneer ||
            result.Unconfirmed is not null || result.Repair is RepairOutcome.Interrupted or RepairOutcome.Unconfirmed ||
            result.Arrows is ArrowSupplyOutcome.Interrupted or ArrowSupplyOutcome.Unconfirmed)
            return result;

        token.ThrowIfCancellationRequested();
        HuntWorld arrived;
        try
        {
            var start = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (start.Session != session || start.Life != HuntLife.Alive || start.OnTaxi != false)
                throw new InvalidOperationException("角色状态或会话已变化。");
            if (start.Position.MapId != auctioneer.MapId)
                throw new InvalidOperationException("绑定的拍卖师不在当前地图。");
            if (!await closeMerchant(start, token).ConfigureAwait(false))
                throw new InvalidOperationException("未确认清包商人窗口已关闭。");

            if (!await AuctionDeparture.CanVisitAsync(inventory, session, settings.BagFilter, logger, token).ConfigureAwait(false))
                return result;
            var departure = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (departure.Session != session || departure.Life != HuntLife.Alive || departure.OnTaxi != false)
                throw new InvalidOperationException("角色状态或会话已变化。");
            arrived = settings.City is not null
                ? await CityAuctionAsync(settings.City, game, navigation, departure, logger, token, navigationReach).ConfigureAwait(false)
                : await ApproachAuctioneerAsync(auctioneer, game, navigation, departure, settings.TaxiDistanceThreshold, logger, token)
                    .ConfigureAwait(false);
            logger.Info("maintenance.auction.arrived",
                new Dictionary<string, object?> { ["entryId"] = auctioneer.EntryId, ["mapId"] = auctioneer.MapId });
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is (InvalidOperationException or IOException or TimeoutException))
        {
            logger.Error("maintenance.auction.travel_failed", error,
                new Dictionary<string, object?> { ["entryId"] = auctioneer.EntryId, ["mapId"] = auctioneer.MapId });
            return result with { AuctionTravel = new(auctioneer.Name, error.Message) };
        }

        var travel = new AuctionTravelResult(auctioneer.Name);
        try
        {
            if (list is null) throw new InvalidOperationException("未执行拍卖行上架。");
            var rules = inventory.CurrentAuctionRules(settings.BagFilter);
            var listing = await list(arrived, auctioneer, rules, token).ConfigureAwait(false);
            return result with { AuctionTravel = travel with { Listing = listing } };
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is (InvalidOperationException or IOException or TimeoutException or OperationCanceledException))
        {
            logger.Error("maintenance.auction.listing_failed", error,
                new Dictionary<string, object?> { ["entryId"] = auctioneer.EntryId, ["mapId"] = auctioneer.MapId });
            return result with { AuctionTravel = travel with { Listing = new(0, 0, 0, Failure: error.Message) } };
        }
    }

    internal static async Task FaceAuctioneerAsync(CleanupNpcBinding auctioneer, HuntWorld arrived, IHuntSession game,
        CancellationToken token)
    {
        if (auctioneer.Position is not { } target || !CanFace(arrived) ||
            await game.FaceAsync(arrived, target, (world, _) => Task.FromResult(CanFace(world)), token, precise: true)
                .ConfigureAwait(false) != HuntMove.Arrived ||
            !CanFace(await game.ReadWorldAsync(token).ConfigureAwait(false)))
            throw new InvalidOperationException("已走到拍卖师附近，但未确认视角对准拍卖师。");

        bool CanFace(HuntWorld world) =>
            world.Session == arrived.Session && world.Life == HuntLife.Alive && world.OnTaxi == false &&
            world.Position.MapId == auctioneer.MapId && auctioneer.Position is { } spot &&
            Math.Abs(world.Position.Point.Z - spot.Z) <= 2.5m &&
            PathRecordingBuffer.Distance(world.Position.Point, spot) <= CleanupNpcBinding.AuctionApproachReach;
    }

    internal static async Task<HuntWorld> ApproachAuctioneerAsync(CleanupNpcBinding auctioneer, IHuntSession game,
        IHuntNavigation navigation, HuntWorld start, int taxiThreshold, IAppLogger logger, CancellationToken token)
    {
        if (game is IAuctionMailboxSession mailbox)
        {
            try
            {
                var area = await ApproachNpcAsync(auctioneer, game, navigation, start, token, taxiThreshold, logger,
                    auctioneerDestination: true, reachOverride: (double)IAuctionMailboxSession.AreaReach).ConfigureAwait(false);
                await mailbox.VisitMailboxAsync(area, auctioneer, navigation, async cancellation =>
                {
                    var now = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
                    return now.Session == start.Session && now.Life == HuntLife.Alive && now.OnTaxi == false &&
                        now.Target is not { Defending: true, Health: > 0 };
                }, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is InvalidOperationException or IOException or InvalidDataException or TimeoutException)
            {
                logger.Warn("mailbox.detour_failed", new Dictionary<string, object?>
                {
                    ["entryId"] = auctioneer.EntryId, ["processId"] = start.Session.ProcessId, ["reason"] = error.Message
                });
            }
            var afterMail = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (afterMail.Session != start.Session || afterMail.Life != HuntLife.Alive || afterMail.OnTaxi != false)
                throw new InvalidOperationException("邮箱操作后角色状态或会话已变化。");
            start = afterMail;
        }
        return await ApproachAuctioneerAfterMailboxAsync(auctioneer, game, navigation, start, taxiThreshold, logger, token)
            .ConfigureAwait(false);
    }

    internal static async Task<HuntWorld> ApproachAuctioneerAfterMailboxAsync(CleanupNpcBinding auctioneer, IHuntSession game,
        IHuntNavigation navigation, HuntWorld start, int taxiThreshold, IAppLogger logger, CancellationToken token)
    {
        var arrived = await ApproachNpcAsync(auctioneer, game, navigation, start, token, taxiThreshold, logger,
            auctioneerDestination: true).ConfigureAwait(false);
        await FaceAuctioneerAsync(auctioneer, arrived, game, token).ConfigureAwait(false);
        return arrived;
    }

    internal static Task<HuntWorld> ApproachMerchantAsync(CleanupNpcBinding npc, IHuntSession game,
        IHuntNavigation navigation, HuntWorld start, CancellationToken token,
        int taxiThreshold = MaintenanceSettings.DefaultTaxiDistanceThreshold, IAppLogger? logger = null) =>
        ApproachNpcAsync(npc, game, navigation, start, token, taxiThreshold, logger, auctioneerDestination: false);

    private static async Task<HuntWorld> ApproachNpcAsync(CleanupNpcBinding npc, IHuntSession game,
        IHuntNavigation navigation, HuntWorld start, CancellationToken token, int? taxiThreshold, IAppLogger? logger,
        bool auctioneerDestination, double? reachOverride = null)
    {
        var destination = npc.Position ?? throw new InvalidOperationException("请先绑定清包商人。");
        if (start.Position.MapId != npc.MapId)
            throw new InvalidOperationException("清包商人不在当前地图。");
        if (start.Life != HuntLife.Alive)
            throw new InvalidOperationException("角色死亡，地面寻路已停止。");
        var arrival = auctioneerDestination ? RouteArrival.Auctioneer : RouteArrival.Ground(ManualMerchantReach);
        if (reachOverride is { } radiusOverride) arrival = arrival with { Radius = radiusOverride };
        var interaction = auctioneerDestination ? arrival : RouteArrival.Ground(MerchantInteraction.Reach);
        if (arrival.Contains(start.Position.Point, destination)) return start;

        var departure = start;
        var taxiLeg = false;
        var initial = new Lazy<CoordinateRoute?>(() => navigation.PlanArrival(start.Position, destination, arrival, token));
        if (taxiThreshold is int threshold && game is IHuntTaxiSession taxi)
        {
            departure = await DmaPointTaxi.BeforeGroundWalkAsync(auctioneerDestination ? "manual_auction" : "manual_merchant",
                game, taxi, navigation, start, destination, arrival, threshold, null,
                logger ?? NoOpAppLogger.Instance, token, deferredGround: initial).ConfigureAwait(false);
            if (departure.OnTaxi == true)
                throw new InvalidOperationException(auctioneerDestination ? "角色仍在飞行中。" : "角色仍在飞行中，无法打开商人。");
            if (arrival.Contains(departure.Position.Point, destination)) return departure;
            taxiLeg = departure.Position.Point != start.Position.Point;
        }
        var route = taxiLeg ? navigation.PlanArrival(departure.Position, destination, arrival, token, taxiLeg: true) : initial.Value;

        for (var attempt = 0; ; attempt++)
        {
            if (route is not { Waypoints.Count: > 0 } || route.MapId != npc.MapId || !arrival.Contains(route.Waypoints[^1], destination))
                throw new InvalidOperationException(auctioneerDestination ? "找不到前往拍卖师的可走路线。" : "找不到前往清包商人的可走路线。");
            var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (!SameLivingSession(current) || PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5)
                throw new InvalidOperationException("规划期间角色状态或位置已变化，请重试。");

            var retry = auctioneerDestination && attempt == 0;
            HuntMove moved;
            HuntRoutePoint? blockedWaypoint = null;
            try
            {
                var walk = route.ToWalkRequest();
                // Inside the auction area the last approach can pass counters and mailboxes.
                if (auctioneerDestination && reachOverride is null && route.Length <= (double)IAuctionMailboxSession.AreaReach)
                    walk = walk with { SmoothGround = null };
                moved = await game.MoveAsync(current, walk,
                    (world, _) => Task.FromResult(SameLivingSession(world)), token).ConfigureAwait(false);
            }
            catch (RouteWalkBlockedException error) when (retry && !token.IsCancellationRequested)
            {
                moved = HuntMove.Blocked;
                blockedWaypoint = error.BlockedWaypoint;
            }
            if (moved == HuntMove.Blocked && retry)
            {
                departure = await game.ReadWorldAsync(token).ConfigureAwait(false);
                if (!SameLivingSession(departure)) throw new InvalidOperationException("角色状态或会话已变化。");
                if (arrival.Contains(departure.Position.Point, destination)) return departure;
                if (blockedWaypoint is { } blocked &&
                    navigation.PlanBlockedSideStep(departure.Position, blocked, token) is { Waypoints.Count: 1 } step)
                {
                    try
                    {
                        await game.MoveAsync(departure, step.ToWalkRequest() with { ReachDistance = .30m, SmoothGround = null },
                            (world, _) => Task.FromResult(SameLivingSession(world)), token).ConfigureAwait(false);
                        departure = await game.ReadWorldAsync(token).ConfigureAwait(false);
                        if (!SameLivingSession(departure)) throw new InvalidOperationException("角色状态或会话已变化。");
                        logger?.Info("maintenance.auction.approach_side_step", new Dictionary<string, object?>
                        {
                            ["entryId"] = npc.EntryId, ["from"] = step.Start, ["position"] = departure.Position.Point
                        });
                    }
                    catch (RouteWalkBlockedException error) when (!token.IsCancellationRequested)
                    {
                        logger?.Warn("maintenance.auction.approach_side_step_blocked",
                            new Dictionary<string, object?> { ["entryId"] = npc.EntryId, ["reason"] = error.Message });
                        departure = await game.ReadWorldAsync(token).ConfigureAwait(false);
                    }
                }
                route = navigation.PlanArrival(departure.Position, destination, arrival, token, taxiLeg: taxiLeg);
                continue;
            }
            if (moved != HuntMove.Arrived)
                throw new InvalidOperationException(auctioneerDestination ? "前往拍卖师的路线已中断。" : "前往清包商人的路线已中断。");
            var arrived = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (!SameLivingSession(arrived) || !interaction.Contains(arrived.Position.Point, destination))
                throw new InvalidOperationException(auctioneerDestination ? "未确认抵达拍卖师附近。" : "未确认抵达清包商人，整备已停止。");
            return arrived;
        }

        bool SameLivingSession(HuntWorld world) =>
            world.Session == start.Session && world.Position.MapId == npc.MapId && world.Life == HuntLife.Alive &&
            (!auctioneerDestination || world.OnTaxi == false);
    }
}
