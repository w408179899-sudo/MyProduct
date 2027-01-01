using System.IO.Pipes;
using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;
internal static class ManagementServer
{
    static async Task Schedule(string root, CancellationToken stop)
    {
        using var worker = new ExperienceStore(root);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (worker.NextReady(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) is { } task)
                    TrainingJob.Run(worker, root, task.Task.project, task.Task.id, stop, task.Task.seed, task.Id);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
            await Task.Delay(500, stop);
        }
    }
    public sealed record Source(string Project, string Manifest, string Root, string Index);
    public static async Task<int> Run(string root, CancellationToken cancel, Source? source = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var scheduler = Task.Run(() => Schedule(root, stop.Token));
        try { return await Serve(root, stop.Token, source); }
        finally { stop.Cancel(); try { await scheduler; } catch (OperationCanceledException) { } }
    }
    static async Task<int> Serve(string root, CancellationToken cancel, Source? source)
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
                        "work" => store.Work(r.Project),
                        "submit" or "pause" or "resume" or "rollback" => store.Command(r),
                        "overview" => store.Overview(r.Project),
                        "reports" => store.Reports(r.Project),
                        "day" => store.Day(r.Project, DateOnly.FromDateTime(DateTime.UtcNow)),
                        "quarantine" => store.RecentIssues(r.Project),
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
