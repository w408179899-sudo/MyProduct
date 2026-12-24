using System.Collections.Immutable;

namespace DecisionPlanning;

// Single owner per persona. The host executes only a returned ticket, never a plan or a Wait.
public sealed class DecisionEngine
{
    private readonly ActivityCatalog _catalog;
    private readonly Action<DecisionEvent>? _log;
    private readonly Action<PlannerState>? _checkpoint;
    private readonly TimeProvider _clock;
    private sealed record HoldState(DecisionKind Kind, string Reason, List<Candidate>? Candidates,
        DateTimeOffset LoggedAt, Ticket? Ticket);
    private HoldState? _hold;
    private sealed record Rejection(string Reason, Ticket? Ticket, DateTimeOffset LoggedAt, int Count);
    private Rejection? _rejection;
    private int _suppressedPolls;
    private int _skippedReports;
    private string? _feedbackReason;
    private enum WriteKind { Feedback, CancelPaused, InvalidatePaused }
    private sealed record PendingWrite(PlannerState Next, Ticket Ticket, Outcome Outcome,
        int ElapsedMinutes, string? Reason, WriteKind Kind = WriteKind.Feedback);
    private readonly List<PendingWrite> _writes = [];
    private sealed record Opening(PlannerState Next, Situation Situation, List<Candidate> Candidates);
    private sealed record Dispatch(PlannerState Next, DecisionKind Kind, string? Withdrawal = null, bool ReservationSaved = false)
    {
        public Ticket Ticket => Next.Day!.Pending!.Ticket;
    }
    private Opening? _opening;
    private DateOnly? _deferredDay;
    private Dispatch? _unissued;
    public PlannerState State { get; private set; }
    public bool RequiresReconciliation { get; private set; }
    public bool HasPendingCheckpoint => _deferredDay != null || _opening != null || _unissued != null || _writes.Count != 0;
    public Exception? LastLogError { get; private set; }
    private Persona Profile => State.Profile;

    public DecisionEngine(ActivityCatalog catalog, Persona profile, Action<DecisionEvent>? log = null,
        Action<PlannerState>? checkpoint = null, TimeProvider? clock = null)
        : this(catalog, new PlannerState(profile), log, checkpoint, clock) { }

    public DecisionEngine(ActivityCatalog catalog, PlannerState saved, Action<DecisionEvent>? log = null,
        Action<PlannerState>? checkpoint = null, TimeProvider? clock = null)
    {
        _catalog = catalog;
        _log = log;
        _checkpoint = checkpoint;
        _clock = clock ?? TimeProvider.System;
        State = DecisionFiles.Validate(saved);
        if (State.Day?.Pending is { } pending)
        {
            if (catalog.Find(pending.Ticket.ActivityId) is null)
                throw new InvalidOperationException("Cannot detach an activity with outstanding work.");
            // A durable dispatch may predate a submission whose confirmation write was lost.
            if (pending.Status == Outcome.Running)
                RequireReconciliation(pending.Ticket, "restored_dispatch");
        }
    }

