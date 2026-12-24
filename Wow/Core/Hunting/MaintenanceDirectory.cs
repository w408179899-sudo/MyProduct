using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal interface IMaintenanceDirectory
{
    Task<MaintenanceDirectory?> ReadDirectoryAsync(HuntWorld frame, CancellationToken token);
}

internal sealed class MaintenanceDirectory(uint map, IReadOnlyList<CampNpc> live,
    IReadOnlyList<CampNpc> saved, IReadOnlyList<CampNpc> seeds)
{
    internal CleanupNpcBinding? Find(CampNpcServices service, HuntRoutePoint origin)
    {
        var npc = Nearest(live) ?? Nearest(saved) ?? Nearest(seeds);
        return npc is null ? null : new(npc.EntryId, npc.Name, map)
        {
            Position = npc.Position,
            SellsGoods = npc.Services.HasFlag(CampNpcServices.Vendor),
            CanRepair = npc.Services.HasFlag(CampNpcServices.Repair),
            CanAuction = npc.Services.HasFlag(CampNpcServices.Auction)
        };

        CampNpc? Nearest(IEnumerable<CampNpc> source) => source
            .Where(n => n.MapId == map && n.IsValid && n.Services.HasFlag(service))
            .MinBy(n => PathRecordingBuffer.Distance(origin, n.Position));
    }
}
