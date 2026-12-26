using Wow.Core.Hunting;
using Wow.Application.Skills;
using Wow.Core.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;
using System.Collections.Immutable;
using System.Text.Json;

namespace Wow.Tests;

internal static class CombatJourneyTests
{
    private sealed class Clock : TimeProvider
    {
        public long Ms;
        public override long GetTimestamp() => Ms;
        public override long TimestampFrequency => 1000;
    }

    private sealed class Sink : ICombatSink
    {
        public readonly List<CombatRecord> All = [];
        public void Enqueue(CombatRecord row) => All.Add(row);
    }

    private static void Assert(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    public static async Task RunAsync()
    {
        foreach (var type in new[] { typeof(HuntWorld), typeof(SkillCombatFrame) })
            if (type.GetProperty("PlayerHealth")?.PropertyType != typeof(CareResource?))
                throw new InvalidOperationException("Health must be a published field on " + type.Name);
        if (typeof(CombatLearningSession).GetMethod("Decide", System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance) is null) throw new InvalidOperationException("No stage decision API");
        foreach (var name in new[] { "Timeline", "ProfileRevision", "EvolutionState" })
            if (typeof(CombatRecord).GetProperty(name, System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance) is null) throw new InvalidOperationException(name);
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var role = new SkillGameSession(22,33,44,Guid.NewGuid());
        var foe = new NearbyMonster(Guid.NewGuid(), 123, "Boar", new(3,0,0), Level: 12);
        var world = new HuntWorld(role, new(0,new(0,0,0), DateTimeOffset.UtcNow), HuntLife.Alive,
            new(foe.Id, 40, true,false, foe.Position,12),null,13) { PlayerHealth = new(100,100) };
        var frame = new SkillCombatFrame(role,foe.Id,true,123,0,0,0,0,0,0,false,[],
            ImmutableDictionary<uint,string?>.Empty.Add(1757,"D2").Add(6760,"D3"))
            { PlayerHealth = new(100,100), Rogue = new(55,100,2,36,287,false) };
        var settings = new AccountSkillSettings { Enabled = true, Rogue = new(){Enabled=true},
            Priority = [new(6760,"刺骨"),new(1757,"邪恶攻击")] };
        var id = Guid.NewGuid();
        var key = CombatLearningStore.Profile(id, role.Player, 4, CombatProgress.BaselineVersion)!;
        var sink = new Sink();
        var test = new CombatLearningSession(4,sink,log, CombatLearningMode.Shadow, clock, owner:role);
        test.Attach(key, 0, null,false);
        test.Configure(settings, null, 13);
        var weapon = Guid.NewGuid();
        var worn = new RepairInventory([new(weapon, 10, 50)]);
        var repaired = new RepairInventory([new(weapon, 50, 50)]);
        var swapped = new RepairInventory([new(Guid.NewGuid(), 50, 50)]);
        Assert(worn.Signature == repaired.Signature && worn.Signature != swapped.Signature,
            "gear fingerprint must ignore wear");
        test.ObserveEquipment(role, worn.Signature);
        test.ObserveWorld(world,HuntState.Acquire);
        test.Survey(world,[foe]);
        test.Search(world,[foe],[]);
        clock.Ms += 300;
        test.Search(world,[foe],[foe]);
        test.Nominate(world,foe);
        clock.Ms += 440;
        test.Begin(world,foe,false);
        var style = new CombatPreferences(true,Finisher:30);
        test.RecordPublishedCombat(frame,style);
        Assert(test.SafeToExperiment(frame) && !test.CanExplore, "shadow needs matched observations but cannot intervene");
        Assert(!test.SafeToExperiment(frame with { PlayerHealth = new(55,100) }) &&
            !test.SafeToExperiment(frame with { PlayerHealth = null }), "unhealthy or unknown HP");
        Assert(test.Propose(frame,settings,style) == style, "no changes in shadow");
        test.CheckReceipt(frame,true);
        test.RogueStep(frame,settings,style,new(1757,RogueAction.Build,"Build",""),true);
        clock.Ms += 170;
        test.Feedback(frame with { GameTick=124, Rogue=frame.Rogue with { Health=5,Points=3 } },1757,"confirmed");
        clock.Ms += 150;
        test.ObserveWorld(world with { PlayerHealth=new(93,100) }, HuntState.Fight);
        test.Kill(role,foe.Id);
        test.Kill(role,foe.Id);
        test.Phase(HuntState.Loot);
        clock.Ms += 500;
        test.Phase(HuntState.Care);
        clock.Ms += 600;
        test.Search(world, [foe], [foe]);
        var row = sink.All.Single();
        var t = JsonSerializer.Deserialize<BattleTimeline>(row.Timeline!)!;
        var progress = CombatProgress.Read(row.EvolutionState);
        var policy = CombatEvolution.Restore(progress.Policy);
        Assert(row.Steps[0].Acknowledged == true && t.Equipment == worn.Signature &&
            t.Actions[0].Publication == t.Publication,"receipt and published context");
        Assert(t.Skills.Single(x => x.Id == 1757) is { Learned:null, EnergyCost:45,
            Description.Points:"increase", Description.Target:"hostile" } &&
            t.Skills.Single(x => x.Id == 6760).Description?.Points == "consume" &&
            CombatSkillFacts.For(4,2764)?.RequiresEquipment == true &&
            CombatSkillFacts.For(3,2764) is null && CombatSkillFacts.For(4,9999) is null,
            "versioned skill catalog and unsupported actions");
        var risky = new CombatProgress();
        for(int i=0;i<6;i++) risky.Learn(row,t);
        var priorEnemy = risky.Prior(row.EntryId, row.PlayerLevel, row.TargetLevel, row.MaxHealth, t.Aggressive);
        Assert(priorEnemy?.Battles == 6 && priorEnemy.ExcessiveLoss(10) && !priorEnemy.ExcessiveLoss(100)
            && risky.Prior(456, row.PlayerLevel, row.TargetLevel, row.MaxHealth, t.Aggressive)?.Battles == 6,
            "new monsters can use family knowledge before local evidence");
        Assert(t is { SearchMs:300, SelectionMs:440, PostMs:1100, CareMs:600, LootMs:500,
            HealthLoss:7, CycleMs:2160, EmptySearches:1, Clean:true, Complete:true, Learned:1 } &&
            t.Actions is [{ Result:"confirmed" }], "invalid timeline " + JsonSerializer.Serialize(t));
        Assert(progress is { Battles:1, Kills:1, Cycles:1, Skills.Count:1, Enemies.Count:1 } &&
            !policy.LoadFailed && policy.Samples==1, "shadow must train");
        Assert(!System.Text.Encoding.UTF8.GetString(row.Timeline!).Contains(role.Player.ToString()), "persisted game identifier");
        test.Begin(world,foe,false);
        test.Survey(world, [foe,new(Guid.NewGuid(),145,"extra",new(2,1,0),Target:role.Player)]);
        Assert(!test.SafeToExperiment(frame),"second attacker");
        test.End("death");
        Assert(sink.All.Last().Contested && CombatProgress.Read(sink.All.Last().EvolutionState).Deaths == 1,
            "death evidence, not a clean kill");
        test.ObserveWorld(world with {Session=role with {Player=Guid.NewGuid()}},HuntState.Acquire);
        Assert(!test.CanExplore, "owner changed");
        var replaced = new CombatLearningSession(4,sink,log,CombatLearningMode.Adaptive,clock,owner:role);
        replaced.Attach(key,0,null,false);
        replaced.Begin(world,foe,false);
        replaced.End("claimed");
        Assert(sink.All[^1].Contested && JsonSerializer.Deserialize<BattleTimeline>(sink.All[^1].Timeline!) is
            {Clean:false, Exclusion:"claimed"}, "lost ownership must be visible in the audit");
        replaced.Begin(world,foe,false);
        replaced.End(defer:true);
        replaced.Begin(world with {Session=role with {Player=Guid.NewGuid()}},foe,false);
        replaced.End("interrupted");
        Assert(sink.All[^2].ProfileKey==key && sink.All[^1].ProfileKey is null &&
            sink.All[^1].EvolutionState is null, "unexpected direct rebind mixed character histories");

        var dir = Directory.CreateTempSubdirectory("journey-training-");
        try
        {
            for (int n=0;n<3;n++)
            {
                await using var storage = new CombatLearningStore(dir.FullName,log);
                var actual = DmaSkillWorker.StartLearning(storage,log,CombatLearningMode.Shadow,id,role,4);
                actual.Configure(settings,null,13);
                actual.ObserveWorld(world,HuntState.Acquire);
                actual.Survey(world,[foe]);
                actual.Begin(world,foe,false);
                actual.RecordPublishedCombat(frame,style);
                actual.Propose(frame,settings,style);
                actual.CheckReceipt(frame,true);
                actual.RogueStep(frame,settings,style,new(1757,RogueAction.Build,"Build",""),true);
                await Task.Delay(8);
                actual.Kill(role,foe.Id);
                actual.StopCycle();
            }
            await using var read = new CombatLearningStore(dir.FullName,log);
            var restored = read.Restore(key);
            Assert(restored.Revision == 3 && CombatProgress.Read(restored.State).Battles == 3 &&
                read.Resume(id,role.Player).Model?.Samples == RogueLearningModel.Load().Samples+3,
                "worker reload must restore exact training progress");
            await using(var collector=new CombatLearningStore(dir.FullName,log))
            {
                var collect=DmaSkillWorker.StartLearning(collector,log,CombatLearningMode.Collect,id,role,4);
                collect.Begin(world,foe,false);
                collect.CheckReceipt(frame,true);
                collect.RogueStep(frame,settings,style,new(1757,RogueAction.Build,"Build",""),true);
                collect.Kill(role,foe.Id);
                collect.StopCycle();
            }
            Assert(read.Recent(key).Count==4 && read.Restore(key).Revision==3 &&
                read.Resume(id,role.Player).Model?.Samples==RogueLearningModel.Load().Samples+3,
                "collect-only worker must append its timeline without advancing a restored model");
            Assert(read.SetFrozen(key,true) && read.Frozen(key),"freeze");
            var frozen = DmaSkillWorker.StartLearning(read,log,CombatLearningMode.Adaptive,id,role,4);
            frozen.Begin(world,foe,false);
            frozen.Survey(world,[foe]);
            Assert(!frozen.CanExplore && frozen.Propose(frame,settings,style)==style,"freeze worker");
        }
        finally { dir.Delete(true); }
    }
}
