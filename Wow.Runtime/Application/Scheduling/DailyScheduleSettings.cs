using System.Globalization;

namespace Wow.Application.Scheduling;

/// <summary>A fixed UTC offset, daily active window, and optional daily restart times.</summary>
public sealed class DailyScheduleSettings
{
    public bool OnlineEnabled { get; set; }
    public string OnlineStart { get; set; } = "08:00";
    public string OnlineEnd { get; set; } = "22:00";
    public bool RestartEnabled { get; set; }
    public List<string> RestartTimes { get; set; } = ["22:00"];
    public TimeSpan UtcOffset { get; set; } = DailySchedule.Offset;
    public bool Enabled => OnlineEnabled || RestartEnabled;

    public DailyScheduleSettings Clone() => new()
    {
        OnlineEnabled = OnlineEnabled, OnlineStart = OnlineStart, OnlineEnd = OnlineEnd,
        RestartEnabled = RestartEnabled, RestartTimes = RestartTimes?.ToList() ?? [], UtcOffset = UtcOffset
    };

    public DailyScheduleSettings Normalize()
    {
        var copy = Clone();
        if (UtcOffset < TimeSpan.FromHours(-14) || UtcOffset > TimeSpan.FromHours(14) ||
            UtcOffset.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new FormatException("UTC 偏移量必须介于 −14:00 和 +14:00 之间，精确到分钟。");
        if (OnlineEnabled)
        {
            copy.OnlineStart = Format(Parse(OnlineStart)); copy.OnlineEnd = Format(Parse(OnlineEnd));
            if (copy.OnlineStart == copy.OnlineEnd) throw new FormatException("每日运行窗口的开始和结束时间不能相同。");
        }
        if (RestartEnabled)
        {
            copy.RestartTimes = copy.RestartTimes.Select(Parse).Distinct().Order().Select(Format).ToList();
            if (copy.RestartTimes.Count is 0 or > 24) throw new FormatException("请填写 1 至 24 个每日重启时间。");
        }
        return copy;
    }

    public static TimeOnly Parse(string text) => TimeOnly.TryParseExact(text?.Trim(), "HH:mm", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var time) ? time : throw new FormatException("定时时间必须为 HH:mm（00:00 至 23:59）。");
    public static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);
}
