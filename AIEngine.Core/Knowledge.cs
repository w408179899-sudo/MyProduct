using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
namespace AIEngine.Core;

// The user-maintained index is the allowlist. No recursive scan, source execution or raw source retention.
public sealed record KnowledgeIndex(int Version, string Project, string Manifest, KnowledgeRule[] Entries);
public sealed record KnowledgeRule(string Id, string Kind, string SourceRef, string[] DependsOn,
    Dictionary<string, string> Features, string[] Actions, string Hypothesis, string Falsifier, string StopCondition, ObservationRange? Range = null);
public sealed record ObservationRange(string Feature, double Minimum, double Maximum);
public sealed record KnowledgeItem(KnowledgeRule Rule, string? SourceDigest, string[] Missing, long Revision,
    string Status, string[] EvidenceIds, string[] Counterexamples, long? LastVerified);
public sealed record KnowledgeState(string Project, string Manifest, long Revision, KnowledgeItem[] Items)
{
    public bool Ready => Items.All(i => i.Status is "Verified" or "Archived");
    public string Scope => "clone-v1/" + Manifest;
}
public sealed record KnowledgeDiff(long Parent, string Digest, KnowledgeState Candidate, string[] Added,
    string[] Removed, string[] Modified, string[] Affected, string[] MissingFields, string[] AffectedModels);

