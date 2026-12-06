namespace Wow.Core.Accounts;

internal sealed record SavedFreeHuntPoint(string Name, uint MapId, decimal X, decimal Y, decimal Z)
{
    internal FreeHuntStart ToStart() => new(MapId, new(X, Y, Z));
}

internal interface IFreeHuntPointStore
{
    IReadOnlyList<SavedFreeHuntPoint> Load();
    SavedFreeHuntPoint Save(string name, FreeHuntStart start);
}
