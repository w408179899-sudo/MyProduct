namespace Wow.Core.Accounts;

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
    internal AuctionScanStats Latest => _latest;
    internal void Update(AuctionScanStats value) => _latest = value;
    public void Report(string value) => messages.Report(value);
}
