using System.Collections.Immutable;
using System.Text.Json.Nodes;
using DecisionPlanning;

internal static class RecoveryTests
{
    private static readonly DateOnly Date = new(2026, 12, 23);
    private static readonly Persona User = Persona.Generate("review", 12) with { MinDailyMinutes = 100, MaxDailyMinutes = 100 };
    private static readonly ActivitySpec Walk = new("walk", "leisure", "walk",
        ImmutableDictionary<string, int>.Empty.Add("exploration", 1), 20, 20);
    private static readonly ActivitySpec Repair = Walk with { Id = "repair", Priority = Priority.Maintenance };
    private static readonly Situation Needed = new() { Required = ["repair"] };

    public static (string, Action)[] Cases() =>
    [
        ("missing date cannot reset daily limits", MissingDate),
        ("missing cooldown or suppression cannot re-enable a job", MissingProtection),
        ("paused and confirming elapsed must match the ledger", Elapsed),
        ("elapsed integrity after retries, repeats and rollover", Repeated),
        ("no longer required Finish releases the day", Obsolete),
        ("disabled Finish releases other jobs, active confirmation stays locked", Disabled),
        ("temporary veto retains Finish", TemporaryVeto),
        ("duplicate reports skip persistence and preserve progress logs", Duplicate),
        ("blocked polling logs first, changed, periodic and recovery", Polling),
        ("real JSONL contains rejected field, duplicates and recovery", FileLog),
        ("v2 repeat migration preserves the closed balance", LegacyRepeat),
        ("failed invalidation checkpoint retains the paused ticket", FailedInvalidation),
        ("lost confirmation write fences cancel before and after reboot", LostConfirmation),
        ("failed final result save requires reconciliation until retry succeeds", LostTerminalResult),
        ("v3 running restores require verification and retain accounting checks", LegacyRunning),
        ("repeat limit change releases Finish without restarting it", RepeatChange),
        ("valid-looking date and cooldown changes rejected", Integrity),
        ("previous valid file preserved, never implicitly replayed", Backup),
        ("day-change rejection and blocker summaries keep original cause", Attribution)
    ];

    private static DecisionEngine Start(ActivitySpec spec)
    {
        var engine = new DecisionEngine(new ActivityCatalog([spec]), User);
        engine.OpenDay(Date, new());
        return engine;
    }

