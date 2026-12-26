using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static void VerifyPacks(string root,HuntTrainingFrame seed,string file,Action<HuntTrainingFrame[]> write)
    {
        var a=new HuntUnit(1,111,14,0,true,true,2,0,0) {ThreatSide="player",Health=100,Maximum=100};
        var b=a with {Token=2,Entry=222,Health=1000,Maximum=1000};
        HuntTrainingFrame[] Example(string outcome)
        {
            var second=b with {X=outcome=="limited"?8:3};
            var first=seed with {Run=Guid.NewGuid(),Battle=Guid.NewGuid(),Seq=1,At=10000,Publication=10,
                SurveyVersion=9,SurveyAgeMs=0,SurveyComplete=true,Threats=2,Visible=2,Target=1,Engaged=1,
                Intended=1,Units=[a,second],X=0,Y=0,Z=0,Health=100,MaxHealth=100,Phase="Fight",Combat=true};
            var skill=new HuntSkill(first.Battle!.Value,1,1,999,"priority","confirmed",true,0,0,200,120,2,6,2,false,false);
            var end=first with {Seq=2,At=12000,Publication=20,SurveyVersion=19,Skills=[skill],
                Units=[a with {Health=94},second with {Health=outcome=="limited"?990:940}],Health=98};
            return [first,outcome switch
            {
                "repeated"=>end with {SurveyVersion=9},
                "beforeWorld"=>end with {SurveyVersion=10},
                "lost"=>end with {Health=85},
                "death"=>end with {Health=0,Life="Dead"},
                "partial"=>end with {SurveyComplete=false,Units=[a with {Health=null,Maximum=null},b with {Health=null,Maximum=null}]},
                "changed"=>end with {Units=[a,b with {Token=3}]},
                "scale"=>end with {Units=[a,b with {Maximum=1001}]},
                "gap"=>end with {Seq=3},
                "newBattle"=>end with {Battle=Guid.NewGuid()},
                "mixed"=>end with {Skills=[skill with {Mixed=true}]},
                _=>end
            }];
        }
        var db=Path.Combine(root,"packs.db");
        foreach (var alias in new[]{"A","B"})
        {
            write(Enumerable.Range(0,50).SelectMany(i=>Example(i%2==0?"multiple":"limited")).ToArray());
            HuntDataset.Import(db,alias,file);
        }
        var result=HuntDataset.Train(db,"B",PackForecast.Family,requireVariation:true);
        var model=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result)),PackForecast.Family)!;
        Check(model is {Train:50,Validation:50} && HuntDataset.Packs(db).Single(x=>x.Group.Customer=="A" &&
            x.Group.Reason=="multiple") is {Cases:25,Damaged:50,TotalLoss:300,Group.FeedbackSpell:999},
            "two different maximum health scales, normalized drops and distinct held out customer");
        var validationRuns=new HashSet<Guid>();
        var sources=new Dictionary<string,HuntOrigin>();
        void Customer(string path,string owner,int good,int bad,bool reverse=false)
        {
            var items=new List<HuntTrainingFrame>();
            if (!sources.TryGetValue(owner,out var source))
                sources.Add(owner,source=new(Guid.NewGuid(),Guid.NewGuid(),"1.0.42.1225"));
            for (var i=0;i<good+bad;i++)
            {
                var pair=Example(i<good?"multiple":"limited");
                if (reverse)
                    pair=pair.Select(f=>f with {Units=[f.Units![0],f.Units[1] with {X=i<good?8:3}]}).ToArray();
                if (owner=="validation") validationRuns.Add(pair[0].Run);
                items.AddRange(pair.Select(f=>f with {Origin=source}));
            }
            write(items.ToArray());
            HuntDataset.Import(path,owner,file);
            if (Path.GetFileName(path)=="collect.db" && Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} export)
                File.Copy(file,Path.Combine(export,"collect-"+owner+".jsonl.gz"));
        }
        var combos=Path.Combine(root,"combo.db");
        var sequences=new List<HuntTrainingFrame>();
        foreach (var scenario in new[]{"hit","heal","mixed","retry","overlap","gap","missing","tail","batch","token","unknown"})
        {
            var sample=Example("multiple");
            var second=sample[1].Skills![0] with {PlayerLossPercent=2,TargetLossPercent=scenario=="heal"?-4:6,
                Mixed=scenario=="mixed",Retries=scenario=="retry"?1:0,Token=scenario=="token"?2:1,
                Step=scenario=="missing"?2:1};
            var start=second with {Token=1,Step=0,Spell=2764,Purpose="openingThrow",OffsetMs=0,
                FeedbackMs=scenario=="overlap"?250:100,Mixed=false,Retries=0};
            var f=sample[1] with {Skills=scenario=="batch"?[start,second]:[second],
                Pressure=new(2,0,0,0,0,1000,5,12),Seq=scenario=="gap"?3:2};
            if (scenario!="batch") sequences.Add(sample[0] with {Skills=[start]});
            sequences.Add(f);
            if (scenario=="unknown")
                sequences.Add(f with {At=13000,Seq=3,Publication=25,Skills=null,Health=null,MaxHealth=null,Pressure=null});
            if (scenario!="tail")
                sequences.Add(f with {Seq=scenario=="unknown"?4:f.Seq+1,At=16000,Publication=30,
                    Skills=null,Health=scenario=="hit"?80:98,Pressure=null});
        }
        write(sequences.ToArray());
        HuntDataset.Import(combos,"actor",file);
        var comboRows=HuntDataset.Combos(combos).ToArray();
        Check(comboRows.Any(x=>x.MissingPrevious==1 && x.Key.Band=="loss=high targetDrop=unknown") &&
            comboRows.Sum(x=>x.Starts)==11 && comboRows.Sum(x=>x.MissingPrevious)==3 &&
            comboRows.Single(x=>x.Key.Previous==2764) is {Pairs:8,Clean:5,Uncertain:3,Measured:5,
                Key.Band:"loss=high targetDrop=fast",MeanSecondTargetLossPercent:4,MeanSecondPlayerLossPercent:2,
                RiskKnown:7,Adverse:1,RiskUnknown:1,CleanAdverse:1,CleanRiskKnown:4},
            "adjacent steps, pressure bands, observed net changes and independent follow-up risk");
        var seqModel=Path.Combine(root,"combo-model.json");
        var seqIndex=Path.Combine(root,"combo-index.json");
        File.WriteAllText(seqModel,"{\"Version\":\"combat-sequence-v1\",\"Samples\":4}");
        var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(seqModel)));
        var firstBattle=sequences[0].Battle!.Value;
        var indexEvidence=new HuntDataset.SequenceIndex("private-sequence-v1",digest,[
            new(firstBattle,0,0,2764,false,false,0),new(firstBattle,1,200,999,false,false,1),
            new(sequences[3].Battle!.Value,0,50,2764,false,true,0),new(Guid.NewGuid(),0,0,2764,false,true,0)]);
        File.WriteAllText(seqIndex,JsonSerializer.Serialize(indexEvidence));
        var reviewLinks=HuntDataset.ReviewSequences(combos,seqModel,seqIndex);
        Check(reviewLinks is {ModelOnly:1,HuntOnly:19,Conflicts:1,Confirmed:2,MatchedPrefixes:1,HoldoutSteps:0} &&
            reviewLinks.Groups.Single(x=>x.Key.Sequence=="train-prefix") is {CleanAdverse:1},
            "link exact model steps to hunt risk while separating missing and conflicting evidence");
        File.AppendAllText(seqModel," ");
        try { HuntDataset.ReviewSequences(combos,seqModel,seqIndex); throw new Exception("wrong model digest"); }
        catch (InvalidDataException) { }
        var balancedDb=Path.Combine(root,"balanced.db");
        Customer(balancedDb,"long-run",120,30);
        Customer(balancedDb,"short-run",20,30);
        Customer(balancedDb,"validation",32,32);
        Customer(balancedDb,"reserved",32,32);
        Check(HuntDataset.Coverage(balancedDb,PackForecast.Family).Any(r=>
            r.StartsWith("long-run ") && r.Contains("sceneShare=0.457317")),
            "scene share uses all labelled observations before training split");
        var folder=Path.Combine(root,"balanced-training");
        var training=HuntDataset.TrainAll(balancedDb,"validation","reserved",folder);
        var candidate=training.Results.Single(r=>r.Model==PackForecast.Family);
        Check(candidate is {Train:100,Validation:64,Status:"candidate",Weights:
            {Raw:200,RawLosses:60,Effective:100,EffectiveLosses:60,EventRate:.3,Sources.Length:2}} &&
            Math.Abs(candidate.Weights.CustomerRate!.Value-.4)<1e-8 &&
            candidate.Weights.Sources.Single(s=>s.Customer=="long-run") is {Effective:50,CappedKeys:1},
            "balance per key without changing unique evidence or validation");
        Check(candidate.Collection is {Fallback:0,DistinctPredictions:2,ValidationAdverse:32,Issues.Length:0} &&
            training.Results.All(x=>x.Collection!=null && x.Collection.TrainingUnknown+x.Collection.ValidationUnknown==x.Unknown),
            "collection guidance uses validation only and covers empty tasks");
        var replay=HuntDataset.ReplayValidation(folder,PackForecast.Family,4);
        Check(replay is {Labelled:64,Fallback:0,Scenes:2,Cases.Length:4} && replay.Version==candidate.Revision &&
            replay.Cases.All(c=>validationRuns.Contains(c.Run) && c.Context.Length==2 &&
                c.Context[0].OffsetMs==0 && c.Context[1].OffsetMs==2000 && !c.Fallback) &&
            replay.Cases.Select(c=>c.SquaredError).SequenceEqual(replay.Cases.Select(c=>c.SquaredError).OrderDescending()) &&
            !Directory.GetFiles(folder,"validated-*").Any(),"validation replay must not reveal final customer or issue receipts");
        try { HuntDataset.ReplayValidation(folder,PackForecast.Family,51); throw new Exception("unbounded replay"); }
        catch (ArgumentOutOfRangeException) { }
        var collectionDb=Path.Combine(root,"collect.db");
        Customer(collectionDb,"long-run",7,21);
        Customer(collectionDb,"short-run",12,0);
        Customer(collectionDb,"validation",9,0);
        Customer(collectionDb,"reserved",40,40);
        foreach(var alias in new[]{"long-run","validation","reserved"})
        {
            write(Example("gap").Select(f=>f with {Origin=sources[alias]}).ToArray());
            HuntDataset.Import(collectionDb,alias,file);
            if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} export)
                File.Copy(file,Path.Combine(export,"gap-"+alias+".jsonl.gz"));
        }
        var planFolder=Path.Combine(root,"collect-round");
        HuntDataset.TrainAll(collectionDb,"validation","reserved",planFolder);
        var plan=HuntDataset.PlanCollection(planFolder,PackForecast.Family,10);
        Check(plan is {Status:"insufficient",MinimumSupport:20,Training:40,Validation:9,
            TrainingUnknown:42,ValidationUnknown:11,MissingKeys:1,UncheckedKeys:1,UnknownScenes:1} &&
            plan.MissingTraining.Single() is {Validation:9,RawTrain:19,EffectiveTrain:19,Shortfall:1,Sources.Length:2} &&
            plan.MissingValidation.Single() is {EffectiveTrain:21,Shortfall:0,Validation:0} &&
            plan.Incomplete.Single() is {Training:42,Validation:11} &&
            !JsonSerializer.Serialize(plan).Contains("reserved") &&
            !Directory.GetFiles(planFolder,"validated-*").Any(),"collection plan isolates all three gaps from final test evidence");
        Check(HuntDataset.PlanCollection(folder,PackForecast.Family,1) is
            {Status:"candidate",MissingKeys:0,UncheckedKeys:0,UnknownScenes:1},"fully covered validation");
        var manifestPath=Path.Combine(planFolder,"private-training.json");
        File.WriteAllText(manifestPath,File.ReadAllText(manifestPath).Replace("insufficient","candidate"));
        try {HuntDataset.PlanCollection(planFolder,PackForecast.Family,10);throw new Exception("changed collection evidence");}
        catch(InvalidDataException ex) when(ex.Message=="Candidate differs from the reproduced model") {}
        var replica=Path.Combine(root,"reordered.db");
        Customer(replica,"reserved",32,32);
        Customer(replica,"short-run",20,30);
        Customer(replica,"long-run",120,30);
        Customer(replica,"validation",32,32);
        var newBytes=JsonSerializer.SerializeToUtf8Bytes(HuntDataset.Train(replica,"validation",PackForecast.Family,"reserved"));
        Check(File.ReadAllBytes(Path.Combine(folder,PackForecast.Family+".json")).SequenceEqual(newBytes),
            "same model bytes independent of random session identifiers and customer order");
        var oldFile=Path.Combine(root,"legacy-order.json");
        File.WriteAllBytes(oldFile,JsonSerializer.SerializeToUtf8Bytes(HuntDataset.Train(replica,"validation",
            PackForecast.Family,"reserved",legacyOrder:true)));
        Check(HuntDataset.VerifyModel(replica,"validation",oldFile,"reserved").Train==100,"legacy verify");
        File.AppendAllText(oldFile," ");
        try { HuntDataset.VerifyModel(replica,"validation",oldFile,"reserved"); throw new Exception("modified bytes"); }
        catch (InvalidDataException) { }
        var collision=Path.Combine(root,"collision.db");
        var repeated=Example("multiple");
        write(repeated);
        HuntDataset.Import(collision,"first",file);
        var otherRun=Guid.NewGuid();
        write(repeated.Select(x=>x with {Run=otherRun,Battle=null}).ToArray());
        HuntDataset.Import(collision,"second",file);
        try { HuntDataset.CheckPartitions(collision); throw new Exception("skill battle escaped split check"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("Shared battle")) { }

        var selection=Path.Combine(root,"selected-series","one");
        HuntDataset.TrainSeries(balancedDb,"validation","reserved",selection);
        var selectedOutput=Path.Combine(root,"selected-trials");
        try
        {
            HuntDataset.StageSelected(selection,selectedOutput,[PackForecast.Family,AreaForecast.Payoff]);
            throw new Exception("invalid shortlist");
        }
        catch(InvalidDataException) {}
        Check(!File.Exists(Path.Combine(selection,"private-final-started.txt")),"failed preflight preserves holdout");
        var selected=HuntDataset.StageSelected(selection,selectedOutput,[PackForecast.Family]);
        Check(selected.Single().Trial!=null && File.Exists(Path.Combine(selectedOutput,"results.json")),
            "fixed selection produces a trial and report");
        try
        {
            HuntDataset.StageSelected(selection,selectedOutput+"-other",[PackForecast.Family,PackForecast.Family]);
            throw new Exception("duplicate shortlist");
        }
        catch(InvalidDataException) {}
        var history=Path.Combine(root,"series");
        var one=Path.Combine(history,"one");
        var two=Path.Combine(history,"two");
        var three=Path.Combine(history,"three");
        var startSeries=HuntDataset.TrainSeries(balancedDb,"validation","reserved",one);
        var follow=HuntDataset.TrainSeries(replica,"validation","reserved",two);
        Check(startSeries.Series!=null && startSeries.Series==follow.Series && follow.History?.Length==1,
            "unseen final customer may be held back across candidate rounds");
        HuntDataset.Stage(two,PackForecast.Family,Path.Combine(root,"series-trial"));
        try { HuntDataset.Stage(one,PackForecast.Family,three); throw new Exception("reused test"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("overlaps previous round")) { }
        try { HuntDataset.TrainSeries(replica,"validation","reserved",three); throw new Exception("reused holdout"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("overlaps previous round")) { }
        try { HuntDataset.TrainSeries(replica,"reserved","validation",three); throw new Exception("swapped holdout"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("overlaps previous round")) { }
        Check(!Directory.Exists(three),"failed history produces no candidate");
        var cleanDb=Path.Combine(root,"clean-series.db");
        Customer(cleanDb,"long-run",30,30);
        Customer(cleanDb,"validation",30,30);
        Customer(cleanDb,"new-person",30,30);
        HuntDataset.TrainSeries(cleanDb,"validation","new-person",three);
        Check(File.Exists(Path.Combine(three,"private-training.json")),"fresh final customer accepted");
        var failing=Path.Combine(root,"failed-series.db");
        Customer(failing,"long-run",30,30);
        Customer(failing,"validation",30,30);
        Customer(failing,"inverted",30,30,true);
        var rejected=Path.Combine(history,"rejected");
        HuntDataset.TrainSeries(failing,"validation","inverted",rejected);
        try { HuntDataset.Stage(rejected,PackForecast.Family,Path.Combine(root,"fail-test")); throw new Exception("bad final"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("Final test needs")) { }
        try { HuntDataset.TrainSeries(failing,"validation","inverted",Path.Combine(history,"repeat")); throw new Exception("exposed"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("overlaps previous round")) { }
        File.Move(Path.Combine(rejected,"private-final-started.txt"),Path.Combine(rejected,"hidden.txt"));
        try { HuntDataset.TrainSeries(failing,"validation","inverted",Path.Combine(history,"missing")); throw new Exception("missing marker"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("registered round")) { }
        var destination=folder+"-trial";
        var trialReport=HuntDataset.Stage(folder,PackForecast.Family,destination);
        Check(trialReport is {Training:100,FinalTest:64,Covered:64} &&
            Directory.GetFiles(destination).All(p=>!File.ReadAllText(p).Contains("long-run")),
            "private customer weights must never ship");
        var manifest=Path.Combine(folder,"private-training.json");
        var releaseRoot=Path.Combine(root,"releases");
        Directory.CreateDirectory(releaseRoot);
        var proof=Path.Combine(folder,"validated-"+PackForecast.Family+".sha256");
        var archive=Path.Combine(releaseRoot,"bundle.zip");
        File.WriteAllText(archive,"package");
        string Hash(string path)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        var trialFile=Path.Combine(destination,"trial.json");
        var releaseFile=Path.Combine(releaseRoot,"hunt-release.json");
        var item=new HuntDataset.ReleaseEntry("Pack",PackForecast.Family,trialReport.Version,Hash(trialFile),
            File.ReadAllText(trialFile));
        var release=new HuntDataset.ReleaseReceipt(1,"1.0.42.1225","bundle.zip",Hash(archive),DateTimeOffset.UtcNow,[item]);
        File.WriteAllText(releaseFile,JsonSerializer.Serialize(release));
        Check(trialReport.Round==Hash(manifest) && trialReport.TrainingClasses.SequenceEqual([(int)seed.ClassId]) &&
            trialReport.TestedClasses.SequenceEqual(trialReport.TrainingClasses) &&
            trialReport.ModelSha256==Hash(Path.Combine(destination,PackForecast.Family+".json")) &&
            File.ReadAllText(proof)==Hash(trialFile),"trial metadata identifies model and private evidence");
        HuntDataset.ImpactReport Find(string alias)=>HuntDataset.Impact(alias,folder,releaseRoot);
        Check(Find("long-run").Results.Single() is
            {Role:"training",Effective:50,ArchiveStatus:"verified",Batches.Length:1} &&
            Find("validation").Results.Single().Role=="validation" &&
            Find("reserved").Results.Single().Role=="final-test" && Find("unrelated").Results.Length==0,
            "look up released model and distinguish participation by customer");
        using var trialStream=File.OpenRead(Path.Combine(destination,PackForecast.Family+".json"));
        var deployed=HuntLossModel.Load(trialStream,PackForecast.Family)!;
        void UpgradeTest(string name,int count,bool success=false)
        {
            var input=Path.Combine(root,name+".db");
            var round=Path.Combine(root,name+"-private");
            var output=Path.Combine(root,name+"-stage");
            Customer(input,"train-again",count,count);
            Customer(input,"check-again",32,32);
            Customer(input,name,32,32);
            HuntDataset.TrainAll(input,"check-again",name,round);
            HuntDataset.UpgradeReview? review=null;
            HuntDataset.TrialModel Attempt()=>HuntDataset.StageUpgrade(round,PackForecast.Family,releaseFile,
                folder,output,x=>review=x);
            if (success)
            {
                var upgraded=Attempt();
                Check(upgraded.Upgrade is {Improved:true,All.Events:64,Matched.Events:64,LostCoverage:0} evidence &&
                    evidence.PreviousVersion==trialReport.Version && review?.Scenes.Sum(s=>s.Scores.Events)==64 &&
                    File.ReadAllText(Path.Combine(round,"validated-"+PackForecast.Family+".sha256"))==
                    Hash(Path.Combine(output,"trial.json")) && Directory.GetFiles(output).Length==2 &&
                    !File.ReadAllText(Path.Combine(output,"trial.json")).Contains(name),"private paired upgrade");
                return;
            }
            try { Attempt(); throw new Exception("invalid upgrade released"); }
            catch (InvalidDataException e) when (e.Message.Contains(name=="weaker"?"must improve":"overlaps")) { }
            Check(!Directory.Exists(output) && !File.Exists(Path.Combine(round,"validated-"+PackForecast.Family+".sha256")),
                "no upgrade proof after failure");
            if (name=="weaker")
            {
                Check(review is {Evidence.Improved:false},"rejected upgrade retains paired errors");
                try { HuntDataset.Stage(round,PackForecast.Family,output); throw new Exception("bypass comparator"); }
                catch (InvalidDataException e) when (e.Message.Contains("stage-upgrade")) { }
            }
        }
        UpgradeTest("fresh-final",120,true);
        UpgradeTest("weaker",20);
        sources["renamed"]=sources["long-run"];
        UpgradeTest("renamed",120);
        UpgradeTest("reserved",120);
        var oldField=Path.Combine(root,"previous-field.db");
        var newField=Path.Combine(root,"current-field.db");
        var identity=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),release.Client);
        var activePolicy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,null)
            {PackModel=trialReport.Version};
        var firstTime=release.CreatedUtc.ToUnixTimeMilliseconds()+5000;
        HuntTrainingFrame[] Field(long at,HuntOrigin who,HuntPolicy policy,string outcome="multiple")
        {
            var data=Example(outcome);
            return data.Select((f,i)=>PackForecast.Score(f with {Origin=who,At=at+i*2000,Policy=policy,
                Mode="Adaptive",ConfirmedKills=0},deployed)).ToArray();
        }
        var oldIdentity=identity with {Client="1.0.41.1225"};
        var seqBefore=Path.Combine(root,"seq-before.db");
        var seqAfter=Path.Combine(root,"seq-after.db");
        var seqReceipt=Path.Combine(root,"sequence-release.json");
        var seqZip=Path.Combine(root,"seq.zip");
        File.WriteAllText(seqZip,"fixture");
        string seqHash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(seqZip)));
        var seqRelease=new HuntDataset.SequenceRelease(1,"candidate",identity.Client,new string('A',64),
            new string('B',64),"seq.zip",seqHash,DateTimeOffset.FromUnixTimeMilliseconds(firstTime-1));
        File.WriteAllText(seqReceipt,JsonSerializer.Serialize(seqRelease));
        write(Field(firstTime-15000,oldIdentity with {SequenceSha256=seqRelease.Current},activePolicy));
        HuntDataset.Import(seqBefore,"visit",file);
        var deployedRows=Field(firstTime,identity with {SequenceSha256=seqRelease.Selected},activePolicy);
        try { (deployedRows[0] with {Origin=identity with {SequenceSha256="bad"}}).Validate();
            throw new Exception("malformed sequence digest"); }
        catch (InvalidDataException) { }
        var submitted=deployedRows[1].Skills![0] with {Intervened=true,Sequence=new(1757,999,999,false,7,3,1)};
        deployedRows[1]=deployedRows[1] with {Skills=[submitted,
            submitted with {Step=2,Sequence=submitted.Sequence! with {StateChanged=true}},
            submitted with {Step=3,Sequence=submitted.Sequence! with {Local=7}},
            submitted with {Step=4,Retries=1},
            submitted with {Step=5,Spell=1757},
            submitted with {Step=6,Spell=6760,Sequence=new(1757,1757,6760,false,0,0,0){AdjacentDraw=true}},
            submitted with {Step=7,Spell=1757,Intervened=false,Sequence=new(1757,1757,1757,false,0,0,0){AdjacentDraw=true}},
            submitted with {Step=8,Spell=6760,Retries=1,Sequence=new(1757,1757,6760,false,0,0,0){AdjacentDraw=true}}]};
        write(deployedRows.Concat(Field(firstTime,identity,activePolicy))
            .Concat(Field(firstTime,identity with {SequenceSha256=seqRelease.Current},activePolicy)).ToArray());
        HuntDataset.Import(seqAfter,"visit",file);
        var linkedField=HuntDataset.SequenceField(seqReceipt,seqBefore,seqAfter);
        Check(linkedField is {Paired:1,NeedsReview:true} && linkedField.Results.Any(x=>x.Status=="unknownModel") &&
            linkedField.Results.Any(x=>x.Status=="otherModel") &&
            linkedField.Results.Single(x=>x.Status=="paired").After is {SequenceDecisions:8,SequenceSeedSupport:4,
                AdjacentTrials:2,AdjacentControls:1,AdjacentConfirmedTrials:1,
                SequenceIssuedChanges:5,SequenceConfirmedChanges:3,SequenceConfirmedWithSeed:1,
                SequenceChangedState:1,SequenceDiverged:1},"separate model support, issued and confirmed changes");
        Check(!(submitted with {Sequence=submitted.Sequence! with {Local=8}}).Valid(),"impossible local support");
        var repeatedField=Path.Combine(root,"seq-repeat.db");
        write([deployedRows[0] with {Skills=[submitted]},deployedRows[1]]);
        HuntDataset.Import(repeatedField,"visit",file);
        try { HuntDataset.Performance(repeatedField).ToArray(); throw new Exception("duplicated sequence feedback"); }
        catch (InvalidDataException) { }
        File.AppendAllText(seqZip,"modified");
        try { HuntDataset.SequenceField(seqReceipt,seqBefore,seqAfter); throw new Exception("wrong release"); }
        catch (InvalidDataException) { }
        write(Field(firstTime-15000,oldIdentity,activePolicy));
        HuntDataset.Import(oldField,"visit",file);
        write(Field(firstTime,identity,activePolicy,"lost")
            .Concat(Field(firstTime,identity with {Role=Guid.NewGuid()},activePolicy))
            .Concat(Field(firstTime-15000,identity with {Role=Guid.NewGuid()},activePolicy))
            .Concat(Field(firstTime,oldIdentity,activePolicy))
            .Concat(Field(firstTime,identity,activePolicy).Select(x=>x with {PackRisk=null,
                Policy=activePolicy with {PackModel="FFFFFFFFFFFFFFFF"}})).ToArray());
        HuntDataset.Import(newField,"visit",file);
        var audit=HuntDataset.FieldReview(releaseFile,folder,oldField,newField);
        Check(audit is {Paired:1,OtherClientGroups:1,NeedsReview:true} &&
            audit.Results.Single(x=>x.Status=="paired").Risks["Pack"] is
                {Labelled:1,Missed:1,LowRisk:1,Adverse:1,Examples.Count:1} &&
            audit.Results.Any(x=>x.Status=="beforeRelease") && audit.Results.Any(x=>x.Status=="noBaseline") &&
            audit.Results.Any(x=>x.Status=="versionMismatch"),"isolate model, time, owner and low-risk failure");
        var clearField=Path.Combine(root,"clear-field.db");
        write(Field(firstTime,identity,activePolicy));
        HuntDataset.Import(clearField,"visit",file);
        var sparse=HuntDataset.FieldReview(releaseFile,folder,oldField,clearField);
        Check(sparse is {Paired:1,NeedsReview:true,Results:[{Status:"paired",PolicySwitchesChanged:false,Change.KillsPerHour:0}]} &&
            sparse.Results.Single().Risks["Pack"].Calibration.Reasons.Contains("fewLabels"),
            "one clean prediction does not establish field performance");
        var enough=Path.Combine(root,"field-balanced.db");
        IEnumerable<HuntTrainingFrame> Continuous(int i,bool falseAlarm)
        {
            bool limited=!falseAlarm && i%2==1;
            var pair=Field(firstTime+i*12000,identity,activePolicy,limited?"limited":"multiple");
            for(int j=0;j<=4;j++)
            {
                var f=pair[j==0?0:1];
                yield return PackForecast.Score(f with {Seq=j+1,At=pair[0].At+2000*j,Publication=10+10*j,
                    SurveyVersion=9+10*j,Units=[a with {Health=100-6*j},
                    b with {X=limited||falseAlarm?8:3,Health=1000-(limited?10:60)*j}]},deployed);
            }
        }
        write(Enumerable.Range(0,10).SelectMany(i=>Continuous(i,false)).ToArray());
        HuntDataset.Import(enough,"visit",file);
        var balanced=HuntDataset.FieldReview(releaseFile,folder,oldField,enough);
        var good=balanced.Results.Single().Risks["Pack"];
        Check(!balanced.NeedsReview && good.Calibration is {LabelledRuns:10,BrierChange:<0,FalseAlarms:0} &&
            good.Calibration.Total.Labelled==40,"well-supported field pair "+JsonSerializer.Serialize(good));
        var alarm=Path.Combine(root,"false-alarms.db");
        write(Enumerable.Range(0,10).SelectMany(i=>Continuous(i,true)).ToArray());
        HuntDataset.Import(alarm,"visit",file);
        var worse=HuntDataset.FieldReview(releaseFile,folder,oldField,alarm);
        var risk=worse.Results.Single().Risks["Pack"];
        var alarmReview=HuntDataset.ReviewShadow(alarm,deployed).Single(r=>r.Phase=="*");
        Check(worse.NeedsReview && risk is {Missed:0,Calibration:{FalseAlarms:40,FalseAlarmFraction:1,
            FalseAlarmExamples.Count:5,BrierChange:>0}} && risk.Calibration.Reasons.Contains("noImprovement") &&
            alarmReview.Calibration?.FalseAlarms==40 && alarmReview.Brier==risk.Calibration.Total.Brier &&
            alarmReview.Baseline==risk.Calibration.Total.Baseline,"high risk overprediction "+JsonSerializer.Serialize(risk));
        var bands=new HuntDataset.RiskAudit(.5);
        foreach(var value in new[]{.25,.5,.749,.75}) bands.Add(seed,value,false);
        bands.Add(seed,.75,null);
        bands.Add(seed,.1,null);
        Check(bands.Bands.All(b=>b.Labelled==1) && bands.Total.Unknown==2 && bands.LabelledRuns==1 &&
            bands.Reasons.Contains("fewRuns") && bands.Reasons.Contains("manyUnknown") && bands.FalseAlarms==1,
            "calibration boundaries, gaps and run support");
        var hidden=new HuntDataset.RiskAudit(.5);
        for(int n=0;n<40;n++)
        {
            var observation=seed with {Run=Guid.NewGuid()};
            hidden.Add(observation,.75,false);
            hidden.Add(observation,.05,false);
            hidden.Add(observation,.05,false);
        }
        Check(hidden.BrierChange<0 && hidden.Reasons.SequenceEqual(["bandRegression"]),
            "detect regression hidden by aggregate improvement");
        var unconfirmed=new HuntDataset.RiskAudit(.5);
        unconfirmed.Add(seed,.95,null);
        Check(unconfirmed is {LabelledRuns:0,FalseAlarmFraction:null,BrierChange:null,Total.UnknownFraction:1},
            "no scores without observed outcome");
        write(Field(firstTime-10000,oldIdentity with {Client="1.0.40.1225"},activePolicy));
        HuntDataset.Import(oldField,"visit",file);
        Check(HuntDataset.FieldReview(releaseFile,folder,oldField,clearField).Results.Single() is
            {Status:"ambiguousBaseline",Change:null},"never cherry pick among baselines");
        var brokenField=Path.Combine(root,"broken-field.db");
        write(Field(firstTime,identity,activePolicy).Select(f=>f with {PackRisk=f.PackRisk! with {Risk=.98}}).ToArray());
        HuntDataset.Import(brokenField,"visit",file);
        try {HuntDataset.FieldReview(releaseFile,folder,oldField,brokenField); throw new Exception("false risk accepted");}
        catch (InvalidDataException) { }
        File.AppendAllText(archive,"changed");
        try {HuntDataset.FieldReview(releaseFile,folder,oldField,newField); throw new Exception("false package accepted");}
        catch (InvalidDataException) { }
        Check(Find("reserved").Results.Single().ArchiveStatus=="changed","changed release archive");
        File.Delete(archive);
        Check(Find("long-run").Results.Single().ArchiveStatus=="missing","missing release archive");
        File.WriteAllText(releaseFile,JsonSerializer.Serialize(release with {Models=[item with {TrialJson=item.TrialJson+" "}]}));
        try {Find("long-run"); throw new Exception("changed trial accepted");}
        catch (InvalidDataException) { }
        File.WriteAllText(releaseFile,JsonSerializer.Serialize(release));
        File.AppendAllText(proof,"x");
        Check(Find("unrelated").Unlinked==1,"missing proof is not a clean search");
        try {HuntDataset.Stage(folder,PackForecast.Family,folder+"-proof"); throw new Exception("changed proof accepted");}
        catch (InvalidDataException) { }
        File.WriteAllText(proof,Hash(trialFile));
        Check(HuntDataset.Stage(folder,PackForecast.Family,folder+"-repeat").Version==trialReport.Version,
            "repeat stage verifies identical private proof");
        var altered=training with {Results=training.Results.Select(r=>r==candidate ?
            r with {Weights=r.Weights! with {Raw=1}}:r).ToArray()};
        File.WriteAllText(manifest,JsonSerializer.Serialize(altered));
        try { HuntDataset.Stage(folder,PackForecast.Family,folder+"-wrong"); throw new Exception("unverified weights"); }
        catch (InvalidDataException) { }
        var reverseDb=Path.Combine(root,"reverse.db");
        Customer(reverseDb,"left",25,25,true);
        Customer(reverseDb,"right",25,25,true);
        var inverse=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
            HuntDataset.Train(reverseDb,"right",PackForecast.Family))),PackForecast.Family)!;
        var freshDb=Path.Combine(root,"fresh.db");
        Customer(freshDb,"big",40,40);
        Customer(freshDb,"small-1",5,5,true);
        Customer(freshDb,"small-2",5,5,true);
        var evaluation=HuntDataset.CompareCustomers(freshDb,inverse,model);
        Check(evaluation is {BothImproved:false,Customers:3,Labelled:100,ByEvent.Change:<0,ByCustomer.Change:>0}
            && evaluation.Regressions.SequenceEqual(["small-1","small-2"]),
            "one frequent customer's improvement must not hide two regressions");
        Check(evaluation is {MatchedCustomers:3,MatchedEvents:100,Consistent:false,Segments.Length:3},
            "common prediction coverage by customer");
        var agreement=HuntDataset.CompareCustomers(db,inverse,model);
        Check(agreement is {Consistent:true,MatchedEvents:100,Regressions.Length:0} &&
            agreement.Segments.All(s=>s.Phase.Contains("loss=unknown targetDrop=unknown")),
            "two customers with supported improvement and unknown pressure");
        var missing=inverse with {Buckets=new()};
        Check(HuntDataset.CompareCustomers(db,missing,model) is
            {BothImproved:true,MatchedEvents:0,Consistent:false,MatchedByEvent:null},
            "fallback alone cannot qualify for shared improvement");
        var unbalanced=Path.Combine(root,"rare.db");
        Customer(unbalanced,"heavy",200,0);
        Customer(unbalanced,"heavy",0,1,true);
        Customer(unbalanced,"other",1,0);
        Customer(unbalanced,"validation",30,30);
        HuntDataset.CollectionReport? gap=null;
        var rare=HuntDataset.Train(unbalanced,"validation",PackForecast.Family,collection:r=>gap=r);
        Check(gap is {Fallback:30,FallbackKeys:1,DistinctPredictions:1,Priority:[{Validation:30,EffectiveTrain:0,Shortfall:20}]} &&
            gap.Issues.Contains("insufficient-distinct-predictions"),"missing pack key and validation exposure");
        Customer(unbalanced,"other",0,19);
        HuntDataset.Train(unbalanced,"validation",PackForecast.Family,collection:r=>gap=r);
        Check(gap is {Fallback:30,Priority:[{Shortfall:1,EffectiveTrain:19}]},"below support by one");
        Check(rare.Buckets.Single().Value is {Samples:21,Losses:1},"retain rare failure in rounded counts");
        var review=Path.Combine(root,"pack-check.db");
        var scenarios=new[]{"multiple","limited","lost","death","partial","changed","scale","gap","newBattle",
            "mixed","repeated","beforeWorld"};
        var rows=scenarios.SelectMany(Example).Select(f=>PackForecast.Score(f,model)).ToArray();
        write(rows);
        HuntDataset.Import(review,"C",file);
        var reports=HuntDataset.Packs(review).ToArray();
        Check(rows[0].PackRisk is {Support:25,Risk:<.25} && rows[2].PackRisk is {Risk:>.75} &&
            reports.Any(r=>r.Group is {Reason:"multiple",FeedbackSpell:null}) &&
            reports.Any(r=>r.Group.Reason=="healthUnknown") && reports.Any(r=>r.Group.Reason=="groupChanged") &&
            HuntDataset.ReviewShadow(review,model).Single(x=>x.Phase=="*") is {Labelled:5,Losses:3},
            "unresolved group changes cannot become safe examples");
        foreach (var invalid in new[]{ rows[0] with {SurveyVersion=10},rows[0] with {Units=[a,b with {Health=1001}]},
            rows[0] with {Supplies=new(0,1,0,0)},rows[0] with {Units=[a,b with {Maximum=null}]} })
        {
            try {invalid.Validate(); throw new Exception("invalid pack accepted");}
            catch (InvalidDataException) { }
        }

        var costsDb=Path.Combine(root,"costs.db");
        var run=Guid.NewGuid();
        var trial=new ChainTrace(Guid.NewGuid(),Guid.NewGuid(),222,1,2,16,.1,.1,.1,"submitted",150,true,true,false);
        var policy=new HuntPolicy("Free","1111111111111111",null,null,null,false,false,false,false,false,false,null)
            { WaitForPull=true,ChainPull=true,CapacityModel="2222222222222222",FinishModel="3333333333333333" };
        HuntTrainingFrame At(int i,int kills,bool choice=false) => seed with {Run=run,Seq=i,At=10000+i*1000,Publication=i*10,
            Health=100,MaxHealth=100,Target=1,Engaged=1,Intended=1,ConfirmedKills=kills,Policy=policy,Mode="Adaptive",
            Choice=choice ? new([new(0,false,false,0,0,0,2,0,true)],0,0,policy.Target,100,100,kills,10000+i*1000,1):null,
            Supplies=i<5?new(0,0,0,0):new(1,1,0,0),Phase="Fight",Combat=true,SurveyAgeMs=0,SurveyComplete=true,
            Threats=1,Visible=1,SurveyVersion=i*10-1,Units=[a]};
        write([At(1,0,true),At(2,1) with {Phase="Loot",Combat=false},At(3,1,true),
            At(4,1) with {Chain=trial,Threats=2,Visible=2,Units=[a,b],Health=80},
            At(5,3) with {Phase="Care",Combat=false},At(6,3) with {Phase="MaintenanceReturn",Combat=false},
            At(7,3,true),At(8,3) with {Chain=trial with {Id=Guid.NewGuid(),Result="miss",Sent=false,Acknowledged=null}},
            At(9,3,true)]);
        HuntDataset.Import(costsDb,"P",file);
        var results=HuntDataset.Efficiency(costsDb).ToArray();
        var observedCosts=HuntDataset.Performance(costsDb).Single();
        Check(observedCosts is {ChainAttempts:2,ChainSubmissions:1,UnplannedAdds:0,ChainArrivals:1,
            RecoveryMs:1000,PotionRequestsPerHour:450},"distinguish planned chain and all-session costs");
        var addsDb=Path.Combine(root,"extra-field.db");
        write([At(1,0),At(2,0) with {Threats=2,Visible=2,Units=[a,b]},
            At(3,0) with {Threats=3,Visible=3,Units=[a,b,b with { Token=3 }],SurveyVersion=19}]);
        HuntDataset.Import(addsDb,"test",file);
        Check(HuntDataset.Performance(addsDb).Single() is
            {UnplannedAdds:1,PursuitComparableMs:1000,UnplannedAddsPerPursuitHour:3600},
            "reject reused survey when counting observed extra pursuers");
        Check(results.Single(r=>r.Group=="chainOverlap") is {Single.LootMs:1000,Candidate:
            {Completed:1,Ms:4000,RecoveryMs:1000,MaintenanceMs:1000,Kills:2,MultipleMs:1000,
                PotionRequests:1,PotionFeedback:1,NetDropsPercent:20},KillsPerHourChange:0,PotionRequestsPerHourChange:900} &&
            results.Single(r=>r.Group=="allChainAttempts") is {Candidate.Completed:2,KillsPerHourChange:-600,Unfinished:1},
            "compare complete cycles including failed attempts, rest, maintenance and potion requests");

        var clock=new Clock();
        var session=new SkillGameSession(1,2,3,Guid.NewGuid(),4);
        var enemy=Guid.NewGuid();
        var world=new HuntWorld(session,new(4,new(0,0,0),clock.GetUtcNow()),HuntLife.Alive,
            new(enemy,100,true,false,Level:14,Defending:true),null,14){PlayerInCombat=true,PlayerHealth=new(100,100)};
        var observed=new List<HuntTrainingFrame>();
        var battle=Guid.NewGuid();
        var recorder=new HuntTrainingRecorder(session.Player,4,"Adaptive",observed.Add,
            ()=>new(HuntState.Fight,false,battle,enemy,enemy,Owner:session,Intended:enemy),clock,packModel:model);
        var mob=new NearbyMonster(enemy,111,"",new(2,0,0),Level:14,Target:session.Player)
            {Rank=MonsterRank.Normal,Health=100,MaxHealth=100};
        var survey=new HuntMonsters(session,[mob,mob with { Id=Guid.NewGuid(),EntryId=222,Health=1000,MaxHealth=1000 },
            mob with {Id=Guid.NewGuid(),Target=Guid.Empty}]) { Publication=9 };
        var generation=Guid.NewGuid();
        recorder.Observe(world,generation,10,false,new(2,0,0,0,0,null,null,null),survey);
        var saved=HuntTrainingFrame.Unpack(observed.Single().Pack());
        Check(saved.PackRisk is {Support:25,Risk:<.25} && saved.SurveyVersion==9 &&
            saved.Units!.Count(u=>u.Health!=null)==2 && saved.Units!.Single(u=>!u.Threat).Health==null,
            "only publish threatening units' health and score prior state");
        recorder.Observe(world,generation,13,false,new(2,0,0,0,0,null,null,null),survey with {Incomplete=true,Publication=12});
        Check(observed.Last().PackRisk==null && observed.Last().Units!.All(u=>u.Health==null),"skip partial survey");

        var packPolicy=policy with {ChainPull=false,ApplyPack=true,PackModel=model.Revision};
        observed.Clear();
        PackMove? trace=null;
        recorder=new HuntTrainingRecorder(session.Player,4,"Adaptive",observed.Add,
            ()=>new(HuntState.Fight,false,battle,enemy,enemy,Owner:session,Intended:enemy,Formation:trace),
            clock,policy:packPolicy,packModel:model);
        world=world with {Target=world.Target with {MaximumHealth=100}};
        var pressure=new CombatPressure(2,0,0,0,0,1000,0,10){Resources=new(null,0,null,0,0,0,0)};
        int version=20;
        void Sample(bool close,bool hit=false)
        {
            clock.Ms+=1200;
            version+=10;
            var pair=survey with {Publication=version-1,Units=[mob with {Health=hit?94:100},
                survey.Units[1] with {Position=new(close?3:8,0,0),Health=hit?940:1000}]};
            recorder.Observe(world,generation,version,false,pressure,pair);
            observed.Last().Validate();
        }
        for (int i=0;i<3;i++)
        {
            battle=Guid.NewGuid();
            Sample(false);
            Check(recorder.CurrentPack==null,"insufficient battle count");
            Sample(true);
            Sample(true,true);
        }
        battle=Guid.NewGuid();
        Sample(false);
        Check(recorder.CurrentPack?.Evidence is {Valid:true,Local:3},"allow supported formation");
        var evidence=recorder.CurrentPack!.Evidence;
        recorder.Observe(world,generation,version,false);
        Check(recorder.CurrentPack==null,"no reuse of old authorization");
        trace=new(Guid.NewGuid(),evidence,4,4,0,0,2,"moving",0);
        Sample(false);
        trace=trace with {Result="arrived",DurationMs=400};
        Sample(true);
        Sample(true);
        Sample(true,true);
        Sample(false);
        Check(recorder.CurrentPack==null,"no repeat in same fight");
        generation=Guid.NewGuid();
        Sample(false);
        Check(recorder.CurrentPack==null,"fresh session clears prior confidence");
        var trialDb=Path.Combine(root,"formation.db");
        write(observed.ToArray());
        HuntDataset.Import(trialDb,"trial",file);
        Check(HuntDataset.Performance(trialDb).Single().FormationAttempts==1,"phases count as one attempt");
        Check(HuntDataset.Formations(trialDb).Single() is {Result:"arrived",Outcome:"multiple",Cases:1},
            "confirm damage after movement");
        Check(trace.Valid && !(trace with {Length=6}).Valid,"reject overlong route");
        var ended=Path.Combine(root,"formation-ended.db");
        write(Enumerable.Range(0,3).Select(i=>At(1,0) with {Run=Guid.NewGuid(),Policy=packPolicy,
            Formation=trace with {Id=Guid.NewGuid(),Result="moving",DurationMs=0}}).ToArray());
        HuntDataset.Import(ended,"ended",file);
        Check(HuntDataset.Formations(ended).Single() is {Result:"unfinished",Outcome:"unfinished",Cases:3},
            "end of a run is independent of how other runs sort");
        var cycles=Path.Combine(root,"formation-cycles.db");
        var cyclesPolicy=policy with {ApplyPack=true,PackModel=model.Revision};
        HuntTrainingFrame Pair(int i,bool choice=false) => At(i,i/3,choice) with {
            Battle=battle,Policy=cyclesPolicy,Visible=2,Threats=2,Units=[a,b]};
        write([Pair(1,true),Pair(2),Pair(3,true),Pair(4) with {Formation=trace with {Result="blocked"}},Pair(5,true)]);
        HuntDataset.Import(cycles,"trial",file);
        Check(HuntDataset.Efficiency(cycles).Single(r=>r.Group=="formationAttempts") is
            {Single.Completed:1,Candidate.Completed:1},"include failed movements and compare with other multi fights");
    }
}
