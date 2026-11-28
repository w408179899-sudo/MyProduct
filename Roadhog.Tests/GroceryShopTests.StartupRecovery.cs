using Roadhog.Application.Channels;
using Roadhog.Application.SemiAuto;
using Roadhog.Application.StationaryCombat;
using Roadhog.Application.Workers;
using Roadhog.Core.Accounts;
using Roadhog.Core.Api;
using Roadhog.Core.Common;
using Roadhog.Core.Diagnostics;
using Roadhog.Core.Input;
using Roadhog.Core.Model;
using Roadhog.Core.Paths;

internal static partial class GroceryShopTests
{
    public static async Task BackpackDiscardResumesStartupRouteAfterChannelTimeoutAsync()
    {
        using var trip = new Trip { AllowPreDiscard = true };
        trip.Stop.CancelAfter(TimeSpan.FromSeconds(25));
        trip.AddDiscardCandidates(13);
        trip.Api.InventoryCapacity = 15;
        trip.Api.Channel = trip.Api.Channel with { Count = 3 };
        trip.Api.Player = trip.Api.Player with
        {
            CurrentHp = 25, CurrentMp = 25, Position = new(200, 0, 0),
            CameraYawDegrees = 90, ActorYawDegrees = 90, CameraPitchDegrees = 10
        };
        var settings = trip.Config.ScriptSettings!;
        settings.MainMode = trip.Config.MainMode = AccountMainMode.CustomCombat;
        settings.CombatMode = AccountCombatMode.Stationary;
        settings.Combat.StationaryCombatRadius = 20;
        settings.FixedChannelNumber = 3;
        settings.Maintenance.BagCleanupEnabled = true;
        settings.Paths.RevivePathName = "revive";
        settings.Paths.TownReturnKey = "F8";
        var revive = new SharedPathDocument
        {
            Name = "revive", MapId = 1,
            Points = new() { new() { X = 0 }, new() { X = 30 }, new() { X = 150 } }
        };
        var press = trip.Input.AfterPress;
        trip.Input.AfterPress = key =>
        {
            press?.Invoke(key);
            if (key == "F8") trip.Api.Player = trip.Api.Player with { Position = new(1, 0, 0), CurrentHp = 100, CurrentMp = 100 };
        };
        var mouseDown = trip.Input.AfterMouseDown;
        var mouseUp = trip.Input.AfterMouseUp;
        trip.Input.AfterMouseDown = button => { if (button == RoadhogMouseButton.Left) mouseDown?.Invoke(button); };
        trip.Input.AfterMouseUp = button => { if (button == RoadhogMouseButton.Left) mouseUp?.Invoke(button); };
        var context = trip.Context;
        var clock = new ChannelTimeoutClock();
        var channel = new FixedChannelController(new ChannelTimeoutExecutor(context.Snapshots, trip.Logger, clock), clock);
        var semi = new SemiAutoCombatController(trip.Input);
        var combat = new StationaryCombatController(trip.Input, semi, new InMemorySharedPathStore(revive));
        var work = new DefaultAccountWorkerLoop(trip.Input, semi, combat, fixedChannel: channel, cleanupWorkflow: trip.Runner())
            .RunAsync(context);
        try
        {
            bool Saw(string name) => trip.Logger.Entries.Any(entry => entry.EventName == name);
            async Task Until(Func<bool> condition)
            {
                while (!condition())
                {
                    if (work.IsCompleted) await work;
                    await Task.Delay(10, trip.Stop.Token);
                }
            }

            await Until(() => Saw("fixed_channel.wait.peace"));
            Check(Saw("stationary_combat.startup_recovery.return.verify.ok") && trip.Discards == 13 && !trip.BagOpen,
                "confirm the startup recall and close the bag after thirteen local discards before the channel hold");
            Check(trip.ScrollClicks == 0 && trip.Follows == 0 && !trip.Input.KeyDowns.Contains("W"),
                "discard and channel hold do not start town travel or walking");
            clock.Advance(FixedChannelController.RequiredPeaceDuration);
            await Until(() => trip.Logger.Entries.Any(entry => entry.EventName == "stationary_combat.startup_recovery" ||
                entry.EventName == "stationary_combat.path_follow" && Equals(entry.Fields.GetValueOrDefault("targetX"), 150d)));

            var events = trip.Logger.Entries.ToArray();
            var timeout = Array.FindIndex(events, entry => entry.EventName == "channel_switch.no_loading");
            var resumed = Array.FindIndex(events, entry => entry.EventName == "stationary_combat.startup_recovery" &&
                Equals(entry.Fields.GetValueOrDefault("pathName"), "revive") &&
                Equals(entry.Fields.GetValueOrDefault("pointNumber"), 2));
            Check(timeout >= 0 && resumed > timeout, "after the channel timeout, resume the saved route toward its second point");
            Check(events.Any(entry => entry.EventName == "stationary_combat.startup_recovery.point_reached" &&
                Equals(entry.Fields.GetValueOrDefault("pointNumber"), 1)), "the confirmed recall entry is reached first");
            Check(!events.Any(entry => entry.EventName == "stationary_combat.startup_recovery.selected"),
                "local discard keeps the active route instead of picking a new entry");
        }
        catch (OperationCanceledException) when (trip.Stop.IsCancellationRequested)
        {
            throw new Exception($"worker timed out after {trip.Discards} confirmed discards. Events: " +
                string.Join(", ", trip.Logger.Entries.Select(entry => entry.EventName).Distinct()) +
                ". Recent: " + string.Join("; ", trip.Logger.Entries.TakeLast(10).Select(entry =>
                    entry.EventName + " " + System.Text.Json.JsonSerializer.Serialize(entry.Fields))));
        }
        finally
        {
            trip.Stop.Cancel();
            try { await work.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
        }
    }

    private sealed class ChannelTimeoutClock : TimeProvider
    {
        private long ticks = At(12).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref ticks, elapsed.Ticks);
    }

    private sealed class ChannelTimeoutExecutor(IRoadhogSnapshotReader snapshots, IRoadhogLogger logger, ChannelTimeoutClock clock)
        : IFixedChannelSwitchExecutor
    {
        public Task<OperationResult> ExecuteAsync(FixedChannelSwitchRequest request, CancellationToken cancellationToken) =>
            new ChannelTransitionWaiter(logger, clock, (delay, token) =>
            {
                token.ThrowIfCancellationRequested();
                clock.Advance(delay);
                return Task.CompletedTask;
            }).WaitAsync(snapshots, request.AccountName, request.TargetChannelNumber, request.MapId, cancellationToken);
    }
}
