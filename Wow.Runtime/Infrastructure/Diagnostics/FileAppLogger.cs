using System.Security.Cryptography;
using System.Text;
using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Diagnostics;

public sealed class FileAppLogger : IAppLogger, IFileLoggingControl, IDisposable
{
    public const long DefaultMaxLogFileBytes = 1024L * 1024L;
    public const long DefaultMaxDirectoryBytes = FileLogSettings.DefaultLogDirectoryMiB * 1024L * 1024L;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly TimeSpan DefaultLogRetention = TimeSpan.FromHours(FileLogSettings.DefaultLogRetentionHours);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(5);
    private readonly string _logDirectory;
    private readonly string _latestPath;
    private readonly long _maxLogFileBytes;
    private readonly long _maxDirectoryBytes;
    private readonly TimeProvider _timeProvider;
    private readonly Func<FileLogSettings>? _globalSettings;
    private readonly FileLogCompactor _compactor = new();
    private readonly object _syncRoot = new();
    // Worker command and runtime loggers can share a directory. Serialize append,
    // rename and cleanup across both instances and overlapping worker processes.
    private readonly Mutex _directoryMutex;
    private DateTimeOffset? _lastCleanupAt;
    private bool _enabled;
    private WriteGap? _gap;
    private long _knownLength = -1;

    // Never retain failed payloads. Only report the missing file records once writing resumes.
    private sealed class WriteGap(DateTimeOffset firstAt, string firstEvent)
    {
        public DateTimeOffset FirstAt => firstAt;
        public string FirstEvent => firstEvent;
        public DateTimeOffset LastAt;
        public string? LastEvent;
        public string? Stage;
        public string? ErrorType;
        public int? HResult;
        public long Count;
    }

