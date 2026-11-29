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

    public bool IsDeviceOccupied(DmaDeviceChoice device) => Occupied.Any(use =>
        (use.HardwareKey is { Length: > 0 } key && (device.Matches(key) || Equal(device.InstanceId, key))) ||
        Equal(device.InstanceId, use.InstanceId));

    public bool IsBindingOccupied(string key, string instance) =>
        Occupied.Any(use => Equal(use.HardwareKey, key) || Equal(use.HardwareKey, instance) || Equal(use.InstanceId, instance)) ||
        Devices.Any(device => (device.Matches(key) || Equal(device.InstanceId, instance)) && IsDeviceOccupied(device));

    public bool IsReadEndpointOccupied(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return false;
        var canonical = CanonicalEndpoint(endpoint);
        return Occupied.Any(use => Equal(CanonicalEndpoint(use.Endpoint), canonical));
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

public sealed record DmaOccupation(string? HardwareKey, string Endpoint, string? InstanceId = null);

public sealed record ConnectionCheck(bool Passed, string Message);

public sealed record HardwareChecks(ConnectionCheck Dma, ConnectionCheck KmBox);
