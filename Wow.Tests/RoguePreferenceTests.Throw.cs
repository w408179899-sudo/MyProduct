using System.Collections.Immutable;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class RoguePreferenceTests
{
    internal static async Task ThrowPursuitAsync()
    {
        var ready = Sample(2, 32, 55) with
        {
            Session = HuntTests.ThrowScope, GameTick = 1000, PlayerHealth = new(180, 200),
            OpeningSkills = ImmutableDictionary<uint, OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready))
        };
        HuntWorld World(decimal target, decimal actor = 0) => new(ready.Session,
            new(ready.Session.Map, new(actor, 0, 0), DateTimeOffset.UtcNow), HuntLife.Alive,
            new(ready.Target, 32, true, false, new(target, 0, 0)), null, 13);
        var flight = new RogueFlight();
        Check(!flight.Observe(World(2), ready) &&
            !flight.Observe(World(4), ready with { GameTick = 1300 }) &&
            !flight.Observe(World(7), ready with { GameTick = 1300 }) &&
            flight.Observe(World(7), ready with { GameTick = 1800 }), "escape needs consecutive outward target motion");
        Check(!flight.Observe(World(5), ready with { GameTick = 2150 }), "foldback must cancel escape");
        flight = new RogueFlight();
        Check(!flight.Observe(World(2), ready) &&
            !flight.Observe(World(2, -3), ready with { GameTick = 1400 }) &&
            !flight.Observe(World(2, -6), ready with { GameTick = 1800 }), "player retreat is not flight");
        flight = new RogueFlight();
        Check(!flight.Observe(World(10), ready) &&
            !flight.Observe(World(13), ready with { GameTick = 1400 }) &&
            !flight.Observe(World(16), ready with { GameTick = 1800 }), "ranged opener is not a finishing pursuit");
        flight = new RogueFlight();
        flight.Observe(World(2), ready);
        flight.Observe(World(4), ready with { GameTick = 1400 });
        Check(!flight.Observe(World(7), ready with { GameTick = 1800, Target = Guid.NewGuid() }),
            "different target invalidates flight");

        var settings = Plan with { OpeningEnabled = true, Opening = [new(2764, "投掷")] };
        var reader = new Reader(ready);
        var keyboard = new HuntTests.RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, keyboard);
        var game = new DmaHuntSession(provider, keyboard, keyboard);
        var rotation = new SkillRotation(settings, game, NoOpAppLogger.Instance, huntOpening: true)
            { CombatStyle = new CombatPreferences(true) };
        var first = await provider.ReadAsync(default);
        Check(!rotation.CanFinishWithThrow(first), "finisher cannot precede opener");
        await rotation.TickAsync(first, default);
        await Task.Delay(170);
        await rotation.TickAsync(ready with { GameTick = 1080 }, default);
        Check(keyboard.Keys.SequenceEqual(["D4"]), "normal pending opener must not be repeated");
        await rotation.TickAsync(ready with
        {
            GameTick = 1100, GlobalCooldown = true, Cooldowns = [new(2764, 0, 0, 0, 0, 0, 133, 1100, 1500)]
        }, default);
        var next = ready with { GameTick = 3600, TargetDistance = 7 };
        Check(rotation.CanFinishWithThrow(next) && !rotation.HasReadyOpening(next), "finish must not reset opening");
        Check(!rotation.CanFinishWithThrow(next with { BlockedByClaim = true }) &&
              !rotation.CanFinishWithThrow(next with { GlobalCooldown = true }) &&
              !rotation.CanFinishWithThrow(next with { Target = Guid.NewGuid() }) &&
              !rotation.CanFinishWithThrow(next with { OpeningSkills = next.OpeningSkills!.Clear() }),
            "unavailable, contested or stale finishing throw");
        reader.Frame = next with { Rogue = next.Rogue! with { Health = 172 } };
        Check(!await rotation.TryFinishingThrowAsync(next, default), "target reset before key");
        reader.Frame = next with { PlayerHealth = new(20, 200) };
        Check(!await rotation.TryFinishingThrowAsync(next, default), "health fell before key");
        reader.Frame = next with { TargetDistance = 5 };
        Check(!await rotation.TryFinishingThrowAsync(next, default), "monster reversed before key");
        reader.Frame = next with { GameTick = 4900 };
        Check(!await rotation.TryFinishingThrowAsync(next, default), "finishing proposal expired before key");
        reader.Frame = next with { OpeningSkills = null, Keys = next.Keys.Add(2764, "D4") };
        Check(!await rotation.TryFinishingThrowAsync(next, default), "generic key alone cannot authorize throw");
        reader.Frame = next;
        Check(await rotation.TryFinishingThrowAsync(next, default), "legal throw");
        await rotation.TickAsync(next with
        {
            GlobalCooldown = true, Cooldowns = [new(2764, 0, 0, 0, 0, 0, 133, next.GameTick, 1500)]
        }, default);
        await Task.Delay(100);
        await rotation.TickAsync(next with { GameTick = 3800 }, default);
        Check(keyboard.Keys.SequenceEqual(["D4", "D4"]) && rotation.HasPendingAction,
            "same-tick cooldown must neither confirm nor repeat a pending throw");
        await rotation.TickAsync(next with
        {
            GameTick = 3900, GlobalCooldown = true, Cooldowns = [new(2764, 0, 0, 0, 0, 0, 133, 3900, 1500)]
        }, default);
        Check(!rotation.HasPendingAction && rotation.RogueMeleePhase(next) && !rotation.HasReadyOpening(next) &&
            !rotation.CanFinishWithThrow(next), "throw confirmed once, melee resumed and no second finisher");

        var sink = new Battles();
        var clock = new BattleTime();
        var profile = new CombatLearningSession(4, sink, NoOpAppLogger.Instance, CombatLearningMode.Adaptive,
            clock, owner: ready.Session);
        profile.Attach("test", 0, new CombatProgress().Save(new CombatEvolution(1)), false);
        var monster = new NearbyMonster(ready.Target, 123, "test", Level: 12);
        var style = new CombatPreferences(true);
        var tried = false;
        for (var i = 0; i < 100 && !tried; i++)
        {
            var close = World(2) with { PlayerHealth = ready.PlayerHealth };
            profile.Survey(close, [monster]);
            profile.Begin(close, monster, false);
            profile.RogueStep(ready, settings, style, new(1757, RogueAction.Build, "Build", ""), true);
            clock.Now += 100;
            profile.Feedback(ready with { GameTick = 1100, Rogue = ready.Rogue! with { Points = 3 } }, 1757, "confirmed");
            profile.ObserveThrowOpportunity(close, ready with { GameTick = 1100 }, style, true, false);
            clock.Now += 300;
            profile.ObserveThrowOpportunity(World(4), ready with { GameTick = 1400 }, style, true, false);
            clock.Now += 500;
            tried = profile.ObserveThrowOpportunity(World(7), ready with { GameTick = 1900 }, style, true, true);
            Check(!tried || i >= 8, "pursuit cannot explore before warmup");
            clock.Now += 300;
            if (tried)
            {
                foreach (var turn in Enum.GetValues<HuntTests.ThrowTurn>())
                    await HuntTests.LearnedCombatThrowAsync(sink.Records.Last().EvolutionState!, settings, ready, sink, turn);
                Check(!profile.ObserveThrowOpportunity(World(4), ready with { GameTick = 2200 }, style, true, true),
                    "stale throw cancelled after turn-back");
            }
            else
            {
                profile.ObserveThrowOpportunity(World(7, 1), ready with { GameTick = 1900 }, style, true, true);
                profile.ObserveThrowOpportunity(World(7, 2), ready with { GameTick = 2200 }, style, true, true);
            }
            profile.Kill(ready.Session, ready.Target);
            profile.Search(close, [monster], [monster]);
            var timeline = JsonSerializer.Deserialize<BattleTimeline>(sink.Records.Last().Timeline!)!;
            var outcome = timeline.Actions.Single(a => a.Choice.Stage == "pursuit");
            Check(timeline.Retreat is { Health: 32, Distance: 7 } &&
                (tried ? outcome is { Result: "aborted", Choice.Selected: "throw" } :
                    outcome is { Result: "confirmed", Choice.Selected: "chase" } && timeline.PursuitYards == 2),
                "role-specific learning must preserve actual pursuit outcome");
        }
        Check(tried, "role learning should try a safe alternative after sufficient experience");

        // Warm the opening decision with real shadow outcomes, resume on the same role, then
        // attempt a bounded alternative. Neither unsafe actions nor a multi-skill opener can skip.
        var opener = World(14) with { PlayerHealth = ready.PlayerHealth };
        var shadow = new CombatLearningSession(4, sink, NoOpAppLogger.Instance, CombatLearningMode.Shadow,
            clock, owner: ready.Session);
        shadow.Attach("test", 0, new CombatProgress().Save(new CombatEvolution(1)), false);
        for (var i = 0; i < 12; ++i)
        {
            shadow.Survey(opener, [monster]);
            shadow.Begin(opener, monster, false);
            Check(!shadow.CompareOpening(opener, ready, style), "shadow cannot change configured throw");
            shadow.OtherStep(ready, 2764, "opening");
            shadow.ThrowFeedback(false, "pending");
            clock.Now += 900;
            shadow.Feedback(ready with { GameTick = 1900 }, 2764, "confirmed");
            shadow.ThrowFeedback(false, "confirmed");
            shadow.Kill(ready.Session, ready.Target);
            shadow.Search(opener, [monster], [monster]);
        }
        var snapshot = sink.Records.Last().EvolutionState!;
        Check(CombatEvolution.Restore(CombatProgress.Read(snapshot).Policy).Samples == 12,
            "clean shadow observations should warm up a future adaptive model");
        var far = World(21);
        shadow.Survey(far, [monster]);
        shadow.Begin(far, monster, false);
        shadow.ObserveThrowOpportunity(far, ready, style, true, false);
        clock.Now += 1000;
        Check(!shadow.CompareOpening(World(21, 7), ready with { GameTick = 2000 }, style, walking: true),
            "walking comparison stays passive in shadow");
        shadow.Kill(ready.Session, ready.Target);
        shadow.Search(opener, [monster], [monster]);
        Check(JsonSerializer.Deserialize<BattleTimeline>(sink.Records.Last().Timeline!)!.ThrowOpening is
            { InitialRange: 21, Range: 14, TravelYards: 7, ApproachMs: 1000, Approached: true, Walking: true },
            "throw after closing must retain approach cost");

        SkillRotation OpenerRotation(AccountSkillSettings rules, CombatPreferences preference,
            HuntWorld world, bool defense = false)
        {
            var session = new CombatLearningSession(4, sink, NoOpAppLogger.Instance, CombatLearningMode.Adaptive,
                clock, owner: world.Session);
            session.Attach("test", 12, snapshot, false);
            session.Survey(world, [monster]);
            session.Begin(world, monster, defense);
            return new SkillRotation(rules, game, NoOpAppLogger.Instance, huntOpening: true)
                { Learning = session, CombatStyle = preference };
        }
        var multi = settings with { Opening = [new(2764, "投掷"), Build] };
        Check(!OpenerRotation(multi, style, opener).TryDirectApproach(opener, ready) &&
              !OpenerRotation(settings with { OpeningEnabled = false }, style, opener).TryDirectApproach(opener, ready) &&
              !OpenerRotation(settings, default, opener).TryDirectApproach(opener, ready) &&
              !OpenerRotation(settings, style, opener, true).TryDirectApproach(opener, ready) &&
              !OpenerRotation(settings, style, opener).TryDirectApproach(opener, ready with { PlayerHealth = new(10, 200) }) &&
              !OpenerRotation(settings, style, opener).TryDirectApproach(opener, ready with { PlayerHealth = null }) &&
              !OpenerRotation(settings, style, opener).TryDirectApproach(opener with { Life = HuntLife.Dead }, ready) &&
              !OpenerRotation(settings, style, opener).TryDirectApproach(opener with { PlayerCastingOrChanneling = true }, ready) &&
              !OpenerRotation(settings, style, opener).TryDirectApproach(opener, ready with { Rogue = ready.Rogue! with { Health = 99 } }) &&
              !OpenerRotation(settings, style, opener).TryDirectApproach(opener, ready with { OpeningSkills = null }),
            "controlled opening cannot bypass configuration, safety, or current availability");
        var direct = OpenerRotation(settings, style, opener);
        Check(direct.TryDirectApproach(opener, ready) && direct.RogueMeleePhase(ready) &&
            !direct.TryDirectApproach(opener, ready) &&
            direct.HasReadyOpening(ready with { Target = Guid.NewGuid() }), "direct approach consumes only the current opener");
        await HuntTests.CompareRogueOpeningAsync(snapshot, settings, ready, sink);
        await ThrowGapAsync(settings, ready with { Rogue = ready.Rogue! with { Health = 152, Points = 0 }, TargetDistance = 2 });
    }

    private static async Task UtilityTrialAsync()
    {
        const uint id = 1259812;
        var skill = new ConfiguredSkill(id, "unknown");
        var plan = Plan with { Priority = [Finish, Build, skill], Discovered = new HashSet<uint> { id } };
        var sample = Sample(0, 71, 90);
        var frame = sample with
        {
            Rogue = sample.Rogue! with { MaximumHealth = 71, TargetCast = 0 },
            Keys = sample.Keys.Add(id,"D7"), TargetDistance = 2, PlayerHealth = new(99,100),
            RangedReadiness = sample.RangedReadiness.Add(id,new(SkillReadiness.Ready,2) { TargetedRange=true })
        };
        bool Compare(long hp) => RoguePlanner.CanCompare(frame with
            { Rogue = frame.Rogue! with { Health = hp, Points = 2 } }, Plan.Priority, Plan.Rogue);
        Check(Compare(23) && !Compare(24) && !Compare(12), "relative window preserves lethal finisher");
        var world = new HuntWorld(frame.Session, new(frame.Session.Map,new(0,0,0),DateTimeOffset.UtcNow),
            HuntLife.Alive,new(frame.Target,71,true,false,new(2,0,0)),null,4) { PlayerHealth=frame.PlayerHealth };
        var monster = new NearbyMonster(frame.Target,123,"test",Level:4);
        var sink = new Battles();
        var session = new CombatLearningSession(4,sink,NoOpAppLogger.Instance,CombatLearningMode.Adaptive,
            new BattleTime(),owner:frame.Session);
        session.Attach("test",0,new CombatProgress().Save(new CombatEvolution(1)),false);
        session.Survey(world,[monster]);
        session.Begin(world,monster,false);
        var trial = session.Propose(frame,plan,Eager);
        Check(trial.Advice is { UtilityTrial:true } &&
            session.Propose(frame,plan with { SelectionMode=SkillSelectionMode.Manual },Eager).Advice == null &&
            session.Propose(frame,plan with { Disabled=[skill] },Eager).Advice == null, "automatic utility only");
        var lost = frame with { RangedReadiness=frame.RangedReadiness.SetItem(id,new(SkillReadiness.Ready,2)) };
        var free = lost with { PlayerHealth=new(50,100), TargetDistance=12,
            Rogue=frame.Rogue! with { Points=2, Health=10, Energy=20 } };
        var advice = session.Propose(free,plan,Eager);
        Check(advice.Advice is { UtilityTrial:true } &&
            RoguePlanner.Choose(free,plan.Priority,plan.Rogue,advice).SpellId==id,"ready utility without range proof or builder");
        foreach (var invalid in new[] { frame with { GlobalCooldown=true },
            frame with { GameTick=601 }, frame with { Target=Guid.NewGuid() },
            frame with { RangedReadiness=frame.RangedReadiness.SetItem(id,new(SkillReadiness.Cooldown,2)) } })
            Check(RoguePlanner.Choose(invalid,plan.Priority,plan.Rogue,trial).SpellId != id,"unsafe trial");
        var success = new CombatLearningSession(4,new Battles(),NoOpAppLogger.Instance,CombatLearningMode.Adaptive,
            new BattleTime(),owner:frame.Session);
        success.Attach("test",0,new CombatProgress().Save(new CombatEvolution(1)),false);
        success.Survey(world,[monster]);
        success.Begin(world,monster,false);
        success.RogueStep(frame,plan,Eager,RoguePlanner.Choose(frame,plan.Priority,plan.Rogue,trial),false);
        success.RogueStep(frame,plan,Eager,RoguePlanner.Choose(frame,plan.Priority,plan.Rogue,trial),false);
        Check(success.Propose(frame,plan,Eager).Advice?.UtilityTrial!=true,"blocked utility must yield to rotation");
        success.End("interrupted");
        success.Begin(world,monster,false);
        success.CheckReceipt(frame,true);
        success.RogueStep(frame,plan,Eager,RoguePlanner.Choose(frame,plan.Priority,plan.Rogue,trial),true);
        Check(success.GuardUtility(frame,Eager).SpentUtility?.Contains(id)==true,"pending remains blocked");
        success.Feedback(frame with { GameTick=200 },id,"confirmed");
        Check(success.GuardUtility(frame,Eager).SpentUtility==null &&
            success.Propose(frame,plan,Eager).Advice==null,"confirmed returns to normal priority without another trial");
        var reader = new Reader(frame,plan);
        var keys = new HuntTests.RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader,NoOpAppLogger.Instance,keys);
        var rotation = new SkillRotation(plan,new DmaHuntSession(provider,keys,keys),NoOpAppLogger.Instance,
            huntOpening:true) { CombatStyle=Eager, Learning=session };
        var published = await provider.ReadAsync(default);
        reader.Frame = lost with { GameTick=101, Target=Guid.NewGuid() };
        await rotation.TickAsync(published,default);
        Check(keys.Keys.Count==0,"trial lost targeting before dispatch");
        reader.Frame = lost with { GameTick=102 };
        await rotation.TickAsync(await provider.ReadAsync(default),default);
        Check(keys.Keys.SequenceEqual(["D7"]),"trial can preempt a builder");
        reader.Frame = frame with { GameTick=2000 };
        await rotation.TickAsync(await provider.ReadAsync(default),default);
        Check(session.GuardUtility(frame,Eager).SpentUtility?.Contains(id)==true &&
            session.Propose(frame,plan,Eager).Advice==null,"no repeat after missing feedback");
        session.End();
        session.Survey(world,[monster]);
        session.Begin(world,monster,false);
        Check(session.GuardUtility(lost,Eager).SpentUtility==null &&
            session.Propose(lost,plan,Eager).Advice is { UtilityTrial:true },"retry next battle after missing feedback");
    }

    private static async Task ThrowGapAsync(AccountSkillSettings rules, SkillCombatFrame melee)
    {
        var sink = new Battles();
        var clock = new BattleTime();
        var style = new CombatPreferences(true);
        var monster = new NearbyMonster(melee.Target, 123, "test", Level: 13);
        var next = melee with { Rogue = melee.Rogue! with { Points = 1, Energy = 10 }, TargetDistance = 9 };
        HuntWorld World(decimal x = 9, decimal player = 0) => new(melee.Session,
            new(melee.Session.Map, new(player, 0, 0), DateTimeOffset.UtcNow), HuntLife.Alive,
            new(melee.Target, 152, true, false, new(x, 0, 0)), null, 13) { PlayerHealth = melee.PlayerHealth };
        var session = new CombatLearningSession(4, sink, NoOpAppLogger.Instance, CombatLearningMode.Adaptive, clock, owner: melee.Session);
        session.Attach("test", 0, new CombatProgress().Save(new CombatEvolution(1)), false);
        void Start(bool confirm = true)
        {
            session.Survey(World(2), [monster]);
            session.Begin(World(2), monster, false);
            session.CheckReceipt(melee, true);
            session.RogueStep(melee, rules, style, new(1757, RogueAction.Build, "Build", ""), true);
            clock.Now += 100;
            if (confirm) session.Feedback(next with { GameTick = 1100, TargetDistance = 2 }, 1757, "confirmed");
        }
        BattleTimeline End()
        {
            clock.Now += 500;
            session.Kill(melee.Session, melee.Target);
            session.Search(World(), [monster], [monster]);
            return JsonSerializer.Deserialize<BattleTimeline>(sink.Records.Last().Timeline!)!;
        }
        bool Observe(uint tick, bool clear = true, bool ready = true, long? publication = null) =>
            session.ObserveThrowOpportunity(World(), next with { GameTick = tick }, style, clear, ready, publication ?? tick);
        foreach (var missing in new[] { "feedback", "sight", "binding", "ticks", "prefix", "publication", "interrupted", "out_of_reach" })
        {
            Start(missing != "feedback");
            if (missing == "prefix")
                session.RogueStep(next with { GameTick = 1200 }, rules, style, new(1757, RogueAction.Build, "Build", ""), false);
            Observe(1300);
            if (missing == "out_of_reach")
                session.ObserveThrowOpportunity(World(), next with { GameTick = 1490,
                    RangedReadiness = next.RangedReadiness.SetItem(1757, new(SkillReadiness.Ready, 2)) }, style, true, true, 1490);
            else Observe(missing == "ticks" ? 1300u : 1490u, missing != "sight", missing != "binding",
                missing == "publication" ? 1300 : 1490);
            if (missing == "interrupted") session.InvalidateGap();
            Observe(1700);
            Check(End().ThrowGap is null, $"missing {missing} cannot earn a throw comparison");
        }
        var selected = false;
        for (int i = 0; i < 100 && !selected; i++)
        {
            Start();
            clock.Now += 200;
            foreach (uint tick in new uint[] { 1300,1320,1400,1490,1600 })
                Check(!Observe(tick), "short high-frequency observations are insufficient");
            clock.Now += 350;
            selected = Observe(1650);
            Check(!selected || i >= 8, "sustained gap must warm up independently");
            clock.Now += 250;
            if (selected)
            {
                var saved = sink.Records.Last().EvolutionState!;
                await HuntTests.LearnedCombatThrowAsync(saved, rules, melee, sink, HuntTests.ThrowTurn.Clear, gap: true);
                var played = sink.Records.Last();
                var audit = JsonSerializer.Deserialize<BattleTimeline>(played.Timeline!)!;
                var progress = CombatProgress.Read(played.EvolutionState);
                Check(played.Steps.Last() is { SpellId: 2764, Reason: "combination_throw", Feedback: "confirmed" } &&
                    audit.ThrowGap is { Prefix: [1757], ActionIndex: { } index } &&
                    audit.Actions[index] is { Choice.Selected: "throw", Result: "confirmed", ObservedMs: > 0 } &&
                    progress.Sequences!.Cells.Any(x => x is { Prefix: [1757], Spell: 2764 }) &&
                    progress.Enemies.Values.All(x => x.FlightOpportunities == 0) &&
                    progress.Enemies.Values.Any(x => x.GapOpportunities > 0),
                    "gap throw must be independently credited to its confirmed prefix");
                foreach (var turn in Enum.GetValues<HuntTests.ThrowTurn>().Where(t => t != HuntTests.ThrowTurn.Clear))
                    await HuntTests.LearnedCombatThrowAsync(saved, rules, melee, sink, turn, gap: true);
                Check(!session.ObserveThrowOpportunity(World(), next with
                {
                    GameTick = 1900, Rogue = next.Rogue! with { Energy = 11 }
                }, style, true, true, 1900), "an altered energy state cancels pending gap advice");
            }
            else session.ObserveThrowOpportunity(World(player: 1), next with { GameTick = 1900, TargetDistance = 8 }, style, true, true);
            var timeline = End();
            var action = timeline.Actions.Single(x => x.Choice.Stage == "pursuit");
            Check(timeline.Retreat is null && timeline.ThrowGap is { FirstTick: 1300, Tick: 1650, Frames: 6,
                Prefix: [1757], Health: 152, Distance: 9 } && action.Choice.Context.Contains(".gap1.") &&
                action.Result == (selected ? "aborted" : "confirmed"), "record sustained range separately from fleeing");
        }
        Check(selected, "observed stationary ranged target earns a bounded trial");
        BattleTimeline Recover(int first, int second, int third, uint middle = 1490, uint last = 1700)
        {
            Start();
            foreach (var (tick, energy) in new[] { (1300u, first), (middle, second), (last, third) })
                session.ObserveThrowOpportunity(World(), next with
                {
                    GameTick = tick, Rogue = next.Rogue! with { Energy = energy }
                }, style, true, true, tick);
            return End();
        }
        var recovered = Recover(38, 40, 42);
        Check(recovered.ThrowGap is { Frames: 3, Energy: 42 } &&
            recovered.Actions.Single(a => a.Choice.Stage == "pursuit").Choice.Context.EndsWith(".e1"),
            "natural energy gain preserves gap geometry and uses the current energy bucket");
        Check(Recover(10, 15, 20, 1800, 2300).ThrowGap is { Energy: 20 } &&
            Recover(10, 15, 21, 1800, 2300).ThrowGap is null,
            "ten points of recovery is the absolute observation limit");
        Check(Recover(10, 12, 11).ThrowGap is null && Recover(10, 15, 15).ThrowGap is null &&
            Recover(10, 12, 16).ThrowGap is null && Recover(104, 105, 106).ThrowGap is null &&
            Recover(10, 11, 12, 2200, 2330).ThrowGap is null &&
            Recover(10, 11, 12, 1920, 2620).ThrowGap is null,
            "spending, sudden or excessive recovery, over-cap and stale observations restart gap tracking");
        await GapInputAsync(next with { GameTick = 1800 }, rules);
    }

    private static async Task GapInputAsync(SkillCombatFrame frame, AccountSkillSettings rules)
    {
        var keyboard = new HuntTests.RecordingInput();
        var reader = new GapReader(frame, rules);
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, keyboard);
        var prior = await provider.ReadAsync(default);
        var style = new CombatPreferences(true)
        {
            Advice = new(prior.Session, prior.Target, prior.Rogue!, 2764) { GapThrow = true, Tick = 1650 }
        };
        async Task<bool> Press(CombatPreferences proposal) =>
            await provider.TryCastAsync(prior, 2764, default, opening: true, style: proposal) is not null;
        Check(!await Press(style with { Advice = style.Advice! with { GapThrow = false } }), "full-health throw requires distinct advice");
        foreach (var invalid in new[]
        {
            frame with { TargetDistance = 7 }, frame with { GameTick = 3000 },
            frame with { Rogue = frame.Rogue! with { Energy = frame.Rogue!.Energy + 1 } },
            frame with { Rogue = frame.Rogue! with { Health = 130 } },
            frame with { PlayerHealth = new(10, 100) }, frame with { OpeningSkills = null },
            frame with { RangedReadiness = frame.RangedReadiness.SetItem(1757, new(SkillReadiness.Ready, 2)) },
            frame with { GlobalCooldown = true }, frame with { BlockedByClaim = true }
        })
        {
            reader.Frame = invalid;
            Check(!await Press(style), "gap input requires unchanged state and current readiness");
        }
        reader.Frame = frame;
        reader.RogueSkills = rules with { OpeningEnabled = false };
        Check(!await Press(style), "gap throw requires current configuration");
        reader.RogueSkills = rules;
        Check(await Press(style) && keyboard.Keys.SequenceEqual(["D4"]), "only the verified gap throw may send input");
    }

    private sealed class GapReader(SkillCombatFrame initial, AccountSkillSettings settings) : IWowSkillObservationSource, IWowPositionObservationSource
    {
        public SkillObservation<Wow.Core.Paths.RoutePosition> ObservePosition(SkillGameSession session, CancellationToken token) =>
            new(new(session.Map, default, DateTimeOffset.UtcNow), true);
        public AccountSkillSettings? RogueSkills { get; set; } = settings;
        internal SkillCombatFrame Frame = initial;
        public SkillGameSession? GetSession() => Frame.Session;
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession scope, CancellationToken token) =>
            throw new InvalidOperationException("unexpected catalog read");
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession scope, CancellationToken token) =>
            new(Frame, true);
    }
}

