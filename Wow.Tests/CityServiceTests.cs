using Microsoft.Data.Sqlite;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class CityServiceTests
{
    internal static void TowerFloors()
    {
        var flight = new RoutePosition(0, StormwindMaintenance.Flight, DateTimeOffset.UnixEpoch);
        var entrance = flight with { Point = StormwindMageTower.Entrance };
        var lower = flight with { Point = new(-9009.449m, 877.6143m, 29.6207m) };
        var service = RouteArrival.Ground(4);
        if (!StormwindMageTower.NeedsPortal(flight, lower.Point, service) ||
            StormwindMageTower.NeedsPortal(flight, lower.Point, null) ||
            StormwindMageTower.NeedsPortal(lower, lower.Point, service) ||
            !StormwindMageTower.InTrigger(entrance.Point, .85m) || StormwindMageTower.InTrigger(lower.Point) ||
            StormwindMageTower.Landed(entrance) || !StormwindMageTower.Landed(lower) ||
            StormwindMageTower.Landed(lower with { MapId = 1 }) ||
            StormwindMageTower.Landed(lower with { Point = lower.Point with { Z = 105 } }))
            throw new InvalidOperationException("Unexpected tower floor or portal classification");
    }

    // Use SQLite read-only mode. Opening the application store can migrate or seed the input.
    private static List<CampNpc> ReadSites(string source, uint map)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = source, Mode = SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT payload FROM sites WHERE map=$map";
        cmd.Parameters.AddWithValue("$map", (long)map);
        using var rows = cmd.ExecuteReader();
        var sites = new List<CampNpc>();
        while (rows.Read())
            sites.Add(System.Text.Json.JsonSerializer.Deserialize<CampNpc>(rows.GetString(0)) is { IsValid: true } npc
                ? npc : throw new InvalidDataException("Invalid NPC record"));
        return sites;
    }

    internal static int Verify(string directory, string source, string[] ids)
    {
        var start = new RoutePosition(0, StormwindMaintenance.Flight, DateTimeOffset.UnixEpoch);
        var atlas = RadarAtlas.Reference(start.MapId);
        if (source != "builtin")
        {
            if (!File.Exists(source)) throw new FileNotFoundException("Missing offline NPC database", source);
            atlas = atlas.Merge(0, ReadSites(source, start.MapId), DateTimeOffset.UnixEpoch);
        }
        var targets = NavigationRadarForm.ServiceChoices(start, atlas).DistinctBy(c => (c.Point, c.Arrival)).ToArray();
        var selected = ids.Length == 0 ? Enumerable.Range(0, targets.Length).ToArray() : ids.Select(int.Parse).Distinct().ToArray();
        Console.WriteLine($"targets={targets.Length} selected={selected.Length} start={start.Point}");
        if (targets.Length == 0) throw new InvalidOperationException("Empty service list");
        var failures = 0;
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "stormwind-test-mesh"));
        Parallel.ForEach(selected, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
        {
            var choice = targets[i];
            var mark = atlas.Marks.FirstOrDefault(m => m.Point == choice.Point);
            var arrival = choice.Arrival!.Value;
            using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, new InMemoryAppLogger())
                { SmoothNavigation = true };
            using var deadline = new CancellationTokenSource(DmaHuntNavigation.TravelPlanningDeadline);
            var from = start;
            var tower = StormwindMageTower.NeedsPortal(start, choice.Point, arrival);
            CoordinateRoute? upper = null;
            var ok = true;
            if (tower)
            {
                upper = nav.PlanTowerEntrance(start, deadline.Token);
                // Replay the surveyed arrival, never draw a walkable edge between floors.
                from = start with { Point = new(-9008.812m, 876.7883m, 29.6207m) };
                ok = upper is { Waypoints.Count: > 0 } && upper.Start == start.Point && nav.AllowsFixedRoute(upper) &&
                    StormwindMageTower.InTrigger(upper.Waypoints[^1], upper.FinalReach) &&
                    !StormwindMageTower.Landed(start with { Point = upper.Waypoints[^1] }) && StormwindMageTower.Landed(from);
            }
            var route = nav.PlanArrival(from, choice.Point, arrival, deadline.Token);
            var end = route?.Waypoints.LastOrDefault(from.Point) ?? from.Point;
            ok &= route != null && route.Start == from.Point && route.MapId == from.MapId &&
                arrival.Contains(end, choice.Point) && nav.AllowsFixedRoute(route) &&
                PathRecordingBuffer.Distance(end, choice.Point) + (double)route.FinalReach <= arrival.Radius + .00001;
            if (!ok) Interlocked.Increment(ref failures);
            Console.WriteLine($"{i} {(ok ? "PASS" : "FAIL")} {mark?.Entry} {mark?.Name} {choice.Label} {choice.Point} upper={upper?.Length:F1} length={route?.Length:F1} end={end}");
        });
        Console.WriteLine($"failures={failures}");
        return failures;
    }
}
