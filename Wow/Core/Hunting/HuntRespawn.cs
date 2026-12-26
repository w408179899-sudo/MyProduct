namespace Wow.Core.Hunting;

// Conditional probability of another stationary aggressive unit appearing during a clear window.
internal sealed record RespawnForecast(int KillSeq,uint Entry,float X,float Y,float Z,int AgeMs,
    int Support=0,double? Risk=null)
{
    internal const string Family="hunt-respawn-v1";
    internal const int Horizon=15000;
    internal string Key(uint map)=>FormattableString.Invariant($"{map}/{Entry}/{AgeMs/Horizon}");
    internal bool Valid=>KillSeq>0 && Entry!=0 && float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z) &&
        AgeMs is >=0 and <900000 && Support>=0 && (Support<20?Risk==null:Risk is >=0 and <=1);
    internal RespawnForecast Score(uint map,HuntLossModel? model)
    {
        var bucket=model?.Buckets.GetValueOrDefault(Key(map));
        return this with {Support=bucket?.Samples??0,Risk=bucket?.Samples>=20?bucket.Probability:null};
    }
    internal bool Near(float x,float y,float z,double radius) =>
        Math.Abs(Z-z)<=3 && (X-x)*(X-x)+(Y-y)*(Y-y)<=radius*radius;
}

internal sealed record RespawnOutcome(HuntTrainingFrame Start,RespawnForecast Forecast,string Result,
    int? LowerMs=null,int? UpperMs=null)
{
    internal bool? Returned=>Result switch {"returned"=>true,"clear"=>false,_=>null};
}

internal sealed record RespawnGuard(RespawnForecast Forecast,int Suggested,bool Applied)
{
    internal static bool Eligible(TargetChoice pick,int alternative)
    {
        if (pick.Suggested!=0 || pick.Places is not {Suggested:0} history ||
            alternative<=0 || alternative>=pick.Options.Length) return false;
        var a=pick.Options[0];
        var b=pick.Options[alternative];
        var original=history.Options[0];
        var next=history.Options[alternative];
        return !b.Elite && b.LevelGap!=null && a.LevelGap!=null && b.LevelGap<=a.LevelGap &&
            a.Direct==b.Direct && a.Aggressive==b.Aggressive && b.Nearby<=a.Nearby &&
            b.Dangerous<=a.Dangerous && b.Along<=a.Along && next.Count<=original.Count &&
            (pick.Model==null || a.Risk!=null && b.Risk<=a.Risk) &&
            (history.Model==null || original.Risk!=null && next.Risk<=original.Risk);
    }
    private bool IsExposed(PlaceOption place,HuntRules rules)=>
        Forecast.Near(place.X,place.Y,place.Z,(double)rules.LowAggressorRadius);
    internal bool Valid(TargetChoice pick,HuntTrainingFrame frame) =>
        frame.Policy?.RespawnModel!=null && Forecast is {Valid:true,Risk:>=.6} &&
        Forecast.KillSeq<frame.Seq && Eligible(pick,Suggested) &&
        (frame.Rules==null || IsExposed(pick.Places!.Options[0],frame.Rules)) &&
        (Applied ? frame.Policy.ApplyRespawn && pick.Selected==Suggested : pick.Selected==0);
}

internal sealed record RespawnAction(Guid Episode,string Action,string Stage,RespawnForecast Forecast,int WindowSeq,long ObservedAt,
    float FromX,float FromY,float FromZ,float ToX,float ToY,float ToZ,bool Applied)
{
    internal bool Valid(HuntTrainingFrame f) => Episode!=Guid.Empty && Forecast is {Valid:true,Risk:>=.6} &&
        Forecast.KillSeq<WindowSeq && WindowSeq<f.Seq && ObservedAt>0 && ObservedAt<=f.At && f.Policy is {HuntMode:"Free",RespawnModel:not null} p &&
        (!Applied || p.ApplyRespawn) && float.IsFinite(FromX) && float.IsFinite(FromY) &&
        float.IsFinite(FromZ) && float.IsFinite(ToX) && float.IsFinite(ToY) && float.IsFinite(ToZ) &&
        Action switch
        {
            "rest"=>Stage is "site" or "move" or "return",
            "loot"=>Stage=="order",
            "wait"=>p.WaitForPull && Stage is "plan" or "watch",
            "chain"=>p.ChainPull && Stage is "plan" or "select" or "throw",
            "shift"=>p.MoveForPull && Stage is "plan" or "move" or "arrival",
            "pack"=>p.ApplyPack && Stage is "plan" or "move" or "arrival",
            _=>false
        };
}

