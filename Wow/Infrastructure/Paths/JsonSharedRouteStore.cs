using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Paths;

internal sealed class JsonSharedRouteStore(string path) : ISharedRouteStore
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly JsonProfileFile<SharedRoute> _routes = new(path, "SharedRoutes", "共享路径",
        routes => routes.All(route => route is not null && !string.IsNullOrWhiteSpace(route.Name) && route.Points is not null
            && route.BoundStationaryRadius is null or >= 1 and <= 500
            && (route.CleanupNpc is null || route.CleanupNpc is { IsValid: true, SellsGoods: true } && route.MapId == route.CleanupNpc.MapId)
            && route.MonsterKillPriorities is not null
            && route.MonsterKillPriorities.SequenceEqual(MonsterSelection.NormalizeNames(route.MonsterKillPriorities)))
            && routes.Select(route => route.Name).Distinct(Names).Count() == routes.Length);

    public IReadOnlyList<SharedRoute> Load() => _routes.ReadPublished().OrderBy(route => route.Name, Names).ToArray();

    public SharedRoute Save(SharedRoute draft, SharedRoute? loaded)
    {
        var name = draft.Name.Trim();
        if (name.Length == 0) throw new ArgumentException("路径名不能为空。");
        var saved = draft with { Name = name, Points = draft.Points.ToArray(), MapId = draft.MapId ?? draft.CleanupNpc?.MapId };
        _routes.Update(routes =>
        {
            var existing = routes.SingleOrDefault(route => Names.Equals(route.Name, name));
            saved = saved with { MonsterKillPriorities = existing?.MonsterKillPriorities ?? [] };
            if (existing is not null && loaded is not null && Names.Equals(loaded.Name, name))
            {
                if (loaded.BoundStationaryRadius == draft.BoundStationaryRadius)
                    saved = saved with { BoundStationaryRadius = existing.BoundStationaryRadius };
                if (loaded.CleanupNpc == draft.CleanupNpc)
                    saved = saved with { CleanupNpc = existing.CleanupNpc, MapId = saved.MapId ?? existing.CleanupNpc?.MapId };
                else if (loaded.CleanupNpc != existing.CleanupNpc && existing.CleanupNpc != draft.CleanupNpc)
                    throw new InvalidOperationException("清包路径的 NPC 绑定已被修改，请重新加载路径后再保存。");
            }
            return [.. routes.Where(route => !Names.Equals(route.Name, name)), saved];
        });
        return saved;
    }

    public IReadOnlyList<string> SaveMonsterKillPriorities(string name, IReadOnlyList<string> expected,
        IReadOnlyList<string> priorities)
    {
        var next = MonsterSelection.NormalizeNames(priorities);
        _routes.Update(routes =>
        {
            var existing = routes.SingleOrDefault(route => Names.Equals(route.Name, name))
                ?? throw new InvalidOperationException("复活路径已删除，请重新选择。");
            if (!existing.MonsterKillPriorities.SequenceEqual(expected, MonsterSelection.Names))
                throw new InvalidOperationException("击杀优先级已被修改，请核对当前顺序后重试。");
            return routes.Select(route => route == existing ? route with { MonsterKillPriorities = next } : route).ToArray();
        });
        return next;
    }

    public bool Delete(string name)
    {
        var removed = false;
        _routes.Update(routes =>
        {
            var kept = routes.Where(route => !Names.Equals(route.Name, name)).ToArray();
            removed = kept.Length < routes.Count;
            return kept;
        });
        return removed;
    }
}
