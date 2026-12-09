using System.Collections.Immutable;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private const uint RaptorStrike = 2973;

    internal static async Task HunterMeleeLogsFirstSkillDecisionAsync()
    {
        const uint trap = 13795;
        var game = FreeGame();
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var settings = HunterMeleeSettings(HuntMode.Free);
        var bot = new HuntController(settings with
        {
            Skills = settings.Skills with { Melee = [.. settings.Skills.Melee, new(trap, "献祭陷阱")] }
        }, game, logger, [], [], clock);
        var target = Guid.NewGuid();
        SetMeleeTestTarget(game, target, new(2, 0, 0));
        var keys = game.Combat.Keys.Add(trap, "D5");
        game.Combat = game.Combat with
        {
            Keys = keys.SetItem(RaptorStrike, null), MeleeDistance = 2,
            MeleeReadiness = ImmutableDictionary<uint, SkillReadiness>.Empty.Add(RaptorStrike, SkillReadiness.Cooldown)
        };
        await bot.TickAsync(default);
        game.Combat = game.Combat with { Keys = keys.SetItem(trap, null) };
        for (var i = 0; i < 3; i++) await bot.TickAsync(default);

        var decisions = logger.Entries.Where(entry => entry.EventName == "skill.melee.decision").ToArray();
        Check(game.Spells.SequenceEqual([trap]) && decisions.Length == 2 &&
            decisions.All(entry => Equals(entry.Fields["spellId"], RaptorStrike) && Equals(entry.Fields["targetId"], target)) &&
            Equals(decisions[0].Fields["reason"], "Cooldown") && Equals(decisions[0].Fields["distance"], 2f) &&
            Equals(decisions[1].Fields["reason"], "WaitingForConfirmation") && Equals(decisions[1].Fields["pendingSpellId"], trap),
            "记录近战首技能未就绪及随后等待陷阱确认的原因，相同等待不逐拍打印，仍按原顺序施放。");

        game.Combat = Frame(target, 180, trap) with { Keys = game.Combat.Keys };
        await bot.TickAsync(default);
        Check(logger.Entries.Any(entry => entry.EventName == "skill.cast.confirmed" && Equals(entry.Fields["targetId"], target) &&
            Equals(entry.Fields["spellId"], trap) && Equals(entry.Fields["pressCount"], 1)), "近战确认记录目标和按键次数。");
    }

    internal static async Task HunterMeleeLogsShortApproachArrivalAsync()
    {
        var game = FreeGame();
        var logger = new InMemoryAppLogger();
        var target = Guid.NewGuid();
        var aim = new HuntRoutePoint(4.35m, 0, 1.65m);
        var nav = new FakeHuntNavigation { Near = (start, _, _) => GroundRoute(start, new(3.2m, 0, 1.4m)) };
        var bot = new HuntController(HunterMeleeSettings(HuntMode.Free), game, logger, [], [], new Clock(), nav);
        SetMeleeTestTarget(game, target, aim);
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(2.4m, 0, 0)) };
            Check(await keepMoving(game.World, token), "处于水平到点和三维近战边界之间。");
            return HuntMove.Arrived;
        };
        await bot.TickAsync(default);
        await bot.TickAsync(default);

        var arrival = logger.Entries.SingleOrDefault(entry => entry.EventName == "hunt.melee.approach");
        Check(arrival is not null && Equals(arrival.Fields["targetId"], target) &&
            Equals(arrival.Fields["reason"], "arrival_outside_melee_range") && Equals(arrival.Fields["result"], "Arrived") &&
            arrival.Fields["distance"] is double distance && distance > 2.5 &&
            arrival.Fields["horizontalDistance"] is double flat && flat == 1.95 &&
            game.Moves.Count == 2 && game.Spells.Count == 0,
            "按目标记录到点实测的水平和三维距离，重复到点限频，移动和出手规则不变。");
    }

    internal static async Task HunterMeleeClosesAndFacesBeforeCastingAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        foreach (var pathBlocked in new[] { false, true })
        {
            var clock = new Clock();
            var game = FreeGame();
            var corner = new HuntRoutePoint(1, 2, 0);
            var target = new HuntRoutePoint(6, 0, 0);
            var nav = new FakeHuntNavigation
            {
                Near = (start, goal, reach) =>
                {
                    Check(goal == target && reach == 2.5, "近战只为当前锁定目标规划到 2.5 米内的路线。");
                    return pathBlocked ? null : GroundRoute(start, goal) with { Waypoints = [corner, goal] };
                }
            };
            var bot = FreeBot(game, clock, nav, HunterMeleeSettings(mode));
            SetMeleeTestTarget(game, Guid.NewGuid(), target);
            game.FollowMovement = async (walk, keepMoving, token) =>
            {
                HuntRoutePoint[] expected = pathBlocked ? [target] : [corner, target];
                Check(walk.PreciseNavigation && walk.Route.Points.SequenceEqual(expected),
                    $"{mode} 有 A* 路线时沿航点贴近，无路时直线贴近同一目标。");
                game.World = game.World with { Position = Position(new(3.4m, 0, 0)) };
                Check(await keepMoving(game.World, token), "即使近战技能快照已经可用，距怪 2.6 米时仍接近。");
                game.World = game.World with { Position = Position(new(3.5m, 0, 0)) };
                Check(!await keepMoving(game.World, token), "达到 2.5 米时先停止接近。");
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
            Check(game.Faces == 2 && game.Spells.Count == 0, "转向期间怪走出 2.5 米时不发键。");
            game.World = game.World with { Target = game.World.Target with { Position = new(3.7m, 0, 0) } };
            game.OnFace = () => game.World = game.World with { Target = game.World.Target with { Position = new(3.3m, 0, 0) } };
            await bot.TickAsync(default);
            Check(game.Faces == 3 && game.Spells.Count == 0, "贴脸目标绕到背后，即使位移不到半米也要重新转向。");
            game.World = game.World with { Target = game.World.Target with { Position = target } };
            game.OnFace = null;
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Faces == 4 && game.Spells.SequenceEqual([RaptorStrike]),
                "2.5 米内朝向确认后只释放近战组，远程起手不抢占。");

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
        await FightAtAsync(11);
        Check(game.Spells.SequenceEqual([Opening.SpellId]) && game.Moves.Count == 0, "新目标正好 11 时使用远程。");

        await FightAtAsync(10.9m);
        Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId]),
            "目标进入 10.9 时切换近战并接近，暂停远程技能。");
        await FightAtAsync(11);
        Check(game.Moves.Count == 2 && game.Moves.All(walk => walk.PreciseNavigation) &&
            game.Spells.SequenceEqual([Opening.SpellId]), "已进入近战的同一目标拉开至 11 时继续接近。");

        await FightAtAsync(11.1m);
        Check(game.Spells.SequenceEqual([Opening.SpellId, First.SpellId]) && game.Moves.Count == 2,
            "超过 11 回远程，近战列表里的技能在旧优先列表里重复配置也不发。");

        await FightAtAsync(10.9m);
        target = Guid.NewGuid();
        await FightAtAsync(11);
        Check(game.Moves.Count == 3 && game.Spells.SequenceEqual([Opening.SpellId, First.SpellId, Opening.SpellId]),
            "换锁定目标后重新判断，旧目标近战模式不带到新目标。");
        target = Guid.NewGuid();
        await FightAtAsync(10);
        Check(game.Moves.Count == 4 && game.Spells.SequenceEqual([Opening.SpellId, First.SpellId, Opening.SpellId]),
            "首次锁定距离为 10 的新目标时直接接近，跳过远程起手。");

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
        SetMeleeTestTarget(game, Guid.NewGuid(), new(32, 0, 0));
        game.Combat = game.Combat with
        {
            Keys = ImmutableDictionary<uint, string?>.Empty.Add(RaptorStrike, "D4"),
            ApproachRange = 25
        };
        var movingBeforeCrossing = false;
        var movingInsideMeleeDistance = true;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            movingBeforeCrossing = await keepMoving(game.World, token);
            game.World = game.World with { Position = Position(new(21.1m, 0, 0)) };
            movingInsideMeleeDistance = await keepMoving(game.World, token);
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(movingBeforeCrossing && !movingInsideMeleeDistance, "远程接近到距离目标 10.9 时停步，下一轮切近战。");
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
