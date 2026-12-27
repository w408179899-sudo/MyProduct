using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private bool CanPack => packMove && settings.Mode==HuntMode.Free && settings.SmartTargeting &&
        !settings.ContestMonster && navigation!=null && learning!=null;
    private PackMove? _formation;
    private ElitePatrol _packPatrol=new();

    private sealed record Pair(NearbyMonster First,NearbyMonster Second,HuntMonsterObstacles Obstacles,
        HuntMonsterCircle[] Zones)
    {
        internal HuntRoutePoint A => First.Position!.Value;
        internal HuntRoutePoint B => Second.Position!.Value;
        internal bool Close(HuntRoutePoint p,double range) =>
            PathRecordingBuffer.Distance(p,A)<=range && PathRecordingBuffer.Distance(p,B)<=range;
    }

    private Pair? PackPair(HuntWorld world,HuntMonsters survey,Pair? expected=null)
    {
        if (survey.Session!=world.Session || survey.Incomplete || survey.Contacts.Count!=0 ||
            survey.Units.Count is <2 or >24 || world.Target.Position is not { } target ||
            survey.Units.DistinctBy(u=>u.Id).Count()!=survey.Units.Count ||
            survey.Units.Any(u=>u.Id==Guid.Empty || u.Position==null || u.Level is not >0 || u.Rank==null))
            return null;
        var pair=survey.Units.Where(world.IsDefenseTarget).OrderByDescending(u=>u.Id==_engaged).ToArray();
        if (pair.Length!=2 || pair[0].Id!=_engaged || pair.Any(u=>u.Target!=world.Session.Player ||
            u.Tapped || u.EntryId==0 || u.Rank!=MonsterRank.Normal || u.Health is not >0 ||
            u.MaxHealth is not >0 || u.MaxHealth<u.Health ||
            u.Level-world.PlayerLevel>=_monsterAvoidance.DangerLevelDifference ||
            Math.Abs(u.Position!.Value.Z-world.Position.Point.Z)>_monsterAvoidance.FloorTolerance) ||
            PathRecordingBuffer.Distance(pair[0].Position!.Value,target)>1) return null;
        static bool Same(NearbyMonster a,NearbyMonster b) =>
            a.Id==b.Id && a.EntryId==b.EntryId && a.Level==b.Level && a.MaxHealth==b.MaxHealth;
        if (expected!=null && (!Same(expected.First,pair[0]) || !Same(expected.Second,pair[1]))) return null;
        var others=survey.Units.Where(u=>!world.IsDefenseTarget(u)).ToArray();
        var blocked=HuntMonsterObstacles.From(others,world.PlayerLevel,IsFreeHunt,_monsterAvoidance);
        var live=_packPatrol.Observe(world,others,blocked,_monsterAvoidance,_clock.GetUtcNow(),includeOrdinary:true);
        return new(pair[0],pair[1],WithBlocks(live),PullZones(world,new(world.Session,others)));
    }

    private async Task<bool> TryPackAsync(HuntWorld frame,SkillCombatFrame combat,AttackSight? sight,CancellationToken token)
    {
        if (game.CurrentPack is not { } signal || navigation==null || !ReferenceEquals(signal.World,frame) ||
            signal.Generation==Guid.Empty || signal.Publication!=game.LastWorldVersion ||
            signal.Survey.Publication<=0 || signal.Survey.Publication>=signal.Publication ||
            !signal.Evidence.Valid || signal.Evidence.Battle==_formation?.Evidence.Battle ||
            combat.Busy || combat.Session!=frame.Session || combat.Target!=_engaged || sight!=AttackSight.Clear ||
            frame.PlayerHealth is not { } hp || hp.Below(80) || frame.TargetDistance is not >=0 || frame.TargetDistance>settings.MeleeReach)
            return false;
        var origin=frame.Position;
        bool Ready(HuntWorld w) => game.WorldGeneration==signal.Generation &&
            learning?.AllowsPack==true && learning.ActiveBattle==signal.Evidence.Battle &&
            w.Session==frame.Session && w.Position.MapId==origin.MapId && w.Life==HuntLife.Alive &&
            w.PlayerLevel is >0 && w.PlayerLevel==frame.PlayerLevel && w.PlayerInCombat==true &&
            !w.PlayerCastingOrChanneling && w.OnTaxi!=true && !w.HasActivePet && w.Target.Id==_engaged &&
            w.Target is {Defending:true,Eligible:true,BlockedByClaim:false,MaximumHealth:>0} &&
            w.Target.Health>w.Target.MaximumHealth/5 && w.PlayerHealth?.Maximum==hp.Maximum &&
            !_engagedClearingAggressor && !_leavingDanger && _maintenanceTrip==null &&
            _recoveryState==null && _careRecovery==null && actions?.BreakActive!=true &&
            settingsPending?.Invoke()!=true && !_skills.HasPendingAction && _chainPending==null &&
            _pullEvent?.Result!="waiting" && _resumePull==null;
        if (!Ready(frame) || PackPair(frame,signal.Survey) is not { } pair ||
            pair.Close(origin.Point,5) || !pair.Close(origin.Point,10)) return false;
        var start=_clock.GetTimestamp();
        double Elapsed() => _clock.GetElapsedTime(start).TotalMilliseconds;
        var distance=PathRecordingBuffer.Distance(origin.Point,pair.B);
        var goals=new List<HuntRoutePoint>();
        foreach (double range in new[]{4.4,4,3.5,3})
        {
            var k=(decimal)(1-range/distance);
            var point=new HuntRoutePoint(origin.Point.X+k*(pair.B.X-origin.Point.X),
                origin.Point.Y+k*(pair.B.Y-origin.Point.Y),origin.Point.Z);
            if (pair.Close(point,4.5) && PathRecordingBuffer.Distance(point,pair.A)<=settings.MeleeReach &&
                PathRecordingBuffer.Distance(origin.Point,point)<=5) goals.Add(point);
        }
        if (goals.Count==0) return false;
        bool Safe(Pair group,HuntRoutePoint here,IReadOnlyList<HuntRoutePoint> points,int index,
            HuntRoutePoint end,CancellationToken ct) =>
            group.Close(end,5) && PathRecordingBuffer.Distance(end,group.A)<=settings.MeleeReach &&
            SafePullPath(here,points,index,group.A,group.Obstacles,group.Zones) &&
            SafePullPath(here,points,index,group.B,group.Obstacles,group.Zones) &&
            navigation.CheckAttackSight(origin with {Point=end},group.A,ct)==AttackSight.Clear &&
            navigation.CheckAttackSight(origin with {Point=end},group.B,ct)==AttackSight.Clear;

        var routes=new List<CoordinateRoute>();
        foreach (var route in navigation.PlanLocal(origin,goals,true,token,pair.Obstacles).Take(goals.Count))
        {
            if (route==null || route.MapId!=origin.MapId || route.Start!=origin.Point || route.ThroughDoor ||
                route.StartCorrection!=null || route.TemporaryRetreat || route.AtFootOfSlope ||
                route.JumpWaypoints.Count!=0 || route.RecordedPassages!=0 || route.Waypoints.Count==0 ||
                route.Length is not (>0 and <=5)) continue;
            var prev=origin.Point;
            double total=0;
            foreach (var point in route.Waypoints)
            {
                total+=PathRecordingBuffer.Distance(prev,point);
                prev=point;
            }
            if (total>5 || Math.Abs(total-route.Length)>.25 || !pair.Close(prev,4.5) ||
                route.Waypoints.Any(p=>PathRecordingBuffer.Distance(p,pair.A)>settings.MeleeReach) ||
                !Safe(pair,origin.Point,route.Waypoints,0,prev,token) ||
                AvoidRespawn(frame,signal.Evidence.Battle,"pack","plan",pair.A,route.Waypoints,0,pair.B)) continue;
            routes.Add(route);
        }
        if (routes.Count==0 || Elapsed()>=500 || !Ready(frame) || game.LastWorldVersion!=signal.Publication)
            return false;
        var best=routes.MinBy(r=>r.Length)!;
        var goal=best.Waypoints[^1];
        var trace=new PackMove(Guid.NewGuid(),signal.Evidence,best.Length,(float)goal.X,(float)goal.Y,(float)goal.Z,
            routes.Count,"moving",0);
        _formation=trace;
        var progress=new HuntRouteProgress();
        var request=progress.Track(best.ToWalkRequest(settings.NavigationReach) with {ReachDistance=.4m,SmoothGround=null});
        var lastScan=start;
        var version=signal.Survey.Publication;
        string result="interrupted";
        bool stopped=false;
        bool Stop(string reason) { stopped=true; result=reason; return false; }
        async Task<bool> Guard(HuntWorld w,CancellationToken ct,bool force,bool finish=false)
        {
            if (stopped) return false;
            if (!Ready(w) || game.LastWorldVersion<=signal.Publication ||
                PathRecordingBuffer.Distance(w.Position.Point,origin.Point)>5.5) return Stop("interrupted");
            if (w.PlayerHealth!.Value.Current<hp.Current) return Stop("damaged");
            if (Elapsed()>=1800) return Stop("timeout");
            if (game.CurrentPressure is {OnPlayer:>2} or {OnPet:>0}) return Stop("added");
            if (!force && _clock.GetElapsedTime(lastScan).TotalMilliseconds<300)
                return !AvoidRespawn(w,signal.Evidence.Battle,"pack","move",pair.A,progress.Points,progress.NextPoint,pair.B)
                    || Stop("interrupted");
            var survey=await game.ReadMonstersInSessionAsync(w.Session,ct).ConfigureAwait(false);
            if (survey==null || survey.Publication<=version || survey.Publication<=game.LastWorldVersion ||
                !Ready(w)) return Stop("unsafe");
            version=survey.Publication;
            lastScan=_clock.GetTimestamp();
            if (survey.Units.Count(w.IsDefenseTarget)>2) return Stop("added");
            if (PackPair(w,survey,pair) is not { } group) return Stop("unsafe");
            if (AvoidRespawn(w,signal.Evidence.Battle,"pack",finish?"arrival":"move",group.A,
                progress.Points,progress.NextPoint,group.B)) return Stop("interrupted");
            bool close=group.Close(w.Position.Point,5);
            if (!Safe(group,w.Position.Point,progress.Points,progress.NextPoint,goal,ct) ||
                finish && !close) return Stop("unsafe");
            if (Elapsed()>=1800) return Stop("timeout");
            if (!finish && close && (force || PathRecordingBuffer.Distance(w.Position.Point,goal)>.6)) return Stop("alreadyClose");
            return true;
        }
        try
        {
            var fresh=await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (PathRecordingBuffer.Distance(fresh.Position.Point,origin.Point)>.5 ||
                !await Guard(fresh,token,true).ConfigureAwait(false)) return true;
            SetState(HuntState.Fight);
            var moved=await MoveAsync(fresh,request,(w,ct)=>Guard(w,ct,false),token,recoveryStep:true).ConfigureAwait(false);
            if (stopped) return true;
            if (moved==HuntMove.Blocked) result="blocked";
            if (moved!=HuntMove.Arrived) return true;
            var after=await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (game.LastWorldVersion>version && PathRecordingBuffer.Distance(after.Position.Point,goal)<=.6 &&
                await Guard(after,token,true,true).ConfigureAwait(false)) result="arrived";
            return true;
        }
        finally
        {
            _formation=trace with {Result=result,DurationMs=(int)Math.Clamp(Elapsed(),0,int.MaxValue)};
        }
    }
}
