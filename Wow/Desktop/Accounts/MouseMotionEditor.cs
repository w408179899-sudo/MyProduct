using Wow.Application.Accounts;
using Wow.Core.Input;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed class MouseMotionEditor : UserControl
{
    private sealed record Field(string Key, string Title, int Min, int Max, string Unit, int Scale,
        Func<MouseMotionSettings, int> Get, Func<MouseMotionSettings, int, MouseMotionSettings> Set);

    private readonly TabControl _groups = new() { Dock = DockStyle.Fill, Name = "motionSections" };
    private readonly List<Action<MouseMotionSettings>> _refresh = [];
    private readonly MotionPlot _plot = new() { Dock = DockStyle.Fill, Name = "motionPlot" };
    private readonly Label _result = Caption("", "motionResult");
    private readonly ComboBox _preset = new() { Width = 135, DropDownStyle = ComboBoxStyle.DropDownList, Name = "motionPreset" };
    private readonly CheckBox _auction = new() { AutoSize = true, Checked = true, Text = UiText.Get("拍卖模式"), Margin = new(6, 7, 4, 0) };
    private readonly NumericUpDown _latency = new() { Minimum = 1, Maximum = 150, Value = 4, Width = 64, Name = "motionLatency" };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private readonly Action _changed;
    private readonly Func<MouseTrial, CancellationToken, Task>? _live;
    private readonly Button _simulate = DesktopTheme.Button(UiText.Get("模拟测试"), "simulateMotion", true);
    private readonly Button _device = DesktopTheme.Button(UiText.Get("实机测试 · KMBox"), "liveMotion");
    private readonly Button _batch = DesktopTheme.Button(UiText.Get("叠加 100 条"), "overlayMotion");
    private readonly Button _reset = DesktopTheme.Button(UiText.Get("恢复默认"), "resetMotion");
    private CancellationTokenSource? _running;
    private bool _loading;
    internal MouseMotionSettings Profile { get; private set; } = new();

    private static Label Caption(string title, string name = "") => new()
    {
        Name = name, Text = UiText.Get(title), TextAlign = ContentAlignment.MiddleLeft,
        Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = SettingsPalette.Text
    };

    private static FlowLayoutPanel Bar(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    private static TableLayoutPanel Stack(params int[] heights)
    {
        var stack = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = heights.Length };
        stack.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var h in heights)
            stack.RowStyles.Add(h > 0 ? new RowStyle(SizeType.Absolute, h) : new RowStyle(SizeType.Percent, 100));
        return stack;
    }

    internal MouseMotionEditor(MouseMotionSettings profile, Action changed, Func<MouseTrial, CancellationToken, Task>? live)
    {
        Dock = DockStyle.Fill;
        _changed = changed;
        _live = live;
        AutoScroll = true;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, MinimumSize = new(880, 530), ColumnCount = 2,
            RowCount = 1, Padding = new(6) };
        layout.ColumnStyles.Add(new(SizeType.Percent, 44));
        layout.ColumnStyles.Add(new(SizeType.Percent, 56));
        var left = Stack(42, 0, 54);
        _preset.Items.AddRange(new object[] { UiText.Get("自然均衡"), UiText.Get("快速精准"), UiText.Get("自然缓慢"), UiText.Get("自定义") });
        _preset.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || _preset.SelectedIndex is < 0 or 3) return;
            Change(Preset(_preset.SelectedIndex));
        };
        _reset.Click += (_, _) => Change(new());
        left.Controls.Add(Bar(_preset, _reset), 0, 0);
        left.Controls.Add(_groups, 0, 1);
        var help = Caption("");
        left.Controls.Add(help, 0, 2);
        string[] tips = [ "标准差越大，快慢变化越明显。单次总时限包含回读、纠偏和到位确认。", "弧度控制偏离直线的幅度。起步和收尾越平滑，中段速度越快。", "容差只能收紧原有要求。拍卖重试只重移光标，不重复提交。", "步长过小或周期过长可能无法按时到达。建议先模拟，再实机测试。" ];
        _groups.SelectedIndexChanged += (_, _) => { if (_groups.SelectedIndex >= 0) help.Text = UiText.Get(tips[_groups.SelectedIndex]); };
        Section("速度与时长",
            new("Mean", "平均速度", 50, 200, "%", 1, s => s.Mean, (s, v) => s with { Mean = v }),
            new("Spread", "标准差", 0, 60, "%", 1, s => s.Spread, (s, v) => s with { Spread = v }),
            new("MinSpeed", "最低速度", 20, 100, "%", 1, s => s.MinSpeed, (s, v) => s with { MinSpeed = v }),
            new("MaxSpeed", "最高速度", 100, 300, "%", 1, s => s.MaxSpeed, (s, v) => s with { MaxSpeed = v }),
            new("BaseMs", "基础时长", 50, 400, "ms", 1, s => s.BaseMs, (s, v) => s with { BaseMs = v }),
            new("Distance", "距离系数", 0, 80, "ms/px", 100, s => s.Distance, (s, v) => s with { Distance = v }),
            new("MinMs", "最短轨迹", 50, 300, "ms", 1, s => s.MinMs, (s, v) => s with { MinMs = v }),
            new("MaxMs", "最长轨迹", 300, 800, "ms", 1, s => s.MaxMs, (s, v) => s with { MaxMs = v }),
            new("BudgetMs", "单次总时限", 400, MouseMotionSettings.MaximumBudgetMs, "ms", 1, s => s.BudgetMs, (s, v) => s with { BudgetMs = v }),
            new("Retries", "拍卖超时重试", 0, 3, "", 1, s => s.Retries, (s, v) => s with { Retries = v }));
        Section("移动轨迹",
            new("MinBend", "普通最小弧度", 0, 10, "px", 1, s => s.MinBend, (s, v) => s with { MinBend = v }),
            new("MaxBend", "普通最大弧度", 0, 30, "px", 1, s => s.MaxBend, (s, v) => s with { MaxBend = v }),
            new("BendRatio", "普通距离比例", 0, 100, "%", 10, s => s.BendRatio, (s, v) => s with { BendRatio = v }),
            new("RareChance", "大弧度概率", 0, 30, "%", 1, s => s.RareChance, (s, v) => s with { RareChance = v }),
            new("RareBend", "大弧度上限", 0, 100, "px", 1, s => s.RareBend, (s, v) => s with { RareBend = v }),
            new("RareRatio", "大弧度比例", 0, 200, "%", 10, s => s.RareRatio, (s, v) => s with { RareRatio = v }),
            new("EaseIn", "起步平滑度", 0, 100, "%", 1, s => s.EaseIn, (s, v) => s with { EaseIn = v }),
            new("EaseOut", "收尾平滑度", 0, 100, "%", 1, s => s.EaseOut, (s, v) => s with { EaseOut = v }));
        Section("纠偏与确认",
            new("Tolerance", "最大点位容差", 1, 3, "px", 1, s => s.Tolerance, (s, v) => s with { Tolerance = v }),
            new("StableMs", "到位稳定时间", 15, 100, "ms", 1, s => s.StableMs, (s, v) => s with { StableMs = v }),
            new("SettleMs", "轨迹结束等待", 10, 100, "ms", 1, s => s.SettleMs, (s, v) => s with { SettleMs = v }),
            new("RetryMs", "补移后等待", 10, 100, "ms", 1, s => s.RetryMs, (s, v) => s with { RetryMs = v }),
            new("IntervalMs", "途中纠偏间隔", 8, 60, "ms", 1, s => s.IntervalMs, (s, v) => s with { IntervalMs = v }),
            new("Strength", "途中纠偏强度", 10, 100, "%", 1, s => s.Strength, (s, v) => s with { Strength = v }),
            new("CorrectionCap", "单次纠偏上限", 1, 10, "px", 1, s => s.CorrectionCap, (s, v) => s with { CorrectionCap = v }),
            new("GapThreshold", "拍卖大偏差阈值", 5, 50, "px", 1, s => s.GapThreshold, (s, v) => s with { GapThreshold = v }),
            new("GapPercent", "大偏差纠正比例", 50, 100, "%", 1, s => s.GapPercent, (s, v) => s with { GapPercent = v }));
        Section("高级参数",
            new("Tick", "发送周期", 10, 50, "ms", 10, s => s.Tick, (s, v) => s with { Tick = v }),
            new("Step", "单轴最大步长", 2, 16, "", 1, s => s.Step, (s, v) => s with { Step = v }),
            new("FeedbackMs", "普通回读阈值", 10, 100, "ms", 1, s => s.FeedbackMs, (s, v) => s with { FeedbackMs = v }),
            new("AuctionMs", "拍卖回读阈值", 20, 150, "ms", 1, s => s.AuctionMs, (s, v) => s with { AuctionMs = v }),
            new("WaitMs", "回读等待上限", 100, 800, "ms", 1, s => s.WaitMs, (s, v) => s with { WaitMs = v }),
            new("LagMs", "延迟补偿", 0, 50, "ms", 1, s => s.LagMs, (s, v) => s with { LagMs = v }),
            new("Gain", "普通移动增益", 50, 200, "×", 100, s => s.Gain, (s, v) => s with { Gain = v }),
            new("AuctionGain", "拍卖移动增益", 50, 200, "×", 100, s => s.AuctionGain, (s, v) => s with { AuctionGain = v }));
        help.Text = UiText.Get(tips[0]);
        layout.Controls.Add(DesktopTheme.Card(left, SettingsPalette.Surface, new Padding(10)), 0, 0);
        var right = Stack(35, 0, 36, 40, 43, 32);
        right.Controls.Add(Caption("轨迹预览   ·   左键设置终点，右键设置模拟起点"), 0, 0);
        right.Controls.Add(_plot, 0, 1);
        right.Controls.Add(_result, 0, 2);
        right.Controls.Add(Bar(_auction, new Label { AutoSize = true, Text = UiText.Get("模拟回读 (ms)"), Margin = new(10, 7, 4, 0) }, _latency), 0, 3);
        right.Controls.Add(Bar(_simulate, _batch, _device), 0, 4);
        right.Controls.Add(Caption("实机从当前光标移向终点，只移动，不点击。"), 0, 5);
        layout.Controls.Add(DesktopTheme.Card(right, SettingsPalette.Surface, new Padding(10)), 1, 0);
        Controls.Add(layout);
        _device.Enabled = live is not null;
        _simulate.Click += async (_, _) => await TestAsync(false);
        _device.Click += async (_, _) => await TestAsync(true);
        _batch.Click += (_, _) => _result.Text = _plot.Overlay();
        _plot.Updated += ResetPreview;
        _auction.CheckedChanged += (_, _) => ResetPreview();
        _latency.ValueChanged += (_, _) => ResetPreview();
        _timer.Tick += (_, _) => _plot.Invalidate();
        VisibleChanged += (_, _) => { if (!Visible) _running?.Cancel(); };
        LoadProfile(profile);
    }

    private static MouseMotionSettings Preset(int index) => index switch
    {
        1 => new() { Mean = 130, Spread = 10, MaxBend = 2, RareChance = 1 },
        2 => new() { Mean = 85, Spread = 25, MaxBend = 8, RareChance = 5 },
        _ => new()
    };

    private void Section(string title, params Field[] fields)
    {
        var page = new TabPage(UiText.Get(title)) { AutoScroll = true };
        var rows = new TableLayoutPanel { Dock = DockStyle.Top, Height = fields.Length * 40 + 4,
            ColumnCount = 4, RowCount = fields.Length, Padding = new Padding(4, 2, 4, 2) };
        rows.ColumnStyles.Add(new(SizeType.Absolute, 133));
        rows.ColumnStyles.Add(new(SizeType.Percent, 100));
        rows.ColumnStyles.Add(new(SizeType.Absolute, 78));
        rows.ColumnStyles.Add(new(SizeType.Absolute, 68));
        for (int i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            rows.RowStyles.Add(new(SizeType.Absolute, 40));
            var slider = new TrackBar { Name = "motion" + f.Key, Minimum = f.Min, Maximum = f.Max,
                AutoSize = false, TickStyle = TickStyle.None, Dock = DockStyle.Fill, Margin = new(2, 8, 2, 2),
                LargeChange = Math.Max(1, (f.Max - f.Min) / 10), AccessibleName = UiText.Get(f.Title) };
            var number = new NumericUpDown { Name = slider.Name + "Value", Minimum = (decimal)f.Min / f.Scale,
                Maximum = (decimal)f.Max / f.Scale, Increment = 1m / f.Scale, Anchor = AnchorStyles.Left | AnchorStyles.Right,
                DecimalPlaces = f.Scale == 100 ? 2 : f.Scale == 10 ? 1 : 0, AccessibleName = slider.AccessibleName };
            rows.Controls.Add(Caption(f.Title), 0, i);
            rows.Controls.Add(slider, 1, i);
            rows.Controls.Add(number, 2, i);
            rows.Controls.Add(Caption(f.Unit), 3, i);
            _refresh.Add(s => { slider.Value = f.Get(s); number.Value = (decimal)slider.Value / f.Scale; });
            slider.ValueChanged += (_, _) => { if (!_loading) Change(f.Set(Profile, slider.Value)); };
            number.ValueChanged += (_, _) => { if (!_loading) Change(f.Set(Profile, (int)Math.Round(number.Value * f.Scale))); };
        }
        page.Controls.Add(rows);
        _groups.TabPages.Add(page);
    }

    private void Change(MouseMotionSettings profile)
    {
        var before = Profile;
        LoadProfile(profile);
        if (before != Profile) _changed();
    }

    internal void LoadProfile(MouseMotionSettings profile)
    {
        _loading = true;
        try
        {
            Profile = profile.Normalize();
            foreach (var refresh in _refresh) refresh(Profile);
            _preset.SelectedIndex = Profile == Preset(0) ? 0 : Profile == Preset(1) ? 1 : Profile == Preset(2) ? 2 : 3;
            ResetPreview();
        }
        finally { _loading = false; }
    }

    private void ResetPreview()
    {
        _plot.UpdateProfile(Profile, _auction.Checked);
        _result.Text = UiText.Get("调整参数后点击模拟测试，或叠加查看计划轨迹。");
    }

    private async Task TestAsync(bool live)
    {
        if (_running is not null || (live && _live is null)) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        _running = stop;
        var trial = new MouseTrial(Profile, _plot.Start, _plot.End, _auction.Checked, (int)_latency.Value);
        _plot.ShowTrial(trial);
        _result.Text = UiText.Get(live ? "正在连接绑定设备…" : "模拟中…");
        _groups.Enabled = _preset.Enabled = _reset.Enabled = _latency.Enabled = _auction.Enabled =
            _simulate.Enabled = _device.Enabled = _batch.Enabled = _plot.Enabled = false;
        _timer.Start();
        try
        {
            if (live) await _live!(trial, stop.Token);
            else await Task.Run(() => trial.SimulateAsync(stop.Token), stop.Token);
            if (!IsDisposed)
            {
                var p = trial.Trace.Last().Position;
                _result.Text = UiText.Format("已到位   {0:0} ms    ·    {1} 次移动    ·    偏差 {2}, {3} px",
                    trial.ElapsedMs, trial.Attempts, p.X - trial.Target.X, p.Y - trial.Target.Y);
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) _result.Text = ex is OperationCanceledException ? UiText.Get("测试已取消或超时") : ex.Message;
        }
        finally
        {
            _running = null;
            if (!IsDisposed)
            {
                _timer.Stop();
                _groups.Enabled = _preset.Enabled = _reset.Enabled = _latency.Enabled = _auction.Enabled =
                    _simulate.Enabled = _batch.Enabled = _plot.Enabled = true;
                _device.Enabled = _live is not null;
                _plot.Invalidate();
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _running?.Cancel(); _timer.Dispose(); }
        base.Dispose(disposing);
    }
}
