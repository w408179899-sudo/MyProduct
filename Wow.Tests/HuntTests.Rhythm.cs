using Wow.Application.Hunting;
using static Wow.Core.Accounts.BehaviorSocket;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;
using Wow.Application.Accounts;
using Wow.Infrastructure.WorkerProcesses;
using System.Text.Json;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static async Task RestTravelAndDefenseAsync()
    {
        var clock = new Clock();
        var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(4)), clock);
        engine.Behavior.Apply(new((RestFrequency, 100), (RestDuration, 100)));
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
        engine.Behavior.Apply(new((RestFrequency, 100), (RestDuration, 0)));
        for (int i = 0; i < 305 && engine.BreakActive; i++)
        {
            clock.Advance(1000);
            await bot.TickAsync(default);
        }
        Check(!engine.BreakActive && game.World.Position.Point == Start, "Return to the original hunting location");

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
        clock.Advance((BehaviorProfile.Default.Tempo.BreakMax + 1) * 60000);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == clearing && bot.State == HuntState.Resting,
            "Use a reachable clearing outside the gate and reject the unsafe shortcut");
    }

    internal static async Task RhythmAsync()
    {
        static BehaviorProfile At(int v) => new((RestFrequency, v), (RestDuration, v),
            (PanelFrequency, v), (AfterLootFrequency, v), (JumpFrequency, v));
        HuntTempo[] expected = [
            new(80, 150, 15, 60, 300, 600, 3, 10),
            new(45, 90, 30, 120, 180, 420, 8, 25),
            new(25, 60, 60, 180, 90, 300, 12, 38),
            new(15, 40, 90, 240, 60, 180, 20, 50),
            new(10, 25, 120, 300, 30, 120, 30, 65)];
        for (int i = 0; i < expected.Length; i++) Check(At(i * 25).Tempo == expected[i], "Socket anchors");
        Check(At(37).Tempo.BreakMin is > 25 and < 45 && At(20).Tempo == BehaviorProfile.Default.Tempo, "Interpolation");
        Check(new BehaviorProfile((JumpFrequency, 0), (AfterLootFrequency, 100), (PanelFrequency, 50),
            (RestDuration, 25), (RestFrequency, 75)).Tempo == new HuntTempo(15, 40, 30, 120, 90, 300, 30, 10), "Independent sockets");
        var clock = new Clock();
        var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
        engine.Behavior.Apply(At(0));
        var game = new Fake();
        var nav = new FakeHuntNavigation();
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], clock, navigation: nav, actions: engine);
        await bot.TickAsync(default);
        clock.Advance(30 * 60000);
        await bot.TickAsync(default);
        Check(!engine.BreakActive, "Focused interval");
        engine.Behavior.Apply(At(100));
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
            var profile = At(level);
            var jumps = 0;
            var bags = 0;
            for (var i = 0; i < 10000; i++)
            {
                if ((await randomPolicy.DecideAsync(new(HuntOpportunity.Segment, Profile: profile), default)).Action ==
                    OptionalAction.Jump) jumps++;
                if ((await randomPolicy.DecideAsync(new(HuntOpportunity.LootFinished, Profile: profile), default)).Action ==
                    OptionalAction.Bags) bags++;
            }
            var curve = profile.Tempo;
            Check(Math.Abs(jumps / 100d - curve.JumpPercent) < 2 && Math.Abs(bags / 100d - curve.BagPercent) < 2,
                "Displayed probabilities agree with policy");
        }
        var timer = new HuntBreakTimer();
        var tempo = At(100).Tempo;
        timer.Schedule(0);
        Check(timer.BeginIfDue(26 * 60000, tempo), "Break due");
        for (var i = 0; i < 70; i++) timer.Wait(1600000 + i * 1000, tempo);
        Check(!timer.Wait(1800000, tempo), "Do not count combat or travel");
        for (int i = 1; i <= 301; i++) timer.Wait(1800000 + i * 1000, tempo);
        Check(timer.Wait(2101000, tempo), "Rest finishes after enough safe time");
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
            original, NoOpAppLogger.Instance, new WeeklyRestPlanStore(fixture.Root, TimeProvider.System));
        Require(!read.Read().DynamicBehavior);
        var legacy = JsonSerializer.Deserialize<HuntRhythm>("""{"pace":0,"dynamicBehavior":true}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Require(legacy?.DynamicBehavior == true && !JsonSerializer.Serialize(legacy).Contains("Pace"));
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
                    var viewModel = Find<Button>(dialog, "viewBehaviorValues");
                    Require(viewModel.Visible && viewModel.Right <= viewModel.Parent!.ClientSize.Width &&
                        viewModel.Text.Contains(BehaviorCatalog.All.Count.ToString()));
                    viewModel.PerformClick();
                    var viewer = dialog.OwnedForms.Single(w => w.Name == "behaviorValues");
                    var values = Find<DataGridView>(viewer, "behaviorSliders");
                    Require(values.ReadOnly && values.Rows.Count == BehaviorCatalog.All.Count &&
                        values.Rows.Cast<DataGridViewRow>().All(row => row.Cells["value"].Value?.ToString() == "—"));
                    var toggle = Find<CheckBox>(dialog, "dynamicBehavior");
                    bool savedModel = toggle.Checked;
                    toggle.Checked = true;
                    CheckBehaviorWindow((AccountSettingsForm)dialog, viewer, values);
                    toggle.Checked = savedModel;
                    viewer.Close();
                    Require(dialog.Controls.Find("pickRestPoint", true).Length == 0 &&
                        dialog.Controls.Find("restPoints", true).Length == 0);
                    Require(dialog.Controls.Find("huntPace", true).Length == 0 &&
                        dialog.Controls.Find("pacePreview", true).Length == 0);
                    Require(toggle.Visible && toggle.Right <= toggle.Parent!.ClientSize.Width &&
                        toggle.Checked == (lang == UiText.English));
                    toggle.Checked = !toggle.Checked;
                    PumpUntil(() => accounts.Load().Single().Rhythm?.DynamicBehavior == toggle.Checked);
                    Require(read.Read().DynamicBehavior == toggle.Checked);
                    dialog.Close();
                });
            }
        }
        finally { UiText.Language = previous; }
        accounts.SaveRhythm(original.Id, new() { DynamicBehavior = true });
        Require(read.Read().DynamicBehavior && accounts.Load().Single().Name == original.Name);
        var other = accounts.Add(Profile(2), "", fixture.Online);
        accounts.SaveRhythm(other, new() { DynamicBehavior = false });
        Require(read.Read().DynamicBehavior && accounts.Load().Single(x => x.Id == other).Rhythm?.DynamicBehavior == false);
    }

    private static void CheckBehaviorWindow(AccountSettingsForm form, Form viewer, DataGridView grid)
    {
        var help = BehaviorCatalog.All.Select(item =>
            BehaviorValuesForm.Explanation(item, UiText.Language == UiText.English)).ToArray();
        Require(help.All(text => !string.IsNullOrWhiteSpace(text)) && help.Distinct().Count() == help.Length);
        var tracker = new WorkerActivityTracker(TimeProvider.System);
        tracker.Report("选择目标");
        tracker.Settings(12, false, false);
        using var model = new HuntModelRuntime(NoOpAppLogger.Instance, seed: 24, report: tracker.ReportBehavior);
        var target = new HuntBehavior(new Random(31));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        void Refresh(bool active = true)
        {
            var status = new WorkerProcessStatus(123, DateTimeOffset.UtcNow, 0) { Activity = tracker.Current };
            var wire = JsonSerializer.Serialize(status, options);
            var copy = JsonSerializer.Deserialize<WorkerProcessStatus>(wire, options)!;
            Require(copy.Activity?.SettingsStamp == 12);
            form.UpdateSettingsReceipt(new AccountWorkerView("test", Active: active, Activity: copy.Activity));
        }
        bool Empty() => grid.Rows.Cast<DataGridViewRow>().All(row => row.Cells["value"].Value?.ToString() == "—");
        for (int i = 0; i < 2; i++)
        {
            model.Tick(target, true, i * 10800001L);
            tracker.Report(i == 0 ? "选择目标" : "战斗中");
            Refresh();
            Require(Find<Label>(viewer, "behaviorStatus").Text.Contains($"v{i+1}"));
            var summary = Find<Label>(form, "behaviorSummary");
            Require(summary.Visible && summary.Right <= summary.Parent!.ClientSize.Width &&
                summary.Text.Contains($"v{i+1}") && summary.Text.Contains(tracker.Current!.Behavior!.NextAt.ToLocalTime().ToString("HH:mm:ss")));
            var english = UiText.Language == UiText.English;
            foreach (var item in BehaviorCatalog.All)
            {
                var socket = item.Socket;
                var row = grid.Rows.Cast<DataGridViewRow>().Single(r => r.Cells["id"].Value.ToString() == ((int)socket).ToString("00"));
                Require(row.Cells["slider"].Value.ToString() == item.Name(english) &&
                    row.Cells["group"].Value.ToString() == item.GroupName(english) &&
                    row.Cells["value"].Value.ToString() == target.Current.Profile[socket].ToString() &&
                    (int)row.Cells["level"].Value == target.Current.Profile[socket]);
            }
            grid.Refresh();
        }
        Refresh(active: false);
        Require(Empty());
        model.SetAttached(false);
        Refresh();
        Require(Empty());
        model.SetAttached(true);
        Refresh();
        Require(!Empty());
        model.Tick(target, false, 10800002);
        Refresh();
        Require(Empty());
    }
}
