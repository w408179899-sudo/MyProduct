using System.Text.Json;
using Wow.Core.Hunting;

internal static class SequenceFit
{
    internal static bool Accepts(Sample s) =>
        (s.TimingStep is not null || s.Confirmed) && s.Spell > 0 &&
        (s.Spell == s.State.Builder || s.Spell == s.State.Finisher || s.Spell is 2764 or 14251 ||
         s.State is { Builder:0, Finisher:0 } && s.Spell is 1752 or 1757 or 2098 or 6760) &&
        s.Ms is > 0 and <= 600000 && s.State.Health > 0 && s.State.Health <= s.State.MaximumHealth &&
        s.State.MaximumHealth <= 1000000 && s.State.Points is >= 0 and <= 5 && s.State.Energy is >= 0 and <= 1000;

    // Never bridge missed, unconfirmed, filtered, or duplicate input.
    internal static CombatStep[] Translate(Battle battle,List<int>? positions=null)
    {
        var result=new List<CombatStep>();
        foreach(var s in battle.Actions)
        {
            int at=(int)(600000-s.Ms);
            if(s.Gap && result.Count>0) result.Add(result[^1] with {Feedback="interrupted"});
            positions?.Add(result.Count);
            if (s.TimingStep is { } terminal)
            {
                // Rebase only the timestamp. Keep kill_pending and the original receipt,
                // so the shared learner cannot use this spell as a confirmed continuation.
                result.Add(terminal with { OffsetMs = at });
                continue;
            }
            var state=s.State;
            result.Add(new(at,s.Tick,state.Health,state.MaximumHealth,state.Energy,state.Points,
                state.Builder,state.Finisher,0,0,s.Spell,"archive","confirmed"));
        }
        return result.ToArray();
    }

    internal static int Export(Battle[] ordered,int cut,string output,string? index=null)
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
                    s.Energy,s.Points,[s.TrainingSpell])[0];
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
        if (index!=null)
        {
            if (new FileInfo(output).Length!=data.Length || !File.ReadAllBytes(output).AsSpan().SequenceEqual(data))
                throw new InvalidDataException("The supplied inputs do not reproduce this model.");
            var entries=new List<object>();
            long timingCount=0;
            for (int b=0;b<ordered.Length;b++)
            {
                var battle=ordered[b];
                var positions=new List<int>();
                var steps=Translate(battle,positions);
                for (int j=0;j<positions.Count;j++)
                {
                    int i=positions[j];
                    var s=battle.Actions[j];
                    bool timing=CombatSequenceModel.TimingOnly(steps,i,600000);
                    if (!CombatSequenceModel.Fresh(steps,i) || (!timing && steps[i].Feedback!="confirmed")) continue;
                    if (timing) timingCount++;
                    entries.Add(new {Battle=Guid.Parse(battle.Id),Step=s.OriginalStep,OffsetMs=s.OriginalOffset,
                        s.Spell,Timing=timing,Holdout=b>=cut,Depth=CombatSequenceModel.Prefix(steps,i).Length});
                }
            }
            if (entries.Count!=model.Samples || timingCount!=model.TimingSamples)
                throw new InvalidDataException("Incomplete sequence audit.");
            var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
            var part=index+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using (var file=new FileStream(part,FileMode.CreateNew))
                    JsonSerializer.Serialize(file,new {Format="private-sequence-v1",Sha256=hash,Rows=entries});
                File.Move(part,index);
            }
            finally { File.Delete(part); }
            Console.WriteLine($"Reproduced {hash} samples={entries.Count} timingOnly={timingCount}");
            return 0;
        }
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