    public DayState OpenDay(DateOnly date, Situation situation)
    {
        ArgumentNullException.ThrowIfNull(situation);
        situation = situation.ValidateAndNormalize();
        if (date == default) throw Reject("invalid_day");
        if (date < _deferredDay || date < _opening?.Next.Day?.Date) throw Reject("day_change_blocked");
        if (State.Day is { } current)
        {
            if (current.Date == date) return current;
            if (date < current.Date || current.Pending is not null)
                throw Reject("day_change_blocked", current.Pending?.Ticket);
        }
        // The requested date also survives a failure while settling the previous
        // day's writes. A subsequent Next must not deliver yesterday's ticket.
        _deferredDay = date;
        if (_opening is { } opening) CompleteOpening(opening);
        if (_unissued != null) WithdrawDispatch("day_changed");
        FlushWrites();
        _deferredDay = null;
        if (State.Day is { } opened && opened.Date == date) return opened;
        var recent = State.Recent;
        if (State.Day is { } previous)
        {
            var summary = new DaySummary(previous.Date, previous.Usage.ToImmutableDictionary(x => x.Key, x => x.Value.Minutes));
            recent = recent.Add(summary);
        }
        recent = [.. recent.Where(s => date.DayNumber - s.Date.DayNumber <= 7)];
        var rng = Profile.Stream(date, "plan");
        var day = new DayState(date, rng.Next(Profile.MinDailyMinutes, Profile.MaxDailyMinutes + 1),
            rng.Next(-15, 16), rng.Next(65, 101), []);
        var previousDay = State.Day;
        if (previousDay is { Paused.Count: > 0 }) day = Rollover(previousDay, day, situation);
        var candidates = Score(day, situation, Priority.Normal, recent);
        var pool = candidates.Where(c => c.Weight > 0).ToList();
        var plan = ImmutableArray.CreateBuilder<PlanItem>();
        // Reserve a flexible part of the budget for unplanned work.
        int left = (int)Math.Ceiling(day.BudgetMinutes * (0.65 + Profile.PlanAdherence / 400d));
        while (pool.Count > 0)
        {
            var choice = Draw(pool, rng);
            pool.Remove(choice);
            var spec = _catalog.Find(choice.Id)!;
            var paused = day.Paused.GetValueOrDefault(spec.Id);
            int minimum = MinimumLeft(spec, paused);
            if (minimum > left)
            {
                if (plan.Count > 0) continue;
                left = minimum;
            }
            int length = paused is null ? Duration(spec, left, rng)
                : Math.Min(left, ResumeTarget(spec, paused) - paused.ElapsedMinutes);
            plan.Add(new(spec.Id, length));
            left -= length;
        }
        day = day with { Plan = plan.ToImmutable() };
        return CompleteOpening(new(State with { Day = day, Recent = recent }, situation, candidates));
    }

    private DayState CompleteOpening(Opening opening)
    {
        var previousDay = State.Day;
        var day = opening.Next.Day!;
        _opening = opening;
        Commit(opening.Next);
        _opening = null;
        if (previousDay is not null)
            foreach (var ticket in previousDay.Paused.Values.OrderBy(t => t.WorkId))
                Trace(day.Paused.ContainsKey(ticket.ActivityId) ? "rollover.resume" : "rollover.cancel",
                    Invalidation(ticket, opening.Situation, previousDay) ?? _catalog.Find(ticket.ActivityId)?.DayEnd.ToString() ?? "removed", ticket);
        Trace("day.open", "weighted_plan", candidates: opening.Candidates, plan: day.Plan);
        return day;
    }

    public Decision Next(Situation situation)
    {
        ArgumentNullException.ThrowIfNull(situation);
        situation = situation.ValidateAndNormalize();
        if (_deferredDay is { } target) OpenDay(target, situation);
        else if (_opening is { } opening) CompleteOpening(opening);
        var day = State.Day ?? throw new InvalidOperationException("Open a day first.");
        if (day.Pending is { } pending)
            return Hold(DecisionKind.Wait, RequiresReconciliation ? "await_reconciliation"
                : pending.Status == Outcome.Confirming ? "await_confirmation" : "await_feedback");

        if (_unissued != null && RetryDispatch(situation) is { } retried) return retried;
        // A paused cancellation may already be on disk even if the callback threw.
        FlushWrites();
        day = State.Day!;
        // Only safely yielded work can expire. Temporary vetoes and missing prerequisites
        // must not be mistaken for a withdrawn requirement.
        foreach (var yielded in day.Paused.Values.OrderBy(t => t.WorkId))
        {
            if (Invalidation(yielded, situation, day) is not { } reason) continue;
            CancelPaused(yielded, reason, invalidated: true);
        }
        day = State.Day!;
        var (priority, unknown, finishing) = ResolvePriority(day, situation);
        if (unknown is not null)
            return Hold(DecisionKind.Blocked, "unknown_requirement:" + unknown);
        if (day.RemainingMinutes == 0 && priority == Priority.Normal && !finishing)
            return Hold(DecisionKind.End, "budget_spent");

        var candidates = Score(day, situation, priority, State.Recent, finishing);
        var eligible = candidates.Where(c => c.Weight > 0).ToList();
        if (eligible.Count == 0)
            return priority == Priority.Normal && !finishing
                ? Hold(DecisionKind.Idle, "no_eligible_activity", candidates)
                : Hold(DecisionKind.Blocked, "required_unavailable", candidates);

        long sequence = checked(State.Sequence + 1);
        var rng = Profile.Stream(day.Date, "dispatch", sequence);
        var choice = Draw(eligible, rng);
        var spec = _catalog.Find(choice.Id)!;
        int available = priority == Priority.Normal && !finishing ? day.RemainingMinutes : spec.MaxMinutes;
        var usage = day.Usage;
        Ticket ticket;
        DecisionKind kind;
        if (day.Paused.TryGetValue(choice.Id, out var paused))
        {
            kind = day.LastYield == choice.Id ? DecisionKind.Continue : DecisionKind.Resume;
            ticket = paused with { DispatchId = sequence, TargetMinutes = Math.Min(ResumeTarget(spec, paused), paused.ElapsedMinutes + available) };
        }
        else
        {
            kind = DecisionKind.Start;
            int length = Duration(spec, available, rng);
            var progress = usage.GetValueOrDefault(choice.Id, new Progress());
            int planned = PlannedLeft(day, choice.Id);
            if (planned >= spec.MinMinutes) length = Math.Min(length, planned);
            ticket = new(Profile.Id, day.Date, sequence, sequence, choice.Id, 0, length);
            usage = usage.SetItem(choice.Id, progress with { Starts = progress.Starts + 1, Suppressed = false });
        }
        var next = State with
        {
            Sequence = sequence,
            RetryAfter = State.RetryAfter.Remove(spec.Id),
            Day = day with
            {
                Pending = new(ticket, Outcome.Running, ticket.ElapsedMinutes), Usage = usage,
                LastYield = null, Paused = day.Paused.Remove(choice.Id)
            }
        };
        return Deliver(new(next, kind), choice, candidates);
    }

