using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaRouteExecutor(DmaGameSnapshotReader reader, DeviceProbeGuard guard, string executable)
{
    public async Task ExecuteAsync(AccountProfile account, RouteExecutionRequest request,
        IProgress<RouteExecutionProgress>? progress, CancellationToken token)
    {
        var binding = await reader.GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        var address = binding.KmBox;
        await guard.UseDmaLeaseAsync(binding, Path.GetDirectoryName(executable)!,
            cancellation => guard.UseKmBoxExclusiveAsync(address, async exclusive =>
            {
                await using var stream = new RoutePoseStream(executable, binding.DmaReadEndpoint);
                using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
                {
                    IpAddress = address.IpAddress,
                    Port = address.Port,
                    Mac = address.Mac
                });
                await new RouteFollower(stream.ReadAsync, input, progress, dragOptions: RouteDragOptions.FromEnvironment())
                    .ExecuteAsync(request, exclusive).ConfigureAwait(false);
                return true;
            }, cancellation), token).ConfigureAwait(false);
    }
}
