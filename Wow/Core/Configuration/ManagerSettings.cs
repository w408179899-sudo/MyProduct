using Wow.Core.Diagnostics;

namespace Wow.Core.Configuration;

internal sealed record ManagerSettings(bool CloseToTray = false) : FileLogSettings;
