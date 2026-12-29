using Wow.Core.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private bool CanWaitForPull => waitForPull && settings.Mode==HuntMode.Free && settings.SmartTargeting &&
        !settings.ContestMonster && navigation!=null && learning!=null && targetClass==4 &&
        targetModel is { Model:HuntLossModel.Adds,Revision:not null };
    private bool CanApplyPull => CanWaitForPull && applyPull &&
        pullPredictor is { Model:HuntLossModel.PullModel,Revision:not null };
    private PullWait? _pullEvent;
    private long _pullStarted, _pullProgress, _pullSurveyAt;
    private HuntRoutePoint _pullOrigin;
    private double _pullClosest;
    private long _pullHealth, _pullMax;
    private HuntMonsters? _pullSurvey;
    private Guid? _pullChecked;

    private bool FinishPull(string result,double? distance=null)
    {
        if (_pullEvent is { Result:"waiting" } pull)
            _pullEvent=pull with { Result=result,Distance=distance is >=0 and <=10000 ? distance.Value : _pullClosest,
                DurationMs=(int)Math.Clamp(_clock.GetElapsedTime(_pullStarted).TotalMilliseconds,0,int.MaxValue) };
        _pullSurvey=null;
        return false;
    }

    // Yield just this tick. Defense, retreat, care and target ownership are checked again before every hold.
    private async Task<bool> WaitForIncomingAsync(HuntWorld frame,SkillCombatFrame combat,AttackSight? sight,
        CancellationToken token)
    {
        var waiting=_pullEvent is { Result:"waiting" };
        if (learning?.ActiveBattle is not { } battle || frame.Target.Id!=_initiatedTarget ||
            frame.Target.Id!=_targetChoiceId || _targetChoice is not { } choice ||
            _maintenanceTrip!=null || _recoveryState!=null || _leavingDanger || _engagedClearingAggressor)
            return FinishPull("interrupted");
        if (waiting && _pullEvent!.Battle!=battle) return FinishPull("interrupted");
        bool resume=_resumePull==battle && _clock.GetElapsedTime(_shiftEnded).TotalMilliseconds is >=0 and <=500;
        _resumePull=null;
        if (!waiting && (!_skills.RogueMeleePhase(combat) ||
            !resume && (_pullChecked==battle || !learning.FreshOpeningThrow(combat)))) return false;
        _pullChecked=battle;
        var option=choice.Options[choice.Selected];
        if (choice.Model!=targetModel!.Revision || option.Risk is not (>=0 and <=.25) ||
            option.Elite || option.Dangerous!=0 || option.Along!=0 || !option.Direct ||
            _clock.GetUtcNow().ToUnixTimeMilliseconds()-choice.Started is <0 or >10000 ||
            frame.PlayerHealth is not { Maximum:>0 } hp || hp.Current<.75*hp.Maximum ||
            hp.Maximum!=choice.Maximum || hp.Current<choice.Health ||
            frame.TargetDistance is not double distance || !frame.Target.Defending || sight!=AttackSight.Clear ||
            frame.PlayerCastingOrChanneling || combat.CastingSpell!=0 || combat.ChannelSpell!=0 ||
            !combat.CanFight || frame.LocalPets.Any(p=>p.InCombat) ||
            game.CurrentPressure is { } pressure && (pressure.OnPet!=0 || pressure.OnPlayer!=1 ||
                pressure.Elites!=0 || pressure.HighLevel!=0 || pressure.HealthLossPerSecond>0))
            return FinishPull("unsafe");
        var arrived=distance<=settings.MeleeReach;
        if (!waiting && arrived) return false;
        var now=_clock.GetTimestamp();
        if (waiting)
        {
            if (_clock.GetElapsedTime(_pullStarted,now).TotalMilliseconds>=2500) return FinishPull("timeout",distance);
            if (hp.Maximum!=_pullMax || hp.Current<_pullHealth ||
                PathRecordingBuffer.Distance(_pullOrigin,frame.Position.Point)>.5) return FinishPull("unsafe",distance);
            if (distance>_pullClosest+.5) return FinishPull("stopped",distance);
            if (distance<=_pullClosest-.5) { _pullClosest=distance; _pullProgress=now; }
            if (_clock.GetElapsedTime(_pullProgress,now).TotalMilliseconds>=600) return FinishPull("stopped",distance);
        }
        if (!waiting || arrived || _clock.GetElapsedTime(_pullSurveyAt,now).TotalMilliseconds>=350)
        {
            var survey=await game.ReadMonstersInSessionAsync(frame.Session,token).ConfigureAwait(false);
            if (survey==null || survey.Session!=frame.Session || survey.Incomplete || survey.Contacts.Count!=0 ||
                ReferenceEquals(survey,_pullSurvey) || !SafeHold(frame,survey)) return FinishPull("unsafe",distance);
            _pullSurveyAt=now;
            _pullSurvey=survey;
        }
        if (arrived) return FinishPull("arrived",distance);
        if (waiting && frame.Target.Position is { } incoming &&
            AvoidRespawn(frame,battle,"wait","watch",incoming))
            return FinishPull("interrupted",distance);
        if (!waiting)
        {
            _pullStarted=_pullProgress=now;
            _pullOrigin=frame.Position.Point;
            _pullClosest=distance;
            _pullHealth=hp.Current;
            _pullMax=hp.Maximum;
            var entry=_pullSurvey!.Units.First(u=>u.Id==_engaged).EntryId;
            if (entry==0) return false;
            if (moveForPull && !resume &&
                await TryShiftPullAsync(frame,_pullSurvey,battle,entry,token).ConfigureAwait(false)) return true;
            var evidence=pullPredictor?.Buckets.GetValueOrDefault(HuntLossModel.PullKey(targetClass,entry,distance));
            double? risk=HuntLossModel.Supported(HuntLossModel.PullModel,evidence) ? evidence!.Probability : null;
            bool veto=CanApplyPull && risk>=.6;
            if (!veto && frame.Target.Position is { } destination &&
                AvoidRespawn(frame,battle,"wait","plan",destination)) return false;
            _pullEvent=new(Guid.NewGuid(),battle,choice.Model!,option.Risk.Value,distance,distance,0,
                veto ? "veto" : "waiting",entry,pullPredictor?.Revision,risk,evidence?.Samples??0);
            if (veto) return false;
        }
        SetState(HuntState.Fight);
        return true;
    }

    private bool SafeHold(HuntWorld frame,HuntMonsters survey)
    {
        var here=frame.Position.Point;
        bool found=false;
        foreach (var u in survey.Units)
        {
            if (u.Id==_engaged)
            {
                if (found || u.Target!=frame.Session.Player || u.Rank==null || u.IsElite || u.Tapped ||
                    u.Level is null || frame.PlayerLevel is null ||
                    u.Level-frame.PlayerLevel>=_monsterAvoidance.DangerLevelDifference) return false;
                found=true;
                continue;
            }
            if (frame.IsDefenseTarget(u)) return false;
            if (!u.Aggressive && !u.IsElite) continue;
            if (u.Position is not { } p) return false;
            bool danger=u.IsElite || u.Level==null || u.Level-frame.PlayerLevel>=_monsterAvoidance.DangerLevelDifference;
            if (danger && !_monsterAvoidance.DangerAvoidance) continue;
            var circle=new HuntMonsterCircle(p,danger ? _monsterAvoidance.DangerRadius :
                _monsterAvoidance.LowAggressorRadius,_monsterAvoidance.FloorTolerance,danger);
            if (HuntMonsterObstacles.Intersects(here,here,circle)) return false;
        }
        if (!found) return false;
        var hazards=CombatHazards(frame,survey,_engaged);
        return !hazards.CoversDanger(here) && hazards.PatrolPenalty(here,here)<=0;
    }
}