    private static void Rejected<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    private static void LostConfirmation()
    {
        var folder = Directory.CreateTempSubdirectory("decision-write-fault-");
        try
        {
            var path = Path.Combine(folder.FullName, "state.json");
            var clock = new TestClock();
            var events = new List<DecisionEvent>();
            var catalog = new ActivityCatalog([Repair]);
            bool inject = false;
            void Save(PlannerState state)
            {
                if (inject) throw new IOException("write failed");
                DecisionFiles.Save(path, state);
            }
            var e = new DecisionEngine(catalog, User, events.Add, Save, clock);
            e.OpenDay(Date, Needed);
            var t = e.Next(Needed).Ticket!;
            var previous = File.ReadAllText(path + ".bak");
            // Windows denies replacing a file opened without delete sharing.
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                inject = !OperatingSystem.IsWindows();
                try { e.Report(t, Outcome.Confirming, 2); throw new Exception("Expected failed save"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            inject = false;
            Check(events.Any(x => x.Name == "checkpoint.failed"));
            Check(File.ReadAllText(path + ".bak") == previous);
            Check(!folder.EnumerateFiles("*.tmp").Any());
            var restarted = new DecisionEngine(catalog, DecisionFiles.Load(path, User.Id), events.Add, Save, clock);
            foreach (var engine in new[] { e, restarted })
            {
                Rejected<InvalidOperationException>(() => engine.Report(t, Outcome.Cancelled, 2));
                Rejected<InvalidOperationException>(() => engine.Report(t, Outcome.Yielded, 2));
                Rejected<InvalidOperationException>(() => engine.Report(t, Outcome.Running, 2));
                Rejected<InvalidOperationException>(() => engine.OpenDay(Date.AddDays(1), Needed));
                clock.Advance(600);
                var wait = engine.Next(Needed);
                Check(wait.Kind == DecisionKind.Wait && wait.Reason == "await_reconciliation");
            }
            restarted.Report(t, Outcome.Confirming, 2);
            Check(!restarted.RequiresReconciliation && restarted.Next(Needed).Reason == "await_confirmation");
            Rejected<InvalidOperationException>(() => restarted.Report(t, Outcome.Cancelled, 2));
            restarted.Report(t, Outcome.Completed, 3);
            Check(DecisionFiles.Load(path, User.Id).Day!.SpentMinutes == 3);
            Check(events.Any(x => x.Name == "recovery.required" && x.Reason == "result_write_failed"));
            Check(events.Any(x => x.Name == "recovery.required" && x.Reason == "restored_dispatch"));
            Check(events.Single(x => x.Name == "recovery.recorded").Ticket == t);
        }
        finally { folder.Delete(true); }
    }

    private static void LostTerminalResult()
    {
        foreach (var outcome in new[] { Outcome.Completed, Outcome.Failed })
        {
            bool fail = false;
            var e = new DecisionEngine(new ActivityCatalog([Repair]), User,
                checkpoint: _ => { if (fail) throw new IOException("full"); });
            e.OpenDay(Date, Needed);
            var t = e.Next(Needed).Ticket!;
            e.Report(t, Outcome.Running, 1);
            fail = true;
            Rejected<IOException>(() => e.Report(t, outcome, 5));
            Check(e.RequiresReconciliation && e.State.Day!.SpentMinutes == 1);
            fail = false;
            Rejected<InvalidOperationException>(() => e.Report(t, Outcome.Cancelled, 5));
            e.Report(t, outcome, 5);
            Check(!e.RequiresReconciliation && e.State.Day!.Pending is null);
            Check(e.State.Lifetime[t.ActivityId] == new History(5, outcome == Outcome.Completed ? 1 : 0));
            Check(e.State.RetryAfter.ContainsKey(t.ActivityId) == (outcome == Outcome.Failed));
        }
    }

    private static void LegacyRunning()
    {
        var e = Start(Walk);
        var t = e.Next(new()).Ticket!;
        e.Report(t, Outcome.Running, 7);
        var old = JsonNode.Parse(DecisionFiles.Encode(e.State))!.AsObject();
        old.Remove("Checksum");
        old.Remove("Revision");
        old["Version"] = 3;
        var restored = new DecisionEngine(new ActivityCatalog([Walk]), DecisionFiles.Decode(old.ToJsonString()));
        Check(restored.RequiresReconciliation && restored.Next(new()).Ticket is null);
        Rejected<InvalidOperationException>(() => restored.Report(t, Outcome.Cancelled, 7));
        restored.Report(t, Outcome.Completed, 9);
        var upgraded = JsonNode.Parse(DecisionFiles.Encode(restored.State))!;
        Check(upgraded["Version"]!.GetValue<int>() == 5 && upgraded["Checksum"] is not null);
        Check(restored.State.Day!.SpentMinutes == 9);
        old["Day"]!["Pending"]!["ElapsedMinutes"] = 6;
        Rejected<InvalidDataException>(() => DecisionFiles.Decode(old.ToJsonString()));
    }

    private static void RepeatChange()
    {
        foreach (bool direct in new[] { true, false })
        {
            var original = Walk with { DayEnd = DayEndPolicy.Finish };
            var e = Start(original);
            e.Report(e.Next(new()).Ticket!, Outcome.Completed, 20);
            e.Report(e.Next(new()).Ticket!, Outcome.Yielded, 3);
            var catalog = new ActivityCatalog([original with { Repeatable = false }, Walk with { Id = "other" }]);
            var log = new List<DecisionEvent>();
            e = new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(e.State)), log.Add);
            if (!direct)
            {
                var next = e.Next(new()).Ticket!;
                Check(next.ActivityId == "other" && e.State.Day!.Paused.IsEmpty);
                e.Report(next, Outcome.Completed, 5);
                DecisionFiles.Decode(DecisionFiles.Encode(e.State));
            }
            e.OpenDay(Date.AddDays(1), new());
            Check(log.Count(x => x.Reason == "repeat_limit_changed") == 1);
            Check(e.State.Lifetime["walk"] == new History(23, 1));
        }
    }

