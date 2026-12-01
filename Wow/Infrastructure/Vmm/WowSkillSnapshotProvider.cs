using System.Collections.Immutable;
using Vmmsharp;
using Wow.Core.Diagnostics;
using Wow.Core.Input;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record SkillObservation<T>(T Value, bool Complete) where T : class
{
    public ImmutableArray<Guid> Removed { get; init; } = [];
}

internal interface IWowSkillObservationSource
{
    SkillGameSession? GetSession();
    SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token);
    SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token);
}

internal interface IWowCleanupNpcObservationSource
{
    SkillObservation<SelectedCleanupNpc> ObserveCleanupNpc(SkillGameSession session, CancellationToken token);
}

internal sealed class WowSkillSnapshotProvider(IWowSkillObservationSource reader, IAppLogger logger,
    IKeyboardInput? keyboard = null) : ISkillCombatSession, IDisposable
{
    // Private tokens form the sealed catalog. Each provider owns a single device and account session.
    private static readonly Channel<SkillCatalog> Catalog = new("catalog", (source, session, token) => source.ObserveCatalog(session, token), MergeCatalog);
    private static readonly Channel<SkillCombatFrame> Combat = new("combat", (source, session, token) => source.ObserveCombat(session, token), MergeCombat);
    private static readonly Channel<HuntWorld> World = new("hunt.world",
        (source, session, token) => ((IWowHuntObservationSource)source).ObserveHuntWorld(session, token), (now, _) => now.Value);
    private static readonly Channel<HuntMonsters> Nearby = new("hunt.monsters",
        (source, session, token) => ((IWowHuntObservationSource)source).ObserveHuntMonsters(session, token), MergeMonsters);
    private static readonly Channel<HuntPoseObservation> Pose = new("hunt.pose",
        (source, session, token) => ((IWowHuntObservationSource)source).ObserveHuntPose(session, token), MergePose);
    private static readonly Channel<SelectedCleanupNpc> CleanupNpc = new("cleanup.selected_npc",
        (source, session, token) => ((IWowCleanupNpcObservationSource)source).ObserveCleanupNpc(session, token), (now, _) => now.Value);
    private readonly Dictionary<object, object> _published = [];
    private readonly SemaphoreSlim _gate = new(1);
    private SkillGameSession? _session;
    private long? _lastIssue;

    internal Task<SkillCatalog> ReadCatalogAsync(CancellationToken token) => ReadAsync(Catalog, token);
    public Task<SkillCombatFrame> ReadAsync(CancellationToken token) => ReadAsync(Combat, token);
    internal Task<HuntWorld> ReadWorldAsync(CancellationToken token) => ReadAsync(World, token);
    internal Task<HuntMonsters> ReadMonstersAsync(CancellationToken token) => ReadAsync(Nearby, token);
    internal Task<SelectedCleanupNpc> ReadCleanupNpcAsync(CancellationToken token) => ReadAsync(CleanupNpc, token);
    internal async Task<(SkillGameSession Session, RouteFollowPose Pose)> ReadPoseAsync(CancellationToken token)
    {
        var value = await ReadAsync(Pose, token).ConfigureAwait(false);
        var fields = value.Fields;
        return (value.Session, new(fields.Position, fields.Camera!, fields.IsDead!.Value));
    }

    private async Task<T> ReadAsync<T>(Channel<T> channel, CancellationToken token) where T : class
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                Capture(channel, token);
                if (_published.TryGetValue(channel, out var cached) &&
                    cached is not (HuntPoseObservation { Fields.Camera: null } or HuntPoseObservation { Fields.IsDead: null })) return (T)cached;
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    public async Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected, uint spellId, CancellationToken token)
    {
        if (keyboard is null) throw new InvalidOperationException("技能预览会话无法发键。");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var observed = Capture(Combat, token, attempt => attempt.Value.Keys.GetValueOrDefault(spellId) is not null);
            if (observed is null || observed.Session != expected.Session || observed.Target != expected.Target ||
                observed.ReadyKey(spellId) is not { } key || key != expected.ReadyKey(spellId))
                return null;
            token.ThrowIfCancellationRequested();
            var input = await keyboard.PressKeyAsync(key, TimeSpan.FromMilliseconds(45), token).ConfigureAwait(false);
            if (!input.Success)
                logger.Warn("skill.input.unacknowledged", new Dictionary<string, object?> { ["spellId"] = spellId });
            return observed;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryHuntInputAsync(HuntWorld expected, Func<HuntWorld, CancellationToken, Task<bool>> dispatch,
        CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var observed = Capture(World, token);
            if (observed is null || observed.Session != expected.Session || observed.Life != expected.Life) return false;
            token.ThrowIfCancellationRequested();
            return await dispatch(observed, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private T? Capture<T>(Channel<T> channel, CancellationToken token,
        Func<SkillObservation<T>, bool>? mayDispatch = null) where T : class
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var session = reader.GetSession();
            ChangeSession(session);
            if (session is not { } scope) return null;
            var observed = channel.Observe(reader, scope, token);
            var current = reader.GetSession();
            ChangeSession(current);
            if (current != scope) return null;
            token.ThrowIfCancellationRequested();
            var value = observed.Value;
            if (!observed.Complete)
            {
                if (_published.TryGetValue(channel, out var prior)) value = channel.Merge(observed, (T)prior);
                else if (value is HuntMonsters { Units.Count: 0 }) return null;
            }
            if (value is HuntPoseObservation { Fields.Camera: null } or HuntPoseObservation { Fields.IsDead: null })
            {
                _published[channel] = value;
                return null;
            }
            if (value is SkillCatalog catalog && catalog.Slots.Any(slot => slot.Keys.IsDefault))
                value = (T)(object)(catalog with
                {
                    Slots = catalog.Slots.Select(slot => slot.Keys.IsDefault ? slot with { Keys = [] } : slot).ToImmutableArray()
                });
            _published[channel] = value;
            return mayDispatch?.Invoke(observed) == false ? null : value;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or VmmException or System.Text.DecoderFallbackException)
        {
            var now = Environment.TickCount64;
            if (_lastIssue is null || now - _lastIssue >= 5000)
            {
                _lastIssue = now;
                logger.Warn("skill.snapshot.read", new Dictionary<string, object?>
                {
                    ["channel"] = channel.Name, ["processId"] = _session?.ProcessId, ["reason"] = error.Message
                });
            }
            return null;
        }
    }

    private void ChangeSession(SkillGameSession? current)
    {
        if (_session == current) return;
        _published.Clear();
        _session = current;
    }

    private static SkillCatalog MergeCatalog(SkillObservation<SkillCatalog> observation, SkillCatalog prior)
    {
        var current = observation.Value;
        var old = prior.Slots.ToDictionary(slot => (slot.PetBar, slot.Slot, slot.Kind, slot.Id));
        var slots = current.Slots.Select(slot => slot.Keys.IsDefault &&
            (!slot.PetBar ? current.MainPage == prior.MainPage : true) &&
            old.TryGetValue((slot.PetBar, slot.Slot, slot.Kind, slot.Id), out var previous)
                ? slot with { Keys = previous.Keys } : slot).ToImmutableArray();
        return current with { Slots = slots };
    }

    private static SkillCombatFrame MergeCombat(SkillObservation<SkillCombatFrame> observation, SkillCombatFrame prior)
    {
        var current = observation.Value;
        return
        current.Target == prior.Target
            ? current with { Keys = prior.Keys.SetItems(current.Keys) }
            : current;
    }

    private static HuntMonsters MergeMonsters(SkillObservation<HuntMonsters> observation, HuntMonsters prior)
    {
        var units = prior.Units.ToDictionary(unit => unit.Id);
        foreach (var id in observation.Removed) units.Remove(id);
        foreach (var unit in observation.Value.Units) units[unit.Id] = unit;
        return observation.Value with { Units = units.Values.ToImmutableArray() };
    }

    private static HuntPoseObservation MergePose(SkillObservation<HuntPoseObservation> observation, HuntPoseObservation prior)
    {
        var fields = observation.Value.Fields;
        return observation.Value with
        {
            Fields = fields with { Camera = fields.Camera ?? prior.Fields.Camera, IsDead = fields.IsDead ?? prior.Fields.IsDead }
        };
    }

    public void Dispose() => _gate.Dispose();

    private sealed record Channel<T>(string Name,
        Func<IWowSkillObservationSource, SkillGameSession, CancellationToken, SkillObservation<T>> Observe,
        Func<SkillObservation<T>, T, T> Merge) where T : class;
}
