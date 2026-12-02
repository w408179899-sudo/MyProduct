using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wow.Infrastructure.Processes;

public sealed record ChildProcessResult(int ExitCode, string StandardOutput, string StandardError);

public static class ChildProcess
{
    internal static void KeepStandardHandlesLocal()
    {
        const uint handleFlagInherit = 1;
        foreach (var standardHandle in new[] { -10, -11, -12 })
        {
            var handle = GetStdHandle(standardHandle);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
                SetHandleInformation(handle, handleFlagInherit, 0);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    public static ProcessStartInfo StartInfo(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return info;
    }

    public static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    public static async Task TerminateAsync(Process process, TimeSpan timeout)
    {
        if (HasExited(process)) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (HasExited(process)) { }
        catch (Win32Exception) when (HasExited(process)) { }
        using var cleanup = new CancellationTokenSource(timeout);
        await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
    }

    public static async Task<int> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken token,
        IProcessExitReconciler? exitReconciler = null)
        => (await RunCoreAsync(start, timeout, capture: false, token, exitReconciler).ConfigureAwait(false)).ExitCode;

    public static Task<ChildProcessResult> RunCapturedAsync(ProcessStartInfo start, TimeSpan timeout,
        CancellationToken token = default, string? standardInput = null) =>
        RunCoreAsync(start, timeout, capture: true, token, standardInput: standardInput);

    private static async Task<ChildProcessResult> RunCoreAsync(ProcessStartInfo start, TimeSpan timeout,
        bool capture, CancellationToken token, IProcessExitReconciler? exitReconciler = null, string? standardInput = null)
    {
        token.ThrowIfCancellationRequested();
        start.RedirectStandardOutput = start.RedirectStandardError = capture;
        if (standardInput is not null)
        {
            start.RedirectStandardInput = true;
            start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动探测进程。");
        var startedAt = exitReconciler is null ? default : new DateTimeOffset(process.StartTime.ToUniversalTime());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var output = capture ? process.StandardOutput.ReadToEndAsync(deadline.Token) : Task.FromResult("");
        var error = capture ? process.StandardError.ReadToEndAsync(deadline.Token) : Task.FromResult("");
        try
        {
            if (standardInput is not null)
            {
                using var input = process.StandardInput;
                await input.WriteLineAsync(standardInput.AsMemory(), deadline.Token).ConfigureAwait(false);
            }
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
            return new(process.ExitCode, output.Result, error.Result);
        }
        catch (OperationCanceledException)
        {
            await TerminateAsync(process, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            try { await Task.WhenAll(output, error).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("子进程操作超时。");
        }
        finally
        {
            if (exitReconciler is not null)
                await exitReconciler.ReconcileAsync(process.Id, startedAt, start.FileName, CancellationToken.None)
                    .ConfigureAwait(false);
        }
    }
}
