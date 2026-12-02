namespace Wow.Infrastructure.Vmm;

internal sealed class MonsterObjectSlots(byte[] slots, int stride, int chunkSize, bool[]? chunks = null)
{
    private readonly byte[] _slots = slots;
    internal bool Complete => chunks is null || chunks.All(read => read);

    internal ReadOnlySpan<byte> At(int offset) =>
        chunks is null || chunks[offset / chunkSize] ? _slots.AsSpan(offset, stride) : [];

    internal bool Matches(MonsterObjectSlots other) =>
        Complete && other.Complete && _slots.AsSpan().SequenceEqual(other._slots);

    internal static MonsterObjectSlots Read(int length, int stride, Func<int, int, byte[]> read, CancellationToken token)
    {
        var chunkSize = Math.Max(1, 4096 / stride) * stride;
        if (length == 0) return new([], stride, chunkSize);
        try { return new(ReadExact(0, length), stride, chunkSize); }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { }

        var data = new byte[length];
        var chunks = new bool[(length + chunkSize - 1) / chunkSize];
        for (var offset = 0; offset < length; offset += chunkSize)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var block = ReadExact(offset, Math.Min(chunkSize, length - offset));
                block.CopyTo(data, offset);
                chunks[offset / chunkSize] = true;
            }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { }
        }
        return new(data, stride, chunkSize, chunks);

        byte[] ReadExact(int offset, int size)
        {
            token.ThrowIfCancellationRequested();
            var bytes = read(offset, size);
            if (bytes.Length != size) throw new IOException("怪物槽位读取不完整。");
            return bytes;
        }
    }
}
