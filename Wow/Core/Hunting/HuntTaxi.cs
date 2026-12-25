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

    internal static IReadOnlyList<TaxiStation> Catalog => TaxiStationSeeds.All;

    internal bool HasStationName => !string.IsNullOrWhiteSpace(ChineseName) || !string.IsNullOrWhiteSpace(EnglishName);

    internal bool MatchesName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        static string NormalizeLabel(string label) => string.Join(',', label.Replace('，', ',')
            .Split(',', StringSplitOptions.TrimEntries));
        var actual = NormalizeLabel(name);
        return actual == NormalizeLabel(ChineseName) ||
            string.Equals(actual, NormalizeLabel(EnglishName), StringComparison.OrdinalIgnoreCase);
    }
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
