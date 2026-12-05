using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarForm
{
    private static readonly TimeSpan LivePositionExpiry = TimeSpan.FromMilliseconds(600);
    private readonly CheckBox _live = new()
    {
        Name = "radarLivePosition", Text = UiText.Get("实时位置"), Checked = true, AutoSize = true,
        Anchor = AnchorStyles.Left
    };
    private readonly Label _livePosition = new()
    {
        Name = "radarPositionStatus", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true
    };
    private readonly Func<CancellationToken, IAsyncEnumerable<RoutePosition?>>? _watchPosition;
    private CancellationTokenSource? _liveRead;
    private Task? _liveTask;
    private bool _closeApproved;

    private static bool IsRecent(RoutePosition? position) =>
        position is not null && DateTimeOffset.UtcNow - position.CapturedAt <= LivePositionExpiry;

    private RoutePosition? RecentLivePosition() =>
        _liveRead is not null && _canvas.Player.HasValue && IsRecent(_position) ? _position : null;

    private void StartLivePosition()
    {
        if (_watchPosition is null || _liveRead is not null || !_live.Checked || _operation is not null || _closeApproved || !Visible || IsDisposed)
            return;
        var read = new CancellationTokenSource();
        _liveRead = read;
        _livePosition.Text = UiText.Get("正在等待实时坐标…");
        _liveTask = ReadLivePositionAsync(read);
    }

    private async Task StopLivePositionAsync()
    {
        _liveRead?.Cancel();
        if (_liveTask is { } task) await task;
    }

    private void ConfirmLivePositionClose(FormClosingEventArgs e)
    {
        if (_liveRead is null) return;
        e.Cancel = true;
        if (_closeApproved) return;
        _closeApproved = true;
        BeginInvoke(async () =>
        {
            await StopLivePositionAsync();
            if (!IsDisposed) Close();
        });
    }

    private async Task ReadLivePositionAsync(CancellationTokenSource read)
    {
        try
        {
            await foreach (var sample in _watchPosition!(read.Token).WithCancellation(read.Token))
            {
                if (read.IsCancellationRequested || IsDisposed) return;
                ApplyLivePosition(sample);
            }
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed && !read.IsCancellationRequested) _livePosition.Text = UiText.Get(error.Message);
        }
        finally
        {
            _liveRead = null;
            read.Dispose();
        }
    }

    private void ApplyLivePosition(RoutePosition? sample)
    {
        if (sample is null || !IsRecent(sample))
        {
            if (_canvas.Player is null || !IsRecent(_position))
            {
                UpdatePlayerMarker(null);
                _livePosition.Text = UiText.Get("正在等待实时坐标…");
            }
            return;
        }
        if (_position is { } previous && sample.CapturedAt < previous.CapturedAt) return;
        if (_map?.MapId != sample.MapId)
        {
            if (HasChanges || _operation is not null)
            {
                UpdatePlayerMarker(null);
                _livePosition.Text = UiText.Get(HasChanges ? "角色已换地图，请先保存当前的雷达地图。" : "正在等待实时坐标…");
                return;
            }
            var first = _map is null;
            ApplyLocatedPosition(sample, center: true);
            if (first && CanScan) _ = RunAsync(ScanAsync);
        }
        else
        {
            _position = sample;
            UpdatePlayerMarker(sample.Point);
        }
        var point = sample.Point;
        _livePosition.Text = UiText.Get("角色") + $" X {point.X:F2}  Y {point.Y:F2}  Z {point.Z:F2}";
    }

    private void UpdatePlayerMarker(HuntRoutePoint? point)
    {
        if (_canvas.Player == point) return;
        _canvas.Player = point;
        _canvas.Invalidate();
    }
}
