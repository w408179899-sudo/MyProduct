using Roadhog.Application;
using Roadhog.Application.Channels;
using Roadhog.Application.SemiAuto;
using Roadhog.Application.StationaryCombat;
using Roadhog.Application.Workers;
using Roadhog.Core.Accounts;
using Roadhog.Core.Api;
using Roadhog.Core.Common;
using Roadhog.Core.Diagnostics;
using Roadhog.Core.Model;

internal static class ChannelPeaceTests
{
    public static async Task ReadBudgetPreservesSubmittedTransitionAsync()
    {
        foreach (var died in new[] { false, true })
        {
            var h = new Harness();
            var controller = new FixedChannelController(h.Executor, h.Clock);
            h.Channel.ObserveLocation(3, 100, 1);
            h.Channel.StartAttempt(h.Clock.GetUtcNow());
            h.Api.TransitionRead = () => new(false, null, null, DateTimeOffset.UtcNow);
            var waiting = await controller.TickAsync(h.Context, h.Settings, h.Channel, h.Combat, () => Task.CompletedTask);
            Require(waiting.HasValue && h.Channel.AwaitingConfirmation && h.Executor.Requests.Count == 0,
                "a submitted transition retains its hold after a read yield and never resubmits while loading");
            h.Api.Channel = new ChannelSnapshot(died ? 0 : 2, 3, 100, DateTimeOffset.Now);
            if (died) h.Api.Player = h.Api.Player with { CurrentHp = 0 };
            h.Api.TransitionRead = () => new(true, h.Api.Player, h.Api.Channel, DateTimeOffset.UtcNow);
            var resumed = await controller.TickAsync(h.Context, h.Settings, h.Channel, h.Combat, () => Task.CompletedTask);
            Require(resumed == null && !h.Channel.AwaitingConfirmation && h.Executor.Requests.Count == 0 &&
                (died || h.Channel.Completed), "world-ready death yields to revival; arrival completes without a duplicate click");
        }
    }

