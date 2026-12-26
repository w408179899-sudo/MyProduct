using System.Text.Json;
using Wow.Infrastructure.Diagnostics;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record SurveyCosts(int Account, int Calls, int NewSurveys, int Complete,
        int Missing, int Invalid, double? CallsPerMinute, double? MedianMs, double? P95Ms, double? MaxMs);

    internal static IEnumerable<SurveyCosts> SurveyCost(string root)
    {
        int account = 0;
        foreach (var worker in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            if (!Guid.TryParseExact(Path.GetFileName(worker), "N", out _)) continue;
            var logs = Path.Combine(worker, "logs");
            if (!Directory.Exists(logs)) logs = worker;
            yield return ReadSurveyCosts(++account, logs);
        }
        if (account == 0) throw new InvalidDataException("No worker directories found.");
    }

    private static SurveyCosts ReadSurveyCosts(int account, string logs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var samples = new List<(DateTimeOffset Time, long? Version, bool Complete, double Ms)>();
        int invalid = 0;
        foreach (var file in Directory.EnumerateFiles(logs, "*.log"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("hunt.pressure.survey", StringComparison.Ordinal) || !seen.Add(line)) continue;
                try
                {
                    var entry = FileLogCodec.Parse(line);
                    if (entry.EventName != "hunt.pressure.survey") continue;
                    var fields = entry.Fields;
                    var ms = ((JsonElement)fields["elapsedMs"]!).GetDouble();
                    var complete = ((JsonElement)fields["complete"]!).GetBoolean();
                    long? version = fields["publication"] is JsonElement value && value.ValueKind != JsonValueKind.Null
                        ? value.GetInt64() : null;
                    if (!double.IsFinite(ms) || ms < 0 || version is <= 0 || (complete && version == null))
                        throw new InvalidDataException();
                    samples.Add((entry.Timestamp, version, complete, ms));
                }
                catch (Exception error) when (error is JsonException or InvalidDataException or FormatException
                    or InvalidOperationException or ArgumentException or KeyNotFoundException or InvalidCastException)
                {
                    invalid++;
                }
            }
        }
        samples.Sort((a, b) => a.Time.CompareTo(b.Time));
        int fresh = 0, completeCount = 0;
        long? previous = null;
        foreach (var sample in samples)
        {
            if (sample.Version == null || sample.Version == previous) continue;
            previous = sample.Version;
            fresh++;
            if (sample.Complete) completeCount++;
        }
        var times = samples.Select(s => s.Ms).Order().ToArray();
        double? Percentile(double p) => times.Length == 0 ? null : times[(int)Math.Ceiling(times.Length * p) - 1];
        var minutes = samples.Count < 2 ? 0 : (samples[^1].Time - samples[0].Time).TotalMinutes;
        return new(account, samples.Count, fresh, completeCount, samples.Count(s => s.Version == null), invalid,
            minutes > 0 ? (samples.Count - 1) / minutes : null, Percentile(.5), Percentile(.95), Percentile(1));
    }
}
