using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static async Task RestTravelAndDefenseAsync()
    {
        var settings = new HuntRhythm { Pace = 0 };
        var clock = new Clock();
        var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(4)), clock, readRhythm: () => settings);
        var game = new Fake();
        var nav = new FakeHuntNavigation();
        var monitor = new HuntProgressMonitor(clock);
        var bot = new HuntController(Settings with { EnableLoot = false }, game, NoOpAppLogger.Instance,
            [], [], clock, navigation: nav, actions: engine, progressMonitor: monitor);
        clock.Advance(26 * 60000);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Resting && game.Moves.Count == 0, "Stay on safe ground");
        var threat = new NearbyMonster(Guid.NewGuid(), 1, "patrol", new(35, 0, 0), Aggressive: true);
        game.Monsters = new(Scope, [threat]);
        game.OnMove = () => game.Monsters = new(Scope, [threat with { Position = new(-10, 0, 0) }]);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == Start && game.Moves.Single().Route.Points.Last().X < -14,
            "Prefer open ground with clearance and abort if a patrol crosses the route");
        game.OnMove = null;
        await bot.TickAsync(default);
        var landing = game.World.Position.Point;
        Check(landing.X > 0 && game.Moves.Count == 2 && !HuntMonsterObstacles.ForBreak(game.Monsters)!.CoversDanger(landing),
            "Replan on opposite side after interception");
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Resting, "Arrive before counting");
        game.Monsters = new(Scope, [threat with { Position = landing with { X = landing.X - 4 } }]);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 3 && game.World.Position.Point.X > landing.X &&
            !HuntMonsterObstacles.ForBreak(game.Monsters)!.CoversDanger(game.World.Position.Point),
            "Move again when the patrol approaches the new rest point");
        await bot.TickAsync(default);
        threat = threat with { Position = game.World.Position.Point };
        for (var i = 0; i < 119; i++)
        {
            clock.Advance(1000);
            await bot.TickAsync(default);
            Check(monitor.Poll(false) == HuntRecoveryAction.None, "Intentional rest must not trigger recovery");
        }
        game.World = game.World with { Target = new(threat.Id, 80, true, false, threat.Position, Defending: true) };
        game.Combat = Frame(threat.Id);
        game.Monsters = new(Scope, [threat with { Target = Scope.Player }]);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && engine.BreakActive, "Counterattack during rest");
        game.World = game.World with { Target = game.World.Target with { Health = 0, Eligible = false, Defending = false } };
        game.Monsters = new(Scope, []);
        clock.Advance(330000);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(engine.BreakActive && bot.State == HuntState.Resting, "Resume remaining break after combat");
        settings = settings with { Pace = 100 };
        clock.Advance(1200);
        await bot.TickAsync(default);
        Check(!engine.BreakActive && game.World.Position.Point == Start, "Return to the original hunting location");

        settings = new() { Pace = 0 };
        clock.Advance(26 * 60000);
        nav.LocalCalls.Clear();
        threat = threat with { Position = Point1 };
        nav.Local = (_, _, _) => null;
        game.Monsters = new(Scope, [threat]);
        for (var i = 0; i < 3; i++) await bot.TickAsync(default);
        Check(!engine.BreakActive && nav.LocalCalls.Count == 3, "Defer unreachable rest instead of looping");
    }

    private static async Task RestOutsideGateAsync()
    {
        var clock = new Clock();
        var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(2)), clock);
        var patrol = new NearbyMonster(Guid.NewGuid(), 1, "patrol", new(10, 0, 0), Aggressive: true);
        var game = new Fake { Monsters = new(Scope, [patrol]) };
        // A wall leaves only two reachable clearings. The shorter route crosses the patrol.
        var clearing = new HuntRoutePoint(-58, 0, 0);
        var nav = new FakeHuntNavigation
        {
            Local = (start, target, _) => target switch
            {
                { X: -44 } when Math.Abs(target.Y) < .01m => GroundRoute(start, target) with { Waypoints = [Point1, target] },
                { X: -58 } when Math.Abs(target.Y) < .01m => GroundRoute(start, clearing),
                _ => null
            }
        };
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], clock, navigation: nav, actions: engine);
        clock.Advance((HuntTempo.At(HuntRhythm.DefaultPace).BreakMax + 1) * 60000);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == clearing && bot.State == HuntState.Resting,
            "Use a reachable clearing outside the gate and reject the unsafe shortcut");
    }

    internal static async Task RhythmAsync()
    {
        Check(HuntTempo.At(0).JumpPercent == 65 && HuntTempo.At(50).BagPercent == 12 &&
            HuntTempo.At(100).PanelMax == 600 && HuntTempo.At(37).BreakMin is > 15 and < 25, "tempo curve");
        var clock = new Clock();
        var profile = new HuntRhythm { Pace = 100 };
        var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock, readRhythm: () => profile);
        var game = new Fake();
        var nav = new FakeHuntNavigation();
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], clock, navigation: nav, actions: engine);
        await bot.TickAsync(default);
        clock.Advance(30 * 60000);
        await bot.TickAsync(default);
        Check(!engine.BreakActive, "Focused interval");
        profile = new() { Pace = 0 };
        clock.Advance(1100);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Resting && engine.BreakActive, "Live setting and safe rest");
        var unit = new NearbyMonster(Guid.NewGuid(), 1, "solo", Point1, Level: 1, Aggressive: true);
        game.Monsters = new(Scope, [unit]);
        clock.Advance(500);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.World.Position.Point.X < 0, "Avoid even one low level aggressor");
        var danger = HuntMonsterObstacles.ForBreak(new(Scope, []) { Contacts = [new(Guid.NewGuid(), Start, null)] });
        Check(danger!.CoversDanger(Point2), "Unidentified contacts are not safe");
        Check(HuntMonsterObstacles.ForBreak(new(Scope, [unit with { Position = null }])) == null, "Missing position");
        await RestTravelAndDefenseAsync();
        await RestOutsideGateAsync();
        var randomPolicy = new RandomHuntPolicy(new Random(51));
        foreach (var level in new[] { 0, 25, 50, 75, 100 })
        {
            var jumps = 0;
            var bags = 0;
            for (var i = 0; i < 10000; i++)
            {
                if ((await randomPolicy.DecideAsync(new(HuntOpportunity.Segment, Pace: level), default)).Action ==
                    OptionalAction.Jump) jumps++;
                if ((await randomPolicy.DecideAsync(new(HuntOpportunity.LootFinished, Pace: level), default)).Action ==
                    OptionalAction.Bags) bags++;
            }
            var curve = HuntTempo.At(level);
            Check(Math.Abs(jumps / 100d - curve.JumpPercent) < 2 && Math.Abs(bags / 100d - curve.BagPercent) < 2,
                "Displayed probabilities agree with policy");
        }
        var timer = new HuntBreakTimer();
        var pace = HuntTempo.At(0);
        timer.Schedule(0);
        Check(timer.BeginIfDue(26 * 60000, pace), "Break due");
        for (var i = 0; i < 70; i++) timer.Wait(1600000 + i * 1000, pace);
        Check(!timer.Wait(1800000, pace), "Do not count combat or travel");
        Check(timer.Wait(1800100, HuntTempo.At(100)), "Shorten active rest when pace changes");
    }
}

