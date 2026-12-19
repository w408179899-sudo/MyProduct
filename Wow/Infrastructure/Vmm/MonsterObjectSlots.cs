namespace Wow.Infrastructure.Vmm;

internal sealed record MonsterSlotReadIssue(string Pass, int IncompleteBlocks, int ByteOffset, int RequestedBytes,
    int? ReturnedBytes, ulong? Address = null);

internal sealed class MonsterSlotReadException(string message, MonsterSlotReadIssue issue) : IOException(message)
{
    internal MonsterSlotReadIssue Issue { get; } = issue;
}

internal sealed class MonsterObjectSlots(byte[] slots, int stride, int chunkSize, bool[]? chunks = null,
    (int Offset, int Requested, int? Returned)? firstFailure = null, int chunkOffset = 0)
{
    private readonly byte[] _slots = slots;
    internal bool Complete => chunks is null || chunks.All(read => read);

    internal MonsterSlotReadIssue? ReadIssue(string pass, ulong? tableAddress = null) => firstFailure is { } failure
        ? new(pass, chunks!.Count(read => !read), failure.Offset, failure.Requested, failure.Returned,
            tableAddress + (uint)failure.Offset)
        : null;

    internal ReadOnlySpan<byte> At(int offset) =>
        chunks is null || chunks[(chunkOffset + offset) / chunkSize] ? _slots.AsSpan(offset, stride) : [];

    internal bool Matches(MonsterObjectSlots other) =>
        Complete && other.Complete && _slots.AsSpan().SequenceEqual(other._slots);

    internal static MonsterObjectSlots Read(int length, int stride, Func<int, int, byte[]> read, CancellationToken token,
        ulong tableAddress = 0)
    {
        var chunkSize = Math.Max(1, 4096 / stride) * stride;
        if (length == 0) return new([], stride, chunkSize);
        try { return new(ReadExact(0, length), stride, chunkSize); }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { }

        // Keep whole rows together. A short final page must not invalidate the preceding page's rows.
        var chunkOffset = (int)(tableAddress % (uint)chunkSize) / stride * stride;
        var data = new byte[length];
        var chunks = new bool[(chunkOffset + length + chunkSize - 1) / chunkSize];
        (int Offset, int Requested, int? Returned)? firstFailure = null;
        for (var offset = 0; offset < length;)
        {
            token.ThrowIfCancellationRequested();
            var size = Math.Min(offset == 0 ? chunkSize - chunkOffset : chunkSize, length - offset);
            try
            {
                var block = ReadExact(offset, size);
                block.CopyTo(data, offset);
                chunks[(chunkOffset + offset) / chunkSize] = true;
            }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
            {
                var shortRead = error as WowDmaShortReadException;
                firstFailure ??= (offset, size, shortRead?.FreshBytes ?? shortRead?.CachedBytes);
            }
            offset += size;
        }
        return new(data, stride, chunkSize, chunks, firstFailure, chunkOffset);

        byte[] ReadExact(int offset, int size)
        {
            token.ThrowIfCancellationRequested();
            var bytes = read(offset, size);
            if (bytes.Length != size)
                throw new WowDmaShortReadException("怪物槽位读取不完整。", 0, size, null, bytes.Length);
            return bytes;
        }
    }
}
