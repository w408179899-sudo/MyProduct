using System.Text.Json;

namespace AIEngine.Core;

public static class Wire
{
    public const int MaxBytes = 256 * 1024;
    public static JsonElement Parse(string raw)
    {
        using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 24 });
        Unique(doc.RootElement, "$");
        return doc.RootElement.Clone();
    }

    static void Unique(JsonElement e, string path)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in e.EnumerateObject())
            {
                if (!names.Add(p.Name)) throw new InvalidDataException(path + "." + p.Name + ":duplicate");
                Unique(p.Value, path + "." + p.Name);
            }
        }
        if (e.ValueKind == JsonValueKind.Array)
            foreach (var item in e.EnumerateArray()) Unique(item, path + "[]");
        if (e.ValueKind == JsonValueKind.Number && !double.IsFinite(e.GetDouble()))
            throw new InvalidDataException(path + ":nonfinite");
    }
    public static string S(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) &&
        p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString())
        ? p.GetString()! : throw new InvalidDataException(name + ":required");
}

public sealed class SchemaCatalog
{
    static readonly JsonElement Schema = ReadSchema();
    static JsonElement ReadSchema()
    {
        using var stream = typeof(SchemaCatalog).Assembly.GetManifestResourceStream("event.schema.json")!;
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.Clone();
    }

