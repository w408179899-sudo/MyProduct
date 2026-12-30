using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task StartupBagRetryAsync()
    {
        foreach (var delay in new[] { 100, 8000 })
        {
            var clock = new Clock();
            var game = FreeGame(FreeMonster("目标", 15, 2));
            var expansion = new BagExpansionFake();
            expansion.Run = () =>
            {
                clock.Advance(delay);
                return expansion.Checks == 1 ? BagExpansionResult.Deferred : BagExpansionResult.Finished;
            };
            var settings = Settings with { Maintenance = new() { BagFilter = new() { Discard = ["破损"] } } };
            var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock,
                new FakeHuntNavigation(), bagExpansion: expansion);
            await bot.TickAsync(default);
            Check(expansion.Checks == 1, "启动先检查背包");
            clock.Advance(300);
            await bot.TickAsync(default);
            Check(expansion.Checks == (delay == 100 ? 2 : 1), "短暂延迟保留重试，超时后停止本轮检查");
        }
    }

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
        game.World = game.World with { Target = new(target.Id, 0, false, true, target.Position) };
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
            clock.Advance(1_499);
            await bot.TickAsync(default);
            Check(expansion.Checks == 0 && game.Moves.Count == 0, "剥皮窗口未超时，保留同一尸体。");
            clock.Advance(1);
            await bot.TickAsync(default);
            await bot.TickAsync(default);
            Check(expansion.Checks == 2 && expansion.FullChecks == 1 && game.Moves.Count == 1 && bot.State == HuntState.TravelToMerchant,
                $"剥皮超时后应先检查扩容再复核满包丢弃，然后出发清包。检查 {expansion.Checks}，满包 {expansion.FullChecks}，移动 {game.Moves.Count}，状态 {bot.State}");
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

    internal static async Task FullBagDiscardAsync(string scenario)
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var repair = Merchant(3290, 20);
        var auction = Merchant(8673, 45) with { CanAuction = true, SellsGoods = false };
        var service = new MaintenanceFake(game)
        {
            Supplies = Supplies(scenario == "repair" ? 2 : 0, 2000) with { NeedsRepair = scenario == "repair" },
            OnAuction = (_, _, _) => new AuctionListingResult(1, 1, 1) { WindowClosed = true }
        };
        service.OnService = (_, work, _) =>
        {
            Check(work == MerchantServices.Repair, "不能向商人出售。");
            service.Supplies = service.Supplies with { NeedsRepair = false };
            return Task.FromResult(new MerchantSaleResult(0, [], [], null) { Repair = RepairOutcome.Repaired });
        };
        var expansion = new BagExpansionFake();
        expansion.Run = () =>
        {
            Check(service.Events.Count == 0 && game.Moves.Count == 0, "满包清理前不能出发");
            if (expansion.Checks == 1) return BagExpansionResult.Deferred;
            if (scenario != "freed" || expansion.Checks > 2) return BagExpansionResult.Finished;
            service.Supplies = Supplies(1, 2000);
            return BagExpansionResult.Sent;
        };
        var config = Settings with { Maintenance = new() { RepairNpc = repair, AuctionNpc = auction,
            BagFilter = new() { AllAuction = true } } };
        var bot = new HuntController(config, game, logger, [], [], clock, new FakeHuntNavigation(), service, expansion);
        for (var i = 0; i < 35 && !service.Events.Contains("auction:8673"); i++)
        {
            clock.Advance(1000);
            await bot.TickAsync(default);
            if (logger.Entries.Any(e => e.EventName == "hunt.maintenance.resumed")) break;
        }
        Check(scenario switch
        {
            "freed" => expansion.FullChecks >= 2 && service.Events.Count == 0 && service.InventoryReads == 0,
            "full" => expansion.FullChecks >= 2 && service.Events.Contains("auction:8673"),
            _ => expansion.FullChecks == 0 && service.Work.SequenceEqual([MerchantServices.Repair]) && service.InventoryReads == 0
        }, $"满包清理 {scenario}，检查 {expansion.FullChecks}，服务 {string.Join(",", service.Events)}");
    }

    private sealed class BagExpansionFake : IHuntBagExpansionSession
    {
        internal int Checks, FullChecks;
        internal Func<BagExpansionResult>? Run;
        public Task<BagExpansionResult> TryExpandBagsAsync(HuntWorld world, CancellationToken token, bool fullBag = false)
        {
            if (fullBag) FullChecks++;
            Checks++;
            return Task.FromResult(Run?.Invoke() ?? BagExpansionResult.Finished);
        }
    }
}
