using System.Globalization;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed class CoordinateNavigationPage : UserControl
{
    private readonly TextBox _client = Field("navigationClientDirectory", dock: DockStyle.Fill);
    private readonly TextBox _x = Field("navigationX");
    private readonly TextBox _y = Field("navigationY");
    private readonly TextBox _z = Field("navigationZ");
    private readonly Button _browse = DesktopTheme.Button(UiText.Get("选择目录"));
    private readonly Button _read = DesktopTheme.Button(UiText.Get("读取当前位置"));
    private readonly Button _preview = DesktopTheme.Button(UiText.Get("预览路线"));
    private readonly Button _walk = DesktopTheme.Button(UiText.Get("开始寻路"), primary: true);
    private readonly Button _stop = DesktopTheme.Button(UiText.Get("停止"));
    private readonly Button _radar = DesktopTheme.Button(UiText.Get("打开雷达"), "navigationOpenRadar");
    private readonly Label _status = new()
    {
        Name = "navigationStatus", Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft
    };
    private readonly Label _position = new()
    {
        Name = "navigationPosition", Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft
    };
    private readonly TextBox _route = new()
    {
        Name = "navigationWaypoints", Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, BackColor = SettingsPalette.Input
    };
    private readonly NavigateToCoordinate? _navigate;
    private readonly Func<CancellationToken, Task<RoutePosition>>? _readPosition;
    private CancellationTokenSource? _operation;

    public CoordinateNavigationPage(NavigateToCoordinate? navigate, Func<CancellationToken, Task<RoutePosition>>? readPosition,
        Action<string, HuntRoutePoint?, Action<HuntRoutePoint>>? openRadar = null)
    {
        _navigate = navigate;
        _readPosition = readPosition;
        Dock = DockStyle.Fill;
        _client.Text = WowClientDirectory.Find() ?? "";
        _status.Text = UiText.Get("输入同一张地图上的世界坐标 XYZ。");
        _position.Text = UiText.Get("当前位置");
        _read.Name = "navigationReadPosition";
        _preview.Name = "navigationPreview";
        _walk.Name = "navigationWalk";
        _stop.Name = "navigationStop";

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new(14) };
        for (var row = 0; row < 5; row++) layout.RowStyles.Add(new(SizeType.Absolute, 40));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        var client = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
        client.ColumnStyles.Add(new(SizeType.AutoSize));
        client.ColumnStyles.Add(new(SizeType.Percent, 100));
        client.ColumnStyles.Add(new(SizeType.AutoSize));
        client.Controls.Add(new Label { Text = UiText.Get("客户端目录"), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        client.Controls.Add(_client, 1, 0);
        client.Controls.Add(_browse, 2, 0);
        layout.Controls.Add(client, 0, 0);
        layout.Controls.Add(_position, 0, 1);
        layout.Controls.Add(Row(Axis("X"), _x, Axis("Y"), _y, Axis("Z"), _z), 0, 2);
        layout.Controls.Add(Row(_read, _preview, _walk, _stop, _radar), 0, 3);
        layout.Controls.Add(_status, 0, 4);
        layout.Controls.Add(_route, 0, 5);
        Controls.Add(layout);

        _browse.Click += (_, _) =>
        {
            using var folder = new FolderBrowserDialog { Description = UiText.Get("选择魔兽世界安装目录"), SelectedPath = _client.Text };
            if (folder.ShowDialog(this) == DialogResult.OK) _client.Text = folder.SelectedPath;
        };
        _read.Click += async (_, _) => await RunAsync(async token =>
        {
            var pos = await _readPosition!(token);
            if (IsDisposed) return;
            ShowPosition(pos);
            _x.Text = FormatAxis(pos.Point.X);
            _y.Text = FormatAxis(pos.Point.Y);
            _z.Text = FormatAxis(pos.Point.Z);
            _route.Clear();
            _status.Text = UiText.Get("当前位置已填入 XYZ。");
        });
        _preview.Click += async (_, _) => await NavigateAsync(walk: false);
        _walk.Click += async (_, _) => await NavigateAsync(walk: true);
        _stop.Click += (_, _) => Cancel();
        _radar.Visible = openRadar is not null;
        _radar.Click += (_, _) =>
        {
            HuntRoutePoint? destination = TryParseAxis(_x, out var x) && TryParseAxis(_y, out var y) && TryParseAxis(_z, out var z)
                ? new(x, y, z) : null;
            openRadar?.Invoke(ClientDirectory, destination, point =>
            {
                _x.Text = FormatAxis(point.X);
                _y.Text = FormatAxis(point.Y);
                _z.Text = FormatAxis(point.Z);
                _route.Clear();
                _status.Text = UiText.Get("已从雷达填入目标坐标。");
            });
        };
        UpdateControls();
    }

    internal bool IsRunning => _operation is not null;
    internal string ClientDirectory => _client.Text.Trim();
    internal event EventHandler? ExecutionFinished;

    internal void Cancel()
    {
        if (_operation is not { IsCancellationRequested: false } operation) return;
        _status.Text = UiText.Get("正在停止…");
        _stop.Enabled = false;
        operation.Cancel();
    }

    private Task NavigateAsync(bool walk) => RunAsync(async token =>
    {
        _route.Clear();
        var destination = new HuntRoutePoint(ParseAxis(_x, "X"), ParseAxis(_y, "Y"), ParseAxis(_z, "Z"));
        CoordinateRoute? planned = null;
        RouteExecutionProgress? stoppedAt = null;
        var updates = new NavigationPageProgress(this, update =>
        {
            if (IsDisposed || _operation?.Token != token || token.IsCancellationRequested) return;
            _status.Text = UiText.Get(update.Message);
            if (update.PlanningStart is { } position)
                _position.Text = UiText.Format("规划起点 · 地图 {0} · {1}", position.MapId, FormatPoint(position.Point));
            if (update.Route is { } route)
            {
                planned = route;
                _position.Text = UiText.Format("规划起点 · 地图 {0} · {1}", route.MapId, FormatPoint(route.Start));
                _route.Lines = route.Waypoints.Select((point, index) => $"{index + 1,3}   {FormatPoint(point)}").ToArray();
            }
            if (update.Movement is { } movement)
            {
                ShowPosition(movement.Position);
                if (movement.PointNumber == movement.PointCount) stoppedAt = movement;
            }
        });
        await _navigate!(new(_client.Text.Trim(), destination, walk), updates, token);
        if (IsDisposed) return;
        _status.Text = stoppedAt is { } stop ? UiText.Format("已停稳 · 距规划终点 {0:F2} 码", stop.Distance) :
            planned is { Waypoints.Count: 0 } || walk ? UiText.Get("角色已在目标附近。") : UiText.Get("路线预览已生成。");
    });

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (IsRunning) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        UpdateControls();
        _status.Text = UiText.Get("正在读取角色位置…");
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed) _status.Text = operation.IsCancellationRequested ? UiText.Get("已停止。") : UiText.Get("读取角色位置超时。");
        }
        catch (Exception error) when (AccountEditDialogs.IsSetupError(error))
        {
            if (!IsDisposed) _status.Text = UiText.Get(error.Message);
        }
        finally
        {
            _operation = null;
            if (!IsDisposed)
            {
                UpdateControls();
                ExecutionFinished?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void UpdateControls()
    {
        _client.Enabled = _browse.Enabled = _x.Enabled = _y.Enabled = _z.Enabled = !IsRunning;
        _read.Enabled = !IsRunning && _readPosition is not null;
        _preview.Enabled = _walk.Enabled = !IsRunning && _navigate is not null;
        _stop.Enabled = IsRunning;
        _radar.Enabled = !IsRunning;
    }

    private void ShowPosition(RoutePosition position) =>
        _position.Text = UiText.Format("当前位置 · 地图 {0} · {1}", position.MapId, FormatPoint(position.Point));

    private static string FormatAxis(decimal value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string FormatPoint(HuntRoutePoint p) => $"X {FormatAxis(p.X)}   Y {FormatAxis(p.Y)}   Z {FormatAxis(p.Z)}";
    private static decimal ParseAxis(TextBox field, string name) =>
        TryParseAxis(field, out var value)
            ? value : throw new FormatException(UiText.Format("请输入有效的 {0} 坐标，使用小数点。", name));
    private static bool TryParseAxis(TextBox field, out decimal value) => decimal.TryParse(field.Text.Trim(),
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    private static TextBox Field(string name, DockStyle dock = DockStyle.None) =>
        new() { Name = name, Width = 110, Dock = dock, BackColor = SettingsPalette.Input };
    private static Label Axis(string name) => new() { Text = name, AutoSize = true, Margin = new(6, 7, 2, 0) };
    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    private sealed class NavigationPageProgress(Control owner, Action<CoordinateNavigationProgress> update)
        : IProgress<CoordinateNavigationProgress>
    {
        public void Report(CoordinateNavigationProgress value)
        {
            if (owner.IsDisposed) return;
            if (owner.InvokeRequired) owner.Invoke(() => update(value));
            else update(value);
        }
    }
}
