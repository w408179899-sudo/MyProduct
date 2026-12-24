using System.Collections.Immutable;
using System.Text.Json;
using DecisionPlanning;

var day = new DateOnly(2026, 12, 23);
var user = Persona.Generate("p1", 123) with { MinDailyMinutes = 100, MaxDailyMinutes = 100 };
var normal = Activity("walk");
var urgent = Activity("repair") with { Priority = Priority.Maintenance };
var needsRepair = new Situation { Required = ["repair"] };
(string Name, Action Body)[] tests =
[
    .. RecoveryTests.Cases(),
    .. CheckpointTests.Cases(),
    .. HistoryTests.Cases(),
    .. InputTests.Cases(),
    .. RetryIdentityTests.Cases(),
    .. ScheduleWriteTests.Cases(),
    ("no dependency on live clients, devices or desktop", () =>
    {
        foreach (var reference in typeof(DecisionEngine).Assembly.GetReferencedAssemblies())
            Check(reference.Name!.StartsWith("System.", StringComparison.Ordinal));
    }),
    ("profile, overrides and new dimensions", () =>
    {
        Equal(JsonSerializer.Serialize(user), JsonSerializer.Serialize(Persona.Generate("p1", 123) with
            { MinDailyMinutes = 100, MaxDailyMinutes = 100 }));
        var craft = Activity("craft") with { Interests = Weights(("production", 5), ("money", 3), ("growth", 2)) };
        var profile = user with { Interests = Weights(("production", 15), ("money", 20), ("growth", 85)) };
        Equal(30.5, profile.Affinity(craft));
        Equal(50d, profile.Affinity(Activity("new")));
        Equal(0d, (profile with { Overrides = Weights(("craft", 0)) }).Affinity(craft));
    }),
    ("bad catalog, persona and duplicate identity rejected", () =>
    {
        Throws<ArgumentException>(() => Engine(normal, normal));
        Throws<ArgumentException>(() => Engine(normal with { MaxMinutes = 3 }));
        Throws<ArgumentException>(() => Engine(normal with { Interests = Weights(("x", -1)) }));
        Throws<ArgumentException>(() => new DecisionEngine(new ActivityCatalog([normal]), user with { Patience = 120 }));
    }),
    ("deterministic, order independent, bounded soft plan", () =>
    {
        var pool = Enumerable.Range(1, 20).Select(i => Activity($"activity{i}")).ToArray();
        var a = Engine(pool);
        var b = Engine(pool.Reverse().ToArray());
        var plan = a.OpenDay(day, new());
        Check(plan.Plan.Length > 0 && plan.Plan.Sum(p => p.Minutes) <= 100);
        Equal(plan.Plan.Length, plan.Plan.Select(p => p.Id).Distinct().Count());
        Check(plan.Plan.SequenceEqual(b.OpenDay(day, new()).Plan));
        Equal(a.Next(new()), b.Next(new()));
        Equal(a.State.Day, a.OpenDay(day, new()));
        Throws<InvalidOperationException>(() => a.OpenDay(day.AddDays(1), new()));
    }),
    ("unavailable at planning, becomes eligible later", () =>
    {
        var engine = Engine(normal with { Requires = ["city"] }, Activity("off") with { Enabled = false }, urgent);
        Equal(0, engine.OpenDay(day, new()).Plan.Length);
        Equal(DecisionKind.Idle, engine.Next(new()).Kind);
        Equal("walk", engine.Next(new() { Facts = ["city"] }).Ticket!.ActivityId);
    }),
    ("pending results never replay, survive restart and reject stale tickets", () =>
    {
        var engine = Engine(normal, urgent);
        engine.OpenDay(day, new());
        var ticket = engine.Next(new()).Ticket!;
        Equal(DecisionKind.Wait, engine.Next(needsRepair).Kind);
        engine.Report(ticket, Outcome.Confirming, 3);
        var saved = DecisionFiles.Encode(engine.State);
        engine = new DecisionEngine(new ActivityCatalog([normal, urgent]), DecisionFiles.Decode(saved));
        Equal(DecisionKind.Wait, engine.Next(needsRepair).Kind);
        Throws<InvalidOperationException>(() => engine.Report(ticket with { PersonaId = "foreign" }, Outcome.Completed, 5));
        Throws<InvalidOperationException>(() => engine.Report(ticket, Outcome.Yielded, 5));
        Throws<InvalidOperationException>(() => engine.Report(ticket, Outcome.Cancelled, 5));
        engine.Report(ticket, Outcome.Completed, 5);
        Equal(5, engine.State.Day!.SpentMinutes);
        Equal("repair", engine.Next(needsRepair).Ticket!.ActivityId);
        Throws<InvalidOperationException>(() => engine.Report(ticket, Outcome.Completed, 5));
    }),
    ("safe pause, priority and resume from progress", () =>
    {
        var engine = Engine(normal with { Repeatable = false }, urgent);
        engine.OpenDay(day, new());
        var first = engine.Next(new()).Ticket!;
        engine.Report(first, Outcome.Yielded, 2);
        var repair = engine.Next(needsRepair);
        Equal("repair", repair.Ticket!.ActivityId);
        engine.Report(repair.Ticket, Outcome.Completed, 8);
        var resume = engine.Next(new());
        Equal(DecisionKind.Resume, resume.Kind);
        Equal(2, resume.Ticket!.ElapsedMinutes);
        Equal(first.WorkId, resume.Ticket.WorkId);
        engine.Report(resume.Ticket, Outcome.Completed, 10);
        Equal(18, engine.State.Day!.SpentMinutes);
        Equal(DecisionKind.Idle, engine.Next(new()).Kind);
    }),
    ("blocked mandatory work suppresses normal work", () =>
    {
        var engine = Engine(normal, urgent with { Requires = ["shop"] });
        engine.OpenDay(day, new());
        Equal(DecisionKind.Blocked, engine.Next(needsRepair).Kind);
        Equal(DecisionKind.Blocked, engine.Next(new() { Required = ["missing"] }).Kind);
    }),
    ("failure, cancellation and daily reset", () =>
    {
        foreach (var outcome in new[] { Outcome.Cancelled, Outcome.Failed })
        {
            var engine = Engine(normal);
            engine.OpenDay(day, new());
            engine.Report(engine.Next(new()).Ticket!, outcome, 0, "test");
            Equal(DecisionKind.Idle, engine.Next(new()).Kind);
            engine.OpenDay(day.AddDays(1), new());
            Equal(DecisionKind.Start, engine.Next(new()).Kind);
        }
    }),
    ("file log and checkpoint round trip", FileRoundTrip),
    ("higher priority wins and cannot interrupt locked work", () =>
    {
        var guard = Activity("guard") with { Priority = Priority.Safety };
        var engine = Engine(normal with { CanPause = false }, urgent, guard);
        engine.OpenDay(day, new());
        var active = engine.Next(new()).Ticket!;
        engine.Report(active, Outcome.Running, 4);
        Throws<InvalidOperationException>(() => engine.Report(active, Outcome.Running, 2));
        Throws<InvalidOperationException>(() => engine.Report(active, Outcome.Yielded, 4));
        var context = new Situation { Required = ["guard", "repair"] };
        Equal(DecisionKind.Wait, engine.Next(context).Kind);
        engine.Report(active, Outcome.Completed, 7);
        Equal("guard", engine.Next(context).Ticket!.ActivityId);
    }),
    ("recheck paused eligibility, boredom recovery, accounting and resume", () =>
    {
        var other = Activity("rest") with { Requires = ["rest"], EnergyPerHour = -60 };
        var engine = Engine(normal with { EnergyPerHour = 60 }, other);
        var start = engine.OpenDay(day, new());
        var first = engine.Next(new()).Ticket!;
        engine.Report(first, Outcome.Yielded, 3);
        var bored = engine.State.Day!.Boredom("walk");
        Check(bored > 0);
        Equal(start.Energy - 3, engine.State.Day.Energy);
        var next = engine.Next(new() { Facts = ["rest"], Blocked = ImmutableDictionary<string, string>.Empty.Add("walk", "closed") });
        Equal("rest", next.Ticket!.ActivityId);
        engine.Report(next.Ticket, Outcome.Completed, 5);
        Check(engine.State.Day!.Boredom("walk") < bored && engine.State.Day.Energy >= start.Energy);
        var ticket = engine.Next(new()).Ticket!;
        Equal(first.WorkId, ticket.WorkId);
        engine.Report(ticket, Outcome.Completed, 8);
        Equal(8L, engine.State.Lifetime["walk"].Minutes);
        Equal(13, engine.State.Day!.SpentMinutes);
    }),
    ("simulator replay and bounded history over calendar gaps", () =>
    {
        var catalog = new ActivityCatalog([normal, Activity("other")]);
        var a = new DecisionEngine(catalog, user);
        var b = new DecisionEngine(catalog, user);
        for (int d = 0; d < 12; d++)
        {
            a.OpenDay(day.AddDays(d), new());
            b.OpenDay(day.AddDays(d), new());
            for (int i = 0; i < 101; i++)
            {
                var result = a.Next(new());
                Equal(result, b.Next(new()));
                if (result.Ticket is not { } ticket) break;
                a.Report(ticket, Outcome.Completed, ticket.TargetMinutes);
                b.Report(ticket, Outcome.Completed, ticket.TargetMinutes);
                b = new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(b.State)));
            }
            Check(a.State.Day!.SpentMinutes is <= 100 and >= 96);
        }
        Equal(7, a.State.Recent.Length);
        a.OpenDay(day.AddDays(25), new());
        Equal(0, a.State.Recent.Length);
        Check(a.State.Lifetime.Values.Sum(h => h.Minutes) >= 12 * 96);
        Throws<InvalidOperationException>(() => a.OpenDay(day, new()));
    }),
    ("non-repeat, budget and priority outside normal budget", () =>
    {
        var engine = Engine(normal with { MinMinutes = 100, MaxMinutes = 100 }, urgent);
        engine.OpenDay(day, new());
        var ticket = engine.Next(new()).Ticket!;
        engine.Report(ticket, Outcome.Completed, 100);
        Equal(DecisionKind.End, engine.Next(new()).Kind);
        Equal("repair", engine.Next(needsRepair).Ticket!.ActivityId);
    }),
    ("goal boosts provider but grants no missing fact", () =>
    {
        var log = new List<DecisionEvent>();
        var provider = normal with { Provides = ["materials"] };
        var craft = Activity("craft") with { Requires = ["materials"] };
        var engine = new DecisionEngine(new ActivityCatalog([craft, provider]), user, log.Add);
        engine.OpenDay(day, new() { Goals = ["materials"] });
        Check(log[0].Candidates!.Single(c => c.Id == "walk").Goal);
        engine.Report(engine.Next(new()).Ticket!, Outcome.Completed, 5);
        engine.Next(new());
        Equal(0d, log[^1].Candidates!.Single(c => c.Id == "craft").Weight);
    }),
    ("logging errors never lose a dispatch", () =>
    {
        var engine = new DecisionEngine(new ActivityCatalog([normal]), user, _ => throw new IOException("full"));
        engine.OpenDay(day, new());
        var ticket = engine.Next(new()).Ticket!;
        Check(engine.LastLogError is IOException);
        engine.Report(ticket, Outcome.Completed, 5);
        Equal(5, engine.State.Day!.SpentMinutes);
    }),
    ("missing pending field cannot silently turn into ready", () =>
    {
        var engine = Engine(normal);
        engine.OpenDay(day, new());
        engine.Next(new());
        var json = System.Text.Json.Nodes.JsonNode.Parse(DecisionFiles.Encode(engine.State))!;
        json["Day"]!.AsObject().Remove("Pending");
        Throws<InvalidDataException>(() => DecisionFiles.Decode(json.ToJsonString()));
    }),
    ("durable dispatch and recovery, no acknowledged state change on storage failure", () =>
    {
        var catalog = new ActivityCatalog([normal]);
        var events = new List<DecisionEvent>();
        string? disk = null;
        bool fail = false;
        var engine = new DecisionEngine(catalog, user, events.Add, checkpoint: state =>
        {
            if (fail) throw new IOException("unavailable");
            disk = DecisionFiles.Encode(state);
        });
        engine.OpenDay(day, new());
        fail = true;
        Throws<IOException>(() => engine.Next(new()));
        Check(engine.State.Day!.Pending is null && engine.State.Sequence == 0);
        Check(events.Any(e => e.Name == "checkpoint.failed"));
        fail = false;
        var ticket = engine.Next(new()).Ticket!;
        var restarted = new DecisionEngine(catalog, DecisionFiles.Decode(disk!));
        Equal(DecisionKind.Wait, restarted.Next(new()).Kind);
        fail = true;
        Throws<IOException>(() => engine.Report(ticket, Outcome.Completed, 7));
        Equal(DecisionKind.Wait, engine.Next(new()).Kind);
        fail = false;
        engine.Report(ticket, Outcome.Completed, 7);
        Equal(7, DecisionFiles.Decode(disk!).Day!.SpentMinutes);
    }),
    ("new catalog extends a saved day, veto and removal are respected", () =>
    {
        var engine = Engine(normal);
        engine.OpenDay(day, new());
        engine.Report(engine.Next(new()).Ticket!, Outcome.Completed, 7);
        var catalog = new ActivityCatalog([normal with { Enabled = false }, Activity("new-business")]);
        var next = new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(engine.State)));
        Equal("new-business", next.Next(new()).Ticket!.ActivityId);
        Throws<InvalidOperationException>(() => new DecisionEngine(new ActivityCatalog([normal]), next.State));
    }),
    ("no zero-minute loop and no shortening a paused job below minimum", () =>
    {
        var engine = Engine(normal);
        engine.OpenDay(day, new());
        var ticket = engine.Next(new()).Ticket!;
        Throws<InvalidOperationException>(() => engine.Report(ticket, Outcome.Completed, 0));
        var shortDay = new DecisionEngine(new ActivityCatalog([normal, urgent]),
            user with { MinDailyMinutes = 10, MaxDailyMinutes = 10 });
        shortDay.OpenDay(day, new());
        shortDay.Report(shortDay.Next(new()).Ticket!, Outcome.Yielded, 2);
        shortDay.Report(shortDay.Next(needsRepair).Ticket!, Outcome.Completed, 7);
        Equal(DecisionKind.Idle, shortDay.Next(new()).Kind);
    }),
    ("many blocked polls produce one wait event per phase", () =>
    {
        var log = new List<DecisionEvent>();
        var engine = new DecisionEngine(new ActivityCatalog([normal]), user, log.Add);
        engine.OpenDay(day, new());
        var ticket = engine.Next(new()).Ticket!;
        for (int i = 0; i < 100; i++) engine.Next(new());
        engine.Report(ticket, Outcome.Confirming, 1);
        for (int i = 0; i < 100; i++) engine.Next(new());
        Equal(2, log.Count(e => e.Name == "decision.Wait"));
    }),
    ("persona strength changes selection, duration and history weights", () =>
    {
        var catalog = new ActivityCatalog([normal, Activity("chat")]);
        int firstPicks = 0;
        for (int n = 0; n < 200; n++)
        {
            var persona = Persona.Generate($"person-{n}", 10) with
            {
                Overrides = Weights(("walk", 100), ("chat", 0)), PlanAdherence = 0
            };
            var patient = new DecisionEngine(catalog, persona with { Patience = 100 });
            var impatient = new DecisionEngine(catalog, persona with { Patience = 0 });
            patient.OpenDay(day, new());
            impatient.OpenDay(day, new());
            var a = patient.Next(new()).Ticket!;
            var b = impatient.Next(new()).Ticket!;
            if (a.ActivityId == "walk") firstPicks++;
            Equal(a.ActivityId, b.ActivityId);
            Check(a.TargetMinutes >= b.TargetMinutes);
        }
        Check(firstPicks > 180);
        var log = new List<DecisionEvent>();
        var profile = user with { RepetitionTolerance = 0, Curiosity = 100 };
        var engine = new DecisionEngine(catalog, profile, log.Add);
        engine.OpenDay(day, new());
        var ticket = engine.Next(new()).Ticket!;
        engine.Report(ticket, Outcome.Completed, 5);
        engine.OpenDay(day.AddDays(1), new());
        var candidates = log[^1].Candidates!;
        var old = candidates.Single(c => c.Id == ticket.ActivityId);
        Check(old.RecentDays == 1 && old.Weight < candidates.Single(c => c.Id != ticket.ActivityId).Weight);
    }),
    ("pending confirmation status cannot disappear from a checkpoint", () =>
    {
        var engine = Engine(normal);
        engine.OpenDay(day, new());
        engine.Report(engine.Next(new()).Ticket!, Outcome.Confirming, 2);
        var json = System.Text.Json.Nodes.JsonNode.Parse(DecisionFiles.Encode(engine.State))!;
        json["Day"]!["Pending"]!.AsObject().Remove("Status");
        Throws<InvalidDataException>(() => DecisionFiles.Decode(json.ToJsonString()));
    }),
    ("near-uniform choices have no strong dispatch-sequence correlation", () =>
    {
        var pool = Enumerable.Range(0, 20).Select(i => normal with
        {
            Id = i.ToString("D2"), MinMinutes = 1, MaxMinutes = 1, EnergyPerHour = 0
        });
        var catalog = new ActivityCatalog(pool);
        var stats = new DecisionStatistics();
        for (int i = 0; i < 100; i++)
        {
            var persona = Persona.Generate($"p-{i}", 321) with { PlanAdherence = 0, Patience = 100,
                Curiosity = 0, MinDailyMinutes = 200, MaxDailyMinutes = 200 };
            var engine = new DecisionEngine(catalog, persona);
            engine.OpenDay(day, new());
            var choices = new List<string>();
            for (int j = 0; j < 200; j++)
            {
                var ticket = engine.Next(new()).Ticket!;
                choices.Add(ticket.ActivityId);
                engine.Report(ticket, Outcome.Completed, 1);
            }
            stats.AddDay(persona.Id, choices);
        }
        var result = stats.Summarize();
        Console.WriteLine($"20k choices H={result.Entropy:F4} conditional={result.ConditionalEntropy:F4}");
        Check(result.Entropy > 4.27 && result.ConditionalEntropy > 4.25);
        Check(!Persona.Generate("Aa", 123).Interests.OrderBy(x => x.Key)
            .SequenceEqual(Persona.Generate("BB", 123).Interests.OrderBy(x => x.Key)));
    }),
    ("explicit null pending and lost paused work fail closed", () =>
    {
        foreach (var outcome in new[] { Outcome.Running, Outcome.Confirming, Outcome.Yielded })
        {
            var engine = Engine(normal);
            engine.OpenDay(day, new());
            engine.Report(engine.Next(new()).Ticket!, outcome, 1);
            var json = System.Text.Json.Nodes.JsonNode.Parse(DecisionFiles.Encode(engine.State))!;
            json["Day"]!["Pending"] = null;
            json["Day"]!["Paused"] = new System.Text.Json.Nodes.JsonObject();
            json["Day"]!["LastYield"] = null;
            Throws<InvalidDataException>(() => DecisionFiles.Decode(json.ToJsonString()));
            var corrupted = engine.State with { Day = engine.State.Day! with
                { Pending = null, Paused = ImmutableDictionary<string, Ticket>.Empty, LastYield = null } };
            Throws<InvalidDataException>(() => new DecisionEngine(new ActivityCatalog([normal]), corrupted));
        }
    }),
    ("known safety request takes priority over unknown requirements", () =>
    {
        var engine = Engine(normal, urgent with { Priority = Priority.Safety });
        engine.OpenDay(day, new());
        Equal("repair", engine.Next(new() { Required = ["missing", "repair"] }).Ticket?.ActivityId);
    }),
    ("resume applies both new bounds without repeating completed work", () =>
    {
        var engine = Engine(normal with { MinMinutes = 20 });
        engine.OpenDay(day, new());
        var first = engine.Next(new()).Ticket!;
        engine.Report(first, Outcome.Yielded, 2);
        foreach (int limit in new[] { 5, 30, 2 })
        {
            var spec = normal with { MinMinutes = limit, MaxMinutes = limit };
            var restarted = new DecisionEngine(new ActivityCatalog([spec]), DecisionFiles.Decode(DecisionFiles.Encode(engine.State)));
            var result = restarted.Next(new());
            if (limit == 2) Check(result.Ticket is null);
            else
            {
                Equal(limit, result.Ticket!.TargetMinutes);
                Equal(first.WorkId, result.Ticket.WorkId);
            }
        }
    }),
    ("late confirmation can settle after 24 hours", () =>
    {
        var engine = Engine(normal);
        engine.OpenDay(day, new());
        var ticket = engine.Next(new()).Ticket!;
        engine.Report(ticket, Outcome.Confirming, 1440);
        engine.Report(ticket, Outcome.Completed, 1441);
        Equal(1441, DecisionFiles.Decode(DecisionFiles.Encode(engine.State)).Day!.SpentMinutes);
        engine.OpenDay(day.AddDays(1), new());
    }),
    ("required failures back off across restart and recheck current demand", () =>
    {
        foreach (var priority in new[] { Priority.Maintenance, Priority.Safety })
        {
            var clock = new TestClock();
            var catalog = new ActivityCatalog([normal, urgent with { Priority = priority, RetryDelaySeconds = 10 }]);
            var engine = new DecisionEngine(catalog, user, clock: clock);
            engine.OpenDay(day, new());
            var ticket = engine.Next(needsRepair).Ticket!;
            engine.Report(ticket, Outcome.Confirming, 0);
            clock.Advance(20);
            Equal(DecisionKind.Wait, engine.Next(needsRepair).Kind);
            engine.Report(ticket, Outcome.Failed, 0);
            var saved = DecisionFiles.Decode(DecisionFiles.Encode(engine.State));
            engine = new DecisionEngine(catalog, saved, clock: clock);
            clock.Advance(9);
            Equal(DecisionKind.Blocked, engine.Next(needsRepair).Kind);
            clock.Advance(1);
            var retry = engine.Next(needsRepair).Ticket!;
            Check(retry.WorkId != ticket.WorkId && retry.ActivityId == ticket.ActivityId);
            engine.Report(retry, Outcome.Completed, 1);
            Equal("walk", new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(engine.State)), clock: clock)
                .Next(new()).Ticket!.ActivityId);
        }
    }),
    ("rollover policies preserve identity and charge only new minutes", () =>
    {
        foreach (var policy in Enum.GetValues<DayEndPolicy>())
        {
            var spec = normal with { MinMinutes = 20, DayEnd = policy, Requires = ["city"] };
            var ready = new Situation { Facts = ["city"] };
            var catalog = new ActivityCatalog([spec]);
            var log = new List<DecisionEvent>();
            var engine = new DecisionEngine(catalog, user, log.Add);
            engine.OpenDay(day, ready);
            var first = engine.Next(ready).Ticket!;
            engine.Report(first, Outcome.Yielded, 7);
            if (policy == DayEndPolicy.Finish)
            {
                Throws<InvalidOperationException>(() => engine.OpenDay(day.AddDays(1), ready));
                engine.Report(engine.Next(ready).Ticket!, Outcome.Completed, 20);
                engine.OpenDay(day.AddDays(1), ready);
                continue;
            }
            var saved = DecisionFiles.Decode(DecisionFiles.Encode(engine.State));
            engine.OpenDay(day.AddDays(1), new());
            Equal(0, engine.State.Day!.SpentMinutes);
            Equal(policy == DayEndPolicy.Resume, engine.State.Day.Paused.ContainsKey("walk"));
            Check(log.Any(e => e.Name.StartsWith("rollover.")));
            if (policy == DayEndPolicy.Cancel) continue;
            engine = new DecisionEngine(catalog, saved);
            engine.OpenDay(day.AddDays(1), ready);
            engine = new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(engine.State)));
            var resumed = engine.Next(ready);
            Equal(DecisionKind.Resume, resumed.Kind);
            Equal(first.WorkId, resumed.Ticket!.WorkId);
            Equal(day.AddDays(1), resumed.Ticket.Date);
            engine.Report(resumed.Ticket, Outcome.Completed, 20);
            Equal(13, DecisionFiles.Decode(DecisionFiles.Encode(engine.State)).Day!.SpentMinutes);
            Equal(20L, engine.State.Lifetime["walk"].Minutes);
        }
    }),
    ("v1 failure migration and corrupt checkpoint never overwrites valid file", () =>
    {
        var engine = Engine(normal);
        engine.OpenDay(day, new());
        engine.Report(engine.Next(new()).Ticket!, Outcome.Failed, 0);
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(DecisionFiles.Encode(engine.State))!;
        legacy["Version"] = 1;
        legacy.AsObject().Remove("Revision");
        legacy.AsObject().Remove("Checksum");
        legacy.AsObject().Remove("RetryAfter");
        var usage = legacy["Day"]!["Usage"]!["walk"]!.AsObject();
        usage.Remove("Unsuccessful");
        usage.Remove("CarriedMinutes");
        usage.Remove("ClosedMinutes");
        var upgraded = DecisionFiles.Decode(legacy.ToJsonString());
        Equal(5, upgraded.Version);
        Equal(1, upgraded.Day!.Usage["walk"].Unsuccessful);
        Equal(DecisionKind.Idle, new DecisionEngine(new ActivityCatalog([normal]), upgraded).Next(new()).Kind);
        var folder = Directory.CreateTempSubdirectory("decision-upgrade-");
        try
        {
            var path = Path.Combine(folder.FullName, "state.json");
            DecisionFiles.Save(path, upgraded);
            var corrupt = upgraded with { Day = upgraded.Day with { SpentMinutes = 5 } };
            Throws<InvalidDataException>(() => DecisionFiles.Save(path, corrupt));
            Equal(0, DecisionFiles.Load(path, user.Id).Day!.SpentMinutes);
        }
        finally { folder.Delete(true); }
    }),
    ("safety preempts finish and exhausted budget never starts unrelated work", () =>
    {
        var spec = normal with { DayEnd = DayEndPolicy.Finish, MinMinutes = 20 };
        var profile = user with { MinDailyMinutes = 20, MaxDailyMinutes = 20 };
        var catalog = new ActivityCatalog([spec, urgent with { Priority = Priority.Safety }]);
        var engine = new DecisionEngine(catalog, profile);
        engine.OpenDay(day, new());
        var first = engine.Next(new()).Ticket!;
        engine.Report(first, Outcome.Yielded, 5);
        var guard = engine.Next(needsRepair).Ticket!;
        Equal("repair", guard.ActivityId);
        engine.Report(guard, Outcome.Completed, 20);
        var resume = engine.Next(new()).Ticket!;
        Equal(first.WorkId, resume.WorkId);
        engine.Report(resume, Outcome.Completed, 20);
        Equal(DecisionKind.End, engine.Next(new()).Kind);
        Equal(40, engine.State.Day!.SpentMinutes);
    }),
    ("explicit paused cancellation rejects stale tickets and survives restart", () =>
    {
        var spec = normal with { DayEnd = DayEndPolicy.Finish, MinMinutes = 20 };
        var engine = Engine(spec);
        engine.OpenDay(day, new());
        var first = engine.Next(new()).Ticket!;
        engine.Report(first, Outcome.Yielded, 7);
        var catalog = new ActivityCatalog([spec with { MinMinutes = 5, MaxMinutes = 5 }]);
        engine = new DecisionEngine(catalog, engine.State);
        Equal(DecisionKind.Blocked, engine.Next(new()).Kind);
        Throws<InvalidOperationException>(() => engine.CancelPaused(first, "stale"));
        engine.CancelPaused(engine.State.Day!.Paused["walk"], "limit_changed");
        engine = new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(engine.State)));
        Equal(DecisionKind.Idle, engine.Next(new()).Kind);
        engine.OpenDay(day.AddDays(1), new());
        Equal(5, engine.Next(new()).Ticket!.TargetMinutes);
    }),
    ("prior day cooldown, missing prerequisites and multiple carry days", () =>
    {
        var clock = new TestClock();
        var catalog = new ActivityCatalog([normal with { DayEnd = DayEndPolicy.Resume, MinMinutes = 20 }, urgent]);
        var engine = new DecisionEngine(catalog, user, clock: clock);
        engine.OpenDay(day, new());
        var first = engine.Next(new()).Ticket!;
        engine.Report(first, Outcome.Yielded, 6);
        engine.Report(engine.Next(needsRepair).Ticket!, Outcome.Failed, 2);
        engine.OpenDay(day.AddDays(1), new());
        Equal(DecisionKind.Blocked, engine.Next(needsRepair).Kind);
        clock.Advance(30);
        var veto = needsRepair with { Blocked = ImmutableDictionary<string, string>.Empty.Add("repair", "closed") };
        Equal(DecisionKind.Blocked, engine.Next(veto).Kind);
        var second = engine.Next(new()).Ticket!;
        Equal(first.WorkId, second.WorkId);
        engine.Report(second, Outcome.Yielded, 10);
        engine.OpenDay(day.AddDays(2), new());
        engine = new DecisionEngine(catalog, DecisionFiles.Decode(DecisionFiles.Encode(engine.State)), clock: clock);
        engine.Report(engine.Next(new()).Ticket!, Outcome.Completed, 20);
        Equal(10, engine.State.Day!.SpentMinutes);
        Equal(20L, engine.State.Lifetime["walk"].Minutes);
        Equal(4, engine.State.Recent[^1].Minutes["walk"]);
    }),
    ("entropy separates variation from identity and avoids transitions between days", () =>
    {
        var stats = new DecisionStatistics();
        stats.AddDay("p", ["x", "x"]);
        stats.AddDay("q", ["y", "y"]);
        var split = stats.Summarize();
        Equal(1d, split.Entropy);
        Equal(0d, split.WithinPersona);
        Equal(1d, split.MutualInformation);
        Equal(1d, split.MeanPairwiseJs);
        Equal(0d, split.ConditionalEntropy);
        Equal(2, split.Transitions);
        var loop = new DecisionStatistics();
        loop.AddDay("p", ["x", "y", "x", "y"]);
        Equal(0d, loop.Summarize().ConditionalEntropy);
        Equal(1d, loop.Summarize().WithinPersona);
        Equal(0d, new DecisionStatistics().Summarize().Entropy);
    })
];

