namespace Wow.Infrastructure.Processes;

public sealed class WindowsProcessResolverOptions
{
    public string ProcessNameEnvironmentVariable { get; set; } = "WOWWOW_TARGET_PROCESS";

    public string DefaultProcessName { get; set; } = "WOWwow.Hardware";
}
