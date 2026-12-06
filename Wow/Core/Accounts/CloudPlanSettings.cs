using System.Text.Json;
using System.Text.Json.Serialization;
using Wow.Application.Scheduling;
using Wow.Cloud;
using Wow.Core.Configuration;
using Wow.Core.Radar;

namespace Wow.Core.Accounts;

internal sealed record CloudPlanBinding(Guid Id, string Server);

internal sealed record PortablePlanRules(string[] ExcludedMonsters, string[] RevivePriorities, NavigationRadarMap[] RadarMaps);

internal sealed record CloudPlanSettings
{
    public const int SchemaVersion = 1;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions EditJson = new(Json) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    [JsonRequired]
    public AccountAutomationSettings Automation { get; init; } = new();
    public string[] ExcludedMonsters { get; init; } = [];
    public string[] RevivePriorities { get; init; } = [];
    public DailyScheduleSettings? Schedule { get; init; }
    public bool? EnableFileLogging { get; init; }
    public ManagerSettings? ManagerDefaults { get; init; }
    public NavigationRadarMap[] RadarMaps { get; init; } = [];

    public static CloudPlanSettings Read(CloudPlanDocument document, bool forEditing = false)
    {
        if (document.Info.SchemaVersion is < 1 or > SchemaVersion)
            throw new InvalidDataException("此云端方案需要更新版本的 WOWwow。");
        try
        {
            var value = document.Settings.Deserialize<CloudPlanSettings>(forEditing ? EditJson : Json);
            if (value?.Automation is null) throw new JsonException();
            return value.Normalize();
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(forEditing
                ? "此客户端无法完整编辑这套云端配置，请更新后再保存。"
                : "云端方案内容无效。", error);
        }
    }

    public JsonElement ToJson() => JsonSerializer.SerializeToElement(Normalize(), Json);

    public AccountAutomationSettings ToLocalAutomation() => Automation with
    {
        PortableRules = new(ExcludedMonsters, RevivePriorities, RadarMaps)
    };

    private CloudPlanSettings Normalize()
    {
        ManagerDefaults?.Validate();
        var maps = RadarMaps ?? [];
        if (maps.Any(map => map is null || map.Walls is null || map.Doors is null) ||
            maps.Select(map => (map.ClientBuild, map.MapId)).Distinct().Count() != maps.Length)
            throw new InvalidDataException("云端方案的雷达地图无效或重复。");
        var automation = Automation.Normalize();
        return this with
        {
            Automation = automation with { PortableRules = null, Maintenance = automation.Maintenance with { SchemeId = null } },
            ExcludedMonsters = MonsterSelection.NormalizeNames(ExcludedMonsters ?? []),
            RevivePriorities = MonsterSelection.NormalizeNames(RevivePriorities ?? []),
            Schedule = Schedule?.Normalize(),
            RadarMaps = maps.OrderBy(map => map.ClientBuild).ThenBy(map => map.MapId).ToArray()
        };
    }
}
