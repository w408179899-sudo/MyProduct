using System.Collections.Immutable;
using DecisionPlanning;

internal static class InputTests
{
    private static readonly DateOnly Day = new(2026, 12, 23);
    private static readonly Persona User = Persona.Generate("case", 159) with
        { MinDailyMinutes = 60, MaxDailyMinutes = 60 };
    private static readonly ActivitySpec Repair = new("repair", "maintenance", "equipment",
        ImmutableDictionary<string, int>.Empty.Add("economy", 1), 5, 5) { Priority = Priority.Safety };

    public static (string, Action)[] Cases() =>
    [
        ("safety requests and vetoes use exact IDs with custom comparers", ExactRequirements),
        ("facts, goals and rollover use ordinal identity", ExactFacts),
        ("persona interest and override keys survive checkpoint reload", ExactPersona),
        ("malformed situation rejected before day change, dispatch or invalidation", InvalidSituation),
        ("malformed UTF-16 rejected, multilingual IDs and emoji round trip", TextIntegrity),
        ("conflicting duplicate ordinal keys rejected before normalization", DuplicateKeys)
    ];

    private static void Check(bool valid)
    {
        if (!valid) throw new Exception("Input assertion failed.");
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (ArgumentException) { return; }
        throw new Exception("Invalid input accepted.");
    }

