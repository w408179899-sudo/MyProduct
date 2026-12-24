using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DecisionPlanning;

if (args is not ([_] or [_, _]))
{
    Console.Error.WriteLine("Usage: DecisionPlanning.Simulator <new-output-directory> [scenario.json]");
    return 2;
}

try
{
    var json = new JsonSerializerOptions
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    Scenario scenario;
    ActivityCatalog catalog;
    try
    {
        scenario = args.Length == 2 ? Scenario.Load(args[1], json) : Scenario.Example();
        scenario.Validate();
        catalog = new ActivityCatalog(scenario.Activities);
    }
    catch (InvalidDataException error)
    {
        // Inner parser errors may contain input text.
        Console.Error.WriteLine($"Invalid scenario. {error.Message}");
        return 1;
    }
    catch (ArgumentException)
    {
        Console.Error.WriteLine("Invalid scenario. Check dates, personas, activities and initial conditions.");
        return 1;
    }
    var output = Path.GetFullPath(args[0]);
    if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        throw new IOException("Choose an empty directory to preserve existing reports.");
    Directory.CreateDirectory(output);
    File.WriteAllText(Path.Combine(output, "scenario.json"), JsonSerializer.Serialize(scenario, json));

    using var trace = new DecisionLog(Path.Combine(output, "first-persona.jsonl"));
    using var history = new StreamWriter(Path.Combine(output, "days.jsonl"));
    var statistics = new DecisionStatistics();
    var lines = new JsonSerializerOptions(json) { WriteIndented = false };
    var samples = new List<SampleDay>();
    long planned = 0, filled = 0, spent = 0, budgets = 0;
    int idleDays = 0, carried = 0, cancelled = 0, pendingAtEnd = 0;
    for (int index = 0; index < scenario.Personas.Length; index++)
    {
        var profile = scenario.Personas[index];
        var engine = new DecisionEngine(catalog, profile, index == 0 ? trace.Write : null);
        for (int d = 0; d < scenario.Days; d++)
        {
            var sample = SimulateDay(engine, scenario.Start.AddDays(d), scenario.Initial, catalog);
            var day = engine.State.Day!;
            if (day.Pending is not null || day.SpentMinutes != sample.Steps.Sum(s => s.Minutes)
                || day.Usage.Values.Sum(p => p.Minutes) != day.SpentMinutes)
                throw new InvalidOperationException($"Accounting mismatch for {profile.Id} on {day.Date}");
            if (engine.LastLogError is { } error) throw new IOException("Log write failed.", error);
            carried += sample.Carried.Length;
            cancelled += sample.Cancelled.Length;
            if (d == scenario.Days - 1)
            {
                samples.Add(sample);
                pendingAtEnd += day.Paused.Count;
            }
            history.WriteLine(JsonSerializer.Serialize(sample, lines));
            statistics.AddDay(profile.Id, sample.Steps.Select(s => s.Id));
            if (day.SpentMinutes == 0) idleDays++;
            spent += day.SpentMinutes;
            budgets += day.BudgetMinutes;
            planned += day.Plan.Sum(p => p.Minutes);
            filled += day.Plan.Sum(p => Math.Min(p.Minutes, day.Usage.GetValueOrDefault(p.Id)?.Minutes ?? 0));
        }

        string path = Path.Combine(output, "states", $"{index + 1:D4}.json");
        DecisionFiles.Save(path, engine.State);
        var recovered = DecisionFiles.Load(path, profile.Id, index == 0 ? trace.Write : null);
        if (recovered.Sequence != engine.State.Sequence || recovered.Day?.Date != engine.State.Day?.Date)
            throw new InvalidDataException("Checkpoint mismatch.");
    }

    var stats = statistics.Summarize();
    var report = new Report(scenario.Personas.Length, scenario.Days, catalog.Activities.Length, idleDays,
        spent, budgets, planned, filled, carried, cancelled, pendingAtEnd, stats);
    File.WriteAllText(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(report, json));
    Dashboard.Write(output, scenario, samples, report);
    Console.WriteLine($"{report.Personas} personas x {report.Days} days, {stats.Decisions} decisions, " +
        $"{stats.Counts.Count}/{report.Activities} activities, {idleDays} inactive days.");
    Console.WriteLine($"H={stats.Entropy:F4}, H(A|P)={stats.WithinPersona:F4}, I={stats.MutualInformation:F4}, " +
        $"H(next|current)={stats.ConditionalEntropy:F4}, pairwise JS={stats.MeanPairwiseJs:F4} bits.");
    Console.WriteLine($"Rollover: {carried} carried, {cancelled} cancelled, {pendingAtEnd} paused at simulation end.");
    Console.WriteLine(Path.Combine(output, "index.html"));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

// Simulated executors acknowledge every slice. Real executors must obtain facts independently.
static SampleDay SimulateDay(DecisionEngine engine, DateOnly date, Situation initial, ActivityCatalog catalog)
{
    var situation = initial;
    var previous = engine.State.Day?.Paused;
    var start = engine.OpenDay(date, situation);
    var carried = start.Paused.Keys.Order(StringComparer.Ordinal).ToArray();
    var cancelled = previous?.Keys.Except(carried).Order(StringComparer.Ordinal).ToArray() ?? [];
    var steps = new List<Step>();
    while (true)
    {
        var decision = engine.Next(situation);
        if (decision.Ticket is not { } ticket)
        {
            if (decision.Kind is not (DecisionKind.Idle or DecisionKind.End or DecisionKind.Blocked))
                throw new InvalidOperationException($"Unresolved decision: {decision.Reason}");
            return new(engine.State.Profile.Id, date, start.BudgetMinutes, start.Mood, start.Energy,
                engine.State.Day!.Energy, start.Plan.ToArray(), steps, decision.Reason, carried, cancelled);
        }

        var spec = catalog.Find(ticket.ActivityId)!;
        int remaining = ticket.TargetMinutes - ticket.ElapsedMinutes;
        int minutes = spec.CanPause && spec.Priority == Priority.Normal ? Math.Min(20, remaining) : remaining;
        if (minutes <= 0 || steps.Count >= start.BudgetMinutes + initial.Required.Count)
            throw new InvalidOperationException("No progress or excessive dispatches.");
        var outcome = minutes < remaining ? Outcome.Yielded : Outcome.Completed;
        engine.Report(ticket, outcome, ticket.ElapsedMinutes + minutes);
        steps.Add(new(spec.Id, minutes, decision.Kind.ToString(), decision.Reason, outcome.ToString(), ticket.WorkId));
        if (outcome == Outcome.Completed)
            situation = situation with
            {
                Facts = situation.Facts.Union(spec.Provides),
                Required = situation.Required.Remove(spec.Id)
            };
    }
}

internal sealed record Step(string Id, int Minutes, string Kind, string Reason, string Result, long WorkId);
internal sealed record SampleDay(string Id, DateOnly Date, int Budget, int Mood, double InitialEnergy,
    double FinalEnergy, PlanItem[] Plan, List<Step> Steps, string EndReason, string[] Carried, string[] Cancelled);
internal sealed record Report(int Personas, int Days, int Activities, int IdleDays, long SpentMinutes,
    long BudgetMinutes, long PlannedMinutes, long FulfilledMinutes, int Carried, int Cancelled, int PausedAtEnd, Statistics Statistics);
