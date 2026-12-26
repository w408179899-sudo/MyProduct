namespace Wow.Core.Hunting;

internal readonly record struct EvolutionEstimate(string Action, int Observations, int Compared, double? ExpectedMs,
    double? ExpectedLoss, double? Risk, bool Stable, bool Quarantined);

internal sealed record EvolutionChoice(
    string Stage, string Context, string Baseline, string[] Candidates,
    string Selected, string Suggested, string Reason, double Probability, bool Trial, int Revision,
    double? ExpectedMs, double? BaselineMs, int BaselineCount, int SuggestedCount, Guid BattleId)
{
    public double? ExpectedLoss { get; init; }
    public double? Risk { get; init; }
    public bool Holdout => Reason == "holdout";
    public bool Guided { get; init; }
    public int? SharedCredits { get; init; }
    public EvolutionEstimate[] Estimates { get; init; } = [];
}

// Each instance belongs to one character and is only touched by its combat loop.
internal sealed partial class CombatEvolution
{
    internal const string Version = "combat-policy-v1";
    private const int MaxContexts = 256, MaxActions = 8, Warmup = 8, MinPerArm = 8, TrialCost = 9;
    private const double TrialRate = .10, HoldoutRate = .20, MaxCostMs = 600_000;
    private readonly Dictionary<string, Cohort> _cohorts = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid, string), Ticket> _pending = new();
    private readonly Queue<(Guid, string)> _recent = new();
    private uint _randomState;

    public CombatEvolution() : this(Random.Shared.Next(1, int.MaxValue)) { }
    internal CombatEvolution(int seed) => _randomState = seed == 0 ? 1u : (uint)seed;
    internal int Revision { get; private set; }
    internal int Promotions { get; private set; }
    internal int Rollbacks { get; private set; }
    internal int Contexts => _cohorts.Count;
    internal long Samples { get; private set; }
    internal long Trials { get; private set; }
    internal long Adverse { get; private set; }
    internal int StableContexts => _cohorts.Values.Count(c => c.Active != 0);
    internal bool Frozen { get; set; }
    internal bool LoadFailed { get; private set; }

    // After 64 observations keep a decaying estimate with bounded effective sample size.
    // The count shown in the log is the number of distinct accepted battles.
    private struct Estimate
    {
        public int Count;
        public double Mean, M2;
        public readonly double? Value => Count > 0 ? Mean : null;
        public readonly double Uncertainty(double noise)
        {
            var n = Math.Min(64, Count);
            return Math.Max(noise * noise, M2 / (n - 1)) / n;
        }

        public void Add(double value)
        {
            if (Count < int.MaxValue) Count++;
            var delta = value - Mean;
            Mean += delta / Math.Min(64, Count);
            if (Count > 64) M2 *= 63d / 64;
            M2 += delta * (value - Mean);
        }
    }

    private sealed class Arm
    {
        // Passive and shadow observations can improve estimates but cannot promote a policy.
        public Estimate Time, Loss;
        public Estimate TestTime, TestLoss;
        public int Risks, Slow, Failures;
        public bool Quarantined;
        public double? Risk => Risks == 0 && Time.Count == 0 ? null : Risks / ((double)Risks + Time.Count);
    }

    private sealed class Cohort(string key, int count)
    {
        public string Key { get; } = key;
        public string? Pool { get; } = DiscoveryPool(key);
        public Arm[] Arms { get; } = Enumerable.Range(0, count).Select(_ => new Arm()).ToArray();
        // Index 0 is always the configured action, including the live control group.
        public int Active, Previous, Epoch, Credits;
        public bool GuidedComparison;
        public long LastUse;
        public bool Protected => Active != 0 || Array.Exists(Arms, a => a.Quarantined);
    }

    private sealed record Ticket(EvolutionChoice Decision, Cohort Cohort, int Epoch, int Index, bool Compare)
    {
        public bool Settled;
    }

    private static bool Supported(string stage) =>
        stage is "pursuit" or "opening" or "melee" or "approach" or "target" or "wait" or "sequence" or "closer";

    private static bool Label(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && !HasControl(value);

    private static bool HasControl(string text)
    {
        foreach (var c in text) if (char.IsControl(c)) return true;
        return false;
    }

    // Context and availability are matched before assignment. A forced action carries no
    // evidence about alternatives. Ordering changes in the caller's list do not reset a fit.
    private static string Key(string stage, string context, string[] actions) =>
        stage + '\u001f' + context + '\u001f' + string.Join('\u001f', actions);

    // Cohorts retain their own costs, risks, control comparisons and promotion
    // thresholds. Only unused exploration credits can travel across contexts.
    // Derive the pool from the stored key so older saves need no conversion.
    private static string? DiscoveryPool(string key)
    {
        if (!key.StartsWith("sequence\u001f",StringComparison.Ordinal)) return null;
        var parts=key.Split('\u001f');
        if (parts.Length!=4 || !parts[1].EndsWith(".build-finish",StringComparison.Ordinal) &&
            (parts[2] is not ("1757" or "1752") || parts[3] is not ("6760" or "2098")))
            return null;
        int start=parts[1].IndexOf(".n",StringComparison.Ordinal);
        if (start<=0 || parts[1].Length<start+5 || parts[1].Substring(start,5) is not (".n1.p" or ".n2.p" or ".n3.p"))
            return null;
        return parts[1][..start]+"\u001f"+parts[2]+"\u001f"+parts[3];
    }

    private int AvailableCredits(string pool)
    {
        int total=0;
        foreach(var peer in _cohorts.Values)
        {
            if(peer.Pool!=pool) continue;
            // A hazardous trial cannot move to the next bucket on the same kit.
            if(peer.Arms[1].Quarantined) return 0;
            if(!peer.Arms[0].Quarantined && peer.Active==0) total+=peer.Credits;
        }
        return Math.Min(TrialCost,total);
    }

    internal bool ReadyToExplore(string scope, string builder, string finisher) =>
        AvailableCredits(scope+"\u001f"+builder+"\u001f"+finisher)==TrialCost;

    private Cohort? FindOrCreate(string key, int count)
    {
        if (_cohorts.TryGetValue(key, out var cohort)) return cohort;
        if (_cohorts.Count == MaxContexts)
        {
            Cohort? victim = null;
            foreach (var c in _cohorts.Values)
                if ((victim is null || c.LastUse < victim.LastUse) && !c.Protected)
                    victim = c;
            if (victim is null) return null;
            _cohorts.Remove(victim.Key);
        }
        var created = new Cohort(key, count) { LastUse = Samples };
        _cohorts.Add(key, created);
        return created;
    }

    // Reproducible randomized assignment across restarts. No game or character identifier is needed.
    private double Draw()
    {
        _randomState ^= _randomState << 13;
        _randomState ^= _randomState >> 17;
        _randomState ^= _randomState << 5;
        return _randomState / 4294967296d;
    }

    internal EvolutionChoice Choose(string stage, string context, string baseline, string[] candidates,
        bool adaptive, bool safe, double confidence = 1, Guid battleId = default, bool discover = false,
        bool reserve = false)
    {
        if (battleId == Guid.Empty) battleId = Guid.NewGuid();
        EvolutionChoice Keep(string reason) => new(stage, context, baseline, candidates, baseline,
            baseline, reason, 1, false, Revision, null, null, 0, 0, battleId);
        if (!Supported(stage) || !Label(context, 256) || !Label(baseline, 64)) return Keep("unsupported");
        if (candidates.Length is < 2 or > MaxActions || !candidates.Contains(baseline) ||
            Array.Exists(candidates, item => !Label(item, 64))) return Keep("unavailable");
        if (!safe || !(confidence is >= .8 and <= 1)) return Keep("unsafe");
        var actions = (string[])candidates.Clone();
        int position = Array.IndexOf(actions, baseline);
        (actions[0], actions[position]) = (actions[position], actions[0]);
        Array.Sort(actions, 1, actions.Length - 1, StringComparer.Ordinal);
        for (var i = 1; i < actions.Length; i++)
            if (actions[i] == baseline || actions[i] == actions[i - 1]) return Keep("duplicate_option");
        var key = Key(stage, context, actions);
        var id = TicketId(battleId,stage,context);
        if (_pending.TryGetValue(id, out var issued))
        {
            if (issued.Settled || issued.Cohort.Key != key || issued.Cohort.Epoch != issued.Epoch ||
                !_cohorts.TryGetValue(key, out var active) || !ReferenceEquals(active, issued.Cohort) ||
                !adaptive && issued.Decision.Selected != baseline || Frozen) return Keep("already_decided");
            return issued.Decision;
        }
        if (Frozen && !_cohorts.ContainsKey(key)) return Keep("frozen");
        var cell = FindOrCreate(key, actions.Length);
        if (cell is null) return Keep("capacity");
        var control = cell.Arms[0];
        var selected = 0;
        var suggested = cell.Active;
        bool trial = false, compare = false;
        var probability = 1d;
        // Once a cohort has a randomized comparison, continue under the same
        // assignment probability until promotion/rollback resets its evidence.
        int? shared=discover && cell.Pool is {} pool && cell.Active==0 &&
            (cell.GuidedComparison || cell.Arms.All(arm=>arm.TestTime.Count==0)) &&
            !control.Quarantined && !cell.Arms[1].Quarantined ? AvailableCredits(pool) : null;
        bool guided=adaptive && !Frozen && shared==TrialCost;
        string reason;
        if (!adaptive) reason = "shadow";
        else if (Frozen) reason = "frozen";
        else if (!guided && control.Time.Count < Warmup) reason = "warmup";
        else if (control.Quarantined) reason = "quarantined";
        else if (reserve && !guided && (cell.Active!=0 || cell.Credits>=TrialCost)) reason="reserved";
        else
        {
            Span<int> challengers = stackalloc int[MaxActions];
            int available = 0;
            for (int i = 1; i < actions.Length; ++i)
                if (i != cell.Active && !cell.Arms[i].Quarantined)
                    challengers[available++] = i;
            // Earn one draw budget from nine completed ordinary decisions. Debit a trial
            // when offering it, even if execution is later aborted. This also bounds bursts.
            if(guided) cell.GuidedComparison=true;
            double exploration = guided ? .5 :
                !cell.GuidedComparison && available > 0 && cell.Credits >= TrialCost ? TrialRate : 0;
            double holdout = cell.Active != 0 ? HoldoutRate : 0;
            compare = exploration + holdout > 0;
            var draw = compare ? Draw() : 1;
            if (draw < exploration)
            {
                selected = suggested = challengers[(int)(Draw() * available)];
                probability = exploration / available;
                trial = true;
                cell.Credits = 0;
                // Do not bank a burst of trials in many small groups. The debit
                // happens on assignment even when a later safety check aborts.
                if (cell.Pool!=null)
                    foreach (var peer in _cohorts.Values)
                        if (peer.Pool==cell.Pool) peer.Credits=0;
                reason = "trial";
            }
            else if (draw < exploration + holdout)
            {
                probability = holdout;
                reason = "holdout";
            }
            else
            {
                selected = cell.Active;
                probability = 1 - exploration - holdout;
                reason = selected != 0 ? "stable" : compare ? "control" : available > 0 ? "budget" : "quarantined";
            }
        }
        var predicted = cell.Arms[suggested];
        var estimates = new EvolutionEstimate[actions.Length];
        for (int i = 0; i < actions.Length; ++i)
        {
            var arm = cell.Arms[i];
            estimates[i] = new(actions[i], arm.Time.Count, arm.TestTime.Count, arm.Time.Value, arm.Loss.Value,
                arm.Risk, i == cell.Active, arm.Quarantined);
        }
        var choice = new EvolutionChoice(stage, context, baseline, actions, actions[selected],
            actions[suggested], reason, probability, trial, Revision, predicted.Time.Value,
            control.Time.Value, control.Time.Count, predicted.Time.Count, battleId)
            { Risk = predicted.Risk, ExpectedLoss = predicted.Loss.Value, Estimates = estimates,
                Guided=guided,SharedCredits=shared };
        // Sequence contexts get distinct tickets. The other stages get one ticket per fight.
        if (_recent.Count == 128) _pending.Remove(_recent.Dequeue());
        _recent.Enqueue(id);
        _pending.Add(id, new Ticket(choice, cell, cell.Epoch, selected, compare));
        return choice;
    }

    private static (Guid, string) TicketId(Guid battle, string stage, string context) =>
        (battle,stage=="sequence" ? stage+"|"+context : stage);

    // True only when this exact receipt entered the randomized comparison.
    internal bool Observe(EvolutionChoice choice, double costMs, bool adverse, bool eligible,
        double? healthLossFraction = null, bool actionFailed = false, bool comparisonEligible = true)
    {
        if (!_pending.TryGetValue(TicketId(choice.BattleId,choice.Stage,choice.Context), out var ticket) ||
            !ReferenceEquals(ticket.Decision, choice) || ticket.Settled) return false;
        ticket.Settled = true;
        var cell = ticket.Cohort;
        if (Frozen || choice.Reason == "frozen" || cell.Epoch != ticket.Epoch ||
            !_cohorts.TryGetValue(cell.Key, out var current) || !ReferenceEquals(cell, current)) return false;
        int index = ticket.Index;
        var arm = cell.Arms[index];
        if (adverse)
        {
            Adverse++;
            if (arm.Risks < int.MaxValue) arm.Risks++;
            // A death or forced retreat is meaningful even without a reliable completion time.
            if (index != 0) Reject(cell, index);
            else if (!arm.Quarantined)
            {
                arm.Quarantined = true;
                if (cell.Active != 0) Reject(cell, cell.Active);
                else Reassign(cell, 0);
            }
            return false;
        }
        if (actionFailed)
        {
            if (index != 0 && ++arm.Failures >= 3) Reject(cell, index);
            return false;
        }
        if (!eligible || !(costMs is > 0 and <= MaxCostMs)) return false;
        if (!choice.Trial) cell.Credits = Math.Min(TrialCost, cell.Credits + 1);
        arm.Failures = 0;
        cell.LastUse = ++Samples;
        arm.Time.Add(costMs);
        if (healthLossFraction is >= 0 and <= 1) arm.Loss.Add(healthLossFraction.Value);
        if (!ticket.Compare || !comparisonEligible) return false;
        if (choice.Trial) Trials++;
        arm.TestTime.Add(costMs);
        if (healthLossFraction is >= 0 and <= 1) arm.TestLoss.Add(healthLossFraction.Value);
        Evaluate(cell, index, choice.Trial, costMs);
        return true;
    }

    private void Evaluate(Cohort cell, int index, bool trial, double costMs)
    {
        var arm = cell.Arms[index];
        var control = cell.Arms[0];
        if (index != 0)
        {
            // A guided trial can precede the first observation of its exact baseline.
            var normal = control.TestTime.Count >= MinPerArm ? control.TestTime.Value : control.Time.Value;
            arm.Slow = normal is double reference && costMs > reference + Math.Max(250, .25 * reference)
                ? arm.Slow + 1 : 0;
            if (arm.Slow >= 3 || Worse(arm, control) || trial && Worse(arm, cell.Arms[cell.Active]))
            {
                Reject(cell, index);
                return;
            }
        }
        if (index == 0 && cell.Active != 0 && Worse(cell.Arms[cell.Active], control))
        {
            Reject(cell, cell.Active);
            return;
        }
        if (arm.TestTime.Count % MinPerArm != 0) return;
        // Binary trials have one comparison per completed block, irrespective of
        // whether a trial or a control supplied the last result. A post-promotion
        // holdout monitors regression only. It must never re-promote an active arm.
        if (cell.Arms.Length == 2 && cell.Active == 0)
        {
            var candidate = cell.Arms[1];
            if (candidate.Quarantined || control.Quarantined ||
                arm.TestTime.Count > cell.Arms[1-index].TestTime.Count) return;
            if (Worse(candidate, control)) Reject(cell, 1);
            else if (Better(candidate, control))
            {
                Promotions++;
                cell.Previous = 0;
                Reassign(cell, 1);
            }
            return;
        }
        if (!trial) return;
        var incumbent = cell.Arms[cell.Active];
        if (Better(arm, control) && Better(arm, incumbent))
        {
            Promotions++;
            cell.Previous = cell.Active;
            Reassign(cell, index);
        }
    }

    private static bool Beats(Estimate a, Estimate b, double minimum, double noise) =>
        a.Count >= MinPerArm && b.Count >= MinPerArm &&
        b.Mean - a.Mean > minimum + 2.5 * Math.Sqrt(a.Uncertainty(noise) + b.Uncertainty(noise));

    private static bool Worse(Arm candidate, Arm other) =>
        Beats(other.TestTime, candidate.TestTime, 100, 100) ||
        Beats(other.TestLoss, candidate.TestLoss, .02, .01);

    private static bool Better(Arm candidate, Arm other) =>
        Beats(candidate.TestTime, other.TestTime, Math.Max(100, other.TestTime.Mean * .05), 100) &&
        !Worse(candidate, other);

    private void Reassign(Cohort cell, int index)
    {
        cell.GuidedComparison=false;
        cell.Active = index;
        cell.Epoch = ++Revision;
        foreach (var arm in cell.Arms)
        {
            arm.TestTime = arm.TestLoss = default;
            arm.Slow = arm.Failures = 0;
        }
    }

    private void Reject(Cohort cell, int index)
    {
        cell.Arms[index].Quarantined = true;
        var fallback = cell.Active;
        if (index == cell.Active)
        {
            var previous = cell.Arms[cell.Previous];
            fallback = previous.Quarantined || cell.Arms[0].Quarantined ? 0 : cell.Previous;
            cell.Previous = 0;
        }
        Rollbacks++;
        Reassign(cell, fallback);
    }

    internal void Rollback()
    {
        var last = _cohorts.Values.Where(c => c.Active != 0).MaxBy(c => c.Epoch);
        if (last is not null) Reject(last, last.Active);
    }
}
