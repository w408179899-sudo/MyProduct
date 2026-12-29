using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private PullShift? _shiftEvent;
    private Guid? _resumePull;
    private long _shiftEnded;
    private bool CanApplyShift => CanWaitForPull && moveForPull && applyShift &&
        shiftPredictor is { Model:HuntLossModel.ShiftModel,Revision:not null };

    private HuntMonsterCircle[] PullZones(HuntWorld frame,HuntMonsters survey)
    {
        var zones=new List<HuntMonsterCircle>();
        foreach (var u in survey.Units)
        {
            if (u.Id==_engaged || !(u.Aggressive || u.IsElite) || u.Position is not { } position) continue;
            var high=u.IsElite || u.Level==null || u.Level-frame.PlayerLevel>=_monsterAvoidance.DangerLevelDifference;
            if (high && !_monsterAvoidance.DangerAvoidance) continue;
            zones.Add(new(position,high ? _monsterAvoidance.DangerRadius : _monsterAvoidance.LowAggressorRadius,
                _monsterAvoidance.FloorTolerance,high));
        }
        return zones.ToArray();
    }

    private static double PullMargin(HuntRoutePoint point,HuntMonsterCircle[] zones)
    {
        double margin=20;
        foreach (var zone in zones)
        {
            if (Math.Abs(point.Z-zone.Center.Z)>zone.HalfHeight) continue;
            double x=(double)(point.X-zone.Center.X), y=(double)(point.Y-zone.Center.Y);
            margin=Math.Min(margin,Math.Sqrt(x*x+y*y)-(double)zone.Radius);
        }
        return margin;
    }

    private static bool SafePullPath(HuntRoutePoint from,IReadOnlyList<HuntRoutePoint> points,int index,
        HuntRoutePoint target,HuntMonsterObstacles blocked,HuntMonsterCircle[] zones)
    {
        if (blocked.Blocks(from,points,index)) return false;
        for (int i=index;i<points.Count;i++)
        {
            var to=points[i];
            if (blocked.PatrolPenalty(from,to)>0 || zones.Any(c=>HuntMonsterObstacles.Intersects(from,to,c)))
                return false;
            from=to;
        }
        return !blocked.BlocksDanger(target,from) && blocked.PatrolPenalty(target,from)<=0 &&
            !zones.Any(c=>HuntMonsterObstacles.Intersects(target,from,c));
    }

    private async Task<bool> TryShiftPullAsync(HuntWorld frame,HuntMonsters survey,Guid battle,uint entry,
        CancellationToken token)
    {
        var origin=frame.Position;
        if (frame.Target.Position is not { } target || frame.TargetDistance is not >=10 ||
            frame.OnTaxi==true || navigation==null || frame.PlayerHealth is not { } initial) return false;
        var zones=PullZones(frame,survey);
        var margin=PullMargin(origin.Point,zones);
        if (margin is <0 or >6) return false;
        var obstacles=WithBlocks(CombatHazards(frame,survey,_engaged));
        var goals=Enumerable.Range(0,8).Select(i=>new HuntRoutePoint(
            origin.Point.X+5*(decimal)Math.Cos(i*Math.PI/4),
            origin.Point.Y+5*(decimal)Math.Sin(i*Math.PI/4),origin.Point.Z))
            .Where(p=>PullMargin(p,zones)>=margin+2).ToArray();
        if (goals.Length==0) return false;
        var started=_clock.GetTimestamp();
        var routes=navigation.PlanLocal(origin,goals,true,token,obstacles);
        var candidates=new List<(CoordinateRoute Route,double Margin,double? Risk,double Score)>();
        foreach (var path in routes.Take(goals.Length))
        {
            if (path==null || path.MapId!=origin.MapId || path.Start!=origin.Point ||
                path.Length is not (>0 and <=8) || path.Waypoints.Count==0 || path.ThroughDoor ||
                path.StartCorrection!=null || path.RecordedPassages!=0 || path.JumpWaypoints.Count!=0 ||
                path.TemporaryRetreat || path.AtFootOfSlope) continue;
            var end=path.Waypoints[^1];
            double length=0;
            var prior=origin.Point;
            foreach (var point in path.Waypoints)
            {
                length+=PathRecordingBuffer.Distance(prior,point);
                prior=point;
            }
            if (length>8 || Math.Abs(length-path.Length)>.5) continue;
            var distance=PathRecordingBuffer.Distance(end,target);
            var clearance=PullMargin(end,zones);
            if (clearance<margin+2 || distance>settings.AttackLimit || distance<6 ||
                Math.Abs(end.Z-origin.Point.Z)>_monsterAvoidance.FloorTolerance ||
                !SafePullPath(origin.Point,path.Waypoints,0,target,obstacles,zones) ||
                navigation.CheckAttackSight(origin with {Point=end},target,token)!=AttackSight.Clear) continue;
            var evidence=pullPredictor?.Buckets.GetValueOrDefault(HuntLossModel.PullKey(targetClass,entry,distance));
            double? risk=HuntLossModel.Supported(HuntLossModel.PullModel,evidence) ? evidence!.Probability : null;
            if (CanApplyPull && risk>=.6 ||
                AvoidRespawn(frame,battle,"shift","plan",target,path.Waypoints)) continue;
            candidates.Add((path,clearance,risk,clearance-.25*path.Length-(CanApplyPull ? 2*(risk??.5) : 0)));
        }
        if (candidates.Count==0) return false;
        var best=candidates.MaxBy(c=>c.Score);
        var goal=best.Route.Waypoints[^1];
        var shiftKey=HuntLossModel.ShiftKey(targetClass,entry,margin,best.Margin-margin,best.Route.Length);
        var history=shiftPredictor?.Buckets.GetValueOrDefault(shiftKey);
        double? predicted=HuntLossModel.Supported(HuntLossModel.ShiftModel,history) ? history!.Probability : null;
        var veto=CanApplyShift && predicted>=.6;
        _shiftEvent=new(Guid.NewGuid(),battle,entry,margin,best.Margin,best.Route.Length,
            (float)goal.X,(float)goal.Y,(float)goal.Z,candidates.Count,best.Risk,veto?"veto":"moving",0,
            shiftPredictor?.Revision,history?.Samples??0,predicted);
        if (veto) return false;
        var progress=new HuntRouteProgress();
        var walk=best.Route.ToWalkRequest(settings.NavigationReach);
        var request=progress.Track(CanApplyRespawn ? walk with {SmoothGround=null}:walk);
        var lastScan=started;
        var lastSurvey=survey;
        string result="interrupted";
        bool stopped=false;
        bool Stop(string reason) { stopped=true; result=reason; return false; }
        async Task<bool> Guard(HuntWorld next,CancellationToken ct,bool force,bool arrival=false)
        {
            if (stopped) return false;
            if (next.Session!=frame.Session || next.Position.MapId!=origin.MapId || next.Life!=HuntLife.Alive ||
                PathRecordingBuffer.Distance(origin.Point,next.Position.Point)>8.5 ||
                next.Target.Id!=_engaged || !next.Target.Defending || !next.Target.Eligible ||
                next.Target.BlockedByClaim || next.Target.Health<=0 || next.Target.Position is not { } enemy ||
                next.PlayerCastingOrChanneling || next.OnTaxi==true || next.LocalPets.Any(p=>p.InCombat) ||
                next.TargetDistance<=settings.MeleeReach || next.TargetDistance>settings.AttackLimit ||
                next.PlayerHealth is not { } hp || hp.Maximum!=initial.Maximum) return Stop("interrupted");
            if (hp.Current<initial.Current) return Stop("damaged");
            if (_clock.GetElapsedTime(started).TotalMilliseconds>=1800) return Stop("timeout");
            if (game.CurrentPressure is { } pressure &&
                (pressure.OnPlayer>1 || pressure.OnPet>0)) return Stop("added");
            if (AvoidRespawn(next,battle,"shift",arrival?"arrival":"move",enemy,
                progress.Points,progress.NextPoint)) return Stop("interrupted");
            if (!force && _clock.GetElapsedTime(lastScan).TotalMilliseconds<300) return true;
            var current=await game.ReadMonstersInSessionAsync(next.Session,ct).ConfigureAwait(false);
            if (current==null || current.Session!=frame.Session || current.Incomplete || current.Contacts.Count!=0 ||
                ReferenceEquals(lastSurvey,current)) return Stop("unsafe");
            lastScan=_clock.GetTimestamp();
            lastSurvey=current;
            if (current.Units.Any(u=>u.Id!=_engaged && next.IsDefenseTarget(u))) return Stop("added");
            if (!SafeHold(next,current) || !current.Units.Any(u=>u.Id==_engaged && u.EntryId==entry))
                return Stop("unsafe");
            var live=PullZones(next,current);
            if (PullMargin(goal,live)<margin+2 ||
                !SafePullPath(next.Position.Point,progress.Points,progress.NextPoint,enemy,
                    WithBlocks(CombatHazards(next,current,_engaged)),live) ||
                navigation.CheckAttackSight(next.Position with {Point=goal},enemy,ct)!=AttackSight.Clear)
                return Stop("unsafe");
            return _clock.GetElapsedTime(started).TotalMilliseconds<1800 || Stop("timeout");
        }
        try
        {
            var fresh=await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (PathRecordingBuffer.Distance(fresh.Position.Point,origin.Point)>.6 ||
                !await Guard(fresh,token,true).ConfigureAwait(false)) return true;
            SetState(HuntState.Fight);
            var moved=await MoveAsync(fresh,request,(next,ct)=>Guard(next,ct,false),token,recoveryStep:true)
                .ConfigureAwait(false);
            if (stopped) return true;
            if (moved==HuntMove.Blocked) result="blocked";
            if (moved!=HuntMove.Arrived) return true;
            var after=await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (PathRecordingBuffer.Distance(after.Position.Point,goal)>1 ||
                !await Guard(after,token,true,true).ConfigureAwait(false)) return true;
            result="arrived";
            _resumePull=battle;
            return true;
        }
        finally
        {
            _shiftEnded=_clock.GetTimestamp();
            _shiftEvent=_shiftEvent with {Result=result,
                DurationMs=(int)Math.Clamp(_clock.GetElapsedTime(started,_shiftEnded).TotalMilliseconds,0,int.MaxValue)};
        }
    }
}
