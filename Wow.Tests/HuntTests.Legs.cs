using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static void VerifyLegs(string db,string file,Action<HuntTrainingFrame[]> write,
        HuntTrainingFrame seed,RetreatEvent safe)
    {
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,true,false,false,seed.ShadowModel);
        var direct=new LegOption(new(9,0,false,null,17),17);
        var side=new LegOption(new(8,0,false,null,15.5),15.5);
        HuntTrainingFrame[] Flight()
        {
            var initial=safe with {Id=Guid.NewGuid(),Result="running",Legs=2,Pursuers=2};
            var frame=seed with {Run=Guid.NewGuid(),Mode="Adaptive",ClassId=4,Policy=policy};
            HuntTrainingFrame Step(int i,LegTrace leg)=>frame with {Seq=i,Publication=i,At=frame.At+i*500,
                Retreat=initial with {Legs=leg.Choice.Number,Leg=leg}};
            var a=new LegDecision(2,30,2,2,direct,side,null,false);
            var b=a with {Number=3,Original=side,Alternative=null};
            var good=new LegTrace(b,"separated",500,2,4,1);
            return [Step(1,new(a)),Step(2,new(a,"held",500,2,0,0)),Step(3,new(b)),Step(4,good),
                Step(5,good),Step(6,new(b with {Number=4}))];
        }
        foreach (var alias in new[]{"train","test"})
        {
            write(Enumerable.Range(0,20).SelectMany(_=>Flight()).ToArray());
            HuntDataset.Import(db,alias,file);
        }
        var trained=HuntDataset.Train(db,"test",LegDecision.Family,requireVariation:true);
        var model=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(trained)),LegDecision.Family)!;
        Check(model is {Train:40,Validation:40,Buckets.Count:2} &&
            HuntDataset.Legs(db).Sum(x=>x.Count)==120,"deduplicate legs and exclude pending labels");
        var choice=LegControllerAsync(model!).GetAwaiter().GetResult();
        var feedback=Flight()[1];
        var data=feedback with {Policy=policy with {ApplyLeg=true,LegModel=model!.Revision},
            Retreat=feedback.Retreat! with {Leg=new(choice,"separated",500,2,4,1)}};
        write([data]);
        HuntDataset.Import(db+".feedback","new",file);
        Check(HuntDataset.ReviewShadow(db+".feedback",model).Single(x=>x.Phase=="*") is {Labelled:1,Losses:0} &&
            HuntDataset.Performance(db+".feedback").Single() is {LegDecisions:1,LegSwitches:1},
            "verify selected segment support and probability");
        var wrong=data with {Retreat=data.Retreat! with {Leg=new(choice,"separated",500,2,0,0)}};
        try {wrong.Validate();throw new Exception("invalid segment accepted");} catch(InvalidDataException){}
        write([data,data with {Seq=3,Publication=3,At=data.At+200,Retreat=data.Retreat! with {Leg=new(choice,"blocked",500)}}]);
        HuntDataset.Import(db+".conflict","bad",file);
        try {HuntDataset.Legs(db+".conflict").ToArray();throw new Exception("conflicting labels");}
        catch(InvalidDataException){}
    }

    private static async Task<LegDecision> LegControllerAsync(HuntLossModel model)
    {
        LegDecision? chosen=null;
        foreach (var scenario in new[]{"separated","added","damaged","blocked","safe","stale","disabled","renewed","death","interrupted"})
        {
            var a=FreeMonster("a",15,2,true) with {Target=Scope.Player,Rank=MonsterRank.Normal};
            var b=a with {Id=Guid.NewGuid(),Position=new(3,0,0)};
            var fake=FreeGame(a,b);
            fake.WorldGeneration=Guid.NewGuid();
            fake.World=fake.World with {PeaceConfirmed=false,PlayerInCombat=true,PlayerHealth=new(30,100)};
            long version=0;
            int reads=0;
            fake.WorldRead=_=>{fake.LastWorldVersion=++version;return Task.FromResult(fake.World);};
            fake.CurrentMonsterRead=_=>Task.FromResult<HuntMonsters?>(fake.Monsters with {
                Publication=++version,Incomplete=++reads==4 && scenario=="renewed"});
            fake.FollowMovement=(_,_,_)=>Task.FromResult(HuntMove.Arrived);
            var clock=new Clock();
            var nav=new FakeHuntNavigation();
            var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,
                CombatLearningMode.Adaptive,clock,owner:Scope);
            var bot=new HuntController(Settings with {Mode=HuntMode.Free},fake,NoOpAppLogger.Instance,
                [],[],clock,nav,learning:learning,escapeEnabled:true,collectTargets:true,
                targetClass:4,legModel:model,applyLeg:scenario!="disabled");
            async Task Tick(){clock.Advance(800);await bot.TickAsync(default);}
            await Tick();
            nav.Local=(from,to,_)=>to.X< -17 ? GroundRoute(from,new(-17,0,0)) :
                to.Y>17 ? GroundRoute(from,new(-15.5m,0,0)) : null;
            fake.FollowMovement=(_,_,_)=>Task.FromResult(scenario switch {
                "blocked"=>HuntMove.Blocked,"interrupted"=>HuntMove.Interrupted,_=>HuntMove.Arrived});
            await Tick();
            LegTrace? Trace()=>bot.TrainingContext().Retreat?.Leg;
            if (scenario=="renewed")
            {
                Check(fake.Moves.Count==1 && Trace()==null,"veto changed segment before move");
                await Tick();
                Check(Trace()?.Choice.Switched==false,"fall back to ordinary ranking");
                continue;
            }
            Check(Trace()?.Choice.Switched==(scenario!="disabled"),"second leg "+scenario+" "+Trace());
            if (scenario=="disabled") continue;
            chosen=Trace()!.Choice;
            nav.Local=(_,_,_)=>null;
            fake.World=fake.World with {Position=Position(new(-15.5m,0,0))};
            if (scenario=="added") fake.Monsters=new(Scope,[a,b with {Id=Guid.NewGuid()}]);
            if (scenario=="damaged") fake.World=fake.World with {PlayerHealth=new(20,100)};
            if (scenario=="stale") fake.WorldGeneration=Guid.NewGuid();
            if (scenario=="death") fake.World=fake.World with {Life=HuntLife.Dead};
            if (scenario=="safe")
            {
                fake.Monsters=new(Scope,[]);
                fake.World=fake.World with {PlayerInCombat=false,Target=NoTarget,PeaceConfirmed=true};
                await Tick();
                Check(Trace()?.Result=="moving","no premature safety label");
            }
            await Tick();
            if(scenario=="stale")
            {
                Check(Trace()==null,"do not carry an old segment into a new generation");
                continue;
            }
            var expected=scenario switch {"interrupted"=>"unknown","death"=>"died",_=>scenario};
            Check(Trace()?.Result==expected,"segment "+scenario+" "+Trace());
        }
        return chosen!;
    }
}
