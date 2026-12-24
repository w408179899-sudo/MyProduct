using Wow.Application.Hunting;
using Wow.Cloud;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class Program
{
    private static void SmoothNavigationSettings()
    {
        var previous = UiText.Language;
        try
        {
            foreach (var language in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = language;
                using var fixture = new Fixture();
                var accounts = fixture.NewAccounts();
                accounts.Add(Profile(1), "TestHunter", fixture.Online);
                var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
                foreach (var enable in new[] { true, false })
                {
                    using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
                    DriveDialog(() => form.ShowDialog(), window => window == form, dialog =>
                    {
                        var precise = Find<RadioButton>(dialog, "preciseNavigation");
                        var smooth = Find<RadioButton>(dialog, "smoothNavigation");
                        Require(precise.Visible && smooth.Visible && precise.Checked == enable && smooth.Checked != enable);
                        Require(precise.Text == (language == UiText.English ? "Precise movement" : "精准移动") &&
                            smooth.Text == (language == UiText.English ? "Smooth movement" : "流畅移动"));
                        Require(precise.Parent == smooth.Parent && precise.Parent!.ClientRectangle.Contains(precise.Bounds) &&
                            smooth.Parent!.ClientRectangle.Contains(smooth.Bounds) && !precise.Bounds.IntersectsWith(smooth.Bounds));
                        var reach = Find<TrackBar>(dialog, "navigationReach");
                        (enable ? smooth : precise).PerformClick();
                        Require(smooth.Checked == enable && precise.Checked != enable && reach.Value == 60);
                        Require(Find<RadioButton>(dialog, "smartTargeting").Checked &&
                            Find<RadioButton>(dialog, "holdRightCombat").Checked);
                        if (enable)
                        {
                            Find<TextBox>(dialog, "accountSchemeName").Text = "Test";
                            var saveScheme = Find<Button>(dialog, "saveAccountScheme");
                            saveScheme.PerformClick();
                            PumpUntil(() => saveScheme.Enabled);
                            Require(!form.HasSaved && accounts.Load().Single() is { SchemeName: "", Automation.SmoothNavigation: false });
                            precise.PerformClick();
                            var load = Find<Button>(dialog, "loadAccountScheme");
                            load.PerformClick();
                            PumpUntil(() => smooth.Checked && load.Enabled);
                        }
                        Find<Button>(dialog, "saveAccountSettings").PerformClick();
                        PumpUntil(() => form.HasSaved);
                        var cloud = new CloudPlanSettings { Automation = schemes.Load().Single().Settings };
                        Require(accounts.Load().Single().Automation.SmoothNavigation == enable && cloud.Automation.SmoothNavigation == enable);
                        var document = new CloudPlanDocument(new(Guid.NewGuid(), "Test", 1, 1, DateTimeOffset.UtcNow, "A"), cloud.ToJson());
                        Require(document.Settings.GetProperty("automation").TryGetProperty("smoothNavigation", out _) == enable);
                        Require(CloudPlanSettings.Read(document, forEditing: true).ToLocalAutomation().SmoothNavigation == enable);
                    });
                }
            }
        }
        finally { UiText.Language = previous; }
    }
}

internal static partial class HuntTests
{
    internal static async Task CheckServiceNavigationAsync()
    {
        var ground = new SmoothGround(() => (_, end) => new(end, 2), HuntMonsterObstacles.Empty);
        CoordinateRoute Plan(RoutePosition position, HuntRoutePoint target) =>
            GroundRoute(position, target) with { SmoothGround = ground };
        var navigation = new FakeHuntNavigation { Start = Plan };
        var clock = new Clock();
        var ghost = new Fake
        {
            World = FrameWorld() with { Life = HuntLife.Ghost, Corpse = Position(new(300, 0, 0)) },
            RecoveryEquipmentBroken = true,
            Healer = new(Scope, Guid.NewGuid(), 6491, "灵魂医者", Point2, IsInteractionTarget: true)
        };
        var bot = new HuntController(Settings with { SmoothNavigation = true }, ghost, NoOpAppLogger.Instance, [], [], clock, navigation);
        await bot.TickAsync(default);
        clock.Advance(650);
        await bot.TickAsync(default);
        Check(ghost.Moves.Single() is { SmoothGround: null, PreciseNavigation: true, ReachDistance: .85m },
            "前往灵魂医者必须保留精准移动。");
        Check(DmaHuntSession.MailboxWalk(Plan(Position(Start), Point2)) is
            { SmoothGround: null, PreciseNavigation: true, ReachDistance: 1.15m }, "邮箱短程接近保持原容差。");

        var game = new Fake { World = FrameWorld() with { OnTaxi = false } };
        await DmaMerchantSale.ApproachMerchantAsync(Merchant(3158, 90), game, navigation, game.World, default);
        Check(game.Moves.Single() is { SmoothGround: not null, ReachDistance: .85m },
            "普通商人行程可连续移动并保留原终点精度。");

        game = new Fake { World = FrameWorld() with { OnTaxi = false } };
        var auctioneer = new CleanupNpcBinding(8673, "拍卖师", Scope.Map) { CanAuction = true, Position = Point3 };
        navigation.RecoverSide = (origin, _, _) => Plan(origin, Point1);
        game.FollowMovement = (request, _, _) =>
        {
            if (game.Moves.Count == 1) throw new RouteWalkBlockedException("模拟受阻") { BlockedWaypoint = Point3 };
            game.World = game.World with { Position = Position(request.Route.Points[^1]) };
            return Task.FromResult(HuntMove.Arrived);
        };
        await DmaMerchantSale.ApproachAuctioneerAfterMailboxAsync(auctioneer, game, navigation,
            game.World, 800, NoOpAppLogger.Instance, default);
        Check(game.Moves.Count == 3 && game.Moves.All(move => move.SmoothGround is null) &&
            game.Moves[1].ReachDistance == .30m && game.PreciselyFacedPoints.SequenceEqual([Point3]),
            "拍卖区最后接近、受阻侧移和重算继续精准执行，并精确面向目标。");
    }
}
