using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

// Runs on a private trace of the walk's resident surface. No game reads or input.
internal static class FlightFan
{
    internal sealed record Choice(CoordinateRoute Route,int Degrees,int Before,int After,HuntLossBucket? Evidence);

    internal static int Cost(HuntRoutePoint here,IReadOnlyList<HuntRoutePoint> path,int first,
        HuntMonsterCircle[] hazards,HuntRoutePoint[] enemies)
    {
        if(first>=path.Count) return 0;
        var risk=RetreatPlanner.Risk(here,path,first,hazards)*10;
        foreach(var enemy in enemies)
            if(RetreatPlanner.Crosses(here,path,first,enemy)) risk+=20;
        // A route skimming a pack is less desirable than one with room for it to move.
        foreach(var hazard in hazards)
        {
            var margin=hazard with {Radius=hazard.Radius+4};
            var from=here;
            for(var i=first;i<path.Count;i++)
            {
                if(HuntMonsterObstacles.Intersects(from,path[i],margin)) { risk++; break; }
                from=path[i];
            }
        }
        return risk;
    }

    internal static Choice? Scan(RoutePosition at,HuntRoutePoint origin,HuntRoutePoint[] remaining,
        SmoothGround ground,HuntMonsterObstacles terrain,HuntMonsterCircle[] hazards,HuntRoutePoint[] enemies,
        int count,byte role,HuntLossModel? model,CancellationToken token)
    {
        var here=at.Point;
        if(remaining.Length==0 || count==0 || enemies.Length==0 ||
            RetreatPlanner.Distance(here,remaining[^1])<10) return null;
        var before=Cost(here,remaining,0,hazards,enemies);
        if(before==0) return null;
        var aim=remaining.FirstOrDefault(p=>RetreatPlanner.Distance(here,p)>4,remaining[^1]);
        var yaw=Math.Atan2((double)(aim.Y-here.Y),(double)(aim.X-here.X));
        var room=before<10 ? hazards.Select(c=>c with {Radius=c.Radius+7}).ToArray() : null;
        var trace=ground.Open();
        Choice? best=null;
        double bestScore=double.MaxValue;
        foreach(var turn in new[]{15,-15,30,-30,45,-45,60,-60})
        {
            var heading=yaw+turn*Math.PI/180;
            var dx=(decimal)Math.Cos(heading)*8;
            var dy=(decimal)Math.Sin(heading)*8;
            var path=new List<HuntRoutePoint>(12);
            var from=here;
            for(int step=1;step<=12;step++)
            {
                token.ThrowIfCancellationRequested();
                var probe=new HuntRoutePoint(here.X+step*dx,here.Y+step*dy,from.Z);
                if(trace(from,probe) is not {Clearance:>=.65} hit || Math.Abs(hit.End.Z-from.Z)>2 ||
                    RetreatPlanner.Distance(probe,hit.End)>.35 || terrain.Blocks(from,hit.End) ||
                    ground.Obstacles.Blocks(from,hit.End) ||
                    RetreatPlanner.Distance(origin,hit.End)<=RetreatPlanner.Distance(origin,from)) break;
                path.Add(hit.End);
                from=hit.End;
            }
            // Do not make the last visible point before a ledge the destination.
            if(path.Count<12 && path.Count>0) path.RemoveAt(path.Count-1);
            if(path.Count<6 || enemies.Any(e=>RetreatPlanner.Distance(e,path[^1])<=RetreatPlanner.Distance(e,here))) continue;
            var after=Cost(here,path,0,hazards,enemies);
            if(after>=10 || after>=before || before<10 && (after!=0 || Math.Abs(turn)>30)) continue;
            if(room!=null && RetreatPlanner.Risk(here,path,0,room)>0) continue;
            var evidence=model?.FlightTurns?.GetValueOrDefault(FlightTurn.Key(role,count,turn,before));
            // Evidence can break close ties, never buy passage through a hazard.
            var score=after*100+Math.Abs(turn)*.3+(12-path.Count)*2+10*(evidence?.Probability??.5);
            if(score>=bestScore) continue;
            bestScore=score;
            best=new(new(at.MapId,here,path.ToArray(),8*path.Count)
                {SmoothGround=ground with {FirstSmoothLeg=0,CenteredCorners=[]}},turn,before,after,evidence);
        }
        return best;
    }
}
