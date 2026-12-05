using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaGameSnapshotReader
{
    private static readonly TimeSpan RadarInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RadarRetry = TimeSpan.FromMilliseconds(700);

    internal async IAsyncEnumerable<RoutePosition?> WatchRadarPositionAsync(AccountProfile account,
        [EnumeratorCancellation] CancellationToken token)
    {
        using var tracking = CancellationTokenSource.CreateLinkedTokenSource(token);
        var updates = Channel.CreateBounded<RoutePosition?>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        var producer = Task.Run(ProduceAsync);
        try
        {
            await foreach (var position in updates.Reader.ReadAllAsync(token).ConfigureAwait(false))
                yield return position;
        }
        finally
        {
            await tracking.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(false);
        }

        async Task ProduceAsync()
        {
            var cancellation = tracking.Token;
            try
            {
                using var ticks = new PeriodicTimer(RadarInterval);
                do
                {
                    try
                    {
                        if (await ReadWorkerPositionAsync(account.Id, cancellation).ConfigureAwait(false) is { } reply)
                            updates.Writer.TryWrite(reply.Snapshot);
                        else
                            await WatchIdleRadarAsync(account, updates.Writer, cancellation).ConfigureAwait(false);
                    }
                    catch (Exception error) when (!cancellation.IsCancellationRequested &&
                        error is OperationCanceledException or InvalidOperationException or IOException or InvalidDataException
                            or TimeoutException or ArgumentException or System.ComponentModel.Win32Exception)
                    {
                        updates.Writer.TryWrite(null);
                        await Task.Delay(RadarRetry, cancellation).ConfigureAwait(false);
                    }
                } while (await ticks.WaitForNextTickAsync(cancellation).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) { updates.Writer.TryComplete(error); }
            finally { updates.Writer.TryComplete(); }
        }
    }

    private async Task WatchIdleRadarAsync(AccountProfile account, ChannelWriter<RoutePosition?> updates,
        CancellationToken token)
    {
        var binding = await GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        await guard.UseDmaLeaseAsync(binding, Path.GetDirectoryName(executable)!, async cancellation =>
        {
            await using var stream = new RoutePoseStream(executable, binding.DmaReadEndpoint);
            using var ticks = new PeriodicTimer(RadarInterval);
            do
            {
                if (workers?.HasStartingOrRunningWorker(account.Id) == true) return true;
                updates.TryWrite(await stream.ReadPositionAsync(cancellation).ConfigureAwait(false));
            } while (await ticks.WaitForNextTickAsync(cancellation).ConfigureAwait(false));
            return true;
        }, token).ConfigureAwait(false);
    }

    private async Task<WorkerProcessManager.WorkerSnapshotReply<RoutePosition>?> ReadWorkerPositionAsync(Guid accountId,
        CancellationToken token)
    {
        if (workers is null) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(350));
        return await workers.ReadSnapshotAsync<RoutePosition>(accountId, WorkerSnapshotAccess.RadarPosition, deadline.Token,
            retryMissing: false)
            .ConfigureAwait(false);
    }
}
