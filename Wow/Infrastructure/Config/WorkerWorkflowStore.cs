using System.Text.Json;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Config;

internal sealed class WorkerWorkflowStore(string folder) : IWorkflowStore
{
    private static readonly JsonSerializerOptions Options = new();
    private string FileFor(string key) => Path.Combine(folder, $"workflow-{key}.json");

    public T? Read<T>(string key) where T : class
    {
        var path = FileFor(key);
        if (!AtomicJsonFile.Exists(path)) return null;
        using var file = AtomicJsonFile.OpenRead(path);
        return JsonSerializer.Deserialize<T>(file, Options) ?? throw new InvalidDataException("后台任务记录为空。");
    }

    public void Save<T>(string key, T value) where T : class =>
        AtomicJsonFile.WriteAsync(FileFor(key), value, Options, CancellationToken.None).GetAwaiter().GetResult();

    public void Clear(string key) => File.Delete(FileFor(key));

    internal void Begin(bool recovery)
    {
        // A new user start must not revive a stopped trip. Transaction evidence survives either launch.
        if (!recovery) Clear("hunt");
    }
}
