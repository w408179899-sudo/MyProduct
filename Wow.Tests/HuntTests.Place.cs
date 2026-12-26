using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task PlaceControllerAsync(HuntLossModel model)
    {
        foreach (var scenario in new[]{"resume","wrongOwner","wrongMap","wrongGeneration","pending"})
        {
            var first=FreeMonster("first",15,20) with {Position=new(20,4,0)};
            var other=FreeMonster("second",15,20) with {Position=new(20.5m,-4,0)};
            var threat=FreeMonster("danger",15,20,true) with {Position=new(20,21,0)};
            var game=FreeGame(first,other,threat);
            game.WorldGeneration=scenario=="wrongGeneration"?Guid.Empty:Guid.NewGuid();
            game.World=game.World with {ForwardYaw=0,PlayerHealth=new(100,100),PlayerInCombat=false,PeaceConfirmed=true};
            var clock=new Clock();
            var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,
                CombatLearningMode.Adaptive,clock,owner:Scope);
            var bot=new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[threat.Name],[],clock,
                new FakeHuntNavigation {ClearShot=true},learning:learning,collectTargets:true,targetClass:4,
                placeModel:model,applyPlace:true);
            var result=new TaskCompletionSource<PlaceEvent[]>();
            var recorded=new PlaceEvent(Guid.NewGuid(),1,scenario=="wrongMap"?Scope.Map+1:Scope.Map,
                clock.GetUtcNow().ToUnixTimeMilliseconds()-1000,new(20,4,0,0,0,0,null),"added");
            if (scenario!="pending") result.SetResult([recorded]);
            bot.ResumePlaces(scenario=="wrongOwner"?Scope with {Player=Guid.NewGuid()}:Scope,result.Task);
            await bot.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
            var actual=bot.TrainingContext();
            Check(actual.Choice!=null && actual.ChoiceId==(scenario=="resume"?other.Id:first.Id) &&
                (actual.Choice.Places?.Applied==true)==(scenario=="resume"),"controller resume "+scenario);
        }
        foreach (var mode in new[]{"enabled","disabled","expired","changed","combat"})
        {
            var first=FreeMonster("first",15,20) with {Position=new(20,4,0)};
            var other=FreeMonster("second",15,20) with {Position=new(20.5m,-4,0)};
            var threat=FreeMonster("danger",15,20,true) with {Position=new(20,21,0)};
            var game=FreeGame();
            game.WorldGeneration=Guid.NewGuid();
            game.FollowMovement=(_,_,_)=>Task.FromResult(HuntMove.Interrupted);
            game.World=game.World with {ForwardYaw=0,PlayerHealth=new(100,100),PlayerInCombat=false,PeaceConfirmed=true};
            var clock=new Clock();
            var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,
                CombatLearningMode.Adaptive,clock,owner:Scope);
            var bot=new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[threat.Name],[],clock,
                new FakeHuntNavigation {ClearShot=true},learning:learning,collectTargets:true,targetClass:4,
                placeModel:model,applyPlace:mode!="disabled");
            await bot.TickAsync(default);
            clock.Advance(1000);
            var context=bot.TrainingContext() with {Intended=first.Id,Nominated=first.Id};
            var rows=new List<HuntTrainingFrame>();
            var recorder=new HuntTrainingRecorder(Scope.Player,4,"Adaptive",rows.Add,()=>context,clock);
            recorder.Observe(game.World,game.WorldGeneration,1,false);
            recorder.Survey(new(Scope,[first,other,threat]){Publication=2});
            var target=new TargetChoice([new(0,false,false,1,0,0,20,0,true)],0,0,null,100,100,0,
                clock.GetUtcNow().ToUnixTimeMilliseconds()){Places=new([new(20,4,0,0,0,0,null)],null,0,false)};
            context=context with {ChoiceId=first.Id,Choice=target};
            recorder.Observe(game.World,game.WorldGeneration,3,false);
            clock.Advance(1200);
            recorder.Survey(new(Scope,[first with {Target=Scope.Player},threat with {Target=Scope.Player}]){Publication=4});
            context=context with {Engaged=first.Id};
            recorder.Observe(game.World,game.WorldGeneration,5,false);
            foreach (var row in rows) row.Validate();
            Check(context.Places!.Describe(game.WorldGeneration,game.World.Position.MapId,
                clock.GetUtcNow().ToUnixTimeMilliseconds(),20,4,0).Adds==1,"place from live survey");
            if (mode=="changed") game.WorldGeneration=Guid.NewGuid();
            if (mode=="combat") game.World=game.World with {PlayerInCombat=true,PeaceConfirmed=false};
            game.Monsters=new(Scope,[first,other,threat]);
            clock.Advance(mode=="expired"?901000:1200);
            await bot.TickAsync(default);
            var actual=bot.TrainingContext();
            Check(actual.Choice!=null && actual.ChoiceId==(mode=="enabled"?other.Id:first.Id) &&
                (actual.Choice.Places?.Applied==true)==(mode=="enabled"),
                "place "+mode+" "+System.Text.Json.JsonSerializer.Serialize(actual.Choice));
        }
    }
}
