namespace Wow.Infrastructure.Paths;

internal sealed record WowNavigationMap(uint Id, uint WdtId, int ParentMapId, string Name);

internal static class WowNavigationMaps
{
    // This is the resource build used by package manifests and saved radar maps.
    internal static Version DataBuild { get; } = new(1, 60, 1, 71139);

    // WDT references verified against WoW Forever 1.60.1.71346. The bundled archive records its own coverage.
    private static readonly WowNavigationMap[] Maps =
    [
        new(0, 775971, -1, "Eastern Kingdoms"),
        new(1, 782779, -1, "Kalimdor"),
        new(13, 857697, -1, "Test Dungeon"),
        new(25, 863335, -1, "Scott Test"),
        new(29, 2323096, -1, "CashTest"),
        new(30, 790112, -1, "Alterac Valley"),
        new(33, 790796, -1, "Shadowfang Keep"),
        new(34, 791060, -1, "Stormwind Stockade"),
        new(35, 870849, -1, "<unused>StormwindPrison"),
        new(36, 780605, -1, "Deadmines"),
        new(37, 861092, -1, "Azshara Crater"),
        new(42, 863984, -1, "Collin's Test"),
        new(43, 791429, -1, "Wailing Caverns"),
        new(44, 865519, -1, "<unused> Monastery"),
        new(47, 790640, -1, "Razorfen Kraul"),
        new(48, 780169, -1, "Blackfathom Deeps"),
        new(70, 791372, -1, "Uldaman"),
        new(90, 782773, -1, "Gnomeregan"),
        new(109, 791166, -1, "Sunken Temple"),
        new(129, 790517, -1, "Razorfen Downs"),
        new(169, 780817, -1, "Emerald Dream"),
        new(189, 788662, -1, "Scarlet Monastery"),
        new(209, 791169, -1, "Zul'Farrak"),
        new(229, 780175, -1, "Blackrock Spire"),
        new(230, 780172, -1, "Blackrock Depths"),
        new(249, 789922, -1, "Onyxia's Lair"),
        new(269, 829736, -1, "Caverns of Time"),
        new(289, 790713, -1, "Scholomance"),
        new(309, 791432, -1, "Zul'Gurub"),
        new(329, 791063, -1, "Stratholme"),
        new(349, 788656, -1, "Maraudon"),
        new(369, 780788, -1, "Deeprun Tram"),
        new(389, 789981, -1, "Ragefire Chasm"),
        new(409, 788659, -1, "Molten Core"),
        new(429, 780814, -1, "Dire Maul"),
        new(449, 775968, -1, "Alliance PVP Barracks"),
        new(450, 782776, -1, "Horde PVP Barracks"),
        new(469, 780178, -1, "Blackwing Lair"),
        new(489, 790291, -1, "Warsong Gulch"),
        new(509, 775637, -1, "Ruins of Ahn'Qiraj"),
        new(529, 790377, -1, "Arathi Basin"),
        new(531, 775840, -1, "Ahn'Qiraj Temple"),
        new(533, 827115, -1, "Naxxramas"),
        new(2720, 5554791, -1, "The Searing Basin"),
        new(2784, 5900942, -1, "Demon Fall Canyon"),
        new(2789, 5922434, -1, "The Tainted Scar"),
        new(2791, 5930564, -1, "Storm Cliffs"),
        new(2804, 6081492, -1, "The Crystal Vale"),
        new(2806, 6099506, -1, "Shadow Hold"),
        new(2807, 6099634, -1, "Burning of Andorhal"),
        new(2817, 6155791, -1, "Starfall Barrow Den"),
        new(2832, 6227405, -1, "Nightmare Grove"),
        new(2853, 6357503, -1, "Deadwind Pass"),
        new(2856, 6372264, -1, "Scarlet Enclave"),
        new(2868, 6402491, 0, "Eastern Plaguelands (Scarlet Raid Phase)"),
        new(2875, 6420120, -1, "Karazhan Crypts"),
        new(2902, 6635982, -1, "The Scarab Dais"),
        new(2921, 6789271, -1, "Naxxramas"),
        new(2959, 6982267, -1, "City of Dalaran"),
        new(2970, 6992746, -1, "The Drowned City"),
        new(2974, 7011642, -1, "Blackmaw Hold"),
        new(2980, 7090844, 0, "Dalaran City"),
        new(2981, 7096265, -1, "Hyjal Summit"),
        new(2991, 7198644, -1, "Zephras Isle"),
        new(2994, 7244526, -1, "Alcaz Prison"),
        new(2995, 7245741, -1, "Hyjal Crater"),
        new(2996, 7251896, -1, "Warsong Gulch (Winter)"),
        new(2997, 7251908, -1, "Darkspear Islands"),
        new(2998, 7252920, -1, "Excavation Site: Wetlands"),
        new(2999, 7255103, -1, "Ruins of Lordaeron"),
        new(3001, 7278158, -1, "The Shaper's Terrace"),
        new(3005, 7338374, -1, "Battle for Gilneas"),
        new(3021, 7456538, -1, "Eastern Kingdoms Preserved"),
        new(3039, 7540069, -1, "Krol'dok Stronghold"),
        new(3052, 7642759, -1, "The Barrow Deeps"),
        new(3065, 7713294, -1, "The Hall of Thanes"),
        new(3104, 7898491, -1, "nothing to see here"),
        new(3109, 7937200, -1, "Manor Mistmantle"),
        new(3217, 0, -1, "Dalaran Skycuter"),
        new(3218, 0, -1, "Mulgore Skycuter"),
    ];

    private static readonly IReadOnlyDictionary<uint, WowNavigationMap> ById = Maps.ToDictionary(map => map.Id);
    public static IReadOnlyList<WowNavigationMap> All => Maps;

    public static WowNavigationMap Get(uint id) => ById.GetValueOrDefault(id) ??
        throw new InvalidOperationException($"地图 {id} 不在当前客户端的寻路目录里。");
}
