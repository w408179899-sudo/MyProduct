using System.Globalization;

namespace Wow.Application.Scheduling;

public sealed record DailyWindow(string Start, string End);

/// <summary>A fixed UTC offset, daily active windows, and optional daily restart times.</summary>
public sealed class DailyScheduleSettings
{
    public bool OnlineEnabled { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OnlineRest { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OfflineRest { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RestRules? RestRules { get; set; }
    // Account-local execution data. Rolling the calendar must not reset the runner's persisted pause.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<DailyScheduleDecision> RestTransitions { get; set; } = [];
    public string OnlineStart { get; set; } = "08:00";
    public string OnlineEnd { get; set; } = "22:00";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<DailyWindow>? AdditionalWindows { get; set; }
    public bool RestartEnabled { get; set; }
    public List<string> RestartTimes { get; set; } = ["22:00"];
    public TimeSpan UtcOffset { get; set; } = DailySchedule.Offset;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasWindows => OnlineEnabled || OnlineRest;
    public bool Enabled => HasWindows || RestartEnabled;

    public DailyScheduleSettings Clone() => new()
    {
        OnlineEnabled = OnlineEnabled, OnlineRest = OnlineRest, OfflineRest = OfflineRest, RestRules = RestRules, OnlineStart = OnlineStart, OnlineEnd = OnlineEnd,
        AdditionalWindows = AdditionalWindows?.ToList(), RestTransitions = RestTransitions,
        RestartEnabled = RestartEnabled, RestartTimes = RestartTimes?.ToList() ?? [], UtcOffset = UtcOffset
    };

    public DailyScheduleSettings Normalize()
    {
        var copy = Clone();
        RestRules?.Validate();
        if (UtcOffset < TimeSpan.FromHours(-14) || UtcOffset > TimeSpan.FromHours(14) ||
            UtcOffset.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new FormatException("UTC 偏移量必须介于 −14:00 和 +14:00 之间，精确到分钟。");
        // Older accounts stored both flags for online rest. Prefer the explicit rest choice.
        if (OnlineRest) copy.OnlineEnabled = false;
        else copy.OfflineRest = false;
        if (copy.OnlineEnabled)
        {
            var ranges = new List<(TimeSpan Start, TimeSpan End)>();
            var first = Validate(new(OnlineStart, OnlineEnd));
            copy.OnlineStart = first.Start;
            copy.OnlineEnd = first.End;
            copy.AdditionalWindows = copy.AdditionalWindows?.Select(Validate).ToList();
            ranges.Sort();
            for (int i = 1; i < ranges.Count; i++)
                if (ranges[i].Start < ranges[i - 1].End)
                    throw new FormatException("挂机区间重叠，请调整上线或下线时间。");

            DailyWindow Validate(DailyWindow window)
            {
                if (window is null) throw new FormatException("定时时间必须为 HH:mm（00:00 至 23:59）。");
                var start = Parse(window.Start);
                var end = Parse(window.End);
                if (start == end) throw new FormatException("每日运行窗口的开始和结束时间不能相同。");
                if (start < end) ranges.Add((start.ToTimeSpan(), end.ToTimeSpan()));
                else
                {
                    ranges.Add((start.ToTimeSpan(), TimeSpan.FromDays(1)));
                    if (end != TimeOnly.MinValue) ranges.Add((TimeSpan.Zero, end.ToTimeSpan()));
                }
                return new(Format(start), Format(end));
            }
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
