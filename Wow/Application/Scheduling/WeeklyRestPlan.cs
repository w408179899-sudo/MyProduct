using System.Text.Json.Serialization;

namespace Wow.Application.Scheduling;

// All start times are minutes from midnight in the account's time zone.
// A long rest belongs to its start date. Only its elapsed portion counts toward each day.
internal sealed record RestSlot(int Start, int Minutes)
{
    [JsonIgnore] internal int End => Start + Minutes;
}

internal sealed record RestDay(DateOnly Date, int TargetMinutes, int CarryMinutes, RestSlot LongRest,
    RestSlot[] Ordinary)
{
    [JsonIgnore] internal int CarryOut => Math.Max(0, LongRest.End - 1440);

    public RestSlot[] ExtraLong { get; init; } = [];
    [JsonIgnore] internal IEnumerable<RestSlot> LongRests => ExtraLong.Append(LongRest).OrderBy(s => s.Start);
    [JsonIgnore] internal IEnumerable<RestSlot> Slots => Ordinary.Concat(LongRests).OrderBy(s => s.Start);
    [JsonIgnore] internal int RestCount => Ordinary.Length + ExtraLong.Length + 1;

    [JsonIgnore] internal int EveningHunt => Math.Max(0, 1440 - Slots.Last().End);

    internal static RestDay Generate(DateOnly date, int carry, Random random, RestRules? settings = null,
        int previousHunt = 0)
    {
        var r = settings ?? new RestRules();
        var options = r.Options(carry).ToArray();
        var (longs, ordinary, low, high) = options[random.Next(options.Length)];
        int target = random.Next(low, high + 1);
        int n = longs + ordinary;
        int remaining = target - carry;
        int gap = r.HuntMin;
        int min = longs * r.LongMin + ordinary * r.OrdinaryMin;
        int max = longs * r.LongMax + ordinary * r.OrdinaryMax;
        // Only the primary long rest can cross midnight. Reserve a feasible next day.
        int spillLimit = Math.Min(Math.Min(r.LongMax - 1, max - remaining),
            Math.Min(r.DailyMax, 1440 - (n + 1) * gap) - min);
        // A crossing rest removes the final hunt. The first hunt may continue from yesterday.
        int headLimit = carry > 0 ? 0 : r.HuntMax - previousHunt;
        int hunt = 1440 - target;
        int gaps = n + (carry > 0 ? 1 : 0);
        if (hunt > (gaps - 1) * r.HuntMax + headLimit) spillLimit = 0;
        int spill = spillLimit > 0 && random.Next(4) == 0 ? random.Next(1, spillLimit + 1) : 0;
        remaining += spill;
        var lengths = new int[n];
        for (int i = 0; i < n; i++)
        {
            int lower = i < longs ? r.LongMin : r.OrdinaryMin;
            int upper = i < longs ? r.LongMax : r.OrdinaryMax;
            min -= lower;
            max -= upper;
            if (i == 0) lower = Math.Max(lower, spill + 1);
            lengths[i] = random.Next(Math.Max(lower, remaining - max), Math.Min(upper, remaining - min) + 1);
            remaining -= lengths[i];
        }

        if (spill > 0) gaps--;
        int head = random.Next(Math.Max(0, hunt - gaps * r.HuntMax), Math.Min(headLimit, hunt - gaps * gap) + 1);
        hunt -= head;
        var intervals = new int[gaps];
        for (int i = 0; i < gaps; i++)
        {
            int left = gaps - i - 1;
            intervals[i] = random.Next(Math.Max(gap, hunt - left * r.HuntMax),
                Math.Min(r.HuntMax, hunt - left * gap) + 1);
            hunt -= intervals[i];
        }
        random.Shuffle(intervals);

        var order = Enumerable.Range(0, n).ToArray();
        if (spill > 0) (order[0], order[^1]) = (order[^1], order[0]);
        random.Shuffle(order.AsSpan(0, spill > 0 ? n - 1 : n));
        var slots = new RestSlot[n];
        int at = carry + head;
        for (int i = 0; i < n; i++)
        {
            if (carry > 0 || i > 0) at += intervals[--gaps];
            int index = order[i];
            slots[index] = new(at, lengths[index]);
            at += lengths[index];
        }
        return new(date, target, carry, slots[0], slots[longs..].OrderBy(s => s.Start).ToArray())
            { ExtraLong = slots[1..longs] };
    }

    internal bool Valid(int version = WeeklyRestPlan.CurrentVersion, RestRules? settings = null)
    {
        if (ExtraLong == null || LongRest == null || Ordinary == null) return false;
        if (version < 4) return ExtraLong.Length == 0 && ValidLegacy(version);
        var r = settings ?? new RestRules();
        if (TargetMinutes < r.DailyMin || TargetMinutes > r.DailyMax || CarryMinutes is < 0 or >= 1440 ||
            RestCount < r.CountMin || RestCount > r.CountMax ||
            ExtraLong.Length + 1 < r.LongCountMin || ExtraLong.Length + 1 > r.LongCountMax ||
            Ordinary.Length < r.OrdinaryCountMin || Ordinary.Length > r.OrdinaryCountMax ||
            ExtraLong.Append(LongRest).Any(s => !Within(s, r.LongMin, r.LongMax)) ||
            Ordinary.Any(s => !Within(s, r.OrdinaryMin, r.OrdinaryMax)) ||
            CarryOut > 0 && !r.Options(CarryOut).Any()) return false;
        int end = CarryMinutes;
        foreach (var slot in Slots)
        {
            if (end > 0 && slot.Start - end < r.HuntMin || version >= 5 && slot.Start - end > r.HuntMax ||
                slot.End > 1440 - r.HuntMin &&
                (slot != LongRest || slot.End <= 1440)) return false;
            end = slot.End;
        }
        if (version >= 5 && 1440 - end > r.HuntMax) return false;
        return CarryMinutes + Slots.Sum(s => s.Minutes) - CarryOut == TargetMinutes;

        static bool Within(RestSlot s, int min, int max) =>
            s is { Start: >= 0 and < 1440 } && s.Minutes >= min && s.Minutes <= max;
    }

    private bool ValidLegacy(int version)
    {
        const int MinDaily = 480, MaxDaily = 600, MinLong = 180, MaxCarry = 280;
        const int MinCount = 5, MaxCount = 7, MinShort = 20, MinHunt = 35;
        bool legacy = version < 3;
        if ((legacy ? TargetMinutes is < 300 or > 480 : TargetMinutes is < MinDaily or > MaxDaily) ||
            CarryMinutes is < 0 or > 294 ||
            LongRest is not { Minutes: >= MinLong and <= MaxDaily, Start: >= 0 and < 1440 } ||
            (legacy && LongRest.Minutes > 480) || LongRest.End == 1440 || CarryOut > (legacy ? 294 : MaxCarry) ||
            Ordinary == null || !(version switch
            {
                1 => Ordinary.Length is >= 1 and <= 10,
                2 => Ordinary.Length is >= 2 and <= 5,
                _ => Ordinary.Length is >= MinCount and <= MaxCount
            }) ||
            Ordinary.Any(x => x is not { Minutes: < MinLong, Start: >= 0 and < 1440 } ||
                x.Minutes < (legacy ? 6 : MinShort) || x.End >= 1440))
            return false;
        int gap = legacy ? 1 : MinHunt;
        int end = CarryMinutes > 0 ? CarryMinutes : -gap;
        foreach (var slot in Ordinary.Append(LongRest).OrderBy(x => x.Start))
        {
            if (slot.Start < end + gap || slot.End <= 1440 && slot.End > 1440 - gap) return false;
            end = slot.End;
        }
        return CarryMinutes + LongRest.Minutes - CarryOut + Ordinary.Sum(x => x.Minutes) == TargetMinutes;
    }
}

