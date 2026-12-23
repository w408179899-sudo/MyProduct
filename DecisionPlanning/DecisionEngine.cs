using System.Collections.Immutable;

namespace DecisionPlanning;

// Single owner per persona. The host executes only a returned ticket, never a plan or a Wait.
public sealed class DecisionEngine
{
    private readonly ActivityCatalog _catalog;
    private readonly Action<DecisionEvent>? _log;
    private readonly Action<PlannerState>? _checkpoint;
    private string? _lastWait;
    public PlannerState State { get; private set; }
    public Exception? LastLogError { get; private set; }
    private Persona Profile => State.Profile;

    public DecisionEngine(ActivityCatalog catalog, Persona profile, Action<DecisionEvent>? log = null,
        Action<PlannerState>? checkpoint = null)
        : this(catalog, new PlannerState(profile), log, checkpoint) { }

    public DecisionEngine(ActivityCatalog catalog, PlannerState saved, Action<DecisionEvent>? log = null,
        Action<PlannerState>? checkpoint = null)
    {
        _catalog = catalog;
        _log = log;
        _checkpoint = checkpoint;
        saved.Profile.Validate();
        State = saved;
        if (saved.Day?.Pending is { } pending && catalog.Find(pending.Ticket.ActivityId) is null)
            throw new InvalidOperationException("Cannot detach an activity with outstanding work.");
    }

