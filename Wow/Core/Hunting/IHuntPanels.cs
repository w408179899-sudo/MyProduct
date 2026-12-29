namespace Wow.Core.Hunting;

internal interface ITravelSurveySource
{
    ValueTask<(bool Pending, HuntMonsters? Survey)> PollTravelSurveyAsync(HuntWorld frame, CancellationToken token);
}

internal interface IHuntMovementReadiness
{
    Task<bool> PrepareMovementPlanAsync(HuntWorld frame, CancellationToken token);
}

internal interface IHuntPanels
{
    Task UpdatePanelsAsync(HuntWorld frame, bool allowPanel, CancellationToken token);
    Task AfterLootAsync(HuntWorld frame, CancellationToken token);
    bool ViewingBags { get; }
}
