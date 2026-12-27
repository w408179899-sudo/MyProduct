using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifyClearance(string root,HuntTrainingFrame seed,string file,Action<HuntTrainingFrame[]> write,HuntWorld world)
    {
        var option=new TargetOption(0,false,true,0,0,0,24,0,true);
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,seed.ShadowModel);
        var clock=new Clock();
        var session=world.Session;
        var generation=Guid.NewGuid();
        var walker=Guid.NewGuid();
        var stationary=Guid.NewGuid();
        world=world with {Position=world.Position with {MapId=1}};
        var safe=world with {PlayerInCombat=false,PeaceConfirmed=true};
        var rules=MonsterAvoidanceSettings.Default with {LowAggressorRadius=20};
        HuntTrainingFrame? Capture(string kind,HuntLossModel? model=null)
        {
            var frames=new List<HuntTrainingFrame>();
            var context=new HuntTrainingContext(HuntState.Explore,false,null,Owner:session);
            var recorder=new HuntTrainingRecorder(session.Player,4,"Shadow",frames.Add,()=>context,clock,rules,
                policy with {ClearanceModel=model?.Revision},clearanceModel:model);
            recorder.Observe(safe,generation,1,false);
            for(int i=0;i<3;i++)
            {
                clock.Ms+=1000;
                int x=kind=="reverse" && i==1?23:29-i*2;
                var one=new NearbyMonster(walker,123,"",new(x,2,3),Level:14,Aggressive:true){Rank=MonsterRank.Normal};
                var two=one with {Id=stationary,EntryId=124,Position=new(1,kind=="both"?30-i*2:26,3)};
                recorder.Survey(new(session,[one,two]){Publication=kind=="duplicate" && i==1?2:i+2,
                    Incomplete=kind=="partial" && i==0});
            }
            var now=clock.GetUtcNow().ToUnixTimeMilliseconds();
            var pick=new TargetChoice([option,option],0,0,null,100,100,0,now);
            var ids=new[]{stationary,walker};
            var evidence=recorder.CaptureClearance(kind=="combat"?world:safe,kind=="generation"?Guid.NewGuid():generation,
                kind=="survey"?3:4,kind=="old"?now-501:now,pick,ids);
            if(evidence==null) return null;
            context=context with {Choice=pick with {Clearance=evidence},ChoiceId=stationary,Nominated=stationary,
                Intended=stationary,Candidates=new(ids,12,generation,[])};
            // Replace the survey before recording. Training must use the frozen pre-choice motion.
            recorder.Survey(new(session,[]){Publication=5});
            recorder.Observe(world,generation,6,false);
            var recorded=frames.Last();
            recorded.Validate();
            return recorded;
        }
        foreach(var kind in new[]{"reverse","both","duplicate","partial","combat","generation","survey","old"})
            Check(Capture(kind)==null,"invalid clearance evidence "+kind);
        var sample=Capture("ok")!;
        Check(sample.Choice is {Selected:0,Clearance:{Survey:4,Incoming:1,Scores:null}} &&
            sample.Choice.Clearance.Motions[1].Enters(20)==2 && sample.Units is {Length:0},
            "immutable pre-choice motion from three earlier publications");
        var frozen=sample.Choice!.Clearance!;
        HuntTrainingFrame[] Cycle(bool select,bool truncated=false)
        {
            var id=Guid.NewGuid();
            var evidence=select?frozen with {Incoming=0,Motions=frozen.Motions.Reverse().ToArray()}:frozen;
            var first=sample with {Run=id,At=10000,Seq=1,Choice=sample.Choice with
                {Started=10000,Clearance=evidence with {Observed=10000}}};
            if (truncated) return [first];
            var middle=first with {Seq=2,Publication=7,At=12000,Choice=null,
                ConfirmedKills=select?1:0,LastKill=select?first.Choice!.Token:0};
            return [first,middle,middle with {Seq=3,Publication=8,At=15000,Choice=first.Choice! with
                {Started=15000,Kills=middle.ConfirmedKills,Clearance=null}}];
        }
        var db=Path.Combine(root,"clearance-fit.db");
        foreach(var alias in new[]{"learn","screen","reserved"})
        {
            var origin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.75.1226");
            write(Enumerable.Range(0,48).SelectMany(_=>Cycle(true).Concat(Cycle(false)))
                .Concat(Cycle(true,true)).Select(x=>x with {Origin=origin}).ToArray());
            if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} path)
                File.Copy(file,Path.Combine(path,"clearance-"+alias+".jsonl.gz"));
            HuntDataset.Import(db,alias,file);
        }
        var report=HuntDataset.PatrolImpact(db,true);
        Check(report is {Choices:291,MatchedScenes:3} && report.Comparisons.All(x=>
            x.Scene.Repeated==null && x.Selected is {Complete:48,Interrupted:1} && x.Other.Complete==48),
            "fast combat after the decision does not censor a recorded choice");
        var folder=Path.Combine(root,"clearance-series","round");
        var run=HuntDataset.TrainSeries(db,"screen","reserved",folder);
        Check(run.Results.Single(r=>r.Model==ClearanceChoice.Family) is {Train:96,Validation:96,Unknown:2,Status:"candidate"},
            "train only known results for actual selections");
        var trial=HuntDataset.Stage(folder,ClearanceChoice.Family,folder+"-trial");
        var trained=HuntDataset.VerifyModel(db,"screen",Path.Combine(folder,ClearanceChoice.Family+".json"),"reserved");
        var predicted=Capture("ok",trained)!;
        Check(trial.FinalTest==96 && predicted.Choice is {Selected:0,Clearance.Scores:[{Support:48,Risk:>.8},{Support:48,Risk:<.2}]},
            "predict both options before selection but keep the original choice");
        var actual=await HuntTests.ClearanceActionAsync(trained);
        var cases=new List<HuntTrainingFrame>();
        foreach(bool applied in new[]{false,true})
        {
            var id=Guid.NewGuid();
            while(CycleDecision.Switch(id)!=applied) id=Guid.NewGuid();
            var choice=actual.Choice!;
            int selected=applied?choice.Clearance!.Incoming:0;
            var token=choice.Approach!.Tokens[selected];
            var first=actual with {Run=Guid.NewGuid(),Origin=new(Guid.NewGuid(),Guid.NewGuid(),"1.0.76.1226"),
                Choice=choice with {Selected=selected,Token=token,Clearance=choice.Clearance! with {Draw=new(id,true,applied)}},
                Intended=token,Nominated=token};
            if(cases.Count>0) first=first with {Origin=cases[0].Origin};
            first.Validate();
            var end=first.At+(applied?2000:4000);
            cases.Add(first);
            cases.Add(first with {Seq=first.Seq+1,At=end,Search=null,Publication=first.Publication+1,LastKill=token,ConfirmedKills=1,Intended=choice.Approach.Tokens[0],Nominated=choice.Approach.Tokens[0],
                Choice=first.Choice! with {Selected=0,Token=choice.Approach.Tokens[0],Started=end,Kills=1,Clearance=null}});
        }
        write(cases.ToArray());
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} export)
            File.Copy(file,Path.Combine(export,"draws.jsonl.gz"));
        HuntDataset.Import(db+".draws","test",file);
        var result=HuntDataset.ClearanceTrials(db+".draws",trained).Single();
        Check(result is {Control.Starts:1,Switched.Starts:1,KillsPerHourChange:900,SelectedKillRateChange:0} &&
            HuntDataset.CycleImpact(db+".draws",trained).NeedsReview,"matched trial and single customer review");
        var feedback=Cycle(false).Select(f=>f with {Policy=predicted.Policy,Choice=f.Choice?.Clearance is {} trace?
            f.Choice with {Clearance=trace with {Scores=predicted.Choice!.Clearance!.Scores}}:f.Choice}).ToArray();
        write(feedback);
        HuntDataset.Import(db+".review","later",file);
        Check(HuntDataset.ReviewShadow(db+".review",trained).Single(x=>x.Phase=="*") is {Labelled:1,Losses:1},
            "only the selected option has an outcome");
        feedback[0].Choice!.Clearance!.Scores![1]=new(48,.32);
        write(feedback);
        HuntDataset.Import(db+".corrupt","later",file);
        try { HuntDataset.ReviewShadow(db+".corrupt",trained);throw new Exception("altered unselected risk"); }
        catch(InvalidDataException) {}
        try { (sample with {Choice=sample.Choice with {Clearance=frozen with {Incoming=0}}}).Validate();
            throw new Exception("incorrect incoming candidate"); }
        catch(InvalidDataException) {}
    }
}

