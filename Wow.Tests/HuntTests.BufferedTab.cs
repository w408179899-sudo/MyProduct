using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FreeHuntBufferedTabRetriesAtOuterBoundaryAsync()
    {
        foreach (var stop in new[] { 30, 45 })
        {
            var candidate = FreeMonster("选怪缓冲目标", 15, stop);
            var wrong = FreeMonster("锁错的另一只怪", 15, 5);
            var game = FreeGame(candidate);
            var clock = new Clock();
            var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = stop };
            var bot = FreeBot(game, clock, new FakeHuntNavigation(), settings);
            await bot.TickAsync(default);

            MoveCandidate(stop + 3);
            clock.Advance(349);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 1 && game.Moves.Count == 0, "确认窗口内维持停步，只等待本次锁定。");
            clock.Advance(1);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 2 && game.Moves.Count == 0, "候选退到缓冲区时，原地重试 Tab。");

            MoveCandidate(stop + 5);
            ConfirmTarget(game, wrong);
            clock.Advance(350);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 3 && game.Moves.Count == 0 && game.Spells.Count == 0,
                "配置加 5 的边界可原地发键，误锁其他怪时不攻击。");

            MoveCandidate(stop + 5.01m);
            clock.Advance(350);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 3 && game.Moves.Count == 1, "刚超出缓冲区就恢复接近。");

            void MoveCandidate(decimal distance)
            {
                candidate = candidate with { Position = new HuntRoutePoint(distance, 0, 0) };
                game.Monsters = new(Scope, [candidate]);
            }
        }
    }

    internal static async Task FreeHuntBufferedTabKeepsMovingAsync(bool locks)
    {
        var candidate = FreeMonster("接近中的锁怪目标", 15, 60);
        var wrong = FreeMonster("移动时误锁", 15, 8);
        var game = FreeGame(candidate);
        var clock = new Clock();
        var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 };
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), settings);
        var continuedBeyondBuffer = false;
        var continuedFacingAway = false;
        var sentInBuffer = false;
        var keptWalkingAfterWrongLock = false;
        var stopped = false;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            continuedBeyondBuffer = await WalkAtAsync(50.01m, yaw: 0) && game.Inputs.Count == 0;
            continuedFacingAway = await WalkAtAsync(50, yaw: 120, milliseconds: 90) && game.Inputs.Count == 0;
            sentInBuffer = await WalkAtAsync(50, yaw: 0, milliseconds: 90) && game.Inputs.Count == 1;
            ConfirmTarget(game, locks ? candidate : wrong);
            stopped = !await WalkAtAsync(48, yaw: 0);
            if (!locks)
            {
                keptWalkingAfterWrongLock = !stopped && game.Inputs.Count == 1 && game.Spells.Count == 0;
                stopped = !await WalkAtAsync(45, yaw: 0);
            }
            return stopped ? HuntMove.Interrupted : HuntMove.Arrived;

            Task<bool> WalkAtAsync(decimal distance, double yaw, int milliseconds = 750)
            {
                clock.Advance(milliseconds);
                game.World = game.World with { Position = Position(new(60 - distance, 0, 0)) };
                return keepMoving(game.World with { ForwardYaw = yaw }, token);
            }
        };
        await bot.TickAsync(default);
        Check(continuedBeyondBuffer && continuedFacingAway && sentInBuffer,
            "正朝候选前进时在 50 发一次 Tab，50.01 和朝向偏离时均不发键。");
        Check(stopped && game.Moves.Count == 1 && game.Inputs.Count == 1 && game.Spells.Count == 0,
            "一路只启动一次接近，确认锁中或到达 45 时交回挂机主循环。");

        game.FollowMovement = null;
        if (locks)
        {
            game.World = game.World with { Position = Position(new(28, 0, 0)) };
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId]),
                "确认移动中选中的原候选后直接接入战斗。");
        }
        else
        {
            Check(keptWalkingAfterWrongLock, "移动中锁错时仍走到 45，途中没有补 Tab 或出手。");
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Inputs.Count == 2 && game.Spells.Count == 0,
                "走到停步距离后站定重试原候选。");
        }
    }

    internal static async Task FreeHuntBufferedTabFallsBackAfterEmptyLocksAsync()
    {
        var candidate = FreeMonster("缓冲区连续选空", 15, 48);
        var game = FreeGame(candidate);
        var clock = new Clock();
        var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 };
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), settings);
        await bot.TickAsync(default);
        clock.Advance(350);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 2 && game.Moves.Count == 0, "缓冲区第一次空锁后先原地补一次。");

        var reachedInnerRange = false;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            clock.Advance(750);
            var stayedInMotion = await keepMoving(game.World with { ForwardYaw = 0 }, token);
            game.World = game.World with { Position = Position(new(3, 0, 0)) };
            clock.Advance(750);
            reachedInnerRange = stayedInMotion && !await keepMoving(game.World with { ForwardYaw = 0 }, token);
            return HuntMove.Interrupted;
        };
        clock.Advance(350);
        await bot.TickAsync(default);
        Check(reachedInnerRange && game.Inputs.Count == 2 && game.Moves.Count == 1,
            "缓冲区连续两次空锁后，一次走回 45，途中不再按 Tab。");

        game.FollowMovement = null;
        game.Monsters = new(Scope, [candidate with { Position = new HuntRoutePoint(51, 0, 0) }]);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 3 && game.Moves.Count == 1,
            "停在 45 后候选又退回缓冲区，仍原地尝试，避免重新起步。");
    }

    internal static async Task FreeHuntBufferedTabResumesWhenTargetMovesCloserAsync()
    {
        var candidate = FreeMonster("自行走回停步距离的怪", 15, 48);
        var game = FreeGame(candidate);
        var clock = new Clock();
        var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 };
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), settings);
        await bot.TickAsync(default);
        clock.Advance(350);
        await bot.TickAsync(default);

        game.Monsters = new(Scope, [candidate with { Position = new HuntRoutePoint(45, 0, 0) }]);
        game.OnFace = () => game.Monsters = new(Scope, [candidate with { Position = new HuntRoutePoint(47, 0, 0) }]);
        clock.Advance(350);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 3 && game.Moves.Count == 0,
            "怪自行回到 45 就完成补距，转向时退到 47 仍可原地发键。");
    }
}
