using System.Collections.Immutable;
using System.Text.Json;
using DecisionPlanning;

internal static class RetryIdentityTests
{
    private static readonly DateOnly Day = new(2026, 12, 24);
    private static readonly Persona Person = Persona.Generate("write-identity", 28);
    private static readonly ActivitySpec Repair = new("repair", "equipment", "maintenance",
        ImmutableDictionary<string, int>.Empty.Add("economy", 1), 20, 20)
    {
        Priority = Priority.Maintenance, DayEnd = DayEndPolicy.Finish, RetryDelaySeconds = 600
    };
    private static readonly Situation Required = new() { Required = [Repair.Id] };

    public static (string, Action)[] Cases() =>
    [
        ("automatic invalidation cannot acknowledge a manual cancellation after a locked save", () => Cancellation(true, false)),
        ("automatic invalidation cannot acknowledge a manual cancellation after replacement", () => Cancellation(true, true)),
        ("manual cancellation retries retain the original cooldown", () => Cancellation(false, false)),
        ("changed confirmation reason survives retry once without another revision", ConfirmationReason),
        ("a retry reason cannot duplicate a completion, failure, cancellation or yield", FinalReason),
        ("restored Finish blockers are reported in WorkId order", FinishOrder)
    ];

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void WithFile(Action<string> test)
    {
        var directory = Directory.CreateTempSubdirectory("decision-identity-");
        try { test(Path.Combine(directory.FullName, "state.json")); }
        finally { directory.Delete(true); }
    }

    private static void ExpectRejected(Action operation, string reason)
    {
        try { operation(); }
        catch (InvalidOperationException error) when (error.Message == reason) { return; }
        throw new Exception($"Expected rejection {reason}.");
    }

