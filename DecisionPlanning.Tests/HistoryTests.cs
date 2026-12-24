using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DecisionPlanning;

internal static class HistoryTests
{
    private static readonly DateOnly Today = new(2026, 12, 24);
    private static readonly Persona Person = Persona.Generate("history😀", 123);
    private static readonly ActivityCatalog Catalog = new([]);

    public static (string, Action)[] Cases() =>
    [
        ("legacy duplicate dates rejected before migration, original days still roll over", Legacy),
        ("recent days may have gaps but must be ordered within the previous seven days", Calendar),
        ("malformed identifiers cannot replace a valid checkpoint", InvalidIds),
        ("complete Unicode identifiers retain the daily completion limit after reload", UnicodeRoundTrip),
        ("duplicate decoded JSON keys rejected in legacy and nested objects", DuplicateKeys),
        ("strict checkpoint decoding preserves valid BOMs and rejects damaged files", StrictEncoding)
    ];

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Checkpoint history assertion failed.");
    }

    private static InvalidDataException Reject(Action attempt)
    {
        try { attempt(); }
        catch (InvalidDataException error) { return error; }
        throw new Exception("Invalid history accepted.");
    }

    private static PlannerState Week()
    {
        var e = new DecisionEngine(Catalog, Person);
        for (int i = -7; i <= 0; i++) e.OpenDay(Today.AddDays(i), new());
        return e.State;
    }

    private static void Legacy()
    {
        foreach (int version in new[] { 1, 2, 3 })
        {
            var legacy = JsonNode.Parse(DecisionFiles.Encode(Week()))!.AsObject();
            legacy.Remove("Checksum");
            legacy.Remove("Revision");
            legacy["Version"] = version;
            if (version == 1) legacy.Remove("RetryAfter");
            var state = DecisionFiles.Decode(legacy.ToJsonString());
            Check(state.Recent.Length == 7);
            var e = new DecisionEngine(Catalog, state);
            e.OpenDay(Today.AddDays(1), new());
            Check(DecisionFiles.Decode(DecisionFiles.Encode(e.State)).Recent.Length == 7);
            legacy["Recent"]![0]!["Date"] = legacy["Recent"]![1]!["Date"]!.GetValue<string>();
            Reject(() => DecisionFiles.Decode(legacy.ToJsonString()));
        }
    }

    private static void Calendar()
    {
        var state = Week();
        var days = state.Recent;
        var sparse = state with { Recent = [days[0], days[3], days[6]] };
        Check(DecisionFiles.Decode(DecisionFiles.Encode(sparse)).Recent.Length == 3);
        Reject(() => new DecisionEngine(Catalog, state with { Recent = [days[3], days[0]] }));
        foreach (int offset in new[] { -8, 0, 1 })
            Reject(() => DecisionFiles.Encode(state with { Recent = [days[0] with { Date = Today.AddDays(offset) }] }));
        Reject(() => DecisionFiles.Encode(state with { Day = null }));
    }

    private static void InvalidIds()
    {
        var state = Week();
        var day = state.Day!;
        var summary = state.Recent[0];
        var directory = Directory.CreateTempSubdirectory("history-checkpoint-");
        try
        {
            string path = Path.Combine(directory.FullName, "state.json");
            DecisionFiles.Save(path, state);
            var original = File.ReadAllText(path);
            var next = state with { Revision = state.Revision + 1 };
            foreach (var id in new[] { "维修\uD83D", "\uDE00", " " })
            {
                Reject(() => DecisionFiles.Save(path, next with { Lifetime = state.Lifetime.Add(id, new History()) }));
                Reject(() => DecisionFiles.Encode(state with { RetryAfter = state.RetryAfter.Add(id, DateTimeOffset.UnixEpoch) }));
                Reject(() => DecisionFiles.Encode(state with { Recent = [summary with { Minutes = summary.Minutes.Add(id, 0) }] }));
                Reject(() => DecisionFiles.Encode(state with { Day = day with { Plan = [new PlanItem(id, 1)] } }));
                var failed = new Progress(Starts: 1, Unsuccessful: 1, Suppressed: true);
                Reject(() => DecisionFiles.Encode(state with { Sequence = 1, Day = day with { Usage = day.Usage.Add(id, failed) } }));
            }
            var mixed = state.RetryAfter.WithComparers(StringComparer.Ordinal).Add("Work", DateTimeOffset.UnixEpoch);
            var loaded = DecisionFiles.Decode(DecisionFiles.Encode(state with { RetryAfter = mixed }));
            Check(loaded.RetryAfter.ContainsKey("Work") && !loaded.RetryAfter.ContainsKey("work"));
            Reject(() => new DecisionEngine(Catalog, state with { RetryAfter = mixed.WithComparers(StringComparer.OrdinalIgnoreCase) }));
            Check(File.ReadAllText(path) == original && !File.Exists(path + ".bak"));
        }
        finally { directory.Delete(true); }
    }

    private static void UnicodeRoundTrip()
    {
        var spec = new ActivitySpec("维修😀", "equipment", "repair",
            ImmutableDictionary<string, int>.Empty.Add("economy", 1), 5, 5) { Repeatable = false };
        var catalog = new ActivityCatalog([spec]);
        var e = new DecisionEngine(catalog, Person);
        e.OpenDay(Today, new());
        e.Report(e.Next(new()).Ticket!, Outcome.Completed, 5);
        var restored = new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(e.State)));
        Check(restored.Next(new()).Kind == DecisionKind.Idle);
        restored.OpenDay(Today.AddDays(1), new());
        Check(DecisionFiles.Decode(DecisionFiles.Encode(restored.State)).Recent.Single().Minutes[spec.Id] == 5);
    }

    private static void DuplicateKeys()
    {
        var old = JsonNode.Parse(DecisionFiles.Encode(Week()))!.AsObject();
        old.Remove("Checksum");
        old.Remove("Revision");
        old["Version"] = 3;
        var json = old.ToJsonString();
        Reject(() => DecisionFiles.Decode(json.Replace("\"Version\":3", "\"Version\":3,\"Version\":3")));
        var bad = json.Replace("\"RetryAfter\":{}", """ "RetryAfter":{"secret":"2027-01-01T00:00:00Z","\u0073ecret":"2026-01-01T00:00:00Z"} """);
        var error = Reject(() => DecisionFiles.Decode(bad));
        Check(error.Message.Contains("Duplicate") && !error.Message.Contains("secret"));
        using var nested = JsonDocument.Parse("""[{"p":[{"id":1,"i\u0064":2}]}]""");
        Reject(() => DecisionFiles.ValidateJsonKeys(nested.RootElement));
        using var distinct = JsonDocument.Parse("""[{"id":1,"Id":2},{"id":3}]""");
        DecisionFiles.ValidateJsonKeys(distinct.RootElement);
    }

    private static void StrictEncoding()
    {
        var state = Week();
        var json = DecisionFiles.Encode(state);
        var directory = Directory.CreateTempSubdirectory("strict-checkpoint-");
        try
        {
            string path = Path.Combine(directory.FullName, "state.json");
            foreach (var encoding in new Encoding[] { new UTF8Encoding(false), Encoding.UTF8, Encoding.Unicode,
                Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true) })
            {
                File.WriteAllText(path, json, encoding);
                Check(DecisionFiles.Load(path, Person.Id).Profile.Id == Person.Id);
                File.WriteAllBytes(path, [.. File.ReadAllBytes(path), 0xFF]);
                var error = Reject(() => DecisionFiles.Load(path, Person.Id));
                Check(error.Message.Contains("encoding"));
            }
            // A replacement decoder would turn this bad byte into a legal character
            // inside the string, silently accepting a different legacy identifier.
            var legacy = JsonNode.Parse(json)!.AsObject();
            legacy.Remove("Checksum");
            legacy.Remove("Revision");
            legacy["Version"] = 3;
            legacy["Profile"]!["Id"] = "bad-id";
            var corrupt = Encoding.UTF8.GetBytes(legacy.ToJsonString());
            corrupt[corrupt.AsSpan().IndexOf("bad-id"u8)] = 0xFF;
            File.WriteAllBytes(path, corrupt);
            var log = new List<DecisionEvent>();
            File.WriteAllText(path + ".bak", json);
            Check(Reject(() => DecisionFiles.Load(path, "\uFFFDad-id", log.Add)).Message.Contains("encoding"));
            Check(log.Single(x => x.Name == "checkpoint.backup").Reason == "wrong_persona");
            log.Clear();
            Reject(() => DecisionFiles.Load(path, Person.Id, log.Add));
            Check(log.Single(x => x.Name == "checkpoint.backup").Reason == "available");
            Reject(() => DecisionFiles.Save(path, state with { Revision = state.Revision + 1 }));
            Check(File.ReadAllBytes(path).SequenceEqual(corrupt) && File.ReadAllText(path + ".bak") == json);
            log.Clear();
            File.WriteAllBytes(path + ".bak", [0xFF]);
            Reject(() => DecisionFiles.Load(path, Person.Id, log.Add));
            Check(log.Single(x => x.Name == "checkpoint.backup").Reason == "unusable");
        }
        finally { directory.Delete(true); }
    }
}
