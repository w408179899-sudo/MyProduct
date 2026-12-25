using Wow.Core.Hunting;

namespace Wow.Tests;

internal static class CombatEvolutionTests
{
    // Earn nine ordinary decisions outside the context being tested. They
    // supply budget but no estimate of how long the original action takes.
    private static EvolutionChoice DrawGuided(CombatEvolution learner)
    {
        const string scope = "skills-gear.13";
        for (int i = 0; i < 9; i++)
        {
            var prior = learner.Choose("sequence", scope + ".n3.p2.h4.m2.e1.s1757",
                "1757", ["1757","6760"], false, true);
            learner.Observe(prior, 2600, false, true, .12);
        }
        var action = learner.Choose("sequence", scope + ".n3.p3.h2.m2.e1.s1757",
            "1757", ["1757","6760"], true, true, discover:true);
        Check(action.Guided && action.Probability == .5, "lost guided comparison");
        return action;
    }

    internal static void MissingBaseline()
    {
        foreach (bool restart in new[] { false, true })
        {
            var learner = new CombatEvolution(6);
            for (int i = 0; i < 4; i++)
            {
                var action = DrawGuided(learner);
                Check(action.Trial && action.BaselineMs == null, "expected an unobserved control");
                learner.Observe(action, 3604, false, true, .1);
                if (restart) learner = CombatEvolution.Restore(learner.Save());
                Check(!learner.LoadFailed && learner.Rollbacks == 0 && learner.Promotions == 0,
                    "a missing baseline was treated as zero duration");
            }
        }
    }

    internal static void RandomizedOrder()
    {
        int lastTrial = 0, lastControl = 0;
        for (var seed = 1; seed <= 64; seed++)
        {
            var learner = new CombatEvolution(seed * 10297);
            int trials = 0, controls = 0;
            for (var n = 1; n <= 128; n++)
            {
                var action = DrawGuided(learner);
                bool eligible = n % 5 != 0;
                var compared = learner.Observe(action, action.Trial ? 1200 : 3200, false, true, .1,
                    comparisonEligible: eligible);
                Check(compared == eligible, "excluded outcome entered comparison");
                if (compared && action.Trial) trials++;
                if (compared && !action.Trial) controls++;
                if (n % 7 == 0) learner = CombatEvolution.Restore(learner.Save());
                Check(!learner.LoadFailed && learner.Trials == trials && learner.Rollbacks == 0, "invalid trial count");
                if (Math.Min(trials,controls) < 8)
                {
                    Check(learner.StableContexts == 0, "premature decision");
                    continue;
                }
                Check(learner.Promotions == 1 && learner.StableContexts == 1, "missed first balanced sample block");
                if (action.Trial) lastTrial++; else lastControl++;
                break;
            }
        }
        Check(lastTrial > 0 && lastControl > 0 && lastTrial + lastControl == 64, "both completion orders must be tested");
    }

    internal static void ControlArrivesLast()
    {
        foreach (var (trialMs,loss,promote,reject) in new[]
            { (1300, .10, 1, 0), (1300, .35, 0, 1), (3480, .10, 0, 0) })
        {
            var learner = new CombatEvolution(7);
            int trials = 0, controls = 0;
            for (int i = 1; i <= 16; i++)
            {
                var action = DrawGuided(learner);
                if (action.Trial) trials++; else controls++;
                Check(learner.Observe(action, action.Trial ? trialMs : 3500, false, true, action.Trial ? loss : .1),
                    "independent comparison result lost");
                Check(!learner.Observe(action, 1, false, true, 0), "settled result reused");
                learner = CombatEvolution.Restore(learner.Save());
                if (i < 16) Check(learner.Promotions == 0 && learner.Rollbacks == 0, "premature comparison");
                else Check(!action.Trial && trials == 8 && controls == 8 && learner.Promotions == promote &&
                    learner.StableContexts == promote && learner.Rollbacks == reject,
                    "wrong evaluation when the eighth control completed the comparison");
            }
        }
    }

    internal static Task RunAsync()
    {
        GuardsAndFeedback();
        TrialAndHoldout();
        RiskAndRegression();
        IndependentEvaluation();
        PersistenceAndBounds();
        WideContexts();
        UpgradeOldState();
        SparseSequenceComparisons();
        return Task.CompletedTask;
    }

