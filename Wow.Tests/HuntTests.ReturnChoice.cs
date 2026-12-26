using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task VerifyReturnComparisonAsync(HuntLossModel model,HuntLossModel unrelated,HuntLossModel groups,HuntLossModel holds)
    {
        foreach (var test in new[]{"active","shadow","trial","unsupported","blocked","long","busy","late","elite","stale","disabled","group","groupReversed","groupTrial","groupBlocked","groupElite","groupThird","groupUnknown","groupOther","hold","holdClear","holdShadow","holdClose","holdTrial","holdBusy","groupHoldTrial","groupHoldOther"})
        {
            bool multi=test.StartsWith("group",StringComparison.Ordinal);
            bool hold=test.StartsWith("hold",StringComparison.Ordinal) || test.StartsWith("groupHold",StringComparison.Ordinal);
            bool trial=test is "trial" or "groupTrial" or "holdTrial" or "groupHoldTrial";
            var game=MaintenanceGame();
            game.WorldGeneration=Guid.NewGuid();
            game.World=game.World with {PeaceConfirmed=true,PlayerInCombat=false};
            var clock=new Clock();
            var service=new MaintenanceFake(game){Supplies=Supplies(free:0,arrows:2000)};
            var unit=FreeMonster("blocker",10,test=="holdClose"?110:105,true) with {Rank=test=="elite"?MonsterRank.Elite:MonsterRank.Normal};
            service.OnService=(_,_,_)=>{
                service.Supplies=Supplies(free:5,arrows:2000);
                var other=FreeMonster("second",10,85,true) with {
                    Rank=test=="groupElite"?MonsterRank.Elite:MonsterRank.Normal,
                    Level=test=="groupUnknown"?null:10};
                var third=FreeMonster("third",10,95,true) with {Rank=MonsterRank.Normal};
                game.Monsters=new(Scope,test switch {
                    "groupReversed"=>[other,unit],
                    "groupThird"=>[unit,other,third],
                    _=>multi?[unit,other]:[unit]
                });
                if (test is "busy" or "holdBusy") game.World=game.World with {PeaceConfirmed=false};
                return Task.FromResult(new MerchantSaleResult(1,[],[],null));
            };
            var nav=new FakeHuntNavigation();
            int attempts=0;
            nav.Near=(from,to,_)=>{
                var normal=GroundRoute(from,to);
                if (to!=Start || nav.NearObstacles[^1]?.Blocks(normal)!=true) return normal;
                if (!nav.NearObstacles[^1]!.Circles.Any(c=>c.Predicted))
                    return normal with {Length=220,Waypoints=[new(150,55,0),new(50,55,0),Start]};
                attempts++;
                if (test=="groupBlocked")
                    return normal with {Length=225,Waypoints=[new(150,-55,0),new(105,-55,0),new(85,-14,0),Start]};
                if (test=="blocked") return normal;
                if (test=="late") clock.Advance(800);
                if (test=="stale") game.WorldGeneration=Guid.NewGuid();
                return normal with {Length=test=="long"?300:225,Waypoints=[new(150,-55,0),new(50,-55,0),Start]};
            };
            var mode=test is "shadow" or "holdShadow"?CombatLearningMode.Shadow:CombatLearningMode.Adaptive;
            var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,mode,clock,owner:Scope);
            var bot=new HuntController(Settings with {Mode=HuntMode.Free,Maintenance=new(){CleanupNpc=Merchant(3488,150)}},
                game,NoOpAppLogger.Instance,[],[],clock,nav,service,learning:learning,collectTargets:test!="disabled",
                targetClass:4,returnModel:test=="unsupported"?unrelated:trial?null:hold?holds:multi && test!="groupOther"?groups:model,
                returnTrial:trial,applyReturn:true,compareReturnWait:hold);
            await TickUntilAsync(bot,clock,()=>bot.TrainingContext().ReturnPath!=null);
            var selection=bot.TrainingContext().ReturnPath!;
            Check(selection.Choice is null && selection.Reason == "clear" && attempts == 0 &&
                game.Moves.Count == 2 && game.World.Position.Point == Start &&
                game.Moves.Last().Route.Points.SequenceEqual([Start]),
                "返程模型不应改变地形路线或延迟回到挂机点 " + test);
            var records=new List<HuntTrainingFrame>();
            var recorder=new HuntTrainingRecorder(Scope.Player,4,mode.ToString(),records.Add,bot.TrainingContext,clock,
                policy:bot.TrainingPolicy(null));
            recorder.Observe(game.World,game.WorldGeneration,1,false);
            Check(HuntTrainingFrame.Unpack(records.Single().Pack()).ReturnPath==selection,"record choice "+test);
        }
    }
}
