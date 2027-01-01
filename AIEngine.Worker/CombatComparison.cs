using AIEngine.Adapters.Wow;
using AIEngine.Core;
using System.Text.Json;
using System.Globalization;

internal sealed class CombatComparison : IAdvisor
{
    sealed record Line(CombatRow Row, uint? Suggestion);
    readonly Dictionary<(string, string, string), uint> suggestions = new();
    public static Task<Comparison> Read(string path, string manifest, CancellationToken stop)
    {
        var catalog = new SchemaCatalog(File.ReadAllText(manifest));
        var source = new CombatComparison();
        var rows = new List<CombatRow>();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            PropertyNameCaseInsensitive = false
        };
        foreach (var text in File.ReadLines(path))
        {
            if (System.Text.Encoding.UTF8.GetByteCount(text) > Wire.MaxBytes || rows.Count >= 100000) throw new InvalidDataException("Oversized tape");
            var line = Wire.Parse(text).Deserialize<Line>(options);
            if (line?.Row is not { Observation: { } observation, Receipt: not null } row)
                throw new InvalidDataException("Missing published observation or receipt");
            rows.Add(row);
            if (line.Suggestion is uint value) source.suggestions.TryAdd((observation.Instance, observation.Session, row.Decision), value);
        }
        if (rows.Count == 0) throw new InvalidDataException("Empty tape");
        return CombatShadow.CompareAsync(catalog, rows, source, TimeSpan.FromMilliseconds(500), stop);
    }
    public ValueTask<Advice> DecideAsync(Request r, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        bool found = suggestions.TryGetValue((r.Scope.Instance, r.Scope.Session, r.Id), out uint skill);
        return ValueTask.FromResult(new Advice(r.Id, r.Scope, r.State.Id, found ? skill.ToString(CultureInfo.InvariantCulture) : null,
            found ? Reject.None : Reject.Uncovered, null, null));
    }
}
