namespace Wow.Core.Hunting;

internal sealed record ChainTrace(Guid Id,Guid Battle,uint Entry,int Original,int Next,double Distance,
    double AddsRisk,double CapacityRisk,double FinishRisk,string Result,int DurationMs,bool Sent,bool? Acknowledged,bool CastObserved)
{
    internal bool Valid => Id!=Guid.Empty && Battle!=Guid.Empty && Entry>0 && Original>0 && Next>0 && Original!=Next &&
        Distance is >0 and <=35 && AddsRisk is >=0 and <=.25 && CapacityRisk is >=0 and <=.25 &&
        FinishRisk is >=0 and <=.25 && DurationMs>=0 && (Sent || Acknowledged==null && !CastObserved) &&
        (Result!="submitted" || Sent) && Result is "selecting" or "submitted" or "restoring" or "restored" or "miss" or
            "unsafe" or "changed" or "timeout" or "interrupted" or "blocked" or "unconfirmed";
}

// A case is selected only after the new pursuer is identified. Inputs always come from Before.
internal sealed record CapacityCase(HuntTrainingFrame Before,int Kind,bool? Failure,string Reason,int OverlapMs,
    int? KillDelayMs,bool ExtraObserved,bool OriginalAlive,bool Consistent)
{
    internal bool? FinishFailure => !Consistent ? null : Reason switch
    {
        "death" or "loss" => true,
        "stable" or "shortOverlap" when ExtraObserved && KillDelayMs!=null => KillDelayMs>4000,
        "stable" when OriginalAlive && KillDelayMs==null => true,
        _ => null
    };
}

// Learn only from an ordinary additional pursuer while finishing one intended enemy.
internal sealed record FinishForecast(string Model,int Support,double? Risk)
{
    internal const string Family="hunt-finish-v1";
    internal bool Valid => Model is { Length:16 } && Model.All(char.IsAsciiHexDigit) &&
        Support>=0 && (Support<20 ? Risk==null : Risk is >=0 and <=1);
    internal static bool Eligible(HuntTrainingFrame f) =>
        f is { Threats:1, Combat:true, Moving:false, Phase:"Fight", TargetPercent:>0 and <=40,
            Pressure:{ Elites:0, HighLevel:0, TargetLossPerSecond:not null, SurveyMs:<=750 } } &&
        f.Battle is { } battle && battle!=Guid.Empty && f.Intended==f.Engaged && HuntCapacity.Eligible(f);
    internal static string Band(HuntTrainingFrame f) =>
        f.TargetPercent switch { <=10=>"0-10",<=20=>"10-20",_=>"20-40" };
    internal static string Key(HuntTrainingFrame f) => HuntCapacity.Key(f,0)+"/"+Band(f);
    internal static HuntTrainingFrame Score(HuntTrainingFrame f,HuntLossModel model)
    {
        if (model.Model!=Family || model.Revision==null || !Eligible(f)) return f;
        var bucket=model.Buckets.GetValueOrDefault(Key(f));
        return f with { Finish=new(model.Revision,bucket?.Samples??0,
            HuntLossModel.Supported(Family,bucket)?bucket!.Probability:null) };
    }
    internal string Assessment(HuntTrainingFrame f)
    {
        if (Risk==null) return "finishUnknown";
        if (Risk>.25) return "finishRisk";
        return f.Capacity?.OrdinaryAssessment(f)??"capacityUnknown";
    }
}
internal sealed record CapacityEstimate(int Support,double? Risk,int LocalCount,int LocalFailures)
{
    internal bool Valid => Support>=0 && (Support<20 ? Risk==null : Risk is >=0 and <=1) &&
        LocalCount is >=0 and <=8 && LocalFailures>=0 && LocalFailures<=LocalCount;
}
internal sealed record CapacityForecast(string Model,CapacityEstimate[] Options)
{
    internal bool Valid => Model is {Length:16} && Model.All(char.IsAsciiHexDigit) &&
        Options is {Length:4} && Options.All(o=>o is {Valid:true});

