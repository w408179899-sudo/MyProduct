using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Wow.Application.Accounts;
using Wow.Application.Hardware;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Hardware;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Tests;

internal static class WorkerSnapshotTests
{
    internal static async Task CampScanHasAWorkerEntryPointAsync()
    {
        var access = new WorkerSnapshotAccess();
        Check(await access.ReadAsync(WorkerSnapshotAccess.CampNpcs, default) is null,
            "营地扫描命令应识别未启动的后台，由界面走独占探针读取。");
    }

    internal static async Task AccountReadsThroughRunningWorkerAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-worker-snapshot-");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var process = Process.GetCurrentProcess();
        var executable = process.MainModule!.FileName!;
        var account = new AccountProfile(Guid.NewGuid(), "运行中账号", "", Guid.NewGuid());
        var folder = Path.Combine(root.FullName, account.Id.ToString("N"));
        Directory.CreateDirectory(folder);
        var launchPath = Path.Combine(folder, "launch.json");
        var statePath = Path.Combine(folder, "worker.json");
        var launch = new WorkerLaunch(account.Id, statePath, "wow-test-snapshot-" + Guid.NewGuid().ToString("N"),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), "test", DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(launchPath, JsonSerializer.Serialize(launch, WorkerProcessFiles.Json), lifetime.Token);

