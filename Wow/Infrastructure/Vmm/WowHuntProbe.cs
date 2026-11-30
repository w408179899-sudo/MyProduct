using System.Text.Json;
using Hardware.Dma;
using Vmmsharp;
using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Vmm;

internal static class WowHuntProbe
{
    internal const string Command = "--capture-hunt-world";

    internal static int Run(string endpoint)
    {
        try
        {
            using var vmm = new WowReadOnlyVmm(DmaReadEndpoint.Parse(endpoint).ToString());
            var output = new ProbeLogger();
            using var snapshots = new WowSkillSnapshotProvider(new WowSkillReader(vmm), output);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var world = snapshots.ReadWorldAsync(deadline.Token).GetAwaiter().GetResult();
            var monsters = snapshots.ReadMonstersAsync(deadline.Token).GetAwaiter().GetResult();
            var (_, pose) = snapshots.ReadPoseAsync(deadline.Token).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new { World = world, Monsters = monsters, Pose = pose }));
            return 0;
        }
        catch (OperationCanceledException) { return 2; }
        catch (Exception error) when (error is VmmException or ArgumentException or InvalidOperationException
            or DllNotFoundException or BadImageFormatException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private sealed class ProbeLogger : IAppLogger
    {
        public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null) { }
        public void Warn(string eventName, IReadOnlyDictionary<string, object?>? fields = null) =>
            Console.Error.WriteLine(JsonSerializer.Serialize(new { Event = eventName, Fields = fields }));
        public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null) =>
            Console.Error.WriteLine(exception.Message);
    }
}
