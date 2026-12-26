using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Core.Inventory;
using static Wow.Core.Accounts.BehaviorSocket;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static HuntController RespawnBot(Fake game,Clock clock,FakeHuntNavigation nav,
        HuntLossModel model,bool apply,HuntActionEngine? actions=null)
    {
        game.WorldGeneration=Guid.NewGuid();
        var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,
            CombatLearningMode.Adaptive,clock,owner:Scope);
        return new HuntController(Settings with {Mode=HuntMode.Free,EnableLoot=true},game,NoOpAppLogger.Instance,
            [],[],clock,nav,actions:actions,learning:learning,collectTargets:true,targetClass:4,
            respawnModel:model,applyRespawn:apply);
    }

    private static Action PrepareRespawn(HuntController bot,Fake game,Clock live,decimal x,string action,bool applied)
    {
        var clock=new Clock();
        clock.Advance(live.GetTimestamp()-19000);
        var ctx=new HuntTrainingContext(HuntState.Explore,false,null,Owner:Scope,Respawns:bot.TrainingContext().Respawns);
        var records=new List<HuntTrainingFrame>();
        var recorder=new HuntTrainingRecorder(Scope.Player,4,"Adaptive",records.Add,()=>ctx,clock,
            policy:bot.TrainingPolicy(null));
        var generation=game.WorldGeneration;
        var spawn=FreeMonster("risk",14,x,true) with {EntryId=77,Rank=MonsterRank.Normal};
        long version=1;
        recorder.Observe(game.World,generation,version,false);
        int index=0;
        foreach (var ms in new[]{1000,1000,1000,1000,3000,3000,3000,3000,3000})
        {
            clock.Advance(ms);
            if (index==2) ctx=ctx with {LastKill=spawn.Id,ConfirmedKills=1};
            ctx=ctx with {Phase=index%2==0?HuntState.Fight:HuntState.Explore};
            recorder.Survey(new(Scope,index++<2?[spawn]:[]){Publication=++version});
            recorder.Observe(game.World,generation,++version,false);
        }
        Check(records.Last().Respawns is [{Risk:>=.6}],"warm "+action);
        return ()=>
        {
            clock.Advance(live.GetTimestamp()-clock.GetTimestamp());
            recorder.Observe(game.World,generation,++version,false);
            foreach (var row in records) row.Validate();
            Check(records.Last().RespawnActions?.Any(a=>a.Action==action && a.Applied==applied)==true,
                "record "+action+" "+applied+" "+bot.State);
        };
    }

    private static async Task ForecastReturnAsync(HuntLossModel model,bool apply)
    {
        var game=MaintenanceGame();
        game.WorldGeneration=Guid.NewGuid();
        var clock=new Clock();
        var service=new MaintenanceFake(game){Supplies=Supplies(free:0,arrows:2000)};
        service.OnService=(_,_,_)=>{
            service.Supplies=Supplies(free:5,arrows:2000);
            return Task.FromResult(new MerchantSaleResult(1,[],[],null));
        };
        var nav=new FakeHuntNavigation();
        nav.Near=(from,to,_)=>nav.NearObstacles[^1]?.Blocks(GroundRoute(from,to))==true ?
            GroundRoute(from,to,230) with {Waypoints=[new(150,35,0),new(45,35,0),Start]} : GroundRoute(from,to);
        var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,
            CombatLearningMode.Adaptive,clock,owner:Scope);
        var bot=new HuntController(Settings with {Mode=HuntMode.Free,Maintenance=new(){CleanupNpc=Merchant(3488,150)}},
            game,NoOpAppLogger.Instance,[],[],clock,nav,service,learning:learning,collectTargets:true,
            targetClass:4,respawnModel:model,applyRespawn:apply);
        await TickUntilAsync(bot,clock,()=>service.Events.Contains("close:3488"));
        PrepareRespawn(bot,game,clock,125,"return",apply);
        for (int i=0;i<12 && bot.TrainingContext().ReturnPath==null;i++)
        {
            clock.Advance(100);
            await bot.TickAsync(default);
        }
        var plan=bot.TrainingContext().ReturnPath;
        Check(plan is { Reason: "clear", Forecasts: 0, Exposed: 0 } &&
            game.Moves.Last().Route.Points.SequenceEqual([Start]) && game.World.Position.Point == Start,
            "返程不因刷新预测中断或绕行 " + apply);
    }

    internal static async Task RestAndLootRespawnAsync(HuntLossModel model)
    {
        foreach (var apply in new[]{true,false})
        {
            await ForecastReturnAsync(model,apply);
            var clock=new Clock();
            var engine=new HuntActionEngine(new RandomHuntPolicy(new Random(4)),clock);
            engine.Behavior.Apply(new((RestFrequency,100),(RestDuration,100)));
            var game=FreeGame();
            game.World=game.World with {PeaceConfirmed=true,PlayerInCombat=false};
            var nav=new FakeHuntNavigation();
            var bot=RespawnBot(game,clock,nav,model,apply,engine);
            clock.Advance(26*60000);
            await bot.TickAsync(default);
            Check(bot.State==HuntState.Resting,"start rest");
            var verify=PrepareRespawn(bot,game,clock,10,"rest",apply);
            await bot.TickAsync(default);
            verify();
            Check(apply ? game.Moves.Count==1 && game.World.Position.Point.X< -10 :
                game.Moves.Count==0 && bot.State==HuntState.Resting,"move only when enabled "+bot.State);
            var near=FreeMonster("near",15,5);
            var safe=FreeMonster("safe",15,-7);
            await VerifyNearestLootOrderAsync([near,safe],apply?[safe,near]:[near,safe],respawn:model,apply:apply);
        }
    }
}