    private static ImmutableHashSet<string> IgnoreCase(string key) =>
        ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, key);

    private static void ExactRequirements()
    {
        var catalog = new ActivityCatalog([Repair, Repair with { Id = "REPAIR" }]);
        var plain = new Situation { Required = ["repair"] };
        Check(ReferenceEquals(plain, plain.ValidateAndNormalize()));
        var custom = new Situation { Required = IgnoreCase("repair") };
        var e = new DecisionEngine(catalog, User);
        e.OpenDay(Day, custom);
        var veto = ImmutableDictionary<string, string>.Empty.Add("repair", "unavailable");
        Check(e.Next(custom with { Blocked = veto }).Kind == DecisionKind.Blocked);
        var otherVeto = ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase)
            .Add("REPAIR", "unavailable");
        for (int i = 0; i < 100; i++)
        {
            var ticket = e.Next(custom with { Blocked = otherVeto }).Ticket!;
            Check(ticket.ActivityId == "repair");
            e.Report(ticket, Outcome.Completed, 1);
        }
        Check(custom.Required.Contains("REPAIR") && !custom.ValidateAndNormalize().Required.Contains("REPAIR"));
    }

    private static void ExactFacts()
    {
        var item = Repair with
        {
            Priority = Priority.Normal, DayEnd = DayEndPolicy.Reevaluate,
            Requires = IgnoreCase("City"), Provides = IgnoreCase("Coin")
        };
        var catalog = new ActivityCatalog([item]);
        var normalized = catalog.Find(item.Id)!;
        Check(!normalized.Requires.Contains("city") && !normalized.Provides.Contains("coin"));
        var wrong = new Situation { Facts = IgnoreCase("city"), Goals = IgnoreCase("coin") };
        var correct = wrong with { Facts = IgnoreCase("City") };
        var e = new DecisionEngine(catalog, User);
        Check(e.OpenDay(Day, wrong).Plan.IsEmpty);
        Check(e.Next(wrong).Kind == DecisionKind.Idle);
        var chosen = e.Next(correct);
        Check(chosen.Reason != "goal");
        e.Report(chosen.Ticket!, Outcome.Yielded, 2);
        Check(e.OpenDay(Day.AddDays(1), wrong).Paused.IsEmpty);
    }

    private static void ExactPersona()
    {
        var weights = ImmutableDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase);
        var p = new Persona("case", 159, weights.Add("Economy", 12)) with
            { Overrides = weights.Add("repair", 100) };
        var changed = p with { Interests = weights.Add("Economy", 35) };
        foreach (var profile in new[] { p, changed })
        {
            var copy = DecisionFiles.Decode(DecisionFiles.Encode(new PlannerState(profile))).Profile;
            foreach (var test in new[] { profile, copy })
            {
                Check(test.Affinity(Repair) == 100);
                Check(test.Affinity(Repair with { Id = "REPAIR" }) == 50);
                Check(test.Affinity(Repair with { Id = "REPAIR", Interests = weights.Add("Economy", 1) })
                    == profile.Interests["Economy"]);
            }
        }
    }

    private static void InvalidSituation()
    {
        int saves = 0;
        var catalog = new ActivityCatalog([Repair with { DayEnd = DayEndPolicy.Finish }]);
        var e = new DecisionEngine(catalog, User, checkpoint: _ => saves++);
        var required = new Situation { Required = ["repair"] };
        var invalid = new Situation[]
        {
            null!, new() { Facts = null! }, new() { Goals = null! }, new() { Required = null! },
            new() { Blocked = null! }, new() { Required = [null!] }, new() { Required = [" "] },
            new() { Facts = ["bad\uD800"] }, new() { Goals = [""] },
            new() { Blocked = ImmutableDictionary<string, string>.Empty.Add("", "closed") },
            new() { Blocked = ImmutableDictionary<string, string>.Empty.Add("repair", null!) },
            new() { Blocked = ImmutableDictionary<string, string>.Empty.Add("repair", "bad\uDD00") }
        };
        foreach (var input in invalid) Reject(() => e.OpenDay(Day, input));
        Check(saves == 0 && e.State.Day is null);
        e.OpenDay(Day, required);
        var ticket = e.Next(required).Ticket!;
        foreach (var input in invalid) Reject(() => e.Next(input));
        e.Report(ticket, Outcome.Yielded, 1);
        var saved = e.State;
        foreach (var input in invalid)
        {
            Reject(() => e.Next(input));
            Reject(() => e.OpenDay(Day, input));
            Reject(() => e.OpenDay(Day.AddDays(1), input));
        }
        Check(saves == 3 && ReferenceEquals(e.State, saved) && e.State.Day!.Paused.Count == 1);
    }

    private static void TextIntegrity()
    {
        var skills = ImmutableDictionary<string, int>.Empty;
        foreach (string key in new[] { "bad\uD800", "\uDC00bad", "\uD800X", "\uD801\uD801", "  " })
        {
            Reject(() => Persona.Generate(key, 12));
            Reject(() => (User with { Id = key }).Validate());
            Reject(() => (User with { Interests = skills.Add(key, 2) }).Validate());
            Reject(() => (User with { Overrides = skills.Add(key, 2) }).Validate());
            Reject(() => new ActivityCatalog([Repair with { Id = key }]));
            Reject(() => new ActivityCatalog([Repair with { Module = key }]));
            Reject(() => new ActivityCatalog([Repair with { Category = key }]));
            Reject(() => new ActivityCatalog([Repair with { Interests = skills.Add(key, 1) }]));
            Reject(() => new ActivityCatalog([Repair with { Requires = [key] }]));
            Reject(() => new ActivityCatalog([Repair with { Provides = [key] }]));
        }
        Reject(() => (User with { Label = "bad\uDC00" }).Validate());
        Reject(() => (User with { Gender = "bad\uD800" }).Validate());
        const string id = "修理🧰";
        var profile = Persona.Generate("角色🌞", 12) with { Overrides = skills.Add(id, 83) };
        var engine = new DecisionEngine(new ActivityCatalog([Repair with { Id = id }]), profile);
        var situation = new Situation { Required = [id] };
        engine.OpenDay(Day, situation);
        var ticket = engine.Next(situation).Ticket!;
        var loaded = DecisionFiles.Decode(DecisionFiles.Encode(engine.State));
        Check(loaded.Profile.Id == "角色🌞" && loaded.Profile.Overrides[id] == 83);
        Check(ticket.ActivityId == id && loaded.Day!.Pending!.Ticket == ticket);
    }

    private static void DuplicateKeys()
    {
        // Reference equality allows two separate strings with the same text.
        var bad = ImmutableDictionary.Create<string, int>(ReferenceEqualityComparer.Instance)
            .Add("repair", 1).Add(new string("repair".ToCharArray()), 2);
        Reject(() => new ActivityCatalog([Repair with { Interests = bad }]));
        Reject(() => { _ = User with { Overrides = bad }; });
        var repeated = bad.Keys.ToImmutableHashSet<string>(ReferenceEqualityComparer.Instance);
        Reject(() => new Situation { Required = repeated }.ValidateAndNormalize());
    }
}
