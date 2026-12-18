using System.Drawing;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private sealed partial class FakeReader : IWowHuntReloadSource
    {
        internal Func<bool>? SafeForReload;
        public SkillObservation<HuntReloadSafety> ObserveHuntReloadSafety(Wow.Core.Skills.SkillGameSession session, CancellationToken token) =>
            new(new(session, SafeForReload?.Invoke() ?? (World.Life == HuntLife.Alive && World.OnTaxi == false &&
                !World.PlayerCastingOrChanneling && !World.Target.Defending)), true);
    }

    private sealed partial class FakeReader : IWowInventoryObservationSource
    {
        internal Func<SkillObservation<BagInventory>>? BagRead;
        public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token) =>
            BagRead!.Invoke();
        public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) =>
            throw new NotSupportedException();
    }

    internal static async Task CommonWaitReloadAsync()
    {
        foreach (var mode in new[] { "poseResolved", "pose", "bag", "loot", "firstWorld", "resolved", "switch",
                     "idle", "healthy", "blocked", "retry", "unconfirmed", "alternating" })
        {
            var clock = new Clock();
            var input = new RecordingInput();
            var log = new InMemoryAppLogger();
            var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
            var target = Guid.NewGuid();
            var failed = mode != "healthy";
            var attempts = 0;
            bool Waiting() => failed && (input.SubmittedText.Count == 0 || mode == "unconfirmed");
            reader.BagRead = () => Waiting() ? throw new IOException("背包短读") : new(new([]), true);
            reader.LootRead = (id, _) =>
            {
                Check(id == target, "复核和确认必须保留拾取分区");
                return Waiting() ? throw new IOException("拾取短读") :
                    new(new(Scope, reader.World.Position, HuntLife.Alive, id, default, default, null, false, false, false, false), true);
            };
            var poseReads = 0;
            reader.PoseRead = () => Waiting() ? throw new IOException("镜头短读") :
                ++poseReads % 2 == 1 ? new(new(Scope, new(Position(Start), null, false)), false) :
                new(new(Scope, new(Position(Point2), new(90, 10, Now.AddSeconds(1)), null)), false);
            reader.WorldRead = () => mode == "firstWorld" && Waiting() ? throw new IOException("世界短读") : new(reader.World, true);
            reader.CharacterRead = () => new(new(Scope, "路", 50, 3), true);
            reader.UiReloadRead = () => new(reader.Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
                mode == "blocked" || mode == "retry" && attempts < 10,
                input.Keys.Count(k => k == "Enter") % 2 == 1 ? 1UL : 0UL);
            using var provider = new WowSkillSnapshotProvider(reader, log, clock: clock) { HuntReadTimeout = TimeSpan.FromMilliseconds(70) };
            var restarts = 0;
            var tracker = new HuntStallTracker(() => restarts++, clock);
            var game = new DmaHuntSession(provider, input, input, logger: log, stall: tracker);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var last = mode switch { "retry" => 16, "unconfirmed" => 35, "blocked" => 30, _ => 6 };
            for (var i = 0; i <= last; i++)
            {
                if (i > 0) clock.Advance(mode == "idle" ? 7000 : 2000);
                if (mode == "alternating") target = Guid.NewGuid();
                if (mode == "switch" && i == 4) reader.Scope = Scope with { Player = Guid.NewGuid() };
                await game.RunStepAsync(async token =>
                {
                    try
                    {
                        if (mode is "loot" or "alternating") await provider.ReadLootAsync(target, token, forHunt: true);
                        else if (mode == "firstWorld") await game.ReadWorldAsync(token);
                        else if (mode is "pose" or "poseResolved") await provider.ReadHuntPosePublicationAsync(null, 500, token);
                        else await provider.ReadBagInventoryAsync(token);
                    }
                    catch (HuntSnapshotTimeoutException error)
                    {
                        Check(!error.MissingInitialWorldObjects, "首次超时应保留恢复机会");
                        attempts++;
                        if (mode is "resolved" or "poseResolved" && attempts == 6) failed = false;
                    }
                }, stop.Token);
                var expected = mode switch
                {
                    "bag" or "loot" or "firstWorld" or "unconfirmed" or "pose" when i >= 5 => 1,
                    "retry" when i >= 15 => 1,
                    _ => 0
                };
                Check(restarts == (i == last && mode is "blocked" or "unconfirmed" ? 1 : 0), $"重启时机 {mode} {i}");
                Check(input.SubmittedText.Count == expected &&
                    log.Entries.Count(e => e.EventName == "game.ui_reload.completed") == (mode == "unconfirmed" ? 0 : expected),
                    $"公共等待 {mode} 第 {i} 次应提交并确认 {expected} 次");
            }
        }
    }

    internal static async Task StaleReloadAsync()
    {
        foreach (var mode in new[] { "world", "nearby", "blocked", "resolved", "stop", "combat", "unsafe", "lateCombat", "trade", "switch", "chat" })
        {
            var clock = new Clock();
            var tracker = new HuntStallTracker(() => throw new Exception(), clock);
            var logger = new InMemoryAppLogger();
            var input = new RecordingInput();
            var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
            var fail = false;
            reader.WorldRead = () => fail && mode == "world" && input.SubmittedText.Count == 0 ?
                throw new IOException("world") : new(reader.World, true);
            reader.MonsterRead = () => fail && mode != "world" && input.SubmittedText.Count == 0 ?
                throw new IOException("nearby") : new(new(Scope, []), true);
            var guards = 0;
            reader.SafeForReload = () => mode == "unsafe" ? throw new IOException("guard") :
                mode != "combat" && (mode != "lateCombat" || ++guards < 3);
            reader.CharacterRead = () => new(new(Scope, "路", 48, 3), true);
            reader.UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
                mode == "blocked", mode == "chat" || input.Keys.Count(k => k == "Enter") % 2 == 1 ? 1UL : 0UL);
            using var provider = new WowSkillSnapshotProvider(reader, logger);
            var game = new DmaHuntSession(provider, input, input, logger: logger, stall: tracker);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            for (var i = 0; i <= 10; i++)
            {
                if (i > 0) clock.Advance(1000);
                fail = i > 0;
                await game.ReadWorldAsync(stop.Token);
                await game.ReadMonstersAsync(stop.Token);
            }
            Check(tracker.Progress.Poll(false) == HuntRecoveryAction.Local &&
                tracker.Progress.TakeAction() == HuntRecoveryAction.Local, "未交接故障");
            if (mode == "resolved") fail = false;
            if (mode == "switch") reader.Scope = Scope with { Player = Guid.NewGuid() };
            if (mode == "trade")
            {
                Rectangle repair = new(10, 10, 20, 20);
                reader.ReloadTestMerchant = new MerchantSellUi(Scope, new(repair.Location, new(0, 0, 1280, 720)), Guid.NewGuid(), false, [])
                {
                    Controls = new(0, 1, repair, Rectangle.Empty, Rectangle.Empty, Rectangle.Empty, [], [])
                };
                await provider.TryRepairAllAsync(reader.ReloadTestMerchant, repair, _ => Task.CompletedTask, stop.Token);
                Check(provider.HasPendingTrade(), "故障交接后出现待确认交易");
            }
            if (mode == "stop") stop.Cancel();
            try { await game.RecoverCharacterAsync(Scope, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (mode is "world" or "nearby")
            {
                await game.RecoverCharacterAsync(Scope, stop.Token);
                Check(input.SubmittedText.SequenceEqual(["/reload"]) &&
                    logger.Entries.Count(e => e.EventName == "game.ui_reload.completed") == 1, mode);
            }
            else if (mode == "lateCombat")
                Check(input.Keys.SequenceEqual(["Enter"]) && input.SubmittedText.Count == 0, "战斗开始后不得提交");
            else Check(input.Keys.Count == 0, mode);
            var reason = mode switch
            {
                "chat" => "chat_open", "unsafe" => "safety_unavailable",
                "blocked" => "ui_blocked", "combat" => "player_unsafe", _ => null
            };
            if (reason is not null)
            {
                Check(logger.Entries.Any(e => e.EventName == "game.ui_reload.skipped" &&
                    Equals(e.Fields["reason"], reason)), mode + " 应说明拦截原因");
            }
            if (mode == "combat")
            {
                var split = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
                split.SplitPlayerTable();
                split.SetPetCombat(false);
                reader.SafeForReload = () => split.AllowsHuntReload();
                for (var second = 11; second <= 30; second++)
                {
                    clock.Advance(1000);
                    await game.ReadMonstersAsync(stop.Token);
                    Check(tracker.Progress.Poll(false) == (second == 30 ? HuntRecoveryAction.Local : HuntRecoveryAction.None),
                        $"战斗结束后第 {second} 秒复核时机");
                }
                Check(tracker.Progress.TakeAction() == HuntRecoveryAction.Local, "战斗结束后交接第二次核验");
                await game.RecoverCharacterAsync(Scope, stop.Token);
                await game.RecoverCharacterAsync(Scope, stop.Token);
                Check(input.SubmittedText.SequenceEqual(["/reload"]) &&
                    logger.Entries.Count(e => e.EventName == "game.ui_reload.completed") == 1,
                    "角色脱战且其他页短读时只提交一次并确认新发布");
            }
        }
    }

    internal static void StaleAfterReload()
    {
        foreach (var restored in new[] { false, true })
        {
            var clock = new Clock();
            var monitor = new HuntProgressMonitor(clock);
            var generation = Guid.NewGuid();
            for (var i = 0; i <= 70; i++)
            {
                if (i != 0) clock.Advance(1000);
                if (i > 10 && i < 22) continue; // Confirmation holds the main loop for up to 12 s.
                monitor.ObservePublication(true, generation, restored && i >= 22 ? 2 : 1);
                monitor.WaitingForTargets();
                var expected = (i == 10 || restored && i is 32 or 52) ? HuntRecoveryAction.Local :
                    !restored && i == 70 ? HuntRecoveryAction.RestartWorker : HuntRecoveryAction.None;
                Check(monitor.Poll(false) == expected, $"重载后版本变化={restored} 第 {i} 秒");
                if (i == 10) monitor.ReloadSubmitted();
            }
        }
    }

    internal static void ReloadSafetyFields()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        Check(!memory.AllowsHuntReload(), "宠物战斗时不得重载");
        memory.SetPetCombat(false);
        Check(memory.AllowsHuntReload(), "存活且空闲可以重载");
        Check(!memory.AllowsHuntReload(verifyTaxi: false), "飞行布局不明确不能放行");
        memory.SetPlayerCombat(true);
        Check(!memory.AllowsHuntReload(), "角色战斗时不得重载");
        memory.SetPlayerCombat(false);
        memory.SetPlayerChannel(12, 100, 180);
        Check(!memory.AllowsHuntReload(), "引导技能时不得重载");
        memory.SetPlayerChannel(0, 0, 0);
        memory.SetReloadFlight(true);
        Check(!memory.AllowsHuntReload(), "飞行时不得重载");
        memory.SetReloadFlight(false);
        Check(memory.AllowsHuntReload(), "落地后重新确认");
        var split = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        split.SetPetCombat(false);
        split.SplitPlayerTable();
        Check(split.AllowsHuntReload(), "玩家所在页完整时仍可核验重载");
        split.SetPlayerCombat(true);
        Check(!split.AllowsHuntReload(), "分段读取仍须检查角色战斗");
        var missing = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        missing.SetPetCombat(false);
        missing.SplitPlayerTable(true);
        try { missing.AllowsHuntReload(); throw new Exception("玩家页缺失不得放行"); }
        catch (IOException) { }
        missing.SplitPlayerTable(duplicate: true);
        try { missing.AllowsHuntReload(); throw new Exception("可读页出现重复角色不得放行"); }
        catch (InvalidDataException) { }
    }

    internal static void RouteProgress()
    {
        foreach (var advancing in new[] { false, true })
        {
            var clock = new Clock();
            var monitor = new HuntProgressMonitor(clock);
            monitor.ObserveWorld(FrameWorld());
            for (var i = 1; i <= 60; i++)
            {
                clock.Advance(1000);
                monitor.Waypoint(new(50, 0, 0));
                var point = new HuntRoutePoint(advancing ? i * .2m : -(i % 2) * 4, 0, 0);
                monitor.ObserveWorld(FrameWorld() with { Position = Position(point) });
                var expected = advancing ? HuntRecoveryAction.None : i switch
                {
                    30 => HuntRecoveryAction.Local, 60 => HuntRecoveryAction.RestartWorker, _ => HuntRecoveryAction.None
                };
                Check(monitor.Poll(false) == expected, $"反复规划同一路点 {advancing} 第 {i} 秒");
            }
        }
    }

    internal static void Oscillation()
    {
        foreach (var walking in new[] { false, true })
        {
            var clock = new Clock();
            var monitor = new HuntProgressMonitor(clock);
            for (var i = 0; i <= 60; i++)
            {
                monitor.ObserveWorld(FrameWorld() with { Position = Position(new(walking ? i : i % 2 * 2, 0, 0)) });
                var expected = walking ? HuntRecoveryAction.None : i switch
                {
                    30 => HuntRecoveryAction.Local, 60 => HuntRecoveryAction.RestartWorker, _ => HuntRecoveryAction.None
                };
                Check(monitor.Poll(false) == expected, $"往返与行进 {walking} 第 {i} 秒");
                clock.Advance(1000);
            }
        }
    }

    internal static async Task HeldHuntReadsAsync()
    {
        foreach (var mode in new[] { "healthy", "nearby", "world", "both", "transient", "protected", "recovered" })
        {
            var clock = new Clock();
            var tracker = new HuntStallTracker(() => throw new Exception(), clock);
            var logger = new InMemoryAppLogger();
            var input = new RecordingInput();
            var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
            var fail = false;
            reader.WorldRead = () => fail && mode is "world" or "both" ?
                throw new IOException("世界短读") : new(reader.World, true);
            reader.MonsterRead = () => fail && mode != "world" ?
                throw new IOException("怪物短读") : new(new(Scope, []), true);
            using var provider = new WowSkillSnapshotProvider(reader, logger) { HuntReadTimeout = TimeSpan.FromMilliseconds(25) };
            var game = new DmaHuntSession(provider, input, input, logger: logger, stall: tracker);
            var bot = new HuntController(Settings with { Mode = HuntMode.Stationary }, game, logger, [], [],
                progressMonitor: tracker.Progress);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            for (var i = 0; i <= 120; i++)
            {
                fail = i > 0 && mode != "healthy" && (mode != "transient" || i < 10) && (mode != "recovered" || i <= 10);
                await bot.TickAsync(stop.Token);
                var action = tracker.Progress.Poll(mode == "protected");
                var expected = mode is "healthy" or "protected" or "transient" || mode == "recovered" && i > 10 ?
                    HuntRecoveryAction.None : i switch
                    {
                        10 or 30 => HuntRecoveryAction.Local, 60 => HuntRecoveryAction.RestartWorker, _ => HuntRecoveryAction.None
                    };
                Check(action == expected, $"{mode} 第 {i} 秒预期 {expected} 实际 {action}");
                if (i == 11 && mode == "recovered")
                    Check(tracker.Progress.TakeAction() == HuntRecoveryAction.None, "恢复后取消排队动作");
                if (action == HuntRecoveryAction.RestartWorker) break;
                clock.Advance(1000);
            }
            Check(input.Keys.Count == 0, "监控本身不发键");
        }
    }
}
