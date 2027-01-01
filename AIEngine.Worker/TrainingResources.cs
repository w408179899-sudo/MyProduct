using AIEngine.Core;
using System.Diagnostics;

internal sealed class Pressure(string reason) : Exception(reason);
internal sealed class TrainingResources : IDisposable
{
    readonly Process process = Process.GetCurrentProcess();
    readonly TrainingGovernor governor;
    readonly DriveInfo volume;
    readonly Stopwatch timer = Stopwatch.StartNew();
    long lastMs;
    double cpuStart;
    double percent;
    readonly object sync = new();
    public ResourceBudget Limits { get; }
    public TrainingResources(string root, ResourceBudget limits)
    {
        governor = new(limits);
        Limits = limits;
        volume = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
        cpuStart = process.TotalProcessorTime.TotalMilliseconds;
    }
    public Admission Sample()
    {
        lock (sync)
        {
            process.Refresh();
            long ms = timer.ElapsedMilliseconds;
            if (ms - lastMs >= 250)
            {
                var cpu = process.TotalProcessorTime.TotalMilliseconds;
                percent = 100 * (cpu - cpuStart) / (ms - lastMs) / Environment.ProcessorCount;
                cpuStart = cpu; lastMs = ms;
            }
            return governor.Sample(new(process.WorkingSet64, volume.AvailableFreeSpace, percent, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ms));
        }
    }
    public void Check()
    {
        var status = Sample();
        if (!status.Allowed) throw new Pressure(status.Reason);
    }
    public void Dispose() => process.Dispose();
}
