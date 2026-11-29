namespace Wow.Core.Hardware;

public interface IHardwareDevices
{
    Task<DmaDeviceList> DiscoverAsync(CancellationToken cancellationToken);
    string NormalizeDmaReadEndpoint(string endpoint);
    KmBoxAddress NormalizeKmBoxAddress(KmBoxAddress address);
    Task<ConnectionCheck> CheckDmaAsync(string endpoint, CancellationToken cancellationToken);
    Task<ConnectionCheck> CheckKmBoxAsync(KmBoxAddress address, CancellationToken cancellationToken);
}
