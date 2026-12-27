using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FaceAfterExitAsync()
    {
        foreach (var scenario in new[] { "incoming", "aligned", "expires", "changed", "session", "dead", "claimed",
                     "sidestep", "interrupted", "casting", "lost", "renewedDanger", "close" })
        {
            var enemy = FreeMonster("pursuer", 15, 2, true) with { Target = Scope.Player };
            var patrol = FreeMonster("patrol", 15, 30, true) with { Rank = MonsterRank.Normal };
            var game = FreeGame(enemy, patrol);
            ConfirmTarget(game, enemy);
            game.World = game.World with { PlayerHealth = new(89, 145), PlayerInCombat = true,
                Target = game.World.Target with { Defending = true } };
            var clock = new Clock();
            var bot = new HuntController(Settings with
            {
                Mode = HuntMode.Free, CombatYawTolerance = 9,
                Skills = new() { Enabled = true, Rogue = new() { Enabled = true }, Priority = [new(1757, "邪恶攻击")] }
            }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation { ClearShot = true },
                combatReposition: true);
            game.FollowMovement = (_, _, _) => Task.FromResult(
                scenario == "interrupted" ? HuntMove.Interrupted : HuntMove.Arrived);
            foreach (var x in new[] { 30, 27, 24 })
            {
                clock.Advance(750);
                game.Combat = game.Combat with { GlobalCooldown = true, GameTick = game.Combat.GameTick + 750 };
                game.Monsters = new(Scope, [enemy with { Rank = MonsterRank.Normal }, patrol with { Position = new(x, 0, 0) }])
                    { Publication = 32 - x };
                await bot.TickAsync(default);
            }
            game.Combat = game.Combat with { GlobalCooldown = false };
            Check(game.Moves.Count == 1 && game.Moves[0].EscapeTurn && game.Faces == 0,
                $"exit first {scenario} moves={game.Moves.Count} faces={game.Faces}");
            game.FollowMovement = null;
            void Observe(decimal distance, double yaw)
            {
                var point = enemy with { Position = new(distance, 0, 0) };
                game.Monsters = new(Scope, [point]);
                game.World = game.World with { ForwardYaw = yaw, Target = game.World.Target with { Position = point.Position } };
                game.Combat = game.Combat with { GameTick = game.Combat.GameTick + 100, TargetDistance = (float)distance,
                    Rogue = new(105, 105, 0, 100, 100, false), Keys = game.Combat.Keys.SetItem(1757, "D2"),
                    RangedReadiness = game.Combat.RangedReadiness.SetItem(1757, new(SkillReadiness.Ready, (float)distance)) };
            }
            clock.Advance(100);
            Observe(12.1m, scenario == "aligned" ? 351 : 176);
            if (scenario == "renewedDanger")
            {
                game.Monsters = new(Scope, [enemy, EliteAt(new(25, 0, 0))]);
                await bot.TickAsync(default);
                Check(game.Moves.Count == 2 && game.Faces == 0 && game.Spells.Count == 0, "danger takes priority");
                continue;
            }
            if (scenario == "close")
            {
                Observe(1.6m, 0);
                await bot.TickAsync(default);
                Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([1757u]), "already in melee on first tick");
                continue;
            }
            game.OnFace = () => game.World = scenario switch
            {
                "changed" => game.World with { Target = NoTarget },
                "session" => game.World with { Session = Scope with { Player = Guid.NewGuid() } },
                "dead" => game.World with { Life = HuntLife.Dead },
                "claimed" => game.World with { Target = game.World.Target with { BlockedByClaim = true } },
                "casting" => game.World with { PlayerCastingOrChanneling = true },
                "lost" => game.World with { Target = game.World.Target with { Defending = false } },
                "sidestep" => game.World with { Target = game.World.Target with { Position = new(0, 7, 0) } },
                _ => game.World with { ForwardYaw = 0, Target = game.World.Target with { Position = new(7, 0, 0) } }
            };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.Count == 0 &&
                (scenario == "aligned" ? game.Faces == 0 : game.Faces == 1 && game.LastCombatYawTolerance == 9),
                $"face without walking {scenario} faces={game.Faces} moves={game.Moves.Count}");
            if (scenario != "aligned")
                Check(game.LastFaceAllowed == (scenario is "incoming" or "expires" or "interrupted"),
                    "track incoming but cancel stale turn " + scenario);
            if (scenario is not ("incoming" or "expires")) continue;
            Check(game.FacedPoints.Single() == new HuntRoutePoint(7, 0, 0), "follow the validated incoming position");
            game.OnFace = null;
            clock.Advance(2899);
            Observe(3.7m, 0);
            await bot.TickAsync(default);
            Check(game.Faces == 1 && game.Moves.Count == 1 && game.Spells.Count == 0, "hold to 2999ms");
            if (scenario == "expires")
            {
                clock.Advance(1);
                await bot.TickAsync(default);
                Check(game.Moves.Count > 1, "safe pursuit resumes at 3000ms");
                continue;
            }
            Observe(2, 0);
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([1757u]), "melee before expiry");
        }
    }
}
