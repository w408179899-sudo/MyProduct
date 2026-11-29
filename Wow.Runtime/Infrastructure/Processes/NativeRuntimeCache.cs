using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Wow.Infrastructure.Config;

namespace Wow.Infrastructure.Processes;

public static class NativeRuntimeCache
{
    public static bool NeedsAsciiPath(string path) => path.Any(character => character > 127);

    public static string Stage(string sourceDirectory, string cacheRoot, IReadOnlyList<string> required,
        IReadOnlyList<string> optional)
    {
        var names = required.Concat(optional).ToArray();
        if (required.Count == 0 || names.Any(name => string.IsNullOrWhiteSpace(name) ||
            name is "." or ".." || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_'))) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ArgumentException("本机运行库文件名无效。");

        sourceDirectory = Path.GetFullPath(sourceDirectory);
        cacheRoot = GetAsciiPath(Path.GetFullPath(cacheRoot));
        var files = required.Concat(optional.Where(name => File.Exists(Path.Combine(sourceDirectory, name))))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(name => (Name: name, Bytes: File.ReadAllBytes(Path.Combine(sourceDirectory, name))))
            .Select(file => (file.Name, file.Bytes, Hash: Convert.ToHexString(SHA256.HashData(file.Bytes))))
            .ToArray();
        var identity = string.Join("\n", files.Select(file => file.Name + ":" + file.Hash));
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var targetDirectory = Path.Combine(cacheRoot, version);
        using var gate = new Mutex(false, @"Local\WOWwow.NativeRuntime." + version);
        bool held;
        try { held = gate.WaitOne(TimeSpan.FromSeconds(30)); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) throw new TimeoutException("其他进程正在准备本机运行库。");
        try
        {
            Directory.CreateDirectory(targetDirectory);
            foreach (var file in files)
            {
                var target = Path.Combine(targetDirectory, file.Name);
                if (File.Exists(target) && Hash(target) == file.Hash) continue;
                var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(temporary, file.Bytes);
                    if (Hash(temporary) != file.Hash) throw new IOException("本机运行库文件校验失败。");
                    AtomicJsonFile.Commit(temporary, target);
                }
                finally { File.Delete(temporary); }
            }
            return targetDirectory;
        }
        finally { gate.ReleaseMutex(); }
    }

    private static string GetAsciiPath(string path)
    {
        if (!NeedsAsciiPath(path)) return path;
        Directory.CreateDirectory(path);
        var shortPath = new StringBuilder(1024);
        var size = GetShortPathName(path, shortPath, shortPath.Capacity);
        if (size == 0 || size >= shortPath.Capacity || NeedsAsciiPath(shortPath.ToString()))
            throw new IOException("本机运行库需要 ASCII 缓存路径，请提供兼容的目录。");
        return shortPath.ToString();
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, int bufferLength);
}
