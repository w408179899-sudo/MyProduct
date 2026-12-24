using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task SmoothApproachContinuityAsync(bool switchMonster, bool blocked = false)
    {
        var first = FreeMonster("小型峭壁野猪", 15, 82);
        var second = FreeMonster("小型峭壁野猪", 15, 50) with { Position = new(50, 32, 0) };
        var original = switchMonster ? first : second;
        var game = FreeGame(original);
        var clock = new Clock();
        var trace = new GroundTrace((_, end) => blocked && end.Y > 1 ? null : new GroundSample(end, 2.5));
        var nav = new FakeHuntNavigation
        {
            Direct = (_, _) => switchMonster,
            ClearShot = true,
            ApproachTrace = trace,
            Local = (start, end, _) => new CoordinateRoute(start.MapId, start.Point, [new(18, 0, 0), end], 65)
            {
                SmoothGround = new(() => trace, HuntMonsterObstacles.Empty)
            }
        };
        var bot = FreeBot(game, clock, nav, SmartSettings with { SmoothNavigation = true });
        var input = new RouteExecutionTests.SimulatedInput(0, 10) { YawDegreesPerCount = 1 / 4.45 };
        var observed = false;
        var refreshed = false;
        var frames = 0;
        game.FollowMovement = async (walk, keepMoving, token) =>
        {
            Check(walk.SmoothPursuit && walk.SmoothGround is not null, "流畅接近必须带地面起步。");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var refresh = walk.RefreshRoute!;
            var follower = new RouteFollower(async ct =>
            {
                if (++frames > 32) throw new InvalidOperationException("未能完成找怪换路。");
                if (input.Walking)
                {
                    game.World = game.World with
                    {
                        Position = Position(new(5 + frames * .1m, 0, 0)), ForwardYaw = input.Yaw,
                        PlayerInCombat = false
                    };
                    game.Monsters = new(Scope, switchMonster && !observed ? [first, second] : [second]);
                    clock.Advance(600);
                }
                var proceed = await keepMoving(game.World, ct);
                if (input.Walking)
                {
                    Check(proceed != blocked, "只能在已验证的路径上继续前进。");
                    observed = true;
                }
                if (!proceed || refreshed && input.Moves.Count != 0) stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return new(game.World.Position, new(input.Yaw, input.Pitch, clock.GetUtcNow()), false);
            }, input, dragOptions: new(PathPollMs: 0, YawPixelsPerDegree: 4.45) { PrecisionTurning = true });
            try
            {
                await follower.ExecuteAsync(walk with { RefreshRoute = (pose, final, ct) =>
                {
                    var next = refresh(pose, final, ct);
                    if (next is null) return null;
                    Check(next.SmoothGround is not null && next.Waypoints.SequenceEqual([second.Position!.Value]),
                        "换目标或绕路切直线时必须保留可用地面。");
                    refreshed = true;
                    return next;
                } }, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested) { }
            return HuntMove.Interrupted;
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await bot.TickAsync(deadline.Token);
        Check(observed && refreshed != blocked && input.Starts == 1 && !input.Walking && !input.Right &&
            game.Moves.Count == 1 && (blocked || input.Moves.Count > 0),
            "直追与换怪应只按下一次 W，地面未确认时必须中止。");
    }
}
