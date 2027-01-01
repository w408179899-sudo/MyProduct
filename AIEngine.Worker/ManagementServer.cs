using System.IO.Pipes;
using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;
internal static class ManagementServer
{
    public static async Task<int> Run(string root, CancellationToken cancel)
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
                    object result = r.Method switch
                    {
                        "overview" => store.Overview(r.Project),
                        "reports" => store.Reports(r.Project),
                        "day" => store.Day(r.Project, DateOnly.FromDateTime(DateTime.UtcNow)),
                        "quarantine" => store.RecentIssues(r.Project),
                        "replay" => store.Replay(r.Project, r.Session, r.Episode),
                        _ => throw new ArgumentException("Read-only endpoint")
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
