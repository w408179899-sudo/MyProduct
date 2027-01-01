using System.Diagnostics;
using System.Text.Json;

namespace AIEngine.Core;

public sealed record AdvisoryResult(Advice? Advice, Reject Reason);
public sealed record Diagnostic(string RequestId, long Epoch, Reject Reason, string? Suggestion, bool Shadow, int ConsecutiveFailures = 0, long CompletedAt = 0);

// One slot per host instance. A timeout never releases capacity until the underlying call actually returns.
public sealed class AdvisorSlot
{
    int occupied;
    int failures;
    long reopen, failureEpoch;
    Diagnostic? last;
    public Diagnostic? Last => Volatile.Read(ref last);
    public bool Busy => Volatile.Read(ref occupied) != 0;
    public static bool Valid(Request request)
    {
        var b = request.Scope;
        var s = request.State;
        if (!s.Valid || s.Hz <= 0 || s.Tick < 0 || request.DeadlineTick <= s.Tick || request.Candidates.IsDefaultOrEmpty ||
           b.Epoch < 1 || new[]{b.Project,b.Instance,b.Session,b.Episode,b.Manifest,b.Policy,b.Profile,b.Scenario,
           request.Id,s.Id,s.Clock,s.DataJson}.Any(string.IsNullOrWhiteSpace)) return false;
        static bool Finite(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Number => e.TryGetDouble(out double n) && double.IsFinite(n),
            JsonValueKind.Array => e.EnumerateArray().All(Finite),
            JsonValueKind.Object => e.EnumerateObject().All(p => Finite(p.Value)),
            _ => true
        };
        static bool Data(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > Wire.MaxBytes) return false;
            var root = Wire.Parse(text);
            return root.ValueKind == JsonValueKind.Object && Finite(root);
        }
        try
        {
            var ids = new HashSet<string>();
            return Data(s.DataJson) && request.Candidates.All(c => c != null && !string.IsNullOrWhiteSpace(c.Id) && ids.Add(c.Id) &&
                !string.IsNullOrWhiteSpace(c.Kind) && Data(c.ParametersJson) && !c.Resources.IsDefault &&
                !c.Resources.Any(string.IsNullOrWhiteSpace) && c.Resources.Distinct().Count() == c.Resources.Length);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return false; }
    }

    public Task<AdvisoryResult> Ask(IAdvisor advisor, Request r, Func<long> now, TimeSpan limit, bool shadow, CancellationToken stop)
    {
        Task<AdvisoryResult> Refuse(Reject reason) => Task.FromResult(new AdvisoryResult(null, reason));
        if (stop.IsCancellationRequested) return Refuse(Reject.Disabled);
        if (!Valid(r)) return Refuse(Reject.Illegal);
        var tick = now();
        if (tick < r.State.Tick) return Refuse(Reject.Stale);
        if (limit <= TimeSpan.Zero || tick >= r.DeadlineTick) return Refuse(Reject.Timeout);
        if (r.Scope.Epoch == Interlocked.Read(ref failureEpoch) && Stopwatch.GetTimestamp() < Interlocked.Read(ref reopen)) return Refuse(Reject.Disabled);
        if (Interlocked.CompareExchange(ref occupied, 1, 0) != 0) return Refuse(Reject.Busy);
        double ms = Math.Min(60000, Math.Min(limit.TotalMilliseconds, (r.DeadlineTick - tick) * 1000d / r.State.Hz));
        var call = Observe(advisor, r, now, TimeSpan.FromMilliseconds(ms), shadow, stop);
        return shadow ? Refuse(Reject.Disabled) : call;
    }

    async Task<AdvisoryResult> Observe(IAdvisor advisor, Request r, Func<long> now, TimeSpan limit, bool shadow, CancellationToken stop)
    {
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        var submitted = Stopwatch.GetTimestamp();
        var pending = Task.Run(async () => { token.ThrowIfCancellationRequested(); return await advisor.DecideAsync(r, token).ConfigureAwait(false); });
        Advice? advice = null;
        Reject reason;
        try
        {
            advice = await pending.WaitAsync(limit, stop).ConfigureAwait(false);
            var tick = now();
            reason = stop.IsCancellationRequested ? Reject.Disabled :
                Stopwatch.GetElapsedTime(submitted) >= limit ? Reject.Timeout :
                tick < r.State.Tick ? Reject.Stale : Guard.Check(r, advice, r.Scope, tick);
            if (advice.Score is double score && !double.IsFinite(score) || advice.Uncertainty is double u && !double.IsFinite(u)) reason = Reject.Illegal;
        }
        catch (TimeoutException) { reason = Reject.Timeout; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { reason = Reject.Disabled; }
        catch (Exception) { reason = Reject.Fault; }
        if (Interlocked.Exchange(ref failureEpoch, r.Scope.Epoch) != r.Scope.Epoch)
        {
            Interlocked.Exchange(ref failures, 0);
            Interlocked.Exchange(ref reopen, 0);
        }
        if (reason is Reject.Timeout or Reject.Fault or Reject.Illegal or Reject.Stale)
        {
            if (Interlocked.Increment(ref failures) >= 3)
                Interlocked.Exchange(ref reopen, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5);
        }
        else Interlocked.Exchange(ref failures, 0);
        if (reason != Reject.None) advice = null;
        Volatile.Write(ref last, new Diagnostic(r.Id, r.Scope.Epoch, reason, advice?.Id, shadow, failures, Stopwatch.GetTimestamp()));
        if (pending.IsCompleted)
        {
            _ = pending.Exception;
            cancel.Dispose();
            Volatile.Write(ref occupied, 0);
        }
        else _ = Drain(pending, cancel);
        return new(advice, reason);
    }
    async Task Drain(Task<Advice> pending, CancellationTokenSource cancel)
    {
        try { await Task.WhenAll(pending, cancel.CancelAsync()).ConfigureAwait(false); }
        catch (Exception) { /* a late failure cannot supersede the terminal diagnostic */ }
        finally { cancel.Dispose(); Volatile.Write(ref occupied, 0); }
    }
}
