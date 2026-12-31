using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net;
using Wow.Core.Input;
using Wow.Infrastructure.Input;

namespace Wow.Tests;

internal static class KmBoxColdResetTests
{
    public static Task BoundedNormalTimingAsync()
    {
        Verify(InputTiming.MouseHold, 45, 5);
        Verify(InputTiming.ExitMouseHold, 110, 15);
        Verify(InputTiming.ExitEscapeHold, 75, 12.5);
        Verify(InputTiming.DiscardDragLead, 120, 15);
        Verify(InputTiming.Combat, 85, 20);
        Verify(InputTiming.Care, 105, 25);
        Verify(InputTiming.Tab, 90, 20);
        Verify(InputTiming.Interaction, 100, 25);
        Verify(InputTiming.Step, 65, 15);
        Verify(InputTiming.Jump, 110, 25);
        Verify(InputTiming.Chord, 80, 15);
        Verify(InputTiming.ModifierLead, 55, 12.5);
        Verify(InputTiming.ModifierTail, 42.5, 11.25);
        Verify(InputTiming.TabInterval, 280, 60);
        Verify(InputTiming.TabRetry, 400, 25);
        Verify(InputTiming.SelectionVetoRetry, 900, 50);
        Verify(InputTiming.MerchantSelection, 400, 25);
        Verify(InputTiming.AuctionKeyGap, 120, 20);
        Verify(InputTiming.AuctionWheelGap, 40, 7.5);
        Verify(InputTiming.AuctionScrollSettle, 100, 15);
        Verify(InputTiming.AuctionRetry, 300, 25);
        Verify(InputTiming.TaxiJumpGap, 1100, 50);
        Verify(InputTiming.TaxiRetry, 2150, 75);
        Verify(InputTiming.TaxiSettle, 400, 50);
        Verify(InputTiming.SkillSwitch, 200, 30);
        Verify(InputTiming.PanelInterval, 320, 70);
        Verify(InputTiming.Poll, 80, 5);
        Verify(InputTiming.Retry, 175, 30);
        var options = new KmBoxNetKeyboardInputOptions
            { IpAddress = "127.0.0.1", Port = 1234, Mac = "12345678", TypeKeyDelayMs = 95 };
        var copy = options.ToKmBoxOptions().CloneAndValidate();
        var text = copy.TypeKeyDelaySelector!;
        Verify(() => TimeSpan.FromMilliseconds(text(copy.TypeKeyDelayMs)), 95, 20);
        Verify(() => TimeSpan.FromMilliseconds(copy.TypeKeyIntervalSelector!(95)), 190, 45);
        Require(text(0) == 0 && text(1) == 1 && text(int.MaxValue) > 0, "text delay limits");
        return Task.CompletedTask;

        static void Verify(Func<TimeSpan> draw, double center, double sigma)
        {
            var samples = Enumerable.Range(0, 20000).Select(_ => draw().TotalMilliseconds).ToArray();
            Require(samples.All(x => Math.Abs(x - center) <= 2 * sigma), $"bounds at {center}");
            Require(Math.Abs(samples.Average() - center) < 0.05 * sigma, $"mean at {center}");
            var variance = samples.Average(x => Math.Pow((x - center) / sigma, 2));
            Require(variance is > 0.70 and < 0.95, $"truncated normal spread at {center}");
        }
    }

    public static async Task TextSamplesEveryCharacterAsync()
    {
        await using var peer = new LoopbackPeer();
        var options = new KmBoxNetKeyboardInputOptions
            { IpAddress = "127.0.0.1", Port = peer.Port, Mac = "12345678", TypeKeyDelayMs = 95 }.ToKmBoxOptions();
        var sample = options.TypeKeyDelaySelector!;
        var holds = new List<int>();
        var intervals = 0;
        options.TypeKeyIntervalSelector = center => { intervals++; return InputTiming.TextInterval(center); };
        options.TypeKeyDelaySelector = center =>
        {
            var hold = sample(center);
            holds.Add(hold);
            return hold;
        };
        using var device = new Hardware.KmBox.KmBoxNetDevice(options);
        Require(await device.ConnectAsync(), "loopback text connection");
        await device.TypeTextAsync("abc");
        Require(intervals == 2 && holds.Count == 3 && holds.All(ms => ms is >= 55 and <= 135) && !peer.KeyboardHeld,
            "one bounded hold per character, followed by release");
    }

