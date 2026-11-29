using System.Diagnostics;

namespace Wow.Updater;

public sealed record PreparedUpdate(string JobId, string Version);
public sealed record UpdateStatus(bool FeedConfigured, bool RecoveryPending, string InstalledVersion);

public static class UpdateClient
{
    public static UpdateStatus GetStatus(string root, string fallbackVersion)
    {
        var paths = new UpdateStorage(root);
        return new UpdateStatus(File.Exists(paths.FeedPath), File.Exists(paths.PendingPath),
            paths.InstalledVersion(fallbackVersion).ToString());
    }

    public static bool IsFeedConfigured(string root) => File.Exists(new UpdateStorage(root).FeedPath);

    public static async Task<PreparedUpdate?> PrepareAsync(string root, string installedVersion, Action<string> report,
        CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        return await PrepareAsync(root, installedVersion, report, http, deadline.Token).ConfigureAwait(false);
    }

    internal static async Task<PreparedUpdate?> PrepareAsync(string root, string installedVersion, Action<string> report,
        HttpClient http, CancellationToken token)
    {
        var paths = new UpdateStorage(root);
        if (!File.Exists(paths.FeedPath))
            throw new InvalidOperationException("尚未配置更新地址，请联系发版人员。");
        if (File.Exists(paths.PendingPath))
            throw new InvalidOperationException("存在未完成的更新，请先运行更新器恢复。");
        var feed = UpdateProtocol.Read<UpdateFeedSettings>(paths.FeedPath);
        var url = feed.Address;
        report("正在检查新版本…");
        using var manifestStream = new MemoryStream();
        await DownloadAsync(http, url, manifestStream, UpdateProtocol.MaxManifestBytes, expectedSize: null, token)
            .ConfigureAwait(false);
        var document = manifestStream.ToArray();
        var manifest = UpdateProtocol.Verify(document, feed.PublicKeyPem, paths.Product);
        if (UpdateProtocol.ReadVersion(manifest.Version) <= paths.InstalledVersion(installedVersion))
            return null;

        var jobId = Guid.NewGuid().ToString("N");
        var job = paths.Job(jobId);
        Directory.CreateDirectory(job);
        try
        {
            var bundle = UpdateStorage.Under(job, "download.zip");
            report($"正在下载版本 {manifest.Version}…");
            await using (var stream = new FileStream(bundle, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             64 * 1024, useAsync: true))
                await DownloadAsync(http, new Uri(url, manifest.Package), stream, manifest.PackageSize,
                    manifest.PackageSize, token).ConfigureAwait(false);
            report("正在校验和解压更新包…");
            UpdateProtocol.VerifyFile(bundle, manifest.PackageSize, manifest.PackageSha256);
            UpdatePackage.Extract(bundle, UpdateStorage.Under(job, "payload"), manifest, token);
            File.Delete(bundle);
            UpdateStorage.Write(UpdateStorage.Under(job, UpdateProtocol.ManifestName), document);
            return new PreparedUpdate(jobId, manifest.Version);
        }
        catch
        {
            paths.DeleteJob(jobId);
            throw;
        }
    }

    private static async Task DownloadAsync(HttpClient http, Uri address, Stream destination, long limit,
        long? expectedSize, CancellationToken token)
    {
        using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length &&
            (length > limit || expectedSize is { } declared && length != declared))
            throw new InvalidDataException("服务器返回的更新文件大小不正确。");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            total += count;
            if (total > limit)
                throw new InvalidDataException("下载的更新数据超出允许大小。");
            await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
        }
        if (expectedSize is { } expected && total != expected)
            throw new InvalidDataException("更新包下载不完整。");
    }

    public static void LaunchInstaller(string root, PreparedUpdate update, string installedVersion)
    {
        var paths = new UpdateStorage(root);
        using var manager = Process.GetCurrentProcess();
        var command = new ProcessStartInfo(UpdateStorage.Under(paths.Root, paths.Product.InstallerExecutable))
        {
            WorkingDirectory = paths.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        command.ArgumentList.Add("--install");
        command.ArgumentList.Add(paths.Root);
        command.ArgumentList.Add(update.JobId);
        command.ArgumentList.Add(installedVersion);
        command.ArgumentList.Add(manager.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.ArgumentList.Add(manager.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var started = Process.Start(command) ?? throw new InvalidOperationException("无法启动更新器。");
    }

    public static bool ManagerCanStart(string root)
    {
        var paths = new UpdateStorage(root);
        if (!File.Exists(Path.Combine(paths.Root, "config", "update-feed.json")) &&
            !File.Exists(Path.Combine(paths.Root, UpdateStorage.StateDirectory, "pending.json")))
            return true;
        using var mutex = new Mutex(false, UpdateProtocol.MutexName(paths.Root));
        if (!UpdateStorage.TryEnter(mutex))
            return false;
        try { return !File.Exists(paths.PendingPath); }
        finally { mutex.ReleaseMutex(); }
    }

    public static string? TakeResult(string root)
    {
        var paths = new UpdateStorage(root);
        if (!File.Exists(Path.Combine(paths.Root, UpdateStorage.StateDirectory, "last-result.json")))
            return null;
        var resultPath = paths.ResultPath;
        var result = UpdateProtocol.Read<UpdateResult>(resultPath);
        File.Delete(resultPath);
        return result.Message;
    }

    public static string InstalledVersion(string root, string fallbackVersion) =>
        new UpdateStorage(root).InstalledVersion(fallbackVersion).ToString();

    public static string VerifyProbeJob(string root, string id)
    {
        var paths = new UpdateStorage(root);
        var journal = UpdateProtocol.Read<PendingUpdate>(paths.PendingPath);
        if (!string.Equals(journal.JobId, id, StringComparison.Ordinal))
            throw new InvalidOperationException("启动检查与当前更新任务不匹配。");
        return UpdateStorage.Under(paths.Job(id), "probe");
    }

    public static void Discard(string root, PreparedUpdate update) => new UpdateStorage(root).DeleteJob(update.JobId);
}
