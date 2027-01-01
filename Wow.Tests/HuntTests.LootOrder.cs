using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private sealed class BattleResults : ICombatSink
    {
        public List<CombatRecord> Completed { get; } = [];
        public void Enqueue(CombatRecord record) => Completed.Add(record);
    }

    internal static async Task HuntsLootAfterDefenseInterruptsTargetLossAsync(bool enableLoot, bool originalDead)
    {
        var original = FreeMonster("丢锁的原怪", 15, 0.5m);
        var first = FreeMonster("第一只防守怪", 15, 1) with { Target = Scope.Player };
        var second = FreeMonster("第二只防守怪", 15, 2) with { Target = Scope.Player };
        var game = FreeGame(original);
        var clock = new Clock();
        var kills = 0;
        var samples = new BattleResults();
        var learner = new CombatLearningSession(4, samples, NoOpAppLogger.Instance, CombatLearningMode.Shadow, clock);
        var bot = new HuntController(Settings with { Mode = HuntMode.Free, EnableLoot = enableLoot },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), onKillConfirmed: () => kills++,
            learning: learner);

        await bot.TickAsync(default);
        ConfirmTarget(game, original);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 1, "原怪先进入战斗。");

        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, [first]);
        clock.Advance(750);
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == first.Position && game.LootActions.Count == 0 && kills == 0,
            "原怪丢锁后先锁定攻击角色的怪，期间不拾取或预记击杀。");
        await EngageThreatAsync(first);
        game.Corpses[first.Id] = new(first.Position!.Value, true, false);
        game.World = game.World with { Target = game.World.Target with { Health = 0, Defending = false } };
        game.Monsters = new(Scope, [second]);
        await bot.TickAsync(default);
        Check(kills == 1 && game.LootActions.Count == 0, "第一只防守怪死亡后先处理第二只。");

        await EngageThreatAsync(second);
        if (originalDead) game.Corpses[original.Id] = new(original.Position!.Value, true, false);
        game.Corpses[second.Id] = new(second.Position!.Value, true, false);
        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);

        Guid[] expected = [];
        if (enableLoot) expected = originalDead ? [original.Id, first.Id, second.Id] : [first.Id, second.Id];
        for (var tick = 0; tick < 12; tick++)
        {
            foreach (var id in game.LootTargets) game.Corpses[id] = game.Corpses[id] with { Lootable = false };
            clock.Advance(650);
            await bot.TickAsync(default);
        }
        Check(kills == (originalDead ? 3 : 2), $"清完防守后只统计已确认的死亡，实际为 {kills}。");
        Check(samples.Completed.Count == 3 && samples.Completed.Count(x => x.Outcome == "kill") == kills &&
              samples.Completed.All(x => x.Contested), "延迟确认的原目标应独立结算，防守交叉战斗不参与学习。");
        Check(game.LootTargets.SequenceEqual(expected), "启用拾取时按距离拾取同一批已确认的尸体，每具只发一次。");

        async Task EngageThreatAsync(NearbyMonster threat)
        {
            ConfirmTarget(game, threat);
            game.World = game.World with { Target = game.World.Target with { Defending = true } };
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight, "防守怪确实已进入战斗。");
        }
    }

    internal static async Task HuntsLootNearestCorpseFirstAsync(bool nearestSkinOnly)
    {
        var first = FreeMonster("先击杀的远尸体", 15, 10);
        var nearest = FreeMonster("后击杀的近尸体", 15, 5);
        await VerifyNearestLootOrderAsync([first, nearest], [nearest, first], nearestSkinOnly ? nearest.Id : Guid.Empty);
    }

    internal static async Task HuntsLootReordersAtNewPositionAsync()
    {
        var first = FreeMonster("左边 10 米", 15, -10);
        var second = FreeMonster("右边 13 米", 15, 13);
        var nearest = FreeMonster("右边 5 米", 15, 5);
        await VerifyNearestLootOrderAsync([first, second, nearest], [nearest, second, first]);
    }

    internal static async Task LootAfterStaleAttackerAsync(bool secondAttacker)
    {
        var dead = FreeMonster("小型峭壁野猪", 15, 1.5m);
        var next = FreeMonster("另一只野猪", 15, 2) with { Target = secondAttacker ? Scope.Player : Guid.Empty };
        var game = FreeGame(dead);
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation());
        await bot.TickAsync(default);
        ConfirmTarget(game, dead);
        await bot.TickAsync(default);
        game.World = game.World with { Target = game.World.Target with { Health = 0, Lootable = true } };
        game.Corpses[dead.Id] = new(dead.Position!.Value, true, false);
        game.Monsters = new(Scope, [dead with { Target = Scope.Player }, next]);
        var inputs = game.Inputs.Count;
        await bot.TickAsync(default);
        if (secondAttacker)
            Check(game.LootTargets.Count == 0 && game.FacedPoints.LastOrDefault() == next.Position, "只防御仍存活的攻击者");
        else
            Check(game.Inputs.Count == inputs && game.LootTargets.SequenceEqual([dead.Id]), "刚确认死亡的目标不能再触发防御选怪，应先拾取");
    }

    internal static async Task LootDistanceLimitAsync(decimal distance, bool leaveRange = false)
    {
        var unit = FreeMonster("折返拾取", 15, 2);
        var game = FreeGame(unit);
        var log = new InMemoryAppLogger();
        var bot = new HuntController(Settings with { Mode = HuntMode.Free }, game, log, [], [], new Clock(), new FakeHuntNavigation());
        await bot.TickAsync(default);
        ConfirmTarget(game, unit);
        await bot.TickAsync(default);
        game.World = game.World with { Target = game.World.Target with { Health = 0, Lootable = true } };
        game.Monsters = new(Scope, []);
        game.Corpses[unit.Id] = new(new(distance, 0, 0), true, false);
        if (leaveRange)
            game.OnMove = () => game.World = game.World with { Position = Position(new(-1, 0, 0)) };
        var moves = game.Moves.Count;
        var reads = game.FullLootReads;
        await bot.TickAsync(default);
        if (leaveRange) Check(game.FullLootReads == reads + 1, "接近途中只看尸体状态，不重复读取窗口。");
        if (leaveRange)
            Check(game.Moves.Count == moves + 1 && game.World.Position.Point.X == -1 &&
                log.Entries.Any(e => e.EventName == "hunt.loot.skipped" && e.Fields["reason"] is "too_far"),
                "接近过程中超出 50 码应立即中止并放弃");
        else if (distance <= 50)
            Check(game.Moves.Count == moves + 1, "正好 50 码仍可接近");
        else
            Check(game.Moves.Count == moves && game.LootTargets.Count == 0 &&
                log.Entries.Any(e => e.EventName == "hunt.loot.skipped" && e.Fields["reason"] is "too_far"),
                "超过 50 码直接跳过，不移动、不交互");
    }

    internal static async Task LootBlockedTwiceAsync(bool slow = false, bool stop = false, bool relocated = false)
    {
        var unit = FreeMonster("墙后", 15, 8);
        var game = FreeGame(unit);
        var clock = new Clock();
        var nav = new FakeHuntNavigation { ClearLoot = (_, _) => false, Near = (_, _, _) => null };
        var log = new InMemoryAppLogger();
        var bot = new HuntController(Settings with { Mode = HuntMode.Free }, game, log, [], [], clock, nav);
        await bot.TickAsync(default);
        ConfirmTarget(game, unit);
        await bot.TickAsync(default);
        game.World = game.World with { Target = game.World.Target with { Health = 0, Lootable = true } };
        game.Monsters = new(Scope, []);
        game.Corpses[unit.Id] = new(unit.Position!.Value, true, false);
        using var cancel = new CancellationTokenSource();
        if (slow || stop)
            nav.BeforeNear = token =>
            {
                if (stop) cancel.Cancel();
                Check(token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3)), "单次寻路应在两秒左右取消");
                token.ThrowIfCancellationRequested();
            };
        try
        {
            for (var i = 0; i < 5; i++)
            {
                await bot.TickAsync(cancel.Token);
                if (i == 0 && relocated)
                    game.World = game.World with { Position = game.World.Position with { Point = new(3, 0, 0) } };
                clock.Advance(600);
            }
        }
        catch (OperationCanceledException) when (stop && cancel.IsCancellationRequested)
        {
            Check(nav.NearObstacles.Count == 1 && game.LootActions.Count == 0, "主动取消不得重试");
            return;
        }
        Check(!stop && nav.NearObstacles.Count == (relocated ? 3 : 2) && game.LootActions.Count == 0,
            $"连续两次找不到路应跳过，实际规划 {nav.NearObstacles.Count} 次");
        var failures = log.Entries.Where(e => e.EventName == "hunt.loot.plan_failed").ToArray();
        var end = log.Entries.Single(e => e.EventName == "hunt.loot.unconfirmed").Fields;
        Check(failures.Length == nav.NearObstacles.Count &&
            failures.All(e => Equals(e.Fields["evidence"], slow ? "plan_timeout" : "no_valid_route")) &&
            end["reason"] is "approach_failed" && end["queueSize"] is 1 && end["planFailures"] is 2 &&
            end["distance"] is double && end["heightDelta"] is decimal && end["submitted"] is false,
            "日志应区分规划超时与无路，包含距离、高差、队列数量、失败次数和未提交状态");
    }

    internal static async Task LootResumeDefenseAsync(bool submitted)
    {
        var original = FreeMonster("第一只", 15, 2);
        var threat = FreeMonster("反击目标", 15, 1) with { Target = Scope.Player };
        var game = FreeGame(original);
        var clock = new Clock();
        var nav = new FakeHuntNavigation { ClearLoot = (_, _) => submitted, Near = (_, _, _) => null };
        var bot = FreeBot(game, clock, nav);
        await bot.TickAsync(default);
        ConfirmTarget(game, original);
        await bot.TickAsync(default);
        game.Corpses[original.Id] = new(original.Position!.Value, true, false);
        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        Check(submitted ? game.LootTargets.SequenceEqual([original.Id]) : nav.NearObstacles.Count == 1,
            "打断前已发键或正在规划");
        game.Monsters = new(Scope, [threat]);
        await bot.TickAsync(default);
        ConfirmTarget(game, threat);
        game.World = game.World with { Target = game.World.Target with { Defending = true } };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight, "拾取时优先反击");
        clock.Advance(22000);
        nav.ClearLoot = (_, _) => true;
        game.Corpses[threat.Id] = new(threat.Position!.Value, true, false);
        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, []);
        for (var i = 0; i < 12; i++)
        {
            foreach (var id in game.LootTargets) game.Corpses[id] = game.Corpses[id] with { Lootable = false };
            clock.Advance(650);
            await bot.TickAsync(default);
        }
        Guid[] expected = submitted ? [original.Id, threat.Id] : [threat.Id, original.Id];
        Check(game.LootTargets.SequenceEqual(expected), "未发键的重新排序，已发键的不得重发");
    }

    internal static async Task SkinRetryAsync(bool defense, bool lateWindow = false)
    {
        var old = FreeMonster("原尸体", 15, 1);
        var threat = FreeMonster("反击", 15, 2) with { Target = Scope.Player };
        var game = FreeGame(old);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation());
        await bot.TickAsync(default);
        ConfirmTarget(game, old);
        await bot.TickAsync(default);
        game.Corpses[old.Id] = new(old.Position!.Value, false, true);
        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        clock.Advance(600);
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Skin]), "首次剥皮");
        if (defense)
        {
            game.Monsters = new(Scope, [threat]);
            await bot.TickAsync(default);
            ConfirmTarget(game, threat);
            game.World = game.World with { Target = game.World.Target with { Defending = true } };
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight, "剥皮中进入反击");
            clock.Advance(11000);
            game.Corpses[threat.Id] = new(threat.Position!.Value, true, false);
            game.World = game.World with { Target = NoTarget };
            game.Monsters = new(Scope, []);
            game.Loot = LootFrame(old.Id, Start, game.Corpses[old.Id]) with
                { Selected = Guid.Empty, SoftInteract = threat.Id };
            for (var i = 0; i < 4 && game.LootTargets.Count == 1; i++)
            {
                clock.Advance(150);
                await bot.TickAsync(default);
            }
            Check(game.LootTargets.SequenceEqual([old.Id, threat.Id]), "反击后先拾取当前交互尸体");
            game.Loot = null;
            game.Corpses[threat.Id] = game.Corpses[threat.Id] with { Lootable = false };
        }
        else
        {
            clock.Advance(1999);
            await bot.TickAsync(default);
            Check(game.LootTargets.Count == 1, "未满两秒不重复剥皮");
            clock.Advance(1);
            if (lateWindow)
            {
                await bot.TickAsync(default);
                clock.Advance(700);
                game.Loot = LootFrame(old.Id, Start, game.Corpses[old.Id]) with
                    { SoftInteract = old.Id, OwnWindow = true, WindowOpen = true };
                await bot.TickAsync(default);
                game.Loot = game.Loot with { OwnWindow = false, WindowOpen = false };
                for (var i = 0; i < 5; i++)
                {
                    clock.Advance(650);
                    await bot.TickAsync(default);
                }
                Check(game.LootTargets.Count == 1 && bot.State != HuntState.Loot, "迟到的产物窗口阻止重发");
                return;
            }
        }
        for (var i = 0; i < 7 && game.LootTargets.Count < (defense ? 3 : 2); i++)
        {
            await bot.TickAsync(default);
            clock.Advance(400);
        }
        Check(game.LootTargets.Count(id => id == old.Id) == 2 && game.LootActions.Last() == HuntLootAction.Skin,
            "重新核对后补剥原尸体");
        for (var i = 0; i < 9; i++)
        {
            clock.Advance(500);
            await bot.TickAsync(default);
        }
        Check(game.LootTargets.Count(id => id == old.Id) == 2 && bot.State != HuntState.Loot, "重试仍无响应就结束");
    }

    internal static async Task LootVisibleFirstAsync()
    {
        var blocked = FreeMonster("墙后", 15, 5);
        var clear = FreeMonster("可直达", 15, 10);
        await VerifyNearestLootOrderAsync([blocked, clear], [clear, blocked], blockedAtOrigin: blocked.Position);
    }

    private static async Task VerifyNearestLootOrderAsync(NearbyMonster[] kills, NearbyMonster[] expected, Guid skinOnly = default, HuntRoutePoint? blockedAtOrigin = null,
        HuntLossModel? respawn=null,bool apply=false)
    {
        var pet = Guid.NewGuid();
        var game = FreeGame(kills[0]);
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
        var clock = new Clock();
        var origin = game.World.Position.Point;
        var nav = new FakeHuntNavigation { ClearLoot = (from, target) => from.Point != origin || target != blockedAtOrigin };
        var bot = respawn==null ? FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Stationary, EnableLoot = true })
            : RespawnBot(game,clock,nav,respawn,apply);
        Action? verify=null;
        await bot.TickAsync(default);
        for (var i = 0; i < kills.Length; i++)
        {
            var unit = kills[i];
            Check(game.FacedPoints.Last() == unit.Position, "按测试顺序锁定普通目标和随后攻击角色或宝宝的怪。");
            ConfirmTarget(game, unit);
            await bot.TickAsync(default);
            Check(game.Spells.Count == i + 1, "每只怪确实进入战斗后再模拟死亡。");
            var lootable = unit.Id != skinOnly;
            game.Corpses[unit.Id] = new(unit.Position!.Value, lootable, Skinnable: true);
            game.World = game.World with { Target = new(unit.Id, 0, false, lootable, lootable ? unit.Position : null) };
            if (respawn!=null && i+1==kills.Length)
            {
                game.World=game.World with {PeaceConfirmed=true,PlayerInCombat=false};
                verify=PrepareRespawn(bot,game,clock,24,"loot",apply);
            }
            game.Monsters = new(Scope, i + 1 == kills.Length ? [] :
                [kills[i + 1] with { Target = i == 0 ? Scope.Player : pet }]);
            await bot.TickAsync(default);
            Check(game.LootActions.Count == 0, "连续战斗期间没有发拾取键，最后一具死亡时仍在交互距离外。");
        }

        verify?.Invoke();
        game.World = game.World with { Target = NoTarget };
        var interactions = new List<(Guid Target, HuntLootAction Action)>();
        var destinations = new List<HuntRoutePoint>();
        foreach (var corpse in expected)
        {
            var point = corpse.Position!.Value;
            destinations.Add(point);
            if (corpse.Id != skinOnly)
            {
                interactions.Add((corpse.Id, HuntLootAction.Loot));
                await TickUntilInteractionAsync();
                game.Corpses[corpse.Id] = game.Corpses[corpse.Id] with { Lootable = false };
            }
            interactions.Add((corpse.Id, HuntLootAction.Skin));
            await TickUntilInteractionAsync();
            Check(game.World.Position.Point == point && game.Moves.Select(move => move.Route.Points[^1]).SequenceEqual(destinations),
                "从角色当前坐标接近本轮最近的尸体，尚未去下一具。");

            game.Loot = LootFrame(corpse.Id, point, game.Corpses[corpse.Id]) with
                { Selected = Guid.Empty, SoftInteract = corpse.Id, Skinning = true, Busy = true };
            await bot.TickAsync(default);
            game.Loot = game.Loot with { Skinning = false, Busy = false, WindowOpen = true, OwnWindow = true };
            await bot.TickAsync(default);
            Check(game.LootActions.Count == interactions.Count && game.Moves.Count == destinations.Count,
                "剥皮读条和产物窗口完成前保持在同一具尸体。");
            game.Loot = null;
            game.Corpses.Remove(corpse.Id);
            await bot.TickAsync(default);
        }

        async Task TickUntilInteractionAsync()
        {
            for (var i = 0; i < 8 && game.LootActions.Count < interactions.Count; i++)
            {
                clock.Advance(650);
                await bot.TickAsync(default);
            }
            Check(game.LootTargets.Zip(game.LootActions).SequenceEqual(interactions),
                "按当前位置选择尸体，并依次确认该尸体的拾取和剥皮动作。");
        }
    }
}
