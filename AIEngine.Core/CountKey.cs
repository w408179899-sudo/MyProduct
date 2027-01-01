using System.Text.Json;
namespace AIEngine.Core;

public sealed class Cell
{
    public Dictionary<string, long> Counts { get; init; } = new();
    public HashSet<string> Roots { get; init; } = new();
}
public static class CountKey
{
    public static string Create(string raw, IEnumerable<string> candidates)
    {
        var state = Wire.Parse(raw);
        var ordered = state.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => new { x.Name, x.Value });
        return JsonSerializer.Serialize(new { features = ordered, actions = candidates.Order(StringComparer.Ordinal) });
    }
}
