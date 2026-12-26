using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record ComboKey(string Customer,byte ClassId,uint Map,string Phase,string Mode,
        string Band,int? Threats,int? Elites,uint? Previous,string? PreviousPurpose,uint Spell,string Purpose,
        bool Intervened,bool? Proactive)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Sequence {get;init;}
    }

    internal sealed class ComboReport(ComboKey key)
    {
        public ComboKey Key=>key;
        public int Steps {get;private set;}
        public int Starts {get;private set;}
        public int MissingPrevious {get;private set;}
        public int Pairs=>Steps-Starts-MissingPrevious;
        public int Clean {get;private set;}
        public int Uncertain=>Pairs-Clean;
        public int Measured {get;private set;}
        public int RiskKnown {get;private set;}
        public int Adverse {get;private set;}
        public int RiskUnknown=>Pairs-RiskKnown;
        public int CleanRiskKnown {get;private set;}
        public int CleanAdverse {get;private set;}
        private double _player,_target;
        public double? MeanSecondPlayerLossPercent=>Measured==0?null:_player/Measured;
        public double? MeanSecondTargetLossPercent=>Measured==0?null:_target/Measured;

        private static bool Confirmed(HuntSkill step)=>step is
            {Feedback:"confirmed",Acknowledged:true,Retries:0,Mixed:false,FeedbackMs:>=0 and <=10000};

        internal void Observe(HuntSkill? first,HuntSkill second,bool? loss)
        {
            Steps++;
            if (first==null)
            {
                if (second.Step==0) Starts++;
                else MissingPrevious++;
                return;
            }
            if (loss.HasValue) RiskKnown++;
            if (loss==true) Adverse++;
            if (!Confirmed(first) || !Confirmed(second) ||
                (long)first.OffsetMs+first.FeedbackMs!.Value>second.OffsetMs) return;
            Clean++;
            if (loss.HasValue) CleanRiskKnown++;
            if (loss==true) CleanAdverse++;
            // Feedback windows are local observations, not damage attribution or continuous DPS.
            if (second.TargetLossPercent is not double target || second.PlayerLossPercent is not double player) return;
            Measured++;
            _player+=player;
            _target+=target;
        }
    }

    internal sealed record SequenceRow(Guid Battle,int Step,int OffsetMs,uint Spell,bool Timing,bool Holdout,int Depth);
    internal sealed record SequenceIndex(string Format,string Sha256,SequenceRow[] Rows);
    internal sealed record SequenceReview(string Sha256,int ModelSteps,int ModelOnly,int HuntOnly,int Conflicts,
        int Confirmed,int TimingOnly,int MatchedPrefixes,int HoldoutSteps,ComboReport[] Groups);

    internal static SequenceReview ReviewSequences(string dataset,string model,string index)
    {
        var digest=Digest(model);
        using var file=File.OpenRead(index);
        var receipt=System.Text.Json.JsonSerializer.Deserialize<SequenceIndex>(file);
        using var modelDoc=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(model));
        var root=modelDoc.RootElement;
        if (receipt is not {Format:"private-sequence-v1",Rows.Length:>=2} || receipt.Sha256!=digest ||
            root.GetProperty("Version").GetString()!="combat-sequence-v1" ||
            root.GetProperty("Samples").GetInt64()!=receipt.Rows.Length ||
            receipt.Rows.Any(x=>x==null || x.Battle==Guid.Empty || x.Step is <0 or >=128 ||
                x.Spell==0 || x.OffsetMs is <0 or >=600000 || x.Depth is <0 or >3 || x.Depth>x.Step) ||
            receipt.Rows.Count(x=>x.Timing)!=(root.TryGetProperty("TimingSamples",out var timing)?timing.GetInt64():0))
            throw new InvalidDataException("Sequence index does not match model");
        var lookup=receipt.Rows.ToDictionary(x=>(x.Battle,x.Step));
        foreach (var x in receipt.Rows)
            for (int offset=1;offset<=x.Depth;offset++)
                if (!lookup.TryGetValue((x.Battle,x.Step-offset),out var prev) || prev.Timing ||
                    prev.Holdout!=x.Holdout || prev.OffsetMs>=x.OffsetMs)
                    throw new InvalidDataException("Broken sequence prefix");
        int huntOnly=0,conflicts=0,confirmed=0,timingOnly=0,prefixes=0,holdout=0;
        var ownership=new Dictionary<Guid,Guid>();
        var groups=Combos(dataset,(f,first,step)=>
        {
            if (!ownership.TryAdd(step.Battle,f.Run) && ownership[step.Battle]!=f.Run)
                throw new InvalidDataException("Battle crosses hunt runs");
            if (!lookup.TryGetValue((step.Battle,step.Step),out var row)) { huntOnly++; return "hunt-only"; }
            bool Matches(SequenceRow r,HuntSkill s)=>r.OffsetMs==s.OffsetMs && r.Spell==s.Spell &&
                s.Feedback==(r.Timing?"kill_pending":"confirmed") && s.Acknowledged!=false;
            if (f.ClassId!=4 || !Matches(row,step)) { conflicts++; return "conflict"; }
            if (row.Holdout) holdout++;
            var split=row.Holdout?"holdout-refit":"train";
            if (row.Timing) { timingOnly++; return split+"-timing"; }
            confirmed++;
            if (first!=null && row.Depth>0 && Matches(lookup[(first.Battle,first.Step)],first))
            {
                prefixes++;
                return split+"-prefix";
            }
            return split+"-step";
        }).ToArray();
        return new(digest,lookup.Count,lookup.Count-confirmed-timingOnly-conflicts,huntOnly,conflicts,
            confirmed,timingOnly,prefixes,holdout,groups);
    }

    internal static IEnumerable<ComboReport> Combos(string dataset,
        Func<HuntTrainingFrame,HuntSkill?,HuntSkill,string>? classify=null)
    {
        var groups=new Dictionary<ComboKey,ComboReport>();
        var seen=new HashSet<(Guid Battle,int Step)>();
        HuntTrainingFrame? prior=null;
        HuntSkill? last=null;
        foreach (var (owner,f,loss) in Windows(dataset,ordered:true))
        {
            if (prior==null || !ContinuousWindow(prior,f) ||
                prior.Life!="Alive" || f.Life!="Alive" || last!=null &&
                (f.Battle!=null && f.Battle!=last.Battle || f.Engaged!=0 && f.Engaged!=last.Token))
                last=null;
            prior=f;
            if (f.Skills==null) continue;
            foreach (var step in f.Skills)
            {
                if (!seen.Add((step.Battle,step.Step))) throw new InvalidDataException("Duplicate battle step across observations");
                var first=last!=null && last.Battle==step.Battle && last.Token==step.Token &&
                    last.Step+1==step.Step && step.OffsetMs>=last.OffsetMs ? last:null;
                var key=new ComboKey(owner,f.ClassId,f.Map,f.Phase,f.Mode,PressureBand(f,step.Token),f.Threats,f.Pressure?.Elites,
                    first?.Spell,first?.Purpose,step.Spell,step.Purpose,step.Intervened || first?.Intervened==true,step.Proactive){Sequence=classify?.Invoke(f,first,step)};
                if (!groups.TryGetValue(key,out var group)) groups[key]=group=new(key);
                group.Observe(first,step,loss);
                last=step;
            }
        }
        return groups.Values.OrderBy(x=>System.Text.Json.JsonSerializer.Serialize(x.Key),StringComparer.Ordinal);
    }
}
