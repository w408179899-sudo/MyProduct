using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Hardware.KmBox;

const uint Connect = 0xAF3C2828;
(string Name, Func<Task> Test)[] tests =
[
    ("Handshake sends one Connect packet and no input on close", () => RoundTrip(true, request => request)),
    ("Mismatched sequence is rejected", () => RoundTrip(false, request =>
    {
        request[8] ^= 1;
        return request;
    })),
    ("Malformed reply is rejected", () => RoundTrip(false, _ => [0, 1, 2])),
    ("No reply is a timeout", () => RoundTrip(false, _ => null)),
    ("Cancellation closes the probe", VerifyCancel),
    ("IPv4, port, and MAC validation", VerifyOptions),
    ("Timed curve sends one move with both relative control points", VerifyCurvePacket)
];
foreach (var (name, test) in tests)
{
    await test();
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"{tests.Length}/{tests.Length} passed");

static KmBoxOptions Options(UdpClient server) => new()
{
    IpAddress = "127.0.0.1", Port = ((IPEndPoint)server.Client.LocalEndPoint!).Port,
    Mac = "12:34-ab:cd", ReceiveTimeoutMs = 300
};

static async Task RoundTrip(bool success, Func<byte[], byte[]?> response)
{
    using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    var probe = KmBoxNetDevice.ProbeConnectionAsync(Options(server), deadline.Token);
    var request = await server.ReceiveAsync(deadline.Token);
    Require(request.Buffer.Length == 16
        && BinaryPrimitives.ReadUInt32LittleEndian(request.Buffer) == 0x1234ABCD
        && BinaryPrimitives.ReadUInt32LittleEndian(request.Buffer.AsSpan(12)) == Connect);
    var reply = response(request.Buffer);
    if (reply is not null)
        await server.SendAsync(reply.AsMemory(), request.RemoteEndPoint, deadline.Token);
    Require(await probe == success);
    using var verifyQuiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    try { _ = await server.ReceiveAsync(verifyQuiet.Token); }
    catch (OperationCanceledException) when (verifyQuiet.IsCancellationRequested) { return; }
    throw new InvalidOperationException("Unexpected packet after handshake on connect-only path.");
}

static async Task VerifyCancel()
{
    using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    using var cancel = new CancellationTokenSource();
    var probe = KmBoxNetDevice.ProbeConnectionAsync(Options(server), cancel.Token);
    _ = await server.ReceiveAsync(deadline.Token);
    cancel.Cancel();
    try { _ = await probe.WaitAsync(deadline.Token); }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested && !deadline.IsCancellationRequested) { return; }
    throw new InvalidOperationException("Probe did not cancel.");
}

static async Task VerifyCurvePacket()
{
    using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    using var device = new KmBoxNetDevice(Options(server));
    var connect = device.ConnectAsync(deadline.Token);
    var handshake = await server.ReceiveAsync(deadline.Token);
    await server.SendAsync(handshake.Buffer.AsMemory(), handshake.RemoteEndPoint, deadline.Token);
    Require(await connect);

    var move = device.MoveMouseCurveAsync(220, -85, 280, 25, 14, 197, -65, deadline.Token);
    var request = await server.ReceiveAsync(deadline.Token);
    const uint mouseCurve = 0xa238455a;
    Require(request.Buffer.Length == 72 && BinaryPrimitives.ReadUInt32LittleEndian(request.Buffer.AsSpan(12)) == mouseCurve);
    Require(Read(4) == 280 && Read(16) == 0 && Read(20) == 220 && Read(24) == -85 && Read(28) == 0 &&
        Read(32) == 25 && Read(36) == 14 && Read(40) == 197 && Read(44) == -65);
    await server.SendAsync(request.Buffer.AsMemory(), request.RemoteEndPoint, deadline.Token);
    await move;

    var disconnect = device.DisconnectAsync();
    for (var i = 0; i < 2; i++)
    {
        var release = await server.ReceiveAsync(deadline.Token);
        await server.SendAsync(release.Buffer.AsMemory(), release.RemoteEndPoint, deadline.Token);
    }
    await disconnect;

    int Read(int offset) => BinaryPrimitives.ReadInt32LittleEndian(request.Buffer.AsSpan(offset));
}

static Task VerifyOptions()
{
    using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    Require(Options(server).CloneAndValidate().Mac == "1234ABCD");
    CheckInvalid(x => x.IpAddress = "::1");
    CheckInvalid(x => x.Port = 65536);
    CheckInvalid(x => x.Mac = "1234ABCQ");
    return Task.CompletedTask;

    void CheckInvalid(Action<KmBoxOptions> change)
    {
        var options = Options(server);
        change(options);
        try { _ = options.CloneAndValidate(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Unsupported KMBox options were accepted.");
    }
}

static void Require(bool value)
{
    if (!value)
        throw new InvalidOperationException("Assertion failed.");
}
