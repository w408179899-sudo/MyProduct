using System.Globalization;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wow.Infrastructure.Paths;

internal interface IWowNavigationArchive : IDisposable
{
    byte[] Read(uint fileId);
}

internal sealed class BundledNavigationArchive : IWowNavigationArchive
{
    internal const string FileName = "navigation-data.zip";
    private const string ManifestName = "manifest.txt";
    private const string MapsName = "maps.json";
    private static string Manifest => $"WOWwow-navigation/1\n{WowNavigationMaps.DataBuild}\n";
    private readonly ZipArchive _zip;
    private readonly FileInfo _file;
    private static readonly ConcurrentDictionary<string, (long Size, DateTime Modified, string Geometry, string Legacy)> Identities =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyDictionary<uint, NavigationMapCoverage> _maps;

    private BundledNavigationArchive(string path)
    {
        _file = new FileInfo(path);
        _ = _file.Length;
        _zip = ZipFile.OpenRead(path);
        try
        {
            var manifest = _zip.GetEntry(ManifestName);
            if (manifest is null || manifest.Length != Encoding.UTF8.GetByteCount(Manifest) ||
                ReadManifest(manifest) != Manifest)
                throw new InvalidDataException("寻路数据包格式或客户端版本不匹配。");
            _maps = ReadMaps();
        }
        catch
        {
            _zip.Dispose();
            throw;
        }
    }

    internal string MapDirectory => _file.DirectoryName!;
    internal string CacheIdentity => CacheKeys.Geometry;
    internal string LegacyCacheIdentity => CacheKeys.Legacy;

    private (string Geometry, string Legacy) CacheKeys
    {
        get
        {
            var size = _file.Length;
            var modified = _file.LastWriteTimeUtc;
            if (Identities.TryGetValue(_file.FullName, out var prior) && prior.Size == size && prior.Modified == modified)
                return (prior.Geometry, prior.Legacy);
            // RequireMap still enforces this archive's coverage. A changed description
            // in maps.json does not affect the underlying terrain or its build format.
            var geometry = Identity(includeCoverage: false);
            var legacy = Identity(includeCoverage: true);
            Identities[_file.FullName] = (size, modified, geometry, legacy);
            return (geometry, legacy);
        }
    }

    private string Identity(bool includeCoverage)
    {
        using var manifest = new MemoryStream();
        using var writer = new BinaryWriter(manifest);
        foreach (var entry in _zip.Entries)
        {
            if (!includeCoverage && entry.FullName == MapsName) continue;
            writer.Write(entry.FullName);
            writer.Write(entry.Length);
            writer.Write(entry.Crc32);
        }
        writer.Flush();
        return "zip-" + Convert.ToHexString(SHA256.HashData(manifest.GetBuffer().AsSpan(0, (int)manifest.Length)));
    }

    public static bool Exists(string directory) => !string.IsNullOrWhiteSpace(directory) &&
        File.Exists(Path.Combine(directory, FileName));

    public static IWowNavigationArchive Open(string directory) => Exists(directory)
        ? new BundledNavigationArchive(Path.Combine(directory, FileName))
        : new CascArchive(WowClientDirectory.RequireMatching(directory));

    internal static void WriteManifest(ZipArchive zip)
    {
        using var stream = zip.CreateEntry(ManifestName, CompressionLevel.NoCompression).Open();
        stream.Write(Encoding.UTF8.GetBytes(Manifest));
    }

    internal static string EntryName(uint id) => id.ToString(CultureInfo.InvariantCulture) + ".bin";

    internal static void WriteMaps(ZipArchive zip, IReadOnlyList<NavigationMapCoverage> maps)
    {
        using var stream = zip.CreateEntry(MapsName, CompressionLevel.Fastest).Open();
        JsonSerializer.Serialize(stream, maps);
    }

    public void RequireMap(uint id)
    {
        if (_maps.GetValueOrDefault(id) is { Included: true }) return;
        var reason = _maps.GetValueOrDefault(id)?.Issue ?? "数据包未包含此地图。";
        throw new InvalidDataException($"地图 {id} 无法从寻路数据包读取：{reason}");
    }

    internal IReadOnlyCollection<NavigationMapCoverage> Coverage => _maps.Values.ToArray();

    private IReadOnlyDictionary<uint, NavigationMapCoverage> ReadMaps()
    {
        var entry = _zip.GetEntry(MapsName);
        if (entry is null)
            return WowNavigationMaps.All.Take(2).ToDictionary(map => map.Id, map => new NavigationMapCoverage(map.Id, map.Name, 0, 0));
        if (entry.Length is < 2 or > 64 * 1024) throw new InvalidDataException("寻路数据包地图清单长度无效。");
        try
        {
            using var stream = entry.Open();
            var maps = JsonSerializer.Deserialize<NavigationMapCoverage[]>(stream);
            if (maps is not { Length: > 0 } || maps.Any(map => map is null) ||
                maps.Select(map => map.Id).Distinct().Count() != maps.Length)
                throw new InvalidDataException("寻路数据包的地图清单无效。");
            return maps.ToDictionary(map => map.Id);
        }
        catch (JsonException error) { throw new InvalidDataException("寻路数据包的地图清单无效。", error); }
    }

    internal int ResourceReads { get; private set; }

    public byte[] Read(uint fileId)
    {
        ResourceReads++;
        var entry = _zip.GetEntry(EntryName(fileId));
        if (entry is null) throw new InvalidDataException($"寻路数据包缺少地图资源 {fileId}。");
        if (entry.Length is < 1 or > CascArchive.MaximumResourceSize)
            throw new InvalidDataException($"寻路数据包中的地图资源 {fileId} 长度无效。");
        var bytes = GC.AllocateUninitializedArray<byte>((int)entry.Length);
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        return bytes;
    }

    public void Dispose() => _zip.Dispose();

    private static string ReadManifest(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
