using System.Numerics;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task CombatPreferenceAsync()
    {
        await CarriedPursuitAsync();
        await CarriedMeleeAsync();
        await CarriedBoarRouteAsync();
        await BlockedNominationAsync();
        await DeferredTargetDuringLongApproachAsync();
        await SelectionDispatchOutcomeAsync();
        var near = FreeMonster("较近", 15, -20);
        var forward = FreeMonster("正前", 15, 20.5m);
        var baseline = await Choose(near, forward, enabled: false);
        Check(baseline.Id == near.Id && baseline.Decision is null, "行为关闭时保留原选怪结果");
        Check((await Choose(near, forward, onlyRogue: true)).Id == near.Id, "只调终结技不应影响选怪");
        var direction = await Choose(near, forward);
        Check(direction.Id == near.Id && direction.Reads == baseline.Reads,
            "两只都能立即攻击时优先最近目标，不增加读数");
        Check((await Choose(near, forward, direction: 0, center: 100)).Id == near.Id,
            "靠近中心的偏好不能覆盖直攻距离");
        var left = near with { Id = new("00000001-0000-0000-0000-000000000000"), Position = new(20, 0, 0) };
        var right = forward with { Id = new("00000002-0000-0000-0000-000000000000"), Position = new(20, 0, 0) };
        Check((await Choose(left, right)).Decision?.Fields["candidates"] is 2, "等距候选保留偏好比较");
        Check((await Choose(near, forward, selectionView: true)).Id == near.Id,
            "混合选怪的可用输入方式不同，不作为等价候选");
        Check((await Choose(near, forward, center: 100, noHeading: true)).Id == near.Id,
            "无朝向的键盘选怪不为靠近中心而承担大角度折返");
        Check((await Choose(near with { Position = new(20, 0, 0) }, forward, center: 100, noHeading: true)).Id == near.Id,
            "无朝向时同向直攻目标仍取最近");
        Check((await Choose(near, forward with { Position = new(23, 0, 0) })).Id == near.Id,
            "优势有限时不选择过远目标");
        Check((await Choose(near, forward, ranked: true)).Id == near.Id, "保留显式优先级");
        Check((await Choose(near with { Target = Scope.Player }, forward)).Id == near.Id, "自卫独立于偏好");
        Check((await Choose(near, forward with { Tapped = true })).Id == near.Id, "不引入已被占用的怪物");
        Check((await Choose(near with { Position = new(-30, 0, 0) },
            forward with { Position = new(30.1m, 0, 0) })).Id == near.Id, "直攻优先于移动");
        var west = near with { Id = new("00000001-0000-0000-0000-000000000000"), Position = new(-47, 0, 0) };
        var east = forward with { Id = new("00000002-0000-0000-0000-000000000000"), Position = new(47, 0, 0) };
        Check((await Choose(west, east, enabled: false)).Id == west.Id &&
            (await Choose(west, east)).Id == east.Id, "等距直达路线按方向偏好选择");
        var extra = east with { Position = new(47.5m, 0, 0) };
        Check((await Choose(west, extra, direction: 20, engage: 0, detour: true)).Id == extra.Id &&
            (await Choose(west, extra, direction: 20, engage: 100, detour: true)).Id == west.Id,
            "只在原有规划中选择，重视接敌时优先少走半码");

        static async Task<(Guid Id, AppLogEntry? Decision, int Reads)> Choose(NearbyMonster a, NearbyMonster b,
            bool enabled = true, int direction = 100, int distance = 0, int center = 0, bool ranked = false,
            int engage = 50, bool detour = false, bool selectionView = false, bool noHeading = false, bool onlyRogue = false)
        {
            var clock = new Clock();
            var game = FreeGame(a, b);
            if (selectionView)
                game.SelectionView = new(new(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 1.22f),
                    new(0, 0, 1280, 720));
            else if (!noHeading) game.World = game.World with { ForwardYaw = 0 };
            var reads = 0;
            game.WorldRead = _ => { reads++; return Task.FromResult(game.World); };
            game.MonsterRead = _ => { reads++; return Task.FromResult(game.Monsters); };
            var nav = new FakeHuntNavigation { ClearShot = true, Direct = (_, _) => !detour };
            var log = new InMemoryAppLogger();
            var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
            if (onlyRogue) Check(engine.Behavior.TryApply((BehaviorSocket.CombatFinisher, 100)), "接收终结偏好");
            else if (enabled)
                Check(engine.Behavior.TryApply((BehaviorSocket.CombatDistance, distance),
                    (BehaviorSocket.CombatDirection, direction), (BehaviorSocket.CombatCenter, center),
                    (BehaviorSocket.CombatEngage, engage)), "接收战斗偏好");
            var config = SmartSettings with
            {
                FreeHunt = new() { Start = new(Scope.Map, new(30, 0, 0)) },
                MonsterSnap = new MonsterSnapSettings { Hybrid = selectionView, MousePercent = 100 }.Normalize()
            };
            var controller = new HuntController(config, game, log, [], ranked ? [a.Name] : [], clock, nav, actions: engine);
            await controller.TickAsync(default);
            Check(nav.LocalCalls.Count == (detour ? 1 : 0), "不为其他候选新增绕行规划");
            return ((Guid)log.Entries.Single(e => e.EventName == "hunt.free.target").Fields["targetId"]!,
                log.Entries.SingleOrDefault(e => e.EventName == "hunt.smart.preference"), reads);
        }
    }

    private static async Task CarriedPursuitAsync()
    {
        var first = FreeMonster("A", 15, 15);
        var second = FreeMonster("B", 15, 16);
        var game = FreeGame(first);
        var clock = new Clock();
        var actions = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
        actions.Behavior.TryApply((BehaviorSocket.CombatDistance, 100));
        var bot = new HuntController(SmartSettings with { FreeHunt = new() { Start = new(Scope.Map, Start) } },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation { ClearShot = true }, actions: actions)
            { ApproachTimeoutRandom = new Random(42) };
        var attempts = new List<Guid>();
        game.AuthorizeCandidate = (id, _) => { attempts.Add(id); return Task.FromResult(false); };
        async Task Tick(int ms)
        {
            clock.Advance(ms);
            await bot.TickAsync(default);
        }
        foreach (var unit in new[] { first, second })
        {
            game.Monsters = new(Scope, unit == first ? [first] : [first, second])
                { Incomplete = true, CarriedUnits = unit == first ? [first.Id] : [first.Id, second.Id] };
            attempts.Clear();
            await Tick(0);
            await Tick(1050);
            await Tick(1100);
            Check(attempts.SequenceEqual([unit.Id, unit.Id, unit.Id]), "短暂漏扫仍允许尝试，持续失败后才让位");
            attempts.Clear();
            await Tick(125);
            await Tick(16000);
            Check(attempts.Count == 0 && game.Moves.Count == 0, "让位期满不能重新追逐未更新的旧目标");
        }
        game.Monsters = new(Scope, [first, second]) { Incomplete = true, CarriedUnits = [second.Id] };
        await Tick(1);
        Check(attempts.SequenceEqual([first.Id]), "同一位置重新确认的活怪立即恢复");
    }

    private static async Task CarriedBoarRouteAsync()
    {
        var a = FreeMonster("峭壁野猪", 15, 30);
        var b = FreeMonster("峭壁野猪", 15, 118);
        var game = FreeGame(a, b);
        var clock = new Clock();
        var actions = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
        actions.Behavior.TryApply((BehaviorSocket.CombatDistance, 100));
        game.Monsters = new(Scope, [a, b]) { Incomplete = true, CarriedUnits = [a.Id, b.Id] };
        var bot = new HuntController(SmartSettings with
        {
            AttackDistance = 5, MonsterSnap = new() { Melee = true },
            FreeHunt = new() { Start = new(Scope.Map, Start) }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation { ClearShot = true }, actions: actions)
            { ApproachTimeoutRandom = new Random(42) };
        var attempts = new List<Guid>();
        game.AuthorizeCandidate = (id, _) => { attempts.Add(id); return Task.FromResult(false); };
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var goal = request.Route.Points[^1];
            var x = game.World.Position.Point.X;
            while (x < goal.X)
            {
                clock.Advance(500);
                x = Math.Min(x + 3.5m, goal.X);
                game.World = game.World with { Position = Position(new(x, 0, 0)), ForwardYaw = 0 };
                if (!await keepMoving(game.World, token)) return HuntMove.Interrupted;
            }
            return HuntMove.Arrived;
        };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Moves.Select(m => m.Route.Points[^1]).SequenceEqual([a.Position!.Value, b.Position!.Value]) &&
            attempts.Count(id => id == a.Id) >= 3 && attempts.Count(id => id == b.Id) >= 3 &&
            game.World.Position.Point.X < b.Position.Value.X, "相隔88码的旧野猪各追一次，在抵达旧坐标前停止");
        game.FollowMovement = null;
        for (var scan = 0; scan < 5; scan++)
        {
            clock.Advance(16000);
            await bot.TickAsync(default);
        }
        Check(game.Moves.Count == 3 && game.World.Position.Point == Start && game.Inputs.Count == 0,
            "两只旧目标均暂停后只返回挂机中心，不向旧目标折返");
    }

    private static async Task CarriedMeleeAsync()
    {
        foreach (var scenario in new[] { "pause", "fresh", "pet", "player", "generation", "ambiguous", "sparse" })
        {
            var unit = FreeMonster("野猪", 15, 30, aggressive: true);
            var game = FreeGame(unit);
            var clock = new Clock();
            game.Monsters = new(Scope, [unit]) { Incomplete = true, CarriedUnits = [unit.Id] };
            game.WorldGeneration = Guid.NewGuid();
            var bot = FreeBot(game, clock, new FakeHuntNavigation { ClearShot = true }, SmartSettings with
            {
                SmartTargeting = false, AttackDistance = 5, MonsterSnap = new() { Melee = true },
                FreeHunt = new() { Start = new(Scope.Map, Start) }
            });
            var attempts = 0;
            game.AuthorizeCandidate = (_, _) => { attempts++; return Task.FromResult(false); };
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                async Task<bool> Step(int x, int elapsed)
                {
                    clock.Advance(elapsed);
                    game.World = game.World with { Position = Position(new(x, 0, 0)), ForwardYaw = 0 };
                    return await keepMoving(game.World, token);
                }
                if (scenario == "sparse")
                {
                    Check(await Step(1, 50) && await Step(6, 2050) && attempts == 2, "仅两次拦截不暂停");
                    Check(!await Step(12, 1000), "第三次持续拦截才停止追击");
                    return HuntMove.Interrupted;
                }
                Check(await Step(1, 50) && await Step(6, 1050), "偶发拒绝继续追击");
                if (scenario == "fresh") game.Monsters = new(Scope, [unit with { }]);
                if (scenario == "ambiguous") game.AmbiguousSelection = true;
                var moving = await Step(12, 1050);
                Check(attempts == 3 && moving == (scenario is "fresh" or "ambiguous"),
                    $"{scenario} 仅连续拒绝旧目标时中断近战移动，尝试 {attempts}");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && attempts == 3 && game.Inputs.Count == 0, "未提交选怪");
            if (scenario is "fresh" or "ambiguous" or "sparse") continue;
            game.AuthorizeCandidate = (_, _) => Task.FromResult(true);
            game.World = game.World with { Position = Position(Start) };
            if (scenario == "player") game.Monsters = new(Scope, [unit with { Target = Scope.Player }]);
            if (scenario == "pet") game.World = game.World with { LocalPets = [new(Guid.NewGuid(), unit.Id)] };
            if (scenario == "generation") game.WorldGeneration = Guid.NewGuid();
            game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Interrupted);
            clock.Advance(20000);
            await bot.TickAsync(default);
            var resumed = game.Moves.Count > 1 || game.Inputs.Count > 0;
            Check(resumed == (scenario != "pause"), $"{scenario} 暂停仅限本会话主动追击");
        }
    }

    private static async Task BlockedNominationAsync()
    {
        foreach (var scenario in new[] { "alternative", "single", "disabled", "skills_only", "defense", "sent", "other_failure", "unreachable" })
        {
            var first = FreeMonster("原目标", 15, 15) with { Target = scenario == "defense" ? Scope.Player : Guid.Empty };
            var other = FreeMonster("候补", 15, 16);
            var game = scenario == "single" ? FreeGame(first) : FreeGame(first, other);
            game.AmbiguousSelection = scenario == "other_failure";
            var clock = new Clock();
            var log = new InMemoryAppLogger();
            var engine = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
            if (scenario == "skills_only") engine.Behavior.TryApply((BehaviorSocket.CombatFinisher, 90));
            else if (scenario != "disabled") engine.Behavior.TryApply((BehaviorSocket.CombatDistance, 100));
            var nav = new FakeHuntNavigation { ClearShot = true };
            if (scenario == "unreachable")
            {
                nav.ClearShot = false;
                nav.Direct = (_, p) => p == first.Position;
                nav.Local = (_, _, _) => null;
            }
            var bot = new HuntController(SmartSettings, game, log, [], [], clock, nav, actions: engine)
                { ApproachTimeoutRandom = new Random(42) };
            var attempts = new List<Guid>();
            game.AuthorizeCandidate = (id, _) =>
            {
                attempts.Add(id);
                return Task.FromResult(id == other.Id || scenario == "sent" && attempts.Count == 1);
            };
            await bot.TickAsync(default);
            clock.Advance(850);
            await bot.TickAsync(default);
            clock.Advance(1300);
            await bot.TickAsync(default);
            Check(!attempts.Contains(other.Id), "短时拦截不换目标");
            clock.Advance(125);
            await bot.TickAsync(default);
            Check(attempts.Contains(other.Id) == (scenario == "alternative"),
                $"{scenario} 仅持续未提交的主动选怪给可用候补让位");
            if (scenario is "single" or "unreachable")
            {
                Check(attempts.Count == 3, "无其他可达目标时不在每帧反复预检");
                var deferred = log.Entries.Single(entry => entry.EventName == "hunt.smart.selection_deferred");
                var retryMs = Convert.ToInt32(deferred.Fields["retryMs"]);
                Check(retryMs is >= 800 and <= 1000, "拦截复核间隔保留八百毫秒下限");
                clock.Advance(retryMs - 125 - 1);
                await bot.TickAsync(default);
                Check(attempts.Count == 3, "到期前一毫秒不得提前复核");
                clock.Advance(1);
                await bot.TickAsync(default);
                Check(attempts.Count == 4 && attempts.Last() == first.Id, "按本次记录的间隔复核原候选");
                clock.Advance(125);
                await bot.TickAsync(default);
                Check(attempts.Count == 4, "连续拒绝时维持复核间隔");
                if (scenario == "single")
                {
                    game.Monsters = new(Scope, [first, other]);
                    await bot.TickAsync(default);
                    Check(attempts.Last() == other.Id, "等待期间出现新候选立即处理");
                }
            }
            if (scenario == "alternative")
            {
                var count = attempts.Count;
                await bot.TickAsync(default);
                Check(attempts.Count == count, "已发候补须等待结果");
                clock.Advance(5100);
                await bot.TickAsync(default);
                Check(attempts.Last() == first.Id, "短时让位期满恢复正常选怪");
            }
        }
    }

    private static async Task DeferredTargetDuringLongApproachAsync()
    {
        var first = FreeMonster("原目标", 15, 15);
        var other = FreeMonster("远处候补", 15, 81.6m);
        var game = FreeGame(first, other);
        var clock = new Clock();
        var actions = new HuntActionEngine(new RandomHuntPolicy(new Random(1)), clock);
        actions.Behavior.TryApply((BehaviorSocket.CombatDistance, 100));
        var bot = new HuntController(SmartSettings, game, NoOpAppLogger.Instance, [], [], clock,
            new FakeHuntNavigation { ClearShot = true }, actions: actions)
            { ApproachTimeoutRandom = new Random(42) };
        var attempts = new List<Guid>();
        game.AuthorizeCandidate = (id, _) =>
        {
            attempts.Add(id);
            return Task.FromResult(false);
        };
        await bot.TickAsync(default);
        clock.Advance(1050);
        await bot.TickAsync(default);
        clock.Advance(1100);
        await bot.TickAsync(default);
        var decisions = new List<bool>();
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            foreach (var (elapsed, x) in new[] { (5100, 12), (9600, 28) })
            {
                // Keep publishing movement progress during long travel, as the route follower does.
                var initialX = game.World.Position.Point.X;
                int steps = (elapsed + 499) / 500;
                for (int step = 1; step < steps; step++)
                {
                    clock.Advance(elapsed * step / steps - elapsed * (step - 1) / steps);
                    game.World = game.World with { Position = Position(new(initialX + (x - initialX) * step / steps, 0, 0)) };
                    Check(await keepMoving(game.World, token), "continuing progress must retain the fallback target");
                }
                clock.Advance(elapsed - elapsed * (steps - 1) / steps);
                game.World = game.World with { Position = Position(new(x, 0, 0)) };
                decisions.Add(await keepMoving(game.World, token));
                if (!decisions.Last()) break;
            }
            game.Monsters = new(Scope, [first]);
            clock.Advance(210);
            decisions.Add(await keepMoving(game.World, token));
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Moves.Single().Route.Points.Last() == other.Position &&
            decisions.SequenceEqual([true, true, false]) && game.Inputs.Count == 0,
            "候补仍在接近，5 秒后至 15 秒内不可折返被拒目标，候补消失则停止接近");
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(attempts.Count == 4 && attempts.Last() == first.Id, "远处候补消失后仍可复核唯一后备目标");
    }

    private static async Task SelectionDispatchOutcomeAsync()
    {
        var unit = FreeMonster("目标", 15, 30);
        var reader = new FakeReader();
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input, logger: NoOpAppLogger.Instance);
        var frame = await game.ReadWorldAsync(default);
        var blocked = 0;
        Task<bool> Select(decimal reach) => game.TryInputAsync(frame, HuntInput.SelectEnemy, default,
            candidate: unit.Id, selectionReach: reach, onSelectionBlocked: _ => blocked++);
        Check(!await Select(45) && blocked == 1 && input.Keys.Count == 0, "目标消失时报告未发送");
        reader.Monsters = new(new(Scope, [unit]), true);
        Check(!await Select(10) && blocked == 2 && input.Keys.Count == 0, "超出可选范围时报告未发送");
        input.FailKeyPress = true;
        Check(!await Select(45) && blocked == 2 && input.Keys.Count == 1, "回执丢失不能算作未提交");
        input.FailKeyPress = false;
        Check(await Select(45) && blocked == 2 && input.Keys.Count == 2, "正常按键不标记为预检拒绝");

        var prior = (await game.ReadMonstersAsync(default)).Units.Single();
        reader.Monsters = new(new(Scope, []), false);
        HuntSelectionVeto? veto = null;
        async Task CheckVeto()
        {
            veto = null;
            Check(!await game.TryInputAsync(frame, HuntInput.SelectEnemy, default, candidate: unit.Id,
                selectionReach: 45, onSelectionBlocked: reason => veto = reason), "预检拒绝不得提交");
        }
        await CheckVeto();
        Check(veto.HasValue && veto.Value.RetryAfterUpdate == null, "无新发布时不能认定为沿用目标的核验失败");
        reader.Monsters = new(new(Scope, [FreeMonster("其他", 15, 12)]), false);
        await CheckVeto();
        Check(ReferenceEquals(prior, veto?.RetryAfterUpdate), "只绑定沿用的正式快照对象");
        reader.Monsters = new(new(Scope, [unit with { }]), false) { UnobservedMonsterTargets = [unit.Id] };
        await CheckVeto();
        Check(veto.HasValue && veto.Value.RetryAfterUpdate == null, "本次已见的目标不暂停追击");

        var camera = new CameraProjection(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 1.22f);
        reader.Pose = new(new(Scope, new(Position(Start), new RouteCamera(0, 0, Now) { Projection = camera }, false)), true);
        reader.RecoveryUi = new(Scope, new(new(640, 360), new(0, 0, 1280, 720)));
        foreach (var mode in new[] { PointMouseMovementMode.Standard, PointMouseMovementMode.Natural })
        {
            var mouse = new DmaHuntSession(provider, input, input, monsterSnap: new() { UseLeftClick = true, Hybrid = true },
                pointMouseMovement: mode);
            var rejected = 0;
            Task<bool> Aim(HuntInput action) => mouse.TryInputAsync(frame, action, default,
                candidate: unit.Id, selectionReach: 45, onSelectionBlocked: _ => rejected++);
            input.LeftButtons.Clear();
            reader.Monsters = new(new(Scope, [unit]), false) { UnobservedMonsterTargets = [unit.Id] };
            Check(!await Aim(HuntInput.SelectEnemy) && !await Aim(HuntInput.SelectEnemyTab) &&
                rejected == 2 && input.LeftButtons.Count == 0 && input.Keys.Count == 2,
                $"{mode} 局部观察不完整时两种选怪均不得提交");
            reader.Monsters = new(new(Scope, [unit with { Position = new(10, 0, -1.15m) }]), true);
            reader.TrackingSelection = () => input.LeftButtons.Count == 2 ? unit.Id : Guid.Empty;
            input.FailLeftDown = true;
            Check(await Aim(HuntInput.SelectEnemy) && rejected == 2 && input.LeftButtons.SequenceEqual(["down", "up"]),
                $"{mode} 单击回执丢失仍走确认流程，不得让位");
        }
    }
}
