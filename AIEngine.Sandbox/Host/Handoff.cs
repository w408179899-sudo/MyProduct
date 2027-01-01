using AIEngine.Core;
using System.Collections.Immutable;
using System.Runtime.Loader;
using System.Text.Json;

namespace AIEngine.Sandbox.Host;

public static class Handoff
{
    // The plugin must be a trusted, locally installed build under the app directory.
    public static async Task<object> Run(string root)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "AIEngine.Runtime.dll");
        IAdvisor? advisor = null;
        if (File.Exists(path))
        {
            try
            {
                var type = AssemblyLoadContext.Default.LoadFromAssemblyPath(path).GetType("AIEngine.Runtime.OfflineProbe");
                if (type != null) advisor = Activator.CreateInstance(type) as IAdvisor;
            }
            catch (Exception e) when (e is FileLoadException or BadImageFormatException or TypeLoadException or FileNotFoundException)
            { Console.Error.WriteLine(e.Message); }
        }
        var mechanical = new Grid(5, 2);
        if (advisor == null) return new { mode = "mechanical", route = mechanical.TeacherRoute };
        // A controlled one-step trial followed by explicit withdrawal of authority.
        using var store = new ControlStore(root);
        var id = Guid.NewGuid().ToString("N");
        var profile = store.ProfileForLaunch("sandbox", id, id);
        var b = new Binding("sandbox", id, id, "ep", "route", "grid", profile.Id.ToString("N"), "probe", 1);
        var initial = store.Bind(b, Level.Shadow);
        var level = store.Change(b, new(Level.Trial, Level.Trial, Level.Trial, Level.Trial), 1,
            new Permit(id, b, initial.Level, Level.Trial, 50));
        b = b with { Epoch = level.Epoch };
        var legal = mechanical.Legal(mechanical.Width).ToArray();
        var r = new Request("d1", b, new("s1", 0, 1000, "sim", JsonSerializer.Serialize(new { strategy = "U" }), true),
            legal.Select(x => new Candidate(x.Action.ToString(), "move", "{}", ["motion"], false)).ToImmutableArray(), 50);
        var advice = await advisor.DecideAsync(r, CancellationToken.None);
        bool accepted = store.TryClaim(r, advice, id, () => 2);
        if (!accepted) return new { mode = "mechanical", route = mechanical.TeacherRoute };
        var action = legal.Single(x => x.Action.ToString() == advice.Id);
        int pos = action.Next;
        store.Record(b, id, id + "-submitted", "Submitted", "{}");
        store.Record(b, id, id + "-confirmed", "Confirmed", "{}");
        var disabled = store.Change(b, new(Level.Off, Level.Trial, Level.Trial, Level.Trial), 3);
        var late = store.TryClaim(r with { Id = "late" }, advice with { RequestId = "late" }, id + "-late", () => 4);
        string route = action.Action.ToString();
        while (pos != mechanical.Goal && route.Length < 12)
        {
            var next = mechanical.Recover(pos);
            pos = mechanical.Legal(pos).Single(x => x.Action == next).Next; route += next;
        }
        if (late || pos != mechanical.Goal || disabled.Level != Level.Off) throw new InvalidOperationException("Handoff failed");
        return new { mode = "sandbox-trial", route, late, final = disabled.Level.ToString() };
    }
}
