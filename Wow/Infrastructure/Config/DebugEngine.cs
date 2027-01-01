#if WOW_LOCAL_ENGINE
using System.Diagnostics;
using Wow.Application.AIIntegration;

namespace Wow.Infrastructure.Config;

// The UI and each authorized worker can supervise the same installation. No game
// session is required. File locks also disappear if a supervisor dies abruptly.
internal sealed class DebugEngine : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly string _root;
    private bool _registered;
    private readonly string _exe = Path.Combine(AppContext.BaseDirectory, "AIEngine", "WowAI.exe");
    private readonly string _export;

    internal DebugEngine(string dataRoot)
    {
        _root = Path.Combine(dataRoot, "AIEngine", "debug");
        _export = Path.Combine(_root, "export");
        CombatExport.Automatic = Enabled() ? _export : null;
        _loop = Task.Run(Supervise);
    }

    private bool Enabled() => File.Exists(_exe) && !File.Exists(Path.Combine(_root, "disabled")) &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WOW_AI_EXPORT"));

    private async Task Supervise()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                bool enabled = Enabled();
                CombatExport.Automatic = enabled ? _export : null;
                if (enabled)
                {
                    Directory.CreateDirectory(_export);
                    var instance = Path.Combine(_export, CombatExport.Instance + ".instance");
                    if (!_registered)
                    {
                        File.WriteAllText(instance, "1");
                        _registered = true;
                    }
                    // Avoid exceptions on every poll when another supervisor is healthy.
                    var pulse = Path.Combine(_root, "analysis", "heartbeat.json");
                    if (File.Exists(pulse) && DateTime.UtcNow - File.GetLastWriteTimeUtc(pulse) < TimeSpan.FromSeconds(4))
                    {
                        await Task.Delay(2000, token).ConfigureAwait(false);
                        continue;
                    }
                    using var leader = new FileStream(Path.Combine(_root, "supervisor.lock"),
                        FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                    var info = new ProcessStartInfo(_exe)
                    {
                        WorkingDirectory = Path.GetDirectoryName(_exe)!,
                        UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                        ArgumentList = { _export, Path.Combine(_root, "analysis"), "--owner", Environment.ProcessId.ToString() }
                    };
                    using var process = Process.Start(info) ?? throw new IOException("AIEngine did not start");
                    try
                    {
                        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
                        while (!process.HasExited && Enabled()) await Task.Delay(1500, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!process.HasExited) process.Kill();
                        else if (process.ExitCode != 0)
                            File.WriteAllText(Path.Combine(_root, "last-error.txt"), $"{DateTimeOffset.UtcNow:O} exit {process.ExitCode}");
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (IOException) { /* A different UI or worker owns the supervisor. */ }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(_root, "last-error.txt"), $"{DateTimeOffset.UtcNow:O} {ex.GetType().Name}"); }
                catch (Exception) { }
            }
            try { await Task.Delay(4000, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Dispose()
    {
        CombatExport.Automatic = null;
        _stop.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
    }

    // Offline lifecycle probe. It never opens product configuration, accounts or hardware.
    internal static int Probe(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !File.Exists(Path.Combine(folder, "probe-only"))) return 2;
        using var host = new DebugEngine(folder);
        var path = Path.Combine(folder, Environment.ProcessId + ".ready");
        File.WriteAllText(path, CombatExport.Open() == null ? "off" : CombatExport.Automatic ?? "manual");
        for (int i = 0; i < 1200 && !File.Exists(path + ".stop"); i++) Thread.Sleep(100);
        return 0;
    }
}
#endif
