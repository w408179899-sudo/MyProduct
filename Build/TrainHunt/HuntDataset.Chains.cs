using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record ChainReport(string Customer,Guid Run,Guid Trial,byte ClassId,uint Map,
        string? TargetModel,string? CapacityModel,string? FinishModel,uint Entry,double Distance,
        double AddsRisk,double CapacityRisk,double FinishRisk,string Control,int DurationMs,bool Sent,
        bool? Acknowledged,bool CastObserved,bool Pursued,bool Overlap,bool OriginalKilled,string Outcome);

    private sealed class ChainReview(string owner,HuntTrainingFrame start)
    {
        private readonly ChainTrace _first=start.Chain!;
        internal ChainTrace Last=start.Chain!;
        private bool _pursued,_overlap,_killed;
        private long? _sentAt;

        internal ChainReport End(string outcome) => new(owner,start.Run,_first.Id,start.ClassId,start.Map,
            start.Policy?.Target,start.Policy?.CapacityModel,start.Policy?.FinishModel,
            _first.Entry,_first.Distance,_first.AddsRisk,_first.CapacityRisk,_first.FinishRisk,Last.Result,
            Last.DurationMs,Last.Sent,Last.Acknowledged,Last.CastObserved,_pursued,_overlap,_killed,outcome);

        internal ChainReport? Observe(HuntTrainingFrame f)
        {
            if (f.Chain is { } action)
            {
                if (action.Id!=_first.Id || action.Original!=_first.Original || action.Next!=_first.Next ||
                    action.Entry!=_first.Entry || action.Battle!=_first.Battle || action.DurationMs<Last.DurationMs ||
                    Last.Sent && !action.Sent || Last.CastObserved && !action.CastObserved)
                    return End("inconsistent");
                Last=action;
                if (action.Sent) _sentAt??=f.At;
                if (!action.Sent && action.Result is not ("selecting" or "restoring")) return End("notSubmitted");
            }
            if (f.Life!="Alive") return End("death");
            if (f.Retreat!=null || f.Escaping) return End("retreat");
            if (f.MaxHealth!=start.MaxHealth || f.Health==null || start.Health==null) return End("unknown");
            if (100m*(start.Health-f.Health)>=15m*start.MaxHealth) return End("loss");
            if (f.Choice!=null || f.At-start.At>10000) return End("unfinished");
            if (KnownThreats(f) && f.At-f.SurveyAgeMs>=_sentAt)
            {
                if (f.Units!.Any(u=>u.Threat && u.Token!=_first.Original && u.Token!=_first.Next))
                    return End("extra");
                if (f.Units!.Any(u=>u.Threat && u.Token==_first.Next && u.Entry==_first.Entry))
                {
                    _pursued=true;
                    if (f.Units!.Any(u=>u.Threat && u.Token==_first.Original)) _overlap=true;
                }
            }
            if (f.ConfirmedKills>start.ConfirmedKills)
            {
                if (f.ConfirmedKills==start.ConfirmedKills+1 && f.LastKill==_first.Original) _killed=true;
                else if (!_killed) return End("otherKill");
            }
            if (_sentAt==null || f.At-_sentAt<4000) return null;
            return End(_first.Result=="selecting" && _overlap && _killed && Last.Result=="restored" &&
                Last.CastObserved ? "observedFinish" : "unconfirmed");
        }
    }

    internal static IEnumerable<ChainReport> Chains(string dataset)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var command=db.CreateCommand();
        command.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=command.ExecuteReader();
        ChainReview? pending=null;
        HuntTrainingFrame? prior=null;
        Guid seen=default;
        while (rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (prior==null || prior.Run!=f.Run) seen=default;
            if (pending!=null && (prior==null || prior.Run!=f.Run || prior.Seq+1!=f.Seq ||
                f.Publication<=prior.Publication || f.At-prior.At is <0 or >2500 ||
                f.Map!=prior.Map || f.Origin!=prior.Origin || f.Policy!=prior.Policy ||
                f.ClassId!=prior.ClassId || f.Rules!=prior.Rules || f.ConfirmedKills<prior.ConfirmedKills))
            {
                yield return pending.End("gap");
                pending=null;
            }
            if (f.Chain is { } action && action.Id!=seen)
            {
                if (pending!=null) yield return pending.End("unfinished");
                pending=new(rows.GetString(0),f);
                seen=action.Id;
            }
            if (pending?.Observe(f) is { } report)
            {
                yield return report;
                pending=null;
            }
            prior=f;
        }
        if (pending!=null) yield return pending.End("unfinished");
    }
}
