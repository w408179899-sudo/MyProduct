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

    internal async Task ValidateWorkerDmaAsync(HardwareProfile binding, CancellationToken token)
    {
        var discovery = await DiscoverAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        ValidateWorkerDma(binding, discovery, Ft601TransportProbe.ListDriverIndices);
    }

    internal static void ValidateWorkerDma(HardwareProfile binding, DmaDeviceList discovery,
        Func<IReadOnlyList<Ft601DriverIndex>> listDriverIndices)
    {
        var endpoint = DmaReadEndpoint.Parse(binding.DmaReadEndpoint);
        var devicesAtBinding = discovery.Devices.Where(device => device.Matches(binding.DmaBindingKey)).ToArray();
        if (devicesAtBinding.Length == 0)
            throw new InvalidOperationException(UiText.Format(
                "未检测到账号绑定的 DMA 设备（读取编号 {0}）。请接回原设备，在「设备/角色」测试连接。", endpoint.Index));
        if (devicesAtBinding.Length != 1 || !devicesAtBinding[0].CanBind ||
            !devicesAtBinding[0].InstanceId.Equals(binding.DmaInstanceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(UiText.Format(
                "账号绑定的 DMA 设备已变化（读取编号 {0}）。请在「设备/角色」重新选择设备并测试连接。", endpoint.Index));
        var occupied = UiText.Format("DMA 读取编号 {0} 正在使用。请停止占用该设备的任务后重试。", endpoint.Index);
        if (discovery.IsBindingOccupied(binding.DmaBindingKey, binding.DmaInstanceId) ||
            discovery.IsReadEndpointOccupied(binding.DmaReadEndpoint))
            throw new InvalidOperationException(occupied);

        Ft601DriverIndex? channel;
        try { channel = listDriverIndices().SingleOrDefault(item => item.Index == endpoint.Index); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException(UiText.Get("FTD3XX 驱动库缺失或不兼容。"), error);
        }
        catch (IOException error)
        {
            throw new InvalidOperationException(UiText.Get("无法读取 DMA 设备编号。请检查 FTD3XX 驱动，在「设备/角色」测试连接。"), error);
        }
        if (channel is null)
            throw new InvalidOperationException(UiText.Format(
                "已检测到绑定的 DMA 设备，但读取编号 {0} 不可用。请在「设备/角色」刷新并核对编号。", endpoint.Index));
        if (channel.Opened) throw new InvalidOperationException(occupied);
    }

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
