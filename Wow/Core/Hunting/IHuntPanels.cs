namespace Wow.Core.Hunting;

internal interface IHuntPanels
{
    Task UpdatePanelsAsync(HuntWorld frame, bool allowPanel, CancellationToken token);
    Task AfterLootAsync(HuntWorld frame, CancellationToken token);
    bool ViewingBags { get; }
}
