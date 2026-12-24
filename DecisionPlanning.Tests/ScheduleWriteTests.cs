using System.Collections.Immutable;
using DecisionPlanning;

internal static class ScheduleWriteTests
{
    private static readonly DateOnly Day = new(2026, 12, 24);
    private static readonly Persona Person = Persona.Generate("schedule", 15) with { MinDailyMinutes = 80, MaxDailyMinutes = 80 };
    private static readonly ActivitySpec Job = new("work", "leisure", "shop",
        ImmutableDictionary<string, int>.Empty.Add("leisure", 1), 20, 20) { Repeatable = false };
    private static readonly ActivitySpec Safety = Job with { Id = "guard", Priority = Priority.Safety };
    private static readonly Situation Urgent = new() { Required = ["guard"] };
    private static readonly Situation Closed = new() { Blocked = ImmutableDictionary<string, string>.Empty.Add("work", "closed") };

    public static (string, Action)[] Cases() =>
    [
        ("an unissued dispatch yields to new safety demand without charging the original job", SafetyOverrides),
        ("a failed withdrawal cannot resurrect an obsolete dispatch", WithdrawalRetry),
        ("withdrawal intent survives failure of the first write", WithdrawalBeforeSave),
        ("a day change interrupted by a withdrawal cannot issue yesterday's work", InterruptedRollover),
        ("a withdrawn resume crossing midnight charges only newly worked minutes", CarriedAfterWithdrawal),
        ("a day change interrupted by a paused cancellation keeps the target date", CancelThenRollover),
        ("a later day supersedes a failed prior open only after the earlier write is resolved", LaterDay),
        ("a blocked resume preserves its original work and elapsed time", RecoveryOfPause),
        ("cooldown expiry does not redraw a still valid pending dispatch", CooldownExpiry),
        ("opening retries keep the original rollover and check live eligibility", OpeningRetry),
        ("first day save retries before selection and newer dates", InitialDay),
        ("an undelivered dispatch can be retired at rollover, restored Running stays locked", DayChange)
    ];

    private sealed class Store : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("decision-schedule-");
        public readonly List<DecisionEvent> Logs = [];
        public readonly TestClock Clock = new();
        public int Before, After;
        public string Path => System.IO.Path.Combine(_dir.FullName, "state.json");
        public PlannerState Read() => DecisionFiles.Load(Path, Person.Id);
        public DecisionEngine Engine(params ActivitySpec[] items) =>
            new(new ActivityCatalog(items), Person, Logs.Add, Save, Clock);

