using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct MonsterSession(RouteProcess Process, ulong World, ulong Manager, Guid Actor, uint Map);
internal readonly record struct MonsterObservation(Guid Id, NearbyMonster? Value, bool TargetObserved = true, HuntContact? Contact = null);
internal sealed record MonsterCapture(RouteProcess? Process, MonsterSession? Session = null,
    IReadOnlyList<MonsterObservation>? Observations = null, bool Complete = false, bool Invalidated = false, string? Issue = null);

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
                var input = capture(token);
                token.ThrowIfCancellationRequested();
                if (_session is { } current &&
                    (input.Invalidated || input.Process is { } process && process != current.Process ||
                     input.Session is { } next && next != current))
                {
                    _session = null;
                    _published = null;
                }

                if (!input.Invalidated && input.Session is { } session && input.Process == session.Process &&
                    input.Observations is { } observations)
                    Publish(session, observations, input.Complete);
                if (_published is { } snapshot) return snapshot.Values.ToArray();
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    private void Publish(MonsterSession session, IReadOnlyList<MonsterObservation> observations, bool complete)
    {
        if (!complete && _published is null && !observations.Any(observation => observation.Value is not null))
            return;

        var next = complete || _published is null ? new Dictionary<Guid, NearbyMonster>() : new(_published);
        foreach (var observation in observations)
        {
            if (observation.Value is { } unit)
                next[observation.Id] = unit;
            else if (observation.Contact is null)
                next.Remove(observation.Id);
        }

        _session = session;
        _published = next;
    }
}
