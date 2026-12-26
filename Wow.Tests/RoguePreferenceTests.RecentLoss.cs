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
    internal static void RecentLoss()
    {
        var frame = Sample(1,200,60) with
        {
            PlayerHealth = new(180,200), TargetDistance = 2,
            RangedReadiness = Plan.Priority.ToImmutableDictionary(s => s.SpellId,
                _ => new RangedSkillStatus(SkillReadiness.Ready,2))
        };
        var clock = new BattleTime();
        var sink = new Battles();
        var logger = new InMemoryAppLogger();
        var style = new CombatPreferences(true);
        var session = new CombatLearningSession(4,sink,logger,CombatLearningMode.Adaptive,clock,owner:frame.Session);
        session.Attach("test",0,new CombatProgress().Save(new CombatEvolution(1)),false);
        var world = new HuntWorld(frame.Session,new(0,new(0,0,0),DateTimeOffset.UtcNow),HuntLife.Alive,
            new(frame.Target,200,true,false,Level:12),null,13) { PlayerHealth=frame.PlayerHealth };
        var monster = new NearbyMonster(frame.Target,123,"test",Level:12);
        var history = new RecentSkillLoss(clock);
        LossForecast? Estimate(int stars=2) => history.Forecast(123,frame.Rogue! with {Points=stars});

        BattleTimeline Hit(int loss, bool finish=false, bool retry=false, bool pet=false, int remaining=0)
        {
            var before = frame with { Rogue=frame.Rogue! with {Points=finish ? 2 : 1} };
            var spell = finish ? Finish.SpellId : Build.SpellId;
            session.Survey(world,[monster]);
            session.Begin(world with {HasActivePet=pet},monster,false);
            session.CheckReceipt(before,true);
            session.RogueStep(before,Plan,style,new(spell,finish ? RogueAction.Finish : RogueAction.Build,"test",""),true);
            if (retry) session.RecordRetry(before,spell,before.GameTick,true);
            clock.Now+=100;
            var after = before with {GameTick=200,Rogue=before.Rogue! with {Health=200-loss,Points=finish ? 0 : 2,Energy=15}};
            session.Feedback(after,spell,"confirmed");
            clock.Now+=1000;
            if (remaining>0)
            {
                var current = after with {GameTick=1200,Rogue=after.Rogue! with {Health=remaining,Energy=60}};
                var choice=session.Propose(current,Plan,style);
                var fields=logger.Entries.Last(e=>e.EventName=="combat.learning.sequence").Fields;
                var expected=remaining==35 ? Build.SpellId : Finish.SpellId;
                Check(Equals(fields["recentClose"],expected) && Equals(fields["suggested"],expected) &&
                    Equals(fields["selected"],choice.Advice?.SpellId ?? Build.SpellId) &&
                    (remaining!=35 || choice.Advice==null),"recommend a sufficient closer and respect trial controls");
            }
            session.Kill(frame.Session,frame.Target);
            session.StopCycle();
            var record = sink.Records.Last();
            var timeline=JsonSerializer.Deserialize<BattleTimeline>(record.Timeline!)!;
            history.Learn(record,timeline);
            return timeline;
        }

        Hit(44,retry:true);
        Hit(44,pet:true);
        Hit(200);
        for (int i=0;i<3;i++) Hit(44);
        Check(Estimate()==null,"ignore pets, retries and clipped kills");
        Check(Hit(44).Observations.Single().RecentLoss==null,"no future outcome leakage");
        Check(Estimate()==new LossForecast(18,null),"stable net loss with safety margin");
        var sample=Hit(110,remaining:35).Observations.Single();
        Check(sample.RecentLoss==new LossForecast(18,null) && sample.TargetHealthLossPercent==50 &&
            sample.SpellDamagePercent==null && Estimate()!.BuilderPercent==18,"outlier and separate attribution");
        Check(history.Forecast(124,frame.Rogue!)==null &&
            history.Forecast(123,frame.Rogue! with {MaximumHealth=221})==null,"target isolation");
        for (int i=0;i<4;i++) Hit(88,finish:true);
        Check(Estimate()==new LossForecast(18,36) && Estimate(3)!.FinisherPercent==null,"star isolation");
        Hit(44,remaining:60);
        Hit(22);
        Check(Estimate()!.BuilderPercent==null,"suspend after a sudden decrease");
        for (int i=0;i<3;i++) Hit(22);
        Check(Estimate()!.BuilderPercent==9,"adapt to lower output");
        for (int i=0;i<4;i++) Hit(66);
        Check(Estimate()!.BuilderPercent==27,"adapt to higher output");
        session.ObserveEquipment(frame.Session,"new");
        Check(Hit(44).Observations.Single().RecentLoss==null,"gear change clears forecasts");
        clock.Now+=300000;
        Check(Estimate()==null,"expire old observations");
    }
}
