namespace Wow.Application.Scheduling;

// Durations are whole minutes in the account's calendar.
public sealed record RestRules
{
    public int DailyMin { get; init; } = 480;
    public int DailyMax { get; init; } = 600;
    public int CountMin { get; init; } = 6;
    public int CountMax { get; init; } = 8;
    public int LongCountMin { get; init; } = 1;
    public int LongCountMax { get; init; } = 1;
    public int LongMin { get; init; } = 180;
    public int LongMax { get; init; } = 270;
    public int OrdinaryCountMin { get; init; } = 5;
    public int OrdinaryCountMax { get; init; } = 7;
    public int OrdinaryMin { get; init; } = 20;
    public int OrdinaryMax { get; init; } = 179;
    public int HuntMin { get; init; } = 35;
    public int HuntMax { get; init; } = 270;
    public int? PreviewSeed { get; init; }
    public DateOnly? PreviewStart { get; init; }

    public void Validate()
    {
        static void Range(int min, int max, int floor, int limit, string field)
        {
            if (min < floor || min > max || max > limit)
                throw new FormatException($"{field}的下限不能超过上限，允许范围为 {floor}～{limit}。");
        }
        Range(DailyMin, DailyMax, 1, 1439, "每日休息分钟");
        Range(CountMin, CountMax, 1, 720, "休息总次数");
        Range(LongCountMin, LongCountMax, 1, 720, "长休息次数");
        Range(OrdinaryCountMin, OrdinaryCountMax, 0, 720, "普通休息次数");
        Range(LongMin, LongMax, 1, 1439, "长休息分钟");
        Range(OrdinaryMin, OrdinaryMax, 1, 1439, "普通休息分钟");
        Range(HuntMin, HuntMax, 1, 1439, "打怪分钟");
        if (LongCountMin + OrdinaryCountMin > CountMax || LongCountMax + OrdinaryCountMax < CountMin)
            throw new FormatException("长休息和普通休息次数之和必须能满足每日总次数。");
        if (!Options(0).Any())
            throw new FormatException("休息时长、次数与打怪间隔无法同时满足，请调整范围。");
    }

    public IEnumerable<(int Long, int Ordinary, int Low, int High)> Options(int carry)
    {
        for (int n = CountMin; n <= CountMax; n++)
        {
            int gaps = n + (carry > 0 ? 1 : 0);
            int available = Math.Min(DailyMax, 1440 - gaps * HuntMin);
            int required = Math.Max(DailyMin, 1440 - gaps * HuntMax);
            if (available < DailyMin) yield break;
            for (int l = Math.Max(LongCountMin, n - OrdinaryCountMax); l <= Math.Min(LongCountMax, n - OrdinaryCountMin); l++)
            {
                int low = Math.Max(required, carry + l * LongMin + (n - l) * OrdinaryMin);
                int high = Math.Min(available, carry + l * LongMax + (n - l) * OrdinaryMax);
                if (low <= high) yield return (l, n - l, low, high);
            }
        }
    }
}
