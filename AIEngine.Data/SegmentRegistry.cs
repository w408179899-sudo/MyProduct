using AIEngine.Core;
using System.Security.Cryptography;
using System.Text.Json;
namespace AIEngine.Data;

public sealed record SegmentInfo(string Id, string Manifest, string Digest, long Bytes);
public sealed class SegmentRegistry
{
    internal sealed record Entry(SegmentInfo Info, string Path, string Manifest, string Content);
    readonly Dictionary<(string, string), Entry> entries = new();
    public void Register(string id, string manifest, string path)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 80 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException("Invalid segment ID");
        var catalog = new SchemaCatalog(manifest);
        if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Expected sealed jsonl");
        using var stream = File.OpenRead(path);
        var content = Convert.ToHexString(SHA256.HashData(stream));
        var digest = Bundle.Digest(JsonSerializer.SerializeToUtf8Bytes(new[] { manifest, content }));
        entries.Add((catalog.Project, id), new(new(id, catalog.Id, digest, stream.Length), Path.GetFullPath(path), manifest, content));
    }
    public SegmentInfo[] List(string project) => entries.Where(x => x.Key.Item1 == project).Select(x => x.Value.Info).ToArray();
    internal Entry? Find(string project, string id) => entries.GetValueOrDefault((project, id));
}

public sealed partial class ExperienceStore
{
    public AdminResult ImportSegment(AdminRequest r, SegmentRegistry registry)
    {
        if (r.Method != "import-segment" || r.Protocol != 1 || r.CommandId == Guid.Empty || r.Id == Guid.Empty ||
            r.ExpectedRevision != 0 || string.IsNullOrWhiteSpace(r.Scope) || string.IsNullOrWhiteSpace(r.Project))
            throw new ArgumentException("Invalid import envelope");
        var input = JsonSerializer.Serialize(r with { Id = Guid.Empty });
        var key = "command/" + r.CommandId.ToString("N");
        AdminResult? Prior(Microsoft.Data.Sqlite.SqliteTransaction tx)
        {
            if (Scalar(tx, "SELECT manifest FROM revisions WHERE project=$p0 AND scope=$p1 AND revision=1", r.Project, key) is not string prior) return null;
            var receipt = JsonSerializer.Deserialize<Receipt>(prior)!;
            return receipt.Input == input ? receipt.Result : new("Conflict", 0, "", "Command ID reused");
        }
        using (var check = db.BeginTransaction(deferred: true))
            if (Prior(check) is { } prior) return prior;
        var entry = registry.Find(r.Project, r.Scope);
        AdminResult result;
        if (entry == null || entry.Info.Digest != r.Digest) result = new("Conflict", 0, "", "Unknown registration or stale digest");
        else
        {
            try
            {
                var stats = ImportFile(r.Project, entry.Manifest, entry.Path, "registered-" + entry.Info.Digest, entry.Content);
                result = new("OK", stats.Watermark, JsonSerializer.Serialize(stats), "");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { result = new("Rejected", 0, "", "Registered segment unavailable, changed or incompatible"); }
        }
        using var tx = db.BeginTransaction();
        if (Prior(tx) is { } saved) return saved;
        Execute(tx, "INSERT INTO revisions VALUES($p0,$p1,1,$p2)", r.Project, key, JsonSerializer.Serialize(new Receipt(input, result)));
        tx.Commit();
        return result;
    }
}