internal sealed class RespawnMonitor(HuntLossModel? predictor=null)
{
    private sealed record Anchor(HuntUnit Unit,long Since,long At,bool Stable);
    private sealed class Site(RespawnForecast point,long killed)
    {
        internal RespawnForecast Point=point;
        internal readonly long Killed=killed;
        internal HuntTrainingFrame? Start;
        internal long Began,LastClear,Appeared;
        internal HuntUnit? Candidate;
    }
    private readonly Dictionary<int,Anchor> _anchors=[];
    private readonly HashSet<int> _seen=[];
    private readonly List<Site> _sites=[];
    private HuntTrainingFrame? _last;
    private long _survey,_at;
    private Guid _generation;
    private readonly List<RespawnAction> _actions=[];
    private readonly HashSet<(string Action,string Stage,int Kill,int Age)> _logged=[];
    private Guid _episode;

    internal bool HasActions=>_actions.Count>0;

    internal void Record(Guid episode,string action,string stage,RespawnForecast forecast,long now,
        float x,float y,float z,float endX,float endY,float endZ,bool applied)
    {
        if (episode!=_episode) { _episode=episode; _logged.Clear(); }
        if (_actions.Count>=8 || _logged.Count>=64 ||
            !_logged.Add((action,stage,forecast.KillSeq,forecast.AgeMs))) return;
        if (_sites.FirstOrDefault(s=>ReferenceEquals(s.Point,forecast))?.Start is { } start)
            _actions.Add(new(episode,action,stage,forecast,start.Seq,now,x,y,z,endX,endY,endZ,applied));
    }

    internal RespawnAction[]? TakeActions(Guid generation,Guid run)
    {
        if (_actions.Count==0) return null;
        var result=generation==_generation && _last?.Run==run ? _actions.ToArray() : null;
        _actions.Clear();
        return result;
    }