    private static void SparseSequenceComparisons()
    {
        var policy=new CombatEvolution(931);
        const string group="skills-A-m1.13.n3.p3.h2.m2.e1.s1757";
        EvolutionChoice Decide(string id,bool guide=true) =>
            policy.Choose("sequence",id,"1757",["1757","6760"],true,true,discover:guide);
        int attempted=0, held=0;
        for(int i=0;i<1000 && policy.Promotions==0;i++)
        {
            // One promising continuation and many related rare contexts.
            var action=i%3==1 ? Decide(group) : Decide("skills-A-m1.13.n3.p2.h"+(i%35)+".m2.e1.s1757",false);
            if(action.Trial) attempted++;
            Check(attempted*10<=i+1,"shared exploration must still earn nine observations per trial");
            if(action.Guided)
            {
                Check(action.Context==group && action.Probability==.5 && action.SharedCredits==9,
                    "reused a shared credit as comparative evidence");
                if(!action.Trial) held++;
            }
            policy.Observe(action,action.Trial?380:2200,false,true,.1);
            policy=CombatEvolution.Restore(policy.Save());
            Check(!policy.LoadFailed,"discovery state must reload");
        }
        Check(policy.Promotions==1 && attempted>=8 && held>=8,"no independent randomized evidence for promotion");
        foreach(var other in new[]{group.Replace("m1.","m2."),group.Replace("A-","B-"),group.Replace(".13.",".14.")})
            Check(Decide(other) is {Guided:false, SharedCredits:0, BaselineCount:0,Selected:"1757"},
                "scope crossed gear, map, or level");
        var deployment=Decide(group);
        for(int i=0;i<50 && deployment.Holdout;i++)
        {
            policy.Observe(deployment,2200,false,true,.1);
            deployment=Decide(group);
        }
        Check(deployment is {Reason:"stable",Selected:"6760",Guided:false},"missing promoted continuation");
        policy.Observe(deployment,0,true,false);
        var stopped=CombatEvolution.Restore(policy.Save());
        Check(stopped is {StableContexts:0,Rollbacks:1,LoadFailed:false} &&
            !stopped.ReadyToExplore("skills-A-m1.13","1757","6760"),"adverse trial escaped to another context");
    }

    private static void IndependentEvaluation()
    {
        var learner = new CombatEvolution(1);
        int tested = 0;
        for (int i = 0; i < 1000; ++i)
        {
            var c = Chase(learner);
            if (c.Trial) tested++;
            Check(tested * 10 <= i + 1, "exploration burst exceeded the per-context budget");
            learner.Observe(c, c.Selected == "throw" ? 200 : 1400, false, true,
                c.Selected == "throw" ? .35 : .05);
        }
        Check(learner.Promotions == 0 && learner.Rollbacks == 1,
            "extra damage taken cannot be offset by a faster kill");

        var failures = Promoted();
        for (int i = 0; i < 50 && failures.Rollbacks == 0; ++i)
        {
            var action = Chase(failures);
            failures.Observe(action, 1000, false, false, actionFailed: action.Selected == "throw");
        }
        Check(failures.Rollbacks == 1 && failures.StableContexts == 0, "ignored repeated ineffective actions");

        var copy = new CombatEvolution(982);
        for (int i = 0; i < 160; ++i)
        {
            var c = Chase(copy);
            copy.Observe(c, c.Selected == "throw" ? 200 : 1600, false, true);
        }
        var resume = CombatEvolution.Restore(copy.Save());
        for (int i = 0; i < 200; ++i)
        {
            var c = Chase(copy);
            var r = Chase(resume);
            Check(r.Selected == c.Selected && r.Probability == c.Probability && r.ExpectedMs == c.ExpectedMs,
                "restart changed the offer, assignment or estimate");
            double cost = c.Selected == "throw" ? 275 : 1500;
            copy.Observe(c, cost, false, true);
            resume.Observe(r, cost, false, true);
        }
        Check(resume.Save().SequenceEqual(copy.Save()), "continuous and resumed learning diverged");
    }

