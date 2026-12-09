using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;
using Wow.Infrastructure.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale(DmaGameSnapshotReader reader, DeviceProbeGuard guard, string executable,
    IAppLogger logger, Func<string> readClientDirectory, INavigationRadarStore radarMaps, NavigationMeshCache navigationCache)
{
    private const double ManualMerchantReach = 2.75;

    internal async Task<MerchantSaleResult> ExecuteAsync(AccountProfile account, MaintenanceSettings settings, CancellationToken token)
    {
        settings = settings.Normalize();
        var npc = settings.CleanupNpc ?? throw new InvalidOperationException("请先绑定清包商人。");
        var hardware = await reader.GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        return await guard.UseDmaLeaseAsync(hardware, Path.GetDirectoryName(executable)!, cancellation =>
            guard.UseKmBoxExclusiveAsync(hardware.KmBox, RunAsync, cancellation), token).ConfigureAwait(false);

        async Task<MerchantSaleResult> RunAsync(CancellationToken exclusive)
        {
            using var vmm = new WowReadOnlyVmm(hardware.DmaReadEndpoint);
            using var snapshots = new WowSkillSnapshotProvider(new WowSkillReader(vmm), logger);
            var address = hardware.KmBox;
            using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
            {
                IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac
            });
            try
            {
                var connected = await input.ConnectAsync(exclusive).ConfigureAwait(false);
                if (!connected.Success) throw new InvalidOperationException(connected.Error ?? "无法连接账号绑定的 KMBox。");

                var window = await snapshots.ReadMerchantAsync(exclusive, readSlots: false).ConfigureAwait(false);
                if (window.BlockingPopup || window.Held != MerchantCursorItem.Empty)
                    throw new InvalidOperationException("请先处理游戏弹窗或放下鼠标携带的物品。");
                if (window.Merchant == Guid.Empty)
                {
                    using var navigation = new DmaHuntNavigation(readClientDirectory, radarMaps, account.Automation.Obstacle,
                        navigationCache, logger);
                    var game = new DmaHuntSession(snapshots, input, input, cameraCalibration: account.Automation.CameraCalibration,
                        logger: logger, pointMouseMovement: account.PointMouseMovement);
                    var start = await game.ReadWorldAsync(exclusive).ConfigureAwait(false);
                    if (start.Session != window.Session)
                        throw new InvalidOperationException("整备期间角色或地图已变化。");
                    var arrived = await ApproachMerchantAsync(npc, game, navigation, start, exclusive,
                        settings.TaxiDistanceThreshold, logger).ConfigureAwait(false);
                    window = await game.OpenManualMerchantAsync(arrived, npc, exclusive).ConfigureAwait(false);
                }

                using var tradeDeadline = CancellationTokenSource.CreateLinkedTokenSource(exclusive);
                tradeDeadline.CancelAfter(TimeSpan.FromMinutes(3));
                return await SellAsync(settings, snapshots, input, logger, tradeDeadline.Token, expectedWindow: window,
                        pointMouseMovement: account.PointMouseMovement)
                    .ConfigureAwait(false);
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await input.ReleaseAllAsync(release.Token).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<HuntWorld> ApproachMerchantAsync(CleanupNpcBinding npc, IHuntSession game,
        IHuntNavigation navigation, HuntWorld start, CancellationToken token,
        int taxiThreshold = MaintenanceSettings.DefaultTaxiDistanceThreshold, IAppLogger? logger = null)
    {
        var destination = npc.Position ?? throw new InvalidOperationException("请先绑定清包商人。");
        if (start.Position.MapId != npc.MapId)
            throw new InvalidOperationException("清包商人不在当前地图。");
        if (start.Life != HuntLife.Alive)
            throw new InvalidOperationException("角色死亡，地面寻路已停止。");
        if (AtMerchant(start.Position.Point, ManualMerchantReach)) return start;

        var route = navigation.PlanTravelLeg(start.Position, destination, ManualMerchantReach, token);
        if (game is IHuntTaxiSession taxi)
        {
            var afterFlight = await DmaPointTaxi.BeforeGroundWalkAsync("manual_merchant", game, taxi, navigation, start, destination,
                (decimal)ManualMerchantReach, taxiThreshold, route, logger ?? NoOpAppLogger.Instance, token).ConfigureAwait(false);
            if (afterFlight.OnTaxi == true) throw new InvalidOperationException("角色仍在飞行中，无法打开商人。");
            if (AtMerchant(afterFlight.Position.Point, ManualMerchantReach)) return afterFlight;
            if (afterFlight.Position.Point != start.Position.Point)
                route = navigation.PlanTravelLeg(afterFlight.Position, destination, ManualMerchantReach, token);
        }
        if (route is null || route.MapId != npc.MapId || route.Waypoints.Count == 0 ||
            !AtMerchant(route.Waypoints[^1], ManualMerchantReach))
            throw new InvalidOperationException("找不到前往清包商人的可走路线。");
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (!SameLivingSession(current) || PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5)
            throw new InvalidOperationException("规划期间角色状态或位置已变化，请重试。");
        var moved = await game.MoveAsync(current, route.ToWalkRequest(), (world, _) => Task.FromResult(SameLivingSession(world)),
            token).ConfigureAwait(false);
        if (moved != HuntMove.Arrived)
            throw new InvalidOperationException("前往清包商人的路线已中断。");
        var arrived = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (!SameLivingSession(arrived) || !AtMerchant(arrived.Position.Point, MerchantInteraction.Reach))
            throw new InvalidOperationException("未确认抵达清包商人，整备已停止。");
        return arrived;

        bool AtMerchant(HuntRoutePoint point, double reach) => Math.Abs(point.Z - destination.Z) <= 2.5m &&
            PathRecordingBuffer.Distance(point, destination) <= reach;
        bool SameLivingSession(HuntWorld world) =>
            world.Session == start.Session && world.Position.MapId == npc.MapId && world.Life == HuntLife.Alive;
    }
}
