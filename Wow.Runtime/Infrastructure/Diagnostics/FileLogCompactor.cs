namespace Wow.Infrastructure.Diagnostics;

internal sealed record FileLogEntry(DateTimeOffset Timestamp, string Level, string EventName,
    IReadOnlyDictionary<string, object?> Fields, string? Error);

/// <summary>File-output policy only; runtime and in-memory diagnostics retain their original events.</summary>
internal sealed class FileLogCompactor
{
    private sealed record Rule(TimeSpan Interval, string Key, string Signature);
    private sealed class Sample(FileLogEntry entry, Rule rule)
    {
        public FileLogEntry Last { get; set; } = entry;
        public Rule Rule { get; set; } = rule;
        public DateTimeOffset WrittenAt { get; set; } = entry.Timestamp;
        public DateTimeOffset FirstSuppressedAt { get; set; }
        public int Suppressed { get; set; }
    }

    private readonly Dictionary<string, Sample> samples = new(StringComparer.OrdinalIgnoreCase);
    public void Clear() => samples.Clear();

    public IReadOnlyList<FileLogEntry> Accept(FileLogEntry entry)
    {
        var output = new List<FileLogEntry>();
        var flush = entry.Level == "error" || entry.EventName == "worker.loop.exit";
        foreach (var sample in samples.Values)
            if (sample.Suppressed > 0 && (flush || entry.Timestamp - sample.WrittenAt >= sample.Rule.Interval))
                Flush(sample, entry.Timestamp, output);

        var rule = SamplingRule(entry);
        if (rule is null) { output.Add(entry); return output; }
        if (samples.TryGetValue(rule.Key, out var current))
        {
            if (current.Rule.Signature == rule.Signature && entry.Timestamp - current.WrittenAt < rule.Interval)
            {
                if (current.Suppressed == 0) current.FirstSuppressedAt = entry.Timestamp;
                current.Suppressed++;
                current.Last = entry;
                return output;
            }
            Flush(current, entry.Timestamp, output);
        }
        else if (samples.Count >= 512)
        {
            var oldest = samples.MinBy(pair => pair.Value.WrittenAt);
            Flush(oldest.Value, entry.Timestamp, output);
            samples.Remove(oldest.Key);
        }
        samples[rule.Key] = new(entry, rule);
        output.Add(entry);
        return output;
    }

    private static void Flush(Sample sample, DateTimeOffset now, List<FileLogEntry> output)
    {
        if (sample.Suppressed == 0) return;
        var fields = new Dictionary<string, object?>(sample.Last.Fields)
        {
            ["suppressedCount"] = sample.Suppressed,
            ["firstSuppressedAt"] = sample.FirstSuppressedAt,
            ["lastSuppressedAt"] = sample.Last.Timestamp
        };
        output.Add(sample.Last with { Timestamp = now, Fields = fields });
        sample.Suppressed = 0;
        sample.WrittenAt = now;
    }

    private static Rule? SamplingRule(FileLogEntry entry)
    {
        if (entry.EventName != "worker.task_retry" || entry.Level != "warn") return null;
        var worker = Text(entry.Fields, "workerId");
        var attempt = Text(entry.Fields, "attempt");
        return new(TimeSpan.FromSeconds(30), entry.EventName + "|" + worker + "|" + attempt,
            Text(entry.Fields, "error"));
    }
    private static string Text(IReadOnlyDictionary<string, object?> fields, string key) =>
        fields.TryGetValue(key, out var value) ? Convert.ToString(value) ?? string.Empty : string.Empty;
}
