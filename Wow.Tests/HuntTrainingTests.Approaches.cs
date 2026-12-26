using System.Text.Json;
using Wow.Core.Hunting;
using Wow.Training;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Skills;
using Wow.Core.Diagnostics;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifyApproaches(string root,HuntTrainingFrame seed,string file,Action<HuntTrainingFrame[]> write)
    {
        var db=Path.Combine(root,"approaches.db");
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,seed.ShadowModel);
        HuntTrainingFrame[] Example(bool slow,string mode="normal",HuntLossModel? model=null)
        {
            var id=Guid.NewGuid();
            var option=new TargetOption(0,false,false,0,0,0,slow?40:20,slow?20:0,!slow);
            var pick=new TargetChoice([option,option with {Nearby=1}],0,0,null,100,100,0,10000,1);
            var trace=new ApproachTrace([1,2],30);
            if (model!=null) trace=trace with {Scores=trace.Score(seed.ClassId,pick,model)};
            pick=pick with {Approach=trace};
            var unit=new HuntUnit(1,77,14,0,false,false,20,0,0);
            var other=unit with {Token=2,Entry=78};
            return new[]{0,1,3,6,10,12,15}.Select((t,i)=>
            {
                var took=mode=="tap" && i>0;
                var claimed=mode=="taken" && i>0 || mode=="once" && i==1 || mode=="broken" && i is 1 or 3;
                var contact=!took && t>=(slow?12:1);
                var last=i==6 && mode=="later";
                var f=seed with {Run=id,At=10000+1000*t,Seq=i+1,Publication=2*i+2,SurveyVersion=2*i+1,
                    Phase=contact?"Fight":"Approach",Life="Alive",Combat=contact,Moving=!contact,Nominated=1,
                    Target=1,Engaged=contact?1:0,ConfirmedKills=last?2:contact && i>=5?1:0,LastKill=last?2:contact && i>=5?1:0,
                    Units=[unit with {Tapped=took},other with {Tapped=claimed}],SurveyAgeMs=0,
                    SurveyComplete=true,Visible=2,Threats=0,Choice=i==0?pick:null,
                    Policy=policy with {ApproachModel=model?.Revision}};
                if (mode=="broken" && i==2) f=f with {SurveyComplete=false};
                if (mode=="partial" && i>0) f=f with {SurveyComplete=false,Units=[unit,other with {Tapped=true}]};
                if (mode=="gone" && i>0) f=f with {Units=[unit],Visible=1};
                if (mode=="reused" && i>0) f=f with {SurveyVersion=1,Units=[unit,other with {Tapped=true}]};
                if (mode=="gap" && i>0) f=f with {Map=seed.Map+1};
                return f;
            }).ToArray();
        }
        foreach (var source in new[]{"A","B"})
        {
            write(Enumerable.Range(0,24).SelectMany(_=>Example(false,"taken").Concat(Example(true,"later"))).ToArray());
            HuntDataset.Import(db,source,file);
        }
        var contactDb = Path.Combine(root, "contacts.db");
        var samples = new List<HuntTrainingFrame>();
        foreach (var contactResult in new[] { "confirmed", "gap", "replacement", "interrupted", "released", "defense" })
        {
            var contactRows = Example(false);
            var first = contactRows[0] with { Choice = null, Intended = 0, Nominated = 0, Target = 0 };
            var next = contactRows[0] with { Choice = null, Intended = 1, Seq = 2, Publication = 4, At = 11000,
                SurveyComplete = false, PlannedApproach = new(23, 12, false, true) };
            var end = contactRows[1] with { Intended = 1, Seq = 3, Publication = 6, At = 12000 };
            samples.Add(first);
            samples.Add(next);
            samples.Add(contactResult switch
            {
                "gap" => end with { Seq = 4 },
                "replacement" => end with { ApproachChangeReason = "movingSwitch", Intended = 2, Nominated = 2, Engaged = 2, Target = 2 },
                "interrupted" => end with { Life = "Dead", Health = 0 },
                "released" => end with { Intended = 0, Nominated = 0, Engaged = 0, Target = 0, Combat = false },
                "defense" => end with { Intended = 0, Nominated = 2, Engaged = 2, Target = 2 },
                _ => end
            });
        }
        write(samples.ToArray());
        HuntDataset.Import(contactDb, "local", file);
        var retainedDb = Path.Combine(root, "retained.db");
        var retained = samples[1] with { Seq = 3, Publication = 6, At = 12000,
            PlannedApproach = null, RetainedApproach = new(25, 21) { DecisionCost = 23 } };
        write([samples[0], samples[1], retained, retained with { Seq = 4, Publication = 8, At = 13000 },
            samples[2] with { Seq = 5, Publication = 10, At = 14000 }]);
        HuntDataset.Import(retainedDb, "local", file);
        Check(HuntDataset.RetainedCosts(retainedDb).Single() is
            { Starts: 1, Confirmed: 1, MeanRemaining: 25, MeanAlternative: 21, MeanContactSeconds: 2 },
            "repeated comparisons must not count the same approach twice");
        var chainDb = Path.Combine(root, "contact-chain.db");
        var changed = samples[1] with { Seq = 3, Publication = 6, At = 12000,
            Intended = 2, Nominated = 2, ApproachChangeReason = "movingSwitch", PreviousWalk = 25,
            PlannedApproach = new(23, 12, false, true) { DecisionCost = 19 } };
        var engagedTarget = samples[2] with { Seq = 4, Publication = 8, At = 13000,
            Intended = 2, Nominated = 2, Target = 2, Engaged = 2, Health = 80, SurveyVersion = 7,
            Units = [samples[2].Units![0] with { Threat = true }, samples[2].Units![1]], Threats = 1 };
        var killed = engagedTarget with { Seq = 5, Publication = 10, At = 15000,
            ConfirmedKills = 1, LastKill = 2, SurveyVersion = 9 };
        var sequence = new[] { samples[0], samples[1], changed, engagedTarget, killed };
        var wrongTarget = Guid.NewGuid();
        write(sequence.Concat(sequence.Select(f => f with { Run = wrongTarget, LastKill = f.Seq == 5 ? 1 : 0 })).ToArray());
        HuntDataset.Import(chainDb, "local", file);
        var switchValidationDb = Path.Combine(root, "switch-validation.db");
        foreach (var source in new[] { "train", "validate" })
        {
            var switchInstallation = new HuntOrigin(Guid.NewGuid(), Guid.NewGuid(), "1.0.90.1226");
            var keepRun = Guid.NewGuid();
            var switchRun = Guid.NewGuid();
            var keep = new[] { samples[0], samples[1], retained with { RetainedApproach = new(25, 19) { DecisionCost = 19 } },
                samples[2] with { Seq = 4, Publication = 8, At = 13000, SurveyVersion = 7 },
                samples[2] with { Seq = 5, Publication = 10, At = 15000, SurveyVersion = 9, ConfirmedKills = 1, LastKill = 1 } };
            write(keep.Select(f => f with { Origin = switchInstallation, Run = keepRun })
                .Concat(sequence.Select(f => f with { Origin = switchInstallation, Run = switchRun })).ToArray());
            HuntDataset.Import(switchValidationDb, source, file);
        }
        var switchValidation = HuntDataset.ValidateSwitches(switchValidationDb, "validate");
        Check(switchValidation is { Training: 2, Validation: 2, SafeKills: 1, BothActionsSupported: 2, BaselineBrier: .25 }
            && switchValidation.CandidateBrier < switchValidation.BaselineBrier,
            "independent switch validation requires both actions in the training cohort");
        try
        {
            HuntDataset.Train(switchValidationDb, "validate", RetainedApproach.Family);
            throw new Exception("one example per action cannot support switch risk");
        }
        catch (InvalidDataException) { }
        var supportedDb = Path.Combine(root, "switch-supported.db");
        foreach (var source in new[] { "train", "validate", "reserved" })
        {
            var switchOrigin = new HuntOrigin(Guid.NewGuid(), Guid.NewGuid(), "1.0.90.1226");
            var evidence = new List<HuntTrainingFrame>();
            for (int i = 0; i < 20; i++)
            {
                var keepId = Guid.NewGuid();
                var changeId = Guid.NewGuid();
                var kept = retained with { RetainedApproach = new(25, 19) { DecisionCost = 19 } };
                var keptContact = samples[2] with { Seq = 4, Publication = 8, At = 13000, SurveyVersion = 7 };
                var keptKill = keptContact with { Seq = 5, Publication = 10, At = 15000,
                    SurveyVersion = 9, ConfirmedKills = 1, LastKill = 1 };
                evidence.AddRange(new[] { samples[0], samples[1], kept, keptContact, keptKill }
                    .Select(f => f with { Origin = switchOrigin, Run = keepId }));
                evidence.AddRange(sequence.Select(f => f with { Origin = switchOrigin, Run = changeId }));
            }
            write(evidence.ToArray());
            HuntDataset.Import(supportedDb, source, file);
        }
        var switchRound = Path.Combine(root, "switch-round");
        var switchBatch = HuntDataset.TrainAll(supportedDb, "validate", "reserved", switchRound);
        Check(switchBatch.Results.Single(r => r.Model == RetainedApproach.Family).Status == "candidate",
            "batch switch candidate");
        var switchTrial = HuntDataset.Stage(switchRound, RetainedApproach.Family, switchRound + "-trial");
        Check(switchTrial.Model == RetainedApproach.Family && switchTrial.Mode == "shadow",
            "independent switch holdout");
        var switchModel = HuntDataset.Train(supportedDb, "validate", RetainedApproach.Family, "reserved");
        var switchFile = Path.Combine(root, "switch-model.json");
        File.WriteAllBytes(switchFile, JsonSerializer.SerializeToUtf8Bytes(switchModel));
        var verifiedSwitch = HuntDataset.VerifyModel(supportedDb, "validate", switchFile, "reserved");
        Check(verifiedSwitch is { Train: 40, Validation: 40, Brier: .0625, Baseline: .25 } &&
            verifiedSwitch.Buckets[RetainedApproach.Key(changed, true)].Probability == .75,
            "switch risk candidate must reproduce and use the correct action");
        Check(!RetainedApproach.ShouldKeep(verifiedSwitch, 4, changed.Map, 25, 19),
            "partial survey training cannot authorize a complete survey decision");
        var gateModel = verifiedSwitch with { Buckets = verifiedSwitch.Buckets.ToDictionary(
            pair => pair.Key.Replace("/partial/", "/complete/"), pair => pair.Value) };
        Check(RetainedApproach.ShouldKeep(gateModel, 4, changed.Map, 25, 19) &&
            !RetainedApproach.ShouldKeep(gateModel, 4, changed.Map, 25, 24) &&
            !RetainedApproach.ShouldKeep(gateModel, 4, changed.Map + 1, 25, 19),
            "require matching supported high-risk switch and low-risk keep");
        var vetoDb = Path.Combine(root, "veto.db");
        var veto = retained with { Mode = "Adaptive", Seq = 4, Publication = 8, At = 13000,
            SwitchSurveyComplete = true, RetainedApproach = new(25, 12) { ModelVeto = true, DecisionCost = 19 } };
        var vetoRows = new[] { samples[0], samples[1], retained, veto,
            samples[2] with { Seq = 5, Publication = 10, At = 14000 } };
        write(vetoRows.Select(f => f with { Mode = "Adaptive",
            Policy = policy with { ApplySwitchRisk = true, SwitchRiskModel = gateModel.Revision },
            SwitchRisk = f.RetainedApproach != null ? SwitchForecast.Score(f, gateModel) : null }).ToArray());
        HuntDataset.Import(vetoDb, "after", file);
        Check(HuntDataset.SwitchEffects(vetoDb, gateModel).Single() is
            { Action: "veto", Decisions: 1, Confirmed: 1, Unknown: 1, MeanContactSeconds: 1 },
            "prioritize actual intervention over a previous comparison");
        var trialDb = Path.Combine(root, "switch-trial.db");
        var trialPolicy = policy with { ApplySwitchRisk = true, SwitchRiskModel = gateModel.Revision, SwitchTrial = true };
        var trialFrames = new List<HuntTrainingFrame>();
        foreach (var arm in new[] { 1, 2 })
        {
            var runId = Guid.NewGuid();
            foreach (var sample in arm == 1 ? vetoRows : sequence)
            {
                var entry = sample with { Run = runId, Mode = "Adaptive", Policy = trialPolicy };
                if (entry.RetainedApproach?.ModelVeto == true || entry.PreviousWalk != null)
                    entry = entry with { SwitchSurveyComplete = true, SwitchTrialId = new Guid(arm, 0, 0, new byte[8]) };
                if (entry.RetainedApproach != null || entry.PreviousWalk != null)
                    entry = entry with { SwitchRisk = SwitchForecast.Score(entry, gateModel) };
                trialFrames.Add(entry);
            }
        }
        write(trialFrames.ToArray());
        HuntDataset.Import(trialDb, "after", file);
        Check(HuntDataset.Readiness(trialDb).All(row => row.Labelled == 0 && row.Unknown == 0),
            "intervention policy must stay out of all ordinary model training windows");
        Check(HuntDataset.ReviewShadow(trialDb, gateModel).Single(row => row.Phase == "*") is
            { Labelled: 1, Unknown: 1 }, "intervention records remain available for field review");
        var switchArms = HuntDataset.SwitchEffects(trialDb, gateModel, trialsOnly: true).ToArray();
        Check(switchArms.Length == 2 && switchArms.All(row => row.Decisions == 1 && row.Confirmed == 1) &&
            switchArms.Single(row => row.Action == "switch").Adverse == 1, "separate randomized switch outcomes");
        var trialStats = HuntDataset.SwitchTrialSummaries(trialDb, gateModel).Single();
        Check(trialStats is { Keep.Unknown: 1, Change.Adverse: 1, RiskDifference: null,
            MinimumDifference: -1, MaximumDifference: 0 }, "bound missing outcomes without imputing a result");
        var gapDb = Path.Combine(root, "switch-gap.db");
        write(trialFrames.Where(f => f.SwitchTrialId != null).ToArray());
        HuntDataset.Import(gapDb, "after", file);
        Check(HuntDataset.SwitchTrialSummaries(gapDb, gateModel).Single() is
            { Keep.Unlinked: 1, Change.Unlinked: 1, MinimumDifference: -1, MaximumDifference: 1 },
            "keep both allocations even when neighboring frames are missing");
        var switchReviewDb = Path.Combine(root, "switch-review.db");
        var forecast = SwitchForecast.Score(changed, verifiedSwitch);
        Check(forecast is { Keep.Risk: .25, Change.Risk: .75 }, "both switch forecasts");
        write(sequence.Select(f => f.Seq == 3 ? f with { SwitchRisk = forecast } : f).ToArray());
        HuntDataset.Import(switchReviewDb, "after", file);
        Check(HuntDataset.ReviewShadow(switchReviewDb, verifiedSwitch).Single(r => r.Phase == "*") is
            { Labelled: 1, Losses: 1, MeanPrediction: .75 }, "verify the actual switch forecast");
        Check(HuntDataset.SwitchAdviceReport(switchReviewDb, verifiedSwitch).Single() is
            { Action: "switch", LowerRisk: "keep", MeanRiskGap: .5, Adverse: 1, MeanContactSeconds: 1 },
            "compare both predictions while scoring the observed action");
        var expectedPolicy = policy with { SwitchRiskModel = verifiedSwitch.Revision };
        try
        {
            (changed with { Mode = "Shadow", Policy = expectedPolicy }).Validate();
            throw new Exception("missing switch forecast");
        }
        catch (InvalidDataException) { }
        (changed with { Mode = "Shadow", Policy = expectedPolicy, SwitchRisk = forecast }).Validate();
        var forgedDb = Path.Combine(root, "switch-forged.db");
        write(sequence.Select(f => f.Seq == 3 ? f with
            { SwitchRisk = forecast with { Keep = forecast.Keep with { Risk = .5 } } } : f).ToArray());
        HuntDataset.Import(forgedDb, "after", file);
        try
        {
            HuntDataset.ReviewShadow(forgedDb, verifiedSwitch);
            throw new Exception("forged alternative forecast");
        }
        catch (InvalidDataException) { }
        Check(HuntDataset.SwitchComparisons(chainDb).Single() is
            { RemainingBand: "20-40", GainBand: "3-10", Switched: 2, Retained: 0, SwitchedSeconds: 1,
                SwitchedOutcomes: { Kills: 1, Unknown: 1, ExtraAttackers: 2, ObservedLosses: 2, MeanKillSeconds: 3 } },
            "group by adjusted cost and leave unsupported comparisons empty");
        Check(HuntDataset.SwitchComparisons(retainedDb).Single() is
            { GainBand: "0-3", Retained: 1, Switched: 0, SwitchedSeconds: null,
                RetainedOutcomes: { Unknown: 1, ThreatUnknown: 1, NoExtraAttackers: 0 } },
            "include turn costs for retained alternatives");
        Check(HuntDataset.MovingSwitchCosts(chainDb).Single() is
            { Starts: 2, Comparable: 2, MeanSaved: 13, Confirmed: 2, MeanContactSeconds: 1 },
            "measure the cost of the actual switch, not the original nomination");
        Check(HuntDataset.ApproachChains(chainDb).Single() is { Starts: 2, Switches: 1, Confirmed: 2,
            Kills: 1, Unknown: 1, MedianContactSeconds: 2, MedianKillSeconds: 4 },
            "count the chain once and require a matching kill");
        var contactTimingDb = Path.Combine(root, "contact-time.db");
        var timed = new List<HuntTrainingFrame>();
        for (int i = 0; i < 4; i++)
        {
            var timingRunId = Guid.NewGuid();
            long at = 10000 + 10000 * i;
            var beforeContact = samples[0] with { Run = timingRunId, At = at };
            var nominated = samples[1] with { Run = timingRunId, At = at + 1000,
                PlannedApproach = new(10 + i, 10 + i, false, false) };
            var engaged = samples[2] with { Run = timingRunId, At = at + 2000 + 1000 * i };
            timed.AddRange([beforeContact, nominated, engaged]);
        }
        write(timed.ToArray());
        HuntDataset.Import(contactTimingDb, "local", file);
        var timing = HuntDataset.CompareContactTime(contactTimingDb).Single(row => row.Feature == "plannedWalk");
        Check(timing is { Training: 2, Validation: 2, BaselineMae: 2.5, DistanceMae: 0, SecondsPerYard: 1 },
            "use only earlier runs for distance and time fitting");
        var probabilities = HuntDataset.CompareContactProbability(contactTimingDb).ToArray();
        Check(probabilities.Single(row => row.Feature == "plannedWalk" && row.WithinSeconds == 10) is
            { Training: 2, Validation: 2, Confirmed: 2, Supported: 2, MissingFeature: 0 },
            "fixed time horizon uses only earlier observations for fitting");
        var independentDb = Path.Combine(root, "contact-independent.db");
        foreach (var contactOwner in new[] { "train", "validate" })
        {
            var origin = new HuntOrigin(Guid.NewGuid(), Guid.NewGuid(), "1.0.90.1226");
            var subset = contactOwner == "train" ? timed.Take(6) : timed.Skip(6);
            write(subset.Select(frame => frame with { Origin = origin }).ToArray());
            HuntDataset.Import(independentDb, contactOwner, file);
        }
        var independent = HuntDataset.ValidateContacts(independentDb, "validate").ToArray();
        Check(independent.OfType<HuntDataset.ContactComparison>().Single(row => row.Feature == "plannedWalk") == timing &&
            independent.OfType<HuntDataset.ContactProbability>().Count() == 4, "customer holdout contact evaluation");
        try
        {
            HuntDataset.ValidateContacts(independentDb, "missing").ToArray();
            throw new Exception("unknown contact validation customer");
        }
        catch (InvalidDataException) { }
        var contacts = HuntDataset.ApproachContacts(contactDb).Single();
        Check(contacts.PlannedWalk.Single() is { Band: "10-20", Starts: 6, Confirmed: 1 },
            "group planned walking distance separately");
        Check(contacts.ChangeReasons["movingSwitch"] == 1 && contacts.ChangeReasons["unknown"] == 2,
            "attribute only recorded transition reasons");
        Check(contacts is
            { Survey: "partial", Starts: 6, Confirmed: 1, Replaced: 3, Switched: 1, Released: 1, OtherEngagement: 1,
                Interrupted: 1, Unknown: 1, MedianSeconds: 1 },
            "contact timing needs continuous evidence and the original target");
        var reports=HuntDataset.Approaches(db).Where(r=>r.Field.Source=="A").ToArray();
        Check(reports.Length==2 && reports.Single(r=>r.Direct) is {OtherClaims:24,SelectedKills:24,Costly:0} &&
            reports.Single(r=>!r.Direct) is {LaterKills:24,MeanExtraWalk:10,Costly:24,MeanContactSeconds:12},
            "approach outcomes "+JsonSerializer.Serialize(reports));
        var trained=HuntDataset.Train(db,"B",ApproachTrace.Family,requireVariation:true);
        var model=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(trained)),ApproachTrace.Family)!;
        Check(model is {Train:48,Validation:48,Buckets.Count:2},"only actual approaches train");
        var modes=new[]{"once","partial","reused","gone","gap","tap","broken"};
        write(modes.SelectMany(s=>Example(false,s,model)).ToArray());
        HuntDataset.Import(db+".review","C",file);
        var rows=HuntDataset.Approaches(db+".review").ToArray();
        Check(rows.Sum(r=>r.UnknownSkipped)==7 && rows.Sum(r=>r.SelectedClaims)==1 &&
            rows.Sum(r=>r.Costly)==1 && rows.Sum(r=>r.Labelled)==6,"distinguish gaps and claimed targets");
        Check(HuntDataset.ReviewShadow(db+".review",model).Single(r=>r.Phase=="*") is {Labelled:6,Losses:1},
            "approach shadow review");
        var forged=Example(true,"normal",model);
        var choice=forged[0].Choice!;
        try {(forged[0] with {Choice=choice with {Approach=choice.Approach! with {Tokens=[1,1]}}}).Validate();
            throw new Exception("duplicate candidate tokens");}
        catch (InvalidDataException){}
        choice.Approach!.Scores![1]=new(20,.11);
        write(forged);
        HuntDataset.Import(db+".bad","D",file);
        try {HuntDataset.ReviewShadow(db+".bad",model);throw new Exception("forged skipped forecast");}
        catch(InvalidDataException){}
        HuntTrainingFrame[] Switch(string kind)
        {
            var samples=Example(false,kind);
            var pick=samples[0].Choice!;
            const string version="1111111111111111";
            pick=pick with {Model=version,Selected=1,Suggested=1,
                Options=[pick.Options[1] with {Risk=.8},pick.Options[0] with {Risk=.1}],
                Approach=new([2,1],30)};
            return samples.Select((f,i)=>f with {Mode="Adaptive",Choice=i==0?pick:null,
                Policy=policy with {Target=version,ApplyTarget=true}}).ToArray();
        }
        write(Switch("taken").Concat(Switch("later")).ToArray());
        HuntDataset.Import(db+".changed","E",file);
        Check(HuntDataset.Approaches(db+".changed").Single() is {Decision:"target",OriginalKilledAfterSwitch:1,
            OriginalClaimedAfterSwitch:1,SelectedKills:2},"follow original target after switching");
        var filtered=new[]{"later","taken","broken","once","gone","gap"}.SelectMany(kind=>
        {
            var frames=Example(true,kind);
            var selected=frames[0].Choice!;
            frames[0]=frames[0] with {Choice=selected with {Approach=new([1,3],30)
                {Filtered=[new(2,"group",10),new(4,"zone",45),new(5,"level",28)]}}};
            return frames;
        }).ToArray();
        write(filtered);
        HuntDataset.Import(db+".filtered","F",file);
        var excluded=HuntDataset.FilteredTargets(db+".filtered").ToArray();
        Check(excluded.Single(r=>r.Reason=="group") is {Closer:true,Observations:6,LaterKills:1,OtherClaims:1,
            Unknown:4,SelectedDelayed:5,SelectedUnknown:1,MeanDistanceGap:30} &&
            excluded.Single(r=>r.Reason=="zone") is {Closer:false,Unknown:6} &&
            excluded.Single(r=>r.Reason=="level") is {Closer:true,Unknown:6} &&
            HuntDataset.Approaches(db+".filtered").Sum(r=>r.UnknownSkipped)==6,"separate filtered outcomes");
        var head=filtered[0].Choice!;
        foreach(var invalid in new FilteredTarget[][] { [new(1,"zone",10)], [new(6,"other",10)],
            [new(2,"elite",5),new(2,"level",5)], [new(2,"group",-1)] })
        {
            try {(filtered[0] with {Choice=head with {Approach=head.Approach! with {Filtered=invalid}}}).Validate();
                throw new Exception("bad filtered target");}
            catch(InvalidDataException){}
        }
        var cycle=Example(false);
        var opening=cycle[0].Choice!;
        for(int i=0;i<cycle.Length;i++)
        {
            var at=10000+i*1000;
            cycle[i]=cycle[i] with {At=at,Moving=i is 3 or 4,Combat=false,Engaged=0,ConfirmedKills=0,LastKill=0,
                Search=new(2*i+1,at,true,1,i is 0 or 6 ? 1 : 0,i is 0 or 6 ? 0 : 1),
                Choice=i is 0 or 6 ? opening with {Started=at} : null};
        }
        write(cycle);
        HuntDataset.Import(db+".idle","H",file);
        var summary=HuntDataset.Performance(db+".idle").Single();
        Check(summary.SearchSamples["avoidance"]==5 && summary.SearchSamples["available"]==2 &&
            summary.EmptySearch["avoidance"] is {Intervals:4,TotalMs:4000,StillMs:1000,MovingMs:1000,MixedMotionMs:2000,AvailableNext:1} &&
            summary.Cycles.Values.Single().EmptySearch["avoidance"].TotalMs==4000,"empty search cycle attribution");
        var a=new HuntAreaSite(0,seed.Map,0,0,0,20);
        var b=new HuntAreaSite(1,seed.Map,60,0,0,25);
        HuntTrainingFrame[] Leg(string kind)
        {
            var run=Guid.NewGuid();
            var frames=cycle.Take(3).Select((f,i)=>f with {Run=run,Choice=null,Search=null,
                Nominated=0,Phase="TravelToStart",Policy=policy with {HuntMode="Path"},Combat=i==1}).ToArray();
            frames[0]=frames[0] with {Search=new(1,10000,true,1,0,1){Area=new(2,a,kind=="map"?b with {Map=b.Map+1}:b)}};
            frames[2]=frames[2] with {Search=new(5,12000,true,1,1,0){Area=new(2,b,null)}};
            var end=frames[2];
            frames[2]=kind switch
            {
                "death"=>end with {Life="Dead",Health=0,Search=null},
                "gap"=>end with {Seq=5},
                "partial"=>end with {Search=end.Search! with {Complete=false}},
                "redirected"=>end with {Search=end.Search! with {Area=new(2,a,null)}},
                "stale"=>end with {Search=end.Search! with {Survey=1}},
                "next"=>end with {Search=new(5,12000,true,0,0,0){Area=new(2,b,a)}},
                "maintenance"=>end with {Phase="MaintenanceReturn",Search=null},
                _=>end
            };
            return frames;
        }
        var legs=new[]{"normal","gap","partial","redirected","stale","next","maintenance","map","death"};
        write(legs.SelectMany(Leg).ToArray());
        if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_EXPORT") is {Length:>0} examplePath)
            File.Copy(file,examplePath);
        HuntDataset.Import(db+".areas","H",file);
        var visits=HuntDataset.Areas(db+".areas").ToDictionary(x=>x.Result);
        Check(visits.Count==10 && visits["candidate"] is {SearchMs:2000,FoundTarget:true,SawCombat:true,Unproductive:false}
            && visits["next"] is {FoundTarget:false,Unproductive:true} && visits["death"].Unproductive==true &&
            new[]{"gap","partial","redirected","stale","maintenance","otherMap","incomplete"}.All(k=>
                visits[k] is {SearchMs:null,Unproductive:null}) &&
            !HuntDataset.Areas(db+".idle").Any(),"area rotation visits, missing data and legacy free searches");
        var areaDb=db+".training";
        var far=b with {X=180};
        HuntTrainingFrame[] Visit(bool failed)
        {
            var path=Leg(failed?"death":"normal");
            var origin=path[0].Search!;
            path[0]=path[0] with {Search=origin with {Area=new(2,a,failed?far:b)}};
            return path;
        }
        foreach (var alias in new[]{"train","validation","final"})
        {
            write(Enumerable.Range(0,48).SelectMany(_=>Visit(true).Concat(Visit(false))).Concat(Leg("partial")).ToArray());
            if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} batch)
                File.Copy(file,Path.Combine(batch,alias+".jsonl.gz"));
            HuntDataset.Import(areaDb,alias,file);
        }
        HuntTrainingFrame[] TimedVisit(bool slow,int until=30,bool kill=true)
        {
            var rows=Visit(false);
            var to=slow?far:b;
            rows[0]=rows[0] with {Search=rows[0].Search! with {Area=new(2,a,to)}};
            var arrival=rows[2]=rows[2] with {Nominated=3,Intended=3,Search=rows[2].Search! with {Area=new(2,to,null)}};
            var output=rows.ToList();
            foreach(int second in new[]{5,10,15,20,25,30}.Where(t=>t<=until))
                output.Add(arrival with {Search=null,Phase="Fight",Combat=true,Seq=output.Count+1,
                    Publication=2*(output.Count+1),At=10000+1000*second});
            if(kill)
                output.Add(arrival with {Search=null,Phase="Loot",ConfirmedKills=1,LastKill=3,
                    At=10000+(slow?31000:30000),Seq=output.Count+1,Publication=2*(output.Count+1)});
            return output.ToArray();
        }
        var timingDb=db+".timing";
        foreach(var alias in new[]{"training","screen","reserved"})
        {
            write(Enumerable.Range(0,24).SelectMany(_=>TimedVisit(true).Concat(TimedVisit(false,25)))
                .Concat(TimedVisit(true,25)).Concat(TimedVisit(true,25,false)).ToArray());
            if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} timingBatch)
                File.Copy(file,Path.Combine(timingBatch,alias+".jsonl.gz"));
            HuntDataset.Import(timingDb,alias,file);
        }
        var timingFolder=Path.Combine(root,"timing-private");
        var timingRun=HuntDataset.TrainAll(timingDb,"screen","reserved",timingFolder);
        Check(timingRun.Results.Single(r=>r.Model==AreaForecast.Payoff) is {Train:48,Validation:48,Unknown:4,Status:"candidate"}
            && timingRun.Results.Single(r=>r.Model==AreaForecast.Family).Status!="candidate",
            "arrivals alone cannot distinguish late kills, deadline spanning intervals unknown");
        var finalTiming=HuntDataset.Stage(timingFolder,AreaForecast.Payoff,timingFolder+"-trial");
        var timingModel=HuntDataset.VerifyModel(timingDb,"screen",Path.Combine(timingFolder,AreaForecast.Payoff+".json"),"reserved");
        var initial=TimedVisit(false,25)[0].Search!;
        var quick=AreaForecast.Score(seed.ClassId,a,b,timingModel,initial);
        var delayed=AreaForecast.Score(seed.ClassId,a,far,timingModel,initial);
        Check(finalTiming.FinalTest==48 && quick.Risk<delayed.Risk &&
            AreaForecast.Score(seed.ClassId,a,b,timingModel,initial with {Nearby=0,Avoided=0}).Risk==null,
            "predict payoff only from the departure survey and configured sites");
        var late=TimedVisit(true).Select((f,i)=>f with {Policy=f.Policy! with {AreaModel=timingModel.Revision,AreaPayoff=true},
            Search=i==0?f.Search! with {Area=new(2,a,far){Forecast=delayed}}:f.Search}).ToArray();
        write(late);
        HuntDataset.Import(timingDb+".feedback","test",file);
        Check(HuntDataset.ReviewShadow(timingDb+".feedback",timingModel).Single(r=>r.Phase=="*") is {Labelled:1,Losses:1},
            "late first kill is an adverse payoff, even after arriving with a candidate");
        write(late.Select(f=>f with {Policy=f.Policy! with {AreaPayoff=false}}).ToArray());
        HuntDataset.Import(timingDb+".invalid","test",file);
        try {HuntDataset.ReviewShadow(timingDb+".invalid",timingModel); throw new Exception("wrong area objective");}
        catch(InvalidDataException){}
        var proofFolder=Directory.CreateDirectory(timingFolder+"-receipt").FullName;
        var bundle=Path.Combine(proofFolder,"release.zip");
        File.WriteAllText(bundle,"fixture");
        string DigestFile(string path)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        var proofFile=Path.Combine(timingFolder+"-trial","trial.json");
        var receiptPath=Path.Combine(proofFolder,"hunt-release.json");
        var customer=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.73.1226");
        var receipt=new HuntDataset.ReleaseReceipt(1,customer.Client,"release.zip",DigestFile(bundle),DateTimeOffset.UnixEpoch,
            [new("Area",AreaForecast.Payoff,finalTiming.Version,DigestFile(proofFile),File.ReadAllText(proofFile))]);
        File.WriteAllText(receiptPath,JsonSerializer.Serialize(receipt));
        HuntTrainingFrame[] Feedback(HuntAreaSite site,bool propose=false,bool corrupt=false)
        {
            var alternative=quick with {Destination=b with {Index=2},Risk=corrupt?.45:quick.Risk};
            var departure=new HuntAreaSearch(3,a,site){Forecast=AreaForecast.Score(seed.ClassId,a,site,timingModel,initial),
                Alternative=propose?alternative:null};
            return TimedVisit(site==far,site==far?30:25).Select((f,i)=>f with {Origin=customer,Policy=late[0].Policy,
                Search=f.Search==null?null:f.Search with {Area=i==0?departure:new(3,site,null)}}).ToArray();
        }
        var feedbackDb=timingDb+".evidence";
        write(Feedback(far,true).Concat(Feedback(far,true)).Concat(Feedback(b with {X=500})).ToArray());
        HuntDataset.Import(feedbackDb,"returned",file);
        var firstReview=HuntDataset.AreaEvidence(receiptPath,timingFolder,feedbackDb);
        Check(firstReview.NeedsReview && firstReview.IndependentCustomers==0 &&
            firstReview.Groups.Single() is {Departures:3,Unsupported:1,LowerRisk:2,WithoutOutcome:2,Calibration.Total.Adverse:2},
            "unscored visits and untried alternative routes must remain visible");
        write(Feedback(b));
        HuntDataset.Import(feedbackDb,"returned",file);
        var matched=HuntDataset.AreaEvidence(receiptPath,timingFolder,feedbackDb).Groups.Single();
        Check(matched.WithoutOutcome==0 && matched.ProposedRoutes.Single() is {Proposed:2,Observed:1,Labelled:1,Adverse:0},
            "a single physical visit supports two proposals without duplicating the outcome");
        if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} reviewBatch)
        {
            write(Feedback(far,true).Concat(Feedback(b)).Concat(Feedback(b with {X=500})).ToArray());
            File.Copy(file,Path.Combine(reviewBatch,"evidence.jsonl.gz"));
        }
        write(Feedback(far,true,true));
        HuntDataset.Import(feedbackDb+".bad","returned",file);
        try {HuntDataset.AreaEvidence(receiptPath,timingFolder,feedbackDb+".bad");throw new Exception("altered alternative risk");}
        catch(InvalidDataException){}
        Check(matched.Comparisons.Single() is {Suggestions:2,FailureChange:-1,NeedsReview:true},
            "observed improvement still needs enough visits on both routes");
        var identified=timingDb+".identified";
        var previousCustomer=customer with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
        foreach (var alias in new[]{"learn","tune","verify"})
        {
            var origin=alias=="learn"?previousCustomer:customer with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
            write(Enumerable.Range(0,48).SelectMany(_=>TimedVisit(true).Concat(TimedVisit(false,25)))
                .Select(f=>f with {Origin=origin}).ToArray());
            HuntDataset.Import(identified,alias,file);
        }
        var known=timingFolder+"-known";
        HuntDataset.TrainAll(identified,"tune","verify",known);
        var knownTrial=HuntDataset.Stage(known,AreaForecast.Payoff,known+"-trial");
        var identifiedModel=HuntDataset.VerifyModel(identified,"tune",Path.Combine(known,AreaForecast.Payoff+".json"),"verify");
        var knownProof=Path.Combine(known+"-trial","trial.json");
        File.WriteAllText(receiptPath,JsonSerializer.Serialize(receipt with {Models=[
            new("Area",AreaForecast.Payoff,knownTrial.Version,DigestFile(knownProof),File.ReadAllText(knownProof))]}));
        var fresh=feedbackDb+".fresh";
        foreach(var alias in new[]{"fresh1","fresh2","renamed"})
        {
            var origin=alias=="renamed"?previousCustomer:customer with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
            write(Enumerable.Range(0,40).SelectMany(_=>Feedback(far,true).Concat(Feedback(b))).Select(f=>f with
            {
                Origin=origin,Policy=f.Policy! with {AreaModel=identifiedModel.Revision},
                Search=f.Search?.Area is {Next:{} next} ar?f.Search with {Area=ar with {
                    Forecast=AreaForecast.Score(seed.ClassId,a,next,identifiedModel,initial),
                    Alternative=ar.Alternative is {} alt?AreaForecast.Score(seed.ClassId,a,alt.Destination,identifiedModel,initial):null}}:f.Search
            }).ToArray());
            HuntDataset.Import(fresh,alias,file);
        }
        var positive=HuntDataset.AreaEvidence(receiptPath,known,fresh);
        Check(!positive.NeedsReview && positive.IndependentCustomers==2 && positive.Groups.Single(g=>!g.Independent).Field.Source=="renamed",
            "two independent customers and a returning installation under a new alias");
        var folder=Path.Combine(root,"area-private");
        var run=HuntDataset.TrainAll(areaDb,"validation","final",folder);
        Check(run.Results.Single(r=>r.Model==AreaForecast.Family) is {Train:96,Validation:96,Unknown:2,Status:"candidate"},
            "only complete same-map departures with known outcomes");
        var trial=HuntDataset.Stage(folder,AreaForecast.Family,folder+"-trial");
        var predictor=HuntDataset.VerifyModel(areaDb,"validation",Path.Combine(folder,AreaForecast.Family+".json"),"final");
        var good=AreaForecast.Score(seed.ClassId,a,b,predictor);
        var danger=AreaForecast.Score(seed.ClassId,a,far,predictor);
        Check(trial.FinalTest==96 && good.Support==48 && good.Risk<danger.Risk &&
            AreaForecast.Score(seed.ClassId,a,b with {X=-500},predictor) is {Support:0,Risk:null},
            "independent area holdout, no invented score for unseen destination");
        var feedback=Visit(false).Select((f,i)=>f with {
            Policy=f.Policy! with {AreaModel=predictor.Revision},
            Search=i==0?f.Search! with {Area=new(3,a,b){Forecast=good,Alternative=danger with {Destination=far with {Index=2}}}}:
                i==2?f.Search! with {Area=new(3,b,null)}:null
        }).ToArray();
        write(feedback);
        HuntDataset.Import(db+".shadow","sample",file);
        Check(HuntDataset.ReviewShadow(db+".shadow",predictor).Single(x=>x.Phase=="*").Labelled==1,
            "only visited destination earns an outcome");
        var visitOrigin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.72.1226");
        HuntTrainingFrame[] Assignment(bool switched)
        {
            var group=Guid.NewGuid();
            var id=Guid.NewGuid();
            while(CycleDecision.Switch(id)!=switched) id=Guid.NewGuid();
            var nearer=b with {Index=2};
            var first=new HuntAreaSearch(3,a,far){Forecast=danger,Alternative=good with {Destination=nearer},
                Trial=new(id,switched,90,180,60),Routes=new("paired",185,80,10)};
            return Visit(!switched).Select((f,i)=>f with {Run=group,Mode="Adaptive",Origin=visitOrigin,
                Policy=f.Policy! with {AreaModel=predictor.Revision,AreaTrial=true,CheckAreaRoutes=true},
                Search=i==0?f.Search! with {Area=first}:i==2 && switched?f.Search! with {Area=new(3,nearer,null)}:null
            }).ToArray();
        }
        var pairedAreas=Assignment(false).Concat(Assignment(true)).ToArray();
        write(pairedAreas);
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} trialBatch)
            File.Copy(file,Path.Combine(trialBatch,"assignments.jsonl.gz"));
        HuntDataset.Import(db+".paired","sample",file);
        var pair=HuntDataset.AreaTrials(db+".paired",predictor).Single();
        var perf=HuntDataset.Performance(db+".paired").Single();
        Check(perf is {AreaRouteChecks:2,AreaRouteMs:20,MaxAreaRouteMs:10,MeanAreaRouteMs:10} &&
            perf.AreaRouteResults["paired"]==2,"route measurement totals");
        Check(pair is {Incomplete:false,FailureChange:-1,ArrivalMsChange:null,PlannedYardsChange:-105,Control.Deaths:1,Switched.Candidates:1} &&
            HuntDataset.Areas(db+".paired").Single(x=>x.Trial!.Applied) is {To.Index:2,Result:"candidate"} &&
            HuntDataset.ReviewShadow(db+".paired",predictor).Single(x=>x.Phase=="*").Labelled==2,
            "actual destination controls prediction, training and arrival evidence");
        Check(pair.FirstKillRateChange==null && pair.Switched.UnknownFirstKills==1,
            "arrival alone does not confirm a kill");
        HuntTrainingFrame[] Payoff(bool changed,string result)
        {
            var rows=Assignment(changed);
            var destination=rows[0].Search!.Area!.Selected!;
            var onArrival=rows[2] with {Life="Alive",Health=80,Nominated=3,Intended=result=="missing"?null:3,
                ConfirmedKills=1,LastKill=2,Search=new(5,12000,true,1,1,0){Area=new(3,destination,null)}};
            rows[2]=onArrival;
            var after=onArrival with {Seq=4,Publication=8,At=changed?15000:17000,Search=null,
                ConfirmedKills=2,LastKill=result=="other"?7:3,Intended=0,Nominated=0};
            after=result switch
            {
                "gap"=>after with {Seq=5},
                "dead"=>after with {Life="Dead",Health=0,ConfirmedKills=1},
                "noToken"=>after with {LastKill=0},
                "jump"=>after with {ConfirmedKills=3},
                "map"=>after with {Map=after.Map+1},
                "leaving" or "simultaneous"=>after with {ConfirmedKills=result=="leaving"?1:2,
                    Search=new(7,after.At,true,0,0,0){Area=new(3,destination,a){Forecast=AreaForecast.Score(seed.ClassId,destination,a,predictor)}}},
                "maintenance"=>after with {Phase="MaintenanceReturn"},
                _=>after
            };
            return [..rows,after];
        }
        var payoff=Payoff(true,"original").Concat(Payoff(false,"other")).ToArray();
        write(payoff);
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} resultBatch)
            File.Copy(file,Path.Combine(resultBatch,"payoff.jsonl.gz"));
        HuntDataset.Import(db+".payoff","sample",file);
        var outcome=HuntDataset.AreaTrials(db+".payoff",predictor).Single();
        Check(outcome is {InitialTargetFirstRateChange:1,FirstKillRateChange:0,FirstKillMsChange:-2000,Control.OtherTargetFirst:1,
            Switched.InitialTargetFirst:1,Switched.MeanFirstKillMs:5000} &&
            HuntDataset.Areas(db+".payoff").Single(v=>v.Trial!.Applied) is
                {Kills:1,FirstKill:{InitialTarget:true,FromArrivalSearchMs:3000}},
            "first kill after arrival excludes travel kills and distinguishes another target");
        HuntTrainingFrame[] Reselect(bool stale)
        {
            var sample=Payoff(true,"other");
            var first=sample[2];
            var again=first with {Seq=4,Publication=8,At=13000,Intended=7,Nominated=7,
                Search=first.Search! with {Started=13000,Survey=7}};
            var last=sample[3] with {Seq=5,Publication=10,Search=stale?again.Search! with {Started=14000}:null};
            return [..sample.Take(3),again,last];
        }
        write(Reselect(true).Concat(Reselect(false)).ToArray());
        HuntDataset.Import(db+".reselect","sample",file);
        var reselections=HuntDataset.Areas(db+".reselect").ToArray();
        Check(reselections.Length==2 && reselections.Count(v=>v.FirstKill?.Result=="boundary")==1 &&
            reselections.Count(v=>v.FirstKill is {Result:"kill",InitialTarget:false})==1,
            "retain initial candidate and reject a reused survey after reselection");
        write(new[]{"gap","dead","leaving","simultaneous","map","jump","noToken","missing","maintenance"}
            .SelectMany(kind=>Payoff(true,kind)).ToArray());
        HuntDataset.Import(db+".uncertain","sample",file);
        var uncertain=HuntDataset.AreaTrials(db+".uncertain",predictor).Single();
        Check(uncertain.Switched is {Assigned:9,UnknownFirstKills:6,DeathsAfterArrivalBeforeKill:1,
            LeftWithoutKill:1,FirstKills:1,UnidentifiedFirst:1,FirstKillRate:null} &&
            HuntDataset.Areas(db+".uncertain").Count(v=>v.Result=="incomplete")==2,
            "do not bridge gaps, ambiguous increments, death, maintenance or second departure");
        write(pairedAreas.Take(5).ToArray());
        HuntDataset.Import(db+".missing","sample",file);
        Check(HuntDataset.AreaTrials(db+".missing",predictor).Single() is {Incomplete:true,FailureChange:null},
            "missing switched evidence must not report benefit");
        var assigned=pairedAreas[3];
        var draw=assigned.Search!.Area!.Trial!;
        foreach(var invalid in new AreaRouteCheck?[]{null,new("paired",185,210,10),new("paired",185,80,251),
            new("paired",10,8,5),new("timeout",185,80,300)})
        {
            try {(assigned with {Search=assigned.Search with {Area=assigned.Search.Area with {Routes=invalid}}}).Validate();
                throw new Exception("invalid route comparison");}
            catch(InvalidDataException){}
        }
        (assigned with {Policy=assigned.Policy! with {CheckAreaRoutes=false},
            Search=assigned.Search with {Area=assigned.Search.Area with {Routes=null}}}).Validate();
        var areaTrace=assigned.Search.Area;
        Check(!AreaTrial.Eligible(areaTrace with {Forecast=danger with {Support=39}},90,180,60) &&
            !AreaTrial.Eligible(areaTrace with {Alternative=good with {Risk=.4}},90,180,60) &&
            !AreaTrial.Eligible(areaTrace with {Forecast=danger with {Risk=.51},Alternative=good with {Risk=.34}},90,180,60),
            "evidence and risk limits");
        foreach(var corrupt in new[]{draw with {Applied=false},draw with {HealthPercent=50},draw with {AlternativeYards=181}})
        {
            try {(assigned with {Search=assigned.Search with {Area=assigned.Search.Area with {Trial=corrupt}}}).Validate();
                throw new Exception("invalid area assignment");}
            catch(InvalidDataException){}
        }
        write(pairedAreas.Concat(pairedAreas.Skip(3).Select(f=>f with {Run=Guid.NewGuid()})).ToArray());
        HuntDataset.Import(db+".repeated","sample",file);
        try {HuntDataset.AreaTrials(db+".repeated",predictor);throw new Exception("duplicate area trial");}
        catch(InvalidDataException){}
        var areaDecision=feedback[0].Search!;
        feedback[0]=feedback[0] with {Search=areaDecision with {Area=areaDecision.Area! with
            {Alternative=areaDecision.Area.Alternative! with {Risk=.01}}}};
        write(feedback);
        HuntDataset.Import(db+".tampered","sample",file);
        try {HuntDataset.ReviewShadow(db+".tampered",predictor);throw new Exception("altered alternative accepted");}
        catch(InvalidDataException){}
        var departure=Leg("normal")[0];
        foreach(var invalid in new[]{departure with {Policy=policy},departure with {Map=seed.Map+1},
            departure with {Search=departure.Search! with {Area=new(2,a,a)}},
            departure with {Search=departure.Search! with {Area=new(2,a,b with {Radius=0})}}})
        {
            try {invalid.Validate();throw new Exception("invalid area");}
            catch(InvalidDataException){}
        }
        var bad=cycle[1];
        foreach(var search in new HuntSearch[] {new(4,11000,true,1,0,1),new(1,8000,true,1,0,1),
            new(1,11000,false,1,0,1),new(1,11000,true,1,1,1)})
        {
            try { (bad with {Search=search}).Validate(); throw new Exception("invalid search"); }
            catch(InvalidDataException){}
        }
        cycle[2]=cycle[2] with {Search=cycle[1].Search};
        cycle[3]=cycle[3] with {Search=new(7,13000,false,1,0,0) { SurveyIssue = "both" }};
        cycle[4]=cycle[4] with {Map=seed.Map+1};
        cycle[5]=cycle[5] with {Search=new(11,15000,true,0,0,0)};
        write(cycle);
        HuntDataset.Import(db+".partial","H",file);
        var split=HuntDataset.Performance(db+".partial").ToArray();
        Check(split.Length==2 && split.Sum(s=>s.EmptySearch.Values.Sum(v=>v.TotalMs))==0 &&
            split.Sum(s=>s.SearchSamples.GetValueOrDefault("partial"))==1,"exclude gaps and repeated surveys");
        foreach(var alias in new[]{"A","B"})
        {
            var cases=Enumerable.Range(0,64).SelectMany(_=>
            {
                var crowded=Example(true);
                var first=crowded[0].Choice!;
                var easy=Example(false);
                var direct=easy[0].Choice!.Options[0];
                crowded[0]=crowded[0] with {Choice=first with {Options=[direct with {Nearby=1},direct]}};
                return crowded.Concat(easy);
            });
            write(cases.ToArray());
            HuntDataset.Import(db+".direct",alias,file);
        }
        var directModel=HuntDataset.Train(db+".direct","B",ApproachTrace.Family,requireVariation:true);
        var learned=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(directModel)),ApproachTrace.Family)!;
        Check(learned is {Train:128,Validation:128},"approach switch training");
        var action=await HuntTests.ApproachActionAsync(learned);
        var firstKey=CycleForecast.Key(action,action.Choice!.Options[0]);
        var otherKey=CycleForecast.Key(action,action.Choice.Options[1]);
        var trialModel=new HuntLossModel(CycleForecast.Family,128,128,0,.5,.02,.25,new()
        {
            [firstKey]=new(64,64,74d/84),[otherKey]=new(64,0,10d/84)
        });
        var cyclePredictor=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(trialModel)),CycleForecast.Family)!;
        var choiceRow=await HuntTests.ApproachActionAsync(cyclePredictor);
        var trialOrigin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.64.1226");
        HuntTrainingFrame[] Cohort(bool changed)
        {
            var decision=choiceRow.Choice!;
            var bytes=Guid.NewGuid().ToByteArray();
            bytes[0]=(byte)(changed?1:2);
            var selected=changed?1:0;
            var token=decision.Approach!.Tokens[selected];
            var pick=decision with {Selected=selected,Token=token,Cycle=decision.Cycle! with {Id=new Guid(bytes),Applied=changed}};
            var initial=choiceRow with {Run=Guid.NewGuid(),Choice=pick,Origin=trialOrigin,Nominated=token,Intended=token};
            var finish=initial with {Seq=initial.Seq+1,Publication=initial.Publication+1,
                At=initial.At+(changed?3000:5000),ConfirmedKills=1,LastKill=token,Search=null,
                Choice=pick with {Cycle=null,Started=initial.At+2000,Kills=1,Selected=0,Token=decision.Approach.Tokens[0]}};
            return [initial,finish];
        }
        var arms=Cohort(false).Concat(Cohort(true)).ToArray();
        write(arms);
        HuntDataset.Import(db+".trials","comparison",file);
        Check(HuntDataset.Performance(db+".trials").Single() is {CycleRecommendations:2,CycleTrials:2,
            CycleSwitches:1,ApproachSwitches:0},"separate efficiency trial from approach interventions");
        var paired=HuntDataset.CycleTrials(db+".trials",cyclePredictor).Single();
        Check(!paired.Incomplete && paired.Control.Complete.Ms==5000 && paired.Switched.Complete.Ms==3000 &&
            paired.KillsPerHourChange==480,"compare completion and efficiency by actual allocation");
        Check(paired.Control.Target is {Contacted:1,Killed:1,CompletedKillRate:1,MeanObservedKillMs:5000} &&
            paired.Switched.Target is {Contacted:1,Killed:1,CompletedKillRate:1} && paired.SelectedKillRateChange==0,
            "selected kill observed at next choice belongs to previous nomination");
        var attribution=db+".targets";
        HuntTrainingFrame[] Follow(string outcome)
        {
            var pair=Cohort(true);
            var begin=pair[0];
            var target=begin.Choice!.Token;
            var middle=begin with {Seq=begin.Seq+1,Publication=begin.Publication+1,At=begin.At+1000,
                Search=null,Choice=null,CycleScores=null,Target=target,Engaged=target,Combat=outcome=="engage",
                ConfirmedKills=outcome=="stopped"?1:0,LastKill=outcome=="stopped"?target:0};
            var last=pair[1] with {Seq=middle.Seq+1,Publication=middle.Publication+1,
                LastKill=begin.Choice.Approach!.Tokens[0],Combat=true,Target=target,Engaged=target};
            if (outcome=="gap") return [begin,last];
            return outcome=="stopped"?[begin,middle]:[begin,middle,last];
        }
        write(Follow("other").Concat(Follow("engage")).Concat(Follow("gap")).Concat(Follow("stopped")).ToArray());
        HuntDataset.Import(attribution,"test",file);
        var observed=HuntDataset.CycleTrials(attribution,cyclePredictor).Single();
        Check(observed.Incomplete && observed.Switched.Complete.Kills==2 &&
            observed.Switched.Target is {Contacted:2,Killed:1,Completed:2,CompletedKills:0,
                OtherFirst:2,OtherKills:2,OriginalKilledAfterSwitch:2,NoContactAtClose:1,ContactOnlyAtClose:1,
                Unresolved:1,MeanObservedContactMs:1000,CompletedKillRate:0},
            "other kills, incomplete after kill, new decision combat and gaps require distinct attribution");
        Check(HuntDataset.CycleImpact(attribution,cyclePredictor) is {NeedsReview:true,MatchedCustomers:0,ByCustomer:null},
            "missing controls give no improvement estimate");
        var multi=db+".matched";
        void TrialCustomer(string owner,int count,bool reversed)
        {
            var origin=trialOrigin with {Installation=Guid.NewGuid(),Role=Guid.NewGuid()};
            var events=new List<HuntTrainingFrame>();
            for (int i=0;i<count;i++)
                foreach(var switched in new[]{false,true})
                {
                    var pair=Cohort(switched);
                    if (reversed) pair[1]=pair[1] with {At=pair[0].At+(switched?5000:3000)};
                    events.AddRange(pair.Select(x=>x with {Origin=origin,Supplies=reversed?null:x.Supplies}));
                }
            write(events.ToArray());
            HuntDataset.Import(multi,owner,file);
        }
        TrialCustomer("long",4,false);
        TrialCustomer("short",1,true);
        var weighted=HuntDataset.CycleImpact(multi,cyclePredictor);
        Check(weighted is {MatchedCustomers:2,RegressedGroups:1,NeedsReview:true,
            ByCustomer.KillsPerHour:0,ByMatchedVolume.KillsPerHour:288,ByCustomer.PotionsPerHour:null},
            "long sessions can mask regression for an independent customer "+JsonSerializer.Serialize(weighted));
        TrialCustomer("third",1,false);
        var stillReview=HuntDataset.CycleImpact(multi,cyclePredictor);
        Check(stillReview is {MatchedCustomers:3,NeedsReview:true,ByCustomer.KillsPerHour:>0,
            ByMatchedVolume.KillsPerHour:>0,RegressedGroups:1},"positive averages cannot hide a group regression");
        var invalidTrial=arms[0].Choice!;
        Check(CycleForecast.Recommend(invalidTrial,[new(39,.7),new(50,.1)],null)==0 &&
            CycleForecast.Recommend(invalidTrial,[new(50,.7),new(50,.1)],[new(50,.1),new(50,.3)])==0 &&
            CycleForecast.Recommend(invalidTrial with {Suggested=1},[new(50,.7),new(50,.1)],null)==0,
            "sparse, slower approach or safety priority blocks efficiency trial");
        try { (arms[0] with {Choice=invalidTrial with {Cycle=invalidTrial.Cycle! with {Applied=true}}}).Validate();
            throw new Exception("forged allocation"); }
        catch(InvalidDataException) { }
        write([action]);
        HuntDataset.Import(db+".action","J",file);
        Check(HuntDataset.Performance(db+".action").Single() is {ApproachRecommendations:1,ApproachSwitches:1} &&
            HuntDataset.Approaches(db+".action").Single().Decision=="approach","attribute switch to approach");
        var decision=action.Choice!;
        var installation=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.57.1226");
        HuntTrainingFrame[] Session(bool apply,HuntOrigin origin)
        {
            var selected=apply?1:0;
            var pick=decision with {Selected=selected,Token=decision.Approach!.Tokens[selected]};
            var frame=action with {Run=Guid.NewGuid(),Origin=origin,Choice=pick,Nominated=pick.Token,Intended=pick.Token,
                Policy=action.Policy! with {ApplyApproach=apply}};
            int elapsed=apply?2000:4000;
            return [frame,frame with {Seq=frame.Seq+1,Publication=frame.Publication+1,At=frame.At+elapsed,
                ConfirmedKills=1,LastKill=pick.Token,Choice=pick with {Started=frame.At+elapsed,Kills=1}}];
        }
        write(Session(true,installation).Concat(Session(false,installation))
            .Concat(Session(false,installation with {Role=Guid.NewGuid()})).ToArray());
        HuntDataset.Import(db+".cycles","K",file);
        var compare=HuntDataset.ApproachCycles(db+".cycles").ToArray();
        Check(compare.Length==2 && compare.Single(c=>c.Paired) is {BaselineStarts:2,SwitchStarts:2,
            Baseline.Completed:1,Switched.Completed:1,KillsPerHourChange:900} &&
            compare.Single(c=>!c.Paired).KillsPerHourChange==null,"matched approach cycles");
        var predictions=decision.Approach!.Scores!;
        foreach(var alternative in new[]{decision.Options[1] with {Along=1},decision.Options[1] with {LevelGap=1},
            decision.Options[1] with {Nearby=2},decision.Options[1] with {Distance=30},decision.Options[1] with {Walk=4}})
            Check(ApproachTrace.Recommend(decision with {Options=[decision.Options[0],alternative]},predictions)==0,
                "reject adverse alternative");
        Check(ApproachTrace.Recommend(decision,[new(39,null),predictions[1]])==0 &&
            ApproachTrace.Recommend(decision,[predictions[0],new(40,.21)])==0 &&
            ApproachTrace.Recommend(decision with {Suggested=1},predictions)==0 &&
            ApproachTrace.Recommend(decision with {Model="1111111111111111"},predictions)==0,
            "require evidence and respect other models");
        foreach(var invalid in new[]{action with {Mode="Shadow"},action with {Policy=action.Policy! with {ApplyApproach=false}},
            action with {Choice=decision with {Approach=decision.Approach with {Suggested=0}}},
            action with {Choice=decision with {Approach=decision.Approach with {Scores=[new(40,.31),predictions[1]]}}}})
        {
            try {invalid.Validate();throw new Exception("unexpected approach switch");}
            catch(InvalidDataException){}
        }
        await HuntTests.EmptySearchAsync();
        await HuntTests.CandidateTraceAsync(model);
    }
}

