using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

// Bounded evidence for the first flight leg. A kill is not a clear survey.
internal sealed class RetreatTrail
{
    private sealed record Mark(HuntRoutePoint Point,DateTimeOffset At,DateTimeOffset? KilledAt);
    private readonly List<Mark> _marks=[];
    private readonly List<Mark> _kills=[];
    private SkillGameSession? _session;
    private Guid _generation;
    private long _publication;
    private DateTimeOffset _last;
    private HuntRoutePoint? _position;

    internal void Update(HuntWorld frame,Guid generation,DateTimeOffset now)
    {
        var point=frame.Position.Point;
        if (_session!=frame.Session || _generation!=generation || generation==Guid.Empty ||
            frame.Life!=HuntLife.Alive || frame.OnTaxi==true || now<_last ||
            _position is { } old && PathRecordingBuffer.Distance(old,point)>35)
        {
            _marks.Clear();
            _kills.Clear();
            _publication=0;
        }
        _generation=generation;
        _session=frame.Session;
        _position=point;
        _last=now;
        while (_marks.Count>0 && (now-_marks[0].At).TotalSeconds>45) _marks.RemoveAt(0);
        while (_kills.Count>0 && (now-_kills[0].At).TotalSeconds>45) _kills.RemoveAt(0);
    }

    internal void Kill(HuntWorld frame,HuntRoutePoint point,Guid generation,DateTimeOffset now)
    {
        Update(frame,generation,now);
        if (generation==Guid.Empty || frame.Life!=HuntLife.Alive || frame.OnTaxi==true ||
            PathRecordingBuffer.Distance(frame.Position.Point,point)>35) return;
        _kills.Add(new(point,now,null));
        if (_kills.Count>12) _kills.RemoveAt(0);
    }

    internal bool Observe(HuntWorld frame,HuntMonsters survey,Guid generation,DateTimeOffset now,
        MonsterAvoidanceSettings settings,bool duringFlight)
    {
        Update(frame,generation,now);
        if (generation==Guid.Empty || frame.Session!=survey.Session || survey.Publication<=_publication ||
            frame.Life!=HuntLife.Alive || frame.OnTaxi==true) return false;
        _publication=survey.Publication;
        if (survey.Incomplete || survey.Contacts.Count!=0 || frame.PlayerLevel is not >0 ||
            survey.Units.Any(u=>u.Position==null || u.Id==Guid.Empty || u.Level is not >0 || u.Rank==null))
        {
            _marks.Clear();
            return false;
        }
        bool clear=true;
        foreach (var u in survey.Units)
        {
            bool chasing=frame.IsDefenseTarget(u);
            if (chasing) clear=false;
            if (chasing && duringFlight || !u.Aggressive && !u.IsElite && !chasing) continue;
            var danger=u.IsElite || u.Level-frame.PlayerLevel>=settings.DangerLevelDifference;
            var zone=new HuntMonsterCircle(u.Position!.Value,danger?settings.DangerRadius:
                settings.LowAggressorRadius,settings.FloorTolerance,danger);
            bool Inside(HuntRoutePoint p)=>HuntMonsterObstacles.Intersects(p,p,zone);
            if (Inside(frame.Position.Point)) clear=false;
            _marks.RemoveAll(m=>Inside(m.Point));
            _kills.RemoveAll(m=>Inside(m.Point));
        }
        if (!duringFlight && clear && frame.PeaceConfirmed && !frame.Target.Defending &&
            frame.PlayerInCombat==false && !frame.LocalPets.Any(p=>p.InCombat))
        {
            var point=frame.Position.Point;
            var killed=_kills.LastOrDefault(k=>PathRecordingBuffer.Distance(k.Point,point)<=6);
            _marks.RemoveAll(m=>PathRecordingBuffer.Distance(m.Point,point)<1.5);
            _marks.Add(new(point,now,killed?.At));
            if (_marks.Count>32) _marks.RemoveAt(0);
        }
        return true;
    }

