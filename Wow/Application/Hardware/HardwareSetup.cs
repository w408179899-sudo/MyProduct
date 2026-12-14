using Wow.Core.Hardware;
using Wow.Core.Localization;

namespace Wow.Application.Hardware;

public sealed class HardwareSetup(IHardwareProfileStore profiles, IHardwareDevices devices,
    Func<IReadOnlyList<DmaOccupation>>? localOccupancy = null)
{
    public IReadOnlyList<HardwareProfile> Load() => profiles.Load();

    public Task<DmaDeviceList> DiscoverAsync(CancellationToken token) => DiscoverAsync(token, includeLocalOccupancy: true);

    internal async Task<DmaDeviceList> DiscoverAsync(CancellationToken token, bool includeLocalOccupancy)
    {
        var discovery = await devices.DiscoverAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return !includeLocalOccupancy || localOccupancy is null ? discovery :
            discovery with { Occupied = [.. localOccupancy(), .. discovery.Occupied] };
    }

    public IReadOnlyList<HardwareProfile> Save(HardwareProfile draft, DmaDeviceList discovery) =>
        SaveCore(draft, discovery, null).Profiles;

    internal HardwareChange SaveForAccount(HardwareProfile draft, DmaDeviceList discovery, IReadOnlySet<Guid> boundProfiles,
        bool allowOfflineSavedDevice = false)
    {
        var result = SaveCore(draft, discovery, boundProfiles, allowOfflineSavedDevice);
        return new HardwareChange(result.Saved, result.Previous);
    }

    internal void RollBackAccountHardware(HardwareChange change)
    {
        var previous = change.Previous;
        if (change.Saved == previous)
            return;
        profiles.Update(current =>
        {
            if (!current.Contains(change.Saved))
                throw new InvalidOperationException("硬件配置已有其他修改，请核对后重试。");
            return previous is null
                ? current.Where(x => x.Id != change.Saved.Id).ToArray()
                : current.Select(x => x.Id == change.Saved.Id ? previous : x).ToArray();
        });
    }

    private (IReadOnlyList<HardwareProfile> Profiles, HardwareProfile Saved, HardwareProfile? Previous) SaveCore(
        HardwareProfile draft, DmaDeviceList discovery, IReadOnlySet<Guid>? boundProfiles, bool allowOfflineSavedDevice = false)
    {
        var name = draft.Name.Trim();
        if (name.Length == 0)
            throw new ArgumentException("请输入配置名称。");
        if (string.IsNullOrWhiteSpace(draft.DmaBindingKey) || string.IsNullOrWhiteSpace(draft.DmaInstanceId))
            throw new ArgumentException("请选择要绑定的 DMA 设备。");

        var profile = draft with
        {
            Id = draft.Id == Guid.Empty ? Guid.NewGuid() : draft.Id,
            Name = name,
            DmaReadEndpoint = devices.NormalizeDmaReadEndpoint(draft.DmaReadEndpoint),
            KmBox = devices.NormalizeKmBoxAddress(draft.KmBox)
        };
        EnsureAvailable(profile, discovery);

        HardwareProfile? old = null;
        var current = profiles.Update(existing =>
        {
            old = existing.SingleOrDefault(x => x.Id == draft.Id);
            if (draft.Id != Guid.Empty && old is null && boundProfiles is null)
                throw new InvalidOperationException("配置已被移除，请重新载入。");

            var physicalDevice = FindDevice(profile, discovery);
            if (physicalDevice is not null)
                profile = profile with { DmaBindingKey = physicalDevice.BindingKey, DmaName = physicalDevice.Name };
            if (physicalDevice is null && !(allowOfflineSavedDevice
                    ? existing.Any(x => SameSavedDevice(x, profile))
                    : old is not null && SameSavedDevice(old, profile)))
                throw new InvalidOperationException("所选 DMA 当前不可识别，请刷新设备列表。");

            if (boundProfiles is not null)
            {
                // A stopped account may select the same hardware, but never edit another account's record.
                if (old is not null && boundProfiles.Contains(old.Id)) old = null;
                bool Matches(HardwareProfile saved) => physicalDevice is null
                    ? SameSavedDevice(saved, profile)
                    : SameDma(saved, profile, physicalDevice);
                if (old is null || !Matches(old))
                    old = existing.FirstOrDefault(x => !boundProfiles.Contains(x.Id) && Matches(x)) ?? old;
                if (old is not null)
                {
                    profile = profile with { Id = old.Id, Name = old.Name };
                }
                else
                {
                    var label = profile.Name;
                    for (var index = 2; existing.Any(x => Equal(x.Name, label)); index++)
                        label = $"{profile.Name} ({index})";
                    profile = profile with { Id = draft.Id == Guid.Empty ? profile.Id : Guid.NewGuid(), Name = label };
                }
            }

            foreach (var other in existing.Where(x => x.Id != profile.Id))
            {
                if (Equal(other.Name, profile.Name))
                    throw new InvalidOperationException("已有同名配置。");
                if (boundProfiles is not null) continue;
                if (SameDma(other, profile, physicalDevice))
                    throw new InvalidOperationException("这块 DMA 已绑定到另一份配置。");
                if (Equal(devices.NormalizeDmaReadEndpoint(other.DmaReadEndpoint), profile.DmaReadEndpoint))
                    throw new InvalidOperationException("这个 DMA 读取编号已由另一份配置使用。");
                if (Equal(other.KmBox.Mac, profile.KmBox.Mac) ||
                    (Equal(other.KmBox.IpAddress, profile.KmBox.IpAddress) && other.KmBox.Port == profile.KmBox.Port))
                    throw new InvalidOperationException("这个 KMBox 地址或 MAC 已由另一份配置使用。");
            }

            return old is null
                ? [.. existing, profile]
                : existing.Select(x => x.Id == profile.Id ? profile : x).ToArray();
        });
        return (current, profile, old);
    }

    public IReadOnlyList<HardwareProfile> Remove(Guid id) =>
        profiles.Update(existing => existing.Where(x => x.Id != id).ToArray());

    internal Action RemoveForAccounts(IReadOnlySet<Guid> ids)
    {
        IReadOnlyList<HardwareProfile> before = [];
        var after = profiles.Update(existing =>
        {
            before = existing;
            return existing.Where(profile => !ids.Contains(profile.Id)).ToArray();
        });
        return () => profiles.Update(current => current.SequenceEqual(after)
            ? before
            : throw new InvalidOperationException("硬件配置已有其他修改，请核对后重试。"));
    }

    public async Task<HardwareChecks> CheckAsync(HardwareProfile draft, CancellationToken token)
    {
        var local = localOccupancy?.Invoke() ?? [];
        var dma = CaptureResultAsync(async () =>
        {
            var endpoint = devices.NormalizeDmaReadEndpoint(draft.DmaReadEndpoint);
            var discovery = await DiscoverAsync(token, includeLocalOccupancy: false).ConfigureAwait(false);
            discovery = discovery with { Occupied = [.. local, .. discovery.Occupied] };
            if (DmaConflict(draft with { DmaReadEndpoint = endpoint }, discovery) is { } conflict)
                return new ConnectionCheck(false, conflict);
            if (FindDevice(draft, discovery) is null)
                return new ConnectionCheck(false, "当前未发现所选 USB 设备，请检查接线并刷新。");
            return await devices.CheckDmaAsync(endpoint, token).ConfigureAwait(false);
        });
        var kmBox = CaptureResultAsync(() =>
        {
            var address = devices.NormalizeKmBoxAddress(draft.KmBox);
            return KmBoxConflict(address, local) is { } conflict
                ? Task.FromResult(new ConnectionCheck(false, conflict))
                : devices.CheckKmBoxAsync(address, token);
        });
        await Task.WhenAll(dma, kmBox).ConfigureAwait(false);
        return new HardwareChecks(await dma.ConfigureAwait(false), await kmBox.ConfigureAwait(false));
    }

    internal static void EnsureAvailable(HardwareProfile draft, DmaDeviceList discovery)
    {
        if ((DmaConflict(draft, discovery) ?? KmBoxConflict(draft.KmBox, discovery.Occupied)) is { } conflict)
            throw new InvalidOperationException(conflict);
    }

    private static string? KmBoxConflict(KmBoxAddress address, IReadOnlyList<DmaOccupation> occupied) =>
        occupied.FirstOrDefault(use => use.UsesKmBox(address)) is { } owner
            ? owner.AccountName is { } name ? UiText.Format("账号「{0}」正在使用此 KMBox，请先停止该账号。", name)
                : "KMBox 正在被其他后台使用。"
            : null;

    private static string? DmaConflict(HardwareProfile draft, DmaDeviceList discovery)
    {
        if (discovery.BindingOwner(draft.DmaBindingKey, draft.DmaInstanceId) is { } usb)
            return usb.AccountName is { } name ? UiText.Format("账号「{0}」正在使用此 USB 设备，请先停止该账号。", name)
                : "所选 USB 设备正在被占用，请刷新后重新选择。";
        if (discovery.EndpointOwner(draft.DmaReadEndpoint) is { } index)
            return index.AccountName is { } owner ? UiText.Format("账号「{0}」正在使用此 DMA 读取编号，请先停止该账号。", owner)
                : "该 DMA 读取编号正在被占用，请刷新后重新选择。";
        return null;
    }

    private static DmaDeviceChoice? FindDevice(HardwareProfile profile, DmaDeviceList discovery)
    {
        var candidates = discovery.Devices.Where(x => x.Matches(profile.DmaBindingKey)).ToArray();
        if (candidates.Length == 0)
            return null;
        if (candidates.Length != 1 || !candidates[0].CanBind)
            throw new InvalidOperationException("DMA 的 USB 绑定不唯一，请重新选择设备。");
        if (!Equal(candidates[0].InstanceId, profile.DmaInstanceId))
            throw new InvalidOperationException("DMA 的设备身份已变化，请刷新后重新选择。");
        return candidates[0];
    }

    private static bool Equal(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool SameSavedDevice(HardwareProfile left, HardwareProfile right) =>
        Equal(left.DmaBindingKey, right.DmaBindingKey) && Equal(left.DmaInstanceId, right.DmaInstanceId);

    private static bool SameDma(HardwareProfile left, HardwareProfile right, DmaDeviceChoice? onlineDevice) =>
        Equal(left.DmaBindingKey, right.DmaBindingKey) || Equal(left.DmaInstanceId, right.DmaInstanceId) ||
        onlineDevice?.Matches(left.DmaBindingKey) == true;

    internal sealed record HardwareChange(HardwareProfile Saved, HardwareProfile? Previous);

    private static async Task<ConnectionCheck> CaptureResultAsync(Func<Task<ConnectionCheck>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                      or IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException)
        {
            return new ConnectionCheck(false, error.Message);
        }
    }
}
