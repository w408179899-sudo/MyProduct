using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private static readonly string[] Tasks = [HuntLossModel.Basic,HuntLossModel.EnvironmentModel,HuntLossModel.Routes,
        HuntLossModel.Retreats,HuntLossModel.Targets,HuntLossModel.Adds,HuntLossModel.PullModel,
        HuntLossModel.PressureModel,HuntLossModel.SupportModel,HuntLossModel.ShiftModel,HuntCapacity.Family,FinishForecast.Family,PackForecast.Family,TrailDecision.Family,LegDecision.Family,PlaceDecision.Family,RespawnForecast.Family,ReturnForecast.Family,ApproachTrace.Family,RetainedApproach.Family,CycleForecast.Family,AreaForecast.Family,AreaForecast.Payoff,PatrolInput.Family,ClearanceChoice.Family,PatrolDecision.RouteLossFamily];
    private const string Frozen = "private-samples.sqlite";
    private const string Manifest = "private-training.json";
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented=true };
    internal sealed record Candidate(string Model,string Status,string? Revision,int Train,int Validation,int Unknown,
        double? Brier,double? Baseline,string? Reason,WeightReport? Weights)
    {
        public CollectionReport? Collection {get;init;}
        public int? SurveyKeyVersion { get; init; }
    }

    internal sealed record MissingEvidence(string Key,string ExampleScene,int Validation,int Adverse,int EffectiveTrain,int Shortfall);
    internal sealed record CollectionReport(int TrainingUnknown,int ValidationUnknown,int ValidationAdverse,
        int Fallback,int FallbackKeys,int DistinctPredictions,string[] Issues,MissingEvidence[] Priority);

    private static string CollectionScene(HuntTrainingFrame frame)
    {
        var hp=frame.Hp switch { null=>"unknown", <35=>"low", <70=>"medium", _=>"high" };
        return $"class={frame.ClassId} map={frame.Map} hp={hp} phase={frame.Phase} {PressureBand(frame)}";
    }

    private static CollectionReport CollectionNeeds(string model,Dictionary<string,HuntLossBucket> buckets,
        Dictionary<string,(int N,int Bad)> validation,Dictionary<string,string> examples,int trainingUnknown,int validationUnknown)
    {
        int minimum=MinimumSupport(model);
        var missing=new List<MissingEvidence>();
        var rates=new HashSet<double>();
        foreach (var (key,(n,bad)) in validation)
        {
            var bucket=buckets.GetValueOrDefault(key);
            if (HuntLossModel.Supported(model,bucket)) rates.Add(bucket!.Probability);
            else missing.Add(new(key,examples[key],n,bad,bucket?.Samples??0,minimum-(bucket?.Samples??0)));
        }
        var issues=new List<string>();
        void CheckOutcomes(string split,int total,int adverse)
        {
            if (total==0) issues.Add(split+"-empty");
            else if (adverse==0) issues.Add(split+"-no-adverse");
            else if (adverse==total) issues.Add(split+"-only-adverse");
        }
        CheckOutcomes("training",buckets.Values.Sum(x=>x.Samples),buckets.Values.Sum(x=>x.Losses));
        int losses=validation.Values.Sum(x=>x.Bad);
        CheckOutcomes("validation",validation.Values.Sum(x=>x.N),losses);
        if (missing.Count>0) issues.Add("validation-fallback");
        if (rates.Count<2) issues.Add("insufficient-distinct-predictions");
        return new(trainingUnknown,validationUnknown,losses,missing.Sum(x=>x.Validation),missing.Count,rates.Count,
            issues.ToArray(),missing.OrderByDescending(x=>x.Validation).ThenByDescending(x=>x.Adverse)
                .ThenBy(x=>x.Key,StringComparer.Ordinal).Take(10).ToArray());
    }
    internal sealed record TrainingRun(string Snapshot,string Trainer,DateTimeOffset Created,string[] Training,
        string Validation,string Reserved,Batch[] Batches,Candidate[] Results)
    {
        public Guid? Series {get;init;}
        public string[]? History {get;init;}
    }
    internal sealed record TrialModel(string Model,string Version,int Format,int Training,int Validation,
        int FinalTest,int Covered,double Error,double Baseline,string Mode,string SplitEvidence,
        string Round,string ModelSha256,string Trainer,int[] TrainingClasses,int[] TestedClasses,
        uint[] RequiredSpells)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public UpgradeEvidence? Upgrade {get;init;}
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RetreatSummary? ValidationCosts {get;init;}
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RetreatSummary? FinalCosts {get;init;}
    }

    internal static IEnumerable<string> Coverage(string data,string model)
    {
        if (!Tasks.Contains(model)) throw new InvalidDataException("Unknown model family");
        var totals=new SortedDictionary<string,(int N,int Known,int Loss,int Anonymous)>(StringComparer.Ordinal);
        var sceneTotals=new Dictionary<string,int>(StringComparer.Ordinal);
        var scenes=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var (owner,frame,loss) in Outcomes(data,model))
        {
            var scene=CollectionScene(frame);
            var group=$"{owner} {scene}";
            scenes[group]=scene;
            if (loss.HasValue) sceneTotals[scene]=sceneTotals.GetValueOrDefault(scene)+1;
            var row=totals.GetValueOrDefault(group);
            row.N++;
            if (loss.HasValue) row.Known++;
            if (loss==true) row.Loss++;
            if (frame.Origin==null) row.Anonymous++;
            totals[group]=row;
        }
        foreach (var (group,r) in totals)
        {
            int labelled=sceneTotals.GetValueOrDefault(scenes[group]);
            var share=labelled==0 ? "unknown" : FormattableString.Invariant($"{(double)r.Known/labelled:F6}");
            yield return $"{group} total={r.N} labelled={r.Known} adverse={r.Loss} unknown={r.N-r.Known} missingOrigin={r.Anonymous} sceneShare={share}";
        }
    }

    private static string Digest(string path)
    {
        using var stream=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static (Candidate Candidate,byte[]? Bytes) FitCandidate(string data,string validation,string reserved,
        string model,CollectionDetail? details=null, bool healthBands=false)
    {
        if (model == RetainedApproach.Family && PartitionRows(data).Any(row => row.Frame.Origin == null))
            return (new(model, "insufficient", null, 0, 0, 0, null, null, "Missing installation identity", null), null);
        WeightReport? weights=null;
        CollectionReport? collection=null;
        int train=-1,valid=-1,unknown=-1;
        HuntLossModel trained;
        try
        {
            trained=Train(data,validation,model,reserved,(n,m,u)=>(train,valid,unknown)=(n,m,u),
                requireVariation:true,weights:w=>weights=w,collection:c=>collection=c,details:details,healthBands:healthBands);
        }
        catch (InvalidDataException e) when (train>=0 && valid>=0)
        {
            return (new(model,"insufficient",null,train,valid,unknown,null,null,e.Message,weights)
                {Collection=collection},null);
        }
        var bytes=JsonSerializer.SerializeToUtf8Bytes(trained);
        var loaded=HuntLossModel.Load(new MemoryStream(bytes),expected:model);
        return (new(model,loaded==null?"rejected":"candidate",loaded?.Revision,
            trained.Train,trained.Validation,trained.Unknown,trained.Brier,trained.Baseline,
            loaded==null?"Invalid model or no improvement on validation customer":null,weights)
            {Collection=collection, SurveyKeyVersion=healthBands ? 2 : null},loaded==null?null:bytes);
    }

    internal static TrainingRun TrainAll(string dataset,string validation,string reserved,string folder,Guid? series=null,bool rejectRepeat=false)
    {
        var output=Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (series==null && File.Exists(Path.Combine(Directory.GetParent(Path.TrimEndingDirectorySeparator(output))!.FullName,SeriesId)))
            throw new InvalidDataException("Use train-series in a shared training history");
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("Use a new training directory");
        if (string.Equals(validation,reserved,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Validation and final test customers must differ");
        var temp=output+".partial-"+Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(temp);
        try
        {
            var data=Path.Combine(temp,Frozen);
            Freeze(dataset,data);
            var owners=new List<string>();
            using (var db=Open(data,SqliteOpenMode.ReadOnly))
            using (var query=db.CreateCommand())
            {
                query.CommandText="SELECT DISTINCT Source FROM Runs ORDER BY Source";
                using var rows=query.ExecuteReader();
                while (rows.Read()) owners.Add(rows.GetString(0));
            }
            if (owners.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=owners.Count ||
                !owners.Remove(validation) || !owners.Remove(reserved) || owners.Count==0)
                throw new InvalidDataException("Need distinct training, validation and final test customers");
            CheckPartitions(data,series.HasValue);
            var history=series.HasValue?CheckHistory(output,data,reserved,series.Value,rejectRepeat?validation:null):null;
            var batches=Batches(data).ToArray();
            var results=new List<Candidate>();
            foreach (var model in Tasks)
            {
                var (candidate,bytes)=FitCandidate(data,validation,reserved,model);
                if (model is HuntLossModel.Basic or HuntLossModel.EnvironmentModel)
                {
                    var alternative = FitCandidate(data, validation, reserved, model, healthBands: true);
                    if (alternative.Bytes != null && (bytes == null || alternative.Candidate.Brier < candidate.Brier))
                        (candidate, bytes) = alternative;
                }
                if (bytes!=null) File.WriteAllBytes(Path.Combine(temp,model+".json"),bytes);
                results.Add(candidate);
            }
            var run=new TrainingRun(Digest(data),typeof(HuntDataset).Module.ModuleVersionId.ToString("N"),
                DateTimeOffset.UtcNow,owners.ToArray(),validation,reserved,batches,results.ToArray()){Series=series,History=history};
            File.WriteAllBytes(Path.Combine(temp,Manifest),JsonSerializer.SerializeToUtf8Bytes(run,Pretty));
            Directory.Move(temp,output);
            return run;
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                foreach (var model in Tasks) File.Delete(Path.Combine(temp,model+".json"));
                File.Delete(Path.Combine(temp,Manifest));
                File.Delete(Path.Combine(temp,Frozen));
                Directory.Delete(temp);
            }
        }
    }

    // The reserved customer never contributes to bucket frequencies, priors or validation.
    // Only check that customer after a candidate has been chosen for a trial.
    internal sealed record StageResult(string Model,TrialModel? Trial,string? Rejected);

    internal static StageResult[] StageSelected(string folder,string destination,string[] models)
    {
        if (models.Length==0 || models.Distinct().Count()!=models.Length || models.Any(m=>!Tasks.Contains(m)))
            throw new InvalidDataException("Choose distinct model families");
        var path=Path.GetFullPath(destination);
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException("Use a new trial directory");
        var locks=new List<FileStream>();
        try
        {
            foreach (var model in models.Order(StringComparer.Ordinal)) locks.Add(LockStage(folder,model));
            var candidates=models.Select(m=>VerifiedCandidate(folder,m)).ToArray();
            var first=candidates[0];
            if (candidates.Any(c=>!c.Manifest.SequenceEqual(first.Manifest)) ||
                models.Any(m=>File.Exists(UpgradeBinding(folder,m))))
                throw new InvalidDataException("Inconsistent manifest or upgrade comparison required");
            ReserveFinal(folder,first.Data,first.Run,models[0],models);
            Directory.CreateDirectory(path);
            var results=new List<StageResult>();
            for (int i=0;i<models.Length;i++)
            {
                var model=models[i];
                var c=candidates[i];
                try
                {
                    var trial=FinalTest(folder,model,Path.Combine(path,model),c.Manifest,c.Run,c.Data,c.Bytes,c.Loaded);
                    results.Add(new(model,trial,null));
                }
                catch(InvalidDataException error)
                {
                    results.Add(new(model,null,error.Message));
                }
            }
            File.WriteAllBytes(Path.Combine(path,"results.json"),JsonSerializer.SerializeToUtf8Bytes(results,Pretty));
            return results.ToArray();
        }
        finally
        {
            foreach(var lease in locks) lease.Dispose();
        }
    }

    internal static TrialModel Stage(string folder,string model,string destination)
    {
        if (!Tasks.Contains(model)) throw new InvalidDataException("Unknown model family");
        using var lease=LockStage(folder,model);
        var path=Path.GetFullPath(destination);
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Use a new trial directory");
        var (manifest,run,data,bytes,loaded)=VerifiedCandidate(folder,model);
        if (File.Exists(UpgradeBinding(folder,model))) throw new InvalidDataException("Repeat stage-upgrade with the original comparator");
        ReserveFinal(folder,data,run,model);
        return FinalTest(folder,model,path,manifest,run,data,bytes,loaded);
    }

    private static (byte[] Manifest,TrainingRun Run,string Data) ReadTrainingRound(string folder)
    {
        var manifest=File.ReadAllBytes(Path.Combine(folder,Manifest));
        var run=JsonSerializer.Deserialize<TrainingRun>(manifest)
            ?? throw new InvalidDataException("Missing training manifest");
        var data=Path.Combine(folder,Frozen);
        if (run.Snapshot!=Digest(data) || run.Trainer!=typeof(HuntDataset).Module.ModuleVersionId.ToString("N") ||
            File.Exists(data+"-wal") || File.Exists(data+"-journal"))
            throw new InvalidDataException("Training snapshot or trainer changed");
        using (var sourceDb=Open(data,SqliteOpenMode.ReadOnly))
        using (var query=sourceDb.CreateCommand())
        {
            query.CommandText="SELECT DISTINCT Source FROM Runs ORDER BY Source";
            using var rows=query.ExecuteReader();
            var owners=new List<string>();
            while (rows.Read()) owners.Add(rows.GetString(0));
            if (owners.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=owners.Count ||
                !owners.Remove(run.Validation) || !owners.Remove(run.Reserved) ||
                !owners.SequenceEqual(run.Training) ||
                JsonSerializer.Serialize(Batches(data).ToArray())!=JsonSerializer.Serialize(run.Batches))
                throw new InvalidDataException("Customer partition or batch history changed");
        }
        return (manifest,run,data);
    }

    private static (byte[] Manifest,TrainingRun Run,string Data,byte[] Bytes,HuntLossModel Loaded)
        VerifiedCandidate(string folder,string model)
    {
        if (!Tasks.Contains(model)) throw new InvalidDataException("Unknown model family");
        var (manifest,run,data)=ReadTrainingRound(folder);
        if (run.Results.Single(x=>x.Model==model).Status!="candidate")
            throw new InvalidDataException("Candidate did not pass validation");
        var (_,bytes)=ReproduceCandidate(folder,run,data,model);
        var loaded=HuntLossModel.Load(new MemoryStream(bytes!),expected:model)
            ?? throw new InvalidDataException("Candidate did not pass validation");
        return (manifest,run,data,bytes!,loaded);
    }

    private static (Candidate Candidate,byte[]? Bytes) ReproduceCandidate(string folder,TrainingRun run,
        string data,string model,CollectionDetail? details=null)
    {
        var recorded=run.Results.Single(x=>x.Model==model);
        var (candidate,bytes)=FitCandidate(data,run.Validation,run.Reserved,model,details,healthBands:recorded.SurveyKeyVersion == 2);
        if (JsonSerializer.Serialize(candidate)!=JsonSerializer.Serialize(recorded) ||
            bytes!=null && !bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(folder,model+".json"))))
            throw new InvalidDataException("Candidate differs from the reproduced model");
        return (candidate,bytes);
    }

    private static TrialModel FinalTest(string folder,string model,string path,byte[] manifest,TrainingRun run,
        string data,byte[] bytes,HuntLossModel loaded,UpgradeEvidence? upgrade=null)
    {
        if (model==ReturnForecast.Family) VerifyReturnChoices(data,loaded,run.Validation,run.Reserved);
        var trainingClasses=new SortedSet<int>();
        var testedClasses=new SortedSet<int>();
        var metrics=new Metrics();
        RetreatErrors? validationCosts=model==HuntLossModel.Retreats?new():null;
        RetreatErrors? finalCosts=model==HuntLossModel.Retreats?new():null;
        var covered=0;
        double? firstPrediction=null;
        bool varied=false;
        var switchKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (source,frame,loss) in Outcomes(data,model))
        {
            if (model==ReturnForecast.Family && frame.ReturnPath?.Choice is {Trial:false}) continue;
            if (model==HuntLossModel.Retreats && (source==run.Validation || source==run.Reserved))
            {
                var retreat=frame.Retreat!;
                (source==run.Validation?validationCosts:finalCosts)!.Observe(
                    loaded.EstimateRetreat(retreat.StartHealth,retreat.Initial),frame.FinalRetreatCost,
                    loaded.SafeTime(frame.ClassId,retreat.StartHealth,retreat.Initial),loss);
            }
            if (source!=run.Reserved)
            {
                if (source!=run.Validation && loss.HasValue) trainingClasses.Add(frame.ClassId);
                continue;
            }
            var bucket=loaded.Buckets.GetValueOrDefault(Key(frame,loaded));
            if (!HuntLossModel.Supported(model,bucket)) bucket=null;
            if (loss.HasValue && bucket!=null)
            {
                covered++;
                if (model == RetainedApproach.Family) switchKeys.Add(Key(frame, loaded));
                testedClasses.Add(frame.ClassId);
                firstPrediction ??= bucket.Probability;
                varied |= firstPrediction != bucket.Probability;
            }
            metrics.Add(frame,loss,bucket?.Probability ?? loaded.Prior,loaded.Prior);
        }
        var report=metrics.Report(run.Reserved,loaded.Revision!,"*");
        if (model == RetainedApproach.Family && !HasSwitchPair(switchKeys))
            throw new InvalidDataException("Final switch test requires both supported actions in the same scene.");
        if (!varied || report.Losses==0 || report.Losses==report.Labelled || !(report.Brier<report.Baseline))
            throw new InvalidDataException("Final test needs both outcomes, distinct supported predictions and improvement over baseline");
        using var db=Open(data,SqliteOpenMode.ReadOnly);
        using var check=db.CreateCommand();
        check.CommandText="SELECT EXISTS(SELECT 1 FROM Samples WHERE json_type(CAST(Frame AS TEXT),'$.Origin') IS NULL)";
        var split=Convert.ToInt32(check.ExecuteScalar())==0 ? "installation-checked" : "aliases-only";
        var release=new TrialModel(model,loaded.Revision!,3,loaded.Train,loaded.Validation,
            report.Labelled,covered,report.Brier.Value,report.Baseline.Value,"shadow",split,
            Convert.ToHexString(SHA256.HashData(manifest)),Convert.ToHexString(SHA256.HashData(bytes)),
            run.Trainer,trainingClasses.ToArray(),testedClasses.ToArray(),
            model is HuntLossModel.PullModel or HuntLossModel.ShiftModel ? [2764u] : []) {Upgrade=upgrade,ValidationCosts=validationCosts?.Snapshot(),FinalCosts=finalCosts?.Snapshot()};
        if (upgrade!=null && (upgrade.All.Events!=report.Labelled || Math.Abs(upgrade.All.Candidate-report.Brier.Value)>1e-9))
            throw new InvalidDataException("Inconsistent upgrade population");
        var temp=path+".partial-"+Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(temp);
        try
        {
            File.WriteAllBytes(Path.Combine(temp,model+".json"),bytes);
            File.WriteAllBytes(Path.Combine(temp,"trial.json"),JsonSerializer.SerializeToUtf8Bytes(release,Pretty));
            var receipt=Path.Combine(folder,"validated-"+model+".sha256");
            var proof=Digest(Path.Combine(temp,"trial.json"));
            if (!File.Exists(receipt))
            {
                var pending=Path.Combine(temp,"proof.tmp");
                File.WriteAllText(pending,proof);
                File.Move(pending,receipt);
            }
            if (File.ReadAllText(receipt)!=proof)
                throw new InvalidDataException("Existing trial receipt differs from this verification");
            Directory.Move(temp,path);
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                File.Delete(Path.Combine(temp,model+".json"));
                File.Delete(Path.Combine(temp,"trial.json"));
                File.Delete(Path.Combine(temp,"proof.tmp"));
                Directory.Delete(temp);
            }
        }
        return release;
    }
}
