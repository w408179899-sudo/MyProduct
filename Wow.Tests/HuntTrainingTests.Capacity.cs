using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static void VerifyCapacity(string root,HuntTrainingFrame seed,string file,Action<HuntTrainingFrame[]> write)
    {
        var db=Path.Combine(root,"joins.db");
        var a=new HuntUnit(1,111,14,0,true,true,1,0,0) { ThreatSide="player" };
        var b=a with { Token=2,Entry=222 };
        var c=a with { Token=3,Entry=333 };
        var pressure=new CombatPressure(2,0,0,0,0,1000,1,10) { Resources=new(null,0,null,0,0,0,0) };
        HuntTrainingFrame[] Example(int kind,string end)
        {
            var extra=c with { Level=kind>=2 ? 18 : 14,Rank=kind%2 };
            var before=seed with { Run=Guid.NewGuid(),Battle=Guid.NewGuid(),Seq=1,At=10000,Publication=1,Health=90,MaxHealth=100,
                Engaged=1,Intended=1,Target=1,SurveyComplete=true,SurveyAgeMs=0,Visible=3,Threats=2,
                Units=[a,b,extra with { Threat=false,ThreatSide=null }],Pressure=pressure };
            var join=before with { Seq=2,At=11000,Publication=2,Threats=3,Units=[a,b,extra],Pressure=null };
            var middle=join with { Seq=3,At=13000,Publication=3 };
            var final=join with { Seq=4,At=15000,Publication=4 };
            return end switch
            {
                "death"=>[before,join,middle with { Life="Dead",Health=0 }],
                "loss"=>[before,join,middle with { Health=75 }],
                "heal"=>[before,join with { Health=74 },middle with { Health=90 }],
                "gap"=>[before,join,final],
                "short"=>[before,join,middle with { Threats=2,Units=[a,b] },final],
                "more"=>[before,join,middle with { Visible=4,Threats=4,Units=[a,b,extra,c with {Token=4}] }],
                "replace"=>[before,join with {Units=[a,extra,c with {Token=4}]}],
                "changed"=>[before,join with { Intended=2,Nominated=2 }],
                "switch"=>[before,join,middle with { Run=Guid.NewGuid() }],
                "partial"=>[before,join,middle with { SurveyComplete=false }],
                "scale"=>[before,join,middle with {MaxHealth=101}],
                _=>[before,join,middle,final]
            };
        }

        var interrupted=Example(0,"death");
        interrupted[2]=interrupted[2] with {Retreat=new(Guid.NewGuid(),"died",1,1,1,1,0,500,60,0,false,null,null,0)
            {RouteTrialId=Guid.NewGuid()}};
        var timed=new HuntCapacity();
        Check(interrupted.Select(timed.Observe).Single(x=>x!=null) is
            {Failure:null,FinishFailure:null,Reason:"routeTrial"},"trial death is not a capacity or finish label");
        foreach (var end in new[]{"gap","short","more","switch","partial","scale","replace","changed"})
        {
            var test=new HuntCapacity();
            var result=Example(0,end).Select(test.Observe).SingleOrDefault(x=>x!=null);
            Check(result?.Failure==null && test.Finish()==null,"avoid false success "+end);
        }
        foreach (var alias in new[]{"A","B"})
        {
            var samples=new List<HuntTrainingFrame>();
            for (int i=0;i<25;i++)
            {
                samples.AddRange(Example(0,"stable"));
                samples.AddRange(Example(1,i%2==0 ? "death" : "loss"));
            }
            samples.AddRange(Example(2,"short"));
            samples.AddRange(Example(3,"more"));
            write(samples.ToArray());
            HuntDataset.Import(db,alias,file);
        }
        HuntTrainingFrame[] FinishExample(string end)
        {
            var data=Example(0,"stable");
            for (int i=0;i<data.Length;i++)
            {
                var f=data[i];
                data[i]=f with { TargetHealth=end=="slow"?30:10,TargetMaximum=100,
                    Threats=f.Threats-1,Visible=2,Units=f.Units!.Where(u=>u.Token!=2).ToArray(),
                    Pressure=i==0 ? pressure with {OnPlayer=1} : null };
                if (i==1 && end=="alreadyDead") data[i]=data[i] with {TargetHealth=0};
                if (i==1 && end=="scale") data[i]=data[i] with {TargetMaximum=200};
                if (i>=2 && end!="slow")
                    data[i]=data[i] with { ConfirmedKills=1,LastKill=end=="wrong"?3:1,TargetHealth=0,
                        Units=end=="missing"?[]:[c],Threats=end=="missing"?0:1,Visible=end=="missing"?0:1 };
            }
            if (end=="loss") data[3]=data[3] with { Health=60 };
            if (end=="death") data[3]=data[3] with { Health=0,Life="Dead" };
            if (end=="late") data[2]=data[2] with {ConfirmedKills=0,LastKill=0,Units=[a,c],Visible=2,Threats=2,TargetHealth=5};
            if (end=="late") data[3]=data[3] with {At=15400};
            return data;
        }
        foreach (var (end,expected) in new (string,bool?)[]{("ok",false),("slow",true),("late",true),("death",true),
            ("wrong",null),("missing",null),("loss",true),("alreadyDead",null),("scale",null)})
        {
            var monitor=new HuntCapacity();
            var item=FinishExample(end).Select(monitor.Observe).Single(x=>x!=null)!;
            Check(item.FinishFailure==expected,"separate finish outcome "+end);
        }
        var finishDb=Path.Combine(root,"finish.db");
        foreach (var alias in new[]{"A","B"})
        {
            write(Enumerable.Range(0,50).SelectMany(i=>FinishExample(i%2==0?"ok":"slow")).ToArray());
            HuntDataset.Import(finishDb,alias,file);
        }
        var trained=HuntDataset.Train(finishDb,"B",FinishForecast.Family,requireVariation:true);
        var predictor=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(trained)),FinishForecast.Family)!;
        var replay=FinishExample("ok").Concat(FinishExample("slow")).Select(f=>FinishForecast.Score(f,predictor)).ToArray();
        Check(replay[0].Finish is {Risk:<.25,Support:25} && replay[4].Finish is {Risk:>.75} &&
            replay[0].Finish!.Assessment(replay[0])=="capacityUnknown" &&
            replay[4].Finish!.Assessment(replay[4])=="finishRisk" &&
            !FinishForecast.Eligible(replay[0] with {TargetMaximum=null}) &&
            !FinishForecast.Eligible(replay[0] with {TargetHealth=41}) &&
            FinishForecast.Band(replay[0] with {TargetHealth=20})=="10-20","percent bands, legacy and capacity gate");
        write(replay);
        var validation=Path.Combine(root,"finish-review.db");
        HuntDataset.Import(validation,"C",file);
        Check(HuntDataset.ReviewShadow(validation,predictor).Single(x=>x.Phase=="*") is {Labelled:2,Losses:1} &&
            HuntDataset.FinishSummary(validation).Single(x=>x.Group.Outcome=="finished") is {Confirmed:1,KillDelayMs:2000},
            "replay pre-join prediction and original kill delay");
        try { (replay[0] with {TargetMaximum=9}).Pack(); throw new Exception("bad target maximum"); }
        catch (InvalidDataException) { }
        var chainsDb=Path.Combine(root,"chains.db");
        var chainPolicy=new HuntPolicy("Free","1234567812345678",null,null,null,false,false,false,false,false,false,null)
            { WaitForPull=true,ChainPull=true,CapacityModel="AABBCCDD00112233",FinishModel="0000000011111111" };
        HuntTrainingFrame[] Trial(string outcome)
        {
            var data=FinishExample("ok");
            var plan=new ChainTrace(Guid.NewGuid(),data[0].Battle!.Value,c.Entry,1,3,15,.1,.12,.13,"selecting",0,false,null,false);
            var input=plan with {Result="submitted",DurationMs=300,Sent=true,Acknowledged=false};
            var restored=input with {Result="restored",DurationMs=1100,CastObserved=true};
            data[0]=data[0] with {Chain=plan,Policy=chainPolicy,Mode="Adaptive"};
            data[1]=data[1] with {Chain=input,Policy=chainPolicy,Mode="Adaptive"};
            data[2]=data[2] with {Chain=restored,Policy=chainPolicy,Mode="Adaptive"};
            data[3]=data[3] with {Policy=chainPolicy,Mode="Adaptive"};
            if (outcome=="death") data[3]=data[3] with {Life="Dead",Health=0};
            if (outcome=="gap") return [data[0],data[1],data[3]];
            if (outcome=="extra") data[1]=data[1] with {Units=[a,b,c],Visible=3,Threats=3};
            if (outcome=="miss") return [data[0] with {Chain=plan with {Result="miss"}}];
            if (outcome=="unconfirmed") data[2]=data[2] with {Chain=restored with {CastObserved=false}};
            return data;
        }
        var outcomes=new[]{"observedFinish","death","gap","extra","notSubmitted","unconfirmed"};
        write(outcomes.SelectMany(o=>Trial(o=="notSubmitted"?"miss":o)).ToArray());
        HuntDataset.Import(chainsDb,"A",file);
        var trials=HuntDataset.Chains(chainsDb).ToArray();
        Check(trials.Length==6 && outcomes.All(o=>trials.Count(x=>x.Outcome==o)==1) &&
            trials.Single(x=>x.Outcome=="observedFinish") is {Sent:true,Acknowledged:false,CastObserved:true,
                Pursued:true,Overlap:true,OriginalKilled:true} && !HuntDataset.FinishSummary(chainsDb).Any(),
            "one report per trial, distinguish actual feedback, no intentional training as natural joins");
        var resultModel=HuntDataset.Train(db,"B",HuntCapacity.Family,requireVariation:true);
        var model=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(resultModel)),HuntCapacity.Family)!;
        Check(model is {Train:50,Validation:50,Unknown:4} && HuntDataset.CapacitySummary(db).Sum(x=>x.Cases)==104,
            "pre-join estimates use only natural additions with observed outcomes");
        var tracker=new HuntCapacity();
        var frames=new List<HuntTrainingFrame>();
        var run=Guid.NewGuid();
        foreach (var kind in new[]{0,0,0,0,0,1})
        {
            foreach (var f in Example(kind,kind==0?"stable":"heal"))
            {
                int seq=frames.Count+1;
                var predicted=tracker.Forecast(f with {Run=run,Seq=seq,Publication=seq,At=10000+seq*2000},model);
                frames.Add(predicted);
            }
        }
        var forecast=frames[20].Capacity!;
        Check(frames[0].Capacity!.OrdinaryAssessment(frames[0])=="localUnknown" &&
            forecast.OrdinaryAssessment(frames[20])=="consider" &&
            forecast.OrdinaryAssessment(frames[20] with {Health=70})=="pressure" &&
            forecast.OrdinaryAssessment(frames[20] with {Pressure=pressure with {
                Resources=new(null,1,100,0,1,0,0) }})=="support","role history and defensive resources");
        Check(forecast.Options is [{ Risk:<.25,Support:25,LocalCount:5,LocalFailures:0 },
            {Risk:>.75,Support:25,LocalCount:0},{Risk:null},{Risk:null}],
            "ordinary successes cannot authorize elite or unseen categories");
        Check(tracker.Forecast(Example(0,"stable")[0],model).Capacity!.Options[0].LocalCount==0,
            "role evidence does not survive run change");
        var repeated=new HuntCapacity();
        var sameBattle=Guid.NewGuid();
        foreach (var f in frames.Take(20))
            repeated.Forecast(f with {Battle=sameBattle},model);
        Check(repeated.Forecast(frames[20],model).Capacity!.Options[0].LocalCount==1,
            "repeated joins in one battle do not become five successes");
        var review=Path.Combine(root,"join-review.db");
        write(frames.ToArray());
        HuntDataset.Import(review,"C",file);
        Check(HuntDataset.ReviewShadow(review,model).Single(r=>r.Phase=="*") is {Labelled:6,Losses:1},
            "natural join review uses pre-join forecast including early drop");
        var clock=new Clock();
        var session=new SkillGameSession(1,2,3,Guid.NewGuid(),4);
        var enemy=Guid.NewGuid();
        var world=new HuntWorld(session,new(4,new(0,0,0),clock.GetUtcNow()),HuntLife.Alive,
            new(enemy,80,true,false,Level:14,Defending:true){MaximumHealth=400},null,14){ PlayerHealth=new(90,100) };
        var events=new List<HuntTrainingFrame>();
        var recorder=new HuntTrainingRecorder(session.Player,4,"Adaptive",events.Add,
            ()=>new(HuntState.Fight,false,null,enemy,enemy,Owner:session,Intended:enemy),clock,
            MonsterAvoidanceSettings.Default,capacityModel:model);
        var mob=new NearbyMonster(enemy,111,"",new(1,0,0),Level:14,Target:session.Player){Rank=MonsterRank.Normal};
        recorder.Observe(world,Guid.NewGuid(),1,false,pressure,new(session,[mob,mob with {Id=Guid.NewGuid()}]));
        Check(HuntTrainingFrame.Unpack(events.Single().Pack()).TargetPercent==20,"target percent from published pair");
        Check(HuntTrainingFrame.Unpack(events.Single().Pack()).Capacity?.Options[1].Risk>.75,
            "actual recorder stores distinct hypothetical forecasts");
        var active=Guid.NewGuid();
        var live=new HuntTrainingRecorder(session.Player,4,"Adaptive",events.Add,
            ()=>new(HuntState.Fight,false,active,enemy,enemy,Owner:session,Intended:enemy),clock,
            MonsterAvoidanceSettings.Default,finishModel:predictor);
        live.Observe(world with {PlayerInCombat=true,Target=world.Target with {Health=40}},Guid.NewGuid(),1,false,
            pressure with {OnPlayer=1},new(session,[mob]));
        Check(HuntTrainingFrame.Unpack(events.Last().Pack()).Finish is {Support:25,Risk:<.25},
            "recorder scores current target percentage before a new enemy joins");
        var capacityForOne=model with { Buckets=new() { [HuntCapacity.Key(events.Last(),0)]=new(40,2,.1) } };
        var generated=Guid.NewGuid();
        var staged=world with {PlayerInCombat=true,Target=world.Target with {Health=40}};
        var next=mob with {Id=Guid.NewGuid(),EntryId=222,Target=Guid.Empty};
        var gated=new HuntTrainingRecorder(session.Player,4,"Adaptive",events.Add,
            ()=>new(HuntState.Fight,false,active,enemy,enemy,Owner:session,Intended:enemy),clock,
            MonsterAvoidanceSettings.Default,chainPolicy with {CapacityModel=capacityForOne.Revision,
                FinishModel=predictor.Revision},capacityForOne,predictor);
        long version=0;
        for (int n=0;n<=5;n++)
        {
            active=Guid.NewGuid();
            clock.Ms+=1000;
            gated.Observe(staged,generated,++version,false,pressure with {OnPlayer=1},new(session,[mob,next]));
            events.Last().Validate();
            Check((gated.CurrentChain!=null)==(n==5),"five distinct natural overlaps required "+n);
            if (n==5) break;
            for (int i=0;i<3;i++)
            {
                clock.Ms+=i==0?1000:2000;
                gated.Observe(staged,generated,++version,false,pressure,new(session,[mob,next with { Target=session.Player }]));
            }
        }
        Check(gated.CurrentChain?.Publication==version && gated.CurrentChain.Battle==active,"same publication authorization");
        gated.Observe(staged,generated,version,false);
        Check(gated.CurrentChain==null,"duplicate publication cannot extend consent");
        gated.Observe(staged,Guid.NewGuid(),1,false,pressure with {OnPlayer=1},new(session,[mob,next]));
        Check(gated.CurrentChain==null,"new generation requires fresh local evidence");
    }
}
