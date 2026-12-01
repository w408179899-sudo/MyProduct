using System.Runtime.InteropServices;
using System.Windows.Forms;
using Wow.Core.Localization;

namespace Wow.Application.Input;

public static class ForegroundWindowFocus
{
    public static uint ReadForegroundProcessId()
    {
        var handle = GetForegroundWindow();
        if (handle == 0) return 0;
        GetWindowThreadProcessId(handle, out var processId);
        return processId;
    }

    /// <summary>Checks the target again before each switch and confirms the foreground process after switching.</summary>
    public static async Task EnsureAsync(uint targetProcessId,
        Func<CancellationToken, Task<uint>> readForeground, Func<CancellationToken, Task> validateTarget,
        Func<Keys[], CancellationToken, Task> switchWindow, Func<CancellationToken, Task> settle,
        CancellationToken cancellationToken = default, Action<int, uint, string>? trace = null)
    {
        ArgumentOutOfRangeException.ThrowIfZero(targetProcessId);
        const int maximumSwitches = 20;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var actual = await readForeground(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (actual == targetProcessId) return;
            if (attempt == maximumSwitches)
                throw new InvalidOperationException(UiText.Format("无法切换到目标进程 {0} 的窗口，当前前台进程为 {1}。", targetProcessId, actual));

            await validateTarget(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
            var restore = attempt % 4 == 0;
            trace?.Invoke(attempt + 1, actual, restore ? "Alt+Tab" : "Alt+Esc");
            cancellationToken.ThrowIfCancellationRequested();
            await switchWindow([Keys.Menu, restore ? Keys.Tab : Keys.Escape], cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await settle(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
