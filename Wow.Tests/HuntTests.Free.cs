using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task LegacyTargetNamesDoNotRestrictHuntingAsync()
    {
        var legacy = JsonSerializer.Deserialize<AccountAutomationSettings>(
            """{"targetNames":["旧名单里的怪"],"mode":2,"autoHuntEnabled":true}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Normalize();
        var excluded = FreeMonster("共享过滤里的怪", 15, 4);
        var eligible = FreeMonster("旧名单外的怪", 15, 9);

        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var game = FreeGame(excluded, eligible);
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), legacy with { Mode = mode }, [excluded.Name]);
            await bot.TickAsync(default);
            Check(game.FacedPoints.SequenceEqual([eligible.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                $"{mode} 应打共享过滤之外的合格怪，旧账号名单应被忽略。");
        }
    }

    internal static async Task FreeHuntLevelRangeAsync()
    {
        var range = new FreeHuntSettings();
        Check(range.Allows(15, 13) && range.Allows(15, 17) && !range.Allows(15, 12) && !range.Allows(15, 18),
            "默认纳入低两级和高两级，排除两侧区间外等级");
        Check(!range.Allows(null, 15) && !range.Allows(15, null) && !range.Allows(15, 0), "等级缺失时没有可主动攻击的目标");
        var custom = new FreeHuntSettings { LevelsBelow = 0, LevelsAbove = 3 };
        Check(!custom.Allows(15, 14) && custom.Allows(15, 15) && custom.Allows(15, 18) && !custom.Allows(15, 19),
            "上下限独立，允许只打同级或以上");

        var low = FreeMonster("低两级", 13, 4);
        var high = FreeMonster("高两级的被动怪", 17, 9);
        var outsideLow = FreeMonster("低三级主动怪", 12, -31, aggressive: true);
        var outsideHigh = FreeMonster("高三级主动怪", 18, 100, aggressive: true);
        var unknown = FreeMonster("无等级", null, 0, aggressive: true) with { Position = new(0, -40, 0) };
        var monsters = new[] { outsideLow, outsideHigh, unknown, low, high };
        var game = FreeGame(monsters);
        var nav = new FakeHuntNavigation { Direct = (_, point) => point != low.Position };
        var controller = FreeBot(game, new Clock(), nav);
        await controller.TickAsync(default);
        Check(nav.DirectCalls.SelectMany(call => call.Destinations).ToHashSet().SetEquals([low.Position!.Value, high.Position!.Value]) &&
            nav.LocalCalls.Single().Destinations.SequenceEqual([low.Position.Value]) && controller.State == HuntState.Approach &&
            game.Moves.Single().Route.Points[^1] == low.Position, "先过滤等级，再比较合格候选的直达和绕行距离");

        game = FreeGame(low, high);
        game.World = game.World with { PlayerLevel = 16 };
        await FreeBot(game, new Clock(), new FakeHuntNavigation()).TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([high.Position.Value]), "角色升级后使用新等级，原低两级目标出界");
    }

    internal static async Task FreeHuntDangerRadiusFiltersBeforeNavigationAsync()
    {
        var danger = FreeMonster("高三级的主动怪", 20, 65, aggressive: true);
        var inside = FreeMonster("距主动怪 39.9 码的被动怪", 19, 25) with { Position = new(25.1m, 0, 0) };
        var boundary = FreeMonster("距主动怪 40 码的被动怪", 19, 25);
        var outside = FreeMonster("距主动怪 40.1 码的被动怪", 19, 24) with { Position = new(24.9m, 0, 0) };
        var upperFloor = FreeMonster("主动怪正上方 4 码", 19, 65) with { Position = new(65, 0, 4) };
        var game = FreeGame(danger, inside, boundary, outside, upperFloor);
        game.World = game.World with { PlayerLevel = 17, Position = Position(new(0, 20, 0)) };
        var navigation = new FakeHuntNavigation
        {
            Local = (start, point, _) => point == upperFloor.Position ? null : GroundRoute(start, point)
        };
        navigation.Direct = (_, point) => navigation.LocalCalls.Count > 0 && point == outside.Position;
        var bot = FreeBot(game, new Clock(), navigation, Settings with
        {
            Mode = HuntMode.Free, PreferAggressiveMonster = true, FreeHunt = new() { LevelsAbove = 5 }
        });

        await bot.TickAsync(default);

        Check(navigation.LocalCalls.Single().Destinations.SequenceEqual([outside.Position!.Value, upperFloor.Position!.Value]) &&
            game.FacedPoints.SequenceEqual([outside.Position.Value]),
            "单只高三级主动怪和同层 40 码内的目标先过滤，40.1 码和不同楼层的目标保留。");
    }

    internal static async Task FreeHuntDangerRadiusIgnoresMonstersBelowThresholdAsync()
    {
        var target = FreeMonster("要打的合格怪", 19, 9);
        foreach (var other in new[] { FreeMonster("高等级被动怪", 28, 6),
            FreeMonster("高两级主动怪", 19, 6, aggressive: true), FreeMonster("高一级主动怪", 18, 6, aggressive: true),
            FreeMonster("同级主动怪", 17, 6, aggressive: true), FreeMonster("低一级主动怪", 16, 6, aggressive: true),
            FreeMonster("无等级主动怪", null, 6, aggressive: true) })
        {
            var game = FreeGame(target, other);
            game.World = game.World with { PlayerLevel = 17 };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), excluded: [other.Name]);

            await bot.TickAsync(default);
            Check(game.FacedPoints.SequenceEqual([target.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                $"{other.Name}单独出现时不触发 40 码避让。");
        }
    }

    internal static async Task FreeHuntDangerRadiusRevalidatesSelectionAsync(bool afterInput)
    {
        var target = FreeMonster("选怪期间遇到危险的目标", 19, 9);
        var danger = FreeMonster("选怪过程中出现的高三级主动怪", 20, 49, aggressive: true);
        var game = FreeGame(target);
        game.World = game.World with { PlayerLevel = 17 };
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation());

        if (!afterInput) game.OnFace = () => game.Monsters = new(Scope, [target, danger]);
        await bot.TickAsync(default);
        if (afterInput)
        {
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "出现危险怪前已经发出选怪键。");
            ConfirmTarget(game, target);
            game.Monsters = new(Scope, [target, danger]);
            await bot.TickAsync(default);
            Check(game.Spells.Count == 0, "锁定确认时发现目标进了危险区，不接战。");
        }
        else
        {
            Check(game.Faces == 1 && game.Inputs.Count == 0, "转向时危险怪进入范围，拦截选怪键。");
        }

        game.OnFace = null;
        game.Monsters = new(Scope, [target]);
        game.World = game.World with { Position = Position(Start) };
        await bot.TickAsync(default);
        ConfirmTarget(game, target);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 1, "危险怪离开后，原目标重新可选并可接战。");
    }

    internal static async Task FreeHuntDangerPreemptsDefenseAsync()
    {
        var danger = FreeMonster("危险主动怪", 20, 14, aggressive: true);
        var attacker = FreeMonster("圈内攻击角色的怪", 19, 9) with { Target = Scope.Player };
        var game = FreeGame(danger, attacker);
        game.World = game.World with { PlayerLevel = 17 };
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation());

        await bot.TickAsync(default);
        ConfirmTarget(game, attacker);
        await bot.TickAsync(default);
        Check(game.Moves.Count > 0 && game.Spells.Count == 0 && !game.Inputs.Contains(HuntInput.SelectEnemy),
            "危险圈内先撤离，不选中攻击者反击。");
    }

    internal static async Task ExcludedMonsterCanBeFoughtInDefenseAsync(HuntMode mode, bool alreadySelected, bool attacksPet = false)
    {
        var scorpion = FreeMonster("硬甲蝎", 15, 30);
        var pet = new HuntPetCombat(Guid.NewGuid(), Guid.Empty, InCombat: false);
        var game = FreeGame();
        game.World = game.World with { LocalPets = [pet] };
        game.FollowMovement = (_, _, _) => throw new RouteWalkBlockedException("角色与航点高度不符，寻路已停止。");
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = mode, TargetAcquireDistance = 12, StalledTargetExclusionSeconds = 60,
            FreeHunt = new() { Start = new(Scope.Map, Start) }
        });

        await bot.TickAsync(default);
        game.Monsters = new(Scope, [scorpion]);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Inputs.Count == 0, "样本必须因接近路线受阻而进入排除期。");
        game.FollowMovement = null;
        scorpion = scorpion with { Position = new(6, 0, 0) };
        game.Monsters = new(Scope, [scorpion]);
        clock.Advance(1_000);
        await bot.TickAsync(default);
        Check(game.Faces == 0 && game.Inputs.Count == 0, "排除期内仍然跳过未发起攻击的硬甲蝎。");

        scorpion = scorpion with { Target = attacksPet ? pet.Pet : Scope.Player };
        game.Monsters = new(Scope, alreadySelected ? [] : [scorpion]);
        if (alreadySelected)
        {
            ConfirmTarget(game, scorpion);
            game.World = game.World with { Target = game.World.Target with { Defending = true } };
        }

        await bot.TickAsync(default);
        if (!alreadySelected)
        {
            Check(game.FacedPoints.SequenceEqual([scorpion.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                "排除期内，硬甲蝎一旦攻击本方，下一轮就要转向并发键锁定它。");
            ConfirmTarget(game, scorpion);
            await bot.TickAsync(default);
        }

        Check(game.FacedPoints.LastOrDefault() == scorpion.Position && game.Spells.SequenceEqual([Opening.SpellId]) &&
            bot.State == HuntState.Fight, "同一只硬甲蝎在排除期内也要转向并实际出招反击。");
        if (alreadySelected) Check(game.Inputs.Count == 0, "已锁定攻击者时直接反击。");
    }

    internal static async Task ExcludedAttackerInterruptsOrdinaryCombatAsync(bool duringApproach)
    {
        var scorpion = FreeMonster("硬甲蝎", 15, 60);
        var attackingScorpion = scorpion with { Position = new(6, 0, 0), Target = Scope.Player };
        var boar = FreeMonster("野猪", 15, duringApproach ? 40 : 5);
        var game = FreeGame(scorpion);
        game.MoveOutcome = HuntMove.Blocked;
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, TargetAcquireDistance = 45, StalledTargetExclusionSeconds = 60
        });

        await bot.TickAsync(default);
        game.Monsters = new(Scope, [boar]);
        await bot.TickAsync(default);
        ConfirmTarget(game, boar);
        if (duringApproach)
        {
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                clock.Advance(1_000);
                game.Monsters = new(Scope, [boar, attackingScorpion]);
                Check(!await keepMoving(game.World, token), "朝原目标走动途中遇袭时要停步。");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            game.FollowMovement = null;
            Check(game.Moves.Count == 2 && game.Spells.Count == 0, "样本在接近已锁定的普通目标时遇袭。");
        }
        else
        {
            await bot.TickAsync(default);
            Check(game.Spells.Count == 1, "样本先攻击普通目标。");
            clock.Advance(1_000);
            game.Monsters = new(Scope, [boar, attackingScorpion]);
        }

        var previousCasts = game.Spells.Count;
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == attackingScorpion.Position && game.Inputs.Count == 2 && game.Spells.Count == previousCasts,
            "普通交战中看到排除期内的攻击者，要暂停原目标并发键锁定攻击者。");

        ConfirmTarget(game, attackingScorpion);
        await bot.TickAsync(default);
        Check(game.Spells.Count == previousCasts + 1 && game.Spells.Last() == Opening.SpellId, "锁定硬甲蝎后接战反击。");
    }

    internal static async Task ExcludedAttackerInterruptsPetWaitAsync()
    {
        var scorpion = FreeMonster("硬甲蝎", 15, 30);
        var game = FreeGame(scorpion);
        game.World = game.World with { HasActivePet = true };
        game.MoveOutcome = HuntMove.Blocked;
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, HunterEnabled = true, TargetAcquireDistance = 12,
            StalledTargetExclusionSeconds = 60
        });

        await bot.TickAsync(default);
        game.World = game.World with { HasActivePet = false, PetKeys = new("D8", "D0") };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.PetSummonKeys.SequenceEqual(["D8"]) && bot.State == HuntState.SummonPet,
            "样本必须在排除硬甲蝎后进入召唤等待。");

        scorpion = scorpion with { Position = new(6, 0, 0), Target = Scope.Player };
        game.Monsters = new(Scope, [scorpion]);
        clock.Advance(1_000);
        await bot.TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([scorpion.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            "等待召唤确认时，排除期内的攻击者仍然可以打断等待并触发自卫选怪。");
        ConfirmTarget(game, scorpion);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]) && game.PetSummonKeys.Count == 1,
            "锁到攻击者后立即反击，期间不会重复发召唤键。");
    }

    internal static async Task LostClaimSwitchesTargetAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        foreach (var stage in new[] { "锁定确认", "战斗中", "技能复核" })
        {
            var first = FreeMonster("原目标", 15, 5);
            var other = FreeMonster("下一只", 15, 10);
            var game = FreeGame(first, other);
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with
            {
                Mode = mode, PathRadius = 45, ContestMonster = false
            });
            await bot.TickAsync(default);
            Check(game.FacedPoints.Single() == first.Position, $"{mode} 先选近处目标");
            ConfirmTarget(game, first);
            if (stage != "锁定确认")
            {
                await bot.TickAsync(default);
                Check(game.Spells.Count == 1, $"{mode} 已开始打原目标");
            }
            var count = game.Spells.Count;
            // 附近列表仍保留原目标，验证本轮不会再次选中它。
            if (stage != "技能复核")
                game.World = game.World with { Target = game.World.Target with
                    { Health = 80, Eligible = false, BlockedByClaim = true } };
            game.Combat = Frame(first.Id) with { CanFight = false, BlockedByClaim = true };
            await bot.TickAsync(default);
            Check(game.Spells.Count == count && game.FacedPoints.Last() == other.Position && game.Inputs.Count == 2,
                $"{mode} {stage}确认归属丢失后同轮换怪");
            ConfirmTarget(game, other);
            await bot.TickAsync(default);
            Check(game.Spells.Count == count + 1, $"{mode} {stage}换怪后能重新开打");
        }
    }

    internal static async Task StalledDefenseCanReturnToOnlyAttackerAsync()
    {
        var original = FreeMonster("还在攻击角色的原目标", 15, 6) with { Target = Scope.Player };
        var alternate = FreeMonster("另一个攻击者", 15, 8) with { Target = Scope.Player };
        var game = FreeGame(original, alternate);
        ConfirmTarget(game, original);
        game.World = game.World with { Target = game.World.Target with { Defending = true } };
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation());

        await bot.TickAsync(default);
        clock.Advance(12_000);
        await bot.TickAsync(default);
        clock.Advance(12_000);
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == alternate.Position && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            "反击原目标停滞且存在另一个攻击者时，改选另一个攻击者。");

        game.Monsters = new(Scope, [original]);
        var previousCasts = game.Spells.Count;
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == original.Position && game.Spells.Count == previousCasts + 1,
            "另一个攻击者离开后，立刻恢复反击仍在攻击的原目标。");
    }

    internal static async Task FreeHuntPrioritiesAndReachabilityAsync()
    {
        var passive = FreeMonster("近处被动", 13, 3);
        var active = FreeMonster("远处同级主动", 15, -31, aggressive: true);
        var pathLong = FreeMonster("墙边主动", 15, 24, aggressive: true);
        var taken = FreeMonster("有归属的主动怪", 15, 0, aggressive: true) with { Tapped = true, Position = new(0, 31, 0) };
        var excluded = FreeMonster("全局排除", 15, 0, aggressive: true) with { Position = new(0, -32, 0) };
        var game = FreeGame(taken, excluded, passive, pathLong, active);
        var ranked = FreeGame(taken, excluded, passive, active);
        var rankedBot = new HuntController(Settings with { Mode = HuntMode.Free, PreferAggressiveMonster = true },
            ranked, NoOpAppLogger.Instance, [excluded.Name], [excluded.Name, taken.Name, passive.Name, active.Name],
            new Clock(), new FakeHuntNavigation());
        await rankedBot.TickAsync(default);
        Check(ranked.FacedPoints.SequenceEqual([passive.Position!.Value]),
            "自由挂机先排除过滤和有归属的怪，再按名单顺序选择，优先于主动怪偏好。");
        var keyword = FreeGame(excluded, passive);
        await new HuntController(Settings with { Mode = HuntMode.Free }, keyword, NoOpAppLogger.Instance,
            ["*排除*"], [excluded.Name, passive.Name], new Clock(), new FakeHuntNavigation()).TickAsync(default);
        Check(keyword.FacedPoints.SequenceEqual([passive.Position.Value]), "包含关键字的怪物即使优先级最高也不主动攻击");
        var nav = new FakeHuntNavigation
        {
            Direct = (_, destination) => destination != pathLong.Position,
            Local = (start, destination, _) => GroundRoute(start, destination, destination == pathLong.Position ? 45 : null)
        };
        var controller = FreeBot(game, new Clock(), nav, Settings with { Mode = HuntMode.Free, PreferAggressiveMonster = true },
            excluded: [excluded.Name]);
        await controller.TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([active.Position!.Value]) &&
            nav.LocalCalls.Single().Destinations.SequenceEqual([pathLong.Position!.Value]),
            "主动优先，同组选实际路线最短的怪，排除名单和归属仍有效");

        game = FreeGame(passive, active);
        var clock = new Clock();
        var reachable = false;
        nav = new()
        {
            Direct = (_, destination) => destination != active.Position || reachable,
            Local = (start, destination, _) => destination != active.Position || reachable ? GroundRoute(start, destination) : null
        };
        controller = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, PreferAggressiveMonster = true });
        await controller.TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([passive.Position!.Value]), "主动怪绕不过去时使用可达的被动怪");
        reachable = true;
        clock.Advance(380);
        await controller.TickAsync(default);
        Check(nav.LocalCalls.Count == 1 && nav.LocalCalls[0].Destinations.SequenceEqual([active.Position!.Value]) &&
            nav.DirectCalls[^1].Destinations.SequenceEqual([passive.Position.Value]), "不可达目标在排除时段内不反复计算");
        clock.Advance(60_000);
        await controller.TickAsync(default);
        Check(game.FacedPoints[^1] == active.Position, "排除时段结束后可以重新选择主动怪");

        game = FreeGame(taken);
        controller = FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, ContestMonster = true
        });
        await controller.TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([taken.Position!.Value]), "开启抢怪后可以选择已被占用的合格目标");
    }

    private sealed partial class Fake : IHuntMovementReadiness
    {
        internal bool MovementPanelsBlocked;
        public Task<bool> PrepareMovementPlanAsync(HuntWorld frame, CancellationToken token) =>
            Task.FromResult(!MovementPanelsBlocked);
    }

    internal static async Task FreeHuntStartGateAsync()
    {
        var unit = FreeMonster("起点附近", 15, 83);
        var start = new FreeHuntStart(Scope.Map, new(80, 0, 0));
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = start } };
        var game = FreeGame(unit);
        var clock = new Clock();
        var nav = new FakeHuntNavigation { Start = (_, _) => null };
        var controller = FreeBot(game, clock, nav, settings);
        var other = Scope with { Map = 530 };
        game.World = game.World with { Session = other, Position = Position(Start) with { MapId = other.Map } };
        game.Monsters = new(other, []);
        await controller.TickAsync(default);
        Check(nav.StartCalls == 0 && game.Moves.Count == 0 && game.Inputs.Count == 0 && controller.State == HuntState.TravelToStart,
            "起点异地图时不移动、不打怪");
        game.World = FrameWorld() with { PlayerLevel = 15 };
        game.Monsters = new(Scope, []);
        await controller.TickAsync(default);
        Check(nav.StartCalls == 1 && game.Inputs.Count == 0, "起点不可达时停留在到点阶段");

        nav.Start = (position, target) => GroundRoute(position, target);
        clock.Advance(3100);
        game.MoveOutcome = HuntMove.Interrupted;
        await controller.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Inputs.Count == 0, "寻路中断不会开启打怪");
        var plans = nav.StartCalls;
        game.MovementPanelsBlocked = true;
        clock.Advance(3100);
        await controller.TickAsync(default);
        Check(nav.StartCalls == plans && game.Moves.Count == 1, "窗口仍阻塞时不重新规划自由挂机起点路线");
        game.MovementPanelsBlocked = false;
        clock.Advance(3100);
        nav.Start = (position, _) => GroundRoute(position, new(70, 0, 0));
        await controller.TickAsync(default);
        Check(game.Moves.Count == 2 && game.Inputs.Count == 0, "路径完成信号不能替代角色实际到达坐标");

        clock.Advance(3100);
        nav.Start = (position, target) => GroundRoute(position, target);
        await controller.TickAsync(default);
        Check(game.Moves[^1].PreciseNavigation && game.World.Position.Point == start.Point && game.Inputs.Count == 0,
            "按 A* 航点执行并重新核实位置");
        game.Monsters = new(Scope, [unit]);
        await controller.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Single() == unit.Position,
            "确认到点后开始正常选怪");

        var nextCharacter = Scope with { Player = Guid.NewGuid() };
        game.World = game.World with { Session = nextCharacter, Position = Position(Start), Target = NoTarget };
        clock.Advance(3100);
        await controller.TickAsync(default);
        Check(game.World.Position.Point == Start && game.Inputs.Count == 1, "换角色后等待新会话的附近快照");
        game.Monsters = new(nextCharacter, [unit]);
        var centerPlans = nav.StartCalls;
        await controller.TickAsync(default);
        Check(nav.StartCalls == centerPlans && controller.State == HuntState.Approach &&
            game.Moves[^1].Route.Points.SequenceEqual([unit.Position!.Value]) &&
            game.Inputs.Count == 1, "新会话发布可达远怪后先接近该怪。");
        game.Monsters = new(nextCharacter, []);
        await controller.TickAsync(default);
        Check(nav.StartCalls == centerPlans + 1 && game.World.Position.Point == start.Point &&
            game.Inputs.Count == 1, "新会话无怪后回配置中心。");
    }

    internal static async Task FreeHuntStartsWhereEligibleMonstersAreAsync()
    {
        var local = FreeMonster("边界内可打", 13, 45);
        var settings = Settings with
        {
            Mode = HuntMode.Free, TargetAcquireDistance = 45,
            FreeHunt = new() { Start = new(Scope.Map, new(90, 0, 0)) }
        };

        foreach (var distance in new[] { 60, 150 })
        {
            var distant = FreeMonster("锁距外可打", 15, -distance);
            var game = FreeGame(distant);
            var nav = new FakeHuntNavigation();
            var bot = FreeBot(game, new Clock(), nav, settings);
            await bot.TickAsync(default);
            Check(nav.StartCalls == 0 && bot.State == HuntState.Approach &&
                game.Moves.Single().Route.Points[^1].X < 0 && game.Inputs.Count == 0,
                $"启动发现 {distance} 米外的可达怪时，先从当前位置接近。");
        }

        foreach (var needsDetour in new[] { false, true })
        {
            var game = FreeGame(local);
            var nav = new FakeHuntNavigation { Direct = (_, _) => !needsDetour };
            var bot = FreeBot(game, new Clock(), nav, settings);
            await bot.TickAsync(default);
            Check(nav.StartCalls == 0 && (needsDetour
                ? nav.LocalCalls.Single().Destinations.SequenceEqual([local.Position!.Value]) && game.Moves.Single().PreciseNavigation
                : game.FacedPoints.SequenceEqual([local.Position!.Value]) && game.Moves.Count == 0),
                "启动时锁怪距离边界的合格怪优先从当前位置开打，可直达或局部绕行。");
        }

        var low = FreeMonster("低三级", 12, 2);
        var claimed = FreeMonster("已归属", 15, 3) with { Tapped = true };
        var excluded = FreeMonster("被过滤", 15, 4);
        var unreachable = FreeMonster("附近但不可达", 15, 5);
        var unreachableFar = FreeMonster("远处但不可达", 15, -150);
        var noLocal = FreeGame(low, claimed, excluded, unreachable, unreachableFar);
        var blocked = new FakeHuntNavigation
        {
            Direct = (_, _) => false,
            Local = (_, _, _) => null
        };
        var fallback = FreeBot(noLocal, new Clock(), blocked, settings, [excluded.Name]);
        await fallback.TickAsync(default);
        Check(blocked.LocalCalls.SelectMany(call => call.Destinations).Distinct()
                .SequenceEqual([unreachable.Position!.Value, unreachableFar.Position!.Value]) && blocked.StartCalls == 1 &&
            noLocal.World.Position.Point == settings.FreeHunt.Start!.Point && noLocal.Inputs.Count == 0,
            "附近全被等级、归属、名单或可达性筛掉时，先 A* 回雷达起点。");

        var currentMap = FreeGame(local);
        var otherMap = new FakeHuntNavigation();
        var elsewhere = settings with { FreeHunt = new() { Start = new(530, new(90, 0, 0)) } };
        await FreeBot(currentMap, new Clock(), otherMap, elsewhere).TickAsync(default);
        Check(otherMap.StartCalls == 0 && currentMap.FacedPoints.SequenceEqual([local.Position!.Value]),
            "保存的起点在另一张地图时，当前地图的合格近怪仍可直接开打。");
    }

    internal static async Task FreeHuntReturnsToCenterAfterFailedSelectionAsync()
    {
        var target = FreeMonster("Tab 选不中的怪", 15, 92.4m);
        var center = new FreeHuntStart(Scope.Map, new(140, 0, 0));
        var game = FreeGame(target);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, TargetAcquireDistance = 100, FreeHunt = new() { Start = center }
        });

        await bot.TickAsync(default);
        for (var attempt = 2; attempt <= 4; attempt++)
        {
            clock.Advance(500);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == attempt && game.Moves.Count == 0, "满 60 秒前继续尝试原候选，包括第四次选怪。");
        }

        clock.Advance(58_499);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 5 && game.Moves.Count == 0, "第 59,999 毫秒仍可重试原候选。");

        clock.Advance(1);
        await bot.TickAsync(default);
        Check(game.Inputs.All(input => input == HuntInput.SelectEnemy) && game.Inputs.Count == 5 && game.Spells.Count == 0,
            "满 60 秒时结束原候选的选怪，即使上一次按键仍在等待回执。");
        Check(game.Moves.Count == 1 && game.Moves[0].PreciseNavigation &&
            game.Moves[0].Route.Points[^1] == center.Point && game.World.Position.Point == center.Point,
            "唯一候选选怪超时后，沿 A* 回配置中心。");
    }

    internal static async Task FreeHuntKeepsFightingWhileTargetsRemainAsync()
    {
        var first = FreeMonster("第一只怪", 15, 6);
        var second = FreeMonster("剩下的远怪", 15, -60);
        var center = new FreeHuntStart(Scope.Map, new(90, 0, 0));
        var game = FreeGame(first);
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, new Clock(), nav, Settings with
        {
            Mode = HuntMode.Free, EnableLoot = false, FreeHunt = new() { Start = center }
        });

        await bot.TickAsync(default);
        ConfirmTarget(game, first);
        await bot.TickAsync(default);
        game.World = game.World with { Target = game.World.Target with { Health = 0 } };
        game.Monsters = new(Scope, [second]);
        await bot.TickAsync(default);
        Check(nav.StartCalls == 0 && game.Moves.Single().Route.Points[^1].X < 0 && game.Inputs.Count == 1,
            "第一只怪死亡后，先接近锁距之外的第二只怪。");
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemy]) &&
            game.FacedPoints.Last() == second.Position, "进入锁距后才锁第二只怪。");
        ConfirmTarget(game, second);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(nav.StartCalls == 0 && game.Spells.Count == 2 && bot.State == HuntState.Fight,
            "确认第二只怪后，接近到技能射程并接着打。");
        game.World = game.World with { Target = game.World.Target with { Health = 0 } };
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        Check(nav.StartCalls == 1 && game.World.Position.Point == center.Point, "打完且快照为空才回中心。");
    }

    internal static async Task FreeHuntWaitsAndRescansAtCenterAsync()
    {
        var center = new FreeHuntStart(Scope.Map, new(90, 0, 0));
        var game = FreeGame();
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = center }
        });

        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.World.Position.Point == center.Point, "无怪时先到配置中心。");
        for (var scan = 0; scan < 3; scan++)
        {
            clock.Advance(3500);
            await bot.TickAsync(default);
        }

        Check(game.Moves.Count == 1 && game.World.Position.Point == center.Point && game.Inputs.Count == 0,
            "到中心后仍没有怪，留在中心继续等候并遍历。");

        var target = FreeMonster("中心附近新刷的怪", 15, 97);
        game.Monsters = new(Scope, [target]);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Single() == target.Position,
            "中心附近刷新合格怪后，按正常流程选怪。");
        ConfirmTarget(game, target);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.Count == 1 && bot.State == HuntState.Fight,
            "确认同一只怪后施放技能。");
    }

    internal static async Task FreeHuntReturnsAfterLeavingCenterAsync()
    {
        var center = new FreeHuntStart(Scope.Map, new(90, 0, 0));
        var target = FreeMonster("在中心遇到的怪", 15, 97);
        var game = FreeGame();
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, EnableLoot = false, FreeHunt = new() { Start = center }
        });

        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.World.Position.Point == center.Point, "本轮已经实际到达过中心。");
        game.Monsters = new(Scope, [target]);
        await bot.TickAsync(default);
        ConfirmTarget(game, target);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && game.Spells.Count == 1, "到过中心后确认目标并开打。");

        game.World = game.World with
        {
            Position = Position(new(105, 0, 0)), Target = game.World.Target with { Health = 0 }
        };
        game.Monsters = new(Scope, []);
        clock.Advance(3500);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.Moves[^1].PreciseNavigation &&
            game.Moves[^1].Route.Points[^1] == center.Point && game.World.Position.Point == center.Point,
            "离开中心打怪后，没怪时仍回同一个配置中心。");
    }

    internal static void LootRouteAroundObstruction(bool smooth = false)
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 40, 0, 40, 7), (17, 23, 13, 27, 7.9f)], (directory, cache) =>
        {
            using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance) { SmoothNavigation = smooth };
            var origin = new RoutePosition(34, new(-8, -20, 7), DateTimeOffset.UnixEpoch);
            var corpse = new HuntRoutePoint(-32, -20, 7);
            bool Visible(HuntRoutePoint from) => nav.HasClearShot(origin with { Point = from }, null, corpse, HuntLoot.CorpseRayHeight, default);
            Check(!Visible(origin.Point), "三维射线应被中间凸台遮挡");
            var route = nav.PlanLootApproach(origin, corpse, HuntMonsterObstacles.Empty,
                point => PathRecordingBuffer.Distance(point, corpse) <= 3 && Visible(point), default);
            Check(route is { Waypoints.Count: > 1 } && (route.SmoothGround != null) == smooth && Visible(route.Waypoints[^1]) &&
                route.Waypoints.Any(point => Math.Abs(point.Y + 20) > 6),
                "地面导航绕过障碍，并以视线畅通的尸体附近为终点");
            Check(nav.PlanLootApproach(origin, corpse, HuntMonsterObstacles.Empty, _ => false, default) is null,
                "不存在可交互落点时拒绝规划");
        });
    }

    internal static void FreeHuntReturnsFromNarrowGround()
    {
        // Keep the destination beyond the local collision grid, which can walk this strip directly.
        NavigationBundleTests.WithHuntPlatforms([(2, 350, 0, 40, 7), (0, 2, 19.5f, 20.5f, 7)], (directory, cache) =>
        {
            var scope = Scope with { Map = 34 };
            var center = new HuntRoutePoint(-330, -20, 7);
            var stopped = new HuntRoutePoint(-.95m, -20, 7);
            var game = FreeGame();
            game.World = game.World with { Session = scope, Position = new(scope.Map, center, DateTimeOffset.UnixEpoch) };
            game.Monsters = new(scope, []);
            var clock = new Clock();
            using var navigation = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance);
            var bot = FreeBot(game, clock, navigation, Settings with
            {
                Mode = HuntMode.Free, FreeHunt = new() { Start = new(scope.Map, center) }
            });
            bot.TickAsync(default).GetAwaiter().GetResult();

            var position = game.World.Position with { Point = stopped };
            game.World = game.World with { Position = position };
            Check(navigation.PlanStart(position, new(-20, -20, 7), default) is not null,
                "局部碰撞网格应能从窄地直接规划到附近的目标。");
            Check(navigation.PlanStart(position, center, default) is null, "窄地上的角色起点必须超出默认起点容差。");
            clock.Advance(3500);
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(game.Moves.Count == 1 && game.Moves[0].Route.Points.Count == 1 && game.Moves[0].ReachDistance == .30m &&
                PathRecordingBuffer.Distance(stopped, game.World.Position.Point) is > 1.2 and <= 2,
                "空闲回中心应先精确走到两码内有地面支撑的细网格落脚点。");

            clock.Advance(3500);
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(game.Moves.Count == 2 && PathRecordingBuffer.Distance(game.World.Position.Point, center) <= 2.25,
                "按短步后的正式坐标重新规划并回到中心。");

            Check(navigation.PlanStartRecovery(position with { Point = new(-.2m, -20, 7) }, [], default) is null,
                "窄地仍有支撑，但落脚点超过两码时维持原地。");
            Check(navigation.PlanStartRecovery(position with { Point = new(-.95m, -19, 7) }, [], default) is null,
                "即使细网格落脚点在两码内，脚下或途中缺少地面支撑也不可通行。");
            var wall = new RadarWall(new(-1.8m, -22, 7), new(-1.8m, -18, 7));
            var radar = new CloudNavigationRadarStore(71139, [new(scope.Map, 71139, [wall], [])]);
            using var blocked = new DmaHuntNavigation(() => directory, radar, new() { Enabled = true }, cache, NoOpAppLogger.Instance);
            Check(blocked.PlanStartRecovery(position, [], default) is null, "手绘障碍截断落脚短步时不可通行。");
        });
    }

    internal static async Task FreeHuntExplorationAsync(bool smooth = false)
    {
        var clock = new Clock();
        var game = FreeGame(FreeMonster("不合等级", 12, 3, aggressive: true));
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Free, StationaryRadius = 1, PathRadius = 1, SmoothNavigation = smooth,
            ReturnHomeWhenIdle = true, ReturnHomeAfterCombat = true, EnableLoot = false
        });
        if (smooth) nav.Local = (start, end, _) => GroundRoute(start, end) with { SmoothGround = SmoothExecutionTests.OpenFloor };
        await bot.TickAsync(default);
        Check((game.Moves.Single().TakeAvoidance != null) == smooth, "探索应随设置开启动态避障。");
        Check(bot.State == HuntState.Explore && nav.LocalCalls.Single().ProjectGround && game.Moves.Single().PreciseNavigation,
            "没有合格怪时主动走可达地面");
        var previous = game.World.Position.Point;
        await bot.TickAsync(default);
        var current = game.World.Position.Point;
        Check(previous != current && current != Start && nav.LocalCalls[^1].Position.Point == previous,
            "探索从当前位置往外推进，近期地点不立即折回");

        var reachable = FreeMonster("走路时发现", 15, current.X + 7) with { Position = current with { X = current.X + 7 } };
        var rotations = game.Moves.Count;
        game.OnMove = () =>
        {
            clock.Advance(750);
            game.Monsters = new(Scope, [reachable]);
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == rotations + 1 && game.World.Position.Point == current, "探索中发现合格怪立即中断移动");
        game.OnMove = null;
        await bot.TickAsync(default);
        Check(game.FacedPoints.Single() == reachable.Position, "探索中发现的目标走正常锁怪流程");
        game.World = game.World with { Target = new(reachable.Id, 100, true, false, reachable.Position, reachable.Level) };
        game.Combat = Frame(reachable.Id);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 1, "正确 GUID 的合格怪进入技能流程");

        game.World = game.World with { Target = new(reachable.Id, 0, false, false, reachable.Position) };
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Explore && game.Moves[^1].Route.Points[^1] != Start,
            "击杀结束从当前位置继续探索，不套用原地回中心");
    }

    internal static async Task FreeHuntRevalidatesTargetAsync()
    {
        var unit = FreeMonster("等级会变化", 15, 8);
        foreach (var scenario in new[] { "shift", "changed", "far", "session" })
        {
            var clock = new Clock();
            var tracking = FreeGame(unit);
            var controller = FreeBot(tracking, clock, new FakeHuntNavigation());
            var moving = unit with { Position = new(8, 2, 0) };
            tracking.OnFace = () =>
            {
                clock.Advance(180);
                tracking.Monsters = scenario switch
                {
                    "changed" => new(Scope, [moving with { Id = Guid.NewGuid() }]),
                    "far" => new(Scope, [moving with { Position = new(8, 4, 0) }]),
                    "session" => new(Scope with { Player = Guid.NewGuid() }, [moving]),
                    _ => new(Scope, [moving])
                };
            };
            await controller.TickAsync(default);
            Check(tracking.Faces == 1 && tracking.Spells.Count == 0 && (scenario == "shift"
                ? tracking.FacedPoints.Single() == moving.Position && tracking.Inputs.SequenceEqual([HuntInput.SelectEnemy])
                : tracking.LastFaceAllowed == false && tracking.Inputs.Count == 0), "pre-lock tracking " + scenario);
        }
        var game = FreeGame(unit);
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation());
        game.OnFace = () => game.Monsters = new(Scope, [unit with { Level = 18 }]);
        await bot.TickAsync(default);
        Check(game.Faces == 1 && game.Inputs.Count == 0, "转向后目标等级出界，不发送选怪键");

        game = FreeGame(unit);
        bot = FreeBot(game, new Clock(), new FakeHuntNavigation());
        await bot.TickAsync(default);
        var wrong = Guid.NewGuid();
        game.World = game.World with { Target = new(wrong, 100, true, false, unit.Position, 15) };
        game.Combat = Frame(wrong);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0, "Tab 选中其他合格单位也不能攻击");

        game.World = game.World with { Target = new(unit.Id, 100, true, false, unit.Position, 18) };
        game.Combat = Frame(unit.Id);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0, "同一 GUID 锁定后再次验证等级，超界不能开打");
    }

    internal static async Task FreeHuntDirectAndRouteBudgetAsync()
    {
        var wall = FreeMonster("绕行较短的怪", 15, 40);
        var direct = FreeMonster("直达但较远的怪", 15, 60);
        var far = Enumerable.Range(75, 24).Select(x => FreeMonster("远处怪", 15, x)).ToArray();
        var corner = new HuntRoutePoint(18, 10, 0);
        foreach (var lockDistance in new[] { 45, 65 })
        {
            var game = FreeGame([wall, direct, .. far]);
            var nav = new FakeHuntNavigation
            {
                Direct = (from, point) => from.Point != Start || point != wall.Position,
                Local = (start, point, _) => point == wall.Position
                    ? GroundRoute(start, point, 48) with { Waypoints = [corner, point] }
                    : GroundRoute(start, point)
            };
            var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = lockDistance };
            var bot = FreeBot(game, new Clock(), nav, settings);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 0 && game.Moves.Count == 1 && game.Moves[0].Route.Points[0] == corner,
                $"锁距为 {lockDistance} 米时仍选同一只绕行距离较短的怪。");
            Check(nav.LocalCalls.Sum(call => call.Destinations.Count) <= 4,
                "首批找到可达目标后，无需继续为明显更远的候选寻路。");
            await bot.TickAsync(default);
            Check(game.FacedPoints.Single() == wall.Position && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                "绕过障碍后，实际朝向并锁定较短路线的目标。");
        }
    }

    internal static async Task FreeHuntLocksChosenTargetAtConfiguredDistanceAsync()
    {
        foreach (var limit in new[] { 30, 45 })
        {
            var target = FreeMonster("待锁定的怪", 15, 60);
            var game = FreeGame(target);
            var clock = new Clock();
            var bot = FreeBot(game, clock, new FakeHuntNavigation(),
                Settings with { Mode = HuntMode.Free, TargetAcquireDistance = limit });
            var continuedOutside = false;
            var stoppedAtLimit = false;
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                clock.Advance(750);
                game.World = game.World with { Position = Position(new(60 - limit - .1m, 0, 0)) };
                continuedOutside = await keepMoving(game.World, token) && game.Inputs.Count == 0;
                if (!continuedOutside) return HuntMove.Interrupted;
                clock.Advance(750);
                game.World = game.World with { Position = Position(new(60 - limit, 0, 0)) };
                stoppedAtLimit = !await keepMoving(game.World, token) && game.Inputs.Count == 0;
                return stoppedAtLimit ? HuntMove.Interrupted : HuntMove.Arrived;
            };

            await bot.TickAsync(default);
            Check(continuedOutside && stoppedAtLimit, "锁距外 0.1 米继续接近，恰好到锁距时先停步。");
            game.FollowMovement = null;
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) &&
                game.FacedPoints.Single() == target.Position && game.Spells.Count == 0, "面向原候选后发锁怪键。");
            ConfirmTarget(game, target);
            await bot.TickAsync(default);
            if (game.Spells.Count == 0) await bot.TickAsync(default);
            Check(game.Spells.Count == 1 && bot.State == HuntState.Fight, "确认原候选后进入战斗。");
        }
    }

    internal static async Task FreeHuntMovingCandidateAsync()
    {
        var target = FreeMonster("巡逻怪", 15, 55);
        var closer = FreeMonster("路过的怪", 15, 24);
        var clock = new Clock();
        var game = FreeGame(target);
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 15 });
        game.OnMove = () =>
        {
            clock.Advance(750);
            game.World = game.World with { Position = Position(new(20, 0, 0)) };
            target = target with { Position = new(34, 0, 0) };
            game.Monsters = new(Scope, [closer, target]);
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.World.Position.Point.X == 20 && game.Inputs.Count == 0,
            "目标明显移动后停止走旧坐标");
        game.OnMove = null;
        await bot.TickAsync(default);
        Check(nav.LocalCalls.Count == 0 && nav.DirectCalls[^1].Destinations.SequenceEqual([target.Position!.Value]) &&
            game.FacedPoints.Single() == target.Position && game.Inputs.Count == 1,
            "用同一 GUID 的新坐标锁怪，途中出现更近的同类怪不打断");

        clock = new();
        game = FreeGame(target);
        nav = new();
        bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 15 });
        game.OnMove = () =>
        {
            clock.Advance(750);
            game.World = game.World with { Position = Position(new(21, 0, 0)) };
        };
        await bot.TickAsync(default);
        Check(game.World.Position.Point.X == 21 && nav.DirectCalls[^1].Destinations.Single() == target.Position &&
            game.Inputs.Count == 0, "接近途中进入锁怪范围且已直达时，提前终止移动");
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Inputs.Count == 1, "下一轮直接转向锁定");
    }

    internal static async Task FreeHuntReplansWhenCandidateMovesOverTwentyMetersAsync()
    {
        var target = FreeMonster("沿路移动的候选怪", 15, 55);
        var original = target.Position!.Value;
        var clock = new Clock();
        var game = FreeGame(target);
        var nav = new FakeHuntNavigation { Direct = (_, _) => false };
        var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 15 };
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, nav)
            { ApproachTimeoutRandom = new Random(42) };
        var movementDecisions = new List<bool>();

        game.FollowMovement = async (_, keepMoving, token) =>
        {
            foreach (var drift in new[] { 3m, 19.9m, 20m, 20.1m })
            {
                clock.Advance(750);
                target = target with { Position = original with { X = original.X + drift } };
                game.Monsters = new(Scope, [target]);
                var moving = await keepMoving(game.World, token);
                movementDecisions.Add(moving);
                if (!moving) break;
            }
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(movementDecisions.SequenceEqual([true, true, true, false]),
            $"目标累计位移为 3、19.9、20 米时继续走，20.1 米时停止。实际结果 {string.Join(", ", movementDecisions)}。");
        Check(nav.LocalCalls.Count == 1, "本次接近期间使用同一条路线。");

        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(nav.LocalCalls.Count == 2 && nav.LocalCalls[1].Destinations.SequenceEqual([target.Position!.Value]) &&
            game.Moves.Count == 2 && game.Inputs.Count == 0, "下一轮按同一候选怪的最新位置重新规划接近路线。");
    }

    internal static async Task FreeHuntSkipsPassiveRabbitAsync()
    {
        var rabbit = FreeMonster("兔子", 15, 4);
        var wolf = FreeMonster("蓬毛幼狼", 15, 16);
        var game = FreeGame(rabbit, wolf);
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation());
        await bot.TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([wolf.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            "被动兔子不应抢走正常打怪目标。");
        ConfirmTarget(game, wolf);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]), "确认同一只狼后正常开打。");

        foreach (var other in new[] { rabbit with { Name = "洞穴兔子" }, rabbit with { Aggressive = true } })
        {
            game = FreeGame(other, wolf);
            await FreeBot(game, new Clock(), new FakeHuntNavigation()).TickAsync(default);
            Check(game.FacedPoints.SequenceEqual([other.Position!.Value]), "不按子串或主动怪名称误过滤。");
        }
    }

    internal static async Task FreeHuntSelectionRetriesAsync()
    {
        foreach (var missing in new[] { false, true })
        {
            var first = FreeMonster("首选", 15, 5);
            var fallback = FreeMonster("备选", 15, 8);
            var wrong = FreeMonster("Tab 锁错", 15, 3);
            var game = FreeGame(first, fallback);
            var clock = new Clock();
            var nav = new FakeHuntNavigation();
            var bot = FreeBot(game, clock, nav);
            await bot.TickAsync(default);
            game.World = game.World with { Target = missing ? NoTarget : new(wrong.Id, 100, true, false, wrong.Position, 15) };
            game.Combat = Frame(wrong.Id);

            clock.Advance(200);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 1 && game.Spells.Count == 0, "等待选怪回执期间不重复按键或攻击");

            for (var attempt = 0; attempt < 3; attempt++)
            {
                clock.Advance(360);
                await bot.TickAsync(default);
            }
            Check(game.Inputs.Count == 4 && game.Spells.Count == 0 && nav.LocalCalls.Count == 0 &&
                game.FacedPoints.SequenceEqual(Enumerable.Repeat(first.Position!.Value, 4)),
                "前三次没锁准后第四次仍面向原候选，期间不对误锁的怪出手。");

            clock.Advance(9_000);
            game.Monsters = new(Scope, [first, fallback]);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 5 && game.FacedPoints.Last() == first.Position && game.Spells.Count == 0,
                "原候选选怪已超过 9 秒但仍在 60 秒内，继续锁同一只怪。");

            ConfirmTarget(game, first);
            await bot.TickAsync(default);
            Check(game.Spells.SequenceEqual([Opening.SpellId]), "后续尝试核对到原怪 GUID 后开始战斗。");
        }

        var selected = FreeMonster("已锁定的合格怪", 15, 7);
        var selectedGame = FreeGame(selected);
        selectedGame.World = selectedGame.World with { Target = new(selected.Id, 100, true, false, selected.Position, 15) };
        selectedGame.Combat = Frame(selected.Id);
        var selectedBot = FreeBot(selectedGame, new Clock(), new FakeHuntNavigation());
        await selectedBot.TickAsync(default);
        await selectedBot.TickAsync(default);
        Check(selectedGame.Inputs.Count == 0 && selectedGame.Spells.SequenceEqual([Opening.SpellId]),
            "当前选中的是复核过的目标时直接确认，避免再次按 Tab 把目标切走");
    }

    internal static async Task FreeHuntAbandonsUnavailableCandidateAsync()
    {
        foreach (var stalled in new[] { false, true })
        {
            var first = FreeMonster("接近中的怪", 15, 35);
            var fallback = FreeMonster("替补怪", 15, 10);
            var clock = new Clock();
            var game = FreeGame(first);
            var nav = new FakeHuntNavigation();
            var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 15 });
            game.OnMove = () =>
            {
                clock.Advance(stalled ? 15_100 : 750);
                game.Monsters = new(Scope, stalled ? [first, fallback] : [fallback]);
            };
            await bot.TickAsync(default);
            Check(game.World.Position.Point == Start && game.Inputs.Count == 0, "目标消失或接近无进展时，停止走旧路线");
            game.OnMove = null;
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && nav.LocalCalls.Count == (stalled ? 1 : 0) && game.FacedPoints.Single() == fallback.Position &&
                game.Inputs.Count == 1, "丢失或卡住的目标让位给其他合格怪");
        }
    }

    internal static async Task FreeHuntApproachUsesRandomProgressTimeoutAsync()
    {
        var random = new Random(42);
        var samples = Enumerable.Range(0, 10000).Select(_ => HuntController.SampleFreeApproachTimeoutMs(random)).ToArray();
        Check(samples.All(ms => ms is >= 1000 and <= 10000) &&
              samples.Count(ms => ms is >= 3000 and <= 5000) is >= 6500 and <= 7100 &&
              samples.Average() is >= 3950 and <= 4050,
            "接近时限应集中在 4000 毫秒附近，约 68% 落在 3000 至 5000 毫秒");

        var first = FreeMonster("接近中的怪", 15, 35);
        var fallback = FreeMonster("替补怪", 15, 10);
        var clock = new Clock();
        var game = FreeGame(first);
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 15 });
        int timeoutMs = 0;
        game.FollowMovement = (request, _, _) =>
        {
            timeoutMs = (int)request.PreciseProgressTimeout!.Value.TotalMilliseconds;
            return Task.FromResult(HuntMove.Interrupted);
        };
        await bot.TickAsync(default);

        clock.Advance(timeoutMs - 1);
        game.Monsters = new(Scope, [first, fallback]);
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            Check(timeoutMs is >= 1000 and <= 10000 && request.PreciseProgressTimeout == TimeSpan.FromMilliseconds(timeoutMs),
                "同一目标重试时沿用首次抽到的时限");
            Check(await keepMoving(game.World, token), "距超时还有一毫秒时继续接近");
            game.World = game.World with { Position = Position(Start with { X = Start.X + 0.5m }) };
            Check(await keepMoving(game.World, token), "挪动半码后重新计时");
            clock.Advance(timeoutMs - 1);
            Check(await keepMoving(game.World, token), "重新计时后距超时还有一毫秒时继续接近");
            clock.Advance(1);
            Check(!await keepMoving(game.World, token), "连续无进展达到时限时停止接近");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.Inputs.Count == 0, "进入下一轮时尚未超时，保留原候选");

        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.FacedPoints.Single() == fallback.Position && game.Inputs.Count == 1,
            "接近原候选超时后选择备选怪");
    }

    internal static async Task FreeHuntPreciseWalkWaitsForApproachTimeoutAsync()
    {
        var clock = new Clock();
        var game = FreeGame(FreeMonster("接近中的怪", 15, 35));
        var input = new RouteExecutionTests.SimulatedInput(0, 10);
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 15 });
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            using var motion = CancellationTokenSource.CreateLinkedTokenSource(token);
            var follower = new RouteFollower(async cancellation =>
            {
                if (input.Walking) clock.Advance((int)request.PreciseProgressTimeout!.Value.TotalMilliseconds);
                if (!await keepMoving(game.World, cancellation))
                {
                    motion.Cancel();
                    motion.Token.ThrowIfCancellationRequested();
                }
                return new(game.World.Position, new(input.Yaw, input.Pitch, clock.GetUtcNow()), false);
            }, input, clock: clock);
            try { await follower.ExecuteAsync(request, motion.Token); }
            catch (OperationCanceledException) when (motion.IsCancellationRequested && !token.IsCancellationRequested)
            {
                return HuntMove.Interrupted;
            }
            return HuntMove.Arrived;
        };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await bot.TickAsync(deadline.Token);
        Check(clock.GetTimestamp() is >= 1000 and <= 10000 && input.Starts == 1 && !input.Walking && game.Inputs.Count == 0,
            $"精确寻路应在达到时限时停止并松开 W，实际 {clock.GetTimestamp()} 毫秒。");
    }

    internal static async Task FreeHuntCloseWallDetourAsync()
    {
        var target = FreeMonster("近处墙后怪", 15, 12);
        var game = FreeGame(target);
        var clock = new Clock();
        var nav = new FakeHuntNavigation
        {
            Direct = (position, _) => position.Point.Y >= 5,
            Local = (start, point, _) => new(start.MapId, start.Point, [new(4, 5, 0), point], 18)
        };
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 15 });
        game.OnMove = () => clock.Advance(750);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 0 && game.Moves.Single().Route.Points[0] == new HuntRoutePoint(4, 5, 0),
            "距离虽近但隔墙时走 A* 拐点，途中仍被墙挡住不能提前锁怪");
        game.World = game.World with { Position = Position(new(4, 5, 0)) };
        await bot.TickAsync(default);
        Check(nav.LocalCalls.Count == 1 && game.Moves.Count == 1 && game.Inputs.Count == 1,
            "绕到墙边能直达后同一目标进入锁怪");
    }

    internal static async Task FreeHuntDetoursAndDeathAsync()
    {
        var unit = FreeMonster("半径外墙后怪", 15, 100);
        var clock = new Clock();
        var game = FreeGame(unit);
        var nav = new FakeHuntNavigation
        {
            Direct = (_, _) => false,
            Local = (position, target, exploring) => exploring ? GroundRoute(position, target) :
                new(position.MapId, position.Point, [new(20, 15, 0), new(100, 15, 0), target], 120)
        };
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, StationaryRadius = 1, PathRadius = 1 });
        await bot.TickAsync(default);
        Check(game.Moves is [{ PreciseNavigation: true }] && game.Moves[0].Route.Points.Count == 3 &&
            game.Moves[0].Route.Points[0] == new HuntRoutePoint(20, 15, 0) && game.Inputs.Count == 0,
            "没有中心半径限制，顺着墙后目标的 A* 航点接近");

        game.MoveOutcome = HuntMove.Died;
        await bot.TickAsync(default);
        Check(game.Releases == 1 && game.Inputs.Count == 0, "接近时死亡交给已有恢复流程");
        game.World = game.World with { Life = HuntLife.Dead };
        clock.Advance(610);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.ReleaseSpirit]), "自由打怪沿用释放灵魂流程");
        game.World = game.World with { Life = HuntLife.Alive };
        var moves = game.Moves.Count;
        await bot.TickAsync(default);
        Check(game.Moves.Count == moves && bot.State == HuntState.Acquire, "复活后可以从当前位置继续，无原地模式的回中心动作");
    }

    internal static void FreeUnitLevelSignatures()
    {
        const ulong unit = 0x12340000;
        var bytes = new Dictionary<uint, byte[]>
        {
            [0x287AC30] = Convert.FromHexString("0FB6813C1E0000C3"),
            [0x2793720] = Convert.FromHexString("8B8B3C1E000085C975068B8B381E0000")
        };
        var layout = WowUnitLevelLayout.Resolve((rva, _) => bytes[rva]);
        Check(layout is { BaseOffset: 0x1E38, OverrideOffset: 0x1E3C }, "从两个 71542 特征码提取字段");
        var fields = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(fields, 15);
        Check(layout.Read(unit, Read) == 15, "没有有效等级覆盖时取原始等级");
        BinaryPrimitives.WriteInt32LittleEndian(fields.AsSpan(4), 12);
        Check(layout.Read(unit, Read) == 12, "非零覆盖值优先");
        BinaryPrimitives.WriteInt32LittleEndian(fields, 0);
        Check(layout.Read(unit, Read) == 12, "有覆盖值时不依赖原始等级");
        BinaryPrimitives.WriteInt32LittleEndian(fields.AsSpan(4), -1);
        Check(Rejects(() => layout.Read(unit, Read)), "无效的等级字段不能进入业务");
        bytes[0x2793720][5] ^= 0xFF;
        Check(Rejects(() => WowUnitLevelLayout.Resolve((rva, _) => bytes[rva])), "错误版本指令不允许继续解析");

        byte[] Read(ulong address, int length)
        {
            Check(address == unit + 0x1E38 && length == 8, "两个字段读自同一个单位");
            return fields;
        }
        static bool Rejects(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return true; }
            return false;
        }
    }

    internal static async Task FreeHuntPartialLevelsAsync()
    {
        var original = FreeMonster("已发布怪", 17, 8, aggressive: true);
        var reader = new FakeReader
        {
            World = FrameWorld() with { PlayerLevel = 15, Target = new(original.Id, 80, true, false, original.Position, original.Level) },
            Monsters = new(new(Scope, [original]), true)
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        await provider.ReadWorldAsync(default);
        await provider.ReadMonstersAsync(default);

        reader.WorldComplete = false;
        reader.World = reader.World with { Position = Position(Point2), PlayerLevel = null,
            Target = reader.World.Target with { Level = null, Health = 30 } };
        var moved = original with { Position = Point3, Level = null, Aggressive = false };
        reader.Monsters = new(new(Scope, [moved]), false);
        var frame = await provider.ReadWorldAsync(default);
        var target = (await provider.ReadMonstersAsync(default)).Units.Single();
        Check(frame.Position.Point == Point2 && frame.PlayerLevel == 15 &&
            frame.Target is { Level: 17, Health: 30 }, "角色和同 GUID 目标短读继续发布有效字段");
        Check(target is { Level: 17, Aggressive: false } && target.Position == Point3, "怪物保留有效旧等级并更新新坐标和阵营");

        var replaced = original with { Id = Guid.NewGuid(), Level = null };
        reader.World = reader.World with { Target = new(replaced.Id, 75, true, false, replaced.Position) };
        reader.Monsters = new(new(Scope, [replaced]), false) { Removed = [original.Id] };
        Check((await provider.ReadWorldAsync(default)).Target.Level is null &&
            (await provider.ReadMonstersAsync(default)).Units.Single().Level is null, "更换 GUID 后不继承被移除单位的等级");

        var next = Scope with { Player = Guid.NewGuid() };
        reader.Scope = next;
        reader.World = reader.World with { Session = next, PlayerLevel = 20 };
        reader.Monsters = new(new(next, [original with { Level = null }]), false) { TraversalVerified = true };
        Check((await provider.ReadWorldAsync(default)).PlayerLevel == 20 &&
            (await provider.ReadMonstersAsync(default)).Units.Single().Level is null, "换角后旧角色和怪物等级不能跨会话");
    }

    private static NearbyMonster FreeMonster(string name, int? level, decimal x, bool aggressive = false) =>
        new(Guid.NewGuid(), 1, name, new(x, 0, 0), Level: level, Aggressive: aggressive);

    internal static async Task FreeHuntStopsAtReadySkillRangeAsync()
    {
        var monster = FreeMonster("近战射程验证", 15, 15);
        var game = FreeGame(monster);
        var nav = new FakeHuntNavigation();
        var corner = new HuntRoutePoint(2, 2, 0);
        nav.Local = (start, destination, _) => GroundRoute(start, destination) with { Waypoints = [corner, destination] };
        var settings = Settings with
        {
            Mode = HuntMode.Free,
            Skills = new() { Enabled = true, Priority = [new(2973, "猛禽一击")] }
        };
        var bot = FreeBot(game, new Clock(), nav, settings);
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(monster.Id, 100, true, false, monster.Position, monster.Level) };
        nav.Direct = (_, _) => false;
        game.Combat = Frame(monster.Id) with { Keys = ImmutableDictionary<uint, string?>.Empty, ApproachRange = 5 };
        game.OnMove = () =>
        {
            game.World = game.World with { Position = Position(new(10, 0, 0)) };
            game.Combat = game.Combat with { Keys = game.Combat.Keys.Add(2973, "D3"), ApproachRange = 3 };
        };
        await bot.TickAsync(default);
        var request = game.Moves.Single();
        Check(request.ReachDistance == .85m && request.PreciseNavigation &&
            request.Route.Points.SequenceEqual([corner, monster.Position!.Value]),
            "A* 保留精确航点，技能是否可用由战斗快照判定。");
        Check(game.World.Position.Point.X == 10, "键 3 已可施放时立即停步，即使另一个技能仍需要接近。");
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([2973u]) && game.Moves.Count == 1, "保持 5 米间距，直接施放猛禽一击。");

        var noForward = FreeGame(monster);
        var noForwardBot = FreeBot(noForward, new Clock(), new FakeHuntNavigation(), settings);
        await noForwardBot.TickAsync(default);
        noForward.World = noForward.World with
        {
            Position = Position(new(13, 0, 0)), Target = new(monster.Id, 100, true, false, monster.Position, monster.Level)
        };
        noForward.Combat = Frame(monster.Id) with { Keys = ImmutableDictionary<uint, string?>.Empty };
        await noForwardBot.TickAsync(default);
        Check(noForward.Moves.Count == 0 && noForward.Spells.Count == 0, "技能都不能施放且没有可接近射程时原地等待。");
    }

    internal static async Task LockedTargetTracksWhileWalkingAsync(bool smooth = false)
    {
        foreach (var clearShot in new[] { true, false })
        {
            var enemy = FreeMonster("横移目标", 15, 42);
            var game = FreeGame(enemy);
            var nav = new FakeHuntNavigation { ClearShot = clearShot };
            var bot = FreeBot(game, new Clock(), nav, Settings with
                { Mode = HuntMode.Free, SmartTargeting = false, SmoothNavigation = smooth });
            await bot.TickAsync(default);
            ConfirmTarget(game, enemy);
            var input = new RouteExecutionTests.SimulatedInput(0, 10);
            var steps = 0;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            game.FollowMovement = async (request, keepMoving, token) =>
            {
                using var motion = CancellationTokenSource.CreateLinkedTokenSource(token);
                var follower = new RouteFollower(async cancellation =>
                {
                    if (input.Walking) steps++;
                    var target = steps switch
                    {
                        < 2 => new HuntRoutePoint(42, 0, 0),
                        < 7 => new HuntRoutePoint(45, 4, 0),
                        _ => new HuntRoutePoint(48, 6, 0)
                    };
                    game.World = game.World with
                    {
                        Position = Position(new(steps, Math.Min(steps / 3m, 6), 0)),
                        Target = game.World.Target with { Position = target }
                    };
                    if (!await keepMoving(game.World, cancellation))
                    {
                        motion.Cancel();
                        motion.Token.ThrowIfCancellationRequested();
                    }
                    return new(game.World.Position, new(input.Yaw, input.Pitch, DateTimeOffset.UtcNow), false);
                }, input);
                try { await follower.ExecuteAsync(request, motion.Token); }
                catch (OperationCanceledException) when (motion.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    return HuntMove.Interrupted;
                }
                return HuntMove.Arrived;
            };
            await bot.TickAsync(deadline.Token);
            Check(steps == 18 && game.World.TargetDistance == 30 && game.Moves.Count == 1 &&
                input.Events.Where(e => e is "w-down" or "w-up").SequenceEqual(["w-down", "w-up"]) && !input.Walking,
                $"直锁={clearShot}，两次移动超过 3 码仍连续走到 30 码，实际步数 {steps}。");
            Check(input.Moves.Any(move => move.X != 0) && input.Yaw > 0, "按住 W 时朝横移后的目标修正方向。");
            await bot.TickAsync(deadline.Token);
            Check(game.Spells.SequenceEqual([Opening.SpellId]), "到 30 码停步后起手。");
        }
    }

    internal static async Task LockedTargetStopsOnUnsafeUpdateAsync(bool smooth = false)
    {
        foreach (var reason in new[] { "wall", "dead", "changed", "danger", "ground" })
        {
            var enemy = FreeMonster("移动目标", 15, 42);
            var game = FreeGame(enemy);
            var clock = new Clock();
            var nav = new FakeHuntNavigation { ClearShot = reason != "ground" };
            var bot = FreeBot(game, clock, nav, Settings with
                { Mode = HuntMode.Free, SmartTargeting = false, SmoothNavigation = smooth });
            await bot.TickAsync(default);
            ConfirmTarget(game, enemy);
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                Check(await keepMoving(game.World, token), "锁定目标后可直行。");
                if (reason == "ground") nav.Direct = (_, _) => false;
                var moved = game.World.Target with { Position = new(43, 5, 0) };
                if (reason == "wall") game.DirectMovementClear = false;
                if (reason == "dead") moved = moved with { Health = 0 };
                if (reason == "changed") moved = moved with { Id = Guid.NewGuid() };
                if (reason == "danger")
                {
                    game.Monsters = new(Scope, [enemy, EliteAt(new(16, 2, 0))]);
                    clock.Advance(1000);
                }
                Check(!await keepMoving(game.World with { Target = moved }, token), $"追击中应停步 {reason}");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Moves.Single().SmoothPursuit == smooth && game.Spells.Count == 0, $"停止追击后不发技能 {reason}");
        }
    }

    internal static async Task FreeHuntContinuousApproachAsync(bool moving, bool smooth = false)
    {
        var clock = new Clock();
        var monster = FreeMonster("射程边缘", 15, 39);
        var game = FreeGame(monster);
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, SmartTargeting = false, SmoothNavigation = smooth });
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "测试先锁定射程外的怪物。");
        game.World = game.World with { Target = new(monster.Id, 80, true, false, monster.Position, 15) };
        var outOfRange = Frame(monster.Id) with { Keys = ImmutableDictionary<uint, string?>.Empty, ApproachRange = 35 };
        var ready = outOfRange with { Keys = outOfRange.Keys.Add(Opening.SpellId, "D1"), ApproachRange = null };
        var confirmed = Frame(monster.Id, 120, Opening.SpellId) with
        {
            Keys = ImmutableDictionary<uint, string?>.Empty, GlobalCooldown = true
        };
        game.Combat = outOfRange;
        var input = new RouteExecutionTests.SimulatedInput(0, 10);
        game.OnCast = _ => input.Events.Add(input.Walking ? "cast-while-walking" : "cast-standing");
        var player = Start;
        var target = monster.Position!.Value;
        nav.Direct = (_, _) => false;
        nav.Local = (start, destination, _) => GroundRoute(start, destination) with
        {
            SmoothGround = smooth ? SmoothExecutionTests.OpenFloor : null,
            // Simulate an A* endpoint projected a few units nearer than the actual target.
            Waypoints = moving && start.Point.X < 3 ? [new(3, 0, 0), destination with { X = destination.X - 4 }] :
                [destination with { X = destination.X - 4 }]
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var interrupted = false;
            using var motion = CancellationTokenSource.CreateLinkedTokenSource(token);
            var follower = new RouteFollower(async cancellation =>
            {
                if (input.Walking)
                {
                    player = player with { X = player.X + 1 };
                    if (moving && player.X == 2) target = target with { X = target.X + 21 };
                    clock.Advance(1800);
                }
                game.World = game.World with { Position = Position(player), Target = game.World.Target with { Position = target } };
                game.Combat = target.X - player.X < 35 ? game.Spells.Count == 0 ? ready : confirmed : outOfRange;
                if (!await keepMoving(game.World with { ForwardYaw = input.Walking ? input.Yaw : null }, cancellation))
                {
                    interrupted = true;
                    motion.Cancel();
                    motion.Token.ThrowIfCancellationRequested();
                }
                return new(game.World.Position, new(input.Yaw, input.Pitch, DateTimeOffset.UtcNow), false);
            }, input);
            try { await follower.ExecuteAsync(request, motion.Token); }
            catch (OperationCanceledException) when (interrupted) { return HuntMove.Interrupted; }
            return HuntMove.Arrived;
        };

        await bot.TickAsync(deadline.Token);
        await bot.TickAsync(deadline.Token);
        Check(game.Spells.SequenceEqual([Opening.SpellId]) && game.Moves.Count == 1 &&
            input.Events.Where(item => item is "w-down" or "w-up" or "cast-while-walking" or "cast-standing")
                .SequenceEqual(["w-down", "cast-while-walking", "w-up"]) &&
            target.X - player.X == 30 && !input.Walking, "锁怪后只按住一次 W，进入 30 码发起手再松键。");
        Check(game.Moves.Single().CombatApproach && game.Moves.Single().SmoothPursuit == smooth, "追击必须遵循账号移动设置。");
        if (moving)
            Check(nav.LocalCalls.Any(call => call.Destinations.Contains(target)), "用移动后的位置更新路线。");
    }

    private static Fake FreeGame(params NearbyMonster[] units) =>
        new() { World = FrameWorld() with { PlayerLevel = 15 }, Monsters = new(Scope, units) };

    private static HuntController FreeBot(Fake game, Clock clock, IHuntNavigation nav,
        AccountAutomationSettings? settings = null, IReadOnlyList<string>? excluded = null) =>
        new(settings ?? Settings with { Mode = HuntMode.Free }, game, NoOpAppLogger.Instance, excluded ?? [], [], clock, nav);

    private static CoordinateRoute GroundRoute(RoutePosition position, HuntRoutePoint target, double? length = null) =>
        new(position.MapId, position.Point, [target], length ?? RouteFollower.Distance(position.Point, target));

    internal sealed class FakeHuntNavigation : IHuntNavigation
    {
        public ITaxiDirectory? Taxis { get; init; }
        internal int StartCalls;
        internal int RecoveryCalls;
        internal Func<RoutePosition, HuntRoutePoint, CoordinateRoute?> Start = (position, target) => GroundRoute(position, target);
        internal Action<CancellationToken>? BeforeNear;
        internal Func<RoutePosition, HuntRoutePoint, double, CoordinateRoute?>? Near;
        internal Action<RoutePosition, CancellationToken>? TravelProbe;
        internal Action<HuntRoutePoint, bool>? TransferProbe;
        internal Func<RoutePosition, HuntRoutePoint, double, CoordinateRoute?>? MaintenanceLeg;
        internal Func<RoutePosition, HuntRoutePoint?, IReadOnlyCollection<HuntRoutePoint>, CoordinateRoute?>? Recover;
        internal Func<RoutePosition, HuntRoutePoint, HuntMonsterObstacles?, CoordinateRoute?>? RecoverSide;
        internal Func<RoutePosition, HuntRoutePoint, bool> Direct = (_, _) => true;
        internal GroundTrace? ApproachTrace { get; init; }
        public GroundTrace? OpenPursuitTrace(RoutePosition start, HuntRoutePoint target, CancellationToken token) =>
            ApproachTrace;
        internal Func<RoutePosition, HuntRoutePoint, bool> ClearLoot = (_, _) => true;
        internal bool ClearShot { get; set; }
        internal bool AttackVisible = true;
        internal Func<RoutePosition, bool>? VisibleFrom;
        internal bool MissingGeometry;
        public AttackSight CheckAttackSight(RoutePosition origin, HuntRoutePoint target, CancellationToken token) =>
            MissingGeometry ? AttackSight.Unavailable : (VisibleFrom?.Invoke(origin) ?? AttackVisible) ? AttackSight.Clear : AttackSight.Blocked;
        public bool HasClearShot(RoutePosition origin, CameraProjection? camera, HuntRoutePoint target, decimal height,
            CancellationToken token) => height == HuntLoot.CorpseRayHeight ? ClearLoot(origin, target) : ClearShot;
        internal bool OutsideWalkableGround;
        internal int EscapeCalls;
        public EscapeStep? PlanEscape(RoutePosition start, HuntRoutePoint? goal, HuntEscape memory,
            HuntMonsterObstacles obstacles, CancellationToken token)
        {
            EscapeCalls++;
            return memory.Previous(start.Point) is { } previous ? new(previous, EscapeKind.Trail) : null;
        }
        public bool IsOutsideWalkableGround(RoutePosition position, CancellationToken token) => OutsideWalkableGround;
        internal Func<RoutePosition, HuntRoutePoint, bool, CoordinateRoute?> Local =
            (position, target, _) => GroundRoute(position, target);
        internal readonly List<(RoutePosition Position, IReadOnlyList<HuntRoutePoint> Destinations, bool ProjectGround)> LocalCalls = [];
        internal readonly List<(RoutePosition Position, IReadOnlyList<HuntRoutePoint> Destinations)> DirectCalls = [];
        internal readonly List<HuntMonsterObstacles?> NearObstacles = [];

        public CoordinateRoute? PlanStart(RoutePosition start, HuntRoutePoint destination, CancellationToken token,
            HuntMonsterObstacles? monsterObstacles = null)
        {
            token.ThrowIfCancellationRequested();
            StartCalls++;
            return Start(start, destination);
        }

        public CoordinateRoute? PlanNear(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token,
            HuntMonsterObstacles? monsterObstacles = null)
        {
            NearObstacles.Add(monsterObstacles);
            BeforeNear?.Invoke(token);
            if (Near is null) return PlanStart(start, destination, token);
            token.ThrowIfCancellationRequested();
            StartCalls++;
            return Near(start, destination, reach);
        }

        public CoordinateRoute? PlanTravelLeg(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token,
            HuntMonsterObstacles? monsterObstacles = null)
            => PlanArrival(start, destination, RouteArrival.Ground(reach), token, monsterObstacles);

        public CoordinateRoute? PlanArrival(RoutePosition start, HuntRoutePoint destination, RouteArrival arrival, CancellationToken token,
            HuntMonsterObstacles? monsterObstacles = null, bool taxiLeg = false)
        {
            token.ThrowIfCancellationRequested();
            TransferProbe?.Invoke(destination, taxiLeg);
            TravelProbe?.Invoke(start, token);
            return MaintenanceLeg is null ? PlanNear(start, destination, arrival.Radius, token, monsterObstacles) :
                MaintenanceLeg(start, destination, arrival.Radius);
        }

        public CoordinateRoute? PlanRecovery(RoutePosition start, HuntRoutePoint? goal, IReadOnlyCollection<HuntRoutePoint> tried,
            CancellationToken token, HuntMonsterObstacles? monsterObstacles = null)
        {
            token.ThrowIfCancellationRequested();
            RecoveryCalls++;
            return Recover?.Invoke(start, goal, tried);
        }

        public CoordinateRoute? PlanBlockedSideStep(RoutePosition start, HuntRoutePoint blocked, CancellationToken token,
            HuntMonsterObstacles? monsterObstacles = null, bool preferLeft = false)
        {
            token.ThrowIfCancellationRequested();
            SideStepPreferences.Add(preferLeft);
            return RecoverSide?.Invoke(start, blocked, monsterObstacles);
        }

        public List<bool> SideStepPreferences { get; } = [];

        public IReadOnlyList<CoordinateRoute?> PlanLocal(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations,
            bool projectGround, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null)
        {
            token.ThrowIfCancellationRequested();
            LocalCalls.Add((start, destinations.ToArray(), projectGround));
            return destinations.Select(destination => Local(start, destination, projectGround)).ToArray();
        }

        public int FindDirect(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            DirectCalls.Add((start, destinations.ToArray()));
            for (var index = 0; index < destinations.Count; index++)
                if (Direct(start, destinations[index])) return index;
            return -1;
        }
    }
}
