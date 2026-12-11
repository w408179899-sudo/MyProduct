using Wow.Core.Accounts;

namespace Wow.Core.Hunting;

internal sealed record TaxiStation(uint EntryId, uint MapId, int Slot, string ChineseName, string EnglishName,
    HuntRoutePoint Master, HuntRoutePoint Landing)
{
    // The preferred slot orders the search. Boarding verifies the current destination and fare.
    internal static IReadOnlyList<TaxiStation> Catalog { get; } =
    [
        new(2995, 1, 1, "雷霆崖，莫高雷", "Thunder Bluff, Mulgore", new(-1196.750m, 26.078m, 176.949m), new(-1197.210m, 29.710m, 176.950m)),
        new(3310, 1, 2, "奥格瑞玛，杜隆塔尔", "Orgrimmar, Durotar", new(1676.252m, -4313.452m, 61.568m), new(1677.590m, -4315.710m, 61.168m)),
        new(3615, 1, 3, "十字路口，贫瘠之地", "Crossroads, The Barrens", new(-437.137m, -2596.005m, 95.788m), new(-441.800m, -2596.080m, 96.060m)),
        new(6726, 1, 6, "葬影村，凄凉之地", "Shadowprey Village, Desolace", new(-1770.370m, 3262.193m, 5.109m), new(-1767.640m, 3263.890m, 4.940m)),
        new(12616, 1, 14, "碎木岗哨，灰谷", "Splintertree Post, Ashenvale", new(2305.636m, -2520.149m, 103.810m), new(2302.390m, -2524.550m, 104.281m)),
        new(10378, 1, 17, "陶拉祖营地，贫瘠之地", "Camp Taurajo, The Barrens", new(-2384.084m, -1880.944m, 95.850m), new(-2380.670m, -1882.670m, 95.850m)),
        new(16227, 1, 19, "棘齿城，贫瘠之地", "Ratchet, The Barrens", new(-898.246m, -3769.652m, 11.710m), new(-894.590m, -3773.010m, 11.480m))
    ];

    internal bool MatchesName(string name) => string.Equals(name, ChineseName, StringComparison.Ordinal) ||
        string.Equals(name, EnglishName, StringComparison.OrdinalIgnoreCase);
}

internal interface IHuntTaxiSession
{
    Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
        Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token);
}
