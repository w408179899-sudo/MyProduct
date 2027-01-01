using System.IO.Pipes;
using System.Buffers.Binary;
using System.Text.Json;

namespace AIEngine.Core;

public record AdminRequest(Guid Id, string Method, string Project, string Session = "", string Episode = "", string Dataset = "", string Digest = "");
public record AdminReply(Guid Id, bool Success, string Json);
public static class Management
{
    public const string Pipe = "AIEngine.Local.v1";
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
    public static async Task<string> Query(AdminRequest req, CancellationToken cancel)
    {
        using var client = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(1200, cancel);
        await Write(client, req, cancel);
        var reply = await Read<AdminReply>(client, cancel);
        if (reply.Id != req.Id || !reply.Success) throw new InvalidDataException(reply.Json);
        return reply.Json;
    }
}