    private static void Cancellation(bool automatic, bool afterReplacement) => WithFile(path =>
    {
        var clock = new TestClock();
        var events = new List<DecisionEvent>();
        bool failing = false;
        var engine = new DecisionEngine(new ActivityCatalog([Repair]), Person, events.Add, state =>
        {
            // On Windows the handle below denies replacement. Other platforms allow unlinking.
            if (failing && !afterReplacement && !OperatingSystem.IsWindows()) throw new IOException("locked");
            DecisionFiles.Save(path, state);
            if (failing && afterReplacement) throw new IOException("saved before callback failed");
        }, clock);
        engine.OpenDay(Day, Required);
        engine.Report(engine.Next(Required).Ticket!, Outcome.Yielded, 4);
        var paused = engine.State.Day!.Paused[Repair.Id];
        var revision = engine.State.Revision;
        var deadline = clock.GetUtcNow().AddSeconds(Repair.RetryDelaySeconds);
        using (var held = afterReplacement ? null : File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failing = true;
            try
            {
                if (automatic) engine.Next(new());
                else engine.CancelPaused(paused, "manual");
                throw new Exception("Expected cancellation write failure.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            finally { failing = false; }
        }
        var disk = File.ReadAllText(path);
        Check(DecisionFiles.Load(path, Person.Id).Revision == revision + (afterReplacement ? 1 : 0), "Unexpected disk revision.");
        clock.Advance(120);
        if (automatic)
        {
            ExpectRejected(() => engine.CancelPaused(paused, "manual"), "cancellation_kind_mismatch");
            Check(events.Last() is { Name: "decision.reject", Reason: "cancellation_kind_mismatch" }
                && events.Last().Ticket == paused, "Missing cancellation mismatch diagnostic.");
            Check(engine.State.Revision == revision && File.ReadAllText(path) == disk, "Mismatch consumed the pending write.");
            engine.Next(new());
            var saved = DecisionFiles.Load(path, Person.Id);
            Check(saved.Day!.Paused.IsEmpty && saved.RetryAfter.IsEmpty, "Withdrawal must not trigger a manual cooldown.");
            Check(events.Single(x => x.Name == "paused.invalidated").Reason == "not_required"
                && !events.Any(x => x.Name is "result.Cancelled" or "retry.scheduled"), "Cancellation kind changed.");
        }
        else
        {
            engine.CancelPaused(paused, "retry");
            var saved = DecisionFiles.Load(path, Person.Id);
            Check(saved.RetryAfter[Repair.Id] == deadline, "Retry extended cooldown.");
            Check(events.Count(x => x.Name == "retry.scheduled") == 1, "Repeated cooldown scheduling.");
            clock.Advance(479);
            Check(engine.Next(Required).Kind == DecisionKind.Blocked, "Retry before deadline.");
            clock.Advance(1);
        }
        Check(engine.State.Revision == revision + 1, "Cancellation must commit once.");
        Check(engine.Next(Required).Ticket is { } next && next.WorkId != paused.WorkId, "Old work resumed.");
    });

    private static void ConfirmationReason() => WithFile(path =>
    {
        int saves = 0;
        bool fail = false;
        string? observedReason = null;
        using (var log = new DecisionLog(path + ".jsonl"))
        {
            var engine = new DecisionEngine(new ActivityCatalog([Repair]), Person, entry =>
            {
                log.Write(entry);
                if (entry.Name == "result.Confirming") observedReason = entry.Reason;
            }, state =>
            {
                if (fail) throw new IOException("write unavailable");
                DecisionFiles.Save(path, state);
                saves++;
            });
            engine.OpenDay(Day, Required);
            var ticket = engine.Next(Required).Ticket!;
            long revision = engine.State.Revision;
            int before = saves;
            fail = true;
            try { engine.Report(ticket, Outcome.Confirming, 4, "await_submit"); throw new Exception("Write succeeded."); }
            catch (IOException) { }
            fail = false;
            engine.Report(ticket, Outcome.Confirming, 4, "await_ledger");
            Check(observedReason == "await_ledger", "Retry lost the current confirmation reason.");
            for (int i = 0; i < 100; i++)
                engine.Report(ticket, Outcome.Confirming, 4, "await_ledger");
            var state = DecisionFiles.Load(path, Person.Id);
            Check(saves == before + 1 && state.Revision == revision + 1 && state.Day!.SpentMinutes == 4,
                "Reason-only retry changed persistence or accounting.");
            engine.Report(ticket, Outcome.Completed, 5);
        }
        var events = File.ReadLines(path + ".jsonl").Select(line => JsonSerializer.Deserialize<DecisionEvent>(line)!).ToArray();
        var confirmations = events.Where(x => x.Name == "result.Confirming").ToArray();
        Check(confirmations.Select(x => x.Reason).SequenceEqual(new[] { "await_submit", "await_ledger" }),
            "Changed reason must be recorded exactly once on retry.");
        Check(confirmations[0].Revision == confirmations[1].Revision && confirmations[0].Ticket == confirmations[1].Ticket,
            "Changed reason attached to a different write.");
        Check(events.Single(x => x.Name == "result.Completed").SkippedReports == 100, "Unexpected duplicate report count.");
    });

    private static void FinalReason()
    {
        foreach (var outcome in new[] { Outcome.Completed, Outcome.Failed, Outcome.Cancelled, Outcome.Yielded })
        WithFile(path =>
        {
            bool fail = false;
            var events = new List<DecisionEvent>();
            var engine = new DecisionEngine(new ActivityCatalog([Repair]), Person, events.Add, state =>
            {
                DecisionFiles.Save(path, state);
                if (fail) throw new IOException("saved before callback failed");
            });
            engine.OpenDay(Day, Required);
            var ticket = engine.Next(Required).Ticket!;
            fail = true;
            try { engine.Report(ticket, outcome, 4, "original"); throw new Exception("Expected callback failure."); }
            catch (IOException) { }
            var saved = DecisionFiles.Load(path, Person.Id);
            fail = false;
            engine.Report(ticket, outcome, 4, "retry_receipt");
            Check(engine.State.Revision == saved.Revision && engine.State.Day!.SpentMinutes == 4,
                $"Retry changed {outcome} accounting.");
            Check(events.Single(x => x.Name == "result." + outcome).Reason == "original",
                $"Retry changed the original {outcome} event.");
            var detail = events.Single(x => x.Name == "result.reason_changed");
            Check(detail.Reason == "retry_receipt" && detail.Ticket == ticket && detail.ElapsedMinutes == 4
                && detail.Revision == saved.Revision, $"Missing reason change for {outcome}.");
        });
    }

    private static void FinishOrder()
    {
        var other = Repair with { Id = "auction" };
        // Exercise both work orders independent of the process's randomized dictionary ordering.
        foreach (var first in new[] { Repair, other })
        WithFile(path =>
        {
            var all = new Situation { Required = [Repair.Id, other.Id] };
            var engine = new DecisionEngine(new ActivityCatalog([Repair, other]), Person);
            engine.OpenDay(Day, all);
            var oldest = engine.Next(new Situation { Required = [first.Id] }).Ticket!;
            engine.Report(oldest, Outcome.Yielded, 2);
            var newest = engine.Next(all with { Blocked = all.Blocked.Add(first.Id, "busy") }).Ticket!;
            engine.Report(newest, Outcome.Yielded, 3);
            DecisionFiles.Save(path, engine.State);
            var events = new List<DecisionEvent>();
            var restored = new DecisionEngine(new ActivityCatalog([other, Repair]), DecisionFiles.Load(path, Person.Id), events.Add);
            foreach (var ticket in new[] { oldest, newest })
            {
                var paused = restored.State.Day!.Paused[ticket.ActivityId];
                ExpectRejected(() => restored.OpenDay(Day.AddDays(1), all), "finish_before_rollover:" + ticket.ActivityId);
                Check(events.Last().Ticket == paused && paused.WorkId == ticket.WorkId, "Wrong Finish blocker logged.");
                restored.CancelPaused(paused, "retire");
            }
            restored.OpenDay(Day.AddDays(1), all);
        });
    }
}
