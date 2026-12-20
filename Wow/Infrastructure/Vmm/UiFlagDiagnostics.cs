using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowRecoveryUi
{
    internal const ulong FrameVisibilityOffset = 0x11C;

    private bool FrameShown(ulong native, string name, bool child = false) =>
        ReadUiFlag(native, new(name, Child: child ? native : 0), 2);

    private bool ButtonEnabled(ulong native, uint offset, byte mask, string name, bool child = false) =>
        ReadUiFlag(native, new(name, offset, child ? native : 0, Enabled: true), mask);

    private bool ReadUiFlag(ulong native, UiFlag key, byte mask)
    {
        var address = native + key.Offset;
        try
        {
            var value = (memory.Read(address, 1)[0] & mask) != 0;
            memory.UiDiagnostics?.Success(key, native, value);
            return value;
        }
        catch (WowDmaShortReadException error)
        {
            error.Data["panelFrame"] = key.Name;
            error.Data["panelStep"] = key.Enabled ? "enabled" : "visibility";
            DiagnoseFlag(key, address);
            throw;
        }
    }

    private void DiagnoseFlag(UiFlag key, ulong address) =>
        memory.UiDiagnostics?.Failure(key, address, key.Child != 0 ? null : () =>
        {
            var (_, globals) = ReadFrameScript();
            var frame = Get(globals, key.Name);
            return frame.Kind == TableType ? Native(Table(frame)) : 0UL;
        });
}

internal sealed partial class WowSkillReader
{
    internal IAppLogger? PanelLogger { get; init; }
}

// Child controls without a global name must not share history with other buttons in the same list.
internal readonly record struct UiFlag(string Name, ulong Offset = WowRecoveryUi.FrameVisibilityOffset,
    ulong Child = 0, bool Enabled = false)
{
    internal string EventPrefix => !Enabled && Name.StartsWith("ContainerFrame", StringComparison.Ordinal)
        ? "hunt.bag_visibility" : "ui.flag";
}

// Owned by one session and read policy. No diagnostic value is returned to the collector.
internal sealed class UiFlagDiagnostics(IAppLogger logger, uint processId, string source,
    Func<ulong, ulong> translate, Func<ulong, int> readByte, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<UiFlag, History> _frames = new();
    private readonly Queue<UiFlag> _children = new();

    private sealed class History
    {
        internal DateTimeOffset? LastSuccess;
        internal ulong Native;
        internal bool Shown;
        internal int Failures;
        internal DateTimeOffset FirstFailure;
        internal long LastProbe;
        internal ulong FailedAddress;
    }

    private History For(UiFlag key)
    {
        if (_frames.TryGetValue(key, out var history)) return history;
        if (key.Child != 0)
        {
            if (_children.Count >= 512) _frames.Remove(_children.Dequeue());
            _children.Enqueue(key);
        }
        _frames.Add(key, history = new());
        return history;
    }

    internal void Success(UiFlag key, ulong native, bool shown)
    {
        var h = For(key);
        var now = _clock.GetUtcNow();
        if (h.Failures > 0)
        {
            var fields = Fields(key, h);
            fields["recoveredAt"] = now;
            fields["recoveredNative"] = Hex(native);
            fields[key.Enabled ? "recoveredEnabled" : "recoveredShown"] = shown;
            fields["sameAddress"] = native + key.Offset == h.FailedAddress;
            Write(key.EventPrefix + ".recovered", fields);
            h.Failures = 0;
        }
        h.Native = native;
        h.Shown = shown;
        h.LastSuccess = now;
    }

    internal void Failure(UiFlag key, ulong address, Func<ulong>? resolveNative)
    {
        var h = For(key);
        var stamp = _clock.GetTimestamp();
        if (++h.Failures == 1) h.FirstFailure = _clock.GetUtcNow();
        else if (address == h.FailedAddress && _clock.GetElapsedTime(h.LastProbe, stamp) < TimeSpan.FromMinutes(1)) return;
        h.LastProbe = stamp;
        h.FailedAddress = address;
        var fields = Fields(key, h);
        var neighbor = address ^ 1UL; // Adjacent byte, always on the same page.
        fields["neighborAddress"] = Hex(neighbor);
        fields["translation"] = Probe(() => translate(address) is 0 or ulong.MaxValue ? "unavailable" : "mapped");
        fields["retryBytes"] = ByteCount(address);
        fields["neighborBytes"] = ByteCount(neighbor);
        fields["resolvedNative"] = resolveNative is null ? "not_global" : Probe(() =>
        {
            var current = resolveNative();
            if (current == 0) return "missing";
            var resolved = current + key.Offset;
            fields["resolvedSameAddress"] = resolved == address;
            fields["resolvedBytes"] = ByteCount(resolved);
            return Hex(current);
        });
        fields["probeMs"] = _clock.GetElapsedTime(stamp).TotalMilliseconds;
        Write(key.EventPrefix + ".failure", fields);
    }

    private Dictionary<string, object?> Fields(UiFlag key, History h) => new()
    {
        ["processId"] = processId, ["panelFrame"] = key.Name, ["readAddress"] = Hex(h.FailedAddress),
        ["source"] = source, ["panelStep"] = key.Enabled ? "enabled" : "visibility",
        ["fieldOffset"] = Hex(key.Offset), ["failedNative"] = Hex(h.FailedAddress - key.Offset),
        ["firstFailureAt"] = h.FirstFailure, ["failureCount"] = h.Failures,
        ["lastSuccessAt"] = h.LastSuccess, ["lastNative"] = h.LastSuccess.HasValue ? Hex(h.Native) : null,
        [key.Enabled ? "lastEnabled" : "lastShown"] = h.LastSuccess.HasValue ? h.Shown : null
    };

    private static string Hex(ulong address) => $"0x{address:X}";

    private object ByteCount(ulong address) => Probe(() =>
    {
        try { return readByte(address); }
        catch (WowDmaShortReadException error) { return error.FreshBytes ?? 0; }
    });

    private static object Probe(Func<object> probe)
    {
        try { return probe(); }
        catch (Exception error) when (error is not OperationCanceledException) { return error.GetType().Name; }
    }

    private void Write(string name, Dictionary<string, object?> fields)
    {
        try { logger.Info(name, fields); }
        catch (Exception error) when (error is not OperationCanceledException) { /* Preserve the original read result. */ }
    }
}
