using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private bool CanApplySafeTime=>applySafeTime && escapeEnabled && applyPressureModel && collectTargets &&
        targetClass>0 && learning?.AllowsTrail==true && retreatModel is {Revision:not null,SafeTimes.Count:>0};

    private sealed class Retreat(DateTimeOffset started, double hp, HashSet<Guid> enemies)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly DateTimeOffset Started = started;
        internal readonly double StartHp = hp;
        internal readonly int Initial = enemies.Count;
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
            { FirstPlan=run.FirstPlan,RouteTrialId=run.RouteTrialId,Potion=run.Potion.Trace,Pursuit=run.Pursuit.Snapshot,Clearance=run.Clearance,SafeTime=run.SafeTime,TimeTrigger=run.TimeTrigger,TimePet=run.TimePet,Estimate=run.Estimate,Leg=run.Leg?.Trace,Trail=run.Trail,Model=retreatModel?.Revision, PredictedFailure=run.PredictedFailure, PressureTrigger=run.PressureTrigger };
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
            ["minimumHealth"]=run.Minimum, ["blocked"]=run.Blocked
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
            frame.PlayerHealth is { } resource && !resource.Below(45) && resource.Below(65);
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
            if (_maintenanceTrip != null || _recoveryState != null || frame.PlayerCastingOrChanneling ||
                (now < _nextRetreat && _retreatEvent?.Result!="safe") || frame.PlayerHealth is not { Maximum: > 0, Current: > 0 } hp ||
                (!hp.Below(45) && !early && trial==null) || !(frame.PlayerInCombat == true || frame.Target.Defending ||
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
                (pressure!.OnPlayer,pressure.OnPet,pressure.Elites,pressure.HighLevel))) return false;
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
            if (pursuing.Count == 0 || trial==null && pursuing.Count < 2 && !hp.Below(25) &&
                !survey.Units.Any(u => pursuing.Contains(u.Id) && u.IsElite)) return false;
            _retreatGeneration=triggerGeneration;
            _retreat = new(now,100d*hp.Current/hp.Maximum,pursuing);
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
        var routes = navigation!.PlanLocal(at,goals,true,token,terrain);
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
        int risk=chosen.Risk;
        bool changedRoute=trail?.Switched==true || leg?.Switched==true;
        bool Enabled()=>leg!=null?CanApplyLeg:CanApplyTrail;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            game.WorldGeneration!=triggerGeneration || current.OnTaxi == true || current.PlayerCastingOrChanneling ||
            changedRoute && (!Enabled() || game.WorldGeneration!=generation || game.LastWorldVersion<=survey.Publication) ||
            PathRecordingBuffer.Distance(at.Point,current.Position.Point) > .6 ||
            current.PeaceConfirmed && !frame.PeaceConfirmed) return true;

        run.Goal = route.Waypoints[^1];
        run.Risk = risk;
        run.Legs++;
        RecordRetreat(current,run,"running");
        var nextCheck = DateTimeOffset.MinValue;
        var lastSurveyVersion=survey.Publication;
        var progress = new HuntRouteProgress();
        var walk=route.ToWalkRequest(settings.NavigationReach);
        var request = progress.Track(changedRoute ? walk with {SmoothGround=null} : walk);
        // Keep unavoidable crossings on the chosen escape, but never accept a different pursuer cutting in.
        var accepted=new HashSet<Guid>();
        if (!changedRoute && chosen.Crosses)
            foreach (var enemy in enemies)
                if (RetreatPlanner.Crosses(at.Point,route.Waypoints,0,enemy.Point)) accepted.Add(enemy.Id);
        LegWatch? active=null;
        async Task<bool> Continue(HuntWorld next,CancellationToken ct)
        {
            if (game.WorldGeneration!=triggerGeneration || next.Session != frame.Session || next.Life != HuntLife.Alive || next.OnTaxi == true ||
                next.PlayerCastingOrChanneling || _clock.GetUtcNow()-now > TimeSpan.FromSeconds(6)) return false;
            if (changedRoute && (!Enabled() || game.WorldGeneration!=generation ||
                settingsPending?.Invoke()==true)) return false;
            if (_clock.GetUtcNow() < nextCheck) return true;
            nextCheck = _clock.GetUtcNow().AddMilliseconds(450);
            var fresh = await game.ReadMonstersInSessionAsync(next.Session,ct).ConfigureAwait(false);
            if (fresh?.Session != next.Session || game.WorldGeneration!=triggerGeneration) return false;
            if (changedRoute && (game.WorldGeneration!=generation ||
                fresh.Publication<=lastSurveyVersion || fresh.Publication<=game.LastWorldVersion ||
                fresh.Incomplete || fresh.Contacts.Count!=0 ||
                fresh.Units.Any(u=>u.Position==null || u.Level is not >0 || u.Rank==null))) return false;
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
            var redirected=run.Pursuit.Observe(next,fresh,game.LastWorldVersion,threats);
            var cutOff=run.Pursuit.CutOff(RetreatPlanner.Positions(next,fresh,threats),
                accepted,next.Position.Point,progress.Points,progress.NextPoint);
            var damage=frame.PlayerHealth is {Maximum:>0} before && next.PlayerHealth is {Current:>0} after &&
                after.Maximum==before.Maximum && (before.Current-after.Current)*10d>=before.Maximum;
            var changed = FlightHazards(run,next,fresh,threats);
            var riskRose=RetreatPlanner.Risk(next.Position.Point,progress.Points,progress.NextPoint,changed)>risk;
            if (damage) run.Pursuit.DamageStops++;
            if (riskRose) run.Pursuit.RiskStops++;
            RecordRetreat(next,run,"running");
            if (changedRoute && threats.Any(id=>!fresh.Units.Any(u=>u.Id==id))) return false;
            if (!fresh.Incomplete && next.PeaceConfirmed && threats.Count == 0 &&
                !changed.Any(c => HuntMonsterObstacles.Intersects(next.Position.Point,next.Position.Point,c)))
                return false;
            return !cutOff && !redirected && !damage && !riskRose && threats.IsSubsetOf(pursuing);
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
        var moved = await MoveAsync(current,request,Continue,token,recoveryStep:true).ConfigureAwait(false);
        if (active!=null)
        {
            active.Arrived=moved==HuntMove.Arrived;
            if (moved is HuntMove.Blocked or HuntMove.Died)
                active.Stop(moved==HuntMove.Blocked?"blocked":"died",game.WorldGeneration,_clock.GetUtcNow());
            RecordRetreat(current,run,"running");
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
        run.Next = _clock.GetUtcNow().AddMilliseconds(120);
        return true;
    }
}