    public static async Task WorkerSubmittedTransitionOwnsRecoveryAfterReadBudgetAsync()
    {
        foreach (var died in new[] { false, true })
        {
            var h = new Harness();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var context = new AccountWorkerContext(h.Context.Config, h.Api, h.Logger, new AccountRuntimeManager(h.Logger),
                new AccountWorkerOptions { TickInterval = TimeSpan.FromMilliseconds(10) }, stop.Token);
            var semi = new SemiAutoCombatController(h.Input);
            var stationary = new StationaryCombatController(h.Input, semi);
            var worker = new DefaultAccountWorkerLoop(h.Input, semi, stationary,
                fixedChannel: new FixedChannelController(h.Executor, h.Clock));
            var loadingHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var arrival = new TaskCompletionSource<ChannelTransitionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loadingReads = 0;
            var playerReadsAtSubmit = 0;
            var worldReadsAtSubmit = 0;
            var inputAtSubmit = 0;
            int ActiveInputCount() => h.Input.Keys.Count + h.Input.KeyDowns.Count +
                h.Input.MouseCommands.Count(command => !command.StartsWith("up:", StringComparison.Ordinal));

            h.Executor.BeforeReturn = _ =>
            {
                if (h.Executor.Requests.Count != 1) return;
                playerReadsAtSubmit = h.Api.PlayerReadCount;
                worldReadsAtSubmit = h.Api.WorldObjectReadCount;
                inputAtSubmit = ActiveInputCount();
                h.Api.TransitionReadAsync = token =>
                {
                    if (Interlocked.Increment(ref loadingReads) == 1)
                        return Task.FromResult(new ChannelTransitionSnapshot(false, null, null, DateTimeOffset.UtcNow));
                    loadingHeld.TrySetResult();
                    return arrival.Task.WaitAsync(token);
                };
            };
            h.Executor.ExceptionToThrow = new SnapshotReadBudgetExceededException("channel_transition");
            var work = worker.RunAsync(context);
            try
            {
                bool Saw(string name) => h.Logger.Entries.Any(entry => entry.EventName == name);
                async Task Until(Func<bool> ready)
                {
                    while (!ready())
                    {
                        if (work.IsCompleted) await work;
                        await Task.Delay(10, stop.Token);
                    }
                }

                await Until(() => Saw("fixed_channel.wait.peace"));
                h.Clock.Advance(FixedChannelController.RequiredPeaceDuration);
                await loadingHeld.Task.WaitAsync(stop.Token);
                Require(Saw("worker.read_budget.yield") && h.Executor.Requests.Count == 1,
                    "one attempted submission yields and continues observing the loading scene");
                Require(h.Api.PlayerReadCount == playerReadsAtSubmit && h.Api.WorldObjectReadCount == worldReadsAtSubmit,
                    "life guard and normal work cannot read the old scene while channel confirmation owns the worker");
                Require(ActiveInputCount() == inputAtSubmit,
                    "loading preserves the input hold after the budget yield");

                h.Api.Channel = h.Api.Channel with { Index = 2 };
                if (died) h.Api.Player = h.Api.Player with { CurrentHp = 0 };
                arrival.SetResult(new(true, h.Api.Player, h.Api.Channel, DateTimeOffset.UtcNow));
                await Until(() => died ? Saw("player_life.death.detected") :
                    Saw("fixed_channel.target_confirmed") && h.Api.PlayerReadCount > playerReadsAtSubmit);
                Require(h.Executor.Requests.Count == 1 && (!died || !Saw("fixed_channel.target_confirmed")),
                    "ready death hands off to revival; ready arrival resumes normal work after exactly one submission");
            }
            finally
            {
                stop.Cancel();
                try { await work.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
    }

    public static async Task SelectedTargetIsNotCombatAsync()
    {
        var h = new Harness();
        h.Api.TargetEntityId = 807;
        h.Api.TargetOwnServerObjectId = 2147529918;
        h.Api.TargetCurrentHp = h.Api.TargetMaxHp = 172;
        await h.Tick();
        Require(!h.Combat.Fighting && h.Combat.CurrentTargetEntityId == 0,
            "startup selection alone must not become a fight");
        await h.Tick(14);
        Require(h.Executor.Requests.Count == 0, "selected idle target still requires fifteen seconds of peace");
        await h.Tick(1);
        Require(h.Executor.Requests.Count == 1, "selected non-attacking live target must not starve channel correction");
        Require(h.Input.Keys.IsEmpty, "idle selection must not trigger attacks or target-changing keys");
    }

    public static async Task AbandonedSelectedTargetAllowsPeaceAsync()
    {
        var h = new Harness();
        h.Api.TargetEntityId = 807;
        h.Api.TargetOwnServerObjectId = 2147529918;
        h.Api.TargetCurrentHp = h.Api.TargetMaxHp = 172;
        h.Combat.Fighting = true;
        h.Combat.SetCurrentTarget(807, 2147529918);
        h.Combat.MarkCandidate(807, 2147529918, DateTimeOffset.Now);
        await h.Tick();
        Require(h.Combat.Fighting && h.Executor.Requests.Count == 0, "active script fight must still block switching");
        // Match the existing stalled-target exclusion transition; the game keeps its selection.
        h.Combat.TemporarilyExcludeTarget(807, 2147529918, DateTimeOffset.Now.AddMinutes(1), DateTimeOffset.Now.AddMinutes(1).AddSeconds(1));
        h.Combat.ClearTarget();
        await h.Tick(1);
        await h.Tick(14);
        Require(h.Executor.Requests.Count == 0, "abandonment must start a new full peace observation");
        await h.Tick(1);
        Require(h.Executor.Requests.Count == 1 && h.Api.TargetEntityId == 807 && h.Api.TargetCurrentHp == 172,
            "abandoned target remaining selected must not reset peace forever");
    }

    public static async Task SelectedTargetThreatGuardsAsync()
    {
        var h = new Harness();
        h.Api.TargetEntityId = 807;
        h.Api.TargetOwnServerObjectId = 2147529918;
        h.Api.TargetIsTargetingLocalPlayer = true;
        Require((await ChannelSwitchSafety.ReadAsync(h.Context.Snapshots, h.Combat)).Busy,
            "selected attacker must block even when absent from the world list");
        h.Api.TargetIsTargetingLocalPlayer = false;
        h.Api.LocalServerObjectId = 1234;
        h.Api.TargetServerObjectId = 1234;
        Require((await ChannelSwitchSafety.ReadAsync(h.Context.Snapshots, h.Combat)).Busy,
            "explicit local server-object targeting must block without the convenience flag");
        h.Api.LocalServerObjectId = 0;
        h.Api.TargetServerObjectId = 5678;
        h.Combat.LocalCombatSidePetServerObjectId = 5678;
        Require((await ChannelSwitchSafety.ReadAsync(h.Context.Snapshots, h.Combat)).Busy,
            "selected pet attacker must still block channel input");
        h.Api.TargetServerObjectId = 0;
        Require(!(await ChannelSwitchSafety.ReadAsync(h.Context.Snapshots, h.Combat)).Busy,
            "selection with no attack evidence must allow peace observation");
    }

    public static async Task SelfSelectionDoesNotBlockChannelPeaceAsync()
    {
        var h = new Harness();
        const uint localServerObjectId = 1879053259;
        h.Api.TargetEntityId = ushort.MaxValue;
        h.Api.TargetOwnServerObjectId = localServerObjectId;
        h.Api.TargetServerObjectId = localServerObjectId;
        h.Api.LocalServerObjectId = localServerObjectId;
        h.Api.TargetObjectType = LockedTargetSnapshot.PlayerObjectType;
        h.Api.TargetCurrentHp = h.Api.TargetMaxHp = 100;
        h.Api.TargetIsTargetingLocalPlayer = true;

        Require(!(await ChannelSwitchSafety.ReadAsync(h.Context.Snapshots, h.Combat)).Busy,
            "selecting the local player must not count as an incoming attacker");
        h.Api.WorldObjects = new[] { Monster(200, true) };
        Require((await ChannelSwitchSafety.ReadAsync(h.Context.Snapshots, h.Combat)).Busy,
            "self selection must still inspect nearby attackers targeting the player");
        h.Combat.LocalCombatSidePetServerObjectId = 5678;
        h.Api.WorldObjects = new[] { Monster(200, false) with { TargetServerObjectId = 5678 } };
        Require((await ChannelSwitchSafety.ReadAsync(h.Context.Snapshots, h.Combat)).Busy,
            "self selection must still inspect nearby attackers targeting the pet");
        h.Combat.LocalCombatSidePetServerObjectId = 0;
        h.Api.WorldObjects = new[] { Monster(300, false) };
        await h.Tick();
        await h.Tick(14);
        Require(h.Executor.Requests.Count == 0, "self selection still requires fifteen seconds of peace");
        await h.Tick(1);
        Require(h.Executor.Requests.Count == 1, "self selection must allow the channel attempt after peace");

        h.Api.TargetOwnServerObjectId = localServerObjectId + 1;
        Require((await ChannelSwitchSafety.ReadAsync(h.Context.Snapshots, h.Combat)).Busy,
            "a different player targeting the local player must still block channel switching");
    }

    public static async Task FinishCurrentThenReservePeaceAsync()
    {
        var h = new Harness();
        h.Api.TargetEntityId = 100;
        h.Api.TargetOwnServerObjectId = 100;
        h.Combat.Fighting = true;
        h.Combat.SetCurrentTarget(100, 100);
        h.Combat.MarkCandidate(100, 100, DateTimeOffset.Now);
        await h.Tick();
        Require(h.Combat.Fighting && h.Combat.CurrentTargetEntityId == 100, "deadline must preserve current locked fight");
        Require(h.Channel.WaitingForPeace && h.Executor.Requests.Count == 0, "must wait for current fight before switching");
        Require(!h.Combat.NextTargetPreAim.IsWorkerRunning, "must not pre-aim the next monster while draining combat");
        h.Api.TargetCurrentHp = 0;
        await h.Tick(20);
        Require(!h.Combat.Fighting, "current kill must finish through ordinary combat cleanup");
        await h.Tick(1);
        await h.Tick(14);
        Require(h.Executor.Requests.Count == 0 && h.Combat.CandidateEntityId == 0, "nearby monsters must not be acquired during fifteen second wait");
        Require(!h.Input.Keys.Contains("Tab"), "peace hold must not tab to another monster");
        await h.Tick(1);
        Require(h.Executor.Requests.Count == 1 && !h.Channel.WaitingForPeace && !h.Combat.ChannelSwitchPending,
            "failed switch must release hold and permit normal work immediately");
        Require(h.NormalWorkAllowed == 1, "normal work is blocked only while reserving peace");
        await h.Tick(59);
        Require(!h.Channel.WaitingForPeace && h.NormalWorkAllowed == 2, "normal hunting continues until retry deadline");
        h.Api.TargetEntityId = 200;
        h.Api.TargetOwnServerObjectId = 200;
        h.Api.TargetCurrentHp = 1000;
        h.Combat.Fighting = true;
        h.Combat.SetCurrentTarget(200, 200);
        h.Combat.MarkCandidate(200, 200, DateTimeOffset.Now);
        await h.Tick(1);
        Require(h.Channel.WaitingForPeace && h.Executor.Requests.Count == 1, "deadline starts a new quiet window");
        Require(h.Combat.Fighting && h.Combat.CurrentTargetEntityId == 200, "retry deadline must finish the newly active fight");
        h.Api.TargetCurrentHp = 0;
        await h.Tick(10);
        await h.Tick(1);
        await h.Tick(15);
        Require(h.Executor.Requests.Count == 2, "second attempt follows a full reserved peace window");
    }

    public static async Task IncomingDefenseRestartsPeaceAsync()
    {
        var h = new Harness();
        await h.Tick();
        await h.Tick(14);
        h.Api.WorldObjects = new[] { Monster(200, true) };
        h.Api.TargetEntityId = 200;
        h.Api.TargetOwnServerObjectId = 200;
        h.Api.TargetIsTargetingLocalPlayer = true;
        await h.Tick(1);
        Require(h.Combat.CandidateEntityId == 200 || h.Combat.CurrentTargetEntityId == 200,
            "incoming attacker must be selected during the reserved window");
        Require(h.Executor.Requests.Count == 0, "incoming attacker must prevent channel submission");
        h.Api.TargetCurrentHp = 0;
        h.Api.WorldObjects = new[] { Monster(300, false) };
        await h.Tick(1);
        await h.Tick(1);
        await h.Tick(14);
        Require(h.Executor.Requests.Count == 0, "peace must restart after the defense fight ends");
        await h.Tick(1);
        Require(h.Executor.Requests.Count == 1, "recovered peace must eventually permit channel submission");
        Require(h.Combat.CandidateEntityId != 300, "nearby aggressive but non-attacking monsters must not replace defense target");
    }

    public static async Task ReleaseAndExclusiveWorkAsync()
    {
        var h = new Harness();
        h.Combat.IsMovingForward = true;
        h.Combat.IsRightMouseDown = true;
        h.Combat.PathCombat.Start("route", new[] { new Vector3Snapshot(0, 0, 0), new Vector3Snapshot(10, 0, 0) }, 1);
        h.Combat.MarkCandidate(200, 200, DateTimeOffset.Now);
        await h.Tick();
        Require(h.Combat.CandidateEntityId == 0 && !h.Combat.IsMovingForward && !h.Combat.IsRightMouseDown,
            "unengaged candidate must not trap peace; movement must stop");
        Require(h.Combat.PathCombat.PointIndex == 1, "hold must preserve path progress");
        h.Settings.FixedChannelNumber = 0;
        await h.Tick(1);
        Require(!h.Combat.ChannelSwitchPending && h.NormalWorkAllowed == 1, "disabling fixed channel releases hold");
        h.Settings.FixedChannelNumber = 3;
        h.Combat.BagCleanup.StartDiscard(1, 2, 1);
        await h.Tick(1);
        Require(h.Combat.BagCleanup.Active && h.NormalWorkAllowed == 2, "active cleanup must continue through existing guarded flow");
        h.Combat.EnterDeathRecovery(DateTimeOffset.Now);
        var result = await h.Controller.TryTickChannelSwitchWaitAsync(h.Context, h.Plan, h.Semi, h.Combat);
        Require(result is null, "death recovery must never be blocked by peace reservation");
    }

    public static async Task WorkerActuallyHoldsAsync()
    {
        var h = new Harness();
        h.Api.TargetEntityId = 807;
        h.Api.TargetOwnServerObjectId = 2147529918;
        h.Api.TargetCurrentHp = h.Api.TargetMaxHp = 172;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var context = new AccountWorkerContext(h.Context.Config, h.Api, h.Logger, new AccountRuntimeManager(h.Logger),
            new AccountWorkerOptions { TickInterval = TimeSpan.FromMilliseconds(10) }, stop.Token);
        var semi = new SemiAutoCombatController(h.Input);
        var stationary = new StationaryCombatController(h.Input, semi);
        var worker = new DefaultAccountWorkerLoop(h.Input, semi, stationary,
            fixedChannel: new FixedChannelController(h.Executor, h.Clock));
        var task = worker.RunAsync(context);
        while (!h.Logger.Entries.Any(e => e.EventName == "fixed_channel.wait.peace") && !task.IsCompleted)
            await Task.Delay(20, stop.Token);
        Require(h.Logger.Entries.Any(e => e.EventName == "fixed_channel.wait.peace"), "real worker must enter hold branch");
        Require(!h.Logger.Entries.Any(e => e.EventName == "stationary_combat.target.selected"), "worker must not pass hold to ordinary target acquisition");
        stop.Cancel();
        try { await task; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(!h.Input.Keys.Contains("Tab"), "stopping during hold must not produce target input");
    }

    public static async Task WorkerDeathStillWinsAsync()
    {
        var h = new Harness();
        h.Api.Player = h.Api.Player with { CurrentHp = 0 };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var context = new AccountWorkerContext(h.Context.Config, h.Api, h.Logger, new AccountRuntimeManager(h.Logger),
            new AccountWorkerOptions { TickInterval = TimeSpan.FromMilliseconds(10) }, stop.Token);
        var semi = new SemiAutoCombatController(h.Input);
        var stationary = new StationaryCombatController(h.Input, semi);
        var worker = new DefaultAccountWorkerLoop(h.Input, semi, stationary,
            fixedChannel: new FixedChannelController(h.Executor, h.Clock));
        var task = worker.RunAsync(context);
        while (!h.Logger.Entries.Any(e => e.EventName == "player_life.death.detected") && !task.IsCompleted)
            await Task.Delay(20, stop.Token);
        stop.Cancel();
        try { await task; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(h.Logger.Entries.Any(e => e.EventName == "player_life.death.detected"), "life guard must process death with channel retry pending");
        Require(h.Executor.Requests.Count == 0 && !h.Logger.Entries.Any(e => e.EventName == "fixed_channel.wait.peace"),
            "dead player must neither switch channel nor enter the ordinary peace hold");
    }

    private static WorldObjectSnapshot Monster(ushort id, bool attacking) => new(id, id, "monster", "monster",
        new Vector3Snapshot(8, 0, 0), 8, 1000, 1000, IsTargetingLocalPlayer: attacking,
        AggressiveKnown: true, IsAggressiveToPlayer: true);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Harness
    {
        internal ScriptSettings Settings = new()
        {
            FixedChannelNumber = 3, MainMode = AccountMainMode.CustomCombat, CombatMode = AccountCombatMode.Stationary,
            Combat = new CombatScriptSettings { EnableLoot = false, SmartPreAimEnabled = true,
                HasStationaryCombatPosition = true, StationaryCombatRadius = 60 },
            Skills = new SkillScriptSettings { Mode = SkillConfigurationMode.ManualMapping }
        };
        internal FakeGameApi Api = new()
        {
            Player = new PlayerSnapshot(1, 0, "test", 100, 100, 100, 100, 0, new Vector3Snapshot(0, 0, 0), DateTimeOffset.Now, 90, 10, 90),
            TargetEntityId = 0, TargetOwnServerObjectId = 0, TargetServerObjectId = 0,
            TargetIsTargetingLocalPlayer = false, TargetPosition = new Vector3Snapshot(8, 0, 0),
            Channel = new ChannelSnapshot(1, 3, 100, DateTimeOffset.Now),
            WorldObjects = new[] { Monster(300, false) }
        };
        internal InMemoryRoadhogLogger Logger = new();
        internal RecordingKeyboardInput Input = new();
        internal ManualTimeProvider Clock = new();
        internal FixedChannelState Channel = new();
        internal StationaryCombatState Combat = new();
        internal SemiAutoCombatState Semi = new();
        internal RecordingFixedChannelSwitchExecutor Executor = new() { Result = OperationResult.Fail("cooldown") };
        internal StationaryCombatController Controller;
        internal AccountWorkerContext Context;
        internal SemiAutoSkillPlan Plan;
        internal int NormalWorkAllowed;
        private readonly FixedChannelController _channels;
        internal Harness()
        {
            Controller = new(Input, new SemiAutoCombatController(Input));
            Context = new(new AccountConfig { AccountName = "test", ScriptSettings = Settings }, Api, Logger,
                new AccountRuntimeManager(Logger), new AccountWorkerOptions(), CancellationToken.None);
            Plan = SemiAutoSkillPlan.FromSettings(Settings.Skills);
            _channels = new(Executor, Clock);
        }
        internal async Task Tick(double seconds = 0)
        {
            Clock.Advance(TimeSpan.FromSeconds(seconds));
            await _channels.TickAsync(Context, Settings, Channel, Combat, () => Controller.PrepareForChannelSwitchAttemptAsync(Context, Semi, Combat));
            await Controller.SetChannelSwitchPendingAsync(Context, Combat, Channel.WaitingForPeace);
            if (await Controller.TryTickChannelSwitchWaitAsync(Context, Plan, Semi, Combat) is null) NormalWorkAllowed++;
        }
    }
}
