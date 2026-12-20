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
        public bool RefreshUiCaches() { Refreshes++; return true; }
        public SkillObservation<WakePanel> ObserveWakePanel(SkillGameSession session, UiRemedy remedy, CancellationToken token) =>
            new(WakeRead!(remedy), true);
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
