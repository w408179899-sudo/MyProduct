using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Processes;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class RouteRecordingTests
{
    private static readonly DateTimeOffset SampleTime = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    public static void RecordingAndUndo()
    {
        var buffer = new PathRecordingBuffer();
        Check(buffer.Append(new RoutePosition(0, new(1, 2, 3), SampleTime), 5, -1, out _) == RecordPointResult.Added);
        Check(buffer.MapId == 0 && buffer.Points[0].RecordedAt == SampleTime);
        Check(buffer.Append(new RoutePosition(0, new(1, 2, 7), SampleTime), 5, 0, out var gap) == RecordPointResult.TooClose);
        Check(gap == 4 && buffer.Points.Count == 1 && buffer.Skipped == 1);
        Check(buffer.Append(new RoutePosition(1, new(1, 2, 9), SampleTime), 5, 0, out _) == RecordPointResult.DifferentMap);
        Check(buffer.Append(new RoutePosition(0, new(1, 2, 8), SampleTime), 5, 0, out gap) == RecordPointResult.Added && gap == 5);
        Check(buffer.Undo() == 0 && buffer.Points.Count == 1 && buffer.MapId == 0);
        Check(buffer.Undo() == -1 && buffer.Points.Count == 0 && buffer.MapId is null && !buffer.CanUndo);

        buffer.Load([new(1, 2, 3), new(4, 5, 6)], null);
        Check(buffer.Append(new RoutePosition(1, new(10, 5, 6), SampleTime), 5, 1, out _) == RecordPointResult.Added);
        Check(buffer.MapId is null);
        buffer.Replace(1, new(8, 9, 10));
        buffer.Insert(1, new(2, 3, 4), 1);
        buffer.Delete(2);
        Check(buffer.Undo() == 2 && buffer.Points[2] == new HuntRoutePoint(8, 9, 10));
        Check(buffer.Undo() == 1 && buffer.Undo() == 1 && buffer.Points[1] == new HuntRoutePoint(4, 5, 6));
        for (var i = 0; i < 51; i++) buffer.Insert(buffer.Points.Count, new(i, i, i), -1);
        for (var i = 0; i < 50; i++) buffer.Undo();
        Check(!buffer.CanUndo && buffer.Points.Count == 4);
    }

    public static async Task StablePositionAsync()
    {
        var initial = new RouteProcess(20, 100);
        var next = new RouteProcess(21, 200);
        var first = new RoutePosition(0, new(0, 0, 0), SampleTime);
        var moved = new RoutePosition(0, new(1, 2, 3), SampleTime.AddSeconds(1));
        var entered = new RoutePosition(1, new(9, 8, 7), SampleTime.AddSeconds(2));
        var firstActor = new RouteActor(initial, 1, 2, 55, 0);
        var secondActor = firstActor with { GuidLow = 3 };
        var nextActor = secondActor with { Process = next, Map = 1 };
        var changedActor = new RoutePosition(0, new(5, 6, 7), SampleTime.AddSeconds(2));
        var items = new Queue<RoutePositionObservation>([new(initial, null), new(initial, first, firstActor), new(initial, null),
            new(initial, moved, firstActor), new(initial, null, secondActor), new(initial, changedActor, secondActor),
            new(next, null), new(next, entered, nextActor), new(null, null)]);
        var reads = 0;
        var provider = new RoutePositionSnapshotProvider(() =>
        {
            Interlocked.Increment(ref reads);
            return items.Count == 0 ? default : items.Dequeue();
        });
        using var term = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Check(await provider.ReadAsync(term.Token) == first && reads == 2);
        Check(await provider.ReadAsync(term.Token) == first && reads == 3);
        Check(await provider.ReadAsync(term.Token) == moved && reads == 4);
        Check(await provider.ReadAsync(term.Token) == changedActor && reads == 6);
        Check(await provider.ReadAsync(term.Token) == entered && reads == 8);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(180));
        try { await provider.ReadAsync(cancel.Token); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("A closed process must invalidate its published position.");
    }

    public static async Task PositionWaitsForNewMapAsync()
    {
        var process = new RouteProcess(21, 100);
        var actor = new RouteActor(process, 1, 2, 0x10000, 0);
        var first = new RoutePosition(0, new(0, 0, 0), SampleTime);
        var newMap = actor with { Map = 1 };
        var next = first with { MapId = 1, Point = new(2, 3, 4) };
        var observations = new Queue<RoutePositionObservation>([
            new(process, first, actor), new(process, null, newMap), new(process, first, newMap), new(process, next, newMap)]);
        var briefFailure = false;
        var provider = new RoutePositionSnapshotProvider(() =>
        {
            if (briefFailure) throw new IOException("DMA 短读");
            return observations.TryDequeue(out var observation) ? observation : new(process, null, Invalidated: true);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Check(await provider.ReadCurrentAsync(deadline.Token) == first);
        briefFailure = true;
        Check(await provider.ReadCurrentAsync(deadline.Token) == first);
        briefFailure = false;
        Check(await provider.ReadCurrentAsync(deadline.Token) is null);
        Check(await provider.ReadAsync(deadline.Token) == next && observations.Count == 0);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(180));
        try { await provider.ReadAsync(cancel.Token); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("离开游戏世界后不能发布旧坐标。");
    }

    public static void SharedLibrary()
    {
        var root = Directory.CreateTempSubdirectory("wow-route-library-");
        try
        {
            var path = Path.Combine(root.FullName, "shared-routes.json");
            var library = new JsonSharedRouteStore(path);
            var points = new[] { new HuntRoutePoint(1, 2, 3) { RecordedAt = SampleTime } };
            var first = library.Save(new SharedRoute(" 样例 ", 0, points, 30), null);
            points[0] = new(0, 0, 0);
            Check(first.Name == "样例" && library.Load().Single().Points[0].X == 1);
            library.Save(first with { BoundStationaryRadius = 40 }, first);
            library.Save(first with { Points = [.. first.Points, new(2, 3, 4)] }, first);
            var reloaded = new JsonSharedRouteStore(path).Load().Single();
            Check(reloaded.MapId == 0 && reloaded.BoundStationaryRadius == 40 && reloaded.Points.Length == 2
                && reloaded.Points[0].RecordedAt == SampleTime);
            Check(library.Delete(reloaded.Name) && library.Load().Count == 0 && reloaded.Points.Length == 2);
        }
        finally { root.Delete(recursive: true); }
    }

    public static async Task InvalidCaptureEndpointAsync()
    {
        var app = Path.Combine(AppContext.BaseDirectory, "WOWwow.Hardware.exe");
        var start = ChildProcess.StartInfo(app, WowRoutePositionProbe.Command, "invalid-endpoint");
        start.StandardOutputEncoding = start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        var result = await ChildProcess.RunCapturedAsync(start, TimeSpan.FromSeconds(4));
        Check(result.ExitCode == 1 && result.StandardOutput.Length == 0 && result.StandardError.Contains("读取编号"));
    }

    public static async Task CleanupNpcSnapshotsAsync()
    {
        var source = new CleanupNpcSource { Session = new(1, 0x140000000, 5, Guid.NewGuid(), 1) };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        var merchant = new CleanupNpcBinding(3488, "阿瑟罗克", 1) { Position = new(5, 8, 13), CanRepair = true };
        var attempts = 0;
        source.Capture = () => ++attempts == 1 ? throw new IOException("short read") : new(merchant);
        Check((await provider.ReadCleanupNpcAsync(token)).Npc == merchant && attempts == 2);

        source.Capture = () => throw new IOException("short read");
        Check((await provider.ReadCleanupNpcAsync(token)).Npc == merchant);

        source.Capture = () =>
        {
            source.Session = source.Session with { Map = 0 };
            source.Capture = () => new(null);
            return new(merchant);
        };
        Check((await provider.ReadCleanupNpcAsync(token)).Npc is null);
    }

    private sealed class CleanupNpcSource : IWowSkillObservationSource, IWowCleanupNpcObservationSource
    {
        public SkillGameSession Session { get; set; }
        public Func<SelectedCleanupNpc> Capture { get; set; } = () => new(null);
        public SkillGameSession? GetSession() => Session;
        public SkillObservation<SelectedCleanupNpc> ObserveCleanupNpc(SkillGameSession session, CancellationToken token) => new(Capture(), true);
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Route recording regression.");
    }
}
