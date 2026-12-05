using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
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
        var host = WorkerProcessHost.RunAsync(launchPath, (id, token) => access.WhileActiveAsync(source, async () =>
        {
            Check(id == account.Id, "后台只服务自己的账号。");
            ready.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return true;
        }, token), NoOpAppLogger.Instance, TimeSpan.FromSeconds(1), lifetime.Token, readSnapshot: access.ReadAsync,
            readKillCount: () => Interlocked.Read(ref kills));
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
            await Task.WhenAll(position, monsters, skills, npc, inventory, arrows);
            Check(position.Result == source.Position && monsters.Result.SequenceEqual([source.Monster]) &&
                skills.Result.Learned.SequenceEqual(source.Catalog.Learned) && npc.Result == source.Cleanup.Npc,
                "坐标、带位置的怪物、技能和 NPC 绑定都从后台的同一只读会话返回。");
            Check(inventory.Result.Items.SequenceEqual(source.Inventory.Items) && arrows.Result == source.Arrows,
                "普通背包与箭袋分别通过后台的正式快照读取。");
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
            Check(status?.ProcessId == process.Id && status.KillCount == 0 && !host.IsCompleted, "刷新数据没有停止或接管后台，新一轮统计为零。");
            Interlocked.Exchange(ref kills, 7);
            Check(await manager.StatusAsync(account.Id, lifetime.Token) is { KillCount: 7, Completed: 0 },
                "后台状态返回本账号的实时击杀，即使整轮任务尚未退出。");

            lifetime.Cancel();
            Check(await host == 0 && !File.Exists(statePath), "退出后清理已发布的后台身份。");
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
            Check(await manager.ReadSnapshotAsync<RoutePosition>(account.Id, WorkerSnapshotAccess.Position, lifetime.Token)
                is { Snapshot: null }, "后台运行且尚无 DMA 会话可区别于进程不存在。");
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
        internal readonly NearbyMonster Monster = new(Guid.NewGuid(), 3255, "赤鳞尖啸龙", new(-5, 38, 6), Level: 14, Aggressive: true);
        internal readonly SkillCatalog Catalog = new(1, [new(3044, "奥术射击", false)], []);
        internal readonly SelectedCleanupNpc Cleanup = new(new(1, "商人", 1));
        internal readonly BagInventory Inventory = new([new(Guid.NewGuid(), 2318, "轻皮", 0, null, 1, 6)]);
        internal readonly QuiverArrowStock Arrows = new(200);
        internal readonly TaskCompletionSource ReadingCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ClosedCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool BlockCatalog;
        internal bool Empty;

        public Task<RoutePosition> ReadPositionAsync(CancellationToken token) => Task.FromResult(Position);
        public Task<HuntMonsters> ReadMonstersAsync(CancellationToken token) =>
            Task.FromResult(new HuntMonsters(default, Empty ? [] : [Monster]));
        public Task<SelectedCleanupNpc> ReadCleanupNpcAsync(CancellationToken token) =>
            Task.FromResult(Empty ? new SelectedCleanupNpc(null) : Cleanup);
        public Task<BagInventory> ReadBagInventoryAsync(CancellationToken token) => Task.FromResult(Empty ? new BagInventory([]) : Inventory);
        public Task<QuiverArrowStock> ReadQuiverArrowStockAsync(CancellationToken token) => Task.FromResult(Empty ? new QuiverArrowStock(0) : Arrows);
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
