namespace Wow.Core.Accounts;

internal sealed record AuctionMaterial(int Id, string Name, long Copper, int Available)
{
    internal string Price => Money(Copper);

    internal static string Money(long copper) => copper switch
    {
        >= 10000 => $"{copper / 10000} 金 {copper / 100 % 100} 银 {copper % 100} 铜",
        >= 100 => $"{copper / 100} 银 {copper % 100} 铜",
        _ => $"{copper} 铜"
    };
}
