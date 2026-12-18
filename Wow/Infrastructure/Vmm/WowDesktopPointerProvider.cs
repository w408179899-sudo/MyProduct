using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowDesktopPointerProvider(WowLoginWindows windows, IAppLogger logger) : IDisposable
{
    private readonly WowDesktopSnapshotChannel<DesktopSessionIdentity, CursorSnapshot> _pointer = new("desktop.pointer",
        windows.ReadIdentity, (_, _, _) => Task.FromResult(windows.ReadCursor()), logger);
    private readonly WowDesktopSnapshotChannel<DesktopSessionIdentity, DesktopForeground> _foreground = new("desktop.foreground",
        windows.ReadIdentity, (_, _, token) => Task.FromResult(new DesktopForeground(
            DesktopProcessIdentity.From(windows.ReadForeground(token)?.Owner))), logger);

    internal Task<CursorSnapshot> ReadAsync(CancellationToken token) => _pointer.ReadAsync(token);

    internal Task<bool> VerifyGameAsync(uint pid, CancellationToken token) =>
        _foreground.VerifyAsync(value => value.Owner.Pid == pid && value.Owner.Process != 0, token);

    internal async Task<bool> VerifyAsync(uint processId, ulong processIdentity, Rectangle bounds, CancellationToken token) =>
        await _foreground.VerifyAsync(foreground => foreground.Owner.Pid == processId &&
            foreground.Owner.Process == processIdentity, token).ConfigureAwait(false) &&
        await _pointer.VerifyAsync(pointer => bounds.Contains(pointer.Position), token).ConfigureAwait(false);

    public void Dispose()
    {
        _pointer.Dispose();
        _foreground.Dispose();
    }

    private sealed record DesktopForeground(DesktopProcessIdentity Owner);
}
