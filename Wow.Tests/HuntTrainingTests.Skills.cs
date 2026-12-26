using System.Collections.Immutable;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Paths;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifySkills(string root,HuntWorld world)
    {
        var clock=new Clock();
        var frames=new List<HuntTrainingFrame>();
        var gen=Guid.NewGuid();
        var owner=world.Session;
        var id=world.Target.Id;
        var account=Guid.NewGuid();
        var key=CombatLearningStore.Profile(account,owner.Player,4,"test")!;
        var log=new InMemoryAppLogger();
        await using (var store=new CombatLearningStore(root,log))
        {
            var learning=new CombatLearningSession(4,store,log,CombatLearningMode.Collect,clock,owner:owner);
            var catalog = new SkillCatalog(1,[new(2764,"Throw",false),new(1752,"Sinister Strike",false)],
                [new(1,false,SkillBarActionKind.Spell,2764,["D1"]),new(2,false,SkillBarActionKind.Spell,1752,["D2"])])
                { Session=owner };
            var plan = StartupSkillConfiguration.ForClass(new(){Skills=new(){Enabled=true}},4,catalog);
            learning.Configure(plan.Skills,catalog,13);
            learning.Begin(world,null,false);
            var recorder=new HuntTrainingRecorder(owner.Player,4,"Collect",f=>{frames.Add(f);store.RecordHunt(key,f);},
                ()=>new(HuntState.Fight,false,learning.ActiveBattle,id,id,Owner:owner,Intended:id),clock);
            learning.SkillObserved=recorder.Skill;
            var cast=new SkillCombatFrame(owner,id,true,100,0,0,0,0,0,0,false,[],
                ImmutableDictionary<uint,string?>.Empty.Add(2764,"PRIVATE_KEY"))
                { Rogue=new(100,100,0,200,200,false),PlayerHealth=new(100,100),TargetDistance=22 };
            recorder.Observe(world,gen,1,false);
            learning.CheckReceipt(cast,true);
            learning.OtherStep(cast,2764,"opening");
            clock.Ms=200;
            var feedback=cast with { GameTick=200,Rogue=new(100,100,0,150,200,false),PlayerHealth=new(95,100) };
            learning.Feedback(feedback with { Target=Guid.NewGuid() },2764,"confirmed");
            learning.Feedback(cast,2764,"confirmed");
            recorder.Observe(world,gen,2,false);
            Check(frames.Count==1,"foreign target and stale confirmation ignored");
            learning.Feedback(feedback,2764,"confirmed");
            learning.Feedback(feedback,2764,"confirmed");
            recorder.Observe(world,gen,2,false);
            Check(frames.Count==1,"duplicate publication cannot consume skill");
            recorder.Observe(world,gen,3,false);
            Check(frames.Last().Skills is [{ SkillMode:"Enhanced",SelectionSource:"discovered",
                Purpose:"openingThrow",Feedback:"confirmed",TargetLossPercent:25,
                PlayerLossPercent:5,Distance:22,Proactive:true,Step:0,FeedbackMs:200 } skill] &&
                skill.Battle==frames.Last().Battle && skill.Token==frames.Last().Target,"skill feedback alignment");
            learning.CheckReceipt(feedback,true);
            learning.OtherStep(feedback,2764,"combination_throw");
            var retry=feedback with { GameTick=300 };
            learning.RecordRetry(retry,2764,200,false);
            learning.Feedback(retry,2764,"no_effect");
            recorder.Observe(world,gen,4,false);
            Check(frames.Last().Skills is [{ Feedback:"stale_feedback",Purpose:"gapThrow",Retries:1,
                UnacknowledgedRetries:1,TargetLossPercent:null }],"retry cannot confirm itself");
            learning.CheckReceipt(retry,true);
            learning.OtherStep(retry,2764,"finishing_throw");
            learning.Feedback(retry with { GameTick=400,Rogue=new(100,100,0,180,200,false) },2764,"confirmed");
            recorder.Observe(world,gen,5,false);
            Check(frames.Last().Skills is [{ Purpose:"finishingThrow",Mixed:true,TargetLossPercent:-15 }],
                "net healing must remain signed");
            var next=retry with { GameTick=500 };
            learning.CheckReceipt(next,true);
            learning.OtherStep(next,2764,"priority");
            learning.Kill(owner,id);
            recorder.Observe(world,gen,6,false);
            Check(frames.Last().Skills is [{ Feedback:"kill_pending",TargetLossPercent:null,Proactive:null }],
                "kill without feedback cannot prove damage");
            var observed=frames[1].Skills![0];
            recorder.Skill(owner,id,observed);
            recorder.Observe(world,Guid.NewGuid(),1,false);
            Check(frames.Last().Skills==null,"do not carry skill across generations");
            try { (frames[1] with { Skills=[observed with { TargetLossPercent=101 }] }).Validate();
                throw new Exception("impossible percentage"); }
            catch (InvalidDataException) { }
        }
        var archive=Path.Combine(root,"skills.jsonl.gz");
        await using var reader=new CombatLearningStore(root,log);
        Check(reader.ExportHunt(account,archive)==frames.Count,"skills persisted");
        var db=Path.Combine(root,"skills.db");
        HuntDataset.Import(db,"A",archive);
        Check(HuntDataset.Import(db,"A",Path.Combine(root,"combat-learning.db"))==(0,frames.Count),
            "backup and export identical");
        var stats=HuntDataset.Skills(db).ToDictionary(x=>x.Key.Purpose);
        Check(stats["openingThrow"].Key is { SkillMode:"Enhanced",SelectionSource:"discovered" },
            "trainer retains automatic selection source");
        Check(stats.Count==4 && stats["openingThrow"] is { Confirmed:1,CleanConfirmed:1,MeanTargetNetLossPercent:25,
            MeanPlayerNetLossPercent:5 } && stats["gapThrow"] is { Unknown:1,Retried:1,MissingReceipt:1 } &&
            stats["finishingThrow"] is { Mixed:1,MeanTargetNetLossPercent:null } && stats["priority"].Unknown==1,
            "separate uncertain feedback and clean estimates");
    }
}
