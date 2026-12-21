using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal sealed record SkinningTraining(bool HasKnife, bool Learned)
{
    internal static bool MatchesTitle(string title) => title is "初级剥皮训练师" or "剥皮训练师" or
        "初級剝皮訓練師" or "剝皮訓練師" or "Apprentice Skinning Trainer" or "Skinning Trainer";

    // A wide horizontal corner radius can stop the walker above the next step on a ramp.
    internal static RouteExecutionRequest TrainerWalk(CoordinateRoute route, RouteExecutionRequest request)
    {
        return request with { CornerReachOverride = Corner };

        decimal? Corner(int index)
        {
            if (request.CornerReachOverride?.Invoke(index) is { } special) return special;
            var previous = index == 0 ? route.Start : route.Waypoints[index - 1];
            return Math.Abs(route.Waypoints[index].Z - previous.Z) > 1m
                ? Math.Min(.85m, request.CornerReachDistance ?? .85m) : null;
        }
    }

    internal static CleanupNpcBinding? Nearest(IEnumerable<CampNpc> npcs, uint map, HuntRoutePoint origin)
    {
        var trainer = npcs.Where(n => n.IsValid && n.MapId == map && n.Services.HasFlag(CampNpcServices.Skinning))
            .MinBy(n => PathRecordingBuffer.Distance(origin, n.Position));
        return trainer is null ? null : new(trainer.EntryId, trainer.Name, map)
        {
            Position = trainer.Position, SellsGoods = trainer.Services.HasFlag(CampNpcServices.Vendor)
        };
    }
}

internal interface ISkinningSession
{
    Task<SkinningTraining?> CheckSkinningAsync(HuntWorld frame, CancellationToken token);
    Task<CleanupNpcBinding?> FindTrainerAsync(HuntWorld frame, CancellationToken token);
    Task<bool> BuyKnifeAsync(HuntWorld frame, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token);
    Task<bool> TrainAsync(HuntWorld frame, CleanupNpcBinding trainer, CancellationToken token);
}
