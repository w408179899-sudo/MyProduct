using System.IO.Compression;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Diagnostics;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow.AddMinutes(-5);
        internal long Ms;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ms;
        public override DateTimeOffset GetUtcNow() => _start.AddMilliseconds(Ms);
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception(reason);
    }

    internal static async Task<int> UpgradeFixture(string config, int expected)
    {
        var dir = new DirectoryInfo(config);
        Check(dir.Name=="config" && dir.Parent?.Name=="install" &&
            dir.Parent.Parent?.Name.StartsWith("wow-real-upgrade-",StringComparison.Ordinal)==true &&
            string.Equals(dir.Parent.Parent.Parent?.FullName,Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase), "isolated updater fixture required");
        var account = Guid.Parse("0a2dc688-941a-49a9-a22c-2e2cfe8c959b");
        var session = new SkillGameSession(1,2,3,Guid.Parse("2dbbe068-0f46-4baf-bc61-e3eacf4c40aa"),4);
        var key = CombatLearningStore.Profile(account,session.Player,4,"upgrade")!;
        var clock = new Clock();
        var enemy = Guid.NewGuid();
        var world = new HuntWorld(session,new(4,new(1,2,3),clock.GetUtcNow()),HuntLife.Alive,
            new(enemy,50,true,false),null,14) { PlayerHealth=new(100,100),PlayerInCombat=true };
        var log = new InMemoryAppLogger();
        await using (var store = new CombatLearningStore(config,log))
        {
            var role=CombatLearningStore.Profile(account,session.Player,4,"hunt-role-v1")!;
            var previous=await store.RestorePlacesAsync(key,role,4,session.Map,DateTimeOffset.UtcNow,default);
            Check(previous.Length==expected && previous.All(x=>x.Reason=="blocked"),
                "place evidence survives rollback and upgrade without double counting");
            var context=new HuntTrainingContext(HuntState.Explore,false,null,Owner:session,Blocks:0);
            var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,HuntLossModel.Embedded?.Revision);
            var recorder=new HuntTrainingRecorder(session.Player,4,"Collect",f=>store.RecordHunt(key,f,role),
                ()=>context,clock,MonsterAvoidanceSettings.Default,policy);
            var generation=Guid.NewGuid();
            world=world with {PlayerInCombat=false,PeaceConfirmed=true};
            recorder.Observe(world,generation,1,false);
            recorder.Survey(new(session,[new(enemy,77,"",new(4,5,6),Level:14)]){Publication=2});
            var choice=new TargetChoice([new(0,false,false,0,0,0,5,3,false)],0,0,null,100,100,0,
                clock.GetUtcNow().ToUnixTimeMilliseconds()) {Places=new([new(4,5,6,0,0,0,null)],null,0,false)};
            context=context with {Nominated=enemy,Intended=enemy,Choice=choice,ChoiceId=enemy};
            recorder.Observe(world,generation,3,false);
            clock.Ms=200;
            context=context with {Blocks=1};
            recorder.Observe(world,generation,4,false);
        }
        if (expected==2)
        {
            await using var read = new CombatLearningStore(config,log);
            var export = Path.Combine(config,"pending.jsonl.gz");
            var dataset = Path.Combine(config,"combined.db");
            Check(read.ExportHunt(account,export)==9 && HuntDataset.Import(dataset,"A",export)==(9,0) &&
                HuntDataset.Import(dataset,"A",export)==(0,9) &&
                HuntDataset.Places(dataset).Single() is {Result:"blocked",Count:3} &&
                HuntDataset.Batches(dataset).First() is { Installations.Length:1,Roles:1,MissingOrigin:0 },
                "retain unexported frames and stable aliases through rollback and upgrade");
            Console.WriteLine("PASS Hunt retention, append and deduplication across three sessions including restored places");
        }
        return 0;
    }

    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("hunt-v3-");
        try { Test(root.FullName).GetAwaiter().GetResult(); }
        finally { root.Delete(true); }
    }

    private static async Task Test(string root)
    {
        var clock = new Clock();
        var session = new SkillGameSession(1,2,3,Guid.NewGuid(),4);
        var generation = Guid.NewGuid();
        var enemy = Guid.NewGuid();
        var world = new HuntWorld(session, new(4, new(1,2,3), clock.GetUtcNow()), HuntLife.Alive,
            new(enemy,50,true,false), null,14) { PlayerHealth = new(100,100), PlayerInCombat = true };
        var changes = new List<HuntTrainingFrame>();
        var intent = new HuntTrainingContext(HuntState.Approach, false, null, enemy, Owner: session, Intended: enemy);
        var changeRecorder = new HuntTrainingRecorder(session.Player, 4, "Collect", changes.Add, () => intent, clock);
        changeRecorder.Observe(world, generation, 1, false);
        var nextEnemy = Guid.NewGuid();
        intent = intent with { Nominated = nextEnemy, Intended = nextEnemy, Change = new(generation, enemy, "movingSwitch", 25),
            Planned = new(generation, nextEnemy, new(20, 10, false, false)) };
        changeRecorder.Observe(world, generation, 2, false);
        Check(HuntTrainingFrame.Unpack(changes[^1].Pack()) is { ApproachChangeReason: "movingSwitch", PreviousWalk: 25 },
            "record a switch from the observed target");
        intent = intent with { Nominated = enemy, Intended = enemy, Change = new(generation, Guid.NewGuid(), "timeout") };
        changeRecorder.Observe(world, generation, 3, false);
        Check(changes[^1].ApproachChangeReason == null, "ignore unobserved intermediate targets");
        var frames = new List<HuntTrainingFrame>();
        await VerifySkills(Path.Combine(root,"skills"),world);
        var recorder = new HuntTrainingRecorder(session.Player,4,"Collect",frames.Add,
            () => new(HuntState.Fight,false,null,enemy,enemy),clock,MonsterAvoidanceSettings.Default);
        recorder.Observe(world,generation,1,false);
        var embedded = typeof(HuntLossModel).Assembly.GetManifestResourceNames().Contains("Wow.HuntLoss.json");
        Check(embedded == frames[0].ShadowLoss.HasValue && embedded == (frames[0].ShadowModel != null),
            "optional embedded candidate and recorded prediction disagree");
        var survey = new HuntMonsters(session,[new(enemy,77,"PRIVATE",new(4,5,6),Target:session.Player)]);
        recorder.Survey(survey);
        clock.Ms = 1000;
        recorder.Observe(world,generation,1,false);
        Check(frames.Count == 1 && frames[0].Units is null, "duplicate publication");
        recorder.Observe(world,generation,2,false);
        Check(frames[1].Units is [{ Entry:77, Threat:true }] && frames[1].Threats == 1 &&
            frames[1].Units![0].Token == frames[1].Target && frames[1].Engaged == frames[1].Target &&
            frames[1].Rules != null,"monster linkage");
        clock.Ms = 2000;
        recorder.Survey(survey);
        recorder.Observe(world,generation,3,false);
        Check(frames[^1] is {Units:null,SurveyIssue:"stale"}, "duplicate survey must age out");
        recorder.Survey(new(session with { Map = 5 },[]));
        clock.Ms = 3000;
        recorder.Observe(world,generation,4,false);
        Check(frames[^1].Units is null, "foreign survey");
        recorder.Survey(new(session,[]));
        clock.Ms = 4000;
        recorder.Observe(world with { PlayerHealth = new(80,100) },generation,5,true);
        Check(frames[^1].Threats == 0 && frames[^1].Hp == 80,"empty survey is known");
        recorder.Observe(world,Guid.NewGuid(),1,false);
        Check(frames[^1].Run != frames[0].Run && frames[^1].Units is null,"generation reset");
        recorder.Observe(world with { Session = session with { Player = Guid.NewGuid() } },generation,7,false);
        Check(frames.Count == 6,"wrong player");
        var patrol = new List<HuntTrainingFrame>();
        var path = new HuntTrainingRecorder(session.Player,4,"Collect",patrol.Add,
            () => new(HuntState.Fight,false,null),clock,MonsterAvoidanceSettings.Default);
        var walker = Guid.NewGuid();
        path.Observe(world,generation,1,false);
        void Walk(int v, int x, MonsterRank rank = MonsterRank.Normal)
        {
            clock.Ms += 1000;
            path.Survey(new(session,[new(walker,88,"patrol",new(x,2,3),Aggressive:true){Rank=rank}]));
            path.Observe(world,generation,v,false);
        }
        Walk(2,36);
        Walk(3,33);
        Check(patrol[^1].Units![0].VelocityX == null,"two sightings cannot establish heading");
        Walk(4,30);
        Check(patrol[^1].Units![0].VelocityX == -3 && HuntLossModel.Exposure(patrol[^1]) == "incoming",
            "ordinary patrol crossing configured range");
        Walk(5,33);
        Check(patrol[^1].Units![0].VelocityX == null,"reversal invalidates forecast");
        Walk(6,51,MonsterRank.Elite);
        Walk(7,48,MonsterRank.Elite);
        Walk(8,45,MonsterRank.Elite);
        Check(HuntLossModel.Exposure(patrol[^1]) == "incoming-high","elite forecast");
        var approach = patrol[^1];
        clock.Ms += 1000;
        path.Survey(new(session,[new(walker,88,"patrol",new(42,2,3),Aggressive:true){Rank=MonsterRank.Elite}])
            {Incomplete=true, CarriedUnits=[walker]});
        path.Observe(world,generation,9,false);
        var carried = patrol[^1];
        carried.Validate();
        Check(carried.Units is [{Carried:true,VelocityX:null}] && HuntLossModel.Exposure(carried)=="partial",
            "carried position is not a fresh patrol sighting");
        Walk(10,39,MonsterRank.Elite);
        Check(patrol[^1].Units is [{Carried:false,VelocityX:null}], "carried middle sample cannot establish velocity");
        path.Observe(world,Guid.NewGuid(),1,false);
        Check(HuntLossModel.Exposure(patrol[^1]) == "unobserved","no patrol carryover");

        string FileAt(string file) => Path.Combine(root,file);
        var account = Guid.NewGuid();
        var key = CombatLearningStore.Profile(account,session.Player,4,"test")!;
        var log = new InMemoryAppLogger();
        await using (var store = new CombatLearningStore(root,log))
        {
            foreach (var frame in frames) store.RecordHunt(key,frame);
            store.RecordHunt(CombatLearningStore.Profile(Guid.NewGuid(),session.Player,4,"test")!,frames[0] with { Run=Guid.NewGuid() });
        }
        var export = FileAt("a.jsonl.gz");
        var dataset = FileAt("combined.db");
        await using var read = new CombatLearningStore(root,log);
        var cancelled = FileAt("cancelled.jsonl.gz");
        File.WriteAllText(cancelled,"existing");
        using (var staged=read.PrepareHuntExport(account,cancelled))
            Check(staged.Count==6 && staged.Bytes>0 && staged.First<=staged.Last &&
                File.ReadAllText(cancelled)=="existing","preview must not replace a destination");
        Check(File.ReadAllText(cancelled)=="existing" && !Directory.EnumerateFiles(root,"cancelled*.tmp").Any(),
            "cancel preview retains original and discards staged data");
        Check(read.ExportHunt(account,export) == 6 && read.ExportHunt(null,FileAt("all.jsonl.gz")) == 7,"account filter");
        using (var r = new StreamReader(new GZipStream(File.OpenRead(export),CompressionMode.Decompress)))
        {
            var text = r.ReadToEnd();
            Check(CombatSequenceModel.SeedSha256 is {Length:64} hash && text.Contains(hash),
                "export carries the embedded sequence fingerprint");
            foreach (var forbidden in new[]{"PRIVATE",key,session.Player.ToString(),account.ToString(),enemy.ToString()})
                Check(!text.Contains(forbidden),"privacy");
        }
        Check(HuntDataset.Import(dataset,"A",export) == (6,0),"import");
        Check(HuntDataset.Import(dataset,"A",FileAt("combat-learning.db")) == (1,6),"mixed format dedup");
        Check(HuntDataset.Import(dataset,"A",export) == (0,6),"repeat import");
        Check(HuntDataset.Batches(dataset).Count()==2 && HuntDataset.Batches(dataset).First() is
            { Installations.Length:1,Roles:1,MissingOrigin:0 } && HuntDataset.Batches(dataset).Last().Roles==2,
            "stable installation across profiles, distinct roles");
        Check(HuntDataset.Summary(dataset).Single().Contains("frames=7 health=7 surveys=2"), "import quality summary");
        try { HuntDataset.Import(dataset,"B",export); throw new Exception("source changed"); }
        catch (InvalidDataException) { }
        try { HuntDataset.Train(dataset,"B"); throw new Exception("missing holdout"); }
        catch (InvalidDataException) { }
        var second = FileAt("b.jsonl.gz");
        var run = Guid.NewGuid();
        void Write(params HuntTrainingFrame[] rows)
        {
            using var file = new StreamWriter(new GZipStream(File.Create(second),CompressionLevel.Fastest));
            foreach (var row in rows) file.WriteLine(JsonSerializer.Serialize(row));
        }
        var large = FileAt("large.jsonl.gz");
        var padded = JsonSerializer.SerializeToUtf8Bytes(frames[0]);
        using (var stream = new GZipStream(File.Create(large), CompressionLevel.Fastest))
        {
            stream.Write(new byte[] { 0xef, 0xbb, 0xbf });
            stream.Write(padded);
            stream.Write(Enumerable.Repeat((byte)' ', 32768).ToArray());
            stream.Write("\r\n"u8);
            stream.Write(padded);
        }
        Check(HuntDataset.Read(large).Count() == 2, "large UTF-8 frame, BOM, CRLF and final line");
        using (var stream = new GZipStream(File.Create(large), CompressionLevel.Fastest))
            stream.Write(new byte[HuntTrainingFrame.MaximumBytes + 5]);
        try { HuntDataset.Read(large).ToArray(); throw new Exception("oversized line accepted"); }
        catch (InvalidDataException) { }
        try { HuntTrainingFrame.Unpack(File.ReadAllBytes(large)); throw new Exception("oversized frame accepted"); }
        catch (InvalidDataException) { }
        var flights = FileAt("flights.db");
        // Synthetic releases below have their own policy and model revisions. Do not
        // attribute the test host's live prediction to those historical fixtures.
        var syntheticSeed=frames[0] with { ShadowModel=null, ShadowLoss=null };
        VerifyCapacity(root,syntheticSeed,second,Write);
        VerifyCycles(root,frames[0],second,Write,world);
        VerifyPacks(root,syntheticSeed,second,Write);
        await VerifyPatrols(root,syntheticSeed,second,Write,world);
        await VerifyClearance(root,frames[0],second,Write,world);
        var isolated = FileAt("batches.db");
        var origin = new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.31.1225");
        var diagnostics=new List<HuntTrainingFrame>();
        var probe=new HuntTrainingRecorder(session.Player,4,"Collect",diagnostics.Add,
            ()=>new(HuntState.Fight,false,null),clock,MonsterAvoidanceSettings.Default);
        probe.Observe(world,generation,1,false);
        foreach(var issue in new[]{"partial","contacts","both","complete"})
        {
            clock.Ms+=1000;
            probe.Survey(survey with {Incomplete=issue is "partial" or "both",
                Contacts=issue is "contacts" or "both"?[new(enemy,new(1,2,3),null)]:[]});
            probe.Observe(world,generation,diagnostics.Count+1,false);
        }
        Check(diagnostics.Skip(1).Take(3).All(f => f.ConfirmedThreats==1) && diagnostics[^1].ConfirmedThreats==null,
            "all partial surveys carry explicit confirmed counts");
        var workers = FileAt("workers");
        var logs = Directory.CreateDirectory(Path.Combine(workers, Guid.NewGuid().ToString("N"), "logs"));
        Directory.CreateDirectory(Path.Combine(workers, Guid.NewGuid().ToString("N")));
        string LogSample(int seconds, int version, double ms) => FileLogCodec.Encode(
            new(clock.GetUtcNow().AddSeconds(seconds), "info", "hunt.pressure.survey",
                new Dictionary<string, object?> { ["publication"] = version, ["elapsedMs"] = ms, ["complete"] = true }, null));
        var overlap = LogSample(30, 1, 10);
        File.WriteAllLines(Path.Combine(logs.FullName, "archive.log"), [LogSample(0, 1, 5), overlap]);
        File.WriteAllLines(Path.Combine(logs.FullName, "latest.log"), [overlap, LogSample(60, 2, 30), "hunt.pressure.survey"]);
        var costs = HuntDataset.SurveyCost(workers).OrderByDescending(row => row.Calls).ToArray();
        Check(costs.Length == 2 && costs[0] is { Calls:3, NewSurveys:2, Complete:2, Invalid:1,
            CallsPerMinute:2, MedianMs:10, P95Ms:30 } && costs[1].Calls == 0, "worker logs and rotated overlap");
        var surveysDb=FileAt("surveys.db");
        var published = survey with { Publication = 10 };
        clock.Ms += 1000;
        probe.Observe(world,generation,11,false,publishedSurvey:published,publishedAgeMs:500);
        Check(diagnostics[^1] is {SurveyVersion:10,SurveyComplete:true,SurveyAgeMs:500,Threats:1,Pressure:null},
            "published survey must supersede the cached list without a pressure result");
        diagnostics[^1].Validate();
        clock.Ms += 1100;
        probe.Observe(world,generation,12,false,publishedSurvey:published,publishedAgeMs:1600);
        Check(diagnostics[^1] is {Units:null,SurveyIssue:"stale"}, "published survey must retain its original age");
        clock.Ms += 1000;
        probe.Observe(world,generation,13,false,publishedSurvey:published with {Publication=13},publishedAgeMs:0);
        Check(diagnostics[^1].Units == null, "survey must precede the world publication");
        var mixed = published with { Incomplete=true, InheritedTargets=[enemy], InheritedFactions=[enemy] };
        clock.Ms += 1000;
        probe.Observe(world,generation,14,false,publishedSurvey:mixed,publishedAgeMs:200);
        var inherited = diagnostics[^1];
        inherited.Validate();
        Check(inherited is {Threats:1,ConfirmedThreats:0,Units:[{InheritedTarget:true,InheritedFaction:true}]} &&
            HuntLossModel.Key(inherited).Contains("/at-least-0/"), "inherited attack is not a confirmed threat");
        try { (inherited with { ConfirmedThreats=1 }).Validate(); throw new Exception("inherited threat counted"); }
        catch (InvalidDataException) { }
        var many = mixed with { Units = mixed.Units.Concat(Enumerable.Range(0,25)
            .Select(_ => mixed.Units[0] with { Id=Guid.NewGuid() })).ToArray() };
        clock.Ms += 1000;
        probe.Observe(world,generation,15,false,publishedSurvey:many,publishedAgeMs:200);
        diagnostics[^1].Validate();
        Check(diagnostics[^1] is {Threats:26,ConfirmedThreats:25,Units.Length:24}, "confirmed threats use full list");
        diagnostics.RemoveRange(diagnostics.Count-5,5);
        Write(diagnostics.ToArray());
        HuntDataset.Import(surveysDb,"local",second);
        var coverage=HuntDataset.SurveyReport(surveysDb).Single();
        var distinct = new HuntDataset.SurveyCoverage("local",4,4,"Fight","test");
        var same = diagnostics[^1] with { SurveyVersion = 2, Threats = 1 };
        distinct.Add(same);
        distinct.Add(same with { Publication = 6 });
        distinct.Add(same with { Run = Guid.NewGuid() });
        distinct.Add(same with { SurveyVersion = null });
        var searches = new HuntDataset.SurveyCoverage("local",4,4,"Approach","test");
        searches.Add(same with { Search = new(1, same.At, false, 2, 2, 0) { SurveyIssue = "contacts" } });
        Check(searches.PartialSearchIssues["contacts"] == 1 && searches.PartialWithMultipleCandidates == 1,
            "search issue belongs to the original survey");
        searches.Add(same with { Search = new(2, same.At, true, 2, 1, 0) });
        searches.Add(same with { Search = new(3, same.At, true, 2, 0, 2) });
        Check(searches is { Searches: 3, PartialWithCandidates: 1, CompleteWithCandidates: 1,
            CompleteWithoutCandidates: 1, CompleteWithChoice: 0 }, "search coverage by completeness");
        Check(distinct is { Frames:4, DistinctSurveys:2, DistinctComplete:2, DistinctCompleteThreats:2,
            UnversionedFrames:1 }, "count each survey once within a run");
        Check(coverage.Frames==5 && coverage.CompleteThreats==1 &&
            new[]{"missingUnknown","partial","contacts","both","complete"}.All(k=>coverage.Surveys[k]==1),
            "distinguish contact and partial published surveys");
        try {(diagnostics[^1] with {SurveyIssue="partial"}).Validate();throw new Exception("inconsistent survey");}
        catch(InvalidDataException) {}
        var loot = frames[0] with { Phase="Loot", Life="Alive", Combat=false, Health=100, MaxHealth=100,
            SurveyVersion=1, Publication=2, SurveyAgeMs=250, Units=[], Visible=0, Threats=0, SurveyComplete=true };
        var fight = loot with { Seq=loot.Seq+1, Publication=3, At=loot.At+500, Phase="Fight", Combat=true, Health=80 };
        var exposure = new HuntDataset.SurveyCoverage("local",4,4,"Loot","test");
        exposure.RecordInterval(loot, fight);
        exposure.RecordInterval(loot with { SurveyComplete=false }, fight);
        exposure.RecordInterval(loot with { SurveyAgeMs=751 }, fight);
        exposure.RecordInterval(loot with { Visible=1 }, fight);
        exposure.RecordInterval(loot, fight with { Seq=fight.Seq+1 });
        Check(exposure.Exposure["clear"] is {Intervals:1, DurationMs:500, CombatStarts:1, HealthDrops:1} &&
            exposure.Exposure["clear"].PhaseChanges["Fight"]==1 &&
            exposure.Exposure["unknown"].Intervals==3, "phase exposure excludes gaps and distinguishes incomplete surveys");
        var sightings = new HuntDataset.SurveyCoverage("local",4,4,"Loot","test");
        var nearbyLoot = loot with { SurveyComplete=false, Visible=1,
            Units=[new(1,1,loot.Level,0,true,false,loot.X,loot.Y,loot.Z)], Engaged=0 };
        Check(HuntLossModel.Exposure(nearbyLoot with { Units=[nearbyLoot.Units![0] with { InheritedFaction=true }] })=="partial",
            "inherited faction cannot establish ordinary aggression");
        var currentLoot = nearbyLoot with { ConfirmedThreats=0, Run=Guid.NewGuid() };
        currentLoot.Validate();
        sightings.Add(currentLoot, false);
        sightings.Add(nearbyLoot, true);
        Check(sightings.PartialEvidence["observed"].Labelled==1 && sightings.PartialEvidence["untracked"].Losses==1,
            "explicit zero is distinct from missing evidence");
        sightings.Add(nearbyLoot with { Publication=3 }, false);
        sightings.Add(nearbyLoot with { Run=Guid.NewGuid() }, null);
        sightings.Add(loot with { Run=Guid.NewGuid() }, false);
        sightings.Add(loot with { Run=Guid.NewGuid(), SurveyAgeMs=751 }, true);
        sightings.Add(loot with { Run=Guid.NewGuid(), Combat=true }, true);
        Check(sightings.OutOfCombatEnvironment.Count==2 &&
            sightings.OutOfCombatEnvironment["partial/near"] is { Labelled:2, Losses:1, Unknown:1 } &&
            sightings.OutOfCombatEnvironment["complete/none-observed"] is { Labelled:1, Losses:0 },
            "distinct out-of-combat sightings preserve partial positive evidence and unknown outcomes");
        var rowsA = frames.Take(5).Select(f => f with { Origin=origin,Run=run }).ToArray();
        {
            var baseline = FileAt("before.db");
            var experiment = FileAt("after.db");
            var policy = new HuntPolicy("Free",null,null,null,null,false,false,false,true,false,false,frames[1].ShadowModel);
            var mob = frames[1].Units!.Single() with { Rank=0, Level=14 };
            var seed = rowsA[1] with { Policy=policy,Units=[mob],SurveyAgeMs=0 };
            Check(seed.SurveyComplete==true && frames[0].SurveyComplete==null,"full survey and missing survey");
            HuntTrainingFrame Sample(int i) => seed with { Seq=i,Publication=i,At=seed.At+i*1000 };
            TargetChoice Pick(int i,int kills) => new([new(0,false,true,0,0,0,1,1,true)],
                0,0,null,100,100,kills,Sample(i).At,mob.Token);
            var episode = new RetreatEvent(Guid.NewGuid(),"running",1,1,1,1,0,0,40,32,false,null,null,1);
            HuntTrainingFrame[] samples =
            [
                Sample(1) with { Choice=Pick(1,0) },
                Sample(2) with { Threats=2,Visible=2,Units=[mob,mob with { Token=mob.Token+1 }],
                    Pressure=new(2,0,0,0,0,null,null,null),Retreat=episode },
                Sample(3) with { Life="Dead",Health=0,Phase="ReleaseSpirit",Retreat=episode with { Result="died",MinimumHealth=0 } },
                Sample(4) with { Life="Ghost",Health=0,Phase="ReachCorpse" },
                Sample(5) with { Phase="Care",SurveyComplete=false },
                Sample(6) with { ConfirmedKills=1,Choice=Pick(6,1) },
                Sample(8) with { ConfirmedKills=99 },
                Sample(9) with { ConfirmedKills=99,At=seed.At+20000 }
            ];
            Write(samples);
            HuntDataset.Import(baseline,"A",second);
            HuntDataset.Import(baseline,"A",second);
            var stats = HuntDataset.Performance(baseline).Single();
            Check(stats is { Segments:3, ObservedMs:5000, Deaths:1, Kills:1, DeadOrGhostMs:2000,
                PursuitObservedMs:1000,AdditionalPursuers:1,Retreats:1,Failed:1,UnfinishedCycles:1 } &&
                stats.Cycles["observedMultiple"] is { Deaths:1, CareMs:1000, Kills:1, Completed:1 },
                "field time excludes gaps, dead to ghost counted once, observed group and full cycle");
            var nextRun = Guid.NewGuid();
            Write(samples.Take(6).Select(f=>f with { Run=nextRun,At=f.At+30000,Choice=null,
                Life="Alive",Health=100,Retreat=null,ConfirmedKills=0,Policy=policy with { Reposition=true },
                Origin=origin with { Client="1.0.32.1225" } }).ToArray());
            HuntDataset.Import(experiment,"A",second);
            Check(HuntDataset.FieldCompare(baseline,experiment).Single() is { KillRateChange:-720, DeathRateChange:-720 }
                && !HuntDataset.FieldCompare(baseline,baseline).Any() &&
                !HuntDataset.FieldCompare(experiment,baseline).Any(),"pair forward only, report both benefits and costs");
            Write(seed with { Policy=policy with { ApplyExit=true } });
            try { HuntDataset.Import(experiment,"A",second); throw new Exception("invalid effective policy"); }
            catch (InvalidDataException) { }
        }
        Write(rowsA[2..]);
        Check(HuntDataset.Ingest(isolated,"A",second,true).Added==3 && !File.Exists(isolated),"preview must not create dataset");
        var later = HuntDataset.Ingest(isolated,"A",second,false);
        Write(rowsA[..4]);
        Check(HuntDataset.Ingest(isolated,"A",second,true) is { Added:2,Duplicates:2 } &&
            HuntDataset.Batches(isolated).Count()==1,"preview rolls back");
        var earlier = HuntDataset.Ingest(isolated,"A",second,false);
        Check(earlier is { Added:2,Duplicates:2 } && HuntDataset.Ingest(isolated,"A",second,false).AlreadyImported,
            "reverse overlapping batches");
        Write(rowsA[0] with { Run=Guid.NewGuid() });
        try { HuntDataset.Import(isolated,"B",second); throw new Exception("split installation"); }
        catch (InvalidDataException) { }
        Write(rowsA[0] with { Seq=6,Publication=9999,At=1 });
        try { HuntDataset.Import(isolated,"A",second); throw new Exception("out of order event"); }
        catch (InvalidDataException) { }
        var undoPreview=HuntDataset.PreviewUndo(isolated,later.Id.ToLowerInvariant(),HuntLossModel.Basic);
        Check(undoPreview is {OriginalAdded:3,Removed:1,Shared:2,RemovedRuns:0,RemainingFrames:4,
            Before:{Labelled:1,Adverse:1,Unknown:4},After:{Labelled:0,Unknown:4}} && HuntDataset.Summary(isolated).Single().Contains("frames=5 "),
            "preview uses current overlap and replays affected outcomes without changing source");
        Check(HuntDataset.Batches(isolated).Count()==2 && HuntDataset.Undo(isolated,later.Id)==1 &&
            HuntDataset.Summary(isolated).Single().Contains("frames=4 "),"undo keeps overlap and rolls back invalid batches");
        Check(HuntDataset.PreviewUndo(isolated,earlier.Id,HuntLossModel.Basic) is
            {OriginalAdded:2,Removed:4,Shared:0,RemovedRuns:1,RemainingFrames:0,After.Labelled:0},
            "preview recomputes ownership after overlapping batch removal");
        foreach (var alias in new[]{"B","C"})
        {
            var alternate = origin with { Installation=Guid.NewGuid() };
            var separate = Guid.NewGuid();
            Write(rowsA.Select(f=>f with { Run=separate,Origin=alternate }).ToArray());
            HuntDataset.Import(isolated,alias,second);
        }
        var rebuilt = FileAt("without-A.db");
        HuntDataset.RebuildWithout(isolated,"A",rebuilt);
        Check(HuntDataset.Batches(rebuilt).Select(b=>b.Source).SequenceEqual(["B","C"]) &&
            HuntDataset.Summary(rebuilt).Count()==2 && HuntDataset.Summary(isolated).Count()==3 &&
            HuntDataset.Train(rebuilt,"C") is { Train:1,Validation:1 },"rebuild excludes A, preserve B train and C held out");
        try { HuntDataset.RebuildWithout(isolated,"missing",FileAt("missing.db")); throw new Exception("empty exclusion"); }
        catch (InvalidDataException) { Check(!File.Exists(FileAt("missing.db")),"failed rebuild leaves no file"); }
        HuntTests.PressureAsync(FileAt("pressure.db"),FileAt("capacity-review.db"),second,Write).GetAwaiter().GetResult();
        var targetData = FileAt("targets.db");
        var near = new TargetOption(0,false,false,1,0,0,20,0,true);
        var alone = near with { Nearby=0, Distance=20.5 };
        await VerifyApproaches(root,frames[0],second,Write);
        await VerifyReturns(root,frames[0],second,Write);
        await VerifyRespawns(root,frames[0],second,Write);
        await VerifyAdds(root,frames[0],near,alone,second,Write);
        var targets = new List<HuntTrainingFrame>();
        foreach (var alias in new[]{"A","B"})
        {
            targets.Clear();
            for (int i=0; i<55; i++)
            {
                var first = frames[0] with
                {
                    Run=Guid.NewGuid(), At=10000, Seq=1, Publication=1, Nominated=1, Engaged=0, Target=1,
                    Health=100, MaxHealth=100, Life="Alive", ConfirmedKills=0,
                    Choice=new(i<25 ? [near,alone] : [alone,near],0,0,null,100,100,0,9950,1)
                };
                targets.Add(first);
                var end = first with { Seq=2, Publication=2, At=13000, Choice=null, Health=i<25 ? 80 : 90,
                    ConfirmedKills=1, LastKill=1 };
                if (i != 54) targets.Add(i switch
                {
                    50 => end with { LastKill=2 },
                    51 => end with { Seq=3 },
                    52 => end with { Engaged=2, ConfirmedKills=0, Health=60 },
                    53 => end with { At=24000 },
                    _ => end
                });
            }
            Write(targets.ToArray());
            HuntDataset.Import(targetData,alias,second);
        }
        var ranked = HuntDataset.Train(targetData,"B",HuntLossModel.Targets);
        var rankBytes = JsonSerializer.SerializeToUtf8Bytes(ranked);
        var ranker = HuntLossModel.Load(new MemoryStream(rankBytes),expected:HuntLossModel.Targets)!;
        Check(ranker is { Train:50,Validation:50,Unknown:10 } && ranker.Buckets.Count == 2 &&
            ranker.RankTargets([near,alone],100,100,4)==1 && ranker.RankTargets([near,alone],30,100,4)==0 &&
            ranker.RankTargets([near,alone],100,100,3)==0 &&
            HuntLossModel.Load(new MemoryStream(rankBytes)) == null,"only selected targets with known outcomes");
        HuntTests.TargetRiskAsync(ranker).GetAwaiter().GetResult();
        Check(HuntDataset.TargetSummary(targetData).All(x => x.Contains("choices=55 labelled=50 highLoss=25 unknown=5")),
            "target quality summary");
        var targetReview = FileAt("target-review.db");
        var riskOptions = new[]{near,alone};
        var suggestion = ranker.RankTargets(riskOptions,100,100,4);
        var trial = targets[50].Choice! with { Options=riskOptions, Model=ranker.Revision, Suggested=suggestion, Selected=suggestion };
        try { (targets[50] with { Choice=trial with { Model=null } }).Validate(); throw new Exception("unattributed intervention"); }
        catch (InvalidDataException) { }
        try { (targets[50] with { Choice=trial with { Suggested=0 } }).Validate(); throw new Exception("unmatched intervention"); }
        catch (InvalidDataException) { }
        Write(targets[50] with { Choice=trial },targets[51]);
        HuntDataset.Import(targetReview,"C",second);
        Check(HuntDataset.ReviewShadow(targetReview,ranker).Single(x => x.Phase=="*") is { Labelled:1,Losses:0 } &&
            HuntDataset.TargetSummary(targetReview).Single().Contains("suggested=1 applied=1"),"verify target prediction and selection");
        var start = new RetreatEvent(Guid.NewGuid(),"running",1,2,2,2,0,0,30,30,false,-18,0,0);
        var finish = start with { Result="safe", Pursuers=0, DurationMs=5200, MinimumHealth=16, Distinct=3 };
        var turn=new FlightTurn(900,2,30,21,0,1,2,40,32,0,null);
        var observed=finish with {Turns=[turn],FirstMotionMs=300,MaxPauseMs=120,Decision=new("leave",5,17,7,30,2)};
        Write(frames[0] with { Retreat=start },frames[1] with { Retreat=observed },
            frames[2] with { Retreat=start with { Id=Guid.NewGuid() } });
        HuntDataset.Import(flights,"A",second);
        HuntDataset.Import(flights,"A",second);
        var report = HuntDataset.Retreats(flights).ToArray();
        Check(report[0].Contains("estimates=1 learned=1 shortReserve=1 moved=1 meanStartMs=300 maxPauseMs=120 turns=1 redirectedFlights=1"),
            "separate startup delay, pauses and predicted reserve");
        Check(report.Length == 2 && report[0].Contains("result=safe episodes=1 withAdds=1 meanMs=5200 meanDropPoints=14")
            && report[1].Contains("result=unknown episodes=1"),"count unique escapes, censor incomplete data");
        foreach (var source in new[]{"A","B"})
        {
            var flightRun = Guid.NewGuid();
            Write(Enumerable.Range(1,40).Select(i => frames[0] with
            {
                Run=flightRun, Seq=i, Publication=i,
                Retreat=i <= 20 ? finish with { Id=Guid.NewGuid(), Turns=[turn,turn with {Ms=3000}] } :
                    finish with { Id=Guid.NewGuid(), StartHealth=12, MinimumHealth=0, Result="died" }
            }).ToArray());
            HuntDataset.Import(flights,source,second);
        }
        var verified=FileAt("retreat-confirmation.db");
        Write(frames[0] with {Publication=10,Retreat=finish with {Clearance=new(1,2,3,4,800,0),Pursuit=new(1,1,2,3,0),Potion=new(true,24,13)}},
            frames[1] with {Publication=11,Retreat=finish with {Id=Guid.NewGuid()}});
        HuntDataset.Import(verified,"confirmed",second);
        Check(HuntDataset.Performance(verified).Single() is {Safe:2,ConfirmedSafe:1} &&
            HuntDataset.Retreats(verified).Single().Contains("confirmedSafe=1 tracked=1 withPet=1 redirected=1 cutOff=1 damageStops=1 riskStops=0 potionAttempts=1 potionSent=1 hpRose=1"),"separate verified and legacy escapes");
        foreach(var source in new[]{"A","B"})
        {
            var examples=new List<HuntTrainingFrame>();
            for(int i=0;i<20;i++)
            {
                var f=frames[1] with {Run=Guid.NewGuid(),Battle=Guid.NewGuid(),Seq=1,Publication=2,
                    TargetMaximum=50,Units=[frames[1].Units![0] with {Level=14}]};
                examples.Add(f);
                examples.Add(f with {Seq=2,Publication=3,At=f.At+4000,Health=source=="A"?80:40,TargetHealth=48});
                examples.Add(f with {Seq=3,Publication=4,At=f.At+8000,Health=source=="A"?60:30,TargetHealth=10});
            }
            var learning=new FightRateTraining();
            foreach(var f in examples) learning.Observe(f);
            var rateKey=FightPace.Key(4,77,14,14,1,false);
            Check(learning.Lookup(rateKey)==null && learning.Finish()?[rateKey] is {Battles:20,Outgoing:10},
                "hold out active fight and measure multiple attacks");
            learning.Observe(examples[^1] with {Seq=4,Publication=5,At=examples[^1].At+500,Escaping=true});
            Check(learning.Finish()==null,"censor the escaped encounter");
            var quick=new FightRateTraining();
            var interrupted=new FightRateTraining();
            foreach(var group in examples.Chunk(3))
            {
                var first=group[0];
                var last=group[1] with {TargetHealth=10};
                quick.Observe(first);
                quick.Observe(last);
                interrupted.Observe(first);
                interrupted.Observe(last);
                var end=last with {Seq=3,Publication=4,At=last.At+500,Battle=null,TargetHealth=0,
                    ConfirmedKills=last.ConfirmedKills+1,LastKill=last.Target};
                quick.Observe(end);
                interrupted.Observe(end with {LastKill=last.Target+1});
            }
            Check(quick.Finish()?[rateKey] is {Battles:20,Outgoing:20} && interrupted.Finish()==null,
                "short windows require confirmed kill of the same target");
            Write(examples.ToArray());
            HuntDataset.Import(flights,source,second);
        }
        var prediction = HuntDataset.Train(flights,"B",HuntLossModel.Retreats);
        var bytesFlight = JsonSerializer.SerializeToUtf8Bytes(prediction);
        var predictor = HuntLossModel.Load(new MemoryStream(bytesFlight),expected:HuntLossModel.Retreats)!;
        Check(predictor.FlightTurns?[FlightTurn.Key(4,2,30,21)] is {Samples:21,Losses:0},
            "turn history counts each escape once and excludes validation");
        Check(predictor.FightRates?[FightPace.Key(4,77,14,14,1,false)] is
            { Battles:20,Incoming:5,Outgoing:10 },"train and load combat rates without validation leakage");
        Check(predictor is { Train:41,Validation:40,Unknown:1 } &&
            predictor.RetreatRisk(12,2) > predictor.RetreatRisk(30,2) &&
            HuntLossModel.Load(new MemoryStream(bytesFlight)) == null &&
            HuntLossModel.Load(new MemoryStream(bytesFlight),expected:HuntLossModel.Routes) == null,"isolated escape model");
        var after = FileAt("retreat-review.db");
        var scored = finish with { Model=predictor.Revision, PredictedFailure=predictor.RetreatRisk(30,2),
            Estimate=predictor.EstimateRetreat(30,2),SafeTime=predictor.SafeTime(frames[0].ClassId,30,2) };
        Check(scored.SafeTime==new SafePace(21,5.2) && scored.Estimate==new RetreatEstimate(14,5.2) && predictor.EstimateRetreat(10,2)?.DropPoints==10 &&
            predictor.EstimateRetreat(31,5)==null,"frozen retreat estimates and support");
        Write(frames[0] with { Retreat=scored });
        HuntDataset.Import(after,"C",second);
        Check(HuntDataset.ReviewShadow(after,predictor).Single(x => x.Phase == "*") is
            { Labelled:1,Losses:0 },"review real recorded risk");
        var measured=FileAt("retreat-errors.db");
        Write(frames[0] with {Retreat=scored with {Result="running",DurationMs=0,MinimumHealth=30}},
            frames[1] with {Retreat=scored with {DurationMs=7200,MinimumHealth=10}},
            frames[2] with {Retreat=scored with {Id=Guid.NewGuid(),Result="running"}});
        HuntDataset.Import(measured,"D",second);
        var errors=HuntDataset.ReviewShadow(measured,predictor).Single(x=>x.Phase=="*").Calibration!.RetreatCosts!;
        Check(errors is {Episodes:2,Unfinished:1,NoPrediction:0,MissingFraction:.5,
            Successful:1,SafeSeconds:{Count:1,MeanAbsoluteError:2},DropPoints:{Count:1,MeanAbsoluteError:6,Bias:-6},Seconds:{MeanAbsoluteError:2,RootMeanSquaredError:2}},
            "count each retreat once and use the terminal measurement");
        Write(frames[0] with {Retreat=scored with {Estimate=new(14,7)}});
        HuntDataset.Import(measured+".bad","D",second);
        try {HuntDataset.ReviewShadow(measured+".bad",predictor);throw new Exception("modified estimate");}
        catch(InvalidDataException){}
        var legacy=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(prediction with
            {SafeTimes=null,Buckets=prediction.Buckets.ToDictionary(x=>x.Key,x=>x.Value with {Cost=null})})),HuntLossModel.Retreats)!;
        Write(frames[0] with {Retreat=scored with {Estimate=null,SafeTime=null,Model=legacy.Revision}});
        HuntDataset.Import(measured+".legacy","D",second);
        Check(HuntDataset.ReviewShadow(measured+".legacy",legacy).Single(x=>x.Phase=="*").Calibration!.RetreatCosts is
            {NoPrediction:1,DropPoints.Count:0,Seconds.MeanAbsoluteError:null},"legacy risk-only feedback");
        HuntTests.RetreatAsync(predictor).GetAwaiter().GetResult();
        HuntTests.VerifyTrail(FileAt("trail.db"),second,Write,frames[0],finish);
        Write(frames[0] with { Retreat=finish with { PetCombat=true } });
        try { HuntDataset.Import(flights,"A",second); throw new Exception("invalid peace accepted"); }
        catch (InvalidDataException) { }
        Write(frames[0] with { Run=run }, frames[0] with { Health=50 });
        try { HuntDataset.Import(dataset,"A",second); throw new Exception("conflict"); }
        catch (InvalidDataException) { }
        Write(frames.Take(5).Select(f => f with { Run=run, Health=100 }).ToArray());
        Check(HuntDataset.Import(dataset,"B",second) == (5,0),"conflict must roll back file");
        var result = HuntDataset.Train(dataset,"B");
        Check(result.Train == 1 && result.Validation == 1 && result.Buckets.Single().Value.Losses == 1 &&
            result.Unknown == 10 && result.Prior == 2d/3 && result.Brier > result.Baseline,"independent validation");
        Check(HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result))) is null, "reject regression");
        var c = FileAt("c.jsonl.gz");
        var newRun = Guid.NewGuid();
        Write(frames.Take(5).Select(f => f with { Run=newRun, Combat=null, Phase="MaintenanceReturn", Health=100 }).ToArray());
        File.Move(second,c);
        HuntDataset.Import(dataset,"C",c);
        var improved = HuntDataset.Train(dataset,"C");
        Check(improved.Validation == 1, "unobserved combat flag must not discard a valid HP label");
        var risk = Guid.NewGuid();
        var safe = Guid.NewGuid();
        Write(frames.Take(5).Select(f => f with { Run=risk })
            .Concat(frames.Take(5).Select(f => f with { Run=safe, Combat=null, Phase="MaintenanceReturn", Health=100 })).ToArray());
        HuntDataset.Import(dataset,"D",second);
        var candidate = HuntDataset.Train(dataset,"D");
        Check(candidate.Brier < candidate.Baseline && candidate.Validation == 2, "held-out model improvement");
        var loaded = HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(candidate)));
        Check(loaded?.Revision?.Length == 16 && loaded.Predict(frames[0]) == candidate.Buckets[HuntLossModel.Key(frames[0])].Probability,
            "model version and shadow inference");
        Check(HuntLossModel.Load(new MemoryStream("invalid"u8.ToArray())) == null, "broken model");
        var routeDb = FileAt("exits.db");
        var direct = new ExitOption(-21,0,0,21,0,0,29);
        var bend = direct with { Turns=1, Length=22, Cost=30 };
        foreach (var source in new[]{"A","B"})
        {
            var trip = Guid.NewGuid();
            var rows = Enumerable.Range(1,44).Select(i => frames[0] with
            {
                Run=trip, Seq=i, Publication=i,
                Exit = new ExitDecision(Guid.NewGuid(),true,4,2,[direct,bend],
                    i <= 20 ? "Blocked" : i <= 40 ? "Arrived" : "before_move",null)
                    { Selected=i > 20 ? 1 : 0 }
            }).ToArray();
            Write(rows);
            HuntDataset.Import(routeDb,source,second);
        }
        var exitModel = HuntDataset.Train(routeDb,"B",HuntLossModel.Routes);
        var packed = JsonSerializer.SerializeToUtf8Bytes(exitModel);
        var learned = HuntLossModel.Load(new MemoryStream(packed),expected:HuntLossModel.Routes)!;
        Check(learned.Train == 40 && learned.Validation == 40 && learned.Unknown == 8 &&
            learned.Buckets.Count == 2 && learned.Suggest([direct,bend],true) == 1 &&
            learned.Suggest([direct,bend],false) == 0 &&
            learned.Suggest([direct,bend with { Cost=39 }],true) == 0 &&
            learned.Suggest([direct,bend with { AtExit=1 }],true) == 0 &&
            HuntLossModel.Load(new MemoryStream(packed)) == null, "route learning safety and isolation");
        await HuntTests.CheckLearnedExitAsync(learned);
        var trace = new List<HuntTrainingFrame>();
        var opts = new[] { direct,bend };
        var suggested = learned.Suggest(opts,true);
        var decision = new ExitDecision(Guid.NewGuid(),true,4,2,opts,"moving",null)
            { Model=learned.Revision, Selected=suggested, Suggested=suggested };
        var routeRecorder = new HuntTrainingRecorder(session.Player,4,"Adaptive",trace.Add,
            () => new(HuntState.Fight,decision.Result == "moving",null,Exit:decision,ExitSession:session),clock);
        routeRecorder.Observe(world,generation,1,true);
        decision = decision with { Result="Arrived" };
        routeRecorder.Observe(world,generation,2,false);
        clock.Ms += 2000;
        routeRecorder.Observe(world,generation,3,false);
        Check(trace.Count==3 && trace[2].Exit == null && trace[1].Exit?.Selected==1,"send exit result once");
        Write(trace.Select(f => HuntTrainingFrame.Unpack(f.Pack())).ToArray());
        var audit = FileAt("audit.db");
        HuntDataset.Import(audit,"new",second);
        var reviewed = HuntDataset.ReviewShadow(audit,learned).Single(r => r.Phase=="*");
        Check(reviewed is { Labelled:1, Losses:0 } && reviewed.MeanPrediction == opts[1].PredictedFailure,
            "use executed choice rather than first option");
        var confirmed = approach with { Units = [], Visible = 0, Threats = 0, SurveyComplete = true };
        var partialList = confirmed with { SurveyComplete = false };
        Check(HuntLossModel.Key(confirmed) != HuntLossModel.Key(partialList) &&
            HuntLossModel.Key(partialList) != HuntLossModel.Key(partialList with { Threats = 1 }) &&
            HuntLossModel.Exposure(partialList) == "partial" &&
            HuntLossModel.Exposure(confirmed) == "none-observed" &&
            HuntLossModel.Exposure(approach with { SurveyComplete = false }) == "incoming-high",
            "partial lists retain observed threats without implying safety");
        var scenario = FileAt("patrol.db");
        foreach (var customer in new[] {"train","held-out"})
        {
            var dangerRun = Guid.NewGuid();
            var calmRun = Guid.NewGuid();
            var clear = approach with { Units=[], Visible=0, Threats=0 };
            Write(approach with { Run=dangerRun, Seq=1 },
                approach with { Run=dangerRun, Seq=2, Publication=10, At=approach.At+4000, Health=90 },
                clear with { Run=calmRun, Seq=1 },
                clear with { Run=calmRun, Seq=2, Publication=10, At=clear.At+4000 });
            HuntDataset.Import(scenario,customer,second);
        }
        var chronological = FileAt("chronological.db");
        for (var index = 0; index < 2; index++)
        {
            var localStart = approach with { Run = Guid.NewGuid(), Seq = 1, At = approach.At + index * 10000,
                MaxHealth = 100 + index, Health = 100 + index };
            Write(localStart, localStart with { Seq = 2, Publication = 10, At = localStart.At + 4000, Health = 90 });
            HuntDataset.Import(chronological, "local", second);
        }
        var comparison = HuntDataset.CompareSurveyKeys(chronological).ToArray();
        Check(comparison.All(row => row.HealthVariants is
            [{ Grouping: "exact", Supported: 0 }, { Grouping: "doubling", Supported: 1, FightSupported: 1 }]),
            "nearby health values share a doubling band but not an exact bucket");
        Check(comparison.Length == 2 && comparison.All(row => row is
            { TrainingRuns: 1, TestRuns: 1, Training: 1, Labelled: 1 }), "chronological run split");
        try
        {
            HuntDataset.CompareSurveyKeys(scenario).ToArray();
            throw new Exception("mixed customers must not enter the local diagnostic");
        }
        catch (InvalidDataException) { }
        var environment = HuntDataset.Train(scenario,"held-out",HuntLossModel.EnvironmentModel);
        Check(environment.Brier < HuntDataset.Train(scenario,"held-out").Brier &&
            environment.Predict(approach) > environment.Predict(approach with { Units=[], Visible=0 }),
            "same role and state, learned difference in patrol exposure");
        foreach (var reverseFinal in new[] { false, true })
        {
            var healthDb = FileAt($"health-{reverseFinal}.db");
            var round = FileAt($"round-{reverseFinal}");
            foreach (var owner in new[] { "train", "screen", "final" })
            {
                var rows = new List<HuntTrainingFrame>();
                var installation = new HuntOrigin(Guid.NewGuid(), Guid.NewGuid(), "1.0.89.1226");
                foreach (var maximum in new[] { 100, 200 })
                {
                    var first = approach with { Run = Guid.NewGuid(), Seq = 1, Health = maximum, MaxHealth = maximum, Origin = installation };
                    bool loss = (maximum == 100) != (reverseFinal && owner == "final");
                    rows.Add(first);
                    rows.Add(first with { Seq = 2, Publication = 10, At = first.At + 4000,
                        Health = loss ? maximum / 2 : maximum });
                }
                Write(rows.ToArray());
                HuntDataset.Import(healthDb, owner, second);
            }
            var readiness = HuntDataset.Readiness(healthDb).Single(row => row.Model == HuntLossModel.Basic);
            Check(readiness is { CanSplit: true, Labelled: 6, MixedSources: 3, Unknown: 6 },
                "readiness uses distinct sources and excludes unknown outcomes");
            var fit = HuntDataset.TrainAll(healthDb, "screen", "final", round);
            var chosen = fit.Results.Single(row => row.Model == HuntLossModel.Basic);
            Check(chosen is { Status: "candidate", SurveyKeyVersion: 2 }, "screen selects health bands");
            var healthTrial = round + "-trial";
            try
            {
                HuntDataset.Stage(round, chosen.Model, healthTrial);
                Check(!reverseFinal, "reversed holdout must reject the selected candidate");
            }
            catch (InvalidDataException) when (reverseFinal)
            {
                Check(!Directory.Exists(healthTrial), "failed holdout must not stage a model");
            }
        }
        var healthModel = HuntDataset.Train(scenario, "held-out", HuntLossModel.EnvironmentModel, healthBands: true);
        var healthFile = FileAt("health-bands.json");
        File.WriteAllBytes(healthFile, JsonSerializer.SerializeToUtf8Bytes(healthModel));
        var healthRestored = HuntDataset.VerifyModel(scenario, "held-out", healthFile, null);
        Check(healthRestored.SurveyKeyVersion == 2 && healthRestored.Predict(approach) > healthRestored.Prior &&
            healthRestored.Predict(approach with { MaxHealth = 127 }) == healthRestored.Predict(approach) &&
            healthRestored.Predict(approach with { MaxHealth = 128 }) == healthRestored.Prior,
            "health band boundaries and unknown band fallback");
        var legacyModel = HuntDataset.Train(scenario, "held-out", HuntLossModel.EnvironmentModel, distinguishPartial: false);
        var legacyFile = FileAt("legacy-survey.json");
        File.WriteAllBytes(legacyFile, JsonSerializer.SerializeToUtf8Bytes(legacyModel));
        var restored = HuntDataset.VerifyModel(scenario, "held-out", legacyFile, null);
        Check(restored.SurveyKeyVersion == null && environment.SurveyKeyVersion == 1 &&
            restored.Predict(partialList) == restored.Predict(confirmed),
            "historical predictions and exact training reproduction");
        var model2 = HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(environment)))!;
        var paired = HuntDataset.Compare(scenario,"held-out",loaded!,model2).Single(r => r.Phase=="*");
        Check(paired.Labelled == 2 && paired.Brier < paired.Baseline &&
            HuntDataset.Compare(scenario,"held-out",model2,loaded!).Single(r => r.Phase=="*").Brier == paired.Baseline,
            "compare old and new predictions on identical windows");
        var follow = FileAt("follow.db");
        var deployment = loaded!;
        HuntTrainingFrame Predict(HuntTrainingFrame sample) => sample with
            { ShadowModel=deployment.Revision, ShadowLoss=deployment.Predict(sample) };
        var partial = Guid.NewGuid();
        var death = Guid.NewGuid();
        Write(Predict(frames[0] with { Run=partial }),
            Predict(frames[2] with { Run=partial }),
            Predict(frames[0] with { Run=death }),
            frames[1] with { Run=death, Life="Dead", ShadowLoss=null, ShadowModel=null },
            frames[0] with { Run=Guid.NewGuid(), ShadowModel="0000000000000000", ShadowLoss=0.1 });
        HuntDataset.Import(follow,"after",second);
        var predictionCoverage = HuntDataset.SurveyReport(follow).ToArray();
        var tracked = predictionCoverage.SelectMany(row => row.RiskPredictions)
            .Where(pair => pair.Key == deployment.Revision).Select(pair => pair.Value).ToArray();
        Check(tracked.Sum(row => row.Labelled) == 1 && tracked.Sum(row => row.Losses) == 1 &&
            tracked.Sum(row => row.Unknown) == 2 && predictionCoverage.Sum(row => row.EligibleRiskFrames) == 4 &&
            predictionCoverage.Sum(row => row.MissingRiskPredictions) == 0,
            "separate risk revisions, unknown outcomes and death frames");
        var review = HuntDataset.ReviewShadow(follow,deployment).Single(r => r.Phase == "*");
        Check(review is { Labelled:1, Losses:1, Unknown:2, Runs:2, ObservedRate:1 } &&
            review.Brier == Math.Pow(1-deployment.Predict(frames[0]),2),"death, gaps and foreign version");
        Write(Predict(frames[0] with { Run=Guid.NewGuid() }) with { ShadowLoss=1 });
        HuntDataset.Import(follow,"after",second);
        try { HuntDataset.ReviewShadow(follow,deployment); throw new Exception("prediction mismatch"); }
        catch (InvalidDataException) { }

        var recoveryLog = new InMemoryAppLogger();
        var isolatedWriter = FileAt("isolated-writer");
        var runId = Guid.NewGuid();
        await using (var store = new CombatLearningStore(isolatedWriter, recoveryLog))
        {
            store.RecordHunt(key, frames[0] with { Run = runId });
            store.RecordHunt(key, frames[1] with { Run = runId, Health = -1 });
            store.RecordHunt(key, frames[2] with { Run = runId });
        }
        var accounting = recoveryLog.Entries.Single(e => e.EventName == "hunt.training.closed");
        Check(Equals(accounting.Fields["written"], 2L) && Equals(accounting.Fields["dropped"], 1),
            "invalid frame must not discard adjacent records");
        var isolatedDb = FileAt("isolated-writer.db");
        HuntDataset.Import(isolatedDb, "local", Path.Combine(isolatedWriter, "combat-learning.db"));
        var gaps = HuntDataset.SurveyReport(isolatedDb).ToArray();
        Check(gaps.Sum(row => row.SequenceGaps) == 1 && gaps.Sum(row => row.MissingSequenceNumbers) == 1 &&
            gaps.Sum(row => row.Frames) == 2, "single omitted sequence in one run");
        foreach (var burstSize in new[] { 256, 512 })
        {
            var burstLog = new InMemoryAppLogger();
            var burstId = Guid.NewGuid();
            await using (var store = new CombatLearningStore(FileAt($"burst-{burstSize}"), burstLog))
            {
                for (int i = 1; i <= burstSize; i++)
                    store.RecordHunt(key, frames[1] with { Run = burstId, Seq = i, Publication = i });
                for (int i = 0; burstSize > 256 && i < 100 && !burstLog.Entries.Any(e => e.EventName == "hunt.training.queue_dropped"); i++)
                    await Task.Delay(20);
                Check(burstSize == 256 || burstLog.Entries.Any(e => e.EventName == "hunt.training.queue_dropped"),
                    "queue overflow must be visible before shutdown");
            }
            var closed = burstLog.Entries.Single(e => e.EventName == "hunt.training.closed");
            var overflow = burstLog.Entries.Where(e => e.EventName == "hunt.training.queue_dropped")
                .Sum(e => (int)e.Fields["count"]!);
            Check((burstSize == 256 ? overflow == 0 : overflow > 0) && overflow == (int)closed.Fields["dropped"]! &&
                (long)closed.Fields["written"]! + overflow == burstSize, "burst accounting");
            Console.WriteLine($"V3 burst written={closed.Fields["written"]} dropped={overflow}");
        }
        var shared = FileAt("multi");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0,20).Select(async _ =>
        {
            var id = Guid.NewGuid();
            var accountKey = CombatLearningStore.Profile(id,session.Player,4,"test")!;
            await using var store = new CombatLearningStore(shared,log);
            for (var i = 1; i <= 64; i++)
                store.RecordHunt(accountKey,frames[1] with { Run=id, Seq=i, Publication=i });
        }));
        await using var multi = new CombatLearningStore(shared, log);
        var total = multi.ExportHunt(null,FileAt("multi.jsonl.gz"));
        Console.WriteLine($"V3 concurrent writers=20 rows={total} write+export={watch.ElapsedMilliseconds}ms");
        Check(total == 1280, "concurrent writes lost frames");
    }
}