        private void Save(PlannerState state)
        {
            if (Before > 0) { Before--; throw new IOException("before"); }
            DecisionFiles.Save(Path, state);
            if (After > 0) { After--; throw new IOException("after"); }
        }
        public void Dispose() => _dir.Delete(true);
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Exception("Schedule recovery assertion failed.");
    }
    private static void Throws<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    private static void SafetyOverrides()
    {
        foreach (bool after in new[] { false, true })
        {
            using var store = new Store();
            var e = store.Engine(Job, Safety);
            e.OpenDay(Day, new());
            if (after) store.After = 1; else store.Before = 1;
            Throws<IOException>(() => e.Next(new()));
            Check(e.State.Day!.Pending is null && e.State.Sequence == 0);
            var t = e.Next(Urgent).Ticket!;
            Check(t.ActivityId == "guard" && !e.State.Day.Usage.ContainsKey("work"));
            Check(store.Read().Day!.Pending!.Ticket == t && e.Next(Urgent).Kind == DecisionKind.Wait);
            Check(store.Logs.Count(x => x.Name == "decision.Start") == 1);
            Check(store.Logs.Single(x => x.Name == "dispatch.withdrawn").Ticket?.ActivityId == "work");
            e.Report(t, Outcome.Completed, 3);
            var job = e.Next(new()).Ticket!;
            Check(job.ActivityId == "work" && e.State.Day!.Usage["work"].Starts == 1);
        }
    }

    private static void WithdrawalRetry()
    {
        using var store = new Store();
        bool failWithdrawal = false;
        var e = new DecisionEngine(new ActivityCatalog([Job, Safety]), Person, store.Logs.Add, s =>
        {
            DecisionFiles.Save(store.Path, s);
            if (s.Revision == 2 && !failWithdrawal || s.Revision == 3 && failWithdrawal) throw new IOException();
        });
        e.OpenDay(Day, new());
        Throws<IOException>(() => e.Next(new()));
        var stale = store.Read().Day!.Pending!.Ticket;
        failWithdrawal = true;
        Throws<IOException>(() => e.Next(Closed));
        Check(store.Read().Day!.Pending is null);
        Throws<InvalidOperationException>(() => e.Report(stale, Outcome.Completed, 1));
        failWithdrawal = false;
        var fresh = e.Next(new()).Ticket!;
        Check(fresh.WorkId > stale.WorkId && store.Read().Day!.Pending!.Ticket == fresh);
        Check(store.Logs.Count(x => x.Name == "dispatch.withdrawn") == 1);
    }

    private static void RecoveryOfPause()
    {
        using var store = new Store();
        var e = store.Engine(Job);
        e.OpenDay(Day, new());
        var initial = e.Next(new()).Ticket!;
        e.Report(initial, Outcome.Yielded, 4);
        var pause = e.State.Day!.Paused["work"];
        store.After = 1;
        Throws<IOException>(() => e.Next(new()));
        Check(e.Next(Closed).Kind == DecisionKind.Idle);
        Check(store.Read().Day!.Paused["work"] == pause);
        var resumed = e.Next(new()).Ticket!;
        Check(resumed.WorkId == initial.WorkId && resumed.ElapsedMinutes == 4);
        e.Report(resumed, Outcome.Completed, 20);
        Check(store.Read().Lifetime["work"] == new History(20, 1));
    }

    private static void WithdrawalBeforeSave()
    {
        using var store = new Store();
        var e = store.Engine(Job);
        e.OpenDay(Day, new());
        store.Before = 2;
        Throws<IOException>(() => e.Next(new()));
        Throws<IOException>(() => e.Next(Closed));
        Check(e.HasPendingCheckpoint);
        var issued = e.Next(new()).Ticket!;
        Check(issued.DispatchId == 2 && !e.HasPendingCheckpoint);
        Check(store.Logs.Single(x => x.Name == "dispatch.withdrawn").Reason == "blocked:closed");
    }

    private static void InterruptedRollover()
    {
        foreach (int failedRevision in new[] { 2, 3 })
        foreach (bool after in new[] { false, true })
        {
            using var store = new Store();
            int stage = 0;
            var e = new DecisionEngine(new ActivityCatalog([Job]), Person, store.Logs.Add, s =>
            {
                if (s.Revision == 2 && stage == 0) { stage++; throw new IOException("dispatch"); }
                bool fail = s.Revision == failedRevision && stage == 1;
                if (!fail || after) DecisionFiles.Save(store.Path, s);
                if (fail) { stage++; throw new IOException("withdrawal"); }
            });
            e.OpenDay(Day, new());
            Throws<IOException>(() => e.Next(new()));
            Throws<IOException>(() => e.OpenDay(Day.AddDays(1), new()));
            Check(e.HasPendingCheckpoint);
            Throws<InvalidOperationException>(() => e.OpenDay(Day, new()));
            var actual = e.Next(new()).Ticket!;
            Check(actual.Date == Day.AddDays(1) && actual.DispatchId > 1 && !e.HasPendingCheckpoint);
            e.Report(actual, Outcome.Completed, 20);
            e.OpenDay(Day.AddDays(1), new());
            Check(e.Next(new()).Kind == DecisionKind.Idle && store.Read().Lifetime["work"].Completed == 1);
        }
    }

    private static void LaterDay()
    {
        using var store = new Store();
        var e = store.Engine(Job);
        store.After = 2;
        Throws<IOException>(() => e.OpenDay(Day, new()));
        Throws<IOException>(() => e.OpenDay(Day.AddDays(1), new()));
        var t = e.Next(new()).Ticket!;
        Check(t.Date == Day.AddDays(1) && e.State.Recent.Single().Date == Day);
        Check(!e.HasPendingCheckpoint && store.Logs.Count(x => x.Name == "day.open") == 2);
    }

    private static void CarriedAfterWithdrawal()
    {
        using var store = new Store();
        var e = store.Engine(Job with { DayEnd = DayEndPolicy.Resume });
        e.OpenDay(Day, new());
        var first = e.Next(new()).Ticket!;
        e.Report(first, Outcome.Yielded, 4);
        store.After = 2;
        Throws<IOException>(() => e.Next(new()));
        var reserved = store.Read().Day!.Pending!.Ticket;
        Throws<IOException>(() => e.OpenDay(Day.AddDays(1), new()));
        var resumed = e.Next(new()).Ticket!;
        Check(resumed.Date == Day.AddDays(1) && resumed.WorkId == first.WorkId);
        Check(resumed.DispatchId > reserved.DispatchId && resumed.ElapsedMinutes == 4);
        e.Report(resumed, Outcome.Completed, 18);
        var state = store.Read();
        Check(state.Recent.Single().Minutes["work"] == 4 && state.Day!.SpentMinutes == 14);
        Check(state.Day!.Usage["work"].CarriedMinutes == 4 && state.Lifetime["work"] == new History(18, 1));
        Check(e.Next(new()).Kind == DecisionKind.Idle);
    }

    private static void CancelThenRollover()
    {
        using var store = new Store();
        var e = store.Engine(Job, Safety);
        var needs = new Situation { Required = ["guard"] };
        e.OpenDay(Day, needs);
        e.Report(e.Next(needs).Ticket!, Outcome.Yielded, 4);
        store.After = 2;
        Throws<IOException>(() => e.CancelPaused(e.State.Day!.Paused["guard"], "retire"));
        Throws<IOException>(() => e.OpenDay(Day.AddDays(1), needs));
        Check(e.Next(needs).Kind == DecisionKind.Blocked);
        Check(store.Read().Day!.Date == Day.AddDays(1) && !e.HasPendingCheckpoint);
        store.Clock.Advance(Safety.RetryDelaySeconds);
        Check(e.Next(needs).Ticket!.Date == Day.AddDays(1));
    }

    private static void CooldownExpiry()
    {
        var first = Job with { Id = "first", Priority = Priority.Maintenance, RetryDelaySeconds = 1 };
        var both = new Situation { Required = ["first", "second"] };
        foreach (var id in Enumerable.Range(0, 12))
        {
            using var store = new Store();
            bool fail = false;
            var person = Person with { Id = $"clock{id}" };
            var e = new DecisionEngine(new ActivityCatalog([first, first with { Id = "second" }]), person,
                checkpoint: s => { DecisionFiles.Save(store.Path, s); if (fail) throw new IOException(); }, clock: store.Clock);
            e.OpenDay(Day, both);
            e.Report(e.Next(new Situation { Required = ["first"] }).Ticket!, Outcome.Failed, 1);
            fail = true;
            Throws<IOException>(() => e.Next(both));
            var saved = DecisionFiles.Load(store.Path, person.Id);
            fail = false;
            store.Clock.Advance(1);
            Check(e.Next(both).Ticket == saved.Day!.Pending!.Ticket && e.State.Revision == saved.Revision);
        }
    }

    private static void OpeningRetry()
    {
        var city = new Situation { Facts = ["city"] };
        foreach (bool retain in new[] { false, true })
        {
            using var store = new Store();
            var e = store.Engine(Job with { Requires = ["city"], DayEnd = DayEndPolicy.Reevaluate });
            e.OpenDay(Day, city);
            e.Report(e.Next(city).Ticket!, Outcome.Yielded, 4);
            var previous = e.State.Day!.Paused["work"];
            store.After = 2;
            Throws<IOException>(() => e.OpenDay(Day.AddDays(1), retain ? city : new()));
            var persisted = store.Read();
            Throws<IOException>(() => e.OpenDay(Day.AddDays(1), retain ? new() : city));
            var opened = e.OpenDay(Day.AddDays(1), retain ? new() : city);
            Check(opened.Paused.ContainsKey("work") == retain && e.State.Revision == persisted.Revision);
            Check(store.Logs.Count(x => x.Name == "day.open") == 2 && e.State.Recent.Length == 1);
            Check(store.Logs.Single(x => x.Name.StartsWith("rollover.")).Ticket == previous);
            Check(e.Next(new()).Kind == DecisionKind.Idle);
            Check((e.Next(city).Ticket!.WorkId == previous.WorkId) == retain);
        }
    }

    private static void InitialDay()
    {
        foreach (bool skip in new[] { false, true })
        {
            using var store = new Store();
            var e = store.Engine(Job, Safety);
            store.After = 1;
            Throws<IOException>(() => e.OpenDay(Day, new()));
            if (skip) e.OpenDay(Day.AddDays(1), Closed);
            Check(e.Next(Urgent).Ticket!.ActivityId == "guard");
            Check(store.Read().Recent.Length == (skip ? 1 : 0));
        }
    }

    private static void DayChange()
    {
        using var store = new Store();
        var e = store.Engine(Job);
        e.OpenDay(Day, new());
        store.After = 1;
        Throws<IOException>(() => e.Next(new()));
        var restarted = new DecisionEngine(new ActivityCatalog([Job]), store.Read());
        Check(restarted.RequiresReconciliation && restarted.Next(new()).Kind == DecisionKind.Wait);
        Throws<InvalidOperationException>(() => restarted.OpenDay(Day.AddDays(1), new()));
        e.OpenDay(Day.AddDays(1), new());
        Check(e.State.Recent.Single().Minutes.IsEmpty && store.Read().Day!.Date == Day.AddDays(1));
        Check(e.Next(new()).Ticket!.WorkId > 1);
    }
}