internal static partial class Program
{
    private static void RhythmSettings()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var original = accounts.Load().Single();
        var read = new WorkerRhythmSettings(fixture.AccountsPath, new JsonAccountProfileStore(fixture.AccountsPath),
            original, NoOpAppLogger.Instance);
        Require(read.Read().Pace == 80);
        var previous = UiText.Language;
        try
        {
            foreach (var lang in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = lang;
                var account = accounts.Load().Single();
                using var form = new AccountSettingsForm(account, accounts, schemes);
                DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                {
                    Find<TabControl>(dialog, "huntSettingsTabs").SelectTab("rhythmPage");
                    Require(dialog.Controls.Find("pickRestPoint", true).Length == 0 &&
                        dialog.Controls.Find("restPoints", true).Length == 0);
                    var slider = Find<TrackBar>(dialog, "huntPace");
                    Require(slider.Value == (lang == UiText.Chinese ? 80 : 0));
                    slider.Value = lang == UiText.Chinese ? 0 : 100;
                    PumpUntil(() => accounts.Load().Single().Rhythm?.Pace == slider.Value);
                    Require(Find<Label>(dialog, "pacePreview").Text.Contains(lang == UiText.Chinese ? "65%" : "10%"));
                    Require(read.Read().Pace == slider.Value);
                    var preview = Find<Label>(dialog, "pacePreview");
                    Require(preview.Visible && preview.Right <= preview.Parent!.ClientSize.Width);
                    Require(slider.Visible && slider.Right <= slider.Parent!.ClientSize.Width);
                    if (lang == UiText.English)
                    {
                        Find<Button>(dialog, "resetPace").PerformClick();
                        PumpUntil(() => slider.Value == 80 && accounts.Load().Single().Rhythm?.Pace == 80);
                    }
                    dialog.Close();
                });
            }
        }
        finally { UiText.Language = previous; }
        accounts.SaveRhythm(original.Id, new() { Pace = 25 });
        Require(read.Read().Pace == 25 && typeof(HuntRhythm).GetProperty("Points") == null);
        Require(accounts.Load().Single().Name == original.Name);
        var other = accounts.Add(Profile(2), "", fixture.Online);
        accounts.SaveRhythm(other, new() { Pace = 90 });
        Require(read.Read().Pace == 25 && accounts.Load().Single(x => x.Id == other).Rhythm?.Pace == 90);
    }
}