    private (Priority Priority, string? Unknown, bool Finishing) ResolvePriority(DayState day, Situation situation)
    {
        var priority = Priority.Normal;
        string? unknown = null;
        foreach (var id in situation.Required.Order(StringComparer.Ordinal))
        {
            if (_catalog.Find(id) is not { Priority: > Priority.Normal } required)
                unknown ??= id;
            else if (required.Priority > priority) priority = required.Priority;
        }
        bool finishing = priority == Priority.Normal && day.Paused.Keys.Any(id =>
            _catalog.Find(id) is { DayEnd: DayEndPolicy.Finish, Priority: Priority.Normal });
        return (priority, priority == Priority.Safety ? null : unknown, finishing);
    }

    private Decision Deliver(Dispatch dispatch, Candidate choice, List<Candidate> candidates)
    {
        _unissued = dispatch;
        Commit(dispatch.Next);
        _unissued = null;
        _feedbackReason = null;
        Trace("decision." + dispatch.Kind, choice.Reason, dispatch.Ticket, candidates);
        return new(dispatch.Kind, choice.Reason, dispatch.Ticket);
    }

    private Decision? RetryDispatch(Situation situation)
    {
        var dispatch = _unissued!;
        var day = State.Day!;
        var (priority, unknown, finishing) = ResolvePriority(day, situation);
        string? reason = dispatch.Withdrawal ?? (unknown is null ? null : "unknown_requirement:" + unknown);
        if (reason == null && day.Paused.Values.Any(t => Invalidation(t, situation, day) != null))
            reason = "paused_activity_changed";
        if (reason == null)
        {
            // Use today's vetoes and requirements, but do not redraw an eligible ticket
            // merely because another candidate's retry delay has elapsed.
            var candidates = Score(day, situation, priority, State.Recent, finishing);
            var choice = candidates.Single(c => c.Id == dispatch.Ticket.ActivityId);
            if (choice.Weight > 0) return Deliver(dispatch, choice, candidates);
            reason = choice.Reason;
        }
        WithdrawDispatch(reason);
        return null;
    }

    private void WithdrawDispatch(string reason)
    {
        // Only this live instance knows the ticket was never returned. On restart a
        // persisted Running ticket still requires reconciliation with the executor.
        var dispatch = _unissued!;
        var ticket = dispatch.Ticket;
        long attempted = checked(State.Revision + 1);
        if (!dispatch.ReservationSaved)
        {
            if (dispatch.Withdrawal is null)
                _unissued = dispatch = dispatch with { Withdrawal = reason };
            Persist(dispatch.Next with { Revision = attempted }, ticket);
            _unissued = dispatch = dispatch with { ReservationSaved = true };
        }
        // Consume the reserved dispatch number but keep the original ledger, paused
        // work and cooldowns. A failed second write must retry this withdrawal exactly.
        var released = State with
        {
            Sequence = ticket.DispatchId,
            Revision = checked(attempted + 1),
            Day = State.Day! with { LastYield = null }
        };
        Persist(released, ticket);
        Publish(released);
        _unissued = null;
        Trace("dispatch.withdrawn", dispatch.Withdrawal!, ticket);
    }