    private static void Integrity()
    {
        var e = Start(Repair);
        e.Report(e.Next(Needed).Ticket!, Outcome.Completed, 20);
        e.Report(e.Next(Needed).Ticket!, Outcome.Failed, 3);
        RejectCorruption(e.State, n => n["RetryAfter"]!.AsObject().Remove("repair"));
        e.OpenDay(Date.AddDays(1), Needed);
        RejectCorruption(e.State, n => n["RetryAfter"]!.AsObject().Remove("repair"));
        RejectCorruption(e.State, n => n["RetryAfter"]!["repair"] = DateTimeOffset.UnixEpoch);
        var once = Start(Walk with { Repeatable = false });
        once.Report(once.Next(new()).Ticket!, Outcome.Completed, 20);
        RejectCorruption(once.State, n => n["Day"]!["Date"] = "2026-12-22");
        RejectCorruption(once.State, n => n.AsObject().Remove("Checksum"));
        RejectCorruption(once.State, n => n["Version"] = 3);
    }

    private static void Backup()
    {
        var folder = Directory.CreateTempSubdirectory("decision-backup-");
        try
        {
            var path = Path.Combine(folder.FullName, "state.json");
            var log = new List<DecisionEvent>();
            var e = Start(Walk);
            DecisionFiles.Save(path, e.State);
            var t = e.Next(new()).Ticket!;
            DecisionFiles.Save(path, e.State);
            e.Report(t, Outcome.Confirming, 2);
            DecisionFiles.Save(path, e.State);
            var previous = File.ReadAllText(path + ".bak");
            Check(DecisionFiles.Decode(previous).Day!.Pending!.Status == Outcome.Running);
            File.WriteAllText(path, "{}");
            Rejected<InvalidDataException>(() => DecisionFiles.Load(path, User.Id, log.Add));
            Check(log.Any(x => x.Name == "checkpoint.backup" && x.Reason == "available"));
            Rejected<InvalidDataException>(() => DecisionFiles.Save(path, e.State));
            Check(File.ReadAllText(path + ".bak") == previous);
            File.Delete(path);
            Rejected<InvalidDataException>(() => DecisionFiles.Save(path, e.State));
        }
        finally { folder.Delete(true); }
    }

    private static void Attribution()
    {
        var log = new List<DecisionEvent>();
        var clock = new TestClock();
        var e = new DecisionEngine(new ActivityCatalog([Repair]), User, log.Add, clock: clock);
        e.OpenDay(Date, Needed);
        var t = e.Next(Needed).Ticket!;
        e.Report(t, Outcome.Confirming, 2);
        for (int i = 0; i < 100; i++)
            Rejected<InvalidOperationException>(() => e.OpenDay(Date.AddDays(1), Needed));
        Check(log.Count(x => x.Name == "decision.reject") == 1);
        clock.Advance(60);
        Rejected<InvalidOperationException>(() => e.OpenDay(Date.AddDays(1), Needed));
        Check(log.Last().Reason == "day_change_blocked" && log.Last().SuppressedPolls == 99);
        Rejected<InvalidOperationException>(() => e.OpenDay(Date.AddDays(1), Needed));
        Rejected<InvalidOperationException>(() => e.Report(t, Outcome.Cancelled, 2));
        Check(log.Single(x => x.Name == "decision.reject_summary") is { Reason: "day_change_blocked", SuppressedPolls: 1 });
        Check(log.Last() is { Reason: "confirmation_required", SuppressedPolls: 0 });
        e.Report(t, Outcome.Failed, 3);
        for (int i = 0; i < 10; i++) e.Next(Needed);
        e.Next(Needed with { Blocked = ImmutableDictionary<string, string>.Empty.Add("repair", "closed") });
        Check(log.Last().SuppressedPolls == 0 && log.Last().Candidates!.Single().Reason == "blocked:closed");
        Check(log.Any(x => x.SuppressedPolls == 9 && x.Candidates?.Single().Reason == "retry_delay"));
    }

