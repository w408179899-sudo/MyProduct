using System.Text.Json;
using System.Windows.Forms;

namespace AIEngine.Desktop;

sealed class ComparisonForm : Form
{
    public ComparisonForm(string project, JsonElement reports)
    {
        Text = project + " · 评价对比（最近 50 条）";
        Width = 1150;
        Height = 650;
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false
        };
        foreach (var title in new[] { "范围", "基线版本", "结论", "平均节省步数", "下界", "上界", "覆盖率", "独立组", "候选", "数据集", "报告" })
            grid.Columns.Add(title, title);
        var detail = new TextBox { Dock = DockStyle.Bottom, Height = 210, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both };
        var note = new Label
        {
            Dock = DockStyle.Top,
            Height = 42,
            Padding = new Padding(8),
            Text = reports.GetArrayLength() == 0 ? "暂无评价报告" :
            "仅在相同范围、数据集与基线下比较。区间来自配对重采样，负值表示退化。历史结果不代表当前发布状态，拟人程度未验证。"
        };
        foreach (var row in reports.EnumerateArray())
        {
            var m = row.GetProperty("metrics");
            string Value(string key) => m.ValueKind == JsonValueKind.Object && m.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.Number ? value.GetDouble().ToString("0.####") : "未验证";
            var i = grid.Rows.Add(row.GetProperty("scope").ToString(), row.GetProperty("baseline").ToString(),
                row.GetProperty("verdict").ToString(), Value("Mean"), Value("Lower"), Value("Upper"),
                Value("Coverage"), Value("Groups"), row.GetProperty("candidate").ToString(),
                row.GetProperty("dataset").ToString(), row.GetProperty("report").ToString());
            grid.Rows[i].Tag = JsonSerializer.Serialize(row, new JsonSerializerOptions { WriteIndented = true });
        }
        void UpdateDetails() => detail.Text = grid.CurrentRow?.Tag as string ?? "";
        grid.SelectionChanged += (_, _) => UpdateDetails();
        Shown += (_, _) => UpdateDetails();
        Controls.Add(grid);
        Controls.Add(detail);
        Controls.Add(note);
    }
}
