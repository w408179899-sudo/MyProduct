namespace AIEngine.Core;

// The caller retains its mechanical submissions. This adapter has no executor
// and deliberately exposes only aggregate statistics, never an action.
public sealed record RecordedDecision(Request Request, string Mechanical, string Submitted);
public sealed record ShadowSummary(int Rows, int Invalid, int DifferentFromMechanical,
    int Answered, int Disagreements, int Rejected, int Faults, int Timeouts);

public static class ShadowAdapter
{
    public static async Task<ShadowSummary> CompareAsync(IEnumerable<RecordedDecision> rows,
        IAdvisor? plugin, TimeSpan budget, CancellationToken stop = default)
    {
        if (budget <= TimeSpan.Zero || budget > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(budget));
        int total = 0, invalid = 0, changed = 0, answered = 0, diff = 0, rejected = 0, faults = 0, timeouts = 0;
        foreach (var row in rows)
        {
            stop.ThrowIfCancellationRequested();
            total++;
            var r = row.Request;
            if (!r.State.Valid || r.State.Tick >= r.DeadlineTick || r.Candidates.IsDefaultOrEmpty ||
                r.Candidates.Select(x => x.Id).Distinct().Count() != r.Candidates.Length ||
                !r.Candidates.Any(x => x.Id == row.Mechanical) || !r.Candidates.Any(x => x.Id == row.Submitted))
            { invalid++; continue; }
            if (row.Submitted != row.Mechanical) changed++;
            if (plugin == null) { rejected++; continue; }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var policy = plugin;
            var token = cancel.Token;
            var pending = Task.Run(async () => await policy.DecideAsync(r, token), token);
            try
            {
                var advice = await pending.WaitAsync(budget, stop).ConfigureAwait(false);
                if (Guard.Check(r, advice, r.Scope, r.State.Tick) != Reject.None) { rejected++; continue; }
                answered++;
                if (advice.Id != row.Mechanical) diff++;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (TimeoutException)
            {
                timeouts++;
                _ = cancel.CancelAsync();
                _ = pending.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                plugin = null; // do not accumulate stuck calls
            }
            catch (Exception) { faults++; plugin = null; }
        }
        return new(total, invalid, changed, answered, diff, rejected, faults, timeouts);
    }
}
