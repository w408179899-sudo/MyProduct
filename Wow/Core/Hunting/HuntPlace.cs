namespace Wow.Core.Hunting;

// Counts refer to prior nominations nearby, never to the outcome being predicted.
internal sealed record PlaceOption(float X,float Y,float Z,int Deaths,int Blocks,int Adds,int? AgeMs,
    int Support=0,double? Risk=null)
{
    internal int Count=>Deaths+Blocks+Adds;
    internal bool Valid=>float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z) &&
        Deaths is >=0 and <=64 && Blocks is >=0 and <=64 && Adds is >=0 and <=64 && Count<=64 &&
        (Count==0 ? AgeMs==null : AgeMs is >=0 and <900000) &&
        Support>=0 && (Support<20 ? Risk==null : Risk is >=0 and <=1);
}

internal sealed record PlaceDecision(PlaceOption[] Options,string? Model,int Suggested,bool Applied)
{
    internal const string Family="hunt-place-v1";
    internal static string Key(byte role,long hp,long maximum,TargetOption target,PlaceOption history) =>
        FormattableString.Invariant($"{role}/{hp<maximum*.6}/{target.Direct}/{target.Aggressive}/{target.Nearby>0}/{history.Deaths>0}/{history.Blocks>0}/{history.Adds>0}/{history.Count>=2}/{history.AgeMs<300000}");

    private static bool Better(TargetOption a,TargetOption b,PlaceOption old,PlaceOption next,bool otherModel)
        => old.AgeMs<300000 && old.Count>0 && old.Risk is double risk && next.Risk is double improved &&
            improved<=.25 && improved+.10<=risk && next.Count<old.Count &&
            (!otherModel || a.Risk is double baseline && b.Risk is double candidate && candidate<=baseline) &&
            b.LevelGap!=null && a.LevelGap!=null && b.LevelGap<=a.LevelGap && !b.Elite &&
            b.Direct==a.Direct && b.Aggressive==a.Aggressive && b.Nearby<=a.Nearby &&
            b.Along<=a.Along && b.Dangerous<=a.Dangerous;

    internal static PlaceDecision Score(TargetChoice pick,PlaceOption[] places,byte role,HuntLossModel? model,bool apply)
    {
        if (model is not {Model:Family,Revision:not null}) return new(places,null,0,false);
        int best=0;
        for (int i=0;i<places.Length;i++)
        {
            var key=Key(role,pick.Health,pick.Maximum,pick.Options[i],places[i]);
            var bucket=model.Buckets.GetValueOrDefault(key);
            places[i]=places[i] with {Support=bucket?.Samples??0,Risk=bucket?.Samples>=20?bucket.Probability:null};
            if (i>0 && pick.Suggested==0 && Better(pick.Options[0],pick.Options[i],places[0],places[i],pick.Model!=null)
                && places[i].Risk<places[best].Risk) best=i;
        }
        return new(places,model.Revision,best,apply && best!=0);
    }

    internal bool Valid(TargetChoice pick,HuntPolicy? policy) =>
        Options!=null && Options.Length==pick.Options.Length && Suggested>=0 && Suggested<Options.Length &&
        Options.All(o=>o is {Valid:true} && (Model!=null || o.Support==0)) &&
        Model==policy?.PlaceModel && (Suggested==0 || pick.Suggested==0 &&
            Better(pick.Options[0],pick.Options[Suggested],Options[0],Options[Suggested],pick.Model!=null)) &&
        (!Applied || Suggested>0 && pick.Selected==Suggested && policy?.ApplyPlace==true);
}

// Observe only the chosen target. Missing follow-up and uncertain extra pulls are censored.
internal sealed class PlaceWindow(HuntTrainingFrame first)
{
    internal HuntTrainingFrame First=>first;
    private readonly TargetChoice _pick=first.Choice!;
    private HuntTrainingFrame? _previous;
    private long _survey=first.SurveyVersion??0;
    private long _at=first.At-(first.SurveyAgeMs??0);
    private bool _pursued;
    private static bool Complete(HuntTrainingFrame f)=>f.SurveyComplete==true && f.SurveyVersion>0 &&
        f.SurveyAgeMs is >=0 and <=1500 && f.Units!=null && f.Threats==f.Units.Count(u=>u.Threat) &&
        f.Units.All(u=>!u.Threat || u.ThreatSide!=null) && f.Units.Select(u=>u.Token).Distinct().Count()==f.Units.Length;
    internal bool Ready=>first.Blocks!=null && first.Life=="Alive" && first.Intended==_pick.Token &&
        first.ConfirmedKills==_pick.Kills && !first.Escaping && first.Chain==null &&
        first.At-_pick.Started is >=0 and <=1500 && _at-_pick.Started is >=-1500 and <=250 &&
        Complete(first) && first.Threats==0 && first.Units!.Any(u=>u.Token==_pick.Token);
    internal string? Step(HuntTrainingFrame f)
    {
        var last=_previous??first;
        if (f.Run!=first.Run || f.Map!=first.Map || f.ClassId!=first.ClassId || f.Origin!=first.Origin ||
            f.Mode!=first.Mode || f.Rules!=first.Rules || f.Policy!=first.Policy || f.Seq!=last.Seq+1 ||
            f.Publication<=last.Publication || f.At<last.At || f.At-last.At>2500 ||
            f.At-_pick.Started>12500 || f.Choice!=null || f.Chain!=null ||
            f.Blocks==null || f.Blocks<last.Blocks) return "unknown";
        _previous=f;
        if (f.Life!="Alive") return f.Life=="Dead"?"death":"unknown";
        bool killed=f.ConfirmedKills==(long)_pick.Kills+1 && f.LastKill==_pick.Token;
        if (f.Escaping || f.Retreat!=null || f.Intended!=_pick.Token && !(killed && f.Intended==0) ||
            !killed && f.Engaged!=0 && f.Engaged!=_pick.Token ||
            f.ConfirmedKills!=_pick.Kills && !killed) return "unknown";
        if (f.Blocks>first.Blocks) return !killed && (f.Nominated==_pick.Token || f.Engaged==_pick.Token)?"blocked":"unknown";
        if (f.Units!=null && !Complete(f)) return "unknown";
        if (f.Units==null || f.SurveyVersion==_survey)
            return killed || f.At-_at>2500 ? "unknown" : null;
        if (f.SurveyVersion<_survey) return "unknown";
        long at=f.At-f.SurveyAgeMs!.Value;
        if (at<=_at || at-_at>2500 || at<_pick.Started) return "unknown";
        _survey=f.SurveyVersion!.Value;
        _at=at;
        var chasing=f.Units!.Any(u=>u.Threat && u.Token==_pick.Token);
        if (f.Units!.Any(u=>u.Threat && u.Token!=_pick.Token))
            return (chasing || _pursued) && at-_pick.Started<=10000 ? "added" : "unknown";
        _pursued|=chasing;
        if (killed) return _pursued && f.SurveyAgeMs<=250 ? "clean" : "unknown";
        if (at-_pick.Started>=10000) return chasing ? "clean" : "unknown";
        return null;
    }
}

