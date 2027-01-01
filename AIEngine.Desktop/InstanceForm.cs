using AIEngine.Core;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
namespace AIEngine.Desktop;

internal sealed class InstanceForm : Form
{
    readonly string project;
    readonly TextBox id = new() { Width = 200, Text = "demo" };
    readonly Button disable = new() { Text = "立即停用 AI", AutoSize = true, Enabled = false, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(255, 220, 204) };
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 48, Padding = new(14, 8, 0, 0) };
    readonly Label title = new() { Dock = DockStyle.Top, Height = 65, Padding = new(16, 14, 0, 0), ForeColor = Color.FromArgb(0, 95, 87), Font = new Font("Microsoft YaHei UI", 12, FontStyle.Bold) };
    readonly ListView details = new() { View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None };
    readonly CancellationTokenSource closed = new();
    readonly System.Windows.Forms.Timer refresh = new() { Interval = 1000 };
    InstanceHealth? current;
    bool busy;
    string receipt = "";
    public InstanceForm(string project)
    {
        this.project = project;
        Text = "AIEngine    /    实例控制    ·    " + project;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(980, 580);
        MinimumSize = new Size(700, 480);
        Font = new Font("Microsoft YaHei UI", 10);
        var header = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new(12), BackColor = Color.FromArgb(24, 45, 61) };
        header.Controls.Add(new Label { Text = "实例 ID", ForeColor = Color.White, AutoSize = true, Padding = new(0, 4, 8, 0) });
        header.Controls.Add(id);
        var query = new Button { Text = "查询宿主", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White };
        query.Click += async (_, _) => await Read(false);
        disable.Click += async (_, _) => await Read(true);
        header.Controls.Add(query);
        header.Controls.Add(disable);
        id.TextChanged += (_, _) => { current = null; receipt = ""; disable.Enabled = false; title.Text = "等待宿主确认"; details.Items.Clear(); };
        details.Columns.Add("指标", 155); details.Columns.Add("宿主回执", 770);
        Controls.Add(details); Controls.Add(status); Controls.Add(title); Controls.Add(header);
        refresh.Tick += async (_, _) => await Read(false);
        Shown += async (_, _) => { refresh.Start(); await Read(false); };
        FormClosed += (_, _) => { refresh.Dispose(); closed.Cancel(); };
    }

    async Task Read(bool revoke)
    {
        string instance = id.Text.Trim();
        if (busy || closed.IsCancellationRequested || instance == "" || revoke && current == null) return;
        busy = true;
        disable.Enabled = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
            timeout.CancelAfter(3000);
            if (revoke && current is { } live)
            {
                title.Text = "正在交接控制权";
                var request = new AdminRequest(Guid.NewGuid(), "disable", project, Session: live.Session, Instance: instance,
                    ExpectedRevision: live.Epoch, CommandId: Guid.NewGuid());
                var result = JsonSerializer.Deserialize<AdminResult>(await Management.Query(request, timeout.Token))!;
                if (instance != id.Text.Trim() || closed.IsCancellationRequested) return;
                receipt = result.Code == "OK" ? $"已收到停用回执    版本 {result.Revision}" : $"未停用    {result.Code}    {result.Reason}";
            }
            var value = await Management.Query(new(Guid.NewGuid(), "health", project, Instance: instance), timeout.Token);
            if (instance != id.Text.Trim() || closed.IsCancellationRequested) return;
            var row = JsonSerializer.Deserialize<InstanceHealth>(value)!;
            if (current != null && current.Session != row.Session) receipt = "";
            current = row;
            title.Text = row.Status switch { "Reconciling" => "等待未决动作对账", "Mechanical" => "机械运行", "Shadow" => "影子观察，机械执行", _ => "状态未知" };
            details.BeginUpdate();
            try
            {
                details.Items.Clear();
                void Add(string label, object? text) => details.Items.Add(new ListViewItem([label, text?.ToString() ?? "—"]));
                Add("当前等级", row.Level); Add("控制版本", row.Epoch); Add("会话", row.Session); Add("画像", row.Profile);
                Add("请求的模型包", row.Desired); Add("生效的模型", row.Active); Add("加载错误", row.Error);
                Add("未决动作", row.Pending); Add("机械提交", row.Decisions); Add("影子回答", row.ShadowAnswers);
            }
            finally { details.EndUpdate(); }
            status.Text = $"宿主直连    {DateTime.Now:T}    {receipt}";
            disable.Enabled = row.Level != "Off";
        }
        catch (Exception e)
        {
            if (closed.IsCancellationRequested) return;
            current = null;
            title.Text = "宿主状态未知，不能确认已停用";
            details.Items.Clear();
            status.Text = e.Message;
        }
        finally { busy = false; }
    }
}
