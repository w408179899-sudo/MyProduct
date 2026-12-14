using Hardware.Dma;

namespace Wow.Core.Hardware;

public sealed record HardwareProfile(
    Guid Id,
    string Name,
    string DmaBindingKey,
    string DmaInstanceId,
    string DmaName,
    string DmaReadEndpoint,
    KmBoxAddress KmBox);

public sealed record KmBoxAddress(string IpAddress, int Port, string Mac);

public sealed record DmaDeviceChoice(
    string BindingKey,
    string InstanceId,
    string Name,
    string Location,
    bool CanBind,
    IReadOnlyList<string> AliasKeys)
{
    public bool Matches(string bindingKey) =>
        string.Equals(BindingKey, bindingKey, StringComparison.OrdinalIgnoreCase) ||
        AliasKeys.Contains(bindingKey, StringComparer.OrdinalIgnoreCase);
}

public sealed record DmaDeviceList(
    IReadOnlyList<DmaDeviceChoice> Devices,
    IReadOnlyList<string> Diagnostics)
{
    public IReadOnlyList<DmaOccupation> Occupied { get; init; } = [];

    private static bool Matches(DmaDeviceChoice device, DmaOccupation use) =>
        (use.HardwareKey is { Length: > 0 } key && (device.Matches(key) || Equal(device.InstanceId, key))) ||
        Equal(device.InstanceId, use.InstanceId);

    public bool IsDeviceOccupied(DmaDeviceChoice device) => Occupied.Any(use => Matches(device, use));
    public bool IsBindingOccupied(string key, string instance) => BindingOwner(key, instance) is not null;
    public bool IsReadEndpointOccupied(string endpoint) => EndpointOwner(endpoint) is not null;

    internal DmaOccupation? BindingOwner(string key, string instance) =>
        Occupied.FirstOrDefault(use => Equal(use.HardwareKey, key) || Equal(use.HardwareKey, instance) ||
            Equal(use.InstanceId, instance) || Devices.Any(device =>
                (device.Matches(key) || Equal(device.InstanceId, instance)) && Matches(device, use)));

    internal DmaOccupation? EndpointOwner(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return null;
        var canonical = CanonicalEndpoint(endpoint);
        return Occupied.FirstOrDefault(use => Equal(CanonicalEndpoint(use.Endpoint), canonical));
    }

    internal static string CanonicalEndpoint(string value)
    {
        var text = value.Trim();
        if (text.Equals("fpga", StringComparison.OrdinalIgnoreCase)) return "fpga://devindex=0";
        return DmaReadEndpoint.TryParse(text, out var endpoint) ? endpoint.ToString() : text;
    }

    private static bool Equal(string? left, string? right) => !string.IsNullOrWhiteSpace(left) &&
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

public sealed record DmaOccupation(string? HardwareKey, string Endpoint, string? InstanceId = null,
    KmBoxAddress? KmBox = null, string? AccountName = null)
{
    internal bool UsesKmBox(KmBoxAddress address) => KmBox is { } box &&
        ((box.Port == address.Port && string.Equals(box.IpAddress, address.IpAddress, StringComparison.OrdinalIgnoreCase)) ||
         string.Equals(NormalizeMac(box.Mac), NormalizeMac(address.Mac), StringComparison.OrdinalIgnoreCase));

    private static string NormalizeMac(string mac) => mac.Trim().Replace(":", "").Replace("-", "");
}

public sealed record ConnectionCheck(bool Passed, string Message);

public sealed record HardwareChecks(ConnectionCheck Dma, ConnectionCheck KmBox);
