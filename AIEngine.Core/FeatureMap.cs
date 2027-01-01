using System.Text.Json;

namespace AIEngine.Core;

public sealed record FeatureSpec(string Environment, JsonElement Fields, string[] RequiredForTraining)
{
    public static FeatureSpec From(JsonElement manifest) => new(manifest.S("environment"), manifest.GetProperty("features"),
        manifest.TryGetProperty("trainingRequires", out var names) ? names.EnumerateArray().Select(x => x.GetString()!).ToArray() : []);
}
public sealed record Column(string Name, string Kind, string Unit, string? Mask, bool Required, double[] Cuts, double[] Quartiles, string[] Categories);
public sealed record FeatureMap(int Version, string Environment, string SpecDigest, Column[] Columns)
{
    public static double[] Cuts(JsonElement field)
    {
        if (!field.TryGetProperty("cuts", out var cuts)) return [];
        if (field.S("type") is not ("int" or "number") || cuts.ValueKind != JsonValueKind.Array ||
            cuts.GetArrayLength() is 0 or > 1024) throw new InvalidDataException("Invalid numeric cuts");
        var values = cuts.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetDouble() : double.NaN).ToArray();
        if (values.Where((x, i) => !double.IsFinite(x) || i > 0 && values[i - 1] >= x).Any()) throw new InvalidDataException("Cuts must increase");
        return values;
    }
    public static string Digest(FeatureSpec spec) => Bundle.Digest(JsonSerializer.SerializeToUtf8Bytes(spec));
    public static FeatureMap Fit(FeatureSpec spec, IEnumerable<string> training, Action? check = null)
    {
        var fields = spec.Fields.EnumerateObject().OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        var numbers = fields.Select(_ => new List<double>()).ToArray();
        var words = fields.Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();
        int n = 0;
        foreach (string raw in training)
        {
            if (n++ % 128 == 0) check?.Invoke();
            var row = Wire.Parse(raw);
            for (int i = 0; i < fields.Length; i++)
            {
                if (!row.TryGetProperty(fields[i].Name, out var v)) continue;
                if (v.ValueKind == JsonValueKind.Number) numbers[i].Add(v.GetDouble());
                else if (v.ValueKind == JsonValueKind.String) words[i].Add(v.GetString()!);
            }
        }
        var columns = new List<Column>();
        for (int i = 0; i < fields.Length; i++)
        {
            check?.Invoke();
            var f = fields[i];
            var def = f.Value;
            var xs = numbers[i];
            xs.Sort();
            var quartiles = xs.Count == 0 ? Array.Empty<double>() : new[] { .25, .5, .75 }.Select(q => xs[(int)Math.Floor((xs.Count - 1) * q)]).ToArray();
            var mask = def.TryGetProperty("knownBy", out _) ? def.S("knownBy") : null;
            columns.Add(new(f.Name, def.S("type"), def.S("unit"), mask, mask == null || spec.RequiredForTraining.Contains(f.Name),
                Cuts(def), quartiles, words[i].Order(StringComparer.Ordinal).ToArray()));
        }
        return new(1, spec.Environment, Digest(spec), columns.ToArray());
    }

    public string? Key(string raw, IEnumerable<string> candidates)
    {
        if (Version != 1) return null;
        var state = Wire.Parse(raw);
        if (state.ValueKind != JsonValueKind.Object || state.EnumerateObject().Any(f => !Columns.Any(c => c.Name == f.Name))) return null;
        var values = new object?[Columns.Length];
        for (int i = 0; i < Columns.Length; i++)
        {
            var c = Columns[i];
            bool known = state.TryGetProperty(c.Name, out var v) && v.ValueKind != JsonValueKind.Null;
            if (c.Mask != null && (!state.TryGetProperty(c.Mask, out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                flag.GetBoolean() != known)) return null;
            if (!known) { if (c.Required) return null; continue; }
            switch (c.Kind)
            {
                case "bool" when v.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    values[i] = v.GetBoolean(); break;
                case "string" when v.ValueKind == JsonValueKind.String:
                    int code = Array.BinarySearch(c.Categories, v.GetString()!, StringComparer.Ordinal);
                    values[i] = code < 0 ? -1 : code; break;
                case "int" when v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long integer):
                    if (c.Cuts.Length == 0) { values[i] = integer; break; }
                    values[i] = Bucket(c.Cuts, integer); break;
                case "number" when v.ValueKind == JsonValueKind.Number:
                    double value = v.GetDouble();
                    values[i] = c.Cuts.Length == 0 ? value : Bucket(c.Cuts, value); break;
                default: return null;
            }
        }
        return JsonSerializer.Serialize(new { Version, Environment, SpecDigest, values, actions = candidates.Order(StringComparer.Ordinal) });
    }
    static int Bucket(double[] cuts, double value)
    {
        int index = Array.BinarySearch(cuts, value);
        return index >= 0 ? index + 1 : ~index;
    }
}
