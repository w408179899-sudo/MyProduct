using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void RestoredLandingTime()
    {
        var city = TaxiStation.Catalog.Single(x => x.EntryId == 3310);
        foreach (var stillFlying in new[] { false, true })
        {
            var clock = new Clock();
            var game = new Fake();
            var directory = new NamedStations([city]);
            var travel = new TaxiTravel(game, new TaxiFake(game, false), new FakeHuntNavigation { Taxis = directory },
                NoOpAppLogger.Instance, clock, 800);
            travel.Restore(new("maintenance", city.EntryId, Position(Start), clock.GetUtcNow(),
                TimeSpan.FromMinutes(6), clock.GetUtcNow(), city, 8610), () => { });
            void Observe(bool flying, int elapsed)
            {
                clock.Advance(elapsed);
                travel.WaitForFlight(FrameWorld() with { OnTaxi = flying,
                    Position = Position(city.Landing) with { CapturedAt = clock.GetUtcNow() } });
            }
            if (stillFlying) Observe(true, 90_000);
            Observe(false, stillFlying ? 30_000 : 600_000);
            Check(!travel.TakeRecoveryRequest(), "恢复时已经在目标落点，不能因休息超时而触发输入恢复。");
            Observe(false, 0);
            Check(!travel.TakeRecoveryRequest() && travel.AwaitingFlight && directory.Landings == 0,
                "等待落地稳定期间重复读取同版快照不应触发恢复或算作第二次到站。");
            Observe(false, 800);
            Check(!travel.TakeRecoveryRequest(), "稳定落地后不触发输入恢复。");
            Check(!travel.AwaitingFlight && directory.Landings == 1, "两份稳定落地快照应结束在途航班。");
            Check(stillFlying ? directory.Elapsed.TotalSeconds is > 120 and < 121 : directory.Elapsed == TimeSpan.Zero,
                "未重新观察到飞行时不能把休息时间写入共享航程。");
        }
    }

    internal static void RestAfterAuctionFlight()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkerWorkflowStore(folder.FullName);
            var trip = new HuntController.TripCheckpoint(Start, [], null, HuntController.MaintenancePhase.Return);
            var flight = new TaxiTravel.Flight("maintenance", 1572, Position(Start),
                DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(6), DateTimeOffset.UnixEpoch, OriginEntry: 1573);
            store.Save("hunt", new HuntController.Checkpoint(Scope.Player, Scope.Map, HuntMode.Free, trip,
                flight, FreeStarted: true));
            HuntController.ResumeAfterOnlineRest(store, Scope, NoOpAppLogger.Instance);
            Check(store.Read<HuntController.Checkpoint>("hunt") is { Flight: null, FreeStarted: false,
                Trip: { Phase: HuntController.MaintenancePhase.Return } restored } && restored.Resume == Start,
                "休息期间已确认炉石回城后应保留返程目标，不能重新等待此前的航班或记入休息时长。");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task IronforgeAuctionReturnAsync(bool restart = false, bool stationBlocked = false)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new WorkerWorkflowStore(folder.FullName);
            var resume = new HuntRoutePoint(-5005.441m, -3621.24m, 298.898m);
            var counter = new HuntRoutePoint(-4959.707m, -908.5015m, 503.8369m);
            var auctioneer = new CleanupNpcBinding(8720, "拍卖师雷姆斯", 0) { Position = counter, CanAuction = true };
            var trip = new HuntController.TripCheckpoint(resume, [], auctioneer, HuntController.MaintenancePhase.Return,
                UsedTaxi: true, ReturnStation: 1572);
            var session = Scope with { Map = 0 };
            store.Save("hunt", new HuntController.Checkpoint(session.Player, 0, HuntMode.Free, trip, FreeStarted: true));
            var clock = new Clock();
            var game = MaintenanceGame();
            game.World = game.World with { Session = session, Position = new(0, counter, clock.GetUtcNow()), OnTaxi = false };
            game.WorldRead = _ => Task.FromResult(game.World with { Position = game.World.Position with { CapturedAt = clock.GetUtcNow() } });
            game.Monsters = new(session, []) { Incomplete = true };
            var taxi = new TaxiFake(game, true);
            var log = new InMemoryAppLogger();
            var landed = false;
            var attempts = 0;
            CoordinateRoute? Walk(RoutePosition from, HuntRoutePoint to, double reach)
            {
                if (stationBlocked) return to == resume ? GroundRoute(from, to) : null;
                if (to != resume) return GroundRoute(from, to);
                Check(landed, "未落地时不能预先规划挂机点路线。");
                return ++attempts == 1 ? null : GroundRoute(from, to);
            }
            var nav = new FakeHuntNavigation
            {
                Near = Walk,
                MaintenanceLeg = Walk
            };
            HuntController Launch() => new(Settings with { Mode = HuntMode.Free }, game, log, [], [], clock, nav,
                new MaintenanceFake(game), taxi: taxi, workflows: store);
            var bot = Launch();
            if (stationBlocked)
            {
                await TickUntilAsync(bot, clock, () => log.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"));
                Check(taxi.Attempts == 0 && game.World.Position.Point == resume &&
                    log.Entries.Any(e => e.EventName == "hunt.travel.taxi_plan_exhausted"),
                    "连续无法走到飞行师时允许沿可达的地面路线返回。");
                return;
            }
            await TickUntilAsync(bot, clock, () => taxi.Attempts > 0 || bot.State == HuntState.MaintenanceBlocked);
            Check(taxi.Tickets.SingleOrDefault() == (1573u, 1572u) &&
                !log.Entries.Any(e => e.EventName == "hunt.maintenance.return_blocked"),
                "恢复铁炉堡拍卖返程时，即使城内怪物快照不完整，也应走到飞行师并购票返回塞尔萨玛。");
            await bot.TickAsync(default);
            if (restart) bot = Launch();
            var landing = TaxiStation.Catalog.Single(station => station.EntryId == 1572).Landing;
            game.World = game.World with { OnTaxi = false, Position = new(0, landing, clock.GetUtcNow()) };
            landed = true;
            if (restart)
            {
                await TickUntilAsync(bot, clock, () => store.Read<HuntController.Checkpoint>("hunt") is
                    { Flight: null, Trip.ReturnTaxi: true });
                bot = Launch();
            }
            await TickUntilAsync(bot, clock, () => log.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"));
            Check(game.World.Position.Point == resume && taxi.Attempts == 1 && attempts >= 2,
                "落地后寻路失败应原地重算，怪物快照不完整也要走回挂机点，只购票一次。");
        }
        finally { folder.Delete(true); }
    }

    internal static void AuctionFlightDirectory()
    {
        var a = TaxiStation.Catalog.Single(s => s.EntryId == 1572) with { Master = Start, Landing = Start };
        var b = TaxiStation.Catalog.Single(s => s.EntryId == 1573) with { Master = new(500,0,0), Landing = new(500,0,0) };
        var planner = new FakeHuntNavigation { Taxis = new NamedStations([a, b]) };
        PointTaxiRoute? Select(HuntRoutePoint goal) => PointTaxiRoute.Choose(planner, new(0, Start, DateTimeOffset.UnixEpoch),
            goal, RouteArrival.Ground(2), 800, null, HuntMonsterObstacles.Empty, default, out _);
        Check(Select(b.Landing)?.To.EntryId == b.EntryId, "跨站不足800码仍乘机");
        Check(Select(new(-1800,0,0)) is null, "同站超过800码仍步行");
        var nearVillage = a with { EntryId = 999, Master = new(250, 0, 0), Landing = new(250, 0, 0) };
        var returnPlanner = new FakeHuntNavigation { Taxis = new NamedStations([a, nearVillage, b]) };
        var preferred = PointTaxiRoute.Choose(returnPlanner, new(0, b.Master, DateTimeOffset.UnixEpoch),
            nearVillage.Landing, RouteArrival.Ground(2), 800, null, HuntMonsterObstacles.Empty, default,
            out _, preferred: a.EntryId);
        Check(preferred?.To.EntryId == a.EntryId, "返程优先使用来程站，忽略离挂机点更近的备选站。");
        var field = new HuntRoutePoint(-5345.445m, -2933.259m, 324.361m);
        var auction = new HuntRoutePoint(-4963.188m, -904.619m, 505.0881m);
        var resume = new HuntRoutePoint(-5138.221m, -2774.372m, 332.4728m);
        var village = new HuntRoutePoint(-5424.851m, -2929.872m, 347.5624m);
        var city = IronforgeMaintenance.Flight;
        var named = new TaxiStation(1573, 0, 0, "铁炉堡，丹莫罗", "Ironforge, Dun Morogh", city, city);
        var directory = new NamedStations([named, new(1572, 0, 0, "塞尔萨玛，洛克莫丹", "", village, village),
            new(999, 0, 0, "", "", auction with { X = auction.X - 600 }, auction)]);
        foreach (var source in new ITaxiDirectory?[] { directory, null })
        {
            var nav = new FakeHuntNavigation
            {
                Taxis = source,
                MaintenanceLeg = (a, b, _) => PathRecordingBuffer.Distance(a.Point, b) < 500 ? GroundRoute(a, b) : null
            };
            PointTaxiRoute? Trip(HuntRoutePoint start, HuntRoutePoint end, string purpose) =>
                PointTaxiRoute.Choose(nav, new(0, start, DateTimeOffset.UnixEpoch), end, RouteArrival.Ground(3),
                    800, null, HuntMonsterObstacles.Empty, default, out _, purpose: purpose);
            Check(Trip(field, auction, "maintenance") is { From.EntryId: 1572, To.EntryId: 1573, To.Verified: false },
                "普通拍卖要能使用未验证槽位的已知站名，不能用空名站或借用解锁记录。");
            Check(Trip(auction, resume, "maintenance") is { From.EntryId: 1573, To.EntryId: 1572 },
                "返程要能规划回原挂机区域。");
            Check(Trip(field, auction, "travel")?.To.EntryId == 1573, "普通旅行应使用相同的站点。");
        }
        Check(named.MatchesName("铁炉堡, 丹莫罗") && named.MatchesName("Ironforge,Dun Morogh") &&
            !named.MatchesName("铁炉堡") && !named.MatchesName("铁炉堡，其他"), "必须匹配完整站名。");
        Check(TaxiStation.Catalog.SequenceEqual(TaxiStationSeeds.All) &&
            TaxiStation.Catalog.All(s => s.Slot == 0 && !s.Verified),
            "旧行程恢复、无本地库和普通规划都应使用同一份完整内置目录。");
        foreach (var (entry, name) in new (uint, string)[] { (3615, "Crossroads"), (10378, "Camp Taurajo"), (16227, "Ratchet") })
            Check(TaxiStation.Catalog.Single(s => s.EntryId == entry).MatchesName(name + ", The Barrens"),
                "内置目录合并后不能丢失原先可核对的完整英文站名。");
        var from = TaxiStation.Catalog.Single(s => s.EntryId == 352);
        var to = TaxiStation.Catalog.Single(s => s.EntryId == 523);
        Check(PointTaxiRoute.EstimateFlightSeconds(from, to) == TaxiStationSeeds.FlightSeconds(352, 523),
            "没有本地库时仍使用内置方向耗时。");
    }

    private sealed class NamedStations(TaxiStation[] stations) : ITaxiDirectory
    {
        public IReadOnlyList<TaxiStation> Load(uint map, Guid player) => stations;
        public double? FlightSeconds(uint from, uint to) => null;
        public IReadOnlyList<TaxiIcon> MissingIcons(uint map, IReadOnlyList<TaxiIcon> visible) => [];
        public void SaveIcon(TaxiStation source, TaxiIcon icon, string label) => throw new NotSupportedException();
        public void Observe(TaxiStation source, Guid player, int[] visible, int slot, string label) => throw new NotSupportedException();
        internal int Landings;
        internal TimeSpan Elapsed;
        public void Landed(TaxiStation station, HuntRoutePoint point, uint from, TimeSpan elapsed)
        {
            Landings++;
            Elapsed = elapsed;
        }
    }
}
