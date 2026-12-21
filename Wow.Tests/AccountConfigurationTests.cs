using System.Text.Json;
using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Hardware;
using Wow.Core.Paths;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;
using Wow.Updater;

namespace Wow.Tests;

internal static class AccountConfigurationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void SchemePersistence()
    {
        using var fixture = new Fixture();
        const string password = "local-configuration-test-password";
        var account = new AccountProfile(Guid.NewGuid(), "旧账号", "测试角色", Guid.NewGuid())
        {
            GameLoginAccount = "fixture-account-a",
            ProtectedGameLoginPassword = fixture.Passwords.Protect(password),
            Schedule = new DailyScheduleSettings { RestartEnabled = true, RestartTimes = ["18:15"] }
        };
        File.WriteAllText(fixture.Paths.Accounts, Serialize(new
        {
            version = 1,
            profiles = new[]
            {
                new { account.Id, account.Name, account.CharacterName, account.HardwareProfileId,
                    account.GameLoginAccount, account.ProtectedGameLoginPassword, account.Schedule }
            }
        }));
        var legacy = fixture.Accounts.Load().Single();
        Require(legacy.Automation is { SmartTargeting: true, ReleaseRightInCombat: true }, "缺省时启用智能选怪和战斗时按需按住。");
        Require(legacy.SchemeName == "" && legacy.Automation.KeepRightMouseDown && legacy.Automation.Mode == HuntMode.Stationary &&
            legacy.Automation.StationaryRadius == 30 && legacy.Automation.HuntRoute.Points.Count == 0,
            "An account written before automation settings should receive its defaults.");

        var settings = new AccountAutomationSettings
        {
            Mode = HuntMode.Path,
            PathRadius = 42,
            HuntRoute = new HuntRouteSettings { Name = "局部路线", Points = [new(1, 2, 3), new(4, 6, 3)] },
            Obstacle = new ObstacleSettings { Enabled = true, Segments = [new(1, 2, 3, 4)] }
        };
        fixture.Setup.SaveConfiguration(account.Id, "  ", settings, fixture.Schemes);
        var afterBlank = fixture.Accounts.Load().Single();
        Require(afterBlank.Name == account.Name && afterBlank.SchemeName == "" && afterBlank.EnableFileLogging &&
            SameJson(afterBlank.Automation, settings.Normalize()) && !File.Exists(fixture.Paths.AccountSchemes),
            "A blank name should save the account and its normalized settings without creating a scheme library.");

        fixture.Setup.SaveConfiguration(account.Id, "  Shared  ", settings, fixture.Schemes);
        var initialScheme = fixture.Schemes.Load().Single();
        Require(initialScheme.Name == "Shared" && SameJson(initialScheme.Settings, settings.Normalize()),
            "A named save should publish a trimmed scheme with its routes and obstacles.");

        var other = new AccountProfile(Guid.NewGuid(), "账号乙", "", null)
        {
            GameLoginAccount = "fixture-account-b",
            ProtectedGameLoginPassword = fixture.Passwords.Protect("other-local-test-password")
        };
        fixture.Accounts.Update(accounts => [.. accounts, other]);
        var revised = settings with { PathRadius = 81 };
        fixture.Setup.SaveConfiguration(other.Id, "shared", revised, fixture.Schemes);
        var beforeLoad = File.ReadAllBytes(fixture.Paths.Accounts);
        var selected = fixture.Schemes.Load().Single();
        Require(AccountScheme.NameComparer.Equals(selected.Name, "Shared") && SameJson(selected.Settings, revised.Normalize()) &&
            selected.Revision != initialScheme.Revision && beforeLoad.SequenceEqual(File.ReadAllBytes(fixture.Paths.Accounts)),
            "A case-only name change should update one shared scheme and loading it should leave accounts alone.");
        Require(fixture.Accounts.Load().Single(x => x.Id == other.Id).ProtectedGameLoginPassword == other.ProtectedGameLoginPassword,
            "Saving a scheme leaves legacy credentials intact.");

        fixture.Setup.SaveConfiguration(account.Id, selected.Name, selected.Settings, fixture.Schemes);
        var applied = fixture.Accounts.Load().Single(x => x.Id == account.Id);
        Require(applied.CharacterName == account.CharacterName && applied.HardwareProfileId == account.HardwareProfileId &&
            applied.GameLoginAccount == account.GameLoginAccount && applied.ProtectedGameLoginPassword == account.ProtectedGameLoginPassword &&
            fixture.Passwords.Unprotect(applied.ProtectedGameLoginPassword) == password && SameJson(applied.Schedule, account.Schedule) &&
            applied.EnableFileLogging && SameJson(applied.Automation, revised.Normalize()),
            "Applying a scheme should preserve account identity, credentials, logging and schedule.");
        var schemeJson = File.ReadAllText(fixture.Paths.AccountSchemes);
        Require(!schemeJson.Contains(account.GameLoginAccount, StringComparison.Ordinal) &&
            !schemeJson.Contains(account.ProtectedGameLoginPassword, StringComparison.Ordinal),
            "The shared scheme must contain settings only.");

        var schemeBeforeBadName = File.ReadAllBytes(fixture.Paths.AccountSchemes);
        var savedSnapshot = File.ReadAllBytes(fixture.Paths.Accounts);
        Expect<ArgumentException>(() => fixture.Setup.SaveConfiguration(account.Id,
            new string('a', AccountScheme.MaximumNameLength + 1), settings, fixture.Schemes));
        Require(schemeBeforeBadName.SequenceEqual(File.ReadAllBytes(fixture.Paths.AccountSchemes)) &&
            savedSnapshot.SequenceEqual(File.ReadAllBytes(fixture.Paths.Accounts)),
            "An oversized name should leave both stores untouched.");

        Require(fixture.Schemes.Delete("  SHARED  ") && !fixture.Schemes.Delete("Shared") && fixture.Schemes.Load().Count == 0 &&
            savedSnapshot.SequenceEqual(File.ReadAllBytes(fixture.Paths.Accounts)),
            "Deleting a named scheme should leave the account and its saved settings snapshot intact.");
    }

    public static void SchemeRollback()
    {
        using var fixture = new Fixture();
        var account = new AccountProfile(Guid.NewGuid(), "测试账号", "", null);
        fixture.Accounts.Update(_ => [account]);
        var previous = new AccountAutomationSettings { PathRadius = 42, HuntRoute = new() { Points = [new(1, 2, 3)] } };
        fixture.Setup.SaveConfiguration(account.Id, "保留方案", previous, fixture.Schemes);
        fixture.Setup.SaveConfiguration(account.Id, "现有方案", previous, fixture.Schemes);
        var savedAccount = File.ReadAllBytes(fixture.Paths.Accounts);
        var savedSchemes = Serialize(fixture.Schemes.Load());
        var changed = previous with { PathRadius = 81, HuntRoute = new() { Points = [new(7, 8, 9)] } };

        foreach (var name in new[] { "现有方案", "新建方案" })
        {
            using (File.Open(fixture.Paths.Accounts, FileMode.Open, FileAccess.Read, FileShare.Read))
                Expect<IOException>(() => fixture.Setup.SaveConfiguration(account.Id, name, changed, fixture.Schemes));
            Require(savedAccount.SequenceEqual(File.ReadAllBytes(fixture.Paths.Accounts)) &&
                savedSchemes == Serialize(fixture.Schemes.Load()),
                $"A locked account file should roll back the write of '{name}' and preserve all other schemes.");
        }
    }

    public static void FreeHuntSettingsPersistence()
    {
        using var fixture = new Fixture();
        var account = new AccountProfile(Guid.NewGuid(), "自由打怪账号", "", null);
        fixture.Accounts.Update(_ => [account]);
        var start = new FreeHuntStart(1, new(123.4m, -289.5m, 4.2m));
        var settings = new AccountAutomationSettings
        {
            AutoHuntEnabled = true, Mode = HuntMode.Free, PreferAggressiveMonster = true,
            FreeHunt = new() { LevelsBelow = -1, LevelsAbove = 3, Start = start, LegacyClientDirectory = @" C:\Game " }
        };
        fixture.Setup.SaveConfiguration(account.Id, "自由", settings, fixture.Schemes);
        var current = fixture.Accounts.Load().Single().Automation;
        Require(current is { Mode: HuntMode.Free, PreferAggressiveMonster: true, FreeHunt.LevelsBelow: 0, FreeHunt.LevelsAbove: 3 } &&
            current.FreeHunt.Start == start && current.FreeHunt.LegacyClientDirectory is null &&
            SameJson(current, fixture.Schemes.Load().Single().Settings), "本地账号与方案保留起点、等级区间和主动开关。");

        var portable = new CloudPlanSettings { Automation = current }.ToJson().Deserialize<CloudPlanSettings>(Json)!.Automation;
        Require(portable.FreeHunt.Start == start && portable.FreeHunt.LegacyClientDirectory is null &&
            portable.FreeHunt.LevelsBelow == 0 && portable.FreeHunt.LevelsAbove == 3, "云端方案保留账号自己的起点和等级范围。");
        var legacy = JsonSerializer.Deserialize<AccountAutomationSettings>("""{"mode":1}""", Json)!.Normalize();
        Require(legacy.Mode == HuntMode.Path && legacy.FreeHunt is { LevelsBelow: 2, LevelsAbove: 2, Start: null },
            "旧路径模式和新增字段默认值可正常载入。");
    }

    public static void HunterSettingsPersistence()
    {
        var legacy = JsonSerializer.Deserialize<AccountAutomationSettings>("""{"autoHuntEnabled":true}""", Json)!.Normalize();
        Require(legacy is { HunterEnabled: false, PetSummonKey: "OemPlus", PetAttackKey: "OemMinus" },
            "旧账号默认关闭猎人，召唤和攻击键位默认为等号和减号。");
        Require((legacy with { PetSummonKey = " = " }).Normalize().PetSummonKey == "OemPlus" &&
            (legacy with { PetSummonKey = " " }).Normalize().PetSummonKey == "OemPlus", "等号和空白键位规范化为默认等号。");
        Require((legacy with { PetAttackKey = " - " }).Normalize().PetAttackKey == "OemMinus" &&
            (legacy with { PetAttackKey = " " }).Normalize().PetAttackKey == "OemMinus", "减号和空白键位规范化为默认减号。");
        Require(JsonSerializer.SerializeToElement(legacy, Json).TryGetProperty("petReviveKey", out var reviveKey) &&
            reviveKey.GetString() == "D0", "旧账号使用主键盘 0 作为复活键。");
        Require((legacy with { PetReviveKey = " " }).Normalize().PetReviveKey == "D0" &&
            (legacy with { PetReviveKey = " 0 " }).Normalize().PetReviveKey == "D0", "空白和裸数字 0 均解析为主键盘 0。");

        var cloud = new CloudPlanSettings
        {
            Automation = JsonSerializer.Deserialize<AccountAutomationSettings>("""{"petReviveKey":" Ctrl+9 "}""", Json)! with
                { HunterEnabled = true, PetSummonKey = " Ctrl+D6 ", PetAttackKey = " Ctrl+D7 " }
        };
        var saved = cloud.ToJson().Deserialize<CloudPlanSettings>(Json)!;
        Require(saved.ToLocalAutomation() is { HunterEnabled: true, PetSummonKey: "Ctrl+D6", PetAttackKey: "Ctrl+D7" },
            "云端方案读取出所选猎人键位。");
        Require(JsonSerializer.SerializeToElement(saved.ToLocalAutomation(), Json).GetProperty("petReviveKey").GetString() == "Ctrl+D9",
            "云端方案保留独立复活键，并将数字转换为主键盘格式。");
    }

    public static void CareRestKeyPersistence()
    {
        var strictJson = new JsonSerializerOptions(Json) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
        var previous = JsonSerializer.Deserialize<CareRestSettings>(
            """{"enabled":true,"sitKey":" c ","standKey":"Space"}""", strictJson)!.Normalize();
        var missing = JsonSerializer.Deserialize<CareRestSettings>(
            """{"sitKey":" ","standKey":"Space"}""", strictJson)!.Normalize();
        Require(previous is { Enabled: true, ToggleKey: "C" } && missing.ToggleKey == "X",
            "旧配置沿用坐下键，没有坐下键时用 X。");
        var saved = new CloudPlanSettings { Automation = new() { Care = new() { Rest = previous } } }.ToJson();
        var settings = saved.GetProperty("automation").GetProperty("care").GetProperty("rest");
        Require(settings.GetProperty("sitKey").GetString() == "C" && !settings.TryGetProperty("standKey", out _),
            "方案继续保存兼容的坐下键字段，只保存一个键。");
    }

    public static void CarePetRestThresholdPersistence()
    {
        var oldRest = JsonSerializer.Deserialize<CareRestSettings>("""{"enabled":true,"belowHealth":60}""", Json)!.Normalize();
        var oldFields = JsonSerializer.SerializeToElement(oldRest, Json);
        Require(oldFields.GetProperty("belowPetHealth").GetInt32() == 0, "旧账号默认关闭宝宝血量触发。");

        var rest = JsonSerializer.Deserialize<CareRestSettings>(
            """{"enabled":true,"belowPetHealth":75,"resumePetHealth":45}""", Json)!.Normalize();
        var saved = new CloudPlanSettings { Automation = new() { Care = new() { Rest = rest } } }.ToJson();
        var recovered = saved.Deserialize<CloudPlanSettings>(Json)!.ToLocalAutomation().Care.Rest;
        var fields = JsonSerializer.SerializeToElement(recovered, Json);
        Require(fields.GetProperty("belowPetHealth").GetInt32() == 75 && fields.GetProperty("resumePetHealth").GetInt32() == 76,
            "宝宝血量恢复线高于触发线，随方案保存与读取。");
    }

    public static void MaintenanceSettingsPersistence()
    {
        var legacy = JsonSerializer.Deserialize<AccountAutomationSettings>("""{"cleanupRoute":{"cleanupNpc":{"entryId":55,"name":"旧商人","mapId":0}}}""", Json)!.Normalize();
        Require(legacy.CleanupRoute.CleanupNpc is { EntryId: 55, Position: null, SellsGoods: true } &&
            legacy.Maintenance is { CleanupNpc: null, RepairNpc: null, ArrowNpc: null, ArrowRestockThreshold: 200,
                BagFilter.SellWhiteEquipment: false },
            "旧路线继续有效，整备默认没有绑定且按一组箭设置阈值。");

        var merchant = new CleanupNpcBinding(56, "材料商", 0) { Position = new(1.25m, 2, 3) };
        var repairOnly = new CleanupNpcBinding(57, "修理工", 1) { Position = new(4, 5, 6), SellsGoods = false, CanRepair = true };
        var config = legacy with
        {
            HunterEnabled = true,
            Maintenance = new()
            {
                CleanupNpc = merchant,
                RepairNpc = repairOnly,
                ArrowNpc = merchant with { EntryId = 58, Position = new(20, 21, 22) },
                ArrowRestockThreshold = 450,
                BagFilter = new()
                {
                    SellWhiteEquipment = true, Keep = [" 布料 "], Sell = ["零件", "布料", "冲突"], Discard = ["垃圾", "冲突", "垃圾"]
                }
            }
        };
        var plan = new CloudPlanSettings { Automation = config };
        var saved = plan.ToJson().Deserialize<CloudPlanSettings>(Json)!.ToLocalAutomation().Maintenance;
        Require(saved.CleanupNpc == merchant && saved.RepairNpc == repairOnly && saved.ArrowNpc == config.Maintenance.ArrowNpc &&
            saved.ArrowRestockThreshold == 450,
            "云端方案保留每个服务的 NPC、地图、坐标和能力。");
        Require(saved.BagFilter.SellWhiteEquipment && saved.BagFilter.Keep.SequenceEqual(["布料", "冲突"]) &&
            saved.BagFilter.Sell.SequenceEqual(["零件"]) &&
            saved.BagFilter.Discard.SequenceEqual(["垃圾"]), "同名冲突归为保留，三类规则互斥。");
        var auctionPlan = JsonSerializer.Deserialize<CloudPlanSettings>("""
            {"automation":{"maintenance":{"bagFilter":{"keep":["保留"],"discard":["丢弃"],
            "sell":["零件","Cloth"],"auction":[" Cloth ","cloth","保留","丢弃","","重皮","轻皮"],
            "auctionPriceModes":{" cloth ":"Manual","保留":"LowestAuction","旧项":"SearchThenEnter","重皮":"LowestAuction"}}}}}
            """, Json)!;
        var auctionFilter = auctionPlan.ToJson().GetProperty("automation").GetProperty("maintenance").GetProperty("bagFilter");
        Require(auctionFilter.TryGetProperty("auction", out var auction) &&
            auction.EnumerateArray().Select(item => item.GetString()).SequenceEqual(["Cloth", "重皮", "轻皮"]) &&
            auctionFilter.GetProperty("sell").EnumerateArray().Select(item => item.GetString()).SequenceEqual(["零件"]),
            "云端方案保存去重后的拍卖行名单，保留和丢弃名单中的同名项继续归原类。");
        Require(auctionFilter.TryGetProperty("auctionPriceModes", out var modes) && modes.EnumerateObject().Count() == 3 &&
            modes.GetProperty("Cloth").GetString() == "Manual" && modes.GetProperty("重皮").GetString() == "LowestAuction" &&
            modes.GetProperty("轻皮").GetString() == "LowestAuction", "云端方案保留现有选项，并为未选的条目使用拍卖行最低价。");
        var legacyAuctionPlan = JsonSerializer.Deserialize<CloudPlanSettings>(
            """{"automation":{"maintenance":{"bagFilter":{"auction":["重皮"]}}}}""", Json)!;
        var legacyAuctionFilter = legacyAuctionPlan.ToJson().GetProperty("automation").GetProperty("maintenance").GetProperty("bagFilter");
        Require(legacyAuctionFilter.GetProperty("auction")[0].GetString() == "重皮" &&
            legacyAuctionFilter.TryGetProperty("auctionPriceModes", out var legacyModes) &&
            legacyModes.GetProperty("重皮").GetString() == "LowestAuction", "旧名单默认使用拍卖行最低价。");
        Require(!plan.ToJson().GetProperty("automation").GetProperty("maintenance").GetProperty("bagFilter")
            .TryGetProperty("auction", out _), "未配置拍卖行名单时沿用现有云端配置格式。");
        Require((saved with { CleanupNpc = repairOnly, RepairNpc = merchant, ArrowNpc = merchant with { Position = null } })
            .Normalize() is { CleanupNpc: null, RepairNpc: null, ArrowNpc: null }, "无坐标或能力不匹配的 NPC 无法成为整备目的地。");
        Require((saved with { ArrowRestockThreshold = -1 }).Normalize().ArrowRestockThreshold == 0, "零箭量阈值合法。");
    }

    public static void SharedNavigationClientDirectory()
    {
        using var fixture = new Fixture();
        var root = fixture.Paths.Root;
        var other = new WowDataPaths(Path.Combine(root, "other-instance"))
        {
            ConfigDirectory = Path.Combine(root, "other-config"),
            SharedNavigationSettingsFile = fixture.Paths.NavigationSettings
        };
        var initial = WriteClientDirectory(Path.Combine(root, "existing-game"));
        var replacement = WriteClientDirectory(Path.Combine(root, "replacement-game"));
        var invalid = Path.Combine(root, "removed-game");
        var firstAccount = LegacyAccount("旧路径已删除", invalid);
        var secondAccount = LegacyAccount("旧路径还有效", initial + Path.DirectorySeparatorChar);
        fixture.Accounts.Update(_ => [firstAccount, secondAccount]);
        new JsonAccountProfileStore(other.Accounts).Update(_ => [LegacyAccount("另一个实例", replacement)]);
        var legacyBytes = File.ReadAllBytes(fixture.Paths.Accounts);
        var primary = new NavigationClientSettings(fixture.Paths);
        var secondary = new NavigationClientSettings(other);

        Require(primary.ReadConfiguredDirectory() == initial && secondary.Resolve() == initial,
            "首次迁移复用可用的旧账号目录，其他实例直接读取迁移后的值。");
        Require(legacyBytes.SequenceEqual(File.ReadAllBytes(fixture.Paths.Accounts)), "迁移期间保留旧账号文件。");
        secondary.Save(replacement);
        Require(primary.Resolve() == replacement && new NavigationClientSettings(fixture.Paths).Resolve() == replacement,
            "不同数据目录和已有实例在下次读取时都使用最新全局目录。");
        Expect<ArgumentException>(() => primary.Save(invalid));
        var brokenBundle = Path.Combine(root, "invalid-navigation-bundle");
        Directory.CreateDirectory(brokenBundle);
        File.WriteAllText(Path.Combine(brokenBundle, BundledNavigationArchive.FileName), "invalid zip");
        Expect<InvalidDataException>(() => primary.Save(brokenBundle));
        Require(secondary.Resolve() == replacement, "无效目录不能覆盖已保存的有效目录。");
        primary.Save("  ");
        Require(secondary.ReadConfiguredDirectory() == "" && new NavigationClientSettings(fixture.Paths).ReadConfiguredDirectory() == "",
            "用户清空后使用自动查找，旧账号路径不会再次迁移。");

        var instanceOne = new WowServiceEnvironment(name => name == "WOWWOW_DATA_ROOT" ? root : null)
            .ResolvePaths(root, new ProductConfiguration());
        var instanceTwo = new WowServiceEnvironment(name => name == "WOWWOW_CONFIG_ROOT" ? other.Config : null)
            .ResolvePaths(root, new ProductConfiguration { DataRoot = other.Root });
        Require(instanceOne.Settings != instanceTwo.Settings && instanceOne.NavigationSettings == instanceTwo.NavigationSettings,
            "生产路径解析将客户端目录设为跨安装、跨配置根目录共享，其他设置沿用各自的数据目录。");

        static AccountProfile LegacyAccount(string name, string directory) =>
            new(Guid.NewGuid(), name, "", null)
            {
                Automation = new() { Mode = HuntMode.Free, FreeHunt = new() { LegacyClientDirectory = directory } }
            };
    }

    internal static string WriteClientDirectory(string path)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, ".build.info"), $"Product|Active|Version\nwowf|1|{WowClientOffsets.Current.SourceBuild}\n");
        return path;
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);

    private static bool SameJson<T>(T first, T second) => Serialize(first) == Serialize(second);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("wow-account-configuration-");

        public Fixture()
        {
            Paths = new(_root.FullName);
            Directory.CreateDirectory(Paths.Config);
            Accounts = new(Paths.Accounts);
            Schemes = new(Paths.AccountSchemes);
            var hardware = new HardwareSetup(new JsonHardwareProfileStore(Paths.Hardware), new UnexpectedHardwareDevices());
            Setup = new(Accounts, hardware, Passwords);
        }

        public WowDataPaths Paths { get; }
        public JsonAccountProfileStore Accounts { get; }
        public JsonAccountSchemeStore Schemes { get; }
        public AccountSetup Setup { get; }
        public WindowsLoginPasswordProtector Passwords { get; } = new();

        public void Dispose() => _root.Delete(recursive: true);
    }

    private sealed class UnexpectedHardwareDevices : IHardwareDevices
    {
        public Task<DmaDeviceList> DiscoverAsync(CancellationToken token) => throw UnexpectedAccess();
        public string NormalizeDmaReadEndpoint(string endpoint) => throw UnexpectedAccess();
        public KmBoxAddress NormalizeKmBoxAddress(KmBoxAddress address) => throw UnexpectedAccess();
        public Task<ConnectionCheck> CheckDmaAsync(string endpoint, CancellationToken token) => throw UnexpectedAccess();
        public Task<ConnectionCheck> CheckKmBoxAsync(KmBoxAddress address, CancellationToken token) => throw UnexpectedAccess();

        private static InvalidOperationException UnexpectedAccess() => new("Saving account configuration must not access hardware.");
    }
}
