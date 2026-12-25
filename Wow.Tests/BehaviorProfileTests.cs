using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Diagnostics;
using System.Numerics;
using static Wow.Core.Accounts.BehaviorSocket;

namespace Wow.Tests;

internal static class BehaviorProfileTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Reject(params (BehaviorSocket, int)[] values)
    {
        try { _ = new BehaviorProfile(values); }
        catch (ArgumentException) { return; }
        throw new Exception("Accepted invalid profile");
    }

    private static BehaviorProfile Only(BehaviorSocket shortcut) =>
        new(BehaviorProfile.PanelSockets.ToArray().Select(s => (s, s == shortcut || s == BagPreference ? 100 : 0)).ToArray());

    internal static void Check()
    {
        CheckLimits();
        CombatVariation();
        var catalog = BehaviorCatalog.All;
        Require(catalog.Where(d => (int)d.Socket is >= 24 and <= 32).Select(d => d.Key).Order()
            .SequenceEqual(new[] { "Distance", "Direction", "Center", "Engage", "Opener", "Resource", "Finisher", "Sustain", "Duration" }
                .Select(key => "wow.Combat" + key).Order()), "Missing combat preferences");
        Require(catalog.Select(d => d.Socket).Order().SequenceEqual(Enum.GetValues<BehaviorSocket>()) &&
            catalog.Select(d => d.Key).Distinct().Count() == catalog.Count &&
            catalog.All(d => d.Name(false).Any(char.IsLetter) && d.Name(true).Any(char.IsLetter) &&
                d.GroupName(false).Any(char.IsLetter) && d.GroupName(true).Any(char.IsLetter)), "Incomplete socket catalog");
        Reject((JumpFrequency, -1));
        Reject((BagDuration, 101));
        Reject(((BehaviorSocket)0, 50));
        Reject((PanelK, 0), (PanelK, 1));
        Reject(BehaviorProfile.PanelSockets.ToArray().Select(s => (s, 0)).ToArray());
        var first = new HuntBehavior(new Random(12));
        var second = new HuntBehavior(new Random(12));
        var original = first.Current;
        foreach (var key in Enum.GetValues<PanelKey>())
        {
            first.Apply(Only(catalog.Single(d => d.Shortcut == key).Socket));
            Require(first.Current.Panels == new StartupPanels(key, null), $"Weighted selection {key}");
        }
        first.Apply(new((BagPreference, 0), (JumpFrequency, 0)));
        Require(!first.Current.Panels.IncludesBags && first.Current.JumpsEnabled && second.Current == original,
            "Zero weights or worker isolation");
        var panels = first.Current.Panels;
        first.Apply(new((BagPreference, 0), (JumpFrequency, 100)));
        Require(first.Current.Panels == panels && first.Current.JumpsEnabled, "Unrelated changes rerolled panels");
        first.Apply(BehaviorProfile.Default);
        Require(first.Current == original, "Unplug did not restore startup choices");

        var snap = new MonsterSnapSettings { Hybrid = true };
        var profile = new BehaviorProfile((MousePreference, 0));
        Require(snap.ChooseMouse(0) && !snap.ChooseMouse(0, profile[MousePreference]) && snap.ChooseMouse(99, 100) &&
            !(snap with { Hybrid = false }).ChooseMouse(0, 100) &&
            (snap with { Hybrid = false, UseLeftClick = true }).ChooseMouse(99, 0), "Forced selection or hybrid preference");
        Require(profile.Tempo == BehaviorProfile.Default.Tempo, "Partial override changed defaults");
        var timer = new HuntBreakTimer();
        var rest = new BehaviorProfile((RestFrequency, 100), (RestDuration, 0));
        var tempo = timer.RestTempo(rest);
        Require(tempo is { BreakMin: 10, BreakMax: 25, RestMin: 15, RestMax: 60 } &&
            timer.BeginIfDue(34 * 60000, tempo), "Independent break sliders");
        Require(timer.RestTempo(BehaviorProfile.Default) == tempo, "Active break changed on swap");
        timer.Schedule(34 * 60000);
        Require(timer.RestTempo(BehaviorProfile.Default) == BehaviorProfile.Default.Tempo, "Next break missed swap");

        ActionPlan Plan(int value, HuntOpportunity eventType, int repeat = 0)
        {
            var sliders = new BehaviorProfile((JumpFrequency, 100), (RepeatJump, repeat), (JumpCount, value),
                (FirstJumpDistance, value), (JumpSpacing, value), (JumpInterval, value), (PanelDuration, value),
                (AfterLootFrequency, 100), (BagDuration, value));
            return new RandomHuntPolicy(new LowRoll()).DecideAsync(new(eventType, Profile: sliders), default).Result;
        }
        var low = Plan(0, HuntOpportunity.Segment);
        var high = Plan(100, HuntOpportunity.Segment);
        Require(low is { Action: OptionalAction.Jump, Count: <= 2, FirstYard: <= 12, Spacing: <= 25, IntervalMs: <= 2750 } &&
            high is { Count: >= 4, FirstYard: >= 14, Spacing: >= 38, IntervalMs: >= 4250 } &&
            Plan(100, HuntOpportunity.Segment, 100) is { Spacing: 7, IntervalMs: 1100 }, "Jump mapping");
        foreach (var kind in new[] { HuntOpportunity.PanelCheck, HuntOpportunity.LootFinished })
            Require(Plan(100, kind).DurationMs > Plan(0, kind).DurationMs, $"Duration {kind}");
    }

    private sealed class LowRoll : Random
    {
        public override int Next(int maxValue) => maxValue == 100 ? 15 : 0;
        public override int Next(int minValue, int maxValue) => minValue;
        public override double NextDouble() => .5;
    }

    internal static void CombatVariation()
    {
        var first = Guid.Parse("00112233-4455-6677-8899-000000000001");
        var second = Guid.Parse("00112233-4455-6677-8899-000000000002");
        var target = Guid.Parse("00000011-0000-0000-0000-000000000099");
        using var model = new HuntModelRuntime(NoOpAppLogger.Instance, seed: 457);
        var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), model: model);
        Require(!engine.CombatStyle(first, target).Enabled, "Disabled style");
        model.Tick(engine.Behavior, true, 1);
        var original = engine.CombatStyle(first, target);
        Require(original.Enabled && original == engine.CombatStyle(first, target), "Stable per fight");
        Require(original != engine.CombatStyle(second, target), "Same class and settings must allow different character preferences");
        Require(original != engine.CombatStyle(first, second), "Next fight can vary");
        Require(!engine.CombatStyle(Guid.Empty, target).Enabled && !engine.CombatStyle(first, Guid.Empty).Enabled,
            "Missing identity must preserve baseline");
        for (var i = 1; i <= 1024; i++)
        {
            var style = engine.CombatStyle(first, new Guid(i, 0, 0, new byte[8]));
            Require(new[] { style.Direction, style.Distance, style.Center, style.Engage, style.Resource, style.Finisher,
                style.Sustain, style.Duration, style.Opener }.All(value => value is >= 0 and <= 100), "Combat limits");
            Require(Math.Abs(style.Finisher - original.Finisher) <= 24, "Per-target variation must be bounded");
        }
        model.Tick(engine.Behavior, false, 2);
        Require(!engine.CombatStyle(first, target).Enabled, "Disable at next decision");
        var partial = new BehaviorProfile((CombatDirection, 100));
        Require(partial.Combat is { Enabled: true, Direction: 100, Finisher: 0, Sustain: 100 },
            "Position settings alone must not alter rogue decisions");
    }

    private sealed class TailRandom : Random
    {
        public override double NextDouble() => Math.BitDecrement(1d);
    }

    private static void CheckLimits()
    {
        var model = new HuntBehavior(new Random(42));
        Require(model.TryApply((MousePreference, 100)), "Valid model rejected");
        var saved = model.Current;
        Require(!model.TryApply(null) && !model.TryApply((JumpCount, int.MaxValue)) &&
            !model.TryApply((JumpCount, int.MinValue)) && !model.TryApply((JumpCount, 1), (JumpCount, 2)) &&
            !model.TryApply(((BehaviorSocket)(-1), 20)) &&
            !model.TryApply(BehaviorProfile.PanelSockets.ToArray().Select(s => (s, 0)).ToArray()) &&
            ReferenceEquals(saved, model.Current), "Bad update replaced last valid model");
        Require(model.TryApply() && model.Current.Profile[MousePreference] is null, "Unplug");
        var panel = new RandomHuntPolicy(new TailRandom()).DecideAsync(
            new(HuntOpportunity.PanelCheck, Profile: new((PanelDuration, 100))), default).Result;
        Require(panel.DurationMs is >= 1200 and <= 10000, "Panel duration exceeded 10 seconds");
        for (var value = 0; value <= 100; value++)
        {
            var profile = new BehaviorProfile(Enum.GetValues<BehaviorSocket>()
                .Select(s => (s, s is PanelM or PanelK ? 100 : value)).ToArray());
            Require(profile.BagCooldownMs is >= 45000 and <= 75000, "Bag cooldown outside limits");
            var t = profile.Tempo;
            Require(t.PanelMin >= 30 && t.PanelMin <= t.PanelMax && t.PanelMax <= 600 &&
                t.BreakMin >= 10 && t.BreakMin <= t.BreakMax && t.BreakMax <= 150 &&
                t.RestMin >= 15 && t.RestMin <= t.RestMax && t.RestMax <= 300 &&
                t.JumpPercent is >= 10 and <= 65 && t.BagPercent is >= 3 and <= 30, "Socket limits");
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal int Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }

    internal static async Task CheckTimersAsync(HuntWorld world)
    {
        var clock = new Clock();
        var engine = new HuntActionEngine(new RandomHuntPolicy(new LowRoll()), clock, new Random(22));
        var sliders = BehaviorProfile.PanelSockets.ToArray().Select(s => (s, s == PanelM || s == BagPreference ? 100 : 0))
            .Append((AfterLootFrequency, 100)).Append((BagCooldown, 0)).Append((PanelFrequency, 100)).ToArray();
        engine.Behavior.Apply(new(sliders));
        async Task<OptionalAction> Decide(HuntOpportunity kind) => (await engine.PanelAsync(world, kind, default)).Action;
        Require(await Decide(HuntOpportunity.LootFinished) == OptionalAction.Bags, "Guaranteed bag");
        clock.Seconds = 29;
        Require(await Decide(HuntOpportunity.PanelCheck) == OptionalAction.Skip, "Panel earlier than minimum");
        clock.Seconds = 44;
        engine.Behavior.Apply(new(sliders));
        Require(await Decide(HuntOpportunity.LootFinished) == OptionalAction.Skip, "Early bag");
        clock.Seconds = 45;
        Require(await Decide(HuntOpportunity.LootFinished) == OptionalAction.Bags, "Bag cooldown");
        clock.Seconds = 120;
        Require((await engine.PanelAsync(world with { PlayerCastingOrChanneling = true }, HuntOpportunity.PanelCheck, default)).Action == OptionalAction.Skip &&
            (await engine.PanelAsync(world with { Target = world.Target with { Defending = true, Health = 10 } },
                HuntOpportunity.PanelCheck, default)).Action == OptionalAction.Skip, "Optional UI during casting or defense");
        Require(await Decide(HuntOpportunity.PanelCheck) == OptionalAction.Panel, "Panel frequency");
        engine.Behavior.Apply(new((JumpFrequency, 100)));
        var pending = engine.StartSegment(90, default);
        engine.Behavior.Apply(new((JumpFrequency, 0)));
        Require(pending?.Take(65, TimeSpan.FromSeconds(3)) == true && engine.StartSegment(90, default)?.Take(65, TimeSpan.FromSeconds(3)) == false,
            "Swap must affect the next segment only");
    }
}

