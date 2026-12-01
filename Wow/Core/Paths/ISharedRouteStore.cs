using System.Text.Json.Serialization;
using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal sealed record SharedRoute(string Name, uint? MapId, HuntRoutePoint[] Points, decimal? BoundStationaryRadius)
{
    public string[] MonsterKillPriorities { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CleanupNpcBinding? CleanupNpc { get; init; }
}

internal interface ISharedRouteStore
{
    IReadOnlyList<SharedRoute> Load();
    SharedRoute Save(SharedRoute draft, SharedRoute? loaded);
    IReadOnlyList<string> SaveMonsterKillPriorities(string name, IReadOnlyList<string> expected, IReadOnlyList<string> priorities);
    bool Delete(string name);
}
