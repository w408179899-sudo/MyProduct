using System.Text.Json;
using Wow.Core.Accounts;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
    private static void FreeHuntPointPresetPersistence()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var library = new JsonFreeHuntPointStore(paths.FreeHuntPoints);
        var first = new FreeHuntStart(0, new(123.45m, -67.89m, 12.34m) { RecordedAt = DateTimeOffset.UtcNow });
        var second = new FreeHuntStart(1, new(-100, 420, 33));
        var saved = library.Save("  猎人1级  ", first);
        library.Save("猎人6级", second);
        Expect<InvalidOperationException>(() => library.Save("猎人1级", second));
        Require(saved.Name == "猎人1级" && saved.ToStart() == (first with { Point = first.Point with { RecordedAt = null } }));
        var fresh = new JsonFreeHuntPointStore(paths.FreeHuntPoints).Load();
        Require(fresh.Count == 2 && fresh.Single(point => point.Name == "猎人6级").ToStart() == second);
        using var json = JsonDocument.Parse(File.ReadAllText(paths.FreeHuntPoints));
        var fields = json.RootElement.GetProperty("profiles")[0].EnumerateObject().Select(field => field.Name).ToHashSet();
        Require(fields.SetEquals(["name", "mapId", "x", "y", "z"]));
        Require(!File.Exists(paths.AccountSchemes) && !File.Exists(paths.Accounts));
    }
}
