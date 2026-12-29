using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    // A single optional throw. The normal engagement, opener, kill and loot owners stay on the original.
    private bool CanChain => chainPull && CanWaitForPull && _snap.UseLeftClick &&
        settings.Skills is { Enabled:true, OpeningEnabled:true, Opening:[{SpellId:2764}], Rogue.Enabled:true } &&
        !settings.HunterEnabled;
    private sealed record PendingChain(ChainSignal Signal,NearbyMonster Next,HuntMonsters Survey,long Started,
        long Version,uint? CastTick=null);
    private PendingChain? _chainPending;
    private ChainTrace? _chainTrace;
    private Guid _chainOriginal,_chainNext;

    private int ChainMs(PendingChain p) => (int)Math.Clamp(_clock.GetElapsedTime(p.Started).TotalMilliseconds,0,int.MaxValue);

    private bool EndChain(string result)
    {
        if (_chainPending is { } p && _chainTrace is { } trace)
            _chainTrace=trace with { Result=result,DurationMs=ChainMs(p) };
        _chainPending=null;
        return false;
    }

    private bool ChainSafe(HuntWorld frame,HuntWorld original) =>
        frame.Session==original.Session && frame.Life==HuntLife.Alive && frame.PlayerInCombat==true &&
        frame.PlayerLevel is >0 && frame.PlayerLevel==original.PlayerLevel && !frame.HasActivePet &&
        !frame.PlayerCastingOrChanneling && frame.OnTaxi!=true &&
        frame.PlayerHealth is { Maximum:>0 } hp && original.PlayerHealth is { } first &&
        hp.Maximum==first.Maximum && hp.Current>=first.Current && !hp.Below(80) &&
        PathRecordingBuffer.Distance(frame.Position.Point,original.Position.Point)<=.5 &&
        _engaged==_initiatedTarget && _engaged==original.Target.Id && !_leavingDanger &&
        _maintenanceTrip==null && _recoveryState==null && _careRecovery==null &&
        actions?.BreakActive!=true && settingsPending?.Invoke()!=true && !_skills.HasPendingAction &&
        learning?.AllowsChain==true;

    private bool ChainVisible(HuntWorld frame,MonsterView? view,HuntRoutePoint point,CancellationToken token) =>
        view!=null && InsideHuntArea(frame,point) && navigation?.CheckAttackSight(frame.Position,point,token)==AttackSight.Clear &&
        CanShootDirectly(frame,view,point,token);

    private (NearbyMonster Unit,double Distance,double Risk)? ChainCandidate(HuntWorld frame,HuntMonsters survey,
        MonsterView? view,CancellationToken token,Guid required=default)
    {
        if (survey.Session!=frame.Session || survey.Incomplete || survey.Contacts.Count!=0 || view==null ||
            survey.Units.Count>24 || !SafeHold(frame,survey) || targetModel==null ||
            frame.PlayerHealth is not { } hp || survey.Units.Select(u=>u.Id).Distinct().Count()!=survey.Units.Count) return null;
        var here=frame.Position.Point;
        var first=survey.Units.First(u=>u.Id==_engaged);
        if (first.Position is not { } from || first.Rank!=MonsterRank.Normal ||
            PathRecordingBuffer.Distance(here,from)>MeleeStart.Reach || !ChainVisible(frame,view,from,token)) return null;
        var obstacles=MonsterObstacles(frame,survey.Units);
        (NearbyMonster Unit,double Distance,double Risk)? best=null;
        foreach (var unit in survey.Units)
        {
            if (unit.Id==Guid.Empty || unit.Id==_engaged || unit.EntryId==0 || unit.Target!=Guid.Empty ||
                required!=Guid.Empty && unit.Id!=required || unit.Tapped || unit.Rank!=MonsterRank.Normal ||
                unit.Level is not >0 || unit.Level-frame.PlayerLevel>=_monsterAvoidance.DangerLevelDifference ||
                unit.Position is not { } point || !IsSelectable(frame,unit) || obstacles.BlocksTarget(unit.Id,point) ||
                obstacles.PatrolPenalty(here,point)>0) continue;
            var distance=PathRecordingBuffer.Distance(here,point);
            if (distance is <=8 or >35 || distance>settings.AttackLimit || distance>(double)settings.TargetAcquireDistance) continue;
            bool blocked=false;
            foreach (var other in survey.Units)
            {
                if (other.Id==unit.Id || other.Id==_engaged) continue;
                if (other.Rank==null || other.Level is not >0) { blocked=true; break; }
                if (!other.IsElite && !other.Aggressive) continue;
                if (other.Position is not { } pos) { blocked=true; break; }
                var high=other.IsElite || other.Level-frame.PlayerLevel>=_monsterAvoidance.DangerLevelDifference;
                if (high && !_monsterAvoidance.DangerAvoidance) continue;
                var circle=new HuntMonsterCircle(pos,high ? _monsterAvoidance.DangerRadius : _monsterAvoidance.LowAggressorRadius,
                    _monsterAvoidance.FloorTolerance,high);
                if (HuntMonsterObstacles.Intersects(here,point,circle)) { blocked=true; break; }
            }
            if (blocked) continue;
            var option=new TargetOption(unit.Level-frame.PlayerLevel,false,unit.Aggressive,0,0,0,distance,0,true);
            var bucket=targetModel.Buckets.GetValueOrDefault(HuntLossModel.TargetKey(option,hp.Current,hp.Maximum,targetClass));
            if (bucket is not {Samples:>=20,Probability:>=0 and <=.25} ||
                best is { } prior && (prior.Risk<bucket.Probability || prior.Risk==bucket.Probability && prior.Distance<=distance) ||
                !ChainVisible(frame,view,point,token) ||
                required==Guid.Empty && learning?.ActiveBattle is { } battle &&
                    AvoidRespawn(frame,battle,"chain","plan",point)) continue;
            best=(unit,distance,bucket.Probability);
        }
        return best;
    }

    private async Task<bool> StartChainAsync(HuntWorld frame,SkillCombatFrame combat,AttackSight? sight,CancellationToken token)
    {
        if (game.CurrentChain is not { } signal || !ReferenceEquals(signal.World,frame) ||
            signal.Generation==Guid.Empty || signal.Generation!=game.WorldGeneration ||
            signal.CapacityRisk is not (>=0 and <=.25) || signal.FinishRisk is not (>=0 and <=.25) ||
            signal.Publication!=game.LastWorldVersion || signal.Publication<=0 || signal.Battle!=learning?.ActiveBattle ||
            signal.Battle==_chainTrace?.Battle || sight!=AttackSight.Clear || !ChainSafe(frame,frame) ||
            _engagedClearingAggressor || !frame.Target.Defending || frame.Target.BlockedByClaim || frame.TargetDistance is not (>=0 and <=MeleeStart.Reach) ||
            combat.Busy || combat.Rogue is not {Points:0,Health:>0,MaximumHealth:>0} rogue ||
            rogue.Health!=frame.Target.Health || rogue.MaximumHealth!=frame.Target.MaximumHealth ||
            rogue.Health>rogue.MaximumHealth/5 || combat.Session!=frame.Session || combat.Target!=_engaged) return false;
        var start=_clock.GetTimestamp();
        var survey=await game.ReadMonstersInSessionAsync(frame.Session,token).ConfigureAwait(false);
        if (survey==null) return false;
        var view=await game.ReadMonsterViewAsync(frame.Session,token).ConfigureAwait(false);
        if (ChainCandidate(frame,survey,view,token) is not { } pick || game.LastWorldVersion!=signal.Publication ||
            _clock.GetElapsedTime(start).TotalMilliseconds>500) return false;
        _chainOriginal=_engaged;
        _chainNext=pick.Unit.Id;
        var p=new PendingChain(signal,pick.Unit,survey,start,signal.Publication);
        _chainPending=p;
        _chainTrace=new(Guid.NewGuid(),signal.Battle,pick.Unit.EntryId,0,0,pick.Distance,pick.Risk,
            signal.CapacityRisk,signal.FinishRisk,"selecting",0,false,null,false);
        bool Guard(HuntWorld now,MonsterView? camera,HuntRoutePoint point,CancellationToken ct) =>
            game.WorldGeneration==signal.Generation && ChainMs(p)<=900 && ChainSafe(now,frame) && now.Target.Id==_chainOriginal && now.Target.Defending &&
            !now.Target.BlockedByClaim && now.Target.Health>0 && now.Target.Health<=frame.Target.Health &&
            now.Target.MaximumHealth==frame.Target.MaximumHealth && now.Target.Position is { } old &&
            PathRecordingBuffer.Distance(point,pick.Unit.Position!.Value)<=1 &&
            ChainVisible(now,camera,old,ct) && ChainVisible(now,camera,point,ct) &&
            !AvoidRespawn(now,signal.Battle,"chain","select",point);
        if (!await game.TryInputAsync(frame,HuntInput.SelectEnemy,token,candidate:_chainNext,
            selectionReach:settings.AttackLimit,shotGuard:Guard).ConfigureAwait(false))
            EndChain("miss");
        return true;
    }

    private async Task<bool> ContinueChainAsync(HuntWorld frame,CancellationToken token)
    {
        var p=_chainPending!;
        var trace=_chainTrace!;
        var first=p.Signal.World;
        var elapsed=ChainMs(p);
        if (game.WorldGeneration!=p.Signal.Generation || frame.Session!=first.Session || trace.Battle!=p.Signal.Battle || _engaged!=_chainOriginal || learning?.ActiveBattle!=trace.Battle ||
            frame.Life!=HuntLife.Alive || _leavingDanger || elapsed>3500) return EndChain("interrupted");
        if (game.LastWorldVersion<=p.Version)
        {
            if (elapsed-trace.DurationMs>1000) EndChain("timeout");
            return true;
        }
        if (trace.Result=="restoring")
        {
            if (frame.Target.Id==_chainOriginal) return EndChain("restored");
            if (frame.Target.Id!=_chainNext) return EndChain("changed");
            return elapsed-trace.DurationMs<=800 || EndChain("unconfirmed");
        }
        if (frame.Target.Id==_chainOriginal)
        {
            if (trace.Sent) return EndChain("restored");
            if (elapsed<=900) return true;
            return EndChain("timeout");
        }
        if (frame.Target.Id!=_chainNext) return EndChain("changed");
        if (trace.Sent)
        {
            if (frame.PlayerHealth is not { } hp || first.PlayerHealth is not { } originalHealth ||
                hp.Maximum!=originalHealth.Maximum || hp.Current<originalHealth.Current ||
                game.CurrentPressure is { } pressure && (pressure.OnPlayer+pressure.OnPet>2 || pressure.Elites>0 ||
                pressure.HighLevel>0)) return EndChain("unsafe");
            var feedback=await game.ReadAsync(token).ConfigureAwait(false);
            if (feedback.Session!=first.Session || feedback.Target!=_chainNext) return EndChain("changed");
            if (feedback.CastingSpell==2764 && unchecked((int)(feedback.GameTick-p.CastTick!.Value))>0)
                _chainTrace=trace with {CastObserved=true};
            if (feedback.CastingSpell!=0 || feedback.ChannelSpell!=0 || frame.PlayerCastingOrChanneling ||
                elapsed-trace.DurationMs<350) return true;
            return await RestoreChainAsync(frame,p,token).ConfigureAwait(false);
        }
        if (!ChainSafe(frame,first) || frame.Target.BlockedByClaim || !frame.Target.Eligible ||
            frame.Target.Health<=0 || frame.Target.Defending || elapsed>1400) return EndChain("unsafe");
        var survey=await game.ReadMonstersInSessionAsync(frame.Session,token).ConfigureAwait(false);
        var view=await game.ReadMonsterViewAsync(frame.Session,token).ConfigureAwait(false);
        if (survey==null || ReferenceEquals(survey,p.Survey) ||
            ChainCandidate(frame,survey,view,token,_chainNext) is not { } pick ||
            pick.Unit.EntryId!=trace.Entry || pick.Unit.Level!=p.Next.Level || pick.Unit.Aggressive!=p.Next.Aggressive ||
            frame.Target.Position is not { } point || PathRecordingBuffer.Distance(point,pick.Unit.Position!.Value)>1)
            return EndChain("unsafe");
        if (AvoidRespawn(frame,trace.Battle,"chain","throw",point))
            return await RestoreChainAsync(frame,p,token).ConfigureAwait(false);
        var combat=await game.ReadAsync(token).ConfigureAwait(false);
        bool Ready(SkillCombatFrame current) => game.WorldGeneration==p.Signal.Generation &&
            settingsPending?.Invoke()!=true && learning?.AllowsChain==true && current.Session==first.Session && current.Target==_chainNext &&
            // In hunt mode life is published on the paired world, not on the skill channel.
            current.PlayerLife is null or HuntLife.Alive && current.PlayerHealth is { } hp && first.PlayerHealth is { } baseline &&
            hp.Maximum==baseline.Maximum && hp.Current>=baseline.Current && current.Rogue is {Points:0} &&
            _skills.CanChainThrow(current) && ChainMs(p)<=1600 &&
            !AvoidRespawn(frame,trace.Battle,"chain","throw",point);
        if (!Ready(combat)) return await RestoreChainAsync(frame,p,token).ConfigureAwait(false);
        // Enter a non-retry state before handing the key to the provider.
        _chainTrace=trace with {Result="blocked",DurationMs=ChainMs(p)};
        _chainPending=null;
        var sent=await game.TryCastAsync(combat,2764,token,opening:true,style:_skills.CombatStyle,confirmCast:Ready)
            .ConfigureAwait(false);
        if (sent==null) return await RestoreChainAsync(frame,p,token).ConfigureAwait(false);
        _chainPending=p with {CastTick=sent.GameTick,Version=game.LastWorldVersion};
        _chainTrace=trace with {Result="submitted",DurationMs=ChainMs(p),Sent=true,Acknowledged=game.LastCastAcknowledged};
        return true;
    }

    private async Task<bool> RestoreChainAsync(HuntWorld frame,PendingChain p,CancellationToken token)
    {
        var trace=_chainTrace!;
        _chainPending=null;
        _chainTrace=trace with {Result="blocked",DurationMs=ChainMs(p)};
        if (game.WorldGeneration!=p.Signal.Generation || frame.Target.Id!=_chainNext || frame.PlayerCastingOrChanneling || ChainMs(p)>2800) return false;
        bool Guard(HuntWorld now,MonsterView? camera,HuntRoutePoint point,CancellationToken ct) =>
            now.Session==p.Signal.World.Session && now.Target.Id==_chainNext && !now.PlayerCastingOrChanneling &&
            ChainMs(p)<=3200 && ChainVisible(now,camera,point,ct);
        if (!await game.TryInputAsync(frame,HuntInput.SelectEnemy,token,candidate:_chainOriginal,
            selectionReach:settings.AttackLimit,requireAttacker:true,shotGuard:Guard).ConfigureAwait(false)) return true;
        _chainPending=p with {Version=game.LastWorldVersion};
        _chainTrace=trace with {Result="restoring",DurationMs=ChainMs(p)};
        return true;
    }
}
