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
        try
        {
            return JsonSerializer.Deserialize<T>(file, Options) ?? throw new InvalidDataException("后台任务记录为空。");
        }
        catch (Exception error) when (key == "hunt" && error is JsonException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("挂机进度无法反序列化。", error);
        }
    }

    private readonly HashSet<string> _inheritedTrades = new(StringComparer.OrdinalIgnoreCase);
    public bool PredatesManualStart(string key) => _inheritedTrades.Contains(key);

    public void Save<T>(string key, T value) where T : class
    {
        AtomicJsonFile.WriteAsync(FileFor(key), value, Options, CancellationToken.None).GetAwaiter().GetResult();
        _inheritedTrades.Remove(key);
    }

    public void Clear(string key)
    {
        File.Delete(FileFor(key));
        _inheritedTrades.Remove(key);
    }

    private const string BagStopKey = "bag-hearthstone-stop";
    internal static bool BagReturnStopped(string folder) =>
        File.Exists(Path.Combine(folder, $"workflow-{BagStopKey}.json"));

    internal void MarkBagReturnStopped() => Save(BagStopKey, new { Stopped = true });

    internal void Begin(bool recovery, bool scheduled = false)
    {
        _inheritedTrades.Clear();
        if (!recovery) Clear("hunt");
        if (recovery || scheduled) return;
        Clear(BagStopKey);
        Clear("death");
        foreach (var file in Directory.EnumerateFiles(folder, "workflow-trade-*.json"))
            _inheritedTrades.Add(Path.GetFileNameWithoutExtension(file)["workflow-".Length..]);
    }
}
