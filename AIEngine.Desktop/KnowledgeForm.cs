using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using AIEngine.Core;
namespace AIEngine.Desktop;

internal sealed class KnowledgeForm : Form
{
    readonly Label notice = new() { Dock = DockStyle.Bottom, Height = 54, Padding = new(12, 8, 0, 0) };
    readonly Label summary = new() { Dock = DockStyle.Top, Height = 56, Padding = new(12, 10, 0, 0) };
    readonly TextBox evidence = new() { Width = 220, PlaceholderText = "任务、验证报告或反例 ID" };
    readonly ListBox list = new() { Dock = DockStyle.Fill };
    readonly TextBox details = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.White };
    readonly CancellationTokenSource closed = new();
    readonly string project;
    KnowledgeDiff? preview;
    bool busy;

    public KnowledgeForm(string project)
    {
        this.project = project;
        Text = "AIEngine    /    知识包    ·    " + project;
        Font = new Font("Microsoft YaHei UI", 10);
        Size = new Size(1060, 680);
        MinimumSize = new Size(840, 500);
        StartPosition = FormStartPosition.CenterParent;
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new(10), BackColor = Color.FromArgb(24, 45, 61) };
        foreach (var (title, method) in new[] { ("重新预览", "preview"), ("应用差异", "apply"), ("开始验证", "test"), ("记录通过", "verify"), ("登记反例", "dispute") })
        {
            if (method == "test") bar.Controls.Add(evidence);
            var button = new Button { Text = title, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White };
            button.Click += async (_, _) => await Request(method);
            bar.Controls.Add(button);
        }
        var split = new SplitContainer { Dock = DockStyle.Fill, Width = 1000, SplitterDistance = 330, Padding = new(12) };
        split.Panel1.Controls.Add(list);
        split.Panel2.Controls.Add(details);
        list.SelectedIndexChanged += (_, _) => ShowItem();
        Controls.Add(split); Controls.Add(summary); Controls.Add(bar); Controls.Add(notice);
        Shown += async (_, _) => await Request("preview");
        FormClosed += (_, _) => closed.Cancel();
    }
    void ShowItem()
    {
        if (preview == null) return;
        var item = list.SelectedIndex < 0 ? null : preview.Candidate.Items[list.SelectedIndex];
        details.Text = JsonSerializer.Serialize(new
        {
            item,
            preview.Added,
            preview.Modified,
            preview.Removed,
            preview.Affected,
            preview.MissingFields,
            preview.AffectedModels
        }, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }).ReplaceLineEndings();
    }
    async Task<string> Query(AdminRequest r)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        timeout.CancelAfter(10000);
        return await Management.Query(r, timeout.Token);
    }
    async Task Request(string operation)
    {
        if (busy || closed.IsCancellationRequested) return;
        busy = true;
        try
        {
            int selected = list.SelectedIndex;
            if (operation != "preview")
            {
                if (preview == null || selected < 0 && operation != "apply") { notice.Text = "请先预览并选择知识条目"; return; }
                if (operation != "apply" && (preview.Affected.Length > 0 || string.IsNullOrWhiteSpace(evidence.Text)))
                { notice.Text = "请先应用差异并填写证据 ID"; return; }
                if (operation == "apply" && MessageBox.Show(this, $"应用 {preview.Affected.Length} 项变化？受影响的注册表将回退至机械策略。",
                   "确认知识包变更", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                var id = operation == "apply" ? "" : preview.Candidate.Items[selected].Rule.Id;
                var reply = await Query(new(Guid.NewGuid(), "knowledge-" + operation, project, Dataset: id, Digest: preview.Digest,
                    Scope: preview.Candidate.Manifest, ExpectedRevision: preview.Parent, CommandId: Guid.NewGuid(), Args: evidence.Text.Trim()));
                if (closed.IsCancellationRequested) return;
                var result = JsonSerializer.Deserialize<AdminResult>(reply)!;
                notice.Text = $"{result.Code}    修订 {result.Revision}    {result.Reason}";
                if (result.Code == "OK") evidence.Clear();
            }
            var raw = await Query(new(Guid.NewGuid(), "knowledge-preview", project));
            if (closed.IsCancellationRequested) return;
            preview = JsonSerializer.Deserialize<KnowledgeDiff>(raw)!;
            summary.Text = $"{preview.Candidate.Manifest}     当前修订 {preview.Parent}     受影响条目 {preview.Affected.Length}     缺失字段 {preview.MissingFields.Length}     关联模型 {preview.AffectedModels.Length}";
            list.Items.Clear();
            foreach (var i in preview.Candidate.Items) list.Items.Add($"{i.Status}    {i.Rule.Id}");
            if (list.Items.Count > 0) list.SelectedIndex = Math.Clamp(selected, 0, list.Items.Count - 1);
            ShowItem();
            if (operation == "preview") notice.Text = "知识验证依赖人工复核证据。此操作不授予执行权限。";
        }
        catch (Exception e) { if (!closed.IsCancellationRequested) { preview = null; notice.Text = "请检查 Worker 源码配置并重新预览    " + e.Message; } }
        finally { busy = false; }
    }
}
