using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal static class IronforgeMaintenance
{
    internal const uint FlightEntry = 1573;
    internal const uint MailEntry = 650593;
    internal static readonly HuntRoutePoint Flight = new(-4821.125m, -1152.396m, 502.2125m);
    internal static readonly HuntRoutePoint Mail = new(-4910.382m, -976.2117m, 501.4079m);
    internal static readonly CleanupNpcBinding Gun = new(5123, "布雷塔·金怒", 0)
        { Position = new(-4913.433m, -1284.47m, 505.2938m), CanRepair = true };
    internal static readonly CleanupNpcBinding Bow = new(5122, "斯克米·金怒", 0)
        { Position = new(-4921.134m, -1280.97m, 511.9619m), CanRepair = true };
    internal static readonly CleanupNpcBinding Auction = new(8671, "拍卖师巴克尔", 0)
        { Position = new(-4948.009m, -901.5277m, 505.088m), SellsGoods = false, CanAuction = true };

    // Stay on the floor in front of the raised counter.
    private static readonly HuntRoutePoint GunStand = new(-4916.68m, -1285.65m, 505.2934m);
    private static readonly HuntRoutePoint BowStand = new(-4918.893m, -1279.983m, 511.9598m);
    private static readonly HuntRoutePoint[] ToShop =
    [
        new(-4823.125m, -1153.528m, 502.2114m),
        new(-4827.6m, -1157.2m, 502.2098m),
        new(-4834.4m, -1157.2m, 502.1954m),
        new(-4850.4m, -1144.4m, 502.2036m),
        new(-4864.8m, -1130.4m, 502.1786m),
        new(-4872m, -1129.6m, 502.2015m),
        new(-4878m, -1126.8m, 502.2122m),
        new(-4883.6m, -1122.4m, 502.2122m),
        new(-4890.8m, -1121.6m, 501.9753m),
        new(-4896.4m, -1122.8m, 501.6977m),
        new(-4901.2m, -1126.8m, 501.6977m),
        new(-4911.6m, -1129.6m, 501.6977m),
        new(-4916.8m, -1135.6m, 501.5569m),
        new(-4917.6m, -1140.4m, 501.4203m),
        new(-4925.2m, -1151.6m, 501.4692m),
        new(-4926.4m, -1169.6m, 501.6382m),
        new(-4930.4m, -1177.6m, 501.6535m),
        new(-4936.8m, -1185.2m, 501.6967m),
        new(-4939.2m, -1203.6m, 501.6595m),
        new(-4939.2m, -1222.8m, 501.6517m),
        new(-4937.2m, -1238m, 501.6602m),
        new(-4935.2m, -1242.8m, 501.6605m),
        new(-4935.2m, -1262m, 501.6634m),
        new(-4934.8m, -1271.6m, 501.6652m),
        new(-4925.6m, -1276.4m, 505.2752m),
        new(-4924.8m, -1278.8m, 505.2752m),
        new(-4926.8m, -1283.2m, 505.2768m),
        new(-4922m, -1286m, 505.2938m),
    ];
    // Hearthstone arrival inside the inn. Join the same road after the seventh turn.
    private static readonly HuntRoutePoint[] FromInn =
    [
        new(-4840.232m, -860.3801m, 501.9138m),
        new(-4848.166m, -870.666m, 501.9186m),
        new(-4850.388m, -873.6105m, 501.9186m),
        new(-4849.811m, -878.7043m, 501.9109m),
        new(-4847.666m, -879.666m, 501.7186m),
        new(-4795.166m, -886.666m, 501.7186m),
        new(-4778.666m, -889.166m, 501.7186m),
        new(-4763.166m, -892.666m, 501.7186m),
        new(-4752.166m, -896.166m, 501.7186m),
        new(-4702.666m, -939.166m, 501.7186m),
        new(-4701.166m, -940.666m, 501.7186m),
        new(-4694.166m, -961.666m, 501.7186m),
        new(-4694.166m, -963.666m, 501.7186m),
        new(-4700.666m, -969.666m, 501.9186m),
        new(-4713.166m, -978.166m, 501.7186m),
        new(-4743.666m, -991.666m, 501.5186m),
        new(-4778.666m, -1019.666m, 502.3185m),
        new(-4805.666m, -1035.166m, 502.3185m),
        new(-4806.666m, -1036.166m, 502.3185m),
        new(-4813.166m, -1059.666m, 502.3185m),
        new(-4814.166m, -1063.166m, 502.3185m),
        new(-4835.666m, -1084.166m, 502.3185m),
        new(-4861.166m, -1093.666m, 502.3185m),
        new(-4866.166m, -1099.166m, 502.3185m),
        new(-4883.6m, -1122.4m, 502.3185m),
        .. ToShop[8..]
    ];
    private static readonly HuntRoutePoint[] Upstairs =
    [
        new(-4919m, -1285.9m, 505.2936m),
        new(-4918m, -1288.6m, 505.2936m),
        new(-4914.4m, -1290m, 505.2936m),
        new(-4911.6m, -1290m, 505.2936m),
        new(-4908.8m, -1284.8m, 508.3484m),
        new(-4910m, -1282.8m, 508.6933m),
        new(-4914.8m, -1280.4m, 511.9592m),
        BowStand
    ];
    private static readonly HuntRoutePoint[] Downstairs =
    [
        BowStand,
        new(-4914.4m, -1280.4m, 511.9594m),
        new(-4912m, -1282m, 510.1207m),
        new(-4910.4m, -1282.4m, 509.0539m),
        new(-4908.8m, -1284m, 508.3484m),
        new(-4909.6m, -1286.8m, 507.4468m),
        new(-4911.6m, -1290m, 505.2936m),
        new(-4914.4m, -1290m, 505.2936m),
    ];
    private static readonly HuntRoutePoint[] ToMail =
    [
        new(-4926.8m, -1283.6m, 505.2768m),
        new(-4924.8m, -1277.2m, 505.2746m),
        new(-4928m, -1275.2m, 504.7219m),
        new(-4934.4m, -1272m, 501.6653m),
        new(-4935.2m, -1269.6m, 501.6649m),
        new(-4935.2m, -1250.4m, 501.6609m),
        new(-4936m, -1240m, 501.6603m),
        new(-4938.4m, -1233.2m, 501.6599m),
        new(-4939.2m, -1214m, 501.6595m),
        new(-4938.8m, -1196.4m, 501.5618m),
        new(-4937.2m, -1193.2m, 501.5991m),
        new(-4936m, -1183.6m, 501.6888m),
        new(-4932m, -1178.8m, 501.6644m),
        new(-4930.4m, -1174.4m, 501.6559m),
        new(-4925.6m, -1168m, 501.6219m),
        new(-4924.4m, -1149.6m, 501.4671m),
        new(-4916.8m, -1138.4m, 501.4596m),
        new(-4916m, -1134m, 501.616m),
        new(-4896.8m, -1114.8m, 501.6977m),
        new(-4892m, -1112.4m, 501.9645m),
        new(-4883.6m, -1105.6m, 502.2124m),
        new(-4881.6m, -1100.8m, 502.2135m),
        new(-4879.2m, -1081.6m, 502.215m),
        new(-4878.8m, -1064m, 502.2036m),
        new(-4881.6m, -1060m, 502.2122m),
        new(-4890m, -1055.6m, 502.1078m),
        new(-4893.6m, -1052.8m, 502.0646m),
        new(-4904.8m, -1048m, 501.9492m),
        new(-4915.2m, -1042m, 501.8308m),
        new(-4934.4m, -1032m, 501.6186m),
        new(-4942.8m, -1026.4m, 501.5139m),
        new(-4947.2m, -1021.6m, 501.4553m),
        new(-4942.4m, -1010m, 501.4403m),
        new(-4942m, -996.4m, 501.4476m),
        new(-4937.6m, -992.4m, 501.4517m),
        // Leave clearance around the obstruction at (-4924, -984.4).
        new(-4929.666m, -981.166m, 501.5186m),
        new(-4926.666m, -975.166m, 501.5324m),
        new(-4911.2m, -976m, 501.4473m),
    ];
    private static readonly HuntRoutePoint[] ToAuction =
    [
        ToMail[^1],
        new(-4928m, -958m, 501.53m),
        new(-4930.8m, -952.4m, 501.5703m),
        new(-4931.2m, -941.2m, 501.6293m),
        new(-4936.8m, -936.4m, 503.0858m),
        new(-4941.2m, -930.8m, 502.4992m),
        new(-4942.4m, -928.8m, 501.6593m),
        new(-4945.6m, -928.4m, 501.6593m),
        new(-4947.2m, -925.6m, 503.2686m),
        new(-4948.4m, -921.6m, 504.2632m),
        new(-4951.6m, -916.4m, 504.2627m),
        new(-4950m, -903.6m, 503.8398m),
    ];
    private static readonly HuntRoutePoint[] ToFlight =
    [
        ToAuction[^1],
        new(-4951.6m, -917.6m, 504.262m),
        new(-4947.2m, -923.6m, 503.9803m),
        new(-4946.8m, -926.8m, 502.7242m),
        new(-4945.2m, -928.8m, 501.6593m),
        new(-4941.6m, -929.2m, 501.6593m),
        new(-4939.6m, -933.2m, 502.9366m),
        new(-4934m, -940.8m, 502.4979m),
        new(-4933.2m, -944.8m, 501.6215m),
        new(-4935.6m, -948.8m, 501.612m),
        new(-4939.6m, -953.6m, 501.6065m),
        new(-4942m, -964.4m, 501.5703m),
        new(-4942m, -983.6m, 501.4782m),
        new(-4942.4m, -1002.8m, 501.4403m),
        new(-4943.2m, -1013.2m, 501.4403m),
        new(-4947.2m, -1021.6m, 501.4553m),
        new(-4944.4m, -1024.8m, 501.4893m),
        new(-4938.4m, -1030m, 501.5739m),
        new(-4924.8m, -1037.2m, 501.7296m),
        new(-4905.6m, -1047.6m, 501.9402m),
        new(-4891.2m, -1054.4m, 502.092m),
        new(-4887.6m, -1057.2m, 502.1354m),
        new(-4884m, -1058.4m, 502.1732m),
        new(-4880.4m, -1061.2m, 502.2089m),
        new(-4878.4m, -1068.4m, 502.2078m),
        new(-4876.4m, -1087.6m, 502.2146m),
        new(-4872.4m, -1093.6m, 502.2144m),
        new(-4871.2m, -1108.4m, 502.2126m),
        new(-4863.2m, -1122m, 502.2123m),
        new(-4860m, -1130.4m, 502.1951m),
        new(-4857.2m, -1134m, 502.1998m),
        new(-4856m, -1138.4m, 502.1987m),
        new(-4844m, -1149.6m, 502.2059m),
        new(-4832.8m, -1157.6m, 502.2077m),
        new(-4826.4m, -1156.8m, 502.2107m),
        new(-4822m, -1152.8m, 502.2111m),
    ];

    internal static readonly CityRoute GunRoute = new("Ironforge", Flight, Gun, MailEntry, Mail, Auction,
        [[.. ToShop, GunStand], [GunStand, new(-4922m, -1286m, 505.2938m), .. ToMail], ToAuction, ToFlight], [.. FromInn, GunStand]);
    internal static readonly CityRoute BowRoute = new("Ironforge", Flight, Bow, MailEntry, Mail, Auction,
        [[.. ToShop, .. Upstairs], [.. Downstairs, .. ToMail], ToAuction, ToFlight], [.. FromInn, .. Upstairs])
        { MerchantToFlight = [.. Downstairs, Upstairs[1], Upstairs[0], .. ToShop.Reverse()] };

    private static readonly CleanupNpcBinding Remus = new(8720, "拍卖师雷姆斯", 0)
        { Position = new(-4963.188m, -904.619m, 505.0881m), SellsGoods = false, CanAuction = true };
    private static readonly HuntRoutePoint RemusStand = new(-4959.707m, -908.5015m, 503.8369m);
    private static readonly CityRoute GunRemus = WithRemus(GunRoute);
    private static readonly CityRoute BowRemus = WithRemus(BowRoute);

    private static CityRoute WithRemus(CityRoute route) =>
        new(route.Key, Flight, route.Merchant, MailEntry, Mail, Remus,
            [route.Legs[0].Approach, route.Legs[1].Approach, [.. ToAuction[..^1], RemusStand],
                [RemusStand, .. ToFlight[1..]]], route.InnToMerchant)
            { MerchantToFlight = route.MerchantToFlight };

    internal static CityRoute Select(bool bow, CleanupNpcBinding? auction) =>
        auction is { CanAuction: true, MapId: 0, Position: { } point } && auction.EntryId == Remus.EntryId &&
        RouteArrival.Auctioneer.Contains(point, Remus.Position!.Value)
            ? (bow ? BowRemus : GunRemus) : (bow ? BowRoute : GunRoute);
}
