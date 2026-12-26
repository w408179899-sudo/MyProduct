using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record RiskMiss(Guid Run,int Seq,long At,double Risk);
    internal sealed class RiskBand(string range)
    {
        public string Range=>range;
        public int Labelled {get;private set;}
        public int Unknown {get;private set;}
        public int Adverse {get;private set;}
        private double _sum,_error,_baseline;
        public double? UnknownFraction=>Labelled+Unknown==0 ? null : Unknown/(double)(Labelled+Unknown);
        public double? MeanPrediction=>Mean(_sum);
        public double? ObservedRate=>Mean(Adverse);
        public double? Bias=>MeanPrediction-ObservedRate;
        public double? Brier=>Mean(_error);
        public double? Baseline=>Mean(_baseline);
        private double? Mean(double value)=>Labelled==0?null:value/Labelled;
        internal void Add(double prediction,bool? loss,double prior)
        {
            if(!loss.HasValue){Unknown++;return;}
            int actual=loss.Value?1:0;
            Labelled++;
            Adverse+=actual;
            _sum+=prediction;
            _error+=(prediction-actual)*(prediction-actual);
            _baseline+=(prior-actual)*(prior-actual);
        }
    }

    internal sealed record ErrorSummary(int Count,double? MeanPrediction,double? MeanActual,double? Bias,
        double? MeanAbsoluteError,double? RootMeanSquaredError);
    internal sealed record RetreatSummary(int Episodes,int NoPrediction,int Unfinished,double? MissingFraction,
        ErrorSummary DropPoints,ErrorSummary Seconds,int Successful,ErrorSummary SafeSeconds);
    internal sealed class QuantityError
    {
        private double _expected,_actual,_absolute,_squared;
        public int Count {get;private set;}
        public double? MeanPrediction=>Mean(_expected);
        public double? MeanActual=>Mean(_actual);
        public double? Bias=>MeanPrediction-MeanActual;
        public double? MeanAbsoluteError=>Mean(_absolute);
        public double? RootMeanSquaredError=>Count==0?null:Math.Sqrt(_squared/Count);
        private double? Mean(double value)=>Count==0?null:value/Count;
        internal ErrorSummary Snapshot()=>new(Count,MeanPrediction,MeanActual,Bias,MeanAbsoluteError,RootMeanSquaredError);
        internal void Add(double expected,double actual)
        {
            Count++;
            _expected+=expected;
            _actual+=actual;
            _absolute+=Math.Abs(expected-actual);
            _squared+=(expected-actual)*(expected-actual);
        }
    }
    internal sealed class RetreatErrors
    {
        public int Episodes {get;private set;}
        public int NoPrediction {get;private set;}
        public int Unfinished {get;private set;}
        public double? MissingFraction=>Episodes==0?null:1d-DropPoints.Count/(double)Episodes;
        public QuantityError DropPoints {get;}=new();
        public QuantityError Seconds {get;}=new();
        public int Successful {get;private set;}
        public QuantityError SafeSeconds {get;}=new();
        internal RetreatSummary Snapshot()=>new(Episodes,NoPrediction,Unfinished,MissingFraction,DropPoints.Snapshot(),
            Seconds.Snapshot(),Successful,SafeSeconds.Snapshot());
        internal void Observe(RetreatEstimate? prediction,RetreatEstimate? actual,SafePace? safe,bool? loss)
        {
            Episodes++;
            if(loss==false && actual!=null)
            {
                Successful++;
                if(safe!=null) SafeSeconds.Add(safe.Seconds,actual.Seconds);
            }
            if(prediction==null) NoPrediction++;
            if(actual==null) Unfinished++;
            if(prediction==null || actual==null) return;
            DropPoints.Add(prediction.DropPoints,actual.DropPoints);
            Seconds.Add(prediction.Seconds,actual.Seconds);
        }
    }

    internal sealed class RiskAudit(double prior,bool retreat=false)
    {
        private readonly HashSet<Guid> _runs=[];
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RetreatErrors? RetreatCosts {get;}=retreat?new():null;
        public double Prior=>prior;
        public int LabelledRuns=>_runs.Count;
        public RiskBand Total {get;}=new("all");
        public RiskBand[] Bands {get;}=[new("[0,.25]"),new("(.25,.50]"),new("(.50,.75)"),new("[.75,1]")];
        public int LowRiskAdverse=>Bands[0].Adverse;
        public int HighRisk=>Bands[3].Labelled;
        public int FalseAlarms=>HighRisk-Bands[3].Adverse;
        public double? FalseAlarmFraction=>Total.Labelled==Total.Adverse?null:FalseAlarms/(double)(Total.Labelled-Total.Adverse);
        public List<RiskMiss> LowRiskExamples {get;}=[];
        public List<RiskMiss> FalseAlarmExamples {get;}=[];
        public double? BrierChange=>Total.Brier-Total.Baseline;
        public string[] Reasons
        {
            get
            {
                var reasons=new List<string>();
                if(Total.Labelled<40) reasons.Add("fewLabels");
                if(LabelledRuns<2) reasons.Add("fewRuns");
                if(Total.UnknownFraction>.25) reasons.Add("manyUnknown");
                if(BrierChange>=0) reasons.Add("noImprovement");
                if(Bands.Any(b=>b.Labelled>=40 && b.Brier>b.Baseline)) reasons.Add("bandRegression");
                return reasons.ToArray();
            }
        }
        internal void Add(HuntTrainingFrame f,double risk,bool? loss)
        {
            RetreatCosts?.Observe(f.Retreat?.Estimate,f.FinalRetreatCost,f.Retreat?.SafeTime,loss);
            Total.Add(risk,loss,prior);
            var index=risk<=.25?0:risk<=.50?1:risk<.75?2:3;
            Bands[index].Add(risk,loss,prior);
            if(!loss.HasValue) return;
            _runs.Add(f.Run);
            if(index==0 && loss.Value && LowRiskExamples.Count<5)
                LowRiskExamples.Add(new(f.Run,f.Seq,f.At,risk));
            if(index==3 && !loss.Value && FalseAlarmExamples.Count<5)
                FalseAlarmExamples.Add(new(f.Run,f.Seq,f.At,risk));
        }
    }

    internal sealed class FieldRisk(string model,string revision,bool trainedClass,bool testedClass,double prior)
    {
        public string Model => model;
        public string Revision => revision;
        public bool ClassInTraining => trainedClass;
        public bool ClassInFinalTest => testedClass;
        public RiskAudit Calibration {get;}=new(prior,model==HuntLossModel.Retreats);
        public int Labelled=>Calibration.Total.Labelled;
        public int Unknown=>Calibration.Total.Unknown;
        public int Adverse=>Calibration.Total.Adverse;
        public bool NeedsReview=>Missed>0 || !ClassInFinalTest || !ClassInTraining || Calibration.Reasons.Length>0;
        public int LowRisk { get; private set; }
        public int Missed { get; private set; }
        public double? MissedFraction => Adverse==0 ? null : (double)Missed/Adverse;
        public double? LowRiskAdverseRate => LowRisk==0 ? null : (double)Missed/LowRisk;
        public List<RiskMiss> Examples { get; }=[];
        internal void Observe(HuntTrainingFrame f,double risk,bool? loss,double threshold)
        {
            Calibration.Add(f,risk,loss);
            if (!loss.HasValue) return;
            if (risk>threshold) return;
            LowRisk++;
            if (!loss.Value) return;
            Missed++;
            if (Examples.Count<5) Examples.Add(new(f.Run,f.Seq,f.At,risk));
        }
    }

    internal sealed record FieldResult(FieldStats After,string Status,FieldStats? Before,
        Dictionary<string,FieldRisk> Risks,string[] NotObserved)
    {
        public FieldDelta? Change => Before==null ? null : new FieldDelta(new(Before,After));
        public bool? PolicySwitchesChanged => Before==null ? null : Switches(Before.Key.Policy!)!=Switches(After.Key.Policy!);
        private static HuntPolicy Switches(HuntPolicy p) => p with {Target=null,Exit=null,Pressure=null,
            Retreat=null,Shadow=null,RouteLossModel=null,ClearanceModel=null,PatrolModel=null,AreaModel=null,CycleModel=null,ApproachModel=null,SwitchRiskModel=null,ReturnModel=null,RespawnModel=null,PlaceModel=null,LegModel=null,TrailModel=null,PullPredictor=null,ShiftPredictor=null,CapacityModel=null,FinishModel=null,PackModel=null};
        public bool NeedsReview => Status!="paired" || NotObserved.Length!=0 ||
            Risks.Values.Any(r=>r.NeedsReview) ||
            Change is { } d && (d.KillsPerHour<0 || d.DeathsPerHour>0 || d.OtherArrivalsPerObservedHour>0 || d.UnplannedAddsPerPursuitHour>0 ||
                d.SafeRetreatSeconds>0 || d.RecoverySecondsPerKill>0 || d.PotionRequestsPerHour>0);
    }
    internal sealed class FieldDelta(FieldComparison pair)
    {
        public double? KillsPerHour => pair.KillRateChange;
        public double? DeathsPerHour => pair.DeathRateChange;
        public double? OtherArrivalsPerObservedHour => pair.OtherArrivalRateChange;
        public double? UnplannedAddsPerPursuitHour => pair.UnplannedAddRateChange;
        public double? SafeRetreatSeconds => pair.SafeRetreatSecondsChange;
        public double? RecoverySecondsPerKill => pair.RecoverySecondsPerKillChange;
        public double? PotionRequestsPerHour => pair.PotionRequestsPerHourChange;
    }
    internal sealed record FieldReport(string Client,string ArchiveSha256,double LowRiskThreshold,
        int OtherClientGroups,int UnknownOriginGroups,FieldResult[] Results)
    {
        public int Paired => Results.Count(r=>r.Status=="paired");
        public bool NeedsReview => Paired==0 || UnknownOriginGroups>0 || Results.Any(r=>r.NeedsReview);
    }

    private static Dictionary<string,string?> Revisions(HuntPolicy policy) => new()
    {
        ["RouteLoss"]=policy.RouteLossModel,["Clearance"]=policy.ClearanceModel,["Patrol"]=policy.PatrolModel,["Area"]=policy.AreaModel,["Cycle"]=policy.CycleModel,["Approach"]=policy.ApproachModel,["SwitchRisk"]=policy.SwitchRiskModel,["Return"]=policy.ReturnModel,["Respawn"]=policy.RespawnModel,["Place"]=policy.PlaceModel,["Leg"]=policy.LegModel,["Trail"]=policy.TrailModel,["Loss"]=policy.Shadow,["Exit"]=policy.Exit,["Retreat"]=policy.Retreat,["Target"]=policy.Target,
        ["Pressure"]=policy.Pressure,["Pull"]=policy.PullPredictor,["Shift"]=policy.ShiftPredictor,
        ["Capacity"]=policy.CapacityModel,["Finish"]=policy.FinishModel,["Pack"]=policy.PackModel
    };

    private static string Slot(string model) => model switch
    {
        HuntLossModel.Basic or HuntLossModel.EnvironmentModel => "Loss",
        PatrolDecision.RouteLossFamily => "RouteLoss",ClearanceChoice.Family => "Clearance",PatrolInput.Family => "Patrol",AreaForecast.Family or AreaForecast.Payoff => "Area",CycleForecast.Family => "Cycle",ApproachTrace.Family => "Approach",RetainedApproach.Family => "SwitchRisk",ReturnForecast.Family => "Return",RespawnForecast.Family => "Respawn",PlaceDecision.Family => "Place",LegDecision.Family => "Leg",TrailDecision.Family => "Trail",HuntLossModel.Routes => "Exit",HuntLossModel.Retreats => "Retreat",
        HuntLossModel.Targets or HuntLossModel.Adds => "Target",
        HuntLossModel.PressureModel or HuntLossModel.SupportModel => "Pressure",
        HuntLossModel.PullModel => "Pull",HuntLossModel.ShiftModel => "Shift",
        HuntCapacity.Family => "Capacity",FinishForecast.Family => "Finish",PackForecast.Family => "Pack",
        _ => throw new InvalidDataException("Unsupported trial model")
    };

    // Only attribute observations to exact versions. An absent policy field may mean the
    // capability was disabled. Never infer use of every packaged model from the build number.
    internal static FieldReport FieldReview(string receipt,string trainingRoot,string before,string after,
        double threshold=.25)
    {
        if (threshold is not (>=0 and <=1)) throw new ArgumentOutOfRangeException(nameof(threshold));
        var (release,models)=VerifyRelease(receipt,trainingRoot);
        return CompareFields(before,after,threshold,release,models);
    }

    private sealed record VerifiedTrial(TrialModel Trial,HuntLossModel Model,string Folder);

    private static (ReleaseReceipt,Dictionary<string,VerifiedTrial>) VerifyRelease(string receipt,string trainingRoot)
    {
        var release=ReadReceipt(receipt);
        var archive=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(receipt))!,release.Archive);
        if (Digest(archive)!=release.ArchiveSha256) throw new InvalidDataException("Release archive changed");
        var rounds=Directory.EnumerateFiles(trainingRoot,Manifest,new EnumerationOptions
            {RecurseSubdirectories=true,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint})
            .ToLookup(Digest,StringComparer.Ordinal);
        var models=new Dictionary<string,VerifiedTrial>();
        foreach (var item in release.Models)
        {
            var trial=ReadTrial(receipt,item);
            if (Slot(item.Model)!=item.Slot || models.ContainsKey(item.Slot))
                throw new InvalidDataException("Unexpected or repeated release slot");
            foreach (var manifest in rounds[trial.Round])
            {
                var root=Path.GetDirectoryName(manifest)!;
                var proof=Path.Combine(root,"validated-"+item.Model+".sha256");
                var path=Path.Combine(root,item.Model+".json");
                if (!File.Exists(proof) || File.ReadAllText(proof)!=item.TrialSha256 ||
                    !File.Exists(path) || Digest(path)!=trial.ModelSha256) continue;
                using var file=File.OpenRead(path);
                var loaded=HuntLossModel.Load(file,item.Model);
                if (loaded?.Revision!=trial.Version || loaded.Model!=item.Model) continue;
                models.Add(item.Slot,new(trial,loaded,root));
                break;
            }
            if (!models.ContainsKey(item.Slot)) throw new InvalidDataException($"Cannot verify trial {item.Model}");
        }

        return (release,models);
    }

    private static FieldReport CompareFields(string before,string after,double threshold,ReleaseReceipt release,
        Dictionary<string,VerifiedTrial> models)
    {
        var old=Performance(before).Where(f=>f.Key.Origin!=null && f.Key.Policy!=null && f.ObservedMs>0)
            .ToLookup(BaselineIdentity);
        var rows=new Dictionary<FieldKey,FieldResult>();
        int other=0,missing=0;
        var created=release.CreatedUtc.ToUnixTimeMilliseconds();
        foreach (var field in Performance(after))
        {
            var key=field.Key;
            if (key.Origin==null) { missing++; continue; }
            if (key.Origin.Client!=release.Client) { other++; continue; }
            void Skip(string reason) => rows.Add(key,new(field,reason,null,[],models.Keys.ToArray()));
            if (key.Policy==null) { Skip("unknownPolicy"); continue; }
            if (field.FirstAt<created) { Skip("beforeRelease"); continue; }
            var active=Revisions(key.Policy).Where(p=>p.Value!=null).ToArray();
            if (active.Length==0) { Skip("noVersion"); continue; }
            if (active.Any(p=>!models.TryGetValue(p.Key,out var entry) || entry.Trial.Version!=p.Value))
            { Skip("versionMismatch"); continue; }
            var risks=new Dictionary<string,FieldRisk>();
            foreach (var (slot,version) in active)
            {
                var trial=models[slot].Trial;
                risks.Add(slot,new(trial.Model,version!,trial.TrainingClasses.Contains(key.ClassId),
                    trial.TestedClasses.Contains(key.ClassId),models[slot].Model.Prior));
            }
            var prior=old[BaselineIdentity(field)].Where(x=>x.LastAt<field.FirstAt).Take(2).ToArray();
            var status=field.ObservedMs<=0 ? "noDuration" : prior.Length switch
                {0=>"noBaseline",1=>"paired",_=>"ambiguousBaseline"};
            rows.Add(key,new(field,status,status=="paired"?prior[0]:null,risks,models.Keys.Except(risks.Keys).ToArray()));
        }
        foreach (var (slot,entry) in models)
        {
            if (!rows.Values.Any(r=>r.Risks.ContainsKey(slot))) continue;
            bool Included(string customer,HuntTrainingFrame f) =>
                rows.TryGetValue(FieldIdentity(customer,f),out var row) && row.Risks.ContainsKey(slot);
            foreach (var (customer,f,loss,risk) in RecordedPredictions(after,entry.Model,Included))
            {
                if(slot=="Retreat" && f.Retreat is {TimeTrigger:not null} flight)
                    VerifyTimeTrigger(flight,f.ClassId,models["Pressure"].Model);
                rows[FieldIdentity(customer,f)].Risks[slot].Observe(f,risk,loss,threshold);
            }
        }
        return new(release.Client,release.ArchiveSha256,threshold,other,missing,rows.Values.ToArray());
    }

    internal static void VerifyTimeTrigger(RetreatEvent flight,byte role,HuntLossModel pressure)
    {
        if(flight.TimeTrigger is not { } trigger) return;
        var key=HuntLossModel.PressureKey(trigger,role,flight.TimePet==true,flight.StartHealth<50,pressure.Model);
        var bucket=pressure.Buckets.GetValueOrDefault(key);
        if(trigger.Model!=pressure.Revision || bucket==null || trigger.Support!=bucket.Samples || trigger.Risk!=bucket.Probability)
            throw new InvalidDataException("Retreat timing pressure mismatch");
    }

    internal sealed record SequenceRelease(int Format,string Action,string Client,string Current,string Selected,
        string Archive,string ArchiveSha256,DateTimeOffset CreatedUtc);
    internal sealed record SequenceFieldRow(string Status,FieldStats After,FieldStats? Before)
    {
        public FieldComparison? Change=>Before==null?null:new(Before,After);
        public bool NeedsReview=>Before==null || After.SequenceConfirmedWithSeed==0 ||
            After.Key.Mode!="Adaptive" || Before.Kills==0 || After.Kills==0 ||
            Change!.DeathRateChange>0 || Change.KillRateChange<=0 || Change.UnplannedAddRateChange>0;
    }
    internal sealed record SequenceFieldReport(SequenceRelease Release,SequenceFieldRow[] Results)
    {
        public int Paired=>Results.Count(x=>x.Before!=null);
        public int Customers=>Results.Where(x=>x.Before!=null).Select(x=>x.After.Key.Source)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        public bool NeedsReview=>Customers<2 || Results.Any(x=>x.NeedsReview);
    }
    internal static SequenceFieldReport SequenceField(string receipt,string before,string after)
    {
        var release=System.Text.Json.JsonSerializer.Deserialize<SequenceRelease>(File.ReadAllBytes(receipt));
        static bool Hash(string? s)=>s is {Length:64} && s.All(char.IsAsciiHexDigitUpper);
        if (release is not {Format:1,Action:"candidate" or "rollback"} || !Version.TryParse(release.Client,out _) ||
            release.CreatedUtc==default || !Hash(release.Current) || !Hash(release.Selected) ||
            release.Current==release.Selected || !Hash(release.ArchiveSha256) || string.IsNullOrEmpty(release.Archive) ||
            Path.GetFileName(release.Archive)!=release.Archive || !release.Archive.EndsWith(".zip",StringComparison.OrdinalIgnoreCase) ||
            Digest(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(receipt))!,release.Archive))!=release.ArchiveSha256)
            throw new InvalidDataException("Invalid sequence release or archive");
        static object Key(FieldKey key)=>new {key.Source,key.Origin!.Installation,key.Origin.Role,
            key.ClassId,key.Map,key.Mode,key.Rules,key.Policy};
        var prior=Performance(before).Where(x=>x.Key.ClassId==4 && x.Key.Origin?.SequenceSha256==release.Current &&
            x.Key.Policy!=null && x.ObservedMs>0).ToLookup(x=>Key(x.Key));
        var rows=new List<SequenceFieldRow>();
        foreach (var field in Performance(after).Where(x=>x.Key.ClassId==4))
        {
            var key=field.Key;
            string? reason=key.Origin?.SequenceSha256==null?"unknownModel":
                key.Origin.Client!=release.Client?"otherClient":
                key.Origin.SequenceSha256!=release.Selected?"otherModel":
                field.FirstAt<release.CreatedUtc.ToUnixTimeMilliseconds()?"beforeRelease":
                key.Policy==null?"unknownPolicy":field.ObservedMs<=0?"noDuration":null;
            if (reason!=null) { rows.Add(new(reason,field,null)); continue; }
            var earlier=prior[Key(key)].Where(x=>x.LastAt<field.FirstAt).Take(2).ToArray();
            rows.Add(earlier.Length switch
            {
                0=>new("noBaseline",field,null),
                1=>new("paired",field,earlier[0]),
                _=>new("ambiguousBaseline",field,null)
            });
        }
        return new(release,rows.ToArray());
    }

    private static object BaselineIdentity(FieldStats x) => new { x.Key.Source,x.Key.Origin!.Installation,
        x.Key.Origin.Role,x.Key.ClassId,x.Key.Map,x.Key.Rules,x.Key.Mode,x.Key.Policy!.HuntMode };
}