internal sealed record PlaceEvent(Guid Run,int Seq,uint Map,long At,PlaceOption Point,string Reason)
{
    internal static PlaceEvent? From(PlaceWindow window,HuntTrainingFrame last,string reason)
    {
        if (reason is not ("death" or "blocked" or "added")) return null;
        var first=window.First;
        var choice=first.Choice!;
        return new(first.Run,first.Seq,first.Map,last.At,choice.Places!.Options[choice.Selected],reason);
    }
}

internal sealed class HuntPlaceMemory
{
    internal const int LifetimeMs=900000;
    internal const int Limit=64;
    private readonly List<PlaceEvent> _events=[];
    private Task<PlaceEvent[]>? _restore;
    internal HuntPlaceMemory() { }
    internal HuntPlaceMemory(Guid generation,uint map,Task<PlaceEvent[]> restore)
    {
        _generation=generation;
        _map=map;
        if (generation!=Guid.Empty) _restore=restore;
    }
    private PlaceWindow? _pending;
    private Guid _generation;
    private uint _map;
    private long _time;
    internal bool Pending=>_pending!=null;
    internal int Blocks {get;private set;}
    internal void Blocked() { if (Blocks<int.MaxValue) Blocks++; }

    private void Update(Guid generation,uint map,long now)
    {
        if (generation==Guid.Empty || generation!=_generation || map!=_map || now<_time)
        {
            _restore=null;
            _events.Clear();
            _pending=null;
        }
        _time=now;
        _generation=generation;
        _map=map;
        while (_events.Count>0 && now-_events[0].At>=LifetimeMs) _events.RemoveAt(0);
        // Merge on the hunt loop only. A slow disk must never delay or replace a live decision.
        if (_restore is {IsCompleted:true} restore)
        {
            _restore=null;
            if (!restore.IsCompletedSuccessfully || restore.Result.Length==0) return;
            var combined=_events.Concat(restore.Result.Where(e=>e.Map==map && e.At<=now && now-e.At<LifetimeMs))
                .DistinctBy(e=>(e.Run,e.Seq)).OrderBy(e=>e.At).TakeLast(Limit).ToArray();
            _events.Clear();
            _events.AddRange(combined);
        }
    }

    internal PlaceOption[] DescribeAll(Guid generation,uint map,long now,IEnumerable<(float X,float Y,float Z)> targets)
    {
        Update(generation,map,now);
        return targets.Select(p=>Local(now,p.X,p.Y,p.Z)).ToArray();
    }

    internal PlaceOption Describe(Guid generation,uint map,long now,float x,float y,float z)
    {
        Update(generation,map,now);
        return Local(now,x,y,z);
    }

    private PlaceOption Local(long now,float x,float y,float z)
    {
        int died=0,blocked=0,added=0;
        int? age=null;
        foreach (var e in _events)
        {
            var p=e.Point;
            if (Math.Abs(p.Z-z)>3 || (p.X-x)*(p.X-x)+(p.Y-y)*(p.Y-y)>64) continue;
            age=(int)(now-e.At);
            if (e.Reason=="death") died++;
            else if (e.Reason=="blocked") blocked++;
            else added++;
        }
        return new(x,y,z,died,blocked,added,age);
    }

    internal void Observe(Guid generation,HuntTrainingFrame frame)
    {
        Update(generation,frame.Map,frame.At);
        if (generation==Guid.Empty) return;
        if (_pending?.Step(frame) is { } reason)
        {
            if (PlaceEvent.From(_pending,frame,reason) is { } item)
            {
                _events.Add(item);
                if (_events.Count>Limit) _events.RemoveAt(0);
            }
            _pending=null;
        }
        if (frame.Choice?.Places!=null)
        {
            var window=new PlaceWindow(frame);
            _pending=window.Ready ? window : null;
        }
    }
}
