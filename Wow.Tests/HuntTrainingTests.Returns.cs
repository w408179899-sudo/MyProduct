using System.Text.Json;
using Wow.Core.Hunting;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifyReturns(string root,HuntTrainingFrame seed,string file,Action<HuntTrainingFrame[]> write)
    {
        var db=Path.Combine(root,"return.db");
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,seed.ShadowModel);
        var origin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.51.1226");
        HuntTrainingFrame[] Trial(string kind,HuntLossModel? model=null)
        {
            var id=Guid.NewGuid();
            var trip=Guid.NewGuid();
            bool detour=kind!="clear";
            var decision=new HuntReturnDecision(trip,1,detour?"detour":"clear",detour?1:0,0,0,detour?220:150,150);
            var prediction=new ReturnForecast(7,0,0,0,0,0,1000000,1000).Score(1,decision,model);
            decision=decision with {Forecast=prediction};
            int seconds=detour?50:30;
            var result=new HuntReturnResult(trip,seconds*1000+1000,1,0,detour?1:0,0,false);
            var samples=Enumerable.Range(0,seconds/5+1).Select(i=>seed with {
                Run=id,Seq=i+1,Publication=i+1,At=1000000+i*5000,Map=1,Life="Alive",
                Phase=i==2?"Fight":i==3?"Care":"MaintenanceReturn",Combat=i==2,Origin=origin,
                ReturnPath=i==0?decision:null,ReturnResult=i==seconds/5?result:null,
                Policy=policy with {ReturnModel=model?.Revision}
            }).ToArray();
            if (kind=="clock") samples[^1]=samples[^1] with {ReturnResult=result with {ElapsedMs=99000}};
            if (kind=="taxi") samples[^1]=samples[^1] with {ReturnResult=result with {Taxi=true}};
            if (kind=="life") samples[3]=samples[3] with {Life="Dead"};
            if (kind=="missingPlan") samples[^1]=samples[^1] with {ReturnResult=result with {Plans=2}};
            if (kind=="incomplete") samples[^1]=samples[^1] with {ReturnResult=null};
            if (kind=="gap") samples[4]=samples[4] with {Seq=5,Map=2};
            return samples;
        }
        foreach (var source in new[]{"RA","RB"})
        {
            origin=origin with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
            write(Enumerable.Range(0,24).SelectMany(_=>Trial("clear").Concat(Trial("detour"))).ToArray());
            HuntDataset.Import(db,source,file);
        }
        var summary=HuntDataset.Returns(db).Where(r=>r.Field.Source=="RA").ToArray();
        Check(summary.Length==2 && summary.Single(r=>r.Reason=="detour") is
            {Trips:24,Delayed:24,Seconds:50,ExtraVsClearSeconds:20,CombatSeconds:5,RecoverySeconds:5},
            "compare same route and role "+JsonSerializer.Serialize(summary));
        var train=HuntDataset.Train(db,"RB",ReturnForecast.Family,requireVariation:true);
        var model=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(train)),ReturnForecast.Family);
        Check(model is {Train:48,Validation:48,Buckets.Count:2},"return shadow model");
        await HuntTests.MaintenanceReturnIgnoresDangerAsync("low",model);
        HuntTrainingFrame[] Pair(bool alternative,HuntLossModel? predictor=null,bool group=false)
        {
            var samples=Trial(alternative?"clear":"detour",predictor);
            var trip=Guid.NewGuid();
            while (ReturnChoice.Assigned(trip)!=alternative) trip=Guid.NewGuid();
            var basis=samples[0].ReturnPath!.Forecast!;
            var pair=new ReturnChoice(group?8:10,0,0,new(220,-1),new(225,1),true,alternative,.5)
                {Cluster=group?new([new(8,0,0,2,200),new(10,0,0,2,200)]):null};
            pair=pair.Score(1,basis,150,predictor);
            var plan=new HuntReturnDecision(trip,1,"detour",group?2:1,0,0,pair.Selected.Distance,150){Choice=pair};
            samples[0]=samples[0] with {ReturnPath=plan with {Forecast=basis.Score(1,plan,predictor)}};
            samples[^1]=samples[^1] with {ReturnResult=samples[^1].ReturnResult! with {Trip=trip,Detours=1}};
            return samples.Select(f=>f with {Mode="Adaptive",Policy=f.Policy! with {ReturnTrial=true}}).ToArray();
        }
        foreach (var source in new[]{"PA","PB"})
        {
            origin=origin with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
            write(Enumerable.Range(0,24).SelectMany(_=>Pair(true).Concat(Pair(false))).ToArray());
            HuntDataset.Import(db+".pairs",source,file);
        }
        var pairs=HuntDataset.ReturnChoices(db+".pairs").ToArray();
        Check(pairs.Length==2 && pairs.All(row=>row is {ObservedSecondsSaved:20,Standard.Delayed:24,
            Alternative.Completed:24,Alternative.Delayed:0}),"paired return estimates");
        var trained=HuntDataset.Train(db+".pairs","PB",ReturnForecast.Family,requireVariation:true);
        var predictor=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(trained)),ReturnForecast.Family)!;
        Check(predictor is {Train:48,Validation:48,Buckets.Count:2},"only chosen direction contributes");
        try {HuntDataset.VerifyReturnChoices(db+".pairs",predictor,"PB","absent");throw new Exception("missing trial arm");}
        catch(InvalidDataException){}
        origin=origin with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
        write(Enumerable.Range(0,24).SelectMany(_=>Pair(true).Concat(Pair(false))).ToArray());
        HuntDataset.Import(db+".pairs","PH",file);
        HuntDataset.VerifyReturnChoices(db+".pairs",predictor,"PB","PH");
        // With enough samples but worse results on the alternative, deployment must still fail.
        var degraded=Enumerable.Range(0,24).SelectMany(_=>
        {
            var rows=Pair(true);
            var extended=Pair(false);
            extended[0]=rows[0] with {Run=extended[0].Run};
            extended[^1]=extended[^1] with {ReturnResult=extended[^1].ReturnResult! with {
                Trip=rows[0].ReturnPath!.Trip}};
            return extended.Concat(Pair(false));
        }).ToArray();
        origin=origin with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
        write(degraded.Select(f=>f with {Origin=origin}).ToArray());
        HuntDataset.Import(db+".pairs","PX",file);
        try {HuntDataset.VerifyReturnChoices(db+".pairs",predictor,"PB","PX");
            throw new Exception("no observed improvement");}
        catch(InvalidDataException e) when(e.Message.Contains("independent evidence")){}
        var observed=Pair(true,predictor);
        write(observed);
        HuntDataset.Import(db+".observed","PC",file);
        Check(HuntDataset.ReviewShadow(db+".observed",predictor).Single(x=>x.Phase=="*") is {Labelled:1,Losses:0},
            "return alternative result");
        var chosen=observed[0].ReturnPath!;
        var options=chosen.Choice!;
        foreach(var invalid in new[]{options with {Probability=1},options with {Applied=false},
            options with {Alternative=options.Alternative with {Side=-1}},options with {Trial=false}})
        {
            try {(observed[0] with {ReturnPath=chosen with {Choice=invalid}}).Validate();
                throw new Exception("invalid assignment accepted");}
            catch(InvalidDataException){}
        }
        observed[0]=observed[0] with {ReturnPath=chosen with {Choice=options with {
            Standard=options.Standard with {Risk=.01}}}};
        write(observed);
        HuntDataset.Import(db+".corrupt","PD",file);
        try {HuntDataset.ReviewShadow(db+".corrupt",predictor);throw new Exception("altered unchosen risk");}
        catch(InvalidDataException){}
        foreach (var owner in new[]{"GA","GB","GC"})
        {
            origin=origin with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
            write(Enumerable.Range(0,24).SelectMany(_=>Pair(true,group:true).Concat(Pair(false,group:true))).ToArray());
            HuntDataset.Import(db+".groups",owner,file);
        }
        var learned=HuntDataset.Train(db+".groups","GB",ReturnForecast.Family,"GC",requireVariation:true);
        var groups=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(learned)),ReturnForecast.Family)!;
        HuntDataset.VerifyReturnChoices(db+".groups",groups,"GB","GC");
        var groupStart=Pair(true,groups,true)[0];
        var groupPlan=groupStart.ReturnPath!;
        var groupChoice=groupPlan.Choice!;
        Check(groupChoice.Suggested && Pair(true,predictor,true)[0].ReturnPath!.Forecast!.Support==0 &&
            Pair(true,groups)[0].ReturnPath!.Forecast!.Support==0,"group and single must not share predictions");
        var members=groupChoice.Cluster!.Members;
        foreach (var malformed in new ReturnCluster?[]{null,new([]),new([members[1],members[0]]),
            new([members[0],members[1] with {Priority=3}]),new([members[0],members[1] with {RadiusTenths=0}])})
        {
            try {(groupStart with {ReturnPath=groupPlan with {Choice=groupChoice with {Cluster=malformed}}}).Validate();
                throw new Exception("invalid return cluster accepted");}
            catch(InvalidDataException){}
        }
        HuntTrainingFrame[] Hold(bool wait)
        {
            var samples=Pair(wait);
            var path=samples[0].ReturnPath!;
            var pair=path.Choice! with {Alternative=new(0,0)};
            samples[0]=samples[0] with {ReturnPath=path with {Choice=pair,Reason=wait?"hold":"detour",
                Distance=pair.Selected.Distance}};
            if (wait)
            {
                samples[1]=samples[1] with {ReturnPath=new(path.Trip,2,"clear",0,0,0,150,150)};
                samples[^1]=samples[^1] with {ReturnResult=samples[^1].ReturnResult! with {Held=true,HoldMs=2000,Detours=0,Plans=2}};
            }
            return samples.Select(f=>f with {Policy=f.Policy! with {CompareReturnWait=true}}).ToArray();
        }
        foreach (var owner in new[]{"WA","WB","WC"})
        {
            origin=origin with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
            write(Enumerable.Range(0,24).SelectMany(_=>Hold(true).Concat(Hold(false))).ToArray());
            HuntDataset.Import(db+".hold",owner,file);
        }
        var holdTraining=HuntDataset.Train(db+".hold","WB",ReturnForecast.Family,"WC",requireVariation:true);
        var holds=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(holdTraining)),ReturnForecast.Family)!;
        HuntDataset.VerifyReturnChoices(db+".hold",holds,"WB","WC");
        Check(HuntDataset.ReturnChoices(db+".hold").All(r=>r is {ObservedSecondsSaved:20,Alternative.Completed:24} &&
            r.Scene.StartsWith("hold2/")) && Pair(true,holds)[0].ReturnPath!.Forecast!.Support==0,"independent hold results");
        var interrupted=Hold(true);
        interrupted[^1]=interrupted[^1] with {ReturnResult=interrupted[^1].ReturnResult! with {HoldMs=1500}};
        write(interrupted);
        HuntDataset.Import(db+".interrupted","WI",file);
        Check(HuntDataset.Returns(db+".interrupted").Single().Status=="interruptedHold","early stop is not a successful wait");
        await HuntTests.VerifyReturnComparisonAsync(predictor,model!,groups,holds);
        var bad=new[]{"gap","clock","taxi","life","missingPlan","incomplete"};
        write(bad.SelectMany(s=>Trial(s)).ToArray());
        HuntDataset.Import(db+".bad","RC",file);
        var rejected=HuntDataset.Returns(db+".bad").ToArray();
        Check(rejected.Length==bad.Length && rejected.All(x=>bad.Contains(x.Status) && x.Seconds==null),"invalid return cases "+string.Join(',',rejected.Select(x=>x.Status)));
        var fresh=Trial("detour",model);
        write(fresh);
        HuntDataset.Import(db+".fresh","RD",file);
        Check(HuntDataset.ReviewShadow(db+".fresh",model!).Single(x=>x.Phase=="*") is {Labelled:1,Losses:1},
            "verify recorded return risk");
        var first=fresh[0].ReturnPath!;
        fresh[0]=fresh[0] with {ReturnPath=first with {Forecast=first.Forecast! with {Risk=.01}}};
        write(fresh);
        HuntDataset.Import(db+".forged","RE",file);
        try {HuntDataset.ReviewShadow(db+".forged",model!);throw new Exception("forged return risk");}
        catch (InvalidDataException){}
    }
}
