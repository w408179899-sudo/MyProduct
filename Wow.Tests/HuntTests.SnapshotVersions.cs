using Wow.Application.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task PoseRoundAsync()
    {
        var reader = new FakeReader { Pose = new(new(Scope, new(Position(Start), new(30, 10, Now), false)), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(3000);
        var previous = await provider.ReadHuntPosePublicationAsync(null, 500, stop.Token);
        var reads = 0;
        reader.PoseRead = () => ++reads == 1
            ? new(new(Scope, new(Position(Start), null, false)), false)
            : new(new(Scope, new(Position(Point2), new(90, 10, Now.AddSeconds(1)), null)), false);
        var next = await provider.ReadHuntPosePublicationAsync(null, 500, stop.Token);
        Check(reads == 2 && next!.Value.Pose.Camera.Yaw == 90 && next.Value.Pose.Position.Point == Point2 &&
            next.Value.Stamp.IsAfter(previous!.Value.Stamp), "动作不能用旧镜头补新位置，必须在本轮取得镜头与生死状态");
        reader.PoseRead = () => throw new InvalidOperationException("转向反馈不得读取完整姿态");
        var angles = 0;
        reader.TurnCameraRead = () => ++angles == 1 ? new(90, 10, Now.AddSeconds(1)) : new(105, 10, Now.AddSeconds(2));
        var boundary = new CameraFeedbackBoundary(next!.Value.Stamp, next.Value.Pose.Camera.CapturedAt);
        var turn = await provider.ReadHuntCameraAsync(Scope, boundary, 500, stop.Token);
        Check(angles == 2 && turn?.Camera.Yaw == 105, "旧角度不得确认转向，独立镜头发布应能跨姿态通道确认");
        Check(await provider.ReadHuntCameraAsync(Scope, new(boundary.Stamp with { Generation = Guid.NewGuid() },
            boundary.CapturedAt), 100, stop.Token) is null, "换会话不得确认旧转向");
    }

    internal static async Task DesktopSnapshotsKeepSameSessionAndRejectStaleInputAsync()
    {
        var scope = 10;
        var shortRead = true;
        var stage = LoginStage.Desktop;
        var logger = new InMemoryAppLogger();
        using var channel = new WowDesktopSnapshotChannel<int, GameLoginSnapshot>("login.ui", () => scope,
            (process, generation, _) => shortRead ? throw new IOException("模拟界面短读") :
                Task.FromResult(new GameLoginSnapshot(stage, LoginAction.OpenBattleNet, (uint)process) { SessionGeneration = generation }), logger);
        using (var cold = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
            await Cancelled(() => channel.ReadAsync(cold.Token));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        shortRead = false;
        var initial = await channel.ReadAsync(stop.Token);
        Check(await channel.VerifyAsync(current => current == initial, stop.Token), "当前桌面快照可以复核同一动作。");
        initial = await channel.ReadAsync(stop.Token);
        shortRead = true;
        using (var unavailable = new CancellationTokenSource(120))
            await Cancelled(() => channel.ReadAsync(unavailable.Token));
        Check(!await channel.VerifyAsync(current => current == initial, stop.Token), "旧界面不能用于发出点击。");
        shortRead = false;
        stage = LoginStage.Launcher;
        var updated = await channel.ReadAsync(stop.Token);
        Check(updated.Stage == stage && updated.SessionGeneration == initial.SessionGeneration, "同进程恢复后发布新界面。");
        shortRead = true;
        scope++;
        using (var replacement = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
            await Cancelled(() => channel.ReadAsync(replacement.Token));
        shortRead = false;
        stage = LoginStage.Launcher;
        var next = await channel.ReadAsync(stop.Token);
        Check(next.ProcessId == scope && next.Stage == LoginStage.Launcher && next.SessionGeneration != initial.SessionGeneration,
            "进程更换后只发布新会话的窗口数据。");
        Check(!await channel.VerifyAsync(current => current == initial, stop.Token), "上个进程的点击条件在新进程失效。");
        Check(logger.Entries.Any(entry => entry.EventName == "skill.snapshot.read"), "短读详情在 Provider 留日志。");
    }

    internal static async Task DesktopSnapshotsRejectLateExitObservationAsync()
    {
        var scope = 10;
        var capturing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new List<GameExitSnapshot>();
        using var channel = new WowDesktopSnapshotChannel<int, GameExitSnapshot>("exit.ui", () => Volatile.Read(ref scope),
            async (process, generation, token) =>
            {
                if (process == 10)
                {
                    capturing.TrySetResult();
                    await finishCapture.Task.WaitAsync(token);
                    return new(GameExitStage.Exited) { SessionGeneration = generation };
                }
                return new(GameExitStage.World, GameExitAction.OpenMenu, (uint)process) { SessionGeneration = generation };
            }, NoOpAppLogger.Instance, accepted.Add);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var pending = channel.ReadAsync(stop.Token);
        await capturing.Task.WaitAsync(stop.Token);
        Volatile.Write(ref scope, 11);
        finishCapture.SetResult();
        var published = await pending;
        Check(published.Stage == GameExitStage.World && published.ProcessId == 11 && accepted.SequenceEqual([published]),
            "采集中换进程时，晚到的退出结论不能发布或更新退出会话。");
    }

    internal static async Task HuntFeedbackRequiresNewPublicationAsync()
    {
        var reader = new FakeReader();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var initial = await provider.ReadHuntWorldPublicationAsync(stop.Token);
        using (provider.BeginAutomation())
        {
            reader.Fail = true;
            using var unavailable = new CancellationTokenSource(120);
            await Cancelled(() => provider.ReadWorldAsync(unavailable.Token));
        }
        Check(ReferenceEquals(initial.Value, await provider.ReadWorldAsync(stop.Token)),
            "退出动作确认后仍保留上次发布供普通观察使用");
        await provider.RunHuntStepAsync(async token =>
        {
            reader.Fail = true;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(150);
            await Cancelled(() => provider.ReadHuntWorldPublicationAsync(deadline.Token));
            reader.Fail = false;
            var next = await provider.ReadHuntWorldPublicationAsync(token);
            var last = await provider.ReadHuntWorldPublicationAsync(token);
            Check(next.Stamp.IsAfter(initial.Stamp) && last.Stamp.IsAfter(next.Stamp), "挂机反馈每轮都需要新版本");
        }, stop.Token);
    }

    internal static async Task OrdinaryHuntReadsHoldTheirPublicationAsync()
    {
        var target = Guid.NewGuid();
        var reader = new FakeReader
        {
            CombatRead = () => new(Frame(target), true),
            Monsters = new(new(Scope, [FreeMonster("已核实的怪", 15, 8)]), true),
            StatusRead = () => new(StatusFrame(), true)
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var world = await game.ReadWorldAsync(stop.Token);
        var combat = await game.ReadAsync(stop.Token);
        var monsters = await game.ReadMonstersAsync(stop.Token);
        var recovery = await provider.ReadRecoveryUiAsync(stop.Token);
        var status = await provider.ReadStatusAsync(stop.Token);
        reader.Fail = true;
        reader.StatusRead = () => throw new IOException("模拟状态技能短读");

        Check(ReferenceEquals(status, await provider.ReadStatusAsync(stop.Token)), "状态技能短读应返回原有正式快照。");
        Check(ReferenceEquals(monsters, await game.ReadMonstersInSessionAsync(Scope, stop.Token)), "搜怪分支应继续读取正式快照。");
        Check(ReferenceEquals(recovery, await provider.ReadRecoveryUiInSessionAsync(Scope, stop.Token)), "复活窗口读取应保留正式快照。");
        Check(ReferenceEquals(world, await game.ReadWorldAsync(stop.Token)), "世界读取应保留正式快照。");
        Check(ReferenceEquals(combat, await game.ReadAsync(stop.Token)), "战斗读取应保留正式快照。");
        Check(!await provider.TryStatusSkillAsync(status!, Hawk, HawkAction, stop.Token) && input.Keys.Count == 0,
            "保留的状态技能快照不能绕过 Provider 的发键复核。");
    }

    internal static async Task SessionLossLogsPreviousProcessAsync()
    {
        var reader = new FakeReader();
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        var input = new RecordingInput();
        var game = new DmaHuntSession(provider, input, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await game.ReadWorldAsync(stop.Token);
        reader.SessionMissing = true;
        reader.SessionReadIssue = new("world_pointer_zero", reader.Scope.ProcessId, reader.Scope.Module);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(260)))
            await Cancelled(() => game.ReadWorldAsync(deadline.Token));

        var loss = logger.Entries.SingleOrDefault(entry => entry.EventName == "skill.snapshot.read" &&
            Equals(entry.Fields["readStage"], "session"));
        Check(loss is not null && Equals(loss.Fields["previousProcessId"], reader.Scope.ProcessId) &&
            Equals(loss.Fields["processId"], reader.Scope.ProcessId) && Equals(loss.Fields["sessionIssue"], "world_pointer_zero"),
            "角色会话丢失应限频记录失效环节及原进程 ID。");

        reader.SessionReadIssue = new("player_guid_empty", reader.Scope.ProcessId, reader.Scope.Module);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(260)))
            await Cancelled(() => game.ReadWorldAsync(deadline.Token));
        var issues = logger.Entries.Where(entry => entry.EventName == "skill.snapshot.read").ToArray();
        Check(issues.Length == 2 && Equals(issues[1].Fields["readStage"], "session") &&
            Equals(issues[1].Fields["sessionIssue"], "player_guid_empty"),
            "限频期间出现新的会话失效环节时应立即记录。");

        reader.SessionMissing = false;
        reader.Scope = reader.Scope with { ProcessId = reader.Scope.ProcessId + 1 };
        reader.World = reader.World with { Session = reader.Scope };
        var world = await game.ReadWorldAsync(stop.Token);
        Check(world.Session == reader.Scope, "会话恢复时应继续发布当前角色快照。");
    }

    private sealed partial class FakeReader
    {
        internal SkillSessionReadIssue? SessionReadIssue;

        public SkillGameSession? GetSession(out SkillSessionReadIssue? issue)
        {
            issue = SessionMissing ? SessionReadIssue : null;
            return GetSession();
        }
    }

    internal static async Task StatusReadsWaitForFirstPublicationAfterSessionChangeAsync()
    {
        var frame = StatusFrame();
        var reader = new FakeReader { StatusRead = () => new(frame, true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await provider.ReadStatusAsync(stop.Token);
        reader.Scope = Scope with { World = Scope.World + 1 };
        reader.StatusRead = () => throw new IOException("模拟新角色的首读失败");
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
            await Cancelled(() => provider.ReadStatusAsync(deadline.Token));
        frame = frame with { Session = reader.Scope, Auras = [] };
        reader.StatusRead = () => new(frame, true);
        Check(ReferenceEquals(frame, await provider.ReadStatusAsync(stop.Token)), "换会话后只返回新会话已发布的状态，合法空光环立即生效。");
    }

    internal static void AccountDesktopReadsStayBehindSnapshotProviders()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("需要仓库源码以核查读数边界。");
        var vmm = Path.Combine(root.FullName, "Wow", "Infrastructure", "Vmm");
        var reload = File.ReadAllText(Path.Combine(vmm, "WowSkillReader.UiRecovery.cs"));
        Check(!reload.Contains("WowLoginWindows") && !reload.Contains("ReadForeground(") &&
            !typeof(GameUiReloadState).GetProperties().Any(property => property.Name == "Foreground"),
            "界面重载只依赖游戏快照，不应读取桌面前台或依赖 Windows 符号。");
        Check(!File.ReadAllText(Path.Combine(vmm, "WowRecoveryUi.Login.cs")).Contains("ReadAppForeground") &&
            typeof(CharacterSelectionView).GetProperty("Foreground") is null, "选角不依赖前台标志。");
        foreach (var name in new[] { "WowLoginSnapshotProvider.cs", "WowExitSnapshotProvider.cs", "WowLoginWindows.cs" })
        {
            var provider = File.ReadAllText(Path.Combine(vmm, name));
            Check(!new[] { "ReadForeground(", "ReadVerifiedForegroundWindow(", "WowDesktopPointerProvider",
                "win32kbase", "MapModule", "ReadWindows(" }.Any(provider.Contains),
                $"{name} 登录和退出不得依赖 Windows 桌面布局或前台窗口。");
        }
        foreach (var name in new[] { "WowGameLoginSession.cs", "WowGameExitSession.cs", "PlayerLogout.cs" })
        {
            var path = Path.Combine(vmm, name);
            var code = File.ReadAllText(path);
            Check(!new[] { "WowReadOnlyVmm", "WowSkillReader", "WowLoginWindows", ".MapModule(", ".ObserveGameExit(", ".ObserveCharacterSelection(", ".ObservePlayers(", ".ReadPlayers(", "IWowPlayerSource" }
                .Any(value => code.Contains(value, StringComparison.Ordinal)), $"{name} 只能使用快照 Provider 提供的读数和动作复核。");
        }
    }

    internal static void CombatCameraUsesPublishedWorld()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        var source = File.ReadAllText(Path.Combine(root!.FullName, "Wow", "Infrastructure", "Vmm", "DmaHuntSession.cs"));
        Check(source.Contains("snapshots.ReadHuntWorldPublicationAsync(") && source.Contains("world.PlayerInCombat") &&
            !new[] { "ObserveHuntWorld(", "CombatFlagsOffset", "WowSkillReader", "SkillObservation<", "ReadUncached(" }
                .Any(source.Contains), "右键切换只使用 Provider 发布的人物战斗状态");
    }

    internal static void CombatAmmoUsesPublishedSnapshots()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("需要仓库源码以核查战斗读数边界。");
        var adapter = Path.Combine(root.FullName, "Wow", "Infrastructure", "Vmm", "DmaHuntSession.Maintenance.cs");
        var hunt = Path.Combine(root.FullName, "Wow", "Application", "Hunting");
        foreach (var path in Directory.EnumerateFiles(hunt, "HuntController*.cs").Append(adapter))
        {
            var code = File.ReadAllText(path);
            Check(!new[] { "IWowCarriedArrowObservationSource", "ObserveRangedWeapon(", "ObserveCarriedArrows(",
                "ReadRangedWeapon(", "ReadCarriedArrows(", "ReadCombatAmmo(", "ObserveCombatAmmo(", "WowSkillUnits", "WowSkillReader", "SkillObservation<" }
                .Any(value => code.Contains(value, StringComparison.Ordinal)), $"{path} 必须通过 Provider 获取远程装备与箭量。");
        }
    }

    internal static void TransactionReadsStayBehindSnapshotProvider()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("需要仓库源码以核查交易读数边界。");
        var files = new[] { "DmaMerchantSale.Workflow.cs", "DmaMerchantSale.Maintenance.cs", "DmaAuctionListing.cs", "DmaAuctionScan.cs",
            "DmaHuntSession.Maintenance.cs", "DmaHuntSession.Discard.cs" };
        foreach (var name in files)
        {
            var code = File.ReadAllText(Path.Combine(root.FullName, "Wow", "Infrastructure", "Vmm", name));
            Check(!new[] { "IWowTransactionObservationSource", "SkillObservation<", "ObserveCarriedItem(", "ObserveRepairResult(",
                "ICommoditySource", "ObserveCommodity(", "IAuctionBrowseSource", "ObserveBrowse(",
                "IWowAuctionObservationSource", "ObserveAuction", "ObserveUiReload(", "WowRecoveryUi.", "ReadUiReload(",
                "ReadCarriedItemState(", "ReadRepairResult(" }.Any(value => code.Contains(value, StringComparison.Ordinal)),
                $"{name} 必须通过 Provider 确认交易结果。");
        }
    }

    internal static async Task SnapshotVersionsTrackPublicationAsync()
    {
        var monster = FreeMonster("已核实的怪", 15, 8);
        var reader = new FakeReader { Monsters = new(new(Scope, [monster]), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await provider.ReadMonsterPublicationAsync(stop.Token);

        reader.Fail = true;
        var held = await provider.ReadMonsterPublicationAsync(stop.Token);
        Check(ReferenceEquals(held, first), "整次短读继续返回上一份正式发布及其版本。");

        reader.Fail = false;
        reader.Monsters = new(new(Scope, []), false);
        Check(ReferenceEquals(first, await provider.ReadMonsterPublicationAsync(stop.Token)),
            "部分遍历且没有观察到任何对象时不能产生新版本。");
        var moved = monster with { Position = Point2 };
        reader.Monsters = new(new(Scope, [moved]), false);
        var partial = await provider.ReadMonsterPublicationAsync(stop.Token);
        Check(partial.Stamp.IsAfter(first.Stamp) && partial.Value.Units.Single() == moved,
            "可核实的局部更新可以产生新版本。");

        using var anotherProvider = new WowSkillSnapshotProvider(new FakeReader(), NoOpAppLogger.Instance);
        var anotherAccount = await anotherProvider.ReadMonsterPublicationAsync(stop.Token);
        Check(!partial.Stamp.IsAfter(anotherAccount.Stamp), "不同账号 Provider 的同名通道不能互相确认动作。");

        reader.SessionMissing = true;
        using (var noPublication = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
            await Cancelled(() => provider.ReadMonsterPublicationAsync(noPublication.Token));

        reader.SessionMissing = false;
        reader.Monsters = new(new(Scope, []), true);
        var empty = await provider.ReadMonsterPublicationAsync(stop.Token);
        Check(empty.Value.Units.Count == 0 && empty.Stamp.Version > partial.Stamp.Version &&
              !empty.Stamp.IsAfter(partial.Stamp), "重新进场后合法空列表有新版本，旧会话的确认条件已失效。");
        await provider.ResetGameSessionAsync(stop.Token);
        var rejoined = await provider.ReadMonsterPublicationAsync(stop.Token);
        Check(rejoined.Value.Session == empty.Value.Session && rejoined.Stamp.Generation != empty.Stamp.Generation,
            "显式重连后，即使重新识别到相同的角色和世界身份也必须换快照代次。");
    }

    internal static async Task LootDiagnosticsReleaseDeviceAsync()
    {
        var id = Guid.NewGuid();
        var loot = LootFrame(id, Point1, new(Point1, true, false));
        var reader = new FakeReader { Loot = new(loot, true) };
        using var stop = new CancellationTokenSource(5000);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = Directory.CreateTempSubdirectory("wow-loot-file-");
        try
        {
            using var log = new Wow.Infrastructure.Diagnostics.FileAppLogger(root.FullName, globalSettings: () =>
            {
                entered.TrySetResult();
                release.Wait(stop.Token);
                return new();
            });
            var input = new RecordingInput();
            using var provider = new WowSkillSnapshotProvider(reader, log);
            var game = new DmaHuntSession(provider, input, input);
            await game.ReadLootAsync(id, stop.Token);
            var sending = Task.Run(() => game.TryLootAsync(loot, HuntLootAction.Loot, stop.Token));
            await entered.Task.WaitAsync(stop.Token);
            var world = provider.ReadWorldAsync(stop.Token);
            var completed = await Task.WhenAny(world, Task.Delay(700, stop.Token)) == world;
            release.Set();
            await world;
            Check(await sending && completed && input.Keys.SequenceEqual(["F"]), "写回执日志时必须已释放设备。");
            var row = File.ReadLines(Path.Combine(root.FullName, "latest.log"))
                .Select(Wow.Infrastructure.Diagnostics.FileLogCodec.Parse).Single(e => e.EventName == "hunt.loot.input");
            Check(row.Fields["result"]?.ToString() == "acknowledged", "设备回执可从 R1 文件解码。");
        }
        finally { release.Set(); root.Delete(true); }
    }

    internal static async Task LootInputEvidenceAsync()
    {
        var id = Guid.NewGuid();
        var loot = LootFrame(id, Point1, new(Point1, true, false));
        var log = new InMemoryAppLogger();
        var reader = new FakeReader { Loot = new(loot, true) };
        var input = new RecordingInput { FailKeyPress = true };
        using var provider = new WowSkillSnapshotProvider(reader, log);
        var game = new DmaHuntSession(provider, input, input);
        using var stop = new CancellationTokenSource(5000);
        await game.ReadLootAsync(id, stop.Token);
        Check(!await game.TryLootAsync(loot, HuntLootAction.Loot, stop.Token, _ => false) && input.Keys.Count == 0,
            "射线拦截不能发键。");
        Check(await game.TryLootAsync(loot, HuntLootAction.Loot, stop.Token), "丢失回执仍应等待本次交互结果。");
        await game.ReadLootConfirmationAsync(id, stop.Token);
        await game.ReadLootConfirmationAsync(id, stop.Token);
        reader.Loot = new(loot with { Corpse = loot.Corpse! with { Lootable = false } }, true);
        await game.ReadLootConfirmationAsync(id, stop.Token);
        var events = log.Entries.Where(e => e.EventName == "hunt.loot.input").ToArray();
        Check(events.Any(e => e.Fields["result"] is "blocked" && e.Fields["reason"] is "line_blocked") &&
            events.Any(e => e.Fields["result"] is "unacknowledged" && e.Fields["error"] is string &&
                e.Fields["key"] is "F" && Equals(e.Fields["target"], id)), "复核拦截与设备无回执必须明确区分。");
        var sent = events.Single(e => e.Fields["result"] is "unacknowledged").Fields;
        var observations = log.Entries.Where(e => e.EventName == "hunt.loot.feedback").ToArray();
        Check(input.Keys.SequenceEqual(["F"]) && observations.Length == 2 &&
            observations.All(e => Equals(e.Fields["submittedVersion"], sent["submittedVersion"]) &&
                Equals(e.Fields["sessionGeneration"], sent["sessionGeneration"]) &&
                (long)e.Fields["snapshotVersion"]! > (long)sent["submittedVersion"]!) &&
            observations[0].Fields["lootable"] is true && observations[1].Fields["lootable"] is false,
            "仅在首次和结果变化时写同一笔交互的后续版本，不能重复发键。");
    }

    internal static async Task LootStepInterruptedAsync()
    {
        var id = Guid.NewGuid();
        var loot = LootFrame(id, Point1, new(Point1, true, false)) with
            { WindowOpen = true, OwnWindow = true, Limit = new(247834, 1, 1) };
        var log = new InMemoryAppLogger();
        var reader = new FakeReader { Loot = new(loot, true) };
        var input = new RecordingInput { OnKeyPress = _ => throw new IOException("lost during W") };
        using var provider = new WowSkillSnapshotProvider(reader, log);
        var game = new DmaHuntSession(provider, input, input);
        using var stop = new CancellationTokenSource(5000);
        await game.ReadLootAsync(id, stop.Token);
        try
        {
            await game.TryLootAsync(loot, HuntLootAction.StepAway, stop.Token);
            throw new Exception("发键异常应继续交给上层处理。");
        }
        catch (IOException) { }
        reader.Loot = new(loot with { WindowOpen = false, OwnWindow = false, Limit = null }, true);
        await game.ReadLootConfirmationAsync(id, stop.Token);
        var attempt = log.Entries.Single(e => e.EventName == "hunt.loot.input").Fields;
        var after = log.Entries.Single(e => e.EventName == "hunt.loot.feedback").Fields;
        Check(input.Keys.SequenceEqual(["W"]) && attempt["result"] is "interrupted" && attempt["stage"] is "keyboard" &&
            attempt["reason"] is "IOException" && attempt["itemId"] is 247834u && attempt["submittedVersion"] is long &&
            Equals(after["submittedVersion"], attempt["submittedVersion"]) && after["windowOpen"] is false,
            "W 发键中断也要保留物品、提交版本和后续关窗证据。");
    }

    internal static async Task LootConfirmationWaitsForNewPublicationAsync()
    {
        var id = Guid.NewGuid();
        var loot = LootFrame(id, Point1, new(Point1, true, false));
        var reader = new FakeReader { Loot = new(loot, true) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await game.ReadLootAsync(id, stop.Token);
        Check(await game.TryLootAsync(loot, HuntLootAction.Loot, stop.Token), "已经提交一次拾取。");
        reader.Fail = true;
        Check(ReferenceEquals(loot, await game.ReadLootAsync(id, stop.Token)), "普通读取仍可使用同一具尸体的发布缓存。");
        using (var noObservation = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
            await Cancelled(() => game.ReadLootConfirmationAsync(id, noObservation.Token));

        reader.Fail = false;
        reader.Loot = new(loot with { Corpse = loot.Corpse! with { Lootable = false } }, true);
        Check((await game.ReadLootConfirmationAsync(id, stop.Token))?.Corpse is { Lootable: false } && input.Keys.Count == 1,
            "同一具尸体的新读数恢复后可以确认，原交互未重复发送。");
    }

    internal static async Task StallSpellFeedbackRequiresDeviceAcknowledgementAsync()
    {
        var frame = Frame(Guid.NewGuid());
        var reader = new FakeReader { CombatRead = () => new(frame, true) };
        var input = new RecordingInput { FailKeyPress = true };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var recorded = new List<PublishedWowSnapshot<SkillCombatFrame>>();
        Task<SkillCombatFrame?> Cast() => provider.TryCastWithFeedbackAsync(frame, First.SpellId, recorded.Add, limit.Token);

        Check(await Cast() is not null && recorded.Count == 0, "设备未确认时继续原有技能结果确认，卡死流程不累计这次输入。");
        input.FailKeyPress = false;
        Check(await Cast() is not null && recorded.Count == 1 && recorded[0].Value.Target == frame.Target,
            "设备确认后只向卡死流程提供本次已发布的发键依据。");
    }
}
