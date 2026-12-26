using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private bool CanTrialReturn => returnTrial && collectTargets && settings.Mode==HuntMode.Free &&
        learning?.AllowsTrail==true;
    private bool CanApplyReturn => !returnTrial && applyReturn && collectTargets && settings.Mode==HuntMode.Free &&
        learning?.AllowsTrail==true && returnModel is {Model:ReturnForecast.Family,Revision:not null};

    private static bool PeacefulReturn(HuntWorld f) => f.PeaceConfirmed && f.PlayerInCombat==false &&
        !f.LocalPets.Any(p=>p.InCombat) && !f.Target.Defending && f.OnTaxi!=true && !f.PlayerCastingOrChanneling;

    private ReturnForecast ReturnPoint(MaintenanceTrip trip,HuntRoutePoint start)
    {
        static int Cell(decimal v,decimal width=20) => (int)Math.Floor(v/width);
        var b=trip.Resume;
        return new(Cell(start.X),Cell(start.Y),Cell(start.Z,5),Cell(b.X),Cell(b.Y),Cell(b.Z,5),
            _clock.GetUtcNow().ToUnixTimeMilliseconds(),(long)_clock.GetElapsedTime(trip.ReturnStart!.Value).TotalMilliseconds);
    }

    // One extra ground plan at most. Both routes must already avoid all observed and forecast hazards.
    private ReturnRoute CompareReturn(HuntWorld frame, MaintenanceTrip trip, ReturnThreat[] threats,
        ReturnRoute current,HuntMonsterObstacles baseline,Func<HuntMonsterObstacles,CoordinateRoute?> plan,long observedAt)
    {
        static bool Ordinary(CoordinateRoute r)=>r is {ThroughDoor:false,RecordedPassages:0,JumpWaypoints.Count:0,
            StartCorrection:null,TemporaryRetreat:false,Waypoints.Count:>0,Length:>0 and <100000} &&
            r.Waypoints.All(p=>Math.Abs(p.Z-r.Start.Z)<=3);

        var first=current.Path;
        if (!collectTargets || settings.Mode!=HuntMode.Free || !CanTrialReturn &&
            returnModel is not {Model:ReturnForecast.Family,Revision:not null} ||
            trip.ReturnStep!=0 || trip.ComparedReturn || trip.ReturnTaxi || !PeacefulReturn(frame) ||
            current is not {Reason:"detour",Forecasts:0,Original:>0 and <100000} ||
            threats.Length is 0 or >24 || threats.Any(t=>!t.Known || t.Priority>2 || t.Id==Guid.Empty) ||
            threats.Select(t=>t.Id).Distinct().Count()!=threats.Length || !Ordinary(first) ||
            RouteFollower.Distance(first.Waypoints[^1],trip.Resume)>10 ||
            _clock.GetElapsedTime(observedAt)>=MovingScanInterval) return current;

        var areas=threats.Select(t=>t.Area).ToArray();
        var dx=(double)(trip.Resume.X-first.Start.X);
        var dy=(double)(trip.Resume.Y-first.Start.Y);
        var len=Math.Sqrt(dx*dx+dy*dy);
        if (len<20 || areas.Any(t=>Math.Abs(t.Center.Z-first.Start.Z)>3 ||
            HuntMonsterObstacles.Intersects(first.Start,first.Start,t))) return current;
        // Determine which side of the blocker the path crosses at its longitudinal position.
        int Side(CoordinateRoute path,HuntMonsterCircle threat)
        {
            var center=threat.Center;
            var from=path.Start;
            int side=0;
            double Along(HuntRoutePoint p)=>(double)(p.X-center.X)*dx+(double)(p.Y-center.Y)*dy;
            double Across(HuntRoutePoint p)=>((double)(p.Y-center.Y)*dx-(double)(p.X-center.X)*dy)/len;
            if (Along(from)>=0 || Along(path.Waypoints[^1])<=0) return 0;
            foreach (var to in path.Waypoints)
            {
                var a=Along(from);
                var b=Along(to);
                if (a<0 && b>=0)
                {
                    if (side!=0) return 0;
                    var offset=Across(from)+(Across(to)-Across(from))*(-a/(b-a));
                    if (Math.Abs(offset)<(double)threat.Radius) return 0;
                    side=Math.Sign(offset);
                }
                from=to;
            }
            return side;
        }
        var side=Side(first,areas[0]);
        if (side==0 || areas.Skip(1).Any(area=>Side(first,area)!=side)) return current;
        static int Cell(decimal x,decimal width)=>(int)Math.Floor(x/width);
        ReturnRoute Decide(CoordinateRoute? other)
        {
            var members=ReturnCluster.Ordered(threats.Select(t=>new ReturnBlocker(
                Cell(t.Area.Center.X,10),Cell(t.Area.Center.Y,10),Cell(t.Area.Center.Z,5),t.Priority,
                (int)Math.Ceiling(t.Area.Radius*10))));
            var anchor=members[0];
            var trial=CanTrialReturn;
            var pair=new ReturnChoice(anchor.X,anchor.Y,anchor.Z,
                new(first.Length,side),other==null?new(0,0):new(other.Length,-side),trial,false,trial ? .5 : 1)
                {Cluster=members.Length>1?new(members):null};
            pair=pair.Score(first.MapId,ReturnPoint(trip,first.Start),current.Original,returnModel);
            bool use=pair.Trial ? ReturnChoice.Assigned(trip.ReturnId) : CanApplyReturn && pair.Suggested;
            return current with {Path=use && other!=null?other:first,Choice=pair with {Applied=use}};
        }
        if (compareReturnWait)
        {
            if (first.Length<current.Original+10 || ActiveRespawnZones(frame).Length!=0 ||
                areas.Any(area=>RouteFollower.Distance(area.Center,first.Start)<(double)area.Radius+25)) return current;
            trip.ComparedReturn=true;
            return Decide(null);
        }
        // Block the original side for the entire cluster. Never propose weaving through the group.
        HuntMonsterCircle Exclusion(HuntMonsterCircle threat)
        {
            var center=threat.Center;
            var point=center with {X=center.X-(decimal)(side*dy/len)*threat.Radius,
                Y=center.Y+(decimal)(side*dx/len)*threat.Radius};
            return threat with {Center=point,Radius=threat.Radius*1.5m,Predicted=true};
        }
        var limits=baseline.WithForecasts([..areas,..ActiveRespawnZones(frame),..areas.Select(Exclusion)]);
        trip.ComparedReturn=true;
        var second=plan(limits);
        if (second==null || !Ordinary(second) || second.MapId!=first.MapId || second.Start!=first.Start ||
            RouteFollower.Distance(second.Waypoints[^1],first.Waypoints[^1])>1 ||
            RouteFollower.Distance(second.Waypoints[^1],trip.Resume)>10 ||
            second.Length>Math.Min(first.Length*1.15,first.Length+20) || limits.Blocks(second) ||
            areas.Any(area=>Side(second,area)!=-side) || _clock.GetElapsedTime(observedAt)>=MovingScanInterval) return current;

        return Decide(second);
    }
}