    // Suitability for a further target check only. Never grants permission to switch targets or cast.
    internal string OrdinaryAssessment(HuntTrainingFrame f)
    {
        var p=f.Pressure!;
        if (p.Elites!=0 || p.HighLevel!=0 || p.SurveyMs>750 || f.Hp is not >=80 ||
            p.HealthLossPerSecond is not <=1 || p.TargetLossPerSecond is not >=10 ||
            f.Combat!=true || f.Moving || f.Phase!="Fight" || f.Intended!=f.Engaged)
            return "pressure";
        if (p.Resources is not { } support || support.Skills>0 && support.Ready==0 ||
            support.Pets is { Dead:>0 } || f.Pet && support.Pets?.LowestPercent is not >=50)
            return "support";
        var next=Options[0];
        if (next.Risk==null) return "modelUnknown";
        if (next.Risk>.25) return "modelRisk";
        if (next.LocalFailures!=0) return "localLoss";
        return next.LocalCount<5 ? "localUnknown" : "consider";
    }
}

internal sealed class HuntCapacity
{
    internal const string Family="hunt-capacity-v1";
    internal static string KindName(int kind) => kind switch { 0=>"ordinary",1=>"elite",2=>"high",3=>"highElite",
        _=>throw new InvalidDataException("Unknown additional threat") };
    internal static string Key(HuntTrainingFrame before,int kind)
    {
        var p=before.Pressure!;
        var baseKey=HuntLossModel.PressureKey(p,before.ClassId,before.Pet,before.Health!.Value,
            before.MaxHealth!.Value,HuntLossModel.SupportModel);
        return baseKey+"/"+(before.Hp>=75?"fit":"hurt")+"/"+KindName(kind);
    }

    private readonly bool _legacyTrials;
    internal HuntCapacity(bool legacyTrials=false) => _legacyTrials=legacyTrials;
    private HuntTrainingFrame? _prior,_anchor,_before;
    private long _joined;
    private int _kind,_overlap;
    private bool _separated;
    private HashSet<int>? _group;
    private int _newToken;
    private int? _killDelay;
    private bool _extraObserved,_originalAlive,_consistent;
    private readonly Dictionary<string,List<(Guid Battle,bool Loss)>> _recent=new();

    private static bool Survey(HuntTrainingFrame f) =>
        f.SurveyComplete==true && f.Units!=null && f.Threats==f.Units.Count(u=>u.Threat) &&
        f.Units.Select(u=>u.Token).Distinct().Count()==f.Units.Length;
    internal static bool Eligible(HuntTrainingFrame f) => f is
        { Life:"Alive", Chain:null, Level:>0, Health:>0, MaxHealth:>0, Threats:>=1 and <=4, Rules:not null,
          Pressure:{ IntervalMs:not null,Resources:not null }, Escaping:false } &&
        f.Retreat==null && f.Choice==null && f.Intended.HasValue && f.Engaged>0 && f.Engaged==f.Target &&
        Survey(f) && f.Units!.Any(u=>u.Threat && u.Token==f.Engaged) &&
        f.Units!.Count(u=>u.Threat && u.Level-f.Level>=f.Rules.DangerLevelDifference)==f.Pressure.HighLevel &&
        f.Units!.Count(u=>u.Threat && u.ThreatSide=="player")==f.Pressure.OnPlayer &&
        f.Units!.Count(u=>u.Threat && u.ThreatSide=="pet")==f.Pressure.OnPet;

    private CapacityCase? End(bool? failure,string reason)
    {
        if (_before==null) return null;
        var result=new CapacityCase(_before,_kind,failure,reason,_overlap,
            _killDelay,_extraObserved,_originalAlive,_consistent);
        _before=null;
        _group=null;
        return result;
    }
    internal CapacityCase? Finish() => End(null,"unfinished");

