using AIEngine.Host;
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

        using var store = new ControlStore(root);
        var id = Guid.NewGuid().ToString("N");
        var profile = store.ProfileForLaunch("sandbox", id, id);
        var binding = new Binding("sandbox", id, id, "ep", "route", "grid", profile.Id.ToString("N"), advisor == null ? "mechanical" : "probe", 1);
        var host = new GridPort();
        using var coordinator = new Coordinator(store, host, binding, () => 2, TimeSpan.FromSeconds(1), advisor);
        if (advisor != null)
        {
            // The fixture authorizes exactly one trial in the isolated simulator.
            var ticket = new Permit(id, coordinator.State.Binding, Level.Shadow, Level.Trial, 10000);
            if (!store.Register(ticket, new(1, 1, "grid-teacher", "unplug after first turn", "sandbox-handoff"), 1))
                throw new InvalidOperationException("Missing trial approval");
            coordinator.Configure(new(Level.Trial, Level.Trial, Level.Trial, Level.Trial), ticket);
        }
        bool late = false, adopted = false;
        while (!host.Done && host.Route.Length < 12)
        {
            var scope = coordinator.State.Binding;
            var action = await coordinator.TickAsync(host);
            if (action is not { Status: "Submitted" } || !store.Record(scope, action.ActionId, action.ActionId + "-confirmed", "Confirmed", "{}"))
                throw new InvalidOperationException("Missing simulated confirmation");
            if (host.Route.Length == 1 && advisor != null)
            {
                adopted = action.Source == Choice.Ai;
                coordinator.Unplug();
                var stale = host.Last! with { Id = "late" };
                late = store.TryClaim(stale, new(stale.Id, scope, stale.State.Id, action.Selected, Reject.None, null, null), id + "-late", () => 3);
            }
        }
        if (late || !host.Done || coordinator.State.Level != Level.Off) throw new InvalidOperationException("Handoff failed");
        return new { mode = adopted ? "sandbox-trial" : "mechanical", route = host.Route, rebuilds = host.Rebuilds, late, final = coordinator.State.Level.ToString() };
    }

    sealed class GridPort : IPublishedHost, ITeacher, IMechanicalRecovery
    {
        readonly Grid grid = new(5, 2);
        int pos = 5;
        public string Route { get; private set; } = "";
        public bool Done => pos == grid.Goal;
        public Request? Last { get; private set; }
        public Frame CapturePublished(Binding live)
        {
            // The artificial probe reads the requested strategy from the fixture, never the teacher choice.
            var state = new Snapshot("s" + Route.Length, 0, 1000, "sim", JsonSerializer.Serialize(new { pos, strategy = "U" }), true);
            Last = new Request("d" + Route.Length, live, state, grid.Legal(pos).Select(a => new Candidate(a.Action.ToString(), "move", "{}", ["motion"], true)).ToImmutableArray(), 10000);
            return new(FrameSource.Published, Last);
        }
        string? recovery;
        public bool Rebuild(Request published)
        {
            if (published != Last) return false;
            var position = Wire.Parse(published.State.DataJson).GetProperty("pos").GetInt32();
            recovery = grid.Recover(position).ToString();
            Rebuilds++;
            return true;
        }
        public int Rebuilds { get; private set; }
        public string Suggest(Request request)
        {
            if (recovery != null) { var step = recovery; recovery = null; return step; }
            return grid.TeacherRoute.StartsWith(Route, StringComparison.Ordinal)
                ? grid.TeacherRoute[Route.Length].ToString() : grid.Recover(pos).ToString();
        }
        public bool StillLegal(Request request, Candidate intent) => request == Last && request.State.Id == "s" + Route.Length &&
            grid.Legal(pos).Any(a => a.Action.ToString() == intent.Id);
        public bool TrySubmit(string id, Candidate intent)
        {
            var action = grid.Legal(pos).Single(a => a.Action.ToString() == intent.Id);
            pos = action.Next; Route += action.Action;
            return true;
        }
    }
}
