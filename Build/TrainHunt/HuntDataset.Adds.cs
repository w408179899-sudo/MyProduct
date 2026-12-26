using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private static IEnumerable<(string Owner,HuntTrainingFrame Frame,string Result)> PlaceOutcomes(string dataset)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=cmd.ExecuteReader();
        PlaceWindow? pending=null;
        string owner="";
        while (rows.Read())
        {
            var frame=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (pending?.Step(frame) is { } result)
            {
                yield return (owner,pending.First,result);
                pending=null;
            }
            if (frame.Choice?.Places==null) continue;
            owner=rows.GetString(0);
            pending=new(frame);
            if (!pending.Ready)
            {
                yield return (owner,frame,"unknown");
                pending=null;
            }
        }
        if (pending!=null) yield return (owner,pending.First,"unknown");
    }

    internal sealed record PlaceSummary(string Source,uint Map,string Result,bool PriorFailure,bool Changed,int Count);
    internal static IEnumerable<PlaceSummary> Places(string dataset)
    {
        var counts=new Dictionary<(string Source,uint Map,string Result,bool Prior,bool Changed),int>();
        foreach (var w in PlaceOutcomes(dataset))
        {
            var pick=w.Frame.Choice!;
            var history=pick.Places!;
            var key=(w.Owner,w.Frame.Map,w.Result,history.Options[pick.Selected].Count>0,history.Applied);
            counts[key]=counts.GetValueOrDefault(key)+1;
        }
        foreach (var (k,count) in counts) yield return new(k.Source,k.Map,k.Result,k.Prior,k.Changed,count);
    }

    private sealed record AddWindow(string Owner,HuntTrainingFrame Frame,bool? Added,string Reason,
        HuntSkill? FirstSkill,string Timing);

    private sealed class AddObservation(string owner,HuntTrainingFrame first)
    {
        private HuntTrainingFrame? _previous;
        private long _surveyAt = first.At - (first.SurveyAgeMs ?? 0);
        private bool _pursued;
        private HuntSkill? _firstSkill;
        private long _feedbackAt;
        private Guid? _battle;
        private bool _changedBattle;
        private readonly TargetChoice _pick = first.Choice!;
        internal AddWindow End(string reason,bool? result=null)
        {
            string timing = _changedBattle ? "battleChanged" :
                _firstSkill==null ? "noLinkedFirstStep" :
                _firstSkill.Proactive!=true || _firstSkill.Acknowledged!=true ||
                _firstSkill.Feedback!="confirmed" || _firstSkill.Mixed || _firstSkill.Retries>0 ? "uncertainSkill" :
                result==null ? "unknownOutcome" :
                _surveyAt<=_feedbackAt ? "orderUnknown" : "afterFeedback";
            return new(owner,first,result,reason,_firstSkill,timing);
        }

        private void ObserveSkill(HuntTrainingFrame f)
        {
            if (f.Battle is not { } battle || battle==Guid.Empty) return;
            _battle ??= battle;
            if (_battle!=battle) _changedBattle=true;
            if (_firstSkill!=null || f.Skills==null) return;
            foreach (var skill in f.Skills)
                if (skill.Battle==battle && skill.Token==_pick.Token && skill.Step==0)
                {
                    _firstSkill=skill;
                    _feedbackAt=f.At;
                    break;
                }
        }

        internal AddWindow? Start()
        {
            ObserveSkill(first);
            if (first.Intended != _pick.Token || first.Life != "Alive" || first.ConfirmedKills != _pick.Kills ||
                first.At-_pick.Started is < 0 or > 1500 || first.Escaping)
                return End("intentUnknown");
            if (!KnownThreats(first) || _surveyAt-_pick.Started is < -1500 or > 250 ||
                !first.Units!.Any(u=>u.Token==_pick.Token)) return End("baselineUnknown");
            return first.Threats > 0 ? End("alreadyPursued") : null;
        }

        internal AddWindow? Step(HuntTrainingFrame f)
        {
            var last = _previous ?? first;
            if (f.Run!=last.Run) return End("unfinished");
            if (f.Map!=first.Map || f.ClassId!=first.ClassId || f.Policy!=first.Policy ||
                f.Mode!=first.Mode || f.Rules!=first.Rules || f.Seq!=last.Seq+1 ||
                f.Publication<=last.Publication || f.At<last.At) return End("discontinuous");
            _previous = f;
            if (f.Chain!=null) return End("intentionalChain");
            if (f.Choice!=null) return End("reselected");
            ObserveSkill(f);
            bool killed = f.ConfirmedKills == (long)_pick.Kills+1 && f.LastKill==_pick.Token;
            if (f.Life!="Alive" || f.Escaping || f.Retreat!=null || f.Intended==null ||
                f.Intended!=_pick.Token && !(killed && f.Intended==0) ||
                f.ConfirmedKills!=_pick.Kills && !killed) return End("interrupted");
            if (f.At-_pick.Started>12500) return End("late");
            if (f.Units==null) return killed || f.At-_surveyAt>2500 ? End("surveyGap") : null;
            if (!KnownThreats(f) || f.Units.Any(u=>u.Threat && u.ThreatSide==null)) return End("partial");
            long at = f.At-f.SurveyAgeMs!.Value;
            if (at<_surveyAt || at-_surveyAt>2500) return End("surveyGap");
            if (at==_surveyAt || at<_pick.Started) return killed ? End("staleKill") : null;
            _surveyAt = at;
            bool pursuing = f.Units.Any(u=>u.Threat && u.Token==_pick.Token);
            var other = f.Units.Where(u=>u.Threat && u.Token!=_pick.Token).ToArray();
            if (other.Length!=0)
            {
                if (at-_pick.Started>10000 || !pursuing && !_pursued) return End("ambiguous");
                return End(other.All(u=>u.ThreatSide=="pet") ? "pet" :
                    other.All(u=>u.ThreatSide=="player") ? "player" : "both",true);
            }
            _pursued |= pursuing;
            if (killed) return !_pursued || f.SurveyAgeMs>250 ? End("staleKill") : End("cleanKill",false);
            if (at-_pick.Started>=10000) return pursuing ? End("cleanWindow",false) : End("notPursued");
            return null;
        }
    }

    private static IEnumerable<AddWindow> AddWindows(string dataset,bool legacyTrials=false)
    {
        using var db = Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows = cmd.ExecuteReader();
        AddObservation? pending = null;
        while (rows.Read())
        {
            var f = HuntTrainingFrame.Parse((byte[])rows[1]);
            if (!legacyTrials && f.RouteIntervention)
            {
                if (pending!=null) yield return pending.End("routeTrial");
                if (f.Choice!=null) yield return new AddObservation(rows.GetString(0),f).End("routeTrial");
                pending=null;
                continue;
            }
            if (pending?.Step(f) is { } result)
            {
                yield return result;
                pending = null;
            }
            if (f.Choice == null) continue;
            pending = new(rows.GetString(0),f);
            if (pending.Start() is { } unknown)
            {
                yield return unknown;
                pending = null;
            }
        }
        if (pending!=null) yield return pending.End("unfinished");
    }

    internal sealed record AddReport(string Source,byte ClassId,uint Map,string Reason,bool? Added,int Count);
    internal static IEnumerable<AddReport> AddSummary(string dataset)
    {
        var counts = new Dictionary<(string Source,byte ClassId,uint Map,string Reason,bool? Added),int>();
        foreach (var w in AddWindows(dataset))
        {
            var key = (w.Owner,w.Frame.ClassId,w.Frame.Map,w.Reason,w.Added);
            counts[key] = counts.GetValueOrDefault(key)+1;
        }
        return counts.Select(x=>new AddReport(x.Key.Source,x.Key.ClassId,x.Key.Map,x.Key.Reason,x.Key.Added,x.Value))
            .OrderBy(x=>x.Source,StringComparer.Ordinal).ThenBy(x=>x.ClassId).ThenBy(x=>x.Map)
            .ThenBy(x=>x.Reason,StringComparer.Ordinal);
    }
}
