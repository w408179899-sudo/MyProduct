using System.Text.Json;
using System.Text;

namespace Wow.Infrastructure.Config;

// The manager is the configuration writer. Readers in account processes must see
// either the previous complete document or the next complete document.
public static class AtomicJsonFile
{
    public static async Task<FileStream> AcquireWriteLockAsync(string path, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 32 or 33 && DateTime.UtcNow < deadline)
            { await Task.Delay(25, cancellationToken).ConfigureAwait(false); }
        }
    }

    public static bool Exists(string path)
    {
        if (File.Exists(path)) return true;
        if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path)))) return false;
        // A replacement can briefly hide the directory entry. Do not turn that
        // metadata transition into an empty account list or a missing profile.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Thread.Sleep(1 << attempt);
            if (File.Exists(path)) return true;
        }
        return false;
    }

    public static FileStream OpenRead(string path) => OpenRead(path, retryMissing: true);

    internal static FileStream OpenRead(string path, bool retryMissing)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (IOException exception) when (attempt < 20 && ((exception.HResult & 0xffff) switch
            {
                2 => retryMissing,
                32 or 33 => true,
                _ => false
            }))
            {
                // ReplaceFile briefly owns a metadata handle. A reader arriving
                // inside that window retries missing/sharing errors, never a partial document.
                Thread.Sleep(5);
            }
        }
    }

    public static Task WriteAsync<T>(
        string path,
        T value,
        JsonSerializerOptions options,
        CancellationToken cancellationToken = default) =>
        WriteCoreAsync(path, (stream, token) => JsonSerializer.SerializeAsync(stream, value, options, token),
            retryReplacement: false, cancellationToken);

    internal static Task WriteReportAsync(string path, string content, CancellationToken cancellationToken) =>
        WriteCoreAsync(path, (stream, token) => stream.WriteAsync(Encoding.UTF8.GetBytes(content), token).AsTask(),
            retryReplacement: true, cancellationToken);

    private static async Task WriteCoreAsync(string path, Func<Stream, CancellationToken, Task> write,
        bool retryReplacement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 4096, FileOptions.Asynchronous))
            {
                await write(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Commit(temporaryPath, fullPath);
                    return;
                }
                catch (Exception error) when (retryReplacement && attempt < 4 && error is IOException or UnauthorizedAccessException)
                {
                    // An external reader may briefly hold the active report without FileShare.Delete.
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static void Commit(string temporaryPath, string path)
    {
        // ReplaceFile preserves open readers on Windows. MoveFileEx with replace
        // can fail with access denied even when those readers allow deletion.
        if (File.Exists(path)) File.Replace(temporaryPath, path, destinationBackupFileName: null);
        else File.Move(temporaryPath, path);
    }
}
