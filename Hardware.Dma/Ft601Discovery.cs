using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Hardware.Dma;

public sealed record Ft601Device(string BindingKey, string InstanceId, string DisplayName, string Location,
    bool CanBind, IReadOnlyList<string> AliasKeys);

public sealed record Ft601DiscoveryResult(IReadOnlyList<Ft601Device> Devices, IReadOnlyList<string> Diagnostics);

public static class Ft601Discovery
{
    private const string Model = "VID_0403&PID_601F";
    private const string UsbRoot = @"SYSTEM\CurrentControlSet\Enum\USB";
    private static readonly StringComparer Identity = StringComparer.OrdinalIgnoreCase;

    public static Task<Ft601DiscoveryResult> ScanAsync(CancellationToken token = default) =>
        Task.Run(() => Scan(token), token);

    private static Ft601DiscoveryResult Scan(CancellationToken token)
    {
        using var root = Registry.LocalMachine.OpenSubKey(UsbRoot);
        if (root is null)
            return new Ft601DiscoveryResult([], ["Windows 未提供 USB 设备列表。"]);
        var parents = ReadPresent(root, Model, token);
        var interfaces = ReadPresent(root, Model + "&MI_00", token);
        return Pair(parents, interfaces);
    }

    private static IReadOnlyList<UsbNode> ReadPresent(RegistryKey root, string model, CancellationToken token)
    {
        using var modelKey = root.OpenSubKey(model);
        if (modelKey is null)
            return [];
        var rows = new List<UsbNode>();
        foreach (var instance in modelKey.GetSubKeyNames())
        {
            token.ThrowIfCancellationRequested();
            var id = $@"USB\{model}\{instance}";
            if (Native.CM_Locate_DevNodeW(out var node, id, 0) != 0)
                continue;
            using var key = modelKey.OpenSubKey(instance);
            if (key is null)
                continue;
            var name = (key.GetValue("FriendlyName") ?? key.GetValue("DeviceDesc")) as string ?? "";
            if (name.Contains(';'))
                name = name[(name.IndexOf(';') + 1)..];
            var location = (key.GetValue("LocationInformation") as string ?? "").Trim();
            var container = (key.GetValue("ContainerID") as string ?? "").Trim();
            rows.Add(new UsbNode(id, ParentInstanceId(node), name.Trim(), location, container));
        }
        return rows;
    }

    private static string ParentInstanceId(uint node)
    {
        if (Native.CM_Get_Parent(out var parent, node, 0) != 0)
            return "";
        var buffer = new char[512];
        if (Native.CM_Get_Device_IDW(parent, buffer, buffer.Length, 0) != 0)
            return "";
        var terminator = Array.IndexOf(buffer, '\0');
        return terminator >= 0 ? new string(buffer, 0, terminator) : "";
    }

    internal static Ft601DiscoveryResult Pair(IReadOnlyList<UsbNode> parents, IReadOnlyList<UsbNode> interfaces)
    {
        var diagnostics = new List<string>();
        var pairs = new List<(UsbNode Root, UsbNode Interface)>();
        foreach (var root in parents)
        {
            var candidates = interfaces.Where(x => Identity.Equals(x.ParentId, root.InstanceId)).ToArray();
            if (candidates.Length == 1)
                pairs.Add((root, candidates[0]));
            else
                diagnostics.Add("有 FT601 设备缺少唯一的在线 MI_00 接口。");
        }

        var serialCounts = parents.Select(x => Serial(x.InstanceId)).Where(x => x.Length > 0)
            .GroupBy(x => x, Identity).ToDictionary(x => x.Key, x => x.Count(), Identity);
        var containerCounts = pairs.SelectMany(pair => ContainerKeys(pair.Root, pair.Interface))
            .GroupBy(container => container, Identity).ToDictionary(group => group.Key, group => group.Count(), Identity);
        var devices = pairs.Select(pair =>
        {
            var serial = Serial(pair.Root.InstanceId);
            var location = pair.Root.Location;
            var serialKey = serial.Length > 0 && serialCounts[serial] == 1 ? "usb:" + serial : "";
            var portKey = location.Length > 0 ? "port:" + location : "";
            var bindingKey = serialKey.Length > 0 ? serialKey : portKey.Length > 0 ? portKey : pair.Root.InstanceId;
            var aliases = new[] { portKey, serialKey, pair.Root.InstanceId, pair.Interface.InstanceId }
                .Concat(ContainerKeys(pair.Root, pair.Interface).Where(container => containerCounts[container] == 1))
                .Where(x => x.Length > 0 && !Identity.Equals(x, bindingKey)).Distinct(Identity).ToArray();
            var name = pair.Interface.Name.Length > 0 ? pair.Interface.Name : "FTDI FT601";
            return new Ft601Device(bindingKey, pair.Interface.InstanceId, name, location, true, aliases);
        }).OrderBy(x => x.BindingKey, Identity).ToArray();

        var counts = devices.GroupBy(x => x.BindingKey, Identity).ToDictionary(x => x.Key, x => x.Count(), Identity);
        if (counts.Values.Any(x => x > 1))
            diagnostics.Add("存在重复的 USB 绑定键。");
        return new Ft601DiscoveryResult(devices.Select(d => d with { CanBind = counts[d.BindingKey] == 1 }).ToArray(),
            diagnostics.Distinct().ToArray());
    }

    private static IEnumerable<string> ContainerKeys(UsbNode root, UsbNode channel) =>
        new[] { root.ContainerId, channel.ContainerId }
            .Where(value => Guid.TryParse(value, out var id) && id != Guid.Empty).Distinct(Identity);

    private static string Serial(string id)
    {
        var serial = id[(id.LastIndexOf('\\') + 1)..];
        return serial.Contains('&') || Identity.Equals(serial, "000000000001") ? "" : serial;
    }

    internal sealed record UsbNode(string InstanceId, string ParentId, string Name, string Location, string ContainerId = "");

    private static class Native
    {
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern uint CM_Locate_DevNodeW(out uint device, string instanceId, uint flags);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        internal static extern uint CM_Get_Parent(out uint parent, uint device, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern uint CM_Get_Device_IDW(uint device, [Out] char[] name, int nameLength, uint flags);
    }
}
