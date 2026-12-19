namespace Wow.Core.Hunting;

internal interface IHuntMovementPanels
{
    Task<bool> RetryMovementPanelsAsync(HuntWorld frame, CancellationToken token);
}

internal interface IHuntPanels
{
    Task UpdatePanelsAsync(HuntWorld frame, bool allowPanel, CancellationToken token);
    Task AfterLootAsync(HuntWorld frame, CancellationToken token);
    bool ViewingBags { get; }
}