internal static partial class HuntTests
{
    internal static async Task<HuntTrainingFrame> ClearanceActionAsync(HuntLossModel model)
    {
        HuntTrainingFrame? result=null;
        foreach(var scenario in new[]{"trial","shadow","low","disabled","recording"})
        {
            // Equal direct-shot distances keep both options eligible for the trial.
            var first=FreeMonster("first",15,24,true) with {Rank=MonsterRank.Normal,Id=new("00000001-0000-0000-0000-000000000000")};
            var approaching=FreeMonster("patrol",15,24,true) with {Position=new(0,24,0),Rank=MonsterRank.Normal,Id=new("00000002-0000-0000-0000-000000000000")};
            var game=FreeGame(first,approaching);
            game.WorldGeneration=Guid.NewGuid();
            game.LastWorldVersion=1;
            game.World=game.World with {ForwardYaw=45,PlayerHealth=new(scenario=="low"?70:100,100),
                PlayerInCombat=false,PeaceConfirmed=true};
            var clock=new Clock();
            var mode=scenario=="shadow"?Wow.Application.Skills.CombatLearningMode.Shadow:Wow.Application.Skills.CombatLearningMode.Adaptive;
            var log=Wow.Core.Diagnostics.NoOpAppLogger.Instance;
            var learning=new Wow.Application.Skills.CombatLearningSession(4,new SequenceSink(),log,mode,clock,owner:Scope);
            var bot=new HuntController(SmartSettings,game,log,[],[],clock,new FakeHuntNavigation{ClearShot=true},
                learning:learning,collectTargets:true,targetClass:4,clearanceModel:model,clearanceTrial:scenario!="disabled",
                areaRecording:()=>scenario!="recording");
            var rows=new List<HuntTrainingFrame>();
            var recorder=game.ClearanceRecorder=new HuntTrainingRecorder(Scope.Player,4,mode.ToString(),rows.Add,
                bot.TrainingContext,clock,MonsterAvoidanceSettings.Default,bot.TrainingPolicy(null),clearanceModel:model);
            recorder.Observe(game.World,game.WorldGeneration,1,false);
            for(int i=0;i<3;i++)
            {
                clock.Advance(1000);
                game.Monsters=new(Scope,[first,approaching with {Position=new(0,28-2*i,0)}]){Publication=i+2};
                recorder.Survey(game.Monsters);
            }
            await bot.TickAsync(default);
            recorder.Observe(game.World,game.WorldGeneration,5,false);
            var row=HuntTrainingFrame.Unpack(rows.Last().Pack());
            var draw=row.Choice?.Clearance?.Draw;
            Check((draw!=null)==(scenario is "trial" or "shadow" or "disabled") &&
                (draw?.Trial==true)==(scenario=="trial") &&
                bot.TrainingContext().Nominated==(draw?.Applied==true?approaching.Id:first.Id),
                "clearance nomination "+scenario+" "+System.Text.Json.JsonSerializer.Serialize(row.Choice));
            if(scenario=="trial") result=row;
        }
        return result!;
    }
}
