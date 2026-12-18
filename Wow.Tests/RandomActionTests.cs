using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class RandomActionTests
{
    internal static void Check()
    {
        CheckDefaultBehavior();
        BehaviorProfileTests.Check();
        Task.Run(HuntTests.BehaviorSelectionAsync).GetAwaiter().GetResult();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        var worker = File.ReadAllText(Path.Combine(root!.FullName, "Wow/Infrastructure/Vmm/DmaSkillWorker.cs"));
        foreach (var file in new[] { "Core/Accounts/BehaviorProfile.cs", "Application/Hunting/HuntBehavior.cs",
            "Application/Hunting/HuntActionEngine.cs", "Application/Hunting/HuntModelRuntime.cs" })
        {
            var source = File.ReadAllText(Path.Combine(root.FullName, "Wow", file));
            if (new[] { "Wow.Infrastructure", "WowSkillReader", "SkillObservation<", "IKeyboardInput",
                "IMouseInput", "Hardware.Dma", "Hardware.KmBox" }.Any(source.Contains))
                throw new Exception($"Behavior parameters must not own acquisition or input: {file}");
        }
        var panels = File.ReadAllText(Path.Combine(root.FullName, "Wow/Infrastructure/Vmm/DmaHuntSession.Panels.cs"));
        if (!panels.Contains("snapshots.TryPanelActionAsync(") || !panels.Contains("snapshots.CheckMapAsync(") ||
            new[] { "ObservePanels(", "ObserveMapWindow(", "WowRecoveryUi", "WowSkillReader" }.Any(panels.Contains))
            throw new Exception("Panel input and confirmation must use the snapshot provider");
        var engine = worker.IndexOf("new HuntActionEngine(", StringComparison.Ordinal);
        if (engine < 0 || engine >= worker.IndexOf("new DmaReadRecovery(", StringComparison.Ordinal) ||
            engine != worker.LastIndexOf("new HuntActionEngine(", StringComparison.Ordinal))
            throw new Exception("Action engine must survive reconnection and relogin");
        Task.Run(HuntTests.PanelActionsAsync).GetAwaiter().GetResult();
        var pairs = new HashSet<(int, int, bool)>();
        var enabled = 0;
        for (var seed = 0; seed < 4096; seed++)
        {
            var policy = new RandomHuntPolicy(new Random(seed));
            var instance = new HuntActionEngine(policy, selectionRandom: new Random(seed));
            var pair = instance.Panels;
            var keys = Enumerable.Range(0, 64).Select(_ =>
                policy.DecideAsync(new(HuntOpportunity.PanelCheck, Panels: pair), default).Result.Panel).ToHashSet();
            if (!keys.Contains(pair.First) || keys.Count != (pair.IncludesBags ? 1 : 2) ||
                keys.Any(key => !pair.Allows(key))) throw new Exception("Panel pool");
            var second = pair.Second is { } key ? (int)key : 8;
            pairs.Add((Math.Min((int)pair.First, second), Math.Max((int)pair.First, second), instance.JumpsEnabled));
            if (instance.JumpsEnabled) enabled++;
            for (var i = 0; i < 3; i++)
                if ((instance.StartSegment(90, default) != null) != instance.JumpsEnabled)
                    throw new Exception("Jump selection must be stable across segments");
        }
        if (pairs.Count != 72 || enabled is < 1900 or > 2200) throw new Exception("Missing startup combinations");
        var count = 0;
        for (var seed = 0; seed < 100; seed++)
        {
            var plan = new HuntActionEngine(new RandomHuntPolicy(new Random(seed)), selectionRandom: new Random(42)).StartSegment(100, default)!;
            var previous = -100;
            for (var yard = 0; yard <= 100; yard++)
            {
                if (!plan.Take(100 - yard, TimeSpan.FromSeconds(yard / 7.0))) continue;
                if (yard < 10 || yard > 84 || yard - previous < 7) throw new Exception("Unsafe jump");
                previous = yard;
                count++;
            }
            if (new HuntActionEngine(new RandomHuntPolicy(new Random(seed)), selectionRandom: new Random(42)).StartSegment(25, default) != null)
                throw new Exception("Short segment");
        }
        if (count < 10) throw new Exception("No variation");
        var ui = new HuntPanels(default!, false, false, false, "B");
        if (ui.OpenKey(true) != "B" || ui.OpenKey(false) != "M" ||
            ui.OpenKey(false, (PanelKey)999) != null ||
            (ui with { ActiveFrames = ["SocialUIFrame"] }).OpenKey(true) != null ||
            (ui with { Blocked = true }).OpenKey(false) != null ||
            (ui with { Map = true }).OpenKey(true) != null ||
            (ui with { Bags = true }).OpenKey(false) != null) throw new Exception("Panel conflict");
    }

    private static void CheckDefaultBehavior()
    {
        var tempo = BehaviorProfile.Default.Tempo;
        if (tempo != new HuntTempo(52, 102, 27, 108, 204, 456, 7, 22))
            throw new Exception("Default pace mapping changed");
        var policy = new RandomHuntPolicy(new Random(123));
        var pair = new StartupPanels(PanelKey.M, null);
        for (int i = 0; i < 500; i++)
        {
            var jump = policy.DecideAsync(new(HuntOpportunity.Segment), default).Result;
            if (jump.Action == OptionalAction.Jump &&
                (jump.Count is < 1 or > 5 || jump.FirstYard is < 10 or > 16 ||
                 (jump.Spacing, jump.IntervalMs) is not ((7, 1100) or (>= 18 and <= 45, >= 2000 and <= 5000))))
                throw new Exception("Default jump range changed");
            var bag = policy.DecideAsync(new(HuntOpportunity.LootFinished, Panels: pair), default).Result;
            if (bag.Action == OptionalAction.Bags && bag.DurationMs is < 900 or > 2400)
                throw new Exception("Default bag time changed");
        }
    }
}

