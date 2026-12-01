namespace Wow.Core.Paths;

internal sealed record CleanupNpcBinding(uint EntryId, string Name, uint MapId)
{
    internal bool IsValid => EntryId != 0 && Name is { Length: > 0 and <= 128 } &&
        !string.IsNullOrWhiteSpace(Name) && !Name.Any(char.IsControl);
}

// A null NPC means the client has no eligible merchant selected.
internal sealed record SelectedCleanupNpc(CleanupNpcBinding? Npc);
