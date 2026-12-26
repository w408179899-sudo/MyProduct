using System.Text.Json;
using Wow.Core.Hunting;
using Wow.Core.Skills;

internal static class ModelComparison
{
    // Evaluate both frozen predictors on identical later actions. Never trade
    // coverage for a lower reported error or fit on the held-out battles.
    internal static int Upgrade(Battle[] history,bool combo,string current,string output)
    {
        int cut=history.Length*4/5;
        while(cut>0 && history[cut-1].End==history[cut].End) cut--;
        var linear=new RogueLearningModel();
        var seed=new CombatSequenceModel();
        foreach(var b in history.Take(cut))
            if(combo) seed.Learn("seed",SequenceFit.Translate(b),600000);
            else foreach(var s in b.Actions) linear.Observe(s.State,s.Spell,s.Ms);
        using var stream=File.OpenRead(current);
        var incumbent=combo?null:RogueLearningModel.Read(stream);
        var prior=combo?CombatSequenceModel.Read(File.ReadAllBytes(current)):null;
        int matched=0,oldCount=0,newCount=0;
        double before=0,after=0;
        void Score(double? old,double? next,long actual)
        {
            if(old>0) oldCount++;
            if(next>0) newCount++;
            if(old is >0 && next is >0)
            {
                matched++;
                before+=Math.Abs(old.Value-actual);
                after+=Math.Abs(next.Value-actual);
            }
        }
        foreach(var b in history.Skip(cut))
        {
            if (!combo)
            {
                foreach(var s in b.Actions)
                {
                    double? Predict(RogueLearningModel m)
                    {
                        var p=m.Predict(s.State);
                        return s.Spell==s.State.Builder?p.BuildMs:p.FinishMs;
                    }
                    Score(Predict(incumbent!),Predict(linear),Math.Min(s.Ms,RogueLearningModel.CapMs));
                }
                continue;
            }
            var steps=SequenceFit.Translate(b);
            for(int i=0;i<steps.Length;i++)
            {
                var s=steps[i];
                if(s.Feedback!="confirmed" || !CombatSequenceModel.Fresh(steps,i)) continue;
                double? Predict(CombatSequenceModel m)=>m.Rank("seed",CombatSequenceModel.Prefix(steps,i),
                    s.Health,s.MaxHealth,s.Energy,s.Points,[s.TrainingSpell])[0].ExpectedMs;
                Score(Predict(prior!),Predict(seed),Math.Min(CombatSequenceModel.Horizon,600000-s.OffsetMs));
            }
        }
        var improved=cut>=20 && history.Length-cut>=5 && matched>=30 && newCount>=oldCount && after<before*.99;
        Console.WriteLine(JsonSerializer.Serialize(new {Train=cut,Validation=history.Length-cut,
            Matched=matched,OldCoverage=oldCount,NewCoverage=newCount,OldMae=before/Math.Max(1,matched),
            NewMae=after/Math.Max(1,matched),Improved=improved}));
        if(!improved) return 3;
        using var bytes=new MemoryStream();
        if(combo)
        {
            JsonSerializer.Serialize(bytes,seed);
            CombatSequenceModel.Read(bytes.ToArray());
        }
        else
        {
            linear.Save(bytes);
            bytes.Position=0;
            if(RogueLearningModel.Read(bytes).Samples!=linear.Samples) throw new InvalidDataException();
        }
        using var file=new FileStream(output,FileMode.CreateNew,FileAccess.Write);
        file.Write(bytes.ToArray());
        return 0;
    }
}
