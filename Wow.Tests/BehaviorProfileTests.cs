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
        Require(Enum.GetValues<BehaviorSocket>().Select(s => (int)s).SequenceEqual(Enumerable.Range(1, 23)), "Socket IDs");
        Reject((JumpFrequency, -1));
        Reject((BagDuration, 101));
        Reject(((BehaviorSocket)99, 50));
        Reject((PanelK, 0), (PanelK, 1));
        Reject(BehaviorProfile.PanelSockets.ToArray().Select(s => (s, 0)).ToArray());
        var first = new HuntBehavior(new Random(12));
        var second = new HuntBehavior(new Random(12));
        var original = first.Current;
        foreach (var key in Enum.GetValues<PanelKey>())
        {
            first.Apply(Only(Enum.Parse<BehaviorSocket>("Panel" + key)));
            Require(first.Current.Panels == new StartupPanels(key, null), $"Weighted selection {key}");
        }
        first.Apply(new((BagPreference, 0), (JumpFrequency, 0)));
        Require(!first.Current.Panels.IncludesBags && !first.Current.JumpsEnabled && second.Current == original,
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
        for (int pace = 0; pace <= 100; pace++)
            Require(profile.Tempo(pace) == HuntTempo.At(pace), "Partial override changed pace");

        var timer = new HuntBreakTimer();
        var rest = new BehaviorProfile((RestFrequency, 100), (RestDuration, 0));
        var tempo = timer.RestTempo(rest, 50);
        Require(tempo is { BreakMin: 25, BreakMax: 34, RestMin: 60, RestMax: 90 } &&
            timer.BeginIfDue(34 * 60000, tempo), "Independent break sliders");
        Require(timer.RestTempo(BehaviorProfile.Default, 50) == tempo, "Active break changed on swap");
        timer.Schedule(34 * 60000);
        Require(timer.RestTempo(BehaviorProfile.Default, 50) == HuntTempo.At(50), "Next break missed swap");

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
        public override int Next(int maxValue) => 0;
        public override int Next(int minValue, int maxValue) => minValue;
        public override double NextDouble() => .5;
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
            !model.TryApply(((BehaviorSocket)999, 20)) &&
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
            for (var pace = 0; pace <= 100; pace++)
            {
                var user = HuntTempo.At(pace);
                var t = profile.Tempo(pace);
                Require(t.PanelMin >= user.PanelMin && t.PanelMin <= t.PanelMax && t.PanelMax <= user.PanelMax &&
                    t.BreakMin >= user.BreakMin && t.BreakMin <= t.BreakMax && t.BreakMax <= user.BreakMax &&
                    t.RestMin >= user.RestMin && t.RestMin <= t.RestMax && t.RestMax <= user.RestMax &&
                    t.JumpPercent >= 0 && t.JumpPercent <= user.JumpPercent &&
                    t.BagPercent >= 0 && t.BagPercent <= user.BagPercent, "Slider escaped account pace");
            }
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
        clock.Seconds = 44;
        engine.Behavior.Apply(new(sliders));
        Require(await Decide(HuntOpportunity.LootFinished) == OptionalAction.Skip, "Early bag");
        clock.Seconds = 45;
        Require(await Decide(HuntOpportunity.LootFinished) == OptionalAction.Bags &&
            await Decide(HuntOpportunity.PanelCheck) == OptionalAction.Skip, "Bag cooldown or early panel");
        clock.Seconds = 203;
        Require(await Decide(HuntOpportunity.PanelCheck) == OptionalAction.Skip, "Panel earlier than account minimum");
        clock.Seconds = 267;
        Require((await engine.PanelAsync(world with { PlayerCastingOrChanneling = true }, HuntOpportunity.PanelCheck, default)).Action == OptionalAction.Skip &&
            (await engine.PanelAsync(world with { Target = world.Target with { Defending = true, Health = 10 } },
                HuntOpportunity.PanelCheck, default)).Action == OptionalAction.Skip, "Optional UI during casting or defense");
        Require(await Decide(HuntOpportunity.PanelCheck) == OptionalAction.Panel, "Panel frequency");
        engine.Behavior.Apply(new((JumpFrequency, 100)));
        var pending = engine.StartSegment(90, default);
        engine.Behavior.Apply(new((JumpFrequency, 0)));
        Require(pending?.Take(65, TimeSpan.FromSeconds(3)) == true && engine.StartSegment(90, default) is null,
            "Swap must affect the next segment only");
    }
}

internal static partial class HuntTests
{
    internal static async Task BehaviorSelectionAsync()
    {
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
}
