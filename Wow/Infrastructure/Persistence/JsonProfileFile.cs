using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wow.Infrastructure.Config;


namespace Wow.Infrastructure.Persistence;

internal sealed class JsonProfileFile<TProfile>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly string _mutexName;
    private readonly string _label;
    private readonly Func<TProfile[], bool> _valid;
    private readonly Func<JsonElement, TProfile[]?>? _migrate;

    public JsonProfileFile(string path, string mutexScope, string label, Func<TProfile[], bool> valid,
        Func<JsonElement, TProfile[]?>? migrate = null)
    {
        _path = Path.GetFullPath(path);
        _label = label;
        _valid = valid;
        _migrate = migrate;
        var pathHash = SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant()));
        _mutexName = @"Local\WOWwow." + mutexScope + "." + Convert.ToHexString(pathHash);
    }

    public IReadOnlyList<TProfile> Load() => WithLock(ReadCore);

    internal IReadOnlyList<TProfile> ReadPublished() => ReadCore();

    public IReadOnlyList<TProfile> Update(
        Func<IReadOnlyList<TProfile>, IReadOnlyList<TProfile>> apply, Action? rollback = null) =>
        WithLock(() =>
        {
            var current = ReadCore();
            try
            {
                var result = apply(current).ToArray();
                if (!_valid(result))
                    throw new InvalidDataException($"{_label}包含无效数据。");
                WriteCore(result);
                return result;
            }
            catch (Exception error) when (rollback is not null)
            {
                try { rollback(); }
                catch (Exception undoError)
                {
                    throw new IOException($"{error.Message} 配置回退失败：{undoError.Message}",
                        new AggregateException(error, undoError));
                }
                throw;
            }
        });

    private IReadOnlyList<TProfile> ReadCore()
    {
        try
        {
            using var stream = AtomicJsonFile.OpenRead(_path);
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                !json.RootElement.TryGetProperty("version", out _) && _migrate?.Invoke(json.RootElement) is { } migrated &&
                _valid(migrated))
                return migrated;
            var document = json.RootElement.Deserialize<ProfileDocument>(JsonOptions);
            if (document is not { Version: 1, Profiles: not null } || !_valid(document.Profiles))
                throw new InvalidDataException($"{_label}文件的格式无效或版本不受支持。");
            return document.Profiles;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException error)
        {
            throw new InvalidDataException($"{_label}文件无法解析。", error);
        }
    }

    private void WriteCore(TProfile[] profiles)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(_path)}-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new ProfileDocument(1, profiles), JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            if (Directory.Exists(_path))
                throw new UnauthorizedAccessException($"配置文件路径指向目录：{_path}");
            AtomicJsonFile.Commit(temporaryPath, _path);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private T WithLock<T>(Func<T> work)
    {
        using var mutex = new Mutex(false, _mutexName);
        bool held;
        try { held = mutex.WaitOne(TimeSpan.FromSeconds(3)); }
        catch (AbandonedMutexException) { held = true; }
        if (!held)
            throw new TimeoutException($"{_label}正在被另一个进程修改。");
        try { return work(); }
        finally { mutex.ReleaseMutex(); }
    }

    private sealed record ProfileDocument(int Version, TProfile[] Profiles);
}
