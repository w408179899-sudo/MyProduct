namespace Wow.Infrastructure.Vmm;

// Page boundaries may split a record. Read a straddling record on its own.
internal static class TablePages
{
    internal static int Batch(ulong address, int remaining, int stride, int prefix = 0)
    {
        var bytes = 4096 - (int)(address & 4095);
        var used = prefix == 0 ? stride : prefix;
        return Math.Min(remaining, bytes < used ? 1 : 1 + (bytes - used) / stride);
    }
    internal delegate bool Matches(ReadOnlySpan<byte> row);

    internal static byte[]? First(WowSkillMemory memory, ulong start, int count, int stride, int prefix, Matches matches,
        Dictionary<(ulong Address, int Size), byte[]>? samplePages = null)
    {
        Exception? failure = null;
        for (var index = 0; index < count;)
        {
            var address = start + (uint)(index * stride);
            var batch = Batch(address, count - index, stride, prefix);
            index += batch;
            byte[] block;
            var size = (batch - 1) * stride + prefix;
            try
            {
                if (samplePages?.TryGetValue((address, size), out var cached) == true) block = cached;
                else
                {
                    block = memory.Read(address, size);
                    samplePages?.Add((address, size), block);
                }
            }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
            {
                failure ??= error;
                continue;
            }
            for (var i = 0; i < batch; ++i)
            {
                var row = block.AsSpan(i * stride, prefix);
                if (matches(row)) return row.ToArray();
            }
        }
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return null;
    }

}

// Scoped to one observation. Inventory can request more GUIDs without scanning a page twice.
internal sealed class ObjectRowLookup(WowSkillMemory memory, ulong start, int count, bool items, CancellationToken token)
{
    internal readonly record struct Match(ulong Address, ReadOnlyMemory<byte> Row);
    private const int Stride = 32;
    private readonly Dictionary<Guid, Match> _index = [];
    private readonly HashSet<Guid> _duplicates = [];
    private int _next;
    private Exception? _failure;
    private MonsterSlotReadIssue? _issue;

    internal Match? Find(Guid id, bool retainOthers = false)
    {
        token.ThrowIfCancellationRequested();
        while (!_index.ContainsKey(id) && _next < count)
        {
            token.ThrowIfCancellationRequested();
            var offset = _next * Stride;
            var address = start + (uint)offset;
            var batch = TablePages.Batch(address, count - _next, Stride);
            _next += batch;
            byte[] data;
            try { data = memory.Read(address, batch * Stride); }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
            {
                token.ThrowIfCancellationRequested();
                _failure ??= error;
                var dma = error as WowDmaShortReadException;
                _issue = _issue == null
                    ? new("item_object_table_rows", 1, offset, batch * Stride, dma?.FreshBytes ?? dma?.CachedBytes, address)
                    : _issue with { IncompleteBlocks = _issue.IncompleteBlocks + 1 };
                continue;
            }
            for (var i = 0; i < data.Length; i += Stride)
            {
                var key = new Guid(data.AsSpan(i, 16));
                if (key == Guid.Empty || (!retainOthers && key != id) || (items && data[i + 15] >> 2 != 3)) continue;
                if (!_index.TryAdd(key, new(address + (uint)i, data.AsMemory(i, Stride)))) _duplicates.Add(key);
            }
        }
        if (_duplicates.Contains(id)) throw new InvalidDataException("场景对象表出现重复的目标。");
        if (_index.TryGetValue(id, out var found)) return found;
        if (items && _issue != null) throw new MonsterSlotReadException("物品对象表读取不完整，未能定位所需物品。", _issue);
        if (_failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(_failure);
        return null;
    }
}
