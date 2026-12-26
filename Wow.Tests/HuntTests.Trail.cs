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
    private static async Task TrailControllerAsync(HuntLossModel model)
    {
        foreach (var mode in new[]{"enabled","disabled","stale","respawn","after","renewed"})
        {
            var fake=FreeGame();
            var clock=new Clock();
            fake.WorldGeneration=Guid.NewGuid();
            fake.World=fake.World with {PeaceConfirmed=true,PlayerInCombat=false,PlayerHealth=new(100,100)};
            long publication=0;
            fake.WorldRead=_=>{fake.LastWorldVersion=++publication;return Task.FromResult(fake.World);};
            fake.MonsterRead=_=>Task.FromResult(fake.Monsters with {Publication=++publication});
            fake.FollowMovement=(_,_,_)=>Task.FromResult(HuntMove.Interrupted);
            var nav=new FakeHuntNavigation();
            var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,
                CombatLearningMode.Adaptive,clock,owner:Scope);
            var bot=new HuntController(Settings with {Mode=HuntMode.Free},fake,NoOpAppLogger.Instance,
                [],[],clock,nav,learning:learning,escapeEnabled:true,collectTargets:true,
                targetClass:4,trailModel:model,applyTrail:mode!="disabled");
            foreach (var y in new[]{16,12,8,4})
            {
                fake.World=fake.World with {Position=Position(new(0,y,0))};
                await bot.TickAsync(default);
                clock.Advance(800);
            }
            var first=FreeMonster("first",15,2,true) with {Position=new(2.5m,-2,0),Target=Scope.Player,Rank=MonsterRank.Normal};
            var second=first with {Id=Guid.NewGuid(),Position=new(3.5m,-3,0)};
            var addition=first with {Id=Guid.NewGuid(),Position=new(0,17,0),Target=Guid.Empty};
            fake.World=fake.World with {Position=Position(Start),PeaceConfirmed=false,PlayerInCombat=true,PlayerHealth=new(30,100)};
            ConfirmTarget(fake,first);
            fake.World=fake.World with {Target=fake.World.Target with {Defending=true}};
            int surveys=0;
            fake.CurrentMonsterRead=_=>{
                surveys++;
                var renewed=mode=="renewed" && surveys>1;
                var units=mode=="respawn" || mode=="after" && surveys>1 ?
                    new[]{first,second,addition} : new[]{first,second};
                return Task.FromResult<HuntMonsters?>(new(Scope,units)
                    {Publication=mode=="stale" && surveys>1 ? 1 : ++publication,Incomplete=renewed});
            };
            nav.Local=(from,to,_)=>to.X < -17 ? GroundRoute(from,new(-18,0,0)) :
                to.Y>17 ? GroundRoute(from,new(0,18,0)) : null;
            int moves=fake.Moves.Count;
            await bot.TickAsync(default);
            var trace=bot.TrainingContext().Retreat?.Trail;
            if (mode is "after" or "stale" or "renewed")
                Check(fake.Moves.Count==moves && trace==null,"cancel stale or newly unsafe trail "+mode);
            else
                Check(fake.Moves.Count==moves+1 &&
                    (fake.Moves.Last().Route.Points[^1].Y>17)==(mode=="enabled") &&
                    (trace?.Switched==true)==(mode=="enabled"),"controller trail "+mode+" "+trace);
        }
    }

    internal static void VerifyTrail(string db,string file,Action<HuntTrainingFrame[]> write,
        HuntTrainingFrame seed,RetreatEvent safe)
    {
        VerifyLegs(db+".legs",file,write,seed,safe);
        var plain=new TrailOption(9,0,false,null,18);
        var cleared=plain with {Covered=8,Cleared=true,AgeMs=6000};
        var walked=cleared with {Cleared=false};
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,true,false,false,seed.ShadowModel);
        HuntTrainingFrame[] Sample(TrailDecision choice,bool failed,HuntPolicy preferences)
        {
            var flight=safe with {Id=Guid.NewGuid(),Result="running",Legs=0,DurationMs=0,Pursuers=2};
            var first=seed with {Run=Guid.NewGuid(),Mode="Adaptive",ClassId=4,Seq=1,Publication=1,
                Retreat=flight,Policy=preferences};
            var second=first with {Seq=2,Publication=2,At=first.At+150,Retreat=flight with {Trail=choice,Legs=1}};
            var last=first with {Seq=3,Publication=3,At=first.At+8000,Retreat=safe with {Id=flight.Id,
                Trail=choice,Legs=2,Result=failed?"timeout":"safe"}};
            return [first,second,last];
        }
        foreach (var owner in new[]{"earlier","held"})
        {
            var items=Enumerable.Range(0,40).SelectMany(i=>Sample(i%2==0
                ? new(plain,cleared,null,false) : new(cleared,null,null,false),i%2==0,policy));
            write(items.Append(seed with {Run=Guid.NewGuid(),Retreat=safe with {Id=Guid.NewGuid()}}).ToArray());
            HuntDataset.Import(db,owner,file);
        }
        var trained=HuntDataset.Train(db,"held",TrailDecision.Family,requireVariation:true);
        var model=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(trained)),TrailDecision.Family)!;
        Check(model is {Train:40,Validation:40,Buckets.Count:2},"one selected first leg per retreat, no legacy guesses");
        var game=FreeGame();
        var generation=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        var world=game.World with {PeaceConfirmed=true,PlayerInCombat=false};
        var memory=new RetreatTrail();
        var settings=MonsterAvoidanceSettings.Default;
        var empty=new HuntMonsters(Scope,[]);
        var at=Position(Start);
        var left=GroundRoute(at,new(-18,0,0));
        var up=GroundRoute(at,new(0,18,0));
        var routes=RetreatPlanner.Rank(at,[left,up],HuntMonsterObstacles.Empty,[],[new(2,-2,0)],null,null).ToArray();
        var best=routes[0];
        var mark=world with {Position=Position(new(0,12,0))};
        void Remember(bool kill)
        {
            memory=new();
            if (kill) memory.Kill(mark,mark.Position.Point,generation,now);
            foreach(int y in new[]{4,8,12,16})
                Check(memory.Observe(world with {Position=Position(new(0,y,0))},empty with {Publication=y},
                    generation,now,settings,false),"fresh peace evidence");
        }
        TrailDecision? Decide(bool apply=true) =>
            memory.Select(routes,best,now,4,30,2,model,apply).Decision;
        memory.Kill(mark,mark.Position.Point,generation,now);
        Check(Decide()==null,"kill alone is not safe");
        Remember(false);
        Check(Decide() is {Switched:false,Alternative:{Cleared:false,Support:0}},"unsupported walked trail");
        Remember(true);
        Check(Decide(false) is {Switched:false,Alternative.Cleared:true},"shadow preserves original direction");
        var decision=Decide()!;
        Check(decision is {Switched:true,Original.Risk:>.7,Alternative:{Risk:<.3,Cleared:true}} &&
            memory.Select(routes,best,now,4,30,2,model,true).Route.Route==up,
            "supported known-safe route wins among similar options");
        foreach (var rejected in new[]{routes[1] with {Crosses=true},routes[1] with {Risk=1},
            routes[1] with {Gain=best.Gain-3},routes[1] with {Route=up with {ThroughDoor=true}}})
            Check(memory.Select([best,rejected],best,now,4,30,2,model,true).Route==best,"hazards override memory");
        Check(!memory.Observe(world,empty with {Publication=16},generation,now,settings,true),"no stale survey");
        var add=FreeMonster("respawn",15,0,true) with {Rank=MonsterRank.Normal,Position=new(0,10,0)};
        memory.Observe(world,new(Scope,[add]){Publication=20},generation,now,settings,true);
        Check(Decide()==null,"respawn invalidates old clear points");
        Remember(true);
        memory.Update(world,generation,now.AddSeconds(46));
        Check(Decide()==null,"expiry");
        Remember(true);
        memory.Update(world,Guid.NewGuid(),now);
        Check(Decide()==null,"provider reset");
        Remember(true);
        memory.Observe(world,empty with {Publication=20,Incomplete=true},generation,now,settings,true);
        Check(Decide()==null,"partial survey invalidates memory");
        var pathDb=db+".paths";
        foreach(var customer in new[]{"p","q"})
        {
            write(Enumerable.Range(0,40).SelectMany(i=>Sample(i%2==0 ? new(plain,walked,null,false) :
                new(walked,null,null,false),i%2==0,policy)).ToArray());
            HuntDataset.Import(pathDb,customer,file);
        }
        var pathModel=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
            HuntDataset.Train(pathDb,"q",TrailDecision.Family))),TrailDecision.Family)!;
        TrailControllerAsync(pathModel).GetAwaiter().GetResult();
        var active=policy with {ApplyTrail=true,TrailModel=model.Revision};
        var observed=Sample(decision,false,active);
        observed[2]=observed[2] with {Run=Guid.NewGuid(),Seq=1,Publication=1};
        write(observed);
        HuntDataset.Import(db+".feedback","fresh",file);
        Check(HuntDataset.ReviewShadow(db+".feedback",model).Single(x=>x.Phase=="*") is {Labelled:1,Losses:0} &&
            HuntDataset.Performance(db+".feedback").Single() is {TrailDecisions:1,TrailSwitches:1,ClearedRoutes:1},
            "verify chosen risk and avoid duplicate legs");
        foreach (var invalid in new[]{observed[1] with {Policy=policy},
            observed[1] with {Retreat=observed[1].Retreat! with {Trail=decision with {Alternative=walked}}}})
        {
            try {invalid.Validate();throw new Exception("accepted unsupported intervention");}
            catch (InvalidDataException) {}
        }
    }
}