    // Elapsed is cumulative for the work id, including earlier dispatches of a resumed activity.
    public void Report(Ticket ticket, Outcome outcome, int elapsedMinutes, string? reason = null)
    {
        if (State.Day?.Pending is not { } committed || committed.Ticket != ticket)
            throw Reject("unexpected_ticket", ticket);
        var spec = _catalog.Find(ticket.ActivityId)!;
        if (!Enum.IsDefined(outcome) || elapsedMinutes < committed.ElapsedMinutes
            || outcome == Outcome.Completed && elapsedMinutes == 0)
            throw Reject("invalid_progress", ticket);
        var latest = _writes.LastOrDefault();
        if (latest is { Kind: WriteKind.Feedback })
        {
            if (outcome == latest.Outcome && elapsedMinutes == latest.ElapsedMinutes)
            {
                FlushWrites();
                if (reason is not null && reason != _feedbackReason)
                {
                    if (outcome is Outcome.Running or Outcome.Confirming)
                        RecordReason(ticket, outcome, elapsedMinutes, reason);
                    else
                        Trace("result.reason_changed", reason, ticket, elapsed: elapsedMinutes);
                }
                return;
            }
            if (latest.Outcome is not (Outcome.Running or Outcome.Confirming)
                || elapsedMinutes < latest.ElapsedMinutes
                || latest.Outcome == Outcome.Confirming && outcome is not (Outcome.Confirming or Outcome.Completed or Outcome.Failed))
                throw Reject("conflicting_result", ticket);
        }

        // Stage new evidence before attempting any older write. In particular, losing
        // another confirmation write must never lose a completion received afterwards.
        var basis = latest?.Next ?? State;
        var day = basis.Day!;
        var active = day.Pending!;
        bool restored = RequiresReconciliation && latest?.Kind != WriteKind.Feedback;
        if ((restored || active.Status == Outcome.Confirming)
            && outcome is not (Outcome.Confirming or Outcome.Completed or Outcome.Failed))
            throw Reject(restored ? "reconciliation_required" : "confirmation_required", ticket);
        if (outcome == Outcome.Yielded && (!spec.CanPause || elapsedMinutes >= ticket.TargetMinutes || elapsedMinutes <= ticket.ElapsedMinutes))
            throw Reject("unsafe_yield", ticket);

        if (outcome == active.Status && elapsedMinutes == active.ElapsedMinutes)
        {
            FlushWrites();
            RecordReason(ticket, outcome, elapsedMinutes, reason);
            return;
        }

        int delta = elapsedMinutes - active.ElapsedMinutes;
        int spent = checked(day.SpentMinutes + delta);
        int completed = outcome == Outcome.Completed ? 1 : 0;
        bool unsuccessful = outcome is Outcome.Failed or Outcome.Cancelled;
        bool retry = unsuccessful && spec.Priority != Priority.Normal;
        var retryAfter = retry
            ? basis.RetryAfter.SetItem(spec.Id, _clock.GetUtcNow().AddSeconds(spec.RetryDelaySeconds))
            : basis.RetryAfter;
        var progress = day.Usage[spec.Id];
        var history = basis.Lifetime.GetValueOrDefault(spec.Id, new History());
        bool terminal = unsuccessful || completed != 0;
        progress = progress with
        {
            Minutes = progress.Minutes + delta, LastMinute = spent,
            ClosedMinutes = terminal ? progress.ClosedMinutes + elapsedMinutes : progress.ClosedMinutes,
            Completed = progress.Completed + completed,
            Unsuccessful = progress.Unsuccessful + (unsuccessful ? 1 : 0),
            Suppressed = unsuccessful && !retry,
            Boredom = Math.Min(100, day.Boredom(spec.Id) + delta * (2.2 - Profile.Patience * 0.017))
        };
        bool yield = outcome == Outcome.Yielded;
        day = day with
        {
            SpentMinutes = spent, Usage = day.Usage.SetItem(spec.Id, progress),
            Energy = Math.Clamp(day.Energy - (double)delta * spec.EnergyPerHour / 60, 0, 100),
            Pending = outcome is Outcome.Running or Outcome.Confirming ? new(ticket, outcome, elapsedMinutes) : null,
            Paused = yield ? day.Paused.SetItem(spec.Id, ticket with { ElapsedMinutes = elapsedMinutes }) : day.Paused,
            LastYield = yield ? spec.Id : null
        };
        var next = basis with
        {
            Day = day, RetryAfter = retryAfter, Lifetime = basis.Lifetime.SetItem(spec.Id,
                new(history.Minutes + delta, history.Completed + completed))
        };

        // Only the head can have reached storage. Coalesce unattempted progress
        // within each phase, keeping at most the head, Running, Confirming and a final result.
        var write = new PendingWrite(next, ticket, outcome, elapsedMinutes, reason);
        if (_writes.Count > 1 && latest?.Outcome == outcome && outcome is Outcome.Running or Outcome.Confirming)
            _writes[^1] = write;
        else
            _writes.Add(write);
        FlushWrites();
    }

