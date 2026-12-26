namespace Wow.Core.Hunting;

// Cumulative requests and observed recovery. Neither is proof of inventory consumption.
internal sealed record SupplyCounts(int Potions,int PotionFeedback,int Food,int FoodFeedback)
{
    internal bool Valid => Potions>=0 && PotionFeedback>=0 && PotionFeedback<=Potions &&
        Food>=0 && FoodFeedback>=0 && FoodFeedback<=Food;
    internal bool Follows(SupplyCounts older) => Potions>=older.Potions && Food>=older.Food &&
        PotionFeedback>=older.PotionFeedback && FoodFeedback>=older.FoodFeedback;
}

// An observed health change may come from pets, ongoing effects or another player.
// Only pre-window features are used in the key. Never assign damage to a spell here.
internal sealed record PackForecast(string Model,int Support,double? Risk)
{
    internal const string Family="hunt-pack-v1";
    internal bool Valid => Model is {Length:16} && Model.All(char.IsAsciiHexDigit) && Support>=0 &&
        (Support<20 ? Risk==null : Risk is >=0 and <=1);

    internal static bool KnownThreats(HuntTrainingFrame f) =>
        f.SurveyComplete==true && f.Units!=null && f.Units.Count(u=>u.Threat)==f.Threats &&
        f.Units.DistinctBy(u=>u.Token).Count()==f.Units.Length;

    internal static bool Eligible(HuntTrainingFrame f) =>
        f is { Life:"Alive",Phase:"Fight",Combat:true,Escaping:false,Retreat:null,Chain:null,Formation:null,
            Health:>0,MaxHealth:>0,SurveyComplete:true,SurveyAgeMs:>=0 and <=750,SurveyVersion:>0,
            Threats:>=2 and <=5,Units:not null,Engaged:>0 } && f.Target==f.Engaged &&
        f.Battle is { } battle && battle!=Guid.Empty && f.Units.Any(u=>u.Threat && u.Token==f.Target) &&
        KnownThreats(f) &&
        f.Units.All(u=>!u.Threat || u is {Entry:>0,Health:>0,Maximum:>0,Rank:>=0 and <=6,Level:>0,
            ThreatSide:not null,X:not null,Y:not null,Z:not null} && u.Health<=u.Maximum);

    internal static string Spacing(HuntTrainingFrame f)
    {
        int close=0,near=0;
        foreach (var u in f.Units!)
        {
            if (!u.Threat) continue;
            double x=u.X!.Value-f.X,y=u.Y!.Value-f.Y,z=u.Z!.Value-f.Z;
            double d=x*x+y*y+z*z;
            if (d<=25) close++;
            if (d<=100) near++;
        }
        return close==f.Threats ? "all5" : close>=2 ? "two5" : near>=2 ? "two10" : "spread";
    }

    internal static string Key(HuntTrainingFrame f) => Key(f,Spacing(f));
    internal static string Key(HuntTrainingFrame f,string spacing) =>
        FormattableString.Invariant($"{f.ClassId}/{f.Threats}/{f.Pet}/{f.Moving}/{f.Hp<65}/{f.Units!.Any(u=>u.Threat && u.Rank is 1 or 2 or 3)}/{spacing}");

    internal static HuntTrainingFrame Score(HuntTrainingFrame f,HuntLossModel model)
    {
        if (model.Model!=Family || model.Revision==null || !Eligible(f)) return f;
        var bucket=model.Buckets.GetValueOrDefault(Key(f));
        return f with {PackRisk=new(model.Revision,bucket?.Samples??0,
            HuntLossModel.Supported(Family,bucket)?bucket!.Probability:null)};
    }
}

internal sealed record PackEvidence(Guid Battle,string From,int Local,int SupportFrom,int SupportTo,
    double RiskFrom,double RiskTo,int Primary,int Other)
{
    internal bool Valid => Battle!=Guid.Empty && Primary>0 && Other>0 && Primary!=Other && From=="two10" && Local is >=3 and <=8 &&
        SupportFrom>=20 && SupportTo>=20 && RiskFrom is >=0 and <=1 && RiskTo is >=0 and <=.30 &&
        RiskFrom-RiskTo>=.15;
}

internal sealed record PackMove(Guid Id,PackEvidence Evidence,double Length,float X,float Y,float Z,
    int Viable,string Result,int DurationMs)
{
    internal bool Valid => Id!=Guid.Empty && Evidence is {Valid:true} && Length is >0 and <=5 &&
        float.IsFinite(X) && float.IsFinite(Y) && float.IsFinite(Z) && Viable is >0 and <=4 &&
        DurationMs>=0 && Result is "moving" or "arrived" or "alreadyClose" or "damaged" or
            "unsafe" or "added" or "timeout" or "blocked" or "interrupted";
}

