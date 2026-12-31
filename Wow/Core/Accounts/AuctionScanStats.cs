namespace Wow.Core.Accounts;

internal sealed record PluginPurchaseStats(int ItemId, string Name, int Requests, int Orders, int Quantity,
    long Spent, int Failed, int Skipped, int Unknown, int Pending, int Unpriced = 0, int UnpricedQty = 0)
{
    internal string Summary()
    {
        var average = Quantity == 0 ? "—" : AuctionMaterial.Money((long)Math.Round((decimal)Spent / Quantity, MidpointRounding.AwayFromZero));
        var cost = Unpriced > 0 ? $"其中 {Unpriced} 单金额待核实" : $"花费 {AuctionMaterial.Money(Spent)}   均价 {average}";
        return $"本次开窗 · {Name}   询价 {Requests} 次   成交 {Orders + Unpriced} 单 / {Quantity + UnpricedQty} 件   " +
            $"{cost}   未达条件 {Skipped}   失败 {Failed}   待核实 {Pending + Unknown - Unpriced}";
    }
}

internal sealed record AuctionScanStats(int Purchased = 0, long Spent = 0, int Refreshes = 0,
    int Misses = 0, int Pending = 0, long UnverifiedDebit = 0)
{
    internal string Average => Purchased == 0 ? "—" :
        AuctionMaterial.Money((long)Math.Round((decimal)Spent / Purchased, MidpointRounding.AwayFromZero));
}

// Keep the last immutable snapshot even when the UI receives the completion before a queued progress message.
internal sealed class AuctionScanProgress(IProgress<string> messages) : IProgress<string>
{
    private volatile AuctionScanStats _latest = new();
    private volatile string _pluginSummary = "正在连接插件统计…";
    internal string PluginSummary => _pluginSummary;
    internal void ReportPlugin(string message) => _pluginSummary = message;
    private long _keyCount;
    internal long KeyCount => Interlocked.Read(ref _keyCount);
    internal void KeySent() => Interlocked.Increment(ref _keyCount);
    internal volatile int LiveIntervalMs;
    private long _started = System.Diagnostics.Stopwatch.GetTimestamp();
    internal TimeSpan Elapsed => System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref _started));
    internal AuctionScanStats Latest => _latest;
    internal void Update(AuctionScanStats value)
    {
        // A completed round clears the purchase count. Mid-round mail and listing keep it.
        if (_latest.Purchased > 0 && value.Purchased == 0)
            Volatile.Write(ref _started, System.Diagnostics.Stopwatch.GetTimestamp());
        _latest = value;
    }
    public void Report(string value) => messages.Report(value);
}
