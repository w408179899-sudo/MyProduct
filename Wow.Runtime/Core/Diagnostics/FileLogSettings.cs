namespace Wow.Core.Diagnostics;

public record FileLogSettings
{
    public bool EnableFileLogging { get; init; } = true;
    public const int DefaultLogRetentionHours = 24;
    public const int DefaultLogDirectoryMiB = 64;
    public int LogRetentionHours { get; init; } = DefaultLogRetentionHours;
    public int LogDirectoryMiB { get; init; } = DefaultLogDirectoryMiB;

    public void Validate()
    {
        if (LogRetentionHours <= 0 || LogRetentionHours > (int)TimeSpan.MaxValue.TotalHours || LogDirectoryMiB <= 0)
            throw new InvalidDataException("日志保留时间和目录上限必须是有效的正整数。");
    }
}
