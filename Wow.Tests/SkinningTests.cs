using Wow.Infrastructure.Vmm;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class SkinningTests
{
    internal static void RouteAndPrompt()
    {
        var route = new CoordinateRoute(1, new(10412.7m, 762.5903m, 1325.365m),
            [new(10408.8m, 760.4m, 1322.68m), new(10402, 760, 1322.68m), new(10400, 756, 1322)], 15);
        var walk = route.ToWalkRequest(5);
        var lesson = SkinningTraining.TrainerWalk(route, walk);
        if (lesson.CornerReachOverride!(0) != .85m || lesson.CornerReachOverride(1) != null ||
            lesson.CornerReachDistance != 5 || lesson.ReachDistance != walk.ReachDistance ||
            SkinningTraining.TrainerWalk(route, walk with { CornerReachOverride = _ => .35m }).CornerReachOverride!(0) != .35m)
            throw new Exception("下坡接近航点，保留普通转角、特殊入口和终点约束");
        const string prompt = "你只能学习两个专业。你要学习|cffffd200剥皮|r作为你的第一个专业吗？";
        if (!TrainerUi.ConfirmSkinning("CONFIRM_PROFESSION", prompt, "接受") ||
            TrainerUi.ConfirmSkinning("CONFIRM_PROFESSION", prompt.Replace("剥皮", "制皮"), "接受") ||
            TrainerUi.ConfirmSkinning("OTHER", prompt, "接受"))
            throw new Exception("只接受剥皮专业确认");
    }

    internal static void Knife()
    {
        var row = new byte[0x98];
        WriteUInt64LittleEndian(row, 82);
        WriteUInt32LittleEndian(row.AsSpan(12), 1);
        WriteUInt32LittleEndian(row.AsSpan(16), 1);
        WriteInt32LittleEndian(row.AsSpan(20), -1);
        WriteUInt32LittleEndian(row.AsSpan(40), 7005);
        if (Decode() is not [{ EntryId: 7005, Copper: 82 }]) throw new Exception("单把剥皮小刀未识别");
        WriteUInt32LittleEndian(row.AsSpan(16), 200);
        if (Decode().Length > 0) throw new Exception("小刀不能当成箭");
        MerchantArrowOffer[] Decode() => WowMerchantLayout.DecodeArrowOffers(row, null);
    }
}