    public FileAppLogger(string logDirectory, long maxLogFileBytes = DefaultMaxLogFileBytes, bool enabled = true,
        long maxDirectoryBytes = DefaultMaxDirectoryBytes, TimeProvider? timeProvider = null,
        Func<FileLogSettings>? globalSettings = null)
    {
        _logDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(string.IsNullOrWhiteSpace(logDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "logs") : logDirectory));
        _latestPath = Path.Combine(_logDirectory, "latest.log");
        _maxLogFileBytes = Math.Max(1L, maxLogFileBytes);
        _maxDirectoryBytes = Math.Max(_maxLogFileBytes, maxDirectoryBytes);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _globalSettings = globalSettings;
        var directoryKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_logDirectory.ToUpperInvariant())));
        _directoryMutex = new Mutex(false, "Local\\WOWwowLog-" + directoryKey);
        _enabled = enabled;
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            try
            {
                if (_enabled)
                {
                    var settings = _globalSettings?.Invoke();
                    if (settings is not { EnableFileLogging: false })
                    {
                        var now = _timeProvider.GetLocalNow();
                        Write(now, _compactor.Drain(now), settings);
                    }
                }
            }
            catch { /* Best effort on shutdown, including when the settings source is gone. */ }
            _enabled = false;
            _gap = null;
            _compactor.Clear();
            _directoryMutex.Dispose();
        }
    }

    public void SetFileLoggingEnabled(bool enabled)
    {
        lock (_syncRoot)
        {
            if (_enabled == enabled) return;
            _enabled = enabled;
            _gap = null;
            _compactor.Clear();
        }
    }

    public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Append("info", eventName, fields, null);
    public void Warn(string eventName, IReadOnlyDictionary<string, object?>? fields = null) => Append("warn", eventName, fields, null);

    public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null)
    {
        var merged = fields is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(fields);
        merged["exceptionType"] = exception.GetType().FullName;
        merged["exceptionMessage"] = exception.Message;
        merged["stackTrace"] = exception.StackTrace;
        Append("error", eventName, merged, exception.Message);
    }

    private void Append(string level, string eventName, IReadOnlyDictionary<string, object?>? fields, string? error)
    {
        try
        {
            lock (_syncRoot)
            {
                if (!_enabled) return;
                var settings = _globalSettings?.Invoke();
                if (settings is { EnableFileLogging: false })
                {
                    _compactor.Clear();
                    _gap = null;
                    return;
                }
                var now = _timeProvider.GetLocalNow();
                var entries = _compactor.Accept(new(now, level, eventName, NormalizeFields(fields), error));
                if (entries.Count > 0) Write(now, entries, settings);
            }
        }
        catch
        {
            // Logging must never break the worker loop.
        }
    }

    private void Write(DateTimeOffset now, IReadOnlyList<FileLogEntry> entries, FileLogSettings? settings)
    {
        if (entries.Count == 0 && _gap is null) return;
        var acquired = false;
        var rotated = false;
        var written = 0;
        var stage = "directory_mutex";
        try
        {
            try { acquired = _directoryMutex.WaitOne(TimeSpan.FromSeconds(1)); }
            catch (AbandonedMutexException) { acquired = true; _knownLength = -1; }
            if (!acquired)
            {
                RecordLoss(null);
                return;
            }
            stage = "directory";
            Directory.CreateDirectory(_logDirectory);
            if (_gap is { } gap)
            {
                AppendLine(new(now, "warn", "log.write_recovered", new Dictionary<string, object?>
                {
                    ["writerProcessId"] = Environment.ProcessId, ["lostRecords"] = gap.Count,
                    ["firstEvent"] = gap.FirstEvent, ["lastEvent"] = gap.LastEvent,
                    ["firstFailureAt"] = gap.FirstAt, ["lastFailureAt"] = gap.LastAt,
                    ["failureStage"] = gap.Stage, ["errorType"] = gap.ErrorType, ["hResult"] = gap.HResult
                }, null));
                _gap = null;
            }
            for (; written < entries.Count; written++) AppendLine(entries[written]);
            Cleanup(now, rotated, settings);
        }
        catch (Exception failure)
        {
            // A cleanup failure after appending all lines is not a lost record.
            if (written < entries.Count) RecordLoss(failure);
        }
        finally { if (acquired) _directoryMutex.ReleaseMutex(); }

        void AppendLine(FileLogEntry entry)
        {
            stage = "encode";
            var line = FileLogCodec.Encode(entry) + Environment.NewLine;
            stage = "rotate";
            rotated |= PrepareAppend(now, ref line, out var newLength);
            stage = "append";
            _knownLength = -1;
            File.AppendAllText(_latestPath, line, Utf8NoBom);
            _knownLength = newLength;
        }

        void RecordLoss(Exception? failure)
        {
            if (written >= entries.Count) return;
            var gap = _gap ??= new(now, entries[written].EventName);
            gap.Count += entries.Count - written;
            gap.LastAt = now;
            gap.LastEvent = entries[^1].EventName;
            gap.Stage = stage;
            gap.ErrorType = failure?.GetType().Name ?? "TimeoutException";
            gap.HResult = failure?.HResult;
            for (var i = written; i < entries.Count; i++) _compactor.ForgetUnwritten(entries[i]);
        }
    }

    private bool PrepareAppend(DateTimeOffset now, ref string line, out long newLength)
    {
        newLength = Utf8NoBom.GetByteCount(line);
        var latest = new FileInfo(_latestPath);
        if (!latest.Exists || latest.Length == 0) return false;
        if (latest.Length + newLength <= _maxLogFileBytes && latest.LastWriteTime.Date == now.Date)
        {
            // Check on first use, after failed writes, and when another writer changed the segment.
            // Never truncate an incomplete record or glue the new record to it.
            var separate = false;
            if (_knownLength != latest.Length)
            {
                using var tail = new FileStream(_latestPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
                tail.Seek(-1, SeekOrigin.End);
                separate = tail.ReadByte() != '\n';
            }
            var bytes = latest.Length + newLength + (separate ? 1 : 0);
            if (bytes <= _maxLogFileBytes)
            {
                if (separate) line = "\n" + line;
                newLength = bytes;
                return false;
            }
        }
        var prefix = "wowwow-" + now.ToString("yyyyMMdd-HHmmss-fff");
        var archive = Path.Combine(_logDirectory, prefix + ".log");
        for (var index = 1; File.Exists(archive); index++)
            archive = Path.Combine(_logDirectory, prefix + "-" + index.ToString("000") + ".log");
        File.Move(_latestPath, archive);
        _knownLength = -1;
        return true;
    }

    private void Cleanup(DateTimeOffset now, bool rotated, FileLogSettings? settings)
    {
        if (!rotated && _lastCleanupAt is { } last && now >= last && now - last < CleanupInterval) return;
        _lastCleanupAt = now;
        var retention = settings is null ? DefaultLogRetention : TimeSpan.FromHours(settings.LogRetentionHours);
        var directoryCap = settings is null ? _maxDirectoryBytes : Math.Max(_maxLogFileBytes, settings.LogDirectoryMiB * 1024L * 1024L);
        var archives = new DirectoryInfo(_logDirectory).EnumerateFiles("wowwow-*.log")
            .OrderBy(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal).ToArray();
        // Reserve a complete active segment, so appends between cleanups cannot
        // grow an ordinary directory beyond the cap. Never delete latest.log or
        // unrelated files. A single oversized exception is retained intact.
        var reserved = Math.Max(_maxLogFileBytes, new FileInfo(_latestPath).Length);
        var total = archives.Sum(file => file.Length) + reserved;
        foreach (var file in archives)
        {
            if (now.UtcDateTime - file.LastWriteTimeUtc <= retention && total <= directoryCap) continue;
            try { var bytes = file.Length; file.Delete(); total -= bytes; }
            catch { /* Retention is best-effort; locked files can be retried next cleanup. */ }
        }
    }

    private static IReadOnlyDictionary<string, object?> NormalizeFields(IReadOnlyDictionary<string, object?>? fields)
    {
        var safe = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (fields is not null)
            foreach (var pair in fields) safe[pair.Key] = NormalizeValue(pair.Value);
        return safe;
    }

    private static object? NormalizeValue(object? value) => value switch
    {
        null => null,
        string text => text,
        bool boolean => boolean,
        double d when !double.IsFinite(d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        float f when !float.IsFinite(f) => f.ToString(System.Globalization.CultureInfo.InvariantCulture),
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => value,
        DateTime dateTime => dateTime.ToString("O"),
        DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O"),
        TimeSpan timeSpan => timeSpan.ToString(),
        _ => value.ToString()
    };
}