    public JsonElement Manifest { get; }
    public string Project => Manifest.S("project");
    public string Id => Manifest.S("id");
    public string Profile => Manifest.GetProperty("profile").S("id");
    readonly HashSet<string> actions = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> features = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> masks = new(StringComparer.Ordinal);
    public bool Allows(string action) => actions.Contains(action);
    public SchemaCatalog(string source)
    {
        Manifest = Wire.Parse(source);
        foreach (var key in new[] { "id", "project", "hostBuild", "config", "environment", "objective", "policy", "trialArm" })
            Manifest.S(key);
        if (Manifest.GetProperty("schema").GetInt32() != 1 || Manifest.GetProperty("maxTransitionMs").GetInt64() <= 0)
            throw new InvalidDataException("manifest:version/window");
        _ = Profile;
        foreach (var action in Manifest.GetProperty("actions").EnumerateArray())
            if (string.IsNullOrWhiteSpace(action.GetString()) || !actions.Add(action.GetString()!))
                throw new InvalidDataException("actions:empty/duplicate");
        foreach (var f in Manifest.GetProperty("features").EnumerateObject())
        {
            f.Value.S("unit");
            var kind = f.Value.S("type");
            if (kind is not ("int" or "number" or "string" or "bool")) throw new InvalidDataException(f.Name + ":type");
            _ = FeatureMap.Cuts(f.Value);
            if (string.IsNullOrWhiteSpace(f.Name) || f.Name is "suggestion" or "reward" or "nextSnapshot" or "terminal" or "actionId" or "decisionId" or "traceId")
                throw new InvalidDataException("Reserved or empty feature");
            features.Add(f.Name, kind);
            if (f.Value.TryGetProperty("knownBy", out _)) masks.Add(f.Name, f.Value.S("knownBy"));
        }
        foreach (var mask in masks.Values)
            if (features.GetValueOrDefault(mask) != "bool" || masks.ContainsKey(mask))
                throw new InvalidDataException(mask + ":required-bool");
        if (Manifest.TryGetProperty("trainingRequires", out var required))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (required.ValueKind != JsonValueKind.Array || required.EnumerateArray().Any(x =>
                x.ValueKind != JsonValueKind.String || !features.ContainsKey(x.GetString()!) || !seen.Add(x.GetString()!)))
                throw new InvalidDataException("trainingRequires:invalid feature");
        }
        if (Manifest.TryGetProperty("risk", out var risk) && (risk.S("definition") != "latched" ||
            features.GetValueOrDefault(risk.S("feature")) != "bool" || masks.ContainsValue(risk.S("feature")) ||
            !risk.TryGetProperty("windowMs", out var window) || window.ValueKind != JsonValueKind.Number ||
            !window.TryGetInt64(out var ms) || ms < 1 || ms > 86400000)) throw new InvalidDataException("risk:definition");
        if (Manifest.TryGetProperty("authorizedHumanSessions", out var authorized) &&
            (authorized.ValueKind != JsonValueKind.Array || authorized.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(x.GetString()))))
            throw new InvalidDataException("authorizedHumanSessions:invalid");
        if (actions.Count == 0 || features.Count == 0) throw new InvalidDataException("manifest:empty");
    }

    public JsonElement Validate(string raw)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(raw) > Wire.MaxBytes) throw new InvalidDataException("oversize");
        var e = Wire.Parse(raw);
        Check(e, Schema, "$");
        if (e.S("project") != Project || e.S("manifest") != Id || e.S("profile") != Profile)
            throw new InvalidDataException("manifest:binding");
        var p = e.GetProperty("payload");
        var kind = e.S("event");
        var definition = Schema.GetProperty("oneOf").EnumerateArray().Select(x => x.GetProperty("properties"))
            .Single(x => x.GetProperty("event").GetProperty("const").GetString() == kind);
        Check(p, definition.GetProperty("payload"), "$.payload");
        if (kind == "SessionStart" && p.S("environment") != Manifest.S("environment") ||
           kind == "EpisodeStart" && p.S("objective") != Manifest.S("objective"))
            throw new InvalidDataException("payload:manifest");
        if (kind == "ActionSubmitted" && !actions.Contains(p.S("action"))) throw new InvalidDataException("payload.action");
        if (kind == "Decision")
        {
            var ids = p.GetProperty("candidates").EnumerateArray().Select(x => x.GetString()!).ToHashSet();
            if (!ids.IsSubsetOf(actions) || !ids.Contains(p.S("selected"))) throw new InvalidDataException("payload.candidates");
            if (p.S("mode") is "shadow" or "collect" or "mechanical" && p.S("source") == "ai")
                throw new InvalidDataException("payload.source:unauthorized");
        }
        if (kind == "Observation") ValidateState(p.GetProperty("state"), p.GetProperty("valid").GetBoolean());
        return e;
    }

    public void ValidateState(JsonElement state, bool valid)
    {
        if (state.ValueKind != JsonValueKind.Object) throw new InvalidDataException("payload.state:type");
        foreach (var field in state.EnumerateObject())
            if (!features.TryGetValue(field.Name, out var expected) ||
                field.Value.ValueKind != JsonValueKind.Null && !Matches(field.Value, expected))
                throw new InvalidDataException("payload.state." + field.Name + ":type");
        if (!valid) return;
        foreach (var key in features.Keys)
        {
            bool present = state.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null;
            if (masks.TryGetValue(key, out var mask))
            {
                if (!state.TryGetProperty(mask, out var flag) || flag.ValueKind == JsonValueKind.Null || flag.GetBoolean() != present)
                    throw new InvalidDataException("payload.state." + key + ":mask");
            }
            else if (!present) throw new InvalidDataException("payload.state." + key + ":required");
        }
    }

    // Only the vocabulary used by the bundled, immutable v1 schema is accepted.
    static bool Matches(JsonElement e, string kind) => kind switch
    {
        "object" => e.ValueKind == JsonValueKind.Object,
        "array" => e.ValueKind == JsonValueKind.Array,
        "string" => e.ValueKind == JsonValueKind.String,
        "number" => e.ValueKind == JsonValueKind.Number,
        "int" or "integer" => e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out _),
        "bool" or "boolean" => e.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => e.ValueKind == JsonValueKind.Null,
        _ => false
    };
    static void Check(JsonElement e, JsonElement rule, string path)
    {
        bool Has(string key, out JsonElement value) => rule.TryGetProperty(key, out value);
        void Require(bool ok, string code) { if (!ok) throw new InvalidDataException(path + ":" + code); }
        if (Has("type", out var t)) Require(t.ValueKind == JsonValueKind.Array ?
            t.EnumerateArray().Any(x => Matches(e, x.GetString()!)) : Matches(e, t.GetString()!), "type");
        if (Has("const", out var c)) Require(e.GetRawText() == c.GetRawText(), "const");
        if (Has("enum", out var choices)) Require(e.ValueKind == JsonValueKind.String &&
            choices.EnumerateArray().Any(x => x.GetString() == e.GetString()), "enum");
        if (e.ValueKind == JsonValueKind.Null) return;
        if (Has("minLength", out _)) Require(!string.IsNullOrWhiteSpace(e.GetString()), "empty");
        if (Has("format", out _)) Require(e.TryGetDateTimeOffset(out var dt) && dt.Offset == TimeSpan.Zero &&
            (e.GetString()!.EndsWith('Z') || e.GetString()!.EndsWith("+00:00", StringComparison.Ordinal)), "utc");
        if (Has("minimum", out var min)) Require(e.GetDouble() >= min.GetDouble(), "minimum");
        if (Has("exclusiveMinimum", out min)) Require(e.GetDouble() > min.GetDouble(), "exclusiveMinimum");
        if (Has("maximum", out var max)) Require(e.GetDouble() <= max.GetDouble(), "maximum");
        if (Has("items", out var items))
        {
            Require(e.GetArrayLength() > 0, "empty");
            var set = new HashSet<string>();
            foreach (var v in e.EnumerateArray()) { Check(v, items, path + "[]"); Require(set.Add(v.GetString()!), "duplicate"); }
        }
        if (Has("required", out var keys))
            foreach (var key in keys.EnumerateArray()) Require(e.TryGetProperty(key.GetString()!, out _), "missing." + key.GetString());
        if (Has("properties", out var properties))
            foreach (var f in e.EnumerateObject())
            {
                Require(properties.TryGetProperty(f.Name, out var prop), "unknown." + f.Name);
                Check(f.Value, prop, path + "." + f.Name);
            }
    }
}
