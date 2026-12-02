using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal sealed record CleanupNpcBinding(uint EntryId, string Name, uint MapId)
{
    public HuntRoutePoint? Position { get; init; }
    public bool SellsGoods { get; init; } = true;
    public bool CanRepair { get; init; }

    internal bool IsValid => EntryId != 0 && Name is { Length: > 0 and <= 128 } &&
        !string.IsNullOrWhiteSpace(Name) && !Name.Any(char.IsControl);
}

// A null NPC means the client has no eligible vendor or repair NPC selected.
internal sealed record SelectedCleanupNpc(CleanupNpcBinding? Npc);