internal sealed record WeeklyRestPlan(int Version, Guid AccountId, TimeSpan UtcOffset, RestDay[] Days)
{
    internal const int CurrentVersion = 5;
    public RestRules? Rules { get; init; }

    internal DailyScheduleDecision[] Transitions()
    {
        var edges = new List<DailyScheduleDecision>();
        foreach (var day in Days)
        {
            var midnight = new DateTimeOffset(day.Date.ToDateTime(TimeOnly.MinValue), UtcOffset);
            // Later dates already have both boundaries from the previous day's long rest.
            if (day == Days[0] && day.CarryMinutes > 0)
                Add(new RestSlot(0, day.CarryMinutes));
            foreach (var slot in day.Slots)
                Add(slot);

            void Add(RestSlot slot)
            {
                edges.Add(new(DailyScheduleAction.Rest, midnight.AddMinutes(slot.Start)));
                edges.Add(new(DailyScheduleAction.Start, midnight.AddMinutes(slot.End)));
            }
        }
        return edges.ToArray();
    }

    internal bool Valid(Guid id)
    {
        var rules = Rules ?? new RestRules();
        if (Version == 4) rules = rules with { HuntMax = 1439 };
        try { rules.Validate(); } catch (FormatException) { return false; }
        if (Version is < 1 or > CurrentVersion || AccountId != id || Days is not { Length: 7 } ||
            UtcOffset < TimeSpan.FromHours(-14) || UtcOffset > TimeSpan.FromHours(14) || UtcOffset.Ticks % TimeSpan.TicksPerMinute != 0)
            return false;
        for (int i = 0; i < Days.Length; i++)
        {
            var day = Days[i];
            if (day == null || !day.Valid(Version, rules) || i > 0 &&
                (day.Date.DayNumber != Days[i-1].Date.DayNumber + 1 || day.CarryMinutes != Days[i-1].CarryOut ||
                 Version >= 5 && day.CarryMinutes == 0 && Days[i-1].EveningHunt + day.Slots.First().Start > rules.HuntMax))
                return false;
        }
        return true;
    }

