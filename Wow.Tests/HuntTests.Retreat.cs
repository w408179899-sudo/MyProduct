using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static async Task RetreatPotionsAsync()
    {
        foreach (var test in new[]{"prior","refused","heal","late","stale","bag","food","mana","off","cast","recovered","wrong","partial","peace","notReady"})
        {
            var rule=new CareRule(test=="mana"?CareSubject.PlayerMana:CareSubject.PlayerHealth,
                test=="off"?CareTiming.AfterCombat:test=="prior"?CareTiming.Always:CareTiming.InCombat,test switch
                {
                    "bag"=>CarePotion with {Key=""},
                    "food"=>CarePotion with {Method=CareMethod.Food},
                    _=>CarePotion
                },RepeatSeconds:2);
            var a=FreeMonster("a",15,2,true) with {Target=Scope.Player};
            var b=FreeMonster("b",15,4,true) with {Target=Scope.Player};
            var game=FreeGame(a,b);
            ConfirmTarget(game,a);
            game.World=game.World with {PlayerHealth=new(30,100),PlayerInCombat=true};
            game.Monsters=new(Scope,[a,b]){Publication=2,Incomplete=test=="partial"};
            game.WorldGeneration=Guid.NewGuid();
            game.LastWorldVersion=1;
            var care=CareFrame(test!="peace");
            game.Care=care with {Casting=test=="cast",Player=care.Player with {
                Id=test=="wrong"?Guid.NewGuid():Scope.Player,Health=new(test=="recovered"?90:30,100)},
                ReadyKeys=test=="notReady"?care.ReadyKeys.Clear():care.ReadyKeys};
            var clock=new Clock();
            var bot=new HuntController(Settings with {Mode=HuntMode.Free,Care=new(){Rules=[rule]}},
                game,NoOpAppLogger.Instance,[],[],clock,new FakeHuntNavigation(),escapeEnabled:true);
            game.CareAccepted=test!="refused";
            if (test=="prior")
            {
                var attack=game.World;
                var enemies=game.Monsters;
                game.World=attack with {PlayerInCombat=false,Target=NoTarget,PeaceConfirmed=true};
                game.Care=game.Care with {InCombat=false};
                game.Monsters=new(Scope,[]){Publication=2};
                await bot.TickAsync(default);
                Check(game.CareActions.Count==1,"ordinary potion before retreat");
                clock.Advance(500);
                game.World=attack;
                game.Care=game.Care with {InCombat=true};
                game.LastWorldVersion=3;
                game.Monsters=enemies with {Publication=4};
            }
            await bot.TickAsync(default);
            if (test is "refused" or "prior")
            {
                Check(game.Moves.Count==1 && game.CareActions.Count==1 &&
                    (test=="prior"?bot.TrainingContext().Retreat?.Potion==null:
                        bot.TrainingContext().Retreat?.Potion is {Sent:false,Rise:null}),"escape potion "+test);
                if (test=="refused")
                {
                    clock.Advance(2400);
                    game.LastWorldVersion=3;
                    game.Monsters=game.Monsters with {Publication=4};
                    await bot.TickAsync(default);
                    Check(game.Moves.Count==2 && game.CareActions.Count==1,"do not retry refused input");
                }
                continue;
            }
            var sent=test is "heal" or "late" or "stale";
            Check(game.Moves.Count==1 && game.CareActions.Count==(sent?1:0) &&
                (bot.TrainingContext().Retreat?.Potion is {Sent:true,Rise:null})==sent,"escape potion "+test);
            if (!sent) continue;
            clock.Advance(test=="late"?4200:2400);
            game.World=game.World with {PlayerHealth=new(41,100)};
            game.LastWorldVersion=test=="stale"?2:3;
            game.Monsters=game.Monsters with {Publication=4};
            await bot.TickAsync(default);
            Check(game.Moves.Count==2 && game.CareActions.Count==1 &&
                bot.TrainingContext().Retreat?.Potion?.Rise==(test=="heal"?11d:(double?)null),"single attempt "+test);
        }
    }

    internal static async Task RetreatAsync(HuntLossModel? predictor = null)
    {
        await RetreatPotionsAsync();
        var origin = Position(Start);
        var guard=Guid.NewGuid();
        var unavoidable=new HashSet<Guid>{guard};
        var watch=new RetreatPursuit();
        HuntRoutePoint[] path=[new(-18,0,0)];
        Check(!watch.CutOff([(guard,new(-8,0,0))],unavoidable,Start,path,0) &&
            !watch.CutOff([(guard,new(8,0,0))],unavoidable,Start,path,0) &&
            watch.CutOff([(guard,new(-8,0,0))],unavoidable,Start,path,0) &&
            watch.Snapshot.CutOff==1,"allow unavoidable route only until the pursuer moves away");
        var left = GroundRoute(origin,new(-18,0,0));
        var up = GroundRoute(origin,new(0,18,0));
        var best = RetreatPlanner.Choose(origin,[left,up],HuntMonsterObstacles.Empty,
            [new(Start,40,3,false),new(new(-9,0,0),3,3,true)],[new(2,0,0)],null,null);
        Check(best is { Risk:1 } && best.Value.Route == up,"all options dangerous, avoid crossing the elite");
        foreach (var scenario in new[] { "cross","contact","redirect","drop","danger","safe", "off", "healthy", "blocked", "death", "add", "timeout",
            "pet", "partial", "session", "renewed", "clone", "overlap", "missingPet", "petChanged", "maximum", "unresolved", "damage", "generation", "staleTimeout" })
        {
            var a = FreeMonster("a",15,2,true) with { Target=Scope.Player };
            var b = FreeMonster("b",15,4,true) with { Target=Scope.Player };
            var game = FreeGame(a,b);
            ConfirmTarget(game,a);
            game.World = game.World with { PlayerHealth=new(scenario == "healthy" ? 90 : 30,100),
                PlayerInCombat=true, Target=game.World.Target with { Defending=true } };
            game.WorldGeneration=Guid.NewGuid();
            game.LastWorldVersion = 1;
            var clock = new Clock();
            var nav = new FakeHuntNavigation();
            if (scenario == "blocked") nav.Local = (_,_,_) => null;
            if (scenario is "blocked" or "safe")
                game.Monsters=new(Scope,[a with {Rank=MonsterRank.Normal},b with {Rank=MonsterRank.Normal}]){Publication=2};
            var bot = new HuntController(Settings with { Mode=HuntMode.Free },game,NoOpAppLogger.Instance,
                [],[],clock,nav,escapeEnabled:scenario != "off",retreatModel:predictor,collectTargets:true);
            if (scenario == "add")
                game.FollowMovement = async (_,keep,token) =>
                {
                    clock.Advance(500);
                    game.Monsters = new(Scope,[a,b,FreeMonster("add",15,-3,true) with { Target=Scope.Player }]);
                    Check(!await keep(game.World,token),"new pursuer requires replanning");
                    return HuntMove.Interrupted;
                };
            if (scenario is "cross" or "contact" or "redirect" or "drop" or "danger")
            {
                var pet=Guid.NewGuid();
                var prior=b with {Target=pet};
                game.World=game.World with {HasActivePet=true,LocalPets=[new(pet,b.Id)]};
                game.Monsters=new(Scope,[a,prior]){Publication=2};
                game.FollowMovement=async (_,keep,token)=>
                {
                    clock.Advance(500);
                    game.LastWorldVersion=3;
                    game.Monsters=new(Scope,[a,b]){Publication=2};
                    Check(await keep(game.World,token),"duplicate publication cannot prove redirect");
                    clock.Advance(500);
                    game.Monsters=scenario switch
                    {
                        "cross"=>new(Scope,[a,prior with {Position=new(-8,0,0)}]){Publication=4},
                        "contact"=>new(Scope,[a]){Publication=4,Contacts=[new(b.Id,new(-8,0,0),pet)]},
                        "redirect"=>new(Scope,[a,b]){Publication=4},
                        "danger"=>new(Scope,[a,prior,FreeMonster("guard",16,-10,true) with {Aggressive=true}]){Publication=4},
                        _=>new(Scope,[a,prior]){Publication=4}
                    };
                    if (scenario=="drop") game.World=game.World with {PlayerHealth=new(20,100)};
                    Check(!await keep(game.World,token),scenario+" interrupt escape");
                    return HuntMove.Interrupted;
                };
                await Tick();
                Check(Event()?.Pursuit is {OnPet:1} stats && (scenario switch
                {
                    "redirect"=>stats.Redirected==1,
                    "drop"=>stats.DamageStops==1,
                    "danger"=>stats.RiskStops==1,
                    _=>stats.CutOff==1
                }),scenario+" pursuit stats");
                continue;
            }
            async Task Tick(int ms = 800)
            {
                clock.Advance(ms);
                await bot.TickAsync(default);
            }
            RetreatEvent? Event() => bot.TrainingContext().Retreat;
            await Tick();
            if (scenario is "healthy" or "off")
            {
                Check(Event() == null,scenario);
                continue;
            }
            Check(Event() is { Result:"running",Initial:2 },scenario+" start");
            if (scenario=="safe")
                Check(Event()?.FirstPlan is {Complete:true,Viable:>0,ClearSeparation:>0,MinimumRisk:0},"first retreat routes");
            if (scenario == "blocked")
            {
                var first=Event()?.FirstPlan;
                Check(first is {Complete:true,Planned:16,Viable:0,MinimumRisk:null},"no viable retreat");
                await Tick();
                await Tick();
                await Tick();
                Check(Event() is { Result:"stuck",Blocked:3 } && Event()?.FirstPlan==first,"bounded retries");
                continue;
            }
            if (scenario == "add")
            {
                Check(Event() is { Distinct:3 },"record unexpected add");
                continue;
            }
            Check(game.Inputs.Count==0 && game.Spells.Count==0 && game.LootActions.Count==0 &&
                game.CareActions.Count==0 && game.PetSummonKeys.Count==0 && bot.TrainingContext().Engaged==Guid.Empty &&
                bot.TrainingContext().Nominated==Guid.Empty,"movement owns retreat tick");
            Check(game.Moves.Single().Route.Points[^1].X < -15,"flee away from attackers");
            if (scenario == "death")
            {
                game.World = game.World with { Life=HuntLife.Dead };
                await Tick();
                Check(Event() is { Result:"died",MinimumHealth:0 },"death");
                continue;
            }
            if (scenario == "timeout")
            {
                await Tick(46000);
                Check(Event()?.Result == "timeout","bounded flight");
                continue;
            }
            game.LastWorldVersion++;
            await Tick();
            Check(Event()?.Legs == 2 && game.Moves.Last().Route.Points[^1].X < -30,"continue escape");
            game.LastWorldVersion=10;
            game.Monsters = new(Scope,[]){Publication=11};
            game.World = game.World with { PlayerInCombat=false, Target=NoTarget, PeaceConfirmed=true };
            if (scenario=="petChanged")
                game.World=game.World with {HasActivePet=true,LocalPets=[new(Guid.NewGuid(),Guid.Empty,false)]};
            await Tick();
            if (scenario is "clone" or "overlap" or "missingPet" or "petChanged" or "maximum" or "unresolved" or "damage" or "generation" or "staleTimeout")
            {
                int moves=game.Moves.Count;
                if (scenario=="generation") game.WorldGeneration=Guid.NewGuid();
                if (scenario=="damage")
                {
                    game.World=game.World with {PlayerHealth=new(18,100)};
                    game.LastWorldVersion=12;
                    await Tick(100);
                    game.World=game.World with {PlayerHealth=new(30,100)};
                }
                if (scenario=="maximum") game.World=game.World with {PlayerHealth=new(30,120)};
                if (scenario=="missingPet") game.World=game.World with {HasActivePet=true};
                if (scenario=="petChanged") game.World=game.World with {LocalPets=[new(Guid.NewGuid(),Guid.Empty,false)]};
                game.LastWorldVersion=scenario=="overlap"?11:14;
                game.Monsters=new(Scope,[]){Publication=scenario is "clone" or "staleTimeout"?11:15,
                    Contacts=scenario=="unresolved"?[new(Guid.NewGuid(),new(150,0,0),null)]:[]};
                await Tick(scenario=="staleTimeout"?3100:800);
                if(scenario=="generation") Check(Event()==null,"invalidate prior retreat");
                else Check(Event()?.Result==(scenario=="staleTimeout"?"unknown":"running") &&
                    Event()?.Clearance==null && game.Moves.Count==moves,"reject unconfirmed calm "+scenario);
                continue;
            }
            if (scenario is "pet" or "partial" or "session" or "renewed")
            {
                if (scenario == "pet")
                    game.World = game.World with { LocalPets=[new(Guid.NewGuid(),a.Id,InCombat:true)], PeaceConfirmed=false };
                if (scenario == "session")
                    game.World = game.World with { Session=Scope with { Player=Guid.NewGuid() } };
                game.Monsters = new(game.World.Session,scenario == "renewed" ? [a] : []) { Incomplete=scenario == "partial" };
                game.LastWorldVersion++;
                await Tick();
                Check(scenario == "session" ? Event() == null : Event()?.Result == "running",scenario);
                if (scenario == "pet") Check(Event()?.PetCombat == true,"pet still fighting");
                if (scenario == "renewed") Check(Event()?.Pursuers == 1,"one pursuer returned");
                continue;
            }
            game.Monsters = new(Scope,[]){Publication=12};
            await Tick(300);
            Check(Event()?.Result == "running","unchanged world version");
            game.Monsters=new(Scope,[]){Publication=15};
            game.LastWorldVersion=14;
            game.World = game.World with { PlayerHealth=new(20,100) };
            await Tick();
            game.LastWorldVersion++;
            await Tick();
            Check(Event()?.Result == "running","unchanged survey after further loss");
            game.LastWorldVersion=16;
            game.Monsters = new(Scope,[]){Publication=17};
            await Tick();
            Check(Event() is { Result:"safe",MinimumHealth:20, Legs:2,Clearance:{FirstWorld:14,FirstSurvey:15,LastWorld:16,LastSurvey:17} },"confirmed disengagement");
            Check(Event()?.Model == predictor?.Revision &&
                Event()?.PredictedFailure == predictor?.RetreatRisk(30,2) &&
                Event()?.Estimate==predictor?.EstimateRetreat(30,2),"prediction frozen before damage");
            var rows=new List<HuntTrainingFrame>();
            var recorder=new HuntTrainingRecorder(Scope.Player,4,"Shadow",rows.Add,bot.TrainingContext,clock,
                policy:bot.TrainingPolicy(null));
            recorder.Observe(game.World,game.WorldGeneration,18,false);
            var recorded=HuntTrainingFrame.Unpack(rows.Single().Pack());
            var proof=recorded.Retreat!.Clearance!;
            foreach(var invalid in new RetreatClearance?[]{null,proof with {LastWorld=11},proof with {LastSurvey=18},
                proof with {QuietMs=699},proof with {QuietMs=3001}})
            {
                try {(recorded with {Retreat=recorded.Retreat with {Clearance=invalid}}).Validate();
                    throw new Exception("invalid clearance proof");}
                catch(InvalidDataException){}
            }
            game.LastWorldVersion=19;
            game.Monsters=new(Scope,[FreeMonster("tempting",15,-40)]){Incomplete=true,Publication=20};
            await Tick();
            Check(bot.TrainingContext().Nominated==Guid.Empty && game.Inputs.Count==0 &&
                game.LootActions.Count==0 && game.CareActions.Count==0,"hold on incomplete recovery survey");
            game.LastWorldVersion=21;
            game.Monsters=new(Scope,[a,b]){Publication=22};
            game.World=game.World with {PlayerInCombat=true,PeaceConfirmed=false};
            await Tick();
            Check(Event() is {Result:"running"} renewed && renewed.Id!=recorded.Retreat.Id,
                "returning pursuers override recovery cooldown");
        }
    }
}
