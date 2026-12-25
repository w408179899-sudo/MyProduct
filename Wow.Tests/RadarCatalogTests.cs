using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class RadarCatalogTests
{
    internal static void Legacy()
    {
        var root = Directory.CreateTempSubdirectory("catalog-legacy-");
        try
        {
            var source = new RadarNpcDatabase(Path.Combine(root.FullName, "seed.json"));
            source.ImportBuiltIn();
            var seeds = source.Load(1);
            var auction = seeds.Single(n => n.EntryId == 8673);
            var path = Path.Combine(root.FullName, "old.json");
            var db = new RadarNpcDatabase(path);
            var legacy = auction with { ObjectId = Guid.NewGuid(), Services = CampNpcServices.None };
            db.Save([legacy], DateTimeOffset.UtcNow.AddDays(1));
            db.ImportBuiltIn();
            Check(db.Load(1).Length == seeds.Length && db.Load(1).Single(n => n.EntryId == 8673).ObjectId == legacy.ObjectId,
                "同图同位置不同实例只保留本地记录");
            var moved = legacy with { Position = legacy.Position with { Y = legacy.Position.Y + 20 } };
            db.Save([moved], DateTimeOffset.UtcNow.AddDays(2));
            var directory = RadarNpcDatabase.MaintenanceSites(path, null, 1, []);
            Check(directory.Find(CampNpcServices.Auction, auction.Position)?.EntryId != 8673,
                "其他账号更正位置和服务后，不应重新选到旧站");
            using var connection = db.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM imports; UPDATE sites SET guid='legacy-invalid-key' WHERE rowid=(SELECT rowid FROM sites WHERE entry<>8673 LIMIT 1);";
            cmd.ExecuteNonQuery();
            db.ImportBuiltIn();
            Check(db.Load(1).Count(n => n.EntryId != 8673) == seeds.Length - 1, "旧库索引损坏不得中断其他站点导入");
            Check(db.Load(1).Single(n => n.EntryId == 8673).ObjectId == legacy.ObjectId,
                "下一版重新合并内置目录时不应恢复已被本地替换并搬迁的站点");
        }
        finally { root.Delete(true); }
    }

    internal static void Portable()
    {
        var root = Directory.CreateTempSubdirectory("portable-catalog-");
        try
        {
            var path = Path.Combine(root.FullName, "camp-npcs.json");
            var directory = new RadarTaxiDirectory(path, NoOpAppLogger.Instance);
            var east = directory.Load(0, Guid.NewGuid());
            Check(east.Any(s => s.EntryId == 1572 && s.MatchesName("塞尔萨玛，洛克莫丹") &&
                s.MatchesName("Thelsamar, Loch Modan") && s.Master.X == -5424.851m), "出发站资料缺失");
            Check(east.Any(s => s.EntryId == 1573 && s.MatchesName("铁炉堡，丹莫罗") &&
                s.MatchesName("Ironforge, Dun Morogh") && s.Master.X == -4821.125m), "铁炉堡资料缺失");
            Check(east.All(s => s.Slot == 0 && !s.Verified && s.MapId == 0), "内置资料不能授予解锁状态");
            Check(directory.FlightSeconds(352, 523) is > 70 and < 80 &&
                directory.FlightSeconds(523, 352) is > 80 and < 90, "完整保留双向耗时");
            var west = directory.Load(1, Guid.NewGuid());
            Check(west.Any(s => s.EntryId == 11900 && s.HoverHint.X == 263 && s.HintSlot == 10),
                "未保留实测血毒河管理员和按钮");
            Check(directory.MissingIcons(1, [new(5, new(310,459,15,15)), new(7, new(340,496,15,15))]).Count == 0,
                "已采集但未绑定的按钮不应反复采集");
            Check(!File.Exists(Path.ChangeExtension(path, ".db")), "纯内置查询不应建库");
        }
        finally { root.Delete(true); }
    }

    internal static void Learn()
    {
        var root = Directory.CreateTempSubdirectory("catalog-learn-");
        try
        {
            var path = Path.Combine(root.FullName, "camp-npcs.json");
            var me = Guid.NewGuid();
            using (var legacy = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={Path.ChangeExtension(path, ".db")};Pooling=False"))
            {
                legacy.Open();
                using var cmd = legacy.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE taxi_stations(map INTEGER, entry INTEGER, slot INTEGER, label TEXT, PRIMARY KEY(map,entry));
                    INSERT INTO taxi_stations VALUES(0,931,21,'湖畔镇，赤脊山');
                    """;
                cmd.ExecuteNonQuery();
            }
            var directory = new RadarTaxiDirectory(path, NoOpAppLogger.Instance);
            Check(directory.Load(0, me).Single(s => s.EntryId == 931).HintSlot == 21, "旧库缺少落点列仍应保留已绑定站名和槽位");
            var target = directory.Load(0, me).Single(s => s.EntryId == 352);
            var origin = directory.Load(0, me).Single(s => s.EntryId == 523);
            directory.Observe(origin, me, [27,28], 27, origin.ChineseName);
            directory.Confirm(target, me, 28, new(301,102,15,15));
            var landing = target.Master with { X = target.Master.X + 1 };
            directory.Landed(target, landing, origin.EntryId, TimeSpan.FromSeconds(83));
            directory.Confirm(target, me, target.SearchSlot, default, origin.EntryId);
            var db = new RadarNpcDatabase(path);
            using (var connection = db.Open())
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT slot FROM taxi_evidence WHERE map=0 AND entry=352 AND origin=523";
                Check(cmd.ExecuteScalar() is 28L, "确认落地沿用购票时实际核验的按钮");
            }
            var next = new RadarTaxiDirectory(path, NoOpAppLogger.Instance);
            var shared = next.Load(0, Guid.NewGuid());
            Check(shared.Single(s => s.EntryId == 523) is { HintSlot: 27, Slot: 0 }, "应共享本站槽位");
            Check(shared.Single(s => s.EntryId == 352) is { HintSlot: 28, Slot: 0, Verified: false, HoverHint.X: 301 } other &&
                other.Landing == landing, "其他角色应复用名称、提示、落点，不得继承解锁");
            Check(next.Load(0, me).Single(s => s.EntryId == 352) is { Slot: 28, Verified: true },
                "本人已核验本站");
            Check(next.FlightSeconds(523, 352) == 83, "本地实测航程优先");
            var known = new CampNpc(Guid.NewGuid(), 998171, "自定义商人", 0, landing, CampNpcServices.Vendor);
            db.Save([known], DateTimeOffset.UtcNow);
            Check(RadarNpcDatabase.MaintenanceSites(path, null, 0, []).Find(CampNpcServices.Auction, landing) != null,
                "本地只收集了商人仍需保留内置拍卖师");
            var city = next.Load(0, me).Single(s => s.EntryId == 1573);
            next.SaveIcon(origin, new(city.HintSlot, new(321,218,15,15)), "Ironforge,Dun Morogh");
            Check(next.Load(0, me).Single(s => s.EntryId == 1573).HoverHint.X == 321,
                "英语客户端观测的图标应更新中文站名的定位提示");
            next.Confirm(city, me, 29, default);
            next.Observe(city, Guid.NewGuid(), [4], 4, city.ChineseName);
            Check(next.Load(0, me).Single(s => s.EntryId == 1573) is { Slot: 29, HoverHint.IsEmpty: true },
                "角色核实槽位与共享提示槽位不同时不应套用其他槽位的图标");
            using (var connection = db.Open())
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """UPDATE taxi_stations SET landing='{"X":999}' WHERE entry=1573""";
                cmd.ExecuteNonQuery();
            }
            Check(next.Load(0, me).Single(s => s.EntryId == 1573).Landing == city.Landing,
                "不完整落点不得用零坐标覆盖完整内置落点");
        }
        finally { root.Delete(true); }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