internal static partial class HuntTests
{
    internal static async Task<HuntTrainingFrame> ApproachActionAsync(HuntLossModel model)
    {
        HuntTrainingFrame? result=null;
        bool cycle=model.Model==CycleForecast.Family;
        foreach(var scenario in new[]{"enabled","disabled","shadow","low","unknownPeace","higher","noCollection","stale","incomplete"})
        {
            var first=FreeMonster("first",15,20) with {Position=new(20,4,0)};
            var other=FreeMonster("second",scenario=="higher"?16:15,20) with {Position=new(20.5m,-4,0)};
            var threat=FreeMonster("danger",15,20,true) with {Position=new(20,21,0)};
            var game=FreeGame(first,other,threat);
            game.WorldGeneration=Guid.NewGuid();
            game.LastWorldVersion=cycle?1:0;
            game.Monsters=game.Monsters with {Publication=!cycle?0:scenario=="stale"?1:2,Incomplete=scenario=="incomplete",
                Units=game.Monsters.Units.Select(u=>u with {Rank=Wow.Core.Accounts.MonsterRank.Normal}).ToArray()};
            game.World=game.World with {ForwardYaw=0,PlayerHealth=new(scenario=="low"?50:100,100),
                PlayerInCombat=false,PeaceConfirmed=scenario!="unknownPeace"};
            var clock=new Clock();
            var mode=scenario=="shadow"?CombatLearningMode.Shadow:CombatLearningMode.Adaptive;
            var learning=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,mode,clock,owner:Scope);
            var bot=new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[threat.Name],[],clock,
                new FakeHuntNavigation{ClearShot=true},learning:learning,collectTargets:scenario!="noCollection",
                targetClass:4,approachModel:cycle?null:model,applyApproach:scenario!="disabled",
                cycleModel:cycle?model:null,cycleTrial:cycle && scenario!="disabled");
            var rows=new List<HuntTrainingFrame>();
            var recorder=new HuntTrainingRecorder(Scope.Player,4,mode.ToString(),rows.Add,bot.TrainingContext,clock,
                policy:bot.TrainingPolicy(null),approachModel:cycle?null:model,cycleModel:cycle?model:null);
            recorder.Observe(game.World,game.WorldGeneration,1,false);
            await bot.TickAsync(default);
            var context=bot.TrainingContext();
            if (scenario=="incomplete")
            {
                Check(context.Choice==null,"incomplete survey cannot switch");
                recorder.Observe(game.World,game.WorldGeneration,3,false);
                Check(HuntTrainingFrame.Unpack(rows.Last().Pack()).PlannedApproach is { Distance: > 0, Walk: >= 0 },
                    "record the selected route even on an incomplete survey");
                continue;
            }
            if (cycle && scenario!="noCollection")
            {
                recorder.Observe(game.World,game.WorldGeneration,3,false);
                var observed=HuntTrainingFrame.Unpack(rows.Last().Pack());
                if (scenario == "enabled")
                    Check(observed.Search?.Selection == "multiple", "record actual scoring options at search time");
                var allocation=observed.Choice?.Cycle;
                Check((allocation!=null)==(scenario is "enabled" or "shadow" or "disabled") &&
                    (allocation?.Trial==true)==(scenario=="enabled") &&
                    context.Nominated==(allocation?.Applied==true?other.Id:first.Id),"cycle nomination "+scenario+" "+observed.Choice);
                if (scenario=="enabled") result=observed;
                continue;
            }
            var active=scenario is "enabled" or "stale";
            Check(context.Nominated==(active?other.Id:first.Id),"approach nomination "+scenario+" "+context.Choice);
            if(scenario=="noCollection") continue;
            recorder.Observe(game.World,game.WorldGeneration,3,false);
            var row=HuntTrainingFrame.Unpack(rows.Last().Pack());
            Check(row.Choice is {Approach:{} trace} pick && pick.Selected==(active?1:0) &&
                (trace.Suggested==1)==(scenario is "enabled" or "disabled" or "shadow" or "stale") &&
                trace.Tokens[pick.Selected]==row.Nominated,"approach trace "+scenario+" "+row.Choice);
            if(active) result=row;
        }
        return result!;
    }

    internal static async Task EmptySearchAsync()
    {
        var elite=FreeMonster("elite",15,-44) with {Rank=Wow.Core.Accounts.MonsterRank.Elite};
        var game=FreeGame(elite);
        game.Monsters=game.Monsters with {Publication=2};
        game.WorldGeneration=Guid.NewGuid();
        game.World=game.World with {PlayerHealth=new(100,100),PlayerInCombat=false,PeaceConfirmed=true};
        var clock=new Clock();
        var bot=new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[],[],clock,
            new FakeHuntNavigation{ClearShot=true},collectTargets:true,targetClass:4);
        await bot.TickAsync(default);
        var context=bot.TrainingContext();
        Check(context.Evidence?.Search is {Kind:"avoidance",Avoided:1},"capture filtered empty search");
        var rows=new List<HuntTrainingFrame>();
        var recorder=new HuntTrainingRecorder(Scope.Player,4,"Shadow",rows.Add,()=>context,clock,
            policy:bot.TrainingPolicy(null));
        recorder.Observe(game.World,game.WorldGeneration,3,false);
        Check(HuntTrainingFrame.Unpack(rows.Single().Pack()).Search?.Kind=="avoidance","read empty search");
        var search=context.Evidence!.Search;
        context=context with {Evidence=new(game.WorldGeneration,search with {Survey=4})};
        recorder.Observe(game.World,game.WorldGeneration,5,false);
        Check(rows.Count==1,"do not stream every publication");
        context=context with {Evidence=new(game.WorldGeneration,new(6,search.Started,true,0,0,0))};
        recorder.Observe(game.World,game.WorldGeneration,7,false);
        Check(rows.Count==2 && rows.Last().Search?.Kind=="empty","record changed search kind");
        recorder.Observe(game.World,Guid.NewGuid(),8,false);
        Check(rows.Count==3 && rows.Last().Search==null,"discard cross generation search");

        var pathGame=FreeGame();
        pathGame.WorldGeneration=Guid.NewGuid();
        pathGame.LastWorldVersion=1;
        pathGame.Monsters=pathGame.Monsters with {Publication=2};
        var config=Settings with {Mode=Wow.Core.Accounts.HuntMode.Path,
            HuntAreas=[new(new(1,Start),5),new(new(1,new(80,0,0)),10)]};
        var path=new HuntController(config,pathGame,NoOpAppLogger.Instance,[],[],clock,
            new FakeHuntNavigation(),collectTargets:true,targetClass:4);
        var areaRows=new List<HuntTrainingFrame>();
        var capture=new HuntTrainingRecorder(Scope.Player,4,"Shadow",areaRows.Add,path.TrainingContext,clock,
            policy:path.TrainingPolicy(null));
        await path.TickAsync(default);
        capture.Observe(pathGame.World,pathGame.WorldGeneration,3,false);
        Check(HuntTrainingFrame.Unpack(areaRows.Single().Pack()).Search?.Area is
            {Count:2,Current.Index:0,Next:{Index:1,X:80}},"actual empty search dispatch");
        pathGame.Monsters=pathGame.Monsters with {Publication=4};
        await path.TickAsync(default);
        pathGame.LastWorldVersion=5;
        pathGame.Monsters=pathGame.Monsters with {Publication=6};
        clock.Advance(200);
        await path.TickAsync(default);
        capture.Observe(pathGame.World,pathGame.WorldGeneration,7,false);
        Check(areaRows.Count==2 && areaRows.Last().Search?.Area is {Current.Index:1,Next.Index:0},
            "second departure captured within throttle window");
        var observed=areaRows[0].Search!.Area!;
        var other=new HuntAreaSite(2,1,180,0,0,10);
        var learned=new HuntLossModel(AreaForecast.Family,128,128,0,.5,.02,.25,new()
        {
            [AreaForecast.Key(4,observed.Current,observed.Next!)]=new(64,64,74d/84),
            [AreaForecast.Key(4,observed.Current,other)]=new(64,0,10d/84)
        });
        var predictor=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(learned)),AreaForecast.Family)!;
        var shadowGame=FreeGame();
        shadowGame.WorldGeneration=Guid.NewGuid();
        shadowGame.LastWorldVersion=1;
        shadowGame.Monsters=shadowGame.Monsters with {Publication=2};
        var shadow=new HuntController(config with {HuntAreas=[..config.HuntAreas,new(new(1,new(180,0,0)),10)]},
            shadowGame,NoOpAppLogger.Instance,[],[],clock,new FakeHuntNavigation(),collectTargets:true,targetClass:4,areaModel:predictor);
        var shadowRows=new List<HuntTrainingFrame>();
        var record=new HuntTrainingRecorder(Scope.Player,4,"Shadow",shadowRows.Add,shadow.TrainingContext,clock,
            policy:shadow.TrainingPolicy(null));
        await shadow.TickAsync(default);
        record.Observe(shadowGame.World,shadowGame.WorldGeneration,3,false);
        var score=HuntTrainingFrame.Unpack(shadowRows.Single().Pack()).Search!.Area!;
        Check(score is {Next.Index:1,Forecast:{Support:64,Risk:>.8},Alternative:{Destination.Index:2,Risk:<.2}},
            "record a better configured alternative without changing the rotation");
        await shadow.TickAsync(default);
        Check(shadowGame.World.Position.Point==config.HuntAreas[1].Center.Point,"shadow keeps configured destination");
        var destination=new HuntAreaSite(2,1,40,0,0,10);
        var testModel=learned with {Buckets=new()
        {
            [AreaForecast.Key(4,observed.Current,observed.Next!)]=new(64,64,74d/84),
            [AreaForecast.Key(4,observed.Current,destination)]=new(64,0,10d/84)
        }};
        var loaded=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(testModel)),AreaForecast.Family)!;
        var versionTwo=testModel with {Model=AreaForecast.Payoff,
            Buckets=testModel.Buckets.ToDictionary(x=>x.Key+"/empty",x=>x.Value)};
        var loadedPayoff=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(versionTwo)),AreaForecast.Family)!;
        var states=new HashSet<bool>();
        foreach(var scenario in new[]{"payoff","off","low","noRecorder","pending","shadow","partial","unknownPeace","far","casting","unranked",
            "detour","noOriginal","noAlternative","wrongFloor","jump","expired","changed","timeout","cancel"}
            .Concat(Enumerable.Repeat("trial",64)))
        {
            var machine=FreeGame();
            machine.WorldGeneration=Guid.NewGuid();
            machine.LastWorldVersion=1;
            machine.Monsters=machine.Monsters with {Publication=2,Incomplete=scenario=="partial",
                Units=scenario=="unranked"?[FreeMonster("far",15,140) with {Rank=null}]:[]};
            machine.World=machine.World with {PlayerHealth=new(scenario=="low"?41:90,100),PlayerInCombat=false,
                PlayerCastingOrChanneling=scenario=="casting",
                PeaceConfirmed=scenario!="unknownPeace"};
            var mode=scenario=="shadow"?CombatLearningMode.Shadow:CombatLearningMode.Adaptive;
            var actor=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,mode,clock,owner:Scope);
            var options=config with {HuntAreas=[..config.HuntAreas,new(new(1,new(scenario=="far"?180:40,0,0)),10)]};
            int probes=0;
            using var stop=new CancellationTokenSource();
            var planner=new FakeHuntNavigation
            {
                TravelProbe=(_,ct)=>
                {
                    probes++;
                    if (scenario=="cancel") {stop.Cancel();ct.ThrowIfCancellationRequested();}
                    if (scenario=="expired") clock.Advance(510);
                    if (scenario=="changed") machine.LastWorldVersion++;
                    if (scenario=="timeout") {ct.WaitHandle.WaitOne(2000);ct.ThrowIfCancellationRequested();}
                },
                MaintenanceLeg=(start,goal,_)=>scenario switch
                {
                    "noOriginal" when goal.X==80=>null,
                    "noAlternative" when goal.X==40=>null,
                    "detour" when goal.X==40=>GroundRoute(start,goal) with {Waypoints=[new(0,60,0),goal]},
                    "wrongFloor" when goal.X==40=>GroundRoute(start,goal with {Z=12}),
                    "jump" when goal.X==40=>GroundRoute(start,goal) with {JumpWaypoints=[0]},
                    _=>GroundRoute(start,goal)
                }
            };
            var botTrial=new HuntController(options,machine,NoOpAppLogger.Instance,[],[],clock,planner,
                collectTargets:true,targetClass:4,areaModel:scenario=="far"?predictor:scenario=="payoff"?loadedPayoff:loaded,learning:actor,
                areaTrial:scenario!="off",areaRecording:()=>scenario!="noRecorder",settingsPending:()=>scenario=="pending");
            if (scenario=="cancel")
            {
                try { await botTrial.TickAsync(stop.Token);throw new Exception("user cancellation swallowed"); }
                catch(OperationCanceledException) when (stop.IsCancellationRequested) {}
                Check(probes==1 && botTrial.TrainingContext().Evidence==null,"stop before second plan");
                continue;
            }
            await botTrial.TickAsync(default);
            var evidence=botTrial.TrainingContext().Evidence?.Search.Area;
            if(scenario!="trial")
            {
                Check(evidence?.Trial==null,"unexpected area trial "+scenario);
                if (scenario=="payoff") Check(botTrial.TrainingPolicy(null) is {AreaPayoff:true,AreaTrial:false} &&
                    evidence is {Forecast.Risk:>.8,Alternative.Risk:<.2},"payoff stays shadow when trial enabled");
                var expected=scenario switch
                {
                    "detour"=>"longer","noOriginal"=>"originalUnavailable",
                    "noAlternative" or "wrongFloor" or "jump"=>"alternativeUnavailable",
                    "expired" or "changed"=>"changed","timeout"=>"timeout",_=>null
                };
                Check(evidence?.Routes?.Result==expected && probes==(expected switch
                    {null=>0,"changed" or "timeout" or "originalUnavailable"=>1,_=>2}),"route guard "+scenario);
                if (scenario=="detour")
                {
                    Check(evidence!.Routes is {Original:80,Alternative:>120},"measure geometry, not straight line");
                    await botTrial.TickAsync(default);
                    Check(machine.World.Position.Point==options.HuntAreas[1].Center.Point,"detour keeps original area");
                }
                continue;
            }
            var trialRows=new List<HuntTrainingFrame>();
            var recorderTrial=new HuntTrainingRecorder(Scope.Player,4,"Adaptive",trialRows.Add,botTrial.TrainingContext,clock,
                policy:botTrial.TrainingPolicy(null));
            recorderTrial.Observe(machine.World,machine.WorldGeneration,3,false);
            var area=HuntTrainingFrame.Unpack(trialRows.Single().Pack()).Search!.Area!;
            Check(area.Trial!=null && area.Routes is {Result:"paired",Original:80,Alternative:40} && probes==2,"missing assignment");
            var switched=area.Trial!.Applied;
            states.Add(switched);
            await botTrial.TickAsync(default);
            Check(machine.World.Position.Point==options.HuntAreas[switched?2:1].Center.Point,"actual randomized area movement");
            for(int step=0;step<3;step++)
            {
                machine.LastWorldVersion=5+step*4;
                machine.Monsters=machine.Monsters with {Publication=6+step*4};
                await botTrial.TickAsync(default);
                var follow=botTrial.TrainingContext().Evidence!.Search.Area!;
                Check(follow.Trial==null && follow.Next!.Index==((switched?2:1)+step+1)%3,
                    "full ordinary rotation after trial or control");
                await botTrial.TickAsync(default);
            }
            if(states.Count==2) break;
        }
        Check(states.Count==2,"both area arms");
        var staleGame=FreeGame();
        staleGame.WorldGeneration=Guid.NewGuid();
        staleGame.LastWorldVersion=3;
        staleGame.Monsters=staleGame.Monsters with {Publication=2};
        var stale=new HuntController(config,staleGame,NoOpAppLogger.Instance,[],[],clock,
            new FakeHuntNavigation(),collectTargets:true,targetClass:4);
        await stale.TickAsync(default);
        Check(stale.TrainingContext().Evidence==null,"older survey cannot start area evidence");
    }

    internal static async Task CandidateTraceAsync(HuntLossModel model)
    {
        var first=FreeMonster("first",15,20) with {Position=new(20,4,0)};
        var other=FreeMonster("other",15,20) with {Position=new(20.5m,-4,0)};
        var elite=FreeMonster("elite",15,-44) with {Rank=Wow.Core.Accounts.MonsterRank.Elite};
        var taken=elite with {Id=Guid.NewGuid(),Tapped=true};
        var game=FreeGame(first,other,elite,taken);
        game.WorldGeneration=Guid.NewGuid();
        game.World=game.World with {ForwardYaw=0,PlayerHealth=new(100,100),PlayerInCombat=false,PeaceConfirmed=true};
        var clock=new Clock();
        var bot=new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[],[],clock,
            new FakeHuntNavigation{ClearShot=true},collectTargets:true,targetClass:4);
        var records=new List<HuntTrainingFrame>();
        var recorder=new HuntTrainingRecorder(Scope.Player,4,"Shadow",records.Add,bot.TrainingContext,clock,
            policy:bot.TrainingPolicy(null) with {ApproachModel=model.Revision},approachModel:model);
        recorder.Observe(game.World,game.WorldGeneration,1,false);
        await bot.TickAsync(default);
        recorder.Survey(new(Scope,[first,other with {Tapped=true},elite,taken]){Publication=2});
        recorder.Observe(game.World,game.WorldGeneration,3,false);
        var row=HuntTrainingFrame.Unpack(records.Last().Pack());
        Check(row.Choice is {Selected:0,Approach:{Tokens.Length:2,Scores.Length:2}} c &&
            c.Token==c.Approach.Tokens[0] && c.Approach.Filtered is [{Reason:"elite"} ex] &&
            row.Units!.Single(u=>u.X==-44 && !u.Tapped).Token==ex.Token &&
            !JsonSerializer.Serialize(row).Contains(elite.Id.ToString()) &&
            row.Units!.Single(u=>u.Tapped && u.X>0).Token==c.Approach.Tokens[1] &&
            !JsonSerializer.Serialize(row).Contains(other.Id.ToString()),"record all anonymous options "+row.Choice);
    }
}
