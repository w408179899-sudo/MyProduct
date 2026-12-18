using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.WorkerProcesses;

public sealed record WorkerActivity(string Name, DateTimeOffset Since)
{
    public WorkerBehavior? Behavior { get; init; }
    public long? SettingsStamp { get; init; }
    public bool SettingsPending { get; init; }
    public bool SettingsFailed { get; init; }
}

public sealed record WorkerProcessStatus(int ProcessId, DateTimeOffset StartedAt, long Completed)
{
    public WorkerActivity? Activity { get; init; }
    public long? KillCount { get; init; }
    public long? DeathCount { get; init; }
    public bool RecoveryRequested { get; init; }
    public int RequestedWorldRestart { get; init; }
}

internal sealed record WorkerLaunch(Guid Id, string StateFile, string PipeName, string Token, string Product,
    DateTimeOffset CreatedAt, bool Recovery = false, int WorldRestarts = 0, bool Scheduled = false);
internal sealed record WorkerDescriptor(Guid Id, int ProcessId, DateTimeOffset StartedAt,
    string PipeName, string Token);

internal static class WorkerProcessFiles
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string Identity(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));
    internal static Dictionary<string, object?> Fields(Guid id) => new() { ["workerId"] = id };

    internal static T? Read<T>(string path, bool retryMissing = true) where T : class
    {
        try
        {
            using var stream = Config.AtomicJsonFile.OpenRead(path, retryMissing);
            return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException("后台状态文件为空。");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
