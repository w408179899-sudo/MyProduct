using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record ReplayPoint(int Seq,long OffsetMs,string Phase,string Life,double? Hp,bool? Combat,
        bool Moving,int? Visible,int? Threats,bool? SurveyComplete,int Target,int Engaged,string? Flight,int? Pursuers);
    internal sealed record ReplayCase(Guid Run,int Seq,long At,byte ClassId,uint Map,string Key,int Support,
        bool Fallback,double Prediction,bool Loss,double SquaredError,ReplayPoint[] Context);
    internal sealed record WeakScene(string Key,int Labelled,int Adverse,int Support,bool Fallback,
        double Prediction,double Brier,double Baseline);
    internal sealed record ValidationReplay(string Model,string Version,string Snapshot,int Labelled,int Unknown,
        int Fallback,double Brier,double Baseline,int Scenes,int WorseThanPrior,WeakScene[] Weakest,ReplayCase[] Cases);

    // Use exactly the labelled validation population and support rules used for model selection.
    // Never include the reserved customer's cases, even when their bucket has no training evidence.
    internal static ValidationReplay ReplayValidation(string folder,string model,int limit)
    {
        if (limit is <1 or >50) throw new ArgumentOutOfRangeException(nameof(limit));
        var (_,run,data,_,loaded)=VerifiedCandidate(folder,model);
        var scenes=new Dictionary<string,(int N,int Bad)>(StringComparer.Ordinal);
        var worst=new PriorityQueue<ReplayCase,(double Error,Guid Run,int Seq,int Index)>();
        int labelled=0,unknown=0,fallback=0;
        (int Support,bool Fallback,double Prediction) Lookup(string key)
        {
            var bucket=loaded.Buckets.GetValueOrDefault(key);
            bool unsupported=!HuntLossModel.Supported(model,bucket);
            return (bucket?.Samples??0,unsupported,unsupported?loaded.Prior:bucket!.Probability);
        }
        foreach (var (owner,f,observed) in Outcomes(data,model))
        {
            if (owner!=run.Validation || model==ReturnForecast.Family && f.ReturnPath?.Choice is {Trial:false}) continue;
            if (observed is not { } loss) { unknown++; continue; }
            var key=Key(f,loaded);
            var (support,missing,prediction)=Lookup(key);
            if (missing) fallback++;
            var cell=scenes.GetValueOrDefault(key);
            scenes[key]=(cell.N+1,cell.Bad+(loss?1:0));
            var error=Math.Pow(prediction-(loss?1:0),2);
            worst.Enqueue(new(f.Run,f.Seq,f.At,f.ClassId,f.Map,key,support,missing,prediction,loss,error,[]),
                (error,f.Run,f.Seq,++labelled));
            if (worst.Count>limit) worst.Dequeue();
        }
        if (labelled!=loaded.Validation) throw new InvalidDataException("Validation population changed");
        var groups=scenes.Select(entry=>
        {
            var (support,missing,p)=Lookup(entry.Key);
            var (n,bad)=entry.Value;
            double Error(double rate)=>(bad*Math.Pow(1-rate,2)+(n-bad)*rate*rate)/n;
            return new WeakScene(entry.Key,n,bad,support,missing,p,Error(p),Error(loaded.Prior));
        }).ToArray();
        var weak=groups.OrderByDescending(g=>g.Brier-g.Baseline).ThenByDescending(g=>g.Labelled)
            .ThenBy(g=>g.Key,StringComparer.Ordinal).Take(limit).ToArray();

        using var db=Open(data,SqliteOpenMode.ReadOnly);
        using var query=db.CreateCommand();
        query.CommandText="""
            SELECT Frame FROM Samples JOIN Runs USING(Run)
            WHERE Source=$owner AND Samples.Run=$run AND Seq BETWEEN $lo AND $hi ORDER BY Seq
            """;
        query.Parameters.AddWithValue("$owner",run.Validation);
        var session=query.Parameters.Add("$run",SqliteType.Text);
        var lo=query.Parameters.Add("$lo",SqliteType.Integer);
        var hi=query.Parameters.Add("$hi",SqliteType.Integer);
        var cases=new List<ReplayCase>();
        while (worst.TryDequeue(out var sample,out _))
        {
            session.Value=sample.Run.ToString("N");
            lo.Value=sample.Seq-3L;
            hi.Value=sample.Seq+8L;
            using var rows=query.ExecuteReader();
            var points=new List<ReplayPoint>();
            while (rows.Read())
            {
                var f=HuntTrainingFrame.Parse((byte[])rows[0]);
                points.Add(new(f.Seq,f.At-sample.At,f.Phase,f.Life,f.Hp,f.Combat,f.Moving,f.Visible,
                    f.Threats,f.SurveyComplete,f.Target,f.Engaged,f.Retreat?.Result,f.Retreat?.Pursuers));
            }
            if (!points.Any(p=>p.Seq==sample.Seq && p.OffsetMs==0))
                throw new InvalidDataException("Missing validation frame");
            cases.Add(sample with {Context=points.ToArray()});
        }
        cases.Reverse();
        if (Digest(data)!=run.Snapshot) throw new InvalidDataException("Training snapshot changed during replay");
        return new(model,loaded.Revision!,run.Snapshot,labelled,unknown,fallback,loaded.Brier,loaded.Baseline,
            groups.Length,groups.Count(g=>g.Brier>g.Baseline),weak,cases.ToArray());
    }
}