    private static bool Known(HuntUnit u)=>u.Token>0 && u.Entry>0 &&
        u.X is float x && u.Y is float y && u.Z is float z && float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z);
    private static bool Still(HuntUnit a,HuntUnit b)=>a.Entry==b.Entry && Math.Abs(a.Z!.Value-b.Z!.Value)<=1 &&
        Math.Pow(a.X!.Value-b.X!.Value,2)+Math.Pow(a.Y!.Value-b.Y!.Value,2)<=1;
    private static bool Idle(HuntUnit u)=>u.Aggressive && !u.Threat && !u.PetAttacking && u.Rank is >=0 and <=6 &&
        (u.VelocityX==null || u.VelocityX*u.VelocityX+u.VelocityY*u.VelocityY<=1);

    internal void Reset(Action<RespawnOutcome>? emit=null)
    {
        foreach (var site in _sites)
            if (site.Start!=null) emit?.Invoke(new(site.Start,site.Point,"interrupted"));
        _actions.Clear();
        _logged.Clear();
        _sites.Clear();
        _anchors.Clear();
        _seen.Clear();
        _last=null;
        _survey=_at=0;
    }

    internal RespawnForecast[]? Observe(HuntTrainingFrame f,Guid generation,
        Action<RespawnOutcome>? emit=null)
    {
        if (_last is { } prior && (generation!=_generation || prior.Run!=f.Run || prior.Map!=f.Map ||
            prior.ClassId!=f.ClassId || prior.Origin!=f.Origin || prior.Policy!=f.Policy || prior.Mode!=f.Mode ||
            prior.Rules!=f.Rules || prior.Seq+1!=f.Seq || prior.Publication>=f.Publication ||
            f.At<prior.At || f.At-prior.At>5000 || f.ConfirmedKills<prior.ConfirmedKills)) Reset(emit);
        _generation=generation;
        if (f.Life!="Alive" || f.Policy?.HuntMode!="Free") {Reset(emit);return null;}
        var previous=_last;
        _last=f;
        if (previous!=null && f.ConfirmedKills==previous.ConfirmedKills+1 && f.LastKill>0 &&
            _anchors.Remove(f.LastKill,out var anchor) && anchor.Stable && f.At-anchor.At<=90000)
        {
            var unit=anchor.Unit;
            var p=new RespawnForecast(f.Seq,unit.Entry,unit.X!.Value,unit.Y!.Value,unit.Z!.Value,0);
            if (_sites.Count<12 && !_sites.Any(s=>s.Point.Entry==p.Entry && s.Point.Near(p.X,p.Y,p.Z,8)))
                _sites.Add(new(p,f.At));
        }
        if (_sites.Count>0 && (f.Units==null || f.SurveyVersion==_survey))
        {
            for (int i=_sites.Count-1;i>=0;i--)
            {
                var site=_sites[i];
                if (site.Point.Near(f.X,f.Y,f.Z,30)) continue;
                if (site.Start!=null) emit?.Invoke(new(site.Start,site.Point,"range"));
                _sites.RemoveAt(i);
            }
        }
        if (f.Units==null || f.SurveyVersion==_survey)
        {
            if (f.At-_at>5000 && _at>0) Reset(emit);
            return null;
        }
        if (f.SurveyComplete!=true || f.Visible!=f.Units.Length || f.SurveyVersion==null ||
            f.SurveyVersion<_survey || f.SurveyAgeMs is not (>=0 and <=1500) ||
            f.Units.Any(u=>!Known(u)) || f.Units.Select(u=>u.Token).Distinct().Count()!=f.Units.Length)
        {
            Reset(emit);
            return null;
        }
        long at=f.At-f.SurveyAgeMs.Value;
        if (_at>0 && (at<=_at || at-_at>5000)) {Reset(emit);_last=f;}
        _survey=f.SurveyVersion.Value;
        _at=at;
        List<RespawnForecast>? starts=null;
        for (int i=_sites.Count-1;i>=0;i--)
        {
            var s=_sites[i];
            var p=s.Point;
            void Close(string result,int? lower=null,int? upper=null)
            {
                if (s.Start!=null) emit?.Invoke(new(s.Start,s.Point,result,lower,upper));
                _sites.RemoveAt(i);
            }
            if (!p.Near(f.X,f.Y,f.Z,30) || at-s.Killed>=900000) {Close("range");continue;}
            if (at<=s.Killed) continue;
            HuntUnit? match=null;
            bool ambiguous=false;
            foreach (var u in f.Units)
            {
                if (u.Entry!=p.Entry || !p.Near(u.X!.Value,u.Y!.Value,u.Z!.Value,4)) continue;
                if (match!=null || !Idle(u)) {ambiguous=true;break;}
                match=u;
            }
            if (ambiguous) {Close("ambiguous");continue;}
            if (s.Candidate is { } found)
            {
                if (match?.Token!=found.Token || !Still(found,match)) Close("moving");
                else if (at-s.Appeared>=500)
                    Close("returned",(int)(s.LastClear-s.Killed),(int)(s.Appeared-s.Killed));
                continue;
            }
            if (match!=null)
            {
                if (s.Start==null || _seen.Contains(match.Token) || at-s.Began>RespawnForecast.Horizon)
                    Close("uncertain");
                else {s.Candidate=match;s.Appeared=at;}
                continue;
            }
            s.LastClear=at;
            if (s.Start!=null && at-s.Began<RespawnForecast.Horizon) continue;
            if (s.Start!=null) emit?.Invoke(new(s.Start,p,"clear"));
            s.Began=at;
            s.Start=f;
            s.Point=(p with {AgeMs=(int)(at-s.Killed)}).Score(f.Map,predictor);
            (starts??=[]).Add(s.Point);
        }
        foreach (var u in f.Units)
        {
            _seen.Add(u.Token);
            if (!Idle(u))
            {
                if (!u.Threat && !u.PetAttacking) _anchors.Remove(u.Token);
                continue;
            }
            if (_anchors.TryGetValue(u.Token,out var priorAnchor) && at-priorAnchor.At<=5000 && Still(priorAnchor.Unit,u))
                _anchors[u.Token]=priorAnchor with {At=at,Stable=at-priorAnchor.Since>=500};
            else if (_anchors.Count<128 || _anchors.ContainsKey(u.Token))
                _anchors[u.Token]=new(u,at,at,false);
        }
        if (_anchors.Count>=96)
            foreach (var key in _anchors.Where(k=>at-k.Value.At>90000).Select(k=>k.Key).ToArray())
                _anchors.Remove(key);
        if (_seen.Count>4096) Reset(emit);
        return starts?.ToArray();
    }

    internal IEnumerable<RespawnForecast> Warnings(Guid generation,uint map,long now)
    {
        if (_last?.Map!=map || _generation!=generation || generation==Guid.Empty || now<_last.At || now-_at>2000)
            return [];
        return _sites.Where(s=>s.Start!=null && s.Candidate==null && now-s.Began<RespawnForecast.Horizon &&
            s.Point.Risk>=.6).Select(s=>s.Point);
    }
}
