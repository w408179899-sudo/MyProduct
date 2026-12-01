using System.Buffers.Binary;
using System.Text;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class NavigationBundleTests
{
    public static void ExportsReferencedFiles()
    {
        var index = new byte[64 * 64 * 32];
        Put(index, 0, 101);
        Put(index, 4, 102);
        Put(index, 32, 101);
        Put(index, 36, 102);
        var doodad = new byte[36];
        Put(doodad, 0, 103);
        doodad[34] = 0x40;
        var building = new byte[64];
        Put(building, 0, 104);
        building[56] = 8;
        var root = new byte[8];
        Put(root, 4, 3);
        var groups = new byte[12];
        Put(groups, 0, 105);
        Put(groups, 4, 106);
        var points = new byte[36];
        var vertices = new[] { 2f, 3f, 7f, 3f, 3f, 7f, 2f, 4f, 7f };
        for (var i = 0; i < vertices.Length; i++) Put(points, i * 4, BitConverter.SingleToUInt32Bits(vertices[i]));
        var files = new Dictionary<uint, byte[]>
        {
            [775971] = Chunk("MAID", index),
            [782779] = Chunk("MAID", index),
            [791060] = Chunk("MODF", building),
            [101] = [1, 2, 3],
            [102] = [.. Chunk("MDDF", doodad), .. Chunk("MODF", building)],
            [103] = [4, 5],
            [104] = [.. Chunk("MOHD", root), .. Chunk("GFID", groups)],
            [105] = Chunk("MOGP", [.. new byte[68], .. Chunk("MOVT", points),
                .. Chunk("MOVI", [0, 0, 1, 0, 2, 0]), .. Chunk("MOPY", [8, 0])]),
            [106] = Chunk("MOGP", new byte[68])
        };
        var folder = Directory.CreateTempSubdirectory("wow-nav-bundle-");
        try
        {
            using var source = new FixtureArchive(files);
            var export = Path.Combine(folder.FullName, "script");
            var maps = new[] { WowNavigationMaps.Get(0), WowNavigationMaps.Get(1), WowNavigationMaps.Get(34), WowNavigationMaps.Get(3217) };
            var result = NavigationDataExporter.Export(source, export, null, default, maps);
            Check(result.Resources == files.Count && result.Maps.Count(map => map.Included) == 3, "The resource closure is incomplete.");
            Check(!File.Exists(Path.Combine(export, ".build.info")), "The test unexpectedly has a game installation.");
            using (var packed = BundledNavigationArchive.Open(export))
            {
                foreach (var (id, bytes) in files)
                    Check(packed.Read(id).AsSpan().SequenceEqual(bytes), $"Resource {id} changed during packaging.");
                var stockade = new WowMapGeometry(packed, 34);
                var near = stockade.Read(-5, -5, 0, 0, default);
                var far = stockade.Read(-50, -50, -6, -6, default);
                Check(near.Triangles.Count == 3 && near.Vertices.Contains(-2f) && far.Triangles.Count == 0,
                    "The global WMO was not placed and clipped in world space.");
            }
            var broken = Path.Combine(folder.FullName, "broken");
            files.Remove(106);
            Throws(() => NavigationDataExporter.Export(source, broken, null, default, maps));
            Check(!Directory.EnumerateFiles(broken).Any(), "An incomplete resource pack was published.");
            Throws(() => NavigationDataExporter.Export(source, export, null, default, maps));
        }
        finally { folder.Delete(recursive: true); }

        static void Put(byte[] bytes, int offset, uint value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);
        static byte[] Chunk(string name, byte[] content)
        {
            var bytes = new byte[8 + content.Length];
            Encoding.ASCII.GetBytes(name).CopyTo(bytes, 0);
            bytes.AsSpan(0, 4).Reverse();
            Put(bytes, 4, (uint)content.Length);
            content.CopyTo(bytes, 8);
            return bytes;
        }
    }

    public static void CompareRealRoute(string clientDirectory, string bundleDirectory)
    {
        Check(BundledNavigationArchive.Exists(bundleDirectory) &&
            !File.Exists(Path.Combine(bundleDirectory, ".build.info")), "Choose the standalone bundle directory.");
        using var original = BundledNavigationArchive.Open(clientDirectory);
        using var packed = BundledNavigationArchive.Open(bundleDirectory);
        var coverage = ((BundledNavigationArchive)packed).Coverage;
        foreach (var item in coverage.Where(map => map.Included))
        {
            var map = new WowMapGeometry(packed, item.Id);
            if (item.GlobalModels > 0)
            {
                var model = map.Read(-12000, -12000, 12000, 12000, default);
                Check(model.Triangles.Count > 0, $"Map {item.Id} has no readable global collision.");
                continue;
            }
            if (item.TerrainTiles == 0) continue;
            var index = WowMapGeometry.ReadIndex(WowMapBinary.ReadChunks(packed.Read(WowNavigationMaps.Get(item.Id).WdtId)));
            var tile = Enumerable.Range(0, 64 * 64).First(i => WowMapGeometry.ReadTileIds(index.Span, i).Terrain != 0);
            const float tileSize = 1600f / 3;
            var x = WowMapGeometry.WorldOrigin - (tile / 64 + .5f) * tileSize;
            var y = WowMapGeometry.WorldOrigin - (tile % 64 + .5f) * tileSize;
            Check(map.Read(x - 18, y - 18, x + 18, y + 18, default).VertexCount > 0,
                $"Map {item.Id} has no readable terrain sample.");
        }
        Console.WriteLine($"Verified geometry samples for {coverage.Count(map => map.Included)}/{coverage.Count} maps.");
        foreach (var (map, x, y) in new[] { (0u, -9464f, 64f), (1u, -335f, -2304f) })
        {
            var expected = new WowMapGeometry(original, map).Read(x - 18, y - 18, x + 18, y + 18, default, includePortals: true);
            var actual = new WowMapGeometry(packed, map).Read(x - 18, y - 18, x + 18, y + 18, default, includePortals: true);
            Check(actual.Triangles.Count > 0 && expected.Vertices.SequenceEqual(actual.Vertices) &&
                expected.Triangles.SequenceEqual(actual.Triangles) && expected.Portals.SequenceEqual(actual.Portals),
                $"Bundled geometry differs for map {map}.");
            Console.WriteLine($"Map {map}: {actual.VertexCount} vertices, {actual.Triangles.Count / 3} triangles match.");
        }

        var start = new RoutePosition(1, new(-334.927m, -2304.128m, 96.412m), DateTimeOffset.UtcNow);
        var goal = new HuntRoutePoint(-329.927m, -2304.128m, 96.412m);
        var direct = ClientGroundNavigation.Plan(clientDirectory, start, goal, default);
        var portable = ClientGroundNavigation.Plan(bundleDirectory, start, goal, default);
        Check(portable.Waypoints.Count > 0 && direct.Waypoints.SequenceEqual(portable.Waypoints) &&
            direct.Length == portable.Length, "Standalone A* produced a different route.");
        Console.WriteLine($"A*: {portable.Waypoints.Count} matching waypoints, {portable.Length:F2} yd.");

        if (!coverage.Any(map => map.Id == 34 && map.Included)) return;
        var expectedWmo = new WowMapGeometry(original, 34).Read(-512, -512, 512, 512, default, includePortals: true);
        var bundledWmo = new WowMapGeometry(packed, 34).Read(-512, -512, 512, 512, default, includePortals: true);
        Check(bundledWmo.Triangles.Count > 0 && expectedWmo.Vertices.SequenceEqual(bundledWmo.Vertices) &&
            expectedWmo.Triangles.SequenceEqual(bundledWmo.Triangles), "Stockade indoor collision differs.");
        Console.WriteLine($"Stockade: {bundledWmo.Triangles.Count / 3} indoor collision triangles match.");
        if (coverage.Any(map => map.Id == 2868 && map.Included))
        {
            var parent = new WowMapGeometry(packed, 0).Read(-9482, 46, -9446, 82, default);
            var phase = new WowMapGeometry(packed, 2868).Read(-9482, 46, -9446, 82, default);
            Check(parent.Vertices.SequenceEqual(phase.Vertices) && parent.Triangles.SequenceEqual(phase.Triangles),
                "The phase did not inherit its base terrain.");
            Console.WriteLine("Map 2868: base map terrain inheritance verified.");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Throws(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("Expected a resource or destination error.");
    }

    private sealed class FixtureArchive(Dictionary<uint, byte[]> files) : IWowNavigationArchive
    {
        public byte[] Read(uint fileId) => files.TryGetValue(fileId, out var file) ? file :
            throw new FileNotFoundException($"Missing fixture resource {fileId}.");
        public void Dispose() { }
    }
}