// Only distinct, earlier fights count. A trial cannot grant itself permission for the next one.
internal sealed class PackReadiness
{
    private HuntTrainingFrame? _prior;
    private PackObservation? _pending;
    private Guid? _intervention;
    private readonly List<Guid> _wins=[];
    internal PackEvidence? Observe(HuntTrainingFrame f,HuntLossModel model)
    {
        if (_prior is not { } p || f.Run!=p.Run || f.Map!=p.Map || f.Level!=p.Level ||
            f.ClassId!=p.ClassId || f.Mode!=p.Mode || f.Policy!=p.Policy || f.MaxHealth!=p.MaxHealth ||
            f.Seq!=p.Seq+1 || f.Publication<=p.Publication || f.At<p.At || f.Life!="Alive")
        {
            _pending=null;
            _intervention=null;
            _wins.Clear();
        }
        _prior=f;
        if (f.Formation!=null || f.Chain!=null || f.Retreat!=null || f.Escaping || f.RouteIntervention)
        {
            _intervention=f.Formation?.Evidence.Battle??f.Chain?.Battle??f.Battle;
            _pending=null;
            if (f.RouteIntervention || f.Escaping || f.Retreat!=null || f.Formation is {Result:"damaged" or "added"}) _wins.Clear();
        }
        if (_pending?.Step(f) is { } window)
        {
            _pending=null;
            if (window.Failure==true) _wins.Clear();
            if (window.Failure==false && !_wins.Contains(window.Start.Battle!.Value))
            {
                if (_wins.Count==8) _wins.RemoveAt(0);
                _wins.Add(window.Start.Battle.Value);
            }
        }
        if (!PackForecast.Eligible(f) || f.Battle==_intervention || f is not
            {Mode:"Adaptive",Level:>0,Pet:false,Moving:false,Threats:2,Hp:>=80,TargetPercent:>20,
             Pressure:{OnPlayer:2,OnPet:0,Elites:0,HighLevel:0,HealthLossPerSecond:<=1,SurveyMs:<=500,
                Resources:{ } support}} || support.Skills>0 && support.Ready==0 ||
            f.Units!.Any(u=>u.Threat && (u.Rank!=0 || u.ThreatSide!="player"))) return null;
        var from=PackForecast.Spacing(f);
        if (from=="all5")
        {
            _pending??=new("",f);
            return null;
        }
        var local=_wins.Count(id=>id!=f.Battle);
        if (local<3 || from!="two10" || model.Model!=PackForecast.Family ||
            f.PackRisk is not {Risk:double risk} current || current.Model!=model.Revision) return null;
        var close=model.Buckets.GetValueOrDefault(PackForecast.Key(f,"all5"));
        if (!HuntLossModel.Supported(PackForecast.Family,close)) return null;
        var evidence=new PackEvidence(f.Battle!.Value,from,local,current.Support,close!.Samples,risk,close.Probability,
            f.Target,f.Units!.Single(u=>u.Threat && u.Token!=f.Target).Token);
        return evidence.Valid ? evidence : null;
    }
}

internal sealed record PackWindow(string Customer,HuntTrainingFrame Start,string Reason,bool? Failure,
    int Ms=0,int Damaged=0,double TotalLoss=0,uint? FeedbackSpell=null);

// Non-overlapping intervals. A new world publication alone cannot establish a new monster reading.
internal sealed class PackObservation(string owner,HuntTrainingFrame first)
{
    private long _lastSurvey=first.SurveyVersion!.Value;
    private uint? _spell;
    private bool _mixed;
    internal PackWindow Unknown(string reason) => new(owner,first,reason,null);
    internal PackWindow? Step(HuntTrainingFrame f)
    {
        if (f.Formation!=null) return Unknown("formation");
        if (f.At-first.At>4000) return Unknown("timeout");
        if (f.Life!="Alive") return new(owner,first,"death",true);
        if (f.Level!=first.Level || f.MaxHealth!=first.MaxHealth || f.Health==null || f.Pet!=first.Pet ||
            f.Chain!=null || f.Choice!=null) return Unknown("changed");
        if (100m*(first.Health-f.Health)>=15m*first.MaxHealth) return new(owner,first,"loss",true);
        if (f.Escaping || f.Retreat!=null) return new(owner,first,"retreat",true);
        if (f.Battle!=first.Battle || f.ConfirmedKills!=first.ConfirmedKills || f.Target!=first.Target ||
            f.Engaged!=first.Engaged || f.Phase!="Fight" || f.Combat!=true) return Unknown("combatChanged");
        foreach (var s in f.Skills??[])
        {
            if (_spell!=null || s.Feedback!="confirmed" || s.Battle!=first.Battle || s.Token!=first.Target ||
                s.Mixed || s.Retries!=0) _mixed=true;
            _spell=s.Spell;
        }
        if (f.Units==null) return null;
        if (f.SurveyVersion==null || f.SurveyVersion<_lastSurvey || !PackForecast.KnownThreats(f)) return Unknown("partial");
        if (f.SurveyVersion==_lastSurvey) return null;
        _lastSurvey=f.SurveyVersion.Value;
        if (f.Threats!=first.Threats) return Unknown("groupChanged");
        long ms=(f.At-f.SurveyAgeMs!.Value)-(first.At-first.SurveyAgeMs!.Value);
        if (ms<=0 || ms>3500) return Unknown("timing");
        int damaged=0;
        double lost=0;
        foreach (var u in first.Units!.Where(u=>u.Threat))
        {
            var next=f.Units.FirstOrDefault(n=>n.Token==u.Token && n.Threat);
            if (next==null || u.Entry!=next.Entry || u.Level!=next.Level || u.Rank!=next.Rank ||
                u.ThreatSide!=next.ThreatSide) return Unknown("groupChanged");
            if (next.Maximum!=u.Maximum || next.Health==null) return Unknown("healthUnknown");
            var diff=u.Health!.Value-next.Health.Value;
            if (100000m*diff>=2m*ms*u.Maximum!.Value) damaged++;
            lost+=100d*Math.Max(0,diff)/u.Maximum.Value;
        }
        if (ms<1000 || f.SurveyAgeMs>750 || f.SurveyVersion<=first.Publication) return null;
        return new(owner,first,damaged>=2?"multiple":"limited",damaged<2,(int)ms,damaged,lost,
            _mixed?null:_spell);
    }
}
