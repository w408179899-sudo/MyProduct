using Vmmsharp;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct DesktopProcessIdentity(uint Pid, ulong Process, ulong Peb)
{
    internal static DesktopProcessIdentity From(VmmProcess.ProcessInfo? info) =>
        info is { fValid: true, dwState: 0 } value ? new(value.dwPID, value.vaEPROCESS, value.vaPEB) : default;
}

internal sealed class WowLoginWindows(WowReadOnlyVmm vmm)
{
    internal (DesktopProcessIdentity Game, DesktopProcessIdentity Explorer, int GameCount) ReadGameProcesses()
    {
        var active = vmm.Processes.Select(process => process.GetInfo()).Where(info => info.fValid && info.dwState == 0).ToArray();
        var games = active.Where(info => info.sName.Equals("Wow.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        var explorer = DesktopProcessIdentity.From(active.FirstOrDefault(info =>
            info.sName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)));
        if (games.Length == 0 && (explorer.Pid == 0 || vmm.Process("Wow.exe") is not null))
            throw new IOException("尚未核实目标 Windows 的活动进程。");
        if (games.Any(game => game.dwPID == 0 || game.vaEPROCESS == 0))
            throw new IOException("等待确认游戏进程身份。");
        return (DesktopProcessIdentity.From(games.Length == 1 ? games[0] : null), explorer, games.Length);
    }
}
