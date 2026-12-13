using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<CampNpcSurvey> CampNpcs = new("camp.npcs",
        (source, session, _, token) => ((IWowCampNpcObservationSource)source).ObserveCampNpcs(session, token),
        (observed, previous) => new(observed.Value.Session,
            observed.Value.Npcs.Concat(previous.Npcs).DistinctBy(npc => npc.ObjectId).ToArray()), Partitioned: true);

    public async Task<CampNpcSurvey> ReadCampNpcsAsync(CancellationToken token)
    {
        var request = Guid.NewGuid();
        try { return await ReadAsync(CampNpcs, token, request).ConfigureAwait(false); }
        finally
        {
            // A manual scan is an independent partition and must not reuse a previous click's result.
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { _published.Remove((CampNpcs, request)); }
            finally { _gate.Release(); }
        }
    }
}