    private static void Check(bool value)
    {
        if (!value) throw new Exception("Recovery assertion failed.");
    }

    private static void RejectCorruption(PlannerState state, Action<JsonNode> change)
    {
        var node = JsonNode.Parse(DecisionFiles.Encode(state))!;
        change(node);
        try { DecisionFiles.Decode(node.ToJsonString()); }
        catch (InvalidDataException) { return; }
        throw new Exception("Invalid checkpoint accepted.");
    }

    private static void MissingDate()
    {
        var e = Start(Walk with { Repeatable = false });
        e.Report(e.Next(new()).Ticket!, Outcome.Completed, 20);
        RejectCorruption(e.State, n => n["Day"]!.AsObject().Remove("Date"));
        RejectCorruption(e.State, n => n["Day"]!["Date"] = "0001-01-01");
    }

    private static void MissingProtection()
    {
        var e = Start(Repair);
        e.Report(e.Next(Needed).Ticket!, Outcome.Failed, 0);
        RejectCorruption(e.State, n => n.AsObject().Remove("RetryAfter"));
        RejectCorruption(e.State, n => n["RetryAfter"]!.AsObject().Remove("repair"));
        var ordinary = Start(Walk);
        ordinary.Report(ordinary.Next(new()).Ticket!, Outcome.Cancelled, 0);
        RejectCorruption(ordinary.State, n => n["Day"]!["Usage"]!["walk"]!.AsObject().Remove("Suppressed"));
    }

    private static void Elapsed()
    {
        foreach (var outcome in new[] { Outcome.Yielded, Outcome.Confirming, Outcome.Running })
        {
            var e = Start(Walk);
            e.Report(e.Next(new()).Ticket!, outcome, 10);
            RejectCorruption(e.State, n =>
            {
                var d = n["Day"]!;
                var ticket = outcome == Outcome.Yielded ? d["Paused"]!["walk"]! : d["Pending"]!;
                ticket["ElapsedMinutes"] = 1;
            });
            RejectCorruption(e.State, n => n["Lifetime"]!["walk"]!["Minutes"] = 9);
        }
    }

    private static void Repeated()
    {
        var spec = Walk with { DayEnd = DayEndPolicy.Resume };
        var e = Start(spec);
        e.Report(e.Next(new()).Ticket!, Outcome.Completed, 20);
        e.Report(e.Next(new()).Ticket!, Outcome.Yielded, 8);
        RejectCorruption(e.State, n => n["Day"]!["Paused"]!["walk"]!["ElapsedMinutes"] = 6);
        e.OpenDay(Date.AddDays(1), new());
        var task = e.Next(new()).Ticket!;
        e.Report(task, Outcome.Confirming, 13);
        RejectCorruption(e.State, n => n["Day"]!["Pending"]!["ElapsedMinutes"] = 9);
        e = new DecisionEngine(new ActivityCatalog([spec]), DecisionFiles.Decode(DecisionFiles.Encode(e.State)));
        e.Report(task, Outcome.Completed, 20);
        e.Report(e.Next(new()).Ticket!, Outcome.Yielded, 11);
        var loaded = DecisionFiles.Decode(DecisionFiles.Encode(e.State));
        Check(loaded.Day!.SpentMinutes == 23 && loaded.Lifetime["walk"].Minutes == 51);
    }

    private static void Obsolete()
    {
        foreach (bool openDirectly in new[] { true, false })
        {
            var events = new List<DecisionEvent>();
            var e = new DecisionEngine(new ActivityCatalog([Repair with { DayEnd = DayEndPolicy.Finish }, Walk]), User, events.Add);
            e.OpenDay(Date, Needed);
            e.Report(e.Next(Needed).Ticket!, Outcome.Yielded, 5);
            if (!openDirectly)
            {
                var next = e.Next(new()).Ticket!;
                Check(next.ActivityId == "walk" && e.State.Day!.Paused.IsEmpty);
                e.Report(next, Outcome.Completed, 20);
            }
            e.OpenDay(Date.AddDays(1), new());
            Check(events.Any(x => x.Reason == "not_required" && x.Ticket?.ActivityId == "repair"));
            Check(e.Next(Needed).Ticket?.ActivityId == "repair");
        }
    }