    private TrailOption? Describe(CoordinateRoute route,DateTimeOffset now)
    {
        if (route.Length is not (>=4 and <=45) || route.ThroughDoor || route.TemporaryRetreat ||
            route.AtFootOfSlope || route.RecordedPassages!=0 || route.StartCorrection!=null ||
            route.JumpWaypoints.Count!=0 || route.Waypoints.Count==0) return null;
        var from=route.Start;
        double length=0;
        foreach (var to in route.Waypoints)
        {
            length+=PathRecordingBuffer.Distance(from,to);
            from=to;
        }
        if (Math.Abs(length-route.Length)>.5 || length is <4 or >45) return null;
        int samples=(int)Math.Ceiling(length/2),covered=0,step=1;
        int? oldest=null;
        bool cleared=false;
        from=route.Start;
        double walked=0;
        foreach (var to in route.Waypoints)
        {
            var segment=PathRecordingBuffer.Distance(from,to);
            while (segment>0 && step<=samples && step*length/samples<=walked+segment+.00001)
            {
                decimal k=(decimal)Math.Clamp((step*length/samples-walked)/segment,0,1);
                var p=new HuntRoutePoint(from.X+(to.X-from.X)*k,from.Y+(to.Y-from.Y)*k,from.Z+(to.Z-from.Z)*k);
                for (int i=_marks.Count-1;i>=0;i--)
                {
                    var mark=_marks[i];
                    if (Math.Abs(mark.Point.Z-p.Z)>2 || PathRecordingBuffer.Distance(mark.Point,p)>3) continue;
                    if (now-mark.At>TimeSpan.FromSeconds(45)) continue;
                    covered++;
                    cleared|=mark.KilledAt is { } killed && now-killed<=TimeSpan.FromSeconds(45);
                    oldest=Math.Max(oldest??0,(int)(now-mark.At).TotalMilliseconds);
                    break;
                }
                step++;
            }
            walked+=segment;
            from=to;
        }
        return new(samples,covered,cleared && covered*2>=samples,oldest,length);
    }

    internal (RetreatPlanner.Candidate Route,LegDecision? Decision) SelectLeg(
        IReadOnlyList<RetreatPlanner.Candidate> routes,RetreatPlanner.Candidate best,
        DateTimeOffset now,byte role,double hp,int enemies,double nearest,int number,HuntLossModel? model,bool apply)
    {
        if (now<_last || now-_last>TimeSpan.FromSeconds(1) || role==0 || best.Risk!=0 ||
            best.Crosses || best.Gain<=0 || Describe(best.Route,now) is not { } path) return (best,null);
        if (model is not {Model:LegDecision.Family,Revision:not null}) model=null;
        var choice=new LegDecision(number,hp,enemies,nearest,new(path,best.Gain),null,model?.Revision,false);
        LegOption Score(LegOption option)
        {
            var bucket=model?.Buckets.GetValueOrDefault(choice.Key(role,option));
            return option with {Path=option.Path with {Support=bucket?.Samples??0,
                Risk=bucket?.Samples>=20?bucket.Probability:null}};
        }
        var original=Score(choice.Original);
        LegOption? alternative=null;
        var suggested=best;
        foreach (var r in routes)
        {
            if (r==best || r.Risk!=0 || r.Crosses || r.Score>best.Score+2 || r.Gain<=0 ||
                r.Gain<best.Gain-1.5 || Describe(r.Route,now) is not { } other) continue;
            var option=new LegOption(other,r.Gain);
            if (choice.Key(role,option)==choice.Key(role,original)) continue;
            var candidate=Score(option);
            if (alternative!=null && (candidate.Path.Risk??1,r.Score)
                .CompareTo((alternative.Path.Risk??1,suggested.Score))>=0) continue;
            suggested=r;
            alternative=candidate;
        }
        bool change=apply && original.Path.Risk is double current && alternative?.Path.Risk is double next &&
            next<=.30 && next+.10<=current;
        return (change?suggested:best,choice with {Original=original,Alternative=alternative,Switched=change});
    }

    internal (RetreatPlanner.Candidate Route,TrailDecision? Decision) Select(
        IReadOnlyList<RetreatPlanner.Candidate> routes,RetreatPlanner.Candidate best,
        DateTimeOffset now,byte role,double hp,int enemies,HuntLossModel? model,bool apply)
    {
        if (_marks.Count==0 || now<_last || now-_last>TimeSpan.FromSeconds(1) || role==0 ||
            best.Risk!=0 || best.Crosses || best.Gain<=0 || Describe(best.Route,now) is not { } original)
            return (best,null);
        if (model is not {Model:TrailDecision.Family,Revision:not null}) model=null;
        TrailOption Score(TrailOption path)
        {
            var bucket=model?.Buckets.GetValueOrDefault(TrailDecision.Key(role,hp,enemies,path));
            return path with {Support=bucket?.Samples??0,Risk=bucket?.Samples>=20?bucket.Probability:null};
        }
        original=Score(original);
        TrailOption? alternative=null;
        var suggested=best;
        foreach (var r in routes)
        {
            if (r==best || r.Risk!=0 || r.Crosses || r.Score>best.Score+2 || r.Gain<=0 ||
                r.Gain<best.Gain-1.5 || Describe(r.Route,now) is not { } path || path.Band<=original.Band) continue;
            var candidate=Score(path);
            if (alternative!=null && (candidate.Risk??1,candidate.Band*-1,r.Score)
                .CompareTo((alternative.Risk??1,alternative.Band*-1,suggested.Score))>=0) continue;
            suggested=r;
            alternative=candidate;
        }
        if (original.Band==0 && alternative==null) return (best,null);
        bool change=apply && original.Risk is double current && alternative?.Risk is double next &&
            next<=.30 && next+.10<=current;
        return (change?suggested:best,new(original,alternative,model?.Revision,change));
    }
}
