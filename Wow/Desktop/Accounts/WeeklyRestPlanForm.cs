using Wow.Application.Scheduling;

namespace Wow.Desktop.Accounts;

internal sealed class WeeklyRestPlanForm : Form
{
    internal WeeklyRestPlanForm(string account, WeeklyRestPlan plan, bool en)
    {
        Name = "weeklyRestViewer";
        Text = (en ? "7-day rest plan · " : "7 天休息计划 · ") + account;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        ClientSize = new Size(760, 530);
        MinimumSize = new Size(700, 480);
        Padding = new Padding(16);
        BackColor = Color.White;
        var zone = "UTC" + (plan.UtcOffset < TimeSpan.Zero ? "−" : "+") + plan.UtcOffset.Duration().ToString(@"hh\:mm");
        var header = new Label
        {
            Dock = DockStyle.Top, Height = 54,
            Text = zone + (en ? "    Preview only. This plan does not start or stop the account.\nSelect a date for details. Long rests require a flight master or an inn."
                : "    仅预览，不控制账号启停，也不改变现有定时计划。\n选择日期查看明细。长休息地点限定为飞行师附近或旅店。")
        };
        var days = new DataGridView
        {
            Name = "weeklyRestDays", Dock = DockStyle.Top, Height = 244,
            ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
        };
        days.RowTemplate.Height = 29;
        days.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(245, 249, 252);
        void Column(string key, string title, int weight) => days.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = key, HeaderText = title, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
        });
        Column("date", en ? "Date" : "日期", 22);
        Column("total", en ? "Daily total" : "当日累计", 17);
        Column("carry", en ? "Carry-in" : "昨日延续", 16);
        Column("long", en ? "Long rest" : "长休息时段", 30);
        Column("ordinary", en ? "Ordinary rests" : "普通休息次数", 19);
        static string Time(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";
        string Range(RestSlot slot) => Time(slot.Start) + " – " +
            (slot.End >= 1440 ? (en ? "+1d " : "次日 ") : "") + Time(slot.End % 1440);
        foreach (var day in plan.Days)
            days.Rows.Add(day.Date.ToString("yyyy-MM-dd"), Time(day.TargetMinutes), Time(day.CarryMinutes),
                Range(day.LongRest), day.Ordinary.Length);
        var detail = new TextBox
        {
            Name = "weeklyRestDetail", Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, BackColor = Color.White
        };
        void ShowDay()
        {
            var day = plan.Days[days.CurrentRow?.Index ?? 0];
            var lines = new List<string> { day.Date.ToString("yyyy-MM-dd") + (en ? "    Planned intervals" : "    计划明细") };
            if (day.CarryMinutes > 0)
                lines.Add("00:00 – " + Time(day.CarryMinutes) + (en ? "    From yesterday" : "    昨日长休息延续"));
            foreach (var slot in day.Ordinary.Append(day.LongRest).OrderBy(s => s.Start))
            {
                var kind = slot == day.LongRest ? (en ? "Long rest" : "长休息") : (en ? "Ordinary rest" : "普通休息");
                lines.Add($"{Range(slot)}    {kind}    {Time(slot.Minutes)}");
            }
            detail.Lines = lines.ToArray();
        }
        days.CurrentCellChanged += (_, _) => ShowDay();
        var clear = new Button
        {
            Name = "clearWeeklyRestPlan", AutoSize = true,
            Text = en ? "Clear plan and regenerate on next start" : "清除计划，下次启动重新生成"
        };
        clear.Click += (_, _) =>
        {
            var question = en ? $"Clear the 7-day plan for {account}? It will regenerate on the next script start. Fixed schedules will stay unchanged."
                : $"清除「{account}」当前的 7 天休息计划？下次启动该账号脚本时重新生成。固定定时计划保持不变。";
            if (MessageBox.Show(this, question, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) == DialogResult.Yes) DialogResult = DialogResult.Yes;
        };
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        footer.Controls.Add(clear);
        Controls.AddRange([detail, days, header, footer]);
        ShowDay();
    }
}
