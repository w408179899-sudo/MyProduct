using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wow.Core.Hardware;

namespace Wow.Infrastructure.Hardware;

/// <summary>Coordinates manual probes with the existing Roadhog workers on this workstation.</summary>
internal sealed class DeviceProbeGuard
{
    private const string DmaMutexName = @"Local\Roadhog.DeviceLeaseStore";
    private static readonly JsonSerializerOptions LeaseOptions = new(JsonSerializerDefaults.Web);
    private readonly string _leasePath;
    private readonly string _dmaMutexName;
    private readonly bool _sharedRoadhogLocks;
    private int _activeDmaLease;

    public DeviceProbeGuard(string? leasePath = null, string? dmaMutexName = null, bool sharedRoadhogLocks = true)
    {
        _sharedRoadhogLocks = sharedRoadhogLocks;
        _leasePath = leasePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            sharedRoadhogLocks ? "Roadhog" : "WOWwow", "device-leases.json");
        _dmaMutexName = dmaMutexName ?? (sharedRoadhogLocks ? DmaMutexName : DeviceLeaseStore.MutexNameFor(_leasePath));
    }

    public Task<ConnectionCheck> ForDmaAsync(
        string endpoint, Func<CancellationToken, Task<ConnectionCheck>> probe, CancellationToken token) =>
        GuardDmaAsync(endpoint, probe, error => new ConnectionCheck(false, error), token);

    public Task<T> ReadDmaExclusiveAsync<T>(
        string endpoint, Func<CancellationToken, Task<T>> read, CancellationToken token) =>
        GuardDmaAsync(endpoint, read, error => throw new InvalidOperationException(error), token);

    public Task<T> ReadDmaExclusiveAsync<T>(
        HardwareProfile binding, Func<CancellationToken, Task<T>> read, CancellationToken token) =>
        GuardDmaAsync(binding.DmaReadEndpoint, read, error => throw new InvalidOperationException(error), token, binding);

    public async Task<T> UseDmaLeaseAsync<T>(HardwareProfile binding, string clientRoot,
        Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _activeDmaLease, 1, 0) != 0)
            throw new InvalidOperationException("本程序已有手动路径正在执行。");
        try
        {
            using var owner = Process.GetCurrentProcess();
            var startedAt = new DateTimeOffset(owner.StartTime.ToUniversalTime());
            var leases = new DeviceLeaseStore(_leasePath, _dmaMutexName, _sharedRoadhogLocks);
            var lease = await Task.Run(() => leases.TryAcquire(owner.Id, startedAt, clientRoot, binding.DmaBindingKey,
                binding.DmaReadEndpoint), token).ConfigureAwait(false);
            if (!lease.Success)
                throw new InvalidOperationException(lease.Error ?? "该 DMA 设备正在被其他进程使用。");
            Exception? failure = null;
            try
            {
                token.ThrowIfCancellationRequested();
                return await action(token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                var released = leases.Release(owner.Id, startedAt);
                if (!released.Success)
                    throw new InvalidOperationException("释放 DMA 占用记录失败。 " + released.Error, failure);
            }
        }
        finally
        {
            Volatile.Write(ref _activeDmaLease, 0);
        }
    }

    private Task<T> GuardDmaAsync<T>(string endpoint, Func<CancellationToken, Task<T>> probe, Func<string, T> reject,
        CancellationToken token, HardwareProfile? binding = null) =>
        Task.Run(() => WithMutex(_dmaMutexName, token, () =>
        {
            var occupied = new DmaDeviceList([], []) { Occupied = ReadDmaOccupancy(token) };
            if (occupied.IsReadEndpointOccupied(endpoint) ||
                binding is not null && occupied.IsBindingOccupied(binding.DmaBindingKey, binding.DmaInstanceId))
                return reject("该 DMA 读取编号正在被其他进程使用。");
            return probe(token).GetAwaiter().GetResult();
        }, () => reject("DMA 占用记录正在更新，请稍后重试。")), token);

    public Task<IReadOnlyList<DmaOccupation>> ReadDmaOccupancyAsync(CancellationToken token) =>
        Task.Run(() => WithMutex(_dmaMutexName, token, () => ReadDmaOccupancy(token),
            () => throw new TimeoutException("DMA 占用记录正在更新，请稍后刷新。"), waitMilliseconds: 2000), token);

    public Task<ConnectionCheck> ForKmBoxAsync(
        KmBoxAddress address, Func<CancellationToken, Task<ConnectionCheck>> probe, CancellationToken token) =>
        GuardKmBoxAsync(address, probe, error => new ConnectionCheck(false, error), token);

    public Task<T> UseKmBoxExclusiveAsync<T>(
        KmBoxAddress address, Func<CancellationToken, Task<T>> action, CancellationToken token) =>
        GuardKmBoxAsync(address, action, error => throw new InvalidOperationException(error), token);

    private Task<T> GuardKmBoxAsync<T>(KmBoxAddress address, Func<CancellationToken, Task<T>> action,
        Func<string, T> reject, CancellationToken token)
    {
        var endpoint = $"{address.IpAddress}:{address.Port.ToString(CultureInfo.InvariantCulture)}";
        const string occupied = "KMBox 正在被其他后台使用。";
        var owner = _sharedRoadhogLocks ? "Roadhog" : "WOWwow";
        T Busy() => reject(occupied);
        return Task.Run(() => WithMutex(KmBoxMutexName(owner + ".KmBox.Endpoint", endpoint, owner), token,
            () => WithMutex(KmBoxMutexName(owner + ".KmBox.Mac", address.Mac, owner), token,
                () => action(token).GetAwaiter().GetResult(), Busy), Busy), token);
    }

    internal static string KmBoxMutexName(string scope, string key, string owner = "Roadhog")
    {
        var bytes = Encoding.UTF8.GetBytes(scope.ToUpperInvariant() + "|" + key.ToUpperInvariant());
        return @"Local\" + owner + ".Worker." + Convert.ToHexString(SHA256.HashData(bytes));
    }

    private IReadOnlyList<DmaOccupation> ReadDmaOccupancy(CancellationToken token)
    {
        DmaLease[] leases;
        try
        {
            using var file = File.OpenRead(_leasePath);
            leases = JsonSerializer.Deserialize<DmaLease[]>(file, LeaseOptions)
                ?? throw new InvalidDataException("无法解析 DMA 占用记录。");
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException error)
        {
            throw new InvalidDataException("无法解析 DMA 占用记录。", error);
        }

        var occupied = new List<DmaOccupation>();
        foreach (var lease in leases)
        {
            token.ThrowIfCancellationRequested();
            if (lease is null || lease.ProcessId <= 0 || lease.ProcessStartedAtUtc == default
                || string.IsNullOrWhiteSpace(lease.VmmDeviceName ?? lease.Endpoint))
                throw new InvalidDataException("DMA 占用记录缺少进程或设备身份。");
            if (LeaseProcessStillPresent(lease))
                occupied.Add(new DmaOccupation(lease.HardwareKey?.Trim(),
                    DmaDeviceList.CanonicalEndpoint((lease.VmmDeviceName ?? lease.Endpoint)!)));
        }
        return occupied;
    }

    private static bool LeaseProcessStillPresent(DmaLease lease)
    {
        try
        {
            using var process = Process.GetProcessById(lease.ProcessId);
            return !process.HasExited && new DateTimeOffset(process.StartTime.ToUniversalTime()) == lease.ProcessStartedAtUtc;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    private static T WithMutex<T>(string name, CancellationToken token, Func<T> run, Func<T> busy, int waitMilliseconds = 0)
    {
        token.ThrowIfCancellationRequested();
        using var mutex = new Mutex(false, name);
        bool acquired;
        try { acquired = mutex.WaitOne(waitMilliseconds); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
            return busy();
        try
        {
            token.ThrowIfCancellationRequested();
            return run();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private sealed record DmaLease(int ProcessId, DateTimeOffset ProcessStartedAtUtc, string? VmmDeviceName,
        string? Endpoint, string? HardwareKey);
}
