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
        for (int i = 0; i < 30000; i++)
        {
            var day = RestDay.Generate(date.AddDays(i), carry, random);
            Require(day.Valid() && day.LongRest.Minutes >= 180 && day.Ordinary.All(s => s.Minutes is >= 6 and < 180));
            Require(day.TargetMinutes == carry + day.Ordinary.Sum(x => x.Minutes) +
                Math.Min(day.LongRest.Minutes, 1440 - day.LongRest.Start));
            Require(day.Ordinary.Length is >= 2 and <= 5);
            counts.Add(day.Ordinary.Length);
            hours.Add(day.LongRest.Start / 60);
            carry = day.CarryOut;
        }
        Require(hours.Count == 24 && counts.SetEquals([2, 3, 4, 5]));
        for (int c = 288; c <= 294; c++)
            Require(RestDay.Generate(date, c, random).Valid());
        var tight = new RestDay(date, 300, 0, new(100, 294), [new(500, 6)]).Upgrade(random);
        Require(tight.Valid() && tight.Ordinary.Length == 2 && tight.TargetMinutes == 300);
        WeeklyRestPlan week;
        do { week = WeeklyRestPlan.Roll(id, offset, date, null, random); } while (week.Days[6].CarryOut == 0);
        var next = WeeklyRestPlan.Roll(id, offset, date.AddDays(7), week, random);
        Require(next.Valid(id) && next.Days[0].CarryMinutes == week.Days[6].CarryOut);

        using var fixture = new Fixture();
        var clock = new DailyScheduleTests.Clock("2026-12-18T23:59:00");
        var store = new WeeklyRestPlanStore(fixture.Root, clock);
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
        Require(upgraded != null && upgraded.Version == 2 && upgraded.Valid(legacyId) &&
            upgraded.Days.All(d => d.Ordinary.Length is >= 2 and <= 5 && d.TargetMinutes == 300 && d.LongRest == new RestSlot(100,180)) &&
            upgraded.Days[1].Ordinary.SequenceEqual(legacyDays[1].Ordinary));
        Require(File.ReadAllText(legacyFile) == File.ReadAllText(legacyFile + ".bak"));
        Require(JsonSerializer.Serialize(await store.LoadAsync(legacyId, offset, default)) == JsonSerializer.Serialize(upgraded));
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
                grid.CurrentCell = grid.Rows[6].Cells[0];
                Require(detail.Text.Contains("2026-12-24") && detail.Text.Contains(en ? "Long rest" : "长休息"));
                clear.PerformClick();
                Require(dialog.DialogResult == DialogResult.Yes);
            });
        }
    }
}
