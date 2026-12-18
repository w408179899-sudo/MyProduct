using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Config;

internal static class WorkflowProbe
{
    internal static void Verify()
    {
        var folder = Directory.CreateTempSubdirectory("wow-workflow-");
        try
        {
            var store = new WorkerWorkflowStore(folder.FullName);
            var point = new HuntRoutePoint(1, 2, 3);
            var origin = new RoutePosition(1, point, DateTimeOffset.UnixEpoch);
            var stop = new HuntController.MerchantStop(new(12, "probe", 1), [point], MerchantServices.Repair);
            var state = new HuntController.Checkpoint(Guid.NewGuid(), 1, HuntMode.Free,
                new(point, [stop], null, HuntController.MaintenancePhase.Return, Waypoint: 3),
                new("maintenance", 45, origin, origin.CapturedAt, TimeSpan.FromMinutes(2), null),
                Hearthstone: new(origin, origin, origin, origin.CapturedAt));
            store.Save("hunt", state);
            var saved = store.Read<HuntController.Checkpoint>("hunt");
            if (saved?.Player != state.Player || saved.Trip is not { Waypoint: 3, Stops: [{ Npc.EntryId: 12 }] } ||
                saved.Flight != state.Flight || saved.Hearthstone != state.Hearthstone)
                throw new InvalidDataException("Hunt workflow round trip failed.");
        }
        finally { folder.Delete(true); }
    }
}
