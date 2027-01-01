namespace AIEngine.Core;

public sealed record ResourceBudget(int MaxMemoryMiB = 512, int MinFreeMiB = 256, int CpuPercent = 80, int Concurrency = 1)
{
    public ResourceBudget Validate()
    {
        if (MaxMemoryMiB < 1 || MinFreeMiB < 0 || CpuPercent is < 1 or > 100 || Concurrency is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(ResourceBudget));
        return this;
    }
}
public record ResourceReading(long WorkingBytes, long AvailableBytes, double CpuPercent, long UtcMs, long ElapsedMs);
public record Admission(ResourceBudget Limits, ResourceReading Reading, bool Allowed, string Reason, int RecoverySamples);
public sealed class TrainingGovernor
{
    readonly ResourceBudget budget;
    ResourceReading? last;
    int recovery;
    long lastRecovery;
    public TrainingGovernor(ResourceBudget limits) => budget = limits.Validate();
    public Admission Sample(ResourceReading r)
    {
        string reason = last != null && (r.ElapsedMs < last.ElapsedMs || Math.Abs((double)r.UtcMs - last.UtcMs - (r.ElapsedMs - last.ElapsedMs)) > 2000)
            ? "clock-jump" : r.WorkingBytes < 0 || r.WorkingBytes > budget.MaxMemoryMiB * 1048576L ? "memory" :
            r.AvailableBytes < budget.MinFreeMiB * 1048576L ? "disk" :
            !double.IsFinite(r.CpuPercent) || r.CpuPercent < 0 || r.CpuPercent > budget.CpuPercent ? "cpu" : "";
        last = r;
        if (reason != "") { recovery = 2; lastRecovery = r.ElapsedMs; }
        else if (recovery > 0)
        {
            if (r.ElapsedMs - lastRecovery >= 500) { recovery--; lastRecovery = r.ElapsedMs; }
            if (recovery > 0) reason = "recovering";
        }
        return new(budget, r, reason == "", reason, recovery);
    }
}
