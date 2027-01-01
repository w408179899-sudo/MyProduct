using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace AIEngine.Core;

public sealed record BundleFile(long Length, string Digest);
public sealed record GoldenCase(string State, string[] Candidates, string? Answer, double? Probability);
public sealed record BundleManifest(int Reader, string Project, string Scenario, string Manifest, string Dataset,
    string Algorithm, string ModelRevision, long ParentRevision, string ParentBundle, Dictionary<string, BundleFile> Files, long KnowledgeRevision = 0);
public static class Bundle
{
    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static string DirectoryFor(string root, string project, string revision)
    {
        if (revision.Length != 64 || !revision.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid bundle id");
        return Path.Combine(root, "bundles", Digest(Encoding.UTF8.GetBytes(project)), revision);
    }
    public static BundleManifest Verify(string path, string expected)
    {
        var raw = File.ReadAllBytes(Path.Combine(path, "manifest.json"));
        if (Digest(raw) != expected) throw new InvalidDataException("Manifest mismatch");
        var m = JsonSerializer.Deserialize<BundleManifest>(raw) ?? throw new InvalidDataException("Empty manifest");
        string[] required = ["model", "metrics.json", "actions.json", "features.json", "golden-predictions.json"];
        if (m.Reader != 1 || m.Algorithm != "clone-v1" || m.Files.Count != required.Length ||
           required.Any(f => !m.Files.ContainsKey(f)) || m.Files["model"].Digest != m.ModelRevision)
            throw new InvalidDataException("Unsupported or incomplete bundle");
        foreach (var name in required)
        {
            using var stream = File.OpenRead(Path.Combine(path, name));
            var spec = m.Files[name];
            if (stream.Length != spec.Length || Convert.ToHexString(SHA256.HashData(stream)) != spec.Digest)
                throw new InvalidDataException("Corrupt bundle file " + name);
        }
        return m;
    }
}
