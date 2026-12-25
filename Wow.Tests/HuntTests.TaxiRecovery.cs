using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task TaxiNamedStopsAsync()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "camp-npcs.json");
            var log = new InMemoryAppLogger();
            var source = TaxiStation.Catalog.Single(s => s.EntryId == 12616) with { EntryId = 98001, Slot = 0, HintSlot = 0 };
            var target = TaxiStation.Catalog.Single(s => s.EntryId == 3615) with { EntryId = 98002, Slot = 0, HintSlot = 0 };
            RadarNpcCollector.Save(file, [new CampNpc(Guid.NewGuid(), source.EntryId, "出发管理员", 1, source.Master,
                CampNpcServices.Flight), new CampNpc(Guid.NewGuid(), target.EntryId, "到达管理员", 1, target.Master,
                CampNpcServices.Flight)], log, "manual");
            var stale = new TaxiButton(23, new(231, 169, 15, 15));
            var known = new TaxiButton(10, new(263, 225, 15, 15));
            var fixture = new TaxiBoardingFixture();
            fixture.ObserveWindow = ui => !ui.MapOpen ? ui : ui with
            {
                Buttons = [stale, ui.Buttons[1], known, ui.Buttons[0] with { Slot = 24 }],
                Label = stale.Bounds.Contains(ui.Cursor.Position) ? "另一个营地" :
                    known.Bounds.Contains(ui.Cursor.Position) ? "血毒河，费伍德森林" : ui.Label,
                Detail = stale.Bounds.Contains(ui.Cursor.Position) ? "你在这里" :
                    known.Bounds.Contains(ui.Cursor.Position) ? "20|A:coin-copper:14:14:2:0|a" : ui.Detail
            };
            await fixture.BoardAsync(directory: new RadarTaxiDirectory(file, log), source: source, destination: target);
            Check(fixture.TicketClicks == 1 && fixture.Submissions == 1, "无槽位也应按完整站名和票价只购票一次");
            var loaded = new RadarTaxiDirectory(file, log).Load(1, Scope.Player);
            var origin = loaded.Single(s => s.EntryId == source.EntryId);
            Check(origin.SearchSlot == 24 && origin.MatchesName(source.ChineseName),
                "不能把其他站的本站提示写进返程站点");
            Check(loaded.Single(s => s.EntryId == target.EntryId) is { Slot: 3, Verified: true },
                "按名称找到的真实目的站槽位应被当前角色复用");
            Check(fixture.Logs.Count(e => e.EventName == "hunt.maintenance.taxi_button_hover") == 1,
                "寻找本站时已检查过的按钮不应在选站时全部重复悬停");
            Check(!fixture.Logs.Any(e => e.EventName == "taxi.station.tooltip" && e.Fields["slot"] is 10),
                "无槽位出发站优先查找完整内置目录外的按钮");
        }
        finally { root.Delete(true); }
    }

    internal static async Task TaxiNamedStopRequiresFareAsync()
    {
        var fixture = new TaxiBoardingFixture();
        var target = TaxiStation.Catalog.Single(s => s.EntryId == 3615) with { Slot = 0, HintSlot = 0 };
        fixture.ObserveWindow = ui => !ui.MapOpen ? ui : ui with
        {
            Buttons = [..ui.Buttons.Reverse()],
            Detail = target.MatchesName(ui.Label) ? "无法直达" : ui.Detail
        };
        await fixture.BoardAsync(destination: target);
        Check(fixture.TicketClicks == 0 && fixture.Submissions == 0 && fixture.ReloadCommands == 0,
            "无有效航线时不可提交、重载或更换目的站");
        Check(fixture.Logs.Count(e => e.EventName == "hunt.maintenance.taxi_button_hover") == 1,
            "已按站名找到目的地且等待报价超时，不再遍历其他航点");
    }

    internal static async Task TaxiAutoSurveyAsync(bool fail)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "camp-npcs.json");
            TaxiButton[] extra = [new(5, new(312,459,15,15)), new(7, new(342,496,15,15)), new(10, new(185,180,15,15))];
            async Task<int[]> Run()
            {
                var fixture = new TaxiBoardingFixture();
                fixture.ObserveWindow = ui =>
                {
                    if (!ui.MapOpen) return ui;
                    var hit = extra.FirstOrDefault(b => b.Bounds.Contains(ui.Cursor.Position));
                    return ui with
                    {
                        MapBounds = new(15,45,553,570), Buttons = [..ui.Buttons, ..extra],
                        Label = hit == null ? ui.Label : $"新站{hit.Slot}",
                        Detail = hit == null ? ui.Detail : fail ? "无报价" : "45|A:coin-copper:14:14:2:0|a"
                    };
                };
                await fixture.BoardAsync(directory: new RadarTaxiDirectory(file, new InMemoryAppLogger()));
                Check(fixture.Submissions == 1 && fixture.TicketClicks == 1, "采集不影响原目的地且只买一次票");
                return fixture.Logs.Where(e => e.EventName == "taxi.survey.hover")
                    .Select(e => Convert.ToInt32(e.Fields["slot"])).ToArray();
            }
            var first = await Run();
            Check(first.SequenceEqual([5,7]), "只补两个新按钮，跳过已知站点");
            var second = await Run();
            if (fail)
            {
                Check(second.Length == 2, "无报价不能记成已完成");
                return;
            }
            Check(second.SequenceEqual([10]) && (await Run()).Length == 0, "重开数据库只补缺项");
            var directory = new RadarTaxiDirectory(file, new InMemoryAppLogger());
            Check(!directory.Load(1, Guid.NewGuid()).Any(s => s.ChineseName.StartsWith("新站")),
                "未绑定管理员的名称不能直接成为落点");
            var master = new HuntRoutePoint(100,200,30);
            RadarNpcCollector.Save(file, [new CampNpc(Guid.NewGuid(), 99991, "飞行师", 1, master,
                CampNpcServices.Flight)], new InMemoryAppLogger(), "manual");
            var station = directory.Load(1, Scope.Player).Single(s => s.EntryId == 99991);
            directory.Observe(station, Scope.Player, [5], 5, "新站5");
            var other = directory.Load(1, Guid.NewGuid()).Single(s => s.EntryId == 99991);
            Check(other.HoverHint == extra[0].Bounds && other.Slot == 0 && !other.Verified,
                "本站核实后跨角色复用坐标，解锁证据隔离");
        }
        finally { root.Delete(true); }
    }

    internal static async Task TaxiSurveyInterruptedAsync(bool cancel)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "camp-npcs.json");
            var directory = new RadarTaxiDirectory(file, new InMemoryAppLogger());
            var fixture = new TaxiBoardingFixture();
            var extra = new TaxiButton(5, new(312,459,15,15));
            using var stop = new CancellationTokenSource();
            var interrupted = false;
            fixture.ObserveWindow = ui =>
            {
                if (!ui.MapOpen) return ui;
                if (!interrupted && extra.Bounds.Contains(ui.Cursor.Position))
                {
                    interrupted = true;
                    // A user stop is external to the provider's capture lock.
                    if (cancel) stop.CancelAfter(1);
                }
                return ui with { MapBounds = new(15,45,553,570),
                    Buttons = interrupted ? ui.Buttons : [..ui.Buttons, extra] };
            };
            try { await fixture.BoardAsync(stop.Token, directory: directory); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(interrupted && fixture.TicketClicks == (cancel ? 0 : 1) && fixture.Submissions == fixture.TicketClicks,
                "采集被打断时尊重手停，按钮消失后仍可继续正常选站");
            Check(directory.MissingIcons(1, [new(extra.Slot, extra.Bounds)]).Count == 1,
                "中断不能写入未经核实的航点");
        }
        finally { root.Delete(true); }
    }

    internal static async Task TaxiHintAsync(string scenario)
    {
        var fixture = new TaxiBoardingFixture();
        var target = TaxiStation.Catalog.Single(s => s.EntryId == 3615) with
            { Slot = 0, HintSlot = 3, HoverHint = fixture.Destination.Bounds };
        fixture.ObserveWindow = ui => !ui.MapOpen ? ui : ui with
        {
            MapBounds = new(scenario == "layout" ? 20 : 15, 45, 553, 570),
            Buttons = ui.Buttons.Where(b => b.Slot != 3).ToArray(),
            Label = scenario == "label" ? "错误航点" : ui.Label
        };
        if (scenario == "balance") fixture.ReadWallet = session => new(session, 1);
        await fixture.BoardAsync(destination: target);
        int expected = scenario == "ok" ? 1 : 0;
        Check(fixture.TicketClicks == expected && fixture.Submissions == expected, "历史悬停校验 " + scenario);
    }

    internal static async Task TaxiPartialRouteStopsAsync()
    {
        var clock = new Clock();
        var game = new Fake { World = FrameWorld() with { OnTaxi = false,
            Position = new(0, new(-5345.445m, -2933.259m, 324.361m), clock.GetUtcNow()) } };
        var goal = new HuntRoutePoint(-4963.188m, -904.619m, 505.0881m);
        var calls = 0;
        var nav = new FakeHuntNavigation
        {
            MaintenanceLeg = (from, to, _) =>
            {
                calls++;
                return to == goal ? null : GroundRoute(from, to);
            }
        };
        var taxi = new TaxiFake(game, false);
        var travel = new TaxiTravel(game, taxi, nav, new InMemoryAppLogger(), clock, 800);
        Task<HuntMove?> Plan() => travel.TryTravelAsync("maintenance", game.World, goal, RouteArrival.Ground(38),
            null, HuntMonsterObstacles.Empty, (_, _) => Task.FromResult(true),
            (_, _, _) => throw new InvalidOperationException("只有站前路不能登机"), default);
        for (var i = 0; i < 2; i++)
        {
            Check(await Plan() == HuntMove.Interrupted && travel.WaitingForRoute, "允许短暂失败恢复");
            var previous = calls;
            Check(await Plan() == HuntMove.Interrupted && calls == previous, "等待时不重复选站");
            clock.Advance(3000);
        }
        Check(await Plan() == HuntMove.Blocked && !travel.WaitingForRoute && taxi.Attempts == 0,
            "连续三次没有落地路线必须交还整备处理，不能无限等待选站");
    }

    internal static void TaxiBudgetAndRetry()
    {
        var city = TaxiStation.Catalog.Single(s => s.EntryId == 3310);
        var goal = TaxiStation.Catalog.Single(s => s.EntryId == 12616).Landing with { X = 2500 };
        var count = 0;
        var log = new InMemoryAppLogger();
        var nav = new FakeHuntNavigation
        {
            TravelProbe = (_, token) =>
            {
                if (++count != 1) return;
                Check(token.WaitHandle.WaitOne(1000), "第一候选必须有独立上限");
                token.ThrowIfCancellationRequested();
            },
            MaintenanceLeg = (from, target, _) => GroundRoute(from, target)
        };
        var route = PointTaxiRoute.Choose(nav, Position(city.Master), goal, RouteArrival.Ground(2), 800,
            null, HuntMonsterObstacles.Empty, default, out _, trace: log.Info, purpose: "city_out", pairBudgetMs: 20);
        Check(route != null && count > 1 && log.Entries.Any(e => e.EventName == "leg" && e.Fields["result"] is "leg_timeout"),
            "首选超时后继续评估其他落点");
        using var overall = new CancellationTokenSource();
        count = 0;
        nav.TravelProbe = (_, token) =>
        {
            if (++count != 2) return;
            overall.Cancel();
            token.ThrowIfCancellationRequested();
        };
        nav.MaintenanceLeg = (from, target, _) => GroundRoute(from, target, 50000);
        var kept = PointTaxiRoute.Choose(nav, Position(city.Master), goal, RouteArrival.Ground(2), 800,
            null, HuntMonsterObstacles.Empty, overall.Token, out _, purpose: "city_out", caller: CancellationToken.None);
        Check(count == 2 && kept != null, "整轮时间到期仍保留前面可行路线");
        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        var session = Guid.NewGuid();
        monitor.ObserveWorld(FrameWorld() with { OnTaxi = false });
        for (int i = 1; i <= 80; ++i)
        {
            monitor.ObservePublication(true, session, i);
            monitor.ObservePublication(false, session, i);
            monitor.WaitingForTaxiRoute();
            Check(monitor.Poll(false) == HuntRecoveryAction.None, "等待重算不能重启正常读数的进程");
            clock.Advance(1000);
        }
        for (int i = 0; i < 61; ++i)
        {
            monitor.ObservePublication(false, session, 80);
            clock.Advance(1000);
        }
        monitor.WaitingForTaxiRoute();
        Check(monitor.Poll(false) == HuntRecoveryAction.RestartWorker, "等待重算仍须识别快照停更");
    }

    internal static void TaxiReturnAfterRestart()
    {
        var city = TaxiStation.Catalog.Single(s => s.EntryId == 3310);
        var clock = new Clock();
        var game = new Fake();
        uint origin = 0;
        var travel = new TaxiTravel(game, new TaxiFake(game, false), new FakeHuntNavigation(),
            new InMemoryAppLogger(), clock, 800, rememberOrigin: entry => origin = entry);
        var flight = new TaxiTravel.Flight("city_in", 3310, Position(Start), clock.GetUtcNow(),
            TimeSpan.FromMinutes(6), clock.GetUtcNow(), city, 8610);
        travel.Restore(flight, () => { });
        var atCity = FrameWorld() with { OnTaxi = false };
        HuntWorld Frame() => atCity with { Position = Position(city.Landing) with { CapturedAt = clock.GetUtcNow() } };
        clock.Advance(10000);
        travel.WaitForFlight(Frame());
        Check(origin == 0 && travel.AwaitingFlight, "首次落地观察不提前认定返程站");
        clock.Advance(800);
        travel.WaitForFlight(Frame());
        Check(origin == 8610 && !travel.AwaitingFlight, "恢复飞行后仅在落地确认时保存来程站");
        var trip = new HuntController.TripCheckpoint(Start, [], null, default, ReturnStation: origin);
        var json = System.Text.Json.JsonSerializer.Serialize(trip);
        Check(System.Text.Json.JsonSerializer.Deserialize<HuntController.TripCheckpoint>(json)?.ReturnStation == 8610,
            "整备续跑保留来程站");
    }

    internal static void TaxiAzsharaReplay()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "camp-npcs.json");
            var log = new InMemoryAppLogger();
            var directory = new RadarTaxiDirectory(file, log);
            var player = Guid.NewGuid();
            var seed = directory.Load(1, player).Single(s => s.EntryId == 8610);
            Check(seed is { Slot: 0, HintSlot: 9, Verified: false } && seed.HoverHint.X == 354,
                "全新安装只提供已采集站点线索");
            Check(!directory.Load(0, player).Any(s => s.EntryId == 8610), "不能跨大陆复用槽位");
            // A pre-upgrade database has no verification or hover tables.
            using (var legacy = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    { DataSource = Path.ChangeExtension(file, ".db"), Pooling = false }.ToString()))
            {
                legacy.Open();
                using var cmd = legacy.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE taxi_maps(player TEXT, map INTEGER, slots TEXT, PRIMARY KEY(player,map));
                    INSERT INTO taxi_maps VALUES ($player,1,'[1,2,3,5,6,7,8,17]');
                    INSERT INTO taxi_maps VALUES ($other,1,'[');
                    """;
                cmd.Parameters.AddWithValue("$player", player.ToString("N"));
                cmd.Parameters.AddWithValue("$other", Guid.Empty.ToString("N"));
                cmd.ExecuteNonQuery();
            }
            Check(directory.Load(1, player).Single(s => s.EntryId == 3310).Slot == 2,
                "升级时保留旧角色已见槽位");
            Check(directory.Load(1, Guid.Empty).Single(s => s.EntryId == 8610).HintSlot == 9,
                "损坏的角色槽位不妨碍内置线索");
            var city = TaxiStation.Catalog.Single(s => s.EntryId == 3310);
            var start = new HuntRoutePoint(1676.358m, -4313.169m, 61.57321m);
            var landing = new HuntRoutePoint(3661.52m, -4390.38m, 113.05m);
            var station = new TaxiStation(8610, 1, 9, "瓦罗莫克，艾萨拉", "",
                new(3664.021m, -4390.448m, 113.0555m), landing);
            RadarNpcCollector.Save(file, [new CampNpc(Guid.NewGuid(), 8610, "克隆姆", 1, station.Master,
                CampNpcServices.Flight)], log, "manual");
            directory.Landed(station, landing, 3310, TimeSpan.FromSeconds(99.45));
            directory.Observe(city, player, [], 0, "");
            Check(directory.Load(1, player).Single(s => s.EntryId == 10378).Slot == 17,
                "空窗口不清空角色历史");
            var nav = new FakeHuntNavigation { Taxis = directory, MaintenanceLeg = (from, goal, _) =>
                from.Point == landing ? GroundRoute(from, goal) : null };
            foreach (var (purpose, goal) in new (string, HuntRoutePoint)[] {
                ("free_start", new(4701.036m,-6071.874m,102.63m)),
                ("city_out", new(4593.628m,-5672.175m,99.39m)) })
            {
                string? order = null;
                var plan = PointTaxiRoute.Choose(nav, Position(start), goal, RouteArrival.Ground(1.4),
                    800, null, HuntMonsterObstacles.Empty, default, out _, player,
                    (action, fields) => { if (action == "candidates") order = fields["pairOrder"]?.ToString(); }, purpose);
                Check(order != null && !order.Contains(">3310"), "站在奥格瑞玛时不应绕路飞回原地");
                Check(plan is { From.EntryId: 3310, To.EntryId: 8610 }, "旧数据缺槽9应能重查瓦罗莫克 " + purpose);
            }
            var backup = PointTaxiRoute.Choose(nav, Position(start), new(4593.628m,-5672.175m,99.39m),
                RouteArrival.Ground(2.25), 800, null, HuntMonsterObstacles.Empty, default, out _, player,
                purpose: "city_out", excluded: (from,to) => from == 3310 && to == 8610);
            Check(backup == null, "本轮冷却目的地不得重复提交");
            directory.Observe(city, player, [2,9], 2, city.ChineseName);
            directory.Observe(city, player, [2], 2, city.ChineseName);
            var reopened = new RadarTaxiDirectory(file, log);
            Check(reopened.Load(1, player).Single(s => s.EntryId == 8610).Slot == 9, "部分可见不能清空历史");
            reopened.Confirm(station, player, 9, new(355,258,15,15));
            reopened.Confirm(station, player, 9, default, 3310);
            var verified = reopened.Load(1, player).Single(s => s.EntryId == 8610);
            Check(verified.Verified && verified.HoverHint.X == 355, "落地后保留本地已确认悬停");
            var other = reopened.Load(1, Guid.NewGuid()).Single(s => s.EntryId == 8610);
            Check(other is { Slot: 0, Verified: false } && other.HoverHint.X == 355, "共享基础资料但隔离角色");
        }
        finally { root.Delete(true); }
    }
}
