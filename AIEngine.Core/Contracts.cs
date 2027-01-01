using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace AIEngine.Core;

// Wire JSON uses camelCase and string enums. Validate first, then construct these records.
public enum Level { Off, Collect, Shadow, Trial, Lead, Control }
public enum Result { Confirmed, Failed, Unknown, Cancelled }
public enum Choice { Mechanical, Ai, Human }
public enum Verdict { Insufficient, Fail, Pass, Stale }
public enum Reject { None, Disabled, Timeout, Stale, Uncovered, Illegal, Busy, Fault }
public sealed record Binding(string Project, string Instance, string Session, string Episode,
    string Scenario, string Manifest, string Profile, string Policy, long Epoch);
public sealed record Snapshot(string Id, long Tick, long Hz, string Clock, string DataJson, bool Valid);
public sealed record Candidate(string Id, string Kind, string ParametersJson,
    ImmutableArray<string> Resources, bool Interruptible);
public sealed record Request(string Id, Binding Scope, Snapshot State,
    ImmutableArray<Candidate> Candidates, long DeadlineTick);
public sealed record Advice(string RequestId, Binding Scope, string SnapshotId,
    string? Id, Reject Reason, double? Score, double? Uncertainty);
public sealed record Decision(Request Request, string? Baseline, Advice? Advice, string Selected,
    Level Level, Choice Source, double? Probability, string Reason);
public sealed record Feedback(string ActionId, string DecisionId, Result Outcome,
    string? NextSnapshotId, long CostMs, string? Supersedes);
public sealed record Objective(string Id, string Metric, bool Maximize, double MinGain,
    double MaxLoss, int MinGroups, int MaxSteps);
public sealed record TaskSpec(string Id, string Project, string Dataset, string Manifest,
    string Scenario, Objective Objective, string Algorithm, int Seed);
public sealed record Artifact(string Id, string Location, string Digest, string Manifest);
public sealed record Report(string Id, string Dataset, string Candidate, long BaselineRevision,
    Verdict Verdict, string MetricsJson);
public interface IAdvisor
{
    ValueTask<Advice> DecideAsync(Request request, CancellationToken stop);
}
public interface ITeacher
{
    string? Suggest(Request request);
}
public interface IEventSink
{
    bool TryAppend(string validatedEnvelopeJson);
}
public interface ITrainer
{
    Task<Artifact> FitAsync(TaskSpec spec, CancellationToken stop);
}
public interface IEvaluator
{
    Task<Report> CompareAsync(TaskSpec spec, Artifact candidate, long revision, CancellationToken stop);
}
public static class Guard
{
    public static Reject Check(Request r, Advice a, Binding live, long now)
    {
        if (live != r.Scope || r.Scope != a.Scope || a.RequestId != r.Id ||
            a.SnapshotId != r.State.Id || !r.State.Valid) return Reject.Stale;
        if (now >= r.DeadlineTick) return Reject.Timeout;
        if (!Enum.IsDefined(a.Reason)) return Reject.Fault;
        if (a.Reason != Reject.None) return a.Reason;
        if (string.IsNullOrWhiteSpace(a.Id) || r.Candidates.IsDefaultOrEmpty) return Reject.Illegal;
        int matches = 0;
        foreach (var c in r.Candidates) if (c.Id == a.Id) matches++;
        return matches == 1 ? Reject.None : Reject.Illegal;
    }
}