    private void RecordReason(Ticket ticket, Outcome outcome, int elapsedMinutes, string? reason)
    {
        if (reason is null || reason == _feedbackReason)
        {
            _skippedReports++;
            return;
        }
        Trace("result." + outcome, reason, ticket, elapsed: elapsedMinutes, skipped: _skippedReports);
        _skippedReports = 0;
        _feedbackReason = reason;
    }

    private void FlushWrites(bool firstOnly = false)
    {
        while (_writes.Count > 0)
        {
            var write = _writes[0];
            try { Commit(write.Next, write.Ticket); }
            catch
            {
                if (write.Kind != WriteKind.Feedback)
                    Trace("paused.cancel_pending", write.Reason!, write.Ticket, elapsed: write.ElapsedMinutes);
                var latest = _writes[^1];
                if (latest.Kind == WriteKind.Feedback)
                {
                    RequireReconciliation(latest.Ticket, "result_write_failed");
                    Trace("result.unsaved", latest.Outcome.ToString(), latest.Ticket, elapsed: latest.ElapsedMinutes);
                }
                throw;
            }
            _writes.RemoveAt(0);
            RecordWrite(write);
            if (firstOnly) return;
        }
    }

    private void RecordWrite(PendingWrite write)
    {
        var (next, ticket, outcome, elapsedMinutes, reason, kind) = write;
        if (kind != WriteKind.Feedback)
        {
            Trace(kind == WriteKind.InvalidatePaused ? "paused.invalidated" : "result.Cancelled",
                reason!, ticket, elapsed: elapsedMinutes);
        }
        else
        {
            if (RequiresReconciliation && _writes.Count == 0)
            {
                RequiresReconciliation = false;
                Trace("recovery.recorded", outcome.ToString(), ticket, elapsed: elapsedMinutes);
            }
            _feedbackReason = reason;
            Trace("result." + outcome, reason ?? outcome.ToString(), ticket, elapsed: elapsedMinutes, skipped: _skippedReports);
            _skippedReports = 0;
        }
        if (outcome is Outcome.Failed or Outcome.Cancelled && next.RetryAfter.TryGetValue(ticket.ActivityId, out var until))
            Trace("retry.scheduled", until.ToString("O"), ticket);
    }

    private string? Invalidation(Ticket ticket, Situation situation, DayState day)
    {
        var spec = _catalog.Find(ticket.ActivityId);
        if (spec is null) return "removed";
        if (spec.DayEnd != DayEndPolicy.Finish) return null;
        if (!spec.Enabled) return "disabled";
        if (!spec.Repeatable && day.Usage[ticket.ActivityId].Completed > 0)
            return "repeat_limit_changed";
        return spec.Priority != Priority.Normal && !situation.Required.Contains(spec.Id) ? "not_required" : null;
    }

