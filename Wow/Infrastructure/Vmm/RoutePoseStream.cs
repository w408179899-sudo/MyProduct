using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Wow.Core.Paths;
using Wow.Infrastructure.Processes;

namespace Wow.Infrastructure.Vmm;

internal sealed class RoutePoseStream : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task<string> _diagnostics;
    private bool _receivedSample;

    public RoutePoseStream(string executable, string endpoint)
    {
        var launch = ChildProcess.StartInfo(executable, WowRoutePositionProbe.StreamCommand, endpoint);
        launch.RedirectStandardInput = launch.RedirectStandardOutput = launch.RedirectStandardError = true;
        launch.StandardInputEncoding = new UTF8Encoding(false);
        launch.StandardOutputEncoding = launch.StandardErrorEncoding = Encoding.UTF8;
        _process = Process.Start(launch) ?? throw new InvalidOperationException("无法启动路径坐标读取进程。");
        _diagnostics = _process.StandardError.ReadToEndAsync();
    }

    public async Task<RouteFollowPose> ReadAsync(CancellationToken token) =>
        await ReadAsync<RouteFollowPose>("pose", token).ConfigureAwait(false)
            ?? throw new InvalidDataException("路径坐标读取进程没有返回角色姿态。");

    public Task<RoutePosition?> ReadPositionAsync(CancellationToken token) => ReadAsync<RoutePosition>("position", token);

    private async Task<T?> ReadAsync<T>(string command, CancellationToken token) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(!_receivedSample ? 8000 : command == "position" ? 5500 : 850));
        try
        {
            await _process.StandardInput.WriteLineAsync(command.AsMemory(), deadline.Token).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(deadline.Token).ConfigureAwait(false);
            var response = await _process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (response is null) throw new IOException("坐标读取进程已退出。");
            var pose = JsonSerializer.Deserialize<T>(response);
            _receivedSample = true;
            return pose;
        }
        catch (IOException error)
        {
            var message = (await _diagnostics.WaitAsync(deadline.Token).ConfigureAwait(false)).Trim();
            throw new InvalidOperationException(message.Length == 0 ? error.Message : message, error);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("等待路径坐标超时。");
        }
    }

    public async ValueTask DisposeAsync()
    {
        using (_process)
        {
            try { _process.StandardInput.Close(); }
            catch (IOException) { }
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            try { await _process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                await ChildProcess.TerminateAsync(_process, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
    }
}
