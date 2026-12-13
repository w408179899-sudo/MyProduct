using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal interface IWorkerSnapshotSource
{
    Task<RoutePosition> ReadPositionAsync(CancellationToken token);
    Task<RoutePosition?> TryReadRadarPositionAsync(CancellationToken token);
    Task<HuntMonsters> ReadMonstersAsync(CancellationToken token);
    Task<SkillCatalog> ReadCatalogAsync(CancellationToken token);
    Task<SelectedCleanupNpc> ReadCleanupNpcAsync(CancellationToken token);
    Task<CampNpcSurvey> ReadCampNpcsAsync(CancellationToken token);
    Task<BagInventory> ReadBagInventoryAsync(CancellationToken token);
    Task<QuiverArrowStock> ReadQuiverArrowStockAsync(CancellationToken token);
    Task<CharacterIdentity> ReadCharacterAsync(CancellationToken token);
}

internal sealed class WorkerSnapshotAccess
{
    internal const string Position = "snapshot.position";
    internal const string RadarPosition = "snapshot.radarPosition";
    internal const string Monsters = "snapshot.monsters";
    internal const string Skills = "snapshot.skills";
    internal const string CleanupNpc = "snapshot.cleanupNpc";
    internal const string CampNpcs = "snapshot.campNpcs";
    internal const string BagInventory = "snapshot.bagInventory";
    internal const string QuiverArrows = "snapshot.quiverArrows";
    internal const string Character = "snapshot.character";

    private readonly object _gate = new();
    private ActiveSession? _active;

    internal async Task<T> WhileActiveAsync<T>(IWorkerSnapshotSource source, Func<Task<T>> work, CancellationToken token)
    {
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(token);
        var current = new ActiveSession(source, closing.Token);
        lock (_gate)
        {
            if (_active is not null) throw new InvalidOperationException("账号已有后台快照会话。");
            _active = current;
        }
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _active = null;
                if (current.Readers == 0) current.Drained.TrySetResult();
            }
            closing.Cancel();
            // Drain the last reader before the owner releases the provider and DMA connection.
            await current.Drained.Task.ConfigureAwait(false);
        }
    }

    internal async Task<object?> ReadAsync(string method, CancellationToken token)
    {
        if (method is not (Position or RadarPosition or Monsters or Skills or CleanupNpc or CampNpcs or BagInventory or QuiverArrows or Character))
            throw new InvalidOperationException("未知后台快照命令。");
        token.ThrowIfCancellationRequested();
        ActiveSession current;
        lock (_gate)
        {
            if (_active is not { } active) return null;
            current = active;
            current.Readers++;
        }
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, current.Closing);
            var cancellation = request.Token;
            cancellation.ThrowIfCancellationRequested();
            return method switch
            {
                Position => await current.Source.ReadPositionAsync(cancellation).ConfigureAwait(false),
                RadarPosition => await current.Source.TryReadRadarPositionAsync(cancellation).ConfigureAwait(false),
                Monsters => (await current.Source.ReadMonstersAsync(cancellation).ConfigureAwait(false)).Units.ToArray(),
                Skills => await current.Source.ReadCatalogAsync(cancellation).ConfigureAwait(false),
                CleanupNpc => await current.Source.ReadCleanupNpcAsync(cancellation).ConfigureAwait(false),
                CampNpcs => await current.Source.ReadCampNpcsAsync(cancellation).ConfigureAwait(false),
                BagInventory => await current.Source.ReadBagInventoryAsync(cancellation).ConfigureAwait(false),
                QuiverArrows => await current.Source.ReadQuiverArrowStockAsync(cancellation).ConfigureAwait(false),
                Character => await current.Source.ReadCharacterAsync(cancellation).ConfigureAwait(false),
                _ => throw new InvalidOperationException("未知后台快照命令。")
            };
        }
        finally
        {
            lock (_gate)
            {
                if (--current.Readers == 0 && !ReferenceEquals(_active, current)) current.Drained.TrySetResult();
            }
        }
    }

    private sealed record ActiveSession(IWorkerSnapshotSource Source, CancellationToken Closing)
    {
        internal int Readers;
        internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
