using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wow.Core.Hunting;

internal sealed record ReturnOption(double Distance,int Side,int Support=0,double? Risk=null)
{
    internal bool Valid=>((Distance is >0 and <100000 && Side is -1 or 1) || (Side==0 && Distance==0)) && Support>=0 &&
        (Support<20 ? Risk==null : Risk is >=0 and <=1);
    internal ReturnOption Score(string key,HuntLossModel? model)
    {
        var b=model?.Buckets.GetValueOrDefault(key);
        return this with {Support=b?.Samples??0,Risk=b?.Samples>=20?b.Probability:null};
    }
}

internal readonly record struct ReturnBlocker(int X,int Y,int Z,int Priority,int RadiusTenths)
{
    internal string Cell=>FormattableString.Invariant($"{X},{Y},{Z},{Priority},{RadiusTenths}");
}

// Keep duplicate cells: two units occupying one grid cell are still two hazards.
internal sealed record ReturnCluster(ReturnBlocker[] Members)
{
    internal static ReturnBlocker[] Ordered(IEnumerable<ReturnBlocker> points)=>points
        .OrderBy(p=>p.X).ThenBy(p=>p.Y).ThenBy(p=>p.Z).ThenBy(p=>p.Priority).ThenBy(p=>p.RadiusTenths).ToArray();
    internal string Layout=>string.Join(";",Members.Select(p=>p.Cell));
    internal bool Valid(int count,int x,int y,int z)=>Members is {Length:>=2 and <=24} && Members.Length==count &&
        Members[0].X==x && Members[0].Y==y && Members[0].Z==z &&
        Members.All(p=>p.Priority is 1 or 2 && p.RadiusTenths is >=1 and <=5000) &&
        Members.SequenceEqual(Ordered(Members));
    public bool Equals(ReturnCluster? other)=>other!=null && Members.AsSpan().SequenceEqual(other.Members);
    public override int GetHashCode()
    {
        var hash=new HashCode();
        if (Members!=null) foreach (var member in Members) hash.Add(member);
        return hash.ToHashCode();
    }
}

internal sealed record ReturnChoice(int X,int Y,int Z,ReturnOption Standard,ReturnOption Alternative,
    bool Trial,bool Applied,double Probability)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ReturnCluster? Cluster { get; init; }
    internal bool WaitComparison=>Alternative.Side==0;
    internal ReturnOption Selected=>Applied?Alternative:Standard;
    internal bool Suggested=>Standard.Risk is double a && Alternative.Risk is double b && a-b>=.15;
    internal string Scene=>(WaitComparison?"hold2/":"")+(Cluster==null?"":"group/"+Cluster.Layout+"/")+FormattableString.Invariant($"{X},{Y},{Z}/{Standard.Side}/{(int)(Standard.Distance/10)}/{(int)(Alternative.Distance/10)}");
    internal string Key(uint map,ReturnForecast forecast,double original,ReturnOption option)=>
        FormattableString.Invariant($"pair/{map}/{forecast.Route}/{(int)(original/10)}/{Scene}/{option.Side}");
    internal ReturnChoice Score(uint map,ReturnForecast forecast,double original,HuntLossModel? model) =>
        this with {Standard=Standard.Score(Key(map,forecast,original,Standard),model),
            Alternative=Alternative.Score(Key(map,forecast,original,Alternative),model)};
    internal static bool Assigned(Guid trip)=>(trip.ToByteArray()[0]&1)!=0;
    internal bool Valid(HuntTrainingFrame f,HuntReturnDecision p) =>
        p is {Step:1,Exposed:0,Forecasts:0,Forecast:{} prediction} &&
        (Cluster==null ? p.Active==1 : Cluster.Valid(p.Active,X,Y,Z)) &&
        Standard is {Valid:true,Side:not 0} && Alternative is {Valid:true} && Standard.Side!=Alternative.Side &&
        p.Reason==(WaitComparison && Applied?"hold":"detour") && (!WaitComparison || Standard.Distance>=p.Original+10) &&
        Alternative.Distance<=Math.Min(Standard.Distance+20,Standard.Distance*1.15) &&
        p.Distance==Selected.Distance && prediction.Support==Selected.Support && prediction.Risk==Selected.Risk &&
        f.Policy is {HuntMode:"Free"} policy && policy.CompareReturnWait==WaitComparison && (policy.ReturnModel!=null || Standard.Support==0 && Alternative.Support==0) &&
        Trial==policy.ReturnTrial && (Trial ? Probability==.5 && Applied==Assigned(p.Trip) :
            Probability==1 && policy.ReturnModel!=null && Applied==(policy.ApplyReturn && Suggested));
}

// Quantized endpoints separate journeys without persisting unit identities.
internal sealed record ReturnForecast(int StartX,int StartY,int StartZ,int EndX,int EndY,int EndZ,
    long PlannedAt,long BeforeMs,int Support=0,double? Risk=null)
{
    internal const string Family="hunt-return-v1";
    internal string Route=>FormattableString.Invariant($"{StartX},{StartY},{StartZ}/{EndX},{EndY},{EndZ}");
    internal string Key(uint map,HuntReturnDecision decision) =>
        decision.Choice is { } pair ? pair.Key(map,this,decision.Original!.Value,pair.Selected) :
        FormattableString.Invariant($"{map}/{Route}/{decision.Reason}/{Math.Min(3,decision.Active)}/{(int)(decision.Original!.Value/50)}/{Math.Clamp((int)(((decision.Distance??decision.Original.Value)-decision.Original.Value)/10),0,5)}");
    internal ReturnForecast Score(uint map,HuntReturnDecision decision,HuntLossModel? model)
    {
        var bucket=model?.Buckets.GetValueOrDefault(Key(map,decision));
        return this with {Support=bucket?.Samples??0,Risk=bucket?.Samples>=20?bucket.Probability:null};
    }
    internal bool Valid(HuntTrainingFrame frame,HuntReturnDecision plan) =>
        plan.Step==1 && plan.Original is >0 and <100000 && plan.Distance is null or <100000 &&
        BeforeMs>=0 && PlannedAt>0 && PlannedAt<=frame.At && Support>=0 && (Support==0 || frame.Policy?.ReturnModel!=null) &&
        (Support<20 ? Risk==null : Risk is >=0 and <=1);
}

internal sealed record HuntReturnResult(Guid Trip,long ElapsedMs,int Plans,int Waits,int Detours,int Crossings,bool Taxi)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Held {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? HoldMs {get;init;}
    internal bool Valid => Trip!=Guid.Empty && ElapsedMs>=0 && Plans>0 && Waits is 0 or 1 &&
        (Held ? HoldMs is >=0 && HoldMs<=ElapsedMs : HoldMs==null) && Detours>=0 && Crossings>=0 && (long)Waits+Detours+Crossings+(Held?1:0)<=Plans;
}

internal sealed record HuntReturnDecision(Guid Trip,int Step,string Reason,int Active,int Exposed,int Forecasts,
    double? Distance,double? Original)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ReturnForecast? Forecast {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ReturnChoice? Choice {get;init;}
    internal bool Valid => Trip!=Guid.Empty && Step>0 && Active>=0 && Exposed>=0 && Exposed<=Active &&
        Forecasts>=0 && Original is >=0 and <double.PositiveInfinity &&
        (Reason=="wait" ? Distance==null && Exposed>0 : Distance is >=0 and <double.PositiveInfinity &&
        (Reason=="unavoidable" ? Exposed>0 : Exposed==0 && (Reason is "clear" or "detour" or "forecast" ||
            Reason=="hold" && Step==1 && Distance==0 && Choice is {Applied:true,Alternative.Side:0})));
}