    private static void Disabled()
    {
        var spec = Walk with { DayEnd = DayEndPolicy.Finish };
        var catalog = new ActivityCatalog([spec with { Enabled = false }, Walk with { Id = "other" }]);
        foreach (var status in new[] { Outcome.Yielded, Outcome.Confirming })
        {
            var e = Start(spec);
            e.Report(e.Next(new()).Ticket!, status, 5);
            var events = new List<DecisionEvent>();
            e = new DecisionEngine(catalog, e.State, events.Add);
            if (status == Outcome.Confirming)
            {
                Check(e.Next(new()).Kind == DecisionKind.Wait && e.State.Day!.Pending != null);
                continue;
            }
            Check(e.Next(new()).Ticket?.ActivityId == "other");
            Check(events.Any(x => x.Reason == "disabled" && x.Ticket?.ActivityId == "walk"));
            DecisionFiles.Decode(DecisionFiles.Encode(e.State));
        }
    }

    private static void TemporaryVeto()
    {
        var e = Start(Walk with { DayEnd = DayEndPolicy.Finish });
        var first = e.Next(new()).Ticket!;
        e.Report(first, Outcome.Yielded, 3);
        Check(e.Next(new() { Blocked = ImmutableDictionary<string, string>.Empty.Add("walk", "temporary") }).Kind == DecisionKind.Blocked);
        Check(e.Next(new()).Ticket?.WorkId == first.WorkId);
    }

    private static void Duplicate()
    {
        int saves = 0;
        var events = new List<DecisionEvent>();
        var e = new DecisionEngine(new ActivityCatalog([Walk]), User, events.Add, _ => saves++);
        e.OpenDay(Date, new());
        var t = e.Next(new()).Ticket!;
        foreach (var status in new[] { Outcome.Running, Outcome.Confirming })
        {
            int minute = status == Outcome.Running ? 2 : 3;
            e.Report(t, status, minute);
            var before = saves;
            events.Clear();
            for (int i = 0; i < 100; i++)
            {
                e.Report(t, status, minute);
                Check(e.Next(new()).Kind == DecisionKind.Wait);
            }
            Check(saves == before && events.Count == 1 && events.Single().Name == "decision.Wait");
            e.Report(t, status, minute + 1);
            Check(saves == before + 1 && events.Any(x => x.Name == "result." + status));
        }
        var saved = saves;
        e.Report(t, Outcome.Completed, 5);
        Check(saves == saved + 1 && e.State.Day!.SpentMinutes == 5);
    }

    private static void Polling()
    {
        var events = new List<DecisionEvent>();
        var clock = new TestClock();
        var e = new DecisionEngine(new ActivityCatalog([Repair with { RetryDelaySeconds = 120 }]), User, events.Add, clock: clock);
        e.OpenDay(Date, Needed);
        e.Report(e.Next(Needed).Ticket!, Outcome.Failed, 0);
        events.Clear();
        for (int i = 0; i < 100; i++) Check(e.Next(Needed).Kind == DecisionKind.Blocked);
        Check(events.Count == 1);
        clock.Advance(60);
        e.Next(Needed);
        Check(events.Count == 2 && events.Last().SuppressedPolls == 99);
        e.Next(Needed with { Blocked = ImmutableDictionary<string, string>.Empty.Add("repair", "shop_closed") });
        Check(events.Last().Candidates!.Any(x => x.Reason == "blocked:shop_closed"));
        clock.Advance(60);
        Check(e.Next(Needed).Kind == DecisionKind.Start);
        Check(events.Any(x => x.Name == "decision.recovered"));
    }

