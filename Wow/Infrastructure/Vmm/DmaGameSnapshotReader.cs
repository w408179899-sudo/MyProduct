using System.Text;
using System.Text.Json;
using Wow.Application.Hardware;
using Wow.Core.Accounts;
using Wow.Core.Hardware;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Processes;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaGameSnapshotReader(HardwareSetup hardware, DeviceProbeGuard guard, string executable)
{
    public Task<RoutePosition> ReadPositionAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<RoutePosition>(account, WowRoutePositionProbe.Command, "角色坐标", token);

    public Task<NearbyMonster[]> ReadMonstersAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<NearbyMonster[]>(account, WowMonsterProbe.Command, "当前怪物", token);

    public Task<SkillCatalog> ReadSkillsAsync(AccountProfile account, CancellationToken token) =>
        ReadAsync<SkillCatalog>(account, WowSkillProbe.Command, "技能栏", token);

    public async Task<CleanupNpcBinding?> ReadCleanupNpcAsync(AccountProfile account, CancellationToken token) =>
        (await ReadAsync<SelectedCleanupNpc>(account, WowSkillProbe.CleanupNpcCommand, "清包 NPC", token).ConfigureAwait(false)).Npc;

    private async Task<T> ReadAsync<T>(AccountProfile account, string command, string label, CancellationToken token)
        where T : class
    {
        var binding = await GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        return await guard.ReadDmaExclusiveAsync(binding.DmaReadEndpoint, async cancellation =>
        {
            var launch = ChildProcess.StartInfo(executable, command, binding.DmaReadEndpoint);
            launch.StandardOutputEncoding = launch.StandardErrorEncoding = Encoding.UTF8;
            var result = await ChildProcess.RunCapturedAsync(launch, TimeSpan.FromSeconds(8), cancellation).ConfigureAwait(false);
            if (result.ExitCode == 2) throw new OperationCanceledException(UiText.Format("等待{0}超时。", UiText.Get(label)), cancellation);
            if (result.ExitCode != 0)
                throw new InvalidOperationException(result.StandardError.Trim().Length > 0
                    ? result.StandardError.Trim() : UiText.Format("DMA {0}读取进程未正常完成。", UiText.Get(label)));
            try
            {
                return JsonSerializer.Deserialize<T>(result.StandardOutput)
                    ?? throw new InvalidDataException(UiText.Format("读取进程没有返回{0}。", UiText.Get(label)));
            }
            catch (JsonException error) { throw new InvalidDataException(UiText.Format("{0}读取进程返回的数据无效。", UiText.Get(label)), error); }
        }, token).ConfigureAwait(false);
    }

    internal async Task<HardwareProfile> GetAvailableHardwareAsync(AccountProfile account, CancellationToken token)
    {
        var binding = hardware.Load().SingleOrDefault(profile => profile.Id == account.HardwareProfileId)
            ?? throw new InvalidOperationException("请先为这个账号绑定 DMA 设备。");
        var discovery = await hardware.DiscoverAsync(token).ConfigureAwait(false);
        if (discovery.IsBindingOccupied(binding.DmaBindingKey, binding.DmaInstanceId) ||
            discovery.IsReadEndpointOccupied(binding.DmaReadEndpoint))
            throw new InvalidOperationException("DMA 正在使用，请先释放设备。");
        if (!discovery.Devices.Any(device => device.CanBind && device.Matches(binding.DmaBindingKey) &&
            device.InstanceId.Equals(binding.DmaInstanceId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("当前未发现账号绑定的 DMA 设备。");
        return binding;
    }
}