    private static void WideContexts()
    {
        var learner = new CombatEvolution(1251);
        string[] actions = ["chase", "throw", "approach", "pause", "turn", "hold", "follow", "stay"];
        for (var i = 0; i < 10000; i++)
        {
            var c = learner.Choose("pursuit", $"role13-{i % 256}-family", "chase", actions, true, true);
            Check(c.Estimates.Length == 8 && c.Estimates[0].Action == "chase", "missing action estimates");
            learner.Observe(c, 400 + i % 16, false, true);
        }
        var payload = learner.Save();
        Check(payload.Length < 32 * 1024, "sparse profile would push JSON envelope into large object heap");
        var restored = CombatEvolution.Restore(payload);
        Check(restored is { Contexts: 256, Samples: 10000, LoadFailed: false } &&
            restored.Save().SequenceEqual(payload), "large profile round trip");
        Check(CombatEvolution.Restore(payload[..^10]).LoadFailed, "truncated profile accepted");
        Check(CombatEvolution.Restore([.. payload, 0]).LoadFailed, "trailing compressed bytes accepted");
        var corrupt = (byte[])payload.Clone();
        corrupt[corrupt.Length / 2] ^= 127;
        Check(CombatEvolution.Restore(corrupt).LoadFailed, "corrupt compressed profile accepted");
        foreach (var declared in new[] { -1, 0, 1024 * 1024 + 1, int.MaxValue })
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(1), declared);
            Check(CombatEvolution.Restore(corrupt).LoadFailed, "unbounded decompression size");
        }
        Check(CombatEvolution.Restore(new byte[1024 * 1024 + 1]).LoadFailed, "oversize policy accepted");
        Check(learner.Choose("pursuit", new string('x', 257), "chase", actions, true, true).Selected == "chase" &&
            learner.Choose("pursuit", "A", "chase", [.. actions, "ninth"], true, true).Selected == "chase",
            "unbounded feature or candidate fan-out");
    }

    private static void UpgradeOldState()
    {
        // Fixed-width v1 aggregate from a previous build, with no account or device data.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("combat-policy-v1");
        writer.Write(1234u);
        writer.Write(false);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write(2L);
        writer.Write(0L);
        writer.Write(0L);
        writer.Write(1);
        writer.Write(string.Join('\u001f', "pursuit", "low:far", "chase", "throw"));
        writer.Write(0);
        writer.Write(2L);
        writer.Write(0);
        writer.Write(0);
        for (var arm = 0; arm < 2; ++arm)
        {
            for (var stat = 0; stat < 4; ++stat)
            {
                var used = arm == 0 && stat == 0;
                writer.Write(used ? 2 : 0);
                writer.Write(used ? 300d : 0);
                writer.Write(0d);
            }
            writer.Write(0);
            writer.Write(0);
            writer.Write(false);
        }
        writer.Write(System.Security.Cryptography.SHA256.HashData(stream.ToArray()));
        var upgraded = CombatEvolution.Restore(stream.ToArray());
        Check(!upgraded.LoadFailed && upgraded.Samples == 2 && Chase(upgraded).BaselineMs == 300 &&
            CombatEvolution.Restore(upgraded.Save()).Samples == 2, "failed to upgrade fixed-width policy");
    }

    private static EvolutionChoice Chase(CombatEvolution learner, Guid id = default,
        bool adaptive = true, bool safe = true, double confidence = 1) =>
        learner.Choose("pursuit", "low:far", "chase", ["chase", "throw"], adaptive, safe, confidence, id);

    private static void GuardsAndFeedback()
    {
        var learner = new CombatEvolution(582);
        for (var i = 0; i < 150; ++i)
        {
            var decision = Chase(learner, adaptive: false);
            Check(decision is { Selected: "chase", Trial: false, Probability: 1 }, "shadow changed a decision");
            learner.Observe(decision, 1200, false, true);
        }
        Check(learner.Samples == 150 && learner.Promotions == 0 && learner.Trials == 0, "one-arm observations promoted");
        var battle = Guid.NewGuid();
        var first = Chase(learner, battle);
        var repeat = learner.Choose("pursuit", "low:far", "chase", ["throw", "chase"], true, true, battleId: battle);
        Check(first.Selected == repeat.Selected && first.Probability == repeat.Probability, "rerolled a trial within one fight");
        learner.Observe(first, 500, false, true);
        learner.Observe(repeat, 500, false, true);
        learner.Observe(Chase(learner, battle), 500, false, true);
        Check(learner.Samples == 151, "a repeated frame inflated the independent battle count");
        foreach (var ms in new[] { 0, -1, double.NaN, double.PositiveInfinity, 4_000_000 })
            learner.Observe(Chase(learner), ms, false, true);
        learner.Observe(Chase(learner), 300, false, false);
        learner.Observe(Chase(new CombatEvolution()), 300, false, true);
        Check(learner.Samples == 151, "invalid feedback or cross-profile update");
        for (var i = 0; i < 50; ++i)
        {
            Check(Chase(learner, safe: false).Selected == "chase", "unsafe trial");
            Check(Chase(learner, confidence: .4).Selected == "chase", "uncertain trial");
            Check(Chase(learner, confidence: double.NaN).Selected == "chase", "NaN bypass");
            Check(learner.Choose("pursuit", "low:far", "chase", ["chase"], true, true).Selected == "chase", "illegal candidate");
        }
    }

    private static CombatEvolution Promoted()
    {
        var learner = new CombatEvolution(12345);
        for (int i = 0; i < 500 && learner.Promotions == 0; ++i)
        {
            var c = Chase(learner);
            if (i < 8) Check(!c.Trial, "no exploratory action before warmup");
            if (c.Trial) Check(c.Selected == "throw" && c.Probability is > 0 and <= .1, "trial probability");
            else Check(c.Selected == "chase" && c.Probability is >= .89 and <= 1, "control probability");
            learner.Observe(c, c.Selected == "throw" ? 240 : 1500, false, true);
        }
        Check(learner.Promotions == 1 && learner.Trials >= 8 && learner.StableContexts == 1,
            "matched improvement did not replace incumbent");
        return learner;
    }

    private static void TrialAndHoldout()
    {
        var learner = Promoted();
        var shadow = Chase(learner, adaptive: false);
        Check(shadow is { Selected: "chase", Suggested: "throw", ExpectedMs: < 500, BaselineMs: > 1200 },
            "shadow should publish predictions but follow configuration");
        int controls = 0, deployed = 0;
        for (var i = 0; i < 100; i++)
        {
            var c = Chase(learner);
            Check(!c.Trial && c.Probability is > 0 and < 1, "stable selection missing probability");
            if (c.Selected == "throw") deployed++; else controls++;
            learner.Observe(c, c.Selected == "throw" ? 240 : 1500, false, true);
        }
        Check(controls > 0 && deployed > controls && learner.Rollbacks == 0, "missing fixed-rule holdout");
        foreach (var stage in new[] { "opening", "melee", "approach", "target", "wait" })
            Check(learner.Choose(stage, "low:far", "chase", ["throw", "chase"], true, true).Selected == "chase",
                "policy spilled into a different decision stage");
        Check(learner.Choose("pursuit", "other", "chase", ["throw", "chase"], true, true).Selected == "chase",
            "policy spilled into a different context");
        Check(learner.Choose("pursuit", "low:far", "chase", ["chase"], true, true).Selected == "chase",
            "missing skill must not be selected");
        learner.Frozen = true;
        var before = learner.Samples;
        learner.Observe(Chase(learner), 10, false, true);
        Check(learner.Samples == before && !Chase(learner).Trial, "frozen learning still changes");
    }

    private static void RiskAndRegression()
    {
        var learner = Promoted();
        for (int i = 0; i < 100 && learner.Rollbacks == 0; ++i)
        {
            var c = Chase(learner);
            learner.Observe(c, 0, c.Selected == "throw", false);
        }
        Check(learner.Adverse == 1 && learner.Rollbacks == 1 && learner.StableContexts == 0, "danger must disable deployment immediately");
        var restored = CombatEvolution.Restore(learner.Save());
        for (var i = 0; i < 250; i++)
        {
            var c = Chase(restored);
            Check(c.Selected == "chase", "quarantined policy leaked into new session");
            restored.Observe(c, 1600, false, true);
        }
        var slower = Promoted();
        for (var i = 0; i < 40; i++)
        {
            var c = Chase(slower);
            slower.Observe(c, c.Selected == "throw" ? 5500 : 1500, false, true);
        }
        Check(slower.Rollbacks == 1 && slower.StableContexts == 0, "sustained performance loss");
        var tied = new CombatEvolution(713);
        for (int i = 0; i < 500; ++i)
            tied.Observe(Chase(tied), 620 + (i % 4) * 20, false, true);
        Check(tied.Promotions == 0 && tied.Trials > 0, "statistically weak difference promoted");
    }

    private static void PersistenceAndBounds()
    {
        var trained = Promoted();
        var copy = CombatEvolution.Restore(trained.Save());
        Check(copy.Samples == trained.Samples && copy.Revision == trained.Revision && copy.StableContexts == 1,
            "restart lost accepted policy");
        copy.Rollback();
        Check(copy.StableContexts == 0 && trained.StableContexts == 1, "rollback or profile isolation failed");
        var bytes = trained.Save();
        bytes[bytes.Length / 2] ^= 7;
        Check(CombatEvolution.Restore(bytes).LoadFailed && CombatEvolution.Restore(bytes[..5]).Samples == 0,
            "bad state restored");
        Check(!CombatEvolution.Restore(null).LoadFailed, "fresh profile is not a corrupt save");
        for (int i = 0; i < 10000; ++i)
        {
            var c = copy.Choose("opening", $"mob{i}", "throw", ["throw", "approach"], true, true);
            copy.Observe(c, 900, false, true);
        }
        Check(copy.Contexts <= 512 && !CombatEvolution.Restore(copy.Save()).LoadFailed,
            "context cache exceeded budget or no longer reloads");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
