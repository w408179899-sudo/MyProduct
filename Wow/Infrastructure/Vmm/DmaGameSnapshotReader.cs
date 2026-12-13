using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Wow.Application.Hardware;
using Wow.Core.Accounts;
using Wow.Core.Hardware;
using Wow.Core.Localization;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Processes;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaGameSnapshotReader(HardwareSetup hardware, DeviceProbeGuard guard, string executable,
    WorkerProcessManager? workers = null)
{
    private readonly ConcurrentDictionary<Guid, (HardwareProfile Hardware, SkillCatalog Catalog)> _skillPreviews = new();

    public Task<RoutePosition> ReadPositionAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<RoutePosition>(account, WorkerSnapshotAccess.Position, WowRoutePositionProbe.Command, "角色坐标", token);

    public Task<NearbyMonster[]> ReadMonstersAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<NearbyMonster[]>(account, WorkerSnapshotAccess.Monsters, WowMonsterProbe.Command, "当前怪物", token);

    public Task<SkillCatalog> ReadSkillsAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<SkillCatalog>(account, WorkerSnapshotAccess.Skills, WowSkillProbe.PreviewCommand, "技能栏", token);

    public async Task<CleanupNpcBinding?> ReadCleanupNpcAsync(AccountProfile account, CancellationToken token) =>
        (await ReadAsync<SelectedCleanupNpc>(account, WorkerSnapshotAccess.CleanupNpc, WowSkillProbe.CleanupNpcCommand,
            "清包 NPC", token).ConfigureAwait(false)).Npc;

    public Task<CampNpcSurvey> ReadCampNpcsAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<CampNpcSurvey>(account, WorkerSnapshotAccess.CampNpcs, WowSkillProbe.CampNpcCommand, "附近 NPC", token);

    public Task<BagInventory> ReadBagInventoryAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<BagInventory>(account, WorkerSnapshotAccess.BagInventory, WowSkillProbe.BagInventoryCommand, "背包物品", token);

    public Task<QuiverArrowStock> ReadQuiverArrowStockAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<QuiverArrowStock>(account, WorkerSnapshotAccess.QuiverArrows, WowSkillProbe.QuiverArrowsCommand, "箭袋弓箭", token);

    public async Task<string> ReadCharacterAsync(HardwareProfile binding, CancellationToken token)
    {
        try
        {
            return (await CaptureAsync<CharacterIdentity>(binding, WowSkillProbe.CharacterCommand, "角色名称", token)
                .ConfigureAwait(false)).Name;
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(UiText.Get("角色读取超时。请进入游戏后重新测试。"), error);
        }
    }

    private async Task<T> ReadAsync<T>(AccountProfile account, string method, string command, string label, CancellationToken token)
        where T : class
    {
        var reply = workers is null ? null : await workers.ReadSnapshotAsync<T>(account.Id, method, token).ConfigureAwait(false);
        var skillPreview = command == WowSkillProbe.PreviewCommand;
        if (reply?.Snapshot is { } snapshot)
        {
            if (skillPreview) _skillPreviews.TryRemove(account.Id, out _);
            return snapshot;
        }
        // A worker without a DMA session can be marked running in the UI. The physical lease still protects the probe.
        var binding = await GetAvailableHardwareAsync(account, token, includeLocalOccupancy: reply is null).ConfigureAwait(false);
        return await CaptureAsync<T>(binding, command, label, token, skillPreview ? account.Id : null).ConfigureAwait(false);
    }

    private Task<T> CaptureAsync<T>(HardwareProfile binding, string command, string label, CancellationToken token,
        Guid? skillAccount = null) where T : class =>
        guard.ReadDmaExclusiveAsync(binding, async cancellation =>
        {
            var launch = ChildProcess.StartInfo(executable, command, binding.DmaReadEndpoint);
            launch.StandardOutputEncoding = launch.StandardErrorEncoding = Encoding.UTF8;
            var previous = skillAccount is { } id && _skillPreviews.TryGetValue(id, out var remembered) &&
                remembered.Hardware == binding ? remembered.Catalog : null;
            var result = await ChildProcess.RunCapturedAsync(launch, TimeSpan.FromSeconds(8), cancellation,
                standardInput: skillAccount.HasValue ? JsonSerializer.Serialize(previous) : null).ConfigureAwait(false);
            if (result.ExitCode == 2) throw new OperationCanceledException(UiText.Format("等待{0}超时。", UiText.Get(label)), cancellation);
            if (result.ExitCode != 0)
                throw new InvalidOperationException(result.StandardError.Trim().Length > 0
                    ? result.StandardError.Trim() : UiText.Format("DMA {0}读取进程未正常完成。", UiText.Get(label)));
            try
            {
                var value = JsonSerializer.Deserialize<T>(result.StandardOutput)
                    ?? throw new InvalidDataException(UiText.Format("读取进程没有返回{0}。", UiText.Get(label)));
                if (skillAccount is { } accountId && value is SkillCatalog { Session: not null } catalog)
                    _skillPreviews[accountId] = (binding, catalog);
                return value;
            }
            catch (JsonException error) { throw new InvalidDataException(UiText.Format("{0}读取进程返回的数据无效。", UiText.Get(label)), error); }
        }, token);

    internal async Task<HardwareProfile> GetAvailableHardwareAsync(AccountProfile account, CancellationToken token,
        bool includeLocalOccupancy = true)
    {
        var binding = hardware.Load().SingleOrDefault(profile => profile.Id == account.HardwareProfileId)
            ?? throw new InvalidOperationException("请先为这个账号绑定 DMA 设备。");
        var discovery = await hardware.DiscoverAsync(token, includeLocalOccupancy).ConfigureAwait(false);
        if (discovery.IsBindingOccupied(binding.DmaBindingKey, binding.DmaInstanceId) ||
            discovery.IsReadEndpointOccupied(binding.DmaReadEndpoint))
            throw new InvalidOperationException("DMA 正在使用，请先释放设备。");
        if (!discovery.Devices.Any(device => device.CanBind && device.Matches(binding.DmaBindingKey) &&
            device.InstanceId.Equals(binding.DmaInstanceId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("当前未发现账号绑定的 DMA 设备。");
        return binding;
    }
}