    private DayState Rollover(DayState previous, DayState day, Situation situation)
    {
        var now = _clock.GetUtcNow();
        foreach (var (id, ticket) in previous.Paused.OrderBy(x => x.Value.WorkId))
        {
            var spec = _catalog.Find(id);
            if (spec is null || spec.DayEnd == DayEndPolicy.Cancel || Invalidation(ticket, situation, previous) != null) continue;
            if (spec.DayEnd == DayEndPolicy.Finish) throw Reject("finish_before_rollover:" + id, ticket);

            // Retain work identity and cumulative elapsed time, but start today's ledger at zero.
            var candidate = day with
            {
                Paused = day.Paused.Add(id, ticket with { Date = day.Date }),
                Usage = day.Usage.Add(id, new Progress(Starts: 1, CarriedMinutes: ticket.ElapsedMinutes))
            };
            if (spec.DayEnd == DayEndPolicy.Reevaluate &&
                Exclusion(spec, candidate, situation, spec.Priority, now) is not null) continue;
            day = candidate;
        }
        return day;
    }

    // Explicitly retire a safely paused item, e.g. after lowering its maximum below elapsed time.
    public void CancelPaused(Ticket ticket, string reason) => CancelPaused(ticket, reason, invalidated: false);

    private void CancelPaused(Ticket ticket, string reason, bool invalidated)
    {
        if (_opening != null || _unissued != null) throw Reject("schedule_write_pending", ticket);
        var kind = invalidated ? WriteKind.InvalidatePaused : WriteKind.CancelPaused;
        if (_writes.Count != 0)
        {
            // Retry this exact cancellation without committing a different ticket's feedback.
            if (_writes[0].Kind == WriteKind.Feedback || _writes[0].Ticket != ticket)
                throw Reject("result_write_pending", ticket);
            if (_writes[0].Kind != kind)
                throw Reject("cancellation_kind_mismatch", ticket);
            FlushWrites(firstOnly: true);
            return;
        }
        if (State.Day is not { } day || day.Paused.GetValueOrDefault(ticket.ActivityId) != ticket)
            throw Reject("unexpected_paused_ticket", ticket);
        var id = ticket.ActivityId;
        var progress = day.Usage[id];
        var spec = _catalog.Find(id);
        bool retry = !invalidated && spec is { Priority: > Priority.Normal };
        var updated = progress with
        {
            Unsuccessful = progress.Unsuccessful + 1, Suppressed = !retry,
            ClosedMinutes = progress.ClosedMinutes + ticket.ElapsedMinutes
        };
        var retryAfter = retry
            ? State.RetryAfter.SetItem(id, _clock.GetUtcNow().AddSeconds(spec!.RetryDelaySeconds))
            : State.RetryAfter;
        var next = State with
        {
            RetryAfter = retryAfter,
            Day = day with
            {
                Paused = day.Paused.Remove(id), Usage = day.Usage.SetItem(id, updated),
                LastYield = day.LastYield == id ? null : day.LastYield
            }
        };
        _writes.Add(new(next, ticket, Outcome.Cancelled, ticket.ElapsedMinutes, reason, kind));
        FlushWrites();
    }

    private List<Candidate> Score(DayState day, Situation situation, Priority priority, ImmutableArray<DaySummary> history,
        bool finishing = false)
    {
        var result = new List<Candidate>(_catalog.Activities.Length);
        var now = _clock.GetUtcNow();
        foreach (var spec in _catalog.Activities)
        {
            string id = spec.Id;
            if (Exclusion(spec, day, situation, priority, now, finishing) is { } reason)
            {
                result.Add(new(id, 0, reason));
                continue;
            }
            if (priority != Priority.Normal)
            {
                result.Add(new(id, 1, priority.ToString()));
                continue;
            }

            double affinity = Profile.Affinity(spec);
            double boredom = day.Boredom(id);
            int recent = history.Count(d => d.Minutes.GetValueOrDefault(id) > 0);
            int completions = State.Lifetime.GetValueOrDefault(id)?.Completed ?? 0;
            var planned = PlannedLeft(day, id) > 0;
            var goal = spec.Provides.Any(g => situation.Goals.Contains(g) && !situation.Facts.Contains(g));
            bool resume = day.Paused.ContainsKey(id);

            // Every factor stays positive. A preference is soft; Enabled and Blocked are hard gates.
            double weight = Math.Pow(1 + affinity / 10, 2);
            weight *= 1 + day.Mood * spec.EnergyPerHour / 3000d;
            weight *= 1 - boredom / 110;
            weight *= 1 - (100 - day.Energy) * spec.EnergyPerHour / 11000d;
            weight *= 1 + (Profile.RepetitionTolerance - 50) * recent / 400d;
            weight *= completions == 0 ? 1 + Profile.Curiosity / 100d
                : 1 + Math.Min(1, completions / 30d) * (100 - Profile.Curiosity) / 100;
            if (planned) weight *= 1 + Profile.PlanAdherence / 15d;
            if (goal) weight *= 3;
            if (resume) weight *= 1 + Profile.Patience / 20d;
            result.Add(new(id, weight, goal ? "goal" : resume ? "paused" : planned ? "plan" : "interest",
                affinity, boredom, recent, planned, goal, resume));
        }
        return result;
    }

