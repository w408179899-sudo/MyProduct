using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wow.Core.Hunting;

// Percentage points of maximum health per second, one observation per battle.
internal sealed record FightPace(int Battles,double Incoming,double Outgoing)
{
    internal bool Valid => Battles>=20 && Incoming is >=0 and <=100 && Outgoing is >0 and <=100;
    internal static string Key(byte role,uint entry,int level,int enemyLevel,int threats,bool pet) =>
        FormattableString.Invariant($"{role}/{entry}/{level}/{enemyLevel}/{Math.Min(threats,4)}/{pet}");
}

internal sealed class FightRateTraining(bool legacyOpening=false)
{
    private readonly Dictionary<string,(int N,double In,double Out)> _rates=[];
    private readonly HashSet<Guid> _used=[];
    private HuntTrainingFrame? _start;
    private string? _key;

    private HuntTrainingFrame? _prior;
    private sealed record Observation(Guid Run,Guid Battle,string Key,double Incoming,double Outgoing,
        int Target,int Kills,long At,bool Mature);
    private Observation? _active;

    private void Commit(string key,double incoming,double outgoing)
    {
        var prior=_rates.GetValueOrDefault(key);
        _rates[key]=(prior.N+1,prior.In+incoming,prior.Out+outgoing);
    }

    internal void Observe(HuntTrainingFrame f)
    {
        Add(f,_prior is { } p && p.Run==f.Run && f.Seq==p.Seq+1 && f.Publication>p.Publication &&
            f.At>=p.At && f.At-p.At<=6000 && f.Origin==p.Origin && f.Map==p.Map &&
            f.Policy==p.Policy && f.Mode==p.Mode && f.Rules==p.Rules);
        _prior=f;
    }

    internal FightPace? Lookup(string key)
    {
        var row=_rates.GetValueOrDefault(key);
        return row.N>=20 && row.Out>0 ? new(row.N,row.In/row.N,row.Out/row.N) : null;
    }

    internal void Add(HuntTrainingFrame f,bool consecutive)
    {
        // Hold the current battle out of its own predictions. Escaping censors
        // the observation even if several attack cycles have already elapsed.
        if(_active is { } active)
        {
            if((f.Escaping || f.Retreat?.Result=="running") && f.Run==active.Run &&
                (f.Battle==active.Battle || f.Battle==null && consecutive))
                _active=null;
            else
            {
                // A fast kill can be confirmed on the loot frame just after combat ends.
                var killed=consecutive && f.Run==active.Run && f.LastKill==active.Target &&
                    f.ConfirmedKills==active.Kills+1 && f.At-active.At is >=0 and <=3000;
                if(killed || f.Battle!=active.Battle || f.Run!=active.Run)
                {
                    if(killed || active.Mature) Commit(active.Key,active.Incoming,active.Outgoing);
                    _active=null;
                }
            }
        }
        if(f is not {Combat:true, Life:"Alive", Phase:"Fight", Battle:Guid battle, Level:>0,
            Target:>0, TargetPercent:>0, Hp:>0, Retreat:null, Escaping:false} ||
            battle==Guid.Empty || _used.Contains(battle) && _active?.Battle!=battle || f.RouteIntervention ||
            (f.ConfirmedThreats ?? f.Threats) is not >0 ||
            f.Units?.FirstOrDefault(u=>u.Token==f.Target && u.ConfirmedThreat) is not {Entry:>0,Level:>0} enemy)
        {
            _start=null;
            return;
        }
        var key=FightPace.Key(f.ClassId,enemy.Entry,f.Level.Value,enemy.Level.Value,(f.ConfirmedThreats ?? f.Threats)!.Value,f.Pet);
        if(!consecutive || _start is not { } start || key!=_key || start.Battle!=battle ||
            start.Run!=f.Run || start.Target!=f.Target || start.TargetMaximum!=f.TargetMaximum ||
            start.MaxHealth!=f.MaxHealth || f.At-start.At>(legacyOpening?8000:12000) || f.Hp>start.Hp || f.TargetPercent>start.TargetPercent)
        {
            _start=_active==null ? f : null;
            _key=key;
            return;
        }
        var seconds=(f.At-start.At)/1000d;
        if(seconds<3) return;
        var incoming=(start.Hp!.Value-f.Hp.Value)/seconds;
        var outgoing=(start.TargetPercent!.Value-f.TargetPercent.Value)/seconds;
        if(legacyOpening)
        {
            Commit(key,incoming,outgoing);
            _start=null;
        }
        else
        {
            if(outgoing<=0) return;
            _active=new(f.Run,battle,key,incoming,outgoing,f.Target,f.ConfirmedKills,f.At,seconds>=6);
        }
        _used.Add(battle);
    }

