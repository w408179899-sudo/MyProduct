using Wow.Application.Accounts;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Localization;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaGameSnapshotReader
{
    internal async Task TestMouseAsync(AccountProfile account, MouseTrial trial, CancellationToken token)
    {
        var hardwareProfile = await GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        var address = hardwareProfile.KmBox;
        await guard.UseDmaLeaseAsync(hardwareProfile, Path.GetDirectoryName(executable)!,
            lease => guard.UseKmBoxExclusiveAsync(address, async ct =>
            {
                using var vmm = new WowReadOnlyVmm(hardwareProfile.DmaReadEndpoint);
                using var provider = WowSkillSnapshotProvider.Create(vmm, new InMemoryAppLogger());
                using var scope = provider.BeginAutomation();
                var character = await provider.ReadCharacterAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(account.CharacterName) ||
                    !string.Equals(account.CharacterName.Trim(), character.Name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(UiText.Get("请核对绑定角色与当前游戏角色。"));
                var window = await provider.ReadMerchantAsync(ct, readSlots: false).ConfigureAwait(false);
                if (window.Session != character.Session || window.BlockingPopup || window.Held != MerchantCursorItem.Empty)
                    throw new InvalidOperationException(UiText.Get("请先处理游戏弹窗或放下鼠标携带的物品。"));
                using var input = new KmBoxNetKeyboardInput(new()
                    { IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac });
                var connected = await input.ConnectAsync(ct).ConfigureAwait(false);
                if (!connected.Success) throw new InvalidOperationException(connected.Error ?? "KMBox");
                await trial.RunAsync(input, async cancellation =>
                {
                    var pointer = await provider.ReadPointerInSessionAsync(character.Session, cancellation).ConfigureAwait(false);
                    return pointer?.Session == character.Session ? pointer.Cursor :
                        throw new InvalidOperationException(UiText.Get("游戏会话已变化。"));
                }, ct).ConfigureAwait(false);
                return true;
            }, lease), token).ConfigureAwait(false);
    }
}