    private string? Exclusion(ActivitySpec spec, DayState day, Situation situation, Priority priority,
        DateTimeOffset now, bool finishing = false)
    {
        if (!spec.Enabled) return "disabled";
        if (spec.Priority != priority) return "priority";
        if (priority != Priority.Normal && !situation.Required.Contains(spec.Id)) return "not_required";
        if (situation.Blocked.TryGetValue(spec.Id, out var reason)) return "blocked:" + reason;
        foreach (var fact in spec.Requires.Order(StringComparer.Ordinal))
            if (!situation.Facts.Contains(fact)) return "requires:" + fact;
        var progress = day.Usage.GetValueOrDefault(spec.Id);
        if (State.RetryAfter.TryGetValue(spec.Id, out var until) && now < until) return "retry_delay";
        if (progress?.Suppressed == true && priority == Priority.Normal) return "failed_or_cancelled";
        if (!spec.Repeatable && progress?.Completed > 0) return "already_completed";
        var paused = day.Paused.GetValueOrDefault(spec.Id);
        if (finishing && (paused is null || spec.DayEnd != DayEndPolicy.Finish)) return "finish_first";
        if (paused is not null && paused.ElapsedMinutes >= spec.MaxMinutes) return "resume_limit_reached";
        return priority == Priority.Normal && !finishing && day.RemainingMinutes < MinimumLeft(spec, paused) ? "budget" : null;
    }

    private static int MinimumLeft(ActivitySpec spec, Ticket? paused) =>
        Math.Max(1, spec.MinMinutes - (paused?.ElapsedMinutes ?? 0));

    private static int ResumeTarget(ActivitySpec spec, Ticket paused) =>
        Math.Clamp(paused.TargetMinutes, spec.MinMinutes, spec.MaxMinutes);

    private static int PlannedLeft(DayState day, string id) =>
        (day.Plan.FirstOrDefault(p => p.Id == id)?.Minutes ?? 0) - (day.Usage.GetValueOrDefault(id)?.Minutes ?? 0);

    private int Duration(ActivitySpec spec, int left, Random rng)
    {
        double fraction = (Profile.Patience / 100d + rng.NextDouble()) / 2;
        return spec.MinMinutes + (int)Math.Round((Math.Min(left, spec.MaxMinutes) - spec.MinMinutes) * fraction);
    }

    private static Candidate Draw(List<Candidate> pool, Random rng)
    {
        double roll = rng.NextDouble() * pool.Sum(c => c.Weight);
        foreach (var item in pool)
            if ((roll -= item.Weight) < 0) return item;
        return pool[^1];
    }

    private Decision Hold(DecisionKind kind, string reason, List<Candidate>? candidates = null)
    {
        if (_log is null) return new(kind, reason);
        var now = _clock.GetUtcNow();
        var ticket = State.Day?.Pending?.Ticket;
        var last = _hold;
        bool same = last != null && last.Kind == kind && last.Reason == reason && last.Ticket == ticket
            && (last.Candidates ?? []).SequenceEqual(candidates ?? []);
        if (same && last != null && now >= last.LoggedAt && now - last.LoggedAt < TimeSpan.FromMinutes(1))
        {
            _suppressedPolls++;
            return new(kind, reason);
        }
        if (!same && last != null && _suppressedPolls > 0)
            Trace("decision.hold_summary", last.Reason, last.Ticket, last.Candidates, suppressed: _suppressedPolls);
        Trace("decision." + kind, reason, ticket, candidates, suppressed: same ? _suppressedPolls : 0);
        _hold = new(kind, reason, candidates, now, ticket);
        _suppressedPolls = 0;
        return new(kind, reason);
    }