int failed = 0;
foreach (var test in tests)
{
    try { test.Body(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL {test.Name}\n{ex}"); }
}
Console.WriteLine($"{tests.Length - failed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

DecisionEngine Engine(params ActivitySpec[] pool) => new(new ActivityCatalog(pool), user);
static ActivitySpec Activity(string id) => new(id, "leisure", "walk", Weights(("new", 1)), 5, 20);
static ImmutableDictionary<string, int> Weights(params (string Id, int Weight)[] values) =>
    values.ToImmutableDictionary(p => p.Id, p => p.Weight);

void FileRoundTrip()
{
    var folder = Directory.CreateTempSubdirectory("decision-");
    try
    {
        var path = Path.Combine(folder.FullName, "state.json");
        var log = Path.Combine(folder.FullName, "events.jsonl");
        using (var writer = new DecisionLog(log))
        {
            var engine = new DecisionEngine(new ActivityCatalog([normal, urgent]), user, writer.Write);
            engine.OpenDay(day, new());
            DecisionFiles.Save(path, engine.State);
            var ticket = engine.Next(new()).Ticket!;
            engine.Report(ticket, Outcome.Failed, 1, "测试失败");
            DecisionFiles.Save(path, engine.State);
        }
        var entries = File.ReadLines(log).Select(line => JsonSerializer.Deserialize<DecisionEvent>(line)!).ToList();
        Check(entries.Any(e => e.Reason == "测试失败"));
        Check(entries.Any(e => e.Candidates?.Any(c => c.Id == "walk" && c.Weight > 0) == true));
        Equal(1, DecisionFiles.Load(path, "p1").Day!.SpentMinutes);
        Throws<InvalidDataException>(() => DecisionFiles.Load(path, "p2"));
        File.WriteAllText(path, "{}");
        Throws<InvalidDataException>(() => DecisionFiles.Load(path, "p1"));
    }
    finally { folder.Delete(true); }
}

static void Check(bool ok)
{
    if (!ok) throw new Exception("Assertion failed.");
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}.");
}

static void Throws<T>(Action run) where T : Exception
{
    try { run(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
}
