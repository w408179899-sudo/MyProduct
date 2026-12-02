using System.Collections.Immutable;
using System.Text.Json;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private const uint RaptorStrike = 2973;

    internal static async Task HunterMeleeClosesAndFacesBeforeCastingAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var clock = new Clock();
            var game = FreeGame();
            var corner = new HuntRoutePoint(1, 2, 0);
            var target = new HuntRoutePoint(6, 0, 0);
            var nav = new FakeHuntNavigation
            {
                Near = (start, goal, reach) =>
                {
                    Check(goal == target && reach == 1, "近战只为当前锁定目标规划到一米内的路线。");
                    return GroundRoute(start, goal) with { Waypoints = [corner, goal] };
                }
            };
            var bot = FreeBot(game, clock, nav, HunterMeleeSettings(mode));
            SetMeleeTestTarget(game, Guid.NewGuid(), target);
            game.FollowMovement = async (walk, keepMoving, token) =>
            {
                Check(walk.PreciseNavigation && walk.Route.Points.SequenceEqual([corner, target]),
                    $"{mode} 用 A* 贴近，按原航点过弯。");
                game.World = game.World with { Position = Position(new(4.5m, 0, 0)) };
                Check(await keepMoving(game.World, token), "即使近战技能快照已经可用，距怪一米半时仍接近。");
                game.World = game.World with { Position = Position(new(5, 0, 0)) };
                Check(!await keepMoving(game.World, token), "达到一米时先停止接近。");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            Check(nav.StartCalls == 1 && game.Faces == 0 && game.Spells.Count == 0,
                $"{mode} 六米时先贴近，移动期间不放技能。");

            game.FollowMovement = null;
            game.FaceOutcome = HuntMove.Blocked;
            await bot.TickAsync(default);
            Check(game.FacedPoints.SequenceEqual([target]) && game.Spells.Count == 0, "转向失败时不发送近战技能。");

            game.FaceOutcome = HuntMove.Arrived;
            game.OnFace = () => game.World = game.World with { Target = game.World.Target with { Position = new(6.3m, 0, 0) } };
            await bot.TickAsync(default);
            Check(game.Faces == 2 && game.Spells.Count == 0, "转向期间怪走出一米时不发键。");
            game.World = game.World with { Target = game.World.Target with { Position = new(5.2m, 0, 0) } };
            game.OnFace = () => game.World = game.World with { Target = game.World.Target with { Position = new(4.8m, 0, 0) } };
            await bot.TickAsync(default);
            Check(game.Faces == 3 && game.Spells.Count == 0, "贴脸目标绕到背后，即使位移不到半米也要重新转向。");
            game.World = game.World with { Target = game.World.Target with { Position = target } };
            game.OnFace = null;
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Faces == 4 && game.Spells.SequenceEqual([RaptorStrike]),
                "一米内朝向确认后只释放近战组，远程起手不抢占。");

            clock.Advance(100);
            game.FaceOutcome = HuntMove.Blocked;
            await bot.TickAsync(default);
            Check(game.Faces == 5 && game.Spells.Count == 1, "未确认技能需要重试时也先重新确认朝向。");
            clock.Advance(100);
            game.FaceOutcome = HuntMove.Arrived;
            await bot.TickAsync(default);
            Check(game.Faces == 6 && game.Spells.SequenceEqual([RaptorStrike, RaptorStrike]),
                "再次面向成功后才允许补发。");
        }
    }

    internal static async Task HunterMeleeSwitchesWithDistanceAndTargetAsync()
    {
        var game = FreeGame();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, new Clock(), nav, HunterMeleeSettings(HuntMode.Free));
        var target = Guid.NewGuid();
        await FightAtAsync(9);
        await FightAtAsync(8);
        Check(game.Spells.SequenceEqual([Opening.SpellId]) && game.Moves.Count == 0, "首次距离在缓冲区时用远程，恰好八米维持远程。");

        await FightAtAsync(7.9m);
        await FightAtAsync(8);
        await FightAtAsync(10);
        Check(game.Moves.Count == 3 && game.Moves.All(walk => walk.PreciseNavigation) &&
            game.Spells.SequenceEqual([Opening.SpellId]), "小于八米开始接近，八到十米保留已选的近战模式。");

        await FightAtAsync(10.1m);
        Check(game.Spells.SequenceEqual([Opening.SpellId, First.SpellId]) && game.Moves.Count == 3,
            "超过十米回远程，近战列表里的技能在旧优先列表里重复配置也不发。");

        await FightAtAsync(7.9m);
        target = Guid.NewGuid();
        await FightAtAsync(9);
        Check(game.Moves.Count == 4 && game.Spells.SequenceEqual([Opening.SpellId, First.SpellId, Opening.SpellId]),
            "换锁定目标后重新判断，旧目标近战模式不带到新目标。");

        async Task FightAtAsync(decimal distance)
        {
            game.MoveOutcome = HuntMove.Interrupted;
            SetMeleeTestTarget(game, target, new(distance, 0, 0));
            await bot.TickAsync(default);
        }
    }

    internal static async Task HunterRangedApproachIgnoresMeleeReadinessAsync()
    {
        var game = FreeGame();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, new Clock(), nav, HunterMeleeSettings(HuntMode.Free));
        SetMeleeTestTarget(game, Guid.NewGuid(), new(42, 0, 0));
        game.Combat = game.Combat with
        {
            Keys = ImmutableDictionary<uint, string?>.Empty.Add(RaptorStrike, "D4"),
            ApproachRange = 35
        };
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            Check(await keepMoving(game.World, token), "远程接近期间仍按远程技能判断。");
            game.World = game.World with { Position = Position(new(35, 0, 0)) };
            Check(!await keepMoving(game.World, token), "目标已进八米时结束远程接近，下一轮切近战。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.Count == 0 && nav.LocalCalls.Count == 1,
            "远程组需要接近时，其他技能的就绪状态不会挡住移动。");
    }

    private static AccountAutomationSettings HunterMeleeSettings(HuntMode mode) => Settings with
    {
        Mode = mode,
        HunterEnabled = true,
        EnableLoot = false,
        Skills = JsonSerializer.Deserialize<AccountSkillSettings>("""
            {
              "Enabled": true, "OpeningEnabled": true,
              "Opening": [{"SpellId": 11, "Name": "起手"}],
              "Priority": [{"SpellId": 2973, "Name": "猛禽一击"}, {"SpellId": 12, "Name": "远程"}],
              "Melee": [{"SpellId": 2973, "Name": "猛禽一击"}]
            }
            """)!
    };

    private static void SetMeleeTestTarget(Fake game, Guid id, HuntRoutePoint target)
    {
        game.World = game.World with
        {
            HasActivePet = true,
            Target = new(id, 100, true, false, target, 15, Defending: true)
        };
        var ranged = Frame(id);
        game.Combat = ranged with { Keys = ranged.Keys.Add(RaptorStrike, "D4") };
    }
}