    internal static WeeklyRestPlan Roll(Guid id, TimeSpan offset, DateOnly today, WeeklyRestPlan? old, Random random, RestRules? settings = null)
    {
        var rules = settings ?? new RestRules();
        rules.Validate();
        if (old?.Version == CurrentVersion && old.Rules != rules) old = null;
        if (old?.Version == CurrentVersion && old.UtcOffset == offset && old.Days[0].Date == today) return old;
        var days = new List<RestDay>();
        // A changed account time zone starts a fresh calendar.
        if (old?.UtcOffset != offset || old.Days[0].Date > today) old = null;
        int carry = old?.Days.FirstOrDefault(d => d.Date == today)?.CarryMinutes ??
            old?.Days.LastOrDefault(d => d.Date.DayNumber == today.DayNumber - 1)?.CarryOut ?? 0;
        if (!rules.Options(carry).Any()) carry = 0;
        int previousHunt = old?.Days.LastOrDefault(d => d.Date.DayNumber == today.DayNumber - 1)?.EveningHunt ?? 0;
        previousHunt = Math.Min(previousHunt, rules.HuntMax);
        for (int i = 0; i < 7; i++)
        {
            var date = today.AddDays(i);
            var saved = old?.Version == CurrentVersion ? old.Days.FirstOrDefault(d => d.Date == date) : null;
            var day = saved != null && saved.CarryMinutes == carry
                ? saved : RestDay.Generate(date, carry, random, rules, previousHunt);
            days.Add(day);
            previousHunt = day.EveningHunt;
            carry = day.CarryOut;
        }
        return new(CurrentVersion, id, offset, days.ToArray()) { Rules = rules };
    }
}
