using System.Text.Json.Serialization;
using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal sealed record CleanupNpcBinding(uint EntryId, string Name, uint MapId)
{
    internal const double AuctionApproachReach = 6;

    public HuntRoutePoint? Position { get; init; }
    public bool SellsGoods { get; init; } = true;
    public bool CanRepair { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanAuction { get; init; }

    internal bool IsValid => EntryId != 0 && Name is { Length: > 0 and <= 128 } &&
        !string.IsNullOrWhiteSpace(Name) && !Name.Any(char.IsControl);
}

// A null NPC means the client has no eligible vendor, repair NPC, or auctioneer selected.
internal sealed record SelectedCleanupNpc(CleanupNpcBinding? Npc);
