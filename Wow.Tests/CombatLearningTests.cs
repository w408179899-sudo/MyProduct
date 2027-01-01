using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class RoguePreferenceTests
{
    private sealed class Battles : ICombatSink
    {
        public readonly List<CombatRecord> Records = [];
        public void Enqueue(CombatRecord record) => Records.Add(record);
    }

    private sealed class BattleTime : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1000;
    }

    internal static void LearningBoundary()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        var wow = Path.Combine(root!.FullName, "Wow");
        var sources = new[] { "Application/Hunting/HuntTrainingRecorder.cs", "Core/Hunting/HuntTrainingFrame.cs", "Core/Hunting/HuntLossModel.cs",
            "Application/AIIntegration/*.cs",
            "Application/Hunting/HuntController.TargetRisk.cs", "Core/Hunting/RetreatPlanner.cs", "Core/Hunting/HuntPressureMonitor.cs",
            "Core/Hunting/HuntCapacity.cs", "Core/Hunting/HuntPack.cs",
            "Application/Skills/CombatLearningSession*.cs", "Application/Skills/RecentSkillLoss.cs", "Core/Skills/RogueLearningModel.cs",
            "Core/Hunting/Combat*.cs", "Core/Hunting/BattleTimeline*.cs", "Infrastructure/Paths/CombatLearningStore*.cs" };
        foreach (var source in sources.SelectMany(pattern => Directory.GetFiles(
            Path.Combine(wow, Path.GetDirectoryName(pattern)!), Path.GetFileName(pattern))))
        {
            var body = File.ReadAllText(source);
            Check(!new[] { "Wow.Infrastructure.Vmm", "SkillObservation<", "ReadUncached(", "SnapshotProvider",
                    "ISkillCombatSession", "IHuntSession", "IKeyboardInput", "TryCastAsync(", "PressKeyAsync(" }
                .Any(body.Contains), $"learning must only consume caller-supplied facts and never dispatch inputs: {source}");
        }
        Check(typeof(RecoveryEquipmentObservation).GetProperty("EquipmentSignature") != null,
            "repair-only snapshots must carry the same equipment signature");
    }

    internal static void TrainingSampling()
    {
        var layout=new WowPlayerManaLayout(16,100,32,64,30);
        const ulong player=0x20000,module=0x30000,table=0x40000;
        int calls=0;
        byte type=1;
        bool switched=false;
        int value=0;
        byte[] Read(ulong address,int length)
        {
            ++calls;
            if(address==player+16 && length==5)
                return [1,0,0,0,switched && calls>1 ? (byte)0:type];
            if(address==module+100) return BitConverter.GetBytes(table);
            if(address==table+4) return BitConverter.GetBytes(2);
            if(address==player+40) return BitConverter.GetBytes(value);
            if(address==player+72) return BitConverter.GetBytes(1000);
            throw new InvalidOperationException("unexpected training read");
        }
        var memory=new WowSkillMemory(module,null!,Read,Read);
        Check(layout.ActivePower(player,memory)==new CombatPower(1,0,1000) && calls==6,"zero vs missing");
        calls=0;
        switched=true;
        Check(layout.ActivePower(player,memory)==null,"resource type changed");
        switched=false;
        value=1001;
        Check(layout.ActivePower(player,memory)==null,"resource exceeds maximum");
        calls=0;
        type=30;
        Check(layout.ActivePower(player,memory)==null && calls==1,"invalid type rejected before lookup");

        var clock=new BattleTime();
        var sink=new Battles();
        var session=new CombatLearningSession(4,sink,new InMemoryAppLogger(),CombatLearningMode.Collect,clock);
        var start=Sample(2,36,55);
        var world=new HuntWorld(start.Session,new(0,new(1,2,3),DateTimeOffset.UtcNow),HuntLife.Alive,
            new(start.Target,36,true,false,Level:12),null,13);
        session.Begin(world,null,false);
        for(uint n=1;n<=40;n++)
        {
            uint tick=n*1500;
            var frame=start with {GameTick=tick,Effects=new(tick,[new(n,false,null)],[])};
            clock.Now=tick;
            session.RecordPublishedCombat(frame,new(false));
            if(n!=1 && n!=40) continue;
            session.CheckReceipt(frame,true);
            session.OtherStep(frame,1757,"priority");
            session.Feedback(frame with {GameTick=tick+1,Effects=null},1757,"confirmed");
        }
        session.End();
        var timeline=System.Text.Json.JsonSerializer.Deserialize<BattleTimeline>(sink.Records.Single().Timeline!)!;
        Check(timeline.Effects.Count<=24 && timeline.Observations.Count==2 &&
            timeline.Observations.Select(a=>timeline.Effects[a.Before.EffectsIndex!.Value].Player![0].SpellId)
                .SequenceEqual(new uint[]{1,40}),"long fight keeps early and late effects");
        session.Begin(world,null,false);
        session.CheckReceipt(start,true);
        session.OtherStep(start,2764,"opening");
        var retry=start with {GameTick=start.GameTick+20};
        session.RecordRetry(retry with {Target=Guid.NewGuid()},2764,start.GameTick,false);
        session.RecordRetry(retry,2764,start.GameTick+1,false);
        session.RecordRetry(retry,2764,start.GameTick,true);
        session.Feedback(retry,2764,"no_effect");
        clock.Now+=100;
        session.Kill(start.Session,start.Target);
        var stale=sink.Records.Last();
        var action=System.Text.Json.JsonSerializer.Deserialize<BattleTimeline>(stale.Timeline!)!.Observations.Single();
        Check(stale.Contested && stale.Steps.Single().Feedback=="stale_feedback" &&
            action is {RetryCount:1,UnacknowledgedRetries:0,After:null},"stale failure must not turn into a pending kill");
        session.Begin(world,null,false);
        session.CheckReceipt(start,true);
        session.OtherStep(start,2764,"opening");
        session.RecordRetry(retry,2764,start.GameTick,null);
        session.Feedback(retry with {GameTick=retry.GameTick+10},2764,"confirmed");
        session.End();
        var missing=sink.Records.Last();
        Check(missing.Contested && missing.Steps.Single().Acknowledged==true &&
            System.Text.Json.JsonSerializer.Deserialize<BattleTimeline>(missing.Timeline!)!.Observations.Single()
                is {RetryCount:1,UnacknowledgedRetries:1},"failed retry isolated from first receipt");
    }

    internal static void TrainingV2()
    {
        foreach(byte role in new byte[]{1,3,4,8})
        {
            var frame=Sample(2,36,55);
            var clock=new BattleTime();
            var sink=new Battles();
            var learning=new CombatLearningSession(role,sink,new InMemoryAppLogger(),CombatLearningMode.Collect,clock,owner:frame.Session);
            if (role==4)
            {
                var book=new SkillCatalog(1,[new(1757,"PRIVATE_MARKER",false)],
                    [new(1,false,SkillBarActionKind.Spell,1757,["D1"])]) { Session=frame.Session };
                var plan=StartupSkillConfiguration.ForClass(new(){Skills=new(){Enabled=true}},4,book);
                learning.Configure(plan.Skills,book,13);
            }
            var world=new HuntWorld(frame.Session,new(0,new(1,2,3),DateTimeOffset.UtcNow),HuntLife.Alive,
                new(frame.Target,36,true,false,Level:12),null,13){PlayerHealth=new(250,300),HasActivePet=role==3};
            learning.Begin(world,new NearbyMonster(frame.Target,123,"PRIVATE_MARKER",Level:12),false);
            byte power=role==1 ? (byte)1 : (byte)0;
            var before=frame with {GameTick=100,PlayerHealth=new(250,300),EnemyHealth=new(36,220),
                Rogue=role==4 ? frame.Rogue : null,ObservedPower=new(power,90,120),
                Effects=new(100,[new(20,false,3500)],[new(21,true,4000)])};
            learning.RecordPublishedCombat(before,new(false));
            learning.RecordPublishedCombat(before with {GameTick=99,Effects=new(99,[],[])},new(false));
            learning.CheckReceipt(before,true);
            uint spell=role==4 ? 1757u:role==8 ? 133u:role==3 ? 75u:78u;
            learning.OtherStep(before,spell,"priority");
            clock.Now+=100;
            var after=before with {PlayerHealth=new(235,300),EnemyHealth=new(21,220),GameTick=200,
                Rogue=before.Rogue is {} r ? r with {Health=21,Energy=10}:null,
                Effects=null,ObservedPower=new(power,75,120)};
            learning.Feedback(after with {Target=Guid.NewGuid()},spell,"confirmed");
            learning.Feedback(after with {GameTick=99},spell,"confirmed");
            learning.Feedback(after,spell,"confirmed");
            clock.Now+=100;
            learning.Kill(frame.Session,frame.Target);
            learning.StopCycle();
            var battle=sink.Records.Single();
            var timeline=System.Text.Json.JsonSerializer.Deserialize<BattleTimeline>(battle.Timeline!)!;
            var action=timeline.Observations.Single();
            using var raw=System.Text.Json.JsonDocument.Parse(battle.Timeline!);
            var observed=raw.RootElement.GetProperty("Observations")[0];
            Check(observed.GetProperty("TargetHealthLossPercent").GetDouble()==6.818182 &&
                observed.GetProperty("SpellDamagePercent").ValueKind==System.Text.Json.JsonValueKind.Null,
                "stored net loss must use maximum target health, without attributing damage");
            var same=action.Before with {Tick=200};
            Check((action with {After=same}).TargetHealthLossPercent==0 &&
                (action with {After=same with {TargetHealth=58}}).TargetHealthLossPercent==-10 &&
                (action with {After=same with {MaxTargetHealth=221}}).TargetHealthLossPercent==null &&
                (action with {After=null}).TargetHealthLossPercent==null &&
                (action with {After=same with {TargetHealth=null}}).TargetHealthLossPercent==null,
                "distinguish zero, healing, missing feedback and changed maximum");
            Check(battle.ClassId==role && battle.PlayerLevel==13 && battle.MaxHealth==220 &&
                battle.Steps.Single().AfterHealth==21 && action.After?.Tick==200 && action.TargetHealthLoss==15 &&
                action.PlayerHealthLoss==15 && action.SpellDamage==null && action.DamageSource=="unknown" &&
                action.NetPowerSpent==(role==4 ? 45:15) && action.Before.Power?.Type==(role==4 ? 3:power) &&
                action.Before.ComboPoints==(role==4 ? 2:(int?)null) && timeline.PetActive==(role==3) &&
                action.Before.EffectsIndex==0 && action.After.EffectsIndex==0 &&
                timeline.Effects.Single().Target!.Single().Harmful,"V2 multi-class feedback");
            var dir=Directory.CreateTempSubdirectory();
            try
            {
                var key=CombatLearningStore.Profile(Guid.NewGuid(),frame.Session.Player,role,CombatProgress.BaselineVersion)!;
                var writer=new CombatLearningStore(dir.FullName,new InMemoryAppLogger());
                writer.Enqueue(battle with {ProfileKey=key,ProfileVersion=CombatProgress.BaselineVersion});
                writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                var path=Path.Combine(dir.FullName,"export.jsonl.gz");
                var reader=new CombatLearningStore(dir.FullName,new InMemoryAppLogger());
                try { Check(reader.ExportTraining(key,path)==1,"one V2 battle"); }
                finally { reader.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                using var zip=new System.IO.Compression.GZipStream(File.OpenRead(path),System.IO.Compression.CompressionMode.Decompress);
                using var input=new StreamReader(zip);
                using var doc=System.Text.Json.JsonDocument.Parse(input.ReadLine()!);
                var row=doc.RootElement;
                var exported=row.GetProperty("Timeline").GetProperty("Observations")[0];
                if (role==4)
                    Check(row.GetProperty("Timeline").GetProperty("SkillMode").GetString()=="Enhanced" &&
                        row.GetProperty("Timeline").GetProperty("Skills")[0].GetProperty("SelectionSource").GetString()=="discovered",
                        "export skill mode and runtime discovery");
                Check(row.GetProperty("ClassId").GetInt32()==role &&
                    row.GetProperty("Steps")[0].GetProperty("Rank").GetRawText()==(role==4 ? "2":"null") &&
                    row.GetProperty("Steps")[0].GetProperty("Points").GetRawText()==(role==4 ? "2":"null") &&
                    exported.GetProperty("TargetHealthLoss").GetInt32()==15 &&
                    exported.GetProperty("TargetHealthLossPercent").GetDouble()==6.818182 &&
                    exported.GetProperty("SpellDamagePercent").GetRawText()=="null" &&
                    exported.GetProperty("SpellDamage").GetRawText()=="null" &&
                    !row.GetRawText().Contains("PRIVATE_MARKER") && !row.GetRawText().Contains(key),
                    "V2 export privacy and rank");
            }
            finally { dir.Delete(true); }
        }
    }

    internal static async Task LearningAsync()
    {
        var frame = Sample(2, 36, 55);
        var style = new CombatPreferences(true, Finisher: 32);
        Check(RoguePlanner.Choose(frame, Plan.Priority, Plan.Rogue, style).SpellId == 1757, "original choice");
        var clock = new BattleTime();
        var sink = new Battles();
        var logger = new InMemoryAppLogger();
        var world = new HuntWorld(frame.Session, new(0, new(1, 2, 3), DateTimeOffset.UtcNow), HuntLife.Alive,
            new(frame.Target, 220, true, false, Level: 12), null, 13);
        var monster = new NearbyMonster(frame.Target, 123, "test", Level: 12);
        var model = new RogueLearningModel();
        var state = new RogueObservation(36, 220, 55, 2, 1757, 6760);
        for (var i = 0; i < 12; ++i)
        {
            model.Observe(state, 1757, 1800);
            model.Observe(state, 6760, 250);
        }
        var learning = new CombatLearningSession(4, sink, logger, CombatLearningMode.Adaptive, clock, model);
        learning.Begin(world, monster, false);
        var decision = learning.Propose(frame, Plan, style);
        Check(RoguePlanner.Choose(frame, Plan.Priority, Plan.Rogue, decision).SpellId == 6760, "supported alternative");
        Check(RoguePlanner.Choose(frame with { Target = Guid.NewGuid() }, Plan.Priority, Plan.Rogue, decision).SpellId == 1757,
            "another target must not reuse a prediction");
        Check(RoguePlanner.Choose(frame with { Keys = frame.Keys.Remove(6760) }, Plan.Priority, Plan.Rogue, decision).SpellId == 1757,
            "binding removed");
        Check(RoguePlanner.Choose(frame with { Rogue = frame.Rogue! with { Health = 59 } }, Plan.Priority, Plan.Rogue, decision).SpellId == 1757,
            "no stale input prediction");
        Check(RoguePlanner.Choose(frame, [Build], Plan.Rogue, decision).SpellId == 1757, "manual subset");
        var shadow = new CombatLearningSession(4, sink, logger, CombatLearningMode.Shadow, clock, model);
        shadow.Begin(world, monster, false);
        Check(shadow.Propose(frame, Plan, style) == style, "shadow must never change the choice");
        Check(learning.Propose(frame, Plan, default) == default, "disabled style");
        Check(learning.Propose(frame, Plan, style with { Finisher = 0 }).Finisher == 0, "explicit zero");
        var reader = new Reader(frame);
        var keyboard = new HuntTests.RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, logger, keyboard);
        var rotation = new SkillRotation(Plan, new DmaHuntSession(provider, keyboard, keyboard), logger, huntOpening:true)
            { CombatStyle = style, Learning = learning };
        var published = await provider.ReadAsync(default);
        reader.Frame = frame with { GameTick = 101, Rogue = frame.Rogue! with { Health = 59 } };
        await rotation.TickAsync(published, default);
        Check(keyboard.Keys.Count == 0 && !rotation.HasPendingAction, "recheck refused changed plan");
        reader.Frame = frame with { GameTick = 102 };
        await rotation.TickAsync(published, default);
        Check(keyboard.Keys.SequenceEqual(["D3"]) && rotation.HasPendingAction, "learned action passed provider");
        await rotation.TickAsync(await provider.ReadAsync(default), default);
        Check(keyboard.Keys.Count == 1 && rotation.HasPendingAction, "no pending replay");
        reader.Frame = frame with { GameTick = 103, Rogue = frame.Rogue! with { Points = 0, Energy = 20 } };
        await rotation.TickAsync(await provider.ReadAsync(default), default);
        Check(!rotation.HasPendingAction && reader.Reads == 5, "feedback needs a new tick, no extra reads");
        clock.Now += 330;
        learning.Kill(frame.Session, Guid.NewGuid());
        learning.Kill(frame.Session with { Player = Guid.NewGuid() }, frame.Target);
        Check(sink.Records.Count == 0, "different kill cannot settle this encounter");
        learning.Kill(frame.Session, frame.Target);
        learning.Kill(frame.Session, frame.Target);
        learning.End();
        var result = sink.Records.Single();
        Check(result.EntryId == 123 && result.Outcome == "kill" && result.DurationMs == 330 &&
              result.Steps.Count(s => s.Feedback == "confirmed" && s.SpellId == 6760 && s.Baseline == 1757 &&
                  s.Suggested == 6760 && s.Candidates.Length == 2) == 1 && model.Samples == 25, "one clean sample, one update");
        learning.Begin(world, monster, true);
        Check(learning.Propose(frame, Plan, style) == style, "no intervention on contested fights");
        learning.End();
        Check(sink.Records.Last().Outcome == "interrupted" && model.Samples == 25, "abandoned combat excluded");

        learning.Begin(world, monster, false);
        learning.RogueStep(frame, Plan, style, new(1757, RogueAction.Build, "Build", ""), true);
        clock.Now += 150;
        learning.Feedback(frame with { GameTick = 110 }, 1757, "no_effect");
        learning.ObserveChase(frame, 420);
        learning.ObserveChase(frame with { Target = Guid.NewGuid() }, 4920);
        clock.Now += 420;
        learning.Kill(frame.Session, frame.Target);
        Check(sink.Records.Last().Steps.Single().ChaseMs == 420 && model.Samples == 25, "same-target chase time and no-effect filter");

        rotation.Reset();
        learning.Begin(world, monster, false);
        reader.Frame = frame with { GameTick = 104 };
        keyboard.FailKeyPress = true;
        await rotation.TickAsync(await provider.ReadAsync(default), default);
        Check(rotation.HasPendingAction && keyboard.Keys.Count == 2, "lost acknowledgement stays pending");
        clock.Now += 230;
        learning.Kill(frame.Session, frame.Target);
        Check(sink.Records.Last().Contested && model.Samples == 25, "lost input acknowledgement cannot train on a later kill");

        var fresh = new CombatLearningSession(4, sink, logger, CombatLearningMode.Adaptive, clock);
        fresh.Begin(world, monster, false);
        Check(fresh.Propose(frame, Plan, style) == style, "online mutations cannot leak to a new worker");
        learning.Begin(world with { Session = frame.Session with { Player = Guid.NewGuid() } }, monster, false);
        Check(learning.Propose(frame, Plan, style) == style, "other sessions must ignore stale frames");
        var failing = new CombatLearningSession(4, new FailingSink(), logger, CombatLearningMode.Adaptive, clock);
        failing.Begin(world, monster, false);
        failing.Kill(frame.Session, frame.Target);
        Check(failing.Propose(frame, Plan, style) == style && logger.Entries.Any(e => e.EventName == "combat.learning.disabled"),
            "a sink fault cannot interrupt combat");

        var folder = Directory.CreateTempSubdirectory("combat-replay-");
        try
        {
            var account = Guid.NewGuid();
            var baseline = RogueLearningModel.Load().Samples;
            await using (var first = new CombatLearningStore(folder.FullName, logger))
            {
                var start = first.Resume(account, frame.Session.Player);
                var train = new CombatLearningSession(4, first, logger, CombatLearningMode.Shadow,
                    clock, start.Model, frame.Session, start.Key);
                for (var i = 0; i < 48; i++)
                {
                    train.Begin(world, monster, false);
                    Check(train.Propose(frame, Plan, style) == style, "shadow must not intervene");
                    var build = i % 2 == 0;
                    train.CheckReceipt(frame,true);
                    train.RogueStep(frame, Plan, style, build ? new(1757, RogueAction.Build, "Build", "") :
                        new(6760, RogueAction.Finish, "Finish", ""), true);
                    if (build) train.Feedback(frame with { GameTick = frame.GameTick + 1 },1757,"confirmed");
                    clock.Now += build ? 2400 : 165;
                    train.Kill(frame.Session, frame.Target);
                }
                Check(start.Model?.Samples == baseline + 48 && train.Propose(frame, Plan, style) == style,
                    "shadow observation collection");
            }
            await using (var restarted = new CombatLearningStore(folder.FullName, logger))
            {
                var restored = restarted.Resume(account, frame.Session.Player);
                Check(restored.Model?.Samples == baseline + 48, "resume training samples across worker restart");
                var active = new CombatLearningSession(4, restarted, logger, CombatLearningMode.Adaptive,
                    clock, restored.Model, frame.Session, restored.Key);
                active.Begin(world, monster, false);
                var chosen = active.Propose(frame, Plan, style);
                Check(RoguePlanner.Choose(frame, Plan.Priority, Plan.Rogue, chosen).Preference == "learned_finish",
                    "restored observations must participate in decisions");
                var changed = frame with { Session = frame.Session with { Player = Guid.NewGuid() } };
                active.Begin(world with { Session = changed.Session }, monster, false);
                Check(active.Propose(changed, Plan, style) == style, "new role must not inherit advice");
                active.RogueStep(changed, Plan, style, new(1757, RogueAction.Build, "Build", ""), true);
                clock.Now += 420;
                active.Kill(changed.Session, changed.Target);
            }
            await using var verify = new CombatLearningStore(folder.FullName, logger);
            Check(verify.Resume(account, frame.Session.Player).Model?.Samples == baseline + 48,
                "a changed session must not write to the previous role");
        }
        finally { folder.Delete(true); }
    }

    private sealed class FailingSink : ICombatSink
    {
        public void Enqueue(CombatRecord record) => throw new IOException("offline test fault");
    }
}
