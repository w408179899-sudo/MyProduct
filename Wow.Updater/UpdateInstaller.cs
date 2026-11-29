namespace Wow.Updater;

internal sealed record BackupFile(string Path, long? Size, string? Sha256);
internal sealed record PendingUpdate(string JobId, BackupFile[] Files, long? ReceiptSize, string? ReceiptSha256);

internal static class UpdateInstaller
{
    internal static UpdateManifest Apply(UpdateStorage storage, string jobId, string installedVersion, Func<string, bool> probe)
    {
        if (File.Exists(storage.PendingPath))
            throw new InvalidOperationException("先恢复上次未完成的更新。");
        var job = storage.Job(jobId);
        var feed = UpdateProtocol.Read<UpdateFeedSettings>(storage.FeedPath);
        var document = UpdateStorage.Under(job, UpdateProtocol.ManifestName);
        if (new FileInfo(document).Length > UpdateProtocol.MaxManifestBytes)
            throw new InvalidDataException("更新清单过大。");
        var manifest = UpdateProtocol.Verify(File.ReadAllBytes(document), feed.PublicKeyPem, storage.Product);
        if (UpdateProtocol.ReadVersion(manifest.Version) <= storage.InstalledVersion(installedVersion))
            throw new InvalidOperationException("当前版本已经更新，无需重新安装。");
        var payload = UpdateStorage.Under(job, "payload");
        foreach (var file in manifest.Files)
            UpdateProtocol.VerifyFile(UpdateStorage.Under(payload, file.Path), file.Size, file.Sha256);

        var backup = UpdateStorage.Under(job, "backup");
        var originals = new List<BackupFile>();
        foreach (var file in manifest.Files)
        {
            var target = UpdateStorage.Under(storage.Root, file.Path);
            var saved = Backup(target, UpdateStorage.Under(backup, "runtime/" + file.Path));
            originals.Add(new(file.Path, saved.Size, saved.Hash));
        }
        var receipt = Backup(storage.VersionPath, UpdateStorage.Under(backup, "installed.json"));
        UpdateStorage.Write(storage.PendingPath,
            UpdateProtocol.Serialize(new PendingUpdate(jobId, [.. originals], receipt.Size, receipt.Hash)));

        try
        {
            foreach (var file in manifest.Files)
            {
                var target = UpdateStorage.Under(storage.Root, file.Path);
                UpdateStorage.Copy(UpdateStorage.Under(payload, file.Path), target);
                UpdateProtocol.VerifyFile(target, file.Size, file.Sha256);
            }
            if (!probe(jobId))
                throw new InvalidOperationException("新版管理界面启动检查失败。");
            UpdateStorage.Write(storage.VersionPath, UpdateProtocol.Serialize(new InstalledUpdate(manifest.Version, manifest.Commit)));
            File.Delete(storage.PendingPath);
        }
        catch (Exception applyError)
        {
            try { Rollback(storage); }
            catch (Exception rollbackError)
            {
                throw new InvalidOperationException($"安装失败且恢复未完成。{applyError.Message} {rollbackError.Message}", rollbackError);
            }
            throw;
        }
        storage.DeleteJob(jobId);
        return manifest;
    }

    internal static bool Rollback(UpdateStorage storage)
    {
        if (!File.Exists(storage.PendingPath))
            return false;
        var journal = UpdateProtocol.Read<PendingUpdate>(storage.PendingPath);
        var backup = UpdateStorage.Under(storage.Job(journal.JobId), "backup");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (journal.Files is null || journal.Files.Length is 0 or > 512)
            throw new InvalidDataException("更新恢复记录无效。");
        foreach (var file in journal.Files)
        {
            if (file is null || !UpdateProtocol.IsRuntimePath(file.Path, storage.Product) || !names.Add(file.Path))
                throw new InvalidDataException("更新恢复记录含有无效文件。");
            ValidateBackup(UpdateStorage.Under(backup, "runtime/" + file.Path), file.Size, file.Sha256);
        }
        var savedReceipt = UpdateStorage.Under(backup, "installed.json");
        ValidateBackup(savedReceipt, journal.ReceiptSize, journal.ReceiptSha256);
        foreach (var file in journal.Files)
            Restore(UpdateStorage.Under(backup, "runtime/" + file.Path),
                UpdateStorage.Under(storage.Root, file.Path), file.Size);
        Restore(savedReceipt, storage.VersionPath, journal.ReceiptSize);
        File.Delete(storage.PendingPath);
        storage.DeleteJob(journal.JobId);
        return true;
    }

    private static (long? Size, string? Hash) Backup(string source, string destination)
    {
        if (Directory.Exists(source))
            throw new IOException("程序文件位置被目录占用：" + Path.GetFileName(source));
        if (!File.Exists(source))
            return (null, null);
        // Refuse to touch any files when another process still has them open.
        long size;
        string hash;
        using (var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            size = file.Length;
            hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
        }
        UpdateStorage.Copy(source, destination);
        UpdateProtocol.VerifyFile(destination, size, hash);
        return (size, hash);
    }

    private static void ValidateBackup(string path, long? size, string? hash)
    {
        if (size is null && hash is null)
            return;
        if (size is null or < 0 || !UpdateProtocol.IsDigest(hash))
            throw new InvalidDataException("更新备份校验数据无效。");
        UpdateProtocol.VerifyFile(path, size.Value, hash!);
    }

    private static void Restore(string from, string to, long? size)
    {
        if (size.HasValue)
            UpdateStorage.Copy(from, to);
        else
            File.Delete(to);
    }
}
