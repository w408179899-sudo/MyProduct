using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<CampNpcSurvey> CampNpcs = new("camp.npcs",
        (source, session, _, token) => ((IWowCampNpcObservationSource)source).ObserveCampNpcs(session, token),
        (observed, previous) => new(observed.Value.Session,
            observed.Value.Npcs.Concat(previous.Npcs).DistinctBy(npc => npc.ObjectId).ToArray()), Partitioned: true);

    public Task<CampNpcSurvey> ReadCampNpcsAsync(CancellationToken token) =>
        ReadAsync(CampNpcs, token, Guid.NewGuid());
}
