using Wow.Core.Diagnostics;
using Wow.Core.Localization;

namespace Wow.Core.Configuration;

internal sealed record ManagerSettings(bool CloseToTray = false) : FileLogSettings
{
    public string UiLanguage { get; init; } = UiText.Chinese;
}