internal static partial class HuntTests
{
    private sealed partial class FakeReader : IWowPanelSource
    {
        internal bool MapShown, BagsShown, PartialPanel, OtherShown;
        internal string ActiveFrame = "ProfessionsFrame";
        internal int MapReads;
        public SkillObservation<MapWindow> ObserveMapWindow(SkillGameSession session)
        {
            MapReads++;
            return new(new(session, MapShown), !PartialPanel);
        }
        public SkillObservation<HuntPanels> ObservePanels(SkillGameSession session, CancellationToken token) =>
            new(new(session, MapShown, BagsShown, false, "SHIFT-B", OtherShown ? [ActiveFrame] : []), !PartialPanel);
    }

    private sealed class PanelClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SelectFirst(PanelKey key) : Random
    {
        public override int Next(int maxValue) => maxValue == 2 ? 0 : maxValue == 9 ? (int)key : key == PanelKey.M ? 7 : 0;
    }

    private sealed class ExamplePolicy(PanelKey key = PanelKey.M) : IHuntActionPolicy
    {
        public ValueTask<ActionPlan> DecideAsync(ActionContext context, CancellationToken token) =>
            ValueTask.FromResult(context.Opportunity switch
            {
                HuntOpportunity.LootFinished => new ActionPlan(OptionalAction.Bags, 1500),
                HuntOpportunity.PanelCheck => new ActionPlan(OptionalAction.Panel, 600000, Panel: key),
                _ => new ActionPlan(OptionalAction.Jump, Count: 999, FirstYard: -1, Spacing: -5, IntervalMs: 1)
            });
    }

    private sealed class InvalidPolicy(bool slow) : IHuntActionPolicy
    {
        public async ValueTask<ActionPlan> DecideAsync(ActionContext context, CancellationToken token)
        {
            if (slow) await Task.Delay(Timeout.Infinite, token);
            return new(OptionalAction.Panel, DurationMs: 1000);
        }
    }

    private static async Task VerifyPanelAsync(PanelKey key, string? replacement = null)
    {
        var clock = new PanelClock();
        var engine = new HuntActionEngine(new ExamplePolicy(key), clock, new SelectFirst(key));
        var source = new FakeReader
        {
            OtherShown = true,
            ActiveFrame = key switch
            {
                PanelKey.K => "ProfessionsFrame", PanelKey.O => "SocialUIFrame", PanelKey.P => "PlayerSpellsFrame",
                PanelKey.J => "CommunitiesFrame", _ => "CharacterFrame"
            }
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input, actions: engine);
        var world = await game.ReadWorldAsync(default);
        await game.AfterLootAsync(world, default);
        Check(!engine.Panels.IncludesBags && input.Keys.Count == 0, "Bags excluded even if policy requests them");
        input.OnKeyPress = _ =>
        {
            if (key == PanelKey.L) source.MapShown = !source.MapShown;
            else source.OtherShown = !source.OtherShown;
        };
        clock.Now = clock.Now.AddSeconds(BehaviorProfile.Default.Tempo.PanelMax);
        await game.UpdatePanelsAsync(world, true, default);
        Check(input.Keys.Count == 0, "Existing panel must block a second one");
        source.OtherShown = false;
        clock.Now = clock.Now.AddSeconds(BehaviorProfile.Default.Tempo.PanelMax);
        await game.UpdatePanelsAsync(world, true, default);
        clock.Now = clock.Now.AddSeconds(BehaviorProfile.Default.Tempo.PanelMax);
        await game.UpdatePanelsAsync(world, true, default);
        await game.AfterLootAsync(world, default);
        Check((source.OtherShown || source.MapShown) && input.Keys.SequenceEqual([key.ToString()]), "Panel exclusive");
        if (replacement != null)
        {
            source.OtherShown = replacement.Length != 0;
            source.ActiveFrame = replacement;
            await game.UpdatePanelsAsync(world, false, default);
            Check(input.Keys.Count == 1, "Do not reopen a dismissed panel or toggle a different window");
            return;
        }
        await game.FaceAsync(world, Start, (_, _) => Task.FromResult(false), default);
        Check(!source.OtherShown && !source.MapShown && input.Keys.SequenceEqual([key.ToString(), key.ToString()]), "Close before mouse");
    }

