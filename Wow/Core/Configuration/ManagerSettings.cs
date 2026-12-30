using Wow.Core.Diagnostics;
using Wow.Core.Localization;

namespace Wow.Core.Configuration;

internal sealed record ManagerSettings(bool CloseToTray = false) : FileLogSettings
{
    public const int DmaTickPeriodMs = 50;
    public const int DefaultReadCacheMs = 150;

    public bool UsePreparedNavigationMap { get; init; }
    public string UiLanguage { get; init; } = UiText.Chinese;
    public int ReadCacheMs { get; init; } = DefaultReadCacheMs;

    internal void ValidateReadCache()
    {
        if (ReadCacheMs <= 0 || ReadCacheMs % DmaTickPeriodMs != 0)
            throw new InvalidDataException(UiText.Get("DMA 读取缓存须为 50 毫秒的正整数倍。"));
    }
}