// Wire contract shared with the offline trainer. No account, player or game object IDs.
internal sealed record HuntUnit(int Token, uint Entry, int? Level, int? Rank, bool Aggressive,
    bool Threat, float? X, float? Y, float? Z)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Tapped {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool Carried {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool InheritedFaction {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool InheritedTarget {get;init;}
    internal bool ConfirmedThreat => Threat && !Carried && !InheritedTarget;
    // Estimated from three distinct surveys. Null means no reliable heading.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? VelocityX { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? VelocityY { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThreatSide { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PetAttacking { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Health { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Maximum { get; init; }
}
internal sealed record HuntRules(decimal DangerRadius, int DangerLevelDifference, decimal GroupDistance,
    decimal GroupRadius, decimal LowAggressorRadius);

internal sealed record EscapeTrial(Guid Id,bool Applied,double TargetPercent)
{
    internal bool Valid(PatrolDecision decision)=>Id!=Guid.Empty && Applied==CycleDecision.Switch(Id) &&
        TargetPercent is >30 and <=100 && decision is
        {
            Decision:"continue",Health:>=45 and <65,RouteLoss:{Support:>=40,Risk:>=.75},
            EscapePreview:{Complete:true,ClearSeparation:>0,Pursuers:1}
        };
}

internal sealed record PatrolDecision(long World,long Survey,long At,uint Map,int Enemy,double Health,
    int Approaching,bool Covered,bool EscapeEnabled,string Decision,int? Planned,int? Viable,int? SafeRoutes)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public RetreatPlan? EscapePreview {get;init;}
    internal const string RouteLossFamily="hunt-route-loss-v1";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ApproachScore? RouteLoss {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public EscapeTrial? Trial {get;init;}

    internal string RouteKey(byte role)
    {
        var plan=EscapePreview!;
        return FormattableString.Invariant($"{role}/{Health<60}/{Math.Min(2,Approaching)}/{Math.Min(3,plan.Pursuers)}/{plan.ClearSeparation switch {1=>0,<=3=>1,_=>2}}/{SafeRoutes>0}");
    }

    internal ApproachScore ScoreRoute(byte role,HuntLossModel model)
    {
        var bucket=model.Buckets.GetValueOrDefault(RouteKey(role));
        return new(bucket?.Samples??0,HuntLossModel.Supported(RouteLossFamily,bucket)?bucket!.Probability:null);
    }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? PreviewMs {get;init;}
    internal bool Valid(HuntTrainingFrame f) =>
        (Trial==null || f.Policy?.RouteTrial==true && Trial.Valid(this) &&
            (f.Retreat?.RouteTrialId==null || Trial.Applied && f.Retreat.RouteTrialId==Trial.Id)) &&
        (f.Policy?.RouteLossModel!=null && EscapePreview is {Complete:true,ClearSeparation:>0}
            ? RouteLoss is {Support:>=0} score && (score.Support<20?score.Risk==null:score.Risk is >=0 and <=1)
            : RouteLoss==null) &&
        (PreviewMs==null ? EscapePreview==null : PreviewMs>=0 && EscapeEnabled &&
            (EscapePreview==null || PreviewMs<=50 && EscapePreview.World==World && EscapePreview.Survey==Survey &&
                EscapePreview.Valid(f.Publication))) &&
        World>0 && Survey>World && Survey<f.Publication && At>0 && f.At-At is >=0 and <=6000 &&
        Map==f.Map && Enemy>0 && Health is >0 and <=100 && Approaching is >0 and <=24 &&
        f.Policy is {Reposition:true} policy && EscapeEnabled==policy.Escape &&
        (Decision switch
        {
            "continue"=>!Covered && Planned==null && Viable==null && SafeRoutes==null,
            "pending"=>Covered && Planned==null && Viable==null && SafeRoutes==null,
            "blocked" or "route"=>Covered && Planned is >=0 && Viable is >=0 && Viable<=Planned &&
                SafeRoutes is >=0 && SafeRoutes<=Viable && (Decision=="route")== (Viable>0),
            _=>false
        });
}

internal sealed record ExitOption(float X, float Y, float Z, double Length, int Along, int AtExit, double Cost)
{
    public int Turns { get; init; }
    public bool Patrol { get; init; }
    public double? PredictedFailure { get; init; }
}
internal sealed record ExitDecision(Guid Id, bool InCombat, int Planned, int Viable, ExitOption[] Options,
    string Result, string? Reason)
{
    public int Selected { get; init; }
    public int Suggested { get; init; }
    public string? Model { get; init; }
}

internal sealed record PetVitals(int Alive, int Dead, double? LowestPercent);
internal sealed record CombatSupport(PetVitals? Pets, int Skills, int? CareMs, int Ready, int Cooling,
    int Global, int Unavailable)
{
    [JsonIgnore] internal int Unknown => Skills - Ready - Cooling - Global - Unavailable;
    internal bool Valid(bool activePet) =>
        (Pets == null || Pets.Alive >= 0 && Pets.Dead >= 0 && (long)Pets.Alive+Pets.Dead <= 64 &&
            activePet == (Pets.Alive > 0) && (Pets.Alive > 0 ? Pets.LowestPercent is > 0 and <= 100 : Pets.LowestPercent == null)) &&
        Skills >= 0 && Ready >= 0 && Cooling >= 0 && Global >= 0 && Unavailable >= 0 &&
        (long)Ready+Cooling+Global+Unavailable <= Skills &&
        (CareMs == null ? Skills == Unknown : CareMs is >= 0 and <= 1000 && Skills > 0);
}

internal sealed record CombatPressure(int OnPlayer, int OnPet, int Elites, int HighLevel, int SurveyMs,
    int? IntervalMs, double? HealthLossPerSecond, double? TargetLossPerSecond,
    string? Model = null, double? Risk = null, int Support = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CombatSupport? Resources { get; init; }
    internal bool Valid(int? threats) =>
        OnPlayer >= 0 && OnPet >= 0 && threats is > 0 && (long)OnPlayer + OnPet == threats &&
        Elites >= 0 && Elites <= threats && HighLevel >= 0 && HighLevel <= threats && SurveyMs is >= 0 and <= 1500 &&
        (IntervalMs == null ? HealthLossPerSecond == null && TargetLossPerSecond == null :
            IntervalMs is >= 1000 and <= 3500 && HealthLossPerSecond is >= 0 and <= 100 &&
            TargetLossPerSecond is null or >= 0 and <= 100) &&
        (Model == null ? Support == 0 && Risk == null : Model.Length == 16 && Model.All(char.IsAsciiHexDigit) &&
            Support >= 0 && (Support == 0 ? Risk == null : Risk is >= 0 and <= 1));
}

internal sealed record TargetOption(int? LevelGap, bool Elite, bool Aggressive, int Nearby, int Dangerous,
    int Along, double Distance, double Walk, bool Direct, double? Risk = null);
internal sealed record CycleDecision(Guid Id,int Suggested,bool Trial,bool Applied,long Survey,uint Map)
{
    internal static bool Switch(Guid id)=>(id.ToByteArray()[0]&1)==1;
    internal bool Valid(HuntTrainingFrame frame) => Id!=Guid.Empty && Survey>0 && Survey<frame.Publication &&
        frame.Map==Map && frame.Policy is {HuntMode:"Free",CycleModel:not null} policy && Trial==policy.CycleTrial &&
        Applied==(Trial && Switch(Id)) && frame.Choice is {Approach:{Suggested:null} approach} pick &&
        frame.CycleScores is { } scores && Suggested>0 &&
        Suggested==CycleForecast.Recommend(pick,scores,approach.Scores) &&
        pick.Selected==(Applied?Suggested:0);
}

internal static class CycleForecast
{
    internal const string Family="hunt-cycle-v1";
    internal const int BudgetMs=30000;
    internal static string Key(HuntTrainingFrame frame,TargetOption o)=>Key(frame.ClassId,frame.Map,frame.Choice!,o);
    private static string Key(byte role,uint map,TargetChoice pick,TargetOption o) =>
        FormattableString.Invariant($"{role}/{map}/{pick.Health<.6*pick.Maximum}/{o.Elite}/{o.Aggressive}/{o.LevelGap switch {null=>-1,>=3=>2,>0=>1,_=>0}}/{Math.Min(3,Math.Floor(o.Walk/10))}/{o.Direct}/{o.Nearby>0}/{o.Dangerous>0}/{o.Along>0}");

    internal static ApproachScore[] Score(HuntTrainingFrame f,HuntLossModel model) =>
        Score(f.ClassId,f.Map,f.Choice!,model);
    internal static int Recommend(TargetChoice pick,ApproachScore[] scores,ApproachScore[]? approach)
    {
        if (pick.Approach?.Suggested!=null || scores.Length!=pick.Options.Length ||
            approach!=null && approach.Length!=scores.Length) return 0;
        var index=ApproachTrace.Recommend(pick,scores);
        if (index==0 || pick.Options[0].LevelGap!=pick.Options[index].LevelGap ||
            pick.Options[0].Dangerous!=0 || pick.Options[0].Along!=0 ||
            approach!=null && !(approach[0].Risk is double a && approach[index].Risk is double b && b<=a))
            return 0;
        return index;
    }
    internal static ApproachScore[] Score(byte role,uint map,TargetChoice pick,HuntLossModel model)=>
        pick.Options.Select(o=>
        {
            var b=model.Buckets.GetValueOrDefault(Key(role,map,pick,o));
            return new ApproachScore(b?.Samples??0,HuntLossModel.Supported(Family,b)?b!.Probability:null);
        }).ToArray();
}

internal sealed record ApproachScore(int Support,double? Risk);
internal sealed record HuntAreaSite(int Index,uint Map,double X,double Y,double Z,double Radius)
{
    internal bool Valid(int count)=>Index>=0 && Index<count && Radius is >=1 and <=500 &&
        double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
}

internal sealed record AreaForecast(HuntAreaSite Destination,int Support,double? Risk)
{
    internal const string Family="hunt-area-v1",Payoff="hunt-area-v2";
    internal const int FirstKillBudgetMs=30000;
    internal static string PredictionKey(byte role,HuntAreaSite from,HuntAreaSite to,string model,HuntSearch? search)
    {
        var key=Key(role,from,to);
        if (model==Family) return key;
        if (model!=Payoff || search is not {Complete:true}) throw new InvalidDataException("Expected a complete departure survey");
        return key+"/"+search.Kind;
    }
    internal static string Key(byte role,HuntAreaSite from,HuntAreaSite to)
    {
        // No coordinates from the later recording frame or the arrival survey.
        var x=from.X-to.X;
        var y=from.Y-to.Y;
        int distance=(x*x+y*y) switch { <2500=>0, <22500=>1, _=>2 };
        return FormattableString.Invariant($"{role}/{to.Map}/{Math.Floor(to.X/64)}/{Math.Floor(to.Y/64)}/{Math.Floor(to.Z/32)}/{to.Radius switch {<20=>0,<50=>1,_=>2}}/{distance}");
    }
    internal static AreaForecast Score(byte role,HuntAreaSite from,HuntAreaSite to,HuntLossModel model,HuntSearch? search=null)
    {
        var bucket=model.Buckets.GetValueOrDefault(PredictionKey(role,from,to,model.Model,search));
        return new(to,bucket?.Samples??0,HuntLossModel.Supported(model.Model,bucket)?bucket!.Probability:null);
    }
    internal bool Valid(HuntAreaSearch area)=>Destination!=null && Destination.Valid(area.Count) &&
        Destination.Map==area.Current.Map && Destination.Index!=area.Current.Index && Support>=0 &&
        (Support<20 ? Risk==null : Risk is >=0 and <=1);
}

internal sealed record AreaRouteCheck(string Result,double? Original,double? Alternative,long ElapsedMs)
{
    internal const int BudgetMs=250;
    internal bool Valid(AreaTrial? trial)
    {
        if (ElapsedMs<0 || Original is not (null or >0 and <=10000) ||
            Alternative is not (null or >0 and <=10000)) return false;
        if (trial!=null)
            return Result=="paired" && ElapsedMs<=BudgetMs && Alternative<=Original &&
                Original>=trial.OriginalYards-3 && Alternative>=trial.AlternativeYards-3;
        return Result switch
        {
            "originalUnavailable"=>Original==null && Alternative==null,
            "alternativeUnavailable"=>Original!=null && Alternative==null,
            "longer"=>Alternative>Original,
            "timeout" or "changed"=>true,
            _=>false
        };
    }
}

internal sealed record AreaTrial(Guid Id,bool Applied,double HealthPercent,double OriginalYards,double AlternativeYards)
{
    internal static bool Eligible(HuntAreaSearch area,double hp,double original,double other)=>
        hp is >=75 and <=100 && original is >=5 and <=200 && other>=5 && other<=original &&
        area.Forecast is {Support:>=40,Risk:>=.5} baseline &&
        area.Alternative is {Support:>=40,Risk:<=.35} candidate && baseline.Risk-candidate.Risk>=.2;

    internal bool Valid(HuntTrainingFrame f,HuntAreaSearch area)=>Id!=Guid.Empty &&
        f.Policy is {AreaTrial:true} && f.Search is {Complete:true,Eligible:0} &&
        Applied==CycleDecision.Switch(Id) && Eligible(area,HealthPercent,OriginalYards,AlternativeYards);
}

internal sealed record HuntAreaSearch(int Count,HuntAreaSite Current,HuntAreaSite? Next)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public AreaForecast? Forecast {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public AreaForecast? Alternative {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public AreaTrial? Trial {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public AreaRouteCheck? Routes {get;init;}
    internal HuntAreaSite? Selected=>Trial?.Applied==true?Alternative!.Destination:Next;
    internal AreaForecast? SelectedForecast=>Trial?.Applied==true?Alternative:Forecast;
    internal bool ValidScores(HuntTrainingFrame f,bool complete)=>
        (complete && Next?.Map==f.Map && f.Policy?.AreaModel!=null)
            ? Forecast!=null && Forecast.Destination==Next && Forecast.Valid(this) &&
                (Alternative==null || Alternative.Valid(this) && Alternative.Destination.Index!=Next.Index) &&
                (Trial==null || Trial.Valid(f,this)) &&
                (Routes==null ? Trial==null || !f.Policy.CheckAreaRoutes :
                    f.Policy.CheckAreaRoutes && Alternative!=null && Routes.Valid(Trial))
            : Forecast==null && Alternative==null && Trial==null && Routes==null;
    internal bool Valid(uint map)=>Count>1 && Current!=null && Current.Map==map && Current.Valid(Count) &&
        (Next==null || Next.Valid(Count) && Next.Index==(Current.Index+1)%Count);
}

internal sealed record HuntSearch(long Survey,long Started,bool Complete,int Nearby,int Eligible,int Avoided)
{
    [JsonIgnore] internal string Kind=>!Complete?"partial":Eligible>0?"available":Nearby==0?"empty":
        Avoided==0?"other":Avoided==Nearby?"avoidance":"mixed";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public HuntAreaSearch? Area {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SurveyIssue { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Selection { get; init; }
    internal bool Valid(HuntTrainingFrame f)=>(Area==null ? f.Policy is {HuntMode:"Free"} :
        f.Policy is {HuntMode:"Path"} && Area.Valid(f.Map) && Area.ValidScores(f,Complete)) && Survey>0 && Survey<f.Publication &&
        Started>0 && f.At-Started is >=0 and <=1500 && Nearby>=0 && Eligible>=0 && Eligible<=Nearby &&
        Avoided>=0 && Avoided<=Nearby && (Avoided==0 || Complete && Eligible==0) &&
        (SurveyIssue == null || !Complete && SurveyIssue is ("partial" or "contacts" or "both")) &&
        (Selection == null || Complete && Eligible > 1 && Area == null && Selection is
            ("retained" or "inactive" or "unreachable" or "priority" or "clearance" or "single" or "multiple" or "unscored"));
}
internal sealed record FilteredTarget(int Token,string Reason,double Distance);
internal sealed record ApproachTrace(int[] Tokens,double Range)
{
    internal const string Family="hunt-approach-v1";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public FilteredTarget[]? Filtered {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ApproachScore[]? Scores {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? Suggested {get;init;}

    internal static int Recommend(TargetChoice pick,ApproachScore[] scores)
    {
        if (pick.Suggested!=0 || pick.Respawn!=null || pick.Places is not {Suggested:0,Applied:false} places ||
            places.Options.Length!=pick.Options.Length || pick.Health<pick.Maximum*.6 ||
            scores[0] is not {Support:>=40,Risk:double original} || original<.35) return 0;
        var first=pick.Options[0];
        int best=0;
        for(int i=1;i<scores.Length;i++)
        {
            var next=pick.Options[i];
            if (scores[i] is not {Support:>=40,Risk:double risk} || risk>.20 || risk+.15>original ||
                first.Elite || next.Elite || next.LevelGap==null || first.LevelGap==null || next.LevelGap>first.LevelGap ||
                next.Direct!=first.Direct || next.Aggressive!=first.Aggressive || next.Nearby>first.Nearby ||
                next.Dangerous!=0 || next.Along!=0 || next.Distance>first.Distance+1.4 || next.Walk>first.Walk+1.4 ||
                places.Options[i].Count!=0 ||
                pick.Model!=null && !(first.Risk is double a && next.Risk is double b && b<=a) ||
                places.Model!=null && !(places.Options[0].Risk is double p && places.Options[i].Risk is double q && q<=p))
                continue;
            if (risk<scores[best].Risk) best=i;
        }
        return best;
    }
    internal double Extra(TargetOption option)=>Math.Max(0,option.Walk-Math.Max(0,option.Distance-Range));
    internal string Key(byte role,TargetOption o)=>FormattableString.Invariant(
        $"{role}/{o.Direct}/{o.Aggressive}/{Math.Min(3,(int)(o.Walk/10))}/{Math.Min(2,(int)(Extra(o)/5))}/{o.Dangerous>0}/{o.Along>0}/{o.Nearby>0}");
    internal ApproachScore[] Score(byte role,TargetChoice pick,HuntLossModel model)=>pick.Options.Select(o=>
    {
        var b=model.Buckets.GetValueOrDefault(Key(role,o));
        return new ApproachScore(b?.Samples??0,b?.Samples>=20?b.Probability:null);
    }).ToArray();
    internal bool Valid(TargetChoice choice,HuntPolicy? policy)=>Tokens is {Length:>=1 and <=3} &&
        (policy?.ApproachModel==null ? Scores==null : Scores!=null && Scores.Length==Tokens.Length &&
            Scores.All(s=>s!=null && s.Support>=0 && (s.Support<20?s.Risk==null:s.Risk is >=0 and <=1))) &&
        (Suggested==null || policy is {HuntMode:"Free",ApproachModel:not null} && Scores!=null &&
            Scores.Length==choice.Options.Length && Suggested>0 && Suggested==Recommend(choice,Scores) &&
            choice.Selected==(policy.ApplyApproach?Suggested:0)) &&
        Range is >0 and <100000 && Tokens.Length==choice.Options.Length && Tokens.All(t=>t>0) &&
        Tokens.Distinct().Count()==Tokens.Length && Tokens[choice.Selected]==choice.Token &&
        (Filtered==null || Filtered.Length is >=1 and <=3 &&
            Filtered.All(x=>x is {Token:>0,Distance:>=0 and <100000,Reason:"elite" or "group" or "level" or "zone"} &&
                !Tokens.Contains(x.Token)) && Filtered.DistinctBy(x=>x.Token).Count()==Filtered.Length);
}
internal sealed record TargetChoice(TargetOption[] Options, int Suggested, int Selected, string? Model,
    long Health, long Maximum, int Kills, long Started, int Token = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClearanceChoice? Clearance {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public CycleDecision? Cycle {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ApproachTrace? Approach { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RespawnGuard? Respawn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlaceDecision? Places { get; init; }
}

internal sealed record TrailOption(int Samples,int Covered,bool Cleared,int? AgeMs,double Length,
    int Support=0,double? Risk=null)
{
    internal bool Valid => Samples is >=2 and <=24 && Covered>=0 && Covered<=Samples &&
        (Covered==0 ? AgeMs==null && !Cleared : AgeMs is >=0 and <=45000) && (!Cleared || Covered*2>=Samples) &&
        Length is >=4 and <=45 && Support>=0 && (Support<20 ? Risk==null : Risk is >=0 and <=1);
    internal int Band => Cleared ? 2 : Covered*2>=Samples ? 1 : 0;
}

internal sealed record TrailDecision(TrailOption Original,TrailOption? Alternative,string? Model,bool Switched)
{
    internal const string Family="hunt-trail-v1";
    internal TrailOption Selected => Switched ? Alternative! : Original;
    internal static string Key(byte role,double hp,int enemies,TrailOption path) =>
        FormattableString.Invariant($"{role}/{HuntLossModel.RetreatKey(hp,enemies)}/{path.Band}/{path.Length<13}");
    internal bool Valid(HuntPolicy? policy) => policy is {Escape:true,HuntMode:"Free"} && Model==policy.TrailModel &&
        Original is {Valid:true} && (Alternative==null || Alternative.Valid && Alternative.Band>Original.Band) &&
        (Model!=null || Original.Support==0 && (Alternative==null || Alternative.Support==0)) &&
        (!Switched || policy.ApplyTrail && Original.Risk is double old && Alternative?.Risk is double next &&
            next<=.30 && next+.10<=old);
}

internal sealed record LegOption(TrailOption Path,double Gain)
{
    internal bool Valid => Path is {Valid:true} && Gain>0 && Gain<=Path.Length+.5;
}
internal sealed record LegDecision(int Number,double Health,int Enemies,double Nearest,
    LegOption Original,LegOption? Alternative,string? Model,bool Switched)
{
    internal const string Family="hunt-leg-v1";
    internal LegOption Selected => Switched ? Alternative! : Original;
    internal string Key(byte role,LegOption option) =>
        FormattableString.Invariant($"{TrailDecision.Key(role,Health,Enemies,option.Path)}/{Nearest<4}/{option.Gain>=16}");
    internal bool Valid(HuntPolicy p,byte role) => role>0 && p is {Escape:true,HuntMode:"Free"} &&
        Model==p.LegModel && Number>=2 && Health is >0 and <=100 && Enemies>0 && Nearest>=0 &&
        Original is {Valid:true} && (Alternative==null || Alternative.Valid &&
            Alternative.Gain>=Original.Gain-1.5 && Key(role,Original)!=Key(role,Alternative)) &&
        (Model!=null || Original.Path.Support==0 && (Alternative==null || Alternative.Path.Support==0)) &&
        (!Switched || p.ApplyLeg && Original.Path.Risk is double old && Alternative?.Path.Risk is double next &&
            next<=.30 && next+.10<=old);
}
internal sealed record LegTrace(LegDecision Choice,string Result="moving",int Ms=0,
    int? Remaining=null,double? ActualGain=null,double? Drop=null)
{
    internal bool? Failure => Result switch
    {
        "moving" or "unknown"=>null, "safe" or "separated"=>false, _=>true
    };
    internal bool Valid(HuntPolicy p,HuntTrainingFrame frame) => Choice!=null &&
        Choice.Valid(p,frame.ClassId) && Choice.Number<=frame.Retreat!.Legs &&
        Choice.Enemies<=frame.Retreat.Distinct && (Remaining==null || Remaining<=frame.Retreat.Distinct) &&
        (Drop==null || Drop<=Choice.Health) && Ms is >=0 and <=7000 &&
        Result switch
        {
            "moving" or "unknown" or "blocked" or "died"=>Remaining==null && ActualGain==null && Drop==null &&
                (Result!="moving" || Ms==0 && frame.Retreat.Result=="running"),
            "safe"=>frame.Retreat.Result=="safe" && Remaining==0 && ActualGain==null && Drop is >=0 and <10,
            "added"=>frame.Retreat.Distinct>Choice.Enemies && Remaining>0 && ActualGain==null && Drop is >=0 and <=100,
            "damaged"=>Remaining>=0 && ActualGain==null && Drop is >=10 and <=100,
            "held" or "separated"=>Remaining>0 && Remaining<=Choice.Enemies && ActualGain is >=-100 and <=100 &&
                Drop is >=0 and <10 && (Result=="separated")== (Remaining<Choice.Enemies || ActualGain>=2),
            _=>false
        };
}

internal sealed record RetreatClearance(long FirstWorld,long FirstSurvey,long LastWorld,long LastSurvey,int QuietMs,int Pets)
{
    internal bool Valid(long recorded,int duration)=>FirstWorld>0 && FirstSurvey>FirstWorld &&
        LastWorld>FirstSurvey && LastSurvey>LastWorld && recorded>LastSurvey &&
        QuietMs is >=700 and <=3000 && QuietMs<=duration && Pets is >=0 and <=64;
}
internal sealed record RetreatPotion(bool Sent,double Before,double? Rise)
{
    internal bool Valid => Before is >0 and <=100 && (Rise==null || Sent && Rise>0 && Before+Rise<=100.000001);
}

internal sealed record PursuitStats(int OnPet,int Redirected,int CutOff,int DamageStops,int RiskStops)
{
    internal bool Valid(int distinct) => OnPet>=0 && OnPet<=distinct && Redirected>=0 && Redirected<=OnPet &&
        CutOff>=0 && CutOff<=distinct && DamageStops>=0 && RiskStops>=0;
}

internal sealed record RetreatPlan(long World,long Survey,int Planned,int Viable,int ZeroRisk,
    int ClearSeparation,int? MinimumRisk,int Pursuers,int Located,bool Complete)
{
    internal string Availability=>!Complete?"partial":Viable==0?"blocked":
        ClearSeparation>0?"clear":ZeroRisk>0?"exposed":"risk";
    internal bool Valid(long publication) =>
        World>0 && Survey>World && Survey<publication && Planned is >=0 and <=16 &&
        Viable>=0 && Viable<=Planned && ZeroRisk>=0 && ZeroRisk<=Viable &&
        ClearSeparation>=0 && ClearSeparation<=ZeroRisk && Pursuers>=0 &&
        Located>=0 && Located<=Pursuers && (!Complete || Located==Pursuers) &&
        (Viable==0 ? MinimumRisk==null : MinimumRisk>=0 && (MinimumRisk==0)==(ZeroRisk>0));
}

internal sealed record FightEstimate(string Action,double? Survival,double? Kill,double Escape,int Battles,int Enemies)
{
    internal bool Valid => Action is "fight" or "finish" or "leave" && Escape is >0 and <=46 &&
        (Battles==0 || Battles>=20) && Enemies>0 &&
        (Survival is >=0 and <=600 && Kill is >=0 and <=600 ||
            Action=="leave" && Battles==0 && Survival==null && Kill==null);
}

// Risk includes a soft buffer around hazards. Heading is relative to the old course.
internal sealed record FlightTurn(int Ms,int Enemies,int Degrees,int Before,int After,float OldX,float OldY,
    float NewX,float NewY,int Support,double? Failure)
{
    internal bool Valid => Ms>=0 && Enemies>0 && Degrees is -60 or -45 or -30 or -15 or 15 or 30 or 45 or 60 &&
        Before>After && After>=0 && float.IsFinite(OldX) && float.IsFinite(OldY) &&
        float.IsFinite(NewX) && float.IsFinite(NewY) && (OldX!=NewX || OldY!=NewY) &&
        (Support==0 ? Failure==null : Support>=20 && Failure is >=0 and <=1);
    internal static string Key(byte role,int enemies,int degrees,int risk) =>
        FormattableString.Invariant($"{role}/{Math.Min(4,enemies)}/{Math.Abs(degrees)>30}/{risk>=10}");
}

internal sealed record RetreatEvent(Guid Id, string Result, int Legs, int Initial, int Pursuers, int Distinct,
    int Blocked, int DurationMs, double StartHealth, double MinimumHealth, bool PetCombat,
    float? GoalX, float? GoalY, int RouteRisk)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlightTurn[]? Turns {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FightEstimate? Decision {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FirstMotionMs {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxPauseMs {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RetreatPlan? FirstPlan {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RouteTrialId {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RetreatPotion? Potion {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PursuitStats? Pursuit {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RetreatClearance? Clearance {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public RetreatEstimate? Estimate {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public SafePace? SafeTime {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public CombatPressure? TimeTrigger {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? TimePet {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public LegTrace? Leg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrailDecision? Trail { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PressureTrigger { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PredictedFailure { get; init; }
}

internal sealed record HuntOrigin(Guid Installation, Guid Role, string Client)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SequenceSha256 {get;init;}
}
internal sealed record HuntSequenceChoice(uint Baseline,uint Suggested,uint Selected,bool StateChanged,
    int Support,int Local,int Depth)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool AdjacentDraw {get;init;}
    internal bool Valid => (!AdjacentDraw || Baseline==1757 && Selected is 1757 or 6760) &&
        Baseline>0 && Suggested>0 && Selected>0 && Local>=0 && Local<=Support &&
        Depth is >=0 and <=3 && (Support>0 || Depth==0);
}
internal sealed record HuntSkill(Guid Battle, int Step, int Token, uint Spell, string Purpose,
    string Feedback, bool? Acknowledged, int Retries, int UnacknowledgedRetries, int OffsetMs,
    int? FeedbackMs, double? Distance, double? TargetLossPercent, double? PlayerLossPercent,
    bool Intervened, bool Mixed, bool? Proactive = null)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public HuntSequenceChoice? Sequence {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SkillMode { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SelectionSource { get; init; }
    internal bool Valid() => (Sequence==null || Step>0 && Sequence.Valid) &&
        SkillMode is null or "Enhanced" or "Automatic" or "Manual" &&
        SelectionSource is null or "configured" or "discovered" &&
        !(SkillMode=="Manual" && SelectionSource=="discovered") &&
        Battle!=Guid.Empty && Step is >=0 and <128 && Token>0 && Spell>0 &&
        Purpose is "opening" or "openingThrow" or "gapThrow" or "finishingThrow" or "builder" or
            "finisher" or "melee" or "priority" or "unknown" &&
        Feedback is "confirmed" or "no_effect" or "interrupted" or "stale_feedback" or "kill_pending" or "unresolved" &&
        (Purpose is not ("openingThrow" or "gapThrow" or "finishingThrow") || Spell==2764) &&
        Retries>=0 && UnacknowledgedRetries>=0 && UnacknowledgedRetries<=Retries && OffsetMs>=0 &&
        FeedbackMs is null or >=0 && Distance is null or >=0 and <=10000 &&
        TargetLossPercent is null or >=-100 and <=100 && PlayerLossPercent is null or >=-100 and <=100 &&
        (Feedback is "confirmed" or "no_effect" or "interrupted" ?
            FeedbackMs.HasValue : FeedbackMs==null && TargetLossPercent==null && PlayerLossPercent==null);
}
internal sealed record PullWait(Guid Id, Guid Battle, string Model, double Risk, double StartDistance,
    double Distance, int DurationMs, string Result, uint Entry, string? Predictor=null,
    double? PredictedFailure=null,int Support=0);
internal sealed record PullShift(Guid Id,Guid Battle,uint Entry,double FromMargin,double ToMargin,
    double Length,float X,float Y,float Z,int Viable,double? WaitRisk,string Result,int DurationMs,
    string? Predictor=null,int Support=0,double? PredictedFailure=null);

internal sealed record HuntPolicy(string HuntMode, string? Target, string? Exit, string? Pressure, string? Retreat,
    bool ApplyTarget, bool ApplyExit, bool ApplyPressure, bool Escape, bool Reposition, bool Supplement, string? Shadow)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WaitForPull { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MoveForPull { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShiftPredictor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CapacityModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinishModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClearanceTrial {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CycleTrial {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool AreaTrial {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool CheckAreaRoutes {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ClearanceModel {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? RouteLossModel {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool RouteTrial {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? PatrolModel {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? AreaModel {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool AreaPayoff {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? CycleModel {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ApproachModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SwitchRiskModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplySwitchRisk { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SwitchTrial { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyApproach {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplySafeTime {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConfirmRetreat {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReturnModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReturnTrial { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CompareReturnWait { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyReturn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RespawnModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyRespawn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlaceModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyPlace { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyLeg { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TrailModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyTrail { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyShift { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PullPredictor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyPull { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApplyPack { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChainPull { get; init; }
    internal bool Valid(HuntTrainingFrame f) =>
        (!(ReturnTrial || ApplyReturn) || HuntMode=="Free" && f.Mode=="Adaptive" &&
            (!ApplyReturn || !ReturnTrial && ReturnModel!=null)) &&
        (!AreaPayoff || AreaModel!=null && !AreaTrial) &&
        (!CheckAreaRoutes || AreaTrial) &&
        (!AreaTrial || AreaModel!=null && HuntMode=="Path" && f.Mode=="Adaptive") &&
        (!ClearanceTrial || !CycleTrial && ClearanceModel!=null && f.Mode=="Adaptive") &&
        (!CycleTrial || CycleModel!=null && HuntMode=="Free" && f.Mode=="Adaptive") &&
        (!ApplyApproach || ApproachModel!=null && HuntMode=="Free" && f.Mode=="Adaptive") &&
        Revision(ClearanceModel) && (ClearanceModel==null || HuntMode=="Free" && f.Mode is "Adaptive" or "Shadow") &&
        (!RouteTrial || RouteLossModel!=null && f.Mode=="Adaptive" && HuntMode=="Free") &&
        Revision(RouteLossModel) && (RouteLossModel==null || Reposition && Escape && f.Mode is "Adaptive" or "Shadow") &&
        Revision(PatrolModel) && (PatrolModel==null || f.Mode is "Adaptive" or "Shadow") &&
        Revision(AreaModel) && (AreaModel==null || HuntMode=="Path") &&
        (!SwitchTrial || ApplySwitchRisk) &&
        (!ApplySwitchRisk || SwitchRiskModel != null && f.Mode == "Adaptive" && HuntMode == "Free") &&
        Revision(SwitchRiskModel) && (SwitchRiskModel == null || f.Mode is "Adaptive" or "Shadow") &&
        Revision(CycleModel) && Revision(ApproachModel) && Revision(ReturnModel) && Revision(RespawnModel) && (!ApplyRespawn || RespawnModel!=null && HuntMode=="Free" && f.Mode=="Adaptive") &&
        Revision(PlaceModel) && (!ApplyPlace || PlaceModel!=null && HuntMode=="Free" && f.Mode=="Adaptive") &&
        Revision(LegModel) && (!ApplyLeg || Escape && HuntMode=="Free" && LegModel!=null && f.Mode=="Adaptive") &&
        (f.Retreat?.Leg==null || f.Retreat.Leg.Valid(this,f)) &&
        Revision(TrailModel) && (!ApplyTrail || Escape && HuntMode=="Free" && TrailModel!=null && f.Mode=="Adaptive") &&
        (f.Retreat?.Trail==null || f.Retreat.Legs>0 && f.Retreat.Trail.Valid(this)) &&
        (!ApplyPack || f.Mode=="Adaptive" && HuntMode=="Free" && PackModel!=null) &&
        (!ChainPull || WaitForPull && FinishModel!=null && CapacityModel!=null) &&
        Revision(PackModel) && (f.PackRisk==null || f.PackRisk.Model==PackModel) &&
        Revision(FinishModel) && (f.Finish==null || f.Finish.Model==FinishModel) &&
        Revision(CapacityModel) && (f.Capacity==null || f.Capacity.Model==CapacityModel) &&
        Revision(ShiftPredictor) && (!ApplyShift || MoveForPull && ShiftPredictor!=null) &&
        (!MoveForPull || WaitForPull) && Revision(PullPredictor) && (!ApplyPull || PullPredictor!=null && WaitForPull) &&
        (!WaitForPull || f.Mode=="Adaptive" && HuntMode=="Free" && Target!=null) &&
        HuntMode is "Free" or "Stationary" or "Path" &&
        (f.Mode == "Adaptive" || !(ApplyTarget || ApplyExit || ApplyPressure)) &&
        (f.Choice == null || f.Choice.Model == Target && (ApplyTarget || f.Choice.Selected == 0 || f.Choice.Places?.Applied==true && ApplyPlace ||
            f.Choice.Respawn?.Applied==true && ApplyRespawn || f.Choice.Approach?.Suggested>0 && ApplyApproach || f.Choice.Cycle?.Applied==true && CycleTrial ||
            f.Choice.Clearance?.Draw?.Applied==true && ClearanceTrial)) &&
        (f.Exit == null || f.Exit.Model == Exit && (ApplyExit || f.Exit.Selected == 0)) &&
        (f.Retreat == null || Escape && f.Retreat.Model == Retreat &&
            (f.Retreat.PressureTrigger == null || ApplyPressure && f.Retreat.PressureTrigger == Pressure)) &&
        (f.Pressure?.Model == null || f.Pressure.Model == Pressure) &&
        (f.ShadowModel == null || f.ShadowModel == Shadow) &&
        (!ApplyTarget || Target != null) && (!ApplyExit || Exit != null) &&
        (!ApplyPressure || Pressure != null && Escape) &&
        (!ApplySafeTime || ApplyPressure && Retreat!=null) &&
        Revision(Target) && Revision(Exit) && Revision(Pressure) && Revision(Retreat) && Revision(Shadow);

    private static bool Revision(string? value) =>
        value == null || value.Length == 16 && value.All(char.IsAsciiHexDigit);
}

internal sealed record SwitchForecast(string Model, ApproachScore Keep, ApproachScore Change)
{
    internal static SwitchForecast Score(HuntTrainingFrame frame, HuntLossModel model)
    {
        ApproachScore Estimate(bool switched)
        {
            var bucket = model.Buckets.GetValueOrDefault(RetainedApproach.Key(frame, switched));
            return new(bucket?.Samples ?? 0, HuntLossModel.Supported(model.Model, bucket) ? bucket!.Probability : null);
        }
        return new(model.Revision!, Estimate(false), Estimate(true));
    }

    internal bool Valid(HuntTrainingFrame frame) =>
        Model is { Length: 16 } && Model.All(char.IsAsciiHexDigit) &&
        (frame.RetainedApproach?.DecisionCost != null || frame.PreviousWalk != null && frame.PlannedApproach?.DecisionCost != null) &&
        ValidScore(Keep) && ValidScore(Change);

    private static bool ValidScore(ApproachScore? score) =>
        score is { Support: >= 0 } && (score.Support < 20 ? score.Risk == null : score.Risk is >= 0 and <= 1);
}

internal sealed record RetainedApproach(double Remaining, double Alternative)
{
    internal const string Family = "hunt-switch-risk-v1";
    internal static string Key(HuntTrainingFrame frame, bool switched)
    {
        var remaining = frame.PreviousWalk ?? frame.RetainedApproach!.Remaining;
        var cost = frame.PreviousWalk != null
            ? frame.PlannedApproach!.DecisionCost!.Value : frame.RetainedApproach!.DecisionCost!.Value;
        return Key(frame.ClassId, frame.Map, frame.SwitchSurveyComplete ?? frame.SurveyComplete, remaining, cost, switched);
    }

    internal static string Key(byte role, uint map, bool? complete, double remaining, double cost, bool switched)
    {
        var survey = complete switch { true => "complete", false => "partial", _ => "missing" };
        var distance = remaining switch { < 10 => "0-10", < 20 => "10-20", < 40 => "20-40", _ => "40+" };
        var gain = (remaining - cost) switch { < 0 => "negative", < 3 => "0-3", < 10 => "3-10", _ => "10+" };
        return FormattableString.Invariant($"{role}/{map}/{survey}/{distance}/{gain}/{switched}");
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DecisionCost { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ModelVeto { get; init; }

    internal static bool ShouldKeep(HuntLossModel model, byte role, uint map, double remaining, double cost)
    {
        if (model is not { Model: Family, Revision: not null } || role == 0 ||
            remaining is not (>= 0 and < 100000) || cost is not (>= 0 and < 100000)) return false;
        var keep = model.Buckets.GetValueOrDefault(Key(role, map, true, remaining, cost, false));
        var change = model.Buckets.GetValueOrDefault(Key(role, map, true, remaining, cost, true));
        return keep is { Samples: >= 20, Probability: <= .35 } &&
            change is { Samples: >= 20, Probability: >= .65 } && change.Probability - keep.Probability >= .3;
    }

    internal bool Valid => Remaining is >= 0 and < 100000 && Alternative is >= 0 and < 100000 &&
        (DecisionCost == null || DecisionCost is >= 0 and < 100000 && DecisionCost >= Alternative);
}

internal sealed record ApproachPlan(double Distance, double? Walk, bool DirectShot, bool Detour)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DecisionCost { get; init; }
    internal bool Valid => Distance is >= 0 and < 100000 && (Walk == null || Walk is >= 0 and < 100000) &&
        (DecisionCost == null || DecisionCost is >= 0 and < 100000 && Walk != null && DecisionCost >= Walk) &&
        (!DirectShot || !Detour && Walk == 0);
}

internal sealed record HuntTrainingFrame(int Format, Guid Run, int Seq, long At, long Publication,
    byte ClassId, int? Level, uint Map, float X, float Y, float Z, string Phase, string Life,
    bool? Combat, bool Pet, bool Moving, bool Escaping, long? Health, long? MaxHealth,
    long? Mana, long? MaxMana, int Target, long? TargetHealth, Guid? Battle, string Mode,
    int? SurveyAgeMs, int? Visible, int? Threats, HuntUnit[]? Units)
{
    internal bool RouteIntervention=>PatrolDecision?.Trial?.Applied==true || Retreat?.RouteTrialId!=null;
    public int Nominated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HuntOrigin? Origin { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HuntPolicy? Policy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SurveyComplete { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? ConfirmedThreats { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? SurveyIssue {get;init;}
    public int Engaged { get; init; }
    // A proactive nomination is intent, not proof of who dealt the first hit.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Intended { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApproachChangeReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApproachPlan? PlannedApproach { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PreviousWalk { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RetainedApproach? RetainedApproach { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwitchForecast? SwitchRisk { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SwitchSurveyComplete { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SwitchTrialId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HuntSkill[]? Skills { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PullWait? Pull { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PullShift? Shift { get; init; }
    public int ConfirmedKills { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LastKill { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HuntReturnResult? ReturnResult { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HuntReturnDecision? ReturnPath { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RespawnAction[]? RespawnActions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RespawnForecast[]? Respawns { get; init; }
    [JsonIgnore] internal RespawnForecast? RespawnSample { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Blocks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HuntSearch? Search {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApproachScore[]? CycleScores {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public TargetChoice? Choice { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CombatPressure? Pressure { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CapacityForecast? Capacity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TargetMaximum { get; init; }
    [JsonIgnore] public double? TargetPercent => TargetMaximum>0 && TargetHealth>=0 ? 100d*TargetHealth/TargetMaximum : null;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FinishForecast? Finish { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChainTrace? Chain { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SurveyVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SupplyCounts? Supplies { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackMove? Formation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PackForecast? PackRisk { get; init; }
    [JsonIgnore] internal int CapacityKind { get; init; }
    [JsonIgnore] internal PatrolInput? PatrolSample {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public PatrolForecast[]? PatrolScores {get;init;}
    public HuntRules? Rules { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PatrolDecision? PatrolDecision {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExitDecision? Exit { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RetreatEvent? Retreat { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public FightEstimate? Fight {get;init;}
    [JsonIgnore] internal FlightTurn[]? FinalTurns {get;init;}
    [JsonIgnore] internal RetreatEstimate? FinalRetreatCost {get;init;}
    public string? ShadowModel { get; init; }
    public double? ShadowLoss { get; init; }
    [JsonIgnore] public double? Hp => MaxHealth is > 0 && Health.HasValue ? 100d * Health / MaxHealth : null;

    public void Validate()
    {
        if (Format != 3 || Run == Guid.Empty || Seq <= 0 || At <= 0 || Publication <= 0 || ClassId == 0 ||
            Supplies is {Valid:false} || Search!=null && !Search.Valid(this) ||
            SurveyVersion!=null && (Units==null || SurveyVersion<=0 || SurveyVersion>=Publication) ||
            SurveyComplete.HasValue && Units == null || Policy != null && !Policy.Valid(this) ||
            Origin is { } origin && (origin.Installation == Guid.Empty || origin.Role == Guid.Empty ||
                origin.Role == origin.Installation || origin.Client is not { Length:>0 and <=64 } ||
                !Version.TryParse(origin.Client,out _) || origin.SequenceSha256 is string hash &&
                (hash.Length!=64 || !hash.All(char.IsAsciiHexDigitUpper))) ||
            Pressure is { } pressure && (!pressure.Valid(Threats) || pressure.Resources?.Valid(Pet) == false ||
                Life != "Alive" || Health is not > 0 ||
                Units == null || Units.Any(u => u == null) || Units.Count(u => u.Threat) != Math.Min(Threats!.Value,24) ||
                (Threats <= 24 && (Units.Any(u => u.Threat && (u.Level is not > 0 || u.Rank is not (>= 0 and <= 6))) ||
                    Units.Count(u => u.Threat && u.Rank is 1 or 2 or 3) != pressure.Elites)) ||
                SurveyAgeMs != pressure.SurveyMs || pressure.OnPet > 0 && !Pet) ||
            (CycleScores!=null)!=(Choice!=null && Policy?.CycleModel!=null) ||
            CycleScores!=null && (Choice?.Options==null || CycleScores.Length!=Choice.Options.Length ||
                CycleScores.Any(x=>x==null || x.Support<0 || (x.Support<20?x.Risk!=null:x.Risk is not (>=0 and <=1)))) ||
            Blocks<0 || LastKill < 0 || Choice is { } pick && (pick.Options is not { Length: >= 1 and <= 3 } ||
                pick.Selected < 0 || pick.Selected >= pick.Options.Length || pick.Suggested < 0 ||
                pick.Suggested >= pick.Options.Length || pick.Token <= 0 || pick.Health <= 0 ||
                pick.Health > pick.Maximum || pick.Kills < 0 || pick.Started <= 0 ||
                pick.Selected != 0 && pick.Selected != pick.Suggested && pick.Places?.Applied!=true && pick.Respawn?.Applied!=true && pick.Approach?.Suggested==null && pick.Cycle?.Applied!=true && pick.Clearance?.Draw?.Applied!=true ||
                pick.Suggested != 0 && (pick.Model == null || pick.Options[0]?.Risk is not double initial ||
                    pick.Options[pick.Suggested]?.Risk is not double improved || improved+.05 > initial) ||
                pick.Model != null && (pick.Model.Length != 16 || !pick.Model.All(char.IsAsciiHexDigit)) ||
                pick.Options.Any(o => o == null || o.Nearby < 0 || o.Dangerous < 0 || o.Along < 0 ||
                    o.Dangerous > o.Nearby || o.Distance < 0 || o.Walk < 0 || !double.IsFinite(o.Distance) ||
                    !double.IsFinite(o.Walk) || o.Risk != null && (pick.Model == null || o.Risk is not (>= 0 and <= 1)))) ||
            Fight?.Valid==false ||
            Retreat is { } flight && (flight.Turns is { } turns &&
                (turns.Length is 0 or >24 || turns.Where((t,i)=>t==null || !t.Valid || t.Ms>flight.DurationMs ||
                    t.Enemies>flight.Distinct || i>0 && t.Ms-turns[i-1].Ms<2000).Any()) ||
                flight.Decision?.Valid==false || flight.FirstMotionMs<0 ||
                flight.FirstMotionMs>flight.DurationMs || flight.MaxPauseMs<0 || flight.MaxPauseMs>flight.DurationMs || flight.Id == Guid.Empty || flight.Legs < 0 || flight.Initial < 1 ||
                flight.Pursuers < 0 || flight.Distinct < Math.Max(flight.Initial,flight.Pursuers) ||
                flight.RouteTrialId!=null && (flight.RouteTrialId==Guid.Empty || Policy?.RouteTrial!=true) ||
                flight.FirstPlan?.Valid(Publication)==false || flight.Potion?.Valid==false || flight.Pursuit?.Valid(flight.Distinct)==false ||
                flight.Clearance!=null && (flight.Result!="safe" || !flight.Clearance.Valid(Publication,flight.DurationMs)) ||
                flight.Result=="safe" && Policy?.ConfirmRetreat==true && flight.Clearance==null ||
                flight.SafeTime!=null && (flight.Model==null || !flight.SafeTime.Valid) ||
                (flight.TimeTrigger==null)!= (flight.TimePet==null) ||
                flight.TimeTrigger is { } timed && (timed.Resources?.Valid(flight.TimePet==true)==false ||
                    timed.OnPet>0 && flight.TimePet!=true) ||
                flight.TimeTrigger is { } timeCheck && (Policy?.ApplySafeTime!=true || timeCheck.Model!=flight.PressureTrigger ||
                    !timeCheck.Valid(flight.Initial) || flight.SafeTime?.Urgent(flight.StartHealth,timeCheck)!=true) ||
                flight.Estimate!=null && (flight.Model==null || !flight.Estimate.Valid || flight.Estimate.DropPoints>flight.StartHealth) ||
                flight.DurationMs < 0 || flight.Blocked < 0 || flight.MinimumHealth < 0 ||
                flight.RouteRisk < 0 || flight.StartHealth <= 0 || (flight.GoalX == null) != (flight.GoalY == null) ||
                flight.Result == "safe" && (flight.Pursuers != 0 || flight.PetCombat || flight.MinimumHealth <= 0) ||
                flight.Result == "died" && flight.MinimumHealth != 0 ||
                flight.PressureTrigger != null && (flight.PressureTrigger.Length != 16 ||
                    !flight.PressureTrigger.All(char.IsAsciiHexDigit) || flight.StartHealth is <=0 or >100) ||
                (flight.PredictedFailure == null) != (flight.Model == null) ||
                flight.Model != null && (flight.Model.Length != 16 || !flight.Model.All(char.IsAsciiHexDigit) ||
                    flight.PredictedFailure is not (>= 0 and <= 1)) ||
                flight.StartHealth > 100 || flight.MinimumHealth > flight.StartHealth ||
                flight.Result is not ("running" or "safe" or "died" or "stuck" or "timeout" or "unknown")) ||
            Exit is { } exit && (exit.Id == Guid.Empty || exit.Options is not { Length: > 0 and <= 6 } ||
                exit.Planned < exit.Viable || exit.Viable < exit.Options.Length ||
                exit.Selected < 0 || exit.Selected >= exit.Options.Length || exit.Suggested < 0 ||
                exit.Suggested >= exit.Options.Length ||
                exit.Model != null && (exit.Model.Length != 16 || !exit.Model.All(char.IsAsciiHexDigit)) ||
                exit.Result is not ("moving" or "before_move" or "Interrupted" or "Arrived" or "Blocked" or "Died") ||
                exit.Reason is not (null or "session_or_life" or "defense" or "target_changed" or "exit_buffer" or
                    "route_blocked" or "ordinary_risk") ||
                exit.Options.Any(p => p == null || p.Length < 0 || p.Along < 0 || p.AtExit < 0 || p.Cost < 0 ||
                    p.Turns < 0 || p.PredictedFailure is < 0 or > 1)) ||
            (ShadowModel is null ? ShadowLoss.HasValue : ShadowModel.Length != 16 ||
                !ShadowModel.All(char.IsAsciiHexDigit) || ShadowLoss is null or < 0 or > 1) ||
            !float.IsFinite(X) || !float.IsFinite(Y) || !float.IsFinite(Z) ||
            Nominated < 0 || Engaged < 0 || Target < 0 || ConfirmedKills < 0 ||
            Intended < 0 || Intended > 0 && Intended != Nominated && Intended != Engaged ||
            PlannedApproach != null && (Intended is not > 0 || !PlannedApproach.Valid) ||
            SwitchTrialId is { } draw && (draw == Guid.Empty || Policy?.SwitchTrial != true ||
                SwitchSurveyComplete != true || SwitchRisk == null ||
                (CycleDecision.Switch(draw) ? RetainedApproach?.ModelVeto != true : PreviousWalk == null)) ||
            RetainedApproach is { ModelVeto: true } && Policy?.SwitchTrial == true && SwitchTrialId == null ||
            SwitchSurveyComplete != null && RetainedApproach == null && PreviousWalk == null ||
            SwitchRisk != null && !SwitchRisk.Valid(this) ||
            Policy?.SwitchRiskModel is { } switchRevision &&
                (RetainedApproach?.DecisionCost != null || PreviousWalk != null && PlannedApproach?.DecisionCost != null) &&
                SwitchRisk?.Model != switchRevision ||
            RetainedApproach is { ModelVeto: true } && (Policy?.ApplySwitchRisk != true || RetainedApproach.DecisionCost == null) ||
            RetainedApproach != null && (!RetainedApproach.Valid || Intended is not > 0 || Seq <= 1 ||
                Engaged != 0 || Combat != false || ApproachChangeReason != null) ||
            PreviousWalk != null && (PreviousWalk is not (>= 0 and < 100000) ||
                ApproachChangeReason != "movingSwitch" || PlannedApproach?.Walk == null) ||
            ApproachChangeReason != null && (Intended == null || Seq <= 1 || ApproachChangeReason is not
                ("stalled" or "timeout" or "blocked" or "movingSwitch" or "reselection" or "defense" or "danger" or "group" or "blocker")) ||
            Shift is { } shift && (Policy is not { MoveForPull:true } || shift.Id==Guid.Empty ||
                shift.Battle==Guid.Empty || shift.Entry==0 || shift.FromMargin is not (>=0 and <=6) ||
                shift.ToMargin is not (>=0 and <=20) || shift.ToMargin<shift.FromMargin+2 ||
                shift.Length is not (>0 and <=8) || shift.Viable is <1 or >8 || shift.DurationMs<0 ||
                !float.IsFinite(shift.X) || !float.IsFinite(shift.Y) || !float.IsFinite(shift.Z) ||
                shift.WaitRisk!=null && (Policy.PullPredictor==null || shift.WaitRisk is not (>=0 and <=1)) ||
                shift.Predictor!=Policy.ShiftPredictor || shift.Support<0 || shift.Support>0 && shift.Predictor==null ||
                (shift.Support<20 ? shift.PredictedFailure!=null : shift.PredictedFailure is not (>=0 and <=1)) ||
                shift.Result is "moving" or "veto" && shift.DurationMs!=0 ||
                shift.Result=="veto" && (!Policy.ApplyShift || shift.PredictedFailure is not >=.6) ||
                shift.Result is not ("moving" or "arrived" or "added" or "damaged" or "unsafe" or "interrupted" or "blocked" or "timeout" or "veto")) ||
            Pull is { } pull && (Policy is not { WaitForPull:true } || Policy.Target!=pull.Model ||
                pull.Id==Guid.Empty || pull.Battle==Guid.Empty || pull.DurationMs<0 ||
                pull.StartDistance is not (>0 and <=100) || pull.Distance is not (>=0 and <=10000) ||
                pull.Result is "waiting" or "veto" && (pull.DurationMs!=0 || pull.StartDistance!=pull.Distance) ||
                pull.Result=="timeout" && pull.DurationMs<2500 ||
                pull.Risk is not (>=0 and <=.25) || pull.Entry==0 || pull.Predictor!=Policy.PullPredictor ||
                pull.Support<0 || pull.Predictor==null && pull.Support>0 ||
                (pull.Support<20 ? pull.PredictedFailure!=null : pull.PredictedFailure is not (>=0 and <=1)) ||
                pull.Result=="arrived" && pull.Distance>2.5 ||
                pull.Result=="veto" && (!Policy.ApplyPull || pull.PredictedFailure is not >=.6) ||
                pull.Result is not ("waiting" or "arrived" or "unsafe" or "stopped" or "timeout" or "interrupted" or "veto")) ||
            Skills != null && (Skills.Length is 0 or >8 || Skills.Any(s=>s==null || !s.Valid() || s.Sequence!=null && ClassId!=4) ||
                Skills.DistinctBy(s=>(s.Battle,s.Step)).Count()!=Skills.Length) ||
            Phase is not { Length: > 0 and <= 48 } || !Phase.All(char.IsAsciiLetter) ||
            Mode is not ("Adaptive" or "Shadow" or "Collect") || Life is not ("Alive" or "Dead" or "Ghost") ||
            Health is < 0 || MaxHealth is <= 0 || Health > MaxHealth || Health.HasValue != MaxHealth.HasValue ||
            TargetMaximum!=null && (Target<=0 || TargetHealth is null or <0 || TargetMaximum<=0 || TargetHealth>TargetMaximum) ||
            Mana is < 0 || MaxMana is <= 0 || Mana > MaxMana || Mana.HasValue != MaxMana.HasValue ||
            (Units is null ? Visible.HasValue || Threats.HasValue || SurveyAgeMs.HasValue :
                Visible is null || Threats is null or < 0 || Threats > Visible || SurveyAgeMs is null or < 0 or > 1500 ||
                Units.Length > 24 || Units.Length > Visible || Units.Any(u => u is null || u.Token <= 0 ||
                    u.Health.HasValue!=u.Maximum.HasValue || u.Health is <=0 || u.Health>u.Maximum ||
                    u.Health.HasValue && (!u.Threat || SurveyComplete!=true || SurveyVersion==null) ||
                    u.ThreatSide != null && (!u.Threat || u.ThreatSide is not ("player" or "pet")) ||
                    (u.Carried || u.InheritedTarget || u.InheritedFaction) && SurveyComplete != false ||
                    u.Carried && (u.VelocityX.HasValue || u.InheritedTarget || u.InheritedFaction) ||
                    u.VelocityX.HasValue != u.VelocityY.HasValue ||
                    u.VelocityX is < -12 or > 12 || u.VelocityY is < -12 or > 12)))
            throw new InvalidDataException("Invalid hunt training frame");
        if (ConfirmedThreats is int confirmed)
        {
            if (SurveyComplete != false || Units == null)
                throw new InvalidDataException("Confirmed threats require a partial survey");
            var observed = Units.Count(u => u.ConfirmedThreat);
            var inherited = Units.Count(u => u.Threat && !u.ConfirmedThreat);
            if (confirmed < observed || confirmed > Threats - inherited ||
                confirmed - observed > Visible - Units.Length)
                throw new InvalidDataException("Inconsistent confirmed threats");
        }
        if (SurveyIssue!=null && (SurveyIssue switch
            {
                "partial" or "contacts" or "both"=>Units==null || SurveyComplete!=false || Pressure!=null,
                "stale"=>Units!=null || SurveyComplete!=null,
                _=>true
            }))
            throw new InvalidDataException("Inconsistent survey issue");
        if (PatrolDecision is {} patrol && !patrol.Valid(this))
            throw new InvalidDataException("Invalid combat patrol decision");
        if (PatrolScores!=null && (Policy?.PatrolModel==null || !PatrolInput.Complete(this) ||
            PatrolScores.Length is 0 or >24 || PatrolScores.Any(p=>p==null || p.Support<0 ||
                (p.Support<20?p.Risk!=null:p.Risk is not (>=0 and <=1))) ||
            !PatrolScores.Select(p=>p.Token).SequenceEqual(Units!.Where(u=>PatrolInput.Incoming(this,u,out _)!=null).Select(u=>u.Token))))
            throw new InvalidDataException("Invalid patrol scores");
        if (Choice?.Places is { } places && (Blocks==null || !places.Valid(Choice,Policy)))
            throw new InvalidDataException("Invalid target history");
        if (Choice?.Approach is { } approach && !approach.Valid(Choice,Policy))
            throw new InvalidDataException("Invalid target approach");
        if (Choice?.Clearance is {} clearance && (!clearance.Valid(this) || !clearance.ValidDraw(this)))
            throw new InvalidDataException("Invalid patrol clearance evidence");
        if (Choice?.Cycle is { } cycle && !cycle.Valid(this))
            throw new InvalidDataException("Invalid cycle decision");
        if (ReturnResult is {Valid:false} || ReturnResult is { } done && ReturnPath is { } path &&
            (path.Trip!=done.Trip || path.Step!=done.Plans))
            throw new InvalidDataException("Invalid maintenance return result");
        if (ReturnPath is {Forecast:{} prediction} first && !prediction.Valid(this,first))
            throw new InvalidDataException("Invalid return forecast");
        if (ReturnPath is {Choice:{} pair} comparison && !pair.Valid(this,comparison))
            throw new InvalidDataException("Invalid return route comparison");
        if (ReturnPath is {Valid:false}) throw new InvalidDataException("Invalid maintenance return path");
        if (RespawnActions!=null && (RespawnActions.Length is 0 or >8 ||
            RespawnActions.Any(x=>x==null || !x.Valid(this)) ||
            RespawnActions.DistinctBy(x=>(x.Episode,x.Action,x.Stage,x.Forecast.KillSeq,x.Forecast.AgeMs)).Count()!=RespawnActions.Length))
            throw new InvalidDataException("Invalid respawn action");
        if (Choice?.Respawn is { } guard && !guard.Valid(Choice,this) ||
            Respawns!=null && (Policy is not {HuntMode:"Free"} || Respawns.Length is 0 or >12 ||
                Respawns.Any(r=>r is not {Valid:true} || r.KillSeq>=Seq ||
                    Policy.RespawnModel==null && r.Support!=0) ||
                Respawns.Select(r=>r.KillSeq).Distinct().Count()!=Respawns.Length))
            throw new InvalidDataException("Invalid respawn evidence");
        if ((Retreat?.Trail!=null || Retreat?.Leg!=null) && Policy==null) throw new InvalidDataException("Missing trail policy");
        if (Formation!=null && (Policy?.ApplyPack!=true || !Formation.Valid))
            throw new InvalidDataException("Invalid formation trace");
        if (PackRisk!=null && (!PackRisk.Valid || !PackForecast.Eligible(this)))
            throw new InvalidDataException("Invalid pack forecast");
        if (Chain!=null && (Policy?.ChainPull!=true || !Chain.Valid))
            throw new InvalidDataException("Invalid chain trace");
        if (Finish!=null && (!Finish.Valid || !FinishForecast.Eligible(this)))
            throw new InvalidDataException("Invalid finish forecast");
        if (Capacity!=null && (!Capacity.Valid || !HuntCapacity.Eligible(this)))
            throw new InvalidDataException("Invalid capacity forecast");
    }

    internal const int MaximumBytes = 128 * 1024;

    public byte[] Pack()
    {
        Validate();
        var json = JsonSerializer.SerializeToUtf8Bytes(this);
        if (json.Length > MaximumBytes) throw new InvalidDataException("Oversized hunt frame");
        using var bytes = new MemoryStream();
        using (var zip = new GZipStream(bytes, CompressionLevel.Fastest))
            zip.Write(json);
        return bytes.ToArray();
    }

    public static HuntTrainingFrame Unpack(byte[] data)
    {
        using var zip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        var bytes = pool.Rent(MaximumBytes + 1);
        try
        {
            var length = zip.ReadAtLeast(bytes, MaximumBytes + 1, throwOnEndOfStream: false);
            return Parse(bytes.AsSpan(0, length));
        }
        finally
        {
            pool.Return(bytes, clearArray: true);
        }
    }

    public static HuntTrainingFrame Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaximumBytes) throw new InvalidDataException("Oversized hunt frame");
        var sample = JsonSerializer.Deserialize<HuntTrainingFrame>(data) ?? throw new InvalidDataException();
        sample.Validate();
        return sample;
    }
}
