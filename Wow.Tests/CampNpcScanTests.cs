using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class CampNpcScanTests
{
    internal static async Task CancelBlockedScanAsync()
    {
        var source = new CampSource();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        await HuntTests.VerifyBlockedFeedbackAsync((block, token) =>
        {
            source.Scan = _ => { block(); return new(new(source.Session, []), true); };
            return provider.ReadCampNpcsAsync(token);
        });
    }

    internal static async Task ClickUsesItsOwnPublicationAsync()
    {
        var source = new CampSource();
        var first = new CampNpc(Guid.NewGuid(), 6726, "萨隆", 1, new(-1770, 3262, 5), CampNpcServices.Flight);
        var second = first with { ObjectId = Guid.NewGuid(), Name = "新扫描结果" };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        source.Scan = _ => new(new(source.Session, [first]), true);
        Check((await provider.ReadCampNpcsAsync(deadline.Token)).Npcs.SequenceEqual([first]));

        var attempts = 0;
        source.Scan = _ => ++attempts == 1 ? throw new IOException("模拟短读") : new(new(source.Session, [second]), false);
        Check((await provider.ReadCampNpcsAsync(deadline.Token)).Npcs.SequenceEqual([second]) && attempts == 2);
    }

    internal static void SavedScansKeepEarlierSitesAndDistinctSpawns()
    {
        var directory = Directory.CreateTempSubdirectory("wow-camp-npcs-");
        try
        {
            var path = Path.Combine(directory.FullName, "camp-npcs.json");
            var first = new CampNpc(Guid.NewGuid(), 6726, "萨隆", 1, new(-1770, 3262, 5), CampNpcServices.Flight);
            var twin = first with { ObjectId = Guid.NewGuid(), Position = first.Position with { X = -1769 } };
            var distant = first with { ObjectId = Guid.NewGuid(), Position = first.Position with { X = -1900 } };
            var store = new JsonCampNpcStore(path);
            Check(store.Save([first, twin, distant]) == new CampNpcSaveResult(3, 3, 0));
            store = new(path);
            Check(store.Save([first]) == new CampNpcSaveResult(1, 0, 0));
            var respawned = distant with { ObjectId = Guid.NewGuid() };
            Check(store.Save([respawned]) == new CampNpcSaveResult(1, 0, 1));
            Check(store.Load().SequenceEqual([first, twin, respawned]));
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class CampSource : IWowSkillObservationSource, IWowCampNpcObservationSource
    {
        internal SkillGameSession Session { get; } = new(1, 2, 3, Guid.NewGuid(), 1);
        internal Func<SkillGameSession, SkillObservation<CampNpcSurvey>> Scan { get; set; } = _ => throw new NotSupportedException();
        public SkillGameSession? GetSession() => Session;
        public SkillObservation<CampNpcSurvey> ObserveCampNpcs(SkillGameSession session, CancellationToken token) => Scan(session);
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("营地扫描应按单次操作发布，持久记录只合并已核实的 NPC。");
    }
}
