using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private SearchEvidence? _cycleCheck;
    private DateTimeOffset _nextClearance;
    private bool CanTrialClearance=>clearanceTrial && !CanTrialCycle && collectTargets && targetClass!=0 &&
        settings.Mode==HuntMode.Free && learning?.AllowsTrail==true &&
        clearanceModel is {Model:ClearanceChoice.Family,Revision:not null};

    private bool ClearanceCurrent(HuntWorld frame,ClearanceChoice choice,ApproachCandidates? candidates)
    {
        var now=_clock.GetUtcNow();
        return candidates!=null && candidates.Generation==game.WorldGeneration && game.WorldGeneration!=Guid.Empty &&
            _cycleCheck?.Generation==game.WorldGeneration && _cycleCheck.Search.Survey==choice.Survey &&
            choice.Survey>game.LastWorldVersion && choice.Map==frame.Position.MapId &&
            now.ToUnixTimeMilliseconds()-choice.Observed is >=0 and <=500 &&
            settingsPending?.Invoke()!=true && !_leavingDanger && !frame.PlayerCastingOrChanneling &&
            frame.OnTaxi!=true && frame.Life==HuntLife.Alive && frame.PeaceConfirmed && frame.PlayerInCombat==false &&
            !frame.Target.Defending && !frame.LocalPets.Any(p=>p.InCombat) &&
            (respawnModel==null || _respawns!=null && !_respawns.Warnings(game.WorldGeneration,choice.Map,
                now.ToUnixTimeMilliseconds()).Any());
    }

    private bool CanTrialCycle=>cycleTrial && collectTargets && settings.Mode==HuntMode.Free &&
        cycleModel is {Model:CycleForecast.Family,Revision:not null} && learning?.AllowsTrail==true;
    private bool CanApplyApproach=>applyApproach && collectTargets && settings.Mode==HuntMode.Free &&
        approachModel is {Model:ApproachTrace.Family,Revision:not null} && learning?.AllowsTrail==true;
    private RespawnMonitor? _respawns;
    private bool CanApplyRespawn=>applyRespawn && collectTargets && settings.Mode==HuntMode.Free &&
        respawnModel is {Model:RespawnForecast.Family,Revision:not null} && learning?.AllowsTrail==true;
    private HuntPlaceMemory? _placeMemory;
    private bool CanApplyPlace=>applyPlace && collectTargets && settings.Mode==HuntMode.Free &&
        placeModel is {Model:PlaceDecision.Family,Revision:not null} && learning?.AllowsTrail==true;

    private FreeCandidate RankNearby(HuntWorld frame, FreeCandidate baseline, List<FreeCandidate> options,
        IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles)
    {
        var origin = frame.Position.Point;
        var point = baseline.Monster.Position!.Value;
        var distance = PathRecordingBuffer.Distance(origin,point);
        var heading = frame.ForwardYaw ?? Bearing(origin,baseline.Route?.Waypoints[0] ?? point);
        double Cost(FreeCandidate option) => option.AttackWalk!.Value +
            TurnCost(origin,option.Route?.Waypoints[0] ?? option.Monster.Position!.Value,heading);
        // The training frame schema stores the baseline and at most two peers.
        const int recordedOptions = 3;
        var eligible = new List<FreeCandidate>(recordedOptions) { baseline };
        foreach (var option in options)
        {
            if (option.Monster.Id == baseline.Monster.Id || option.MouseAvailable != baseline.MouseAvailable ||
                option.DirectShot != baseline.DirectShot || option.Monster.Aggressive != baseline.Monster.Aggressive ||
                baseline.Route is { CanReplanGround:false } || option.Route is { CanReplanGround:false }) continue;
            var target = option.Monster.Position!.Value;
            if (PathRecordingBuffer.Distance(origin,target) > distance + PreferenceMargin ||
                option.AttackWalk > baseline.AttackWalk + PreferenceMargin || Cost(option) > Cost(baseline) + PreferenceMargin ||
                obstacles.PatrolPenalty(origin,target) > 0 ||
                nearby.Any(u => IsNearbyAggressor(frame, u, option.Monster.Id, target))) continue;
            eligible.Add(option);
            if (eligible.Count == recordedOptions) break;
        }
        var features = eligible.Select(Describe).ToArray();
        var hp = frame.PlayerHealth!.Value;
        var occupied = targetModel?.Model == HuntLossModel.Adds && (frame.PlayerInCombat == true ||
            frame.LocalPets.Any(pet => pet.InCombat) || nearby.Any(frame.IsDefenseTarget));
        var suggested = occupied ? 0 : targetModel?.RankTargets(features,hp.Current,hp.Maximum,targetClass) ?? 0;
        var selected = applyTargetModel ? suggested : 0;
        var decision = new TargetChoice(features,suggested,selected,targetModel?.Revision,hp.Current,
            hp.Maximum,_confirmedKills,_clock.GetUtcNow().ToUnixTimeMilliseconds());
        if (_placeMemory!=null && targetClass!=0 && game.WorldGeneration!=Guid.Empty &&
            frame.Life==HuntLife.Alive && frame.PlayerInCombat==false && !frame.Target.Defending &&
            frame.PeaceConfirmed && !frame.LocalPets.Any(p=>p.InCombat) && !nearby.Any(frame.IsDefenseTarget))
        {
            var places=_placeMemory.DescribeAll(game.WorldGeneration,frame.Position.MapId,decision.Started,
                eligible.Select(candidate=>
                {
                    var p=candidate.Monster.Position!.Value;
                    return ((float)p.X,(float)p.Y,(float)p.Z);
                }));
            var history=PlaceDecision.Score(decision,places,targetClass,placeModel,CanApplyPlace);
            if (history.Applied) selected=history.Suggested;
            decision=decision with {Places=history,Selected=selected};
            if (respawnModel!=null && _respawns!=null && suggested==0 && history.Suggested==0 && places.Length>1)
            {
                var warnings=_respawns.Warnings(game.WorldGeneration,frame.Position.MapId,decision.Started).ToArray();
                var warning=warnings.Where(p=>p.Near(places[0].X,places[0].Y,places[0].Z,
                    (double)_monsterAvoidance.LowAggressorRadius)).MaxBy(p=>p.Risk);
                bool Exposed(int index,RespawnForecast site)
                {
                    var target=eligible[index].Monster.Position!.Value;
                    var zone=new HuntMonsterCircle(new((decimal)site.X,(decimal)site.Y,(decimal)site.Z),
                        _monsterAvoidance.LowAggressorRadius,_monsterAvoidance.FloorTolerance,true);
                    if (HuntMonsterObstacles.Intersects(target,target,zone)) return true;
                    if (eligible[index].DirectShot) return false;
                    var from=origin;
                    foreach (var next in eligible[index].Route?.Waypoints??[target])
                    {
                        if (HuntMonsterObstacles.Intersects(from,next,zone)) return true;
                        from=next;
                    }
                    return false;
                }
                for (int i=1;warning!=null && i<places.Length;i++)
                {
                    if (!RespawnGuard.Eligible(decision,i) || warnings.Any(site=>Exposed(i,site))) continue;
                    if (CanApplyRespawn) selected=i;
                    decision=decision with {Respawn=new(warning,i,selected==i),Selected=selected};
                    break;
                }
            }
        }
        var candidates=collectTargets && game.WorldGeneration!=Guid.Empty && SmartRange>0 &&
            eligible.All(c=>!c.Monster.Tapped && c.Monster.Id!=Guid.Empty)
                ? new ApproachCandidates(eligible.Select(c=>c.Monster.Id).ToArray(),SmartRange,game.WorldGeneration,Filtered())
                : null;
        if (candidates!=null && eligible.Count>1 && _cycleCheck is {} source &&
            source.Generation==game.WorldGeneration && source.Search.Survey>game.LastWorldVersion &&
            game.CaptureClearance(frame,source.Search.Survey,source.Search.Started,decision,candidates.Ids) is {} clearance)
            decision=decision with {Clearance=clearance};
        // Do not compete with a safety recommendation or move towards a known respawn.
        if (selected==0 && candidates!=null && eligible.Count>1 && decision.Places is {Suggested:0} &&
            suggested==0 && decision.Respawn==null && candidates.Ids.Distinct().Count()==eligible.Count &&
            approachModel is {Model:ApproachTrace.Family,Revision:not null} &&
            (respawnModel==null || _respawns!=null && !_respawns.Warnings(game.WorldGeneration,
                frame.Position.MapId,decision.Started).Any()))
        {
            var trace=new ApproachTrace([],SmartRange);
            var scores=trace.Score(targetClass,decision,approachModel);
            var alternative=ApproachTrace.Recommend(decision,scores);
            if (alternative>0)
            {
                candidates=candidates with {Suggestion=alternative,Revision=approachModel.Revision};
                if (CanApplyApproach) selected=alternative;
                decision=decision with {Selected=selected};
            }
        }
        if (selected==0 && suggested==0 && candidates is {Suggestion:null} && eligible.Count>1 &&
            decision.Places is {Suggested:0} && decision.Respawn==null &&
            cycleModel is {Model:CycleForecast.Family,Revision:not null} &&
            _cycleCheck is { } evidence && evidence.Generation==game.WorldGeneration &&
            evidence.Search.Survey>game.LastWorldVersion && decision.Started-evidence.Search.Started is >=0 and <=500 &&
            candidates.Ids.Distinct().Count()==eligible.Count && settingsPending?.Invoke()!=true &&
            (respawnModel==null || _respawns!=null && !_respawns.Warnings(game.WorldGeneration,
                frame.Position.MapId,decision.Started).Any()))
        {
            var scores=CycleForecast.Score(targetClass,frame.Position.MapId,decision,cycleModel);
            var delay=approachModel==null?null:new ApproachTrace([],SmartRange).Score(targetClass,decision,approachModel);
            var alternative=CycleForecast.Recommend(decision,scores,delay);
            if (alternative>0)
            {
                var id=Guid.NewGuid();
                var trial=CanTrialCycle;
                bool applied=trial && CycleDecision.Switch(id);
                if (applied) selected=alternative;
                decision=decision with {Selected=selected,Cycle=new(id,alternative,trial,applied,evidence.Search.Survey,frame.Position.MapId)};
            }
        }
        if (selected==0 && candidates is {Suggestion:null} && decision is {Cycle:null,Clearance:{Scores:{} clearanceScores} motion} &&
            clearanceModel is {Model:ClearanceChoice.Family,Revision:not null} &&
            ClearanceCurrent(frame,motion,candidates) && clearanceScores.SequenceEqual(motion.Score(targetClass,decision,clearanceModel)))
        {
            var approach=approachModel==null?null:new ApproachTrace([],SmartRange).Score(targetClass,decision,approachModel);
            var cycle=cycleModel==null?null:CycleForecast.Score(targetClass,motion.Map,decision,cycleModel);
            bool trial=CanTrialClearance;
            if (motion.Recommend(decision,approach,cycle) &&
                (!trial || areaRecording?.Invoke()==true && _clock.GetUtcNow()>=_nextClearance))
            {
                var id=Guid.NewGuid();
                bool applied=trial && CycleDecision.Switch(id);
                if (applied) selected=motion.Incoming;
                decision=decision with {Selected=selected,Clearance=motion with {Draw=new(id,trial,applied)}};
            }
        }
        return eligible[selected] with { Decision=decision,Candidates=candidates };

        (Guid Id,string Reason,double Distance)[] Filtered()
        {
            // Observe excluded units without planning routes to them or changing the selection pool.
            return nearby.Where(u=>u.Id!=Guid.Empty && !u.Tapped && u.Position!=null &&
                    !frame.IsDefenseTarget(u) && (u.IsElite || obstacles.BlocksTarget(u.Id,u.Position)) &&
                    !eligible.Any(c=>c.Monster.Id==u.Id) && MatchesHuntFilters(frame,u,u.Position.Value,false))
                .Select(u=>(u.Id,Reason:u.IsElite?"elite":!obstacles.Contains(u.Id)?"zone":
                    u.Aggressive && u.Level>0 && frame.PlayerLevel>0 &&
                    u.Level-frame.PlayerLevel>=_monsterAvoidance.DangerLevelDifference?"level":"group",
                    Distance:PathRecordingBuffer.Distance(origin,u.Position!.Value)))
                .Where(x=>x.Distance is >=0 and <100000).OrderBy(x=>x.Distance).DistinctBy(x=>x.Id).Take(3).ToArray();
        }

        TargetOption Describe(FreeCandidate candidate)
        {
            var unit = candidate.Monster;
            var target = unit.Position!.Value;
            int count = 0, dangerous = 0, along = 0;
            foreach (var other in nearby)
            {
                if (other.Id == unit.Id || !(other.Aggressive || other.IsElite) || other.Position is not { } p) continue;
                var high = other.IsElite || other.Level-frame.PlayerLevel >= _monsterAvoidance.DangerLevelDifference;
                var zone = new HuntMonsterCircle(p,high ? _monsterAvoidance.DangerRadius : _monsterAvoidance.LowAggressorRadius,
                    _monsterAvoidance.FloorTolerance,high);
                if (HuntMonsterObstacles.Intersects(target,target,zone))
                {
                    count++;
                    if (high) dangerous++;
                }
                var from = origin;
                var remaining = candidate.AttackWalk!.Value;
                if (remaining <= 0) continue;
                foreach (var to in candidate.Route?.Waypoints ?? [target])
                {
                    var length = PathRecordingBuffer.Distance(from,to);
                    var t = length > remaining ? (decimal)(remaining/length) : 1m;
                    var end = new HuntRoutePoint(from.X+t*(to.X-from.X),from.Y+t*(to.Y-from.Y),from.Z+t*(to.Z-from.Z));
                    if (HuntMonsterObstacles.Intersects(from,end,zone)) { along++; break; }
                    remaining -= length;
                    if (remaining <= 0) break;
                    from = to;
                }
            }
            return new(unit.Level-frame.PlayerLevel,unit.IsElite,unit.Aggressive,count,dangerous,along,
                PathRecordingBuffer.Distance(origin,target),candidate.AttackWalk!.Value,candidate.DirectShot);
        }
    }
}
