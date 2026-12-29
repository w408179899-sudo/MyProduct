using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct MonsterSession(RouteProcess Process, ulong World, ulong Manager, Guid Actor, uint Map)
{
    internal SkillGameSession Game => new(Process.Pid, Process.ModuleBase, World, Actor, Map);
}
internal readonly record struct MonsterObservation(Guid Id, NearbyMonster? Value, bool TargetObserved = true, bool FactionObserved = true);
internal sealed record MonsterCapture(RouteProcess? Process, MonsterSession? Session = null,
    IReadOnlyList<MonsterObservation>? Observations = null, bool Complete = false, bool Invalidated = false, string? Issue = null,
    SkillGameSession? Owner = null, bool RevivalCoverageComplete = false, MonsterSlotReadIssue? SlotReadIssue = null,
    bool TraversalVerified = false, RadarPlayer[]? RadarPlayers = null, Guid[]? UnreadPlayers = null, IReadOnlySet<Guid>? VerifiedRoster = null);

internal static class MonsterSnapshotFields
{
    internal static NearbyMonster? Merge(NearbyMonster current, NearbyMonster? prior, bool factionObserved, Guid? target) =>
        target is not { } confirmed || (!factionObserved && prior is null) ? null : current with
        {
            Level = current.Level ?? prior?.Level,
            Rank = current.Rank ?? prior?.Rank,
            Aggressive = factionObserved ? current.Aggressive : prior!.Aggressive,
            Target = confirmed
        };
}

// A fixed, typed Stable channel. Its provider is owned by a single DMA connection.
internal sealed class MonsterSnapshotProvider(Func<CancellationToken, MonsterCapture> capture)
{
    private readonly SemaphoreSlim _gate = new(1);
    private MonsterSession? _session;
    private Dictionary<Guid, NearbyMonster>? _published;

    public async Task<NearbyMonster[]> ReadAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                MonsterCapture input;
                try { input = capture(token); }
                catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
                {
                    token.ThrowIfCancellationRequested();
                    if (_published is not null) return _published.Values.ToArray();
                    await Task.Delay(25, token).ConfigureAwait(false);
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (_session is { } current &&
                    (input.Invalidated || input.Process != current.Process ||
                     input.Owner is { } owner && owner != current.Game ||
                     input.Session is { } next && next != current))
                {
                    _session = null;
                    _published = null;
                }

                if (!input.Invalidated && input.Session is { } session && input.Process == session.Process &&
                    (input.Owner is null || input.Owner == session.Game) &&
                    input.Observations is { } observations && (_published is not null || input.Complete || input.TraversalVerified))
                    Publish(session, observations, input.Complete || input.TraversalVerified, input.VerifiedRoster);
                if (_published is { } snapshot) return snapshot.Values.ToArray();
                await Task.Delay(25, token).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    private void Publish(MonsterSession session, IReadOnlyList<MonsterObservation> observations, bool complete, IReadOnlySet<Guid>? roster)
    {
        var next = complete || _published is null ? new Dictionary<Guid, NearbyMonster>() : new(_published);
        if (!complete && roster != null)
            foreach (var id in next.Keys.Where(id => !roster.Contains(id)).ToArray()) next.Remove(id);
        foreach (var observation in observations)
        {
            if (observation.Value is null)
                next.Remove(observation.Id);
            else if (observation.Value is { } current && current.Id == observation.Id)
            {
                var previous = _published?.GetValueOrDefault(observation.Id);
                if (previous?.EntryId != current.EntryId) previous = null;
                var target = observation.TargetObserved ? current.Target : previous?.Target;
                if (MonsterSnapshotFields.Merge(current, previous, observation.FactionObserved, target) is { } value)
                    next[observation.Id] = value;
                else
                    next.Remove(observation.Id);
            }
        }

        if (!complete && _published is null && next.Count == 0) return;
        _session = session;
        _published = next;
    }
}
