using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hardware;
using Wow.Core.Inventory;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale(DmaGameSnapshotReader reader, DeviceProbeGuard guard, string executable, IAppLogger logger)
{
    internal async Task<MerchantSaleResult> ExecuteAsync(AccountProfile account, MaintenanceSettings settings, CancellationToken token)
    {
        var hardware = await reader.GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        return await ExecuteAsync(hardware, settings, guard, Path.GetDirectoryName(executable)!, logger, token).ConfigureAwait(false);
    }

    internal static Task<MerchantSaleResult> ExecuteAsync(HardwareProfile hardware, MaintenanceSettings settings,
        DeviceProbeGuard guard, string root, IAppLogger logger, CancellationToken token) =>
        guard.UseDmaLeaseAsync(hardware, root, cancellation => guard.UseKmBoxExclusiveAsync(hardware.KmBox, async exclusive =>
        {
            using var vmm = new WowReadOnlyVmm(hardware.DmaReadEndpoint);
            using var snapshots = new WowSkillSnapshotProvider(new WowSkillReader(vmm), logger);
            var address = hardware.KmBox;
            using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
            {
                IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac
            });
            var connected = await input.ConnectAsync(exclusive).ConfigureAwait(false);
            if (!connected.Success) throw new InvalidOperationException(connected.Error ?? "无法连接账号绑定的 KMBox。");
            try { return await SellAsync(settings.Normalize(), snapshots, input, logger, exclusive).ConfigureAwait(false); }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await input.ReleaseAllAsync(release.Token).ConfigureAwait(false);
            }
        }, cancellation), token);
}
