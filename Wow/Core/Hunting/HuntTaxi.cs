using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal sealed record TaxiStation(uint EntryId, uint MapId, int Slot, string ChineseName, string EnglishName,
    HuntRoutePoint Master, HuntRoutePoint Landing)
{
    // Slot is a character observation. HintSlot only permits planning and a live lookup.
    internal int HintSlot { get; init; }
    internal bool Verified { get; init; }
    internal Rectangle HoverHint { get; init; }
    internal int SearchSlot => Slot > 0 ? Slot : HintSlot;

    internal const uint OrgrimmarEntry = 3310;

    // Kalimdor MCNK area 1637. Each terrain chunk spans 100/3 yards from its upper edge.
    internal static bool InOrgrimmar(HuntRoutePoint point)
    {
        var x = decimal.Ceiling(point.X * .03m);
        var y = decimal.Ceiling(point.Y * .03m);
        return x switch
        {
            43 => y is >= -136 and <= -125,
            44 => y is >= -136 and <= -124,
            45 => y is >= -137 and <= -124,
            46 => y is >= -137 and <= -122,
            47 => y is >= -137 and <= -121,
            48 => y is >= -137 and <= -120,
            49 => y is >= -137 and <= -119,
            50 => y is >= -138 and <= -118,
            51 => y is >= -139 and <= -118,
            52 => y is >= -141 and <= -117,
            53 => y is >= -142 and <= -116,
            54 => y is >= -143 and <= -116,
            55 => y is >= -145 and <= -117,
            56 => y is >= -146 and <= -118,
            57 or 58 or 59 => y is >= -148 and <= -119,
            60 => y is >= -148 and <= -120,
            61 => y is >= -148 and <= -121,
            62 => y is >= -148 and <= -135 or >= -130 and <= -121,
            63 => y is >= -148 and <= -135 or >= -130 and <= -122,
            64 => y is >= -148 and <= -135,
            >= 65 and <= 68 => y is >= -146 and <= -135,
            _ => false
        };
    }

    internal static bool RequiresOrgrimmarFlight(RoutePosition start, HuntRoutePoint destination) =>
        start.MapId == 1 && InOrgrimmar(destination) && !InOrgrimmar(start.Point);

    // The preferred slot orders the search. Boarding verifies the current destination and fare.
    internal static IReadOnlyList<TaxiStation> Catalog { get; } =
    [
        new(2995, 1, 1, "雷霆崖，莫高雷", "Thunder Bluff, Mulgore", new(-1196.750m, 26.078m, 176.949m), new(-1197.210m, 29.710m, 176.950m)),
        new(OrgrimmarEntry, 1, 2, "奥格瑞玛，杜隆塔尔", "Orgrimmar, Durotar", new(1676.252m, -4313.452m, 61.568m), new(1677.590m, -4315.710m, 61.168m)),
        new(3615, 1, 3, "十字路口，贫瘠之地", "Crossroads, The Barrens", new(-437.137m, -2596.005m, 95.788m), new(-441.800m, -2596.080m, 96.060m)),
        new(6726, 1, 6, "葬影村，凄凉之地", "Shadowprey Village, Desolace", new(-1770.370m, 3262.193m, 5.109m), new(-1767.640m, 3263.890m, 4.940m)),
        new(12616, 1, 14, "碎木岗哨，灰谷", "Splintertree Post, Ashenvale", new(2305.636m, -2520.149m, 103.810m), new(2302.390m, -2524.550m, 104.281m)),
        new(10378, 1, 17, "陶拉祖营地，贫瘠之地", "Camp Taurajo, The Barrens", new(-2384.084m, -1880.944m, 95.850m), new(-2380.670m, -1882.670m, 95.850m)),
        new(16227, 1, 19, "棘齿城，贫瘠之地", "Ratchet, The Barrens", new(-898.246m, -3769.652m, 11.710m), new(-894.590m, -3773.010m, 11.480m))
    ];

    internal bool MatchesName(string name) => !string.IsNullOrWhiteSpace(name) &&
        (string.Equals(name, ChineseName, StringComparison.Ordinal) ||
         string.Equals(name, EnglishName, StringComparison.OrdinalIgnoreCase));
}

internal readonly record struct TaxiIcon(int Slot, Rectangle Bounds);

internal interface ITaxiDirectory
{
    IReadOnlyList<TaxiStation> Load(uint map, Guid player);
    IReadOnlyList<TaxiIcon> MissingIcons(uint map, IReadOnlyList<TaxiIcon> visible);
    void SaveIcon(TaxiStation source, TaxiIcon icon, string label);
    void Observe(TaxiStation source, Guid player, int[] visible, int slot, string label);
    void Landed(TaxiStation station, HuntRoutePoint point, uint from, TimeSpan elapsed);
    void Confirm(TaxiStation station, Guid player, int slot, Rectangle bounds, uint origin = 0) { }
    double? FlightSeconds(uint from, uint to);
}

internal interface IHuntTaxiSession
{
    Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
        Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token, ITaxiDirectory? directory = null);
}
