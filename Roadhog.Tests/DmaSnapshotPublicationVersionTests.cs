using Roadhog.Core.Accounts;
using Roadhog.Core.Api;
using Roadhog.Core.Common;
using Roadhog.Core.Diagnostics;
using Roadhog.Core.Model;
using Roadhog.Infrastructure.Vmm;

internal static class DmaSnapshotPublicationVersionTests
{
    public static async Task InventoryAdvancesOnlyOnPublicationAsync()
    {
        var provider = new AionVmmGameApi(new AionVmmGameApiOptions(), NoOpRoadhogLogger.Instance);
        var context = new GameApiReadContext("account", 1, "Aion.bin", "device");
        var api = new FakeGameApi();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var reader = new RoadhogSnapshotReader(new AccountConfig(), api, NoOpRoadhogLogger.Instance, stop.Token);
        var now = DateTimeOffset.UtcNow;
        var item = new InventoryItemSnapshot(100, 1, "item", 7, 4, false, 24, 2, 90);
        var fields = new InventoryItemFieldValidity(true, true, true, true, true, true, true, true);

        api.InventoryReadResults.Enqueue(provider.StabilizeInventoryRead(context,
            new(InventoryReadCompleteness.Complete, [new(item, fields)], string.Empty), now));
        var first = await reader.ReadInventoryAsync();
        var fault = new InventoryReadResult(InventoryReadCompleteness.Failed, [], "inventory capture failed");
        var held = provider.StabilizeInventoryRead(context, fault, now.AddSeconds(1));
        api.InventoryReadResults.Enqueue(held);
        var fallback = await reader.ReadInventoryAsync();
        Require(fallback.Version == first.Version && ReferenceEquals(fallback.Value, first.Value),
            "failed inventory read returns the same published data and version");

        api.InventoryReadResults.Enqueue(provider.StabilizeInventoryRead(context,
            new(InventoryReadCompleteness.Partial, [], "inventory traversal failed before any item"), now.AddSeconds(2)));
        var noEvidence = await reader.ReadInventoryAsync();
        Require(noEvidence.Version == first.Version && ReferenceEquals(noEvidence.Value, first.Value),
            "partial inventory traversal with no observed items preserves the publication");

        api.InventoryReadResults.Enqueue(held);
        api.InventoryReadResults.Enqueue(provider.StabilizeInventoryRead(context,
            new(InventoryReadCompleteness.Partial, [new(item with { Count = 4, Name = "" }, fields with { Name = false })],
                "inventory name read failed"), now.AddSeconds(3)));
        var next = await reader.ReadInventoryAsync(first.Version);
        Require(next.Version == first.Version + 1 && next.Value.Single() is { Count: 4, Name: "item" } &&
            api.InventoryReadResults.Count == 0, "afterVersion skips the fallback and accepts one valid partial publication");

        api.InventoryReadResults.Enqueue(provider.StabilizeInventoryRead(context,
            fault with { Error = "Target process not found" }, now.AddSeconds(4)));
        api.InventoryReadResults.Enqueue(provider.StabilizeInventoryRead(context, fault, now.AddSeconds(5)));
        api.InventoryReadResults.Enqueue(provider.StabilizeInventoryRead(context,
            new(InventoryReadCompleteness.Complete, [], string.Empty), now.AddSeconds(6)));
        var empty = await reader.ReadInventoryAsync(next.Version);
        Require(empty.Version == next.Version + 1 && empty.Value.Count == 0 && api.InventoryReadResults.Count == 0,
            "session reset and cold failure do not publish; verified empty inventory is a new publication");
    }

    public static async Task ScalarPublicationIsSharedAcrossReadersAsync()
    {
        var store = new DmaStableSnapshotStore(AionVmmSnapshotChannels.Registry);
        var channel = AionVmmSnapshotChannels.Channel;
        var context = new GameApiReadContext("account", 1, "Aion.bin", "device");
        var now = DateTimeOffset.UtcNow;
        var value = new ChannelSnapshot(0, 3, 1, now);
        store.Resolve("other-session", channel, context, OperationResult<ChannelSnapshot>.Ok(value), now);
        var initial = store.Resolve("session", channel, context, OperationResult<ChannelSnapshot>.Ok(value), now);
        var fault = OperationResult<ChannelSnapshot>.Fail("channel capture fault");
        var held = store.Resolve("session", channel, context, fault, now.AddSeconds(1));
        var api = new FakeGameApi();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var firstReader = new RoadhogSnapshotReader(new AccountConfig(), api, NoOpRoadhogLogger.Instance, stop.Token);
        var secondReader = new RoadhogSnapshotReader(new AccountConfig(), api, NoOpRoadhogLogger.Instance, stop.Token);
        api.ChannelReadResults.Enqueue(initial.Result);
        api.ChannelReadResults.Enqueue(held.Result);

        var first = await firstReader.ReadChannelAsync();
        var fromOtherReader = await secondReader.ReadChannelAsync();
        Require(first.Version == initial.PublicationVersion && fromOtherReader.Version == initial.PublicationVersion &&
            ReferenceEquals(first.Value, fromOtherReader.Value), "both readers expose the provider's unchanged publication version");

        var changed = store.Resolve("session", channel, context,
            OperationResult<ChannelSnapshot>.Ok(value with { Index = 1 }), now.AddSeconds(2));
        api.ChannelReadResults.Enqueue(held.Result);
        api.ChannelReadResults.Enqueue(changed.Result);
        var next = await secondReader.ReadChannelAsync(first.Version);
        Require(next.Version == changed.PublicationVersion && next.Value.Number == 2 && api.ChannelReadResults.Count == 0,
            "waiting for the version observed by another reader receives only a new provider publication");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
