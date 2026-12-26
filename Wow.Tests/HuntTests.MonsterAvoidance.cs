using System.Text.Json;
using System.Text.Json.Nodes;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task CustomDangerSettingsRecheckAttackAsync()
    {
        var target = GroupMonster("将要攻击的怪", new(25, 0, 0)) with { Level = 33, Aggressive = false };
        var danger = GroupMonster("高两级主动怪", new(70, 0, 5)) with { Level = 35 };
        var safe = GroupMonster("圈外怪", new(0, -30, 0)) with { Level = 33, Aggressive = false };
        var game = FreeGame(target, safe);
        game.World = game.World with { PlayerLevel = 33 };
        var settings = Settings with { Mode = HuntMode.Free };
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), ReadAvoidance(settings, """
            {"dangerRadius":45,"floorTolerance":6,"dangerLevelDifference":2}
            """));
        await bot.TickAsync(default);
        Check(game.FacedPoints.Single() == target.Position, "没有危险怪时先选择最近目标。");
        ConfirmTarget(game, target);
        game.Combat = Frame(target.Id);
        game.OnFace = () => game.Monsters = new(Scope, [target, danger, safe]);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0, "发攻击键前须采用自定义的危险半径、高差和等级差。");
        game.OnFace = null;
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == safe.Position, "下一轮按同一套配置过滤危险圈内的目标。");
    }

    internal static async Task CustomGroupSettingsFilterTargetsAsync()
    {
        var first = GroupMonster("第一只", new(20, 0, 0));
        var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 100 };
        foreach (var (distance, height, grouped) in new[] { (19m, 4m, true), (20m, 4m, false), (19m, 4.1m, false) })
        {
            var second = GroupMonster("第二只", new(20 + distance, 0, height));
            var game = FreeGame(first, second);
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), ReadAvoidance(settings, """
                {"groupDistance":20,"groupHeightTolerance":4}
                """));
            await bot.TickAsync(default);
            Check(grouped ? game.Inputs.Count == 0 : game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                $"水平距离 {distance}、高差 {height} 按自定义抱团边界判断。");
        }
    }

    internal static async Task CustomLowAggressorRadiusAsync()
    {
        var (game, original, _) = LowAggressorScenario(18, aggressive: true);
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), ReadAvoidance(Settings with { Mode = HuntMode.Free }, """
            {"lowAggressorRadius":12}
            """));
        await bot.TickAsync(default);
        Check(game.FacedPoints.Single() == original.Position, "低等级主动怪在自定义先清范围之外时选择原目标。");
    }

    internal static void CustomAvoidanceVolumesMatchGroundNavigation()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 150, 0, 100, 7)], (directory, cache) =>
        {
            var origin = new HuntRoutePoint(-10, -48, 7);
            var goal = new HuntRoutePoint(-130, -48, 7);
            var first = GroupMonster("主动怪一", new(-54, -48, 3));
            var second = GroupMonster("主动怪二", new(-73, -48, 3));
            var elite = EliteAt(new(-95, -82, 3));
            var avoidance = ReadAvoidance(Settings, """
                {"dangerRadius":12,"groupDistance":30,"groupRadius":12,"floorTolerance":5}
                """).EffectiveMonsterAvoidance;
            var obstacles = HuntMonsterObstacles.From([first, second, elite], settings: avoidance);
            Check(obstacles.Circles.Count(circle => circle.IsDanger) == 1 &&
                obstacles.Circles.All(circle => circle.Radius == 12 && circle.HalfHeight == 5),
                "抱团半径与危险半径相同时，障碍仍保留各自类型和高差。");
            Check(obstacles.Blocks(origin, goal) && !obstacles.BlocksDanger(origin, goal),
                "高差在自定义范围内时抱团圈拦路，普通抱团圈不变成危险圈。");
            Check(!obstacles.Blocks(origin with { Z = 8.01m }, goal with { Z = 8.01m }),
                "超出自定义高差后，怪圈不影响这一层。");

            using var navigation = GroupNavigation(directory, cache);
            var route = navigation.PlanNear(new(34, origin, Now), goal, 1, default, obstacles);
            Check(route is { Waypoints.Count: > 1 } && !obstacles.Blocks(route),
                "实际地面寻路使用同一个抱团避让半径和高差。");

            var overlapping = HuntMonsterObstacles.From([first with { Rank = MonsterRank.Elite }, second],
                settings: avoidance with { DangerRadius = 4 });
            var groupOnly = new HuntRoutePoint(-54, -40, 7);
            Check(overlapping.Blocks(groupOnly, groupOnly) && !overlapping.CoversDanger(groupOnly),
                "主动精英也属于抱团且抱团圈更大时，仍保留两种范围。");
        });
    }

    private static AccountAutomationSettings ReadAvoidance(AccountAutomationSettings settings, string avoidance)
    {
        var json = JsonSerializer.SerializeToNode(settings, CloudPlanSettings.Json)!.AsObject();
        json["monsterAvoidance"] = JsonNode.Parse(avoidance);
        return json.Deserialize<AccountAutomationSettings>(CloudPlanSettings.Json)!.Normalize();
    }
}
