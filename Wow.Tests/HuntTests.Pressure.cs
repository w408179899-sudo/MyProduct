using System.Text.Json;
using System.Collections.Immutable;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task PressureAsync(string db,string review,string file,Action<HuntTrainingFrame[]> write)
    {
        var clock = new Clock();
        var normal = Enumerable.Range(1,3).Select(i => FreeMonster("normal",15,i,true) with
            { Target=Scope.Player,Rank=MonsterRank.Normal }).ToArray();
        var elite = FreeMonster("elite",15,5,true) with { Target=Scope.Player,Rank=MonsterRank.Elite };
        var world = FrameWorld() with { PlayerLevel=15, PlayerHealth=new(65,100), PlayerInCombat=true,
            Target=new(normal[0].Id,100,true,false,normal[0].Position,15,true) };
        var generation = Guid.NewGuid();
        HuntMonsters Survey(bool extra) => new(Scope,extra ? [..normal,elite] : normal);
        var monitor = new HuntPressureMonitor(4,3,null,clock);
        var initial = Survey(true);
        Check(monitor.Observe(world,generation,1,initial,50) is { OnPlayer:4,Elites:1,IntervalMs:null },"initial group");
        clock.Advance(1000);
        Check(monitor.Observe(world,generation,1,Survey(true),0)==null &&
            monitor.Observe(world,generation,2,initial,1000)==null,"reject duplicate versions and repeated survey");
        var hurt = world with { PlayerHealth=new(60,100),Target=world.Target with { Health=85 } };
        var pressure = monitor.Observe(hurt,generation,3,Survey(true),100)!;
        Check(pressure is { HealthLossPerSecond:5,TargetLossPerSecond:15 },"rates");
        clock.Advance(1000);
        Check(monitor.Observe(hurt with { Target=hurt.Target with { Id=normal[1].Id } },generation,4,Survey(true),50)
            is { HealthLossPerSecond:0,TargetLossPerSecond:null },"switch target");
        Check(monitor.Observe(hurt,Guid.NewGuid(),5,Survey(true),10) is { IntervalMs:null },"generation reset");
        Check(monitor.Observe(hurt,generation,6,Survey(true),1501)==null &&
            monitor.Observe(hurt,generation,7,Survey(true) with { Incomplete=true },0)==null &&
            monitor.Observe(hurt,generation,8,new(Scope,[normal[0] with { Rank=null }]),0)==null,"missing evidence");
        var pet = Guid.NewGuid();
        await VerifySupportAsync(hurt,Survey(false));
        Check(HuntPressureMonitor.Count(hurt with { HasActivePet=true,LocalPets=[new(pet,normal[0].Id)] },
            new(Scope,[normal[0],elite with { Target=pet,Level=19 }]),3)==(1,1,1,1),"pet threats and high level");
        HuntTrainingFrame[] Sample(bool extra, HuntLossModel? model = null)
        {
            var records = new List<HuntTrainingFrame>();
            var recorder = new HuntTrainingRecorder(Scope.Player,4,"Adaptive",records.Add,
                () => new(HuntState.Fight,false,null),clock,MonsterAvoidanceSettings.Default);
            var meter = new HuntPressureMonitor(4,3,model,clock);
            meter.Observe(world,generation,1,Survey(extra),0);
            clock.Advance(1000);
            var survey = Survey(extra);
            var sample = meter.Observe(hurt,generation,2,survey,50);
            recorder.Observe(hurt,generation,2,false,sample,survey);
            clock.Advance(2000);
            recorder.Observe(hurt with { PlayerHealth=new(extra ? 45 : 59,100) },generation,3,false);
            clock.Advance(2000);
            recorder.Observe(hurt,generation,4,false);
            return records.ToArray();
        }
        foreach (var owner in new[]{"A","B"})
        {
            var rows = new List<HuntTrainingFrame>();
            for (int i=0;i<50;i++) rows.AddRange(Sample(i%2==0));
            rows.Add(Sample(true)[0]);
            var gap = Sample(false);
            rows.Add(gap[0]);
            rows.Add(gap[2]);
            write(rows.ToArray());
            HuntDataset.Import(db,owner,file);
        }
        var learned = HuntDataset.Train(db,"B",HuntLossModel.PressureModel);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(learned);
        var model = HuntLossModel.Load(new MemoryStream(bytes),HuntLossModel.PressureModel)!;
        Check(model is { Train:50,Validation:50,Unknown:4 } && HuntLossModel.Load(new MemoryStream(bytes))==null &&
            HuntDataset.PressureSummary(db).Count()==4,"separate capacity model");
        var bad = Sample(true,model);
        var good = Sample(false,model);
        Check(bad[0].Pressure is { Risk:>.7,Support:25 } && good[0].Pressure is { Risk:<.3,Support:25 },"extra elite changes risk");
        var censored = Sample(true,model);
        censored[1] = censored[1] with { Retreat=new RetreatEvent(Guid.NewGuid(),"running",1,4,4,4,0,100,60,45,
            false,-18,0,0) { PressureTrigger=model.Revision } };
        var died = Sample(true,model);
        died[1] = died[1] with { Life="Dead",Health=null,MaxHealth=null };
        write([.. bad,.. good,.. censored,.. died]);
        HuntDataset.Import(review,"C",file);
        Check(HuntDataset.ReviewShadow(review,model).Single(r => r.Phase=="*") is { Labelled:3,Losses:2,Unknown:1 } &&
            HuntDataset.Retreats(review).Single().Contains("pressureTrigger="+model.Revision),"capacity review");
        var corrupt = bad[0] with { Pressure=bad[0].Pressure! with { Elites=0 } };
        try { corrupt.Validate(); throw new Exception("wrong elite composition accepted"); }
        catch (InvalidDataException) { }
        var resourcesDb = db+".resources";
        var checkDb = db+".independent";
        var ready = new CombatSupport(new(0,0,null),1,50,1,0,0,0);
        var cooling = ready with { Ready=0,Cooling=1 };
        var deadPet = ready with { Pets=new(0,1,null) };
        Check(HuntLossModel.SupportKey(ready with { Pets=new(1,0,34) })=="low/ready" &&
            HuntLossModel.SupportKey(ready with { Pets=null })=="unknown/ready","low and unknown pets");
        foreach (var alias in new[]{"learn","validation","independent"})
        {
            var rows = new List<HuntTrainingFrame>();
            foreach (var variant in new[]{ready,cooling,deadPet})
                for (int i=0;i<32;i++)
                {
                    var triple = Sample(false);
                    triple[0] = triple[0] with { Pressure=triple[0].Pressure! with { Resources=variant } };
                    if (variant!=ready) triple[1]=triple[1] with { Health=38 };
                    rows.AddRange(triple);
                }
            var legacy=Sample(false);
            legacy[0]=legacy[0] with { Pressure=legacy[0].Pressure! with { Resources=null } };
            rows.AddRange(legacy);
            write(rows.ToArray());
            HuntDataset.Import(alias=="independent" ? checkDb : resourcesDb,alias,file);
        }
        var advanced = HuntDataset.Train(resourcesDb,"validation",HuntLossModel.SupportModel);
        var loaded = HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(advanced)),HuntLossModel.PressureModel)!;
        Check(loaded is { Train:96,Validation:96,Buckets.Count:3 } &&
            HuntDataset.PressureSummary(resourcesDb).Count()==8,"separate ready, cooldown, dead pet, legacy");
        var paired = HuntDataset.Compare(checkDb,"independent",model,loaded).Single(x=>x.Phase=="*");
        Check(paired.Labelled==96 && paired.Brier<paired.Baseline &&
            HuntDataset.Compare(checkDb,"independent",loaded,model).Single(x=>x.Phase=="*").Labelled==96,
            "v1 and v2 compare on common population");
        var spell = new CareAction(CareMethod.Skill,136);
        var careRules = new HuntCareSettings { Rules=[new(CareSubject.PlayerHealth,CareTiming.InCombat,spell)] };
        double? Predict(CombatSupport s)
        {
            var observer = new HuntPressureMonitor(4,3,loaded,clock,careRules);
            observer.Observe(world,generation,1,Survey(false),50);
            clock.Advance(1000);
            var care = CareFrame(true) with { HealthSkillReadiness=ImmutableDictionary<CareAction,SkillReadiness>.Empty
                .Add(spell,s.Cooling==1 ? SkillReadiness.Cooldown : SkillReadiness.Ready) };
            return observer.Observe(hurt with { ObservedPets=s.Pets },generation,2,Survey(false),50,care,50)!.Risk;
        }
        Check(Predict(ready)<.4 && Predict(cooling)>.7 && Predict(deadPet)>.7 &&
            Predict(ready with { Pets=null })==null,"support changes prediction without new reads");
        HuntDataset.Import(resourcesDb,"independent",file);
        var folder=db+".training";
        var trial=db+".trial";
        var run=HuntDataset.TrainAll(resourcesDb,"validation","independent",folder);
        Check(run.Training.SequenceEqual(["learn"]) && run.Batches.Length==3 &&
            run.Results.Single(x=>x.Model==HuntLossModel.SupportModel) is { Train:96,Validation:96,Status:"candidate" } &&
            run.Results.Single(x=>x.Model==HuntLossModel.Routes).Status=="insufficient" &&
            run.Results.Single(x=>x.Model==HuntLossModel.PressureModel).Status=="insufficient","fixed customer partitions");
        var staged=HuntDataset.Stage(folder,HuntLossModel.SupportModel,trial);
        Check(staged.FinalTest==96 && staged.Covered==96 && staged.Version==loaded.Revision &&
            staged.SplitEvidence=="aliases-only" && HuntDataset.Coverage(resourcesDb,HuntLossModel.SupportModel)
                .Count(x=>x.Contains("labelled=96 adverse=64 unknown=0 missingOrigin=96"))==3 &&
            Directory.GetFiles(trial).Length==2 && !File.ReadAllText(Path.Combine(trial,"trial.json")).Contains("independent"),
            "final test held apart and staging excludes source metadata");
        File.AppendAllText(Path.Combine(folder,HuntLossModel.SupportModel+".json")," ");
        try { HuntDataset.Stage(folder,HuntLossModel.SupportModel,trial+"-modified"); throw new Exception("changed model"); }
        catch (InvalidDataException) { }
        try { HuntDataset.TrainAll(resourcesDb,"validation","validation",folder+"-bad"); throw new Exception("same holdout"); }
        catch (InvalidDataException) { }
        var train=db+".pace";
        foreach(var source in new[]{"P","Q","R"})
        {
            var origin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.85.1226");
            var flights=Enumerable.Range(0,80).Select(i=>
            {
                var safe=i<30;
                var hp=i<40?60:20;
                var seconds=safe?(source=="P"?12:7):1;
                return bad[0] with {Run=Guid.NewGuid(),Pressure=null,Retreat=new(Guid.NewGuid(),
                    safe?"safe":"died",1,4,safe?0:4,4,0,seconds*1000,hp,safe?40:0,false,null,null,0)};
            });
            var windows=Enumerable.Range(0,80).SelectMany(i=>
            {
                var rows=Sample(i<40);
                if(i is >=24 and <40 || i>=64) rows[1]=rows[1] with {Health=i<40?59:45};
                return rows;
            });
            write(flights.Concat(windows).Select(f=>f with {Origin=origin}).ToArray());
            HuntDataset.Import(train,source,file);
            if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} export)
                File.Copy(file,Path.Combine(export,"pace-"+source+".jsonl.gz"));
        }
        var trained=HuntDataset.Train(train,"Q",HuntLossModel.Retreats,"R");
        HuntLossModel LoadPredictor(HuntLossModel raw)=>HuntLossModel.Load(
            new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(raw)),raw.Model)!;
        var timing=LoadPredictor(trained);
        Check(timing.SafeTime(4,60,4)==new SafePace(30,12) && timing.SafeTime(3,60,4)==null &&
            timing.SafeTime(4,50,4)==null && timing.SafeTime(4,60,3)==null &&
            timing.EstimateRetreat(60,4)?.Seconds==9.25,"exclude deaths and holdout from survival estimate");
        var mid=LoadPredictor(model with {Train=160,Prior=.5,Buckets=model.Buckets.ToDictionary(x=>x.Key,
            x=>x.Value.Losses>0?new HuntLossBucket(80,50,.6):new HuntLossBucket(80,30,.4))});
        var middle=Sample(true,mid);
        Check(middle[0].Pressure?.Risk==.6,"pressure fixture");
        write(middle);
        HuntDataset.Import(train+".replay","R",file);
        Check(HuntDataset.ReplayPace(train+".replay",timing,mid).Single() is
            {Decision:"urgent",Windows:1,Severe:1,MeanSurvivalSeconds:12,MeanEscapeSeconds:12},
            "replay pressure and escape together");
        var round=Path.Combine(train+".series","round");
        HuntDataset.TrainSeries(train,"Q","R",round);
        var stagedTiming=HuntDataset.StageSelected(round,round+".trial",[HuntLossModel.Retreats,HuntLossModel.PressureModel]);
        var releaseFolder=Directory.CreateDirectory(round+".release").FullName;
        string Hash(string path)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        var archive=Path.Combine(releaseFolder,"fixture.zip");
        var receipt=Path.Combine(releaseFolder,"hunt-release.json");
        File.WriteAllText(archive,"fixture");
        var entries=stagedTiming.Select(s=>
        {
            var proof=Path.Combine(round+".trial",s.Model,"trial.json");
            return new HuntDataset.ReleaseEntry(s.Model==HuntLossModel.Retreats?"Retreat":"Pressure",
                s.Model,s.Trial!.Version,Hash(proof),File.ReadAllText(proof));
        }).ToArray();
        File.WriteAllText(receipt,JsonSerializer.Serialize(new HuntDataset.ReleaseReceipt(1,"1.0.85.1226",
            "fixture.zip",Hash(archive),DateTimeOffset.UnixEpoch,entries)));
        HuntLossModel Published(string name)=>HuntLossModel.Load(new MemoryStream(
            File.ReadAllBytes(Path.Combine(round,name+".json"))),name)!;
        var publishedRetreat=Published(HuntLossModel.Retreats);
        var publishedPressure=Published(HuntLossModel.PressureModel);
        foreach(var scenario in new[]{"time","off","shadow","changed","stale","reserve","wrongClass","weak","generation"})
        {
            var game=FreeGame(Survey(scenario!="changed").Units.ToArray());
            game.Monsters=game.Monsters with {Publication=scenario=="stale"?2:3};
            game.World=hurt;
            game.PairSurvey=false; // Isolate pressure triggers from independent group-size decisions.
            game.LastWorldVersion=2;
            game.WorldGeneration=generation;
            if(scenario=="generation") game.CurrentMonsterRead=_=>
            {
                game.WorldGeneration=Guid.NewGuid();
                return Task.FromResult<HuntMonsters?>(game.Monsters);
            };
            game.CurrentPressure=middle[0].Pressure! with {HealthLossPerSecond=scenario=="reserve"?4:5,
                Support=scenario=="weak"?19:80};
            var learn=new CombatLearningSession(4,new SequenceSink(),NoOpAppLogger.Instance,
                scenario=="shadow"?CombatLearningMode.Shadow:CombatLearningMode.Adaptive,clock,owner:Scope);
            var bot=new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[],[],clock,new FakeHuntNavigation(),
                learning:learn,collectTargets:true,targetClass:(byte)(scenario=="wrongClass"?3:4),
                escapeEnabled:true,applyPressureModel:true,applySafeTime:scenario!="off",retreatModel:timing);
            await bot.TickAsync(default);
            var timed=bot.TrainingContext().Retreat;
            Check((timed!=null)==(scenario=="time"),"timed escape "+scenario);
            if(timed!=null)
            {
                Check(timed.TimeTrigger==game.CurrentPressure && timed.SafeTime==new SafePace(30,12),"record escape decision");
                HuntDataset.VerifyTimeTrigger(timed,4,mid);
                try {HuntDataset.VerifyTimeTrigger(timed with {TimeTrigger=timed.TimeTrigger! with {Risk=.55}},4,mid);
                    throw new Exception("forged pressure");}
                catch(InvalidDataException){}
                var row=middle[0] with {Publication=Math.Max(middle[0].Publication,game.Monsters.Publication+1),
                    Retreat=timed,Policy=bot.TrainingPolicy(mid)};
                row.Validate();
                var trigger=Sample(true,publishedPressure)[0].Pressure!;
                Check(trigger is {Risk:>=.5 and <.7,Support:>=20},"published pressure evidence");
                var verified=timed with {Model=publishedRetreat.Revision,PressureTrigger=publishedPressure.Revision,
                    TimeTrigger=trigger,PredictedFailure=publishedRetreat.RetreatRisk(60,4),
                    Estimate=publishedRetreat.EstimateRetreat(60,4),SafeTime=publishedRetreat.SafeTime(4,60,4)};
                var policy=row.Policy! with {Retreat=publishedRetreat.Revision,Pressure=publishedPressure.Revision};
                var pilot=row with {Origin=new(Guid.NewGuid(),Guid.NewGuid(),"1.0.85.1226"),Policy=policy,
                    Pressure=trigger,Publication=20,At=100000};
                HuntTrainingFrame Outcome(string result,int ms)=>pilot with
                {
                    Run=Guid.NewGuid(),Retreat=verified with {Id=Guid.NewGuid(),Result=result,DurationMs=ms,
                        Pursuers=result=="safe"?0:4,MinimumHealth=result=="died"?0:40,
                        Clearance=result=="safe"?new(1,2,3,4,1000,0):null}
                };
                var evidence=train+".evidence";
                write([Outcome("safe",10000),Outcome("safe",15000),Outcome("died",3000),Outcome("stuck",2000),
                    Outcome("timeout",45000),Outcome("running",1000)]);
                HuntDataset.Import(evidence,"new",file);
                if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} export)
                    File.Copy(file,Path.Combine(export,"timing-follow.jsonl.gz"));
                var report=HuntDataset.PaceEvidence(receipt,round,evidence);
                Check(report is {IndependentCustomers:0,NeedsReview:true} && report.Groups.Single() is
                    {Independent:true,TestedClass:true,Started:6,Safe:2,ConfirmedSafe:2,Deaths:1,Stuck:1,
                        Timeout:1,Unknown:1,LateSafe:1,MeanSafeErrorSeconds:.5,MeanSafeAbsoluteErrorSeconds:2.5},
                    "timing review keeps failures and unknowns outside successful duration errors");
                write([Outcome("safe",10000) with {Retreat=verified with {SafeTime=new(30,13)}}]);
                HuntDataset.Import(evidence+".tamper","new",file);
                try {HuntDataset.PaceEvidence(receipt,round,evidence+".tamper");throw new Exception("forged time");}
                catch(InvalidDataException ex) when(ex.Message=="Retreat timing estimate mismatch") {}
                try {(row with {Policy=row.Policy! with {ApplySafeTime=false}}).Validate();throw new Exception("disabled time trigger");}
                catch(InvalidDataException){}
            }
        }
        foreach (var scenario in new[]{"shadow","early","full","changed","sparse","slow","safe"})
        {
            var game = FreeGame(Survey(scenario is not ("changed" or "safe")).Units.ToArray());
            game.World = scenario=="full"?hurt with {PlayerHealth=new(100,100)}:hurt;
            game.PairSurvey=false; // Isolate pressure triggers from independent group-size decisions.
            game.LastWorldVersion = 2;
            game.CurrentPressure = scenario switch
            {
                "sparse" => bad[0].Pressure! with { Support=19 },
                "slow" => bad[0].Pressure! with { HealthLossPerSecond=1 },
                "safe" => good[0].Pressure,
                _ => bad[0].Pressure
            };
            var bot = new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[],[],clock,
                new FakeHuntNavigation(),escapeEnabled:true,applyPressureModel:scenario!="shadow");
            await bot.TickAsync(default);
            Check((bot.TrainingContext().Retreat != null)==(scenario is "early" or "full"),"pressure intervention "+scenario);
            if (scenario is "early" or "full") Check(bot.TrainingContext().Retreat!.PressureTrigger==model.Revision,"track early retreat");
        }
    }

    private static async Task VerifySupportAsync(HuntWorld world,HuntMonsters monsters)
    {
        var spell = new CareAction(CareMethod.Skill,136);
        var rules = new HuntCareSettings { Rules=[
            new(CareSubject.PlayerHealth,CareTiming.InCombat,spell),
            new(CareSubject.PlayerHealth,CareTiming.Always,spell),
            new(CareSubject.PlayerHealth,CareTiming.AfterCombat,CareSkill),
            new(CareSubject.PetHealth,CareTiming.Always,CareSkill),
            new(CareSubject.PlayerHealth,CareTiming.Always,CarePotion)] };
        var slots = ImmutableDictionary<CareAction,ImmutableArray<CareBindingReadings>>.Empty
            .Add(spell,[new(1,0,"D4",true)]);
        var gcd = new SkillCooldown(0,0,0,0,0,0,1,1,500);
        var cd = new SkillCooldown(136,1,500,0,0,0,0,0,0);
        ImmutableArray<SkillCooldown> cooldowns = [];
        var reader = new FakeReader
        {
            World=world,
            CareRead=() => new(CareFrame(true),true)
            {
                RequiredCareActionCount=1,
                CareActions=new(10,cooldowns,false,[spell],slots)
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader,NoOpAppLogger.Instance);
        CombatSupport Measure(HuntCareSnapshot? snapshot,int age)
        {
            var meter = new HuntPressureMonitor(4,3,null,new Clock(),rules);
            return meter.Observe(world,Guid.NewGuid(),1,monsters,0,snapshot,age)!.Resources!;
        }
        foreach (var mode in new[]{"ready","cooldown","global","both"})
        {
            cooldowns = mode switch { "ready"=>[], "global"=>[gcd], "both"=>[gcd,cd], _=>[cd] };
            var old = await provider.ReadHuntWorldPublicationAsync(default);
            var care = await provider.ReadCareAsync(default,true);
            var publication = await provider.ReadHuntWorldPublicationAsync(default);
            var paired = provider.CareFor(publication);
            Check(paired.Snapshot==care && provider.CareFor(old).Snapshot==null &&
                provider.CareFor(publication with { Stamp=publication.Stamp with { Generation=Guid.NewGuid() } }).Snapshot==null,
                "same-session earlier care publication");
            var resources = Measure(paired.Snapshot,paired.AgeMs);
            Check(resources.Skills==1 && HuntLossModel.SupportKey(resources).EndsWith("/"+(mode=="both"?"cooldown":mode)),
                "care skill "+mode);
            Check(Measure(care,1001).Unknown==1 && Measure(care with { InCombat=false },10).Unknown==1 &&
                Measure(care with { Session=Scope with { Player=Guid.NewGuid() } },10).Unknown==1,"reject stale or wrong care state");
        }
        slots = slots.SetItem(spell,[new(1,0,null,false)]);
        cooldowns = [];
        await provider.ReadCareAsync(default,true);
        Check(provider.CareFor(await provider.ReadHuntWorldPublicationAsync(default)).Snapshot==null,"partial cannot renew cooldown");
    }
}
