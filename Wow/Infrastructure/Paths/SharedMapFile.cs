using System.IO.MemoryMappedFiles;

namespace Wow.Infrastructure.Paths;

// File-backed read-only views of the same file use the same physical pages on Windows.
// The OS can reclaim cold pages without copying this map into each account's managed heap.
internal sealed class SharedMapFile : IDisposable
{
    private readonly MemoryMappedViewAccessor _view;
    internal long Length { get; }

    public SharedMapFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Length = stream.Length;
        if (Length <= 0) throw new InvalidDataException($"共享地图为空 {path}");
        using var file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, leaveOpen: true);
        _view = file.CreateViewAccessor(0, Length, MemoryMappedFileAccess.Read);
    }

    public void Dispose() => _view.Dispose();

    // The caller retains the file (or SharedTile) until it finishes consuming the span.
    internal unsafe ReadOnlySpan<byte> Slice(long offset, int length)
    {
        ObjectDisposedException.ThrowIf(!_view.CanRead, this);
        if (offset < 0 || length < 0 || offset > Length - length)
            throw new InvalidDataException("共享地图区块越界。");
        return new ReadOnlySpan<byte>((byte*)_view.SafeMemoryMappedViewHandle.DangerousGetHandle() +
            _view.PointerOffset + offset, length);
    }
}

internal enum SharedLayer { Normal, Detailed, Collision, Surface }

internal readonly struct SharedTile(SharedMapFile owner, long offset, int length)
{
    internal ReadOnlySpan<byte> Data => owner.Slice(offset, length);
    internal SharedMapFile Owner => owner;
}
