using System.Text.Json;
using AIEngine.Core;

namespace AIEngine.Data;

public sealed record RiskOutcome(string Feature, long WindowMs, bool Occurred, string Observation);
public sealed record EpisodeOutcome(string Policy, string Arm, string Result, long ElapsedMs,
    double[] SelectionProbabilities, AttributedReward[] Rewards, string TerminalEvent);

internal sealed class OutcomeLabels
{
    readonly JsonElement manifest;
    readonly JsonElement[] rows;
    readonly Dictionary<string, JsonElement> events;
    readonly ReplayReport replay;
    readonly bool complete;
    readonly JsonElement? firstTrue, lastFalse;
    readonly bool inconsistent;
    static long Number(JsonElement e, string key) => e.GetProperty(key).GetInt64();
    static JsonElement Payload(JsonElement e) => e.GetProperty("payload");
    public OutcomeLabels(JsonElement manifest, JsonElement[] rows, ReplayReport replay)
    {
        this.manifest = manifest;
        this.rows = rows.OrderBy(e => Number(e, "mono")).ThenBy(e => Number(e, "seq")).ToArray();
        this.replay = replay;
        events = rows.ToDictionary(e => e.S("eid"));
        complete = replay.TerminalLabels == 1 && replay.Decisions == replay.Transitions &&
            rows.Select(e => (e.S("clock"), Number(e, "hz"))).Distinct().Count() == 1 &&
            rows.Select(e => e.S("manifest")).Distinct().Count() == 1 &&
            rows.Count(e => e.S("event") == "EpisodeStart") == 1;
        if (!complete) return;
        var begin = Number(this.rows.Single(e => e.S("event") == "EpisodeStart"), "mono");
        var end = Number(this.rows.Single(e => e.S("event") == "EpisodeEnd"), "mono");
        if (begin > end || this.rows.Any(e => e.S("event") is not ("SessionStart" or "SessionEnd") &&
            (Number(e, "mono") < begin || Number(e, "mono") > end))) { complete = false; return; }
        if (!manifest.TryGetProperty("risk", out var spec)) return;
        string name = spec.S("feature");
        foreach (var e in this.rows)
        {
            if (e.S("event") != "Observation") continue;
            var p = Payload(e);
            if (!p.GetProperty("valid").GetBoolean() || !p.GetProperty("state").TryGetProperty(name, out var flag)) continue;
            if (flag.ValueKind == JsonValueKind.True) firstTrue ??= e;
            if (flag.ValueKind == JsonValueKind.False) lastFalse = e;
        }
        inconsistent = firstTrue is { } hit && lastFalse is { } clear && Number(clear, "mono") >= Number(hit, "mono");
    }
    public string Source(string decision)
    {
        var e = events[decision];
        var value = Payload(e).S("source");
        if (value != "human") return value;
        return manifest.TryGetProperty("authorizedHumanSessions", out var list) &&
            list.EnumerateArray().Any(x => x.GetString() == e.S("session")) ? "human" : "unreviewed";
    }
    public RiskOutcome? Risk(string[] route)
    {
        if (!complete || !manifest.TryGetProperty("risk", out var risk)) return null;
        var name = risk.S("feature");
        long ms = Number(risk, "windowMs");
        var start = events[route[2]];
        long at = Number(start, "mono");
        var before = Payload(events[route[0]]).GetProperty("state");
        if (!before.TryGetProperty(name, out var prior) || prior.ValueKind != JsonValueKind.False) return null;
        if (inconsistent) return null;
        var target = (decimal)ms * Number(start, "hz");
        decimal Elapsed(JsonElement row) => (Number(row, "mono") - (decimal)at) * 1000;
        // A latched flag cannot clear inside an episode. Never backdate a late positive.
        if (firstTrue is { } hit && Elapsed(hit) > 0 && Elapsed(hit) <= target)
            return new(name, ms, true, hit.S("eid"));
        if (lastFalse is { } negative && Elapsed(negative) >= target)
            return new(name, ms, false, negative.S("eid"));
        return null;
    }
    public EpisodeOutcome? Return()
    {
        if (!complete || replay.PendingRewards != 0 || replay.Decisions == 0) return null;
        var end = rows.Single(e => e.S("event") == "EpisodeEnd");
        var decisions = rows.Where(e => e.S("event") == "Decision").ToArray();
        if (decisions.Any(e => Source(e.S("eid")) == "unreviewed")) return null;
        var probabilities = decisions.Select(e => Payload(e).GetProperty("probability")).ToArray();
        if (probabilities.Any(p => p.ValueKind != JsonValueKind.Number || p.GetDouble() <= 0 || p.GetDouble() > 1)) return null;
        return new(manifest.S("policy"), manifest.S("trialArm"), Payload(end).S("result"), Number(Payload(end), "elapsedMs"),
            probabilities.Select(p => p.GetDouble()).ToArray(), replay.Rewards.Where(x => x.Scope == "episode").ToArray(), end.S("eid"));
    }
}
