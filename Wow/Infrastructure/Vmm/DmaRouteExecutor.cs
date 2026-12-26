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
        Func<HardwareProfile, CancellationToken, Task<bool>>? tryCompleteTravel = null,
        Func<Func<CancellationToken, Task<RouteFollowPose>>, RouteWalkBlockedException, CancellationToken, Task<RouteExecutionRequest?>>? replanGround = null,
        TimeSpan? walkBudget = null,
        Func<Func<CancellationToken, Task<RouteFollowPose>>, RouteWalkBlockedException, CancellationToken, Task<RouteExecutionRequest?>>? prepareSideStep = null)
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
                using var walkDeadline = CancellationTokenSource.CreateLinkedTokenSource(exclusive);
                if (walkBudget.HasValue) walkDeadline.CancelAfter(walkBudget.Value);
                try
                {
                    await ExecutePreparedRouteAsync(request, FollowAsync, replanGround is null ? null : ReplanAsync,
                        walkDeadline.Token, prepareSideStep is null ? null : SideStepAsync).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!exclusive.IsCancellationRequested && walkDeadline.IsCancellationRequested)
                {
                    throw new TimeoutException("点对点走路超时，移动已停止。");
                }
                return true;

                Task FollowAsync(RouteExecutionRequest walk, CancellationToken cancellation) =>
                    new RouteFollower(read, input, progress, dragOptions: RouteDragOptions.ForCamera(calibration),
                        cameraInput: new() { UseMiddleMouse = account.Automation.UseMiddleMouse }, logger: logger)
                        .ExecuteAsync(walk, cancellation);
                Task<RouteExecutionRequest?> ReplanAsync(RouteWalkBlockedException error, CancellationToken cancellation) =>
                    replanGround!(stream.ReadAsync, error, cancellation);
                Task<RouteExecutionRequest?> SideStepAsync(RouteWalkBlockedException error, CancellationToken cancellation) =>
                    prepareSideStep!(stream.ReadAsync, error, cancellation);
            }, cancellation), token).ConfigureAwait(false);
    }

    internal static async Task ExecutePreparedRouteAsync(RouteExecutionRequest request,
        Func<RouteExecutionRequest, CancellationToken, Task> follow,
        Func<RouteWalkBlockedException, CancellationToken, Task<RouteExecutionRequest?>>? replan, CancellationToken token,
        Func<RouteWalkBlockedException, CancellationToken, Task<RouteExecutionRequest?>>? sideStep = null)
    {
        var retries = new WalkReplans();
        while (true)
        {
            try
            {
                await follow(request, token).ConfigureAwait(false);
                return;
            }
            catch (RouteWalkBlockedException error) when (replan is not null && !token.IsCancellationRequested)
            {
                if (!retries.TryAdd(error.StoppedAt)) throw;
                if (sideStep is not null && await sideStep(error, token).ConfigureAwait(false) is { } escape)
                {
                    token.ThrowIfCancellationRequested();
                    try { await follow(escape, token).ConfigureAwait(false); }
                    catch (RouteWalkBlockedException) when (!token.IsCancellationRequested) { }
                }
                token.ThrowIfCancellationRequested();
                if (await replan(error, token).ConfigureAwait(false) is not { } replacement) return;
                token.ThrowIfCancellationRequested();
                request = replacement;
            }
        }
    }
}
