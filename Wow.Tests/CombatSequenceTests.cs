using System.Text.Json;
using Wow.Infrastructure.Paths;
using Wow.Training;
using Wow.Core.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;
using System.Collections.Immutable;

namespace Wow.Tests;

internal static class CombatSequenceTests
{
    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1000;
    }

    private sealed class Sink : ICombatSink
    {
        public CombatRecord? Last;
        public void Enqueue(CombatRecord record) => Last=record;
    }

    internal static void Worker()
    {
        var role=new SkillGameSession(22,33,44,Guid.NewGuid());
        var foe=new NearbyMonster(Guid.NewGuid(),1195,"Test",new(2,0,0),Level:12);
        var world = new HuntWorld(role,new(0,new(0,0,0),DateTimeOffset.UtcNow),HuntLife.Alive,
            new(foe.Id,160,true,false,foe.Position,12),null,13) {PlayerHealth=new(100,100)};
        var skills=new AccountSkillSettings { Enabled=true,Rogue=new(){ Enabled=true },
            Priority=[new(6760,"刺骨"),new(1757,"邪恶攻击")] };
        var style=new CombatPreferences(true);
        var clock=new Clock();
        var sink=new Sink();
        var frame=new SkillCombatFrame(role,foe.Id,true,100,0,0,0,0,0,0,false,[],
            ImmutableDictionary<uint,string?>.Empty.Add(1757,"D2").Add(6760,"D3"))
            { PlayerHealth=new(100,100), TargetDistance=2, Rogue=new(60,105,1,155,287,false),
              RangedReadiness=skills.Priority.ToImmutableDictionary(s=>s.SpellId,_=>new RangedSkillStatus(SkillReadiness.Ready,2)) };
        byte[]? saved=null;
        int changed=0;
        for(int i=0;i<900;i++)
        {
            var mode=i<10 || i==899 ? CombatLearningMode.Shadow : CombatLearningMode.Adaptive;
            var session=new CombatLearningSession(4,sink,NoOpAppLogger.Instance,mode,clock,owner:role);
            session.Attach("real-role",i,saved,false);
            session.Configure(skills,null,13);
            session.ObserveWorld(world,HuntState.Fight,100+i);
            session.ObserveEquipment(role,"gearA");
            session.Survey(world,[foe]);
            session.Begin(world,foe,false);
            var first=frame with {GameTick=1,Rogue=frame.Rogue! with { Points=0,Health=210 }};
            session.CheckReceipt(first,true);
            session.RogueStep(first,skills,style,new(1757,RogueAction.Build,"Build",""),true);
            clock.Now+=60;
            session.Feedback(frame,1757,"confirmed");
            clock.Now+=120;
            session.RecordPublishedCombat(frame,style);
            var proposed=session.Propose(frame,skills,style);
            var decision=RoguePlanner.Choose(frame,skills.Priority,skills.Rogue,proposed);
            if(mode==CombatLearningMode.Shadow) Check(proposed==style,"shadow input changed");
            bool finish=decision.SpellId==6760;
            if (finish) changed++;
            var issued=i<2 ? frame with {GameTick=201,Rogue=frame.Rogue! with {Energy=i==0?81:62}} : frame;
            session.CheckReceipt(issued,true);
            session.RogueStep(issued,skills,style,decision,true);
            clock.Now+=90;
            session.Feedback(frame with {GameTick=300, Rogue=frame.Rogue! with {Points=finish?0:2, Health=80}},decision.SpellId,"confirmed");
            clock.Now+=finish?400:4000;
            session.Kill(role,foe.Id);
            if(i==0) session.ObserveEquipment(role,"gearB");
            session.Search(world,[],[]);
            session.StopCycle();
            var battle=sink.Last!;
            var t=JsonSerializer.Deserialize<BattleTimeline>(battle.Timeline!)!;
            Check(t.Sequences is [{Prefix:[1757], Baseline:1757, Result:"confirmed", StepIndex:1}] &&
                t.Sequences[0].Actual==decision.SpellId && battle.Steps[1].Intervened==finish,"ordered trace absent");
            saved=battle.EvolutionState;
            if(i==0)
            {
                Check(CombatProgress.Read(saved).Sequences is {Cells.Count:2} initial &&
                    initial.Cells.All(x=>x.Kit==t.Loadout+"-gearA"),"post-kill equipment must not relabel a fight");
                Check(t.Sequences[0].ObservedMs is null && t.Actions.Single(x=>x.Choice.Stage=="sequence")
                    is { Result:"aborted",ObservedMs:null } && battle.Steps[1].Energy==81,
                    "changed control state must train the actual step only");
            }
            if(i==1)
                Check(t.Sequences[0] is { StateChanged:false,ObservedMs:>0 } &&
                    t.Actions.Single(x=>x.Choice.Stage=="sequence").Result=="confirmed" && battle.Steps[1].Energy==62,
                    "ordinary regeneration within an identical state needs to remain comparable");
            if (i==899)
            {
                var progress=CombatProgress.Read(saved);
                Check(progress.Sequences?.Samples==1800 && progress.Changed==changed && changed>8 &&
                    t.Sequences[0].Suggested==6760 && t.Sequences[0].Actual==1757 &&
                    CombatEvolution.Restore(progress.Policy).Promotions>0,
                    "must discover, try, promote, restore and then shadow the preferred continuation");
            }
        }
    }

    internal static void Discovery()
    {
        var role=new SkillGameSession(22,33,44,Guid.NewGuid());
        var foe=new NearbyMonster(Guid.NewGuid(),1195,"Test",new(2,0,0),Level:12);
        var world=new HuntWorld(role,new(0,new(0,0,0),DateTimeOffset.UtcNow),HuntLife.Alive,
            new(foe.Id,105,true,false,foe.Position,12),null,13) {PlayerHealth=new(100,100)};
        var skills=new AccountSkillSettings { Enabled=true,Rogue=new(){ Enabled=true },
            Priority=[new(6760,"刺骨"),new(1757,"邪恶攻击")] };
        var style=new CombatPreferences(true);
        var clock=new Clock();
        var sink=new Sink();
        var frame=new SkillCombatFrame(role,foe.Id,true,900,0,0,0,0,0,0,false,[],
            ImmutableDictionary<uint,string?>.Empty.Add(1757,"D2").Add(6760,"D3"))
            {PlayerHealth=new(100,100), TargetDistance=2, Rogue=new(48,105,3,105,239,false),
             RangedReadiness=skills.Priority.ToImmutableDictionary(s=>s.SpellId,_=>new RangedSkillStatus(SkillReadiness.Ready,2))};

        CombatLearningSession Session(byte[]? saved,CombatLearningMode mode,string gear,int level=13,
            AccountSkillSettings? configuration=null)
        {
            var current=world with {PlayerLevel=level};
            var s=new CombatLearningSession(4,sink,NoOpAppLogger.Instance,mode,clock,owner:role);
            s.Attach("role",1,saved,false);
            s.Configure(configuration??skills,null,level);
            s.ObserveWorld(current,HuntState.Fight,1);
            s.ObserveEquipment(role,gear);
            s.Survey(current,[foe]);
            s.Begin(current,foe,false);
            return s;
        }
        var observed=new List<HuntSkill>();
        var initial=Session(null,CombatLearningMode.Shadow,"A");
        initial.End();
        var kit=JsonSerializer.Deserialize<BattleTimeline>(sink.Last!.Timeline!)!.Loadout+"-A";
        CombatStep Step(uint id,int at,int health,int stars) =>
            new(at,(uint)at+1,health,239,48,stars,1757,6760,id,id,id,"test","confirmed"){Acknowledged=true};
        byte[] History(int count,int seed,bool confirmed=true, bool opener=false,string? creditScope=null,int previousHp=110,int duration=3600)
        {
            var scope=creditScope??kit+".13";
            var policy=new CombatEvolution(seed);
            var sequences=new CombatSequenceModel();
            for(int i=0;i<count;i++)
            {
                var prior=policy.Choose("sequence",scope+".n3.p2.h"+i+".m2.e1.s1757","1757",["1757","6760"],false,true);
                policy.Observe(prior,5000,false,true);
                if(opener)
                    policy.Observe(policy.Choose("opening",scope+".test","throw",["throw","approach"],false,true),
                        5000,false,true);
                sequences.Learn(kit,[Step(1757,0,170,2),Step(1757,500,previousHp,3),
                    Step(6760,duration-300,Math.Min(previousHp,60),4) with {Feedback=confirmed?"confirmed":"kill_pending"}],duration);
            }
            return new CombatProgress{Battles=count,Sequences=sequences}.Save(policy);
        }
        (CombatRecord Current,StageDecision Decision) Evaluate(byte[] history, CombatLearningMode mode=CombatLearningMode.Adaptive,
            string gear="A", bool success=true, bool adverse=false, bool opening=false,
            bool complete=true, bool terminal=false, int level=13, AccountSkillSettings? configuration=null)
        {
            var session=Session(history,mode,gear,level,configuration);
            session.SkillObserved=(_,_,sample)=>observed.Add(sample);
            if(adverse || opening)
            {
                session.Decide("opening","throw",["throw","approach"],"test",true);
                session.Outcome("opening","throw","confirmed");
            }
            var first=frame with {GameTick=1,Rogue=frame.Rogue! with { Points=2,Health=170 }};
            session.CheckReceipt(first,true);
            session.RogueStep(first,skills,style,new(1757,RogueAction.Build,"Build",""),true);
            clock.Now+=120;
            session.Feedback(frame,1757,"confirmed");
            clock.Now+=150;
            session.RecordPublishedCombat(frame,style);
            var proposed=session.Propose(frame,skills,style);
            var action=RoguePlanner.Choose(frame,skills.Priority,skills.Rogue,proposed);
            session.CheckReceipt(frame,true);
            session.RogueStep(frame,skills,style,action,success);
            if(success && !terminal)
            {
                clock.Now+=180;
                session.Feedback(frame with {GameTick=1200,Rogue=frame.Rogue! with
                    {Health=Math.Min(45,frame.Rogue!.Health-1),Points=action.SpellId==6760?0:4}},action.SpellId,"confirmed");
            }
            clock.Now+=terminal ? 300 : 2100;
            if(adverse) session.End("death");
            else session.Kill(role,foe.Id);
            if (complete) session.Search(world,[],[]);
            session.StopCycle();
            var row=sink.Last!;
            var d=JsonSerializer.Deserialize<BattleTimeline>(row.Timeline!)!.Actions.Single(x=>x.Choice.Stage=="sequence");
            return (row,d);
        }
        var saved=History(9,1);
        static CombatSequenceTrace Trace(CombatRecord row) =>
            JsonSerializer.Deserialize<BattleTimeline>(row.Timeline!)!.Sequences.Single();
        var normal=frame;
        frame=frame with {Rogue=frame.Rogue! with {Health=40}};
        var nearby=History(9,1,previousHp:64);
        var sparse=Evaluate(nearby);
        Check(Trace(sparse.Current).Discovery is {AdjacentChains:9,AdjacentDraw:true,LocalBuilders:0} &&
            sparse.Decision.Choice is {Guided:true,Trial:true,Selected:"6760",SharedCredits:9,Probability:.5} &&
            sparse.Decision.Comparison is {Accepted:true,TrialCount:1,ControlCount:0} &&
            sparse.Current.Steps[^1].Intervened,"adjacent confirmed chains can fund a single sparse comparison");
        var adjacentControl=Evaluate(History(9,12345,previousHp:64));
        Check(adjacentControl.Decision.Choice is {Guided:true,Reason:"control",Selected:"1757",Probability:.5} &&
            Trace(adjacentControl.Current).Discovery?.AdjacentDraw==true,"adjacent randomized control");
        Check(observed.Count(s=>s.Sequence?.AdjacentDraw==true)==2,"both guided assignments published");
        if (Environment.GetEnvironmentVariable("WOWWOW_TEST_TRIAL_EXPORT") is {Length:>0} destination)
        {
            var folder=Directory.CreateDirectory(Path.Combine(destination,"trial-"+Guid.NewGuid().ToString("N"))).FullName;
            var account=Guid.NewGuid();
            var profileKey=CombatLearningStore.Profile(account,role.Player,4,CombatProgress.BaselineVersion)!;
            var writer=new CombatLearningStore(folder,new InMemoryAppLogger());
            try
            {
                int revision=0;
                foreach(var record in new[]{sparse.Current,adjacentControl.Current})
                {
                    writer.Enqueue(record with {ProfileKey=profileKey,ProfileVersion=CombatProgress.BaselineVersion,ProfileRevision=++revision});
                    var sample=new HuntTrainingFrame(3,Guid.NewGuid(),1,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),1,
                        4,13,1,0,0,0,"Fight","Alive",true,false,false,false,100,100,null,null,1,40,record.BattleId,
                        "Adaptive",null,null,null,null)
                    {
                        Skills=observed.Where(s=>s.Battle==record.BattleId).Select(s=>s with {Token=1}).ToArray(),
                        Policy=new("Free",null,null,null,null,false,false,false,false,false,false,null)
                    };
                    sample.Validate();
                    writer.RecordHunt(profileKey,sample,profileKey);
                }
            }
            finally {writer.DisposeAsync().AsTask().GetAwaiter().GetResult();}
            var reader=new CombatLearningStore(folder,new InMemoryAppLogger());
            try
            {
                string hunt=Path.Combine(folder,"hunt.jsonl.gz");
                Check(reader.ExportTraining(profileKey,Path.Combine(folder,"combat.jsonl.gz"))==2 &&
                    reader.ExportHunt(account,hunt)==2 && HuntDataset.Import(Path.Combine(folder,"hunt.db"),"A",hunt)==(2,0),
                    "two paired exports");
                Console.WriteLine(folder);
            }
            finally {reader.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        }
        foreach (var excluded in new[]{Evaluate(nearby,CombatLearningMode.Shadow),Evaluate(nearby,gear:"B"),
            Evaluate(History(8,1,previousHp:64)),Evaluate(History(9,1,false,previousHp:64)),
            Evaluate(History(9,1,previousHp:71)),Evaluate(History(9,1,previousHp:64,duration:1500)),
            Evaluate(sparse.Current.EvolutionState!)})
            Check(!excluded.Decision.Changed && Trace(excluded.Current).Discovery?.AdjacentDraw!=true,
                "no adjacent experiment after debit, unsafe evidence, short fight or different kit");
        var timed=Evaluate(nearby,terminal:true);
        Check(timed.Decision.Comparison is not {Accepted:true},"unconfirmed terminal cannot win a comparison");
        frame=frame with {Rogue=frame.Rogue! with {Health=48}};
        var above=Evaluate(History(9,1,previousHp:75));
        Check(!above.Decision.Changed && Trace(above.Current).Discovery?.AdjacentChains==0,"outside 20 percent");
        frame=normal;
        var upgraded=Evaluate(saved,level:14);
        Check(Trace(upgraded.Current).Discovery is {Eligible:true,LocalFinishers:9,Followups:9} &&
            Trace(upgraded.Current).Estimates.Single(x=>x.SpellId==1757).LocalSamples==9,
            "level change lost compatible confirmed transitions or timing estimates");
        Check(!upgraded.Decision.Changed && upgraded.Decision.Choice is {BaselineCount:0, Guided:false} &&
            upgraded.Decision.Choice.Context.Contains(".14.") && upgraded.Decision.Comparison is null,
            "old credits or comparison evidence crossed levels");
        var resumed=Evaluate(upgraded.Current.EvolutionState!,level:14);
        var scope14=upgraded.Decision.Choice.Context.Split(".n3.")[0];
        // A running worker resolves the skill catalog once. A level change between
        // fights must produce the same scope as a restart at the new level.
        foreach(bool viaSearch in new[]{false,true})
        {
            var continuous=Session(saved,CombatLearningMode.Adaptive,"A");
            continuous.End();
            var nextWorld=world with {PlayerLevel=14};
            if(viaSearch)
            {
                continuous.Search(nextWorld,[foe],[foe]);
                continuous.Decide("target","one",["one","two"],"test",true);
            }
            continuous.Begin(nextWorld,foe,false);
            continuous.Decide("opening","throw",["throw","approach"],"test",true);
            continuous.End();
            var current=JsonSerializer.Deserialize<BattleTimeline>(sink.Last!.Timeline!)!;
            Check(current.Loadout+"-A.14"==scope14 && current.Actions.Count==(viaSearch?2:1) &&
                current.Actions.All(d=>d.Choice.Context==scope14+".test"),
                "level change without restart must refresh the loadout before search and combat");
        }
        var funded=Evaluate(History(9,1,opener:true,creditScope:scope14),level:14,opening:true);
        Check(funded.Decision.Choice is {Guided:true,Trial:true,SharedCredits:9} &&
            funded.Decision.Comparison is {Accepted:true,TrialCount:1,ControlCount:0} &&
            JsonSerializer.Deserialize<BattleTimeline>(funded.Current.Timeline!)!.Actions[0].Choice.Reason=="reserved",
            "compatible history should allow a trial only with new credits and fresh comparison counts");
        Check(Trace(resumed.Current).Discovery is {LocalFinishers:9,LocalBuilders:10} &&
            CombatProgress.Read(resumed.Current.EvolutionState).Sequences!.Samples==31,
            "restart must not duplicate inherited observations");
        foreach(var isolated in new[]{Evaluate(saved,level:14,gear:"B"),
            Evaluate(saved,level:14,configuration:skills with {Rogue=skills.Rogue with {DamagePerPoint=11}}),
            Evaluate(History(9,1,false),level:14)})
            Check(Trace(isolated.Current).Discovery is {Eligible:false,LocalFinishers:0},
                "gear, configuration or timing-only finish leaked into discovery");
        var once=CombatProgress.Read(saved).Sequences!;
        once.Learn(kit,[Step(1757,0,190,1),Step(1757,600,155,2),Step(6760,1600,78,3)],5200);
        Check(!once.Discover(kit,[1757],155,239,48,2,1757,6760).Eligible,
            "one successful three-point cast cannot unlock a two-point experiment");
        for(int i=0;i<2;i++)
            once.Learn(kit,[Step(1757,0,190,1),Step(1757,600,155,2),Step(6760,1600,78,3)],5200);
        Check(once.Discover(kit,[1757],155,239,48,2,1757,6760) is
            {Eligible:true, LocalFinishers:3, Followups:3},"use confirmed evidence at the immediately following point count");
        foreach(var negative in new[]{Evaluate(History(8,1)),Evaluate(History(9,1,false)),Evaluate(saved,gear:"B"),
            Evaluate(saved,CombatLearningMode.Shadow)})
            Check(!negative.Decision.Changed && !negative.Current.Steps[^1].Intervened,"ineligible guided trial");
        var chosen=Evaluate(saved);
        Check(chosen.Decision is { Choice.Trial:true, Choice.Selected:"6760", Choice.BaselineCount:0,
            Choice.Probability:.5, Result:"confirmed" } && chosen.Current.Steps[^1] is {Intervened:true,SpellId:6760},
            "confirmed transitions should allow an earlier finisher trial without changing local evidence");
        Check(!Evaluate(chosen.Current.EvolutionState!).Decision.Changed,"spent credits survived restart");
        Check(chosen.Decision.Comparison is { Accepted:true, TrialCount:1, ControlCount:0 },
            "expected a single confirmed trial");
        var stopped = Evaluate(saved,complete:false);
        var terminal = Evaluate(saved,terminal:true);
        Check(terminal.Decision.Result=="kill_pending" &&
            JsonSerializer.Deserialize<BattleTimeline>(terminal.Current.Timeline!)!.Sequences.Single().TimingOnly,
            "retain the pending last spell as timing only");
        foreach (var item in new[]{stopped, terminal})
            Check(item.Decision.Comparison is { Accepted:false, TrialCount:0, ControlCount:0 } &&
                CombatEvolution.Restore(CombatProgress.Read(item.Current.EvolutionState).Policy).Trials==0,
                "partial cycle or time-only hit attributed to randomized evidence");
        var blocked=Evaluate(saved,success:false);
        Check(blocked.Decision.Result=="blocked" && !Evaluate(blocked.Current.EvolutionState!).Decision.Changed,
            "blocked assignment cannot be immediately redrawn");
        var control=Evaluate(History(9,12345));
        Check(control.Decision.Comparison is { Accepted:true, TrialCount:0, ControlCount:1 },
            "expected an independent randomized control");
        Check(control.Decision is {Choice.Reason:"control", Choice.Probability:.5, Changed:false},
            "a randomized control must still use the original action");
        Check(control.Decision.Choice is { Guided:true, SharedCredits:9 } &&
            chosen.Decision.Choice is { Guided:true, SharedCredits:9 },"trial metadata missing");
        var failure=Evaluate(saved,adverse:true);
        var rejected=CombatEvolution.Restore(CombatProgress.Read(failure.Current.EvolutionState).Policy);
        Check(rejected.Adverse==1 && rejected.Rollbacks==1 &&
            !Evaluate(failure.Current.EvolutionState!).Decision.Changed,
            "do not blame the earlier ordinary opener for a failed trial");
        var policy=CombatEvolution.Restore(CombatProgress.Read(control.Current.EvolutionState).Policy);
        var key=control.Decision.Choice.Context;
        for(int i=0;i<15;i++)
        {
            var fallback=policy.Choose("sequence",key,"1757",["1757","6760"],true,true);
            Check(fallback.Reason is not ("control" or "trial"),"pooled and ordinary assignment must stay separate");
            policy.Observe(fallback,4200,false,true);
            policy=CombatEvolution.Restore(policy.Save());
        }
        var retry=policy.Choose("sequence",key,"1757",["1757","6760"],true,true,discover:true);
        Check(retry.Guided && retry.Probability==.5 && retry.Estimates[0].Compared==1,
            "restore comparison population without losing controls");
        var reserved=Evaluate(History(9,12345,opener:true),opening:true);
        var reservedActions=JsonSerializer.Deserialize<BattleTimeline>(reserved.Current.Timeline!)!.Actions;
        Check(reservedActions[0].Choice is {Reason:"reserved",Selected:"throw",Probability:1} &&
            reserved.Decision.Choice is {Guided:true,Reason:"control"},
            "a mature opening should leave room for a later experiment");
        var turn=Evaluate(reserved.Current.EvolutionState!,opening:true);
        var ordinary=JsonSerializer.Deserialize<BattleTimeline>(turn.Current.Timeline!)!.Actions;
        Check(ordinary[0].Choice.Reason is "trial" or "control" && !turn.Decision.Choice.Guided &&
            ordinary.Count(a=>a.Choice.Probability<1)==1,"other stages must regain their turn after restart");
    }

    internal static void Model()
    {
        var situation=new RogueState(60,105,1,151,287,false);
        var group=CombatLearningSession.SequenceContext(situation,[2764,1757,1757]);
        Check(group!=CombatLearningSession.SequenceContext(situation with {Health=199},[2764,1757,1757]) &&
            group!=CombatLearningSession.SequenceContext(situation,[1757,1757,1757]),
            "a stable policy cannot cross unrelated health or history groups");
        var learner = new CombatSequenceModel();
        CombatStep Step(uint spell, int index, int at, int hp, int points = 2) =>
            new(at, (uint)(index+1), hp, 287, 58, points, 1757,6760,1757,0,spell,"test","confirmed")
            { Acknowledged=true };
        foreach (uint first in new uint[] { 2764, 1757 })
        foreach (uint next in new uint[] { 1757, 6760 })
        for (int i=0; i<10; ++i)
        {
            var preferred = (first == 2764) == (next == 6760);
            var count = learner.Learn("a", [Step(first,0,0,220,1),Step(next,1,300,100),Step(1757,2,900,20,0)],
                preferred ? 1300 : 5500);
            Check(count==3,"each confirmed action can contribute only once");
        }
        var saved = JsonSerializer.SerializeToUtf8Bytes(learner);
        var restored = CombatSequenceModel.Read(saved);
        foreach (var model in new[] { learner,restored })
        {
            var a=model.Rank("a",[2764],100,287,58,2,[1757,6760]);
            var b=model.Rank("a",[1757],100,287,58,2,[1757,6760]);
            Check(a[0] is { SpellId:6760, Continuation: [1757], Samples:10 } &&
                b[0].SpellId==1757 && a[0].ExpectedMs < a[1].ExpectedMs,"prefix must change predicted best response");
            Check(model.Rank("b",[2764],100,287,58,2,[1757,6760]).All(x=>x.ExpectedMs==null),
                "equipment or rank change cannot borrow local outcomes");
            Check(model.Rank("a",[2764],100,287,58,2,[1757]) is [{ SpellId:1757 }],
                "never emit an action absent from the legal set");
        }
        var split=new CombatSequenceModel();
        var broken=Step(6760,1,200,170) with { Feedback="no_effect" };
        split.Learn("a",[Step(2764,0,0,220),broken,Step(1757,2,300,100)],1000);
        Check(split.Samples==2 && split.Rank("a",[],220,287,58,2,[2764])[0].Continuation.Length==0,
            "must not join across a broken chain");
        Check(split.Learn("a",[broken,broken with {Feedback="pending"},broken with {Acknowledged=false}],1000)==0,
            "unknown and unacknowledged input not learned as successful");
        var duplicate=new CombatSequenceModel();
        var uncertain=new[]{Step(2764,0,0,240),Step(1757,1,100,190),Step(6760,0,150,130),Step(1757,2,210,100)};
        Check(duplicate.Learn("a",uncertain,1000)==3 &&
            duplicate.Cells.Single(c=>c.HP==9).Prefix.Length==0 &&
            CombatSequenceModel.Prefix(uncertain,3).Length==0,"repeated input cannot become confirmed history");
        Check(CombatSkillFacts.For(4,1752)?.Family=="builder" &&
            CombatSkillFacts.For(4,2098)?.Family=="finisher","rank one skill descriptions");
        var policy = new CombatEvolution(123);
        var terminal = new CombatSequenceModel();
        var last=Step(6760,1,900,50) with { Feedback="kill_pending" };
        var start=Step(1757,0,100,120);
        Check(terminal.Learn("kit",[start,last],1200)==2 && terminal.TimingSamples==1 &&
            terminal.Rank("kit",[1757],50,287,58,2,[6760])[0] is { ExpectedMs:300, TimingSamples:1 } &&
            terminal.Rank("kit",[],120,287,58,2,[1757])[0].Continuation.Length==0,
            "a witnessed end provides a time observation only, never an inferred hit in the sequence");
        foreach (bool? ack in new bool?[]{ null, false })
            Check(terminal.Learn("kit",[last with{Acknowledged=ack}],1200)==0,"no receipt");
        Check(terminal.Learn("kit",[last],1901)==0 && terminal.Learn("kit",[last,start],1300)==1,
            "late or nonterminal pending spell");
        var early=CombatSequenceModel.LoadSeed();
        Check(early.Samples > 0 && early.Cells.All(c=>c.Kit=="seed") &&
            early.Cells.Any(x=>x.Prefix.Length!=0) && early.Cells.All(x=>x.Spell!=0),"packaged seed");
        var choice = policy.Choose("sequence","slot","1757",["1757","6760"],false,true);
        policy.Observe(choice, 750, false, true);
        Check(CombatEvolution.Restore(policy.Save()).Samples==1,"sequence policy persists");
    }
}
