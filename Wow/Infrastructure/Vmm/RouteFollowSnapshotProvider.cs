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

    // Calls are serialized by the child command loop.
    public async Task<RouteFollowPose> ReadAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (_closed) throw SessionChanged();
            RouteFollowObservation sample;
            try { sample = capture(); }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
            {
                token.ThrowIfCancellationRequested();
                if (_published is not null) return _published;
                await Task.Delay(50, token).ConfigureAwait(false);
                continue;
            }
            token.ThrowIfCancellationRequested();
            if (sample.SessionChanged || sample.Process != _process || sample.Actor is { } actor && actor != _actor)
            {
                _closed = _published is not null;
                _published = null;
                _process = sample.Process;
                _actor = sample.Actor;
                _merged = null;
                if (_closed) throw SessionChanged();
            }
            if (!sample.SessionChanged && sample.Fields is { } fields && sample.Actor is { } owner &&
                owner.Process == _process && owner.Map == fields.Position.MapId)
            {
                _merged = fields.Merge(_merged);
                if (_merged.Camera is { } camera && _merged.IsDead is bool dead)
                    _published = new(_merged.Position, camera, dead);
            }
            if (_published is { } current) return current;
            await Task.Delay(50, token).ConfigureAwait(false);
        }
    }

    private static InvalidOperationException SessionChanged() => new("路径执行期间游戏进程、地图或角色已变化。");
}
