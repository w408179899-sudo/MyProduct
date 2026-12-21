using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task AreaResumeAsync()
    {
        var game = FreeGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var center = new HuntRoutePoint(80, 0, 0);
        var service = new MaintenanceFake(game) { Supplies = Supplies(5, 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(5, 2000);
            return Task.FromResult(new MerchantSaleResult(1, [], [], null));
        };
        var config = Settings with
        {
            Mode = HuntMode.Path,
            HuntAreas = [new(new(1, Start), 5), new(new(1, center), 10)],
            Maintenance = new() { CleanupNpc = Merchant(3488, 140) }
        };
        var bot = new HuntController(config, game, log, [], [], clock, new FakeHuntNavigation(), service);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == center, "到达第二点");
        game.World = game.World with { Position = Position(new(86, 0, 0)) };
        service.Supplies = Supplies(0, 2000);
        clock.Advance(31000);
        await TickUntilAsync(bot, clock, () => log.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"));
        Check(game.World.Position.Point == center && service.Events.Count == 3, "清包后返回第二点的圆心");
        await ObserveRevivalAsync(bot, game, Start);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == center, "复活后仍回第二点");
        var edge = FreeMonster("边界", 15, 90);
        game.Monsters = new(Scope, [edge]);
        await bot.TickAsync(default);
        Check(game.Inputs.Last() == HuntInput.SelectEnemy, "第二点使用自己的十米半径");
        var moved = edge with { Position = new(91, 0, 0) };
        ConfirmTarget(game, moved);
        game.Monsters = new(Scope, [moved]);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0, "确认锁定时已越界不能起手");
    }

    internal static async Task AreaLoopAsync()
    {
        var settings = JsonSerializer.Deserialize<AccountAutomationSettings>("""
            {"Mode":1,"AutoHuntEnabled":true,"HuntAreas":[
              {"Center":{"MapId":1,"Point":{"X":0}},"Radius":5},
              {"Center":{"MapId":1,"Point":{"X":80}},"Radius":10}]}
            """)!.Normalize();
        var game = FreeGame(FreeMonster("outside", 15, 6));
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), settings);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 0, "圈外近怪不能选中");
        await bot.TickAsync(default);
        Check(game.World.Position.Point.X == 80 && game.Inputs.Count == 0, "忽略沿途怪到下一点");
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.World.Position.Point.X == 0, "末点回首点");
    }
}
