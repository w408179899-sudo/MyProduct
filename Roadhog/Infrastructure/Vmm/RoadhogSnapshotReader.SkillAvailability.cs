using Roadhog.Core.Api;
using Roadhog.Core.Model;

namespace Roadhog.Infrastructure.Vmm;

internal sealed partial class RoadhogSnapshotReader : ISkillAvailabilitySnapshotReader
{
    public async Task<PublishedGameSnapshot<SkillAvailabilitySnapshot>> ReadSkillAvailabilityAsync(
        long afterVersion = 0,
        CancellationToken cancellationToken = default)
    {
        using var cancellation = SnapshotReadBudget.EnterCancellation(cancellationToken);
        return await ReadUntilPublishedAsync("skill_availability",
            stop => _gameApi is ISkillAvailabilityGameApi api
                ? api.ReadSkillAvailabilityAsync(_readContext, stop)
                : Missing<SkillAvailabilitySnapshot>("Skill availability provider is not installed."),
            afterVersion).ConfigureAwait(false);
    }
}