    private sealed class CadenceClock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    public static async Task CadenceCountsHoldAndRecheckAsync()
    {
        var clock = new CadenceClock();
        var samples = 0;
        var tabs = new InputCadence(() => { samples++; return TimeSpan.FromMilliseconds(280); }, clock);
        var panels = new InputCadence(InputTiming.PanelInterval, clock);
        Require(tabs.Remaining == TimeSpan.Zero, "first selection is immediate");
        tabs.MarkPress();
        clock.Now = 90;
        Require(tabs.Remaining.TotalMilliseconds == 190 && panels.Remaining == TimeSpan.Zero,
            "hold counts toward the gap and does not block other actions");
        clock.Now = 230;
        Require(tabs.Remaining.TotalMilliseconds == 50 && samples == 1, "do not redraw on a recheck");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { await tabs.WaitAsync(stop.Token); throw new InvalidOperationException("wait did not cancel"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        clock.Now = 300;
        Require(tabs.Remaining == TimeSpan.Zero, "no extra delay after a slow snapshot");
    }

#if WOW_LOCAL_AUCTION
    public static async Task AuctionKeyRepeatAsync()
    {
        var rng = new Random(43);
        var periods = Enumerable.Range(0, 10000).Select(_ => Wow.Infrastructure.Vmm.DmaMerchantSale.PurchasePeriodMs(rng)).ToArray();
        Require(periods.All(x => x is >= 16 and <= 30) && periods.Average() is > 22.8 and < 23.2 &&
            periods.Distinct().Count() >= 12, "bounded normal key repeat");
        foreach (var target in new[] { 10, 50, 200 })
        {
            var samples = Enumerable.Range(0, 5000).Select(_ =>
                Wow.Infrastructure.Vmm.DmaMerchantSale.PurchasePeriodMs(rng, target)).ToArray();
            Require(samples.All(x => x >= 7 && Math.Abs(x - target) <= 7) &&
                Math.Abs(samples.Average() - target) < .25, "adjustable repeat interval");
        }
        foreach (var key in new[] { "D2", "Ctrl+D1" })
        {
            await using var peer = new LoopbackPeer();
            using var input = CreateInput(peer, repeat: true);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var releases = 0;
            var progress = new Wow.Core.Accounts.AuctionScanProgress(new Progress<string>());
            var changed = new System.Diagnostics.Stopwatch();
            peer.ShouldReply = command =>
            {
                if (command != KeyboardAll || peer.KeyboardHeld) return true;
                if (++releases == 10 && key == "Ctrl+D1")
                {
                    progress.LiveIntervalMs = 60;
                    changed.Start();
                }
                if (releases == 20) stop.Cancel();
                return true;
            };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await Wow.Infrastructure.Vmm.DmaMerchantSale.RepeatPurchaseKeyAsync(input, key, progress, stop.Token);
                throw new InvalidOperationException("repeat did not cancel");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Require(progress.KeyCount is 19 or 20, "count only completed sends, including sub-second runs");
            Require(releases == 20 && !peer.KeyboardHeld && peer.Packets.All(p => Command(p) != MouseButton), "stop releases purchase hotkey");
            if (changed.IsRunning)
            {
                Require(changed.Elapsed.TotalMilliseconds >= 490, "running repeat must adopt the longer interval");
                Console.WriteLine($"Auction key {key} after adjustment {changed.Elapsed.TotalMilliseconds / 10:F1} ms");
            }
            else Console.WriteLine($"Auction key {key} loopback mean {clock.Elapsed.TotalMilliseconds / 20:F1} ms");
        }
    }
#endif

    public static async Task ChordReleaseAndCancellationAsync()
    {
        await using var peer = new LoopbackPeer();
        using var input = CreateInput(peer);
        Require((await input.PressKeyAsync("Ctrl+D1", TimeSpan.Zero)).Success, "chord acknowledged");
        var reports = peer.Packets.Where(p => Command(p) == KeyboardAll).TakeLast(4).ToArray();
        Require(reports.Length == 4 && !IsNeutral(reports[0]) && !IsNeutral(reports[1]) &&
            reports[0].AsSpan(16).SequenceEqual(reports[2].AsSpan(16)) &&
            !reports[0].AsSpan(16).SequenceEqual(reports[1].AsSpan(16)) && IsNeutral(reports[3]),
            "modifier, chord, modifier, neutral");
        using var stop = new CancellationTokenSource();
        peer.ShouldReply = command =>
        {
            if (command == KeyboardAll && peer.KeyboardHeld) stop.Cancel();
            return true;
        };
        try
        {
            await input.PressKeyAsync("Shift+B", TimeSpan.Zero, stop.Token);
            throw new InvalidOperationException("chord did not cancel");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(!peer.KeyboardHeld, "cancelling before the primary press releases modifiers");
    }

    private const uint Connect = 0xaf3c2828;
    private const uint MouseButton = 0x9823ae8d;
    private const uint KeyboardAll = 0x123c2c2f;

    public static async Task ColdStartClearsInheritedInputAsync()
    {
        await using var peer = new LoopbackPeer();
        using var input = CreateInput(peer);
        var result = await input.ReleaseAllAsync();
        Require(result.Success, "fresh input reset succeeds after a real loopback handshake");
        AssertReset(peer.Packets.ToArray());
        Require(!peer.MouseHeld && !peer.KeyboardHeld,
            "fresh worker clears simulated input held by a killed predecessor before any business action");

        Require((await input.ReleaseAllAsync()).Success, "repeated reset remains safe");
        var packets = peer.Packets.ToArray();
        Require(packets.Count(packet => Command(packet) == Connect) == 1, "connected reset does not re-handshake");
        Require(packets.Length == 5 && packets.Skip(3).All(IsNeutral), "repeated reset sends only neutral input");
    }

    public static async Task HandshakeFailureCanRetryAsync()
    {
        await using var peer = new LoopbackPeer { ShouldReply = command => command != Connect };
        using var input = CreateInput(peer);
        var result = await input.ReleaseAllAsync();
        Require(!result.Success && result.Error?.Contains("connect failed", StringComparison.OrdinalIgnoreCase) == true,
            "unanswered handshake fails reset rather than falsely reporting neutral input");
        Require(peer.Packets.Count == 1 && peer.MouseHeld && peer.KeyboardHeld,
            "failed handshake sends no keyboard or mouse packet");

        peer.ShouldReply = _ => true;
        Require((await input.ReleaseAllAsync()).Success, "failed connection can be retried");
        AssertReset(peer.Packets.Skip(1).ToArray());
        Require(!peer.MouseHeld && !peer.KeyboardHeld, "retry clears inherited state");
    }

    public static async Task CancellationDoesNotReportSuccessAsync()
    {
        await using var peer = new LoopbackPeer { ShouldReply = command => command != Connect };
        using var input = CreateInput(peer, receiveTimeoutMs: 5000);
        using var cancellation = new CancellationTokenSource();
        var resetting = input.ReleaseAllAsync(cancellation.Token);
        await peer.FirstPacket.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        try { await resetting; throw new InvalidOperationException("cancelled reset must not return success"); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        Require(peer.Packets.Count == 1 && peer.MouseHeld && peer.KeyboardHeld,
            "cancelled handshake does not send input or pretend it released inherited state");

        peer.ShouldReply = _ => true;
        Require((await input.ReleaseAllAsync()).Success, "cancelled connection releases its locks and can retry");
        AssertReset(peer.Packets.Skip(1).ToArray());
    }

    public static async Task ReleaseFailureReconnectsAsync()
    {
        await using var peer = new LoopbackPeer { ShouldReply = command => command != MouseButton };
        using var input = CreateInput(peer);
        var result = await input.ReleaseAllAsync();
        Require(!result.Success && result.Error?.Contains("release all failed", StringComparison.OrdinalIgnoreCase) == true,
            "missing neutral-input acknowledgement reports a release failure");
        var failed = peer.Packets.ToArray();
        Require(failed.Length == 2 && Command(failed[0]) == Connect && IsNeutral(failed[1]),
            "failed reset performs only handshake and neutral mouse input");
        Require(peer.KeyboardHeld, "keyboard release remains unconfirmed when mouse acknowledgement fails");

        peer.ShouldReply = _ => true;
        Require((await input.ReleaseAllAsync()).Success, "release failure reconnects before retrying neutral input");
        AssertReset(peer.Packets.Skip(2).ToArray());
        Require(!peer.MouseHeld && !peer.KeyboardHeld, "retry resets both device states");
    }

    public static async Task KeyboardFailureReportsMissingReplyAsync()
    {
        await using var peer = new LoopbackPeer();
        using var input = CreateInput(peer, receiveTimeoutMs: 140);
        Require((await input.ConnectAsync()).Success, "loopback handshake completes before the keyboard failure");
        peer.ShouldReply = command => command != KeyboardAll;
        var result = await input.PressKeyAsync("Tab", TimeSpan.FromMilliseconds(45));
        Require(!result.Success && peer.Packets.Any(packet => Command(packet) == KeyboardAll && !IsNeutral(packet)) &&
            result.Error?.Contains("KMBox key code down failed", StringComparison.Ordinal) == true &&
            result.Error.Contains("KMBox UDP receive timed out", StringComparison.Ordinal),
            "a sent keyboard packet with no reply retains the key-down stage and the UDP timeout");
        peer.ShouldReply = _ => true;
        Require((await input.PressKeyAsync("Tab", TimeSpan.Zero)).Success, "a subsequent acknowledged tap succeeds");
    }

    private static KmBoxNetKeyboardInput CreateInput(LoopbackPeer peer, int receiveTimeoutMs = 1000, bool repeat = false) => new(new KmBoxNetKeyboardInputOptions
    {
        IpAddress = IPAddress.Loopback.ToString(), Port = peer.Port, Mac = "12345678",
        SendTimeoutMs = 1000, ReceiveTimeoutMs = receiveTimeoutMs, CommandTimeoutMs = 1000
    }) { RepeatChord = repeat };

    private static void AssertReset(byte[][] packets)
    {
        Require(packets.Length == 3, "reset sends exactly handshake, neutral mouse and neutral keyboard");
        Require(Command(packets[0]) == Connect && packets[0].Length == 16, "first packet is handshake only");
        Require(Command(packets[1]) == MouseButton && packets[1].Length == 72 && IsNeutral(packets[1]),
            "mouse reset clears all buttons, movement and wheel fields");
        Require(Command(packets[2]) == KeyboardAll && packets[2].Length == 28 && IsNeutral(packets[2]),
            "keyboard reset clears modifiers and every held key");
    }

    private static uint Command(byte[] packet) => BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(12, 4));
    private static bool IsNeutral(byte[] packet) => packet.Length > 16 &&
        Command(packet) is MouseButton or KeyboardAll && packet.Skip(16).All(value => value == 0);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    // Real UDP transport, bound exclusively to loopback; the peer starts with predecessor input held.
    private sealed class LoopbackPeer : IAsyncDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _receiving;
        private Func<uint, bool> _shouldReply = _ => true;
        public ConcurrentQueue<byte[]> Packets { get; } = new();
        public TaskCompletionSource FirstPacket { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool MouseHeld { get; private set; } = true;
        public bool KeyboardHeld { get; private set; } = true;
        public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        public Func<uint, bool> ShouldReply { set => Volatile.Write(ref _shouldReply, value); }

        public LoopbackPeer() => _receiving = ReceiveAsync();

        private async Task ReceiveAsync()
        {
            try
            {
                while (true)
                {
                    var received = await _udp.ReceiveAsync(_lifetime.Token);
                    var packet = received.Buffer;
                    var command = Command(packet);
                    if (command == MouseButton) MouseHeld = !IsNeutral(packet);
                    if (command == KeyboardAll) KeyboardHeld = !IsNeutral(packet);
                    Packets.Enqueue(packet);
                    FirstPacket.TrySetResult();
                    if (Volatile.Read(ref _shouldReply)(command))
                        await _udp.SendAsync(packet.AsMemory(0, 16), received.RemoteEndPoint, _lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            try { await _receiving; }
            finally { _udp.Dispose(); _lifetime.Dispose(); }
        }
    }
}
