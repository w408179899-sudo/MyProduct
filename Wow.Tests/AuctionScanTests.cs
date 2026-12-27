namespace Wow.Tests;

internal static class AuctionScanTests
{
    internal static void Price()
    {
        var defaults = new Wow.Core.Accounts.AuctionScanSettings();
        if (defaults.TimeoutSeconds != 15 || defaults.Quantity != 1 ||
            (defaults with { TimeoutSeconds = 0, Quantity = 0 }).Normalize() is not { TimeoutSeconds: 5, Quantity: 1 })
            throw new InvalidOperationException();
        var rule = new Wow.Core.Accounts.AuctionScanSettings("魔纹布", 384);
        if (!rule.Allows("魔纹布", 384, 1) || rule.Allows("魔纹布", 385, 1) ||
            rule.Allows("魔纹布", 0, 1) || rule.Allows("魔纹布", 300, 2) ||
            rule.Allows("魔纹布卷", 300, 1)) throw new InvalidOperationException();
    }
}
