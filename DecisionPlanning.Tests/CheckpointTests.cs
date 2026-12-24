using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using DecisionPlanning;

internal static class CheckpointTests
{
    private static readonly DateOnly Day = new(2026, 12, 23);
    private static readonly Persona Person = Persona.Generate("checkpoint", 42) with
        { MinDailyMinutes = 80, MaxDailyMinutes = 80 };
    private static readonly ActivityCatalog Catalog = new([
        new ActivitySpec("repair", "equipment", "maintenance",
            ImmutableDictionary<string, int>.Empty.Add("economy", 1), 20, 20)
            { Priority = Priority.Maintenance, RetryDelaySeconds = 600 }
    ]);
    private static readonly Situation Required = new() { Required = ["repair"] };

    public static (string, Action)[] Cases() =>
    [
        ("older pause cannot overwrite a saved cancellation on the same dispatch", StalePause),
        ("same revision allows only identical saves and preserves backup", ConflictingSave),
        ("v4 migration, revision advancement and missing revision checks", RevisionMigration),
        ("unsaved terminal outcome cannot change or regress on retry", TerminalConflict),
        ("an outstanding result cannot overwrite an unrelated paused cancellation", PendingWrite),
        ("failed confirmation cannot lose cumulative minutes", ConfirmationProgress),
        ("failed callback after file replacement retries the original cooldown", AmbiguousWrite),
        ("paused cancellation retries the same deadline after an ambiguous save", AmbiguousPause),
        ("terminal result survives repeated failure of the preceding confirmation", ChainedFailure),
        ("failed progress is committed before a later result", ProgressBeforeResult),
        ("partial recovery stays locked until the latest outcome is durable", PartialRecovery),
        ("retrying an unrelated cancellation cannot clear the restart guard", RestoredGuard),
        ("a paused cancellation and another ticket settle in revision order", CancellationBeforeResult),
        ("a failed paused cancellation must precede dispatch or rollover", CancellationBeforeDecision),
        ("repeated progress cannot grow the backlog or change an attempted revision", ProgressBacklog),
        ("failed yield cannot be overwritten by late cancellation", LostYield),
        ("rejected reports and paused tickets are grouped by attempted credential", RejectedTickets),
        ("malformed JSON strings preserve primary error and backup diagnostics", BrokenStrings),
        ("rollover attributes suppressed End and Blocked polls to the old day", DaySummary),
        ("progress reports do not reset day-change rejection throttling", ProgressPolling)
    ];

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Checkpoint assertion failed.");
    }

    private static T Throws<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T ex) { return ex; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void WithPath(Action<string> test)
    {
        var directory = Directory.CreateTempSubdirectory("decision-state-");
        try { test(Path.Combine(directory.FullName, "state.json")); }
        finally { directory.Delete(true); }
    }

    private static void StalePause() => WithPath(path =>
    {
        var clock = new TestClock();
        var e = new DecisionEngine(Catalog, Person, checkpoint: s => DecisionFiles.Save(path, s), clock: clock);
        e.OpenDay(Day, Required);
        var ticket = e.Next(Required).Ticket!;
        e.Report(ticket, Outcome.Yielded, 4);
        var stale = DecisionFiles.Load(path, Person.Id);
        e.CancelPaused(stale.Day!.Paused["repair"], "operator");
        Check(e.State.Sequence == stale.Sequence);
        var backup = File.ReadAllText(path + ".bak");
        Throws<InvalidDataException>(() => DecisionFiles.Save(path, stale));
        Check(backup == File.ReadAllText(path + ".bak"));
        var restored = new DecisionEngine(Catalog, DecisionFiles.Load(path, Person.Id), clock: clock);
        clock.Advance(599);
        Check(restored.Next(Required).Kind == DecisionKind.Blocked);
        clock.Advance(1);
        Check(restored.Next(Required).Ticket!.WorkId != ticket.WorkId);
    });

    private static void ConflictingSave() => WithPath(path =>
    {
        var e = new DecisionEngine(Catalog, Person, checkpoint: s => DecisionFiles.Save(path, s));
        e.OpenDay(Day, Required);
        var ticket = e.Next(Required).Ticket!;
        var alternative = new DecisionEngine(Catalog, e.State);
        alternative.Report(ticket, Outcome.Failed, 4);
        e.Report(ticket, Outcome.Completed, 4);
        var backup = File.ReadAllText(path + ".bak");
        var primary = File.ReadAllText(path);
        DecisionFiles.Save(path, DecisionFiles.Load(path, Person.Id));
        Throws<InvalidDataException>(() => DecisionFiles.Save(path, alternative.State));
        Check(primary == File.ReadAllText(path) && backup == File.ReadAllText(path + ".bak"));
    });

    private static void RevisionMigration() => WithPath(path =>
    {
        var logs = new List<DecisionEvent>();
        var e = new DecisionEngine(Catalog, Person, logs.Add);
        e.OpenDay(Day, Required);
        var t = e.Next(Required).Ticket!;
        var prior = e.State.Revision;
        e.Report(t, Outcome.Running, 0);
        Check(e.State.Revision == prior && prior == 2);
        e.Report(t, Outcome.Confirming, 5);
        Check(e.State.Revision == prior + 1 && e.State.Sequence == 1);
        var old = JsonNode.Parse(DecisionFiles.Encode(e.State))!.AsObject();
        old.Remove("Revision");
        Throws<InvalidDataException>(() => DecisionFiles.Decode(old.ToJsonString()));
        old.Remove("Checksum");
        old["Version"] = 4;
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        old["Checksum"] = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(old, options)));
        var json = old.ToJsonString(options);
        File.WriteAllText(path, json);
        var restored = DecisionFiles.Load(path, Person.Id, logs.Add);
        Check(restored.Version == 5 && restored.Revision == restored.Sequence);
        Check(logs.Single(x => x.Name == "checkpoint.loaded").Revision == restored.Revision);
        DecisionFiles.Save(path, restored);
        Check(File.ReadAllText(path + ".bak") == json && JsonNode.Parse(File.ReadAllText(path))!["Version"]!.GetValue<int>() == 5);
        var next = new DecisionEngine(Catalog, restored, logs.Add, s => DecisionFiles.Save(path, s));
        next.Report(t, Outcome.Completed, 9);
        Check(next.State.Revision == restored.Revision + 1 && next.State.Day!.SpentMinutes == 9);
        Check(logs.Last().Revision == next.State.Revision);
        Throws<InvalidDataException>(() => DecisionFiles.Save(path, restored));
        Throws<InvalidDataException>(() => DecisionFiles.Encode(restored with { Revision = -1 }));
    });

    private static void PendingWrite()
    {
        bool fail = false;
        var repair = Catalog.Find("repair")!;
        var other = repair with { Id = "other" };
        var e = new DecisionEngine(new ActivityCatalog([repair, other]), Person,
            checkpoint: _ => { if (fail) throw new IOException(); });
        e.OpenDay(Day, Required);
        e.Report(e.Next(Required).Ticket!, Outcome.Yielded, 1);
        var paused = e.State.Day!.Paused["repair"];
        var t = e.Next(new Situation { Required = ["other"] }).Ticket!;
        fail = true;
        Throws<IOException>(() => e.Report(t, Outcome.Completed, 5));
        fail = false;
        Throws<InvalidOperationException>(() => e.CancelPaused(paused, "withdrawn"));
        e.Report(t, Outcome.Completed, 5);
        e.CancelPaused(paused, "withdrawn");
        Check(e.State.Day!.Paused.IsEmpty && e.State.RetryAfter.ContainsKey("repair"));
    }

    private static void TerminalConflict()
    {
        foreach (var before in new[] { Outcome.Running, Outcome.Confirming })
        foreach (var final in new[] { Outcome.Completed, Outcome.Failed })
        {
            bool fail = false;
            var events = new List<DecisionEvent>();
            var e = new DecisionEngine(Catalog, Person, events.Add, _ => { if (fail) throw new IOException(); });
            e.OpenDay(Day, Required);
            var t = e.Next(Required).Ticket!;
            e.Report(t, before, 4);
            fail = true;
            Throws<IOException>(() => e.Report(t, final, 12));
            var opposite = final == Outcome.Completed ? Outcome.Failed : Outcome.Completed;
            fail = false;
            Throws<InvalidOperationException>(() => e.Report(t, opposite, 4));
            Throws<InvalidOperationException>(() => e.Report(t, opposite, 12));
            Throws<InvalidOperationException>(() => e.Report(t, final, 13));
            Throws<InvalidOperationException>(() => e.Report(t, Outcome.Confirming, 12));
            Check(e.RequiresReconciliation && e.Next(Required).Kind == DecisionKind.Wait);
            Check(e.State.Day!.SpentMinutes == 4);
            e.Report(t, final, 12);
            Check(!e.RequiresReconciliation && e.State.Lifetime["repair"] == new History(12, final == Outcome.Completed ? 1 : 0));
            Check(events.Any(x => x.Name == "decision.reject" && x.Reason == "conflicting_result"));
            Check(events.Any(x => x.Name == "result.unsaved" && x.Reason == final.ToString() && x.ElapsedMinutes == 12));
        }
    }

    private static void ConfirmationProgress()
    {
        bool fail = false;
        var e = new DecisionEngine(Catalog, Person, checkpoint: _ => { if (fail) throw new IOException(); });
        e.OpenDay(Day, Required);
        var t = e.Next(Required).Ticket!;
        fail = true;
        Throws<IOException>(() => e.Report(t, Outcome.Confirming, 10));
        fail = false;
        Throws<InvalidOperationException>(() => e.Report(t, Outcome.Failed, 4));
        e.Report(t, Outcome.Completed, 11);
        Check(e.State.Day!.SpentMinutes == 11);
    }

    private static void AmbiguousWrite() => WithPath(path =>
    {
        var clock = new TestClock();
        bool fail = false;
        var e = new DecisionEngine(Catalog, Person, checkpoint: s =>
        {
            DecisionFiles.Save(path, s);
            if (fail) throw new IOException("after commit");
        }, clock: clock);
        e.OpenDay(Day, Required);
        var t = e.Next(Required).Ticket!;
        fail = true;
        Throws<IOException>(() => e.Report(t, Outcome.Failed, 2));
        var expected = DecisionFiles.Load(path, Person.Id).RetryAfter["repair"];
        clock.Advance(120);
        fail = false;
        e.Report(t, Outcome.Failed, 2);
        Check(e.State.RetryAfter["repair"] == expected);
        Check(DecisionFiles.Load(path, Person.Id).RetryAfter["repair"] == expected);
        Check(DecisionFiles.Load(path + ".bak", Person.Id).Day!.Pending?.Ticket == t);
    });

    private static void AmbiguousPause() => WithPath(path =>
    {
        var clock = new TestClock();
        var logs = new List<DecisionEvent>();
        bool fail = false;
        var e = new DecisionEngine(Catalog, Person, logs.Add, checkpoint: s =>
        {
            DecisionFiles.Save(path, s);
            if (fail) throw new IOException("after commit");
        }, clock: clock);
        e.OpenDay(Day, Required);
        e.Report(e.Next(Required).Ticket!, Outcome.Yielded, 3);
        var paused = e.State.Day!.Paused["repair"];
        fail = true;
        Throws<IOException>(() => e.CancelPaused(paused, "withdrawn"));
        Check(logs.Single(x => x.Name == "checkpoint.failed").Ticket == paused);
        var expected = DecisionFiles.Load(path, Person.Id).RetryAfter["repair"];
        clock.Advance(120);
        fail = false;
        e.CancelPaused(paused, "withdrawn");
        Check(e.State.RetryAfter["repair"] == expected);
        Check(DecisionFiles.Load(path + ".bak", Person.Id).Day!.Paused["repair"] == paused);
        clock.Advance(480);
        Check(e.Next(Required).Kind == DecisionKind.Start);
    });

    private static void ChainedFailure()
    {
        foreach (var final in new[] { Outcome.Completed, Outcome.Failed })
        {
            var clock = new TestClock();
            var logs = new List<DecisionEvent>();
            bool fail = false;
            var catalog = new ActivityCatalog([Catalog.Find("repair")! with { Repeatable = false }]);
            var e = new DecisionEngine(catalog, Person, logs.Add, _ => { if (fail) throw new IOException(); }, clock);
            e.OpenDay(Day, Required);
            var t = e.Next(Required).Ticket!;
            e.Report(t, Outcome.Running, 4);
            fail = true;
            Throws<IOException>(() => e.Report(t, Outcome.Confirming, 10));
            for (int i = 0; i < 3; i++)
                Throws<IOException>(() => e.Report(t, final, 12));
            Check(e.State.Day!.SpentMinutes == 4 && e.Next(Required).Kind == DecisionKind.Wait);
            fail = false;
            var opposite = final == Outcome.Completed ? Outcome.Failed : Outcome.Completed;
            foreach (var (status, minutes) in new[] { (opposite, 10), (opposite, 12), (final, 10), (final, 13), (Outcome.Confirming, 10) })
                Throws<InvalidOperationException>(() => e.Report(t, status, minutes));
            clock.Advance(599);
            e.Report(t, final, 12);
            Check(e.State.Day!.SpentMinutes == 12 && !e.RequiresReconciliation);
            Check(e.State.Lifetime["repair"] == new History(12, final == Outcome.Completed ? 1 : 0));
            Check(logs.Any(x => x.Name == "result.unsaved" && x.Reason == final.ToString() && x.ElapsedMinutes == 12));
            Check(logs.Single(x => x.Name == "recovery.recorded").Reason == final.ToString());
            Check(e.Next(Required).Kind == DecisionKind.Blocked);
            clock.Advance(1);
            Check(e.Next(Required).Kind == (final == Outcome.Failed ? DecisionKind.Start : DecisionKind.Blocked));
        }
    }

    private static void ProgressBeforeResult() => WithPath(path =>
    {
        bool fail = false;
        var e = new DecisionEngine(Catalog, Person, checkpoint: state =>
        {
            DecisionFiles.Save(path, state);
            if (fail) throw new IOException("after replace");
        });
        e.OpenDay(Day, Required);
        var t = e.Next(Required).Ticket!;
        fail = true;
        Throws<IOException>(() => e.Report(t, Outcome.Running, 5));
        fail = false;
        e.Report(t, Outcome.Completed, 6);
        var current = DecisionFiles.Load(path, Person.Id);
        var previous = DecisionFiles.Load(path + ".bak", Person.Id);
        Check(previous.Day!.Pending!.ElapsedMinutes == 5 && previous.Revision + 1 == current.Revision);
        Check(current.Lifetime["repair"] == new History(6, 1) && current.Day!.Pending is null);
    });

    private static void PartialRecovery() => WithPath(path =>
    {
        var events = new List<DecisionEvent>();
        bool lockConfirmation = false, failAfterCompletion = false;
        var e = new DecisionEngine(Catalog, Person, events.Add, s =>
        {
            if (lockConfirmation) throw new IOException("cannot write confirmation");
            DecisionFiles.Save(path, s);
            if (failAfterCompletion && s.Day!.Pending is null) throw new IOException("completion saved");
        }, new TestClock());
        e.OpenDay(Day, Required);
        var t = e.Next(Required).Ticket!;
        lockConfirmation = true;
        Throws<IOException>(() => e.Report(t, Outcome.Confirming, 10));
        for (int i = 0; i < 10; i++) Check(e.Next(Required).Reason == "await_reconciliation");
        lockConfirmation = false;
        failAfterCompletion = true;
        Throws<IOException>(() => e.Report(t, Outcome.Completed, 12));
        Check(e.State.Day!.Pending!.Status == Outcome.Confirming && e.State.Day!.SpentMinutes == 10);
        Check(DecisionFiles.Load(path, Person.Id).Day!.SpentMinutes == 12);
        for (int i = 0; i < 10; i++) Check(e.Next(Required).Reason == "await_reconciliation");
        Check(!events.Any(x => x.Name is "decision.recovered" or "recovery.recorded"));
        failAfterCompletion = false;
        Throws<InvalidOperationException>(() => e.Report(t, Outcome.Failed, 12));
        e.Report(t, Outcome.Completed, 12);
        Check(events.Single(x => x.Name == "decision.recovered").SuppressedPolls == 19);
        Check(events.Single(x => x.Name == "recovery.recorded").ElapsedMinutes == 12);
        Check(e.State.Lifetime["repair"] == new History(12, 1));
    });

    private static void RestoredGuard()
    {
        var repair = Catalog.Find("repair")!;
        var catalog = new ActivityCatalog([repair, repair with { Id = "other" }]);
        var original = new DecisionEngine(catalog, Person);
        original.OpenDay(Day, Required);
        original.Report(original.Next(Required).Ticket!, Outcome.Yielded, 3);
        var a = original.State.Day!.Paused["repair"];
        var b = original.Next(new Situation { Required = ["other"] }).Ticket!;
        bool fail = true;
        var e = new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(original.State)),
            checkpoint: _ => { if (fail) throw new IOException(); });
        Throws<IOException>(() => e.CancelPaused(a, "retire"));
        fail = false;
        Throws<InvalidOperationException>(() => e.Report(b, Outcome.Cancelled, 2));
        e.CancelPaused(a, "retry");
        Check(e.RequiresReconciliation && e.Next(Required).Kind == DecisionKind.Wait);
        Throws<InvalidOperationException>(() => e.Report(b, Outcome.Yielded, 2));
        e.Report(b, Outcome.Completed, 2);
        Check(!e.RequiresReconciliation && e.State.Day!.SpentMinutes == 5);
    }

    private static void CancellationBeforeResult()
    {
        foreach (bool repeatFault in new[] { false, true })
        WithPath(path =>
        {
            var clock = new TestClock();
            bool fail = false;
            var repair = Catalog.Find("repair")!;
            var catalog = new ActivityCatalog([repair, repair with { Id = "other" }]);
            var log = new List<DecisionEvent>();
            var e = new DecisionEngine(catalog, Person, log.Add, s =>
            {
                DecisionFiles.Save(path, s);
                if (fail) throw new IOException("after replace");
            }, clock);
            e.OpenDay(Day, Required);
            e.Report(e.Next(Required).Ticket!, Outcome.Yielded, 3);
            var a = e.State.Day!.Paused["repair"];
            var b = e.Next(new Situation { Required = ["other"] }).Ticket!;
            fail = true;
            Throws<IOException>(() => e.CancelPaused(a, "withdrawn"));
            var cancelled = DecisionFiles.Load(path, Person.Id);
            clock.Advance(100);
            if (repeatFault)
            {
                Throws<IOException>(() => e.Report(b, Outcome.Completed, 12));
                Throws<InvalidOperationException>(() => e.Report(b, Outcome.Failed, 12));
            }
            fail = false;
            if (repeatFault) e.CancelPaused(a, "retry");
            e.Report(b, Outcome.Completed, 12);
            var current = DecisionFiles.Load(path, Person.Id);
            Check(current.Revision == cancelled.Revision + 1 && current.Day!.Paused.IsEmpty && current.Day.Pending is null);
            Check(current.RetryAfter["repair"] == cancelled.RetryAfter["repair"] && current.Day!.SpentMinutes == 15);
            Check(current.Lifetime["other"] == new History(12, 1));
            Check(log.Single(x => x.Name == "result.Cancelled").Ticket == a);
            Check(log.Single(x => x.Name == "result.Completed").Ticket == b && !e.RequiresReconciliation);
        });
    }

    private static void CancellationBeforeDecision()
    {
        foreach (bool rollover in new[] { false, true })
        {
            var clock = new TestClock();
            bool fail = false;
            var e = new DecisionEngine(Catalog, Person, checkpoint: _ => { if (fail) throw new IOException(); }, clock: clock);
            e.OpenDay(Day, Required);
            e.Report(e.Next(Required).Ticket!, Outcome.Yielded, 3);
            fail = true;
            Throws<IOException>(() => e.CancelPaused(e.State.Day!.Paused["repair"], "retired"));
            fail = false;
            if (rollover) e.OpenDay(Day.AddDays(1), Required);
            Check(e.Next(Required).Kind == DecisionKind.Blocked && e.State.Day!.Paused.IsEmpty);
        }
    }

    private static void ProgressBacklog()
    {
        var attempts = new List<PlannerState>();
        bool fail = false;
        var e = new DecisionEngine(Catalog, Person, checkpoint: s =>
        {
            attempts.Add(s);
            if (fail) throw new IOException();
        });
        e.OpenDay(Day, Required);
        var t = e.Next(Required).Ticket!;
        attempts.Clear();
        fail = true;
        for (int i = 1; i <= 100; i++)
            Throws<IOException>(() => e.Report(t, i <= 50 ? Outcome.Running : Outcome.Confirming, i));
        Check(attempts.All(s => s.Revision == 3 && s.Day!.SpentMinutes == 1));
        fail = false;
        attempts.Clear();
        e.Report(t, Outcome.Completed, 101);
        Check(attempts.Count <= 4 && attempts[0].Day!.SpentMinutes == 1);
        Check(attempts.Any(s => s.Day!.Pending is { Status: Outcome.Confirming, ElapsedMinutes: 100 }));
        Check(e.State.Lifetime["repair"] == new History(101, 1));
    }

    private static void LostYield()
    {
        bool fail = false;
        var e = new DecisionEngine(Catalog, Person, checkpoint: _ => { if (fail) throw new IOException(); });
        e.OpenDay(Day, Required);
        var t = e.Next(Required).Ticket!;
        fail = true;
        Throws<IOException>(() => e.Report(t, Outcome.Yielded, 3));
        fail = false;
        Throws<InvalidOperationException>(() => e.Report(t, Outcome.Cancelled, 3));
        e.Report(t, Outcome.Yielded, 3);
        Check(e.State.Day!.Paused["repair"].ElapsedMinutes == 3);
    }

    private static void RejectedTickets() => WithPath(path =>
    {
        using (var sink = new DecisionLog(path))
        {
            var e = new DecisionEngine(Catalog, Person, sink.Write, clock: new TestClock());
            e.OpenDay(Day, Required);
            var old = new List<Ticket>();
            for (int i = 0; i < 2; i++)
            {
                var t = e.Next(Required).Ticket!;
                old.Add(t);
                e.Report(t, Outcome.Completed, 2);
            }
            var current = e.Next(Required).Ticket!;
            foreach (var stale in old)
                for (int i = 0; i < 3; i++)
                    Throws<InvalidOperationException>(() => e.Report(stale, Outcome.Completed, 3));
            Throws<InvalidOperationException>(() => e.CancelPaused(old[0], "stale"));
            e.Report(current, Outcome.Completed, 3);
            Check(e.State.Day!.SpentMinutes == 7);
        }
        var rejected = File.ReadLines(path).Select(x => JsonSerializer.Deserialize<DecisionEvent>(x)!)
            .Where(x => x.Name.StartsWith("decision.reject", StringComparison.Ordinal)).ToArray();
        Check(rejected.Select(x => x.Ticket!.DispatchId).SequenceEqual(new long[] { 1, 1, 2, 2, 1 }));
        Check(rejected.Select(x => x.SuppressedPolls).SequenceEqual(new[] { 0, 2, 0, 2, 0 }));
        Check(rejected.All(x => x.Sequence == 3) && rejected.Last().Reason == "unexpected_paused_ticket");
    });

    private static void BrokenStrings() => WithPath(path =>
    {
        var events = new List<DecisionEvent>();
        var json = DecisionFiles.Encode(new PlannerState(Person));
        File.WriteAllText(path + ".bak", json);
        foreach (var damaged in new[] {
            json.Replace("\"Checksum\":\"", "\"Checksum\":\"\\uDE01"),
            json.Replace("\"Profile\"", "\"Pr\\uD800ofile\"") })
        {
            events.Clear();
            File.WriteAllText(path, damaged);
            Throws<InvalidDataException>(() => DecisionFiles.Load(path, Person.Id, events.Add));
            Check(events.Single(x => x.Name == "checkpoint.backup").Reason == "available");
            Check(events.Single(x => x.Name == "checkpoint.rejected").Reason.Length > 0);
        }
        File.Copy(path, path + ".bak", true);
        File.WriteAllText(path, "{}");
        events.Clear();
        var error = Throws<InvalidDataException>(() => DecisionFiles.Load(path, Person.Id, events.Add));
        Check(error.Message.Contains("Version") && events.Single(x => x.Name == "checkpoint.backup").Reason == "unusable");
    });

    private static void DaySummary()
    {
        foreach (var outcome in new[] { Outcome.Completed, Outcome.Failed })
        {
            var clock = new TestClock();
            var log = new List<DecisionEvent>();
            var e = new DecisionEngine(Catalog, Person, log.Add, clock: clock);
            e.OpenDay(Day, Required);
            e.Report(e.Next(Required).Ticket!, outcome, outcome == Outcome.Completed ? 80 : 1);
            log.Clear();
            for (int i = 0; i < 100; i++)
                e.Next(outcome == Outcome.Completed ? new() : Required);
            e.OpenDay(Day.AddDays(1), Required);
            var summary = log.Single(x => x.Name == "decision.hold_summary");
            Check(summary.SuppressedPolls == 99 && summary.Date == Day && !log.Any(x => x.Name == "decision.recovered"));
            if (outcome == Outcome.Failed)
            {
                Check(e.Next(Required).Kind == DecisionKind.Blocked);
                Check(log.Last().Date == Day.AddDays(1) && log.Last().SuppressedPolls == 0);
                Check(summary.Candidates!.Single().Reason == "retry_delay");
            }
        }
    }

    private static void ProgressPolling()
    {
        var log = new List<DecisionEvent>();
        var e = new DecisionEngine(Catalog, Person, log.Add, clock: new TestClock());
        e.OpenDay(Day, Required);
        var t = e.Next(Required).Ticket!;
        for (int i = 1; i <= 50; i++)
        {
            Throws<InvalidOperationException>(() => e.OpenDay(Day.AddDays(1), Required));
            e.Report(t, i < 20 ? Outcome.Running : Outcome.Confirming, i);
        }
        Check(log.Count(x => x.Name == "decision.reject") == 1);
        e.Report(t, Outcome.Completed, 51);
        Check(log.Single(x => x.Name == "decision.reject_summary") is { SuppressedPolls: 49, Reason: "day_change_blocked" });
    }
}
