using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct RouteActor(RouteProcess Process, ulong GuidLow, ulong GuidHigh, ulong World, uint Map);
internal sealed record RouteFollowFields(RoutePosition Position, RouteCamera? Camera, bool? IsDead)
{
    internal RouteFollowFields Merge(RouteFollowFields? prior) => this with
    {
        Camera = Camera ?? prior?.Camera,
        IsDead = IsDead ?? prior?.IsDead
    };
}
internal readonly record struct RouteFollowObservation(RouteProcess? Process, RouteActor? Actor, RouteFollowFields? Fields,
    bool SessionChanged = false);

// The child owns this Stable channel for the duration of one account and one DMA connection.
internal sealed class RouteFollowSnapshotProvider(Func<RouteFollowObservation> capture)
{
    private RouteProcess? _process;
    private RouteActor? _actor;
    private RouteFollowPose? _published;
    private RouteFollowFields? _merged;
    private bool _closed;

    public Task<RouteFollowPose> ReadActionAsync(CancellationToken token) => ReadCoreAsync(null, token);
    public Task<RouteFollowPose> ReadAsync(CancellationToken token) => ReadCoreAsync(_merged, token);

    // Calls are serialized by the child command loop.
    private async Task<RouteFollowPose> ReadCoreAsync(RouteFollowFields? pending, CancellationToken token)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (_closed) throw SessionChanged();
            RouteFollowObservation sample;
            try { sample = capture(); }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(25, token).ConfigureAwait(false);
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (sample.SessionChanged || sample.Process != _process || sample.Actor is { } actor && actor != _actor)
            {
                _closed = _published is not null;
                _published = null;
                _process = sample.Process;
                _actor = sample.Actor;
                pending = _merged = null;
                if (_closed) throw SessionChanged();
            }
            if (!sample.SessionChanged && sample.Fields is { } fields && sample.Actor is { } owner &&
                owner.Process == _process && owner.Map == fields.Position.MapId)
            {
                if (TimeProvider.System.GetElapsedTime(started).TotalMilliseconds > 150)
                {
                    pending = null;
                    started = TimeProvider.System.GetTimestamp();
                }
                pending = fields.Merge(pending);
                if (pending.Camera is { } camera && pending.IsDead is bool dead)
                {
                    _merged = pending;
                    _published = new(pending.Position, camera, dead);
                    return _published;
                }
            }
            await Task.Delay(25, token).ConfigureAwait(false);
        }
    }

    private static InvalidOperationException SessionChanged() => new("路径执行期间游戏进程、地图或角色已变化。");
}
