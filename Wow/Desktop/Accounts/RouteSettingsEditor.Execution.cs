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
        var row = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Top, AutoSize = true, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.Controls.Add(Toolbar(_appendCurrent, _addPoint, _cancelRead), 0, 0);
        row.Controls.Add(_execute, 1, 0);
        return row;
    }

    public void CancelExecution()
    {
        if (_execution is not { IsCancellationRequested: false } execution) return;
        if (!IsDisposed && !Disposing)
        {
            _execute.Text = "停止中…";
            _execute.Enabled = false;
            _status.Text = "正在停止路径…";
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
        _execute.Text = "停止路径";
        _status.Text = "正在读取角色位置并执行路径…";
        var prefix = request.Route.Loop && request.Route.Points.Count > 1 ? "循环中 · " : "";
        UpdateActionState();
        try
        {
            await _runRoute(request, new Progress<RouteExecutionProgress>(point =>
            {
                if (!IsDisposed && _execution == cancellation && !cancellation.IsCancellationRequested)
                    _status.Text = $"{prefix}到达第 {point.PointNumber}/{point.PointCount} 点，距离 {point.Distance:F2} 米。";
            }), cancellation.Token);
            if (!IsDisposed)
                _status.Text = cancellation.IsCancellationRequested ? "路径已停止，键鼠已释放。" : "路径已执行完成，键鼠已释放。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!IsDisposed) _status.Text = "路径已停止，键鼠已释放。";
        }
        catch (Exception error)
        {
            if (!IsDisposed) _status.Text = error.Message;
        }
        finally
        {
            _execution = null;
            if (!IsDisposed && !Disposing)
            {
                _execute.Text = "执行路径";
                UpdateActionState();
                ExecutionFinished?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
