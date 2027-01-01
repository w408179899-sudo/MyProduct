using AIEngine.Core;
using System.Text.Json;
using System.Drawing;
using System.Windows.Forms;

namespace AIEngine.Desktop;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Contains("--probe"))
        {
            var text = Management.Query(new(Guid.NewGuid(), "overview", "sandbox"), CancellationToken.None).GetAwaiter().GetResult();
            using var report = JsonDocument.Parse(text);
            var jobs = Management.Query(new(Guid.NewGuid(), "work", "sandbox"), CancellationToken.None).GetAwaiter().GetResult();
            var reports = Management.Query(new(Guid.NewGuid(), "reports", "sandbox"), CancellationToken.None).GetAwaiter().GetResult();
            using var comparison = new ComparisonForm("sandbox", Wire.Parse(reports));
            comparison.PerformLayout();
            using var dashboard = new MainForm();
            using var operations = new JobForm("sandbox");
            using var daily = new DayForm("sandbox");
            daily.PerformLayout();
            using var evidence = new EvidenceForm(new(Guid.NewGuid(), "trace", "sandbox"));
            evidence.PerformLayout();
            dashboard.PerformLayout();
            operations.PerformLayout();
            using var instance = new InstanceForm("sandbox");
            using var knowledge = new KnowledgeForm("sandbox");
            instance.PerformLayout();
            knowledge.PerformLayout();
            return report.RootElement.TryGetProperty("totals", out _) && JsonSerializer.Deserialize<WorkItem[]>(jobs) != null ? 0 : 1;
        }
        Application.Run(new MainForm());
        return 0;
    }
}

