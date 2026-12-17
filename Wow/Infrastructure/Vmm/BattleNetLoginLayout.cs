using System.Drawing;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Infrastructure.Vmm;

internal sealed record BattleNetLaunchButton(uint Window, Rectangle PlayButton);

internal static class BattleNetLoginLayout
{
    private const uint ImageTimestamp18074 = 0x6B108942;
    private const uint ImageTimestamp18107 = 0x6B18C005;
    private const uint ImageSize = 0xF8000;
    private static readonly Size MaximizedClient = new(1282, 680);

    internal static BattleNetLaunchButton? Read(byte[]? header, IReadOnlyList<LoginWindow> windows)
    {
        var window = SelectWindow(windows);
        return window is not null && MatchesImage(header) ? Button(window) : null;
    }

    internal static bool MatchesImage(byte[]? header)
    {
        if (header is not { Length: 0x400 } || !header.AsSpan(0, 2).SequenceEqual("MZ"u8)) return false;
        int pe = ReadInt32LittleEndian(header.AsSpan(0x3C));
        return pe is >= 0x40 and <= 0x3A8 && header.AsSpan(pe, 4).SequenceEqual("PE\0\0"u8) &&
            ReadUInt32LittleEndian(header.AsSpan(pe + 8)) is (ImageTimestamp18074 or ImageTimestamp18107) &&
            ReadUInt32LittleEndian(header.AsSpan(pe + 80)) == ImageSize;
    }

    internal static LoginWindow? SelectWindow(IReadOnlyList<LoginWindow> windows)
    {
        var shown = windows.Where(candidate => candidate.UsableTopLevel).ToArray();
        if (shown.Length != 1) return null;
        var selected = shown[0];
        // A paged-out title is distinct from a readable empty or different title.
        if (selected.Title is null)
            return selected is { Handle: > 0, Style: 0x17CF0000 } &&
                selected.Client == new Rectangle(-1, -1, 1282, 680) ? selected : null;
        return selected.Title is "战网" or "Battle.net" && selected.Client.Size == MaximizedClient ? selected : null;
    }

    internal static BattleNetLaunchButton? Button(LoginWindow window)
    {
        // Restrict clicks to the inside of the left-hand play control of the verified layout.
        var bounds = new Rectangle(window.Client.Left + 64, window.Client.Bottom - 112, 176, 36);
        return WowLoginWindows.DesktopBounds.Contains(bounds) ? new(window.Handle, bounds) : null;
    }
}
