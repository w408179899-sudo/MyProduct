using Wow.Application.Hunting;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task DeferredMerchantReturnAsync()
    {
        var game = MaintenanceGame();
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var service = new MaintenanceFake(game) { Supplies = Supplies(0, 2000) };
        var item = new BagItem(Guid.NewGuid(), 2318, "轻皮", 0, null, 1, 6);
        service.OnService = (_, _, _) =>
        {
            service.HasPendingTrade = true;
            return Task.FromResult(new MerchantSaleResult(1, [], [], item));
        };
        var bot = new HuntController(Settings with { Maintenance = new() { CleanupNpc = Merchant(3488, 55) } },
            game, log, [], [], clock, new FakeHuntNavigation(), service);
        await TickUntilAsync(bot, clock, () => log.Entries.Any(e => e.EventName == "hunt.maintenance.resumed"));
        Check(game.World.Position.Point == Start && service.HasPendingTrade && service.TradeChecks > 0 &&
            service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]),
            "未确认出售应先关窗并返程，保留原单且不得重开商人。");
        var checks = service.TradeChecks;
        clock.Advance(3100);
        await bot.TickAsync(default);
        Check(service.TradeChecks > checks && service.HasPendingTrade && service.Work.Count == 1,
            "返程后仍须复查，不得向满包的同一角色重复提交。");
        service.AuctionPostConfirmed = true;
        service.Supplies = Supplies(2, 2000);
        await TickUntilAsync(bot, clock, () => !service.HasPendingTrade);
        Check(service.Work.Count == 1 && log.Entries.Any(e => e.EventName == "hunt.maintenance.trade_reconciled"),
            "迟到结果应解除挂起，商人只服务一次。");
    }

    internal static async Task AutomationSurveyAsync()
    {
        var unit = FreeMonster("候选", 15, 7);
        var reader = new FakeReader { Monsters = new(new(Scope, [unit]), true) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance)
            { HuntReadTimeout = TimeSpan.FromMilliseconds(200) };
        using var automation = provider.BeginAutomation();
        using var end = new CancellationTokenSource(4000);
        var game = new DmaHuntSession(provider, input, input);
        await provider.RunHuntStepAsync(async token =>
        {
            var initial = await provider.ReadHuntMonsterPublicationAsync(token);
            reader.MonsterRead = () => throw new IOException("整次搜怪失败");
            Check(ReferenceEquals(initial.Value, await game.ReadMonstersAsync(token)) &&
                (await provider.ReadHuntMonsterPublicationAsync(token)).Stamp == initial.Stamp,
                "普通搜怪可使用同会话原发布，不能推进版本。");
            Check(!await game.TryInputAsync(FrameWorld(), HuntInput.SelectEnemy, token, candidate: unit.Id) &&
                input.Keys.Count == 0, "旧怪物不能授权选怪。");
            Check(await game.FaceAsync(FrameWorld(), Point2, (_, _) => Task.FromResult(true), token) == HuntMove.Interrupted,
                "旧列表不能授权转向。");
            await RequireTimeout(game.ReadMonstersInSessionAsync(Scope, token));
            reader.MonsterRead = () => new(new(Scope, []), true);
            var cleared = await provider.ReadHuntMonsterPublicationAsync(token);
            Check(cleared.Value.Units.Count == 0 && cleared.Stamp.IsAfter(initial.Stamp), "完整空列表必须淘汰旧目标。");
            reader.MonsterRead = () => throw new IOException("切换角色后首读失败");
            reader.Scope = Scope with { Player = Guid.NewGuid() };
            await RequireTimeout(game.ReadMonstersAsync(token));
        }, end.Token);
        await provider.RunHuntStepAsync(_ =>
        {
            Check(provider.CanStartMovement, "上一轮的旧列表不能永久拦截下一轮移动。");
            return Task.CompletedTask;
        }, end.Token);

        static async Task RequireTimeout(Task read)
        {
            try { await read; }
            catch (HuntSnapshotTimeoutException ex) when (ex.Channel == "hunt.monsters") { return; }
            throw new InvalidOperationException("安全复查或新角色首读不可接受旧怪物列表。");
        }
    }

    private sealed partial class FakeReader : IWowCarriedArrowObservationSource, IWowMaintenanceSuppliesSource
    {
        internal int WeaponReads, AmmoReads;
        internal Func<SupplyParts, SkillObservation<MaintenanceSupplyFields>>? CheckSupplies;
        public SkillObservation<EquippedRangedWeapon> ObserveRangedWeapon(SkillGameSession session, CancellationToken token)
        {
            WeaponReads++;
            return new(new(session, 2824, 2, 2), true);
        }
        internal int CombatAmmoReads;
        public SkillObservation<CombatAmmoState> ObserveCombatAmmo(SkillGameSession session, CancellationToken token)
        {
            CombatAmmoReads++;
            return new(new(new(session, 2824, 2, 2), true), true);
        }
        public SkillObservation<CarriedArrowStock> ObserveCarriedArrows(SkillGameSession session, CancellationToken token)
        {
            AmmoReads++;
            return new(new(session, new(200), 0), true);
        }
        public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session,
            CancellationToken token) => CheckSupplies!(SupplyParts.All);
        public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session,
            SupplyParts parts, CancellationToken token) => CheckSupplies!(parts);
    }

    private sealed partial class FakeReader : ITrainerSource
    {
        internal int KnifeReads, LessonReads;
        public SkillObservation<KnifeStock> ObserveKnife(SkillGameSession session, CancellationToken token) =>
            ++KnifeReads == 1 ? throw new IOException("刀具格位短读") : new(new(true), true);
        public SkillObservation<SkinningBook> ObserveSkinning(CancellationToken token)
        {
            LessonReads++;
            return new(new(true), true);
        }
        public SkillObservation<TrainerUi> ObserveTrainer(SkillGameSession session, CancellationToken token) =>
            throw new InvalidOperationException("无待确认学习时不查训练窗口");
    }

    internal static async Task SkinningReadScopeAsync()
    {
        var reader = new FakeReader();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var frame = FrameWorld() with { PlayerLevel = 3 };
        await provider.CheckSkinningAsync(frame with { PlayerLevel = 2 }, default);
        Check(reader.KnifeReads == 0 && reader.LessonReads == 0, "低等级跳过剥皮检查");
        await provider.CheckSkinningAsync(frame, default);
        Check(reader.KnifeReads == 1 && reader.LessonReads == 0, "刀具格位未确认时不读专业技能");
        await provider.CheckSkinningAsync(frame, default);
        await provider.CheckSkinningAsync(frame, default);
        Check(reader.KnifeReads == 2 && reader.LessonReads == 1, "核实已完成后不再读刀具或专业");
    }

    internal static async Task AmmoSessionWithinSampleAsync()
    {
        var reader = new FakeReader();
        using var snapshots = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(3000);
        var token = stop.Token;
        await snapshots.ReadRangedWeaponAsync(token);
        await snapshots.ReadCombatAmmoAsync(token);
        await snapshots.ReadRangedWeaponAsync(token);
        await snapshots.ReadCombatAmmoAsync(token);
        Check(reader.WeaponReads == 1 && reader.AmmoReads == 0 && reader.CombatAmmoReads == 1, "同会话复用弹药和装备发布。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        Check((await snapshots.ReadCombatAmmoAsync(token)).Session == reader.Scope &&
            (await snapshots.ReadRangedWeaponAsync(token)).Session == reader.Scope, "采样间隔内换角色不得返回上个角色的箭量和装备。");
        Check(reader.WeaponReads == 1 && reader.CombatAmmoReads == 2,
            "新角色刚通过战斗弹药核实武器，整备不应立即重读远程槽");
        reader.Scope = reader.Scope with { ProcessId = Scope.ProcessId + 1 };
        Check((await snapshots.ReadRangedWeaponAsync(token)).Session == reader.Scope && reader.WeaponReads == 2,
            "换进程后远程武器必须重新采集。");
    }

    internal static async Task MaintenanceCheckScopeAsync()
    {
        var game = MaintenanceGame();
        game.World = game.World with { PlayerLevel = 9 };
        var input = new RecordingInput();
        var log = new InMemoryAppLogger();
        var clock = new Clock();
        var calls = new List<SupplyParts>();
        var reader = new FakeReader { Scope = game.World.Session };
        reader.CheckSupplies = parts =>
        {
            calls.Add(parts);
            var bags = parts.HasFlag(SupplyParts.Bags) ? new MaintenanceBagSpace(16, 4) : null;
            bool? damaged = calls.Count == 1 ? null : false;
            return new(new(reader.Scope, bags, null, damaged, damaged), false);
        };
        using var provider = new WowSkillSnapshotProvider(reader, log) { HuntReadTimeout = TimeSpan.FromMilliseconds(200) };
        var service = new DmaHuntSession(provider, input, input);
        var settings = Settings with { Maintenance = new() { RepairNpc = Merchant(3488, 60) } };
        var bot = new HuntController(settings, game, log, [], [], clock, new FakeHuntNavigation(), service);
        using var stop = new CancellationTokenSource(3000);
        await provider.RunHuntStepAsync(bot.TickAsync, stop.Token);
        Check(bot.State != HuntState.MaintenanceBlocked &&
            calls.SequenceEqual([SupplyParts.Durability, SupplyParts.Durability, SupplyParts.Bags]),
            "整备触发只核实空格和耐久，不能等待箭袋。");
        clock.Advance(16000);
        reader.CheckSupplies = parts => parts == SupplyParts.Bags
            ? throw new IOException("容量短读")
            : new(new(reader.Scope, null, null, false, false), true);
        await provider.RunHuntStepAsync(bot.TickAsync, stop.Token);
        Check(bot.State != HuntState.MaintenanceBlocked && !log.Entries.Any(e => e.EventName == "game.ui_reload.requested"),
            "容量短读不能阻塞已确认无需维修的角色或触发重载");
        clock.Advance(2500);
        reader.CheckSupplies = parts => new(new(reader.Scope, null, null, null, null), false);
        await provider.RunHuntStepAsync(bot.TickAsync, stop.Token);
        Check(bot.State == HuntState.MaintenanceBlocked && input.Keys.Count == 0,
            "本轮无法核实装备耐久时，上轮的完好状态不能放行主动打怪。");
    }

    internal static async Task PendingChannelBudgetAsync()
    {
        using var release = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource(4500);
        var log = new InMemoryAppLogger();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var reader = new FakeReader { WorldRead = () =>
        {
            Interlocked.Increment(ref count);
            entered.TrySetResult();
            release.Wait(stop.Token);
            return new(FrameWorld(), true);
        }};
        using var provider = new WowSkillSnapshotProvider(reader, log) { HuntReadTimeout = TimeSpan.FromMilliseconds(160) };
        async Task Expire(Task task)
        {
            try { await task; }
            catch (HuntSnapshotTimeoutException) { return; }
            throw new Exception("读取超时不应交付结果。");
        }
        try
        {
            var first = Expire(provider.ReadHuntWorldPublicationAsync(stop.Token));
            await entered.Task.WaitAsync(stop.Token);
            await first;
            await Task.WhenAll(Expire(provider.ReadHuntWorldPublicationAsync(stop.Token)),
                Expire(provider.ReadHuntMonsterPublicationAsync(stop.Token)));
            var stages = log.Entries.Where(e => e.EventName == "skill.snapshot.wait_timeout")
                .Select(e => e.Fields.GetValueOrDefault("waitStage") as string).ToHashSet();
            Check(count == 1 && stages.SetEquals(["capture", "channel", "device"]),
                "同通道未退出的读只能有一个，其他通道独立竞争设备，三种等待都须有界。");
            var waits = log.Entries.Where(e => e.EventName == "skill.snapshot.wait_timeout").ToArray();
            var owner = waits.Single(e => Equals(e.Fields["waitStage"], "capture")).Fields;
            Check(owner.GetValueOrDefault("readId") is long &&
                waits.All(e => Equals(e.Fields["deviceReadId"], owner["readId"]) &&
                    Equals(e.Fields["deviceChannel"], "hunt.world") && e.Fields["elapsedMs"] is long and > 0 &&
                    e.Fields["budgetMs"] is > 0d) &&
                waits.Select(e => e.Fields["readId"]).Distinct().Count() == 3,
                "跨通道等待必须关联实际占用设备的读取，保留独立编号和预算。");
        }
        finally { release.Set(); }
        reader.WorldRead = () => throw new IOException("持续短读");
        var world = Expire(provider.ReadHuntWorldPublicationAsync(stop.Token));
        var nearby = await provider.ReadHuntMonsterPublicationAsync(stop.Token);
        Check(nearby.Value.Session == Scope, "重试等待期间其他通道可正常前进。");
        await world;
        Check(log.Entries.Any(e => e.EventName == "skill.snapshot.read_released" &&
            Equals(e.Fields["readId"], log.Entries.First(x => x.EventName == "skill.snapshot.wait_timeout").Fields["readId"])) &&
            log.Entries.Last(e => e.EventName == "skill.snapshot.wait_timeout").Fields["attempts"] is int and > 1,
            "迟到采集退出时必须能对应原超时，持续短读记录重试次数。");
        using var missing = new CancellationTokenSource(90);
        await Cancelled(() => provider.ReadWorldAsync(missing.Token));
        using var early = new CancellationTokenSource(60);
        var timeouts = log.Entries.Count(e => e.EventName == "skill.snapshot.wait_timeout");
        await Cancelled(() => provider.ReadHuntWorldPublicationAsync(early.Token));
        Check(log.Entries.Count(e => e.EventName == "skill.snapshot.wait_timeout") == timeouts &&
            log.Entries.Any(e => e.EventName == "skill.snapshot.wait_cancelled" &&
                e.Fields.GetValueOrDefault("budgetMs") is 160d && e.Fields["channel"] is "hunt.world"),
            "调用者先取消时保留本轮读取预算，不能误报快照超时。");
    }

    internal static async Task VerifyMaintenanceScopeAsync()
    {
        foreach (var scenario in new[] { "full", "missing", "refill" })
        {
            var game = MaintenanceGame();
            var clock = new Clock();
            var service = new MaintenanceFake(game)
            {
                Supplies = Supplies(0, scenario == "full" ? 2000 : 200) with { NeedsRepair = true },
                QuiverTimeout = scenario == "missing"
            };
            var bot = new HuntController(HunterMeleeSettings(HuntMode.Free) with
            {
                Maintenance = new() { CleanupNpc = Merchant(3488, 55) }
            }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);
            service.OnService = (_, _, _) =>
            {
                service.Supplies = Supplies(4, 2000);
                return Task.FromResult(new MerchantSaleResult(1, [], [], null) { Arrows = ArrowSupplyOutcome.Full });
            };
            await TickUntilAsync(bot, clock, () => game.World.Position.Point == Start && service.Work.Count == 1);
            var refill = scenario == "refill";
            Check(service.Work.Single() == (MerchantServices.Sale | MerchantServices.Repair |
                (refill ? MerchantServices.Arrows : 0)) && service.FullSupplyReads == (refill ? 1 : 0),
                $"整备 {scenario} 必须按实际任务复核，箭袋短读不能放行买箭或拖住修理。");
        }
    }

    internal static async Task MaintenanceReadIssueAsync()
    {
        var reader = new FakeReader { CheckSupplies = _ => throw new IOException("整备整次短读") };
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, log) { HuntReadTimeout = TimeSpan.FromMilliseconds(180) };
        using var stop = new CancellationTokenSource(3000);
        try { await provider.ReadMaintenanceCheckAsync(stop.Token); }
        catch (HuntSnapshotTimeoutException) when (!stop.IsCancellationRequested) { }
        var fields = log.Entries.Single(e => e.EventName == "skill.snapshot.round").Fields;
        var timeout = log.Entries.Single(e => e.EventName == "skill.snapshot.wait_timeout").Fields;
        Check(fields.GetValueOrDefault("readId") is long readId && Equals(timeout["readId"], readId) &&
            timeout.GetValueOrDefault("captureMs") is long && timeout.GetValueOrDefault("retryMs") is long and > 0,
            "缺失字段必须能关联超时记录并区分采集与重试耗时。");
        Check(timeout.GetValueOrDefault("lastErrorType") is "IOException" && timeout["lastReason"] is "整备整次短读",
            "超时摘要保留最后一次异常，即使原始明细被限流。");
        Check(fields["required"] is 2 && fields["ready"] is 0 && fields["missing"] is "Bags, Durability" &&
            fields["snapshotVersion"] is null, "整备整次短读也应记录实际缺失字段，不能推进版本。");
    }

    internal static async Task VerifyBlockedFeedbackAsync(Func<Action, CancellationToken, Task> read)
    {
        using var release = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(5000);
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Block()
        {
            entered.TrySetResult();
            release.Wait(deadline.Token);
        }
        var result = Task.Run(() => read(Block, cancel.Token));
        bool returned;
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            cancel.Cancel();
            returned = await Task.WhenAny(result, Task.Delay(650, deadline.Token)) == result;
        }
        finally { release.Set(); }
        await Cancelled(() => result);
        Check(returned, "底层采集仍被阻塞时，调用者必须能按自己的确认期限退出。");
    }

    internal static async Task BlockedTaxiFeedbackAsync()
    {
        var reader = new FakeReader();
        var closed = new TaxiWindow(reader.Scope, new CursorSnapshot(default, new(0, 0, 1280, 720)),
            false, false, null, false, [], "", "");
        reader.TaxiWindowRead = () => closed;
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, log);
        using var stop = new CancellationTokenSource(5000);
        await provider.ReadTaxiWindowAsync(stop.Token);
        var before = await provider.DispatchTaxiInteractionAsync(_ => Task.CompletedTask, stop.Token);
        await VerifyBlockedFeedbackAsync((block, token) =>
        {
            reader.TaxiWindowRead = () => { block(); return closed; };
            return provider.ReadTaxiWindowAfterAsync(reader.Scope, before, token);
        });
        reader.TaxiWindowRead = () => closed;
        Check(await provider.ReadTaxiWindowAfterAsync(reader.Scope, before, stop.Token) == closed,
            "阻塞解除后可重新获取该次交互之后的新窗口。");
        Check(log.Entries.Any(e => e.EventName == "skill.snapshot.wait_cancelled" &&
            Equals(e.Fields["submittedVersion"], before.Version) && Equals(e.Fields["sessionGeneration"], before.Generation) &&
            Equals(e.Fields["waitStage"], "capture") && Equals(e.Fields["readId"], e.Fields["deviceReadId"])),
            "调用者取消确认时记录提交版本和仍未退出的设备读取。");
    }

    internal static async Task BlockedObservationAsync(string channel)
    {
        var reader = new FakeReader();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        await VerifyBlockedFeedbackAsync((block, token) =>
        {
            reader.StatusRead = () => { block(); return new(StatusFrame(), true); };
            reader.MonsterRead = () => { block(); return reader.Monsters; };
            reader.PoseRead = () => { block(); throw new IOException("镜头短读"); };
            reader.TaxiWindowRead = () => { block(); throw new IOException("窗口短读"); };
            reader.CharacterRead = () => new(new(Scope, "甲", 46, 3), true);
            reader.TaxiWalletRead = session => { block(); return new(session, 123); };
            return channel switch
            {
                "status" => provider.ReadStatusForMaintenanceAsync(token),
                "revival" => provider.ReadRevivalSurveyAsync(Scope, token),
                "pose" => provider.ReadMonsterViewAsync(Scope, token),
                "taxi" => provider.ReadTaxiRetryStateAsync(Scope, token),
                "wallet" => ((IWorkerSnapshotSource)provider).ReadCharacterAsync(token),
                _ => throw new ArgumentOutOfRangeException(nameof(channel))
            };
        });
    }

    internal static async Task SingleObservationBudgetAsync()
    {
        var log = new InMemoryAppLogger();
        var reader = new FakeReader();
        using var provider = new WowSkillSnapshotProvider(reader, log) { HuntReadTimeout = TimeSpan.FromMilliseconds(120) };
        using var stop = new CancellationTokenSource(5500);
        using var release = new ManualResetEventSlim();
        reader.StatusRead = () => { release.Wait(stop.Token); return new(StatusFrame(), true); };
        try
        {
            var pending = Task.Run(() => provider.RunHuntStepAsync(
                async ct => await provider.ReadStatusForMaintenanceAsync(ct), stop.Token));
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(1));
                throw new InvalidOperationException("未结束的采集不能交付状态。");
            }
            catch (HuntSnapshotTimeoutException error) when (error.Channel == "skill.status") { }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("单次状态读取不能一直等到挂机整步超时。");
            }
        }
        finally { release.Set(); }
        Check(log.Entries.Any(e => e.EventName == "skill.snapshot.wait_timeout" &&
            e.Fields.GetValueOrDefault("waitStage") is "capture"), "必须标明正在等待采集。");
        reader.StatusRead = () => throw new IOException("新一次短读");
        using var missing = new CancellationTokenSource(150);
        await Cancelled(() => provider.ReadStatusAsync(missing.Token));
    }
}
