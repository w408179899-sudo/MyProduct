using Wow.Core.Hardware;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Hardware;

public sealed class JsonHardwareProfileStore(string path) : IHardwareProfileStore
{
    private readonly JsonProfileFile<HardwareProfile> _file = new(path, "HardwareProfiles", "硬件配置",
        profiles => profiles.All(x => x is not null && x.Id != Guid.Empty && x.Name is not null &&
            x.DmaBindingKey is not null && x.DmaInstanceId is not null && x.DmaName is not null &&
            x.DmaReadEndpoint is not null && x.KmBox is not null && x.KmBox.IpAddress is not null && x.KmBox.Mac is not null)
        && profiles.Select(x => x.Id).Distinct().Count() == profiles.Length);

    public static string DefaultPath => WowDataPaths.Current.Hardware;

    public IReadOnlyList<HardwareProfile> Load() => _file.Load();

    public IReadOnlyList<HardwareProfile> Update(
        Func<IReadOnlyList<HardwareProfile>, IReadOnlyList<HardwareProfile>> apply) => _file.Update(apply);
}
