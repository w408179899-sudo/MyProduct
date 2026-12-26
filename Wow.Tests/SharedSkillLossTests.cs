using System.Collections.Immutable;
using System.Text.Json;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class RoguePreferenceTests
{
    private sealed class CloseInput : ISkillCombatSession
    {
        public bool? LastCastAcknowledged => true;
        internal uint Sent;
        internal bool Checked;
        public Task<SkillCombatFrame> ReadAsync(CancellationToken token) => throw new Exception("unexpected read");
        public Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected,uint spellId,CancellationToken token,
            bool opening=false,bool melee=false,CombatPreferences style=default,Func<SkillCombatFrame,bool>? confirmCast=null)
        {
            if (confirmCast!=null)
            {
                Check(!confirmCast(expected with {EnemyHealth=new(190,220)}) &&
                    !confirmCast(expected with {PlayerHealth=new(30,200)}) &&
                    !confirmCast(expected with {GameTick=expected.GameTick+501}) &&
                    confirmCast(expected),"published input recheck");
                Checked=true;
            }
            Sent=spellId;
            return Task.FromResult<SkillCombatFrame?>(expected);
        }
    }

    internal static async Task SharedLoss()
    {
        var shared = new RecentSkillLoss(TimeProvider.System);
        foreach (byte role in new byte[]{8,1,3,2,5,7,9,11})
        {
            var clock = new BattleTime();
            var sink = new Battles();
            var log = new InMemoryAppLogger();
            var plan = new AccountSkillSettings {Enabled=true,Priority=[new(901,"Hit A"),new(902,"Hit B")]};
            var frame = Sample(0,200,50) with {Rogue=null,EnemyHealth=new(200,220),PlayerHealth=new(180,200),
                Keys=ImmutableDictionary<uint,string?>.Empty.Add(901,"D1").Add(902,"D2").Add(903,"D3")};
            var world = new HuntWorld(frame.Session,new(0,new(0,0,0),DateTimeOffset.UtcNow),HuntLife.Alive,
                new(frame.Target,200,true,false,Level:12),null,13) {PlayerHealth=frame.PlayerHealth};
            var monster = new NearbyMonster(frame.Target,123,"test",Level:12);
            var session = new CombatLearningSession(role,sink,log,CombatLearningMode.Adaptive,clock,owner:frame.Session);
            session.Attach("test",0,new CombatProgress().Save(new CombatEvolution(1)),false);
            session.Configure(plan,null,13);
            void Start()
            {
                session.Survey(world,[monster]);
                session.Begin(world,monster,false);
            }
            BattleTimeline End()
            {
                clock.Now+=500;
                session.Kill(frame.Session,frame.Target);
                session.StopCycle();
                var r=sink.Records.Last();
                var timeline=JsonSerializer.Deserialize<BattleTimeline>(r.Timeline!)!;
                shared.Learn(r,timeline);
                return timeline;
            }
            var group=RecentSkillLoss.Group(plan.Priority[0])!;
            Check(shared.Forecast(role,123,220,group)==null,"class isolation");
            for (int i=0;i<9;i++)
            {
                Start();
                uint id=i<5 ? 901u : 902u;
                session.CheckReceipt(frame,true);
                session.OtherStep(frame,id,"priority");
                clock.Now+=100;
                session.Feedback(frame with {GameTick=200,EnemyHealth=new(i<5 ? 178 : 134,220)},id,"confirmed",
                    delayedCast:i==0);
                var a=End().Observations.Single();
                Check(a.RecentSkillLossPercent==null && a.SkillGroup!=null,"skip delayed casts and separate skills");
            }
            Check(shared.Forecast(role,123,220,group)==9,"class forecast");
            plan=plan with {Priority=[new(903,"Hit A"),plan.Priority[1]]};
            session.Configure(plan,null,14);
            var current=frame with {EnemyHealth=new(44,220)};
            bool changed=false;
            for(int i=0;i<40 && !changed;i++)
            {
                Start();
                var input=new CloseInput();
                var rotation=new SkillRotation(i==0 ? plan with {SelectionMode=SkillSelectionMode.Manual} : plan,
                    input,log,clock){Learning=session,CombatStyle=new(true)};
                bool guarded=false;
                await rotation.TickAsync(current,CancellationToken.None,beforeInput:_=>{
                    guarded=session.PendingSequenceChange(current);
                    return Task.FromResult(true);
                });
                var observed=End().Observations.Single();
                var step=sink.Records.Last().Steps.Single();
                Check(step.Baseline==903 && step.Suggested==(i==0 ? 0u : 902u),"manual and adaptive suggestions");
                changed=step.Intervened;
                Check(observed.RecentSkillLossPercent==(changed ? 27 : 9) &&
                    input.Sent==(changed ? 902u : 903u) && input.Checked==changed && guarded==changed,
                    "same name rank and dispatch");
            }
            Check(changed,"funded closer trial");
        }
    }
}