    public DayState OpenDay(DateOnly date, Situation situation)
    {
        var recent = State.Recent;
        if (State.Day is { } previous)
        {
            if (previous.Date == date) return previous;
            if (date < previous.Date || previous.Pending is not null)
                throw Reject("day_change_blocked");
            var summary = new DaySummary(previous.Date, previous.Usage.ToImmutableDictionary(x => x.Key, x => x.Value.Minutes));
            recent = recent.Add(summary);
        }
        recent = [.. recent.Where(s => date.DayNumber - s.Date.DayNumber <= 7)];
        var rng = Profile.Stream(date, "plan");
        var day = new DayState(date, rng.Next(Profile.MinDailyMinutes, Profile.MaxDailyMinutes + 1),
            rng.Next(-15, 16), rng.Next(65, 101), []);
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
            if (spec.MinMinutes > left)
            {
                if (plan.Count > 0) continue;
                left = spec.MinMinutes;
            }
            int length = Duration(spec, left, rng);
            plan.Add(new(spec.Id, length));
            left -= length;
        }
        day = day with { Plan = plan.ToImmutable() };
        Commit(State with { Day = day, Recent = recent });
        Trace("day.open", "weighted_plan", candidates: candidates, plan: day.Plan);
        return day;
    }

    public Decision Next(Situation situation)
    {
        var day = State.Day ?? throw new InvalidOperationException("Open a day first.");
        if (day.Pending is { } pending)
            return Hold(DecisionKind.Wait, pending.Status == Outcome.Confirming ? "await_confirmation" : "await_feedback");

        var priority = Priority.Normal;
        foreach (var id in situation.Required)
        {
            if (_catalog.Find(id) is not { Priority: > Priority.Normal } required)
                return Hold(DecisionKind.Blocked, "unknown_requirement:" + id);
            if (required.Priority > priority) priority = required.Priority;
        }
        if (day.RemainingMinutes == 0 && priority == Priority.Normal)
            return Hold(DecisionKind.End, "budget_spent");

        var candidates = Score(day, situation, priority, State.Recent);
        var eligible = candidates.Where(c => c.Weight > 0).ToList();
        if (eligible.Count == 0)
            return priority == Priority.Normal
                ? Hold(DecisionKind.Idle, "no_eligible_activity", candidates)
                : Hold(DecisionKind.Blocked, "required_unavailable", candidates);

        long sequence = checked(State.Sequence + 1);
        var rng = Profile.Stream(day.Date, "dispatch", sequence);
        var choice = Draw(eligible, rng);
        var spec = _catalog.Find(choice.Id)!;
        int available = priority == Priority.Normal ? day.RemainingMinutes : spec.MaxMinutes;
        var usage = day.Usage;
        Ticket ticket;
        DecisionKind kind;
        if (day.Paused.TryGetValue(choice.Id, out var paused))
        {
            kind = day.LastYield == choice.Id ? DecisionKind.Continue : DecisionKind.Resume;
            ticket = paused with { DispatchId = sequence, TargetMinutes = Math.Min(paused.TargetMinutes, paused.ElapsedMinutes + available) };
        }
        else
        {
            kind = DecisionKind.Start;
            int length = Duration(spec, available, rng);
            var progress = usage.GetValueOrDefault(choice.Id, new Progress());
            int planned = PlannedLeft(day, choice.Id);
            if (planned >= spec.MinMinutes) length = Math.Min(length, planned);
            ticket = new(Profile.Id, day.Date, sequence, sequence, choice.Id, 0, length);
            usage = usage.SetItem(choice.Id, progress with { Starts = progress.Starts + 1 });
        }
        Commit(State with
        {
            Sequence = sequence,
            Day = day with
            {
                Pending = new(ticket, Outcome.Running, ticket.ElapsedMinutes), Usage = usage,
                LastYield = null, Paused = day.Paused.Remove(choice.Id)
            }
        });
        Trace("decision." + kind, choice.Reason, ticket, candidates);
        return new(kind, choice.Reason, ticket);
    }

    // Elapsed is cumulative for the work id, including earlier dispatches of a resumed activity.
    public void Report(Ticket ticket, Outcome outcome, int elapsedMinutes, string? reason = null)
    {
        if (State.Day is not { Pending: { } active } day || active.Ticket != ticket)
            throw Reject("unexpected_ticket");
        var spec = _catalog.Find(ticket.ActivityId)!;
        if (!Enum.IsDefined(outcome) || elapsedMinutes < active.ElapsedMinutes || elapsedMinutes > 1440
            || outcome == Outcome.Completed && elapsedMinutes == 0)
            throw Reject("invalid_progress");
        if (active.Status == Outcome.Confirming && outcome is not (Outcome.Confirming or Outcome.Completed or Outcome.Failed))
            throw Reject("confirmation_required");
        if (outcome == Outcome.Yielded && (!spec.CanPause || elapsedMinutes >= ticket.TargetMinutes || elapsedMinutes <= ticket.ElapsedMinutes))
            throw Reject("unsafe_yield");

        int delta = elapsedMinutes - active.ElapsedMinutes;
        int spent = checked(day.SpentMinutes + delta);
        int completed = outcome == Outcome.Completed ? 1 : 0;
        var progress = day.Usage[spec.Id];
        var history = State.Lifetime.GetValueOrDefault(spec.Id, new History());
        progress = progress with
        {
            Minutes = progress.Minutes + delta, LastMinute = spent,
            Completed = progress.Completed + completed,
            Suppressed = outcome is Outcome.Failed or Outcome.Cancelled,
            Boredom = Math.Min(100, day.Boredom(spec.Id) + delta * (2.2 - Profile.Patience * 0.017))
        };
        bool yield = outcome == Outcome.Yielded;
        day = day with
        {
            SpentMinutes = spent, Usage = day.Usage.SetItem(spec.Id, progress),
            Energy = Math.Clamp(day.Energy - delta * spec.EnergyPerHour / 60d, 0, 100),
            Pending = outcome is Outcome.Running or Outcome.Confirming ? new(ticket, outcome, elapsedMinutes) : null,
            Paused = yield ? day.Paused.SetItem(spec.Id, ticket with { ElapsedMinutes = elapsedMinutes }) : day.Paused,
            LastYield = yield ? spec.Id : null
        };
        Commit(State with
        {
            Day = day, Lifetime = State.Lifetime.SetItem(spec.Id,
                new(history.Minutes + delta, history.Completed + completed))
        });
        Trace("result." + outcome, reason ?? outcome.ToString(), ticket, elapsed: elapsedMinutes);
    }

    private List<Candidate> Score(DayState day, Situation situation, Priority priority, ImmutableArray<DaySummary> history)
    {
        var result = new List<Candidate>(_catalog.Activities.Length);
        foreach (var spec in _catalog.Activities)
        {
            string id = spec.Id;
            if (Exclusion(spec, day, situation, priority) is { } reason)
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

    private static string? Exclusion(ActivitySpec spec, DayState day, Situation situation, Priority priority)
    {
        if (!spec.Enabled) return "disabled";
        if (spec.Priority != priority) return "priority";
        if (priority != Priority.Normal && !situation.Required.Contains(spec.Id)) return "not_required";
        if (situation.Blocked.TryGetValue(spec.Id, out var reason)) return "blocked:" + reason;
        foreach (var fact in spec.Requires.Order(StringComparer.Ordinal))
            if (!situation.Facts.Contains(fact)) return "requires:" + fact;
        var progress = day.Usage.GetValueOrDefault(spec.Id);
        if (progress?.Suppressed == true) return "failed_or_cancelled";
        if (!spec.Repeatable && progress?.Completed > 0) return "already_completed";
        int needed = day.Paused.TryGetValue(spec.Id, out var paused)
            ? Math.Max(1, spec.MinMinutes - paused.ElapsedMinutes) : spec.MinMinutes;
        return priority == Priority.Normal && day.RemainingMinutes < needed ? "budget" : null;
    }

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
        if (kind != DecisionKind.Wait || _lastWait != reason)
            Trace("decision." + kind, reason, State.Day?.Pending?.Ticket, candidates);
        _lastWait = kind == DecisionKind.Wait ? reason : null;
        return new(kind, reason);
    }

    private void Commit(PlannerState next)
    {
        // The durable copy must own the dispatch before Next hands it to an executor.
        try { _checkpoint?.Invoke(next); }
        catch (Exception error)
        {
            Trace("checkpoint.failed", error.GetType().Name, next.Day?.Pending?.Ticket ?? State.Day?.Pending?.Ticket);
            throw;
        }
        State = next;
        _lastWait = null;
    }

    private InvalidOperationException Reject(string reason)
    {
        Trace("decision.reject", reason, State.Day?.Pending?.Ticket);
        return new InvalidOperationException(reason);
    }

    private void Trace(string name, string reason, Ticket? ticket = null, List<Candidate>? candidates = null,
        ImmutableArray<PlanItem>? plan = null, int? elapsed = null)
    {
        if (_log is null) return;
        var day = State.Day;
        // An unavailable diagnostic sink must not strand a ticket before it reaches the host.
        try
        {
            _log(new(Profile.Id, day?.Date, State.Sequence, name, reason, day?.SpentMinutes, day?.BudgetMinutes,
                day?.Energy, day?.Mood, ticket, elapsed, candidates, plan));
        }
        catch (Exception error) { LastLogError = error; }
    }
}
