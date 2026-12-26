using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private static int MinimumSupport(string model)
    {
        int minimum=1;
        while (!HuntLossModel.Supported(model,new HuntLossBucket(minimum,0,.5))) minimum=checked(minimum+1);
        return minimum;
    }

    internal sealed record CollectionKey(string Key,string Scene,int Validation,int Adverse,
        int RawTrain,int EffectiveTrain,int Shortfall,SourceWeight[] Sources);

    internal sealed record UnknownScene(string Scene,int Training,int Validation);

    internal sealed record CollectionPlan(string Model,string Snapshot,string Status,int MinimumSupport,
        int Training,int Validation,int TrainingUnknown,int ValidationUnknown,string[] Issues,
        int MissingKeys,CollectionKey[] MissingTraining,int UncheckedKeys,CollectionKey[] MissingValidation,
        int UnknownScenes,UnknownScene[] Incomplete);

    // Only the explicit collection command keeps the per-key and per-scene detail in memory.
    internal sealed class CollectionDetail
    {
        private sealed class Evidence
        {
            internal readonly Dictionary<string,int> Scenes=new(StringComparer.Ordinal);
            internal readonly List<SourceWeight> Sources=[];
            internal int Validation,Adverse;

            internal CollectionKey Summarize(string key,int minimum)
            {
                var sources=Sources.OrderBy(x=>x.Customer,StringComparer.Ordinal).ToArray();
                var effective=sources.Sum(x=>x.Effective);
                var scene=Scenes.OrderByDescending(x=>x.Value).ThenBy(x=>x.Key,StringComparer.Ordinal).First().Key;
                return new(key,scene,Validation,Adverse,sources.Sum(x=>x.Labelled),effective,
                    Math.Max(0,minimum-effective),sources);
            }
        }

        private readonly Dictionary<string,Evidence> _keys=new(StringComparer.Ordinal);
        private readonly Dictionary<string,(int Train,int Validation)> _unknown=new(StringComparer.Ordinal);

        internal void Unknown(bool validation,HuntTrainingFrame frame)
        {
            var scene=CollectionScene(frame);
            var row=_unknown.GetValueOrDefault(scene);
            if (validation) row.Validation++;
            else row.Train++;
            _unknown[scene]=row;
        }

        internal void Known(string key,bool validation,HuntTrainingFrame frame,bool loss)
        {
            if (!_keys.TryGetValue(key,out var row)) _keys.Add(key,row=new());
            if (validation)
            {
                if (row.Validation==0) row.Scenes.Clear();
                row.Validation++;
                if (loss) row.Adverse++;
            }
            else if (row.Validation>0) return;
            var scene=CollectionScene(frame);
            row.Scenes[scene]=row.Scenes.GetValueOrDefault(scene)+1;
        }

        internal void Contribution(string key,string customer,int count,int losses,int weight) =>
            _keys[key].Sources.Add(new(customer,count,losses,weight,weight<count?1:0));

        internal CollectionPlan Report(Candidate candidate,string snapshot,int limit)
        {
            var minimum=MinimumSupport(candidate.Model);
            var rows=_keys.Select(x=>x.Value.Summarize(x.Key,minimum)).ToArray();
            var missing=rows.Where(x=>x.Validation>0 && x.Shortfall>0)
                .OrderByDescending(x=>x.Validation).ThenByDescending(x=>x.Adverse)
                .ThenBy(x=>x.Key,StringComparer.Ordinal).ToArray();
            var uncheckedKeys=rows.Where(x=>x.Validation==0)
                .OrderByDescending(x=>x.EffectiveTrain).ThenBy(x=>x.Key,StringComparer.Ordinal).ToArray();
            var incomplete=_unknown.Select(x=>new UnknownScene(x.Key,x.Value.Train,x.Value.Validation))
                .OrderByDescending(x=>x.Training+x.Validation).ThenBy(x=>x.Scene,StringComparer.Ordinal).ToArray();
            var summary=candidate.Collection!;
            if (missing.Length!=summary.FallbackKeys || missing.Sum(x=>x.Validation)!=summary.Fallback ||
                rows.Sum(x=>x.EffectiveTrain)!=candidate.Train || rows.Sum(x=>x.Validation)!=candidate.Validation ||
                incomplete.Sum(x=>x.Training)!=summary.TrainingUnknown || incomplete.Sum(x=>x.Validation)!=summary.ValidationUnknown)
                throw new InvalidDataException("Collection counts differ from training");
            return new(candidate.Model,snapshot,candidate.Status,minimum,candidate.Train,candidate.Validation,
                summary.TrainingUnknown,summary.ValidationUnknown,summary.Issues,
                missing.Length,missing.Take(limit).ToArray(),uncheckedKeys.Length,uncheckedKeys.Take(limit).ToArray(),
                incomplete.Length,incomplete.Take(limit).ToArray());
        }
    }

    internal static CollectionPlan PlanCollection(string folder,string model,int limit)
    {
        if (limit is <1 or >100) throw new ArgumentOutOfRangeException(nameof(limit));
        if (!Tasks.Contains(model)) throw new InvalidDataException("Unknown model family");
        var (_,run,data)=ReadTrainingRound(folder);
        var details=new CollectionDetail();
        var (candidate,_)=ReproduceCandidate(folder,run,data,model,details);
        return details.Report(candidate,run.Snapshot,limit);
    }
}
