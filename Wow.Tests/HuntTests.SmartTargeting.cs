using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static AccountAutomationSettings SmartSettings => Settings with
    {
        Mode = HuntMode.Free, SmartTargeting = true, AttackDistance = 30, TargetAcquireDistance = 45
    };

    internal static async Task SmartAreaAsync(HuntMode mode)
    {
        var config = SmartSettings with
        {
            Mode = mode, StationaryRadius = 60,
            HuntAreas = mode == HuntMode.Path ? [new(new(1, Start), 60), new(new(1, new(150, 0, 0)), 20)] : []
        };
        var original = FreeMonster("圈内目标", 15, 60);
        var outside = FreeMonster("圈外近怪", 15, -61);
        var better = FreeMonster("圈内更快", 15, 42);
        var game = FreeGame(original);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation { ClearShot = true }, config);
        var decisions = new List<bool>();
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(-20, 0, 0)) };
            game.Monsters = new(Scope, [original, outside]);
            clock.Advance(550);
            decisions.Add(await keepMoving(game.World, token));
            game.Monsters = new(Scope, [original, outside, better]);
            clock.Advance(550);
            decisions.Add(await keepMoving(game.World, token));
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(decisions.SequenceEqual([true, false]), $"{mode} 忽略圈外近怪，圈内可少走十八码时换怪");
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(game.Moves.Last().Route.Points.Last() == better.Position, "只重新选择当前圈内的目标");
    }

    internal static async Task SmartCornerAsync()
    {
        var near = FreeMonster("墙后", 15, 29);
        var far = FreeMonster("直达", 15, 39);
        var corner = new HuntRoutePoint(0, 12, 0);
        foreach (var smart in new[] { false, true })
        {
            var game = FreeGame(near, far);
            var nav = new FakeHuntNavigation
            {
                Direct = (_, goal) => goal != near.Position,
                Local = (start, goal, _) => GroundRoute(start, goal, 44) with { Waypoints = [corner, goal] },
                VisibleFrom = origin => origin.Point.Y >= 3 || origin.Point.X >= 9
            };
            await FreeBot(game, new Clock(), nav, SmartSettings with { SmartTargeting = smart }).TickAsync(default);
            if (smart)
                Check(game.Moves.Single().Route.Points[0] == corner, "走到第一段中间就能打墙后怪，应优先于直走九码。");
            else Check(game.FacedPoints.Contains(far.Position!.Value), "原模式在选怪距离内保留原有直达目标。");
        }
    }

    private static async Task VerifySwitchVetoAsync(bool largeSaving)
    {
        var cost = largeSaving ? 15 : 22;
        var model = new HuntLossModel(RetainedApproach.Family, 40, 40, 0, .5, .0625, .25,
            new Dictionary<string, HuntLossBucket>
            {
                [RetainedApproach.Key(4, Scope.Map, true, 25, cost, false)] = new(20, 0, .25),
                [RetainedApproach.Key(4, Scope.Map, true, 25, cost, true)] = new(20, 20, .75)
            });
        var loaded = HuntLossModel.Load(new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(model)),
            RetainedApproach.Family)!;
        foreach (var (enabled, incomplete, hp, trial) in new[] { (true, false, 100, 0), (false, false, 100, 0),
            (true, true, 100, 0), (true, false, 50, 0), (true, false, 100, 1), (true, false, 100, 2) })
        {
            if (largeSaving && trial != 0) continue;
            var original = FreeMonster("original", 15, 55);
            var other = FreeMonster("alternative", 15, 30 + cost);
            var game = FreeGame(original);
            game.WorldGeneration = Guid.NewGuid();
            game.World = game.World with { ForwardYaw = 0, PlayerInCombat = false, PlayerHealth = new(hp, 100) };
            var clock = new Clock();
            var logger = new Wow.Core.Diagnostics.InMemoryAppLogger();
            var nav = new FakeHuntNavigation { ClearShot = true, ApproachTrace = SmoothExecutionTests.OpenFloor.Open() };
            var bot = new HuntController(SmartSettings with { SmoothNavigation = true }, game, logger, [], [], clock,
                nav, collectTargets: true, targetClass: 4, switchRiskModel: loaded, applySwitchRisk: enabled,
                switchTrial: trial != 0, areaRecording: () => true)
                { SwitchTrialId = () => new Guid(trial, 0, 0, new byte[8]) };
            var frames = new List<HuntTrainingFrame>();
            var recorder = new HuntTrainingRecorder(Scope.Player, 4, "Adaptive", frames.Add,
                bot.TrainingContext, clock, policy: bot.TrainingPolicy(null), switchRiskModel: loaded);
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                recorder.Observe(game.World, game.WorldGeneration, 1, true);
                game.Monsters = new(Scope, [original, other]) { Publication = 2, Incomplete = incomplete };
                recorder.Survey(game.Monsters);
                clock.Advance(550);
                Check(await keepMoving(game.World, token), "continue on the verified route");
                if (!largeSaving && enabled && !incomplete && hp >= 60 && trial != 2)
                {
                    clock.Advance(550);
                    game.Monsters = game.Monsters with { Publication = 3 };
                    Check(await keepMoving(game.World, token), "recheck before continuing to the original target");
                    recorder.Survey(game.Monsters with { Publication = 3, Incomplete = true });
                }
                recorder.Observe(game.World, game.WorldGeneration, 4, true);
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            var veto = !largeSaving && enabled && !incomplete && hp >= 60 && trial != 2;
            if (trial != 0)
                Check(HuntTrainingFrame.Unpack(frames.Last().Pack()).SwitchTrialId == new Guid(trial, 0, 0, new byte[8]),
                    "both trial arms must retain their allocation");
            Check(bot.TrainingContext().Nominated == (veto ? original.Id : other.Id) &&
                logger.Entries.Count(e => e.EventName == "hunt.smart.switch_veto") == (veto ? 1 : 0),
                $"moving switch veto enabled={enabled} partial={incomplete} hp={hp}");
            if (veto)
                Check(HuntTrainingFrame.Unpack(frames.Last().Pack()) is
                    { RetainedApproach.ModelVeto: true, SwitchSurveyComplete: true, SurveyComplete: false,
                        SwitchRisk.Keep.Risk: .25, SwitchRisk.Change.Risk: .75 },
                    "record the actual veto and both forecasts");
        }
    }

    internal static async Task SmartSwitchAsync()
    {
        await VerifySwitchVetoAsync(false);
        await VerifySwitchVetoAsync(true);
        foreach (var (x, delay, change) in new[] { (59, 550, false), (58, 550, true), (50, 550, true), (26, 210, true), (50, 210, false) })
        {
            var original = FreeMonster("原目标", 15, 60);
            var other = FreeMonster("后来者", 15, x);
            var game = FreeGame(original);
            var clock = new Clock();
            var nav = new FakeHuntNavigation { ClearShot = true };
            var bot = FreeBot(game, clock, nav, SmartSettings);
            bool? continued = null;
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                game.Monsters = new(Scope, [original, other]);
                clock.Advance(delay);
                continued = await keepMoving(game.World, token);
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            Check(continued == !change, $"距离 {x}，经过 {delay}ms 的切换判断");
            if (change && x == 50)
            {
                game.FollowMovement = null;
                await bot.TickAsync(default);
                Check(game.Moves.Last().Route.Points.Last() == other.Position, "停止旧路线后追更快的目标");
            }
        }
    }

    internal static async Task SmartSlopeAsync()
    {
        var enemy = FreeMonster("坡后", 15, 25);
        var game = FreeGame(enemy);
        var clock = new Clock();
        var nav = new FakeHuntNavigation { VisibleFrom = from => from.Point.X >= 4 };
        var bot = FreeBot(game, clock, nav, SmartSettings);
        bool? continued = null;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(4, 0, 0)) };
            nav.ClearShot = true;
            clock.Advance(210);
            continued = await keepMoving(game.World, token);
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(continued == false && game.Inputs.Count == 0, "已在射程但山坡遮挡时先走，获得视线再停下来选怪。");
        await bot.TickAsync(default);
        Check(game.FacedPoints.Contains(enemy.Position!.Value), "越过坡顶后选中原目标。");
    }

    internal static async Task SmartElevationAsync()
    {
        var high = FreeMonster("高台", 15, 5) with { Position = new(5, 0, 60) };
        var close = FreeMonster("平地", 15, 34);
        var game = FreeGame(high, close);
        var nav = new FakeHuntNavigation { ClearShot = true };
        await FreeBot(game, new Clock(), nav, SmartSettings).TickAsync(default);
        Check(game.Moves.Single().Route.Points.Last() == close.Position && game.Inputs.Count == 0,
            "三维距离超过攻击距离时不能因已到锁怪距离提前选中。");

        var attacker = FreeMonster("自卫", 15, 39) with { Target = Scope.Player };
        var attackers = FreeGame(FreeMonster("可立即攻击", 15, 10), attacker);
        await FreeBot(attackers, new Clock(), nav, SmartSettings).TickAsync(default);
        Check(attackers.FacedPoints.Contains(attacker.Position!.Value), "自卫不参加智能比选。");
    }

    internal static async Task SmartReplanAsync()
    {
        var original = FreeMonster("原目标", 15, 60);
        var other = FreeMonster("绕路", 15, 50);
        var game = FreeGame(original);
        var clock = new Clock();
        var nav = new FakeHuntNavigation
        {
            Direct = (_, goal) => goal != other.Position,
            Local = (start, goal, _) => GroundRoute(start, goal) with { Waypoints = [new(0, 50, 0), goal] }
        };
        var bot = FreeBot(game, clock, nav, SmartSettings);
        var results = new List<bool>();
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.Monsters = new(Scope, [original, other]);
            foreach (var delay in new[] { 210, 310, 550 })
            {
                clock.Advance(delay);
                results.Add(await keepMoving(game.World, token));
            }
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(results.SequenceEqual([true, true, true]) && nav.LocalCalls.Count == 1,
            "轻量评估不能吞掉首次精算，同一快照原地再等一轮不重复算绕路。");
    }

    internal static async Task SmartBlockedBatchAsync()
    {
        var game = FreeGame(Enumerable.Range(41, 4).Select(x => FreeMonster("候选", 15, x)).ToArray());
        var nav = new FakeHuntNavigation { Direct = (_, goal) => goal.X == 44, Local = (_, _, _) => null };
        var bot = FreeBot(game, new Clock(), nav, SmartSettings);
        await bot.TickAsync(default);
        Check(game.Moves.Single().Route.Points.Last().X == 44, "同轮找到第四只可达怪。");

        // First three are reachable but require a long detour around a wall.
        game = FreeGame(Enumerable.Range(41, 40).Select(x => FreeMonster("候选", 15, x)).ToArray());
        nav = new FakeHuntNavigation
        {
            Direct = (_, goal) => goal.X >= 44, ClearShot = true,
            Local = (start, goal, _) => GroundRoute(start, goal, 120) with
                { Waypoints = [new(0, 60, 0), goal] }
        };
        await FreeBot(game, new Clock(), nav, SmartSettings).TickAsync(default);
        Check(game.Moves.Single().Route.Points.Last().X == 44, "前三只要绕墙，应选第四只直达目标。");
    }

    internal static async Task SmartBudgetAsync()
    {
        var game = FreeGame(Enumerable.Range(40, 100).Select(x => FreeMonster("候选", 15, x)).ToArray());
        var nav = new FakeHuntNavigation { Direct = (_, _) => false, Local = (_, _, _) => null };
        await FreeBot(game, new Clock(), nav, SmartSettings).TickAsync(default);
        var paths = nav.LocalCalls.Where(c => !c.ProjectGround).ToArray();
        Check(paths.Sum(c => c.Destinations.Count) is > 3 and <= 24 &&
            paths.All(c => c.Destinations.Count <= 3), "候选路线分批计算，排除无目标时的探索地面投影");
    }
}
