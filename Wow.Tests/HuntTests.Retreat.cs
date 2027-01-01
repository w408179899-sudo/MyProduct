using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FlightReplay(int hp,int enemy,int maximum,int count,bool flee)
    {
        var mobs=Enumerable.Range(0,count).Select(i=>FreeMonster("enemy"+i,7,2+i,true) with
            {Target=Scope.Player,Rank=MonsterRank.Normal}).ToArray();
        var game=FreeGame(mobs);
        ConfirmTarget(game,mobs[0]);
        game.World=game.World with {PlayerLevel=7,PlayerHealth=new(hp,167),PlayerInCombat=true,
            Target=game.World.Target with {Defending=true,Level=7,Health=enemy,MaximumHealth=maximum}};
        game.WorldGeneration=Guid.NewGuid();
        game.LastWorldVersion=1;
        game.Monsters=new(Scope,mobs){Publication=2};
        var clock=new Clock();
        var bot=new HuntController(Settings with {Mode=HuntMode.Free},game,NoOpAppLogger.Instance,
            [],[],clock,new FakeHuntNavigation(),escapeEnabled:true);
        await bot.TickAsync(default);
        Check((bot.TrainingContext().Retreat!=null)==flee,$"flight {hp} vs {enemy}/{maximum} count={count}");
        if(flee) Check(game.Moves.Count>0,"immediate escape");
    }

    // Published health changes near the three 2026-12-27 incidents. Times are
    // relative to the old escape command. These fixtures don't simulate server hits.
    internal static void FlightSeries()
    {
        var a=FreeMonster("a",7,2,true) with {Target=Scope.Player,Rank=MonsterRank.Normal};
        var game=FreeGame(a);
        ConfirmTarget(game,a);
        var survey=new HuntMonsters(Scope,[a]);
        FightEstimate Replay(int maximum,params (int Ms,int Hp,int Enemy)[] samples)
        {
            var race=new CombatRace();
            foreach(var (ms,hp,enemy) in samples)
            {
                var frame=game.World with {PlayerLevel=7,PlayerHealth=new(hp,167),PlayerInCombat=true,
                    Target=game.World.Target with {Defending=true,Eligible=true,Position=a.Position,Health=enemy,
                        MaximumHealth=maximum}};
                race.Evaluate(frame,survey,DateTimeOffset.UnixEpoch.AddMilliseconds(ms),4,null);
            }
            return race.Last!;
        }
        var first=Replay(137,(-7763,70,50),(-6751,70,50),(-5622,70,44),(-4503,70,37),
            (-3379,60,31),(-2255,47,31),(-1150,47,25),(-20,36,19));
        Check(first.Action!="leave","09:36 single enemy still losing health "+first);
        var second=Replay(156,(-11500,80,62),(-10200,80,57),(-9100,80,28),(-8000,80,23),
            (-6430,65,18),(-5415,65,12));
        Check(second.Action=="finish","09:42 opening to finish before long diversion "+second);
        var third=Replay(137,(-9739,53,137));
        Check(third.Action=="leave","09:44 new full-health threat "+third);
    }

    internal static void DuelReplay(int sample)
    {
        // Health transitions from the worker on 2026-12-27, ms since first estimate.
        (int Ms,int Hp,int Enemy)[] changes=sample switch
        {
            0=>[(0,159,122),(1449,159,104),(1829,147,104),(2813,147,89),(3178,147,83),
                (4956,147,78),(5917,135,78),(9730,135,78)],
            1=>[(0,167,137),(704,157,137),(2142,157,119),(2957,146,119),(3458,146,108),
                (3855,146,103),(4745,146,90),(5172,134,90),(5692,134,84),(6673,124,84),
                (8769,112,84),(9319,112,84)],
            _=>[(0,167,129),(2735,156,129),(3068,156,129)]
        };
        var mob=FreeMonster("duel",7,2,true) with {Target=Scope.Player,Rank=MonsterRank.Normal};
        var game=FreeGame(mob);
        ConfirmTarget(game,mob);
        var race=new CombatRace();
        var survey=new HuntMonsters(Scope,[mob]);
        foreach(var ms in Enumerable.Range(0,changes[^1].Ms/150+1).Select(i=>i*150)
            .Concat(changes.Select(x=>x.Ms)).Distinct().Order())
        {
            var (_,hp,enemy)=changes.Last(x=>x.Ms<=ms);
            var frame=game.World with {PlayerLevel=7,PlayerHealth=new(hp,167),PlayerInCombat=true,
                Target=game.World.Target with {Defending=true,Position=mob.Position,Health=enemy,MaximumHealth=137}};
            var decision=race.Evaluate(frame,survey,DateTimeOffset.UnixEpoch.AddMilliseconds(ms),4,null);
            Check(decision?.Action=="fight",$"duel {sample} {ms}ms {hp} vs {enemy}: {decision}");
        }
    }

    internal static void FlightPrediction()
    {
        var race=new CombatRace();
        var a=FreeMonster("a",7,2,true) with {Target=Scope.Player,EntryId=77,Rank=MonsterRank.Normal};
        var view=new HuntMonsters(Scope,[a]);
        var game=FreeGame(a);
        ConfirmTarget(game,a);
        HuntWorld Scene(int hp,int enemy) => game.World with {PlayerLevel=7,PlayerHealth=new(hp,100),
            PlayerInCombat=true,Target=game.World.Target with {Defending=true,Position=a.Position,Health=enemy,MaximumHealth=100}};
        FightEstimate? At(double seconds,int hp,int enemy) =>
            race.Evaluate(Scene(hp,enemy),view,DateTimeOffset.UnixEpoch.AddSeconds(seconds),4,null);
        Check(At(0,100,100)?.Action=="fight","healthy start");
        Check(At(1.5,90,100)?.Action=="fight","one ordinary opening hit");
        Check(At(2,64,100)?.Action=="leave","burst despite healthy start");
        race.Reset();
        At(0,100,100);
        At(2,90,100);
        At(4,90,100);
        Check(At(6,90,100)?.Action=="fight","one hit followed by no further damage");
        race.Reset();
        At(0,100,100);
        Check(At(2,70,45)?.Action=="fight","burst with clear damage advantage");
        race.Reset();
        At(0,100,22);
        Check(At(2,70,11)?.Action=="finish","enough time for the last hit despite burst");
        race.Reset();
        At(0,100,100);
        At(2,92,100);
        At(4,84,97);
        Check(At(4,84,97)?.Action=="fight","same tick cannot confirm a loss");
        Check(At(6,76,97)?.Action=="leave","repeated hits with sustained poor damage");
        race.Reset();
        At(0,100,100);
        var adds=Enumerable.Range(1,2).Select(i=>a with {Id=Guid.NewGuid()}).Prepend(a).ToArray();
        Check(race.Evaluate(Scene(90,100),new(Scope,adds),DateTimeOffset.UnixEpoch.AddSeconds(1),4,null)
            is {Action:"leave",Enemies:3},"adds bypass normal duel confirmation");
        race.Reset();
        At(0,100,100);
        Check(At(3,90,43)?.Action is "fight" or "finish","high outgoing");
        Check(At(4,15,5)?.Action!="finish","burst damage makes the last hit uncertain");
        race.Reset();
        Check(At(0,15,5)?.Action=="finish","one last hit");
        race.Reset();
        At(0,31,15);
        Check(At(4,18,15)?.Action=="leave","no damage for four seconds");
        // Same incoming damage, different ability to finish. Check every intermediate
        // window, not just the final frame, across varying energy refill intervals.
        foreach(var cadence in new[]{1.5,2.0,2.5})
        foreach(var hit in new[]{6,8,10})
        {
            race.Reset();
            for(var i=0;i<=8;i++)
            {
                var estimate=At(i*cadence,100-i*hit,100-i*12);
                Check(estimate?.Action is "fight" or "finish",$"winning duel {cadence} {hit} {i} {estimate}");
            }
            race.Reset();
            bool withdrew=false;
            for(var i=0;i<=6;i++)
                if(At(i*cadence,100-i*hit,100-i*2)?.Action=="leave") { withdrew=true; break; }
            Check(withdrew,$"losing duel {cadence} {hit}");
        }
        var danger=new HuntLossModel(HuntLossModel.Retreats,20,20,0,.5,.1,.2,new())
        {
            FightRates=new(){[FightPace.Key(4,77,7,7,1,false)]=new(25,13,3)}
        };
        race.Reset();
        var scene=Scene(100,100);
        Check(race.Evaluate(scene,view,DateTimeOffset.UnixEpoch,4,danger) is {Action:"leave",Battles:25},
            "learned full health threat");
        Check(race.AvoidPull(scene with {PlayerInCombat=false},a,4,danger) &&
            !race.AvoidPull(scene with {PlayerInCombat=false},a,3,danger),"class isolated learned pull");
        var familiar=danger with { FightRates=new(){[FightPace.Key(4,77,7,7,1,false)]=new(50,3,9)} };
        race.Reset();
        race.Evaluate(scene,view,DateTimeOffset.UnixEpoch,4,familiar);
        Check(race.Evaluate(Scene(90,100),view,DateTimeOffset.UnixEpoch.AddSeconds(3),4,familiar)
            is {Action:"fight",Battles:50},"normal energy gap with favorable history");
        Check(race.Evaluate(Scene(60,95),view,DateTimeOffset.UnixEpoch.AddSeconds(4),4,familiar)
            is {Action:"leave"},"sudden heavy damage overrides favorable history");
        var restore=new TaskCompletionSource<Dictionary<string,FightPace>?>();
        race.BeginSession(restore.Task);
        Check(race.Evaluate(scene,view,DateTimeOffset.UnixEpoch,4,null)?.Action=="fight","pending history cannot block");
        restore.SetResult(danger.FightRates);
        Check(race.Evaluate(scene,view,DateTimeOffset.UnixEpoch,4,null)?.Action=="leave","adopt completed history");
        race.BeginSession(null);
        Check(race.Evaluate(scene,view,DateTimeOffset.UnixEpoch,4,null)?.Action=="fight","session reset");
        var timing=danger with {SafeTimes=new(){[SafePace.Key(4,100,1)]=new(22,9)}};
        Check(race.Evaluate(scene,view,DateTimeOffset.UnixEpoch,4,timing,true)?.Escape==10 &&
            race.Evaluate(scene,view,DateTimeOffset.UnixEpoch,4,timing,false)?.Escape==7,"respect pace opt-in");
        var changed=a with {Id=Guid.NewGuid()};
        var next=scene with {Target=scene.Target with {Id=changed.Id}};
        Check(race.Evaluate(next,new(Scope,[changed]),DateTimeOffset.UnixEpoch.AddSeconds(3),4,null)
            is {Action:"fight",Battles:0},"fresh target independent of prior");
    }

    internal static void FlightFanChecks()
    {
        var at=Position(new(-20,0,0));
        var ground=new SmoothGround(()=> (_,to)=>new GroundSample(to,2),HuntMonsterObstacles.Empty);
        FlightFan.Choice? Scan(HuntMonsterCircle[] hazards,SmoothGround? surface=null,HuntLossModel? model=null) =>
            FlightFan.Scan(at,Start,[new(-116,0,0)],surface??ground,HuntMonsterObstacles.Empty,
                hazards,[new(-11,0,0)],1,4,model,default);
        Check(Scan([])==null && Scan([new(new(-65,30,0),20,3,false)])==null,"do not switch a safe heading");
        HuntMonsterCircle[] pack=[new(new(-72,0,0),20,3,false)];
        var path=Scan(pack);
        Check(path is {Before:>0,After:0} && Math.Abs(path.Degrees)==30 &&
            path.Route.Waypoints.All(p=>p.X<at.Point.X),"wide clear direction around pack");
        Check(Scan(pack,ground with {Open=()=> (_,to)=>RetreatPlanner.Distance(at.Point,to)>50 ? null : new GroundSample(to,2)})==null &&
            Scan(pack,ground with {Open=()=> (_,to)=>new GroundSample(to,.2)})==null,
            "do not splice a dead end or narrow ledge");
        var learned=new HuntLossModel(HuntLossModel.Retreats,100,30,0,.5,.1,.25,new())
        {
            FlightTurns=new()
            {
                [FlightTurn.Key(4,1,30,21)]=new(50,49,50d/52),
                [FlightTurn.Key(4,1,45,21)]=new(50,1,2d/52)
            }
        };
        var revised=Scan(pack,model:learned);
        Check(revised?.Evidence?.Samples==50 && Math.Abs(revised.Degrees)==45,"learned tie break on clear alternatives");
        Check(Scan([..pack,new(at.Point,120,3,true)],model:learned)==null,
            "training cannot override hazard veto");
        var high=pack[0] with {Center=new(-72,0,20)};
        Check(Scan([high])==null,"separate floors");
    }

    internal static async Task FlightContinuity(bool slow=false,bool redirect=false)
    {
        var a=FreeMonster("a",7,2,true) with {Target=Scope.Player,Rank=MonsterRank.Normal};
        var game=FreeGame(a);
        ConfirmTarget(game,a);
        game.World=game.World with {PlayerHealth=new(31,100),PlayerInCombat=true,
            Target=game.World.Target with {Defending=true,Health=100,MaximumHealth=100}};
        game.WorldGeneration=Guid.NewGuid();
        game.LastWorldVersion=1;
        game.Monsters=new(Scope,[a]){Publication=2};
        var clock=new Clock();
        var navigation=new FakeHuntNavigation();
        var ground=new SmoothGround(()=> (_,to)=>new GroundSample(to,2),HuntMonsterObstacles.Empty);
        using var release=new ManualResetEventSlim(false);
        var planning=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        navigation.Local=(p,to,_)=>
        {
            if(RetreatPlanner.Distance(p.Point,to)>80)
            {
                planning.TrySetResult();
                if(slow && !release.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException();
            }
            return GroundRoute(p,to) with {SmoothGround=ground};
        };
        var bot=new HuntController(Settings with {Mode=HuntMode.Free},game,NoOpAppLogger.Instance,
            [],[],clock,navigation,escapeEnabled:true);
        var probe=RetreatPlanner.ProbeAhead(Position(new(-18,0,0)),Start,ground,HuntMonsterObstacles.Empty,[],[Start]);
        Check(probe is { Length: >11 and <13 } &&
            RetreatPlanner.ProbeAhead(Position(new(-18,0,0)),Start,ground with {Open=()=> (_,_)=>null},
                HuntMonsterObstacles.Empty,[],[Start])==null,"probe verified ground only");
        var checkedExtension=false;
        game.FollowMovement=async (request,keep,token)=>
        {
            var end=request.Route.Points[^1];
            await planning.Task.WaitAsync(TimeSpan.FromSeconds(2),token);
            if(!slow) await Task.Delay(60,token);
            var reached=game.World.Position with {Point=end};
            var added=a with {Id=Guid.NewGuid(),Position=new(5,0,0)};
            game.Monsters=new(Scope,[a,added]){Publication=4};
            clock.Advance(6800);
            var moved=game.World with {Position=reached,PlayerHealth=new(17,100)};
            Check(await keep(moved,token),"rear add and damage after six seconds must not brake");
            var more=request.UpdateFlight?.Invoke(reached,true);
            release.Set();
            Check(more?.SmoothGround!=null && (slow
                ? RetreatPlanner.Distance(end,more.Route.Points[^1]) is >11 and <13
                : RetreatPlanner.Distance(end,more.Route.Points[^1])>90 &&
                  RetreatPlanner.Distance(Start,more.Route.Points[^1])>100),"verified continuation away from combat");
            if(redirect)
            {
                var along=reached with {Point=new(-28,0,0)};
                var hazard=FreeMonster("pack",7,-76,true) with {Aggressive=true,Rank=MonsterRank.Normal,Target=Guid.Empty};
                game.Monsters=new(Scope,[a,added,hazard]){Publication=6};
                clock.Advance(1500);
                Check(await keep(moved with {Position=along},token),"distant danger cannot interrupt running");
                RouteExecutionRequest? changed=null;
                for(int i=0;i<100 && changed==null;i++)
                {
                    changed=more!.UpdateFlight?.Invoke(along,false);
                    if(changed==null) await Task.Delay(5,token);
                }
                Check(changed?.SmoothGround!=null && Math.Abs(changed.Route.Points[^1].Y)>25 &&
                    RetreatPlanner.Distance(along.Point,changed.Route.Points[^1])>=60,
                    "new destination before reaching the old one");
                Check(bot.TrainingContext().Retreat?.Turns is [{Before:>0,After:0}],"turn recorded with risk improvement");
                clock.Advance(500);
                var side=changed!.Route.Points[^1];
                var newPack=hazard with {Position=new((side.X+along.Point.X)/2,(side.Y+along.Point.Y)/2,0)};
                game.Monsters=new(Scope,[a,added,newPack]){Publication=7};
                Check(await keep(moved with {Position=along},token),"no braking for second distant pack");
                await Task.Delay(40,token);
                Check(changed.UpdateFlight?.Invoke(along,false)==null,"no immediate reversal");
            }
            checkedExtension=true;
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(checkedExtension && game.Moves.Count==1 && bot.TrainingContext().Retreat is
            {Distinct:2,FirstMotionMs:6800} trace && trace.Legs==(redirect?3:2),"seamless extension with movement trace");
    }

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
        foreach (var scenario in new[] { "cross","contact","distant","redirect","drop","danger","safe", "off", "healthy", "blocked", "death", "add", "timeout",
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
            var bot = new HuntController(Settings with { Mode=HuntMode.Free,
                PlayerStrategy = scenario == "safe" ? NearbyPlayerStrategy.AvoidCompetition : Settings.PlayerStrategy },
                game,NoOpAppLogger.Instance, [],[],clock,nav,escapeEnabled:scenario != "off",retreatModel:predictor,collectTargets:true);
            if (scenario == "add")
                game.FollowMovement = async (request,keep,token) =>
                {
                    Check(request.EscapeTurn, "low health retreat uses fast alignment");
                    Check(await keep(game.World, token) && request.EscapeArcClear is { } clear &&
                        clear(Start, new(-2,0,0)) && !clear(Start, new(2,0,0)),
                        "rolling start must not approach either pursuer");
                    clock.Advance(500);
                    game.Monsters = new(Scope,[a,b,FreeMonster("add",15,-3,true) with { Target=Scope.Player }]);
                    Check(!await keep(game.World,token),"new pursuer requires replanning");
                    return HuntMove.Interrupted;
                };
            if (scenario is "cross" or "contact" or "distant" or "redirect" or "drop" or "danger")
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
                        "distant"=>new(Scope,[a,prior with {Position=new(-17,0,0)}]){Publication=4},
                        "cross"=>new(Scope,[a,prior with {Position=new(-8,0,0)}]){Publication=4},
                        "contact"=>new(Scope,[a]){Publication=4,Contacts=[new(b.Id,new(-8,0,0),pet)]},
                        "redirect"=>new(Scope,[a,b]){Publication=4},
                        "danger"=>new(Scope,[a,prior,FreeMonster("guard",16,-10,true) with {Aggressive=true}]){Publication=4},
                        _=>new(Scope,[a,prior]){Publication=4}
                    };
                    if (scenario=="drop") game.World=game.World with {PlayerHealth=new(20,100)};
                    Check(await keep(game.World,token)==(scenario is "drop" or "redirect" or "distant"),scenario+" only stop on physical conflict");
                    return HuntMove.Interrupted;
                };
                await Tick();
                Check(Event()?.Pursuit is {OnPet:1} stats && (scenario switch
                {
                    "redirect"=>stats.Redirected==1,
                    "drop"=>stats.DamageStops==0,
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
            var priorSafetyReads = game.SafetyReads;
            await Tick();
            if (scenario == "safe") Check(game.SafetyReads > priorSafetyReads,
                "撤离尚未确认脱战时不读竞争玩家");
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
