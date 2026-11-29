using Wow.Infrastructure.Config;

namespace Wow.Infrastructure.Diagnostics;

public sealed record ReportPublicationStatus(int FailureCount, string? LastFailureType = null,
    int? LastFailureHResult = null, DateTimeOffset? LastFailureAtUtc = null);

/// <summary>Publishes a complete report atomically while recording recoverable write failures.</summary>
public sealed class ReportFilePublisher(TimeProvider? timeProvider = null)
{
    private readonly object _sync = new();
    private ReportPublicationStatus _status = new(0);

    public ReportPublicationStatus Status
    {
        get { lock (_sync) return _status; }
    }

    public async Task<bool> TryWriteAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        try
        {
            await AtomicJsonFile.WriteReportAsync(path, content, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lock (_sync)
                _status = new(_status.FailureCount + 1, error.GetType().Name, error.HResult,
                    (timeProvider ?? TimeProvider.System).GetUtcNow());
            return false;
        }
    }
}
