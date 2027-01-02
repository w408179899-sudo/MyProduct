using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Hardware.Dma;
using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Application.Shell;
using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Hardware;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Desktop.Accounts;
using Wow.Desktop.Hardware;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Paths;
using Wow.Updater;

namespace Wow.Tests;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args is ["--hunt-upgrade-fixture", var config, "0" or "1" or "2"])
            return HuntTrainingTests.UpgradeFixture(config, int.Parse(args[2])).GetAwaiter().GetResult();
        if (args is ["--bench-hunt-training", var streams, "on" or "off"])
            return HuntTrainingTests.Benchmark(int.Parse(streams),args[2]=="on").GetAwaiter().GetResult();
        if (args is ["--navigation-cache-reader", var cachePath, var expectedSource])
            return NavigationMeshCacheTests.RunReader(cachePath, expectedSource);
        if (args is ["--navigation-sharing-worker", .. var shareArgs])
            return NavigationSharedMapTests.ReadWorker(shareArgs);
        if (args is ["--verify-navigation-sharing", .. var mapArgs])
            return NavigationSharedMapTests.Verify(mapArgs);
        if (args is ["--stream-route-pose", "fpga://devindex=12"])
            return WorkerSnapshotTests.RunRadarPositionProbeFixture();
        if (args is ["--worker", var recoveryLaunch, var recoveryPipe])
            return WorkerRecoveryTests.RunFixture(recoveryLaunch, recoveryPipe);
        if (args is ["--verify-radar-atlas", var bundle, var output])
            return RadarAtlasTests.VerifyBundle(bundle, output);
        if (args.SequenceEqual(["--discover-live"]))
            return DiscoverLive();
        if (args is ["--replay-elite-patrol", var patrolDirectory])
        {
            HuntTests.ReplayElitePatrol(patrolDirectory);
            return 0;
        }
        if (args is ["--verify-stormwind-services", var data, var source, .. var ids])
            return CityServiceTests.Verify(data, source, ids);
        if (args is ["--verify-city-navigation", var rootDirectory]) return CityCheck.Run(rootDirectory);
        if (args is ["--verify-stormwind-travel", var stormwindDirectory])
            return StormwindTravelTests.Verify(stormwindDirectory);
        if (args is ["--verify-ironforge-roaming", var cityDirectory])
            return IronforgeRoamingTests.Verify(cityDirectory).GetAwaiter().GetResult();
        if (args is ["--verify-ironforge-taxi", var taxiDirectory])
        {
            CollisionStepTests.VerifyIronforgeTaxi(taxiDirectory);
            return 0;
        }
        if (args is ["--verify-ironforge-auction", var ironforgeDirectory])
        {
            CollisionStepTests.VerifyIronforge(ironforgeDirectory);
            return 0;
        }
        if (args is ["--verify-navigation-bundle", var gameDirectory, var scriptDirectory])
        {
            NavigationBundleTests.CompareRealRoute(gameDirectory, scriptDirectory);
            return 0;
        }
        if (args is ["--verify-orgrimmar-repair-roundtrip", var navigationDirectory])
        {
            NavigationBundleTests.VerifyOrgrimmarRepairRoundtrip(navigationDirectory);
            return 0;
        }
        if (args is ["--verify-inn-doorway", var innNavigationDirectory])
        {
            NavigationBundleTests.VerifyInnDoorway(innNavigationDirectory);
            return 0;
        }
        if (args is ["--verify-shadowprey-hunt-start", var shadowpreyNavigationDirectory])
        {
            NavigationBundleTests.VerifyShadowpreyHuntStart(shadowpreyNavigationDirectory);
            return 0;
        }
        if (args is ["--verify-durotar-mine", var mineDirectory])
        {
            NavigationBundleTests.VerifyDurotarMine(mineDirectory);
            return 0;
        }
        if (args is ["--verify-durotar-maintenance-return", var durotarDirectory])
            return NavigationBundleTests.VerifyDurotarMaintenanceReturn(durotarDirectory) ? 0 : 1;
        if (args is ["--verify-shadowprey-maintenance-travel", var shadowpreyMaintenanceDirectory])
        {
            NavigationBundleTests.VerifyShadowpreyMaintenanceTravel(shadowpreyMaintenanceDirectory);
            return 0;
        }
        if (args is ["--execute-route-live", var accountName, var routeName])
            return RouteExecutionTests.LiveAsync(accountName, routeName, fromStart: false).GetAwaiter().GetResult();
        if (args is ["--execute-route-live", var startAccountName, var startRouteName, "--from-start"])
            return RouteExecutionTests.LiveAsync(startAccountName, startRouteName, fromStart: true).GetAwaiter().GetResult();
        if (args is ["--execute-route-live", var loopAccountName, var loopRouteName, "--loop"])
            return RouteExecutionTests.LiveAsync(loopAccountName, loopRouteName, fromStart: true, rounds: 2).GetAwaiter().GetResult();
        if (args is ["--execute-route-live", var repeatAccountName, var repeatRouteName, "--loop", var rounds]
            && int.TryParse(rounds, out var count) && count > 0)
            return RouteExecutionTests.LiveAsync(repeatAccountName, repeatRouteName, fromStart: true, rounds: count).GetAwaiter().GetResult();
        if (args is ["--verify-live", var bindingKey, var endpoint, var ip, var port, var mac]
            && int.TryParse(port, out var portNumber))
            return VerifyLive(bindingKey, endpoint, new KmBoxAddress(ip, portNumber, mac));
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
        (string Name, Action Test)[] tests =
        [
            ("三级剥皮 按需检查刀具及专业", () => HuntTests.SkinningReadScopeAsync().GetAwaiter().GetResult()),
            ("三级剥皮 满箭和非猎人跨地图自动选师", () => HuntTests.LevelThreeSkinningAsync().GetAwaiter().GetResult()),
            ("三级剥皮 下坡卡点与专业确认", SkinningTests.RouteAndPrompt),
            ("三级剥皮 单把小刀与箭束分开", SkinningTests.Knife),
            ("按需补齐 整备字段逐轮累计和取消", () => InventoryTests.SupplyActionRoundAsync().GetAwaiter().GetResult()),
            ("按需补齐 整备按缺项补读与时效隔离", () => InventoryTests.SupplyRoundBoundariesAsync().GetAwaiter().GetResult()),
            ("按需补齐 出售清单物品字段", () => InventoryTests.SaleInventoryRoundAsync().GetAwaiter().GetResult()),
            ("按需补齐 移动坐标镜头", () => HuntTests.PoseRoundAsync().GetAwaiter().GetResult()),
            ("移动隔离 后台玩家刷新让行怪物扫描并恢复", () => HuntTests.MovementPlayersYieldToSurveyAsync().GetAwaiter().GetResult()),
            ("移动隔离 玩家扫描不阻塞转向和姿态", () => HuntTests.PlayerScanYieldsToMovementAsync().GetAwaiter().GetResult()),
            ("按需定位 宠物与目标跨缺页及目标未核实", HuntTests.ObjectPageLookup),
            ("按需定位 剥皮只读取指定桶", HuntTests.SkinningBuckets),
            ("移动隔离 玩家表分段和身份核验", HuntTests.PlayerScanBoundedReads),
            ("移动隔离 始终按住右键换目标", () => HuntTests.KeepRightOnRetargetAsync().GetAwaiter().GetResult()),
            ("移动隔离 拖动中途危险和死亡立即打断", () => HuntTests.InterruptDragAsync().GetAwaiter().GetResult()),
            ("移动隔离 行进发键前复核新朝向", () => HuntTests.MovingCastRechecksYawAsync().GetAwaiter().GetResult()),
            ("移动隔离 玩家扫描超时和角色切换", () => HuntTests.MovementPlayersAndSessionAsync().GetAwaiter().GetResult()),
            ("自由打怪 距挂机点333码遇到冬狼就开打，清空后继续赶路", () => HuntTests.FightOnWayToCenterAsync().GetAwaiter().GetResult()),
#if WOW_LOCAL_AUCTION
            ("扫拍卖 重启期间手动停止不再发键", () => MerchantSaleTests.ScanBatchAsync(stopRestart: true).GetAwaiter().GetResult()),
            ("扫拍卖 确认时超时重启核对延迟扣款", () => MerchantSaleTests.ScanBatchAsync(true, delayedDebit: true, confirmTimeout: true).GetAwaiter().GetResult()),
            ("扫拍卖 连续刷新超时自动重启保留进度", () => MerchantSaleTests.ScanBatchAsync(stall: true).GetAwaiter().GetResult()),
            ("扫拍卖 成交后按新价连买和涨价回退", () => MerchantSaleTests.ScanFollowUpAsync().GetAwaiter().GetResult()),
            ("扫拍卖 材料列表筛选排序与选中", AuctionMaterialGrid),
            ("扫拍卖 材料刷新跨页去重且不购买", () => MerchantSaleTests.MaterialsAsync().GetAwaiter().GetResult()),
            ("扫拍卖 无转圈未扣款按设置补买", () => MerchantSaleTests.ScanBatchAsync(true, silent: true).GetAwaiter().GetResult()),
            ("扫拍卖 重开期间延迟扣款不补单", () => MerchantSaleTests.ScanBatchAsync(true, delayedDebit: true).GetAwaiter().GetResult()),
            ("扫拍卖 重开后未扣款补买", () => MerchantSaleTests.ScanBatchAsync(true).GetAwaiter().GetResult()),
            ("扫拍卖 超时重开和逐件限购", () => MerchantSaleTests.ScanBatchAsync().GetAwaiter().GetResult()),
            ("扫拍卖 刷新旧价和提交前复核", () => MerchantSaleTests.ScanAsync().GetAwaiter().GetResult()),
            ("扫拍卖 整备循环收件后余额不足可停止", () => MerchantSaleTests.ScanCycleAsync(remainLow: true).GetAwaiter().GetResult()),
            ("扫拍卖 关闭每小时整备后跨小时继续买", () => MerchantSaleTests.ScanCycleAsync(hourly: false).GetAwaiter().GetResult()),
            ("扫拍卖 整备循环按时收件上架继续购买", () => MerchantSaleTests.ScanCycleAsync().GetAwaiter().GetResult()),
            ("扫拍卖 远离邮箱时不依赖隐藏窗口", () => HuntTests.ScanMailboxTravelAsync().GetAwaiter().GetResult()),
            ("扫拍卖 邮箱中断重试和取消", () => HuntTests.ScanDrainAsync().GetAwaiter().GetResult()),
            ("扫拍卖 绑定附近邮箱", () => HuntTests.ScanMailboxBindingAsync().GetAwaiter().GetResult()),
            ("扫拍卖 绑定拍卖师寻路与余额保护", () => MerchantSaleTests.ScanApproachAsync().GetAwaiter().GetResult()),
            ("扫拍卖 上架实时第三价、时限与提交复核", () => MerchantSaleTests.ScanListingAsync().GetAwaiter().GetResult()),
            ("扫拍卖 限价和单件保护", AuctionScanTests.Price),
#endif
            ("按需补齐 商人格位多次合并", () => MerchantSaleTests.MerchantSlotAssemblyAsync().GetAwaiter().GetResult()),
            ("按需补齐 商人格位结构隔离", () => MerchantSaleTests.MerchantSlotIsolationAsync().GetAwaiter().GetResult()),
            ("按需补齐 维护动作反馈", () => HuntTests.ActionCareFieldsAsync().GetAwaiter().GetResult()),
            ("正式快照约束 确认逐轮新快照 商人格位短读与取消", () => MerchantSaleTests.FreshSaleFeedbackAsync().GetAwaiter().GetResult()),
            ("正式快照约束 确认逐轮新快照 开包后短读不重发", () => MerchantSaleTests.SaleBagFeedbackAfterShortReadsAsync().GetAwaiter().GetResult()),
            ("正式快照约束 确认逐轮新快照 挂机反馈短读与恢复", () => HuntTests.HuntFeedbackRequiresNewPublicationAsync().GetAwaiter().GetResult()),
            ("雷达地图 商人只收录当前会话正式发布", () => MerchantSaleTests.RadarMerchantPublicationAsync().GetAwaiter().GetResult()),
            ("雷达地图 正式快照约束 共享资料隔离采集器", RadarAtlasTests.Boundaries),
            ("雷达地图 内置墙与本地墙合并、开缺口及分层", NavigationRadarTests.BuiltInIronforgeWall),
            ("雷达地图 拍卖师与飞行师实测点去重及刷新", RadarAtlasTests.Services),
            ("雷达地图 NPC 放大后保留图标和点选", RadarAtlasTests.ZoomedNpc),
            ("雷达地图 NPC 铁炉堡任务落点与楼层限制", RadarAtlasTests.NpcArrival),
            ("动态落点 隔墙、栏杆、断层和窄桥", CollisionStepTests.ArrivalBarriers),
            ("动态落点 先近后远和停车精度", CollisionStepTests.ArrivalPriority),
            ("雷达地图 NPC 密集标记按最近圆点命中", RadarAtlasTests.NearbyMarkers),
            ("雷达地图 NPC 楼层切换更新标记和命中区域", RadarAtlasTests.NpcFloorModes),
            ("雷达地图 旧资料导入和损坏隔离", RadarAtlasTests.Migration),
            ("雷达地图 内置 NPC 首次导入和本地优先", RadarAtlasTests.BuiltInNpcs),
            ("整备飞行 内置资料 无本地数据库也可规划", RadarCatalogTests.Portable),
            ("整备飞行 内置资料 无站位表时保存新航点与返程", RadarCatalogTests.Learn),
            ("雷达地图 内置 NPC 旧库同位置换实例后不恢复旧站", RadarCatalogTests.Legacy),
            ("雷达标记 四色、等级、尺寸和楼层", NavigationRadarTests.LiveUnitColors),
            ("雷达标记 玩家隔离与会话清除", () => Task.Run(HuntTests.RadarUnitPublicationAsync).GetAwaiter().GetResult()),
            ("雷达地图 图层控制", RadarAtlasTests.Controls),
            ("雷达与飞行、拍卖师的到达边界", NavigationRadarTests.ArrivalLimits),
            ("雷达走过去 单层斜坡使用点击处地面高度", NavigationRadarTests.WalkOnSlope),
            ("雷达详细地面、多层选点、缓存与莫沙彻绕行预览", NavigationRadarTests.DetailSurface),
            ("雷达地图 多层高度与斜坡", RadarAtlasTests.Floors),
            ("雷达地图 中文地名与服务分类", RadarAtlasTests.Catalog),
            ("雷达地图 跨账号共享与被动更新", RadarAtlasTests.Sharing),
            ("雷达地图 空闲补扫限流和隔离", RadarAtlasTests.Scanning),
            ("雷达绕障运行请求、开缺口和跨楼层隔离", NavigationRadarTests.DetourAndGap),
            ("雷达门口地面、墙体碰撞和高度检查", NavigationRadarTests.DoorGeometry),
            ("雷达画墙、切缺口、撤销和共享地图保存", NavigationRadarTests.StoreAndEditor),
            ("雷达地形随视野补读、全图查看、切楼层和切地图", NavigationRadarTests.TerrainFollowsViewport),
            ("雷达上北右东，缩放、拖动和取点按同一坐标", NavigationRadarTests.NorthUpEastRight),
            ("雷达左键拖动时补读地形，轻点保留编辑", NavigationRadarTests.LeftDragPansAndLoadsTerrain),
            ("雷达拖出角色附近后补读可走区域与碰撞", NavigationRadarTests.CollisionFollowsPannedViewport),
            ("雷达拖回已加载区域时直接复用地图图层", NavigationRadarTests.ReturningToLoadedAreaReusesLayers),
            ("雷达预生成 多层碰撞和缩放一致", NavigationRadarTests.OverviewLayers),
            ("雷达视野缓存跨账号复用，重启后按数据版本和楼层恢复", NavigationRadarTests.RadarViewsSurviveClosingAndRestart),
            ("雷达视野缓存超出预算时释放最久未使用的区域", NavigationRadarTests.RadarViewportCacheRespectsBudget),
            ("雷达实时移动、换图和关闭后取消读取", NavigationRadarTests.LivePositionFollowsMovement),
            ("雷达角色居中与剩余紫线全显、缩放和独立开关", NavigationRadarTests.RemainingRouteFollowsPlayer),
            ("雷达跟随平移复用底图且保持标记对齐", NavigationRadarTests.TrackingReusesGroundRaster),
            ("雷达实时路线重算替换、独立预览和停止清除", NavigationRadarTests.LiveRouteReplacesPlannedPathWithoutErasingPreview),
            ("雷达走路交接位置读取，停止和关闭都取消移动", NavigationRadarTests.WalkStopsAndRestoresLivePosition),
            ("雷达走路距离默认 30000 码且可调整", NavigationRadarTests.WalkUsesConfigurableDistanceLimit),
            ("雷达中英文导航文案", NavigationRadarTests.NavigationLabelsAreLocalized),
            ("雷达复用已发布位置，忙时保留，空闲时补读", () => HuntTests.RadarReusesPublishedPoseWithoutWaitingForCombatAsync().GetAwaiter().GetResult()),
            ("雷达实时路线由后台移动发布并按会话清除", () => HuntTests.RadarPublishesOnlyActiveNavigationRouteAsync().GetAwaiter().GetResult()),
            ("寻路数据包包含地形、模型及碰撞组并可脱离客户端读取", NavigationBundleTests.ExportsReferencedFiles),
            ("固定整备 暴风城配置保留手动绑定和炉石开关", StormwindTravelTests.FixedSettings),
            ("固定整备 铁炉堡枪弓分层及四段衔接", StormwindTravelTests.Ironforge),
            ("固定整备 铁炉堡挂机按装备选商人", () => HuntTests.IronforgeMerchantAsync().GetAwaiter().GetResult()),
            ("维修炉石 等待时不重启，修好后恢复", () => HuntTests.RepairWaitAsync().GetAwaiter().GetResult()),
            ("主城双Buff 飞往奥格瑞玛并等齐后飞回原站", () => HuntTests.CityBuffFlightAsync().GetAwaiter().GetResult()),
            ("主城双Buff 铁炉堡炉石落地后前往飞行师", () => HuntTests.CityBuffHearthstoneAsync().GetAwaiter().GetResult()),
            ("主城双Buff 定时到飞行师等待并返回挂机点", () => HuntTests.CityBuffAsync().GetAwaiter().GetResult()),
            ("炉石落地停机 普通满包", () => HuntTests.HearthstoneWorkAsync(false, stop: true).GetAwaiter().GetResult()),
            ("炉石落地停机 全拍卖未绑拍卖师跨会话", () => HuntTests.HearthstoneWorkAsync(true, true, true).GetAwaiter().GetResult()),
            ("炉石整备 铁炉堡全拍卖保留雷姆斯并等待背包恢复", () => HuntTests.HearthstoneWorkAsync(true, true).GetAwaiter().GetResult()),
            ("炉石整备 满包回城跨会话保留出售并等待复核", () => HuntTests.HearthstoneWorkAsync(false).GetAwaiter().GetResult()),
            ("炉石整备 丢弃检查失败仍回城且不重复交易", () => HuntTests.HearthstoneWorkAsync(true).GetAwaiter().GetResult()),
            ("维修炉石 跨图待交易低等级和普通商人", () => HuntTests.RepairHearthstoneAsync().GetAwaiter().GetResult()),
            ("固定整备 奥格瑞玛挂机整备恢复", () => HuntTests.OrgrimmarRestartAsync().GetAwaiter().GetResult()),
            ("固定整备 奥格瑞玛站点、绕车、飞行和上塔", StormwindTravelTests.Orgrimmar),
            ("暴风城法师塔 触发区和下层落点不能混用", CityServiceTests.TowerFloors),
            ("暴风城 希尔顿邮箱和大厅接入拍卖师路线", StormwindTravelTests.HiltonApproach),
            ("固定整备 暴风城四段路线衔接", StormwindTravelTests.FixedLegs),
            ("固定整备 暴风城往返航线", StormwindTravelTests.CityFlights),
            ("通用航线 铁炉堡普通拍卖往返和无槽位站名", HuntTests.AuctionFlightDirectory),
            ("通用航线 拍卖返程途中在线休息炉石落地后恢复", HuntTests.RestAfterAuctionFlight),
            ("通用航线 休息结束已落地不覆盖实测耗时", HuntTests.RestoredLandingTime),
            ("固定整备 炉石仅按冷却判断，点击前复核", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("stormwind").GetAwaiter().GetResult()),
            ("精细地形网格 分层、窄门、墙体、动态避让和取消", StormwindTravelTests.GridSafety),
            ("精细地形网格 门槛上下双向行走并复核动态避让", CollisionStepTests.PassableStep),
            ("精细地形网格 预制碰撞跨区块拼接和只读复用", CollisionStepTests.PreparedTiles),
            ("精细地形网格 起点纠偏不跨层穿墙", CollisionStepTests.CorrectDeparture),
            ("精细地形网格 起点纠偏停稳确认", () => RouteExecutionTests.ConfirmCorrectionAsync().GetAwaiter().GetResult()),
            ("精细地形网格 矮墙、断层、低顶和高台不可当作门槛", CollisionStepTests.RejectBarriers),
            ("精细地形网格 挂机整备柜台前停靠仍需复核距离", () => HuntTests.MerchantCounterAsync().GetAwaiter().GetResult()),
            ("寻路目录识别 71346 新公开的地图与 WDT", NavigationBundleTests.RegistersMapsUnlockedBy71346),
            ("流程续接 去飞行师及购票后重启", () => HuntTests.AuctionFlightRetriesAsync(true).GetAwaiter().GetResult()),
            ("修理旧单 全部耐久持续未变后解除等待并重新整备", () => MerchantSaleTests.UnchangedRepairRecoveryAsync().GetAwaiter().GetResult()),
            ("流程续接 修理提交后中断只核对耐久", () => MerchantSaleTests.RestartServiceAsync(true).GetAwaiter().GetResult()),
            ("流程续接 补箭提交后中断只核对箭袋", () => MerchantSaleTests.RestartServiceAsync(false).GetAwaiter().GetResult()),
            ("流程续接 出售点击后进程中断只核对结果", () => MerchantSaleTests.SaleConfirmationResumesAfterCancellationAsync(true).GetAwaiter().GetResult()),
            ("流程续接 损坏挂机存档不影响交易", () => HuntTests.InvalidWorkflowAsync().GetAwaiter().GetResult()),
            ("流程续接 多点打怪、休息、清空和换角隔离", () => HuntTests.PatrolWorkflowAsync().GetAwaiter().GetResult()),
            ("流程续接 楼梯中途接回同层固定路径", NavigationBundleTests.ResumeDescent),
            ("流程续接 居中复位", () => RouteExecutionTests.RecoversUnchangedCameraAsync().GetAwaiter().GetResult()),
            ("流畅寻路 固定路线连续按住 W 及终点释放", () => SmoothRouteTests.FollowsAsync().GetAwaiter().GetResult()),
            ("流畅寻路 附魔店离地后停稳再判地面", () => SmoothRouteTests.SettleBeforeReplanAsync().GetAwaiter().GetResult()),
            ("流畅寻路 站上高物后沿已确认路线延伸一次纠偏", () => SmoothRouteTests.RaisedObjectAsync().GetAwaiter().GetResult()),
            ("流畅寻路 常驻地形局部绕行与动态禁行", SmoothRouteTests.Detour),
            ("流畅寻路 移动避障 危险怪逼近退让并恢复", SmoothMovingObstacleTests.ApproachingDangerRetreatsAndResumes),
            ("流畅寻路 移动避障 怪群逼近退让并恢复", SmoothMovingObstacleTests.ApproachingGroupRetreatsAndResumes),
            ("流畅寻路 移动避障 持续逼近提前延长退路", SmoothMovingObstacleTests.ExtendBeforeStopping),
            ("流畅寻路 移动避障 无路可退时停车", SmoothMovingObstacleTests.NoSafeRetreatStops),
            ("流畅寻路 移动避障 迎面避险快速转身与反馈中断", () => SmoothMovingObstacleTests.EmergencyTurnAsync().GetAwaiter().GetResult()),
            ("流畅寻路 移动避障 忽略其他楼层", SmoothMovingObstacleTests.DifferentFloorDoesNotRetreat),
            ("流畅寻路 移动避障 预测不跨会话且掉头消失立即更新", SmoothMovingObstacleTests.PredictionScope),
            ("流畅寻路 移动避障 横穿应提前规划", SmoothMovingObstacleTests.CrossingLead),
            ("流畅寻路 侧向截击 危险怪", SmoothSideInterceptTests.TangentialDanger),
            ("流畅寻路 侧向截击 抱团怪", SmoothSideInterceptTests.TangentialPack),
            ("流畅寻路 侧向截击 无地面", SmoothSideInterceptTests.NoSideExitStops),
            ("流畅寻路 移动避障 精英巡逻封路退让", SmoothMovingObstacleTests.PatrolAcrossGoal),
            ("流畅寻路 移动避障 观察延迟及时松键", () => SmoothMovingObstacleTests.SlowGuardReleasesForwardAsync().GetAwaiter().GetResult()),
            ("流畅寻路 移动避障 延迟后等新一轮守卫再走", () => SmoothMovingObstacleTests.ResumeAfterFreshGuardAsync().GetAwaiter().GetResult()),
            ("并行寻路 四次保护停车后仍恢复原路线", () => SmoothMovingObstacleTests.ResumeAfterFreshGuardAsync(4).GetAwaiter().GetResult()),
            ("并行寻路 慢扫怪不中断探照和角度确认", () => HuntTests.ParallelTravelSurveyAsync().GetAwaiter().GetResult()),
            ("并行寻路 起步扫怪超时沿原路继续，重试发现怪物才停", () => HuntTests.ParallelTravelSurveyAsync(true).GetAwaiter().GetResult()),
            ("并行寻路 怪物表分块与短读", HuntTests.BoundedMonsterReads),
            ("并行寻路 换角色丢弃旧怪物扫描", () => HuntTests.DiscardLateSurveyAsync().GetAwaiter().GetResult()),
            ("并行寻路 同轮共享扫怪与定向复核隔离", () => HuntTests.SharedSurveyAsync().GetAwaiter().GetResult()),
            ("并行寻路 连续核实空怪物表允许起步", () => HuntTests.EmptyTravelSurveyAsync().GetAwaiter().GetResult()),
            ("流畅寻路 移动避障 单次观察挂起取消", () => SmoothMovingObstacleTests.HungGuardAsync().GetAwaiter().GetResult()),
            ("流畅寻路 移动避障 避险点等待超时不能报告到达", () => SmoothMovingObstacleTests.RefugeNeverCompletesAsync().GetAwaiter().GetResult()),
            ("流畅寻路 坡面落脚后入圈不能误记地形卡死", () => SmoothHazardEdgeTests.ProjectedSlopeAsync().GetAwaiter().GetResult()),
            ("流畅寻路 当前朝向即将入圈先松键", () => SmoothHazardEdgeTests.BrakeBeforeSteeringAsync().GetAwaiter().GetResult()),
            ("流畅寻路 失效后终止后台搜索", SmoothHazardEdgeTests.InvalidationStopsPendingSearch),
            ("流畅寻路 怪群离开后丢弃紧急绕行", SmoothHazardEdgeTests.GroupDisappearsBeforeAdoption),
            ("流畅寻路 紧急避险保留居中点", SmoothHazardEdgeTests.ProtectCenteredCorner),
            ("流畅寻路 远处怪群不重置同一段的进展", SmoothHazardEdgeTests.DistantConflictDoesNotResetProgress),
            ("流畅寻路 远处怪群不能拖延真实卡死的松键", () => SmoothHazardEdgeTests.StationaryWithDistantGroupAsync().GetAwaiter().GetResult()),
            ("流畅寻路 接入新路线不能清零 W 停滞计时", () => SmoothRouteTests.ReplacedWhileStuckAsync().GetAwaiter().GetResult()),
            ("流畅寻路 后台重算要复核拼接后的尾段", SmoothHazardEdgeTests.RecheckAppendedLeg),
            ("流畅寻路 旧绕行不能让角色调头", SmoothHazardEdgeTests.StalePlanDoesNotTurnBack),
            ("流畅寻路 窄桥 直桥保持 W", () => SmoothNarrowBridgeTests.StraightAsync().GetAwaiter().GetResult()),
            ("流畅寻路 窄桥 接近断面时观察延迟提前松键", () => SmoothNarrowBridgeTests.LatePoseAsync().GetAwaiter().GetResult()),
            ("流畅寻路 窄桥 同步阻塞时独立松键", () => SmoothNarrowBridgeTests.LatePoseAsync(synchronous: true).GetAwaiter().GetResult()),
            ("流畅寻路 窄桥 斜弯保持中心", SmoothNarrowBridgeTests.CenteredSlant),
            ("流畅寻路 窄桥 直角入口预留侧向余量", SmoothNarrowBridgeTests.CornerEntrance),
            ("流畅寻路 窄桥 斜桥沿路撤退并返回", SmoothMovingObstacleTests.SlantedBridgeRetreat),
            ("流畅寻路 窄桥 直角拐弯不出界", () => SmoothNarrowBridgeTests.RightAngleAsync().GetAwaiter().GetResult()),
            ("流畅寻路 窄桥 隔缝必须绕行", () => SmoothNarrowBridgeTests.ReturnAcrossGapAsync().GetAwaiter().GetResult()),
            ("固定整备 精确路段前后恢复探照", () => SmoothExecutionTests.FixedLegsAsync().GetAwaiter().GetResult()),
            ("流畅寻路 执行反馈 连续弯道按实时朝向积分只起步一次", () => SmoothExecutionTests.BendFeedbackAsync().GetAwaiter().GetResult()),
            ("流畅寻路 执行反馈 保护点与跨楼层禁止切弯", SmoothExecutionTests.ProtectedCorners),
            ("流畅寻路 穿门 前后宽路连续行走", () => SmoothExecutionTests.DoorWalkAsync(false, false).GetAwaiter().GetResult()),
            ("流畅寻路 穿门 室内精确出门后恢复", () => SmoothExecutionTests.DoorWalkAsync(true, false).GetAwaiter().GetResult()),
            ("流畅寻路 穿门 出门断路释放按键", () => SmoothExecutionTests.DoorWalkAsync(false, true).GetAwaiter().GetResult()),
            ("流畅寻路 穿门 出口网格缺失不再起步", () => SmoothExecutionTests.DoorWalkAsync(false, false, true).GetAwaiter().GetResult()),
            ("流畅寻路 局部探照 全周回接和安全边界", SmoothExecutionTests.LocalProbe),
            ("流畅寻路 局部探照 起步和卡住恢复", () => SmoothExecutionTests.LocalWalkAsync().GetAwaiter().GetResult()),
            ("流畅寻路 南门小径 起步贴边时补查相邻方向之间的落点", SmoothExecutionTests.NarrowEntrance),
            ("流畅寻路 雷达贴边 出口调整后重新检查起步拐点", () => SmoothExecutionTests.RecheckEntrance(false)),
            ("流畅寻路 雷达贴边 保护落点并拒绝危险或断开的入口", () => SmoothExecutionTests.RecheckEntrance(true)),
            ("流畅寻路 执行反馈 取消拒绝危险与断路均释放输入", () => SmoothExecutionTests.InterruptionsAsync().GetAwaiter().GetResult()),
            ("流畅寻路 执行反馈 正式快照换角或死亡中断", () => HuntTests.SmoothSessionChangeAsync().GetAwaiter().GetResult()),
            ("流程续接 转向有新姿态不重载", () => HuntTests.MovementWithoutReloadAsync(false, true).GetAwaiter().GetResult()),
            ("流程续接 拍卖开窗失败重试", () => HuntTests.AutomaticAuctionLastAsync("open_retry").GetAwaiter().GetResult()),
            ("流程续接 新控制器恢复维护", () => HuntTests.AutomaticAuctionLastAsync("restart").GetAwaiter().GetResult()),
            ("寻路回归 奥格旅店到飞行师固定路线", NavigationBundleTests.OrgrimmarInnAscent),
            ("寻路回归 奥格瑞玛飞行点到拍卖师固定路线及安全回退", NavigationBundleTests.OrgrimmarAuctionDescent),
            ("雷达地形跨地块和海拔、有效地形总览及地洞", NavigationBundleTests.RadarTerrainFromClientTiles),
            ("雷达远距离预览与走路规划使用相同航点", NavigationBundleTests.RadarPreviewsDistantClientRoute),
            ("寻路缓存跨重启复用、隔离门口修改和修复损坏", NavigationMeshCacheTests.PersistsAndRecovers),
            ("寻路缓存读取预生成区块、限制内存并保存启动位置", NavigationMeshCacheTests.SharesPrebuiltTilesAndBoundsMemory),
            ("寻路缓存处理并发、取消和磁盘不可写", NavigationMeshCacheTests.CoordinatesBuildsAndCancellation),
            ("寻路缓存跨进程等待同一块时可取消，完成后复用", NavigationMeshCacheTests.SharesBetweenProcesses),
            ("寻路缓存 十进程只读映射共享物理页", NavigationSharedMapTests.ReadOnlyPages),
            ("寻路缓存只忽略地图清单变化，隔离几何修改", NavigationMeshCacheTests.SharesUnchangedGeometry),
            ("寻路缓存流畅挂机预热普通和精细地图，查询不重复解码", NavigationMeshCacheTests.WarmsHuntCenter),
            ("寻路缓存移除地图文件后两个独立查询连续探照 1000 次", NavigationMeshCacheTests.TracesWithoutMapAccess),
            ("寻路缓存 共享目录只保留成品、重复执行和换账号修复", NavigationMeshCacheTests.PublishShared),
            ("寻路缓存 完整预生成冷启动、跨块、错误及修复", NavigationMeshCacheTests.PreparedRoutes),
            ("寻路缓存预生成补充精细区块并跨重启复用", NavigationMeshCacheTests.PrebuildsBothResolutions),
            ("账号默认隐藏寻路页签，绕障雷达和自由打怪选起点仍可使用", AccountRadarFlow),
            ("范围打怪中英文坐标增删排序和独立半径保存", AreaSettingsRoundTrip),
            ("自由打怪挂机点独立按名称保存地图和坐标", FreeHuntPointPresetPersistence),
            ("自由打怪显示当前挂机点名称并恢复选中项", AccountFreeHuntPointSelectionRestores),
            ("配置保存、按 ID 修改和删除", RoundTrip),
            ("USB、VMM、KMBox 绑定冲突", RejectConflicts),
            ("设备离线与变更身份", VerifyBindingIdentity),
            ("DMA 与 KMBox 各自返回结果", IndependentTests),
            ("取消探测", CancelTest),
            ("并发修改保留每份配置", ConcurrentUpdates),
            ("损坏配置保留原内容", CorruptionDoesNotOverwrite),
            ("联通测试避开活跃 DMA 和锁定 KMBox", ProbeOccupancy),
            ("USB 设备与读取编号下拉隐藏占用项并随刷新恢复", OccupiedHardwareChoices),
            ("占用的 USB 或手填编号无法测试和保存", RejectOccupiedHardware),
            ("WinForms 刷新、测试、状态失效与保存", WithFormContext(FormFlow)),
            ("硬件配置列表跟随账号增删改名、未绑定和旧配置", WithFormContext(HardwareAccountList)),
            ("设备/角色完整显示中英文联通测试状态", WithFormContext(HardwareConnectionStatusesWrap)),
            ("设备窗口先显示，耗时检查期间禁止提交且界面可响应", WithFormContext(HardwareDialogOpensDuringCheck)),
            ("设备窗口运行中只读且不探测设备", WithFormContext(HardwareDialogRunningReadOnly)),
            ("账号配置新增、绑定冲突、改名和删除", AccountProfiles),
            ("多账号绑定 停止后可重复选择设备、交换编号并独立保存", StoppedAccountsShareHardware),
            ("多账号绑定 活跃账号独占 USB、编号和 KMBox，停止后释放", RunningAccountReservesHardware),
            ("多账号绑定 设备窗口显示已绑定账号，重复选择后可直接保存", WithFormContext(SharedHardwareDialog)),
            ("账号删除同步清理硬件、保留其他绑定并支持失败回滚", AccountHardwareRemoval),
            ("旧账号配置兼容及 DPAPI 密码保存、保留、清除", AccountCredentialCompatibility),
            ("账号写盘失败时恢复新建或已有硬件配置", AccountCreationRollback),
            ("设备与角色修改、离线绑定、冲突和双文件回滚", AccountDeviceRoleSave),
            ("角色名字特征码、同桶 GUID 和缓存数据校验", HuntTests.CharacterNameCacheLayoutAndIdentity),
            ("设备测试优先读取角色名", () => HuntTests.DeviceCharacterNameOnlyAsync().GetAwaiter().GetResult()),
            ("角色名字快照首读等待及换角隔离", () => HuntTests.CharacterSnapshotUsesOnlyCurrentSessionAsync().GetAwaiter().GetResult()),
            ("账号方案保存、复用、删除和旧配置兼容", AccountConfigurationTests.SchemePersistence),
            ("共享名单 旧账号并集、价格、删除、窗口并发和新增账号", SharedBagCompatibility),
            ("整备方案引用随账号挂机方案保存并兼容旧配置", MaintenanceSchemeCompatibility),
            ("整备方案独立存储、共享更新、启动解析和云端携带现值", () => MaintenanceSchemeCompositionAsync().GetAwaiter().GetResult()),
            ("整备方案红框入口可命名、切换、更新并保持背包名单", MaintenanceSchemeEditorFlow),
            ("账号写入失败恢复共享方案", AccountConfigurationTests.SchemeRollback),
            ("账号设置弹窗快速打开", AccountSettingsOpensQuickly),
            ("账号设置 整备期间可操作其他账号", AccountSettingsAllowsOtherAccountsDuringMaintenance),
            ("混合选怪 比例、落点与确认后补选", () => HuntTests.MixedSelectionAsync().GetAwaiter().GetResult()),
            ("Tab 选怪 三维直锁、五码缓冲与直走起手", () => HuntTests.TabStraightOpeningAsync().GetAwaiter().GetResult()),
            ("选怪吸附 屏内直锁先起手与超距直走", () => HuntTests.MonsterSnapStraightOpeningAsync().GetAwaiter().GetResult()),
            ("动态吸附 正式快照短读、冷启动、消失和换会话", () => Task.Run(HuntTests.SelectionTrackingPublicationAsync).GetAwaiter().GetResult()),
            ("动态吸附 清包自然模型更新终点保持位置与速度连续", InputCapabilityTests.NaturalRetargetContinuity),
            ("选怪吸附 投影、输入互斥和快照边界", () => Task.Run(HuntTests.MonsterSnapSelectionAsync).GetAwaiter().GetResult()),
            ("PointMouseMode 固定自然移动和精准转向、兼容旧账号", AccountUsesFixedMotion),
            ("PointMouseMode 鼠标移动设置与模拟预览", MouseMotionPage),
            ("账号设置已移除怪物名称限制区块", AccountSettingsHasNoMonsterAllowlist),
            ("账号设置移除打怪跳跃并兼容旧配置", AccountSettingsHasNoCombatJump),
            ("账号设置界面切换模式、自动职业提示、录入路线绕障与方案复用", AccountSettingsFlow),
            ("天蓝色圆角确认框保留默认选项和取消行为", ThemedMessageFlow),
            ("怪物设置刷新、共享过滤和复活路径优先级", MonsterSettingsFlow),
            ("怪物快照保留、合并、清空和切换会话", () => MonsterSnapshotTests.LifecycleAsync().GetAwaiter().GetResult()),
            ("目标延续：实体不活跃属于未核实", MonsterSnapshotTests.TargetContinuityTreatsInactiveEntityAsUnverified),
            ("目标延续：接近候选前等待同一目标复核", () => HuntTests.TargetContinuityWaitsForCandidateEvidenceAsync().GetAwaiter().GetResult()),
            ("目标延续：首次查不到原怪时保留战斗", () => HuntTests.TargetContinuityKeepsFightAfterUnverifiedLookupAsync().GetAwaiter().GetResult()),
            ("目标延续：确认消失或死亡后正常交接", () => HuntTests.TargetContinuityReleasesOnVerifiedOutcomeAsync().GetAwaiter().GetResult()),
            ("目标延续：始终无法复核时仍按原恢复时限退出", () => HuntTests.TargetContinuityReleasesAfterRecoveryWindowAsync().GetAwaiter().GetResult()),
            ("目标延续：第一次恢复未找到原怪后仍可重新锁定", () => HuntTests.TargetContinuityReacquiresAfterFirstRetryMissesAsync().GetAwaiter().GetResult()),
            ("目标延续：回中心和探索途中按已发布候选停步", () => HuntTests.TargetContinuityUsesPublishedCandidatesDuringTravelAsync().GetAwaiter().GetResult()),
            ("怪物快照分块短读与合法字段合并", () => MonsterSnapshotTests.PartialFieldsAndSlotBlocksAsync().GetAwaiter().GetResult()),
            ("怪物特征码解析与错误版本拒绝", MonsterSnapshotTests.SignatureLayout),
            ("怪物阵营定位缓存 复核槽位、切换会话和短读回退", MonsterSnapshotTests.PlayerLocationCache),
            ("怪物按阵营、声望、强制反应和攻击标志筛选", MonsterSnapshotTests.FactionAndAttackFlags),
            ("公共读取恢复 只读目标阵营的声望索引", MonsterSnapshotTests.ReputationOnlyReadsRequestedFaction),
            ("敌方 NPC 召唤物发布为附近怪物并核对归属变化", HuntTests.NpcSummonNearbyPublication),
            ("阵营索引 1692/1816 短读后复用已核实页并恢复缺页", MonsterSnapshotTests.FactionIndexPageRecovery),
            ("阵营索引 1612+204 尾页内容损坏时保留已核实页并重试", MonsterSnapshotTests.FactionIndexCorruptTailRecovery),
            ("怪物设置刷新 阵营局部缺失时先发布已核实单位，恢复后补入", HuntTests.MonsterPreviewPartialFaction),
            ("阵营存储运行时字段变化时复用模板，索引切换时重新校验", MonsterSnapshotTests.FactionTemplateStorageChangesOnlyInRuntimeFields),
            ("阵营存储运行时字段变化时仍保留已核实索引页", MonsterSnapshotTests.FactionIndexPageRecoveryWithChangingStorage),
            ("怪物阵营短读按身份保留已确认资格，更新其他有效字段", () => HuntTests.FactionContactsPublishAndResolveAsync().GetAwaiter().GetResult()),
            ("阵营待确认单位不阻止已核实选怪、自卫和寻路", () => HuntTests.FactionContactsDoNotStopHuntAsync().GetAwaiter().GetResult()),
            ("宝宝遭已确认怪物攻击时，阵营短读仍中断探索并协战", () => HuntTests.KnownPetThreatStopsExplorationDuringFactionFailureAsync().GetAwaiter().GetResult()),
            ("挂机怪物快照首次等待、失败保留、部分合并与完整清空", () => HuntTests.HuntUsesPublishedMonsterSnapshotAsync().GetAwaiter().GetResult()),
            ("挂机怪物快照扫描中切图失效并支持等待取消", () => HuntTests.HuntInvalidatesMonstersWhenSessionChangesDuringFailureAsync().GetAwaiter().GetResult()),
            ("DMA 读取缓存默认 150ms、保留周期与运行中更新", VmmReadCacheTests.AppliesRoadhogPeriods),
            ("DMA 读取缓存配置失败退避、重试和周期回退", VmmReadCacheTests.RetriesAndUsesNativePeriod),
            ("DMA 读取缓存配置兼容旧文件、在线加载并保留有效值", VmmReadCacheTests.LoadsPublishedSettings),
            ("DMA 怪物读取使用缓存、身份确认绕过缓存且拒绝短读", VmmReadCacheTests.MonsterReadFlags),
            ("路径录制三维间距、地图和撤销", RouteRecordingTests.RecordingAndUndo),
            ("路径录制坐标发布、失败保留和会话清理", () => RouteRecordingTests.StablePositionAsync().GetAwaiter().GetResult()),
            ("路径坐标切图短读等待，只发布当前地图位置", () => RouteRecordingTests.PositionWaitsForNewMapAsync().GetAwaiter().GetResult()),
            ("路径录制共享路径保存、元数据保留和删除", RouteRecordingTests.SharedLibrary),
            ("路径录制子进程可报告无效读取编号", () => RouteRecordingTests.InvalidCaptureEndpointAsync().GetAwaiter().GetResult()),
            ("路径录制界面读取、追加、撤销、共享和取消", AccountRouteRecordingFlow),
            ("清包路径绑定商人、地图校验、保存和单程试跑", CleanupRouteFlow),
            ("整备页绑定 NPC 坐标、背包过滤及账号方案保存", MaintenanceSettingsFlow),
            ("背包物品按相同类型合并堆叠数量", MaintenanceInventoryGroupsStacks),
            ("整备背包按四种处理名单着色并跟随名单修改", MaintenanceInventoryShowsRuleColors),
            ("整备使用说明在中英文界面可读", MaintenanceUsageLayout),
            ("账号设置中英文输入框、下拉框和按钮等高对齐", AccountSettingsFieldAlignment),
            ("手动整备 A* 抵达后才能打开商人", () => HuntTests.ManualMerchantApproachAsync().GetAwaiter().GetResult()),
            ("手动整备拍卖行 在商人整备后接续分段寻路", () => HuntTests.ManualAuctionTravelAsync("arrived").GetAwaiter().GetResult()),
            ("手动整备拍卖行 有上架配置时仅抵达不能报完成", () => HuntTests.ManualAuctionTravelAsync("listing_not_run").GetAwaiter().GetResult()),
            ("手动整备拍卖行 先到位转向再启动上架流程", () => HuntTests.ManualAuctionTravelAsync("listed").GetAwaiter().GetResult()),
            ("手动整备拍卖行 只处理最低价物品且核对部分上架", () => HuntTests.ManualAuctionQueueAsync(true).GetAwaiter().GetResult()),
            ("手动整备拍卖行 未确认提交保留进度且不重发", () => HuntTests.ManualAuctionQueueAsync(false).GetAwaiter().GetResult()),
            ("手动整备拍卖行 F 开窗后右键登记并左键创建", () => MerchantSaleTests.ManualAuctionInputAsync(false).GetAwaiter().GetResult()),
            ("拍卖慢回读 自然移动登记上架并确认两件物品", () => Task.Run(() => MerchantSaleTests.ManualAuctionInputAsync(false, slowNatural: true)).GetAwaiter().GetResult()),
            ("拍卖慢回读 移动超时再瞄准一次且不重复点击", () => Task.Run(() => MerchantSaleTests.ManualAuctionInputAsync(false, slowNatural: true, stallFirstMove: true)).GetAwaiter().GetResult()),
            ("拍卖恢复 登记复核两次变化后原地继续", () => MerchantSaleTests.AuctionRecoveryAsync("transient").GetAwaiter().GetResult()),
            ("拍卖恢复 重载后重新对话并按新格位上架余货", () => MerchantSaleTests.AuctionRecoveryAsync("reopen").GetAwaiter().GetResult()),
            ("拍卖恢复 持续登记失败一趟只重载一次", () => MerchantSaleTests.AuctionRecoveryAsync("limit").GetAwaiter().GetResult()),
            ("拍卖恢复 物品已经消失不能重载", () => MerchantSaleTests.AuctionRecoveryAsync("missing").GetAwaiter().GetResult()),
            ("拍卖恢复 弹窗阻挡禁止重载", () => MerchantSaleTests.AuctionRecoveryAsync("unsafe").GetAwaiter().GetResult()),
            ("拍卖恢复 开窗前主窗口持续短读后重载", () => MerchantSaleTests.AuctionRecoveryAsync("preopen").GetAwaiter().GetResult()),
            ("拍卖恢复 出售页持续短读不沿用上次窗口", () => MerchantSaleTests.AuctionRecoveryAsync("stale").GetAwaiter().GetResult()),
            ("拍卖恢复 关窗前补上后来识别的物品且不重复已确认项", () => MerchantSaleTests.AuctionRecoveryAsync("late").GetAwaiter().GetResult()),
            ("拍卖恢复 重载后换角色不重开", () => MerchantSaleTests.AuctionRecoveryAsync("session").GetAwaiter().GetResult()),
            ("拍卖恢复 取消后不再重试", () => MerchantSaleTests.AuctionRecoveryAsync("cancel").GetAwaiter().GetResult()),
            ("拍卖开窗重试 短按 W 后再按 F 直到开窗", () => MerchantSaleTests.AuctionOpeningRetriesAsync("opens").GetAwaiter().GetResult()),
            ("拍卖开窗重试 初次失败后最多五轮", () => MerchantSaleTests.AuctionOpeningRetriesAsync("exhausted").GetAwaiter().GetResult()),
            ("拍卖开窗重试 窗口迟到时停止发 F", () => MerchantSaleTests.AuctionOpeningRetriesAsync("late").GetAwaiter().GetResult()),
            ("拍卖开窗重试 遇阻挡立即停止", () => MerchantSaleTests.AuctionOpeningRetriesAsync("blocked").GetAwaiter().GetResult()),
            ("拍卖开窗重试 取消后不再发键", () => MerchantSaleTests.AuctionOpeningRetriesAsync("cancelled").GetAwaiter().GetResult()),
            ("手动整备拍卖行 短读后复核到弹窗禁止创建", () => MerchantSaleTests.ManualAuctionInputAsync(true).GetAwaiter().GetResult()),
            ("拍卖按需读取 背包控件和报价短读仍可关闭窗口", () => MerchantSaleTests.ManualAuctionInputAsync(false, "close").GetAwaiter().GetResult()),
            ("拍卖按需读取 登记后背包控件短读仍可创建拍卖", () => MerchantSaleTests.ManualAuctionInputAsync(false, "draft").GetAwaiter().GetResult()),
            ("拍卖按需读取 指定价核对完整表单", () => MerchantSaleTests.AuctionQuoteAsync().GetAwaiter().GetResult()),
            ("拍卖按需读取 最低价续接未提交草稿", () => MerchantSaleTests.ManualAuctionInputAsync(false, "resume-draft").GetAwaiter().GetResult()),
            ("拍卖按需读取 最低价无需核价直接提交", () => MerchantSaleTests.ManualAuctionInputAsync(false, changePriceOnRecheck: true).GetAwaiter().GetResult()),
            ("手动整备拍卖行 背包格部分遮挡时点击露出区域", MerchantSaleTests.AuctionBagSlotOverlap),
            ("手动整备拍卖行 关闭按钮超出边沿时点击窗口内区域", MerchantSaleTests.AuctionCloseButtonOverlap),
            ("手动整备拍卖行 视角未对准不报完成", () => HuntTests.ManualAuctionTravelAsync("face_blocked").GetAwaiter().GetResult()),
            ("手动整备拍卖行 转向期间换角色不报完成", () => HuntTests.ManualAuctionTravelAsync("face_session_changed").GetAwaiter().GetResult()),
            ("手动整备拍卖行 楼梯受阻后按实际坐标重规划", () => HuntTests.ManualAuctionTravelAsync("replan").GetAwaiter().GetResult()),
            ("手动整备拍卖行 未绑定时保留原行为", () => HuntTests.ManualAuctionTravelAsync("unbound").GetAwaiter().GetResult()),
            ("手动整备拍卖行 结果未确认时保留现场", () => HuntTests.ManualAuctionTravelAsync("unconfirmed").GetAwaiter().GetResult()),
            ("手动整备拍卖行 商人窗口未关闭时停止", () => HuntTests.ManualAuctionTravelAsync("close_failed").GetAwaiter().GetResult()),
            ("手动整备拍卖行 切换会话禁止续走", () => HuntTests.ManualAuctionTravelAsync("session_changed").GetAwaiter().GetResult()),
            ("手动整备拍卖行 不可达时保留商人结果", () => HuntTests.ManualAuctionTravelAsync("unreachable").GetAwaiter().GetResult()),
            ("营地扫描 使用已有后台快照入口", () => WorkerSnapshotTests.CampScanHasAWorkerEntryPointAsync().GetAwaiter().GetResult()),
            ("营地扫描 新点击不会保存上一次快照", () => CampNpcScanTests.ClickUsesItsOwnPublicationAsync().GetAwaiter().GetResult()),
            ("营地扫描 去重并保留已登记和同类不同位置的 NPC", CampNpcScanTests.SavedScansKeepEarlierSitesAndDistinctSpawns),
            ("整备飞行比较距离兼容旧配置", HuntTests.MaintenanceTaxiDefaults),
            ("整备飞行 无槽位按名称识别往返站点", () => Task.Run(HuntTests.TaxiNamedStopsAsync).GetAwaiter().GetResult()),
            ("整备飞行 无槽位按名称识别不可达站点", () => Task.Run(HuntTests.TaxiNamedStopRequiresFareAsync).GetAwaiter().GetResult()),
            ("整备飞行 自动补齐 手动停止", () => Task.Run(() => HuntTests.TaxiSurveyInterruptedAsync(true)).GetAwaiter().GetResult()),
            ("整备飞行 自动补齐 按钮消失继续选站", () => Task.Run(() => HuntTests.TaxiSurveyInterruptedAsync(false)).GetAwaiter().GetResult()),
            ("整备飞行 自动补齐 增量共享及后续绑定", () => Task.Run(() => HuntTests.TaxiAutoSurveyAsync(false)).GetAwaiter().GetResult()),
            ("整备飞行 自动补齐 缺报价不影响乘机", () => Task.Run(() => HuntTests.TaxiAutoSurveyAsync(true)).GetAwaiter().GetResult()),
            ("整备飞行 坐标兜底 同名报价", () => Task.Run(() => HuntTests.TaxiHintAsync("ok")).GetAwaiter().GetResult()),
            ("整备飞行 坐标兜底 布局变化", () => Task.Run(() => HuntTests.TaxiHintAsync("layout")).GetAwaiter().GetResult()),
            ("整备飞行 坐标兜底 名称不符", () => Task.Run(() => HuntTests.TaxiHintAsync("label")).GetAwaiter().GetResult()),
            ("整备飞行 坐标兜底 余额不足", () => Task.Run(() => HuntTests.TaxiHintAsync("balance")).GetAwaiter().GetResult()),
            ("整备飞行 续跑记住出发站", HuntTests.TaxiReturnAfterRestart),
            ("整备飞行 单条超时与等待保护", HuntTests.TaxiBudgetAndRetry),
            ("整备飞行 只有站前路线时先乘机", () => HuntTests.TaxiPartialRouteStopsAsync().GetAwaiter().GetResult()),
            ("整备飞行 艾萨拉旧数据故障回放", HuntTests.TaxiAzsharaReplay),
            ("整备飞行 莫沙彻悬停只记录本站", () => HuntTests.TaxiLearnsOriginAsync().GetAwaiter().GetResult()),
            ("整备飞行 莫沙彻刷新飞行师与返程", HuntTests.MojacheTaxi),
            ("整备飞行 葬影村和奥格瑞玛双向规划", HuntTests.ShadowpreyTaxiIsAvailableInBothDirections),
            ("整备飞行往返与购票后短读", () => HuntTests.MaintenanceTaxiRoundTripAsync(true).GetAwaiter().GetResult()),
            ("整备飞行航点不可用时重试原站", () => HuntTests.MaintenanceTaxiRoundTripAsync(false).GetAwaiter().GetResult()),
            ("整备飞行只接受可购票航点的提示", HuntTests.TaxiOfferRequiresAnActualFare),
            ("整备飞行登机等待航线图显示", () => HuntTests.TaxiWaitsForPanelAsync(false).GetAwaiter().GetResult()),
            ("整备飞行先按F 再等待窗口发布", () => HuntTests.TaxiPressesBeforeReadingInteractionWindowsAsync(false).GetAwaiter().GetResult()),
            ("整备飞行先按F 遇阻挡停止点击", () => HuntTests.TaxiPressesBeforeReadingInteractionWindowsAsync(true).GetAwaiter().GetResult()),
            ("整备飞行先按F 持续短读可取消等待", () => HuntTests.TaxiOpeningSnapshotWaitCanBeCancelledAsync().GetAwaiter().GetResult()),
            ("移动恢复 跑尸位置停更跨寻路重试恢复", () => HuntTests.MovementWithoutReloadAsync(true).GetAwaiter().GetResult()),
            ("移动恢复 位置更新但镜头沿用旧发布仍能触发恢复", () => HuntTests.MovementWithoutReloadAsync(false, partial: true).GetAwaiter().GetResult()),
            ("移动恢复 存活角色姿态停更仍恢复", () => HuntTests.MovementWithoutReloadAsync(false).GetAwaiter().GetResult()),
            ("界面重载 飞行持续短读后重载并续跑", () => HuntTests.TaxiRecoversPersistentUiReadAsync("recovers").GetAwaiter().GetResult()),
            ("界面重载 后续飞行开窗首次超时再试", () => HuntTests.TaxiRetriesAfterUiReloadAsync("reopens").GetAwaiter().GetResult()),
            ("界面重载 后续飞行开窗离站后不再试", () => HuntTests.TaxiRetriesAfterUiReloadAsync("left_station").GetAwaiter().GetResult()),
            ("界面重载 后续飞行开窗补试用尽退出", () => HuntTests.TaxiRetriesAfterUiReloadAsync("exhausted").GetAwaiter().GetResult()),
            ("界面重载 飞行空运选项点击复核持续短读后续跑", () => HuntTests.TaxiRecoversPersistentUiReadAsync("service_timeout").GetAwaiter().GetResult()),
            ("界面重载 飞行同一故障跨重试只重载一次", () => HuntTests.TaxiRecoversPersistentUiReadAsync("persistent").GetAwaiter().GetResult()),
            ("界面重载 飞行偶发短读自行恢复", () => HuntTests.TaxiRecoversPersistentUiReadAsync("transient").GetAwaiter().GetResult()),
            ("界面重载 飞行窗口正式发布关闭不重载", () => HuntTests.TaxiRecoversPersistentUiReadAsync("closed").GetAwaiter().GetResult()),
            ("界面重载 未登记的对话字段短读不重载", () => HuntTests.TaxiRecoversPersistentUiReadAsync("other_read").GetAwaiter().GetResult()),
            ("界面重载 飞行存在阻挡弹窗不重载", () => HuntTests.TaxiRecoversPersistentUiReadAsync("popup").GetAwaiter().GetResult()),
            ("界面重载 飞行聊天框已打开不重载", () => HuntTests.TaxiRecoversPersistentUiReadAsync("chat_open").GetAwaiter().GetResult()),
            ("界面重载 飞行旧界面仍可读时不当作重载完成", () => HuntTests.TaxiRecoversPersistentUiReadAsync("old_ui").GetAwaiter().GetResult()),
            ("界面重载 飞行等待重载时换角不继续", () => HuntTests.TaxiRecoversPersistentUiReadAsync("new_role").GetAwaiter().GetResult()),
            ("界面重载 飞行发出重载后停止可取消", () => HuntTests.TaxiRecoversPersistentUiReadAsync("stop_after_command").GetAwaiter().GetResult()),
            ("界面重载 飞行按空格后停止可取消", () => HuntTests.TaxiRecoversPersistentUiReadAsync("stop_after_space").GetAwaiter().GetResult()),
            ("界面重载 飞行有待确认交易时不重载", () => HuntTests.TaxiRecoversPersistentUiReadAsync("pending_trade").GetAwaiter().GetResult()),
            ("界面重载 命令输入失败关闭聊天框不提交", () => HuntTests.TaxiRecoversPersistentUiReadAsync("typing_failed").GetAwaiter().GetResult()),
            ("界面重载 飞行购票提交后不重载", () => HuntTests.TaxiRecoversPersistentUiReadAsync("submitted").GetAwaiter().GetResult()),
            ("界面重载 飞行手动停止后不重载", () => HuntTests.TaxiRecoversPersistentUiReadAsync("stopped").GetAwaiter().GetResult()),
            ("整备飞行窗口复核 等待快照时隔离换角", () => HuntTests.TaxiWindowWaitEndsWhenSessionChangesAsync().GetAwaiter().GetResult()),
            ("整备飞行窗口复核 旧快照和部分采集不能点击", () => HuntTests.TaxiOpeningRequiresNewCompleteWindowAsync().GetAwaiter().GetResult()),
            ("整备飞行登机等待可见面板的航点加载", () => HuntTests.TaxiWaitsForPanelAsync(true).GetAwaiter().GetResult()),
            ("航点补试 开窗耗尽后等待新航点快照", () => HuntTests.TaxiButtonRecoveryAsync("late").GetAwaiter().GetResult()),
            ("航点补试 第三轮开图后空航点独立补试", () => HuntTests.TaxiButtonRecoveryAsync("empty").GetAwaiter().GetResult()),
            ("航点补试 已关闭面板重新交互", () => HuntTests.TaxiButtonRecoveryAsync("closed").GetAwaiter().GetResult()),
            ("航点补试 持续短读重载一次", () => HuntTests.TaxiButtonRecoveryAsync("persistent").GetAwaiter().GetResult()),
            ("航点补试 无地面路线未提交时重新登机", () => HuntTests.TaxiConfirmationRecoversAsync("retry").GetAwaiter().GetResult()),
            ("航点补试 有地面路线仍重试原飞行师", () => HuntTests.TaxiConfirmationRecoversAsync("retry_with_ground").GetAwaiter().GetResult()),
            ("整备飞行登机补试 第三轮开图且只购票一次", () => HuntTests.TaxiRetriesBoardingAsync("recovers").GetAwaiter().GetResult()),
            ("整备飞行登机补试 两轮用尽后退出且记录原因", () => HuntTests.TaxiRetriesBoardingAsync("exhausted").GetAwaiter().GetResult()),
            ("整备飞行登机补试 迟到的面板直接续选航点", () => HuntTests.TaxiRetriesBoardingAsync("late_map").GetAwaiter().GetResult()),
            ("整备飞行追踪空航点和快照沿用", () => HuntTests.TaxiLogsEmptyMapAndRetainedSnapshotAsync().GetAwaiter().GetResult()),
            ("整备飞行开图诊断 鼠标按下回执失败后窗口关闭", () => HuntTests.TaxiLogsServiceClickAndMapTransitionAsync(true).GetAwaiter().GetResult()),
            ("整备飞行开图诊断 鼠标释放回执失败及采集短读", () => HuntTests.TaxiLogsServiceClickAndMapTransitionAsync(false).GetAwaiter().GetResult()),
            ("整备飞行开图诊断 文件日志保留窗口状态变化", () => FileLogCompactionTests.ReadQualityVolumeAsync().GetAwaiter().GetResult()),
            ("整备飞行追踪空运选项缺失和对话快照沿用", () => HuntTests.TaxiLogsMissingServiceAndRetainedGossipAsync().GetAwaiter().GetResult()),
            ("整备飞行追踪选项筛选和滚动列表按钮绑定", InventoryTests.ReadsTaxiGossipDiagnostics),
            ("整备飞行站点复核 选中其他对象仍点空运并购票", () => HuntTests.TaxiBoardingIgnoresSelectionAsync("service").GetAwaiter().GetResult()),
            ("整备飞行站点复核 购票时选中目标变化", () => HuntTests.TaxiBoardingIgnoresSelectionAsync("purchase").GetAwaiter().GetResult()),
            ("整备飞行站点复核 目标持续短读不影响点击", () => HuntTests.TaxiBoardingIgnoresSelectionAsync("short_target").GetAwaiter().GetResult()),
            ("整备飞行站点复核 全部站点的地图和三维距离边界", HuntTests.TaxiStationRangeUsesMapAndDistance),
            ("整备飞行站点复核 空运前离开站点不点击", () => HuntTests.TaxiBoardingRequiresStationAsync("service").GetAwaiter().GetResult()),
            ("整备飞行站点复核 购票前离开站点不提交", () => HuntTests.TaxiBoardingRequiresStationAsync("purchase").GetAwaiter().GetResult()),
            ("整备飞行站点复核 购票前位置持续短读不提交", () => HuntTests.TaxiBoardingRequiresStationAsync("short_position").GetAwaiter().GetResult()),
            ("整备飞行登机等待目的地提示刷新", () => HuntTests.TaxiWaitsForDestinationTooltipAsync().GetAwaiter().GetResult()),
            ("整备飞行简版 面板打开后随机等待再选点", () => HuntTests.TaxiWaitsBeforeMovingOnMapAsync().GetAwaiter().GetResult()),
            ("整备飞行简版 查找时纳入后续发布的目的地", () => HuntTests.TaxiFindsDestinationPublishedAfterSearchStartsAsync().GetAwaiter().GetResult()),
            ("整备飞行简版 出发槽位缺失仍购票", () => HuntTests.TaxiLogsButtonSearchAsync("missing_origin").GetAwaiter().GetResult()),
            ("整备飞行简版 起点提示变化仍购票", () => HuntTests.TaxiLogsButtonSearchAsync("wrong_origin_detail").GetAwaiter().GetResult()),
            ("整备飞行航点诊断 目的地无有效票价", () => HuntTests.TaxiLogsButtonSearchAsync("invalid_destination_fare").GetAwaiter().GetResult()),
            ("整备飞行航点诊断 过滤原因按槽位记录", InventoryTests.ReadsTaxiButtonSlotDiagnostics),
            ("整备飞行登机阻挡窗口禁止购票并记录原因", () => HuntTests.TaxiStopsAtBlockedPanelAsync().GetAwaiter().GetResult()),
            ("飞行航点偏移 首次重试命中", () => HuntTests.TaxiDestinationDriftAsync(1).GetAwaiter().GetResult()),
            ("飞行航点偏移 第三次重试命中", () => HuntTests.TaxiDestinationDriftAsync(3).GetAwaiter().GetResult()),
            ("飞行航点偏移 重试耗尽不购票", () => HuntTests.TaxiDestinationDriftAsync(4).GetAwaiter().GetResult()),
            ("整备飞行航点鼠标 边缘无提示时移入图标", () => HuntTests.TaxiEdgeHoverAsync().GetAwaiter().GetResult()),
            ("整备飞行航点鼠标 已在按钮内直接核对提示", () => HuntTests.TaxiAcceptsCursorInsideVerifiedButtonAsync(true).GetAwaiter().GetResult()),
            ("整备飞行航点鼠标 移进按钮后停止微调", () => HuntTests.TaxiAcceptsCursorInsideVerifiedButtonAsync(false).GetAwaiter().GetResult()),
            ("整备飞行航点鼠标 自然移动对话和航点共用账号时限", () => HuntTests.TaxiNaturalBoardAsync().GetAwaiter().GetResult()),
            ("整备飞行航点鼠标 持续无响应及时退出", () => HuntTests.TaxiStopsWaitingForUnresponsiveCursorAsync().GetAwaiter().GetResult()),
            ("恢复续跑 航点购票前钱包短读后恢复", () => HuntTests.TaxiPurchaseChecksCurrentOfferAsync("wallet_recovers").GetAwaiter().GetResult()),
            ("恢复续跑 航点购票前航线图短读后恢复", () => HuntTests.TaxiPurchaseChecksCurrentOfferAsync("map_recovers").GetAwaiter().GetResult()),
            ("恢复续跑 航点钱包持续短读限时放弃", () => HuntTests.TaxiPurchaseChecksCurrentOfferAsync("wallet_unavailable").GetAwaiter().GetResult()),
            ("恢复续跑 确认航点不匹配立即放弃", () => HuntTests.TaxiPurchaseChecksCurrentOfferAsync("wrong_offer").GetAwaiter().GetResult()),
            ("恢复续跑 确认航点不可负担立即放弃", () => HuntTests.TaxiPurchaseChecksCurrentOfferAsync("insufficient").GetAwaiter().GetResult()),
            ("恢复续跑 确认未起飞后重试原站", () => HuntTests.TaxiConfirmationRecoversAsync("grounded").GetAwaiter().GetResult()),
            ("恢复续跑 起飞状态不明后恢复观察", () => HuntTests.TaxiConfirmationRecoversAsync("unknown").GetAwaiter().GetResult()),
            ("恢复续跑 落地超时后观察至实际落点", () => HuntTests.TaxiConfirmationRecoversAsync("late_landing").GetAwaiter().GetResult()),
            ("恢复续跑 葬影村长航线超过六分钟继续等落地", () => HuntTests.TaxiConfirmationRecoversAsync("long_route").GetAwaiter().GetResult()),
            ("恢复续跑 飞行结束只接受新鲜地面读数", () => HuntTests.TaxiConfirmationRecoversAsync("stale_ground").GetAwaiter().GetResult()),
            ("整备飞行水平距离门槛和落地楼层", HuntTests.TaxiComparisonUsesGateAndBothWalkingLegs),
            ("整备飞行短途优先步行和800码边界", HuntTests.TaxiHorizontalThreshold),
            ("寻路回归 地面无法到达时飞行仍可接驳", HuntTests.TaxiCanReachDestinationWhenNoGroundRouteExists),
            ("整备飞行落地路线未知时直接购票", () => HuntTests.TaxiLogsUnreachableLandingLegAsync().GetAwaiter().GetResult()),
            ("整备飞行 奥格瑞玛拍卖必达 接近受阻与落地后重试", () => HuntTests.AuctionFlightRetriesAsync().GetAwaiter().GetResult()),
            ("点对点飞行 跨站免算全程步行并重试原站", () => HuntTests.PointTaxiDefersGroundAsync().GetAwaiter().GetResult()),
            ("点对点飞行 奥格瑞玛拍卖必达 禁止登机失败转陆路", () => HuntTests.OrgrimmarFlightCannotFallBackAsync().GetAwaiter().GetResult()),
            ("整备飞行特征码解析和不匹配保护", HuntTests.TaxiLayoutComesFromVerifiedInstructions),
            ("整备飞行门槛内的同坐标跨楼层往返", () => HuntTests.MaintenanceTaxiWalksShortStairsBothWaysAsync().GetAwaiter().GetResult()),
            ("非战斗点对点飞行 在线休息回城后重新前往挂机点", () => HuntTests.OnlineRestFreeHuntTaxiAsync().GetAwaiter().GetResult()),
            ("非战斗点对点飞行 自由打怪启动去挂机点", () => HuntTests.FreeHuntStartupUsesTaxiAsync().GetAwaiter().GetResult()),
            ("非战斗点对点飞行排除 自由打怪空闲回中心", () => HuntTests.RoutineHuntTravelStaysOnGroundAsync(HuntMode.Free).GetAwaiter().GetResult()),
            ("非战斗点对点飞行排除 定点挂机回位", () => HuntTests.RoutineHuntTravelStaysOnGroundAsync(HuntMode.Stationary).GetAwaiter().GetResult()),
            ("非战斗点对点飞行 多点挂机跨站切换打怪点", () => HuntTests.RoutineHuntTravelStaysOnGroundAsync(HuntMode.Path).GetAwaiter().GetResult()),
            ("非战斗点对点飞行 短程保留地面移动", () => HuntTests.NonCombatTravelFallsBackAsync(shortTrip: true).GetAwaiter().GetResult()),
            ("非战斗点对点飞行 启动航线不可用重试原站", () => HuntTests.NonCombatTravelFallsBackAsync(shortTrip: false).GetAwaiter().GetResult()),
            ("非战斗点对点飞行 手动整备去商人", () => HuntTests.ManualMerchantTravelComparesTaxiAsync().GetAwaiter().GetResult()),
            ("手动整备 确认绑定窗口后才交易", () => MerchantSaleTests.ManualMerchantWindowAsync().GetAwaiter().GetResult()),
            ("手动整备 直开商人和货物对话", () => MerchantSaleTests.MerchantDialogAsync().GetAwaiter().GetResult()),
            ("手动整备拍卖行 预先打开的绑定商人窗口也要核对关闭", () => MerchantSaleTests.ManualMerchantClosesPreopenedWindowAsync().GetAwaiter().GetResult()),
            ("恢复续跑 手动整备首次读商人面板限时退出", () => MerchantSaleTests.ManualMerchantInitialReadAsync(false).GetAwaiter().GetResult()),
            ("恢复续跑 手动整备首次读商人面板短读后恢复", () => MerchantSaleTests.ManualMerchantInitialReadAsync(true).GetAwaiter().GetResult()),
            ("手动整备 关闭设置取消正在进行的整备", ManualMaintenanceClosing),
            ("手动整备 商人短读保留出售结果并解除等待", () => ManualMaintenanceShowsPartialResult(arrowPurchases: 0)),
            ("手动整备 商人短读保留已确认的补箭组数", () => ManualMaintenanceShowsPartialResult(arrowPurchases: 1)),
            ("手动整备拍卖行 展示抵达并保留商人结果",
                () => ManualMaintenanceShowsPartialResult(1, new("萨苏恩"), "已到达拍卖师「萨苏恩」附近")),
            ("手动整备拍卖行 展示寻路失败并保留商人结果",
                () => ManualMaintenanceShowsPartialResult(1, new("萨苏恩", "找不到前往拍卖师的可走路线。"), "前往拍卖师「萨苏恩」未完成")),
            ("整备名单全名匹配与保留丢弃优先", MerchantSaleTests.BagExactNames),
            ("维护页血蓝原地恢复、维护规则、账号和方案保存", CareSettingsFlow),
            ("维护页刷新技能与背包，下拉选择并保存动作", CareActionSelections),
            ("按需读取 维护仅核验达到阈值的动作", () => HuntTests.CareReadsOnlyTriggeredActionsAsync().GetAwaiter().GetResult()),
            ("维护技能键位待确认时仍可执行其他已核实的规则", () => HuntTests.CareWithPendingSkillKeyAsync().GetAwaiter().GetResult()),
            ("按需读取 维护动作资源", SkillTests.CareResourceScope),
            ("按需读取 额外动作页", SkillTests.ActionPageScope),
            ("按需读取 动作页与技能物品冷却链", SkillTests.ActionCooldownReads),
            ("技能名称索引短读保留已核实的技能名称", SkillTests.SpellNamesSurviveShortIndex),
            ("维护消耗品悬停后堆叠变化禁止右键", () => MerchantSaleTests.CareBagItemAsync(false, changeStack: true).GetAwaiter().GetResult()),
            ("维护消耗品 卷轴背包右键", () => MerchantSaleTests.CareBagItemAsync(false, method: CareMethod.Scroll).GetAwaiter().GetResult()),
            ("维护消耗品 药剂背包右键", () => MerchantSaleTests.CareBagItemAsync(false, method: CareMethod.Elixir).GetAwaiter().GetResult()),
            ("维护消耗品通过背包右键使用", () => MerchantSaleTests.CareBagItemAsync(false).GetAwaiter().GetResult()),
            ("维护消耗品悬停名称不符时禁止右键", () => MerchantSaleTests.CareBagItemAsync(true).GetAwaiter().GetResult()),
            ("维护消耗品悬停期间进入冷却时禁止右键", () => MerchantSaleTests.CareBagItemAsync(false, cooldownOnHover: true).GetAwaiter().GetResult()),
            ("维护消耗品悬停期间进入战斗时禁止吃食品", () => MerchantSaleTests.CareBagItemAsync(false, enterCombatOnHover: true).GetAwaiter().GetResult()),
            ("维护规则按角色、宝宝、血蓝、状态与作战时机执行", () => HuntTests.CareRulesUseResourcesAurasAndCombatPhaseAsync().GetAwaiter().GetResult()),
            ("维护血量在原地等待、缺值和换宠时重新核实", () => HuntTests.HealthBeforePullRetryAsync().GetAwaiter().GetResult()),
            ("维护血量限制复活回程主动选怪", () => HuntTests.HealthBeforeRevivePullAsync().GetAwaiter().GetResult()),
            ("维护血量未达恢复线禁止主动开怪但保留反击", () => HuntTests.HealthBeforePullAsync().GetAwaiter().GetResult()),
            ("原地恢复等待期间按脱战规则使用食品", () => HuntTests.CareWhileWaitingAsync().GetAwaiter().GetResult()),
            ("维护原地恢复按血蓝恢复线等待，进战退出，回血慢时继续等待", () => HuntTests.CareRestWaitsForHealthAndManaAndYieldsAsync().GetAwaiter().GetResult()),
            ("原地恢复宝宝血量按独立触发线及恢复线等待", () => HuntTests.CareRestWaitsForPetHealthAsync().GetAwaiter().GetResult()),
            ("原地恢复宝宝血量保护死亡缺宠和换宠", () => HuntTests.CareRestSkipsMissingDeadOrReplacedPetsAsync().GetAwaiter().GetResult()),
            ("原地恢复宝宝血量无需另配维护规则即可读取血量", () => HuntTests.CareRestReadsPetHealthWithoutActionRulesAsync().GetAwaiter().GetResult()),
            ("维护恢复按键兼容旧配置", AccountConfigurationTests.CareRestKeyPersistence),
            ("原地恢复宝宝血量阈值兼容旧配置并随方案保存", AccountConfigurationTests.CarePetRestThresholdPersistence),
            ("按键选择器的字母和数字按标准键盘排布", KeyboardPickerUsesStandardLayout),
            ("维护战斗中补宝宝，脱战后吃食品并确认恢复", () => HuntTests.CareFoodAndCombatSkillsUseTheRightPhaseAsync().GetAwaiter().GetResult()),
            ("宠物治疗召唤复活角色等级限制", () => HuntTests.PetLevelLimitAsync().GetAwaiter().GetResult()),
            ("治疗宠物低血量优先发键", () => HuntTests.MendPetTakesPriorityOverOtherCareAsync().GetAwaiter().GetResult()),
            ("治疗宠物未起引导时限次补按", () => HuntTests.MendPetRetriesMissingChannelAsync().GetAwaiter().GetResult()),
            ("治疗宠物等待公共冷却并保护完整引导", () => HuntTests.MendPetWaitsForCastingAndChannelEndAsync().GetAwaiter().GetResult()),
            ("治疗宠物临发核验只依赖本次的必要字段", () => HuntTests.MendPetPreflightOnlyRequiresItsOwnFieldsAsync().GetAwaiter().GetResult()),
            ("治疗宠物巡逻途中先停步再等公共冷却", () => HuntTests.MendPetStopsPatrolBeforeCooldownEndsAsync().GetAwaiter().GetResult()),
            ("治疗宠物引导字段回绕和时间短读", HuntTests.MendPetReadsVerifiedChannelTiming),
            ("维护等待法力恢复后复活宝宝", () => HuntTests.CareRecoversManaBeforePetReviveAsync().GetAwaiter().GetResult()),
            ("维护读取真实角色与宝宝血蓝槽并排除集中值", HuntTests.CareReadsActualHealthAndManaSlots),
            ("维护快照短读保持、宠物身份和发键确认", () => HuntTests.CareSnapshotFaultsAndDispatchAsync().GetAwaiter().GetResult()),
            ("维护光环有效、到期、回绕和空状态", HuntTests.CareAuraRowsReadActiveAndExpired),
            ("整备配置兼容旧路径、服务能力和云端方案", AccountConfigurationTests.MaintenanceSettingsPersistence),
            ("背包与箭袋快照的会话、短读和合法空值", () => InventoryTests.SnapshotPublicationAsync().GetAwaiter().GetResult()),
            ("整备库存稳定快照合并空格和箭量，跨角色等待首份数据", () => InventoryTests.MaintenanceSupplySnapshotAsync().GetAwaiter().GetResult()),
            ("整备库存超时等待后优先维修", () => HuntTests.WaitForMaintenanceBeforeHuntAsync().GetAwaiter().GetResult()),
            ("背包箭袋独立遍历与整备低耐久 15% 边界", InventoryTests.ReadsSeparateBagKinds),
            ("整备库存 物品对象表跨页短读与必需行复核", InventoryTests.ItemObjectTableShortRead),
            ("压缩页 野外装备与活动服务窗口", InventoryTests.FieldPanels),
            ("选怪吸附 休眠飞行窗口短读与活动服务面板", InventoryTests.SelectionPanels),
            ("压缩页 快捷面板忽略休眠服务窗口", InventoryTests.ShortcutPanels),
            ("压缩页 拍卖行与商人及批量进度", InventoryTests.ClosedAuction),
            ("压缩页 退出只检查活动弹窗", InventoryTests.HiddenExitPopup),
            ("炉石背包 交易和邮件原生页不可读时按活动面板判断", InventoryTests.ReadsBagsWithUnmappedTradeAndMailFrames),
            ("拍卖登记乱序且优先续接草稿", MerchantSaleTests.AuctionOrder),
            ("商人出售一键卖灰与乱序出售", () => MerchantSaleTests.JunkSaleAsync().GetAwaiter().GetResult()),
            ("商人出售灰色和名单物品，核对格位及出售结果", () => MerchantSaleTests.SellAsync().GetAwaiter().GetResult()),
            ("交易准备重试 持续失败", () => MerchantSaleTests.SaleRetryStopsAsync(false).GetAwaiter().GetResult()),
            ("交易准备重试 手动停止", () => MerchantSaleTests.SaleRetryStopsAsync(true).GetAwaiter().GetResult()),
            ("交易准备重试 拍卖背包", () => MerchantSaleTests.AuctionRecoveryAsync("inventory").GetAwaiter().GetResult()),
            ("交易准备重试 出售格位", () => MerchantSaleTests.TradePreparationRetryAsync(MerchantServices.Sale).GetAwaiter().GetResult()),
            ("交易准备重试 修理控件", () => MerchantSaleTests.TradePreparationRetryAsync(MerchantServices.Repair).GetAwaiter().GetResult()),
            ("交易准备重试 补箭商品", () => MerchantSaleTests.TradePreparationRetryAsync(MerchantServices.Arrows).GetAwaiter().GetResult()),
            ("整备诊断 商人零出售记录候选与拦截原因", () => MerchantSaleTests.LogsReasonsForZeroSalesAsync().GetAwaiter().GetResult()),
            ("整备诊断 会话失效记录原进程和失效环节", () => HuntTests.SessionLossLogsPreviousProcessAsync().GetAwaiter().GetResult()),
            ("快照版本 商人出售不能用恢复后会话确认旧交易", () => MerchantSaleTests.SaleConfirmationRejectsReopenedSessionAsync().GetAwaiter().GetResult()),
            ("快照版本 发布、失败保留、局部更新与新会话", () => HuntTests.SnapshotVersionsTrackPublicationAsync().GetAwaiter().GetResult()),
            ("快照边界 转向重试由 Provider 核验镜头发布", HuntTests.CameraRetriesUseProvider),
            ("独立转向 镜头反馈与危险死亡打断", () => HuntTests.IndependentCameraFeedbackAsync().GetAwaiter().GetResult()),
            ("快照边界 挂机一般读取短读时保留已发布值", () => HuntTests.OrdinaryHuntReadsHoldTheirPublicationAsync().GetAwaiter().GetResult()),
            ("快照边界 状态技能换会话后等待首份发布", () => HuntTests.StatusReadsWaitForFirstPublicationAfterSessionChangeAsync().GetAwaiter().GetResult()),
            ("快照边界 登录和退出适配器只依赖 Provider，重载不依赖桌面", HuntTests.AccountDesktopReadsStayBehindSnapshotProviders),
            ("快照边界 商人和拍卖交易只从 Provider 确认结果", HuntTests.TransactionReadsStayBehindSnapshotProvider),
            ("快照边界 远程装备和箭量只从 Provider 获取", HuntTests.CombatAmmoUsesPublishedSnapshots),
            ("快照边界 战斗右键只使用已发布的挂机快照", HuntTests.CombatCameraUsesPublishedWorld),
            ("快照边界 桌面短读等待新界面且不能用旧界面点击", () => HuntTests.DesktopSnapshotsKeepSameSessionAndRejectStaleInputAsync().GetAwaiter().GetResult()),
            ("快照边界 换进程时拒绝晚到的退出读数", () => HuntTests.DesktopSnapshotsRejectLateExitObservationAsync().GetAwaiter().GetResult()),
            ("拾取诊断 回执落盘不占用采集设备", () => HuntTests.LootDiagnosticsReleaseDeviceAsync().GetAwaiter().GetResult()),
            ("拾取诊断 发键拦截、无回执和后续状态变化", () => HuntTests.LootInputEvidenceAsync().GetAwaiter().GetResult()),
            ("拾取诊断 持有到顶后按 W 中断仍关联关窗结果", () => HuntTests.LootStepInterruptedAsync().GetAwaiter().GetResult()),
            ("快照版本 拾取确认等待同一具尸体的后续发布", () => HuntTests.LootConfirmationWaitsForNewPublicationAsync().GetAwaiter().GetResult()),
            ("PointMouseMode 商人出售实际使用选定的移动方式", () => Task.Run(MerchantSaleTests.SellWithSelectedMouseModeAsync).GetAwaiter().GetResult()),
            ("商人出售白色装备勾选、名单优先级及分类复核", () => MerchantSaleTests.WhiteEquipmentSaleAsync().GetAwaiter().GetResult()),
            ("商人整备按顺序出售、修理、按箭袋容量翻页补箭", () => MerchantSaleTests.ResupplyAsync().GetAwaiter().GetResult()),
            ("商人整备短读 控件表尾部不完整仍读取原生对象", InventoryTests.ReadsNativeControlWithShortNodeTail),
            ("商人整备短读 货物布局不可读仍能核对修理按钮", InventoryTests.ReadsRepairWithoutGoodsLayout),
            ("商人整备短读 修理控件恢复后完成两项服务", () => MerchantSaleTests.MerchantServiceShortReadAsync(MerchantServices.Repair, recovers: true).GetAwaiter().GetResult()),
            ("商人整备短读 修理不可用仍可补箭", () => MerchantSaleTests.MerchantServiceShortReadAsync(MerchantServices.Repair).GetAwaiter().GetResult()),
            ("商人整备短读 补箭不可用仍可修理", () => MerchantSaleTests.MerchantServiceShortReadAsync(MerchantServices.Arrows).GetAwaiter().GetResult()),
            ("补箭诊断 商品分类失败记录货物编号和整备阶段", () => MerchantSaleTests.ArrowOfferReadFailureIsLoggedAsync().GetAwaiter().GetResult()),
            ("商人整备短读 两项不可用时返回已出售的七格", () => MerchantSaleTests.MerchantServiceShortReadAsync(MerchantServices.Repair | MerchantServices.Arrows).GetAwaiter().GetResult()),
            ("商人整备短读 修理结果未确认时禁止重发", () => MerchantSaleTests.MerchantConfirmationShortReadDoesNotReplayAsync(repair: true).GetAwaiter().GetResult()),
            ("交易确认 出售到账晚于三秒且窗口短读", () => MerchantSaleTests.TradeConfirmationSurvivesShortReadsAsync(false).GetAwaiter().GetResult()),
            ("交易确认 出售原格不变继续卖下一格", () => MerchantSaleTests.SkipUnchangedSaleAsync(false).GetAwaiter().GetResult()),
            ("交易确认 出售原格不变重启恢复旧单", () => MerchantSaleTests.SkipUnchangedSaleAsync(true).GetAwaiter().GetResult()),
            ("交易确认 出售原格不变短读重新计时且本轮不重卖", () => MerchantSaleTests.InterruptedSaleNeedsFreshWindowAsync().GetAwaiter().GetResult()),
            ("交易确认 出售提交后取消立刻恢复原单", () => MerchantSaleTests.SaleConfirmationResumesAfterCancellationAsync().GetAwaiter().GetResult()),
            ("交易确认 修理到账晚于三秒且窗口短读", () => MerchantSaleTests.TradeConfirmationSurvivesShortReadsAsync(true).GetAwaiter().GetResult()),
            ("交易确认 上架库存迟到时确认原单并追踪版本", () => MerchantSaleTests.ManualAuctionInputAsync(false, "post-late").GetAwaiter().GetResult()),
            ("交易确认 上架确认时限用尽后保留原单并复查", () => MerchantSaleTests.ManualAuctionInputAsync(false, "post-resume").GetAwaiter().GetResult()),
            ("商人整备短读 补箭结果未确认时禁止重发", () => MerchantSaleTests.MerchantConfirmationShortReadDoesNotReplayAsync(repair: false).GetAwaiter().GetResult()),
            ("补箭到账确认 箭袋短读超过三秒后继续补满", () => MerchantSaleTests.ArrowConfirmationWaitsForLateStockAsync(false).GetAwaiter().GetResult()),
            ("补箭到账确认 商人窗口短读也能确认到账", () => MerchantSaleTests.ArrowConfirmationWaitsForLateStockAsync(true).GetAwaiter().GetResult()),
            ("补箭到账确认 换会话后拒绝旧交易的库存确认", () => MerchantSaleTests.ArrowConfirmationRejectsNewSessionAsync().GetAwaiter().GetResult()),
            ("补箭余额 新角色 0 铜时不发送购买", () => MerchantSaleTests.ArrowPurchaseBudgetAsync(0, 10, 0).GetAwaiter().GetResult()),
            ("补箭余额 9 铜买不起 10 铜商品", () => MerchantSaleTests.ArrowPurchaseBudgetAsync(9, 10, 0).GetAwaiter().GetResult()),
            ("补箭余额 刚好 10 铜只买一组", () => MerchantSaleTests.ArrowPurchaseBudgetAsync(10, 10, 1).GetAwaiter().GetResult()),
            ("补箭余额 19 铜买一组后拦住第二笔", () => MerchantSaleTests.ArrowPurchaseBudgetAsync(19, 10, 1).GetAwaiter().GetResult()),
            ("补箭余额 20 铜能确认两组购买", () => MerchantSaleTests.ArrowPurchaseBudgetAsync(20, 10, 2).GetAwaiter().GetResult()),
            ("补箭余额 按当前商人商品实际售价判断", () => MerchantSaleTests.ArrowPurchaseBudgetAsync(10, 45, 0).GetAwaiter().GetResult()),
            ("补箭余额 0 铜可领取售价为 0 的商品", () => MerchantSaleTests.ArrowPurchaseBudgetAsync(0, 0, 2).GetAwaiter().GetResult()),
            ("补箭 枪只买轻弹丸，弓只买箭，缺货不混买", () => MerchantSaleTests.WeaponAmmoAsync().GetAwaiter().GetResult()),
            ("补箭余额 优先箭种买不起时尝试买得起的报价", () => MerchantSaleTests.ArrowPurchaseUsesAffordableOfferAsync().GetAwaiter().GetResult()),
            ("商人整备点击前核对窗口、商品、箭袋和耐久", () => MerchantSaleTests.MaintenanceClickGuardsAsync().GetAwaiter().GetResult()),
            ("修理专用 NPC 可安全开窗并确认全部修理", () => MerchantSaleTests.RepairOnlyMerchantAsync().GetAwaiter().GetResult()),
            ("拍卖出发 未绑定不自动找拍卖师，仍自动找商人和修理", () => HuntTests.MaintenanceDirectoryAsync().GetAwaiter().GetResult()),
            ("挂机整备 关闭后满包低耐久仍继续挂机", () => HuntTests.DisabledMaintenanceAsync().GetAwaiter().GetResult()),
            ("挂机整备满包出发、确认交易并恢复选怪", () => HuntTests.MaintenanceRoundTripAsync(full: true).GetAwaiter().GetResult()),
            ("挂机整备拍卖行 跨区无完整航线时暂缓并返回挂机点", () => HuntTests.AutomaticAuctionLastAsync("missing_flight").GetAwaiter().GetResult()),
            ("挂机整备拍卖行 商人全部关窗后上架再返程", () => HuntTests.AutomaticAuctionLastAsync("listed").GetAwaiter().GetResult()),
            ("挂机整备拍卖行 奥格瑞玛拍卖必达 清包后仍满包也要去拍卖行", () => HuntTests.AutomaticAuctionLastAsync("still_full").GetAwaiter().GetResult()),
            ("整备去程血蓝 途中停步恢复后继续去商人", () => HuntTests.MaintenanceOutboundRestoresVitalsAsync(toAuction: false).GetAwaiter().GetResult()),
            ("整备去程血蓝 商人关窗后先恢复再去拍卖师", () => HuntTests.MaintenanceOutboundRestoresVitalsAsync(toAuction: true).GetAwaiter().GetResult()),
            ("整备返程血蓝 关窗后先回血回蓝再返程", () => HuntTests.MaintenanceReturnRestoresVitalsAsync(duringWalk: false).GetAwaiter().GetResult()),
            ("整备返程血蓝 途中停步恢复后继续返程", () => HuntTests.MaintenanceReturnRestoresVitalsAsync(duringWalk: true).GetAwaiter().GetResult()),
            ("整备返程血蓝 飞行落地恢复后继续返程", () => HuntTests.MaintenanceTaxiRoundTripAsync(available: true, recoverAfterLanding: true).GetAwaiter().GetResult()),
            ("整备返程 铁炉堡拍卖关窗后直接走到飞行师购票", () => HuntTests.IronforgeAuctionReturnAsync().GetAwaiter().GetResult()),
            ("整备返程 铁炉堡飞行中和落地后重启只购票一次", () => HuntTests.IronforgeAuctionReturnAsync(true).GetAwaiter().GetResult()),
            ("整备返程 铁炉堡飞行师持续不可达时切换步行", () => HuntTests.IronforgeAuctionReturnAsync(stationBlocked: true).GetAwaiter().GetResult()),
            ("整备返程 怪物快照不完整时仍可返程", () => HuntTests.MaintenanceReturnSurveyDiagnosticsAsync().GetAwaiter().GetResult()),
            ("卡点回归 整备返程无路时限制原地脱困并可恢复", () => HuntTests.MaintenanceReturnStopsRepeatingRecoveryStepsAsync().GetAwaiter().GetResult()),
            ("寻路回归 整备去程反复中断且无进展时延后重算", () => HuntTests.MaintenanceTravelDefersAfterNoProgressAsync().GetAwaiter().GetResult()),
            ("寻路回归 整备去程短步脱困次数有上限", () => HuntTests.MaintenanceTravelDefersAfterNoProgressAsync(onlyRecoverySteps: true).GetAwaiter().GetResult()),
            ("寻路回归 整备侧移后重算并完成同一趟", () => HuntTests.MaintenanceReplansFromVerifiedSideStepAsync().GetAwaiter().GetResult()),
            ("寻路回归 长距离整备走出实际进度后继续同一趟", () => HuntTests.MaintenanceLongWalkKeepsVerifiedProgressAsync().GetAwaiter().GetResult()),
            ("寻路回归 整备先走安全路段再避让远处巡逻怪", () => HuntTests.MaintenanceWalksSafeSegmentsBeforeReplanningAsync().GetAwaiter().GetResult()),
            ("寻路回归 整备整段无路时绕到安全落脚点", () => HuntTests.MaintenanceFindsLocalDetourBeforeGivingUpAsync().GetAwaiter().GetResult()),
            ("寻路回归 整备去程去商人跳过重叠危险圈", () => HuntTests.MaintenanceOutboundIgnoresDangerAsync("multiple").GetAwaiter().GetResult()),
            ("寻路回归 整备去程去拍卖师跳过重叠危险圈", () => HuntTests.MaintenanceOutboundIgnoresDangerAsync("auction").GetAwaiter().GetResult()),
            ("寻路回归 整备去程跳过途中出现的危险圈", () => HuntTests.MaintenanceOutboundIgnoresDangerAsync("new_blocker").GetAwaiter().GetResult()),
            ("寻路回归 整备去程短步脱困进入危险圈后可续走", () => HuntTests.MaintenanceOutboundIgnoresDangerAsync("recovery").GetAwaiter().GetResult()),
            ("寻路回归 整备去程遇到危险怪攻击仍停步反击", () => HuntTests.MaintenanceOutboundIgnoresDangerAsync("attacked").GetAwaiter().GetResult()),
            ("寻路回归 整备返程跳过重叠危险圈", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("multiple").GetAwaiter().GetResult()),
            ("寻路回归 整备返程途中出现主动怪继续走", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("new_blocker").GetAwaiter().GetResult()),
            ("寻路回归 整备返程遇到落单低级主动怪继续走", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("low").GetAwaiter().GetResult()),
            ("寻路回归 整备返程窄道有怪不等待", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("narrow").GetAwaiter().GetResult()),
            ("寻路回归 整备返程多种怪物同时出现不绕路", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("mixed").GetAwaiter().GetResult()),
            ("寻路回归 整备返程直接通过主动怪区域", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("clears").GetAwaiter().GetResult()),
            ("寻路回归 整备返程不同楼层不绕路", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("other_floor").GetAwaiter().GetResult()),
            ("寻路回归 整备返程途中在危险圈内停步后可续走", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("resume_inside").GetAwaiter().GetResult()),
            ("寻路回归 整备返程短步脱困跳过危险圈", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("recovery").GetAwaiter().GetResult()),
            ("寻路回归 整备返程遇到危险怪攻击仍停步反击", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("attacked").GetAwaiter().GetResult()),
            ("寻路回归 整备返程未受攻击时穿过主动怪群", () => HuntTests.MaintenanceReturnIgnoresDangerAsync("group").GetAwaiter().GetResult()),
            ("寻路回归 绕路经过航点时直线距离变远仍算进展", () => HuntTests.MaintenanceLongWalkKeepsVerifiedProgressAsync(turnsAway: true).GetAwaiter().GetResult()),
            ("寻路回归 慢寻路结束后出发前复核主动怪抱团", () => HuntTests.MaintenanceChecksMonsterChangesAfterSlowPlanningAsync().GetAwaiter().GetResult()),
            ("挂机整备拍卖行 上架待确认时保留现场且不重发", () => HuntTests.AutomaticAuctionLastAsync("pending").GetAwaiter().GetResult()),
            ("交易确认 上架超时后在同一站复查原单并返程", () => HuntTests.AutomaticAuctionLastAsync("pending_recovers").GetAwaiter().GetResult()),
            ("挂机整备拍卖行 商人交易未确认时不进入上架", () => HuntTests.AutomaticAuctionLastAsync("merchant_unconfirmed").GetAwaiter().GetResult()),
            ("拍卖出发 奥格瑞玛未绑定时整备后直接返程", () => HuntTests.OrgrimmarRestartAsync(true).GetAwaiter().GetResult()),
            ("拍卖出发 固定城市从商人直接返回飞行师", StormwindTravelTests.SkipAuctionReturn),
            ("全拍卖 输入折扣、数量、无报价、变价保护", () => MerchantSaleTests.DiscountListingAsync().GetAwaiter().GetResult()),
            ("全拍卖 折扣、保护名单、商人只修理和补给", () => MerchantSaleTests.AllAuctionAsync().GetAwaiter().GetResult()),
            ("全拍卖 满包先丢弃，腾出空格不出发", () => HuntTests.FullBagDiscardAsync("freed").GetAwaiter().GetResult()),
            ("全拍卖 满包无物可丢才去拍卖", () => HuntTests.FullBagDiscardAsync("full").GetAwaiter().GetResult()),
            ("全拍卖 修理不触发非满包拍卖", () => HuntTests.FullBagDiscardAsync("repair").GetAwaiter().GetResult()),
            ("全拍卖 路上切换不再访问出售商人", () => HuntTests.AutomaticAuctionLastAsync("switch_all").GetAwaiter().GetResult()),
            ("全拍卖 自动整备跳过出售商人", () => HuntTests.AutomaticAuctionLastAsync("all").GetAwaiter().GetResult()),
            ("全拍卖 自动整备仅有拍卖师", () => HuntTests.AutomaticAuctionLastAsync("all_only").GetAwaiter().GetResult()),
            ("拍卖出发 复核共享规则和当前背包", () => MerchantSaleTests.AuctionDepartureInventoryAsync().GetAwaiter().GetResult()),
            ("拍卖出发 挂机清包后无匹配物品", () => HuntTests.AutomaticAuctionLastAsync("empty").GetAwaiter().GetResult()),
            ("拍卖出发 挂机仅有手动定价物品", () => HuntTests.AutomaticAuctionLastAsync("manual_only").GetAwaiter().GetResult()),
            ("拍卖出发 挂机背包读取超时", () => HuntTests.AutomaticAuctionLastAsync("unreadable").GetAwaiter().GetResult()),
            ("拍卖出发 续跑时背包已无可上架物品", () => HuntTests.AutomaticAuctionLastAsync("restart_empty").GetAwaiter().GetResult()),
            ("拍卖出发 续跑时已解除拍卖师绑定", () => HuntTests.AutomaticAuctionLastAsync("restart_unbound").GetAwaiter().GetResult()),
            ("拍卖出发 手动整备无可上架物品", () => HuntTests.ManualAuctionTravelAsync("empty").GetAwaiter().GetResult()),
            ("挂机整备拍卖行 未绑定时商人整备后返程", () => HuntTests.AutomaticAuctionLastAsync("unbound").GetAwaiter().GetResult()),
            ("挂机整备 满 3 级才因满包出发，低耐久可提前维修", () => HuntTests.MaintenanceWaitsForLevelThreeAsync().GetAwaiter().GetResult()),
            ("挂机整备 无商人低耐久等待修好再选怪", () => HuntTests.LowDurabilityWithoutVendorAsync().GetAwaiter().GetResult()),
            ("挂机整备 低耐久维修不可达时等待", () => HuntTests.LowDurabilityRouteRetryAsync().GetAwaiter().GetResult()),
            ("挂机整备 升到 7 级恢复箭袋容量补给", () => HuntTests.MaintenanceResumesArrowSupplyAtLevelSevenAsync().GetAwaiter().GetResult()),
            ("挂机整备 低耐久去修理并补箭后返程", () => HuntTests.MaintenanceRoundTripAsync(full: false).GetAwaiter().GetResult()),
            ("挂机整备按旧清包路点顺序分别拜访两个商人", () => HuntTests.MaintenanceRoutesAndDestinationsAsync().GetAwaiter().GetResult()),
            ("挂机整备同一商人出售并补箭后再去修理", () => HuntTests.MaintenanceBuysArrowsAtCleanupBeforeSeparateRepairAsync().GetAwaiter().GetResult()),
            ("挂机整备低耐久独立触发并顺路补满箭袋", () => HuntTests.MaintenanceVisitsRepairAndArrowVendorsAsync().GetAwaiter().GetResult()),
            ("装备零耐久 右键背包炉石回程后才整备", () => MerchantSaleTests.BrokenEquipmentUsesHearthstoneBeforeMaintenanceAsync().GetAwaiter().GetResult()),
            ("装备零耐久 炉石跨图后使用落地图的修理商人", () => MerchantSaleTests.BrokenEquipmentUsesHearthstoneBeforeMaintenanceAsync(crossMap: true).GetAwaiter().GetResult()),
            ("装备零耐久 炉石未确认回程超时后恢复原整备路线", () => MerchantSaleTests.BrokenEquipmentUsesHearthstoneBeforeMaintenanceAsync(returnTimesOut: true).GetAwaiter().GetResult()),
            ("炉石绑定 在线休息校验空闲且无需装备损坏", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("rest").GetAwaiter().GetResult()),
            ("炉石绑定 已在返程点仍可使用", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("near").GetAwaiter().GetResult()),
            ("炉石绑定 三维距离正好 200 码时仍可使用", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("distance-edge").GetAwaiter().GetResult()),
            ("炉石绑定 高差正好 100 码时仍可使用", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("height-edge").GetAwaiter().GetResult()),
            ("炉石绑定 同图远距离仍可使用", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("far").GetAwaiter().GetResult()),
            ("炉石绑定 同坐标跨图仍可使用", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("other-map").GetAwaiter().GetResult()),
            ("炉石绑定 同平面坐标跨楼层仍可使用", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("other-floor").GetAwaiter().GetResult()),
            ("炉石绑定 坐标短读不影响整备", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("short-read").GetAwaiter().GetResult()),
            ("炉石绑定 悬停期间变更绑定仍可使用", () => MerchantSaleTests.HearthstoneUsesBindingPositionAsync("rebound").GetAwaiter().GetResult()),
            ("炉石绑定 解析地图、区域和世界坐标", MerchantSaleTests.HearthstoneBindingReadsMapAndCoordinates),
            ("整备低耐久 15% 同一商人一趟出售、修理和补箭", () => HuntTests.LowDurabilitySchedulesAllMaintenanceAsync(sameMerchant: true).GetAwaiter().GetResult()),
            ("整备低耐久 15% 分开商人一趟出售、修理和补箭", () => HuntTests.LowDurabilitySchedulesAllMaintenanceAsync(sameMerchant: false).GetAwaiter().GetResult()),
            ("整备低耐久 15% 箭袋已满时同趟出售和修理", () => HuntTests.LowDurabilitySchedulesAllMaintenanceAsync(sameMerchant: true, fullQuiver: true).GetAwaiter().GetResult()),
            ("挂机整备尝试补箭，确认无商品且箭量足够时返回", () => HuntTests.MaintenanceReturnsWhenOptionalArrowsUnavailableAsync().GetAwaiter().GetResult()),
            ("补箭重试 关窗重开只补箭再修理", () => HuntTests.MaintenanceRetriesArrowsAfterReopeningAsync(false).GetAwaiter().GetResult()),
            ("补箭重试 重开用尽后继续修理", () => HuntTests.MaintenanceRetriesArrowsAfterReopeningAsync(true).GetAwaiter().GetResult()),
            ("补箭重试 已提交待确认时不重开", () => HuntTests.MaintenanceReturnsAfterPartialServiceAsync(ArrowSupplyOutcome.Unconfirmed).GetAwaiter().GetResult()),
            ("补箭余额 不足且还有箭时返程", () => HuntTests.MaintenanceWithUnaffordableArrowsAsync(true).GetAwaiter().GetResult()),
            ("补箭余额 不足且断箭时仍返程", () => HuntTests.MaintenanceWithUnaffordableArrowsAsync(false).GetAwaiter().GetResult()),
            ("挂机整备不可达、交互重试和交易取消处理", () => HuntTests.MaintenanceRetryAndCancelAsync().GetAwaiter().GetResult()),
            ("挂机整备交易时限 超过 45 秒仍完成补箭并返程", () => HuntTests.MaintenanceTradeDeadlineAsync(expire: false).GetAwaiter().GetResult()),
            ("挂机整备交易时限 到两分钟才取消交易", () => HuntTests.MaintenanceTradeDeadlineAsync(expire: true).GetAwaiter().GetResult()),
            ("挂机整备受攻击时关闭商店并保护会话边界", () => HuntTests.MaintenanceDefenseAndSessionAsync().GetAwaiter().GetResult()),
            ("整备去程拾取 满包后腾出空位可以剥皮", () => HuntTests.MaintenanceFullBagLootAsync("skin").GetAwaiter().GetResult()),
            ("整备去程拾取 有空位去卖货时可以剥皮", () => HuntTests.MaintenanceFullBagLootAsync("sale").GetAwaiter().GetResult()),
            ("整备去程拾取 满包剥皮产物装不下就放弃", () => HuntTests.MaintenanceFullBagLootAsync("skin_full").GetAwaiter().GetResult()),
            ("整备返程拾取 拾取复核拒绝不重发", () => HuntTests.MaintenanceReturnLootAsync("loot_rejected").GetAwaiter().GetResult()),
            ("整备返程拾取 剥皮复核拒绝不重发", () => HuntTests.MaintenanceReturnLootAsync("skin_rejected").GetAwaiter().GetResult()),
            ("整备返程拾取 软目标不匹配不能剥皮", () => HuntTests.MaintenanceReturnLootAsync("wrong_soft").GetAwaiter().GetResult()),
            ("整备返程拾取 尸体消失跳过剥皮", () => HuntTests.MaintenanceReturnLootAsync("gone").GetAwaiter().GetResult()),
            ("整备返程拾取 剥皮超时不重发", () => HuntTests.MaintenanceReturnLootAsync("skin_timeout").GetAwaiter().GetResult()),
            ("整备返程拾取 剥皮时优先自卫", () => HuntTests.MaintenanceReturnLootAsync("defense").GetAwaiter().GetResult()),
            ("满包整备拾取 出发前先尝试拾取刚击杀的尸体", () => HuntTests.MaintenanceFullBagLootAsync("departure").GetAwaiter().GetResult()),
            ("满包整备拾取 去程自卫后能捡就捡再继续", () => HuntTests.MaintenanceFullBagLootAsync("picked").GetAwaiter().GetResult()),
            ("满包整备拾取 掉落捡不起就放下且不重发", () => HuntTests.MaintenanceFullBagLootAsync("full").GetAwaiter().GetResult()),
            ("整备返程拾取 自卫后先拾取再继续原行程", () => HuntTests.MaintenanceReturnLootAsync("picked").GetAwaiter().GetResult()),
            ("整备返程拾取 走不到尸体就继续返程", () => HuntTests.MaintenanceReturnLootAsync("blocked").GetAwaiter().GetResult()),
            ("整备返程拾取 未确认时继续返程且不重发", () => HuntTests.MaintenanceReturnLootAsync("unconfirmed").GetAwaiter().GetResult()),
            ("整备返程拾取 单具尸体等不到正式快照时继续返程", () => HuntTests.MaintenanceReturnLootAsync("timeout").GetAwaiter().GetResult()),
            ("整备返程拾取 尊重关闭拾取设置", () => HuntTests.MaintenanceReturnLootAsync("disabled").GetAwaiter().GetResult()),
            ("挂机整备在交易前遇敌时关窗，自卫结束后继续整备", () => HuntTests.MaintenanceResumesAfterSafeTradePauseAsync().GetAwaiter().GetResult()),
            ("挂机整备三千码往返各执行一次完整 A*", () => HuntTests.MaintenanceWalksEntireAStarRouteAsync(false).GetAwaiter().GetResult()),
            ("挂机整备途中遇战后从实际位置重算原目的地", () => HuntTests.MaintenanceWalksEntireAStarRouteAsync(true).GetAwaiter().GetResult()),
            ("挂机整备核对商人目标和距离后按固定 F 并确认窗口", () => MerchantSaleTests.AutomaticMerchantInteractionAsync().GetAwaiter().GetResult()),
            ("低级补箭 3～6 级上限三组，7 级起按箭袋容量补给", () => MerchantSaleTests.StarterArrowStockLimitAsync().GetAwaiter().GetResult()),
            ("友方选择键区分空桶和损坏的按键链", HuntTests.FriendlyBindingHandlesEmptyBucketsAndDamagedChains),
            ("锁怪固定 Tab 键位表短读仍可按键", () => HuntTests.EnemySelectionUsesTabWithoutReadingBindingsAsync().GetAwaiter().GetResult()),
            ("盗贼光环按需采样和临发核实", HuntTests.RogueAuraReadCount),
            ("丢锁按需确认生死和位置，不读拾取窗口", () => HuntTests.EngagementWithoutLootAsync().GetAwaiter().GetResult()),
            ("拾取固定 F 键位表短读仍可按键", () => HuntTests.LootUsesFixedFWithoutReadingBindingsAsync().GetAwaiter().GetResult()),
            ("所有交互入口固定 F 不反查绑定", HuntTests.FixedInteractionDoesNotResolveBindings),
            ("补箭 商人特征码货物行只选可购买的整组箭或轻弹丸", MerchantSaleTests.DecodeArrowOffers),
            ("清包 NPC 快照保留、空目标和会话切换", () => RouteRecordingTests.CleanupNpcSnapshotsAsync().GetAwaiter().GetResult()),
            ("拍卖行 NPC 由选中目标及服务标志确认", HuntTests.SelectedAuctioneerSupportsMaintenanceBinding),
            ("路径执行按钮在两个路径页可见并传递当前路线和停止操作", AccountPathExecutionFlow),
            ("路径执行三点顺序、转向符号、水平到点与键鼠释放", () => RouteExecutionTests.FollowsThreePointsAsync().GetAwaiter().GetResult()),
            ("路径执行就近开始、跨图和死亡停止、取消及输入失败清理", () => RouteExecutionTests.StopsSafelyAsync().GetAwaiter().GetResult()),
            ("A* 普通中间航点忽略高度差，重规划和特殊航点保持各自规则", () => RouteExecutionTests.PlannedCornerHeightAsync().GetAwaiter().GetResult()),
            ("A* 航点持续按 W，同 XY 的不同楼层不算到达", () => RouteExecutionTests.FollowsPlannedCornersAsync().GetAwaiter().GetResult()),
            ("锁怪直走 目标持续移动时仍能手动停止和检测卡住", () => RouteExecutionTests.MovingTargetRetainsStopGuardsAsync().GetAwaiter().GetResult()),
            ("A* 日志记录卡住的航点和高度差", () => RouteExecutionTests.LogsBlockedWaypointAsync().GetAwaiter().GetResult()),
            ("NPC 点对点复测 地面受阻后重算同一目的地", () => RouteExecutionTests.CoordinateTravelRelocatesAtMostOnceAsync(false).GetAwaiter().GetResult()),
            ("NPC 点对点复测 重算后仍受阻及时退出", () => RouteExecutionTests.CoordinateTravelRelocatesAtMostOnceAsync(true).GetAwaiter().GetResult()),
            ("NPC 点对点侧移 受阻先走侧向落脚点再从实读位置重算", () => RouteExecutionTests.CoordinateTravelStepsAsideAfterBlockedAsync(true).GetAwaiter().GetResult()),
            ("NPC 点对点侧移 没有安全落脚点时直接重算", () => RouteExecutionTests.CoordinateTravelStepsAsideAfterBlockedAsync(false).GetAwaiter().GetResult()),
            ("A* 穿越终点立即松键并确认停稳", () => RouteExecutionTests.StopsAtPlannedDestinationAsync().GetAwaiter().GetResult()),
            ("A* 多航点单程执行，按住 W 走直段，终点不折返", () => RouteExecutionTests.FollowsPlannedRouteOnceAsync().GetAwaiter().GetResult()),
            ("A* 飞行管理员楼梯中间航点单独放宽", () => RouteExecutionTests.RelaxesOnlyFlightMasterStairCornersAsync().GetAwaiter().GetResult()),
            ("A* 奥格瑞玛上塔先走到转角再上楼", () => RouteExecutionTests.WalksIntoOrgrimmarUphillTurnBeforeClimbingAsync().GetAwaiter().GetResult()),
            ("A* 记录过渡只跳一次并连续走到终点", () => RouteExecutionTests.JumpsOnlyAtRecordedPassageAsync().GetAwaiter().GetResult()),
            ("路径精准朝向 松开右键后复核并处理回偏", () => RouteExecutionTests.PreciseFacingConfirmsAfterMouseReleaseAsync().GetAwaiter().GetResult()),
            ("NPC 点对点复测 跨区楼梯独立受阻可重算且不循环", () => RouteExecutionTests.DistinctStallsAsync().GetAwaiter().GetResult()),
            ("点对点飞行楼梯受阻后从实际坐标重规划", () => HuntTests.PointTaxiReplansBlockedStationApproachAsync().GetAwaiter().GetResult()),
            ("点对点飞行两处楼梯先后受阻仍只尝试一次登机", () => HuntTests.PointTaxiReplansBlockedStationApproachAsync(twoStairs: true).GetAwaiter().GetResult()),
            ("点对点飞行前进受阻后先侧移再重规划", () => HuntTests.PointTaxiReplansBlockedStationApproachAsync(true).GetAwaiter().GetResult()),
            ("寻路页签读取坐标、预览及取消移动", CoordinateNavigationFlow),
            ("路径执行坐标发布独立于相机并阻止跨角色续跑", () => RouteExecutionTests.PublishesTrustedPoseAsync().GetAwaiter().GetResult()),
            ("路径执行行进微调、到点中止微调、大角度停步和跳跃脱困", () => RouteExecutionTests.AdjustsAndRecoversAsync().GetAwaiter().GetResult()),
            ("账号设置界面 单独保存方案并更新同名方案", () =>
            {
                using var fixture = new Fixture();
                var accounts = fixture.NewAccounts();
                accounts.Add(Profile(1), "TestHunter", fixture.Online);
                var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
                using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
                DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                {
                    var save = Find<Button>(dialog, "saveAccountScheme");
                    var name = Find<TextBox>(dialog, "accountSchemeName");
                    name.Text = "   ";
                    Require(save.Visible && !save.Enabled);
                    foreach (var value in new[] { 17, 100 })
                    {
                        name.Text = value == 17 ? " Test " : "test";
                        Find<TrackBar>(dialog, "navigationReach").Value = value;
                        save.PerformClick();
                        PumpUntil(() => save.Enabled);
                        var saved = schemes.Load().Single();
                        Require(saved.Name == name.Text.Trim() && saved.Settings.NavigationReach == value / 20m);
                        Require(Find<ComboBox>(dialog, "savedAccountSchemes").SelectedItem is AccountScheme selected
                            && selected.Revision == saved.Revision);
                        Require(!form.HasSaved && accounts.Load().Single().SchemeName == "");
                    }
                });
            }),
            ("流畅移动 设置切换、账号和方案保存、双语布局", SmoothNavigationSettings),
            ("流畅移动 手动整备、灵魂医者、邮箱和侧移使用各自的精度", () => HuntTests.CheckServiceNavigationAsync().GetAwaiter().GetResult()),
            ("寻路精度 保存方案和重新打开", () =>
            {
                using var fixture = new Fixture();
                var accounts = fixture.NewAccounts();
                accounts.Add(Profile(1), "TestHunter", fixture.Online);
                var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
                foreach (var expected in new[] { 60, 17 })
                {
                    using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
                    DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                    {
                        var slider = Find<TrackBar>(dialog, "navigationReach");
                        Require(slider is { Visible: true, Minimum: 17, Maximum: 100 } && slider.Value == expected);
                        var yaw = Find<TrackBar>(dialog, "combatYawTolerance");
                        Require(yaw is { Minimum: 1, Maximum: 30 } && yaw.Value == (expected == 60 ? 30 : 7));
                        yaw.Value = 7;
                        var angle = Find<TrackBar>(dialog, "chaseStartAngle");
                        var melee = Find<TrackBar>(dialog, "meleeReach");
                        Require(melee is { Minimum:15, Maximum:50 } && melee.Value==(expected==60 ? 35 : 27));
                        melee.Value=27;
                        var range = Find<TrackBar>(dialog, "attackDistance");
                        var buffer = Find<TrackBar>(dialog, "attackBuffer");
                        Require((angle.Value, range.Value, buffer.Value) == (expected == 60 ? (1, 30, 5) : (25, 24, 3)));
                        (angle.Value, range.Value, buffer.Value) = (25, 24, 3);
                        slider.Value = expected == 60 ? 17 : 100;
                        Find<TextBox>(dialog, "accountSchemeName").Text = "寻路";
                        Find<Button>(dialog, "saveAccountSettings").PerformClick();
                        PumpUntil(() => form.HasSaved);
                        Require(schemes.Load().Single().Settings is { CombatYawTolerance: 3.5m, ChaseStartAngle: 25, MeleeReach: 2.7, AttackDistance: 24, AttackBuffer: 3 } saved && saved.NavigationReach == slider.Value / 20m);
                    });
                }
            }),
            ("寻路精度 重算后普通拐点继续使用游标", () => RouteExecutionTests.SliderAppliesAfterReplanningAsync().GetAwaiter().GetResult()),
            ("寻路精度 终点、转角、门和服务交互", () =>
            {
                Require(JsonSerializer.Deserialize<AccountAutomationSettings>("{}")! is {NavigationReach:3m, MeleeReach:3.5});
                Require(new AccountAutomationSettings {MeleeReach=0}.Normalize().MeleeReach==1.5);
                Require(new AccountAutomationSettings {MeleeReach=6}.Normalize().MeleeReach==5);
                Require(new AccountAutomationSettings {MeleeReach=3.24}.Normalize().MeleeReach==3.2);
                Require(new AccountAutomationSettings { NavigationReach = 7 }.Normalize().NavigationReach == 5);
                var end = new HuntRoutePoint(10, 0, 0);
                var route = new CoordinateRoute(0, default, [new(4, 0, 0), end], 10);
                var request = new CoordinateNavigationRequest("", end, true);
                var walk = request.WalkRoute(route, 5);
                Require(walk.ReachDistance == 5 && walk.CornerReachDistance == 5);
                Require((route with { ThroughDoor = true }).GroundWalk(5, 5).ReachDistance == .85m);
                Require((route with { DetailedGround = true }).GroundWalk(2.25m, 3.65m).CornerReachDistance == 3.65m);
                var door = new HuntRoutePoint(6, 0, 0);
                var mixed = (route with { ThroughDoor = true, Waypoints = [route.Waypoints[0], door, end],
                    PreciseCorners = [door] }).GroundWalk(3, 3);
                Require(mixed.CornerReachDistance == 3 && mixed.CornerReachOverride?.Invoke(0) is null &&
                    mixed.CornerReachOverride?.Invoke(1) == .6m);
                Require((route with { CenteredCorners = [end] }).GroundWalk(5, 5).ReachDistance == .85m);
                Require((route with { FinalReach = .35m }).GroundWalk(5, 5).ReachDistance == .35m);
                Require((request with { Auctioneer = true }).WalkRoute(route, 5).ReachDistance == .85m);
                Require((request with { ServiceArrival = RouteArrival.FlightMaster }).WalkRoute(route, 5).ReachDistance == .85m);
            }),
            ("路径转向 Roadhog 分段、双轴拖动和相机稳定回读", () => RouteExecutionTests.MatchesRoadhogTurnAsync().GetAwaiter().GetResult()),
            ("路径转向 Roadhog 锁怪边界与 A 到 B 逐步像素", () => RouteExecutionTests.MatchesRoadhogPreLockStepsAsync().GetAwaiter().GetResult()),
            ("路径转向 Roadhog 精确 A* 起步与大角度停步逐步像素", () => RouteExecutionTests.MatchesRoadhogPreciseTurnAsync().GetAwaiter().GetResult()),
            ("路径转向 Roadhog 行走双轴微调与新回读逐步像素", () => RouteExecutionTests.MatchesRoadhogMovingStepsAsync().GetAwaiter().GetResult()),
            ("路径转向 行进中单独调整俯仰，到点才松开 W", () => RouteExecutionTests.AdjustsPitchWithoutReleasingForwardAsync().GetAwaiter().GetResult()),
            ("路径转向 普通、平滑和追怪先按 W 再修正俯仰", () => RouteExecutionTests.StartsBeforePitchCorrectionAsync().GetAwaiter().GetResult()),
            ("路径转向 挂机转向结束或中断松开右键，已对准不按", () => HuntTests.ReleasesRightButtonAfterTurnsAsync().GetAwaiter().GetResult()),
            ("路径转向首次无响应后复位光标并重按右键", () => RouteExecutionTests.RecoversUnchangedCameraAsync().GetAwaiter().GetResult()),
            ("路径转向 奥格瑞玛拍卖必达 原地复位再转向", () => RouteExecutionTests.RetriesStationaryTurnAfterMouseResetAsync(false).GetAwaiter().GetResult()),
            ("路径转向 奥格瑞玛拍卖必达 原地重试可取消", () => RouteExecutionTests.RetriesStationaryTurnAfterMouseResetAsync(true).GetAwaiter().GetResult()),
            ("路径转向两轮仍偏时继续停步校正", () => RouteExecutionTests.RetriesOvershotTurnAsync().GetAwaiter().GetResult()),
            ("路径转向 WoW 灵敏度实测比例下半圈收敛且稳定俯仰零输入", () => RouteExecutionTests.WowCameraFeedbackConvergesWithoutRockingAsync().GetAwaiter().GetResult()),
            ("路径转向 精准转向微步、跨零、反馈与松键", () => Task.Run(RouteExecutionTests.PrecisionTurningAsync).GetAwaiter().GetResult()),
            ("路径转向 镜头校准使用指定的双轴计数且回读不会改写手填比例", () => RouteExecutionTests.ManualCameraCalibrationControlsDragAsync().GetAwaiter().GetResult()),
            ("路径转向 WoW 邻近上下坡航点保持可用俯仰", () => RouteExecutionTests.WowRouteKeepsGroundedPitchAsync().GetAwaiter().GetResult()),
            ("路径循环回到首点、往返折返和取消松键", () => RouteExecutionTests.LoopsAndReversesAsync().GetAwaiter().GetResult()),
            ("路径循环期间只占用绑定 DMA 并在取消后释放", () => RouteExecutionTests.ReleasesDmaLeaseAsync().GetAwaiter().GetResult()),
            ("魔兽偏移71619身份与71542历史配置", WowClientOffsetTests.CurrentClient71619Identity),
            ("魔兽偏移71619修理装备槽与字段校验", WowClientOffsetTests.CurrentClient71619Durability),
            ("魔兽偏移可直接获取当前定义并保留历史来源", WowClientOffsetTests.CurrentOffsetsAreAvailableDirectly),
            ("魔兽偏移基准、类型、常量和静态证据约束", WowClientOffsetTests.VerifiedFields),
            ("盗贼起手快捷键红色跳过和发键复核", () => SkillTests.RogueOpeningColorAsync().GetAwaiter().GetResult()),
            ("盗贼投掷后主动接近远程怪", () => HuntTests.RogueApproachesAfterThrowAsync().GetAwaiter().GetResult()),
            ("盗贼移动邪恶攻击补按保护", () => HuntTests.WalkingStrikeFeedbackAsync().GetAwaiter().GetResult()),
            ("盗贼投掷起手后进入动态决策", () => SkillTests.RogueOpeningAsync().GetAwaiter().GetResult()),
            ("盗贼投掷起手无反馈后限补一次并复核", () => SkillTests.RogueOpeningRetryAsync().GetAwaiter().GetResult()),
            ("盗贼投掷停步起手与25到30码补放", () => HuntTests.MovingThrowRetryAsync().GetAwaiter().GetResult()),
            ("盗贼投掷快照边界 停稳后复核发键", () => SkillTests.ThrowStationaryAsync().GetAwaiter().GetResult()),
            ("盗贼投掷追击中保留短暂冷却", () => HuntTests.MovingThrowRetryAsync(true).GetAwaiter().GetResult()),
            ("盗贼投掷临发越界后回到缓冲区仍要追到内圈", () => HuntTests.ThrowCrossedLimitAsync().GetAwaiter().GetResult()),
            ("盗贼投掷转向途中看到读条或掉血后禁止补放", () => HuntTests.ThrowFeedbackDuringTurnAsync().GetAwaiter().GetResult()),
            ("盗贼投掷补放临发反馈与距离时限", () => SkillTests.ThrowRetryPreflightAsync().GetAwaiter().GetResult()),
            ("盗贼投掷晚到冷却后立即击杀仍记录成功", () => SkillTests.ThrowConfirmedBeforeKillAsync().GetAwaiter().GetResult()),
            ("盗贼投掷补放后时钟回绕、延迟确认与换怪换会话", () => SkillTests.ThrowRetryLifecycleAsync().GetAwaiter().GetResult()),
            ("盗贼投掷挂机超距保留起手和补放训练记录", () => SkillTests.ThrowRetryAcrossAttackLimitAsync().GetAwaiter().GetResult()),
            ("盗贼快捷栏控制与临发复核", () => RoguePreferenceTests.HotbarAsync().GetAwaiter().GetResult()),
            ("盗贼动态技能决策", RogueTests.Decisions),
            ("AIEngine 盗贼正式快照、提交和反馈隔离", () => RoguePreferenceTests.EngineAsync().GetAwaiter().GetResult()),
            ("战斗偏好 盗贼资源与终结", RoguePreferenceTests.Decisions),
            ("战斗学习 快照与动作反馈隔离", () => RoguePreferenceTests.LearningAsync().GetAwaiter().GetResult()),
            ("战斗学习 V2 资源类型和长战斗光环", RoguePreferenceTests.TrainingSampling),
            ("战斗学习 V2 多职业快照和伤害归因", RoguePreferenceTests.TrainingV2),
            ("战斗学习 近期掉血与收尾", RoguePreferenceTests.RecentLoss),
            ("战斗学习 模型包签名热更新与回滚", () => ModelBundleTests.Run().GetAwaiter().GetResult()),
            ("战斗学习 跨职业伤害与收尾", () => RoguePreferenceTests.SharedLoss().GetAwaiter().GetResult()),
            ("战斗学习 快照边界与执行隔离", RoguePreferenceTests.LearningBoundary),
            ("战斗学习 模型与训练数据边界", () => RogueLearningModelTests.RunAsync().GetAwaiter().GetResult()),
            ("战斗学习 存储与留存", () => CombatStoreTests.RunAsync().GetAwaiter().GetResult()),
            ("战斗学习 整场决策与隔离", () => CombatJourneyTests.RunAsync().GetAwaiter().GetResult()),
            ("战斗学习 序列预测与重启", CombatSequenceTests.Model),
            ("战斗学习 从真实出招到序列决策", CombatSequenceTests.Worker),
            ("战斗学习 稀疏组合自主试用", CombatSequenceTests.Discovery),
            ("战斗学习 对照缺失保护", CombatEvolutionTests.MissingBaseline),
            ("战斗学习 对照后到评估", CombatEvolutionTests.ControlArrivesLast),
            ("战斗学习 抽签顺序与不完整周期", CombatEvolutionTests.RandomizedOrder),
            ("战斗学习 改招临发前增援复核", () => HuntTests.SequenceDispatchSafetyAsync().GetAwaiter().GetResult()),
            ("战斗学习 组合候选与发键核验", () => RogueSequenceGuardTests.RunAsync().GetAwaiter().GetResult()),
            ("战斗学习 盗贼残血追击与投掷", () => RoguePreferenceTests.ThrowPursuitAsync().GetAwaiter().GetResult()),
            ("战斗学习 V3 挂机采集导出和独立客户训练", HuntTrainingTests.Run),
            ("战斗学习 账号监控中英文和运行期保护", CombatLearningMonitor),
            ("战斗学习 受控探索、晋升与回滚", () => CombatEvolutionTests.RunAsync().GetAwaiter().GetResult()),
            ("战斗偏好 盗贼临发复核", () => RoguePreferenceTests.RecheckAsync().GetAwaiter().GetResult()),
            ("战斗偏好 猎人起手", () => CombatOpeningTests.PreferenceAsync().GetAwaiter().GetResult()),
            ("战斗偏好 智能选怪", () => HuntTests.CombatPreferenceAsync().GetAwaiter().GetResult()),
            ("战斗偏好 角色隔离与变化范围", BehaviorProfileTests.CombatVariation),
            ("战斗偏好 同职业固定条件回放", RoguePreferenceTests.SameClassReplay),
            ("盗贼发键前核验与延迟确认", () => SkillTests.RogueFeedbackAsync().GetAwaiter().GetResult()),
            ("盗贼中英文策略设置与方案保存", RogueSettingsFlow),
            ("技能配置兼容、等级刷新和保存顺序", SkillTests.CatalogAndRules),
            ("启动技能按已配置列表匹配实际栏位", () => SkillTests.WorkerStartupUsesConfiguredSkillsAsync().GetAwaiter().GetResult()),
            ("启动技能等当前会话确认技能栏", () => SkillTests.WorkerStartupWaitsForConfirmedCatalogAsync().GetAwaiter().GetResult()),
            ("启动技能绑定每会话确认一次并在换角色时重建", () => SkillTests.WorkerStartupKeepsOneConfirmedCatalogPerSessionAsync().GetAwaiter().GetResult()),
            ("启动技能绑定用于瞄准射击、重试、换目标和实时出手复核", () => SkillTests.CombatUsesConfirmedStartupBindingsAsync().GetAwaiter().GetResult()),
            ("维护按需读取 读条临发与恢复反馈", HuntTests.BusyCareReadScope),
            ("射程按需读取 压缩行和列布局", SkillTests.RangeReadScope),
            ("后台首次出手前识别奥术射击的共享冷却", () => HuntTests.FreshCombatReaderRespectsSharedCooldownAsync().GetAwaiter().GetResult()),
            ("启动技能 只采集可用动作页及键位所需字节", SkillTests.StartupSlotReads),
            ("启动技能 持续键位短读限频、页面诊断和恢复", () => HuntTests.StartupKeyRecoveryAsync().GetAwaiter().GetResult()),
            ("启动技能诊断写入和解码", () => SkillTests.StartupCatalogDiagnosticsAsync().GetAwaiter().GetResult()),
            ("启动技能绑定短读支持停止，恢复后只保留已核实键位", () => SkillTests.StartupBindingsRecoverFromPartialReadsAsync().GetAwaiter().GetResult()),
            ("启动技能绑定先发布已确认的键位并继续核对其他技能", () => SkillTests.StartupPublishesConfirmedKeysBeforeFullCatalogAsync().GetAwaiter().GetResult()),
            ("启动技能其他键位未读全仍匹配并放出猛禽一击", () => SkillTests.WorkerStartupMatchesRaptorWhenOtherBindingsAreIncompleteAsync().GetAwaiter().GetResult()),
            ("启动技能保留配置里的新旧技能条目", () => SkillTests.WorkerStartupPreservesConfiguredEntriesAsync().GetAwaiter().GetResult()),
            ("启动技能读取未完成时沿用配置并支持停止", () => SkillTests.WorkerStartupContinuesWithoutConfirmedCatalogAsync().GetAwaiter().GetResult()),
            ("技能设置界面刷新、排序、起手及重新打开", SkillSettingsFlow),
            ("猎人近战技能设置手动添加、排序、刷新键位和保存", HunterMeleeSkillSettingsFlow),
            ("状态技能页签、时机下拉、快捷栏刷新与保存", StatusSkillSettingsFlow),
            ("状态技能配置兼容旧账号并保留每条技能的光环与时机", StatusSkillSettingsCompatibility),
            ("状态技能按自身光环、时机、冷却与释放确认补放", () => HuntTests.StatusSkillRotationAsync().GetAwaiter().GetResult()),
            ("状态技能发键前复核同一会话、时机、光环和实际键位", () => HuntTests.StatusSkillDispatchAsync().GetAwaiter().GetResult()),
            ("状态技能优先匹配已绑定技能并区分实际光环编号", HuntTests.StatusSkillBinding),
            ("状态技能接入无目标挂机及独立技能轮转", () => HuntTests.StatusSkillEntryPointsAsync().GetAwaiter().GetResult()),
            ("卡点回归 状态技能个别等级未知仍能搜怪", () => HuntTests.StatusUnknownRankDoesNotBlockHuntAsync().GetAwaiter().GetResult()),
            ("挂机启动诊断 状态技能绑定短读记录技能动作页槽位及读数", () => HuntTests.StatusBindingDiagnosticNamesActionAsync().GetAwaiter().GetResult()),
            ("技能栏换页、实际组合键、类型和射程", SkillTests.BindingsAndRange),
            ("技能键位分段读取保留可用桶并确认实际绑定", SkillTests.BindingBucketsSurviveShortReads),
            ("技能键位表短读时核对快捷栏按钮和热键", InventoryTests.ReadsActionBarHotkeyDuringBindingShortRead),
            ("技能类别冷却、剩余时间、冻结与物品隔离", SkillTests.CooldownRules),
            ("技能顺序、同 ID 施放确认、公共冷却和换目标", () => SkillTests.RotationAsync().GetAwaiter().GetResult()),
            ("技能起手依次释放、冷却跳过和仅首个", () => SkillTests.OpeningAsync().GetAwaiter().GetResult()),
            ("技能读条中断、超时和让位", () => SkillTests.InterruptedCastAsync().GetAwaiter().GetResult()),
            ("远程普通技能持续补按直到读条或确认", () => SkillTests.RangedPriorityRetriesUntilConfirmationAsync().GetAwaiter().GetResult()),
            ("远程普通技能按满一百次或八秒后让位", () => SkillTests.RangedPriorityRetryLimitsAsync().GetAwaiter().GetResult()),
            ("远程普通技能仅在快照确认不可用后提前让位", () => SkillTests.RangedPriorityYieldsOnUnavailableAsync().GetAwaiter().GetResult()),
            ("远程首选技能诊断记录选技、首次发键、确认依据和换目标", () => SkillTests.RangedPriorityDiagnosticsAsync().GetAwaiter().GetResult()),
            ("远程非首选技能诊断逐技能记录和限频", () => SkillTests.RangedSecondaryDiagnosticsAsync().GetAwaiter().GetResult()),
            ("远程首选技能诊断记录发键前复核原因并限频", () => SkillTests.RangedPriorityInputBlockDiagnosticsAsync().GetAwaiter().GetResult()),
            ("远程首选技能诊断随快照合并冷却原因并隔离目标", () => SkillTests.RangedPriorityDiagnosticsFollowPublishedKeysAsync().GetAwaiter().GetResult()),
            ("远程普通技能补按调整保留起手和近战三次限制", () => SkillTests.OpeningAndMeleeRetryLimitsAsync().GetAwaiter().GetResult()),
            ("不同技能间隔支持取消、快照更新和发键前复核", () => SkillTests.SkillSwitchRechecksAfterWaitAsync().GetAwaiter().GetResult()),
            ("技能快照合并、临发校验、取消和会话隔离", () => SkillTests.ProviderAndGuardAsync().GetAwaiter().GetResult()),
            ("技能栏短读保留、换页失效和合法空值", () => SkillTests.CatalogSnapshotsAsync().GetAwaiter().GetResult()),
            ("技能簿单节点短读保留已校验技能并隔离角色", () => SkillTests.ShortSpellBookChainAsync().GetAwaiter().GetResult()),
            ("战斗学习 承压补采间隔和耗时", () => HuntTests.PressureSurveyTimingAsync().GetAwaiter().GetResult()),
            ("挂机锁定 GUID、接近、Roadhog 技能顺序和拾取", () => HuntTests.AcquireFightAndLootAsync().GetAwaiter().GetResult()),
            ("击杀统计 只累计确认死亡且不依赖拾取", () => HuntTests.CountsConfirmedKillsWithoutLootAsync().GetAwaiter().GetResult()),
            ("连续死亡 滚动半小时与角色隔离", HuntTests.RepeatedDeathStops),
            ("死亡统计 只累计本轮已核实的生死转换", () => HuntTests.CountsPlayerDeathsFromPublishedSnapshotsAsync().GetAwaiter().GetResult()),
            ("挂机范围打怪独立半径、越界放弃与转向复核", () => HuntTests.ApproachWithinBoundPathRadiusAsync().GetAwaiter().GetResult()),
            ("挂机死亡抢占、鬼魂跑尸、确认复活和返回", () => HuntTests.DeathAndGhostAsync().GetAwaiter().GetResult()),
            ("跑尸无路时短步脱困，重算尸体周边落脚点再复活", () => HuntTests.GhostReachesCorpseFromProjectedGoalAsync().GetAwaiter().GetResult()),
            ("多点打怪主循环跑尸、复活回程与恢复选怪", () => HuntTests.RecoveryRunsInHuntLoopAsync(HuntMode.Path).GetAwaiter().GetResult()),
            ("原地打怪主循环跑尸、复活回程与恢复选怪", () => HuntTests.RecoveryRunsInHuntLoopAsync(HuntMode.Stationary).GetAwaiter().GetResult()),
            ("自由打怪主循环跑尸并在复活处恢复选怪", () => HuntTests.RecoveryRunsInHuntLoopAsync(HuntMode.Free).GetAwaiter().GetResult()),
            ("鬼魂跨图等待尸体，同坐标不同高度走 A* 跑尸", () => HuntTests.CorpseRouteRespectsMapAndHeightAsync().GetAwaiter().GetResult()),
            ("流畅寻路 跑尸探照连续前进和复活抢占", HuntTests.SmoothCorpseApproach),
            ("通用寻路策略 跑尸逐步扩大落脚点和高度范围", HuntTests.CorpseSearchWidensToReachableGround),
            ("跑尸起点或尸体位置变化后重新规划", () => HuntTests.CorpseRouteReplansAfterTargetChangesAsync().GetAwaiter().GetResult()),
            ("灵魂医者 零耐久在释放前确认且留墓地", () => HuntTests.BrokenEquipmentUsesSpiritHealerInsteadOfRunningToCorpseAsync(broken: true).GetAwaiter().GetResult()),
            ("灵魂医者 装备未归零时沿用跑尸", () => HuntTests.BrokenEquipmentUsesSpiritHealerInsteadOfRunningToCorpseAsync(broken: false).GetAwaiter().GetResult()),
            ("灵魂医者 已释放时重新核对耐久并向医者寻路", () => HuntTests.BrokenEquipmentUsesSpiritHealerInsteadOfRunningToCorpseAsync(broken: true, alreadyGhost: true).GetAwaiter().GetResult()),
            ("灵魂医者 先核对耐久并转向未选中的医者", () => HuntTests.SpiritHealerWaitsForDurabilityAndFacesUnselectedHealerAsync().GetAwaiter().GetResult()),
            ("灵魂医者 第一次接受后等待第二次接受", () => HuntTests.SpiritHealerWaitsForSecondAcceptanceAsync().GetAwaiter().GetResult()),
            ("灵魂医者 F 打开后依次复核对话选项和复活确认窗", () => HuntTests.SpiritHealerVerifiesInteractionGossipAndPopupAsync().GetAwaiter().GetResult()),
            ("灵魂医者 从正式快照选择候选并核对交互目标", () => HuntTests.SpiritHealerSelectionUsesPublishedCandidatesAsync().GetAwaiter().GetResult()),
            ("安全复活 绕开四只精英并在尸体外围点击", () => HuntTests.SafeRevivalBypassesEliteCampAsync().GetAwaiter().GetResult()),
            ("安全复活 跑动中出现按钮立即停步点击", () => HuntTests.SafeRevivalStopsWhenButtonAppearsAsync().GetAwaiter().GetResult()),
            ("安全复活 外围路线受阻后尝试另一个落点", () => HuntTests.SafeRevivalTriesAnotherLandingAfterBlockedRouteAsync().GetAwaiter().GetResult()),
            ("安全复活 定位过程中按钮消失则取消点击", () => HuntTests.SafeRevivalRechecksVisibleButtonAsync().GetAwaiter().GetResult()),
            ("安全复活 点击前精英走进危险范围则取消点击", () => HuntTests.SafeRevivalRechecksApproachingEliteAsync().GetAwaiter().GetResult()),
            ("安全复活 没有安全落点则保持鬼魂", () => HuntTests.SafeRevivalWaitsWithoutSafeLandingAsync(missingMonsterData: false).GetAwaiter().GetResult()),
            ("安全复活 不完整的怪物空表不能确认安全", () => HuntTests.SafeRevivalWaitsWithoutSafeLandingAsync(missingMonsterData: true).GetAwaiter().GetResult()),
            ("安全复活 等待存活确认期间只点击一次", () => HuntTests.SafeRevivalWaitsForAliveWithoutClickingAgainAsync().GetAwaiter().GetResult()),
            ("安全复活 挡住近处有高差的主动普通怪", () => HuntTests.SafeRevivalProtectsAgainstOrdinaryAggroAsync().GetAwaiter().GetResult()),
            ("安全复活 使用首次已复核的威胁覆盖", () => HuntTests.SafeRevivalUsesVerifiedThreatCoverageAsync(previouslyObservedThreat: false).GetAwaiter().GetResult()),
            ("安全复活 威胁覆盖完整时识别已离开的精英", () => HuntTests.SafeRevivalUsesVerifiedThreatCoverageAsync(previouslyObservedThreat: true).GetAwaiter().GetResult()),
            ("复活弹窗快照短读、关闭及角色切换隔离", () => HuntTests.RecoveryUiSnapshotFaultsAsync().GetAwaiter().GetResult()),
            ("复活点击前复查角色、尸体、光标与弹窗位置", () => HuntTests.RecoveryClickChecksCurrentWorldAndUiAsync().GetAwaiter().GetResult()),
            ("复活点击取消及松键失败时释放输入", () => HuntTests.RecoveryClickReleasesInputAsync().GetAwaiter().GetResult()),
            ("挂机复活回程再次死亡且立即自动复活时回原中心", () => HuntTests.AutomaticRevivalRestartsFromFirstPointAsync().GetAwaiter().GetResult()),
            ("挂机在复活路线两个点之间再次死亡时重走首点", () => HuntTests.DeathBetweenWaypointsAsync().GetAwaiter().GetResult()),
            ("复活回程使用 A* 绕墙回中心", () => HuntTests.ReviveReturnUsesAStarForRouteAndHomeAsync().GetAwaiter().GetResult()),
            ("复活回程三千码沿一次规划走完全部航点", () => HuntTests.ReviveReturnWalksEntirePlannedRouteAsync().GetAwaiter().GetResult()),
            ("点对点 A* 走路跨过挂机单轮超时仍继续", () => HuntTests.PointTravelSurvivesStepDeadlineAsync(false).GetAwaiter().GetResult()),
            ("点对点 A* 走路跨过挂机单轮超时仍可主动停止", () => HuntTests.PointTravelSurvivesStepDeadlineAsync(true).GetAwaiter().GetResult()),
            ("挂机恢复 固定点 A* 到六分钟停止", () => HuntTests.PointTravelStopsAtSixMinutesAsync().GetAwaiter().GetResult()),
            ("挂机恢复 采集阻塞期间日志落盘与返回", () => HuntTests.PendingReadFileDiagnosticAsync().GetAwaiter().GetResult()),
            ("挂机恢复 轮次中断与取消", () => HuntTests.InterruptedStepDiagnosticAsync().GetAwaiter().GetResult()),
            ("挂机恢复 阻塞轮次完成前可定位", () => HuntTests.BlockedStepDiagnosticAsync().GetAwaiter().GetResult()),
            ("挂机恢复 会话快照超时、松键和原 Worker 续跑", () => HuntTests.HuntReadTimesOutAndRecoversAsync().GetAwaiter().GetResult()),
            ("自动登录 账号设置直接编辑角色名", AccountAutoLoginSettingCanBeSaved),
            ("自动登录 后台启动检查旧账号的设备绑定", () => RuntimeTests.WorkerStartChecksLegacyAccountBindingAsync().GetAwaiter().GetResult()),
            ("自动登录 断线确认和重连分步单击", () => GameAutoLoginTests.ReconnectAsync().GetAwaiter().GetResult()),
            ("自动登录 无角色名时只接续已在线角色", () => GameAutoLoginTests.LegacyAccountWithoutNameOnlyUsesOnlineCharacterAsync().GetAwaiter().GetResult()),
            ("定时计划 当前账号提供编辑入口", AccountDailyScheduleCanBeEdited),
            ("连续死亡 停止后定时计划不再登录或重启", () => DailyScheduleRunnerTests.DeathStopBlocksScheduleAsync().GetAwaiter().GetResult()),
            ("定时计划 按窗口与重启时间进退游戏", () => DailyScheduleRunnerTests.ScheduleRunsGameLifecycleAsync().GetAwaiter().GetResult()),
            ("定时计划 正常退出只使用游戏视口和按钮", GameAutoExitTests.ExitUsesGameViewport),
            ("定时计划 优先立即退出并等待进程确认", () => GameAutoExitTests.PrioritizesImmediateExitAndAwaitsProcessAsync().GetAwaiter().GetResult()),
            ("定时计划 取消退出等待不会重复点击", () => GameAutoExitTests.StopsWaitingWhenCancelledAsync().GetAwaiter().GetResult()),
            ("正式快照约束 周边玩家小退及选角等待", () => GameRecoveryTests.PlayerLogoutAsync().GetAwaiter().GetResult()),
            ("全局发呆 只重启后台不退出游戏或重新登录", () => GameRecoveryTests.StallReplacesWorkerWithoutGameExitAsync().GetAwaiter().GetResult()),
            ("账号动作 选怪战斗和飞行切换", () => HuntTests.ActivityChangesAsync().GetAwaiter().GetResult()),
            ("账号动作 状态计时与中英文显示", HuntTests.ActivityDisplay),
            ("通用恢复 bags", () => HuntTests.TestCommonRecoveryAsync("bags").GetAwaiter().GetResult()),
            ("通用恢复 map", () => HuntTests.TestCommonRecoveryAsync("map").GetAwaiter().GetResult()),
            ("通用恢复 character", () => HuntTests.TestCommonRecoveryAsync("character").GetAwaiter().GetResult()),
            ("通用恢复 spells", () => HuntTests.TestCommonRecoveryAsync("spells").GetAwaiter().GetResult()),
            ("通用恢复 lost_ack", () => HuntTests.TestCommonRecoveryAsync("lost_ack").GetAwaiter().GetResult()),
            ("通用恢复 switch", () => HuntTests.TestCommonRecoveryAsync("switch").GetAwaiter().GetResult()),
            ("通用恢复 cancel", () => HuntTests.TestCommonRecoveryAsync("cancel").GetAwaiter().GetResult()),
            ("通用恢复 defense", () => HuntTests.TestCommonRecoveryAsync("defense").GetAwaiter().GetResult()),
            ("通用恢复 combat", () => HuntTests.TestCommonRecoveryAsync("combat").GetAwaiter().GetResult()),
            ("通用恢复 trade", () => HuntTests.TestCommonRecoveryAsync("trade").GetAwaiter().GetResult()),
            ("通用恢复 passive", () => HuntTests.TestCommonRecoveryAsync("passive").GetAwaiter().GetResult()),
            ("通用恢复 unsafe", () => HuntTests.TestCommonRecoveryAsync("unsafe").GetAwaiter().GetResult()),
            ("通用恢复 chat", () => HuntTests.TestCommonRecoveryAsync("chat").GetAwaiter().GetResult()),
            ("通用恢复 unknown", () => HuntTests.TestCommonRecoveryAsync("unknown").GetAwaiter().GetResult()),
            ("通用恢复 多路同时阻塞", () => HuntTests.TestCommonRecoveryAsync("concurrent").GetAwaiter().GetResult()),
            ("通用恢复 可选开窗不触发", () => HuntTests.TestCommonRecoveryAsync("optional").GetAwaiter().GetResult()),
            ("通用恢复 按键超时升级", () => HuntTests.TestCommonRecoveryAsync("timeout").GetAwaiter().GetResult()),
            ("切角启动 持续读取异常限频刷新", () => HuntTests.StartupCacheRecoveryAsync().GetAwaiter().GetResult()),
            ("切角启动 按需读取背包不预扫物品", () => HuntTests.StartupBagRetryAsync().GetAwaiter().GetResult()),
            ("通用恢复 商人交互保护", () => HuntTests.MerchantRecoveryGuardAsync().GetAwaiter().GetResult()),
            ("公共等待 按原通道及分区复核后重载", () => HuntTests.CommonWaitReloadAsync().GetAwaiter().GetResult()),
            ("持续停滞 复核故障通道后仅重载一次", () => HuntTests.StaleReloadAsync().GetAwaiter().GetResult()),
            ("持续停滞 旧发布和正常等怪分开计时", () => HuntTests.HeldHuntReadsAsync().GetAwaiter().GetResult()),
            ("持续停滞 重载后等待新版本和独立故障", HuntTests.StaleAfterReload),
            ("持续停滞 重载只核验当前战斗施法乘机信息", HuntTests.ReloadSafetyFields),
            ("持续停滞 反复规划同一路点不能伪造进展", HuntTests.RouteProgress),
            ("持续停滞 小范围往返和正常行进", HuntTests.Oscillation),
            ("全局发呆 日志区分旧版与交易撤销重启", () => HuntTests.ReadStallDiagnosticsAsync().GetAwaiter().GetResult()),
            ("全局发呆 无进展分级处理与确认后复位", HuntTests.ProgressDeadlines),
            ("公共读取恢复 局部恢复后角色持续短读才重载", () => HuntTests.CharacterRecoveryAsync().GetAwaiter().GetResult()),
            ("公共读取恢复 首次怪物列表超时松键且不重载", () => HuntTests.BlockedSurveyWithoutReloadAsync().GetAwaiter().GetResult()),
            ("公共读取恢复 发键前持续无法核实同一目标", () => HuntTests.BlockedTargetWithoutReloadAsync().GetAwaiter().GetResult()),
            ("公共读取恢复 会话变化、交易待确认、取消与重复故障", () => HuntTests.BlockedReadGuardsAsync().GetAwaiter().GetResult()),
            ("全局发呆 正常等待和待确认交易不触发", HuntTests.ProgressWaits),
            ("全局发呆 原地等怪与主循环恢复交接", () => HuntTests.ProgressHuntLoopAsync().GetAwaiter().GetResult()),
            ("全局发呆 主循环卡死也可请求替换且手动停止优先", () => HuntTests.ProgressIndependentAsync().GetAwaiter().GetResult()),
            ("全局发呆 每个账号单独限制自动重启频率", HuntTests.WorkerRestartBudget),
            ("掉线恢复 启动游戏连续超时停止重试且只退出一次", () => GameRecoveryTests.StopsRepeatedDesktopTimeoutsAsync().GetAwaiter().GetResult()),
            ("掉线恢复 游戏状态和恢复顺序", () => GameRecoveryTests.RecoversOnlyConfirmedLossAsync().GetAwaiter().GetResult()),
            ("掉线恢复 退出超时只关闭一次并确认", () => GameRecoveryTests.RecoveryAltF4IsSentOnceAndAwaitsExitAsync().GetAwaiter().GetResult()),
            ("掉线恢复 只累计六分钟已确认的动作失败", GameRecoveryTests.RequiresSixMinutesOfConfirmedActionFailure),
            ("掉线恢复 后台只通过正式快照判断", GameRecoveryTests.RecoveryUsesPublishedState),
            ("掉线恢复 手动停止取消后续登录", () => GameRecoveryTests.StopCancelsRecoveryBeforeLoginAsync().GetAwaiter().GetResult()),
            ("掉线恢复 进程改变时复核且进程未退出超时", () => GameRecoveryTests.CloseWaitsForVerifiedProcessAndStopsOnTimeoutAsync().GetAwaiter().GetResult()),
            ("掉线恢复 短读或进程切换拦住关闭输入", () => GameRecoveryTests.HeldDesktopPublicationCannotAuthorizeCloseAsync().GetAwaiter().GetResult()),
            ("掉线恢复 只识别已核对断线提示", GameRecoveryTests.OnlyRecognizesTheKnownDisconnectCode),
            ("掉线恢复 短暂角色页后原角色恢复", () => GameRecoveryTests.BriefCharacterScreenDoesNotRestartWorkerAsync().GetAwaiter().GetResult()),
            ("掉线恢复 角色页须有两次独立发布", () => GameRecoveryTests.CharacterSelectionRequiresSeparatePublicationsAsync().GetAwaiter().GetResult()),
            ("掉线恢复 登录超时退避重试且退出不重放", () => GameRecoveryTests.RetriesLoginWithoutRepeatingExitAsync().GetAwaiter().GetResult()),
            ("卡点回归 退出发出前失败允许恢复重试", () => GameRecoveryTests.ExitFailureRespectsDispatchBoundaryAsync(false).GetAwaiter().GetResult()),
            ("卡点回归 退出已发出未确认时等待而不重发", () => GameRecoveryTests.ExitFailureRespectsDispatchBoundaryAsync(true).GetAwaiter().GetResult()),
            ("掉线恢复 手动停止取消退避中的登录重试", () => GameRecoveryTests.StopCancelsLoginBackoffAsync().GetAwaiter().GetResult()),
            ("掉线恢复 原任务无法停止时交给账号管理器", () => GameRecoveryTests.RequestsWorkerRestartWhenOldWorkCannotStopAsync().GetAwaiter().GetResult()),
            ("持续停滞 首次角色超时有界恢复且手停优先", () => HuntTests.LoginReadTimeoutAsync().GetAwaiter().GetResult()),
            ("持续停滞 首份世界持续失败先松键再交接", () => HuntTests.StartupWorldRecoveryAsync().GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 核销超时中断原格未变计时", () => MerchantSaleTests.BlockedRecheckBreaksUnchangedWindowAsync().GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 核销前关闭商人返程再核对", () => HuntTests.DeferredMerchantReturnAsync().GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 后续核对阻塞与迟到结果", () => MerchantSaleTests.RecheckBudgetAsync(true).GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 后续核对无存档也不丢交易", () => MerchantSaleTests.RecheckBudgetAsync(false).GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 搜怪沿用与安全复查", () => HuntTests.AutomationSurveyAsync().GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 首份背包名称合并", () => InventoryTests.FirstBagNamesAsync().GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 出售持续短读让出循环", () => MerchantSaleTests.AutomaticTradeYieldAsync(MerchantServices.Sale).GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 修理持续短读让出循环", () => MerchantSaleTests.AutomaticTradeYieldAsync(MerchantServices.Repair).GetAwaiter().GetResult()),
            ("读取对齐 挂机容错 补箭持续短读让出循环", () => MerchantSaleTests.AutomaticTradeYieldAsync(MerchantServices.Arrows).GetAwaiter().GetResult()),
            ("读取对齐 后台启动交易核对遇到角色首读超时", () => HuntTests.StartupTradeReadTimeoutAsync().GetAwaiter().GetResult()),
            ("读取对齐 换角色遇到交易记录读取失败时隔离旧快照", () => HuntTests.SessionJournalReadFailureAsync().GetAwaiter().GetResult()),
            ("读取对齐 首次周围对象超时经主循环交给后台", () => HuntTests.ColdWorldHandoffAsync().GetAwaiter().GetResult()),
            ("读取对齐 原生阻塞有界返回且丢弃迟到结果", () => HuntTests.LateNativeResultAsync().GetAwaiter().GetResult()),
            ("读取对齐 重启三次之后才重登", () => HuntTests.WorldRecoverySequenceAsync().GetAwaiter().GetResult()),
            ("读取对齐 进程替换保留拍卖且隔离账号", () => WorkerRecoveryTests.ThreeWorldReplacementsAsync().GetAwaiter().GetResult()),
            ("读取对齐 角色身份短读重连及取消", () => HuntTests.DmaReconnectAsync().GetAwaiter().GetResult()),
            ("读取对齐 保留蓝量不能授权宠物复活", () => HuntTests.RetainedManaCannotAuthorizeReviveAsync().GetAwaiter().GetResult()),
            ("读取对齐 旧镜头不触发鼠标重置或确认稳定", () => RouteExecutionTests.CachedCameraCannotConfirmTurnAsync().GetAwaiter().GetResult()),
            ("读取对齐 角色首读超时与失败保留版本", () => HuntTests.WorldReadBudgetAsync().GetAwaiter().GetResult()),
            ("读取对齐 首次周围对象不接受不完整遍历", () => HuntTests.RequireFirstWorldTraversalAsync().GetAwaiter().GetResult()),
            ("读取对齐 通道保护 弹药采样间隔内切换会话", () => HuntTests.AmmoSessionWithinSampleAsync().GetAwaiter().GetResult()),
            ("读取对齐 通道保护 整备触发不依赖箭袋", () => HuntTests.MaintenanceCheckScopeAsync().GetAwaiter().GetResult()),
            ("读取对齐 通道保护 整备只复核本次需要的库存", () => HuntTests.VerifyMaintenanceScopeAsync().GetAwaiter().GetResult()),
            ("读取对齐 通道保护 整备整次短读记录缺失项", () => HuntTests.MaintenanceReadIssueAsync().GetAwaiter().GetResult()),
            ("读取对齐 通道保护 未退场采集与设备等待分开计时", () => HuntTests.PendingChannelBudgetAsync().GetAwaiter().GetResult()),
            ("读取对齐 通道保护 整备耐久字段成组发布", () => InventoryTests.SupplyFieldPairAsync().GetAwaiter().GetResult()),
            ("读取对齐 确认阻塞 飞行交互后按调用者期限退出", () => HuntTests.BlockedTaxiFeedbackAsync().GetAwaiter().GetResult()),
            ("读取对齐 确认阻塞 出售超时后保留交易继续核对", () => MerchantSaleTests.BlockedSaleFeedbackAsync().GetAwaiter().GetResult()),
            ("读取对齐 取消阻塞 营地扫描清理分区", () => CampNpcScanTests.CancelBlockedScanAsync().GetAwaiter().GetResult()),
            ("读取对齐 取消阻塞 维护状态", () => HuntTests.BlockedObservationAsync("status").GetAwaiter().GetResult()),
            ("读取对齐 取消阻塞 复活威胁检查", () => HuntTests.BlockedObservationAsync("revival").GetAwaiter().GetResult()),
            ("读取对齐 取消阻塞 选怪镜头", () => HuntTests.BlockedObservationAsync("pose").GetAwaiter().GetResult()),
            ("读取对齐 取消阻塞 飞行重试前核实", () => HuntTests.BlockedObservationAsync("taxi").GetAwaiter().GetResult()),
            ("读取对齐 取消阻塞 角色余额", () => HuntTests.BlockedObservationAsync("wallet").GetAwaiter().GetResult()),
            ("读取对齐 取消阻塞 商人翻页", () => MerchantSaleTests.BlockedMerchantPageAsync().GetAwaiter().GetResult()),
            ("读取对齐 取消阻塞 炉石冷却", () => MerchantSaleTests.BlockedHearthstoneCheckAsync().GetAwaiter().GetResult()),
            ("读取对齐 单次状态采集遵守本轮预算并丢弃迟到结果", () => HuntTests.SingleObservationBudgetAsync().GetAwaiter().GetResult()),
            ("掉线恢复 后台 IPC 失联只重启当前账号且尊重手动停止", () => WorkerRecoveryTests.ReplacesUnresponsiveWorkerAsync().GetAwaiter().GetResult()),
            ("掉线恢复 已报告卡死由管理器接管且可取消后续启动", () => WorkerRecoveryTests.WorkerRequestReplacesProcessAndStopCancelsNextReplacementAsync().GetAwaiter().GetResult()),
            ("掉线恢复 游戏身份或角色页变化后回到登录判断", () => GameRecoveryTests.ChangedGameReturnsToLoginWithoutClosingAsync().GetAwaiter().GetResult()),
            ("掉线恢复 技能未获设备确认时不累计", () => HuntTests.StallSpellFeedbackRequiresDeviceAcknowledgementAsync().GetAwaiter().GetResult()),
            ("自动登录 选角点击复核角色、会话和光标落点", GameAutoLoginTests.SelectionUsesGameCursor),
            ("自动登录 战网快捷键松键、鼠标归零和点击前复核", () => GameAutoLoginTests.LauncherInputAsync().GetAwaiter().GetResult()),
            ("自动登录 按进程身份启动战网和游戏", GameAutoLoginTests.ProcessLogin),
            ("自动登录 从桌面到确认指定角色且每步仅提交一次", () => GameAutoLoginTests.StartsThroughLauncherAndConfirmsCharacterAsync().GetAwaiter().GetResult()),
            ("自动登录 接续已打开游戏并核对进场角色", () => GameAutoLoginTests.ResumesExistingScreenAndRejectsWrongCharacterAsync().GetAwaiter().GetResult()),
            ("自动登录 界面变化时复核及取消", () => GameAutoLoginTests.RechecksChangedTargetAndRespectsCancellationAsync().GetAwaiter().GetResult()),
            ("DMA 短读诊断保留现场并按通道记录", () => HuntTests.SnapshotReadDiagnosticIdentifiesShortReadAsync().GetAwaiter().GetResult()),
            ("挂机启动诊断 定位首份状态技能快照并记录进入选怪", () => HuntTests.StartupDiagnosticsLocateStatusWaitAsync().GetAwaiter().GetResult()),
            ("挂机启动诊断 记录打怪点地图不符并限制重复日志", () => HuntTests.StartupDiagnosticsThrottleRouteWaitAsync().GetAwaiter().GetResult()),
            ("挂机启动诊断 区分正常原地等怪和等待快照时主动关闭", () => HuntTests.StartupDiagnosticsRecordStopAndIdleAsync().GetAwaiter().GetResult()),
            ("挂机恢复 战斗快照超时后恢复同一目标", () => HuntTests.CombatSnapshotTimeoutKeepsWorkerAsync().GetAwaiter().GetResult()),
            ("挂机恢复 行走中快照丢失释放 W 和右键", () => HuntTests.MovementReleasesOnLostSnapshotAsync().GetAwaiter().GetResult()),
            ("挂机恢复 松键失败阻止输入再恢复", () => HuntTests.FailedInputReleaseDefersHuntAsync().GetAwaiter().GetResult()),
            ("挂机恢复 跨图重建原地中心", () => HuntTests.HuntRebuildsHomeOnMapChangeAsync().GetAwaiter().GetResult()),
            ("挂机恢复 商人开关窗限次并恢复", () => HuntTests.MaintenanceWindowRetriesAreBoundedAsync().GetAwaiter().GetResult()),
            ("恢复续跑 商人关窗三次失败后自动重试", () => HuntTests.MaintenanceRecoversMerchantCloseAsync("automatic").GetAwaiter().GetResult()),
            ("恢复续跑 商人手动关窗后立即返程", () => HuntTests.MaintenanceRecoversMerchantCloseAsync("manual").GetAwaiter().GetResult()),
            ("恢复续跑 商人关窗冷却不关闭其它弹窗", () => HuntTests.MaintenanceRecoversMerchantCloseAsync("popup").GetAwaiter().GetResult()),
            ("恢复续跑 商人持续关不掉时释放输入并等待重试", () => HuntTests.MaintenanceRecoversMerchantCloseAsync("persistent").GetAwaiter().GetResult()),
            ("挂机恢复 整备中断后库存可用则返程", () => HuntTests.MaintenanceReturnsAfterPartialServiceAsync().GetAwaiter().GetResult()),
            ("挂机整备短读 修理不可用且低耐久时停止打猎", () => HuntTests.MaintenanceDefersUnreadableMerchantServicesAsync(false).GetAwaiter().GetResult()),
            ("挂机整备短读 断箭时仍关窗返程", () => HuntTests.MaintenanceDefersUnreadableMerchantServicesAsync(true).GetAwaiter().GetResult()),
            ("挂机恢复 商人点击松键失败释放输入", () => MerchantSaleTests.RecoversFailedMouseUpAsync().GetAwaiter().GetResult()),
            ("复活回程先短步脱困并有界跳过不可达点", () => HuntTests.ReviveReturnRecoversOrSkipsBlockedWaypointAsync().GetAwaiter().GetResult()),
            ("挂机多点顺序、卡怪排除和角色隔离", () => HuntTests.PatrolAndStalledTargetAsync().GetAwaiter().GetResult()),
            ("挂机多点用 A* 航点，途中不主动打怪", () => HuntTests.PatrolUsesPlannedWaypointsAsync().GetAwaiter().GetResult()),
            ("挂机空闲和战后回原位沿 A* 航点行走", () => HuntTests.ReturnHomeUsesPlannedWaypointsAsync().GetAwaiter().GetResult()),
            ("挂机巡逻卡点与商人无路时继续下一步", () => HuntTests.HuntingContinuesAfterBlockedPatrolAndMerchantAsync().GetAwaiter().GetResult()),
            ("挂机快照部分合并、失败保持、会话切换和输入屏障", () => HuntTests.SnapshotFaultsAsync().GetAwaiter().GetResult()),
            ("挂机选敌键位、复活弹窗点击与失效保护", () => HuntTests.ActionAdapterAsync().GetAwaiter().GetResult()),
            ("挂机鬼魂和尸体特征码、坐标与错版本校验", HuntTests.CorpseSignatureAndCoordinates),
            ("挂机复活弹窗读取活动列表与按钮文字", HuntTests.CorpsePopupMemory),
            ("拾取恢复 等待尸体与掉落标志两秒并记录原因", () => HuntTests.DelayedCorpseAsync().GetAwaiter().GetResult()),
            ("拾取恢复 连续快照中断暂停计时且不重发", () => HuntTests.LootSnapshotRecoveryAsync().GetAwaiter().GetResult()),
            ("挂机同尸体拾取与剥皮回合", () => HuntTests.LootAndSkinSameCorpseAsync().GetAwaiter().GetResult()),
            ("拾取剥皮 地图射线与地面绕行", () => HuntTests.LootRouteAroundObstruction()),
            ("流畅打怪 重算后地面失效或观察超时松键", () => SmoothExecutionTests.PursuitSwitchAsync().GetAwaiter().GetResult()),
            ("流畅打怪 追击预测与过期保护", SmoothMovingObstacleTests.PursuitPrediction),
            ("流畅打怪 锁定追击横移两次进入射程", () => HuntTests.LockedTargetTracksWhileWalkingAsync(true).GetAwaiter().GetResult()),
            ("流畅打怪 锁定目标失效或出现障碍立即停步", () => HuntTests.LockedTargetStopsOnUnsafeUpdateAsync(true).GetAwaiter().GetResult()),
            ("流畅打怪 目标横移持续按住 W", () => HuntTests.FreeHuntUpdatesWalkAimWhileKeepingForwardAsync(true).GetAwaiter().GetResult()),
            ("流畅打怪 绕路切回直线继承地面并持续按 W", () => HuntTests.SmoothApproachContinuityAsync(false).GetAwaiter().GetResult()),
            ("流畅打怪 智能选怪 新目标接管路线不松 W", () => HuntTests.SmoothApproachContinuityAsync(true).GetAwaiter().GetResult()),
            ("流畅打怪 智能选怪 换怪缺失地面立即停车", () => HuntTests.SmoothApproachContinuityAsync(true, true).GetAwaiter().GetResult()),
            ("流畅寻路 智能选怪 转向成本", () => HuntTests.SmoothSmartTurnCostAsync().GetAwaiter().GetResult()),
            ("流畅寻路 智能选怪 短时间回切", () => HuntTests.SmoothSmartReturnAsync().GetAwaiter().GetResult()),
            ("流畅寻路 智能选怪 立即可打优先", () => HuntTests.SmoothSmartImmediateAsync().GetAwaiter().GetResult()),
            ("流畅找怪 宽地起步和直追吸附限制", () => SmoothPursuitTurnTests.RollingStartAsync().GetAwaiter().GetResult()),
            ("流畅找怪 大角度分批转向", () => SmoothPursuitTurnTests.LargeTurnAsync().GetAwaiter().GetResult()),
            ("紧急转向 撤离安全起步和威胁复查", () => SmoothPursuitTurnTests.EscapeAsync().GetAwaiter().GetResult()),
            ("紧急转向 镜头反馈和松键", () => SmoothPursuitTurnTests.EscapeFeedbackAsync().GetAwaiter().GetResult()),
            ("紧急转向 战斗和普通转向对照", () => RouteExecutionTests.FastCombatTurnAsync().GetAwaiter().GetResult()),
            ("挂机转向补读 连续超时原地等角度", () => RouteExecutionTests.ConfirmDelayedTurnAsync().GetAwaiter().GetResult()),
            ("挂机转向补读 始终按住右键时行进微调反馈延迟", () => RouteExecutionTests.HeldSteeringRetryAsync().GetAwaiter().GetResult()),
            ("挂机转向补读 走路和微调保留原路线", () => RouteExecutionTests.PauseForCameraAsync(false).GetAwaiter().GetResult()),
            ("挂机转向补读 取消危险换图和持续异常", () => RouteExecutionTests.PauseForCameraAsync(true).GetAwaiter().GetResult()),
            ("挂机转向补读 拖动期间危险及时打断", () => RouteExecutionTests.InterruptDragAsync().GetAwaiter().GetResult()),
            ("挂机转向补读 快转不重复拖动", () => RouteExecutionTests.PauseQuickTurnAsync().GetAwaiter().GetResult()),
            ("挂机转向补读 后半段按实测角度修正", () => RouteExecutionTests.CorrectSecondTurnAsync().GetAwaiter().GetResult()),
            ("怪物快速朝向 原地跟踪与跨零复核", () => MonsterTurnTests.FacingAsync().GetAwaiter().GetResult()),
            ("怪物快速朝向 追击起步与动态更新", () => MonsterTurnTests.ChaseAsync().GetAwaiter().GetResult()),
            ("怪物快速朝向 异常反馈和普通路线隔离", () => MonsterTurnTests.SafetyAsync().GetAwaiter().GetResult()),
            ("紧急转向 按住右键、取消和不同灵敏度", () => RouteExecutionTests.FastTurnInputAsync().GetAwaiter().GetResult()),
            ("流畅找怪 坡顶预瞄和切弯余量", SmoothPursuitTurnTests.GroundPreview),
            ("流畅寻路 找怪合并短拐点并校验落点", SmoothLocalApproachTests.Widen),
            ("流畅寻路 找怪合并保留保护与障碍", SmoothLocalApproachTests.Protected),
            ("流畅找怪 反馈失效危险换路和窄地保护", () => SmoothPursuitTurnTests.SafetyAsync().GetAwaiter().GetResult()),
            ("流畅打怪 中键前进中进入战斗", () => HuntTests.LockedTargetCastsThroughMovementSessionAsync(false, true, true, middle: true).GetAwaiter().GetResult()),
            ("流畅打怪 追击中进战与发键顺序", () => HuntTests.LockedTargetCastsThroughMovementSessionAsync(true, true, true).GetAwaiter().GetResult()),
            ("流畅打怪 拾取地图绕行保留视线", () => HuntTests.LootRouteAroundObstruction(true)),
            ("流畅打怪 拾取直走受阻切换绕行与三米停步", () => HuntTests.FreeLootApproachesWithinThreeMetersAsync(true).GetAwaiter().GetResult()),
            ("流畅打怪 探索遇怪中止与战后续扫", () => HuntTests.FreeHuntExplorationAsync(true).GetAwaiter().GetResult()),
            ("流畅打怪 锁定怪物移动后重算并保留起手距离", () => HuntTests.FreeHuntContinuousApproachAsync(true, true).GetAwaiter().GetResult()),
            ("流畅打怪 锁定静止怪投影终点与实际攻击距离", () => HuntTests.FreeHuntContinuousApproachAsync(false, true).GetAwaiter().GetResult()),
            ("拾取剥皮 隔墙三码内外绕行并复核射线", () => HuntTests.LootBehindWallAsync().GetAwaiter().GetResult()),
            ("拾取剥皮三米边界允许交互", () => HuntTests.LootAndSkinAtThreeMetersAsync().GetAwaiter().GetResult()),
            ("拾取剥皮三米边界前往尸体旁并保留待拾取尸体", () => HuntTests.FreeLootApproachesWithinThreeMetersAsync().GetAwaiter().GetResult()),
            ("拾取剥皮三米边界发键前复核实际距离", () => HuntTests.LootInputChecksThreeDimensionalDistanceAsync().GetAwaiter().GetResult()),
            ("拾取 剥皮重试 反击切换尸体", () => HuntTests.SkinRetryAsync(true).GetAwaiter().GetResult()),
            ("拾取 剥皮重试 无反馈限一次", () => HuntTests.SkinRetryAsync(false).GetAwaiter().GetResult()),
            ("拾取 剥皮重试 迟到窗口不重发", () => HuntTests.SkinRetryAsync(false, lateWindow: true).GetAwaiter().GetResult()),
            ("拾取 反击后重排未发键尸体", () => HuntTests.LootResumeDefenseAsync(false).GetAwaiter().GetResult()),
            ("拾取 反击后不重复发键", () => HuntTests.LootResumeDefenseAsync(true).GetAwaiter().GetResult()),
            ("拾取 刚击杀的怪仍在攻击者列表时先捡尸", () => HuntTests.LootAfterStaleAttackerAsync(false).GetAwaiter().GetResult()),
            ("拾取 刚击杀的怪与真正攻击者并存时先防御", () => HuntTests.LootAfterStaleAttackerAsync(true).GetAwaiter().GetResult()),
            ("拾取 折返途中超出50码立即放弃", () => HuntTests.LootDistanceLimitAsync(50, leaveRange: true).GetAwaiter().GetResult()),
            ("拾取 折返正好50码允许接近", () => HuntTests.LootDistanceLimitAsync(50).GetAwaiter().GetResult()),
            ("拾取 折返超过50码直接跳过", () => HuntTests.LootDistanceLimitAsync(50.01m).GetAwaiter().GetResult()),
            ("拾取 单次规划限时", () => HuntTests.LootBlockedTwiceAsync(slow: true).GetAwaiter().GetResult()),
            ("拾取 主动取消穿透规划", () => HuntTests.LootBlockedTwiceAsync(stop: true).GetAwaiter().GetResult()),
            ("拾取 位置改变重新规划", () => HuntTests.LootBlockedTwiceAsync(relocated: true).GetAwaiter().GetResult()),
            ("拾取 连续两次无路跳过", () => HuntTests.LootBlockedTwiceAsync().GetAwaiter().GetResult()),
            ("拾取 可直达优先于隔墙", () => HuntTests.LootVisibleFirstAsync().GetAwaiter().GetResult()),
            ("拾取顺序 后击杀的近尸体先拾取剥皮", () => HuntTests.HuntsLootNearestCorpseFirstAsync(false).GetAwaiter().GetResult()),
            ("拾取顺序 每次处理完按新位置重算", () => HuntTests.HuntsLootReordersAtNewPositionAsync().GetAwaiter().GetResult()),
            ("拾取顺序 最近尸体只需剥皮也优先", () => HuntTests.HuntsLootNearestCorpseFirstAsync(true).GetAwaiter().GetResult()),
            ("防守切换后的原怪 三具尸体按距离拾取", () => HuntTests.HuntsLootAfterDefenseInterruptsTargetLossAsync(enableLoot: true, originalDead: true).GetAwaiter().GetResult()),
            ("防守切换后的原怪 未确认死亡不计数或拾取", () => HuntTests.HuntsLootAfterDefenseInterruptsTargetLossAsync(enableLoot: true, originalDead: false).GetAwaiter().GetResult()),
            ("防守切换后的原怪 关闭拾取仍统计已确认死亡", () => HuntTests.HuntsLootAfterDefenseInterruptsTargetLossAsync(enableLoot: false, originalDead: true).GetAwaiter().GetResult()),
            ("拾取开窗时限 发键后等开窗最多 2 秒，剥皮忙碌等待 10 秒", () => HuntTests.LootAndSkinTimeoutsAsync().GetAwaiter().GetResult()),
            ("拾取开窗时限 到期时取消快照等待并继续选怪", () => HuntTests.LootOpenDeadlineCancelsSnapshotWaitAsync().GetAwaiter().GetResult()),
            ("拾取仅剩已达持有上限物品时短按 W", () => HuntTests.LootPossessionLimitAsync().GetAwaiter().GetResult()),
            ("拾取无需 Esc 窗口持续打开到时限后继续选怪", () => HuntTests.LootWindowDeadlineContinuesHuntingAsync().GetAwaiter().GetResult()),
            ("拾取无需 Esc 等到窗口自然关闭才确认", () => HuntTests.LootWindowNaturalCloseConfirmsLootAsync().GetAwaiter().GetResult()),
            ("挂机拾取分区、读失败与交互拦截", () => HuntTests.LootSnapshotAndDispatchAsync().GetAwaiter().GetResult()),
            ("拾取底层按需读取来源和物品槽", HuntTests.LootWindowReadScope),
            ("挂机拾取窗口与剥皮字段特征码", HuntTests.LootSignatures),
            ("挂机技能确认前按节拍有限重试同一技能", () => HuntTests.SkillRetryUsesOriginalAttemptAsync().GetAwaiter().GetResult()),
            ("WOWwow 全业务读取只消费注册的类型化快照", HuntTests.TypedSnapshotBoundary),
            ("WOWwow 正式快照约束 业务判断接口禁止原始采集", HuntTests.DecisionsRequirePublishedSnapshots),
            ("WOWwow 正式快照约束 采集器不持有业务状态或决策", HuntTests.CollectorsDoNotOwnBusinessDecisions),
            ("WOWwow 正式快照约束 模块消失清除旧会话发布", () => HuntTests.ModuleLossInvalidatesPublicationsAsync().GetAwaiter().GetResult()),
            ("WOWwow 正式快照约束 拒绝的采集不改变防守或冷却", () => HuntTests.RejectedObservationDoesNotChangeDefenseOrCooldownAsync().GetAwaiter().GetResult()),
            ("WOWwow 正式快照约束 发键判断使用合并后的角色快照", () => HuntTests.InputPredicateReceivesPublishedWorldAsync().GetAwaiter().GetResult()),
            ("WOWwow 正式快照约束 投掷补放复核只见同目标发布且不能越过键位核验", () => SkillTests.ThrowVetoUsesPublicationAsync().GetAwaiter().GetResult()),
            ("WOWwow 正式快照约束 选角滚动进度只随正式快照前进", () => GameAutoLoginTests.CharacterListProgressRequiresPublishedWindowAsync().GetAwaiter().GetResult()),
            ("角色、坐标和复活窗口快照校验会话及完整性", () => HuntTests.StableSnapshotScopeAndAtomicChannelsAsync().GetAwaiter().GetResult()),
            ("选怪发键日志 分开记录复核拦截和键鼠盒回执", () => HuntTests.SelectionInputDiagnosticsAsync().GetAwaiter().GetResult()),
            ("范围打怪第二点清包复活和越界锁定", () => HuntTests.AreaResumeAsync().GetAwaiter().GetResult()),
            ("范围打怪按当前点过滤并循环", () => HuntTests.AreaLoopAsync().GetAwaiter().GetResult()),
            ("自由打怪等级区间边界、非对称区间与升级", () => HuntTests.FreeHuntLevelRangeAsync().GetAwaiter().GetResult()),
            ("旧怪物名称限制不再筛选挂机目标", () => HuntTests.LegacyTargetNamesDoNotRestrictHuntingAsync().GetAwaiter().GetResult()),
            ("自由打怪危险怪半径边界，先过滤再算路", () => HuntTests.FreeHuntDangerRadiusFiltersBeforeNavigationAsync().GetAwaiter().GetResult()),
            ("躲怪距离 自定义危险半径、高差和等级差用于发攻击键前复核", () => HuntTests.CustomDangerSettingsRecheckAttackAsync().GetAwaiter().GetResult()),
            ("躲怪距离 玩家位置发布与合并", () => HuntTests.PlayerPositionsAsync().GetAwaiter().GetResult()),
            ("盗贼 潜行启动和反击前现身", () => HuntTests.RogueRevealBeforeAttackAsync().GetAwaiter().GetResult()),
            ("躲怪距离 潜行键只在启动读取", () => HuntTests.StartupStealthAsync().GetAwaiter().GetResult()),
            ("躲怪距离 盗贼隐身", () => HuntTests.StealthPatrolAsync().GetAwaiter().GetResult()),
            ("躲怪距离 避免抢怪", () => HuntTests.AvoidCompetitionAsync().GetAwaiter().GetResult()),
            ("躲怪距离 自定义抱团水平距离和高差", () => HuntTests.CustomGroupSettingsFilterTargetsAsync().GetAwaiter().GetResult()),
            ("躲怪距离 自定义低等级主动怪先清半径", () => HuntTests.CustomLowAggressorRadiusAsync().GetAwaiter().GetResult()),
            ("躲怪距离 自定义圈大小、高差、分类及实际地面寻路", HuntTests.CustomAvoidanceVolumesMatchGroundNavigation),
            ("躲怪距离 复活落点和发键复核使用自定义半径", () => HuntTests.SafeRevivalUsesCustomDistancesAsync().GetAwaiter().GetResult()),
            ("躲怪距离 账号设置修改、保存和方案回显", AccountMonsterAvoidanceCanBeEdited),
            ("躲怪示意图 四张卡片可打开并显示当前输入", AccountMonsterAvoidanceDiagramsShowCurrentValues),
            ("自由打怪危险怪半径 高等级被动怪与高两级以内主动怪不触发", () => HuntTests.FreeHuntDangerRadiusIgnoresMonstersBelowThresholdAsync().GetAwaiter().GetResult()),
            ("自由打怪危险怪半径在发选怪键前复核", () => HuntTests.FreeHuntDangerRadiusRevalidatesSelectionAsync(false).GetAwaiter().GetResult()),
            ("自由打怪危险怪半径在确认锁定时复核", () => HuntTests.FreeHuntDangerRadiusRevalidatesSelectionAsync(true).GetAwaiter().GetResult()),
            ("自由打怪危险怪半径内撤离优先于防守", () => HuntTests.FreeHuntDangerPreemptsDefenseAsync().GetAwaiter().GetResult()),
            ("卡怪排除期间反击角色的攻击者", () => HuntTests.ExcludedMonsterCanBeFoughtInDefenseAsync(HuntMode.Free, alreadySelected: false).GetAwaiter().GetResult()),
            ("卡怪排除期间反击已经锁定的攻击者", () => HuntTests.ExcludedMonsterCanBeFoughtInDefenseAsync(HuntMode.Free, alreadySelected: true).GetAwaiter().GetResult()),
            ("卡怪排除期间反击宝宝的攻击者", () => HuntTests.ExcludedMonsterCanBeFoughtInDefenseAsync(HuntMode.Free, alreadySelected: false, attacksPet: true).GetAwaiter().GetResult()),
            ("卡怪排除期间定点打怪仍自卫", () => HuntTests.ExcludedMonsterCanBeFoughtInDefenseAsync(HuntMode.Stationary, alreadySelected: false).GetAwaiter().GetResult()),
            ("卡怪排除期间多点打怪仍自卫", () => HuntTests.ExcludedMonsterCanBeFoughtInDefenseAsync(HuntMode.Path, alreadySelected: false).GetAwaiter().GetResult()),
            ("卡怪排除期间遇袭抢占普通交战", () => HuntTests.ExcludedAttackerInterruptsOrdinaryCombatAsync(duringApproach: false).GetAwaiter().GetResult()),
            ("卡怪排除期间遇袭中止接近已锁定的普通目标", () => HuntTests.ExcludedAttackerInterruptsOrdinaryCombatAsync(duringApproach: true).GetAwaiter().GetResult()),
            ("卡怪排除期间遇袭打断召唤等待", () => HuntTests.ExcludedAttackerInterruptsPetWaitAsync().GetAwaiter().GetResult()),
            ("抢怪关闭时归属变更立即换怪", () => HuntTests.LostClaimSwitchesTargetAsync().GetAwaiter().GetResult()),
            ("反击停滞换目标后可重接仍在攻击的原目标", () => HuntTests.StalledDefenseCanReturnToOnlyAttackerAsync().GetAwaiter().GetResult()),
            ("自由打怪危险怪半径过滤去起点途中的候选", () => HuntTests.FreeHuntDangerRadiusKeepsMovingAsync(true).GetAwaiter().GetResult()),
            ("自由打怪危险怪半径过滤探索途中的候选", () => HuntTests.FreeHuntDangerRadiusKeepsMovingAsync(false).GetAwaiter().GetResult()),
            ("开打复核 猎人普攻前先清", () => HuntTests.HunterOpeningRecheckAsync(false, false).GetAwaiter().GetResult()),
            ("开打复核 猎人普攻前转自卫", () => HuntTests.HunterOpeningRecheckAsync(true, false).GetAwaiter().GetResult()),
            ("开打复核 猎人快照缺失和恢复", () => HuntTests.HunterOpeningRecheckAsync(false, true).GetAwaiter().GetResult()),
            ("开打复核 接近途中抱团", () => HuntTests.OpeningRecheckAsync(true, true).GetAwaiter().GetResult()),
            ("开打复核 接近途中先清", () => HuntTests.OpeningRecheckAsync(false, true).GetAwaiter().GetResult()),
            ("开打复核 出手前抱团", () => HuntTests.OpeningRecheckAsync(true, false).GetAwaiter().GetResult()),
            ("开打复核 出手前先清", () => HuntTests.OpeningRecheckAsync(false, false).GetAwaiter().GetResult()),
            ("开打复核 关闭抱团", () => HuntTests.OpeningRecheckAsync(true, false, false).GetAwaiter().GetResult()),
            ("开打复核 关闭先清", () => HuntTests.OpeningRecheckAsync(false, false, false).GetAwaiter().GetResult()),
            ("自由打怪主动怪先清 同级", () => HuntTests.FreeHuntClearsLowAggressorAsync(18, true, true, 20).GetAwaiter().GetResult()),
            ("自由打怪主动怪先清 高两级", () => HuntTests.FreeHuntClearsLowAggressorAsync(18, true, true, 22).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 圈内优先攻击", () => HuntTests.FreeHuntClearsLowAggressorAsync(18, true, true).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 恰好 20 米也先清", () => HuntTests.FreeHuntClearsLowAggressorAsync(20, true, true).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 圈外仍攻击原目标", () => HuntTests.FreeHuntClearsLowAggressorAsync(20.1m, true, false).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 被动怪无需抢先打", () => HuntTests.FreeHuntClearsLowAggressorAsync(18, false, false).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 无合格目标时不选", () => HuntTests.FreeHuntDoesNotSeekIsolatedLowAggressorAsync().GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 清完恢复原目标", () => HuntTests.FreeHuntReconsidersOriginalAfterLowAggressorAsync(true).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 原目标消失后重新选择", () => HuntTests.FreeHuntReconsidersOriginalAfterLowAggressorAsync(false).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 发选怪键前复核", () => HuntTests.FreeHuntRechecksLateLowAggressorAsync(false).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 确认锁定时复核", () => HuntTests.FreeHuntRechecksLateLowAggressorAsync(true).GetAwaiter().GetResult()),
            ("自由打怪低级主动怪 不可达时选安全备选", () => HuntTests.FreeHuntUsesSafeAlternativeWhenLowAggressorIsUnreachableAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 10 码严格边界", () => HuntTests.AggressiveGroupDistanceBoundaryAsync().GetAwaiter().GetResult()),
            ("精英避障 单只、分类、40 码边界及不同楼层", HuntTests.EliteObstacleBoundaries),
            ("精英避障 当前版本分类特征码、覆盖分支和未知值", HuntTests.EliteRankRequiresVerifiedInstructions),
            ("精英避障 四只重叠时 A* 逐段避开所有 40 码圈", HuntTests.EliteCampDetoursOnGroundMesh),
            ("精英避障 已锁目标不动时前方堵路仍重算", () => HuntTests.DangerReplansRemainingChaseAsync(false).GetAwaiter().GetResult()),
            ("精英避障 自由与路径挂机跳过圈内目标", () => HuntTests.DangerSkipsUnsafeTargetsAsync(false).GetAwaiter().GetResult()),
            ("精英避障 分类短读保留且消失解除", () => HuntTests.EliteRankSurvivesPartialSnapshotAsync().GetAwaiter().GetResult()),
            ("精英避障 整备去程沿地形必经路线通过精英圈", () => HuntTests.MaintenanceUsesMandatoryRouteThroughEliteCircleAsync().GetAwaiter().GetResult()),
            ("精英避障 角色或宝宝遭攻击时撤离后恢复原路线", () => HuntTests.DangerDefenseResumesSafeTravelAsync(false).GetAwaiter().GetResult()),
            ("精英避障 单怪、双怪、墙体和包围撤离", () => HuntTests.DangerExitDirectionsAsync().GetAwaiter().GetResult()),
            ("Rogue Backstab position and input recheck", () => RogueSequenceGuardTests.BackstabAsync().GetAwaiter().GetResult()),
            ("FlightReplay three recorded health sequences", HuntTests.FlightSeries),
            ("FlightReplay duel 10-29", () => HuntTests.DuelReplay(0)),
            ("FlightReplay duel 10-30", () => HuntTests.DuelReplay(1)),
            ("FlightReplay duel 10-32", () => HuntTests.DuelReplay(2)),
            ("FlightReplay dynamic predictions", HuntTests.FlightPrediction),
            ("FlightReplay fan safety and learned preference", HuntTests.FlightFanChecks),
            ("FlightReplay steer to new destination mid-run", () => HuntTests.FlightContinuity(redirect:true).GetAwaiter().GetResult()),
            ("FlightReplay probe during pending plan", () => HuntTests.FlightContinuity(true).GetAwaiter().GetResult()),
            ("FlightReplay continuous 96 yard extension", () => HuntTests.FlightContinuity().GetAwaiter().GetResult()),
            ("FlightReplay 0", () => HuntTests.FlightReplay(53,137,137,1,true).GetAwaiter().GetResult()),
            ("FlightReplay 1", () => HuntTests.FlightReplay(36,19,137,1,false).GetAwaiter().GetResult()),
            ("FlightReplay 2", () => HuntTests.FlightReplay(35,12,156,1,false).GetAwaiter().GetResult()),
            ("FlightReplay 3", () => HuntTests.FlightReplay(167,137,137,4,true).GetAwaiter().GetResult()),
            ("FlightReplay 4", () => HuntTests.FlightReplay(150,137,137,4,true).GetAwaiter().GetResult()),
            ("FlightReplay 5", () => HuntTests.FlightReplay(167,137,137,1,false).GetAwaiter().GetResult()),
            ("逃生 多怪追击和脱战确认", () => HuntTests.RetreatAsync().GetAwaiter().GetResult()),
            ("精英避障 已交战时优先撤离且受阻重试", () => HuntTests.DangerInterruptsActiveDefenseAsync().GetAwaiter().GetResult()),
            ("精英避障 战斗半径边界与非战斗隔离", () => HuntTests.CombatAvoidanceRadiusAsync().GetAwaiter().GetResult()),
            ("精英避障 关闭战斗避让时继续反击", () => HuntTests.CombatAvoidanceDisabledAsync().GetAwaiter().GetResult()),
            ("精英避障 战斗移位和巡逻接近", () => HuntTests.CombatRepositionAsync().GetAwaiter().GetResult()),
            ("精英避障 撤离后原地回头迎战", () => HuntTests.FaceAfterExitAsync().GetAwaiter().GetResult()),
            ("精英避障 撤离中复查路线、缓冲、自卫及会话", () => HuntTests.DangerExitRescansAsync().GetAwaiter().GetResult()),
            ("精英避障 巡逻预测", () => HuntTests.ElitePatrolAsync().GetAwaiter().GetResult()),
            ("精英避障 网格完整撤离", HuntTests.DangerExitOnMesh),
            ("精英避障 撤离选路避开沿途散怪", () => HuntTests.ExitRiskAsync(23).GetAwaiter().GetResult()),
            ("精英避障 撤离选路避开出口散怪", () => HuntTests.ExitRiskAsync(59).GetAwaiter().GetResult()),
            ("精英避障 撤离选路保持方向并响应新怪", () => HuntTests.ExitContinuityAsync().GetAwaiter().GetResult()),
            ("精英避障 80码圈撤离避开分散主动怪", () => HuntTests.ExitWideCircleAsync().GetAwaiter().GetResult()),
            ("精英避障 被罩进圈后退出并恢复固定路线", () => HuntTests.EliteCircleEscapePrecedesFixedRouteAsync().GetAwaiter().GetResult()),
            ("高三级主动怪避障 已锁目标不动时前方堵路仍重算", () => HuntTests.DangerReplansRemainingChaseAsync(true).GetAwaiter().GetResult()),
            ("高三级主动怪避障 自由与路径挂机跳过圈内目标", () => HuntTests.DangerSkipsUnsafeTargetsAsync(true).GetAwaiter().GetResult()),
            ("高三级主动怪避障 角色或宝宝遭攻击时撤离后恢复原路线", () => HuntTests.DangerDefenseResumesSafeTravelAsync(true).GetAwaiter().GetResult()),
            ("40 码避障 33 级角色放弃精英或 36 级主动怪附近的 32 级主动怪", () => HuntTests.LowerLevelAggressiveTargetInDangerCircleIsAbandonedAsync(false).GetAwaiter().GetResult()),
            ("40 码避障 33 级角色转向后发现危险怪时不攻击 32 级主动怪", () => HuntTests.LowerLevelAggressiveTargetInDangerCircleIsAbandonedAsync(true).GetAwaiter().GetResult()),
            ("40 码避障 33 级角色使用猎人远程技能前复查 32 级主动怪周围的危险怪", () => HuntTests.LowerLevelAggressiveTargetInDangerCircleIsAbandonedAsync(true, hunter: true).GetAwaiter().GetResult()),
            ("主动怪重叠 三只连成一组", () => HuntTests.AggressiveGroupChainAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 高差 10 码边界及被动怪", () => HuntTests.AggressiveGroupHeightBoundaryAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 地面 A* 逐段绕圈", HuntTests.AggressiveGroupDetoursOnGroundMesh),
            ("主动怪重叠 唯一通道被堵时换可达目标", HuntTests.AggressiveGroupBlockedRouteUsesAnotherTarget),
            ("主动怪重叠 发选怪键前和开打前复核", () => HuntTests.AggressiveGroupRechecksSelectionAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 移动中停止、重算及障碍解除", () => HuntTests.AggressiveGroupRechecksMovingRouteAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 两组之间的圆外通道可通行", HuntTests.AggressiveGroupLeavesSafePassage),
            ("主动怪重叠 短读保留且完整快照解除障碍", () => HuntTests.AggressiveGroupRetainsObstacleAcrossPartialReadAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 已走过的路段新增怪群仍继续走", () => HuntTests.AggressiveGroupBehindDoesNotStopTravelAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 被怪圈罩住后向外退出", HuntTests.AggressiveGroupCanLeaveFromInside),
            ("主动怪重叠 探索路线绕圈", () => HuntTests.AggressiveGroupExplorationDetoursAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 拾取绕行接近尸体", () => HuntTests.AggressiveGroupLootDetoursAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 整备去程绕圈返程直行", () => HuntTests.AggressiveGroupMaintenanceDetoursRoundTripAsync().GetAwaiter().GetResult()),
            ("主动怪重叠 角色遇袭自卫后恢复路线", () => HuntTests.AggressiveGroupDefenseResumesTravel(attacksPet: false)),
            ("主动怪重叠 宝宝遇袭自卫后恢复路线", () => HuntTests.AggressiveGroupDefenseResumesTravel(attacksPet: true)),
            ("自由打怪主动优先、最近可达目标和名称限制", () => HuntTests.FreeHuntPrioritiesAndReachabilityAsync().GetAwaiter().GetResult()),
            ("自由打怪起点跨图、中断、到达确认与角色隔离", () => HuntTests.FreeHuntStartGateAsync().GetAwaiter().GetResult()),
            ("自由打怪回中心 A* 受阻时短步脱困，接受落脚点或等待重试", () => HuntTests.HuntNavigationRecoversFromBlockedStartAsync().GetAwaiter().GetResult()),
            ("自由打怪回中心 启动先搜合格可达怪，无目标才回中心", () => HuntTests.FreeHuntStartsWhereEligibleMonstersAreAsync().GetAwaiter().GetResult()),
            ("自由打怪回中心 启动回程发现锁距外目标后改走打怪", () => HuntTests.FreeHuntFindsTargetDuringCenterTravelAsync(afterCombat: false).GetAwaiter().GetResult()),
            ("流畅寻路 自由打怪途中用常驻地面发现目标，停下后复核", () => HuntTests.FreeHuntFindsTargetDuringCenterTravelAsync(afterCombat: false, smooth: true).GetAwaiter().GetResult()),
            ("自由打怪回中心 战后回程发现锁距外目标后改走打怪", () => HuntTests.FreeHuntFindsTargetDuringCenterTravelAsync(afterCombat: true).GetAwaiter().GetResult()),
            ("自由打怪回中心 唯一候选锁怪满 60 秒后回中心", () => HuntTests.FreeHuntReturnsToCenterAfterFailedSelectionAsync().GetAwaiter().GetResult()),
            ("自由打怪回中心 附近仍有可打的怪时先继续打", () => HuntTests.FreeHuntKeepsFightingWhileTargetsRemainAsync().GetAwaiter().GetResult()),
            ("自由打怪回中心 到中心没怪时停留，刷怪后开打", () => HuntTests.FreeHuntWaitsAndRescansAtCenterAsync().GetAwaiter().GetResult()),
            ("自由打怪回中心 到过中心后离开打怪，没怪仍回同一中心", () => HuntTests.FreeHuntReturnsAfterLeavingCenterAsync().GetAwaiter().GetResult()),
            ("棕区脱困 46级拾取后回中心", () => HuntTests.OutsideGroundReplay(true)),
            ("棕区脱困 46级无中心继续探索", () => HuntTests.OutsideGroundReplay(false)),
            ("棕区脱困 原路返回、跨缺口和范围限制", HuntTests.EscapeCorridor),
            ("棕区脱困 12月25日入水回放", HuntTests.WaterEscapeReplay),
            ("棕区脱困 轨迹、绕圈和单次记忆", HuntTests.EscapeMemory),
            ("自由打怪回中心 两码内有支撑的起点短步", HuntTests.FreeHuntReturnsFromNarrowGround),
            ("赶路遇宝宝目标漏扫，停步尝试选怪后恢复原路线", () => HuntTests.PetTargetMissingDuringTravelAsync(false).GetAwaiter().GetResult()),
            ("赶路遇宝宝目标漏扫，迟到的同一锁定可接战", () => HuntTests.PetTargetMissingDuringTravelAsync(true).GetAwaiter().GetResult()),
            ("赶路遇宝宝目标漏扫，共享过滤不影响其他怪", () => HuntTests.PetTargetMissingDuringTravelAsync(true, ["另一只怪"]).GetAwaiter().GetResult()),
            ("赶路遇宝宝目标漏扫，锁定后仍排除过滤名单中的怪", () => HuntTests.PetTargetMissingDuringTravelAsync(true, ["宝宝的目标"]).GetAwaiter().GetResult()),
            ("宝宝防守选怪发键后附近目标消失，保留同一迟到锁定", () => HuntTests.PetDefenseUsesLateLockAfterNearbyCandidateDisappearsAsync().GetAwaiter().GetResult()),
            ("宝宝防守选怪发键前记录拦截阶段和原因", () => HuntTests.FreeDefenseSelectionLogsBlockedStageAsync().GetAwaiter().GetResult()),
            ("自由打怪自卫网格外直行接近并锁怪", () => HuntTests.FreeDefenseApproachesOutsideWalkableGroundAsync().GetAwaiter().GetResult()),
            ("自由打怪自卫网格外保留障碍和目标复核", () => HuntTests.FreeDefenseOutsideWalkableGroundKeepsSelectionGuardsAsync().GetAwaiter().GetResult()),
            ("自由打怪自卫网格外发 Tab 前复核攻击关系和距离", () => HuntTests.OffMeshDefenseTabVerifiesAttackerAndRangeAsync().GetAwaiter().GetResult()),
            ("复活回程前和途中只自卫，到达后按范围打怪", () => HuntTests.ReviveReturnSearchesBeforeAndDuringTravelAsync().GetAwaiter().GetResult()),
            ("自由挂机复活后跳过录制路径，无怪则回配置中心", () => HuntTests.FreeHuntSkipsRecordedRoutesAfterRevivalAsync(hasCenter: true).GetAwaiter().GetResult()),
            ("自由挂机复活后跳过录制路径，无中心则就地探索", () => HuntTests.FreeHuntSkipsRecordedRoutesAfterRevivalAsync(hasCenter: false).GetAwaiter().GetResult()),
            ("自由打怪走出去探索、遇怪中止与战后续扫", () => HuntTests.FreeHuntExplorationAsync().GetAwaiter().GetResult()),
            ("自由打怪转向后复核等级及锁怪 GUID", () => HuntTests.FreeHuntRevalidatesTargetAsync().GetAwaiter().GetResult()),
            ("自由打怪锁怪距离与候选独立，保留分批 A* 预算", () => HuntTests.FreeHuntDirectAndRouteBudgetAsync().GetAwaiter().GetResult()),
            ("自由打怪锁怪距离 按配置边界锁定同一候选", () => HuntTests.FreeHuntLocksChosenTargetAtConfiguredDistanceAsync().GetAwaiter().GetResult()),
            ("原地打怪智能选怪 圈内换怪", () => HuntTests.SmartAreaAsync(HuntMode.Stationary).GetAwaiter().GetResult()),
            ("多点打怪智能选怪 圈内换怪", () => HuntTests.SmartAreaAsync(HuntMode.Path).GetAwaiter().GetResult()),
            ("自由打怪智能选怪 拐角与段内射程", () => HuntTests.SmartCornerAsync().GetAwaiter().GetResult()),
            ("自由打怪智能选怪 途中换怪与防抖", () => HuntTests.SmartSwitchAsync().GetAwaiter().GetResult()),
            ("自由打怪智能选怪 坡顶射线", () => HuntTests.SmartSlopeAsync().GetAwaiter().GetResult()),
            ("自由打怪智能选怪 高差和自卫", () => HuntTests.SmartElevationAsync().GetAwaiter().GetResult()),
            ("自由打怪智能选怪 重复快照", () => HuntTests.SmartReplanAsync().GetAwaiter().GetResult()),
            ("自由打怪智能选怪 首批不可达", () => HuntTests.SmartBlockedBatchAsync().GetAwaiter().GetResult()),
            ("自由打怪智能选怪 规划预算", () => HuntTests.SmartBudgetAsync().GetAwaiter().GetResult()),
            ("自由打怪路线排序 较远但直走更短的怪先选", () => HuntTests.FreeHuntPrefersShorterWalkOverCloserDetourAsync().GetAwaiter().GetResult()),
            ("自由打怪路线排序 比较跨批次路线长度并提前停止", () => HuntTests.FreeHuntComparesDetoursAcrossBatchesAsync().GetAwaiter().GetResult()),
            ("自由打怪路线排序 地面投影候选和等长处理", () => HuntTests.FreeHuntAllowsProjectedEndpointToWinAsync().GetAwaiter().GetResult()),
            ("自由打怪连续接近 横移时保持 W 更新瞄准点", () => HuntTests.FreeHuntUpdatesWalkAimWhileKeepingForwardAsync().GetAwaiter().GetResult()),
            ("自由打怪连续接近 边走边 Tab 到技能射程松 W", () => HuntTests.FreeHuntWalksThroughTabUntilSkillIsInRangeAsync().GetAwaiter().GetResult()),
            ("近战选怪 持续接近与错误目标重试", () => HuntTests.MeleeTabApproachAsync().GetAwaiter().GetResult()),
            ("近战选怪 正式移动入口只按 Tab 并持续按住 W", () => HuntTests.FreeHuntMovingTabUsesTheSameForwardPressAsync(true).GetAwaiter().GetResult()),
            ("自由打怪连续接近 正式移动入口用同一次 W 完成锁怪和接近", () => HuntTests.FreeHuntMovingTabUsesTheSameForwardPressAsync().GetAwaiter().GetResult()),
            ("自由打怪锁定前直走 坡地在三维锁距发 Tab", () => HuntTests.FreeHuntWalksDirectlyBeforeTabAsync().GetAwaiter().GetResult()),
            ("自由打怪锁定前直走 绕过障碍后切回直走", () => HuntTests.FreeHuntLeavesDetourWhenTargetBecomesDirectAsync().GetAwaiter().GetResult()),
            ("自由打怪锁定前直走 实际受阻按当前位置算绕路", () => HuntTests.FreeHuntFallsBackToDetourAfterBlockedDirectWalkAsync().GetAwaiter().GetResult()),
            ("自由打怪接近新规则 三维距离判定 Tab", () => HuntTests.FreeHuntThreeDimensionalTabBoundaryAsync().GetAwaiter().GetResult()),
            ("自由打怪接近新规则 绕行保留坡道航点", () => HuntTests.FreeHuntDetourKeepsSlopedEndpointUntilLockAsync().GetAwaiter().GetResult()),
            ("自由打怪接近新规则 锁定后直达先直走", () => HuntTests.FreeHuntLockedTargetTriesStraightFirstAsync(false).GetAwaiter().GetResult()),
            ("自由打怪接近新规则 直走受阻从当前位置算 A*", () => HuntTests.FreeHuntLockedTargetTriesStraightFirstAsync(true).GetAwaiter().GetResult()),
            ("自由打怪接近新规则 近战直达先直走", () => HuntTests.FreeHuntMeleeUsesStraightApproachAsync().GetAwaiter().GetResult()),
            ("自由打怪锁定前直走 转向与重试均复核锁怪距离", () => HuntTests.FreeHuntRechecksRangeBeforeTabAsync().GetAwaiter().GetResult()),
            ("自由打怪锁定前直走 发键前正式快照复核三维锁怪距离", () => HuntTests.FreeHuntSelectionPreflightRechecksRangeAsync().GetAwaiter().GetResult()),
            ("自由打怪跟随移动目标与进入范围提前停走", () => HuntTests.FreeHuntMovingCandidateAsync().GetAwaiter().GetResult()),
            ("自由打怪锁怪前候选移动超过 20 米才重算接近路线", () => HuntTests.FreeHuntReplansWhenCandidateMovesOverTwentyMetersAsync().GetAwaiter().GetResult()),
            ("自由打怪按技能射程停步，在近战边缘施放猛禽一击", () => HuntTests.FreeHuntStopsAtReadySkillRangeAsync().GetAwaiter().GetResult()),
            ("锁怪追击 地图凸台遮挡与经过后的视线", HuntTests.AttackSightGeometry),
            ("锁怪追击 目标脚下无路时寻找可见侧点", () => HuntTests.AttackSightDetourAsync().GetAwaiter().GetResult()),
            ("锁怪追击 隔墙掉血不延长脱困计时", () => HuntTests.AttackSightStallAsync().GetAwaiter().GetResult()),
            ("锁怪追击 丢失视线后绕行并在35码内恢复续打", () => HuntTests.AttackSightRecoveryAsync().GetAwaiter().GetResult()),
            ("锁怪追击 转身遮挡、地图缺失与隔墙无路", () => HuntTests.AttackSightPreflightAsync().GetAwaiter().GetResult()),
            ("锁怪追击 战斗朝向容差与普通转向隔离", () => RouteExecutionTests.CombatYawAsync().GetAwaiter().GetResult()),
            ("锁怪追击 移动施法的朝向边界", () => HuntTests.MovingCastYawAsync().GetAwaiter().GetResult()),
            ("锁怪追击 转向吸附与行进微调", () => RouteExecutionTests.ChaseStartAngleAsync().GetAwaiter().GetResult()),
            ("锁怪追击 正式技能快照兼顾续打上限和真实射程", () => HuntTests.ChaseSkillLimitAsync().GetAwaiter().GetResult()),
            ("锁怪追击 自定义攻击距离和缓冲", () => HuntTests.CustomAttackRangeAsync().GetAwaiter().GetResult()),
            ("锁怪追击 首次追到 30 码停步", () => HuntTests.LockedTargetApproachesBeforeCastingAsync().GetAwaiter().GetResult()),
            ("锁怪追击 首次进入 30 码后转向按 35 码复核", () => HuntTests.LockedTargetRechecksDistanceAfterTurningAsync().GetAwaiter().GetResult()),
            ("锁怪追击 30 码起手，35 码续打，越界重新追击", () => HuntTests.LockedTargetStaysStoppedInsideFiringRangeAsync().GetAwaiter().GetResult()),
            ("锁怪追击 正式移动入口在松开 W 前发技能，停步松开右键", () => HuntTests.LockedTargetCastsThroughMovementSessionAsync(false).GetAwaiter().GetResult()),
            ("锁怪追击 中键前进和停步", () => HuntTests.LockedTargetCastsThroughMovementSessionAsync(false, middle: true).GetAwaiter().GetResult()),
            ("锁怪追击 始终按住右键，切换角色释放", () => HuntTests.LockedTargetCastsThroughMovementSessionAsync(true).GetAwaiter().GetResult()),
            ("战斗右键 进出战斗、站桩和转向", () => HuntTests.CombatRightButtonAsync().GetAwaiter().GetResult()),
            ("战斗右键 追击中进战不打断移动", () => HuntTests.LockedTargetCastsThroughMovementSessionAsync(true, true).GetAwaiter().GetResult()),
            ("锁定活怪 A* 无路时直线接近原目标", () => HuntTests.LockedTargetUsesStraightApproachWhenRouteIsBlockedAsync(false).GetAwaiter().GetResult()),
            ("锁定活怪 A* 行走受阻时直线接近原目标", () => HuntTests.LockedTargetUsesStraightApproachWhenRouteIsBlockedAsync(true).GetAwaiter().GetResult()),
            ("挂机恢复 锁定活怪长时间不前进时退让", () => HuntTests.BlockedApproachRecoversFromStallAsync().GetAwaiter().GetResult()),
            ("锁定活怪 A* 途中目标移动超过 20 米才重算", () => HuntTests.LockedTargetReplansWhenMovingOverTwentyMetersAsync().GetAwaiter().GetResult()),
            ("锁定活怪 A* 重算失败时直线接近最新位置", () => HuntTests.LockedTargetUsesLatestPositionWhenReplanFailsAsync().GetAwaiter().GetResult()),
            ("锁定活怪时客户端换选仍保留原目标直到确认死亡", () => HuntTests.ChangedSelectionKeepsLivingEngagementAsync().GetAwaiter().GetResult()),
            ("锁怪直走 横移时持续按 W 并调整方向", () => HuntTests.LockedTargetTracksWhileWalkingAsync().GetAwaiter().GetResult()),
            ("锁怪直走 路障、死亡、换怪和危险怪中断", () => HuntTests.LockedTargetStopsOnUnsafeUpdateAsync().GetAwaiter().GetResult()),
            ("锁怪连续接近静止怪，投影终点不截断 W", () => HuntTests.FreeHuntContinuousApproachAsync(moving: false).GetAwaiter().GetResult()),
            ("锁怪连续接近移动怪，更新路线不反复按 W", () => HuntTests.FreeHuntContinuousApproachAsync(moving: true).GetAwaiter().GetResult()),
            ("自由打怪锁错或无目标时在时限内重试同一候选", () => HuntTests.FreeHuntSelectionRetriesAsync().GetAwaiter().GetResult()),
            ("宝宝协战三种挂机模式优先本人宝宝并核对锁怪", () => HuntTests.AssistsLocalPetInEveryModeAsync().GetAwaiter().GetResult()),
            ("宝宝协战怪物锁定待机宝宝即开始，无需受伤", () => HuntTests.HelpsPetAsSoonAsMonsterTargetsItAsync().GetAwaiter().GetResult()),
            ("宝宝协战等角色的已锁定目标死亡", () => HuntTests.PetCombatWaitsForLockedTargetDeathAsync().GetAwaiter().GetResult()),
            ("宝宝开打时仍接近已锁定的活怪", () => HuntTests.PetCombatKeepsApproachingLockedTargetAsync().GetAwaiter().GetResult()),
            ("宝宝协战暂停去商人和正在进行的交易", () => HuntTests.PetCombatPausesMerchantTravelAndTradeAsync().GetAwaiter().GetResult()),
            ("宝宝协战暂停剥皮并恢复同一尸体", () => HuntTests.PetCombatPausesSkinningAsync().GetAwaiter().GetResult()),
            ("宝宝协战防守、切换目标、离战及筛选规则", () => HuntTests.PetDefenseRevalidatesCombatAndFiltersAsync().GetAwaiter().GetResult()),
            ("拾取无需 Esc 清完攻击本人与宝宝的怪再恢复同一尸体拾取", () => HuntTests.ClearsLocalThreatsBeforeReturningToLootAsync().GetAwaiter().GetResult()),
            ("拾取 宝宝换目标后两具尸体按距离各拾取一次", () => HuntTests.LootAfterPetSwitchAsync().GetAwaiter().GetResult()),
            ("防守抢占雷达起点和未确认拾取并保留原请求", () => HuntTests.DefenseInterruptsTravelAndPendingLootAsync().GetAwaiter().GetResult()),
            ("宝宝协战快照短读、合法空目标及换角色隔离", () => HuntTests.PetCombatSnapshotFaultsAsync().GetAwaiter().GetResult()),
            ("宝宝协战 71542 特征、归属、战斗状态及发技能守卫", HuntTests.PetCombatLayoutAndOwnership),
            ("敌方 NPC 召唤物锁定、防守及攻击发键复核", HuntTests.NpcSummonLockAndCast),
            ("敌方 NPC 召唤物普通选怪、成组避让及越级防守", HuntTests.NpcSummonFreeHunt),
            ("宝宝协战发技能前短读及换目标复核", () => HuntTests.PetCombatDispatchRechecksOwnershipAsync().GetAwaiter().GetResult()),
            ("宝宝协战赶路选怪发键前复核同一目标", () => HuntTests.PetTravelSelectRechecksEnemyAsync().GetAwaiter().GetResult()),
            ("宝宝协战锁定怪物名称验证、短读保留与会话隔离", () => HuntTests.PetTargetNameIsPublishedForTheSameMonsterAsync().GetAwaiter().GetResult()),
            ("宠物等级 猎人三种挂机模式 9 级照常选怪，10 级可召唤", () => HuntTests.HunterPetRecoveryUnlocksAtLevelTenAsync().GetAwaiter().GetResult()),
            ("宠物等级 猎人召唤和复活发键前重新确认达到 10 级", () => HuntTests.HunterPetRecoveryDispatchRechecksLevelAsync().GetAwaiter().GetResult()),
            ("猎人三种挂机模式缺宠时发键，等宠物出现后选怪", () => HuntTests.HunterSummonsPetInEveryModeAsync().GetAwaiter().GetResult()),
            ("猎人召唤失败改按缓存键复活，超时重试与角色复活后重新召唤", () => HuntTests.HunterSummonWaitAndRecoveryAsync().GetAwaiter().GetResult()),
            ("猎人宠物复活长读条期间等待并恢复原战斗", () => HuntTests.HunterWaitsForLongPetReviveAsync().GetAwaiter().GetResult()),
            ("猎人启动映射 缺失键位继续挂机", () => HuntTests.PetMissingBindingsAsync().GetAwaiter().GetResult()),
            ("猎人启动映射 初次短读只补一次并在新会话重建", () => HuntTests.PetStartupRetryAsync().GetAwaiter().GetResult()),
            ("猎人启动映射 拦截旧键位", () => HuntTests.PetStartupBindingsAsync().GetAwaiter().GetResult()),
            ("猎人宠物复活使用启动缓存", () => HuntTests.HunterUsesCachedPetReviveKeyAsync().GetAwaiter().GetResult()),
            ("挂机恢复 猎人低蓝延后复活并继续选怪", () => HuntTests.HunterWaitsForReviveManaAsync().GetAwaiter().GetResult()),
            ("猎人复活发键复核蓝量并隔离角色会话", () => HuntTests.HunterReviveDispatchRechecksManaAsync().GetAwaiter().GetResult()),
            ("猎人复活蓝量按最大值的 80% 计算", () => HuntTests.HunterReviveUsesManaPercentageAsync().GetAwaiter().GetResult()),
            ("猎人蓝量特征解析及读取故障隔离", HuntTests.HunterManaLayoutAndRead),
            ("猎人召唤按键前复核宠物、读条和当前角色", () => HuntTests.HunterSummonDispatchAsync().GetAwaiter().GetResult()),
            ("猎人锁怪后仅执行角色输出", () => HuntTests.HunterFightsWithActivePetAsync().GetAwaiter().GetResult()),
            ("猎人贴身起手发键复核", () => SkillTests.MeleeStartGuardAsync().GetAwaiter().GetResult()),
            ("猎人贴身起手只补一次攻击", () => HuntTests.MeleeStartAsync().GetAwaiter().GetResult()),
            ("猎人各模式近距离直接施放可用技能", () => HuntTests.HunterUsesReadySkillAtCloseRangeAsync().GetAwaiter().GetResult()),
            ("猎人各模式按实际技能射程接近和停步", () => HuntTests.HunterApproachesToActualSkillRangeAsync().GetAwaiter().GetResult()),
            ("猎人弹药 短读保留库存且换会话清理", () => MerchantSaleTests.CombatAmmoKeepsPublishedStockAsync().GetAwaiter().GetResult()),
            ("自由打怪 联盟小号跳过被动兔子", () => HuntTests.FreeHuntSkipsPassiveRabbitAsync().GetAwaiter().GetResult()),
            ("猎人弹药 联盟小号持枪零箭可远程", () => HuntTests.GunOpensWithoutArrowsAsync().GetAwaiter().GetResult()),
            ("猎人弹药 联盟小号起手缺失仍自动射击", () => HuntTests.GunUsesAutoShotWithMissingOpenersAsync().GetAwaiter().GetResult()),
            ("猎人弹药 远程装备独立发布、短读与角色切换", () => MerchantSaleTests.RangedWeaponPublicationAsync().GetAwaiter().GetResult()),
            ("猎人弹药 起手耗尽转近战", () => HuntTests.HunterAmmoStopsRetryingOpeningAsync().GetAwaiter().GetResult()),
            ("按需判断 移动跳过不适用维护", () => HuntTests.SkipIneligibleCareAsync().GetAwaiter().GetResult()),
            ("按需判断 近战不依赖弹药", () => HuntTests.SkipMeleeAmmoAsync().GetAwaiter().GetResult()),
            ("猎人弹药 断箭后直走贴近", () => HuntTests.HunterAmmoControlsCombatAsync(0, 0, true, 20).GetAwaiter().GetResult()),
            ("猎人弹药 断箭后按地面路线贴近", () => HuntTests.HunterAmmoControlsCombatAsync(0, 0, false, 40).GetAwaiter().GetResult()),
            ("猎人弹药 箭袋剩一支仍可远程", () => HuntTests.HunterAmmoControlsCombatAsync(1, 0, true, 20).GetAwaiter().GetResult()),
            ("猎人弹药 普通包余箭可远程", () => HuntTests.HunterAmmoControlsCombatAsync(0, 1, true, 20).GetAwaiter().GetResult()),
            ("猎人弹药 200 支不单独回城", () => HuntTests.MaintenanceAmmoAloneDoesNotStartTripAsync(200).GetAwaiter().GetResult()),
            ("猎人弹药 零箭不单独回城", () => HuntTests.MaintenanceAmmoAloneDoesNotStartTripAsync(0).GetAwaiter().GetResult()),
            ("猎人弹药 整备未补到仍可近战", () => HuntTests.MaintenanceWithEmptyAmmoReturnsAsync(false).GetAwaiter().GetResult()),
            ("猎人弹药 整备补上后可远程", () => HuntTests.MaintenanceWithEmptyAmmoReturnsAsync(true).GetAwaiter().GetResult()),
            ("猎人近战贴近停步、面对同一目标才释放及补发", () => HuntTests.HunterMeleeClosesAndFacesBeforeCastingAsync().GetAwaiter().GetResult()),
            ("猎人近战 红灰切换和换怪隔离", () => HuntTests.HunterMeleeSwitchesWithDistanceAndTargetAsync().GetAwaiter().GetResult()),
            ("猎人远近共存 召唤雄鹰按距离、冷却和正式快照发键", () => HuntTests.HunterSharedSkillUsesBothCombatModesAsync().GetAwaiter().GetResult()),
            ("雄鹰数量 战斗中零只时召唤", () => HuntTests.SummonedHawkCastUsesCombatAndCountAsync(true, 0, true).GetAwaiter().GetResult()),
            ("雄鹰数量 战斗中一只时补召", () => HuntTests.SummonedHawkCastUsesCombatAndCountAsync(true, 1, true).GetAwaiter().GetResult()),
            ("雄鹰数量 战斗中两只时跳过", () => HuntTests.SummonedHawkCastUsesCombatAndCountAsync(true, 2, false).GetAwaiter().GetResult()),
            ("雄鹰数量 脱战时零只也不召唤", () => HuntTests.SummonedHawkCastUsesCombatAndCountAsync(false, 0, false).GetAwaiter().GetResult()),
            ("雄鹰持续补召 远程同一目标本轮放过后仍立即补召", () => HuntTests.SummonedHawkReplenishesDuringSameFightAsync(melee: false).GetAwaiter().GetResult()),
            ("雄鹰持续补召 近战同一目标本轮放过后仍立即补召", () => HuntTests.SummonedHawkReplenishesDuringSameFightAsync(melee: true).GetAwaiter().GetResult()),
            ("雄鹰数量 发键前变为两只时拦截且少一只后恢复", () => HuntTests.SummonedHawkCastRechecksBeforeInputAsync(leavesCombat: false).GetAwaiter().GetResult()),
            ("雄鹰数量 发键前脱战时拦截且重新战斗后恢复", () => HuntTests.SummonedHawkCastRechecksBeforeInputAsync(leavesCombat: true).GetAwaiter().GetResult()),
            ("雄鹰数量 归属短读只保护召唤键", () => HuntTests.SummonedHawkShortReadOnlyBlocksHawkInputAsync().GetAwaiter().GetResult()),
            ("雄鹰数量 只统计本人的活鹰", () => HuntTests.SummonedHawkCountsOnlyLivingOwnedHawksAsync().GetAwaiter().GetResult()),
            ("雄鹰到期 场景对象保留时按有效期补召", () => HuntTests.ExpiredHawkStopsCountingBeforeItsObjectDisappearsAsync().GetAwaiter().GetResult()),
            ("猎人起手 10 码内可用时仍按顺序释放", () => HuntTests.HunterOpeningFollowsLockedTargetAsync("inside_trigger").GetAwaiter().GetResult()),
            ("猎人起手 贴脸跳过超出射程的首项", () => HuntTests.HunterOpeningFollowsLockedTargetAsync("first_out").GetAwaiter().GetResult()),
            ("猎人起手 贴脸跳过超出射程的中间项", () => HuntTests.HunterOpeningFollowsLockedTargetAsync("middle_out").GetAwaiter().GetResult()),
            ("猎人起手 贴脸时全部超出射程可直接近战", () => HuntTests.HunterOpeningFollowsLockedTargetAsync("all_out").GetAwaiter().GetResult()),
            ("猎人起手 确认第一项后怪贴脸沿用进度", () => HuntTests.HunterOpeningFollowsLockedTargetAsync("moves_in").GetAwaiter().GetResult()),
            ("猎人起手 确认期间怪贴脸沿用进度", () => HuntTests.HunterOpeningFollowsLockedTargetAsync("move_during_confirmation").GetAwaiter().GetResult()),
            ("猎人起手 正式快照复核实际射程及目标", () => HuntTests.OpeningRangeUsesPublishedActionFactsAsync().GetAwaiter().GetResult()),
            ("猎人起手 先接近到首项射程并等待技能冷却", () => HuntTests.HunterOpeningWaitsForOwnRangeAndCooldownAsync().GetAwaiter().GetResult()),
            ("猎人近战可用时不拦截远程接近", () => HuntTests.HunterRangedApproachIgnoresMeleeReadinessAsync().GetAwaiter().GetResult()),
            ("猎人近战诊断 首技能未就绪及待确认", () => HuntTests.HunterMeleeLogsFirstSkillDecisionAsync().GetAwaiter().GetResult()),
            ("猎人近战诊断 短距离到点记录三维距离", () => HuntTests.HunterMeleeLogsShortApproachArrivalAsync().GetAwaiter().GetResult()),
            ("猎人近战诊断 发键前记录当前技能受阻原因", () => SkillTests.MeleeInputRecheckReportsCurrentReasonAsync().GetAwaiter().GetResult()),
            ("猎人开关、旧账号及云端方案兼容", AccountConfigurationTests.HunterSettingsPersistence),
            ("自由打怪目标消失或接近无进展时切换", () => HuntTests.FreeHuntAbandonsUnavailableCandidateAsync().GetAwaiter().GetResult()),
            ("自由打怪连续 1 至 10 秒接近无进展才切换候选", () => HuntTests.FreeHuntApproachUsesRandomProgressTimeoutAsync().GetAwaiter().GetResult()),
            ("自由打怪连续 1 至 10 秒卡住才结束精确寻路", () => HuntTests.FreeHuntPreciseWalkWaitsForApproachTimeoutAsync().GetAwaiter().GetResult()),
            ("自由打怪近处隔墙时先绕行再锁怪", () => HuntTests.FreeHuntCloseWallDetourAsync().GetAwaiter().GetResult()),
            ("自由打怪远距离绕行与死亡恢复", () => HuntTests.FreeHuntDetoursAndDeathAsync().GetAwaiter().GetResult()),
            ("自由打怪单位等级特征码及原始与覆盖等级", HuntTests.FreeUnitLevelSignatures),
            ("自由打怪等级短读合并与换角隔离", () => HuntTests.FreeHuntPartialLevelsAsync().GetAwaiter().GetResult()),
            ("自由打怪账号、方案与旧配置兼容", AccountConfigurationTests.FreeHuntSettingsPersistence),
            ("自动扩容首份快照短读仍能检查修理", () => AutoEquipTests.EquipmentColdStartAllowsMaintenance(expand: true).GetAwaiter().GetResult()),
            ("自动穿装首份快照短读仍能检查修理", () => AutoEquipTests.EquipmentColdStartAllowsMaintenance().GetAwaiter().GetResult()),
            ("自动穿装设置、等级边界和旧配置兼容", AutoEquipTests.SettingsRoundTrip),
            ("自动穿装猎人类型和单次伤害选择", AutoEquipTests.SingleHitUpgrade),
            ("自动穿装仅新增候选时只比较新物品", () => AutoEquipTests.OnlyInspectAdditions().GetAwaiter().GetResult()),
            ("自动穿装防具输出持平时按护甲比较和选取", AutoEquipTests.ArmorBreaksOutputTies),
            ("自动穿装点击前复核槽位、等级、弹窗和会话", () => AutoEquipTests.DispatchRequiresFreshData().GetAwaiter().GetResult()),
            ("自动穿装装绑绿裤可右键并等待绑定确认", () => AutoEquipTests.StartsBindOnEquipPants().GetAwaiter().GetResult()),
            ("自动穿装装绑绿裤右键后左键确认且核对腿部装备", () => AutoEquipTests.BindsGreenPants().GetAwaiter().GetResult()),
            ("自动穿装绑定确认复核弹窗、槽位、战斗和操作次数", () => AutoEquipTests.BindConfirmationGuards().GetAwaiter().GetResult()),
            ("自动穿装已发出但未确认时不重放或点弹窗", () => AutoEquipTests.DoesNotReplayUnconfirmedInput().GetAwaiter().GetResult()),
            ("背包丢弃 整批只开关一次并保留已打开的背包", () => BagExpansionTests.DiscardWindowAsync().GetAwaiter().GetResult()),
            ("背包丢弃 单件核验、任务物品确认和新版本确认", () => BagExpansionTests.DiscardGuardsAsync().GetAwaiter().GetResult()),
            ("自动扩容 拾取后按实例打开蚌壳并确认", () => BagExpansionTests.OpensLootByInstanceAsync().GetAwaiter().GetResult()),
            ("自动扩容 上锁宝箱按类型只悬停一次", () => BagExpansionTests.SkipsLockedKindsAsync().GetAwaiter().GetResult()),
            ("自动扩容 打开超时不重放也不阻塞其他实例", () => BagExpansionTests.SkipsUnconfirmedLootAsync().GetAwaiter().GetResult()),
            ("自动扩容 开物品前复核会话、实例和提示", () => BagExpansionTests.GuardsLootClicksAsync().GetAwaiter().GetResult()),
            ("自动扩容 识别普通背包中英文容量行", BagExpansionTests.RecognizesOrdinaryBagCapacity),
            ("自动扩容 同种只尝试一次，不同编号各尝试一次", () => BagExpansionTests.ExpandsOneOfEachKindAsync().GetAwaiter().GetResult()),
            ("自动扩容 先确认实例和容量，再判断剩余空槽", () => BagExpansionTests.WaitsForActualExpansionAsync().GetAwaiter().GetResult()),
            ("快照版本 自动扩容不能用恢复后会话确认旧提交", () => BagExpansionTests.ExpansionConfirmationRejectsReopenedSessionAsync().GetAwaiter().GetResult()),
            ("自动扩容 进战、挡窗、短读和移格后的发键复核", () => BagExpansionTests.GuardsClickAndRetriesMovedBagAsync().GetAwaiter().GetResult()),
            ("自动扩容 拾取最后一格时优先扩容再判断清包", () => HuntTests.ExpandsAfterLootBeforeFullBagMaintenanceAsync().GetAwaiter().GetResult()),
            ("自动扩容 先确认同一具尸体剥皮再检查扩容", () => HuntTests.SkinsBeforeCheckingBagExpansionAsync(skinWindowStalls: false).GetAwaiter().GetResult()),
            ("自动扩容 剥皮窗口持续无结果后仍能检查扩容和清包", () => HuntTests.SkinsBeforeCheckingBagExpansionAsync(skinWindowStalls: true).GetAwaiter().GetResult()),
            ("全局客户端目录跨实例共享、旧配置迁移和清空", AccountConfigurationTests.SharedNavigationClientDirectory),
            ("自由打怪实际地面寻路、不可达隔离和探索投影", NavigationBundleTests.FreeHuntLocalNavigation),
            ("寻路回归 A* 扩展细网格找到远侧窄路并保留避怪", NavigationBundleTests.TravelSearchWidensToNarrowGroundDetour),
            ("分层寻路 双向窄口和远途绕行", NavigationBundleTests.MixedGroundTravel),
            ("分层寻路 远端窄桥扩大细网格", NavigationBundleTests.ExtendedGroundTravel),
            ("卡点记忆 怪物离开后仍有完整次数", () => HuntTests.MonsterDoesNotSpendRecoveryAsync().GetAwaiter().GetResult()),
            ("寻路回归 动态绕圈只查询已准备的地面", NavigationObstacleQueryTests.DynamicCirclesReuseGround),
            ("卡点记忆 A* 绕行并恢复原路", NavigationBundleTests.GroundRouteAvoidsRememberedCollision),
            ("卡点记忆 同层绕行和清除", HuntTests.BlockMemoryLifetime),
            ("卡点记忆 重规划成功又撞回原点", () => HuntTests.RememberRepeatedBlockAsync().GetAwaiter().GetResult()),
            ("卡点记忆 连续碰撞按实际侧移方向换边", () => HuntTests.RepeatedCollisionAlternatesSidesAsync().GetAwaiter().GetResult()),
            ("卡点记忆 飞行点纯 A* 路段", () => HuntTests.StationBlockMemoryAsync(false, 0, true).GetAwaiter().GetResult()),
            ("卡点记忆 飞行点混合路线 A* 接近段", () => HuntTests.StationBlockMemoryAsync(true, 0, true).GetAwaiter().GetResult()),
            ("卡点记忆 飞行点混合路线固定段", () => HuntTests.StationBlockMemoryAsync(true, 1, false).GetAwaiter().GetResult()),
            ("分层寻路 原地三次恢复失败后脱困", () => HuntTests.StationaryEscapeAsync().GetAwaiter().GetResult()),
            ("分层寻路 回挂机点同层断路脱困回放", HuntTests.DisconnectedCenterReplay),
            ("分层寻路 连续无路限制短步并恢复", () => HuntTests.FreeStartBoundsRecoveryAsync().GetAwaiter().GetResult()),
            ("寻路回归 近程整备跨层绕行扩搜细网格", () => NavigationBundleTests.ShortTravelDetour(stairs: true)),
            ("寻路回归 近程整备同层窄桥扩搜细网格", () => NavigationBundleTests.ShortTravelDetour(stairs: false)),
            ("寻路回归 近程整备首轮找到楼梯即停止扩搜", () => NavigationBundleTests.ShortTravelDetour(stairs: true, nearby: true)),
            ("通用寻路策略 窄路转弯居中，足够宽的直路保留一个航点", NavigationBundleTests.GroundRouteCentersTightCornerAndKeepsDirectLeg),
            ("通用寻路策略 存在宽路时绕开近处窄道", NavigationBundleTests.GroundRoutePrefersWideAlternative),
            ("A* 日志记录细网格和普通网格的失败", NavigationBundleTests.LogsFailedStairPlanning),
            ("自由打怪 直走到尸体后拾取、剥皮和继续选怪", () => HuntTests.FreeHuntLootAndSkinAsync().GetAwaiter().GetResult()),
            ("账号主界面按钮、对话框和勾选联动", AccountManagerFlow),
            ("账号主界面雷达按行打开、复用及关闭", AccountManagerRadar),
            ("账号启动失败 底部显示红色原因并恢复正常颜色", AccountStartErrorIsRed),
            ("账号启动失败 区分 DMA 离线、身份、编号和占用", () => RuntimeTests.WorkerStartReportsDmaCauseAsync().GetAwaiter().GetResult()),
            ("界面语言默认中文、切换、取消及配置保存", WithFormContext(LanguageSettingsFlow)),
            ("账号日志打开高亮账号的目录并响应自定义日志路径", AccountLogsFlow),
            ("账号角色列 按分钟更新等级并补齐缺失职业", () => HuntTests.AccountCharacterPartialReadAsync().GetAwaiter().GetResult()),
            ("背包金币 账号列表只读同会话钱包发布", () => HuntTests.AccountWalletSnapshotAsync().GetAwaiter().GetResult()),
            ("击杀统计 账号列表显示累计击杀和杀怪每小时", WithFormContext(AccountKillStatistics)),
            ("账号角色列显示等级、职业和名字", WithFormContext(AccountCharacterColumn)),
            ("设置互斥、关闭嵌套窗口及退出失败重试", WithFormContext(AccountManagerShutdownFlow)),
            ("服务环境覆盖优先级及无效值回退", ServiceSettingsTests.EnvironmentPrecedence),
            ("日志配置兼容、隔离及最近有效值", ServiceSettingsTests.LoggingPolicy),
            ("配置旧格式迁移、原子更新与取消", () => RuntimeTests.ConfigurationAsync().GetAwaiter().GetResult()),
            ("授权 HTTP 实际协议与模拟服务", () => RuntimeTests.LicenseHttpAsync().GetAwaiter().GetResult()),
            ("WinForms 激活与后台授权状态", RuntimeTests.LicenseForm),
            ("未授权后台启动在创建文件前被拒绝", () => RuntimeTests.UnauthorizedWorkerStartAsync().GetAwaiter().GetResult()),
            ("IPC 认证、进度、结果和断开取消", () => RuntimeTests.WorkerRpcAsync().GetAwaiter().GetResult()),
            ("运行中账号通过后台遍历怪物、技能、坐标和清包 NPC", () => WorkerSnapshotTests.AccountReadsThroughRunningWorkerAsync().GetAwaiter().GetResult()),
            ("后台快照并发读取、退出取消和会话回收", () => WorkerSnapshotTests.SnapshotRequestsCancelAndDrainAsync().GetAwaiter().GetResult()),
            ("空闲后台读取保留实际 DMA 租约与路径输入互斥", () => WorkerSnapshotTests.IdleWorkerReadRetainsPhysicalLeaseGuardAsync().GetAwaiter().GetResult()),
            ("雷达空闲时复用坐标子进程并在关闭后释放 DMA", () => WorkerSnapshotTests.IdleRadarKeepsOneProbeAndReleasesLeaseAsync().GetAwaiter().GetResult()),
            ("后台异常退出与启动实例关联", () => RuntimeTests.WorkerFaultDiagnosticsAsync().GetAwaiter().GetResult()),
            ("后台重试和退出清理", () => RuntimeTests.PeriodicWorkAsync().GetAwaiter().GetResult()),
            ("后台进程启动、重复启动、接管和退出", () => RuntimeTests.WorkerProcessesAsync().GetAwaiter().GetResult()),
            ("所有后台即时应用全局日志设置", () => RuntimeTests.WorkerLoggingChangesAsync().GetAwaiter().GetResult()),
            ("进程枚举、身份和资源占用", () => RuntimeTests.ProcessIdentityAsync().GetAwaiter().GetResult()),
            ("本机依赖并发暂存和损坏恢复", () => RuntimeTests.NativeCacheAsync().GetAwaiter().GetResult()),
            ("WinForms 键位选择器和三态表头", InputCapabilityTests.WinFormsSelectors)
        ];
        tests = [..tests, .. MigratedTests(),
            ("关窗前置 转向、移动和鼠标选怪按需检查窗口", () => Task.Run(HuntTests.CloseWindowsBeforeInputAsync).GetAwaiter().GetResult()),
            ("关窗前置 背包显示短读诊断限频和恢复", HuntTests.BagVisibilityLog),
            ("关窗前置 不用短读或换角后的窗口状态放行动作", () => Task.Run(HuntTests.PanelClosureConfirmationAsync).GetAwaiter().GetResult()),
            ("关窗前置 暂时阻挡消失后继续且不追加按键", () => Task.Run(HuntTests.DelayedMovementPanelAsync).GetAwaiter().GetResult()),
            ("RandomActions", RandomActionTests.Check),
            ("Rhythm engine", () => Task.Run(HuntTests.RhythmAsync).GetAwaiter().GetResult()),
            ("Live settings", LiveSettings),
            ("Rhythm settings", RhythmSettings),
            ("WeeklyRest storage", () => Task.Run(WeeklyRestStorageAsync).GetAwaiter().GetResult()),
            ("WeeklyRest preview", WeeklyRestPreview),
            ("邮箱 记录控件短读并等待新发布", () => HuntTests.MailboxReadDiagnosticsAsync().GetAwaiter().GetResult()),
            ("邮箱 等待按钮与收件确认分别限时", HuntTests.MailboxCollectionLimits),
            ("邮箱 注册正式快照通道", HuntTests.RegistersMailboxChannels),
            ("邮箱 只按当前邮箱身份和已核验按钮发键", () => HuntTests.MailboxActionsUseCurrentTargetsAndControlsAsync().GetAwaiter().GetResult()),
            ("邮箱 找不到时交回拍卖流程", () => HuntTests.MailboxFailureLeavesAuctionFreeToContinueAsync(false).GetAwaiter().GetResult()),
            ("邮箱 发生异常时交回拍卖流程", () => HuntTests.MailboxFailureLeavesAuctionFreeToContinueAsync(true).GetAwaiter().GetResult()),
            ("邮箱 到拍卖师路上受阻先侧移再重算", () => HuntTests.AuctionApproachStepsAroundObstructionAsync().GetAwaiter().GetResult()),
            ("云配置 本地账号默认分支和切换还原", () => CloudPlanTests.LocalModesAsync().GetAwaiter().GetResult()),
            ("云配置 方案格式兼容和未知字段写入保护", CloudPlanTests.SchemaCompatibility),
            ("云配置 WinForms 上传、选择云端和切回本地", CloudPlanTests.WinFormsSource),
            ("云配置 双客户端上传、更新、版本冲突、回滚和离线运行", () => Task.Run(CloudPlanTests.TwoClientsAsync).GetAwaiter().GetResult()),
        ];
        if (args is ["--test-filter", _, ..])
        {
            var filters = args[1..];
            tests = tests.Where(test => filters.Any(filter =>
                test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();
        }
        if (tests.Length == 0)
        {
            Console.Error.WriteLine("No tests matched the filter.");
            return 2;
        }
        var failed = 0;
        foreach (var (name, test) in tests)
        {
            // WinForms controls can install a message-loop context that blocks later async tests.
            var previousContext = SynchronizationContext.Current;
            try
            {
                test();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {name}: {error}");
            }
            finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        }
        Console.WriteLine($"{tests.Length - failed}/{tests.Length} passed");
        return failed == 0 ? 0 : 1;
    }

    private static int DiscoverLive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = new WindowsHardwareDevices().DiscoverAsync(timeout.Token).GetAwaiter().GetResult();
        var unique = result.Devices.Select(x => x.BindingKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Console.WriteLine($"DMA USB 设备 {result.Devices.Count}，可绑定 {result.Devices.Count(x => x.CanBind)}，不同绑定键 {unique}。");
        foreach (var diagnostic in result.Diagnostics)
            Console.WriteLine(diagnostic);
        var indices = Ft601TransportProbe.ListDriverIndices();
        Console.WriteLine($"驱动读取编号 {indices.Count}，占用 {indices.Count(x => x.Opened)}，空闲 {string.Join(", ", indices.Where(x => !x.Opened).Select(x => x.Index))}。");
        return 0;
    }

    private static int VerifyLive(string bindingKey, string endpoint, KmBoxAddress kmBox)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var hardware = new WindowsHardwareDevices();
        var result = hardware.DiscoverAsync(timeout.Token).GetAwaiter().GetResult();
        var device = result.Devices.Single(x => x.Matches(bindingKey) && x.CanBind);
        var setup = new HardwareSetup(new JsonHardwareProfileStore(JsonHardwareProfileStore.DefaultPath), hardware);
        var draft = new HardwareProfile(Guid.Empty, "实机检测", device.BindingKey, device.InstanceId,
            device.Name, endpoint, kmBox);
        var tests = setup.CheckAsync(draft, timeout.Token).GetAwaiter().GetResult();
        Console.WriteLine($"DMA {tests.Dma.Passed}: {tests.Dma.Message}");
        Console.WriteLine($"KMBox {tests.KmBox.Passed}: {tests.KmBox.Message}");
        return tests.Dma.Passed && tests.KmBox.Passed ? 0 : 1;
    }

    private static void RoundTrip()
    {
        using var fixture = new Fixture();
        var first = fixture.Setup.Save(Profile(1) with { Name = "  工作位一  ", DmaReadEndpoint = "  001  " }, fixture.Online).Single();
        Require(first.Id != Guid.Empty && first.Name == "工作位一" && first.DmaReadEndpoint == "fpga://devindex=1");
        Require(fixture.NewSetup().Load().Single() == first);
        var updated = fixture.Setup.Save(first with { Name = "工作位二" }, fixture.Online).Single();
        Require(updated.Id == first.Id && updated.Name == "工作位二");
        Require(fixture.Setup.Remove(updated.Id).Count == 0 && fixture.NewSetup().Load().Count == 0);
        Expect<InvalidOperationException>(() => fixture.Setup.Save(updated, fixture.Online));
    }

    private static void RejectConflicts()
    {
        using var fixture = new Fixture();
        var first = fixture.Setup.Save(Profile(1), fixture.Online).Single();
        var second = Profile(2);
        Expect<InvalidOperationException>(() => fixture.Setup.Save(
            second with { DmaBindingKey = "alias:1", DmaInstanceId = first.DmaInstanceId }, fixture.Online));
        Expect<InvalidOperationException>(() => fixture.Setup.Save(
            second with { DmaReadEndpoint = "fpga://devindex=01" }, fixture.Online));
        Expect<InvalidOperationException>(() => fixture.Setup.Save(
            second with { KmBox = first.KmBox with { Port = 1025 } }, fixture.Online));
        Expect<InvalidOperationException>(() => fixture.Setup.Save(
            second with { KmBox = first.KmBox with { Mac = "1234ABCD" } }, fixture.Online));
        Expect<ArgumentException>(() => fixture.Setup.Save(second with { DmaReadEndpoint = "fpga" }, fixture.Online));
        Require(fixture.Setup.Load().Single() == first);
    }

    private static void VerifyBindingIdentity()
    {
        using var fixture = new Fixture();
        var first = fixture.Setup.Save(Profile(1), fixture.Online).Single();
        var changed = new DmaDeviceList([Device(1) with { InstanceId = "changed" }], []);
        Expect<InvalidOperationException>(() => fixture.Setup.Save(first, changed));
        var ambiguous = new DmaDeviceList([Device(1), Device(1)], []);
        Expect<InvalidOperationException>(() => fixture.Setup.Save(first, ambiguous));
        var offline = new DmaDeviceList([], []);
        Expect<InvalidOperationException>(() => fixture.Setup.Save(Profile(2), offline));
        var retained = fixture.Setup.Save(first with { Name = "离线编辑" }, offline).Single();
        Require(retained.DmaInstanceId == first.DmaInstanceId && retained.Name == "离线编辑");
    }

    private static void IndependentTests()
    {
        using var fixture = new Fixture();
        var draft = Profile(1);
        var checks = fixture.Setup.CheckAsync(draft with { DmaInstanceId = "old-id" }, default).GetAwaiter().GetResult();
        Require(!checks.Dma.Passed && checks.KmBox.Passed && fixture.Devices.DmaProbes == 0);
        checks = fixture.Setup.CheckAsync(draft with { KmBox = new KmBoxAddress("", 0, "") }, default).GetAwaiter().GetResult();
        Require(checks.Dma.Passed && !checks.KmBox.Passed && fixture.Devices.DmaProbes == 1);
        fixture.Devices.FailDma = true;
        checks = fixture.Setup.CheckAsync(draft, default).GetAwaiter().GetResult();
        Require(!checks.Dma.Passed && checks.KmBox.Passed);
    }

    private static void CancelTest()
    {
        using var fixture = new Fixture();
        fixture.Devices.WaitForCancellation = true;
        using var cancellation = new CancellationTokenSource();
        var task = fixture.Setup.CheckAsync(Profile(1), cancellation.Token);
        cancellation.Cancel();
        Expect<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult());
    }

    private static void ConcurrentUpdates()
    {
        using var fixture = new Fixture();
        Parallel.For(1, 9, number => fixture.NewSetup().Save(Profile(number), fixture.Online));
        var profiles = fixture.Setup.Load();
        Require(profiles.Count == 8 && profiles.Select(x => x.DmaReadEndpoint).Distinct().Count() == 8);
    }

    private static void CorruptionDoesNotOverwrite()
    {
        using var fixture = new Fixture();
        const string bad = "{ broken";
        File.WriteAllText(fixture.Path, bad);
        Expect<InvalidDataException>(() => fixture.Setup.Save(Profile(1), fixture.Online));
        using var form = new HardwareForm(fixture.Setup, fixture.NewAccounts()) { ShowInTaskbar = false, Opacity = 0 };
        form.Show();
        PumpUntil(() => Find<Label>(form, "hardwareMessage").Text.Contains("无法解析"));
        form.Close();
        Require(File.ReadAllText(fixture.Path) == bad);
    }

    private static void ProbeOccupancy()
    {
        using var fixture = new Fixture();
        using var process = Process.GetCurrentProcess();
        var leaseTime = new DateTimeOffset(process.StartTime.ToUniversalTime());
        var guard = new DeviceProbeGuard(fixture.Path, @"Local\WOWwow.Hardware.Tests." + Guid.NewGuid().ToString("N"));
        var reachedHardware = false;
        Task<ConnectionCheck> Probe(CancellationToken token)
        {
            reachedHardware = true;
            return Task.FromResult(new ConnectionCheck(true, "OK"));
        }

        WriteLease(leaseTime, " Alias:1 ");
        var before = File.ReadAllText(fixture.Path);
        var occupied = guard.ReadDmaOccupancyAsync(default).GetAwaiter().GetResult().Single();
        Require(occupied.HardwareKey == "Alias:1" && occupied.Endpoint == "fpga://devindex=0");
        Require(File.ReadAllText(fixture.Path) == before);
        Require(!guard.ForDmaAsync("fpga://devindex=0", Probe, default).GetAwaiter().GetResult().Passed && !reachedHardware);
        WriteLease(leaseTime.AddSeconds(-1));
        Require(guard.ReadDmaOccupancyAsync(default).GetAwaiter().GetResult().Count == 0);
        Require(guard.ForDmaAsync("fpga://devindex=0", Probe, default).GetAwaiter().GetResult().Passed && reachedHardware);
        WriteLease(leaseTime);
        Require(guard.ReadDmaOccupancyAsync(default).GetAwaiter().GetResult().Single().HardwareKey is null);

        reachedHardware = false;
        var address = new KmBoxAddress("127.0.0.160", 40401, Guid.NewGuid().ToString("N")[..8].ToUpperInvariant());
        using var mutex = new Mutex(false, DeviceProbeGuard.KmBoxMutexName("Roadhog.KmBox.Mac", address.Mac));
        Require(mutex.WaitOne(0));
        try { Require(!guard.ForKmBoxAsync(address, Probe, default).GetAwaiter().GetResult().Passed && !reachedHardware); }
        finally { mutex.ReleaseMutex(); }
        Require(guard.ForKmBoxAsync(address, Probe, default).GetAwaiter().GetResult().Passed && reachedHardware);

        void WriteLease(DateTimeOffset time, string? hardwareKey = null) => File.WriteAllText(fixture.Path, JsonSerializer.Serialize(new[]
        {
            new { ProcessId = process.Id, ProcessStartedAtUtc = time, VmmDeviceName = "fpga", HardwareKey = hardwareKey }
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
    }

    private static void OccupiedHardwareChoices()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var running = accounts.Add(Profile(2), "", fixture.Online);
        _ = accounts.Add(Profile(3), "", fixture.Online);
        var runtime = new FakeAccountRuntime();
        runtime.StartAsync(running, default).GetAwaiter().GetResult();
        var hardwareStore = new JsonHardwareProfileStore(fixture.Path);
        var accountStore = new JsonAccountProfileStore(fixture.AccountsPath);
        var setup = new HardwareSetup(hardwareStore, fixture.Devices,
            () => AccountSetup.ReadDmaOccupancy(accountStore, hardwareStore, runtime));
        fixture.Devices.Occupied =
        [
            new("ALIAS:1", "fpga"),
            new(null, "FPGA://DEVINDEX=0005"),
            new(null, "4", Device(4).InstanceId)
        ];
        using var form = new HardwareForm(setup, accounts, addAccount: true) { ShowInTaskbar = false, Opacity = 0 };
        form.Show();
        var devices = Find<ComboBox>(form, "dmaDevice");
        var endpoints = Find<ComboBox>(form, "dmaReadEndpoint");
        var refresh = Find<Button>(form, "refreshDma");
        PumpUntil(() => devices.Items.Count == 5 && refresh.Enabled);
        var visible = devices.Items.Cast<object>().Select(item => item.ToString()).ToArray();
        Require(visible.SequenceEqual(["DMA 3 · USB 3", "DMA 5 · USB 5", "DMA 6 · USB 6", "DMA 7 · USB 7", "DMA 8 · USB 8"]));
        Require(endpoints.Items.Cast<string>().SequenceEqual(["fpga://devindex=1", "fpga://devindex=3", "fpga://devindex=6", "fpga://devindex=7"]));

        devices.SelectedIndex = 0;
        Require(endpoints.Text == "fpga://devindex=3");
        fixture.Devices.Occupied = [..fixture.Devices.Occupied, new("alias:3", "3")];
        refresh.PerformClick();
        PumpUntil(() => devices.Items.Count == 4 && refresh.Enabled);
        Require(devices.SelectedIndex == -1 && !endpoints.Items.Contains("fpga://devindex=3"));

        runtime.StopAsync(running, default).GetAwaiter().GetResult();
        fixture.Devices.Occupied = [];
        refresh.PerformClick();
        PumpUntil(() => devices.Items.Count == 8 && refresh.Enabled);
        Require(endpoints.Items.Cast<string>().Count() == 8 && endpoints.Items.Contains("fpga://devindex=7"));
        form.Close();
    }

    private static void RejectOccupiedHardware()
    {
        using var fixture = new Fixture();
        fixture.Devices.Occupied = [new("alias:1", "6"), new(null, "fpga://devindex=0005")];
        var discovery = fixture.Setup.DiscoverAsync(default).GetAwaiter().GetResult();
        var draft = Profile(2) with { DmaReadEndpoint = "005" };
        var blockedDevice = fixture.Setup.CheckAsync(Profile(1), default).GetAwaiter().GetResult();
        var blockedEndpoint = fixture.Setup.CheckAsync(draft, default).GetAwaiter().GetResult();
        Require(!blockedDevice.Dma.Passed && blockedDevice.Dma.Message.Contains("USB 设备正在被占用") &&
            !blockedEndpoint.Dma.Passed && blockedEndpoint.Dma.Message.Contains("读取编号正在被占用") &&
            blockedDevice.KmBox.Passed && blockedEndpoint.KmBox.Passed && fixture.Devices.DmaProbes == 0);
        Expect<InvalidOperationException>(() => fixture.NewAccounts().Add(draft, "", discovery));
        Require(fixture.Setup.Load().Count == 0 && fixture.NewAccounts().Load().Count == 0);
    }

    // All contexts on this STA share one marshaling window. Disposing one breaks later callbacks.
    private static readonly Lazy<WindowsFormsSynchronizationContext> FormContext = new();

    private static Action WithFormContext(Action test) => () =>
    {
        var previous = SynchronizationContext.Current;
        var ui = FormContext.Value;
        try
        {
            SynchronizationContext.SetSynchronizationContext(ui);
            test();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    };

    private static void FormFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1) with { Name = "测试账号" }, "原角色", fixture.Online);
        using var form = new HardwareForm(fixture.Setup, accounts) { ShowInTaskbar = false, Opacity = 0 };
        form.Show();
        System.Windows.Forms.Application.DoEvents();
        Require(form.Visible);
        var selector = Find<ComboBox>(form, "dmaDevice");
        PumpUntil(() => selector.Items.Count == fixture.Online.Devices.Count && Find<Button>(form, "refreshDma").Enabled);
        selector.SelectedIndex = 0;
        Require(Find<TextBox>(form, "profileName") is { Text: "测试账号", ReadOnly: true });
        Find<ComboBox>(form, "dmaReadEndpoint").Text = "fpga://devindex=3";
        Find<TextBox>(form, "kmBoxIp").Text = "127.0.0.1";
        Find<TextBox>(form, "kmBoxPort").Text = "50272";
        Find<TextBox>(form, "kmBoxMac").Text = "1234ABCD";
        Find<Button>(form, "checkHardware").PerformClick();
        PumpUntil(() => Find<Label>(form, "kmBoxStatus").Text == "模拟握手通过" && Find<Button>(form, "saveProfile").Enabled);
        Require(Find<Label>(form, "dmaStatus").Text == "模拟读取编号通过");
        Find<ComboBox>(form, "dmaReadEndpoint").Text = "fpga://devindex=2";
        Require(Find<Label>(form, "dmaStatus").Text == "未测试");
        Require(Find<Label>(form, "dmaStatus").ForeColor == SettingsPalette.Muted);
        Require(Find<Label>(form, "kmBoxStatus").Text == "模拟握手通过");
        Find<Button>(form, "saveProfile").PerformClick();
        PumpUntil(() => Find<Button>(form, "saveProfile").Enabled);
        var saveStatus = Find<Label>(form, "hardwareMessage").Text;
        if (saveStatus != "硬件配置已保存。") throw new InvalidOperationException(saveStatus);
        var persisted = fixture.NewSetup().Load().Single();
        Require(persisted.Name == "测试账号" && persisted.DmaReadEndpoint == "fpga://devindex=2");
        Require(accounts.Load().Single().CharacterName == "原角色");
        form.Close();
    }

    private static void HardwareAccountList()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        fixture.Setup.Save(Profile(8), fixture.Online);
        var first = accounts.Add(Profile(1), "角色一", fixture.Online);
        var second = accounts.Add(Profile(2), "角色二", fixture.Online);
        accounts.SaveSettings(first, "改名后", "", null);
        accounts.SaveDeviceRole(second, "未绑定账号", null, null, fixture.Online);
        using (var form = OpenHardware())
        {
            var list = Find<ListBox>(form, "hardwareProfiles");
            Require(list.Items.Count == 2 && list.Text == "改名后");
            Require(form.Controls.Find("newProfile", true).Length == 0 && form.Controls.Find("removeProfile", true).Length == 0);
            Require(Find<TextBox>(form, "kmBoxIp").Text == "127.0.0.1");
            list.SelectedIndex = 1;
            Require(list.Text == "未绑定账号" && Find<TextBox>(form, "kmBoxIp").Text == "");
            Find<ComboBox>(form, "dmaDevice").SelectedIndex = 2;
            Find<ComboBox>(form, "dmaReadEndpoint").Text = "3";
            Find<TextBox>(form, "kmBoxIp").Text = "127.0.0.3";
            Find<TextBox>(form, "kmBoxPort").Text = "50272";
            Find<TextBox>(form, "kmBoxMac").Text = "00000003";
            var save = Find<Button>(form, "saveProfile");
            save.PerformClick();
            PumpUntil(() => save.Enabled && Find<Label>(form, "hardwareMessage").Text == "硬件配置已保存。");
            Require(list.SelectedIndex == 1 && list.Items.Count == 2);
            var bound = accounts.Load().Single(x => x.Id == second);
            Require(bound.CharacterName == "角色二" && accounts.ListHardware().Single(x => x.Id == bound.HardwareProfileId)
                .DmaBindingKey == "port:3");
            list.SelectedIndex = 0;
            Require(Find<TextBox>(form, "kmBoxIp").Text == "127.0.0.1");
            form.Close();
        }
        accounts.Remove(new HashSet<Guid> { first });
        using (var form = OpenHardware())
        {
            var list = Find<ListBox>(form, "hardwareProfiles");
            Require(list.Items.Count == 1 && list.Text == "未绑定账号" && Find<TextBox>(form, "kmBoxIp").Text == "127.0.0.3");
            form.Close();
        }
        accounts.Remove(new HashSet<Guid> { second });
        using var empty = OpenHardware();
        Require(Find<ListBox>(empty, "hardwareProfiles").Items.Count == 0 &&
            !Find<Button>(empty, "saveProfile").Enabled && !Find<Button>(empty, "checkHardware").Enabled &&
            Find<Label>(empty, "hardwareMessage").Text.Contains("添加账号"));
        empty.Close();

        HardwareForm OpenHardware()
        {
            var form = new HardwareForm(fixture.Setup, accounts) { ShowInTaskbar = false, Opacity = 0 };
            form.Show();
            PumpUntil(() => Find<ListBox>(form, "hardwareProfiles").Enabled);
            return form;
        }
    }

    private static void HardwareConnectionStatusesWrap()
    {
        var previousLanguage = UiText.Language;
        try
        {
            foreach (var language in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = language;
                using var fixture = new Fixture();
                var accounts = fixture.NewAccounts();
                var id = accounts.Add(Profile(1), "角色", fixture.Online);
                using var form = new HardwareForm(fixture.Setup, accounts, accounts.Load().Single(profile => profile.Id == id))
                    { ShowInTaskbar = false, Opacity = 0 };
                form.Show();
                var check = Find<Button>(form, "checkHardware");
                PumpUntil(() => check.Enabled);

                const string dmaSuccess = "FT601 驱动通道打开并关闭成功。";
                const string kmSuccess = "KMBox 协议握手通过。";
                var dma = Find<Label>(form, "dmaStatus");
                var km = Find<Label>(form, "kmBoxStatus");
                fixture.Devices.DmaResult = new(true, dmaSuccess);
                fixture.Devices.KmBoxResult = new(true, kmSuccess);
                check.PerformClick();
                PumpUntil(() => check.Enabled && dma.Text == UiText.Get(dmaSuccess) && km.Text == UiText.Get(kmSuccess));
                AssertGreen(dma);
                AssertGreen(km);
                AssertVisible(dma);
                AssertVisible(km);
                var shortHeight = dma.Height;

                var longDma = string.Join(" ", Enumerable.Repeat(UiText.Get("FT601 通道打开成功，驱动关闭失败。"), 5));
                var longKm = string.Join(" ", Enumerable.Repeat(UiText.Get("KMBox 未返回有效握手，请检查网线、IP、端口和 MAC。"), 5));
                fixture.Devices.KmBoxResult = new(false, longKm);
                check.PerformClick();
                PumpUntil(() => check.Enabled && dma.Text == UiText.Get(dmaSuccess) && km.Text == longKm);
                AssertGreen(dma);
                Require(km.ForeColor == SettingsPalette.Danger);

                fixture.Devices.DmaResult = new(false, longDma);
                check.PerformClick();
                PumpUntil(() => check.Enabled);
                if (dma.Text != longDma || km.Text != longKm)
                    throw new InvalidOperationException($"{language} · DMA: {dma.Text} · KMBox: {km.Text} · {Find<Label>(form, "hardwareMessage").Text}");
                Require(dma.ForeColor == SettingsPalette.Danger && km.ForeColor == SettingsPalette.Danger);
                form.Width = form.MinimumSize.Width;
                System.Windows.Forms.Application.DoEvents();
                AssertVisible(dma);
                AssertVisible(km);
                var ipFrame = SettingsFieldFrame(Find<TextBox>(form, "kmBoxIp"));
                var macFrame = SettingsFieldFrame(Find<TextBox>(form, "kmBoxMac"));
                Require(dma.Height > shortHeight && dma.Bottom <= ipFrame.Top && km.Top >= macFrame.Bottom);
                if (dma.Parent is not TableLayoutPanel { Parent: Panel { AutoScroll: true } viewport } fields)
                    throw new InvalidOperationException("The connection results must share the scrollable form fields.");
                Require(viewport.VerticalScroll.Visible);
                viewport.AutoScrollPosition = new Point(0, fields.Height);
                var kmBounds = viewport.RectangleToClient(km.RectangleToScreen(km.ClientRectangle));
                Require(kmBounds.Top >= 0 && kmBounds.Bottom <= viewport.ClientSize.Height);
                form.Close();
            }
        }
        finally { UiText.Language = previousLanguage; }

        static void AssertGreen(Label label)
        {
            var color = label.ForeColor;
            if (color.G <= color.R || color.G <= color.B)
                throw new InvalidOperationException($"{label.Name} should display a passing result in green, got {color}.");
        }

        static void AssertVisible(Label label)
        {
            var available = label.ClientSize - label.Padding.Size;
            var required = TextRenderer.MeasureText(label.Text, label.Font, new Size(available.Width, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
            if (label.AutoEllipsis || required.Height > available.Height || required.Width > available.Width)
                throw new InvalidOperationException($"{label.Name} clips its status · available {available} · required {required}");
        }
    }

    private static void AccountProfiles()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var hardware = fixture.Setup.Save(Profile(1), fixture.Online).Single();
        var a = accounts.Add(Profile(1) with { Name = "  账号一  " }, "  角色一  ", fixture.Online);
        var b = accounts.Add(Profile(2) with { Name = "账号二" }, "", fixture.Online);
        Expect<InvalidOperationException>(() => accounts.Add(Profile(3) with { Name = "账号一" }, "", fixture.Online));
        Expect<InvalidOperationException>(() => accounts.Bind(b, hardware.Id, "角色二"));
        Expect<InvalidOperationException>(() => accounts.Bind(b, Guid.NewGuid(), ""));
        accounts.SaveSettings(b, "账号三", "", null);
        var loaded = fixture.NewAccounts().Load();
        Require(loaded.Single(x => x.Id == a) is { Name: "账号一", CharacterName: "角色一", HardwareProfileId: var hardwareId }
            && hardwareId == hardware.Id);
        Require(loaded.Single(x => x.Id == b).Name == "账号三");
        Require(accounts.Remove(new HashSet<Guid> { a, b }) == 2 && fixture.NewAccounts().Load().Count == 0);
        Require(fixture.NewSetup().Load().Count == 0);
    }

    private static void StoppedAccountsShareHardware()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var a = accounts.Add(Profile(1), "甲", fixture.Online);
        var b = accounts.Add(Profile(2), "乙", fixture.Online);
        HardwareProfile Saved(Guid id) => accounts.ListHardware().Single(p =>
            p.Id == accounts.Load().Single(x => x.Id == id).HardwareProfileId);
        var first = Saved(a);
        var second = Saved(b);
        accounts.SaveHardware(b, second with { DmaReadEndpoint = "001" }, fixture.Online);
        Require(Saved(b).DmaReadEndpoint == first.DmaReadEndpoint && Saved(a) == first);
        accounts.SaveHardware(a, first with { DmaReadEndpoint = "2" }, fixture.Online);
        Require(Saved(a).DmaReadEndpoint == second.DmaReadEndpoint);

        accounts.SaveHardware(b, first, fixture.Online);
        var c = accounts.Add(first with { Name = "第三个账号" }, "丙", fixture.Online);
        Require(Saved(b).Id == second.Id && Saved(c).Id != first.Id && Saved(c).Id != second.Id);
        Require(Saved(b).KmBox == first.KmBox && Saved(c).DmaBindingKey == first.DmaBindingKey);
        var offline = fixture.Online with { Devices = [] };
        accounts.SaveHardware(b, first with { DmaReadEndpoint = "3" }, offline);
        Require(Saved(b).DmaReadEndpoint == Profile(3).DmaReadEndpoint && Saved(c).DmaReadEndpoint == first.DmaReadEndpoint);
        accounts.Remove(new HashSet<Guid> { b });
        Require(Saved(a).Id == first.Id && Saved(c).KmBox == first.KmBox && accounts.ListHardware().Count == 2);
    }

    private static void SharedHardwareDialog()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var a = accounts.Add(Profile(1), "", fixture.Online);
        accounts.SaveSettings(a, "账号甲", "", null);
        var b = accounts.Add(Profile(2), "", fixture.Online);
        var c = accounts.Add(Profile(1) with { Name = "账号丙" }, "", fixture.Online);
        var original = accounts.ListHardware().ToArray();
        using var form = new HardwareForm(fixture.Setup, accounts, accounts.Load().Single(x => x.Id == b))
            { ShowInTaskbar = false, Opacity = 0 };
        form.Show();
        var save = Find<Button>(form, "saveProfile");
        PumpUntil(() => save.Enabled);
        var endpoint = Find<ComboBox>(form, "dmaReadEndpoint");
        var note = Find<Label>(form, "deviceNote");
        endpoint.Text = "001";
        Require(note.Text.Contains("账号甲") && note.Text.Contains("账号丙"));
        Find<ComboBox>(form, "dmaDevice").SelectedIndex = 0;
        Require(endpoint.Text == Profile(1).DmaReadEndpoint && Find<TextBox>(form, "kmBoxIp").Text == Profile(1).KmBox.IpAddress);
        endpoint.Text = "2";
        Require(note.Text.Contains("账号甲") && !note.Text.Contains("配置 2"));
        endpoint.Text = "1";
        save.PerformClick();
        PumpUntil(() => form.DialogResult == DialogResult.OK);
        var saved = accounts.ListHardware();
        Require(saved.Count == 3 && saved.All(item => item.DmaReadEndpoint == Profile(1).DmaReadEndpoint));
        foreach (var owner in accounts.Load().Where(x => x.Id == a || x.Id == c))
            Require(saved.Contains(original.Single(item => item.Id == owner.HardwareProfileId)));
    }

    private static void RunningAccountReservesHardware()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var a = accounts.Add(Profile(1), "", fixture.Online);
        var b = accounts.Add(Profile(2), "", fixture.Online);
        var runtime = new FakeAccountRuntime();
        var hardware = new JsonHardwareProfileStore(fixture.Path);
        var store = new JsonAccountProfileStore(fixture.AccountsPath);
        var setup = new HardwareSetup(hardware, fixture.Devices, () => AccountSetup.ReadDmaOccupancy(store, hardware, runtime));
        runtime.StartAsync(a, default).GetAwaiter().GetResult();
        var busy = setup.DiscoverAsync(default).GetAwaiter().GetResult();
        var first = Profile(1);
        var second = Profile(2);
        var before = accounts.ListHardware();
        foreach (var draft in new[]
        {
            first with { DmaReadEndpoint = "2", KmBox = second.KmBox },
            second with { DmaReadEndpoint = "001" },
            second with { KmBox = second.KmBox with { Mac = first.KmBox.Mac } },
            second with { KmBox = second.KmBox with { IpAddress = first.KmBox.IpAddress } }
        })
            Expect<InvalidOperationException>(() => accounts.SaveHardware(b, draft, busy));
        Require(accounts.ListHardware().SequenceEqual(before));
        var checks = setup.CheckAsync(second with { KmBox = first.KmBox }, default).GetAwaiter().GetResult();
        Require(checks.Dma.Passed && !checks.KmBox.Passed && fixture.Devices.LastKmBoxAddress is null);
        runtime.StopAsync(a, default).GetAwaiter().GetResult();
        accounts.SaveHardware(b, second with { KmBox = first.KmBox }, fixture.Online);
        runtime.StartAsync(a, default).GetAwaiter().GetResult();
        Require(AccountSetup.ResolveForStart(a, store, hardware, runtime)?.DmaBindingKey == first.DmaBindingKey);
        try
        {
            AccountSetup.ResolveForStart(b, store, hardware, runtime);
            throw new Exception("启动时应拦截正在使用的 KMBox。");
        }
        catch (InvalidOperationException error) when (error.Message.Contains(first.Name)) { }
        runtime.StopAsync(a, default).GetAwaiter().GetResult();
        accounts.SaveHardware(b, first, setup.DiscoverAsync(default).GetAwaiter().GetResult());
        Require(accounts.ListHardware().Count(x => x.DmaBindingKey == first.DmaBindingKey) == 2);
    }

    private static void AccountHardwareRemoval()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var first = accounts.Add(Profile(1), "", fixture.Online);
        var second = accounts.Add(Profile(2), "", fixture.Online);
        var third = accounts.Add(Profile(3), "", fixture.Online);
        var original = accounts.ListHardware().ToArray();
        var batch = new HashSet<Guid> { first, second, Guid.NewGuid() };
        using (File.Open(fixture.AccountsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Expect<IOException>(() => accounts.Remove(batch));
        Require(accounts.Load().Count == 3 && accounts.ListHardware().SequenceEqual(original));
        using (File.Open(fixture.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Expect<IOException>(() => accounts.Remove(batch));
        Require(accounts.Load().Count == 3 && accounts.ListHardware().SequenceEqual(original));

        // Older files can contain shared bindings or accounts with no device.
        var extra = Guid.NewGuid();
        new JsonAccountProfileStore(fixture.AccountsPath).Update(current =>
            [.. current, new AccountProfile(extra, "共享", "", original[1].Id),
                new AccountProfile(Guid.NewGuid(), "未绑定", "", null)]);
        Require(accounts.Remove(batch) == 2);
        Require(accounts.ListHardware().SequenceEqual(original.Skip(1)));
        Require(accounts.Remove(new HashSet<Guid> { extra }) == 1);
        Require(accounts.ListHardware().Single() == original[2] && accounts.Load().Any(x => x.Id == third));
        accounts.Add(Profile(1), "", fixture.Online);
        Require(accounts.ListHardware().All(x => x.Id != original[0].Id));
    }

    private static void HardwareDialogOpensDuringCheck()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "角色", fixture.Online);
        var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = false;
        using var form = new HardwareForm(fixture.Setup, accounts, accounts.Load().Single(profile => profile.Id == id),
            (_, cancellation) =>
            {
                entered = true;
                return prepared.Task.WaitAsync(cancellation);
            }) { Opacity = 0, ShowInTaskbar = false };

        DriveDialog(() => form.ShowDialog(), child => child == form, child =>
        {
            var refresh = Find<Button>(child, "refreshDma");
            var save = Find<Button>(child, "saveProfile");
            var probe = Find<Button>(child, "checkHardware");
            Require(entered && child.Visible && !prepared.Task.IsCompleted && !save.Enabled && !probe.Enabled);
            var uiProcessed = false;
            child.BeginInvoke(() => uiProcessed = true);
            PumpUntil(() => uiProcessed);
            prepared.SetResult(true);
            PumpUntil(() => refresh.Enabled && save.Enabled && probe.Enabled);
        });
    }

    private static void HardwareDialogRunningReadOnly()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "角色", fixture.Online);
        var account = accounts.Load().Single();
        var hardware = fixture.Setup.Load().Single();
        var accountJson = File.ReadAllText(fixture.AccountsPath);
        var hardwareJson = File.ReadAllText(fixture.Path);
        fixture.Devices.FailDiscovery = true;
        using var form = new HardwareForm(fixture.Setup, accounts, account,
            (_, _) => Task.FromResult(false), (_, _) => throw new Exception("只读页面不能读取角色"))
            { Opacity = 0, ShowInTaskbar = false };
        DriveDialog(() => form.ShowDialog(), child => child == form, child =>
        {
            PumpUntil(() => Find<Label>(child, "hardwareMessage").Text.Contains("只读"));
            Require(child.Visible && Find<TextBox>(child, "profileName").Text == account.Name);
            Require(Find<ComboBox>(child, "dmaReadEndpoint").Text == hardware.DmaReadEndpoint);
            Require(Find<ComboBox>(child, "dmaDevice").Text == hardware.DmaName);
            Require(Find<Label>(child, "deviceNote").Text.Contains("只读"));
            Require(Find<TextBox>(child, "kmBoxIp").Text == hardware.KmBox.IpAddress);
            foreach (var name in new[] { "profileName", "dmaDevice", "dmaReadEndpoint", "kmBoxIp", "kmBoxPort", "kmBoxMac",
                "refreshDma", "checkHardware", "saveProfile" })
                Require(!child.Controls.Find(name, true).Single().Enabled);
            Find<Button>(child, "saveProfile").PerformClick();
            Find<Button>(child, "checkHardware").PerformClick();
            Require(File.ReadAllText(fixture.AccountsPath) == accountJson && File.ReadAllText(fixture.Path) == hardwareJson);
        });
    }

    private static void AccountCredentialCompatibility()
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        File.WriteAllText(fixture.AccountsPath, JsonSerializer.Serialize(new
        {
            version = 1,
            profiles = new[] { new { id, name = "旧配置", characterName = "", hardwareProfileId = (Guid?)null } }
        }));
        var accounts = fixture.NewAccounts();
        var original = accounts.Load().Single();
        Require(original.GameLoginAccount == "" && original.ProtectedGameLoginPassword == "");
        var syntheticPassword = "local-project-test-" + Guid.NewGuid().ToString("N");
        accounts.SaveSettings(id, "旧配置", "  test-login  ", syntheticPassword);
        var updated = accounts.Load().Single();
        Require(updated.GameLoginAccount == "test-login"
            && updated.ProtectedGameLoginPassword.Length > 0
            && !File.ReadAllText(fixture.AccountsPath).Contains(syntheticPassword, StringComparison.Ordinal));
        Require(fixture.Passwords.Unprotect(updated.ProtectedGameLoginPassword) == syntheticPassword);
        accounts.SaveSettings(id, "改名", "test-login", null);
        Require(accounts.Load().Single().ProtectedGameLoginPassword == updated.ProtectedGameLoginPassword);
        accounts.SaveSettings(id, "改名", "test-login", "");
        Require(accounts.Load().Single().ProtectedGameLoginPassword == "");
        Expect<InvalidOperationException>(() => fixture.Passwords.Unprotect("invalid-ciphertext"));
    }

    private static void AccountCreationRollback()
    {
        using var fixture = new Fixture();
        var original = fixture.Setup.Save(Profile(1), fixture.Online).Single();
        var accountStore = new BlockAccountWriteStore(fixture.AccountsPath);
        var accounts = new AccountSetup(accountStore, fixture.Setup, fixture.Passwords);
        foreach (var draft in new[] { Profile(1) with { DmaReadEndpoint = "4" }, Profile(2) })
        {
            try
            {
                Expect<UnauthorizedAccessException>(() => accounts.Add(draft, "", fixture.Online));
            }
            finally
            {
                if (Directory.Exists(fixture.AccountsPath))
                    Directory.Delete(fixture.AccountsPath);
            }
            Require(accounts.Load().Count == 0 && fixture.Setup.Load().Single() == original);
        }
    }

    private static void AccountDeviceRoleSave()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "原角色", fixture.Online, "test-account", "fixture-password");
        var originalAccount = accounts.Load().Single();
        var originalHardware = fixture.Setup.Load().Single();
        var next = Profile(2) with { DmaReadEndpoint = "5" };

        using (File.Open(fixture.AccountsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Expect<IOException>(() => accounts.SaveDeviceRole(id, "新账号备注", "新角色", next, fixture.Online));
        }
        Require(SameAccount(accounts.Load().Single(), originalAccount) && fixture.Setup.Load().Single() == originalHardware);

        accounts.SaveDeviceRole(id, "新账号备注", "新角色", next, fixture.Online);
        var editedHardware = fixture.Setup.Load().Single();
        var editedAccount = accounts.Load().Single();
        Require(editedHardware.Id == originalHardware.Id && editedHardware.DmaBindingKey == next.DmaBindingKey
            && editedHardware.DmaReadEndpoint == "fpga://devindex=5");
        Require(SameAccount(editedAccount, originalAccount with { Name = "新账号备注", CharacterName = "新角色" }));

        var spare = fixture.Setup.Save(Profile(3), fixture.Online).Single(x => x.Id != editedHardware.Id);
        var offline = fixture.Online with { Devices = [] };
        Expect<InvalidOperationException>(() => accounts.Add(spare, "", offline));
        accounts.SaveDeviceRole(id, editedAccount.Name, null, spare, offline);
        Require(accounts.Load().Single() is { CharacterName: "新角色" } offlineAccount &&
            offlineAccount.HardwareProfileId == spare.Id && fixture.Setup.Load().Contains(editedHardware));
        var other = accounts.Add(editedHardware with { Name = "另一个账号" }, "", fixture.Online);
        accounts.SaveDeviceRole(id, editedAccount.Name, null, editedHardware, fixture.Online);
        Require(accounts.Load().Single(x => x.Id == id).HardwareProfileId == spare.Id);
        Require(accounts.Load().Single(x => x.Id == other).HardwareProfileId == editedHardware.Id);
        accounts.SaveDeviceRole(id, editedAccount.Name, null, null, offline);
        Require(accounts.Load().Single(x => x.Id == id) is { HardwareProfileId: null, CharacterName: "新角色" }
            && fixture.Setup.Load().Any(x => x.Id == spare.Id));
    }

    private static void AccountSettingsOpensQuickly()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var account = accounts.Add(Profile(1), "角色甲", fixture.Online);
        var paths = new WowDataPaths(fixture.Root);
        accounts.SaveConfiguration(account, "", new() { Mode = HuntMode.Free, HunterEnabled = true },
            new JsonAccountSchemeStore(paths.AccountSchemes));
        var workspace = new ConsoleWorkspace(fixture.Root, paths, new ProductConfiguration(), new FakeAccountRuntime());
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        using var manager = new AccountManagerForm(accounts, fixture.Setup, workspace) { ShowInTaskbar = false, Opacity = 0 };
        manager.Show();

        var grid = Find<DataGridView>(manager, "accountList");
        PumpUntil(() => grid.Rows.Count == 1 && Find<Label>(manager, "accountStatus").Text == "账号配置已载入。");
        var click = typeof(DataGridView).GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var settingsCell = new DataGridViewCellEventArgs(grid.Columns["settings"].Index, 0);
        var elapsed = new TimeSpan[4];
        for (var attempt = 0; attempt < elapsed.Length; attempt++)
        {
            var clock = Stopwatch.StartNew();
            click.Invoke(grid, [settingsCell]);
            using var dialog = System.Windows.Forms.Application.OpenForms.OfType<AccountSettingsForm>().Single();
            elapsed[attempt] = clock.Elapsed;
            dialog.Opacity = 0;
            var mode = Find<ComboBox>(dialog, "hangupMode");
            Require(mode is { Visible: true, Enabled: true, SelectedIndex: (int)HuntMode.Free });
            var login = Find<TextBox>(dialog, "autoLoginCharacter");
            var distance = Find<NumericUpDown>(dialog, "targetAcquireDistance");
            var modeBounds = mode.RectangleToScreen(mode.ClientRectangle);
            Require(dialog.RectangleToScreen(dialog.ClientRectangle).Contains(modeBounds) &&
                login.RectangleToScreen(login.ClientRectangle).Bottom <= modeBounds.Top &&
                distance.RectangleToScreen(distance.ClientRectangle).Left >= modeBounds.Right);
            Require(Find<TabPage>(dialog, "skillSettingsPage").Controls.Count == 0);
            Require(Find<TabPage>(dialog, "monsterAvoidancePage").Controls.Count == 0);
            Require(Find<TabPage>(dialog, "rhythmPage").Controls.Count == 0);
            Require(dialog.Controls.Find("restLongMax", true).Length == 0);
            dialog.Close();
        }

        var reopenMedian = elapsed.Skip(1).Order().ElementAt(1);
        Console.WriteLine($"Settings opened in {elapsed[0].TotalMilliseconds:F0} ms; reopen median {reopenMedian.TotalMilliseconds:F0} ms.");
        if (elapsed[0] >= TimeSpan.FromMilliseconds(500) || reopenMedian >= TimeSpan.FromMilliseconds(250))
            throw new InvalidOperationException("The account settings page took too long to show.");
    }

    private static void AccountSettingsHasNoMonsterAllowlist()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var account = accounts.Add(Profile(1), "角色甲", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        using var form = new AccountSettingsForm(accounts.Load().Single(x => x.Id == account), accounts, schemes);
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            var basicPage = Find<TabPage>(dialog, "basicHuntSettingsPage");
            Require(basicPage.Controls.Find("targetNames", searchAllChildren: true).Length == 0);
        });
    }

    private static void AccountSettingsHasNoCombatJump()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "角色甲", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacy = JsonSerializer.Deserialize<AccountAutomationSettings>("""{"jumpAssist":true,"contestMonster":true}""", json)!;
        accounts.SaveConfiguration(id, "", legacy, schemes);
        var saved = accounts.Load().Single(account => account.Id == id);
        using var form = new AccountSettingsForm(saved, accounts, schemes);
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            Require(dialog.Controls.Find("jumpAssist", searchAllChildren: true).Length == 0);
            Require(Find<CheckBox>(dialog, "contestMonster").Checked);
        });
        Require(!JsonSerializer.SerializeToElement(saved.Automation, json).TryGetProperty("jumpAssist", out _));
    }

    private static void SelectRecordedRoute(Form dialog, string page)
    {
        Find<TabControl>(dialog, "accountSettingsTabs").SelectTab("pathSettingsPage");
        Find<TabControl>(dialog, "pathSettingsTabs").SelectTab(page);
    }

    private static void AccountSettingsFlow()
    {
        // The preceding modeless window tests can tear down the UI context. Keep it alive for pending form callbacks.
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var source = accounts.Add(Profile(1) with { Name = "账号甲" }, "角色甲", fixture.Online);
        var destination = accounts.Add(Profile(2) with { Name = "账号乙" }, "角色乙", fixture.Online);

        InSettings(source, dialog =>
        {
            var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
            Require(tabs.TabPages.Cast<TabPage>().Select(page => page.Name).SequenceEqual(
                ["huntSettingsPage", "maintenanceSettingsPage", "careSettingsPage", "skillSettingsPage", "mouseMotionPage", "specialSettingsPage", "pathSettingsPage"
#if WOW_LOCAL_AUCTION
                , "auctionScanPage"
#endif
            ]));
            Require(tabs.TabPages.Cast<TabPage>().Skip(1).All(page => !page.HasChildren)
                && !Find<TabPage>(dialog, "targetSettingsPage").HasChildren);
            tabs.SelectTab("specialSettingsPage");
            Require(Find<CheckBox>(dialog, "deathStopEnabled").Checked);
            Require(Find<NumericUpDown>(dialog, "deathStopMinutes").Value == 30);
            Require(Find<NumericUpDown>(dialog, "deathStopCount").Value == 2);
#if WOW_LOCAL_AUCTION
            tabs.SelectTab("auctionScanPage");
            Require(Find<TextBox>(dialog, "auctionItem").Text == "魔纹布");
            var grid = Find<DataGridView>(dialog, "auctionMaterials");
            Require(grid.Columns.Count == 3 && grid.ScrollBars == ScrollBars.Vertical);
            Require(Find<ListBox>(dialog, "auctionCategories").SelectedItem?.ToString() == "布料");
            Find<NumericUpDown>(dialog, "auctionSilver").Value = 3;
            Find<NumericUpDown>(dialog, "auctionCopper").Value = 84;
            var timeoutSlider = Find<TrackBar>(dialog, "auctionTimeout");
            Require(timeoutSlider.Minimum == 1 && timeoutSlider.Value == 2 && timeoutSlider.Maximum == 60);
            timeoutSlider.Value = 20;
            Find<CheckBox>(dialog, "auctionRetryUncharged").Checked = true;
            Find<NumericUpDown>(dialog, "auctionQuantity").Value = 10;
#endif
            tabs.SelectTab("specialSettingsPage");
            Find<ComboBox>(dialog, "playerStrategy").SelectedIndex = (int)NearbyPlayerStrategy.Logout;
            Find<NumericUpDown>(dialog, "playerRadius").Value = 89;
            Find<NumericUpDown>(dialog, "reentrySeconds").Value = 7;
            Find<NumericUpDown>(dialog, "deathStopMinutes").Value = 15;
            Find<NumericUpDown>(dialog, "deathStopCount").Value = 3;
            tabs.SelectedIndex = 0;
            var mode = Find<ComboBox>(dialog, "hangupMode");
            var savedSchemes = Find<ComboBox>(dialog, "savedAccountSchemes");
            Require(mode.SelectedIndex == (int)HuntMode.Free && Find<NumericUpDown>(dialog, "targetAcquireDistance").Value == 40);
            mode.SelectedIndex = (int)HuntMode.Stationary;
            Require(tabs.TabPages.ContainsKey("pathSettingsPage"));
            var basePage = Find<TabPage>(dialog, "basicHuntSettingsPage");
            Require(basePage.PointToClient(savedSchemes.PointToScreen(Point.Empty)).X >= basePage.ClientSize.Width / 2 &&
                savedSchemes.PointToScreen(Point.Empty).X > mode.PointToScreen(Point.Empty).X + mode.Width);
            Require(dialog.Controls.Find("openReviveRoute", true).Length == 0);
            var stationaryRadius = Find<NumericUpDown>(dialog, "stationaryRadius");
            var pathRadius = Find<NumericUpDown>(dialog, "pathRadius");
            Require(mode.Items.Cast<string>().SequenceEqual(["原地打怪", "多点打怪", "自由打怪"])
                && stationaryRadius.Visible && !pathRadius.Visible);
            Require(!Find<CheckBox>(dialog, "autoHuntEnabled").Checked);
            Find<CheckBox>(dialog, "autoHuntEnabled").Checked = true;
            var equip = Find<CheckBox>(dialog, "autoEquipEnabled");
            var equipLevel = Find<NumericUpDown>(dialog, "autoEquipLevelLimit");
            Require(equip is { Checked: false, Visible: true } && equipLevel is { Enabled: false, Value: 30 });
            equip.Checked = true;
            Require(equipLevel.Enabled);
            equipLevel.Value = 23;
            Require(dialog.Controls.Find("hunterEnabled", true).Length == 0);
            var limitPet = Find<CheckBox>(dialog, "petLevelLimitEnabled");
            var petLevel = Find<NumericUpDown>(dialog, "petLevelLimit");
            Require(!limitPet.Checked && !petLevel.Enabled);
            limitPet.Checked = true;
            Require(petLevel.Enabled);
            petLevel.Value = 14;
            Require(Find<Label>(dialog,"automaticClassHint").Visible);
            foreach (var name in new[] { "petSummonKey", "petReviveKey", "petAttackKey" })
                Require(dialog.Controls.Find(name, true).Length == 0 && dialog.Controls.Find(name + "Label", true).Length == 0);
            stationaryRadius.Value = 46;
            mode.SelectedIndex = 1;
            Require(!stationaryRadius.Visible && pathRadius.Visible && dialog.Controls.Find("pathReachDistance", true).Length == 0 && Find<Button>(dialog, "addHuntArea").Visible);
            pathRadius.Value = 61;
            mode.SelectedIndex = (int)HuntMode.Free;
            Require(!stationaryRadius.Visible && !pathRadius.Visible &&
                Find<NumericUpDown>(dialog, "freeLevelsBelow") is { Visible: true, Value: 2 } &&
                Find<NumericUpDown>(dialog, "freeLevelsAbove") is { Visible: true, Value: 2 });
            mode.SelectedIndex = 0;
            Require(stationaryRadius.Value == 46);
            mode.SelectedIndex = 1;
            Require(pathRadius.Value == 61);
            Find<TextBox>(dialog, "accountSchemeName").Text = "离线样例";

            SelectRecordedRoute(dialog, "reviveRoutePage");
            var pathTabs = Find<TabControl>(dialog, "pathSettingsTabs");
            Require(pathTabs.SelectedTab?.Name == "reviveRoutePage");
            pathTabs.SelectTab("pathDiagnosticsPage");
            Require(Find<TextBox>(dialog, "cameraYawPixelsPerDegree") is { Visible: true, Text: "" } &&
                Find<TextBox>(dialog, "cameraPitchPixelsPerDegree") is { Visible: true, Text: "" });
            Find<TextBox>(dialog, "cameraYawPixelsPerDegree").Text = "8";
            Find<TextBox>(dialog, "cameraPitchPixelsPerDegree").Text = "7.5";
            pathTabs.SelectTab("reviveRoutePage");
            Find<TextBox>(dialog, "reviveRouteName").Text = "复活样例";
            AddPoint(dialog, "reviveRoute", 0, 0, 0);
            AddPoint(dialog, "reviveRoute", 3, 4, 12);
            var points = Find<DataGridView>(dialog, "reviveRoutePoints");
            Require(points.Rows.Count == 2 && Convert.ToDouble(points.Rows[1].Cells["SegmentDistance"].Value) == 13);
            pathTabs.SelectedIndex = 1;
            Find<TextBox>(dialog, "huntRouteName").Text = "巡逻样例";
            AddPoint(dialog, "huntRoute", 1.25m, 2, 3);
            Find<Button>(dialog, "openObstacleSettings").PerformClick();
            Require(pathTabs.SelectedTab?.Name == "obstaclePage");
            Find<CheckBox>(dialog, "obstacleEnabled").Checked = true;
            Find<NumericUpDown>(dialog, "obstaclePrecision").Value = 2.45m;
            var segments = Find<DataGridView>(dialog, "obstacleSegments");
            Find<Button>(dialog, "obstacleAddSegment").PerformClick();
            segments.Rows[0].Cells["obstacleEndY"].Value = 3m;
            Find<Button>(dialog, "obstacleAddSegment").PerformClick();
            Find<Button>(dialog, "obstacleDeleteSegment").PerformClick();
            Require(segments.Rows.Count == 1);
            Save(dialog);
        });

        var sourceSettings = accounts.Load().Single(x => x.Id == source).Automation;
        Require(sourceSettings is { LogoutNearPlayers: true, PlayerRadius: 89, ReentrySeconds: 7 });
#if WOW_LOCAL_AUCTION
        Require(sourceSettings.AuctionScan == new AuctionScanSettings("魔纹布", 384, TimeoutSeconds: 20, Quantity: 10, RetryUncharged: true));
#endif
        Require(sourceSettings.DeathStop is { Enabled: true, Minutes: 15, Count: 3 });
        Require(sourceSettings.AutoEquip is { Enabled: true, LevelLimit: 23 });
        Require(sourceSettings.AutoHuntEnabled && sourceSettings.Mode == HuntMode.Path && sourceSettings.StationaryRadius == 46 && sourceSettings.PathRadius == 61
            && sourceSettings.CameraCalibration == new CameraTurnCalibration(8, 7.5m) { PrecisionTurning = true });
        Require(sourceSettings.HunterEnabled);
        Require(sourceSettings.ReviveRoute.Points.SequenceEqual([new(0, 0, 0), new(3, 4, 12)])
            && sourceSettings.HuntRoute.Points.SequenceEqual([new(1.25m, 2, 3)])
            && sourceSettings.Obstacle is { Enabled: true, Precision: 2.45m }
            && sourceSettings.Obstacle.Segments.SequenceEqual([new(0, 0, 1, 3)]));

        InSettings(destination, dialog =>
        {
            var choices = Find<ComboBox>(dialog, "savedAccountSchemes");
            PumpUntil(() => choices.Items.Count == 1);
            Require(choices.Items.Count == 1 && choices.GetItemText(choices.Items[0]) == "离线样例");
            choices.SelectedIndex = 0;
            Find<Button>(dialog, "loadAccountScheme").PerformClick();
            PumpUntil(() => Find<ComboBox>(dialog, "hangupMode").SelectedIndex == 1);
            Require(Find<ComboBox>(dialog, "hangupMode").SelectedIndex == 1
                && Find<CheckBox>(dialog, "autoHuntEnabled").Checked
                && accounts.Load().Single(x => x.Id == destination).SchemeName == "");
            Require(!Find<TabControl>(dialog, "accountSettingsTabs").TabPages.ContainsKey("identitySettingsPage") &&
                dialog.Text.Contains("账号乙"));
        });
        Require(accounts.Load().Single(x => x.Id == destination).Automation.Mode == HuntMode.Free);
        InSettings(destination, dialog =>
        {
            PumpUntil(() => Find<ComboBox>(dialog, "savedAccountSchemes").Items.Count == 1);
            Find<ComboBox>(dialog, "savedAccountSchemes").SelectedIndex = 0;
            Find<Button>(dialog, "loadAccountScheme").PerformClick();
            PumpUntil(() => Find<Button>(dialog, "saveAccountSettings").Enabled);
            Require(!Find<TabPage>(dialog, "pathSettingsPage").HasChildren);
            Save(dialog);
        });
        InSettings(destination, dialog =>
        {
            Require(Find<ComboBox>(dialog, "hangupMode").SelectedIndex == 1
                && Find<TextBox>(dialog, "accountSchemeName").Text == "离线样例");
            Require(Find<CheckBox>(dialog, "petLevelLimitEnabled").Checked &&
                Find<NumericUpDown>(dialog, "petLevelLimit").Value == 14);
            Require(dialog.Controls.Find("hunterEnabled", true).Length == 0);
            Require(Find<CheckBox>(dialog, "autoEquipEnabled").Checked &&
                Find<NumericUpDown>(dialog, "autoEquipLevelLimit") is { Enabled: true, Value: 23 });
            SelectRecordedRoute(dialog, "huntRoutePage");
            Require(Find<TextBox>(dialog, "huntRouteName").Text == "巡逻样例"
                && Find<DataGridView>(dialog, "huntRoutePoints").Rows.Count == 1);
            Find<Button>(dialog, "openObstacleSettings").PerformClick();
            Require(Find<CheckBox>(dialog, "obstacleEnabled").Checked
                && Find<DataGridView>(dialog, "obstacleSegments").Rows.Count == 1);
            Find<TabControl>(dialog, "pathSettingsTabs").SelectTab("pathDiagnosticsPage");
            Require(Find<TextBox>(dialog, "cameraYawPixelsPerDegree").Text == "8" &&
                Find<TextBox>(dialog, "cameraPitchPixelsPerDegree").Text == "7.5");
            Find<TextBox>(dialog, "cameraYawPixelsPerDegree").Text = "0";
            Find<Button>(dialog, "saveAccountSettings").PerformClick();
            Require(!((AccountSettingsForm)dialog).HasSaved &&
                Find<Label>(dialog, "accountSettingsStatus").Text.Contains("0.1 至 100"));
            Find<TextBox>(dialog, "cameraYawPixelsPerDegree").Clear();
            Save(dialog);
        });
        Require(accounts.Load().Single(x => x.Id == destination).Automation.CameraCalibration == new CameraTurnCalibration(null, 7.5m) { PrecisionTurning = true });

        void InSettings(Guid id, Action<Form> edit)
        {
            using var form = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes);
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, edit);
        }

        static void AddPoint(Form dialog, string prefix, decimal x, decimal y, decimal z)
        {
            Find<NumericUpDown>(dialog, prefix + "X").Value = x;
            Find<NumericUpDown>(dialog, prefix + "Y").Value = y;
            Find<NumericUpDown>(dialog, prefix + "Z").Value = z;
            Find<Button>(dialog, prefix + "AddPoint").PerformClick();
        }

        static void Save(Form dialog)
        {
            Find<Button>(dialog, "saveAccountSettings").PerformClick();
            PumpUntil(() => ((AccountSettingsForm)dialog).HasSaved && Find<Button>(dialog, "saveAccountSettings").Enabled);
            Require(Find<Label>(dialog, "accountSettingsStatus").Text.Contains("已保存"));
        }
    }

    private static void ThemedMessageFlow()
    {
        using var owner = new Form { Opacity = 0, ShowInTaskbar = false };
        owner.Show();
        var result = DialogResult.None;
        DriveDialog(() => result = ThemedMessage.Show(owner, "删除此配置？", "确认操作",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2),
            dialog => dialog.Name == "themedMessageDialog", dialog =>
            {
                var yes = Find<RoundedButton>(dialog, "messageYes");
                var no = Find<RoundedButton>(dialog, "messageNo");
                Require(dialog.BackColor == SettingsPalette.Page && dialog.AcceptButton == no &&
                    yes.BackColor == SettingsPalette.Primary && no.BackColor == SettingsPalette.Input);
                no.PerformClick();
            });
        Require(result == DialogResult.No);

        DriveDialog(() => result = ThemedMessage.Show(owner, "保存更改？", "确认操作", MessageBoxButtons.YesNoCancel),
            dialog => dialog.Name == "themedMessageDialog", dialog =>
            {
                var cancel = Find<RoundedButton>(dialog, "messageCancel");
                Require(dialog.CancelButton == cancel);
                cancel.PerformClick();
            });
        Require(result == DialogResult.Cancel);
    }

    private static void CoordinateNavigationFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var start = new HuntRoutePoint(-358.464m, -2553.405m, 95.786m);
        var destination = new HuntRoutePoint(-351.4m, -2553.4m, 95.8m);
        var current = start;
        var rejectPlan = false;
        var globalDirectory = Path.Combine(fixture.Root, "shared-game");
        CoordinateNavigationRequest? submitted = null;
        using var dialog = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes,
            readRoutePosition: _ => Task.FromResult(new RoutePosition(1, current, DateTimeOffset.UtcNow)),
            navigate: (request, progress, token) =>
            {
                submitted = request;
                if (rejectPlan)
                {
                    progress.Report(new("正在规划", PlanningStart: new(1, current, DateTimeOffset.UtcNow)));
                    return Task.FromException(new InvalidOperationException("没有地面路线。"));
                }
                var alreadyThere = request.Destination == start;
                progress.Report(new("已规划", new(1, start, alreadyThere ? [] : [destination], alreadyThere ? 0 : 7.1)));
                return request.Walk ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
            }, readNavigationDirectory: () => globalDirectory, showManualNavigation: true) { ShowInTaskbar = false, Opacity = 0 };
        dialog.Show();
        // Free hunting hides path diagnostics. Select a mode with that page before checking tab order.
        Find<ComboBox>(dialog, "hangupMode").SelectedIndex = (int)HuntMode.Stationary;
        Find<RadioButton>(dialog, "smoothNavigation").PerformClick();
        var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
        Require(tabs.TabPages.Cast<TabPage>().Select(page => page.Name).SequenceEqual(
            ["huntSettingsPage", "coordinateNavigationPage", "maintenanceSettingsPage", "careSettingsPage", "skillSettingsPage", "mouseMotionPage", "specialSettingsPage", "pathSettingsPage"
#if WOW_LOCAL_AUCTION
                , "auctionScanPage"
#endif
            ]));
        tabs.SelectTab("pathSettingsPage");
        Find<TabControl>(dialog, "pathSettingsTabs").SelectTab("pathDiagnosticsPage");
        Find<TextBox>(dialog, "cameraPitchPixelsPerDegree").Text = "7.5";
        tabs.SelectTab("coordinateNavigationPage");
        Require(tabs.SelectedTab?.Text == "寻路");
        var x = Find<TextBox>(dialog, "navigationX");
        var y = Find<TextBox>(dialog, "navigationY");
        var z = Find<TextBox>(dialog, "navigationZ");
        var status = Find<Label>(dialog, "navigationStatus");
        var preview = Find<Button>(dialog, "navigationPreview");
        var directory = Find<TextBox>(dialog, "navigationClientDirectory");
        Require(directory.ReadOnly && directory.Text == globalDirectory);
        Find<Button>(dialog, "navigationReadPosition").PerformClick();
        Require(x.Text == "-358.464" && y.Text == "-2553.405" && z.Text == "95.786");
        preview.PerformClick();
        PumpUntil(() => status.Text == "角色已在目标附近。" && preview.Enabled);
        Require(Find<TextBox>(dialog, "navigationWaypoints").TextLength == 0);
        x.Text = "-351.4";
        y.Text = "-2553.4";
        z.Text = "95.8";
        globalDirectory = Path.Combine(fixture.Root, "updated-shared-game");
        preview.PerformClick();
        PumpUntil(() => status.Text == "路线预览已生成。" && preview.Enabled);
        Require(submitted is { Walk: false, CameraCalibration: null, SmoothNavigation: null } && submitted.Destination == destination &&
            submitted.ClientDirectory == globalDirectory && directory.Text == globalDirectory &&
            Find<TextBox>(dialog, "navigationWaypoints").Text.Contains("-351.4"));

        Find<Button>(dialog, "navigationWalk").PerformClick();
        Require(submitted is { Walk: true, SmoothNavigation: true, CameraCalibration: { YawPixelsPerDegree: null, PitchPixelsPerDegree: 7.5m } } && !x.Enabled);
        tabs.SelectTab("pathSettingsPage");
        Require(tabs.SelectedTab?.Name == "coordinateNavigationPage");
        Find<Button>(dialog, "navigationStop").PerformClick();
        PumpUntil(() => status.Text == "已停止。" && x.Enabled);
        tabs.SelectTab("huntSettingsPage");
        Find<RadioButton>(dialog, "preciseNavigation").PerformClick();
        tabs.SelectTab("coordinateNavigationPage");
        Find<Button>(dialog, "navigationWalk").PerformClick();
        Require(submitted is { Walk: true, SmoothNavigation: false } && !x.Enabled);
        Find<Button>(dialog, "navigationStop").PerformClick();
        PumpUntil(() => status.Text == "已停止。" && x.Enabled);
        current = new(-355.125m, -2551.75m, 96.2m);
        Find<Button>(dialog, "navigationReadPosition").PerformClick();
        Require(x.Text == "-355.125" && y.Text == "-2551.75" && z.Text == "96.2" &&
            status.Text == "当前位置已填入 XYZ。" && Find<TextBox>(dialog, "navigationWaypoints").TextLength == 0);
        current = new(-411.151m, -2646.62m, 96.223m);
        rejectPlan = true;
        preview.PerformClick();
        PumpUntil(() => status.Text == "没有地面路线。" && preview.Enabled);
        Require(Find<Label>(dialog, "navigationPosition").Text.Contains("X -411.151") && x.Text == "-355.125");
        dialog.Close();
    }

    private static void AccountRadarFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var accountId = accounts.Add(Profile(1), "", fixture.Online);
        var paths = new WowDataPaths(fixture.Root);
        var store = new JsonNavigationRadarStore(paths.RadarMaps, 71139);
        var schemes = new JsonAccountSchemeStore(paths.AccountSchemes);
        var retainedRoute = new HuntRouteSettings { Name = "原有复活路径", MapId = 1, Points = [new(1, 2, 3), new(4, 5, 6)] };
        accounts.SaveConfiguration(accountId, "", new() { ReviveRoute = retainedRoute }, schemes);
        var location = new RoutePosition(1, new(-40, -50, 20), DateTimeOffset.UtcNow);
        var globalDirectory = Path.Combine(fixture.Root, "shared-game");
        string? scannedDirectory = null;
        CoordinateNavigationRequest? walked = null;
        var wall = new Wow.Core.Radar.RadarWall(new(-44, -50, 20), new(-44, -48, 20));
        store.SaveAsync(store.Load(1) with { Walls = [wall] }, default).GetAwaiter().GetResult();
        var presets = new JsonFreeHuntPointStore(paths.FreeHuntPoints);
        var otherMapPoint = presets.Save("猎人6级", new(0, new(123, -456, 12)));
        using var settings = new AccountSettingsForm(accounts.Load().Single(account => account.Id == accountId), accounts,
            schemes, readRoutePosition: _ => Task.FromResult(location), radarMaps: store,
            navigate: (request, progress, _) =>
            {
                walked = request;
                progress.Report(new("规划完成", Route: new(location.MapId, location.Point, [request.Destination], 5)));
                progress.Report(new("已确认角色停稳。", Movement: new(1, 1, 0,
                    new(location.MapId, request.Destination, DateTimeOffset.UtcNow))));
                return Task.CompletedTask;
            },
            inspectRadar: (directory, center, _, _, _, _, _) =>
            {
                scannedDirectory = directory;
                return Task.FromResult(new Wow.Core.Radar.RadarScene(center.MapId, [], [], [], [], false));
            }, readNavigationDirectory: () => globalDirectory, freeHuntPoints: presets)
            { ShowInTaskbar = false, Opacity = 0 };
        settings.Show();
        var tabs = Find<TabControl>(settings, "accountSettingsTabs");
        Require(!tabs.TabPages.ContainsKey("coordinateNavigationPage"));
        tabs.SelectTab("pathSettingsPage");
        Find<TabControl>(settings, "pathSettingsTabs").SelectTab("obstaclePage");
        CheckRadar(Find<Button>(settings, "obstacleOpenRadar"));
        Require(Find<CheckBox>(settings, "obstacleEnabled").Checked);
        tabs.SelectTab("huntSettingsPage");
        var mode = Find<ComboBox>(settings, "hangupMode");
        Require(tabs.TabPages.ContainsKey("pathSettingsPage"));
        mode.SelectedIndex = (int)HuntMode.Free;
        Require(tabs.TabPages.ContainsKey("pathSettingsPage") && settings.Controls.Find("openHuntRoute", true).Length == 0);
        var presetChoices = Find<ComboBox>(settings, "freeHuntPresetChoices");
        PumpUntil(() => presetChoices.Items.Count == 2 && presetChoices.Enabled);
        var pointCard = Find<Control>(settings, "freeHuntPresetCard");
        Require(pointCard.Visible && !Find<Button>(settings, "saveFreeHuntPreset").Enabled &&
            pointCard.PointToScreen(Point.Empty).X >= mode.PointToScreen(new Point(mode.Width, 0)).X &&
            pointCard.Right <= pointCard.Parent!.ClientSize.Width);
        var hunter = Find<Label>(settings, "automaticClassHint");
        var hunterRow = hunter.Parent!;
        var freeStartLabel = Find<Label>(settings, "freeHuntStartLabel");
        var radarStart = Find<Button>(settings, "pickFreeHuntStart");
        Require(hunterRow.PointToScreen(Point.Empty).Y >= pointCard.PointToScreen(new Point(0, pointCard.Height)).Y &&
            hunterRow.PointToScreen(Point.Empty).Y >= freeStartLabel.PointToScreen(new Point(0, freeStartLabel.Height)).Y &&
            freeStartLabel.PointToScreen(Point.Empty).Y >= radarStart.PointToScreen(new Point(0, radarStart.Height)).Y);
        Require(hunter.Visible && hunterRow.Controls.Count == 1 && hunter.Right <= hunterRow.ClientSize.Width);
        var nameInput = Find<TextBox>(settings, "freeHuntPresetName");
        Require(nameInput.TextAlign == HorizontalAlignment.Center && nameInput.AccessibleName == UiText.Get("挂机点名称"));
        var presetName = SettingsFieldFrame(nameInput);
        var savePreset = Find<Button>(settings, "saveFreeHuntPreset");
        Require(presetName.Parent == savePreset.Parent && presetName.Right <= savePreset.Left &&
            savePreset.Right <= savePreset.Parent!.ClientSize.Width && presetName.Top < savePreset.Bottom && savePreset.Top < presetName.Bottom);
        UsePreset(otherMapPoint.Name);
        Require(Find<Label>(settings, "freeHuntStartLabel").Text.Contains("地图 0") && Find<Button>(settings, "clearFreeHuntStart").Enabled);
        Find<Button>(settings, "clearFreeHuntStart").PerformClick();
        Require(presetChoices.SelectedIndex == 0 && !Find<Button>(settings, "saveFreeHuntPreset").Enabled);
        Require(settings.Controls.Find("freeHuntClientDirectory", true).Length == 0);
        scannedDirectory = null;
        globalDirectory = Path.Combine(fixture.Root, "updated-shared-game");
        Find<NumericUpDown>(settings, "freeLevelsBelow").Value = 1;
        var pick = Find<Button>(settings, "pickFreeHuntStart");
        HuntRoutePoint? selectedPoint = null;
        UseRadar(pick, dialog =>
        {
            var canvas = Find<NavigationRadarCanvas>(dialog, "navigationRadarCanvas");
            PumpUntil(() => canvas.Enabled && scannedDirectory is not null);
            Require(scannedDirectory == globalDirectory);
            Require(Find<CheckBox>(dialog, "radarObstacleEnabled").Checked);
            var apply = Find<Button>(dialog, "radarApplyGoal");
            var walk = Find<Button>(dialog, "radarWalk");
            Require(!apply.Enabled && walk.Visible && !walk.Enabled);
            NavigationRadarTests.Click(canvas, new(canvas.Width / 2 + 35, canvas.Height / 2));
            PumpUntil(() => apply.Enabled && walk.Enabled);
            selectedPoint = canvas.Goal;
            Require(selectedPoint is { } selected && selected.Y < location.Point.Y && walked is null);
            walk.PerformClick();
            PumpUntil(() => walked is { Walk: true } && canvas.Player == selectedPoint && walk.Enabled);
            Require(walked is { } request && request.Destination == selectedPoint && request.ClientDirectory == globalDirectory &&
                request.ExpectedMapId == location.MapId &&
                canvas.Route.SequenceEqual([selectedPoint!.Value]));
            apply.PerformClick();
        });
        Require(Find<Button>(settings, "clearFreeHuntStart").Enabled);
        Find<TextBox>(settings, "freeHuntPresetName").Text = "猎人1级";
        Find<Button>(settings, "saveFreeHuntPreset").PerformClick();
        PumpUntil(() => tabs.Enabled && presetChoices.Items.OfType<SavedFreeHuntPoint>().Any(point => point.Name == "猎人1级"));
        Require(presets.Load().Single(point => point.Name == "猎人1级").ToStart() == new FreeHuntStart(location.MapId, selectedPoint!.Value));
        UsePreset("猎人6级");
        UsePreset("猎人1级");
        var save = Find<Button>(settings, "saveAccountSettings");
        save.PerformClick();
        PumpUntil(() => settings.HasSaved && save.Enabled);
        Require(accounts.Load().Single(account => account.Id == accountId).Automation is
            { Mode: HuntMode.Free, Obstacle.Enabled: true, FreeHunt.LevelsBelow: 1, FreeHunt.Start: { } start, ReviveRoute: { } revive } &&
            start.MapId == location.MapId && start.Point == selectedPoint && revive.Name == retainedRoute.Name &&
            revive.Points.SequenceEqual(retainedRoute.Points));
        mode.SelectedIndex = (int)HuntMode.Path;
        Require(tabs.TabPages.ContainsKey("pathSettingsPage") && !presetChoices.Visible);
        Find<Button>(settings, "addHuntArea").PerformClick();
        Find<Button>(settings, "addHuntArea").PerformClick();
        UseRadar(Find<Button>(settings, "huntArea0Map"), dialog =>
        {
            var canvas = Find<NavigationRadarCanvas>(dialog, "navigationRadarCanvas");
            PumpUntil(() => canvas.Enabled);
            Find<Button>(settings, "huntArea1Map").PerformClick();
            NavigationRadarTests.Click(canvas, new(canvas.Width / 2 + 20, canvas.Height / 2));
            var apply = Find<Button>(dialog, "radarApplyGoal");
            PumpUntil(() => apply.Enabled);
            apply.PerformClick();
            Require(Find<ComboBox>(settings, "huntArea0Point").Text == "选择坐标点" &&
                Find<ComboBox>(settings, "huntArea1Point").Text != "选择坐标点");
        });
        SelectRecordedRoute(settings, "reviveRoutePage");
        Require(tabs.SelectedTab?.Name == "pathSettingsPage" &&
            Find<TabControl>(settings, "pathSettingsTabs").SelectedTab?.Name == "reviveRoutePage");
        settings.Close();

        void UsePreset(string name)
        {
            var preset = presetChoices.Items.OfType<SavedFreeHuntPoint>().Single(point => point.Name == name);
            presetChoices.SelectedIndex = presetChoices.Items.IndexOf(preset);
            typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(presetChoices, [EventArgs.Empty]);
        }

        void UseRadar(Button open, Action<NavigationRadarForm> use)
        {
            open.PerformClick();
            var radar = settings.OwnedForms.OfType<NavigationRadarForm>().Single();
            Require(!radar.Modal && settings.Enabled);
            open.PerformClick();
            Require(settings.OwnedForms.OfType<NavigationRadarForm>().Single() == radar);
            use(radar);
            radar.Close();
            PumpUntil(() => radar.IsDisposed);
        }

        void CheckRadar(Button open) => UseRadar(open, dialog =>
        {
            var canvas = Find<NavigationRadarCanvas>(dialog, "navigationRadarCanvas");
            PumpUntil(() => canvas.Enabled && scannedDirectory is not null);
            Find<CheckBox>(dialog, "radarObstacleEnabled").Checked = true;
            Require(canvas.Walls.SequenceEqual(new[] { wall }) && canvas.Player == location.Point &&
                scannedDirectory == globalDirectory);
        });
    }

    private static void StatusSkillSettingsCompatibility()
    {
        var old = JsonSerializer.Deserialize<AccountSkillSettings>("""{"Enabled":true}""")!.Normalize();
        var configured = JsonSerializer.Deserialize<AccountSkillSettings>("""
            {"Enabled":true,"Status":[{"SpellId":13165,"Name":"雄鹰守护","Timing":1,"AuraId":0},
                {"SpellId":13165,"Name":"重复","Timing":2,"AuraId":1},
                {"SpellId":3045,"Name":"测试技能","Timing":0,"AuraId":70001}]}
            """)!.Normalize();
        using var oldJson = JsonDocument.Parse(JsonSerializer.Serialize(old));
        using var saved = JsonDocument.Parse(JsonSerializer.Serialize(configured));
        Require(oldJson.RootElement.TryGetProperty("Status", out var empty) && empty.GetArrayLength() == 0);
        Require(saved.RootElement.TryGetProperty("Status", out var rows) && rows.GetArrayLength() == 2);
        Require(rows[0].GetProperty("Timing").GetInt32() == 1 && rows[1].GetProperty("AuraId").GetUInt32() == 70001);
        Require(configured.HasWork && !old.HasWork && !(configured with { Enabled = false }).HasWork);
    }

    private static void StatusSkillSettingsFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var catalog = new SkillCatalog(1, [new(13165, "雄鹰守护", false), new(3045, "测试技能", false)],
            [new(8, false, SkillBarActionKind.Spell, 13165, ["D8"]), new(9, false, SkillBarActionKind.Spell, 3045, ["D9"])]);
        using (var dialog = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes,
            readSkills: _ => Task.FromResult(catalog)) { ShowInTaskbar = false, Opacity = 0 })
        {
            dialog.Show();
            OpenStatus(dialog);
            var grid = Find<DataGridView>(dialog, "statusSkillsGrid");
            var tree = Find<TreeView>(dialog, "skillCandidates");
            Find<Button>(dialog, "refreshSkills").PerformClick();
            PumpUntil(() => tree.Nodes.Count == 3);
            foreach (var skill in new[] { 13165u, 13165u, 3045u })
            {
                tree.SelectedNode = tree.Nodes[0].Nodes.Cast<TreeNode>().Single(n => ((LearnedSkill)n.Tag!).SpellId == skill);
                Find<Button>(dialog, "statusAddSkill").PerformClick();
            }
            Require(grid.Rows.Count == 2 && grid.Columns["timing"] is DataGridViewComboBoxColumn { Items.Count: 3 });
            grid.Rows[0].Cells["timing"].Value = CareTiming.AfterCombat;
            grid.Rows[1].Cells["timing"].Value = CareTiming.InCombat;
            grid.Rows[1].Cells["aura"].Value = "70001";
            catalog = catalog with { Slots = catalog.Slots.SetItem(0, catalog.Slots[0] with { Keys = ["F8"] }) };
            Find<Button>(dialog, "refreshConfiguredSkills").PerformClick();
            PumpUntil(() => Convert.ToString(grid.Rows[0].Cells["skill"].Value)?.Contains("[F8]") == true);
            Require(Equals(grid.Rows[0].Cells["skill"].Value, "雄鹰守护  [F8]"));
            Find<CheckBox>(dialog, "skillRotationEnabled").Checked = true;
            Find<TextBox>(dialog, "accountSchemeName").Text = "状态技能测试";
            var save = Find<Button>(dialog, "saveAccountSettings");
            var previous = SynchronizationContext.Current;
            try
            {
                if (previous is not WindowsFormsSynchronizationContext)
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                save.PerformClick();
                PumpUntil(() => dialog.HasSaved && save.Enabled);
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            dialog.Close();
        }

        var saved = accounts.Load().Single(x => x.Id == id);
        Require(saved.Automation.HasSkillWork && schemes.Load().Single().Settings.HasSkillWork);
        using var reopened = new AccountSettingsForm(saved, accounts, schemes) { ShowInTaskbar = false, Opacity = 0 };
        reopened.Show();
        OpenStatus(reopened);
        var rows = Find<DataGridView>(reopened, "statusSkillsGrid").Rows;
        Require(rows.Count == 2 && Equals(rows[0].Cells["timing"].Value, CareTiming.AfterCombat) &&
            Equals(rows[1].Cells["timing"].Value, CareTiming.InCombat) && Equals(rows[1].Cells["aura"].Value, "70001"));
        reopened.Close();

        static void OpenStatus(AccountSettingsForm dialog)
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectTab("skillSettingsPage");
            System.Windows.Forms.Application.DoEvents();
            var groups = Find<TabControl>(dialog, "skillGroups");
            Require(groups.TabPages.ContainsKey("statusSkillsPage"));
            groups.SelectTab("statusSkillsPage");
            System.Windows.Forms.Application.DoEvents();
        }
    }

    private static void RogueSettingsFlow()
    {
        var initial = UiText.Language;
        try
        {
            foreach (var language in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = language;
                if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                using var fixture = new Fixture();
                var accounts = fixture.NewAccounts();
                var id = accounts.Add(Profile(1), "", fixture.Online);
                var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
                var catalog = new SkillCatalog(1, [new(1752, "邪恶攻击", false), new(2098, "刺骨", false), new(5171,"切割",false)],
                    [new(2,false,SkillBarActionKind.Spell,1752,["D2"]),new(3,false,SkillBarActionKind.Spell,2098,["D3"])]);
                using var dialog = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes,
                    readSkills: _ => Task.FromResult(catalog)) { ShowInTaskbar = false, Opacity = 0 };
                dialog.Show();
                Require(dialog.Controls.Find("hunterEnabled",true).Length == 0);
                Find<TabControl>(dialog,"accountSettingsTabs").SelectTab("skillSettingsPage");
                System.Windows.Forms.Application.DoEvents();
                Find<Button>(dialog,"refreshSkills").PerformClick();
                PumpUntil(() => Find<TreeView>(dialog,"skillCandidates").Nodes.Count == 3);
                var button = Find<Button>(dialog,"rogueSettings");
                Require(button.Visible && button.Right <= button.Parent!.ClientSize.Width);
                var visited = false;
                DriveDialog(button.PerformClick, modal => modal.Name == "rogueDialog", modal =>
                {
                    var finish = Find<NumericUpDown>(modal,"rogueFinish");
                    Require(modal.Width >= 480 && finish.Visible && finish.Width >= 50 &&
                        modal.ClientRectangle.Contains(modal.RectangleToClient(finish.RectangleToScreen(finish.ClientRectangle))));
                    finish.Value = 3;
                    visited = modal.Height <= Screen.FromControl(modal).WorkingArea.Height;
                    Find<Button>(modal,"saveAccountEdit").PerformClick();
                });
                Require(visited);
                Find<CheckBox>(dialog,"skillRotationEnabled").Checked = true;
                Find<TextBox>(dialog,"accountSchemeName").Text = "盗贼";
                var save = Find<Button>(dialog, "saveAccountSettings");
                var previous = SynchronizationContext.Current;
                try
                {
                    if (previous is not WindowsFormsSynchronizationContext)
                        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                    save.PerformClick();
                    PumpUntil(() => dialog.HasSaved && save.Enabled);
                }
                finally { SynchronizationContext.SetSynchronizationContext(previous); }
                var skills = schemes.Load().Single().Settings.Skills;
                Require(skills.Rogue.FinishAt == 3 && skills.Priority.Count == 0);
                dialog.Close();
            }
        }
        finally { UiText.Language = initial; }
    }

    private static void HunterMeleeSkillSettingsFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var catalog = new SkillCatalog(1, [new(2973, "猛禽一击", false), new(1495, "猫鼬撕咬", false)],
            [new(4, false, SkillBarActionKind.Spell, 2973, ["D4"]), new(5, false, SkillBarActionKind.Spell, 1495, ["D5"])]);
        using (var dialog = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes,
            readSkills: _ => Task.FromResult(catalog)) { ShowInTaskbar = false, Opacity = 0 })
        {
            dialog.Show();
            Require(dialog.Controls.Find("hunterEnabled", true).Length == 0);
            Find<CheckBox>(dialog, "autoHuntEnabled").Checked = true;
            OpenMeleeTab(dialog);
            var tree = Find<TreeView>(dialog, "skillCandidates");
            Find<Button>(dialog, "refreshSkills").PerformClick();
            PumpUntil(() => tree.Nodes.Count == 3);
            var learned = tree.Nodes[0].Nodes.Cast<TreeNode>().ToDictionary(node => ((LearnedSkill)node.Tag!).SpellId);
            var melee = Find<ListBox>(dialog, "skillMeleeList");
            foreach (var spell in new[] { 2973u, 1495u })
            {
                tree.SelectedNode = learned[spell];
                Find<Button>(dialog, "meleeAddSkill").PerformClick();
            }
            Find<Button>(dialog, "meleeUpSkill").PerformClick();
            var groups = Find<TabControl>(dialog, "skillGroups");
            Require(groups.TabCount == 4 && groups.SelectedIndex == 1 &&
                groups.SelectedTab?.Name == "hunterMeleeSkillsPage");
            Require(melee.Items.Cast<ConfiguredSkill>().Select(skill => skill.SpellId).SequenceEqual([1495u, 2973u]));
            Require(Find<ListBox>(dialog, "skillPriorityList").Items.Count == 0);
            catalog = catalog with { Slots = catalog.Slots.SetItem(0, catalog.Slots[0] with { Keys = ["F8"] }) };
            Find<Button>(dialog, "refreshConfiguredSkills").PerformClick();
            PumpUntil(() => melee.GetItemText(melee.Items[1])?.Contains("[F8]") == true);
            Require(melee.GetItemText(melee.Items[1]) == "猛禽一击  [F8]");
            Find<CheckBox>(dialog, "skillRotationEnabled").Checked = true;
            Find<TextBox>(dialog, "accountSchemeName").Text = "近战测试";
            var save = Find<Button>(dialog, "saveAccountSettings");
            // DoEvents may leave a plain context. Keep the save callback on the UI thread until the form is idle.
            var previous = SynchronizationContext.Current;
            try
            {
                if (previous is not WindowsFormsSynchronizationContext)
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                save.PerformClick();
                PumpUntil(() => dialog.HasSaved && save.Enabled);
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            dialog.Close();
        }
        var saved = accounts.Load().Single(x => x.Id == id);
        Require(saved.Automation is { HasSkillWork: true, Skills.Priority.Count: 0 } &&
            schemes.Load().Single().Settings.Skills.Melee.Select(skill => skill.SpellId).SequenceEqual([1495u, 2973u]));
        using var reopened = new AccountSettingsForm(saved, accounts, schemes) { ShowInTaskbar = false, Opacity = 0 };
        reopened.Show();
        OpenMeleeTab(reopened);
        Require(Find<ListBox>(reopened, "skillMeleeList").Items.Cast<ConfiguredSkill>().Select(skill => skill.SpellId)
            .SequenceEqual([1495u, 2973u]));
        reopened.Close();

        static void OpenMeleeTab(AccountSettingsForm dialog)
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectTab("skillSettingsPage");
            System.Windows.Forms.Application.DoEvents();
            var groups = Find<TabControl>(dialog, "skillGroups");
            Require(groups.TabCount == 4 && groups.TabPages.ContainsKey("disabledSkillsPage") && groups.TabPages[1].Name == "hunterMeleeSkillsPage");
            groups.SelectTab("hunterMeleeSkillsPage");
            System.Windows.Forms.Application.DoEvents();
        }
    }

    private static void SkillSettingsFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var catalog = new SkillCatalog(1, [new(3044, "奥术射击", false), new(1978, "毒蛇钉刺", false), new(7371, "冲锋", true),
                new(9001, "技能 #9001", false)],
            [new(2, false, SkillBarActionKind.Spell, 3044, ["D2"]), new(3, false, SkillBarActionKind.Spell, 1978, ["D3"]),
                new(4, true, SkillBarActionKind.PetSpell, 7371, ["Ctrl+D4"])]);
        using (var dialog = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes,
            readSkills: _ => Task.FromResult(catalog)) { ShowInTaskbar = false, Opacity = 0 })
        {
            dialog.Show();
            OpenSkillTab(dialog);
            var tree = Find<TreeView>(dialog, "skillCandidates");
            Find<Button>(dialog, "refreshSkills").PerformClick();
            PumpUntil(() => tree.Nodes.Count == 3);
            var learned = tree.Nodes[0].Nodes.Cast<TreeNode>().ToDictionary(node => ((LearnedSkill)node.Tag!).SpellId);
            Require(learned[3044].Text == "奥术射击  [2]");
            var mode = Find<ComboBox>(dialog, "skillSelectionMode");
            Require(mode.SelectedIndex == 0);
            mode.SelectedIndex = 2;
            var skillTabs = Find<TabControl>(dialog, "skillGroups");
            skillTabs.SelectTab("disabledSkillsPage");
            tree.SelectedNode = learned[1978];
            Find<Button>(dialog, "disabledAddSkill").PerformClick();
            skillTabs.SelectedIndex = 0;
            Require(tree.Nodes[2].Nodes[0].Text == "冲锋  [Ctrl+4]");
            Require(tree.Nodes[1].Nodes[0].Text == UiText.Get("未知技能"));
            tree.SelectedNode = learned[3044];
            Find<Button>(dialog, "priorityAddSkill").PerformClick();
            tree.SelectedNode = learned[1978];
            Find<Button>(dialog, "priorityAddSkill").PerformClick();
            Find<Button>(dialog, "priorityUpSkill").PerformClick();
            Find<Button>(dialog, "openingAddSkill").PerformClick();
            tree.SelectedNode = tree.Nodes[2].Nodes[0];
            Find<Button>(dialog, "priorityAddSkill").PerformClick();
            var priority = Find<ListBox>(dialog, "skillPriorityList");
            var opening = Find<ListBox>(dialog, "skillOpeningList");
            Require(priority.Items.Cast<ConfiguredSkill>().Select(rule => rule.SpellId).SequenceEqual([1978u, 3044u]));
            catalog = catalog with
            {
                Slots = catalog.Slots.SetItem(0, catalog.Slots[0] with { Keys = ["Ctrl+D2"] })
                    .SetItem(1, catalog.Slots[1] with { Keys = ["F7"] })
            };
            Find<Button>(dialog, "refreshConfiguredSkills").PerformClick();
            PumpUntil(() => priority.GetItemText(priority.Items[1])?.Contains("[Ctrl+2]") == true);
            Require(priority.GetItemText(priority.Items[1]) == "奥术射击  [Ctrl+2]");
            Require(opening.GetItemText(opening.Items[0]) == "毒蛇钉刺  [F7]");
            catalog = catalog with { Slots = catalog.Slots.SetItem(0, catalog.Slots[0] with { Keys = ["D5"] }) };
            Find<Button>(dialog, "refreshSkills").PerformClick();
            PumpUntil(() => priority.GetItemText(priority.Items[1])?.Contains("[5]") == true);
            Find<CheckBox>(dialog, "skillRotationEnabled").Checked = true;
            Find<CheckBox>(dialog, "openingSkillsEnabled").Checked = true;
            Find<CheckBox>(dialog, "openingReleaseAll").Checked = true;
            Find<TextBox>(dialog, "accountSchemeName").Text = "技能测试";
            var save = Find<Button>(dialog, "saveAccountSettings");
            save.PerformClick();
            PumpUntil(() => dialog.HasSaved && save.Enabled);
            dialog.Close();
        }
        var saved = accounts.Load().Single(x => x.Id == id);
        Require(saved.Automation.Skills is { HasWork: true, OpeningEnabled: true, ReleaseAllOpening: true }
            && schemes.Load().Single().Settings.Skills.Opening.Single().SpellId == 1978);
        using var reopened = new AccountSettingsForm(saved, accounts, schemes) { ShowInTaskbar = false, Opacity = 0 };
        reopened.Show();
        Require(!Find<TabPage>(reopened, "skillSettingsPage").HasChildren);
        Find<Button>(reopened, "saveAccountSettings").PerformClick();
        PumpUntil(() => reopened.HasSaved && Find<Button>(reopened, "saveAccountSettings").Enabled);
        Require(reopened.HasSaved && accounts.Load().Single(x => x.Id == id).Automation.Skills.Priority
            .Select(skill => skill.SpellId).SequenceEqual([1978u, 3044u]));
        OpenSkillTab(reopened);
        Require(Find<ComboBox>(reopened, "skillSelectionMode").SelectedIndex == 2 &&
            Find<ListBox>(reopened, "disabledSkillList").Items.Cast<ConfiguredSkill>().Single().SpellId == 1978);
        Require(Find<ListBox>(reopened, "skillPriorityList").Items.Cast<ConfiguredSkill>().Select(rule => rule.SpellId)
            .SequenceEqual([1978u, 3044u]));
        reopened.Close();

        static void OpenSkillTab(AccountSettingsForm dialog)
        {
            var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
            tabs.SelectedTab = tabs.TabPages["skillSettingsPage"];
            System.Windows.Forms.Application.DoEvents();
        }
    }

    private static void MonsterSettingsFlow()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "", fixture.Online);
        var otherId = accounts.Add(Profile(2), "", fixture.Online);
        var routes = new JsonSharedRouteStore(paths.SharedRoutes);
        var filters = new JsonSharedMonsterFilters(paths.SharedMonsterFilters);
        var defaults = filters.Load();
        Require(defaults.SequenceEqual(["兔子", "鹿", "奶牛", "猫", "绵羊"]));
        filters.Save(defaults, []);
        Require(new JsonSharedMonsterFilters(paths.SharedMonsterFilters).Load().Count == 0);
        var account = accounts.Load().Single(x => x.Id == id);
        Require(accounts.Load().All(profile => profile.PointMouseMovement == Wow.Core.Input.PointMouseMovementMode.Natural));
        Require(account.Automation is
        {
            Mode: HuntMode.Free, TargetAcquireDistance: 40, HunterEnabled: true,
            EnableLoot: true, KeepRightMouseDown: true, FreeHunt: { LevelsBelow: 2, LevelsAbove: 2 },
            Maintenance.BagFilter: { SellWhiteEquipment: true, SellGreenEquipment: true, Keep: ["剥皮小刀", "矿工锄"] },
            Care.Rest: { Enabled: true, BelowHealth: 80, ResumeHealth: 90 }
        });
        var north = routes.Save(new("北线", 1, [new(1, 2, 3)], null), null);
        routes.Save(new("南线", 1, [new(4, 5, 6)], null), null);
        var samples = new[] { "甲怪", "乙怪", "乙怪", "丙怪" }
            .Select((name, index) => new NearbyMonster(Guid.NewGuid(), (uint)index + 1, name)).ToArray();

        InSettings(id, dialog =>
        {
            var current = Find<ComboBox>(dialog, "currentMonsters");
            Find<Button>(dialog, "refreshCurrentMonsters").PerformClick();
            PumpUntil(() => current.Items.Count == 3);
            PumpUntil(() => Find<Button>(dialog, "addMonsterPriority").Enabled);
            current.SelectedItem = "甲怪";
            PumpUntil(() => Find<Button>(dialog, "addMonsterFilter").Enabled);
            Find<Button>(dialog, "addMonsterFilter").PerformClick();
            WaitForEdit(dialog);
            Require(filters.Load().SequenceEqual(["甲怪"]));

            Find<Button>(dialog, "addMonsterPriority").PerformClick();
            WaitForEdit(dialog);
            Require(Find<Label>(dialog, "currentMonsterStatus").Text.Contains("已被过滤"));
            current.SelectedItem = "乙怪";
            Find<Button>(dialog, "addMonsterPriority").PerformClick();
            WaitForEdit(dialog);
            Find<ComboBox>(dialog, "hangupMode").SelectedIndex = (int)HuntMode.Free;
            Find<TextBox>(dialog, "accountSchemeName").Text = "自由优先";
            Find<Button>(dialog, "saveAccountSettings").PerformClick();
            PumpUntil(() => ((AccountSettingsForm)dialog).HasSaved);
            WaitForEdit(dialog);
            var saved = accounts.Load().Single(account => account.Id == id).Automation;
            var run = AccountRunConfiguration.FromLocal(saved, routes, filters);
            Require(saved.Mode == HuntMode.Free && run.RevivePriorities.SequenceEqual(["甲怪", "乙怪"]));
            Require(new JsonAccountSchemeStore(paths.AccountSchemes).Load().Single().Settings.UnboundMonsterPriorities!
                .SequenceEqual(["甲怪", "乙怪"]));
            Require(run.ExcludedMonsters.SequenceEqual(["甲怪"]));
            Require(routes.Load().All(route => route.MonsterKillPriorities.Length == 0));
        });

        InSettings(id, dialog =>
        {
            PumpUntil(() => Find<ListBox>(dialog, "monsterKillPriorities").Items.Count == 2);
            Find<ComboBox>(dialog, "hangupMode").SelectedIndex = (int)HuntMode.Stationary;
            var current = Find<ComboBox>(dialog, "currentMonsters");
            Find<Button>(dialog, "refreshCurrentMonsters").PerformClick();
            PumpUntil(() => current.Items.Count == 3);
            SetRoute(dialog, north.Name);
            Require(Find<ListBox>(dialog, "monsterKillPriorities").Items.Count == 0);
            current.SelectedItem = "乙怪";
            Find<Button>(dialog, "addMonsterPriority").PerformClick();
            WaitForEdit(dialog);
            current.SelectedItem = "丙怪";
            Find<Button>(dialog, "addMonsterPriority").PerformClick();
            WaitForEdit(dialog);
            Find<Button>(dialog, "moveMonsterPriorityUp").PerformClick();
            WaitForEdit(dialog);
            Require(routes.Load().Single(x => x.Name == north.Name).MonsterKillPriorities.SequenceEqual(["丙怪", "乙怪"]));
            var selected = MonsterSelection.OrderEligible(["甲怪", "乙怪", "乙怪", "丙怪"], filters.Load(), ["丙怪", "乙怪"]);
            Require(selected.SequenceEqual(["丙怪", "乙怪"]));
            routes.Save(north with { Points = [new(7, 8, 9)] }, north);
            Require(routes.Load().Single(x => x.Name == north.Name).MonsterKillPriorities.SequenceEqual(["丙怪", "乙怪"]));
            Expect<InvalidOperationException>(() => routes.SaveMonsterKillPriorities(north.Name, [], ["甲怪"]));
            Expect<InvalidOperationException>(() => filters.Save([], ["乙怪"]));
        });

        InSettings(otherId, dialog =>
        {
            Find<ComboBox>(dialog, "hangupMode").SelectedIndex = (int)HuntMode.Stationary;
            var excluded = Find<ListBox>(dialog, "monsterFilters");
            PumpUntil(() => excluded.Items.Count == 1);
            Require(excluded.Items.Cast<string>().SequenceEqual(["甲怪"]));
            Require(Find<ListBox>(dialog, "monsterKillPriorities").Items.Count == 0);
            SetRoute(dialog, "南线");
            Require(Find<ListBox>(dialog, "monsterKillPriorities").Items.Count == 0);
            SetRoute(dialog, north.Name);
            Require(Find<ListBox>(dialog, "monsterKillPriorities").Items.Cast<string>().SequenceEqual(["丙怪", "乙怪"]));
            Find<Button>(dialog, "clearMonsterPriorities").PerformClick();
            WaitForEdit(dialog);
            excluded.SelectedIndex = 0;
            Find<Button>(dialog, "removeMonsterFilter").PerformClick();
            WaitForEdit(dialog);
            Require(routes.Load().All(x => x.MonsterKillPriorities.Length == 0) && filters.Load().Count == 0);
        });

        var language = UiText.Language;
        try
        {
            foreach (var currentLanguage in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = currentLanguage;
                filters.Save(filters.Load(), ["鹿", "长毛科多兽"]);
                InSettings(id, dialog =>
                {
                    var list = Find<ListBox>(dialog, "monsterFilters");
                    var query = Find<TextBox>(dialog, "monsterFilterKeyword");
                    var add = Find<Button>(dialog, "addMonsterKeyword");
                    PumpUntil(() => list.Items.Count == 2);
                    Require(query.Visible && add.Visible && !add.Enabled &&
                        add.RectangleToScreen(add.ClientRectangle).Bottom <= list.PointToScreen(Point.Empty).Y);
                    query.Text = " 科多兽 ";
                    Require(list.Items.Count == 1 && !Find<Button>(dialog, "clearMonsterFilters").Enabled);
                    add.PerformClick();
                    WaitForEdit(dialog);
                    Require(filters.Load().SequenceEqual(["鹿", "长毛科多兽", "*科多兽*"]));
                    add.PerformClick();
                    WaitForEdit(dialog);
                    Require(list.Items.Count == 2 && list.SelectedItem?.ToString() == "*科多兽*");
                    Find<Button>(dialog, "removeMonsterFilter").PerformClick();
                    WaitForEdit(dialog);
                    query.Clear();
                    Require(list.Items.Cast<string>().SequenceEqual(["鹿", "长毛科多兽"]) &&
                        filters.Load().SequenceEqual(["鹿", "长毛科多兽"]));
                });
            }
        }
        finally { UiText.Language = language; }
        Require(MonsterSelection.OrderEligible(["鹿", "麋鹿", "老科多兽", "Wild Kodo", "兔子"],
            new[] { "鹿", "*科多兽*", "*kodo*" }, ["老科多兽", "Wild Kodo", "兔子"]).SequenceEqual(["兔子", "麋鹿"]));

        void InSettings(Guid accountId, Action<Form> edit)
        {
            using var form = new AccountSettingsForm(accounts.Load().Single(account => account.Id == accountId),
                accounts, new JsonAccountSchemeStore(paths.AccountSchemes), sharedRoutes: routes, monsterFilters: filters,
                readMonsters: _ => Task.FromResult(samples));
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                ChooseMonstersTab(dialog);
                edit(dialog);
            });
        }

        static void ChooseMonstersTab(Form dialog)
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedIndex = 0;
            Find<TabControl>(dialog, "huntSettingsTabs").SelectedTab = Find<TabPage>(dialog, "targetSettingsPage");
        }

        static void SetRoute(Form dialog, string name)
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "pathSettingsPage");
            Find<TabControl>(dialog, "pathSettingsTabs").SelectedIndex = 0;
            var available = Find<ComboBox>(dialog, "reviveRouteSharedRoutes");
            available.SelectedItem = available.Items.Cast<SharedRoute>().Single(route => route.Name == name);
            PumpUntil(() => available.Enabled && Find<TextBox>(dialog, "reviveRouteName").Text == name);
            ChooseMonstersTab(dialog);
            PumpUntil(() => Find<Label>(dialog, "monsterPriorityPath").Text == "绑定复活路径 · " + name);
        }

        static void WaitForEdit(Form dialog) => PumpUntil(() => Find<Button>(dialog, "saveAccountSettings").Enabled);
    }

    private static void AccountRouteRecordingFlow()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "", fixture.Online);
        var routes = new JsonSharedRouteStore(paths.SharedRoutes);
        var scenarios = new Queue<Func<CancellationToken, Task<RoutePosition>>>([
            _ => Sample(0, new(1, 2, 3)), _ => Sample(0, new(1, 2, 4)), _ => Sample(1, new(8, 8, 8)),
            _ => Sample(0, new(5, 6, 7)), async token => { await Task.Delay(Timeout.Infinite, token); throw new InvalidOperationException(); }
        ]);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RouteExecutionRequest? startedRoute = null;
        using var form = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts,
            new JsonAccountSchemeStore(paths.AccountSchemes), token => scenarios.Dequeue()(token), routes, paths.Config,
            async (request, _, token) =>
            {
                startedRoute = request;
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { await cleaned.Task; }
            });
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            SelectRecordedRoute(dialog, "reviveRoutePage");
            Find<TextBox>(dialog, "reviveRouteName").Text = "录制样例";
            var append = Find<Button>(dialog, "reviveRouteAppendCurrent");
            var grid = Find<DataGridView>(dialog, "reviveRoutePoints");
            append.PerformClick();
            PumpUntil(() => grid.Rows.Count == 1);
            Require(grid.Rows[0].Cells["Z"].Value is 3m);
            append.PerformClick();
            append.PerformClick();
            Require(grid.Rows.Count == 1);
            Find<Button>(dialog, "reviveRouteReadPosition").PerformClick();
            Require(Find<NumericUpDown>(dialog, "reviveRouteZ").Value == 7 && grid.Rows[0].Cells["Z"].Value is 3m);
            Find<Button>(dialog, "reviveRouteInsertBeforePoint").PerformClick();
            Require(grid.Rows.Count == 2 && grid.Rows[0].Cells["Z"].Value is 7m);
            Find<Button>(dialog, "reviveRouteUndo").PerformClick();
            Require(grid.Rows.Count == 1 && grid.Rows[0].Cells["Z"].Value is 3m);
            append.PerformClick();
            Require(!append.Enabled);
            Find<Button>(dialog, "reviveRouteCancelPositionRead").PerformClick();
            PumpUntil(() => append.Enabled);
            Require(grid.Rows.Count == 1);
            Find<Button>(dialog, "reviveRouteSaveRoute").PerformClick();
            PumpUntil(() => Find<Button>(dialog, "reviveRouteSaveRoute").Enabled);
            Require(routes.Load().Single() is { Name: "录制样例", MapId: 0 });
            var execute = Find<Button>(dialog, "reviveRouteExecute");
            execute.PerformClick();
            Require(execute.Text == "停止路径" && !grid.Enabled && !append.Enabled &&
                startedRoute is { Route.Name: "录制样例", ReachDistance: 5, FromStart: false });
            Find<TabControl>(dialog, "pathSettingsTabs").SelectedIndex = 1;
            Require(Find<TabControl>(dialog, "pathSettingsTabs").SelectedIndex == 0);
            execute.PerformClick();
            Require(execute.Text == "停止中…" && !execute.Enabled);
            cleaned.SetResult();
            PumpUntil(() => execute.Text == "执行路径" && execute.Enabled);
            Find<TabControl>(dialog, "pathSettingsTabs").SelectedIndex = 1;
            Find<ComboBox>(dialog, "huntRouteSharedRoutes").SelectedIndex = 0;
            PumpUntil(() => Find<DataGridView>(dialog, "huntRoutePoints").Rows.Count == 1);
            Require(Find<DataGridView>(dialog, "huntRoutePoints").Rows.Count == 1);
            Find<Button>(dialog, "saveAccountSettings").PerformClick();
            PumpUntil(() => form.HasSaved);
        });
        var settings = accounts.Load().Single().Automation;
        Require(settings.HuntRoute.MapId == 0 && settings.ReviveRoute.MapId == 0
            && settings.HuntRoute.Points.Single().RecordedAt.HasValue);

        static Task<RoutePosition> Sample(uint map, HuntRoutePoint point) =>
            Task.FromResult(new RoutePosition(map, point, DateTimeOffset.UnixEpoch));
    }

    private static void CleanupRouteFlow()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var library = new JsonSharedRouteStore(paths.CleanupRoutes);
        var routes = new JsonSharedRouteStore(paths.SharedRoutes);
        routes.Save(new("普通路线", 1, [new(4, 5, 6)], null), null);
        var schemes = new JsonAccountSchemeStore(paths.AccountSchemes);
        var merchant = new CleanupNpcBinding(3488, "阿瑟罗克", 1);
        var selections = new Queue<CleanupNpcBinding?>([merchant with { MapId = 0 }, merchant, null, merchant]);
        RouteExecutionRequest? executed = null;
        using (var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes,
                   _ => Task.FromResult(new RoutePosition(1, new(1, 2, 3), DateTimeOffset.UnixEpoch)), routes,
                   runRoute: (request, _, _) => { executed = request; return Task.CompletedTask; }, cleanupRoutes: library,
                   readCleanupNpc: _ => Task.FromResult(selections.Dequeue())))
        {
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                Find<TextBox>(dialog, "accountSchemeName").Text = "带清包路线";
                Find<ComboBox>(dialog, "hangupMode").SelectedIndex = (int)HuntMode.Path;
                SelectRecordedRoute(dialog, "cleanupRoutePage");
                Require(Find<TabControl>(dialog, "pathSettingsTabs").SelectedTab?.Name == "cleanupRoutePage");
                Require(Find<ComboBox>(dialog, "cleanupRouteSharedRoutes").Items.Count == 0);
                Find<TextBox>(dialog, "cleanupRouteName").Text = "去十字路口";
                Find<Button>(dialog, "cleanupRouteAppendCurrent").PerformClick();
                var bind = Find<Button>(dialog, "cleanupRouteBindNpc");
                var clear = Find<Button>(dialog, "cleanupRouteClearNpc");
                var name = Find<TextBox>(dialog, "cleanupRouteNpc");
                var status = Find<Label>(dialog, "cleanupRouteStatus");
                bind.PerformClick();
                Require(name.Text == "未绑定" && status.Text.Contains("地图不同"));
                bind.PerformClick();
                Require(name.Text == merchant.Name && clear.Enabled);
                bind.PerformClick();
                Require(name.Text == merchant.Name && status.Text.Contains("选中一位商人"));
                clear.PerformClick();
                Require(name.Text == "未绑定" && !clear.Enabled);
                bind.PerformClick();
                Find<Button>(dialog, "cleanupRouteSaveRoute").PerformClick();
                PumpUntil(() => status.Text.Contains("已保存路径"));
                Require(routes.Load().Single().Name == "普通路线");
                var saved = library.Load().Single();
                Require(saved.MapId == 1 && saved.CleanupNpc == merchant && saved.Points.Single().X == 1);
                Find<Button>(dialog, "cleanupRouteExecute").PerformClick();
                Require(executed is { Route.Loop: false, Route.ReverseAtEnd: false, Route.StopOnDeath: true } &&
                    executed.Route.CleanupNpc == merchant);
                Find<Button>(dialog, "saveAccountSettings").PerformClick();
                PumpUntil(() => form.HasSaved);
            });
        }

        var profile = accounts.Load().Single();
        Require(profile.Automation.CleanupRoute.CleanupNpc == merchant &&
            schemes.Load().Single().Settings.CleanupRoute.CleanupNpc == merchant);
        using var reopened = new AccountSettingsForm(profile, accounts, schemes, cleanupRoutes: library);
        DriveDialog(() => reopened.ShowDialog(), dialog => dialog == reopened, dialog =>
        {
            SelectRecordedRoute(dialog, "cleanupRoutePage");
            Require(Find<TextBox>(dialog, "cleanupRouteNpc").Text == merchant.Name &&
                Find<TextBox>(dialog, "cleanupRouteName").Text == "去十字路口");
        });
    }

    private static void MaintenanceSettingsFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var merchant = new CleanupNpcBinding(3488, "材料商", 1) { Position = new(110.25m, 210, 12) };
        var repair = new CleanupNpcBinding(3489, "修理工", 1) { Position = new(120, 215, 12), SellsGoods = false, CanRepair = true };
        var arrows = new CleanupNpcBinding(3490, "弓箭商", 1) { Position = new(130, 220, 13) };
        var bagItems = new BagInventory([
            new BagItem(Guid.NewGuid(), 2318, "轻皮", 0, null, 4, 12)
                { Quality = ItemQuality.Common, VendorSellPriceCopper = 10234 },
            new BagItem(Guid.NewGuid(), 2589, "亚麻布", 2, "棕色小包", 3, 4)
                { Quality = ItemQuality.Poor, VendorSellPriceCopper = 17 },
            new(Guid.NewGuid(), 4523, null, 2, "棕色小包", 4, 1),
            new(Guid.NewGuid(), 2318, "轻皮", 3, "白色皮包", 1, 2) { VendorSellPriceCopper = 10234 },
            new(Guid.NewGuid(), 5165, "赤鳞迅猛龙的羽毛", 3, "白色皮包", 2, 1) { HasNoVendorValue = true, VendorSellPriceCopper = 0 },
            new(Guid.NewGuid(), 2901, "矿工锄", 0, null, 1, 1) { VendorSellPriceCopper = 2 },
            new(Guid.NewGuid(), 7005, null, 0, null, 2, 1) { VendorSellPriceCopper = 2 },
            new(Guid.NewGuid(), 6948, "炉石", 0, null, 3, 1) { HasNoVendorValue = true, VendorSellPriceCopper = 0 },
            new(Guid.NewGuid(), 2901, "Mining Pick", 3, "白色皮包", 3, 1) { VendorSellPriceCopper = 2 }
        ]);
        var selections = new Queue<CleanupNpcBinding?>([merchant with { Position = null }, merchant, merchant, repair, arrows, arrows]);
        MaintenanceSettings? saleSettings = null;
        var campStore = new JsonCampNpcStore(new WowDataPaths(fixture.Root).CampNpcs);
        var campNpc = new CampNpc(Guid.NewGuid(), 6726, "萨隆", 1, new(-1770, 3262, 5), CampNpcServices.Flight);
        var scans = 0;
        using (var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes,
                   readCleanupNpc: _ => Task.FromResult(selections.Dequeue()), readInventory: _ => Task.FromResult(bagItems),
                   sellInventory: (settings, _) =>
                   {
                       saleSettings = settings;
                       return Task.FromResult(new MerchantSaleResult(1, [bagItems.Items[1]], [], null)
                       {
                           Repair = RepairOutcome.Repaired, Arrows = ArrowSupplyOutcome.Full, Quiver = new(400, 2), ArrowPurchases = 2
                       });
                    }, scanCampNpcs: _ =>
                    {
                        scans++;
                        return Task.FromResult(campStore.Save([campNpc]));
                    }))
        {
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                Find<TextBox>(dialog, "accountSchemeName").Text = "整备方案";
                var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
                var page = Find<TabPage>(dialog, "maintenanceSettingsPage");
                Require(page.Text == "整备" && !page.HasChildren);
                tabs.SelectedTab = page;
                var left = Find<Panel>(dialog, "maintenanceSettingsLeft");
                var right = Find<Panel>(dialog, "maintenanceSettingsRight");
                var keepMode = Find<RadioButton>(dialog, "maintenanceBagKeepMode");
                var sellMode = Find<RadioButton>(dialog, "maintenanceBagSellMode");
                var discardMode = Find<RadioButton>(dialog, "maintenanceBagDiscardMode");
                var auctionMode = dialog.Controls.Find("maintenanceBagAuctionMode", true).OfType<RadioButton>().SingleOrDefault()
                    ?? throw new InvalidOperationException("背包处理名单缺少拍卖行单选按钮。");
                var bagKeep = Find<DataGridView>(dialog, "maintenanceBagKeep");
                var bagDiscard = Find<DataGridView>(dialog, "maintenanceBagDiscard");
                var bagAuction = Find<DataGridView>(dialog, "maintenanceBagAuction");
                var saleList = Find<DataGridView>(dialog, "maintenanceBagSell");
                var grid = Find<DataGridView>(dialog, "maintenanceInventory");
                var vendorPrice = grid.Columns["vendorPrice"]
                    ?? throw new InvalidOperationException("背包物品缺少商店售价列。");
                Require(vendorPrice.HeaderText == "商店售价" && vendorPrice.ReadOnly &&
                    vendorPrice.DisplayIndex == grid.Columns["item"].DisplayIndex + 1);
                var keyword = dialog.Controls.Find("maintenanceBagKeyword", true).OfType<TextBox>().SingleOrDefault()
                    ?? throw new InvalidOperationException("整备页缺少物品全名输入框。");
                var addKeyword = Find<Button>(dialog, "maintenanceAddBagKeyword");
                Require(left.Right <= right.Left && Math.Abs(left.Top - right.Top) <= 2 &&
                    left.Contains(Find<TextBox>(dialog, "maintenanceCleanupNpc")) &&
                    left.Contains(Find<CheckBox>(dialog, "maintenanceSellWhiteEquipment")) &&
                    right.Contains(keepMode) && right.Contains(saleList) && right.Contains(grid) &&
                    grid.PointToScreen(Point.Empty).Y > saleList.PointToScreen(Point.Empty).Y);
                Require(keepMode.Parent == sellMode.Parent && sellMode.Parent == discardMode.Parent &&
                    discardMode.Parent == auctionMode.Parent && auctionMode.Text == "拍卖行" &&
                    auctionMode.Top == discardMode.Top && auctionMode.Left >= discardMode.Right &&
                    sellMode.Checked && saleList.Visible && addKeyword.Visible && keyword.Visible &&
                    right.RectangleToScreen(right.ClientRectangle).Contains(keyword.RectangleToScreen(keyword.ClientRectangle)) &&
                    keyword.PointToScreen(Point.Empty).X >= addKeyword.PointToScreen(new Point(addKeyword.Width, 0)).X &&
                    !addKeyword.Enabled && !bagKeep.Visible && !bagDiscard.Visible && !bagAuction.Visible);
                keepMode.PerformClick();
                Require(keepMode.Checked && !sellMode.Checked && bagKeep.Visible && !saleList.Visible && addKeyword.Visible && keyword.Visible);
                discardMode.PerformClick();
                Require(discardMode.Checked && !keepMode.Checked && !bagKeep.Visible && bagDiscard.Visible && addKeyword.Visible);
                sellMode.PerformClick();
                Require(sellMode.Checked && !discardMode.Checked && !bagDiscard.Visible && saleList.Visible && addKeyword.Visible);
                var whiteEquip = Find<CheckBox>(dialog, "maintenanceSellWhiteEquipment");
                Require(whiteEquip is { Checked: true, Visible: true });
                var buff = Find<CheckBox>(dialog, "maintenanceCityBuffEnabled");
                var minutes = Find<NumericUpDown>(dialog, "maintenanceCityBuffMinutes");
                var route = Find<CheckBox>(dialog, "maintenanceFixedCity");
                Require(!buff.Enabled && !buff.Checked && minutes is { Enabled: false, Value: 60 });
                route.Checked = true;
                Require(buff.Enabled && !minutes.Enabled);
                buff.Checked = true;
                Require(minutes.Enabled);
                minutes.Value = 47;
                route.Checked = false;
                Require(!buff.Enabled && !minutes.Enabled);
                var discardLevel = Find<NumericUpDown>(dialog, "maintenanceDiscardMinLevel");
                var limitDiscard = Find<CheckBox>(dialog, "maintenanceDiscardMinLevelEnabled");
                var allAuction = Find<CheckBox>(dialog, "maintenanceAllAuction");
                var discounts = new[] { "Poor", "Common", "Uncommon" }.Select(q =>
                    Find<ComboBox>(dialog, "maintenanceDiscount" + q)).ToArray();
                Require(!allAuction.Checked && discounts.All(x => !x.Enabled && x.Items.Count == 21 && x.SelectedIndex == 1));
                allAuction.Checked = true;
                Require(!whiteEquip.Enabled && discounts.All(x => x.Enabled));
                for (int i = 0; i < 3; i++) discounts[i].SelectedIndex = i * 10;
                allAuction.Checked = false;
                Require(whiteEquip.Enabled && whiteEquip.Checked);
                allAuction.Checked = true;
                var autoPoor = Find<CheckBox>(dialog, "maintenanceAutoDiscardPoor");
                Require(autoPoor.Checked && autoPoor.Visible && autoPoor.Enabled);
                autoPoor.Checked = false;
                var stopAfterReturn = Find<CheckBox>(dialog, "maintenanceStopAfterBagHearth");
                Require(!stopAfterReturn.Checked && stopAfterReturn.Visible && stopAfterReturn.Enabled);
                stopAfterReturn.Checked = true;
                Require(limitDiscard.Checked && discardLevel.Value == 4 && discardLevel.Visible && discardLevel.Enabled);
                discardLevel.Value = 5;
                limitDiscard.Checked = false;
                Require(!discardLevel.Enabled);
                Require(Find<CheckBox>(dialog, "maintenanceSellGreenEquipment").Checked);
                Require(BagEntries(bagKeep).SequenceEqual(["剥皮小刀", "矿工锄"]));
                bagKeep.Rows.Clear();
                tabs.SelectedIndex = 0;
                Require(dialog.Controls.Find("hunterEnabled",true).Length == 0);
                tabs.SelectedTab = page;
                Require(Find<Button>(dialog, "maintenanceArrowNpcBind").Enabled);
                var sellNow = Find<Button>(dialog, "maintenanceSellInventory");
                var master = Find<CheckBox>(dialog, "maintenanceEnabled");
                Require(master.Checked);
                master.Checked = false;
                Require(!sellNow.Enabled);
                master.Checked = true;
                Require(sellNow.Enabled && dialog.Controls.Find("maintenanceArrowThreshold", true).Length == 0);
                tabs.SelectedIndex = 0;
                tabs.SelectedTab = page;
                var bindCleanup = Find<Button>(dialog, "maintenanceCleanupNpcBind");
                var cleanup = Find<TextBox>(dialog, "maintenanceCleanupNpc");
                var status = Find<Label>(dialog, "accountSettingsStatus");
                Require(scans == 0 && campStore.Load().Count == 0);
                Find<Button>(dialog, "maintenanceScanCampNpcs").PerformClick();
                Require(scans == 1 && campStore.Load().SequenceEqual([campNpc]) && status.Text.Contains("已保存 1 个 NPC"));
                bindCleanup.PerformClick();
                Require(cleanup.Text == "未绑定" && status.Text.Contains("NPC 坐标"));
                bindCleanup.PerformClick();
                Require(cleanup.Text.Contains(merchant.Name) && cleanup.Text.Contains("地图 1"));

                var bindRepair = Find<Button>(dialog, "maintenanceRepairNpcBind");
                var repairField = Find<TextBox>(dialog, "maintenanceRepairNpc");
                bindRepair.PerformClick();
                Require(repairField.Text == "未绑定" && status.Text.Contains("支持修理"));
                bindRepair.PerformClick();
                Require(repairField.Text.Contains(repair.Name));

                var bindArrows = Find<Button>(dialog, "maintenanceArrowNpcBind");
                var arrowField = Find<TextBox>(dialog, "maintenanceArrowNpc");
                Require(left.Contains(sellNow) && bindArrows.Enabled);
                bindArrows.PerformClick();
                Find<Button>(dialog, "maintenanceArrowNpcClear").PerformClick();
                Require(arrowField.Text == "未绑定");
                bindArrows.PerformClick();
                Require(arrowField.Text.Contains(arrows.Name));
                bagKeep.Rows.Add("弓箭");
                Require(saleList.Rows.Count == 0);
                saleList.Rows.Add("零件");
                saleList.Rows.Add("删除项");
                saleList.Rows.Add("弓箭");
                keyword.Text = "  ";
                Require(!addKeyword.Enabled);
                AddKeyword("  待编辑  ");
                Require(BagEntries(saleList).SequenceEqual(["零件", "删除项", "弓箭", "待编辑"]));
                saleList.CurrentCell = saleList.Rows[3].Cells["item"];
                Require(saleList.BeginEdit(true));
                Require(saleList.EditingControl is TextBox);
                ((TextBox)saleList.EditingControl!).Text = "删除末行";
                Require(saleList.EndEdit() && BagEntries(saleList).SequenceEqual(["零件", "删除项", "弓箭", "删除末行"]));
                saleList.CurrentCell = saleList.Rows[0].Cells["item"];
                RemoveKeyword(saleList, 1);
                Require(BagEntries(saleList).SequenceEqual(["零件", "弓箭", "删除末行"]));
                RemoveKeyword(saleList, 2);
                Require(BagEntries(saleList).SequenceEqual(["零件", "弓箭"]) && status.Text.Contains("有未保存修改"));
                bagDiscard.Rows.Add("破布");
                var refresh = Find<Button>(dialog, "maintenanceRefreshInventory");
                refresh.PerformClick();
                Require(grid.Rows.Cast<DataGridViewRow>().Select(row => row.Cells["item"].Value).SequenceEqual<object?>
                    (["轻皮", "亚麻布", "#4523", "轻皮", "赤鳞迅猛龙的羽毛"]));
                Require(grid.Rows.Count == 5 && Equals(grid.Rows[0].Cells["bag"].Value, "行囊") &&
                    Equals(grid.Rows[0].Cells["slot"].Value, 4) &&
                    Equals(grid.Rows[1].Cells["bag"].Value, "棕色小包") && Equals(grid.Rows[1].Cells["quantity"].Value, 4L));
                Require(grid.Rows.Cast<DataGridViewRow>().Select(row => row.Cells["quality"].Value).SequenceEqual<object?>
                    (["普通（白）", "粗糙（灰）", "未知", "未知", "未知"]));
                Require(grid.Rows.Cast<DataGridViewRow>().Select(row => row.Cells["vendorPrice"].FormattedValue).SequenceEqual<object?>
                    (["1金 2银 34铜", "17铜", "未知", "1金 2银 34铜", "不可出售"]));
                var sell = Find<Button>(dialog, "maintenanceAddSell");
                var discard = Find<Button>(dialog, "maintenanceAddDiscard");
                var keep = Find<Button>(dialog, "maintenanceAddKeep");
                var addToAuction = dialog.Controls.Find("maintenanceAddAuction", true).OfType<Button>().SingleOrDefault()
                    ?? throw new InvalidOperationException("背包物品缺少「加入拍卖行」按钮。");
                Require(addToAuction.Text == "加入拍卖行" && addToAuction.Parent == keep.Parent &&
                    addToAuction.Left >= keep.Right && addToAuction.Top == keep.Top &&
                    addToAuction.Parent!.ClientRectangle.Contains(addToAuction.Bounds));
                Require(grid.Columns[0] is DataGridViewCheckBoxColumn { Name: "checked", ReadOnly: false });
                Require(grid.Rows[2].Cells["checked"].ReadOnly && grid.Rows[2].Cells["item"].ReadOnly);
                Require(grid.Rows[0].Cells["item"].ReadOnly && grid.Rows[0].Cells["quantity"].ReadOnly);
                grid.Rows[4].Selected = true;
                Require(!sell.Enabled && !discard.Enabled && !keep.Enabled && !addToAuction.Enabled);

                var toggle = typeof(DataGridViewCheckBoxCell).GetMethod("OnContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
                void Toggle(int row)
                {
                    var cell = grid.Rows[row].Cells["checked"];
                    grid.CurrentCell = cell;
                    Require(grid.BeginEdit(false));
                    toggle.Invoke(cell, [new DataGridViewCellEventArgs(cell.ColumnIndex, row)]);
                }

                void AssignAndWait(Button button)
                {
                    var selected = grid.Rows.Cast<DataGridViewRow>().Where(row => row.Cells["checked"].Value is true)
                        .Select(row => (string)row.Tag!).Distinct().ToArray();
                    Require(selected.Length > 0);
                    button.PerformClick();
                    PumpUntil(() => tabs.Enabled);
                    Require(form.HasSaved && status.Text.Contains("已自动保存"));
                    var saved = accounts.Load().Single();
                    Require(string.IsNullOrEmpty(saved.SchemeName) && saved.Automation.Maintenance.CleanupNpc is null &&
                        schemes.Load().Count == 0);
                    var filter = saved.Automation.Maintenance.BagFilter;
                    var expected = button == sell ? filter.Sell : button == discard ? filter.Discard :
                        button == keep ? filter.Keep : filter.Auction!;
                    var lists = new[] { filter.Sell, filter.Discard, filter.Keep, filter.Auction ?? [] };
                    Require(!filter.Sell.Contains("零件") && selected.All(item =>
                        expected.Contains(item) && lists.Count(list => list.Contains(item)) == 1));
                }

                Toggle(0);
                Require(sell.Enabled && discard.Enabled && keep.Enabled && addToAuction.Enabled);
                Toggle(0);
                Require(!sell.Enabled && !discard.Enabled && !keep.Enabled);
                Toggle(0);
                Toggle(1);
                Toggle(3);
                grid.Rows[4].Selected = true;
                AssignAndWait(sell);
                Require(sellMode.Checked && BagEntries(saleList).SequenceEqual(["零件", "弓箭", "轻皮", "亚麻布"]));
                Require(!sell.Enabled && !discard.Enabled && !keep.Enabled);

                Toggle(0);
                Toggle(1);
                AssignAndWait(discard);
                Require(discardMode.Checked && BagEntries(bagDiscard).SequenceEqual(["破布", "轻皮", "亚麻布"]) &&
                    BagEntries(saleList).SequenceEqual(["零件", "弓箭"]));

                auctionMode.PerformClick();
                Require(auctionMode.Checked && !discardMode.Checked && bagAuction.Visible && !bagDiscard.Visible);
                var pricing = bagAuction.Columns["auctionPriceMode"] as DataGridViewComboBoxColumn
                    ?? throw new InvalidOperationException("拍卖行名单缺少逐行定价方式下拉。");
                Require(pricing.DisplayIndex == bagAuction.Columns["item"].DisplayIndex + 1 &&
                    pricing.DisplayIndex < bagAuction.Columns["remove"].DisplayIndex &&
                    !saleList.Columns.Contains(pricing.Name));
                AddKeyword("轻皮");
                AddKeyword("  Auction Roll  ");
                AddKeyword("auction roll");
                AddKeyword("待改名");
                AddKeyword("待删除");
                AddKeyword("未设置");
                Require(BagEntries(bagAuction).SequenceEqual(["轻皮", "Auction Roll", "待改名", "待删除", "未设置"]) &&
                    bagAuction.Rows.Cast<DataGridViewRow>().All(row => row.Cells[pricing.Index].Value is AuctionPriceMode.LowestAuction &&
                        Equals(row.Cells[pricing.Index].FormattedValue, "拍卖行最低价")));
                SelectPricing(1, 1);
                SelectPricing(2, 2);
                bagAuction.Rows[2].Cells["item"].Value = "厚皮";
                RemoveKeyword(bagAuction, 3);
                Toggle(0);
                Toggle(1);
                AssignAndWait(keep);
                Require(keepMode.Checked && BagEntries(bagKeep).SequenceEqual(["弓箭", "轻皮", "亚麻布"]) &&
                    BagEntries(bagDiscard).SequenceEqual(["破布"]) && BagEntries(bagAuction).SequenceEqual(["Auction Roll", "厚皮", "未设置"]) &&
                    Equals(bagAuction.Rows[0].Cells[pricing.Index].FormattedValue, "手动输入价格") &&
                    Equals(bagAuction.Rows[1].Cells[pricing.Index].FormattedValue, "搜索后输入价格"));

                saleList.Rows.Add("轻皮");
                bagDiscard.Rows.Add("亚麻布");
                Toggle(0);
                Toggle(1);
                Toggle(3);
                AssignAndWait(addToAuction);
                Require(auctionMode.Checked && bagAuction.Visible && !addToAuction.Enabled &&
                    BagEntries(bagAuction).SequenceEqual(["Auction Roll", "厚皮", "未设置", "轻皮", "亚麻布"]) &&
                    BagEntries(bagKeep).SequenceEqual(["弓箭"]) &&
                    !BagEntries(saleList).Contains("轻皮") && !BagEntries(bagDiscard).Contains("亚麻布") &&
                    bagAuction.Rows[3].Cells[pricing.Index].Value is AuctionPriceMode.LowestAuction &&
                    bagAuction.Rows[4].Cells[pricing.Index].Value is AuctionPriceMode.LowestAuction);
                SelectPricing(3, 1);
                Toggle(0);
                Toggle(3);
                AssignAndWait(addToAuction);
                Require(accounts.Load().Single().Automation.Maintenance.BagFilter.AuctionPriceModes?["轻皮"] == AuctionPriceMode.Manual);
                Require(BagEntries(bagAuction).Count(name => name == "轻皮") == 1 &&
                    Equals(bagAuction.Rows[3].Cells[pricing.Index].FormattedValue, "手动输入价格"));
                Toggle(0);
                Toggle(1);
                AssignAndWait(keep);
                Require(keepMode.Checked && BagEntries(bagKeep).SequenceEqual(["弓箭", "轻皮", "亚麻布"]));

                Toggle(4);
                AssignAndWait(addToAuction);
                Require(auctionMode.Checked && !addToAuction.Enabled &&
                    BagEntries(bagAuction).SequenceEqual(["Auction Roll", "厚皮", "未设置", "赤鳞迅猛龙的羽毛"]));
                Toggle(4);
                refresh.PerformClick();
                Require(!sell.Enabled && !discard.Enabled && !keep.Enabled && !addToAuction.Enabled);

                sellMode.PerformClick();
                AddKeyword("  Cloth  ");
                AddKeyword("cloth");
                Require(BagEntries(saleList).SequenceEqual(["零件", "弓箭", "Cloth"]));
                keepMode.PerformClick();
                keyword.Text = " 精制 ";
                var preview = new PreviewKeyDownEventArgs(Keys.Enter);
                typeof(Control).GetMethod("OnPreviewKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(keyword, [preview]);
                var enter = new KeyEventArgs(Keys.Enter);
                typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(keyword, [enter]);
                Require(preview.IsInputKey && enter.SuppressKeyPress && keyword.Text.Length == 0 && BagEntries(bagKeep).Contains("精制"));
                AddKeyword("  Wool  ");
                AddKeyword("wool");
                Require(BagEntries(bagKeep).SequenceEqual(["弓箭", "轻皮", "亚麻布", "精制", "Wool"]));
                RemoveKeyword(bagKeep, 4);
                Require(BagEntries(bagKeep).SequenceEqual(["弓箭", "轻皮", "亚麻布", "精制"]));
                discardMode.PerformClick();
                AddKeyword(" 破损 ");
                AddKeyword("  Silk  ");
                AddKeyword("silk");
                Require(BagEntries(bagDiscard).SequenceEqual(["破布", "破损", "Silk"]));
                RemoveKeyword(bagDiscard, 2);
                Require(BagEntries(bagDiscard).SequenceEqual(["破布", "破损"]));

                sellNow.PerformClick();
                Require(saleSettings?.CleanupNpc == merchant && saleSettings.BagFilter.SellWhiteEquipment &&
                    saleSettings.BagFilter.Keep.Contains("轻皮") &&
                    status.Text.Contains("已出售 1 格") && status.Text.Contains("已修理装备") && status.Text.Contains("400/400"));
                VerifyExactMatches(saleSettings!.BagFilter);
                var save = Find<Button>(dialog, "saveAccountSettings");
                save.PerformClick();
                PumpUntil(() => form.HasSaved && save.Enabled);

                void AddKeyword(string value)
                {
                    keyword.Text = value;
                    Require(addKeyword.Enabled);
                    addKeyword.PerformClick();
                    Require(keyword.Text.Length == 0 && !addKeyword.Enabled);
                }

                void SelectPricing(int row, int choice)
                {
                    bagAuction.CurrentCell = bagAuction.Rows[row].Cells[pricing.Index];
                    Require(bagAuction.BeginEdit(true));
                    var editor = (DataGridViewComboBoxEditingControl)bagAuction.EditingControl!;
                    Require(editor.SelectedIndex == 0 && editor.Items.Cast<object>().Select(editor.GetItemText)
                        .SequenceEqual(["拍卖行最低价", "手动输入价格", "搜索后输入价格"]));
                    editor.SelectedIndex = choice;
                    Require(bagAuction.EndEdit() && bagAuction.Rows[row].Cells[pricing.Index].Value is not null);
                }
            });
        }

        var profile = accounts.Load().Single();
        Verify(profile.Automation.Maintenance);
        Verify(schemes.Load().Single().Settings.Maintenance);
        using var reopened = new AccountSettingsForm(profile, accounts, schemes);
        DriveDialog(() => reopened.ShowDialog(), dialog => dialog == reopened, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "maintenanceSettingsPage");
            Require(Find<CheckBox>(dialog, "maintenanceSellWhiteEquipment").Checked);
            Require(Find<CheckBox>(dialog, "maintenanceCityBuffEnabled").Checked);
            Require(Find<NumericUpDown>(dialog, "maintenanceCityBuffMinutes").Value == 47);
            Require(!Find<CheckBox>(dialog, "maintenanceDiscardMinLevelEnabled").Checked);
            Require(Find<CheckBox>(dialog, "maintenanceAllAuction").Checked &&
                Find<ComboBox>(dialog, "maintenanceDiscountPoor").SelectedIndex == 0 &&
                Find<ComboBox>(dialog, "maintenanceDiscountCommon").SelectedIndex == 10 &&
                Find<ComboBox>(dialog, "maintenanceDiscountUncommon").SelectedIndex == 20);
            Require(!Find<CheckBox>(dialog, "maintenanceAutoDiscardPoor").Checked);
            Require(Find<CheckBox>(dialog, "maintenanceStopAfterBagHearth").Checked);
            Require(Find<NumericUpDown>(dialog, "maintenanceDiscardMinLevel") is { Value: 5, Enabled: false });
            Require(Find<TextBox>(dialog, "maintenanceArrowNpc").Text.Contains(arrows.Name) &&
                BagEntries(Find<DataGridView>(dialog, "maintenanceBagSell")).SequenceEqual(["零件", "Cloth"]));
            var keep = Find<DataGridView>(dialog, "maintenanceBagKeep");
            Require(BagEntries(keep).SequenceEqual(["弓箭", "轻皮", "亚麻布", "精制"]) &&
                BagEntries(Find<DataGridView>(dialog, "maintenanceBagDiscard")).SequenceEqual(["破布", "破损"]));
            var auction = Find<DataGridView>(dialog, "maintenanceBagAuction");
            Find<RadioButton>(dialog, "maintenanceBagAuctionMode").PerformClick();
            Require(auction.Visible && BagEntries(auction).SequenceEqual(["Auction Roll", "厚皮", "未设置", "赤鳞迅猛龙的羽毛"]) &&
                Equals(auction.Rows[0].Cells["auctionPriceMode"].FormattedValue, "手动输入价格") &&
                Equals(auction.Rows[1].Cells["auctionPriceMode"].FormattedValue, "搜索后输入价格") &&
                auction.Rows[2].Cells["auctionPriceMode"].Value is AuctionPriceMode.LowestAuction &&
                auction.Rows[3].Cells["auctionPriceMode"].Value is AuctionPriceMode.LowestAuction);
            Find<RadioButton>(dialog, "maintenanceBagKeepMode").PerformClick();
            var status = Find<Label>(dialog, "accountSettingsStatus");
            Require(status.Text.Contains("无未保存修改"));
            RemoveKeyword(keep, 0);
            Require(status.Text.Contains("有未保存修改") && BagEntries(keep).SequenceEqual(["轻皮", "亚麻布", "精制"]));
        });

        static IEnumerable<string> BagEntries(DataGridView list) =>
            list.Rows.Cast<DataGridViewRow>().Select(row => row.Cells["item"].Value).OfType<string>();

        static void RemoveKeyword(DataGridView list, int rowIndex)
        {
            var remove = list.Columns["remove"].Index;
            var item = list.Columns["item"].Index;
            Require(list.Rows.Cast<DataGridViewRow>().All(row => row.Cells[remove] is DataGridViewButtonCell { FormattedValue: "×" }) &&
                list.GetCellDisplayRectangle(remove, rowIndex, false).Left >= list.GetCellDisplayRectangle(item, rowIndex, false).Right);
            typeof(DataGridView).GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(list, [new DataGridViewCellEventArgs(remove, rowIndex)]);
        }

        void Verify(MaintenanceSettings saved)
        {
            Require(saved.CityBuffEnabled && saved.CityBuffMinutes == 47);
            Require(saved.CleanupNpc == merchant && saved.RepairNpc == repair && saved.ArrowNpc == arrows &&
                saved.ArrowRestockThreshold == 200 && saved.BagFilter.SellWhiteEquipment &&
                saved.BagFilter.Keep.SequenceEqual(["弓箭", "轻皮", "亚麻布", "精制"]) &&
                saved.BagFilter.Sell.SequenceEqual(["零件", "Cloth"]) && saved.BagFilter.Discard.SequenceEqual(["破布", "破损"]));
            var filter = JsonSerializer.SerializeToElement(saved.BagFilter);
            var modes = filter.GetProperty("AuctionPriceModes");
            Require(modes.EnumerateObject().Count() == 4 && modes.GetProperty("Auction Roll").GetString() == "Manual" &&
                modes.GetProperty("厚皮").GetString() == "SearchThenEnter" &&
                modes.GetProperty("未设置").GetString() == "LowestAuction" &&
                modes.GetProperty("赤鳞迅猛龙的羽毛").GetString() == "LowestAuction");
            VerifyExactMatches(saved.BagFilter);
        }

        void VerifyExactMatches(BagFilterSettings rules)
        {
            var sample = bagItems.Items[0] with { Name = "CLOTH" };
            if (rules.AllAuction)
            {
                Require(!rules.CanSell(sample));
                rules = rules with { AllAuction = false };
            }
            Require(rules.CanSell(sample) && !rules.CanSell(sample with { Name = "Soft Cloth Roll" }) &&
                !rules.CanSell(sample with { Name = "精制", Quality = ItemQuality.Poor }) &&
                !rules.CanSell(sample with { Name = "AUCTION ROLL", Quality = ItemQuality.Poor }) &&
                rules.CanSell(sample with { Name = "Auction Roll Vest", IsEquipment = true }) &&
                !rules.CanSell(sample with { Name = "破损", Quality = ItemQuality.Poor }));
        }
    }

    private static void MaintenanceInventoryGroupsStacks()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var inventory = new BagInventory([
            BagStack(4234, "重皮", 2, "蓝色皮包", 3, 20, 150),
            BagStack(1015, "狼肋排", 2, "蓝色皮包", 8, 20, 24),
            BagStack(1015, "狼肋排", 2, "蓝色皮包", 7, 13, 24),
            BagStack(4234, "重皮", 0, null, 4, 5, 150),
            BagStack(1015, "狼肋排", 2, "蓝色皮包", 9, 4, 25)
        ]);
        var attempts = 0;
        using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes,
            readInventory: _ => Task.FromResult(inventory))
        {
            SaveAndRefreshAsync = save => ++attempts == 1 ? throw new InvalidOperationException("配置忙") : save()
        };
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "maintenanceSettingsPage");
            Find<Button>(dialog, "maintenanceRefreshInventory").PerformClick();
            var grid = Find<DataGridView>(dialog, "maintenanceInventory");
            var rows = grid.Rows.Cast<DataGridViewRow>().ToArray();
            if (rows.Length != 3) throw new InvalidOperationException("背包相同物品的堆叠应合并为一行。");
            Require(rows.Select(row => row.Cells["item"].Value).SequenceEqual<object?>(["重皮", "狼肋排", "狼肋排"]) &&
                rows.Select(row => row.Cells["quantity"].Value).SequenceEqual<object?>([25L, 33L, 4L]) &&
                rows.Select(row => row.Cells["vendorPrice"].FormattedValue).SequenceEqual<object?>(["1银 50铜", "24铜", "25铜"]));
            Require(Equals(rows[0].Cells["bag"].Value, "多个背包") &&
                Equals(rows[1].Cells["bag"].Value, "蓝色皮包") &&
                Equals(rows[1].Cells["slot"].Value, "2 格") &&
                Equals(rows[2].Cells["slot"].Value, 9));
            Require(rows[0].Cells["slot"].ToolTipText.Contains("行囊 · 格位 4") &&
                rows[0].Cells["slot"].ToolTipText.Contains("蓝色皮包 · 格位 3") &&
                rows[1].Cells["slot"].ToolTipText.Contains("蓝色皮包 · 格位 7") &&
                rows[1].Cells["slot"].ToolTipText.Contains("蓝色皮包 · 格位 8"));
            rows[1].Cells["checked"].Value = true;
            var add = Find<Button>(dialog, "maintenanceAddAuction");
            add.PerformClick();
            Require(!form.HasSaved && add.Enabled && rows[1].Cells["checked"].Value is true &&
                Find<Label>(dialog, "accountSettingsStatus").Text == "配置忙");
            add.PerformClick();
            PumpUntil(() => Find<Button>(dialog, "saveAccountSettings").Enabled);
            Require(accounts.Load().Single().Automation.Maintenance.BagFilter.Auction is ["狼肋排"]);
            var auction = Find<DataGridView>(dialog, "maintenanceBagAuction");
            Require(auction.Visible && auction.Rows.Count == 1 && Equals(auction.Rows[0].Cells["item"].Value, "狼肋排") &&
                Equals(rows[1].Cells["checked"].Value, false));
        });

        static BagItem BagStack(uint entry, string name, int bag, string? bagName, int slot, uint quantity, uint price) =>
            new(Guid.NewGuid(), entry, name, bag, bagName, slot, quantity)
            { Quality = ItemQuality.Common, VendorSellPriceCopper = price };
    }

    private static void MaintenanceUsageLayout()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var previousLanguage = UiText.Language;
        try
        {
            foreach (var language in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = language;
                using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
                DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                {
                    Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "maintenanceSettingsPage");
                    var auction = Find<RadioButton>(dialog, "maintenanceBagAuctionMode");
                    Require(auction.Visible && auction.Text == (language == UiText.Chinese ? "拍卖行" : "Auction House") &&
                        auction.Parent!.ClientRectangle.Contains(auction.Bounds));
                    var inventory = Find<DataGridView>(dialog, "maintenanceInventory");
                    var price = inventory.Columns["vendorPrice"];
                    Require(price.HeaderText == (language == UiText.Chinese ? "商店售价" : "Vendor Price") &&
                        inventory.ClientRectangle.Contains(inventory.GetColumnDisplayRectangle(price.Index, false)));
                    var addToAuction = Find<Button>(dialog, "maintenanceAddAuction");
                    Require(addToAuction.Visible && addToAuction.Text == (language == UiText.Chinese ? "加入拍卖行" : "Add to Auction") &&
                        addToAuction.Parent!.ClientRectangle.Contains(addToAuction.Bounds));
                    var guide = dialog.Controls.Find("maintenanceUsage", true).OfType<Label>().SingleOrDefault()
                        ?? throw new InvalidOperationException("整备页缺少使用说明。");
                    var bindingRow = Find<Button>(dialog, "maintenanceCleanupNpcBind").Parent!;
                    var fixedCity = Find<CheckBox>(dialog, "maintenanceFixedCity");
                    var city = Find<ComboBox>(dialog, "maintenanceCityChoice");
                    var hearth = Find<CheckBox>(dialog, "maintenanceCityHearth");
                    Require(!fixedCity.Checked && !city.Enabled && !hearth.Enabled && bindingRow.Enabled);
                    fixedCity.Checked = true;
                    Require(Find<Button>(dialog, "maintenanceAuctionNpcBind").Parent!.Enabled);
                    Require(!bindingRow.Enabled && city.Enabled && hearth.Enabled &&
                        city.Text == (language == UiText.Chinese ? "暴风城" : "Stormwind"));
                    Require(city.Items.Count == 3);
                    city.SelectedIndex = 1;
                    Require(city.Text == (language == UiText.Chinese ? "奥格瑞玛" : "Orgrimmar"));
                    city.SelectedIndex = 2;
                    Require(city.Text == (language == UiText.Chinese ? "铁炉堡" : "Ironforge"));
                    foreach (var control in new Control[] { fixedCity, city, hearth })
                        Require(control.Visible && control.Parent!.ClientRectangle.Contains(control.Bounds));
                    hearth.Checked = true;
                    fixedCity.Checked = false;
                    Require(bindingRow.Enabled && !city.Enabled && !hearth.Enabled);
                    hearth.Checked = false;
                    Require(guide.Visible && guide.Parent == bindingRow.Parent && guide.Bottom <= bindingRow.Top);
                    foreach (var name in new[] { "maintenanceCityBuffEnabled", "maintenanceCityBuffMinutes",
                        "maintenanceAllAuction", "maintenanceDiscardMinLevelEnabled",
                        "maintenanceDiscardMinLevel", "maintenanceAutoDiscardPoor", "maintenanceStopAfterBagHearth", "maintenanceDiscountPoor",
                        "maintenanceDiscountCommon", "maintenanceDiscountUncommon" })
                    {
                        var setting = dialog.Controls.Find(name, true).Single();
                        if (!guide.Parent!.Contains(setting) || !setting.Visible ||
                            !setting.Parent!.ClientRectangle.Contains(setting.Bounds))
                            throw new InvalidOperationException($"{language} {name} visible={setting.Visible} bounds={setting.Bounds} row={setting.Parent?.ClientRectangle}");
                    }
                    Require(guide.Parent!.ClientRectangle.Contains(guide.Bounds) &&
                        guide.Height >= guide.GetPreferredSize(new Size(guide.Width, 0)).Height);
                    var phrases = language == UiText.Chinese
                        ? new[] { "绑定当前 NPC", "轻弹丸", "箭袋", "同地图", "出售并整备", "可按最低价上架" }
                        : ["Bind Selected NPC", "Light Shot", "quiver", "same map", "Sell and Resupply", "eligible for lowest-price listing"];
                    Require(phrases.All(phrase => guide.Text.Contains(phrase, StringComparison.OrdinalIgnoreCase)));
                });
            }
        }
        finally { UiText.Language = previousLanguage; }
    }

    private static void ManualMaintenanceClosing()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        CancellationToken request = default;
        var finished = false;
        using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes,
            sellInventory: async (_, token) =>
            {
                request = token;
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { finished = true; }
                throw new InvalidOperationException("整备应由关闭设置取消。");
            });
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "maintenanceSettingsPage");
            Find<Button>(dialog, "maintenanceSellInventory").PerformClick();
            Require(request.CanBeCanceled && !finished);
            dialog.Close();
            PumpUntil(() => finished);
            Require(request.IsCancellationRequested);
        });
    }

    private static void ManualMaintenanceShowsPartialResult(int arrowPurchases, AuctionTravelResult? auctionTravel = null,
        string? expectedAuction = null)
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var result = new TaskCompletionSource<MerchantSaleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sold = Enumerable.Range(1, 7).Select(slot => new BagItem(Guid.NewGuid(), 5566, "杂物", 0, null, slot, 1)).ToArray();
        using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes,
            sellInventory: (_, token) => result.Task.WaitAsync(token));
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "maintenanceSettingsPage");
            var button = Find<Button>(dialog, "maintenanceSellInventory");
            button.PerformClick();
            Require(!button.Enabled);
            result.SetResult(new MerchantSaleResult(7, sold, [], null)
            {
                Repair = RepairOutcome.Unavailable,
                Arrows = ArrowSupplyOutcome.Unavailable,
                ArrowPurchases = arrowPurchases,
                AuctionTravel = auctionTravel
            });
            PumpUntil(() => button.Enabled);
            var status = Find<Label>(dialog, "accountSettingsStatus").Text;
            var expectedArrows = arrowPurchases == 0 ? "未执行弹药补给" : "已补给 1 组，未继续购买弹药";
            Require(status.Contains("已出售 7 格") && status.Contains("修理未执行") && status.Contains(expectedArrows));
            if (expectedAuction is not null) Require(status.Contains(expectedAuction));
            dialog.Close();
        });
    }

    private static void CareActionSelections()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var skills = new SkillCatalog(1,
            [new(136, "治疗宠物", false), new(13165, "雄鹰守护", false), new(5116, "技能 #5116", false), new(2649, "低吼", true)],
            [new(4, false, SkillBarActionKind.Spell, 136, []), new(5, false, SkillBarActionKind.Spell, 13165, []),
                new(6, false, SkillBarActionKind.Spell, 5116, []), new(1, true, SkillBarActionKind.PetSpell, 2649, ["Ctrl+D1"])]);
        var potion = new BagItem(Guid.NewGuid(), 118, "初级治疗药水", 0, null, 1, 5);
        var scroll = new BagItem(Guid.NewGuid(), 954, "力量卷轴", 0, null, 2, 1);
        var elixir = new BagItem(Guid.NewGuid(), 2454, "狮王之力药剂", 0, null, 3, 1);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes,
            readSkills: _ => Task.FromResult(skills), readInventory: _ => Task.FromResult(new BagInventory([potion, scroll, elixir])));
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "careSettingsPage");
            Find<Button>(dialog, "careRefreshSkills").PerformClick();
            Find<Button>(dialog, "careRefreshInventory").PerformClick();
            var add = Find<Button>(dialog, "careAddRule");
            var grid = Find<DataGridView>(dialog, "careRules");
            add.PerformClick();
            var skill = grid.Rows[0];
            Require(((DataGridViewComboBoxCell)skill.Cells["actionChoice"]).Items.Count == 3);
            skill.Cells["actionId"].Value = "136";
            skill.Cells["key"].Value = "D7";
            Require(Equals(skill.Cells["actionChoice"].Value, 0u));
            skill.Cells["actionChoice"].Value = 136u;
            Require(Convert.ToString(skill.Cells["actionChoice"].FormattedValue) is { } label &&
                label.Contains("治疗宠物") && label.Contains("键位待确认") && Equals(skill.Cells["key"].Value, ""));
            skills = skills with { Slots = skills.Slots.SetItem(0, skills.Slots[0] with { Keys = ["D4"] }) };
            Find<Button>(dialog, "careRefreshSkills").PerformClick();
            Require(Equals(skill.Cells["actionChoice"].Value, 136u) &&
                Convert.ToString(skill.Cells["actionChoice"].FormattedValue) == "治疗宠物  [4]");
            add.PerformClick();
            var item = grid.Rows[1];
            item.Cells["method"].Value = CareMethod.Potion;
            item.Cells["actionChoice"].Value = 118u;
            Require(Convert.ToString(item.Cells["actionChoice"].FormattedValue) == potion.Name);
            foreach (var (kind, labelText, bagItem) in new[] { (CareMethod.Scroll, "卷轴", scroll), (CareMethod.Elixir, "药剂", elixir) })
            {
                add.PerformClick();
                var row = grid.Rows[grid.Rows.Count - 1];
                var method = (DataGridViewComboBoxCell)row.Cells["method"];
                Require(method.Items.Count == 5);
                method.Value = kind;
                Require(Equals(method.FormattedValue, labelText));
                row.Cells["actionChoice"].Value = bagItem.EntryId;
                Require(Equals(row.Cells["actionChoice"].FormattedValue, bagItem.Name));
            }
            var save = Find<Button>(dialog, "saveAccountSettings");
            save.PerformClick();
            PumpUntil(() => form.HasSaved && save.Enabled);
        });
        Require(accounts.Load().Single().Automation.Care.Rules.Select(rule => rule.Action)
            .SequenceEqual([new(CareMethod.Skill, 136), new(CareMethod.Potion, 118),
                new(CareMethod.Scroll, 954), new(CareMethod.Elixir, 2454)]));
    }

    private static void CareSettingsFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        using (var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes))
        {
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                Find<TextBox>(dialog, "accountSchemeName").Text = "维护方案";
                var page = Find<TabPage>(dialog, "careSettingsPage");
                Require(page.Text == "维护" && !page.HasChildren);
                Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = page;
                Require(Find<TabPage>(dialog, "maintenanceSettingsPage").Text == "整备");
                Find<CheckBox>(dialog, "careRestEnabled").Checked = true;
                Require(dialog.Controls.Find("careRestKey", true).Length == 0 && dialog.Controls.Find("careStandKey", true).Length == 0);
                Find<NumericUpDown>(dialog, "careLowHealth").Value = 55;
                Find<NumericUpDown>(dialog, "careLowMana").Value = 35;
                Find<NumericUpDown>(dialog, "careResumeHealth").Value = 92;
                Find<NumericUpDown>(dialog, "careResumeMana").Value = 89;
                var lowPetHealth = Find<NumericUpDown>(dialog, "careLowPetHealth");
                var resumePetHealth = Find<NumericUpDown>(dialog, "careResumePetHealth");
                var lowPetFrame = SettingsFieldFrame(lowPetHealth);
                var resumePetFrame = SettingsFieldFrame(resumePetHealth);
                var lowHealthFrame = SettingsFieldFrame(Find<NumericUpDown>(dialog, "careLowHealth"));
                var resumeHealthFrame = SettingsFieldFrame(Find<NumericUpDown>(dialog, "careResumeHealth"));
                Require(lowPetHealth.Value == 0 && lowPetFrame.Top > lowHealthFrame.Top && lowPetFrame.Left == lowHealthFrame.Left &&
                    resumePetFrame.Top == lowPetFrame.Top && resumePetFrame.Left == resumeHealthFrame.Left);
                lowPetHealth.Value = 50;
                resumePetHealth.Value = 84;

                var grid = Find<DataGridView>(dialog, "careRules");
                var add = Find<Button>(dialog, "careAddRule");
                add.PerformClick();
                var rule = grid.Rows[0];
                rule.Cells["subject"].Value = CareSubject.PetAura;
                rule.Cells["timing"].Value = CareTiming.InCombat;
                rule.Cells["method"].Value = CareMethod.Skill;
                rule.Cells["aura"].Value = "136";
                rule.Cells["actionId"].Value = "136";
                Require(rule.Cells["key"] is DataGridViewButtonCell);
                void Pick(Action<Form> choose) => DriveDialog(() =>
                    typeof(DataGridView).GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(grid, [new DataGridViewCellEventArgs(grid.Columns["key"].Index, 0)]),
                    picker => picker is KeyboardPickerDialog, choose);
                void PickFour() => Pick(picker => picker.Controls.OfType<Button>()
                    .Single(button => Equals(button.Tag, "Ctrl+D4")).PerformClick());
                PickFour();
                Pick(picker => Find<Button>(picker, "cancelKeySelection").PerformClick());
                Require(Equals(rule.Cells["key"].Value, "Ctrl+D4"));
                Pick(picker => Find<Button>(picker, "clearKeySelection").PerformClick());
                Require(Equals(rule.Cells["key"].Value, "") && Equals(rule.Cells["actionChoice"].Value, 136u));
                Pick(picker =>
                {
                    Find<TextBox>(picker, "customKey").Text = "Alt+2";
                    Find<Button>(picker, "confirmCustomKey").PerformClick();
                });
                Require(Equals(rule.Cells["key"].Value, "Alt+D2"));
                Pick(picker => picker.Controls.OfType<Button>().Single(button => Equals(button.Tag, "F12")).PerformClick());
                Require(Equals(rule.Cells["key"].Value, "F12"));
                PickFour();
                rule.Cells["interval"].Value = "8";
                add.PerformClick();
                var remove = grid.Columns["remove"].Index;
                var click = typeof(DataGridView).GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
                click.Invoke(grid, [new DataGridViewCellEventArgs(remove, 1)]);
                Require(grid.Rows.Count == 1);
                var save = Find<Button>(dialog, "saveAccountSettings");
                save.PerformClick();
                PumpUntil(() => form.HasSaved && save.Enabled);
            });
        }

        var profile = accounts.Load().Single();
        Verify(profile.Automation.Care);
        Verify(schemes.Load().Single().Settings.Care);
        using var reopened = new AccountSettingsForm(profile, accounts, schemes);
        DriveDialog(() => reopened.ShowDialog(), dialog => dialog == reopened, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "careSettingsPage");
            var grid = Find<DataGridView>(dialog, "careRules");
            Require(dialog.Controls.Find("careRestKey", true).Length == 0 &&
                Find<NumericUpDown>(dialog, "careResumeMana").Value == 89 && grid.Rows.Count == 1 &&
                Find<NumericUpDown>(dialog, "careLowPetHealth").Value == 50 &&
                Find<NumericUpDown>(dialog, "careResumePetHealth").Value == 84 &&
                Equals(grid.Rows[0].Cells["subject"].Value, CareSubject.PetAura) &&
                Equals(grid.Rows[0].Cells["key"].FormattedValue, "C+4"));
        });

        static void Verify(HuntCareSettings saved)
        {
            Require(saved.Rest is
                { Enabled: true, BelowHealth: 55, BelowMana: 35, ResumeHealth: 92, ResumeMana: 89 } &&
                saved.Rules.Single() is { Subject: CareSubject.PetAura, Timing: CareTiming.InCombat, AuraId: 136, RepeatSeconds: 8,
                    Action: { Method: CareMethod.Skill, ActionId: 136, Key: "Ctrl+D4" } });
            var rest = JsonSerializer.SerializeToElement(saved.Rest);
            Require(rest.GetProperty("BelowPetHealth").GetInt32() == 50 && rest.GetProperty("ResumePetHealth").GetInt32() == 84);
        }
    }

    private static void KeyboardPickerUsesStandardLayout()
    {
        DriveDialog(() =>
        {
            using var picker = new KeyboardPickerDialog("X");
            picker.ShowDialog();
        }, dialog => dialog is KeyboardPickerDialog, picker =>
        {
            var keys = picker.Controls.OfType<Button>().Where(button => button.Tag is string).ToArray();
            var functions = Enumerable.Range(1, 12).Select(i => Key($"F{i}")).ToArray();
            Require(functions.All(button => button.Top == functions[0].Top && button.Bottom <= Key("Ctrl+D1").Top));
            for (var i = 0; i < functions.Length; i++)
            {
                Require(functions[i].Text == $"F{i + 1}" && (i == 0 || functions[i - 1].Right <= functions[i].Left));
                Require(Wow.Infrastructure.Input.InputKeyMap.TryResolveHidCode(functions[i].Text, out var code) &&
                    code == 0x3A + i);
            }
            var letterRows = keys.Where(button => button.Tag is string { Length: 1 } key && key[0] is >= 'A' and <= 'Z')
                .GroupBy(button => button.Top).OrderBy(row => row.Key)
                .Select(row => string.Concat(row.OrderBy(button => button.Left).Select(button => button.Text)));
            Require(letterRows.SequenceEqual(["QWERTYUIOP", "ASDFGHJKL", "ZXCVBNM"]));
            Require(Key("Q").Left < Key("A").Left && Key("A").Left < Key("Z").Left &&
                Key("D1").Top == Key(((char)96).ToString()).Top && Key(((char)96).ToString()).Left < Key("D1").Left);
            Require(keys.All(key => picker.ClientRectangle.Contains(key.Bounds)) &&
                Find<Button>(picker, "cancelKeySelection").Top >= keys.Max(key => key.Bottom));

            Button Key(string value) => keys.Single(button => Equals(button.Tag, value));
        });
    }

    private static void AccountPathExecutionFlow()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var accounts = fixture.NewAccounts();
        var accountId = accounts.Add(Profile(1), "", fixture.Online);
        accounts.SaveConfiguration(accountId, "",
            new AccountAutomationSettings { ReviveRoute = new() { Name = "复活样例", MapId = 1, Points = [new(0, 0, 0), new(25, 0, 0)] } },
            new JsonAccountSchemeStore(paths.AccountSchemes));
        var workspace = new ConsoleWorkspace(fixture.Root, paths, new ProductConfiguration(), new FakeAccountRuntime());
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        var calls = new List<(Guid Account, RouteExecutionRequest Request)>();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new AccountManagerForm(accounts, fixture.Setup, workspace,
            runRoute: async (profile, request, progress, token) =>
            {
                calls.Add((profile.Id, request));
                progress.Report(new(1, request.Route.Points.Count, 2,
                    new(request.Route.MapId ?? 1, request.Route.Points[0], DateTimeOffset.UtcNow)));
                if (request.Route.Loop)
                {
                    using var registration = token.Register(() => stopped.TrySetResult());
                    await stopped.Task;
                }
                await reached.Task;
            })
        {
            Opacity = 0, ShowInTaskbar = false
        };
        manager.Show();
        var grid = Find<DataGridView>(manager, "accountList");
        PumpUntil(() => grid.Rows.Count == 1 && Find<Label>(manager, "accountStatus").Text == "账号配置已载入。");
        var click = typeof(DataGridView).GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        UseAccountSettingsWindow(manager, () => click.Invoke(grid, [new DataGridViewCellEventArgs(grid.Columns["settings"].Index, 0)]),
            dialog =>
            {
                try
                {
                    SelectRecordedRoute(dialog, "reviveRoutePage");
                    Find<NumericUpDown>(dialog, "pathReachDistance").Value = 3.5m;
                    var revive = CheckPlacement(dialog, "reviveRoute");
                    var pathTabs = Find<TabControl>(dialog, "pathSettingsTabs");
                    pathTabs.SelectTab("pathDiagnosticsPage");
                    Find<TextBox>(dialog, "cameraYawPixelsPerDegree").Text = "8";
                    Find<TextBox>(dialog, "cameraPitchPixelsPerDegree").Text = "7.5";
                    pathTabs.SelectTab("reviveRoutePage");
                    revive.PerformClick();
                    var status = Find<Label>(dialog, "reviveRouteStatus");
                    PumpUntil(() => status.Text.Contains("循环中 · 到达第 1/2 点"));
                    Require(calls.Count == 1 && calls[0].Account == accountId &&
                        calls[0].Request is { Route.Name: "复活样例", Route.Loop: true, Route.MapId: 1, ReachDistance: 3.5m,
                            CameraCalibration: { YawPixelsPerDegree: 8m, PitchPixelsPerDegree: 7.5m } });
                    Require(revive.Text == "停止路径" && !Find<DataGridView>(dialog, "reviveRoutePoints").Enabled);
                    revive.PerformClick();
                    Require(stopped.Task.IsCompleted && revive.Text == "停止中…" && !revive.Enabled);
                    reached.TrySetResult();
                    PumpUntil(() => revive.Enabled && status.Text == "路径已停止，键鼠已释放。");

                    Find<TabControl>(dialog, "pathSettingsTabs").SelectedIndex = 1;
                    dialog.Size = dialog.MinimumSize;
                    var hunt = CheckPlacement(dialog, "huntRoute");
                    Require(!hunt.Enabled && calls.Count == 1);
                    hunt.PerformClick();
                    Require(calls.Count == 1);
                    Find<TextBox>(dialog, "huntRouteName").Text = "打怪草稿";
                    Find<CheckBox>(dialog, "huntRouteLoop").Checked = false;
                    Find<NumericUpDown>(dialog, "huntRouteX").Value = 12m;
                    Find<Button>(dialog, "huntRouteAddPoint").PerformClick();
                    Require(hunt.Enabled);
                    hunt.PerformClick();
                    Require(calls.Count == 2 && calls[1].Account == accountId &&
                        calls[1].Request is { Route.Name: "打怪草稿", Route.Loop: false, ReachDistance: 3.5m } &&
                        calls[1].Request.Route.Points.Single().X == 12m);
                    PumpUntil(() => hunt.Enabled && Find<Label>(dialog, "huntRouteStatus").Text == "路径已执行完成，键鼠已释放。");
                }
                finally
                {
                    stopped.TrySetResult();
                    reached.TrySetResult();
                    var save = Find<Button>(dialog, "saveAccountSettings");
                    save.PerformClick();
                    PumpUntil(() => dialog.HasSaved && save.Enabled);
                }
            });

        static Button CheckPlacement(Form dialog, string prefix)
        {
            var execute = Find<Button>(dialog, prefix + "Execute");
            var list = Find<DataGridView>(dialog, prefix + "Points");
            var append = Find<Button>(dialog, prefix + "AddPoint");
            var summary = Find<Label>(dialog, prefix + "Summary");
            var status = Find<Label>(dialog, prefix + "Status");
            var inputs = Find<NumericUpDown>(dialog, prefix + "X");
            var executeBounds = execute.RectangleToScreen(execute.ClientRectangle);
            var listBounds = list.RectangleToScreen(list.ClientRectangle);
            var appendBounds = append.RectangleToScreen(append.ClientRectangle);
            var summaryBounds = summary.RectangleToScreen(summary.ClientRectangle);
            var statusBounds = status.RectangleToScreen(status.ClientRectangle);
            Require(execute.Visible && execute.Text == "执行路径" && executeBounds.Bottom <= listBounds.Top &&
                Math.Abs(executeBounds.Right - listBounds.Right) <= 6 && appendBounds.Right < executeBounds.Left &&
                Math.Abs(appendBounds.Top - executeBounds.Top) <= 5);
            Require(listBounds.Height >= list.ColumnHeadersHeight && summary.Visible &&
                summaryBounds.Top >= listBounds.Bottom && statusBounds.Top == summaryBounds.Top &&
                summaryBounds.Right <= statusBounds.Left && inputs.PointToScreen(Point.Empty).Y >= summaryBounds.Bottom);
            return execute;
        }
    }

    private static void AccountStartErrorIsRed()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(4), "", fixture.Online);
        const string reason = "未检测到账号绑定的 DMA 设备（读取编号 4）。请接回原设备，在「设备/角色」测试连接。";
        var runtime = new FakeAccountRuntime { StartFailure = reason };
        var workspace = new ConsoleWorkspace(fixture.Root, new WowDataPaths(fixture.Root), new ProductConfiguration(), runtime);
        using var cleanup = new TestWorkspaceCleanup(workspace);
        using var form = new AccountManagerForm(accounts, fixture.Setup, workspace) { ShowInTaskbar = false, Opacity = 0 };
        form.Show();
        var grid = Find<DataGridView>(form, "accountList");
        var status = Find<Label>(form, "accountStatus");
        PumpUntil(() => grid.Rows.Count == 1 && status.Text == "账号配置已载入。");
        Require(status.ForeColor == SettingsPalette.Muted);

        var click = typeof(DataGridView).GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Start() => click.Invoke(grid, [new DataGridViewCellEventArgs(grid.Columns["workerToggle"].Index, 0)]);
        Start();
        PumpUntil(() => status.Text.Contains(reason, StringComparison.Ordinal));
        Require(status.Text.StartsWith("启动失败。", StringComparison.Ordinal) && status.ForeColor == SettingsPalette.Danger);

        runtime.StartFailure = null;
        Start();
        PumpUntil(() => status.Text == "后台任务已启动。");
        Require(status.ForeColor == SettingsPalette.Muted);
    }

    private static void AccountKillStatistics()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var first = accounts.Add(Profile(1), "", fixture.Online);
        var second = accounts.Add(Profile(2), "", fixture.Online);
        var runtime = new FakeAccountRuntime();
        var workspace = new ConsoleWorkspace(fixture.Root, new WowDataPaths(fixture.Root), new ProductConfiguration(), runtime);
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        using var form = new AccountManagerForm(accounts, fixture.Setup, workspace) { ShowInTaskbar = false, Opacity = 0 };
        form.Show();
        var grid = Find<DataGridView>(form, "accountList");
        PumpUntil(() => grid.Rows.Count == 2);
        Require(grid.Columns.Contains("killCount") && grid.Columns.Contains("killsPerHour") &&
            grid.Columns.Contains("runDuration") && grid.Columns.Contains("deathCount"));
        Require(grid.Columns["killCount"].HeaderText == "累计击杀" && grid.Columns["killsPerHour"].HeaderText == "杀怪/h" &&
            grid.Columns["wallet"].HeaderText == "背包金币" && grid.Columns["wallet"].ReadOnly &&
            grid.Columns["wallet"].Index == grid.Columns["state"].Index + 1 &&
            grid.Columns["killCount"].Index == grid.Columns["wallet"].Index + 1 &&
            Row(first).Cells["wallet"].Value is "—" &&
            grid.Columns["killsPerHour"].Index == grid.Columns["killCount"].Index + 1 &&
            grid.Columns["killCount"].ReadOnly && grid.Columns["killsPerHour"].ReadOnly &&
            Stats(first) == ("—", "—") && Stats(second) == ("—", "—"));
        Require(grid.Columns["runDuration"].HeaderText == "运行时长" && grid.Columns["deathCount"].HeaderText == "死亡次数" &&
            grid.Columns["runDuration"].ReadOnly && grid.Columns["deathCount"].ReadOnly && SessionStats(first) == ("—", "—"));

        runtime.SetBagStop(first);
        var style = Row(first).DefaultCellStyle;
        PumpUntil(() => !style.BackColor.IsEmpty && style.BackColor.G > style.BackColor.R, 5);
        Require(style.SelectionBackColor == style.BackColor && Row(second).DefaultCellStyle.BackColor.IsEmpty);
        PumpUntil(() => style.BackColor.IsEmpty);
        PumpUntil(() => !style.BackColor.IsEmpty);
        runtime.StopAsync(first, default).GetAwaiter().GetResult();
        runtime.StartAsync(first, default).GetAwaiter().GetResult();
        runtime.StartAsync(second, default).GetAwaiter().GetResult();
        runtime.SetKills(first, 4, DateTimeOffset.UtcNow.AddMinutes(-30));
        runtime.SetKills(second, 9, DateTimeOffset.UtcNow.AddHours(-1));
        runtime.SetDeaths(second, 3);
        runtime.SetActivity(first, "选择目标");
        runtime.SetCharacter(first, new(default, "甲", 46, 3, 1234567));
        runtime.SetCharacter(second, new(default, "乙", 11, 3, 0));
        PumpUntil(() => Stats(first) == ("4", "8") && Stats(second) == ("9", "9") &&
            SessionStats(first).Deaths == "0" && SessionStats(second).Deaths == "3");
        Require(style.BackColor.IsEmpty && style.SelectionBackColor.IsEmpty);
        Require(Row(first).Cells["state"].Value?.ToString()?.StartsWith("选择目标 01:") == true &&
            Row(second).Cells["state"].Value is "后台运行中" &&
            grid.Columns["state"].Width >= Row(first).Cells["state"].PreferredSize.Width);
        var language = UiText.Language;
        try
        {
            UiText.Language = UiText.English;
            var sample = AccountManagerForm.FormatActivity(runtime.Get(first), DateTimeOffset.UtcNow.AddHours(1));
            Require(TextRenderer.MeasureText(sample, grid.Font).Width <= grid.Columns["state"].Width);
        }
        finally { UiText.Language = language; }
        Require(grid.Columns["wallet"].Width >= Row(first).Cells["wallet"].PreferredSize.Width &&
            !grid.Columns.Contains("endpoint") && grid.Columns["state"].DisplayIndex == grid.Columns["role"].DisplayIndex + 1);
        Require(Row(first).Cells["wallet"].Value is "123金45银67铜" &&
            Row(second).Cells["wallet"].Value is "0金0银0铜");
        Require(grid.Rows[0].Cells["workerToggle"] is { Visible: true } &&
            grid.GetCellDisplayRectangle(grid.Columns["workerToggle"].Index, 0, false).Right <= grid.ClientSize.Width);
        runtime.StopAsync(first, default).GetAwaiter().GetResult();
        PumpUntil(() => Stats(first) == ("—", "—") && Stats(second) == ("9", "9") &&
            Row(first).Cells["wallet"].Value is "—" && SessionStats(first) == ("—", "—") && SessionStats(second).Deaths == "3");
        runtime.StartAsync(first, default).GetAwaiter().GetResult();
        PumpUntil(() => Stats(first) == ("0", "0") && Stats(second) == ("9", "9") &&
            SessionStats(first) is { Duration: var duration, Deaths: "0" } &&
            duration?.StartsWith("00:00:", StringComparison.Ordinal) == true && SessionStats(second).Deaths == "3");
        runtime.SetKills(first, 0, DateTimeOffset.UtcNow.AddHours(-26).AddMinutes(-31).AddSeconds(-15));
        PumpUntil(() => SessionStats(first).Duration?.StartsWith("26:31:", StringComparison.Ordinal) == true);

        (string? Total, string? Rate) Stats(Guid id)
        {
            var row = Row(id);
            return (row.Cells["killCount"].Value as string, row.Cells["killsPerHour"].Value as string);
        }

        (string? Duration, string? Deaths) SessionStats(Guid id)
        {
            var row = Row(id);
            return (row.Cells["runDuration"].Value as string, row.Cells["deathCount"].Value as string);
        }

        DataGridViewRow Row(Guid id) => grid.Rows.Cast<DataGridViewRow>().Single(item => ((AccountProfile)item.Tag!).Id == id);
    }

    private static void AccountLogsFlow()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var checkedId = accounts.Add(Profile(1), "", fixture.Online);
        var selectedId = accounts.Add(Profile(2), "", fixture.Online);
        var customLogRoot = Path.Combine(fixture.Root, "custom-logs");
        var paths = new WowDataPaths(fixture.Root) { LogDirectory = customLogRoot };
        var workspace = new ConsoleWorkspace(fixture.Root, paths, new ProductConfiguration(), new FakeAccountRuntime());
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        var folders = new RecordingFolderLauncher();
        using var form = new AccountManagerForm(accounts, fixture.Setup, workspace, folders: folders)
        {
            ShowInTaskbar = false, Opacity = 0
        };
        form.Show();
        var grid = Find<DataGridView>(form, "accountList");
        var logs = Find<Button>(form, "openAccountLogs");
        PumpUntil(() => grid.Rows.Count == 2 && logs.Enabled);
        var gridBounds = grid.RectangleToScreen(grid.ClientRectangle);
        var logsBounds = logs.RectangleToScreen(logs.ClientRectangle);
        Require(logs.Visible && logs.Text == "账号日志" && logsBounds.Top >= gridBounds.Bottom &&
            Math.Abs(logsBounds.Right - gridBounds.Right) <= 6);

        grid.Rows.Cast<DataGridViewRow>().Single(row => ((AccountProfile)row.Tag!).Id == checkedId)
            .Cells["checked"].Value = true;
        grid.ClearSelection();
        Require(!logs.Enabled && Find<Button>(form, "startSelected").Enabled);
        grid.CurrentCell = grid.Rows.Cast<DataGridViewRow>().Single(row => ((AccountProfile)row.Tag!).Id == selectedId)
            .Cells["account"];
        Require(logs.Enabled);
        logs.PerformClick();
        PumpUntil(() => folders.Opened.Task.IsCompleted);
        var opened = folders.Opened.Task.GetAwaiter().GetResult();
        Require(opened.Directory == Path.Combine(customLogRoot, "workers", selectedId.ToString("N")) &&
            opened.ThreadId != Environment.CurrentManagedThreadId);
    }

    private static void AccountManagerFlow()
    {
        using var fixture = new Fixture();
        fixture.Setup.Save(Profile(1), fixture.Online);
        var accounts = fixture.NewAccounts();
        var runtime = new FakeAccountRuntime();
        var workspace = new ConsoleWorkspace(fixture.Root, new WowDataPaths(fixture.Root), new ProductConfiguration(), runtime);
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        var observedCharacter = "初始角色";
        var characterReads = 0;
        using var form = new AccountManagerForm(accounts, fixture.Setup, workspace, readCharacter: (_, _) =>
        {
            characterReads++;
            return Task.FromResult(observedCharacter);
        })
        {
            ShowInTaskbar = false, Opacity = 0
        };
        Require(form.Size == new Size(1363, 784) && form.FormBorderStyle == FormBorderStyle.FixedSingle && !form.MaximizeBox);
        form.Size = new Size(900, 515);
        Require(form.Size == form.MinimumSize);
        form.Size = new Size(1600, 900);
        Require(form.Size == form.MaximumSize);
        form.Show();
        System.Windows.Forms.Application.DoEvents();
        var grid = Find<DataGridView>(form, "accountList");
        var start = Find<Button>(form, "startSelected");
        var stop = Find<Button>(form, "stopSelected");
        var remove = Find<Button>(form, "removeSelected");
        var exit = Find<Button>(form, "exitApp");
        var global = Find<Button>(form, "globalSettings");
        var add = Find<Button>(form, "addAccount");
        PumpUntil(() => Find<Label>(form, "accountStatus").Text.Contains("创建第一条配置"));
        Require(grid.Rows.Count == 0 && !start.Enabled && !stop.Enabled && !remove.Enabled
            && exit.Visible && global.Visible && add.Visible && exit.Right <= exit.Parent!.ClientSize.Width);
        DriveDialog(global.PerformClick, dialog => dialog.Name == "globalSettingsDialog", dialog =>
            Require(Find<CheckBox>(dialog, "enableGlobalFileLogging").Checked));

        DriveDialog(add.PerformClick, dialog => dialog.Name == "addAccountHardware", dialog =>
        {
            Require(Find<Button>(dialog, "checkHardware").Visible && Find<ComboBox>(dialog, "dmaDevice").Visible);
            RequireIdentityFieldsRemoved(dialog);
            dialog.Close();
        });
        Require(accounts.Load().Count == 0 && fixture.Setup.Load().Count == 1);

        DriveDialog(add.PerformClick, dialog => dialog.Name == "addAccountHardware", dialog =>
        {
            PumpUntil(() => Find<Button>(dialog, "refreshDma").Enabled && Find<ComboBox>(dialog, "dmaDevice").Items.Count > 0);
            Find<TextBox>(dialog, "profileName").Text = "主界面实测";
            Find<ComboBox>(dialog, "dmaDevice").SelectedIndex = 0;
            Require(Find<ComboBox>(dialog, "dmaReadEndpoint").Text == "fpga://devindex=1"
                && Find<TextBox>(dialog, "kmBoxIp").Text == "127.0.0.1");
            Find<Button>(dialog, "checkHardware").PerformClick();
            var saveProfile = Find<Button>(dialog, "saveProfile");
            PumpUntil(() => saveProfile.Enabled && Find<Label>(dialog, "hardwareMessage").Text.Contains("初始角色"));
            Require(Find<Label>(dialog, "dmaStatus").Text == "模拟读取编号通过" &&
                Find<Label>(dialog, "kmBoxStatus").Text == "模拟握手通过" && characterReads == 1 &&
                accounts.Load().Count == 0);
            saveProfile.PerformClick();
            PumpUntil(() => dialog.DialogResult == DialogResult.OK);
        });
        PumpUntil(() => grid.Rows.Count == 1 && Find<Label>(form, "accountStatus").Text == "账号已添加。");
        Require(grid.Rows.Count == 1 && grid.Rows[0].Cells["account"].Value is "主界面实测"
            && grid.Rows[0].Cells["role"].Value is "— | — | 初始角色");
        var actions = new[] { "settings", "radar", "deviceRole", "workerToggle" };
        Require(!grid.Columns.Contains("schedule") &&
            grid.Columns.OfType<DataGridViewButtonColumn>().Select(column => column.Name).SequenceEqual(actions));
        foreach (var column in actions)
            Require(grid.Rows[0].Cells[column] is DataGridViewButtonCell { Visible: true, FormattedValue: string { Length: > 0 } });
        Require(!grid.Columns.Contains("start") && !grid.Columns.Contains("stop") &&
            grid.Rows[0].Cells["workerToggle"].FormattedValue is "启动");

        UseAccountSettingsWindow(form, () => RowClick("settings"), dialog =>
        {
            Require(dialog.Size == form.Size && dialog.ClientSize == form.ClientSize);
            Require(dialog.FormBorderStyle == FormBorderStyle.FixedSingle && !dialog.MaximizeBox);
            Require(dialog.MinimumSize == form.Size && dialog.MaximumSize == form.Size);
            var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
            Require(!tabs.TabPages.ContainsKey("identitySettingsPage") &&
                dialog.Controls.Find("enableAccountFileLogging", true).Length == 0);
            var save = Find<Button>(dialog, "saveAccountSettings");
            save.PerformClick();
            PumpUntil(() => dialog.HasSaved && save.Enabled);
        });
        PumpUntil(() => Find<Label>(form, "accountStatus").Text == "账号设置已保存。");
        var savedAccount = accounts.Load().Single();
        var savedHardware = accounts.ListHardware().Single();
        Require(savedAccount is { GameLoginAccount.Length: 0, ProtectedGameLoginPassword.Length: 0 });
        observedCharacter = "角色甲";
        fixture.Devices.Occupied = [new DmaOccupation("port:3", "fpga://devindex=3", "instance:3")];
        DriveDialog(() => RowClick("deviceRole"), dialog => dialog.Name == "deviceRoleDialog", dialog =>
        {
            var usb = Find<ComboBox>(dialog, "dmaDevice");
            var endpoint = Find<ComboBox>(dialog, "dmaReadEndpoint");
            var ip = Find<TextBox>(dialog, "kmBoxIp");
            RequireIdentityFieldsRemoved(dialog);
            PumpUntil(() => Find<Button>(dialog, "refreshDma").Enabled && usb.Items.Count > 0);
            Require(Find<TextBox>(dialog, "profileName").Text == "主界面实测"
                && usb.Text.Contains("USB 1") && endpoint.Text == "fpga://devindex=1" && ip.Text == "127.0.0.1"
                && Find<TextBox>(dialog, "kmBoxPort").Text == "50272" && Find<TextBox>(dialog, "kmBoxMac").Text == "00000001");
            Require(!usb.Items.Cast<object>().Any(item => item.ToString()!.Contains("USB 3"))
                && !endpoint.Items.Contains("fpga://devindex=3"));

            var refresh = Find<Button>(dialog, "refreshDma");
            var occupied = fixture.Devices.Occupied;
            usb.SelectedItem = usb.Items.Cast<object>().Single(item => item.ToString()!.Contains("USB 2"));
            endpoint.Text = "6";
            fixture.Devices.Occupied = [.. occupied, new("port:2", "fpga://devindex=2", "instance:2")];
            refresh.PerformClick();
            PumpUntil(() => refresh.Enabled && usb.SelectedIndex == -1);
            refresh.PerformClick();
            PumpUntil(() => refresh.Enabled && usb.SelectedIndex == -1);
            fixture.Devices.Occupied = occupied;
            refresh.PerformClick();
            PumpUntil(() => refresh.Enabled && usb.Text.Contains("USB 2"));
            Require(endpoint.Text == "6");
            usb.SelectedItem = usb.Items.Cast<object>().Single(item => item.ToString()!.Contains("USB 1"));

            Find<TextBox>(dialog, "profileName").Text = "修改账号";
            endpoint.Text = "4";
            ip.Text = "127.0.0.41";
            fixture.Devices.FailDma = true;
            var checkHardware = Find<Button>(dialog, "checkHardware");
            checkHardware.PerformClick();
            var dmaStatus = Find<Label>(dialog, "dmaStatus");
            var kmStatus = Find<Label>(dialog, "kmBoxStatus");
            PumpUntil(() => checkHardware.Enabled && kmStatus.Text == "模拟握手通过");
            Require(dmaStatus.Text == "模拟打开读取编号失败" && fixture.Devices.LastDmaEndpoint == "fpga://devindex=4"
                && fixture.Devices.LastKmBoxAddress?.IpAddress == ip.Text && characterReads == 1);
            Require(SameAccount(accounts.Load().Single(), savedAccount) && accounts.ListHardware().Single() == savedHardware);

            endpoint.Text = "5";
            Require(dmaStatus.Text == "未测试" && kmStatus.Text == "模拟握手通过");
            fixture.Devices.FailDma = false;
            checkHardware.PerformClick();
            var saveProfile = Find<Button>(dialog, "saveProfile");
            PumpUntil(() => saveProfile.Enabled && Find<Label>(dialog, "hardwareMessage").Text.Contains("角色甲"));
            saveProfile.PerformClick();
            PumpUntil(() => dialog.DialogResult == DialogResult.OK);
        });
        PumpUntil(() => Find<Label>(form, "accountStatus").Text == "设备与角色配置已保存。");
        Require(grid.Rows[0].Cells["account"].Value is "修改账号"
            && grid.Rows[0].Cells["role"].Value is "— | — | 角色甲");
        var editedAccount = accounts.Load().Single();
        var editedHardware = accounts.ListHardware().Single();
        Require(SameAccount(editedAccount, savedAccount with { Name = "修改账号", CharacterName = "角色甲" })
            && editedHardware.DmaReadEndpoint == "fpga://devindex=5" && editedHardware.Id == savedHardware.Id && editedHardware.KmBox.IpAddress == "127.0.0.41");
        var accountStatus = Find<Label>(form, "accountStatus");
        accountStatus.Text = "";
        DriveDialog(() => RowClick("deviceRole"), dialog => dialog.Name == "deviceRoleDialog", dialog =>
        {
            PumpUntil(() => Find<Button>(dialog, "refreshDma").Enabled);
            Find<ComboBox>(dialog, "dmaReadEndpoint").Text = "6";
            observedCharacter = "修改编号前读取的角色";
            Find<Button>(dialog, "checkHardware").PerformClick();
            var saveProfile = Find<Button>(dialog, "saveProfile");
            PumpUntil(() => saveProfile.Enabled && Find<Label>(dialog, "hardwareMessage").Text.Contains(observedCharacter));
            Find<ComboBox>(dialog, "dmaReadEndpoint").Text = "5";
            Require(Find<Label>(dialog, "hardwareMessage").Text.Contains("重新测试"));
            saveProfile.PerformClick();
            PumpUntil(() => dialog.DialogResult == DialogResult.OK);
        });
        PumpUntil(() => accountStatus.Text == "设备与角色配置已保存。");
        Require(SameAccount(accounts.Load().Single(), editedAccount) && accounts.ListHardware().Single() == editedHardware);

        static void RequireIdentityFieldsRemoved(Form dialog)
        {
            foreach (var field in new[] { "newCharacterName", "newGameAccount", "newGamePassword" })
                Require(dialog.Controls.Find(field, true).Length == 0);
        }

        typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Find<CheckBox>(form, "selectAllAccounts"), [EventArgs.Empty]);
        Require(start.Enabled && stop.Enabled && remove.Enabled && grid.Rows[0].Cells["checked"].Value is true);
        RowClick("workerToggle");
        PumpUntil(() => Find<Label>(form, "accountStatus").Text == "后台任务已启动。");
        Require(grid.Rows[0].Cells["state"].Value is "后台运行中" &&
            grid.Rows[0].Cells["workerToggle"].FormattedValue is "停止");
        fixture.Devices.FailDiscovery = true;
        var readsBeforeView = characterReads;
        var probesBeforeView = fixture.Devices.DmaProbes;
        DriveDialog(() => RowClick("deviceRole"), dialog => dialog.Name == "deviceRoleDialog", dialog =>
        {
            PumpUntil(() => Find<Label>(dialog, "hardwareMessage").Text.Contains("只读"));
            Require(!Find<Button>(dialog, "saveProfile").Enabled && !Find<Button>(dialog, "checkHardware").Enabled &&
                !Find<Button>(dialog, "refreshDma").Enabled && Find<TextBox>(dialog, "profileName").Text == "修改账号");
            Require(runtime.Get(editedAccount.Id).Active && runtime.Get(editedAccount.Id).ProcessId == 42);
            Require(characterReads == readsBeforeView && fixture.Devices.DmaProbes == probesBeforeView);
            Require(SameAccount(accounts.Load().Single(), editedAccount) && accounts.ListHardware().Single() == editedHardware);
        });
        fixture.Devices.FailDiscovery = false;
        PumpUntil(() => !form.IsConfigurationBusy);
        RowClick("workerToggle");
        PumpUntil(() => Find<Label>(form, "accountStatus").Text == "后台任务已停止。");
        Require(grid.Rows[0].Cells["state"].Value is "未运行" &&
            grid.Rows[0].Cells["workerToggle"].FormattedValue is "启动");
        start.PerformClick();
        PumpUntil(() => Find<Label>(form, "accountStatus").Text == "后台任务已启动。");
        Require(grid.Rows[0].Cells["workerToggle"].FormattedValue is "停止");
        stop.PerformClick();
        PumpUntil(() => Find<Label>(form, "accountStatus").Text == "后台任务已停止。");
        Require(grid.Rows[0].Cells["workerToggle"].FormattedValue is "启动");
        var gameDirectory = AccountConfigurationTests.WriteClientDirectory(Path.Combine(fixture.Root, "shared-game"));
        DriveDialog(global.PerformClick, dialog => dialog.Name == "globalSettingsDialog", dialog =>
        {
            Find<NumericUpDown>(dialog, "logRetentionHours").Value = 48;
            var readCache = Find<NumericUpDown>(dialog, "readCacheMs");
            Require(readCache.Value == 150 && readCache.Increment == 50);
            Find<TextBox>(dialog, "globalNavigationClientDirectory").Text = gameDirectory;
            var save = Find<Button>(dialog, "saveGlobalSettings");
            readCache.Value = 151;
            save.PerformClick();
            Require(save.Enabled && dialog.DialogResult == DialogResult.None && workspace.Settings.Load().ReadCacheMs == 150);
            readCache.Value = 200;
            save.PerformClick();
            PumpUntil(() => dialog.DialogResult == DialogResult.OK);
        });
        Require(workspace.Settings.Load() is { LogRetentionHours: 48, ReadCacheMs: 200 } &&
            workspace.NavigationClient.ReadConfiguredDirectory() == gameDirectory);
        DriveDialog(global.PerformClick, dialog => dialog.Name == "globalSettingsDialog", dialog =>
            DriveDialog(Find<Button>(dialog, "openHardware").PerformClick, child => child.Name == "hardwareForm", hardware =>
            {
                var list = Find<ListBox>(hardware, "hardwareProfiles");
                var save = Find<Button>(hardware, "saveProfile");
                PumpUntil(() => save.Enabled, timeoutSeconds: 12);
                Require(list.Items.Count == 1 && list.Text == "修改账号");
                Find<ComboBox>(hardware, "dmaReadEndpoint").Text = "6";
                save.PerformClick();
                PumpUntil(() => save.Enabled && Find<Label>(hardware, "hardwareMessage").Text == "硬件配置已保存。", timeoutSeconds: 12);
            }));
        PumpUntil(() => grid.Rows.Count == 1 && remove.Enabled && !form.IsConfigurationBusy, timeoutSeconds: 12);
        Require(accounts.ListHardware().Single().DmaReadEndpoint == "fpga://devindex=6");
        Require(grid.Rows[0].Cells["checked"].Value is true);
        DriveDialog(remove.PerformClick, dialog => dialog.Name == "themedMessageDialog",
            dialog => Find<Button>(dialog, "messageOK").PerformClick());
        PumpUntil(() => grid.Rows.Count == 0 && accountStatus.Text.Contains("已删除"));
        Require(accounts.Load().Count == 0 && accounts.ListHardware().Count == 0);
        DriveDialog(global.PerformClick, dialog => dialog.Name == "globalSettingsDialog", dialog =>
            DriveDialog(Find<Button>(dialog, "openHardware").PerformClick, child => child.Name == "hardwareForm", hardware =>
            {
                var list = Find<ListBox>(hardware, "hardwareProfiles");
                PumpUntil(() => Find<Label>(hardware, "hardwareMessage").Text.Contains("添加账号"));
                Require(list.Items.Count == 0 && !Find<Button>(hardware, "saveProfile").Enabled);
            }));
        PumpUntil(() => !form.IsConfigurationBusy, timeoutSeconds: 12);
        exit.PerformClick();
        PumpUntil(() => !form.Visible);

        void RowClick(string column)
        {
            var dispatch = typeof(DataGridView).GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            dispatch.Invoke(grid, [new DataGridViewCellEventArgs(grid.Columns[column].Index, 0)]);
        }
    }

    private static void AccountManagerRadar()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var second = accounts.Add(Profile(2), "", fixture.Online);
        var paths = new WowDataPaths(fixture.Root);
        var workspace = new ConsoleWorkspace(fixture.Root, paths, new ProductConfiguration(), new FakeAccountRuntime());
        using var cleanup = new TestWorkspaceCleanup(workspace);
        var reads = new List<Guid>();
        using var manager = new AccountManagerForm(accounts, fixture.Setup, workspace,
            readNavigationPosition: (account, _) =>
            {
                reads.Add(account.Id);
                return Task.FromResult(new RoutePosition(1, new(-40, -50, 20), DateTimeOffset.UtcNow));
            }, radarMaps: new JsonNavigationRadarStore(paths.RadarMaps, 71139))
            { ShowInTaskbar = false, Opacity = 0 };
        manager.Show();
        var grid = Find<DataGridView>(manager, "accountList");
        PumpUntil(() => grid.Rows.Count == 2);
        var row = grid.Rows.Cast<DataGridViewRow>().Single(r => ((AccountProfile)r.Tag!).Id == second);
        Require(row.Cells["radar"].FormattedValue is "雷达" &&
            grid.GetCellDisplayRectangle(grid.Columns["workerToggle"].Index, row.Index, false).Right <= grid.ClientSize.Width);
        var dispatch = typeof(DataGridView).GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void ClickRadar() => dispatch.Invoke(grid, [new DataGridViewCellEventArgs(grid.Columns["radar"].Index, row.Index)]);
        ClickRadar();
        PumpUntil(() => reads.Count > 0);
        static IEnumerable<NavigationRadarForm> Radars() =>
            System.Windows.Forms.Application.OpenForms.OfType<NavigationRadarForm>();
        var radar = Radars().Single();
        Require(radar.Owner is null && !radar.Modal);
        Require(radar.Text.Contains(((AccountProfile)row.Tag!).Name) && reads.All(id => id == second));
        ClickRadar();
        Require(Radars().Single() == radar);
        radar.Close();
        PumpUntil(() => radar.IsDisposed);
        ClickRadar();
        PumpUntil(() => Radars().Any());
        Radars().Single().Close();
        PumpUntil(() => !Radars().Any());

        var pairs = new List<(Guid Id, AccountSettingsForm Settings, NavigationRadarForm Radar)>();
        foreach (DataGridViewRow item in grid.Rows)
        {
            dispatch.Invoke(grid, [new DataGridViewCellEventArgs(grid.Columns["settings"].Index, item.Index)]);
            var settings = System.Windows.Forms.Application.OpenForms.OfType<AccountSettingsForm>()
                .Single(form => pairs.All(pair => pair.Settings != form));
            Find<TabControl>(settings, "accountSettingsTabs").SelectTab("huntSettingsPage");
            Find<ComboBox>(settings, "hangupMode").SelectedIndex = (int)HuntMode.Free;
            Find<Button>(settings, "pickFreeHuntStart").PerformClick();
            var picker = settings.OwnedForms.OfType<NavigationRadarForm>().Single();
            Require(!picker.Modal && picker.Text.Contains(((AccountProfile)item.Tag!).Name));
            Find<NumericUpDown>(settings, "freeLevelsBelow").Value = pairs.Count + 1;
            pairs.Add((((AccountProfile)item.Tag!).Id, settings, picker));
        }
        Require(manager.Enabled && pairs.Count == 2 && pairs.All(p => p.Settings.Enabled && p.Radar.Visible));
        foreach (var pair in pairs)
        {
            var save = Find<Button>(pair.Settings, "saveAccountSettings");
            save.PerformClick();
            PumpUntil(() => pair.Settings.HasSaved && save.Enabled);
        }
        var saved = accounts.Load().ToDictionary(account => account.Id);
        Require(saved[pairs[0].Id].Automation.FreeHunt.LevelsBelow == 1 &&
            saved[pairs[1].Id].Automation.FreeHunt.LevelsBelow == 2);
        pairs[0].Settings.Close();
        PumpUntil(() => pairs[0].Radar.IsDisposed);
        Require(pairs[1].Settings.Enabled && pairs[1].Radar.Visible);
        pairs[1].Settings.Close();
        PumpUntil(() => !Radars().Any());
    }

    private static void AccountCharacterColumn()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "已保存角色", fixture.Online);
        var runtime = new FakeAccountRuntime();
        var workspace = new ConsoleWorkspace(fixture.Root, new WowDataPaths(fixture.Root), new ProductConfiguration(), runtime);
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        using var form = new AccountManagerForm(accounts, fixture.Setup, workspace) { ShowInTaskbar = false, Opacity = 0 };
        form.Show();
        var grid = Find<DataGridView>(form, "accountList");
        PumpUntil(() => grid.Rows.Count == 1);
        var role = grid.Rows[0].Cells["role"];
        Require(role.Value is "— | — | 已保存角色");
        runtime.StartAsync(id, default).GetAwaiter().GetResult();
        runtime.SetCharacter(id, new(default, "Mccrea", 25, 3));
        PumpUntil(() => role.Value is "25 | 猎人 | Mccrea");
        runtime.SetCharacter(id, new(default, "Mccrea", 26, 3));
        PumpUntil(() => role.Value is "26 | 猎人 | Mccrea");
        runtime.StopAsync(id, default).GetAwaiter().GetResult();
        PumpUntil(() => role.Value is "— | — | 已保存角色");
    }

    private static void LanguageSettingsFlow()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var store = new JsonManagerSettingsStore(paths.Settings);
        Require(store.Load().UiLanguage == UiText.Chinese);
        Directory.CreateDirectory(paths.Config);
        File.WriteAllText(paths.Settings, """{"uiLanguage":"unknown"}""");
        Require(store.Load().UiLanguage == UiText.Chinese);
        File.WriteAllText(paths.Settings, """{"logRetentionHours":48}""");
        Require(store.Load() is { UiLanguage: UiText.Chinese, LogRetentionHours: 48 });

        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "测试角色", fixture.Online);
        var runtime = new FakeAccountRuntime();
        runtime.StartAsync(id, CancellationToken.None).GetAwaiter().GetResult();
        runtime.SetCharacter(id, new(default, "测试角色", 25, 6, 10002));
        var workspace = new ConsoleWorkspace(fixture.Root, paths, new ProductConfiguration(), runtime);
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        using var form = new AccountManagerForm(accounts, fixture.Setup, workspace) { ShowInTaskbar = false, Opacity = 0 };
        form.Show();
        var grid = Find<DataGridView>(form, "accountList");
        var global = Find<Button>(form, "globalSettings");
        PumpUntil(() => grid.Rows.Count == 1);
        Require(form.Text == "WOW · 账号管理");
        grid.Rows[0].Cells["checked"].Value = true;
        Require(global.Text == "全局设置" && grid.Rows[0].Cells["state"].Value is "后台运行中" &&
            grid.Rows[0].Cells["workerToggle"].FormattedValue is "停止");

        try
        {
            ChangeLanguage(expected: 0, select: 1, save: false);
            Require(global.Text == "全局设置" && store.Load().UiLanguage == UiText.Chinese);
            ChangeLanguage(expected: 0, select: 1, save: true);
            Require(form.Text == "WOW · Account Manager");
            Require(global.Text == "Global Settings" && grid.Columns["role"].HeaderText == "Character");
            Require(grid.Columns["wallet"].HeaderText == "Bag Gold" && grid.Rows[0].Cells["wallet"].Value is "1g 0s 2c" &&
                grid.GetCellDisplayRectangle(grid.Columns["workerToggle"].Index, 0, false).Right <= grid.ClientSize.Width);
            Require(grid.Columns["runDuration"].HeaderText == "Run Time" && grid.Columns["deathCount"].HeaderText == "Deaths");
            Require(grid.Rows[0].Cells["settings"].FormattedValue is "Settings" && grid.Rows[0].Cells["radar"].FormattedValue is "Radar" &&
                grid.Rows[0].Cells["state"].Value is "Running" && grid.Rows[0].Cells["checked"].Value is true &&
                grid.Rows[0].Cells["role"].Value is "25 | Death Knight | 测试角色" && runtime.StopAllCalls == 0);
            Require(!grid.Columns.Contains("schedule") && grid.Columns["workerToggle"].HeaderText == "Action" &&
                grid.Rows[0].Cells["workerToggle"].FormattedValue is "Stop");
            Require(new JsonManagerSettingsStore(paths.Settings).Load() is { UiLanguage: UiText.English, LogRetentionHours: 48 });

            DriveDialog(Find<Button>(form, "addAccount").PerformClick, dialog => dialog.Name == "addAccountHardware", dialog =>
            {
                Require(dialog.Text.EndsWith("Add Account", StringComparison.Ordinal));
                Require(Find<Button>(dialog, "checkHardware").Text == "Test Connection");
            });

            using var accountSettings = new AccountSettingsForm(accounts.Load().Single(), accounts,
                new JsonAccountSchemeStore(paths.AccountSchemes));
            Require(accountSettings.Text.StartsWith("Account Settings", StringComparison.Ordinal));
            Require(Find<TabPage>(accountSettings, "skillSettingsPage").Text == "Skills");
            Require(UiText.Format("已删除 {0} 条账号配置。", 3) == "Deleted 3 account configurations.");

            ChangeLanguage(expected: 1, select: 0, save: true);
            Require(!store.Load().UsePreparedNavigationMap);
            Require(global.Text == "全局设置" && grid.Rows[0].Cells["state"].Value is "后台运行中" &&
                store.Load().UiLanguage == UiText.Chinese);
        }
        finally { UiText.Language = UiText.Chinese; }

        void ChangeLanguage(int expected, int select, bool save)
        {
            DriveDialog(global.PerformClick, dialog => dialog.Name == "globalSettingsDialog", dialog =>
            {
                var picker = Find<ComboBox>(dialog, "uiLanguage");
                var preparedMap = Find<CheckBox>(dialog, "usePreparedNavigationMap");
                Require(preparedMap.Checked == (expected == 1));
                preparedMap.Checked = !preparedMap.Checked;
                var readCache = Find<NumericUpDown>(dialog, "readCacheMs");
                Require(SettingsFieldFrame(readCache).Parent!.Controls.OfType<Label>().Single().Text == "HC");
                var directory = SettingsFieldFrame(Find<TextBox>(dialog, "globalNavigationClientDirectory"));
                var browse = Find<Button>(dialog, "browseGlobalNavigationClient");
                Require(directory.Parent == browse.Parent && directory.Top == browse.Top && directory.Height == browse.Height);
                var saveButton = Find<Button>(dialog, "saveGlobalSettings");
                var cancelButton = Find<Button>(dialog, "cancelGlobalSettings");
                Require(saveButton.PointToScreen(Point.Empty).X > cancelButton.PointToScreen(Point.Empty).X &&
                    saveButton.PointToScreen(new Point(0, saveButton.Height)).Y <=
                        dialog.PointToScreen(new Point(0, dialog.ClientSize.Height)).Y);
                Require(picker.DropDownStyle == ComboBoxStyle.DropDownList && picker.SelectedIndex == expected &&
                    picker.GetItemText(picker.Items[0]) == "中文" && picker.GetItemText(picker.Items[1]) == "English");
                picker.SelectedIndex = select;
                if (save)
                {
                    Find<Button>(dialog, "saveGlobalSettings").PerformClick();
                    PumpUntil(() => dialog.DialogResult == DialogResult.OK);
                }
                else Find<Button>(dialog, "cancelGlobalSettings").PerformClick();
            });
        }
    }

    private static void AccountManagerShutdownFlow()
    {
        using var fixture = new Fixture();
        var runtime = new FakeAccountRuntime();
        var workspace = new ConsoleWorkspace(fixture.Root, new WowDataPaths(fixture.Root), new ProductConfiguration(), runtime);
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        using var manager = new AccountManagerForm(fixture.NewAccounts(), fixture.Setup, workspace)
        {
            Opacity = 0, ShowInTaskbar = false
        };
        manager.Show();
        PumpUntil(() => Find<Label>(manager, "accountStatus").Text.Contains("创建第一条配置"));

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = manager.RunConfigurationAsync(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cleaning.TrySetResult(); await release.Task; }
        });
        try
        {
            var overlap = false;
            var rejected = manager.RunConfigurationAsync(_ => { overlap = true; return Task.CompletedTask; });
            PumpUntil(() => rejected.IsCompleted);
            Require(!overlap && Find<Label>(manager, "accountStatus").Text.Contains("正在修改配置"));

            using var inner = new Form { Opacity = 0, ShowInTaskbar = false };
            using var outer = new Form { Opacity = 0, ShowInTaskbar = false };
            var order = new List<string>();
            inner.FormClosed += (_, _) => order.Add("inner");
            outer.FormClosing += (_, e) => e.Cancel = !inner.IsDisposed;
            outer.FormClosed += (_, _) => order.Add("outer");
            manager.AddOwnedForm(outer);
            outer.AddOwnedForm(inner);
            outer.Show();
            inner.Show();

            runtime.FailNextStopAll = true;
            var exit = Find<Button>(manager, "exitApp");
            exit.PerformClick();
            PumpUntil(() => cleaning.Task.IsCompleted);
            Require(manager.Visible && runtime.StopAllCalls == 0 && order.SequenceEqual(["inner", "outer"]));
            release.TrySetResult();
            PumpUntil(() => active.IsCompleted && manager.Enabled && runtime.StopAllCalls == 1);
            Require(manager.Visible);
            var fresh = manager.RunConfigurationAsync(token =>
            {
                Require(!token.IsCancellationRequested);
                return Task.CompletedTask;
            });
            PumpUntil(() => fresh.IsCompleted);
            exit.PerformClick();
            PumpUntil(() => !manager.Visible);
            Require(runtime.StopAllCalls == 2);
        }
        finally
        {
            release.TrySetResult();
            PumpUntil(() => active.IsCompleted);
        }
    }

    private static void DriveDialog(Action open, Func<Form, bool> match, Action<Form> use)
    {
        using var timer = new System.Windows.Forms.Timer { Interval = 20 };
        var clock = Stopwatch.StartNew();
        Exception? failure = null;
        var handled = false;
        timer.Tick += (_, _) =>
        {
            var dialog = System.Windows.Forms.Application.OpenForms.Cast<Form>().FirstOrDefault(match);
            if (dialog is null && clock.Elapsed < TimeSpan.FromSeconds(3))
                return;
            timer.Stop();
            if (dialog is null)
            {
                failure = new TimeoutException("Expected dialog did not open.");
                System.Windows.Forms.Application.OpenForms.Cast<Form>().FirstOrDefault(x => x.Modal)?.Close();
                return;
            }
            try
            {
                dialog.Opacity = 0;
                use(dialog);
                handled = true;
            }
            catch (Exception error) { failure = error; }
            finally { if (dialog.Visible) dialog.Close(); }
        };
        timer.Start();
        open();
        timer.Stop();
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        Require(handled);
    }

    private static T Find<T>(Form form, string name) where T : Control =>
        (T)form.Controls.Find(name, searchAllChildren: true).Single();

    private static void PumpUntil(Func<bool> ready, int timeoutSeconds = 3)
    {
        var timeout = Stopwatch.StartNew();
        while (!ready() && timeout.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(1);
        }
        Require(ready());
    }

    private static HardwareProfile Profile(int number) => new(
        Guid.Empty, $"配置 {number}", $"port:{number}", $"instance:{number}", $"DMA {number}",
        $"fpga://devindex={number}", new KmBoxAddress($"127.0.0.{number}", 50272, $"{number:X8}"));

    private static DmaDeviceChoice Device(int number) => new(
        $"port:{number}", $"instance:{number}", $"DMA {number}", $"USB {number}", true, [$"alias:{number}"]);

    private static void Expect<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static void Require(bool assertion)
    {
        if (!assertion)
            throw new InvalidOperationException("Assertion failed.");
    }

    private static bool SameAccount(AccountProfile left, AccountProfile right) =>
        JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("wow-hardware-tests-").FullName;
        public string Root => _directory;
        public DmaDeviceList Online { get; } = new(Enumerable.Range(1, 8).Select(Device).ToArray(), []);
        public FakeDevices Devices { get; }
        public HardwareSetup Setup { get; }
        public WindowsLoginPasswordProtector Passwords { get; } = new();
        public string Path => System.IO.Path.Combine(_directory, "hardware.json");
        public string AccountsPath => System.IO.Path.Combine(_directory, "accounts.json");

        public Fixture()
        {
            Devices = new FakeDevices(Online);
            Setup = NewSetup();
        }

        public HardwareSetup NewSetup() => new(new JsonHardwareProfileStore(Path), Devices);
        public AccountSetup NewAccounts() => new(new JsonAccountProfileStore(AccountsPath), Setup, Passwords);
        public void Dispose()
        {
            // A background schedule refresh may still hold weekly-rest.json.lock as the form closes.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(_directory, recursive: true);
                    return;
                }
                catch (IOException error) when (error.HResult == unchecked((int)0x80070020) && attempt < 20)
                {
                    Thread.Sleep(25);
                }
            }
        }
    }

    private sealed class TestWorkspaceCleanup(ConsoleWorkspace workspace) : IDisposable
    {
        public void Dispose() => workspace.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class RecordingFolderLauncher : IFolderLauncher
    {
        public TaskCompletionSource<(string Directory, int ThreadId)> Opened { get; } = new();

        public OperationResult Open(string directory)
        {
            Opened.TrySetResult((directory, Environment.CurrentManagedThreadId));
            return OperationResult.Ok();
        }
    }

    private sealed class FakeAccountRuntime : IAccountRuntime
    {
        private readonly Dictionary<Guid, AccountWorkerView> _active = [];
        public string? StartFailure { get; set; }
        public bool FailNextStopAll { get; set; }
        public int StopAllCalls { get; private set; }
        public AccountWorkerView Get(Guid id) => _active.TryGetValue(id, out var view) ? view : new("未运行");
        public Task RefreshAsync(Guid id, CancellationToken token) => Task.CompletedTask;
        public Task StartAsync(Guid id, CancellationToken token, AccountRunStats? resume = null, bool scheduled = false)
        {
            if (StartFailure is { } error) throw new InvalidOperationException(error);
            _active.TryAdd(id, new("后台运行中", 42, DateTimeOffset.UtcNow, true, KillCount: 0, DeathCount: 0));
            return Task.CompletedTask;
        }
        internal void SetBagStop(Guid id) => _active[id] = new("包满炉石已落地，脚本已停止") { BagReturnStopped = true };
        internal void SetKills(Guid id, long count, DateTimeOffset started) =>
            _active[id] = _active[id] with { KillCount = count, Started = started };
        internal void SetActivity(Guid id, string name) =>
            _active[id] = _active[id] with { Activity = new(name, DateTimeOffset.UtcNow.AddSeconds(-65)) };
        internal void SetDeaths(Guid id, long count) => _active[id] = _active[id] with { DeathCount = count };
        internal void SetCharacter(Guid id, CharacterIdentity character) => _active[id] = _active[id] with { Character = character };
        public Task StopAsync(Guid id, CancellationToken token) { _active.Remove(id); return Task.CompletedTask; }
        public Task StopAllAsync(CancellationToken token)
        {
            StopAllCalls++;
            if (FailNextStopAll)
            {
                FailNextStopAll = false;
                throw new IOException("Simulated worker stop failure.");
            }
            _active.Clear();
            return Task.CompletedTask;
        }
    }

    private static IEnumerable<(string Name, Action Test)> MigratedTests()
    {
        foreach (var type in new[] { typeof(LicenseTests), typeof(FileLogCodecTests),
            typeof(FileLogCompactionTests), typeof(DailyScheduleTests), typeof(DailyScheduleRunnerTests),
            typeof(MainWindowOperationsTests), typeof(InputCapabilityTests), typeof(KmBoxColdResetTests),
            typeof(ProcessExitReconcilerTests), typeof(RuntimeUtilityTests) })
        foreach (var test in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.ReturnType == typeof(Task) && m.GetParameters().Length == 0))
            yield return ($"{type.Name}.{test.Name}", () =>
                Task.Run((Func<Task>)test.CreateDelegate(typeof(Func<Task>))).GetAwaiter().GetResult());
    }

    private sealed class BlockAccountWriteStore(string path) : IAccountProfileStore
    {
        private readonly JsonAccountProfileStore _inner = new(path);
        public IReadOnlyList<AccountProfile> Load() => _inner.Load();
        public IReadOnlyList<AccountProfile> Update(Func<IReadOnlyList<AccountProfile>, IReadOnlyList<AccountProfile>> apply,
            Action? rollback = null) => _inner.Update(current =>
        {
            var result = apply(current);
            Directory.CreateDirectory(path);
            return result;
        }, rollback);
    }

    private sealed class FakeDevices(DmaDeviceList online) : IHardwareDevices
    {
        public int DmaProbes { get; private set; }
        public string? LastDmaEndpoint { get; private set; }
        public KmBoxAddress? LastKmBoxAddress { get; private set; }
        public bool FailDma { get; set; }
        public bool FailDiscovery { get; set; }
        public ConnectionCheck? DmaResult { get; set; }
        public ConnectionCheck? KmBoxResult { get; set; }
        public bool WaitForCancellation { get; set; }
        public IReadOnlyList<DmaOccupation> Occupied { get; set; } = online.Occupied;

        public Task<DmaDeviceList> DiscoverAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (FailDiscovery) throw new Exception("只读页面不能探测设备");
            return Task.FromResult(online with { Occupied = Occupied });
        }

        public string NormalizeDmaReadEndpoint(string endpoint)
        {
            var candidate = endpoint.Trim();
            const string prefix = "fpga://devindex=";
            if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                candidate = candidate[prefix.Length..];
            if (!int.TryParse(candidate, out var index) || index < 0)
                throw new ArgumentException("读取编号无效。");
            return prefix + index;
        }

        public KmBoxAddress NormalizeKmBoxAddress(KmBoxAddress address)
        {
            if (address.IpAddress.Length == 0 || address.Port <= 0 || address.Mac.Length != 8)
                throw new ArgumentException("KMBox 地址无效。");
            return address;
        }

        public async Task<ConnectionCheck> CheckDmaAsync(string endpoint, CancellationToken token)
        {
            DmaProbes++;
            LastDmaEndpoint = endpoint;
            if (WaitForCancellation)
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return DmaResult ?? new ConnectionCheck(!FailDma, FailDma ? "模拟打开读取编号失败" : "模拟读取编号通过");
        }

        public Task<ConnectionCheck> CheckKmBoxAsync(KmBoxAddress address, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            LastKmBoxAddress = address;
            return Task.FromResult(KmBoxResult ?? new ConnectionCheck(true, "模拟握手通过"));
        }
    }
}
