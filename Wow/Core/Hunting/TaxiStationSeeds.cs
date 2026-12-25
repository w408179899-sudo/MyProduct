using System.Drawing;
using System.Text.Json;
using Wow.Core.Accounts;

namespace Wow.Core.Hunting;

internal static class TaxiStationSeeds
{
    private sealed record Station(uint Map, uint Entry, int Slot, string Label, string English,
        decimal[] Master, decimal[]? Landing, int[]? Bounds);
    private sealed record Icon(uint Map, int Slot, string Label, int[] Bounds);
    private sealed record Duration(uint Map, uint From, uint To, double Seconds);
    private sealed record Catalog(Station[] Stations, Icon[] Icons, Duration[] Durations);
    private static readonly Catalog Data = Load();

    internal static readonly TaxiStation[] All = Data.Stations.Select(s =>
    {
        var master = Point(s.Master);
        return new TaxiStation(s.Entry, s.Map, 0, s.Label, s.English, master,
            s.Landing is { } landing ? Point(landing) : master)
        {
            HintSlot = s.Slot,
            HoverHint = Bounds(s.Bounds)
        };
    }).ToArray();

    internal static IEnumerable<(int Slot, string Label, Rectangle Bounds)> Icons(uint map) =>
        Data.Icons.Where(i => i.Map == map).Select(i => (i.Slot, i.Label, Bounds(i.Bounds)));

    internal static double? FlightSeconds(uint from, uint to) =>
        Data.Durations.FirstOrDefault(d => d.From == from && d.To == to)?.Seconds;

    private static Rectangle Bounds(int[]? bounds) =>
        bounds is [var x, var y, var w, var h] ? new(x, y, w, h) : default;

    private static HuntRoutePoint Point(decimal[] values) => new(values[0], values[1], values[2]);

    private static Catalog Load()
    {
        using var file = typeof(TaxiStationSeeds).Assembly.GetManifestResourceStream("Wow.TaxiStations.json")!;
        return JsonSerializer.Deserialize<Catalog>(file)!;
    }
}
