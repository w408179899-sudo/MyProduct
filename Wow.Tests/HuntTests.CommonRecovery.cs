using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private sealed partial class FakeReader : IWowWakeSource, IWowMerchantInteractionSource
    {
        internal Func<MerchantSellUi>? RecoveryMerchantRead;
        internal MerchantInteraction? RecoveryMerchantTarget;
        public SkillObservation<MerchantInteraction> ObserveMerchantInteraction(SkillGameSession session,
            CancellationToken token, bool readFriendlyKey) => new(RecoveryMerchantTarget!, true);
        internal Func<UiRemedy, WakePanel>? WakeRead;
        internal int Refreshes;
        internal int PageChecks;
        public string DescribeReadPage(ulong address)
        {
            PageChecks++;
            return address == 0x12345 ? "compressed" : "unknown";
        }
        public bool RefreshUiCaches() { Refreshes++; return true; }
        public SkillObservation<WakePanel> ObserveWakePanel(SkillGameSession session, UiRemedy remedy, CancellationToken token) =>
            new(WakeRead!(remedy), true);
    }

    internal static async Task StartupKeyRecoveryAsync()
    {
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var source = new FakeReader();
        var ready = source.Startup;
        var bad = new SkillCatalog(1, [new(883, "召唤宠物", false)], [new(1, false, SkillBarActionKind.Spell, 883, [])]);
        source.Startup = new(bad, false)
        {
            UnobservedSkillKeys = [(1, false)], StartupKeyIssue = "slot=1 forward_key_table",
            StartupKeyFailure = new WowDmaShortReadException("short", 0x12345, 16, 0, 0)
        };
        source.PrepareRead = () =>
        {
            clock.Advance(1000);
            if (source.StartupReads == 5) source.Startup = ready;
        };
        using var provider = new WowSkillSnapshotProvider(source, log, clock: clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var started = Environment.TickCount64;
        var result = await provider.ReadStartupCatalogAsync(deadline.Token);
        Check(source.StartupReads == 6 && source.Refreshes == 1 && source.PageChecks == 1 &&
            Environment.TickCount64 - started >= 500 && result.Slots[0].Keys.SequenceEqual(["OemPlus"]),
            "启动短读须退避，只能在后续有效采集后返回，且不得反复刷新。");
        Check(log.Entries.Any(e => e.EventName == "skill.snapshot.read" &&
            Equals(e.Fields["readAddress"], "0x12345") && Equals(e.Fields["requestedBytes"], 16)) &&
            log.Entries.Any(e => e.EventName == "skill.snapshot.cache_refresh" &&
            Equals(e.Fields["pageType"], "compressed")), "启动键位失败保留读数和页面诊断。");
        Check(await provider.ReadStartupCatalogAsync(deadline.Token) == result && source.StartupReads == 6,
            "同会话复用已核验目录");
        source.Scope = Scope with { Player = Guid.NewGuid() };
        Check((await provider.ReadStartupCatalogAsync(deadline.Token)).Session == source.Scope && source.StartupReads == 7,
            "换角不得复用旧键位");
    }

    internal static async Task StartupCacheRecoveryAsync()
    {
        foreach (var mode in new[] { "prepare", "world", "inventory" })
        {
            var clock = new Clock();
            var fake = new FakeReader();
            using var provider = new WowSkillSnapshotProvider(fake, new InMemoryAppLogger(), clock: clock);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            int reads = 0;
            void Read()
            {
                clock.Advance(1000);
                if (++reads > 6) return;
                Check(fake.Refreshes == (reads <= 4 ? 0 : 1), "持续同址异常三秒后限频刷新 " + mode);
                if (mode == "inventory")
                    throw new InvalidDataException("type") { Data = { ["inventoryObjectTypeAddress"] = 123UL } };
                throw new WowDmaShortReadException("short", 123, 4, 0, null);
            }
            if (mode == "prepare") fake.PrepareRead = Read;
            if (mode == "world") fake.WorldRead = () => { Read(); return new(fake.World, true); };
            if (mode == "inventory")
            {
                fake.BagRead = () => { Read(); return new(new([]), true); };
                for (var tick = 1; tick <= 6; tick++)
                    Check(await provider.ReadDiscardCandidatesAsync(Scope, timeout.Token, true) is null && reads == tick,
                        "可选丢弃检查每轮至多采集一次，失败立即让出设备");
                Check(await provider.ReadDiscardCandidatesAsync(Scope, timeout.Token, true) is { Length: 0 },
                    "恢复后只返回通过校验的背包");
                fake.BagRead = () => throw new InvalidDataException("unavailable");
                Check(await provider.ReadDiscardCandidatesAsync(Scope, timeout.Token, true) is null,
                    "短读不能沿用上次的丢弃清单");
            }
            else
            {
                var world = await provider.ReadWorldAsync(timeout.Token);
                Check(world.Session == Scope && world.Life == fake.World.Life &&
                    world.Position == fake.World.Position, "恢复后发布当前角色世界快照 " + mode);
            }
            Check(reads == 7 && fake.Refreshes == 1, "缓存刷新不得跳过校验或反复执行 " + mode);
        }

        var time = new Clock();
        var reader = new FakeReader();
        using var snapshots = new WowSkillSnapshotProvider(reader, new InMemoryAppLogger(), clock: time);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var original = await snapshots.ReadWorldAsync(stop.Token);
        reader.WorldRead = () => throw new WowDmaShortReadException("old", 123, 4, 0, null);
        Check(ReferenceEquals(original, await snapshots.ReadWorldAsync(stop.Token)), "短读保留正式快照");
        time.Advance(3100);
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = reader.World with { Session = reader.Scope };
        var attempts = 0;
        reader.WorldRead = () => ++attempts == 1 ? throw new WowDmaShortReadException("new", 123, 4, 0, null)
            : new(reader.World, true);
        Check((await snapshots.ReadWorldAsync(stop.Token)).Session == reader.Scope &&
            attempts == 2 && reader.Refreshes == 0, "同进程换角不能继承旧角色的快照或失败计时");
    }

    internal static async Task MerchantRecoveryGuardAsync()
    {
        foreach (var mode in new[] { "closed", "changed", "opened", "combat", "popup", "unreadable" })
        {
            var clock = new Clock();
            var npc = Merchant(80, 0);
            var id = Guid.NewGuid();
            var fake = new FakeReader
            {
                RecoveryMerchantTarget = new(Scope, true, new(0, 0, 0), id, npc, null),
                SafeForReload = () => mode != "combat",
                UiReloadRead = () => new(Scope, (1, 2), false, 0)
            };
            var fail = true;
            fake.RecoveryMerchantRead = () => fail
                ? throw new WowDmaShortReadException("merchant", 123, 1, 0, null)
                    { Data = { ["panelFrame"] = "MerchantFrame", ["panelStep"] = "visibility" } }
                : new(Scope, default!, mode == "opened" ? id : Guid.Empty, mode == "popup", []);
            using var provider = new WowSkillSnapshotProvider(fake, new InMemoryAppLogger(), clock: clock);
            var presses = new List<string>();
            Task<bool> Press(string key, CancellationToken _) { presses.Add(key); return Task.FromResult(false); }
            await provider.RunHuntStepAsync(async token =>
            {
                await provider.TryMerchantInteractionAsync(fake.World, npc, Press, token);
                clock.Advance(3100);
                await provider.TryMerchantInteractionAsync(fake.World, npc, Press, token);
                Check(fake.Refreshes == 1 && presses.Count == 0, "商人短读不得直接交互");
                if (mode == "changed") fake.RecoveryMerchantTarget = fake.RecoveryMerchantTarget! with { Target = Guid.NewGuid() };
                fail = mode == "unreadable";
                var target = await provider.TryMerchantInteractionAsync(fake.World, npc, Press, token, id);
                Check((target == id) == (mode is "closed" or "opened"), "商人重试目标 " + mode);
                Check(mode == "closed" ? presses.SequenceEqual(["F"]) : presses.Count == 0, "商人重试按键 " + mode);
                await provider.TryMerchantInteractionAsync(fake.World, npc, Press, token, id);
                Check(presses.Count <= 1, "不能补发未确认的交互");
            }, default, (_, _) => Task.FromResult(false), press: Press);
        }
    }

    internal static async Task TestCommonRecoveryAsync(string scenario)
    {
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var fake = new FakeReader { FailFrameRead = true, SafeForReload = () => scenario != "combat" };
        var frame = scenario switch
        {
            "map" => "WorldMapFrame", "character" => "CharacterFrame", "spells" => "SpellBookFrame",
            "unknown" => "UnknownPanel", _ => "ContainerFrameCombinedBags"
        };
        fake.BadPanel = frame;
        var key = scenario switch { "map" => "M", "character" => "C", "spells" => "P", _ => "B" };
        bool? open = null;
        var reloads = 0;
        var keys = new List<string>();
        fake.UiReloadRead = () => new(fake.Scope, reloads == 0 ? (1UL, 2UL) : (3UL, 4UL), false, scenario == "chat" ? 1UL : 0UL);
        fake.WakeRead = remedy =>
        {
            Check(remedy == CommonRecovery.Strategy(frame, "visibility"), "incorrect recovery strategy");
            return new(fake.Scope, key, open, scenario != "unsafe");
        };
        using var provider = new WowSkillSnapshotProvider(fake, log, clock: clock);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var progress = new HuntProgressMonitor(clock);
        int selections = 0;
        Task Run() => provider.RunHuntStepAsync(async ct =>
        {
            if (scenario == "optional")
                await provider.TryPanelActionAsync(fake.Scope, true, (_, _) => Task.FromResult(true), ct);
            else
                await provider.TryHuntInputAsync(fake.World, (_, _) =>
                {
                    selections++;
                    return Task.FromResult(true);
                }, ct, action: HuntInput.SelectEnemyTab);
        }, timeout.Token, (_, _) =>
        {
            reloads++;
            fake.FailFrameRead = false;
            return Task.FromResult(true);
        }, null, (pressed, _) =>
        {
            keys.Add(pressed);
            if (scenario == "timeout") clock.Advance(30001);
            if (scenario == "cancel") timeout.Cancel();
            if (scenario == "switch") fake.Scope = fake.Scope with { Player = Guid.NewGuid() };
            if (scenario == "defense") fake.SafeForReload = () => false;
            if (open == true) { open = false; fake.FailFrameRead = false; }
            else open = true;
            return Task.FromResult(scenario != "lost_ack");
        }, progress);
        await Run();
        clock.Advance(2999);
        await Run();
        Check(fake.Refreshes == 0 && keys.Count == 0, "early recovery");
        clock.Advance(1);
        await Run();
        Check(fake.Refreshes == (scenario == "optional" ? 0 : 1) && keys.Count == 0, "passive refresh");
        clock.Advance(4999);
        await Run();
        Check(keys.Count == 0, "passive grace");
        if (scenario == "passive") fake.FailFrameRead = false;
        if (scenario == "trade")
        {
            var field = typeof(WowSkillSnapshotProvider).GetField("_pendingSale",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            field.SetValue(provider, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(field.FieldType));
        }
        clock.Advance(1);
        try
        {
            if (scenario == "concurrent") await Task.WhenAll(Run(), Run());
            else await Run();
        }
        catch (OperationCanceledException) when (scenario == "cancel" && timeout.IsCancellationRequested) { }
        var expected = scenario switch
        {
            "trade" or "combat" or "passive" or "unsafe" or "chat" or "unknown" or "optional" => 0,
            "switch" or "cancel" or "defense" or "timeout" => 1,
            _ => 2
        };
        Check(keys.Count == expected && keys.All(k => k == key) && reloads == (scenario is "unknown" or "timeout" ? 1 : 0),
            $"recovery {scenario}: {string.Join(",", keys)}, reloads={reloads}");
        if (expected == 2)
        {
            Check(open == false && log.Entries.Any(e => e.EventName == "recovery.ui" && Equals(e.Fields["stage"], "restored")),
                "not confirmed");
            var resumed = scenario == "concurrent" ? 1 : 0;
            Check(selections == resumed, "blocked Tab replayed");
            await Run();
            Check(selections == resumed + 1, "fresh Tab must resume");
            fake.FailFrameRead = true;
            await Run();
            clock.Advance(3001);
            await Run();
            clock.Advance(5000);
            await Run();
            Check(keys.Count == 2, "cooldown");
        }
        progress.SetUiRecovery(true);
        clock.Advance(61000);
        Check(progress.Poll(false) == HuntRecoveryAction.None, "watchdog interrupted recovery");
        clock.Advance(10000);
        Check(progress.Poll(false) == HuntRecoveryAction.RestartWorker, "watchdog never resumed");
    }
}
