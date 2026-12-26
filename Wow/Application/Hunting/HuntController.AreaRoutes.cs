using System.Diagnostics;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    // Compare with the same ground planner as MoveAreaPointAsync. The movement loop
    // still replans against the next published world and rechecks its own guards.
    private AreaRouteCheck CompareAreaRoutes(HuntWorld frame,SearchEvidence evidence,
        HuntRoutePoint original,HuntRoutePoint alternative,HuntMonsterObstacles obstacles,CancellationToken token)
    {
        var timer=Stopwatch.StartNew();
        var version=game.LastWorldVersion;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(AreaRouteCheck.BudgetMs);
        double? baseline=null,other=null;
        try
        {
            baseline=Measure(original);
            if (baseline.HasValue && Fresh() && !limit.IsCancellationRequested &&
                timer.ElapsedMilliseconds<=AreaRouteCheck.BudgetMs)
                other=Measure(alternative);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return new("timeout",baseline,other,timer.ElapsedMilliseconds);
        }
        token.ThrowIfCancellationRequested();
        bool fresh=Fresh();
        long elapsed=timer.ElapsedMilliseconds;
        string result=limit.IsCancellationRequested || elapsed>AreaRouteCheck.BudgetMs ? "timeout" :
            !fresh ? "changed" : baseline==null ? "originalUnavailable" : other==null ? "alternativeUnavailable" :
            other>baseline ? "longer" : "paired";
        return new(result,baseline,other,elapsed);

        bool Fresh()=>game.WorldGeneration==evidence.Generation && version==game.LastWorldVersion &&
            _clock.GetUtcNow().ToUnixTimeMilliseconds()-evidence.Search.Started is >=0 and <=500 &&
            settingsPending?.Invoke()!=true && areaRecording?.Invoke()==true && CanTrialArea;

        double? Measure(HuntRoutePoint goal)
        {
            if (TaxiStation.RequiresOrgrimmarFlight(frame.Position,goal)) return null;
            var route=navigation?.PlanTravelLeg(frame.Position,goal,(double)AreaReach,limit.Token,obstacles);
            if (route==null || route.MapId!=frame.Position.MapId || route.Start!=frame.Position.Point ||
                route.Waypoints.Count is 0 or >4096 || route.ThroughDoor || route.DoorExits.Count!=0 ||
                route.RecordedPassages!=0 || route.JumpWaypoints.Count!=0 || route.TemporaryRetreat ||
                route.StartCorrection!=null || route.AtFootOfSlope ||
                !IsAtNavigationPoint(route.Waypoints[^1],goal,AreaReach) || obstacles.Blocks(route)) return null;
            double total=0;
            var prior=route.Start;
            foreach (var point in route.Waypoints)
            {
                total+=PathRecordingBuffer.Distance(prior,point);
                prior=point;
            }
            return total is >0 and <=10000 ? total : null;
        }
    }
}
