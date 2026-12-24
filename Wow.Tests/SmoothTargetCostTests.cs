using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task SmoothSmartTurnCostAsync()
    {
        foreach (var (smooth, yaw, forward) in new (bool, double?, bool)[]
            { (true, 359, true), (true, 180, false), (true, null, false), (false, 359, false) })
        {
            var ahead = FreeMonster("前方", 15, 56);
            var behind = FreeMonster("后方", 15, -50);
            var game = FreeGame(ahead, behind);
            game.World = game.World with { ForwardYaw = yaw };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation { ClearShot = true },
                SmartSettings with { SmoothNavigation = smooth });
            await bot.TickAsync(default);
            Check(game.Moves.Single().Route.Points[^1] == (forward ? ahead : behind).Position,
                $"流畅选怪需计入转向代价，缺少朝向或关闭流畅时沿用原有距离判断。smooth={smooth}, yaw={yaw}");
        }
    }

    internal static async Task SmoothSmartReturnAsync()
    {
        // Replay the estimated attack walks of the 08:42:30 and 08:42:33 comparisons.
        var a = FreeMonster("小型峭壁野猪", 15, 93.08m);
        var b = FreeMonster("小型峭壁野猪", 15, 74.41m);
        var game = FreeGame(a);
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var bot = new HuntController(SmartSettings with { SmoothNavigation = true }, game, log, [], [],
            clock, new FakeHuntNavigation { ClearShot = true });
        game.FollowMovement = async (_, keep, token) =>
        {
            game.Monsters = new(Scope, [a, b]);
            clock.Advance(550);
            await keep(game.World, token);
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(log.Entries.Any(e => e.EventName == "hunt.smart.compare" && Equals(e.Fields["switch"], true) &&
            Equals(e.Fields["candidateId"], b.Id)), "初次节省 18.67 码，应允许切换。");

        game.Monsters = new(Scope, [b]);
        game.FollowMovement = async (_, keep, token) =>
        {
            game.World = game.World with { Position = Position(new(7.97m, 0, 0)) };
            var returning = a with { Position = new(60.59m, 0, 0) };
            clock.Advance(2587);
            game.Monsters = new(Scope, [b, returning]);
            Check(await keep(game.World, token), "刚刚换怪又反向节省 13.82 码时应留在新路线。");
            clock.Advance(550);
            game.Monsters = new(Scope, [b, returning]);
            await keep(game.World, token);
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(log.Entries.Any(e => e.EventName == "hunt.smart.retain" && Equals(e.Fields["candidateId"], a.Id) &&
            e.Fields["returnCost"] is double and > 0), "需要记录短期回切成本。");
        Check(log.Entries.Any(e => e.EventName == "hunt.smart.compare" && Equals(e.Fields["switch"], true) &&
            Equals(e.Fields["candidateId"], a.Id)), "回切成本过期后应允许重新选择旧目标。");
    }

    internal static async Task SmoothSmartImmediateAsync()
    {
        var forward = FreeMonster("前方", 15, 34);
        var immediate = FreeMonster("可直接打", 15, -26);
        foreach (var defend in new[] { false, true })
        {
            var first = defend ? forward with { Target = Scope.Player } : forward;
            var game = FreeGame(first, immediate);
            game.World = game.World with { ForwardYaw = 0 };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation { ClearShot = true },
                SmartSettings with { SmoothNavigation = true });
            await bot.TickAsync(default);
            Check(game.FacedPoints.Contains((defend ? first : immediate).Position!.Value),
                "立即可打时忽略转向成本，自卫仍然优先。");
        }
        var moving = FreeGame(forward);
        var log = new InMemoryAppLogger();
        var clock = new Clock();
        var controller = new HuntController(SmartSettings with { SmoothNavigation = true }, moving, log, [], [],
            clock, new FakeHuntNavigation { ClearShot = true });
        moving.FollowMovement = async (_, keep, token) =>
        {
            moving.Monsters = new(Scope, [forward, immediate]);
            clock.Advance(210);
            await keep(moving.World with { ForwardYaw = 0 }, token);
            return HuntMove.Interrupted;
        };
        await controller.TickAsync(default);
        Check(log.Entries.Any(e => e.EventName == "hunt.smart.compare" && Equals(e.Fields["switch"], true) &&
            Equals(e.Fields["candidateId"], immediate.Id)), "途中发现可立即攻击的目标时，不能因其在身后放弃。");
    }
}
