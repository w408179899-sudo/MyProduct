using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task ExpandsAfterLootBeforeFullBagMaintenanceAsync()
    {
        var clock = new Clock();
        var target = new NearbyMonster(Guid.NewGuid(), 111, "掉落普通背包的怪", Point1, Level: 15);
        var game = FreeGame(target);
        game.World = game.World with { PlayerLevel = 15 };
        game.Combat = Frame(target.Id);
        var vendor = Merchant(3488, 80);
        var maintenance = new MaintenanceFake(game)
        {
            Supplies = Supplies(free: 1, arrows: 2000)
        };
        var expansion = new BagExpansionFake();
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = vendor } },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), maintenance, expansion);

        await bot.TickAsync(default);
        game.World = game.World with { Target = new(target.Id, 80, true, false, target.Position, target.Level) };
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(target.Id, 0, false, true, target.Position), InteractKey = "F" };
        await TickUntilAsync(bot, clock, () => game.LootActions.Count == 1);
        Check(expansion.Checks == 0, "拾取发键后尚未核实入包时，不打开背包扩容。");

        maintenance.Supplies = Supplies(free: 0, arrows: 2000);
        game.World = game.World with { Target = game.World.Target with { Lootable = false } };
        game.Monsters = new(Scope, []);
        expansion.Run = () =>
        {
            Check(game.Moves.Count == 0 && maintenance.Events.Count == 0, "拾取占满原有背包时，扩容应在整备出发之前。");
            maintenance.Supplies = Supplies(free: 7, arrows: 2000);
            return expansion.Checks == 1 ? BagExpansionResult.Sent : BagExpansionResult.Finished;
        };
        await TickUntilAsync(bot, clock, () => expansion.Checks == 2);
        Check(game.Moves.Count == 0 && maintenance.Events.Count == 0, "扩容后重读已释放的空格，继续挂机。");
    }

    internal static async Task SkinsBeforeCheckingBagExpansionAsync(bool skinWindowStalls)
    {
        var clock = new Clock();
        var target = FreeMonster("可剥皮且掉落背包的怪", 15, 2);
        var game = FreeGame(target);
        var maintenance = new MaintenanceFake(game) { Supplies = Supplies(free: 1, arrows: 2000) };
        var expansion = new BagExpansionFake { Run = () => BagExpansionResult.Deferred };
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = Merchant(3488, 80) } },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), maintenance, expansion);

        await bot.TickAsync(default);
        ConfirmTarget(game, target);
        await bot.TickAsync(default);

        game.World = game.World with { Target = game.World.Target with { Health = 0, Eligible = false } };
        game.Monsters = new(Scope, []);
        var loot = LootFrame(target.Id, Start, new(target.Position!.Value, true, true)) with { SoftInteract = target.Id };
        game.Loot = loot;
        await TickUntilAsync(bot, clock, () => game.LootActions.Count == 1);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot]), "先拾取尸体掉落。");

        maintenance.Supplies = Supplies(free: 0, arrows: 2000);
        game.Loot = loot with { Corpse = loot.Corpse! with { Lootable = false } };
        await bot.TickAsync(default);
        clock.Advance(599);
        await bot.TickAsync(default);
        Check(game.LootActions.Count == 1 && expansion.Checks == 0, "等尸体字段更新期间不检查扩容。");
        clock.Advance(1);
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot, HuntLootAction.Skin]) && expansion.Checks == 0,
            "600 毫秒到点就剥皮，扩容暂缓不能堵住发键。");

        var skinnable = game.Loot;
        game.Loot = skinnable with { Skinning = true };
        clock.Advance(2_000);
        await bot.TickAsync(default);
        game.Loot = skinnable with { WindowOpen = true, OwnWindow = true };
        await bot.TickAsync(default);
        Check(expansion.Checks == 0 && game.Moves.Count == 0, "等待剥皮结果时不打开扩容背包，也不出发清包。");

        if (skinWindowStalls)
        {
            expansion.Run = () => BagExpansionResult.Finished;
            clock.Advance(9_999);
            await bot.TickAsync(default);
            Check(expansion.Checks == 0 && game.Moves.Count == 0, "剥皮窗口未超时，保留同一尸体。");
            clock.Advance(1);
            await bot.TickAsync(default);
            await bot.TickAsync(default);
            Check(expansion.Checks == 1 && game.Moves.Count == 1 && bot.State == HuntState.TravelToMerchant,
                "剥皮窗口持续无结果时，在扩容检查后仍可处理满包。");
            return;
        }

        game.Loot = skinnable with { Corpse = null };
        await bot.TickAsync(default);
        Check(expansion.Checks == 0, "本轮先确认剥皮结果。");
        expansion.Run = () =>
        {
            maintenance.Supplies = Supplies(free: 7, arrows: 2000);
            return expansion.Checks == 1 ? BagExpansionResult.Sent : BagExpansionResult.Finished;
        };
        await TickUntilAsync(bot, clock, () => expansion.Checks == 2);
        Check(game.Moves.Count == 0 && maintenance.Events.Count == 0, "剥皮完成后先扩容，扩出空格后无需清包。");
    }

    private sealed class BagExpansionFake : IHuntBagExpansionSession
    {
        internal int Checks;
        internal Func<BagExpansionResult>? Run;
        public Task<BagExpansionResult> TryExpandBagsAsync(HuntWorld world, CancellationToken token)
        {
            Checks++;
            return Task.FromResult(Run?.Invoke() ?? BagExpansionResult.Finished);
        }
    }
}
