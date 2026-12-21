using Vmmsharp;
using Wow.Application.Accounts;
using NativeVmm = Vmmsharp.Vmm;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillReader
{
    private (DesktopProcessIdentity Process, ulong Module, WowRecoveryUi Ui)? _loginUi;

    internal CharacterSelectionView ObserveCharacterSelection(VmmProcess process, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return GetGameUi(process).ReadCharacterSelection(token);
    }

    internal GameExitView ObserveGameExit(VmmProcess process, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return GetGameUi(process).ReadGameExit(token);
    }

    internal (LoginStage Stage, LoginButtonKind? Button) ObserveLoginScreen(VmmProcess process, CancellationToken token) =>
        GetGameUi(process).ReadLoginScreen(token);

    private WowRecoveryUi GetGameUi(VmmProcess process)
    {
        var module = process.GetModuleBase("Wow.exe");
        var identity = DesktopProcessIdentity.From(process.GetInfo());
        if (module == 0 || identity.Pid != process.PID) throw new IOException("魔兽世界客户端模块尚未就绪。");
        if (_loginUi is not { } current || current.Process != identity || current.Module != module)
        {
            byte[] ReadLogin(ulong address, int length)
            {
                var bytes = process.MemRead(address, (uint)length, NativeVmm.FLAG_NOCACHE);
                return bytes?.Length == length ? bytes : throw new WowDmaShortReadException(
                    "魔兽世界角色界面读取不完整。", address, length, bytes?.Length ?? 0, null, nameof(ObserveCharacterSelection), process.PID);
            }
            var memory = new WowSkillMemory(module, WowSkillSignatures.Resolve(module, ReadLogin), ReadLogin)
            {
                UiDiagnostics = PanelLogger is null ? null : new(PanelLogger, process.PID, "login_exit",
                    process.MemVirt2Phys, address => ReadLogin(address, 1).Length)
            };
            current = (identity, module, new WowRecoveryUi(memory));
            _loginUi = current;
        }
        return current.Ui;
    }
}
