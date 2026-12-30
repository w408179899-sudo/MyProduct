using Vmmsharp;

namespace Wow.Infrastructure.Vmm;

// A hint only. Each capture checks the current table, GUID and object identity.
internal sealed class LocalPlayerSlot
{
    private sealed record Hint(ulong Table, ulong Rows, Guid Player, int Index);
    private Hint? _hint;

    internal (ulong Address, byte[] Row) Locate(ulong table, ulong rows, int count, Guid player,
        Func<ulong, int, byte[]> read, CancellationToken token, int stride = 32, int guidOffset = 0)
    {
        token.ThrowIfCancellationRequested();
        if (player == Guid.Empty || stride < 16 || guidOffset < 0 || guidOffset > stride - 16)
            throw new InvalidDataException("角色标识或槽位布局无效。");
        var hint = _hint;
        Exception? failure = null;
        if (hint != null && hint.Table == table && hint.Rows == rows && hint.Player == player && hint.Index < count)
        {
            var address = rows + (uint)(hint.Index * stride);
            var row = TryRead(address, stride);
            if (row != null && new Guid(row.AsSpan(guidOffset, 16)) == player)
                return (address, row);
        }

        // Keep rows whole even when the start of the table is not page aligned.
        for (var index = 0; index < count;)
        {
            token.ThrowIfCancellationRequested();
            var address = rows + (uint)(index * stride);
            var batch = TablePages.Batch(address, count - index, stride);
            var block = TryRead(address, batch * stride);
            if (block != null)
            {
                for (var i = 0; i < batch; i++)
                {
                    var row = block.AsSpan(i * stride, stride);
                    if (new Guid(row.Slice(guidOffset, 16)) != player) continue;
                    _hint = new(table, rows, player, index + i);
                    return (address + (uint)(i * stride), row.ToArray());
                }
            }
            index += batch;
        }
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        throw new InvalidDataException("角色表暂未包含当前角色。");

        byte[]? TryRead(ulong address, int size)
        {
            try
            {
                var data = read(address, size);
                if (data.Length == size) return data;
                throw new WowDmaShortReadException("角色槽位数据不完整。", address, size, data.Length, null, "LocalPlayerSlot");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or VmmException)
            {
                failure ??= error;
                return null;
            }
        }
    }
}