    private void RequireReconciliation(Ticket ticket, string reason)
    {
        if (RequiresReconciliation) return;
        RequiresReconciliation = true;
        Trace("recovery.required", reason, ticket);
    }

    private void Commit(PlannerState next, Ticket? attemptedTicket = null)
    {
        next = next with { Revision = checked(State.Revision + 1) };
        Persist(next, attemptedTicket);
        Publish(next);
    }

    private void Persist(PlannerState next, Ticket? attemptedTicket)
    {
        // The durable copy must own the dispatch before Next hands it to an executor.
        try { _checkpoint?.Invoke(next); }
        catch (Exception error)
        {
            Trace("checkpoint.failed", error.GetType().Name, attemptedTicket ?? next.Day?.Pending?.Ticket ?? State.Day?.Pending?.Ticket);
            if (_opening != null) Trace("day.open_pending", _opening.Next.Day!.Date.ToString("yyyy-MM-dd"));
            if (_unissued is { } dispatch)
                Trace("dispatch.pending", dispatch.Withdrawal is null ? "not_delivered" : "withdrawal_pending", dispatch.Ticket);
            throw;
        }
    }

    private void Publish(PlannerState next)
    {
        var previous = State;
        bool dayChanged = previous.Day?.Date != next.Day?.Date;
        bool ticketChanged = previous.Day?.Pending?.Ticket != next.Day?.Pending?.Ticket;
        if (dayChanged || ticketChanged || previous.Day?.Paused != next.Day?.Paused)
            FlushRejections();
        // An intermediate phase can reach disk while the final result is still blocked.
        bool phaseChanged = _writes.Count <= 1 && previous.Day?.Pending?.Status != next.Day?.Pending?.Status;
        bool reconciliationSaved = RequiresReconciliation && _writes is [{ Kind: WriteKind.Feedback }];
        if (_hold is { } last && (dayChanged || ticketChanged || phaseChanged || reconciliationSaved))
        {
            // Closing the day does not imply that the blocker was resolved.
            if (dayChanged || last.Kind == DecisionKind.End)
            {
                if (_suppressedPolls > 0)
                    Trace("decision.hold_summary", last.Reason, last.Ticket, last.Candidates, suppressed: _suppressedPolls);
            }
            else
                Trace("decision.recovered", last.Reason, last.Ticket, last.Candidates, suppressed: _suppressedPolls);
            _hold = null;
            _suppressedPolls = 0;
        }
        State = next;
    }

    private InvalidOperationException Reject(string reason, Ticket? ticket = null)
    {
        if (_log is null) return new InvalidOperationException(reason);
        var now = _clock.GetUtcNow();
        int count = 0;
        if (_rejection is { } last && last.Reason == reason && last.Ticket == ticket)
        {
            if (now >= last.LoggedAt && now - last.LoggedAt < TimeSpan.FromMinutes(1))
            {
                _rejection = last with { Count = last.Count + 1 };
                return new InvalidOperationException(reason);
            }
            count = last.Count;
        }
        else FlushRejections();
        Trace("decision.reject", reason, ticket, suppressed: count);
        _rejection = new(reason, ticket, now, 0);
        return new InvalidOperationException(reason);
    }

    private void FlushRejections()
    {
        if (_rejection is { Count: > 0 } last)
            Trace("decision.reject_summary", last.Reason, last.Ticket, suppressed: last.Count);
        _rejection = null;
    }

    private void Trace(string name, string reason, Ticket? ticket = null, List<Candidate>? candidates = null,
        ImmutableArray<PlanItem>? plan = null, int? elapsed = null, int suppressed = 0, int skipped = 0)
    {
        if (_log is null) return;
        var day = State.Day;
        // An unavailable diagnostic sink must not strand a ticket before it reaches the host.
        try
        {
            _log(new(Profile.Id, day?.Date, State.Sequence, name, reason, day?.SpentMinutes, day?.BudgetMinutes,
                day?.Energy, day?.Mood, ticket, elapsed, candidates, plan, suppressed, skipped, State.Revision));
        }
        catch (Exception error) { LastLogError = error; }
    }
}
