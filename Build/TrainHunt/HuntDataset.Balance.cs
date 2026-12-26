using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record SourceWeight(string Customer,int Labelled,int Losses,int Effective,int CappedKeys)
    {
        public double Rate => (double)Losses/Labelled;
    }

    internal sealed record WeightReport(string Method,int Raw,int Effective,int RawLosses,int EffectiveLosses,
        double? EventRate,double? CustomerRate,SourceWeight[] Sources);

    // Keep exact event counts for validation. Only repeated training data sharing a prediction key
    // can displace each other. Never transfer support from another key or duplicate a small sample.
    private sealed class TrainingCounts(bool legacyOrder)
    {
        private readonly Dictionary<string,Dictionary<string,(int N,int Bad)>> _counts=new(StringComparer.Ordinal);
        private readonly Dictionary<(string,string),(int N,decimal Drop,decimal Time)> _costs=[];
        internal Dictionary<string,RetreatEstimate> Estimates {get;}=new(StringComparer.Ordinal);
        internal void Add(string key,string customer,bool loss,RetreatEstimate? cost=null)
        {
            if (!_counts.TryGetValue(key,out var owners)) _counts.Add(key,owners=new(StringComparer.Ordinal));
            if(cost!=null)
            {
                var previous=_costs.GetValueOrDefault((key,customer));
                _costs[(key,customer)]=(previous.N+1,previous.Drop+(decimal)cost.DropPoints,previous.Time+(decimal)cost.Seconds);
            }
            var old=owners.GetValueOrDefault(customer);
            owners[customer]=(checked(old.N+1),old.Bad+(loss?1:0));
        }

        internal Dictionary<string,(int N,int Bad)> Finish(Action<WeightReport>? report,CollectionDetail? details=null)
        {
            var totals=new Dictionary<string,SourceWeight>(StringComparer.Ordinal);
            var train=new Dictionary<string,(int N,int Bad)>(StringComparer.Ordinal);
            foreach (var (key,owners) in Ordered(_counts,legacyOrder))
            {
                var cap=owners.Count==1 ? int.MaxValue :
                    Math.Max(20,owners.Values.Select(x=>x.N).Order().ElementAt((owners.Count-1)/2));
                int n=0;
                decimal bad=0,drop=0,time=0;
                int measured=0;
                bool anyBad=false,anyGood=false;
                foreach (var (customer,(count,losses)) in Ordered(owners,legacyOrder))
                {
                    int weight=Math.Min(cap,count);
                    details?.Contribution(key,customer,count,losses,weight);
                    n=checked(n+weight);
                    bad+=(decimal)losses*weight/count;
                    if (_costs.TryGetValue((key,customer),out var costs) && costs.N==count)
                    {
                        measured+=weight;
                        drop+=costs.Drop*weight/count;
                        time+=costs.Time*weight/count;
                    }
                    anyBad|=losses!=0;
                    anyGood|=losses!=count;
                    var old=totals.GetValueOrDefault(customer)??new SourceWeight(customer,0,0,0,0);
                    totals[customer]=new(customer,checked(old.Labelled+count),checked(old.Losses+losses),
                        checked(old.Effective+weight),old.CappedKeys+(weight<count?1:0));
                }
                if (measured==n && n>=20) Estimates[key]=new((double)(drop/n),(double)(time/n));
                // The deployed model verifies integer counts. Round only once per key, retaining
                // at least one observation of each outcome when both actually occurred.
                train.Add(key,(n,Math.Clamp((int)decimal.Round(bad,0,MidpointRounding.AwayFromZero),
                    anyBad?1:0,anyGood?n-1:n)));
            }
            if (report!=null)
            {
                var sources=totals.Values.OrderBy(x=>x.Customer,StringComparer.Ordinal).ToArray();
                var raw=sources.Sum(x=>x.Labelled);
                var losses=sources.Sum(x=>x.Losses);
                report(new("key-lower-median-floor20-v1",raw,sources.Sum(x=>x.Effective),losses,
                    train.Values.Sum(x=>x.Bad),raw==0?null:(double)losses/raw,
                    raw==0?null:sources.Average(x=>x.Rate),sources));
            }
            return train;
        }
    }

    internal sealed record ComparisonScore(double Current,double Candidate)
    {
        public double Change => Candidate-Current;
    }
    private static string PressureBand(HuntTrainingFrame frame,int? skillTarget=null)
    {
        var loss=frame.Pressure?.HealthLossPerSecond switch {null=>"unknown",>=4=>"high",>=1=>"mid",_=>"low"};
        var output=(skillTarget!=null && skillTarget!=frame.Target?null:frame.Pressure?.TargetLossPerSecond) switch {null=>"unknown",>=10=>"fast",_=>"slow"};
        return $"loss={loss} targetDrop={output}";
    }

    internal sealed record CustomerComparison(string Current,string Candidate,int Customers,int Labelled,
        int Unknown,ComparisonScore ByEvent,ComparisonScore ByCustomer,Review[] Rows,Review[] Segments,
        int MatchedCustomers,int MatchedEvents,ComparisonScore? MatchedByEvent,ComparisonScore? MatchedByCustomer,
        Review[] MatchedRows)
    {
        public string[] Regressions => Rows.Concat(MatchedRows).Where(r=>r.Brier>r.Baseline)
            .Select(r=>r.Customer).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        public bool BothImproved => ByEvent.Change<0 && ByCustomer.Change<0;
        public bool Consistent => BothImproved && MatchedCustomers>=2 && MatchedCustomers==Customers &&
            MatchedByEvent?.Change<0 && MatchedByCustomer?.Change<0 && Regressions.Length==0;
    }

    internal static CustomerComparison CompareCustomers(string dataset,HuntLossModel current,HuntLossModel next)
    {
        var groups=new Dictionary<string,Metrics>(StringComparer.Ordinal);
        var matched=new Dictionary<string,Metrics>(StringComparer.Ordinal);
        var segments=new Dictionary<(string Customer,string Scene),Metrics>();
        foreach (var (source,frame,loss,a,b,supported) in Predictions(dataset,current,next))
        {
            if (!groups.TryGetValue(source,out var metrics)) groups.Add(source,metrics=new());
            metrics.Add(frame,loss,b,a);
            var segment=(source,$"{frame.Phase} class={frame.ClassId} map={frame.Map} {PressureBand(frame)}");
            if (!segments.TryGetValue(segment,out var local)) segments.Add(segment,local=new());
            local.Add(frame,loss,b,a);
            if (!supported || !loss.HasValue) continue;
            if (!matched.TryGetValue(source,out var pair)) matched.Add(source,pair=new());
            pair.Add(frame,loss,b,a);
        }
        var rows=groups.OrderBy(p=>p.Key,StringComparer.Ordinal)
            .Select(p=>p.Value.Report(p.Key,next.Revision!,"*")).ToArray();
        var known=rows.Where(r=>r.Labelled>0).ToArray();
        if (known.Length==0) throw new InvalidDataException("No labelled comparison windows");
        if (groups.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=groups.Count)
            throw new InvalidDataException("Ambiguous customer aliases");
        var common=matched.OrderBy(p=>p.Key,StringComparer.Ordinal)
            .Select(p=>p.Value.Report(p.Key,next.Revision!,"*")).ToArray();
        var slices=segments.OrderBy(p=>p.Key.Customer,StringComparer.Ordinal)
            .ThenBy(p=>p.Key.Scene,StringComparer.Ordinal)
            .Select(p=>p.Value.Report(p.Key.Customer,next.Revision!,p.Key.Scene)).ToArray();
        static ComparisonScore Score(Review[] group,bool byCustomer)
        {
            double Mean(Func<Review,double?> get) => byCustomer ? group.Average(r=>get(r)!.Value)
                : group.Sum(r=>get(r)!.Value*r.Labelled)/group.Sum(r=>r.Labelled);
            return new(Mean(r=>r.Baseline),Mean(r=>r.Brier));
        }
        return new(current.Revision!,next.Revision!,known.Length,known.Sum(r=>r.Labelled),rows.Sum(r=>r.Unknown),
            Score(known,false),Score(known,true),rows,slices,common.Length,common.Sum(r=>r.Labelled),
            common.Length==0?null:Score(common,false),common.Length==0?null:Score(common,true),common);
    }
}
