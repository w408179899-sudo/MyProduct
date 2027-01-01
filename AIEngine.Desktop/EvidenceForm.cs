using AIEngine.Core;
using System.Text.Json;
namespace AIEngine.Desktop;

internal sealed class EvidenceForm : Form
{
    readonly Button previous = new() { Text = "上一页" };
    readonly Button next = new() { Text = "下一页" };
    readonly Button find = new() { Text = "查决策" };
    readonly TextBox key = new() { Width = 230, PlaceholderText = "决策 ID" };
    readonly TextBox body = new() { ReadOnly = true, Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false };
    readonly Label status = new() { AutoSize = true, Padding = new(4, 5, 0, 0) };
    readonly CancellationTokenSource closing = new();
    readonly Stack<long> history = new();
    readonly AdminRequest request;
    string prev = "", following = "";
    long cursor, forward;
    bool busy;
    public EvidenceForm(AdminRequest request)
    {
        this.request = request;
        bool trace = request.Method == "trace";
        Text = trace ? $"决策回放 / {request.Project} / {request.Instance} / {request.Session} / {request.Episode}" : $"隔离记录 / {request.Project}";
        Font = new Font("Microsoft YaHei UI", 10);
        Size = new(900, 650);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        bar.Controls.AddRange([previous, next, key, find, status]);
        Controls.Add(body); Controls.Add(bar);
        key.Visible = find.Visible = trace;
        previous.Click += async (_, _) => await Fetch(prev, -1);
        next.Click += async (_, _) => await Fetch(following, 1);
        find.Click += async (_, _) => await Fetch(key.Text.Trim(), 0);
        Shown += async (_, _) => await Fetch("", 0);
        FormClosed += (_, _) => closing.Cancel();
    }
    async Task Fetch(string id, int direction)
    {
        if (busy) return;
        busy = true;
        previous.Enabled = next.Enabled = find.Enabled = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        timeout.CancelAfter(5000);
        bool trace = request.Method == "trace";
        try
        {
            var page = trace || direction == 0 ? 0 : direction > 0 ? forward : history.Peek();
            var json = await Management.Query(request with { Id = Guid.NewGuid(), Scope = id, ExpectedRevision = page }, timeout.Token);
            if (IsDisposed) return;
            var row = Wire.Parse(json);
            if (trace)
            {
                prev = row.GetProperty("previous").GetString() ?? "";
                following = row.GetProperty("next").GetString() ?? "";
                key.Text = row.S("id");
                var p = row.GetProperty("decision").GetProperty("payload");
                string Show(string name) => p.TryGetProperty(name, out var field) ? field.GetString() ?? "无" : "无";
                status.Text = $"{row.GetProperty("position")} / {row.GetProperty("total")}   缺项 {row.GetProperty("missing").GetArrayLength()}";
                body.Text = $"机械 {Show("baseline")}    建议 {Show("suggestion")}    选择 {Show("selected")}    来源 {Show("source")}\r\n\r\n" + json.ReplaceLineEndings();
            }
            else
            {
                forward = row.GetProperty("next").GetInt64();
                if (direction > 0) history.Push(cursor);
                if (direction < 0) history.Pop();
                cursor = page;
                var rows = row.GetProperty("rows");
                status.Text = $"第 {history.Count + 1} 页    {rows.GetArrayLength()} 条";
                body.Lines = rows.EnumerateArray().Select(x => $"{x.GetProperty("id")}    {x.S("reason")}    {x.S("location")}").ToArray();
            }
        }
        catch (Exception e) { if (!IsDisposed) status.Text = "未更新  " + e.Message; }
        finally
        {
            busy = false;
            if (!IsDisposed)
            {
                previous.Enabled = trace ? prev != "" : history.Count > 0;
                next.Enabled = trace ? following != "" : forward != 0;
                find.Enabled = true;
            }
        }
    }
}
