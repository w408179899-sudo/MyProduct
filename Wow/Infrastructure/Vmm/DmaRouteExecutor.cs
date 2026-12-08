using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hardware;
using Wow.Core.Paths;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaRouteExecutor(DmaGameSnapshotReader reader, DeviceProbeGuard guard, string executable, IAppLogger? logger = null)
{
    public Task ExecuteAsync(AccountProfile account, RouteExecutionRequest request,
        IProgress<RouteExecutionProgress>? progress, CancellationToken token)
        => ExecutePreparedAsync(account, (_, _) => Task.FromResult<RouteExecutionRequest?>(request), progress, token);

    internal async Task ExecutePreparedAsync(AccountProfile account,
        Func<Func<CancellationToken, Task<RouteFollowPose>>, CancellationToken, Task<RouteExecutionRequest?>> prepare,
        IProgress<RouteExecutionProgress>? progress, CancellationToken token, Action<RoutePosition>? observePosition = null,
        Func<HardwareProfile, CancellationToken, Task<bool>>? tryCompleteTravel = null)
    {
        var binding = await reader.GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        var address = binding.KmBox;
        await guard.UseDmaLeaseAsync(binding, Path.GetDirectoryName(executable)!,
            cancellation => guard.UseKmBoxExclusiveAsync(address, async exclusive =>
            {
                if (tryCompleteTravel is not null && await tryCompleteTravel(binding, exclusive).ConfigureAwait(false)) return true;
                await using var stream = new RoutePoseStream(executable, binding.DmaReadEndpoint);
                var request = await prepare(stream.ReadAsync, exclusive).ConfigureAwait(false);
                if (request is null) return true;
                using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
                {
                    IpAddress = address.IpAddress,
                    Port = address.Port,
                    Mac = address.Mac
                });
                var calibration = request.CameraCalibration ?? account.Automation.CameraCalibration;
                Func<CancellationToken, Task<RouteFollowPose>> read = observePosition is null ? stream.ReadAsync : async readToken =>
                {
                    var pose = await stream.ReadAsync(readToken).ConfigureAwait(false);
                    observePosition(pose.Position);
                    return pose;
                };
                await new RouteFollower(read, input, progress, dragOptions: RouteDragOptions.ForCamera(calibration), logger: logger)
                    .ExecuteAsync(request, exclusive).ConfigureAwait(false);
                return true;
            }, cancellation), token).ConfigureAwait(false);
    }
}