    internal Dictionary<string,FightPace>? Finish()
    {
        var totals=new Dictionary<string,(int N,double In,double Out)>(_rates);
        if(_active is {Mature:true} active)
        {
            var prior=totals.GetValueOrDefault(active.Key);
            totals[active.Key]=(prior.N+1,prior.In+active.Incoming,prior.Out+active.Outgoing);
        }
        var rates=totals.Where(x=>x.Value.N>=20 && x.Value.Out>0).ToDictionary(x=>x.Key,
            x=>new FightPace(x.Value.N,x.Value.In/x.Value.N,x.Value.Out/x.Value.N));
        return rates.Count==0?null:rates;
    }
}

internal sealed record RetreatEstimate(double DropPoints,double Seconds)
{
    [JsonIgnore] internal bool Valid=>DropPoints is >=0 and <=100 && Seconds is >=0 and <=2147483.647;
}
internal sealed record SafePace(int Samples,double Seconds)
{
    internal bool Valid=>Samples>=20 && Seconds is >0 and <=45;
    internal static string Key(byte role,double hp,int enemies)=>
        FormattableString.Invariant($"{role}/{(hp<15?0:hp<25?1:hp<35?2:hp<45?3:hp<55?4:hp<65?5:6)}/{enemies}");
    internal bool Urgent(double hp,CombatPressure pressure)=>Valid && hp is >0 and <=100 &&
        pressure is {Model:not null,Support:>=20,Risk:>=.5 and <.7,HealthLossPerSecond:>=4,
            IntervalMs:>=1000 and <=3500,SurveyMs:<=1000,OnPlayer:>0} &&
        (pressure.OnPlayer>=2 || pressure.Elites>0) && hp/pressure.HealthLossPerSecond.Value<=Seconds+1;
}
internal sealed record HuntLossBucket(int Samples, int Losses, double Probability)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public RetreatEstimate? Cost {get;init;}
}

