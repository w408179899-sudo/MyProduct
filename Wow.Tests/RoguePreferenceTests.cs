using System.Collections.Immutable;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class RoguePreferenceTests
{
    private static readonly ConfiguredSkill Finish = new(6760, "刺骨");
    private static readonly ConfiguredSkill Build = new(1757, "邪恶攻击");
    private static readonly ConfiguredSkill Slice = new(5171, "切割");
    private static readonly CombatPreferences Eager = new(true, Resource: 100, Finisher: 100, Sustain: 100, Duration: 0);
    private static readonly AccountSkillSettings Plan = new()
    {
        Enabled = true, Rogue = new() { Enabled = true }, Priority = [Finish, Build]
    };

    private static SkillCombatFrame Sample(int points, long health, int energy) =>
        new(new(123, 456, 789, Guid.NewGuid()), Guid.NewGuid(), true, 100, 0, 0, 0, 0, 0, 0, false, [],
            ImmutableDictionary<uint, string?>.Empty.Add(1757, "D2").Add(6760, "D3").Add(5171, "D5"))
        { Rogue = new(energy, 105, points, health, 220, false) };

    internal static void Decisions()
    {
        var shortFight = Sample(2, 21, 39);
        var affordable = Sample(3, 22, 46);
        Check(RoguePlanner.Choose(shortFight, Plan.Priority, Plan.Rogue).SpellId == 0, "default pools energy");
        Check(RoguePlanner.Choose(affordable, Plan.Priority, Plan.Rogue).SpellId == Build.SpellId, "default builds");
        Check(Choose(shortFight).SpellId == Finish.SpellId, "spend 35 instead of waiting for 45");
        Check(Choose(affordable).SpellId == Finish.SpellId, "one point short in a short fight");
        Check(Choose(Sample(3, 25, 46)).SpellId == Build.SpellId, "outside estimated finish window");
        var otherRank = Sample(2, 19, 46);
        Check(Choose(otherRank with { Keys = otherRank.Keys.Add(2098, "D4") },
            priority: [new(2098, "刺骨"), Build]).SpellId == Build.SpellId,
            "other ranks retain the generic estimate");
        // Both attacks affordable, 32 / 239 HP, from the second field round.
        var reserve = Sample(2, 32, 96) with { Rogue = new(96, 105, 2, 32, 239, false) };
        Check(Choose(reserve) is { SpellId: 6760, Preference: "energy_reserve" }, "two points with energy in reserve");
        var observed = new CombatPreferences(true, Resource: 39, Finisher: 30, Duration: 48);
        Check(RoguePlanner.Choose(reserve, Plan.Priority, Plan.Rogue, observed).Preference == "energy_reserve",
            "32 health with the observed profile and both costs covered");
        var ordinary = reserve with { Rogue = reserve.Rogue! with { Energy = 47, Health = 42 } };
        Check(Choose(ordinary) is { SpellId: 6760, Preference: "rank_finish" }, "two ready ranks in the observed window");
        Check(RoguePlanner.Choose(ordinary, Plan.Priority, Plan.Rogue, observed).SpellId == 1757,
            "lower preference without reserve still builds");
        Check(Choose(ordinary with { RangedReadiness = ordinary.RangedReadiness.Add(6760, new(SkillReadiness.Cooldown, 2)) })
            .SpellId == 1757, "finisher on cooldown must not displace the builder");
        Check(Choose(ordinary with { RangedReadiness = ordinary.RangedReadiness.Add(1757, new(SkillReadiness.Cooldown, 2)) })
            .SpellId == 0, "only compare two ready attacks");
        Check(Choose(ordinary with { Keys = ordinary.Keys.Add(14251, "D5") },
            priority: [Finish, new(14251, "还击"), Build]).SpellId == 14251, "preserve earlier alternative");
        Check(Choose(ordinary, priority: [Finish, new(1752, "邪恶攻击")]).SpellId == 0,
            "no ready builder to compare");
        Check(Choose(ordinary with { Keys = ordinary.Keys.Add(1752, "D6") },
            priority: [Finish, new(1752, "邪恶攻击")]).SpellId == 1752, "limit the paired choice to observed ranks");
        Check(Choose(reserve with { Keys = reserve.Keys.Add(1752, "D6") },
            priority: [Finish, new(1752, "邪恶攻击")]).SpellId == 1752, "extra energy does not change rank coverage");
        Check(Choose(ordinary with { Rogue = ordinary.Rogue! with { Energy = 44 } }).SpellId == 0, "builder not yet ready");
        Check(Choose(ordinary with { Rogue = ordinary.Rogue! with { Energy = 79 } }).Preference == "rank_finish",
            "do not report energy in reserve below the combined cost");
        Check(Choose(ordinary with { Rogue = ordinary.Rogue! with { Energy = 80 } }).Preference == "energy_reserve",
            "combined cost covered");
        Check(Choose(reserve with { Rogue = reserve.Rogue! with { MaximumHealth = 150 } }).SpellId == 1757, "relative health bound");
        Check(Choose(reserve with { Rogue = reserve.Rogue! with { Health = 49, MaximumHealth = 400 } }).SpellId == 1757,
            "outside observed two-point window");
        Check(Choose(reserve, priority: [Build, Finish]).SpellId == 1757, "respect builder first");
        Check(Choose(reserve, Plan.Rogue with { DamagePerPoint = 0 }).SpellId == 1757, "respect disabled estimate");
        Check(Choose(reserve with { Keys = reserve.Keys.Remove(1757) }).SpellId == 0, "no available follow-up");
        Check(Choose(reserve with { Keys = reserve.Keys.Add(2098, "D4") },
            priority: [new(2098, "刺骨"), Build]).SpellId == 1757, "do not extrapolate between ranks");
        Check(Choose(Sample(1, 7, 46)).SpellId == Build.SpellId, "do not spend a single point speculatively");
        Check(Choose(Sample(2, 21, 34)).SpellId == 0, "insufficient energy");
        Check(Choose(Sample(3, 18, 34)).SpellId == 0, "reserve lethal finisher");
        Check(Choose(Sample(3, 18, 35)).Reason == "execute", "preserve lethal finisher");
        Check(Choose(affordable, Plan.Rogue with { DamagePerPoint = 0 }).SpellId == Build.SpellId, "early execution disabled");
        // Dog, 11:25:36. The next builder was submitted about one second later.
        var idle = Sample(3, 36, 35) with { Rogue = new(35, 105, 3, 36, 298, false) };
        Check(RoguePlanner.Choose(idle, Plan.Priority, Plan.Rogue).SpellId == 0, "original wait");
        Check(Choose(idle) is { SpellId: 6760, Preference: "energy_gap" }, "idle energy window");
        Check(Choose(idle, priority: [Finish, new(14251, "还击"), Build]) is { SpellId: 6760 },
            "unbound alternative must not block finisher");
        Check(Choose(idle with { Keys = idle.Keys.Add(14251, "D5") }, priority: [Finish, new(14251, "还击"), Build]).SpellId == 14251,
            "never replace a ready alternative in the idle window");
        Check(Choose(idle with { Keys = idle.Keys.Remove(6760) }).SpellId == 0, "finisher unavailable");
        Check(Choose(idle with { RangedReadiness = idle.RangedReadiness.Add(6760, new(SkillReadiness.Cooldown, 2)) }).SpellId == 0,
            "finisher on cooldown");
        Check(Choose(idle, Plan.Rogue with { DamagePerPoint = 0 }).SpellId == 0, "disabled damage estimate");
        Check(Choose(idle with { Rogue = idle.Rogue! with { MaximumHealth = 180 } }).SpellId == 0, "too much health left");
        Check(Choose(idle with { Rogue = idle.Rogue! with { Energy = 45 } }).SpellId == 1757, "builder ready");
        Check(Choose(idle with { Rogue = idle.Rogue! with { Health = 37 } }).SpellId == 0, "energy gap health cap");
        Check(Choose(affordable, Plan.Rogue with { FinisherCost = 46 }).SpellId == Build.SpellId, "no energy advantage");
        Check(Choose(affordable, priority: [Build, Finish]).SpellId == Build.SpellId, "explicit order");
        Check(Choose(affordable, priority: [Build]).SpellId == Build.SpellId, "explicit subset");
        Check(Choose(affordable with { BlockedByClaim = true }).SpellId == 0, "claim");
        Check(Choose(affordable with { GlobalCooldown = true }).SpellId == 0, "global cooldown");
        Check(Choose(affordable with { Keys = affordable.Keys.Remove(Finish.SpellId) }).SpellId == Build.SpellId, "binding");
        Check(Choose(affordable with { RangedReadiness = affordable.RangedReadiness.Add(Finish.SpellId,
            new(SkillReadiness.Cooldown, 1)) }).SpellId == Build.SpellId, "cooldown");
        Check(Choose(Sample(3, 149, 46), priority: [Slice, Finish, Build]).SpellId == Build.SpellId, "slice minimum");
        Check(Choose(Sample(3, 180, 46), priority: [Slice, Finish, Build]).SpellId == Slice.SpellId, "long fight");
        var brief = Eager with { Sustain = 0 };
        var borderline = Sample(3, 164, 46);
        ConfiguredSkill[] withBuff = [Slice, Finish, Build];
        Check(RoguePlanner.Choose(borderline, withBuff, Plan.Rogue, brief).Preference == "direct_damage",
            "brief encounter favors available damage");
        Check(RoguePlanner.Choose(borderline, withBuff, Plan.Rogue, Eager).SpellId == Slice.SpellId,
            "same state with higher sustain");
        Check(RoguePlanner.Choose(Sample(3, 150, 25), withBuff, Plan.Rogue, brief).SpellId == Slice.SpellId,
            "only affordable action is never suppressed");
        Check(RoguePlanner.Choose(Sample(3, 180, 46), withBuff, Plan.Rogue, brief).SpellId == Slice.SpellId,
            "even the lowest sustain cannot move the threshold above 120%");
        Check(RoguePlanner.Choose(Sample(3, long.MaxValue, 46), withBuff, Plan.Rogue, brief).SpellId == Slice.SpellId,
            "long health range must not overflow");
        Check(RoguePlanner.Choose(affordable, Plan.Priority, Plan.Rogue, Eager with { Finisher = 0 }).SpellId == Build.SpellId,
            "zero early finish preference");
        for (var value = 0; value <= 100; value++)
        {
            var style = new CombatPreferences(true, Resource: value, Finisher: value, Sustain: value, Duration: 100 - value);
            foreach (var points in Enumerable.Range(0, 6))
            foreach (var energy in new[] { 24, 25, 34, 35, 44, 45, 79, 80, 105 })
            foreach (var health in new[] { 1, 12, 13, 18, 19, 24, 25, 42, 44, 45, 48, 49, 150, 165, 180 })
            {
                var frame = borderline with { Rogue = new(energy, 105, points, health, 220, false) };
                var baseline = RoguePlanner.Choose(frame, withBuff, Plan.Rogue);
                var actual = RoguePlanner.Choose(frame, withBuff, Plan.Rogue, style);
                Check(baseline.SpellId == 0 || actual.SpellId != 0, "preferences must not introduce an idle tick");
                Check(baseline.Reason != "execute" || actual == baseline, "execute changed");
                if (actual.Preference == "early_finish")
                    Check(actual.SpellId == Finish.SpellId && points is 2 or 3 && energy >= 35 &&
                        health > 6 * points && health <= 24, "discretionary finish outside bounds");
                if (actual.Preference is "rank_finish" or "energy_reserve")
                    Check(actual.SpellId == Finish.SpellId && baseline.SpellId == Build.SpellId && points == 2 &&
                        health <= 44 && energy >= 45 && (energy >= 80) == (actual.Preference == "energy_reserve"),
                        "observed rank window outside bounds");
            }
        }

        static RogueDecision Choose(SkillCombatFrame frame, RogueSettings? rules = null, ConfiguredSkill[]? priority = null) =>
            RoguePlanner.Choose(frame, priority ?? Plan.Priority, rules ?? Plan.Rogue, Eager);
    }

    internal static async Task HotbarAsync()
    {
        await UtilityTrialAsync();
        var plan = Plan with { Priority=[new(1766,"脚踢"), new(1776,"凿击"), Finish, Build] };
        var sample = Sample(1,180,55);
        var before = sample with { Keys=sample.Keys.Add(1776,"D4").Add(1766,"D6"),
            TargetDistance=2, PlayerHealth=new(99,100), Rogue=sample.Rogue! with { TargetCast=123 } };
        var reader = new Reader(before, plan);
        var keyboard = new HuntTests.RecordingInput();
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger, keyboard);
        var rotation = new SkillRotation(plan, new DmaHuntSession(provider, keyboard, keyboard), logger, huntOpening:true);
        var published = await provider.ReadAsync(default);
        Check(RoguePlanner.Choose(published, plan.Priority, plan.Rogue).SpellId == 1766, "kick while casting");
        reader.Frame = before with { GameTick=101, Rogue=sample.Rogue! with { TargetCast=null } };
        await rotation.TickAsync(published,default);
        Check(keyboard.Keys.Count == 0 && (await provider.ReadAsync(default)).Rogue?.TargetCast == 123,
            "retain prior target cast for display but never authorize kick on a partial recheck");
        reader.Frame = before with { GameTick=101, Rogue=sample.Rogue };
        await rotation.TickAsync(published,default);
        Check(keyboard.Keys.Count == 0, "cast ended before input");
        async Task Tick(SkillCombatFrame f)
        {
            reader.Frame = f;
            await rotation.TickAsync(await provider.ReadAsync(default),default);
        }
        var ready = reader.Frame with { GameTick=102 };
        await Tick(ready);
        Check(keyboard.Keys.SequenceEqual(["D4"]), "gouge dispatched");
        var held = ready with { GameTick=200, Rogue=sample.Rogue! with { Points=2, Energy=10 } };
        await Tick(held);
        var recovered = held with { GameTick=2200, Rogue=held.Rogue! with { Energy=75 } };
        await Tick(recovered);
        Check(keyboard.Keys.Count == 1, "no damage during control");
        await Tick(recovered with { GameTick=2400, Rogue=recovered.Rogue! with { Health=160 } });
        Check(keyboard.Keys.SequenceEqual(["D4","D2"]), "damage ends control");
        rotation.Reset();
        await Tick(ready);
        await Tick(held);
        await Tick(recovered with { GameTick=4200 });
        Check(keyboard.Keys.SequenceEqual(["D4","D2","D4","D2"]), "bounded control wait");
        rotation.Reset();
        await Tick(ready);
        await Tick(held);
        await Tick(recovered with { Target=Guid.NewGuid() });
        Check(keyboard.Keys.Count==6 && keyboard.Keys.Last()=="D2","control scoped to the target");
        rotation.Reset();
        await Tick(ready);
        await Tick(ready with {GameTick=2000});
        Check(!rotation.HasPendingAction, "missed gouge must not stall on cooldown");
        await Tick(ready with {GameTick=2100});
        Check(keyboard.Keys.Count==8 && keyboard.Keys.Last()=="D2","missed control must not repeat indefinitely");
    }

    internal static async Task RecheckAsync()
    {
        var before = Sample(2, 21, 39) with { Rogue = new(39, 105, 2, 21, 100, false) };
        var reader = new Reader(before);
        var keyboard = new HuntTests.RecordingInput();
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger, keyboard);
        var session = new DmaHuntSession(provider, keyboard, keyboard);
        var rotation = new SkillRotation(Plan, session, logger, huntOpening: true) { CombatStyle = Eager };
        var published = await provider.ReadAsync(default);
        // Recovering enough energy for the builder removes the two-point extension.
        reader.Frame = before with { GameTick = 101, Rogue = before.Rogue! with { Energy = 47 } };
        await rotation.TickAsync(published, default);
        Check(keyboard.Keys.Count == 0 && !rotation.HasPendingAction &&
              logger.Entries.Any(e => e.EventName == "skill.rogue.recheck"), "changed plan must block dispatch");
        reader.Frame = before with { GameTick = 102, Rogue = before.Rogue! with { Health = 20 } };
        await rotation.TickAsync(published, default);
        Check(keyboard.Keys.SequenceEqual(["D3"]) && rotation.HasPendingAction, "same preference during provider recheck");
        await rotation.TickAsync(await provider.ReadAsync(default), default);
        Check(keyboard.Keys.Count == 1 && rotation.HasPendingAction, "do not replay pending cast");
        reader.Frame = before with { GameTick = 103, Rogue = before.Rogue! with { Points = 0, Energy = 4 } };
        await rotation.TickAsync(await provider.ReadAsync(default), default);
        Check(!rotation.HasPendingAction && keyboard.Keys.Count == 1, "confirm with later combo point change");
        Check(reader.Reads == 5, "one existing input publication per attempt");
        var evidence = logger.Entries.Where(e => e.EventName == "skill.rogue.decision" &&
            Equals(e.Fields.GetValueOrDefault("preference"), "early_finish")).Select(e => e.Fields["reason"]).ToList();
        Check(evidence.Contains("submitted") && evidence.Contains("confirmed"), "preference lost in action evidence");
        var path = Path.Combine(AppContext.BaseDirectory, "combat-logs", Guid.NewGuid().ToString("N"));
        using (var file = new FileAppLogger(path))
        {
            foreach (var entry in logger.Entries.Where(e => e.EventName == "skill.rogue.decision"))
                file.Info(entry.EventName, entry.Fields);
        }
        var decoded = File.ReadLines(Path.Combine(path, "latest.log")).Select(FileLogCodec.Parse)
            .Where(e => e.Fields.GetValueOrDefault("preference")?.ToString() == "early_finish").ToList();
        Check(decoded.Any(e => e.Fields["reason"]?.ToString() == "submitted") &&
            decoded.Any(e => e.Fields["reason"]?.ToString() == "confirmed") &&
            decoded.All(e => e.Fields["maxHealth"]?.ToString() == "100" && e.Fields["targetId"]?.ToString() == before.Target.ToString()),
            "R1 combat outcome must stay associated with the correct target");
        await RecheckRankAsync();
    }

    private static async Task RecheckRankAsync()
    {
        foreach (var scenario in new[] { "rank_finish", "energy_reserve", "execute", "lost_builder" })
        {
            var frame = Sample(2, 42, 79);
            var reader = new Reader(frame);
            var keyboard = new HuntTests.RecordingInput();
            var logger = new InMemoryAppLogger();
            using var provider = new WowSkillSnapshotProvider(reader, logger, keyboard);
            var session = new DmaHuntSession(provider, keyboard, keyboard);
            var rotation = new SkillRotation(Plan, session, logger, huntOpening: true) { CombatStyle = Eager };
            var initial = await provider.ReadAsync(default);
            var next = frame with { GameTick = 101 };
            reader.Frame = scenario switch
            {
                "energy_reserve" => next with { Rogue = next.Rogue! with { Energy = 80 } },
                "execute" => next with { Rogue = next.Rogue! with { Health = 12 } },
                "lost_builder" => next with { Keys = next.Keys.Remove(1757) },
                _ => next
            };
            await rotation.TickAsync(initial, default);
            Check(reader.Reads == 2, "no additional read for rank attribution");
            if (scenario == "lost_builder")
            {
                Check(keyboard.Keys.Count == 0 && !rotation.HasPendingAction, "lost builder must block the rank comparison");
                continue;
            }
            reader.Frame = next with { GameTick = 102, Rogue = reader.Frame.Rogue! with { Points = 0, Energy = 44 } };
            await rotation.TickAsync(await provider.ReadAsync(default), default);
            Check(keyboard.Keys.SequenceEqual(["D3"]) && !rotation.HasPendingAction && reader.Reads == 3,
                "rank comparison requires a single confirmed dispatch");
            foreach (var reason in new[] { "submitted", "confirmed" })
            {
                var row = logger.Entries.Single(e => e.EventName == "skill.rogue.decision" && Equals(e.Fields["reason"], reason));
                Check(Equals(row.Fields.GetValueOrDefault("preference"), scenario == "execute" ? null : scenario),
                    "report the preference at input time");
            }
        }
    }

    internal static void SameClassReplay()
    {
        // Two-point boundary in the observed range. Hold both keys ready throughout
        // the simulation so the only variable is the preference of each actor.
        var frame = Sample(2, 24, 48);
        var style = new CombatPreferences(true);
        var normal = RoguePlanner.Choose(frame, Plan.Priority, Plan.Rogue);
        Check(normal.SpellId == Build.SpellId, "baseline builder");
        var perActor = new List<int>();
        for (var i = 1; i <= 128; i++)
        {
            var player = new Guid(i, 0, 0, new byte[8]);
            var finishes = 0;
            for (var j = 1; j <= 64; j++)
            {
                var target = new Guid(0, 1, (short)j, new byte[8]);
                var sample = frame with { Target = target, Session = frame.Session with { Player = player } };
                var decision = RoguePlanner.Choose(sample, Plan.Priority, Plan.Rogue, style.ForEncounter(player, target));
                Check(decision.SpellId == Build.SpellId || decision.SpellId == Finish.SpellId,
                    "replay introduced idle time or unknown skill");
                if (decision.SpellId == Finish.SpellId) finishes++;
            }
            perActor.Add(finishes);
        }
        var mixed = perActor.Count(n => n is > 0 and < 64);
        Console.WriteLine($"actors=128 targets=64 mixed={mixed} finishes={perActor.Sum()} min={perActor.Min()} max={perActor.Max()}");
        Check(mixed > 0 && perActor.Max() - perActor.Min() >= 32, "missing within-actor or between-actor diversity");
    }

    private sealed class Reader(SkillCombatFrame before, AccountSkillSettings? settings = null) : IWowSkillObservationSource, IWowPositionObservationSource
    {
        public SkillObservation<Wow.Core.Paths.RoutePosition> ObservePosition(SkillGameSession session, CancellationToken token) =>
            new(new(session.Map, default, DateTimeOffset.UtcNow), true);
        public AccountSkillSettings RogueSkills => settings ?? Plan;
        internal SkillCombatFrame Frame = before;
        internal int Reads;
        public SkillGameSession? GetSession() => Frame.Session;
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession scope, CancellationToken token) =>
            throw new InvalidOperationException("catalog read");
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession scope, CancellationToken token)
        {
            Reads++;
            return new(Frame, Frame.Rogue is not { TargetCast: null });
        }
    }

    private static void Check(bool passed, string reason)
    {
        if (!passed) throw new InvalidOperationException(reason);
    }
}