internal static partial class HuntTests
{
    internal static async Task BehaviorSelectionAsync()
    {
        await VerifyModelWorkerAsync();
        foreach (var preference in new[] { 0, 100 })
        {
            var game = FreeGame(FreeMonster("混合目标", 15, 30));
            game.SelectionView = new(new(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 1.22f),
                new(0, 0, 1280, 720));
            var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45,
                MonsterSnap = new MonsterSnapSettings { Hybrid = true, MousePercent = 100 - preference }.Normalize() };
            var clock = new Clock();
            var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
            engine.Behavior.Apply(new((MousePreference, preference)));
            var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock,
                new FakeHuntNavigation { ClearShot = true }, actions: engine);
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([preference == 0 ? HuntInput.SelectEnemyTab : HuntInput.SelectEnemy]),
                $"Hybrid selection with preference {preference} sent {string.Join(',', game.Inputs)}");
        }
    }

    private static async Task VerifyModelWorkerAsync()
    {
        var clock = new Clock();
        var enabled = false;
        using var runtime = new HuntModelRuntime(NoOpAppLogger.Instance, seed: 42);
        var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock,
            readRhythm: () => new() { DynamicBehavior = enabled }, model: runtime);
        var startup = engine.Behavior.Current;
        var game = FreeGame();
        HuntController NewController() => new(Settings with { Mode = HuntMode.Free }, game, NoOpAppLogger.Instance,
            [], [], clock, new FakeHuntNavigation { ClearShot = true }, actions: engine);
        var bot = NewController();
        await bot.TickAsync(default);
        Check(runtime.Revision == 0 && engine.Behavior.Current == startup, "No model without opt-in");
        enabled = true;
        clock.Advance(1200);
        await bot.TickAsync(default);
        var current = engine.Behavior.Current;
        var sockets = Enum.GetValues<BehaviorSocket>();
        Check(runtime.Revision == 1 && sockets.Length == BehaviorCatalog.All.Count &&
            sockets.All(k => current.Profile[k] is >= 0 and <= 100), "First tick must apply every registered socket");
        await NewController().TickAsync(default);
        Check(ReferenceEquals(current, engine.Behavior.Current), "Keep model across controller reconstruction");
        var time = Environment.TickCount64;
        runtime.Tick(engine.Behavior, true, time + 3500000);
        Check(runtime.Revision == 1, "Early rotation");
        for (var i = 1; i <= 1000; i++)
        {
            runtime.Tick(engine.Behavior, true, time + i * 10800001L);
            var next = engine.Behavior.Current;
            Check(runtime.Revision == i + 1 && current.Panels == next.Panels &&
                sockets.All(k => Math.Abs(next.Profile[k]!.Value - current.Profile[k]!.Value) <= 8) &&
                engine.MousePreference(0) == 0 && engine.MousePreference(100) == 100 &&
                engine.MousePreference(65) is >= 55 and <= 75, "Model boundary or rotation");
            current = next;
        }
        enabled = false;
        clock.Advance(1200);
        await bot.TickAsync(default);
        Check(runtime.Revision == 0 && engine.Behavior.Current == startup, "Restore startup choices on disable");
        runtime.Dispose();
        runtime.Tick(engine.Behavior, true, time);
        Check(engine.Behavior.Current == startup, "No publication after stop");
    }
}
