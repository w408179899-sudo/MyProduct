using System.IO.Pipes;
using System.Buffers.Binary;
using System.Text.Json;

namespace AIEngine.Core;

public record AdminRequest(Guid Id, string Method, string Project, string Session = "", string Episode = "", string Dataset = "", string Digest = "",
    int Protocol = 1, string Scope = "", long ExpectedRevision = 0, Guid CommandId = default, string Args = "", string Instance = "");
public record AdminResult(string Code, long Revision, string Payload, string Reason);
public record JobConfig(string project, string id, string algorithm = "clone-v1", int minGroups = 2, int seed = 17);
public record WorkItem(string Kind, string Name, string Status, long Revision, string Detail);
public record AdminReply(Guid Id, bool Success, string Json);
public record InstanceHealth(string Instance, string Session, long Epoch, string Level, string Profile, string Active,
    string? Desired, string? Error, int Pending, long Decisions, long ShadowAnswers, string Status);
public interface IVersionedAdvisor : IAdvisor { string PolicyId { get; } string? CompatibilityId => null; }
public interface IBundleLoader
{
    Task<IAdvisor> LoadAsync(string root, string bundle, SchemaCatalog schema, KnowledgeState knowledge, CancellationToken stop);
}
public static class Management
{
    public static string Pipe => Guid.TryParse(Environment.GetEnvironmentVariable("AIENGINE_PIPE_INSTANCE"), out var id)
        ? "AIEngine.Local.v1." + id.ToString("N") : "AIEngine.Local.v1";
    public const int Limit = 1048576;
    public static async Task Write<T>(Stream stream, T value, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length > Limit) throw new InvalidDataException("Reply too large");
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
        await stream.WriteAsync(prefix, token);
        await stream.WriteAsync(payload, token);
    }
    public static async Task<T> Read<T>(Stream stream, CancellationToken token)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <= 0 or > Limit) throw new InvalidDataException("Invalid message length");
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Empty message");
    }
    public static string HostPipe(string project, string instance)
    {
        if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(instance)) throw new ArgumentException("Missing instance");
        return Pipe + ".host." + Bundle.Digest(JsonSerializer.SerializeToUtf8Bytes(new[] { project, instance }));
    }
    public static async Task<string> Query(AdminRequest req, CancellationToken cancel)
    {
        string name = req.Method is "health" or "disable" ? HostPipe(req.Project, req.Instance) : Pipe;
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(1200, cancel);
        await Write(client, req, cancel);
        var reply = await Read<AdminReply>(client, cancel);
        if (reply.Id != req.Id || !reply.Success) throw new InvalidDataException(reply.Json);
        return reply.Json;
    }
}
