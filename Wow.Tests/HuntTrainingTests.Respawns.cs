using System.Text.Json;
using Wow.Core.Hunting;
using Wow.Training;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifyRespawns(string root,HuntTrainingFrame seed,string file,Action<HuntTrainingFrame[]> write)
    {
        var db=Path.Combine(root,"respawn.db");
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,seed.ShadowModel);
        HuntTrainingFrame[] Trial(string scenario,HuntLossModel? model=null)
        {
            var id=Guid.NewGuid();
            var unit=new HuntUnit(1,77,14,0,true,false,20,18,0);
            var second=unit with {Token=scenario=="reused"?1:2};
            var positions=new[]{0,1,2,3,6,9,12,15,18,20,21};
            var tracker=new RespawnMonitor(model);
            return positions.Select((seconds,i)=>
            {
                HuntUnit[] units=i switch
                {
                    0 or 1=>[scenario=="patrol" && i==0 ? unit with {X=15}:unit],
                    9 or 10=>[scenario=="moving" && i==10 ? second with {X=22}:second],
                    _=>[]
                };
                var frame=seed with {Run=id,Seq=i+1,Publication=i*2+2,SurveyVersion=i*2+1,SurveyAgeMs=0,
                    At=1000000+seconds*1000,Target=0,TargetHealth=null,Combat=false,Phase="Explore",Mode="Adaptive",
                    LastKill=i>=2?1:0,ConfirmedKills=i>=2 && scenario!="noKill"?1:0,
                    X=scenario=="range" && i==6?100:0,Y=0,Z=0,Map=1,
                    Units=units,Threats=0,Visible=units.Length+(scenario=="truncated" && i==7?1:0),
                    SurveyComplete=scenario!="partial" || i!=6,
                    Policy=policy with {RespawnModel=model?.Revision}};
                if (scenario=="map" && i>=6) frame=frame with {Map=2};
                if (scenario=="gap" && i>=6) frame=frame with {Seq=i+2};
                if (scenario=="stale" && i>=6) frame=frame with {SurveyVersion=11};
                return frame with {Respawns=tracker.Observe(frame,id)};
            }).ToArray();
        }
        foreach (var owner in new[]{"A","B"})
        {
            write(Enumerable.Range(0,24).SelectMany(_=>Trial("returned")).ToArray());
            HuntDataset.Import(db,owner,file);
        }
        var summary=HuntDataset.Respawns(db).Where(x=>x.Source=="A").ToArray();
        Check(summary.Length==2 && summary.Any(x=>x is {Count:24,Result:"clear",FromSeconds:0}) &&
            summary.Any(x=>x is {Count:24,Result:"returned",FromSeconds:15,EarliestMs:16000,LatestMs:18000}),
            "intervals by cleared area "+JsonSerializer.Serialize(summary));
        var bad=new[]{"gap","map","patrol","reused","moving","range","partial","stale","truncated","noKill"};
        write(bad.SelectMany(s=>Trial(s)).ToArray());
        HuntDataset.Import(db+".unknown","X",file);
        var unknown=HuntDataset.Respawns(db+".unknown").ToArray();
        Check(unknown.All(x=>x.Result!="returned") && unknown.Where(x=>x.Result=="clear").Sum(x=>x.Count)==2 &&
            unknown.Sum(x=>x.Count)==10,"ambiguous arrivals, interruption and stale survey "+JsonSerializer.Serialize(unknown));
        var training=HuntDataset.Train(db,"B",RespawnForecast.Family,requireVariation:true);
        var model=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(training)),RespawnForecast.Family)!;
        Check(model is {Train:48,Validation:48,Buckets.Count:2},"time after kill is the pre-action feature");
        var scored=Trial("returned",model);
        write(scored);
        HuntDataset.Import(db+".new","C",file);
        Check(HuntDataset.ReviewShadow(db+".new",model!).Single(x=>x.Phase=="*") is {Labelled:2,Losses:1},
            "verify conditional forecasts");
        var high=scored[8].Respawns!.Single();
        Check(high.Risk>=.6 && scored[3].Respawns!.Single().Risk<.3,"calibrated window ordering");
        scored[8]=scored[8] with {Respawns=[high with {Risk=.01}]};
        write(scored);
        HuntDataset.Import(db+".altered","D",file);
        try {HuntDataset.ReviewShadow(db+".altered",model!);throw new Exception("tampered forecast");}
        catch (InvalidDataException){}
        var guarded=Trial("returned",model);
        var activated=guarded[0].Policy! with {ApplyRespawn=true};
        for (int i=0;i<guarded.Length;i++) guarded[i]=guarded[i] with {Policy=activated};
        var decision=new RespawnAction(Guid.NewGuid(),"rest","site",high,9,guarded[8].At+500,0,0,0,0,0,0,true);
        guarded[9]=guarded[9] with {RespawnActions=[decision]};
        write(guarded);
        HuntDataset.Import(db+".action","active",file);
        Check(HuntDataset.RespawnActions(db+".action",model).Single() is {Action:"rest",Applied:true,Unlinked:0,Count:1} &&
            HuntDataset.Performance(db+".action").Single() is {RespawnActionWarnings:1,RespawnActionVetoes:1} &&
            HuntDataset.ReviewShadow(db+".action",model!).Single(x=>x.Phase=="*").Labelled==2,
            "link action to observed forecast without double counting predictions");
        write([guarded[9]]);
        HuntDataset.Import(db+".missing","missing",file);
        Check(HuntDataset.RespawnActions(db+".missing").Single().Unlinked==1,"missing window remains explicit");
        guarded[9]=guarded[9] with {RespawnActions=[decision with {WindowSeq=8}]};
        write(guarded);
        HuntDataset.Import(db+".wrong","wrong",file);
        try {HuntDataset.ReviewShadow(db+".wrong",model!);throw new Exception("wrong window accepted");}
        catch (InvalidDataException){}
        await HuntTests.RespawnControllerAsync(model!);
        await HuntTests.RestAndLootRespawnAsync(model!);
        var paths=Trial("returned",model);
        var trip=Guid.NewGuid();
        paths[0]=paths[0] with {ReturnPath=new(trip,1,"wait",1,1,0,null,150)};
        paths[2]=paths[2] with {ReturnPath=new(trip,2,"detour",1,0,0,195,150)};
        paths[9]=paths[9] with {ReturnResult=new(trip,20000,2,1,1,0,false)};
        paths[10]=paths[10] with {ReturnPath=new(Guid.NewGuid(),1,"unavoidable",1,1,0,100,100)};
        write(paths);
        HuntDataset.Import(db+".returns","T",file);
        var report=HuntDataset.Performance(db+".returns").Single();
        Check(report is {ReturnPlans:3,ReturnWaits:1,ReturnDetours:1,ReturnUnavoidable:1,ReturnPlannedExtraYards:45}
            && report.CompletedReturns.Count==1 && report.CompletedReturns["detour"] is {Trips:1,MeanSeconds:20},
            "count only confirmed returns and preserve incomplete route decisions");
        foreach(var invalid in new[]{
            paths[0] with {ReturnPath=paths[0].ReturnPath! with {Distance=20}},
            paths[2] with {ReturnPath=paths[2].ReturnPath! with {Exposed=1}},
            paths[9] with {ReturnResult=paths[9].ReturnResult! with {ElapsedMs=-1}},
            paths[10] with {ReturnResult=paths[9].ReturnResult}})
        {
            try {invalid.Validate(); throw new Exception("invalid return accepted");}
            catch (InvalidDataException) {}
        }
    }
}