    internal CapacityCase? Observe(HuntTrainingFrame f)
    {
        var previous=_prior;
        _prior=f;
        if (!_legacyTrials && f.RouteIntervention)
        {
            _anchor=null;
            _recent.Clear();
            return End(null,"routeTrial");
        }
        if (previous==null || previous.Run!=f.Run || previous.Map!=f.Map || previous.Seq+1!=f.Seq ||
            previous.ClassId!=f.ClassId || previous.Origin!=f.Origin || previous.Policy!=f.Policy ||
            previous.Mode!=f.Mode || previous.Rules!=f.Rules || previous.Publication>=f.Publication ||
            f.At-previous.At is <0 or >6000)
        {
            _recent.Clear();
            _anchor=Eligible(f)?f:null;
            return End(null,"gap");
        }
        if (f.Life!="Alive" || previous.MaxHealth!=f.MaxHealth || previous.Level!=f.Level) _recent.Clear();
        if (f.Chain!=null)
        {
            _anchor=null;
            return End(null,"chain");
        }
        if (f.At-previous.At>2500)
        {
            _anchor=Eligible(f)?f:null;
            return End(null,"gap");
        }
        if (_before!=null) return Settle(f);
        if (f.Life!="Alive" || f.Escaping || f.Retreat!=null || f.Choice!=null || f.Intended==null ||
            f.MaxHealth==null || f.Units!=null && !Survey(f))
        {
            _anchor=null;
            return null;
        }
        var prior=_anchor;
        if (prior!=null && (f.At-prior.At>2500 || prior.ConfirmedKills!=f.ConfirmedKills ||
            f.Intended!=prior.Intended || f.MaxHealth!=prior.MaxHealth || f.Level!=prior.Level ||
            f.Engaged!=prior.Engaged || f.Target!=prior.Target || f.Battle!=prior.Battle ||
            f.Pet!=prior.Pet)) prior=_anchor=null;
        if (f.Units==null) return null;
        if (prior==null || f.Threats!=prior.Threats+1)
        {
            if (Eligible(f)) _anchor=f;
            else if (prior!=null && (f.Threats!=prior.Threats ||
                prior.Units!.Any(u=>u.Threat && !f.Units.Any(v=>v.Threat && v.Token==u.Token)))) _anchor=null;
            return null;
        }
        _anchor=null;
        long delta=(f.At-f.SurveyAgeMs!.Value)-(prior.At-prior.SurveyAgeMs!.Value);
        if (delta is <=0 or >2500) return null;
        var old=prior.Units!.Where(u=>u.Threat).ToArray();
        if (old.Any(u=>!f.Units.Any(v=>v.Threat && v.Token==u.Token && v.Entry==u.Entry))) return null;
        var extra=f.Units.Single(v=>v.Threat && !old.Any(u=>u.Token==v.Token));
        var observed=prior.Units!.FirstOrDefault(u=>u.Token==extra.Token);
        if (observed is not {Level:>0,Rank:>=0 and <=6,Entry:>0} || extra.Entry!=observed.Entry ||
            extra.Level!=observed.Level || extra.Rank!=observed.Rank || extra.Token==prior.Intended ||
            extra.ThreatSide==null) return null;
        _kind=(observed.Rank is 1 or 2 or 3 ? 1:0) |
            (observed.Level-prior.Level>=prior.Rules!.DangerLevelDifference ? 2:0);
        _before=prior;
        _joined=f.At;
        _newToken=extra.Token;
        _killDelay=null;
        _extraObserved=_originalAlive=false;
        _consistent=f.TargetHealth>0 && f.TargetMaximum==prior.TargetMaximum;
        _group=f.Units.Where(u=>u.Threat).Select(u=>u.Token).ToHashSet();
        _overlap=0;
        _separated=false;
        return Settle(f);
    }

