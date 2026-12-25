using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class RoguePreferenceTests
{
    internal static async Task ExhaustedRogueFeedbackAsync()
    {
        var frame = Sample(2, 36, 55);
        var style = new CombatPreferences(true, Finisher: 32);
        var clock = new BattleTime();
        var sink = new Battles();
        var logger = new InMemoryAppLogger();
        var world = new HuntWorld(frame.Session, new(0, new(0,0,0), DateTimeOffset.UtcNow), HuntLife.Alive,
            new(frame.Target, 36, true, false, new(2,0,0), Level: 12), null, 13);
        var model = new RogueLearningModel();
        var state = new RogueObservation(36, 220, 55, 2, 1757, 6760);
        for (int i = 0; i < 12; ++i)
        {
            model.Observe(state, 1757, 1800);
            model.Observe(state, 6760, 250);
        }
        var session = new CombatLearningSession(4, sink, logger, CombatLearningMode.Adaptive, clock, model);
        session.Begin(world, new(frame.Target, 123, "test", Level: 12), false);
        var reader = new Reader(frame);
        var keyboard = new HuntTests.RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, logger, keyboard);
        var rotation = new SkillRotation(Plan, new DmaHuntSession(provider, keyboard, keyboard),
            logger, clock, huntOpening: true) { CombatStyle = style, Learning = session };
        async Task Tick(uint tick)
        {
            clock.Now = tick;
            reader.Frame = frame with { GameTick = tick };
            await rotation.TickAsync(await provider.ReadAsync(default), default);
        }
        for (uint i = 0; i < 3; i++)
        {
            var start = i * 2000 + 100;
            await Tick(start);
            await Tick(start + 100);
            await Tick(start + 1899);
            Check(rotation.HasPendingAction, "require 1800ms of unchanged, usable frames");
            await Tick(start + 1900);
            Check(!rotation.HasPendingAction, "even the last no-effect attempt must settle");
            await Tick(start + 1900);
            Check(keyboard.Keys.Count == i + 1, "a held publication cannot submit a retry");
        }
        await Tick(6250);
        await Tick(12000);
        Check(keyboard.Keys.SequenceEqual(["D3", "D2", "D2"]) && !rotation.HasPendingAction,
            "a failed override yields to the configured rule, then respects the retry limit");
        session.Kill(frame.Session, frame.Target);
        session.StopCycle();
        var record = sink.Records.Single();
        Check(record.Steps.Length == 3 && record.Steps.All(s => s.Feedback == "no_effect") &&
            record.Steps.Count(s => s.Intervened) == 1 && model.Samples == 24,
            "later death cannot relabel a miss as a successful or timing-only observation");
        Check(logger.Entries.Any(e => e.EventName == "skill.rogue.decision" &&
            Equals(e.Fields["reason"], "no_effect_limit")), "diagnose exhausted retries");
    }
}
