namespace Wow.Tests;

internal static class AuctionScanTests
{
    internal static void Price()
    {
        var summary = new Wow.Core.Accounts.PluginPurchaseStats(1, "太阳草", 7, 2, 4, 800, 1, 1, 3, 0, 2, 4).Summary();
        if (!summary.Contains("成交 4 单 / 8 件") || !summary.Contains("2 单金额待核实") ||
            !summary.Contains("待核实 1") || summary.Contains("均价"))
            throw new InvalidOperationException("混价成交的件数和金额必须分开统计");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Wow", "Wow.csproj"))) root = root.Parent;
        var scan = File.ReadAllText(Path.Combine(root!.FullName, "Wow", "Infrastructure", "Vmm", "DmaAuctionScan.cs"));
        var collect = scan[scan.IndexOf("async Task Collect(", StringComparison.Ordinal)..scan.IndexOf("return await run(new(", StringComparison.Ordinal)];
        if (!scan.Contains("timed.MoveMouseCurveAsync") || !collect.Contains("input.Motion = account.Automation.MouseMotion") ||
            !collect.Contains("account.PointMouseMovement") || !collect.Contains("input.Motion = previousMotion"))
            throw new InvalidOperationException("扫拍卖应保留快速移动，仅收邮件期间应用账号鼠标配置");
        if (Wow.Infrastructure.Vmm.ScanListingUi.Target([943, 948, 949, 950]) != 948 ||
            Wow.Infrastructure.Vmm.ScanListingUi.Target([101, 301, 201, 401]) != null ||
            Wow.Infrastructure.Vmm.ScanListingUi.Target([120, 120, 222]) != 221 ||
            Wow.Infrastructure.Vmm.ScanListingUi.Target([0, 99, 100]) != null ||
            Wow.Infrastructure.Vmm.ScanListingUi.Target([1, 1, 1]) != null)
            throw new InvalidOperationException("实时第三低价减一铜或不足三条处理错误");
        var defaults = new Wow.Core.Accounts.AuctionScanSettings();
        if (defaults.ReserveCopper != 2000 || (defaults with { ReserveCopper = 0 }).Normalize().ReserveCopper != 0 ||
            (defaults with { ReserveCopper = long.MaxValue }).Normalize().ReserveCopper != 9999999999)
            throw new InvalidOperationException("扫拍卖保留金额默认值或边界无效");
        if ((defaults with { Quantity = 20001 }).Normalize().Quantity != 20000 || defaults.MaxCopper != 1 || defaults.TimeoutSeconds != 2 || defaults.Quantity != 1 ||
            (defaults with { TimeoutSeconds = 0, Quantity = 0 }).Normalize() is not { TimeoutSeconds: 1, Quantity: 1 })
            throw new InvalidOperationException();
        var rule = new Wow.Core.Accounts.AuctionScanSettings("魔纹布", 384);
        if (!rule.Allows("魔纹布", 384, 1) || rule.Allows("魔纹布", 385, 1) ||
            rule.Allows("魔纹布", 0, 1) || rule.Allows("魔纹布", 300, 2) ||
            rule.Allows("魔纹布卷", 300, 1)) throw new InvalidOperationException();
    }
}
