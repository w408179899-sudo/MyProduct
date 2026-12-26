using Wow.Core.Skills;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static class RogueLearningModelTests
{
    internal static Task RunAsync()
    {
        var prior = RogueLearningModel.Load();
        Check(prior.Samples > 0, "missing embedded rogue training data");
        var s = new RogueObservation(32, 287, 52, 2, 1757, 6760);
        var curve = new RogueLearningModel();
        for (var i = 0; i < 24; i++)
        {
            curve.Observe(s with { Health = 20 }, s.Builder, 300);
            curve.Observe(s with { Health = 180 }, s.Builder, 4000);
        }
        var lower = curve.Predict(s with { Health = 75 });
        var higher = curve.Predict(s with { Health = 90 });
        Check(lower is { BuildCount: 0, BuildMs: > 0, Trusted: false } &&
              higher.BuildMs > lower.BuildMs && higher.BuildMs < 4000 && higher.SpellId == 0,
            "learned regression must predict across unseen states without authorizing an untried choice");
        var cold = new RogueLearningModel();
        var eligible = new CombatStep(90, 100, 32, 287, 52, 2, 1757, 6760, 1757, 0, 1757, "Build", "confirmed")
            { Candidates = [1757, 6760] };
        var selected = RogueLearningModel.TrainingRows([eligible, eligible with { Tick = 0 }, eligible,
            eligible with { Tick = 102, Candidates = [1757] }, eligible with { Tick = 103, Feedback = "no_effect" },
            eligible with { Tick = 104, Candidates = [1757, 6760, 5171] }], 350).ToArray();
        Check(selected is [{ Tick: 100, RemainingMs: 260 }], "duplicate or incomparable trial in learning cohort");
        foreach (var (hp, max) in new[] { (23, 71), (150, 600) })
        {
            var probe = s with { Health = hp, MaximumHealth = max };
            var learned = new RogueLearningModel();
            for (int i = 0; i < 20; i++)
            {
                learned.Observe(probe, probe.Builder, 1500);
                learned.Observe(probe, probe.Finisher, 250);
            }
            Check(learned.Predict(probe) is { Trusted: true, SpellId: 6760 }, "relative finisher window");
            var paired = eligible with { Health = hp, MaxHealth = max, Candidates = [1757, 6760, 6603] };
            Check(RogueLearningModel.TrainingRows([paired],350).Any() &&
                !RogueLearningModel.TrainingRows([paired with { Candidates = [1757,6603] }],350).Any(),
                "auto attack does not replace a damage alternative");
        }
        var late=eligible with {OffsetMs=599900};
        Check(RogueLearningModel.TrainingRows([late],600000).Count()==1 &&
              !RogueLearningModel.TrainingRows([late],600001).Any() &&
              !RogueLearningModel.TrainingRows([eligible,eligible with {Exclusion="claimed"}],350).Any(),
            "live and offline battle eligibility must agree at duration and exclusion boundaries");
        Check(!cold.Predict(s).Trusted, "empty model must defer");
        for (var i = 0; i < 20; ++i) cold.Observe(s, s.Builder, 950);
        Check(!cold.Predict(s).Trusted, "one-sided evidence");
        cold.Observe(s, s.Finisher, 100);
        Check(!cold.Predict(s).Trusted, "single lucky kill");
        for (var i = 0; i < 19; ++i) cold.Observe(s, s.Finisher, 250);
        var winner = cold.Predict(s);
        Check(winner is { Trusted: true, SpellId: 6760, BuildCount: 20, FinishCount: 20 } &&
            winner.BuildMs > winner.FinishMs, "matched favorable outcomes");
        Check(!cold.Predict(s with { Points = 3 }).Trusted && !cold.Predict(s with { Health = 160 }).Trusted &&
            !cold.Predict(s with { Finisher = s.Builder }).Trusted, "leak to unrelated context");
        foreach (var (builder,finisher) in new[] { (1758u,6761u), (900001u,900002u) })
        {
            var renamed = s with { Builder=builder, Finisher=finisher };
            var transferred = cold.Predict(renamed);
            Check(transferred.Trusted && transferred.SpellId==finisher, "apply learned role to current binding");
            var step = eligible with { Builder=builder, Finisher=finisher, SpellId=builder,
                Candidates=[builder,finisher] };
            Check(RogueLearningModel.TrainingRows([step],350).Single().SpellId==builder,
                "rank-independent training admission");
        }
        foreach (var ms in new[] { -2, 0, double.NaN, double.PositiveInfinity, 999_999 })
            cold.Observe(s, s.Builder, ms);
        cold.Observe(s, 123, 1000);
        cold.Observe(s with { Health = 0 }, s.Builder, 600);
        cold.Observe(s with { Points = 0 }, s.Finisher, 750);
        Check(cold.Samples == 40, "invalid feedback counted");
        var tie = new RogueLearningModel();
        for (var i = 0; i < 20; ++i)
        {
            tie.Observe(s, s.Builder, 235);
            tie.Observe(s, s.Finisher, 245);
        }
        Check(!tie.Predict(s).Trusted, "small margins must defer");
        using var bytes = new MemoryStream();
        cold.Save(bytes);
        bytes.Position = 0;
        var roundtrip = RogueLearningModel.Read(bytes);
        Check(roundtrip.Predict(s) == winner && roundtrip.Samples == 40, "round trip");
        roundtrip.Observe(s, 1757, 325);
        cold.Observe(s, 1757, 325);
        Check(roundtrip.Predict(s) == cold.Predict(s), "resumed fit differs from continuous online training");
        var weights = System.Text.Json.JsonSerializer.Deserialize<double[][]>(bytes.ToArray())!;
        weights[1][^1] += 1;
        using var invalid = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(weights));
        Check(RogueLearningModel.Read(invalid).Samples == 0, "corrupt coefficients must disable the prior");
        foreach (var broken in new[] { "", "null", "[", "{}", "[[1,2,3]]", "[[1],[0,0,0,-10,0,0]]" })
        {
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(broken));
            Check(RogueLearningModel.Read(input).Samples == 0, "broken model must be ignored");
        }
        var n = prior.Samples;
        prior.Observe(s, s.Builder, 400);
        Check(prior.Samples == n + 1 && RogueLearningModel.Load().Samples == n, "role isolation");
        return Task.CompletedTask;
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }
}
