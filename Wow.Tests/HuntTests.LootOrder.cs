using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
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
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)], InteractKey = "F" };
        var clock = new Clock();
        var bot = NewBot(game, clock, Settings with { Mode = HuntMode.Stationary, EnableLoot = true });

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