// Health risk is observation only. Exit ranking is independently gated by the controller.
internal sealed record HuntLossModel(string Model, int Train, int Validation, int Unknown, double Prior,
    double Brier, double Baseline, Dictionary<string,HuntLossBucket> Buckets)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,SafePace>? SafeTimes {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,FightPace>? FightRates {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,HuntLossBucket>? FlightTurns {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SurveyKeyVersion { get; init; }
    internal SafePace? SafeTime(byte role,double hp,int enemies)=>
        role==0 || Model!=Retreats ? null : SafeTimes?.GetValueOrDefault(SafePace.Key(role,hp,enemies));
    private static HuntLossModel? Overlay(string slot)
    {
#if WINDOWS
        return ModelLibrary.Current?.Hunt.GetValueOrDefault(slot);
#else
        return null;
#endif
    }
    private static readonly Lazy<HuntLossModel?> Shared = new(() =>
    {
        using var stream = typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntLoss.json");
        return stream == null ? null : Load(stream);
    });
    internal static HuntLossModel? Embedded => Overlay("Loss") ?? Shared.Value;
    private static readonly Lazy<HuntLossModel?> SharedRoutes = new(() =>
    {
        using var stream = typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntExit.json");
        return stream == null ? null : Load(stream, expected:HuntLossModel.Routes);
    });
    internal static HuntLossModel? ExitModel => Overlay("Exit") ?? SharedRoutes.Value;
    private static readonly Lazy<HuntLossModel?> SharedRetreat = new(() =>
    {
        using var stream = typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntRetreat.json");
        return stream == null ? null : Load(stream,expected:HuntLossModel.Retreats);
    });
    internal static HuntLossModel? RetreatModel => Overlay("Retreat") ?? SharedRetreat.Value;
    private static readonly Lazy<HuntLossModel?> SharedTargets = new(() =>
    {
        using var stream = typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntTarget.json");
        var loaded = stream == null ? null : Load(stream,expected:null);
        return loaded?.Model is Targets or Adds ? loaded : null;
    });
    internal static HuntLossModel? TargetModel => Overlay("Target") ?? SharedTargets.Value;
    private static readonly Lazy<HuntLossModel?> SharedPressure = new(() =>
    {
        using var stream = typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntPressure.json");
        return stream == null ? null : Load(stream,expected:PressureModel);
    });
    internal static HuntLossModel? PressurePredictor => Overlay("Pressure") ?? SharedPressure.Value;
    private static readonly Lazy<HuntLossModel?> SharedCapacity = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntCapacity.json");
        return stream==null ? null : Load(stream,expected:HuntCapacity.Family);
    });
    internal static HuntLossModel? CapacityModel => Overlay("Capacity") ?? SharedCapacity.Value;
    private static readonly Lazy<HuntLossModel?> SharedFinish = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntFinish.json");
        return stream==null ? null : Load(stream,expected:FinishForecast.Family);
    });
    internal static HuntLossModel? FinishModel => Overlay("Finish") ?? SharedFinish.Value;
    private static readonly Lazy<HuntLossModel?> SharedRouteLoss = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntRouteLoss.json");
        return stream==null ? null : Load(stream,expected:PatrolDecision.RouteLossFamily);
    });
    internal static HuntLossModel? RouteLossModel => Overlay("RouteLoss") ?? SharedRouteLoss.Value;
    private static readonly Lazy<HuntLossModel?> SharedClearance = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntClearance.json");
        return stream==null ? null : Load(stream,expected:ClearanceChoice.Family);
    });
    internal static HuntLossModel? ClearanceModel => Overlay("Clearance") ?? SharedClearance.Value;
    private static readonly Lazy<HuntLossModel?> SharedPatrol = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntPatrol.json");
        return stream==null ? null : Load(stream,expected:PatrolInput.Family);
    });
    internal static HuntLossModel? PatrolModel => Overlay("Patrol") ?? SharedPatrol.Value;
    private static readonly Lazy<HuntLossModel?> SharedArea = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntArea.json");
        return stream==null ? null : Load(stream,expected:AreaForecast.Family);
    });
    internal static HuntLossModel? AreaModel => Overlay("Area") ?? SharedArea.Value;
    private static readonly Lazy<HuntLossModel?> SharedCycle = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntCycle.json");
        return stream==null ? null : Load(stream,expected:CycleForecast.Family);
    });
    internal static HuntLossModel? CycleModel => Overlay("Cycle") ?? SharedCycle.Value;
    private static readonly Lazy<HuntLossModel?> SharedApproach = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntApproach.json");
        return stream==null ? null : Load(stream,expected:ApproachTrace.Family);
    });
    internal static HuntLossModel? ApproachModel => Overlay("Approach") ?? SharedApproach.Value;
    private static readonly Lazy<HuntLossModel?> SharedSwitchRisk = new(() =>
    {
        using var stream = typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntSwitchRisk.json");
        return stream == null ? null : Load(stream, expected: RetainedApproach.Family);
    });
    internal static HuntLossModel? SwitchRiskModel => Overlay("SwitchRisk") ?? SharedSwitchRisk.Value;
    private static readonly Lazy<HuntLossModel?> SharedReturn = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntReturn.json");
        return stream==null ? null : Load(stream,expected:ReturnForecast.Family);
    });
    internal static HuntLossModel? ReturnModel => Overlay("Return") ?? SharedReturn.Value;
    private static readonly Lazy<HuntLossModel?> SharedRespawn = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntRespawn.json");
        return stream==null ? null : Load(stream,expected:RespawnForecast.Family);
    });
    internal static HuntLossModel? RespawnModel => Overlay("Respawn") ?? SharedRespawn.Value;
    private static readonly Lazy<HuntLossModel?> SharedPlace = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntPlace.json");
        return stream==null ? null : Load(stream,expected:PlaceDecision.Family);
    });
    internal static HuntLossModel? PlaceModel => Overlay("Place") ?? SharedPlace.Value;
    private static readonly Lazy<HuntLossModel?> SharedLeg = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntLeg.json");
        return stream==null ? null : Load(stream,expected:LegDecision.Family);
    });
    internal static HuntLossModel? LegModel => Overlay("Leg") ?? SharedLeg.Value;
    private static readonly Lazy<HuntLossModel?> SharedTrail = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntTrail.json");
        return stream==null ? null : Load(stream,expected:TrailDecision.Family);
    });
    internal static HuntLossModel? TrailModel => Overlay("Trail") ?? SharedTrail.Value;
    private static readonly Lazy<HuntLossModel?> SharedPack = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntPack.json");
        return stream==null ? null : Load(stream,expected:PackForecast.Family);
    });
    internal static HuntLossModel? PackModel => Overlay("Pack") ?? SharedPack.Value;
    private static readonly Lazy<HuntLossModel?> SharedPull = new(() =>
    {
        using var stream = typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntPull.json");
        return stream == null ? null : Load(stream,expected:PullModel);
    });
    internal static HuntLossModel? PullPredictor => Overlay("Pull") ?? SharedPull.Value;
    internal const string PullModel = "hunt-pull-v1";
    internal const string ShiftModel = "hunt-shift-v1";
    private static readonly Lazy<HuntLossModel?> SharedShift = new(() =>
    {
        using var stream=typeof(HuntLossModel).Assembly.GetManifestResourceStream("Wow.HuntShift.json");
        return stream==null ? null : Load(stream,expected:ShiftModel);
    });
    internal static HuntLossModel? ShiftPredictor => Overlay("Shift") ?? SharedShift.Value;
    internal static string ShiftKey(byte classId,uint entry,double margin,double gain,double length) =>
        FormattableString.Invariant($"{classId}/{entry}/{margin<3}/{gain>=4}/{length>6}");
    internal static string PullKey(byte classId,uint entry,double distance) =>
        FormattableString.Invariant($"{classId}/{entry}/{(int)(distance/5)}");
    internal const string PressureModel = "hunt-pressure-v1";
    internal const string SupportModel = "hunt-pressure-v2";
    internal static string PressureKey(CombatPressure p,byte classId,bool pet,long hp,long maximum,string version) =>
        PressureKey(p,classId,pet,hp<.5*maximum,version);
    internal static string PressureKey(CombatPressure p,byte classId,bool pet,bool belowHalf,string version)
    {
        int damage = p.HealthLossPerSecond switch { null => -1, >= 4 => 2, >= 1 => 1, _ => 0 };
        int output = p.TargetLossPerSecond switch { null => -1, >= 10 => 1, _ => 0 };
        var key = FormattableString.Invariant($"{classId}/{pet}/{belowHalf}/{Math.Min(5,p.OnPlayer)}/{Math.Min(3,p.OnPet)}/{Math.Min(2,p.Elites)}/{p.HighLevel > 0}/{damage}/{output}");
        return version == SupportModel ? key+"/"+SupportKey(p.Resources) : key;
    }
    internal static string SupportKey(CombatSupport? resources)
    {
        var pet = resources?.Pets switch
        {
            null => "unknown", { Dead:>0, Alive:0 } => "dead", { Dead:>0 } => "mixed",
            { Alive:0 } => "absent", { LowestPercent:<35 } => "low", _ => "alive"
        };
        var skill = resources switch
        {
            null => "unknown", { Skills:0 } => "none", { Ready:>0 } => "ready",
            { Unknown:>0 } => "unknown", { Global:>0 } => "global",
            { Cooling:>0 } => "cooldown", _ => "unavailable"
        };
        return pet+"/"+skill;
    }
    [JsonIgnore] public string? Revision { get; private set; }

    internal const string Basic = "hunt-loss-v1", EnvironmentModel = "hunt-loss-v2";
    internal const string Routes = "hunt-exit-v1";
    internal const string Retreats = "hunt-retreat-v1";
    internal const string Targets = "hunt-target-v1";
    internal const string Adds = "hunt-target-adds-v1";
    internal static bool Supported(string model, HuntLossBucket? bucket) => bucket != null &&
        (model is not (Targets or Adds or PullModel or ShiftModel or HuntCapacity.Family or FinishForecast.Family or PatrolDecision.RouteLossFamily or ClearanceChoice.Family or PatrolInput.Family or AreaForecast.Family or AreaForecast.Payoff or CycleForecast.Family or ApproachTrace.Family or RetainedApproach.Family or ReturnForecast.Family or RespawnForecast.Family or PlaceDecision.Family or LegDecision.Family or TrailDecision.Family or PackForecast.Family) || bucket.Samples >= 20);
    internal static string TargetKey(TargetOption option, long health, long maximum, byte classId) =>
        FormattableString.Invariant($"{classId}/{health < .6 * maximum}/{option.Elite}/{option.Aggressive}/{option.LevelGap switch { null => -1, >= 3 => 2, > 0 => 1, _ => 0 }}/{Math.Min(2,option.Nearby)}/{option.Dangerous > 0}/{option.Along > 0}/{option.Direct}");

    internal int RankTargets(TargetOption[] choices,long health,long maximum,byte classId)
    {
        if (Model is not (Targets or Adds)) return 0;
        var best = 0;
        var first = choices[0];
        for (int i=0;i<choices.Length;i++)
        {
            var o = choices[i];
            if (!Buckets.TryGetValue(TargetKey(o,health,maximum,classId),out var evidence) || !Supported(Model,evidence)) continue;
            choices[i] = o with { Risk=evidence.Probability };
            if (i == 0 || choices[0].Risk is not double risk || evidence.Probability + .05 > risk ||
                o.Elite && !first.Elite || o.Dangerous > first.Dangerous || o.Along > first.Along ||
                o.Nearby > first.Nearby || o.LevelGap == null || first.LevelGap == null ||
                o.Direct != first.Direct || o.Aggressive != first.Aggressive) continue;
            if (evidence.Probability < choices[best].Risk) best = i;
        }
        return best;
    }
    // These two values are frozen before the first leg. Final health, adds and duration are outcomes.
    internal RetreatEstimate? EstimateRetreat(double hp,int enemies) =>
        Model==Retreats && Buckets.GetValueOrDefault(RetreatKey(hp,enemies))?.Cost is { } cost
            ? cost with {DropPoints=Math.Min(hp,cost.DropPoints)} : null;

    internal static string RetreatKey(double hp,int enemies) =>
        FormattableString.Invariant($"{(hp < 15 ? 0 : hp < 25 ? 1 : hp < 35 ? 2 : 3)}/{Math.Min(4,enemies)}");
    internal double RetreatRisk(double hp,int enemies) =>
        Buckets.GetValueOrDefault(RetreatKey(hp,enemies))?.Probability ?? Prior;
    internal static string RouteKey(ExitOption option, bool combat) =>
        FormattableString.Invariant($"{combat}/{option.Patrol}/{Math.Min(2,option.Turns)}/{Math.Min(2,option.Along)}/{Math.Min(2,option.AtExit)}/{(option.Length < 15 ? 0 : option.Length < 35 ? 1 : 2)}");

    // Only displace the rule choice with supported evidence in the same safety tier.
    internal int Suggest(ExitOption[] options, bool combat)
    {
        if (Model != Routes || options.Length == 0) return 0;
        var first = options[0];
        var best = 0;
        for (var i = 0; i < options.Length; i++)
        {
            var option = options[i];
            if (!Buckets.TryGetValue(RouteKey(option,combat),out var evidence) || evidence.Samples < 20) continue;
            options[i] = option with { PredictedFailure=evidence.Probability };
            if (i == 0 || options[0].PredictedFailure is not double risk ||
                option.Along != first.Along || option.AtExit != first.AtExit ||
                option.Cost > first.Cost + 5 || option.Length > first.Length + 5 ||
                evidence.Probability + .05 > risk) continue;
            if (evidence.Probability < options[best].PredictedFailure) best = i;
        }
        return best;
    }

    internal static string Key(HuntTrainingFrame f, string model = Basic, bool distinguishPartial = true, bool healthBands = false)
    {
        var combat = f.Combat switch { true => "combat", false => "clear", _ => "unknown" };
        // A partial list provides a lower bound, never an exact count.
        var count = Math.Min((distinguishPartial ? f.ConfirmedThreats : null) ?? f.Threats ?? -1, 3);
        var threats = distinguishPartial && count >= 0 && f.SurveyComplete != true
            ? FormattableString.Invariant($"at-least-{count}")
            : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var key = FormattableString.Invariant($"{f.ClassId}/{combat}/{f.Phase}/{f.Hp < 40}/{threats}/{f.Escaping}");
        if (healthBands)
            key += "/hp" + (f.MaxHealth is > 0 ? HealthBand(f.MaxHealth.Value).ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown");
        return model == Basic ? key : key + "/" + Exposure(f, distinguishPartial);
    }

    // Hold the player's current position fixed. A projected approach is an input feature,
    // not a claim that the monster will acquire aggro or the ground is traversable.
    internal static string Exposure(HuntTrainingFrame f, bool distinguishPartial = true)
    {
        if (f.Units == null) return "unobserved";
        int nearby = 0;
        bool incoming = false, elite = false, unknown = distinguishPartial && f.SurveyComplete != true || f.Visible > f.Units.Length;
        foreach (var u in f.Units)
        {
            if (u.Carried || u.InheritedTarget || u.Threat || u.Token == f.Engaged) continue;
            bool high = u.Rank is 1 or 2 or 3 || u.Level - f.Level >= (f.Rules?.DangerLevelDifference ?? 3);
            if ((!u.Aggressive || u.InheritedFaction) && u.Rank is not (1 or 2 or 3)) continue;
            if (u.X is not float x || u.Y is not float y || u.Z is not float z)
            {
                unknown = true;
                continue;
            }
            var radius = high ? (double)(f.Rules?.DangerRadius ?? 40) : (double)(f.Rules?.LowAggressorRadius ?? 20);
            var dx = (double)x-f.X;
            var dy = (double)y-f.Y;
            var dz = (double)z-f.Z;
            var now = dx*dx + dy*dy + dz*dz;
            if (now <= radius*radius)
            {
                nearby++;
                elite |= high;
            }
            else if (u.VelocityX is float vx && u.VelocityY is float vy)
            {
                var speed2 = vx*vx + vy*vy;
                if (speed2 < .01) continue;
                var time = Math.Clamp(-(dx*vx+dy*vy)/speed2, 0, 5);
                var px = dx + time*vx;
                var py = dy + time*vy;
                if (px*px + py*py + dz*dz > radius*radius) continue;
                incoming = true;
                elite |= high;
            }
        }
        if (incoming) return elite ? "incoming-high" : "incoming";
        if (elite) return "near-high";
        if (nearby > 0) return nearby > 1 ? "group" : "near";
        return unknown ? "partial" : "none-observed";
    }

    internal static int HealthBand(long maximum) => System.Numerics.BitOperations.Log2((ulong)maximum);

    internal double Predict(HuntTrainingFrame frame) =>
        Buckets.GetValueOrDefault(Key(frame, Model, SurveyKeyVersion != null, SurveyKeyVersion == 2))?.Probability ?? Prior;

    internal static HuntLossModel? Load(Stream input, string? expected = Basic)
    {
        try
        {
            using var bytes = new MemoryStream();
            input.CopyTo(bytes);
            var data = bytes.ToArray();
            var m = JsonSerializer.Deserialize<HuntLossModel>(data);
            if (m is not { Model: Basic or EnvironmentModel or Routes or Retreats or Targets or Adds or PullModel or ShiftModel or PressureModel or SupportModel or HuntCapacity.Family or FinishForecast.Family or PatrolDecision.RouteLossFamily or ClearanceChoice.Family or PatrolInput.Family or AreaForecast.Family or AreaForecast.Payoff or CycleForecast.Family or ApproachTrace.Family or RetainedApproach.Family or ReturnForecast.Family or RespawnForecast.Family or PlaceDecision.Family or LegDecision.Family or TrailDecision.Family or PackForecast.Family, Train: > 0, Validation: > 0, Unknown: >= 0,
                    Prior: >= 0 and <= 1, Brier: >= 0 and <= 1, Baseline: >= 0 and <= 1, Buckets.Count: > 0 } ||
                expected != null && expected != m.Model && !(expected == Basic && m.Model == EnvironmentModel) &&
                    !(expected == AreaForecast.Family && m.Model == AreaForecast.Payoff) &&
                    !(expected == PressureModel && m.Model == SupportModel) ||
                m.SurveyKeyVersion != null && (m.SurveyKeyVersion is not (1 or 2) || m.Model is not (Basic or EnvironmentModel)) ||
                m.FlightTurns!=null && (m.Model!=Retreats || m.FlightTurns.Count==0 ||
                    m.FlightTurns.Values.Any(x=>x is not {Samples:>=20,Losses:>=0,Cost:null} ||
                        x.Losses>x.Samples || x.Samples>m.Train ||
                        Math.Abs(x.Probability-(x.Losses+1d)/(x.Samples+2))>1e-10)) ||
                m.FightRates!=null && (m.Model!=Retreats || m.FightRates.Count==0 ||
                    m.FightRates.Values.Any(x=>x is not {Valid:true})) ||
                m.SafeTimes!=null && (m.Model!=Retreats || m.SafeTimes.Count==0 ||
                    m.SafeTimes.Values.Any(x=>x is not {Valid:true})) ||
                m.Brier >= m.Baseline ||
                m.Buckets.Values.Any(b => b is null || b.Samples <= 0 || b.Cost!=null && (m.Model!=Retreats || b.Samples<20 || !b.Cost.Valid) || b.Losses < 0 || b.Losses > b.Samples ||
                    !(b.Probability >= 0 && b.Probability <= 1)) ||
                m.Buckets.Values.Sum(b => (long)b.Samples) != m.Train ||
                Math.Abs(m.Prior - (1d + m.Buckets.Values.Sum(b => (long)b.Losses)) / (m.Train + 2d)) > 1e-10 ||
                m.Buckets.Values.Any(b => Math.Abs(b.Probability - (b.Losses + 20*m.Prior)/(b.Samples + 20d)) > 1e-10))
                return null;
            m.Revision = Convert.ToHexString(SHA256.HashData(data))[..16];
            return m;
        }
        catch (Exception e) when (e is JsonException or IOException) { return null; }
    }
}
