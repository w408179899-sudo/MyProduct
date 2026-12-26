using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifyAdds(string root,HuntTrainingFrame seed,TargetOption near,
        TargetOption alone,string file,Action<HuntTrainingFrame[]> write)
    {
        var db=Path.Combine(root,"adds.db");
        var clock=new Clock();
        var session=new SkillGameSession(1,2,3,Guid.NewGuid(),4);
        var pet=Guid.NewGuid();
        var selected=Guid.NewGuid();
        var other=Guid.NewGuid();
        var gen=Guid.NewGuid();
        var world=new HuntWorld(session,new(4,new(0,0,0),clock.GetUtcNow()),HuntLife.Alive,
            new(selected,50,true,false),null,14) { LocalPets=[new(pet,other)],HasActivePet=true };
        var recorded=new List<HuntTrainingFrame>();
        var recorder=new HuntTrainingRecorder(session.Player,4,"Collect",recorded.Add,
            ()=>new(HuntState.Fight,false,null,selected,Owner:session,Intended:selected),clock);
        recorder.Observe(world,gen,1,false);
        recorder.Survey(new(session,[new(selected,77,"",new(0,0,0),Target:session.Player),
            new(other,78,"",new(1,0,0),Target:pet)]));
        clock.Ms=1000;
        recorder.Observe(world,gen,2,false);
        var real=recorded.Last();
        real.Validate();
        Check(real.Units!.Single(u=>u.Token==real.Intended).ThreatSide=="player" &&
            real.Units!.Single(u=>u.Entry==78) is { ThreatSide:"pet",PetAttacking:true },"local threat sides");
        recorder.Survey(new(session,[]) { Contacts=[new(Guid.NewGuid(),new(2,0,0),null)] });
        clock.Ms=2000;
        recorder.Observe(world,gen,3,false);
        Check(recorded.Last().SurveyComplete==false,"unresolved contacts invalidate clean window");

        var chosen=new HuntUnit(1,77,14,0,false,false,0,0,0);
        var add=new HuntUnit(2,78,14,0,true,false,1,0,0);
        var chasing=chosen with { Threat=true,ThreatSide="player" };
        var joins=add with { Threat=true,ThreatSide="pet" };
        HuntTrainingFrame Start(bool risk) => seed with
        {
            Run=Guid.NewGuid(),At=10000,Publication=1,Seq=1,Intended=1,Nominated=1,Engaged=0,
            Target=1,Threats=0,Visible=2,SurveyAgeMs=0,SurveyComplete=true,Units=[chosen,add],
            Choice=new(risk ? [near,alone] : [alone,near],0,0,null,100,100,0,10000,1)
        };
        HuntTrainingFrame Fight(HuntTrainingFrame s) => s with { At=11000,Publication=2,Seq=2,Engaged=1,
            Choice=null,Threats=1,Units=[chasing,add with { PetAttacking=true }] };
        HuntTrainingFrame End(HuntTrainingFrame s,bool risk) => Fight(s) with { At=12000,Publication=3,Seq=3,
            Units=risk ? [chasing,joins] : [], Visible=risk ? 2 : 0, Threats=risk ? 2 : 0,
            LastKill=risk ? 0 : 1,ConfirmedKills=risk ? 0 : 1 };
        await VerifyPlaces(root,file,write,Start,Fight,End);
        var pullData=Path.Combine(root,"pull.db");
        var pulled=new List<HuntTrainingFrame>();
        foreach (var kind in new[]{"added","clean","same","stale","switch","wrong","retry"})
        {
            var s=Start(true);
            var battle=Guid.NewGuid();
            var skill=new HuntSkill(battle,0,kind=="wrong"?2:1,2764,"openingThrow","confirmed",true,
                kind=="retry"?1:0,0,150,300,22,20,0,false,false,true);
            pulled.Add(s);
            pulled.Add(Fight(s) with { Battle=battle,Skills=kind=="same" ? null : [skill] });
            pulled.Add(End(s,kind!="clean") with { Battle=kind=="switch" ? Guid.NewGuid() : battle,
                Skills=kind=="same" ? [skill] : null,SurveyAgeMs=kind=="stale" ? 1000 : 0 });
        }
        write(pulled.ToArray());
        HuntDataset.Import(pullData,"A",file);
        var linked=HuntDataset.Pulls(pullData).ToDictionary(x=>x.Key.Timing);
        Check(linked["afterFeedback"] is { Choices:2,Added:1,Clean:1 } &&
            linked["noLinkedFirstStep"].Unknown==1 && linked["uncertainSkill"].Unknown==1 &&
            linked["orderUnknown"].Unknown==1 && linked["battleChanged"].Unknown==1 &&
            linked["unknownOutcome"].Unknown==1,"do not infer temporal order from same-frame or stale feedback");
        foreach (var alias in new[]{"A","B"})
        {
            var samples=new List<HuntTrainingFrame>();
            for (int i=0;i<59;i++)
            {
                var s=Start(i<25);
                if (i==52) s=s with { Units=[chasing,add],Threats=1 };
                if (i==53) s=s with { Intended=null };
                if (i==54) s=s with { Choice=s.Choice! with { Started=8000 } };
                samples.Add(s);
                samples.Add(Fight(s));
                if (i==55)
                {
                    for (int j=2;j<=10;j++) samples.Add(Fight(s) with { At=10000+j*1000,Seq=j+1,Publication=j+1 });
                    continue;
                }
                samples.Add(i switch
                {
                    50=>End(s,false) with { SurveyComplete=false },
                    51=>End(s,true) with { At=16000 },
                    56=>End(s,true) with { Seq=4 },
                    57=>End(s,true) with { Intended=2,Nominated=2 },
                    58=>End(s,false) with { LastKill=2 },
                    _=>End(s,i<25)
                });
            }
            write(samples.ToArray());
            HuntDataset.Import(db,alias,file);
        }
        Check(HuntDataset.AddSummary(db).Where(x=>x.Source=="A").ToDictionary(x=>x.Reason,x=>x.Count)
            is var totals && totals["pet"]==25 && totals["cleanKill"]==25 && totals["partial"]==1 &&
            totals["surveyGap"]==1 && totals["alreadyPursued"]==1 && totals["intentUnknown"]==2 &&
            totals["cleanWindow"]==1 && totals["discontinuous"]==1 && totals["interrupted"]==2,
            "positive, negative and excluded windows");
        Check(HuntDataset.Performance(db).All(x=>x is { OtherPetArrivals:25,IntendedArrivals:57,
            UnknownArrivals:3,PetAttackingBeforeArrival:27 }),"pet attack observed before arrival is separate evidence");
        var trained=HuntDataset.Train(db,"B",HuntLossModel.Adds);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(trained);
        var model=HuntLossModel.Load(new MemoryStream(bytes),expected:HuntLossModel.Adds)!;
        Check(model is {Train:51,Validation:51,Unknown:16} &&
            HuntLossModel.Load(new MemoryStream(bytes),expected:HuntLossModel.Targets)==null,"distinct add outcome");
        await HuntTests.TargetRiskAsync(model);
        var waitDb=Path.Combine(root,"waits.db");
        var policy=new HuntPolicy("Free",model.Revision,null,null,null,false,false,false,false,false,false,
            seed.ShadowModel) { WaitForPull=true };
        HuntTrainingFrame Trial(uint entry)
        {
            var battle=Guid.NewGuid();
            return seed with { Run=Guid.NewGuid(),Seq=1,At=10000,Publication=1,Battle=battle,Mode="Adaptive",Policy=policy,
                Pull=new(Guid.NewGuid(),battle,model.Revision!,.2,20,20,0,"waiting",entry) };
        }
        HuntTrainingFrame Outcome(HuntTrainingFrame f,string result) => f with { At=11000,Seq=2,Publication=2,
            Pull=f.Pull! with { DurationMs=1000,Distance=result=="arrived"?2:17,Result=result } };
        foreach (var alias in new[]{"A","B"})
        {
            var waits=new List<HuntTrainingFrame>();
            for (int i=0;i<52;i++)
            {
                var t=Trial(i<25 ? 1u : 2u);
                waits.Add(t);
                if (i!=51) waits.Add(Outcome(t,i<25 ? "stopped" : i==50 ? "unsafe" : "arrived"));
            }
            write(waits.ToArray());
            HuntDataset.Import(waitDb,alias,file);
        }
        var fitted=HuntDataset.Train(waitDb,"B",HuntLossModel.PullModel,requireVariation:true);
        var predictor=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(fitted)),HuntLossModel.PullModel)!;
        Check(predictor is {Train:50,Validation:50,Unknown:4} &&
            HuntDataset.Waits(waitDb).Count(x=>x.Result=="incomplete")==2,"wait outcomes and censored attempts");
        var example=Trial(1);
        var bucket=predictor.Buckets[HuntLossModel.PullKey(4,1,20)];
        var prediction=example with { Policy=policy with { PullPredictor=predictor.Revision },
            Pull=example.Pull! with { Predictor=predictor.Revision,Support=bucket.Samples,PredictedFailure=bucket.Probability } };
        write([prediction,Outcome(prediction,"stopped")]);
        var waitReview=Path.Combine(root,"wait-review.db");
        HuntDataset.Import(waitReview,"C",file);
        Check(HuntDataset.ReviewShadow(waitReview,predictor).Single(x=>x.Phase=="*") is {Labelled:1,Losses:1},
            "wait review checks the frozen prediction");
        var shiftDb=Path.Combine(root,"shift.db");
        HuntTrainingFrame StartMove(uint entry)
        {
            var start=Trial(entry);
            return start with { Pull=null,Policy=policy with { MoveForPull=true },
                Shift=new(Guid.NewGuid(),start.Battle!.Value,entry,2,7,5,0,-5,0,3,null,"moving",0) };
        }
        HuntTrainingFrame EndMove(HuntTrainingFrame f,string result) => f with { At=10700,Seq=2,Publication=2,
            Shift=f.Shift! with { DurationMs=700,Result=result } };
        foreach (var alias in new[]{"A","B"})
        {
            var shifts=new List<HuntTrainingFrame>();
            for (int i=0;i<54;i++)
            {
                var t=StartMove(i<25 ? 1u : 2u);
                shifts.Add(t);
                if (i==53) continue;
                shifts.Add(i switch {
                    50=>EndMove(t,"interrupted"),51=>EndMove(t,"unsafe"),
                    52=>EndMove(t,"arrived") with { Seq=3 },
                    _=>EndMove(t,i<25 ? new[]{"added","damaged","blocked","timeout"}[i%4] : "arrived")
                });
            }
            write(shifts.ToArray());
            HuntDataset.Import(shiftDb,alias,file);
        }
        var shiftFit=HuntDataset.Train(shiftDb,"B",HuntLossModel.ShiftModel,requireVariation:true);
        var shiftModel=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(shiftFit)),HuntLossModel.ShiftModel)!;
        Check(shiftModel is { Train:50,Validation:50,Unknown:8 } &&
            HuntDataset.Waits(shiftDb,true).Sum(x=>x.Count)==108 &&
            HuntDataset.Performance(shiftDb).All(x=>x.PullShiftEvents["moving"]==54 &&
                x.PullShiftEvents["added"]==7),"censor broken moves once");
        var shiftTrial=StartMove(1);
        var shiftEvidence=shiftModel.Buckets[HuntLossModel.ShiftKey(4,1,2,5,5)];
        var shiftPrediction=shiftTrial with { Policy=shiftTrial.Policy! with { ShiftPredictor=shiftModel.Revision },
            Shift=shiftTrial.Shift! with { Predictor=shiftModel.Revision,Support=shiftEvidence.Samples,
                PredictedFailure=shiftEvidence.Probability } };
        write([shiftPrediction,EndMove(shiftPrediction,"added")]);
        var shiftReview=Path.Combine(root,"shift-review.db");
        HuntDataset.Import(shiftReview,"C",file);
        Check(HuntDataset.ReviewShadow(shiftReview,shiftModel).Single(x=>x.Phase=="*") is {Labelled:1,Losses:1},
            "shift review checks starting evidence");
        await HuntTests.PullWaitAsync(model,predictor,shiftModel);
        var options=new[]{near,alone};
        int suggested=model.RankTargets(options,100,100,4);
        var before=Start(true);
        var trial=before with { Choice=before.Choice! with { Options=options,Model=model.Revision,Suggested=suggested } };
        var review=Path.Combine(root,"add-review.db");
        write([trial,Fight(trial),End(trial,true)]);
        HuntDataset.Import(review,"C",file);
        Check(HuntDataset.ReviewShadow(review,model).Single(x=>x.Phase=="*") is { Labelled:1,Losses:1 },
            "review recorded add prediction");
    }
}
