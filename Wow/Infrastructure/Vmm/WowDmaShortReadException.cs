namespace Wow.Infrastructure.Vmm;

internal sealed class WowDmaShortReadException(string message, ulong address, int requestedBytes,
    int? freshBytes, int? cachedBytes, string? operation = null, uint? processId = null) : IOException(message)
{
    internal ulong Address { get; } = address;
    internal int RequestedBytes { get; } = requestedBytes;
    internal int? FreshBytes { get; } = freshBytes;
    internal int? CachedBytes { get; } = cachedBytes;
    internal string? Operation { get; } = operation;
    internal uint? ProcessId { get; } = processId;
}
