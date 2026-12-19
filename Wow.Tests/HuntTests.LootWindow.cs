using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task DelayedCorpseAsync()
    {
        foreach (var missing in new[] { true, false })
        {
            var (game, clock, bot, log, loot) = await StartLootInteractionAsync(false, delayed: true);
            game.Loot = loot with { Corpse = missing ? null : loot.Corpse! with { Lootable = false, Skinnable = false } };
            clock.Advance(1_999);
            await bot.TickAsync(default);
            Check(game.LootActions.Count == 0 && log.Entries.All(e => e.EventName != "hunt.loot.skipped"),
                "尸体或掉落标志延迟时保留原目标。");
            clock.Advance(1);
            await bot.TickAsync(default);
            Check(log.Entries.Any(e => e.EventName == "hunt.loot.skipped" && Equals(e.Fields["target"], loot.Id) &&
                Equals(e.Fields["reason"], missing ? "corpse_missing" : "no_loot_or_skin")), "两秒后区分未见尸体与无掉落标志。");
        }
    }

    internal static async Task LootSnapshotRecoveryAsync()
    {
        var delayed = await StartLootInteractionAsync(false, delayed: true);
        delayed.Clock.Advance(800);
        await delayed.Bot.TickAsync(default);
        delayed.Clock.Advance(700);
        delayed.Game.Loot = delayed.Loot;
        await delayed.Bot.TickAsync(default);
        Check(delayed.Game.LootTargets.SequenceEqual([delayed.Loot.Id]), "第 1.5 秒可拾取时立即交互。");

        foreach (var submitted in new[] { false, true })
        {
            var (game, clock, bot, log, loot) = await StartLootInteractionAsync(false, delayed: !submitted);
            clock.Advance(900);
            if (!submitted) await bot.TickAsync(default);
            game.LootRead = (id, _) =>
            {
                clock.Advance(2_000);
                throw new HuntSnapshotTimeoutException("hunt.loot", id);
            };
            await bot.TickAsync(default);
            clock.Advance(26_000);
            game.LootRead = null;
            game.MonsterRead = _ => throw new HuntSnapshotTimeoutException("hunt.monsters", Guid.Empty);
            await bot.TickAsync(default);
            game.MonsterRead = null;
            clock.Advance(4_000);
            game.Loot = loot;
            await bot.TickAsync(default);
            game.Loot = loot with { Corpse = loot.Corpse! with { Lootable = false } };
            await bot.TickAsync(default);
            Check(game.LootTargets.SequenceEqual([loot.Id]) &&
                log.Entries.Any(e => e.EventName == "hunt.loot.confirmed" && e.Fields.GetValueOrDefault("evidence") is "loot_flag_cleared") &&
                log.Entries.Any(e => e.EventName == "hunt.loot.snapshot_paused" && Equals(e.Fields["channel"], "hunt.monsters")) &&
                log.Entries.All(e => e.EventName is not ("hunt.loot.open_timeout" or "hunt.loot.unconfirmed")),
                "连续快照中断后处理原尸体，已提交的交互只能确认，不能重发。");
        }
    }

    internal static async Task LootPossessionLimitAsync()
    {
        var (game, _, bot, log, loot) = await StartLootInteractionAsync(openWindow: true);
        var limited = loot with { Limit = new(247834, 1, 1) };
        game.Loot = limited with { Busy = true };
        await bot.TickAsync(default);
        game.Loot = limited with { Limit = new(247834, 1, 2) };
        await bot.TickAsync(default);
        Check(game.LootActions.Count == 1, "忙碌或未达到持有上限时不移动。");
        game.Loot = limited;
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot, HuntLootAction.StepAway]) &&
            log.Entries.All(e => e.EventName != "hunt.loot.confirmed"), "达到持有上限时立即短按一次 W，不记成功。");
    }

    internal static async Task LootWindowDeadlineContinuesHuntingAsync()
    {
        var (game, clock, bot, logger, loot) = await StartLootInteractionAsync(openWindow: true);
        game.Monsters = new(Scope, [FreeMonster("下一只", 15, 4)]);
        clock.Advance(150);
        await bot.TickAsync(default);
        Check(logger.Entries.All(entry => entry.EventName != "hunt.loot.window_close_requested"),
            "拾取窗口持续打开时不发送 Esc。");
        clock.Advance(1_349);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1, "同一具尸体的窗口未满等待时限，保持当前目标。");
        clock.Advance(1);
        await bot.TickAsync(default);
        await bot.TickAsync(default);

        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemy]) &&
            game.LootActions.SequenceEqual([HuntLootAction.Loot]) &&
            logger.Entries.Any(entry => entry.EventName == "hunt.loot.window_skipped" &&
                Equals(entry.Fields["target"], loot.Id) && Equals(entry.Fields["reason"], "window_timeout")) &&
            logger.Entries.All(entry => entry.EventName != "hunt.loot.window_close_requested"),
            "同一窗口持续打开也会在 1.5 秒结束当前尸体，继续选怪。");
    }

    internal static async Task LootWindowNaturalCloseConfirmsLootAsync()
    {
        var (game, clock, bot, log, loot) = await StartLootInteractionAsync(openWindow: true);
        clock.Advance(450);
        await bot.TickAsync(default);
        Check(log.Entries.All(entry => entry.EventName is not ("hunt.loot.window_close_requested" or "hunt.loot.confirmed")),
            "等待自动拾取时，不发送 Esc 也不提前确认。");

        game.Loot = loot with { WindowOpen = false, OwnWindow = false, Corpse = loot.Corpse! with { Lootable = false } };
        await bot.TickAsync(default);
        Check(log.Entries.Any(entry => entry.EventName == "hunt.loot.confirmed") &&
            game.LootActions.SequenceEqual([HuntLootAction.Loot]), "窗口自动关闭后，按同一具尸体的快照确认拾取。");
        var fields = log.Entries.Single(e => e.EventName == "hunt.loot.confirmed").Fields;
        Check(fields.GetValueOrDefault("evidence") is "window_closed" && fields["windowSeen"] is true &&
            fields["submitted"] is true && fields["phase"] is "WaitLoot" && fields["stepId"] is long,
            "确认时应区分窗口关闭和未见窗口时掉落标记消失。");
    }

    internal static async Task LootOpenDeadlineCancelsSnapshotWaitAsync()
    {
        var (game, _, bot, log, loot) = await StartLootInteractionAsync(openWindow: false);
        game.LootRead = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return loot;
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await bot.TickAsync(stop.Token);
        Check(log.Entries.Any(entry => entry.EventName == "hunt.loot.open_timeout" && Equals(entry.Fields["target"], loot.Id)),
            "开窗等待到期时取消本轮尸体快照等待，并记录原尸体。");
        var timeout = log.Entries.Single(e => e.EventName == "hunt.loot.open_timeout").Fields;
        Check(timeout.GetValueOrDefault("waitOutcome") is "deadline_during_read" && timeout["budgetMs"] is 2000d &&
            timeout["submitted"] is true && timeout["windowSeen"] is false, "等待被取消必须区别于游戏仍显示未拾取。");

        game.LootRead = null;
        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, [FreeMonster("下一只", 15, 4)]);
        await bot.TickAsync(stop.Token);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemy]) &&
            game.LootActions.SequenceEqual([HuntLootAction.Loot]), "打开尸体超时后继续选怪，原交互只发一次。");
    }

    private static async Task<(Fake Game, Clock Clock, HuntController Bot,
        InMemoryAppLogger Log, HuntLoot Loot)> StartLootInteractionAsync(bool openWindow, bool delayed = false)
    {
        var unit = FreeMonster("窗口里留有物品的尸体", 15, 2);
        var clock = new Clock();
        var game = FreeGame(unit);
        var log = new InMemoryAppLogger();
        var bot = new HuntController(Settings, game, log, [], [], clock, new FakeHuntNavigation());
        await bot.TickAsync(default);
        ConfirmTarget(game, unit);
        await bot.TickAsync(default);

        var corpse = new HuntLootCorpse(unit.Position!.Value, Lootable: true, Skinnable: true);
        var loot = LootFrame(unit.Id, Start, corpse) with { SoftInteract = unit.Id };
        game.World = game.World with { Target = new(unit.Id, 0, false, true, unit.Position) };
        game.Monsters = new(Scope, []);
        game.Loot = delayed ? loot with { Corpse = null } : loot;
        await bot.TickAsync(default);
        if (delayed) return (game, clock, bot, log, loot);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot]), "先通过正常流程发送拾取交互键。");

        if (!openWindow) return (game, clock, bot, log, loot);

        clock.Advance(1_999);
        game.World = game.World with { Target = NoTarget };
        loot = loot with { Selected = Guid.Empty, WindowOpen = true, OwnWindow = true };
        game.Loot = loot;
        await bot.TickAsync(default);
        return (game, clock, bot, log, loot);
    }
}
