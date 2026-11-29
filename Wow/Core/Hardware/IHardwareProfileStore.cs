namespace Wow.Core.Hardware;

public interface IHardwareProfileStore
{
    IReadOnlyList<HardwareProfile> Load();

    IReadOnlyList<HardwareProfile> Update(
        Func<IReadOnlyList<HardwareProfile>, IReadOnlyList<HardwareProfile>> apply);
}
