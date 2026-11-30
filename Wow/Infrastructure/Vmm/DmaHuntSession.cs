using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaHuntSession(WowSkillSnapshotProvider snapshots, IKeyboardInput input,
    IInputStateReset reset, Func<string, CancellationToken, Task<OperationResult>> typeText) : IHuntSession
{
    private static readonly TimeSpan Tap = TimeSpan.FromMilliseconds(45);
    // These are normal client actions through chat, guarded again by the client after typing.
    private const string ReleaseSpirit = "/run if UnitIsDead(\"player\") and not UnitIsGhost(\"player\") then RepopMe() end";
    private const string ReclaimCorpse = "/run if UnitIsGhost(\"player\") and GetCorpseRecoveryDelay()==0 and StaticPopup_Visible and StaticPopup_Visible(\"RECOVER_CORPSE\") then RetrieveCorpse() end";

    public Task<HuntWorld> ReadWorldAsync(CancellationToken token) => snapshots.ReadWorldAsync(token);
    public Task<HuntMonsters> ReadMonstersAsync(CancellationToken token) => snapshots.ReadMonstersAsync(token);
    public Task<SkillCombatFrame> ReadAsync(CancellationToken token) => snapshots.ReadAsync(token);
    public Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected, uint spellId, CancellationToken token)
        => snapshots.TryCastAsync(expected, spellId, token);

    public Task<bool> TryInputAsync(HuntWorld expected, HuntInput action, CancellationToken token) =>
        snapshots.TryHuntInputAsync(expected, async (now, cancellation) => action switch
        {
            HuntInput.SelectEnemy when now is { Life: HuntLife.Alive, SelectKey: { } key } &&
                key == expected.SelectKey && now.Target.Id == expected.Target.Id =>
                (await input.PressKeyAsync(key, Tap, cancellation).ConfigureAwait(false)).Success,
            HuntInput.Loot when now is { Life: HuntLife.Alive, InteractKey: { } key, Target: { Health: 0, Lootable: true } } &&
                now.Target.Id == expected.Target.Id && key == expected.InteractKey =>
                (await input.PressKeyAsync(key, Tap, cancellation).ConfigureAwait(false)).Success,
            HuntInput.ReleaseSpirit when now.Life == HuntLife.Dead =>
                await SendChatCommandAsync(ReleaseSpirit, cancellation).ConfigureAwait(false),
            HuntInput.ReclaimCorpse when now is { Life: HuntLife.Ghost, Corpse: { } corpse } &&
                corpse.MapId == now.Position.MapId && RouteFollower.Distance(now.Position.Point, corpse.Point) <= 5 =>
                await SendChatCommandAsync(ReclaimCorpse, cancellation).ConfigureAwait(false),
            _ => false
        }, token);

    public async Task<HuntMove> MoveAsync(HuntWorld expected, RouteExecutionRequest request,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token)
        => await RunMovementAsync(expected, keepMoving, async (follower, cancellation) =>
        {
            await follower.ExecuteAsync(request, cancellation).ConfigureAwait(false);
            return HuntMove.Arrived;
        }, token).ConfigureAwait(false);

    public Task<HuntMove> FaceAsync(HuntWorld expected, HuntRoutePoint target, CancellationToken token) =>
        RunMovementAsync(expected,
            (current, _) => Task.FromResult(current.Target.Id == expected.Target.Id &&
                current.Target is { Eligible: true, Health: > 0, Position: { } position } && RouteFollower.Distance(position, target) < 3),
            async (follower, cancellation) => await follower.FaceAsync(target, cancellation).ConfigureAwait(false)
                ? HuntMove.Arrived : HuntMove.Interrupted, token);

    private async Task<HuntMove> RunMovementAsync(HuntWorld expected, Func<HuntWorld, CancellationToken, Task<bool>> keepMoving,
        Func<RouteFollower, CancellationToken, Task<HuntMove>> move, CancellationToken token)
    {
        try
        {
            var follower = new RouteFollower(ReadMovementPoseAsync, input, dragOptions: RouteDragOptions.FromEnvironment());
            return await move(follower, token).ConfigureAwait(false);
        }
        catch (MoveStopped stop) { return stop.Result; }

        async Task<RouteFollowPose> ReadMovementPoseAsync(CancellationToken cancellation)
        {
            var world = await ReadWorldAsync(cancellation).ConfigureAwait(false);
            if (world.Session.Player == expected.Session.Player &&
                world.Session.ProcessId == expected.Session.ProcessId && world.Session.Module == expected.Session.Module &&
                expected.Life == HuntLife.Alive && world.Life != HuntLife.Alive)
                throw new MoveStopped(HuntMove.Died);
            if (world.Session != expected.Session) throw new MoveStopped(HuntMove.Interrupted);
            if (world.Life != expected.Life || !await keepMoving(world, cancellation).ConfigureAwait(false))
                throw new MoveStopped(HuntMove.Interrupted);

            var (scope, pose) = await snapshots.ReadPoseAsync(cancellation).ConfigureAwait(false);
            if (scope != expected.Session) throw new MoveStopped(HuntMove.Interrupted);
            if (pose.IsDead && expected.Life == HuntLife.Alive) throw new MoveStopped(HuntMove.Died);
            // Ghost movement is allowed only while the official world state matches the original ghost.
            return expected.Life == HuntLife.Ghost ? pose with { IsDead = false } : pose;
        }
    }

    public async Task ReleaseAsync(CancellationToken token)
    {
        if (!(await reset.ReleaseAllAsync(token).ConfigureAwait(false)).Success)
            throw new InvalidOperationException("挂机无法释放键鼠输入。");
    }

    private async Task<bool> SendChatCommandAsync(string command, CancellationToken token)
    {
        // The client must start with normal movement focus. Cancel a partially entered command if the worker stops.
        if (!(await input.PressKeyAsync("Enter", Tap, token).ConfigureAwait(false)).Success) return false;
        var submitted = false;
        try
        {
            if (!(await input.PressKeyAsync("Ctrl+A", Tap, token).ConfigureAwait(false)).Success ||
                !(await typeText(command, token).ConfigureAwait(false)).Success) return false;
            submitted = (await input.PressKeyAsync("Enter", Tap, token).ConfigureAwait(false)).Success;
            return submitted;
        }
        finally
        {
            if (!submitted)
            {
                using var abort = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await input.PressKeyAsync("Escape", Tap, abort.Token).ConfigureAwait(false);
            }
        }
    }

    private sealed class MoveStopped(HuntMove result) : Exception
    {
        internal HuntMove Result { get; } = result;
    }
}
