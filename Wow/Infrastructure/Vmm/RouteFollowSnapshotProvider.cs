using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct RouteActor(RouteProcess Process, ulong GuidLow, ulong GuidHigh);
internal sealed record RouteFollowFields(RoutePosition Position, RouteCamera? Camera, bool? IsDead);
internal readonly record struct RouteFollowObservation(RouteProcess? Process, RouteActor? Actor, RouteFollowFields? Fields,
    bool SessionChanged = false);

// The child owns this Stable channel for the duration of one account and one DMA connection.
internal sealed class RouteFollowSnapshotProvider(Func<RouteFollowObservation> capture)
{
    private RouteProcess? _process;
    private RouteActor? _actor;
    private RouteFollowPose? _published;
    private RouteFollowFields? _merged;

    // Calls are serialized by the child command loop.
    public async Task<RouteFollowPose> ReadAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var sample = capture();
            var differentMap = _published is { } published && sample.Fields is { } observed &&
                published.Position.MapId != observed.Position.MapId;
            if (sample.SessionChanged || differentMap || sample.Process != _process || sample.Actor is { } actor && actor != _actor)
            {
                if (_published is not null) throw new InvalidOperationException("路径执行期间游戏进程、地图或角色已变化。");
                _process = sample.Process;
                _actor = sample.Actor;
                _merged = null;
            }
            token.ThrowIfCancellationRequested();
            if (sample.Fields is { } fields)
            {
                var previous = _merged is { } last && last.Position.MapId == fields.Position.MapId ? last : null;
                _merged = fields with { Camera = fields.Camera ?? previous?.Camera, IsDead = fields.IsDead ?? previous?.IsDead };
                if (_merged.Camera is { } camera && _merged.IsDead is bool dead)
                    _published = new(_merged.Position, camera, dead);
            }
            if (_published is { } current) return current;
            await Task.Delay(50, token).ConfigureAwait(false);
        }
    }
}