        var access = new WorkerSnapshotAccess();
        var source = new FakeSnapshots();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long kills = 0;
        long deaths = 0;
        var host = WorkerProcessHost.RunAsync(launchPath, (id, token) => access.WhileActiveAsync(source, async () =>
        {
            Check(id == account.Id, "后台只服务自己的账号。");
            ready.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return true;
        }, token), NoOpAppLogger.Instance, TimeSpan.FromSeconds(1), lifetime.Token, readSnapshot: access.ReadAsync,
            readKillCount: () => Interlocked.Read(ref kills), readDeathCount: () => Interlocked.Read(ref deaths));
        try
        {
            await ready.Task.WaitAsync(lifetime.Token);
            var manager = new WorkerProcessManager(root.FullName, executable, "test", NoOpAppLogger.Instance);
            var guard = new DeviceProbeGuard(Path.Combine(root.FullName, "leases.json"), sharedRoadhogLocks: false);
            // No hardware profile exists locally. Opening the old probe would fail before starting a process.
            var hardware = new HardwareSetup(new JsonHardwareProfileStore(Path.Combine(root.FullName, "hardware.json")),
                new WindowsHardwareDevices(executable, guard));
            var reader = new DmaGameSnapshotReader(hardware, guard, executable, manager);
            var position = reader.ReadPositionAsync(account, lifetime.Token);
            var monsters = reader.ReadMonstersAsync(account, lifetime.Token);
            var skills = reader.ReadSkillsAsync(account, lifetime.Token);
            var npc = reader.ReadCleanupNpcAsync(account, lifetime.Token);
            var inventory = reader.ReadBagInventoryAsync(account, lifetime.Token);
            var arrows = reader.ReadQuiverArrowStockAsync(account, lifetime.Token);
            var camp = reader.ReadCampNpcsAsync(account, lifetime.Token);
            await Task.WhenAll(position, monsters, skills, npc, inventory, arrows, camp);
            Check(position.Result == source.Position && monsters.Result.SequenceEqual([source.Monster]) &&
                skills.Result.Learned.SequenceEqual(source.Catalog.Learned) && npc.Result == source.Cleanup.Npc,
                "坐标、带位置的怪物、技能和 NPC 绑定都从后台的同一只读会话返回。");
            Check(inventory.Result.Items.SequenceEqual(source.Inventory.Items) && arrows.Result == source.Arrows,
                "普通背包与箭袋分别通过后台的正式快照读取。");
            Check(camp.Result.Npcs.SequenceEqual(source.Camp.Npcs), "营地一键扫描应使用该账号后台发布的 NPC 列表。");
            var character = await manager.ReadSnapshotAsync<CharacterIdentity>(account.Id, WorkerSnapshotAccess.Character, lifetime.Token);
            Check(character?.Snapshot == source.Character, "角色列读取该账号后台发布的角色资料。");
            var radarPose = await manager.ReadSnapshotAsync<RoutePosition>(account.Id, WorkerSnapshotAccess.RadarPosition, lifetime.Token);
            Check(radarPose?.Snapshot == source.Position, "运行中的雷达走后台角色位置通道。");
            await using (var tracker = reader.WatchRadarPositionAsync(account, lifetime.Token).GetAsyncEnumerator())
            {
                Check(await tracker.MoveNextAsync() && tracker.Current == source.Position,
                    "实时雷达无需另开设备即可读取账号后台坐标。");
                var activeRoute = new RadarActiveRoute(Guid.NewGuid(), source.Position.Point, [new(-20, 39, 6), new(-25, 41, 6)], 1);
                source.RadarPosition = source.Position with { Point = new(-11, 45, 6), ActiveRoute = activeRoute };
                Check(await tracker.MoveNextAsync() && tracker.Current?.Point == source.RadarPosition.Point &&
                    tracker.Current.ActiveRoute is { } route && route.Id == activeRoute.Id &&
                    route.NextWaypoint == activeRoute.NextWaypoint && route.Waypoints.SequenceEqual(activeRoute.Waypoints),
                    "实时位置与当前活动路线通过同一个账号后台的雷达应答刷新。");
                Check((await reader.ReadPositionAsync(account, lifetime.Token)).ActiveRoute is null,
                    "后台保持普通坐标读取与雷达显示数据隔离。");
            }
            var runtime = new AccountWorkerRuntime(manager, null!, false, NoOpAppLogger.Instance);
            await runtime.RefreshAsync(account.Id, lifetime.Token);
            Check(runtime.Get(account.Id) is { Active: true, Character: { Level: 25, ClassId: 3, Name: "当前角色" } },
                "账号状态刷新带回等级、职业和名字。");
            source.Character = source.Character with { Level = 26 };
            await runtime.RefreshAsync(account.Id, lifetime.Token);
            Check(runtime.Get(account.Id).Character?.Level == 26, "保持后台运行即可更新等级。");
            source.Empty = true;
            Check((await reader.ReadMonstersAsync(account, lifetime.Token)).Length == 0 &&
                await reader.ReadCleanupNpcAsync(account, lifetime.Token) is null, "正式的空怪物列表和未选 NPC 不启动本地探针。");
            Check((await reader.ReadBagInventoryAsync(account, lifetime.Token)).Items.Length == 0 &&
                (await reader.ReadQuiverArrowStockAsync(account, lifetime.Token)).Quantity == 0, "合法空背包与零箭量同样走后台通道。");

            var rpc = new WorkerRpcClient(launch.PipeName, launch.Token);
            await ExpectAsync<WorkerRpcException>(() => rpc.CallAsync<RoutePosition>(WorkerSnapshotAccess.Position, [account.Id], lifetime.Token));
            Check(await manager.ReadSnapshotAsync<RoutePosition>(Guid.NewGuid(), WorkerSnapshotAccess.Position, lifetime.Token) is null,
                "其它账号不读取这份已打开的会话。");
            var status = await manager.StatusAsync(account.Id, lifetime.Token);
            Check(status?.ProcessId == process.Id && status.KillCount == 0 && status.DeathCount == 0 && !host.IsCompleted,
                "刷新数据没有停止或接管后台，新一轮击杀和死亡统计均为零。");
            Interlocked.Exchange(ref kills, 7);
            Interlocked.Exchange(ref deaths, 2);
            await runtime.RefreshAsync(account.Id, lifetime.Token);
            Check(runtime.Get(account.Id) is { KillCount: 7, DeathCount: 2, Started: not null },
                "后台状态保留本账号启动时间和实时击杀、死亡计数。");

            lifetime.Cancel();
            Check(await host == 0 && !File.Exists(statePath), "退出后清理已发布的后台身份。");
            await runtime.RefreshAsync(account.Id, default);
            Check(runtime.Get(account.Id) is { Active: false, Character: null }, "退出后回收实时角色资料。");
            await ExpectAsync<InvalidOperationException>(() => reader.ReadPositionAsync(account, default));
        }
        finally
        {
            lifetime.Cancel();
            await host;
            root.Delete(recursive: true);
        }
    }

    internal static async Task SnapshotRequestsCancelAndDrainAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var access = new WorkerSnapshotAccess();
        var source = new FakeSnapshots { BlockCatalog = true };
        var finishWork = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = access.WhileActiveAsync(source, () => finishWork.Task.WaitAsync(deadline.Token), deadline.Token);
        try
        {
            var pending = access.ReadAsync(WorkerSnapshotAccess.Skills, deadline.Token);
            await source.ReadingCatalog.Task.WaitAsync(deadline.Token);
            Check(await access.ReadAsync(WorkerSnapshotAccess.Position, deadline.Token) is RoutePosition,
                "一个只读请求等待数据期间，其他通道仍可读。");
            finishWork.SetResult(true);
            await ExpectAsync<OperationCanceledException>(() => pending);
            Check(await worker && source.ClosedCatalog.Task.IsCompletedSuccessfully &&
                await access.ReadAsync(WorkerSnapshotAccess.Position, deadline.Token) is null,
                "后台结束时取消并等待在途读取，之后不再访问已关闭的会话。");
        }
        finally { await deadline.CancelAsync(); }
    }

    internal static async Task IdleWorkerReadRetainsPhysicalLeaseGuardAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-idle-worker-snapshot-");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var process = Process.GetCurrentProcess();
        var binding = new HardwareProfile(Guid.NewGuid(), "DMA", "port:fixture", "instance:fixture", "test",
            "fpga://devindex=4", new("127.0.0.1", 12345, "AABBCCDD"));
        var account = new AccountProfile(Guid.NewGuid(), "空闲后台", "", binding.Id);
        var folder = Path.Combine(root.FullName, account.Id.ToString("N"));
        Directory.CreateDirectory(folder);
        var launchPath = Path.Combine(folder, "launch.json");
        var launch = new WorkerLaunch(account.Id, Path.Combine(folder, "worker.json"), "wow-test-snapshot-" + Guid.NewGuid().ToString("N"),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), "test", DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(launchPath, JsonSerializer.Serialize(launch, WorkerProcessFiles.Json), lifetime.Token);
        var access = new WorkerSnapshotAccess();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = WorkerProcessHost.RunAsync(launchPath, async (_, token) =>
        {
            ready.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, NoOpAppLogger.Instance, TimeSpan.FromSeconds(1), lifetime.Token, readSnapshot: access.ReadAsync);
        try
        {
            await ready.Task.WaitAsync(lifetime.Token);
            var manager = new WorkerProcessManager(root.FullName, process.MainModule!.FileName!, "test", NoOpAppLogger.Instance);
            var guard = new DeviceProbeGuard(Path.Combine(root.FullName, "leases.json"), sharedRoadhogLocks: false);
            var profiles = new JsonHardwareProfileStore(Path.Combine(root.FullName, "hardware.json"));
            profiles.Update(_ => [binding]);
            var hardware = new HardwareSetup(profiles, new FakeDiscovery(binding), () =>
                [new DmaOccupation(binding.DmaBindingKey, binding.DmaReadEndpoint, binding.DmaInstanceId)]);
            var reader = new DmaGameSnapshotReader(hardware, guard, Path.Combine(root.FullName, "missing-probe.exe"), manager);
            Check(await manager.StatusAsync(account.Id, lifetime.Token) is { DeathCount: null },
                "没有死亡统计字段的旧状态与支持统计且为零的状态可区分。");
            Check(await manager.ReadSnapshotAsync<RoutePosition>(account.Id, WorkerSnapshotAccess.Position, lifetime.Token)
                is { Snapshot: null }, "后台运行且尚无 DMA 会话可区别于进程不存在。");
            await using (var tracker = reader.WatchRadarPositionAsync(account, lifetime.Token).GetAsyncEnumerator())
                Check(await tracker.MoveNextAsync() && tracker.Current is null,
                    "等待占用中后台的正式位置，不再启动独立 DMA 读取。");
            await ExpectAsync<InvalidOperationException>(() => reader.GetAvailableHardwareAsync(account, lifetime.Token));
            await ExpectAsync<System.ComponentModel.Win32Exception>(() => reader.ReadPositionAsync(account, lifetime.Token));

            var leasedThroughOtherIndex = binding with { DmaReadEndpoint = "fpga://devindex=5" };
            await guard.UseDmaLeaseAsync(leasedThroughOtherIndex, root.FullName, async token =>
            {
                await ExpectAsync<InvalidOperationException>(() => reader.ReadPositionAsync(account, token));
                return true;
            }, lifetime.Token);
        }
        finally
        {
            lifetime.Cancel();
            await host;
            root.Delete(recursive: true);
        }
    }

    internal static async Task IdleRadarKeepsOneProbeAndReleasesLeaseAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-idle-radar-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var binding = new HardwareProfile(Guid.NewGuid(), "雷达测试", "port:radar", "instance:radar", "fixture",
                "fpga://devindex=12", new("127.0.0.1", 12345, "AABBCCDD"));
            var account = new AccountProfile(Guid.NewGuid(), "雷达测试账号", "", binding.Id);
            var guard = new DeviceProbeGuard(Path.Combine(root.FullName, "leases.json"), sharedRoadhogLocks: false);
            var profiles = new JsonHardwareProfileStore(Path.Combine(root.FullName, "hardware.json"));
            profiles.Update(_ => [binding]);
            var hardware = new HardwareSetup(profiles, new FakeDiscovery(binding), () => []);
            var executable = Path.Combine(AppContext.BaseDirectory, "Wow.Tests.exe");
            var workers = new WorkerProcessManager(root.FullName, executable, "test", NoOpAppLogger.Instance);
            var workerFolder = Directory.CreateDirectory(Path.Combine(root.FullName, account.Id.ToString("N")));
            var reader = new DmaGameSnapshotReader(hardware, guard, executable, workers);
            await using (var tracker = reader.WatchRadarPositionAsync(account, deadline.Token).GetAsyncEnumerator())
            {
                Check(await tracker.MoveNextAsync() && tracker.Current is { MapId: 1, Point.X: 1 },
                    "空闲雷达通过只读位置命令取得第一帧。");
                Check(await tracker.MoveNextAsync() && tracker.Current is { MapId: 0, Point.X: 2 },
                    "同一个子进程连续读取，换图时仍可发布新坐标。");
                for (var sample = 3; sample <= 17; sample++)
                {
                    var previous = tracker.Current!.CapturedAt;
                    Check(await tracker.MoveNextAsync() && tracker.Current is { MapId: 0 } position &&
                        position.Point.X == sample && position.CapturedAt - previous < TimeSpan.FromMilliseconds(400),
                        "停止后的账号仍有后台文件目录，轮询不存在的状态和启动文件不应拖慢实时坐标更新。");
                }
                Check((await guard.ReadDmaOccupancyAsync(deadline.Token)).Count == 1, "实时读取期间持有本账号 DMA 租约。");
                var launchPath = Path.Combine(workerFolder.FullName, "launch.json");
                var launch = new WorkerLaunch(account.Id, Path.Combine(workerFolder.FullName, "worker.json"),
                    "wow-test-radar-" + Guid.NewGuid().ToString("N"), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                    "test", DateTimeOffset.UtcNow);
                await File.WriteAllTextAsync(launchPath, JsonSerializer.Serialize(launch, WorkerProcessFiles.Json), deadline.Token);
                using var handover = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                handover.CancelAfter(TimeSpan.FromSeconds(1));
                while ((await guard.ReadDmaOccupancyAsync(handover.Token)).Count != 0)
                    await Task.Delay(15, handover.Token);
                Check(!File.Exists(launch.StateFile), "后台发布状态前，实时雷达已经把设备让给正在启动的后台。");
            }
            Check((await guard.ReadDmaOccupancyAsync(deadline.Token)).Count == 0, "关闭实时读取后等到租约释放。");
        }
        finally { root.Delete(recursive: true); }
    }

    internal static int RunRadarPositionProbeFixture()
    {
        var sample = 0;
        while (Console.ReadLine() == "position")
        {
            sample++;
            Console.WriteLine(JsonSerializer.Serialize(new RoutePosition(sample == 1 ? 1u : 0u, new(sample, 2, 3),
                DateTimeOffset.UtcNow)));
        }
        return 0;
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"预期异常 {typeof(T).Name}。");
    }

    private sealed class FakeSnapshots : IWorkerSnapshotSource
    {
        internal readonly RoutePosition Position = new(1, new(-12, 45, 6), DateTimeOffset.UnixEpoch);
        internal RoutePosition? RadarPosition;
        internal readonly NearbyMonster Monster = new(Guid.NewGuid(), 3255, "赤鳞尖啸龙", new(-5, 38, 6), Level: 14, Aggressive: true);
        internal readonly SkillCatalog Catalog = new(1, [new(3044, "奥术射击", false)], []);
        internal readonly SelectedCleanupNpc Cleanup = new(new(1, "商人", 1));
        internal readonly CampNpcSurvey Camp = new(default,
            [new(Guid.NewGuid(), 6726, "萨隆", 1, new(-1770, 3262, 5), CampNpcServices.Flight)]);
        internal readonly BagInventory Inventory = new([new(Guid.NewGuid(), 2318, "轻皮", 0, null, 1, 6)]);
        internal readonly QuiverArrowStock Arrows = new(200);
        internal CharacterIdentity Character = new(default, "当前角色", 25, 3, 123456);
        internal readonly TaskCompletionSource ReadingCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ClosedCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool BlockCatalog;
        internal bool Empty;

        public Task<RoutePosition> ReadPositionAsync(CancellationToken token) => Task.FromResult(Position);
        public Task<RoutePosition?> TryReadRadarPositionAsync(CancellationToken token) => Task.FromResult<RoutePosition?>(RadarPosition ?? Position);
        public Task<HuntMonsters> ReadMonstersAsync(CancellationToken token) =>
            Task.FromResult(new HuntMonsters(default, Empty ? [] : [Monster]));
        public Task<SelectedCleanupNpc> ReadCleanupNpcAsync(CancellationToken token) =>
            Task.FromResult(Empty ? new SelectedCleanupNpc(null) : Cleanup);
        public Task<CampNpcSurvey> ReadCampNpcsAsync(CancellationToken token) => Task.FromResult(Camp);
        public Task<BagInventory> ReadBagInventoryAsync(CancellationToken token) => Task.FromResult(Empty ? new BagInventory([]) : Inventory);
        public Task<QuiverArrowStock> ReadQuiverArrowStockAsync(CancellationToken token) => Task.FromResult(Empty ? new QuiverArrowStock(0) : Arrows);
        public Task<CharacterIdentity> ReadCharacterAsync(CancellationToken token) => Task.FromResult(Character);
        public async Task<SkillCatalog> ReadCatalogAsync(CancellationToken token)
        {
            if (!BlockCatalog) return Catalog;
            ReadingCatalog.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { ClosedCatalog.TrySetResult(); }
            return Catalog;
        }
    }

    private sealed class FakeDiscovery(HardwareProfile binding) : IHardwareDevices
    {
        public Task<DmaDeviceList> DiscoverAsync(CancellationToken token) => Task.FromResult(new DmaDeviceList(
            [new(binding.DmaBindingKey, binding.DmaInstanceId, "测试 DMA", "", true, [])], []));
        public string NormalizeDmaReadEndpoint(string endpoint) => throw new NotSupportedException();
        public KmBoxAddress NormalizeKmBoxAddress(KmBoxAddress address) => throw new NotSupportedException();
        public Task<ConnectionCheck> CheckDmaAsync(string endpoint, CancellationToken token) => throw new NotSupportedException();
        public Task<ConnectionCheck> CheckKmBoxAsync(KmBoxAddress address, CancellationToken token) => throw new NotSupportedException();
    }
}
