using System.Security.Cryptography;
using System.Text.Json;
using Wow.Core.Skills;

// Forensic replay of the original shipped model only. Pending inputs never enter Load's training rows.
internal sealed class BaselineAudit
{
    private const string Original="C8E1D1C7E121DF834CE85BA89811B4F7B9AAB6C7BC0A2A58D1C5014AB35C9C0E";
    private readonly Dictionary<string,(long End,Sample Action,bool Probe)> _missing=new(StringComparer.Ordinal);

    internal void Pending(string id,long end,Sample action,bool probe)
    {
        if (action.Ms is <=0 or >1000 || action.Tick==0 ||
            !RogueLearningModel.Accepts(action.State,action.Spell,action.Ms)) return;
        if (!_missing.TryAdd(id,(end,action,probe)) && _missing[id]!=(end,action,probe))
            throw new InvalidDataException("Inconsistent historical terminal action");
    }

    internal static object Coverage(RogueLearningModel model)
    {
        const int need=RogueLearningModel.MinimumArmSamples;
        // Enumerate the model's capped health buckets that intersect the comparison window.
        var rows=(from band in Enumerable.Range(0,6)
                  let maximum=band==5 ? 10000000 : (band+1)*200-1
                  from points in new[]{2,3}
                  from index in Enumerable.Range(0,12)
                  let hp=index<2 ? 1+24*index : 49+48*(index-2)
                  from energy in new[]{45,80}
                  where RogueLearningModel.InWindow(hp,maximum,points,energy)
                  let p=model.Predict(new(hp,maximum,energy,points,1757,6760))
                  select new {Points=points,MinMaximum=Math.Max(1,band*200),MaxMaximum=maximum,
                      MinHealth=hp,MaxHealth=Math.Min(maximum/3,index==11 ? maximum : hp+(index<2?23:47)),
                      MinEnergy=energy,MaxEnergy=energy==45?79:200,
                      p.BuildCount,p.FinishCount,BuildShortfall=Math.Max(0,need-p.BuildCount),
                      FinishShortfall=Math.Max(0,need-p.FinishCount)}).ToArray();
        return new {model.Samples,MinimumPerAction=need,SupportedGroups=rows.Count(r=>r.BuildShortfall+r.FinishShortfall==0),
            Groups=rows.OrderBy(r=>r.BuildShortfall+r.FinishShortfall).ToArray()};
    }

    private sealed class Comparison
    {
        public int Observations {get;private set;}
        public int Shared {get;private set;}
        public int OriginalTrusted {get;private set;}
        public int CurrentTrusted {get;private set;}
        public int ChangedTrustedDecision {get;private set;}
        public int OriginalBothObserved {get;private set;}
        public int CurrentBothObserved {get;private set;}
        private double _original,_current;
        public double? OriginalMaeMs=>Shared==0?null:_original/Shared;
        public double? CurrentMaeMs=>Shared==0?null:_current/Shared;
        public double? ChangeMs=>CurrentMaeMs-OriginalMaeMs;

        internal void Add(Sample action,RoguePrediction old,RoguePrediction next)
        {
            Observations++;
            if (old.Trusted) OriginalTrusted++;
            if (next.Trusted) CurrentTrusted++;
            if (old.Trusted!=next.Trusted || old.Trusted && old.SpellId!=next.SpellId) ChangedTrustedDecision++;
            if (old.BuildCount>0 && old.FinishCount>0) OriginalBothObserved++;
            if (next.BuildCount>0 && next.FinishCount>0) CurrentBothObserved++;
            var a=action.Spell==action.State.Builder?old.BuildMs:old.FinishMs;
            var b=action.Spell==action.State.Builder?next.BuildMs:next.FinishMs;
            if (a<=0 || b<=0) return;
            var actual=Math.Min(RogueLearningModel.CapMs,action.Ms);
            Shared++;
            _original+=Math.Abs(a-actual);
            _current+=Math.Abs(b-actual);
        }
    }

