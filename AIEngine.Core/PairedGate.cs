namespace AIEngine.Core;

public sealed record GatePlan(int MinGroups, int MaxSteps, double MinGain, double MaxLoss, double MinCoverage, int Seed, long Expires);
public sealed record OutcomePair(string Root, string Trial, int BaselineCost, int CandidateCost, bool BaselineCompleted,
    bool CandidateCompleted, bool UsedCandidate, bool Violation);
public sealed record GateResult(string Verdict, string Reason, int Groups, double Coverage, double? Mean, double? Lower, double? Upper);
public static class PairedGate
{
    public static GateResult Assess(GatePlan plan, OutcomePair[] pairs, long now)
    {
        if (plan.MinGroups < 2 || plan.MaxSteps < 1 || plan.MaxSteps == int.MaxValue || !double.IsFinite(plan.MinGain) ||
           plan.MinGain < 0 || !double.IsFinite(plan.MaxLoss) || plan.MaxLoss < 0 ||
           !double.IsFinite(plan.MinCoverage) || plan.MinCoverage <= 0 || plan.MinCoverage > 1)
            throw new ArgumentException("Invalid predeclared thresholds");
        var groups = pairs.GroupBy(p => p.Root).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
        double coverage = pairs.Length == 0 ? 0 : (double)pairs.Count(p => p.UsedCandidate) / pairs.Length;
        GateResult Stop(string verdict, string reason) => new(verdict, reason, groups.Length, coverage, null, null, null);
        if (plan.Expires <= now) return Stop("stale", "Expired evidence");
        bool Invalid(int cost, bool done) => done ? cost <= 0 || cost > plan.MaxSteps : cost != plan.MaxSteps + 1;
        if (pairs.Any(p => string.IsNullOrWhiteSpace(p.Root) || string.IsNullOrWhiteSpace(p.Trial) ||
            Invalid(p.CandidateCost, p.CandidateCompleted) || Invalid(p.BaselineCost, p.BaselineCompleted)) ||
           pairs.DistinctBy(p => (p.Root, p.Trial)).Count() != pairs.Length)
            return Stop("fail", "Invalid pairing or step budget");
        if (pairs.Any(p => p.Violation)) return Stop("fail", "Constraint violation");
        if (groups.Length < plan.MinGroups || coverage < plan.MinCoverage) return Stop("insufficient", "Coverage or independent roots");
        var gains = groups.Select(g => g.Average(p => (double)p.BaselineCost - p.CandidateCost)).ToArray();
        var random = new Random(plan.Seed);
        var bootstrap = Enumerable.Range(0, 2000).Select(_ => gains.Average(x => gains[random.Next(gains.Length)])).Order().ToArray();
        string? failure = pairs.Count(p => p.CandidateCompleted) < pairs.Count(p => p.BaselineCompleted) ? "More failed tasks" :
            gains.Min() < -plan.MaxLoss ? "Loss budget exceeded" : bootstrap[49] <= plan.MinGain ? "Lower bound below target" : null;
        return new(failure == null ? "pass" : "fail", failure ?? "Paired criteria met", groups.Length, coverage, gains.Average(), bootstrap[49], bootstrap[1949]);
    }
}
