using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal static class RetreatPlanner
{
    internal static HuntRoutePoint[] Goals(HuntRoutePoint start, int attempts)
    {
        // Shorter, offset rays permit a second attempt around a blocked corner.
        var stride = attempts == 0 ? 18 : 9;
        return Enumerable.Range(0,16).Select(i =>
        {
            var angle = (i + attempts * .5) * Math.PI / 8;
            return new HuntRoutePoint(start.X + stride * (decimal)Math.Cos(angle),
                start.Y + stride * (decimal)Math.Sin(angle),start.Z);
        }).ToArray();
    }

    // Extend the escape heading rather than choosing a new local origin each turn.
    internal static HuntRoutePoint[] Ahead(HuntRoutePoint origin,HuntRoutePoint at)
    {
        var heading=Math.Atan2((double)(at.Y-origin.Y),(double)(at.X-origin.X));
        return new[]{0,1,-1,2,-2,3,-3}.Select(i=>heading+i*Math.PI/8)
            .Select(angle=>new HuntRoutePoint(at.X+96*(decimal)Math.Cos(angle),
                at.Y+96*(decimal)Math.Sin(angle),at.Z)).ToArray();
    }

    // Short verified continuation while the next mesh is still being prepared.
    internal static CoordinateRoute? ProbeAhead(RoutePosition at,HuntRoutePoint origin,SmoothGround ground,
        HuntMonsterObstacles terrain,HuntMonsterCircle[] hazards,HuntRoutePoint[] enemies)
    {
        var trace=ground.Open();
        var start=at.Point;
        foreach(var far in Ahead(origin,start))
        {
            var end=new HuntRoutePoint(start.X+(far.X-start.X)/8,start.Y+(far.Y-start.Y)/8,start.Z);
            if(trace(start,end) is not {Clearance:>=.5} hit || Distance(hit.End,end)>.35 ||
                Math.Abs(hit.End.Z-end.Z)>3 || terrain.Blocks(start,hit.End) ||
                ground.Obstacles.Blocks(start,hit.End) || hazards.Any(c=>HuntMonsterObstacles.Intersects(start,hit.End,c)) ||
                enemies.Any(p=>Distance(hit.End,p)<=Distance(start,p) || Crosses(start,[hit.End],0,p))) continue;
            return new(at.MapId,start,[hit.End],Distance(start,hit.End))
                {SmoothGround=ground with {FirstSmoothLeg=0,CenteredCorners=[]}};
        }
        return null;
    }

    internal static HashSet<Guid> Pursuers(HuntWorld frame, HuntMonsters survey)
    {
        var ids = survey.Units.Where(frame.IsDefenseTarget).Select(u => u.Id).ToHashSet();
        foreach (var contact in survey.Contacts)
            if (contact.Target is Guid target && HuntPetCombat.TargetsLocalSide(target,frame.Session.Player,frame.LocalPets))
                ids.Add(contact.Id);
        if (frame.Target.Defending && frame.Target.Health > 0) ids.Add(frame.Target.Id);
        ids.Remove(Guid.Empty);
        return ids;
    }

    internal static HuntMonsterCircle[] Hazards(HuntWorld frame, HuntMonsters survey,
        HashSet<Guid> chasing, MonsterAvoidanceSettings settings)
    {
        var hazards = new List<HuntMonsterCircle>();
        foreach (var u in survey.Units)
        {
            if (chasing.Contains(u.Id) || u.Position is not { } p || !(u.IsElite || u.Aggressive)) continue;
            var high = u.IsElite || u.Level - frame.PlayerLevel >= settings.DangerLevelDifference;
            hazards.Add(new(p,high ? settings.DangerRadius : settings.LowAggressorRadius,settings.FloorTolerance,high));
        }
        foreach (var c in survey.Contacts)
            if (!chasing.Contains(c.Id))
                hazards.Add(new(c.Position,settings.LowAggressorRadius,settings.FloorTolerance,false));
        return hazards.ToArray();
    }

    internal static int Risk(HuntRoutePoint start, IReadOnlyList<HuntRoutePoint> points, int first,
        HuntMonsterCircle[] hazards)
    {
        var risk = 0;
        foreach (var c in hazards)
        {
            var prior = start;
            int weight = c.Predicted ? 1 : c.IsDanger ? 10 : 1;
            for (var i=first; i<points.Count; i++)
            {
                if (HuntMonsterObstacles.Intersects(prior,points[i],c))
                {
                    risk += 2*weight;
                    break;
                }
                prior = points[i];
            }
            if (HuntMonsterObstacles.Intersects(points[^1],points[^1],c)) risk += weight;
        }
        return risk;
    }

    internal static (CoordinateRoute Route,int Risk)? Choose(RoutePosition origin,
        IReadOnlyList<CoordinateRoute?> routes, HuntMonsterObstacles terrain, HuntMonsterCircle[] hazards,
        IReadOnlyList<HuntRoutePoint> pursuers, HuntRoutePoint? previous, HuntRoutePoint? blocked)
    {
        var best=Rank(origin,routes,terrain,hazards,pursuers,previous,blocked).MinBy(r=>(r.Risk,r.Score));
        return best==null ? null : (best.Route,best.Risk);
    }

    internal sealed record Candidate(CoordinateRoute Route,int Risk,double Score,double Gain,bool Crosses);

    internal static IEnumerable<Candidate> Rank(RoutePosition origin,
        IReadOnlyList<CoordinateRoute?> routes,HuntMonsterObstacles terrain,HuntMonsterCircle[] hazards,
        IReadOnlyList<HuntRoutePoint> pursuers,HuntRoutePoint? previous,HuntRoutePoint? blocked,double maxLength=45)
    {
        var start=origin.Point;
        foreach (var route in routes)
        {
            if (route is not { Waypoints.Count: > 0 } || route.Start != start || route.MapId != origin.MapId ||
                route.Length > maxLength || !double.IsFinite(route.Length) || terrain.Blocks(route)) continue;
            var end = route.Waypoints[^1];
            var distance = Distance(start,end);
            if (distance < 4 || blocked is { } failed && Cosine(start,failed,end) > .9) continue;
            var along = Risk(start,route.Waypoints,0,hazards);
            var score = route.Length - distance;
            bool crosses=false;
            double separation=0;
            if (previous is { } prior) score += 7 * (1 + Cosine(start,prior,end));
            if (pursuers.Count > 0)
            {
                var worst = double.PositiveInfinity;
                foreach (var unit in pursuers)
                {
                    var initial = Distance(start,unit);
                    var gain = Distance(end,unit)-initial;
                    // A detour may have a good endpoint but cross directly through a pursuer.
                    if (Crosses(start,route.Waypoints,0,unit))
                    {
                        crosses=true;
                        gain -= 12;
                    }
                    worst = Math.Min(worst,gain);
                }
                separation=worst;
                score -= worst;
            }
            yield return new(route,along,score,separation,crosses);
        }
    }

    internal static bool Crosses(HuntRoutePoint from,IReadOnlyList<HuntRoutePoint> points,int first,HuntRoutePoint unit)
    {
        var initial=Distance(from,unit);
        if (initial<=1) return false;
        var close=new HuntMonsterCircle(unit,(decimal)Math.Min(initial-.5,4),3,false);
        for (var i=first;i<points.Count;i++)
        {
            if (HuntMonsterObstacles.Intersects(from,points[i],close)) return true;
            from=points[i];
        }
        return false;
    }

    internal static IEnumerable<(Guid Id,HuntRoutePoint Point)> Positions(HuntWorld frame,HuntMonsters survey,HashSet<Guid> ids)
    {
        var found=new HashSet<Guid>();
        foreach (var u in survey.Units)
            if (ids.Contains(u.Id) && u.Position is { } point && found.Add(u.Id)) yield return (u.Id,point);
        foreach (var c in survey.Contacts)
            if (ids.Contains(c.Id) && found.Add(c.Id)) yield return (c.Id,c.Position);
        if (frame.Target.Defending && ids.Contains(frame.Target.Id) && frame.Target.Position is { } target &&
            found.Add(frame.Target.Id)) yield return (frame.Target.Id,target);
    }

    private static double Cosine(HuntRoutePoint p, HuntRoutePoint a, HuntRoutePoint b) =>
        ((double)(a.X-p.X)*(double)(b.X-p.X)+(double)(a.Y-p.Y)*(double)(b.Y-p.Y)) /
        Math.Max(.001,Distance(p,a)*Distance(p,b));

    internal static double Distance(HuntRoutePoint a,HuntRoutePoint b)
    {
        var x=(double)a.X-(double)b.X;
        var y=(double)a.Y-(double)b.Y;
        return Math.Sqrt(x*x+y*y);
    }
}
