using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Core.Paths;

// Stormwind, map 0. NPC and mailbox endpoints identify the leg. The inn approach is generated offline. Other legs use recorded player positions.
internal static class StormwindMaintenance
{
    internal static readonly HuntRoutePoint Flight = new(-8832.475m, 484.288m, 109.6137m);
    internal static readonly CleanupNpcBinding Merchant = new(1298, "弗德瑞克·斯图瓦", 0)
        { Position = new(-8795.484m, 709.1133m, 102.2838m), CanRepair = true };
    internal const uint MailEntry = 696264;
    internal static readonly HuntRoutePoint Mail = new(-8815.169m, 652.9228m, 94.89658m);
    internal static readonly CleanupNpcBinding Auction = new(8670, "拍卖师希尔顿", 0)
        { Position = new(-8824.283m, 665.7112m, 97.38406m), SellsGoods = false, CanAuction = true };

    internal static MaintenanceSettings Resolve(MaintenanceSettings settings) => !settings.Stormwind ? settings :
        settings with { CleanupNpc = Merchant, RepairNpc = Merchant, ArrowNpc = Merchant, AuctionNpc = Auction };

    internal static bool InCity(HuntRoutePoint p) => PathRecordingBuffer.Distance(p, Flight) < 320;

    internal static bool DirectFromHearthstone(bool confirmed, RoutePosition landing) =>
        confirmed && landing.MapId == 0 && InCity(landing.Point);