    private static void FileLog()
    {
        var folder = Directory.CreateTempSubdirectory("decision-log-");
        try
        {
            var path = Path.Combine(folder.FullName, "checkpoint.json");
            var trace = Path.Combine(folder.FullName, "events.jsonl");
            using (var sink = new DecisionLog(trace))
            {
                var e = new DecisionEngine(new ActivityCatalog([Walk]), User, sink.Write, s => DecisionFiles.Save(path, s));
                e.OpenDay(Date, new());
                var t = e.Next(new()).Ticket!;
                e.Report(t, Outcome.Confirming, 4, "await_receipt");
                for (int i = 0; i < 100; i++)
                {
                    e.Report(t, Outcome.Confirming, 4, "await_receipt");
                    e.Next(new());
                }
                e.Report(t, Outcome.Completed, 5);
                var json = JsonNode.Parse(File.ReadAllText(path))!;
                json["Day"]!.AsObject().Remove("Date");
                File.WriteAllText(path, json.ToJsonString());
                try { DecisionFiles.Load(path, User.Id, sink.Write); throw new Exception("Missing date accepted"); }
                catch (InvalidDataException) { }
                try { DecisionFiles.Load(path, User.Id, _ => throw new IOException("log failed")); throw new Exception("Bad data accepted"); }
                catch (InvalidDataException) { }
            }
            var events = File.ReadLines(trace).Select(line => JsonNode.Parse(line)!).ToArray();
            JsonNode Single(string name) => events.Single(e => e["Name"]!.GetValue<string>() == name);
            Check(Single("checkpoint.rejected")["Reason"]!.GetValue<string>().Contains("Date"));
            Check(Single("checkpoint.backup")["Reason"]!.GetValue<string>() == "available");
            Check(Single("decision.recovered")["SuppressedPolls"]!.GetValue<int>() == 99);
            Check(Single("result.Completed")["SkippedReports"]!.GetValue<int>() == 100);
            Check(Single("result.Confirming")["Reason"]!.GetValue<string>() == "await_receipt");
        }
        finally { folder.Delete(true); }
    }

    private static void LegacyRepeat()
    {
        var e = Start(Walk);
        e.Report(e.Next(new()).Ticket!, Outcome.Completed, 20);
        var t = e.Next(new()).Ticket!;
        e.Report(t, Outcome.Confirming, 5);
        var legacy = JsonNode.Parse(DecisionFiles.Encode(e.State))!;
        legacy["Version"] = 2;
        legacy.AsObject().Remove("Revision");
        legacy.AsObject().Remove("Checksum");
        legacy["Day"]!["Usage"]!["walk"]!.AsObject().Remove("ClosedMinutes");
        var migrated = DecisionFiles.Decode(legacy.ToJsonString());
        Check(migrated.Version == 5);
        e = new DecisionEngine(new ActivityCatalog([Walk]), migrated);
        e.Report(t, Outcome.Completed, 10);
        Check(DecisionFiles.Decode(DecisionFiles.Encode(e.State)).Day!.SpentMinutes == 30);
        RejectCorruption(e.State, n => n["Day"]!["Usage"]!["walk"]!.AsObject().Remove("ClosedMinutes"));
    }

    private static void FailedInvalidation()
    {
        var events = new List<DecisionEvent>();
        bool fail = false;
        var e = new DecisionEngine(new ActivityCatalog([Repair with { DayEnd = DayEndPolicy.Finish }, Walk]),
            User, events.Add, _ => { if (fail) throw new IOException("full"); });
        e.OpenDay(Date, Needed);
        e.Report(e.Next(Needed).Ticket!, Outcome.Yielded, 3);
        fail = true;
        try { e.Next(new()); throw new Exception("Checkpoint failure ignored."); }
        catch (IOException) { }
        Check(e.State.Day!.Paused.ContainsKey("repair") && !events.Any(x => x.Name == "paused.invalidated"));
        fail = false;
        Check(e.Next(new()).Ticket?.ActivityId == "walk");
        Check(events.Count(x => x.Name == "paused.invalidated") == 1);
    }
}
