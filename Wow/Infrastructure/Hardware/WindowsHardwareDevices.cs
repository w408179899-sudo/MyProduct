using System.ComponentModel;
using System.Net;
using Hardware.Dma;
using Hardware.KmBox;
using Wow.Core.Hardware;
using Wow.Core.Localization;
using Wow.Infrastructure.Processes;

namespace Wow.Infrastructure.Hardware;

internal sealed class WindowsHardwareDevices(string? executable = null, DeviceProbeGuard? probeGuard = null,
    IProcessExitReconciler? exitReconciler = null) : IHardwareDevices
{
    private readonly DeviceProbeGuard _guard = probeGuard ?? new();
    private readonly IProcessExitReconciler _exitReconciler = exitReconciler ?? new WindowsProcessExitReconciler();

    public async Task<DmaDeviceList> DiscoverAsync(CancellationToken token)
    {
        var scan = Ft601Discovery.ScanAsync(token);
        var leases = _guard.ReadDmaOccupancyAsync(token);
        await Task.WhenAll(scan, leases).ConfigureAwait(false);
        var snapshot = await scan.ConfigureAwait(false);
        return new DmaDeviceList(snapshot.Devices.Select(x =>
            new DmaDeviceChoice(x.BindingKey, x.InstanceId, x.DisplayName, x.Location, x.CanBind, x.AliasKeys)).ToArray(),
            snapshot.Diagnostics) { Occupied = await leases.ConfigureAwait(false) };
    }

    public string NormalizeDmaReadEndpoint(string endpoint) => DmaReadEndpoint.Parse(endpoint).ToString();

    public KmBoxAddress NormalizeKmBoxAddress(KmBoxAddress address)
    {
        var value = CreateOptions(address).CloneAndValidate();
        return new KmBoxAddress(IPAddress.Parse(value.IpAddress).ToString(), value.Port, value.Mac);
    }

    public Task<ConnectionCheck> CheckDmaAsync(string endpoint, CancellationToken token) =>
        _guard.ForDmaAsync(endpoint, cancellation => RunDmaProbeAsync(endpoint, cancellation), token);

    public Task<ConnectionCheck> CheckKmBoxAsync(KmBoxAddress address, CancellationToken token) =>
        _guard.ForKmBoxAsync(address, async cancellation =>
        {
            var connected = await KmBoxNetDevice.ProbeConnectionAsync(CreateOptions(address), cancellation)
                .ConfigureAwait(false);
            return connected
                ? new ConnectionCheck(true, "KMBox 协议握手通过。")
                : new ConnectionCheck(false, "KMBox 未返回有效握手，请检查网线、IP、端口和 MAC。");
        }, token);

    private static KmBoxOptions CreateOptions(KmBoxAddress address) => new()
    {
        IpAddress = address.IpAddress,
        Port = address.Port,
        Mac = address.Mac
    };

    private async Task<ConnectionCheck> RunDmaProbeAsync(string endpoint, CancellationToken token)
    {
        var exe = executable ?? Path.Combine(AppContext.BaseDirectory, "WOWwow.Hardware.exe");
        var start = ChildProcess.StartInfo(exe, "--probe-ft601", endpoint);
        int exitCode;
        try
        {
            exitCode = await ChildProcess.RunAsync(start, TimeSpan.FromSeconds(6), token, _exitReconciler)
                .ConfigureAwait(false);
        }
        catch (Win32Exception error)
        {
            return new ConnectionCheck(false, UiText.Format("无法启动 FT601 探测进程（{0}）。", error.NativeErrorCode));
        }

        catch (TimeoutException) { return new ConnectionCheck(false, "FT601 驱动连通测试超时。"); }
        return exitCode switch
        {
            0 => new ConnectionCheck(true, "FT601 驱动通道打开并关闭成功。"),
            Ft601TransportProbe.LibraryUnavailable => new ConnectionCheck(false, "FTD3XX 驱动库缺失或不兼容。"),
            Ft601TransportProbe.CloseFailed => new ConnectionCheck(false, "FT601 通道打开成功，驱动关闭失败。"),
            Ft601TransportProbe.AlreadyOpen => new ConnectionCheck(false, "FT601 读取编号已被占用。"),
            _ => new ConnectionCheck(false, UiText.Format("无法打开 FT601 读取编号，驱动状态 {0}。", exitCode))
        };
    }
}
