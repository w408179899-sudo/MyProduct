using Vmmsharp;
using NativeVmm = Vmmsharp.Vmm;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillReader
{
    private (uint Process, ulong Module, WowRecoveryUi Ui)? _loginUi;

    internal CharacterSelectionView ObserveCharacterSelection(VmmProcess process, string characterName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return GetGameUi(process)?.ReadCharacterSelection(characterName, token) ?? new("");
    }

    internal GameExitView ObserveGameExit(VmmProcess process, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return GetGameUi(process)?.ReadGameExit(token) ?? throw new IOException("魔兽世界客户端模块尚未就绪。");
    }

    private WowRecoveryUi? GetGameUi(VmmProcess process)
    {
        var module = process.GetModuleBase("Wow.exe");
        if (module == 0) return null;
        if (_loginUi is not { } current || current.Process != process.PID || current.Module != module)
        {
            byte[] ReadLogin(ulong address, int length)
            {
                var bytes = process.MemRead(address, (uint)length, NativeVmm.FLAG_NOCACHE);
                return bytes?.Length == length ? bytes : throw new WowDmaShortReadException(
                    "魔兽世界角色界面读取不完整。", address, length, bytes?.Length ?? 0, null, nameof(ObserveCharacterSelection), process.PID);
            }
            var memory = new WowSkillMemory(module, WowSkillSignatures.Resolve(module, ReadLogin), ReadLogin);
            current = (process.PID, module, new WowRecoveryUi(memory));
            _loginUi = current;
        }
        return current.Ui;
    }
}
