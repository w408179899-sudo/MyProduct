using System.Text.Json;
using Wow.Core.Hunting;

internal static class SequenceFit
{
    internal static bool Accepts(Sample s) =>
        (s.TimingStep is not null || s.Confirmed) && s.Spell is (1752 or 1757 or 2098 or 6760 or 2764) &&
        s.Ms is > 0 and <= 600000 && s.State.Health > 0 && s.State.Health <= s.State.MaximumHealth &&
        s.State.MaximumHealth <= 1000000 && s.State.Points is >= 0 and <= 5 && s.State.Energy is >= 0 and <= 1000;

    // Never bridge missed, unconfirmed, filtered, or duplicate input.
    private static CombatStep[] Translate(Battle battle)
    {
        var result=new List<CombatStep>();
        foreach(var s in battle.Actions)
        {
            int at=(int)(600000-s.Ms);
            if(s.Gap && result.Count>0) result.Add(result[^1] with {Feedback="interrupted"});
            if (s.TimingStep is { } terminal)
            {
                // Rebase only the timestamp. Keep kill_pending and the original receipt,
                // so the shared learner cannot use this spell as a confirmed continuation.
                result.Add(terminal with { OffsetMs = at });
                continue;
            }
            var state=s.State;
            result.Add(new(at,s.Tick,state.Health,state.MaximumHealth,state.Energy,state.Points,
                0,0,0,0,s.Spell,"archive","confirmed"));
        }
        return result.ToArray();
    }

    internal static int Export(Battle[] ordered,int cut,string output)
    {
        var model=new CombatSequenceModel();
        foreach(var b in ordered.Take(cut)) model.Learn("seed",Translate(b),600000);
        double error=0, timingError=0;
        int observed=0, predicted=0,history=0;
        int timingObserved=0, timingPredicted=0;
        foreach(var b in ordered.Skip(cut))
        {
            var steps=Translate(b);
            for(int i=0;i<steps.Length;i++)
            {
                var s=steps[i];
                bool timing=CombatSequenceModel.TimingOnly(steps,i,600000);
                if(!timing && (s.Feedback!="confirmed" || !CombatSequenceModel.Fresh(steps,i))) continue;
                if(timing) timingObserved++;
                else observed++;
                var forecast=model.Rank("seed",CombatSequenceModel.Prefix(steps,i),s.Health,s.MaxHealth,
                    s.Energy,s.Points,[s.SpellId])[0];
                if(forecast.ExpectedMs is not {} ms) continue;
                var absoluteError=Math.Abs(ms-Math.Min(CombatSequenceModel.Horizon,600000-s.OffsetMs));
                if(timing)
                {
                    timingPredicted++;
                    timingError+=absoluteError;
                    continue;
                }
                if(forecast.MatchedDepth>0) history++;
                predicted++;
                error+=absoluteError;
            }
        }
        static string Mae(double total, int count) => count > 0 ? $"{total/count:F1}ms" : "unavailable";
        Console.WriteLine($"Frozen chronological validation train={cut}, test={ordered.Length-cut}, " +
            $"coverage={predicted}/{observed}, prefix={history}, MAE={Mae(error, predicted)}");
        Console.WriteLine($"Terminal timingCoverage={timingPredicted}/{timingObserved}, MAE={Mae(timingError, timingPredicted)}");
        foreach(var b in ordered.Skip(cut)) model.Learn("seed",Translate(b),600000);
        if(model.Samples<2) return 1;
        var data=JsonSerializer.SerializeToUtf8Bytes(model);
        CombatSequenceModel.Read(data);
        var temp=output+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllBytes(temp,data);
            File.Move(temp,output,true);
        }
        finally { File.Delete(temp); }
        Console.WriteLine($"Fit {model.Version} encounters={ordered.Length} samples={model.Samples} " +
            $"patterns={model.Patterns} bytes={data.Length} timingOnly={model.TimingSamples}");
        return 0;
    }
}
