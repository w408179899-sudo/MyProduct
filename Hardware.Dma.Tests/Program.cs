using Hardware.Dma;
using UsbNode = Hardware.Dma.Ft601Discovery.UsbNode;

(string Name, Action Test)[] tests =
[
    ("Endpoint normalization and invalid indices", Endpoints),
    ("Unique USB serial with port alias", UniqueSerial),
    ("Duplicate and generated serials use USB ports", SharedSerials),
    ("Ambiguous port is not bindable", AmbiguousPort),
    ("Missing or duplicated MI_00 is surfaced", InvalidPair),
    ("Unique Roadhog container alias for a physical USB device", ContainerAlias)
];
foreach (var (name, test) in tests)
{
    test();
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"{tests.Length}/{tests.Length} passed");

static void Endpoints()
{
    Require(DmaReadEndpoint.Parse("  04 ").ToString() == "fpga://devindex=4");
    Require(DmaReadEndpoint.Parse("FPGA://DEVINDEX=0").Index == 0);
    foreach (var invalid in new[] { "fpga", "-1", "+1", "2147483648", "fpga://devindex=2,remote=foo", " " })
    {
        try { _ = DmaReadEndpoint.Parse(invalid); }
        catch (ArgumentException) { continue; }
        throw new InvalidOperationException($"Unexpected valid endpoint {invalid}.");
    }
}

static void UniqueSerial()
{
    var board = Root("unique", "Port_A");
    var result = Ft601Discovery.Pair([board], [Interface(board)]);
    var device = result.Devices.Single();
    Require(device.BindingKey == "usb:unique" && device.InstanceId == Interface(board).InstanceId
        && device.AliasKeys.Contains("port:Port_A") && device.CanBind && result.Diagnostics.Count == 0);
}

static void SharedSerials()
{
    var a = Root("000000000001", "Port_A");
    var b = Root("6&123&0", "Port_B");
    var result = Ft601Discovery.Pair([b, a], [Interface(a), Interface(b)]);
    Require(result.Devices.Select(x => x.BindingKey).SequenceEqual(["port:Port_A", "port:Port_B"]));
    Require(result.Devices.All(x => x.CanBind));
    var duplicates = Ft601Discovery.Pair([Root("same", "Port_A"), Root("same", "Port_B")], [Interface(Root("same", "Port_A"))]);
    Require(duplicates.Devices.All(x => x.BindingKey.StartsWith("port:", StringComparison.Ordinal)));
}

static void AmbiguousPort()
{
    var a = Root("6&1&0", "Port_A");
    var b = Root("6&2&0", "Port_A");
    var result = Ft601Discovery.Pair([a, b], [Interface(a), Interface(b)]);
    Require(result.Devices.Count == 2 && result.Devices.All(x => !x.CanBind) && result.Diagnostics.Count > 0);
}

static void InvalidPair()
{
    var a = Root("one", "Port_A");
    var b = Root("two", "Port_B");
    var channel = Interface(a);
    var result = Ft601Discovery.Pair([a, b], [channel, channel with { InstanceId = channel.InstanceId + "B" }]);
    Require(result.Devices.Count == 0 && result.Diagnostics.Count == 1);
}

static void ContainerAlias()
{
    var key = "{8C100041-8512-46C0-9766-B02DAA7019C1}";
    var a = Root("6&1&0", "") with { ContainerId = key };
    var b = Root("6&2&0", "Port_B");
    var result = Ft601Discovery.Pair([a, b], [Interface(a) with { ContainerId = key }, Interface(b)]);
    Require(result.Devices.Single(x => x.InstanceId == Interface(a).InstanceId).AliasKeys.Contains(key));
    Require(result.Devices.Single(x => x.InstanceId == Interface(b).InstanceId).AliasKeys.All(alias => alias != key));
    var ambiguous = Ft601Discovery.Pair([a, b with { ContainerId = key }], [Interface(a), Interface(b)]);
    Require(ambiguous.Devices.All(device => !device.AliasKeys.Contains(key)));
}

static UsbNode Root(string serial, string port) => new($@"USB\VID_0403&PID_601F\{serial}", "", "", port);
static UsbNode Interface(UsbNode root) => new(
    root.InstanceId.Replace("PID_601F", "PID_601F&MI_00", StringComparison.Ordinal), root.InstanceId, "FT601", "");
static void Require(bool value)
{
    if (!value)
        throw new InvalidOperationException("Assertion failed.");
}