    private static readonly HuntRoutePoint[][] Legs =
    [
        // 暴风城 01 飞行师到弓箭修理商
        [
            new(-8833.517m, 483.4529m, 109.6122m),
            new(-8847.774m, 497.6452m, 109.6088m),
            new(-8850.357m, 502.8882m, 109.6088m),
            new(-8857.004m, 510.1003m, 109.6055m),
            new(-8862.075m, 515.6033m, 108.6198m),
            new(-8862.348m, 522.1426m, 107.8956m),
            new(-8864.634m, 524.8934m, 107.4863m),
            new(-8865.137m, 533.11m, 106.6841m),
            new(-8861.477m, 535.4041m, 106.4808m),
            new(-8857.271m, 535.5626m, 106.4203m),
            new(-8855.488m, 535.6298m, 105.9059m),
            new(-8852.562m, 533.5839m, 105.9269m),
            new(-8851.379m, 527.7029m, 106.0447m),
            new(-8847.194m, 527.2675m, 105.7949m),
            new(-8840.828m, 538.8019m, 99.36433m),
            new(-8837.087m, 542.4154m, 97.03445m),
            new(-8831.971m, 547.3566m, 96.52894m),
            new(-8826.302m, 552.8328m, 95.35433m),
            new(-8817.455m, 561.3778m, 94.20135m),
            new(-8816.518m, 566.9556m, 94.15182m),
            new(-8813.979m, 569.989m, 94.15182m),
            new(-8813.622m, 572.1649m, 94.45013m),
            new(-8801.592m, 584.349m, 96.98859m),
            new(-8800.096m, 585.0148m, 97.0947m),
            new(-8793.339m, 591.7506m, 97.60325m),
            new(-8791.202m, 593.8806m, 97.59068m),
            new(-8780.074m, 600.8558m, 97.31239m),
            new(-8768.89m, 611.825m, 97.30832m),
            new(-8764.562m, 616.0709m, 98.2812m),
            new(-8762.811m, 616.7219m, 98.79302m),
            new(-8759.813m, 622.4694m, 100.5977m),
            new(-8758.933m, 628.4315m, 102.1379m),
            new(-8760.178m, 644.3217m, 103.7317m),
            new(-8762.004m, 647.0413m, 103.8279m),
            new(-8762.728m, 650.951m, 103.6904m),
            new(-8769.101m, 660.0499m, 103.6858m),
            new(-8774.007m, 667.0477m, 103.0931m),
            new(-8781.314m, 676.0723m, 102.8463m),
            new(-8784.452m, 678.1049m, 102.6251m),
            new(-8788.085m, 681.5272m, 102.0431m),
            new(-8792.026m, 681.5644m, 101.7079m),
            new(-8796.656m, 685.9601m, 101.6852m),
            new(-8797.871m, 690.1849m, 102.4783m),
            new(-8797.589m, 691.3266m, 102.9721m),
            new(-8797.227m, 692.7944m, 102.9159m),
            new(-8796.971m, 694.4577m, 102.2687m),
            new(-8796.92m, 701.9266m, 102.2821m),
            new(-8795.509m, 706.9094m, 103.2817m),
        ],
        // 暴风城 02 弓箭修理商到邮箱
        [
            new(-8795.509m, 706.9094m, 103.2817m),
            new(-8797.013m, 694.5115m, 102.2694m),
            new(-8797.37m, 692.5131m, 102.9727m),
            new(-8797.586m, 691.3002m, 102.9727m),
            new(-8797.873m, 690.811m, 102.5467m),
            new(-8798.693m, 689.41m, 102.3586m),
            new(-8797.33m, 686.8604m, 101.7503m),
            new(-8791.255m, 681.1104m, 101.8253m),
            new(-8791.255m, 676.9034m, 102.0432m),
            new(-8793.209m, 673.1064m, 101.6587m),
            new(-8793.438m, 671.1105m, 101.589m),
            new(-8794.032m, 669.7053m, 101.4073m),
            new(-8796.359m, 664.2068m, 98.92902m),
            new(-8798.177m, 659.9137m, 96.23243m),
            new(-8798.764m, 657.412m, 95.52242m),
            new(-8799.563m, 651.6291m, 94.5541m),
            new(-8801.164m, 649.7098m, 94.50674m),
            new(-8810.168m, 648.9297m, 94.44609m),
            new(-8812.062m, 651.7641m, 94.90184m),
            new(-8813.843m, 651.8971m, 94.89671m),
        ],
        // 暴风城 03 邮箱到拍卖师
        [
            new(-8813.843m, 651.8971m, 94.89671m),
            new(-8811.138m, 650.6021m, 94.56272m),
            new(-8809.943m, 650.9818m, 94.78326m),
            new(-8809.32m, 650.8212m, 94.58585m),
            new(-8808.42m, 652.1481m, 96.03281m),
            new(-8807.004m, 658.1793m, 96.19613m),
            new(-8805.427m, 661.0827m, 96.19672m),
            new(-8805.234m, 663.848m, 96.19957m),
            new(-8805.994m, 665.2517m, 96.20006m),
            new(-8808.056m, 665.46m, 96.20006m),
            new(-8809.816m, 665.6453m, 95.42357m),
            new(-8821.511m, 666.876m, 95.42579m),
        ],
        // 暴风城 04 拍卖师到飞行师
        [
            new(-8821.511m, 666.876m, 95.42579m),
            new(-8809.41m, 666.0205m, 95.42412m),
            new(-8807.4m, 665.8784m, 96.20147m),
            new(-8805.906m, 665.1249m, 96.20147m),
            new(-8805.424m, 662.4236m, 96.20006m),
            new(-8807.82m, 656.0033m, 96.19543m),
            new(-8807.885m, 653.274m, 96.19543m),
            new(-8808.682m, 652.3624m, 96.19946m),
            new(-8809.824m, 651.0556m, 94.89685m),
            new(-8810.909m, 649.8151m, 94.50688m),
            new(-8810.98m, 645.6716m, 94.22998m),
            new(-8811.334m, 625.2625m, 94.21201m),
            new(-8815.006m, 621.0437m, 94.45174m),
            new(-8815.107m, 610.2362m, 95.57983m),
            new(-8809.807m, 603.2127m, 96.31778m),
            new(-8809.205m, 595.8031m, 97.06551m),
            new(-8810.653m, 591.5413m, 96.86691m),
            new(-8814.828m, 587.1081m, 96.34843m),
            new(-8815.095m, 579.868m, 95.28669m),
            new(-8820.367m, 572.9814m, 94.1515m),
            new(-8830.787m, 562.9235m, 94.46337m),
            new(-8832.51m, 548.0708m, 96.44344m),
            new(-8837.439m, 542.4405m, 97.06545m),
            new(-8839.675m, 537.6594m, 99.58669m),
            new(-8847.906m, 527.5801m, 105.8868m),
            new(-8850.943m, 527.6562m, 106.0418m),
            new(-8851.654m, 533.0062m, 105.9522m),
            new(-8854.062m, 535.2383m, 105.9123m),
            new(-8856.855m, 535.5067m, 106.3839m),
            new(-8860.966m, 535.9014m, 106.4454m),
            new(-8864.663m, 533.8947m, 106.6333m),
            new(-8864.894m, 525.96m, 107.3619m),
            new(-8862.698m, 523.2325m, 107.749m),
            new(-8862.452m, 516.6992m, 108.4693m),
            new(-8856.898m, 510.4795m, 109.6048m),
            new(-8849.966m, 502.7155m, 109.6072m),
            new(-8848.581m, 499.5013m, 109.6072m),
            new(-8833.913m, 485.0173m, 109.6105m),
            new(-8832.864m, 484.605m, 109.6115m),
        ],
    ];

