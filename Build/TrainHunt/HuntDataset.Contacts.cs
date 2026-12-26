using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record ContactDistance(string Band, int Starts, int Confirmed, double? MedianSeconds);

    internal sealed record ContactSummary(string Source, byte ClassId, uint Map, string Survey,
        int Starts, int Confirmed, int Replaced, int Interrupted, int Unknown,
        double? MedianSeconds, double? P95Seconds, int Switched, int Released, int OtherEngagement, Dictionary<string, int> ChangeReasons,
        ContactDistance[] PlannedWalk, ContactDistance[] ObservedDistance);

    private sealed record ContactEvent(string Source, HuntTrainingFrame Start, string Result, long Elapsed,
        string? Reason, double? Walk, double? Distance);

    private static bool StartsContact(HuntTrainingFrame previous, HuntTrainingFrame frame) =>
        previous.Intended != null && frame.Intended > 0 && frame.Intended != previous.Intended &&
        frame.Combat == false && frame.Life == "Alive" && frame.Phase is "Acquire" or "Approach" &&
        !frame.Escaping && frame.Retreat == null && !frame.RouteIntervention &&
        frame.Engaged == 0 && frame.Nominated == frame.Intended;

    private static List<ContactEvent> ContactEvents(string dataset, bool retainedOnly = false)
    {
        var events = new List<ContactEvent>();
        HuntTrainingFrame? previous = null;
        HuntTrainingFrame? start = null;
        string? owner = null;
        void End(string result, long elapsed = 0, string? reason = null)
        {
            if (start == null) return;

            double? distance = null;
            if (start.Units?.FirstOrDefault(u => u.Token == start.Intended) is
                { X: float x, Y: float y, Z: float z })
            {
                var dx = (double)x - start.X;
                var dy = (double)y - start.Y;
                var dz = (double)z - start.Z;
                distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }
            events.Add(new(owner!, start, result, elapsed, reason, start.PlannedApproach?.Walk, distance));
            start = null;
        }

        foreach (var (source, frame) in PartitionRows(dataset, ordered: true))
        {
            bool continuous = previous != null && owner == source && ContinuousWindow(previous, frame);
            if (!continuous) End("unknown");
            if (start != null)
            {
                if (frame.Life != "Alive" || frame.Escaping || frame.Retreat != null || frame.RouteIntervention)
                    End("interrupted");
                else if (frame.Intended != start.Intended || frame.Engaged > 0 && frame.Engaged != start.Intended)
                    End(frame.Intended == null ? "unknown" :
                        frame.Intended > 0 && frame.Intended != start.Intended ? "switched" :
                        frame.Engaged > 0 ? "otherEngagement" : "released", reason: frame.ApproachChangeReason);
                else if (frame.Combat == true && frame.Engaged == start.Intended && frame.Target == start.Intended)
                    End("confirmed", frame.At - start.At);
            }
            if (continuous && !retainedOnly && StartsContact(previous!, frame)) start = frame;
            else if (continuous && retainedOnly && frame.RetainedApproach != null &&
                (start == null || frame.RetainedApproach.ModelVeto && start.RetainedApproach?.ModelVeto != true) &&
                previous!.Intended == frame.Intended && frame.Phase is "Acquire" or "Approach" &&
                !frame.Escaping && frame.Retreat == null && !frame.RouteIntervention)
                start = frame;
            owner = source;
            previous = frame;
        }
        End("unknown");
        return events;
    }

    internal sealed record SwitchCost(string Source, byte ClassId, uint Map, int Starts, int Comparable,
        double? MeanPreviousWalk, double? MeanNewWalk, double? MeanSaved, int Confirmed, int Replaced,
        int Interrupted, int Unknown, double? MeanContactSeconds);

    internal static IEnumerable<SwitchCost> MovingSwitchCosts(string dataset)
    {
        var switches = ContactEvents(dataset).Where(e => e.Start.ApproachChangeReason == "movingSwitch");
        foreach (var group in switches.GroupBy(e => (e.Source, e.Start.ClassId, e.Start.Map)))
        {
            var measured = group.Where(e => e.Start.PreviousWalk != null && e.Walk != null).ToArray();
            var confirmed = group.Where(e => e.Result == "confirmed").ToArray();
            yield return new(group.Key.Source, group.Key.ClassId, group.Key.Map, group.Count(), measured.Length,
                measured.Average(e => e.Start.PreviousWalk), measured.Average(e => e.Walk),
                measured.Average(e => e.Start.PreviousWalk - e.Walk), confirmed.Length,
                group.Count(e => e.Result is "switched" or "released" or "otherEngagement"),
                group.Count(e => e.Result == "interrupted"), group.Count(e => e.Result == "unknown"),
                confirmed.Length == 0 ? null : confirmed.Average(e => e.Elapsed) / 1000d);
        }
    }

    internal sealed record RetainCost(string Source, byte ClassId, uint Map, int Starts,
        double MeanRemaining, double MeanAlternative, int Confirmed, int Replaced, int Interrupted,
        int Unknown, double? MeanContactSeconds);

    internal static IEnumerable<RetainCost> RetainedCosts(string dataset)
    {
        foreach (var group in ContactEvents(dataset, retainedOnly: true).GroupBy(e => (e.Source, e.Start.ClassId, e.Start.Map)))
        {
            var confirmed = group.Where(e => e.Result == "confirmed").ToArray();
            yield return new(group.Key.Source, group.Key.ClassId, group.Key.Map, group.Count(),
                group.Average(e => e.Start.RetainedApproach!.Remaining),
                group.Average(e => e.Start.RetainedApproach!.Alternative), confirmed.Length,
                group.Count(e => e.Result is "switched" or "released" or "otherEngagement"),
                group.Count(e => e.Result == "interrupted"), group.Count(e => e.Result == "unknown"),
                confirmed.Length == 0 ? null : confirmed.Average(e => e.Elapsed) / 1000d);
        }
    }

    internal sealed record SwitchOutcomes(int Kills, int Deaths, int Retreats, int Unknown,
        int ObservedLosses, int ExtraAttackers, int NoExtraAttackers, int ThreatUnknown, double? MeanKillSeconds);

    private sealed class SwitchFollow(HuntTrainingFrame start)
    {
        internal bool Killed, Died, Retreated, Unknown, Loss, Extra;
        internal long? KillMs;
        private bool _complete = true;
        private long _lastSurvey;
        private int _freshSurveys;
        internal bool NoExtra => !Extra && !Unknown && _complete && _freshSurveys > 0;

        internal bool Observe(HuntTrainingFrame frame)
        {
            long elapsed = frame.At - start.At;
            if (elapsed > 30000 || frame.RouteIntervention || frame.ConfirmedKills < start.ConfirmedKills ||
                (long)frame.ConfirmedKills - start.ConfirmedKills > 1)
            {
                Unknown = true;
                return false;
            }
            if (frame.Life != "Alive") { Died = true; return false; }
            if (frame.Escaping || frame.Retreat != null) { Retreated = true; return false; }
            if (frame.ConfirmedKills == start.ConfirmedKills &&
                (frame.Intended != start.Intended || frame.Engaged > 0 && frame.Engaged != start.Intended))
            {
                Unknown = true;
                return false;
            }
            if (frame.MaxHealth != start.MaxHealth || frame.Health == null)
            {
                Unknown = true;
                return false;
            }
            if (start.Health.HasValue && 10m * (start.Health.Value - frame.Health.Value) >= start.MaxHealth)
                Loss = true;
            if (!KnownThreats(frame) || frame.SurveyVersion == null || frame.Visible != frame.Units!.Length ||
                frame.SurveyVersion <= start.SurveyVersion || frame.At - frame.SurveyAgeMs < start.At)
                _complete = false;
            else if (frame.SurveyVersion > _lastSurvey)
            {
                _lastSurvey = frame.SurveyVersion.Value;
                _freshSurveys++;
                if (frame.Units.Any(unit => unit.Threat && unit.Token != start.Intended)) Extra = true;
            }
            if (frame.ConfirmedKills > start.ConfirmedKills)
            {
                Killed = frame.LastKill == start.Intended;
                Unknown = !Killed;
                if (Killed) KillMs = elapsed;
                return false;
            }
            return true;
        }
    }

    private static Dictionary<(Guid Run, int Seq), SwitchFollow> FollowSwitches(string dataset, IEnumerable<ContactEvent> events)
    {
        var results = events.ToDictionary(e => (e.Start.Run, e.Start.Seq), e => new SwitchFollow(e.Start));
        HuntTrainingFrame? previous = null;
        SwitchFollow? active = null;
        foreach (var (_, frame) in PartitionRows(dataset, ordered: true))
        {
            if (active != null)
            {
                if (previous == null || !ContinuousWindow(previous, frame))
                {
                    active.Unknown = true;
                    active = null;
                }
                else if (!active.Observe(frame)) active = null;
            }
            if (results.TryGetValue((frame.Run, frame.Seq), out var next))
            {
                if (active != null) active.Unknown = true;
                active = next;
            }
            previous = frame;
        }
        if (active != null) active.Unknown = true;
        return results;
    }

    internal sealed record SwitchComparison(string Source, byte ClassId, uint Map, string Survey,
        string RemainingBand, string GainBand, int Retained, int Switched, int RetainedConfirmed,
        int SwitchedConfirmed, int RetainedUnknown, int SwitchedUnknown,
        double? RetainedSeconds, double? SwitchedSeconds, SwitchOutcomes RetainedOutcomes, SwitchOutcomes SwitchedOutcomes);

    private sealed record SwitchSample(ContactEvent Event, bool Switched, double Remaining, double Cost,
        SwitchFollow Outcome)
    {
        internal string Survey => (Event.Start.SwitchSurveyComplete ?? Event.Start.SurveyComplete) switch
            { true => "complete", false => "partial", _ => "missing" };
        internal string Gain => (Remaining - Cost) switch
            { < 0 => "negative", < 3 => "0-3", < 10 => "3-10", _ => "10+" };
        internal bool? SafeKill => Outcome.Died || Outcome.Retreated || Outcome.Loss || Outcome.Extra
            ? false : Outcome.Killed && Outcome.NoExtra ? true : null;
    }

    private static SwitchSample[] SwitchSamples(string dataset)
    {
        var retained = ContactEvents(dataset, retainedOnly: true).Select(e =>
            (Event: e, Switched: false, Remaining: e.Start.RetainedApproach!.Remaining,
                Cost: e.Start.RetainedApproach.DecisionCost));
        var switched = ContactEvents(dataset).Where(e => e.Start.ApproachChangeReason == "movingSwitch" &&
            e.Start.PreviousWalk != null).Select(e =>
            (Event: e, Switched: true, Remaining: e.Start.PreviousWalk!.Value,
                Cost: e.Start.PlannedApproach?.DecisionCost));
        var rows = retained.Concat(switched).Where(e => e.Cost != null).ToArray();
        var outcomes = FollowSwitches(dataset, rows.Select(row => row.Event));
        return rows.Select(row => new SwitchSample(row.Event, row.Switched, row.Remaining, row.Cost!.Value,
            outcomes[(row.Event.Start.Run, row.Event.Start.Seq)])).ToArray();
    }

    internal sealed record SwitchEffect(string Source, byte ClassId, uint Map, string Action, int Decisions,
        int Confirmed, int Kills, int Adverse, int Unknown, int ExtraAttackers, int ThreatUnknown,
        double? MeanContactSeconds, double? MeanKillSeconds);

    internal static IEnumerable<SwitchEffect> SwitchEffects(string dataset, HuntLossModel model, bool trialsOnly = false)
    {
        if (model.Model != RetainedApproach.Family || model.Revision == null)
            throw new InvalidDataException("Expected a loaded switch risk model.");
        var samples = SwitchSamples(dataset).Where(s => s.Event.Start.Policy?.ApplySwitchRisk == true &&
            s.Event.Start.SwitchRisk?.Model == model.Revision &&
            (!trialsOnly || s.Event.Start.SwitchTrialId != null)).ToArray();
        if (trialsOnly && samples.Select(s => s.Event.Start.SwitchTrialId).Distinct().Count() != samples.Length)
            throw new InvalidDataException("Repeated switch trial allocation.");
        foreach (var sample in samples)
        {
            var frame = sample.Event.Start;
            if (SwitchForecast.Score(frame, model) != frame.SwitchRisk)
                throw new InvalidDataException("Switch risk prediction mismatch");
            if (frame.SwitchTrialId is { } trial && (CycleDecision.Switch(trial) == sample.Switched ||
                !RetainedApproach.ShouldKeep(model, frame.ClassId, frame.Map, sample.Remaining, sample.Cost)))
                throw new InvalidDataException("Invalid switch trial decision");
            if (frame.RetainedApproach is { ModelVeto: true } kept &&
                (frame.SwitchSurveyComplete != true || !RetainedApproach.ShouldKeep(model, frame.ClassId,
                    frame.Map, kept.Remaining, kept.DecisionCost!.Value)))
                throw new InvalidDataException("Unsupported switch veto");
        }
        foreach (var group in samples.GroupBy(s => (s.Event.Source, s.Event.Start.ClassId, s.Event.Start.Map,
            Action: s.Switched ? "switch" : s.Event.Start.RetainedApproach!.ModelVeto ? "veto" : "keep")))
        {
            yield return new(group.Key.Source, group.Key.ClassId, group.Key.Map, group.Key.Action,
                group.Count(), group.Count(s => s.Event.Result == "confirmed"), group.Count(s => s.Outcome.Killed),
                group.Count(s => s.SafeKill == false), group.Count(s => s.SafeKill == null),
                group.Count(s => s.Outcome.Extra), group.Count(s => !s.Outcome.Extra && !s.Outcome.NoExtra),
                group.Where(s => s.Event.Result == "confirmed").Average(s => (double?)s.Event.Elapsed / 1000),
                group.Average(s => (double?)s.Outcome.KillMs / 1000));
        }
    }

    internal sealed record TrialArm(int Allocations, int SafeKills, int Adverse, int Unknown, int Unlinked,
        double? AdverseRate);
    internal sealed record SwitchTrialSummary(string Source, byte ClassId, uint Map, TrialArm Keep, TrialArm Change,
        double? RiskDifference, double? MinimumDifference, double? MaximumDifference);

    internal static IEnumerable<SwitchTrialSummary> SwitchTrialSummaries(string dataset, HuntLossModel model)
    {
        if (model.Model != RetainedApproach.Family || model.Revision == null)
            throw new InvalidDataException("Expected a loaded switch risk model.");
        CheckPartitions(dataset);
        var allocations = PartitionRows(dataset).Where(row => row.Frame.SwitchTrialId != null &&
            row.Frame.SwitchRisk?.Model == model.Revision).ToArray();
        if (allocations.Select(row => row.Frame.SwitchTrialId).Distinct().Count() != allocations.Length)
            throw new InvalidDataException("Repeated switch trial allocation.");
        var evidence = SwitchSamples(dataset).Where(s => s.Event.Start.SwitchTrialId != null)
            .ToDictionary(s => (s.Event.Start.Run, s.Event.Start.Seq));
        var observations = new List<(string Owner, byte ClassId, uint Map, bool Keep, bool? Safe, bool Linked)>();
        foreach (var (owner, frame) in allocations)
        {
            var keep = CycleDecision.Switch(frame.SwitchTrialId!.Value);
            var remaining = frame.PreviousWalk ?? frame.RetainedApproach!.Remaining;
            var cost = frame.PreviousWalk != null
                ? frame.PlannedApproach!.DecisionCost!.Value : frame.RetainedApproach!.DecisionCost!.Value;
            if (frame.SwitchRisk != SwitchForecast.Score(frame, model) ||
                !RetainedApproach.ShouldKeep(model, frame.ClassId, frame.Map, remaining, cost))
                throw new InvalidDataException("Invalid switch trial forecast");
            bool linked = evidence.TryGetValue((frame.Run, frame.Seq), out var sample);
            observations.Add((owner, frame.ClassId, frame.Map, keep, sample?.SafeKill, linked));
        }
        foreach (var group in observations.GroupBy(row => (row.Owner, row.ClassId, row.Map)))
        {
            TrialArm Arm(bool keep)
            {
                var arm = group.Where(row => row.Keep == keep).ToArray();
                int safe = arm.Count(row => row.Safe == true);
                int adverse = arm.Count(row => row.Safe == false);
                return new(arm.Length, safe, adverse, arm.Length - safe - adverse, arm.Count(row => !row.Linked),
                    safe + adverse == 0 ? null : (double)adverse / (safe + adverse));
            }
            var a = Arm(true);
            var b = Arm(false);
            bool both = a.Allocations > 0 && b.Allocations > 0;
            yield return new(group.Key.Owner, group.Key.ClassId, group.Key.Map, a, b, a.AdverseRate - b.AdverseRate,
                both ? (double)a.Adverse / a.Allocations - (double)(b.Adverse + b.Unknown) / b.Allocations : null,
                both ? (double)(a.Adverse + a.Unknown) / a.Allocations - (double)b.Adverse / b.Allocations : null);
        }
    }

    internal sealed record SwitchAdvice(string Source, byte ClassId, uint Map, string Action, string LowerRisk,
        int Decisions, int SafeKills, int Adverse, int Unknown, double? MeanRiskGap, double? MeanContactSeconds);

    internal static IEnumerable<SwitchAdvice> SwitchAdviceReport(string dataset, HuntLossModel model)
    {
        if (model.Model != RetainedApproach.Family || model.Revision == null)
            throw new InvalidDataException("Expected a loaded switch risk model.");
        var rows = new List<(SwitchSample Sample, string LowerRisk, double? Gap)>();
        foreach (var sample in SwitchSamples(dataset))
        {
            var frame = sample.Event.Start;
            if (frame.SwitchRisk?.Model != model.Revision) continue;
            var prediction = SwitchForecast.Score(frame, model);
            if (prediction != frame.SwitchRisk) throw new InvalidDataException("Switch risk prediction mismatch");
            var keep = prediction.Keep.Risk;
            var change = prediction.Change.Risk;
            var lower = keep == null || change == null ? "unsupported" :
                keep == change ? "tie" : keep < change ? "keep" : "switch";
            rows.Add((sample, lower, sample.Switched ? change - keep : keep - change));
        }
        if (rows.Count == 0) throw new InvalidDataException("No recorded predictions for this switch model.");
        foreach (var group in rows.GroupBy(row => (row.Sample.Event.Source, row.Sample.Event.Start.ClassId,
            row.Sample.Event.Start.Map, Action: row.Sample.Switched ? "switch" : "keep", row.LowerRisk)))
        {
            yield return new(group.Key.Source, group.Key.ClassId, group.Key.Map, group.Key.Action, group.Key.LowerRisk,
                group.Count(), group.Count(row => row.Sample.SafeKill == true),
                group.Count(row => row.Sample.SafeKill == false), group.Count(row => row.Sample.SafeKill == null),
                group.Average(row => row.Gap), group.Where(row => row.Sample.Event.Result == "confirmed")
                    .Average(row => (double?)row.Sample.Event.Elapsed / 1000));
        }
    }

    internal sealed record SwitchValidation(string Customer, int Training, int Validation, int TrainingUnknown,
        int ValidationUnknown, int Supported, int BothActionsSupported, int SafeKills, double? BaselineBrier,
        double? CandidateBrier);

    internal static SwitchValidation ValidateSwitches(string dataset, string customer)
    {
        CheckPartitions(dataset, strict: true);
        var owners = CustomerAliases(dataset);
        if (owners.Count < 2 || !owners.TryGetValue(customer, out var alias) || alias != customer)
            throw new InvalidDataException("Expected an independent validation customer and at least one training source.");
        var samples = SwitchSamples(dataset).Where(s => s.Event.Start.Policy?.ApplySwitchRisk != true).ToArray();
        var training = samples.Where(s => s.Event.Source != customer && s.SafeKill.HasValue).ToArray();
        var validation = samples.Where(s => s.Event.Source == customer && s.SafeKill.HasValue).ToArray();
        var trainUnknown = samples.Count(s => s.Event.Source != customer && !s.SafeKill.HasValue);
        var validationUnknown = samples.Count(s => s.Event.Source == customer && !s.SafeKill.HasValue);
        int safe = validation.Count(s => s.SafeKill == true);
        if (training.Length == 0 || validation.Length == 0)
            return new(customer, training.Length, validation.Length, trainUnknown, validationUnknown,
                0, 0, safe, null, null);
        var prior = (training.Count(s => s.SafeKill == true) + 1d) / (training.Length + 2);
        static string Key(SwitchSample s, bool switched) => RetainedApproach.Key(s.Event.Start, switched);
        var rates = training.GroupBy(s => Key(s, s.Switched)).ToDictionary(g => g.Key,
            g => (g.Count(s => s.SafeKill == true) + 20 * prior) / (g.Count() + 20));
        double Score(bool useModel) => validation.Average(s =>
            Math.Pow((useModel ? rates.GetValueOrDefault(Key(s, s.Switched), prior) : prior) - (s.SafeKill == true ? 1 : 0), 2));
        return new(customer, training.Length, validation.Length, trainUnknown, validationUnknown,
            validation.Count(s => rates.ContainsKey(Key(s, s.Switched))),
            validation.Count(s => rates.ContainsKey(Key(s, true)) && rates.ContainsKey(Key(s, false))),
            safe, Score(false), Score(true));
    }

    internal static IEnumerable<SwitchComparison> SwitchComparisons(string dataset)
    {
        var rows = SwitchSamples(dataset);
        SwitchOutcomes Summarize(SwitchSample[] events)
        {
            var follow = events.Select(e => e.Outcome).ToArray();
            return new(follow.Count(e => e.Killed), follow.Count(e => e.Died), follow.Count(e => e.Retreated),
                follow.Count(e => e.Unknown), follow.Count(e => e.Loss), follow.Count(e => e.Extra),
                follow.Count(e => e.NoExtra), follow.Count(e => !e.Extra && !e.NoExtra),
                follow.Average(e => (double?)e.KillMs / 1000));
        }
        foreach (var group in rows.GroupBy(e => (e.Event.Source, e.Event.Start.ClassId, e.Event.Start.Map,
            e.Survey, Remaining: DistanceBand(e.Remaining), e.Gain)))
        {
            var keep = group.Where(e => !e.Switched).ToArray();
            var change = group.Where(e => e.Switched).ToArray();
            static double? Seconds(SwitchSample[] events) =>
                events.Where(e => e.Event.Result == "confirmed").Average(e => (double?)e.Event.Elapsed / 1000);
            yield return new(group.Key.Source, group.Key.ClassId, group.Key.Map, group.Key.Survey,
                group.Key.Remaining, group.Key.Gain, keep.Length, change.Length,
                keep.Count(e => e.Event.Result == "confirmed"), change.Count(e => e.Event.Result == "confirmed"),
                keep.Count(e => e.Event.Result == "unknown"), change.Count(e => e.Event.Result == "unknown"),
                Seconds(keep), Seconds(change), Summarize(keep), Summarize(change));
        }
    }

    internal sealed record ContactChain(string Source, byte ClassId, uint Map, int Switches, int Starts,
        int Confirmed, int Kills, int Ended, int Unknown, double? MedianContactSeconds, double? MedianKillSeconds);

    internal static IEnumerable<ContactChain> ApproachChains(string dataset)
    {
        var events = new List<(string Source, byte ClassId, uint Map, int Switches, long? Contact, long? Kill, bool Unknown)>();
        HuntTrainingFrame? previous = null;
        HuntTrainingFrame? first = null;
        string? owner = null;
        int switches = 0;
        int target = 0;
        long? contact = null;
        void End(bool unknown, long? kill = null)
        {
            if (first == null) return;
            events.Add((owner!, first.ClassId, first.Map, switches, contact, kill, unknown));
            first = null;
            contact = null;
            switches = 0;
            target = 0;
        }
        foreach (var (source, frame) in PartitionRows(dataset, ordered: true))
        {
            bool continuous = previous != null && owner == source && ContinuousWindow(previous, frame);
            bool starts = continuous && StartsContact(previous!, frame);
            if (!continuous) End(true);
            if (first != null)
            {
                if (frame.RouteIntervention || frame.ConfirmedKills < first.ConfirmedKills ||
                    (long)frame.ConfirmedKills - first.ConfirmedKills > 1)
                    End(true);
                else if (frame.Life != "Alive" || frame.Escaping || frame.Retreat != null) End(false);
                else if (frame.ConfirmedKills > first.ConfirmedKills)
                {
                    if (frame.LastKill == target && contact != null) End(false, frame.At - first.At);
                    else End(true);
                }
                else if (starts && contact == null)
                {
                    switches++;
                    target = frame.Intended!.Value;
                }
                else if (frame.Intended == null) End(true);
                else if (frame.Intended != target || frame.Engaged > 0 && frame.Engaged != target) End(false);
                else if (frame.Combat == true && frame.Engaged == target && frame.Target == target)
                    contact ??= frame.At - first.At;
            }
            if (first == null && starts)
            {
                first = frame;
                target = frame.Intended!.Value;
            }
            previous = frame;
            owner = source;
        }
        End(true);
        foreach (var group in events.GroupBy(e => (e.Source, e.ClassId, e.Map, e.Switches)))
        {
            double? Median(IEnumerable<long?> values)
            {
                var ordered = values.OfType<long>().Order().ToArray();
                return ordered.Length == 0 ? null : ordered[(ordered.Length - 1) / 2] / 1000d;
            }
            yield return new(group.Key.Source, group.Key.ClassId, group.Key.Map, group.Key.Switches,
                group.Count(), group.Count(e => e.Contact.HasValue), group.Count(e => e.Kill.HasValue),
                group.Count(e => !e.Unknown && !e.Kill.HasValue), group.Count(e => e.Unknown),
                Median(group.Select(e => e.Contact)), Median(group.Select(e => e.Kill)));
        }
    }

    internal sealed record ContactProbability(string Feature, int? WithinSeconds, int Training, int Validation, int Unknown,
        int MissingFeature, int Confirmed, int Supported, double? Baseline, double? BaselineBrier, double? DistanceBrier);

    private static string DistanceBand(double? distance) => distance switch
    {
        null => "unknown", < 10 => "0-10", < 20 => "10-20", < 40 => "20-40", _ => "40+"
    };

    internal static IEnumerable<object> ValidateContacts(string dataset, string customer)
    {
        CheckPartitions(dataset, strict: true);
        var owners = CustomerAliases(dataset);
        if (owners.Count < 2 || !owners.TryGetValue(customer, out var alias) || alias != customer)
            throw new InvalidDataException("Expected an independent validation customer and at least one training source.");
        var later = PartitionRows(dataset).Where(row => row.Owner == customer)
            .Select(row => row.Frame.Run).ToHashSet();
        var contacts = ContactEvents(dataset);
        foreach (var row in CompareContactProbability(contacts, later)) yield return row;
        foreach (var row in CompareContactTime(contacts, later)) yield return row;
    }

    private static HashSet<Guid> LaterContactRuns(string dataset)
    {
        var runs = ChronologicalRuns(dataset);
        return runs.Skip(runs.Length / 2).Select(r => r.Run).ToHashSet();
    }

    internal static IEnumerable<ContactProbability> CompareContactProbability(string dataset) =>
        CompareContactProbability(ContactEvents(dataset), LaterContactRuns(dataset));

    private static IEnumerable<ContactProbability> CompareContactProbability(List<ContactEvent> contacts, HashSet<Guid> later)
    {
        int unknown = contacts.Count(e => e.Result == "unknown");
        foreach (var feature in new[] { "observedDistance", "plannedWalk" })
        foreach (int? limit in new int?[] { null, 10 })
        {
            var samples = contacts.Where(e => e.Result != "unknown").Select(e =>
                (Test: later.Contains(e.Start.Run), Band: DistanceBand(feature == "plannedWalk" ? e.Walk : e.Distance),
                 Confirmed: e.Result == "confirmed" && (limit == null || e.Elapsed <= limit * 1000L))).ToArray();
            var training = samples.Where(s => !s.Test && s.Band != "unknown").ToArray();
            var validation = samples.Where(s => s.Test && s.Band != "unknown").ToArray();
            int missing = samples.Length - training.Length - validation.Length;
            int confirmed = validation.Count(s => s.Confirmed);
            if (training.Length == 0 || validation.Length == 0)
            {
                yield return new(feature, limit, training.Length, validation.Length, unknown, missing,
                    confirmed, 0, null, null, null);
                continue;
            }
            double prior = (training.Count(s => s.Confirmed) + 1d) / (training.Length + 2d);
            var rates = training.GroupBy(s => s.Band).ToDictionary(g => g.Key,
                g => (g.Count(s => s.Confirmed) + 20 * prior) / (g.Count() + 20));
            double Score(bool byDistance) => validation.Average(s =>
                Math.Pow((byDistance ? rates.GetValueOrDefault(s.Band, prior) : prior) - (s.Confirmed ? 1 : 0), 2));
            yield return new(feature, limit, training.Length, validation.Length, unknown, missing, confirmed,
                validation.Count(s => rates.ContainsKey(s.Band)), prior, Score(false), Score(true));
        }
    }

    internal sealed record ContactComparison(string Feature, int Training, int Validation, int Excluded,
        double? BaselineSeconds, double? BaselineMae, double? DistanceMae, double? SecondsPerYard);

    internal static IEnumerable<ContactComparison> CompareContactTime(string dataset) =>
        CompareContactTime(ContactEvents(dataset), LaterContactRuns(dataset));

    private static IEnumerable<ContactComparison> CompareContactTime(List<ContactEvent> events, HashSet<Guid> later)
    {
        var contacts = events.Where(e => e.Result == "confirmed").ToArray();
        foreach (var feature in new[] { "observedDistance", "plannedWalk" })
        {
            var samples = contacts.Select(e => (Test: later.Contains(e.Start.Run),
                Distance: feature == "plannedWalk" ? e.Walk : e.Distance, Seconds: e.Elapsed / 1000d))
                .Where(s => s.Distance.HasValue).ToArray();
            var training = samples.Where(s => !s.Test).ToArray();
            var validation = samples.Where(s => s.Test).ToArray();
            int excluded = contacts.Length - samples.Length;
            if (training.Length < 2 || validation.Length == 0)
            {
                yield return new(feature, training.Length, validation.Length, excluded, null, null, null, null);
                continue;
            }
            var baseline = training.Select(s => s.Seconds).Order().ElementAt((training.Length - 1) / 2);
            var baselineError = validation.Average(s => Math.Abs(s.Seconds - baseline));
            var meanX = training.Average(s => s.Distance!.Value);
            var meanY = training.Average(s => s.Seconds);
            var variance = training.Sum(s => Math.Pow(s.Distance!.Value - meanX, 2));
            if (variance == 0)
            {
                yield return new(feature, training.Length, validation.Length, excluded, baseline, baselineError, null, null);
                continue;
            }
            var slope = Math.Max(0, training.Sum(s => (s.Distance!.Value - meanX) * (s.Seconds - meanY)) / variance);
            var error = validation.Average(s => Math.Abs(s.Seconds -
                Math.Max(0, meanY + slope * (s.Distance!.Value - meanX))));
            yield return new(feature, training.Length, validation.Length, excluded, baseline, baselineError, error, slope);
        }
    }

    internal static IEnumerable<ContactSummary> ApproachContacts(string dataset)
    {
        var groups = ContactEvents(dataset).GroupBy(e => (e.Source, e.Start.ClassId, e.Start.Map,
            Survey: e.Start.SurveyComplete switch { true => "complete", false => "partial", _ => "missing" }));
        foreach (var group in groups)
        {
            var key = group.Key;
            var events = group.ToArray();
            var times = events.Where(e => e.Result == "confirmed").Select(e => e.Elapsed).Order().ToArray();
            double? Percentile(double p) => times.Length == 0 ? null : times[(int)Math.Ceiling(times.Length * p) - 1] / 1000d;
            int switched = events.Count(e => e.Result == "switched");
            int released = events.Count(e => e.Result == "released");
            int other = events.Count(e => e.Result == "otherEngagement");
            var reasons = events.Where(e => e.Result is "switched" or "released" or "otherEngagement")
                .GroupBy(e => e.Reason ?? "unknown").ToDictionary(g => g.Key, g => g.Count());
            ContactDistance[] Distances(Func<double?, double?, double?> select) => events
                .GroupBy(e => DistanceBand(select(e.Walk, e.Distance))).Select(band =>
                {
                    var confirmed = band.Where(e => e.Result == "confirmed").Select(e => e.Elapsed).Order().ToArray();
                    return new ContactDistance(band.Key, band.Count(), confirmed.Length,
                        confirmed.Length == 0 ? null : confirmed[(confirmed.Length - 1) / 2] / 1000d);
                }).OrderBy(row => row.Band, StringComparer.Ordinal).ToArray();
            yield return new(key.Source, key.ClassId, key.Map, key.Survey, events.Length, times.Length,
                switched + released + other, events.Count(e => e.Result == "interrupted"),
                events.Count(e => e.Result == "unknown"), Percentile(.5), Percentile(.95), switched, released, other, reasons,
                Distances((walk, _) => walk), Distances((_, distance) => distance));
        }
    }
}