public static class KnowledgeReader
{
    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
    static readonly string[] Extensions = [".cs", ".md", ".lua", ".ts", ".py"];
    static string Local(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 400 || relative.Contains('\\') || relative.Contains(':') ||
           Path.IsPathRooted(relative)) throw new InvalidDataException("Expected relative source path");
        string current = Path.GetFullPath(root);
        for (DirectoryInfo? parent = new(current); parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked root");
        foreach (var part in relative.Split('/'))
        {
            if (part.Length == 0 || part.StartsWith('.') || part.Trim() != part || part.EndsWith('.') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
               Regex.IsMatch(part, @"^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\.|$)|password|credential|secret|privatekey", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException("Forbidden source component");
            current = Path.Combine(current, part);
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked source"); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return current;
    }
    static void ValidateId(string id)
    {
        if (id == null || !Regex.IsMatch(id, @"\A[A-Za-z0-9_.-]{1,100}\z")) throw new InvalidDataException("Invalid knowledge ID");
    }
    public static KnowledgeDiff Preview(string root, string index, SchemaCatalog catalog, KnowledgeState old, string[] models)
    {
        if (Path.GetExtension(index) != ".json") throw new InvalidDataException("Index must be JSON");
        var path = Local(root, index);
        if (new FileInfo(path).Length > Wire.MaxBytes) throw new InvalidDataException("Oversize index");
        var doc = Wire.Parse(File.ReadAllText(path)).Deserialize<KnowledgeIndex>(Options) ?? throw new InvalidDataException("Missing knowledge index");
        if (doc.Version != 1 || doc.Project != catalog.Project || doc.Manifest != catalog.Id || old.Project != doc.Project || old.Manifest != doc.Manifest ||
           doc.Entries == null || doc.Entries.Length > 256) throw new InvalidDataException("Incompatible index");
        var previous = old.Items.ToDictionary(i => i.Rule.Id);
        var entries = new Dictionary<string, KnowledgeItem>();
        var affected = new HashSet<string>();
        var added = new List<string>(); var modified = new List<string>(); var removed = new List<string>();
        var features = catalog.Manifest.GetProperty("features");
        var actions = catalog.Manifest.GetProperty("actions").EnumerateArray().Select(x => x.GetString()).ToHashSet();
        long rev = checked(old.Revision + 1);
        foreach (var rule in doc.Entries)
        {
            if (rule == null || rule.Kind is not ("observation" or "strategy" or "outcome") ||
               rule.Actions == null || rule.DependsOn == null || rule.Features == null ||
               string.IsNullOrWhiteSpace(rule.Hypothesis) || string.IsNullOrWhiteSpace(rule.Falsifier) || string.IsNullOrWhiteSpace(rule.StopCondition) ||
               !Extensions.Contains(Path.GetExtension(rule.SourceRef), StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid knowledge rule");
            ValidateId(rule.Id);
            if (entries.ContainsKey(rule.Id)) throw new InvalidDataException("Duplicate knowledge ID");
            foreach (var id in rule.DependsOn) ValidateId(id);
            if (rule.Actions.Any(a => !actions.Contains(a))) throw new InvalidDataException("Action not registered");
            var missing = new List<string>();
            foreach (var (field, unit) in rule.Features)
            {
                if (!features.TryGetProperty(field, out var definition)) missing.Add(field);
                else if (unit != definition.S("unit")) throw new InvalidDataException("Unit mismatch: " + field);
            }
            if (rule.Range is { } range && (rule.Kind != "observation" || string.IsNullOrWhiteSpace(range.Feature) ||
                !rule.Features.ContainsKey(range.Feature) || !double.IsFinite(range.Minimum) || !double.IsFinite(range.Maximum) ||
                range.Minimum > range.Maximum || features.TryGetProperty(range.Feature, out var def) && def.S("type") is not ("int" or "number")))
                throw new InvalidDataException("Invalid observation range");
            var source = Local(root, rule.SourceRef);
            string? digest = null;
            if (File.Exists(source))
            {
                using var stream = File.OpenRead(source);
                if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("Source too large");
                digest = Convert.ToHexString(SHA256.HashData(stream));
            }
            var prior = previous.GetValueOrDefault(rule.Id);
            if (prior != null && prior.Status != "Archived" && prior.SourceDigest == digest &&
               JsonSerializer.Serialize(prior.Rule) == JsonSerializer.Serialize(rule) && prior.Missing.SequenceEqual(missing))
            { entries.Add(rule.Id, prior); continue; }
            if (prior == null) added.Add(rule.Id); else modified.Add(rule.Id);
            affected.Add(rule.Id);
            entries.Add(rule.Id, new(rule, digest, missing.ToArray(), rev, prior == null && digest != null ? "Proposed" : "Stale", [], [], null));
        }
        foreach (var (id, item) in previous.Where(x => !entries.ContainsKey(x.Key)))
        {
            if (item.Status != "Archived") { removed.Add(id); affected.Add(id); }
            entries[id] = item.Status == "Archived" ? item : item with { Status = "Archived", Revision = rev };
        }
        var visited = new HashSet<string>();
        var visiting = new HashSet<string>();
        void Visit(string id)
        {
            if (visited.Contains(id)) return;
            if (!visiting.Add(id)) throw new InvalidDataException("Dependency cycle");
            if (!entries.TryGetValue(id, out var item)) throw new InvalidDataException("Unknown dependency " + id);
            if (item.Status != "Archived")
                foreach (var parent in item.Rule.DependsOn)
                {
                    Visit(parent);
                    if (affected.Contains(parent)) affected.Add(id);
                }
            visiting.Remove(id); visited.Add(id);
            if (affected.Contains(id) && item.Revision != rev)
                entries[id] = item with { Status = "Stale", Revision = rev, EvidenceIds = [], LastVerified = null };
        }
        foreach (var id in entries.Keys.ToArray()) Visit(id);
        var state = old with { Revision = affected.Count == 0 ? old.Revision : rev, Items = entries.Values.OrderBy(x => x.Rule.Id, StringComparer.Ordinal).ToArray() };
        var hash = Bundle.Digest(JsonSerializer.SerializeToUtf8Bytes(new { state, models }));
        return new(old.Revision, hash, state, added.ToArray(), removed.ToArray(), modified.ToArray(), affected.Order(StringComparer.Ordinal).ToArray(),
            state.Items.Where(x => x.Status != "Archived").SelectMany(x => x.Missing).Distinct().ToArray(), affected.Count == 0 ? [] : models);
    }
}
