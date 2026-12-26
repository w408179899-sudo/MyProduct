using System.Globalization;
using System.IO.Compression;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

[Flags]
internal enum RadarLayer
{
    None = 0, Map = 1, Region = 2, Town = 4, Vendor = 8, Repair = 16, Flight = 32, Auction = 64,
    Inn = 128, Bank = 256, Trainer = 512, Quest = 1024, Npc = 2048, Creature = 4096,
    Ground = 8192, Blocked = 16384, Water = 32768, Relief = 65536, Levels = 131072,
    Mesh = 262144, Walls = 524288, Player = 1048576, Monsters = 2097152, Routes = 4194304,
    Preview = 8388608, Caves = 16777216
}

internal sealed record RadarMark(uint Entry, string Name, HuntRoutePoint Point, RadarLayer Kind,
    int Value = 0, DateTimeOffset? Observed = null)
{
    internal bool Place => Entry == 0;
    private static readonly Lazy<Dictionary<uint, string>> TrainerTitles = new(() =>
    {
        using var reader = new StreamReader(typeof(RadarMark).Assembly.GetManifestResourceStream("RadarTrainers.tsv")!);
        var titles = new Dictionary<uint, string>();
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            titles.Add(uint.Parse(fields[0]), fields[1]);
        }
        return titles;
    });

    internal IEnumerable<string> Services
    {
        get
        {
            if (Place) yield break;
            if (Kind.HasFlag(RadarLayer.Auction)) yield return "拍卖";
            if (Kind.HasFlag(RadarLayer.Flight)) yield return "飞行师";
            if (Kind.HasFlag(RadarLayer.Bank)) yield return "仓库";
            if (Kind.HasFlag(RadarLayer.Inn)) yield return "旅店";
            if (Kind.HasFlag(RadarLayer.Repair)) yield return "修理";
            if (Kind.HasFlag(RadarLayer.Vendor)) yield return "商人";
            if (Kind.HasFlag(RadarLayer.Trainer))
                yield return TrainerTitles.Value.GetValueOrDefault(Entry, "训练师");
        }
    }

    internal RouteArrival? ServiceArrival => Place ? null :
        Kind.HasFlag(RadarLayer.Auction) ? RouteArrival.Auctioneer :
        Kind.HasFlag(RadarLayer.Flight) ? RouteArrival.FlightMaster :
        (Kind & (RadarLayer.Vendor | RadarLayer.Repair | RadarLayer.Inn | RadarLayer.Bank |
                 RadarLayer.Trainer | RadarLayer.Quest | RadarLayer.Npc)) != 0
            ? RouteArrival.Ground((double)RouteArrival.MerchantInteractionReach) : null;
    internal string Role => Kind.HasFlag(RadarLayer.Auction) ? "拍卖" :
        Kind.HasFlag(RadarLayer.Flight) ? "飞行" : Kind.HasFlag(RadarLayer.Inn) ? "旅店" :
        Kind.HasFlag(RadarLayer.Bank) ? "银行" : Kind.HasFlag(RadarLayer.Repair) ? "修理" :
        Kind.HasFlag(RadarLayer.Trainer) ? "训练" : Kind.HasFlag(RadarLayer.Vendor) ? "商人" :
        Kind.HasFlag(RadarLayer.Quest) ? "任务" : Kind.HasFlag(RadarLayer.Creature) ? "生物" : Place ? "" : "NPC";

    public override string ToString() => $"{Role} {Name}  ({Point.X:F1}, {Point.Y:F1}, {Point.Z:F1})";
}

internal sealed class RadarAtlas
{
    private const int Span = 100;
    private static readonly Lazy<Dictionary<ushort, string>> Areas = new(() =>
    {
        using var archive = new ZipArchive(typeof(RadarAtlas).Assembly.GetManifestResourceStream("RadarAtlas.dat")!);
        using var reader = new StreamReader(archive.GetEntry("areas")!.Open());
        var result = new Dictionary<ushort, string>();
        while (reader.ReadLine() is { } row)
        {
            var parts = row.Split('\t', 2);
            result.Add(ushort.Parse(parts[0]), parts[1]);
        }
        return result;
    });

    internal string TitleAt(RadarTerrainScene? terrain, HuntRoutePoint centre)
    {
        if (terrain is null) return MapName;
        var x = (float)centre.X;
        var y = (float)centre.Y;
        foreach (var t in terrain.Triangles)
        {
            if (t.Area == 0 || x < Math.Min(t.A.X, Math.Min(t.B.X, t.C.X)) || x > Math.Max(t.A.X, Math.Max(t.B.X, t.C.X)) ||
                y < Math.Min(t.A.Y, Math.Min(t.B.Y, t.C.Y)) || y > Math.Max(t.A.Y, Math.Max(t.B.Y, t.C.Y))) continue;
            if (Areas.Value.TryGetValue(t.Area, out var name) && name != MapName) return $"{MapName}  ·  {name}";
        }
        return MapName;
    }