    internal static async Task PanelActionsAsync()
    {
        var professions = new HuntPanels(Scope, false, false, false, null, ["ProfessionsFrame"]);
        Check(professions.Matches("K") && !professions.Matches("O"), "Only close the matching shortcut");
        foreach (var key in Enum.GetValues<PanelKey>().Where(k => k != PanelKey.M))
            await VerifyPanelAsync(key);
        await VerifyPanelAsync(PanelKey.K, "");
        await VerifyPanelAsync(PanelKey.K, "SocialUIFrame");
        var clock = new PanelClock();
        var engine = new HuntActionEngine(new ExamplePolicy(), clock, new SelectFirst(PanelKey.M));
        var source = new FakeReader();
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input, actions: engine);
        var world = await game.ReadWorldAsync(default);
        await BehaviorProfileTests.CheckTimersAsync(world);
        foreach (var slow in new[] { false, true })
        {
            var invalid = new HuntActionEngine(new InvalidPolicy(slow), clock, new SelectFirst(PanelKey.M));
            var result = await invalid.PanelAsync(world, HuntOpportunity.LootFinished, default)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Check(result.Action == OptionalAction.Skip, "Invalid or late policy must not issue input");
        }
        var outside = new HuntActionEngine(new ExamplePolicy(PanelKey.K), clock, new SelectFirst(PanelKey.M));
        clock.Now = clock.Now.AddSeconds(BehaviorProfile.Default.Tempo.PanelMax);
        Check((await outside.PanelAsync(world, HuntOpportunity.PanelCheck, default)).Action == OptionalAction.Skip,
            "Model cannot open a panel outside this run's selection");
        clock.Now = DateTimeOffset.UnixEpoch;
        var jumps = engine.StartSegment(60, default)!;
        Check(!jumps.Take(59, TimeSpan.FromSeconds(3)) &&
            SpinWait.SpinUntil(() => jumps.Take(45, TimeSpan.FromSeconds(3)), 1000) &&
            !jumps.Take(40, TimeSpan.FromSeconds(3)) && !jumps.Take(30, TimeSpan.FromMilliseconds(50)) &&
            !jumps.Take(15, TimeSpan.FromSeconds(5)), "Model cannot bypass segment guards");
        input.OnKeyPress = key =>
        {
            if (key == "M") source.MapShown = !source.MapShown;
            if (key == "SHIFT-B") source.BagsShown = !source.BagsShown;
        };
        await game.UpdatePanelsAsync(world, true, default);
        Check(input.Keys.Count == 0, "Map cooldown");
        clock.Now = clock.Now.AddSeconds(BehaviorProfile.Default.Tempo.PanelMax);
        await game.UpdatePanelsAsync(world, true, default);
        Check(source.MapShown, "Scheduled map");
        source.PartialPanel = true;
        using (var stop = new CancellationTokenSource(600))
        {
            try
            {
                await game.FaceAsync(world, Start, (_, _) => Task.FromResult(false), stop.Token);
                throw new Exception("Unverified map allowed movement");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Check(source.MapReads > 0 && input.CameraButtons.Count == 0 && input.Keys.Count == 1, "No blind toggle");
        source.PartialPanel = false;
        var reads = source.MapReads;
        await game.FaceAsync(world, Start, (_, _) => Task.FromResult(false), default);
        Check(!source.MapShown && source.MapReads >= reads + 2 && input.Keys.SequenceEqual(["M", "M"]),
            "Map must close and be verified before camera input");
        await game.AfterLootAsync(world, default);
        Check(game.ViewingBags && source.BagsShown, "Bound bag key");
        await game.UpdatePanelsAsync(world, false, default);
        await game.AfterLootAsync(world, default);
        Check(!source.BagsShown && !game.ViewingBags && input.Keys.Count == 4, "Bags closed and cooldown");
        clock.Now = clock.Now.AddSeconds(BehaviorProfile.Default.Tempo.PanelMax);
        await game.UpdatePanelsAsync(world, true, default);
        Check(source.MapShown, "Map open before defense");
        await game.UpdatePanelsAsync(world with { Target = world.Target with { Defending = true, Health = 10 } }, true, default);
        Check(!source.MapShown && input.Keys.Count == 6, "Defense closes optional map before its deadline");
        clock.Now = clock.Now.AddSeconds(BehaviorProfile.Default.Tempo.PanelMax);
        await game.UpdatePanelsAsync(world, true, default);
        await game.UpdatePanelsAsync(world with { Session = Scope with { Player = Guid.NewGuid() } }, false, default);
        Check(input.Keys.Count == 7, "Do not toggle the next character's panel");
    }
}
