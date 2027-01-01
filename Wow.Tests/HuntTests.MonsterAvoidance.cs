using System.Collections.Immutable;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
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

    private sealed partial class FakeReader : IWowPlayerSource
    {
        internal SkillObservation<NearbyPlayers>? Players;
        internal Func<SkillObservation<NearbyPlayers>>? PlayerRead;
        public SkillObservation<NearbyPlayers> ObservePlayers(SkillGameSession session, CancellationToken token) =>
            PlayerRead?.Invoke() ?? Players ?? throw new IOException();
    }

    internal static async Task PlayerPositionsAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var reader = new FakeReader();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var empty = new NearbyPlayers(Scope, ImmutableDictionary<Guid, float>.Empty);
        NearbyPlayers Sample(Guid id, int x) => empty with
        {
            Positions = empty.Positions.Add(id, new(x, 0, 0)), Distances = empty.Distances.Add(id, x)
        };
        async Task<ImmutableDictionary<Guid, HuntRoutePoint>> Read() =>
            (await provider.ReadHuntWorldPublicationAsync(deadline.Token, true)).Value.OtherPlayers;
        reader.Players = new(Sample(a, 10), true);
        Check((await Read())[a].X == 10, "挂机快照应提供其他玩家坐标");
        var input = new RecordingInput();
        var game = new DmaHuntSession(provider, input, input, includePlayers: true);
        reader.PlayerRead = () => throw new InvalidOperationException("有效玩家发布不应重复扫描");
        Check((await game.ReadWorldAsync(deadline.Token)).OtherPlayers[a].X == 10, "连续挂机读取复用近期玩家发布");
        reader.WorldRead = () => throw new InvalidOperationException("整备位置不能查询选怪等级");
        reader.ServiceWorldRead = () => new(reader.World with { PlayerLevel = null }, true);
        var serviceWorld = await game.ReadServiceWorldAsync(deadline.Token);
        Check(serviceWorld.OtherPlayers.IsEmpty && serviceWorld.PlayerLevel is null, "整备位置复核不依赖玩家分布或等级");
        reader.WorldRead = null;
        reader.PlayerRead = null;
        reader.Players = new(Sample(b, 20), false);
        Check((await Read()).Count == 2, "部分玩家列表按身份合并");
        reader.Players = new(Sample(a, 30), false);
        Check((await Read())[a].X == 30, "移动更新同一玩家的位置");
        reader.Players = null;
        Check((await Read()).Count == 2, "短读保留已发布的坐标");
        reader.Players = new(empty, true);
        Check((await Read()).IsEmpty, "完整空表清除已离开的玩家");
    }

    private sealed partial class Fake
    {
        internal readonly List<string> StealthKeys = [];
        public Task<bool> ToggleStealthAsync(string key, CancellationToken token)
        {
            StealthKeys.Add(key);
            return Task.FromResult(true);
        }
    }

    internal static async Task RogueRevealBeforeAttackAsync()
    {
        var page = WowSkillReader.CatalogPage(7, rogue: true, includePet: false);
        Check(page == 1 && WowSkillReader.CatalogPage(7, false, false) == 7 &&
            WowSkillReader.CatalogPage(2, true, false) == 2 && WowSkillReader.CatalogPage(7, true, true) == 7,
            "只有盗贼启动时从潜行页映射普通页。");
        Check(WowSkillReader.DisplayedSlot(1, 7, page) == 73 && WowSkillReader.DisplayedSlot(12, 7, page) == 84 &&
            WowSkillReader.DisplayedSlot(50, 7, page) == 50 && WowSkillReader.DisplayedSlot(1, 1, 1) == 1,
            "潜行页读取实际显示的同一按钮，侧栏和普通页不变。");
        var catalog = new SkillCatalog(page, [new(1752, "邪恶攻击", false), new(1784, "潜行", false)], [
            new(1, false, SkillBarActionKind.Spell, 1752, ["D1"]),
            new(2, false, SkillBarActionKind.Spell, 1784, ["F8"]),
            new(73, false, SkillBarActionKind.Spell, 1784, ["D1"])]);
        var bindings = StartupBindingSnapshot.Confirm(catalog, []);
        var plan = Wow.Application.Skills.StartupSkillConfiguration.ForClass(Settings with
        {
            PlayerStrategy = NearbyPlayerStrategy.AvoidCompetition,
            Skills = new() { Enabled = true, OpeningEnabled = true, Opening = [new(1784, "潜行")] }
        }, 4, catalog with { StartupRanks = bindings.ResolveRankCandidates(catalog.Learned) });
        Check(bindings.StealthKey() == "F8" && plan.Skills.Priority.Select(s => s.SpellId).SequenceEqual([1752u]) &&
            plan.Skills.Opening.Count == 0, "保留普通栏攻击技能，单独缓存潜行键。");

        var game = FreeGame();
        var id = Guid.NewGuid();
        SetMeleeTestTarget(game, id, new(20, 0, 0));
        game.World = game.World with { StealthKey = "F8" };
        game.Combat = Frame(id) with
        {
            Rogue = new(105, 105, 0, 100, 100, false) { Stealthed = true }, CombatPageBlocked = true,
            Keys = ImmutableDictionary<uint, string?>.Empty.Add(2764, "D4"),
            OpeningSkills = ImmutableDictionary<uint, OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready)),
            ApproachRange = 4.5f
        };
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), plan with
        {
            Mode = HuntMode.Free, Skills = plan.Skills with { OpeningEnabled = true, Opening = [new(2764, "投掷")] }
        });
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.StealthKeys.SequenceEqual(["F8"]) && game.Spells.Count == 0, "自卫先现身，等待期间不连按、不释放技能。");
        game.Combat = game.Combat with { Rogue = game.Combat.Rogue! with { Stealthed = false } };
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0 && game.StealthKeys.Count == 1, "潜行消失但仍未切回普通动作页时不能施法。");
        game.Combat = game.Combat with { CombatPageBlocked = false };
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([2764u]) && game.StealthKeys.Count == 1, "恢复普通动作页后正常起手。");
    }

    internal static async Task StartupStealthAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = stop.Token;
        var reader = new FakeReader { Startup = new(new(1, [], [
            new(1, false, SkillBarActionKind.Spell, 1787, ["F8"])]), true) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input, useStartupStealth: true);
        var game = new DmaHuntSession(provider, input, input);
        await provider.ReadStartupCatalogAsync(token);
        reader.Startup = new(new(1, [], [new(1, false, SkillBarActionKind.Spell, 1787, ["F9"])]), true);
        for (var i = 0; i < 2; i++)
        {
            var frame = await game.ReadWorldAsync(token);
            Check(frame.StealthKey == "F8" && await game.ToggleStealthAsync(frame.StealthKey, token),
                "使用初始化时的高等级潜行映射。");
        }
        Check(input.Keys.SequenceEqual(["F8", "F8"]) && reader.StartupReads == 1, "隐身、现身不回读键位或状态。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = reader.World with { Session = reader.Scope };
        Check((await game.ReadWorldAsync(token)).StealthKey == "F9" && reader.StartupReads == 2, "新会话独立初始化。");
    }

    internal static async Task StealthPatrolAsync()
    {
        var legacy = JsonSerializer.Deserialize<AccountAutomationSettings>("""{"LogoutNearPlayers":true,"PlayerRadius":87}""")!;
        Check(legacy.Normalize() is { PlayerStrategy: NearbyPlayerStrategy.Logout, PlayerRadius: 87 }, "保留旧账号的小退半径和策略。");
        var settings = Settings with { Mode = HuntMode.Free, PlayerStrategy = NearbyPlayerStrategy.RogueStealth, PlayerRadius = 60 };
        var enemy = GroupMonster("远怪", new(25, 0, 0)) with { Aggressive = false };
        var game = FreeGame(enemy);
        var clock = new Clock();
        var first = Guid.NewGuid();
        game.World = game.World with { OtherPlayers = game.World.OtherPlayers.Add(first, new(-60, 0, 0)),
            StealthKey = "F8", PlayerInCombat = true };
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), settings);
        await bot.TickAsync(default);
        Check(game.StealthKeys.SequenceEqual(["F8"]) && !game.FacedPoints.Contains(enemy.Position!.Value),
            "有人进入时直接按启动键，不主动选怪。");
        game.World = game.World with { OtherPlayers = game.World.OtherPlayers.Add(Guid.NewGuid(), Start), PlayerInCombat = false };
        await bot.TickAsync(default);
        game.World = game.World with { OtherPlayers = game.World.OtherPlayers.Remove(first) };
        await bot.TickAsync(default);
        Check(game.StealthKeys.Count == 1, "范围内持续有人不重复按。");
        game.World = game.World with { OtherPlayers = game.World.OtherPlayers.Clear() };
        await bot.TickAsync(default);
        Check(game.StealthKeys.SequenceEqual(["F8", "F8"]) && game.FacedPoints.Contains(enemy.Position!.Value),
            "最后一人离开后按同一个键现身并恢复选怪。");

        var unbound = FreeGame(enemy);
        unbound.World = unbound.World with { OtherPlayers = unbound.World.OtherPlayers.Add(first, Start) };
        await FreeBot(unbound, clock, new FakeHuntNavigation(), settings).TickAsync(default);
        Check(unbound.StealthKeys.Count == 0 && !unbound.FacedPoints.Contains(enemy.Position!.Value),
            "启动未绑定时不猜按键，仍避免主动开怪。");

        var patrol = FreeGame();
        patrol.World = patrol.World with { Position = Position(Point1), OtherPlayers = patrol.World.OtherPlayers.Add(Guid.NewGuid(), Start), StealthKey = "F8" };
        var route = new HuntRouteSettings { MapId = Scope.Map, Points = [Point1, Point2, Point3], Loop = true };
        var walker = FreeBot(patrol, clock, new FakeHuntNavigation(), settings with
        {
            Mode = HuntMode.Path, HuntRoute = route,
            HuntAreas = [new(new(1, Point1), 5), new(new(1, Point2), 5), new(new(1, Point3), 5)]
        });
        for (var i = 0; i < 4; i++)
        {
            await walker.TickAsync(default);
            clock.Advance(500);
        }
        Check(patrol.Moves.Count > 0 && patrol.StealthKeys.SequenceEqual(["F8"]), "潜行时沿路线走，不重复按键。");
    }

    internal static async Task AvoidCompetitionAsync()
    {
        var first = GroupMonster("近怪", new(25, 0, 0)) with { Aggressive = false };
        var second = GroupMonster("远怪", new(0, -30, 0)) with { Aggressive = false };
        var settings = Settings with { Mode = HuntMode.Free, PlayerStrategy = NearbyPlayerStrategy.AvoidCompetition, PlayerRadius = 60 };
        foreach (var (enabled, radius, height, skip) in new[]
            { (true, 60, 3m, true), (true, 59, 0m, false), (true, 60, 3.1m, false), (false, 60, 0m, false) })
        {
            var game = FreeGame(first, second);
            game.World = game.World with { OtherPlayers = game.World.OtherPlayers
                .Add(Scope.Player, new(0, 0, 0)).Add(Guid.NewGuid(), new(85, 0, height)) };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), settings with
                { PlayerStrategy = enabled ? NearbyPlayerStrategy.AvoidCompetition : NearbyPlayerStrategy.None, PlayerRadius = radius });
            await bot.TickAsync(default);
            Check(game.FacedPoints.Single() == (skip ? second : first).Position, "按玩家到怪物的水平距离和高差过滤。");
        }

        var defending = FreeGame(first with { Target = Scope.Player });
        defending.World = defending.World with { OtherPlayers = defending.World.OtherPlayers.Add(Guid.NewGuid(), new(25, 0, 0)) };
        await FreeBot(defending, new Clock(), new FakeHuntNavigation(), settings).TickAsync(default);
        Check(defending.FacedPoints.Single() == first.Position, "自卫不受玩家半径限制。");

        var moving = FreeGame(first, second);
        var controller = FreeBot(moving, new Clock(), new FakeHuntNavigation(), settings);
        await controller.TickAsync(default);
        ConfirmTarget(moving, first);
        moving.World = moving.World with { OtherPlayers = moving.World.OtherPlayers.Add(Guid.NewGuid(), new(85, 0, 0)) };
        await controller.TickAsync(default);
        Check(moving.Spells.Count == 0 && moving.FacedPoints.Last() == second.Position, "玩家靠近时放弃未开打的目标。");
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
        var (disabled, target, _) = LowAggressorScenario(18, aggressive: true);
        await FreeBot(disabled, new Clock(), new FakeHuntNavigation(), ReadAvoidance(Settings with { Mode = HuntMode.Free },
            """{"lowAggressorPriority":false}""")).TickAsync(default);
        Check(disabled.FacedPoints.Single() == target.Position, "关闭先清时直接选择原目标。");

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
            var groupsOnly = HuntMonsterObstacles.From([first, second, elite], settings:
                ReadAvoidance(Settings, """{"dangerAvoidance":false,"groupDistance":30}""").EffectiveMonsterAvoidance);
            Check(groupsOnly.Contains(first.Id) && !groupsOnly.Circles.Any(c => c.IsDanger), "关闭危险怪避让仍避让抱团怪。");
            var dangerOnly = HuntMonsterObstacles.From([first, second, elite], settings:
                ReadAvoidance(Settings, """{"groupAvoidance":false,"groupDistance":30}""").EffectiveMonsterAvoidance);
            Check(!dangerOnly.Contains(first.Id) && dangerOnly.Circles.Single().IsDanger, "关闭抱团避让仍避让危险怪。");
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