public sealed class MainForm : Form
{
    readonly TextBox project = new() { Text = "sandbox", Width = 180 };
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 40, Padding = new(12, 8, 0, 0) };
    readonly ListView list = new() { Dock = DockStyle.Fill, FullRowSelect = true, View = View.Details, HideSelection = false, MultiSelect = false };
    readonly TextBox details = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        Font = new Font("Consolas", 10),
        WordWrap = false,
        BackColor = Color.White,
        BorderStyle = BorderStyle.None
    };
    readonly Label totals = new()
    {
        Dock = DockStyle.Top,
        Height = 56,
        Padding = new(16, 14, 0, 0),
        ForeColor = Color.FromArgb(0, 95, 87),
        Font = new Font("Microsoft YaHei UI", 11, FontStyle.Bold)
    };
    readonly System.Windows.Forms.Timer refresh = new() { Interval = 3000 };
    readonly CancellationTokenSource closing = new();
    bool busy;
    public MainForm()
    {
        Text = "AIEngine  /  实验与回放";
        BackColor = Color.FromArgb(242, 246, 247);
        Font = new Font("Microsoft YaHei UI", 10);
        MinimumSize = new Size(900, 550); Size = new Size(1180, 700);
        StartPosition = FormStartPosition.CenterScreen;
        var header = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 68, Padding = new(12, 15, 0, 0), BackColor = Color.FromArgb(24, 45, 61) };
        header.Controls.Add(new Label { Text = "AIEngine     /     项目", AutoSize = true, ForeColor = Color.White, Padding = new(0, 5, 8, 0) });
        header.Controls.Add(project);
        foreach (var pair in new[] { ("刷新", "overview"), ("导入日志", "segments"), ("回放所选任务", "replay"), ("查决策", "trace"), ("隔离记录", "quarantine"), ("评价对比", "reports") })
        {
            var button = new Button { Text = pair.Item1, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White, Margin = new(10, 1, 0, 0) };
            button.Click += async (_, _) => await LoadView(pair.Item2);
            header.Controls.Add(button);
        }
        var day = new Button { Text = "项目日报", AutoSize = true, BackColor = Color.White };
        day.Click += (_, _) => { using var form = new DayForm(project.Text.Trim()); form.ShowDialog(this); };
        header.Controls.Add(day);
        var jobs = new Button { Text = "训练与版本", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White, Margin = new(10, 1, 0, 0) };
        jobs.Click += (_, _) => { using var form = new JobForm(project.Text.Trim()); form.ShowDialog(this); };
        header.AutoSize = true;
        header.Controls.Add(jobs);
        var knowledge = new Button { Text = "知识包", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White, Margin = new(10, 1, 0, 0) };
        knowledge.Click += (_, _) => { using var form = new KnowledgeForm(project.Text.Trim()); form.ShowDialog(this); };
        header.Controls.Add(knowledge);
        var instance = new Button { Text = "实例控制", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White, Margin = new(10, 1, 0, 0) };
        instance.Click += (_, _) => { using var form = new InstanceForm(project.Text.Trim()); form.ShowDialog(this); };
        header.Controls.Add(instance);
        var resources = new Button { Text = "训练预算", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White, Margin = new(10, 1, 0, 0) };
        resources.Click += async (_, _) => await LoadView("budget");
        header.Controls.Add(resources);
        list.Columns.Add("会话", 245); list.Columns.Add("任务", 95); list.Columns.Add("事件", 65); list.Columns.Add("实例", 110);
        list.DoubleClick += async (_, _) => await LoadView("replay");
        var split = new SplitContainer { Dock = DockStyle.Fill, Width = 1140, SplitterDistance = 520, Padding = new(12), SplitterWidth = 10 };
        split.Panel1.Controls.Add(list); split.Panel2.Controls.Add(details);
        Controls.Add(split); Controls.Add(totals); Controls.Add(status); Controls.Add(header);
        Shown += async (_, _) => { await LoadView("overview"); refresh.Start(); };
        refresh.Tick += async (_, _) => await LoadView("overview");
        FormClosed += (_, _) => { refresh.Dispose(); closing.Cancel(); };
    }
    async Task LoadView(string method)
    {
        if (busy || closing.IsCancellationRequested) return;
        var selected = list.SelectedItems.Count == 1 ? list.SelectedItems[0] : null;
        if (method is "replay" or "trace" && selected == null) { status.Text = "请选择一场任务"; return; }
        if (method is "trace" or "quarantine")
        {
            using var form = new EvidenceForm(new(Guid.NewGuid(), method, project.Text.Trim(), selected?.Text ?? "", selected?.SubItems[1].Text ?? "", Instance: selected?.SubItems[3].Text ?? ""));
            form.ShowDialog(this);
            return;
        }
        busy = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            timeout.CancelAfter(5000);
            var active = project.Text.Trim();
            var json = await Management.Query(new(Guid.NewGuid(), method, active, selected?.Text ?? "", selected?.SubItems[1].Text ?? "", Instance: selected?.SubItems[3].Text ?? ""), timeout.Token);
            if (closing.IsCancellationRequested || active != project.Text.Trim()) return;
            if (method == "reports")
            {
                using var comparison = new ComparisonForm(active, Wire.Parse(json));
                comparison.ShowDialog(this);
                return;
            }
            if (method == "segments")
            {
                var files = Wire.Parse(json);
                if (files.GetArrayLength() == 0) { status.Text = "当前项目没有已登记日志"; return; }
                if (files.GetArrayLength() != 1) { status.Text = "请按项目登记单个日志段"; return; }
                var file = files[0];
                var prompt = $"项目 {active}\r\n文件 ID {file.S("Id")}\r\n清单 {file.S("Manifest")}\r\n大小 {file.GetProperty("Bytes")} 字节\r\n摘要 {file.S("Digest")}";
                if (MessageBox.Show(this, prompt, "导入已登记日志", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                using var write = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
                write.CancelAfter(30000);
                var command = new AdminRequest(Guid.NewGuid(), "import-segment", active, Scope: file.S("Id"), Digest: file.S("Digest"), CommandId: Guid.NewGuid());
                details.Text = $"导入状态未知，请刷新项目核对。命令 {command.CommandId}";
                var result = JsonSerializer.Deserialize<AdminResult>(await Management.Query(command, write.Token))!;
                if (closing.IsCancellationRequested) return;
                details.Text = result.Code + " " + result.Reason;
                if (result.Code == "OK")
                {
                    var stats = Wire.Parse(result.Payload);
                    details.Text = $"已读 {stats.GetProperty("Watermark")} 字节    新增 {stats.GetProperty("Inserted")}    重复 {stats.GetProperty("Duplicate")}    缺口事件 {stats.GetProperty("Gaps")}    隔离 {stats.GetProperty("Quarantined")}";
                }
                status.Text = "导入回执  " + result.Code;
                return;
            }
            if (method == "overview")
            {
                var root = Wire.Parse(json);
                var counts = root.GetProperty("totals");
                totals.Text = $"事件  {counts.GetProperty("events")}      隔离  {counts.GetProperty("invalid")}      冲突  {counts.GetProperty("conflicts")}      数据集  {counts.GetProperty("datasets")}      作业  {counts.GetProperty("jobs")}";
                list.BeginUpdate();
                var key = selected?.Name;
                list.Items.Clear();
                foreach (var e in root.GetProperty("rows").EnumerateArray())
                {
                    var item = new ListViewItem(new[] { e.S("session"), e.S("episode"), e.GetProperty("events").ToString(), e.S("instance") });
                    item.Name = e.GetRawText();
                    list.Items.Add(item); item.Selected = item.Name == key;
                }
                list.EndUpdate();
            }
            else details.Text = json.ReplaceLineEndings();
            status.Text = $"只读连接    ·    最近刷新 {DateTime.Now:T}    ·    仅供离线实验";
        }
        catch (Exception ex) when (!closing.IsCancellationRequested)
        { status.Text = "未取得最新数据    ·    " + ex.Message; totals.Text = "连接未知，请检查 Worker serve 是否运行"; }
        catch (OperationCanceledException) { }
        finally { busy = false; }
    }
}
