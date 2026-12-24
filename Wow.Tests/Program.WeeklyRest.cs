using System.Text.Json;
using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
    private static async Task WeeklyRestStorageAsync()
    {
        var random = new Random(4451);
        var date = new DateOnly(2026, 12, 18);
        var id = Guid.NewGuid();
        var offset = DailySchedule.Offset;
        var hours = new HashSet<int>();
        var counts = new HashSet<int>();
        var carry = 0;
        int previousEnd = -1440;
        for (int i = 0; i < 30000; i++)
        {
            var day = RestDay.Generate(date.AddDays(i), carry, random, previousHunt: i == 0 ? 0 : Math.Max(0, i * 1440 - previousEnd));
            Require(day.Valid() && day.LongRest.Minutes is >= 180 and <= 270 && day.Ordinary.All(s => s.Minutes is >= 20 and < 180));
            Require(day.TargetMinutes == carry + day.Ordinary.Sum(x => x.Minutes) +
                Math.Min(day.LongRest.Minutes, 1440 - day.LongRest.Start));
            Require(day.TargetMinutes is >= 480 and <= 600 && day.Ordinary.Length is >= 5 and <= 7);
            foreach (var slot in day.Ordinary.Append(day.LongRest).OrderBy(s => s.Start))
            {
                Require(previousEnd < 0 || i * 1440 + slot.Start - previousEnd is >= 35 and <= 270);
                previousEnd = i * 1440 + slot.End;
            }
            counts.Add(day.RestCount);
            hours.Add(day.LongRest.Start / 60);
            carry = day.CarryOut;
        }
        Require(hours.Count == 24 && counts.SetEquals([6, 7, 8]));
        for (int c = 0; c <= 294; c++)
            Require(RestDay.Generate(date, c, random).Valid());
        WeeklyRestPlan week;
        do { week = WeeklyRestPlan.Roll(id, offset, date, null, random); } while (week.Days[6].CarryOut == 0);
        var next = WeeklyRestPlan.Roll(id, offset, date.AddDays(7), week, random);
        Require(next.Valid(id) && next.Days[0].CarryMinutes == week.Days[6].CarryOut);

        using var fixture = new Fixture();
        var clock = new DailyScheduleTests.Clock("2026-12-18T23:59:00");
        var store = new WeeklyRestPlanStore(fixture.Root, clock);
        var customId = Guid.NewGuid();
        var rules = new RestRules
        {
            CountMin = 5, CountMax = 5, LongCountMin = 2, LongCountMax = 2,
            OrdinaryCountMin = 3, OrdinaryCountMax = 3, OrdinaryMin = 30, OrdinaryMax = 40,
            LongMin = 140, LongMax = 195, HuntMin = 60, DailyMin = 420, DailyMax = 450, PreviewSeed = 733,
            PreviewStart = date
        };
        var preview = WeeklyRestPlanStore.BuildPlan(customId, offset, date, null, rules);
        Require(preview.Valid(customId) && preview.Days.All(d => d.RestCount == 5 && d.LongRests.Count() == 2 &&
            d.LongRests.All(s => s.Minutes is >= 140 and <= 195) && d.Ordinary.All(s => s.Minutes is >= 30 and <= 40) &&
            d.TargetMinutes is >= 420 and <= 450));
        var schedule = new DailyScheduleSettings { OnlineRest = true, RestRules = rules };
        var tomorrow = WeeklyRestPlanStore.BuildPlan(customId, offset, date.AddDays(1), null, rules);
        Require(JsonSerializer.Serialize(tomorrow.Days.Take(6)) == JsonSerializer.Serialize(preview.Days.Skip(1)));
        await store.LoadAsync(customId, offset, default);
        await store.ResetAsync(customId, offset, default);
        Require((await store.ResolveAsync(customId, schedule, default)).RestTransitions.SequenceEqual(preview.Transitions()));
        Require(await store.LoadPendingAsync(customId, offset, default, rules) == null);
        await store.EnsureAsync([new AccountProfile(customId, "custom", "", null) { Schedule = schedule }],
            NoOpAppLogger.Instance, default, workerStarted: true);
        var reloaded = await new WeeklyRestPlanStore(fixture.Root, clock).LoadAsync(customId, offset, default, rules);
        Require(JsonSerializer.Serialize(preview) == JsonSerializer.Serialize(reloaded));
        var fixedRule = new RestRules { DailyMin = 240, DailyMax = 240, LongMin = 240, LongMax = 240,
            CountMin = 1, CountMax = 1, OrdinaryCountMin = 0, OrdinaryCountMax = 0, HuntMin = 1200, HuntMax = 1200 };
        schedule.RestRules = fixedRule;
        var fixedEdges = (await store.ResolveAsync(customId, schedule, default)).RestTransitions;
        Require(fixedEdges.Count == 14 && fixedEdges[1].Occurrence - fixedEdges[0].Occurrence == TimeSpan.FromHours(4));
        foreach (var invalid in new[] { rules with { LongMax = 60 }, rules with { HuntMin = 250 },
            rules with { HuntMax = 59 }, rules with { HuntMax = 197 },
            rules with { CountMin = 6, CountMax = 8 }, rules with { DailyMin = 700, DailyMax = 720 } })
        {
            try { invalid.Validate(); throw new Exception("Accepted an impossible plan"); }
            catch (FormatException) { }
        }
        async Task<WeeklyRestPlan> Read() => (await store.LoadAsync(id, offset, default))!;
        var legacyId = Guid.NewGuid();
        var legacyDays = Enumerable.Range(0, 7).Select(i => new RestDay(date.AddDays(i), 300, 0, new(100, 180),
            i == 0 ? [new(500, 120)] : i == 1 ? [new(500, 60), new(600, 60)] :
                Enumerable.Range(0, 10).Select(k => new RestSlot(500 + k * 20, 12)).ToArray())).ToArray();
        var legacy = new WeeklyRestPlan(1, legacyId, offset, legacyDays);
        string folder = Directory.CreateDirectory(Path.Combine(fixture.Root, legacyId.ToString("N"))).FullName;
        string legacyFile = Path.Combine(folder, "weekly-rest.json");
        await File.WriteAllTextAsync(legacyFile, JsonSerializer.Serialize(legacy));
        var upgraded = await store.LoadAsync(legacyId, offset, default);
        Require(upgraded != null && upgraded.Version == 5 && upgraded.Valid(legacyId) &&
            upgraded.Days.All(d => d.Valid()));
        var v2 = new WeeklyRestPlan(2, legacyId, offset, Enumerable.Range(0, 7).Select(i =>
            new RestDay(date.AddDays(i), 480, i == 0 ? 120 : 0, new(150, 180),
                i == 0 ? [new(500, 120), new(700, 60)] : [new(500, 120), new(700, 90), new(900, 90)])).ToArray());
        Require(v2.Valid(legacyId));
        await File.WriteAllTextAsync(legacyFile, JsonSerializer.Serialize(v2));
        upgraded = await store.LoadAsync(legacyId, offset, default);
        Require(upgraded is { Version: 5 } && upgraded.Valid(legacyId) && upgraded.Days[0].CarryMinutes == 120);
        Require(File.ReadAllText(legacyFile) == File.ReadAllText(legacyFile + ".bak"));
        Require(JsonSerializer.Serialize(await store.LoadAsync(legacyId, offset, default)) == JsonSerializer.Serialize(upgraded));
        // Each day fits on its own, but 170 evening minutes plus 150 morning minutes exceeds 270.
        var v4 = new WeeklyRestPlan(4, legacyId, offset, Enumerable.Range(0, 7).Select(i =>
            new RestDay(date.AddDays(i), 480, 0, new(1090,180),
                [new(150,60), new(340,60), new(530,60), new(720,60), new(910,60)])).ToArray());
        Require(v4.Valid(legacyId) && v4.Days.All(d => d.Valid()) && !(v4 with { Version = 5 }).Valid(legacyId));
        await File.WriteAllTextAsync(legacyFile, JsonSerializer.Serialize(v4));
        upgraded = await store.LoadAsync(legacyId, offset, default);
        Require(upgraded is { Version: 5 } && upgraded.Valid(legacyId) && upgraded.Days[0].CarryMinutes == 0);
        var copies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Read()));
        var original = copies.First();
        Require(original.Valid(id) && original.Days[0].Date == date &&
            copies.All(p => JsonSerializer.Serialize(p) == JsonSerializer.Serialize(original)));
        var other = Guid.NewGuid();
        var otherPlan = await store.LoadAsync(other, TimeSpan.FromHours(9), default);
        Require(otherPlan != null && otherPlan.Valid(other) && otherPlan.Days[0].Date == date.AddDays(1));
        string path = Path.Combine(fixture.Root, id.ToString("N"), "weekly-rest.json");
        var stamp = File.GetLastWriteTimeUtc(path);
        store = new WeeklyRestPlanStore(fixture.Root, clock);
        Require(JsonSerializer.Serialize(await Read()) == JsonSerializer.Serialize(original) && File.GetLastWriteTimeUtc(path) == stamp);
        await File.WriteAllTextAsync(path, "{");
        Require(JsonSerializer.Serialize(await Read()) == JsonSerializer.Serialize(original));
        clock.Set("2026-12-21T00:01:00");
        var rolled = await Read();
        Require(rolled.Valid(id) && JsonSerializer.Serialize(original.Days.Skip(3)) == JsonSerializer.Serialize(rolled.Days.Take(4)));
        clock.Set("2027-01-19T01:00:00");
        var expired = await Read();
        Require(expired.Valid(id) && expired.Days[0].Date == new DateOnly(2027,1,19) &&
            expired.Days[6].Date == new DateOnly(2027,1,25) && expired.Days[0].CarryMinutes == 0);
        var profile = new AccountProfile(id, "reset", "", null);
        var untouched = File.ReadAllText(legacyFile);
        await store.ResetAsync(id, offset, default);
        Require(File.Exists(path) && File.Exists(path + ".bak") && File.Exists(path + ".reset"));
        Require(JsonSerializer.Serialize(await Read()) == JsonSerializer.Serialize(expired));
        var pending = await store.LoadPendingAsync(id, offset, default);
        Require(pending != null && JsonSerializer.Serialize(pending) != JsonSerializer.Serialize(expired));
        var firstReset = JsonSerializer.Serialize(pending);
        await store.ResetAsync(id, offset, default);
        store = new WeeklyRestPlanStore(fixture.Root, clock);
        pending = await store.LoadPendingAsync(id, offset, default);
        Require(pending != null && JsonSerializer.Serialize(pending) != firstReset);
        Require(JsonSerializer.Serialize(await Read()) == JsonSerializer.Serialize(expired));
        clock.Set("2027-01-20T01:00:00");
        await store.EnsureAsync([profile], NoOpAppLogger.Instance, default);
        Require(JsonSerializer.Serialize((await Read()).Days[0]) == JsonSerializer.Serialize(expired.Days[1]));
        await store.EnsureAsync([profile], NoOpAppLogger.Instance, default, workerStarted: true);
        Require(File.Exists(path) && File.Exists(path + ".bak") && !File.Exists(path + ".reset"));
        var regenerated = await Read();
        Require(regenerated.Valid(id) && regenerated.Days[0].Date == new DateOnly(2027,1,20) &&
            JsonSerializer.Serialize(regenerated.Days[0]) == JsonSerializer.Serialize(pending!.Days[1]));
        await store.EnsureAsync([profile], NoOpAppLogger.Instance, default, workerStarted: true);
        Require(JsonSerializer.Serialize(await Read()) == JsonSerializer.Serialize(regenerated) &&
            File.ReadAllText(legacyFile) == untouched);
        await File.WriteAllTextAsync(path, "{}");
        await File.WriteAllTextAsync(path + ".bak", "null");
        try { await Read(); throw new Exception("Replaced unreadable plan"); }
        catch (InvalidDataException) { Require(File.ReadAllText(path) == "{}"); }
    }

    private static void WeeklyRestPreview()
    {
        var plan = WeeklyRestPlan.Roll(Guid.NewGuid(), DailySchedule.Offset, new DateOnly(2026,12,18), null, new Random(55));
        foreach (var en in new[] { false, true })
        {
            using var form = new WeeklyRestPlanForm("Test", plan, en);
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                var grid = Find<DataGridView>(dialog, "weeklyRestDays");
                var clear = Find<Button>(dialog, "clearWeeklyRestPlan");
                Require(clear.Visible && clear.Right <= clear.Parent!.ClientSize.Width);
                var detail = Find<TextBox>(dialog, "weeklyRestDetail");
                Require(grid.ReadOnly && grid.RowCount == 7 && detail.ReadOnly && detail.Top >= grid.Bottom);
                Require((int)grid.Rows[6].Cells["count"].Value! == plan.Days[6].Ordinary.Length + 1);
                grid.CurrentCell = grid.Rows[6].Cells[0];
                Require(detail.Text.Contains("2026-12-24") && detail.Text.Contains(en ? "Long rest" : "长休息"));
                clear.PerformClick();
                Require(dialog.DialogResult == DialogResult.Yes);
            });
        }
    }
}
