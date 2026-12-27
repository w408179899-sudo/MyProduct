using Wow.Training;
using Wow.Core.Hunting;
using System.Text.Json;

static HuntLossModel ReadModel(string path)
{
    using var stream = File.OpenRead(path);
    return HuntLossModel.Load(stream,expected:null) ??
        throw new InvalidDataException("Invalid version, damaged model or no improvement over baseline");
}

try
{
    switch (args)
    {
        case ["daily",var dailyDb,var incumbentDir,var dailyOutput]:
            foreach(var score in HuntDataset.Daily(dailyDb,incumbentDir,dailyOutput))
                Console.WriteLine(JsonSerializer.Serialize(score));
            return 0;
        case ["train-local",var localData,var family,var localOutput]:
            var localModel=HuntDataset.TrainLocal(localData,family);
            Console.WriteLine(JsonSerializer.Serialize(new {localModel.Model,localModel.Train,
                localModel.Validation,localModel.Brier,localModel.Baseline}));
            var localBytes=JsonSerializer.SerializeToUtf8Bytes(localModel);
            if (HuntLossModel.Load(new MemoryStream(localBytes),family)==null)
                throw new InvalidDataException("Local candidate did not pass runtime validation.");
            using (var localStream=new FileStream(localOutput,FileMode.CreateNew,FileAccess.Write))
                localStream.Write(localBytes);
            break;
        case ["safe-time-evidence",var receipt,var root,var db]:
            var paceReport=HuntDataset.PaceEvidence(receipt,root,db);
            Console.WriteLine(JsonSerializer.Serialize(paceReport,new JsonSerializerOptions {WriteIndented=true}));
            return paceReport.NeedsReview?3:0;
        case ["safe-time",var data,var retreatFile,var pressureFile]:
            var replay=HuntDataset.ReplayPace(data,ReadModel(retreatFile),ReadModel(pressureFile)).ToArray();
            if(replay.Length==0) throw new InvalidDataException("No comparable pressure windows");
            foreach(var row in replay) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["clearance-evidence",var receipt,var root,var db]:
            var clearanceReport=HuntDataset.ClearanceEvidence(receipt,root,db);
            Console.WriteLine(JsonSerializer.Serialize(clearanceReport,new JsonSerializerOptions {WriteIndented=true}));
            return clearanceReport.NeedsReview?3:0;
        case ["clearance-trials",var db,var model]:
            foreach(var row in HuntDataset.ClearanceTrials(db,ReadModel(model))) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["clearance-effect",var db,var model]:
            var clearanceModel=ReadModel(model);
            if (clearanceModel.Model!=ClearanceChoice.Family) throw new InvalidDataException("Expected clearance model");
            var effect=HuntDataset.CycleImpact(db,clearanceModel);
            Console.WriteLine(JsonSerializer.Serialize(effect,new JsonSerializerOptions {WriteIndented=true}));
            return effect.NeedsReview?3:0;
        case ["cycle-impact",var db,var model]:
            var effects=HuntDataset.CycleImpact(db,ReadModel(model));
            Console.WriteLine(JsonSerializer.Serialize(effects,new JsonSerializerOptions {WriteIndented=true}));
            return effects.NeedsReview?3:0;
        case ["clearance-impact",var db]:
            Console.WriteLine(JsonSerializer.Serialize(HuntDataset.PatrolImpact(db,true),new JsonSerializerOptions {WriteIndented=true}));
            break;
        case ["clearance-costs",var db]:
            foreach(var item in HuntDataset.PatrolCosts(db,true)) Console.WriteLine(JsonSerializer.Serialize(item));
            break;
        case ["patrol-impact",var db]:
            var patrolImpact=HuntDataset.PatrolImpact(db);
            Console.WriteLine(JsonSerializer.Serialize(patrolImpact,new JsonSerializerOptions {WriteIndented=true}));
            break;
        case ["patrol-costs",var db]:
            foreach(var cost in HuntDataset.PatrolCosts(db)) Console.WriteLine(JsonSerializer.Serialize(cost));
            break;
        case ["escape-evidence",var receipt,var root,var db]:
            var escapeReport=HuntDataset.EscapeEvidence(receipt,root,db);
            Console.WriteLine(JsonSerializer.Serialize(escapeReport,new JsonSerializerOptions {WriteIndented=true}));
            return escapeReport.NeedsReview?3:0;
        case ["escape-follow",var db]:
            foreach(var row in HuntDataset.EscapeFollows(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["escape-trials",var db,var model]:
            var escapeTrials=HuntDataset.EscapeTrials(db,ReadModel(model)).ToArray();
            foreach(var pair in escapeTrials) Console.WriteLine(JsonSerializer.Serialize(pair));
            return escapeTrials.Length==0 || escapeTrials.Any(x=>x.Incomplete)?3:0;
        case ["escape-advice-summary",var db,var model]:
            foreach(var row in HuntDataset.WarningReport(db,ReadModel(model))) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["escape-advice",var db,var model]:
            foreach(var row in HuntDataset.EscapeWarnings(db,ReadModel(model))) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["route-evidence",var receipt,var root,var db]:
            var routes=HuntDataset.RouteLossEvidence(receipt,root,db);
            Console.WriteLine(JsonSerializer.Serialize(routes,new JsonSerializerOptions {WriteIndented=true}));
            return routes.NeedsReview?3:0;
        case ["retreat-compare-summary",var db]:
            foreach(var group in HuntDataset.PreviewEffectsByField(db)) Console.WriteLine(JsonSerializer.Serialize(group));
            break;
        case ["retreat-compare",var db]:
            foreach(var row in HuntDataset.PreviewComparisons(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["retreat-preview",var db]:
            foreach(var row in HuntDataset.PreviewCoverage(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["patrol-combat-summary",var db]:
            foreach(var group in HuntDataset.CombatReport(db)) Console.WriteLine(JsonSerializer.Serialize(group));
            break;
        case ["patrol-combat",var db]:
            foreach(var encounter in HuntDataset.PatrolCombat(db)) Console.WriteLine(JsonSerializer.Serialize(encounter));
            break;
        case ["patrols",var db]:
            var patrolCounts=new HuntDataset.PatrolCoverage();
            foreach(var pass in HuntDataset.Patrols(db,patrolCounts)) Console.WriteLine(JsonSerializer.Serialize(pass));
            Console.Error.WriteLine(JsonSerializer.Serialize(patrolCounts));
            break;
        case ["area-evidence",var receipt,var root,var db]:
            var evidence=HuntDataset.AreaEvidence(receipt,root,db);
            Console.WriteLine(JsonSerializer.Serialize(evidence,new JsonSerializerOptions {WriteIndented=true}));
            return evidence.NeedsReview?3:0;
        case ["area-trials",var db,var model]:
            foreach (var row in HuntDataset.AreaTrials(db,ReadModel(model))) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["cycle-trials",var db,var model]:
            foreach(var row in HuntDataset.CycleTrials(db,ReadModel(model))) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["cycles",var db]:
            foreach(var row in HuntDataset.CycleReport(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["efficiency",var db]:
            foreach (var row in HuntDataset.Efficiency(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["performance",var db]:
            foreach (var row in HuntDataset.Performance(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["adds",var db]:
            foreach (var row in HuntDataset.AddSummary(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["sequence-review",var db,var model,var index]:
            var links=HuntDataset.ReviewSequences(db,model,index);
            Console.WriteLine(JsonSerializer.Serialize(links));
            return links.Conflicts>0 || links.Confirmed==0 ? 3 : 0;
        case ["combos",var db]:
            foreach (var row in HuntDataset.Combos(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["skills",var db]:
            foreach (var row in HuntDataset.Skills(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["pulls",var db]:
            foreach (var row in HuntDataset.Pulls(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["waits",var db]:
            foreach (var row in HuntDataset.Waits(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["shifts",var db]:
            foreach (var row in HuntDataset.Waits(db,shifts:true)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["field-review",var receipt,var roundsRoot,var earlier,var later, .. var thresholds] when thresholds.Length<=1:
            var limit=thresholds.Length==0 ? .25 : double.Parse(thresholds[0],
                System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture);
            var feedback=HuntDataset.FieldReview(receipt,roundsRoot,earlier,later,limit);
            Console.WriteLine(JsonSerializer.Serialize(feedback,new JsonSerializerOptions { WriteIndented=true }));
            return feedback.NeedsReview ? 3 : 0;
        case ["sequence-field",var receipt,var before,var after]:
            var deployed=HuntDataset.SequenceField(receipt,before,after);
            Console.WriteLine(JsonSerializer.Serialize(deployed));
            return deployed.NeedsReview ? 3 : 0;
        case ["field-compare",var before,var after]:
            var matches = HuntDataset.FieldCompare(before,after).ToArray();
            if (matches.Length == 0) throw new InvalidDataException("No comparable, non-overlapping observation periods with known role and policy");
            foreach (var row in matches) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["collection-plan",var folder,var model,.. var limits] when limits.Length<=1:
            var planLimit=limits.Length==0?10:int.Parse(limits[0],System.Globalization.CultureInfo.InvariantCulture);
            Console.WriteLine(JsonSerializer.Serialize(HuntDataset.PlanCollection(folder,model,planLimit),
                new JsonSerializerOptions {WriteIndented=true}));
            break;
        case ["coverage",var db,var family]:
            foreach (var row in HuntDataset.Coverage(db,family)) Console.WriteLine(row);
            break;
        case ["train-series",var db,var validation,var reserved,var folder]:
            var series=HuntDataset.TrainSeries(db,validation,reserved,folder);
            foreach (var result in series.Results) Console.WriteLine(JsonSerializer.Serialize(result));
            break;
        case ["train-all",var db,var validation,var reserved,var folder]:
            var run=HuntDataset.TrainAll(db,validation,reserved,folder);
            foreach (var result in run.Results) Console.WriteLine(JsonSerializer.Serialize(result));
            break;
        case ["verify-transition",var previousReceipt,var currentReceipt,var trainingRoot,.. var restore] when restore.Length<=1:
            Console.WriteLine(JsonSerializer.Serialize(HuntDataset.VerifyTransition(previousReceipt,currentReceipt,trainingRoot,restore.SingleOrDefault())));
            break;
        case ["impact",var owner,var trainingRoot,var releaseRoot]:
            var impact=HuntDataset.Impact(owner,trainingRoot,releaseRoot);
            Console.WriteLine(JsonSerializer.Serialize(impact,new JsonSerializerOptions { WriteIndented=true }));
            return impact.Unlinked>0 || impact.Results.Any(x=>x.ArchiveStatus!="verified") ? 3 : 0;
        case ["replay",var folder,var model, .. var limits] when limits.Length<=1:
            var count=limits.Length==0?10:int.Parse(limits[0],System.Globalization.CultureInfo.InvariantCulture);
            Console.WriteLine(JsonSerializer.Serialize(HuntDataset.ReplayValidation(folder,model,count),new JsonSerializerOptions { WriteIndented=true }));
            break;
        case ["stage-upgrade",var folder,var model,var receipt,var oldFolder,var destination]:
            var upgrade=HuntDataset.StageUpgrade(folder,model,receipt,oldFolder,destination,
                review=>Console.WriteLine(JsonSerializer.Serialize(review)));
            Console.WriteLine(JsonSerializer.Serialize(upgrade));
            break;
        case ["stage-selected",var folder,var destination,.. var models]:
            var selected=HuntDataset.StageSelected(folder,destination,models);
            Console.WriteLine(JsonSerializer.Serialize(selected));
            return selected.Any(x=>x.Trial==null)?3:0;
        case ["stage",var folder,var model,var destination]:
            Console.WriteLine(JsonSerializer.Serialize(HuntDataset.Stage(folder,model,destination)));
            break;
        case ["batches", var db]:
            foreach (var entry in HuntDataset.Batches(db)) Console.WriteLine(JsonSerializer.Serialize(entry));
            break;
        case ["preview-undo",var db,var batch,.. var families] when families.Length<=1:
            Console.WriteLine(JsonSerializer.Serialize(HuntDataset.PreviewUndo(db,batch,families.SingleOrDefault())));
            break;
        case ["undo", var db, var batch]:
            Console.WriteLine($"removed={HuntDataset.Undo(db,batch)}");
            break;
        case ["exclude", var db, var exclude, var output]:
            HuntDataset.RebuildWithout(db,exclude,output);
            foreach (var row in HuntDataset.Summary(output)) Console.WriteLine(row);
            break;
        case ["readiness",var dataset]:
            foreach (var row in HuntDataset.Readiness(dataset)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["survey-compare",var dataset]:
            foreach (var row in HuntDataset.CompareSurveyKeys(dataset)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["survey-cost",var root]:
            foreach (var row in HuntDataset.SurveyCost(root)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["surveys",var db]:
            foreach(var group in HuntDataset.SurveyReport(db)) Console.WriteLine(JsonSerializer.Serialize(group));
            break;
        case ["pressure", var db]:
            foreach (var row in HuntDataset.PressureSummary(db)) Console.WriteLine(row);
            break;
        case ["formations",var db]:
            foreach (var row in HuntDataset.Formations(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["packs",var db]:
            foreach (var row in HuntDataset.Packs(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["chains",var db]:
            foreach (var row in HuntDataset.Chains(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["finishes",var db]:
            foreach (var row in HuntDataset.FinishSummary(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["capacity",var db]:
            foreach (var row in HuntDataset.CapacitySummary(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["targets", var db]:
            foreach (var row in HuntDataset.TargetSummary(db)) Console.WriteLine(row);
            break;
        case ["return-choices", var db]:
            foreach (var row in HuntDataset.ReturnChoices(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["filtered-targets", var db]:
            foreach (var row in HuntDataset.FilteredTargets(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["areas",var db]:
            foreach (var row in HuntDataset.Areas(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["approach-cycles", var db]:
            foreach (var row in HuntDataset.ApproachCycles(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["switch-trial-summary", var db, var model]:
            foreach (var row in HuntDataset.SwitchTrialSummaries(db, ReadModel(model)))
                Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["switch-trials", var db, var model]:
            foreach (var row in HuntDataset.SwitchEffects(db, ReadModel(model), trialsOnly: true))
                Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["switch-effects", var db, var model]:
            foreach (var row in HuntDataset.SwitchEffects(db, ReadModel(model)))
                Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["switch-advice", var db, var model]:
            foreach (var row in HuntDataset.SwitchAdviceReport(db, ReadModel(model)))
                Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["switch-validate", var db, var customer]:
            Console.WriteLine(JsonSerializer.Serialize(HuntDataset.ValidateSwitches(db, customer)));
            break;
        case ["switch-compare", var db]:
            foreach (var row in HuntDataset.SwitchComparisons(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["retain-cost", var db]:
            foreach (var row in HuntDataset.RetainedCosts(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["switch-cost", var db]:
            foreach (var row in HuntDataset.MovingSwitchCosts(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["approach-chains", var db]:
            foreach (var row in HuntDataset.ApproachChains(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["approach-validate", var db, var customer]:
            foreach (var row in HuntDataset.ValidateContacts(db, customer)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["approach-success", var db]:
            foreach (var row in HuntDataset.CompareContactProbability(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["approach-compare", var db]:
            foreach (var row in HuntDataset.CompareContactTime(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["approach-contacts", var db]:
            foreach (var row in HuntDataset.ApproachContacts(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["approaches", var db]:
            foreach (var row in HuntDataset.Approaches(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["returns", var db]:
            foreach (var row in HuntDataset.Returns(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["respawn-actions", var db]:
            foreach (var row in HuntDataset.RespawnActions(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["respawns", var db]:
            foreach (var row in HuntDataset.Respawns(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["places", var db]:
            foreach (var row in HuntDataset.Places(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["legs", var db]:
            foreach (var row in HuntDataset.Legs(db)) Console.WriteLine(row);
            break;
        case ["retreat-routes",var db]:
            foreach(var row in HuntDataset.RetreatRoutes(db)) Console.WriteLine(JsonSerializer.Serialize(row));
            break;
        case ["fight-rates", var inputFrames]:
            var combatRates=new FightRateTraining();
            foreach(var observation in HuntDataset.Read(inputFrames)) combatRates.Observe(observation);
            Console.WriteLine(JsonSerializer.Serialize(combatRates.Finish()));
            break;
        case ["retreats", var db]:
            foreach (var row in HuntDataset.Retreats(db)) Console.WriteLine(row);
            break;
        case ["summary", var db]:
            foreach (var row in HuntDataset.Summary(db)) Console.WriteLine(row);
            break;
        case ["check", var model]:
            var loaded = ReadModel(model);
            var usage = loaded.Model switch
            {
                HuntLossModel.Routes => "exit-ranking",
                HuntLossModel.Targets => "target-ranking",
                HuntLossModel.Adds => "target-additional-pursuit",
                HuntLossModel.PullModel => "pull-wait-failure",
                HuntLossModel.ShiftModel => "pull-shift-failure",
                HuntCapacity.Family => "additional-threat-shadow",
                FinishForecast.Family => "finish-shadow",
                PatrolDecision.RouteLossFamily => "retreat-route-loss-shadow",
                ClearanceChoice.Family => "patrol-clearance-shadow",
                PatrolInput.Family => "patrol-contact-shadow",
                AreaForecast.Payoff => "area-first-kill-shadow",
                AreaForecast.Family => "area-visit-shadow",
                CycleForecast.Family => "cycle-efficiency-shadow",
                RetainedApproach.Family => "switch-risk-shadow",
                ApproachTrace.Family => "approach-delay",
                ReturnForecast.Family => "return-delay",
                RespawnForecast.Family => "respawn-15s",
                PlaceDecision.Family => "target-place-history",
                LegDecision.Family => "retreat-next-leg",
                TrailDecision.Family => "trail-first-leg",
                PackForecast.Family => "pack-shadow",
                HuntLossModel.PressureModel or HuntLossModel.SupportModel => "pressure-estimate",
                _ => "shadow-only"
            };
            Console.WriteLine($"{usage} {loaded.Model} revision={loaded.Revision} train={loaded.Train} validation={loaded.Validation}");
            break;
        case ["verify", var data, var customer, var candidate, .. var reservedArgs] when reservedArgs.Length<=1:
            var expected=HuntDataset.VerifyModel(data,customer,candidate,reservedArgs.SingleOrDefault());
            Console.WriteLine($"reproduced={expected.Revision} validation={expected.Validation} Brier={expected.Brier:F6} baseline={expected.Baseline:F6}");
            break;
        case ["review", var observations, var released]:
            var reviews = HuntDataset.ReviewShadow(observations,ReadModel(released));
            Console.WriteLine(JsonSerializer.Serialize(reviews,new JsonSerializerOptions { WriteIndented = true }));
            break;
        case ["compare-customers",var observationsDb,var baselinePath,var candidatePath]:
            var comparison=HuntDataset.CompareCustomers(observationsDb,ReadModel(baselinePath),ReadModel(candidatePath));
            Console.WriteLine(JsonSerializer.Serialize(comparison,new JsonSerializerOptions { WriteIndented=true }));
            return comparison.Consistent ? 0 : 3;
        case ["compare", var fresh, var alias, var oldPath, var newPath]:
            var current = ReadModel(oldPath);
            var next = ReadModel(newPath);
            var pairs = HuntDataset.Compare(fresh,alias,current,next);
            var overall = pairs.Single(r => r.Phase == "*");
            var improved = overall.Brier < overall.Baseline;
            Console.WriteLine(JsonSerializer.Serialize(new { Current=current.Revision, Candidate=next.Revision,
                Improved=improved, Rows=pairs },new JsonSerializerOptions { WriteIndented = true }));
            return improved ? 0 : 3;
        case ["train-inbox",_,_,_,_] :
        case ["preview-inbox" or "import-inbox" or "readiness-inbox",_,_]:
        {
            bool training=args[0]=="train-inbox";
            bool readiness = args[0] == "readiness-inbox";
            bool preview = readiness || args[0]=="preview-inbox";
            var folder=training?args[1]:args[2];
            var dataset=training?Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".db"):args[1];
            if (training && Path.GetRelativePath(folder,args[4]).Split(Path.DirectorySeparatorChar)[0]!="..")
                throw new InvalidDataException("Keep the training directory outside the inbox");
            var directories=new DirectoryInfo(folder).EnumerateDirectories().OrderBy(d=>d.Name,StringComparer.Ordinal).ToArray();
            if (directories.Length==0 || directories.Any(d=>d.Attributes.HasFlag(FileAttributes.ReparsePoint)) ||
                directories.Select(d=>d.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=directories.Length)
                throw new InvalidDataException("Expected distinct customer directories");
            using var area=preview || training ? new HuntDataset.PreviewArea(dataset):null;
            var destination=area?.Database??dataset;
            var owners=HuntDataset.CustomerAliases(destination);
            int errors=0;
            foreach(var directory in directories)
            {
                var source=directory.Name;
                var files=directory.EnumerateFiles().Where(f=>f.Name.EndsWith(".db",StringComparison.OrdinalIgnoreCase) ||
                    f.Name.EndsWith(".jsonl.gz",StringComparison.OrdinalIgnoreCase)).OrderBy(f=>f.Name,StringComparer.Ordinal).ToArray();
                if(files.Length==0 || owners.TryGetValue(source,out var owner) && owner!=source)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new {Source=source,Rejected="Empty folder or inconsistent alias"}));
                    errors++;
                    continue;
                }
                foreach(var file in files)
                {
                    try
                    {
                        if(file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                            file.FullName.Equals(Path.GetFullPath(dataset),StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Expected a separate regular file");
                        var batch=HuntDataset.Ingest(destination,source,file.FullName,false,true);
                        Console.WriteLine(JsonSerializer.Serialize(new {Source=source,File=file.Name,Preview=preview,Training=training,Batch=batch}));
                    }
                    catch(Exception error)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new {Source=source,File=file.Name,Rejected=error.Message}));
                        errors++;
                    }
                }
            }
            if (errors!=0) return 1;
            if (readiness)
            {
                foreach (var row in HuntDataset.Readiness(destination))
                    Console.WriteLine(JsonSerializer.Serialize(row));
            }
            if (training)
            {
                var round=HuntDataset.TrainSeries(destination,args[2],args[3],args[4],rejectRepeat:true);
                Console.WriteLine(JsonSerializer.Serialize(new {Round=Path.GetFullPath(args[4]),round.Snapshot,
                    round.Training,round.Validation,round.Reserved,round.Results}));
                return round.Results.Any(r=>r.Status=="candidate")?0:3;
            }
            return 0;
        }
        case ["import" or "preview", var dataset, var source, .. var files] when files.Length > 0:
        {
            var preview = args[0]=="preview";
            var errors = 0;
            var paths = files.SelectMany(path => Directory.Exists(path)
                ? Directory.EnumerateFiles(path).Where(f => (f.EndsWith(".jsonl.gz",StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".db",StringComparison.OrdinalIgnoreCase)) &&
                    !Path.GetFullPath(f).Equals(Path.GetFullPath(dataset),StringComparison.OrdinalIgnoreCase))
                : new[]{path}).Order(StringComparer.Ordinal).ToArray();
            if (paths.Length==0) throw new InvalidDataException("No supported files");
            using var area=preview ? new HuntDataset.PreviewArea(dataset) : null;
            foreach (var file in paths)
            {
                try
                {
                    if (Path.GetFullPath(file).Equals(Path.GetFullPath(dataset),StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Use a separate dataset file");
                    var stats = HuntDataset.Ingest(area?.Database ?? dataset, source, file,false);
                    Console.WriteLine(JsonSerializer.Serialize(new { File=Path.GetFileName(file),Preview=preview,
                        Format=file.EndsWith(".db",StringComparison.OrdinalIgnoreCase) ? "sqlite-v3" : "jsonl-v3",
                        From=DateTimeOffset.FromUnixTimeMilliseconds(stats.FirstMs),
                        To=DateTimeOffset.FromUnixTimeMilliseconds(stats.LastMs), Batch=stats }));
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(JsonSerializer.Serialize(new { File=Path.GetFileName(file),Rejected=error.Message }));
                    errors++;
                }
            }
            return errors>0 ? 1 : 0;
        }
        case ["train-switch-risk" or "train-health" or "train-environment-health" or "train" or "train-environment" or "train-exits" or "train-retreats" or "train-targets" or "train-adds" or "train-waits" or "train-shifts" or "train-route-loss" or "train-clearance" or "train-patrols" or "train-area-payoff" or "train-areas" or "train-cycles" or "train-approaches" or "train-returns" or "train-respawns" or "train-places" or "train-legs" or "train-trails" or "train-packs" or "train-finishes" or "train-capacity" or "train-pressure" or "train-support", var input, var heldOut, var output]:
            HuntDataset.CheckPartitions(input, strict: args[0] == "train-switch-risk");
            var report = HuntDataset.Train(input, heldOut,args[0] switch
            {
                "train-exits" => HuntLossModel.Routes,
                "train-retreats" => HuntLossModel.Retreats,
                "train-targets" => HuntLossModel.Targets,
                "train-adds" => HuntLossModel.Adds,
                "train-waits" => HuntLossModel.PullModel,
                "train-shifts" => HuntLossModel.ShiftModel,
                "train-route-loss" => PatrolDecision.RouteLossFamily,
                "train-clearance" => ClearanceChoice.Family,
                "train-patrols" => PatrolInput.Family,
                "train-area-payoff" => AreaForecast.Payoff,
                "train-areas" => AreaForecast.Family,
                "train-cycles" => CycleForecast.Family,
                "train-switch-risk" => RetainedApproach.Family,
                "train-approaches" => ApproachTrace.Family,
                "train-returns" => ReturnForecast.Family,
                "train-respawns" => RespawnForecast.Family,
                "train-places" => PlaceDecision.Family,
                "train-legs" => LegDecision.Family,
                "train-trails" => TrailDecision.Family,
                "train-packs" => PackForecast.Family,
                "train-finishes" => FinishForecast.Family,
                "train-capacity" => HuntCapacity.Family,
                "train-pressure" => HuntLossModel.PressureModel,
                "train-support" => HuntLossModel.SupportModel,
                "train-environment" or "train-environment-health" => HuntLossModel.EnvironmentModel,
                _ => HuntLossModel.Basic
            },weights:w=>Console.WriteLine(JsonSerializer.Serialize(w)), healthBands:args[0] is "train-health" or "train-environment-health");
            using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
                System.Text.Json.JsonSerializer.Serialize(stream, report);
            Console.WriteLine($"train={report.Train} validation={report.Validation} unknown={report.Unknown} Brier={report.Brier:F4} baseline={report.Baseline:F4} candidate only");
            break;
        default:
            Console.Error.WriteLine("switch-trial-summary <dataset.db> <model.json>\nswitch-trials <dataset.db> <model.json>\nswitch-effects <dataset.db> <model.json>\nswitch-advice <dataset.db> <model.json>\nswitch-validate <dataset.db> <held-out-customer>\nswitch-compare <dataset.db>\nretain-cost <dataset.db>\nswitch-cost <dataset.db>\napproach-chains <dataset.db>\napproach-validate <dataset.db> <held-out-customer>\napproach-success <single-source.db>\napproach-compare <single-source.db>\napproach-contacts <dataset.db>\nreadiness-inbox <dataset.db> <customer-root>\nreadiness <dataset.db>\nsurvey-compare <single-source.db>\nsurvey-cost <workers-root>\ntrain-inbox <customer-root> <validation> <final-test> <series-root/new-round>\npreview-inbox|import-inbox <dataset.db> <customer-root>\ncollection-plan <private-dir> <model-name> [1..100]\ncoverage <dataset.db> <model-name>\ntrain-series <dataset.db> <validation> <final-test> <series-root/new-round>\ntrain-all <dataset.db> <validation> <final-test> <new-private-dir>\nverify-transition <previous.json> <current.json> <training-root> [rollback-source.json]\nimpact <customer-alias> <training-root> <release-root>\nreplay <private-dir> <model-name> [1..50]\nstage-selected <series-round> <new-trial-root> <model> [more-models...]\nstage-upgrade <private-dir> <model-name> <hunt-release.json> <previous-private-dir> <new-trial-dir>\nstage <private-dir> <model-name> <new-trial-dir>\npreview|import <dataset.db> <customer-alias> <folder|backup.db|hunt.jsonl.gz> [...]\nbatches <dataset.db>\npreview-undo <dataset.db> <batch-id> [model-name]\nundo <dataset.db> <batch-id>\nexclude <dataset.db> <customer-alias> <new.db>\nsafe-time-evidence <hunt-release.json> <training-root> <after.db>\nsafe-time <dataset.db> <retreat-model.json> <pressure-model.json>\ncycle-impact <dataset.db> <cycle-model.json>\ntrain-route-loss <dataset.db> <validation> <output.json>\ntrain-clearance <dataset.db> <validation> <output.json>\ntrain-patrols <dataset.db> <validation> <output.json>\nclearance-evidence <hunt-release.json> <training-root> <after.db>\nclearance-trials <dataset.db> <model.json>\nclearance-effect <dataset.db> <model.json>\nclearance-impact <dataset.db>\nclearance-costs <dataset.db>\npatrol-impact <dataset.db>\npatrol-costs <dataset.db>\nescape-evidence <hunt-release.json> <training-root> <after.db>\nescape-follow <dataset.db>\nescape-follow <dataset.db>\nescape-trials <dataset.db> <route-model.json>\nescape-advice-summary <dataset.db> <route-model.json>\nescape-advice <dataset.db> <route-model.json>\nroute-evidence <hunt-release.json> <training-root> <after.db>\nretreat-compare-summary <dataset.db>\nretreat-compare <dataset.db>\nretreat-preview <dataset.db>\nfight-rates <frames.db|export.jsonl.gz>\nretreat-routes <dataset.db>\npatrol-combat-summary <dataset.db>\npatrol-combat <dataset.db>\npatrols <dataset.db>\narea-evidence <hunt-release.json> <training-root> <after.db>\narea-trials <dataset.db> <area-model.json>\ncycle-trials <dataset.db> <cycle-model.json>\nsequence-review <dataset.db> <sequence-model.json> <private-index.json>\nsummary|areas|approach-cycles|filtered-targets|approaches|return-choices|returns|respawn-actions|respawns|places|legs|retreats|targets|adds|skills|combos|pulls|waits|shifts|capacity|finishes|chains|packs|formations|surveys|pressure|cycles|efficiency|performance <dataset.db>\nfield-review <hunt-release.json> <training-root> <before.db> <after.db> [low-risk-threshold]\nsequence-field <sequence-release.json> <before.db> <after.db>\nfield-compare <before.db> <after.db>\ntrain-switch-risk|train-health|train-environment-health|train|train-environment|train-exits|train-retreats|train-targets|train-adds|train-waits|train-shifts|train-area-payoff|train-areas|train-cycles|train-approaches|train-returns|train-respawns|train-places|train-legs|train-trails|train-capacity|train-finishes|train-packs|train-pressure|train-support <dataset.db> <held-out-customer> <new-candidate.json>\ncheck <candidate.json>\nverify <dataset.db> <held-out-customer> <candidate.json> [final-test]\nreview <new-observations.db> <released-model.json>\ncompare-customers <fresh.db> <current.json> <candidate.json>\ncompare <fresh.db> <customer> <current.json> <candidate.json>");
            return 2;
    }
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
