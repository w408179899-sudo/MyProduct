using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private sealed record ReturnRoute(CoordinateRoute Path, ReturnThreat[] Allowed, bool AvoidForecasts,
        string Reason, int Forecasts, double Original, ReturnChoice? Choice=null);

    private ReturnRoute? SelectReturnRoute(HuntWorld frame, MaintenanceTrip trip, ReturnThreat[] threats,
        CoordinateRoute direct, HuntMonsterObstacles baseline, Func<HuntMonsterObstacles,CoordinateRoute?> plan,
        Guid generation)
    {
        static bool Hits(HuntMonsterCircle zone, CoordinateRoute path)
        {
            var from=path.Start;
            foreach (var point in path.Waypoints)
            {
                if (HuntMonsterObstacles.Intersects(from,point,zone)) return true;
                from=point;
            }
            return false;
        }
        CoordinateRoute? Bypass(IEnumerable<HuntMonsterCircle> zones)
        {
            var limits=baseline.WithForecasts(zones.ToList());
            var candidate=plan(limits);
            return candidate is {Waypoints.Count:>0} && candidate.MapId==direct.MapId &&
                !limits.Blocks(candidate) ? candidate : null;
        }

        var route=direct;
        var exposed=threats.Where(t=>Hits(t.Area,direct)).ToArray();
        var reason="clear";
        if (exposed.Length>0)
        {
            var safe=Bypass(threats.Select(t=>t.Area));
            if (safe!=null)
            {
                route=safe;
                reason="detour";
            }
            else if (!trip.WaitedForReturn)
            {
                if (generation!=game.WorldGeneration) return null;
                trip.WaitedForReturn=true;
                trip.RetryAt=_clock.GetUtcNow()+TimeSpan.FromSeconds(2);
                RecordReturn(trip,"wait",threats.Length,exposed.Length,0,null,direct.Length,generation,direct);
                return null;
            }
            else
            {
                // Compare only navigable routes. Minimize elite/high, group, then single contacts.
                static (int,int,int,double) Cost(ReturnThreat[] contacts,double yards) =>
                    (contacts.Count(t=>t.Priority==3),contacts.Count(t=>t.Priority==2),contacts.Length,yards);
                foreach (var level in threats.Select(t=>t.Priority).Distinct().Order().Skip(1))
                {
                    var alternative=Bypass(threats.Where(t=>t.Priority>=level).Select(t=>t.Area));
                    if (alternative==null) continue;
                    var risks=threats.Where(t=>Hits(t.Area,alternative)).ToArray();
                    if (Cost(risks,alternative.Length).CompareTo(Cost(exposed,route.Length))>=0) continue;
                    route=alternative;
                    exposed=risks;
                    if (risks.Length==0) break;
                }
                if (exposed.Length>0) return new(route,exposed,false,"unavoidable",0,direct.Length);
                reason="detour";
            }
        }

        var forecasts=ActiveRespawnZones(frame);
        var projected=forecasts.Count(z=>Hits(z,route));
        var avoid=CanApplyRespawn;
        if (avoid && projected>0)
        {
            var bypass=Bypass(threats.Select(t=>t.Area).Concat(forecasts));
            if (bypass!=null && forecasts.All(ActiveRespawnZones(frame).Contains))
            {
                route=bypass;
                reason="forecast";
            }
            else avoid=false;
        }
        return new(route,[],avoid,reason,projected,direct.Length);
    }

    private void TraceReturn(MaintenanceTrip trip, HuntWorld frame, HuntRoutePoint goal, string stage,
        string reason, CoordinateRoute? route = null, long? started = null)
    {
        var now = _clock.GetTimestamp();
        // Preserve the station or movement guard reason when the outer operation is interrupted.
        if (reason != nameof(HuntMove.Interrupted) || trip.LastReturnStage is not
            ("station_check" or "walk_guard" or "station_result"))
        {
            trip.LastReturnStage = stage;
            trip.LastReturnReason = reason;
        }
        var key = (stage, reason);
        if (trip.ReturnSamples.TryGetValue(key, out var previous) &&
            _clock.GetElapsedTime(previous.Time, now) < TimeSpan.FromSeconds(5))
        {
            trip.ReturnSamples[key] = (previous.Time, previous.Skipped + 1);
            return;
        }
        trip.ReturnSamples[key] = (now, 0);
        var point = frame.Position.Point;
        logger.Info("hunt.maintenance.return_trace", new Dictionary<string, object?>
        {
            ["tripId"] = trip.ReturnId, ["stage"] = stage, ["reason"] = reason,
            ["suppressed"] = previous.Skipped, ["processId"] = frame.Session.ProcessId,
            ["mapId"] = frame.Position.MapId, ["life"] = frame.Life.ToString(), ["onTaxi"] = frame.OnTaxi,
            ["startX"] = point.X, ["startY"] = point.Y, ["startZ"] = point.Z,
            ["targetX"] = goal.X, ["targetY"] = goal.Y, ["targetZ"] = goal.Z,
            ["distance"] = RouteFollower.Distance(point, goal), ["returnStation"] = trip.ReturnStation,
            ["waitingForRoute"] = _pointTaxi?.WaitingForRoute, ["awaitingFlight"] = _pointTaxi?.AwaitingFlight,
            ["waypoints"] = route?.Waypoints.Count, ["routeMap"] = route?.MapId, ["length"] = route?.Length,
            ["elapsedMs"] = started.HasValue ? _clock.GetElapsedTime(started.Value, now).TotalMilliseconds : null
        });
    }

    private HuntReturnDecision? _returnDecision;
    private Guid _returnGeneration;
    private HuntReturnResult? _returnResult;

    private readonly record struct ReturnThreat(Guid Id, HuntMonsterCircle Area, int Priority,bool Known);

    private ReturnThreat[] ReturnThreats(HuntWorld world, HuntMonsters survey)
    {
        var groups = HuntMonsterObstacles.From(survey.Units, world.PlayerLevel, settings: _monsterAvoidance);
        var result = new List<ReturnThreat>();
        foreach (var u in survey.Units)
        {
            if (!u.Aggressive || u.Position is not { } point) continue;
            var high = _monsterAvoidance.DangerAvoidance && (u.IsElite || world.PlayerLevel is > 0 && u.Level is > 0 &&
                u.Level.Value - world.PlayerLevel.Value >= _monsterAvoidance.DangerLevelDifference);
            var priority = high ? 3 : groups.Contains(u.Id) ? 2 : 1;
            var radius = _monsterAvoidance.LowAggressorRadius;
            if (_monsterAvoidance.GroupAvoidance && priority >= 2) radius = Math.Max(radius, _monsterAvoidance.GroupRadius);
            if (high) radius = Math.Max(radius, _monsterAvoidance.DangerRadius);
            result.Add(new(u.Id,new(point,radius,_monsterAvoidance.FloorTolerance,true),priority,u.Level is >0 && world.PlayerLevel is >0 && u.Rank==MonsterRank.Normal));
        }
        return result.ToArray();
    }

    private void RecordReturn(MaintenanceTrip trip, string reason, int count, int exposed, int forecasts,
        CoordinateRoute? route, double? original, Guid generation, CoordinateRoute? waiting=null,ReturnChoice? choice=null)
    {
        _returnGeneration = generation;
        _returnResult = null;
        if (reason is "forecast" or "detour") trip.ReturnDetours++;
        if (reason=="unavoidable") trip.ReturnCrossings++;
        _returnDecision = new(trip.ReturnId, ++trip.ReturnStep, reason, count, exposed, forecasts,
            reason=="hold"?0:route?.Length, original);
        var path=route??waiting;
        if (trip.ReturnStep==1 && path!=null && original is >0 and <100000 &&
            (route==null || route.Length<100000) && !trip.ReturnTaxi && path.Waypoints.Count>0 &&
            RouteFollower.Distance(path.Waypoints[^1],trip.Resume)<=10)
        {
            var forecast=ReturnPoint(trip,path.Start);
            _returnDecision=_returnDecision with {Choice=choice};
            _returnDecision=_returnDecision with {Forecast=forecast.Score(path.MapId,_returnDecision,returnModel)};
        }
        logger.Info("hunt.maintenance.return_path",new Dictionary<string,object?>
        {
            ["reason"]=reason, ["active"]=count, ["exposed"]=exposed, ["forecasts"]=forecasts,
            ["distance"]=_returnDecision.Distance, ["original"]=original
        });
    }
}