    private readonly Dictionary<(int X, int Y), RadarMark[]> _blocks;
    private readonly RadarMark[] _places;
    private static readonly Dictionary<uint, RadarAtlas> Recent = [];
    internal readonly RadarMark[] Marks;
    internal readonly string MapName;

    private RadarAtlas(string name, RadarMark[] marks)
    {
        MapName = name;
        Marks = marks;
        _places = marks.Where(m => m.Place).OrderByDescending(m => m.Value).ToArray();
        _blocks = marks.Where(m => !m.Place).GroupBy(m => (Cell(m.Point.X), Cell(m.Point.Y)))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(m => m.Observed.HasValue).ToArray());
    }

    private static int Cell(decimal v) => (int)Math.Floor(v / Span);

    internal IEnumerable<RadarMark> Visible(RadarBounds view, bool includeUnits, bool includePlaces = true)
    {
        if (includePlaces)
            foreach (var place in _places)
                if (Inside(place.Point)) yield return place;
        if (!includeUnits) yield break;
        for (var x = Cell((decimal)view.MinX); x <= Cell((decimal)view.MaxX); x++)
        for (var y = Cell((decimal)view.MinY); y <= Cell((decimal)view.MaxY); y++)
            if (_blocks.TryGetValue((x, y), out var marks))
                foreach (var mark in marks)
                    if (Inside(mark.Point)) yield return mark;

        bool Inside(HuntRoutePoint p) => (float)p.X >= view.MinX && (float)p.X <= view.MaxX &&
            (float)p.Y >= view.MinY && (float)p.Y <= view.MaxY;
    }

    internal static IEnumerable<(uint Id, string Name)> MapNames()
    {
        using var archive = new ZipArchive(typeof(RadarAtlas).Assembly.GetManifestResourceStream("RadarAtlas.dat")!);
        foreach (var file in archive.Entries)
        {
            if (!uint.TryParse(file.Name, out var id)) continue;
            using var reader = new StreamReader(file.Open());
            yield return (id, reader.ReadLine()!.Split('\t')[6]);
        }
    }

    internal static RadarAtlas Reference(uint map)
    {
        lock (Recent)
        {
            if (Recent.TryGetValue(map, out var cached)) return cached;
            using var archive = new ZipArchive(typeof(RadarAtlas).Assembly.GetManifestResourceStream("RadarAtlas.dat")!);
            var file = archive.GetEntry(map.ToString(CultureInfo.InvariantCulture));
            if (file is null) return new(map.ToString(), []);
            using var reader = new StreamReader(file.Open());
            var name = reader.ReadLine()!.Split('\t')[6];
            var marks = new List<RadarMark>();
            while (reader.ReadLine() is { } row)
            {
                var f = row.Split('\t');
                marks.Add(new(uint.Parse(f[0]), f[6], new(Number(f[1]), Number(f[2]), Number(f[3])),
                    Enum.Parse<RadarLayer>(f[5]), int.Parse(f[4])));
            }
            if (Recent.Count >= 3) Recent.Remove(Recent.Keys.First());
            return Recent[map] = new(name, marks.ToArray());
        }

        static decimal Number(string s) => decimal.Parse(s, CultureInfo.InvariantCulture);
    }

    internal RadarAtlas Merge(uint map, IReadOnlyList<CampNpc> npcs, DateTimeOffset stamp)
    {
        var sites = npcs.Where(n => n.MapId == map).ToArray();
        if (sites.Length == 0) return this;
        var replaced = new HashSet<RadarMark>();
        var additions = new List<RadarMark>();
        foreach (var site in sites)
        {
            var p = site.Position;
            var candidates = Visible(new((float)p.X - 6, (float)p.Y - 6, (float)p.X + 6, (float)p.Y + 6), true, false)
                .Where(m => m.Entry == site.EntryId && PathRecordingBuffer.Distance(m.Point, p) <= 6)
                .OrderBy(m => PathRecordingBuffer.Distance(m.Point, p)).ToArray();
            var reference = candidates.FirstOrDefault();
            if (reference is { Value: 0 } && (candidates.Length == 1 ||
                PathRecordingBuffer.Distance(reference.Point, p) < .5)) replaced.Add(reference);
            var kind = (reference?.Kind ?? RadarLayer.None) & (RadarLayer.Inn | RadarLayer.Bank | RadarLayer.Trainer | RadarLayer.Quest | RadarLayer.Flight | RadarLayer.Auction);
            if (site.Services.HasFlag(CampNpcServices.Vendor)) kind |= RadarLayer.Vendor;
            if (site.Services.HasFlag(CampNpcServices.Repair)) kind |= RadarLayer.Repair;
            if (site.Services.HasFlag(CampNpcServices.Flight)) kind |= RadarLayer.Flight;
            if (site.Services.HasFlag(CampNpcServices.Auction)) kind |= RadarLayer.Auction;
            additions.Add(new(site.EntryId, site.Name, p, kind == RadarLayer.None ? RadarLayer.Npc : kind,
                reference?.Value ?? 0, site.ObservedAt ?? stamp));
        }
        return new(MapName, additions.Concat(Marks.Where(m => !replaced.Contains(m))).ToArray());
    }
}
