using System.IO.Pipes;
using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;
internal static class ManagementServer
{
    static async Task Schedule(string root, TrainingResources resources, CancellationToken stop)
    {
        using var worker = new ExperienceStore(root);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (resources.Sample().Allowed && worker.NextReady(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is { } task)
                    TrainingJob.Run(worker, root, task.Task.project, task.Task.id, stop, task.Task.seed, task.Id, resources);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
            await Task.Delay(500, stop);
        }
    }
    public sealed record Source(string Project, string Manifest, string Root, string Index);
    public static async Task<int> Run(string root, CancellationToken cancel, ResourceBudget budget, Source? source, SegmentRegistry segments)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var resources = new TrainingResources(root, budget);
        var scheduler = Task.WhenAll(Enumerable.Range(0, budget.Concurrency).Select(_ => Task.Run(() => Schedule(root, resources, stop.Token))));
        try { return await Serve(root, stop.Token, source, resources, segments); }
        finally { stop.Cancel(); try { await scheduler; } catch (OperationCanceledException) { } }
    }
    static async Task<int> Serve(string root, CancellationToken cancel, Source? source, TrainingResources resources, SegmentRegistry segments)
    {
        using var store = new ExperienceStore(root);
        while (!cancel.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(Management.Pipe, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.WaitForConnectionAsync(cancel);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var r = await Management.Read<AdminRequest>(pipe, timeout.Token);
                AdminReply response;
                try
                {
                    if (r.Protocol != 1 || r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Project)) throw new ArgumentException("Invalid protocol");
                    object result = r.Method switch
                    {
                        "knowledge-preview" when source?.Project == r.Project => store.InspectKnowledge(r.Project, source.Manifest, source.Root, source.Index),
                        "knowledge-apply" or "knowledge-test" or "knowledge-verify" or "knowledge-dispute" when source?.Project == r.Project =>
                            store.KnowledgeCommand(r, source.Manifest, source.Root, source.Index),
                        "budget" => resources.Sample(),
                        "work" => store.Work(r.Project),
                        "submit" or "pause" or "resume" or "rollback" => store.Command(r),
                        "segments" => segments.List(r.Project),
                        "import-segment" => store.ImportSegment(r, segments),
                        "overview" => store.Overview(r.Project),
                        "reports" => store.Reports(r.Project),
                        "day" => store.Day(r.Project, r.Scope == "" ? DateOnly.FromDateTime(DateTime.UtcNow) : DateOnly.ParseExact(r.Scope, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), r.Args == "" ? "UTC" : r.Args),
                        "quarantine" => store.RecentIssues(r.Project, r.ExpectedRevision),
                        "trace" => store.Trace(r.Project, r.Session, r.Episode, r.Instance, r.Scope),
                        "replay" => store.Replay(r.Project, r.Session, r.Episode, string.IsNullOrWhiteSpace(r.Instance) ? null : r.Instance),
                        _ => throw new ArgumentException("Unknown management method")
                    };
                    response = new(r.Id, true, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception ex) { response = new(r.Id, false, ex.Message); }
                await Management.Write(pipe, response, timeout.Token);
                await pipe.FlushAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or InvalidDataException)
            { Console.Error.WriteLine(ex.Message); }
        }
        return 0;
    }
}