    internal int Verify(string file,Battle[] current,Battle[] later)
    {
        var original=File.ReadAllBytes(file);
        if (Convert.ToHexString(SHA256.HashData(original))!=Original)
            throw new InvalidDataException("Expected the original shipped rogue-linear-v2 baseline");
        var replay=current.ToDictionary(b=>b.Id,StringComparer.Ordinal);
        foreach (var (id,(end,sample,_)) in _missing)
        {
            var b=replay.GetValueOrDefault(id)??new Battle(id,end,[]);
            if (b.End!=end || b.Actions.Any(a=>a.Tick==sample.Tick))
                throw new InvalidDataException("Conflicting historical battle");
            replay[id]=b with { Actions=[..b.Actions,sample] };
        }
        var ordered=replay.Values.OrderBy(x=>x.End).ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
        var model=new RogueLearningModel();
        foreach (var s in ordered.SelectMany(x=>x.Actions)) model.Observe(s.State,s.Spell,s.Ms);
        using var data=new MemoryStream();
        model.Save(data);
        if (!original.AsSpan().SequenceEqual(data.ToArray()))
            throw new InvalidDataException("Historical replay differs from shipped baseline");
        var missing=_missing.Values.ToArray();
        var active=current.SelectMany(b=>b.Actions).ToArray();
        if (model.Samples!=active.Length+missing.Length)
            throw new InvalidDataException("Incorrect observation accounting");
        var inputHash=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            ordered.Select(b=>new {b.Id,b.End,Steps=b.Actions.Select(s=>new {s.Tick,s.Spell,s.Ms,s.State})}))));
        if (inputHash!="09A2B9F0B94A3C789AF22AC0D5F93DBD47B2D253CEBD604D52744BE6959BEB61")
            throw new InvalidDataException("Historical action identities or times do not match");

        var revised=new RogueLearningModel();
        foreach (var s in active) revised.Observe(s.State,s.Spell,s.Ms);
        var overall=new Comparison();
        var spells=new SortedDictionary<uint,Comparison>();
        var cutoff=ordered.Max(b=>b.End);
        foreach (var b in later)
        {
            if (replay.ContainsKey(b.Id) || b.End<=cutoff || b.Actions.Any(s=>b.End-s.Ms<=cutoff))
                throw new InvalidDataException("Later actions must follow the original training period");
            foreach (var s in b.Actions)
            {
                var old=model.Predict(s.State);
                var next=revised.Predict(s.State);
                if (!spells.TryGetValue(s.Spell,out var row)) spells.Add(s.Spell,row=new());
                row.Add(s,old,next);
                overall.Add(s,old,next);
            }
        }
        var breakdown=missing.GroupBy(x=>(x.Probe,x.Action.Spell,x.Action.State.Points))
            .OrderBy(x=>x.Key.Probe).ThenBy(x=>x.Key.Spell).ThenBy(x=>x.Key.Points)
            .Select(x=>new {Source=x.Key.Probe?"probe":"database",x.Key.Spell,x.Key.Points,
                Count=x.Count(),MinMs=x.Min(v=>v.Action.Ms),MaxMs=x.Max(v=>v.Action.Ms)});
        Console.WriteLine(JsonSerializer.Serialize(new {Model=RogueLearningModel.ModelName,Sha256=Original,
            ReplayedBattles=ordered.Length,ReplayedSamples=model.Samples,CurrentBattles=current.Length,
            CurrentSamples=active.Length,MissingReceipts=missing.Length,ProbePending=missing.Count(x=>x.Probe),
            DatabasePending=missing.Count(x=>!x.Probe),Breakdown=breakdown,LaterBattles=later.Length,Overall=overall,Spells=spells,
            OriginalCoverage=Coverage(model),CurrentCoverage=Coverage(revised)}));
        return 0;
    }
}
