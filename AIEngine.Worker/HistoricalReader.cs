using AIEngine.Core;
using System.IO.Compression;
using System.Text.Json;

// This adapter consumes the allowlisted export only. No process, account DB, or device access.
internal static class HistoricalReader
{
    public static object Audit(string path)
    {
        using var file = File.OpenRead(path);
        using Stream input = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(file, CompressionMode.Decompress) : file;
        using var reader = new StreamReader(input);
        var ids = new HashSet<Guid>();
        int count = 0, steps = 0, confirmed = 0, unknown = 0, blocked = 0, eligible = 0, divergence = 0, missing = 0;
        int? expected = null;
        int withSuggestion = 0, againstBaseline = 0, matchingActual = 0, invalidSuggestion = 0;
        while (reader.ReadLine() is { } line)
        {
            if (expected != null) throw new InvalidDataException("Records after footer");
            var row = Wire.Parse(line);
            if (row.S("Format") == "combat-training-end-v2")
            {
                expected = row.GetProperty("Count").GetInt32();
                continue;
            }
            if (row.S("Format") != "combat-training-v2" || !ids.Add(row.GetProperty("BattleId").GetGuid()))
                throw new InvalidDataException("Format or duplicate battle");
            count++;
            bool clean = row.GetProperty("Clean").GetBoolean() && !row.GetProperty("Contested").GetBoolean();
            foreach (var step in row.GetProperty("Steps").EnumerateArray())
            {
                steps++;
                uint actual = step.GetProperty("SpellId").GetUInt32();
                if (actual == 0) { blocked++; continue; }
                if (!step.TryGetProperty("Feedback", out var result) || result.GetString() != "confirmed")
                { unknown++; continue; }
                confirmed++;
                if (!clean || !step.TryGetProperty("Candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array ||
                    !candidates.EnumerateArray().Any(x => x.GetUInt32() == actual) ||
                    !step.TryGetProperty("Baseline", out var baseline) || baseline.GetUInt32() == 0 ||
                    !candidates.EnumerateArray().Any(x => x.GetUInt32() == baseline.GetUInt32()))
                { missing++; continue; }
                eligible++;
                if (actual != baseline.GetUInt32()) divergence++;
                if (step.TryGetProperty("Suggested", out var suggested) && suggested.ValueKind == JsonValueKind.Number &&
                    suggested.TryGetUInt32(out var skill) && skill != 0)
                {
                    if (!candidates.EnumerateArray().Any(c => c.GetUInt32() == skill)) { invalidSuggestion++; continue; }
                    withSuggestion++;
                    if (skill != baseline.GetUInt32()) againstBaseline++;
                    if (skill == actual) matchingActual++;
                }
            }
        }
        if (expected != count) throw new InvalidDataException("Missing or incorrect export footer");
        return new
        {
            battles = count,
            steps,
            blocked,
            confirmed,
            unknown,
            eligible,
            divergence,
            missing,
            withSuggestion,
            againstBaseline,
            matchingActual,
            invalidSuggestion,
            mode = "offline-audit-only",
            trainingLabels = 0,
            limitations = "No authoritative session/snapshot chain or guaranteed pure mechanical teacher."
        };
    }
}
