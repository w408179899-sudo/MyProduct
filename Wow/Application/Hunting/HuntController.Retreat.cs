using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private bool CanApplySafeTime=>applySafeTime && escapeEnabled && applyPressureModel && collectTargets &&
        targetClass>0 && learning?.AllowsTrail==true && retreatModel is {Revision:not null,SafeTimes.Count:>0};

    private readonly CombatRace _race=new();
    internal void ObserveFight(HuntTrainingFrame frame)
    {
        if(escapeEnabled && applyPressureModel && frame.Mode=="Adaptive") _race.Learn(frame);
    }
    private sealed class Retreat(DateTimeOffset started, double hp, HashSet<Guid> enemies)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly DateTimeOffset Started = started;
        internal readonly double StartHp = hp;
        internal readonly int Initial = enemies.Count;
        internal FightEstimate? Decision;
        internal FlightTurn[]? Turns;
        internal HuntRoutePoint Origin;
        internal int? FirstMotionMs;
        internal DateTimeOffset MotionAt=started;
        internal HuntRoutePoint? LastPosition;
        internal int MaxPauseMs;
        internal double? PredictedFailure;
        internal RetreatEstimate? Estimate;
        internal SafePace? SafeTime;
        internal CombatPressure? TimeTrigger;
        internal bool? TimePet;
        internal TrailDecision? Trail;
        internal LegWatch? Leg;
        internal int RejectedLeg;
        internal bool TrailRejected;
        internal string? PressureTrigger;
        internal readonly HashSet<Guid> Seen = new(enemies);
        internal readonly FlightPotion Potion = new();
        internal readonly RetreatPursuit Pursuit = new();
        internal readonly ElitePatrol Patrol = new();
        internal HuntMonsters? LastSurvey;
        internal DateTimeOffset Observed;
        internal HuntMonsterCircle[] Forecast = [];
        internal double Minimum = hp;
        internal int Legs, Failures, Blocked, Risk, Pursuers = enemies.Count;
        internal RetreatPlan? FirstPlan;
        internal Guid? RouteTrialId;
        internal HuntRoutePoint? Previous, Goal, FailedGoal;
        internal QuietPeriod? Calm;
        internal RetreatClearance? Clearance;
        internal DateTimeOffset? AwaitingClearance;
        internal DateTimeOffset Next, LastProgress = started;
    }

    private readonly RetreatTrail? _trailMemory=escapeEnabled && settings.Mode==HuntMode.Free &&
        (collectTargets || trailModel!=null) ? new() : null;
    private bool CanApplyTrail => applyTrail && collectTargets && escapeEnabled && _trailMemory!=null &&
        trailModel is {Model:TrailDecision.Family,Revision:not null} && learning?.AllowsTrail==true;
    private sealed record QuietPeriod(long World,long Survey,DateTimeOffset Time,long Health,long Maximum,Guid[] Pets);
    private Guid _retreatGeneration;
    private Retreat? _retreat;
    private RetreatEvent? _retreatEvent;
    private DateTimeOffset _nextRetreat;
    private DateTimeOffset _nextPressureSurvey;
    private bool _recoverAfterRetreat;

    private HuntMonsterCircle[] FlightHazards(Retreat run, HuntWorld frame, HuntMonsters survey,
        HashSet<Guid> pursuing)
    {
        var now = _clock.GetUtcNow();
        var hazards = RetreatPlanner.Hazards(frame,survey,pursuing,_monsterAvoidance);
        if (!ReferenceEquals(run.LastSurvey,survey))
        {
            run.LastSurvey = survey;
            run.Observed = now;
            var others = survey.Units.Where(u => !pursuing.Contains(u.Id)).ToArray();
            var predicted = run.Patrol.Observe(frame,others,HuntMonsterObstacles.Empty,
                _monsterAvoidance,now,includeOrdinary:true);
            run.Forecast = predicted.Patrols.SelectMany(p => p.Project()).ToArray();
        }
        return run.Forecast.Length == 0 || now-run.Observed > TimeSpan.FromSeconds(2)
            ? hazards : [.. hazards, .. run.Forecast];
    }

    private void ResetRetreat()
    {
        _retreat = null;
        _retreatEvent = null;
        _race.Reset();
        _retreatGeneration=game.WorldGeneration;
        _nextRetreat = default;
        _recoverAfterRetreat = false;
    }

    private void RecordRetreat(HuntWorld frame, Retreat run, string result)
    {
        if (frame.PlayerHealth is { Maximum: > 0 } h)
            run.Minimum = Math.Min(run.Minimum,Math.Clamp(100d*h.Current/h.Maximum,0,100));
        if (frame.Life != HuntLife.Alive) run.Minimum = 0;
        _retreatEvent = new(run.Id,result,run.Legs,run.Initial,run.Pursuers,run.Seen.Count,run.Blocked,
            (int)Math.Clamp((_clock.GetUtcNow()-run.Started).TotalMilliseconds,0,int.MaxValue),
            run.StartHp,run.Minimum,frame.LocalPets.Any(p => p.InCombat),
            (float?)run.Goal?.X,(float?)run.Goal?.Y,run.Risk)
            { Turns=run.Turns, Decision=run.Decision, FirstMotionMs=run.FirstMotionMs, MaxPauseMs=run.MaxPauseMs, FirstPlan=run.FirstPlan,RouteTrialId=run.RouteTrialId,Potion=run.Potion.Trace,Pursuit=run.Pursuit.Snapshot,Clearance=run.Clearance,SafeTime=run.SafeTime,TimeTrigger=run.TimeTrigger,TimePet=run.TimePet,Estimate=run.Estimate,Leg=run.Leg?.Trace,Trail=run.Trail,Model=retreatModel?.Revision, PredictedFailure=run.PredictedFailure, PressureTrigger=run.PressureTrigger };
    }

    private void FinishRetreat(string result,HuntWorld frame)
    {
        if (_retreat is not { } run) return;
        run.Leg?.Stop(result is "safe" or "died"?result:"unknown",game.WorldGeneration,_clock.GetUtcNow());
        RecordRetreat(frame,run,result);
        _retreat = null;
        _nextRetreat = _clock.GetUtcNow().AddSeconds(3);
        _recoverAfterRetreat = result == "safe";
        if (_recoverAfterRetreat)
            foreach (var id in run.Seen) Skip(id);
        logger.Info("hunt.retreat.end", new Dictionary<string,object?>
        {
            ["id"]=run.Id, ["result"]=result, ["legs"]=run.Legs, ["pursuers"]=run.Seen.Count,
            ["minimumHealth"]=run.Minimum, ["blocked"]=run.Blocked,
            ["firstMotionMs"]=run.FirstMotionMs, ["maxPauseMs"]=run.MaxPauseMs
        });
    }

    private bool ConfirmRetreatClearance(HuntWorld frame,Retreat run,HuntMonsters survey,long version,DateTimeOffset now)
    {
        // Two non-overlapping pairs of session publications, with no observed damage between them.
        if (_retreatGeneration==Guid.Empty || version<=0 || game.LastWorldVersion!=version ||
            survey.Incomplete || survey.Contacts.Count!=0 || survey.Units.Any(u=>u.Position==null) ||
            frame.HasActivePet!=(frame.LocalPets.Count!=0) || frame.LocalPets.Count>64 ||
            frame.LocalPets.Any(p=>p.Pet==Guid.Empty) ||
            frame.LocalPets.DistinctBy(p=>p.Pet).Count()!=frame.LocalPets.Count ||
            frame.PlayerHealth is not {Current:>0,Maximum:>0} health || health.Current>health.Maximum)
        {
            run.Calm=null;
            return false;
        }
        if (run.Calm is { } prior && (health.Maximum!=prior.Maximum || health.Current<prior.Health ||
            frame.LocalPets.Count!=prior.Pets.Length || frame.LocalPets.Any(p=>!prior.Pets.Contains(p.Pet))))
            run.Calm=null;
        if (survey.Publication<=version)
        {
            if(run.Calm is { } saved && health.Current>saved.Health) run.Calm=saved with {Health=health.Current};
            return false;
        }
        if (run.Calm is not { } quiet)
        {
            run.Calm=new(version,survey.Publication,now,health.Current,health.Maximum,frame.LocalPets.Select(p=>p.Pet).ToArray());
            return false;
        }
        if (version<=quiet.Survey) return false;
        var elapsed=(now-quiet.Time).TotalMilliseconds;
        if (elapsed is <700 or >3000)
        {
            if(health.Current>quiet.Health) run.Calm=quiet with {Health=health.Current};
            return false;
        }
        run.Clearance=new(quiet.World,quiet.Survey,version,survey.Publication,(int)elapsed,quiet.Pets.Length);
        return true;
    }

    private static RetreatPlan DescribeRetreat(long world,HuntMonsters survey,int planned,
        RetreatPlanner.Candidate[] ranked,int pursuing,int located)
    {
        bool complete=!survey.Incomplete && survey.Contacts.Count==0 && pursuing==located &&
            survey.Units.All(u=>u.Position!=null && u.Rank!=null && u.Level>0);
        return new(world,survey.Publication,planned,ranked.Length,ranked.Count(r=>r.Risk==0),
            ranked.Count(r=>r.Risk==0 && !r.Crosses && r.Gain>0),
            ranked.MinBy(r=>r.Risk)?.Risk,pursuing,located,complete);
    }

    private async Task<bool> TickRetreatAsync(HuntWorld frame,CancellationToken token,PatrolObservation? trial=null)
    {
        var now = _clock.GetUtcNow();
        var pressure = applyPressureModel ? game.CurrentPressure : null;
        var triggerGeneration=game.WorldGeneration;
        bool urgent=_retreat==null && CanApplySafeTime && triggerGeneration!=Guid.Empty && game.LastWorldVersion>0 &&
            pressure!=null && frame.PlayerHealth is {Maximum:>0} healthAtStart &&
            retreatModel!.SafeTime(targetClass,100d*healthAtStart.Current/healthAtStart.Maximum,
                pressure.OnPlayer+pressure.OnPet)?.Urgent(100d*healthAtStart.Current/healthAtStart.Maximum,pressure)==true;
        var early = urgent || pressure is { Model:not null, Support:>=20, Risk:>=.7, HealthLossPerSecond:>=4,
            OnPlayer:>0, SurveyMs:<=1000 } && (pressure.OnPlayer >= 2 || pressure.Elites > 0) &&
            frame.PlayerHealth is {Current:>0,Maximum:>0};
        var predictor=applyPressureModel ? retreatModel : null;
        if (_retreat == null)
        {
            if (_recoverAfterRetreat)
            {
                if (frame.PeaceConfirmed && frame.PlayerInCombat==false && !frame.Target.Defending &&
                    !frame.LocalPets.Any(p=>p.InCombat))
                {
                    var recoveryVersion=game.LastWorldVersion;
                    var check = await game.ReadMonstersInSessionAsync(frame.Session,token).ConfigureAwait(false);
                    if (triggerGeneration!=game.WorldGeneration || recoveryVersion!=game.LastWorldVersion ||
                        recoveryVersion<=_retreatEvent?.Clearance?.LastSurvey ||
                        check is not {Incomplete:false} || check.Session!=frame.Session ||
                        check.Publication<=recoveryVersion || check.Contacts.Count!=0 || check.Units.Any(u=>u.Position==null))
                    {
                        if(now>=_nextRetreat) _recoverAfterRetreat=false;
                        return true;
                    }
                    _recoverAfterRetreat=false;
                    if (RetreatPlanner.Pursuers(frame,check).Count!=0 ||
                        RetreatPlanner.Hazards(frame,check,[],_monsterAvoidance).Any(c =>
                            HuntMonsterObstacles.Intersects(frame.Position.Point,frame.Position.Point,c)))
                    {
                        _nextRetreat=default;
                        return true;
                    }
                    if (await WaitBeforeHuntingAsync(frame,token,true).ConfigureAwait(false)) return true;
                }
                else
                {
                    _recoverAfterRetreat=false;
                    if (frame.PlayerInCombat==true || frame.Target.Defending || frame.LocalPets.Any(p=>p.InCombat))
                        _nextRetreat=default;
                    else return true;
                }
            }
            var observed=game.CombatSurvey;
            var predicted=_race.Evaluate(frame,observed?.Session==frame.Session?observed:null,now,targetClass,predictor,CanApplySafeTime);
            if (_maintenanceTrip != null || _recoveryState != null || frame.PlayerCastingOrChanneling ||
                (now < _nextRetreat && _retreatEvent?.Result!="safe") || frame.PlayerHealth is not { Maximum: > 0, Current: > 0 } hp ||
                (predicted?.Action!="leave" && !early && trial==null && (predicted!=null || !hp.Below(45))) || !(frame.PlayerInCombat == true || frame.Target.Defending ||
                    frame.LocalPets.Any(p => p.InCombat))) return false;
        }
        else if (now < _retreat.Next)
        {
            if (_retreat.Calm is { } first)
            {
                if (!frame.PeaceConfirmed || frame.PlayerInCombat!=false || frame.Target.Defending ||
                    frame.PlayerHealth is not { } currentHp || currentHp.Maximum!=first.Maximum ||
                    currentHp.Current<first.Health || frame.LocalPets.Count!=first.Pets.Length ||
                    frame.LocalPets.Any(p=>p.InCombat || !first.Pets.Contains(p.Pet)))
                    _retreat.Calm=null;
                else if (currentHp.Current>first.Health) _retreat.Calm=first with {Health=currentHp.Current};
                RecordRetreat(frame,_retreat,"running");
            }
            return true;
        }

        var worldVersion = game.LastWorldVersion;
        _retreat?.Potion.Observe(frame,worldVersion,now);
        var survey = await game.ReadMonstersInSessionAsync(frame.Session,token).ConfigureAwait(false);
        if(game.WorldGeneration!=triggerGeneration)
        {
            ResetRetreat();
            return true;
        }
        if (_retreat == null && early && (survey == null ||
            HuntPressureMonitor.Count(frame,survey,_monsterAvoidance.DangerLevelDifference) !=
                (pressure!.OnPlayer,pressure.OnPet,pressure.Elites,pressure.HighLevel)))
            early=urgent=false;
        if (survey?.Session != frame.Session)
        {
            if (_retreat is { } waiting)
            {
                waiting.Calm = null;
                if (now-waiting.LastProgress > TimeSpan.FromSeconds(4)) FinishRetreat("unknown",frame);
            }
            return true;
        }
        var pursuing = RetreatPlanner.Pursuers(frame,survey);
        if (trial!=null && (!CanTrialRoute || trial.Generation!=game.WorldGeneration ||
            game.LastWorldVersion!=trial.Decision.World || survey.Publication<=trial.Decision.Survey ||
            survey.Incomplete || survey.Contacts.Count!=0 || pursuing.Count!=1 || !pursuing.Contains(trial.Enemy) ||
            !survey.Units.Any(u=>u.Id==trial.Enemy && frame.IsDefenseTarget(u)) ||
            survey.Units.Any(u=>u.Position==null || u.Rank==null || u.Level is not >0) ||
            (_clock.GetUtcNow().ToUnixTimeMilliseconds()-trial.Decision.At) is <0 or >500 ||
            settingsPending?.Invoke()==true)) return false;
        if (urgent && (game.WorldGeneration!=triggerGeneration || game.LastWorldVersion!=worldVersion ||
            survey.Publication<=worldVersion || pursuing.Count!=pressure!.OnPlayer+pressure.OnPet ||
            (_clock.GetUtcNow()-now).TotalMilliseconds is <0 or >500)) return false;
        if (_retreat == null)
        {
            _nextRetreat = now + MovingScanInterval;
            var hp = frame.PlayerHealth!.Value;
            var decision=_race.Evaluate(frame,survey,now,targetClass,predictor,CanApplySafeTime);
            if (pursuing.Count==0 || trial==null && (!early && decision?.Action!="leave" || decision?.Action=="finish"))
                return false;
            _retreatGeneration=triggerGeneration;
            _retreat = new(now,100d*hp.Current/hp.Maximum,pursuing)
                { Origin=frame.Position.Point, Decision=decision };
            _race.Reset();
            if (trial!=null) _retreat.RouteTrialId=trial.Decision.Trial!.Id;
            if (early) _retreat.PressureTrigger = pressure!.Model;
            if (retreatModel?.Revision != null)
            {
                _retreat.PredictedFailure = retreatModel.RetreatRisk(_retreat.StartHp,_retreat.Initial);
                _retreat.SafeTime=retreatModel.SafeTime(targetClass,_retreat.StartHp,_retreat.Initial);
                if(urgent) { _retreat.TimeTrigger=pressure; _retreat.TimePet=frame.HasActivePet; }
                _retreat.Estimate=retreatModel.EstimateRetreat(_retreat.StartHp,_retreat.Initial);
            }
            learning?.End("interrupted");
            ResetEngagement();
            CancelBreak();
            ResetCare("retreat",keepCooldowns:true);
            _returnAfterFight = false;
            SetState(HuntState.Explore,"逃生脱战");
            logger.Info("hunt.retreat.started",new Dictionary<string,object?>
                { ["id"]=_retreat.Id, ["pursuers"]=pursuing.Count, ["hp"]=_retreat.StartHp,
                    ["survivalSeconds"]=decision?.Survival,["killSeconds"]=decision?.Kill,
                    ["escapeSeconds"]=decision?.Escape,["battles"]=decision?.Battles,
                    ["safeSeconds"]=_retreat.SafeTime?.Seconds,["timeTrigger"]=urgent,
                    ["remainingSeconds"]=urgent?_retreat.StartHp/pressure!.HealthLossPerSecond:null,
                    ["pressureModel"]=early ? pressure!.Model : null, ["pressureRisk"]=early ? pressure!.Risk : null });
        }
        var run = _retreat;
        run.Leg?.Observe(frame,survey,pursuing,game.WorldGeneration,worldVersion,_clock.GetUtcNow(),true);
        run.Pursuers = pursuing.Count;
        run.Seen.UnionWith(pursuing);
        run.Pursuit.Observe(frame,survey,worldVersion,pursuing);
        RecordRetreat(frame,run,"running");
        if (now-run.Started > TimeSpan.FromSeconds(45))
        {
            FinishRetreat("timeout",frame);
            return false;
        }
        var hazards = FlightHazards(run,frame,survey,pursuing);
        bool quietArea=pursuing.Count==0 && frame.PeaceConfirmed && frame.PlayerInCombat==false &&
            !frame.Target.Defending && !frame.LocalPets.Any(p=>p.InCombat) &&
            !hazards.Any(c=>HuntMonsterObstacles.Intersects(frame.Position.Point,frame.Position.Point,c));
        if (quietArea)
        {
            run.AwaitingClearance??=now;
            if (ConfirmRetreatClearance(frame,run,survey,worldVersion,now))
                FinishRetreat("safe",frame);
            else if (now-run.AwaitingClearance>=TimeSpan.FromSeconds(3))
                FinishRetreat("unknown",frame);
            run.Next=now.AddMilliseconds(200);
            return true;
        }
        run.Calm=null;
        run.AwaitingClearance=null;
        var at = frame.Position;
        if (run.Previous is { } prior && RetreatPlanner.Distance(prior,at.Point) >= 1)
            run.LastProgress = now;
        if (run.Failures >= 3 || now-run.LastProgress > TimeSpan.FromSeconds(7))
        {
            FinishRetreat("stuck",frame);
            return false;
        }

        if (pursuing.Count>0 && !survey.Incomplete)
        {
            await TryFlightPotionAsync(run,frame,worldVersion,survey.Publication,token).ConfigureAwait(false);
            if (game.WorldGeneration!=triggerGeneration) { ResetRetreat(); return true; }
            RecordRetreat(frame,run,"running");
        }
        var terrain = WithBlocks(HuntMonsterObstacles.Empty);
        var goals = RetreatPlanner.Goals(at.Point,run.Failures);
        var routes = navigation!.PlanFlight(at,goals,token,terrain);
        var enemies=RetreatPlanner.Positions(frame,survey,pursuing).ToArray();
        var pursuers=enemies.Select(e=>e.Point).ToArray();
        var generation=game.WorldGeneration;
        var ranked=RetreatPlanner.Rank(at,routes,terrain,hazards,pursuers,run.Previous,run.FailedGoal).ToArray();
        var chosen=ranked.MinBy(r=>(r.Risk,r.Score));
        if (collectTargets && run.FirstPlan==null && run.Legs==0 && run.Failures==0 &&
            triggerGeneration!=Guid.Empty && generation==triggerGeneration && worldVersion>0 &&
            survey.Publication>worldVersion)
        {
            run.FirstPlan=DescribeRetreat(worldVersion,survey,routes.Count,ranked,pursuing.Count,pursuers.Length);
            RecordRetreat(frame,run,"running");
        }
        if (chosen == null)
        {
            run.Failures++;
            run.Blocked++;
            run.Next = now.AddMilliseconds(150);
            return true;
        }
        TrailDecision? trail=null;
        if (run.Legs==0 && run.Failures==0 && !run.TrailRejected && _trailMemory!=null && survey.Publication>worldVersion &&
            _trailMemory.Observe(frame,survey,generation,_clock.GetUtcNow(),_monsterAvoidance,true) &&
            pursuing.Count>0 && pursuing.All(id=>survey.Units.Any(u=>u.Id==id && u.Position!=null)))
            (chosen,trail)=_trailMemory.Select(ranked,chosen,_clock.GetUtcNow(),targetClass,run.StartHp,
                run.Initial,trailModel,CanApplyTrail);
        LegDecision? leg=null;
        if (run.Legs>0 && collectTargets && _trailMemory!=null && worldVersion>0 && survey.Publication>worldVersion &&
            _trailMemory.Observe(frame,survey,generation,_clock.GetUtcNow(),_monsterAvoidance,true) &&
            pursuing.Count>0 && pursuing.All(id=>survey.Units.Any(u=>u.Id==id && u.Position!=null)) &&
            frame.PlayerHealth is {Maximum:>0,Current:>0} healthNow && healthNow.Current<=healthNow.Maximum)
            (chosen,leg)=_trailMemory.SelectLeg(ranked,chosen,_clock.GetUtcNow(),targetClass,
                100d*healthNow.Current/healthNow.Maximum,pursuing.Count,Nearest(frame,survey,pursuing),
                run.Legs+1,legModel,CanApplyLeg && run.RejectedLeg!=run.Legs+1);
        if (leg?.Switched==true) run.RejectedLeg=leg.Number;
        if (trail?.Switched==true) run.TrailRejected=true;
        var route=chosen.Route;
        bool changedRoute=trail?.Switched==true || leg?.Switched==true;
        bool Enabled()=>leg!=null?CanApplyLeg:CanApplyTrail;
        var current = await game.ReadSafetyWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            game.WorldGeneration!=triggerGeneration || current.OnTaxi == true || current.PlayerCastingOrChanneling ||
            changedRoute && (!Enabled() || game.WorldGeneration!=generation || game.LastWorldVersion<=survey.Publication) ||
            PathRecordingBuffer.Distance(at.Point,current.Position.Point) > .6 ||
            current.PeaceConfirmed && !frame.PeaceConfirmed) return true;

        run.Goal = route.Waypoints[^1];
        run.Risk = chosen.Risk;
        run.Legs++;
        RecordRetreat(current,run,"running");
        var nextCheck = DateTimeOffset.MinValue;
        var lastSurveyVersion=survey.Publication;
        var progress = new HuntRouteProgress(WithBlocks);
        var arc = new EscapeArc();
        using var stopPlanning=CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<IReadOnlyList<CoordinateRoute?>>? pending=null;
        var latestHazards=hazards;
        var latestEnemies=pursuers;
        var latestWorld=current;
        SmoothGround? surface=null;
        HuntRoutePoint? plannedFrom=null;
        RouteExecutionRequest Walk(CoordinateRoute path,bool crosses)
        {
            var walk=path.ToWalkRequest(settings.NavigationReach) with
            {
                EscapeTurn=true, EscapeArcClear=path.AtFootOfSlope || crosses ? null : arc.Clear,
                UpdateFlight=Extend
            };
            surface=walk.SmoothGround;
            var tracked=progress.Track(walk);
            if(run.Legs>1) progress.SeedFlightLimits(latestHazards);
            return tracked;
        }
        void Prepare()
        {
            var origin=at with {Point=run.Goal!.Value};
            plannedFrom=origin.Point;
            var goalsAhead=RetreatPlanner.Ahead(run.Origin,origin.Point);
            var cancel=stopPlanning.Token;
            // The worker owns navigation until joined. Never issue input or read game state here.
            pending=Task.Run(()=>navigation.PlanFlight(origin,goalsAhead,cancel,terrain),cancel);
        }
        Task<FlightFan.Choice?>? scan=null;
        DateTimeOffset scannedAt=default;
        HuntRoutePoint? scannedGoal=null;
        void Scan(HuntWorld world,HuntMonsterCircle[] circles,HuntRoutePoint[] chasing)
        {
            if(scan is {IsCompleted:false} || surface is not {AllowReplan:true,FirstSmoothLeg:0} resident ||
                run.Goal==null || run.FirstMotionMs==null || run.Pursuers==0 || chasing.Length!=run.Pursuers ||
                run.Turns is {Length:>0} turns && (_clock.GetUtcNow()-run.Started).TotalMilliseconds-turns[^1].Ms<2000)
                return;
            if(scan?.Exception is { } error)
                logger.Warn("hunt.retreat.scan_failed",new Dictionary<string,object?>{["error"]=error.GetBaseException().GetType().Name});
            var from=world.Position;
            var remaining=progress.Points.Skip(progress.NextPoint).ToArray();
            var origin=run.Origin;
            var count=run.Pursuers;
            var cancel=stopPlanning.Token;
            scannedAt=_clock.GetUtcNow();
            scannedGoal=run.Goal;
            scan=Task.Run(()=>FlightFan.Scan(from,origin,remaining,resident,terrain,circles,chasing,
                count,targetClass,predictor,cancel),cancel);
        }

        RouteExecutionRequest? Redirect(RoutePosition position,HuntRoutePoint old)
        {
            if(scan is not {IsCompletedSuccessfully:true} ready) return null;
            scan=null;
            var now=_clock.GetUtcNow();
            if(ready.Result is not { } choice || scannedGoal!=old || now-scannedAt>TimeSpan.FromMilliseconds(650) ||
                latestEnemies.Length!=run.Pursuers || surface==null ||
                RetreatPlanner.Distance(position.Point,choice.Route.Start)>3 ||
                Math.Abs(position.Point.Z-choice.Route.Start.Z)>1 || progress.NextPoint>=progress.Points.Count)
                return null;
            var path=choice.Route.Waypoints;
            var here=position.Point;
            // Only splice onto the sampled corridor if the real departure still connects.
            if(surface.Open()(here,path[0]) is not {Clearance:>=.5} hit || Math.Abs(hit.End.Z-path[0].Z)>.5m ||
                RetreatPlanner.Distance(hit.End,path[0])>.35 || terrain.Blocks(here,path[0]) ||
                surface.Obstacles.Blocks(here,path[0])) return null;
            var before=FlightFan.Cost(here,progress.Points,progress.NextPoint,latestHazards,latestEnemies);
            var after=FlightFan.Cost(here,path,0,latestHazards,latestEnemies);
            if(before!=choice.Before || after!=choice.After) return null;
            var end=path[^1];
            var turn=new FlightTurn((int)(now-run.Started).TotalMilliseconds,run.Pursuers,choice.Degrees,
                before,after,(float)old.X,(float)old.Y,(float)end.X,(float)end.Y,
                choice.Evidence?.Samples??0,choice.Evidence?.Probability);
            if(!turn.Valid) return null;
            run.Turns=[..run.Turns??[],turn];
            run.Goal=end;
            run.Risk=0;
            run.Legs++;
            RecordRetreat(latestWorld,run,"running");
            logger.Info("hunt.retreat.redirect",new Dictionary<string,object?>
            {
                ["id"]=run.Id,["turn"]=turn.Degrees,["before"]=before,["after"]=after,
                ["oldX"]=old.X,["oldY"]=old.Y,["goalX"]=end.X,["goalY"]=end.Y,["support"]=turn.Support
            });
            if(pending is {IsCompletedSuccessfully:true}) Prepare();
            return Walk(choice.Route with {Start=here},false);
        }

        RouteExecutionRequest? Extend(RoutePosition currentPosition,bool atEnd)
        {
            if (run.Goal is not { } end || token.IsCancellationRequested ||
                currentPosition.MapId!=at.MapId || game.WorldGeneration!=triggerGeneration ||
                settingsPending?.Invoke()==true || run.Pursuers==0) return null;
            if(!atEnd) return Redirect(currentPosition,end);
            if(RetreatPlanner.Distance(currentPosition.Point,end)>2 ||
                Math.Abs(currentPosition.Point.Z-end.Z)>1) return null;
            var more=pending is {IsCompletedSuccessfully:true} ready && plannedFrom==end
                ? RetreatPlanner.Rank(at with {Point=end},ready.Result,terrain,latestHazards,
                latestEnemies,run.Origin,null,145).Where(c=>!c.Crosses && c.Risk==0 &&
                    RetreatPlanner.Distance(run.Origin,c.Route.Waypoints[^1])>RetreatPlanner.Distance(run.Origin,end) &&
                    c.Route.StartCorrection==null && !c.Route.ThroughDoor && c.Route.JumpWaypoints.Count==0)
                .MinBy(c=>c.Score) : null;
            CoordinateRoute? extension=null;
            if(more?.Route.SmoothGround is { } ground &&
                ground.Open()(currentPosition.Point,end) is { } hit && Math.Abs(hit.End.Z-end.Z)<=.75m &&
                !latestHazards.Any(c=>HuntMonsterObstacles.Intersects(currentPosition.Point,end,c)))
                extension=more.Route;
            if(extension==null && surface is {AllowReplan:true})
                extension=RetreatPlanner.ProbeAhead(currentPosition,run.Origin,surface,terrain,latestHazards,latestEnemies);
            if(extension==null) return null;
            run.Goal=extension.Waypoints[^1];
            run.Risk=0;
            run.Legs++;
            RecordRetreat(latestWorld,run,"running");
            if(pending is {IsCompletedSuccessfully:true}) Prepare();
            return Walk(extension,false);
        }
        var request=Walk(route,chosen.Crosses);
        // Keep unavoidable crossings on the chosen escape, but never accept a different pursuer cutting in.
        var accepted=new HashSet<Guid>();
        if (!changedRoute && chosen.Crosses)
            foreach (var enemy in enemies)
                if (RetreatPlanner.Crosses(at.Point,route.Waypoints,0,enemy.Point)) accepted.Add(enemy.Id);
        LegWatch? active=null;
        async Task<bool> Continue(HuntWorld next,CancellationToken ct)
        {
            if (game.WorldGeneration!=triggerGeneration || next.Session != frame.Session || next.Life != HuntLife.Alive || next.OnTaxi == true ||
                next.PlayerCastingOrChanneling || _clock.GetUtcNow()-run.Started > TimeSpan.FromSeconds(45)) return false;
            if (changedRoute && (!Enabled() || game.WorldGeneration!=generation ||
                settingsPending?.Invoke()==true)) return false;
            latestWorld=next;
            var observedAt=_clock.GetUtcNow();
            if(RetreatPlanner.Distance(run.LastPosition??run.Origin,next.Position.Point)>.2)
            {
                run.FirstMotionMs??=(int)Math.Max(0,(observedAt-run.Started).TotalMilliseconds);
                run.MotionAt=observedAt;
                run.LastPosition=next.Position.Point;
            }
            else if(run.FirstMotionMs!=null)
                run.MaxPauseMs=Math.Max(run.MaxPauseMs,(int)(observedAt-run.MotionAt).TotalMilliseconds);
            if (_clock.GetUtcNow() < nextCheck) return true;
            nextCheck = _clock.GetUtcNow().AddMilliseconds(450);
            var fresh = await game.ReadMonstersInSessionAsync(next.Session,ct).ConfigureAwait(false);
            if (fresh?.Session != next.Session || game.WorldGeneration!=triggerGeneration) return false;
            if (changedRoute && (game.WorldGeneration!=generation ||
                fresh.Publication<=lastSurveyVersion || fresh.Publication<=game.LastWorldVersion ||
                fresh.Incomplete || fresh.Contacts.Count!=0 ||
                fresh.Units.Any(u=>u.Position==null || u.Level is not >0 || u.Rank==null))) return false;
            if(pending is {IsCompletedSuccessfully:true} && plannedFrom!=run.Goal) Prepare();
            run.Potion.Observe(next,game.LastWorldVersion,_clock.GetUtcNow());
            var threats = RetreatPlanner.Pursuers(next,fresh);
            if (leg!=null && active==null && (game.WorldGeneration!=generation ||
                game.LastWorldVersion<=survey.Publication || fresh.Publication<=game.LastWorldVersion ||
                fresh.Incomplete || fresh.Contacts.Count!=0 || !threats.SetEquals(pursuing) ||
                next.PlayerHealth!=frame.PlayerHealth || !threats.All(id=>fresh.Units.Any(u=>u.Id==id && u.Position!=null)) ||
                Math.Abs(Nearest(next,fresh,threats)-leg.Nearest)>1))
            {
                if (changedRoute) return false;
                leg=null;
            }
            lastSurveyVersion=fresh.Publication;
            active?.Observe(next,fresh,threats,game.WorldGeneration,game.LastWorldVersion,_clock.GetUtcNow(),false);
            run.Seen.UnionWith(threats);
            run.Pursuers = threats.Count;
            run.Pursuit.Observe(next,fresh,game.LastWorldVersion,threats);
            var chasing=RetreatPlanner.Positions(next,fresh,threats).ToArray();
            var cutOff=run.Pursuit.CutOff(chasing,accepted,next.Position.Point,progress.Points,progress.NextPoint);
            var changed = FlightHazards(run,next,fresh,threats);
            latestHazards=changed;
            latestEnemies=chasing.Select(e=>e.Point).ToArray();
            arc.Observe(fresh, changed, latestEnemies);
            // Do not brake for a hit, an aggro change or a distant hazard. Feed the
            // steering probe and local A* immediately. Only guard the next second.
            var here=next.Position.Point;
            var aim=progress.Points.Count>progress.NextPoint?progress.Points[progress.NextPoint]:here;
            var limits=HuntMonsterObstacles.Empty.WithForecasts(changed.Where(c=>
                !HuntMonsterObstacles.Intersects(here,here,c) ||
                (aim.X-here.X)*(c.Center.X-here.X)+(aim.Y-here.Y)*(c.Center.Y-here.Y)>0).ToList());
            if(cutOff)
            {
                var intercepts=new List<HuntMonsterCircle>();
                foreach(var (id,point) in chasing)
                {
                    var distance=RetreatPlanner.Distance(here,point);
                    if(distance>1 && !accepted.Contains(id))
                        intercepts.Add(new(point,(decimal)Math.Min(distance-.5,4),3,false));
                }
                limits=limits.WithForecasts(intercepts);
            }
            var unsafeStep=progress.BlocksWithin(next,limits,8);
            if (unsafeStep) run.Pursuit.RiskStops++;
            RecordRetreat(next,run,"running");
            if (changedRoute && threats.Any(id=>!fresh.Units.Any(u=>u.Id==id))) return false;
            if (!fresh.Incomplete && next.PeaceConfirmed && threats.Count == 0 &&
                !changed.Any(c => HuntMonsterObstacles.Intersects(next.Position.Point,next.Position.Point,c)))
                return false;
            if(!unsafeStep) Scan(next,changed,latestEnemies);
            return !unsafeStep;
        }
        if (!await Continue(current,token).ConfigureAwait(false))
        {
            run.Legs--;
            RecordRetreat(current,run,"running");
            run.Next = _clock.GetUtcNow().AddMilliseconds(120);
            return true;
        }
        if (run.Legs==1 && trail!=null)
        {
            run.Trail=trail;
            RecordRetreat(current,run,"running");
        }
        if (run.Legs>1)
        {
            run.Leg=active=leg==null?null:new(leg,pursuing,generation,lastSurveyVersion,_clock.GetUtcNow());
            RecordRetreat(current,run,"running");
        }
        HuntMove moved;
        try
        {
            Prepare();
            moved=await MoveAsync(current,request,Continue,token,recoveryStep:true).ConfigureAwait(false);
        }
        finally
        {
            stopPlanning.Cancel();
            if(scan!=null)
            {
                try { await scan.ConfigureAwait(false); }
                catch(OperationCanceledException) when(stopPlanning.IsCancellationRequested) { }
                catch(Exception ex)
                {
                    logger.Warn("hunt.retreat.scan_failed",new Dictionary<string,object?>{["error"]=ex.GetType().Name});
                }
            }
            if(pending!=null)
            {
                try { await pending.ConfigureAwait(false); }
                catch(OperationCanceledException) when(stopPlanning.IsCancellationRequested) { }
                catch(Exception ex)
                {
                    logger.Warn("hunt.retreat.extension_failed",new Dictionary<string,object?>{["error"]=ex.GetType().Name});
                }
            }
        }
        if (active!=null)
        {
            active.Arrived=moved==HuntMove.Arrived;
            if (moved is HuntMove.Blocked or HuntMove.Died)
                active.Stop(moved==HuntMove.Blocked?"blocked":"died",game.WorldGeneration,_clock.GetUtcNow());
            RecordRetreat(latestWorld,run,"running");
        }
        run.Previous = at.Point;
        if (moved == HuntMove.Blocked)
        {
            run.FailedGoal = run.Goal;
            run.Blocked++;
            run.Failures++;
        }
        else if (moved == HuntMove.Arrived)
        {
            run.FailedGoal = null;
            run.Failures = 0;
        }
        run.Next = _clock.GetUtcNow();
        return true;
    }
}
