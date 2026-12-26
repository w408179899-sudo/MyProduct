using System.Collections.Immutable;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task PullWaitAsync(HuntLossModel model,HuntLossModel predictor,HuntLossModel shiftModel)
    {
        foreach (var mode in new[]{"arrival","disabled","damage","stalled","extra","timeout","partial","receipt",
            "patrol","veto","unseen","unknownRank","low","unsupported","retreating","moved","extraAtMelee",
            "shift","shiftAdded","shiftDamage","shiftBlocked","shiftSession","shiftNoRoute","shiftTimeout","shiftUnsafe",
            "chain","chainLow","chainAdded","chainPartial","chainBlind","chainElite","chainChanged","chainPoints",
            "chainGeneration","chainLate","chainCastBlocked","chainStale","chainUnseen","chainMiss","chainNoReceipt","chainOut",
            "pack","packOff","packAdded","packStale","packElite","packBlind","packUnsafe","packBlocked",
            "packSession","packWrongMap","packTimeout","packDamage","packLate","packClose","packOld","packPost",
            "shiftVeto","shiftLong","shiftBlind","shiftWrongMap",
            "chainRisk","chainRiskLate","shiftRisk","shiftRiskLate","packRisk","packRiskLate",
            "waitRisk","waitRiskLate","waitRiskShadow","waitRiskExpired"})
        {
            bool riskMode=mode.Contains("Risk");
            var forecast=model with {Model=RespawnForecast.Family,
                Buckets=new() {["1/77/0"]=new(40,35,.75)}};
            bool pack=mode.StartsWith("pack",StringComparison.Ordinal);
            bool chain=mode.StartsWith("chain",StringComparison.Ordinal);
            bool shift=mode.StartsWith("shift",StringComparison.Ordinal);
            var enemy=FreeMonster("single",15,20) with {EntryId=mode=="unseen"?99u:1u,
                Rank=mode=="unknownRank" ? null : MonsterRank.Normal};
            var game=FreeGame(enemy);
            var clock=new Clock();
            var settings=SmartSettings with { HunterEnabled=false,EnableLoot=false,
                Skills=new(){ Enabled=true,Rogue=new(){Enabled=true},OpeningEnabled=true,
                    Opening=[new(2764,"投掷")],Priority=[new(1752,"邪恶攻击")] } };
            game.LastCastAcknowledged=mode!="receipt";
            game.World=game.World with { ForwardYaw=0,PlayerHealth=new(100,100),PlayerInCombat=false };
            if (chain)
            {
                settings=settings with { MonsterSnap=new() {UseLeftClick=true} };
                game.SelectionView=new(new(new System.Numerics.Vector3(-4,0,1),System.Numerics.Vector3.UnitX,
                    System.Numerics.Vector3.UnitY,System.Numerics.Vector3.UnitZ,1.22f),new(0,0,1280,720));
            }
            var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,CombatLearningMode.Adaptive,clock,owner:Scope);
            var nav=new FakeHuntNavigation{ClearShot=true};
            var bot=new HuntController(settings,game,NoOpAppLogger.Instance,[],[],clock,
                nav,learning:learning,collectTargets:true,
                targetModel:mode=="unsupported"?null:model,targetClass:4,waitForPull:mode!="disabled",pullPredictor:predictor,
                applyPull:mode is "veto" or "unseen",moveForPull:shift,shiftPredictor:shiftModel,
                respawnModel:riskMode?forecast:null,applyRespawn:mode!="waitRiskShadow",
                applyShift:mode=="shiftVeto",chainPull:chain,packMove:pack && mode!="packOff");
            var records=new List<HuntTrainingFrame>();
            var generation=Guid.NewGuid();
            var recorder=new HuntTrainingRecorder(Scope.Player,4,"Adaptive",records.Add,bot.TrainingContext,
                clock,policy:pack ? bot.TrainingPolicy(null) with { PackModel="0000111122223333" } : chain ? bot.TrainingPolicy(null) with { CapacityModel="0000111122223333",
                    FinishModel="1111222233334444" } : bot.TrainingPolicy(null));
            recorder.Observe(game.World,generation,1,false);
            await bot.TickAsync(default);
            var pick=bot.TrainingContext().Choice;
            Check(mode=="unsupported" ? pick?.Options[0].Risk==null : pick?.Options[0].Risk is <.25,
                "supported low add risk "+System.Text.Json.JsonSerializer.Serialize(pick));
            game.World=game.World with { Target=new(enemy.Id,100,true,false,enemy.Position,15) };
            game.Combat=Frame(enemy.Id) with
            {
                Keys=ImmutableDictionary<uint,string?>.Empty.Add(2764,"D4"),
                OpeningSkills=ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764,new("D4",SkillReadiness.Ready)),
                Rogue=new(105,105,0,100,100,false),TargetDistance=20,ApproachRange=4.5f
            };
            await bot.TickAsync(default);
            Check(game.Spells.SequenceEqual([2764u]),"one initial throw");
            game.Combat=game.Combat with {GameTick=150,CastingSpell=2764,CastStart=100,CastEnd=190};
            await bot.TickAsync(default);
            game.Combat=game.Combat with {GameTick=200,CastingSpell=0,GlobalCooldown=true,
                Cooldowns=[new(2764,0,0,0,0,0,133,100,1500)]};
            enemy=enemy with {Target=Scope.Player};
            game.Monsters=new(Scope,[enemy]);
            game.World=game.World with { PlayerInCombat=true,Target=game.World.Target with { Defending=true },
                PlayerHealth=new(mode=="low"?60:100,100) };
            await bot.TickAsync(default);
            game.Combat=game.Combat with {GameTick=2000,GlobalCooldown=false};
            game.FollowMovement=(_,_,_)=>Task.FromResult(HuntMove.Interrupted);
            HuntTrainingRecorder? riskRecorder=null;
            var riskFrames=new List<HuntTrainingFrame>();
            var riskClock=new Clock();
            void Warn()
            {
                game.WorldGeneration=generation;
                riskClock.Advance(clock.GetTimestamp()-(mode=="waitRiskExpired"?4000:1000));
                var ctx=new HuntTrainingContext(HuntState.Explore,false,null,Owner:Scope,Respawns:bot.TrainingContext().Respawns);
                riskRecorder=new(Scope.Player,4,"Adaptive",riskFrames.Add,()=>ctx,riskClock,policy:records[0].Policy);
                riskRecorder.Observe(game.World,generation,1,false);
                var spawn=FreeMonster("risk",15,10,true) with {EntryId=77,Rank=MonsterRank.Normal};
                long version=1;
                foreach (var i in new[]{0,1,2,3})
                {
                    riskClock.Advance(i==1?600:i==2 || i==3?200:0);
                    if (i==2) ctx=ctx with {ConfirmedKills=1,LastKill=spawn.Id};
                    ctx=ctx with {Phase=i%2==0?HuntState.Fight:HuntState.Explore};
                    riskRecorder.Survey(new(Scope,i<2?[spawn]:[]){Publication=++version});
                    riskRecorder.Observe(game.World,generation,++version,false);
                }
                Check(riskFrames.Last().Respawns is [{Risk:>=.6}],"fresh respawn forecast "+mode);
            }
            void VerifyWarning(string action,string stage)
            {
                riskClock.Advance(clock.GetTimestamp()-riskClock.GetTimestamp());
                riskRecorder!.Observe(game.World,generation,12,false);
                foreach (var f in riskFrames) f.Validate();
                var events=riskFrames.Last().RespawnActions;
                Check(events?.Any(a=>a.Action==action && a.Stage==stage && a.Applied==(mode!="waitRiskShadow"))==true,
                    "respawn guard "+mode+" "+System.Text.Json.JsonSerializer.Serialize(events));
                riskRecorder.Observe(game.World,generation,13,false);
                Check(riskFrames.Count(f=>f.RespawnActions!=null)==1,"do not repeat actions");
            }
            if (riskMode && !mode.EndsWith("Late")) Warn();
            if (pack)
            {
                enemy=enemy with {Position=new(2,0,0),Health=100,MaxHealth=100};
                var second=enemy with {Id=Guid.NewGuid(),EntryId=22,Position=new(8,0,0),
                    Rank=mode=="packElite"?MonsterRank.Elite:MonsterRank.Normal};
                var hazard=second with {Id=Guid.NewGuid(),Position=new(5,0,0),Aggressive=true,Target=Guid.Empty};
                game.Monsters=new(Scope,[enemy,second]){Publication=9};
                game.World=game.World with {Target=game.World.Target with {MaximumHealth=100,Position=enemy.Position}};
                game.Combat=game.Combat with {TargetDistance=2};
                game.WorldGeneration=generation;
                long publication=8;
                game.WorldRead=_=>{
                    game.LastWorldVersion=publication+=2;
                    return Task.FromResult(game.World);
                };
                game.CurrentPack=new(game.World,generation,mode=="packStale"?8:10,game.Monsters,
                    new(learning.ActiveBattle!.Value,"two10",3,25,25,.8,.1,1,2));
                game.CurrentMonsterRead=_=>Task.FromResult<HuntMonsters?>(game.Monsters with
                    {Publication=mode=="packOld"?9:++publication});
                if (mode=="packClose") game.Monsters=new(Scope,[enemy,second with {Position=new(4,0,0)}]);
                if (mode=="packWrongMap") nav.Local=(from,to,_)=>GroundRoute(from,to) with {MapId=999};
                if (mode=="packBlind") nav.VisibleFrom=p=>p.Point==game.World.Position.Point;
                game.FollowMovement=async (request,guard,ct)=>{
                    var end=request.Route.Points[^1];
                    if(mode=="packElite")
                    {
                        Check(bot.TrainingContext() is {LeavingDanger:true,Formation:null} && end.X<8 &&
                            Math.Pow((double)end.X-8,2)+Math.Pow((double)end.Y,2)>64,"leave elite before formation");
                        return HuntMove.Interrupted;
                    }
                    Check(end.X is >=3 and <=4.5m,"short formation route "+mode);
                    recorder.Observe(game.World,generation,12,true);
                    Check(records.Last().Formation?.Result=="moving","record attempt");
                    if (mode=="packRiskLate") Warn();
                    if (mode=="packBlocked") return HuntMove.Blocked;
                    clock.Advance(mode=="packTimeout"?1900:400);
                    if (mode=="packAdded") game.Monsters=new(Scope,[enemy,second,hazard with {Target=Scope.Player}]);
                    if (mode=="packUnsafe") game.Monsters=new(Scope,[enemy,second,hazard]);
                    if (mode=="packSession") game.WorldGeneration=Guid.NewGuid();
                    var next=game.World with {Position=Position(end),PlayerHealth=new(mode=="packDamage"?90:100,100)};
                    game.LastWorldVersion=++publication;
                    if (!await guard(next,ct)) return HuntMove.Interrupted;
                    game.World=next;
                    if (mode=="packPost") game.Monsters=new(Scope,[enemy,second with {Position=new(12,0,0)}]);
                    if (mode=="packLate") clock.Advance(2000);
                    return HuntMove.Arrived;
                };
                await bot.TickAsync(default);
                if (riskMode) VerifyWarning("pack",mode=="packRisk"?"plan":"move");
                recorder.Observe(game.World,generation,25,false);
                records.Last().Validate();
                var reason=mode switch {
                    "pack"=>"arrived","packAdded"=>"added","packUnsafe" or "packOld"=>"unsafe",
                    "packBlocked"=>"blocked","packSession" or "packRiskLate"=>"interrupted","packTimeout"=>"timeout",
                    "packDamage"=>"damaged","packClose"=>"alreadyClose","packPost"=>"unsafe","packLate"=>"timeout",_=>null};
                Check(records.Last().Formation?.Result==reason && game.Spells.Count(v=>v==2764)==1 &&
                    game.Moves.Count==(mode=="packElite"?1:reason==null || mode is "packClose" or "packOld"?0:1),
                    "formation "+mode+" "+records.Last().Formation+" "+bot.TrainingContext());
                continue;
            }
            if (chain)
            {
                var next=FreeMonster("next",15,mode=="chainOut"?40:18) with { EntryId=22,Position=new(mode=="chainOut"?40:18,3,0),
                    Rank=mode=="chainElite"?MonsterRank.Elite:MonsterRank.Normal };
                enemy=enemy with { Position=new(2,0,0) };
                game.Monsters=new(Scope,[enemy,next]);
                game.CurrentMonsterRead=_=>Task.FromResult<HuntMonsters?>(game.Monsters with {});
                game.EnforceShotGuard=true;
                game.World=game.World with { Target=game.World.Target with { Health=10,MaximumHealth=100,Position=enemy.Position } };
                var original=game.World;
                game.Combat=game.Combat with {TargetDistance=2,Rogue=new(105,105,mode=="chainPoints"?2:0,10,100,false)};
                var main=game.Combat;
                game.WorldGeneration=generation;
                game.LastWorldVersion=10;
                game.CurrentChain=mode=="chainUnseen" ? null : new(original,generation,mode=="chainStale"?9:10,learning.ActiveBattle!.Value,.1,.1);
                game.SimulateMouseMiss=mode=="chainMiss";
                if (mode=="chainBlind") game.SelectionView=null;
                var inputs=game.Inputs.Count;
                await bot.TickAsync(default);
                if (mode=="chainRisk") VerifyWarning("chain","plan");
                if (mode is "chainRisk" or "chainElite" or "chainOut" or "chainBlind" or "chainUnseen" or "chainPoints" or "chainStale")
                {
                    Check(bot.TrainingContext().Chain==null && game.Inputs.Count==inputs,"chain gate "+mode);
                    continue;
                }
                if (mode=="chainMiss")
                {
                    Check(bot.TrainingContext().Chain?.Result=="miss","chain click veto");
                    continue;
                }
                Check(bot.TrainingContext().Chain is {Result:"selecting"} && game.Inputs.Count==inputs+1,
                    "select next "+mode+" "+bot.TrainingContext()+" "+learning.AllowsChain);
                recorder.Observe(game.World,generation,10,false);
                records.Last().Validate();
                Check(records.Last().Chain is {Original:>0,Next:>0},"anonymous chain tokens");
                await bot.TickAsync(default);
                Check(game.Inputs.Count==inputs+1 && game.Spells.Count==1,"no second click on stale world");
                game.LastWorldVersion++;
                game.World=game.World with {Target=new(mode=="chainChanged"?Guid.NewGuid():next.Id,100,true,false,next.Position,15),
                    PlayerHealth=new(mode=="chainLow"?90:100,100)};
                game.Combat=main with {Target=next.Id,TargetDistance=18,PlayerLife=null,
                    PlayerHealth=new(100,100),Rogue=new(105,105,0,100,100,false),GlobalCooldown=mode=="chainCastBlocked"};
                if(mode=="chainAdded") game.Monsters=new(Scope,[enemy,next,FreeMonster("more",15,3) with {Target=Scope.Player}]);
                if(mode=="chainPartial") game.Monsters=game.Monsters with {Incomplete=true};
                if(mode=="chainGeneration") game.WorldGeneration=Guid.NewGuid();
                if(mode=="chainLate") clock.Advance(1650);
                if (mode=="chainRiskLate") Warn();
                game.LastCastAcknowledged=mode!="chainNoReceipt";
                await bot.TickAsync(default);
                if (mode=="chainRiskLate")
                {
                    VerifyWarning("chain","throw");
                    Check(bot.TrainingContext().Chain is {Sent:false,Result:"restoring"} &&
                        game.Inputs.Count==inputs+2 && game.Spells.Count==1,"restore after respawn warning");
                    game.LastWorldVersion++;
                    game.World=original;
                    game.Combat=main;
                    await bot.TickAsync(default);
                    Check(bot.TrainingContext().Chain?.Result=="restored" && game.Spells.Count==1 &&
                        bot.TrainingContext().Engaged==enemy.Id,"confirm restore and suppress second throw");
                    continue;
                }
                if (mode is not ("chain" or "chainNoReceipt"))
                {
                    Check(bot.TrainingContext().Chain is {Sent:false} && game.Spells.Count==1,"veto chain "+mode);
                    continue;
                }
                Check(bot.TrainingContext().Chain is {Result:"submitted",Sent:true} && game.Spells.Count==2,
                    "throw once "+mode+" "+bot.TrainingContext().Chain);
                clock.Advance(100);
                game.LastWorldVersion++;
                game.Combat=game.Combat with {CastingSpell=2764,GameTick=2200};
                await bot.TickAsync(default);
                clock.Advance(450);
                game.LastWorldVersion++;
                game.Combat=game.Combat with {CastingSpell=0,GameTick=2650};
                await bot.TickAsync(default);
                Check(bot.TrainingContext().Chain is {Result:"restoring",CastObserved:true} && game.Inputs.Count==inputs+2,
                    "return to original");
                await bot.TickAsync(default);
                Check(game.Inputs.Count==inputs+2 && game.Spells.Count==2,"no repeated restore or cast");
                game.LastWorldVersion++;
                game.World=original;
                game.Combat=main;
                await bot.TickAsync(default);
                recorder.Observe(game.World,generation,20,false);
                records.Last().Validate();
                Check(records.Last().Chain is {Result:"restored"} resultTrace &&
                    resultTrace.Acknowledged==(mode=="chain") && bot.TrainingContext().Engaged==enemy.Id,"confirm original target");
                continue;
            }
            if (shift)
            {
                var hazard=FreeMonster("nearby",15,0,true) with { Position=new(0,22,0),Rank=MonsterRank.Normal };
                game.Monsters=new(Scope,[enemy,hazard]);
                game.CurrentMonsterRead=_=>Task.FromResult<HuntMonsters?>(game.Monsters with {});
                if (mode=="shiftNoRoute") nav.Local=(from,to,_)=>GroundRoute(from,to) with {ThroughDoor=true};
                if (mode=="shiftLong") nav.Local=(from,to,_)=>GroundRoute(from,to) with {Waypoints=[new(30,10,0),to]};
                if (mode=="shiftBlind") nav.VisibleFrom=p=>p.Point==game.World.Position.Point;
                if (mode=="shiftWrongMap") nav.Local=(from,to,_)=>GroundRoute(from,to) with {MapId=999};
                game.FollowMovement=async (request,guard,ct)=>
                {
                    var end=request.Route.Points[^1];
                    if (mode=="shiftRisk")
                    {
                        Check(bot.TrainingContext().Shift==null,"optional shift must be skipped");
                        return HuntMove.Interrupted;
                    }
                    Check(end.Y<0,"move away from nearby aggressor "+mode);
                    recorder.Observe(game.World,generation,2,true);
                    Check(records.Last().Shift?.Result=="moving","observe shift before result");
                    clock.Advance(mode=="shiftTimeout"?1900:400);
                    if (mode=="shiftRiskLate") Warn();
                    if (mode=="shiftBlocked") return HuntMove.Blocked;
                    if (mode=="shiftAdded") game.Monsters=new(Scope,[enemy,hazard with {Target=Scope.Player}]);
                    if (mode=="shiftUnsafe") game.Monsters=new(Scope,[enemy,hazard with {Position=end}]);
                    var next=game.World with { Position=Position(end),PlayerHealth=new(mode=="shiftDamage"?80:100,100),
                        Session=mode=="shiftSession" ? Scope with { Map=2 } : Scope };
                    if (!await guard(next,ct)) return HuntMove.Interrupted;
                    game.World=next;
                    return HuntMove.Arrived;
                };
            }
            await bot.TickAsync(default);
            if (mode is "waitRisk" or "waitRiskShadow" or "shiftRisk" or "shiftRiskLate")
            {
                VerifyWarning(shift?"shift":"wait",mode=="shiftRiskLate"?"move":"plan");
                if (mode=="shiftRiskLate")
                    Check(bot.TrainingContext().Shift?.Result=="interrupted","stop shift in progress");
                else if (mode=="waitRiskShadow")
                    Check(bot.TrainingContext().Pull?.Result=="waiting","shadow guard leaves hold alone");
                else Check(bot.TrainingContext() is {Pull:null,Shift:null} && game.Spells.Count==1,"skip hold and shift");
                continue;
            }
            recorder.Observe(game.World,generation,shift?3:2,false);
            records.Last().Validate();
            if (shift)
            {
                var outcome=records.Last().Shift;
                var reason=mode switch { "shift"=>"arrived","shiftAdded"=>"added","shiftDamage"=>"damaged",
                    "shiftSession"=>"interrupted","shiftBlocked"=>"blocked","shiftTimeout"=>"timeout",
                    "shiftVeto"=>"veto","shiftNoRoute" or "shiftLong" or "shiftBlind" or "shiftWrongMap"=>null,_=>"unsafe" };
                Check(outcome?.Result==reason && game.Spells.Count(v=>v==2764)==1 &&
                    game.Moves.Count==(reason is null or "veto"?0:1),"shift result "+mode+" "+outcome+" "+bot.TrainingContext());
                if (mode=="shift")
                {
                    Check(outcome!.ToMargin>outcome.FromMargin+2,"safer destination");
                    clock.Advance(80);
                    await bot.TickAsync(default);
                    Check(bot.TrainingContext().Pull?.Result=="waiting" && game.Moves.Count==1,
                        "start hold after arriving without a second shift");
                }
                if (reason is null or "veto") Check(records.Last().Pull?.Result=="waiting","fallback at safe origin");
                continue;
            }
            if (mode=="veto")
            {
                Check(records.Last().Pull is { Result:"veto",PredictedFailure:>=.6,Support:25 } &&
                    game.Moves.Count>0,"learned veto resumes ordinary pursuit");
                continue;
            }
            if (mode is "disabled" or "receipt" or "unsupported" or "low" or "unknownRank")
            {
                Check(bot.TrainingContext().Pull==null && game.Moves.Count>0,"normal pursuit "+mode);
                continue;
            }
            Check(bot.TrainingContext().Pull is {Result:"waiting"} && game.Moves.Count==0,
                "hold safe position "+mode+" "+bot.TrainingContext());
            if (mode=="waitRiskExpired") continue;
            Check(mode=="unseen" ? records.Last().Pull is { Support:0,PredictedFailure:null } :
                records.Last().Pull is { Support:25,PredictedFailure:>=.6 },"shadow and unknown support");
            clock.Advance(mode switch { "timeout"=>2500,"stalled"=>650,_=>400 });
            decimal x=mode switch { "arrival" or "unseen" or "extraAtMelee"=>2,"stalled"=>20,"retreating"=>22,_=>17 };
            enemy=enemy with {Position=new(x,0,0)};
            var other=FreeMonster("incoming",15,10,true) with {Target=mode is "extra" or "extraAtMelee" ? Scope.Player : Guid.Empty};
            game.Monsters=new(Scope,mode is "extra" or "patrol" or "extraAtMelee" ? [enemy,other] : [enemy]) { Incomplete=mode=="partial" };
            if (mode=="moved") game.World=game.World with { Position=Position(new(1,0,0)) };
            game.World=game.World with { PlayerHealth=new(mode=="damage"?90:100,100),Target=game.World.Target with {Position=enemy.Position} };
            game.Combat=game.Combat with {GameTick=2600,TargetDistance=(float)x};
            if (mode=="waitRiskLate") Warn();
            await bot.TickAsync(default);
            var result=bot.TrainingContext().Pull!;
            if (mode=="waitRiskLate")
            {
                VerifyWarning("wait","watch");
                Check(result.Result=="interrupted","leave optional wait");
                continue;
            }
            recorder.Observe(game.World,generation,3,false);
            records.Last().Validate();
            Check(records.Last().Pull==result && records[^2].Pull?.Id==result.Id,"paired wait result "+mode+" "+result);
            var expected=mode switch { "arrival" or "unseen"=>"arrived","timeout"=>"timeout",
                "stalled" or "retreating"=>"stopped",_=>"unsafe" };
            Check(result.Result==expected && game.Spells.Count(v=>v==2764)==1,"finish "+mode+" "+result);
        }
    }
}
