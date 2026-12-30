using System.Text.Json;
using Wow.Core.Configuration;
using Wow.Core.Localization;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Config;

internal sealed class JsonManagerSettingsStore(string path)
{
    private static readonly JsonSerializerOptions LegacyJson = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> LegacySettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "closeToTray", "enableFileLogging", "logRetentionHours", "logDirectoryMiB", "uiLanguage", "readCacheMs", "usePreparedNavigationMap"
    };

    private readonly JsonProfileFile<ManagerSettings> _file = new(path, "ManagerSettings", "全局设置",
        values => values.Length <= 1 && values.All(x => x is not null), migrate: MigrateLegacy);

    public ManagerSettings Load() => Validate(_file.Load().SingleOrDefault());

    internal ManagerSettings ReadPublished() => Validate(_file.ReadPublished().SingleOrDefault());

    private static ManagerSettings[]? MigrateLegacy(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object) return null;
        var names = document.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Any(name => name.Equals("version", StringComparison.OrdinalIgnoreCase)) ||
            !names.Any(LegacySettings.Contains)) return null;
        return [document.Deserialize<ManagerSettings>(LegacyJson)!];
    }

    private static ManagerSettings Validate(ManagerSettings? value)
    {
        var result = value ?? new ManagerSettings();
        result.Validate();
        result.ValidateReadCache();
        var language = UiText.NormalizeLanguage(result.UiLanguage);
        return language == result.UiLanguage ? result : result with { UiLanguage = language };
    }

    public void Save(ManagerSettings settings)
    {
        settings.Validate();
        settings.ValidateReadCache();
        _file.Update(_ => [settings]);
    }
}
