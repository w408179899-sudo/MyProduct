using AIEngine.Core;
using System.Text.Json;
using System.Windows.Forms;
using System.Drawing;

namespace AIEngine.Desktop;

internal sealed class JobForm : Form
{
    readonly string project;
    readonly ListView list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
    readonly Label message = new() { Dock = DockStyle.Bottom, Height = 48, Padding = new(12, 8, 0, 0) };
    readonly TextBox reason = new() { Width = 250, PlaceholderText = "回滚原因（必填）" };
    readonly System.Windows.Forms.Timer poll = new() { Interval = 2000 };
    readonly CancellationTokenSource closed = new();
    bool busy;
    public JobForm(string project)
    {
        this.project = project;
        Text = $"AIEngine   /   训练与版本    ·    {project}";
        Font = new Font("Microsoft YaHei UI", 10);
        Size = new Size(1100, 600);
        MinimumSize = new Size(850, 440);
        StartPosition = FormStartPosition.CenterParent;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new(10), BackColor = Color.FromArgb(24, 45, 61) };
        foreach (var (title, method) in new[] { ("刷新", "work"), ("训练所选数据集", "submit"), ("暂停", "pause"), ("恢复", "resume"), ("回滚所选版本", "rollback") })
        {
            if (method == "rollback") bar.Controls.Add(reason);
            var button = new Button { Text = title, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White };
            button.Click += async (_, _) => await Request(method);
            bar.Controls.Add(button);
        }
        foreach (var (name, width) in new[] { ("类型", 90), ("标识", 290), ("状态或版本", 160), ("修订", 65), ("清单、检查点或前一版本", 430) })
            list.Columns.Add(name, width);
        Controls.Add(list); Controls.Add(bar); Controls.Add(message);
        poll.Tick += async (_, _) => await Request("work", true);
        Shown += async (_, _) => { await Request("work"); if (!closed.IsCancellationRequested) poll.Start(); };
        FormClosed += (_, _) => { poll.Dispose(); closed.Cancel(); };
    }
    async Task Request(string method, bool background = false)
    {
        if (busy || closed.IsCancellationRequested) return;
        busy = true;
        try
        {
            var selected = list.SelectedItems.Count == 1 ? list.SelectedItems[0].Tag as WorkItem : null;
            if (method != "work")
            {
                string kind = method switch { "submit" => "dataset", "rollback" => "release", _ => "job" };
                if (selected == null || selected.Kind != kind) { message.Text = "请先选择对应行    " + kind; return; }
                if (method == "rollback" && (string.IsNullOrWhiteSpace(reason.Text) || selected.Detail.Length == 0))
                { message.Text = "回滚需要填写原因，并且有可用的前一版本"; return; }
                if (method == "rollback" && MessageBox.Show(this, $"将 {selected.Name} 回滚到 {selected.Detail}？",
                    "确认版本回滚", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                var cmd = new AdminRequest(Guid.NewGuid(), method, project, Scope: selected.Name, ExpectedRevision: selected.Revision,
                    CommandId: Guid.NewGuid(), Args: method == "rollback" ? reason.Text.Trim() : "");
                var answer = JsonSerializer.Deserialize<AdminResult>(await Query(cmd))!;
                if (closed.IsCancellationRequested) return;
                message.Text = $"{answer.Code}    {answer.Payload}    修订 {answer.Revision}    {answer.Reason}";
            }
            var items = JsonSerializer.Deserialize<WorkItem[]>(await Query(new(Guid.NewGuid(), "work", project)))!;
            if (closed.IsCancellationRequested) return;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (var row in items)
                {
                    var item = list.Items.Add(new ListViewItem([row.Kind, row.Name, row.Status, row.Revision.ToString(), row.Detail]) { Tag = row });
                    item.Selected = selected?.Kind == row.Kind && selected.Name == row.Name;
                }
            }
            finally { list.EndUpdate(); }
            if (!background && method == "work") message.Text = "训练仅生成候选。暂停使旧作业无法提交，恢复后重新训练。";
        }
        catch (Exception e) { if (!closed.IsCancellationRequested) message.Text = "回执或刷新未知，请重读状态    " + e.Message; }
        finally { busy = false; }
    }
    async Task<string> Query(AdminRequest r)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        timeout.CancelAfter(5000);
        return await Management.Query(r, timeout.Token);
    }
}
