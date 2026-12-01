using Wow.Core.Localization;
using Wow.Core.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class RouteSettingsEditor
{
    private readonly Button _execute;
    private readonly ExecuteRoute? _runRoute;
    private readonly Func<decimal>? _reach;
    private CancellationTokenSource? _execution;

    public bool IsExecuting => _execution is not null;
    public event EventHandler? ExecutionFinished;

    private Control CreateExecutionRow()
    {
        var row = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var run = new Panel
        {
            Dock = DockStyle.Right, Width = 112, Padding = new Padding(3, 4, 3, 4),
            Visible = _runRoute is not null
        };
        _execute.Dock = DockStyle.Fill;
        run.Controls.Add(_execute);
        row.Controls.Add(Toolbar(_appendCurrent, _addPoint, _cancelRead));
        row.Controls.Add(run);
        return row;
    }

    public void CancelExecution()
    {
        if (_execution is not { IsCancellationRequested: false } execution) return;
        if (!IsDisposed && !Disposing)
        {
            _execute.Text = UiText.Get("停止中…");
            _execute.Enabled = false;
            _status.Text = UiText.Get("正在停止路径…");
        }
        execution.Cancel();
    }

    private async Task ToggleExecutionAsync()
    {
        if (IsExecuting)
        {
            CancelExecution();
            return;
        }
        if (_runRoute is null || IsReading || _buffer.Points.Count == 0) return;
        var request = new RouteExecutionRequest(ReadSettings(), _reach?.Invoke() ?? 5);
        using var cancellation = new CancellationTokenSource();
        _execution = cancellation;
        _execute.Text = UiText.Get("停止路径");
        _status.Text = UiText.Get("正在读取角色位置并执行路径…");
        var prefix = request.Route.Loop && request.Route.Points.Count > 1 ? UiText.Get("循环中 · ") : "";
        UpdateActionState();
        try
        {
            await _runRoute(request, new Progress<RouteExecutionProgress>(point =>
            {
                if (!IsDisposed && _execution == cancellation && !cancellation.IsCancellationRequested)
                    _status.Text = UiText.Format("{0}到达第 {1}/{2} 点，距离 {3:F2} 米。", prefix, point.PointNumber, point.PointCount, point.Distance);
            }), cancellation.Token);
            if (!IsDisposed)
                _status.Text = cancellation.IsCancellationRequested ? UiText.Get("路径已停止，键鼠已释放。") : UiText.Get("路径已执行完成，键鼠已释放。");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!IsDisposed) _status.Text = UiText.Get("路径已停止，键鼠已释放。");
        }
        catch (Exception error)
        {
            if (!IsDisposed) _status.Text = UiText.Get(error.Message);
        }
        finally
        {
            _execution = null;
            if (!IsDisposed && !Disposing)
            {
                _execute.Text = UiText.Get("执行路径");
                UpdateActionState();
                ExecutionFinished?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
