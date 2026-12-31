using System.Numerics;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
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
        foreach (var file in new[] { "Core/Accounts/BehaviorProfile.cs", "Core/Accounts/CombatPreferences.cs",
            "Core/Skills/RoguePlanner.cs", "Application/Hunting/HuntBehavior.cs",
            "Application/Hunting/HuntActionEngine.cs", "Application/Hunting/HuntModelRuntime.cs" })
        {
            var source = File.ReadAllText(Path.Combine(root.FullName, "Wow", file));
            if (new[] { "Wow.Infrastructure", "WowSkillReader", "SkillObservation<", "IKeyboardInput",
                "IMouseInput", "Hardware.Dma", "Hardware.KmBox" }.Any(source.Contains))
                throw new Exception($"Behavior parameters must not own acquisition or input: {file}");
        }
        var panels = File.ReadAllText(Path.Combine(root.FullName, "Wow/Infrastructure/Vmm/DmaHuntSession.Panels.cs"));
        if (!panels.Contains("snapshots.TryPanelActionAsync(") || !panels.Contains("snapshots.CheckMapAsync(") ||
            !panels.Contains("snapshots.ClearActionPanelsAsync(") ||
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
        internal bool MapShown, BagsShown, PartialPanel, OtherShown, BlockingWindow;
        internal string ActiveFrame = "ProfessionsFrame";
        internal int MapReads;
        internal string BadPanel = "ContainerFrame8";
        internal bool FailFrameRead;
        internal bool OnlyBagUnreadable;
        public SkillObservation<HuntPanels> ObserveMovementPanels(SkillGameSession session, CancellationToken token,
            Action<WowDmaShortReadException> report)
        {
            if (FailFrameRead && !OnlyBagUnreadable) return ObservePanels(session, token);
            return new(new(session, MapShown, false, BlockingWindow || OtherShown, null), !PartialPanel);
        }
        public SkillObservation<MapWindow> ObserveMapWindow(SkillGameSession session)
        {
            MapReads++;
            return new(new(session, MapShown), !PartialPanel);
        }
        public SkillObservation<HuntPanels> ObservePanels(SkillGameSession session, CancellationToken token) =>
            FailFrameRead ? throw new WowDmaShortReadException("short", 123, 1, 0, null, "WowRecoveryUi.FrameShown")
                { Data = { ["panelFrame"] = BadPanel, ["panelStep"] = "visibility" } } :
                new(new(session, MapShown, BagsShown, BlockingWindow, "SHIFT-B", OtherShown ? [ActiveFrame] : []), !PartialPanel);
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

    internal static async Task CloseWindowsBeforeInputAsync()
    {
        var failures = new List<string>();
        foreach (var action in new[] { "转向", "移动", "鼠标选怪" })
        foreach (var window in new[] { "无窗口", "地图", "背包", "角色面板", "阻挡弹窗", "多层窗口" })
        {
            var layered = window == "多层窗口";
            var unit = new NearbyMonster(Guid.NewGuid(), 1, "目标", new(10, 0, -1.15m));
            var camera = new CameraProjection(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 1.2217305f);
            var reader = new FakeReader
            {
                MapShown = layered || window == "地图", BagsShown = layered || window == "背包",
                OtherShown = layered || window == "角色面板", ActiveFrame = "CharacterFrame",
                BlockingWindow = window == "阻挡弹窗",
                Monsters = new(new(Scope, [unit]), true),
                Pose = new(new(Scope, new(Position(Start),
                    new RouteCamera(action == "转向" ? 90 : 0, 10, Now) { Projection = camera }, false)), true)
            };
            bool Open() => reader.MapShown || action == "鼠标选怪" && reader.BagsShown || reader.OtherShown || reader.BlockingWindow;
            var input = new RecordingInput();
            using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
            var engine = new HuntActionEngine(new ExamplePolicy(), new PanelClock(), new SelectFirst(PanelKey.M));
            var game = new DmaHuntSession(provider, input, input, actions: engine, monsterSnap: new() { UseLeftClick = true });
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var world = await game.ReadWorldAsync(stop.Token);
            var attempted = false;
            var premature = false;
            void Started(string actual)
            {
                premature |= Open();
                // Walking can acquire the camera before pressing W.
                if (action != actual) return;
                attempted = true;
                stop.Cancel();
            }
            input.OnRightDown = () => Started("转向");
            input.OnForwardDown = () => Started("移动");
            input.OnLeftDown = () => Started("鼠标选怪");
            input.OnMouseMove = (dx, dy) =>
            {
                premature |= Open();
                reader.RecoveryUi = new(Scope, new(new(dx, dy), new(0, 0, 1280, 720)));
            };
            input.OnKeyPress = key =>
            {
                if (key == "M") reader.MapShown = !reader.MapShown;
                if (key == "SHIFT-B") reader.BagsShown = !reader.BagsShown;
                if (key == "C") reader.OtherShown = !reader.OtherShown;
                if (key != "Escape") return;
                if (reader.BlockingWindow) reader.BlockingWindow = false;
                else if (reader.MapShown) reader.MapShown = false;
                else if (reader.OtherShown) reader.OtherShown = false;
                else reader.BagsShown = false;
            };
            var goal = new HuntRoutePoint(20, 0, 0);
            try
            {
                if (action == "转向")
                    await game.FaceAsync(world, goal, (_, _) => Task.FromResult(true), stop.Token);
                else if (action == "移动")
                    await game.MoveAsync(world, new CoordinateRoute(world.Position.MapId, Start, [goal], 20).ToWalkRequest(),
                        (_, _) => Task.FromResult(true), stop.Token);
                else
                    await game.TryInputAsync(world, HuntInput.SelectEnemy, stop.Token, candidate: unit.Id);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (window == "背包" && action != "鼠标选怪" && (!reader.BagsShown || input.Keys.Contains("Escape")))
                failures.Add($"{action} 不应关闭未接管的背包");
            if (premature || Open() || !attempted)
                failures.Add($"{action}/{window} " + (premature ? "窗口未关就输入" : Open() ? "未关窗" : "未执行动作"));
        }
        Check(failures.Count == 0, string.Join("，", failures));
    }

    internal static void BagVisibilityLog()
    {
        var key = new UiFlag("ContainerFrameCombinedBags");
        const ulong native = 0x20000, address = native + WowRecoveryUi.FrameVisibilityOffset;
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var reads = new List<ulong>();
        var diagnostics = new UiFlagDiagnostics(log, 1220, "equipment", _ => 0, at =>
        {
            reads.Add(at);
            if (at == address) throw new WowDmaShortReadException("short", at, 1, 0, null);
            return 1;
        }, clock);
        diagnostics.Success(key, native, false);
        Check(reads.Count == 0 && log.Entries.Count == 0, "成功读取无额外诊断");
        clock.Advance(100);
        diagnostics.Failure(key, address, () => native + 4096);
        var first = log.Entries.Single();
        Check(first.EventName == "hunt.bag_visibility.failure" &&
            Equals(first.Fields["lastNative"], "0x20000") && Equals(first.Fields["lastShown"], false) &&
            Equals(first.Fields["translation"], "unavailable") && Equals(first.Fields["retryBytes"], 0) &&
            Equals(first.Fields["neighborBytes"], 1) && Equals(first.Fields["resolvedSameAddress"], false) &&
            Equals(first.Fields["resolvedBytes"], 1) && reads.SequenceEqual([address, address ^ 1UL, address + 4096]),
            "记录最后成功、同页对照和窗口重定位");
        clock.Advance(59999);
        diagnostics.Failure(key, address, () => native);
        Check(log.Entries.Count == 1 && reads.Count == 3, "持续短读限频");
        clock.Advance(1);
        diagnostics.Failure(key, address, () => throw new IOException());
        Check(Equals(log.Entries.Last().Fields["resolvedNative"], "IOException"), "复查异常独立记录");
        diagnostics.Success(key, native, true);
        var recovered = log.Entries.Last();
        Check(recovered.EventName == "hunt.bag_visibility.recovered" &&
            Equals(recovered.Fields["sameAddress"], true) && Equals(recovered.Fields["failureCount"], 3),
            "恢复由后续实际采集确认");
        new UiFlagDiagnostics(log, 1220, "equipment", _ => 1, _ => 1, clock).Failure(key, address, () => native);
        Check(log.Entries.Last().Fields["lastSuccessAt"] is null &&
            Equals(log.Entries.Last().Fields["translation"], "mapped"), "换会话不沿用成功记录");
        var child = new UiFlag("PostButton", 0x80, native, Enabled: true);
        diagnostics.Success(child, native, false);
        diagnostics.Failure(child, native + child.Offset, null);
        var failedButton = log.Entries.Last();
        Check(failedButton.EventName == "ui.flag.failure" && Equals(failedButton.Fields["lastEnabled"], false) &&
            Equals(failedButton.Fields["resolvedNative"], "not_global"), "子按钮不按全局名查找");
        diagnostics.Success(child with { Child = native + 4096 }, native + 4096, true);
        diagnostics.Success(new UiFlag("PostButton", Child: native), native, true);
        Check(log.Entries.Last() == failedButton, "其他控件或显示状态不能确认按钮恢复");
        diagnostics.Success(child, native, true);
        Check(Equals(log.Entries.Last().Fields["recoveredEnabled"], true), "独立确认按钮可用位恢复");
    }

    internal static async Task DelayedMovementPanelAsync()
    {
        var source = new FakeReader { BlockingWindow = true };
        using var provider = new WowSkillSnapshotProvider(source, new InMemoryAppLogger(), new RecordingInput());
        var start = Environment.TickCount64;
        var attempts = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var pending = provider.ClearActionPanelsAsync(Scope, _ =>
        {
            attempts++;
            Check(Environment.TickCount64 - start < 2200, "原有关闭窗口时限过后不可再按 ESC");
            return Task.CompletedTask;
        }, stop.Token, "move");
        await Task.Delay(2550, stop.Token);
        source.BlockingWindow = false;
        Check(await pending && attempts is > 0 and <= 6, "移动前暂时阻挡消失后按新快照续行，不能增加关窗次数");
    }

    internal static async Task PanelClosureConfirmationAsync()
    {
        var bag = new FakeReader { FailFrameRead = true, OnlyBagUnreadable = true };
        var bagLog = new InMemoryAppLogger();
        using (var movement = new WowSkillSnapshotProvider(bag, bagLog, new RecordingInput()))
        {
            Check(await movement.ClearActionPanelsAsync(Scope, _ => throw new Exception("unexpected Escape"), default, "move"),
                "单个背包显示位短读不能阻塞移动");
            Check(!bagLog.Entries.Any(e => e.EventName == "skill.snapshot.read"), "移动前不读取背包");
            Check(!await movement.ClearActionPanelsAsync(Scope, _ => throw new Exception("unexpected Escape"), default, "mouse_select"),
                "移动窗口快照不可放行鼠标选怪");
        }
        var log = new InMemoryAppLogger();
        var optional = new FakeReader { FailFrameRead = true, BadPanel = "GameMenuFrame" };
        using (var failing = new WowSkillSnapshotProvider(optional, log, new RecordingInput()))
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            foreach (var action in new[] { "move", "face" })
                Check(await failing.ClearActionPanelsAsync(Scope, _ => throw new Exception("unexpected Escape"), deadline.Token, action),
                    "普通移动和转向不等待可选窗口恢复");
            Check(log.Entries.Any(e => e.EventName == "skill.snapshot.read" &&
                Equals(e.Fields.GetValueOrDefault("panelFrame"), "GameMenuFrame") &&
                Equals(e.Fields.GetValueOrDefault("panelStep"), "visibility") && Equals(e.Fields["freshBytes"], 0)) &&
                !log.Entries.Any(e => e.EventName == "hunt.panel.check_failed"),
                "可选检查只记录失败，不触发关窗超时");
            optional.FailFrameRead = false;
            optional.PartialPanel = optional.MapShown = true;
            Check(await failing.ClearActionPanelsAsync(Scope, _ => throw new Exception("unexpected Escape"), deadline.Token, "move"),
                "不完整的可选窗口样本不能触发 Escape 或等待");
            optional.Scope = Scope with { Player = Guid.NewGuid() };
            Check(!await failing.ClearActionPanelsAsync(Scope, _ => throw new Exception("unexpected Escape"), deadline.Token, "face"),
                "新角色不继承旧会话的移动许可");
        }
        foreach (var changeSession in new[] { false, true })
        {
            var reader = new FakeReader { MapShown = true };
            var input = new RecordingInput();
            var confirmationLog = new InMemoryAppLogger();
            using var provider = new WowSkillSnapshotProvider(reader, confirmationLog, input);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var game = new DmaHuntSession(provider, input, input);
            var world = await game.ReadWorldAsync(stop.Token);
            input.OnKeyPress = _ =>
            {
                reader.MapShown = false;
                if (changeSession) reader.Scope = Scope with { Player = Guid.NewGuid() };
                else reader.PartialPanel = true;
            };
            var entered = false;
            var result = await game.FaceAsync(world, Point1, (_, _) =>
            {
                entered = true;
                return Task.FromResult(false);
            }, stop.Token);
            Check(result == HuntMove.Interrupted && !entered && input.Keys.SequenceEqual(["Escape"]) &&
                input.CameraButtons.Count == 0, "关窗后没有同会话的完整确认时不重复按键或启动转向。");
            Check(confirmationLog.Entries.Any(e => e.EventName == "hunt.panel.check_failed" &&
                Equals(e.Fields["action"], "face") && Equals(e.Fields["closeAttempts"], 1) &&
                Equals(e.Fields["lastMap"], true) &&
                Equals(e.Fields["reason"], changeSession ? "session_changed" : "confirmation_timeout")),
                "关窗后应区分会话切换和确认超时");
            if (!changeSession)
            {
                reader.PartialPanel = false;
                reader.OnlyBagUnreadable = reader.FailFrameRead = true;
                Check(!await game.RetryMovementPanelsAsync(world, default) && input.Keys.Count == 1,
                    "上一轮按过 Escape 后，不能因为背包显示位短读而放行或重发");
                reader.OnlyBagUnreadable = reader.FailFrameRead = false;
                Check(await game.RetryMovementPanelsAsync(world, default), "窗口恢复可读后应放行规划");
            }
        }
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