internal static partial class HuntTests
{
    internal static SkillGameSession ThrowScope => Scope;

    private sealed partial class Fake
    {
        public bool? LastCastAcknowledged { get; set; }
        public long LastWorldVersion { get; set; }
    }

    internal enum ThrowTurn { Clear, Attacker, Missing, Contact, PetContact, Claimed, Elite }

    internal static async Task LearnedCombatThrowAsync(byte[] snapshot, AccountSkillSettings skills,
        SkillCombatFrame sample, ICombatSink sink, ThrowTurn turn, bool gap = false)
    {
        var monster = FreeMonster("测试", 13, 2);
        var game = FreeGame(monster);
        game.LastCastAcknowledged = true;
        game.World = game.World with { PlayerLevel = 13, PlayerHealth = sample.PlayerHealth };
        var clock = new Clock();
        var learning = new CombatLearningSession(4, sink, NoOpAppLogger.Instance, CombatLearningMode.Adaptive, clock, owner: Scope);
        learning.Attach("test", 12, snapshot, false);
        var actions = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
        actions.Behavior.TryApply((BehaviorSocket.CombatOpener, 100));
        var settings = Settings with { HunterEnabled = false, Mode = HuntMode.Free, EnableLoot = false, Skills = skills };
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock,
            new FakeHuntNavigation { ClearShot = true }, actions: actions, learning: learning);
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(monster.Id, sample.Rogue!.Health, true, false, monster.Position, 13) };
        game.Combat = sample with { Session = Scope, Target = monster.Id, Rogue = sample.Rogue! with { Points = 0 },
            OpeningSkills = sample.OpeningSkills!.SetItem(2764, new(null, SkillReadiness.OutsideSkillRange)) };
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([1757u]), "start in melee");
        clock.Advance(100);
        game.Combat = game.Combat with { GameTick = 1100, Rogue = game.Combat.Rogue! with { Points = 1, Energy = 10 } };
        await bot.TickAsync(default);
        clock.Advance(300);
        game.LastWorldVersion = 1400;
        game.World = game.World with { Target = game.World.Target with { Position = new(gap ? 9 : 4,0,0) } };
        game.Combat = game.Combat with { GameTick = 1400, TargetDistance = gap ? 9 : 4,
            OpeningSkills = gap ? sample.OpeningSkills : game.Combat.OpeningSkills };
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            if (gap)
            {
                foreach (uint tick in new uint[] { 1420,1500,1630 })
                {
                    game.LastWorldVersion = tick;
                    game.Combat = game.Combat with
                    {
                        GameTick = tick, Rogue = game.Combat.Rogue! with { Energy = game.Combat.Rogue!.Energy + 1 }
                    };
                    Check(await keepMoving(game.World, token), "keep moving until a sustained gap exists");
                }
            }
            else game.World = game.World with { Target = game.World.Target with { Position = new(7,0,0) } };
            clock.Advance(500);
            game.LastWorldVersion = 1900;
            game.Combat = game.Combat with
            {
                GameTick = 1900, OpeningSkills = sample.OpeningSkills, TargetDistance = gap ? 9 : 7,
                Rogue = gap ? game.Combat.Rogue! with { Energy = 15 } : game.Combat.Rogue
            };
            Check(!await keepMoving(game.World, token), "stop movement for finishing throw");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([1757u]), "do not fire a finisher while walking");
        var turned = false;
        if (turn != ThrowTurn.Clear)
            game.OnFace = () =>
            {
                turned = true;
                var pet = Guid.NewGuid();
                if (turn == ThrowTurn.PetContact) game.World = game.World with { LocalPets = [new(pet, Guid.Empty)] };
                game.Monsters = turn switch
                {
                    ThrowTurn.Missing => new(Scope, []),
                    ThrowTurn.Contact or ThrowTurn.PetContact => new(Scope, [monster])
                    {
                        Contacts = [new(Guid.NewGuid(), new(4, 0, 0), turn == ThrowTurn.Contact ? Scope.Player : pet)]
                    },
                    ThrowTurn.Claimed => new(Scope, [monster with { Tapped = true }]),
                    ThrowTurn.Elite => new(Scope, [monster with { Rank = MonsterRank.Elite }]),
                    _ => new(Scope, [monster, FreeMonster("增援", 13, 2) with { Target = Scope.Player }])
                };
            };
        game.Combat = game.Combat with { GameTick = 2000 };
        game.LastWorldVersion = 2000;
        await bot.TickAsync(default);
        if (turn != ThrowTurn.Clear)
        {
            Check(turned && game.Spells.SequenceEqual([1757u]), $"cancel stale finisher after turn {turn}, gap={gap}");
            return;
        }
        clock.Advance(200);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([1757u,2764u]), "finisher fires exactly once after stopping");
        if (gap)
        {
            game.Combat = game.Combat with { GameTick = 2300, GlobalCooldown = true,
                Cooldowns = [new(2764,0,0,0,0,0,133,2300,1500)] };
            await bot.TickAsync(default);
            clock.Advance(400);
            learning.Kill(Scope, monster.Id);
            learning.StopCycle();
        }
    }

    internal static async Task CompareRogueOpeningAsync(byte[] snapshot, AccountSkillSettings skills,
        SkillCombatFrame sample, ICombatSink sink)
    {
        foreach (var mode in new[] { CombatLearningMode.Shadow, CombatLearningMode.Adaptive })
        {
            var monster = FreeMonster("测试", 13, 14);
            var game = FreeGame(monster);
            game.World = game.World with { PlayerLevel = 13, PlayerHealth = sample.PlayerHealth };
            var clock = new Clock();
            var learning = new CombatLearningSession(4, sink, NoOpAppLogger.Instance, mode, clock, owner: Scope);
            learning.Attach("test", 12, snapshot, false);
            var actions = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
            actions.Behavior.TryApply((BehaviorSocket.CombatOpener, 100));
            var settings = Settings with { HunterEnabled = false, Mode = HuntMode.Free, EnableLoot = false, Skills = skills };
            var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock,
                new FakeHuntNavigation { ClearShot = true }, actions: actions, learning: learning);
            await bot.TickAsync(default);
            game.World = game.World with { Target = new(monster.Id, 32, true, false, monster.Position, 13) };
            game.Combat = sample with { Session = Scope, Target = monster.Id };
            await bot.TickAsync(default);
            await bot.TickAsync(default);
            var changed = mode == CombatLearningMode.Adaptive;
            Check(changed ? game.Spells.Count == 0 && game.Moves.Count > 0 : game.Spells.SequenceEqual([2764u]),
                $"opening comparison through hunt controller {mode} casts={string.Join(',', game.Spells)} moves={game.Moves.Count}");
        }
    }
}
