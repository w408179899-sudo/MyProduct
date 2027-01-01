using AIEngine.Core;
using System.Text.Json;

namespace AIEngine.Data;

public sealed record Transition(string Decision, string Action, string Before, string After, long CostMs, string[] EventIds);
public sealed record AttributedReward(string EventId, string Scope, string Metric, double Value, string Unit, string[] ActionIds, string[] Decisions);
public sealed record ReplayReport(int Decisions, int Matches, int Disagreements, int AiSelected, int Submitted,
    int Confirmed, int Transitions, int TerminalLabels, int Incomplete, long ElapsedMs, Transition[] Samples,
    AttributedReward[] Rewards, int PendingRewards);

public static class Correlator
{
    static JsonElement P(JsonElement e) => e.GetProperty("payload");
    static long N(JsonElement e, string k) => e.GetProperty(k).GetInt64();
    static string? Optional(JsonElement e, string k) => P(e).TryGetProperty(k, out var p) ? p.GetString() : null;

    static JsonElement Resolve(JsonElement[] feedback)
    {
        var byId = feedback.ToDictionary(e => e.S("eid"));
        var replaced = new HashSet<string>();
        foreach (var row in feedback)
        {
            if (Optional(row, "supersedes") is not string prev) continue;
            if (!byId.TryGetValue(prev, out var old) || !replaced.Add(prev) ||
                P(old).S("outcome") != "unknown" || P(old).S("decision") != P(row).S("decision"))
                throw new InvalidDataException("feedback:fork or bad revision");
        }
        var final = feedback.Where(e => !replaced.Contains(e.S("eid"))).ToArray();
        if (final.Length != 1) throw new InvalidDataException("feedback:ambiguous");
        var current = final[0];
        int seen = 1;
        while (Optional(current, "supersedes") is string id) { current = byId[id]; seen++; }
        if (seen != feedback.Length) throw new InvalidDataException("feedback:cycle");
        return final[0];
    }

    public static ReplayReport Build(IReadOnlyList<JsonElement> rows, long window)
    {
        IEnumerable<JsonElement> Events(string name) => rows.Where(e => e.S("event") == name);
        Dictionary<string, JsonElement> Index(string kind, string key)
        {
            var result = new Dictionary<string, JsonElement>();
            foreach (var e in Events(kind))
                if (!result.TryAdd(P(e).S(key), e)) throw new InvalidDataException(kind + ":duplicate " + key);
            return result;
        }
        var states = Index("Observation", "snapshot");
        var decisions = Index("Decision", "decision");
        var actions = Index("ActionSubmitted", "actionId");
        var byDecision = Index("ActionSubmitted", "decision");
        var feedback = Events("Feedback").ToLookup(e => P(e).S("actionId"));
        bool gap = Events("Gap").Any() || rows.GroupBy(e => e.S("stream"))
            .Any(stream => stream.OrderBy(e => N(e, "seq")).Zip(stream.OrderBy(e => N(e, "seq")).Skip(1))
                .Any(pair => N(pair.Second, "seq") != N(pair.First, "seq") + 1));
        int confirmed = 0, missing = 0, matches = 0, disagreements = 0, ai = 0;
        List<Transition> samples = [];
        foreach (var (id, d) in decisions)
        {
            if (Optional(d, "baseline") is string b && Optional(d, "suggestion") is string s)
            {
                if (b == s) matches++; else disagreements++;
            }
            if (P(d).S("source") == "ai") ai++;
            if (!byDecision.TryGetValue(id, out var a)) { missing++; continue; }
            if (P(a).S("action") != P(d).S("selected")) throw new InvalidDataException("action:mismatch");
            var chain = feedback[P(a).S("actionId")].ToArray();
            if (chain.Length == 0) { missing++; continue; }
            var f = Resolve(chain);
            if (P(f).S("decision") != id) throw new InvalidDataException("feedback:mismatch");
            if (P(f).S("outcome") != "confirmed")
            {
                if (P(f).S("outcome") == "unknown") missing++;
                continue;
            }
            confirmed++;
            if (gap || !states.TryGetValue(P(d).S("snapshot"), out var pre) ||
                Optional(f, "nextSnapshot") is not string next || !states.TryGetValue(next, out var post) ||
                !P(pre).GetProperty("valid").GetBoolean() || !P(post).GetProperty("valid").GetBoolean())
            { missing++; continue; }
            JsonElement[] route = [pre, d, a, post, f];
            if (route.Any(e => e.S("clock") != pre.S("clock") || N(e, "hz") != N(pre, "hz")) ||
                route.Zip(route.Skip(1)).Any(pair => N(pair.First, "mono") > N(pair.Second, "mono")) ||
                (N(post, "mono") - N(a, "mono")) * 1000d / N(a, "hz") > window ||
                P(pre).S("snapshot") == next)
            { missing++; continue; }
            samples.Add(new(id, P(a).S("action"), P(pre).S("snapshot"), next, N(P(f), "costMs"),
                route.Select(e => e.S("eid")).ToArray()));
        }
        var ends = Events("EpisodeEnd").ToArray();
        if (ends.Length > 1) throw new InvalidDataException("episode:multiple endings");
        missing += actions.Values.Count(a => !decisions.ContainsKey(P(a).S("decision"))) + feedback.Count(g => !actions.ContainsKey(g.Key));
        var complete = ends.Length == 1 && P(ends[0]).S("result") != "truncated" &&
            Events("EpisodeStart").Count() == 1 && missing == 0 && !gap;
        var valid = samples.Select(s => s.Decision).ToHashSet();
        var rewards = new Dictionary<string, AttributedReward>();
        int unresolved = 0;
        foreach (var e in Events("Reward"))
        {
            var payload = P(e);
            var scope = payload.S("scope");
            var refs = payload.GetProperty("refs").EnumerateArray().Select(r => r.GetString()!).Order(StringComparer.Ordinal).ToArray();
            if ((scope == "episode" && !complete) || gap || refs.Any(id => !actions.TryGetValue(id, out var action) || !valid.Contains(P(action).S("decision"))))
            { unresolved++; continue; }
            var related = refs.Select(a => P(actions[a]).S("decision")).ToArray();
            var reward = new AttributedReward(e.S("eid"), scope, payload.S("metric"), payload.GetProperty("value").GetDouble(), payload.S("unit"), refs, related);
            if (!double.IsFinite(reward.Value) || scope == "action" && refs.Length != 1) throw new InvalidDataException("reward:invalid");
            // A terminal metric belongs to the entire episode, not to each referenced action.
            var key = JsonSerializer.Serialize(new { scope, reward.Metric, window = scope == "episode" ? null : refs });
            if (rewards.TryGetValue(key, out var prior))
            {
                if (prior.Value != reward.Value || prior.Unit != reward.Unit || !prior.ActionIds.SequenceEqual(refs))
                    throw new InvalidDataException("reward:conflict");
                continue;
            }
            rewards.Add(key, reward);
        }
        return new(decisions.Count, matches, disagreements, ai, actions.Count, confirmed, samples.Count,
            complete ? 1 : 0, missing, samples.Sum(t => t.CostMs), samples.ToArray(), rewards.Values.ToArray(), unresolved);
    }
}
