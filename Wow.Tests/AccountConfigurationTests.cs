using System.Text.Json;
using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Hardware;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Hardware;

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
        Require(legacy.SchemeName == "" && legacy.Automation.Mode == HuntMode.Stationary &&
            legacy.Automation.StationaryRadius == 30 && legacy.Automation.HuntRoute.Points.Count == 0,
            "An account written before automation settings should receive its defaults.");

        var settings = new AccountAutomationSettings
        {
            Mode = HuntMode.Path,
            PathRadius = 42,
            TargetNames = ["  Target A ", "target a", "Target B"],
            HuntRoute = new HuntRouteSettings { Name = "局部路线", Points = [new(1, 2, 3), new(4, 6, 3)] },
            Obstacle = new ObstacleSettings { Enabled = true, Segments = [new(1, 2, 3, 4)] }
        };
        fixture.Setup.SaveConfiguration(account.Id, "  账号甲  ", account.GameLoginAccount, null,
            false, "  ", settings, fixture.Schemes);
        var afterBlank = fixture.Accounts.Load().Single();
        Require(afterBlank.Name == "账号甲" && afterBlank.SchemeName == "" && !afterBlank.EnableFileLogging &&
            SameJson(afterBlank.Automation, settings.Normalize()) && !File.Exists(fixture.Paths.AccountSchemes),
            "A blank name should save the account and its normalized settings without creating a scheme library.");

        fixture.Setup.SaveConfiguration(account.Id, afterBlank.Name, account.GameLoginAccount, null,
            false, "  Shared  ", settings, fixture.Schemes);
        var initialScheme = fixture.Schemes.Load().Single();
        Require(initialScheme.Name == "Shared" && SameJson(initialScheme.Settings, settings.Normalize()),
            "A named save should publish a trimmed scheme with its routes and obstacles.");

        var other = new AccountProfile(Guid.NewGuid(), "账号乙", "", null)
        {
            GameLoginAccount = "fixture-account-b",
            ProtectedGameLoginPassword = fixture.Passwords.Protect("other-local-test-password")
        };
        fixture.Accounts.Update(accounts => [.. accounts, other]);
        var revised = settings with { PathRadius = 81, TargetNames = ["Target C"] };
        fixture.Setup.SaveConfiguration(other.Id, other.Name, other.GameLoginAccount, "",
            true, "shared", revised, fixture.Schemes);
        var beforeLoad = File.ReadAllBytes(fixture.Paths.Accounts);
        var selected = fixture.Schemes.Load().Single();
        Require(AccountScheme.NameComparer.Equals(selected.Name, "Shared") && SameJson(selected.Settings, revised.Normalize()) &&
            selected.Revision != initialScheme.Revision && beforeLoad.SequenceEqual(File.ReadAllBytes(fixture.Paths.Accounts)),
            "A case-only name change should update one shared scheme and loading it should leave accounts alone.");
        Require(fixture.Accounts.Load().Single(x => x.Id == other.Id).ProtectedGameLoginPassword == "",
            "An explicit empty password should clear only the edited account's password.");

        fixture.Setup.SaveConfiguration(account.Id, afterBlank.Name, account.GameLoginAccount, null,
            false, selected.Name, selected.Settings, fixture.Schemes);
        var applied = fixture.Accounts.Load().Single(x => x.Id == account.Id);
        Require(applied.CharacterName == account.CharacterName && applied.HardwareProfileId == account.HardwareProfileId &&
            applied.GameLoginAccount == account.GameLoginAccount && applied.ProtectedGameLoginPassword == account.ProtectedGameLoginPassword &&
            fixture.Passwords.Unprotect(applied.ProtectedGameLoginPassword) == password && SameJson(applied.Schedule, account.Schedule) &&
            !applied.EnableFileLogging && SameJson(applied.Automation, revised.Normalize()),
            "Applying a scheme should preserve account identity, credentials, logging and schedule.");
        var schemeJson = File.ReadAllText(fixture.Paths.AccountSchemes);
        Require(!schemeJson.Contains(account.GameLoginAccount, StringComparison.Ordinal) &&
            !schemeJson.Contains(account.ProtectedGameLoginPassword, StringComparison.Ordinal),
            "The shared scheme must contain settings only.");

        var schemeBeforeBadName = File.ReadAllBytes(fixture.Paths.AccountSchemes);
        var savedSnapshot = File.ReadAllBytes(fixture.Paths.Accounts);
        Expect<ArgumentException>(() => fixture.Setup.SaveConfiguration(account.Id, "无效", "", null,
            true, new string('a', AccountScheme.MaximumNameLength + 1), settings, fixture.Schemes));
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
        var previous = new AccountAutomationSettings { TargetNames = ["Original"], HuntRoute = new() { Points = [new(1, 2, 3)] } };
        fixture.Setup.SaveConfiguration(account.Id, account.Name, "", null, true, "保留方案", previous, fixture.Schemes);
        fixture.Setup.SaveConfiguration(account.Id, account.Name, "", null, true, "现有方案", previous, fixture.Schemes);
        var savedAccount = File.ReadAllBytes(fixture.Paths.Accounts);
        var savedSchemes = Serialize(fixture.Schemes.Load());
        var changed = previous with { TargetNames = ["Changed"], HuntRoute = new() { Points = [new(7, 8, 9)] } };

        foreach (var name in new[] { "现有方案", "新建方案" })
        {
            using (File.Open(fixture.Paths.Accounts, FileMode.Open, FileAccess.Read, FileShare.Read))
                Expect<IOException>(() => fixture.Setup.SaveConfiguration(account.Id, "不应保存", "", null,
                    false, name, changed, fixture.Schemes));
            Require(savedAccount.SequenceEqual(File.ReadAllBytes(fixture.Paths.Accounts)) &&
                savedSchemes == Serialize(fixture.Schemes.Load()),
                $"A locked account file should roll back the write of '{name}' and preserve all other schemes.");
        }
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
