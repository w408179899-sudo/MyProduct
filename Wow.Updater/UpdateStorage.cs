namespace Wow.Updater;

internal sealed class UpdateStorage(string root)
{
    internal const string StateDirectory = ".updates/self-update";
    private ProductConfiguration? _product;
    internal ProductConfiguration Product => _product ??= ProductConfiguration.Load(Root);
    internal string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    internal string FeedPath => Under(Root, "config/update-feed.json");
    internal string PendingPath => Under(Root, StateDirectory + "/pending.json");
    internal string ResultPath => Under(Root, StateDirectory + "/last-result.json");
    internal string VersionPath => Under(Root, StateDirectory + "/installed.json");

    internal string Job(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _))
            throw new InvalidDataException("更新任务编号无效。");
        return Under(Root, StateDirectory + "/" + id);
    }

    internal Version InstalledVersion(string fallbackVersion)
    {
        var fallback = UpdateProtocol.ReadVersion(fallbackVersion);
        if (!File.Exists(VersionPath)) return fallback;
        var receipt = UpdateProtocol.ReadVersion(UpdateProtocol.Read<InstalledUpdate>(VersionPath).Version);
        return receipt > fallback ? receipt : fallback;
    }

    internal static string Under(string root, string relative)
    {
        var path = Path.GetFullPath(root);
        CheckLink(path);
        foreach (var part in relative.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.IndexOfAny(['\\', ':']) >= 0)
                throw new InvalidDataException("更新路径无效。");
            path = Path.Combine(path, part);
            CheckLink(path);
        }
        return path;
    }

    private static void CheckLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新目录或文件包含链接，无法确认安装位置。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static void Write(string path, byte[] bytes) => WriteAtomically(path, stream => stream.Write(bytes));

    internal static void Copy(string source, string path)
    {
        using var input = File.OpenRead(source);
        WriteAtomically(path, input.CopyTo);
    }

    private static void WriteAtomically(string path, Action<FileStream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal void DeleteJob(string id)
    {
        try { Directory.Delete(Job(id), recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static bool TryEnter(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }
}
