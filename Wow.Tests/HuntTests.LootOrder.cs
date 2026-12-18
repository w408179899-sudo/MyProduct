using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task HuntsLootAfterDefenseInterruptsTargetLossAsync(bool enableLoot, bool originalDead)
    {
        var original = FreeMonster("丢锁的原怪", 15, 0.5m);
        var first = FreeMonster("第一只防守怪", 15, 1) with { Target = Scope.Player };
        var second = FreeMonster("第二只防守怪", 15, 2) with { Target = Scope.Player };
        var game = FreeGame(original);
        var clock = new Clock();
        var kills = 0;
        var bot = new HuntController(Settings with { Mode = HuntMode.Free, EnableLoot = enableLoot },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), onKillConfirmed: () => kills++);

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

    private static async Task VerifyNearestLootOrderAsync(NearbyMonster[] kills, NearbyMonster[] expected, Guid skinOnly = default)
    {
        var pet = Guid.NewGuid();
        var game = FreeGame(kills[0]);
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Stationary, EnableLoot = true });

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
            game.Monsters = new(Scope, i + 1 == kills.Length ? [] :
                [kills[i + 1] with { Target = i == 0 ? Scope.Player : pet }]);
            await bot.TickAsync(default);
            Check(game.LootActions.Count == 0, "连续战斗期间没有发拾取键，最后一具死亡时仍在交互距离外。");
        }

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
