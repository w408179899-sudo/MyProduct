using AIEngine.Core;
namespace AIEngine.Desktop;

internal sealed class DayForm : Form
{
    readonly DateTimePicker date = new() { Format = DateTimePickerFormat.Short, Width = 130 };
    readonly ComboBox zones = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
    readonly TextBox view = new() { ReadOnly = true, Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical };
    readonly Button export = new() { Text = "导出", Enabled = false };
    readonly Button load = new() { Text = "生成日报" };
    readonly CancellationTokenSource closing = new();
    string? report;
    public DayForm(string project)
    {
        Text = "项目日报 / " + project;
        Size = new(740, 460);
        Font = new Font("Microsoft YaHei UI", 10);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        foreach (var tz in TimeZoneInfo.GetSystemTimeZones()) zones.Items.Add(tz.Id);
        zones.SelectedItem = TimeZoneInfo.Local.Id;
        bar.Controls.AddRange([date, zones, load, export]);
        Controls.Add(view);
        Controls.Add(bar);
        date.ValueChanged += (_, _) => ResetView();
        zones.SelectedIndexChanged += (_, _) => ResetView();
        FormClosed += (_, _) => closing.Cancel();
        load.Click += async (_, _) =>
        {
            load.Enabled = date.Enabled = zones.Enabled = false;
            ResetView();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            timeout.CancelAfter(15000);
            try
            {
                var json = await Management.Query(new(Guid.NewGuid(), "day", project, Scope: date.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), Args: zones.Text), timeout.Token);
                if (closing.IsCancellationRequested) return;
                var row = Wire.Parse(json);
                view.Text = row.S("summary") + "\r\n\r\n" + System.Text.Json.JsonSerializer.Serialize(row, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                report = json;
                export.Enabled = true;
            }
            catch (Exception e) { if (!IsDisposed) view.Text = e.Message; }
            finally { if (!IsDisposed) load.Enabled = date.Enabled = zones.Enabled = true; }
        };
        export.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog();
            if (report == null || picker.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                var path = Path.Combine(picker.SelectedPath, $"day-{date.Value:yyyyMMdd}-{Guid.NewGuid():N}");
                ReportExport.Write(path, report);
                MessageBox.Show(this, path, "导出成功");
            }
            catch (Exception e) { MessageBox.Show(this, e.Message, "导出失败"); }
        };
    }
    void ResetView() { report = null; export.Enabled = false; view.Clear(); }
}