    private CapacityCase? Settle(HuntTrainingFrame f)
    {
        var start=_before!;
        long elapsed=f.At-_joined;
        if (elapsed>6000) return End(null,"gap");
        if (f.Life!="Alive") return End(true,"death");
        if (f.MaxHealth!=start.MaxHealth || f.Health==null || f.Level!=start.Level ||
            f.ConfirmedKills<start.ConfirmedKills ||
            f.ConfirmedKills==start.ConfirmedKills && (f.Engaged!=start.Engaged || f.Target!=start.Target) ||
            f.Choice!=null || f.Escaping || f.Retreat!=null || f.Pet!=start.Pet) return End(null,"interrupted");
        if (f.ConfirmedKills!=start.ConfirmedKills)
        {
            if (f.ConfirmedKills-start.ConfirmedKills!=1 || f.LastKill!=start.Engaged) _consistent=false;
            else _killDelay??=(int)elapsed;
        }
        else if (_killDelay!=null || f.TargetMaximum!=start.TargetMaximum ||
            f.Battle!=start.Battle || f.Intended!=start.Intended) _consistent=false;
        _originalAlive=false;
        if (f.Units!=null)
        {
            if (!Survey(f)) return End(null,"partial");
            if (f.Units.Any(u=>u.Threat && !_group!.Contains(u.Token))) return End(null,"anotherJoin");
            if (f.At-f.SurveyAgeMs>_joined && f.Units.Any(u=>u.Threat && u.Token==_newToken))
            {
                if (_killDelay!=null && f.At-f.SurveyAgeMs>=_joined+_killDelay) _extraObserved=true;
                _originalAlive=f.TargetHealth>0 && f.Units.Any(u=>u.Threat && u.Token==start.Engaged);
            }
            if (!f.Units.Any(u=>u.Threat && u.Token==_newToken) ||
                !f.Units.Any(u=>u.Threat && u.Token!=_newToken)) _separated=true;
            if (!_separated && f.At-f.SurveyAgeMs>_joined)
                _overlap=(int)(elapsed-f.SurveyAgeMs!.Value);
        }
        if (100m*(start.Health!.Value-f.Health.Value)>=15m*start.MaxHealth!.Value) return End(true,"loss");
        if (elapsed<4000) return null;
        return _overlap>=1000 ? End(false,"stable") : End(null,"shortOverlap");
    }

    // Recent local outcomes cannot travel to another role, session or health scale.
    internal HuntTrainingFrame Forecast(HuntTrainingFrame f,HuntLossModel model)
    {
        var settled=Observe(f);
        if (settled is { Failure:bool loss,Before.Battle:Guid battle } && battle!=Guid.Empty && f.Life=="Alive")
        {
            var key=Key(settled.Before,settled.Kind);
            if (!_recent.TryGetValue(key,out var history))
            {
                if (_recent.Count>=128) _recent.Clear();
                _recent[key]=history=new();
            }
            int existing=history.FindIndex(x=>x.Battle==battle);
            if (existing>=0) history[existing]=(battle,history[existing].Loss || loss);
            else
            {
                if (history.Count>=8) history.RemoveAt(0);
                history.Add((battle,loss));
            }
        }
        if (model.Model!=Family || model.Revision==null || !Eligible(f)) return f;
        var options=new CapacityEstimate[4];
        for (int kind=0;kind<4;kind++)
        {
            var key=Key(f,kind);
            var bucket=model.Buckets.GetValueOrDefault(key);
            var local=_recent.GetValueOrDefault(key);
            int localCount=0,localFailures=0;
            if (local!=null && f.Battle is { } active && active!=Guid.Empty)
                foreach (var sample in local)
                {
                    if (sample.Battle==active && !sample.Loss) continue;
                    localCount++;
                    if (sample.Loss) localFailures++;
                }
            options[kind]=new(bucket?.Samples??0,HuntLossModel.Supported(Family,bucket)?bucket!.Probability:null,
                localCount,localFailures);
        }
        return f with { Capacity=new(model.Revision,options) };
    }
}
