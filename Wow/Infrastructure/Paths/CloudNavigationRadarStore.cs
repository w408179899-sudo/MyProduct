using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

// The worker gets a private run snapshot. The cloud editor uses the same store as an isolated draft.
internal sealed class CloudNavigationRadarStore(int clientBuild, IEnumerable<NavigationRadarMap> maps) : INavigationRadarStore
{
    private readonly Dictionary<uint, NavigationRadarMap> _maps = maps.Where(map => map.ClientBuild == clientBuild)
        .ToDictionary(map => map.MapId);

    public NavigationRadarMap Load(uint mapId) => _maps.TryGetValue(mapId, out var map)
        ? map : new(mapId, clientBuild, [], []);

    public Task<NavigationRadarMap> SaveAsync(NavigationRadarMap map, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        JsonNavigationRadarStore.Validate(map);
        if (map.ClientBuild != clientBuild || Load(map.MapId).Revision != map.Revision)
            throw new InvalidOperationException("雷达地图版本已变，请重新打开后再保存。");
        var saved = map with { Revision = Guid.NewGuid() };
        _maps[map.MapId] = saved;
        return Task.FromResult(saved);
    }

    public IEnumerable<NavigationRadarMap> Maps => _maps.Values;
}
