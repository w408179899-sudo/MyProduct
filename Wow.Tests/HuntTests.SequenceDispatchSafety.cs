using System.Collections.Immutable;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private sealed class SequenceSink : ICombatSink
    {
        public CombatRecord? Last;
        public void Enqueue(CombatRecord record) => Last = record;
    }

    internal static async Task SequenceDispatchSafetyAsync()
    {
        var monster = FreeMonster("测试", 13, 2);
        var attacker = FreeMonster("增援", 13, 3) with { Target = Scope.Player };
        var skills = new AccountSkillSettings
        {
            Enabled = true, Rogue = new() { Enabled = true }, Priority = [new(6760, "刺骨"), new(1757, "邪恶攻击")]
        };
        async Task<(BattleTimeline Timeline, List<uint> Spells, int Reads)> Fight(byte[]? state, bool defending,
            string change, CombatLearningMode mode = CombatLearningMode.Adaptive)
        {
            var clock = new Clock();
            var log = new InMemoryAppLogger();
            var sink = new SequenceSink();
            var game = FreeGame(monster);
            game.LastCastAcknowledged = true;
            game.World = game.World with { PlayerLevel = 13, PlayerHealth = new(100, 100) };
            var learning = new CombatLearningSession(4, sink, log, mode, clock, owner: Scope);
            var observed=new List<HuntSkill>();
            learning.SkillObserved=(_,_,step)=>observed.Add(step);
            learning.Attach("test", 0, state, false);
            learning.Configure(skills, null, 13);
            var actions = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
            actions.Behavior.TryApply((BehaviorSocket.CombatFinisher, 100));
            var settings = Settings with { HunterEnabled = false, Mode = HuntMode.Free, EnableLoot = false, Skills = skills };
            var bot = new HuntController(settings, game, log, [], [], clock,
                new FakeHuntNavigation { ClearShot = true }, actions: actions, learning: learning);
            await bot.TickAsync(default);
            game.World = game.World with { Target = new(monster.Id, 210, true, false, monster.Position, 13) };
            game.Combat = new SkillCombatFrame(Scope, monster.Id, true, 100, 0, 0, 0, 0, 0, 0, false, [],
                ImmutableDictionary<uint, string?>.Empty.Add(1757, "D2").Add(6760, "D3"))
            {
                PlayerHealth = new(100, 100), TargetDistance = 2, Rogue = new(100, 105, 0, 210, 287, false),
                RangedReadiness = skills.Priority.ToImmutableDictionary(s => s.SpellId,
                    _ => new RangedSkillStatus(SkillReadiness.Ready, 2))
            };
            await bot.TickAsync(default);
            Check(game.Spells.SequenceEqual([1757u]), "first builder");
            clock.Advance(150);
            game.World = game.World with { Target = game.World.Target with { Health = 155, Defending = defending } };
            game.Combat = game.Combat with { GameTick = 250, Rogue = new(60, 105, 1, 155, 287, false) };
            await bot.TickAsync(default);
            clock.Advance(1000);
            game.Combat = game.Combat with { GameTick = 1250 };

            // The published world stays safe through selection. Only the pre-input read sees the change.
            bool Proposed() => log.Entries.Any(e => e.EventName == "combat.learning.sequence");
            var reads = 0;
            game.WorldRead = _ => Task.FromResult(Proposed() && change == "low"
                ? game.World with { PlayerHealth = new(40, 100) } : game.World);
            game.CurrentMonsterRead = _ =>
            {
                if (!Proposed()) return Task.FromResult<HuntMonsters?>(game.Monsters);
                reads++;
                return Task.FromResult<HuntMonsters?>(change switch
                {
                    "attacker" => new(Scope, [monster, attacker]),
                    "unresolved" => new(Scope, [monster])
                        { Contacts = [new(attacker.Id, attacker.Position!.Value, Scope.Player)] },
                    "missing" => null,
                    "lost" => new(Scope, []),
                    "stale" => new(Scope with { Player = Guid.NewGuid() }, [monster]),
                    "elite" => new(Scope, [monster with { Rank = MonsterRank.Elite }]),
                    "claimed" => new(Scope, [monster with { Tapped = true }]),
                    "nearby" => new(Scope, [monster, attacker with { Target = Guid.Empty, Aggressive = true }]),
                    _ => new(Scope, [defending ? monster with { Target = Scope.Player } : monster])
                });
            };
            await bot.TickAsync(default);
            var released = game.Spells.ToList();
            if (change == "attacker" && released.Count == 1)
            {
                game.WorldRead = null;
                game.CurrentMonsterRead = null;
                clock.Advance(150);
                game.Combat = game.Combat with { GameTick = 1400 };
                await bot.TickAsync(default);
                Check(game.Spells.SequenceEqual([1757u, 1757u]), "resume normal combat after cancelling the trial");
            }
            clock.Advance(500);
            learning.Kill(Scope, monster.Id);
            learning.StopCycle();
            var timeline = JsonSerializer.Deserialize<BattleTimeline>(sink.Last!.Timeline!)!;
            Check(timeline.Sequences.Count == 1, $"expected a proposal in {change}");
            var recorded=timeline.Sequences.Single();
            if (recorded.Actual!=0)
                Check(observed.Any(x=>x.Sequence is {} detail && detail.Selected==recorded.Selected &&
                    detail.Baseline==recorded.Baseline && x.Spell==recorded.Actual &&
                    detail.StateChanged==recorded.StateChanged && detail.Valid),"export issued sequence choice");
            else Check(observed.All(s=>s.Sequence==null),"blocked sequence must not count as an issued action");
            return (timeline, released, reads);
        }

        var first = await Fight(null, true, "attacker");
        // Every attack checks the danger circle. A trial must reuse the same survey.
        Check(first.Spells.SequenceEqual([1757u, 1757u]) && first.Reads == 1, "ordinary defense checks danger once");
        var context = first.Timeline.Actions.Single(a => a.Choice.Stage == "sequence").Choice;
        var model = new CombatEvolution(17);
        byte[]? trial = null;
        for (var i = 0; i < 128; i++)
        {
            var saved = new CombatProgress().Save(model);
            var choice = model.Choose(context.Stage, context.Context, context.Baseline, context.Candidates, true, true);
            if (choice.Selected != choice.Baseline) { trial = saved; break; }
            model.Observe(choice, 4000, false, true);
        }
        Check(trial is not null, "a supported trial must be reachable");
        var shadow = await Fight(trial, true, "attacker", CombatLearningMode.Shadow);
        Check(shadow.Spells.SequenceEqual([1757u, 1757u]) && shadow.Reads == first.Reads, "shadow does not read an extra survey");
        foreach (var defending in new[] { true, false })
        {
            var safe = await Fight(trial, defending, "safe");
            Check(safe.Spells.SequenceEqual([1757u, 6760u]), "single enemy allows a safe trial");
            foreach (var change in new[] { "attacker", "missing", "stale", "lost", "elite", "claimed", "nearby", "low", "unresolved" })
            {
                var stopped = await Fight(trial, defending, change);
                Check(stopped.Spells.SequenceEqual([1757u]) &&
                    stopped.Timeline.Sequences is [{ Selected: 6760, Actual: 0, Result: "blocked" }],
                    $"unsafe trial dispatched after {change}, defending={defending}");
                if (change == "attacker") Check(stopped.Timeline.AddedEnemy, "added enemy excluded from training");
            }
            Check(safe.Reads == 1, "exactly one survey after the change, reusing attack avoidance");
        }
    }
}
