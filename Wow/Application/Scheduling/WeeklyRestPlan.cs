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

    private const int MinCount = 2, MaxCount = 5, MinShort = 6;
    private const int Reserved = MinCount * MinShort;

    internal static RestDay Generate(DateOnly date, int carry, Random random)
    {
        const int minLong = 180;
        const int maxCarry = 480 - minLong - Reserved;
        // A legacy plan may carry in up to 294 minutes. Start late enough to spill into tomorrow.
        int earliest = carry > maxCarry ? 1440 - (480 - carry - Reserved) : carry > 0 ? carry + 1 : 0;
        int start = random.Next(earliest, 1440);
        int target = random.Next(Math.Max(300, carry + Math.Min(minLong, 1440 - start) + Reserved), 481);
        int budget = target - carry - Reserved;
        int duration = random.Next(minLong, Math.Min(Math.Max(minLong, budget), 1440 - start + maxCarry) + 1);
        // Avoid joining two long rests at midnight.
        if (start + duration == 1440) start--;
        return Allocate(date, target, carry, new RestSlot(start, duration), random);
    }

    internal RestDay Upgrade(Random random)
    {
        if (Ordinary.Length is >= MinCount and <= MaxCount) return this;
        int deficit = Math.Max(0, Reserved - Ordinary.Sum(s => s.Minutes));
        var primary = LongRest;
        int target = TargetMinutes;
        if (deficit > 0)
        {
            if (primary.Minutes - deficit >= 180 && CarryOut == 0)
                primary = primary with { Minutes = primary.Minutes - deficit };
            else if (target + deficit <= 480)
                target += deficit;
            else
                return Generate(Date, CarryMinutes, random);
        }
        return Allocate(Date, target, CarryMinutes, primary, random);
    }

    private static RestDay Allocate(DateOnly date, int target, int carry, RestSlot primary, Random random)
    {
        int start = primary.Start;
        int remaining = target - carry - Math.Min(primary.Minutes, 1440 - start);
        int count = random.Next(Math.Max(MinCount, (remaining + 178) / 179), Math.Min(MaxCount, remaining / MinShort) + 1);
        var lengths = new int[count];
        for (int i = 0; i < count; i++)
        {
            int left = count - i - 1;
            int low = Math.Max(MinShort, remaining - left * 179);
            int high = Math.Min(179, remaining - left * MinShort);
            lengths[i] = random.Next(low, high + 1);
            remaining -= lengths[i];
        }

        // Place larger slots first, preserving a gap so adjacent rests cannot merge.
        var gaps = new List<(int From, int Until)> { (carry + 1, start - 1), (primary.End + 1, 1439) };
        var slots = new List<RestSlot>();
        foreach (var length in lengths.OrderDescending())
        {
            var available = gaps.Where(g => g.Until - g.From >= length).ToArray();
            var gap = available[random.Next(available.Length)];
            gaps.Remove(gap);
            int at = random.Next(gap.From, gap.Until - length + 1);
            slots.Add(new(at, length));
            gaps.Add((gap.From, at - 1));
            gaps.Add((at + length + 1, gap.Until));
        }
        return new(date, target, carry, primary, slots.OrderBy(x => x.Start).ToArray());
    }

    internal bool Valid(bool legacy = false)
    {
        if (TargetMinutes is < 300 or > 480 || CarryMinutes is < 0 or > 294 ||
            LongRest is not { Minutes: >= 180 and <= 480, Start: >= 0 and < 1440 } ||
            LongRest.End == 1440 || CarryOut > 294 || Ordinary is not { Length: > 0 and <= 10 } ||
            (!legacy && Ordinary.Length is < MinCount or > MaxCount) ||
            Ordinary.Any(x => x is not { Minutes: >= 6 and < 180, Start: >= 0 and < 1440 } || x.End >= 1440))
            return false;
        int end = CarryMinutes > 0 ? CarryMinutes : -1;
        foreach (var slot in Ordinary.Append(LongRest).OrderBy(x => x.Start))
        {
            if (slot.Start <= end) return false;
            end = slot.End;
        }
        return CarryMinutes + LongRest.Minutes - CarryOut + Ordinary.Sum(x => x.Minutes) == TargetMinutes;
    }
}

internal sealed record WeeklyRestPlan(int Version, Guid AccountId, TimeSpan UtcOffset, RestDay[] Days)
{
    internal DailyScheduleDecision[] Transitions()
    {
        var edges = new List<DailyScheduleDecision>();
        foreach (var day in Days)
        {
            var midnight = new DateTimeOffset(day.Date.ToDateTime(TimeOnly.MinValue), UtcOffset);
            // Later dates already have both boundaries from the previous day's long rest.
            if (day == Days[0] && day.CarryMinutes > 0)
                Add(new RestSlot(0, day.CarryMinutes));
            foreach (var slot in day.Ordinary.Append(day.LongRest).OrderBy(s => s.Start))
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
        if (Version is not (1 or 2) || AccountId != id || Days is not { Length: 7 } ||
            UtcOffset < TimeSpan.FromHours(-14) || UtcOffset > TimeSpan.FromHours(14) || UtcOffset.Ticks % TimeSpan.TicksPerMinute != 0)
            return false;
        for (int i = 0; i < Days.Length; i++)
        {
            var day = Days[i];
            if (day == null || !day.Valid(legacy: Version == 1) || i > 0 &&
                (day.Date.DayNumber != Days[i-1].Date.DayNumber + 1 || day.CarryMinutes != Days[i-1].CarryOut))
                return false;
        }
        return true;
    }

    internal static WeeklyRestPlan Roll(Guid id, TimeSpan offset, DateOnly today, WeeklyRestPlan? old, Random random)
    {
        if (old?.Version == 2 && old.UtcOffset == offset && old.Days[0].Date == today) return old;
        var days = new List<RestDay>();
        // A changed account time zone starts a fresh calendar.
        if (old?.UtcOffset != offset || old.Days[0].Date > today) old = null;
        int carry = old?.Days.LastOrDefault(d => d.Date.DayNumber == today.DayNumber - 1)?.CarryOut ?? 0;
        for (int i = 0; i < 7; i++)
        {
            var date = today.AddDays(i);
            var saved = old?.Days.FirstOrDefault(d => d.Date == date);
            var day = saved != null && saved.CarryMinutes == carry
                ? saved.Upgrade(random) : RestDay.Generate(date, carry, random);
            days.Add(day);
            carry = day.CarryOut;
        }
        return new(2, id, offset, days.ToArray());
    }
}
