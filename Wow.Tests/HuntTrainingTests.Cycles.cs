using Wow.Application.Hunting;
using Wow.Core.Hunting;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static void VerifyCycles(string root,HuntTrainingFrame seed,string file,Action<HuntTrainingFrame[]> write,HuntWorld world)
    {
        var option=new TargetOption(0,false,false,0,0,0,6,3,true);
        var slow=option with {Walk=24,Distance=24};
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,seed.ShadowModel);
        var pick=new TargetChoice([option,slow],0,0,null,100,100,0,10000,1);
        HuntTrainingFrame[] Make(string kind)
        {
            var id=Guid.NewGuid();
            var kills=kind=="empty"?0:kind=="double"?2:1;
            var end=kind=="slow" || kind=="double"?7:6;
            return Enumerable.Range(0,end+1).Select(i=>seed with
            {
                Run=id,Seq=i+1,Publication=i+1,At=10000+5000*i,Policy=policy,Mode="Shadow",
                Phase=i==2?"Loot":i>=3?"Care":"Fight",Life=i==2 && kind=="death"?"Dead":"Alive",
                LastKill=i==0 || kills==0?0:Math.Min(kills,i),ConfirmedKills=Math.Min(kills,i),
                Choice=i==0?pick with {Options=kind=="slow"?[slow,option]:[option,slow]}:
                    i==end?pick with {Kills=kills,Started=10000+5000*i}:null
            }).ToArray();
        }
        var db=Path.Combine(root,"cycles.db");
        foreach(var alias in new[]{"train","validation","final"})
        {
            write(Enumerable.Range(0,24).SelectMany(_=>Make("slow").Concat(Make("fast"))).ToArray());
            HuntDataset.Import(db,alias,file);
        }
        var folder=Path.Combine(root,"cycles-private");
        var run=HuntDataset.TrainAll(db,"validation","final",folder);
        Check(run.Results.Single(r=>r.Model==CycleForecast.Family) is {Train:48,Validation:48,Unknown:96,Status:"candidate"},
            "trailing choices remain unknown");
        var trial=HuntDataset.Stage(folder,CycleForecast.Family,folder+"-trial");
        var model=HuntDataset.VerifyModel(db,"validation",Path.Combine(folder,CycleForecast.Family+".json"),"final");
        var session=world.Session;
        var frames=new List<HuntTrainingFrame>();
        var clock=new Clock();
        var recorder=new HuntTrainingRecorder(session.Player,seed.ClassId,"Shadow",frames.Add,
            ()=>new(HuntState.Fight,false,null,Owner:session,Choice:pick,ChoiceId:world.Target.Id),clock,
            policy:policy with {CycleModel=model.Revision},cycleModel:model);
        recorder.Observe(world,Guid.NewGuid(),1,false);
        var scores=frames.Single().CycleScores!;
        Check(trial.FinalTest==48 && scores.Length==2 && scores[0].Support==24 && scores[1].Risk>scores[0].Risk &&
            frames[0].Choice?.Selected==0,"costly full cycle score cannot change selection");
        var cases=Path.Combine(root,"cycle-cases.db");
        var gap=Make("fast").Where(f=>f.Seq!=3);
        var examples=Make("double").Concat(Make("empty")).Concat(Make("death")).Concat(gap)
            .Concat(Make("death").Take(3)).Select(f=>f with {Policy=policy with {CycleModel=model.Revision},
                CycleScores=f.Choice==null?null:CycleForecast.Score(f,model)}).ToArray();
        write(examples);
        HuntDataset.Import(cases,"test",file);
        var report=HuntDataset.CycleReport(cases).Single();
        Check(report is {Productive:1,Empty:1,InterruptedDeaths:1,Unknown:5,Complete:{Completed:3,Kills:3,
            Deaths:1,Ms:95000,LootMs:15000,RecoveryMs:50000}},"full cost, death, gap, zero and multiple kills");
        Check(HuntDataset.ReviewShadow(cases,model).Single(x=>x.Phase=="*").Labelled==4,"selected outcome only");
        examples[0].CycleScores![1]=new(24,.1);
        write(examples);
        HuntDataset.Import(cases+".bad","test",file);
        try { HuntDataset.ReviewShadow(cases+".bad",model); throw new Exception("wrong alternative prediction"); }
        catch (InvalidDataException) { }
    }
}