internal static partial class HuntTests
{
    internal static async Task RespawnControllerAsync(HuntLossModel model)
    {
        foreach (var scenario in new[]{"active","shadow","expired","changed","far","busy"})
        {
            var first=FreeMonster("first",15,20) with {Position=new(20,4,0)};
            var other=FreeMonster("second",15,20) with {Position=new(20.5m,-4,0)};
            var game=FreeGame();
            game.WorldGeneration=Guid.NewGuid();
            game.World=game.World with {ForwardYaw=0,PlayerHealth=new(100,100),PlayerInCombat=false,PeaceConfirmed=true};
            game.FollowMovement=(_,_,_)=>Task.FromResult(HuntMove.Interrupted);
            var clock=new Clock();
            var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,
                CombatLearningMode.Adaptive,clock,owner:Scope);
            var bot=new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[],[],clock,
                new FakeHuntNavigation {ClearShot=true},learning:learning,collectTargets:true,targetClass:4,
                respawnModel:model,applyRespawn:scenario!="shadow");
            await bot.TickAsync(default);
            var context=bot.TrainingContext();
            var frames=new List<HuntTrainingFrame>();
            var recorder=new HuntTrainingRecorder(Scope.Player,4,"Adaptive",frames.Add,()=>context,clock,
                policy:bot.TrainingPolicy(null));
            var monster=FreeMonster("respawn",14,20,true) with {EntryId=77,Rank=MonsterRank.Normal,
                Position=new(20,scenario=="far"?26:18,0)};
            recorder.Observe(game.World,game.WorldGeneration,1,false);
            int index=0;
            long version=1;
            foreach (int ms in new[]{1000,1000,1000,1000,3000,3000,3000,3000,3000})
            {
                clock.Advance(ms);
                if (index>=2) context=context with {ConfirmedKills=1,LastKill=monster.Id};
                context=context with {Phase=index%2==0?HuntState.Fight:HuntState.Explore};
                recorder.Survey(new(Scope,index<2?[monster]:[]){Publication=++version});
                recorder.Observe(game.World,game.WorldGeneration,++version,false);
                index++;
            }
            if (scenario=="changed") game.WorldGeneration=Guid.NewGuid();
            if (scenario=="busy") game.World=game.World with {PlayerInCombat=true,PeaceConfirmed=false};
            game.Monsters=new(Scope,[first,other]);
            clock.Advance(scenario=="expired"?3000:100);
            await bot.TickAsync(default);
            var result=bot.TrainingContext();
            Check((result.Choice?.Respawn?.Applied==true)==(scenario=="active") &&
                result.ChoiceId==(scenario=="active"?other.Id:first.Id) &&
                (result.Choice?.Respawn!=null)==(scenario is "active" or "shadow"),
                "respawn controller "+scenario+" "+JsonSerializer.Serialize(result.Choice)+" "+frames.Count);
            context=result;
            recorder.Observe(game.World,game.WorldGeneration,++version,false);
            foreach (var frame in frames) frame.Validate();
            if (scenario=="active")
            {
                var selected=frames.Last();
                Check(selected.Choice?.Respawn?.Applied==true,"record actual switch");
                try {(selected with {Policy=selected.Policy! with {ApplyRespawn=false}}).Validate();
                    throw new Exception("inactive respawn intervention");}
                catch (InvalidDataException) {}
                var packed=HuntTrainingFrame.Unpack(selected.Pack());
                Check(packed.Choice?.Respawn==selected.Choice?.Respawn,"respawn round trip");
            }
        }
    }
}
