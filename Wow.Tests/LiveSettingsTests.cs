using Wow.Application.Accounts;
using Wow.Application.Hunting;
using Wow.Core.Hunting;
using Wow.Infrastructure.Accounts;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Inventory;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
    private static void LiveSettingsFromDisk()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var accounts = new JsonAccountProfileStore(paths.Accounts);
        var original = new AccountProfile(Guid.NewGuid(), "test", "one", null);
        var other = original with { Id = Guid.NewGuid(), Name = "other" };
        accounts.Update(_ => [original, other]);
        var tracker = new WorkerActivityTracker(TimeProvider.System);
        tracker.Report("挂机");
        AccountRunConfiguration Resolve(AccountProfile profile) =>
            AccountRunConfiguration.FromLocal(profile.Automation, null, null);
        var live = new WorkerLiveSettings(original, Resolve(original), WorkerLiveSettings.Stamp(paths),
            () => WorkerLiveSettings.Stamp(paths), _ =>
            {
                var profile = accounts.ReadPublished().Single(a => a.Id == original.Id);
                return Task.FromResult((profile, Resolve(profile)));
            }, NoOpAppLogger.Instance, report: tracker.Settings);
        var updated = original with { CharacterName = "two", Automation = original.Automation with
            { EnableLoot = false, HunterEnabled = true, Mode = HuntMode.Free, DeathStop = new() { Minutes = 12, Count = 4 } } };
        accounts.Update(_ => [other, updated]);
        live.Poll();
        Require(live.Character == "two" && live.Pending?.Configuration.Automation is
            { HunterEnabled: true, EnableLoot: false, Mode: HuntMode.Free, DeathStop: { Minutes: 12, Count: 4 } });
        Require(tracker.Current is { SettingsPending: true, SettingsFailed: false });
        live.Apply(live.Pending!);
        Require(tracker.Current is { SettingsPending: false, Name: "挂机" });
        File.WriteAllText(paths.Accounts, "{");
        File.SetLastWriteTimeUtc(paths.Accounts, DateTime.UtcNow.AddSeconds(3));
        live.Poll();
        Require(live.Pending is null && live.Character == "two" && tracker.Current!.SettingsFailed);
    }

    private static void LiveSettingsCloudRace()
    {
        var profile = new AccountProfile(Guid.NewGuid(), "hunter", "A", null);
        var run = new AccountRunConfiguration(new(), [], [], null);
        var stale = new TaskCompletionSource<(AccountProfile, AccountRunConfiguration)>();
        long stamp = 2;
        var live = new WorkerLiveSettings(profile, run, 1, () => stamp,
            _ => stamp == 2 ? stale.Task : Task.FromResult((profile, run with { RevivePriorities = ["latest"] })),
            NoOpAppLogger.Instance);
        live.Poll();
        Require(live.Pending is null);
        stamp++;
        stale.SetResult((profile, run with { RevivePriorities = ["old"] }));
        live.Poll();
        Require(live.Pending is null);
        live.Poll();
        Require(live.Pending?.Configuration.RevivePriorities.Single() == "latest");
    }

    private static void LiveSettings()
    {
        var profile = new AccountProfile(Guid.NewGuid(), "hunter", "A", null);
        var item = new BagItem(Guid.NewGuid(), 3402, "柔软的毛皮", 3, null, 4, 4);
        var sale = new BagFilterSettings { Sell = [item.Name!] };
        var auction = new BagFilterSettings { Auction = [item.Name!] };
        AccountRunConfiguration Config(BagFilterSettings filter) =>
            new(new() { Maintenance = new() { BagFilter = filter } }, [], [], null);
        var initial = Config(sale);
        var next = Config(auction);
        long stamp = 1;
        var live = new WorkerLiveSettings(profile, initial, 1, () => stamp,
            _ => Task.FromResult((profile, next)), NoOpAppLogger.Instance);
        Require(live.Filter(sale).CanSell(item));
        stamp++;
        Require(!live.Filter(sale).CanSell(item) && live.Filter(sale).CanAuctionAtLowestPrice(item));
        Require(live.Pending is null);
        next = next with { Automation = next.Automation with { Mode = HuntMode.Free }, ExcludedMonsters = ["狼"] };
        stamp++;
        live.Poll();
        Require(live.Pending?.Configuration.Automation.Mode == HuntMode.Free);
        Require(live.Pending!.Configuration.ExcludedMonsters.Single() == "狼");
        live.Apply(live.Pending);
        Require(live.Pending is null);
        profile = profile with { Id = Guid.NewGuid() };
        next = initial;
        stamp++;
        live.Poll();
        Require(live.Pending is null && !live.Filter(sale).CanSell(item));
        var multi = initial.Automation with { Mode = HuntMode.Path, HuntAreas = [new(new(1, new(10, 5, 1)), 15)] };
        Require(!WorkerLiveSettings.RouteChanged(multi, multi with { HuntRoute = new() { Points = [new(3, 0, 0)] } }));
        Require(WorkerLiveSettings.RouteChanged(multi, multi with { HuntAreas = [multi.HuntAreas[0] with { Radius = 30 }] }));
        var free = initial.Automation with { Mode = HuntMode.Free };
        Require(!WorkerLiveSettings.RouteChanged(free, free with { FreeHunt = free.FreeHunt with { LevelsAbove = 4 } }));
        Require(WorkerLiveSettings.RouteChanged(free, free with { FreeHunt = free.FreeHunt with { Start = new(0, new(1, 2, 3)) } }));
        Require(WorkerLiveSettings.RouteChanged(free, initial.Automation));
        HuntTests.CheckSettingsBoundary();
        LiveSettingsFromDisk();
        LiveSettingsCloudRace();
    }
}

internal static partial class HuntTests
{
    internal static void CheckSettingsBoundary()
    {
        var frame = FrameWorld();
        Check(HuntController.CanSwitchSettings(frame, HuntState.Acquire, false), "idle");
        Check(!HuntController.CanSwitchSettings(frame, HuntState.Acquire, true), "trip");
        Check(!HuntController.CanSwitchSettings(frame, HuntState.Fight, false), "fight");
        Check(!HuntController.CanSwitchSettings(frame with { OnTaxi = true }, HuntState.Explore, false), "taxi");
        Check(!HuntController.CanSwitchSettings(frame with { Life = HuntLife.Ghost }, HuntState.Acquire, false), "ghost");
        Check(!HuntController.CanSwitchSettings(frame with { PlayerCastingOrChanneling = true }, HuntState.Care, false), "cast");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var game = new Fake();
        var controller = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], settingsPending: () => true);
        controller.RunAsync(() => true, timeout.Token).GetAwaiter().GetResult();
        Check(game.Moves.Count == 0, "pending changes stop before the next movement");
    }
}
