using AIEngine.Adapters.Wow;
using AIEngine.Core;
using System.Globalization;
using System.Text.Json;

internal sealed record Entry(int Version, string Kind, string Instance, string Session, string Root, string Decision,
    string? Snapshot, string? Receipt, string? Origin, long Tick, long Hz, DateTimeOffset Utc, uint? GameTick,
    Guid Build, JsonElement Rules, uint? LegacyAdvice, bool Restricted, uint[]? Actions, uint[]? Candidates, long? Health, long? MaximumHealth, int? Points, int? Energy,
    uint Mechanical, uint Skill, string? Preference, bool? Acknowledged, int Presses, long Lost)
{
    public bool Linked => Version == 1 && new[] { Instance, Session, Root, Decision }.All(Id) &&
        Tick >= 0 && Utc != default && Utc.Offset == TimeSpan.Zero && Lost >= 0;
    public static bool Id(string? id) => Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty;
    public bool State => Id(Snapshot) && Health is >= 0 && MaximumHealth >= Health && Energy is >= 0 &&
        Points is >= 0 and <= 5 && GameTick != null;
    public bool Submission => Linked && Kind == "submitted" && State && Health > 0 && Id(Receipt) &&
        Origin == "provider-published" && Build != Guid.Empty && Hz is > 0 and <= 1_000_000_000 &&
        Rules.ValueKind == JsonValueKind.Object && Tick < long.MaxValue - Hz * 10 && Actions is { Length: > 0 } && !Actions.Contains(0u) &&
        Candidates is { Length: > 0 } && Candidates.All(Actions.Contains) &&
        Candidates.Distinct().Count() == Candidates.Length && Candidates.Contains(Mechanical) && Candidates.Contains(Skill);
    public object Features() => new
    {
        classId = 4, health = Health, maximumHealth = MaximumHealth,
        energy = Energy, energyKnown = true, points = Points, pointsKnown = true
    };
    public string Configuration => Build.ToString("N") + "-" + string.Join("-", Actions!) + "-" + Rules.GetRawText();
    public CombatRow Row() => new(
        new(Origin!, Instance, Session, Snapshot!, Tick, Hz, Instance, 4, Energy, Points, Health!.Value, MaximumHealth!.Value),
        Root, Decision, "mechanical-only", Mechanical, [.. Candidates!], Tick + Hz * 8,
        new(Instance, Session, Snapshot!, Decision, Instance, Tick, Skill, Receipt!));

    public string Manifest()
    {
        var id = "rogue-v1-" + Bundle.Digest(System.Text.Encoding.UTF8.GetBytes(Configuration));
        return JsonSerializer.Serialize(new
        {
            id, project = "wow", hostBuild = Build, schema = 1, config = id, environment = "combat",
            objective = "imitate", features = new
            {
                classId = new { type = "int", unit = "id" },
                health = new { type = "int", unit = "hp" },
                maximumHealth = new { type = "int", unit = "hp" },
                energy = new { type = "int", unit = "energy", knownBy = "energyKnown" },
                energyKnown = new { type = "bool", unit = "flag" },
                points = new { type = "int", unit = "points", knownBy = "pointsKnown" },
                pointsKnown = new { type = "bool", unit = "flag" }
            },
            actions = Actions!.Select(Spell), profile = new { id = "wow-observe", generator = "fixed-v1", seed = "1", weights = new { cost = 1 } },
            policy = "clone-v1", trialArm = "shadow", maxTransitionMs = 8000
        });
    }
    static string Spell(uint id) => id.ToString(CultureInfo.InvariantCulture);

    // One observation window per recorded submission. All windows in a fight share a split root.
    public IEnumerable<string> Events(Entry end, SchemaCatalog schema)
    {
        var seq = 0;
        string Line(Entry e, string kind, object payload)
        {
            var line = JsonSerializer.Serialize(new
            {
                v = 1, project = "wow", instance = Instance, session = Session, episode = Decision,
                stream = Decision, seq = ++seq, eid = Decision + "-" + seq, utc = e.Utc, mono = e.Tick,
                clock = Instance, hz = Hz, profile = schema.Profile, manifest = schema.Id, @event = kind, payload
            });
            schema.Validate(line);
            return line;
        }
        var ms = (long)((end.Tick - Tick) * 1000m / Hz);
        var action = Spell(Skill);
        yield return Line(this, "EpisodeStart", new { root = Root, objective = "imitate" });
        yield return Line(this, "Observation", new { snapshot = Snapshot, state = Features(), valid = true });
        yield return Line(this, "Decision", new { snapshot = Snapshot, decision = Decision,
            candidates = Candidates!.Select(Spell), baseline = Spell(Mechanical), suggestion = (string?)null, selected = action,
            source = "mechanical", mode = "collect", probability = (double?)null, epoch = 1, reason = "baseline-aligned" });
        yield return Line(this, "ActionSubmitted", new { decision = Decision, actionId = Receipt, action });
        yield return Line(end, "Observation", new { snapshot = end.Snapshot, state = end.Features(), valid = true });
        yield return Line(end, "Feedback", new { actionId = Receipt, decision = Decision, outcome = "confirmed",
            nextSnapshot = end.Snapshot, costMs = ms });
        yield return Line(end, "Reward", new { scope = "action", metric = "elapsed", value = ms, unit = "ms", refs = new[] { Receipt } });
        yield return Line(end, "EpisodeEnd", new { result = "truncated", elapsedMs = ms });
    }
}