    // Map 0, innkeeper 6740 reference to the shop entrance, then the recorded approach to the counter.
    private static readonly HuntRoutePoint[] InnToMerchant =
    [
        new(-8867.79m, 673.673m, 97.98177m),
        new(-8864m, 669.2m, 97.90305m),
        new(-8862.8m, 665.2m, 97.90306m),
        new(-8858.4m, 659.6m, 96.92909m),
        new(-8851.601m, 661.6m, 97.1642m),
        new(-8842m, 669.6m, 97.91948m),
        new(-8835.2m, 672.4m, 98.27773m),
        new(-8818m, 681.2m, 97.96137m),
        new(-8798.8m, 684.8m, 101.3616m),
        new(-8796.8m, 685.6m, 101.6259m),
        .. Legs[0][^6..]
    ];

    internal static CoordinateRoute? Plan(RoutePosition start, HuntRoutePoint destination, IHuntNavigation navigation,
        HuntMonsterObstacles? obstacles, CancellationToken token, bool fromInn = false)
    {
        token.ThrowIfCancellationRequested();
        if (start.MapId != 0) return null;
        var index = destination == Merchant.Position ? 0 : destination == Mail ? 1 :
            destination == Auction.Position ? 2 : destination == Flight ? 3 : -1;
        if (index < 0) return null;
        var path = fromInn && index == 0 ? InnToMerchant : Legs[index];
        var nearest = Enumerable.Range(0, path.Length).MinBy(i => PathRecordingBuffer.Distance(start.Point, path[i]));
        var distance = PathRecordingBuffer.Distance(start.Point, path[nearest]);
        var first = distance <= 1.2 && nearest < path.Length - 1 ? nearest + 1 : nearest;
        List<HuntRoutePoint> points = [];
        if (distance > 3 || Math.Abs(start.Point.Z - path[nearest].Z) > 1.5m)
        {
            var join = navigation.PlanTravelLeg(start, path[nearest], .85, token, obstacles);
            if (join is null || join.MapId != 0 || PathRecordingBuffer.Distance(join.Waypoints.LastOrDefault(start.Point), path[nearest]) > .85)
                return null;
            points.AddRange(join.Waypoints);
            first = nearest + 1;
        }
        points.AddRange(path.Skip(first));
        if (points.Count == 0) return null;
        var length = points.Prepend(start.Point).Zip(points, PathRecordingBuffer.Distance).Sum();
        var route = new CoordinateRoute(0, start.Point, points, length)
        {
            DetailedGround = true, FinalReach = index == 0 ? .35m : .85m, ProjectedGoal = points[^1]
        };
        return obstacles?.Blocks(route) == true || !navigation.AllowsFixedRoute(route) ? null : route;
    }
}
